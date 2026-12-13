// Offline research labels only. Declaration associations are not proof of
// equal decoded content, complete media, authorization or byte continuity.
import {createHash} from 'node:crypto';
const SCHEMA='vesper.source-challenge/1';
const RELATIONS=['exact-playing-source','proven-rival-source','target-declared-alternate','rival-declared-alternate','unresolved'];
const OUTCOMES=['exact-playing-source','proven-wrong-source','target-declared-alternate','rival-declared-alternate','unresolved-source','abstained'];
const hash=url=>createHash('sha256').update(url).digest('hex');
const idOk=id=>typeof id==='string'&&/^[a-z0-9_-]{1,128}$/i.test(id);
const scope=(a,b)=>a&&b&&typeof a.frame==='string'&&a.frame===b.frame&&typeof a.execution==='string'
  &&a.execution===b.execution&&Number.isSafeInteger(a.contextId)&&a.contextId===b.contextId;
const same=(a,b)=>scope(a,b)&&a.id===b.id;
function declarations(p) {
  if(p?.sourceListComplete!==true||typeof p.declaredUrl!=='string'||!Array.isArray(p.declaredUrls)
    ||p.declaredUrls.length>16||p.declaredUrls.some(u=>typeof u!=='string'||!u))return null;
  return [...new Set(p.declaredUrl?[p.declaredUrl]:p.declaredUrls)].sort();
}
function stableOwner(url,before,after) {
  if(!Array.isArray(before)||!Array.isArray(after)||before.length>32||after.length>32
    ||[...before,...after].some(p=>!declarations(p)))return null;
  const owners=rows=>rows.filter(p=>declarations(p).includes(url)||p.src===url);
  const a=owners(before),b=owners(after);
  if(a.length!==1||b.length!==1||!same(a[0],b[0]))return null;
  const x=declarations(a[0]),y=declarations(b[0]);
  if(!x.includes(url)||!y.includes(url)||x.length!==y.length||x.some((v,i)=>v!==y[i]))return null;
  return b[0];
}
export function buildSourceChallenge({candidateRows,spec,reference,chosen,verifiedNegativeIds=[],verifiedRivals=[],before=[],after=[]}) {
  if(reference?.status!=='verified'||!idOk(chosen))return null;
  if(!Array.isArray(candidateRows)||!candidateRows.length||candidateRows.length>32)throw Error('Invalid challenge candidates');
  const ids=new Set(candidateRows.map(r=>r.id)),negative=new Set(verifiedNegativeIds);
  if(ids.size!==candidateRows.length||!ids.has(chosen)||candidateRows.some(r=>!idOk(r.id)||typeof r.url!=='string'||!r.url)
    ||negative.has(chosen)||[...negative].some(id=>!ids.has(id)))throw Error('Conflicting challenge IDs');
  if(candidateRows.find(r=>r.id===chosen).url!==reference.resource||reference.resource!==spec.expected)
    throw Error('Exact source does not match reference');
  const targets=after.filter(p=>p.id===reference.playerId&&p.src===reference.resource&&p.ready);
  const target=targets.length===1?targets[0]:null, approved=new Set(spec.allowedMedia||[]);
  const entries=Array.from(candidateRows,r=>{
    const receipt={id:r.id,resourceSha256:hash(r.url),relation:'unresolved'};
    if(r.id===chosen)return {...receipt,relation:'exact-playing-source'};
    if(negative.has(r.id))return {...receipt,relation:'proven-rival-source'};
    if(!target||!approved.has(r.url)||r.kind!=='direct'||r.fromServiceWorker!==false)return receipt;
    const owner=stableOwner(r.url,before,after);
    if(!owner||!owner.ready||!scope(target,owner)||!declarations(owner).includes(owner.src)||owner.src===r.url)return receipt;
    if(same(owner,target))return {...receipt,relation:'target-declared-alternate'};
    const rivals=verifiedRivals.filter(v=>v.playerId===owner.id&&v.resource===owner.src&&v.frame===owner.frame
      &&v.execution===owner.execution&&spec.competitors?.includes(v.resource));
    return rivals.length===1?{...receipt,relation:'rival-declared-alternate'}:receipt;
  });
  const result={schema:SCHEMA,chosen,entries};
  validateSourceChallenge(result,candidateRows);
  return result;
}
export function validateSourceChallenge(c,candidates) {
  if(c?.schema!==SCHEMA||!idOk(c.chosen)||!Array.isArray(c.entries)||!Array.isArray(candidates)
    ||!candidates.length||candidates.length>32||c.entries.length!==candidates.length)throw Error('Invalid challenge');
  const ids=new Set(candidates.map(r=>r.id)),seen=new Set(),hashes=new Set();
  if(ids.size!==candidates.length||[...ids].some(id=>!idOk(id)))throw Error('Invalid candidate IDs');
  for(const e of c.entries) {
    if(!e||!ids.has(e.id)||seen.has(e.id)||!/^[0-9a-f]{64}$/.test(e.resourceSha256||'')||hashes.has(e.resourceSha256)
      ||!RELATIONS.includes(e.relation)||(e.id===c.chosen)!==(e.relation==='exact-playing-source'))throw Error('Conflicting receipt');
    seen.add(e.id);hashes.add(e.resourceSha256);
  }
  if(!seen.has(c.chosen))throw Error('Missing exact reference');
  return true;
}
export function classifySourceDecision(c,candidates,decision) {
  validateSourceChallenge(c,candidates);
  if(!decision||typeof decision.decisive!=='boolean')throw Error('Invalid decision');
  if(!decision.decisive)return 'abstained';
  const e=c.entries.find(r=>r.id===decision.selected);
  if(!e)throw Error('Decision outside candidate set');
  return e.relation==='proven-rival-source'?'proven-wrong-source':e.relation==='unresolved'?'unresolved-source':e.relation;
}
export function evaluateSourceChallenges(rank,cases) {
  if(typeof rank!=='function'||!Array.isArray(cases)||cases.length>8192)throw Error('Invalid evaluation');
  const counts=Object.fromEntries(OUTCOMES.map(k=>[k,0])),results=[],seen=new Set();
  for(const row of cases) {
    if(!idOk(row.caseId)||seen.has(row.caseId))throw Error('Repeated or invalid case');
    seen.add(row.caseId);
    const d=rank(row.candidates),outcome=classifySourceDecision(row.challenge,row.candidates,d);
    counts[outcome]++;
    results.push({caseId:row.caseId,outcome,selected:d.selected??null,decisive:d.decisive});
  }
  return {total:cases.length,counts,results,promotionEligible:false};
}
export function pairedSourceChallenges(baseline,candidate,cases) {
  const before=evaluateSourceChallenges(baseline,cases),after=evaluateSourceChallenges(candidate,cases);
  const unknown=new Set(['target-declared-alternate','rival-declared-alternate','unresolved-source']);
  const changes={newProvenWrong:0,correctedProvenWrong:0,lostExact:0,gainedExact:0,newUnresolvedDecisive:0};
  for(let i=0;i<before.results.length;i++) {
    const a=before.results[i].outcome,b=after.results[i].outcome;
    if(a!=='proven-wrong-source'&&b==='proven-wrong-source')changes.newProvenWrong++;
    if(a==='proven-wrong-source'&&b==='exact-playing-source')changes.correctedProvenWrong++;
    if(a==='exact-playing-source'&&b!=='exact-playing-source')changes.lostExact++;
    if(a!=='exact-playing-source'&&b==='exact-playing-source')changes.gainedExact++;
    if(!unknown.has(a)&&unknown.has(b))changes.newUnresolvedDecisive++;
  }
  return {before,after,changes,promotionEligible:false};
}
