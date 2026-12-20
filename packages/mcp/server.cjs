// SPDX-License-Identifier: MPL-2.0
'use strict';
// MCP proxy in front of `cua-driver mcp` that confines a Codex thread to its
// virtual-monitor workspace:
//   - input is always delivered in the background; foreground delivery and
//     run_steps' foreground_fallback are refused, never silently downgraded or retried;
//   - every window an action names (pid, window_id, target, element_token,
//     run_steps defaults and steps) must be on the workspace monitor;
//   - GUI-mutating tools wait out a short manual takeover (resuming if the user
//     returns in time), are refused while paused or disconnected, and hold a
//     per-workspace execution lease so two threads never interleave input on one monitor;
//   - ownership is fenced: a mutating call records the workspace generation it
//     was admitted under and re-proves status, generation, connection and
//     monitor immediately before every input it writes to the driver (after its
//     last await), so no input is sent once the user takes over or pauses;
//   - run_steps batches are executed here one step at a time, fenced and
//     scope-checked before each step, instead of as one opaque driver batch;
//   - launch_app windows are moved onto the workspace monitor before returning;
//   - every tool call is published to activity.json for Codex++ and the switcher.
// state.json is re-read on every call, so Codex++ controls take effect immediately.
// Window inventories for scope checks go through the already-open cua-driver
// pipe (synthetic request ids), never a separate process.
const { spawn } = require('node:child_process');
const path = require('node:path');
const readline = require('node:readline');
const {
  DEFAULT_SETTINGS,
  loadState,
  updateState,
  getDataDir,
  normalizeThreadId,
  resolveWorkspace,
  workspaceIds,
  acquireLease,
  releaseLease,
  leaseLive,
  writeActivity,
  watchDataDir,
  windowBounds,
  windowInWorkspace,
  frameInWorkspace
} = require('../manager/state.cjs');

const {allocate, alive, protectedWork} = require('../manager/allocation.cjs');
const {provision} = require('../manager/provision.cjs');
const android = require('../manager/android.cjs');
const {hyperv} = require('../manager/hyperv.cjs');

const CUA_BIN = process.env.CUA_DRIVER_BIN || path.join(
  process.env.LOCALAPPDATA || '',
  'Programs', 'Cua', 'cua-driver', 'bin', 'cua-driver.exe'
);

// Tools that steal focus, touch global desktop/clipboard/driver state, replay
// recorded input, or address windows without the checks below.
const FORBIDDEN_TOOLS = new Set([
  'bring_to_front',
  'get_desktop_state',
  'kill_app',
  'clipboard_read',
  'clipboard_write',
  'run_script',
  'replay_trajectory',
  'set_config',
  'install_extension',
  'install_ffmpeg',
  'get_accessibility_tree'
]);

// Blocked while the workspace is paused or under manual takeover.
const MUTATING_GUI_TOOLS = new Set([
  'click', 'double_click', 'right_click', 'drag', 'scroll', 'type_text', 'press_key', 'hotkey',
  'set_value', 'invoke_menu', 'run_steps', 'set_window_frame', 'move_cursor', 'launch_app'
]);

// Tools with a delivery_mode argument; always forced to "background".
const DELIVERY_MODE_TOOLS = new Set([
  'click', 'double_click', 'right_click', 'drag', 'scroll', 'type_text', 'press_key', 'hotkey', 'set_value'
]);

// Tools that must name a window inside the workspace.
const WINDOW_TARGETED_TOOLS = new Set([
  'get_window_state', 'zoom', 'verify_state', 'debug_window_info',
  'click', 'double_click', 'right_click', 'drag', 'scroll', 'type_text', 'press_key', 'hotkey',
  'set_value', 'invoke_menu', 'set_window_frame'
]);

// Action tools run_steps accepts (cua-driver run_steps schema).
const RUN_STEP_TOOLS = new Set([
  'click', 'double_click', 'right_click', 'set_value', 'type_text', 'press_key', 'hotkey', 'scroll', 'drag', 'move_cursor'
]);
const STEP_META_KEYS = new Set(['tool', 'args', 'wait_for', 'expect', 'timeout_ms']);
const TOKEN_RE = /^(s[0-9a-f]{8}):\d+$/i;

const INTERNAL_ID_PREFIX = 'qws-internal-';
const WINDOW_CACHE_MS = 300;
const INTERNAL_TIMEOUT_MS = 5000;
const STEP_TIMEOUT_MS = 60000; // per run_steps step, plus the step's own timeout_ms
const LAUNCH_TIMEOUT_MS = 60000;
const LAUNCH_WINDOW_WAIT_MS = 8000;
const LAUNCH_POLL_MS = 250;
const IDLE_AFTER_MS = 2500;
const { randomUUID } = require('node:crypto');
const AGENT_ID = normalizeThreadId(process.env.AGENT_WORKSPACES_AGENT_ID || process.env.CODEX_THREAD_ID) || `agent-${randomUUID()}`;
const LEASE_HOLDER = `session-${randomUUID()}`;
const LEGACY_BRIDGE = process.env.AGENT_WORKSPACES_LEGACY_BRIDGE === '1' || getDataDir().toLowerCase().includes('codex-plusplus');
const ALLOWED_TOOLS = new Set([...WINDOW_TARGETED_TOOLS, ...MUTATING_GUI_TOOLS, 'list_windows']);
ALLOWED_TOOLS.delete('move_cursor');
ALLOWED_TOOLS.delete('run_steps');
ALLOWED_TOOLS.delete('launch_app');

class ScopeError extends Error {
  constructor(code, message, extra = {}) {
    super(message);
    this.code = code;
    this.extra = extra;
  }
}

const sleep = ms => new Promise(resolve => setTimeout(resolve, ms));

// ---------------------------------------------------------------------------
// cua-driver child and the internal request channel

const child = spawn(CUA_BIN, ['mcp'], { stdio: ['pipe', 'pipe', 'inherit'], windowsHide: true });
child.on('error', error => {
  process.stderr.write(`[cua_workspaces] failed to start cua-driver: ${error.message}\n`);
  process.exit(1);
});
child.on('exit', code => process.exit(code ?? 0));

const pendingRequests = new Map(); // client id -> { method, toolName, workspace, window, driving }
const internalPending = new Map(); // synthetic id -> { resolve, timer }
let internalSeq = 0;

function sendToClient(obj) {
  process.stdout.write(JSON.stringify(obj) + '\n');
}

function sendToChild(obj) {
  child.stdin.write(JSON.stringify(obj) + '\n');
}

// tools/call on the shared pipe. Resolves with the raw JSON-RPC response
// ({ result } or { error }); a timeout resolves with a synthetic error.
function childRequest(name, args, timeoutMs = INTERNAL_TIMEOUT_MS) {
  const id = `${INTERNAL_ID_PREFIX}${++internalSeq}`;
  return new Promise(resolve => {
    const timer = setTimeout(() => {
      internalPending.delete(id);
      resolve({ id, error: { code: -32000, message: `${name} timed out after ${timeoutMs} ms` } });
    }, timeoutMs);
    internalPending.set(id, { resolve, timer });
    sendToChild({ jsonrpc: '2.0', id, method: 'tools/call', params: { name, arguments: args } });
  });
}

