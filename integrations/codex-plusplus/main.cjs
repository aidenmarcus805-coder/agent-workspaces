// SPDX-License-Identifier: MPL-2.0
'use strict';
// Main-process side: owns state.json writes and every cua-driver / PowerToys /
// WorkspaceSwitcher call the renderer needs. The renderer only talks to these IPC
// handlers, and receives "state" / "activity" pushes whenever state.json or
// activity.json change on disk (no polling). cua-driver is reached through one
// lazily started `cua-driver mcp` session shared by every call.
const fs = require('node:fs');
const path = require('node:path');
const readline = require('node:readline');
const { spawn } = require('node:child_process');
const {
  loadState,
  assignThread,
  assignProject,
  linkThreads,
  setWorkspaceStatus,
  createWorkspace,
  deleteWorkspace,
  windowInWorkspace,
  workspaceIds,
  normalizeWorkspaceId,
  normalizeProjectId,
  normalizeThreadId,
  readActivity,
  watchDataDir,
  getTakeoverPath,
  getDisplaysPath,
  STATUSES
} = require('../../packages/manager/state.cjs');

const CUA_BIN = process.env.CUA_DRIVER_BIN || path.join(
  process.env.LOCALAPPDATA || '', 'Programs', 'Cua', 'cua-driver', 'bin', 'cua-driver.exe'
);
const PT_LAUNCHER = path.join(process.env.LOCALAPPDATA || '', 'PowerToys', 'PowerToys.WorkspacesLauncher.exe');
const SWITCHER_EXE = process.env.AGENT_WORKSPACES_SWITCHER_EXE || path.resolve(__dirname, '../../build/WorkspaceSwitcher.exe');
const VIEW_SESSION = 'codexpp-workspace-view';
const VIEW_CANVAS_WIDTH = 1100; // px the renderer draws the monitor at; captures are sized to match
const MAX_VIEW_WINDOWS = 8;
const MAX_LINKS_PER_CALL = 500;
const PUSH_DEBOUNCE_MS = 40;
const RETURN_SETTLE_MS = 1500; // how long "Return to Main" gives the switcher before cleaning up
const CHANNELS = ['getState', 'assign', 'assignProject', 'linkThreads', 'menuTarget', 'setStatus', 'launchLayout', 'view', 'switcher', 'createWorkspace', 'deleteWorkspace'];
// Codex shows sidebar context menus natively through this invoke channel.
const SHOW_MENU_CHANNEL = 'codex_desktop:show-context-menu';
const MENU_TARGET_TTL = 1000; // ms the marked row waits for Codex's menu request
const MENU_ID = 'codexpp-qws:';
const CUA_HANDSHAKE_TIMEOUT_MS = 10000;
const CUA_IDLE_CLOSE_MS = 30000; // Live View refreshes every few seconds; close once it stops
const MCP_PROTOCOL_VERSION = '2024-11-05';

const firstLine = value => String(value ?? '').trim().split('\n')[0];

// One `cua-driver mcp` child spoken to over newline-delimited JSON-RPC. It is
// started on the first call, multiplexes concurrent calls by request id, is
// started afresh on the next call after it exits, and is closed after
// CUA_IDLE_CLOSE_MS without calls or when the tweak stops.
class CuaSession {
  constructor({ bin, idleCloseMs }) {
    this.bin = bin;
    this.idleCloseMs = idleCloseMs;
    this.child = null;
    this.ready = null; // resolves once the MCP handshake has completed
    this.pending = new Map(); // id -> { resolve, reject, timer }
    this.nextId = 0;
    this.idleTimer = null;
    this.lastStderr = '';
    this.closed = false;
  }

  // Resolves with the tool's MCP result; rejects on a transport, protocol or tool error.
  async call(tool, args, timeoutMs) {
    if (this.closed) throw new Error('Cua Driver session is closed.');
    clearTimeout(this.idleTimer);
    this.idleTimer = null;
    try {
      await this.start();
      const response = await this.request('tools/call', { name: tool, arguments: args || {} }, timeoutMs);
      if (response.error) throw new Error(firstLine(response.error.message) || `cua-driver ${tool} failed`);
      const result = response.result || {};
      if (result.isError) {
        const text = Array.isArray(result.content) ? result.content.find(c => c && c.type === 'text') : null;
        throw new Error(firstLine(text?.text) || `cua-driver ${tool} failed`);
      }
      return result;
    } finally {
      this.scheduleIdleClose();
    }
  }

