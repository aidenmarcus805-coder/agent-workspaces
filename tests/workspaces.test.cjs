// SPDX-License-Identifier: MPL-2.0
'use strict';
const {test} = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const {spawn, spawnSync} = require('node:child_process');
const readline = require('node:readline');
const root = path.resolve(__dirname,'..');
async function connect(t, env) {
  const shared = process.env.AW_TEST_SHARED === '1';
  const command = shared ? path.join(root,'build/WorkspaceRelay.exe') : process.execPath;
  const args = shared ? [] : [path.join(root,'packages/mcp/server.cjs')];
  const child = spawn(command,args, {env:{...process.env, ...env},stdio:['pipe','pipe','inherit']});
  t.after(()=>child.kill());
  const lines = readline.createInterface({input:child.stdout});
  const pending = new Map(); let next = 0;
  lines.on('line', line => {const msg=JSON.parse(line);pending.get(msg.id)?.(msg);});
  function request(method,params={}) {
    const id=++next;
    return new Promise((resolve,reject)=>{
      const timer=setTimeout(()=>reject(new Error(`Timeout: ${method}`)),15000);
      pending.set(id,msg=>{clearTimeout(timer);pending.delete(id);resolve(msg);});
      child.stdin.write(JSON.stringify({jsonrpc:'2.0',id,method,params})+'\n');
    });
  }
  const init=await request('initialize',{protocolVersion:'2025-06-18',capabilities:{},clientInfo:{name:'workspace-test',version:'0.1.0'}});
  assert.ok(init.result);
  child.stdin.write(JSON.stringify({jsonrpc:'2.0',method:'notifications/initialized'})+'\n');
  return {child, request, async call(name,args={}){const response=await request('tools/call',{name,arguments:args});return {error:response.result.isError,payload:JSON.parse(response.result.content[0].text)};}};
}
test('MCP catalog, durable reservation, owner fencing and release', async t=>{
  const dir=fs.mkdtempSync(path.join(os.tmpdir(),'agent-workspaces-test-'));
  t.after(()=>fs.rmSync(dir,{recursive:true,force:true}));
  const a=await connect(t,{AGENT_WORKSPACES_DATA_DIR:dir,AGENT_WORKSPACES_AGENT_ID:'test-agent-a'});
  const vm = await a.call('workspace_vm',{provider:'hyperv',action:'status'});
  assert.equal(vm.payload.state,'disabled');
  assert.equal((await a.call('workspace_vm',{provider:'android',action:'start'})).error,true);
  const first=await a.call('workspace_catalog');assert.deepEqual(first.payload.workspaces,[]);
  const state=JSON.parse(fs.readFileSync(path.join(dir,'state.json')));
  // Synthetic geometry, used solely for reservation tests. Never send GUI input.
  state.workspaces.test={id:'test',label:'Test',display:'TEST',bounds:{x:100000,y:100000,width:640,height:480},status:'active',connected:true,generation:1,assignedThreadId:null,activeLease:null};
  fs.writeFileSync(path.join(dir,'state.json'),JSON.stringify(state));
  const tools=await a.request('tools/list');assert.ok(tools.result.tools.some(tool=>tool.name==='workspace_acquire'));assert.ok(!tools.result.tools.some(tool=>tool.name==='get_desktop_state'));
  const acquired=await a.call('workspace_acquire',{reason:'Test reservation',workspace:'test'});assert.equal(acquired.error,undefined,JSON.stringify(acquired.payload));assert.equal(acquired.payload.workspace.assignedThreadId,'test-agent-a');
  const repeated = await a.call('workspace_acquire', {reason:'Resume'});
  assert.equal(repeated.payload.workspace.generation, acquired.payload.workspace.generation);
  const inventory = await a.call('list_windows');
  assert.deepEqual(inventory.payload.windows, []);
  assert.equal(inventory.payload.workspace.id, 'test');
  const b=await connect(t,{AGENT_WORKSPACES_DATA_DIR:dir,AGENT_WORKSPACES_AGENT_ID:'test-agent-b'});
  const rejected=await b.call('workspace_acquire',{reason:'Test conflict',workspace:'test'});assert.equal(rejected.error,true);
  const wrong=await b.call('workspace_status',{workspace:'test'});assert.equal(wrong.payload.assigned,false);
  const status=await a.call('workspace_status');assert.equal(status.payload.assigned,true);assert.deepEqual(status.payload.scopedWindows,[]);
  const released=await a.call('workspace_release');assert.equal(released.payload.released,true);
  assert.equal((await b.call('workspace_acquire',{reason:'Test handoff',workspace:'test'})).payload.workspace.assignedThreadId,'test-agent-b');
  assert.equal((await b.call('workspace_release')).payload.released,true);
});