function firstTextJson(result) {
  const text = Array.isArray(result?.content) ? result.content.find(c => c.type === 'text') : null;
  if (!text) return null;
  try { return { node: text, value: JSON.parse(text.text) }; } catch { return null; }
}

function payloadOf(result) {
  if (!result) return null;
  if (result.structuredContent && typeof result.structuredContent === 'object') return result.structuredContent;
  return firstTextJson(result)?.value ?? null;
}

function responseError(response) {
  if (response.error) return response.error.message || 'cua-driver error';
  if (response.result?.isError) {
    const text = Array.isArray(response.result.content) ? response.result.content.find(c => c.type === 'text') : null;
    return String(text?.text || 'cua-driver reported an error').split('\n')[0];
  }
  return null;
}

// ---------------------------------------------------------------------------
// Live window inventory. Fails closed: if the driver cannot list windows, no
// window can be proven in scope. Concurrent callers share one in-flight request.

let windowCache = { at: 0, windows: null };
let inventoryInFlight = null;
// window_id -> when the inventory that first listed it was requested; 0 for
// windows in this wrapper's first inventory (age unknown). Closed windows drop out.
let windowFirstSeen = null;

async function fetchLiveWindows(force = false) {
  if (!force && windowCache.windows && Date.now() - windowCache.at < WINDOW_CACHE_MS) return windowCache.windows;
  if (!inventoryInFlight) {
    const requestedAt = Date.now();
    inventoryInFlight = childRequest('list_windows', {}).then(response => {
      const failure = responseError(response);
      if (failure) throw new Error(failure);
      const payload = payloadOf(response.result);
      if (!Array.isArray(payload?.windows)) throw new Error('list_windows returned no windows array');
      windowCache = { at: Date.now(), windows: payload.windows };
      const seen = new Map();
      for (const w of payload.windows) {
        const id = Number(w.window_id);
        seen.set(id, windowFirstSeen ? (windowFirstSeen.get(id) ?? requestedAt) : 0);
      }
      windowFirstSeen = seen;
      return payload.windows;
    }).finally(() => { inventoryInFlight = null; });
  }
  try {
    return await inventoryInFlight;
  } catch (error) {
    windowCache = { at: 0, windows: null };
    throw new ScopeError('window_inventory_unavailable',
      `Could not list windows through cua-driver (${String(error.message || error).split('\n')[0]}). Window scope cannot be verified, so the call was refused.`);
  }
}

function invalidateWindows() {
  windowCache = { at: 0, windows: null };
}

// snapshot_id -> { pid, window_id }, learned from get_window_state responses
// that passed through this wrapper; used to scope element_token-only calls.
const snapshotWindows = new Map();

function rememberSnapshot(snapshotId, win) {
  if (typeof snapshotId !== 'string' || !win) return;
  snapshotWindows.set(snapshotId, win);
  if (snapshotWindows.size > 500) snapshotWindows.delete(snapshotWindows.keys().next().value);
}

// ---------------------------------------------------------------------------
// Live activity (activity.json). `state` is the coarse busy / waiting / idle the
// UIs show; `inflight` counts input commands the driver is executing right now,
// so the switcher can let one land before it moves windows for a takeover.
// An unchanged entry is rewritten at most once a second, an `inflight` change is
// written at once, and "idle" lands IDLE_AFTER_MS after the last call finishes
// so back-to-back calls read as one busy stretch.

const activity = { calls: new Map(), driving: new Map(), last: new Map(), idleTimers: new Map() };

function publishActivity(workspaceId, entry) {
  const inflight = activity.driving.get(workspaceId) || 0;
  const previous = activity.last.get(workspaceId);
  const now = Date.now();
  if (previous && previous.state === entry.state && previous.tool === entry.tool && previous.app === entry.app
      && previous.reason === entry.reason && previous.inflight === inflight && now - previous.at < 1000) return;
  const full = { ...entry, inflight, threadId: LEASE_HOLDER, pid: process.pid, at: now };
  activity.last.set(workspaceId, full);
  try {
    writeActivity(workspaceId, full);
  } catch (error) {
    process.stderr.write(`[cua_workspaces] activity.json write failed: ${error.message}\n`);
  }
}

function activityBegin(workspace, tool, app) {
  if (!workspace) return;
  clearTimeout(activity.idleTimers.get(workspace.id));
  activity.calls.set(workspace.id, (activity.calls.get(workspace.id) || 0) + 1);
  publishActivity(workspace.id, { state: 'busy', tool, app: app || null, reason: null });
}

function activityWaiting(workspace, tool, reason) {
  if (!workspace) return;
  clearTimeout(activity.idleTimers.get(workspace.id));
  publishActivity(workspace.id, { state: 'waiting', tool, app: null, reason });
}

function activityEnd(workspace) {
  if (!workspace) return;
  const count = Math.max(0, (activity.calls.get(workspace.id) || 0) - 1);
  activity.calls.set(workspace.id, count);
  if (count) return;
  clearTimeout(activity.idleTimers.get(workspace.id));
  activity.idleTimers.set(workspace.id, setTimeout(() => {
    if (!activity.calls.get(workspace.id)) publishActivity(workspace.id, { state: 'idle', tool: null, app: null, reason: null });
  }, IDLE_AFTER_MS));
}

// Brackets one input command the driver is executing (see `inflight` above).
function setDriving(workspace, delta) {
  const id = workspace.id;
  activity.driving.set(id, Math.max(0, (activity.driving.get(id) || 0) + delta));
  const last = activity.last.get(id);
  publishActivity(id, last
    ? { state: last.state, tool: last.tool, app: last.app, reason: last.reason }
    : { state: 'busy', tool: null, app: null, reason: null });
}

const driveBegin = workspace => setDriving(workspace, 1);
const driveEnd = workspace => setDriving(workspace, -1);

function windowApp(windowRef) {
  if (!windowRef || windowRef.window_id == null || !windowCache.windows) return null;
  const win = windowCache.windows.find(w => Number(w.window_id) === Number(windowRef.window_id));
  return win?.app_name || null;
}

// ---------------------------------------------------------------------------
// Waiting on state.json (takeover grace, lease hand-off)

function settingsOf(state) {
  const grace = Number(process.env.QUARTZ_TAKEOVER_GRACE_MS);
  return {
    takeoverGraceMs: Number.isFinite(grace) && grace >= 0 ? grace : (state.settings?.takeoverGraceMs ?? DEFAULT_SETTINGS.takeoverGraceMs),
    leaseTtlMs: state.settings?.leaseTtlMs || DEFAULT_SETTINGS.leaseTtlMs
  };
}

// Resolves with the first state for which done(state) is true, or null on timeout.
function waitForState(done, timeoutMs) {
  return new Promise(resolve => {
    let finished = false;
    let close = () => {};
    let poll = null;
    let timer = null;
    const finish = value => {
      if (finished) return;
      finished = true;
      clearTimeout(timer);
      clearInterval(poll);
      close();
      resolve(value);
    };
    const check = () => {
      try {
        const state = loadState();
        if (done(state)) finish(state);
      } catch {}
    };
    close = watchDataDir(name => { if (!name || name === 'state.json') check(); });
    poll = setInterval(check, 500); // also catches time-based lease expiry
    timer = setTimeout(() => finish(null), timeoutMs);
    check();
  });
}