  start() {
    if (this.ready) return this.ready;
    const child = spawn(this.bin, ['mcp'], { stdio: ['pipe', 'pipe', 'pipe'], windowsHide: true });
    this.child = child;
    readline.createInterface({ input: child.stdout, crlfDelay: Infinity }).on('line', line => this.onLine(line));
    readline.createInterface({ input: child.stderr, crlfDelay: Infinity }).on('line', line => {
      if (line.trim()) this.lastStderr = line.trim().slice(0, 300);
    });
    child.stdin.on('error', () => {}); // a dead child surfaces through 'exit' below
    child.once('error', error => {
      this.detach(child, new Error(error.code === 'ENOENT' ? 'Cua Driver is not installed.' : `Cua Driver could not start: ${error.message}`));
    });
    child.once('exit', code => {
      const detail = this.lastStderr ? `: ${this.lastStderr}` : '';
      this.detach(child, new Error(`Cua Driver exited (code ${code ?? 'unknown'})${detail}`));
    });
    this.ready = this.request('initialize', {
      protocolVersion: MCP_PROTOCOL_VERSION,
      capabilities: {},
      clientInfo: { name: 'codexpp-agent-workspaces', version: '1' }
    }, CUA_HANDSHAKE_TIMEOUT_MS).then(response => {
      if (response.error) throw new Error(`Cua Driver refused the session: ${firstLine(response.error.message)}`);
      this.write({ jsonrpc: '2.0', method: 'notifications/initialized' });
    });
    // A failed handshake leaves no half-open session behind.
    this.ready.catch(error => this.detach(child, error));
    return this.ready;
  }

  request(method, params, timeoutMs) {
    const id = ++this.nextId;
    return new Promise((resolve, reject) => {
      if (!this.write({ jsonrpc: '2.0', id, method, params })) {
        reject(new Error('Cua Driver is not running.'));
        return;
      }
      const timer = setTimeout(() => {
        this.pending.delete(id);
        reject(new Error(`cua-driver ${params?.name || method} timed out after ${timeoutMs} ms`));
      }, timeoutMs);
      this.pending.set(id, { resolve, reject, timer });
    });
  }

  // Returns false when the child cannot take input (not started or gone).
  write(message) {
    if (!this.child || !this.child.stdin.writable) return false;
    this.child.stdin.write(JSON.stringify(message) + '\n');
    return true;
  }

  onLine(line) {
    if (!line.trim()) return;
    let msg;
    try { msg = JSON.parse(line); } catch { return; }
    const entry = msg && msg.id != null ? this.pending.get(msg.id) : null;
    if (!entry) return; // notifications and responses to timed-out requests
    this.pending.delete(msg.id);
    clearTimeout(entry.timer);
    entry.resolve(msg);
  }

  // Forgets `child` (if it is still current) and fails every request on it.
  detach(child, error) {
    if (this.child !== child) return;
    this.child = null;
    this.ready = null;
    for (const entry of this.pending.values()) {
      clearTimeout(entry.timer);
      entry.reject(error);
    }
    this.pending.clear();
    if (child.exitCode == null && child.signalCode == null) child.kill();
  }

  scheduleIdleClose() {
    if (this.closed || !this.child || this.pending.size) return;
    clearTimeout(this.idleTimer);
    this.idleTimer = setTimeout(() => {
      this.idleTimer = null;
      if (this.child && !this.pending.size) this.detach(this.child, new Error('Cua Driver session went idle.'));
    }, this.idleCloseMs);
    this.idleTimer.unref?.();
  }

  close() {
    this.closed = true;
    clearTimeout(this.idleTimer);
    this.idleTimer = null;
    if (this.child) this.detach(this.child, new Error('Cua Driver session is closed.'));
  }
}