test('live custom layout, routing and ownership survive edits', async t => {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'workspace-layout-'));
  t.after(() => fs.rmSync(dir, {recursive:true, force:true}));
  const env = {...process.env, AGENT_WORKSPACES_DATA_DIR:dir, AGENT_WORKSPACES_AGENT_ID:'layout-test'};
  const client = await connect(t, env);
  const tools = (await client.request('tools/list')).result.tools;
  const schema = tools.find(tool => tool.name === 'workspace_acquire').inputSchema;
  assert.equal(schema.properties.workspace.enum, undefined);
  const {spawnSync} = require('node:child_process');
  function cli(...args) {
    return spawnSync(process.execPath, [path.join(root,'packages/cli/index.cjs'), ...args], {env, encoding:'utf8'});
  }
  const displays = ['primary', 'left', 'center', 'right'].map((display, i) => ({
    display, primary:i === 0, bounds:{x:100000 + i * 800, y:100000, width:640, height:480}
  }));
  fs.writeFileSync(path.join(dir,'displays.json'), JSON.stringify({displays}));
  assert.equal(cli('create','primary','Main').status, 1);
  assert.equal(cli('create','right','Main').stdout.trim(), 'ws-main');
  assert.equal(cli('create','center','Lab').stdout.trim(), 'lab');
  assert.equal(cli('create','left','Lab').stdout.trim(), 'lab-2');
  assert.equal(cli('create','left','Duplicate').status, 1);
  assert.equal(cli('route','lab-2','Example.exe').status, 0);
  assert.equal(cli('route','lab','example.EXE').status, 1);
  const catalog = (await client.call('workspace_catalog')).payload.workspaces;
  assert.deepEqual(catalog.map(ws => ws.id), ['lab-2','lab','ws-main']);
  assert.deepEqual(catalog.map(ws => ws.availability), ['explicit-only','available','available']);
  const claim = await client.call('workspace_acquire',{reason:'Test allocation'});
  assert.equal(claim.payload.workspace.id, 'lab');
  assert.equal(cli('rename','lab','Mobile QA').status, 0);
  const current = (await client.call('workspace_status')).payload.workspace;
  assert.equal(current.label,'Mobile QA');
  assert.equal(current.generation,claim.payload.workspace.generation);
  assert.equal(current.assignedThreadId,'layout-test');
  const takeover = spawnSync(process.execPath, ['-e',
    "require('./packages/manager/state.cjs').assignThread('other','lab')"], {cwd:root, env, encoding:'utf8'});
  assert.match(takeover.stderr,/already assigned/);
  assert.equal((await client.call('workspace_release')).payload.released,true);
  assert.equal(cli('route','lab-2').status,0);
  assert.equal((await client.call('workspace_acquire',{reason:'Reuse'})).payload.workspace.id,'lab-2');
  assert.equal((await client.call('workspace_release')).payload.released,true);
});

test('pooled queue respects FIFO, cancellation, crash grace and dedicated ownership', async t => {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(),'workspace-queue-'));
  t.after(() => fs.rmSync(dir,{recursive:true,force:true}));
  const client = name => connect(t,{AGENT_WORKSPACES_DATA_DIR:dir, AGENT_WORKSPACES_AGENT_ID:name});
  const a = await client('alpha');
  const b = await client('beta');
  const c = await client('gamma');
  const file = path.join(dir,'state.json');
  const ws = {id:'pool',display:'test',bounds:{x:100000,y:100000,width:500,height:500},
    connected:true,status:'active',generation:1,assignedThreadId:null};
  fs.writeFileSync(file,JSON.stringify({workspaces:{pool:ws}}));
  const ask = {reason:'GUI regression', wait:true};
  assert.equal((await a.call('workspace_acquire',ask)).payload.workspace.mode,'pooled');
  assert.equal((await b.call('workspace_acquire',ask)).payload.position,1);
  assert.equal((await c.call('workspace_acquire',ask)).payload.position,2);
  assert.equal((await c.call('workspace_cancel')).payload.queued,false);
  const exited = new Promise(resolve => a.child.once('exit',resolve));
  a.child.kill();
  await exited;
  assert.equal((await b.call('workspace_acquire',ask)).payload.queued,true);
  const age = () => {
    const state = JSON.parse(fs.readFileSync(file));
    state.workspaces.pool.reservation.missingSince = Date.now() - 60000;
    fs.writeFileSync(file,JSON.stringify(state));
  };
  age();
  const waiting = await c.call('workspace_acquire',{...ask,allowProvision:true});
  assert.equal(waiting.payload.position,2);
  assert.equal(waiting.payload.provisioning,'adapter_reload_disabled');
  assert.equal((await b.call('workspace_acquire',{...ask,mode:'dedicated'})).payload.workspace.mode,'dedicated');
  const stopped = new Promise(resolve => b.child.once('exit',resolve));
  b.child.kill();
  await stopped;
  age();
  assert.equal((await c.call('workspace_acquire',ask)).payload.queued,true);
  const resumed = await client('beta');
  assert.equal((await resumed.call('workspace_acquire',ask)).payload.reused,true);
  assert.equal((await resumed.call('workspace_release')).payload.released,true);
  assert.equal((await c.call('workspace_acquire',ask)).payload.workspace.id,'pool');
  assert.equal((await c.call('workspace_release')).payload.released,true);
});

