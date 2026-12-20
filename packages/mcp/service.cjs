// SPDX-License-Identifier: MPL-2.0
'use strict';
const net = require('node:net');
const readline = require('node:readline');
const {attachSession} = require('./server.cjs');
const driver = require('./driver.cjs');

const name = process.argv[2];
if (!/^AgentWorkspaces-[a-f0-9]{32}$/.test(name)) throw new Error('Invalid pipe name.');
let clients = 0;
let idle;
function scheduleExit() {
  clearTimeout(idle);
  if (clients) return;
  idle = setTimeout(() => {
    server.close();
    driver.shutdown();
  }, 15000);
}

const server = net.createServer(socket => {
  clients++;
  clearTimeout(idle);
  socket.on('error', () => socket.destroy());
  socket.once('close', () => { clients--; scheduleExit(); });
  const lines = readline.createInterface({input:socket, crlfDelay:Infinity});
  socket.setTimeout(5000, () => socket.destroy());
  lines.once('line', header => {
    const match = /^(\d+) ([A-Za-z0-9+/=]*)$/.exec(header);
    if (!match || header.length > 1024) return socket.destroy();
    socket.setTimeout(0);
    const identity = Buffer.from(match[2],'base64').toString('utf8');
    attachSession(socket, socket, identity, Number(match[1]), lines);
  });
});
server.listen('\\\\.\\pipe\\' + name, scheduleExit);