// The JSON payload of a tool result: structuredContent, else its text block.
function resultPayload(result) {
  if (result.structuredContent && typeof result.structuredContent === 'object') return result.structuredContent;
  const text = Array.isArray(result.content) ? result.content.find(c => c && c.type === 'text') : null;
  if (!text) return {};
  try { return JSON.parse(text.text); }
  catch { throw new Error('cua-driver returned unreadable output.'); }
}

// get_window_state's screenshot as a data URL: from its payload fields, or an
// MCP image content block.
function screenshotOf(result) {
  const payload = resultPayload(result);
  if (payload.screenshot_png_b64) {
    return { image: `data:${payload.screenshot_mime_type || 'image/png'};base64,${payload.screenshot_png_b64}`, error: null };
  }
  const block = Array.isArray(result.content) ? result.content.find(c => c && c.type === 'image' && typeof c.data === 'string') : null;
  if (block) return { image: `data:${block.mimeType || 'image/png'};base64,${block.data}`, error: null };
  return { image: null, error: payload.screenshot_error || 'No screenshot returned.' };
}

// The session of the running tweak; created by start(), closed by its cleanup.
let cua = null;

function cuaCall(tool, args, timeoutMs) {
  if (!cua) return Promise.reject(new Error('Agent Workspaces is not running.'));
  return cua.call(tool, args, timeoutMs);
}

function summarizeWindow(w) {
  return {
    pid: w.pid,
    windowId: w.window_id,
    app: String(w.app_name || '').replace(/\.exe$/i, ''),
    title: w.title || '',
    bounds: w.bounds,
    z: Number.isFinite(w.z_index) ? w.z_index : 0
  };
}

async function listWindows() {
  try {
    const payload = resultPayload(await cuaCall('list_windows', {}, 5000));
    return { ok: true, windows: Array.isArray(payload.windows) ? payload.windows : [] };
  } catch (error) {
    return { ok: false, error: error.message, windows: [] };
  }
}

// Secondary monitors the switcher detected, for the "Add workspace" picker.
function readDisplays() {
  try {
    const parsed = JSON.parse(fs.readFileSync(getDisplaysPath(), 'utf8').replace(/^﻿/, ''));
    return (Array.isArray(parsed?.displays) ? parsed.displays : [])
      .filter(d => d && !d.primary && typeof d.display === 'string' && d.bounds && [d.bounds.x, d.bounds.y, d.bounds.width, d.bounds.height].every(Number.isFinite))
      .map(d => ({ display: d.display, bounds: d.bounds }));
  } catch {
    return [];
  }
}

async function readState({ windows = false } = {}) {
  const state = loadState();
  const inventory = windows ? await listWindows() : null;
  const workspaces = {};
  for (const [id, ws] of Object.entries(state.workspaces)) {
    workspaces[id] = {
      ...ws,
      windows: inventory
        ? inventory.windows.filter(w => windowInWorkspace(w, ws)).map(summarizeWindow).sort((a, b) => b.z - a.z)
        : null
    };
  }
  return {
    workspaces,
    order: workspaceIds(state),
    threads: state.threads,
    projects: state.projects,
    threadProjects: state.threadProjects,
    activity: readActivity(),
    displays: readDisplays(),
    cua: inventory ? { checked: true, ok: inventory.ok, error: inventory.error || null } : { checked: false },
    layoutLauncher: fs.existsSync(PT_LAUNCHER),
    switcher: fs.existsSync(SWITCHER_EXE)
  };
}

function requireWorkspace(input) {
  const id = normalizeWorkspaceId(input?.workspaceId, loadState());
  if (!id) throw new Error('Unknown workspace.');
  return id;
}

// WorkspaceSwitcher.exe is single-instance: a second launch forwards its
// arguments to the running switcher (WM_COPYDATA) and exits, or becomes the
// switcher and runs them itself if none is running.
function runSwitcher(args) {
  if (!fs.existsSync(SWITCHER_EXE)) return Promise.reject(new Error('WorkspaceSwitcher is not installed.'));
  return new Promise((resolve, reject) => {
    const child = spawn(SWITCHER_EXE, args, { detached: true, stdio: 'ignore', cwd: path.dirname(SWITCHER_EXE) });
    child.once('error', error => reject(new Error(`WorkspaceSwitcher could not start: ${error.message}`)));
    child.once('spawn', () => { child.unref(); resolve(); });
  });
}