// ---------------------------------------------------------------------------
// Admission and the ownership fence

function disconnectedError(workspace) {
  return new ScopeError('workspace_disconnected',
    `The monitor for workspace "${workspace.label}" is disconnected, so no window on it can be verified. Do not send GUI actions until the display is back.`,
    { workspace: workspace.id, connected: false });
}

function pausedError(workspace) {
  return new ScopeError('workspace_paused',
    `Workspace "${workspace.label}" is paused. Do not send GUI actions until the user resumes it in Codex++.`,
    { workspace: workspace.id, status: 'paused' });
}

function leasedError(workspace, lease) {
  return new ScopeError('workspace_leased',
    `Workspace "${workspace.label}" is being driven by another thread (${lease?.threadId || 'unknown'}). Wait and retry; do not interleave input with it.`,
    { workspace: workspace.id, holder: lease?.threadId || null });
}

function assertConnected(workspace) {
  if (workspace.connected === false) throw disconnectedError(workspace);
}

function sameBounds(a, b) {
  return !!a && !!b && a.x === b.x && a.y === b.y && a.width === b.width && a.height === b.height;
}

// Holds a GUI call while the workspace is under manual takeover, refuses it
// while paused or disconnected, and takes the execution lease. Returns the
// admission every later fence is checked against.
async function admitGuiCall(workspace, toolName) {
  const startedAt = Date.now();
  let state = null;
  if (workspace.status === 'takeover') {
    state = loadState();
    const { takeoverGraceMs } = settingsOf(state);
    activityWaiting(workspace, toolName, 'takeover');
    const resumed = takeoverGraceMs > 0
      ? await waitForState(s => s.workspaces[workspace.id]?.status !== 'takeover', takeoverGraceMs)
      : null;
    if (!resumed) {
      throw new ScopeError('workspace_takeover',
        `Workspace "${workspace.label}" is under manual takeover and the user did not return within ${Math.round(takeoverGraceMs / 1000)}s. Do not send GUI actions until the user returns it in Codex++ or with Ctrl+Alt+M.`,
        { workspace: workspace.id, status: 'takeover' });
    }
    workspace = resumed.workspaces[workspace.id];
    if (!workspace) throw new ScopeError('workspace_unassigned', 'The workspace was removed while waiting for the takeover to end.');
    assertConnected(workspace);
  }
  if (workspace.status === 'paused') throw pausedError(workspace);

  const admission = {
    startedAt,
    id: workspace.id,
    generation: workspace.generation,
    bounds: { ...workspace.bounds },
    workspace,
    leaseTtlMs: Math.max(120000, settingsOf(state || loadState()).leaseTtlMs)
  };

  // Execution lease.
  let lease = acquireLease(workspace.id, LEASE_HOLDER, admission.leaseTtlMs);
  if (!lease.ok && lease.lease) {
    activityWaiting(workspace, toolName, 'lease');
    await waitForState(s => {
      const current = s.workspaces[workspace.id]?.activeLease;
      return !leaseLive(current) || current.threadId === LEASE_HOLDER;
    }, Math.max(0, lease.lease.expiresAt - Date.now()) + 1500);
    lease = acquireLease(workspace.id, LEASE_HOLDER, admission.leaseTtlMs);
  }
  if (!lease.ok) throw leasedError(workspace, lease.lease);
  heldLeases.add(workspace.id);
  return admission;
}

const heldLeases = new Set();

// Keeps the lease alive across a long run_steps batch; fails if another
// thread took it over in the meantime.
function renewLease(admission) {
  const lease = acquireLease(admission.id, LEASE_HOLDER, admission.leaseTtlMs);
  if (!lease.ok) throw leasedError(admission.workspace, lease.lease);
}

// The ownership fence. Re-reads state.json and proves the workspace is still
// connected, active, on the same monitor and at the generation the call was
// admitted under. Callers run it synchronously right before writing input to
// the driver, after their last await, so nothing can change in between.
function assertOwnership(admission, where) {
  let state;
  try {
    state = loadState();
  } catch (error) {
    throw new ScopeError('workspace_state_unavailable',
      `${where}: workspace state could not be re-read (${error.message}); no input was sent.`, { workspace: admission.id });
  }
  const ws = state.workspaces[admission.id];
  if (!ws) throw new ScopeError('workspace_unassigned', `${where}: the workspace was removed; no input was sent.`, { workspace: admission.id });
  if (ws.assignedThreadId !== AGENT_ID || (ws.reservation && ws.reservation.pid !== process.pid)) throw new ScopeError('workspace_owner_changed', 'Workspace owner changed.');
  if (ws.connected === false) throw disconnectedError(ws);
  if (ws.status === 'takeover') {
    throw new ScopeError('workspace_takeover',
      `${where}: the user took over workspace "${ws.label}"; no further input was sent. Do not send GUI actions until the user returns it in Codex++ or with Ctrl+Alt+M.`,
      { workspace: ws.id, status: 'takeover' });
  }
  if (ws.status === 'paused') throw pausedError(ws);
  if (ws.generation !== admission.generation) {
    throw new ScopeError('ownership_generation_changed',
      `${where}: workspace "${ws.label}" changed hands since this call was admitted (generation ${admission.generation} -> ${ws.generation}); no further input was sent. Re-check the screen before retrying.`,
      { workspace: ws.id, admittedGeneration: admission.generation, generation: ws.generation });
  }
  if (!sameBounds(ws.bounds, admission.bounds)) {
    throw new ScopeError('workspace_display_changed',
      `${where}: the monitor for workspace "${ws.label}" moved or resized since this call was admitted; no further input was sent.`,
      { workspace: ws.id, bounds: ws.bounds });
  }
  if (!leaseLive(ws.activeLease) || ws.activeLease.threadId !== LEASE_HOLDER) throw leasedError(ws, ws.activeLease);
  return ws;
}

// ---------------------------------------------------------------------------
// Target resolution

function describeWorkspace(ws) {
  const b = ws.bounds;
  return `"${ws.label}" (${ws.display}, ${b.x},${b.y} ${b.width}x${b.height})`;
}

function rejectNameTargeting(obj, where) {
  if (!obj || typeof obj !== 'object') return;
  for (const key of ['app', 'window']) {
    if (obj[key] != null) {
      throw new ScopeError('name_targeting_forbidden',
        `${where} names a window by "${key}". Address windows by pid and window_id from list_windows so the workspace scope can be verified.`);
    }
  }
}

