import { webcrypto } from 'node:crypto';
import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import vm from 'node:vm';
const script = name => readFileSync(new URL('../../extension/'+name+'.js', import.meta.url), 'utf8');

function setup(site='https://site.test', storage = undefined, enabled = true, spoofMarker = false, spillLimit = null) {
  let time = 100_000, serial = 0;
  const listeners = new Map();
  class WitnessURL extends URL {
    static createObjectURL() { return 'blob:https://site.test/' + ++serial; }
  }
  class Buffer {
    mode='segments'; timestampOffset=0; appendWindowStart=0; appendWindowEnd=Infinity;
    appendBuffer(value) { this.last = value; return undefined; }
    remove() {}
    changeType() {}
    buffered = { length: 1, start: () => 0, end: () => 10 };
  }
  class Source {
    readyState='ended';
    activeSourceBuffers = [];
    removeSourceBuffer(buffer) {
      this.activeSourceBuffers = this.activeSourceBuffers.filter(item => item !== buffer);
    }
    addSourceBuffer() {
      const buffer = new Buffer();
      this.activeSourceBuffers.push(buffer);
      return buffer;
    }
  }
  class Player {
    constructor(src) { this.currentSrc = src; this.attributes = new Map(); this.tagName = 'VIDEO'; this.readyState = 4; }
    setAttribute(key, value) { this.attributes.set(key, value); }
    getAttribute(key) { return this.attributes.get(key); }
    removeAttribute(key) { this.attributes.delete(key); }
  }
  class FetchResponse {
    constructor(url, mime, buffer) {
      this.url = url;
      this.ok = true;
      this.headers = { get: () => mime };
      this.promise = Promise.resolve(buffer);
    }
    arrayBuffer() { return this.promise; }
    blob() { return this.promise; }
    json() { return this.promise; }
    text() { return this.promise; }
  }
  class Xhr extends EventTarget {
    readyState = 0;
    status = 0;
    open(method, url) { this.responseURL = url; this.readyState = 1; this.status = 0; this.value = null; }
    setRequestHeader() {}
    send() {}
    finish(value) { this.value = value; this.readyState = 4; this.status = 200; this.dispatchEvent(new Event('loadend')); }
    get responseType() { return this.type || 'arraybuffer'; }
    get responseText() { return this.value; }
    get response() { return this.value; }
    getAllResponseHeaders() { return 'content-type: video/mp4\r\n'; }
    getResponseHeader(name) { if(this.type==='json'||this.type==='text')return 'application/json'; throw new Error('Unexpected direct header read: '+name); }
  }
  const context = vm.createContext({ URL: WitnessURL, MediaSource: Source, SourceBuffer: Buffer, btoa,
    HTMLMediaElement: Player, Response: FetchResponse, XMLHttpRequest: Xhr, WeakRef, ArrayBuffer, Blob, location:new URL(site),
    crypto:webcrypto, navigator:{storage},
    Date: class extends Date { static now() { return time; } },
    Event, document: { addEventListener: (type, fn) => listeners.set(type, fn) } });
  if (spoofMarker) context.__vesperMediaSourceWitnessV2 = true;
  vm.runInContext(script('player-source'), context);
  const witness = script('media-source-witness');
  vm.runInContext(spillLimit === null ? witness : witness.replace(
    'const MAX_SPILL_BYTES = 16 * 1024 * 1024 * 1024;', 'const MAX_SPILL_BYTES = ' + spillLimit + ';'), context);
  const setRetention = enabled => listeners.get('vesper-retention-policy')({detail:enabled});
  setRetention(enabled);
  const player = () => {
    const source = new Source();
    const el = new Player(WitnessURL.createObjectURL(source));
    return { source, el, buffer: source.addSourceBuffer('video/mp4') };
  };
  const provenance = el => {
    el.attributes.delete('data-vesper-media-provenance');
    listeners.get('vesper-media-provenance-request')({target:el});
    return JSON.parse(el.attributes.get('data-vesper-media-provenance') || '{"paths":[], "tracks":[]}');
  };
  const declaration = el => {
    listeners.get('vesper-youtube-identity-request')({target:el});
    return el.attributes.get('data-vesper-player-manifest');
  };
  const exportChunk = (el, query) => {
    el.removeAttribute('data-vesper-mse-export-chunk');
    el.setAttribute('data-vesper-mse-export-query', JSON.stringify(query));
    listeners.get('vesper-mse-export-request')({target:el});
    return JSON.parse(el.getAttribute('data-vesper-mse-export-chunk') || 'null');
  };
  const postDeclaration=(el,id)=>{
    el.removeAttribute('data-vesper-post-declaration');
    el.setAttribute('data-vesper-post-identity',id);
    listeners.get('vesper-post-declaration-request')({target:el});
    return JSON.parse(el.getAttribute('data-vesper-post-declaration') || '[]');
  };
  const postIdentity=el=>{
    el.removeAttribute('data-vesper-playback-post');
    listeners.get('vesper-playback-post-request')({target:el});
    return el.getAttribute('data-vesper-playback-post') || null;
  };
  return {player, declaration, postDeclaration, postIdentity, request: el => provenance(el).paths, provenance, exportChunk, FetchResponse, Xhr, WitnessURL, MediaSource: Source, Player, context,
    epochRequest:el=>listeners.get('vesper-media-epoch-request')({target:el}),
    setRetention, focus: el=>listeners.get('vesper-retention-focus')({target:el}), playing: el=>listeners.get('playing')({target:el}), advance: ms => time += ms};
}

test('static witness ignores a preseeded page marker and does not expose a new one',()=>{
  const manifest=JSON.parse(readFileSync(new URL('../../extension/manifest.json',import.meta.url),'utf8'));
  const registrations=manifest.content_scripts.filter(entry=>entry.js.includes('media-source-witness.js'));
  assert.equal(registrations.length,1);
  assert.equal(registrations[0].world,'MAIN');
  const normal=setup();
  assert.equal(normal.context.__vesperMediaSourceWitnessV2,undefined);
  const spoofed=setup('https://site.test',undefined,true,true);
  const {el}=spoofed.player();
  assert.ok(Array.isArray(spoofed.provenance(el).tracks));
  assert.equal(spoofed.context.__vesperMediaSourceWitnessV2,true);
});

test('live consumed JSON and text declare only the requested Instagram post, without another fetch',async()=>{
  const b=setup('https://www.instagram.com');
  const el=b.player().el; el.duration=28;
  const first='https://scontent.cdninstagram.com/first.mp4?token=fixture';
  const next='https://scontent.cdninstagram.com/next.mp4?token=fixture';
  const data={data:{edges:[{node:{code:'DgY9ukQzYh9',video_duration:28,video_versions:[{url:first}]}},
    {node:{code:'neighbor',video_duration:28,video_versions:[{url:next}]}}]}};
  const address='https://www.instagram.com/graphql/query';
  const response=new b.FetchResponse(address,'application/json',data);
  assert.equal(await response.json(),data);
  assert.deepEqual(b.postDeclaration(el,'instagram:DgY9ukQzYh9'),[first]);
  assert.deepEqual(b.postDeclaration(el,'instagram:missing'),[]);
  el.duration=60; assert.deepEqual(b.postDeclaration(el,'instagram:DgY9ukQzYh9'),[]);
  el.duration=28; el.mediaKeys={}; assert.deepEqual(b.postDeclaration(el,'instagram:DgY9ukQzYh9'),[]);
  el.mediaKeys=null;
  b.advance(120001);
  await response.json();
  assert.deepEqual(b.postDeclaration(el,'instagram:DgY9ukQzYh9'),[]);
  const raw='for (;;);'+JSON.stringify(data);
  assert.equal(await new b.FetchResponse(address,'application/json',raw).text(),raw);
  assert.deepEqual(b.postDeclaration(el,'instagram:DgY9ukQzYh9'),[first]);
  b.advance(120001);
  await new b.FetchResponse('https://unrelated.example/graphql/query','application/json',data).json();
  assert.deepEqual(b.postDeclaration(el,'instagram:DgY9ukQzYh9'),[]);
});

test('reverse identity binds only the selected player resource and discards stale or ambiguous records',async()=>{
  const b=setup('https://www.tiktok.com');
  const one='https://v16-webapp-prime.tiktok.com/video/tos/one/?sig=fixture';
  const two='https://v16-webapp-prime.tiktok.com/video/tos/two/?sig=fixture';
  const id='7712183433530871060', other='7712183433530871061';
  const data={itemList:[{id,video:{duration:28,playAddr:one}},{id:other,video:{duration:28,playAddr:two}}]};
  await new b.FetchResponse('https://www.tiktok.com/api/feed/','application/json',data).json();
  const el=new b.Player(one);el.duration=28;
  assert.equal(b.postIdentity(el),'tiktok:'+id);
  el.currentSrc=two;assert.equal(b.postIdentity(el),'tiktok:'+other);
  el.currentSrc=one.split('?')[0];assert.equal(b.postIdentity(el),null);
  el.currentSrc=one;el.duration=60;assert.equal(b.postIdentity(el),null);
  el.duration=28;el.mediaKeys={};assert.equal(b.postIdentity(el),null);
  el.mediaKeys=null;
  await new b.FetchResponse('https://www.tiktok.com/api/feed/','application/json',
    {itemList:[{id:other,video:{duration:28,playAddr:one}}]}).json();
  assert.equal(b.postIdentity(el),null);
  b.advance(120001);assert.equal(b.postIdentity(el),null);
});