async function switcherAction(input, log) {
  const action = input?.action;
  if (action === 'bring-editor') {
    await runSwitcher(['--bring-editor']);
    return { ok: true };
  }
  // peek = View screen, control = Take control (nothing moves), bring = move
  // its windows onto the main display. 'takeover' is an alias of control.
  const verb = { peek: '--peek', control: '--control', takeover: '--control', bring: '--bring' }[action];
  if (verb) {
    const workspaceId = requireWorkspace(input);
    await runSwitcher([verb, workspaceId]);
    return { ok: true };
  }
  if (action === 'main') {
    const workspaceId = input?.workspaceId == null ? null : requireWorkspace(input);
    await runSwitcher(['--main']);
    // A takeover whose switcher is gone (no takeover.json to restore from) would
    // otherwise stay locked: hand the workspace back once the switcher had its turn.
    if (workspaceId) {
      setTimeout(() => {
        try {
          if (loadState().workspaces[workspaceId]?.status === 'takeover' && !fs.existsSync(getTakeoverPath())) {
            setWorkspaceStatus(workspaceId, 'active');
            log.info(`workspace ${workspaceId}: takeover had no switcher session; resumed`);
          }
        } catch (error) { log.warn(`return to main: ${error.message}`); }
      }, RETURN_SETTLE_MS);
    }
    return { ok: true };
  }
  throw new Error('Unknown switcher action.');
}

// Composite view of one virtual monitor: every visible window on it, captured
// in the background (no focus change) and positioned by its real bounds. All
// captures share the one cua-driver session.
async function viewWorkspace(workspaceId) {
  const state = loadState();
  const ws = state.workspaces[workspaceId];
  const inventory = await listWindows();
  if (!inventory.ok) throw new Error(`Cua Driver is unavailable: ${inventory.error}`);
  const scoped = inventory.windows
    .filter(w => windowInWorkspace(w, ws))
    .map(summarizeWindow)
    .sort((a, b) => b.z - a.z)
    .slice(0, MAX_VIEW_WINDOWS);
  const scale = VIEW_CANVAS_WIDTH / ws.bounds.width;
  const windows = await Promise.all(scoped.map(async win => {
    const longEdge = Math.max(win.bounds.width, win.bounds.height);
    try {
      const result = await cuaCall('get_window_state', {
        session: VIEW_SESSION,
        pid: win.pid,
        window_id: win.windowId,
        include_accessibility_tree: false,
        max_image_dimension: Math.max(240, Math.min(1600, Math.ceil(longEdge * scale * 1.5)))
      }, 10000);
      return { ...win, ...screenshotOf(result) };
    } catch (error) {
      return { ...win, image: null, error: error.message };
    }
  }));
  return { workspace: { ...ws, windows: null }, windows, capturedAt: Date.now() };
}

function launchLayout(workspaceId) {
  const ws = loadState().workspaces[workspaceId];
  if (!ws.powertoysId) throw new Error(`No PowerToys workspace is configured for ${ws.label}.`);
  if (!fs.existsSync(PT_LAUNCHER)) throw new Error('PowerToys Workspaces is not installed.');
  return new Promise((resolve, reject) => {
    const child = spawn(PT_LAUNCHER, [ws.powertoysId, '1'], { detached: true, stdio: 'ignore', windowsHide: true });
    child.once('error', error => reject(new Error(`PowerToys Workspaces could not start: ${error.message}`)));
    child.once('spawn', () => { child.unref(); resolve({ launched: ws.label }); });
  });
}

