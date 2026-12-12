// Real Chromium geometry/interaction fixture for a pointer-inert iframe
// with a parent-owned full-size playback overlay. No remote media or native host.
import assert from 'node:assert/strict';
import {spawn} from 'node:child_process';
import {createServer} from 'node:http';
import {readFile,mkdtemp,rm} from 'node:fs/promises';
import {tmpdir} from 'node:os';
import {join,resolve,dirname} from 'node:path';
import {fileURLToPath} from 'node:url';
const root=resolve(dirname(fileURLToPath(import.meta.url)),'../..');
const chrome=process.env.CHROME_PATH;
assert(chrome,'Set CHROME_PATH to Chromium/Chrome.');
const delay=ms=>new Promise(r=>setTimeout(r,ms));
async function until(fn,limit=10000){const end=Date.now()+limit;while(Date.now()<end){try{const v=await fn();if(v)return v;}catch{}await delay(50);}throw Error('Fixture deadline');}
const profile=await mkdtemp(join(tmpdir(),'vesper-embedded-qa-'));
const module=await readFile(join(root,'extension/embedded-companion.js'));
const atlas=await readFile(join(root,'extension/icons/vesper-companion-atlas.png'));
const page=`<!doctype html><meta charset="utf-8"><style>
body{margin:0;background:#111;color:white}#frame{position:absolute;top:120px;left:80px;width:720px;height:405px;overflow:hidden}
#frame iframe{width:100%;height:100%;border:0}#play{position:absolute;inset:0;width:100%;height:100%;opacity:.1}
</style><div id="frame"><div id="inert" style="pointer-events:none;width:100%;height:100%"><iframe src="https://player.vimeo.com/video/123456" srcdoc="&lt;body&gt;Video fixture&lt;/body&gt;"></iframe></div><button id="play">Play</button></div>
<script src="/module.js"></script><script>
window.__calls=[];window.__plays=0;window.__hidden=false;
Object.assign(window.chrome,{runtime:{getURL:()=>'/atlas.png'},storage:{onChanged:{addListener(){},removeListener(){}}}});
const stop=new AbortController();
window.__refresh=VesperEmbeddedCompanion.start({signal:stop.signal,hidden:()=>window.__hidden,notice:()=>{},send:async m=>{window.__calls.push(m);return {ok:true}}});
document.getElementById('play').onclick=()=>window.__plays++;
</script>`;
const server=createServer((req,res)=>{
 if(req.url==='/module.js'){res.setHeader('Content-Type','application/javascript');res.end(module);}
 else if(req.url==='/atlas.png'){res.setHeader('Content-Type','image/png');res.end(atlas);}
 else{res.setHeader('Content-Type','text/html; charset=utf-8');res.end(page);}
});
let proc,socket;try{
 await new Promise(r=>server.listen(0,'127.0.0.1',r));
 const url='http://127.0.0.1:'+server.address().port;
 proc=spawn(chrome,['--headless=new','--disable-gpu','--no-first-run','--disable-background-networking','--window-size=1000,750','--user-data-dir='+profile,'--remote-debugging-port=0','--remote-allow-origins=*','about:blank'],{stdio:'ignore',windowsHide:true});
 const port=await until(async()=>Number((await readFile(join(profile,'DevToolsActivePort'),'utf8')).split('\n')[0]));
 const tabs=await until(async()=>await(await fetch('http://127.0.0.1:'+port+'/json/list')).json());
 socket=new WebSocket(tabs.find(t=>t.type==='page').webSocketDebuggerUrl);
 await new Promise((r,j)=>{socket.addEventListener('open',r,{once:true});socket.addEventListener('error',j,{once:true});});
 let seq=0;const pending=new Map();
 socket.addEventListener('message',e=>{const msg=JSON.parse(e.data);const p=pending.get(msg.id);if(p){pending.delete(msg.id);msg.error?p.reject(Error(msg.error.message)):p.resolve(msg.result);}});
 const send=(method,params={})=>new Promise((resolve,reject)=>{const id=++seq;pending.set(id,{resolve,reject});socket.send(JSON.stringify({id,method,params}));});
 const evaluate=async expression=>(await send('Runtime.evaluate',{expression,returnByValue:true})).result.value;
 const rect=()=>evaluate(`(()=>{const host=[...document.documentElement.children].find(e=>e.style.position==='fixed'&&e.style.width==='44px');if(!host)return null;const r=host.getBoundingClientRect();return {x:r.left+22,y:r.top+22,hit:document.elementFromPoint(r.left+22,r.top+22)===host,top:r.top};})()`);
 const click=async p=>{await send('Input.dispatchMouseEvent',{type:'mouseMoved',x:p.x,y:p.y});await send('Input.dispatchMouseEvent',{type:'mousePressed',x:p.x,y:p.y,button:'left',clickCount:1});await send('Input.dispatchMouseEvent',{type:'mouseReleased',x:p.x,y:p.y,button:'left',clickCount:1});};
 await send('Page.navigate',{url});
 const perch=await until(rect);
 assert(perch.hit,'Parent companion must own its hit area');
 assert(perch.top<120,'Companion must sit on the outer border');
 await click(perch);
 await until(()=>evaluate('window.__calls.length===1'));
 assert.deepEqual(await evaluate('window.__calls[0]'),{type:'embedded-media-review',url:'https://player.vimeo.com/video/123456'});
 await click({x:430,y:320});
 assert.equal(await evaluate('window.__plays'),1,'Parent play control must remain interactive');
 await evaluate('window.__hidden=true;window.__refresh()');
 await until(async()=>!(await rect()));
 await evaluate('window.__hidden=false;window.__refresh()');
 await until(rect);
 await evaluate('document.getElementById("inert").style.pointerEvents="auto";window.__refresh()');
 await until(async()=>!(await rect()));
 console.log('PASS real Chromium embedded parent perch, trusted click, preserved playback and hide/ordinary-frame behavior');
}finally{
 socket?.close();proc?.kill();server.close();
 await delay(500);await rm(profile,{recursive:true,force:true,maxRetries:5,retryDelay:200});
}
