// SPDX-License-Identifier: MPL-2.0
'use strict';
// Shared workspace state for the Codex++ tweak (main process), mcp-wrapper.cjs and
// WorkspaceSwitcher.exe. state.json is the single source of truth; every write is
// atomic and read-modify-write cycles hold state.json.lock (the switcher honours
// the same lock), so concurrent writers never lose each other's changes.
// Workspaces are data-driven: whatever valid entries state.json holds (the
// switcher keeps their bounds in sync with the live display topology).
//
// Ownership fencing: every status transition (active / paused / takeover), by
// any writer, increments the workspace's integer `generation`. A GUI call
// records the generation it was admitted under and proves it unchanged before
// each input it sends. `connected: false` (set by the switcher when the
// workspace's monitor is gone) fails every window-touching call closed.
const fs = require('node:fs');
const path = require('node:path');

const TWEAK_ID = 'local.quartz.agent-workspaces';
const STATUSES = ['active', 'paused', 'takeover'];
const WORKSPACE_ID_RE = /^[a-z][a-z0-9_-]{0,31}$/;
const UUID_TAIL = /([0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})$/i;
const MAX_PROJECT_ID = 300;
const MAX_THREAD_LINKS = 2000;
const DEFAULT_SETTINGS = { takeoverGraceMs: 15000, leaseTtlMs: 10000 };
const LOCK_WAIT_MS = 2000;
const LOCK_STALE_MS = 3000;

function getDataDir() {
  const appData = process.env.APPDATA || path.join(process.env.USERPROFILE || '', 'AppData', 'Roaming');
  return process.env.AGENT_WORKSPACES_DATA_DIR || path.join(appData, 'AgentWorkspaces');
}

function getStatePath() {
  return path.join(getDataDir(), 'state.json');
}

function getActivityPath() {
  return path.join(getDataDir(), 'activity.json');
}

function getTakeoverPath() {
  return path.join(getDataDir(), 'takeover.json');
}

// Live monitors as last published by WorkspaceSwitcher.exe ([] when unknown).
function getDisplaysPath() {
  return path.join(getDataDir(), 'displays.json');
}

function defaultState() {
  return {
    version: 1,
    settings: { ...DEFAULT_SETTINGS },
    workspaces: {},
    threads: {},
    // Project defaults, and the project each sidebar thread was last seen under.
    projects: {},
    threadProjects: {}
  };
}

// Codex identifies threads as "<hostId>:<uuid>" in the UI and as a bare UUID
// elsewhere (CODEX_THREAD_ID). Both forms resolve to the same key.
function normalizeThreadId(value) {
  const raw = String(value ?? '').trim();
  if (!raw) return null;
  const match = raw.match(UUID_TAIL);
  return match ? match[1].toLowerCase() : raw;
}

// Syntactic check; pass a state to also require that the workspace exists.
function normalizeWorkspaceId(value, state = null) {
  if (typeof value !== 'string') return null;
  const v = value.trim().toLowerCase();
  if (!WORKSPACE_ID_RE.test(v)) return null;
  if (state && !Object.hasOwn(state.workspaces, v)) return null;
  return v;
}

// Codex sidebar project ids are opaque strings.
function normalizeProjectId(value) {
  if (typeof value !== 'string') return null;
  const v = value.trim();
  return v && v.length <= MAX_PROJECT_ID ? v : null;
}

function entriesOf(value) {
  return value && typeof value === 'object' ? Object.entries(value) : [];
}

function validBounds(b) {
  return !!b && [b.x, b.y, b.width, b.height].every(Number.isFinite) && b.width > 0 && b.height > 0;
}

function titleCase(id) {
  return id.charAt(0).toUpperCase() + id.slice(1);
}

function normalizeGeneration(value) {
  return Number.isSafeInteger(value) && value >= 1 ? value : 1;
}