test('reused XHRs contribute fresh TikTok declarations, not stale or neighboring records',()=>{
  const b=setup('https://www.tiktok.com');
  const el=b.player().el; el.duration=37;
  const id='7712183433530871060', other='7712183433530871061';
  const first='https://v16-webapp-prime.tiktok.com/video/tos/first/?sig=exact';
  const next='https://v16-webapp-prime.tiktok.com/video/tos/next/?sig=exact';
  const record=(id,url)=>({itemList:[{id,video:{duration:37,playAddr:url}}]});
  const xhr=new b.Xhr(); xhr.type='json';
  xhr.open('GET','https://www.tiktok.com/api/recommend/item_list/'); xhr.send(); xhr.finish(record(id,first));
  assert.deepEqual(xhr.response,record(id,first));
  assert.deepEqual(b.postDeclaration(el,'tiktok:'+id),[first]);
  xhr.type='text'; xhr.open('GET','https://www.tiktok.com/api/recommend/item_list/'); xhr.send();
  const raw=JSON.stringify(record(other,next)); xhr.finish(raw);
  assert.equal(xhr.responseText,raw);
  assert.deepEqual(b.postDeclaration(el,'tiktok:'+other),[next]);
  b.advance(120001); void xhr.responseText;
  assert.deepEqual(b.postDeclaration(el,'tiktok:'+other),[]);
});

test('attached declarations are unique, typed, and do not invoke accessors', () => {
  const b = setup(), a = b.player();
  let reads = 0;
  a.el.library = { currentSource: { src: 'https://cdn.test/extensionless', type: 'video/mp4' } };
  Object.defineProperty(a.el.library, 'url', { get() { reads++; throw new Error('getter'); } });
  assert.equal(b.declaration(a.el), 'https://cdn.test/extensionless');
  assert.equal(reads, 0);
  a.el.other = { manifestUrl: 'https://cdn.test/second.mpd' };
  assert.equal(b.declaration(a.el), undefined);
  delete a.el.library;
  assert.equal(b.declaration(a.el), 'https://cdn.test/second.mpd');
});

test('MSE keeps an identical init and refuses incomplete, inactive or edited tracks', () => {
  const fixture = setup();
  const { source, buffer, el } = fixture.player();
  const mp4Box = type => Uint8Array.of(0, 0, 0, 8, ...[...type].map(char => char.charCodeAt(0)));
  const init = Uint8Array.of(...mp4Box('ftyp'), ...mp4Box('moov'));
  el.duration = 10;
  el.buffered = buffer.buffered;
  buffer.appendBuffer(init);
  assert.equal(fixture.provenance(el).tracks[0].bufferedComplete, false);
  buffer.appendBuffer(mp4Box('mdat'));
  buffer.appendBuffer(init.slice());
  assert.equal(fixture.provenance(el).tracks[0].bufferedComplete, true);
  buffer.buffered = { length: 1, start: () => 0, end: () => 4 };
  assert.equal(fixture.provenance(el).tracks[0].bufferedComplete, false);
  buffer.buffered = el.buffered;
  buffer.remove(0, 1);
  assert.equal(fixture.provenance(el).tracks[0].bufferedComplete, false);
  assert.equal(fixture.provenance(el).tracks[0].retentionCause, 'buffer-removed');
  source.activeSourceBuffers.length = 0;
  assert.equal(fixture.provenance(el).tracks.length, 0);
});

test('rolling MP4 prefix removal preserves the selected playback but fences old snapshots', () => {
  const b=setup(), {source,el,buffer}=b.player();
  const box=type=>Uint8Array.of(0,0,0,8,...[...type].map(c=>c.charCodeAt(0)));
  const init=Uint8Array.of(...box('ftyp'),...box('moov'));
  el.duration=10;el.paused=false;el.ended=false;el.seeking=false;el.currentTime=4;
  buffer.buffered=el.buffered={length:1,start:()=>0,end:()=>6};
  buffer.appendBuffer(init);buffer.appendBuffer(box('mdat'));
  b.playing(el);
  const first=b.provenance(el).tracks[0];
  buffer.remove(0,2);
  buffer.buffered=el.buffered={length:1,start:()=>2,end:()=>6};
  const trimmed=b.provenance(el).tracks[0];
  assert.equal(trimmed.retainedBytes,first.retainedBytes);
  assert.equal(trimmed.hasInit,true);
  assert.equal(trimmed.trimmed,true);
  assert.equal(trimmed.bufferedComplete,false);
  assert.ok(trimmed.revision>first.revision);
  buffer.appendBuffer(box('mdat'));
  buffer.buffered=el.buffered={length:1,start:()=>2,end:()=>10};
  const complete=b.provenance(el).tracks[0];
  assert.equal(complete.bufferedComplete,true);
  const snapshot=[{id:complete.id,revision:complete.revision,length:complete.retainedBytes}];
  assert.equal(b.exportChunk(el,{tracks:snapshot,validateOnly:true}),null);
  assert.equal(b.exportChunk(el,{tracks:snapshot,durationMs:10000,validateOnly:true}).valid,true);
  buffer.remove(3,5);
  assert.equal(b.provenance(el).tracks[0].hasInit,false,'middle removal still discards retained data');
});

test('rolling retention rejects removal ahead of playback, a seek or a gap', () => {
  const box=type=>Uint8Array.of(0,0,0,8,...[...type].map(c=>c.charCodeAt(0)));
  for(const variant of ['ahead','seek','gap','reset']){
    const b=setup(),{el,buffer}=b.player();
    el.duration=10;el.currentTime=4;el.paused=false;el.ended=false;el.seeking=variant==='seek';
    el.buffered=buffer.buffered={length:1,start:()=>variant==='gap'?1:0,end:()=>10};
    buffer.appendBuffer(Uint8Array.of(...box('ftyp'),...box('moov')));
    buffer.appendBuffer(box('mdat'));b.playing(el);
    buffer.remove(0,variant==='ahead'?5:variant==='reset'?10:2);
    assert.equal(b.provenance(el).tracks[0].hasInit,false,variant);
  }
});

test('passive retention is off before preferences load and pause discards retained bytes', () => {
  const fixture = setup('https://site.test', undefined, false);
  const box = type => Uint8Array.of(0,0,0,8,...[...type].map(char=>char.charCodeAt(0)));
  const append = ({el,buffer}) => {
    el.duration=10;
    el.buffered=buffer.buffered;
    buffer.appendBuffer(Uint8Array.of(...box('ftyp'),...box('moov')));
    buffer.appendBuffer(box('mdat'));
  };
  const before = fixture.player();
  append(before);
  assert.equal(fixture.provenance(before.el).tracks[0].retainedBytes, 0);
  assert.equal(fixture.provenance(before.el).tracks[0].bufferedComplete, false);
  fixture.setRetention(true);
  const active = fixture.player();
  append(active);
  assert.equal(fixture.provenance(active.el).tracks[0].bufferedComplete, true);
  fixture.setRetention(false);
  assert.equal(fixture.provenance(active.el).tracks[0].retainedBytes, 0);
  assert.equal(fixture.provenance(active.el).tracks[0].bufferedComplete, false);
  active.buffer.appendBuffer(box('mdat'));
  assert.equal(fixture.provenance(active.el).tracks[0].retainedBytes, 0);
  fixture.setRetention(true);
  const fresh = fixture.player();
  append(fresh);
  assert.equal(fixture.provenance(fresh.el).tracks[0].bufferedComplete, true);
});

test('large complete MSE spills to storage and exports byte-exact slices, then removes scratch on invalidation', async () => {
  const files = new Map();
  const directory = {
    async getFileHandle(name) {
      let chunks = [];
      files.set(name, true);
      return {
        async createWritable() {
          return { async write(bytes) { chunks.push(bytes.slice()); },
            async close() {}, async abort() { chunks = []; } };
        },
        async getFile() { return new Blob(chunks); }
      };
    },
    async removeEntry(name) { files.delete(name); }
  };
  const storage = { async getDirectory() { return { async getDirectoryHandle() { return directory; } }; } };
  const b = setup('https://site.test',storage), {source,el,buffer} = b.player();
  el.duration = 10; el.buffered = buffer.buffered;
  const init = Uint8Array.of(0,0,0,8,102,116,121,112,0,0,0,8,109,111,111,118);
  buffer.appendBuffer(init);
  const segment = new Uint8Array(1024*1024);
  new DataView(segment.buffer).setUint32(0,segment.length);
  segment.set([109,100,97,116],4);
  for (let i=0;i<32;i++) {
    segment[8]=i;
    buffer.appendBuffer(segment);
    await new Promise(resolve=>setImmediate(resolve));
  }
  const track = b.provenance(el).tracks[0];
  assert.equal(track.diskBacked,true);
  assert.equal(track.bufferedComplete,true);
  assert.equal(track.retainedBytes,init.length+32*segment.length);
  const tracks = [{id:track.id,revision:track.revision,length:track.retainedBytes}];
  let partIndex=0,subOffset=0,offset=0;
  for (;;) {
    let part = b.exportChunk(el,{trackId:track.id,tracks,partIndex,subOffset,requestId:'test-'+partIndex});
    if (part?.pending) {
      for(let retries=0;part.pending && retries<100;retries++) {
        await new Promise(resolve=>setImmediate(resolve));
        part=JSON.parse(el.getAttribute('data-vesper-mse-export-chunk'));
      }
    }
    assert.ok(part?.chunk, 'Export did not produce a chunk: ' + JSON.stringify(part));
    const bytes=globalThis.Buffer.from(part.chunk,'base64');
    for(let i=0;i<bytes.length;i++) {
      const pos=offset+i;
      const expected=pos<init.length?init[pos]:
        (pos-init.length)%segment.length===8?Math.floor((pos-init.length)/segment.length):segment[(pos-init.length)%segment.length];
      if(bytes[i]!==expected) assert.fail('mismatch at '+pos);
    }
    offset+=bytes.length;
    if(part.finishedAfterThis) break;
    partIndex=part.nextPartIndex; subOffset=part.nextSubOffset;
  }
  assert.equal(offset,track.retainedBytes);
  assert.equal(files.size,1);
  buffer.remove(0,1);
  await new Promise(resolve=>setImmediate(resolve));
  assert.equal(files.size,0);
  assert.equal(b.provenance(el).tracks[0].bufferedComplete,false);
  // The URL mock has no browser object-URL registry to retain the attached MediaSource.
  assert.equal(source.activeSourceBuffers[0],buffer);
});