// Adds a "Workspace" submenu to Codex's native sidebar context menu. The
// renderer marks the row it right-clicked (menuTarget); the next menu request
// within MENU_TARGET_TTL gets the submenu, and a choice from it is applied here
// rather than returned to Codex. Wraps the existing handler in place and puts
// it back on dispose.
function contextMenuHook(ipcMain, log) {
  let hooked = null;
  let warned = false;
  let pending = null; // { target, done, timer }

  function settle(outcome) {
    const entry = pending;
    pending = null;
    if (entry) { clearTimeout(entry.timer); entry.done(outcome); }
  }

  function submenu(target) {
    const state = loadState();
    const mark = (on, label) => (on ? `✓ ${label}` : label);
    const item = (id, label, on) => ({ id: `${MENU_ID}${id}`, label: mark(on, label), enabled: true });
    let items;
    const ids = workspaceIds(state);
    if (target.kind === 'project') {
      const current = state.projects[target.id] || null;
      items = [item('none', 'None', !current), ...ids.map(id => item(id, state.workspaces[id].label, current === id))];
    } else {
      const own = state.threads[normalizeThreadId(target.id)] || null;
      const projectId = target.projectId || state.threadProjects[normalizeThreadId(target.id)];
      const inherited = projectId ? state.projects[projectId] : null;
      items = [
        ...ids.map(id => item(id, state.workspaces[id].label, own === id)),
        item('none', projectId ? `Project default (${inherited ? state.workspaces[inherited].label : 'none'})` : 'No workspace', !own)
      ];
    }
    return [
      { id: `${MENU_ID}separator`, type: 'separator', label: '', enabled: true },
      { id: `${MENU_ID}menu`, label: 'Workspace', enabled: true, submenu: items }
    ];
  }

  function apply(target, choice) {
    const workspaceId = choice === 'none' ? null : normalizeWorkspaceId(choice);
    if (choice !== 'none' && !workspaceId) return;
    if (target.kind === 'project') assignProject(target.id, workspaceId);
    else assignThread(target.id, workspaceId, target.title);
  }

  function wrap(original) {
    return async function showContextMenu(event, items, ...rest) {
      const entry = pending;
      if (!entry || !Array.isArray(items)) return original.call(this, event, items, ...rest);
      pending = null;
      clearTimeout(entry.timer);
      let extra;
      try { extra = submenu(entry.target); }
      catch (error) {
        // Never let our state break Codex's own menu.
        log.warn(`workspace menu unavailable: ${error.message}`);
        entry.done({ native: true, changed: false });
        return original.call(this, event, items, ...rest);
      }
      let changed = false;
      try {
        const result = await original.call(this, event, [...items, ...extra], ...rest);
        const id = typeof result?.id === 'string' && result.id.startsWith(MENU_ID) ? result.id.slice(MENU_ID.length) : null;
        if (!id) return result;
        try { apply(entry.target, id); changed = true; }
        catch (error) { log.warn(`workspace menu: ${error.message}`); }
        return { ...result, id: null };
      } finally {
        entry.done({ native: true, changed });
      }
    };
  }

  function install() {
    if (hooked) return true;
    const handlers = ipcMain._invokeHandlers;
    const original = handlers instanceof Map ? handlers.get(SHOW_MENU_CHANNEL) : null;
    if (typeof original !== 'function') return false;
    const wrapped = wrap(original);
    handlers.set(SHOW_MENU_CHANNEL, wrapped);
    hooked = { handlers, original, wrapped };
    return true;
  }

  // Resolves when the native menu closes ({ native: true, changed }), or with
  // { native: false } when no native menu was requested for this row.
  function markTarget(target) {
    settle({ native: false });
    if (!install()) {
      if (!warned) log.warn(`${SHOW_MENU_CHANNEL} handler not found; sidebar menus fall back to the workspace picker.`);
      warned = true;
      return { native: false };
    }
    return new Promise(resolve => {
      pending = { target, done: resolve, timer: setTimeout(() => settle({ native: false }), MENU_TARGET_TTL) };
    });
  }

  function dispose() {
    settle({ native: false });
    if (hooked && hooked.handlers.get(SHOW_MENU_CHANNEL) === hooked.wrapped) hooked.handlers.set(SHOW_MENU_CHANNEL, hooked.original);
    hooked = null;
  }

  return { markTarget, dispose };
}