function normalizeLease(lease) {
  if (!lease || typeof lease !== 'object') return null;
  const threadId = typeof lease.threadId === 'string' && lease.threadId ? lease.threadId.slice(0, 200) : null;
  const expiresAt = Number(lease.expiresAt);
  return threadId && Number.isFinite(expiresAt) ? { threadId, expiresAt } : null;
}

// Workspaces sorted left to right by monitor position.
function workspaceIds(state) {
  return Object.values(state?.workspaces || {})
    .sort((a, b) => (a.bounds.x - b.bounds.x) || (a.bounds.y - b.bounds.y) || a.id.localeCompare(b.id))
    .map(ws => ws.id);
}

function mergeState(parsed) {
  if (!parsed || typeof parsed !== 'object') throw new Error('state.json is not an object');
  const now = Date.now();
  const saved = parsed.workspaces && typeof parsed.workspaces === 'object' ? parsed.workspaces : {};
  const ids = Object.keys(saved).filter(id => WORKSPACE_ID_RE.test(id) && saved[id] && typeof saved[id] === 'object');


  const workspaces = {};
  for (const id of ids) {
    const own = saved[id] && typeof saved[id] === 'object' ? saved[id] : {};
    const base = {
      id, label: titleCase(id), display: null, allowedApps: [], status: 'active', generation: 1, connected: true,
      assignedThreadId: null, assignedThreadTitle: null, activeLease: null, updatedAt: now
    };
    const ws = { ...base, ...own, id, bounds: { ...(base.bounds || {}), ...(own.bounds || {}) } };
    if (!validBounds(ws.bounds)) continue;
    if (typeof ws.label !== 'string' || !ws.label.trim()) ws.label = titleCase(id);
    // An unknown status must never unlock a workspace.
    if (!STATUSES.includes(ws.status)) ws.status = 'paused';
    ws.generation = normalizeGeneration(ws.generation);
    // Only an explicit false marks the monitor as gone; anything else is connected.
    ws.connected = ws.connected !== false;
    ws.activeLease = normalizeLease(ws.activeLease);
    workspaces[id] = ws;
  }

  const threads = {};
  for (const [tid, wsId] of entriesOf(parsed.threads)) {
    const key = normalizeThreadId(tid);
    const ws = typeof wsId === 'string' && workspaces[wsId] ? wsId : null;
    if (key && ws) threads[key] = ws;
  }
  const projects = {};
  for (const [pid, wsId] of entriesOf(parsed.projects)) {
    const key = normalizeProjectId(pid);
    const ws = typeof wsId === 'string' && workspaces[wsId] ? wsId : null;
    if (key && ws) projects[key] = ws;
  }
  const threadProjects = {};
  for (const [tid, pid] of entriesOf(parsed.threadProjects)) {
    const key = normalizeThreadId(tid);
    const project = normalizeProjectId(pid);
    if (key && project) threadProjects[key] = project;
  }
  const settings = { ...parsed.settings, ...DEFAULT_SETTINGS };
  for (const key of Object.keys(DEFAULT_SETTINGS)) {
    const value = Number(parsed.settings?.[key]);
    if (Number.isFinite(value) && value >= 0) settings[key] = value;
  }
  return { ...parsed, version: 1, settings, workspaces, threads, projects, threadProjects };
}

function sleepSync(ms) {
  Atomics.wait(new Int32Array(new SharedArrayBuffer(4)), 0, 0, ms);
}

// Cross-process lock: an exclusively created sibling file. A lock older than
// LOCK_STALE_MS belongs to a crashed writer and is broken; after LOCK_WAIT_MS
// the caller fails without writing.
function withFileLock(targetPath, fn) {
  const lockPath = `${targetPath}.lock`;
  fs.mkdirSync(path.dirname(lockPath), { recursive: true });
  const deadline = Date.now() + LOCK_WAIT_MS;
  let fd = null;
  for (;;) {
    try {
      fd = fs.openSync(lockPath, 'wx');
      break;
    } catch (error) {
      if (!['EEXIST', 'EPERM', 'EBUSY', 'EACCES'].includes(error.code)) throw error;
      try {
        if (Date.now() - fs.statSync(lockPath).mtimeMs > LOCK_STALE_MS) { fs.unlinkSync(lockPath); continue; }
      } catch {}
      if (Date.now() > deadline) throw new Error(`Timed out acquiring ${lockPath}`);
      sleepSync(15);
    }
  }
  try {
    return fn();
  } finally {
    if (fd != null) {
      try { fs.closeSync(fd); } catch {}
      try { fs.unlinkSync(lockPath); } catch {}
    }
  }
}

