// Opt-in, isolated real-browser/native-helper latency benchmark. No registry or
// installed extension changes. The loopback relay substitutes only Chrome's
// registered native port transport; the actual native-session.js remains intact.
import assert from 'node:assert/strict';
import { cp, mkdir, readFile, writeFile, rm, readdir } from 'node:fs/promises';
import { spawn, execFileSync } from 'node:child_process';
import { createServer } from 'node:http';
import { randomUUID, createHash } from 'node:crypto';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

const root = resolve(dirname(fileURLToPath(import.meta.url)), '../..');
const { CHROME_PATH: chrome, VESPER_QA_HOST: helper, VESPER_QA_PIPE: pipe,
  VESPER_QA_RESULT: result, VESPER_QA_DOWNLOADS: downloads } = process.env;
assert(chrome && helper && result && downloads && /^vesper-qa-[a-f0-9]{32}$/.test(pipe || ''));
assert.equal(helper.split(/[\\/]/).at(-1), 'vesper-qa-host.exe');
const scratch = join(dirname(result), 'chrome');
const ext = join(scratch, 'extension'), profile = join(scratch, 'profile');
const chromeFolder = join(scratch, 'chrome-downloads');
const secret = randomUUID();
const payload = Buffer.alloc(256 * 1024);
for (let i = 0; i < payload.length; i++) payload[i] = (i * 31 + (i >> 8)) & 255;
const delay = ms => new Promise(r => setTimeout(r, ms));
async function until(fn, limit = 10000) {
  const end = Date.now() + limit;
  while (Date.now() < end) {
    const v = await fn();
    if (v) return v;
    await delay(25);
  }
  throw Error('Fixture deadline');
}

const sessions = new Map(), calls = [], rows = [], requests = [], mediaRows = [], retainedRows = [], relayEvents = [], browserErrors = [];
const publicMedia = process.env.VESPER_QA_PUBLIC_MEDIA === '1';
const retainedMedia = process.env.VESPER_QA_RETAINED_MEDIA === '1';
const retainedAudio = retainedMedia && process.env.VESPER_QA_RETAINED_AUDIO === '1';
const pendingPlayback = retainedMedia && process.env.VESPER_QA_PENDING_PLAYBACK === '1';
const rollingPlayback = pendingPlayback && retainedAudio && process.env.VESPER_QA_ROLLING_PLAYBACK === '1';
const repeatInitialization = pendingPlayback && !retainedAudio && process.env.VESPER_QA_REPEAT_INIT === '1';
const audioRepeats = pendingPlayback && retainedAudio && process.env.VESPER_QA_LONG_AUDIO === '1' ? 1500 : 1;
const publicCampaign = publicMedia && !!process.env.VESPER_QA_PUBLIC_CASES;
const publicAudio = publicCampaign && process.env.VESPER_QA_PUBLIC_AUDIO === '1';
const downloadVariants = process.env.VESPER_QA_DOWNLOAD_VARIANTS === '1';
const publicArchive = process.env.VESPER_QA_PUBLIC_ARCHIVE === '1';
const filenameGate = process.env.VESPER_QA_FILENAME_GATE === '1';
const gateRows = [];
const refreshGate = filenameGate && process.env.VESPER_QA_REFRESH_GATE === '1';
const refreshRows=[];
const refreshPayload=Buffer.alloc(2*1024*1024);for(let i=0;i<refreshPayload.length;i++)refreshPayload[i]=(i*31+(i>>8))&255;
let refreshExpired=false,refreshReopened=false;
assert([publicMedia,retainedMedia,publicArchive,filenameGate].filter(Boolean).length<=1);
const archiveAddresses = ['https://github.com/octocat/Hello-World/archive/refs/heads/master.zip',
  'https://codeload.github.com/octocat/Hello-World/zip/7fd1a60b01f91b314f59955a4e4d4e80d8edf11d'];
const archiveRows=[];
const fixtureBytes = name => readFile(join(root,'tests/Vesper.Tests/Fixtures/Media',name));
const retainedBytes = retainedAudio ? Buffer.concat(await Promise.all(['audio-init.mp4','audio-1.m4s'].map(fixtureBytes)))
  : retainedMedia ? await fixtureBytes('instinct-mse.mp4') : null;
