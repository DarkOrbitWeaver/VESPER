import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { createServer } from 'node:http';
import { webcrypto, createHash } from 'node:crypto';
import vm from 'node:vm';

const context = vm.createContext({ URL, Uint8Array, btoa, atob, crypto: webcrypto,
  setTimeout, clearTimeout, AbortController, fetch });
vm.runInContext(readFileSync(new URL('../../extension/browser-body.js', import.meta.url), 'utf8'), context);
const body = context.VesperBrowserBody;

function events() {
  const handlers = [];
  return { addListener: fn => handlers.push(fn), emit: value => handlers.forEach(fn => fn(value)) };
}

function nativePort({ holdAppend = false, dropFinish = false } = {}) {
  const messages = [], chunks = [], appended = Promise.withResolvers();
  let offset = 0, disconnected = false;
  const port = { onMessage: events(), onDisconnect: events(),
    disconnect() { disconnected = true; },
    postMessage(message) {
      if (disconnected) throw new Error('Port is disconnected');
      messages.push(message);
      if (message.operation === 'append') {
        const chunk = Buffer.from(message.chunk, 'base64');
        assert.equal(message.offset, offset);
        assert.equal(message.digest, createHash('sha256').update(chunk).digest('hex'));
        chunks.push(chunk); offset += chunk.length;
        appended.resolve();
        if (holdAppend) return;
      }
      if (message.operation === 'finish' && dropFinish) {
        peerDisconnect();
        return;
      }
      const data = { offset, ...(message.operation === 'begin' ? { mediaCheck: message.mediaCheck } : {}),
        ...(message.operation === 'finish' ? { accepted: true, jobId: 'verified-fixture-job' } : {}) };
      queueMicrotask(() => { if (!disconnected) port.onMessage.emit({ id: message.id, ok: true, data }); });
    },
  };
  function peerDisconnect() {
    if (disconnected) return;
    disconnected = true;
    port.onDisconnect.emit();
  }
  return { port, messages, chunks, appended: appended.promise, peerDisconnect };
}

async function within(promise, description, milliseconds = 2000) {
  let timer;
  try {
    return await Promise.race([promise, new Promise((_, reject) => {
      timer = setTimeout(() => reject(new Error(`Timed out: ${description}`)), milliseconds);
    })]);
  } finally { clearTimeout(timer); }
}

async function fixture(handler) {
  const server = createServer(handler);
  await new Promise((resolve, reject) => { server.once('error', reject); server.listen(0, '127.0.0.1', resolve); });
  return { url: `http://127.0.0.1:${server.address().port}/fixture.mp4`,
    async close() { server.closeAllConnections(); await new Promise(resolve => server.close(resolve)); } };
}

function transfer(url, native, controller, options = {}) {
  let id = 0;
  const { proof = {}, ...callbacks } = options;
  return body.streamFromWorker({
    proof: { url, mime: 'video/mp4', credentials: 'omit', ...proof },
    title: 'Disconnect fixture', origin: 'https://fixture.test', nativeHost: 'fixture-native',
    connectNative: () => native.port, makeId: () => `fixture-${++id}`, transferId: 'fixture-transfer',
    signal: controller.signal, onProgress() {}, ...callbacks,
  });
}