// Collect every window reference in one tool's arguments and reduce them to a
// single { pid, window_id } (either may be null). Conflicting references are refused.
function targetFromArgs(args, where) {
  if (args.scope === 'desktop') {
    throw new ScopeError('desktop_scope_forbidden', `${where} uses scope "desktop". Desktop coordinates can reach any monitor; use window scope with a workspace window.`);
  }
  const refs = [];
  if (args.target != null) {
    const t = args.target;
    if (!t || typeof t !== 'object' || t.kind !== 'window') {
      throw new ScopeError('desktop_scope_forbidden', `${where} targets a desktop. Only window targets inside the workspace are allowed.`);
    }
    refs.push({ pid: t.pid, window_id: t.window_id, from: 'target' });
  }
  if (args.pid != null || args.window_id != null) refs.push({ pid: args.pid, window_id: args.window_id, from: 'pid/window_id' });
  if (args.element_token != null) {
    const match = String(args.element_token).match(TOKEN_RE);
    const known = match && snapshotWindows.get(match[1]);
    if (!known) {
      throw new ScopeError('element_token_unverified',
        `${where} uses element_token "${args.element_token}" from a snapshot this workspace session did not take. Call get_window_state on a workspace window first.`);
    }
    refs.push({ ...known, from: 'element_token' });
  }
  let pid = null;
  let windowId = null;
  for (const ref of refs) {
    if (ref.pid != null) {
      if (pid != null && Number(pid) !== Number(ref.pid)) throw new ScopeError('conflicting_targets', `${where} names different pids (${pid} vs ${ref.pid} from ${ref.from}).`);
      pid = Number(ref.pid);
    }
    if (ref.window_id != null) {
      if (windowId != null && Number(windowId) !== Number(ref.window_id)) throw new ScopeError('conflicting_targets', `${where} names different windows (${windowId} vs ${ref.window_id} from ${ref.from}).`);
      windowId = Number(ref.window_id);
    }
  }
  return { pid, window_id: windowId };
}

function hasTarget(t) {
  return t.pid != null || t.window_id != null;
}

function usableWindow(w) {
  const b = windowBounds(w);
  return !w.minimized && b && b.width > 0 && b.height > 0 && b.x > -30000;
}

// Verify a resolved target lies on the workspace monitor.
async function assertInScope(target, workspace, where) {
  const live = await fetchLiveWindows(true);
  if (target.window_id != null) {
    const win = live.find(w => Number(w.window_id) === target.window_id);
    if (!win || !windowInWorkspace(win, workspace) || (target.pid != null && Number(win.pid) !== target.pid)) {
      throw new ScopeError('window_out_of_workspace_scope',
        `${where}: window ${target.window_id}${target.pid != null ? ` (pid ${target.pid})` : ''} is not a visible window inside workspace ${describeWorkspace(workspace)}.`,
        { workspace: workspace.id, bounds: workspace.bounds });
    }
    return { pid: Number(win.pid), window_id: Number(win.window_id) };
  }
  if (target.pid != null) {
    // pid alone lets the driver choose the window, so every visible window of
    // that process must be inside the workspace.
    const visible = live.filter(w => Number(w.pid) === target.pid && usableWindow(w));
    const inside = visible.filter(w => windowInWorkspace(w, workspace));
    if (!inside.length || inside.length !== visible.length) {
      throw new ScopeError(inside.length ? 'window_id_required' : 'window_out_of_workspace_scope',
        inside.length
          ? `${where}: pid ${target.pid} has windows outside workspace ${describeWorkspace(workspace)}; pass window_id.`
          : `${where}: pid ${target.pid} has no visible window inside workspace ${describeWorkspace(workspace)}.`,
        { workspace: workspace.id });
    }
    return { pid: target.pid, window_id: null };
  }
  throw new ScopeError('target_window_required', `${where} must name a window (pid + window_id) inside workspace ${describeWorkspace(workspace)}.`);
}

// set_window_frame may pull a window onto the workspace only when it is new:
// first listed by an inventory requested after this call's admission began
// (so absent from every earlier one), and on no other workspace. The frame
// check and the ownership fence still follow.
async function assertAdoptable(target, admission, refusal) {
  if (target.window_id == null) throw refusal;
  const win = (await fetchLiveWindows()).find(w => Number(w.window_id) === target.window_id);
  if (!win || !usableWindow(win) || (target.pid != null && Number(win.pid) !== target.pid)) throw refusal;
  if (!((windowFirstSeen?.get(target.window_id) ?? 0) >= admission.startedAt)) throw refusal;
  const others = Object.values(loadState().workspaces).filter(ws => ws.id !== admission.id);
  if (others.some(ws => windowInWorkspace(win, ws))) throw refusal;
  return { pid: Number(win.pid), window_id: Number(win.window_id) };
}

function enforceDelivery(args, tool, where) {
  if (args.delivery_mode === 'foreground') {
    throw new ScopeError('foreground_forbidden',
      `${where} requested delivery_mode "foreground". Workspace input is background-only; report the action as unsupported in the background instead of escalating.`);
  }
  if (DELIVERY_MODE_TOOLS.has(tool)) args.delivery_mode = 'background';
}

// ---------------------------------------------------------------------------
// run_steps: validated as a whole up front, then executed one step per driver
// call with the lease, window scope and ownership fence re-proved before each.

function stepParts(step, index) {
  if (!step || typeof step !== 'object') throw new ScopeError('invalid_step', `run_steps step ${index} is not an object.`);
  if (typeof step.tool === 'string') {
    if (step.args && typeof step.args === 'object') return { tool: step.tool, args: step.args };
    // {tool, <argument fields beside tool>}: the remaining keys are the arguments.
    return { tool: step.tool, args: step };
  }
  const toolKeys = Object.keys(step).filter(k => !STEP_META_KEYS.has(k));
  if (!toolKeys.length) return null; // a wait_for / expect-only step
  if (toolKeys.length !== 1) throw new ScopeError('invalid_step', `run_steps step ${index} names more than one tool.`);
  const args = step[toolKeys[0]];
  if (!args || typeof args !== 'object') throw new ScopeError('invalid_step', `run_steps step ${index} has no argument object.`);
  return { tool: toolKeys[0], args };
}

// Validates every step before any of them runs (an invalid batch has no side
// effects) and returns { defaultWindow, steps: [{ step, where, target }] }.
// target is the window the step acts on, or null for wait/expect-only steps
// and an untargeted move_cursor.
async function planRunSteps(args, workspace) {
  if (args.foreground_fallback === true) {
    throw new ScopeError('foreground_forbidden', 'run_steps requested foreground_fallback. Workspace input is background-only; a refused background step must be reported, not retried in the foreground.');
  }
  delete args.foreground_fallback;
  enforceDelivery(args, 'run_steps', 'run_steps');
  args.delivery_mode = 'background';
  rejectNameTargeting(args, 'run_steps');
  const defaults = targetFromArgs({ pid: args.pid, window_id: args.window_id }, 'run_steps defaults');
  let defaultWindow = null;
  if (hasTarget(defaults)) defaultWindow = await assertInScope(defaults, workspace, 'run_steps defaults');

  if (!Array.isArray(args.steps) || !args.steps.length) throw new ScopeError('invalid_step', 'run_steps requires a non-empty steps array.');
  const steps = [];
  for (let index = 0; index < args.steps.length; index++) {
    const step = args.steps[index];
    const where = `run_steps step ${index}`;
    const parts = stepParts(step, index);
    rejectNameTargeting(step.wait_for, `${where} wait_for`);
    for (const check of Array.isArray(step.expect) ? step.expect : []) rejectNameTargeting(check, `${where} expect`);
    if (!parts) {
      steps.push({ step, where, target: null });
      continue;
    }
    const { tool, args: stepArgs } = parts;
    if (FORBIDDEN_TOOLS.has(tool) || !RUN_STEP_TOOLS.has(tool)) throw new ScopeError('tool_forbidden_in_workspace', `${where} uses tool "${tool}", which run_steps may not run in a workspace.`);
    rejectNameTargeting(stepArgs, where);
    enforceDelivery(stepArgs, tool, where);
    const own = targetFromArgs(stepArgs, where);
    let target = null;
    if (hasTarget(own)) {
      await assertInScope(own, workspace, where);
      target = own;
    } else if (hasTarget(defaults)) {
      target = defaults;
    } else if (tool !== 'move_cursor') {
      throw new ScopeError('target_window_required', `${where} names no window and run_steps has no pid/window_id default.`);
    }
    steps.push({ step, where, target });
  }

  if (args.observe && typeof args.observe === 'object') {
    rejectNameTargeting(args.observe, 'run_steps observe');
    const observed = targetFromArgs(args.observe, 'run_steps observe');
    if (hasTarget(observed)) await assertInScope(observed, workspace, 'run_steps observe');
  }
  return { defaultWindow, steps };
}

