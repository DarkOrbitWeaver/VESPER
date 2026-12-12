// Opt-in Windows qualification. No browser registration, production pipe or user data.
import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import { randomUUID } from 'node:crypto';
import { mkdtemp, copyFile, writeFile, readFile, readdir, rm } from 'node:fs/promises';
import { join, resolve, basename } from 'node:path';
import { tmpdir } from 'node:os';
import { performance } from 'node:perf_hooks';
const [baselineArg, candidateArg, fixtureArg] = process.argv.slice(2);
assert.equal(process.platform, 'win32');
assert.ok(baselineArg && candidateArg && fixtureArg);
const baseline = resolve(baselineArg), candidate = resolve(candidateArg), fixture = resolve(fixtureArg);
assert.equal(basename(baseline), 'vesper-qa-host.exe');
assert.equal(basename(candidate), 'vesper-qa-host.exe');
assert.equal(basename(fixture), 'VESPER.exe');
const delay = ms => new Promise(r => setTimeout(r, ms));
async function waitFor(path, ms = 5000) {
  const end = performance.now() + ms;
  while (performance.now() < end) {
    try { return await readFile(path, 'utf8'); } catch (e) { if (e.code !== 'ENOENT') throw e; }
    await delay(10);
  }
  throw Error('Fixture marker timed out: ' + basename(path));
}
async function prepare(host, count, activationDelay = 0) {
  const root = await mkdtemp(join(tmpdir(), 'vesper-activation-qa-'));
  await copyFile(host, join(root, 'vesper-qa-host.exe'));
  await copyFile(fixture, join(root, 'VESPER.exe'));
  await writeFile(join(root, 'fixture.marker'), 'native activation qualification');
  const env = {...process.env, VESPER_QA_PIPE:'vesper-qa-'+randomUUID().replaceAll('-',''),
    VESPER_QA_ACTIVATION_COUNT:String(count), VESPER_QA_ACTIVATION_DELAY:String(activationDelay)};
  return {root, env, ids:[], expected:count};
}
function request(q) {
  const id = randomUUID();
  q.ids.push(id);
  const bytes = Buffer.from(JSON.stringify({v:2,id,type:'hello'}));
  const size = Buffer.alloc(4);
  size.writeUInt32LE(bytes.length);
  const clock = performance.now();
  return new Promise((ok, reject) => {
    const child = spawn(join(q.root,'vesper-qa-host.exe'), [], {env:q.env,windowsHide:true,stdio:['pipe','pipe','pipe']});
    let output=Buffer.alloc(0), stderr='', elapsed;
    const timeout=setTimeout(()=>{child.kill();reject(Error('Native helper timeout'));},16000);
    child.on('error',reject);
    child.stdout.on('data', chunk=>{
      output=Buffer.concat([output,chunk]);
      if(elapsed===undefined && output.length>=4 && output.length>=4+output.readUInt32LE(0)) elapsed=performance.now()-clock;
    });
    child.stderr.on('data',chunk=>{stderr+=chunk.toString();});
    child.on('close',code=>{
      clearTimeout(timeout);
      try {
        assert.equal(code,0,stderr);
        assert.equal(output.length,4+output.readUInt32LE(0));
        const reply=JSON.parse(output.subarray(4));
        assert.equal(reply.id,id);
        assert.equal(reply.ok,true,reply.message);
        assert.equal(reply.message,'fixture');
        assert.ok(Number.isFinite(elapsed));
        ok(elapsed);
      } catch(e){reject(e);}
    });
    child.stdin.on('error',reject);
    child.stdin.end(Buffer.concat([size,bytes]));
  });
}
async function finish(q) {
  await waitFor(join(q.root,'done'));
  const requests=(await readFile(join(q.root,'requests'),'utf8')).trim().split(/\r?\n/);
  assert.equal(requests.length,q.expected);
  assert.deepEqual([...requests].sort(),[...q.ids].sort());
  assert.equal(new Set(requests).size,q.expected);
  const launches=(await readdir(q.root)).filter(n=>n.startsWith('launch-')).length;
  // The marker is written just before exit. Wait until Windows releases executables.
  for(let i=0;i<30;i++){
    try {await rm(q.root,{recursive:true,force:true});return launches;}
    catch(e){if(i===29)throw e;await delay(100);}
  }
}
async function start(q, waitReady=true) {
  const child=spawn(join(q.root,'VESPER.exe'),[],{env:q.env,windowsHide:true,stdio:'ignore'});
  child.on('error',e=>{console.error(e.message);});
  await waitFor(join(q.root,waitReady?'ready':'primary'));
}
async function cold(host) {
  const q=await prepare(host,1);
  const ms=await request(q);
  assert.equal(await finish(q),1);
  return ms;
}
const oldCold=[], newCold=[];
for(let i=0;i<5;i++){
  if(i%2===0){oldCold.push(await cold(baseline));newCold.push(await cold(candidate));}
  else {newCold.push(await cold(candidate));oldCold.push(await cold(baseline));}
}
const oldWarm=await prepare(baseline,20),newWarm=await prepare(candidate,20);
await start(oldWarm);await start(newWarm);
const oldTimes=[],newTimes=[];
for(let i=0;i<20;i++){
  if(i%2===0){oldTimes.push(await request(oldWarm));newTimes.push(await request(newWarm));}
  else{newTimes.push(await request(newWarm));oldTimes.push(await request(oldWarm));}
}
assert.equal(await finish(oldWarm),1);
assert.equal(await finish(newWarm),1);
const starting=await prepare(candidate,1,650);
await start(starting,false);
const startingMs=await request(starting);
assert.equal(await finish(starting),1,'A starting desktop must not be launched again.');
const simultaneous=await prepare(candidate,4);
const simultaneousMs=await Promise.all(Array.from({length:4},()=>request(simultaneous)));
const simultaneousLaunches=await finish(simultaneous);
const quantile=(values,p)=>[...values].sort((a,b)=>a-b)[Math.ceil(values.length*p)-1];
const result={oldCold,newCold,oldWarm:oldTimes,newWarm:newTimes,
  coldMedianGainMs:quantile(oldCold,.5)-quantile(newCold,.5),
  warmP95DeltaMs:quantile(newTimes,.95)-quantile(oldTimes,.95),
  startingMs,simultaneousMs,simultaneousLaunches,exactRequests:55};
console.log(JSON.stringify(result,null,2));
assert.ok(result.coldMedianGainMs>=250,'Cold gain below gate.');
assert.ok(result.warmP95DeltaMs<=10,'Warm p95 regression exceeds gate.');
console.log('PASS isolated native helper activation, exact request identity and single desktop ownership');
