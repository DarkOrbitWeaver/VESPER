import test from 'node:test';
import assert from 'node:assert/strict';
import vm from 'node:vm';
import {readFileSync} from 'node:fs';
import {buildSourceChallenge,validateSourceChallenge,classifySourceDecision,evaluateSourceChallenges,pairedSourceChallenges} from '../../tools/intelligence/source-reference-challenge.mjs';
import {sourceObservation} from '../../tools/intelligence/collect-public-reference.mjs';

const url=s=>'https://media.example.org/'+s;
const exact=url('target.webm'),targetAlt=url('target.mp4'),rival=url('rival.webm'),rivalAlt=url('rival.mp4'),unknown=url('unknown.mp4');
const ctx={frame:'frame',execution:'exec',contextId:2};
const player=(id,src,declaredUrls)=>({id,src,ready:true,played:true,declaredUrl:'',declaredUrls,sourceListComplete:true,...ctx});
const a=player('target',exact,[exact,targetAlt]),b=player('rival',rival,[rival,rivalAlt]);
const spec={expected:exact,competitors:[rival],allowedMedia:[targetAlt,rivalAlt,unknown]};
const candidates=[exact,rival,targetAlt,rivalAlt,unknown].map((u,i)=>({id:'c'+i,url:u,kind:'direct',fromServiceWorker:false}));
const reference={status:'verified',playerId:a.id,resource:exact};
const proof={playerId:b.id,resource:rival,frame:ctx.frame,execution:ctx.execution};
const args={candidateRows:candidates,spec,reference,chosen:'c0',verifiedNegativeIds:['c1'],verifiedRivals:[proof],before:[a,b],after:[a,b]};
const receipt=(extra={})=>buildSourceChallenge({...args,...extra});
const relation=(c,id)=>c.entries.find(e=>e.id===id).relation;
const rank=id=>()=>({selected:id,decisive:true});
test('independent exact and rival labels remain separate from stable declaration associations',()=>{
  const c=receipt();
  assert.deepEqual(c.entries.map(e=>e.relation),['exact-playing-source','proven-rival-source','target-declared-alternate','rival-declared-alternate','unresolved']);
  assert.ok(validateSourceChallenge(c,candidates));
  assert.equal(JSON.stringify(c).includes('https:'),false);
  assert.equal(c.entries.length,5);
});
test('duplicate ownership, changed declarations, recycled context and incomplete snapshots withhold alternate labels',()=>{
  const ambiguous=[a,b,player('another',unknown,[targetAlt])];
  const changed={...a,declaredUrls:[exact,targetAlt,unknown]};
  const recycled={...a,contextId:3};
  for(const after of [ambiguous,[changed,b],[recycled,b],[a,{...b,sourceListComplete:false}],[a]]) {
    const c=receipt({after});
    if(after.length===1)assert.equal(relation(c,'c3'),'unresolved');
    else assert.equal(relation(c,'c2'),'unresolved');
    assert.equal(relation(c,'c0'),'exact-playing-source');
  }
  assert.equal(relation(receipt({before:[{...a,declaredUrls:[exact]},b]}),'c2'),'unresolved');
});
test('a src attribute overrides child alternatives and incomplete lists are not positive evidence',()=>{
  assert.equal(relation(receipt({before:[{...a,declaredUrl:exact},b],after:[{...a,declaredUrl:exact},b]}),'c2'),'unresolved');
  assert.equal(relation(receipt({before:[{...a,sourceListComplete:false},b]}),'c2'),'unresolved');
});
test('unreviewed, opaque-worker and unproven rival alternatives stay unknown',()=>{
  assert.equal(relation(receipt({spec:{...spec,allowedMedia:[]}}),'c2'),'unresolved');
  assert.equal(relation(receipt({candidateRows:candidates.map(c=>c.id==='c2'?{...c,fromServiceWorker:true}:c)}),'c2'),'unresolved');
  assert.equal(relation(receipt({candidateRows:candidates.map(c=>c.id==='c2'?{...c,kind:'hls'}:c)}),'c2'),'unresolved');
  assert.equal(relation(receipt({verifiedRivals:[]}),'c3'),'unresolved');
  assert.equal(relation(receipt({verifiedRivals:[{...proof,execution:'other'}]}),'c3'),'unresolved');
  assert.equal(receipt({reference:{status:'probe-only'}}),null);
});
test('partial evaluator never rewards declared alternatives or counts them as known negatives',()=>{
  const challenge=receipt(),rows=[{caseId:'case-one',challenge,candidates}];
  for(const [id,outcome] of [['c0','exact-playing-source'],['c1','proven-wrong-source'],['c2','target-declared-alternate'],['c3','rival-declared-alternate'],['c4','unresolved-source']]){
    const result=evaluateSourceChallenges(rank(id),rows);
    assert.equal(result.counts[outcome],1);
    assert.equal(result.promotionEligible,false);
    assert.equal(Object.hasOwn(result,'decisivePrecision'),false);
  }
  assert.equal(classifySourceDecision(challenge,candidates,{decisive:false,selected:'c1'}),'abstained');
  assert.throws(()=>classifySourceDecision(challenge,candidates,{decisive:true,selected:'absent'}),/outside/);
});
test('paired comparison distinguishes newly wrong choices from newly unresolved decisions and lost exact matches',()=>{
  const rows=[{caseId:'case-one',challenge:receipt(),candidates}];
  assert.deepEqual(pairedSourceChallenges(rank('c0'),rank('c1'),rows).changes,
    {newProvenWrong:1,correctedProvenWrong:0,lostExact:1,gainedExact:0,newUnresolvedDecisive:0});
  assert.deepEqual(pairedSourceChallenges(rank('c0'),rank('c2'),rows).changes,
    {newProvenWrong:0,correctedProvenWrong:0,lostExact:1,gainedExact:0,newUnresolvedDecisive:1});
  assert.deepEqual(pairedSourceChallenges(rank('c1'),rank('c0'),rows).changes,
    {newProvenWrong:0,correctedProvenWrong:1,lostExact:0,gainedExact:1,newUnresolvedDecisive:0});
});
test('conflicting labels, duplicate receipts, mismatched reference and repeated case IDs are rejected',()=>{
  assert.throws(()=>receipt({verifiedNegativeIds:['c0']}),/Conflicting/);
  assert.throws(()=>receipt({chosen:'c2'}),/reference/);
  const c=receipt(),bad=structuredClone(c);bad.entries[1].resourceSha256=bad.entries[0].resourceSha256;
  assert.throws(()=>validateSourceChallenge(bad,candidates),/Conflicting/);
  const duplicate=structuredClone(c);duplicate.entries[1].id=duplicate.entries[0].id;
  assert.throws(()=>validateSourceChallenge(duplicate,candidates),/Conflicting/);
  const row={caseId:'case-one',challenge:c,candidates};
  assert.throws(()=>evaluateSourceChallenges(rank('c0'),[row,row]),/Repeated/);
});
test('collector joins challenge receipts after projection and does not change inference features or corpus labels',()=>{
  const runtime=vm.createContext({URL});
  for(const file of ['vesper-model.js','vesper-inference.js','vesper-evidence-graph.js'])
    vm.runInContext(readFileSync(new URL('../../extension/'+file,import.meta.url),'utf8'),runtime);
  const responses=candidates.map(c=>({url:c.url,kind:'direct',status:206,fromServiceWorker:false,frame:ctx.frame,execution:ctx.execution}));
  const base=sourceObservation(runtime,spec,[a,b],responses,reference,a.id,[proof]);
  const extended=sourceObservation(runtime,spec,[a,b],responses,reference,a.id,[proof],[a,b]);
  assert.deepEqual(extended.candidates,base.candidates);
  assert.equal(extended.chosen,base.chosen);
  assert.deepEqual(extended.verifiedNegativeIds,base.verifiedNegativeIds);
  assert.deepEqual(extended.sourceChallenge.entries.map(e=>e.relation),receipt().entries.map(e=>e.relation));
  assert.equal(JSON.stringify(extended).includes('https:'),false);
});