// A step stops the batch when the driver reports it as an error, or its payload
// says it did not succeed (e.g. an unmet expect), as the driver's own batch would.
function stepFailure(response) {
  const failure = responseError(response);
  if (failure) return failure;
  const payload = payloadOf(response.result);
  if (payload && (payload.ok === false || payload.success === false)) {
    return String(payload.error || payload.message || 'the step reported failure').split('\n')[0];
  }
  return null;
}

function stepTimeoutMs(step) {
  const own = Number(step.timeout_ms);
  return STEP_TIMEOUT_MS + (Number.isFinite(own) && own > 0 ? own : 0);
}

function contentOf(result) {
  return Array.isArray(result?.content) ? result.content : [];
}

// The error result for a batch that stopped early: the reason first, then the
// driver's report of every step that did run.
function batchError(id, code, message, extra, results) {
  const summary = { error: code, message, ...extra };
  return {
    jsonrpc: '2.0',
    id,
    result: { isError: true, content: [{ type: 'text', text: JSON.stringify(summary, null, 2) }, ...results.flatMap(contentOf)] }
  };
}

async function executeRunSteps(msg, args, plan, admission) {
  // Batch-level arguments (window defaults, delivery_mode, ...) go with every
  // step; observe only with the last, as it describes the end state.
  const shared = { ...args };
  delete shared.steps;
  delete shared.observe;
  const observe = args.observe;
  const total = plan.steps.length;
  const results = [];
  for (let index = 0; index < total; index++) {
    const { step, where, target } = plan.steps[index];
    let workspace;
    try {
      renewLease(admission);
      if (target) await assertInScope(target, admission.workspace, where);
      workspace = assertOwnership(admission, where);
    } catch (error) {
      if (!(error instanceof ScopeError)) throw error;
      sendToClient(batchError(msg.id, error.code, error.message,
        { workspace: admission.id, ...error.extra, completed_steps: index, total_steps: total }, results));
      return;
    }

    const last = index === total - 1;
    const callArgs = { ...shared, steps: [step], ...(last && observe ? { observe } : {}) };
    driveBegin(workspace);
    let response;
    try {
      response = await childRequest('run_steps', callArgs, stepTimeoutMs(step));
    } finally {
      driveEnd(workspace);
      invalidateWindows();
    }

    const failure = stepFailure(response);
    if (failure) {
      if (response.result) results.push(response.result);
      sendToClient(batchError(msg.id, 'run_steps_step_failed', `${where} failed: ${failure}`,
        { workspace: admission.id, completed_steps: index, total_steps: total }, results));
      return;
    }
    results.push(response.result);
  }

  // The driver's reports of every step, in order; the structured payload is
  // the last step's (which carries observe).
  const lastResult = results[results.length - 1];
  sendToClient({
    jsonrpc: '2.0',
    id: msg.id,
    result: {
      content: results.flatMap(contentOf),
      ...(lastResult.structuredContent ? { structuredContent: lastResult.structuredContent } : {})
    }
  });
}

// ---------------------------------------------------------------------------
// launch_app: launch, wait for the new window, home it onto the workspace.

function launchName(args) {
  const raw = args.name ?? args.app_name ?? args.app ?? args.path ?? args.executable ?? args.bundle_id ?? null;
  if (typeof raw !== 'string' || !raw.trim()) return null;
  return path.win32.basename(raw.trim()).replace(/\.exe$/i, '').toLowerCase();
}

function appMatches(win, name) {
  return !!name && String(win.app_name || '').replace(/\.exe$/i, '').toLowerCase() === name;
}

// Prefers a new window of the launched pid, then a new window of the launched
// app (launchers often hand off to another process). Existing windows are never
// taken, so a launch can't pull one of the user's own windows off Main.
function pickLaunchedWindow(live, pid, name, before) {
  const fresh = live.filter(w => usableWindow(w) && (!before || !before.has(Number(w.window_id))));
  const byArea = list => list.sort((a, b) => {
    const ab = windowBounds(a);
    const bb = windowBounds(b);
    return bb.width * bb.height - ab.width * ab.height;
  })[0] || null;
  if (pid != null) {
    const own = fresh.filter(w => Number(w.pid) === pid);
    if (own.length) return byArea(own);
  }
  if (!before) return null;
  return byArea(fresh.filter(w => appMatches(w, name)));
}

function homeFrame(bounds, workspace) {
  const wb = workspace.bounds;
  const width = Math.min(Math.round(bounds.width), wb.width);
  const height = Math.min(Math.round(bounds.height), wb.height);
  return {
    x: Math.round(wb.x + (wb.width - width) / 2),
    y: Math.round(wb.y + (wb.height - height) / 2),
    width,
    height
  };
}

function frameFits(bounds, workspace) {
  return frameInWorkspace(bounds, workspace);
}

async function homeLaunchedWindow(admission, pid, name, before) {
  const workspace = admission.workspace;
  const deadline = Date.now() + LAUNCH_WINDOW_WAIT_MS;
  let win = null;
  while (!win && Date.now() < deadline) {
    await sleep(LAUNCH_POLL_MS);
    try { win = pickLaunchedWindow(await fetchLiveWindows(true), pid, name, before); } catch {}
  }
  if (!win) {
    return { pid, window_id: null, bounds: null, homed: false, homing_note: `No new window appeared within ${LAUNCH_WINDOW_WAIT_MS / 1000}s; call list_windows to find it.` };
  }
  const windowRef = { pid: Number(win.pid), window_id: Number(win.window_id) };
  let bounds = windowBounds(win);
  if (frameFits(bounds, workspace)) return { ...windowRef, bounds, homed: true, moved: false };

  const frame = homeFrame(bounds, workspace);
  for (let attempt = 0; attempt < 2; attempt++) {
    let owner;
    try {
      owner = assertOwnership(admission, 'launch_app homing');
    } catch (error) {
      if (!(error instanceof ScopeError)) throw error;
      return { ...windowRef, bounds, homed: false, homing_error: `${error.code}: ${error.message}` };
    }
    driveBegin(owner);
    let response;
    try {
      response = await childRequest('set_window_frame', { ...windowRef, ...frame }, INTERNAL_TIMEOUT_MS);
    } finally {
      driveEnd(owner);
    }
    const failure = responseError(response);
    if (failure) return { ...windowRef, bounds, homed: false, homing_error: failure };
    // Some apps restore their saved position right after showing; re-apply once.
    await sleep(400);
    let live = null;
    try { live = await fetchLiveWindows(true); } catch {}
    const now = live?.find(w => Number(w.window_id) === windowRef.window_id);
    bounds = now ? windowBounds(now) : frame;
    if (!now || frameFits(bounds, workspace)) return { ...windowRef, bounds, homed: true, moved: true };
  }
  return { ...windowRef, bounds, homed: false, homing_error: 'The window moved itself back off the workspace monitor.' };
}

