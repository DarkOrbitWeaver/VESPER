import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import vm from 'node:vm';

const source=readFileSync(new URL('../../extension/content.js',import.meta.url),'utf8');
const api=vm.runInNewContext(source.slice(source.indexOf('  function pendingPlaybackTracks('),source.indexOf('  async function loadFormats('))+'\n({pendingPlaybackTracks,mayWaitForPlayback,awaitPlaybackCopy})',{setTimeout,clearTimeout,Date});
const track=(role='audio',changes={})=>({id:role,role,mimeType:(role==='audio'?'audio':'video')+'/mp4',revision:1,hasInit:true,initLength:128,retainedBytes:1024,totalAppendedBytes:1024,timelineAdjusted:false,bufferedComplete:false,...changes});
const complete=t=>({...t,revision:2,retainedBytes:4096,totalAppendedBytes:4096,bufferedComplete:true});
const fixture=(initial,inspect,changes={})=>({initial,duration:180,signal:new AbortController().signal,isCurrent:()=>true,inspect,assess:tracks=>({verdict:tracks.every(t=>t.bufferedComplete)?'reconstructable-playback':'abstain'}),authorize:async()=>({ok:true}),onStatus(){},delay:1,...changes});

test('deferred copy admits clear incomplete audio or video, not explicit refusal or invalid tracks',()=>{
  for(const roles of [['audio'],['muxed'],['video','audio']]){
    const tracks=roles.map(r=>track(r));
    assert.equal(api.mayWaitForPlayback({code:'no-reusable-source'},tracks,180),true);
    assert.equal(api.mayWaitForPlayback({code:'site-refused'},tracks,180),false);
    assert.equal(api.mayWaitForPlayback({code:'no-media',data:{status:403}},tracks,180),false);
    assert.equal(api.mayWaitForPlayback({code:'no-media'},tracks,Infinity),false);
  }
  for(const invalid of [{hasInit:false},{retentionLoss:'playback-storage-limit'},{timelineAdjusted:true}]){
    assert.equal(api.mayWaitForPlayback({code:'no-media'},[track('audio',invalid)],180),false);
  }
});

for(const roles of [['audio'],['muxed'],['video','audio']]){
  test('waits for complete '+roles.join('/')+' and rechecks authorization before publication',async()=>{
    const initial=roles.map(r=>track(r));let reads=0,gates=0;
    const ready=initial.map(complete);
    const result=await api.awaitPlaybackCopy(fixture(initial,()=>++reads<3?initial:ready,{authorize:async()=>{gates++;return {ok:true}}}));
    assert.equal(result,ready);assert.equal(gates,2);assert.ok(reads>=4);
  });
}

test('rejects changed track, lost bytes and revoked authorization',async()=>{
  const initial=[track()];
  for(const [changed,reason] of [
    [[track('muxed')],'track-changed'],
    [[track('audio',{retainedBytes:512})],'retention-reset'],
    [[track('audio',{timelineAdjusted:true})],'edited-timeline'],
    [[track('audio',{retentionLoss:'playback-storage-limit'})],'retention-lost']
  ]){
    await assert.rejects(api.awaitPlaybackCopy(fixture(initial,()=>changed)),{code:'source-changed',reason});
  }
  await assert.rejects(api.awaitPlaybackCopy(fixture(initial,()=>initial,{currentProblem:()=> 'duration-changed'})),{code:'source-changed',reason:'duration-changed'});
  let gates=0;
  await assert.rejects(api.awaitPlaybackCopy(fixture(initial,()=>initial.map(complete),{authorize:async()=>({ok:++gates===1})})),{code:'blocked'});
});

test('cancels promptly, never publishes after generation change, and stops stalled sessions',async()=>{
  const initial=[track()];const controller=new AbortController();
  const task=api.awaitPlaybackCopy(fixture(initial,()=>initial,{signal:controller.signal,delay:30000}));
  setTimeout(()=>controller.abort(),5);
  await assert.rejects(task,{code:'source-changed'});
  await assert.rejects(api.awaitPlaybackCopy(fixture(initial,()=>initial,{isCurrent:()=>false})),{code:'source-changed'});
  let now=0;
  await assert.rejects(api.awaitPlaybackCopy(fixture(initial,()=>initial,{clock:()=>now+=1000,idleLimit:10})),{code:'playback-wait-timeout'});
});

test('declared media hints are kind-specific, identity-bound and unambiguous',()=>{
  const start=source.indexOf('  function declaredManifest('),end=source.indexOf('  function renderShell(',start);
  const identity='https://example.test/song', manifest='https://cdn.example.test/audio.m3u8';
  let entries=[];
  const discover=vm.runInNewContext(source.slice(start,end)+'\n(declaredManifest)',{
    document:{querySelectorAll:()=>[{textContent:JSON.stringify(entries)}]},
    VesperPlayerSource:{identity:value=>typeof value==='string'?value:null,
      http:value=>{try{const u=new URL(value);return /^https?:$/.test(u.protocol)?u:null}catch{return null}}}
  });
  entries=[{'@type':'AudioObject',url:identity,contentUrl:manifest},{'@type':'VideoObject',url:identity,contentUrl:'https://cdn.example.test/video.mpd'}];
  assert.equal(discover(identity,{tagName:'AUDIO'}),manifest);
  assert.equal(discover(identity,{tagName:'VIDEO'}),'https://cdn.example.test/video.mpd');
  assert.equal(discover('https://example.test/other',{tagName:'AUDIO'}),undefined);
  entries.push({'@type':'AudioObject',url:identity,contentUrl:'https://cdn.example.test/other.m3u8'});
  assert.equal(discover(identity,{tagName:'AUDIO'}),undefined);
});


test('pending copy reports retained bytes, completed tracks and stalls without inventing a percentage',async()=>{
  const initial=[track('video'),track('audio')];
  const controller=new AbortController();
  let now=0,reads=0;
  const statuses=[];
  const task=api.awaitPlaybackCopy(fixture(initial,()=>{
    reads++;
    return reads===1?initial:[complete(initial[0]),initial[1]];
  },{signal:controller.signal,clock:()=>now,onStatus:status=>{
    statuses.push(status);
    if(status.includes('No new data'))controller.abort();
  },delay:1}));
  const timer=setInterval(()=>{now+=5000;},1);
  try {await assert.rejects(task,{code:'source-changed'});}
  finally {clearInterval(timer);}
  assert.ok(statuses.some(s=>s.includes('2 KiB retained')&&s.includes('0/2')));
  assert.ok(statuses.some(s=>s.includes('5 KiB retained')&&s.includes('1/2')));
  assert.ok(statuses.some(s=>s.includes('No new data')));
});