test('disk budget remains reserved while retired files are being removed', async () => {
  const files = new Map();
  let releaseRemoval;
  const deletion = new Promise(resolve => { releaseRemoval = resolve; });
  let holdRemoval = true;
  const directory = {
    async getFileHandle(name) {
      files.set(name, 0);
      return { async createWritable() {
        return { async write(bytes) { files.set(name, files.get(name) + bytes.byteLength); },
          async close() {}, async abort() {} };
      } };
    },
    async removeEntry(name) {
      if (holdRemoval) await deletion;
      files.delete(name);
    }
  };
  const b = setup('https://site.test', {async getDirectory() {
    return { async getDirectoryHandle() { return directory; } };
  }}, true, false, 26 * 1024 * 1024);
  const init = Uint8Array.of(0,0,0,8,102,116,121,112,0,0,0,8,109,111,111,118);
  const segment = new Uint8Array(1024 * 1024);
  new DataView(segment.buffer).setUint32(0, segment.length);
  segment.set([109,100,97,116], 4);
  const tick = () => new Promise(resolve => setImmediate(resolve));
  async function fill() {
    const p = b.player();
    p.el.duration = 10;
    p.el.buffered = p.buffer.buffered;
    p.buffer.appendBuffer(init);
    for (let i=0; i<16; i++) {
      p.buffer.appendBuffer(segment);
      await tick();
    }
    return p;
  }
  const first = await fill();
  assert.equal(b.provenance(first.el).tracks[0].bufferedComplete, true);
  first.buffer.remove(0, 1);
  await tick();
  assert.equal(files.size, 1, 'Retired storage deletion must still be pending.');
  const blocked = await fill();
  assert.equal(b.provenance(blocked.el).tracks[0].bufferedComplete, false);
  assert.equal(b.provenance(blocked.el).tracks[0].retainedBytes, 0);
  assert.ok([...files.values()].reduce((a,c)=>a+c,0) <= 26 * 1024 * 1024);
  holdRemoval = false;
  releaseRemoval();
  await tick();
  assert.equal(files.size, 0);
  const fresh = await fill();
  assert.equal(b.provenance(fresh.el).tracks[0].bufferedComplete, true);
});

test('overlapping disk export requests cannot queue extra reads or prevent later valid exports', async () => {
  let reads = 0, releaseRead;
  const reading = new Promise(resolve => { releaseRead = resolve; });
  const chunks = [];
  const directory = {
    async getFileHandle() {
      return {
        async createWritable() { return { async write(bytes) { chunks.push(bytes.slice()); }, async close() {}, async abort() {} }; },
        async getFile() {
          const blob = new Blob(chunks);
          return { size:blob.size, slice(start,end) {
            return { async arrayBuffer() { reads++; await reading; return blob.slice(start,end).arrayBuffer(); } };
          } };
        }
      };
    },
    async removeEntry() {}
  };
  const b = setup('https://site.test', {async getDirectory() {return {async getDirectoryHandle(){return directory;}};}});
  const {source,el,buffer} = b.player();
  el.duration=10; el.buffered=buffer.buffered;
  buffer.appendBuffer(Uint8Array.of(0,0,0,8,102,116,121,112,0,0,0,8,109,111,111,118));
  const segment = new Uint8Array(1024*1024);
  new DataView(segment.buffer).setUint32(0,segment.length);
  segment.set([109,100,97,116],4);
  const tick = () => new Promise(resolve=>setImmediate(resolve));
  for (let i=0;i<16;i++) { buffer.appendBuffer(segment); await tick(); }
  const t = b.provenance(el).tracks[0];
  assert.equal(t.bufferedComplete,true);
  const query = {trackId:t.id,tracks:[{id:t.id,revision:t.revision,length:t.retainedBytes}],partIndex:1,subOffset:0,requestId:'first'};
  assert.equal(b.exportChunk(el,query)?.pending,true);
  await tick();
  for(let i=0;i<100;i++) assert.equal(b.exportChunk(el,{...query,requestId:'busy-'+i}),null);
  assert.equal(reads,1);
  releaseRead();
  await tick();
  assert.equal(reads,1);
  assert.equal(b.provenance(el).tracks[0].bufferedComplete,true);
  assert.equal(b.exportChunk(el,{...query,requestId:'fresh'})?.pending,true);
  await tick();
  const reply=JSON.parse(el.getAttribute('data-vesper-mse-export-chunk'));
  assert.equal(reply.requestId,'fresh');
  assert.equal(reply.byteLength,384*1024);
  assert.deepEqual(globalThis.Buffer.from(reply.chunk,'base64'),globalThis.Buffer.from(segment.subarray(0,384*1024)));
  assert.equal(reads,2);
  assert.equal(source.activeSourceBuffers[0],buffer);
});

test('timeline-edited MSE releases unusable playback bytes but preserves source evidence', async () => {
  const b = setup(), { el, buffer } = b.player();
  const bytes = new Uint8Array(readFileSync(new URL('../Vesper.Tests/Fixtures/Media/instinct-mse.mp4', import.meta.url)));
  el.duration = 10;
  el.buffered = buffer.buffered;
  buffer.appendBuffer(bytes);
  assert.ok(b.provenance(el).tracks[0].retainedBytes > 0);
  buffer.timestampOffset = 2;
  const segment = fragment();
  await new b.FetchResponse('https://cdn.test/edited.m4s', 'video/mp4', segment.buffer).arrayBuffer();
  buffer.appendBuffer(segment);
  const track = b.provenance(el).tracks[0];
  assert.equal(track.bufferedComplete, false);
  assert.equal(track.retainedBytes, 0);
  assert.equal(b.request(el)[0].path, 'https://cdn.test/edited.m4s');
  buffer.appendBuffer(segment);
  assert.equal(b.provenance(el).tracks[0].retainedBytes, 0);
});

test('finite open MSE snapshots require full current playback duration and immutable track revision', () => {
  const b=setup(),{el,source,buffer}=b.player();
  el.duration=10; el.buffered=buffer.buffered; source.readyState='open'; source.duration=10;
  const bytes=readFileSync(new URL('../Vesper.Tests/Fixtures/Media/instinct-mse.mp4',import.meta.url));
  buffer.appendBuffer(new Uint8Array(bytes));
  const track=b.provenance(el).tracks[0];
  assert.equal(track.ended,false); assert.equal(track.bufferedComplete,true); assert.equal(track.durationMs,10000);
  const tracks=[{id:track.id,revision:track.revision,length:track.retainedBytes}];
  assert.equal(b.exportChunk(el,{tracks,validateOnly:true}),null);
  assert.equal(b.exportChunk(el,{tracks,durationMs:10000,validateOnly:true}).valid,true);
  source.duration=11;
  assert.equal(b.provenance(el).tracks[0].bufferedComplete,false);
  assert.equal(b.exportChunk(el,{tracks,durationMs:10000,validateOnly:true}),null);
  source.duration=10;buffer.updating=true;
  assert.equal(b.provenance(el).tracks[0].bufferedComplete,false);
  buffer.updating=false; el.duration=source.duration=11;
  assert.equal(b.exportChunk(el,{tracks,durationMs:10000,validateOnly:true}),null);
  el.duration=source.duration=10; buffer.appendBuffer(new Uint8Array([1,2,3]));
  assert.equal(b.exportChunk(el,{tracks,durationMs:10000,validateOnly:true}),null);
});

test('active object URL survives feed churn without crossing source replacement', async () => {
  const b=setup(), a=b.player(), bytes=fragment();
  await new b.FetchResponse('https://cdn.test/live.m4s','video/mp4',bytes.buffer).arrayBuffer();
  a.buffer.appendBuffer(bytes);
  assert.equal(b.request(a.el)[0].path,'https://cdn.test/live.m4s');
  const others=Array.from({length:40},()=>b.player());
  assert.equal(b.request(a.el)[0].path,'https://cdn.test/live.m4s');
  a.el.currentSrc=others.at(-1).el.currentSrc;
  assert.deepEqual(b.request(a.el),[]);
  a.el.currentSrc='https://site.test/new.mp4';
  assert.deepEqual(b.request(a.el),[]);
});

test('partitioned initialization and thousands of tiny appends preserve exact bytes in bounded chunks', () => {
  const b=setup(), {el,buffer}=b.player();
  el.duration=10;el.buffered=buffer.buffered;
  const input=readFileSync(new URL('../Vesper.Tests/Fixtures/Media/instinct-mse.mp4',import.meta.url));
  for(let start=0;start<input.length;start+=7) buffer.appendBuffer(new Uint8Array(input.subarray(start,start+7)));
  const track=b.provenance(el).tracks[0];
  assert.equal(track.bufferedComplete,true);
  assert.equal(track.retainedBytes,input.length);
  const tracks=[{id:track.id,revision:track.revision,length:track.retainedBytes}];
  const parts=[];let partIndex=0,subOffset=0;
  while(true){
    const next=b.exportChunk(el,{tracks,trackId:track.id,partIndex,subOffset});
    assert(next?.chunk);
    parts.push(Buffer.from(next.chunk,'base64'));
    if(next.finishedAfterThis)break;
    partIndex=next.nextPartIndex;subOffset=next.nextSubOffset;
    assert(parts.length<8,'tiny appends should be coalesced');
  }
  assert.deepEqual(Buffer.concat(parts),input);
});