function atomicWrite(filePath, text) {
  fs.mkdirSync(path.dirname(filePath), { recursive: true });
  const tmpPath = `${filePath}.${process.pid}.${Date.now()}.${Math.random().toString(36).slice(2, 8)}.tmp`;
  fs.writeFileSync(tmpPath, text, 'utf8');
  // Windows refuses a rename while another process is reading the target; retry briefly.
  for (let attempt = 0; ; attempt++) {
    try {
      fs.renameSync(tmpPath, filePath);
      return;
    } catch (error) {
      if (attempt >= 8 || !['EPERM', 'EBUSY', 'EACCES'].includes(error.code)) {
        try { fs.unlinkSync(tmpPath); } catch {}
        throw error;
      }
      sleepSync(25 * (attempt + 1));
    }
  }
}

// Fails closed: a missing file is initialised with defaults, but a file that
// exists and cannot be parsed throws instead of being reset (a reset would
// silently lift a pause or manual takeover).
function readState() {
  let raw;
  try {
    raw = fs.readFileSync(getStatePath(), 'utf8');
  } catch (error) {
    if (error.code !== 'ENOENT') throw error;
    return null;
  }
  return mergeState(JSON.parse(raw.replace(/^﻿/, '')));
}

function loadState() {
  return readState() ?? withFileLock(getStatePath(), () => readState() ?? saveState(defaultState()));
}

function saveState(state) {
  atomicWrite(getStatePath(), JSON.stringify(state, null, 2));
  return state;
}

// Locked read-modify-write. The mutator returns false to skip the write.
function updateState(mutate) {
  return withFileLock(getStatePath(), () => {
    const state = readState() ?? defaultState();
    return mutate(state) === false ? state : saveState(state);
  });
}

function assignThread(threadId, workspaceId, title = null) {
  const tid = normalizeThreadId(threadId);
  if (!tid) throw new Error('threadId is required');
  return updateState(state => {
    const wsId = workspaceId ? normalizeWorkspaceId(workspaceId, state) : null;
    if (workspaceId && !wsId) throw new Error(`Unknown workspace: ${workspaceId}`);
    const now = Date.now();

    // A thread owns at most one workspace: release whatever it held before.
    for (const ws of Object.values(state.workspaces)) {
      if (normalizeThreadId(ws.assignedThreadId) === tid && ws.id !== wsId) {
        requireIdle(ws);
        ws.generation++;
        delete ws.reservation;
        ws.assignedThreadId = null;
        ws.assignedThreadTitle = null;
        ws.updatedAt = now;
      }
    }
    delete state.threads[tid];

    if (wsId) {
      const ws = state.workspaces[wsId];
      const previousOwner = normalizeThreadId(ws.assignedThreadId);
      if (previousOwner && previousOwner !== tid) throw new Error('Workspace already assigned.');
      if (!previousOwner) {
        requireIdle(ws);
        ws.generation++;
      }
      state.threads[tid] = wsId;
      ws.assignedThreadId = tid;
      ws.assignedThreadTitle = typeof title === 'string' && title.trim() ? title.trim().slice(0, 200) : null;
      ws.updatedAt = now;
    }
  });
}

// A project default applies to every thread in the project that has no
// assignment of its own. null clears it.
function assignProject(projectId, workspaceId) {
  const pid = normalizeProjectId(projectId);
  if (!pid) throw new Error('projectId is required');
  return updateState(state => {
    const wsId = workspaceId ? normalizeWorkspaceId(workspaceId, state) : null;
    if (workspaceId && !wsId) throw new Error(`Unknown workspace: ${workspaceId}`);
    if (wsId) state.projects[pid] = wsId;
    else delete state.projects[pid];
  });
}

