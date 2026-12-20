// SPDX-License-Identifier: MPL-2.0
'use strict';
const fs = require('node:fs');
const net = require('node:net');
const os = require('node:os');
const {updateState, windowInWorkspace} = require('./state.cjs');
const {protectedWork} = require('./allocation.cjs');

function displayCount() {
  const xml = fs.readFileSync('C:\\VirtualDisplayDriver\\vdd_settings.xml','utf8');
  const count = Number(xml.match(/<monitors>\s*<count>(\d+)<\/count>/)?.[1]);
  if (!Number.isInteger(count) || count < 1) throw new Error('Cannot verify virtual display count.');
  return count;
}

function sendCount(count) {
  return new Promise((resolve,reject) => {
    const client = net.connect('\\\\.\\pipe\\MTTVirtualDisplayPipe');
    client.setTimeout(3000, () => client.destroy(new Error('Display driver timed out.')));
    client.on('error', reject);
    client.once('connect', () => client.end(Buffer.from('SETDISPLAYCOUNT ' + count + '\0','utf16le'),resolve));
  });
}

function decision(state, windows, busy, owner, now, count, freeMemory) {
  const cap = state.settings.maxVirtualDisplays;
  if (!Number.isInteger(cap) || cap <= count || cap > 8) return 'display_limit';
  if (state.displayRequest) return 'pending_verification';
  const first = state.waiters?.[0];
  if (!first || first.owner !== owner || first.requested || first.until <= now || now-first.since < 30000) return 'wait_for_pool';
  if (freeMemory < 4 * 1024 ** 3) return 'memory_pressure';
  if (state.lastProvisionAt && now - state.lastProvisionAt < 600000) return 'cooldown';
  const displays = Object.values(state.workspaces).filter(ws => ws.connected);
  const managed = displays.filter(ws => ws.displayKey?.toUpperCase().includes('DISPLAY#MTT'));
  if (managed.length !== count || !state.settings.allowAdapterReload) return 'adapter_unavailable';
  if (displays.some(ws => !ws.assignedThreadId && !ws.routeApps?.length &&
      !Object.values(state.projects).includes(ws.id) && ws.status === 'active')) return 'existing_capacity';
  if (displays.some(ws => ws.status !== 'active' || ws.assignedThreadId || ws.activeLease || busy.has(ws.id) ||
      windows.some(win => windowInWorkspace({...win,minimized:false},ws)))) return 'adapter_busy';
  return 'provision';
}

async function provision(owner, windows) {
  let request;
  let outcome;
  updateState(state => {
    if (state.settings.allowAdapterReload !== true) { outcome = 'adapter_reload_disabled'; return false; }
    if (state.displayRequest) { outcome = 'pending_verification'; return false; }
    const count = displayCount();
    const now = Date.now();
    outcome = decision(state,windows,protectedWork(),owner,now,count,os.freemem());
    if (outcome !== 'provision') return false;
    request = {owner, count:count+1, startedAt:now, before:Object.keys(state.workspaces)};
    state.displayRequest = request;
    state.lastProvisionAt = now;
  });
  if (!request) return outcome;
  // A failed write may still have reached the driver. Keep the durable
  // request until topology confirms success, preventing duplicate expansion.
  await sendCount(request.count);
  return 'pending_verification';
}

module.exports = {decision, provision};