test('open, timestamp-adjusted, window-clipped and sequence-mode MSE tracks cannot be exported as complete',()=>{
  for(const mutation of ['open','offset','window','sequence']){
    const b=setup(), {source,el,buffer}=b.player();
    el.duration=10;el.buffered=buffer.buffered;
    if(mutation==='open')source.readyState='open';
    if(mutation==='offset')buffer.timestampOffset=5;
    if(mutation==='window')buffer.appendWindowStart=0.5;
    if(mutation==='sequence')buffer.mode='sequence';
    const box=type=>Uint8Array.of(0,0,0,8,...[...type].map(c=>c.charCodeAt(0)));
    buffer.appendBuffer(Uint8Array.of(...box('ftyp'),...box('moov')));
    buffer.appendBuffer(box('mdat'));
    assert.equal(b.provenance(el).tracks[0].bufferedComplete,false,mutation);
  }
});

test('export snapshot rejects equal-length replacement and added or removed active tracks', () => {
  const b=setup(), {source,el,buffer}=b.player();
  el.duration=10;el.buffered=buffer.buffered;
  const box=type=>Uint8Array.of(0,0,0,8,...[...type].map(c=>c.charCodeAt(0)));
  const init=Uint8Array.of(...box('ftyp'),...box('moov'));
  const append=(track)=>{track.appendBuffer(init);track.appendBuffer(box('mdat'));};
  const snapshot=()=>b.provenance(el).tracks.map(t=>({id:t.id,revision:t.revision,length:t.retainedBytes}));
  append(buffer);
  const before=snapshot();
  assert.equal(b.exportChunk(el,{tracks:before,validateOnly:true}).valid,true);
  assert.ok(b.exportChunk(el,{tracks:before,trackId:before[0].id,partIndex:0,subOffset:0}).chunk);
  buffer.remove(0,Infinity);
  buffer.buffered={length:0};append(buffer);
  buffer.buffered=el.buffered;
  const after=snapshot();
  assert.equal(after[0].length,before[0].length);
  assert.notEqual(after[0].revision,before[0].revision);
  assert.equal(b.exportChunk(el,{tracks:before,validateOnly:true}),null);
  assert.equal(b.exportChunk(el,{tracks:after,validateOnly:true}).valid,true);
  const audio=source.addSourceBuffer('audio/mp4');append(audio);
  assert.equal(b.exportChunk(el,{tracks:after,validateOnly:true}),null);
  const both=snapshot();
  assert.equal(b.exportChunk(el,{tracks:both,validateOnly:true}).valid,true);
  source.removeSourceBuffer(audio);
  assert.equal(b.exportChunk(el,{tracks:both,validateOnly:true}),null);
});

test('exact response buffer is associated with only the SourceBuffer that receives it', async () => {
  const b = setup(), a = b.player(), neighbour = b.player();
  const bytes = new ArrayBuffer(16);
  const response = new b.FetchResponse('https://cdn.test/movie-1234/segment.m4s?private=token', 'video/mp4', bytes);
  const promise = response.arrayBuffer();
  assert.equal(promise, response.promise);
  assert.equal(await promise, bytes);
  a.buffer.appendBuffer(new Uint8Array(bytes));
  assert.equal(a.buffer.last.buffer, bytes);
  assert.deepEqual(b.request(a.el), [{path:'https://cdn.test/movie-1234/segment.m4s', seen:100000}]);
  assert.deepEqual(b.request(neighbour.el), []);
  b.advance(120001);
  assert.deepEqual(b.request(a.el), []);
});

test('only current active tracks contribute source witnesses after replacement or changeType', async () => {
  const b = setup(), a = b.player();
  const audio = a.source.addSourceBuffer('audio/mp4');
  const attach = async (buffer, name) => {
    const bytes = new ArrayBuffer(16);
    await new b.FetchResponse('https://cdn.test/' + name + '.mp4', 'video/mp4', bytes).arrayBuffer();
    buffer.appendBuffer(bytes);
  };
  await attach(a.buffer, 'old-video');
  await attach(audio, 'audio');
  assert.equal(b.request(a.el).length, 2);
  a.buffer.changeType('video/webm');
  assert.deepEqual(b.request(a.el).map(item => item.path), ['https://cdn.test/audio.mp4']);
  await attach(a.buffer, 'new-video');
  assert.equal(b.request(a.el).length, 2);
  a.source.removeSourceBuffer(audio);
  assert.deepEqual(b.request(a.el).map(item => item.path), ['https://cdn.test/new-video.mp4']);
  a.buffer.remove(0, Infinity);
  assert.deepEqual(b.request(a.el), []);
});

test('a media response fetched before MediaSource creation retains exact object provenance', async () => {
  const b = setup(), bytes = new ArrayBuffer(16);
  await new b.FetchResponse('https://cdn.test/early.mp4?session=private', 'video/mp4', bytes).arrayBuffer();
  const a = b.player(), neighbour = b.player();
  a.buffer.appendBuffer(bytes);
  assert.deepEqual(b.request(a.el), [{path:'https://cdn.test/early.mp4',seen:100000}]);
  assert.deepEqual(b.request(neighbour.el), []);
});

test('object-backed MSE emits provenance for its own active buffers only', async () => {
  const b = setup();
  const source = new b.MediaSource(), neighbour = new b.MediaSource();
  const a = new b.Player(''), other = new b.Player('');
  a.srcObject = source;
  other.srcObject = neighbour;
  const buffer = source.addSourceBuffer('video/mp4');
  neighbour.addSourceBuffer('video/mp4');
  const bytes = new ArrayBuffer(16);
  await new b.FetchResponse('https://cdn.test/clip.mp4?session=private', 'video/mp4', bytes).arrayBuffer();
  buffer.appendBuffer(bytes);
  assert.equal(b.provenance(a).kind, 'mse');
  assert.deepEqual(b.request(a), [{path:'https://cdn.test/clip.mp4',seen:100000}]);
  assert.deepEqual(b.request(other), []);
  a.mediaKeys = {};
  assert.deepEqual(b.request(a), []);
  a.mediaKeys = null;
  const stale = b.player();
  a.currentSrc = stale.el.currentSrc;
  a.srcObject = {};
  assert.deepEqual(b.request(a), []);
  assert.deepEqual(b.provenance(a).tracks, []);
});

test('direct media Blob URL retains only its own response provenance', async () => {
  const b = setup(), blob = new Blob(['media'], {type:'video/mp4'});
  const response = new b.FetchResponse('https://cdn.test/clip.mp4?session=private', 'video/mp4', blob);
  assert.equal(response.blob(),response.promise);
  assert.equal(await response.promise,blob);
  const player = new b.Player(b.WitnessURL.createObjectURL(blob));
  const unrelated = new b.Player(b.WitnessURL.createObjectURL(new Blob(['media'],{type:'video/mp4'})));
  assert.deepEqual(b.request(player), [{path:'https://cdn.test/clip.mp4',seen:100000}]);
  assert.deepEqual(b.request(unrelated),[]);
  b.advance(120001);
  assert.deepEqual(b.request(player),[]);
});

test('equal-length unrelated buffers and non-media responses do not create provenance', async () => {
  const b = setup(), a = b.player();
  const bytes = new ArrayBuffer(16);
  await new b.FetchResponse('https://cdn.test/clip.m4s', 'video/mp4', bytes).arrayBuffer();
  a.buffer.appendBuffer(new ArrayBuffer(16));
  await new b.FetchResponse('https://cdn.test/account', 'application/json', bytes).arrayBuffer();
  a.buffer.appendBuffer(new ArrayBuffer(16));
  assert.deepEqual(b.request(a.el), []);
});

test('media evidence graph ranks without confusing duration or directory with asset identity', () => {
  const context = vm.createContext({ URL });
  vm.runInContext(script('vesper-evidence-graph'), context);
  vm.runInContext(script('media-evidence'), context);
  const graph = context.VesperMediaEvidence;
  const entry = (url, duration) => ({source:{url}, reply:{ok:true,data:{duration,choices:[{height:720,hasVideo:true}]}}});
  const first = entry('https://cdn.test/movie-1234/manifest.mpd',60);
  const second = entry('https://cdn.test/movie-5678/manifest.mpd',60);
  const input = {sources:[second,first], player:{durationSeconds:60,height:720},
    fragments:['https://cdn.test/movie-1234/seg1.m4s','https://cdn.test/movie-1234/seg2.m4s']};
  const result = graph.associate(input);
  assert.equal(result.nodes[0].entry,first);
  assert.equal(result.selected,null);
  assert.equal(graph.associate({...input,currentUrl:second.source.url}).selected,second);
  assert.equal(graph.associate({...input,sources:[first]}).selected,null);
});


 test('same CDN path and duration cannot outrank an exact player resource match', () => {
  const context = vm.createContext({ URL });
  vm.runInContext(script('vesper-evidence-graph'), context);
  vm.runInContext(script('media-evidence'), context);
  const graph = context.VesperMediaEvidence;
  const entry = url => ({source:{url},reply:{ok:true,data:{duration:60,choices:[{height:720,hasVideo:true}]}}});
  const other = entry('https://cdn.test/movie-1234/video.mp4?clip=other');
  const correct = entry('https://cdn.test/movie-1234/video.mp4?clip=current');
  const result = graph.associate({sources:[other,correct],player:{durationSeconds:60,height:720},
    fragments:['https://cdn.test/movie-1234/video.mp4'],exactResources:[correct.source.url]});
  assert.equal(result.nodes[0].entry,correct);
  assert.ok(result.nodes[0].edges.some(edge=>edge.kind==='player-resource'));
  assert.equal(result.selected,null,'a ranking hint must not authorize automatic selection');
});

 test('parsed manifest membership ranks verified streams without claiming ownership', () => {
  const context = vm.createContext({ URL });
  vm.runInContext(script('vesper-evidence-graph'), context);
  vm.runInContext(script('media-evidence'), context);
  const graph = context.VesperMediaEvidence;
  const witnesses=Array.from({length:24},(_,i)=>i.toString(16).padStart(64,'0'));
  const entry = (url, matches, proof=[]) => ({source:{url},reply:{ok:true,data:{duration:60,playbackMatches:matches,
    playbackCatalogueComplete:true,playbackWitnesses:proof,choices:[{height:720,hasVideo:true}]}}});
  const unrelated = entry('https://cdn.test/nearby.mpd',0);
  const actual = entry('https://cdn.test/unfamiliar.mpd',24,witnesses);
  const result = graph.associate({sources:[unrelated,actual],player:{durationSeconds:60,height:720},playbackFingerprints:witnesses});
  for(const bad of [entry('https://cdn.test/count.mpd',24),entry('https://cdn.test/foreign.mpd',1,['f'.repeat(64)]),
    entry('https://cdn.test/duplicate.mpd',2,[witnesses[0],witnesses[0]])])
    assert.equal(graph.manifestMatches(bad.reply,witnesses),0);
  assert.equal(result.nodes[0].entry,actual);
  assert.ok(result.nodes[0].edges.some(edge=>edge.kind==='manifest-segment'));
  assert.equal(result.selected,null);
  assert.equal(graph.associate({sources:[entry('https://cdn.test/bad.mpd',999),unrelated]}).nodes[0].edges.length,0);
});

