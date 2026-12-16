// Opt-in real Chrome check. Default mode never starts the native host; native mode requires an isolated registration and data directory.
// Run with Chrome for Testing or Chromium and set CHROME_PATH:
//   $env:CHROME_PATH = 'C:\\path\\to\\chrome-for-testing\\chrome-win64\\chrome.exe'
//   node tests/extension/chrome-owned-smoke.mjs
// The unpacked extension is loaded into the new profile through CDP Extensions.loadUnpacked.
// Add VESPER_NATIVE_HOST_TEST=1 only when the current account is disposable and the test host is registered there.
// Chrome always gets a fresh isolated profile. The default covers Chrome-owned and page-made files;
// native mode also needs an isolated registration in the current disposable account.
// VESPER_CAPTURE_RACE_TEST=1 compares response timing with real Chrome and a simulated helper.
import assert from 'node:assert/strict';
import { createHash } from 'node:crypto';
import { spawn } from 'node:child_process';
import { createServer } from 'node:http';
import { access, cp, mkdtemp, mkdir, readFile, readdir, rm, writeFile } from 'node:fs/promises';
import { dirname, join, resolve, sep } from 'node:path';
import { fileURLToPath } from 'node:url';

const root = resolve(dirname(fileURLToPath(import.meta.url)), '../..');
const baselineExtension = process.env.VESPER_CONTROL_BASELINE_EXTENSION;
const extension = baselineExtension ? resolve(baselineExtension) : join(root, 'extension');
const chromeExe = process.env.CHROME_PATH;
const nativeHostTest = process.env.VESPER_NATIVE_HOST_TEST === '1';
const captureRaceTest = process.env.VESPER_CAPTURE_RACE_TEST === '1';
const directControlTest = process.env.VESPER_DIRECT_CONTROL_TEST === '1';
const fenceLifecycleTest = process.env.VESPER_FENCE_LIFECYCLE_TEST === '1';
const simulatedHostTest = captureRaceTest || directControlTest;
const playerRaceTest = process.env.VESPER_PLAYER_RACE_TEST === '1';
const smartAudioTest = process.env.VESPER_SMART_AUDIO_TEST === '1';
// Opt-in matched renderer workload; run independently of capture/native tests.
const feedPerformanceTest = process.env.VESPER_FEED_PERFORMANCE_TEST === '1';
const feedPerformanceRounds = Number(process.env.VESPER_FEED_PERFORMANCE_ROUNDS || 1);
if (feedPerformanceTest && (!Number.isSafeInteger(feedPerformanceRounds) || feedPerformanceRounds < 1 || feedPerformanceRounds > 60))
  throw new Error('VESPER_FEED_PERFORMANCE_ROUNDS must be an integer from 1 to 60.');
const nativeDownloadFolder = process.env.VESPER_TEST_DOWNLOAD_FOLDER
  ? resolve(process.env.VESPER_TEST_DOWNLOAD_FOLDER) : null;
const nativeDataDirectory = process.env.VESPER_TEST_DATA_DIRECTORY
  ? resolve(process.env.VESPER_TEST_DATA_DIRECTORY) : null;
const expectedExtensionId = process.env.VESPER_EXPECTED_EXTENSION_ID;
const profileRoot = (nativeHostTest || directControlTest || fenceLifecycleTest) && process.env.VESPER_TEST_PROFILE_ROOT
  ? resolve(process.env.VESPER_TEST_PROFILE_ROOT) : root;
const manifest = JSON.parse(await readFile(join(extension, 'manifest.json'), 'utf8'));
const digest = createHash('sha256').update(Buffer.from(manifest.key, 'base64')).digest('hex').slice(0, 32);
const extensionId = [...digest].map(digit => String.fromCharCode(97 + parseInt(digit, 16))).join('');
const nativeFileName = 'vesper-native-capture-fixture.bin';
const refusalFileName = 'vesper-native-refusal-fixture.bin';
const signInFileName = 'vesper-native-signin-fixture.bin';
const delay = milliseconds => new Promise(resolve => setTimeout(resolve, milliseconds));

function installRaceBridge() {
  const smoke = globalThis.__ownershipSmoke;
  smoke.raceCalls = [];
  smoke.managed = [];
  const simulate = (_host, message, callback) => {
    if (message.type === 'browser-managed') {
      smoke.managed.push(message);
      callback({ v: 2, id: message.id, ok: true });
      return;
    }
    smoke.raceCalls.push({ type: message.type, operation: message.operation, id: message.id, url: message.items?.[0]?.originalUrl || message.items?.[0]?.url });
    const reply = fields => callback({ v: 2, id: message.id, ok: true, ...fields });
    if (message.type === 'capture-preflight')
      return reply({ data: { ready: true, siteRules: { neverCaptureHosts: [] } } });
    if (message.type === 'hello')
      return setTimeout(() => reply({ data: { siteRules: { neverCaptureHosts: [] } } }), 650);
    if (message.type === 'browser-capture' || message.type === 'browser-submit') {
      const slowProof = /\/race-(?:progressed|same-url)$/.test(message.items?.[0]?.url || '');
      return setTimeout(() => reply({ results: [{ status: 'started', transferReady: true }] }), slowProof ? 2400 : 400);
    }
    if (message.type === 'browser-transfer')
      return reply({ data: { state: message.operation === 'accept' ? 'active' : 'failed' } });
    throw new Error('Unexpected native request in capture race test: ' + message.type);
  };
  chrome.runtime.sendNativeMessage = simulate;
  chrome.runtime.connectNative = () => {
    let messageListener, disconnected, closed = false;
    return {
      onMessage: { addListener(listener) { messageListener = listener; } },
      onDisconnect: { addListener(listener) { disconnected = listener; } },
      disconnect() { closed = true; disconnected?.(); },
      postMessage(message) {
        if (message.type === 'session-open') {
          setTimeout(() => { if (!closed) messageListener({ok:true,id:message.id,data:{mux:true}}); }, 0);
          return;
        }
        if (message.type === 'browser-managed' && message.operation === 'watch') {
          smoke.managed.push(message);
          setTimeout(() => {
            if (!closed) messageListener({ ok: true, id:message.id, data: { managedDownloads: true, siteRules: { neverCaptureHosts: [] } } });
          }, 40);
          return;
        }
        simulate(null, message, reply => { if (!closed) messageListener(reply); });
      }
    };
  };
  if (chrome.runtime.sendNativeMessage !== simulate) throw new Error('Could not install the simulated native helper.');
}

class Connection {
  constructor(socket) {
    this.socket = socket;
    this.nextId = 0;
    this.pending = new Map();
    this.targetFailures = [];
    this.lifecycleEvents = [];
    socket.addEventListener('message', event => {
      const message = JSON.parse(event.data);
      if(fenceLifecycleTest && ['Runtime.executionContextCreated','ServiceWorker.workerVersionUpdated'].includes(message.method)){
        this.lifecycleEvents.push(message);
        if(this.lifecycleEvents.length>128)this.lifecycleEvents.shift();
      }
      if (message.method === 'Target.targetCrashed' || message.method === 'Inspector.targetCrashed')
        this.targetFailures.push(message);
      const waiting = this.pending.get(message.id);
      if (!waiting) return;
      this.pending.delete(message.id);
      clearTimeout(waiting.timeout);
      if (message.error) waiting.reject(new Error(message.error.message));
      else waiting.resolve(message.result || {});
    });
  }

  static async open(address) {
    const socket = new WebSocket(address);
    await new Promise((resolve, reject) => {
      socket.addEventListener('open', resolve, { once: true });
      socket.addEventListener('error', event => reject(new Error(
        'Cannot open the isolated Chrome debugger: ' + (event.message || 'connection failed'))), { once: true });
    });
    return new Connection(socket);
  }

  send(method, params = {}, sessionId) {
    const id = ++this.nextId;
    return new Promise((resolve, reject) => {
      const timeout = setTimeout(() => {
        this.pending.delete(id);
        const failures = this.targetFailures.length ? ' ' + JSON.stringify(this.targetFailures) : '';
        reject(new Error('Chrome did not answer: ' + method + failures));
      }, 8000);
      this.pending.set(id, { resolve, reject, timeout });
      this.socket.send(JSON.stringify({ id, method, params, ...(sessionId ? { sessionId } : {}) }));
    });
  }

  close() {
    this.socket.close();
    for (const waiting of this.pending.values()) {
      clearTimeout(waiting.timeout);
      waiting.reject(new Error('Chrome test ended.'));
    }
    this.pending.clear();
  }
}

async function waitFor(fn, timeoutMs, reason) {
  const until = Date.now() + timeoutMs;
  while (Date.now() < until) {
    const value = await fn();
    if (value) return value;
    await delay(100);
  }
  throw new Error(reason);
}

