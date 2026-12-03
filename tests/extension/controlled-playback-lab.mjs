// Real Chromium, local HTTP only. No external account, no DRM, no browser profile reuse.
// Run: node tests/extension/controlled-playback-lab.mjs
// CHROME_BIN can specify Chrome for Testing; CHROME_NO_SANDBOX=1 is for isolated CI only.
import assert from 'node:assert/strict';
import { createServer } from 'node:http';
import { createHash } from 'node:crypto';
import { mkdtemp, writeFile, readFile, rm, mkdir, copyFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { join, resolve, dirname } from 'node:path';
import { fileURLToPath } from 'node:url';
import { spawn } from 'node:child_process';
import { once } from 'node:events';
import { setTimeout as sleep } from 'node:timers/promises';
const root=process.env.VESPER_ACQUISITION_ROOT || resolve(dirname(fileURLToPath(import.meta.url)), '../..');
// Two original one-second VP8 clips, 32x32, 10 fps.
const red=Buffer.from('GkXfo59ChoEBQveBAULygQRC84EIQoKEd2VibUKHgQJChYECGFOAZwEAAAAAAALREU2bdLpNu4tTq4QVSalmU6yBoU27i1OrhBZUrmtTrIHWTbuMU6uEElTDZ1OsggEjTbuMU6uEHFO7a1OsggK77AEAAAAAAABZAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAVSalmsCrXsYMPQkBNgIxMYXZmNjEuNy4xMDNXQYxMYXZmNjEuNy4xMDNEiYhAj0AAAAAAABZUrmvIrgEAAAAAAAA/14EBc8WImTfcVV3c1mucgQAitZyDdW5kiIEAhoVWX1ZQOIOBASPjg4QF9eEA4JCwgSC6gSCagQJVsIRVuYEBElTDZ/tzc59jwIBnyJlFo4dFTkNPREVSRIeMTGF2ZjYxLjcuMTAzc3PWY8CLY8WImTfcVV3c1mtnyKFFo4dFTkNPREVSRIeUTGF2YzYxLjE5LjEwMSBsaWJ2cHhnyKFFo4hEVVJBVElPTkSHkzAwOjAwOjAxLjAwMDAwMDAwMAAfQ7Z1QRLngQCjvoEAAIAQAwCdASogACAAAEcIhYWIhYSIAgICdaoD+AP6AghZDL0A/v1u8//jmTcwxP+Obf/xYTwOKMj/8VEAo5WBAGQAsQEAARAQABgAGFgv9AAIcACjlYEAyACxAQABEBAAGAAYWC/0AAhwAKOVgQEsALEBAAEQEAAYABhYL/QACHAAo5WBAZAAsQEAARAQABgAGFgv9AAIcACjlYEB9ACxAQABEBAAGAAYWC/0AAhwAKOVgQJYALEBAAEQEAAYABhYL/QACHAAo5WBArwAsQEAARAQFGAAYWC/0AAhwACjlYEDIACxAQABEBAAGAAYWC/0AAhwAKOVgQOEALEBAAEQEAAYABhYL/QACHAAHFO7a5G7j7OBALeK94EB8YIBo/CBAw==','base64');
const blue=Buffer.from('GkXfo59ChoEBQveBAULygQRC84EIQoKEd2VibUKHgQJChYECGFOAZwEAAAAAAALQEU2bdLpNu4tTq4QVSalmU6yBoU27i1OrhBZUrmtTrIHWTbuMU6uEElTDZ1OsggEjTbuMU6uEHFO7a1OsggK67AEAAAAAAABZAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAVSalmsCrXsYMPQkBNgIxMYXZmNjEuNy4xMDNXQYxMYXZmNjEuNy4xMDNEiYhAj0AAAAAAABZUrmvIrgEAAAAAAAA/14EBc8WIDqnmBMnUJFScgQAitZyDdW5kiIEAhoVWX1ZQOIOBASPjg4QF9eEA4JCwgSC6gSCagQJVsIRVuYEBElTDZ/tzc59jwIBnyJlFo4dFTkNPREVSRIeMTGF2ZjYxLjcuMTAzc3PWY8CLY8WIDqnmBMnUJFRnyKFFo4dFTkNPREVSRIeUTGF2YzYxLjE5LjEwMSBsaWJ2cHhnyKFFo4hEVVJBVElPTkSHkzAwOjAwOjAxLjAwMDAwMDAwMAAfQ7Z1QRHngQCjvYEAAIDQAgCdASogACAAAEcIhYWIhYSIAgICdaoD+AIIIQg9AP7/TRL//FhX8WFfxYV/8WFf/PzO7cX85gCjlYEAZACxAQABEBAAGAAYWC/0AAhwAKOVgQDIALEBAAEQEAAYABhYL/QACHAAo5WBASwAsQEAARAQABgAGFgv9AAIcACjlYEBkACxAQABEBAAGAAYWC/0AAhwAKOVgQH0ALEBAAEQEAAYABhYL/QACHAAo5WBAlgAsQEAARAQABgAGFgv9AAIcACjlYECvACxAQABEBAUYABhYL/QACHAAKOVgQMgALEBAAEQEAAYABhYL/QACHAAo5WBA4QAsQEAARAQABgAGFgv9AAIcAAcU7trkbuPs4EAt4r3gQHxggGj8IED','base64');
const sha=b=>createHash('sha256').update(b).digest('hex');
const events=[];
const worker="const red=Uint8Array.from(atob("+JSON.stringify(red.toString('base64'))+"),c=>c.charCodeAt(0));\n"+
"self.addEventListener('install',e=>e.waitUntil(self.skipWaiting()));\n"+
"self.addEventListener('activate',e=>e.waitUntil(self.clients.claim()));\n"+
"self.addEventListener('fetch',e=>{if(new URL(e.request.url).pathname!=='/opaque-media')return;\n"+
"if(e.request.destination==='video')e.respondWith(new Response(red,{headers:{'Content-Type':'video/webm','Content-Length':String(red.length)}}));});";
const page='<!doctype html><meta charset="utf-8"><title>VESPER local identity fixture</title><body><script>'+
  "(async()=>{"+
  "await navigator.serviceWorker.register('/sw.js'); await navigator.serviceWorker.ready;"+
  "if(!navigator.serviceWorker.controller){location.reload();return;}"+
  "const v=document.createElement('video');v.muted=true;v.preload='auto';document.body.append(v);"+
  "const loaded=new Promise((ok,no)=>{v.addEventListener('canplaythrough',ok,{once:true});v.addEventListener('error',()=>no(new Error('video error '+v.error?.message)),{once:true});});"+
  "v.src='/opaque-media';await loaded;await v.play();v.pause();"+
  "const c=document.createElement('canvas');c.width=c.height=32;const ctx=c.getContext('2d');ctx.drawImage(v,0,0);"+
  "const pixel=[...ctx.getImageData(16,16,1,1).data];"+
  "const response=await fetch(v.currentSrc);const body=await response.arrayBuffer();"+
  "const digest=[...new Uint8Array(await crypto.subtle.digest('SHA-256',body))].map(x=>x.toString(16).padStart(2,'0')).join('');"+
  "window.result={controller:!!navigator.serviceWorker.controller,readyState:v.readyState,duration:v.duration,height:v.videoHeight,currentSrc:v.currentSrc,pixel,fetchDigest:digest};"+
  "})().catch(e=>window.result={error:String(e)});</script></body>";
const server=createServer((req,res)=>{
  const path=new URL(req.url,'http://localhost').pathname;
  if(path==='/signal'){events.push('media-element');res.writeHead(204);return res.end();}
  if(path==='/sw.js'){res.writeHead(200,{'Content-Type':'application/javascript','Cache-Control':'no-store'});return res.end(worker);}
  if(path==='/opaque-media'){events.push('network-media');res.writeHead(200,{'Content-Type':'video/webm','Content-Length':blue.length});return res.end(blue);}
  if(path==='/'){res.writeHead(200,{'Content-Type':'text/html','Cache-Control':'no-store'});return res.end(page);}
  res.writeHead(404);res.end();
});
server.listen(0,'127.0.0.1');await once(server,'listening');
const address='http://127.0.0.1:'+server.address().port;
const temp=await mkdtemp(join(tmpdir(),'vesper-controlled-'));let child,ws,browser;
try{
  const ext=join(temp,'extension');await mkdir(ext);
  await copyFile(join(root,'extension','media-watch.js'),join(ext,'media-watch.js'));
  await copyFile(join(root,'extension','browser-preferences.js'),join(ext,'browser-preferences.js'));
  await writeFile(join(ext,'manifest.json'),JSON.stringify({manifest_version:3,name:'VESPER controlled lab',version:'1.0',permissions:['storage'],host_permissions:['http://127.0.0.1/*'],background:{service_worker:'worker.js'},content_scripts:[{matches:['http://127.0.0.1/*'],js:['browser-preferences.js','media-watch.js'],run_at:'document_start',all_frames:true}]}));
  await writeFile(join(ext,'worker.js'),"chrome.storage.local.set({vesperPauseMigrated:true,vesperPaused:false});chrome.runtime.onMessage.addListener((m,s)=>{if(m.type==='media-element'&&m.watching)fetch("+JSON.stringify(address+'/signal')+").catch(()=>{});});");
  const chrome=process.env.CHROME_BIN || (process.platform==='win32'? 'C:\\Program Files\\Google\\Chrome\\Application\\chrome.exe':'chromium');
  child=spawn(chrome,['--headless=new','--remote-debugging-port=0','--user-data-dir='+join(temp,'profile'),'--enable-unsafe-extension-debugging','--no-first-run','--no-default-browser-check','--autoplay-policy=no-user-gesture-required',...(process.env.CHROME_NO_SANDBOX==='1'?['--no-sandbox']:[]),'about:blank'],{stdio:'ignore',windowsHide:true});
  let launchError;child.on('error',e=>launchError=e);
  const deadline=Date.now()+30000;let port,browserPath;
  while(Date.now()<deadline&&!port){if(launchError)throw launchError;if(child.exitCode!==null)throw Error('Chromium exited '+child.exitCode);try{const lines=(await readFile(join(temp,'profile','DevToolsActivePort'),'utf8')).trim().split(/\r?\n/);port=Number(lines[0]);browserPath=lines[1];}catch{await sleep(100);}}
  assert(port,'Chromium DevTools startup timeout');
  function connect(address) {
    const socket=new WebSocket(address);let id=0;const pending=new Map();
    socket.addEventListener('message',e=>{const m=JSON.parse(e.data);const p=pending.get(m.id);if(p){pending.delete(m.id);m.error?p.reject(Error(JSON.stringify(m.error))):p.resolve(m.result);}});
    const send=(method,params={})=>new Promise((resolve,reject)=>{const n=++id;const timer=setTimeout(()=>{pending.delete(n);reject(Error('CDP timeout '+method));},5000);pending.set(n,{resolve:v=>{clearTimeout(timer);resolve(v);},reject:e=>{clearTimeout(timer);reject(e);}});socket.send(JSON.stringify({id:n,method,params}));});
    return new Promise((ok,no)=>{socket.onopen=()=>ok({socket,send});socket.onerror=no;});
  }
  browser=await connect('ws://127.0.0.1:'+port+browserPath);
  await browser.send('Extensions.loadUnpacked',{path:ext});
  const targets=await (await fetch('http://127.0.0.1:'+port+'/json/list')).json();
  const target=targets.find(x=>x.type==='page');assert(target);
  const tab=await connect(target.webSocketDebuggerUrl);ws=tab.socket;const cdp=tab.send;
  const navigation=await cdp('Page.navigate',{url:address+'/'});
  assert(!navigation.errorText,'Chromium navigation failed: '+navigation.errorText);
  let result;const end=Date.now()+20000;
  while(Date.now()<end){try{result=(await cdp('Runtime.evaluate',{expression:'window.result',returnByValue:true})).result.value;}catch{}if(result)break;await sleep(100);}
  assert(result,'No playback result');assert(!result.error,result.error);assert.equal(result.controller,true);
  assert(result.readyState>=3);assert.equal(result.duration,1);assert.equal(result.height,32);assert.equal(result.currentSrc,address+'/opaque-media');
  assert(result.pixel[0]>200&&result.pixel[2]<40,'Actual video frame is not red: '+result.pixel);
  assert.equal(result.fetchDigest,sha(blue));assert.notEqual(result.fetchDigest,sha(red));
  const native=Buffer.from(await (await fetch(result.currentSrc)).arrayBuffer());assert.equal(sha(native),sha(blue));
  const hintDeadline=Date.now()+5000;while(!events.includes('media-element')&&Date.now()<hintDeadline)await sleep(50);
  assert.equal(events.filter(e=>e==='media-element').length,1,'Expected one trusted document-start hint');
  console.log(JSON.stringify({pass:true, ...result, redDigest:sha(red), nativeDigest:sha(native), events},null,2));
}finally{
  ws?.close();if(browser){try{await browser.send('Browser.close')}catch{}browser.socket.close();}
  if(child&&child.exitCode===null){child.kill();await Promise.race([once(child,'exit'),sleep(2000)]);}
  server.closeAllConnections();await new Promise(ok=>server.close(ok));await rm(temp,{recursive:true,force:true,maxRetries:5,retryDelay:100}).catch(()=>{});
}
