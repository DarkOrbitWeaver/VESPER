// Independent, opt-in public reference collection. Never use an installed
// browser profile, cookies, credentials, private URLs, or the production extension.
// The manifest declares the target before navigation; observations and labels
// are separate from VESPER inference. Direct playback is a narrow sanity set,
// not evidence of social feed or opaque-worker generalization.
// Usage: node tools/intelligence/collect-public-reference.mjs chrome.exe output.json [manifest.json]
import { mkdtemp, readFile, rm, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { join, dirname } from 'node:path';
import { spawn } from 'node:child_process';
import { once } from 'node:events';
import { createHash } from 'node:crypto';
import { pathToFileURL } from 'node:url';
import vm from 'node:vm';
import { evaluate, validateCases, reviewCoverage } from '../../scripts/train-intelligence.mjs';
import { buildSourceChallenge } from './source-reference-challenge.mjs';

const sha = text => createHash('sha256').update(text).digest('hex');
const sleep = ms => new Promise(resolve => setTimeout(resolve, ms));
const opaque = value => typeof value === 'string' && /^[a-z0-9_-]{8,80}$/i.test(value);
const splits = ['train','validation','holdout'];
const publicUrl = value => {
  try {
    const u = new URL(value);
    return u.protocol === 'https:' && !u.username && !u.password && !u.search && !u.hash
      && u.hostname.includes('.') && !/^(?:\d{1,3}\.){3}\d{1,3}$/.test(u.hostname)
      && !/\.(?:localhost|local|internal|test|invalid)$/i.test(u.hostname) && !u.hostname.startsWith('[') ? u.href : null;
  } catch { return null; }
};

// Public demonstration programs already used by the VESPER lab, plus
// separate clips from Google's public media sample bucket. Do not count
// the MP4/WebM versions of one clip as separate programs.
export const defaults = [
  {group:'google-samples',split:'train',programId:'google-fun',page:'https://storage.googleapis.com/gtv-videos-bucket/sample/ForBiggerFun.mp4'},
  {group:'google-samples',split:'train',programId:'google-escape',page:'https://storage.googleapis.com/gtv-videos-bucket/sample/ForBiggerEscapes.mp4'},
  {group:'google-samples',split:'train',programId:'google-meltdown',page:'https://storage.googleapis.com/gtv-videos-bucket/sample/ForBiggerMeltdowns.mp4'},
  {group:'samplelib-public',split:'train',programId:'samplelib-5sec',page:'https://download.samplelib.com/mp4/sample-5s.mp4'},
  {group:'mdn-samples',split:'validation',programId:'mdn-flower',page:'https://mdn.github.io/shared-assets/videos/flower.mp4'},
  {group:'w3c-samples',split:'holdout',programId:'w3c-bunny',page:'https://media.w3.org/2010/05/bunny/trailer.mp4'},
  {group:'w3c-samples',split:'holdout',programId:'w3c-sintel',page:'https://media.w3.org/2010/05/sintel/trailer.mp4'}
];

export function validateManifest(input, { bounded=false } = {}) {
  if (!Array.isArray(input) || !input.length || input.length > 512) throw Error('Invalid manifest size');
  const ids = new Set(), groups = new Map(), expectedUrls = new Set(), resourceSplits = new Map();
  return input.map(row => {
    if (!row || !opaque(row.programId) || !opaque(row.group) || !splits.includes(row.split)
        || !publicUrl(row.page) || (row.expected !== undefined && !publicUrl(row.expected)))
      throw Error('Invalid public reference manifest row');
    const id = row.programId.toLowerCase(), group = row.group.toLowerCase();
    if (ids.has(id)) throw Error('Duplicate program');
    ids.add(id);
    if (groups.has(group) && groups.get(group) !== row.split) throw Error('Family crosses partitions');
    groups.set(group,row.split);
    const expected = row.probeOnly === true ? null : publicUrl(row.expected || row.page);
    if (expected && expectedUrls.has(expected)) throw Error('Duplicate expected resource');
    if (expected) expectedUrls.add(expected);
    const competitors = row.competitors === undefined ? [] : row.competitors;
    if (!Array.isArray(competitors) || competitors.length > (bounded?4:2) || (competitors.length && !expected)
        || competitors.some(v=>!publicUrl(v))) throw Error('Invalid competing resources');
    const urls = competitors.map(publicUrl);
    if (new Set(urls).size !== urls.length || urls.includes(expected)) throw Error('Duplicate competing resource');
    const additional = row.allowedMedia === undefined ? [] : row.allowedMedia;
    if (!Array.isArray(additional) || additional.length > 16 || additional.some(v=>!publicUrl(v)))
      throw Error('Invalid additional public media resources');
    const allowedMedia = [...new Set(additional.map(publicUrl))];
    const tracks=row.allowedTextTracks===undefined?[]:row.allowedTextTracks;
    if(!Array.isArray(tracks)||tracks.length>16||tracks.some(v=>!publicUrl(v)||!new URL(v).pathname.toLowerCase().endsWith('.vtt')||new URL(v).origin!==new URL(row.page).origin))
      throw Error('Invalid public caption resources');
    const allowedTextTracks=[...new Set(tracks.map(publicUrl))];
    for (const resource of [expected,...urls,...allowedMedia].filter(Boolean)) {
      if (resourceSplits.has(resource) && resourceSplits.get(resource)!==row.split)
        throw Error('Resource crosses partitions');
      resourceSplits.set(resource,row.split);
    }
    return {programId:id, group, split:row.split, page:publicUrl(row.page), expected,
      competitors:urls,allowedMedia,allowedTextTracks,probeOnly:row.probeOnly === true};
  });
}

// The optional bounded pilot observes real publisher markup but restricts
// network access to declared public media and first-party page assets. If
// an unreviewed media request is blocked, do not certify that observation.
export function publicRequestPolicy(spec, request, type) {
  let url;
  try { url = new URL(request.url); } catch { return {allow:false,media:type==='Media'}; }
  const media = type==='Media' || /\.(?:mp4|m4v|mov|webm|ogv|ogg|mp3|m4a|aac|wav|m3u8|mpd|m4s|ts)$/i.test(url.pathname);
  if (request.method!=='GET' || url.protocol!=='https:' || url.username || url.password)
    return {allow:false,media};
  if(spec.allowedTextTracks?.includes(url.href))return {allow:true,media:false};
  const approved=[spec.expected,...spec.competitors||[],...spec.allowedMedia||[]].filter(Boolean);
  if (approved.includes(url.href)) return {allow:true,media:true};
  if (media) return {allow:false,media:true};
  if (url.origin!==new URL(spec.page).origin) return {allow:false,media:false};
  if (type==='Document') return {allow:url.href===spec.page,media:false};
  return {allow:['Script','Stylesheet','Image','Font','Manifest'].includes(type),media:false};
}

export function createReferenceBudget({maxBytes=24*1024*1024,maxRequests=180}={}) {
  if (!Number.isSafeInteger(maxBytes)||maxBytes<=0||!Number.isSafeInteger(maxRequests)||maxRequests<=0)
    throw Error('Invalid reference budget');
  const counters={requests:0,receivedBytes:0,blocked:0,blockedMedia:0,exceeded:null};
  return {
    admit(policy) {
      counters.requests++;
      if(counters.requests>maxRequests)counters.exceeded??='request-limit';
      if(!policy.allow||counters.exceeded){counters.blocked++;if(policy.media)counters.blockedMedia++;return false;}
      return true;
    },
    receive(bytes) {
      if(Number.isFinite(bytes)&&bytes>0)counters.receivedBytes+=bytes;
      if(counters.receivedBytes>maxBytes)counters.exceeded??='byte-limit';
      return !!counters.exceeded;
    },
    expire(){counters.exceeded??='time-limit';},
    snapshot(){return {...counters,maxBytes,maxRequests};}
  };
}

// A separate controlled stratum uses actual public media bytes and browser
// observations, but an authored multi-player layout. It is training-only,
// never independent evaluation evidence or a substitute for a social feed.
export function controlledSpecs(manifest) {
  const specs = validateManifest(manifest);
  const training = specs.filter(row => row.split === 'train' && row.expected && !row.probeOnly);
  return training.flatMap((row, i) => {
    const family = training.filter(other => other.group === row.group && other.expected !== row.expected);
    if (!family.length) return [];
    return [{...row, competitors: [family[i % family.length].expected], controlled: true,
      variant: i % 3}];
  });
}

function controlledDocument(spec) {
  const escape = value => value.replace(/&/g,'&amp;').replace(/"/g,'&quot;').replace(/</g,'&lt;');
  const media = (url,width) => '<video src="' + escape(url) + '" width="' + width + '" height="240" controls muted preload="metadata"></video>';
  const target = media(spec.expected,spec.variant===1?280:520);
  const other = spec.competitors.map(url=>media(url,spec.variant===1?520:280)).join('');
  return '<!doctype html><meta charset="utf-8"><style>body{margin:20px;display:flex;gap:20px;align-items:center}video{background:black}</style>'
    + (spec.variant===2?other+target:target+other);
}

const loadRuntime = () => {
  const c = vm.createContext({URL});
  return Promise.all(['vesper-model.js','vesper-inference.js','vesper-evidence-graph.js'].map(async file =>
    [file,await readFile(new URL('../../extension/'+file,import.meta.url),'utf8')])).then(files => {
      for(const [file,code] of files) vm.runInContext(code,c,{filename:file});
      return c;
    });
};

const mediaKind = mime => /^video\/|^audio\//i.test(mime) ? 'direct' :
  /mpegurl/i.test(mime) ? 'hls' : /dash\+xml/i.test(mime) ? 'dash' : null;

// Reference resolution does not call VESPER. A label is emitted only for a
// predeclared, independently observed, playable HTTP resource. No guessed
// labels for blob handles, signed traffic, inaccessible or ambiguous pages.
export function referenceLabel(spec, playback, responses) {
  if (spec.probeOnly || !spec.expected) return {status:'probe-only'};
  const matches = playback.filter(p=>p.src===spec.expected && p.ready && p.played === true && Number.isFinite(p.duration) && p.duration>0);
  if (matches.length !== 1) return {status:'reference-not-established'};
  if (responses.some(r=>r.url===spec.expected && r.frame===matches[0].frame && r.execution===matches[0].execution && r.fromServiceWorker))
    return {status:'worker-mediated-reference-unproven'};
  if (!responses.some(r=>r.url===spec.expected && r.kind==='direct' && r.status>=200 && r.status<300
      && r.frame===matches[0].frame && r.execution===matches[0].execution))
    return {status:'reference-response-missing'};
  return {status:'verified',playerId:matches[0].id,resource:spec.expected};
}

// A scripted choice among several players proves source identity, not natural
// player intent. Keep it available for independent review, never auto-label it.
export function playerIntentLabel(reference, observed, visible) {
  if (reference.status!=='verified') return {status:'reference-unverified',chosen:null};
  if (observed.length!==1 || visible.length!==1 || visible[0].id!==reference.playerId)
    return {status:'requires-independent-intent-review',chosen:null};
  return {status:'verified',chosen:reference.playerId};
}

export function sourceObservation(runtime, spec, playback, responses, reference, selectedPlayerId, verifiedCompetitors = [], beforeVerification = null) {
  const selected = selectedPlayerId ? playback.filter(p=>p.id===selectedPlayerId) : playback;
  const player = selected.length === 1 ? selected[0] : null;
  if (!player || !player.ready || !publicUrl(player.src) || responses.length > 32) return null;
  const graph = runtime.VesperEvidenceGraph.create();
  const scope='public-reference', playerKey='player', generation=1;
  const candidates=[...new Map(responses.filter(item=>publicUrl(item.url)&&item.frame===player.frame
    && item.execution===player.execution)
    .map(item=>[item.url,item])).values()];
  // The same pre-verification representation as live acquisition. Neither a
  // reference label nor a successful native transfer supplies model features.
  const decision=graph.assessPicker({scope,playerKey,generation,sourceUrl:player.src,candidates:candidates.map(item=>({
    url:item.url,kind:item.kind,direct:item.url===player.src,witnessed:false,verified:false,
    compatible:!item.fromServiceWorker,wholeFile:item.wholeFile??null
  }))});
  const admitted=decision.rows.filter(row=>row.compatible);
  const rows=admitted.map(row=>row.features);
  // The reference joins only after observations are constructed. It never
  // selects candidates, changes features, or overrides an abstention.
  const chosen=reference.status==='verified' && reference.playerId===player.id ? admitted.find(row=>candidates[row.index].url===reference.resource)?.features.id : null;
  const verifiedNegativeIds=chosen?admitted.filter(row=>{
    const item=candidates[row.index];
    return item?.url!==reference.resource && spec.competitors?.includes(item?.url) && item?.kind==='direct' && !item.fromServiceWorker
      && verifiedCompetitors.some(rival=>rival.resource===item.url&&rival.playerId!==player.id
        && rival.frame===player.frame&&rival.execution===player.execution);
  }).map(row=>row.features.id):[];
  const sourceChallenge=chosen&&beforeVerification?buildSourceChallenge({
    candidateRows:admitted.map(row=>({id:row.features.id,url:candidates[row.index].url,
      kind:candidates[row.index].kind,fromServiceWorker:candidates[row.index].fromServiceWorker===true})),
    spec,reference,chosen,verifiedNegativeIds,verifiedRivals:verifiedCompetitors,before:beforeVerification,after:playback
  }):null;
  return {candidates:rows,chosen:chosen??null,established:!!chosen,verifiedNegativeIds,...(sourceChallenge?{sourceChallenge}:{})};
}

async function run(chrome,output,manifest,controlled=false,bounded=false) {
  const specs=controlled?controlledSpecs(manifest):validateManifest(manifest,{bounded});
  if(!specs.length)throw Error('No eligible reference cases');
  const runtime=await loadRuntime();
  const root=await mkdtemp(join(bounded?dirname(output):tmpdir(),'vesper-public-reference-'));
  const corpus={player:{train:[],validation:[],holdout:[]},source:{train:[],validation:[],holdout:[]}};
  const observations=[],labels=[],decisions=[],failures=[],networkBudgets=[];
  let proc,socket,serial=0,current=null;
  const pending=new Map();
  function send(method,params={},sessionId){
    return new Promise((resolve,reject)=>{
      const id=++serial,timer=setTimeout(()=>{pending.delete(id);reject(Error('CDP deadline'))},8000);
      pending.set(id,{resolve,reject,timer,method});socket.send(JSON.stringify({id,method,params,...(sessionId?{sessionId}:{})}));
    });
  }
  async function until(fn,ms){const deadline=Date.now()+ms;while(Date.now()<deadline){if(current?.budget?.snapshot().exceeded)throw Error('reference budget exceeded');try{const v=await fn();if(v)return v;}catch{}await sleep(100)}throw Error('deadline')}
  const stopBudget = state => { if(state.stopping)return; state.stopping=true; void send('Target.closeTarget',{targetId:state.target}).catch(()=>{}); };
  const attachBudget = async (state,session) => { if(state.budget)await send('Fetch.enable',{patterns:[{urlPattern:'*',requestStage:'Request'}]},session); };
  try {
    proc=spawn(chrome,['--headless=new','--no-first-run','--no-default-browser-check','--disable-background-networking',
      ...(bounded?['--disable-component-update','--disable-sync','--disable-default-apps','--disable-extensions']:[]),
      '--mute-audio','--autoplay-policy=no-user-gesture-required','--window-size=1120,800','--user-data-dir='+root,
      '--remote-debugging-port=0','about:blank'],{stdio:'ignore',windowsHide:true});
    const [port,path]=(await until(async()=>(await readFile(join(root,'DevToolsActivePort'),'utf8')).trim(),15000)).split(/\r?\n/);
    socket=new WebSocket('ws://127.0.0.1:'+port+path);
    await new Promise((resolve,reject)=>{socket.addEventListener('open',resolve,{once:true});socket.addEventListener('error',reject,{once:true})});
    socket.addEventListener('message',event=>{
      const m=JSON.parse(event.data),p=pending.get(m.id);
      if(p){pending.delete(m.id);clearTimeout(p.timer);m.error?p.reject(Error('CDP '+p.method+' failed ('+Number(m.error.code)+')')):p.resolve(m.result||{});return;}
      if(!current||!current.sessions.has(m.sessionId))return;
      if(m.method==='Fetch.requestPaused' && current.budget) {
        const state=current, {requestId,request,resourceType}=m.params;
        const policy=publicRequestPolicy(state.spec,request,resourceType);
        const allowed=state.budget.admit(policy);
        if(!allowed&&policy.media&&state.blockedMedia.length<16){
          let url;try{url=new URL(request.url);}catch{}
          state.blockedMedia.push({urlSha256:sha(request.url),resourceType,extension:url?.pathname.match(/\.[a-z0-9]{1,8}$/i)?.[0]||null,sameOrigin:url?.origin===new URL(state.spec.page).origin});
        }
        void send(allowed?'Fetch.continueRequest':'Fetch.failRequest',allowed?{requestId}:{requestId,errorReason:'BlockedByClient'},m.sessionId)
          .catch(()=>{if(current===state&&!state.stopping)state.incomplete=true;});
        if(state.budget.snapshot().exceeded)stopBudget(state);
        return;
      }
      if(m.method==='Network.webSocketCreated' && current.budget) {
        current.incomplete=true;stopBudget(current);return;
      }
      if(m.method==='Network.dataReceived' && current.budget) {
        const {dataLength,encodedDataLength}=m.params;
        if(current.budget.receive(Math.max(Number(dataLength)||0,Number(encodedDataLength)||0)))stopBudget(current);
        return;
      }
      if(m.method==='Target.attachedToTarget'){
        const state=current, child=m.params.sessionId, kind=m.params.targetInfo.type;
        if(state.sessions.size>=16||state.attachments.length>=16){state.overflow=true;if(state.budget)stopBudget(state);return;}
        if(!['iframe','worker','service_worker','shared_worker'].includes(kind)){
          if(state.budget){state.incomplete=true;stopBudget(state);}
          return;
        }
        state.sessions.set(child,kind);
        state.attachments.push((async()=>{
          try{
            await send('Network.enable',{},child);
            await attachBudget(state,child);
            // Observe child targets; never evaluate or rewrite a worker.
            if(kind==='iframe')await send('Page.enable',{},child);
            await send('Target.setAutoAttach',{autoAttach:true,waitForDebuggerOnStart:!!state.budget,flatten:true},child);
            if(state.budget)await send('Runtime.runIfWaitingForDebugger',{},child);
          }catch{state.incomplete=true;if(state.budget)stopBudget(state);}
        })());
        return;
      }
      if(m.method==='Target.detachedFromTarget'){
        current.sessions.delete(m.params.sessionId);
        return;
      }
      if(m.method!=='Network.responseReceived')return;
      const r=m.params.response,kind=mediaKind(r.mimeType||''),url=publicUrl(r.url);
      if(!kind||!url||r.status<200||r.status>=300)return;
      const frame=m.params.frameId;
      const key=JSON.stringify([m.sessionId,frame,url]);
      if(!current.responses.has(key)&&current.responses.size>=32){current.overflow=true;return;}
      const length=Number(Object.entries(r.headers||{}).find(([name])=>name.toLowerCase()==='content-length')?.[1]);
      const fromServiceWorker = r.fromServiceWorker === true || current.responses.get(key)?.fromServiceWorker === true;
      current.responses.set(key,{url,kind,status:r.status,frame,execution:m.sessionId,fromServiceWorker,wholeFile:!fromServiceWorker&&r.status===200&&kind==='direct'&&Number.isSafeInteger(length)&&length>0?true:null});
    });
    const browser=(await send('Browser.getVersion')).product;
    await send('Browser.setDownloadBehavior',{behavior:'deny'});
    // A separate browser context per program prevents cross-case cookies and
    // cache reuse. No persistent personal account or extension is loaded.
    for(const spec of specs){
      let context,target,budgetTimer,stage='create-context';
      const caseId=sha('case:'+spec.programId).slice(0,24),sessionId=sha('session:'+spec.programId).slice(0,24);
      const common={group:spec.group,programId:spec.programId,caseId,sessionId};
      try{
        context=(await send('Target.createBrowserContext')).browserContextId;
        await send('Browser.setDownloadBehavior',{behavior:'deny',browserContextId:context});
        stage='create-target';
        target=(await send('Target.createTarget',{url:'about:blank',browserContextId:context})).targetId;
        stage='attach';
        const session=(await send('Target.attachToTarget',{targetId:target,flatten:true})).sessionId;
        current={session,target,spec,sessions:new Map([[session,'page']]),attachments:[],responses:new Map(),overflow:false,incomplete:false,
          budget:bounded?createReferenceBudget():null,blockedMedia:[],stopping:false};
        const state=current;
        if(bounded)budgetTimer=setTimeout(()=>{state.budget.expire();stopBudget(state);},40000);
        await send('Network.enable',{},session);
        await send('Page.enable',{},session);
        await attachBudget(state,session);
        await send('Target.setAutoAttach',{autoAttach:true,waitForDebuggerOnStart:bounded,flatten:true},session);
        stage='navigate';
        if(spec.controlled){
          const tree=await send('Page.getFrameTree',{},session);
          await send('Page.setDocumentContent',{frameId:tree.frameTree.frame.id,html:controlledDocument(spec)},session);
        }else{
          const nav=await send('Page.navigate',{url:spec.page},session);
          if(nav.errorText)throw Error('navigation failed');
        }
        // A WeakMap in a QA-only isolated world binds progression to the same
        // DOM element. Reordered/recycled elements must not inherit old IDs.
        const expression=`(()=>{const state=globalThis.__vesperReference??=( {ids:new WeakMap(),next:0} );
          return [...document.querySelectorAll('video,audio')].slice(0,33).map(v=>{
            if(!state.ids.has(v))state.ids.set(v,++state.next);
            const b=v.getBoundingClientRect(),w=Math.max(0,Math.min(innerWidth,b.right)-Math.max(0,b.left)),h=Math.max(0,Math.min(innerHeight,b.bottom)-Math.max(0,b.top));
            return {id:state.ids.get(v),src:v.currentSrc,declaredUrl:v.getAttribute('src')?v.src:'',declaredUrls:[...v.querySelectorAll('source[src]')].slice(0,16).map(s=>s.src),sourceListComplete:v.querySelectorAll('source[src]').length<=16,area:w*h,visibleFraction:b.width*b.height>0?w*h/(b.width*b.height):0,
              centerDistance:Math.min(1,Math.hypot(b.left+b.width/2-innerWidth/2,b.top+b.height/2-innerHeight/2)/Math.hypot(innerWidth/2,innerHeight/2)),
              ready:v.readyState>=1,played:false,position:v.currentTime,seeking:v.seeking,playing:!v.paused&&!v.ended,progressed:v.currentTime>1,
              controls:v.controls,muted:v.muted,incidentalLoop:v.defaultMuted&&v.autoplay&&v.loop&&!v.controls,
              duration:Number.isFinite(v.duration)?v.duration:null,declaredSource:!!v.getAttribute('src')||!!v.querySelector('source[src]')};
          });
        })()`;
        stage='observe';
        const frame=(await send('Page.getFrameTree',{},session)).frameTree.frame.id;
        const worlds=new Map();
        const readPlayback=async()=>{
          await Promise.allSettled(current.attachments);
          const rows=[],seenFrames=new Set();
          for(const [execution,kind] of current.sessions){
            if(!['page','iframe'].includes(kind))continue;
            let tree;
            try{tree=(await send('Page.getFrameTree',{},execution)).frameTree;}catch{current.incomplete=true;continue;}
            const frames=[tree];
            for(const node of frames){
              frames.push(...(node.childFrames||[]));
              const id=node.frame.id,key=JSON.stringify([execution,id]);
              if(seenFrames.has(id))continue;
              if(seenFrames.size>=16){current.overflow=true;break;}
              try{
                if(!worlds.has(key)){
                  const world=await send('Page.createIsolatedWorld',{frameId:id,worldName:'vesper-reference'},execution);
                  worlds.set(key,world.executionContextId);
                }
                const contextId=worlds.get(key);
                const result=await send('Runtime.evaluate',{expression,contextId,returnByValue:true},execution);
                if(result.exceptionDetails)throw Error('world unavailable');
                seenFrames.add(id);
                const prefix=sha(execution+':'+id+':'+contextId).slice(0,12);
                for(const p of result.result?.value||[])rows.push({...p,id:prefix+'-'+p.id,frame:id,execution,contextId});
              }catch{worlds.delete(key);if(id===frame)current.incomplete=true;}
            }
          }
          if(rows.length>32)current.overflow=true;
          return rows.slice(0,33);
        };
        const declares=(p,url)=>p.declaredUrl===url||p.declaredUrls?.includes(url);
        const matchesUrl=(p,url)=>p.src===url||(!p.src&&declares(p,url));
        let playback=[];
        try{playback=await until(async()=>{const p=await readPlayback();return p.some(v=>v.ready||(!spec.probeOnly&&matchesUrl(v,spec.expected)))?p:null},spec.probeOnly?6000:12000);}
        catch{playback=await readPlayback();}
        const beforeVerification=playback;
        async function playDeclared(candidate,url) {
          const expected=JSON.stringify(url),elementId=Number(candidate.id.split('-').at(-1));
          await send('Runtime.evaluate',{expression:"(()=>{const matches=[...document.querySelectorAll('video,audio')].filter(v=>globalThis.__vesperReference?.ids.get(v)==="+elementId+"&&(v.currentSrc==="+expected+"||(!v.currentSrc&&(v.src==="+expected+"||[...v.querySelectorAll('source[src]')].some(s=>s.src==="+expected+")))));if(matches.length===1){matches[0].muted=true;matches[0].play().catch(()=>{})}})()",contextId:candidate.contextId},candidate.execution);
        }
        // Collect competing traffic from predeclared public examples only,
        // without altering page markup or fabricating network observations.
        const verifiedCompetitors=[];
        for(const url of spec.competitors){
          const candidates=playback.filter(v=>matchesUrl(v,url));
          if(candidates.length!==1)continue;
          const candidate=candidates[0];
          try{
            await playDeclared(candidate,url);
            const rival=await until(async()=>{const p=await readPlayback();return p.find(v=>v.id===candidate.id&&v.src===url&&v.ready&&!v.seeking&&v.position-candidate.position>0.1)},5000);
            verifiedCompetitors.push({resource:url,playerId:rival.id,frame:rival.frame,execution:rival.execution});
          }catch{}
          const elementId=Number(candidate.id.split('-').at(-1));
          try{await send('Runtime.evaluate',{expression:"(()=>{const v=[...document.querySelectorAll('video,audio')].find(v=>globalThis.__vesperReference?.ids.get(v)==="+elementId+");if(v)v.pause()})()",contextId:candidate.contextId},candidate.execution);}catch{}
        }
        if(spec.competitors.length)playback=await readPlayback();
        const matches=playback.filter(v=>matchesUrl(v,spec.expected));
        const targetPlayer=matches.length===1&&!spec.probeOnly?matches[0]:null;
        if(targetPlayer){
          // Prove actual playback, not merely a metadata header. Only play the
          // predeclared public sample, muted in the isolated QA context.
          const before=new Map(playback.map(p=>[p.id,p]));
          await playDeclared(targetPlayer,spec.expected);
          const measure=async()=> (await readPlayback()).map(p=>{
            const prior=before.get(p.id);
            return {...p,played:!!prior&&(prior.src===p.src||(!prior.src&&declares(prior,p.src)))&&prior.frame===p.frame&&prior.execution===p.execution&&prior.contextId===p.contextId&&p.ready
              && !p.seeking&&p.position-prior.position>0.1};
          });
          try{playback=await until(async()=>{const p=await measure();return p.some(v=>v.src===spec.expected&&v.played)?p:null},8000);}
          catch{playback=await readPlayback();}
        }
        stage='label';
        const responses=[...current.responses.values()];
        const budget=current.budget?.snapshot();
        const ref=budget?.exceeded?{status:'budget-exceeded'}:budget?.blockedMedia?{status:'unreviewed-media-blocked'}:
          current.overflow||playback.length>32?{status:'observation-overflow'}:current.incomplete?{status:'observer-incomplete'}:referenceLabel(spec,playback,responses);
        // Nested viewport geometry is not top-level visibility; do not train player intent from it.
        // Do not train a competing-player ranker on the gesture used to establish its reference.
        const playerFeatures=beforeVerification.length>1&&!spec.controlled?beforeVerification:playback;
        const playerRows=playerFeatures.filter(p=>p.area>0&&p.frame===frame&&p.execution===session)
          .map(({src,declaredUrl,declaredUrls,sourceListComplete,played,frame,execution,contextId,position,seeking,...row})=>row);
        const provenRivals=verifiedCompetitors.filter(rival=>responses.some(item=>item.url===rival.resource&&item.frame===rival.frame
          &&item.execution===rival.execution&&item.kind==='direct'&&!item.fromServiceWorker));
        const source=sourceObservation(runtime,spec,playback,responses,ref,targetPlayer?.id,provenRivals,bounded?beforeVerification:null);
        const competingSourceComplete=!!source?.established&&source.verifiedNegativeIds.length>=1
          && source.candidates.length===source.verifiedNegativeIds.length+1;
        observations.push({...common,split:spec.split,players:playerRows,sourceCandidates:source?.candidates||[],
          ...(bounded?{verifiedRivals:provenRivals.map(r=>({resourceSha256:sha(r.resource),playerId:r.playerId})),verifiedNegativeIds:source?.verifiedNegativeIds||[],competingSourceComplete,...(source?.sourceChallenge?{sourceChallenge:source.sourceChallenge}:{})}:{}),
          mediaResponses:responses.length,overflow:current.overflow||playback.length>32,
          contexts:[...current.sessions.values()],frameCount:new Set(playback.map(p=>p.frame)).size,incomplete:current.incomplete});
        const intent=spec.controlled&&ref.status==='verified'&&playerRows.length>=2&&playerRows.some(row=>row.id===ref.playerId)
          ? {status:'controlled-intent',chosen:ref.playerId} : playerIntentLabel(ref,playerFeatures,playerRows);
        labels.push({...common,status:ref.status,player:ref.playerId||null,playerIntent:intent.status,source:source?.established?source.chosen:null});
        const label=spec.controlled?'fixture':'verified';
        if((intent.status==='verified'||intent.status==='controlled-intent')&&playback.every(p=>p.frame===frame&&p.execution===session)
            &&playerFeatures.every(p=>p.frame===frame&&p.execution===session)
            &&playerFeatures.some(p=>p.id===ref.playerId&&matchesUrl(p,ref.resource)))
          corpus.player[spec.split].push({...common,label,chosen:intent.chosen,candidates:playerRows});
        if(source?.established&&(!spec.controlled||source.candidates.length>=2)&&(!bounded||competingSourceComplete))
          corpus.source[spec.split].push({...common,label,chosen:source.chosen,candidates:source.candidates});
        const summarize=rank=>({selected:rank.selected,decisive:rank.decisive,confidence:rank.confidence,reason:rank.reason});
        decisions.push({caseId,player:summarize(runtime.VesperInference.rankPlayers(playerRows)),
          source:summarize(runtime.VesperInference.rankSources(source?.candidates||[]))});
        console.log(JSON.stringify({program:spec.programId,status:ref.status,players:playback.length,resources:responses.length}));
      }catch(e){
        // Do not persist CDP errors that may contain URLs or private values.
        const reason=current?.budget?.snapshot().exceeded||(/^CDP (?:[A-Za-z]+\.[A-Za-z]+ failed \(-?\d+\)|deadline)$/.test(e.message)?e.message:'observer-error');
        failures.push({...common,status:'collection-failed',stage,reason});
        console.log(JSON.stringify({program:spec.programId,status:'collection-failed',stage,reason}));
      }finally{
        clearTimeout(budgetTimer);
        if(current?.budget)networkBudgets.push({...common,...current.budget.snapshot(),blockedMediaDetails:current.blockedMedia});
        current=null;
        if(target)try{await send('Target.closeTarget',{targetId:target})}catch{}
        if(context)try{await send('Target.disposeBrowserContext',{browserContextId:context})}catch{}
      }
    }
    const coverage={},metrics={};
    for(const [kind,schema,rank] of [['player','vesper.player-intent/2',runtime.VesperInference.rankPlayers],['source','vesper.source-association/1',runtime.VesperInference.rankSources]]){
      const partitions=corpus[kind];
      metrics[kind]=Object.fromEntries(splits.map(split=>[split,evaluate(rank,partitions[split])]));
      if(splits.every(split=>partitions[split].length)){
        validateCases(schema,partitions);
        coverage[kind]=reviewCoverage(schema,partitions);
      }else coverage[kind]={ready:false,reason:'missing-partition'};
    }
    const result={format:controlled?'vesper.controlled-reference/1':'vesper.public-reference/1',browser,manifestSha256:sha(JSON.stringify(specs)),
      provenance:controlled?'controlled training-only browser playback; never independent evaluation':
        bounded?'publisher-hosted predeclared direct playback with constrained first-party traffic; not natural intent or representative social/worker corpus':
        'independent predeclared public direct playback reference; not a representative social/worker corpus',
      featureSchemaSha256:sha(await readFile(new URL('../../extension/vesper-inference.js',import.meta.url))),
      graphSha256:sha(await readFile(new URL('../../extension/vesper-evidence-graph.js',import.meta.url))),
      shippedModelSha256:sha(await readFile(new URL('../../extension/vesper-model.js',import.meta.url))),
      observations,labels,decisions,failures,coverage,metrics,...(bounded?{networkBudgets,bounded:true}:{}),...corpus};
    await writeFile(output,JSON.stringify(result,null,2)+'\n',{flag:'wx'});
    console.log(JSON.stringify({verified:labels.filter(l=>l.status==='verified').length,attempted:specs.length,coverage,failures:failures.length}));
  }finally{
    if(socket){try{await send('Browser.close')}catch{}socket.close()}
    if(proc&&proc.exitCode===null){proc.kill();await Promise.race([once(proc,'exit'),sleep(2000)]);}
    await rm(root,{recursive:true,force:true,maxRetries:8,retryDelay:300});
  }
}
if(process.argv[1]&&import.meta.url===pathToFileURL(process.argv[1]).href){
  const [chrome,output,manifestPath,mode]=process.argv.slice(2);
  if(!chrome||!output)throw Error('Specify isolated Chrome executable and new output JSON');
  if(mode&&!['--controlled','--bounded'].includes(mode))throw Error('Unknown reference mode');
  await run(chrome,output,manifestPath?JSON.parse(await readFile(manifestPath,'utf8')):defaults,mode==='--controlled',mode==='--bounded');
}
