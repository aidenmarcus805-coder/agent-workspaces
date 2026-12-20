// SPDX-License-Identifier: MPL-2.0
'use strict';
const { loadState, getDataDir, workspaceIds, configureWorkspace, createWorkspace, getDisplaysPath } = require('../manager/state.cjs');
const path = require('node:path');
const fs = require('node:fs');
const { spawn } = require('node:child_process');
const command = process.argv[2] || 'status';
if (command === 'run') {
  process.argv.splice(2,1);
  require('./ws-run.cjs');
} else if (command === 'status' || command === 'init') {
  const state = loadState();
  console.log(JSON.stringify({ dataDir:getDataDir(), workspaces: workspaceIds(state).map(id => state.workspaces[id]) },null,2));
} else if (['create', 'displays', 'rename', 'route'].includes(command)) {
  const [id, ...values] = process.argv.slice(3);
  try {
    if (command === 'create' || command === 'displays') {
      const file = fs.readFileSync(getDisplaysPath(), 'utf8').replace(/^\uFEFF/, '');
      const displays = JSON.parse(file).displays.filter(display => display.primary === false);
      if (command === 'displays') console.log(JSON.stringify(displays, null, 2));
      else {
        const display = displays.find(item => item.display === id);
        if (!display) throw new Error('Choose a secondary display listed by the switcher.');
        console.log(createWorkspace(values.join(' '), display.display, display.bounds));
      }
    } else {
      const options = command === 'rename' ? { label: values.join(' ') } : { routeApps: values };
      const state = configureWorkspace(id, options);
      console.log(JSON.stringify(state.workspaces[id.trim().toLowerCase()], null, 2));
    }
  } catch (error) {
    console.error(error.code === 'ENOENT' ? 'Start the desktop switcher to discover displays.' : error.message);
    process.exitCode = 1;
  }
} else if (command === 'desktop') {
  loadState();
  const executable = path.resolve(__dirname,'../../build/WorkspaceSwitcher.exe');
  const child = spawn(executable,process.argv.slice(3), { detached:true, stdio:'ignore', windowsHide:true });
  child.on('error', error => { console.error(error.message); process.exitCode=1; });
  child.unref();
} else {
  console.error('Usage: agent-workspaces [init | status | desktop | displays | create DISPLAY LABEL | rename ID LABEL | route ID [APP.exe ...] | run -- command ...]');
  process.exitCode=2;
}