function fragment(seed = 1) {
  const bytes = new Uint8Array(264);
  new DataView(bytes.buffer).setUint32(0, bytes.length);
  bytes.set([109,100,97,116],4);
  for (let i=8;i<bytes.length;i++) bytes[i]=(i*37+seed*13+i*i)%251;
  return bytes;
}

test('copied media buffers yield a scoped path hint without exact resource authority', async () => {
  const b=setup(), a=b.player(), other=b.player(), bytes=fragment();
  await new b.FetchResponse('https://cdn.test/clip.m4s?secret=1','video/mp4',bytes.buffer).arrayBuffer();
  const copied=bytes.slice();
  a.buffer.appendBuffer(copied);
  assert.deepEqual(b.request(a.el),[{path:'https://cdn.test/clip.m4s',seen:100000}]);
  assert.deepEqual(b.request(other.el),[]);
  a.el.mediaKeys={};
  assert.deepEqual(b.request(a.el),[]);
});

test('distinct request instances with identical samples remain ambiguous', async () => {
  const b=setup(), a=b.player(), bytes=fragment();
  await new b.FetchResponse('https://cdn.test/a.m4s','video/mp4',bytes.buffer).arrayBuffer();
  await new b.FetchResponse('https://cdn.test/b.m4s','video/mp4',bytes.slice().buffer).arrayBuffer();
  a.buffer.appendBuffer(bytes.slice());
  assert.deepEqual(b.request(a.el),[]);
});

test('sample evidence expires and unrelated or low-entropy payloads are not associated', async () => {
  const b=setup(), a=b.player(), bytes=fragment();
  await new b.FetchResponse('https://cdn.test/a.m4s','video/mp4',bytes.buffer).arrayBuffer();
  a.buffer.appendBuffer(fragment(2));
  assert.deepEqual(b.request(a.el),[]);
  b.advance(120001);
  a.buffer.appendBuffer(bytes.slice());
  assert.deepEqual(b.request(a.el),[]);
});

test('header-only transformations retain the media sample but flat payloads do not', async () => {
  const b=setup(), a=b.player(), bytes=fragment();
  await new b.FetchResponse('https://cdn.test/transformed.m4s','video/mp4',bytes.buffer).arrayBuffer();
  const transformed=new Uint8Array(bytes.length+8);
  new DataView(transformed.buffer).setUint32(0,8);
  transformed.set([102,114,101,101],4); // extra free box
  transformed.set(bytes,8);
  a.buffer.appendBuffer(transformed);
  a.buffer.appendBuffer(transformed.slice());
  assert.deepEqual(b.request(a.el),[{path:'https://cdn.test/transformed.m4s',seen:100000}]);
  const flat=fragment(); flat.fill(0,8);
  await new b.FetchResponse('https://cdn.test/flat.m4s','video/mp4',flat.buffer).arrayBuffer();
  const other=b.player();other.buffer.appendBuffer(flat.slice());
  assert.deepEqual(b.request(other.el),[]);
});

test('copied WebM and TS observations are scoped hints, not exact fingerprints', async () => {
  for (const kind of ['webm','ts']) {
    const b=setup(), a=b.player(), other=b.player();
    const bytes=new Uint8Array(kind==='ts'?188*5:512);
    for(let i=0;i<bytes.length;i++) bytes[i]=(i*i+37*i)%251;
    if(kind==='ts') for(let i=0;i<bytes.length;i+=188){bytes[i]=0x47;bytes[i+3]=0x10}
    else new DataView(bytes.buffer).setUint32(0,0x1f43b675);
    await new b.FetchResponse('https://cdn.test/clip.'+kind,'video/'+(kind==='ts'?'mp2t':'webm'),bytes.buffer).arrayBuffer();
    a.buffer.appendBuffer(bytes.slice());
    assert.deepEqual(b.request(a.el),[{path:'https://cdn.test/clip.'+kind,seen:100000}]);
    assert.deepEqual(b.request(other.el),[]);
  }
});
test('mutated sampled buffers lose exact provenance instead of certifying altered media',async()=>{
  const b=setup(), a=b.player(), bytes=fragment();
  await new b.FetchResponse('https://cdn.test/clip.m4s','video/mp4',bytes.buffer).arrayBuffer();
  bytes[8]^=0xff;
  a.buffer.appendBuffer(bytes);
  assert.deepEqual(b.request(a.el),[]);
});

test('mid-payload mutations and subsequent ArrayBuffer copies cannot restore source evidence', async () => {
  const b=setup(), a=b.player(), other=b.player(), bytes=fragment();
  await new b.FetchResponse('https://cdn.test/clip.m4s','video/mp4',bytes.buffer).arrayBuffer();
  bytes[136]^=0xff;
  a.buffer.appendBuffer(bytes);
  other.buffer.appendBuffer(bytes.buffer.slice(0));
  assert.deepEqual(b.request(a.el),[]);
  assert.deepEqual(b.request(other.el),[]);
});

test('a derived buffer does not renew expired network provenance', async () => {
  const b=setup(), a=b.player(), bytes=fragment();
  await new b.FetchResponse('https://cdn.test/clip.m4s','video/mp4',bytes.buffer).arrayBuffer();
  b.advance(119000);
  const copy=bytes.buffer.slice(0);
  b.advance(1001);
  a.buffer.appendBuffer(copy);
  assert.deepEqual(b.request(a.el),[]);
});

test('late appends cannot renew the original network evidence lifetime', async () => {
  const b=setup(), a=b.player(), bytes=fragment();
  await new b.FetchResponse('https://cdn.test/old.m4s','video/mp4',bytes.buffer).arrayBuffer();
  b.advance(119000);
  a.buffer.appendBuffer(bytes);
  assert.equal(b.request(a.el).length,1);
  b.advance(1001);
  assert.deepEqual(b.request(a.el),[]);
});

test('XHR rereads and delayed first access cannot restore old response authority; new requests can', () => {
  const b=setup(), a=b.player(), xhr=new b.Xhr(), bytes=fragment();
  xhr.open('GET','https://cdn.test/old.m4s'); xhr.send(); xhr.finish(bytes.buffer);
  a.buffer.appendBuffer(xhr.response);
  assert.equal(b.request(a.el).length,1);
  b.advance(120001);
  a.buffer.appendBuffer(xhr.response);
  assert.deepEqual(b.request(a.el),[]);
  xhr.open('GET','https://cdn.test/delayed.m4s'); xhr.send(); xhr.finish(fragment(2).buffer);
  b.advance(120001);
  a.buffer.appendBuffer(xhr.response);
  assert.deepEqual(b.request(a.el),[]);
  xhr.open('GET','https://cdn.test/new.m4s'); xhr.send(); xhr.finish(fragment(3).buffer);
  a.buffer.appendBuffer(xhr.response);
  assert.equal(b.request(a.el)[0].path,'https://cdn.test/new.m4s');
});

test('a shared last mdat cannot identify a copied multi-payload response', async () => {
  const b=setup(), a=b.player();
  const join=(first,last)=>{const result=new Uint8Array(first.length+last.length);
    result.set(first); result.set(last,first.length); return result;};
  const bytes=join(fragment(1),fragment(3));
  await new b.FetchResponse('https://cdn.test/clip.m4s','video/mp4',bytes.buffer).arrayBuffer();
  a.buffer.appendBuffer(join(fragment(2),fragment(3)));
  assert.deepEqual(b.request(a.el),[]);
});

test('copied multi-payload buffers associate only when all distinctive payloads match in order', async () => {
  const b=setup(), a=b.player(), other=b.player();
  const first=fragment(1), second=fragment(3);
  const bytes=new Uint8Array(first.length+second.length);
  bytes.set(first); bytes.set(second,first.length);
  await new b.FetchResponse('https://cdn.test/whole.m4s?secret=1','video/mp4',bytes.buffer).arrayBuffer();
  a.buffer.appendBuffer(bytes.slice());
  assert.deepEqual(b.request(a.el),[{path:'https://cdn.test/whole.m4s',seen:100000}]);
  other.buffer.appendBuffer(second.slice());
  assert.deepEqual(b.request(other.el),[]);
});

