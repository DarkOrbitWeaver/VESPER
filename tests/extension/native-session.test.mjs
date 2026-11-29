import test from 'node:test';
import assert from 'node:assert/strict';
import vm from 'node:vm';
import { readFileSync } from 'node:fs';
import { randomUUID } from 'node:crypto';
const code = readFileSync(new URL('../../extension/native-session.js', import.meta.url),'utf8');
function setup({legacy=false,holdHandshake=false}={}) {
  let connections=0, oneShots=0;
  const requests=[], ports=[], timers=new Set();
  const runtime={
    connectNative() {
      connections++;
      const port={
        onMessage:{addListener(fn){port.reply=fn;}},
        onDisconnect:{addListener(fn){port.closed=fn;}},
        postMessage(message){
          if(message.type==='session-open') {
            port.handshake=()=>port.reply(legacy ? {id:message.id,ok:false,code:'invalid'}
              : {id:message.id,ok:true,data:{mux:true}});
            if(!holdHandshake) queueMicrotask(port.handshake);
          }
          else requests.push({message,port});
        },
        disconnect(){if(!port.disconnected){port.disconnected=true;port.closed?.();}}
      };
      ports.push(port);
      return port;
    },
    sendNativeMessage(host,message,cb){oneShots++;queueMicrotask(()=>cb({ok:true,id:message.id}));}
  };
  const context=vm.createContext({chrome:{runtime},crypto:{randomUUID},Date,
    setTimeout:(fn,ms)=>{let t=setTimeout(()=>{timers.delete(t);fn();},ms);timers.add(t);return t;},
    clearTimeout:t=>{timers.delete(t);clearTimeout(t);}});
  vm.runInContext(code,context);
  const tick=()=>new Promise(resolve=>setImmediate(resolve));
  return {session:context.VesperNativeSession,requests,ports,tick,
    get connections(){return connections;},get oneShots(){return oneShots;},
    stop(){context.VesperNativeSession.close();for(const timer of timers) clearTimeout(timer);}};
}
const message=id=>({v:2,id,type:'probe'});

test('one handshake, out-of-order replies correctly correlated, no one-shot requests', async () => {
  const b=setup();
  try {
    const pending=[1,2,3].map(i=>b.session.request('host',message('r'+i),1000));
    await b.tick();
    assert.equal(b.connections,1);assert.equal(b.requests.length,3);
    for(const {port,message:m} of [...b.requests].reverse()) port.reply({id:m.id,ok:true,data:m.id});
    assert.deepEqual((await Promise.all(pending)).map(x=>x.data),['r1','r2','r3']);
    assert.equal(b.oneShots,0);
  } finally {b.stop();}
});
test('a helper exit during handshake does not permanently downgrade or replay a request',async()=>{
  const b=setup({holdHandshake:true});
  try{
    const first=b.session.request('host',message('first'),1000);
    await b.tick();
    b.ports[0].disconnect();
    assert.equal((await first).code,'host-error');
    assert.equal(b.session.snapshot().multiplexed,null);
    assert.equal(b.requests.length,0);
    assert.equal(b.oneShots,0);
    const second=b.session.request('host',message('second'),1000);
    await b.tick();
    assert.equal(b.ports.length,2);
    b.ports[1].handshake();
    await b.tick();
    assert.deepEqual(b.requests.map(x=>x.message.id),['second']);
    b.ports[1].reply({id:'second',ok:true});
    assert.equal((await second).ok,true);
    assert.equal(b.session.snapshot().multiplexed,true);
  }finally{b.stop();}
});

test('unsupported handshake falls back once without reconnect recursion',async()=>{
  const b=setup({legacy:true});
  try{
    assert.equal((await b.session.request('host',message('a'),1000)).ok,true);
    assert.equal((await b.session.request('host',message('b'),1000)).ok,true);
    assert.equal(b.connections,1);assert.equal(b.oneShots,2);
  }finally{b.stop();}
});
test('queued work expires without being sent and disconnect never replays active requests',async()=>{
  const b=setup();
  try{
    const pending=Array.from({length:12},(_,i)=>b.session.request('host',message('p'+i),1000));
    await b.tick();
    const waiting=b.session.request('host',message('must-not-send'),10);
    assert.equal((await waiting).code,'timeout');
    b.ports[0].disconnect();
    const answers=await Promise.all(pending);
    assert.ok(answers.every(x=>x.code==='host-error'));
    assert.equal(b.requests.length,12);
    assert.equal(b.oneShots,0);
  }finally{b.stop();}
});