// Records which project each thread belongs to ({ threadId: projectId }), so the
// wrapper can resolve project defaults. Writes only when something changed and
// keeps the most recent MAX_THREAD_LINKS links.
function linkThreads(links) {
  return updateState(state => {
    let changed = false;
    for (const [tid, pid] of entriesOf(links)) {
      const key = normalizeThreadId(tid);
      const project = normalizeProjectId(pid);
      if (!key || !project || state.threadProjects[key] === project) continue;
      delete state.threadProjects[key];
      state.threadProjects[key] = project;
      changed = true;
    }
    if (!changed) return false;
    const keys = Object.keys(state.threadProjects);
    for (const key of keys.slice(0, Math.max(0, keys.length - MAX_THREAD_LINKS))) delete state.threadProjects[key];
    return true;
  });
}

function setWorkspaceStatus(workspaceId, status) {
  if (!STATUSES.includes(status)) throw new Error(`Invalid workspace status: ${status}`);
  return updateState(state => {
    const wsId = normalizeWorkspaceId(workspaceId, state);
    if (!wsId) throw new Error(`Unknown workspace: ${workspaceId}`);
    const ws = state.workspaces[wsId];
    if (ws.status === status) return false;
    ws.status = status;
    ws.generation += 1;
    ws.updatedAt = Date.now();
  });
}

function requireIdle(ws) {
  if (ws.status === 'takeover' || leaseLive(ws.activeLease)) throw new Error('Workspace is in use.');
}

function configureWorkspace(id, options) {
  return updateState(state => {
    const key = normalizeWorkspaceId(id, state);
    if (!key) throw new Error('Unknown workspace.');
    const ws = state.workspaces[key];
    if (Object.hasOwn(options, 'label')) {
      const label = options.label?.trim();
      if (!label || label.length > 40) throw new Error('Enter a label of 1 to 40 characters.');
      ws.label = label;
    }
    if (options.routeApps) {
      requireIdle(ws);
      const apps = new Set();
      for (const entry of options.routeApps) {
        const value = entry.trim().toLowerCase();
        const absolute = /^[a-z]:[\\/]/.test(value);
        const exe = absolute ? path.win32.normalize(value) : value;
        const name = absolute ? path.win32.basename(exe) : exe;
        if (!/^[^\\/:*?"<>|]+\.exe$/.test(name) || (absolute && /[:*?"<>|]/.test(exe.slice(2)))) {
          throw new Error('Use an executable name or full Windows executable path.');
        }
        if (Object.values(state.workspaces).some(other => other !== ws &&
            other.routeApps?.some(name => name.toLowerCase() === exe))) {
          throw new Error(exe + ' already routes to another workspace.');
        }
        apps.add(exe);
      }
      ws.routeApps = [...apps];
    }
    ws.updatedAt = Date.now();
  });
}

// A new workspace on a detected monitor. The id derives from the label,
// deduplicated with a numeric suffix. Returns the id.
function createWorkspace(label, display, bounds) {
  const name = typeof label === 'string' ? label.trim().slice(0, 40) : '';
  if (!name) throw new Error('Enter a workspace name.');
  if (typeof display !== 'string' || !display || !validBounds(bounds)) throw new Error('Choose a display.');
  let created = null;
  updateState(state => {
    if (Object.values(state.workspaces).some(ws => String(ws.display || '').toLowerCase() === display.toLowerCase())) {
      throw new Error(`${display} already has a workspace.`);
    }
    let base = name.toLowerCase().replace(/[^a-z0-9_-]+/g, '-').replace(/^[-_]+/, '');
    if (!/^[a-z]/.test(base)) base = `ws-${base}`;
    base = base.slice(0, 28).replace(/[-_]+$/, '');
    if (['main', 'none', 'constructor'].includes(base)) base = 'ws-' + base;
    let id = base;
    for (let n = 2; state.workspaces[id]; n++) id = `${base}-${n}`;
    state.workspaces[id] = {
      id, label: name, display,
      bounds: { x: bounds.x, y: bounds.y, width: bounds.width, height: bounds.height },
      allowedApps: [], status: 'active', generation: 1, connected: true,
      assignedThreadId: null, assignedThreadTitle: null, activeLease: null, updatedAt: Date.now()
    };
    created = id;
  });
  return created;
}

