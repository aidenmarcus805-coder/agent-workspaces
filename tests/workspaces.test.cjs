// SPDX-License-Identifier: MPL-2.0
'use strict';
const {test} = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const {spawn} = require('node:child_process');
const readline = require('node:readline');
const root = path.resolve(__dirname,'..');
async function connect(t, env) {
  const child = spawn(process.execPath,[path.join(root,'packages/mcp/server.cjs')], {env:{...process.env, ...env},stdio:['pipe','pipe','inherit']});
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
  return {request, async call(name,args={}){const response=await request('tools/call',{name,arguments:args});return {error:response.result.isError,payload:JSON.parse(response.result.content[0].text)};}};
}
test('MCP catalog, durable reservation, owner fencing and release', async t=>{
  const dir=fs.mkdtempSync(path.join(os.tmpdir(),'agent-workspaces-test-'));
  t.after(()=>fs.rmSync(dir,{recursive:true,force:true}));
  const a=await connect(t,{AGENT_WORKSPACES_DATA_DIR:dir,AGENT_WORKSPACES_AGENT_ID:'test-agent-a'});
  const first=await a.call('workspace_catalog');assert.deepEqual(first.payload.workspaces,[]);
  const state=JSON.parse(fs.readFileSync(path.join(dir,'state.json')));
  // Synthetic geometry, used solely for reservation tests. Never send GUI input.
  state.workspaces.test={id:'test',label:'Test',display:'TEST',bounds:{x:100000,y:100000,width:640,height:480},status:'active',connected:true,generation:1,assignedThreadId:null,activeLease:null};
  fs.writeFileSync(path.join(dir,'state.json'),JSON.stringify(state));
  const tools=await a.request('tools/list');assert.ok(tools.result.tools.some(tool=>tool.name==='workspace_acquire'));assert.ok(!tools.result.tools.some(tool=>tool.name==='get_desktop_state'));
  const acquired=await a.call('workspace_acquire',{reason:'Test reservation',workspace:'test'});assert.equal(acquired.error,undefined,JSON.stringify(acquired.payload));assert.equal(acquired.payload.workspace.assignedThreadId,'test-agent-a');
  const b=await connect(t,{AGENT_WORKSPACES_DATA_DIR:dir,AGENT_WORKSPACES_AGENT_ID:'test-agent-b'});
  const rejected=await b.call('workspace_acquire',{reason:'Test conflict',workspace:'test'});assert.equal(rejected.error,true);
  const wrong=await b.call('workspace_status',{workspace:'test'});assert.equal(wrong.payload.assigned,false);
  const status=await a.call('workspace_status');assert.equal(status.payload.assigned,true);assert.deepEqual(status.payload.scopedWindows,[]);
  const released=await a.call('workspace_release');assert.equal(released.payload.released,true);
  assert.equal((await b.call('workspace_acquire',{reason:'Test handoff',workspace:'test'})).payload.workspace.assignedThreadId,'test-agent-b');
  assert.equal((await b.call('workspace_release')).payload.released,true);
});