test('format discovery reserves slots for urgent transfer ownership and user actions', async () => {
  const b = setup();
  try {
    const lookups = Array.from({length:12}, (_,i) => b.session.request('host',
      {v:2,id:'lookup'+i,type:'media-source-options'}, 1000));
    await b.tick();
    assert.equal(b.requests.length,10);
    const transfer = b.session.request('host',{v:2,id:'transfer',type:'browser-capture'},1000);
    const selection = b.session.request('host',{v:2,id:'selection',type:'media-select'},1000);
    await b.tick();
    assert.equal(b.requests.length,12);
    assert.deepEqual(b.requests.slice(-2).map(x=>x.message.id),['transfer','selection']);
    for (const {port,message:m} of b.requests.slice(-2)) port.reply({id:m.id,ok:true});
    assert.ok((await transfer).ok && (await selection).ok);
    await b.tick();
    assert.equal(b.requests.length,12); // still no more than ten active lookups
    for (const {port,message:m} of b.requests.slice(0,2)) port.reply({id:m.id,ok:true});
    await b.tick();
    assert.deepEqual(b.requests.slice(-2).map(x=>x.message.id),['lookup10','lookup11']);
    for (const {port,message:m} of b.requests.filter(x=>x.message.type==='media-source-options').slice(2))
      port.reply({id:m.id,ok:true});
    assert.ok((await Promise.all(lookups)).every(x=>x.ok));
  } finally {b.stop();}
});

test('preparation overlaps a later request without sending a desktop command', async () => {
  const b=setup({holdHandshake:true});
  try {
    b.session.prepare('host');
    b.session.prepare('host');
    assert.equal(b.connections,1);
    assert.equal(b.requests.length,0);
    const request=b.session.request('host',message('verified'),1000);
    assert.equal(b.requests.length,0);
    b.ports[0].handshake();
    await b.tick();
    assert.equal(b.connections,1);
    assert.deepEqual(b.requests.map(x=>x.message.id),['verified']);
    b.ports[0].reply({id:'verified',ok:true});
    assert.equal((await request).ok,true);
    assert.equal(b.oneShots,0);
  } finally {b.stop();}
});

test('closing a prepared handshake cannot resurrect an obsolete port or clear a replacement', async () => {
  const b=setup({holdHandshake:true});
  try {
    b.session.prepare('host');
    b.session.close();
    assert.equal(b.ports[0].disconnected,true);
    b.session.prepare('host');
    const request=b.session.request('host',message('current'),1000);
    b.ports[0].handshake();
    await b.tick();
    assert.equal(b.session.snapshot().connected,false);
    assert.equal(b.requests.length,0);
    b.ports[1].handshake();
    await b.tick();
    assert.equal(b.connections,2);
    assert.equal(b.requests.length,1);
    assert.equal(b.requests[0].port,b.ports[1]);
    b.ports[1].reply({id:'current',ok:true});
    assert.equal((await request).ok,true);
  } finally {b.stop();}
});

test('prepared legacy handshake retains one-shot compatibility', async () => {
  const b=setup({legacy:true});
  try {
    b.session.prepare('host');
    await b.tick();
    b.session.prepare('host');
    assert.equal((await b.session.request('host',message('legacy'),1000)).ok,true);
    assert.equal(b.connections,1);
    assert.equal(b.oneShots,1);
  } finally {b.stop();}
});

test('cold handshake respects individual deadlines without replaying timed-out work', async () => {
  const b=setup({holdHandshake:true});
  try {
    const short=b.session.request('host',message('expired'),15);
    const long=b.session.request('host',message('live'),1000);
    assert.equal((await short).code,'timeout');
    assert.equal(b.connections,1);
    assert.equal(b.requests.length,0);
    b.ports[0].handshake();
    await b.tick();
    assert.deepEqual(b.requests.map(x=>x.message.id),['live']);
    b.ports[0].reply({id:'live',ok:true});
    assert.equal((await long).ok,true);
    const warm=b.session.request('host',message('warm'),1000);
    assert.deepEqual(b.requests.map(x=>x.message.id),['live','warm']);
    b.ports[0].reply({id:'warm',ok:true});
    assert.equal((await warm).ok,true);
    assert.equal(b.oneShots,0);
  } finally {b.stop();}
});
