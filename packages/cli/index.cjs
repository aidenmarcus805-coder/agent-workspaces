// SPDX-License-Identifier: MPL-2.0
'use strict';
const { loadState, getDataDir, workspaceIds } = require('../manager/state.cjs');
const path = require('node:path');
const { spawn } = require('node:child_process');
const command = process.argv[2] || 'status';
if (command === 'run') {
  process.argv.splice(2,1);
  require('./ws-run.cjs');
} else if (command === 'status' || command === 'init') {
  const state = loadState();
  console.log(JSON.stringify({ dataDir:getDataDir(), workspaces: workspaceIds(state).map(id => state.workspaces[id]) },null,2));
} else if (command === 'desktop') {
  loadState();
  const executable = path.resolve(__dirname,'../../build/WorkspaceSwitcher.exe');
  const child = spawn(executable,process.argv.slice(3), { detached:true, stdio:'ignore', windowsHide:true });
  child.on('error', error => { console.error(error.message); process.exitCode=1; });
  child.unref();
} else {
  console.error('Usage: agent-workspaces [init | status | desktop | run -- command ...]');
  process.exitCode=2;
}
