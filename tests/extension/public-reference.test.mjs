import test from 'node:test';
import assert from 'node:assert/strict';
import vm from 'node:vm';
import {readFileSync} from 'node:fs';
import {validateManifest,referenceLabel,sourceObservation,playerIntentLabel,controlledSpecs,publicRequestPolicy,createReferenceBudget} from '../../tools/intelligence/collect-public-reference.mjs';

const url='https://cdn.example.org/video.mp4', other='https://cdn.example.org/other.mp4';
const spec={group:'public-family',split:'train',programId:'program-one',page:url};
const [normalized]=validateManifest([spec]);
const player={id:'player-0',src:url,ready:true,played:true,duration:5};
const response={url,kind:'direct',status:206};
const runtime=vm.createContext({URL});
for(const file of ['vesper-model.js','vesper-inference.js','vesper-evidence-graph.js'])
  vm.runInContext(readFileSync(new URL('../../extension/'+file,import.meta.url),'utf8'),runtime);

test('public reference manifest rejects signed URLs, local addresses, duplicate programs and family leakage',()=>{
  for(const page of ['http://example.org/a','https://example.org/a?token=x','https://127.0.0.1/a','https://user:pass@example.org/a','https://private.local/a'])
    assert.throws(()=>validateManifest([{...spec,page}]),/Invalid public/);
  assert.throws(()=>validateManifest([spec,{...spec,page:other}]),/Duplicate program/);
  assert.throws(()=>validateManifest([spec,{...spec,programId:'program-two',page:other,split:'holdout'}]),/Family crosses/);
  assert.throws(()=>validateManifest([spec,{...spec,programId:'program-two'}]),/Duplicate expected resource/);
  assert.throws(()=>validateManifest([{...spec,competitors:[url]}]),/Duplicate competing resource/);
  assert.throws(()=>validateManifest([{...spec,competitors:['https://private.local/a']}]),/Invalid competing resources/);
  assert.throws(()=>validateManifest([{...spec,competitors:[other]},{...spec,group:'second-family',programId:'program-two',page:other,split:'holdout'}]),/Resource crosses partitions/);
  assert.deepEqual(validateManifest([{...spec,competitors:[other]}])[0].competitors,[other]);
});

test('controlled layouts contain only distinct resources from the same training family',()=>{
  const rows=[spec,{...spec,programId:'program-two',page:other},
    {...spec,group:'holdout-family',split:'holdout',programId:'program-three',page:'https://cdn.example.org/holdout.mp4'},
    {...spec,group:'other-training',programId:'program-four',page:'https://cdn.example.org/alone.mp4'}];
  const controlled=controlledSpecs(rows);
  assert.equal(controlled.length,2);
  assert.deepEqual(controlled.map(row=>row.competitors),[[other],[url]]);
  assert.ok(controlled.every(row=>row.split==='train'&&row.controlled));
  assert.equal(controlledSpecs([rows[2]]).length,0);
});

test('reference label requires predeclared identity, actual playback and a successful response, independent of model',()=>{
  assert.equal(referenceLabel(normalized,[player],[response]).status,'verified');
  for(const playback of [[{...player,played:false}],[{...player,src:other}],[player,{...player,id:'player-1'}]])
    assert.equal(referenceLabel(normalized,playback,[response]).status,'reference-not-established');
  assert.equal(referenceLabel(normalized,[player],[]).status,'reference-response-missing');
  assert.equal(referenceLabel(normalized,[player],[{...response,fromServiceWorker:true}]).status,'worker-mediated-reference-unproven');
  assert.equal(referenceLabel(normalized,[{...player,frame:'top'}],[{...response,frame:'child'}]).status,'reference-response-missing');
  assert.equal(referenceLabel(normalized,[{...player,frame:'top'}],[{...response,frame:'top'}]).status,'verified');
  assert.equal(referenceLabel({...normalized,probeOnly:true},[player],[response]).status,'probe-only');
});

test('unreviewed observations cannot become labels and exported model features contain no media URLs',()=>{
  const responses=[response,{url:other,kind:'direct',status:200}];
  const ref=referenceLabel(normalized,[player],responses);
  const observation=sourceObservation(runtime,normalized,[player],responses,ref);
  assert.equal(observation.established,true);
  assert.equal(observation.candidates.length,2);
  assert.equal(JSON.stringify(observation).includes('https:'),false);
  assert.equal(observation.candidates.find(c=>c.id===observation.chosen).exactPlayerUrl,true);
  const unreviewed=sourceObservation(runtime,normalized,[player],responses,{status:'probe-only'});
  assert.equal(unreviewed.established,false);
  assert.equal(unreviewed.chosen,null);
  const competing=[player,{...player,id:'player-1',src:other}];
  assert.equal(sourceObservation(runtime,normalized,competing,responses,ref),null);
  const scoped=sourceObservation(runtime,normalized,competing,responses,ref,player.id);
  assert.equal(scoped.established,true);
  assert.equal(scoped.candidates.length,2);
  const wrong=sourceObservation(runtime,normalized,competing,responses,ref,'player-1');
  assert.equal(wrong.established,false);
  assert.equal(JSON.stringify(scoped).includes('https:'),false);
});

test('scripted competing playback does not establish natural player intent',()=>{
  const ref=referenceLabel(normalized,[player],[response]);
  assert.deepEqual(playerIntentLabel(ref,[player],[player]),{status:'verified',chosen:player.id});
  const rival={...player,id:'player-1',src:other};
  assert.equal(playerIntentLabel(ref,[player,rival],[player,rival]).chosen,null);
  assert.equal(playerIntentLabel(ref,[player,rival],[player]).status,'requires-independent-intent-review');
  assert.equal(playerIntentLabel({status:'probe-only'},[player],[player]).chosen,null);
});