// Removes a workspace and every thread and project link to it. The last
// workspace stays, and one under user control must be returned first.
function deleteWorkspace(workspaceId) {
  return updateState(state => {
    const wsId = normalizeWorkspaceId(workspaceId, state);
    if (!wsId) throw new Error(`Unknown workspace: ${workspaceId}`);
    if (Object.keys(state.workspaces).length <= 1) throw new Error('The last workspace cannot be deleted.');
    requireIdle(state.workspaces[wsId]);
    if (state.workspaces[wsId].assignedThreadId) throw new Error('Release this workspace before deleting it.');
    delete state.workspaces[wsId];
    for (const [tid, id] of Object.entries(state.threads)) if (id === wsId) delete state.threads[tid];
    for (const [pid, id] of Object.entries(state.projects)) if (id === wsId) delete state.projects[pid];
  });
}

// ---------------------------------------------------------------------------
// Execution lease: one holder (thread) drives a workspace at a time, so two
// threads sharing a project default cannot interleave input on one monitor.
// The lease is renewed by every GUI call and lapses ttlMs after the last one.

function leaseLive(lease, now = Date.now()) {
  return !!lease && lease.expiresAt > now;
}

// Returns { ok: true, lease } when holderId holds the lease (acquired or
// renewed), else { ok: false, lease } with the current holder's lease.
function acquireLease(workspaceId, holderId, ttlMs) {
  let result = null;
  updateState(state => {
    const ws = state.workspaces[workspaceId];
    if (!ws) { result = { ok: false, lease: null, missing: true }; return false; }
    const now = Date.now();
    const lease = ws.activeLease;
    if (leaseLive(lease, now) && lease.threadId !== holderId) { result = { ok: false, lease }; return false; }
    // Still comfortably ours: skip the write.
    if (leaseLive(lease, now) && lease.expiresAt - now > ttlMs / 2) { result = { ok: true, lease }; return false; }
    ws.activeLease = { threadId: holderId, expiresAt: now + ttlMs };
    result = { ok: true, lease: ws.activeLease };
    return true;
  });
  return result;
}

function releaseLease(workspaceId, holderId) {
  try {
    updateState(state => {
      const ws = state.workspaces[workspaceId];
      if (!ws || ws.activeLease?.threadId !== holderId) return false;
      ws.activeLease = null;
      return true;
    });
  } catch {}
}

// ---------------------------------------------------------------------------
// Live agent activity: a small heartbeat file, one entry per workspace,
// written by mcp-wrapper.cjs and read by Codex++ and WorkspaceSwitcher.exe.

function readActivity() {
  try {
    const parsed = JSON.parse(fs.readFileSync(getActivityPath(), 'utf8').replace(/^﻿/, ''));
    return parsed && typeof parsed.workspaces === 'object' && parsed.workspaces ? parsed.workspaces : {};
  } catch {
    return {};
  }
}

function writeActivity(workspaceId, entry) {
  const file = getActivityPath();
  withFileLock(file, () => {
    const workspaces = readActivity();
    workspaces[workspaceId] = entry;
    atomicWrite(file, JSON.stringify({ version: 1, workspaces }));
  });
}

// Watches the data directory (watching the files themselves breaks when an
// atomic rename replaces them). onChange receives the file name. Returns close().
function watchDataDir(onChange) {
  fs.mkdirSync(getDataDir(), { recursive: true });
  let watcher = null;
  try {
    watcher = fs.watch(getDataDir(), { persistent: false }, (_event, name) => {
      const file = name ? String(name) : null;
      if (file && file.endsWith('.tmp')) return;
      if (file && file.endsWith('.lock')) return;
      onChange(file);
    });
    watcher.on('error', () => {});
  } catch {}
  return () => { try { watcher?.close(); } catch {} };
}