async function main() {
  assert.ok(!baselineExtension || directControlTest, 'Baseline override is only for isolated control qualification.');
  assert.ok(!(nativeHostTest && (simulatedHostTest || playerRaceTest)), 'Run the simulated race and registered helper separately.');
  if (nativeHostTest) {
    assert.equal(process.platform, 'win32', 'Native host acceptance requires Windows.');
    assert.ok(nativeDownloadFolder, 'VESPER_TEST_DOWNLOAD_FOLDER must point to the disposable output folder.');
    assert.ok(nativeDataDirectory, 'VESPER_TEST_DATA_DIRECTORY must point to the disposable VESPER data folder.');
    assert.equal(extensionId, expectedExtensionId, 'The test registration must allow the current extension ID.');
    const evidenceRoot = resolve(root, 'release', 'audit-evidence') + sep;
    for (const [name, path] of [['download folder', nativeDownloadFolder], ['data directory', nativeDataDirectory], ['profile root', profileRoot]]) {
      assert.ok(path.startsWith(evidenceRoot), `The native test ${name} must stay under release/audit-evidence.`);
    }
    await access(nativeDownloadFolder);
  }
  await access(chromeExe);
  const playerClip = await readFile(join(root, 'tests/Vesper.Tests/Fixtures/Media/muxed.webm'));
  const audioClip = await readFile(join(root, 'tests/Vesper.Tests/Fixtures/Media/quiet-track.mp3'));
  const mseClip = await readFile(join(root, 'tests/Vesper.Tests/Fixtures/Media/instinct-mse.mp4'));
  const profile = await mkdtemp(join(profileRoot, '.chrome-ownership-smoke-'));
  assert.equal(dirname(resolve(profile)), resolve(profileRoot));
  const downloadFolder = join(profile, 'downloads');
  await mkdir(downloadFolder);
  const bytes = Buffer.alloc(256 * 1024, 0x5a);
  let sameUrlRequests = 0;
  const serverRequests = [];
  const server = createServer((request, response) => {
    const browserRequest = request.headers['sec-fetch-mode'] === 'navigate';
    serverRequests.push({
      method: request.method,
      path: request.url,
      ranged: !!request.headers.range,
      pageRequest: browserRequest,
      cookiePresent: typeof request.headers.cookie === 'string',
      authorizationPresent: typeof request.headers.authorization === 'string'
    });
    if (feedPerformanceTest && request.url === '/perf-feed') {
      response.writeHead(200, { 'Content-Type': 'text/html; charset=utf-8' });
      response.end(`<!doctype html><title>VESPER feed performance fixture</title>
        <style>article{height:420px;width:660px;margin:8px} video{width:480px;height:270px}</style><main></main>
        <script>
          const feed = document.querySelector('main');
          for (let i=0;i<12;i++) {
            const card = document.createElement('article');
            card.innerHTML = i < 2 ? '<video src="/player.webm" autoplay muted loop></video><section></section>' : '<section></section>';
            feed.append(card);
          }
          window.runFeed = async (round=0) => {
            const gaps=[], longTasks=[];
            let recycledPlayers=0;
            const observer = new PerformanceObserver(list => longTasks.push(...list.getEntries().map(e=>e.duration)));
            observer.observe({type:'longtask'});
            let previous=performance.now();
            const started=previous;
            for (let i=0;i<120;i++) {
              await new Promise(requestAnimationFrame);
              const t=performance.now(); gaps.push(t-previous); previous=t;
              // Recycled feed cards change the actual media element, not just its surrounding text.
              if (${feedPerformanceRounds} > 1 && i%30===0) {
                const old=feed.children[(i/30)%2].querySelector('video');
                const replacement=old.cloneNode();
                old.replaceWith(replacement);
                recycledPlayers++;
              }
              const section=feed.children[i%12].querySelector('section');
              const parent=document.createElement('div'); section.replaceChildren(parent);
              for(let j=0;j<8;j++){
                const child=document.createElement('div');parent.append(child);
                child.innerHTML='<span><a href="/post/'+(round*120+i)+'">post</a></span>'.repeat(8);
              }
              scrollTo(0, (i%24)*120);
            }
            await new Promise(resolve=>setTimeout(resolve,100));
            observer.disconnect();
            gaps.sort((a,b)=>a-b);
            return {elapsedMs:performance.now()-started,frames:gaps.length,p95FrameMs:gaps[Math.floor(gaps.length*.95)],
              maxFrameMs:gaps.at(-1),longTasks:longTasks.length,longTaskMs:longTasks.reduce((a,b)=>a+b,0),
              maxLongTaskMs:Math.max(0,...longTasks),recycledPlayers,
              playingVideos:[...document.querySelectorAll('video')].filter(v=>v.readyState>=2&&!v.paused&&v.currentTime>0).length};
          };
        </script>`);
      return;
    }
    if (request.url === '/page') {
      response.writeHead(200, { 'Content-Type': 'text/html; charset=utf-8' });
      response.end('<!doctype html><title>VESPER smoke fixture</title><body></body>');
      return;
    }
    if (directControlTest && request.url === '/control/redirect') {
      response.writeHead(302,{Location:'/control/redirect-final','Cache-Control':'no-store'}).end();
      return;
    }
    if (directControlTest && /^\/control\/[a-z-]+(?:\.exe)?$/.test(request.url)) {
      const inline = request.url.endsWith('/inline.exe') || request.url.endsWith('/background');
      const body = inline ? Buffer.from('<!doctype html><title>Inline destination</title>') : bytes;
      response.writeHead(200, { 'Content-Type': inline ? 'text/html' : 'application/octet-stream',
        ...(!inline ? {'Content-Disposition':'attachment; filename="control-fixture.bin"'} : {}),
        'Content-Length': body.length, 'ETag':'"control-fixture-v1"', 'Cache-Control':'no-store' });
      response.end(request.method==='HEAD'?undefined:body);
      return;
    }
    if (captureRaceTest && request.url === '/single-post') {
      if (request.method !== 'POST' || serverRequests.filter(entry => entry.path === '/single-post').length !== 1) {
        response.writeHead(403).end();
        return;
      }
      response.writeHead(200, {
        'Content-Type': 'application/octet-stream',
        'Content-Disposition': 'attachment; filename="vesper-single-post.bin"',
        'Content-Length': bytes.length,
        'Cache-Control': 'no-store'
      });
      response.flushHeaders();
      setTimeout(() => response.end(bytes), 600);
      return;
    }
    if (playerRaceTest && request.url === '/worker-mse') {
      response.writeHead(200, { 'Content-Type': 'text/html; charset=utf-8' });
      response.end(`<!doctype html><title>Dedicated worker fixture</title>
        <video id="worker-player" width="640" height="360" muted controls autoplay></video>
        <script>
          window.workerFixture = { error: null };
          const video = document.querySelector('video');
          video.fixtureLibrary = { manifestUrl: 'https://fixture.invalid/first.mpd' };
          const worker = new Worker('/worker-mse.js');
          worker.onmessage = event => {
            if (typeof event.data === 'string') workerFixture.error = event.data;
            else video.srcObject = event.data;
          };
          worker.onerror = event => workerFixture.error = event.message;
        </script>`);
      return;
    }
    if (playerRaceTest && request.url === '/worker-mse.js') {
      response.writeHead(200, { 'Content-Type': 'application/javascript' });
      response.end(`const source = new MediaSource();
        const handle = source.handle;
        source.addEventListener('sourceopen', async () => {
          try {
            const buffer = source.addSourceBuffer('video/mp4; codecs="avc1.42c00a,mp4a.40.2"');
            const bytes = await (await fetch('/asset-100001/clip.m4s')).arrayBuffer();
            await new Promise((resolve, reject) => {
              buffer.addEventListener('updateend', resolve, {once:true});
              buffer.addEventListener('error', reject, {once:true});
              buffer.appendBuffer(bytes);
            });
            source.endOfStream();
          } catch (error) { postMessage(String(error)); }
        }, {once:true});
        postMessage(handle, [handle]);`);
      return;
    }
    if (playerRaceTest && request.url.startsWith('/worker-transfer?')) {
      const mode = new URL(request.url, 'http://fixture.invalid').searchParams.get('mode');
      if (!['classic','module','blob','copied'].includes(mode)) { response.writeHead(400).end(); return; }
      response.writeHead(200, {'Content-Type':'text/html; charset=utf-8'});
      response.end(`<!doctype html><title>Worker transfer fixture</title><video id="transfer-player" width="640" height="360" muted controls autoplay></video>
        <script>
          window.transferFixture={error:null,ready:false};
          (async()=>{
            const video=document.querySelector('video'), ms=new MediaSource();
            video.src=URL.createObjectURL(ms);
            await new Promise(resolve=>ms.addEventListener('sourceopen',resolve,{once:true}));
            const track=ms.addSourceBuffer('video/mp4; codecs="avc1.42c00a,mp4a.40.2"');
            window.transferTrack=track;
            const mode=${JSON.stringify(mode)};
            let worker;
            if(mode==='blob'){
              const code="onmessage=async e=>{const b=await(await fetch(e.data.url)).arrayBuffer();postMessage(b,[b])}";
              const workerUrl=URL.createObjectURL(new Blob([code],{type:'text/javascript'}));
              worker=new Worker(workerUrl);
              URL.revokeObjectURL(workerUrl);
            }else worker=new Worker('/worker-transfer.js',{type:mode==='module'?'module':'classic'});
            const bytes=await new Promise((resolve,reject)=>{
              worker.onmessage=e=>resolve(e.data); worker.onerror=e=>reject(Error(e.message));
              worker.postMessage({url:location.origin+'/asset-100001/clip.m4s',copy:mode==='copied'});
            });
            worker.terminate();
            await new Promise((resolve,reject)=>{
              track.addEventListener('updateend',resolve,{once:true});
              track.addEventListener('error',()=>reject(Error('append failed')),{once:true});
              track.appendBuffer(bytes);
            });
            ms.endOfStream();
            transferFixture.ready=true;
          })().catch(e=>transferFixture.error=String(e));
        </script>`);
      return;
    }
    if (playerRaceTest && request.url === '/worker-transfer.js') {
      response.writeHead(200, {'Content-Type':'text/javascript'});
      response.end(`self.onmessage=async e=>{
        let bytes=await(await fetch(e.data.url)).arrayBuffer();
        if(e.data.copy) bytes=new Uint8Array(bytes).slice().buffer;
        if(e.data.copy) self.postMessage(bytes); else self.postMessage(bytes,[bytes]);
      };`);
      return;
    }
    if (playerRaceTest && request.url === '/sw-fixture/sw.js') {
      response.writeHead(200, {'Content-Type':'text/javascript'});
      response.end(`self.addEventListener('install',e=>e.waitUntil((async()=>{
        const cache=await caches.open('fixture-media-v1');
        const media=await fetch('/asset-100001/clip.m4s');
        await cache.put('/sw-fixture/cache.mp4',media);
        await self.skipWaiting();
      })()));
      self.addEventListener('activate',e=>e.waitUntil(self.clients.claim()));
      self.addEventListener('fetch',e=>{
        if(new URL(e.request.url).pathname==='/sw-fixture/cache.mp4')
          e.respondWith((async()=>{
            const entry=await caches.match('/sw-fixture/cache.mp4');
            return new Response(await entry.arrayBuffer(),{headers:{'Content-Type':'video/mp4'}});
          })());
      });`);
      return;
    }
    if (playerRaceTest && request.url === '/sw-fixture/page') {
      response.writeHead(200, {'Content-Type':'text/html; charset=utf-8'});
      response.end(`<!doctype html><title>Service worker playback fixture</title><video width="640" height="360" muted autoplay controls></video>
        <script>window.swFixture={ready:false,error:null};
        (async()=>{
          await navigator.serviceWorker.register('/sw-fixture/sw.js');
          await navigator.serviceWorker.ready;
          if(!navigator.serviceWorker.controller)await new Promise(resolve=>navigator.serviceWorker.addEventListener('controllerchange',resolve,{once:true}));
          const video=document.querySelector('video'),ms=new MediaSource();
          video.src=URL.createObjectURL(ms);
          await new Promise(resolve=>ms.addEventListener('sourceopen',resolve,{once:true}));
          const track=ms.addSourceBuffer('video/mp4; codecs="avc1.42c00a,mp4a.40.2"');
          window.swTrack=track;
          const response=await fetch('/sw-fixture/cache.mp4');
          const bytes=await response.arrayBuffer();
          await new Promise((resolve,reject)=>{track.addEventListener('updateend',resolve,{once:true});track.addEventListener('error',reject,{once:true});track.appendBuffer(bytes);});
          ms.endOfStream();swFixture.ready=true;
        })().catch(e=>swFixture.error=String(e));</script>`);
      return;
    }
    if (playerRaceTest && request.url === '/webcodecs-fixture') {
      response.writeHead(200, {'Content-Type':'text/html; charset=utf-8'});
      response.end(`<!doctype html><title>WebCodecs playback fixture</title><canvas width="64" height="64"></canvas>
        <script>window.codecFixture={frames:0,error:null,ready:false};
        (async()=>{
          const canvas=document.querySelector('canvas'),ctx=canvas.getContext('2d'),chunks=[];
          const config={codec:'vp8',width:64,height:64,bitrate:100000,framerate:30};
          const encoder=new VideoEncoder({output:chunk=>chunks.push(chunk),error:e=>codecFixture.error=String(e)});
          encoder.configure(config);
          for(let i=0;i<3;i++){ctx.fillStyle=['red','green','blue'][i];ctx.fillRect(0,0,64,64);
            const frame=new VideoFrame(canvas,{timestamp:i*33333,duration:33333});encoder.encode(frame,{keyFrame:i===0});frame.close();}
          await encoder.flush();encoder.close();
          const decoder=new VideoDecoder({output:frame=>{ctx.drawImage(frame,0,0);frame.close();codecFixture.frames++;},error:e=>codecFixture.error=String(e)});
          decoder.configure({codec:'vp8'});
          for(const chunk of chunks)decoder.decode(chunk);
          await decoder.flush();decoder.close();codecFixture.ready=true;
        })().catch(e=>codecFixture.error=String(e));</script>`);
      return;
    }
    if (request.url === '/mse-feed' || request.url === '/mse-prefetch') {
      const prefetch = request.url === '/mse-prefetch';
      response.writeHead(200, { 'Content-Type': 'text/html; charset=utf-8' });
      response.end(`<!doctype html><title>MSE feed fixture</title>
        <video id="first" width="320" height="180" muted controls></video>
        ${prefetch ? '' : '<video id="second" width="320" height="180" muted controls></video>'}
        <script>
        window.fixture = { ready: false, errors: [] };
        function xhrBuffer(path) {
          return new Promise((resolve,reject) => {
            const request = new XMLHttpRequest();
            request.open('GET', path); request.responseType = 'arraybuffer';
            request.onload = () => request.status === 200 ? resolve(request.response) : reject(new Error('XHR failed'));
            request.onerror = reject; request.send();
          });
        }
        async function load(player, path, useXhr = false) {
          const media = new MediaSource();
          player.src = URL.createObjectURL(media);
          await new Promise(resolve => media.addEventListener('sourceopen', resolve, {once:true}));
          const track = media.addSourceBuffer('video/mp4; codecs="avc1.42c00a,mp4a.40.2"');
          const bytes = useXhr ? await xhrBuffer(path) : await (await fetch(path)).arrayBuffer();
          await new Promise((resolve,reject) => {
            track.addEventListener('updateend', resolve, {once:true});
            track.addEventListener('error', () => reject(new Error('append failed')), {once:true});
            track.appendBuffer(bytes);
          });
          media.endOfStream();
        }
        ${prefetch ? "fetch('/asset-100001/playlist.m3u8').then(response => response.text()).then(() => load(first,'/asset-100001/clip.m4s'))"
          : "Promise.all([load(first,'/asset-100001/clip.mp4?session=fixture-one'), load(second,'/asset-200002/clip.mp4?session=fixture-two',true)])"}
          .then(() => fixture.ready = true, e => fixture.errors.push(String(e)));
        </script>`);
      return;
    }
    if (request.url === '/asset-100001/playlist.m3u8') {
      response.writeHead(200, { 'Content-Type': 'application/vnd.apple.mpegurl' });
      response.end('#EXTM3U\n#EXT-X-TARGETDURATION:6\n#EXTINF:6,\nclip.m4s\n#EXT-X-ENDLIST\n');
      return;
    }
    if (request.url === '/asset-100001/clip.m4s'
        || /^\/asset-(?:100001|200002)\/clip\.mp4\?session=fixture-(?:one|two)$/.test(request.url)) {
      response.writeHead(200, { 'Content-Type': 'video/mp4', 'Content-Length': mseClip.length, 'Cache-Control': 'no-store' });
      response.end(mseClip);
      return;
    }
    if (playerRaceTest && request.url === '/recycled-player') {
      response.writeHead(200, { 'Content-Type': 'text/html; charset=utf-8' });
      response.end('<!doctype html><title>Recycled player fixture</title><article id="card" data-permalink="/posts/first">'
        + '<video width="640" height="360" src="/player.webm" muted controls preload="auto"></video></article>'
        + '<button class="previous-post" aria-label="Previous post">&lt;</button><button class="next-post" aria-label="Next post">&gt;</button>'
        + '<script>for (const [direction, post] of [["previous","first"], ["next","second"]]) {'
        + 'document.querySelector("." + direction + "-post").onclick = () => {'
        + 'const route = "/posts/" + post; history.pushState({}, "", route); card.dataset.permalink = route;'
        + 'const video = card.querySelector("video"); video.style.opacity = 0;'
        + 'requestAnimationFrame(() => requestAnimationFrame(() => {video.style.opacity = 1}));'
        + '}; }</script>');
      return;
    }
    if (playerRaceTest && request.url === '/scroll-feed') {
      response.writeHead(200, { 'Content-Type': 'text/html; charset=utf-8' });
      response.end('<!doctype html><style>body{margin:0}#feed{height:98vh;overflow:auto}article{height:430px}</style><main id="feed">'
        + Array.from({ length: 67 }, (_, i) => '<article>' + ([1, 33, 65].includes(i)
          ? `<video id="post-${i}" style="margin-left:${i === 1 ? 0 : i === 33 ? 96 : 192}px" width="480" height="360" src="/player.webm?post=${i}" autoplay muted loop controls></video>`
          : '<span>Earlier post</span>') + '</article>').join('') + '</main>');
      return;
    }
    if (playerRaceTest && request.url.startsWith('/shadow-player?')) {
      const mode = request.url.endsWith('open') ? 'open' : 'closed';
      const video = '<video width="640" height="360" src="/player.webm" autoplay muted loop controls></video>';
      response.writeHead(200, { 'Content-Type': 'text/html; charset=utf-8' });
      if (request.url.includes('declarative')) {
        response.end(`<!doctype html><section><template shadowrootmode="${mode}">${video}</template></section>`);
      } else {
        response.end('<!doctype html><section></section><script>window.addPlayer = () => {'
          + `document.querySelector("section").attachShadow({mode:"${mode}"}).innerHTML=${JSON.stringify(video)}`
          + '};</script>');
      }
      return;
    }
    if (request.url === '/player') {
      response.writeHead(200, { 'Content-Type': 'text/html; charset=utf-8' });
      response.end('<!doctype html><title>VESPER player fixture</title><div id="player">'
        + '<video width="640" height="360" src="/player.webm" autoplay muted loop controls></video>'
        + '</div><style>#player:fullscreen video, #player.expanded video{width:100%;height:100%}'
        + '#player.expanded{position:fixed;inset:0}</style>');
      return;
    }
    if (request.url === '/audio-swarm') {
      response.writeHead(200, {'Content-Type':'text/html; charset=utf-8'});
      response.end('<!doctype html><title>Independent audio controls</title><main style="padding:90px">'
        + [1,2,3].map(i=>'<p style="height:85px"><audio controls preload="metadata" style="width:300px" src="/smart-track.wav?'+i+'"></audio></p>').join('')
        + '<button style="width:160px;height:40px" aria-controls="voice">Voice message</button>'
        + '<audio hidden preload="metadata" id="voice" src="/smart-track.wav?voice"></audio></main>');
      return;
    }
    if (request.url === '/audio-parent') {
      response.writeHead(200, {'Content-Type':'text/html; charset=utf-8'});
      response.end('<!doctype html><title>Parent site</title><iframe style="width:700px;height:620px;border:0" src="http://localhost:'+new URL('http://'+request.headers.host).port+'/audio-swarm"></iframe>');
      return;
    }
    if (request.url === '/audio-cover') {
      response.writeHead(200, {'Content-Type':'text/html; charset=utf-8'});
      response.end('<!doctype html><title>Cover-sized audio control</title><style>body{margin:0}.cover{position:absolute;left:160px;top:110px;width:250px;height:250px;background:#234236}.overlay{position:absolute;inset:0;display:grid;place-items:center;background:transparent;border:0}.overlay span{background:#eee;padding:10px;border-radius:50%}</style>'
        + '<div class="cover"><button id="cover-play" aria-label="Play song" class="overlay"><span>Play</span></button></div>'
        + '<audio id="hidden-track" hidden preload="none"></audio><script>window.playClicks=0;const player=document.getElementById("hidden-track");document.getElementById("cover-play").onclick=()=>{window.playClicks++;player.src="/smart-track.wav?cover-play";player.play().catch(console.error)};</script>');
      return;
    }
    if (request.url === '/smart-audio') {
      response.writeHead(200, { 'Content-Type': 'text/html; charset=utf-8' });
      response.end('<!doctype html><title>Late audio fixture</title>'
        + '<div><button id="track-a" style="position:absolute;left:160px;top:200px;width:160px;height:48px">Track A</button>'
        + '<button id="track-b" style="position:absolute;left:480px;top:200px;width:160px;height:48px">Track B</button></div>'
        + '<section><audio id="hidden-track" preload="none" hidden></audio></section>'
        + '<script>const player=document.getElementById("hidden-track");for(const id of ["track-a","track-b"])'
        + 'document.getElementById(id).onclick=()=>{player.pause();setTimeout(()=>{player.src="/smart-track.wav?"+id;player.play().catch(console.error)},350)};</script>');
      return;
    }
    if (request.url.startsWith('/smart-track.wav?')) {
      // Ten seconds of deterministic PCM; no external music or binary fixture.
      const rate=8000, length=rate*10*2, wav=Buffer.alloc(44+length);
      wav.write('RIFF'); wav.writeUInt32LE(wav.length-8,4); wav.write('WAVEfmt ',8);
      wav.writeUInt32LE(16,16); wav.writeUInt16LE(1,20); wav.writeUInt16LE(1,22);
      wav.writeUInt32LE(rate,24); wav.writeUInt32LE(rate*2,28); wav.writeUInt16LE(2,32);
      wav.writeUInt16LE(16,34); wav.write('data',36); wav.writeUInt32LE(length,40);
      response.writeHead(200, {'Content-Type':'audio/wav','Content-Length':wav.length});
      response.end(wav);
      return;
    }
    if (request.url === '/custom-audio') {
      response.writeHead(200, { 'Content-Type': 'text/html; charset=utf-8' });
      response.end('<!doctype html><title>Custom audio fixture</title>'
        + '<video id="ad" class="ad-slot" style="width:440px;height:250px" src="/player.webm" autoplay muted></video>'
        + '<button id="audio-control" style="position:absolute;left:580px;top:250px;width:160px;height:32px" aria-controls="episode">Play episode</button>'
        + '<audio id="episode" src="/episode.mp3" preload="auto"></audio>'
        + '<script>document.getElementById("audio-control").onclick = () => document.getElementById("episode").play();</script>');
      return;
    }
    if (request.url === '/episode.mp3') {
      response.writeHead(200, { 'Content-Type': 'audio/mpeg', 'Content-Length': audioClip.length });
      response.end(audioClip);
      return;
    }
    if (request.url.startsWith('/intent-feed?')) {
      const variant = Number(new URL(request.url, 'http://fixture.invalid').searchParams.get('case')) || 0;
      const reversed = variant % 2 === 1;
      const small = variant < 4 ? 260 : 300;
      const big = variant < 4 ? 360 : 340;
      const main = '<video id="main-media" width="' + small + '" height="160" src="/player.webm" autoplay muted controls></video>';
      const loop = '<video id="incidental-media" width="' + big + '" height="210" src="/player.webm" autoplay muted loop></video>';
      response.writeHead(200, { 'Content-Type': 'text/html; charset=utf-8' });
      response.end('<!doctype html><title>Intent fixture</title><style>body{margin:12px;display:flex;align-items:flex-start;gap:16px}video{object-fit:contain}</style>'
        + (reversed ? loop + main : main + loop));
      return;
    }
    if (request.url === '/player.webm' || request.url.startsWith('/player.webm?')) {
      response.writeHead(200, { 'Content-Type': 'video/webm', 'Content-Length': playerClip.length });
      response.end(playerClip);
      return;
    }
    if (captureRaceTest && request.url === '/race-same-url') {
      const variant = ++sameUrlRequests;
      const payload = Buffer.alloc(bytes.length, variant);
      response.writeHead(200, {
        'Content-Type': 'application/octet-stream',
        'Content-Disposition': `attachment; filename="vesper-race-same-url-${variant}.bin"`,
        'Content-Length': payload.length,
        'ETag': `"vesper-same-url-${variant}"`,
        'X-Content-Type-Options': 'nosniff',
        'Cache-Control': 'no-store'
      });
      response.write(payload.subarray(0, 1024));
      setTimeout(() => { if (!response.destroyed) response.end(payload.subarray(1024)); }, 3200);
      return;
    }
    const raceBodyDelay = { '/race-fast': 0, '/race-during-check': 200, '/race-policy-window': 800,
      '/race-delayed': 3500, '/race-progressed': 4000, '/race-no-range': 3500 }[request.url];
    if (captureRaceTest && Number.isInteger(raceBodyDelay)) {
      const headers = {
        'Content-Type': 'application/octet-stream',
        'Content-Disposition': `attachment; filename="vesper${request.url.replace('/', '-')}.bin"`,
        'ETag': '"vesper-capture-race-v1"',
        'X-Content-Type-Options': 'nosniff',
        'Cache-Control': 'no-store'
      };
      const progressed = request.url === '/race-progressed';
      const canRange = progressed || request.url === '/race-delayed';
      if (canRange) {
        headers['Accept-Ranges'] = 'bytes';
        const range = /^bytes=(\d+)-(\d*)$/.exec(request.headers.range || '');
        if (range) {
          const start = Number(range[1]), end = range[2] ? Math.min(Number(range[2]), bytes.length - 1) : bytes.length - 1;
          if (start > end || start >= bytes.length) {
            response.writeHead(416, {'Content-Range': 'bytes */' + bytes.length}).end();
            return;
          }
          response.writeHead(206, {...headers, 'Content-Range': `bytes ${start}-${end}/${bytes.length}`, 'Content-Length': end-start+1});
          response.end(bytes.subarray(start,end+1));
          return;
        }
      }
      response.writeHead(200, {...headers, 'Content-Length': bytes.length});
      response.flushHeaders();
      if (raceBodyDelay === 0) response.end(bytes);
      else if (canRange && browserRequest) {
        response.write(bytes.subarray(0, 1024));
        const sentBeforeEnd = progressed ? bytes.length / 4 : 1024;
        if (progressed)
          setTimeout(() => { if (!response.destroyed) response.write(bytes.subarray(1024, sentBeforeEnd)); }, 800);
        setTimeout(() => { if (!response.destroyed) response.end(bytes.subarray(sentBeforeEnd)); }, raceBodyDelay);
      } else setTimeout(() => { if (!response.destroyed) response.end(bytes); }, raceBodyDelay);
      return;
    }
    if (nativeHostTest && request.url === '/native-redirect') {
      response.writeHead(302, { Location: '/native-capture', 'Cache-Control': 'no-store' });
      response.end();
      return;
    }
    if (nativeHostTest && request.url === '/native-refusal-redirect') {
      response.writeHead(302, { Location: '/native-refusal', 'Cache-Control': 'no-store' });
      response.end();
      return;
    }
    if (nativeHostTest && request.url === '/native-signin-redirect') {
      response.writeHead(302, {
        Location: '/native-signin-protected',
        'Set-Cookie': 'vesper_fixture_session=browser-only; Path=/; SameSite=Lax',
        'Cache-Control': 'no-store'
      });
      response.end();
      return;
    }
    if (nativeHostTest && request.url === '/native-signin-protected'
        && !request.headers.cookie?.split(';').some(value => value.trim() === 'vesper_fixture_session=browser-only')) {
      response.writeHead(403, { 'Content-Type': 'text/plain', 'Cache-Control': 'no-store' });
      response.end('A browser sign-in cookie is required.');
      return;
    }
    if (nativeHostTest && ['/native-capture', '/native-refusal', '/native-signin-protected'].includes(request.url)) {
      const fileName = request.url === '/native-refusal' ? refusalFileName
        : request.url === '/native-signin-protected' ? signInFileName : nativeFileName;
      const etag = request.url === '/native-refusal' && !browserRequest
        ? '"vesper-native-refusal-changed-v1"'
        : request.url === '/native-refusal' ? '"vesper-native-refusal-chrome-v1"' : '"vesper-native-capture-v1"';
      const headers = {
        'Content-Type': 'application/octet-stream',
        'Content-Disposition': `attachment; filename="${fileName}"`,
        'Content-Length': bytes.length,
        'ETag': etag,
        'Cache-Control': 'no-store'
      };
      if (request.method === 'HEAD') {
        response.writeHead(200, headers);
        response.end();
        return;
      }
      if (request.headers.range) {
        const match = /^bytes=(\d+)-(\d*)$/.exec(request.headers.range);
        if (!match) {
          response.writeHead(416, { 'Content-Range': `bytes */${bytes.length}` });
          response.end();
          return;
        }
        const start = Number(match[1]);
        const end = match[2] ? Math.min(Number(match[2]), bytes.length - 1) : bytes.length - 1;
        if (start >= bytes.length || end < start) {
          response.writeHead(416, { 'Content-Range': `bytes */${bytes.length}` });
          response.end();
          return;
        }
        response.writeHead(206, {
          ...headers,
          'Content-Length': end - start + 1,
          'Content-Range': `bytes ${start}-${end}/${bytes.length}`
        });
        response.end(bytes.subarray(start, end + 1));
        return;
      }
      response.writeHead(200, headers);
      setTimeout(() => response.end(bytes), browserRequest ? 10000 : 0);
      return;
    }
    if (request.url !== '/fixture') {
      response.writeHead(404);
      response.end();
      return;
    }
    response.writeHead(200, {
      'Content-Type': 'application/octet-stream',
      'Content-Disposition': 'attachment; filename="vesper-browser-owned-fixture.bin"',
      'Content-Length': bytes.length,
      'Cache-Control': 'no-store'
    });
    let offset = 0;
    function next() {
      if (response.destroyed) return;
      if (offset >= bytes.length) { response.end(); return; }
      response.write(bytes.subarray(offset, offset + 16 * 1024));
      offset += 16 * 1024;
      setTimeout(next, 35);
    }
    next();
  });
  let browser;
  let chrome;
  try {
    let extensionForTest = extension;
    if (!nativeHostTest) {
      // The worker can wake before CDP attaches. Remove actual native messaging
      // authority from the disposable copy before Chrome loads any script.
      // Keep the manifest key and all production source files unchanged.
      extensionForTest = join(profile, 'extension-fixture');
      await cp(extension, extensionForTest, {recursive:true});
      const manifestFile = join(extensionForTest, 'manifest.json');
      const manifest = JSON.parse(await readFile(manifestFile, 'utf8'));
      manifest.permissions = manifest.permissions.filter(p => p !== 'nativeMessaging');
      if (manifest.optional_permissions)
        manifest.optional_permissions = manifest.optional_permissions.filter(p => p !== 'nativeMessaging');
      await writeFile(manifestFile, JSON.stringify(manifest, null, 2));
    }
    await new Promise((resolve, reject) => {
      server.once('error', reject);
      server.listen(0, '127.0.0.1', resolve);
    });
    const port = server.address().port;
    chrome = spawn(chromeExe, [
      '--headless=new',
      '--enable-unsafe-extension-debugging',
      '--no-first-run',
      '--no-default-browser-check',
      '--disable-background-networking',
      '--disable-default-apps',
      ...(feedPerformanceTest ? ['--autoplay-policy=no-user-gesture-required'] : []),
      '--user-data-dir=' + profile,
      '--remote-debugging-port=0',
      '--remote-allow-origins=*',
      'about:blank'
    ], { stdio: 'ignore', windowsHide: true });

    const activePort = await waitFor(async () => {
      try { return (await readFile(join(profile, 'DevToolsActivePort'), 'utf8')).trim(); }
      catch { return null; }
    }, 12000, 'Isolated Chrome did not enable remote debugging.');
    const [debugPort, path] = activePort.split(/\r?\n/);
    browser = await Connection.open('ws://127.0.0.1:' + debugPort + path);

    const perfResults = [];
    async function profileFeed(mode) {
      const targetId = (await browser.send('Target.createTarget', { url: 'about:blank' })).targetId;
      const session = (await browser.send('Target.attachToTarget', { targetId, flatten: true })).sessionId;
      const metrics = async () => Object.fromEntries((await browser.send('Performance.getMetrics', {}, session)).metrics.map(m=>[m.name,m.value]));
      try {
        await browser.send('Target.activateTarget', { targetId });
        await browser.send('Page.navigate', { url: 'http://127.0.0.1:' + port + '/perf-feed' }, session);
        let playback;
        try {
          await waitFor(async () => {
            playback = (await browser.send('Runtime.evaluate', {
              expression: "({ready:typeof runFeed==='function',videos:[...document.querySelectorAll('video')].map(v=>({state:v.readyState,paused:v.paused,time:v.currentTime,error:v.error?.code??null}))})",
              returnByValue:true }, session)).result.value;
            return playback?.ready && playback.videos.length===2 && playback.videos.every(v=>v.state>=2&&!v.paused&&v.time>0);
          }, 8000, 'Feed fixture did not load.');
        } catch (error) {
          throw new Error(`${mode}: ${error.message}; playback=${JSON.stringify(playback)}`);
        }
        await delay(500);
        await browser.send('Performance.enable', {}, session);
        const before = await metrics();
        const cpuBefore = (await browser.send('SystemInfo.getProcessInfo')).processInfo;
        const rounds=[];
        for(let round=0;round<feedPerformanceRounds;round++) {
          // Bound each CDP evaluation independently; a long single evaluation would
          // be limited by the smoke connection's ordinary request deadline.
          const run=await browser.send('Runtime.evaluate',{expression:`runFeed(${round})`,awaitPromise:true,returnByValue:true},session);
          assert.ok(!run.exceptionDetails,'Feed workload failed.');
          assert.equal(run.result.value.playingVideos,2,'Recycled players did not resume playback.');
          const sample=await metrics();
          rounds.push({...run.result.value,heapBytes:sample.JSHeapUsedSize});
        }
        const after = await metrics();
        const cpuAfter = (await browser.send('SystemInfo.getProcessInfo')).processInfo;
        const cpuSeconds = {};
        for (const p of cpuAfter) {
          const start=cpuBefore.find(q=>q.id===p.id);
          if(start) cpuSeconds[p.type]=(cpuSeconds[p.type]||0)+Math.max(0,p.cpuTime-start.cpuTime);
        }
        const counters=await browser.send('Memory.getDOMCounters',{},session);
        const heapBeforeNavigation=after.JSHeapUsedSize;
        await browser.send('Page.navigate',{url:'about:blank'},session);
        await delay(300);
        const afterNavigation=await metrics();
        const total = key => rounds.reduce((sum,round)=>sum+round[key],0);
        const peak = key => Math.max(...rounds.map(round=>round[key]));
        perfResults.push({mode,rounds:rounds.length,elapsedMs:total('elapsedMs'),frames:total('frames'),
          worstRoundP95FrameMs:peak('p95FrameMs'),maxFrameMs:peak('maxFrameMs'),longTasks:total('longTasks'),
          longTaskMs:total('longTaskMs'),maxLongTaskMs:peak('maxLongTaskMs'),recycledPlayers:total('recycledPlayers'),
          peakSampledHeapBytes:peak('heapBytes'),roundMetrics:rounds,cpuSeconds,
          taskMs:(after.TaskDuration-before.TaskDuration)*1000,
          scriptMs:(after.ScriptDuration-before.ScriptDuration)*1000,
          layoutMs:(after.LayoutDuration-before.LayoutDuration)*1000,
          layoutCount:after.LayoutCount-before.LayoutCount,
          heapBeforeNavigation,heapAfterNavigation:afterNavigation.JSHeapUsedSize,counters});
      } finally {
        await browser.send('Target.closeTarget',{targetId});
      }
    }
    if (feedPerformanceTest) await profileFeed('disabled');
    const loadedExtension = await browser.send('Extensions.loadUnpacked', { path: extensionForTest });
    assert.equal(loadedExtension.id, extensionId, 'Chrome loaded a different extension than the registered VESPER origin.');

    if (process.env.VESPER_CFT_LOAD_ONLY === '1') {
      process.stdout.write(JSON.stringify({
        ok: true,
        browser: 'Chrome for Testing (isolated profile)',
        extensionId: loadedExtension.id,
        nativeHostStarted: false,
        workerChecked: false
      }) + '\n');
      return;
    }

    const popupTarget = (await browser.send('Target.createTarget', {
      url: 'chrome-extension://' + extensionId + '/popup.html'
    })).targetId;
    const popupSession = (await browser.send('Target.attachToTarget', { targetId: popupTarget, flatten: true })).sessionId;
    const toggleStyles = await waitFor(async () => {
      const { result } = await browser.send('Runtime.evaluate', { expression: `
        [...document.querySelectorAll('label.check')].map(label => getComputedStyle(label).userSelect)`,
        returnByValue: true }, popupSession);
      return result.value?.length ? result.value : null;
    }, 5000, 'Extension settings did not open.');
    assert.deepEqual(toggleStyles, ['none', 'none', 'none']);
    await browser.send('Target.closeTarget', { targetId: popupTarget });

    // Trigger the unpacked extension without asking native messaging to launch an installed VESPER.
    await browser.send('Target.createTarget', { url: 'chrome-extension://' + extensionId + '/transfers.html' });
    let targetsSeen = [];
    let worker;
    try {
      worker = await waitFor(async () => {
        const targets = (await browser.send('Target.getTargets')).targetInfos;
        targetsSeen = targets.map(target => ({ type: target.type, url: target.url }));
        return targets.find(target => target.type === 'service_worker'
          && target.url.startsWith('chrome-extension://' + extensionId + '/'));
      }, 10000, 'Chrome did not start the unpacked extension service worker.');
    }
    catch (error) {
      process.stderr.write('Expected extension ID: ' + extensionId + '\n');
      process.stderr.write('Observed Chrome targets: ' + JSON.stringify(targetsSeen) + '\n');
      throw error;
    }
    const workerSession = (await browser.send('Target.attachToTarget',
      { targetId: worker.targetId, flatten: true })).sessionId;
    await browser.send('Runtime.enable', {}, workerSession);

    async function evaluate(label, expression) {
      const reply = await browser.send('Runtime.evaluate',
        { expression, awaitPromise: true, returnByValue: true }, workerSession)
        .catch(error => { throw new Error(label + ': ' + error.message, { cause: error }); });
      if (reply.exceptionDetails) throw new Error(label + ': ' + reply.exceptionDetails.text);
      return reply.result.value;
    }


    await waitFor(() => evaluate('Wait for extension APIs', 'typeof chrome !== "undefined" && !!chrome.storage?.sync && typeof playerOptions === "function"'),
      8000, 'The extension worker did not initialize its Chrome APIs.');
    const messagingHook = simulatedHostTest ? '(' + installRaceBridge.toString() + ')();' : nativeHostTest
      ? "const sendNative = chrome.runtime.sendNativeMessage.bind(chrome.runtime);"
        + "const wrapped = (host, message, callback) => { __ownershipSmoke.nativeCalls++;"
        + "const entry = { host, type: message?.type, operation: message?.operation, id: message?.id,"
        + "hasCredentials: !!message?.authorized || !!message?.items?.some(item => item.cookie || item.authorization),"
        + "message: structuredClone(message), response: null };"
        + "__ownershipSmoke.nativeMessages.push(entry);"
        + "return sendNative(host, message, response => { entry.response = response ? { ok: response.ok, code: response.code,"
        + "results: response.results?.map(result => ({ status: result.status, jobId: result.jobId,"
        + "transferReady: result.transferReady, transferReason: result.transferReason })) } : null;"
        + "if (callback) callback(response); }); };"
        + "chrome.runtime.sendNativeMessage = wrapped;"
        + "if (chrome.runtime.sendNativeMessage !== wrapped) throw new Error('Could not observe native host calls');"
      : "const guard = () => { __ownershipSmoke.nativeCalls++; throw new Error('Native calls are disabled in this test'); };"
        + "chrome.runtime.sendNativeMessage = guard;"
        + "if (chrome.runtime.sendNativeMessage !== guard || chrome.runtime.connectNative !== undefined) throw new Error('Could not guard the installed native host');";
    await evaluate("Pause automatic capture", "(async () => { await browserPreferencesReady; await chrome.storage.local.set({ vesperPaused: true });"
      + "globalThis.__ownershipSmoke = { created: [], changed: [], nativeCalls: 0, nativeMessages: [] };"
      + (simulatedHostTest ? '' : 'chrome.runtime.connectNative = undefined;')
      + messagingHook
      + "chrome.downloads.onCreated.addListener(d => __ownershipSmoke.created.push("
      + "{ id:d.id, state:d.state, bytesReceived:d.bytesReceived, totalBytes:d.totalBytes, name:d.filename?.split(/[\\\\/]/).pop() }));"
      + "chrome.downloads.onChanged.addListener(d => __ownershipSmoke.changed.push("
      + "{ id:d.id, state:d.state?.current, bytesReceived:d.bytesReceived?.current }));"
      + "return true; })()");

    if (feedPerformanceTest) {
      assert.ok(!nativeHostTest && !captureRaceTest && !playerRaceTest, 'Run feed profiling separately.');
      await profileFeed('paused');
      await evaluate('Enable integration for feed profile', 'chrome.storage.local.set({vesperPaused:false})');
      await profileFeed('enabled');
      process.stdout.write(JSON.stringify({ok:true,workload:'loopback dynamic feed with two playing videos',results:perfResults})+'\n');
      return;
    }

    await browser.send('Browser.setDownloadBehavior', {
      behavior: 'allow', downloadPath: downloadFolder, eventsEnabled: true
    });
    const page = (await browser.send('Target.createTarget', { url: 'about:blank' })).targetId;
    const tab = (await browser.send('Target.attachToTarget',
      { targetId: page, flatten: true })).sessionId;
    await browser.send('Page.enable', {}, tab);
    if (smartAudioTest) {
      assert.ok(!nativeHostTest && !simulatedHostTest && !feedPerformanceTest && !playerRaceTest);
      const evalPage = async expression => {
        const reply = await browser.send('Runtime.evaluate', {expression, awaitPromise:true, returnByValue:true}, tab);
        if (reply.exceptionDetails) throw new Error(reply.exceptionDetails.text);
        return reply.result.value;
      };
      await evaluate('Enable existing VESPER integration', 'chrome.storage.local.set({vesperPaused:false})');
      assert.notEqual(await evaluate('Read default audio setting', 'chrome.storage.local.get("vesperSmartAudio").then(p=>p.vesperSmartAudio)'),true);
      await browser.send('Target.activateTarget',{targetId:page});
      await browser.send('Page.navigate',{url:'http://127.0.0.1:'+port+'/smart-audio'},tab);
      await waitFor(()=>evalPage('!!document.getElementById("track-a")'),5000,'Audio fixture did not load');
      const click = async id => {
        const {x,y} = await evalPage('(()=>{const r=document.getElementById('+JSON.stringify(id)+').getBoundingClientRect();return{x:r.x+r.width/2,y:r.y+r.height/2}})()');
        for(const type of ['mousePressed','mouseReleased'])
          await browser.send('Input.dispatchMouseEvent',{type,x,y,button:'left',clickCount:1},tab);
      };
      const playing = id => evalPage('(()=>{const a=document.getElementById("hidden-track");return !a.paused&&a.currentTime>0&&a.currentSrc.endsWith('+JSON.stringify('?'+id)+')})()');
      const flyCenter = async () => {
        const {root:dom} = await browser.send('DOM.getDocument',{depth:-1,pierce:true},tab);
        const nodes=[dom];
        for(const node of nodes) {
          nodes.push(...(node.children||[]),...(node.shadowRoots||[]));
          if(node.nodeName!=='BUTTON') continue;
          const i=node.attributes?.indexOf('class')??-1;
          if(i<0||!node.attributes[i+1].split(' ').includes('fly')) continue;
          try{const {model}=await browser.send('DOM.getBoxModel',{nodeId:node.nodeId},tab);return (model.border[0]+model.border[4])/2;}catch{}
        }
        return null;
      };
      await click('track-a');
      await waitFor(()=>playing('track-a'),5000,'Default-mode audio did not play');
      await delay(500);
      assert.equal(await flyCenter(),null,'Disabled audio detection presented a butterfly');
      await evaluate('Enable smart audio', 'chrome.storage.local.set({vesperSmartAudio:true})');
      await delay(300);
      await click('track-b');
      await waitFor(()=>playing('track-b'),5000,'Late audio did not play');
      await waitFor(async()=>{const x=await flyCenter();return x!==null&&x>=480&&x<=640},5000,'Butterfly did not follow late track B');
      await click('track-a');
      await waitFor(()=>playing('track-a'),5000,'Switched audio did not play');
      await waitFor(async()=>{const x=await flyCenter();return x!==null&&x>=160&&x<=320},5000,'Butterfly did not follow switched track A');
      await evaluate('Disable smart audio', 'chrome.storage.local.set({vesperSmartAudio:false})');
      await waitFor(async()=>await flyCenter()===null,5000,'Disabling audio left a stale butterfly');
      await evaluate('Enable independent audio perches', 'chrome.storage.local.set({vesperSmartAudio:true})');
      await browser.send('Page.navigate',{url:'http://127.0.0.1:'+port+'/audio-swarm'},tab);
      await waitFor(()=>evalPage('[...document.querySelectorAll("audio")].length===4&&[...document.querySelectorAll("audio")].every(a=>a.readyState>=1)'),7000,'Audio list fixture did not load');
      const perches = async session => {
        const {root:dom}=await browser.send('DOM.getDocument',{depth:-1,pierce:true},session);
        const nodes=[dom],result=[];
        for (const node of nodes) {
          nodes.push(...(node.children||[]),...(node.shadowRoots||[]));
          if(node.contentDocument) nodes.push(node.contentDocument);
          if(node.nodeName!=='BUTTON')continue;
          const i=node.attributes?.indexOf('class')??-1;
          if(i<0||!node.attributes[i+1].split(' ').some(c=>c==='fly'||c==='audio-perch'))continue;
          try {const {model}=await browser.send('DOM.getBoxModel',{nodeId:node.nodeId},session);
            result.push({class:node.attributes[i+1],x:model.border[0],y:model.border[1]});}catch{}
        }
        return result;
      };
      const multiple=await waitFor(async()=>{const p=await perches(tab);return p.length===4?p:null},7000,'Independent audio controls did not receive four distinct perches');
      assert.equal(new Set(multiple.map(p=>p.x+','+p.y)).size,4);
      await evaluate('Disable swarm','chrome.storage.local.set({vesperSmartAudio:false})');
      await waitFor(async()=>!(await perches(tab)).some(p=>p.class==='audio-perch'),5000,'Disabling smart audio left secondary perches');
      await evaluate('Enable cover audio','chrome.storage.local.set({vesperSmartAudio:true})');
      await browser.send('Page.navigate',{url:'http://127.0.0.1:'+port+'/audio-cover'},tab);
      await waitFor(()=>evalPage('!!document.getElementById("cover-play")'),5000,'Cover fixture did not load');
      await click('cover-play');
      await waitFor(()=>playing('cover-play'),5000,'Cover audio did not play');
      const coverPerch=()=>waitFor(async()=>{
        const p=(await perches(tab)).find(p=>p.class.split(' ').includes('fly'));
        if(!p)return null;
        const rect=await evalPage('document.getElementById("cover-play").getBoundingClientRect().toJSON()');
        return p.x+44<=rect.left||p.x>=rect.right||p.y+44<=rect.top||p.y>=rect.bottom?p:null;
      },5000,'Butterfly overlaps the cover control');
      let p=await coverPerch();
      await evalPage('document.body.style.height="1200px";window.scrollTo(0,40)');
      p=await waitFor(async()=>{const next=await coverPerch();return Math.abs(next.y-p.y)>=30?next:null},5000,'Butterfly did not follow scrolling');
      const x=p.x+22,y=p.y+22;
      await browser.send('Input.dispatchMouseEvent',{type:'mouseMoved',x,y},tab);
      for(const type of ['mousePressed','mouseReleased'])
        await browser.send('Input.dispatchMouseEvent',{type,x,y,button:'left',clickCount:1},tab);
      await waitFor(async()=>{
        const {root:dom}=await browser.send('DOM.getDocument',{depth:-1,pierce:true},tab);
        const nodes=[dom];
        for(const node of nodes){
          nodes.push(...(node.children||[]),...(node.shadowRoots||[]));
          if(node.attributes?.includes('panel show'))return true;
        }
        return false;
      },5000,'Cover butterfly did not open the media picker');
      assert.equal(await evalPage('window.playClicks'),1,'Butterfly click triggered page playback');
      process.stdout.write(JSON.stringify({coverOverlay:true,scrollTracking:true,pickerClick:true,playbackClicks:1})+'\n');
      await evaluate('Hide parent before cross-origin navigation','chrome.storage.local.set({vesperSmartAudio:true,vesperHiddenButterflyHosts:["127.0.0.1"]})');
      await browser.send('Page.navigate',{url:'http://127.0.0.1:'+port+'/audio-parent'},tab);
      const embedded=await waitFor(async()=>{
        const targets=(await browser.send('Target.getTargets')).targetInfos;
        return targets.find(t=>t.type==='iframe'&&t.url.endsWith('/audio-swarm'));
      },7000,'Cross-origin audio iframe did not appear');
      const child=(await browser.send('Target.attachToTarget',{targetId:embedded.targetId,flatten:true})).sessionId;
      await waitFor(async()=>{
        const r=await browser.send('Runtime.evaluate',{expression:'[...document.querySelectorAll("audio")].length===4&&[...document.querySelectorAll("audio")].every(a=>a.readyState>=1)',returnByValue:true},child);
        return r.result.value;
      },7000,'Embedded audio did not load');
      await delay(500);
      assert.equal((await perches(child)).length,0,'Hidden parent allowed child-frame perches');
      await evaluate('Show parent','chrome.storage.local.set({vesperHiddenButterflyHosts:[]})');
      await waitFor(async()=>(await perches(child)).length>=3,7000,'Showing parent failed to restore child-frame perches');
      await evaluate('Hide parent again','chrome.storage.local.set({vesperHiddenButterflyHosts:["127.0.0.1"]})');
      await waitFor(async()=>(await perches(child)).length===0,5000,'Hidden parent left child-frame perches');
      const other=(await browser.send('Target.createTarget',{url:'about:blank'})).targetId;
      await browser.send('Target.activateTarget',{targetId:other});
      await delay(200);
      await browser.send('Target.activateTarget',{targetId:page});
      await delay(500);
      assert.equal((await perches(child)).length,0,'Tab switch overrode parent visibility');
      await browser.send('Target.closeTarget',{targetId:other});
      await evaluate('Reset site visibility','chrome.storage.local.set({vesperHiddenButterflyHosts:[]})');
      process.stdout.write(JSON.stringify({ok:true,defaultOff:true,latePlayback:true,reusedPlayer:true,liveDisable:true,independentPerches:multiple.length,iframeVisibility:true,tabReturn:true,nativeHostTest:false})+'\n');
      if (process.env.VESPER_SMART_AUDIO_PUBLIC === '1') {
        await evaluate('Enable smart audio for public probes', 'chrome.storage.local.set({vesperSmartAudio:true})');
        // Test-only witness: inspect even detached players without touching their bytes.
        await browser.send('Page.addScriptToEvaluateOnNewDocument',{source:`(() => {
          const seen=[]; Object.defineProperty(window,'__audioProbe',{value:seen});
          const play=HTMLMediaElement.prototype.play;
          HTMLMediaElement.prototype.play=function(...args){
            if(this.tagName==='AUDIO'&&seen.length<24&&!seen.some(r=>r.deref()===this))seen.push(new WeakRef(this));
            return Reflect.apply(play,this,args);
          };
        })()`},tab);
        const contexts=new Map();
        const onContext=event=>{
          const m=JSON.parse(event.data);
          if(m.sessionId!==tab)return;
          if(m.method==='Runtime.executionContextsCleared')contexts.clear();
          if(m.method==='Runtime.executionContextCreated')contexts.set(m.params.context.id,m.params.context);
          if(m.method==='Runtime.executionContextDestroyed')contexts.delete(m.params.executionContextId);
        };
        browser.socket.addEventListener('message',onContext);
        await browser.send('Runtime.enable',{},tab);
        await browser.send('Network.enable',{},tab);
        const responses=[];
        const onNetwork=event=>{
          const m=JSON.parse(event.data);
          if(m.sessionId!==tab||m.method!=='Network.responseReceived')return;
          const r=m.params.response;
          if((r.mimeType||'').toLowerCase().startsWith('audio/')||m.params.type==='Media'){
            try{responses.push({mime:r.mimeType,host:new URL(r.url).hostname,status:r.status});}catch{}
          }
        };
        browser.socket.addEventListener('message',onNetwork);
        for (const slug of (process.env.VESPER_QA_AUDIO_CONTINUITY === '1' ? ['KOUbZTbzH7ZUP09Y'] : ['qUFqPZpVqWkELpPU','PJCS4MET5yKbQxNW','qRbSUj8s8OvdkJnl','KOUbZTbzH7ZUP09Y'])) {
          responses.length=0;
          let result={slug};
          try {
            const nav=await browser.send('Page.navigate',{url:'https://suno.com/s/'+slug},tab);
            if(nav.errorText)throw new Error(nav.errorText);
            const getControls=()=>evalPage(`(() => {
              if(document.readyState==='loading'||!document.body)return null;
              const candidates=[...document.querySelectorAll('button,[role=button]')].map(b=>{
                const r=b.getBoundingClientRect(),label=(b.getAttribute('aria-label')||b.title||b.textContent||'').trim().slice(0,120);
                return {label,x:r.x+r.width/2,y:r.y+r.height/2,w:r.width,h:r.height,context:b.parentElement?.textContent.trim().slice(0,100),hit:document.elementFromPoint(r.x+r.width/2,r.y+r.height/2)?.closest('button,[role=button]')===b};
              }).filter(b=>b.w>=16&&b.h>=16&&b.x>=0&&b.x<innerWidth&&b.y>=0&&b.y<innerHeight);
              const play=candidates.filter(b=>/^(play|play song|play track|play audio)(\\s|$)/i.test(b.label));
              return play.length?{title:document.title,play}:null;
            })()`);
            await waitFor(getControls,12000,'No identifiable play control in the public page');
            await delay(1500); // SSR buttons may precede React hydration.
            const controls=await getControls();
            result.title=controls.title;
            result.controls=controls.play;
            const available=controls.play.filter(c=>c.hit).sort((a,b)=>b.w*b.h-a.w*a.h);
            if(!available.length || available.length>1 && available[0].w*available[0].h===available[1].w*available[1].h)
              throw new Error('Ambiguous or obscured play controls');
            const {x,y}=available[0];
            for(const type of ['mousePressed','mouseReleased'])
              await browser.send('Input.dispatchMouseEvent',{type,x,y,button:'left',clickCount:1},tab);
            const observed=()=>evalPage(`[...new Set([...document.querySelectorAll('audio'),...(window.__audioProbe||[]).map(r=>r.deref()).filter(Boolean)])].map(a=>({connected:a.isConnected,paused:a.paused,ready:a.readyState,duration:Number.isFinite(a.duration)?a.duration:null,progress:a.currentTime,source:a.currentSrc?new URL(a.currentSrc).protocol:null}))`);
            result.players=await waitFor(async()=>{const p=await observed();return p.some(a=>!a.paused&&a.progress>0)?p:null},10000,'Audio playback was not observed');
            await delay(400);
            result.butterfly=(await flyCenter())!==null;
            const perchesNow=await perches(tab);
            const fly=perchesNow.find(p=>p.class.split(' ').includes('fly'));
            if(fly){
              try{
                const hit=await browser.send('DOM.getNodeForLocation',{x:Math.round(fly.x+22),y:Math.round(fly.y+22),includeUserAgentShadowDOM:true},tab);
                const {object}=await browser.send('DOM.resolveNode',{backendNodeId:hit.backendNodeId},tab);
                const verdict=await browser.send('Runtime.callFunctionOn',{objectId:object.objectId,
                  functionDeclaration:'function(){return !!this.closest?.("button.fly")}',returnByValue:true},tab);
                result.butterflyHit=verdict.result.value===true;
              }catch(error){result.butterflyHitError=error.message;}
            }
            const observeOnly = process.env.VESPER_QA_AUDIO_CONTINUITY === '1';
            const snapshots = [];
            for (let sample = 0; sample < (observeOnly ? 7 : 1); sample++) {
              if (sample) await delay(5000);
              for(const context of contexts.values()){
              if(context.auxData?.isDefault!==false)continue;
              try{
                const reply=await browser.send('Runtime.evaluate',{contextId:context.id,expression:`(async()=>{
                  if(typeof VesperBrowserBody==='undefined')return {extension:false};
                  const players=[...document.querySelectorAll('audio')].filter(a=>!a.paused&&a.readyState>=2&&!a.mediaKeys);
                  if(players.length!==1)return {extension:true,proof:null};
                  const proof=${observeOnly} ? null : await VesperBrowserBody.inspectLocalMedia(players[0].currentSrc,location.origin,undefined,'audio');
                  const player=players[0], attr='data-vesper-media-provenance';
                  player.removeAttribute(attr);
                  player.dispatchEvent(new Event('vesper-media-provenance-request',{bubbles:true,composed:true}));
                  const witness=JSON.parse(player.getAttribute(attr)||'null');player.removeAttribute(attr);
                  const tracks=(witness?.tracks||[]).map(t=>({role:t.role,mime:t.mimeType,init:t.hasInit,retained:t.retainedBytes,appended:t.totalAppendedBytes,complete:t.bufferedComplete,ended:t.ended,retentionLoss:t.retentionLoss,retentionCause:t.retentionCause,revision:t.revision,initLength:t.initLength,timelineAdjusted:t.timelineAdjusted}));
                  const epochAttr='data-vesper-media-epoch';player.dispatchEvent(new Event('vesper-media-epoch-request',{bubbles:true,composed:true}));const epoch=player.getAttribute(epochAttr);player.removeAttribute(epochAttr);
                  return {extension:true,position:player.currentTime,duration:player.duration,epoch,proof:proof&&{mime:proof.mime,bytes:proof.sizeBytes,container:proof.container,sniffed:proof.sniffed},witness:{kind:witness?.kind,paths:witness?.paths?.length,tracks}};
                })()`,awaitPromise:true,returnByValue:true},tab);
                if(reply.result.value?.extension){result.localAudioProof=reply.result.value.proof;result.witness=reply.result.value.witness;snapshots.push({sample,...reply.result.value});break;}
              }catch{}
            }
            }
            if (observeOnly) result.snapshots=snapshots;
            result.audioResponses=responses.slice(0,12);
          } catch(error) {
            result.error=error.message;
            try{result.page=await evalPage(`({title:document.title,url:location.origin+location.pathname,
              text:document.body?.innerText.slice(0,300),
              players:[...new Set([...document.querySelectorAll('audio'),...(window.__audioProbe||[]).map(r=>r.deref()).filter(Boolean)])].map(a=>({connected:a.isConnected,paused:a.paused,ready:a.readyState,duration:Number.isFinite(a.duration)?a.duration:null,progress:a.currentTime,source:a.currentSrc?new URL(a.currentSrc).protocol:null})),
              dialogs:[...document.querySelectorAll('[role=dialog]')].map(d=>d.innerText.slice(0,200))})`)}catch{}
            result.audioResponses=responses.slice(0,12);
          }
          process.stdout.write(JSON.stringify(result)+'\n');
        }
        browser.socket.removeEventListener('message',onNetwork);
        browser.socket.removeEventListener('message',onContext);
      }
      return;
    }
    if (fenceLifecycleTest) {
      assert.ok(!nativeHostTest&&!captureRaceTest&&!directControlTest&&!playerRaceTest&&!feedPerformanceTest);
      const pageUrl='http://127.0.0.1:'+port+'/page';
      await browser.send('Runtime.enable',{},tab);
      const navigate=async()=>{
        browser.lifecycleEvents=[];
        await browser.send('Page.navigate',{url:pageUrl},tab);
        return waitFor(async()=>{
          const candidates=browser.lifecycleEvents.filter(m=>m.sessionId===tab&&m.method==='Runtime.executionContextCreated'&&!m.params.context.auxData?.isDefault);
          for(const m of candidates){
            try{
              const id=m.params.context.id;
              const r=await browser.send('Runtime.evaluate',{expression:'typeof chrome==="object"&&chrome.runtime?.id',contextId:id,returnByValue:true},tab);
              if(r.result.value===extensionId)return id;
            }catch{}
          }
          return null;
        },8000,'No actual extension isolated world');
      };
      let contextId=await navigate();
      const message=async payload=>{
        const r=await browser.send('Runtime.evaluate',{expression:'chrome.runtime.sendMessage('+JSON.stringify(payload)+')',contextId,awaitPromise:true,returnByValue:true},tab);
        assert.ok(!r.exceptionDetails,JSON.stringify(r.exceptionDetails));return r.result.value;
      };
      const revoke=generation=>message({type:'media-generation-revoke',playerKey:'player-41',generation});
      const stale=()=>message({type:'media-options',playerKey:'player-41',generation:9,pageUrl});
      assert.ok((await Promise.all([revoke(8),revoke(10),revoke(7),revoke(9)])).every(x=>x.ok));
      assert.equal((await stale()).code,'expired-selection');
      const before=await evaluate('Read persisted fence','chrome.storage.session.get("vesperGenerationFences").then(x=>x.vesperGenerationFences)');
      assert.equal(before.find(([key])=>JSON.parse(key)[3]==='player-41')[1].through,10);
      const oldWorker=worker.targetId;
      // Use a dedicated extension page DevTools session to stop the MV3
      // service worker, then wake it through a real content-script message.
      const extensionPage=(await browser.send('Target.createTarget',{url:'chrome-extension://'+extensionId+'/popup.html'})).targetId;
      const extensionSession=(await browser.send('Target.attachToTarget',{targetId:extensionPage,flatten:true})).sessionId;
      await browser.send('ServiceWorker.enable',{},extensionSession);
      const version=await waitFor(()=>{
        const rows=browser.lifecycleEvents.filter(m=>m.sessionId===extensionSession&&m.method==='ServiceWorker.workerVersionUpdated').flatMap(m=>m.params.versions||[]);
        return rows.find(v=>v.scriptURL?.startsWith('chrome-extension://'+extensionId+'/')&&v.runningStatus==='running');
      },4000,'No running extension service-worker version').catch(()=>null);
      if(version)await browser.send('ServiceWorker.stopWorker',{versionId:version.versionId},extensionSession);
      else await browser.send('Target.closeTarget',{targetId:oldWorker});
      await waitFor(async()=>!(await browser.send('Target.getTargets')).targetInfos.some(t=>t.targetId===oldWorker),8000,'Original service worker did not stop');
      assert.equal((await stale()).code,'expired-selection');
      const restarted=await waitFor(async()=> (await browser.send('Target.getTargets')).targetInfos.find(t=>t.type==='service_worker'&&t.url.startsWith('chrome-extension://'+extensionId+'/')),8000,'Extension worker did not restart');
      const restartedSession=(await browser.send('Target.attachToTarget',{targetId:restarted.targetId,flatten:true})).sessionId;
      const sentinel=await browser.send('Runtime.evaluate',{expression:'typeof globalThis.__ownershipSmoke',returnByValue:true},restartedSession);
      assert.equal(sentinel.result.value,'undefined','Old worker global survived restart');
      const rows=async()=> (await browser.send('Runtime.evaluate',{expression:'chrome.storage.session.get("vesperGenerationFences").then(x=>x.vesperGenerationFences)',awaitPromise:true,returnByValue:true},restartedSession)).result.value;
      assert.equal((await rows()).find(([key])=>JSON.parse(key)[3]==='player-41')[1].through,10);
      assert.ok((await revoke(3)).ok);
      assert.equal((await rows()).find(([key])=>JSON.parse(key)[3]==='player-41')[1].through,10);
      assert.ok((await message({type:'media-generation-revoke',playerKey:'player-42',generation:1})).ok);
      contextId=await navigate();
      assert.ok((await revoke(1)).ok);
      const after=await rows(),first=after.filter(([key])=>JSON.parse(key)[3]==='player-41');
      assert.deepEqual(first.map(([,v])=>v.through).sort((a,b)=>a-b),[1,10]);
      assert.equal(new Set(first.map(([key])=>JSON.parse(key)[2])).size,2);
      process.stdout.write(JSON.stringify({ok:true,realWorkerRestart:true,staleRejectedBeforeAndAfter:true,reorderedFloor:10,documentIsolation:true,playerIsolation:after.some(([key,v])=>JSON.parse(key)[3]==='player-42'&&v.through===1),storageRows:after.length})+'\n');
      return;
    }
    if (directControlTest) {
      assert.ok(!nativeHostTest && !captureRaceTest && !playerRaceTest && !feedPerformanceTest);
      await evaluate('Enable isolated control interception', 'chrome.storage.local.set({vesperPaused:false})');
      const cases = [
        {id:'named',name:'explicit.bin',label:'Download file',direct:true,baseline:true},
        {id:'empty',name:'',label:'Download file',direct:true},
        {id:'implicit.exe',name:null,label:'Download installer',direct:true},
        {id:'extensionless',name:null,label:'Get file',aria:true,direct:true},
        {id:'delayed',name:'',label:'Export report',delay:300,direct:true},
        {id:'delayed-named',name:'report.bin',label:'Export report',delay:300,direct:true,baseline:true},
        {id:'redirect',name:null,label:'Download file',direct:true},
        {id:'inline.exe',name:null,label:'Download file',direct:false,probed:true},
        {id:'background',name:null,label:'Open details',direct:false},
        {id:'competing',name:'',label:'Download file',delay:700,competing:true,direct:false},
        {id:'competing-named',name:'stale.bin',label:'Download file',delay:700,competing:true,direct:false,baseline:true},
        {id:'competing-explicit',name:'',label:'Download file',delay:700,competing:true,secondLabel:'Download file',direct:false}
      ];
      const results=[];
      const click=async xy=>{for(const type of ['mousePressed','mouseReleased'])await browser.send('Input.dispatchMouseEvent',{type,...xy,button:'left',clickCount:1},tab);};
      for(const item of cases){
        await browser.send('Page.navigate',{url:'http://127.0.0.1:'+port+'/page'},tab);
        await waitFor(async()=> (await browser.send('Runtime.evaluate',{expression:"location.pathname==='/page'&&document.readyState==='complete'",returnByValue:true},tab)).result.value,5000,'Control page did not load');
        await delay(350);
        const before=await evaluate('Record ownership boundary','({created:__ownershipSmoke.created.length,accepts:__ownershipSmoke.raceCalls.filter(x=>x.operation==="accept").length})');
        const requestStart=serverRequests.length;
        const {result}=await browser.send('Runtime.evaluate',{returnByValue:true,expression:
          '('+function(item){
            const label=document.createElement('span');label.id='label';label.textContent=item.label;
            const button=document.createElement(item.aria?'div':'button');
            button.style='position:fixed;top:20px;left:20px;width:180px;height:50px;z-index:9999';
            if(item.aria){button.setAttribute('role','button');button.setAttribute('aria-labelledby','label');}
            button.append(label);
            button.onclick=()=>{
              const trigger=()=>{const a=document.createElement('a');a.href='/control/'+item.id;if(item.name!==null)a.download=item.name;a.click();};
              if(item.delay)setTimeout(trigger,item.delay);else trigger();
            };
            const other=document.createElement('button');other.textContent=item.secondLabel||'Open settings';
            other.style='position:fixed;top:100px;left:20px;width:180px;height:50px;z-index:9999';
            document.body.append(button,other);
            const center=x=>{const r=x.getBoundingClientRect();return {x:r.left+r.width/2,y:r.top+r.height/2};};
            return {main:center(button),other:center(other)};
          }.toString()+')('+JSON.stringify(item)+')'},tab);
        await click(result.value.main);
        if(item.competing){await delay(100);await click(result.value.other);}
        const route='/control/'+item.id,expected=baselineExtension?!!item.baseline:item.direct;
        if(expected){
          await waitFor(async()=> (await evaluate('Wait for simulated acceptance','__ownershipSmoke.raceCalls.filter(x=>x.operation==="accept").length'))>before.accepts,10000,'No direct acceptance: '+item.id);
          await delay(250);
        }else{
          await waitFor(()=>serverRequests.slice(requestStart).some(x=>x.path===route&&x.method==='GET'),10000,'Original browser action absent: '+item.id);
          await delay(850);
        }
        const observed=await evaluate('Read control ownership','({created:__ownershipSmoke.created.length,accepts:__ownershipSmoke.raceCalls.filter(x=>x.operation==="accept").length,calls:__ownershipSmoke.raceCalls})');
        const requests=serverRequests.slice(requestStart).filter(x=>x.path===route);
        const direct=observed.created===before.created&&observed.accepts>before.accepts&&requests.some(x=>x.method==='HEAD')&&!requests.some(x=>x.pageRequest);
        assert.equal(direct,expected,'Incorrect direct ownership: '+item.id+' '+JSON.stringify({before,observed,requests}));
        if(!expected&&(!item.probed||baselineExtension))assert.equal(requests[0]?.method,'GET','Unselected navigation was probed: '+item.id);
        if(expected)assert.equal(observed.accepts-before.accepts,1,'Duplicate acceptance: '+item.id);
        if(item.id==='redirect'&&expected)assert.ok(serverRequests.slice(requestStart).some(x=>x.path==='/control/redirect-final'&&x.method==='HEAD'),'Final redirect was not verified');
        results.push({id:item.id,direct,chromeStarts:observed.created-before.created,accepts:observed.accepts-before.accepts,requests});
      }
      process.stdout.write(JSON.stringify({ok:true,simulatedNative:true,baseline:!!baselineExtension,results})+'\n');
      return;
    }
    if (process.env.VESPER_CFT_GENERATED_ONLY === '1') {
      assert.ok(!nativeHostTest && !captureRaceTest && !playerRaceTest, 'Generated-file fallback uses permission-isolated Chrome.');
      await evaluate('Resume automatic capture', "chrome.storage.local.set({vesperPaused:false})");
      const diagnostics = () => evaluate('Read local policy diagnostics',
        "chrome.storage.local.get('vesperFailureLog').then(r=>r.vesperFailureLog||[])");
      const results = [];
      for (const [fileName, mime, policyFallback] of [
        ['fixture.test.mjs','text/javascript',true], ['fixture.js','application/javascript',true],
        ['fixture.txt','text/plain',false], ['fixture.svg','image/svg+xml',false]
      ]) {
        await browser.send('Page.navigate', {url:'http://127.0.0.1:'+port+'/page'}, tab);
        await waitFor(async () => (await browser.send('Runtime.evaluate', {
          expression:"location.pathname === '/page' && document.readyState === 'complete'",returnByValue:true
        },tab)).result.value,5000,'Generated-file fixture did not load.');
        // Allow document_idle listeners and their asynchronous preferences to settle.
        await delay(700);
        const previous = new Set((await diagnostics()).map(e=>e.id));
        const text = mime === 'image/svg+xml'
          ? '<svg xmlns="http://www.w3.org/2000/svg" width="1" height="1"><rect width="1" height="1"/></svg>'
          : '// isolated inert generated-file fixture: ' + fileName + '\n';
        const {result} = await browser.send('Runtime.evaluate', {returnByValue:true,expression:
          `(() => {
            window.__fixtureGeneratedResults=[];
            document.addEventListener('vesper-generated-download-result', event => {
              try { window.__fixtureGeneratedResults.push(JSON.parse(event.detail).outcome); } catch {}
            });
            const button=document.createElement('button');
            button.textContent='Export fixture';
            button.style='position:fixed;top:10px;left:10px;z-index:9999';
            button.onclick=()=>{
              const anchor=document.createElement('a');
              const url=URL.createObjectURL(new Blob([${JSON.stringify(text)}],{type:${JSON.stringify(mime)}}));
              anchor.href=url;anchor.download=${JSON.stringify(fileName)};
              anchor.click();URL.revokeObjectURL(url);
            };
            document.body.append(button);
            const rect=button.getBoundingClientRect();
            return {x:rect.left+rect.width/2,y:rect.top+rect.height/2};
          })()`
        },tab);
        for (const type of ['mousePressed','mouseReleased'])
          await browser.send('Input.dispatchMouseEvent',{type,...result.value,button:'left',clickCount:1},tab);
        const saved = await waitFor(async()=> {
          const items=await evaluate('Inspect fixture downloads','chrome.downloads.search({})');
          return items.find(item=>item.filename?.endsWith(fileName)&&item.state==='complete');
        },15000,'Chrome did not complete '+fileName);
        assert.equal(await readFile(join(downloadFolder,fileName),'utf8'),text);
        let policy;
        if (policyFallback) {
          policy = (await waitFor(async()=> (await diagnostics()).find(e=>
            !previous.has(e.id)&&e.kind==='handoff'&&e.code==='generated-script-policy'),
            5000,'Expected generated-script-policy diagnostic was not recorded for '+fileName)).code;
        } else {
          // The disposable manifest has no nativeMessaging permission. The
          // automatic path must fail safely and hand its retained alias back
          // to Chrome, even though the page already revoked the original URL.
          const outcomes = await waitFor(async()=> {
            const {result}=await browser.send('Runtime.evaluate',{
              expression:'window.__fixtureGeneratedResults',returnByValue:true
            },tab);
            return result.value?.length ? result.value : null;
          },5000,'Expected native-unavailable generated fallback for '+fileName);
          assert.deepEqual(outcomes,['failed']);
          policy='native-unavailable-fallback';
        }
        const items=await evaluate('Check unique Chrome ownership','chrome.downloads.search({})');
        assert.equal(items.filter(item=>item.filename?.endsWith(fileName)).length,1);
        results.push({fileName,mime,bytes:Buffer.byteLength(text),browserId:saved.id,policy,verified:true});
      }
      process.stdout.write(JSON.stringify({ok:true,nativePermission:false,generated:results})+'\n');
      return;
    }
    async function clickDownloadLink(path, name) {
      await browser.send('Page.navigate', { url: 'http://127.0.0.1:' + port + '/page' }, tab);
      await waitFor(async () => (await browser.send('Runtime.evaluate', {
        expression: "location.pathname === '/page' && !!document.body", returnByValue: true
      }, tab)).result.value, 5000, 'The fixture page did not open.');
      const { result } = await browser.send('Runtime.evaluate', { returnByValue: true, expression:
        "(() => { const link = document.createElement('a'); link.href = " + JSON.stringify(path)
        + "; link.download = " + JSON.stringify(name) + "; link.textContent = 'Download';"
        + "link.style = 'position:fixed;top:10px;left:10px;z-index:9999'; document.body.append(link);"
        + "const rect = link.getBoundingClientRect(); return { x: rect.left + rect.width/2, y: rect.top + rect.height/2 }; })()"
      }, tab);
      for (const type of ['mousePressed', 'mouseReleased'])
        await browser.send('Input.dispatchMouseEvent', { type, ...result.value, button: 'left', clickCount: 1 }, tab);
    }
    await browser.send('Page.navigate', { url: 'http://127.0.0.1:' + port + '/fixture' }, tab);

    const item = await waitFor(async () => {
      const matches = await evaluate("Read Chrome downloads", "chrome.downloads.search({})");
      return matches.find(candidate => candidate.filename?.endsWith('vesper-browser-owned-fixture.bin')
        && candidate.state === 'complete');
    }, 15000, 'Chrome did not finish the isolated fixture download.');
    const observations = await evaluate('Read Chrome events', 'globalThis.__ownershipSmoke');
    const saved = await readFile(join(downloadFolder, 'vesper-browser-owned-fixture.bin'));
    assert.equal(saved.compare(bytes), 0, 'Chrome did not save the source bytes exactly.');
    assert.equal(observations.created.length, 1, 'The extension missed or duplicated the Chrome download event.');
    assert.equal(observations.created[0].id, item.id);
    assert.equal(item.state, 'complete');
    assert.ok(item.filename.startsWith(downloadFolder), 'The download escaped the isolated test folder.');
    const decisions = await evaluate("Read VESPER decisions", "chrome.storage.session.get('vesperCaptureDecisions')");
    assert.ok(!decisions.vesperCaptureDecisions?.some(entry => entry.outcome === 'moved'),
      'A Chrome-owned file was falsely marked as a VESPER download.');

    // With interception enabled, a page-generated download must still stay in Chrome.
    await evaluate('Resume automatic capture', "chrome.storage.local.set({ vesperPaused: false })");
    const blobName = 'vesper-page-made-fixture.bin';
    await browser.send('Page.navigate', { url: 'http://127.0.0.1:' + port + '/page' }, tab);
    await waitFor(async () => {
      const result = await browser.send('Runtime.evaluate',
        { expression: "document.title === 'VESPER smoke fixture' && !!document.body", returnByValue: true }, tab);
      return result.result.value;
    }, 5000, 'The isolated fixture page did not load.');
    const generated = await browser.send('Runtime.evaluate', { expression:
      "(() => { const link = document.createElement('a');"
      + "link.href = URL.createObjectURL(new Blob([new Uint8Array(262144).fill(90)]));"
      + "link.download = 'vesper-page-made-fixture.bin'; document.body.append(link); link.click(); URL.revokeObjectURL(link.href); })()"
    }, tab);
    assert.ok(!generated.exceptionDetails, 'Could not create the isolated Blob download.');
    const blobDownload = await waitFor(async () => {
      const matches = await evaluate('Read page-made download', 'chrome.downloads.search({})');
      return matches.find(candidate => candidate.filename?.endsWith(blobName) && candidate.state === 'complete');
    }, 15000, 'Chrome did not finish the page-generated download.');
    assert.equal((await readFile(join(downloadFolder, blobName))).compare(bytes), 0);
    await waitFor(async () => {
      const capture = await evaluate('Read final capture decisions', "chrome.storage.session.get('vesperCaptureDecisions')");
      return capture.vesperCaptureDecisions?.some(entry => entry.id === blobDownload.id
        && entry.outcome === 'failed' && entry.reason === 'browser-generated');
    }, 5000, 'The extension did not record that Chrome owns the page-generated download.');
    let captureRace = null;
    let managedDownloads = null;
    if (captureRaceTest) {
      await browser.send('Runtime.evaluate', { expression:
        "(() => { const form = document.createElement('form'); form.method = 'POST'; form.action = '/single-post';"
        + "document.body.append(form); form.submit(); })()"
      }, tab);
      const post = await waitFor(async () => {
        const matches = await evaluate('Read one-use POST download', 'chrome.downloads.search({})');
        return matches.find(item => item.filename?.endsWith('vesper-single-post.bin') && item.state === 'complete');
      }, 15000, 'Chrome did not finish the one-use POST.');
      assert.ok(post.filename.startsWith(downloadFolder));
      assert.equal((await readFile(post.filename)).compare(bytes), 0);
      assert.deepEqual(serverRequests.filter(entry => entry.path === '/single-post').map(entry => entry.method), ['POST']);
      const reports = await evaluate('Check Chrome-only completion', '__ownershipSmoke.managed');
      assert.equal(reports.some(item => item.operation === 'complete'), false, 'Chrome-owned files must not be imported.');
      const captures = await evaluate('Check generated files were not replayed', '__ownershipSmoke.raceCalls');
      assert.equal(captures.some(call => call.type === 'browser-capture' || call.type === 'browser-submit'), false);
      managedDownloads = { blobKeptInChrome: true, oneUsePostKeptInChrome: true, imported: false };
      captureRace = [];
      for (const fixture of ['fast', 'during-check', 'policy-window', 'delayed', 'progressed', 'no-range']) {
        const name = `vesper-race-${fixture}.bin`;
        const before = await evaluate('Read race call count', '__ownershipSmoke.raceCalls.length');
        await browser.send('Page.navigate', { url: 'http://127.0.0.1:' + port + '/race-' + fixture }, tab);
        const file = await waitFor(async () => {
          const matches = await evaluate('Read fixture download', 'chrome.downloads.search({})');
          return matches.find(candidate => candidate.filename?.endsWith(name)
            && (candidate.state === 'complete' || candidate.error === 'USER_CANCELED'));
        }, 15000, 'The ' + fixture + ' race fixture did not settle.');
        assert.ok(file.filename.startsWith(downloadFolder), 'The race fixture escaped the isolated test folder.');
        const taken = file.error === 'USER_CANCELED';
        if (!taken) assert.equal((await readFile(file.filename)).compare(bytes), 0);
        const readCalls = () => evaluate('Read race calls', `__ownershipSmoke.raceCalls.slice(${before})`);
        const calls = await waitFor(async () => {
          const calls = await readCalls();
          const pending = calls.some(call => call.type === 'browser-capture');
          return !pending || calls.some(call => call.operation === (taken ? 'accept' : 'abandon')) ? calls : null;
        }, 5000, 'The simulated transfer did not settle for ' + fixture);
        const attempted = calls.some(call => call.type === 'browser-capture');
        const reachedAccept = calls.some(call => call.operation === 'accept');
        captureRace.push({ fixture, attempted, reachedAccept, taken, bytes: file.fileSize });
        assert.equal(calls.some(call => call.type === 'hello'), false, 'Unsigned capture sent a separate policy request.');
        assert.equal(reachedAccept, taken, 'Chrome cancellation must follow native acceptance.');
        if (fixture === 'delayed') assert.equal(taken, true, 'A new, resumable attachment must be captured.');
        if (fixture === 'progressed') {
          assert.equal(attempted, true, 'The slowed helper must see the initial proof.');
          assert.equal(taken, false, 'A progressing Chrome download must keep its original bytes.');
          assert.ok(calls.some(call => call.operation === 'abandon'), 'The unused native stage must be abandoned.');
        }
        if (fixture === 'no-range')
          assert.equal(taken, true, 'A zero-byte paused Chrome item may be resumed even without range support.');
        await waitFor(async () => {
          const logs = await evaluate('Read capture decisions', "chrome.storage.session.get('vesperCaptureDecisions')");
          return logs.vesperCaptureDecisions?.some(entry => entry.id === file.id && entry.outcome === 'failed');
        }, 5000, 'The extension did not record the Chrome miss.');
      }
      const parallelAddress = 'http://127.0.0.1:' + port + '/race-same-url';
      const parallelStart = await evaluate('Count native calls before concurrent downloads', '__ownershipSmoke.raceCalls.length');
      const tabs = [];
      for (let i = 0; i < 2; i++) {
        const { targetId } = await browser.send('Target.createTarget', { url: 'about:blank' });
        const { sessionId } = await browser.send('Target.attachToTarget', { targetId, flatten: true });
        tabs.push({ targetId, sessionId });
      }
      try {
        await Promise.all(tabs.map(({ sessionId }) => browser.send('Page.navigate', { url: parallelAddress }, sessionId)));
        const files = await waitFor(async () => {
          const items = await evaluate('Read same-URL downloads', 'chrome.downloads.search({})');
          const matches = items.filter(item => item.url === parallelAddress);
          return matches.length === 2 && matches.every(item => item.state === 'complete') ? matches : null;
        }, 15000, 'Both same-URL downloads must stay in Chrome and complete.');
        assert.equal(sameUrlRequests, 2);
        assert.notEqual(files[0].id, files[1].id);
        const parallelCalls = await evaluate('Read concurrent handoff calls', `__ownershipSmoke.raceCalls.slice(${parallelStart})`);
        assert.equal(parallelCalls.some(call => call.operation === 'accept'), false);
        for (const variant of [1, 2]) {
          const file = files.find(item => item.filename.endsWith(`vesper-race-same-url-${variant}.bin`));
          assert.ok(file?.filename.startsWith(downloadFolder));
          assert.equal((await readFile(file.filename)).compare(Buffer.alloc(bytes.length, variant)), 0);
        }
        managedDownloads.sameUrlRepresentationsVerified = files.length;
      } finally {
        for (const { targetId } of tabs) await browser.send('Target.closeTarget', { targetId });
      }
      const createdBefore = await evaluate('Count Chrome download entries', '__ownershipSmoke.created.length');
      const earlyBefore = await evaluate('Count previous native calls', '__ownershipSmoke.raceCalls.length');
      await clickDownloadLink('/race-delayed', 'vesper-race-delayed.bin');
      const notices = () => browser.send('Runtime.evaluate', { expression:
        "Array.from(document.querySelectorAll('[role=status]')).map(x=>x.textContent)", returnByValue:true }, tab)
        .then(reply=>reply.result.value || []);
      assert.ok((await notices()).includes('Checking download…'), 'The trusted click must show pending feedback before native acceptance.');
      await waitFor(() => evaluate('Find native acceptance',
        `__ownershipSmoke.raceCalls.slice(${earlyBefore}).some(call => call.operation === 'accept')`), 8000,
        'The trusted download click was not accepted by the simulated helper.');
      await waitFor(async () => (await notices()).includes('Sent to VESPER'), 5000,
        'Native acceptance must immediately show accepted feedback, without a completion event.');
      assert.equal(await evaluate('Count Chrome entries after acceptance', '__ownershipSmoke.created.length'), createdBefore);
    }
    let nativeCapture = null;
    if (nativeHostTest) {
      assert.equal(await evaluate('Check no native calls before the valid file', '__ownershipSmoke.nativeCalls'), 0,
        'Chrome-owned and page-generated downloads must not call the native host.');

      const hello = await evaluate('Call registered native host',
        "new Promise((resolve, reject) => chrome.runtime.sendNativeMessage('com.vesper.downloader',"
        + "{ v: 2, id: 'chrome-native-host-smoke-hello', type: 'hello' }, response => {"
        + "const error = chrome.runtime.lastError; if (error) reject(new Error(error.message)); else resolve(response); }))");
      assert.equal(hello?.ok, true, 'The registered native host did not answer its hello request.');
      assert.equal(hello?.data?.app, 'VESPER');

      const createdBefore = await evaluate('Count Chrome download entries', '__ownershipSmoke.created.length');
      await clickDownloadLink('/native-redirect', nativeFileName);

      const capturedPath = join(nativeDownloadFolder, nativeFileName);
      const capturedBytes = await waitFor(async () => {
        try {
          const file = await readFile(capturedPath);
          return file.compare(bytes) === 0 ? file : null;
        } catch { return null; }
      }, 25000, 'VESPER did not publish the accepted Chrome transfer in the isolated output folder.');
      assert.equal(await evaluate('Count Chrome entries after publication', '__ownershipSmoke.created.length'), createdBefore);
      const chromeFiles = await readdir(downloadFolder);
      assert.equal(chromeFiles.some(name => name.startsWith(nativeFileName)), false,
        'The accepted file must not remain in Chrome’s download folder.');
      const finalState = await evaluate('Read native handoff observations', 'globalThis.__ownershipSmoke');
      assert.ok(finalState.nativeMessages.some(message => message.type === 'browser-capture'));
      assert.ok(finalState.nativeMessages.some(message => message.type === 'browser-transfer' && message.operation === 'accept'));

      const originalSubmission = finalState.nativeMessages.find(message => message.type === 'browser-capture');
      assert.ok(originalSubmission?.response?.ok, 'The captured download did not receive a native response.');
      const duplicate = await evaluate('Repeat the same native submission',
        "(async () => { const original = __ownershipSmoke.nativeMessages.find(message => message.type === 'browser-capture');"
        + "if (!original) throw new Error('The original submission was not observed');"
        + "return await new Promise((resolve, reject) => chrome.runtime.sendNativeMessage('com.vesper.downloader',"
        + "structuredClone(original.message), response => { const error = chrome.runtime.lastError;"
        + "if (error) reject(new Error(error.message)); else resolve(response); })); })()");
      assert.equal(duplicate?.ok, true, 'The registered host rejected an identical browser submission.');
      assert.equal(duplicate?.results?.[0]?.status, 'already-submitted',
        'An identical native submission must resolve to the original VESPER job.');
      assert.equal(duplicate?.results?.[0]?.jobId, originalSubmission.response.results?.[0]?.jobId,
        'Duplicate submission created or returned a different VESPER job.');
      assert.equal(duplicate?.results?.[0]?.transferReady, true,
        'The duplicate response lost the original transfer readiness.');

      await browser.send('Page.navigate', { url: 'http://127.0.0.1:' + port + '/native-refusal-redirect' }, tab);
      const refused = await waitFor(async () => {
        const matches = await evaluate('Read Chrome refusal download', 'chrome.downloads.search({})');
        return matches.find(candidate => candidate.filename?.endsWith(refusalFileName) && candidate.state === 'complete');
      }, 20000, 'Chrome did not keep the download after VESPER refused the changed source identity.');
      assert.ok(refused.filename.startsWith(downloadFolder), 'The refused download escaped Chrome’s isolated output folder.');
      const refusedBytes = await readFile(refused.filename);
      assert.equal(refusedBytes.compare(bytes), 0, 'Chrome did not retain the exact refused source bytes.');
      const refusalDecision = await waitFor(async () => {
        const state = await evaluate('Read refusal decision', "chrome.storage.session.get('vesperCaptureDecisions')");
        return state.vesperCaptureDecisions?.find(entry => entry.id === refused.id);
      }, 8000, 'The extension did not explain the refused browser handoff.');
      assert.equal(refusalDecision.outcome, 'failed');

      await browser.send('Page.navigate', { url: 'http://127.0.0.1:' + port + '/native-signin-redirect' }, tab);
      const signInBrowserFile = await waitFor(async () => {
        const matches = await evaluate('Read Chrome sign-in download', 'chrome.downloads.search({})');
        return matches.find(candidate => candidate.filename?.endsWith(signInFileName) && candidate.state === 'complete');
      }, 20000, 'Chrome did not retain its signed-in download after VESPER declined unauthenticated replay.');
      assert.ok(signInBrowserFile.filename.startsWith(downloadFolder), 'The sign-in download escaped Chrome’s isolated output folder.');
      assert.equal((await readFile(signInBrowserFile.filename)).compare(bytes), 0,
        'Chrome did not retain the exact signed-in source bytes.');
      const signInDecision = await waitFor(async () => {
        const state = await evaluate('Read sign-in decision', "chrome.storage.session.get('vesperCaptureDecisions')");
        return state.vesperCaptureDecisions?.find(entry => entry.id === signInBrowserFile.id);
      }, 8000, 'The extension did not explain why the signed-in download stayed in Chrome.');
      assert.equal(signInDecision.outcome, 'failed');
      const postScenarioState = await evaluate('Read sign-in native request', 'globalThis.__ownershipSmoke');
      const signInRequest = postScenarioState.nativeMessages.find(message => message.type === 'browser-capture'
        && message.message.items?.some(item => item.url.endsWith('/native-signin-protected')));
      assert.equal(signInRequest, undefined, 'The helper must not replay a Chrome-owned file.');
      assert.equal(serverRequests.some(request => request.path === '/native-signin-protected'
        && request.pageRequest && request.cookiePresent), true,
      'Chrome did not follow the redirect with its own fixture-only session cookie.');
      assert.equal(serverRequests.some(request => request.path === '/native-signin-protected'
        && !request.pageRequest && request.cookiePresent), false,
      'VESPER must not receive Chrome’s fixture-only session cookie when sign-in access is off.');

      nativeCapture = {
        accepted: true,
        redirected: true,
        chromeEntryCreated: false,
        bytes: capturedBytes.length,
        sha256: createHash('sha256').update(capturedBytes).digest('hex'),
        chromeFileRetained: false,
        duplicateSubmission: { status: duplicate.results[0].status, sameJob: duplicate.results[0].jobId === originalSubmission.response.results?.[0]?.jobId },
        refusal: { chromeRetainedBytes: refusedBytes.length, decision: refusalDecision.outcome },
        signIn: { chromeRetainedBytes: (await readFile(signInBrowserFile.filename)).length, decision: signInDecision.outcome,
          chromeCookieObserved: true, credentialSentToNative: false },
        nativeCalls: postScenarioState.nativeCalls,
        nativeTypes: [...new Set(postScenarioState.nativeMessages.map(message => message.type))],
        serverRequests: serverRequests.map(request => ({ ...request }))
      };
    } else {
      assert.equal(await evaluate('Check native isolation', '__ownershipSmoke.nativeCalls'), 0);
    }

    await browser.send('Page.navigate', { url: 'http://127.0.0.1:' + port + '/player' }, tab);
    async function findButterfly() {
      const { root: dom } = await browser.send('DOM.getDocument', { depth: -1, pierce: true }, tab);
      const nodes = [dom];
      for (const node of nodes) {
        nodes.push(...(node.children || []), ...(node.shadowRoots || []));
        if (node.nodeName !== 'BUTTON') continue;
        const index = node.attributes?.indexOf('class') ?? -1;
        const classes = index < 0 ? [] : node.attributes[index + 1].split(' ');
        if (classes.includes('fly')) return { nodeId: node.nodeId, shown: classes.includes('show') && !node.attributes.includes('hidden'),
          resting: node.attributes[node.attributes.indexOf('title') + 1] === 'Find media again with VESPER' };

      }
      return null;
    }
    const flyShown = async () => (await findButterfly())?.shown ?? null;
    await waitFor(() => flyShown(), 5000, 'The butterfly did not appear on the regular player.');
    await evaluate('Pause on a page with a player', 'chrome.storage.local.set({ vesperPaused: true })');
    await waitFor(async () => !(await flyShown()), 5000, 'The butterfly stayed visible during Pause.');
    await evaluate('Resume on the same page', 'chrome.storage.local.set({ vesperPaused: false })');
    await waitFor(() => flyShown(), 5000, 'The butterfly did not return after resuming.');
    for (const [mode, enter, leave, pointerX] of [
      ['wrapper fullscreen', "player.requestFullscreen()", 'document.exitFullscreen()', 400],
      ['expanded player', "player.classList.add('expanded')", "player.classList.remove('expanded')", 440]
    ]) {
      const result = await browser.send('Runtime.evaluate', { expression: enter, awaitPromise: true, userGesture: true }, tab);
      assert.ok(!result.exceptionDetails, 'Could not enter ' + mode);
      await waitFor(async () => (await flyShown()) === false, 5000, 'The butterfly stayed visible in ' + mode);
      await browser.send('Input.dispatchMouseEvent', { type: 'mouseMoved', x: pointerX, y: 220 }, tab);
      await waitFor(() => flyShown(), 2500, 'The butterfly did not wake in ' + mode);
      await browser.send('Runtime.evaluate', { expression: leave, awaitPromise: true }, tab);
    }
    const enterVideo = await browser.send('Runtime.evaluate', {
      expression: 'player.querySelector("video").requestFullscreen()', awaitPromise: true, userGesture: true
    }, tab);
    assert.ok(!enterVideo.exceptionDetails, 'Could not enter native video fullscreen.');
    await waitFor(async () => (await flyShown()) === false, 2500, 'Native video fullscreen did not hide the page overlay.');
    await browser.send('Input.dispatchKeyEvent', { type: 'keyDown', key: 'V', code: 'KeyV', modifiers: 9, windowsVirtualKeyCode: 86 }, tab);
    await browser.send('Input.dispatchKeyEvent', { type: 'keyUp', key: 'V', code: 'KeyV', modifiers: 9, windowsVirtualKeyCode: 86 }, tab);
    await waitFor(async () => {
      const reply = await browser.send('Runtime.evaluate', { expression: '!document.fullscreenElement', returnByValue: true }, tab);
      const { root } = await browser.send('DOM.getDocument', { depth: -1, pierce: true }, tab);
      const nodes = [root];
      for (const node of nodes) {
        nodes.push(...(node.children || []), ...(node.shadowRoots || []));
        if (node.attributes?.includes('panel show')) return reply.result.value;
      }
      return false;
    }, 3000, 'The shortcut did not leave native fullscreen and open the same player.');
    // Actual MSE append calls in two simultaneous players, not a VM mock.
    await browser.send('Page.navigate', { url: 'http://127.0.0.1:' + port + '/mse-feed' }, tab);
    const mse = await waitFor(async () => {
      const reply = await browser.send('Runtime.evaluate', { expression: `(() => {
        if (!window.fixture) return null;
        if (fixture.errors.length) return {errors: fixture.errors};
        if (!fixture.ready || first.readyState < 1 || second.readyState < 1) return null;
        return [first,second].map(player => {
          player.removeAttribute('data-vesper-media-provenance');
          player.dispatchEvent(new Event('vesper-media-provenance-request',{bubbles:true}));
          const data = JSON.parse(player.getAttribute('data-vesper-media-provenance') || '{"paths":[]}');
          player.removeAttribute('data-vesper-media-provenance');
          return {id:player.id, readyState:player.readyState, paths:data.paths.map(item=>item.path), fingerprints:data.paths.map(item=>item.fingerprint)};
        });
      })()`, returnByValue: true }, tab);
      const value = reply.result.value;
      return Array.isArray(value) && value.some(item => !item.fingerprints?.length || item.fingerprints.some(hash => !hash)) ? null : value;
    }, 10000, 'Two real MediaSource players did not load.');
    assert.ok(Array.isArray(mse), JSON.stringify(mse));
    assert.deepEqual(mse.map(x => x.paths), [
      ['http://127.0.0.1:' + port + '/asset-100001/clip.mp4'],
      ['http://127.0.0.1:' + port + '/asset-200002/clip.mp4']
    ], 'Cross-player provenance or signed query leakage.');
    assert.deepEqual(mse.map(x => x.fingerprints), ['one','two'].map((session,index) => [createHash('sha256')
      .update('http://127.0.0.1:' + port + '/asset-' + (index ? '200002' : '100001') + '/clip.mp4?session=fixture-' + session).digest('hex')]),
      'Exact source fingerprints did not match the observed requests.');
    await evaluate('Pause automatic capture on the MediaSource fixture', 'chrome.storage.local.set({ vesperPaused: true })');
    const { result: source } = await browser.send('Runtime.evaluate', { expression: 'first.currentSrc', returnByValue: true }, tab);
    assert.match(source.value, /^blob:/);
    const picker = await evaluate('Open the MediaSource player from the right-click action', `(async () => {
      const active = (await chrome.tabs.query({})).find(tab => tab.url === 'http://127.0.0.1:${port}/mse-feed');
      return chrome.tabs.sendMessage(active.id, { type: 'vesper-open-picker', playerUrl: ${JSON.stringify(source.value)} }, { frameId: 0 });
    })()`);
    assert.equal(picker?.ok, true, 'Pause prevented the explicit player picker from opening.');
    assert.equal(await flyShown(), false, 'Opening the picker during Pause revealed the butterfly.');
    await evaluate('Resume before the intent checks', 'chrome.storage.local.set({ vesperPaused: false })');
    // Test placement through the real closed shadow DOM, without modifying the
    // content script or asking its private ranking function which player won.
    const intentScenarios = [];
    async function playerBounds(id) {
      const result = await browser.send('Runtime.evaluate', { expression: `(() => {
        const el = document.getElementById(${JSON.stringify(id)});
        if (!el || el.readyState < 1) return null;
        const r = el.getBoundingClientRect();
        return {left:r.left,right:r.right,top:r.top,bottom:r.bottom};
      })()`, returnByValue: true }, tab);
      return result.result.value;
    }
    async function butterflyInside(id) {
      const rect = await playerBounds(id);
      if (!rect) return false;
      const { root: dom } = await browser.send('DOM.getDocument', { depth: -1, pierce: true }, tab);
      const nodes = [dom];
      for (const node of nodes) {
        nodes.push(...(node.children || []), ...(node.shadowRoots || []));
        if (node.nodeName !== 'BUTTON') continue;
        const index = node.attributes?.indexOf('class') ?? -1;
        if (index < 0 || !node.attributes[index + 1].split(' ').includes('fly')) continue;
        try {
          const { model } = await browser.send('DOM.getBoxModel', { nodeId: node.nodeId }, tab);
          const x = (model.border[0] + model.border[4]) / 2;
          return x >= rect.left && x <= rect.right;
        } catch { return false; }
      }
      return false;
    }
    for (const variant of [0, 1, 4, 5]) {
      await browser.send('Page.navigate', { url: 'http://127.0.0.1:' + port + '/intent-feed?case=' + variant }, tab);
      await waitFor(() => butterflyInside('main-media'), 8000, 'A larger incidental loop displaced the primary player, case ' + variant);
      intentScenarios.push({ variant, primarySelected: true });
      const target = await waitFor(() => playerBounds('incidental-media'), 5000, 'The secondary player never loaded.');
      const x = (target.left + target.right) / 2, y = (target.top + target.bottom) / 2;
      await browser.send('Input.dispatchMouseEvent', { type:'mousePressed', x, y, button:'left', clickCount:1 }, tab);
      await browser.send('Input.dispatchMouseEvent', { type:'mouseReleased', x, y, button:'left', clickCount:1 }, tab);
      await waitFor(() => butterflyInside('incidental-media'), 5000, 'A deliberate interaction did not select the secondary player, case ' + variant);
      intentScenarios.at(-1).interactionSelected = true;
      await browser.send('Runtime.evaluate', { expression: "document.getElementById('incidental-media').src='/player.webm?next=1'" }, tab);
      await waitFor(() => butterflyInside('main-media'), 5000, 'A reused player retained stale intent, case ' + variant);
      intentScenarios.at(-1).generationReset = true;
    }
    await browser.send('Page.navigate', { url: 'http://127.0.0.1:' + port + '/custom-audio' }, tab);
    await waitFor(() => butterflyInside('ad'), 5000, 'The audio fixture did not load the extension.');
    await waitFor(() => playerBounds('episode'), 5000, 'The custom audio source never loaded.');
    const audioControl = await playerBounds('audio-control');
    const x = (audioControl.left + audioControl.right) / 2;
    const y = (audioControl.top + audioControl.bottom) / 2;
    await browser.send('Input.dispatchMouseEvent', { type: 'mousePressed', x, y, button: 'left', clickCount: 1 }, tab);
    await browser.send('Input.dispatchMouseEvent', { type: 'mouseReleased', x, y, button: 'left', clickCount: 1 }, tab);
    await waitFor(() => butterflyInside('audio-control'), 5000, 'The butterfly did not follow the custom audio control.');
    let recycledPlayer = null, preparedBeforeClick = null, scrollHandoffs = [], shadowPlayers = [], workerDeclaration = null, workerTransfers = [];
    let serviceWorkerFixture = null, webCodecsFixture = null;
    if (playerRaceTest) {
      function findButton(...classNames) {
        return waitFor(async () => {
          const { root } = await browser.send('DOM.getDocument', { depth: -1, pierce: true }, tab);
          const nodes = [root];
          for (const node of nodes) {
            nodes.push(...(node.children || []), ...(node.shadowRoots || []));
            const classes = node.attributes?.[node.attributes.indexOf('class') + 1]?.split(' ') || [];
            if (node.nodeName === 'BUTTON' && classNames.some(name => classes.includes(name))) return node;
          }
        }, 5000, 'Could not find fixture button: ' + classNames.join(' or '));
      }
      async function clickWith(className, before = '') {
        const target = await findButton(className);
        const { object } = await browser.send('DOM.resolveNode', { nodeId: target.nodeId }, tab);
        const result = await browser.send('Runtime.callFunctionOn', {
          objectId: object.objectId, functionDeclaration: `function () { ${before}; this.click(); }`, userGesture: true
        }, tab);
        assert.ok(!result.exceptionDetails, JSON.stringify(result.exceptionDetails));
      }
      async function clickButton(className) {
        let last = null;
        const { x, y } = await waitFor(async () => {
          const target = await findButton(className);
          try {
            const { model } = await browser.send('DOM.getBoxModel', { nodeId: target.nodeId }, tab);
            const x = (model.border[0] + model.border[4]) / 2, y = (model.border[1] + model.border[5]) / 2;
            const stable = last && Math.abs(last.x-x)<0.5 && Math.abs(last.y-y)<0.5;
            last={x,y};
            return x > 0 && y > 0 && stable ? { x, y } : null;
          } catch { return null; }
        }, 2500, 'No visible button bounds for ' + className);
        await browser.send('Input.dispatchMouseEvent', { type: 'mouseMoved', x, y }, tab);
        await browser.send('Input.dispatchMouseEvent', { type: 'mousePressed', x, y, button: 'left', clickCount: 1 }, tab);
        await browser.send('Input.dispatchMouseEvent', { type: 'mouseReleased', x, y, button: 'left', clickCount: 1 }, tab);
      }
      // Actual MediaSourceHandle transferred from a dedicated worker. Only the
      // native replies are simulated; no external manifest is contacted.
      await evaluate('Isolate worker declaration lookup', `(() => {
        globalThis.__workerMedia = { checks: [], submits: [] };
        globalThis.__beforeWorkerRequest = nativeRequest;
        nativeRequest = async (...args) => {
          const message = args[0];
          if (message.type === 'hello') return {ok:true,data:{siteRules:{neverCaptureHosts:[]}}};
          if (message.type === 'media-options' && message.url.endsWith('/worker-mse'))
            return { ok:false, code:'no-media' };
          if (message.type === 'media-source-options' && message.url.endsWith('/worker-mse')) {
            __workerMedia.checks.push({ url:message.candidates[0].url, signed:!!message.authorized });
            return { ok:true, data:{ mediaSession:crypto.randomUUID().replaceAll('-',''),
              choices:[{index:0,label:'Original quality',container:'MP4'}] } };
          }
          if (message.type === 'media-select') {
            __workerMedia.submits.push(message.mediaSession);
            return {ok:true,results:[{status:'queued'}]};
          }
          return __beforeWorkerRequest(...args);
        };
      })()`);
      await browser.send('Page.navigate', {url:'http://127.0.0.1:' + port + '/worker-mse'}, tab);
      const handle = await waitFor(async () => {
        const {result} = await browser.send('Runtime.evaluate', {expression:`(() => {
          if (window.workerFixture?.error) return {error:workerFixture.error};
          const v=document.querySelector('video');
          if (!v || v.readyState<1 || !v.srcObject) return null;
          v.dispatchEvent(new Event('vesper-youtube-identity-request',{bubbles:true}));
          v.removeAttribute('data-vesper-media-provenance');
          v.dispatchEvent(new Event('vesper-media-provenance-request',{bubbles:true}));
          return {kind:v.srcObject.constructor.name, declaration:v.getAttribute('data-vesper-player-manifest'),
            witness: v.getAttribute('data-vesper-media-provenance')};
        })()`,returnByValue:true},tab);
        return result.value;
      },10000,'Dedicated worker media failed to load.');
      assert.equal(handle.kind,'MediaSourceHandle',JSON.stringify(handle));
      assert.equal(handle.declaration,'https://fixture.invalid/first.mpd');
      assert.equal(handle.witness,null,'Worker data must not be represented as exact window provenance.');
      await waitFor(() => flyShown(),5000,'Worker-backed player lost the butterfly.');
      await clickButton('fly');
      await findButton('opt');
      assert.deepEqual(await evaluate('No unconfirmed manifest request','__workerMedia.checks'),[]);
      await clickButton('opt');
      try { await findButton('primary'); } catch (error) {
        const {root} = await browser.send('DOM.getDocument', {depth:-1,pierce:true}, tab);
        const nodes=[root]; for(const node of nodes) nodes.push(...(node.children||[]),...(node.shadowRoots||[]));
        console.error('worker picker state',JSON.stringify({checks:await evaluate('Worker checks','__workerMedia.checks'), text:nodes.filter(n=>n.nodeName==='#text').map(n=>n.nodeValue).filter(t=>t && t.length<250 && t.trim()).slice(-80)}));
        throw error;
      }
      assert.deepEqual(await evaluate('Confirmed manifest request','__workerMedia.checks'),
        [{url:'https://fixture.invalid/first.mpd',signed:false}]);
      await clickWith('primary', "this.ownerDocument.querySelector('video').fixtureLibrary.manifestUrl='https://fixture.invalid/second.mpd'");
      await delay(250);
      assert.deepEqual(await evaluate('Changed declaration did not submit','__workerMedia.submits'),[]);
      await waitFor(() => flyShown(),5000,'Worker player did not recover after the declaration changed.');
      await clickButton('fly');
      await findButton('opt');
      await clickButton('opt');
      await findButton('primary');
      assert.deepEqual(await evaluate('Fresh declaration checked','__workerMedia.checks'),
        [{url:'https://fixture.invalid/first.mpd',signed:false},{url:'https://fixture.invalid/second.mpd',signed:false}]);
      await clickButton('primary');
      await waitFor(async () => (await evaluate('Read worker submission','__workerMedia.submits.length'))===1,
        5000,'Confirmed current declaration could not submit.');
      // Same real worker-backed playback, but without a usable declaration.
      // Its fragment request is not a complete resource and must not be
      // substituted with an arbitrary nearby file.
      await browser.send('Page.navigate',{url:'http://127.0.0.1:'+port+'/worker-mse'},tab);
      await waitFor(async()=>{
        const {result}=await browser.send('Runtime.evaluate',{expression:"(()=>{const v=document.querySelector('video');if(!v||v.readyState<1||!v.srcObject)return false;delete v.fixtureLibrary;return true})()",returnByValue:true},tab);
        return result.value;
      },10000,'Opaque worker fixture did not load.');
      await waitFor(()=>flyShown(),5000,'Opaque worker lost the butterfly.');
      await clickButton('fly');
      await delay(350);
      assert.deepEqual(await evaluate('No opaque worker candidate verified','__workerMedia.checks'),
        [{url:'https://fixture.invalid/first.mpd',signed:false},{url:'https://fixture.invalid/second.mpd',signed:false}]);
      assert.equal(await evaluate('No opaque worker submission','__workerMedia.submits.length'),1);
      workerDeclaration = {realHandle:true, noUnconfirmedProbe:true, staleSubmissions:0, currentSubmissions:1,opaqueFragmentAbstained:true};
      await evaluate('Restore native fixture routing','nativeRequest = __beforeWorkerRequest');
      // Real worker-owned fetch, with a transferable or structured-cloned buffer
      // appended to a window SourceBuffer. The retained bytes may be playable,
      // but a window hook cannot claim the worker's network response identity.
      for (const mode of ['classic','module','blob','copied']) {
        await browser.send('Page.navigate',{url:'http://127.0.0.1:'+port+'/worker-transfer?mode='+mode},tab);
        const witness = await waitFor(async()=>{
          const {result}=await browser.send('Runtime.evaluate',{expression:`(()=>{
            if(window.transferFixture?.error)return {error:transferFixture.error};
            const v=document.querySelector('video');
            if(!window.transferFixture?.ready||!v||v.readyState<1)return null;
            v.removeAttribute('data-vesper-media-provenance');
            v.dispatchEvent(new Event('vesper-media-provenance-request',{bubbles:true}));
            return JSON.parse(v.getAttribute('data-vesper-media-provenance')||'null');
          })()`,returnByValue:true},tab);
          return result.value;
        },10000,'Worker transfer playback failed: '+mode);
        assert.ok(!witness.error,JSON.stringify(witness));
        assert.equal(witness.kind,'mse');
        assert.deepEqual(witness.paths,[],'Worker-only fetch invented a network identity: '+mode);
        assert.ok(witness.tracks.some(t=>t.retainedBytes>0&&t.hasInit),JSON.stringify(witness));
        workerTransfers.push({mode,networkIdentity:false,retainedTracks:witness.tracks.length,
          complete:witness.tracks.every(t=>t.bufferedComplete)});
      }

      await evaluate('Observe service worker picker requests', `(() => {
        globalThis.__swPicker = [];
        const request = nativeRequest;
        nativeRequest = async (...args) => args[0]?.type === 'hello'
          ? {ok:true,data:{siteRules:{neverCaptureHosts:[]}}} : request(...args);
        const previous = playerOptions;
        playerOptions = async (...args) => {
          const result = await previous(...args);
          if (args[0]?.playerPageUrl?.includes('/sw-fixture/page'))
            __swPicker.push({mediated:args[0].serviceWorkerPlayback===true,prefetch:args[0].prefetch===true,code:result.code});
          return result;
        };
      })()`);
      await browser.send('Page.navigate',{url:'http://127.0.0.1:'+port+'/sw-fixture/page'},tab);
      const swWitness=await waitFor(async()=>{
        const {result}=await browser.send('Runtime.evaluate',{expression:`(()=>{
          if(window.swFixture?.error)return {error:swFixture.error};
          const v=document.querySelector('video');
          if(!window.swFixture?.ready||!v||v.readyState<1)return null;
          v.removeAttribute('data-vesper-media-provenance');
          v.dispatchEvent(new Event('vesper-media-provenance-request',{bubbles:true}));
          return JSON.parse(v.getAttribute('data-vesper-media-provenance')||'null');
        })()`,returnByValue:true},tab);
        return result.value;
      },10000,'Service worker playback failed.');
      assert.ok(!swWitness.error,JSON.stringify(swWitness));
      assert.ok(swWitness.tracks.every(t=>t.bufferedComplete),'Expected complete retained service-worker playback');
      await waitFor(()=>flyShown(),5000,'Service worker playback lost the butterfly.');
      await clickButton('fly');
      await waitFor(async()=> (await evaluate('Service-worker selection evidence','__swPicker')).some(x=>x.mediated&&!x.prefetch&&x.code==='no-reusable-source'),5000,'Service worker playback was not guarded.');
      const evicted=await browser.send('Runtime.evaluate',{expression:`(async()=>{
        const v=document.querySelector('video');
        await new Promise(resolve=>{swTrack.addEventListener('updateend',resolve,{once:true});swTrack.remove(0,0.5)});
        v.removeAttribute('data-vesper-media-provenance');
        v.dispatchEvent(new Event('vesper-media-provenance-request',{bubbles:true}));
        return JSON.parse(v.getAttribute('data-vesper-media-provenance')||'null').tracks.every(t=>!t.bufferedComplete);
      })()`,awaitPromise:true,returnByValue:true},tab);
      assert.equal(evicted.result.value,true);
      serviceWorkerFixture={retainedComplete:true,originReplayRefused:true,evictionInvalidated:true};
      await browser.send('Page.navigate',{url:'http://127.0.0.1:'+port+'/webcodecs-fixture'},tab);
      const codec=await waitFor(async()=>{
        const {result}=await browser.send('Runtime.evaluate',{expression:'window.codecFixture?.ready||window.codecFixture?.error ? window.codecFixture : null',returnByValue:true},tab);
        return result.value;
      },10000,'WebCodecs playback failed.');
      assert.equal(codec.error,null);
      assert.equal(codec.frames,3);
      assert.ok(!await flyShown(),'Canvas-only WebCodecs must not invent a media player');
      webCodecsFixture={decodedFrames:codec.frames,unsupportedCanvasAbstention:true};

      await evaluate('Observe native verification for the prefetch fixture', `(() => {
        globalThis.__warmRequests = [];
        const request = nativeRequest;
        const options = playerOptions;
        playerOptions = async (...args) => {
          if (!args[0].prefetch) globalThis.__foregroundOpened = true;
          return options(...args);
        };
        nativeRequest = async (...args) => {
          if (args[0]?.type !== 'media-source-options' || !args[0].url.endsWith('/mse-prefetch')) return request(...args);
          __warmRequests.push(args[0].candidates[0].url);
          await new Promise(resolve => { globalThis.__finishPrefetch = resolve; });
          return { ok: true, data: { playbackMatches: 1, mediaSession: crypto.randomUUID().replaceAll('-', ''),
            choices: [{ index: 0, label: 'Original quality', container: 'MP4' }] } };
        };
      })()`);
      await browser.send('Page.navigate', { url: 'http://127.0.0.1:' + port + '/mse-prefetch' }, tab);
      await waitFor(async () => (await evaluate('Check early verification', '__warmRequests.length')) === 1,
        7000, 'The active MSE player did not prepare the witnessed stream before opening the picker.');
      await waitFor(() => flyShown(), 3000, 'The MediaSource fly was missing during prefetch.');
      await clickButton('fly');
      await waitFor(() => evaluate('Wait for the click to reach the worker', 'globalThis.__foregroundOpened'), 3000,
        'The foreground click did not reach the worker while prefetch was pending.');
      await evaluate('Release the source verification', '__finishPrefetch()');
      try { await findButton('primary', 'opt'); }
      catch (error) {
        const { root } = await browser.send('DOM.getDocument', { depth: -1, pierce: true }, tab);
        const nodes = [root];
        for (const node of nodes) nodes.push(...(node.children || []), ...(node.shadowRoots || []));
        const messages = nodes.filter(node => node.nodeName === '#text' && /VESPER|media|format|download|stream/i.test(node.nodeValue))
          .map(node => node.nodeValue).filter(value => value.length <= 200);
        const requests = await evaluate('Check prefetch requests after opening the picker', '__warmRequests');
        throw new Error(error.message + ' ' + JSON.stringify({ messages, requests }));
      }
      assert.deepEqual(await evaluate('Check verification was reused', '__warmRequests'),
        ['http://127.0.0.1:' + port + '/asset-100001/playlist.m3u8']);
      preparedBeforeClick = true;

      await evaluate('Stub only the picker lookup and native enqueue', `(() => {
        globalThis.__recycled = { lookedUp: [], submitted: [] };
        playerOptions = async message => {
          if (message.prefetch) return { ok: true, data: { prefetchSkipped: true } };
          const token = crypto.randomUUID().replaceAll('-', '');
          __recycled.lookedUp.push({ page: new URL(message.pageUrl).pathname, token, refresh:!!message.refresh });
          if (__recycled.failNext) { __recycled.failNext=false; return {ok:false,code:'host-error'}; }
          // This stub replaces playerOptions, including its production provenance binding.
          return withFormatEvidence({ ok: true, data: { mediaSession: token, title: 'Reused player',
            choices: [{ index: 0, label: 'Original quality', detail: 'Fixture', container: 'WEBM' }] } },
            {kind:'page', signed:false});
        };
        const originalRequest = nativeRequest;
        nativeRequest = async (...args) => {
          if (args[0]?.type !== 'media-select') return originalRequest(...args);
          __recycled.submitted.push(args[0].mediaSession);
          return { ok: true, results: [{ status: 'queued' }] };
        };
        return true;
      })()`);
      await browser.send('Page.navigate', { url: 'http://127.0.0.1:' + port + '/recycled-player' }, tab);
      await waitFor(() => flyShown(), 5000, 'Recycled player did not get a butterfly.');
      const identity = () => browser.send('Runtime.evaluate', {
        expression: '[location.href, document.querySelector("video").currentSrc]', returnByValue: true
      }, tab).then(reply => reply.result.value);
      const beforeRecycle = await identity();
      assert.ok(beforeRecycle[1].endsWith('/player.webm'));
      await clickWith('fly');
      await clickWith('primary', "this.ownerDocument.getElementById('card').dataset.permalink = '/posts/second'");
      await delay(250);
      assert.deepEqual(await identity(), beforeRecycle);
      const stale = await evaluate('Check stale submission', '__recycled');
      assert.equal(stale.lookedUp[0]?.page, '/posts/first');
      assert.equal(stale.submitted.length, 0);
      await waitFor(() => flyShown(), 5000, 'Butterfly did not recover after the post changed.');
      await clickWith('fly');
      await clickWith('primary');
      const fresh = await waitFor(async () => {
        const status = await evaluate('Read positive control', '__recycled');
        return status.submitted.length ? status : null;
      }, 5000, 'The current picker could not submit.');
      assert.equal(fresh.lookedUp[1]?.page, '/posts/second');
      assert.deepEqual(fresh.submitted, [fresh.lookedUp[1].token]);
      const arrowPages = [];
      for (const [direction, path] of [['previous', '/posts/first'], ['next', '/posts/second'], ['previous', '/posts/first']]) {
        await clickButton(direction + '-post');
        await waitFor(() => flyShown(), 1500, 'Butterfly did not follow the ' + direction + ' post.');
        await clickButton('fly');
        const observed = await waitFor(async () => {
          const { lookedUp } = await evaluate('Check the post opened by the arrow', '__recycled');
          return lookedUp.length > arrowPages.length + 2 ? lookedUp.at(-1).page : null;
        }, 3000, 'The arrow left the picker unavailable.');
        assert.equal(observed, path);
        assert.equal((await identity())[1], beforeRecycle[1]);
        arrowPages.push(observed);
      }
      await findButton('primary');
      await clickWith('fly');
      const beforeRetry = await evaluate('Arm one transient failure', '(__recycled.failNext=true,__recycled.lookedUp.length)');
      await clickWith('fly');
      const recovered = await waitFor(async () => {
        const state=await evaluate('Read automatic recovery', '__recycled');
        return state.lookedUp.length>=beforeRetry+2?state:null;
      },5000,'A transient picker failure required another click.');
      await findButton('primary');
      assert.equal(recovered.lookedUp.length,beforeRetry+2);
      assert.equal(recovered.lookedUp.at(-1).refresh,true);
      assert.equal(recovered.lookedUp.at(-1).page,recovered.lookedUp.at(-2).page);
      assert.equal(recovered.submitted.length,1);
      recycledPlayer = { unchangedDocumentUrl: true, unchangedCurrentSrc: true, staleSubmissions: 0, currentSubmissions: 1, arrowPages, automaticRetry:true };

      await browser.send('Page.navigate', { url: 'http://127.0.0.1:' + port + '/scroll-feed' }, tab);
      await waitFor(() => playerBounds('post-1'), 3000, 'The scroll feed did not load.');
      for (const post of [1, 33, 65, 33, 1, 65]) {
        const started = Date.now();
        await browser.send('Runtime.evaluate', {
          expression: `document.getElementById('post-${post}').scrollIntoView({block:'start'})`
        }, tab);
        await waitFor(async () => {
          const player = await playerBounds('post-' + post);
          const fly = await findButterfly();
          if (!player || !fly?.shown) return false;
          try {
            const { model } = await browser.send('DOM.getBoxModel', { nodeId: fly.nodeId }, tab);
            const x = (model.border[0] + model.border[4]) / 2, y = (model.border[1] + model.border[5]) / 2;
            return Math.abs(x - (player.right - 32)) < 56 && Math.abs(y - player.top) < 64;
          } catch { return false; }
        }, 1500, 'Butterfly did not follow the visible post after scrolling to ' + post);
        scrollHandoffs.push({ post, elapsedMs: Date.now() - started });
      }
      // The no-media gap must retire the companion, not leave a floating control.
      await browser.send('Runtime.evaluate', { expression: `document.querySelectorAll('video').forEach(v=>v.remove())` }, tab);
      await waitFor(async()=>!(await findButterfly()),3000,'Butterfly persisted after player removal.');
      await browser.send('Runtime.evaluate', { expression: `(() => {
        const post=document.createElement('video');post.id='replacement';post.width=480;post.height=360;
        post.src='/player.webm?replacement';post.muted=true;post.autoplay=true;post.controls=true;
        const feed=document.getElementById('feed');feed.replaceChildren(post);feed.scrollTop=0;
      })()` }, tab);
      await waitFor(async()=>{const fly=await findButterfly();return fly?.shown&&!fly.resting;},3000,'Butterfly did not recover on a replacement player.');
      await clickButton('fly');
      await findButton('primary');
      scrollHandoffs.push({noMediaHostRemoved:true,replacementRecovered:true});


      for (const kind of ['declarative-open', 'declarative-closed', 'dynamic-open', 'dynamic-closed']) {
        await browser.send('Page.navigate', { url: 'http://127.0.0.1:' + port + '/shadow-player?' + kind }, tab);
        if (kind.startsWith('dynamic')) {
          await waitFor(async () => (await browser.send('Runtime.evaluate',
            { expression: 'typeof addPlayer === "function"', returnByValue: true }, tab)).result.value, 2000, 'Shadow fixture did not load.');
          await browser.send('Runtime.evaluate', { expression: 'addPlayer()' }, tab);
        }
        await waitFor(() => flyShown(), 2000, 'Butterfly did not attach inside the ' + kind + ' shadow tree.');
        await clickButton('fly');
        await findButton('primary');
        shadowPlayers.push(kind);
      }
    }
    const finalObservations = await evaluate('Read final Chrome events', 'globalThis.__ownershipSmoke');
    process.stdout.write(JSON.stringify({
      ok: true,
      browser: 'Chrome for Testing (isolated headless profile)',
      createdBytes: finalObservations.created[0].bytesReceived,
      changedEvents: finalObservations.changed.length,
      completedBytes: saved.length,
      keptInChrome: true,
      pageMadeKeptInChrome: true,
      pausedContextPicker: true,
      toggleLabelsNonSelectable: true,
      preparedBeforeClick,
      fullscreenButterfly: true,
      nativeFullscreenShortcut: true,
      customAudioButterfly: true,
      intentScenarios,
      msePlayerAssociation: { players: mse.length, transports: ['fetch','xhr'], isolated: true, queriesRemoved: true },
      workerDeclaration,
      workerTransfers, serviceWorkerFixture, webCodecsFixture,
      nativeMessagingInvoked: finalObservations.nativeCalls > 0,
      nativeCapture, captureRace, managedDownloads, recycledPlayer, scrollHandoffs, shadowPlayers
    }) + '\n');
  }
  finally {
    if (browser) {
      try { await browser.send('Browser.close'); } catch {}
      browser.close();
    }
    if (chrome && chrome.exitCode === null) {
      chrome.kill();
      if (process.platform === 'win32') {
        // A private Chrome profile has its own process tree; leave the user's Chrome alone.
        try {
          const { execFileSync } = await import('node:child_process');
          execFileSync('taskkill', ['/PID', String(chrome.pid), '/T', '/F'], { stdio: 'ignore' });
        } catch {}
      }
    }
    await new Promise(resolve => server.close(resolve));
    await rm(profile, { recursive: true, force: true, maxRetries: 8, retryDelay: 250 });
  }
}

if (!chromeExe) {
  process.stderr.write('This opt-in test needs CHROME_PATH pointing to Chrome for Testing or Chromium. It loads the unpacked extension through CDP Extensions.loadUnpacked in a fresh profile. No browser was started.\n');
  process.exitCode = 2;
} else {
  await main();
}
