// Linux-only, opt-in Chrome native-messaging fault fixture; not installed-product qualification.
// CHROME_BIN=/path/to/chrome CHROME_NO_SANDBOX=1 node tests/extension/chrome-body-disconnect-lab.mjs
// Uses a disposable HOME/profile and a fixture native host, never the user's registration or downloads.
import assert from 'node:assert/strict';
import { createServer } from 'node:http';
import { createHash } from 'node:crypto';
import { mkdtemp, mkdir, writeFile, readFile, copyFile, rm } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { spawn } from 'node:child_process';
import { once } from 'node:events';
import { setTimeout as sleep } from 'node:timers/promises';

assert.equal(process.platform, 'linux', 'This fixture uses isolated Linux native-host discovery; it does not edit the Windows registry.');
assert(process.env.CHROME_BIN, 'Set CHROME_BIN to Chrome for Testing.');
const temp = await mkdtemp(join(tmpdir(), 'vesper-native-disconnect-'));
const config = join(temp, 'config'), profile = join(temp, 'profile'), extension = join(temp, 'extension');
const bytes = Buffer.alloc(512 * 1024 + 103, 91);
const expectedHash = createHash('sha256').update(bytes).digest('hex');
const counts = { body: 0, range: 0, bodyClosed: 0, rangeClosed: 0 };
const server = createServer((request, response) => {
  const path = request.url;
  if (path === '/body') {
    counts.body++;
    response.writeHead(200, { 'Content-Type': 'video/mp4', 'Content-Length': 8192 });
    response.write(Buffer.alloc(32, 7));
    response.on('close', () => counts.bodyClosed++);
  } else if (path === '/range') {
    counts.range++;
    if (request.headers.range) {
      assert.equal(request.headers.range, 'bytes=32-');
      response.on('close', () => counts.rangeClosed++);
    } else {
      response.writeHead(206, { 'Content-Type': 'video/mp4', 'Content-Length': 32,
        'Content-Range': 'bytes 0-31/64', ETag: '"fixture"' });
      response.end(Buffer.alloc(32, 7));
    }
  } else if (path === '/complete') {
    response.writeHead(200, { 'Content-Type': 'video/mp4', 'Content-Length': bytes.length });
    response.end(bytes);
  } else { response.writeHead(404); response.end(); }
});
let child, browser, worker;
const results = [];
async function until(action, label, timeout = 10000) {
  const end = Date.now() + timeout;
  while (Date.now() < end) { const result = await action(); if (result) return result; await sleep(50); }
  throw new Error(`Timed out: ${label}`);
}
async function connect(address) {
  const socket = new WebSocket(address), pending = new Map();
  let serial = 0;
  socket.addEventListener('message', event => {
    const message = JSON.parse(event.data), call = pending.get(message.id);
    if (!call) return;
    pending.delete(message.id); clearTimeout(call.timer);
    if (message.error) call.reject(new Error(JSON.stringify(message.error))); else call.resolve(message.result);
  });
  await once(socket, 'open');
  return { socket, send(method, params = {}) {
    return new Promise((resolve, reject) => {
      const id = ++serial;
      const timer = setTimeout(() => { pending.delete(id); reject(new Error(`CDP timeout: ${method}`)); }, 8000);
      pending.set(id, { resolve, reject, timer });
      socket.send(JSON.stringify({ id, method, params }));
    });
  } };
}
try {
  server.listen(0, '127.0.0.1'); await once(server, 'listening');
  const origin = `http://127.0.0.1:${server.address().port}`;
  await mkdir(extension, { recursive: true });
  await copyFile(new URL('../../extension/browser-body.js', import.meta.url), join(extension, 'browser-body.js'));
  await writeFile(join(extension, 'manifest.json'), JSON.stringify({ manifest_version: 3,
    name: 'VESPER native disconnect fixture', version: '1.0', permissions: ['nativeMessaging'],
    host_permissions: ['http://127.0.0.1/*'], background: { service_worker: 'worker.js' } }));
  await writeFile(join(extension, 'worker.js'), `importScripts('browser-body.js');
    globalThis.runFixture = async mode => {
      const controller = new AbortController();
      const path = mode === 'range' ? '/range' : ['complete','finish'].includes(mode) ? '/complete' : '/body';
      let request = 0, timer, nativeReplies = 0; const nativeErrors = [];
      const start = performance.now();
      try {
        const data = await VesperBrowserBody.streamFromWorker({
          proof: { url: ${JSON.stringify(origin)} + path, mime: 'video/mp4', credentials: 'omit',
            ...(mode === 'range' ? { etag: '\\"fixture\\"', length: 64 } : {}) },
          title: 'Fixture', origin: ${JSON.stringify(origin)}, nativeHost: 'org.vesper.disconnect_fixture',
          transferId: mode, makeId: () => 'fixture-' + (++request), signal: controller.signal, onProgress() {},
          connectNative: name => {
            const port = chrome.runtime.connectNative(name);
            port.onMessage.addListener(() => nativeReplies++);
            port.onDisconnect.addListener(() => { if (chrome.runtime.lastError) nativeErrors.push(chrome.runtime.lastError.message); });
            if (mode === 'cancel') timer = setTimeout(() => controller.abort(), 100);
            return port;
          }
        });
        return { mode, accepted: data.accepted, offset: data.offset, sha256: data.sha256, nativeReplies, nativeErrors, elapsedMs: performance.now() - start };
      } catch (error) { return { mode, code: error.code, message: error.message, nativeReplies, nativeErrors, elapsedMs: performance.now() - start }; }
      finally { clearTimeout(timer); }
    };`);
  const host = join(temp, 'fixture-host.cjs');
  await writeFile(host, `#!${process.execPath}
    const {createHash} = require('node:crypto');
    let buffer = Buffer.alloc(0), offset = 0; const hash = createHash('sha256');
    process.stdin.on('data', chunk => {
      buffer = Buffer.concat([buffer,chunk]);
      while (buffer.length >= 4 && buffer.length >= buffer.readUInt32LE(0) + 4) {
        const size = buffer.readUInt32LE(0), message = JSON.parse(buffer.subarray(4,size+4)); buffer = buffer.subarray(size+4);
        if (message.operation === 'begin' && ['body','range'].includes(message.transferId)) setTimeout(() => process.exit(0), 300);
        if (message.operation === 'append') {
          const bytes = Buffer.from(message.chunk, 'base64');
          if (message.offset !== offset || createHash('sha256').update(bytes).digest('hex') !== message.digest) process.exit(2);
          hash.update(bytes); offset += bytes.length;
        }
        if (message.operation === 'finish' && message.transferId === 'finish') process.exit(0);
        const data = { offset, ...(message.operation === 'begin' ? { mediaCheck: message.mediaCheck } : {}),
          ...(message.operation === 'finish' ? { accepted:true, jobId:'fixture-job', sha256:hash.digest('hex') } : {}) };
        const bytes = Buffer.from(JSON.stringify({id:message.id,ok:true,data})), header = Buffer.alloc(4);
        header.writeUInt32LE(bytes.length); process.stdout.write(Buffer.concat([header,bytes]));
      }
    });
    process.stdin.on('end', () => process.exit(0));
  `, { mode: 0o755 });
  child = spawn(process.env.CHROME_BIN, ['--headless=new', '--remote-debugging-port=0',
    '--user-data-dir='+profile, '--enable-unsafe-extension-debugging', '--no-first-run', '--no-default-browser-check',
    ...(process.env.CHROME_NO_SANDBOX === '1' ? ['--no-sandbox'] : []), 'about:blank'],
    { env: { ...process.env, HOME: temp, XDG_CONFIG_HOME: config }, stdio: 'ignore' });
  let launchError; child.on('error', error => { launchError = error; });
  const endpoint = await until(async () => {
    if (launchError) throw launchError;
    if (child.exitCode !== null) throw new Error('Chrome exited: '+child.exitCode);
    try { return (await readFile(join(profile,'DevToolsActivePort'),'utf8')).trim().split(/\r?\n/); } catch { return null; }
  }, 'Chrome startup');
  browser = await connect('ws://127.0.0.1:'+endpoint[0]+endpoint[1]);
  const loaded = await browser.send('Extensions.loadUnpacked', { path: extension });
  assert(loaded.id, 'Extension ID required');
  // On Linux, Chrome resolves user host manifests inside --user-data-dir.
  const hosts = join(profile, 'NativeMessagingHosts'); await mkdir(hosts, { recursive: true });
  await writeFile(join(hosts, 'org.vesper.disconnect_fixture.json'), JSON.stringify({
    name: 'org.vesper.disconnect_fixture', description: 'Isolated VESPER transport fixture', path: host,
    type: 'stdio', allowed_origins: ['chrome-extension://'+loaded.id+'/'] }));
  const target = await until(async () => (await (await fetch('http://127.0.0.1:'+endpoint[0]+'/json/list')).json())
    .find(target => target.type === 'service_worker' && target.url.startsWith('chrome-extension://'+loaded.id+'/')), 'extension worker');
  worker = await connect(target.webSocketDebuggerUrl);
  await until(async () => (await worker.send('Runtime.evaluate', {
    expression: 'typeof runFixture', returnByValue: true,
  })).result.value === 'function', 'fixture worker initialization');
  for (const mode of ['body', 'range', 'cancel', 'complete', 'finish']) {
    const reply = await worker.send('Runtime.evaluate', { expression: `runFixture(${JSON.stringify(mode)})`, awaitPromise: true, returnByValue: true });
    assert(!reply.exceptionDetails, JSON.stringify(reply.exceptionDetails));
    const result = reply.result.value; results.push(result);
    assert(result.nativeReplies >= 1, 'Native host did not acknowledge begin: '+JSON.stringify(result));
    if (mode === 'complete') { assert.equal(result.accepted, true); assert.equal(result.offset, bytes.length); assert.equal(result.sha256, expectedHash); }
    else assert.equal(result.code, mode === 'finish' ? 'uncertain-finish' : mode === 'cancel' ? 'cancelled' : 'host-error', JSON.stringify(result));
    assert(result.elapsedMs < 5000, JSON.stringify(result));
  }
  await until(() => counts.bodyClosed === 2 && counts.rangeClosed === 1, 'stalled network connections to close');
  assert.equal(counts.range, 2);
  console.log(JSON.stringify({ pass: true, browser: await browser.send('Browser.getVersion'),
    scope: 'Real Chrome native port with fault-injecting fixture host, not installed VESPER', results, counts }, null, 2));
} finally {
  worker?.socket.close();
  if (browser) { try { await browser.send('Browser.close'); } catch {} browser.socket.close(); }
  if (child && child.exitCode === null) { child.kill(); await Promise.race([once(child,'exit'),sleep(2000)]); }
  server.closeAllConnections(); await new Promise(resolve => server.close(resolve));
  await rm(temp, { recursive: true, force: true, maxRetries: 5, retryDelay: 100 });
}
