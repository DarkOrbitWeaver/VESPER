// Focused regression tests for acquisition ledger and worker byte transport.
// Run: node --test tests/extension/acquisition-recovery.test.mjs
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { resolve, dirname } from 'node:path';
import { fileURLToPath } from 'node:url';
import { createHash, webcrypto } from 'node:crypto';
import vm from 'node:vm';
const root = process.env.VESPER_ACQUISITION_ROOT || resolve(dirname(fileURLToPath(import.meta.url)), '../..');
const src = name => readFileSync(resolve(root, 'extension', name), 'utf8');
const hash = value => createHash('sha256').update(value).digest('hex');
const now = Date.now();
const url = n => 'https://cdn.example.test/object/'+n+'?sig=fixture';
function ledger() {
  const code = src('background.js');
  const start = code.indexOf('function pruneRedirects('), end = code.indexOf('async function saveRedirect(', start);
  assert(start >= 0 && end > start);
  return vm.runInNewContext(code.slice(start, end) + '\n({recordRedirect,completeStoredRedirect})', {evidenceDigest: async value => hash(value)});
}
function hop(from, target, {origin=from, hops=1, requestId='r', document='doc', frame=0, seen=now}={}) {
  return {from:url(from), target:url(target), origin:url(origin), hops, requestId, document, frame, seen, complete:false};
}
function response(n, {documentId='doc', frameId=0, seen=now+20}={}) { return {url:url(n), documentId, frameId, seen}; }

test('restart between redirect hops retains original source and exact final response', async () => {
  const state = {};
  await ledger().recordRedirect(state,hop(0,1));
  const restarted = JSON.parse(JSON.stringify(state));
  await ledger().recordRedirect(restarted,hop(1,2,{seen:now+1}));
  await ledger().recordRedirect(restarted,hop(1,2,{seen:now+1}));
  await ledger().recordRedirect(restarted,hop(2,3,{seen:now+2}));
  assert.equal(await ledger().completeStoredRedirect(restarted,response(3),'r'),true);
  assert.equal(restarted.redirects.length,1);
  const row = restarted.redirects[0];
  assert.equal(row.origin,hash(url(0))); assert.equal(row.target,hash(url(3)));
  assert.equal(row.hops,3); assert.equal(row.complete,true);
  assert(!JSON.stringify(restarted).includes('sig=fixture'));
});
test('hop limit survives a fresh worker at each hop', async () => {
  const state = {};
  for(let i=0;i<6;i++) await ledger().recordRedirect(state,hop(i,i+1,{seen:now+i}));
  assert.equal(await ledger().completeStoredRedirect(state,response(6),'r'),false);
  assert.equal(state.redirects[0].hops,6);
});
test('reject wrong request, document, frame, destination, old timestamps and duplicate completion', async () => {
  const state = {}; const {recordRedirect,completeStoredRedirect}=ledger();
  await recordRedirect(state,hop(0,1));
  for (const [r,id] of [[response(1),'other'],[response(1,{documentId:'other'}),'r'],[response(1,{frameId:1}),'r'],[response(2),'r'],[response(1,{seen:now-1}),'r'],[response(1,{seen:now+30001}),'r']])
    assert.equal(await completeStoredRedirect(state,r,id),false);
  assert.equal(await completeStoredRedirect(state,response(1),'r'),true);
  assert.equal(await completeStoredRedirect(state,response(1),'r'),false);
});
test('a newer discontinuous hop cannot leave the old destination eligible', async()=>{
  const state={}; const {recordRedirect,completeStoredRedirect}=ledger();
  await recordRedirect(state,hop(0,1));
  await recordRedirect(state,hop(9,2,{seen:now+1}));
  assert.equal(await completeStoredRedirect(state,response(1),'r'),false);
  assert.equal(await completeStoredRedirect(state,response(2),'r'),false);
});
test('newer request supersedes older chain without late completion reviving it', async () => {
  const state={}; const {recordRedirect,completeStoredRedirect}=ledger();
  await recordRedirect(state,hop(0,1));
  await recordRedirect(state,hop(0,4,{requestId:'new',seen:now+5}));
  await recordRedirect(state,hop(1,2,{origin:0,hops:2,seen:now+6}));
  assert.equal(await completeStoredRedirect(state,response(2),'r'),false);
  assert.equal(await completeStoredRedirect(state,response(4),'new'),true);
  assert.equal(state.redirects.length,1); assert.equal(state.redirects[0].target,hash(url(4)));
});

