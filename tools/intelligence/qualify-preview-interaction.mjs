// Offline Chromium interaction qualification. Real DOM, media decode, pointer input and
// production content script; native host responses are stubbed. No public site traffic.
// Usage: node qualify-preview-interaction.mjs <chrome> <source-root> <owned-sandbox> <output>
import { readFile, writeFile, mkdtemp, rm } from 'node:fs/promises';
import { join } from 'node:path';
import { spawn } from 'node:child_process';
import { once } from 'node:events';
const [chrome, sourceRoot, sandbox, output] = process.argv.slice(2);
if (!chrome || !sourceRoot || !sandbox || !output) throw Error('missing explicit paths');
const profile = await mkdtemp(join(sandbox, 'preview-chrome-'));
const modules = ['theme','player-source','vesper-companion','vesper-intelligence','vesper-model','vesper-inference',
  'vesper-control-evidence','vesper-evidence-graph','browser-preferences','browser-body','content'];
const code = await Promise.all(modules.map(name => readFile(join(sourceRoot,'extension',name+'.js'),'utf8')));
const last = code.length-1;
if (!/\}\)\(\);\s*$/.test(code[last])) throw Error('unexpected content script closure');
code[last] = code[last].replace(/\}\)\(\);\s*$/, 'window.__previewProbe = () => ({page:activePreview?.page||null, linked:!!activePreview?.watchLink, card:activePreview?.card?.id||null, playerConnected:!!video?.isConnected, panel:!!panelMedia, panelPage:panelMedia?.pageUrl||null, button:button?{hidden:button.hidden,disabled:button.disabled,shown:button.classList.contains("show"),x:button.getBoundingClientRect().left+22,y:button.getBoundingClientRect().top+22}:null, videoCount:document.querySelectorAll("video").length});\n})();');
const clip = (await readFile(join(sourceRoot,'tests','Vesper.Tests','Fixtures','Media','muxed.webm'))).toString('base64');
const atlas = 'data:image/png;base64,'+(await readFile(join(sourceRoot,'extension','icons','vesper-companion-atlas.png'))).toString('base64');
const A='https://www.youtube.com/watch?v=abcdefghijk', B='https://www.youtube.com/watch?v=ZYXWVUTSRQP';
const html='<!doctype html><meta charset=utf-8><style>body{margin:0;height:2200px;background:#171a1d;color:white} article{position:absolute;top:110px;width:360px;height:252px;background:#242a30}#a{left:90px}#b{left:550px}.stage{height:203px;position:relative;background:#38424b}.stage a,video{display:block;position:absolute;inset:0;width:100%;height:100%;object-fit:contain}a{color:white}</style>'+
  '<article id=a><div class=stage></div><a class=title href="'+A+'">Program A</a></article>'+
  '<article id=b><div class=stage></div><a class=title href="'+B+'">Program B</a></article>'+
  '<script>window.events=[];const clip="data:video/webm;base64,'+clip+'";'+
  'for(const card of document.querySelectorAll("article")){const stage=card.querySelector(".stage");let timer;'+
  'const stop=()=>{clearTimeout(timer);const old=stage.querySelector(".temp");if(old){old.querySelector("video").pause();old.remove();events.push(["removed",card.id,performance.now()]);}};'+
  'const start=()=>{if(stage.querySelector("video"))return;const link=document.createElement("a");link.className="temp";link.href=card.querySelector(".title").href;'+
  'const v=document.createElement("video");v.muted=true;v.autoplay=true;v.loop=true;v.src=clip;link.append(v);stage.append(link);v.play().catch(()=>{});events.push(["created",card.id,performance.now()]);};'+
  'card.forcePreview=start;stage.addEventListener("mouseenter",()=>{timer=setTimeout(start,120);});stage.addEventListener("mouseleave",stop);}</script>';
