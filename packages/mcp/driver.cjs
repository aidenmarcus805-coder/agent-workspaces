// SPDX-License-Identifier: MPL-2.0
'use strict';
const {spawn} = require('node:child_process');
const readline = require('node:readline');
const path = require('node:path');

const binary = process.env.CUA_DRIVER_BIN || path.join(process.env.LOCALAPPDATA || '',
  'Programs','Cua','cua-driver','bin','cua-driver.exe');
let child;
let nextId = 0;
let initialized;
const pending = new Map();

function write(message) {
  child.stdin.write(JSON.stringify(message) + '\n');
}

function request(message, respond) {
  const id = ++nextId;
  pending.set(id, response => respond({...response,id:message.id}));
  write({...message,id});
}

function start() {
  child = spawn(binary,['mcp'],{stdio:['pipe','pipe','ignore'],windowsHide:true});
  child.on('error', () => process.exit(1));
  child.on('exit', () => process.exit(1));
  child.stdin.on('error', () => process.exit(1));
  readline.createInterface({input:child.stdout}).on('line', line => {
    let response;
    try { response = JSON.parse(line); } catch { return; }
    if (response.method || !pending.has(response.id)) return;
    const deliver = pending.get(response.id);
    pending.delete(response.id);
    deliver(response);
  });
  initialized = new Promise(resolve => {
    request({jsonrpc:'2.0',method:'initialize',params:{protocolVersion:'2025-06-18',
      clientInfo:{name:'agent-workspaces',version:'0.2.0'},capabilities:{}}}, response => {
      if (!response.result) process.exit(1);
      write({jsonrpc:'2.0',method:'notifications/initialized'});
      resolve(response);
    });
  });
}

function dispatch(message, respond) {
  if (message.method === 'initialize') {
    if (!child) start();
    initialized.then(response => {
      const reply = structuredClone(response);
      reply.id = message.id;
      const version = message.params?.protocolVersion;
      if (['2024-11-05','2025-03-26','2025-06-18','2025-11-25'].includes(version)) reply.result.protocolVersion = version;
      respond(reply);
    });
    return;
  }
  if (message.method === 'notifications/initialized') return;
  if (!child) return;
  // Keep the ownership check and actual driver write in the same synchronous turn.
  request(message, respond);
}

function shutdown() {
  if (child) child.kill();
}

module.exports = {dispatch, shutdown};
