// Controlled offline MSE qualification. Generated repository fixture bytes,
// actual Chromium fetch/append/decode and unmodified production witness. No
// downloaded code, installed extension, native host, or external site traffic.
// Usage: node qualify-adaptive-witness.mjs <chrome> <repo> <sandbox> <new-report>
import {readFile,writeFile,mkdtemp,rm} from 'node:fs/promises';
import {join} from 'node:path';
import {spawn,spawnSync} from 'node:child_process';
import {once} from 'node:events';
import {createHash} from 'node:crypto';
import vm from 'node:vm';
const [chrome,repo,sandbox,out,mode,ffmpeg]=process.argv.slice(2);
const abrMode=mode==='--abr-continuity';
const pickerReset=mode==='--picker-reset'||abrMode,rangeMode=mode==='--range-witness';
if(!chrome||!repo||!sandbox||!out)throw Error('Missing explicit paths');
const sha=x=>createHash('sha256').update(x).digest('hex');
const sleep=ms=>new Promise(r=>setTimeout(r,ms));
const profile=await mkdtemp(join(sandbox,'adaptive-chrome-'));
const fixtures=join(repo,'tests','Vesper.Tests','Fixtures','Media');
const checksums=JSON.parse(await readFile(join(fixtures,'SHA256.json'),'utf8'));
const blobs={};
for(const name of ['av-init.mp4','av-1.m4s','av-2.m4s','av-3.m4s']){
  const data=await readFile(join(fixtures,name));
  if(data.length!==checksums[name].bytes||sha(data)!==checksums[name].sha256)throw Error('Fixture checksum mismatch');
  blobs[name]=data;
}
const avcc=blobs['av-init.mp4'].indexOf(Buffer.from('avcC'));
if(avcc<0)throw Error('Missing AVC config');
const codec='avc1.'+blobs['av-init.mp4'].subarray(avcc+5,avcc+8).toString('hex');
const mime='video/mp4; codecs="'+codec+',mp4a.40.2"';
const paths={init:'/shared/init.mp4',shared:'/shared/seg-1.m4s',a2:'/a/seg-2.m4s',a3:'/a/seg-3.m4s',b2:'/b/seg-2.m4s',b3:'/b/seg-3.m4s'};
const streamA=[paths.shared,paths.a2,paths.a3],streamB=[paths.shared,paths.b2,paths.b3];
const playlist=segments=>['#EXTM3U','#EXT-X-VERSION:7','#EXT-X-TARGETDURATION:1','#EXT-X-PLAYLIST-TYPE:VOD','#EXT-X-MAP:URI="'+paths.init+'"',...segments.flatMap(p=>['#EXTINF:1.0,',p]),'#EXT-X-ENDLIST'].join('\n');
const mpd=segments=>'<MPD xmlns="urn:mpeg:dash:schema:mpd:2011" type="static" mediaPresentationDuration="PT3S"><Period><AdaptationSet contentType="video" mimeType="video/mp4"><Representation id="v" bandwidth="1200000" codecs="'+codec+'"><SegmentList timescale="1" duration="1"><Initialization sourceURL="'+paths.init+'"/>'+segments.map(p=>'<SegmentURL media="'+p+'"/>').join('')+'</SegmentList></Representation></AdaptationSet></Period></MPD>';
const scripts=await Promise.all(['player-source','media-source-witness'].map(n=>readFile(join(repo,'extension',n+'.js'))));
const contentNames=['theme','player-source','vesper-companion','vesper-intelligence','vesper-model','vesper-inference','vesper-control-evidence','vesper-evidence-graph','browser-preferences','browser-body','content'];
const content=pickerReset?await Promise.all(contentNames.map(n=>readFile(join(repo,'extension',n+'.js'),'utf8'))):[];
if(pickerReset){
  const last=content.length-1;
  if(!/\}\)\(\);\s*$/.test(content[last]))throw Error('Unexpected content closure');
  content[last]=content[last].replace(/\}\)\(\);\s*$/, `window.__pickerProbe={snapshot:player=>pickerPlayerState(player),
    matches:(player,before)=>matchesPickerPlayer({player,playerState:before}),
    binding:player=>playback.get(player)?.generation||0,
    panel:()=>panelMedia?{generation:panelMedia.generation,attempt:panelMedia.attempt,playerKey:panelMedia.playerKey,request:panelRequest}:null,
    current:request=>isCurrentRequest(request),
    setStage:(stage,attempt)=>{if(panelMedia)panelMedia[stage==='source'?'sourceAttempt':'submitAttempt']=attempt;}};})();`);
}
const atlas=pickerReset?'data:image/png;base64,'+(await readFile(join(repo,'extension','icons','vesper-companion-atlas.png'))).toString('base64'):'';
const routes=new Map([
 ['/',['text/html; charset=utf-8',Buffer.from('<!doctype html><meta charset=utf-8><title>Controlled adaptive fixture</title><video id="a" muted width="480" height="270"></video><video id="b" muted width="480" height="270"></video><script src="/player-source.js"></script><script src="/media-source-witness.js"></script>')]],
 ['/player-source.js',['text/javascript',scripts[0]]],['/media-source-witness.js',['text/javascript',scripts[1]]],
 ['/a/index.m3u8',['application/vnd.apple.mpegurl',Buffer.from(playlist(streamA))]],
 ['/b/index.mpd',['application/dash+xml',Buffer.from(mpd(streamB))]],
 ['/shared-only.m3u8',['application/vnd.apple.mpegurl',Buffer.from(playlist([paths.shared]))]],
 [paths.init,['video/mp4',blobs['av-init.mp4']]],[paths.shared,['video/mp4',blobs['av-1.m4s']]],
 [paths.a2,['video/mp4',blobs['av-2.m4s']]],[paths.a3,['video/mp4',blobs['av-3.m4s']]],
 [paths.b2,['video/mp4',blobs['av-2.m4s']]],[paths.b3,['video/mp4',blobs['av-3.m4s']]]
]);
// Encode the same deterministic source independently at two resolutions, plus
// unrelated content with the same timeline/encoder configuration. Never infer
// semantic identity from these shared parameters.
const abr={};
if(abrMode){
  if(!ffmpeg)throw Error('ABR mode requires explicit FFmpeg executable');
  for(const [id,source,scale] of [['low','testsrc2=size=320x180:rate=24','160:90'],['high','testsrc2=size=320x180:rate=24','320:180'],['rival','smptebars=size=320x180:rate=24','320:180']]){
    const p=spawnSync(ffmpeg,['-hide_banner','-loglevel','error','-f','lavfi','-i',source,'-t','4','-vf','scale='+scale,'-an','-c:v','libx264','-profile:v','baseline','-level:v','3.0','-pix_fmt','yuv420p','-g','24','-keyint_min','24','-sc_threshold','0','-bf','0','-threads','1','-movflags','empty_moov+default_base_moof+frag_keyframe','-f','mp4','pipe:1'],{maxBuffer:8*1024*1024,timeout:20000,windowsHide:true});
    if(p.status!==0)throw Error('FFmpeg '+id+': '+String(p.stderr||p.error));
    const bytes=p.stdout,starts=[];
    for(let i=0;i+8<=bytes.length;){const n=bytes.readUInt32BE(i),type=bytes.toString('ascii',i+4,i+8);if(n<8||i+n>bytes.length)throw Error('Invalid generated box');if(type==='moof')starts.push(i);if(type==='mfra'){starts.push(i);break;}i+=n;}
    if(starts.length!==5)throw Error('Expected four fragments and trailer: '+id);
    const init=bytes.subarray(0,starts[0]),at=init.indexOf(Buffer.from('avcC'));
    if(at<0)throw Error('Missing generated AVC config');
    const prefix='/abr/'+id;
    const pieces=[init,...starts.slice(0,-1).map((start,i)=>bytes.subarray(start,starts[i+1]))];
    const urls=pieces.map((part,i)=>{const url=prefix+'/'+i+'.mp4';routes.set(url,['video/mp4',part]);return url;});
    abr[id]={mime:'video/mp4; codecs="avc1.'+init.subarray(at+5,at+8).toString('hex')+'"',urls,hashes:pieces.map(sha),size:scale};
  }
  if(abr.low.hashes[1]===abr.high.hashes[1]||abr.high.hashes[1]===abr.rival.hashes[1])throw Error('Expected independently encoded media');
}
const extents=[];let offset=0;
for(const data of Object.values(blobs)){extents.push({offset,length:data.length});offset+=data.length;}
const rangeBody=Buffer.concat(Object.values(blobs)),rangePath='/r/whole.mp4';
const rangeManifest=['#EXTM3U','#EXT-X-VERSION:7','#EXT-X-TARGETDURATION:1','#EXT-X-PLAYLIST-TYPE:VOD','#EXT-X-MAP:URI="'+rangePath+'",BYTERANGE="'+extents[0].length+'@0"',...extents.slice(1).flatMap(e=>['#EXTINF:1.0,','#EXT-X-BYTERANGE:'+e.length+'@'+e.offset,rangePath]),'#EXT-X-ENDLIST'].join('\n');
if(rangeMode)routes.set(rangePath,['video/mp4',rangeBody]);
const requests=[];
const origin='https://adaptive.example.test';
const report={schema:'vesper.controlled-adaptive-witness/1',status:'not-run',notes:'Controlled fixture delivery lineages, not independent website/program evidence. Rival URLs intentionally serve identical generated bytes. Browser test enables retention only in its disposable page and does not run native manifest verifier.',codec:mime,fixtureHashes:Object.fromEntries(Object.entries(blobs).map(([k,v])=>[k,sha(v)])),cases:[]};
let proc,ws,session,serial=0;
const pending=new Map();
function send(method,params={},id=session){return new Promise((resolve,reject)=>{
  const n=++serial,timer=setTimeout(()=>{pending.delete(n);reject(Error('CDP timeout '+method));},12000);
  pending.set(n,{resolve,reject,timer,method});ws.send(JSON.stringify({id:n,method,params,...(id?{sessionId:id}:{})}));
});}
async function until(fn,ms){const end=Date.now()+ms;while(Date.now()<end){try{const result=await fn();if(result)return result;}catch{}await sleep(100);}throw Error('Deadline');}
async function ev(expression){const r=await send('Runtime.evaluate',{expression,returnByValue:true,awaitPromise:true});if(r.exceptionDetails)throw Error('Browser evaluation: '+(r.exceptionDetails.exception?.description||r.exceptionDetails.text));return r.result?.value;}
const assert=(name,pass,details={})=>report.cases.push({name,pass:!!pass,...details});
try {
  report.origin=origin;
  proc=spawn(chrome,['--headless=new','--no-first-run','--no-default-browser-check','--disable-background-networking','--disable-component-update','--disable-sync','--disable-default-apps','--disable-extensions','--mute-audio','--autoplay-policy=no-user-gesture-required','--host-resolver-rules=MAP * ~NOTFOUND, EXCLUDE localhost','--user-data-dir='+profile,'--remote-debugging-port=0','about:blank'],{stdio:'ignore',windowsHide:true});
  const [port,path]=(await until(async()=>(await readFile(join(profile,'DevToolsActivePort'),'utf8')).trim(),15000)).split(/\r?\n/);
  ws=new WebSocket('ws://127.0.0.1:'+port+path);
  await new Promise((ok,fail)=>{ws.addEventListener('open',ok,{once:true});ws.addEventListener('error',fail,{once:true});});
  ws.addEventListener('message',e=>{
    const m=JSON.parse(e.data),p=pending.get(m.id);
    if(p){pending.delete(m.id);clearTimeout(p.timer);m.error?p.reject(Error('CDP '+p.method)):p.resolve(m.result||{});return;}
    if(m.method!=='Fetch.requestPaused')return;
    const {requestId,request}=m.params;
    const u=new URL(request.url),route=u.origin===origin&&request.method==='GET'&&!u.search?routes.get(u.pathname):null;
    if(!route||requests.length>=80){void send('Fetch.failRequest',{requestId,errorReason:'BlockedByClient'},m.sessionId).catch(()=>{});return;}
    if(rangeMode&&u.pathname===rangePath){
      const range=Object.entries(request.headers).find(([k])=>k.toLowerCase()==='range')?.[1];
      const e=extents.find(e=>range==='bytes='+e.offset+'-'+(e.offset+e.length-1));
      if(!e){void send('Fetch.failRequest',{requestId,errorReason:'BlockedByClient'},m.sessionId).catch(()=>{});return;}
      requests.push(u.pathname+':'+range);
      void send('Fetch.fulfillRequest',{requestId,responseCode:206,responseHeaders:[{name:'Content-Type',value:'video/mp4'},{name:'Content-Range',value:'bytes '+e.offset+'-'+(e.offset+e.length-1)+'/'+rangeBody.length},{name:'Content-Length',value:String(e.length)},{name:'Cache-Control',value:'no-store'}],body:rangeBody.subarray(e.offset,e.offset+e.length).toString('base64')},m.sessionId).catch(()=>{});
      return;
    }
    requests.push(u.pathname);
    void send('Fetch.fulfillRequest',{requestId,responseCode:200,responseHeaders:[{name:'Content-Type',value:route[0]},{name:'Cache-Control',value:'no-store'}],body:route[1].toString('base64')},m.sessionId).catch(()=>{});
  });
  report.browser=(await send('Browser.getVersion',{},null)).product;
  const target=(await send('Target.createTarget',{url:'about:blank'},null)).targetId;
  session=(await send('Target.attachToTarget',{targetId:target,flatten:true},null)).sessionId;
  await send('Page.enable');await send('Runtime.enable');await send('Fetch.enable',{patterns:[{urlPattern:'*'}]});
  await send('Browser.setDownloadBehavior',{behavior:'deny'},null);
  await send('Page.navigate',{url:origin+'/'});
  await until(()=>ev('document.readyState==="complete"&&!!document.querySelector("#a")'),10000);
  const supported=await ev('MediaSource.isTypeSupported('+JSON.stringify(mime)+')');
  report.mimeSupported=supported;
  if(!supported){report.status='codec-unsupported';throw Error('MSE codec unsupported');}
  const browserCode=async function(mime) {
    document.dispatchEvent(new CustomEvent('vesper-retention-policy',{detail:true}));
    const states=new Map();
    const once=(x,event)=>new Promise((resolve,reject)=>{
      const timer=setTimeout(()=>{cleanup();reject(Error('event timeout '+event));},5000);
      const finish=()=>{cleanup();resolve();},fail=()=>{cleanup();reject(Error('event error '+event));};
      function cleanup(){clearTimeout(timer);x.removeEventListener(event,finish);x.removeEventListener('error',fail);}
      x.addEventListener(event,finish,{once:true});x.addEventListener('error',fail,{once:true});
    });
    async function open(id,manifest){
      const v=document.getElementById(id),prior=states.get(id);
      if(prior){v.pause();v.removeAttribute('src');v.load();URL.revokeObjectURL(prior.url);}
      const text=await (await fetch(manifest)).text();
      let init,segments;
      if(manifest.endsWith('.m3u8')){
        init=/#EXT-X-MAP:URI="([^"]+)"/.exec(text)[1];
        segments=text.split(/\r?\n/).filter(s=>s&&!s.startsWith('#'));
      }else{
        const d=new DOMParser().parseFromString(text,'application/xml');
        init=d.querySelector('Initialization').getAttribute('sourceURL');
        segments=[...d.querySelectorAll('SegmentURL')].map(e=>e.getAttribute('media'));
      }
      const ms=new MediaSource(),opened=once(ms,'sourceopen'),url=URL.createObjectURL(ms);
      v.src=url;await opened;
      const buffer=ms.addSourceBuffer(mime);
      states.set(id,{v,ms,buffer,url,init,segments});
      const append=async p=>{const bytes=await (await fetch(p)).arrayBuffer();const updated=once(buffer,'updateend');buffer.appendBuffer(bytes);await updated;};
      await append(init);
      return {init,segments};
    }
    async function append(id,n){const s=states.get(id),p=s.segments[n],bytes=await (await fetch(p)).arrayBuffer();const updated=once(s.buffer,'updateend');s.buffer.appendBuffer(bytes);await updated;return p;}
    async function play(id){const s=states.get(id);await s.v.play();const start=s.v.currentTime;for(let i=0;i<30;i++){await new Promise(r=>setTimeout(r,50));if(s.v.currentTime>start+.08){s.v.pause();return {progressed:true,duration:s.v.duration,ready:s.v.readyState};}}s.v.pause();return {progressed:false,duration:s.v.duration,ready:s.v.readyState};}
    function evidence(id){const v=document.getElementById(id);v.removeAttribute('data-vesper-media-provenance');v.dispatchEvent(new Event('vesper-media-provenance-request',{bubbles:true,composed:true}));const raw=v.getAttribute('data-vesper-media-provenance');v.removeAttribute('data-vesper-media-provenance');const o=raw?JSON.parse(raw):{paths:[],tracks:[]};return {paths:o.paths.map(p=>({path:p.path,fingerprint:p.fingerprint||null,rangeFingerprint:p.rangeFingerprint||null,rangeObserved:!!p.rangeObserved,fragmentOnly:!!p.fragmentOnly})),tracks:o.tracks.map(t=>({id:t.id,revision:t.revision,role:t.role,hasInit:t.hasInit,totalAppendedBytes:t.totalAppendedBytes}))};}
    async function reset(id,kind){
      const s=states.get(id);
      s.v.pause();
      if(kind==='remove'){
        const done=once(s.buffer,'updateend');s.buffer.remove(0,Infinity);await done;
      }else if(kind==='changeType'){
        s.buffer.changeType(mime);
      }else if(kind==='replace'){
        s.ms.removeSourceBuffer(s.buffer);s.buffer=s.ms.addSourceBuffer(mime);
      }
      return {src:s.v.currentSrc,empty:s.buffer.buffered.length===0};
    }
    async function init(id){const s=states.get(id),bytes=await(await fetch(s.init)).arrayBuffer();const done=once(s.buffer,'updateend');s.buffer.appendBuffer(bytes);await done;return true;}
    async function openRange(id,extents,path){
      const v=document.getElementById(id),ms=new MediaSource(),opened=once(ms,'sourceopen'),url=URL.createObjectURL(ms);
      v.src=url;await opened;
      const buffer=ms.addSourceBuffer(mime);
      states.set(id,{v,ms,buffer,url,extents,path});
      await appendRange(id,0);
    }
    async function appendRange(id,n){
      const s=states.get(id),e=s.extents[n],response=await fetch(s.path,{headers:{Range:'bytes='+e.offset+'-'+(e.offset+e.length-1)}});
      if(response.status!==206)throw Error('Expected 206');
      const bytes=await response.arrayBuffer();if(bytes.byteLength!==e.length)throw Error('Extent mismatch');
      const updated=once(s.buffer,'updateend');s.buffer.appendBuffer(bytes);await updated;
    }
    async function appendPath(id,path){const s=states.get(id),bytes=await(await fetch(path)).arrayBuffer();const done=once(s.buffer,'updateend');s.buffer.appendBuffer(bytes);await done;}
    async function openRaw(id,type,initPath){
      const v=document.getElementById(id),prior=states.get(id);
      if(prior){v.pause();v.removeAttribute('src');v.load();URL.revokeObjectURL(prior.url);}
      const ms=new MediaSource(),opened=once(ms,'sourceopen'),url=URL.createObjectURL(ms);
      v.src=url;await opened;const buffer=ms.addSourceBuffer(type);
      states.set(id,{v,ms,buffer,url});await appendPath(id,initPath);
    }
    async function trim(id,start,end){const s=states.get(id),done=once(s.buffer,'updateend');s.buffer.remove(start,end);await done;return s.buffer.buffered.length;}
    async function seek(id,time){const {v}=states.get(id);const done=once(v,'seeked');v.currentTime=time;await done;return v.currentTime;}
    function epoch(id){const {v}=states.get(id);v.removeAttribute('data-vesper-media-epoch');v.dispatchEvent(new Event('vesper-media-epoch-request',{bubbles:true,composed:true}));return Number(v.getAttribute('data-vesper-media-epoch'));}
    function dimensions(id){const {v}=states.get(id);return [v.videoWidth,v.videoHeight];}
    window.lab={open,append,play,evidence,reset,init,openRange,appendRange,appendPath,openRaw,trim,seek,epoch,dimensions};
    return true;
  };
  await ev('('+browserCode.toString()+')('+JSON.stringify(mime)+')');
  const call=(method,...args)=>ev('lab.'+method+'('+args.map(x=>JSON.stringify(x)).join(',')+')');
  if(rangeMode){
    report.rangeManifest=rangeManifest;report.extents=extents;
    await call('openRange','a',extents,rangePath);
    const init=await call('evidence','a');
    assert('initialization extent is not a media witness',!init.paths.some(p=>p.rangeFingerprint),{init});
    for(let n=1;n<extents.length;n++)await call('appendRange','a',n);
    const expected=extents.slice(1).map(e=>sha('vesper-range-v1\n'+origin+rangePath+'\n'+e.offset+'\n'+e.length));
    const evidence=await until(async()=>{const e=await call('evidence','a');return expected.every(d=>e.paths.some(p=>p.rangeFingerprint===d))?e:null;},5000);
    const found=evidence.paths.map(p=>p.rangeFingerprint).filter(Boolean);
    assert('three exact ranges of the same resource remain distinct',found.length===3&&new Set(found).size===3,{evidence,expected});
    const played=await call('play','a');assert('range media actually decodes and advances',played.progressed,{played});
    report.status=report.cases.every(c=>c.pass)?'passed':'failed';
  }else if(pickerReset){
    await ev('window.__messages=[];window.__listeners=[];Object.defineProperty(window.chrome,"runtime",{configurable:true,value:{id:"offline-picker-fixture",getURL:()=>'+JSON.stringify(atlas)+',sendMessage:async m=>{window.__messages.push(m);return m.type==="media-options"?{ok:false,code:"protected"}:{ok:true}},onMessage:{addListener(fn){window.__listeners.push(fn)}}}});Object.defineProperty(window.chrome,"storage",{configurable:true,value:{local:{get:async()=>({vesperPauseMigrated:true,vesperPaused:false,vesperHiddenButterflyHosts:[]})},sync:{get:async defaults=>({...defaults,motion:"still"})},onChanged:{addListener(){},removeListener(){}}}});true');
    for(const script of content)await ev(script+'\n;true');
    await sleep(100);
    // The actual picker is opened through its public explicit entry point.
    // Native responses are stubbed; no downloads or native host.
    const snap=async()=>ev('window.__pickerProbe.snapshot(document.querySelector("#a"))');
    const matches=async()=>ev('window.__pickerProbe.matches(document.querySelector("#a"),window.__oldState)');
    const openPicker=async()=>{await ev('VesperMediaPicker.openIntent({player:document.querySelector("#a"),reason:"context-picker"})');await sleep(120);return ev('window.__pickerProbe.panel()');};
    const probeCurrent=async (panel,stage='discover',attempt=panel?.attempt)=>panel?ev('(()=>{let reply;for(const fn of window.__listeners)fn('+JSON.stringify({type:'vesper-probe-current',...panel,stage,attempt,witnesses:[sha(origin+(abrMode?abr.low.urls[1]:paths.shared))],controlled:false})+',{id:chrome.runtime.id},r=>{reply=r});return reply?.ok??null})()'):null;
    if(abrMode){
      report.notes='Independent FFmpeg encodings of deterministic authored source and unrelated bars; real Chromium decode and production witness/content. Native responses stubbed; no semantic identity inferred.';
      report.encodings=abr;
      const low=abr.low,high=abr.high,rival=abr.rival;
      const epoch=id=>call('epoch',id);
      const append=(id,rep,n)=>call('appendPath',id,rep.urls[n]);
      await call('openRaw','a',low.mime,low.urls[0]);
      await append('a',low,1);await append('a',low,2);
      const played=await call('play','a'),before=await epoch('a');
      await ev('window.__oldState=window.__pickerProbe.snapshot(document.querySelector("#a"));true');
      const panel=await openPicker();
      await append('a',low,3);
      const seeked=await call('seek','a',1.25);
      await append('a',low,0);
      const same=await matches(),probe=await probeCurrent(panel);
      assert('continuous append, seek and retained identical initialization preserve picker',played.progressed&&Math.abs(seeked-1.25)<.1&&await epoch('a')===before&&same&&probe===true,{played,seeked,before,after:await epoch('a'),panel,same,probe});
      await call('openRaw','b',high.mime,high.urls[0]);await append('b',high,1);await append('b',high,2);
      const bPlayed=await call('play','b'),bEpoch=await epoch('b');
      await append('a',high,0);await append('a',high,4);
      await call('seek','a',3.1);const switched=await call('play','a'),size=await call('dimensions','a');
      const after=await epoch('a'),stale=await probeCurrent(panel);
      assert('genuine resolution switch decodes but invalidates stale picker conservatively',switched.progressed&&size[0]===320&&after>before&&stale===false&&!await matches(),{switched,size,before,after,stale});
      assert('independent concurrent player unaffected',bPlayed.progressed&&await epoch('b')===bEpoch,{bPlayed,bEpoch});
      await call('openRaw','a',high.mime,high.urls[0]);await append('a',high,1);await append('a',high,2);await append('a',high,3);
      const old=await epoch('a');await call('trim','a',0,1);const trimmed=await epoch('a');
      assert('partial trim alone preserves continuity',old===trimmed,{old,trimmed});
      await append('a',high,0);const repeated=await epoch('a');
      assert('identical initialization after retained bytes lost is conservatively invalidated',repeated>trimmed,{trimmed,repeated});
      await call('openRaw','a',high.mime,high.urls[0]);await append('a',high,1);await append('a',high,2);
      const oldRival=await epoch('a');await call('trim','a',0,1);await append('a',rival,0);await append('a',rival,3);
      await call('seek','a',2.1);const rivalPlayed=await call('play','a'),rivalEpoch=await epoch('a');
      assert('unrelated same-configuration program after retention loss cannot preserve stale continuity',rivalPlayed.progressed&&rivalEpoch>oldRival,{oldRival,rivalEpoch,rivalPlayed,identicalInit:high.hashes[0]===rival.hashes[0]});
      const oldReset=await epoch('a');await call('reset','a','remove');await append('a',low,0);await append('a',low,1);
      assert('complete reset invalidates continuity',await epoch('a')>oldReset,{oldReset,after:await epoch('a')});
    }else for(const kind of ['remove','changeType']){
      await call('open','a','/a/index.m3u8');await call('append','a',0);await call('play','a');await sleep(100);
      const before=await snap();
      await ev('window.__oldState=window.__pickerProbe.snapshot(document.querySelector("#a"));true');
      const panel=await openPicker();
      await call('append','a',1);await sleep(80);
      const ordinary=await matches(),ordinaryProbe=await probeCurrent(panel);
      const ordinaryRevoked=await ev('window.__messages.some(m=>m.type==="media-generation-revoke"&&m.generation==='+panel.generation+'&&m.playerKey==='+JSON.stringify(panel.playerKey)+')');
      const stage=kind==='remove'?'source':'submit',stageAttempt=kind==='remove'?'11111111-1111-4111-8111-111111111111':'22222222-2222-4222-8222-222222222222';
      await ev('window.__pickerProbe.setStage('+JSON.stringify(stage)+','+JSON.stringify(stageAttempt)+');true');
      const stageProbe=await probeCurrent(panel,stage,stageAttempt),wrongStageProbe=await probeCurrent(panel,stage,panel?.attempt);
      const reset=await call('reset','a',kind);
      await call('init','a');await call('append','a',0);await sleep(100);
      const after=await snap(),same=await matches();
      const staleProbe=await probeCurrent(panel,stage,stageAttempt);
      const current=panel?await ev('window.__pickerProbe.current('+JSON.stringify(panel.request)+')'):null;
      const revoked=await ev('window.__messages.some(m=>m.type==="media-generation-revoke"&&m.generation==='+panel.generation+'&&m.playerKey==='+JSON.stringify(panel.playerKey)+')');
      const fresh=await openPicker();
      assert('same-object '+kind+' invalidates stale picker, ordinary append does not',!!(panel&&ordinary&&!ordinaryRevoked&&revoked&&ordinaryProbe===true&&stageProbe===true&&wrongStageProbe===false&&before.current===after.current&&!same&&staleProbe===false&&current===false&&fresh?.generation>panel.generation),
        {kind,before:{current:before.current,epoch:before.mediaEpoch??null},after:{current:after.current,epoch:after.mediaEpoch??null},panel,fresh,ordinary,ordinaryRevoked,revoked,ordinaryProbe,stage,stageProbe,wrongStageProbe,same,staleProbe,current,reset});
    }
    report.status=report.cases.every(c=>c.pass)?'passed':'failed';
  }else{
  const a=await call('open','a','/a/index.m3u8'),b=await call('open','b','/b/index.mpd');
  const fingerprints=e=>new Set(e.paths.map(p=>p.fingerprint).filter(Boolean));
  const digest=p=>sha(origin+p);
  const initOnly=await call('evidence','a');
  assert('initialization alone cannot match a media segment',!streamA.some(p=>fingerprints(initOnly).has(digest(p))),{witness:initOnly});
  await call('append','a',0);await call('append','b',0);await sleep(120);
  const sharedA=await call('evidence','a'),sharedB=await call('evidence','b');
  assert('shared media segment is witnessed by both players',fingerprints(sharedA).has(digest(paths.shared))&&fingerprints(sharedB).has(digest(paths.shared)),{a:sharedA,b:sharedB});
  await call('append','a',1);await call('append','a',2);await call('append','b',1);await call('append','b',2);
  const playA=await call('play','a'),playB=await call('play','b');
  await sleep(150);
  const fullA=await call('evidence','a'),fullB=await call('evidence','b');
  assert('both actual MSE players advance',playA.progressed&&playB.progressed,{a:playA,b:playB});
  assert('same bytes at different URLs retain distinct delivery witnesses',streamA.every(p=>fingerprints(fullA).has(digest(p)))&&streamB.every(p=>fingerprints(fullB).has(digest(p)))&&!fingerprints(fullA).has(digest(paths.b2))&&!fingerprints(fullB).has(digest(paths.a2)),{a:fullA,b:fullB});
  const c=vm.createContext({URL});
  for(const name of ['vesper-evidence-graph','vesper-model','vesper-inference','media-evidence'])vm.runInContext(await readFile(join(repo,'extension',name+'.js'),'utf8'),c);
  const G=c.VesperMediaEvidence;
  // Test the browser-side consumer with independently enumerated authored
  // fixture membership receipts. Native parser verification is a separate test.
  const reply=(manifest,segments,fp,complete=true)=>({source:{url:origin+manifest,kind:manifest.endsWith('.mpd')?'dash':'hls'},reply:{ok:true,data:{duration:3,playbackCatalogueComplete:complete,playbackWitnesses:segments.map(digest).filter(d=>fp.has(d)),choices:[{hasVideo:true,height:360}]}}});
  const input=(e,complete=true)=>{
    const fp=fingerprints(e),sources=[reply('/b/index.mpd',b.segments,fp,complete),reply('/a/index.m3u8',a.segments,fp,complete)];
    for(const v of sources)v.reply.data.playbackMatches=v.reply.data.playbackWitnesses.length;
    const result=G.associate({sources,player:{durationSeconds:3,height:360,kind:'video'},playbackFingerprints:[...fp]});
    return {counts:sources.map(v=>G.manifestMatches(v.reply,[...fp])),order:result.nodes.map(n=>new URL(n.entry.source.url).pathname),selected:result.selected?.source?.url||null};
  };
  const tied=input(sharedA),rankA=input(fullA),rankB=input(fullB),incomplete=input(fullA,false);
  assert('shared membership cannot auto-select either catalogue',tied.counts[0]===1&&tied.counts[1]===1&&tied.selected===null,tied);
  assert('distinct appended segments rank correct catalogue without auto-selection',rankA.counts[0]===1&&rankA.counts[1]===3&&rankA.order[0]==='/a/index.m3u8'&&rankA.selected===null&&rankB.counts[0]===3&&rankB.counts[1]===1&&rankB.order[0]==='/b/index.mpd'&&rankB.selected===null,{a:rankA,b:rankB});
  assert('incomplete catalogue cannot supply membership proof',incomplete.counts.every(n=>n===0)&&incomplete.selected===null,incomplete);
  await call('open','a','/b/index.mpd');await call('append','a',0);await call('append','a',1);await sleep(150);
  const recycled=await call('evidence','a'),stillB=await call('evidence','b');
  assert('recycled element drops prior generation media witnesses',!fingerprints(recycled).has(digest(paths.a2))&&!fingerprints(recycled).has(digest(paths.a3))&&fingerprints(recycled).has(digest(paths.b2)),{recycled,stillB});
  report.status=report.cases.every(c=>c.pass)?'passed':'failed';
  report.manifests={hls:playlist(streamA),dash:mpd(streamB)};
  }
}catch(e){if(report.status==='not-run')report.status='error';report.error=e.message;}
finally{
  report.requests=requests;
  if(ws?.readyState===1){try{await send('Browser.close',{},null);}catch{}ws.close();}
  if(proc&&proc.exitCode===null){proc.kill();await Promise.race([once(proc,'exit').catch(()=>{}),sleep(2000)]);}
  try{await rm(profile,{recursive:true,force:true,maxRetries:6,retryDelay:250});}catch(e){report.cleanupError=e.message;}
  await writeFile(out,JSON.stringify(report,null,2)+'\n',{flag:'wx'});
  console.log(JSON.stringify({status:report.status,codec:report.codec,error:report.error,cases:report.cases.map(c=>({name:c.name,pass:c.pass})),requests:requests.length}));
}

if(report.status!=='passed'||report.cleanupError)process.exitCode=1;
