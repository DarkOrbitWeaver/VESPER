// Windows controlled, single-file headless comparison. This is NOT a desktop product score.
// Usage: node scripts/benchmark-headless-rematch.mjs --runs 7 --output release/unique.json
// Prerequisites: exact pinned Downbound source, official MDM zip extracted, built Vesper probe.
// Do not run during heavy workstation load for decision-grade claims.
import http from 'node:http';
import fs from 'node:fs/promises';
import { createReadStream } from 'node:fs';
import { createHash } from 'node:crypto';
import path from 'node:path';
import { spawn, execFileSync } from 'node:child_process';
import { performance } from 'node:perf_hooks';
import { setTimeout as sleep } from 'node:timers/promises';
import { parseArgs } from 'node:util';

const { values } = parseArgs({options:{
  runs:{type:'string',default:'7'}, output:{type:'string'},
  profiles:{type:'string',default:'small-one,bulk-one,bulk-four,paced-four,latency-four'},
  apps:{type:'string',default:'vesper,downbound,mdm'},
  probe:{type:'string',default:'release/performance-probe/Vesper.PerformanceProbe.exe'},
  competitorRoot:{type:'string',default:'release/performance-20261210-competitors'}, trace:{type:'boolean',default:false}
}});
if (process.platform !== 'win32') throw Error('Windows only');
const runs = Number(values.runs);
if (!Number.isInteger(runs) || runs < 1 || runs > 100 || !values.output) throw Error('Use --runs 1..100 and a new --output path');
const output = path.resolve(values.output);
const base = path.resolve(values.competitorRoot);
const probe = path.resolve(values.probe);
const down = path.join(base,'downbound-source-v1.0.9');
const mdm = path.join(base,'mdm-v0.5.2','MisterDownloadManager-0.5.2-x64','misterdownloadmanager-cli.exe');
const apps = values.apps.split(',');
const profiles = {
 'small-one':{mib:16,connections:1,pace:0,delay:0},
 'bulk-one':{mib:256,connections:1,pace:0,delay:0},
 'bulk-four':{mib:512,connections:4,pace:0,delay:0},
 'paced-four':{mib:64,connections:4,pace:8,delay:0},
 'latency-four':{mib:32,connections:4,pace:6,delay:150},
 'large-one':{mib:2048,connections:1,pace:0,delay:0},
 'large-four':{mib:2048,connections:4,pace:0,delay:0}
};
const selected = values.profiles.split(',');
if (new Set(apps).size!==apps.length || apps.some(a=>!['vesper','vesper-early','vesper-old-completion','vesper-bounded','vesper-batched','downbound','mdm'].includes(a))
  || selected.some(p=>!profiles[p])) throw Error('Unknown or duplicate app/profile');
