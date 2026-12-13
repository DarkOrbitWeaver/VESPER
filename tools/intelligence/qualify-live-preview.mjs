// Read-only, logged-out public preview interaction probe. No extension installation,
// native host, downloaded media, credentials or access-challenge interaction.
// Uses a single explicitly identified publisher video, not arbitrary recommendations.
import {readFile,writeFile,mkdtemp,rm} from 'node:fs/promises';
import {join} from 'node:path';
import {spawn} from 'node:child_process';
import {once} from 'node:events';
const [chrome,root,sandbox,output]=process.argv.slice(2);
if(!chrome||!root||!sandbox||!output)throw Error('Specify Chrome, experimental root, owned sandbox, output');
const expected='ujBi9Ba8hqs';
const search='https://www.youtube.com/results?search_query=NASA+Dynamic+Earth+ujBi9Ba8hqs';
const publisher='https://www.youtube.com/watch?v='+expected;
const profile=await mkdtemp(join(sandbox,'public-preview-chrome-'));
const report={format:'vesper.live-preview-probe/1',scope:'normal logged-out public search page, isolated content scripts, mock extension message transport, no native host or acquisition',publisher,search,status:'not-run',receivedBytes:0,maxObservedBytes:24*1024*1024};
const sleep=ms=>new Promise(r=>setTimeout(r,ms));
let proc,ws,session,target,serial=0,context,stopReason,timer;
const pending=new Map();
function send(method,params={},id=session){return new Promise((resolve,reject)=>{
 const call=++serial, timeout=setTimeout(()=>{pending.delete(call);reject(Error('CDP deadline: '+method));},6000);
 pending.set(call,{resolve,reject,timeout});ws.send(JSON.stringify({id:call,method,params,...(id?{sessionId:id}:{})}));
});}
function stop(reason){if(stopReason)return;stopReason=reason;if(target&&ws?.readyState===1)void send('Target.closeTarget',{targetId:target},null).catch(()=>{});}
async function until(fn,ms){const end=Date.now()+ms;while(Date.now()<end&&!stopReason){try{const v=await fn();if(v)return v;}catch{}await sleep(100);}return null;}
async function ev(expression,isolated=true){const r=await send('Runtime.evaluate',{expression,returnByValue:true,awaitPromise:true,...(isolated&&context?{contextId:context}:{})});if(r.exceptionDetails)throw Error('evaluation failed');return r.result?.value;}
const move=(x,y)=>send('Input.dispatchMouseEvent',{type:'mouseMoved',x,y});
async function click(x,y){await send('Input.dispatchMouseEvent',{type:'mousePressed',x,y,button:'left',clickCount:1});await send('Input.dispatchMouseEvent',{type:'mouseReleased',x,y,button:'left',clickCount:1});}
try {
 proc=spawn(chrome,['--headless=new','--no-first-run','--no-default-browser-check','--disable-background-networking','--disable-component-update','--disable-sync','--disable-default-apps','--disable-extensions','--mute-audio','--window-size=1280,900','--user-data-dir='+profile,'--remote-debugging-port=0','about:blank'],{stdio:'ignore',windowsHide:true});
 const endpoint=await until(async()=>(await readFile(join(profile,'DevToolsActivePort'),'utf8')).trim(),15000);if(!endpoint)throw Error('debug endpoint unavailable');
 const [port,path]=endpoint.split(/\r?\n/);
 ws=new WebSocket('ws://127.0.0.1:'+port+path);
 await new Promise((ok,fail)=>{ws.addEventListener('open',ok,{once:true});ws.addEventListener('error',fail,{once:true});});
 ws.addEventListener('message',e=>{const m=JSON.parse(e.data);if(m.id){const p=pending.get(m.id);if(p){pending.delete(m.id);clearTimeout(p.timeout);m.error?p.reject(Error('CDP failed')):p.resolve(m.result||{});}return;}if(m.method==='Network.dataReceived'&&m.sessionId===session){report.receivedBytes+=Math.max(Number(m.params.dataLength)||0,Number(m.params.encodedDataLength)||0);if(report.receivedBytes>report.maxObservedBytes)stop('observed-byte-limit');}});
 report.browser=(await send('Browser.getVersion',{},null)).product;
 target=(await send('Target.createTarget',{url:'about:blank'},null)).targetId;
 session=(await send('Target.attachToTarget',{targetId:target,flatten:true},null)).sessionId;
 await send('Page.enable');await send('Runtime.enable');await send('Network.enable');
 await send('Browser.setDownloadBehavior',{behavior:'deny'},null);
 timer=setTimeout(()=>stop('wall-time-limit'),32000);
 const nav=await send('Page.navigate',{url:search});if(nav.errorText)throw Error('public navigation failed');
 const targetBoxExpression='(()=>{if(location.hostname!=="www.youtube.com")return null;const hits=[...document.querySelectorAll("a[href]")].filter(a=>{try{const u=new URL(a.href);return u.origin===location.origin&&u.pathname==="/watch"&&u.searchParams.get("v")==='+JSON.stringify(expected)+'}catch{return false}});const boxes=hits.map(a=>{const r=a.getBoundingClientRect();return {x:r.left+r.width/2,y:r.top+r.height/2,w:r.width,h:r.height}}).filter(b=>b.w>=200&&b.h>=100&&b.x>0&&b.y>0&&b.x<innerWidth&&b.y<innerHeight);return boxes[0]||null;})()';
 const box=await until(()=>ev(targetBoxExpression,false),12000);
 report.targetVisible=!!box;
 if(!box){
   report.status=stopReason||'target-not-visible-or-access-challenge';
 }else{
   const frame=(await send('Page.getFrameTree')).frameTree.frame.id;
   context=(await send('Page.createIsolatedWorld',{frameId:frame,worldName:'vesper-public-preview-qa'})).executionContextId;
   const atlas='data:image/png;base64,'+(await readFile(join(root,'extension','icons','vesper-companion-atlas.png'))).toString('base64');
   await ev('window.__requests=[];Object.defineProperty(window.chrome,"runtime",{configurable:true,value:{id:"isolated-preview-qa",getURL:()=>'+JSON.stringify(atlas)+',sendMessage:async m=>{if(m.type==="media-options"&&!m.prefetch){let id=null;try{id=new URL(m.pageUrl).searchParams.get("v")}catch{}window.__requests.push({id,hasPlayerUrl:!!m.playerUrl,generation:m.generation,hasFacts:!!m.playerFacts,hasFragments:!!m.fragmentUrls});}return m.type==="media-options"?{ok:false,code:"protected"}:{ok:true}},onMessage:{addListener(){}}}});Object.defineProperty(window.chrome,"storage",{configurable:true,value:{local:{get:async()=>({vesperPauseMigrated:true,vesperPaused:false,vesperHiddenButterflyHosts:[]})},sync:{get:async defaults=>({...defaults,motion:"still"})},onChanged:{addListener(){},removeListener(){}}}});true');
   const modules=['theme','player-source','vesper-companion','vesper-intelligence','vesper-model','vesper-inference','vesper-control-evidence','vesper-evidence-graph','browser-preferences','browser-body','content'];
   for(const module of modules){let source=await readFile(join(root,'extension',module+'.js'),'utf8');if(module==='content'){
     if(!/\}\)\(\);\s*$/.test(source))throw Error('content closure changed');
     source=source.replace(/\}\)\(\);\s*$/,'window.__previewProbe=()=>({id:VesperPlayerSource.identity(activePreview?.page||"")||null,linked:!!activePreview?.watchLink,missing:!!(video&&previewMissing()),videoConnected:!!video?.isConnected,videoCount:document.querySelectorAll("video").length,panel:!!panelMedia,panelId:VesperPlayerSource.identity(panelMedia?.pageUrl||"")||null,button:button?{hidden:button.hidden,disabled:button.disabled,shown:button.classList.contains("show"),x:button.getBoundingClientRect().left+22,y:button.getBoundingClientRect().top+22}:null});\n})();');
   }await ev(source+'\n;true');}
   await sleep(100);
   await move(Math.round(box.x),Math.round(box.y));
   const probe=()=>ev('window.__previewProbe?.()');
   const expectedIdentity='youtube:'+expected;
   const redact=p=>p?{...p,id:p.id===expectedIdentity?expectedIdentity:p.id?'other':null,panelId:p.panelId===expectedIdentity?expectedIdentity:p.panelId?'other':null}:p;
   let last=null;
   const active=await until(async()=>{last=await probe();return last?.id===expectedIdentity&&last.linked&&last.button?.shown&&!last.button.hidden&&!last.button.disabled?last:null;},7000);
   report.before=redact(active||last);
   if(!active){report.status=stopReason||'exact-preview-not-established';}
   else{
     await move(active.button.x,active.button.y);await sleep(220);
     const after=await probe();report.after=redact(after);
     if(after?.id===expectedIdentity&&after.linked&&after.button?.shown&&!after.button.hidden&&!after.button.disabled){
       await click(after.button.x,after.button.y);await sleep(200);
       report.final=redact(await probe());
       report.requests=(await ev('window.__requests.slice(0,4)')).map(m=>({...m,id:m.id===expected?expected:m.id?'other':null}));
       const m=report.requests.at(-1),exact=report.final.panelId===expectedIdentity&&m?.id===expected;
       report.status=!exact?'picker-identity-not-verified':after.missing&&!m.hasPlayerUrl&&m.generation===0&&!m.hasFacts&&!m.hasFragments?'live-vanished-preview-picker-verified':'live-picker-opened-preview-still-active-or-incomplete';
     }else report.status='preview-interaction-not-held';
   }
 }
}catch(e){report.status=stopReason||'probe-error';report.error=e.message;}
finally{
 clearTimeout(timer);
 try{if(ws?.readyState===1){await send('Browser.close',{},null).catch(()=>{});ws.close();}}catch{}
 if(proc&&proc.exitCode===null){proc.kill();await Promise.race([once(proc,'exit').catch(()=>{}),sleep(2000)]);}
 try{await rm(profile,{recursive:true,force:true,maxRetries:6,retryDelay:250});}catch(e){report.cleanupError=e.message;}
 if(stopReason)report.stopReason=stopReason;
 await writeFile(output,JSON.stringify(report,null,2)+'\n',{flag:'wx'});
 console.log(JSON.stringify(report));
}