function readMenuTarget(input) {
  const kind = input?.kind;
  const title = typeof input?.title === 'string' ? input.title.slice(0, 200) : null;
  if (kind === 'project') {
    const id = normalizeProjectId(input.id);
    if (id) return { kind, id, title };
  } else if (kind === 'thread' && typeof input.id === 'string' && input.id.length <= 200) {
    const id = normalizeThreadId(input.id);
    const projectId = input.projectId == null ? null : normalizeProjectId(input.projectId);
    if (id) return { kind, id, title, projectId };
  }
  throw new Error('Invalid menu target.');
}

function start(api) {
  const { ipcMain } = require('electron');
  const channel = name => `codexpp:${api.manifest.id}:${name}`;
  const clear = () => { for (const name of CHANNELS) { try { ipcMain.removeHandler(channel(name)); } catch {} } };
  clear();
  cua?.close();
  cua = new CuaSession({ bin: CUA_BIN, idleCloseMs: CUA_IDLE_CLOSE_MS });
  const session = cua;

  api.ipc.handle('getState', input => readState({ windows: input?.windows === true }));

  api.ipc.handle('assign', input => {
    const threadId = typeof input?.threadId === 'string' ? input.threadId : '';
    if (!threadId.trim() || threadId.length > 200) throw new Error('No open thread to assign.');
    const workspaceId = input.workspaceId == null ? null : requireWorkspace(input);
    assignThread(threadId, workspaceId, typeof input.title === 'string' ? input.title : null);
    return readState();
  });

  api.ipc.handle('assignProject', input => {
    if (!normalizeProjectId(input?.projectId)) throw new Error('No project to assign.');
    const workspaceId = input.workspaceId == null ? null : requireWorkspace(input);
    assignProject(input.projectId, workspaceId);
    return readState();
  });

  api.ipc.handle('linkThreads', input => {
    const links = input?.links;
    if (!links || typeof links !== 'object' || Array.isArray(links) || Object.keys(links).length > MAX_LINKS_PER_CALL) {
      throw new Error('Invalid thread links.');
    }
    linkThreads(links);
    return readState();
  });

  const menuHook = contextMenuHook(ipcMain, api.log);
  api.ipc.handle('menuTarget', input => menuHook.markTarget(readMenuTarget(input)));

  api.ipc.handle('setStatus', input => {
    const workspaceId = requireWorkspace(input);
    if (!STATUSES.includes(input?.status)) throw new Error('Invalid workspace status.');
    setWorkspaceStatus(workspaceId, input.status);
    api.log.info(`workspace ${workspaceId} -> ${input.status}`);
    return readState();
  });

  api.ipc.handle('createWorkspace', input => {
    const display = readDisplays().find(d => d.display === input?.display);
    if (!display) throw new Error('That display is not connected.');
    const id = createWorkspace(input?.label, display.display, display.bounds);
    api.log.info(`workspace ${id} created on ${display.display}`);
    return readState();
  });

  api.ipc.handle('deleteWorkspace', input => {
    const workspaceId = requireWorkspace(input);
    deleteWorkspace(workspaceId);
    api.log.info(`workspace ${workspaceId} deleted`);
    return readState();
  });

  api.ipc.handle('launchLayout', input => launchLayout(requireWorkspace(input)));

  api.ipc.handle('view', input => viewWorkspace(requireWorkspace(input)));

  api.ipc.handle('switcher', input => switcherAction(input, api.log));

  // Push state.json / activity.json changes to every renderer as they land.
  const timers = {};
  const push = {
    state: async () => {
      try { api.ipc.send('state', await readState()); }
      catch (error) { api.log.warn(`state push: ${error.message}`); }
    },
    activity: () => { api.ipc.send('activity', readActivity()); }
  };
  const schedulePush = kind => {
    clearTimeout(timers[kind]);
    timers[kind] = setTimeout(() => { void push[kind](); }, PUSH_DEBOUNCE_MS);
  };
  const closeWatch = watchDataDir(name => {
    if (!name || name === 'state.json' || name === 'takeover.json') schedulePush('state');
    if (!name || name === 'activity.json') schedulePush('activity');
  });

  return () => {
    closeWatch();
    for (const timer of Object.values(timers)) clearTimeout(timer);
    menuHook.dispose();
    clear();
    session.close();
    if (cua === session) cua = null;
  };
}

module.exports = { start };