const shaFile = async p => { const h=createHash('sha256'); for await (const chunk of createReadStream(p)) h.update(chunk); return h.digest('hex'); };
const pins={};
if(apps.some(a=>a.startsWith('vesper'))) pins.vesper={path:probe,sha256:await shaFile(probe),engineSha256:await shaFile(path.join(path.dirname(probe),'Vesper.Engine.dll'))};
if(apps.includes('downbound')) {
  const commit=execFileSync('git',['-C',down,'rev-parse','HEAD'],{encoding:'utf8'}).trim();
  if(commit!=='a2c5d3631a9f6a766537d482016eca3d2c07cbcc' || execFileSync('git',['-C',down,'status','--porcelain'],{encoding:'utf8'}).trim()) throw Error('Downbound source not pinned/clean');
  pins.downbound={commit,node:process.version,nodeSha256:await shaFile(process.execPath)};
}
if(apps.includes('mdm')){
  const actual=await shaFile(mdm);
  if(actual!=='0047cbb23625a0b1b499c80f895cd9fc5a6bfe184f51d3fef949780b35ff3a8b') throw Error('MDM CLI hash mismatch');
  pins.mdm={cliSha256:actual,appSha256:await shaFile(path.join(path.dirname(mdm),'misterdownloadmanager.exe'))};
}
await fs.mkdir(path.dirname(output),{recursive:true});
// Exclusive create: never overwrite evidence, even after a failure.
const log=await fs.open(output,'wx');
await log.write(JSON.stringify({kind:'metadata',at:new Date().toISOString(),runs,apps,selected,pins,host:process.platform,arch:process.arch,workload:'fresh process, matched requested connections and checksum, controlled loopback; not stock or desktop'})+'\n');
const trialRoot=await fs.mkdtemp(path.join(path.dirname(output),'headless-trials-'));
const MiB=1024*1024;
const payload=Buffer.alloc(MiB);
let seed=0x5d1e5912;
for(let i=0;i<payload.length;i++){seed=(Math.imul(seed,1664525)+1013904223)|0; payload[i]=seed>>>24;}
const hashFor=mib=>{const h=createHash('sha256');for(let i=0;i<mib;i++)h.update(payload);return h.digest('hex');};
function fixture(p){
  const total=p.mib*MiB, etag='"vesper-matched-fixture-v1-'+total+'"';
  const stats={requests:0,headRequests:0,rangeRequests:0,bodyResponses:0,active:0,maxConcurrentResponses:0,bytesSubmitted:0,bytesAccepted:0,firstRequestMs:null,firstWriteMs:null,lastWriteMs:null,requestsLog:[],sockets:new Set()};
  let start=0;
  const server=http.createServer(async(req,res)=>{
    const row={method:req.method,range:req.headers.range??null,atMs:performance.now()-start,bytesSubmitted:0,bytesAccepted:0,closedEarly:false};
    stats.requests++;stats.sockets.add(req.socket);stats.requestsLog.push(row);
    stats.firstRequestMs??=row.atMs;
    let lo=0,hi=total-1,partial=false;
    const match=/^bytes=(\d+)-(\d*)$/.exec(req.headers.range??'');
    if(req.headers.range && (!req.headers['if-range'] || req.headers['if-range']===etag || req.headers['if-range']==='Tue, 02 Jan 2024 03:04:05 GMT')){
      if(!match){res.writeHead(416,{'Content-Range':'bytes */'+total});res.end();return;}
      lo=Number(match[1]);hi=match[2]?Math.min(Number(match[2]),total-1):total-1;
      if(lo>hi||lo<0||!Number.isSafeInteger(lo)||!Number.isSafeInteger(hi)){res.writeHead(416,{'Content-Range':'bytes */'+total});res.end();return;}
      partial=true;stats.rangeRequests++;
    }
    const headers={'Content-Type':'application/octet-stream','Content-Length':hi-lo+1,'Accept-Ranges':'bytes','ETag':etag,'Last-Modified':'Tue, 02 Jan 2024 03:04:05 GMT','Content-Disposition':'attachment; filename="payload.bin"','Cache-Control':'no-store'};
    if(partial)headers['Content-Range']='bytes '+lo+'-'+hi+'/'+total;
    row.status=partial?206:200;row.lo=lo;row.hi=hi;
    if(p.delay)await sleep(p.delay);
    if(res.destroyed)return;
    res.writeHead(row.status,headers);
    if(req.method==='HEAD'){stats.headRequests++;res.end();return;}
    stats.bodyResponses++;stats.active++;stats.maxConcurrentResponses=Math.max(stats.active,stats.maxConcurrentResponses);
    const begin=performance.now();let pos=lo;
    try{
      while(pos<=hi&&!res.destroyed){
        const offset=pos%MiB,n=Math.min(hi-pos+1,MiB-offset,p.pace?256*1024:MiB);
        if(p.pace){const due=begin+(pos-lo+n)/(p.pace*MiB)*1000;const wait=due-performance.now();if(wait>0)await sleep(wait);}
        if(res.destroyed)break;
        stats.firstWriteMs??=performance.now()-start;
        row.bytesSubmitted+=n;stats.bytesSubmitted+=n;
        const accepted=await new Promise(resolve=>{
          const close=()=>resolve(false);
          res.once('close',close);
          res.write(payload.subarray(offset,offset+n),err=>{res.off('close',close);resolve(!err);});
        });
        if(!accepted)break;
        row.bytesAccepted+=n;stats.bytesAccepted+=n;stats.lastWriteMs=performance.now()-start;
        pos+=n;
      }
      row.closedEarly=pos<=hi;
      if(!res.destroyed)res.end();
    }catch(err){row.error=String(err);res.destroy();}
    finally{stats.active--;}
  });
  return {server,stats,setStart:t=>{start=t},result:()=>({...stats,sockets:stats.sockets.size})};
}
async function runChild(exe,args,cwd,env){
  const t=performance.now();
  return await new Promise(resolve=>{
    let stdout='',stderr='',timedOut=false,settled=false;
    const child=spawn(exe,args,{cwd,env,windowsHide:true,stdio:['ignore','pipe','pipe']});
    child.stdout.on('data',d=>stdout=(stdout+d).slice(-200000));
    child.stderr.on('data',d=>stderr=(stderr+d).slice(-20000));
    const timer=setTimeout(()=>{
      timedOut=true;
      if(child.pid)try{execFileSync('taskkill.exe',['/PID',String(child.pid),'/T','/F'],{windowsHide:true,stdio:'ignore',timeout:10000});}catch{child.kill();}
    },120000);
    const finish=(code,signal,error)=>{if(settled)return;settled=true;clearTimeout(timer);resolve({code,signal,error,timedOut,wallMs:performance.now()-t,stdout,stderr});};
    child.once('error',e=>finish(null,null,String(e)));child.once('close',(c,s)=>finish(c,s,null));
  });
}
async function trial(app,name,p,pair,warmup,expected){
  const dir=await fs.mkdtemp(path.join(trialRoot,app+'-'));
  const profile=path.join(dir,'profile'),files=path.join(dir,'files'),engine=path.join(dir,'engine');
  await Promise.all([profile,files,engine,path.join(profile,'Roaming'),path.join(profile,'Local')].map(d=>fs.mkdir(d,{recursive:true})));
  const env={...process.env,HOME:profile,USERPROFILE:profile,APPDATA:path.join(profile,'Roaming'),LOCALAPPDATA:path.join(profile,'Local'),MDM_DATA_DIR:path.join(profile,'MDM'),VESPER_PHASE_TIMINGS:'0'};
  const f=fixture(p);
  await new Promise((resolve,reject)=>{f.server.once('error',reject);f.server.listen(0,'127.0.0.1',resolve);});
  const url='http://127.0.0.1:'+f.server.address().port+'/payload.bin';
  let exe,args,file=path.join(files,'payload.bin');
  if(app.startsWith('vesper')){env.VESPER_PROBE_EARLY_RANGE=app==='vesper-early'?'1':'0';env.VESPER_PROBE_BOUNDED_RANGES=['vesper-bounded','vesper-batched'].includes(app)?'1':'0';env.VESPER_PROBE_BUFFERED_WRITES=app==='vesper-batched'?'1':'0';env.VESPER_PROBE_REDUNDANT_SAVE=app==='vesper-old-completion'?'1':'0';env.VESPER_PHASE_TIMINGS=values.trace?'1':'0';env.VESPER_PHASE_TIMINGS_DIRECTORY=path.join(dir,'trace');exe=probe;args=[url,engine,'payload.bin',String(p.connections),expected];file=path.join(engine,'files','payload.bin');}
  else if(app==='downbound'){exe=process.execPath;args=[path.join(down,'src/main/cli/main.js'),'get',url,'--output',file,'--connections',String(p.connections),'--sha256',expected,'--json'];}
  else {exe=mdm;args=['get',url,'--output',file,'--connections',String(p.connections),'--checksum','sha256:'+expected,'--direct','--json'];}
  const began=performance.now();f.setStart(began);
  let result,verified=false,bytes=null,actual=null;
  try{
    result=await runChild(exe,args,dir,env);
    try{const st=await fs.stat(file);bytes=st.size;actual=await shaFile(file);verified=result.code===0&&bytes===p.mib*MiB&&actual===expected;}catch{}
    const phaseCounts={};
    if(values.trace&&app.startsWith('vesper')){for(const name of await fs.readdir(path.join(dir,'trace'))){for(const line of (await fs.readFile(path.join(dir,'trace',name),'utf8')).trim().split('\n')){const event=JSON.parse(line);phaseCounts[event.phase]=(phaseCounts[event.phase]??0)+1;}}}
    const row={kind:'trial',app,profile:name,pair,warmup,requestedConnections:p.connections,bytesExpected:p.mib*MiB,bytes,expected,actual,verified,...result,phaseCounts,server:f.result()};
    await log.write(JSON.stringify(row)+'\n');
    console.log(JSON.stringify({app,profile:name,pair,warmup,wallMs:row.wallMs,verified,requests:row.server.requests,maxConcurrentResponses:row.server.maxConcurrentResponses,bytesSubmitted:row.server.bytesSubmitted,error:verified?null:row.stderr.slice(-500)}));
  }finally{
    f.server.closeAllConnections();await new Promise(resolve=>f.server.close(resolve));
    // Keep failed output for diagnosis; successful fixtures need no retained payload.
    if(verified)await fs.rm(dir,{recursive:true,force:true});
  }
  return verified;
}
let failures=0;
try{
  for(const name of selected){
    const p=profiles[name],expected=hashFor(p.mib);
    for(let pair=0;pair<=runs;pair++){
      const offset=pair%apps.length, order=[...apps.slice(offset),...apps.slice(0,offset)];
      for(const app of order)if(!await trial(app,name,p,pair,pair===0,expected))failures++;
    }
  }
  await log.write(JSON.stringify({kind:'end',failures})+'\n');
}finally{await log.close();}
process.exitCode=failures?1:0;