function body() {
  return vm.runInNewContext(src('browser-body.js')+'\nVesperBrowserBody', {
    crypto:webcrypto, URL, TextEncoder, TextDecoder, btoa, atob, Uint8Array, setTimeout, clearTimeout, AbortController
  });
}
const bytes = Buffer.alloc(5*1024*1024+127);
for(let i=0;i<bytes.length;i++) bytes[i]=i%251;
const CHUNK=512*1024;
function transfer({badAck=false, loseFinish=false, disconnect=false, cancel=false, delay=25, ranged=false, brokenRange=false, badMime=false, shortBody=false, requireOverlap=false}={}) {
  let peak=0, outstanding=0, cursor=0, id=0, finished=0, closed=false, requests=0, tail=0, releaseFirst;
  const chunks=[], progress=[], handlers={}, controller=new AbortController(), timers=new Set();
  const schedule = (fn,ms) => {const timer=setTimeout(()=>{timers.delete(timer);fn();},ms); timers.add(timer);};
  const reply=(m,data)=>{ if(!closed)handlers.message?.({id:m.id,ok:true,data}); };
  const port={onMessage:{addListener:fn=>handlers.message=fn},onDisconnect:{addListener:fn=>handlers.disconnect=fn},
    disconnect(){if(!closed){closed=true;for(const t of timers)clearTimeout(t);handlers.disconnect?.();}},
    postMessage(m){
      if(m.operation==='begin') {schedule(()=>reply(m,{offset:0,mediaCheck:m.mediaCheck}),0);return;}
      if(m.operation==='append'){
        const chunk=Buffer.from(m.chunk,'base64'); assert.equal(m.offset,cursor); assert.equal(m.digest,hash(chunk));
        cursor+=chunk.length; const end=cursor; chunks.push(chunk); outstanding++; peak=Math.max(peak,outstanding);
        const due=Math.max(performance.now()+delay,tail+1); tail=due;
        const acknowledge=()=>{outstanding--;if(disconnect){port.disconnect();return;} if(cancel){controller.abort();return;}
          reply(m,{offset:badAck && end<=CHUNK?end+1:end});};
        if(requireOverlap && chunks.length===1){
          let released=false;releaseFirst=()=>{if(!released){released=true;acknowledge();}};schedule(releaseFirst,2000);
        }else{if(chunks.length===2)releaseFirst?.();schedule(acknowledge,Math.max(0,due-performance.now()));}
        return;
      }
      if(m.operation==='finish') {finished++;assert.equal(outstanding,0);if(loseFinish){port.disconnect();return;}schedule(()=>reply(m,{accepted:true,offset:cursor,jobId:'fixture'}),0);return;}
      assert.fail('Unexpected native operation '+m.operation);
    }};
  const proof={url:url(0),etag:'"fixture"',mime:'video/mp4',length:bytes.length,credentials:'omit'};
  const fetcher=async(_url,options)=>{
    requests++;
    const start=options.headers?.Range?Number(/bytes=(\d+)-/.exec(options.headers.Range)[1]):0;
    const end=ranged?Math.min(start+700001,bytes.length):bytes.length;
    const actualStart=brokenRange && start?start+1:start;
    const headers={'Content-Type':badMime?'text/html':proof.mime,'ETag':proof.etag,'Content-Length':String(end-start)};
    if(ranged)headers['Content-Range']='bytes '+actualStart+'-'+(end-1)+'/'+bytes.length;
    return new Response(bytes.subarray(start,shortBody?end-1:end),{status:ranged?206:200,headers});
  };
  const t0=performance.now();
  const promise=body().streamFromWorker({proof,title:'fixture',origin:'https://cdn.example.test',nativeHost:'fixture',connectNative:()=>port,makeId:()=>String(++id),transferId:'fixture',signal:controller.signal,onProgress:n=>progress.push(n),fetcher});
  return {promise,stats:()=>({peak,finished,requests,progress,received:Buffer.concat(chunks),ms:performance.now()-t0})};
}
test('worker copy uses a bounded ACK window and preserves all bytes', async t => {
  const run=transfer({requireOverlap:true}); assert.equal((await run.promise).jobId,'fixture');const s=run.stats();
  assert.equal(hash(s.received),hash(bytes)); assert.equal(s.finished,1); assert.equal(s.progress.at(-1),bytes.length);
  assert(s.progress.every((n,i)=>i===0||n>s.progress[i-1]));
  t.diagnostic('gated ACK test peak='+s.peak+', bytes='+bytes.length);
  assert(s.peak>1 && s.peak<=4);
});
test('worker copy preserves byte identity across exact 206 range boundaries', async () => {
  const run=transfer({ranged:true}); await run.promise; const s=run.stats();
  assert.equal(hash(s.received),hash(bytes));assert(s.requests>1);assert.equal(s.finished,1);
});
for (const [name, opts, expected] of [
  ['bad offset', {badAck:true}, /Native copy offset mismatch/],
  ['native disconnect', {disconnect:true}, {code:'host-error'}],
  ['cancellation', {cancel:true}, {code:'cancelled'}],
  ['bad range', {ranged:true,brokenRange:true}, /inconsistent media range/],
  ['misleading MIME', {badMime:true}, {code:'browser-response'}],
  ['short body', {shortBody:true}, /before the selected media was complete/],
]) {
  test('worker copy does not publish: '+name, async()=>{
    const run=transfer(opts);
    await assert.rejects(run.promise, expected);
    assert.equal(run.stats().finished,0);
  });
}
test('lost finish reply stays uncertain, not a fabricated failure or duplicate submission',async()=>{
  const run=transfer({loseFinish:true});await assert.rejects(run.promise,{code:'uncertain-finish'});assert.equal(run.stats().finished,1);
});
test('early watch ignores synthetic events and incognito, throttles trusted media hints',async()=>{
  let listener,policy,clock=0;const sent=[],retention=[];class Media{}
  const context={HTMLMediaElement:Media,performance:{now:()=>clock},
    CustomEvent:class {constructor(type,options){this.type=type;this.detail=options.detail;}},
    VesperBrowserPreferences:{watchPause(fn){policy=fn;}},
    document:{dispatchEvent:event=>retention.push(event.detail),addEventListener:(name,fn,capture)=>{if(name==='loadstart'){assert.equal(capture,true);listener=fn;}}},
    chrome:{extension:{inIncognitoContext:false},runtime:{sendMessage:async m=>sent.push(m)}}};
  vm.runInNewContext(src('media-watch.js'),context);
  listener({isTrusted:true,target:new Media()});assert.equal(sent.length,0);
  policy({ready:true,paused:false});assert.deepEqual(retention,[true]);
  listener({isTrusted:false,target:new Media()});listener({isTrusted:true,target:{}});assert.equal(sent.length,0);
  listener({isTrusted:true,target:new Media()});listener({isTrusted:true,target:new Media()});assert.equal(sent.length,1);
  clock=60000;listener({isTrusted:true,target:new Media()});assert.equal(sent.length,2);assert.equal(sent[0].type,'media-element');
  policy({ready:true,paused:true});clock=120000;listener({isTrusted:true,target:new Media()});assert.equal(sent.length,2);assert.equal(retention.at(-1),false);
  listener=null;context.chrome.extension.inIncognitoContext=true;vm.runInNewContext(src('media-watch.js'),context);assert.equal(listener,null);
});
if(process.env.VESPER_ACQUISITION_BENCH==='1')test('mocked ACK latency sample (5 runs)',async t=>{
  const samples=[];for(let i=0;i<5;i++){const run=transfer();await run.promise;const s=run.stats();assert.equal(hash(s.received),hash(bytes));samples.push({ms:+s.ms.toFixed(1),peak:s.peak});}
  t.diagnostic(JSON.stringify(samples));
});
