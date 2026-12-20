// SPDX-License-Identifier: MPL-2.0
'use strict';
const fs = require('node:fs');
const path = require('node:path');
const {getDataDir, getActivityPath, updateState, workspaceIds, windowInWorkspace, leaseLive} = require('./state.cjs');

function alive(pid) {
  if (!Number.isSafeInteger(pid) || pid <= 0) return true;
  try { process.kill(pid, 0); return true; }
  catch (error) { return error.code !== 'ESRCH'; }
}

function optionalJson(file) {
  try { return JSON.parse(fs.readFileSync(file,'utf8').replace(/^\uFEFF/,'')); }
  catch (error) { if (error.code !== 'ENOENT') throw error; }
}

function protectedWork() {
  const claims = optionalJson(path.join(getDataDir(),'claims.json'));
  const activity = optionalJson(getActivityPath());
  const busy = new Set();
  for (const claim of claims?.claims || []) if (alive(claim.pid)) busy.add(claim.workspaceId);
  for (const [id, item] of Object.entries(activity?.workspaces || {})) {
    if (item.inflight) busy.add(id);
  }
  return busy;
}

function clearOwner(state, ws) {
  delete state.threads[ws.assignedThreadId];
  delete ws.reservation;
  ws.assignedThreadId = null;
  ws.assignedThreadTitle = null;
  ws.generation++;
  ws.updatedAt = Date.now();
}

function recover(state, windows, busy, now) {
  const recovered = [];
  for (const ws of Object.values(state.workspaces)) {
    const r = ws.reservation;
    if (!r || r.mode !== 'pooled' || r.owner !== ws.assignedThreadId || r.generation !== ws.generation) continue;
    if (alive(r.pid) || busy.has(ws.id) || ws.activeLease) continue;
    if (!r.missingSince) r.missingSince = now;
    if (now - r.missingSince < 30000) continue;
    if (!ws.connected || ws.status !== 'active' || ws.routeApps?.length || Object.values(state.projects).includes(ws.id)) continue;
    if (windows.some(win => windowInWorkspace({...win, minimized:false},ws))) continue;
    clearOwner(state, ws);
    recovered.push(ws.id);
  }
  return recovered;
}

function allocate({owner, clientPid = process.pid, reason, requested, mode, wait, release, windows, snapshot, now = Date.now()}) {
  let result;
  updateState(state => {
    const busy = protectedWork();
    const unchanged = ws => {
      const before = snapshot.workspaces[ws.id];
      return before && before.generation === ws.generation && before.display === ws.display &&
        ['x','y','width','height'].every(key => before.bounds[key] === ws.bounds[key]);
    };
    if (Object.values(state.workspaces).some(ws => !unchanged(ws))) throw new Error('Display layout changed. Refresh the catalog.');
    const pending = state.displayRequest;
    if (pending) {
      const managed = Object.values(state.workspaces).filter(ws => ws.connected && ws.displayKey?.toUpperCase().includes('DISPLAY#MTT'));
      if (managed.length === pending.count && managed.some(ws => !pending.before.includes(ws.id))) delete state.displayRequest;
      else if (!release && now - pending.startedAt < 30000) throw new Error('Waiting for display topology verification.');
    }
    const firstLoss = Object.values(state.workspaces).some(ws => ws.reservation?.mode === 'pooled' &&
      !ws.reservation.missingSince && !alive(ws.reservation.pid));
    const recovered = release ? [] : recover(state, windows, busy, now);
    const previous = state.waiters || [];
    const queue = previous.filter(ticket => ticket.until > now && alive(ticket.pid));
    state.waiters = queue;
    const owned = Object.values(state.workspaces).find(ws => ws.assignedThreadId === owner);
    const ready = ws => ws.connected && ws.status === 'active' && !busy.has(ws.id) && !leaseLive(ws.activeLease);
    const empty = ws => !windows.some(win => windowInWorkspace({...win,minimized:false},ws));
    if (release) {
      if (!owned || !owned.reservation || owned.reservation.owner !== owner || owned.reservation.pid !== clientPid ||
          (requested && requested !== owned.id) || !ready(owned) || !empty(owned)) {
        throw new Error('Release requires your temporary reservation, no running claims and an empty active display.');
      }
      clearOwner(state, owned);
      result = {workspace:owned, released:true};
      return;
    }
    if (owned) {
      state.waiters = queue.filter(t => t.owner !== owner);
      if ((requested && owned.id !== requested) || !ready(owned)) throw new Error('Your assigned workspace is unavailable for this request.');
      if (owned.reservation && owned.reservation.pid !== clientPid) {
        if (alive(owned.reservation.pid)) throw new Error('Another live session holds this reservation.');
        owned.reservation.pid = clientPid;
        owned.reservation.startedAt = now;
        delete owned.reservation.missingSince;
      }
      result = {workspace:owned, released:false, reused:true};
      return;
    }
    if (requested && !Object.hasOwn(state.workspaces,requested)) throw new Error('Unknown workspace ID.');
    const ticket = queue.find(t => t.owner === owner);
    if (ticket && ticket.requested !== requested) throw new Error('Cancel the previous request before changing targets.');
    if (ticket && ticket.pid !== clientPid) throw new Error('Another session already queued this task.');
    const projects = new Set(Object.values(state.projects));
    const candidates = workspaceIds(state).map(id => state.workspaces[id]).filter(ws =>
      ready(ws) && !ws.assignedThreadId && !projects.has(ws.id) && empty(ws));
    const matches = (ws, id) => id ? ws.id === id : !ws.routeApps?.length;
    // Respect earlier compatible requests without blocking unrelated displays.
    for (const earlier of queue) {
      if (earlier === ticket) break;
      const index = candidates.findIndex(ws => matches(ws, earlier.requested));
      if (index >= 0) candidates.splice(index,1);
    }
    const ws = candidates.find(item => matches(item,requested));
    if (!ws) {
      if (wait && !ticket && queue.length < 64) {
        queue.push({owner, requested, mode, pid:clientPid, since:now, until:now+90000});
      }
      const position = queue.findIndex(t => t.owner === owner) + 1;
      result = {queued:position > 0, position, recovered, retryAfterSeconds:5};
      return firstLoss || !!pending || recovered.length > 0 || previous.length !== queue.length || (wait && !ticket);
    }
    state.waiters = queue.filter(t => t.owner !== owner);
    ws.generation++;
    ws.assignedThreadId = owner;
    ws.assignedThreadTitle = reason.slice(0,200);
    ws.updatedAt = now;
    ws.reservation = {owner, mode, pid:clientPid, startedAt:now, generation:ws.generation};
    state.threads[owner] = ws.id;
    result = {workspace:ws, released:false, recovered};
  });
  return result;
}

module.exports = {allocate, alive, protectedWork};
