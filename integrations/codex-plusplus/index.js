// SPDX-License-Identifier: MPL-2.0
'use strict';
// Agent Workspaces — renderer UI.
//   * Chat header toolbar button + menu: assign the open thread to a workspace,
//     pause / resume its agent, View screen / Take control / Return to Main through
//     WorkspaceSwitcher, open Live view, reset the layout.
//   * Live view dialog: background captures of every window on the virtual monitor,
//     composited at their real positions, plus the window list and switcher controls.
//   * Codex++ Settings → Agent Workspaces: status and controls for every monitor.
//   * Sidebar: a workspace badge on assigned project rows, and a "Workspace" item
//     in the project "…" menu and the thread context menu that opens a picker.
//     Threads without their own assignment inherit their project's workspace.
// All state lives in state.json and is changed only through main.cjs IPC, which is
// what mcp-wrapper.cjs reads on every tool call. main.cjs pushes "state" and
// "activity" whenever those files change, so the UI never polls for them.
let cleanup;

const STATUS_LABEL = { active: 'Agent active', paused: 'Paused', takeover: 'You’re in control' };
const STATUS_SHORT = { active: 'Active', paused: 'Paused', takeover: 'Control' };
const BUSY_FRESH_MS = 15000;   // a busy heartbeat older than this is stale (wrapper gone)
const WAITING_FRESH_MS = 30000;
const UUID_TAIL = /([0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})$/i;
const PROJECT_ROW = '[data-app-action-sidebar-project-row]';
const THREAD_ROW = '[data-app-action-sidebar-thread-row]';
const PROJECT_GROUP = '[data-sidebar-project-kind]';
const MENU_CONTEXT_TTL = 1500; // ms a sidebar interaction may wait for its DOM menu

const MONITOR = '<rect x="1.75" y="2.75" width="12.5" height="8.5" rx="1.5"/><path d="M5.5 13.75h5M8 11.25v2.5"/>';
const ICONS = {
  monitor: MONITOR,
  bring: '<path d="M9 2h5v5m0-5L7 9M6 3H3.5A1.5 1.5 0 0 0 2 4.5v8A1.5 1.5 0 0 0 3.5 14h8a1.5 1.5 0 0 0 1.5-1.5V10"/>',
  chevron: '<path d="m6 4 4 4-4 4"/>',
  check: '<path d="m3.5 8.25 3 3 6-6.75"/>',
  pause: '<path d="M6 4v8M10 4v8"/>',
  resume: '<path d="M5.5 3.75v8.5L12.25 8z"/>',
  takeover: '<circle cx="8" cy="5.25" r="2.5"/><path d="M3 13.5c.8-2.2 2.7-3.5 5-3.5s4.2 1.3 5 3.5"/>',
  view: '<path d="M1.5 8S3.9 3.5 8 3.5 14.5 8 14.5 8 12.1 12.5 8 12.5 1.5 8 1.5 8z"/><circle cx="8" cy="8" r="2"/>',
  layout: '<rect x="1.75" y="2.75" width="12.5" height="10.5" rx="1.5"/><path d="M6.25 2.75v10.5M6.25 8h8"/>',
  refresh: '<path d="M13.25 8A5.25 5.25 0 1 1 11.7 4.3M13.25 2.5v3.25H10"/>',
  close: '<path d="m4 4 8 8M12 4l-8 8"/>'
};