let proc, socket, server, seq = 0, active, chromeDownloads = 0;
const pending = new Map();
function openHost(key) {
  const child = spawn(helper, [], { windowsHide: true, env: {...process.env, VESPER_QA_PIPE:pipe}, stdio:['pipe','pipe','pipe'] });
  const waiting = new Map();
  let buffer = Buffer.alloc(0);
  child.stderr.resume();
  const fail = e => { for (const p of waiting.values()) { clearTimeout(p.timer); p.reject(e); } waiting.clear(); };
  child.on('error', fail);
  child.on('close', () => fail(Error('QA native helper closed')));
  child.stdout.on('data', chunk => {
    buffer = Buffer.concat([buffer, chunk]);
    while (buffer.length >= 4) {
      const len = buffer.readUInt32LE(0);
      if (len > 1024 * 1024) { child.kill(); return; }
      if (buffer.length < len + 4) return;
      const reply = JSON.parse(buffer.subarray(4, len + 4));
      buffer = buffer.subarray(len + 4);
      const p = waiting.get(reply.id);
      if (p) { waiting.delete(reply.id); clearTimeout(p.timer); p.resolve(reply); }
    }
  });
  const host = { child, send(message) {
    return new Promise((resolve, reject) => {
      if (waiting.size >= 16 || waiting.has(message.id)) return reject(Error('QA host busy'));
      const bytes = Buffer.from(JSON.stringify(message)), header = Buffer.alloc(4);
      header.writeUInt32LE(bytes.length);
      const timer = setTimeout(() => { waiting.delete(message.id); reject(Error('QA native deadline')); }, 20000);
      waiting.set(message.id, {resolve,reject,timer});
      child.stdin.write(Buffer.concat([header, bytes]));
    });
  }};
  sessions.set(key, host);
  return host;
}
function send(method, params = {}, sessionId) {
  return new Promise((resolve, reject) => {
    const id = ++seq, timer = setTimeout(() => { pending.delete(id); reject(Error(method+' deadline')); }, 10000);
    pending.set(id,{resolve,reject,timer});
    socket.send(JSON.stringify({id,method,params,...(sessionId ? {sessionId} : {})}));
  });
}
async function evaluate(sessionId, expression) {
  const response = await send('Runtime.evaluate', {expression,returnByValue:true,awaitPromise:true}, sessionId);
  if (response.exceptionDetails) throw Error(response.exceptionDetails.exception?.description || response.exceptionDetails.text);
  return response.result?.value;
}
const allowed = new Set(['session-open','hello','capture-preflight','browser-capture','browser-submit','browser-transfer','browser-diagnostics']);
if (downloadVariants) allowed.add('browser-body');
if (refreshGate) allowed.add('browser-refresh');
if (publicMedia || retainedMedia) for (const type of ['media-options','media-source-options','media-range-options','media-group-options','media-select','media-selection-status','browser-diagnostics','browser-body']) allowed.add(type);
try {
  await mkdir(chromeFolder,{recursive:true});
  await cp(join(root,'extension'),ext,{recursive:true});
  server = createServer(async (req,res) => {
    try {
      const url = new URL(req.url,'http://127.0.0.1');
      const name = url.searchParams.get('name');
      if (retainedMedia && url.pathname === '/retained-sw.js') {
        res.writeHead(200,{'Content-Type':'text/javascript','Cache-Control':'no-store'});
        return res.end("self.addEventListener('install',e=>e.waitUntil(self.skipWaiting()));self.addEventListener('activate',e=>e.waitUntil(self.clients.claim()));");
      }
      if (retainedMedia && url.pathname === '/retained-mse') {
        res.writeHead(200,{'Content-Type':'text/html','Cache-Control':'no-store'});
        const playerMarkup = retainedAudio ? '<audio style="width:360px;height:54px" controls muted autoplay></audio>' : '<video width="640" height="360" controls muted autoplay></video>';
        const mime = retainedAudio ? 'audio/mp4; codecs="mp4a.40.2"' : 'video/mp4; codecs="avc1.42c00a,mp4a.40.2"';
        return res.end(`<!doctype html><title>Retained playback fixture</title>${playerMarkup}<script>
          window.retained={ready:false,error:null};
          (async()=>{
            // The real service-worker guard takes the browser-context route;
            // never relax the native resolver's private-network policy.
            await navigator.serviceWorker.register('/retained-sw.js');
            await navigator.serviceWorker.ready;
            if(!navigator.serviceWorker.controller)await new Promise(resolve=>navigator.serviceWorker.addEventListener('controllerchange',resolve,{once:true}));
            const video=document.querySelector('video,audio'),ms=new MediaSource();
            video.src=URL.createObjectURL(ms);
            await new Promise(resolve=>ms.addEventListener('sourceopen',resolve,{once:true}));
            const track=ms.addSourceBuffer(${JSON.stringify(mime)});
            const template=Uint8Array.from(atob(${JSON.stringify(retainedBytes.toString('base64'))}),c=>c.charCodeAt(0));
            const repeats=${audioRepeats};
            let bytes=template;
            if(repeats>1){
              // Repeat the owned 48-frame AAC fixture with consecutive decode times.
              const header=new DataView(template.buffer),moov=header.getUint32(0),initEnd=moov+header.getUint32(moov);
              const segment=template.subarray(initEnd),length=segment.length;
              if(length!==8816||header.getUint32(initEnd)!==484||header.getUint32(initEnd+64)!==0x74666474)
                throw Error('Unexpected audio fixture layout');
              bytes=new Uint8Array(initEnd+length*repeats);bytes.set(template.subarray(0,initEnd));
              const view=new DataView(bytes.buffer);
              for(let i=0;i<repeats;i++){
                const offset=initEnd+i*length;bytes.set(segment,offset);
                view.setUint32(offset+20,i+1);view.setBigUint64(offset+72,BigInt(i)*49024n);
              }
            }
            // Hold a genuine later fragment back until the picker enters its waiting state.
            const pending=${pendingPlayback}, split=${audioRepeats>1?retainedBytes.length:retainedAudio?(rollingPlayback?8000:5000):19810}, duration=${retainedAudio?(audioRepeats>1?49024/48000*audioRepeats:1.024):2.026666666666667};
            let resume;
            const wait=new Promise(resolve=>resume=resolve);
            window.retained.release=()=>{if(repeats>1)video.playbackRate=16;resume();return true;};
            if (${rollingPlayback}) window.retained.trim=async()=>{
              video.muted=true; await video.play();
              const deadline=performance.now()+3000;
              while(video.currentTime<0.32&&performance.now()<deadline)await new Promise(resolve=>setTimeout(resolve,25));
              const end=Math.min(video.currentTime-0.16,track.buffered.end(0)-0.08,0.25);
              if(end<0.05)throw Error('Fixture did not play enough: '+JSON.stringify({position:video.currentTime,paused:video.paused,ready:video.readyState,bufferEnd:track.buffered.end(0)}));
              await new Promise((resolve,reject)=>{
                track.addEventListener('updateend',resolve,{once:true});
                track.addEventListener('error',reject,{once:true});
                track.remove(0,end);
              });
              const attr='data-vesper-media-provenance';
              video.dispatchEvent(new Event('vesper-media-provenance-request',{bubbles:true,composed:true}));
              const witness=JSON.parse(video.getAttribute(attr)||'null');
              video.removeAttribute(attr);
              return {start:track.buffered.start(0),end,witness};
            };
            for(let start=0;start<bytes.length;){
              // Chromium has its own audio quota. Let this owned fixture roll
              // behind actual accelerated playback instead of overriding it.
              if(repeats>1&&start>=split&&track.buffered.length===1&&track.buffered.end(0)-track.buffered.start(0)>750){
                const target=track.buffered.start(0)+130,deadline=performance.now()+20000;
                while(video.currentTime<target&&performance.now()<deadline)await new Promise(resolve=>setTimeout(resolve,50));
                if(video.currentTime<target)throw Error('Long fixture playback did not advance: '+video.currentTime);
                const end=video.currentTime-2;
                await new Promise((resolve,reject)=>{track.addEventListener('updateend',resolve,{once:true});track.addEventListener('error',reject,{once:true});track.remove(0,end);});
              }
              const repeat=${repeatInitialization}&&start===split;
              const length=repeat?8:start<24?7:repeats>1?131072:1531;
              const end=pending&&start<split?Math.min(start+length,split):start+length;
              let chunk=bytes.subarray(start,end);start+=chunk.length;
              if(repeat){
                const view=new DataView(bytes.buffer,bytes.byteOffset,bytes.byteLength);
                const moov=view.getUint32(0),initEnd=moov+view.getUint32(moov);
                const combined=new Uint8Array(initEnd+chunk.length);
                combined.set(bytes.subarray(0,initEnd));combined.set(chunk,initEnd);chunk=combined;
              }
              await new Promise((resolve,reject)=>{track.addEventListener('updateend',resolve,{once:true});track.addEventListener('error',reject,{once:true});track.appendBuffer(chunk);});
              if(pending&&start===split){ms.duration=duration;retained.ready=true;await wait;}
            }
            ms.endOfStream();retained.ready=true;
          })().catch(e=>retained.error=String(e));
        </script>`);
      }
      if (publicArchive && url.pathname === '/archive-fixture') {
        const address=archiveAddresses[Number(url.searchParams.get('case'))];
        if(!address){res.writeHead(404);return res.end();}
        res.writeHead(200,{'Content-Type':'text/html','Cache-Control':'no-store'});
        return res.end('<a id="download" href="'+address+'">Download ZIP</a>');
      }
      if (url.pathname === '/generated-parser-block') {
        await delay(4000);
        res.writeHead(200, {'Content-Type':'text/javascript','Cache-Control':'no-store'});
        return res.end('window.parserReleased=true;');
      }
      if (url.pathname === '/fixture' && /^fixture-\d+\.bin$/.test(name || '')) {
        res.writeHead(200,{'Content-Type':'text/html'});
        if(active?.scenario==='generated-early'){
          return res.end('<button id="download">Export fixture</button><script>document.querySelector("#download").onclick=()=>{const bytes=Uint8Array.from(atob("'+payload.toString('base64')+'"),c=>c.charCodeAt(0));const a=document.createElement("a");const blob=URL.createObjectURL(new Blob([bytes],{type:"application/octet-stream"}));a.href=blob;a.download="'+name+'";a.click();URL.revokeObjectURL(blob)};</script><script src="/generated-parser-block"></script>');
        }
        if(active?.scenario==='stopped-bubble')
          return res.end('<a id="download" href="/'+name+'" download="'+name+'">Download fixture</a><script>document.querySelector("#download").addEventListener("click",e=>e.stopPropagation())</script>');
        if(active?.scenario==='labelled'){
          const label=active.trial===1?'Download now':'Download installer';
          return res.end('<a id="download" href="/download?id='+name+'">'+label+'</a>');
        }
        if(active?.scenario==='delayed')
          return res.end('<button id="download">Export file</button><script>document.querySelector("#download").addEventListener("click",()=>setTimeout(()=>{const a=document.createElement("a");a.href="/export?file='+name+'";a.download="'+name+'";a.click()},500));</script>');
        return res.end('<a id="download" href="/'+name+'">Download fixture</a>');
      }
      if (refreshGate && url.pathname==='/refresh-source') {
        res.writeHead(200,{'Content-Type':'text/html','Cache-Control':'no-store'});
        return res.end('<title>Fresh address fixture</title><a id="download" href="/refresh-file?token=fresh">Download fixture</a>');
      }
      if(refreshGate && url.pathname==='/refresh-file' && ['GET','HEAD'].includes(req.method)){
        if(url.searchParams.get('token')==='fresh'){
          refreshReopened=true;
          res.writeHead(302,{Location:'/refresh-file?token=expired'});return res.end();
        }
        const fresh=refreshReopened;
        if(!fresh&&refreshExpired){res.writeHead(403);return res.end();}
        const range=/^bytes=(\d+)-(\d*)$/.exec(req.headers.range||'');
        const from=range?Number(range[1]):0,to=range?.[2]?Math.min(Number(range[2]),refreshPayload.length-1):refreshPayload.length-1;
        if(from>to){res.writeHead(416);return res.end();}
        res.writeHead(range?206:200,{'Content-Type':'application/octet-stream','Content-Length':to-from+1,
          'Content-Disposition':'attachment; filename="refresh.bin"','Accept-Ranges':'bytes','ETag':'"refresh-v1"',
          ...(range?{'Content-Range':'bytes '+from+'-'+to+'/'+refreshPayload.length}:{})});
        if(req.method==='HEAD')return res.end();
        if(!fresh && to-from>64*1024){
          refreshExpired=true;
          res.write(refreshPayload.subarray(from,from+Math.floor((to-from+1)*.6)));
          await delay(100);res.destroy();return;
        }
        if(fresh&&!range&&req.headers['sec-fetch-mode']==='navigate'){
          res.write(refreshPayload.subarray(0,1024));await delay(2200);
          if(!res.destroyed)res.end(refreshPayload.subarray(1024));return;
        }
        return res.end(refreshPayload.subarray(from,to+1));
      }
      if (filenameGate && url.pathname === '/handoff-redirect') {
        res.writeHead(302,{Location:'/download?id='+encodeURIComponent(url.searchParams.get('id')||'')});return res.end();
      }
      const fileName = url.pathname === '/download' ? url.searchParams.get('id')
        : url.pathname === '/export' ? url.searchParams.get('file') : url.pathname.slice(1);
      if (/^fixture-\d+\.bin$/.test(fileName || '') && ['GET','HEAD'].includes(req.method)) {
        requests.push({name:fileName,method:req.method,range:!!req.headers.range});
        await delay(active?.delayMs || 0);
        if (active?.scenario === 'head-forbidden' && req.method === 'HEAD') {
          res.writeHead(403);
          return res.end();
        }
        if (active?.scenario === 'streamed') {
          res.writeHead(200, {'Content-Type':'application/octet-stream','ETag':'"fixture-v1"',
            'Content-Disposition':'attachment; filename="'+fileName+'"'});
          if (req.method === 'GET') res.write(payload.subarray(0, payload.length / 2));
          return res.end(req.method === 'GET' ? payload.subarray(payload.length / 2) : undefined);
        }
        const range = /^bytes=(\d+)-(\d*)$/.exec(req.headers.range || '');
        const from = range ? Number(range[1]) : 0;
        const to = range?.[2] ? Math.min(Number(range[2]),payload.length-1) : payload.length-1;
        if (from > to) { res.writeHead(416); return res.end(); }
        res.writeHead(range?206:200,{'Content-Type':'application/octet-stream','Content-Length':to-from+1,
          'Content-Disposition':'attachment; filename="'+fileName+'"','Accept-Ranges':'bytes','ETag':'"fixture-v1"',
          ...(range?{'Content-Range':'bytes '+from+'-'+to+'/'+payload.length}:{})});
        if (filenameGate && req.method==='GET' && !range && req.headers['sec-fetch-mode']==='navigate') {
          res.flushHeaders();
          res.write(payload.subarray(from,from+1024));
          if(active?.scenario==='filename-race') {
            for(let offset=from+1024;offset<=to&&!res.destroyed;offset+=16384) {
              await delay(75);
              if(!res.destroyed)res.write(payload.subarray(offset,Math.min(offset+16384,to+1)));
            }
            if(!res.destroyed)res.end();
          } else {
            await delay(2200);
            if(!res.destroyed) res.end(payload.subarray(from+1024,to+1));
          }
          return;
        }
        return res.end(req.method === 'HEAD' ? undefined : payload.subarray(from,to+1));
      }
      if (req.method !== 'POST' || url.pathname !== '/'+secret) { res.writeHead(404); return res.end(); }
      const chunks = []; let size = 0;
      for await (const chunk of req) { size += chunk.length; if(size>1024*1024){res.writeHead(413);return res.end();} chunks.push(chunk); }
      const {key,message,close} = JSON.parse(Buffer.concat(chunks).toString());
      if (!/^[a-f0-9-]{36}$/.test(key)) { res.writeHead(400); return res.end(); }
      const json = value => { res.writeHead(200,{'Content-Type':'application/json','Cache-Control':'no-store'}); res.end(JSON.stringify(value)); };
      if (close) { sessions.get(key)?.child.stdin.end(); sessions.delete(key); return json({ok:true}); }
      if (!allowed.has(message?.type)) return json({id:message?.id,ok:false,code:'qa-denied'});
      const started = performance.now(), trial = active?.trial;
      relayEvents.push({trial,type:message.type,stage:'received'});
      const host = sessions.get(key) || openHost(key);
      const reply = await host.send(message);
      if (active?.scenario==='filename-race' && message.type==='browser-capture') await delay(900);
      calls.push({trial,type:message.type,operation:message.operation,ok:reply.ok,key,ms:performance.now()-started,
        jobId:reply.results?.[0]?.jobId||reply.data?.jobId,code:reply.code,
        ...(filenameGate && message.type==='browser-capture' ? {sourcePage:message.items?.[0]?.originalPageUrl,referer:message.items?.[0]?.referer,refresh:!!message.refreshSession} : {}),
        ...(refreshGate && message.type==='browser-refresh' ? {refreshState:reply.data?.state} : {}),
        ...(publicAudio && message.type.startsWith('media-') ? {
          evidence: {candidates:message.candidates?.map(c=>{try{const u=new URL(c.url);return {host:u.host,path:u.pathname.slice(-160),query:!!u.search}}catch{return null}}),
            asked:message.playbackPayloadFingerprints?.length,expectedDuration:message.expectedPlaybackDuration,
            duration:reply.data?.duration,provider:reply.data?.provider,audioSamples:reply.data?.playbackAudioSamples?.length,
            videoSamples:reply.data?.playbackVideoSamples?.length,choices:reply.data?.choices?.map(c=>({label:c.label,container:c.container,detail:c.detail})),thumbnail:!!reply.data?.thumbnail}
        }: {})});
      return json(reply);
    } catch (e) { relayEvents.push({trial:active?.trial,stage:'error',message:String(e)}); res.writeHead(500); res.end(JSON.stringify({ok:false,code:'qa-error',message:String(e)})); }
  });
  await new Promise(ok=>server.listen(0,'127.0.0.1',ok));
  const base = 'http://127.0.0.1:'+server.address().port, relay=base+'/'+secret;
  if(refreshGate)await writeFile(result+'.base',base);
  // This prelude is test-only. Session negotiation, queueing and deadlines
  // continue through the unmodified production VesperNativeSession.
  const prelude = '(()=>{const endpoint='+JSON.stringify(relay)+
    ';const exchange=async body=>(await fetch(endpoint,{method:"POST",headers:{"Content-Type":"application/json"},body:JSON.stringify(body)})).json();'+
    'chrome.runtime.connectNative=()=>{const key=crypto.randomUUID(),receive=[],lost=[];let closed=false;return {onMessage:{addListener:f=>receive.push(f)},onDisconnect:{addListener:f=>lost.push(f)},disconnect(){if(closed)return;closed=true;void exchange({key,close:true}).catch(()=>{});lost.forEach(f=>f())},postMessage(message){void exchange({key,message}).then(r=>{if(!closed)receive.forEach(f=>f(r))},()=>{if(!closed){closed=true;lost.forEach(f=>f())}})}}};'+
    'chrome.runtime.sendNativeMessage=(_host,message,cb)=>{const key=crypto.randomUUID();void exchange({key,message}).then(cb,()=>cb({ok:false,code:"qa-error"})).finally(()=>exchange({key,close:true}).catch(()=>{}))};})();\n';
  const nativePath=join(ext,'native-session.js');
  await writeFile(nativePath,prelude+await readFile(nativePath,'utf8'));
  // The gate test uses the unmodified production capture code.
  const backgroundPath=join(ext,'background.js');
  // Target discovery can precede completion of importScripts and top-level initialization.
  // Signal only after the copied production worker has fully evaluated.
  await writeFile(backgroundPath,(await readFile(backgroundPath,'utf8'))+'\n;globalThis.__vesperQaReady=true;\n');
  if (filenameGate) {
    // CDP's download behavior bypasses the real filename determiner. Set
    // ordinary profile preferences so Chrome uses its actual extension path.
    await mkdir(join(profile,'Default'),{recursive:true});
    await writeFile(join(profile,'Default','Preferences'),JSON.stringify({
      download:{default_directory:chromeFolder,prompt_for_download:false,directory_upgrade:true}
    }));
  }
  proc=spawn(chrome,['--headless=new','--enable-unsafe-extension-debugging','--no-first-run','--no-default-browser-check',
    '--disable-background-networking','--disable-default-apps','--window-size=1100,800','--user-data-dir='+profile,
    '--remote-debugging-port=0','--remote-allow-origins=*','about:blank'],{stdio:'ignore',windowsHide:true});
  const info=await until(async()=>{try{return (await readFile(join(profile,'DevToolsActivePort'),'utf8')).trim()}catch{return null}},15000);
  const [port,ws]=info.split(/\r?\n/);
  socket=new WebSocket('ws://127.0.0.1:'+port+ws);
  await new Promise((ok,fail)=>{socket.addEventListener('open',ok,{once:true});socket.addEventListener('error',fail,{once:true})});
  socket.addEventListener('message',e=>{
    const m=JSON.parse(e.data);
    if(m.method==='Browser.downloadWillBegin') chromeDownloads++;
    if(m.method==='Runtime.exceptionThrown' && browserErrors.length<30)
      browserErrors.push(m.params.exceptionDetails?.exception?.description||m.params.exceptionDetails?.text);
    const p=pending.get(m.id); if(!p)return; pending.delete(m.id); clearTimeout(p.timer);
    if(m.error)p.reject(Error(m.error.message));else p.resolve(m.result||{});
  });
  const loaded=await send('Extensions.loadUnpacked',{path:ext});
  if (!filenameGate) await send('Browser.setDownloadBehavior',{behavior:'allow',downloadPath:chromeFolder,eventsEnabled:true});
  const workerTarget=await until(async()=> (await send('Target.getTargets')).targetInfos.find(t=>t.type==='service_worker'&&t.url.includes(loaded.id)));
  const worker=(await send('Target.attachToTarget',{targetId:workerTarget.targetId,flatten:true})).sessionId;
  await send('Runtime.enable',{},worker);
  await until(()=>evaluate(worker,'globalThis.__vesperQaReady===true'),15000);
  const preflight=await evaluate(worker,"nativeRequest(envelope('hello'),12000)");
  assert(preflight?.ok,'QA transport preflight failed: '+JSON.stringify({preflight,relayEvents,browserErrors}));
  const diagnostic=await evaluate(worker,"recordFailure('media-failed','qa-controlled-source','https://www.facebook.com/reel/123456789?token=SECRET','blob:https://www.facebook.com/private',{stage:'formats',contentBuild:'2.0.0-aaa.30',objectKind:'MediaSourceHandle',serviceWorker:true,witnessPaths:10,dispatchMs:8,probeMs:15,acceptMs:42,cookie:'SECRET'})");
  assert(diagnostic?.id);
  await evaluate(worker,'exportPendingFailures()');
  await until(()=>evaluate(worker,'(async()=>((await chrome.storage.local.get("vesperFailureLog")).vesperFailureLog||[]).some(e=>e.id==='+JSON.stringify(diagnostic.id)+'&&e.exported))()'),15000);
  await evaluate(worker,'exportPendingFailures()');
  await evaluate(worker,'VesperNativeSession.close()');
  calls.length=0;
  relayEvents.length=0;
  const target=(await send('Target.createTarget',{url:'about:blank'})).targetId;
  const page=(await send('Target.attachToTarget',{targetId:target,flatten:true})).sessionId;
  await send('Page.enable',{},page);
  await send('Runtime.enable',{},page);
  const latestTiming = () => evaluate(worker, `(async () => {
    const saved = await chrome.storage.local.get(['vesperStartupTimings', 'vesperFailureLog']);
    return saved.vesperFailureLog?.findLast(entry => entry.kind === 'startup-timing')
      || saved.vesperStartupTimings?.at(-1) || null;
  })()`);
  const variants = ['direct', 'labelled', 'delayed', 'head-forbidden', 'streamed', 'stopped-bubble'];
  for(let trial=0;trial<(publicMedia||retainedMedia||publicArchive||filenameGate?0:12);trial++){
    const mode=trial%2?'warm':'cold', delayMs=trial<6?0:80, name='fixture-'+trial+'.bin';
    const scenario = downloadVariants ? ([4,11].includes(trial)?'generated-early':variants[trial % variants.length]) : 'direct';
    active={trial,delayMs,scenario};
    await send('Page.navigate',{url:base+'/fixture?name='+name},page);
    await until(()=>evaluate(page,'!!document.querySelector("#download")'));
    await delay(250);
    const previous = await latestTiming();
    if(scenario==='generated-early'){
      assert.equal(await evaluate(page,'document.readyState'),'loading','fixture must exercise document_start rather than document_idle');
      assert.equal(await evaluate(page,'window.parserReleased===true'),false);
      const rect=await evaluate(page,'(()=>{const r=document.querySelector("#download").getBoundingClientRect();return {x:r.x+r.width/2,y:r.y+r.height/2}})()');
      const started=Date.now();
      await send('Input.dispatchMouseEvent',{type:'mouseMoved',...rect},page);
      await send('Input.dispatchMouseEvent',{type:'mousePressed',button:'left',clickCount:1,...rect},page);
      await send('Input.dispatchMouseEvent',{type:'mouseReleased',button:'left',clickCount:1,...rect},page);
      const done=await until(()=>calls.find(c=>c.trial===trial&&c.type==='browser-body'&&c.operation==='finish'&&c.ok&&c.jobId),15000);
      await until(async()=>{try{return (await readFile(join(downloads,name))).equals(payload)}catch{return false}},15000);
      assert.equal(calls.filter(c=>c.trial===trial&&c.type==='browser-body'&&c.operation==='begin').length,1);
      rows.push({trial,mode:'document-start',scenario,jobId:done.jobId,elapsedMs:Date.now()-started,requests:0});
      continue;
    }
    if(mode==='cold'){
      await evaluate(worker,'VesperNativeSession.close()');
      await delay(100);
    } else assert.equal(await evaluate(worker,'VesperNativeSession.snapshot().connected'),true);
    await evaluate(page,'window.qaClickEpochMs=0;document.addEventListener("click",()=>window.qaClickEpochMs=Date.now(),{capture:true,once:true})');
    const rect=await evaluate(page,'(()=>{const r=document.querySelector("#download").getBoundingClientRect();return {x:r.x+r.width/2,y:r.y+r.height/2}})()');
    await send('Input.dispatchMouseEvent',{type:'mouseMoved',...rect},page);
    await send('Input.dispatchMouseEvent',{type:'mousePressed',button:'left',clickCount:1,...rect},page);
    await send('Input.dispatchMouseEvent',{type:'mouseReleased',button:'left',clickCount:1,...rect},page);
    const clickEpochMs=await evaluate(page,'window.qaClickEpochMs');
    assert(clickEpochMs>0);
    const timing = await until(async () => {
      const entry = await latestTiming();
      return entry && (entry.id || entry.utc) !== (previous?.id || previous?.utc) ? entry.facts : null;
    },15000);
    await until(async()=>{try{return (await readFile(join(downloads,name))).equals(payload)}catch{return false}},15000);
    const trialCalls=calls.filter(c=>c.trial===trial);
    const stage=trialCalls.find(c=>['browser-submit','browser-capture'].includes(c.type)&&c.ok);
    assert(stage?.jobId);
    const accept=trialCalls.find(c=>c.type==='browser-transfer'&&c.operation==='accept'&&c.ok);
    assert(accept && accept.key===stage.key);
    const handshake=trialCalls.find(c=>c.type==='session-open'&&c.key===stage.key);
    assert.equal(!!handshake,mode==='cold','cold/warm classification must be observed, not assumed');
    const http=requests.filter(r=>r.name===name);
    if (scenario === 'head-forbidden') assert.deepEqual(http.map(request => request.method), ['HEAD', 'GET', 'GET']);
    if (scenario === 'streamed') assert.deepEqual(http.map(request => request.method), ['HEAD', 'GET']);
    rows.push({trial,mode,delayMs,scenario,jobId:stage.jobId,clickEpochMs,timing,handshakeMs:handshake?.ms??0,requests:http.length});
  }
  if(filenameGate) {
    for(let trial=0;trial<2;trial++) {
      active={trial,delayMs:0,scenario:trial===1?'filename-race':'filename-gate'};
      const name='fixture-'+trial+'.bin';
      const sourcePage=base+'/fixture?name='+name;
      await send('Page.navigate',{url:sourcePage},page);
      await until(()=>evaluate(page,'location.href==='+JSON.stringify(sourcePage)+'&&!!document.querySelector("#download")'));
      // Script navigation cannot be intercepted by the click recognizer.
      const started=Date.now();
      await evaluate(page,'location.href='+JSON.stringify(base+(trial===1?'/handoff-redirect?id=':'/download?id=')+name));
      if(trial===1) {
        await until(()=>relayEvents.some(e=>e.trial===trial&&e.type==='browser-capture'),10000);
        const parked=await evaluate(worker,'(async()=> (await chrome.downloads.search({state:"in_progress"})).find(x=>x.url.endsWith('+JSON.stringify(name)+')))()');
        assert.equal(parked?.paused,true,'Chrome must be parked before native staging finishes');
        assert.ok(parked.bytesReceived<=payload.length/8);
      }
      const stage=await until(()=>calls.find(c=>c.trial===trial&&c.type==='browser-capture'&&c.ok&&c.jobId),10000).catch(async error=>{
        throw Error(error.message+' GATE '+JSON.stringify(await evaluate(worker,'({paused:capturePaused,starts:[...chromeStarts],facts:[...responseFacts],observed:[...observedDownloads]})')));
      });
      await until(()=>calls.find(c=>c.trial===trial&&c.operation==='accept'&&c.ok),10000);
      await until(async()=>{try{return (await readFile(join(downloads,name))).equals(payload)}catch{return false}},10000);
      await until(()=>evaluate(worker,'(async()=>!(await chrome.downloads.search({})).some(x=>x.url.endsWith('+JSON.stringify(name)+')))()'),10000);
      assert.equal(calls.filter(c=>c.trial===trial&&c.type==='browser-capture').length,1);
      assert.equal(stage.sourcePage,sourcePage,JSON.stringify({stage,facts:await evaluate(worker,'[...responseFacts]')}));
      assert.equal(requests.some(r=>r.name===name&&r.method==='HEAD'),false);
      assert.deepEqual(await readdir(chromeFolder),[]);
      gateRows.push({trial,name,sourcePage,jobId:stage.jobId,elapsedMs:Date.now()-started,chromeDownloads,requests:requests.filter(r=>r.name===name).length});
    }
    console.log('FILENAME_GATE '+JSON.stringify(gateRows));
    if(refreshGate){
      active={trial:2,delayMs:0,scenario:'refresh-gate'};
      const ticket=await until(async()=>{try{return (await readFile(result+'.ticket','utf8')).trim()}catch{return null}},30000);
      const sourcePage=base+'/refresh-source';
      await send('Page.navigate',{url:'chrome-extension://'+loaded.id+'/refresh.html#'+ticket},page);
      await until(()=>evaluate(page,'location.href==='+JSON.stringify(sourcePage)+'&&!!document.querySelector("[data-vesper-refresh]")'),10000);
      assert.equal(await evaluate(page,'getComputedStyle(document.querySelector("[data-vesper-refresh]")).pointerEvents'),'none');
      const other=(await send('Target.createTarget',{url:sourcePage})).targetId;
      const otherPage=(await send('Target.attachToTarget',{targetId:other,flatten:true})).sessionId;
      await until(()=>evaluate(otherPage,'document.readyState==="complete"&&!!document.querySelector("#download")'));
      await delay(350);
      assert.equal(await evaluate(otherPage,'!!document.querySelector("[data-vesper-refresh]")'),false);
      await send('Target.closeTarget',{targetId:other});
      await send('Target.activateTarget',{targetId:target});
      await evaluate(page,'location.href='+JSON.stringify(base+'/refresh-file?token=fresh'));
      const stage=await until(()=>calls.find(c=>c.trial===2&&c.type==='browser-capture'&&c.ok&&c.jobId),10000);
      await until(()=>calls.find(c=>c.trial===2&&c.operation==='accept'&&c.ok),10000);
      await until(async()=>{try{return(await readFile(join(downloads,'refresh.bin'))).equals(refreshPayload)}catch{return false}},15000);
      await until(()=>evaluate(page,'!document.querySelector("[data-vesper-refresh]")'),6000).catch(async e=>{
        const state=await evaluate(worker,`refreshNative(${JSON.stringify(ticket)},'status')`);
        throw Error(e.message+' '+JSON.stringify({stage,scope:await evaluate(worker,'readRefresh()'),state}));
      });
      refreshRows.push({jobId:stage.jobId,sourcePage,indicator:true,otherTabIsolated:true,indicatorRemoved:true});
      console.log('REFRESH_GATE '+JSON.stringify(refreshRows));
    }
  }
  if(publicArchive){
    for(const [trial,address] of archiveAddresses.entries()){
      active={trial,delayMs:0};
      const prior=(await readdir(downloads)).length;
      await send('Page.navigate',{url:base+'/archive-fixture?case='+trial},page);
      await until(()=>evaluate(page,'!!document.querySelector("#download")'));
      await delay(350);
      const rect=await evaluate(page,'(()=>{const r=document.querySelector("#download").getBoundingClientRect();return {x:r.x+r.width/2,y:r.y+r.height/2}})()');
      await send('Input.dispatchMouseEvent',{type:'mouseMoved',...rect},page);
      await send('Input.dispatchMouseEvent',{type:'mousePressed',button:'left',clickCount:1,...rect},page);
      await send('Input.dispatchMouseEvent',{type:'mouseReleased',button:'left',clickCount:1,...rect},page);
      const staged=await until(()=>calls.find(c=>c.trial===trial&&c.type==='browser-capture'&&c.ok&&c.jobId),20000);
      await until(()=>calls.some(c=>c.trial===trial&&c.type==='browser-transfer'&&c.operation==='accept'&&c.ok),20000);
      await until(async()=> (await readdir(downloads)).length>prior,20000);
      archiveRows.push({trial,address,jobId:staged.jobId});
    }
    // Actual public GitHub page, not a local anchor simulation.
    const trial=2;
    active={trial,delayMs:0};
    const prior=(await readdir(downloads)).length;
    await send('Page.navigate',{url:'https://github.com/octocat/Spoon-Knife'},page);
    const rectFor = (selector, exactText) => evaluate(page, `(() => {
      const element=[...document.querySelectorAll(${JSON.stringify(selector)})].find(e=>{
        const r=e.getBoundingClientRect();return r.width>0 && r.height>0 && (!${JSON.stringify(exactText)} || e.textContent.trim()===${JSON.stringify(exactText)});
      });
      if(!element)return null;const r=element.getBoundingClientRect();return {x:r.x+r.width/2,y:r.y+r.height/2};
    })()`);
    const clickAt = async rect => {
      await send('Input.dispatchMouseEvent',{type:'mouseMoved',...rect},page);
      await send('Input.dispatchMouseEvent',{type:'mousePressed',button:'left',clickCount:1,...rect},page);
      await send('Input.dispatchMouseEvent',{type:'mouseReleased',button:'left',clickCount:1,...rect},page);
    };
    await until(()=>evaluate(page,'document.readyState === "complete"'),20000);
    await delay(2000); // Wait for the live repository controls to hydrate.
    const codeSelector='button[aria-haspopup][aria-expanded]';
    await clickAt(await until(()=>rectFor(codeSelector,'Code'),20000));
    await delay(500);
    if (!await evaluate(page, `Array.from(document.querySelectorAll('${codeSelector}')).some(e=>e.textContent.trim()==='Code'&&e.getAttribute('aria-expanded')==='true')`)) {
      await clickAt(await until(()=>rectFor(codeSelector,'Code'),5000));
    }
    try { await clickAt(await until(()=>rectFor('a[href*="/archive/"][href$=".zip"]',null),12000)); }
    catch (error) {
      const menu=await evaluate(page, `JSON.stringify([...document.querySelectorAll('a,button,[role=menuitem]')].filter(e=>{const r=e.getBoundingClientRect();return r.width>0&&r.height>0&&/zip|download|code|clone/i.test(e.textContent||'')}).slice(0,40).map(e=>({tag:e.tagName,role:e.getAttribute('role'),text:e.textContent.trim().slice(0,180),href:e.getAttribute('href'),html:e.outerHTML.slice(0,500)})))`);
      throw Error('GitHub menu: '+menu,{cause:error});
    }
    const staged=await until(()=>calls.find(c=>c.trial===trial&&c.type==='browser-capture'&&c.ok&&c.jobId),25000);
    await until(()=>calls.some(c=>c.trial===trial&&c.type==='browser-transfer'&&c.operation==='accept'&&c.ok),20000);
    await until(async()=> (await readdir(downloads)).length>prior,20000);
    archiveRows.push({trial,address:'github-code-menu',jobId:staged.jobId});
    const releaseTrial=3;
    active={trial:releaseTrial,delayMs:0};
    const beforeRelease=(await readdir(downloads)).length;
    await send('Page.navigate',{url:'https://github.com/DarkOrbitWeaver/VESPER/releases/tag/v2.0.11-aaa.97'},page);
    await until(()=>evaluate(page,'document.readyState === "complete"'),20000);
    await delay(1500);
    const assetSelector='a[href*="/releases/download/v2.0.11-aaa.97/VESPER-Setup.exe"]';
    try {
      await until(()=>evaluate(page,'location.pathname.includes("/releases/tag/v2.0.11-aaa.97")'),20000);
      await evaluate(page,`(()=>{for(const details of document.querySelectorAll('details'))if(/^Assets\\b/i.test(details.querySelector('summary')?.innerText.trim()||'')) {details.open=true;details.scrollIntoView({block:'center'});}})()`);
      await until(()=>evaluate(page,`!!document.querySelector(${JSON.stringify(assetSelector)})`),20000);
      await evaluate(page,`document.querySelector(${JSON.stringify(assetSelector)}).scrollIntoView({block:'center'})`);
      await clickAt(await until(()=>rectFor(assetSelector,null),5000));
    } catch(error) {
      throw Error('Release asset UI: '+await evaluate(page,`JSON.stringify({url:location.href,title:document.title,body:document.body.innerText.slice(-1800),details:[...document.querySelectorAll('details summary')].map(e=>e.innerText.slice(0,100))})`),{cause:error});
    }
    const release=await until(()=>calls.find(c=>c.trial===releaseTrial&&c.type==='browser-capture'&&c.ok&&c.jobId),25000);
    await until(()=>calls.some(c=>c.trial===releaseTrial&&c.type==='browser-transfer'&&c.operation==='accept'&&c.ok),20000);
    await until(async()=> (await readdir(downloads)).length>beforeRelease,60000);
    archiveRows.push({trial:releaseTrial,address:'github-release-asset',jobId:release.jobId});
  }
  if(publicMedia||retainedMedia){
    if (publicAudio) await evaluate(worker,'chrome.storage.local.set({vesperSmartAudio:true,vesperPaused:false})');
    // These exact public sample URLs are independently referenced by the
    // C# test. Do not infer the expected source from VESPER's own result.
    const addresses=publicCampaign ? JSON.parse((await readFile(process.env.VESPER_QA_PUBLIC_CASES,'utf8')).replace(/^\uFEFF/,'')) :
      ['https://mdn.github.io/shared-assets/videos/flower.mp4','https://mdn.github.io/shared-assets/videos/flower.webm'];
    assert(Array.isArray(addresses)&&addresses.length>0&&addresses.length<=24&&new Set(addresses).size===addresses.length);
    for(const address of addresses){
      const u=new URL(address);
      assert(u.protocol==='https:'&&!u.username&&!u.password&&!u.search&&!u.hash&&!u.port);
    }
    async function button(className){
      return until(async()=>{
        const {root:dom}=await send('DOM.getDocument',{depth:-1,pierce:true},page);
        const nodes=[dom];
        for(const node of nodes){
          nodes.push(...(node.children||[]),...(node.shadowRoots||[]));
          const i=node.attributes?.indexOf('class')??-1;
          if(node.nodeName==='BUTTON'&&i>=0&&node.attributes[i+1].split(' ').includes(className)){
            try{
              const {object}=await send('DOM.resolveNode',{nodeId:node.nodeId},page);
              const {result}=await send('Runtime.callFunctionOn',{objectId:object.objectId,functionDeclaration:'function(){const r=this.getBoundingClientRect();const s=getComputedStyle(this);return !this.disabled&&!this.hidden&&s.visibility==="visible"&&s.display!=="none"&&Number(s.opacity)>0&&s.pointerEvents!=="none"&&r.width>0&&r.height>0&&(this.classList.contains("fly")?this.classList.contains("show"):true)}',returnByValue:true},page);
              await send('Runtime.releaseObject',{objectId:object.objectId},page);
              if(!result.value)continue;
              const {model}=await send('DOM.getBoxModel',{nodeId:node.nodeId},page);
              const x=(model.border[0]+model.border[4])/2,y=(model.border[1]+model.border[5])/2;
              if(x>0&&y>0)return {x,y};
            }catch{}
          }
        }
      },20000);
    }
    async function click(className){
      let rect=await button(className);
      await send('Input.dispatchMouseEvent',{type:'mouseMoved',...rect},page);
      await new Promise(resolve=>setTimeout(resolve,100));
      rect=await button(className);
      await send('Input.dispatchMouseEvent',{type:'mousePressed',button:'left',clickCount:1,...rect},page);
      await send('Input.dispatchMouseEvent',{type:'mouseReleased',button:'left',clickCount:1,...rect},page);
    }
    async function selectOriginal(){
      // Exercise the actual format control. No direct native submission or
      // source returned by VESPER is used as the independent reference.
      const {root:dom}=await send('DOM.getDocument',{depth:-1,pierce:true},page);
      const nodes=[dom];
      for(const node of nodes){
        nodes.push(...(node.children||[]),...(node.shadowRoots||[]));
        if(node.nodeName!=='SELECT')continue;
        let object;
        try{
          ({object}=await send('DOM.resolveNode',{nodeId:node.nodeId},page));
          const reply=await send('Runtime.callFunctionOn',{objectId:object.objectId,
            functionDeclaration:'function(){if(!this.closest(".output")||this.closest(".output").hidden)return false;const index=[...this.options].findIndex(o=>/^Original (?:audio|format)$/.test(o.textContent));if(index<0)return false;this.selectedIndex=index;this.dispatchEvent(new Event("change",{bubbles:true}));return true}',returnByValue:true},page);
          if(reply.result?.value===true)return;
        }catch{}finally{if(object)await send('Runtime.releaseObject',{objectId:object.objectId},page).catch(()=>{});}
      }
    }
    for(const [trial,address] of (publicMedia?addresses:[]).entries()){
      active={trial,delayMs:0};
      let stage='navigate', observedPlayback=null;
      try{
      const nav=await send('Page.navigate',{url:address},page);
      assert(!nav.errorText,nav.errorText);
      await send('Page.bringToFront',{},page);
      stage='playback';
      if (publicAudio) {
        const findPlay=()=>evaluate(page,`(()=>{
          const choices=[...document.querySelectorAll('button,[role=button]')].map(b=>{
            const r=b.getBoundingClientRect(),label=(b.getAttribute('aria-label')||b.title||b.textContent||'').trim();
            const x=r.x+r.width/2,y=r.y+r.height/2;
            return {x,y,area:r.width*r.height,label,hit:document.elementFromPoint(x,y)?.closest('button,[role=button]')===b};
          }).filter(c=>c.hit&&c.area>=256&&/^play(?:\\s|$)/i.test(c.label)).sort((a,b)=>b.area-a.area);
          return choices.length && (choices.length===1||choices[0].area>choices[1].area) ? choices[0]:null;
        })()`);
        await until(findPlay,15000);
        await delay(1200);
        const control=await until(findPlay,3000);
        const {x,y}=control;
        for(const type of ['mousePressed','mouseReleased'])
          await send('Input.dispatchMouseEvent',{type,x,y,button:'left',clickCount:1},page);
      }
      const playback=publicAudio ? await until(()=>evaluate(page,`(()=>{
        const candidates=[...document.querySelectorAll('audio')].filter(a=>!a.paused&&a.readyState>=2&&a.currentTime>0&&a.duration>=8&&!a.mediaKeys);
        if(candidates.length!==1)return null;
        const a=candidates[0],attr='data-vesper-media-provenance';
        a.removeAttribute(attr);a.dispatchEvent(new Event('vesper-media-provenance-request',{bubbles:true,composed:true}));
        const witness=JSON.parse(a.getAttribute(attr)||'null');a.removeAttribute(attr);
        const samples=[...new Set((witness?.tracks||[]).flatMap(t=>t.payloadFingerprints||[]))];
        if(samples.length<2)return null;
        return {duration:a.duration,kind:'audio',samples,metadata:{state:navigator.mediaSession?.playbackState,title:navigator.mediaSession?.metadata?.title,artwork:navigator.mediaSession?.metadata?.artwork?.length,ogType:document.querySelector('meta[property="og:type"]')?.content,ogUrl:document.querySelector('meta[property="og:url"]')?.content,ogImage:!!document.querySelector('meta[property="og:image"]')?.content}};
      })()`),15000) : await until(()=>evaluate(page,'(()=>{const v=document.querySelector("video,audio");return v?.readyState>=1&&v.currentSrc==='+JSON.stringify(address)+'?{src:v.currentSrc,duration:v.duration,width:v.videoWidth||0,height:v.videoHeight||0}:null})()'),15000);
      assert(playback.duration>0&&Number.isFinite(playback.duration));
      observedPlayback=playback;
      if(publicAudio) console.log('AUDIO_PLAYBACK '+JSON.stringify({trial,playback}));
      stage='picker';
      await click('fly');
      if (publicAudio) {
        observedPlayback.presentation = await until(async()=>{
          const {root:dom}=await send('DOM.getDocument',{depth:-1,pierce:true},page);
          const nodes=[dom];
          for(const node of nodes){
            nodes.push(...(node.children||[]),...(node.shadowRoots||[]));
            if(node.nodeName!=='DIV'||!node.attributes?.includes('thumb audio-thumb'))continue;
            const {object}=await send('DOM.resolveNode',{nodeId:node.nodeId},page);
            try {
              const reply=await send('Runtime.callFunctionOn',{objectId:object.objectId,
                functionDeclaration:'function(){const r=this.getBoundingClientRect();return {title:this.parentElement.querySelector(".t")?.textContent,artwork:getComputedStyle(this).backgroundImage!=="none",width:r.width,height:r.height}}',returnByValue:true},page);
              return reply.result.value;
            } finally {await send('Runtime.releaseObject',{objectId:object.objectId},page).catch(()=>{});}
          }
        },3000);
      }
      try {
        await button('primary');
        if(publicCampaign && !publicAudio)await selectOriginal();
        stage='submission';
        await click('primary');
      }
      catch (error) {
        const {root:dom}=await send('DOM.getDocument',{depth:-1,pierce:true},page);
        const nodes=[dom];
        for(const node of nodes) nodes.push(...(node.children||[]),...(node.shadowRoots||[]));
        const messages=nodes.filter(n=>n.nodeName==='#text' && /VESPER|media|format|download|stream|expired/i.test(n.nodeValue))
          .map(n=>n.nodeValue).filter(v=>v.length<=200);
        throw Error(error.message+' '+JSON.stringify({messages,calls:calls.map(({key,...row})=>row)}));
      }
      const submitted=await until(()=>calls.find(c=>c.trial===trial&&c.ok&&c.jobId
        &&(c.type==='media-select'||(c.type==='browser-body'&&c.operation==='finish'))),30000);
      mediaRows.push({trial,address,status:'submitted',jobId:submitted.jobId,route:submitted.type,playback});
      }catch(error){
        if(!publicCampaign)throw error;
        mediaRows.push({trial,address,status:'failed',stage,reason:String(error.message).slice(0,1200),
          playback:observedPlayback,
          codes:calls.filter(c=>c.trial===trial).map(c=>({type:c.type,code:c.code,ok:c.ok,evidence:c.evidence})).slice(-12)});
      }
      if(publicCampaign)console.log(JSON.stringify({trial,status:mediaRows.at(-1).status,stage:mediaRows.at(-1).stage}));
    }
    if(retainedMedia){
      active={trial:0,delayMs:0};
      await send('Page.navigate',{url:base+'/retained-mse'},page);
      await send('Page.bringToFront',{},page);
      const playback=await until(()=>evaluate(page,`(()=>{
        if(window.retained?.error)return {error:retained.error};
        const v=document.querySelector('video,audio');
        if(!window.retained?.ready||v?.readyState<1)return null;
        v.removeAttribute('data-vesper-media-provenance');
        v.dispatchEvent(new Event('vesper-media-provenance-request',{bubbles:true}));
        const witness=JSON.parse(v.getAttribute('data-vesper-media-provenance')||'null');
        return {duration:v.duration,width:v.videoWidth,height:v.videoHeight,witness};
      })()`),15000);
      assert(!playback.error,JSON.stringify(playback));
      assert(playback.witness?.tracks?.length===1&&playback.witness.tracks[0].bufferedComplete===!pendingPlayback,JSON.stringify(playback));
      assert.deepEqual(playback.witness.paths,[]);
      if (pendingPlayback) {
        const hasText = async text => {
          const {root:dom}=await send('DOM.getDocument',{depth:-1,pierce:true},page);
          const nodes=[dom];
          for(const node of nodes){
            nodes.push(...(node.children||[]),...(node.shadowRoots||[]));
            if(node.nodeName==='#text'&&node.nodeValue.startsWith(text))return true;
          }
          return false;
        };
        await click('fly');
        await until(()=>hasText('Copy when ready'),10000);
        await click('primary');
        await until(()=>hasText('Waiting for complete playback. Keep playback running.'),5000);
        assert.equal(calls.filter(c=>c.type==='browser-body'&&c.operation==='begin').length,0);
        if (rollingPlayback) {
          const trim=await evaluate(page,'retained.trim()');
          assert(trim.start>0&&trim.witness?.tracks?.[0]?.trimmed===true,JSON.stringify(trim));
          assert.equal(trim.witness.tracks[0].retainedBytes,playback.witness.tracks[0].retainedBytes);
          assert.equal(trim.witness.tracks[0].hasInit,true);
        }
        await evaluate(page,'retained.release()');
      } else if (retainedAudio) {
        await click('fly');
        await click('primary');
      } else {
      // The visible butterfly must remain clickable despite hostile broad CSS
      // and an ordinary transparent sibling at the maximum stacking level.
      await button('fly'); await delay(1200);
      await evaluate(page,`(()=>{const style=document.createElement('style');style.textContent='[data-vesper-player]{z-index:1!important;overflow:hidden!important}';document.head.append(style);const cover=document.createElement('div');cover.id='qa-cover';cover.style='position:fixed;inset:0;z-index:2147483647;background:transparent';document.documentElement.append(cover);return true})()`);
      let hit=await button('fly');
      assert.equal(await evaluate(page,`document.elementFromPoint(${hit.x},${hit.y})?.id`),'qa-cover');
      await send('Input.dispatchMouseEvent',{type:'mouseMoved',...hit},page);
      await until(async()=>{hit=await button('fly');return evaluate(page,`document.elementFromPoint(${hit.x},${hit.y})?.hasAttribute('data-vesper-player')===true`)},3000);
      await click('fly');
      await button('primary');
      await click('x');
      await evaluate(page,'document.querySelector("#qa-cover").remove();true');
      await click('fly');
      await click('primary');
      }
      let accepted;
      try {
        accepted=await until(()=>calls.find(c=>c.type==='browser-body'&&c.operation==='finish'&&c.ok&&c.jobId),audioRepeats>1?120000:20000);
      } catch(error) {
        if(audioRepeats>1){
          const state=await evaluate(page,`(()=>{const v=document.querySelector('audio');v.dispatchEvent(new Event('vesper-media-provenance-request',{bubbles:true}));return {error:retained.error,duration:v.duration,position:v.currentTime,ranges:Array.from({length:v.buffered.length},(_,i)=>[v.buffered.start(i),v.buffered.end(i)]),witness:JSON.parse(v.getAttribute('data-vesper-media-provenance')||'null')}})()`);
          const {root:dom}=await send('DOM.getDocument',{depth:-1,pierce:true},page);
          const nodes=[dom],messages=[];
          for(const node of nodes){nodes.push(...(node.children||[]),...(node.shadowRoots||[]));if(node.nodeName==='#text'&&node.parentId)messages.push(node.nodeValue);}
          console.log('LONG AUDIO FAILURE '+JSON.stringify({state,messages:messages.filter(t=>t.length>0&&t.length<240).slice(-30)}));
        }
        throw error;
      }
      assert.equal(calls.filter(c=>c.type==='browser-body'&&c.operation==='begin').length,1);
      assert.equal(calls.filter(c=>c.type==='media-select').length,0);
      let diskBacked=false,retainedLength=retainedBytes.length;
      if(audioRepeats>1){
        const verified=await evaluate(page,`(()=>{const v=document.querySelector('audio');v.dispatchEvent(new Event('vesper-media-provenance-request',{bubbles:true}));return JSON.parse(v.getAttribute('data-vesper-media-provenance')||'null')})()`);
        diskBacked=verified?.tracks?.[0]?.diskBacked===true;
        retainedLength=728+8816*audioRepeats;
        assert(diskBacked&&verified.tracks[0].retainedBytes===retainedLength,JSON.stringify(verified));
      }
      retainedRows.push({jobId:accepted.jobId,duration:playback.duration,width:playback.width,height:playback.height,
        bytes:retainedLength,audioOnly:retainedAudio,audioRepeats,diskBacked});
      if (!retainedAudio) {
      // Removal must retire the actual host, not just hide or relocate its button.
      await evaluate(page,'window.qaDetachedPlayer=document.querySelector("video");document.querySelectorAll("video,audio").forEach(v=>v.remove());true');
      await until(async()=>await evaluate(page,'!document.querySelector("[data-vesper-player]")'),5000);
      await evaluate(page,'history.pushState(null,"","?qa-no-media");true');
      await delay(350);
      assert.equal(await evaluate(page,'!document.querySelector("[data-vesper-player]")'),true);
      await evaluate(page,'document.body.append(window.qaDetachedPlayer);true');
      await until(async()=>await evaluate(page,'!!document.querySelector("[data-vesper-player]")'),5000);
      await button('fly');
      }
    }
  }
  if(!publicCampaign){
    if(publicArchive){
      const browserItems=await evaluate(worker,"(async()=> (await chrome.downloads.search({})).map(x=>({id:x.id,filename:x.filename,state:x.state,error:x.error,bytesReceived:x.bytesReceived,totalBytes:x.totalBytes,url:x.url.split('?')[0]})))()");
      const files=await readdir(downloads);
      const actual=[];
      for(const name of files) {const bytes=await readFile(join(downloads,name));actual.push({name,size:bytes.length,sha256:createHash('sha256').update(bytes).digest('hex')});}
      console.log('RELEASE QA '+JSON.stringify({browserItems,actual,chromeFiles:await readdir(chromeFolder),chromeDownloads}));
    }
    if (!filenameGate) assert.equal(chromeDownloads,0);
    assert.deepEqual(await readdir(chromeFolder),[]);
  }
  await writeFile(result,JSON.stringify({rows,mediaRows,retainedRows,archiveRows,gateRows,refreshRows,chromeDownloads,diagnosticId:diagnostic.id}));
} catch(error) {
  throw Error(error.message+' '+JSON.stringify({relayEvents:relayEvents.slice(-30),browserErrors,chromeDownloads,calls:calls.slice(-30).map(({key,...row})=>row)}),{cause:error});
} finally {
  if(socket){try{await send('Browser.close')}catch{}socket.close()}
  if(proc&&proc.exitCode===null){try{execFileSync('taskkill',['/PID',String(proc.pid),'/T','/F'],{stdio:'ignore'})}catch{}}
  for(const host of sessions.values()){host.child.stdin.end();if(host.child.exitCode===null)host.child.kill()}
  if(server){server.closeAllConnections();await new Promise(ok=>server.close(ok))}
  try { await rm(scratch,{recursive:true,force:true,maxRetries:16,retryDelay:200}); }
  catch(error) { console.error('QA scratch cleanup deferred: '+error.code); }
}