function withPayload(result, payload) {
  const text = JSON.stringify(payload, null, 2);
  const content = Array.isArray(result.content) ? [...result.content] : [];
  const index = content.findIndex(c => c.type === 'text');
  if (index >= 0) content[index] = { ...content[index], text };
  else content.unshift({ type: 'text', text });
  return { ...result, content, ...(result.structuredContent ? { structuredContent: payload } : {}) };
}

async function handleLaunchApp(msg, args, admission) {
  let before = null;
  try { before = new Set((await fetchLiveWindows(true)).map(w => Number(w.window_id))); } catch {}
  let owner;
  try {
    owner = assertOwnership(admission, 'launch_app');
  } catch (error) {
    if (!(error instanceof ScopeError)) throw error;
    sendToClient(makeToolError(msg.id, error.code, error.message, { workspace: admission.id, ...error.extra }));
    return;
  }
  driveBegin(owner);
  let response;
  try {
    response = await childRequest(msg.params.name, args, LAUNCH_TIMEOUT_MS);
  } finally {
    driveEnd(owner);
  }
  if (responseError(response)) {
    sendToClient(response.error ? { jsonrpc: '2.0', id: msg.id, error: response.error } : { jsonrpc: '2.0', id: msg.id, result: response.result });
    return;
  }
  const payload = payloadOf(response.result) || {};
  const rawPid = Number(payload.pid ?? payload.process_id ?? payload.processId);
  const pid = Number.isFinite(rawPid) && rawPid > 0 ? rawPid : null;
  const homed = await homeLaunchedWindow(admission, pid, launchName(args), before);
  invalidateWindows();
  sendToClient({
    jsonrpc: '2.0',
    id: msg.id,
    result: withPayload(response.result, { ...payload, ...homed, workspace: admission.id })
  });
}

// ---------------------------------------------------------------------------
// MCP plumbing

function makeToolError(id, code, message, extra = {}) {
  return {
    jsonrpc: '2.0',
    id,
    result: { isError: true, content: [{ type: 'text', text: JSON.stringify({ error: code, message, ...extra }, null, 2) }] }
  };
}

function makeToolOk(id, payload) {
  return { jsonrpc: '2.0', id, result: { content: [{ type: 'text', text: JSON.stringify(payload, null, 2) }] } };
}

function publicWorkspace(ws) {
  return {
    id: ws.id,
    label: ws.label,
    routeApps: ws.routeApps || [],
    mode: ws.reservation?.mode || (ws.assignedThreadId ? 'persistent' : null),
    display: ws.display,
    bounds: ws.bounds,
    status: ws.status,
    connected: ws.connected !== false,
    generation: ws.generation,
    assignedThreadId: ws.assignedThreadId,
    assignedThreadTitle: ws.assignedThreadTitle || null,
    lease: leaseLive(ws.activeLease) ? ws.activeLease : null
  };
}

function summarizeWindow(w) {
  return { app_name: w.app_name, pid: w.pid, window_id: w.window_id, title: w.title, bounds: w.bounds || null };
}

function workspaceProperty() {
  return {
    type: 'string',
    pattern: '^[a-z][a-z0-9_-]{0,31}$',
    description: 'Stable workspace ID from workspace_catalog. Omit for automatic selection or the current assignment.'
  };
}

function statusNote(workspace, takeoverGraceMs) {
  if (workspace.connected === false) return 'The workspace monitor is disconnected; window tools are refused until it returns.';
  if (workspace.status === 'takeover') return `The user has taken over this workspace. GUI actions wait up to ${Math.round(takeoverGraceMs / 1000)}s for them to return, then fail with workspace_takeover.`;
  if (workspace.status === 'paused') return 'GUI actions are refused while the workspace is paused. Wait for the user to resume it.';
  return null;
}

const childRl = readline.createInterface({ input: child.stdout, crlfDelay: Infinity });
childRl.on('line', line => {
  if (!line.trim()) return;
  let msg;
  try {
    msg = JSON.parse(line);
  } catch {
    process.stderr.write('[agent-workspaces] ignored non-JSON driver output\n');
    return;
  }

  // Responses to the wrapper's own requests never reach the client, including
  // late ones whose request already timed out.
  if (typeof msg.id === 'string' && msg.id.startsWith(INTERNAL_ID_PREFIX)) {
    const internal = internalPending.get(msg.id);
    if (internal) {
      internalPending.delete(msg.id);
      clearTimeout(internal.timer);
      internal.resolve(msg);
    }
    return;
  }

  const meta = msg.id != null ? pendingRequests.get(msg.id) : null;
  if (meta) pendingRequests.delete(msg.id);

  if (meta?.method === 'initialize' && msg.result) {
    msg.result.serverInfo = {name:'agent-workspaces',version:'0.1.0'};
    msg.result.capabilities = {tools:{}};
    msg.result.instructions = LEGACY_BRIDGE ? 'Inspect existing workspaces with workspace_catalog. Existing monitor owners continue using the installed workspace tools.' : 'Use APIs or CLI for non-GUI tasks. For necessary GUI tasks, call workspace_catalog, reserve an empty existing workspace with workspace_acquire and a reason, inspect the workspace, then use only scoped window tools. Use wait for temporary contention. Use workspace_vm for Android tests. Release temporary reservations after closing or returning windows.';
  }
  if (meta?.method === 'tools/list' && Array.isArray(msg.result?.tools)) {
    const workspaceProp = workspaceProperty();
    const tools = msg.result.tools
      .filter(t => !LEGACY_BRIDGE && ALLOWED_TOOLS.has(t.name))
      .map(t => (t.inputSchema && typeof t.inputSchema === 'object'
        ? { ...t, inputSchema: { ...t.inputSchema, properties: { ...(t.inputSchema.properties || {}), workspace: workspaceProp } } }
        : t));
    tools.unshift({name:'workspace_catalog', description:'List workspace monitors and their availability. Use workspace_acquire to reserve an available monitor for a GUI task.', inputSchema:{type:'object',properties:{},additionalProperties:false}},
      {
        name:'workspace_acquire',
        description:'Reuse your workspace or reserve one empty display. Use pooled for temporary GUI tasks. Set wait to join the queue and retry while needed. Provision only for sustained GUI demand.',
        inputSchema:{type:'object',properties:{
          workspace:workspaceProp, reason:{type:'string',minLength:1},
          mode:{type:'string',enum:['pooled','dedicated']},
          wait:{type:'boolean'}, allowProvision:{type:'boolean'}
        },required:['reason'],additionalProperties:false}
      },
      {name:'workspace_cancel', description:'Leave the display queue.',inputSchema:{type:'object',properties:{},additionalProperties:false}},
      {name:'workspace_vm', description:'Manage a headless Android test VM or a configured dedicated Hyper-V guest. Android stop discards test changes. Hyper-V stop saves the guest for its owner.',
        inputSchema:{type:'object',properties:{provider:{type:'string',enum:['android','hyperv']},action:{type:'string',enum:['start','status','stop']},reason:{type:'string'}},required:['action'],additionalProperties:false}},
      {name:'workspace_release', description:'Release this agent’s workspace after its windows have been closed or moved out by the human.',inputSchema:{type:'object',properties:{},additionalProperties:false}});
    tools.unshift({
      name: 'workspace_status',
      description: `Report this thread's virtual-monitor workspace: assignment, monitor bounds, connection, pause/takeover status and ownership generation, execution lease, and the windows on that monitor. Start GUI dev servers through the ws-run launcher so their windows land on your workspace: node ${path.resolve(__dirname, '../cli/ws-run.cjs')} -- npm run dev`,
      inputSchema: { type: 'object', properties: { workspace: workspaceProp }, additionalProperties: false }
    });
    msg.result.tools = LEGACY_BRIDGE ? tools.filter(tool => ['workspace_catalog','workspace_status'].includes(tool.name)) : tools;
    sendToClient(msg);
    return;
  }

  if (meta?.toolName) {
    if (meta.driving) {
      driveEnd(meta.workspace);
      releaseLease(meta.workspace.id, LEASE_HOLDER);
      heldLeases.delete(meta.workspace.id);
    }
    activityEnd(meta.workspace);
    if (MUTATING_GUI_TOOLS.has(meta.toolName)) invalidateWindows();
  }

  if (meta?.toolName === 'list_windows' && meta.workspace && msg.result && !msg.result.isError) {
    const inventory = payloadOf(msg.result);
    if (!Array.isArray(inventory?.windows)) {
      sendToClient(makeToolError(msg.id, 'window_inventory_unavailable', 'The driver returned an unknown window inventory format.'));
      return;
    }
    const scoped = {
      windows: inventory.windows.filter(win => windowInWorkspace(win, meta.workspace)),
      workspace: publicWorkspace(meta.workspace)
    };
    msg.result = {structuredContent: scoped, content: [{type:'text', text:JSON.stringify(scoped)}]};
  }

  if (meta?.toolName === 'get_window_state' && meta.window && msg.result && !msg.result.isError) {
    const snapshotId = msg.result.structuredContent?.snapshot_id ?? firstTextJson(msg.result)?.value?.snapshot_id;
    rememberSnapshot(snapshotId, meta.window);
  }

  sendToClient(msg);
});

