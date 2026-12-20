// SPDX-License-Identifier: MPL-2.0
'use strict';
const {spawn, execFileSync} = require('node:child_process');
const fs = require('node:fs');
const path = require('node:path');
const os = require('node:os');
const {alive} = require('./allocation.cjs');
const {getDataDir, updateState, loadState} = require('./state.cjs');
const root = process.env.ANDROID_HOME || path.join(process.env.LOCALAPPDATA || '', 'Android/Sdk');
const emulator = path.join(root, 'emulator/emulator.exe');
const adb = path.join(root, 'platform-tools/adb.exe');
const home = path.join(getDataDir(), 'android');
const serial = 'emulator-5584';
const options = {windowsHide:true, encoding:'utf8', timeout:4000, stdio:['ignore','pipe','pipe']};

function enabled() {
  return [emulator, adb, path.join(home,'AW_Test.ini')].every(file => fs.existsSync(file));
}

function query(...args) {
  return execFileSync(adb, ['-s',serial,...args], options).trim();
}

function currentVM() {
  const vm = loadState().android;
  if (!vm || Date.now() - vm.startedAt < 30000 || alive(vm.pid || vm.managerPid)) return vm;
  if (execFileSync(adb,['devices'],options).includes(serial)) return vm;
  // Verify the child process is gone, even if the emulator launcher exited first.
  const running = execFileSync('tasklist.exe',['/FO','CSV','/NH'],options);
  if (/qemu-system-|emulator\.exe/i.test(running)) return vm;
  return updateState(state => {
    if (state.android?.startedAt === vm.startedAt && state.android.owner === vm.owner) delete state.android;
  }).android;
}

function status(owner) {
  const vm = currentVM();
  if (!vm) return {enabled:enabled(), state:'idle'};
  if (vm.owner !== owner) return {state:'busy', ownerOffline:!alive(vm.managerPid)};
  let ready = false;
  try {
    ready = query('emu','avd','name').split(/[\r\n]+/)[0] === 'AW_Test' &&
      query('shell','getprop','sys.boot_completed') === '1';
  } catch { /* ADB is unavailable during early boot. */ }
  return {state:ready ? 'ready' : vm.state, serial, adb, headless:true};
}

function start(owner, reason) {
  if (!enabled()) throw new Error('Set up a dedicated AW_Test Android device first.');
  const vm = currentVM();
  if (vm?.owner === owner) {
    updateState(state => {
      if (state.android?.owner === owner) state.android.managerPid = process.pid;
    });
    return status(owner);
  }
  if (vm) throw new Error('The Android VM slot is occupied.');
  if (os.freemem() < 6 * 1024 ** 3) throw new Error('Insufficient free RAM for a VM.');
  if (execFileSync(adb,['devices'],options).includes(serial)) throw new Error('Emulator port is occupied.');
  updateState(state => {
    if (state.android) throw new Error('The Android VM slot is occupied.');
    state.android = {owner, reason, state:'starting', startedAt:Date.now(), managerPid:process.pid};
  });
  const child = spawn(emulator, ['-avd','AW_Test','-port','5584','-no-window','-no-audio',
    '-no-boot-anim','-no-snapshot','-read-only','-cores','2','-memory','3072'], {
    env:{...process.env, ANDROID_AVD_HOME:home}, windowsHide:true, detached:true, stdio:'ignore'
  });
  child.on('error', () => updateState(state => {
    if (state.android?.owner === owner && !state.android.pid) delete state.android;
  }));
  if (!child.pid) throw new Error('Android emulator failed to start.');
  child.unref();
  updateState(state => {
    state.android.pid = child.pid;
    state.android.state = 'booting';
  });
  return {state:'booting', serial, headless:true};
}

async function stop(owner) {
  const vm = loadState().android;
  if (!vm || vm.owner !== owner) throw new Error('No owned Android VM.');
  if (query('emu','avd','name').split(/[\r\n]+/)[0] !== 'AW_Test') throw new Error('Unexpected device identity.');
  query('emu','kill');
  for (let i=0; i<40; i++) {
    await new Promise(resolve => setTimeout(resolve,500));
    if (!execFileSync(adb,['devices'],options).includes(serial)) {
      updateState(state => {
        if (state.android?.pid === vm.pid && state.android.owner === owner) delete state.android;
      });
      return {state:'released'};
    }
  }
  throw new Error('Waiting for emulator shutdown. Slot remains reserved.');
}

module.exports = {enabled, status, start, stop};