const STYLE = `
[data-qws-trigger],[data-qws-menu],[data-qws-dialog],.qws-settings,[data-qws-project-badge],[data-qws-native-item]{
  --qws-accent:var(--color-token-charts-blue,AccentColor);
  --qws-selected:color-mix(in srgb,var(--qws-accent) 16%,transparent);
  --qws-surface:var(--color-surface-elevated-secondary,Canvas);
  --qws-control:32px;--qws-radius:8px;--qws-gap:8px;
  --qws-active:var(--color-green-500,#00a240);--qws-paused:var(--color-yellow-500,#d99a1b);--qws-takeover:var(--color-red-500,#e02e2a);
  --qws-hover:var(--color-background-primary-ghost-hover,rgb(255 255 255 / .08));
  --qws-fill:color-mix(in srgb,currentColor 7%,transparent);--qws-fill-hover:color-mix(in srgb,currentColor 12%,transparent);
}
.qws-icon{width:16px;height:16px;flex:none;fill:none;stroke:currentColor;stroke-width:1.25;stroke-linecap:round;stroke-linejoin:round}
.qws-dot{width:6px;height:6px;border-radius:50%;flex:none;background:var(--qws-active)}
.qws-dot[data-status="paused"]{background:var(--qws-paused)}
.qws-dot[data-status="takeover"]{background:var(--qws-takeover)}
.qws-dot[data-activity="busy"]{background:var(--qws-accent)}
.qws-dot[data-activity="waiting"]{background:var(--qws-paused)}
.qws-activity{font-size:var(--text-xs,12px);color:var(--color-text-tertiary);line-height:1.35}
.qws-muted{color:var(--color-text-secondary)}
.qws-faint{color:var(--color-text-tertiary)}
.qws-truncate{min-width:0;overflow:hidden;text-overflow:ellipsis;white-space:nowrap}

/* Toolbar trigger: inherits the native toolbar button classes; only the label variant is adjusted. */
button[data-qws-trigger]{display:inline-flex;align-items:center;justify-content:center;gap:6px}
button[data-qws-trigger][data-assigned]{width:auto;aspect-ratio:auto;padding-inline:6px 8px}
button[data-qws-trigger] .qws-trigger-label{font-size:var(--text-sm,13px);font-weight:500;line-height:18px}
button[data-qws-trigger][hidden]{display:none}
button[data-qws-trigger].qws-fallback{height:28px;min-width:28px;border:0;border-radius:var(--radius-md,8px);background:transparent;color:var(--color-text);cursor:pointer}
button[data-qws-trigger].qws-fallback:hover,button[data-qws-trigger].qws-fallback[data-state="open"]{background:var(--qws-hover)}

[data-qws-menu]{position:fixed;inset:auto;margin:0;width:min(304px,calc(100dvw - 16px));max-height:calc(100dvh - 16px);
  box-sizing:border-box;overflow:auto;padding:6px;border:1px solid var(--color-border);border-radius:14px;
  background:var(--qws-surface);color:var(--color-text);box-shadow:0 10px 30px -10px rgb(0 0 0/.28);
  font:inherit;font-size:var(--text-sm,13px);scrollbar-width:thin}
[data-qws-menu] .qws-menu-head{display:flex;flex-direction:column;gap:4px;padding:8px 10px}
[data-qws-menu] .qws-head-row{display:flex;align-items:center;gap:8px;min-width:0}
[data-qws-menu] .qws-eyebrow{font-size:11px;font-weight:500;color:var(--color-text-tertiary)}
[data-qws-menu] .qws-menu-title{flex:1;min-width:0;font-weight:600;line-height:1.35}
[data-qws-menu] .qws-label{padding:10px 10px 4px;font-size:12px;font-weight:600;
  color:var(--color-text-tertiary)}
[data-qws-menu] .qws-sep{height:1px;margin:5px 6px;background:var(--color-border)}
[data-qws-menu] .qws-item{width:100%;min-height:36px;padding:8px 10px;border:0;border-radius:var(--qws-radius);background:transparent;color:inherit;
  display:flex;align-items:center;gap:10px;text-align:start;font:inherit;font-size:var(--text-sm,13px);line-height:1.35;cursor:pointer;
  transition:background-color .1s ease}
[data-qws-menu] .qws-item:hover:not(:disabled),[data-qws-menu] .qws-item:focus-visible{background:var(--qws-hover);outline:none}
[data-qws-menu] .qws-item:disabled{cursor:default;opacity:.45}
[data-qws-menu] .qws-item[aria-checked="true"]{background:var(--qws-selected)}
[data-qws-menu] .qws-item-icon{width:16px;height:16px;flex:none;display:inline-flex;align-items:center;justify-content:center;
  color:var(--color-text-tertiary)}
[data-qws-menu] .qws-item[aria-checked="true"] .qws-item-icon{color:var(--color-text)}
[data-qws-menu] .qws-item-body{min-width:0;flex:1;display:flex;flex-direction:column;gap:1px}
[data-qws-menu] .qws-item-titleline{display:flex;align-items:center;gap:6px;min-width:0}
[data-qws-menu] .qws-item-title{min-width:0;overflow:hidden;text-overflow:ellipsis;white-space:nowrap}
[data-qws-menu] .qws-item[aria-checked="true"] .qws-item-title{font-weight:600}
[data-qws-menu] .qws-item-sub{font-size:var(--text-xs,12px);color:var(--color-text-tertiary);line-height:1.35;
  overflow:hidden;text-overflow:ellipsis;white-space:nowrap}
[data-qws-menu] .qws-checkmark{width:16px;height:16px;flex:none;display:inline-flex;align-items:center;justify-content:center;
  color:var(--color-text);opacity:0;transition:opacity .1s ease}
[data-qws-menu] .qws-item[aria-checked="true"] .qws-checkmark{opacity:1}
[data-qws-menu] .qws-badge{flex:none;font-size:10.5px;font-weight:600;line-height:1;padding:3px 6px;border-radius:999px;
  background:color-mix(in srgb,currentColor 12%,transparent);color:var(--color-text-secondary)}
[data-qws-menu] .qws-badge[data-status="paused"]{color:var(--qws-paused)}
[data-qws-menu] .qws-badge[data-status="takeover"]{color:var(--qws-takeover)}
[data-qws-menu] .qws-item[data-danger="true"]:hover:not(:disabled),
[data-qws-menu] .qws-item[data-danger="true"]:focus-visible{background:color-mix(in srgb,var(--qws-takeover) 14%,transparent)}
[data-qws-menu] .qws-note{padding:4px 10px 8px;font-size:var(--text-xs,12px);color:var(--color-text-tertiary);line-height:1.45}
[data-qws-picker]{width:min(284px,calc(100dvw - 16px))}
.qws-error{color:var(--qws-takeover);font-size:var(--text-xs,12px);line-height:1.45}

/* Sidebar project badge: same footprint as the native sidebar icon buttons. */
[data-qws-project-badge]{flex:none;margin-inline-start:auto;margin-inline-end:calc(var(--spacing,4px)*1.5);width:24px;height:24px;
  display:inline-flex;align-items:center;justify-content:center;padding:0;border:0;border-radius:var(--radius-md,8px);
  background:transparent;color:var(--color-text-secondary);cursor:pointer}
[data-qws-project-badge]:hover{color:var(--color-text-default,var(--color-text));background:var(--qws-hover)}
[data-qws-project-badge][data-status="paused"]{color:var(--qws-paused)}
[data-qws-project-badge][data-status="takeover"]{color:var(--qws-takeover)}
[data-qws-project-badge]:focus-visible{outline:2px solid var(--color-ring);outline-offset:2px}
[data-qws-project-badge] + [data-quartz-brief-button]{margin-inline-start:0}

/* Item injected into Codex's own menus: native classes, plus a trailing value. */
[data-qws-native-item] .qws-native-value{margin-inline-start:auto;padding-inline-start:12px;display:inline-flex;align-items:center;gap:2px;
  color:var(--color-text-tertiary);white-space:nowrap}
[data-qws-native-item] .qws-native-value .qws-icon{width:14px;height:14px}
[data-qws-menu] .qws-error{padding:4px 10px 8px}

/* Buttons used in the dialog and settings page. */
.qws-btn{height:var(--qws-control);padding:0 12px;display:inline-flex;align-items:center;gap:var(--qws-gap);border:0;border-radius:var(--qws-radius);transition:background-color .12s ease;
  background:var(--qws-fill);color:var(--color-text);font:inherit;font-size:var(--text-sm,13px);font-weight:500;white-space:nowrap;cursor:pointer}
.qws-btn:hover:not(:disabled){background:var(--qws-fill-hover)}
.qws-btn[data-primary]{background:var(--qws-selected);font-weight:600}
.qws-btn[data-primary]:hover:not(:disabled){background:color-mix(in srgb,var(--qws-accent) 24%,transparent)}
.qws-btn[data-danger]:hover:not(:disabled){background:color-mix(in srgb,var(--qws-takeover) 14%,transparent)}
.qws-btn:disabled{opacity:.45;cursor:default}
.qws-btn.qws-ghost{background:transparent}
.qws-btn.qws-ghost:hover:not(:disabled){background:var(--qws-hover)}
.qws-btn.qws-icon-only{width:var(--qws-control);padding:0;justify-content:center}
.qws-btn:focus-visible,[data-qws-menu] .qws-item:focus-visible,button[data-qws-trigger]:focus-visible{outline:2px solid var(--color-ring);outline-offset:1px}
.qws-pill{display:inline-flex;align-items:center;gap:6px;height:22px;padding:0 4px;
  font-size:var(--text-xs,12px);font-weight:500;color:var(--color-text-secondary);white-space:nowrap}

/* Live view dialog. */
dialog[data-qws-dialog]{width:min(1100px,calc(100vw - 48px));max-height:calc(100dvh - 48px);padding:0;margin:auto;border:0;overflow:auto;
  border-radius:var(--radius-3xl,20px);background:var(--qws-surface);color:var(--color-text);
  box-shadow:var(--shadow-lg),0 0 0 .5px var(--color-border);font:inherit;font-size:var(--text-sm,13px)}
dialog[data-qws-dialog]::backdrop{background:rgb(0 0 0 / .4)}
[data-qws-dialog] .qws-dlg{padding:20px 24px 24px;display:flex;flex-direction:column;gap:16px}
[data-qws-dialog] .qws-dlg-head{display:flex;align-items:center;gap:12px}
[data-qws-dialog] h2{margin:0;font-size:18px;font-weight:600;line-height:1.3;overflow-wrap:anywhere}
[data-qws-dialog] .qws-dlg-title{min-width:0;flex:1;display:flex;flex-direction:column;gap:2px}
.qws-monitor{position:relative;width:100%;overflow:hidden;border-radius:12px;background:var(--qws-fill);box-shadow:0 0 0 .5px var(--color-border)}
.qws-monitor:has(img,.qws-missing){background:#0d0d0e}
.qws-monitor img{position:absolute;display:block;object-fit:fill;pointer-events:none;transition:outline-color .12s ease;outline:2px solid transparent;outline-offset:-2px}
.qws-monitor img[data-highlight]{outline-color:var(--color-token-charts-blue,#0285ff)}
.qws-monitor .qws-missing{position:absolute;display:grid;place-items:center;border:1px dashed var(--color-border);color:#d2d5dc;font-size:var(--text-xs,12px)}
.qws-monitor .qws-monitor-empty{position:absolute;inset:0;display:grid;place-items:center;color:var(--color-text-secondary)}
.qws-callout .qws-row-actions{display:grid;grid-template-columns:repeat(auto-fit,minmax(125px,1fr))}
.qws-callout .qws-btn{justify-content:center;padding-inline:6px}
.qws-callout .qws-btn[data-primary]{grid-column:1/-1;height:36px}
.qws-error:empty{display:none}
[data-qws-dialog] .qws-dlg-grid{display:grid;grid-template-columns:minmax(0,1fr) minmax(260px,30%);gap:24px;align-items:start}
.qws-list{display:flex;flex-direction:column;max-height:32dvh;overflow:auto}
.qws-list-row{display:flex;align-items:center;gap:12px;padding:8px;min-height:40px;border-radius:var(--qws-radius)}
.qws-list-row:focus-visible{outline:2px solid var(--qws-accent);outline-offset:-2px}
.qws-list-row:hover{background:var(--qws-hover)}
.qws-list-main{min-width:0;flex:1;display:flex;flex-direction:column;gap:1px}
.qws-section-label{font-size:var(--text-xs,12px);font-weight:500;color:var(--color-text-tertiary);margin:0 0 8px}
.qws-callout{padding:0;display:flex;flex-direction:column;gap:10px;line-height:1.5}
.qws-row-actions{display:flex;flex-wrap:wrap;gap:var(--qws-gap)}
[data-qws-dialog] .qws-dlg-foot{display:flex;align-items:center;gap:12px;color:var(--color-text-tertiary);font-size:var(--text-xs,12px)}
.qws-switch{display:inline-flex;align-items:center;gap:8px;cursor:pointer;color:var(--color-text-secondary);font-size:var(--text-xs,12px);border:0;background:none;padding:0;font:inherit}
.qws-switch-track{width:28px;height:16px;border-radius:999px;background:color-mix(in srgb,currentColor 25%,transparent);position:relative;transition:background .15s ease}
.qws-switch-track::after{content:"";position:absolute;top:2px;left:2px;width:12px;height:12px;border-radius:50%;background:#fff;transition:transform .15s ease}
.qws-switch[aria-checked="true"] .qws-switch-track{background:var(--color-token-charts-blue,#0285ff)}
.qws-switch[aria-checked="true"] .qws-switch-track::after{transform:translateX(12px)}
@media (max-width:860px){[data-qws-dialog] .qws-dlg-grid{grid-template-columns:1fr}}

/* Settings page. */
.qws-settings{display:flex;flex-direction:column;gap:24px}
.qws-settings .qws-page-head{display:flex;flex-direction:column;gap:4px}
.qws-preview{min-width:0}
.qws-preview .qws-section-label{margin-top:16px}
.qws-settings .qws-page-title{font-size:20px;font-weight:600;letter-spacing:-.02em}
.qws-settings section{border-top:1px solid var(--color-border);padding-top:20px}
.qws-settings .qws-ws-head,.qws-card-row,.qws-dlg-foot{flex-wrap:wrap}
.qws-card-label{flex:1 1 170px;overflow-wrap:anywhere}
.qws-settings .qws-ws-head{display:flex;align-items:baseline;gap:8px;margin:0 0 8px}
.qws-settings .qws-ws-name{font-size:16px;font-weight:600;overflow-wrap:anywhere}
.qws-card{display:flex;flex-direction:column}
.qws-card-row{display:flex;align-items:center;justify-content:space-between;gap:16px;padding:14px 0}
.qws-card-row + .qws-card-row{border-top:.5px solid var(--color-border)}
.qws-card-label{min-width:0;display:flex;flex-direction:column;gap:2px}
.qws-settings .qws-ws-delete{margin-inline-start:auto;height:22px;padding:0 8px;font-size:var(--text-xs,12px)}
.qws-settings .qws-ws-delete[data-confirm]{color:var(--qws-takeover)}
.qws-card-row.qws-add{justify-content:flex-start;gap:8px}
.qws-field{height:var(--qws-control);max-width:100%;min-width:0;padding:0 8px;border:.5px solid var(--color-border);border-radius:var(--radius-md,8px);
  background:transparent;color:var(--color-text);font:inherit;font-size:var(--text-sm,13px)}
.qws-add input.qws-field{flex:1}
.qws-field:focus-visible{outline:2px solid var(--color-ring);outline-offset:1px}
@media (prefers-reduced-motion:reduce){
  .qws-btn,.qws-monitor img,.qws-switch-track,.qws-switch-track::after,[data-qws-menu] .qws-item,[data-qws-menu] .qws-checkmark{transition:none}
}
@media (forced-colors:active){
  [data-qws-menu],dialog[data-qws-dialog]{background:Canvas;color:CanvasText;border:1px solid CanvasText;box-shadow:none}
  .qws-btn,.qws-switch-track{border:1px solid ButtonText}
  [data-qws-menu] .qws-item[aria-checked="true"]{outline:1px solid Highlight;outline-offset:-1px}
  .qws-dot{border:1px solid CanvasText}
}

`;