// Returns { workspace, source } or null. Precedence: explicit tool argument,
// QUARTZ_WORKSPACE, the thread assignment made in Codex++, then the default of
// the project the thread belongs to.
function resolveWorkspace(state, { explicitWorkspace, threadId } = {}) {
  const explicit = normalizeWorkspaceId(explicitWorkspace, state);
  if (explicitWorkspace != null) return explicit ? { workspace: state.workspaces[explicit], source: 'argument' } : null;

  const requested = process.env.AGENT_WORKSPACES_WORKSPACE || process.env.QUARTZ_WORKSPACE;
  const envWs = normalizeWorkspaceId(requested, state);
  if (requested) return envWs ? { workspace: state.workspaces[envWs], source: 'environment' } : null;

  const tid = normalizeThreadId(threadId ?? process.env.AGENT_WORKSPACES_AGENT_ID ?? process.env.CODEX_THREAD_ID);
  if (!tid) return null;
  const assigned = state.threads[tid];
  if (assigned && state.workspaces[assigned]) return { workspace: state.workspaces[assigned], source: 'thread' };
  const inherited = state.projects?.[state.threadProjects?.[tid]];
  if (inherited && state.workspaces[inherited]) return { workspace: state.workspaces[inherited], source: 'project' };
  return null;
}

function windowBounds(win) {
  const b = win && (win.bounds || { x: win.x, y: win.y, width: win.width, height: win.height });
  if (!b || ![b.x, b.y, b.width, b.height].every(Number.isFinite)) return null;
  return b;
}

// A window belongs to a workspace when it is visible and its centre lies on the workspace monitor.
function windowInWorkspace(win, workspace) {
  if (!win || !workspace || !workspace.bounds) return false;
  if (win.title === 'Program Manager' && String(win.app_name || '').toLowerCase() === 'explorer.exe') return false;
  const b = windowBounds(win);
  if (!b || win.minimized || b.width <= 0 || b.height <= 0) return false;
  const cx = b.x + b.width / 2;
  const cy = b.y + b.height / 2;
  const wb = workspace.bounds;
  const tol = 16;
  return cx >= wb.x - tol && cx <= wb.x + wb.width + tol && cy >= wb.y - tol && cy <= wb.y + wb.height + tol;
}

// A requested frame must lie entirely on the workspace monitor.
function frameInWorkspace(frame, workspace) {
  if (!frame || !workspace || !workspace.bounds) return false;
  const wb = workspace.bounds;
  const tol = 16;
  const x = Number(frame.x);
  const y = Number(frame.y);
  const w = Number(frame.width);
  const h = Number(frame.height);
  if (![x, y, w, h].every(Number.isFinite) || w <= 0 || h <= 0) return false;
  return x >= wb.x - tol && y >= wb.y - tol && x + w <= wb.x + wb.width + tol && y + h <= wb.y + wb.height + tol;
}

module.exports = {
  TWEAK_ID,
  STATUSES,
  DEFAULT_SETTINGS,
  getDataDir,
  getStatePath,
  getActivityPath,
  getTakeoverPath,
  getDisplaysPath,
  defaultState,
  mergeState,
  loadState,
  saveState,
  updateState,
  workspaceIds,
  normalizeThreadId,
  normalizeWorkspaceId,
  normalizeProjectId,
  assignThread,
  assignProject,
  linkThreads,
  setWorkspaceStatus,
  createWorkspace,
  configureWorkspace,
  deleteWorkspace,
  leaseLive,
  acquireLease,
  releaseLease,
  readActivity,
  writeActivity,
  watchDataDir,
  resolveWorkspace,
  windowBounds,
  windowInWorkspace,
  frameInWorkspace
};