test('bounded public references admit only first-party static assets and explicitly reviewed media',()=>{
  const [scope]=validateManifest([{...spec,page:'https://cdn.example.org/gallery',expected:url,competitors:[other],allowedMedia:['https://cdn.example.org/third.mp4']}]);
  const req=(url,method='GET')=>({url,method});
  assert.deepEqual(publicRequestPolicy(scope,req(scope.page),'Document'),{allow:true,media:false});
  assert.deepEqual(publicRequestPolicy(scope,req(url),'Media'),{allow:true,media:true});
  assert.deepEqual(publicRequestPolicy(scope,req('https://cdn.example.org/third.mp4'),'XHR'),{allow:true,media:true});
  assert.deepEqual(publicRequestPolicy(scope,req('https://cdn.example.org/unreviewed.mp4'),'XHR'),{allow:false,media:true});
  for(const [url,type,method] of [['https://tracker.example.net/script.js','Script','GET'],['https://cdn.example.org/collect','XHR','GET'],[scope.page,'Document','POST'],['https://cdn.example.org/next','Document','GET']])
    assert.equal(publicRequestPolicy(scope,req(url,method),type).allow,false);
  assert.equal(publicRequestPolicy(scope,req('https://cdn.example.org/style.css?v=1'),'Stylesheet').allow,true);
  assert.throws(()=>validateManifest([{...spec,allowedMedia:['https://cdn.example.org/file.mp4?token=x']}]),/Invalid additional/);
  assert.throws(()=>validateManifest([{...spec,allowedMedia:[other]},{...spec,group:'other-family',programId:'program-two',page:other,split:'holdout'}]),/Resource crosses partitions/);
});

test('bounded budget fails closed after request or byte limit and records blocked media separately',()=>{
  const budget=createReferenceBudget({maxBytes:10,maxRequests:3});
  assert.equal(budget.admit({allow:true,media:false}),true);
  assert.equal(budget.admit({allow:false,media:true}),false);
  assert.equal(budget.admit({allow:true,media:true}),true);
  assert.equal(budget.receive(7),false);
  assert.equal(budget.receive(4),true);
  assert.equal(budget.admit({allow:true,media:true}),false);
  assert.deepEqual(budget.snapshot(),{requests:4,receivedBytes:11,blocked:2,blockedMedia:2,exceeded:'byte-limit',maxBytes:10,maxRequests:3});
  const requests=createReferenceBudget({maxBytes:100,maxRequests:1});
  assert.equal(requests.admit({allow:true}),true);
  assert.equal(requests.admit({allow:true}),false);
  assert.equal(requests.snapshot().exceeded,'request-limit');
  const time=createReferenceBudget(); time.expire(); assert.equal(time.admit({allow:true}),false);
  assert.equal(time.snapshot().exceeded,'time-limit');
});

test('independent negative source requires a proven distinct competitor in the same frame and execution',()=>{
  const actual={...player,frame:'top',execution:'exec'};
  const rival={id:'rival',src:other,frame:'top',execution:'exec'};
  const responses=[{...response,frame:'top',execution:'exec'},{url:other,kind:'direct',status:206,frame:'top',execution:'exec'}];
  const ref=referenceLabel(normalized,[actual],responses);
  const proof={resource:other,playerId:rival.id,frame:'top',execution:'exec'};
  const [reviewed]=validateManifest([{...spec,competitors:[other]}]);
  const observed=sourceObservation(runtime,reviewed,[actual,rival],responses,ref,actual.id,[proof]);
  assert.equal(sourceObservation(runtime,normalized,[actual,rival],responses,ref,actual.id,[proof]).verifiedNegativeIds.length,0);
  assert.equal(observed.established,true);
  assert.equal(observed.verifiedNegativeIds.length,1);
  assert.notEqual(observed.verifiedNegativeIds[0],observed.chosen);
  for(const invalid of [{...proof,playerId:actual.id},{...proof,frame:'child'},{...proof,execution:'other'}])
    assert.equal(sourceObservation(runtime,reviewed,[actual,rival],responses,ref,actual.id,[invalid]).verifiedNegativeIds.length,0);
  assert.equal(sourceObservation(runtime,reviewed,[actual,rival],responses,{status:'probe-only'},actual.id,[proof]).verifiedNegativeIds.length,0);
});

 test('only explicitly reviewed same-origin WebVTT tracks are auxiliary, not rival video resources',()=>{
  const track='https://cdn.example.org/approved.vtt';
  const [scope]=validateManifest([{...spec,allowedTextTracks:[track]}]);
  assert.deepEqual(publicRequestPolicy(scope,{url:track,method:'GET'},'Media'),{allow:true,media:false});
  assert.deepEqual(publicRequestPolicy(scope,{url:'https://cdn.example.org/unreviewed.vtt',method:'GET'},'Media'),{allow:false,media:true});
  for(const bad of ['https://other.example.org/track.vtt','https://cdn.example.org/track.mp4','https://cdn.example.org/track.vtt?token=x'])assert.throws(()=>validateManifest([{...spec,allowedTextTracks:[bad]}]),/Invalid public caption/);
});

test('bounded collection can explicitly review four rivals without enlarging the default campaign',()=>{
  const rivals=Array.from({length:4},(_,i)=>'https://cdn.example.org/rival'+i+'.mp4');
  assert.throws(()=>validateManifest([{...spec,competitors:rivals}]),/Invalid competing/);
  assert.equal(validateManifest([{...spec,competitors:rivals}],{bounded:true})[0].competitors.length,4);
  assert.throws(()=>validateManifest([{...spec,competitors:[...rivals,'https://cdn.example.org/fifth.mp4']}],{bounded:true}),/Invalid competing/);
});