function icon(name) {
  const svg = document.createElementNS('http://www.w3.org/2000/svg', 'svg');
  svg.setAttribute('viewBox', '0 0 16 16');
  svg.setAttribute('aria-hidden', 'true');
  svg.setAttribute('class', 'qws-icon');
  svg.innerHTML = ICONS[name] || ICONS.monitor;
  return svg;
}

// Workspaces left to right by monitor position (main.cjs supplies the order).
function workspaceIds(state) {
  if (!state?.workspaces) return [];
  const order = Array.isArray(state.order) ? state.order.filter(id => state.workspaces[id]) : [];
  return order.length ? order : Object.keys(state.workspaces);
}

// Tiny DOM builder. Dynamic strings only ever go through textContent/attributes.
function h(tag, props, ...children) {
  const node = document.createElement(tag);
  for (const [key, value] of Object.entries(props || {})) {
    if (value == null || value === false) continue;
    if (key === 'class') node.className = value;
    else if (key === 'text') node.textContent = value;
    else if (key === 'dataset') Object.assign(node.dataset, value);
    else if (key === 'style') Object.assign(node.style, value);
    else if (key.startsWith('on')) node.addEventListener(key.slice(2), value);
    else node.setAttribute(key, value === true ? '' : String(value));
  }
  for (const child of children.flat(Infinity)) if (child != null && child !== false) node.append(child);
  return node;
}

function normalizeThreadId(value) {
  const raw = String(value || '').trim();
  const match = raw.match(UUID_TAIL);
  return match ? match[1].toLowerCase() : raw || null;
}

function errorText(error) {
  return String(error?.message || error).replace(/^Error invoking remote method '[^']+': (Error: )?/, '');
}

function displayName(ws) {
  return String(ws.display || '').replace(/^\\\\\.\\/, '');
}

function wsMeta(ws) {
  return `${displayName(ws)} · ${ws.bounds.width} × ${ws.bounds.height}`;
}