test('streaming ReadableStream reader chunks associate with the SourceBuffer that appends them', async () => {
  const b = setup(), a = b.player(), neighbour = b.player();
  class MockReader {
    constructor(chunks, stream) { this.chunks = chunks; this.stream = stream; }
    async read() { return this.chunks.length ? { done: false, value: this.chunks.shift() } : { done: true, value: undefined }; }
  }
  class MockStream {
    constructor(chunks) { this.chunks = chunks; }
    getReader() { return new MockReader(this.chunks, this); }
  }
  const chunk = new Uint8Array([1, 2, 3, 4, 5, 6, 7, 8]);
  class StreamResponse extends b.FetchResponse {
    get body() { return new MockStream([chunk]); }
  }
  // Re-run witness inside a context providing ReadableStream globals.
  let time = 100_000, serial = 0;
  const listeners = new Map();
  class StreamURL extends URL { static createObjectURL() { return 'blob:https://site.test/' + ++serial; } }
  class StreamBuf { appendBuffer(value) { this.last = value; } }
  class StreamMS {
    activeSourceBuffers = [];
    addSourceBuffer() {
      const buffer = new StreamBuf();
      this.activeSourceBuffers.push(buffer);
      return buffer;
    }
  }
  class StreamPlayer { constructor(src) { this.currentSrc = src; this.attributes = new Map(); } setAttribute(k, v) { this.attributes.set(k, v); } }
  class FetchRes {
    constructor(url, mime, stream) { this._url = url; this._mime = mime; this._stream = stream; this.headers = { get: () => mime }; }
    get url() { return this._url; }
    get body() { return this._stream; }
    arrayBuffer() { return Promise.resolve(new ArrayBuffer(0)); }
    blob() { return Promise.resolve(new ArrayBuffer(0)); }
  }
  const ctx = vm.createContext({
    URL: StreamURL, MediaSource: StreamMS, SourceBuffer: StreamBuf, HTMLMediaElement: StreamPlayer,
    Response: FetchRes, ReadableStream: MockStream, ReadableStreamDefaultReader: MockReader,
    WeakRef, ArrayBuffer, Blob, Date: class extends Date { static now() { return time; } },
    document: { addEventListener: (t, fn) => listeners.set(t, fn) }
  });
  vm.runInContext(script('media-source-witness'), ctx);
  listeners.get('vesper-retention-policy')({detail:true});
  const ms = new StreamMS();
  const el = new StreamPlayer(StreamURL.createObjectURL(ms));
  const buf = ms.addSourceBuffer('video/mp4');
  const reader = new FetchRes('https://cdninstagram.com/v/clip.mp4?bytestart=0&byteend=999', 'video/mp4', new MockStream([chunk])).body.getReader();
  const res = await reader.read();
  buf.appendBuffer(res.value);
  listeners.get('vesper-media-provenance-request')({ target: el });
  assert.deepEqual(JSON.parse(el.attributes.get('data-vesper-media-provenance')).paths,
    [{ path: 'https://cdninstagram.com/v/clip.mp4', seen: 100_000, canonicalUrl: 'https://cdninstagram.com/v/clip.mp4' }]);
  assert.ok(a && neighbour && b);
});

test('a finite complete reset allows an independently complete replacement track',()=>{
  const b=setup(),{el,buffer}=b.player();
  const bytes=new Uint8Array(readFileSync(new URL('../Vesper.Tests/Fixtures/Media/instinct-mse.mp4',import.meta.url)));
  el.duration=10;el.buffered=buffer.buffered;
  buffer.appendBuffer(bytes);
  assert.equal(b.provenance(el).tracks[0].bufferedComplete,true);
  buffer.remove(0,10);
  buffer.buffered={length:0};
  buffer.appendBuffer(bytes);
  buffer.buffered=el.buffered;
  assert.equal(b.provenance(el).tracks[0].bufferedComplete,true);
});
test('empty reset with partitioned replacement initialization preserves every new byte',async()=>{
  const b=setup(),{el,buffer}=b.player();
  el.duration=10;el.buffered=buffer.buffered;
  const input=readFileSync(new URL('../Vesper.Tests/Fixtures/Media/instinct-mse.mp4',import.meta.url));
  const split=input.readUInt32BE(0);
  const previous=Uint8Array.of(...input.subarray(0,1252),...fragment(99));
  await new b.FetchResponse('https://cdn.test/old.mp4','video/mp4',previous.buffer).arrayBuffer();
  buffer.appendBuffer(previous);
  buffer.remove(0,10);
  buffer.buffered={length:0};
  buffer.appendBuffer(new Uint8Array(input.subarray(0,split)));
  assert.equal(b.provenance(el).tracks[0].bufferedComplete,false);
  buffer.appendBuffer(new Uint8Array(input.subarray(split)));
  buffer.buffered=el.buffered;
  const track=b.provenance(el).tracks[0];
  assert.equal(track.bufferedComplete,true);
  assert.equal(track.retainedBytes,input.length);
  assert.equal(b.request(el).some(row=>row.path==='https://cdn.test/old.mp4'),false);
  const tracks=[{id:track.id,revision:track.revision,length:track.retainedBytes}];
  const result=b.exportChunk(el,{tracks,trackId:track.id,partIndex:0,subOffset:0});
  assert(result?.chunk);
  assert.deepEqual(Buffer.from(result.chunk,'base64').subarray(0,split),input.subarray(0,split));
});

test('an identical init-only append after init and media preserves the original retained artifact',()=>{
  const b=setup(),{el,buffer}=b.player();
  el.duration=10;el.buffered=buffer.buffered;
  const box=type=>Uint8Array.of(0,0,0,8,...[...type].map(c=>c.charCodeAt(0)));
  const init=Uint8Array.of(...box('ftyp'),...box('moov'));
  const bytes=Uint8Array.of(...init,...box('mdat'));
  buffer.appendBuffer(bytes);buffer.appendBuffer(init);
  const track=b.provenance(el).tracks[0];
  assert.equal(track.bufferedComplete,true);
  assert.equal(track.retainedBytes,bytes.length);
});

test('only a complete non-range response identifies an initialization or media fragment as non-standalone',async()=>{
  const box=type=>Uint8Array.of(0,0,0,8,...[...type].map(c=>c.charCodeAt(0)));
  for(const mode of ['fragment','init','full','range','unknown-status']){
    const b=setup(),a=b.player();
    const init=Uint8Array.of(...box('ftyp'),...box('moov'));
    const bytes=mode==='init'?init:mode==='full'?Uint8Array.of(...init,...fragment()):fragment();
    const response=new b.FetchResponse('https://cdn.test/opaque?id=1','video/mp4',bytes.buffer);
    response.status=mode==='range'?206:mode==='unknown-status'?undefined:200;
    await response.arrayBuffer();
    a.buffer.appendBuffer(bytes);
    const row=b.request(a.el)[0];
    assert.ok(row,mode);
    assert.equal(row.fragmentOnly===true,mode==='fragment'||mode==='init',mode);
  }
});

test('copied signed range payloads keep a separate response digest without replacing exact evidence',async()=>{
  const b=setup(),a=b.player(),bytes=fragment();
  b.context.TextEncoder=TextEncoder;
  b.context.crypto={subtle:{digest:async(_algorithm,input)=>new Uint8Array(32).fill(input.length%251).buffer}};
  const address='https://cdn.test/clip.mp4?sig=1&bytestart=0&byteend=263';
  await new b.FetchResponse(address,'video/mp4',bytes.buffer).arrayBuffer();
  await new Promise(resolve=>setImmediate(resolve));
  a.buffer.appendBuffer(bytes);
  a.buffer.appendBuffer(bytes.slice());
  const rows=b.request(a.el);
  assert.ok(rows.some(row=>row.fingerprint && !row.sampleFingerprint));
  assert.ok(rows.some(row=>row.sampleFingerprint && !row.fingerprint && !row.canonicalUrl));
  assert.equal(rows.find(row=>row.fingerprint).fingerprint,rows.find(row=>row.sampleFingerprint).sampleFingerprint);
});

test('a blob feed player can recover its post only from an exact active-buffer source',async()=>{
  const b=setup('https://www.tiktok.com'), a=b.player(), neighbor=b.player();
  b.context.TextEncoder=TextEncoder;
  b.context.crypto={subtle:{digest:async(_algorithm,input)=>new Uint8Array(32).fill(input.length%251).buffer}};
  const url='https://v16-webapp-prime.tiktok.com/video/tos/full.mp4?sig=fixture';
  const id='7712183433530871060';
  await new b.FetchResponse('https://www.tiktok.com/api/feed/','application/json',
    {itemList:[{id,video:{duration:28,playAddr:url}}]}).json();
  a.el.duration=neighbor.el.duration=28;
  assert.equal(b.postIdentity(a.el),null);
  const box=type=>Uint8Array.of(0,0,0,8,...[...type].map(c=>c.charCodeAt(0)));
  const bytes=Uint8Array.of(...box('ftyp'),...box('moov'),...fragment());
  const response=new b.FetchResponse(url,'video/mp4',bytes.buffer);response.status=200;
  await response.arrayBuffer();
  await new Promise(resolve=>setImmediate(resolve));
  a.buffer.appendBuffer(bytes);
  assert.equal(b.postIdentity(a.el),'tiktok:'+id);
  assert.equal(b.postIdentity(neighbor.el),null);
  a.source.removeSourceBuffer(a.buffer);
  assert.equal(b.postIdentity(a.el),null);
});

test('immutable fetched Blob conversion and slicing preserve only their original scoped provenance', async () => {
  const b=setup();
  const data=fragment();
  const url='https://cdn.test/media.mp4?sig=original';
  const blob=new Blob([data],{type:'video/mp4'});
  const response=new b.FetchResponse(url,'video/mp4',blob);
  response.status=200;
  await response.blob();
  const a=b.player();
  a.buffer.appendBuffer(await blob.arrayBuffer());
  assert.ok(b.request(a.el).some(row=>row.path==='https://cdn.test/media.mp4'));
  const child=blob.slice(0,blob.size,'video/mp4');
  const other=b.player();
  other.buffer.appendBuffer(await child.arrayBuffer());
  assert.ok(b.request(other.el).some(row=>row.path==='https://cdn.test/media.mp4'));
  const fabricated=b.player();
  fabricated.buffer.appendBuffer(await new Blob([new Uint8Array(256)]).arrayBuffer());
  assert.equal(b.request(fabricated.el).length,0);
  b.advance(121000);
  const expired=b.player();
  expired.buffer.appendBuffer(await child.arrayBuffer());
  assert.equal(b.request(expired.el).length,0);
});