for (const abortByUser of [false, true]) {
  test(`worker copy cancels a stalled HTTP body on ${abortByUser ? 'user cancellation' : 'native disconnect'}`, async () => {
    const socketClosed = Promise.withResolvers(), reading = Promise.withResolvers();
    const server = await fixture((request, response) => {
      response.writeHead(200, { 'Content-Type': 'video/mp4', 'Content-Length': 8192 });
      response.write(Buffer.alloc(32, 7)); // Neither complete nor large enough to flush a native chunk.
      response.on('close', () => socketClosed.resolve());
    });
    const controller = new AbortController(), native = nativePort();
    let reads = 0;
    const fetcher = async (url, options) => {
      const response = await fetch(url, options);
      const getReader = response.body.getReader.bind(response.body);
      response.body.getReader = () => {
        const reader = getReader();
        return {
          read() { if (++reads >= 2) reading.resolve(); return reader.read(); },
          cancel: reason => reader.cancel(reason), releaseLock: () => reader.releaseLock(),
        };
      };
      return response;
    };
    const result = transfer(server.url, native, controller, { fetcher }).then(value => ({ value }), error => ({ error }));
    try {
      await within(reading.promise, 'reader to wait for the rest of the body');
      if (abortByUser) controller.abort(); else native.peerDisconnect();
      const outcome = await within(result, 'transfer to settle after disconnect');
      assert.equal(outcome.error?.code, abortByUser ? 'cancelled' : 'host-error');
      await within(socketClosed.promise, 'HTTP response to be cancelled');
      assert.equal(native.messages.some(message => message.operation === 'finish'), false);
      assert.equal(native.chunks.length, 0);
    } finally { controller.abort(); await server.close(); await result; }
  });
}

test('native disconnect aborts a pending HTTP request for the next verified range', async () => {
  const nextRequested = Promise.withResolvers(), nextClosed = Promise.withResolvers();
  let requests = 0;
  const server = await fixture((request, response) => {
    requests++;
    if (requests === 1) {
      response.writeHead(206, { 'Content-Type': 'video/mp4', 'Content-Length': 32,
        'Content-Range': 'bytes 0-31/64', ETag: '"range-fixture"' });
      response.end(Buffer.alloc(32, 7));
    } else {
      assert.equal(request.headers.range, 'bytes=32-');
      nextRequested.resolve();
      response.on('close', () => nextClosed.resolve());
      // Keep the next response's headers pending until cancellation.
    }
  });
  const controller = new AbortController(), native = nativePort();
  const result = transfer(server.url, native, controller, { proof: { etag: '"range-fixture"', length: 64 } })
    .then(value => ({ value }), error => ({ error }));
  try {
    await within(nextRequested.promise, 'second range request');
    native.peerDisconnect();
    const outcome = await within(result, 'pending range fetch to be aborted');
    assert.equal(outcome.error?.code, 'host-error');
    await within(nextClosed.promise, 'second range connection to close');
    assert.equal(requests, 2);
    assert.equal(native.messages.some(message => message.operation === 'finish'), false);
  } finally { controller.abort(); await server.close(); await result; }
});

for (const mode of ['complete', 'append-disconnect', 'finish-disconnect']) {
  test(`worker transfer preserves byte and receipt semantics: ${mode}`, async () => {
    const bytes = Buffer.alloc(body.CHUNK + 103, 91);
    const server = await fixture((request, response) => {
      response.writeHead(200, { 'Content-Type': 'video/mp4', 'Content-Length': bytes.length });
      response.end(bytes);
    });
    const controller = new AbortController();
    const native = nativePort({ holdAppend: mode === 'append-disconnect', dropFinish: mode === 'finish-disconnect' });
    const result = transfer(server.url, native, controller).then(value => ({ value }), error => ({ error }));
    try {
      if (mode === 'append-disconnect') {
        await within(native.appended, 'first native append');
        native.peerDisconnect();
      }
      const outcome = await within(result, 'transfer result');
      if (mode === 'complete') {
        assert.equal(outcome.value?.accepted, true);
        assert.equal(outcome.value.offset, bytes.length);
        assert.deepEqual(Buffer.concat(native.chunks), bytes);
        assert.equal(native.messages.filter(message => message.operation === 'finish').length, 1);
      } else {
        assert.equal(outcome.error?.code, mode === 'finish-disconnect' ? 'uncertain-finish' : 'host-error');
        assert.equal(native.messages.filter(message => message.operation === 'finish').length, mode === 'finish-disconnect' ? 1 : 0);
      }
    } finally { controller.abort(); await server.close(); await result; }
  });
}