async function handleToolCall(msg) {
  const toolName = msg.params.name;
  const args = msg.params.arguments && typeof msg.params.arguments === 'object'
    ? JSON.parse(JSON.stringify(msg.params.arguments))
    : {};
  const explicitWorkspace = args.workspace;
  delete args.workspace;
  if (explicitWorkspace !== undefined && (typeof explicitWorkspace !== 'string' || !/^[a-z][a-z0-9_-]{0,31}$/.test(explicitWorkspace))) {
    throw new ScopeError('invalid_workspace', 'Use a workspace ID from workspace_catalog.');
  }

  let state;
  try {
    state = loadState();
  } catch (error) {
    sendToClient(makeToolError(msg.id, 'workspace_state_unavailable', `Workspace state could not be read (${error.message}). GUI tools are locked until it is repaired.`));
    return;
  }
  if (toolName === 'workspace_catalog') {
    const windows = await fetchLiveWindows(true).catch(() => null);
    const projects = new Set(Object.values(state.projects));
    const busy = protectedWork();
    const workspaces = workspaceIds(state).map(id => {
      const ws = state.workspaces[id];
      let availability = 'available';
      if (!ws.connected) availability = 'disconnected';
      else if (ws.status !== 'active') availability = ws.status;
      else if (ws.assignedThreadId) availability = ws.assignedThreadId === AGENT_ID ? 'owned' : 'assigned';
      else if (busy.has(id) || leaseLive(ws.activeLease)) availability = 'busy';
      else if (projects.has(id)) availability = 'project';
      else if (!windows) availability = 'unknown';
      else if (windows.some(win => windowInWorkspace({...win,minimized:false}, ws))) availability = 'occupied';
      else if (ws.routeApps?.length) availability = 'explicit-only';
      return {...publicWorkspace(ws), availability};
    });
    sendToClient(makeToolOk(msg.id, {agentId: AGENT_ID, legacyBridge: LEGACY_BRIDGE, workspaces,
      androidAvailable:android.enabled(), hypervConfigured:!!state.settings.hypervTemplate, queueDepth:(state.waiters || []).filter(t => t.until > Date.now() && alive(t.pid)).length,
      displayLimit:state.settings.maxVirtualDisplays || 0, provisioning:!!state.settings.allowAdapterReload}));
    return;
  }
  if (['workspace_acquire','workspace_release','workspace_vm','workspace_cancel'].includes(toolName)) {
    if (LEGACY_BRIDGE) throw new ScopeError('legacy_bridge', 'This compatibility connection is read-only.');
    const reason = typeof args.reason === 'string' ? args.reason.trim().slice(0,200) : '';
    if (toolName === 'workspace_vm') {
      let result;
      if (!['start','status','stop'].includes(args.action) || (args.action === 'start' && !reason)) {
        throw new ScopeError('invalid_vm_request','Specify status, stop or start with a task reason.');
      }
      if (args.provider === 'hyperv') result = await hyperv(AGENT_ID,args.action,reason);
      else if (args.provider !== undefined && args.provider !== 'android') throw new ScopeError('invalid_provider','Unknown VM provider.');
      else if (args.action === 'status') result = android.status(AGENT_ID);
      else if (args.action === 'start') result = android.start(AGENT_ID, reason);
      else result = await android.stop(AGENT_ID);
      sendToClient(makeToolOk(msg.id,result));
      return;
    }
    if (toolName === 'workspace_cancel') {
      updateState(current => {
        current.waiters = (current.waiters || []).filter(t => t.owner !== AGENT_ID);
      });
      sendToClient(makeToolOk(msg.id,{queued:false}));
      return;
    }
    const release = toolName === 'workspace_release';
    const mode = args.mode ?? 'pooled';
    if (!release && !reason) throw new ScopeError('reason_required','Describe the GUI task requiring a workspace.');
    if (!['pooled','dedicated'].includes(mode)) throw new ScopeError('invalid_mode','Choose pooled or dedicated.');
    const windows = await fetchLiveWindows(true);
    const result = allocate({owner:AGENT_ID, requested:explicitWorkspace, mode, reason,
      wait:args.wait === true, release, windows, snapshot:state});
    if (!result.workspace && !result.queued) throw new ScopeError('workspace_unavailable','No free matching workspace. Use wait to queue.');
    if (result.queued && args.allowProvision === true && args.wait === true && !explicitWorkspace) {
      result.provisioning = await provision(AGENT_ID,windows);
    }
    if (result.workspace) result.workspace = publicWorkspace(result.workspace);
    sendToClient(makeToolOk(msg.id,{agentId:AGENT_ID,...result}));
    return;
  }
  const resolved = resolveWorkspace(state, { explicitWorkspace, threadId: AGENT_ID });
  let workspace = resolved?.workspace || null;
  if (workspace && (workspace.assignedThreadId !== AGENT_ID || (explicitWorkspace && explicitWorkspace !== workspace.id))) workspace = null;

  if (workspace?.reservation && workspace.reservation.pid !== process.pid) {
    throw new ScopeError('workspace_session_changed','Reconnect through workspace_acquire before using an owned reservation.');
  }
  if (toolName === 'workspace_status') {
    const base = { agentId: AGENT_ID, legacyBridge: LEGACY_BRIDGE };
    if (!workspace) {
      sendToClient(makeToolOk(msg.id, {
        ...base,
        assigned: false,
        message: 'No virtual-monitor workspace is assigned to this agent. Use workspace_catalog and workspace_acquire, or an operator assignment.',
        availableWorkspaces: workspaceIds(state).map(id => publicWorkspace(state.workspaces[id]))
      }));
      return;
    }
    let windows = null;
    let windowsError = null;
    if (workspace.connected === false) {
      windowsError = 'The workspace monitor is disconnected.';
    } else {
      try { windows = (await fetchLiveWindows(true)).filter(w => windowInWorkspace(w, workspace)).map(summarizeWindow); }
      catch (error) { windowsError = error.message; }
    }
    const note = statusNote(workspace, settingsOf(state).takeoverGraceMs);
    sendToClient(makeToolOk(msg.id, {
      ...base,
      assigned: true,
      resolvedBy: resolved.source,
      workspace: publicWorkspace(workspace),
      scopedWindows: windows,
      ...(windowsError ? { windowsError } : {}),
      ...(note ? { note } : {})
    }));
    return;
  }

  let begun = false;
  try {
    if (LEGACY_BRIDGE || !ALLOWED_TOOLS.has(toolName)) {
      throw new ScopeError('tool_forbidden_in_workspace',
        `Tool "${toolName}" is not available in virtual-monitor workspaces: it can steal focus, reach global desktop/clipboard/driver state, or bypass window scoping.`);
    }

    const touchesWindows = WINDOW_TARGETED_TOOLS.has(toolName) || MUTATING_GUI_TOOLS.has(toolName) || toolName === 'list_windows'
      || ['pid', 'window_id', 'target', 'element_token'].some(k => args[k] != null) || args.scope === 'desktop';
    if (!workspace && touchesWindows) {
      throw new ScopeError('workspace_unassigned',
        'This Codex thread is not assigned to a virtual-monitor workspace. Use workspace_catalog and workspace_acquire, or an operator assignment.');
    }
    if (workspace && touchesWindows) assertConnected(workspace);

    // Every mutating call is admitted (and later fenced); admission implies a workspace.
    let admission = null;
    if (workspace && MUTATING_GUI_TOOLS.has(toolName)) {
      admission = await admitGuiCall(workspace, toolName);
      workspace = admission.workspace;
    }

    let window = null;
    let plan = null;
    if (workspace && toolName === 'run_steps') {
      plan = await planRunSteps(args, workspace);
      window = plan.defaultWindow;
    } else if (workspace && toolName !== 'list_windows' && toolName !== 'launch_app') {
      enforceDelivery(args, toolName, toolName);
      rejectNameTargeting(WINDOW_TARGETED_TOOLS.has(toolName) ? args : null, toolName);
      const target = targetFromArgs(args, toolName);
      if (hasTarget(target) || WINDOW_TARGETED_TOOLS.has(toolName)) {
        try {
          window = await assertInScope(target, workspace, toolName);
        } catch (error) {
          throw error;
        }
      }
      if (toolName === 'set_window_frame' && !frameInWorkspace(args, workspace)) {
        throw new ScopeError('frame_out_of_workspace_bounds',
          `Requested frame (${args.x},${args.y} ${args.width}x${args.height}) leaves workspace ${describeWorkspace(workspace)}.`,
          { workspace: workspace.id, bounds: workspace.bounds });
      }
    } else if (!workspace) {
      enforceDelivery(args, toolName, toolName);
    }

    // A single mutating tool is fenced here, after its last await and right
    // before it is written to the driver below. run_steps and launch_app fence
    // before each driver call they make.
    const direct = admission && toolName !== 'run_steps' && toolName !== 'launch_app';
    if (direct) assertOwnership(admission, toolName);

    if (workspace) {
      activityBegin(workspace, toolName, toolName === 'launch_app' ? launchName(args) : windowApp(window));
      begun = true;
    }

    // These handlers answer the client themselves; their finally ends the activity.
    if (toolName === 'launch_app' && admission) {
      begun = false;
      try { await handleLaunchApp(msg, args, admission); }
      finally { activityEnd(workspace); }
      return;
    }
    if (plan) {
      begun = false;
      try { await executeRunSteps(msg, args, plan, admission); }
      finally { activityEnd(workspace); }
      return;
    }

    pendingRequests.set(msg.id, {
      method: 'tools/call',
      toolName,
      workspace,
      window: window && window.window_id != null ? window : null,
      driving: !!direct
    });
    if (direct) driveBegin(workspace);
    sendToChild({ ...msg, params: { ...msg.params, arguments: args } });
  } catch (error) {
    if (workspace && heldLeases.has(workspace.id)) { releaseLease(workspace.id, LEASE_HOLDER); heldLeases.delete(workspace.id); }
    if (begun) activityEnd(workspace);
    else if (workspace && MUTATING_GUI_TOOLS.has(toolName)) publishActivity(workspace.id, { state: 'idle', tool: null, app: null, reason: null });
    if (!(error instanceof ScopeError)) throw error;
    sendToClient(makeToolError(msg.id, error.code, error.message, { workspace: workspace?.id, ...error.extra }));
  }
}