test('accepted MP4 appends retain bounded payload hashes across incomplete playback and clear them on reset', async () => {
  const b=setup(),a=b.player(),payload=Uint8Array.from({length:1024},(_,i)=>(i*29+Math.floor(i/7))%251);
  b.context.crypto={subtle:{digest:async(_algo,data)=>webcrypto.subtle.digest('SHA-256',data)}};
  const box=(type,bytes)=>{const result=new Uint8Array(8+bytes.length);new DataView(result.buffer).setUint32(0,result.length);result.set([...type].map(c=>c.charCodeAt(0)),4);result.set(bytes,8);return result;};
  a.buffer.appendBuffer(box('mdat',payload));
  const expected=Buffer.from(await webcrypto.subtle.digest('SHA-256',payload.slice(0,512))).toString('hex');
  for(let i=0;i<20&&!b.provenance(a.el).tracks[0].payloadFingerprints.length;i++)await new Promise(r=>setTimeout(r,5));
  assert.deepEqual(b.provenance(a.el).tracks[0].payloadFingerprints,[expected]);
  assert.equal(b.provenance(a.el).tracks[0].bufferedComplete,false);
  a.buffer.changeType('video/mp4');
  assert.deepEqual(b.provenance(a.el).tracks[0].payloadFingerprints,[]);
});

test('MP4 samples survive split headers and payloads without scanning nested box contents', async () => {
  const b=setup(),payload=Uint8Array.from({length:1024},(_,i)=>(i*29+Math.floor(i/7))%251);
  b.context.crypto={subtle:{digest:(_algo,data)=>webcrypto.subtle.digest('SHA-256',data)}};
  const box=(type,bytes,extended=false)=>{
    const header=extended?16:8,result=new Uint8Array(header+bytes.length),view=new DataView(result.buffer);
    view.setUint32(0,extended?1:result.length);
    result.set([...type].map(c=>c.charCodeAt(0)),4);
    if(extended)view.setUint32(12,result.length);
    result.set(bytes,header);return result;
  };
  const expected=Buffer.from(await webcrypto.subtle.digest('SHA-256',payload.slice(0,512))).toString('hex');
  for(const kind of ['ordinary','extended','to-eof']){
    const a=b.player(),bytes=box('mdat',payload,kind==='extended');
    if(kind==='to-eof')new DataView(bytes.buffer).setUint32(0,0);
    let at=0;
    for(const end of [3,7,10,19,210,410,610,bytes.length]){
      a.buffer.appendBuffer(bytes.subarray(at,end));at=end;
    }
    for(let i=0;i<20&&!b.provenance(a.el).tracks[0].payloadFingerprints.length;i++)
      await new Promise(r=>setTimeout(r,5));
    assert.deepEqual(b.provenance(a.el).tracks[0].payloadFingerprints,[expected]);
    assert.equal(b.provenance(a.el).tracks[0].bufferedComplete,false);
  }
  const nested=b.player(),inner=box('mdat',payload),outer=box('free',inner);
  nested.buffer.appendBuffer(outer.subarray(0,8));
  nested.buffer.appendBuffer(inner);
  await new Promise(r=>setTimeout(r,10));
  assert.deepEqual(b.provenance(nested.el).tracks[0].payloadFingerprints,[]);
  const reset=b.player();
  reset.buffer.appendBuffer(inner.subarray(0,100));
  reset.buffer.changeType('video/mp4');
  reset.buffer.appendBuffer(inner.subarray(100));
  await new Promise(r=>setTimeout(r,10));
  assert.deepEqual(b.provenance(reset.el).tracks[0].payloadFingerprints,[]);
});


test('empty and retired preload buffers cannot evict retained active playback',()=>{
  const b=setup('https://www.instagram.com');
  const init=Uint8Array.of(0,0,0,8,102,116,121,112,0,0,0,8,109,111,111,118);
  const data=Uint8Array.of(0,0,0,8,109,100,97,116);
  const current=b.player();current.el.duration=10;current.el.buffered=current.buffer.buffered;
  current.buffer.appendBuffer(init);current.buffer.appendBuffer(data);
  b.focus(current.el);
  const empty=Array.from({length:40},()=>b.player());
  assert.equal(b.provenance(current.el).tracks[0].bufferedComplete,true);
  for (const row of empty) {
    row.buffer.appendBuffer(init);row.buffer.appendBuffer(data);
    row.source.removeSourceBuffer(row.buffer);
  }
  assert.equal(b.provenance(current.el).tracks[0].bufferedComplete,true);
});

test('active audio and video survive feed track pressure within the unchanged budget',()=>{
  const b=setup('https://www.instagram.com');
  const init=Uint8Array.of(0,0,0,8,102,116,121,112,0,0,0,8,109,111,111,118);
  const data=Uint8Array.of(0,0,0,8,109,100,97,116);
  const current=b.player();current.el.duration=10;current.el.buffered=current.buffer.buffered;
  const audio=current.source.addSourceBuffer('audio/mp4');
  for(const track of [current.buffer,audio]){track.appendBuffer(init);track.appendBuffer(data);}
  b.playing(current.el);
  const others=Array.from({length:40},()=>{const row=b.player();b.provenance(row.el);return row;});
  for(const row of others){row.buffer.appendBuffer(init);row.buffer.appendBuffer(data);}
  const tracks=b.provenance(current.el).tracks;
  assert.equal(tracks.length,2);
  assert(tracks.every(t=>t.bufferedComplete && t.retainedBytes===24));
  assert.equal(b.provenance(others[0].el).tracks[0].retentionCause,'track-count');
  b.advance(16000);
  const more=Array.from({length:35},()=>b.player());
  for(const row of more){row.buffer.appendBuffer(init);row.buffer.appendBuffer(data);}
  assert.equal(b.provenance(current.el).tracks[0].retentionCause,'track-count');
});

test('document-memory eviction preserves explicit picker target and records cause',()=>{
  const b=setup('https://www.instagram.com');
  const init=Uint8Array.of(0,0,0,8,102,116,121,112,0,0,0,8,109,111,111,118);
  const data=new Uint8Array(16*1024*1024);
  new DataView(data.buffer).setUint32(0,data.length);data.set([109,100,97,116],4);
  const current=b.player();current.el.duration=10;current.el.buffered=current.buffer.buffered;
  current.buffer.appendBuffer(init);current.buffer.appendBuffer(data);b.focus(current.el);
  const others=Array.from({length:5},()=>b.player());
  for(const row of others){row.buffer.appendBuffer(init);row.buffer.appendBuffer(data);}
  assert.equal(b.provenance(current.el).tracks[0].bufferedComplete,true);
  assert.equal(b.provenance(others[0].el).tracks[0].retentionCause,'document-memory');
  const total=[current,...others].reduce((sum,row)=>sum+b.provenance(row.el).tracks[0].retainedBytes,0);
  assert(total<=64*1024*1024);
});

test('an evicted track recovers only after a genuinely empty buffer and fresh initialization',()=>{
  const b=setup('https://www.instagram.com');
  const init=Uint8Array.of(0,0,0,8,102,116,121,112,0,0,0,8,109,111,111,118);
  const data=Uint8Array.of(0,0,0,8,109,100,97,116);
  const first=b.player();first.el.duration=10;first.el.buffered=first.buffer.buffered;
  first.buffer.appendBuffer(init);first.buffer.appendBuffer(data);
  b.provenance(first.el); // Pin its exact object across the bounded URL registry.
  const others=Array.from({length:33},()=>b.player());
  for(const row of others){row.buffer.appendBuffer(init);row.buffer.appendBuffer(data);}
  assert.equal(b.provenance(first.el).tracks[0].retentionCause,'track-count');
  first.buffer.appendBuffer(init);first.buffer.appendBuffer(data);
  assert.equal(b.provenance(first.el).tracks[0].retainedBytes,0);
  first.buffer.buffered={length:0};
  first.buffer.appendBuffer(init);
  first.buffer.buffered={length:1,start:()=>0,end:()=>10};first.el.buffered=first.buffer.buffered;
  first.buffer.appendBuffer(data);
  assert.equal(b.provenance(first.el).tracks[0].bufferedComplete,true);
});
test('Instagram Relay text and consumed byte responses yield bounded post declarations',async()=>{
  const b=setup('https://www.instagram.com');
  const url='https://www.instagram.com/graphql/query';
  const one='https://scontent.cdninstagram.com/fixture.mp4?sig=one';
  const two='https://scontent.cdninstagram.com/fixture.mp4?sig=two';
  const id='FixtureReel1',other='FixtureReel2';
  const row=(code,video_url)=>({data:{media:{code,video_duration:10,video_url}}});
  const raw='for (;;);'+JSON.stringify(row(id,one))+'\n'+JSON.stringify(row(other,two));
  await new b.FetchResponse(url,'text/plain; charset=utf-8',raw).text();
  const player=new b.Player(one);player.duration=10;
  assert.deepEqual(b.postDeclaration(player,'instagram:'+id),[one]);
  assert.equal(b.postIdentity(player),'instagram:'+id);
  b.context.TextDecoder=TextDecoder;
  const three='https://scontent.cdninstagram.com/fixture3.mp4';
  await new b.FetchResponse(url,'application/json',new TextEncoder().encode(JSON.stringify(row('FixtureReel3',three))).buffer).arrayBuffer();
  await new Promise(resolve=>setImmediate(resolve));
  assert.deepEqual(b.postDeclaration(player,'instagram:FixtureReel3'),[three]);
  await new b.FetchResponse('https://www.instagram.com/unrelated','text/plain',JSON.stringify(row('Ignored',one))).text();
  assert.deepEqual(b.postDeclaration(player,'instagram:Ignored'),[]);
});