function mount(api) {
  let alive = true;
  const style = h('style', { text: STYLE });
  document.head.append(style);

  // ---------------------------------------------------------------------------
  // Store

  const store = { state: null, activity: {}, error: null, listeners: new Set() };
  let lastThread = null;

  function emit() {
    for (const listener of [...store.listeners]) listener();
  }
  function subscribe(listener) {
    store.listeners.add(listener);
    return () => store.listeners.delete(listener);
  }
  // Light reads (no window inventory) keep the last known windows/driver status.
  function accept(next, withWindows) {
    if (!withWindows && store.state) {
      for (const id of Object.keys(next.workspaces || {})) {
        if (next.workspaces[id].windows == null) next.workspaces[id].windows = store.state.workspaces[id]?.windows ?? null;
      }
      if (!next.cua?.checked) next.cua = store.state.cua;
    }
    store.state = next;
    if (next.activity) store.activity = next.activity;
    store.error = null;
    scheduleActivityExpiry();
    emit();
  }

  // Live agent activity, as published by mcp-wrapper.cjs.
  // Returns { state: 'busy'|'waiting'|'idle', tool, app, reason }.
  function activityFor(workspaceId) {
    const entry = store.activity?.[workspaceId];
    const age = entry ? Date.now() - Number(entry.at || 0) : Infinity;
    if (entry?.state === 'busy' && age < BUSY_FRESH_MS) return { ...entry, state: 'busy' };
    if (entry?.state === 'waiting' && age < WAITING_FRESH_MS) return { ...entry, state: 'waiting' };
    return { state: 'idle' };
  }
  function activityText(ws) {
    if (ws.status === 'takeover') return 'You have control';
    if (ws.status === 'paused') return 'Paused';
    const a = activityFor(ws.id);
    if (a.state === 'busy') return `Working · ${a.tool || 'tool'}${a.app ? ` → ${a.app}` : ''}`;
    if (a.state === 'waiting') return a.reason === 'lease' ? 'Waiting for another thread' : 'Waiting for you to return';
    return 'Idle';
  }
  // A busy entry with no follow-up heartbeat goes stale; repaint when it does.
  let activityExpiry = null;
  function scheduleActivityExpiry() {
    clearTimeout(activityExpiry);
    let next = Infinity;
    for (const entry of Object.values(store.activity || {})) {
      const fresh = entry?.state === 'busy' ? BUSY_FRESH_MS : entry?.state === 'waiting' ? WAITING_FRESH_MS : 0;
      const left = Number(entry?.at || 0) + fresh - Date.now();
      if (left > 0) next = Math.min(next, left);
    }
    if (next !== Infinity) activityExpiry = setTimeout(() => { if (alive) emit(); }, next + 50);
  }
  function acceptActivity(next) {
    store.activity = next && typeof next === 'object' ? next : {};
    scheduleActivityExpiry();
    emit();
  }
  const offState = api.ipc.on('state', next => { if (alive && next?.workspaces) accept(next, false); });
  const offActivity = api.ipc.on('activity', next => { if (alive) acceptActivity(next); });
  async function refresh(withWindows = false) {
    try {
      const next = await api.ipc.invoke('getState', { windows: withWindows });
      if (alive) accept(next, withWindows);
    } catch (error) {
      if (!alive) return;
      store.error = errorText(error);
      api.log.warn('getState failed:', store.error);
      emit();
    }
  }
  async function assign(thread, workspaceId) {
    accept(await api.ipc.invoke('assign', { threadId: thread.id, title: thread.title, workspaceId }), false);
  }
  async function setStatus(workspaceId, status) {
    accept(await api.ipc.invoke('setStatus', { workspaceId, status }), false);
  }
  async function resetLayout(workspaceId) {
    await api.ipc.invoke('launchLayout', { workspaceId });
    setTimeout(() => { if (alive) void refresh(true); }, 2500);
  }
  async function assignProject(project, workspaceId) {
    accept(await api.ipc.invoke('assignProject', { projectId: project.id, workspaceId }), false);
  }
  // View screen / Take control / Return to Main run in WorkspaceSwitcher.exe; the state
  // change it writes comes back through the "state" push.
  async function switcher(action, workspaceId) {
    await api.ipc.invoke('switcher', { action, workspaceId });
  }
  function workspaceForThread(threadId) {
    const id = store.state?.threads?.[threadId];
    return id ? store.state.workspaces[id] : null;
  }
  function projectWorkspace(projectId) {
    const id = projectId ? store.state?.projects?.[projectId] : null;
    return id ? store.state.workspaces[id] : null;
  }
  function threadProjectId(thread) {
    return thread.projectId || store.state?.threadProjects?.[thread.id] || null;
  }
  // The workspace a thread's agents act on: its own, else its project's default.
  function resolveThread(thread) {
    const own = workspaceForThread(thread.id);
    if (own) return { ws: own, source: 'thread' };
    const inherited = projectWorkspace(threadProjectId(thread));
    return inherited ? { ws: inherited, source: 'project' } : null;
  }

  // ---------------------------------------------------------------------------
  // Sidebar rows

  function projectFromRow(row) {
    const id = row?.dataset.appActionSidebarProjectId;
    return id ? { kind: 'project', id, title: row.dataset.appActionSidebarProjectLabel || 'Project' } : null;
  }
  // A project group counts only if it holds exactly one project row.
  function singleProjectRow(group) {
    const rows = group ? group.querySelectorAll(PROJECT_ROW) : [];
    return rows.length === 1 ? rows[0] : null;
  }
  function threadFromRow(row) {
    const id = normalizeThreadId(row?.dataset.appActionSidebarThreadId);
    if (!id) return null;
    const projectRow = singleProjectRow(row.closest(PROJECT_GROUP));
    return {
      kind: 'thread', id,
      title: row.dataset.appActionSidebarThreadTitle || null,
      projectId: projectRow?.dataset.appActionSidebarProjectId || null
    };
  }

  // ---------------------------------------------------------------------------
  // Open thread detection (sidebar selection, then the open composer).

  function currentThread() {
    const row = document.querySelector(`${THREAD_ROW}[data-app-action-sidebar-thread-selected="true"]`);
    const selected = threadFromRow(row);
    if (selected) return selected;
    const scope = document.querySelector('[data-app-shell-active-page="true"]') || document;
    const composer = [...scope.querySelectorAll('[data-above-composer-conversation-id]')].find(n => n.getClientRects().length);
    if (composer) {
      const title = document.querySelector('[data-app-shell-header-toolbar] [class*="text-conversation-title"]')?.textContent?.trim();
      return { kind: 'thread', id: normalizeThreadId(composer.dataset.aboveComposerConversationId), title: title || null, projectId: null };
    }
    return null;
  }

  // ---------------------------------------------------------------------------
  // Shared action runner: disables the surface's buttons and reports failures inline.

  async function run(surface, errorSlot, task) {
    const buttons = [...surface.querySelectorAll('button:not(:disabled)')].filter(b => !b.closest('[data-qws-keep-enabled]'));
    buttons.forEach(b => { b.disabled = true; });
    errorSlot.textContent = '';
    try {
      await task();
    } catch (error) {
      const message = errorText(error);
      api.log.warn(message);
      errorSlot.textContent = message;
    } finally {
      buttons.forEach(b => { if (b.isConnected) b.disabled = false; });
    }
  }

  // Pause / resume write state.json directly; View screen, Take control and
  // Return to Main go to WorkspaceSwitcher, which writes the status. Nothing moves.
  function statusActions(ws, surface, errorSlot, { compact = false } = {}) {
    const make = (label, iconName, task, danger = false) => h('button', {
      type: 'button',
      class: compact ? 'qws-item' : 'qws-btn',
      role: compact ? 'menuitem' : null,
      dataset: danger ? { danger: 'true' } : iconName === 'bring' ? { primary: '' } : null,
      disabled: store.state?.switcher === false && task.switcher ? true : null,
      title: store.state?.switcher === false && task.switcher ? 'WorkspaceSwitcher is not installed' : null,
      onclick: () => run(surface, errorSlot, async () => {
        await task.run();
        if (compact && task.switcher && menu.matches(':popover-open')) menu.hidePopover();
      })
    }, icon(iconName), compact
      ? h('span', { class: 'qws-item-body' }, h('span', { class: 'qws-item-title', text: label }))
      : label);
    const peek = make('View screen', 'view', { switcher: true, run: () => switcher('peek', ws.id) });
    const takeOver = make('Take control', 'takeover', { switcher: true, run: () => switcher('control', ws.id) }, true);
    if (ws.status === 'takeover') return [make('Return to Main', 'resume', { switcher: true, run: () => switcher('main', ws.id) }), peek];
    const toggle = ws.status === 'active'
      ? make('Pause agent', 'pause', { run: () => setStatus(ws.id, 'paused') })
      : make('Resume agent', 'resume', { run: () => setStatus(ws.id, 'active') });
    const bring = make('Bring to Main', 'bring', { switcher: true, run: () => switcher('pick', ws.id) });
    return [bring, toggle, peek, takeOver];
  }

  // ---------------------------------------------------------------------------
  // Shared menu pieces (toolbar menu and sidebar picker)

  // Radio list for a thread ({ kind: 'thread' }) or project ({ kind: 'project' }):
  // leading icon, one title line (with a status chip only when not active), and
  // a single trailing check for the current selection.
  function workspaceOptions(target, choose) {
    const state = store.state;
    const isProject = target.kind === 'project';
    const current = (isProject ? state.projects?.[target.id] : state.threads?.[target.id]) || null;
    const radio = (id, iconName, label, sub, badge) => h('button', {
      type: 'button', class: 'qws-item', role: 'menuitemradio', 'aria-checked': String(current === id), onclick: () => choose(id)
    },
    h('span', { class: 'qws-item-icon' }, icon(iconName)),
    h('span', { class: 'qws-item-body' },
      h('span', { class: 'qws-item-titleline' },
        h('span', { class: 'qws-item-title', text: label }),
        badge ? h('span', { class: 'qws-badge', dataset: { status: badge.status }, text: badge.text }) : null),
      sub ? h('span', { class: 'qws-item-sub', text: sub }) : null),
    h('span', { class: 'qws-checkmark' }, icon('check')));

    const workspaces = workspaceIds(state).map(id => {
      const ws = state.workspaces[id];
      const owner = !isProject && ws.assignedThreadId && ws.assignedThreadId !== target.id ? (ws.assignedThreadTitle || 'another thread') : null;
      const badge = ws.status === 'active' ? null : { status: ws.status, text: STATUS_SHORT[ws.status] };
      return radio(id, id, ws.label, owner ? `In use by “${owner}”` : `${displayName(ws)} · ${ws.bounds.width}×${ws.bounds.height}`, badge);
    });
    if (isProject) {
      return h('div', { role: 'group', 'aria-label': 'Project workspace' },
        radio(null, 'monitor', 'None', 'Threads keep their own assignment'), workspaces);
    }
    const projectId = threadProjectId(target);
    const inherited = projectWorkspace(projectId);
    const none = projectId
      ? radio(null, 'layout', 'Project default', inherited ? `Inherit ${inherited.label}` : 'Project has no workspace')
      : radio(null, 'monitor', 'No workspace', 'This thread stays unassigned');
    return h('div', { role: 'group', 'aria-label': 'Thread workspace' }, workspaces, none);
  }

  function menuHead(eyebrow, title, trailing) {
    return h('div', { class: 'qws-menu-head' },
      h('span', { class: 'qws-eyebrow', text: eyebrow }),
      h('div', { class: 'qws-head-row' },
        h('span', { class: 'qws-menu-title qws-truncate', text: title }),
        trailing || null));
  }

  // Rebuilding replaces the buttons; keep keyboard focus on the same position.
  function replaceKeepingFocus(el, children) {
    const index = [...el.querySelectorAll('.qws-item')].indexOf(document.activeElement);
    el.replaceChildren(...children);
    if (index >= 0) (el.querySelectorAll('.qws-item')[index] || el.querySelector('.qws-item'))?.focus();
  }

  function menuKeys(event) {
    if (!['ArrowDown', 'ArrowUp', 'Home', 'End'].includes(event.key)) return;
    const items = [...event.currentTarget.querySelectorAll('.qws-item:not(:disabled)')];
    if (!items.length) return;
    const index = items.indexOf(document.activeElement);
    const next = event.key === 'Home' ? 0 : event.key === 'End' ? items.length - 1
      : (index + (event.key === 'ArrowDown' ? 1 : -1) + items.length) % items.length;
    items[next].focus();
    event.preventDefault();
  }

  // ---------------------------------------------------------------------------
  // Toolbar trigger + menu

  const trigger = h('button', {
    type: 'button',
    dataset: { qwsTrigger: '' },
    'aria-haspopup': 'menu',
    'aria-expanded': 'false',
    hidden: true
  });
  for (const type of ['pointerdown', 'mousedown', 'keydown']) trigger.addEventListener(type, e => e.stopPropagation());

  const menu = h('div', { popover: 'auto', role: 'menu', 'aria-label': 'Agent workspace', dataset: { qwsMenu: '' } });
  menu.id = 'qws-workspace-menu';
  document.body.append(menu);
  trigger.popoverTargetElement = menu;
  trigger.setAttribute('aria-controls', menu.id);

  // Borrow the class list of a utility-styled sibling (Summary/Share), not the
  // CSS-module "Chat actions" button whose look depends on its data-* attributes.
  function adoptToolbarClass() {
    const group = trigger.parentElement;
    const native = group?.querySelector('[data-thread-summary-panel-toggle]')
      || [...(group?.querySelectorAll('button:not([data-qws-trigger])') || [])].find(b => !/\bButton-/.test(b.className));
    if (native) {
      trigger.className = native.className;
      trigger.classList.remove('qws-fallback');
    } else {
      trigger.className = 'qws-fallback';
    }
  }

  // Repaints only when its inputs change: the body observer sees our own DOM writes.
  let triggerSig = null;
  function paintTrigger() {
    const thread = currentThread();
    const resolved = thread ? resolveThread(thread) : null;
    const ws = resolved?.ws;
    const live = ws ? activityFor(ws.id) : null;
    const sig = JSON.stringify([thread?.id, ws?.id, ws?.label, ws?.status, resolved?.source, live?.state, live?.tool, live?.app]);
    if (sig === triggerSig) return;
    triggerSig = sig;
    trigger.hidden = !thread;
    if (!thread) return;
    trigger.replaceChildren(icon('monitor'));
    if (ws) {
      trigger.dataset.assigned = '';
      trigger.append(h('span', { class: 'qws-trigger-label', text: ws.label }),
        h('span', { class: 'qws-dot', dataset: { status: ws.status, activity: ws.status === 'active' ? live.state : null } }));
      const from = resolved.source === 'project' ? ' (project default)' : '';
      const label = `Agent workspace: ${ws.label}${from}, ${STATUS_LABEL[ws.status].toLowerCase()} · ${activityText(ws)}`;
      trigger.setAttribute('aria-label', label);
      trigger.title = label;
    } else {
      delete trigger.dataset.assigned;
      trigger.setAttribute('aria-label', 'Assign agent workspace');
      trigger.title = 'Assign agent workspace';
    }
  }

  let menuSig = null;
  function renderMenu(force = false) {
    const thread = currentThread() || lastThread;
    const state = store.state;
    const resolvedId = thread && state ? resolveThread(thread)?.ws?.id : null;
    const live = resolvedId ? activityFor(resolvedId) : null;
    const sig = JSON.stringify([thread, state?.workspaces, state?.threads, state?.projects, state?.threadProjects?.[thread?.id], state?.layoutLauncher, state?.switcher, live, store.error]);
    if (!force && sig === menuSig) return;
    menuSig = sig;
    const errorSlot = h('div', { class: 'qws-error', role: 'alert' });
    if (!thread || !state) {
      menu.replaceChildren(h('div', { class: 'qws-note', text: store.error || (thread ? 'Loading…' : 'Open a thread to assign it to a workspace.') }));
      return;
    }
    const resolved = resolveThread(thread);
    const assigned = resolved?.ws;
    const choose = workspaceId => run(menu, errorSlot, async () => {
      await assign(thread, workspaceId);
      menu.hidePopover();
    });

    const statusPill = assigned
      ? h('span', { class: 'qws-pill' },
        h('span', { class: 'qws-dot', dataset: { status: assigned.status, activity: assigned.status === 'active' ? live.state : null } }), STATUS_SHORT[assigned.status])
      : h('span', { class: 'qws-pill', dataset: { neutral: '' }, text: 'Unassigned' });

    const head = menuHead('Agent workspace', thread.title || 'Current thread', statusPill);
    if (assigned) head.append(h('span', { class: 'qws-activity qws-truncate', 'aria-live': 'polite', text: activityText(assigned) }));
    const children = [
      head,
      h('div', { class: 'qws-sep', role: 'separator' }),
      h('div', { class: 'qws-label', text: 'Workspace' }),
      workspaceOptions(thread, choose)
    ];
    if (assigned) {
      children.push(
        h('div', { class: 'qws-sep', role: 'separator' }),
        ...statusActions(assigned, menu, errorSlot, { compact: true }),
        h('button', {
          type: 'button', class: 'qws-item', role: 'menuitem',
          onclick: () => { menu.hidePopover(); openLiveView(assigned.id); }
        }, icon('view'), h('span', { class: 'qws-item-body' }, h('span', { class: 'qws-item-title', text: 'Live view' }))),
        h('button', {
          type: 'button', class: 'qws-item', role: 'menuitem',
          disabled: state.layoutLauncher ? null : true,
          title: state.layoutLauncher ? null : 'PowerToys Workspaces is not installed',
          onclick: () => run(menu, errorSlot, () => resetLayout(assigned.id))
        }, icon('layout'), h('span', { class: 'qws-item-body' }, h('span', { class: 'qws-item-title', text: 'Reset layout' }))),
        assigned.status === 'takeover'
          ? h('div', { class: 'qws-note', text: `You’re in control of ${assigned.label}’s screen and agent input is held. Return to Main (or Ctrl+Alt+M) hands it back.` })
          : null
      );
    } else {
      children.push(h('div', { class: 'qws-note', text: 'Agents act only on the assigned monitor, in the background.' }));
    }
    children.push(errorSlot);
    replaceKeepingFocus(menu, children);
  }

  function positionMenu() {
    const rect = trigger.getBoundingClientRect();
    const width = menu.offsetWidth || 300;
    menu.style.left = `${Math.max(8, Math.min(rect.right - width, window.innerWidth - width - 8))}px`;
    menu.style.top = `${rect.bottom + 6}px`;
    menu.style.maxHeight = `${window.innerHeight - rect.bottom - 14}px`;
  }

  menu.addEventListener('beforetoggle', event => {
    if (event.newState === 'open') {
      const thread = currentThread();
      if (thread) lastThread = thread;
      renderMenu(true);
      positionMenu();
      void refresh(false);
    }
  });
  menu.addEventListener('toggle', event => {
    const open = event.newState === 'open';
    trigger.setAttribute('aria-expanded', String(open));
    trigger.dataset.state = open ? 'open' : 'closed';
    if (open) {
      positionMenu();
      menu.querySelector('[aria-checked="true"]')?.focus();
    } else if (menu.contains(document.activeElement) || document.activeElement === document.body) {
      if (trigger.isConnected && !trigger.hidden) trigger.focus();
    }
  });
  menu.addEventListener('keydown', menuKeys);
  const onResize = () => {
    if (menu.matches(':popover-open')) positionMenu();
    if (picker.matches(':popover-open')) picker.hidePopover();
  };
  window.addEventListener('resize', onResize);

  // ---------------------------------------------------------------------------
  // Sidebar picker: workspace choice for one project or thread.

  const picker = h('div', { popover: 'auto', role: 'menu', 'aria-label': 'Workspace', dataset: { qwsMenu: '', qwsPicker: '' } });
  picker.id = 'qws-workspace-picker';
  document.body.append(picker);
  picker.addEventListener('keydown', menuKeys);
  let pickerTarget = null;
  let pickerReturn = null;
  let pickerSig = null;
  let pickerNativeMenu = null;
  let pickerHoverAnchor = null; // native-menu row that opened the picker on hover
  let pickerHoverCloseTimer = null;
  const lastPointer = { x: -1, y: -1 };

  const inflated = (rect, pad) => ({ left: rect.left - pad, right: rect.right + pad, top: rect.top - pad, bottom: rect.bottom + pad });
  const pointIn = (rect, x, y) => x >= rect.left && x <= rect.right && y >= rect.top && y <= rect.bottom;

  // The submenu stays open while the pointer is over the picker, over the row
  // that opened it, or over the native menu — the small overlaps close the gap
  // that used to make the picker and the menu dismiss each other mid-transit.
  function pickerHoldsPointer(x, y) {
    if (!picker.matches(':popover-open')) return false;
    if (pointIn(inflated(picker.getBoundingClientRect(), 8), x, y)) return true;
    if (pickerHoverAnchor?.isConnected && pointIn(inflated(pickerHoverAnchor.getBoundingClientRect(), 10), x, y)) return true;
    if (pickerNativeMenu?.isConnected && pointIn(inflated(pickerNativeMenu.getBoundingClientRect(), 2), x, y)) return true;
    return false;
  }

  function clearPickerHoverClose() {
    if (pickerHoverCloseTimer) { clearTimeout(pickerHoverCloseTimer); pickerHoverCloseTimer = null; }
  }

  function schedulePickerHoverClose(delay = 260) {
    if (!pickerHoverAnchor) return;
    clearPickerHoverClose();
    pickerHoverCloseTimer = setTimeout(() => {
      pickerHoverCloseTimer = null;
      if (picker.matches(':popover-open') && !pickerHoldsPointer(lastPointer.x, lastPointer.y)) picker.hidePopover();
    }, delay);
  }

  function onPointerTrack(event) {
    lastPointer.x = event.clientX;
    lastPointer.y = event.clientY;
    if (!picker.matches(':popover-open') || !pickerHoverAnchor) return;
    if (pickerHoldsPointer(event.clientX, event.clientY)) clearPickerHoverClose();
    else schedulePickerHoverClose();
  }
  document.addEventListener('pointermove', onPointerTrack, true);

  picker.addEventListener('pointerenter', clearPickerHoverClose);
  picker.addEventListener('pointerleave', () => {
    if (pickerHoverAnchor) schedulePickerHoverClose();
  });

  function renderPicker(force = false) {
    const target = pickerTarget;
    const state = store.state;
    if (!target) return;
    const sig = JSON.stringify([target, state?.workspaces, state?.threads, state?.projects, state?.threadProjects?.[target.id], store.error]);
    if (!force && sig === pickerSig) return;
    pickerSig = sig;
    if (!state) {
      picker.replaceChildren(h('div', { class: 'qws-note', text: store.error || 'Loading…' }));
      return;
    }
    const isProject = target.kind === 'project';
    const errorSlot = h('div', { class: 'qws-error', role: 'alert' });
    const choose = workspaceId => run(picker, errorSlot, async () => {
      await (isProject ? assignProject(target, workspaceId) : assign(target, workspaceId));
      const nat = pickerNativeMenu;
      picker.hidePopover();
      if (nat?.isConnected) closeNativeMenu(nat);
    });
    replaceKeepingFocus(picker, [
      menuHead(isProject ? 'Project workspace' : 'Thread workspace', target.title || (isProject ? 'Project' : 'Untitled thread')),
      workspaceOptions(target, choose),
      h('div', {
        class: 'qws-note',
        text: isProject
          ? 'Threads in this project use this workspace unless they choose their own.'
          : 'Agents in this thread act only on the assigned monitor, in the background.'
      }),
      errorSlot
    ]);
  }

  // anchor: a DOMRect to open beside (like a submenu) or a { x, y } point.
  function openPicker(target, anchor, returnFocus, options = {}) {
    clearPickerHoverClose();
    if (menu.matches(':popover-open')) menu.hidePopover();
    if (picker.matches(':popover-open')) picker.hidePopover();
    pickerTarget = target;
    pickerReturn = returnFocus || null;
    pickerNativeMenu = options.nativeMenu || null;
    pickerHoverAnchor = options.nativeMenu ? (options.hoverAnchor || null) : null;
    renderPicker(true);
    picker.showPopover();
    const width = picker.offsetWidth;
    const height = picker.offsetHeight;
    let x = anchor.x;
    let y = anchor.y;
    if ('right' in anchor) {
      // Overlap the trigger row by 2px so the pointer never crosses a dead gap.
      const rightX = anchor.right - 2;
      const leftX = anchor.left - width + 2;
      x = rightX + width <= window.innerWidth - 8 ? rightX : leftX;
      y = anchor.top - 6;
    }
    picker.style.left = `${Math.max(8, Math.min(x, window.innerWidth - width - 8))}px`;
    picker.style.top = `${Math.max(8, Math.min(y, window.innerHeight - height - 8))}px`;
    if (options.focus !== false) {
      (picker.querySelector('[aria-checked="true"]') || picker.querySelector('.qws-item'))?.focus();
    }
    void refresh(false);
  }

  // toggle fires asynchronously; check the live state so a reopen isn't undone.
  picker.addEventListener('toggle', () => {
    if (picker.matches(':popover-open')) return;
    clearPickerHoverClose();
    pickerHoverAnchor = null;
    if (picker.contains(document.activeElement) || document.activeElement === document.body) {
      if (pickerReturn?.isConnected) pickerReturn.focus();
    }
    pickerTarget = null;
    pickerReturn = null;
    pickerNativeMenu = null;
  });

  // ---------------------------------------------------------------------------
  // Project row badges (hidden while the project has no workspace).

  const badges = new Set();

  function paintBadges() {
    for (const row of document.querySelectorAll(PROJECT_ROW)) {
      const project = projectFromRow(row);
      const ws = project ? projectWorkspace(project.id) : null;
      let badge = row.querySelector(':scope > [data-qws-project-badge]');
      if (!ws) {
        if (badge) { badge.remove(); badges.delete(badge); }
        continue;
      }
      if (!badge) {
        badge = h('button', {
          type: 'button', class: 'sidebar-icon-button sidebar-hover-icon-button-tint', 'aria-haspopup': 'menu',
          dataset: { qwsProjectBadge: '' },
          onclick: event => {
            event.preventDefault();
            event.stopPropagation();
            const current = projectFromRow(row);
            if (current) openPicker(current, event.currentTarget.getBoundingClientRect(), event.currentTarget);
          }
        });
        for (const type of ['pointerdown', 'mousedown', 'keydown']) badge.addEventListener(type, e => e.stopPropagation());
        row.insertBefore(badge, row.querySelector(':scope > [data-quartz-brief-button]'));
        badges.add(badge);
      }
      const sig = JSON.stringify([ws.id, ws.status, project.title]);
      if (badge.dataset.sig === sig) continue;
      badge.dataset.sig = sig;
      badge.dataset.status = ws.status;
      badge.replaceChildren(icon(ws.id));
      const label = `Workspace: ${ws.label} · ${STATUS_LABEL[ws.status]}`;
      badge.title = label;
      badge.setAttribute('aria-label', `${project.title} — ${label}. Change workspace`);
    }
    for (const badge of badges) if (!badge.isConnected) badges.delete(badge);
  }

  // ---------------------------------------------------------------------------
  // "Workspace" item in Codex's own project "…" menu and thread context menu.
  // A sidebar interaction is remembered briefly; the next native menu whose
  // trigger lies inside that row (or that a right-click opened) gets the item.

  let menuContext = null;

  function sidebarContext(el, via) {
    if (!(el instanceof Element) || el.closest('[data-qws-project-badge]')) return null;
    const threadRow = el.closest(THREAD_ROW);
    const group = el.closest(PROJECT_GROUP);
    const target = threadRow ? threadFromRow(threadRow) : projectFromRow(el.closest(PROJECT_ROW) || singleProjectRow(group));
    if (!target) return null;
    return {
      target, via, at: performance.now(),
      scope: threadRow || group || el.closest(PROJECT_ROW),
      returnFocus: el.closest('button,a,[tabindex]') || threadRow
    };
  }

  function currentValue(target) {
    if (target.kind === 'project') {
      const ws = projectWorkspace(target.id);
      return { ws, text: ws ? ws.label : 'None' };
    }
    const resolved = resolveThread(target);
    if (!resolved) return { ws: null, text: 'None' };
    return { ws: resolved.ws, text: resolved.source === 'project' ? `${resolved.ws.label} (project)` : resolved.ws.label };
  }

  function closeNativeMenu(nativeMenu) {
    nativeMenu.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true, cancelable: true }));
  }

  // Clones a plain native item so the row inherits Codex's exact classes,
  // spacing and highlight styling, then swaps in our icon, label and value.
  function addNativeItem(nativeMenu, context) {
    const items = [...nativeMenu.querySelectorAll('[role="menuitem"]')].filter(i => i.closest('[role="menu"]') === nativeMenu);
    const template = items.find(i => !i.hasAttribute('aria-haspopup') && !i.hasAttribute('data-disabled') && i.querySelector('svg')
      && !/remove|delete|archive/i.test(i.textContent)) || items[0];
    if (!template) return;
    const item = template.cloneNode(true);
    for (const attr of [...item.attributes]) if (attr.name !== 'class' && attr.name !== 'style') item.removeAttribute(attr.name);
    item.querySelectorAll('[id],[data-highlighted],[data-state]').forEach(n => { n.removeAttribute('id'); n.removeAttribute('data-highlighted'); n.removeAttribute('data-state'); });
    Object.assign(item.dataset, { qwsNativeItem: '' });
    item.setAttribute('role', 'menuitem');
    item.setAttribute('tabindex', '-1');
    item.setAttribute('aria-haspopup', 'menu');

    const { ws, text } = currentValue(context.target);
    const ours = icon(ws ? ws.id : 'monitor');
    const nativeSvg = item.querySelector('svg');
    if (nativeSvg) {
      ours.setAttribute('class', `${nativeSvg.getAttribute('class') || ''} qws-icon`.trim());
      nativeSvg.replaceWith(ours);
    } else {
      item.prepend(ours);
    }
    const walker = document.createTreeWalker(item, NodeFilter.SHOW_TEXT);
    const texts = [];
    for (let node = walker.nextNode(); node; node = walker.nextNode()) if (node.nodeValue.trim()) texts.push(node);
    const labelNode = texts.shift();
    texts.forEach(node => { node.nodeValue = ''; }); // drop shortcut hints and secondary text
    const value = h('span', { class: 'qws-native-value' }, text, icon('chevron'));
    if (labelNode) {
      labelNode.nodeValue = 'Workspace';
      const holder = labelNode.parentElement === item ? item : labelNode.parentElement.parentElement || item;
      holder.append(value);
    } else {
      item.append('Workspace', value);
    }
    item.setAttribute('aria-label', `Workspace: ${text}`);

    let hoverOpenTimer = null;
    const cancelHoverOpen = () => { if (hoverOpenTimer) { clearTimeout(hoverOpenTimer); hoverOpenTimer = null; } };
    const highlight = on => item.toggleAttribute('data-highlighted', on);
    const openSubmenuHover = () => {
      if (!alive || !item.isConnected) return;
      if (picker.matches(':popover-open') && pickerTarget?.id === context.target.id && pickerNativeMenu === nativeMenu && pickerHoverAnchor === item) return;
      openPicker(context.target, item.getBoundingClientRect(), context.returnFocus, { nativeMenu, focus: false, hoverAnchor: item });
    };
    const activate = event => {
      cancelHoverOpen();
      event.preventDefault();
      event.stopPropagation();
      const rect = item.getBoundingClientRect();
      closeNativeMenu(nativeMenu);
      // Let Radix finish closing (and restoring focus) before our popover opens.
      setTimeout(() => { if (alive) openPicker(context.target, rect, context.returnFocus); }, 30);
    };
    item.addEventListener('pointerenter', () => {
      clearPickerHoverClose();
      highlight(true);
      item.focus({ preventScroll: true });
      cancelHoverOpen();
      hoverOpenTimer = setTimeout(openSubmenuHover, 90);
    });
    item.addEventListener('pointerleave', () => {
      cancelHoverOpen();
      highlight(false);
      if (pickerHoverAnchor === item) schedulePickerHoverClose();
    });
    item.addEventListener('focus', () => highlight(true));
    item.addEventListener('blur', () => highlight(false));
    item.addEventListener('click', activate);

    // Radix only arrow-navigates its own items; route arrows into and out of ours.
    nativeMenu.addEventListener('keydown', event => {
      if (!item.isConnected) return;
      const onItem = document.activeElement === item;
      if (onItem && ['Enter', ' ', 'ArrowRight'].includes(event.key)) { activate(event); return; }
      if (event.key !== 'ArrowDown' && event.key !== 'ArrowUp') return;
      const order = [...nativeMenu.querySelectorAll('[role="menuitem"]:not([data-disabled])')].filter(i => i.closest('[role="menu"]') === nativeMenu);
      const index = order.indexOf(document.activeElement);
      if (index < 0) return;
      const next = order[(index + (event.key === 'ArrowDown' ? 1 : -1) + order.length) % order.length];
      if (!onItem && next !== item) return;
      event.preventDefault();
      event.stopPropagation();
      next.focus();
    }, true);

    // End of the first group: before the separator that follows the template.
    const separator = [...template.parentElement.children].find(n => n.getAttribute('role') === 'separator'
      && (template.compareDocumentPosition(n) & Node.DOCUMENT_POSITION_FOLLOWING));
    template.parentElement.insertBefore(item, separator || null);
  }

  function injectIntoNativeMenu() {
    const context = menuContext;
    if (!context || performance.now() - context.at > MENU_CONTEXT_TTL) return;
    for (const nativeMenu of document.querySelectorAll('[role="menu"]')) {
      if (nativeMenu.hasAttribute('data-qws-menu') || nativeMenu.querySelector('[data-qws-native-item]') || !nativeMenu.getClientRects().length) continue;
      const opener = nativeMenu.id ? document.querySelector(`[aria-controls="${CSS.escape(nativeMenu.id)}"]`) : null;
      if (opener ? !context.scope?.contains(opener) : context.via !== 'contextmenu') continue;
      menuContext = null;
      addNativeItem(nativeMenu, context);
      return;
    }
  }

  // Codex may show the same menu natively (Electron) instead of in the DOM.
  // Marking the row lets main.cjs add a Workspace submenu to that native menu.
  // Resolves to { native, changed }.
  function markNativeTarget(context) {
    const { kind, id, title, projectId } = context.target;
    return api.ipc.invoke('menuTarget', { kind, id, title, projectId })
      .then(result => {
        if (!alive) return null;
        if (result?.changed) void refresh(false);
        if (result?.native && menuContext === context) menuContext = null;
        return result;
      })
      .catch(error => { api.log.warn('menuTarget failed:', errorText(error)); return null; });
  }

  const onPointerDown = event => {
    const context = sidebarContext(event.target, 'pointer');
    menuContext = context;
    // Only a menu trigger (the row's "…" button) may open a menu worth marking.
    if (context?.target.kind === 'project' && event.target.closest('[aria-haspopup]')) void markNativeTarget(context);
  };
  const onKeyDown = event => {
    if (!['Enter', ' ', 'ArrowDown'].includes(event.key)) return;
    const context = sidebarContext(event.target, 'key');
    if (context) menuContext = context;
  };
  // Right-click on a row: Codex's native menu gets the submenu, a DOM menu gets
  // the injected item, and a thread with neither gets our picker at the pointer.
  const onContextMenu = event => {
    const context = sidebarContext(event.target, 'contextmenu');
    menuContext = context;
    if (!context) return;
    const point = event.clientX || event.clientY ? { x: event.clientX, y: event.clientY } : context.scope.getBoundingClientRect();
    void markNativeTarget(context).then(result => {
      if (!result || result.native || context.target.kind !== 'thread' || menuContext !== context) return;
      menuContext = null;
      openPicker(context.target, point, context.returnFocus);
    });
  };
  document.addEventListener('pointerdown', onPointerDown, true);
  document.addEventListener('keydown', onKeyDown, true);
  document.addEventListener('contextmenu', onContextMenu, true);

  // ---------------------------------------------------------------------------
  // Thread → project links, so the MCP wrapper can apply project defaults.

  let linkAfter = 0;
  function syncThreadProjects() {
    const known = store.state?.threadProjects;
    if (!known || Date.now() < linkAfter) return;
    linkAfter = Date.now() + 2000;
    const links = {};
    let count = 0;
    for (const row of document.querySelectorAll(THREAD_ROW)) {
      const thread = threadFromRow(row);
      if (!thread?.projectId || known[thread.id] === thread.projectId || links[thread.id]) continue;
      links[thread.id] = thread.projectId;
      if (++count >= 500) break;
    }
    if (!count) return;
    api.ipc.invoke('linkThreads', { links })
      .then(next => { if (alive) accept(next, false); })
      .catch(error => { linkAfter = Date.now() + 30000; api.log.warn('linkThreads failed:', errorText(error)); });
  }

  // Keep the trigger in the chat header toolbar's native control group.
  let scheduled = null;
  let lastThreadId;
  function patch() {
    scheduled = null;
    if (!alive) return;
    const toolbar = [...document.querySelectorAll('[data-app-shell-header-toolbar]')].find(n => n.getClientRects().length);
    const group = toolbar?.querySelector('[data-control-group]');
    if (!group) {
      if (trigger.isConnected) trigger.remove();
    } else if (trigger.parentElement !== group) {
      group.insertBefore(trigger, group.querySelector(':scope > [data-thread-summary-panel-toggle]'));
      adoptToolbarClass();
    }
    const thread = currentThread();
    if (thread) lastThread = thread;
    if (thread?.id !== lastThreadId) {
      lastThreadId = thread?.id;
      if (menu.matches(':popover-open')) menu.hidePopover();
    }
    paintTrigger();
    paintBadges();
    injectIntoNativeMenu();
    syncThreadProjects();
  }
  const schedule = () => { if (!scheduled) scheduled = requestAnimationFrame(patch); };
  const observer = new MutationObserver(schedule);
  observer.observe(document.body, {
    childList: true, subtree: true, attributes: true, attributeFilter: ['data-app-action-sidebar-thread-selected']
  });

  const unsubscribeChrome = subscribe(() => {
    paintTrigger();
    paintBadges();
    if (menu.matches(':popover-open')) renderMenu();
    if (picker.matches(':popover-open')) renderPicker();
  });

  // ---------------------------------------------------------------------------
  // Live view dialog

  let dialog = null;

  function closeDialog() {
    if (dialog?.open) dialog.close();
  }

  function openLiveView(workspaceId, returnFocus = trigger) {
    closeDialog();
    let ws = store.state?.workspaces?.[workspaceId];
    if (!ws) return;
    let snapshot = null;
    let loading = false;
    let auto = true;
    let timer = null;

    const errorSlot = h('div', { class: 'qws-error', role: 'alert' });
    const monitor = h('div', { class: 'qws-monitor', role: 'img' });
    const list = h('div', { class: 'qws-list' });
    const inventory = h('div', { hidden: true }, h('div', { class: 'qws-section-label', text: 'Windows on this monitor' }), list);
    const updated = h('span', { 'aria-live': 'polite' });
    const statusPill = h('span', { class: 'qws-pill' });
    const controls = h('div', { class: 'qws-row-actions' });
    const callout = h('div', { class: 'qws-callout' });
    const refreshBtn = h('button', { type: 'button', class: 'qws-btn qws-ghost', onclick: () => void load() }, icon('refresh'), 'Refresh');
    const autoSwitch = h('button', {
      type: 'button', class: 'qws-switch', role: 'switch', 'aria-checked': 'true',
      dataset: { qwsKeepEnabled: '' },
      onclick: () => { auto = !auto; autoSwitch.setAttribute('aria-checked', String(auto)); scheduleNext(); }
    }, h('span', { class: 'qws-switch-track' }), 'Auto-refresh');

    function highlight(windowId, on) {
      monitor.querySelector(`img[data-window-id="${windowId}"]`)?.toggleAttribute('data-highlight', on);
    }

    function paintMonitor() {
      monitor.style.aspectRatio = `${ws.bounds.width} / ${ws.bounds.height}`;
      monitor.setAttribute('aria-label', `${ws.label} monitor preview`);
      if (!snapshot) {
        monitor.replaceChildren(h('div', { class: 'qws-monitor-empty', text: loading ? 'Capturing…' : '' }));
        return;
      }
      const pct = (value, total) => `${(value / total) * 100}%`;
      const layers = [...snapshot.windows].reverse().map(win => {
        const box = {
          left: pct(win.bounds.x - ws.bounds.x, ws.bounds.width),
          top: pct(win.bounds.y - ws.bounds.y, ws.bounds.height),
          width: pct(win.bounds.width, ws.bounds.width),
          height: pct(win.bounds.height, ws.bounds.height)
        };
        return win.image
          ? h('img', { src: win.image, alt: '', dataset: { windowId: win.windowId }, style: box })
          : h('div', { class: 'qws-missing', style: box, title: win.error || '', text: `${win.app} — capture unavailable` });
      });
      monitor.replaceChildren(...(layers.length ? layers : [h('div', { class: 'qws-monitor-empty', text: 'No windows on this monitor' })]));
    }

    function paintList() {
      const windows = snapshot?.windows || [];
      inventory.hidden = windows.length === 0;
      const focused = list.contains(document.activeElement) ? document.activeElement.dataset.windowId : null;
      list.replaceChildren(...windows.map(win => h('div', {
        dataset: { windowId: win.windowId },
        class: 'qws-list-row', tabindex: '0',
        onfocus: () => highlight(win.windowId, true),
        onblur: () => highlight(win.windowId, false),
        onmouseenter: () => highlight(win.windowId, true),
        onmouseleave: () => highlight(win.windowId, false)
      },
      h('div', { class: 'qws-list-main' },
        h('span', { class: 'qws-truncate', text: win.app }),
        h('span', { class: 'qws-truncate qws-faint', text: win.title || 'Untitled window' })),
      h('span', { class: 'qws-faint', text: `${win.bounds.width} × ${win.bounds.height}` }))));
      if (focused) {
        const row = [...list.children].find(node => node.dataset.windowId === focused);
        (row || closeBtn).focus({ preventScroll: true });
      }
    }

    function paintControls() {
      ws = store.state?.workspaces?.[workspaceId] || ws;
      statusPill.replaceChildren(h('span', { class: 'qws-dot', dataset: { status: ws.status } }), STATUS_LABEL[ws.status]);
      controls.replaceChildren(
        ...statusActions(ws, controls, errorSlot),
        h('button', {
          type: 'button', class: 'qws-btn', disabled: store.state?.layoutLauncher ? null : true,
          onclick: () => run(controls, errorSlot, () => resetLayout(workspaceId).then(() => setTimeout(load, 2500)))
        }, icon('layout'), 'Reset layout'));
      callout.replaceChildren(
        h('div', {},
          ws.status === 'takeover'
            ? `You’re in control of ${ws.label}’s screen and agent input is held. Return to Main (or Ctrl+Alt+M) lets the agent continue.`
            : `Bring a window here, or take control to use the mouse and keyboard while the agent waits.`),
        h('div', { class: 'qws-activity', text: activityText(ws) }),
        controls);
    }

    async function load() {
      if (loading || !dialog) return;
      loading = true;
      refreshBtn.disabled = true;
      if (!snapshot) { paintMonitor(); paintList(); }
      try {
        snapshot = await api.ipc.invoke('view', { workspaceId });
        ws = { ...ws, ...snapshot.workspace };
        errorSlot.textContent = '';
        updated.textContent = `Updated ${new Date(snapshot.capturedAt).toLocaleTimeString()}`;
      } catch (error) {
        errorSlot.textContent = errorText(error);
      } finally {
        loading = false;
        refreshBtn.disabled = false;
        if (dialog === d) { paintMonitor(); paintList(); scheduleNext(); }
      }
    }

    function scheduleNext() {
      clearTimeout(timer);
      if (auto && dialog === d) timer = setTimeout(() => { if (document.visibilityState === 'visible') void load(); else scheduleNext(); }, 3000);
    }

    const titleId = `qws-view-title-${workspaceId}`;
    const closeBtn = h('button', { type: 'button', class: 'qws-btn qws-ghost qws-icon-only', 'aria-label': 'Close live view', dataset: { qwsKeepEnabled: '' }, onclick: closeDialog }, icon('close'));
    const d = h('dialog', { dataset: { qwsDialog: '' }, 'aria-labelledby': titleId },
      h('div', { class: 'qws-dlg' },
        h('div', { class: 'qws-dlg-head' },
          h('div', { class: 'qws-dlg-title' },
            h('h2', { id: titleId, text: `${ws.label} — Live view` }),
            h('span', { class: 'qws-muted', text: wsMeta(ws) })),
          statusPill, closeBtn),
        h('div', { class: 'qws-dlg-grid' },
          h('div', { class: 'qws-preview' }, monitor, inventory),
          h('div', {}, h('div', { class: 'qws-section-label', text: 'Control' }), callout)),
        errorSlot,
        h('div', { class: 'qws-dlg-foot' }, updated, h('span', { style: { flex: '1' } }), autoSwitch, refreshBtn)));

    const unsubscribe = subscribe(paintControls);
    d.addEventListener('close', () => {
      clearTimeout(timer);
      unsubscribe();
      if (dialog === d) dialog = null;
      d.remove();
      if (returnFocus?.isConnected) returnFocus.focus();
    });
    d.addEventListener('click', event => {
      if (event.target !== d) return;
      const r = d.getBoundingClientRect();
      if (event.clientX < r.left || event.clientX > r.right || event.clientY < r.top || event.clientY > r.bottom) closeDialog();
    });
    document.body.append(d);
    dialog = d;
    paintControls();
    paintMonitor();
    paintList();
    d.showModal();
    closeBtn.focus();
    void load();
  }

  // ---------------------------------------------------------------------------
  // Settings page

  function renderSettings(root) {
    const view = h('div', { class: 'qws-settings' });
    const errorSlot = h('div', { class: 'qws-error', role: 'alert' });
    // Built once so a repaint never drops what is being typed.
    const nameInput = h('input', { type: 'text', class: 'qws-field', placeholder: 'Name', maxlength: 40, 'aria-label': 'Workspace name' });
    const displaySelect = h('select', { class: 'qws-field', 'aria-label': 'Display' });
    const addForm = h('section', { hidden: true },
      h('div', { class: 'qws-ws-head' }, h('span', { class: 'qws-ws-name', text: 'Add workspace' })),
      h('div', { class: 'qws-card' }, h('div', { class: 'qws-card-row qws-add' }, nameInput, displaySelect,
        h('button', {
          type: 'button', class: 'qws-btn',
          onclick: () => run(addForm, errorSlot, async () => {
            accept(await api.ipc.invoke('createWorkspace', { label: nameInput.value, display: displaySelect.value }), false);
            nameInput.value = '';
          })
        }, 'Add workspace'))));
    root.replaceChildren(h('div', { class: 'qws-settings' }, view, addForm, errorSlot));
    let confirmDelete = null;

    function row(label, sub, ...actions) {
      return h('div', { class: 'qws-card-row' },
        h('div', { class: 'qws-card-label' }, h('span', { text: label }), sub ? h('span', { class: 'qws-muted qws-truncate', text: sub }) : null),
        actions.length ? h('div', { class: 'qws-row-actions' }, actions) : null);
    }

    let sig = null;
    function paint() {
      if (!root.isConnected) { unsubscribe(); clearInterval(timer); return; }
      const state = store.state;
      const next = JSON.stringify([state, store.error, (currentThread() || lastThread)?.id, workspaceIds(state).map(id => activityText(state.workspaces[id])), confirmDelete]);
      if (next === sig) return;
      sig = next;
      const head = h('div', { class: 'qws-page-head' },
        h('div', { class: 'qws-page-title', text: 'Agent Workspaces' }),
        h('div', { class: 'qws-muted', text: 'Choose where each thread works. Agents use background input on their assigned monitor.' }));
      if (!state) {
        view.replaceChildren(head, h('div', { class: 'qws-muted', text: store.error || 'Loading…' }));
        return;
      }
      // Monitors that have no workspace yet.
      const used = new Set(Object.values(state.workspaces).map(ws => String(ws.display || '').toLowerCase()));
      const free = (state.displays || []).filter(d => !used.has(d.display.toLowerCase()));
      const chosen = displaySelect.value;
      displaySelect.replaceChildren(...(free.length
        ? free.map(d => h('option', { value: d.display, text: `${displayName(d)} · ${d.bounds.width} × ${d.bounds.height} at ${d.bounds.x}, ${d.bounds.y}` }))
        : [h('option', { value: '', text: 'No free display' })]));
      if (free.some(d => d.display === chosen)) displaySelect.value = chosen;
      addForm.hidden = free.length === 0;
      const deletable = workspaceIds(state).length > 1;
      const thread = currentThread() || lastThread;
      const cua = state.cua?.checked
        ? (state.cua.ok ? 'Running' : `Unavailable — ${state.cua.error}`)
        : 'Checking…';
      const system = h('div', { class: 'qws-card' },
        row('CUA Driver', cua),
        row('PowerToys Workspaces', state.layoutLauncher ? 'Installed — used by Reset layout' : 'Not found — Reset layout is unavailable'));

      const sections = workspaceIds(state).map(id => {
        const ws = state.workspaces[id];
        const mine = thread && ws.assignedThreadId === thread.id;
        const threadActions = [];
        if (ws.assignedThreadId) {
          threadActions.push(h('button', {
            type: 'button', class: 'qws-btn',
            onclick: () => run(view, errorSlot, () => assign({ id: ws.assignedThreadId, title: ws.assignedThreadTitle }, null))
          }, 'Unassign'));
        }
        if (thread && !mine) {
          threadActions.push(h('button', {
            type: 'button', class: 'qws-btn', title: thread.title || null,
            onclick: () => run(view, errorSlot, () => assign(thread, id))
          }, ws.assignedThreadId ? 'Assign current thread instead' : 'Assign current thread'));
        }
        const windows = ws.windows;
        const windowText = windows == null ? 'Checking…'
          : windows.length ? `${windows.length} window${windows.length === 1 ? '' : 's'} · ${windows.map(w => w.app).join(', ')}`
            : 'No windows on this monitor';
        return h('section', {},
          h('div', { class: 'qws-ws-head' },
            h('span', { class: 'qws-ws-name', text: ws.label }),
            h('span', { class: 'qws-faint', text: `${wsMeta(ws)} · at ${ws.bounds.x}, ${ws.bounds.y}` }),
            deletable ? h('button', {
              type: 'button', class: 'qws-btn qws-ghost qws-ws-delete', dataset: confirmDelete === id ? { confirm: '' } : null,
              onclick: () => {
                if (confirmDelete !== id) { confirmDelete = id; paint(); return; }
                confirmDelete = null;
                void run(view, errorSlot, async () => accept(await api.ipc.invoke('deleteWorkspace', { workspaceId: id }), false));
              }
            }, confirmDelete === id ? 'Confirm delete?' : 'Delete') : null),
          h('div', { class: 'qws-card' },
            row('Thread', ws.assignedThreadId ? (ws.assignedThreadTitle || ws.assignedThreadId) : (thread ? 'Not assigned' : 'Not assigned — open a thread to assign it'), ...threadActions),
            h('div', { class: 'qws-card-row' },
              h('div', { class: 'qws-card-label' }, h('span', { text: 'Agent' }),
                h('span', { class: 'qws-pill', style: { alignSelf: 'flex-start' } },
                  h('span', { class: 'qws-dot', dataset: { status: ws.status, activity: ws.status === 'active' ? activityFor(id).state : null } }), STATUS_LABEL[ws.status]),
                h('span', { class: 'qws-activity', text: activityText(ws) })),
              h('div', { class: 'qws-row-actions' }, statusActions(ws, view, errorSlot))),
            row('Windows', windowText,
              h('button', { type: 'button', class: 'qws-btn', onclick: event => openLiveView(id, event.currentTarget) }, icon('view'), 'Live view')),
            row('Layout', 'Restore the PowerToys workspace for this monitor',
              h('button', {
                type: 'button', class: 'qws-btn', disabled: state.layoutLauncher ? null : true,
                onclick: () => run(view, errorSlot, () => resetLayout(id))
              }, icon('layout'), 'Reset layout'))));
      });
      view.replaceChildren(head, ...sections, system);
    }

    const unsubscribe = subscribe(paint);
    const timer = setInterval(() => { if (root.isConnected && document.visibilityState === 'visible') void refresh(true); }, 10000);
    paint();
    void refresh(true);
  }

  const settingsHandle = api.settings.registerPage({ id: 'agent-workspaces', title: 'Agent Workspaces', render: renderSettings });

  // ---------------------------------------------------------------------------
  // Lifecycle

  // State and activity arrive as pushes from main.cjs; a focus refresh only
  // covers a push missed while the main process was busy.
  const onFocus = () => void refresh(false);
  window.addEventListener('focus', onFocus);
  patch();
  void refresh(true);

  return () => {
    alive = false;
    offState?.();
    offActivity?.();
    clearTimeout(activityExpiry);
    window.removeEventListener('focus', onFocus);
    window.removeEventListener('resize', onResize);
    document.removeEventListener('pointerdown', onPointerDown, true);
    document.removeEventListener('keydown', onKeyDown, true);
    document.removeEventListener('contextmenu', onContextMenu, true);
    document.removeEventListener('pointermove', onPointerTrack, true);
    observer.disconnect();
    if (scheduled) cancelAnimationFrame(scheduled);
    unsubscribeChrome();
    store.listeners.clear();
    settingsHandle.unregister();
    closeDialog();
    if (menu.matches(':popover-open')) menu.hidePopover();
    menu.remove();
    if (picker.matches(':popover-open')) picker.hidePopover();
    picker.remove();
    for (const badge of badges) badge.remove();
    document.querySelectorAll('[data-qws-native-item]').forEach(item => item.remove());
    trigger.remove();
    style.remove();
  };
}

module.exports = {
  start(api) {
    cleanup?.();
    cleanup = api.process === 'main' ? require('./main.cjs').start(api) : mount(api);
  },
  stop() {
    cleanup?.();
    cleanup = null;
  }
};