const sleep=ms=>new Promise(r=>setTimeout(r,ms));
const pending=new Map(), errors=[], report={sourceRoot,browser:null,scope:'offline synthetic card structures, real Chromium interaction, native host stubbed',cases:[]};
let proc,ws,serial=0,session;
function send(method,params={},sessionId=session){return new Promise((resolve,reject)=>{
  const id=++serial,t=setTimeout(()=>{pending.delete(id);reject(Error(method+' timed out'));},6000);
  pending.set(id,{resolve,reject,t});ws.send(JSON.stringify({id,method,params,...(sessionId?{sessionId}:{})}));
});}
async function until(fn,timeout=3500){const end=Date.now()+timeout;let last;while(Date.now()<end){try{last=await fn();if(last)return last;}catch(e){last=e.message;}await sleep(35);}throw Error('deadline: '+JSON.stringify(last));}
async function ev(expression){const r=await send('Runtime.evaluate',{expression,returnByValue:true,awaitPromise:true});if(r.exceptionDetails)throw Error(r.exceptionDetails.exception?.description||r.exceptionDetails.text);return r.result?.value;}
const move=(x,y)=>send('Input.dispatchMouseEvent',{type:'mouseMoved',x,y});
async function click(x,y){await send('Input.dispatchMouseEvent',{type:'mousePressed',x,y,button:'left',clickCount:1});await send('Input.dispatchMouseEvent',{type:'mouseReleased',x,y,button:'left',clickCount:1});}
const probe=()=>ev('window.__previewProbe?.()');
async function setup(path='/'){
  await move(1000,600);
  await send('Page.navigate',{url:'https://www.youtube.com'+path});
  await until(()=>ev('document.readyState==="complete" && !!document.querySelector("#a")'));
  await ev('window.__messages=[];Object.defineProperty(window.chrome,"runtime",{configurable:true,value:{id:"offline-preview-fixture",getURL:()=>'+JSON.stringify(atlas)+',sendMessage:async m=>{window.__messages.push(m);return m.type==="media-options"?{ok:false,code:"protected"}:{ok:true}},onMessage:{addListener(){}}}});Object.defineProperty(window.chrome,"storage",{configurable:true,value:{local:{get:async()=>({vesperPauseMigrated:true,vesperPaused:false,vesperHiddenButterflyHosts:[]})},sync:{get:async defaults=>({...defaults,motion:"still"})},onChanged:{addListener(){},removeListener(){}}}});true');
  for(const src of code) await ev(src+'\n;true');
  await sleep(70);
}
async function activate(){
  await move(240,190);
  return until(async()=>{const p=await probe();const ready=await ev('document.querySelector("#a video")?.readyState>=1');return ready&&p?.button?.shown&&!p.button.hidden&&!p.button.disabled?p:null;});
}
async function leaveToButterfly(p){
  await move(p.button.x,p.button.y);
  await sleep(180);
  return probe();
}
async function record(name,fn){
  try {const data=await fn();report.cases.push({name,...data});}
  catch(e){report.cases.push({name,pass:false,error:e.message,state:await probe().catch(()=>null)});}
}
try {
  proc=spawn(chrome,['--headless=new','--no-first-run','--no-default-browser-check','--disable-background-networking',
    '--disable-component-update','--disable-sync','--disable-default-apps','--mute-audio','--autoplay-policy=no-user-gesture-required',
    '--host-resolver-rules=MAP * ~NOTFOUND','--window-size=1120,800','--user-data-dir='+profile,'--remote-debugging-port=0','about:blank'],
    {stdio:'ignore',windowsHide:true});
  const [port,path]=(await until(async()=>(await readFile(join(profile,'DevToolsActivePort'),'utf8')).trim(),15000)).split(/\r?\n/);
  ws=new WebSocket('ws://127.0.0.1:'+port+path);
  await new Promise((ok,fail)=>{ws.addEventListener('open',ok,{once:true});ws.addEventListener('error',fail,{once:true});});
  ws.addEventListener('message',e=>{
    const m=JSON.parse(e.data);
    if(m.id){const p=pending.get(m.id);if(p){pending.delete(m.id);clearTimeout(p.t);m.error?p.reject(Error(m.error.message)):p.resolve(m.result||{});}return;}
    if(m.method==='Fetch.requestPaused'){
      const {requestId,request,resourceType}=m.params;
      if(resourceType==='Document' && /^https:\/\/www\.youtube\.com\/(?:results\?[^#]*)?$/.test(request.url)){
        void send('Fetch.fulfillRequest',{requestId,responseCode:200,responseHeaders:[{name:'Content-Type',value:'text/html; charset=utf-8'}],body:Buffer.from(html).toString('base64')},m.sessionId).catch(e=>errors.push(e.message));
      }else void send('Fetch.failRequest',{requestId,errorReason:'BlockedByClient'},m.sessionId).catch(e=>errors.push(e.message));
    }else if(m.method==='Runtime.exceptionThrown'){errors.push(m.params.exceptionDetails.exception?.description||m.params.exceptionDetails.text);}
  });
  report.browser=(await send('Browser.getVersion',{},null)).product;
  const target=(await send('Target.createTarget',{url:'about:blank'},null)).targetId;
  session=(await send('Target.attachToTarget',{targetId:target,flatten:true},null)).sessionId;
  await send('Page.enable');await send('Runtime.enable');await send('Fetch.enable',{patterns:[{urlPattern:'*'}]});
  for(const path of ['/','/results?search_query=fixture']){
    await record('stationary cursor then real pointer-to-butterfly '+path,async()=>{
      await setup(path);const before=await activate();const after=await leaveToButterfly(before);
      if(after?.button?.shown&&!after.button.hidden&&!after.button.disabled)await click(after.button.x,after.button.y);
      await sleep(150);const final=await probe();const options=await ev('window.__messages.filter(m=>m.type==="media-options"&&!m.prefetch).at(-1)||null');
      return {pass:!!(before.linked&&after.linked&&after.videoCount===0&&final.panel&&options?.pageUrl===A&&options.playerUrl===''&&options.generation===0&&!options.playerFacts&&!options.fragmentUrls),before,after,final,options:options?{pageUrl:options.pageUrl,playerUrl:options.playerUrl,generation:options.generation,hasFacts:!!options.playerFacts,hasFragments:!!options.fragmentUrls}:null,events:await ev('events')};
    });
  }
  await record('recycled card with old and new links closes exact picker',async()=>{
    await setup();const before=await activate(),after=await leaveToButterfly(before);
    if(!after?.button?.shown||after.button.hidden)return {pass:false,before,after};
    await click(after.button.x,after.button.y);await sleep(100);const opened=await probe();
    await ev('const competing=document.createElement("a");competing.href='+JSON.stringify(B)+';competing.textContent="new identity";document.querySelector("#a").append(competing);true');
    await sleep(300);const final=await probe();return {pass:opened.panel&&!final.panel,opened,final};
  });
  await record('pointer crossing to adjacent card revokes the old lease',async()=>{
    await setup();const before=await activate(),after=await leaveToButterfly(before);
    await move(700,190);await sleep(55);const transition=await probe();
    await sleep(300);const final=await probe();return {pass:after.linked&&transition.page!==A&&final.page===B&&final.linked,after,transition,final};
  });
  await record('scroll away does not leave a detached clickable perch',async()=>{
    await setup();const before=await activate(),after=await leaveToButterfly(before);
    await ev('window.scrollTo(0,1100);true');await sleep(200);const final=await probe();
    return {pass:after.linked&&!final.linked&&(!final.button||final.button.hidden||final.button.disabled),after,final};
  });
  await record('far pointer expires within bounded grace',async()=>{
    await setup();const before=await activate();await move(1040,450);await sleep(90);const during=await probe();
    await sleep(650);const final=await probe();return {pass:before.linked&&during.linked&&!final.linked&&(!final.button||final.button.hidden||final.button.disabled),during,final};
  });

  await record('two simultaneous previews retain the explicitly hovered card',async()=>{
    await setup();const before=await activate();
    await ev('document.querySelector("#b").forcePreview();true');await sleep(150);
    const both=await probe();const after=await leaveToButterfly(both);
    if(after?.button?.shown&&!after.button.hidden&&!after.button.disabled)await click(after.button.x,after.button.y);
    await sleep(120);const final=await probe();
    return {pass:before.linked&&both.videoCount===2&&after.videoCount===1&&final.panelPage===A,before,both,after,final};
  });
  await record('dismissed picker releases a vanished preview',async()=>{
    await setup();const before=await activate(),after=await leaveToButterfly(before);
    if(!after?.button?.shown||after.button.hidden)return {pass:false,before,after};
    await click(after.button.x,after.button.y);await sleep(100);const opened=await probe();
    await move(1040,450);await click(1040,450);await sleep(750);const final=await probe();
    return {pass:opened.panel&&!final.panel&&!final.linked&&(!final.button||final.button.hidden||final.button.disabled),opened,final};
  });
  await record('held perch follows its card during a small scroll',async()=>{
    await setup();const before=await activate(),after=await leaveToButterfly(before);
    await move(1040,450);await sleep(50);const prior=await probe();
    await ev('window.scrollTo(0,25);true');await sleep(120);const final=await probe();
    return {pass:after.linked&&prior.button&&final.linked&&final.button&&Math.abs(final.button.y-prior.button.y+25)<3,after,prior,final};
  });
} catch(e){report.fatal=e.stack||e.message;}
finally {
  report.runtimeErrors=errors;
  report.pass=!report.fatal&&!errors.length&&report.cases.length===9&&report.cases.every(c=>c.pass);
  if(process.argv.includes('--strict')&&!report.pass)process.exitCode=1;
  try{if(ws?.readyState===1){await send('Browser.close',{},null).catch(()=>{});ws.close();}}catch{}
  if(proc&&proc.exitCode===null){proc.kill();await Promise.race([once(proc,'exit').catch(()=>{}),sleep(2000)]);}
  try{await rm(profile,{recursive:true,force:true,maxRetries:4,retryDelay:300});}catch(e){report.cleanupError=e.message;}
  await writeFile(output,JSON.stringify(report,null,2));
  console.log(JSON.stringify({browser:report.browser,cases:report.cases.map(c=>({name:c.name,pass:c.pass,error:c.error})),fatal:report.fatal,runtimeErrors:errors.slice(0,6),cleanupError:report.cleanupError}));
}
