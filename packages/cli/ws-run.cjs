// SPDX-License-Identifier: MPL-2.0
'use strict';
// Workspace launcher for GUI dev servers started from an agent's shell:
//   node ws-run.cjs -- npm run dev
// Resolves the calling thread's workspace (QUARTZ_WORKSPACE, then
// CODEX_THREAD_ID), runs the command with QUARTZ_WORKSPACE,
// QUARTZ_WORKSPACE_GENERATION and QUARTZ_WORKSPACE_BOUNDS set, and records a
// claim { pid, workspaceId, generation, threadId, startedAt } in claims.json
// for as long as the command runs. WorkspaceSwitcher.exe homes each new
// top-level window of the claimed process tree onto that workspace once, while
// the workspace is still active, connected and at the claimed generation.
// Require a connected workspace assigned to this agent.
const fs = require('node:fs');
const path = require('node:path');
const { spawn } = require('node:child_process');
const { getDataDir, loadState, resolveWorkspace, normalizeThreadId } = require('../manager/state.cjs');

const CLAIMS_PATH = path.join(getDataDir(), 'claims.json');
const LOCK_WAIT_MS = 2000;
const LOCK_STALE_MS = 3000;

function sleepSync(ms) {
  Atomics.wait(new Int32Array(new SharedArrayBuffer(4)), 0, 0, ms);
}

// Mirrors state.cjs withFileLock / atomicWrite (same sibling .lock file
// discipline the switcher honours), applied to claims.json.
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
  const tmpPath = `${filePath}.${process.pid}.${Date.now()}.${Math.random().toString(36).slice(2, 8)}.tmp`;
  fs.writeFileSync(tmpPath, text, 'utf8');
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

function pidAlive(pid) {
  try { process.kill(pid, 0); return true; } catch (error) { return error.code === 'EPERM'; }
}

// Locked read-modify-write of the claim list; dead launches are dropped, and
// an empty list removes the file.
function updateClaims(mutate) {
  withFileLock(CLAIMS_PATH, () => {
    let claims = [];
    try {
      const parsed = JSON.parse(fs.readFileSync(CLAIMS_PATH, 'utf8').replace(/^﻿/, ''));
      if (Array.isArray(parsed?.claims)) claims = parsed.claims;
    } catch (error) {
      if (error.code !== 'ENOENT') throw error;
    }
    claims = mutate(claims.filter(c => c && Number.isSafeInteger(c.pid) && pidAlive(c.pid)));
    if (claims.length) atomicWrite(CLAIMS_PATH, JSON.stringify({ version: 1, claims }, null, 2));
    else { try { fs.unlinkSync(CLAIMS_PATH); } catch {} }
  });
}

const sep = process.argv.indexOf('--', 2);
const argv = sep >= 0 ? process.argv.slice(sep + 1) : process.argv.slice(2);
if (!argv.length) {
  process.stderr.write('usage: node ws-run.cjs -- <command...>\n');
  process.exit(2);
}

let workspace = null;
try {
  workspace = resolveWorkspace(loadState())?.workspace || null;
  const owner = normalizeThreadId(process.env.AGENT_WORKSPACES_AGENT_ID || process.env.CODEX_THREAD_ID);
  if (!workspace || !owner || normalizeThreadId(workspace.assignedThreadId) !== owner || !workspace.connected || workspace.status !== 'active') throw new Error('An active, assigned workspace is required');
} catch (error) {
  process.stderr.write(`[ws-run] workspace state unreadable (${error.message}); launch refused.\n`);
  process.exit(1);
}

const env = { ...process.env };
if (workspace) {
  const b = workspace.bounds;
  env.AGENT_WORKSPACES_WORKSPACE = workspace.id;
  env.AGENT_WORKSPACES_GENERATION = String(workspace.generation);
  env.AGENT_WORKSPACES_BOUNDS = JSON.stringify(b);
  env.QUARTZ_WORKSPACE = workspace.id;
  env.QUARTZ_WORKSPACE_GENERATION = String(workspace.generation);
  env.QUARTZ_WORKSPACE_BOUNDS = JSON.stringify({ x: b.x, y: b.y, width: b.width, height: b.height });
}

// Through the shell, so npm/npx (.cmd shims) and shell built-ins resolve as typed.
const quote = a => (/^[\w@%+=:,./\\-]+$/.test(a) ? a : `"${a.replace(/"/g, '\\"')}"`);
const child = spawn(argv.map(quote).join(' '), { stdio: 'inherit', env, shell: true });

let claim = null;
function dropClaim() {
  if (!claim) return;
  const mine = claim;
  claim = null;
  try {
    updateClaims(claims => claims.filter(c => !(c.pid === mine.pid && c.startedAt === mine.startedAt)));
  } catch (error) {
    process.stderr.write(`[ws-run] could not remove claim: ${error.message}\n`);
  }
}

if (workspace && child.pid) {
  claim = {
    pid: child.pid,
    workspaceId: workspace.id,
    generation: workspace.generation,
    threadId: normalizeThreadId(process.env.AGENT_WORKSPACES_AGENT_ID || process.env.CODEX_THREAD_ID),
    startedAt: Date.now()
  };
  try {
    updateClaims(claims => [...claims, claim]);
  } catch (error) {
    claim = null;
    process.stderr.write(`[ws-run] could not record claim (${error.message}); windows will not be homed.\n`);
  }
}

// Ctrl+C / Ctrl+Break reach the whole console group, the child included: wait
// for it. Other termination requests are forwarded.
for (const sig of ['SIGINT', 'SIGBREAK']) process.on(sig, () => {});
for (const sig of ['SIGTERM', 'SIGHUP']) process.on(sig, () => { try { child.kill(sig); } catch {} });
process.on('exit', dropClaim);

child.on('error', error => {
  dropClaim();
  process.stderr.write(`[ws-run] failed to start: ${error.message}\n`);
  process.exit(1);
});
child.on('exit', (code, signal) => {
  dropClaim();
  if (signal) {
    process.removeAllListeners(signal);
    process.kill(process.pid, signal);
  }
  process.exit(code ?? 1);
});