test('the launcher starts a program for the id a reservation returned, and for no other', async t => {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'workspace-launch-'));
  t.after(() => fs.rmSync(dir, {recursive:true, force:true}));
  const none = {AGENT_WORKSPACES_WORKSPACE:'', QUARTZ_WORKSPACE:'', CODEX_THREAD_ID:''};
  const client = await connect(t, {...none, AGENT_WORKSPACES_DATA_DIR:dir, AGENT_WORKSPACES_AGENT_ID:''});
  fs.writeFileSync(path.join(dir,'state.json'), JSON.stringify({workspaces:{
    test:{id:'test', label:'Test', display:'TEST', bounds:{x:100000,y:100000,width:640,height:480}, status:'active', connected:true, generation:1}
  }}));
  const {agentId} = (await client.call('workspace_acquire', {reason:'Launch test', workspace:'test'})).payload;
  const launch = id => spawnSync(process.execPath, [path.join(root,'packages/cli/index.cjs'), 'run', '--', 'echo', 'started'],
    {env:{...process.env, ...none, AGENT_WORKSPACES_DATA_DIR:dir, AGENT_WORKSPACES_AGENT_ID:id}, encoding:'utf8', windowsHide:true});
  const own = launch(agentId);
  assert.equal(own.status, 0, own.stderr);
  assert.match(own.stdout, /started/);
  const other = launch('agent-00000000-0000-4000-8000-000000000000');
  assert.equal(other.status, 1);
  assert.doesNotMatch(other.stdout, /started/);
});

test('provisioning requires sustained demand, spare memory, a safe adapter and a hard cap', () => {
  const {decision} = require('../packages/manager/provision.cjs');
  const ws = {id:'one',connected:true,displayKey:'DISPLAY#MTT1',status:'active',routeApps:['app.exe'],
    bounds:{x:0,y:0,width:800,height:600}};
  const state = {settings:{allowAdapterReload:true,maxVirtualDisplays:2},workspaces:{one:ws},projects:{},
    waiters:[{owner:'test',since:0,until:90000}]};
  const check = (windows=[],time=31000,ram=8e9) => decision(state,windows,new Set(),'test',time,1,ram);
  assert.equal(check([],1000),'wait_for_pool');
  assert.equal(check([],31000,1),'memory_pressure');
  assert.equal(check([{bounds:ws.bounds}]),'adapter_busy');
  assert.equal(check(),'provision');
  state.displayRequest = {};
  assert.equal(check(),'pending_verification');
  state.settings.maxVirtualDisplays = 1;
  assert.equal(check(),'display_limit');
});

test('concurrent connections isolate overlapping request IDs and survive peer exit', async t => {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(),'workspace-clients-'));
  t.after(() => fs.rmSync(dir,{recursive:true,force:true}));
  const clients = await Promise.all(['one','two','three'].map(name =>
    connect(t,{AGENT_WORKSPACES_DATA_DIR:dir,AGENT_WORKSPACES_AGENT_ID:name})));
  const replies = await Promise.all(clients.map(client => client.call('workspace_catalog')));
  assert.deepEqual(replies.map(r => r.payload.agentId), ['one','two','three']);
  const gone = new Promise(resolve => clients[0].child.once('exit',resolve));
  clients[0].child.kill();
  await gone;
  assert.equal((await clients[1].call('workspace_status')).payload.agentId,'two');
});
