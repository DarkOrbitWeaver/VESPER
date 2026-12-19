import test from 'node:test';
import assert from 'node:assert/strict';
import {readFileSync} from 'node:fs';
import vm from 'node:vm';

const source=readFileSync(new URL('../../extension/content.js',import.meta.url),'utf8');
const start=source.indexOf('  async function recoverPicker(');
const end=source.indexOf('  function assessRetainedPlayback(',start);
assert(start>=0&&end>start);

function fixture({declarations=[],changed=false,ready=4,current=true,upgrade=false}={}) {
  const player={}, binding={changedAt:1000};
  const lookup={player,started:5000,initialReady:ready,phase:'discover',pageUrl:'https://www.tiktok.com/',postEvidence:[],recovery:0};
  const calls=[];
  const context=vm.createContext({
    Date,document:{hidden:false},panelMedia:lookup,panelRequest:1,video:player,
    setTimeout:fn=>fn(),isCurrentRequest:()=>current,butterflyHidden:()=>false,closePanel(){},
    pageForPlayer:()=>upgrade?'https://www.tiktok.com/embed/v2/7712183433530871060':lookup.pageUrl,
    VesperPlayerSource:{identity:page=>page},sameRecoveryTarget:()=>upgrade,
    playerSource:()=> 'blob:https://www.tiktok.com/fixture',consider:p=>calls.push(['rebind',p]),
    playback:new Map([[player,binding]]),playerFragmentWitness:()=>({fingerprints:changed?['new']:[]}),
    freshPostEvidence:()=>({postResourceUrls:declarations}),
    retainedPickerDraft:null,chosenSources:new Map(),
    loadFormats:async (...args)=>calls.push(args)
  });
  const recover=vm.runInContext(source.slice(start,end)+'\nrecoverPicker;',context);
  const run=reply=>recover(reply,lookup,1,'formats',{fingerprints:[]});
  return {run,calls,lookup};
}
test('one automatic retry when new exact post declarations arrive after a structural miss',async()=>{
  const f=fixture({declarations:['https://example.test/fixture.mp4']});
  assert.equal(await f.run({ok:false,code:'no-media'}),true);
  assert.equal(f.calls.length,1);
  assert.deepEqual(f.calls[0],[true,false,false,1]);
  assert.equal(await f.run({ok:false,code:'no-media'}),false);
  assert.equal(f.calls.length,1);
});
test('unchanged mature playback does not repeat a structural miss',async()=>{
  const f=fixture();
  assert.equal(await f.run({ok:false,code:'no-media'}),false);
  assert.equal(f.calls.length,0);
});
test('access refusals and backoff never trigger automatic retry',async()=>{
  for(const reply of [{code:'site-refused',data:{status:403}},
    {code:'unavailable',data:{status:429}},{code:'unavailable',data:{retryAt:new Date(Date.now()+60000).toISOString()}}]){
    const f=fixture({changed:true});
    assert.equal(await f.run({ok:false,...reply}),false);
    assert.equal(f.calls.length,0);
  }
});
test('a proven identity arriving during recovery rebinds rather than repeating the home-page lookup',async()=>{
  const f=fixture({upgrade:true});
  assert.equal(await f.run({ok:false,code:'no-media'}),true);
  assert.equal(f.calls.length,1);
  assert.equal(f.calls[0][0],'rebind');
});

function addressBarFixture(reply, {protectedPlayer=false,changed=false}={}) {
  const player={duration:60,mediaKeys:protectedPlayer};
  const lookup={player,pageUrl:'https://player.example/embed/8',
    formatSrc:'blob:https://player.example/8',generation:1,playerKey:'player-1',caseId:'case'};
  const requests=[],choices=[];
  let current=true;
  const context=vm.createContext({
    Date,document:{hidden:false},protectedVideos:new Set(),isCurrentRequest:()=>current,
    element:()=>({setAttribute(){}}),renderShell(){},
    send:async request=>{requests.push(request);current=!changed;return reply;},
    retainedPickerDraft:{},choice:null,renderChoices:(...args)=>choices.push(args)
  });
  const start=source.indexOf('  async function tryAddressBarFallback(');
  const end=source.indexOf('  function showBrowserCopy(',start);
  const fallback=vm.runInContext(source.slice(start,end)+'\ntryAddressBarFallback;',context);
  return {requests,choices,run:result=>fallback(result,lookup,1,'Original player','old-poster',60)};
}
test('a terminal media miss returns page formats inside the butterfly and requires a new choice',async()=>{
  const f=addressBarFixture({ok:true,data:{title:'Page media',duration:120,choices:[{index:0}]}});
  assert.equal(await f.run({code:'site-refused',data:{status:403}}),true);
  assert.equal(f.requests.length,1);
  assert.equal(f.requests[0].type,'media-options');
  assert.equal(f.requests[0].addressBarFallback,true);
  assert.equal(f.choices.length,1);
  assert.equal(f.choices[0][0],'Page media');
  assert.equal(f.choices[0][1],'');
  assert.equal(f.choices[0][2],120);
  assert.equal(f.choices[0][3].selectionNeedsChoice,true);
  assert.equal(await f.run({code:'no-media'}),false);
  assert.equal(f.requests.length,1);
});
test('failed fallback stays a failure, and stale or protected playback never renders page choices',async()=>{
  const f=addressBarFixture({ok:false,code:'no-media'});
  assert.equal(await f.run({code:'unavailable'}),false);
  assert.equal(await f.run({code:'unavailable'}),false);
  assert.equal(f.requests.length,1);
  assert.equal(f.choices.length,0);
  const valid={ok:true,data:{choices:[{index:0}]}};
  for(const code of ['protected','blocked','region-restricted','rate-limited','sign-in','cancelled','uncertain-finish']){
    const blocked=addressBarFixture(valid);
    assert.equal(await blocked.run({code}),false);
    assert.equal(blocked.requests.length,0);
  }
  const protectedPlayer=addressBarFixture(valid,{protectedPlayer:true});
  assert.equal(await protectedPlayer.run({code:'no-media'}),false);
  const stale=addressBarFixture(valid,{changed:true});
  assert.equal(await stale.run({code:'no-media'}),true);
  assert.equal(stale.choices.length,0);
  const alreadyFound=addressBarFixture(valid);
  assert.equal(await alreadyFound.run(valid),false);
  assert.equal(alreadyFound.requests.length,0);
});