let callInFlight = false;
const clientRl = readline.createInterface({ input: process.stdin, crlfDelay: Infinity });
clientRl.on('line', line => {
  if (!line.trim()) return;
  let msg;
  try {
    msg = JSON.parse(line);
  } catch {
    return;
  }
  if (msg.method === 'tools/list') {
    pendingRequests.set(msg.id, { method: 'tools/list' });
    sendToChild(msg);
    return;
  }
  if (msg.method === 'tools/call' && typeof msg.params?.name === 'string') {
    if (callInFlight || [...pendingRequests.values()].some(p => p.toolName)) {
      sendToClient(makeToolError(msg.id, 'workspace_busy', 'Wait for the previous tool call to finish.'));
      return;
    }
    callInFlight = true;
    handleToolCall(msg).catch(error => {
      sendToClient(makeToolError(msg.id, error.code || 'workspace_wrapper_error', String(error?.message || error).split('\n')[0]));
    }).finally(() => { callInFlight = false; });
    return;
  }
  if (['initialize','notifications/initialized','ping'].includes(msg.method)) {
    if (msg.method === 'initialize') pendingRequests.set(msg.id,{method:'initialize'});
    sendToChild(msg);
  }
  else if (msg.id != null) sendToClient({jsonrpc:'2.0',id:msg.id,error:{code:-32601,message:'Unsupported method'}});
});
clientRl.on('close', () => child.kill());

process.on('exit', () => {
  // Preserve an operation's lease until its expiry if the driver did not settle.
});
process.on('SIGINT', () => { child.kill(); process.exit(0); });
process.on('SIGTERM', () => { child.kill(); process.exit(0); });
