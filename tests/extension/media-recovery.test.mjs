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