test('same-MediaSource continuity marker changes only on structural resets and remains player scoped', async () => {
  const b=setup(),a=b.player(),other=b.player();
  const attribute='data-vesper-media-epoch';
  const epoch=el=>{
    el.removeAttribute(attribute);
    b.epochRequest(el);
    return el.getAttribute(attribute);
  };
  const init=Uint8Array.of(0,0,0,8,102,116,121,112,0,0,0,8,109,111,111,118);
  const media=Uint8Array.of(0,0,0,8,109,100,97,116);
  assert.equal(epoch(a.el),'0');
  assert.equal(epoch(other.el),'0');
  a.buffer.appendBuffer(init);a.buffer.appendBuffer(media);a.buffer.appendBuffer(init);
  assert.equal(epoch(a.el),'0','normal append and identical init do not invalidate picker');
  a.buffer.remove(0,1);
  assert.equal(epoch(a.el),'0','ordinary partial trim does not invalidate picker');
  a.buffer.remove(0,10);
  assert.equal(epoch(a.el),'1','finite complete removal invalidates picker');
  a.buffer.buffered={length:0};
  a.buffer.appendBuffer(init);a.buffer.appendBuffer(media);
  assert.equal(epoch(a.el),'1','repopulation is not another reset');
  a.buffer.changeType('video/mp4');
  assert.equal(epoch(a.el),'2');
  a.source.removeSourceBuffer(a.buffer);
  assert.equal(epoch(a.el),'3','removing active buffer invalidates continuity');
  assert.equal(epoch(other.el),'0','unrelated player remains valid');
  a.el.mediaKeys={};
  assert.equal(epoch(a.el) ?? null,null,'protected playback provides no continuity marker');
});

test('first MP4 initialization split at a box boundary keeps continuity and provenance',async()=>{
  const b=setup(),{el,buffer}=b.player(),attribute='data-vesper-media-epoch';
  const ftyp=Uint8Array.of(0,0,0,8,102,116,121,112);
  const moov=Uint8Array.of(0,0,0,8,109,111,111,118);
  await new b.FetchResponse('https://cdn.test/init-header.mp4','video/mp4',ftyp.buffer).arrayBuffer();
  await new b.FetchResponse('https://cdn.test/init-track.mp4','video/mp4',moov.buffer).arrayBuffer();
  buffer.appendBuffer(ftyp);
  buffer.appendBuffer(moov);
  b.epochRequest(el);
  assert.equal(el.getAttribute(attribute),'0');
  const track=b.provenance(el).tracks[0];
  assert.equal(track.hasInit,true);
  assert.equal(track.retainedBytes,ftyp.length+moov.length);
  assert.equal(b.request(el).some(row=>row.path==='https://cdn.test/init-header.mp4'),true);
});

test('non-identical initialization invalidates continuity but no retained-media authority is granted',()=>{
  const b=setup(),a=b.player(),attribute='data-vesper-media-epoch';
  const epoch=()=>{
    a.el.removeAttribute(attribute);b.epochRequest(a.el);return a.el.getAttribute(attribute);
  };
  const init=Uint8Array.of(0,0,0,8,102,116,121,112,0,0,0,8,109,111,111,118);
  const different=Uint8Array.of(...init,0,0,0,8,102,114,101,101);
  a.buffer.appendBuffer(init);
  a.buffer.appendBuffer(Uint8Array.of(0,0,0,8,109,100,97,116));
  assert.equal(epoch(),'0');
  a.buffer.appendBuffer(different);
  assert.equal(epoch(),'1');
  assert.equal(b.provenance(a.el).tracks[0].bufferedComplete,false);
});


test('exact HTTP byte extents get distinct append witnesses; partial and copied bytes do not',async()=>{
  const b=setup(),a=b.player(),address='https://cdn.test/one.mp4?sig=exact';
  b.context.TextEncoder=TextEncoder;
  b.context.crypto={subtle:{digest:(_algorithm,input)=>webcrypto.subtle.digest('SHA-256',input)}};
  const load=async(start,seed,status=206)=>{
    const bytes=fragment(seed),response=new b.FetchResponse(address,'video/mp4',bytes.buffer);
    response.status=status;
    response.headers={get:name=>({'content-type':'video/mp4','content-range':'bytes '+start+'-'+(start+bytes.length-1)+'/4096','content-length':String(bytes.length)})[name]||null};
    await response.arrayBuffer();return bytes;
  };
  const first=await load(0,1),second=await load(264,2);
  a.buffer.appendBuffer(first);a.buffer.appendBuffer(second);
  const digest=async start=>Buffer.from(await webcrypto.subtle.digest('SHA-256',new TextEncoder().encode('vesper-range-v1\n'+address+'\n'+start+'\n264'))).toString('hex');
  const wanted=[await digest(0),await digest(264)].sort();
  for(let i=0;i<30&&!b.request(a.el).some(row=>row.rangeFingerprint===wanted[1]);i++)await new Promise(resolve=>setTimeout(resolve,5));
  assert.deepEqual(b.request(a.el).map(row=>row.rangeFingerprint).filter(Boolean).sort(),wanted);
  const partial=b.player(),third=await load(528,3);
  partial.buffer.appendBuffer(third.subarray(8));
  const copied=b.player();
  copied.buffer.appendBuffer(third.slice());
  const fake=b.player(),fourth=await load(792,4,200);
  fake.buffer.appendBuffer(fourth);
  await new Promise(resolve=>setTimeout(resolve,15));
  for(const player of [partial,copied,fake])assert.equal(b.request(player.el).some(row=>row.rangeFingerprint),false);
});

test('new init after partial trim revokes stale continuity when previous init is unavailable',()=>{
  const b=setup(),a=b.player(),other=b.player();
  const attr='data-vesper-media-epoch';
  const epoch=el=>{el.removeAttribute(attr);b.epochRequest(el);return el.getAttribute(attr);};
  const init=Uint8Array.of(0,0,0,8,102,116,121,112,0,0,0,8,109,111,111,118);
  const changed=Uint8Array.of(0,0,0,8,102,116,121,112,0,0,0,12,109,111,111,118,1,2,3,4);
  a.buffer.appendBuffer(init);
  a.buffer.appendBuffer(Uint8Array.of(0,0,0,8,109,100,97,116));
  a.buffer.remove(0,1);
  assert.equal(epoch(a.el),'0');
  a.buffer.appendBuffer(changed);
  assert.equal(epoch(a.el),'1');
  assert.equal(epoch(other.el),'0');
});


test('repeated exact MP4 init followed by a partitioned media box preserves the encoded artifact',()=>{
  const b=setup(),{el,buffer}=b.player();
  el.duration=10;el.buffered=buffer.buffered;
  const input=readFileSync(new URL('../Vesper.Tests/Fixtures/Media/instinct-mse.mp4',import.meta.url));
  const moov=input.readUInt32BE(0),initEnd=moov+input.readUInt32BE(moov);
  const mdat=initEnd+input.readUInt32BE(initEnd),second=mdat+input.readUInt32BE(mdat);
  assert.equal(input.toString('ascii',second+4,second+8),'moof');
  buffer.appendBuffer(new Uint8Array(input.subarray(0,second)));
  buffer.appendBuffer(new Uint8Array(Buffer.concat([input.subarray(0,initEnd),input.subarray(second,second+8)])));
  buffer.appendBuffer(new Uint8Array(input.subarray(second+8)));
  const track=b.provenance(el).tracks[0];
  assert.equal(track.bufferedComplete,true);
  assert.equal(track.retainedBytes,input.length);
  const tracks=[{id:track.id,revision:track.revision,length:track.retainedBytes}];
  const parts=[];let partIndex=0,subOffset=0;
  while(true){
    const next=b.exportChunk(el,{tracks,trackId:track.id,partIndex,subOffset});
    assert(next?.chunk);
    parts.push(Buffer.from(next.chunk,'base64'));
    if(next.finishedAfterThis)break;
    partIndex=next.nextPartIndex;subOffset=next.nextSubOffset;
    assert(parts.length<8);
  }
  assert.deepEqual(Buffer.concat(parts),input);
});

test('complete oversized MP4 initialization cannot evade the bounded prefix check',()=>{
  const b=setup(),{el,buffer}=b.player();
  const init=new Uint8Array(256*1024+16);
  const view=new DataView(init.buffer);
  view.setUint32(0,8);init.set([102,116,121,112],4);
  view.setUint32(8,init.length-8);init.set([109,111,111,118],12);
  buffer.appendBuffer(init);
  const track=b.provenance(el).tracks[0];
  assert.equal(track.hasInit,false);
  assert.equal(track.retainedBytes,0);
  assert.equal(track.retentionCause,'init-prefix-limit');
});

test('identical MP4 init accompanying another fragment keeps the previous data',()=>{
  const b=setup(),{el,buffer}=b.player();
  const init=Uint8Array.of(0,0,0,8,102,116,121,112,0,0,0,8,109,111,111,118);
  const first=fragment(1),second=fragment(2);
  buffer.appendBuffer(init);
  buffer.appendBuffer(first);
  const before=b.provenance(el).tracks[0];
  buffer.appendBuffer(Uint8Array.of(...init,...second));
  const after=b.provenance(el).tracks[0];
  assert.equal(after.hasInit,true);
  assert.equal(after.retainedBytes,before.retainedBytes+second.length);
  assert.ok(after.revision>before.revision);
  const changed=Uint8Array.of(0,0,0,8,102,116,121,112,0,0,0,9,109,111,111,118,1);
  buffer.appendBuffer(Uint8Array.of(...changed,...second));
  assert.equal(b.provenance(el).tracks[0].hasInit,false);
  assert.equal(b.provenance(el).tracks[0].retentionCause,'init-replaced');
});
