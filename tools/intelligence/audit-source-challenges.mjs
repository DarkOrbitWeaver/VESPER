// Offline, descriptive comparison of redacted publisher-source challenges.
// Usage: node audit-source-challenges.mjs <manifest> <report> <new-output> [candidate-model...]
import {readFileSync,statSync,writeFileSync} from 'node:fs';
import {createHash} from 'node:crypto';
import {join} from 'node:path';
import {fileURLToPath} from 'node:url';
import vm from 'node:vm';
import {validateManifest} from './collect-public-reference.mjs';
import {validateSourceChallenge,evaluateSourceChallenges,pairedSourceChallenges} from './source-reference-challenge.mjs';
const [manifestPath,reportPath,out,...modelPaths]=process.argv.slice(2);
if(!manifestPath||!reportPath||!out||modelPaths.length>8)throw Error('Specify manifest, report, new output and optional candidate models');
const root=fileURLToPath(new URL('../../',import.meta.url)),sha=v=>createHash('sha256').update(v).digest('hex');
function read(p,max=4*1024*1024) {
  if(statSync(p).size>max)throw Error('Input limit');
  const bytes=readFileSync(p);
  if(bytes.length>max)throw Error('Input limit');
  return {data:JSON.parse(bytes.toString('utf8').replace(/^\uFEFF/,'')),digest:sha(bytes)};
}
const manifest=read(manifestPath),report=read(reportPath),specs=validateManifest(manifest.data,{bounded:true}),d=report.data;
if(d.bounded!==true||sha(JSON.stringify(specs))!==d.manifestSha256)throw Error('Unreviewed or mismatched manifest');
for(const [field,file] of [['featureSchemaSha256','vesper-inference.js'],['graphSha256','vesper-evidence-graph.js'],['shippedModelSha256','vesper-model.js']])
  if(sha(readFileSync(join(root,'extension',file)))!==d[field])throw Error('Runtime evidence schema mismatch: '+field);
const cases=[],programs=new Set(),groups=new Map();
for(const o of d.observations||[]) {
  if(!o.sourceChallenge)continue;
  const labels=d.labels.filter(l=>l.caseId===o.caseId);
  const spec=specs.find(v=>v.programId===o.programId);
  const budgets=d.networkBudgets.filter(b=>b.caseId===o.caseId);
  if(!spec||labels.length!==1||labels[0].status!=='verified'||labels[0].source!==o.sourceChallenge.chosen
    ||o.group!==spec.group||o.split!==spec.split||programs.has(o.programId)||o.incomplete||o.overflow
    ||budgets.length!==1||budgets[0].exceeded||budgets[0].blockedMedia)throw Error('Invalid observation lineage');
  programs.add(o.programId);
  if(groups.has(o.group)&&groups.get(o.group)!==o.split)throw Error('Family crosses partitions');
  groups.set(o.group,o.split);
  validateSourceChallenge(o.sourceChallenge,o.sourceCandidates);
  const expected=sha(spec.expected),competitors=new Set(spec.competitors.map(sha)),allowed=new Set(spec.allowedMedia.map(sha));
  const verifiedRivals=new Set((o.verifiedRivals||[]).map(r=>r.resourceSha256));
  const negatives=new Set(o.verifiedNegativeIds||[]);
  for(const e of o.sourceChallenge.entries) {
    if(e.relation==='exact-playing-source'&&e.resourceSha256!==expected)throw Error('Exact receipt disagrees with reviewed target');
    if((e.relation==='proven-rival-source')!==negatives.has(e.id))throw Error('Rival receipt disagrees with original label');
    if(e.relation==='proven-rival-source'&&(!competitors.has(e.resourceSha256)||!verifiedRivals.has(e.resourceSha256)))
      throw Error('Unproved rival receipt');
    if(e.relation.endsWith('-declared-alternate')&&!allowed.has(e.resourceSha256))throw Error('Undeclared alternate receipt');
  }
  cases.push({caseId:o.caseId,programId:o.programId,group:o.group,split:o.split,challenge:o.sourceChallenge,candidates:o.sourceCandidates});
}
if(!cases.length)throw Error('No qualified challenge receipts');
const context=vm.createContext({URL});
vm.runInContext(readFileSync(join(root,'extension','vesper-inference.js'),'utf8'),context);
const I=context.VesperInference;
const models=[join(root,'intelligence','models','active','source-association.json'),...modelPaths].map(p=>{
  const m=read(p,16384);
  if(m.data.schema!=='vesper.source-association/1')throw Error('Not a source-association model');
  return {version:m.data.version,sha256:m.digest,rank:I.createRanker(m.data).rank};
});
const baseline=models[0];
const results=models.map(m=>({version:m.version,sha256:m.sha256,
  evaluation:evaluateSourceChallenges(m.rank,cases),
  paired:pairedSourceChallenges(baseline.rank,m.rank,cases).changes}));
const result={schema:'vesper.source-challenge-audit/1',manifestSha256:manifest.digest,reportSha256:report.digest,
  promotionEligible:false,notes:'Declared alternatives are not proven equivalent. Repeated lineage is not additional independent coverage.',
  cases:cases.map(({candidates,...c})=>c),results};
writeFileSync(out,JSON.stringify(result,null,2)+'\n',{flag:'wx'});
console.log(JSON.stringify({cases:cases.length,results:results.map(r=>({version:r.version,counts:r.evaluation.counts,paired:r.paired})),promotionEligible:false}));
