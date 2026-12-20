// SPDX-License-Identifier: MPL-2.0
'use strict';
const {execFile} = require('node:child_process');
const {promisify} = require('node:util');
const {randomUUID} = require('node:crypto');
const path = require('node:path');
const os = require('node:os');
const {loadState, updateState} = require('./state.cjs');
const {alive} = require('./allocation.cjs');

async function hyperv(owner, action, reason) {
  const initial = loadState();
  const template = initial.settings.hypervTemplate;
  if (!template) return {state:'disabled', detail:'An offline Hyper-V VHDX template and Hyper-V permissions are required.'};
  if (!path.win32.isAbsolute(template) || !template.toLowerCase().endsWith('.vhdx')) throw new Error('Invalid template path.');
  if (action === 'status' && !initial.hyperv) return {state:'uncreated'};
  if (action === 'start' && os.freemem() < 8 * 1024 ** 3) throw new Error('Insufficient memory for Hyper-V.');
  const operation = randomUUID();
  const {hyperv:vm} = updateState(state => {
    if (!state.hyperv && action !== 'start') throw new Error('No managed VM.');
    state.hyperv ??= {owner, instance:randomUUID(), reason, template};
    const slot = state.hyperv;
    if (slot.owner !== owner || slot.template !== template) throw new Error('Dedicated VM reserved for another owner or template.');
    if (slot.operation && (alive(slot.pid) || Date.now()-slot.at < 120000)) throw new Error('VM operation in progress.');
    Object.assign(slot,{operation,pid:process.pid,at:Date.now()});
  });
  try {
    const {stdout} = await promisify(execFile)('powershell.exe', ['-NoProfile','-NonInteractive','-File',
      path.join(__dirname,'hyperv.ps1'),'-Action',action,'-Instance',vm.instance,'-Template',template],
      {windowsHide:true, timeout:90000});
    return JSON.parse(stdout.replace(/^\uFEFF/,''));
  } finally {
    updateState(state => {
      if (state.hyperv?.operation === operation) delete state.hyperv.operation;
    });
  }
}
module.exports = {hyperv};
