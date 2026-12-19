// Runs the real background.js with a mocked Chrome API. Run: node --test tests/extension/background.test.mjs
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import vm from 'node:vm';
import { webcrypto } from 'node:crypto';

const isBrowserSubmission = message => ['browser-capture', 'browser-submit'].includes(message.type);

function load(nativeReplies = {}, { download, downloadHistory = [], signInPermission = false, prefs = {}, activity = false, sessionData = {},
  failDownloadSearch = false, failDownloadCancel = false, failDownloadResume = false, deferDownloadCancel = false,
  localData = {}, syncData = { ...prefs }, cookies = [{ name: 'session', value: 'test-value', path: '/' }],
  preflightReady = false, preflightDelay = 0, playerPicker = false, currentProbe, helperProofs, earlyFetch, diagnosticBuild, uuidSeed = 0, filenameGate = false, currentTab } = {}) {
  const listeners = [];
  const event = { addListener: (fn) => listeners.push(fn) };
  const storage = (data = {}) => {
    return {
      get: async key => {
        if (key === null) return structuredClone(data);
        const keys = Array.isArray(key) ? key : typeof key === 'string' ? [key] : Object.keys(key);
        const result = typeof key === 'object' && !Array.isArray(key) ? { ...key } : {};
        for (const name of keys) if (Object.hasOwn(data, name)) result[name] = data[name];
        return structuredClone(result);
      },
      set: async values => Object.assign(data, structuredClone(values)),
      remove: async key => { for (const name of Array.isArray(key) ? key : [key]) delete data[name]; }
    };
  };
  let onMessage, onCreated, onChanged, onFilename, onHeaders, onRedirect, onMedia, onAlarm, onContextClicked, onInstalled;
  const storageListeners = new Set();
  const storageChanged = (changes, area) => Promise.all([...storageListeners].map(listener => listener(changes, area)));
  const redirectListeners = [];
  const sent = [];
  const policyRequests = [];
  const preflights = [];
  const actions = [];
  const cookieLookups = [];
  const badges = [];
  const contextMenuItems = [];
  const tabMessages = [];
  const alarms = new Map();
  const ports = [];
  const timers = new Set();
  const timerDelays = [];
  const manifestWatchers = new Map();
  const redirectWatchers = new Map();
  let finishDownloadCancel;
  let digestCalls = 0;
  let deferredDigestCall = 0;
  let finishDigest;
  const testSetTimeout = (callback, delay, ...args) => {
    timerDelays.push(delay);
    let timer;
    timer = setTimeout(() => { timers.delete(timer); callback(...args); }, delay);
    timers.add(timer);
    return timer;
  };
  const testClearTimeout = timer => { timers.delete(timer); clearTimeout(timer); };
  // Sign-in fixtures model a user who also approved the test site's exact host.
  const localSeed = { ...(prefs.useSignIn ? { signInHosts: ['example.com'] } : {}), ...localData };
  const local = storage(localSeed);
  const saveLocal = local.set;
  local.set = async values => {
    const changes = {};
    for (const [key, value] of Object.entries(values))
      changes[key] = { oldValue: (await local.get(key))[key], newValue: structuredClone(value) };
    await saveLocal(values);
    await storageChanged(changes, 'local');
  };
  if (download && !downloadHistory.some(item => item.id === download.id)) downloadHistory.push(download);
  const chrome = {
    runtime: {
      id: 'vesper-test',
      ...(diagnosticBuild ? { getManifest: () => ({ version_name: diagnosticBuild }) } : {}),
      onMessage: { addListener: fn => { onMessage = fn; } }, onInstalled: { addListener: fn => { onInstalled = fn; } }, onStartup: event, lastError: undefined,
      sendNativeMessage: (host, message, cb) => {
        if (message.type === 'capture-preflight') {
          preflights.push(message);
          const respond = () => cb({ ok: true, data: { ready: preflightReady, siteRules: { neverCaptureHosts: [] },
            ...(helperProofs ? { proofs: helperProofs } : {}) } });
          if (preflightDelay) testSetTimeout(respond, preflightDelay); else respond();
          return;
        }
        if (message.type === 'hello') policyRequests.push(message);
        else {
          actions.push('native');
          sent.push(message);
        }
        const reply = Object.hasOwn(nativeReplies, message.type) ? nativeReplies[message.type]
          : message.type === 'browser-capture' ? nativeReplies['browser-submit']
          : message.type === 'hello' ? { ok: true, data: { siteRules: { neverCaptureHosts: [] } } } : undefined;
        const response = typeof reply === 'function' ? reply(message) : reply;
        const fallback = { ok: false, code: 'host-error', message: 'no reply' };
        if (response && typeof response.then === 'function') response.then(value => cb(value ?? fallback), () => cb(fallback));
        else cb(response ?? fallback);
      }
    },
    webRequest: {
      onBeforeRequest: { addListener: () => {} },
      onResponseStarted: {
        addListener: (fn, filter) => {
          if (filter?.tabId !== undefined) manifestWatchers.set(filter.tabId, fn);
          else onMedia = fn;
        },
        removeListener: fn => {
          for (const [tab, listener] of manifestWatchers) if (fn === listener) manifestWatchers.delete(tab);
        }
      },
      onHeadersReceived: { addListener: fn => { onHeaders = fn; } },
      onBeforeRedirect: {
        addListener: (fn, filter) => {
          if (filter?.tabId !== undefined) redirectWatchers.set(filter.tabId, fn);
          else redirectListeners.push(fn);
          onRedirect = details => { for (const listener of redirectListeners) listener(details); };
        },
        removeListener: fn => {
          for (const [tab, listener] of redirectWatchers) if (listener === fn) redirectWatchers.delete(tab);
        }
      }
    },
    tabs: {
      onUpdated: event, onRemoved: event, query: async () => [],
      get: async id => currentTab?.(id),
      sendMessage: async (tabId, message, options) => {
        tabMessages.push({ tabId, message, options });
        if (message.type === 'vesper-probe-current' && currentProbe) return {ok:currentProbe(message,options)};
        if (message.type === 'vesper-open-picker') return playerPicker ? { ok: true } : { ok: false, code: 'no-player' };
        throw new Error('No receiver');
      }
    },
    contextMenus: {
      create: item => contextMenuItems.push(item),
      remove: async id => { const index = contextMenuItems.findIndex(item => item.id === id); if (index >= 0) contextMenuItems.splice(index, 1); },
      removeAll: async () => { contextMenuItems.length = 0; }, onClicked: { addListener: fn => { onContextClicked = fn; } }
    },
    alarms: {
      get: async name => alarms.get(name),
      create: async (name, details) => alarms.set(name, details),
      onAlarm: { addListener: fn => { onAlarm = fn; } }
    },
    downloads: {
      onCreated: { addListener: fn => { onCreated = fn; } },
      onChanged: { addListener: fn => { onChanged = fn; } },
      ...(filenameGate ? {onDeterminingFilename: { addListener: fn => { onFilename = fn; } }} : {}),
      search: async ({ id, state, startedAfter, startedBefore, limit }) => {
        if (failDownloadSearch) throw new Error('Chrome download search failed.');
        return downloadHistory
          .filter(item => (id === undefined || item.id === id) && (state === undefined || item.state === state)
            && (startedAfter === undefined || Date.parse(item.startTime) >= Date.parse(startedAfter))
            && (startedBefore === undefined || Date.parse(item.startTime) <= Date.parse(startedBefore)))
          .slice(0, limit || downloadHistory.length).map(item => ({ ...item }));
      },
      download: async ({ url }) => {
        actions.push('chrome-start');
        const id = Math.max(0, ...downloadHistory.map(item => item.id)) + 1;
        downloadHistory.push({ id, url, startTime: new Date().toISOString(), state: 'in_progress', byExtensionId: chrome.runtime.id });
        return id;
      },
      pause: async id => { const item = downloadHistory.find(entry => entry.id === id); actions.push('pause'); item.paused = true; item.canResume = true; },
      resume: async id => {
        const item = downloadHistory.find(entry => entry.id === id);
        actions.push('resume');
        if (typeof failDownloadResume === 'function' ? failDownloadResume() : failDownloadResume)
          throw new Error('Chrome refused to resume the download.');
        item.paused = false;
        if (item.state === 'interrupted') item.state = 'in_progress';
        item.canResume = false;
      },
      cancel: async id => {
        const item = downloadHistory.find(entry => entry.id === id);
        actions.push('cancel');
        if (failDownloadCancel) throw new Error('Chrome refused cancellation.');
        if (deferDownloadCancel) await new Promise(resolve => { finishDownloadCancel = resolve; });
        item.state = 'interrupted';
        item.paused = false;
        item.canResume = false;
        item.error = 'USER_CANCELED';
      },
      erase: async () => actions.push('erase')
    },
    action: { setBadgeText: async value => badges.push(value), setBadgeBackgroundColor: async () => {} },
    storage: {
      onChanged: { addListener: fn => storageListeners.add(fn), removeListener: fn => storageListeners.delete(fn) },
      sync: {
        ...storage(syncData),
        set: async values => {
          const changes = {};
          for (const [key, value] of Object.entries(values)) {
            changes[key] = { oldValue: syncData[key], newValue: value };
            syncData[key] = value;
          }
          await storageChanged(changes, 'sync');
        }
      },
      local, session: storage(sessionData)
    },
    permissions: { contains: async () => signInPermission },
    cookies: { getAll: async ({ url }) => { cookieLookups.push(url); return (typeof cookies === 'function' ? cookies(url) : cookies).map(cookie => ({ ...cookie })); } }
  };
  if (activity) chrome.runtime.connectNative = () => {
    const port = {
      posted: [],
      onMessage: { addListener: fn => { port.reply = fn; } },
      onDisconnect: { addListener: fn => { port.close = fn; } },
      postMessage: message => {
        // This fixture's activity connection is independent of the legacy request host.
        if (message.type === 'session-open') {
          ports.splice(ports.indexOf(port), 1);
          queueMicrotask(() => port.reply({id: message.id, ok:false, code:'invalid', message:'Unknown request type.'}));
        } else port.posted.push(message);
      },
      disconnect: () => { port.disconnected = true; port.close(); }
    };
    ports.push(port);
    return port;
  };
  let sequence = uuidSeed;
  let now = Date.now();
  const TestDate = class extends Date { static now() { return now; } };
  const subtle = { digest: async (...args) => {
    digestCalls++;
    if (digestCalls === deferredDigestCall)
      await new Promise(resolve => { finishDigest = resolve; });
    return webcrypto.subtle.digest(...args);
  } };
  const context = { chrome, URL, AbortController, atob, fetch: earlyFetch, Date: TestDate, TextEncoder, Uint8Array, crypto: { subtle, randomUUID: () => `00000000-0000-4000-8000-${(++sequence).toString(16).padStart(12, '0')}` }, navigator: { userAgent: 'test' }, setTimeout: testSetTimeout, clearTimeout: testClearTimeout, console };
  vm.createContext(context);
  context.importScripts = (...files) => {
    for (const file of files) {
      const path = `../../extension/${file}`;
      const source = readFileSync(new URL(path, import.meta.url), 'utf8');
      vm.runInContext(source, context);
    }
  };
  vm.runInContext(readFileSync(new URL('../../extension/background.js', import.meta.url), 'utf8') + '\n;globalThis.__describe = describe;', context);
  return { describe: context.__describe, sent, preflights, policyRequests, actions, cookieLookups, badges, contextMenuItems, tabMessages, local, sessionData, downloadHistory, timerDelays, onCreated, onChanged, onHeaders, onRedirect, onMedia, onContextClicked, ports,
    localData: localSeed, syncData, manifestWatchers, redirectWatchers, filename: item => {
      if (!onFilename) return undefined;
      let suggested;
      onFilename(item, suggestion => { suggested = suggestion; });
      return suggested;
    },
    determineFilename: item => new Promise(resolve => {
      if (!onFilename) throw new Error('Filename listener missing');
      const result = onFilename(item, () => resolve());
      assert.ok(result === true || result === undefined);
    }),
    install: details => onInstalled(details),
    finishDownloadCancel: () => finishDownloadCancel?.(),
    deferDigestAt: callsAhead => { deferredDigestCall = digestCalls + callsAhead; },
    digestIsBlocked: () => typeof finishDigest === 'function',
    finishDigest: () => { const finish = finishDigest; finishDigest = undefined; finish?.(); },
    advanceTime: milliseconds => { now += milliseconds; },
    setPrefs: values => chrome.storage.sync.set(values),
    stopWorker: () => { for (const timer of timers) clearTimeout(timer); timers.clear(); },
    recover: () => { alarms.delete('vesper-chrome-downloads'); return onAlarm({ name: 'vesper-chrome-downloads' }); },
    expireSources: () => { alarms.delete('vesper-media-sources'); return onAlarm({ name: 'vesper-media-sources' }); },
    // Chrome always stamps the sender. A bare call models VESPER's own page; a sender with a tab models a content script.
    message: (msg, sender = {}) => new Promise(resolve => onMessage(msg, {
      id: 'vesper-test', ...(sender.tab || sender.url ? { url: sender.tab?.url } : { url: 'chrome-extension://vesper-test/transfers.html' }), ...sender
    }, resolve)),
    rawMessage: (msg, sender) => new Promise(resolve => onMessage(msg, sender, resolve)),
    evaluate: code => vm.runInContext(code, context) };
}

const hlsMaster = {
  ok: true, data: { kind: 'hls-master', variants: [
    { url: 'u1080', bandwidth: 5_000_000, height: 1080, audioOnly: false },
    { url: 'u1080b', bandwidth: 3_000_000, height: 1080, audioOnly: false },   // same height: must be de-duplicated
    { url: 'u720', bandwidth: 2_800_000, height: 720, audioOnly: false },
    { url: 'u480', bandwidth: 1_200_000, height: 480, audioOnly: false },
    { url: 'u360', bandwidth: 600_000, height: 360, audioOnly: false },
    { url: 'uaudio', bandwidth: 128_000, height: 0, audioOnly: true }
  ] }
};

test('offers Best / Balanced / Smaller / Audio only, de-duplicates qualities and never invents sizes', async () => {
  const { describe } = load({ probe: hlsMaster });
  const r = await describe('https://x/master.m3u8', null);        // duration unknown -> no size estimate
  assert.equal(r.ok, true);
  assert.deepEqual([...r.choices.map((c) => c.url)], ['u1080', 'u720', 'u360', 'uaudio']);   // [...] leaves the VM realm
  assert.ok(r.choices[0].recommended);
  assert.ok(r.choices.every((c) => !c.detail.includes('~')), 'no estimate without a known duration');
  assert.deepEqual([...r.more.map((c) => c.url)], ['u480']);            // the rest hide behind "Show more qualities"
  assert.ok(!r.more.concat(r.choices).some((c) => c.url === 'u1080b'), 'duplicate 1080p removed');
});

test('size estimates are marked approximate and only appear with a real duration', async () => {
  const { describe } = load({ probe: hlsMaster });
  const r = await describe('https://x/master.m3u8', 600);
  assert.match(r.choices[0].detail, /~/);
});

test('audio-only is not offered when the stream has none', async () => {
  const noAudio = { ok: true, data: { kind: 'hls-master', variants: hlsMaster.data.variants.filter((v) => !v.audioOnly) } };
  const r = await load({ probe: noAudio }).describe('https://x/m.m3u8', null);
  assert.ok(!r.choices.some((c) => c.audio));
});

test('a direct file gets exactly one honest choice with its real type and size', async () => {
  const direct = { ok: true, data: { kind: 'direct', contentType: 'video/mp4', contentLength: 25 * 1048576 } };
  const r = await load({ probe: direct }).describe('https://x/a.mp4', null);
  assert.equal(r.choices.length, 1);
  assert.equal(r.choices[0].detail, 'MP4 · 25.0 MiB');
  assert.equal(r.choices[0].kind, 'http');
});

test('unsupported sources and a missing connection are reported, not hidden', async () => {
  const dash = await load({ probe: { ok: true, data: { kind: 'unsupported', message: 'DASH streams are not downloadable yet.' } } }).describe('https://x/a.mpd', null);
  assert.equal(dash.ok, false);
  assert.match(dash.message, /DASH/);
  const missing = await load({ probe: { ok: false, code: 'host-missing', message: 'Specified native messaging host not found.' } }).describe('https://x/a.mp4', null);
  assert.equal(missing.code, 'host-missing');
});

test('requests carry the protocol version and a valid id', async () => {
  const { describe, sent } = load({ probe: { ok: true, data: { kind: 'hls-media' } } });
  await describe('https://x/a.m3u8', null);
  assert.equal(sent[0].v, 2);
  assert.match(sent[0].id, /^[A-Za-z0-9_-]{8,64}$/);
  assert.equal(sent[0].type, 'probe');
});

const activeDownload = () => ({
  id: 14, state: 'in_progress', danger: 'safe', paused: false, url: 'https://example.com/files/archive.zip',
  filename: 'C:\\Downloads\\archive.zip', startTime: '2026-11-12T01:00:00.000Z', fileSize: 1000, exists: true, bytesReceived: 0
});
const started = { ok: true, results: [{ status: 'started', transferReady: true }] };
const transfer = state => ({ ok: true, data: { state } });

function observe(app, file, { method = 'GET', type = 'main_frame', contentType = 'application/zip', attachment = true, acceptsRanges = true, requestId = 'download-request', etag = '"version-1"', lastModified, date } = {}) {
  const headers = { 'Content-Length': String(file.fileSize) };
  if (etag) headers.ETag = etag;
  if (lastModified) headers['Last-Modified'] = lastModified;
  if (date) headers.Date = date;
  if (acceptsRanges) headers['Accept-Ranges'] = 'bytes';
  if (contentType) headers['Content-Type'] = contentType;
  if (attachment) headers['Content-Disposition'] = 'attachment; filename="archive.zip"';
  return app.onHeaders({ url: file.finalUrl || file.url, requestId, method, type, statusCode: 200,
    responseHeaders: Object.entries(headers).map(([name, value]) => ({ name, value })) });
}

async function waitFor(condition, message) {
  // WebCrypto digests and Chrome storage actions resolve asynchronously, not on the same event-loop turn.
  for (let attempt = 0; attempt < 100; attempt++) {
    if (condition()) return;
    await new Promise(resolve => setTimeout(resolve, 2));
  }
  assert.ok(condition(), message);
}

const newLargeAttachment = () => ({ ...activeDownload(), startTime: new Date().toISOString(),
  fileSize: 32 * 1024 * 1024, totalBytes: 32 * 1024 * 1024 });

test('filename gate acquires an attachment without the retired late-recovery preference', async () => {
  const file = {...newLargeAttachment(),url:'https://example.com/opaque/48216'};
  const app = load({'browser-capture':started,'browser-transfer':m=>transfer(m.operation==='accept'?'active':'failed')},
    {download:file,filenameGate:true,syncData:{lateRecovery:'keep-browser'}});
  try {
    await app.evaluate('capturePreferencesReady');
    await observe(app,file);
    await app.onCreated(file);
    assert.equal(app.sent.filter(isBrowserSubmission).length,0);
    await app.determineFilename(file);
    assert.deepEqual(app.actions,['pause','native','native','cancel','erase']);
    assert.equal(file.error,'USER_CANCELED');
    assert.equal(app.sent.filter(isBrowserSubmission).length,1);
  } finally {app.stopWorker();}
});

test('an absent filename callback falls back once to the shared ownership transaction', async () => {
  const file = newLargeAttachment();
  const app = load({'browser-capture':started,'browser-transfer':m=>transfer(m.operation==='accept'?'active':'failed')},
    {download:file,filenameGate:true});
  try {
    await app.evaluate('capturePreferencesReady');
    await observe(app,file);
    await app.onCreated(file);
    assert.equal(app.sent.filter(isBrowserSubmission).length,0);
    app.advanceTime(300);
    await waitFor(()=>app.actions.includes('erase'),'Missing filename callback fallback');
    assert.deepEqual(app.actions,['pause','native','native','cancel','erase']);
    assert.equal(app.sent.filter(isBrowserSubmission).length,1);
  } finally {app.stopWorker();}
});

test('filename gate refusal releases Chrome without cancelling or erasing its item', async () => {
  const file = newLargeAttachment();
  const app = load({'browser-capture':{ok:false},'browser-transfer':transfer('failed')},
    {download:file,filenameGate:true});
  try {
    await app.evaluate('capturePreferencesReady');
    await observe(app,file);
    await app.onCreated(file);
    await app.determineFilename(file);
    assert.equal(file.state,'in_progress');
    assert.equal(file.paused,false);
    assert.ok(!app.actions.includes('cancel')&&!app.actions.includes('erase'));
    assert.equal(app.sent.filter(isBrowserSubmission).length,1);
  } finally {app.stopWorker();}
});

test('redirected range download is parked before a slow native stage', async () => {
  const file = {...newLargeAttachment(), url:'https://example.com/release',
    finalUrl:'https://cdn.example.com/asset?ticket=fixture'};
  const app = load({
    'browser-capture': () => {
      assert.equal(file.paused,true);
      if (!file.paused) file.bytesReceived = 5*1024*1024;
      return started;
    },
    'browser-transfer': m=>transfer(m.operation==='accept'?'active':'failed')
  }, {download:file,filenameGate:true});
  try {
    await app.evaluate('capturePreferencesReady');
    await observe(app,file);
    await app.onCreated(file);
    await app.determineFilename(file);
    assert.deepEqual(app.actions,['pause','native','native','cancel','erase']);
    assert.equal(file.error,'USER_CANCELED');
  } finally {app.stopWorker();}
});

test('unreachable native host releases an early parked transfer before acceptance', async () => {
  const file = newLargeAttachment();
  const app = load({'browser-capture':{ok:false,code:'host-missing'},'browser-transfer':{ok:false}},
    {download:file,filenameGate:true});
  try {
    await app.evaluate('capturePreferencesReady');
    await observe(app,file);
    await app.onCreated(file);
    await app.determineFilename(file);
    assert.equal(file.state,'in_progress');
    assert.equal(file.paused,false);
    assert.ok(app.actions.includes('resume'));
    assert.ok(!app.actions.includes('cancel'));
    assert.equal(app.localData.browserDownloads[file.id].resumeChrome,false);
  } finally {app.stopWorker();}
});

test('a fresh opaque-path GET attachment is staged without a HEAD probe and transferred to native ownership', async () => {
  const file = { ...newLargeAttachment(), url: 'https://example.com/opaque/48216' };
  const app = load({ 'browser-capture': started,
    'browser-transfer': message => transfer(message.operation === 'accept' ? 'active' : 'failed') },
    { download: file, activity: true, earlyFetch: async () => { throw new Error('Unexpected probe'); } });
  try {
    await app.evaluate('capturePreferencesReady');
    await observe(app, file, { acceptsRanges: false });
    await app.onCreated({ ...file, filename: '' });
    const capture = app.sent.find(isBrowserSubmission);
    assert.equal(capture.items[0].url, file.url);
    assert.equal(capture.browserProof.etag, '"version-1"');
    assert.equal(capture.browserProof.chromeNameHint, 'archive.zip');
    assert.equal(capture.browserProof.acceptsRanges, false);
    assert.equal(capture.browserProof.length, file.fileSize);
    assert.deepEqual(app.actions, ['native', 'pause', 'native', 'cancel']);
    assert.equal(file.error, 'USER_CANCELED');
    assert.equal(Object.keys(app.localData.browserDownloads || {}).length, 0);
    assert.equal(app.ports.length, 0);
  } finally { app.stopWorker(); }
});

test('observed attachments need no MIME header and actual binary downloads need no disposition', async () => {
  for (const variant of [{contentType: null, attachment: true}, {contentType: 'application/octet-stream', attachment: false},
    {contentType: 'application/x-rar-compressed', attachment: false}]) {
    const file = { ...newLargeAttachment(), bytesReceived: 2 * 1024 * 1024 };
    const app = load({ 'browser-capture': started,
      'browser-transfer': message => transfer(message.operation === 'accept' ? 'active' : 'failed') },
      { download: file });
    try {
      await app.evaluate('capturePreferencesReady');
      await observe(app, file, variant);
      await app.onCreated(file);
      const proof = app.sent.find(isBrowserSubmission).browserProof;
      assert.equal(proof.contentType, variant.contentType || undefined);
      assert.equal(proof.attachment, variant.attachment);
      assert.deepEqual(app.actions, ['pause', 'native', 'native', 'cancel']);
    } finally { app.stopWorker(); }
  }
});

test('response proof arriving after download creation triggers capture without a progress event', async () => {
  const file = newLargeAttachment();
  const app = load({ 'browser-capture': started,
    'browser-transfer': message => transfer(message.operation === 'accept' ? 'active' : 'failed') },
    { download: file });
  try {
    await app.evaluate('capturePreferencesReady');
    await app.onCreated(file);
    assert.deepEqual(app.actions, []);
    await observe(app, file);
    assert.deepEqual(app.actions, ['pause', 'native', 'native', 'cancel']);
  } finally { app.stopWorker(); }
});

test('a late safe-download update does not wait for diagnostic storage before staging', async () => {
  const file = {...newLargeAttachment(), danger:'uncommon'};
  const app = load({'browser-capture':started,'browser-transfer':m=>transfer(m.operation==='accept'?'active':'failed')},{download:file});
  try {
    await app.evaluate('capturePreferencesReady');
    await observe(app,file);
    await app.onCreated(file);
    assert.deepEqual(app.actions,[]);
    app.evaluate(`(() => {
      const original=chrome.storage.session.set.bind(chrome.storage.session);
      let release;
      const gate=new Promise(resolve=>release=resolve);
      globalThis.releaseDecisionWrite=release;
      chrome.storage.session.set=async values=>{
        if(Object.hasOwn(values,'vesperCaptureDecisions')) await gate;
        return original(values);
      };
    })()`);
    file.danger='safe';
    const pending=app.onChanged({id:file.id,danger:{current:'safe'}});
    try {
      await waitFor(()=>app.actions.includes('cancel'),'Diagnostic storage blocked native ownership.');
      assert.deepEqual(app.actions,['pause','native','native','cancel']);
    } finally {
      app.evaluate('releaseDecisionWrite()');
      await pending;
    }
  } finally {app.stopWorker();}
});


test('default automatic policy stages an eligible browser transfer without a user setting', async () => {
  const file=newLargeAttachment();
  const app=load({'browser-capture':started,'browser-transfer':transfer('active')},{download:file,syncData:{}});
  try {
    await app.evaluate('capturePreferencesReady');
    await observe(app,file);
    await app.onCreated(file);
    assert.deepEqual(app.actions,['pause','native','native','cancel']);
    assert.equal(app.sent.filter(isBrowserSubmission).length,1);
  } finally {app.stopWorker();}
});
test('actual GET proof can recover a refused HEAD without probing again', async () => {
  const file = {...newLargeAttachment(), url:earlyUrl};
  let probes=0;
  const app = load({'browser-capture':started,'browser-transfer':m=>transfer(m.operation==='accept'?'active':'failed')},
    {download:file,earlyFetch:async address=>{probes++;return {...earlyHeaders(address),status:404};}});
  try {
    const reply=await app.message({type:'early-download',url:file.url},earlySender);
    assert.equal(reply.fallback,true);
    await observe(app,file);
    await app.onCreated(file);
    assert.equal(probes,1);
    assert.deepEqual(app.actions,['pause','native','native','cancel']);
  } finally { app.stopWorker(); }
});

test('observed GET with a strong Last-Modified and exact size needs no ETag',async()=>{
  const modified='Tue, 03 Nov 2026 10:00:00 GMT';
  for(const [etag,date,allowed] of [[null,'Tue, 03 Nov 2026 10:02:00 GMT',true],
    [null,'Tue, 03 Nov 2026 10:00:30 GMT',false],['W/"v1"','Tue, 03 Nov 2026 10:02:00 GMT',false]]){
    const file=newLargeAttachment();
    const app=load({'browser-capture':started,'browser-transfer':m=>transfer(m.operation==='accept'?'active':'failed')},{download:file});
    try{
      await app.evaluate('capturePreferencesReady');
      await observe(app,file,{etag,lastModified:modified,date});
      await app.onCreated(file);
      assert.equal(app.actions.includes('cancel'),allowed);
      if(allowed){const proof=app.sent.find(isBrowserSubmission).browserProof;assert.equal(proof.basis,'last-modified');assert.equal(proof.lastModified,modified);}
    }finally{app.stopWorker();}
  }
});

test('late capture refusal and cancellation errors retain the original Chrome transfer', async () => {
  for (const scenario of ['stage-refused', 'accept-refused', 'cancel-refused']) {
    const file = newLargeAttachment();
    const app = load({
      'browser-capture': scenario === 'stage-refused' ? { ok: false, code: 'site-refused' } : started,
      'browser-transfer': message => transfer(message.operation === 'accept' && scenario === 'cancel-refused' ? 'active' : 'failed')
    }, { download: file, activity: true, failDownloadCancel: scenario === 'cancel-refused' });
    try {
      await app.evaluate('capturePreferencesReady');
      await observe(app, file);
      await app.onCreated(file);
      assert.equal(file.state, 'in_progress', scenario);
      assert.equal(file.paused, false, scenario);
      assert.equal(app.sent.at(-1).operation, 'abandon', scenario);
      assert.equal(app.actions.includes('pause'), true, scenario);
      assert.equal(app.actions.includes('resume'), true, scenario);
      assert.equal(Object.keys(app.localData.browserDownloads || {}).length, 0, scenario);
      assert.equal(app.ports.length, 0, scenario);
    } finally { app.stopWorker(); }
  }
});

test('a repeated Chrome notification cannot replay a refused late capture', async () => {
  const file = newLargeAttachment();
  const app = load({
    'browser-capture': { ok: false, code: 'site-refused' },
    'browser-transfer': transfer('failed')
  }, { download: file });
  try {
    await app.evaluate('capturePreferencesReady');
    await observe(app, file);
    await app.onCreated(file);
    await app.onCreated(file);
    await app.onChanged({ id: file.id, bytesReceived: { current: 1 } });
    assert.equal(app.sent.filter(isBrowserSubmission).length, 1);
    assert.equal(file.state, 'in_progress');
    assert.equal(file.paused, false);
    assert.equal(app.actions.includes('cancel'), false);
  } finally { app.stopWorker(); }
});

test('verified candidate completed by Chrome is counted as a terminal miss once', async () => {
  const file = newLargeAttachment();
  const app = load({
    'browser-capture': () => {file.bytesReceived=5*1024*1024;return started;},
    'browser-transfer': transfer('failed')
  }, {download:file,diagnosticBuild:'terminal-test'});
  try {
    await app.evaluate('capturePreferencesReady');
    await observe(app,file);
    await app.onCreated(file);
    assert.equal(file.state,'in_progress');
    assert.equal(app.actions.includes('cancel'),false);
    assert.equal(app.sessionData.vesperCaptureDecisions[0].proofReady,true);
    file.state='complete';file.bytesReceived=file.totalBytes;
    await Promise.all([app.onChanged({id:file.id,state:{current:'complete'}}),
      app.onChanged({id:file.id,state:{current:'complete'}})]);
    const terminal=app.localData.vesperFailureLog.filter(e=>e.kind==='chrome-miss');
    assert.equal(terminal.length,1);
    assert.equal(terminal[0].facts.eligible,true);
    assert.equal(terminal[0].facts.state,'complete');
    assert.equal(terminal[0].facts.caseId,app.sessionData.vesperCaptureDecisions[0].caseId);
  } finally {app.stopWorker();}
});

test('unknown eligibility Chrome completion remains visible and is not a verified miss', async () => {
  const file=activeDownload();
  const app=load({}, {download:file,diagnosticBuild:'terminal-test'});
  try {
    await app.onCreated(file);
    file.state='complete';file.bytesReceived=file.totalBytes;
    await app.onChanged({id:file.id,state:{current:'complete'}});
    await app.onChanged({id:file.id,state:{current:'complete'}});
    const rows=app.localData.vesperFailureLog;
    assert.equal(rows.filter(e=>e.kind==='chrome-miss').length,0);
    const results=rows.filter(e=>e.kind==='chrome-result');
    assert.equal(results.length,1);
    assert.equal(results[0].facts.policy,'eligibility-unknown');
  } finally {app.stopWorker();}
});

test('late capture can retry after Chrome temporarily omits the observed item before staging', async () => {
  const file = newLargeAttachment();
  const app = load({ 'browser-capture': started,
    'browser-transfer': message => transfer(message.operation === 'accept' ? 'active' : 'failed') },
  { download: file });
  try {
    await app.evaluate('capturePreferencesReady');
    await observe(app, file);
    // The event can arrive while an authoritative search still returns no item.
    app.downloadHistory.length = 0;
    await app.onCreated(file);
    assert.equal(app.sent.filter(isBrowserSubmission).length, 0);
    assert.deepEqual(app.actions, []);

    app.downloadHistory.push(file);
    await app.onChanged({ id: file.id, filename: { current: file.filename } });
    assert.equal(app.sent.filter(isBrowserSubmission).length, 1);
    assert.deepEqual(app.actions, ['pause', 'native', 'native', 'cancel']);
    assert.equal(file.error, 'USER_CANCELED');
  } finally { app.stopWorker(); }
});

test('pausing integration as the late capture journal is written prevents native staging', async () => {
  const file = newLargeAttachment();
  const app = load({ 'browser-capture': started, 'browser-transfer': transfer('failed') }, { download: file });
  try {
    await app.evaluate('capturePreferencesReady');
    await observe(app, file);
    const save = app.local.set;
    app.local.set = async values => {
      await save(values);
      if (values.browserDownloads?.[file.id]?.stage === 'late-staging') await save({ vesperPaused: true });
    };
    await app.onCreated(file);
    assert.equal(app.localData.vesperPaused, true);
    assert.deepEqual(app.actions, []);
    assert.equal(Object.keys(app.localData.browserDownloads).length, 0);
    assert.equal(file.state, 'in_progress');
  } finally { app.stopWorker(); }
});

test('late capture does not act on old, POST, private, paused or already progressing files', async () => {
  for (const scenario of ['old', 'post', 'private', 'paused', 'progress', 'downgrade', 'dangerous', 'ambiguous']) {
    const file = newLargeAttachment();
    if (scenario === 'old') file.startTime = '2026-11-12T01:00:00.000Z';
    if (scenario === 'private') file.incognito = true;
    if (scenario === 'paused') file.paused = true;
    if (scenario === 'progress') file.bytesReceived = 9 * 1024 * 1024;
    if (scenario === 'downgrade') file.finalUrl = 'http://cdn.example.com/archive.zip';
    if (scenario === 'dangerous') file.danger = 'uncommon';
    const app = load({ 'browser-capture': started, 'browser-transfer': transfer('active') },
      { download: file, activity: true });
    try {
      await app.evaluate('capturePreferencesReady');
      await observe(app, file, { method: scenario === 'post' ? 'POST' : 'GET' });
      if (scenario === 'ambiguous') await observe(app, file, { requestId: 'other-request' });
      await app.onCreated(file);
      assert.equal(app.sent.filter(isBrowserSubmission).length, 0, scenario);
      assert.deepEqual(app.actions, [], scenario);
      assert.equal(app.ports.length, 0, scenario);
    } finally { app.stopWorker(); }
  }
});

test('a verified redirected GET keeps its exact query and leaves a refused replay in Chrome', async () => {
  for (const scenario of ['accept', 'refuse']) {
    const file = { ...newLargeAttachment(), url: 'https://example.com/get?id=42',
      finalUrl: 'https://cdn.example.com/asset?opaque=one-use-or-reusable' };
    const app = load({ 'browser-capture': scenario === 'accept' ? started : { ok: false, code: 'site-refused' },
      'browser-transfer': message => transfer(message.operation === 'accept' ? 'active' : 'failed') },
      { download: file, activity: true });
    try {
      await app.evaluate('capturePreferencesReady');
      await observe(app, file, { acceptsRanges: false });
      await app.onCreated(file);
      const capture = app.sent.find(isBrowserSubmission);
      assert.equal(capture.items[0].url, file.finalUrl);
      assert.equal(capture.items[0].originalUrl, file.url);
      assert.equal(app.actions.includes('cancel'), scenario === 'accept');
      assert.equal(app.actions.includes('pause'), scenario === 'accept');
      assert.equal(file.state, scenario === 'accept' ? 'interrupted' : 'in_progress');
    } finally { app.stopWorker(); }
  }
});

test('small slow attachments are eligible without requiring a filename extension', async () => {
  const file = { ...newLargeAttachment(), url: 'https://example.com/export',
    totalBytes: 65536, fileSize: 65536 };
  const app = load({ 'browser-capture': started,
    'browser-transfer': message => transfer(message.operation === 'accept' ? 'active' : 'failed') },
    { download: file });
  try {
    await app.evaluate('capturePreferencesReady');
    await observe(app, file, { contentType: 'text/csv' });
    await app.onCreated(file);
    assert.equal(app.sent.find(isBrowserSubmission).browserProof.length, 65536);
    assert.deepEqual(app.actions, ['pause', 'native', 'native', 'cancel']);
  } finally { app.stopWorker(); }
});

test('late capture recovery abandons a parked native copy before resuming Chrome', async () => {
  const file = { ...newLargeAttachment(), paused: true, canResume: true };
  const app = load({ 'browser-transfer': transfer('failed') }, { download: file,
    localData: { browserDownloads: { [file.id]: { startTime: file.startTime,
      transferId: 'late-handoff-123', stage: 'late-accepting', resumeChrome: true } } } });
  try {
    await app.recover();
    assert.deepEqual(app.actions, ['native', 'resume']);
    assert.equal(file.paused, false);
    assert.equal(Object.keys(app.localData.browserDownloads || {}).length, 0);
  } finally { app.stopWorker(); }
});

test('late capture recovery never resumes Chrome after native publication', async () => {
  const file = { ...newLargeAttachment(), paused: true, canResume: true };
  const app = load({ 'browser-transfer': transfer('complete') }, { download: file,
    localData: { browserDownloads: { [file.id]: { startTime: file.startTime,
      transferId: 'late-handoff-123', stage: 'late-accepting', resumeChrome: true } } } });
  try {
    await app.recover();
    assert.deepEqual(app.actions, ['native', 'cancel']);
    assert.equal(file.error, 'USER_CANCELED');
    assert.equal(Object.keys(app.localData.browserDownloads || {}).length, 0);
  } finally { app.stopWorker(); }
});

test('late capture recovery retains its receipt when completed-native Chrome cancellation fails', async () => {
  const file = { ...newLargeAttachment(), paused: true, canResume: true };
  const app = load({ 'browser-transfer': transfer('complete') }, { download: file, failDownloadCancel: true,
    localData: { browserDownloads: { [file.id]: { startTime: file.startTime,
      transferId: 'late-handoff-123', stage: 'late-accepting', resumeChrome: true } } } });
  try {
    await app.recover();
    assert.equal(app.actions.includes('resume'), false);
    assert.equal(file.paused, true);
    assert.ok(app.localData.browserDownloads[file.id]);
  } finally { app.stopWorker(); }
});

test('late capture recovery does not cancel a reused Chrome item ID', async () => {
  const file = { ...newLargeAttachment(), paused: true, canResume: true };
  const app = load({ 'browser-transfer': transfer('complete') }, { download: file,
    localData: { browserDownloads: { [file.id]: { startTime: '2020-01-01T00:00:00.000Z',
      transferId: 'late-handoff-123', stage: 'late-accepting', resumeChrome: true } } } });
  try {
    await app.recover();
    assert.deepEqual(app.actions, ['native']);
    assert.equal(file.paused, true);
  } finally { app.stopWorker(); }
});

test('old automatic Chrome monitoring entries are not restored', async () => {
  const file = newLargeAttachment();
  const app = load({}, { download: file, activity: true, localData: {
    vesperManagedDownloads: [{ id: file.id, startTime: file.startTime }]
  } });
  try {
    await app.recover();
    assert.equal(app.ports.length, 0);
    assert.deepEqual(app.actions, []);
  } finally { app.stopWorker(); }
});

test('a Chrome download is provisional at zero bytes and stays Chrome-owned as bytes arrive', async () => {
  const file = { ...activeDownload(), url: 'https://example.com/exports/private-name?token=secret',
    finalUrl: 'https://cdn.example.net/files/signed-path/archive.zip?sig=secret-2' };
  const app = load({}, { download: file });
  await app.evaluate('capturePreferencesReady');
  await observe(app, file);
  await app.onCreated(file);
  let miss = app.sessionData.vesperCaptureDecisions[0];
  assert.equal(miss.outcome, 'observed');
  assert.equal(miss.received, 0);
  assert.equal(miss.redirected, true);
  assert.equal(miss.response.strongEtag, true);
  assert.equal(miss.original, 'https://example.com/exports/*');
  assert.equal(miss.final, 'https://cdn.example.net/files/*/*.zip');
  assert.doesNotMatch(JSON.stringify(miss), /secret|private-name|signed-path/);
  file.bytesReceived = 1;
  await app.onChanged({ id: file.id, bytesReceived: { current: 1 } });
  miss = app.sessionData.vesperCaptureDecisions[0];
  assert.equal(miss.received, 1);
  assert.equal(miss.outcome, 'observed');
  assert.deepEqual(app.actions, []);
  assert.equal(file.paused, false);
});

test('Chrome downloads with bytes, POSTs, and completed files are left alone without staging', async () => {
  for (const [bytesReceived, method, state] of [[1, 'GET', 'in_progress'], [0, 'POST', 'in_progress'], [1000, 'GET', 'complete']]) {
    const file = { ...activeDownload(), bytesReceived, state };
    const app = load({}, { download: file });
    await app.evaluate('capturePreferencesReady');
    await observe(app, file, { method });
    await app.onCreated(file);
    const [miss] = app.sessionData.vesperCaptureDecisions;
    assert.equal(miss.outcome, state === 'complete' ? 'complete' : 'observed');
    assert.equal(miss.received, bytesReceived);
    assert.equal(miss.reason, method === 'POST' ? 'post' : 'chrome-created');
    assert.deepEqual(app.actions, []);
  }
});

test('Chrome misses omit private windows, deliberately excluded sites, and paused capture', async () => {
  for (const [file, localData] of [
    [{ ...activeDownload(), incognito: true }, {}],
    [activeDownload(), { vesperSiteNeverCaptureHosts: ['example.com'] }],
    [activeDownload(), { vesperPaused: true }]
  ]) {
    const app = load({}, { download: file, localData });
    await app.onCreated(file);
    assert.equal(app.sessionData.vesperCaptureDecisions, undefined);
    assert.deepEqual(app.actions, []);
  }
});

test('browser and native diagnostic field allowlists agree',()=>{
  const js=readFileSync(new URL('../../extension/diagnostics.js',import.meta.url),'utf8');
  const cs=readFileSync(new URL('../../src/Vesper.Protocol/BridgeProtocol.cs',import.meta.url),'utf8');
  const client=js.match(/const failureFields = new Set\(\[([\s\S]*?)\]\)/)[1];
  const server=cs.match(/DiagnosticFields =\s*\[([\s\S]*?)\];/)[1];
  assert.deepEqual([...client.matchAll(/'([^']+)'/g)].map(m=>m[1]).sort(),[...server.matchAll(/"([^"]+)"/g)].map(m=>m[1]).sort());
});


test('explicit media case observations distinguish resolution from submission and survive export', async () => {
  const caseId = '7e00b2c5-84ec-4f4a-bca1-8b8b9d8f90f0';
  const attempt = '0a2540f8-02bf-4b44-9187-2e5274749c3a';
  const jobId = 'fa31a430-386a-42a5-a886-6a9773bdf087';
  const app = load({'browser-diagnostics': {ok:true}}, {diagnosticBuild:'case-test'});
  const sender = {tab:{id:81},url:'https://example.com/video/private?sig=SECRET'};
  try {
    const observe = app.evaluate('observeMediaAcquisition');
    await observe({type:'media-options',caseId,attempt,generation:2},sender,{ok:true,data:{choices:[{}]}});
    await observe({type:'media-options',caseId,attempt,prefetch:true},sender,{ok:true});
    await observe({type:'media-select',caseId,attempt},sender,{ok:true,results:[{status:'started',jobId}]});
    await observe({type:'media-select',caseId,attempt}, {...sender,tab:{id:81,incognito:true}}, {ok:true});
    await observe({type:'media-options',caseId:'SECRET',attempt},sender,{ok:true});
    await app.evaluate('exportPendingFailures()');
    const entries = app.sent.filter(m=>m.type==='browser-diagnostics').flatMap(m=>m.entries);
    assert.equal(entries.length,2);
    assert.deepEqual(entries.map(e=>e.code),['resolution-returned','started']);
    assert.ok(entries.every(e=>e.kind==='acquisition' && e.facts.caseId===caseId));
    assert.equal(entries[1].facts.job,jobId);
    assert.doesNotMatch(JSON.stringify(entries),/SECRET|private/);
  } finally { app.stopWorker(); }
});

test('browser copy receipts and failures have scoped case outcomes and never export raw error text', async () => {
  const caseId = '7e00b2c5-84ec-4f4a-bca1-8b8b9d8f90f0';
  const attempt = '0a2540f8-02bf-4b44-9187-2e5274749c3a';
  const job = 'fa31a430-386a-42a5-a886-6a9773bdf087';
  const app = load({'browser-diagnostics': {ok:true}}, {diagnosticBuild:'case-test'});
  const sender = {tab:{id:81},url:'https://example.com/video/private?sig=SECRET'};
  const message = {type:'acquisition-outcome',caseId,attempt,stage:'browser-copy',code:'copy-accepted',job};
  try {
    const observe = app.evaluate('observeBrowserCopyOutcome');
    assert.equal((await observe(message,sender)).ok,true);
    assert.equal((await observe({...message,job:'SECRET'},sender)).ok,true);
    assert.equal((await observe({...message,code:'copy-failed',reason:'https://example.com/?SECRET'},sender)).ok,true);
    assert.equal((await observe(message,{...sender,tab:{id:81,incognito:true}})).ok,false);
    assert.equal((await observe({...message,stage:'forged-stage'},sender)).ok,false);
    await app.evaluate('exportPendingFailures()');
    const entries = app.sent.filter(m=>m.type==='browser-diagnostics').flatMap(m=>m.entries);
    assert.deepEqual(entries.map(e=>e.code),['copy-accepted','copy-uncertain','copy-failed']);
    assert.equal(entries[0].facts.job,job);
    assert.ok(entries.slice(1).every(e=>!e.facts.job));
    assert.doesNotMatch(JSON.stringify(entries),/SECRET|private/);
  } finally { app.stopWorker(); }
});

test('browser failure diagnostics survive a worker restart and export once when the helper is back', async () => {
  const file = { ...activeDownload(), url: 'https://cdn.test/download/private-name.patch?token=URL-SECRET', bytesReceived: 7 };
  const first = load({}, { download: file, diagnosticBuild: '2.0.0-old' });
  const failure = { type: 'diagnostic-failure', code: 'site-refused',
    resource: 'https://media.test/video/user-name.mp4?sig=MEDIA-SECRET',
    facts: { stage: 'formats', ready: 4, responses: 12, postLookup: 'site-refused',
      cookie: 'COOKIE-SECRET', observedLookups: ['source-changed'] } };
  const sender = { ...earlySender, url: 'https://www.tiktok.com/@PRIVATE_USER/video/123456789/' };
  try {
    await first.onCreated(file);
    file.state = 'interrupted';
    file.error = 'NETWORK_FAILED';
    await first.onChanged({ id: file.id, state: { current: 'interrupted' } });
    assert.equal((await first.message(failure, sender)).ok, true);
    assert.equal((await first.message(failure, { ...sender, tab: { ...sender.tab, incognito: true } })).ok, false);
    await first.evaluate('exportPendingFailures()');
    assert.equal(first.localData.vesperFailureLog.length, 3);
    assert.ok(first.localData.vesperFailureLog.every(entry => !entry.exported));
  } finally { first.stopWorker(); }

  const second = load({ 'browser-diagnostics': { ok: true } }, {
    diagnosticBuild: '2.0.0-new', localData: first.localData
  });
  try {
    await second.evaluate('exportPendingFailures()');
    await second.evaluate('exportPendingFailures()');
    const batch = second.sent.filter(message => message.type === 'browser-diagnostics');
    assert.equal(batch.length, 1);
    const [miss, stopped, media] = batch[0].entries;
    assert.equal(miss.kind, 'handoff');
    assert.equal(miss.code, 'chrome-observed');
    assert.equal(miss.facts.bytes, 7);
    assert.equal(stopped.facts.chromeError, 'NETWORK_FAILED');
    assert.ok(miss.facts.caseId);
    assert.equal(stopped.facts.caseId, miss.facts.caseId);
    assert.equal(media.kind, 'media-failed');
    assert.equal(media.build, '2.0.0-old');
    assert.equal(typeof media.utc, 'number');
    assert.equal(media.page, 'https://www.tiktok.com/*/video/*');
    assert.equal(media.resource, 'https://media.test/video/*.mp4');
    assert.equal(media.facts.responses, 12);
    assert.doesNotMatch(JSON.stringify(batch), /SECRET|PRIVATE_USER|123456789|private-name|user-name/);
    assert.ok(second.localData.vesperFailureLog.every(entry => entry.exported));
  } finally { second.stopWorker(); }
});

test('generated-file diagnostics retain MIME and distinguish deliberate fallback from failure', async () => {
  const file = { ...activeDownload(), url: 'blob:https://example.com/PRIVATE-BLOB',
    finalUrl: 'blob:https://example.com/PRIVATE-BLOB', filename: 'C:\\Downloads\\PRIVATE-NAME.mjs',
    referrer: 'https://example.com/export?secret=PRIVATE-TOKEN', mime: 'text/javascript; charset=utf-8' };
  const app = load({ 'browser-diagnostics': { ok: true } }, {download:file, diagnosticBuild:'generated-test'});
  try {
    await app.onCreated(file);
    const sender = {...earlySender,url:'https://example.com/export?secret=PRIVATE-TOKEN'};
    const message = {type:'diagnostic-failure',category:'generated-fallback',code:'generated-script-policy',
      facts:{stage:'generated-copy',reason:'browser-fallback'}};
    assert.equal((await app.message(message,sender)).ok,true);
    assert.equal((await app.message({...message,code:'invented'},sender)).ok,false);
    file.state = 'complete';
    await app.onChanged({id:file.id,state:{current:'complete'}});
    await app.evaluate('exportPendingFailures()');
    const entries = app.localData.vesperFailureLog;
    const miss = entries.find(e=>e.kind==='handoff'&&e.code==='chrome-observed');
    assert.equal(miss.facts.reason,'browser-generated');
    assert.equal(miss.facts.mime,'text/javascript');
    const handoff = entries.find(e=>e.kind==='handoff'&&e.code!=='chrome-observed');
    assert.equal(handoff.code,'generated-script-policy');
    assert.equal(entries.find(e=>e.kind==='chrome-result').facts.mime,'text/javascript');
    assert.doesNotMatch(JSON.stringify(entries), /PRIVATE-BLOB|PRIVATE-NAME|PRIVATE-TOKEN/);
    assert.ok(app.actions.every(action=>action==='native'));
    assert.ok(app.sent.every(message=>!isBrowserSubmission(message)));
    assert.ok(app.sent.some(message=>message.type==='browser-diagnostics'));
  } finally {app.stopWorker();}
});

test('repeated Chrome observations share a miss across worker restart without merging reused IDs', async () => {
  const item = activeDownload();
  const sessionData = {};
  const first = load({}, { download: item, sessionData, diagnosticBuild: 'case-test' });
  let localData;
  try {
    await Promise.all([first.onCreated(item), first.onCreated(item)]);
    localData = first.localData;
  } finally { first.stopWorker(); }

  const reused = { ...item, startTime: new Date(Date.parse(item.startTime) + 1000).toISOString() };
  const second = load({}, { download: reused, localData, sessionData, diagnosticBuild: 'case-test', uuidSeed: 100 });
  try {
    await second.onCreated(item);
    await second.onCreated(reused);
    await second.onCreated(item);
    const misses = second.localData.vesperFailureLog.filter(event => event.kind === 'handoff' && event.code === 'chrome-observed');
    assert.equal(misses.length, 2);
    assert.equal(misses[0].facts.browserId, misses[1].facts.browserId);
    assert.notEqual(misses[0].facts.caseId, misses[1].facts.caseId);
  } finally { second.stopWorker(); }
});

test('one invalid diagnostic does not block valid entries and a new build retries the rejected entry',async()=>{
  const entry=(id,code)=>({id,utc:Date.now(),build:'aaa.30',kind:'media-failed',code,facts:{contentBuild:'aaa.30',witnessPaths:10}});
  const bad=entry('bad','invalid-entry'),good=entry('good','no-reusable-source');
  const app=load({'browser-diagnostics':msg=>msg.entries.some(e=>e.id==='bad')?{ok:false,code:'invalid'}:{ok:true}},
    {diagnosticBuild:'aaa.31',localData:{vesperFailureLog:[bad,good]}});
  try{
    await app.evaluate('exportPendingFailures()');
    assert.equal(app.localData.vesperFailureLog[0].exportRejected,'aaa.31');
    assert.equal(app.localData.vesperFailureLog[1].exported,true);
    await app.evaluate('exportPendingFailures()');
    assert.equal(app.sent.filter(m=>m.type==='browser-diagnostics').length,3);
  }finally{app.stopWorker()}
  const next=load({'browser-diagnostics':{ok:true}},{diagnosticBuild:'aaa.32',localData:app.localData});
  try{
    await next.evaluate('exportPendingFailures()');
    assert.equal(next.localData.vesperFailureLog[0].exported,true);
    assert.equal(next.sent[0].entries.length,1);
  }finally{next.stopWorker()}
});

test('diagnostic bursts persist as one bounded batch without losing or exporting secrets', async () => {
  const app=load({'browser-diagnostics':{ok:true}},{diagnosticBuild:'2.0.0-aaa.61'});
  try {
    const result=await app.evaluate(`(async()=>{
      const save=chrome.storage.local.set; let writes=0;
      chrome.storage.local.set=async values=>{if(Object.hasOwn(values,'vesperFailureLog'))writes++;return save(values)};
      const records=await Promise.all(Array.from({length:40},(_,i)=>
        recordFailure('development-step','candidate-checked','https://example.test/private?token=SECRET',undefined,{index:i})));
      return {writes,ids:records.map(item=>item.id)};
    })()`);
    assert.equal(result.writes,1);
    assert.deepEqual(app.localData.vesperFailureLog.map(item=>item.id),Array.from(result.ids));
    assert.equal(app.localData.vesperFailureLog.length,40);
    assert.doesNotMatch(JSON.stringify(app.localData.vesperFailureLog),/SECRET|private/);
    await app.evaluate('exportPendingFailures()');
    assert.equal(app.sent.filter(m=>m.type==='browser-diagnostics').flatMap(m=>m.entries).length,40);
    assert.ok(app.localData.vesperFailureLog.every(item=>item.exported));
  } finally {app.stopWorker();}
});

test('temporary diagnostic failure schedules a worker-surviving retry',async()=>{
  let available=false;
  const app=load({'browser-diagnostics':()=>available?{ok:true}:{ok:false,code:'host-error'}},{diagnosticBuild:'aaa.31'});
  try{
    await app.evaluate("recordFailure('media-failed','no-reusable-source','https://example.test/','blob:x',{witnessPaths:0})");
    await app.evaluate('exportPendingFailures()');
    assert.equal(app.localData.vesperFailureLog[0].exported,undefined);
    assert.equal(await app.evaluate("chrome.alarms.get('vesper-failure-export')")!==undefined,true);
    available=true;
    app.advanceTime(60000);
    await app.evaluate('exportPendingFailures()');
    assert.equal(app.localData.vesperFailureLog[0].exported,true);
  }finally{app.stopWorker()}
});

test('upgrade releases only a legacy zero-byte pause after its native transfer stops', async () => {
  for (const [bytesReceived, result, mayResume] of [
    [0, 'failed', true], [1, 'failed', false], [0, 'complete', false]
  ]) {
    const file = { ...activeDownload(), bytesReceived, paused: true };
    const app = load({ 'browser-transfer': transfer(result) }, { download: file, localData: {
      browserDownloads: { [file.id]: { startTime: file.startTime, transferId: 'legacy-id', stage: 'parked', resumeChrome: true } }
    } });
    await app.recover();
    assert.deepEqual(app.actions, mayResume ? ['native', 'resume'] : ['native']);
    assert.equal(app.sent[0].operation, 'abandon');
    assert.equal(file.paused, !mayResume);
    assert.deepEqual(app.localData.browserDownloads, {});
  }
});

test('upgrade preserves a legacy cleanup receipt while native is unavailable', async () => {
  let reply = { ok: false, code: 'host-missing' };
  const file = { ...activeDownload(), paused: true };
  const app = load({ 'browser-transfer': () => reply }, { download: file, localData: {
    browserDownloads: { [file.id]: { startTime: file.startTime, transferId: 'legacy-id', stage: 'parked', resumeChrome: true } }
  } });
  await app.recover();
  assert.equal(file.paused, true);
  assert.equal(app.localData.browserDownloads[file.id].transferId, 'legacy-id');
  reply = transfer('failed');
  await app.recover();
  assert.equal(file.paused, false);
  assert.deepEqual(app.localData.browserDownloads, {});
});

// ---- Last-Modified as the strong validator (RFC 9110 8.8.2.2), for helpers that accept it

const datedHeaders = (file, extra = {}) => Object.entries({ 'Content-Length': String(file.fileSize), 'Accept-Ranges': 'bytes',
  'Content-Type': 'application/zip', 'Content-Disposition': 'attachment; filename="archive.zip"',
  'Last-Modified': 'Tue, 03 Nov 2026 10:00:00 GMT', Date: 'Thu, 12 Nov 2026 01:00:00 GMT', ...extra })
  .filter(([, value]) => value !== undefined).map(([name, value]) => ({ name, value }));
const observeDated = (app, file, extra) => app.onHeaders({ url: file.url, requestId: 'dated-request', method: 'GET',
  type: 'main_frame', statusCode: 200, responseHeaders: datedHeaders(file, extra) });
const datedProofs = ['etag', 'last-modified'];

// ---- experience: a site that refuses VESPER's own request is not asked again for a while

test('an extension update preserves local outcome history', async () => {
  const app = load();
  const promising = () => app.evaluate(`VesperExperience.promising('files.example', 'takeover')`);
  for (let count = 0; count < 2; count++)
    await app.evaluate(`VesperExperience.note('files.example', 'takeover', 'refused')`);
  assert.equal(await promising(), false);

  await app.install({ reason: 'chrome_update' });
  assert.equal(await promising(), false, 'a browser update changes nothing VESPER learned');

  await app.install({ reason: 'update' });
  assert.equal(await promising(), false);
  assert.doesNotMatch(JSON.stringify(app.localData.vesperExperience), /files\.example|takeover/);
});

test('first-click discovery uses the actual player frame and its HTTP source', async () => {
  const options = { ok: true, data: { choices: [{ index: 0, label: 'Best quality' }] } };
  const app = load({ 'media-options': options });
  const sender = { url: 'https://player.example/embed', tab: { id: 5, url: 'https://example.com/watch' } };
  const result = await app.message({ type: 'media-options', title: 'Example clip',
    pageUrl: 'https://unrelated.example/', playerPageUrl: sender.url, playerUrl: 'https://cdn.example/master.m3u8?key=1' }, sender);
  assert.deepEqual(result, options);
  assert.equal(app.sent.length, 1);
  assert.equal(app.sent[0].url, sender.url);
  assert.equal(app.sent[0].candidates[0].kind, 'hls');
  assert.equal(app.sent[0].pageTitle, 'Example clip');
});

test('feed previews resolve against the selected YouTube, Instagram, and TikTok item URL', async () => {
  const cases = [
    ['https://www.youtube.com/', 'https://www.youtube.com/watch?v=abcdefghijk'],
    ['https://www.instagram.com/', 'https://www.instagram.com/reel/shortcode/'],
    ['https://www.tiktok.com/foryou', 'https://www.tiktok.com/@creator/video/1234567890']
  ];
  for (const [feed, item] of cases) {
    const app = load({ 'media-options': { ok: true } });
    const sender = { url: feed, tab: { id: 12 }, frameId: 0, documentId: 'feed-document' };
    await app.message({ type: 'media-options', pageUrl: item, playerPageUrl: item,
      playerUrl: 'blob:https://www.youtube.com/preview', title: 'Feed preview' }, sender);
    assert.equal(app.sent[0].url, item);
    assert.equal(app.sent[0].pageTitle, 'Feed preview');
  }
});

test('YouTube playlist changes use the live watch URL and omit the previous player source and title', async () => {
  const app = load({ 'media-options': { ok: true } });
  const previous = 'https://www.youtube.com/watch?v=aaaaaaaaaaa&list=RDlist';
  const current = 'https://www.youtube.com/watch?v=bbbbbbbbbbb&list=RDlist';
  await app.message({ type: 'media-options', pageUrl: current, title: 'Previous video',
    playerUrl: 'https://video.example/previous.mp4' }, { url: previous, tab: { id: 5, url: previous } });
  assert.equal(app.sent[0].url, current);
  assert.equal(app.sent[0].candidates, undefined);
  assert.equal(app.sent[0].pageTitle, undefined);
});

test('address-bar fallback sends only the real top-level URL and returns an ordinary scoped format session', async () => {
  const address = 'https://page.example/watch?episode=7&lang=en#part';
  const frame = 'https://player.example/embed/8';
  const token = 'a'.repeat(32);
  let current = address;
  const app = load({
    'media-options': {ok:true,data:{mediaSession:token, title:'Page result', choices:[{index:0,label:'Best'}]}},
    'media-select': {ok:true,results:[{status:'queued'}]}
  }, {currentTab:id=>({id,url:current})});
  const sender = {url:frame,tab:{id:5,url:address},frameId:1,documentId:'fallback'};
  const scope = {pageUrl:frame,playerUrl:'blob:https://player.example/abc',playerKey:'player-1',generation:1};
  try {
    const result = await app.message({type:'media-options',addressBarFallback:true,...scope,
      title:'Wrong player title',resourceUrls:['https://wrong.example/old.mp4']},sender);
    assert.equal(result.ok,true);
    assert.equal(result.data.mediaSession,token);
    const request = app.sent.find(message=>message.type==='media-options');
    assert.equal(request.url,address);
    assert.equal(request.urlOnly,true);
    for (const key of ['mediaAuth','hostCredentials','candidates','pageTitle','playbackFingerprints','firstVerifiedFormat'])
      assert.equal(request[key],undefined);
    assert.equal(app.sent.some(message=>message.type==='media-select'),false);
    const select = {type:'media-select',...scope,mediaSession:token,formatChoice:0,mode:'queue',serviceWorkerPlayback:true};
    current = 'https://page.example/watch?episode=9';
    assert.equal((await app.message(select,sender)).code,'expired-selection');
    assert.equal(app.sent.some(message=>message.type==='media-select'),false);
    current = address;
    assert.equal((await app.message(select,sender)).ok,true);
    assert.equal(app.sent.filter(message=>message.type==='media-select').length,1);
  } finally {app.stopWorker();}
});

test('address-bar fallback refuses prefetch, private windows, changed addresses and blocked hosts', async () => {
  const address = 'https://page.example/watch?episode=7';
  for (const mode of ['prefetch','private','changed','blocked']) {
    const app = load(mode==='blocked' ? {hello:{ok:true,data:{siteRules:{neverCaptureHosts:['page.example']}}}} : {},
      {currentTab:id=>({id,url:mode==='changed'?'https://page.example/other':address})});
    try {
      const sender = {url:address,tab:{id:5,url:address,incognito:mode==='private'},frameId:0,documentId:'fallback'};
      const reply = await app.message({type:'media-options',addressBarFallback:true,prefetch:mode==='prefetch',
        pageUrl:address,playerUrl:'',playerKey:'player-1',generation:1},sender);
      assert.equal(reply.ok,false,mode);
      assert.equal(app.sent.some(message=>message.type==='media-options'),false,mode);
    } finally {app.stopWorker();}
  }
});

test('native collection picker uses the supplied same-frame URL and rejects another origin', async () => {
  const app = load({ 'media-review-open': { ok: true } });
  const home = 'https://www.youtube.com/';
  const page = home + 'watch?v=abcdefghijk&list=PLexample';
  const sender = { url: home, tab: { id: 5, url: home }, frameId: 0, documentId: 'collection' };
  assert.equal((await app.message({ type: 'native-picker', pageUrl: page, title: 'Playlist' }, sender)).ok, true);
  assert.equal(app.sent.at(-1).type, 'media-review-open');
  assert.equal(app.sent.at(-1).url, page);
  assert.equal(app.sent.at(-1).reviewCollection, undefined);
  const mix = home + 'watch?v=abcdefghijk&list=RDabcdefghijk';
  assert.equal((await app.message({ type: 'native-picker', pageUrl: mix, title: 'Mix', reviewCollection: true }, sender)).ok, true);
  assert.equal(app.sent.at(-1).url, mix);
  assert.equal(app.sent.at(-1).reviewCollection, true);
  const count = app.sent.length;
  for (const url of ['https://other.example/playlist', 'javascript:alert(1)', 'https://user@www.youtube.com/playlist'])
    assert.equal((await app.message({ type: 'native-picker', pageUrl: url }, sender)).code, 'invalid');
  assert.equal(app.sent.length, count);
});

test('lost review opening acknowledgement only reconciles the original request', async () => {
  const page = 'https://www.youtube.com/watch?v=abcdefghijk&list=RDabcdefghijk';
  const sender = { url: page, tab: { id: 5, url: page }, frameId: 0 };
  const app = load({'media-review-open':{ok:false,code:'timeout'},'media-review-status':{ok:true,code:'review-opened'}});
  try {
    const reply = await app.message({type:'native-picker',pageUrl:page,reviewCollection:true},sender);
    assert.equal(reply.code,'review-opened');
    assert.deepEqual(app.sent.map(m=>m.type),['media-review-open','media-review-status']);
    assert.equal(app.sent[0].id,app.sent[1].id);
    assert.equal(app.sent[1].url,undefined);
    assert.equal(app.sent.some(isBrowserSubmission),false);
  } finally {app.stopWorker();}
});

test('format cache does not reuse collection metadata for another playlist containing the same video', async () => {
  const app = load({ 'media-options': message => ({ ok: true, data: {
    choices: [{ index: 0, label: 'Best quality' }], collectionUrl: message.url, hasRelatedCollection: true
  } }) });
  const first = 'https://www.youtube.com/watch?v=abcdefghijk&list=PLfirst';
  const second = 'https://www.youtube.com/watch?v=abcdefghijk&list=PLsecond';
  const sender = { url: first, tab: { id: 5, url: first }, frameId: 0, documentId: 'collection' };
  const options = pageUrl => app.message({ type: 'media-options', pageUrl, playerPageUrl: pageUrl, generation: 1 }, sender);
  assert.equal((await options(first)).data.collectionUrl, first);
  assert.equal((await options(second)).data.collectionUrl, second);
  assert.equal((await options(second)).data.collectionUrl, second);
  assert.equal(app.sent.filter(message => message.type === 'media-options').length, 2);
});

test('a blob player only receives its declared manifest from its current frame and page', async () => {
  const app = load({ 'media-options': checkedSource() });
  const previous = 'https://example.com/first';
  const current = 'https://example.com/second';
  const sender = { url: previous, tab: { id: 5, url: previous }, documentId: 'main-document' };
  const changedAt = Date.now();
  const observe = (url, documentId = 'main-document') => app.onMedia({
    url, documentId, frameId: 0, tabId: 5, method: 'GET', statusCode: 200, type: 'xmlhttprequest', timeStamp: changedAt
  });
  await Promise.all([observe('https://cdn.example/first.m3u8'), observe('https://cdn.example/second.m3u8'),
    observe('https://cdn.example/iframe.m3u8', 'iframe-document')]);
  await app.message({ type: 'media-options', pageUrl: current, playerPageUrl: current,
    playerUrl: 'blob:https://example.com/video', manifestUrl: 'https://cdn.example/second.m3u8',
    generation: 1, mediaChangedAt: changedAt }, sender);
  assert.deepEqual([...app.sent[0].candidates.map(c => c.url)], ['https://cdn.example/second.m3u8']);
  await app.message({ type: 'media-options', pageUrl: current, playerPageUrl: current,
    playerUrl: 'blob:https://example.com/video', manifestUrl: 'https://cdn.example/iframe.m3u8',
    generation: 1, mediaChangedAt: changedAt }, sender);
  assert.equal(app.sent[1].candidates.length, 0);
});

// A verified exact-source reply from VESPER: a five-minute media session with real choices.
const checkedSource = (seconds = 61, detail = '720p MP4') => ({ ok: true, data: { mediaSession: 'a'.repeat(32),
  duration: seconds, choices: [{ index: 0, label: 'Best quality', detail }] } });
const onlyExactChecks = app => app.sent.every(message => message.type === 'media-source-options' && message.candidates.length === 1);

test('development diagnostics cannot interrupt direct or observed media discovery', async () => {
  const page = 'https://example.com/watch/42';
  const sender = { url: page, tab: { id: 7 }, frameId: 2, documentId: 'active-player' };
  const changedAt = Date.now();
  for (const objectBacked of [false, true]) {
    const app = load({ 'media-options': checkedSource(), 'media-source-options': checkedSource() },
      { diagnosticBuild: '2.0.0-aaa.61' });
    try {
      const url = objectBacked ? 'https://cdn.example.com/video/playlist.m3u8' : 'https://cdn.example.com/video.mp4';
      await app.onMedia({ url, tabId: 7, frameId: 2, documentId: sender.documentId,
        method: 'GET', statusCode: 200, type: 'xmlhttprequest', timeStamp: changedAt });
      const result = await app.message({ type: 'media-options', pageUrl: page, playerPageUrl: page,
        playerUrl: objectBacked ? 'blob:https://example.com/player' : url,
        playerKey: 'player-1', generation: 3, playerPlaying: true, mediaChangedAt: changedAt }, sender);
      assert.equal(result.ok, true, JSON.stringify(result));
      assert.ok(result.data.choices?.length || result.data.sourceChoices?.length);
    } finally { app.stopWorker(); }
  }
});

test('a blob player confirms even a single inferred manifest; VESPER checks only that exact source', async () => {
  const app = load({ 'media-options': { ok: true }, 'media-source-options': checkedSource() });
  const page = 'https://example.com/watch/42';
  const sender = { url: page, tab: { id: 7 }, frameId: 2, documentId: 'active-player' };
  const changedAt = Date.now();
  await app.onMedia({ url: 'https://cdn.example.com/video/playlist.m3u8', tabId: 7, frameId: 2,
    documentId: 'active-player', method: 'GET', statusCode: 200, type: 'xmlhttprequest', timeStamp: changedAt + 100,
    responseHeaders: [{ name: 'Content-Type', value: 'application/vnd.apple.mpegurl' }] });

  const message = { type: 'media-options', pageUrl: page, playerPageUrl: page,
    playerUrl: 'blob:https://example.com/player', generation: 3, playerPlaying: true, mediaChangedAt: changedAt };
  const options = await app.message(message, sender);

  assert.equal(options.data.sourceChoices.length, 1);
  assert.match(options.data.sourceChoices[0].label, /^1:01 · 720p · HLS · 1 format$/);
  assert.equal(app.sent.length, 1);
  assert.ok(onlyExactChecks(app), 'only the one-source check may receive an inferred candidate');
  assert.deepEqual([...app.sent[0].candidates.map(candidate => candidate.url)],
    ['https://cdn.example.com/video/playlist.m3u8']);
  const selected = await app.message({ type: 'media-source-select', sourceChoice: options.data.sourceChoices[0].token,
    pageUrl: page, generation: 3, playerUrl: message.playerUrl }, sender);
  assert.equal(selected.data.choices[0].label, 'Best quality');
  assert.equal(app.sent.length, 1, 'the verified reply is reused when the user confirms');
});

test('the muted-loop hint only travels with the selected direct video', async () => {
  const app = load({ 'media-options': { ok: true } });
  const page = 'https://example.com/demo';
  const sender = { url: page, tab: { id: 18 }, frameId: 0, documentId: 'demo-player' };
  const url = 'https://cdn.example.com/demo.mp4';
  await app.message({ type: 'media-options', pageUrl: page, playerPageUrl: page,
    playerUrl: url, mutedLoop: true }, sender);
  assert.equal(app.sent[0].candidates[0].url, url);
  assert.equal(app.sent[0].candidates[0].mutedLoop, true);

  await app.message({ type: 'media-options', pageUrl: page, playerPageUrl: page,
    playerUrl: 'https://cdn.example.com/master.m3u8', mutedLoop: true }, sender);
  assert.equal(app.sent[1].candidates[0].mutedLoop, undefined);

  await app.message({ type: 'media-options', pageUrl: page, playerPageUrl: page,
    playerUrl: url, mutedLoop: true }, { ...sender, frameId: 1 });
  assert.equal(app.sent[2].candidates[0].mutedLoop, undefined);
});

test('an Instagram blob player can choose a complete browser-observed video response', async () => {
  const app = load({ 'media-options': request => request.candidates.length
    ? { ok: true } : { ok: false, code: 'no-media' }, 'media-source-options': checkedSource(15) });
  const page = 'https://www.instagram.com/reel/abc123/';
  const sender = { url: page, tab: { id: 19 }, frameId: 0, documentId: 'instagram-player' };
  const changedAt = Date.now();
  const mediaUrl = 'https://scontent.cdninstagram.com/v/t50.2886-16/video.mp4?signature=short-lived';
  await app.onMedia({ url: mediaUrl, tabId: 19, frameId: 0, documentId: sender.documentId,
    method: 'GET', statusCode: 200, type: 'xmlhttprequest', timeStamp: changedAt + 100,
    responseHeaders: [{ name: 'Content-Type', value: 'video/mp4' }] });

  const message = { type: 'media-options', pageUrl: page, playerPageUrl: page,
    playerUrl: 'blob:https://www.instagram.com/player', generation: 4, playerPlaying: true, mediaChangedAt: changedAt };
  const options = await app.message(message, sender);
  assert.equal(options.ok, true);
  assert.equal(options.data.sourceChoices.length, 1);
  assert.equal(JSON.stringify(options.data.sourceChoices).includes('signature='), false);
  assert.equal(options.data.sourceChoices[0].label, '0:15 · 720p · MP4 · 1 format');
  assert.match(options.data.sourceChoices[0].detail, /MP4/);
  assert.equal(app.sent.length, 2);
  assert.equal(app.sent[0].candidates.length, 0);
  assert.equal(app.sent[1].type, 'media-source-options');

  // Another response for the same URL should not invalidate the menu already on screen.
  await app.onMedia({ url: mediaUrl, tabId: 19, frameId: 0, documentId: sender.documentId,
    method: 'GET', statusCode: 200, type: 'xmlhttprequest', timeStamp: changedAt + 200,
    responseHeaders: [{ name: 'Content-Type', value: 'video/mp4' }] });
  const selected = await app.message({ type: 'media-source-select', sourceChoice: options.data.sourceChoices[0].token,
    pageUrl: page, generation: 4, playerUrl: message.playerUrl }, sender);
  assert.equal(app.sent[1].candidates[0].url, mediaUrl);
  assert.equal(selected.ok, true);
  assert.equal(app.sent.length, 2);
});

// ---- experience: which of two capable routes is asked first for a single-video page

function singleVideoPlayer(app, page) {
  const sender = { url: page, tab: { id: 21 }, frameId: 0, documentId: 'video-document' };
  return async generation => {
    const changedAt = Date.now();
    await app.onMedia({ url: 'https://cdn.example.com/video.mp4', tabId: 21, frameId: 0, documentId: sender.documentId,
      method: 'GET', statusCode: 200, type: 'media', timeStamp: changedAt,
      responseHeaders: [{ name: 'Content-Type', value: 'video/mp4' }] });
    const before = app.sent.length;
    const reply = await app.message({ type: 'media-options', pageUrl: page, playerPageUrl: page, playerUrl: 'blob:player',
      generation, playerKey: 'player-1', playerPlaying: true, mediaChangedAt: changedAt }, sender);
    return { reply, asked: app.sent.slice(before).map(message => message.type) };
  };
}

test('an exact current ranged player is verified before the specialist and falls back on a miss', async () => {
  const page = 'https://www.tiktok.com/@example/video/1234567';
  const url = 'https://cdn.example.com/current.mp4';
  for (const code of ['ok', 'no-media', 'rate-limited']) {
    const app = load({ 'media-range-options': code === 'ok' ? checkedSource(15) : {ok:false,code},
      'media-options': checkedSource(15) });
    const sender = {url:page,tab:{id:121},frameId:0,documentId:'exact-range-document'};
    const changedAt = Date.now();
    try {
      await app.onMedia({url,tabId:121,frameId:0,documentId:sender.documentId,method:'GET',statusCode:206,
        type:'media',timeStamp:changedAt,responseHeaders:responseHeaders({
          'Content-Type':'video/mp4','Content-Range':'bytes 0-999/700000','Content-Length':'1000','ETag':'"v1"'})});
      const reply = await app.message({type:'media-options',pageUrl:page,playerPageUrl:page,playerUrl:url,
        generation:4,playerKey:'player-1',playerPlaying:true,mediaChangedAt:changedAt}, sender);
      assert.equal(app.sent[0].type, 'media-range-options');
      if (code === 'no-media') {
        assert.equal(app.sent.at(-1).type, 'media-options');
        assert.equal(reply.ok, true);
      } else if (code === 'rate-limited') {
        assert.equal(reply.code, 'rate-limited');
        assert.equal(app.sent.some(request => request.type === 'media-options'), false);
      } else {
        assert.equal(reply.ok, true);
        assert.equal(app.sent.some(request => request.type === 'media-options'), false);
      }
    } finally { app.stopWorker(); }
  }
});
test('shared observed discovery cancels only when its last subscriber leaves', async () => {
  let finish;
  const app = load({
    'media-source-options': () => new Promise(resolve => { finish = resolve; }),
    'media-discovery-cancel': () => { finish?.({ok:false,code:'cancelled'}); return {ok:true}; }
  });
  try {
    const start = name => app.evaluate(`globalThis.${name} = new AbortController();
      verifyObservedSource({url:'https://cdn.example.test/video.mp4',kind:'direct'},{
      auth:{},pageUrl:'https://example.test/video',title:'Fixture',tab:42,
      verificationScope:'42|doc|player',signal:${name}.signal})`);
    const first = start('firstSubscriber'), second = start('secondSubscriber');
    for(let i=0;!finish&&i<20;i++) await new Promise(resolve=>setImmediate(resolve));
    assert.ok(finish);
    assert.equal(app.sent.filter(m=>m.type==='media-source-options').length,1);
    app.evaluate('firstSubscriber.abort()');
    assert.equal((await first).code,'cancelled');
    assert.equal(app.sent.filter(m=>m.type==='media-discovery-cancel').length,0);
    app.evaluate('secondSubscriber.abort()');
    assert.equal((await second).code,'cancelled');
    for(let i=0;!app.sent.some(m=>m.type==='media-discovery-cancel')&&i<20;i++) await new Promise(resolve=>setImmediate(resolve));
    const controls = app.sent.filter(m=>m.type==='media-discovery-cancel');
    assert.equal(controls.length,1);
    assert.equal(controls[0].operationId,app.sent.find(m=>m.type==='media-source-options').id);
    assert.equal(app.evaluate('observedFlights.size'),0);
    assert.equal(app.evaluate('mediaPrefetchCache.size'),0);
  } finally {app.stopWorker();}
});

test('winning page lookup cancels its losing observed-source hedge', async () => {
  let finishPage, finishSource;
  const app=load({
    'media-options':()=>new Promise(resolve=>{finishPage=resolve;}),
    'media-source-options':()=>new Promise(resolve=>{finishSource=resolve;}),
    'media-discovery-cancel':()=>{finishSource?.({ok:false,code:'cancelled'});return {ok:true};}
  });
  try {
    const result=singleVideoPlayer(app,'https://www.dailymotion.com/video/x123abc')(4);
    for(let i=0;!finishSource&&i<40;i++) await new Promise(resolve=>setTimeout(resolve,25));
    assert.ok(finishPage);
    assert.ok(finishSource,'the bounded hedge started');
    finishPage({ok:true,data:{choices:[{index:0,label:'720p'}]}});
    assert.equal((await result).reply.ok,true);
    for(let i=0;!app.sent.some(m=>m.type==='media-discovery-cancel')&&i<20;i++) await new Promise(resolve=>setImmediate(resolve));
    const controls=app.sent.filter(m=>m.type==='media-discovery-cancel');
    assert.equal(controls.length,1);
    assert.equal(controls[0].operationId,app.sent.find(m=>m.type==='media-source-options').id);
  } finally {app.stopWorker();}
});


test('a slow social page verdict is read before any CDN lookup', async () => {
  for (const code of ['no-media', 'protected']) {
    let finishPage;
    const app = load({
      'media-options': () => new Promise(resolve => { finishPage = resolve; }),
      'media-source-options': () => checkedSource(15)
    });
    try {
      const play = singleVideoPlayer(app, 'https://www.tiktok.com/@example/video/1234567');
      const result = play(4);
      for (let i = 0; !finishPage && i < 20; i++) await new Promise(resolve => setImmediate(resolve));
      assert.ok(finishPage);
      assert.deepEqual(app.sent.map(request => request.type), ['media-options']);
      finishPage({ok:false,code});
      const { reply } = await result;
      if (code === 'protected') {
        assert.equal(reply.code, 'protected');
        assert.equal(app.sent.length, 1);
      } else {
        assert.ok(reply.ok && reply.data.sourceChoices.length === 1);
        assert.deepEqual(app.sent.map(request => request.type), ['media-options', 'media-source-options']);
      }
    } finally { app.stopWorker(); }
  }
});

test('ambiguous traffic choices do not teach that an adapter is broken', async () => {
  const verified = { ok: true, data: { choices: [{ index: 0, label: '720p', container: 'MP4' }], durationSeconds: 30 } };
  const app = load({ 'media-options': { ok: false, code: 'no-media', message: 'Nothing found.' }, 'media-source-options': verified });
  const play = singleVideoPlayer(app, 'https://www.tiktok.com/@example/video/1234567');

  for (const generation of [4, 5]) {
    const { asked } = await play(generation);
    assert.equal(asked[0], 'media-options', 'the page lookup is asked first while it has not proven unhelpful');
    assert.ok(asked.includes('media-source-options'));
  }
  const third = await play(6);
  assert.equal(third.asked.includes('media-options'), true, 'ambiguous traffic is not independent proof that the adapter failed');
  assert.ok(third.asked.includes('media-source-options'));
  assert.equal(third.reply.ok, true);
  assert.doesNotMatch(JSON.stringify(app.localData.vesperExperience || {}), /tiktok|example/);
});

test('the refused page lookup is still asked when the player traffic gives nothing, and success restores its place', async () => {
  const resolved = { ok: true, data: { choices: [{ index: 0, label: 'Best quality' }] } };
  const app = load({ 'media-options': resolved, 'media-source-options': { ok: false, code: 'no-media', message: 'Not media.' } });
  for (let count = 0; count < 2; count++)
    await app.evaluate(`VesperExperience.note('www.tiktok.com', 'page-lookup-v3', 'refused')`);
  const play = singleVideoPlayer(app, 'https://www.tiktok.com/@example/video/1234567');

  const first = await play(4);
  assert.equal(first.asked[0], 'media-source-options');
  assert.equal(first.asked.at(-1), 'media-options');
  assert.equal(first.reply.data.choices[0].label, 'Best quality');
  assert.equal(await app.evaluate(`VesperExperience.promising('www.tiktok.com', 'page-lookup-v3')`), true);

  const second = await play(5);
  assert.deepEqual(second.asked, ['media-options']);
});

test('learned traffic-first route cannot bypass a protected or blocked source', async () => {
  for (const code of ['protected','blocked','rate-limited','desktop-version-mismatch']) {
    const app = load({'media-options': {ok:true,data:{choices:[{index:0,label:'Best'}]}},
      'media-source-options':{ok:false,code}});
    try {
      for(let i=0;i<2;i++) await app.evaluate(`VesperExperience.note('www.tiktok.com','page-lookup-v3','refused')`);
      const {reply,asked}=await singleVideoPlayer(app,'https://www.tiktok.com/@example/video/1234567')(4);
      assert.equal(reply.code,code);
      assert.ok(!asked.includes('media-options'));
    } finally {app.stopWorker();}
  }
});

test('TikTok and reels show resolved formats before offering recently observed streams', async () => {
  for (const page of ['https://www.tiktok.com/@example/video/1234567', 'https://www.instagram.com/reel/abc123/']) {
    const reply = { ok: true, data: { choices: [{ index: 0, label: 'Best quality' }] } };
    const app = load({ 'media-options': reply });
    const sender = { url: page, tab: { id: 21 }, frameId: 0, documentId: 'video-document' };
    const changedAt = Date.now();
    for (const name of ['preview.mp4', 'other.mp4'])
      await app.onMedia({ url: `https://cdn.example.com/${name}`, tabId: 21, frameId: 0, documentId: sender.documentId,
        method: 'GET', statusCode: 200, type: 'media', timeStamp: changedAt,
        responseHeaders: [{ name: 'Content-Type', value: 'video/mp4' }] });

    const options = await app.message({ type: 'media-options', pageUrl: page, playerPageUrl: page,
      playerUrl: 'blob:player', generation: 4, playerPlaying: true, mediaChangedAt: changedAt }, sender);
    assert.equal(options.data.choices[0].label, 'Best quality');
    assert.equal(options.data.sourceChoices, undefined);
    assert.equal(app.sent.length, 1);
    assert.equal(app.sent[0].url, page);
    assert.equal(app.sent[0].candidates.length, 0);
  }
});

test('explicit TikTok first-format request does not cache or replace full comparison', async () => {
  const page = 'https://www.tiktok.com/@fixture/video/7234567890123456789';
  const sender = { url: page, tab: { id: 21 }, frameId: 0, documentId: 'video-document' };
  const app = load({'media-options':message=>({ok:true,data:{
    provider:'tiktok',mediaId:'7234567890123456789',
    choices:[{index:0,label:message.firstVerifiedFormat?'1280p · H264':'Best quality'}],
    ...(message.firstVerifiedFormat?{hasMoreUnverifiedFormats:true}:{})
  }})});
  try {
    const input={type:'media-options',pageUrl:page,playerPageUrl:page,playerUrl:'blob:player',
      generation:4,playerKey:'player-1',playerPlaying:true,mediaChangedAt:Date.now(),multiplePlayers:false};
    const first=await app.message({...input,firstVerifiedFormat:true},sender);
    assert.equal(first.data.hasMoreUnverifiedFormats,true);
    assert.equal(app.sent.filter(m=>m.type==='media-options').length,1);
    const full=await app.message({...input,refresh:true},sender);
    assert.equal(full.data.choices[0].label,'Best quality');
    assert.equal(full.data.hasMoreUnverifiedFormats,undefined);
    assert.equal(app.sent.filter(m=>m.type==='media-options').length,2);
    assert.equal(app.sent.filter(m=>m.type==='media-options')[1].firstVerifiedFormat,undefined);
    const repeated=await app.message({...input,firstVerifiedFormat:true},sender);
    assert.equal(repeated.data.hasMoreUnverifiedFormats,true);
    assert.equal(app.sent.filter(m=>m.type==='media-options').length,3);
  } finally {app.stopWorker();}
});

test('social feed playback and prefetch never initiate format probes', async () => {
  for (const page of ['https://www.tiktok.com/foryou', 'https://www.instagram.com/']) {
    const app = load({ 'media-options': checkedSource() });
    const sender = { url: page, tab: { id: 41 }, frameId: 0, documentId: 'feed-document' };
    try {
      await app.onMedia({ url: 'https://cdn.example.com/playing.mp4', tabId: 41, frameId: 0,
        documentId: sender.documentId, method: 'GET', statusCode: 200, type: 'media',
        timeStamp: Date.now(), responseHeaders: [{ name: 'Content-Type', value: 'video/mp4' }] });
      await app.message({ type: 'media-element', watching: true }, sender);
      const reply = await app.message({ type: 'media-options', prefetch: true, pageUrl: page,
        playerPageUrl: page, playerUrl: 'blob:' + page, generation: 1 }, sender);
      assert.equal(reply.data.prefetchSkipped, true);
      assert.equal(app.sent.length, 0, page);
    } finally { app.stopWorker(); }
  }
});

test('social page refusal ends the click without probing observed CDN neighbours', async () => {
  for (const code of ['blocked', 'rate-limited', 'site-refused', 'sign-in', 'browser-context']) {
    const app = load({ 'media-options': { ok: false, code }, 'media-source-options': checkedSource() });
    const page = 'https://www.tiktok.com/@example/video/1234567890';
    const sender = { url: page, tab: { id: 42 }, frameId: 0, documentId: 'refusal-document' };
    try {
      const changedAt = Date.now();
      await app.onMedia({ url: 'https://cdn.example.com/neighbor.mp4', tabId: 42, frameId: 0,
        documentId: sender.documentId, method: 'GET', statusCode: 200, type: 'media',
        timeStamp: changedAt, responseHeaders: [{ name: 'Content-Type', value: 'video/mp4' }] });
      const reply = await app.message({ type: 'media-options', pageUrl: page, playerPageUrl: page,
        playerUrl: 'blob:' + page, generation: 2, playerPlaying: true, mediaChangedAt: changedAt }, sender);
      assert.equal(reply.code, code);
      assert.deepEqual(app.sent.map(request => request.type), ['media-options'], code);
    } finally { app.stopWorker(); }
  }
});

test('a social CDN refusal stops the remaining observed-source checks after one click', async () => {
  const app = load({ 'media-options': { ok: false, code: 'no-media' },
    'media-source-options': { ok: false, code: 'site-refused' } });
  const page = 'https://www.instagram.com/reel/example/';
  const sender = { url: page, tab: { id: 43 }, frameId: 0, documentId: 'cdn-refusal-document' };
  try {
    const changedAt = Date.now();
    for (const name of ['first.mp4', 'second.mp4'])
      await app.onMedia({ url: `https://cdn.example.com/${name}`, tabId: 43, frameId: 0,
        documentId: sender.documentId, method: 'GET', statusCode: 200, type: 'media',
        timeStamp: changedAt, responseHeaders: [{ name: 'Content-Type', value: 'video/mp4' }] });
    const reply = await app.message({ type: 'media-options', pageUrl: page, playerPageUrl: page,
      playerUrl: 'blob:' + page, generation: 2, playerPlaying: true, mediaChangedAt: changedAt }, sender);
    assert.equal(reply.code, 'site-refused');
    assert.deepEqual(app.sent.map(request => request.type), ['media-options', 'media-source-options']);
  } finally { app.stopWorker(); }
});

test('a paused or ended blob player can use its recent manifest after a late click', async () => {
  const app = load({ 'media-options': { ok: true }, 'media-source-options': checkedSource() });
  const page = 'https://video.example/watch/demo';
  const sender = { url: page, tab: { id: 29 }, frameId: 0, documentId: 'late-click-doc' };
  const changedAt = Date.now();
  await app.onMedia({ url: 'https://cdn.video.example/live/master.m3u8', tabId: 29,
    frameId: 0, documentId: sender.documentId, method: 'GET', statusCode: 200, type: 'xmlhttprequest',
    timeStamp: changedAt + 200, responseHeaders: [{ name: 'Content-Type', value: 'application/vnd.apple.mpegurl' }] });
  app.advanceTime(60_000);

  const result = await app.message({ type: 'media-options', pageUrl: page, playerPageUrl: page,
    playerUrl: 'blob:https://video.example/player', generation: 4, playerPlaying: false, playerHasMedia: true,
    mediaChangedAt: changedAt }, sender);
  assert.equal(result.ok, true);
  assert.equal(result.data?.sourceChoices?.length, 1);
  assert.equal(result.data.sourceChoices[0].label, '1:01 · 720p · HLS · 1 format');
});

test('a manifest observed long ago still serves a late click while the page is open', async () => {
  const app = load({ 'media-options': { ok: true }, 'media-source-options': checkedSource(2400) });
  const page = 'https://video.example/watch/long';
  const sender = { url: page, tab: { id: 31 }, frameId: 0, documentId: 'long-doc' };
  const changedAt = Date.now();
  await app.onMedia({ url: 'https://cdn.video.example/vod/master.m3u8', tabId: 31,
    frameId: 0, documentId: sender.documentId, method: 'GET', statusCode: 200, type: 'xmlhttprequest',
    timeStamp: changedAt + 200, responseHeaders: [{ name: 'Content-Type', value: 'application/vnd.apple.mpegurl' }] });
  app.advanceTime(25 * 60_000);
  const result = await app.message({ type: 'media-options', pageUrl: page, playerPageUrl: page,
    playerUrl: 'blob:https://video.example/player', generation: 2, playerPlaying: true, mediaChangedAt: changedAt }, sender);
  assert.equal(result.data?.sourceChoices?.length, 1);
  assert.match(result.data.sourceChoices[0].label, /^40:00 · 720p · HLS/);
});

test('a manifest refreshed after playback starts is available to a later picker click', async () => {
  const app = load({ 'media-options': { ok: true }, 'media-source-options': checkedSource(2400) });
  const page = 'https://video.example/watch/refreshed';
  const sender = { url: page, tab: { id: 32 }, frameId: 0, documentId: 'refreshed-doc' };
  const changedAt = Date.now();
  app.advanceTime(30_000);
  await app.onMedia({ url: 'https://cdn.video.example/vod/master.m3u8', tabId: 32,
    frameId: 0, documentId: sender.documentId, method: 'GET', statusCode: 200, type: 'xmlhttprequest',
    timeStamp: changedAt + 30_000,
    responseHeaders: [{ name: 'Content-Type', value: 'application/vnd.apple.mpegurl' }] });
  const result = await app.message({ type: 'media-options', pageUrl: page, playerPageUrl: page,
    playerUrl: 'blob:https://video.example/player', generation: 3, playerPlaying: true,
    mediaChangedAt: changedAt }, sender);
  assert.equal(result.data?.sourceChoices?.length, 1);
  assert.match(result.data.sourceChoices[0].label, /^40:00 · 720p · HLS/);
});

test('an extensionless manifest is observed only for the watched tab and gets an exact check', async () => {
  const app = load({ 'media-source-options': checkedSource() });
  const page = 'https://video.example/watch/demo';
  const sender = { url: page, tab: { id: 33 }, frameId: 0, documentId: 'content-type-doc' };
  const changedAt = Date.now();
  const url = 'https://cdn.video.example/play?id=42';
  try {
    await app.message({ type: 'media-element', watching: true }, sender);
    assert.deepEqual([...app.manifestWatchers.keys()], [33]);
    await app.manifestWatchers.get(33)({ url, tabId: 33, frameId: 0, documentId: sender.documentId,
      method: 'GET', statusCode: 200, type: 'xmlhttprequest', timeStamp: changedAt,
      responseHeaders: [{ name: 'Content-Type', value: 'application/vnd.apple.mpegurl' }] });
    const result = await app.message({ type: 'media-options', pageUrl: page, playerPageUrl: page,
      playerUrl: 'blob:https://video.example/player', generation: 1, playerPlaying: true, mediaChangedAt: changedAt }, sender);
    assert.equal(result.data?.sourceChoices?.length, 1);
    assert.ok(onlyExactChecks(app));
    assert.equal(app.sent[0].candidates[0].url, url);
  } finally {
    app.stopWorker();
  }
});

test('revoking sign-in before confirming an inferred source sends a fresh unsigned check', async () => {
  const app = load({ 'media-options': { ok: false, code: 'no-media' }, 'media-source-options': checkedSource() },
    { signInPermission: true });
  const page = 'https://www.instagram.com/reel/example/';
  const sender = { url: page, tab: { id: 34, url: page }, frameId: 0, documentId: 'signed-source-doc' };
  const changedAt = Date.now();
  const playerUrl = 'blob:https://www.instagram.com/player';
  await app.onMedia({ url: 'https://cdn.example/stream.m3u8', tabId: 34, frameId: 0, documentId: sender.documentId,
    method: 'GET', statusCode: 200, type: 'xmlhttprequest', timeStamp: changedAt });
  const options = await app.message({ type: 'media-options', pageUrl: page, playerPageUrl: page,
    playerUrl, generation: 1, playerPlaying: true, mediaChangedAt: changedAt }, sender);
  assert.equal(app.sent.at(-1).authorized, true);
  await app.setPrefs({ useSignIn: false });
  const selected = await app.message({ type: 'media-source-select', sourceChoice: options.data.sourceChoices[0].token,
    pageUrl: page, playerUrl, generation: 1 }, sender);
  assert.equal(selected.ok, true);
  assert.equal(app.sent.filter(request => request.type === 'media-source-options').length, 2);
  assert.equal(app.sent.at(-1).mediaAuth, undefined);
});

test('when no candidate verifies, the picker reports the specific refusal instead of asking to play', async () => {
  const app = load({ 'media-options': { ok: true }, 'media-source-options': { ok: false, code: 'sign-in', message: 'Sign in.' } });
  const page = 'https://video.example/watch/private';
  const sender = { url: page, tab: { id: 32 }, frameId: 0, documentId: 'private-doc' };
  const changedAt = Date.now();
  await app.onMedia({ url: 'https://cdn.video.example/private/master.m3u8', tabId: 32,
    frameId: 0, documentId: sender.documentId, method: 'GET', statusCode: 200, type: 'xmlhttprequest',
    timeStamp: changedAt + 100, responseHeaders: [{ name: 'Content-Type', value: 'application/vnd.apple.mpegurl' }] });
  const result = await app.message({ type: 'media-options', pageUrl: page, playerPageUrl: page,
    playerUrl: 'blob:https://video.example/player', generation: 2, playerPlaying: true, mediaChangedAt: changedAt }, sender);
  assert.equal(result.ok, false);
  assert.equal(result.code, 'sign-in');
});

test('evidence strength orders verification: an element-requested, typed manifest near the change goes first', async () => {
  const app = load({});
  const rank = app.evaluate('rankObservedSources');
  const changedAt = 1_000_000;
  const ranked = rank([
    { url: 'https://a.example/late.mp4', kind: 'direct', mime: 'video/mp4', wholeRepresentation: true, seen: changedAt + 14_000 },
    { url: 'https://a.example/x', kind: 'hls', typedManifest: true, requestType: 'xmlhttprequest', seen: changedAt + 400 },
    { url: 'https://a.example/clip.mp4', kind: 'direct', mime: 'video/mp4', wholeRepresentation: true, requestType: 'media', seen: changedAt + 100 }
  ], changedAt);
  assert.deepEqual([...ranked.map(source => source.url)],
    ['https://a.example/x', 'https://a.example/clip.mp4', 'https://a.example/late.mp4']);
});

test('the active player can recover its observed manifest during a late click', async () => {
  const page = 'https://video.example/watch/episode-2';
  const sender = { url: page, tab: { id: 35 }, frameId: 2, documentId: 'episode-2-doc' };
  const manifestUrl = 'https://cdn.video.example/episode-2/master.m3u8';
  const app = load({ 'media-options': { ok: true, data: { choices: [{ index: 0, label: 'Best quality' }] } } });
  const changedAt = Date.now();
  await app.onMedia({ url: manifestUrl, tabId: 35, frameId: 2, documentId: sender.documentId,
    method: 'GET', statusCode: 200, type: 'xmlhttprequest', timeStamp: changedAt - 10_000,
    responseHeaders: [{ name: 'Content-Type', value: 'application/vnd.apple.mpegurl' }] });
  app.advanceTime(25 * 60_000);

  const result = await app.message({ type: 'media-options', pageUrl: page, playerPageUrl: page,
    playerUrl: 'blob:https://video.example/player', manifestUrl, generation: 7,
    playerPlaying: true, mediaChangedAt: changedAt, playerFacts: { durationSeconds: 720, height: 1080 } }, sender);

  assert.equal(result.ok, true);
  const request = app.sent.find(message => message.type === 'media-options');
  assert.equal(request.candidates[0].url, manifestUrl);
  assert.equal(app.sent.some(message => message.type === 'media-source-options'), false);
});

test('an attached playlist can predate playback and a typed playlist keeps its observed kind', async () => {
  const page = 'https://embed.example/player';
  const url = 'https://cdn.example/asset-123456/master.m3u8';
  const opaqueUrl = 'https://cdn.example/asset-123456/read';
  const sender = { url: page, tab: { id: 35 }, frameId: 2, documentId: 'preloaded-player' };
  const app = load({ 'media-options': { ok: true, data: { choices: [{ index: 0, label: 'Best quality' }] } } });
  const changedAt = Date.now();
  const response = { url, tabId: 35, frameId: 2, documentId: sender.documentId,
    method: 'GET', statusCode: 200, type: 'xmlhttprequest', timeStamp: changedAt - 45_000 };
  await app.onMedia({ ...response, responseHeaders: [{ name: 'Content-Type', value: 'application/vnd.apple.mpegurl' }] });
  const request = { type: 'media-options', pageUrl: page, playerPageUrl: page, playerPlaying: true,
    playerUrl: 'blob:https://embed.example/player', manifestUrl: url, generation: 8, mediaChangedAt: changedAt };
  await app.message(request, sender);
  assert.equal(app.sent.find(message => message.type === 'media-options').candidates.length, 0);
  await app.message({ ...request, manifestOnPlayer: true }, sender);
  const candidate = app.sent.filter(message => message.type === 'media-options').at(-1).candidates[0];
  assert.equal(candidate.url, url);
  assert.equal(candidate.kind, 'hls');
  assert.equal(candidate.mimeType, 'application/vnd.apple.mpegurl');

  await app.onMedia({ ...response, url: opaqueUrl, timeStamp: changedAt - 10_000,
    responseHeaders: [{ name: 'Content-Type', value: 'application/dash+xml' }] });
  await app.message({ ...request, manifestUrl: opaqueUrl }, sender);
  const typed = app.sent.filter(message => message.type === 'media-options').at(-1).candidates[0];
  assert.equal(typed.url, opaqueUrl);
  assert.equal(typed.kind, 'dash');
});

test('a direct JSON-LD hint does not suppress observed playlist discovery for a blob player', async () => {
  const page = 'https://embed.example/player';
  const sender = { url: page, tab: { id: 35 }, frameId: 2, documentId: 'player-with-preview' };
  const manifest = 'https://cdn.example/asset-123456/master.m3u8';
  const preview = 'https://cdn.example/preview.mp4';
  const app = load({ 'media-source-options': { ok: true, data: { choices: [{ index: 0, label: 'Best quality' }] } } });
  const changedAt = Date.now();
  for (const [url, mime, timeStamp] of [[manifest, 'application/vnd.apple.mpegurl', changedAt],
    [preview, 'video/mp4', changedAt - 10_000]]) {
    await app.onMedia({ url, tabId: 35, frameId: 2, documentId: sender.documentId,
      method: 'GET', statusCode: 200, type: 'xmlhttprequest', timeStamp, responseHeaders: [{ name: 'Content-Type', value: mime }] });
  }
  await app.message({ type: 'media-options', pageUrl: page, playerPageUrl: page, playerPlaying: true,
    playerUrl: 'blob:https://embed.example/player', manifestUrl: preview, generation: 8, mediaChangedAt: changedAt }, sender);
  assert.equal(app.sent.find(message => message.type === 'media-source-options').candidates[0].url, manifest);
  assert.equal(app.sent.flatMap(message => message.candidates || []).some(candidate => candidate.url === preview), false);
});

test('an observed manifest from another document or frame is not reused for this player', async () => {
  const page = 'https://video.example/watch/current';
  const sender = { url: page, tab: { id: 36 }, frameId: 2, documentId: 'current-doc' };
  const staleManifest = 'https://cdn.video.example/watch/old.m3u8';
  const app = load({ 'media-options': { ok: true, data: { choices: [{ index: 0, label: 'Best quality' }] } } });
  for (const [frameId, documentId, url] of [
    [2, 'old-doc', staleManifest], [3, 'current-doc', 'https://cdn.video.example/frame.m3u8']
  ]) {
    await app.onMedia({ url, tabId: 36, frameId, documentId, method: 'GET', statusCode: 200,
      type: 'xmlhttprequest', timeStamp: Date.now(),
      responseHeaders: [{ name: 'Content-Type', value: 'application/vnd.apple.mpegurl' }] });
  }

  const result = await app.message({ type: 'media-options', pageUrl: page, playerPageUrl: page,
    playerUrl: 'blob:https://video.example/player', manifestUrl: staleManifest, manifestOnPlayer: true, generation: 8,
    playerPlaying: true, mediaChangedAt: Date.now(), playerFacts: { durationSeconds: 120 } }, sender);

  assert.equal(result.ok, true);
  assert.deepEqual([...app.sent.find(message => message.type === 'media-options').candidates], []);
  assert.equal(app.sent.some(message => message.type === 'media-source-options'), false);
});

test('verified playback facts exclude a trailer and label the remaining source choices', async () => {
  const page = 'https://video.example/watch/movie';
  const sender = { url: page, tab: { id: 37 }, frameId: 0, documentId: 'movie-doc' };
  const changedAt = Date.now();
  const sources = [
    ['https://cdn.video.example/trailer.m3u8', 30, 1080, true],
    ['https://cdn.video.example/720.m3u8', 720, 720, false],
    ['https://cdn.video.example/main.m3u8', 720, 1080, true]
  ];
  const verified = new Map(sources.map(([url, duration, height, hasAudio]) => [url, {
    ok: true,
    data: { mediaSession: 'a'.repeat(32), duration, height, hasAudio, hasVideo: true,
      choices: [{ index: 0, label: 'Best quality', detail: `${height}p · H.264${hasAudio ? ' + AAC' : ''}` }] }
  }]));
  const app = load({ 'media-options': { ok: false, code: 'no-media' },
    'media-source-options': request => verified.get(request.candidates[0].url) });
  for (const [url] of sources) {
    await app.onMedia({ url, tabId: 37, frameId: 0, documentId: sender.documentId,
      method: 'GET', statusCode: 200, type: 'xmlhttprequest', timeStamp: changedAt + 100,
      responseHeaders: [{ name: 'Content-Type', value: 'application/vnd.apple.mpegurl' }] });
  }

  const result = await app.message({ type: 'media-options', pageUrl: page, playerPageUrl: page,
    playerUrl: 'blob:https://video.example/player', generation: 9, playerPlaying: true,
    mediaChangedAt: changedAt, playerFacts: { durationSeconds: 720, height: 1080 } }, sender);

  assert.deepEqual([...result.data.sourceChoices.map(choice => choice.label)], [
    '12:00 · 1080p · audio + video · HLS · 1 format',
    '12:00 · 720p · video only · HLS · 1 format'
  ]);
  assert.equal(result.data.verifiedSources, true);
  assert.equal(result.data.choices, undefined, 'the player facts rank choices but do not select a stream');

  const unknown = app.evaluate(`VesperMediaEvidence.mediaFacts({ ok: true, data: {
    duration: 60, choices: [{ index: 0, label: 'Best quality', detail: 'HLS' }] } })`);
  assert.equal(unknown.hasAudio, undefined);
  assert.equal(unknown.hasVideo, undefined);
  const explicitTrackList = app.evaluate(`VesperMediaEvidence.mediaFacts({ ok: true, data: {
    audioTracks: [{ kind: 'audio' }], choices: [{ detail: 'audio not confirmed' }] } })`);
  assert.equal(explicitTrackList.hasAudio, true);
  assert.equal(app.evaluate('VesperMediaEvidence.trackLabel(VesperMediaEvidence.mediaFacts({ data: { choices: [] } }))'), '');
  const live = app.evaluate(`VesperMediaEvidence.mediaFacts({ data: { isLive: true,
    choices: [{ detail: '1080p H.264 with audio' }] } })`);
  assert.equal(live.live, true);
  assert.equal(live.hasAudio, true);
  assert.equal(live.hasVideo, true);
});

test('WebM initialization fragments and numbered chunks do not become source choices', async () => {
  const page = 'https://video.example/watch/movie';
  const sender = { url: page, tab: { id: 37 }, frameId: 0, documentId: 'webm-doc' };
  const app = load({ 'media-options': { ok: false, code: 'no-media' }, 'media-source-options': checkedSource() });
  const urls = ['init-0.1080p.vp9.webm', 'chunk-0-00001.1080p.vp9.webm']
    .map(file => 'https://cdn.video.example/movie.webm/' + file);
  for (const url of urls) {
    await app.onMedia({ url, tabId: 37, frameId: 0, documentId: sender.documentId,
      method: 'GET', statusCode: 200, type: 'xmlhttprequest',
      responseHeaders: responseHeaders({ 'Content-Type': 'video/webm', 'Content-Length': '47000' }) });
  }
  const reply = await app.message(videoOptionsMessage(page, { playerUrl: 'blob:https://video.example/player',
    playerHasMedia: true, playerFacts: { durationSeconds: 634, kind: 'video' } }), sender);
  assert.equal(reply.ok, false);
  assert.equal(app.sent.some(request => request.candidates?.some(candidate => urls.includes(candidate.url))), false);
});

test('a page lookup cannot offer a two-second preview for a long current player', async () => {
  const app = load({ 'media-options': { ok: true, data: { duration: 2, choices: [{ index: 0, label: 'MP4' }] } } });
  const result = await app.message(videoOptionsMessage(videoPage, { playerFacts: { durationSeconds: 86, kind: 'video' } }), videoSender);
  assert.equal(result.ok, false);
  assert.equal(result.code, 'source-changed');
});

test('an unverified 185-byte MP4 is not offered for a playing video', async () => {
  const page = 'https://video.example/watch/movie';
  const url = 'https://cdn.video.example/header.mp4';
  const sender = { url: page, tab: { id: 37 }, frameId: 0, documentId: 'short-response' };
  const app = load({ 'media-source-options': { ok: true, data: { choices: [{ index: 0, label: 'MP4', sizeBytes: 185 }] } } });
  await app.onMedia({ url, tabId: 37, frameId: 0, documentId: sender.documentId, method: 'GET',
    statusCode: 200, type: 'xmlhttprequest', timeStamp: Date.now(),
    responseHeaders: responseHeaders({ 'Content-Type': 'video/mp4', 'Content-Length': '185' }) });
  const reply = await app.message(videoOptionsMessage(page, {
    playerUrl: 'blob:https://video.example/player', playerHasMedia: true, mediaChangedAt: Date.now(),
    playerFacts: { durationSeconds: 5.5, kind: 'video' }
  }), sender);
  assert.equal(reply.ok, false);
  assert.equal(reply.data?.sourceChoices, undefined);
  assert.equal(reply.data?.browserBodyAvailable, undefined);
  assert.equal(app.sent.filter(request => request.type === 'media-source-options').length, 1);
});

test('source verification checks at most five exact URLs', async () => {
  const page = 'https://video.example/watch/long-list';
  const sender = { url: page, tab: { id: 38 }, frameId: 0, documentId: 'long-list-doc' };
  const changedAt = Date.now();
  const app = load({ 'media-options': { ok: false, code: 'no-media' },
    'media-source-options': checkedSource() });
  for (let index = 0; index < 7; index++) {
    await app.onMedia({ url: `https://cdn.video.example/${index}.m3u8`, tabId: 38, frameId: 0,
      documentId: sender.documentId, method: 'GET', statusCode: 200, type: 'xmlhttprequest',
      timeStamp: changedAt + index,
      responseHeaders: [{ name: 'Content-Type', value: 'application/vnd.apple.mpegurl' }] });
  }

  await app.message({ type: 'media-options', pageUrl: page, playerPageUrl: page,
    playerUrl: 'blob:https://video.example/player', generation: 10, playerPlaying: true,
    mediaChangedAt: changedAt, playerFacts: { durationSeconds: 61 } }, sender);

  assert.equal(app.sent.filter(message => message.type === 'media-source-options').length, 5);
});

test('known adapter permalinks share identity without merging different episodes or servers', async () => {
  const app = load();
  const identity = app.evaluate('VesperPlayerSource.identity');
  assert.equal(identity('https://old.reddit.com/r/video/comments/abc123/title'),
    identity('https://redd.it/abc123'));
  assert.notEqual(identity('https://redd.it/abc123'), identity('https://v.redd.it/abc123/DASHPlaylist.mpd'));
  assert.equal(identity('https://vimeo.com/channels/staff/12345678/deadbeef'),
    identity('https://player.vimeo.com/video/12345678?h=deadbeef'));
  assert.notEqual(identity('https://vimeo.com/12345678/deadbeef'), identity('https://vimeo.com/12345678/cafebabe'));
  assert.equal(identity('https://www.bilibili.com/video/BV1Q541167Qg?p=1'), 'bilibili:BV1Q541167Qg');
  assert.equal(identity('https://www.bilibili.com/video/BV1Q541167Qg?p=2'), 'bilibili:BV1Q541167Qg:p:2');
  assert.notEqual(identity('https://tube.example/videos/watch/abcdef123456'),
    identity('https://mirror.example/videos/watch/abcdef123456'));
  assert.notEqual(identity('https://tube.example:8443/videos/watch/abcdef123456'),
    identity('https://tube.example/videos/watch/abcdef123456'));
  assert.equal(identity('https://generic.example/watch/abcdef123456'),
    'https://generic.example/watch/abcdef123456');
});

test('an Instagram carousel with multiple observed videos requires the user to choose one', async () => {
  const app = load({ 'media-options': { ok: true }, 'media-source-options': request =>
    checkedSource(10, request.candidates[0].url.includes('first') ? '2.9 MB MP4' : '1.0 MB MP4') });
  const page = 'https://www.instagram.com/p/abc123/';
  const sender = { url: page, tab: { id: 22 }, frameId: 0, documentId: 'instagram-carousel' };
  const changedAt = Date.now();
  const first = 'https://scontent.cdninstagram.com/v/t50.2886-16/first.mp4?sig=one';
  const second = 'https://scontent.cdninstagram.com/v/t50.2886-16/second.mp4?sig=two';
  for (const [url, size, seen] of [[first, 3_000_000, 100], [second, 1_000_000, 200]])
    await app.onMedia({ url, tabId: 22, frameId: 0, documentId: sender.documentId, method: 'GET',
      statusCode: 200, type: 'xmlhttprequest', timeStamp: changedAt + seen,
      responseHeaders: [
        { name: 'Content-Type', value: 'video/mp4' },
        { name: 'Content-Length', value: String(size) }
      ] });

  const message = { type: 'media-options', pageUrl: page, playerPageUrl: page,
    playerUrl: 'blob:https://www.instagram.com/player', generation: 7, playerPlaying: true, mediaChangedAt: changedAt };
  const options = await app.message(message, sender);
  assert.equal(options.data.sourceChoices.length, 2);
  assert.match(options.data.sourceChoices[0].detail, /2\.9 MB/);
  assert.match(options.data.sourceChoices[1].detail, /1\.0 MB/);
  assert.equal(app.sent.length, 2);
  assert.ok(onlyExactChecks(app));

  const selected = await app.message({ type: 'media-source-select', sourceChoice: options.data.sourceChoices[0].token,
    pageUrl: page, generation: 7, playerUrl: message.playerUrl }, sender);
  assert.match(selected.data.choices[0].detail, /2\.9 MB/);
  assert.equal(app.sent.length, 2, 'no second request for an already verified source');
});

test('a late same-frame ad response is not correlated to the active Instagram player', async () => {
  const app = load({ 'media-options': { ok: true } });
  const page = 'https://www.instagram.com/reel/abc123/';
  const sender = { url: page, tab: { id: 23 }, frameId: 0, documentId: 'instagram-active-player' };
  const changedAt = Date.now();
  await app.onMedia({ url: 'https://scontent.cdninstagram.com/ads/ad.mp4?token=not-the-reel', tabId: 23,
    frameId: 0, documentId: sender.documentId, method: 'GET', statusCode: 200, type: 'xmlhttprequest',
    timeStamp: changedAt + 16_000, responseHeaders: [{ name: 'Content-Type', value: 'video/mp4' }] });
  app.advanceTime(16_000);

  const result = await app.message({ type: 'media-options', pageUrl: page, playerPageUrl: page,
    playerUrl: 'blob:https://www.instagram.com/player', generation: 8, playerPlaying: true, mediaChangedAt: changedAt }, sender);
  assert.equal(result.data?.sourceChoices, undefined);
  assert.equal(app.sent[0].candidates.length, 0);
});

test('a late same-frame playlist response is not correlated to the active Instagram player', async () => {
  const app = load({ 'media-options': { ok: true } });
  const page = 'https://www.instagram.com/reel/abc123/';
  const sender = { url: page, tab: { id: 25 }, frameId: 0, documentId: 'instagram-active-player' };
  const changedAt = Date.now();
  await app.onMedia({ url: 'https://scontent.cdninstagram.com/ads/ad.m3u8', tabId: 25, frameId: 0,
    documentId: sender.documentId, method: 'GET', statusCode: 200, type: 'xmlhttprequest',
    timeStamp: changedAt + 16_000,
    responseHeaders: [{ name: 'Content-Type', value: 'application/vnd.apple.mpegurl' }] });
  app.advanceTime(16_000);

  const result = await app.message({ type: 'media-options', pageUrl: page, playerPageUrl: page,
    playerUrl: 'blob:https://www.instagram.com/player', generation: 9, playerPlaying: true, mediaChangedAt: changedAt }, sender);
  assert.equal(result.data?.sourceChoices, undefined);
  assert.equal(app.sent[0].candidates.length, 0);
});

test('a partial video range is not offered as a complete Instagram source', async () => {
  const app = load({ 'media-options': checkedSource() });
  const page = 'https://www.instagram.com/reel/abc123/';
  const sender = { url: page, tab: { id: 20 }, frameId: 0, documentId: 'instagram-range-player' };
  const changedAt = Date.now();
  await app.onMedia({ url: 'https://scontent.cdninstagram.com/v/t50.2886-16/video.mp4', tabId: 20,
    frameId: 0, documentId: sender.documentId, method: 'GET', statusCode: 206, type: 'xmlhttprequest',
    timeStamp: changedAt + 100, responseHeaders: [
      { name: 'Content-Type', value: 'video/mp4' },
      { name: 'Content-Range', value: 'bytes 0-999/5000' },
      { name: 'Content-Length', value: '1000' }
    ] });

  const result = await app.message({ type: 'media-options', pageUrl: page, playerPageUrl: page,
    playerUrl: 'blob:https://www.instagram.com/player', generation: 5, playerPlaying: true, mediaChangedAt: changedAt }, sender);
  assert.equal(result.ok, true);
  assert.equal(result.data?.sourceChoices, undefined);
  assert.equal(app.sent[0].candidates.length, 0);
  assert.equal(app.sent.length, 1, 'partial media must not be probed as a complete file');

  const completeApp = load({ 'media-options': { ok: false, code: 'no-media' }, 'media-source-options': checkedSource(5) });
  const completeSender = { url: page, tab: { id: 21 }, frameId: 0, documentId: 'instagram-full-range-player' };
  await completeApp.onMedia({ url: 'https://scontent.cdninstagram.com/v/t50.2886-16/video.mp4', tabId: 21,
    frameId: 0, documentId: completeSender.documentId, method: 'GET', statusCode: 206, type: 'xmlhttprequest',
    timeStamp: changedAt + 200, responseHeaders: [
      { name: 'Content-Type', value: 'video/mp4' },
      { name: 'Content-Range', value: 'bytes 0-4999/5000' },
      { name: 'Content-Length', value: '5000' }
    ] });
  const full = await completeApp.message({ type: 'media-options', pageUrl: page, playerPageUrl: page,
    playerUrl: 'blob:https://www.instagram.com/player', generation: 6, playerPlaying: true, mediaChangedAt: changedAt }, completeSender);
  assert.equal(full.data.sourceChoices.length, 1);
});

test('an unfamiliar page with multiple players cannot substitute page-wide formats for the current player', async () => {
  const app = load({ 'media-options': checkedSource(15), 'media-source-options': {ok:false, code:'source-unavailable'} });
  const page = 'https://media.example.com/feed';
  const source = 'https://media.example.com/current.mp4';
  const sender = {url:page, tab:{id:81}, frameId:0, documentId:'multi-player-document'};
  const request = {type:'media-options', pageUrl:page, playerPageUrl:page, playerUrl:source, playerKey:'player-1',
    generation:5, playerHasMedia:true, mediaChangedAt:Date.now()};
  try {
    assert.equal((await app.message(request, sender)).ok, true);
    const result = await app.message({...request, multiplePlayers:true}, sender);
    assert.equal(result.code, 'source-unavailable');
    assert.deepEqual(app.sent.map(message => message.type), ['media-options', 'media-source-options']);
    assert.equal(app.sent[1].candidates[0].url, source);
  } finally { app.stopWorker(); }
});

for (const mime of ['video/mp4', 'video/webm', 'audio/webm', 'audio/mp4']) {
  test(`${mime} with a strong range validator gets full-file verification`, async () => {
    const app = load({ 'media-options': {ok:false, code:'no-media'}, 'media-range-options': checkedSource(15) });
    const page='https://www.instagram.com/reel/ranged/', url='https://cdn.example.com/opaque-video';
    const sender={url:page,tab:{id:81},frameId:0,documentId:'ranged-document'};
    const changedAt=Date.now();
    const request={type:'media-options',pageUrl:page,playerPageUrl:page,playerUrl:'blob:https://www.instagram.com/current',
      generation:5,playerPlaying:true,mediaChangedAt:changedAt};
    try {
      await app.onMedia({url,tabId:81,frameId:0,documentId:sender.documentId,method:'GET',statusCode:206,
        type:'xmlhttprequest',timeStamp:changedAt,responseHeaders:[
          {name:'Content-Type',value:mime},{name:'Content-Range',value:'bytes 0-999/700000'},
          {name:'Content-Length',value:'1000'},{name:'ETag',value:'"original"'}]});
      const result=await app.message(request,sender);
      assert.equal(result.data.sourceChoices.length,1);
      const check=app.sent.find(message=>message.type==='media-range-options');
      assert.equal(check.candidates[0].mimeType,mime);
      assert.equal(check.candidates[0].observedLength,700000);
      assert.equal(check.candidates[0].observedETag,'"original"');
      assert.equal(check.candidates[0].url,url);
      assert.equal(app.sent.some(message=>message.type==='media-source-options'),false);
      const selected=await app.message({...request,type:'media-source-select',sourceChoice:result.data.sourceChoices[0].token},sender);
      assert.equal(selected.ok,true);
    } finally {app.stopWorker();}
  });
}

test('a single witnessed slice can propose a full resource while contradictory ranges stay blocked',async()=>{
  const page='https://www.instagram.com/reel/ranged/', base='https://cdn.example.com/asset.mp4?signature=abc%2Fdef';
  const sender={url:page,tab:{id:81},frameId:0,documentId:'query-range-document'};
  const changedAt=Date.now(), urls=[base+'&bytestart=0&byteend=999',base+'&bytestart=1000&byteend=1999'];
  const hash=async url=>Buffer.from(await webcrypto.subtle.digest('SHA-256',new TextEncoder().encode(url))).toString('hex');
  for(const scenario of ['verified','one-witness','changed-tag','wrong-offset','other-document','changed-after-picker',
    'query-200','query-200-different-tags','query-200-incorrect-length','query-200-replaced']){
    const app=load({'media-options':{ok:false,code:'no-media'},'media-range-options':checkedSource(15)});
    try {
      async function report(i,tag,at=changedAt){
        const querySlice = scenario.startsWith('query-200');
        await app.onMedia({url:urls[i],tabId:81,frameId:0,documentId:scenario==='other-document'&&i===1?'other':sender.documentId,
          method:'GET',statusCode:querySlice ? 200 : 206,type:'xmlhttprequest',timeStamp:at,responseHeaders:[
            {name:'Content-Type',value:'video/mp4'},
            ...(!querySlice ? [{name:'Content-Range',value:scenario==='wrong-offset'&&i===1?'bytes 2000-2999/700000'
              :'bytes '+(i*1000)+'-'+(i*1000+999)+'/700000'}] : []),
            {name:'Content-Length',value:scenario==='query-200-incorrect-length'&&i===1?'999':'1000'},{name:'ETag',value:tag}]});
      }
      await report(0,'"v1"');await report(1,['changed-tag','query-200-different-tags'].includes(scenario)?'"v2"':'"v1"');
      const request={type:'media-options',pageUrl:page,playerPageUrl:page,playerUrl:'blob:https://www.instagram.com/current',
        generation:5,playerKey:'p',playerPlaying:true,mediaChangedAt:changedAt,
        playerResourceFingerprints:await Promise.all((scenario==='one-witness'?urls.slice(0,1):urls).map(hash))};
      const result=await app.message(request,sender);
      const checks=app.sent.filter(m=>m.type==='media-range-options');
      if(['changed-tag','wrong-offset'].includes(scenario)){
        assert.equal(checks.length,0,scenario);
        assert.equal(result.ok,false,scenario);
        continue;
      }
      assert.equal(checks.length,1);
      assert.equal(checks[0].candidates[0].url,base);
      const querySlice = scenario.startsWith('query-200');
      assert.equal(checks[0].candidates[0].observedETag, querySlice ? undefined : '"v1"');
      assert.equal(checks[0].candidates[0].observedLength,querySlice ? undefined : 700000);
      assert.equal(checks[0].candidates[0].observedMinimumLength,
        querySlice ? (scenario === 'query-200-incorrect-length' ? 1000 : 2000) : undefined);
      assert.equal(result.data.sourceChoices.length,1);
      if(['changed-after-picker','query-200-replaced'].includes(scenario))await report(1,'"changed"',changedAt+1);
      const selected=await app.message({...request,type:'media-source-select',sourceChoice:result.data.sourceChoices[0].token},sender);
      assert.equal(selected.ok,!['changed-after-picker','query-200-replaced'].includes(scenario),scenario);
    }finally{app.stopWorker()}
  }
});
test('signed media response URLs are removed from session storage after their TTL', async () => {
  const sessionData = {};
  const app = load({}, { sessionData });
  const mediaUrl = 'https://scontent.cdninstagram.com/video.mp4?signature=short-lived';
  const seenAt = Date.now();
  await app.onMedia({ url: mediaUrl, tabId: 24, frameId: 0, documentId: 'instagram-ttl', method: 'GET',
    statusCode: 200, type: 'xmlhttprequest', timeStamp: seenAt,
    responseHeaders: [{ name: 'Content-Type', value: 'video/mp4' }] });
  assert.equal(sessionData['tab:24'].sources[0].url, mediaUrl);

  app.advanceTime(10 * 60_000 + 1000);
  await app.expireSources();
  assert.deepEqual(sessionData['tab:24'].sources, []);
});

test('observed media sources stay under a global session-storage budget', async () => {
  const sessionData = {};
  const now = Date.now();
  for (let tabId = 1; tabId <= 9; tabId++) {
    sessionData[`tab:${tabId}`] = { sources: Array.from({ length: 25 }, (_, index) => ({
      url: `https://cdn.example.com/${tabId}/${index}.mp4`, kind: 'direct', mime: 'video/mp4',
      documentId: `doc-${tabId}`, frameId: 0, seen: now - (225 - ((tabId - 1) * 25 + index)) * 1000
    })) };
  }
  const app = load({}, { sessionData });
  await app.onMedia({ url: 'https://cdn.example.com/newest.mp4', tabId: 10, frameId: 0, documentId: 'doc-10',
    method: 'GET', statusCode: 200, type: 'media', timeStamp: now,
    responseHeaders: [{ name: 'Content-Type', value: 'video/mp4' }] });

  const stored = Object.entries(sessionData).filter(([key]) => /^tab:\d+$/.test(key));
  const sourceCount = stored.reduce((count, [, state]) => count + state.sources.length, 0);
  assert.ok(sourceCount <= 200);
  assert.equal(sessionData['tab:10'].sources.length, 1);
  assert.equal(sessionData['tab:1'].sources.some(source => source.url.endsWith('/0.mp4')), false);
  assert.ok(stored.every(([, state]) => state.sources.length <= 25));
});

test('an ambiguous blob player shows verified, separate stream choices and never a broad lookup', async () => {
  const app = load({ 'media-source-options': request => checkedSource(request.candidates[0].url.includes('video') ? 61 : 15) });
  const page = 'https://example.com/watch/42';
  const sender = { url: page, tab: { id: 7 }, frameId: 2, documentId: 'active-player' };
  const changedAt = Date.now();
  for (const name of ['ad.m3u8?sig=hidden', 'video.m3u8?sig=private'])
    await app.onMedia({ url: `https://cdn.example.com/${name}`, tabId: 7, frameId: 2,
      documentId: 'active-player', method: 'GET', statusCode: 200, type: 'xmlhttprequest',
      timeStamp: changedAt + (name.startsWith('video') ? 200 : 100),
      responseHeaders: [{ name: 'Content-Type', value: 'application/vnd.apple.mpegurl' }] });

  const message = { type: 'media-options', pageUrl: page, playerPageUrl: page,
    playerUrl: 'blob:https://example.com/player', generation: 3, playerPlaying: true, mediaChangedAt: changedAt };
  const options = await app.message(message, sender);

  assert.equal(options.ok, true);
  assert.equal(options.data.sourceChoices.length, 2);
  assert.equal(app.sent.length, 2);
  assert.ok(onlyExactChecks(app));
  assert.equal(JSON.stringify(options.data.sourceChoices).includes('sig='), false);
  assert.equal(JSON.stringify(options.data.sourceChoices).includes('.m3u8'), false);

  const token = options.data.sourceChoices.find(choice => choice.label.startsWith('1:01')).token;
  const selected = await app.message({ type: 'media-source-select', sourceChoice: token, pageUrl: page,
    generation: 3, playerUrl: message.playerUrl }, sender);
  assert.equal(selected.ok, true);
  assert.equal(selected.data.duration, 61);
  assert.equal(app.sent.length, 2);

  const replay = await app.message({ type: 'media-source-select', sourceChoice: token, pageUrl: page,
    generation: 3, playerUrl: message.playerUrl }, sender);
  assert.equal(replay.code, 'expired-selection');
  assert.equal(app.sent.length, 2);

  const reopened = await app.message(message, sender);
  assert.notEqual(reopened.data.sourceChoices[0].token, token);
  const retried = await app.message({ type: 'media-source-select', sourceChoice: reopened.data.sourceChoices[0].token,
    pageUrl: page, generation: 3, playerUrl: message.playerUrl }, sender);
  assert.equal(retried.ok, true);
});

test('source-choice tokens are not restored after a worker restarts', async () => {
  const sessionData = {};
  const app = load({ 'media-source-options': checkedSource() }, { sessionData });
  const page = 'https://example.com/watch/42';
  const sender = { url: page, tab: { id: 7 }, frameId: 2, documentId: 'active-player' };
  const changedAt = Date.now();
  for (const name of ['one.m3u8', 'two.m3u8']) await app.onMedia({ url: `https://cdn.example.com/${name}`,
    tabId: 7, frameId: 2, documentId: 'active-player', method: 'GET', statusCode: 200,
    type: 'xmlhttprequest', timeStamp: changedAt + 100 });
  const message = { type: 'media-options', pageUrl: page, playerPageUrl: page,
    playerUrl: 'blob:https://example.com/player', generation: 4, playerPlaying: true, mediaChangedAt: changedAt };
  const options = await app.message(message, sender);
  const select = token => app.message({ type: 'media-source-select', sourceChoice: token,
    pageUrl: page, generation: 4, playerUrl: message.playerUrl }, sender);

  assert.equal((await select(options.data.sourceChoices[0].token)).ok, true);
  const wrongWorker = load({ 'media-options': { ok: true } }, { sessionData });
  assert.equal((await wrongWorker.message({ type: 'media-source-select', sourceChoice: options.data.sourceChoices[1].token,
    pageUrl: page, generation: 4, playerUrl: message.playerUrl }, sender)).code, 'expired-selection');
  assert.deepEqual(wrongWorker.sent, []);
});

test('source-choice tokens reject mismatched frame, document, page, generation, and player source', async () => {
  const app = load({ 'media-options': { ok: true }, 'media-source-options': checkedSource() });
  const page = 'https://example.com/watch/42';
  const sender = { url: page, tab: { id: 7 }, frameId: 2, documentId: 'active-player' };
  const changedAt = Date.now();
  for (const name of ['one.m3u8', 'two.m3u8']) await app.onMedia({ url: `https://cdn.example.com/${name}`,
    tabId: 7, frameId: 2, documentId: 'active-player', method: 'GET', statusCode: 200,
    type: 'xmlhttprequest', timeStamp: changedAt + 100 });
  const original = { pageUrl: page, playerPageUrl: page, playerUrl: 'blob:https://example.com/player',
    generation: 8, playerPlaying: true, mediaChangedAt: changedAt };
  const invalid = [
    [{ ...sender, frameId: 3 }, { pageUrl: page }],
    [{ ...sender, documentId: 'new-document' }, { pageUrl: page }],
    [sender, { pageUrl: 'https://example.com/watch/99' }],
    [sender, { pageUrl: page, generation: 9 }],
    [sender, { pageUrl: page, playerUrl: 'blob:https://example.com/other' }]
  ];
  for (const [badSender, changes] of invalid) {
    const options = await app.message({ type: 'media-options', ...original }, sender);
    const reply = await app.message({ type: 'media-source-select', sourceChoice: options.data.sourceChoices[0].token,
      pageUrl: page, generation: original.generation, playerUrl: original.playerUrl, ...changes }, badSender);
    assert.equal(reply.code, 'expired-selection');
  }
  assert.ok(onlyExactChecks(app), 'mismatched selections never reach VESPER beyond the exact-source checks');
});

test('direct player evidence observed just before playback metadata is still current', async () => {
  const app = load({ 'media-options': { ok: false, code: 'no-media' } });
  const page = 'https://www.youtube.com/shorts/bbbbbbbbbbb';
  const playerUrl = 'https://video.example/current.mp4';
  const sender = { url: page, tab: { id: 9 }, frameId: 0, documentId: 'current' };
  const seenAt = Date.now();
  await app.onMedia({ url: playerUrl, documentId: 'current', frameId: 0, tabId: 9, method: 'GET', statusCode: 200,
    type: 'media', timeStamp: seenAt, responseHeaders: [{ name: 'Content-Type', value: 'video/mp4' }] });

  const options = await app.message({ type: 'media-options', pageUrl: page, playerPageUrl: page,
    playerUrl, mediaChangedAt: seenAt + 500 }, sender);

  assert.equal(options.ok, true);
  assert.equal(options.data.choices[0].container, 'MP4');
});

test('specific post declaration can verify an observed direct file without assigning it to the player', async () => {
  const page = 'https://www.facebook.com/reel/1234567890';
  const url = 'https://cdn.test/clip.mp4';
  const sender = { url: page, tab: { id: 87 }, frameId: 0, documentId: 'declared-direct' };
  const app = load({ 'media-source-options': checkedSource(15) });
  const changedAt = Date.now();
  try {
    await app.onMedia({ url, tabId: 87, frameId: 0, documentId: sender.documentId, method: 'GET',
      statusCode: 200, type: 'xmlhttprequest', timeStamp: changedAt,
      responseHeaders: [{ name: 'Content-Type', value: 'video/mp4' }] });
    const request = { type: 'media-options', pageUrl: page, playerPageUrl: page, playerUrl: '',
      manifestUrl: url, playerHasMedia: true, generation: 1, mediaChangedAt: changedAt };
    const wrong = await app.message(request, { ...sender, documentId: 'foreign' });
    assert.equal(wrong.code, 'no-reusable-source');
    assert.equal(app.sent.length, 0);
    const generic = 'https://www.facebook.com/';
    const ambiguous = await app.message({ ...request, pageUrl: generic, playerPageUrl: generic }, { ...sender, url: generic });
    assert.equal(ambiguous.code, 'no-reusable-source');
    assert.equal(app.sent.length, 0);
    const reply = await app.message(request, sender);
    assert.equal(reply.ok, true);
    assert.equal(reply.data.sourceChoices.length, 1);
    assert.equal(reply.data.choices, undefined);
    assert.equal(app.sent.length, 1);
    assert.equal(app.sent[0].candidates[0].url, url);
  } finally { app.stopWorker(); }
});

test('generic feed attached declaration requires current document evidence and explicit selection', async () => {
  const page = 'https://www.facebook.com/';
  const url = 'https://cdn.test/opaque-source';
  const sender = { url: page, tab: { id: 88 }, frameId: 0, documentId: 'attached-direct' };
  const app = load({ 'media-source-options': checkedSource(15) });
  const changedAt = Date.now();
  try {
    await app.onMedia({ url, tabId: 88, frameId: 0, documentId: sender.documentId, method: 'GET',
      statusCode: 200, type: 'xmlhttprequest', timeStamp: changedAt,
      responseHeaders: [{ name: 'Content-Type', value: 'video/mp4' }] });
    const request = { type: 'media-options', pageUrl: page, playerPageUrl: page, playerUrl: '',
      manifestUrl: url, manifestOnPlayer: true, playerHasMedia: true, generation: 1, mediaChangedAt: changedAt };
    const wrong = await app.message(request, { ...sender, documentId: 'other' });
    assert.equal(wrong.code, 'no-reusable-source');
    assert.equal(app.sent.length, 0);
    const unbound = await app.message({ ...request, manifestOnPlayer: false }, sender);
    assert.equal(unbound.code, 'no-reusable-source');
    assert.equal(app.sent.length, 0);
    const reply = await app.message(request, sender);
    assert.equal(reply.ok, true);
    assert.equal(reply.data.sourceChoices.length, 1);
    assert.equal(reply.data.choices, undefined);
    assert.equal(app.sent.length, 1);
  } finally { app.stopWorker(); }
});

test('service-worker playback never becomes an HTTP replay or passive prefetch', async () => {
  const page='https://example.com/watch';
  const sender={url:page,tab:{id:90},frameId:0,documentId:'sw-playback'};
  const app=load();
  const request={type:'media-options',pageUrl:page,playerPageUrl:page,playerUrl:'https://example.com/media.mp4',
    playerKey:'player-sw',generation:1,mediaChangedAt:Date.now(),playerHasMedia:true,serviceWorkerPlayback:true};
  try {
    assert.equal((await app.message({...request,prefetch:true},sender)).data.prefetchSkipped,true);
    assert.equal((await app.message(request,sender)).code,'no-reusable-source');
    assert.equal((await app.message({...request,type:'browser-body-media-proof'},sender)).ok,false);
    assert.equal(app.sent.length,0);
  } finally {app.stopWorker();}
});

test('controlled object playback can independently resolve a specific post but never replay its HTTP media',async()=>{
  const page='https://www.youtube.com/watch?v=abcdefghijk';
  const sender={url:page,tab:{id:91},frameId:0,documentId:'sw-post'};
  for(const [provider,id,duration,allowed] of [['youtube','abcdefghijk',61,true],['youtube','wrongvideo1',61,false],
    ['generic','abcdefghijk',61,false],['youtube','abcdefghijk',120,false],['youtube','abcdefghijk',null,false]]){
    const reply=checkedSource(duration);
    Object.assign(reply.data,{provider,mediaId:id});
    const app=load({'media-options':reply,'media-select':{ok:true}});
    const scope={pageUrl:page,playerPageUrl:page,playerUrl:'blob:https://www.youtube.com/player',
      playerKey:'player-1',generation:1,mediaChangedAt:Date.now(),playerHasMedia:true,
      serviceWorkerPlayback:true,playerFacts:{durationSeconds:61,kind:'video',height:720}};
    try{
      assert.equal((await app.message({type:'media-options',...scope,prefetch:true},sender)).data.prefetchSkipped,true);
      const result=await app.message({type:'media-options',...scope},sender);
      assert.equal(result.ok,allowed);
      assert.equal(app.sent[0].candidates,undefined);
      if(allowed){
        const chosen=await app.message({type:'media-select',...scope,mediaSession:reply.data.mediaSession,formatChoice:0,mode:'download'},sender);
        assert.equal(chosen.ok,true);
        const stale=await app.message({type:'media-select',...scope,generation:2,mediaSession:reply.data.mediaSession,formatChoice:0,mode:'download'},sender);
        assert.equal(stale.ok,false);
      }
    }finally{app.stopWorker()}
  }
});

test('controlled X playback offers independently verified sources only after explicit confirmation',async()=>{
  const page='https://x.com/creator/status/123456789',url='https://video.twimg.com/ext_tw_video/123456789/pu/pl/master.m3u8';
  const sender={url:page,tab:{id:92},frameId:0,documentId:'controlled-x'};
  const app=load({'media-source-options':checkedSource(61,'720p MP4 with audio'),'media-select':{ok:true}});
  const scope={pageUrl:page,playerPageUrl:page,playerUrl:'blob:https://x.com/player',playerKey:'player-1',
    generation:1,mediaChangedAt:Date.now(),playerHasMedia:true,serviceWorkerPlayback:true,
    playerFacts:{durationSeconds:61,height:720,kind:'video'},playerFragmentUrls:['https://video.twimg.com/ext_tw_video/123456789/pu/pl/seg.m4s']};
  try{
    await app.onMedia({url,tabId:92,frameId:0,documentId:sender.documentId,method:'GET',statusCode:200,type:'xmlhttprequest',
      timeStamp:scope.mediaChangedAt,responseHeaders:responseHeaders({'Content-Type':'application/vnd.apple.mpegurl'})});
    await app.onMedia({url:'https://video.twimg.com/ext_tw_video/999999999/pu/pl/master.m3u8',tabId:92,frameId:0,documentId:sender.documentId,
      method:'GET',statusCode:200,type:'xmlhttprequest',timeStamp:scope.mediaChangedAt,responseHeaders:responseHeaders({'Content-Type':'application/vnd.apple.mpegurl'})});
    const result=await app.message({type:'media-options',...scope},sender);
    assert.equal(result.ok,true);
    assert.equal(result.data.choices,undefined);
    assert.equal(result.data.sourceChoices.length,1);
    assert.equal(result.data.sourceChoices[0].requiresConfirmation,true);
    assert.equal(result.data.sourceChoices[0].fingerprint,undefined);
    assert.equal(app.sent[0].candidates[0].url,url);
    assert.equal(app.sent.length,1);
    const choice=await app.message({type:'media-source-select',...scope,sourceChoice:result.data.sourceChoices[0].token},sender);
    assert.equal(choice.ok,true);
    assert.equal((await app.message({type:'media-select',...scope,mediaSession:choice.data.mediaSession,formatChoice:0,mode:'download'},sender)).ok,true);
    assert.equal((await app.message({type:'media-select',...scope,generation:2,mediaSession:choice.data.mediaSession,formatChoice:0,mode:'download'},sender)).ok,false);
  }finally{app.stopWorker()}
});

test('controlled Facebook worker candidate requires a lone player, exact duration and explicit confirmation',async()=>{
  const page='https://www.facebook.com/reel/123456789',url='https://cdn.test/movie.mp4?sig=opaque';
  const sender={url:page,tab:{id:93},frameId:0,documentId:'controlled-worker'};
  const app=load({'media-source-options':checkedSource(61,'720p MP4 with audio'),'media-select':{ok:true}});
  const scope={pageUrl:page,playerPageUrl:page,playerUrl:'',playerKey:'player-1',workerMediaSource:true,multiplePlayers:false,
    generation:1,mediaChangedAt:Date.now(),playerHasMedia:true,serviceWorkerPlayback:true,
    playerFacts:{durationSeconds:61,height:720,kind:'video'}};
  try{
    await app.onMedia({url,tabId:93,frameId:0,documentId:sender.documentId,method:'GET',statusCode:200,type:'xmlhttprequest',
      timeStamp:scope.mediaChangedAt,responseHeaders:responseHeaders({'Content-Type':'video/mp4','Content-Length':'900000','ETag':'"v1"'})});
    assert.equal((await app.message({type:'media-options',...scope,multiplePlayers:true},sender)).ok,false);
    const result=await app.message({type:'media-options',...scope},sender);
    assert.equal(result.ok,true);
    assert.equal(result.data.sourceChoices[0].independentConfirmation,true);
    assert.equal((await app.message({type:'media-source-select',...scope,multiplePlayers:true,sourceChoice:result.data.sourceChoices[0].token},sender)).ok,false);
    const selected=await app.message({type:'media-source-select',...scope,sourceChoice:result.data.sourceChoices[0].token},sender);
    assert.equal(selected.ok,true);
    assert.equal((await app.message({type:'media-select',...scope,multiplePlayers:true,mediaSession:selected.data.mediaSession,formatChoice:0,mode:'download'},sender)).ok,false);
    assert.equal((await app.message({type:'media-select',...scope,mediaSession:selected.data.mediaSession,formatChoice:0,mode:'download'},sender)).ok,true);
  }finally{app.stopWorker()}
});

test('shared independent discovery covers unfamiliar object playback and ordinary Facebook worker playback', async () => {
  const url='https://cdn.test/media.mp4?sig=opaque';
  for (const controlled of [true,false]) {
    const page=controlled?'https://unknown-feed.example/watch':'https://www.facebook.com/reel/123456789';
    const sender={url:page,tab:{id:195},frameId:0,documentId:'unknown-object'};
    const app=load({'media-source-options':checkedSource(61,'720p MP4 with audio'),'media-select':{ok:true},
      'media-options':{ok:false,code:'source-changed'}});
    const scope={pageUrl:page,playerPageUrl:page,playerUrl:controlled?'blob:https://unknown-feed.example/player':'',playerKey:'player-1',
      generation:1,mediaChangedAt:Date.now(),playerHasMedia:true,workerMediaSource:!controlled,multiplePlayers:false,
      serviceWorkerPlayback:controlled,playerFacts:{durationSeconds:61,height:720,kind:'video'}};
    try {
      await app.onMedia({url,tabId:195,frameId:0,documentId:sender.documentId,method:'GET',statusCode:200,type:'xmlhttprequest',
        timeStamp:scope.mediaChangedAt,responseHeaders:responseHeaders({'Content-Type':'video/mp4','Content-Length':'900000','ETag':'"v1"'})});
      const result=await app.message({type:'media-options',...scope},sender);
      assert.equal(result.ok,true);
      assert.equal(result.data.choices,undefined);
      const row=result.data.sourceChoices[0];
      assert.equal(row.independentConfirmation,true);
      assert.equal(row.fingerprint,undefined);
      const selected=await app.message({type:'media-source-select',...scope,sourceChoice:row.token},sender);
      assert.equal(selected.ok,true);
      assert.equal((await app.message({type:'media-select',...scope,multiplePlayers:true,mediaSession:selected.data.mediaSession,formatChoice:0,mode:'download'},sender)).ok,false);
      assert.equal((await app.message({type:'media-select',...scope,serviceWorkerPlayback:!controlled,mediaSession:selected.data.mediaSession,formatChoice:0,mode:'download'},sender)).ok,false);
      assert.equal((await app.message({type:'media-select',...scope,mediaSession:selected.data.mediaSession,formatChoice:0,mode:'download'},sender)).ok,true);
      const history=await app.evaluate('VesperExperience.standing("shape:whole","independent-probe-v1")');
      assert.ok(history.verified>0 && history.verified<=1);
      await app.message({type:'media-options',...scope,refresh:true},sender);
      const repeated=await app.evaluate('VesperExperience.standing("shape:whole","independent-probe-v1")');
      assert.ok(repeated.verified<=1,'repeated picker refresh is not a new learning trial');
      assert.doesNotMatch(JSON.stringify(app.localData.vesperExperience || {}), /unknown-feed|sig=opaque/);
    } finally { app.stopWorker(); }
  }
});

test('controlled direct GIF-like playback offers only the independently verified current rendition', async () => {
  const page='https://x.com/fixture/status/123456789', url='https://video.twimg.com/tweet_video/fixture.mp4';
  const sender={url:page,tab:{id:198},frameId:0,documentId:'controlled-gif'};
  const scope={pageUrl:page,playerPageUrl:page,playerUrl:url,playerKey:'player-1',generation:1,
    mediaChangedAt:Date.now(),playerHasMedia:true,multiplePlayers:false,serviceWorkerPlayback:true,
    playerFacts:{durationSeconds:4,height:720,kind:'video'}};
  const app=load({'media-source-options':checkedSource(4),'media-select':{ok:true}});
  try {
    assert.equal((await app.message({type:'media-options',...scope},sender)).ok,false);
    for (const resource of [url,url+'?unrelated=1']) await app.onMedia({
      url:resource,tabId:198,frameId:0,documentId:sender.documentId,method:'GET',statusCode:200,
      type:'media',timeStamp:scope.mediaChangedAt,responseHeaders:responseHeaders({'Content-Type':'video/mp4','Content-Length':'100000'})});
    const result=await app.message({type:'media-options',...scope},sender);
    assert.equal(result.ok,true);
    assert.equal(result.data.choices,undefined);
    assert.equal(result.data.sourceChoices.length,1);
    const choice=result.data.sourceChoices[0];
    assert.equal(choice.independentConfirmation,true);
    assert.deepEqual(app.sent.filter(m=>m.type==='media-source-options').map(m=>m.candidates[0].url),[url]);
    const selected=await app.message({type:'media-source-select',...scope,sourceChoice:choice.token},sender);
    assert.equal(selected.ok,true);
    assert.equal((await app.message({type:'media-select',...scope,multiplePlayers:true,
      mediaSession:selected.data.mediaSession,formatChoice:0,mode:'download'},sender)).ok,false);
    assert.equal((await app.message({type:'media-select',...scope,
      mediaSession:selected.data.mediaSession,formatChoice:0,mode:'download'},sender)).ok,true);
  } finally { app.stopWorker(); }
});

test('a confirmed recovery, not opening the list, changes the next controlled post strategy; the adapter can recover',async()=>{
  const root='https://www.tiktok.com/@fixture/video/', url='https://cdn.example/selected.mp4';
  let id='8123456789123456789';
  const sender={url:root+id,tab:{id:222},frameId:0,documentId:'controlled-recovery'};
  let sourceWorks=true, pageWorks=false, serial=0;
  function nextReply(){const r=checkedSource();r.data.mediaSession=(++serial).toString(16).padStart(32,'0');return r;}
  const app=load({'media-options':()=>pageWorks?{ok:true,data:{...nextReply().data,provider:'tiktok',mediaId:id}}:{ok:false,code:'source-changed'},
    'media-source-options':()=>sourceWorks?nextReply():{ok:false,code:'no-media'}});
  try {
    const start=Date.now();
    await app.onMedia({url,tabId:222,frameId:0,documentId:sender.documentId,method:'GET',statusCode:200,type:'media',timeStamp:start,
      responseHeaders:responseHeaders({'Content-Type':'video/mp4','Content-Length':'1900000','ETag':'"file-1"'})});
    async function attempt(generation,confirm) {
      id='81234567891234567' + (generation < 5 ? '01' : '0'+generation);
      const page=root+id; sender.url=page;
      const scope={pageUrl:page,playerPageUrl:page,playerUrl:url,playerKey:'player-1',generation,mediaChangedAt:start,
        playerHasMedia:true,serviceWorkerPlayback:true,multiplePlayers:false,playerFacts:{kind:'video',durationSeconds:61,height:720}};
      const before=app.sent.length;
      const r=await app.message({...scope,type:'media-options'},sender);
      assert.equal(r.ok,true);
      const asked=app.sent.slice(before).map(req=>req.type);
      if(confirm){
        const row=r.data.sourceChoices[0];
        assert.equal(row.requiresConfirmation,true);
        assert.equal((await app.message({...scope,type:'media-source-select',sourceChoice:row.token},sender)).ok,true);
      }
      return asked;
    }
    const both=['media-options','media-source-options'];
    assert.deepEqual(await attempt(1,false),both);
    assert.deepEqual(await attempt(2,false),both);
    assert.deepEqual(await attempt(3,true),both);
    assert.deepEqual(await attempt(4,true),both);
    assert.deepEqual(await attempt(5,true),both); // two confirmations of post 01 still counted once
    assert.deepEqual(await attempt(6,false),['media-source-options']);
    sourceWorks=false;pageWorks=true;
    assert.deepEqual(await attempt(7,false),['media-source-options','media-options']);
    assert.deepEqual(await attempt(8,false),['media-options']);
    assert.doesNotMatch(JSON.stringify(app.localData.vesperExperience),/tiktok|cdn\.example|812345/);
  } finally {app.stopWorker();}
});


test('controlled player follows a completed browser redirect to the actual CDN and rejects stale or foreign chains', async () => {
  const page='https://www.tiktok.com/@fixture/video/1234567890123456789';
  const origin='https://www.tiktok.com/video/opaque',target='https://v16.tiktokcdn.com/video/current.mp4';
  for(const mode of ['same','foreign-document','foreign-frame','unfinished','redirect-changed','no-redirect','late-old-response']) {
    const sender={url:page,tab:{id:198},frameId:0,documentId:'redirect-document'};
    const now=Date.now(),scope={pageUrl:page,playerPageUrl:page,playerUrl:origin,playerKey:'player-1',generation:1,
      mediaChangedAt:now,playerHasMedia:true,multiplePlayers:false,serviceWorkerPlayback:true,
      playerFacts:{durationSeconds:15.1,height:720,kind:'video'}};
    const app=load({'media-options':{ok:false,code:'source-changed'},'media-source-options':checkedSource(15.1),'media-select':{ok:true}});
    const redirect=(url,destination,id='browser-request',documentId=sender.documentId,frameId=0)=>app.onRedirect({
      url,redirectUrl:destination,requestId:id,tabId:198,documentId,frameId,method:'GET',type:'media',statusCode:302,timeStamp:id==='new-request'?now+2:now});
    const response=(url,id='browser-request')=>app.onMedia({url,requestId:id,tabId:198,documentId:sender.documentId,frameId:0,
      method:'GET',type:'media',statusCode:200,timeStamp:now+1,
      responseHeaders:responseHeaders({'Content-Type':'video/mp4','Content-Length':'500000'})});
    try {
      if(mode==='late-old-response')redirect(origin,target+'?older=1','old-request');
      if(mode!=='no-redirect') redirect(origin,target,'browser-request',
        mode==='foreign-document'?'old-document':sender.documentId,mode==='foreign-frame'?1:0);
      await response(target,mode==='unfinished'?'different-request':'browser-request');
      await response(target+'?neighbor=1','neighbor-request');
      if(mode==='late-old-response')await response(target+'?older=1','old-request');
      const result=await app.message({type:'media-options',...scope},sender);
      const allowed=mode==='same'||mode==='redirect-changed'||mode==='late-old-response';
      assert.equal(result.ok,allowed,mode);
      const probes=app.sent.filter(m=>m.type==='media-source-options');
      assert.deepEqual(probes.map(m=>m.candidates[0].url),allowed?[target]:[],mode);
      if(!allowed)continue;
      assert.equal(result.data.sourceChoices.length,1);
      const selection=await app.message({type:'media-source-select',...scope,sourceChoice:result.data.sourceChoices[0].token},sender);
      assert.equal(selection.ok,true,mode);
      if(mode==='redirect-changed')redirect(origin,target+'?new=1','new-request');
      const submit=await app.message({type:'media-select',...scope,mediaSession:selection.data.mediaSession,formatChoice:0,mode:'download'},sender);
      assert.equal(submit.ok,mode==='same'||mode==='late-old-response',mode);
    }finally{app.stopWorker();}
  }
});

test('completed redirect survives worker suspension, but a new unfinished chain revokes it',async()=>{
  const page='https://www.tiktok.com/@fixture/video/1234567890123456789';
  const origin='https://www.tiktok.com/video/opaque?secret=origin-token';
  const target='https://v16.tiktokcdn.com/video/current.mp4?secret=cdn-token';
  const now=Date.now(),sender={url:page,tab:{id:198},frameId:0,documentId:'redirect-restart'};
  const scope={pageUrl:page,playerPageUrl:page,playerUrl:origin,playerKey:'player-1',generation:1,
    mediaChangedAt:now,playerHasMedia:true,multiplePlayers:false,serviceWorkerPlayback:true,
    playerFacts:{durationSeconds:15.1,height:720,kind:'video'}};
  const replies={'media-options':{ok:false,code:'source-changed'},'media-source-options':checkedSource(15.1),'media-select':{ok:true}};
  const sessionData={};
  const first=load(replies,{sessionData});
  const redirect=(app,id,url,time)=>app.onRedirect({url:origin,redirectUrl:url,requestId:id,tabId:198,
    documentId:sender.documentId,frameId:0,method:'GET',type:'media',statusCode:302,timeStamp:time});
  try{
    redirect(first,'first',target,now);
    await first.onMedia({url:target,requestId:'first',tabId:198,documentId:sender.documentId,frameId:0,
      method:'GET',type:'media',statusCode:200,timeStamp:now+1,
      responseHeaders:responseHeaders({'Content-Type':'video/mp4','Content-Length':'500000'})});
    const stored=sessionData['tab:198'];
    assert.equal(stored.redirects[0].complete,true);
    assert.equal(stored.sources.some(x=>x.url===target),true);
    assert.doesNotMatch(JSON.stringify(stored.redirects),/origin-token|cdn-token/);
  }finally{first.stopWorker();}
  const second=load(replies,{sessionData});
  try{
    const result=await second.message({type:'media-options',...scope},sender);
    assert.equal(result.ok,true);
    assert.equal(result.data.sourceChoices.length,1);
    const selection=await second.message({type:'media-source-select',...scope,sourceChoice:result.data.sourceChoices[0].token},sender);
    assert.equal(selection.ok,true);
    redirect(second,'new',target+'&new=1',now+2);
    const submit=await second.message({type:'media-select',...scope,mediaSession:selection.data.mediaSession,formatChoice:0,mode:'download'},sender);
    assert.equal(submit.ok,false);
    assert.equal(sessionData['tab:198'].redirects[0].complete,false);
  }finally{second.stopWorker();}
  const third=load(replies,{sessionData});
  try{
    assert.equal((await third.message({type:'media-options',...scope},sender)).ok,false);
    assert.equal(third.sent.some(m=>m.type==='media-source-options'),false);
  }finally{third.stopWorker();}
});

test('a pending redirect can finish after worker suspension only with its exact response',async()=>{
  const page='https://www.tiktok.com/@fixture/video/1234567890123456789';
  const origin='https://www.tiktok.com/video/opaque';
  const target='https://v16.tiktokcdn.com/video/current.mp4';
  for(const mode of ['exact','foreign-request','foreign-document','foreign-frame','wrong-target','stale','superseded','overlong']){
    const now=Date.now(),sender={url:page,tab:{id:198},frameId:0,documentId:'pending-redirect'};
    const scope={pageUrl:page,playerPageUrl:page,playerUrl:origin,playerKey:'player-1',generation:1,
      mediaChangedAt:now,playerHasMedia:true,multiplePlayers:false,serviceWorkerPlayback:true,
      playerFacts:{durationSeconds:15.1,height:720,kind:'video'}};
    const replies={'media-options':{ok:false,code:'source-changed'},'media-source-options':checkedSource(15.1)};
    const sessionData={},first=load(replies,{sessionData});
    const redirect=(app,id,url,time)=>app.onRedirect({url:origin,redirectUrl:url,requestId:id,tabId:198,
      documentId:sender.documentId,frameId:0,method:'GET',type:'media',statusCode:302,timeStamp:time});
    try{
      if(mode==='overlong'){
        let from=origin;
        for(let i=1;i<=6;i++){
          const to=i===6?target:target+'?hop='+i;
          first.onRedirect({url:from,redirectUrl:to,requestId:'first',tabId:198,documentId:sender.documentId,
            frameId:0,method:'GET',type:'media',statusCode:302,timeStamp:now+i/10});
          from=to;
        }
      }else redirect(first,'first',target,now);
      await first.evaluate('sourceStorageReady');
      await first.evaluate('sourceWrites.get(198)');
      assert.equal(sessionData['tab:198'].redirects[0].complete,false);
    }finally{first.stopWorker();}
    const second=load(replies,{sessionData});
    try{
      if(mode==='superseded')redirect(second,'new',target+'?new=1',now+2);
      if(mode==='stale')second.advanceTime(31000);
      await second.onMedia({url:mode==='wrong-target'?target+'?other=1':target,
        requestId:mode==='foreign-request'?'other':'first',tabId:198,
        documentId:mode==='foreign-document'?'other':sender.documentId,frameId:mode==='foreign-frame'?1:0,
        method:'GET',type:'media',statusCode:200,timeStamp:now+(mode==='stale'?31000:3),
        responseHeaders:responseHeaders({'Content-Type':'video/mp4','Content-Length':'500000'})});
      const result=await second.message({type:'media-options',...scope},sender);
      assert.equal(result.ok,mode==='exact',mode);
      assert.equal(second.sent.some(m=>m.type==='media-source-options'),mode==='exact',mode);
    }finally{second.stopWorker();}
  }
});

test('controlled login-required page can recover only fresh exact authorized media', async () => {
  const page='https://www.tiktok.com/@fixture/video/7431234567890123456';
  const url='https://cdn.test/current.mp4';
  for(const mode of ['exact','cdn-only','no-cookie','neighbor','stale','foreign','disabled','refused','protected','rate-limit']){
    const now=Date.now(),sender={url:page,tab:{id:198},frameId:0,documentId:'controlled-login'};
    const scope={pageUrl:page,playerPageUrl:page,playerUrl:url,playerKey:'player-1',generation:1,
      mediaChangedAt:now,playerHasMedia:true,multiplePlayers:false,serviceWorkerPlayback:true,
      playerFacts:{durationSeconds:61,height:720,kind:'video'}};
    const code=mode==='refused'?'site-refused':mode==='protected'?'protected':mode==='rate-limit'?'rate-limited':'sign-in';
    const app=load({'media-options':{ok:false,code},'media-source-options':checkedSource(61)},
      {signInPermission:true,prefs:{useSignIn:mode!=='disabled'},cookies:target=>
        mode==='no-cookie'||mode==='cdn-only'&&target!==url?[]:
        [{name:'session',value:'test-value',path:'/',sameSite:'no_restriction'}]});
    try {
      await app.onMedia({url:mode==='neighbor'?url+'?other=1':url,tabId:198,frameId:0,
        documentId:mode==='foreign'?'old-document':sender.documentId,method:'GET',statusCode:200,
        type:'media',timeStamp:mode==='stale'?now-30000:now,
        responseHeaders:responseHeaders({'Content-Type':'video/mp4','Content-Length':'1900000','ETag':'"media"'})});
      const result=await app.message({type:'media-options',...scope},sender);
      const expected=mode==='exact'||mode==='cdn-only';
      assert.equal(result.ok,expected,mode+': '+JSON.stringify(result));
      const probes=app.sent.filter(m=>m.type==='media-source-options');
      assert.deepEqual(probes.map(m=>m.candidates[0].url),expected?[url]:[],mode);
      if(expected)assert.equal(result.data.sourceChoices[0].independentConfirmation,true);
      if(mode==='cdn-only'){
        assert.equal(probes[0].mediaAuth.cookie,undefined);
        assert.equal(probes[0].hostCredentials[0].url,url);
      }
    }finally{app.stopWorker();}
  }
});

test('ordinary signed-in post recovers its exact current resource after a login-required page response', async () => {
  const page='https://www.tiktok.com/@fixture/video/7431234567890123456',url='https://cdn.test/current.mp4';
  for(const mode of ['exact','cdn-only','no-cookie','neighbor','stale','foreign','disabled','refused','protected','rate-limit','multiple']){
    const now=Date.now(),sender={url:page,tab:{id:231},frameId:0,documentId:'ordinary-login'};
    const scope={pageUrl:page,playerPageUrl:page,playerUrl:url,playerKey:'player-1',generation:1,
      mediaChangedAt:now,playerHasMedia:true,multiplePlayers:mode==='multiple',serviceWorkerPlayback:false,
      playerFacts:{durationSeconds:61,height:720,kind:'video'}};
    const code=mode==='refused'?'site-refused':mode==='protected'?'protected':mode==='rate-limit'?'rate-limited':'sign-in';
    const app=load({'media-options':{ok:false,code},'media-source-options':checkedSource(61),'media-select':{ok:true}},
      {signInPermission:true,prefs:{useSignIn:mode!=='disabled'},cookies:target=>
        mode==='no-cookie'||mode==='cdn-only'&&target!==url?[]:
        [{name:'session',value:'test-value',path:'/',sameSite:'no_restriction'}]});
    try {
      await app.onMedia({url:mode==='neighbor'?url+'?other=1':url,tabId:231,frameId:0,
        documentId:mode==='foreign'?'old-document':sender.documentId,method:'GET',statusCode:200,
        type:'media',timeStamp:mode==='stale'?now-30000:now,
        responseHeaders:responseHeaders({'Content-Type':'video/mp4','Content-Length':'1900000','ETag':'"media"'})});
      const result=await app.message({type:'media-options',...scope},sender);
      const probes=app.sent.filter(m=>m.type==='media-source-options');
      const expected=mode==='exact'||mode==='cdn-only';
      assert.deepEqual(probes.map(m=>m.candidates[0].url),expected?[url]:[],mode);
      if(!expected)continue;
      assert.equal(result.ok,true,JSON.stringify(result));
      assert.equal(result.data.browserBodyAvailable,undefined);
      assert.equal(result.data.sourceChoices[0].independentConfirmation,true);
      assert.equal(probes[0].authorized,true);
      const selected=await app.message({...scope,type:'media-source-select',sourceChoice:result.data.sourceChoices[0].token},sender);
      assert.equal(selected.ok,true,JSON.stringify(selected));
      const submitted=await app.message({...scope,type:'media-select',mediaSession:selected.data.mediaSession,formatChoice:0,mode:'download'},sender);
      assert.equal(submitted.ok,true,JSON.stringify(submitted));
    }finally{app.stopWorker();}
  }
});

test('ordinary signed-in playback checks its completed redirect before an unrelated page lookup',async()=>{
  const target='https://cdn.test/verified.mp4';
  for(const page of ['https://www.tiktok.com/@fixture/video/7431234567890123456','https://www.bilibili.com/video/BV1xx411c7mD','https://fixture.example/watch/123456']) for(const mode of ['exact','changed','disabled','no-cookie','foreign','stale','refused']){
    const origin=new URL('/video/opaque',page).href;
    const now=Date.now(),sender={url:page,tab:{id:231},frameId:0,documentId:'ordinary-redirect'};
    const scope={pageUrl:page,playerPageUrl:page,playerUrl:origin,playerKey:'player-1',generation:1,
      mediaChangedAt:now,playerHasMedia:true,multiplePlayers:false,serviceWorkerPlayback:false,
      playerFacts:{durationSeconds:61,height:720,kind:'video'}};
    const app=load({'media-options':{ok:false,code:'site-refused'},
      'media-source-options':mode==='refused'?{ok:false,code:'site-refused'}:checkedSource(61),'media-select':{ok:true}},
      {signInPermission:true,prefs:{useSignIn:mode!=='disabled'},cookies:url=>
        mode!=='no-cookie'&&url===target?[{name:'cdn',value:'fixture',path:'/',sameSite:'no_restriction'}]:[]});
    try{
      const redirect=(id,url,time)=>app.onRedirect({url:origin,redirectUrl:url,requestId:id,tabId:231,
        documentId:sender.documentId,frameId:0,method:'GET',type:'media',statusCode:302,timeStamp:time});
      const seen=mode==='stale'?now-30000:now;
      redirect('first',target,seen);
      await app.onMedia({url:target,requestId:'first',tabId:231,documentId:mode==='foreign'?'old-document':sender.documentId,
        frameId:0,method:'GET',statusCode:200,type:'media',timeStamp:seen+1,
        responseHeaders:responseHeaders({'Content-Type':'video/mp4','Content-Length':'1900000','ETag':'"media"'})});
      const result=await app.message({...scope,type:'media-options'},sender);
      const attempted=['exact','changed','refused'].includes(mode), success=['exact','changed'].includes(mode);
      assert.equal(result.ok,success,mode+': '+JSON.stringify(result));
      assert.equal(app.sent.some(m=>m.type==='media-options'),!attempted,mode);
      const probes=app.sent.filter(m=>m.type==='media-source-options');
      assert.deepEqual(probes.map(m=>m.candidates[0].url),attempted?[target]:[],mode);
      if(!success)continue;
      assert.equal(probes[0].hostCredentials[0].url,target);
      const token=result.data.sourceChoices[0].token;
      if(mode==='changed')redirect('new',target+'?changed=1',now+3);
      const selected=await app.message({...scope,type:'media-source-select',sourceChoice:token},sender);
      assert.equal(selected.ok,mode!=='changed',mode);
      if(selected.ok){
        const submitted=await app.message({...scope,type:'media-select',mediaSession:selected.data.mediaSession,formatChoice:0,mode:'download'},sender);
        assert.equal(submitted.ok,true,JSON.stringify(submitted));
      }
    }finally{app.stopWorker();}
  }
});

test('controlled direct playback may resolve the exact post without replaying the player URL', async () => {
  const id='1234567890123456789',page='https://www.tiktok.com/@fixture/video/'+id;
  const sender={url:page,tab:{id:198},frameId:0,documentId:'controlled-direct'};
  const scope={pageUrl:page,playerPageUrl:page,playerUrl:'https://www.tiktok.com/media/controlled.mp4',
    playerKey:'player-1',generation:1,mediaChangedAt:Date.now(),playerHasMedia:true,
    multiplePlayers:false,serviceWorkerPlayback:true,playerFacts:{durationSeconds:15.1,height:3816,kind:'video'}};
  const reply=checkedSource(15.1);
  Object.assign(reply.data,{provider:'tiktok',mediaId:id});
  const app=load({'media-options':reply,'media-select':{ok:true}});
  try{
    assert.equal((await app.message({type:'media-options',...scope,multiplePlayers:true},sender)).ok,false);
    assert.equal((await app.message({type:'media-options',...scope,prefetch:true},sender)).data.prefetchSkipped,true);
    assert.equal(app.sent.length,0);
    const result=await app.message({type:'media-options',...scope},sender);
    assert.equal(result.ok,true);
    assert.equal(app.sent[0].url,page);
    assert.equal(app.sent[0].candidates,undefined);
    assert.equal((await app.message({type:'media-select',...scope,playerUrl:scope.playerUrl+'?changed=1',
      mediaSession:result.data.mediaSession,formatChoice:0,mode:'download'},sender)).ok,false);
    assert.equal((await app.message({type:'media-select',...scope,multiplePlayers:true,
      mediaSession:result.data.mediaSession,formatChoice:0,mode:'download'},sender)).ok,false);
    assert.equal((await app.message({type:'media-select',...scope,
      mediaSession:result.data.mediaSession,formatChoice:0,mode:'download'},sender)).ok,true);
  }finally{app.stopWorker();}
});

test('controlled HTTP player recovers only its byte-slice family, not neighboring signed resources', async () => {
  const page='https://www.tiktok.com/@fixture/video/7431234567890123456';
  const base='https://cdn.test/clip.mp4?sig=current';
  for(const playerUrl of [base,base+'&bytestart=0&byteend=99999']){
    const sender={url:page,tab:{id:199},frameId:0,documentId:'controlled-direct-slice'};
    const scope={pageUrl:page,playerPageUrl:page,playerUrl,playerKey:'player-1',generation:1,
      mediaChangedAt:Date.now(),playerHasMedia:true,multiplePlayers:false,serviceWorkerPlayback:true,
      playerFacts:{durationSeconds:61,height:720,kind:'video'}};
    const app=load({'media-options':{ok:false,code:'source-changed'},'media-range-options':checkedSource(61),'media-select':{ok:true}});
    try {
      for(const [url,start,end] of [[base,100000,199999],[base.replace('current','neighbor'),0,299999]]) {
        await app.onMedia({url:url+'&bytestart='+start+'&byteend='+end,tabId:199,frameId:0,documentId:sender.documentId,
          method:'GET',statusCode:200,type:'xmlhttprequest',timeStamp:scope.mediaChangedAt,
          responseHeaders:responseHeaders({'Content-Type':'video/mp4','Content-Length':String(end-start+1)})});
      }
      const result=await app.message({type:'media-options',...scope},sender);
      assert.equal(result.ok,true);
      assert.equal(result.data.sourceChoices.length,1);
      assert.equal(result.data.sourceChoices[0].independentConfirmation,true);
      const probes=app.sent.filter(m=>m.type==='media-range-options');
      assert.equal(probes.length,1);
      assert.equal(probes[0].candidates[0].url,base);
      assert.equal(probes[0].candidates[0].observedMinimumLength,200000);
      const selected=await app.message({type:'media-source-select',...scope,sourceChoice:result.data.sourceChoices[0].token},sender);
      assert.equal(selected.ok,true);
    }finally{app.stopWorker();}
  }
});

test('native digest-pinned source survives observation eviction but not contradiction or player change', async () => {
  const page='https://www.instagram.com/reel/FixtureCode/';
  const url='https://video.fbcdn.net/verified.mp4?signature=one';
  const urlDigest=Buffer.from(await webcrypto.subtle.digest('SHA-256',new TextEncoder().encode(url))).toString('hex');
  for (const mode of ['progress','eviction','contradiction','changed-player','unproven']) {
    const sender={url:page,tab:{id:199},frameId:0,documentId:'pinned-range'};
    const scope={pageUrl:page,playerPageUrl:page,playerUrl:'blob:https://www.instagram.com/player',
      playerKey:'player-1',generation:1,mediaChangedAt:Date.now(),playerHasMedia:true,multiplePlayers:false,
      serviceWorkerPlayback:true,playerFacts:{durationSeconds:61,height:720,kind:'video'}};
    const reply=checkedSource(61);
    if(mode!=='unproven')Object.assign(reply.data,{wholeObjectResources:[{urlDigest,bytes:700000}],
      formatsExpireAt:new Date(Date.now()+60000).toISOString(),deliveryFingerprint:'a'.repeat(64)});
    const app=load({'media-options':{ok:false,code:'browser-context'},'media-range-options':reply,'media-select':{ok:true}});
    const report=(address,start,total)=>app.onMedia({url:total ? address : address+(address.includes('?')?'&':'?')+'bytestart='+start+'&byteend='+(start+99999),
      tabId:199,frameId:0,documentId:sender.documentId,method:'GET',statusCode:total?206:200,type:'xmlhttprequest',timeStamp:Date.now(),
      responseHeaders:responseHeaders({'Content-Type':'video/mp4','Content-Length':'100000',
        ...(total?{'Content-Range':'bytes '+start+'-'+(start+99999)+'/'+total}:{})})});
    try{
      await report(url,0);
      const options=await app.message({type:'media-options',...scope},sender);
      assert.equal(options.ok,true,mode+': '+JSON.stringify(options));
      assert.equal(options.data.sourceChoices.length,1,mode);
      if(mode==='eviction'||mode==='unproven'){
        for(let i=0;i<27;i++)await report('https://video.fbcdn.net/other-'+i+'.mp4',0);
      }else if(mode==='contradiction')await report(url,1000,800000);
      else await report(url,100000);
      const selected=await app.message({type:'media-source-select',...scope,
        generation:mode==='changed-player'?2:1,sourceChoice:options.data.sourceChoices[0].token},sender);
      const allowed=mode==='progress'||mode==='eviction';
      assert.equal(selected.ok,allowed,mode);
      if(allowed){
        const submitted=await app.message({type:'media-select',...scope,mediaSession:reply.data.mediaSession,formatChoice:0,mode:'download'},sender);
        assert.equal(submitted.ok,true,mode);
      }
      assert.equal(app.sent.filter(r=>r.type==='media-select').length,allowed?1:0,mode);
    }finally{app.stopWorker();}
  }
});

// Distinct CDNs, identical playback metadata, no shared path and multiple
// players. The catalogue and expected parent are assigned before any lookup.
function parentFixture(replies, currentProbe = () => true) {
  const page='https://new-player.example/feed';
  const sender={url:page,tab:{id:221},frameId:0,documentId:'parent-document'};
  const scope={pageUrl:page,playerPageUrl:page,playerUrl:'blob:'+page+'/object',playerKey:'player-3',
    generation:4,mediaChangedAt:Date.now(),playerHasMedia:true,serviceWorkerPlayback:true,multiplePlayers:true,
    playerFacts:{kind:'video',durationSeconds:61,height:720}, playerResourceFingerprints:['1'.repeat(64),'2'.repeat(64)]};
  scope.attempt='abcd1234-0000-0000-0000-123456789012';
  scope.recentAppendFingerprints=scope.playerResourceFingerprints;
  const app=load(replies,{currentProbe});
  const add = (url,kind='hls',overrides={}) => app.onMedia({url,tabId:221,frameId:0,documentId:sender.documentId,
    method:'GET',statusCode:200,type:'xmlhttprequest',timeStamp:scope.mediaChangedAt,responseHeaders:responseHeaders({
      'Content-Type':kind==='dash'?'application/dash+xml':'application/vnd.apple.mpegurl'}),...overrides});
  return {app,scope,sender,add};
}

function parentReply(matches=['1'.repeat(64)]) {
  const reply=checkedSource(61);
  Object.assign(reply.data,{playbackMatches:matches.length,playbackWitnesses:matches,playbackCatalogueComplete:true,isLive:false});
  reply.data.choices[0].hasVideo=true;
  return reply;
}

test('ordinary object playback retains catalogue recovery after an observed direct source fails', async () => {
  const direct='https://media.example/observed.mp4', parent='https://catalog.example/video.mpd';
  const digest=Buffer.from(await webcrypto.subtle.digest('SHA-256',new TextEncoder().encode(direct))).toString('hex');
  for(const code of ['no-media','protected','site-refused']) {
    const {app,scope,sender,add}=parentFixture({'media-source-options':req=>req.candidates[0].url===parent
      ? parentReply() : {ok:false,code},'media-options':{ok:false,code:'no-media'}});
    try {
      scope.serviceWorkerPlayback=false;
      scope.pageUrl=scope.playerPageUrl=sender.url='https://x.com/home';
      scope.playerUrl='blob:https://x.com/fixture';
      scope.playerResourceFingerprints=[digest,'1'.repeat(64)];
      scope.recentAppendFingerprints=['1'.repeat(64)];
      await add(parent,'dash');
      await app.onMedia({url:direct,tabId:221,frameId:0,documentId:sender.documentId,method:'GET',statusCode:200,type:'xmlhttprequest',
        timeStamp:Date.now(),responseHeaders:responseHeaders({'Content-Type':'video/mp4','Content-Length':'500000'})});
      const result=await app.message({...scope,type:'media-options'},sender);
      assert.equal(!!result.data?.sourceChoices?.[0]?.requiresPlaybackWitness,code==='no-media',JSON.stringify(result));
      assert.deepEqual(app.sent.filter(r=>r.type==='media-source-options').map(r=>r.candidates[0].url),code==='no-media'?[direct,parent]:[direct]);
    } finally {app.stopWorker();}
  }
});

test('investigate an observed parent across CDNs, compare both catalogues within two probes, and recheck the specific witness at submission',async()=>{
  const {app,scope,sender,add}=parentFixture({'media-source-options':req=>parentReply(req.candidates[0].kind==='dash'?['1'.repeat(64)]:[]),'media-select':{ok:true}});
  try {
    await add('https://lists.example/path/main.m3u8');
    await add('https://elsewhere.example/q/catalog.mpd','dash');
    await add('https://elsewhere.example/stale.mpd','dash',{documentId:'prior-document'});
    const options=await app.message({...scope,type:'media-options'},sender);
    assert.equal(options.ok,true);
    assert.equal(options.data.choices,undefined);
    const [choice]=options.data.sourceChoices;
    assert.equal(options.data.sourceChoices.length,1);
    assert.equal(choice.requiresConfirmation,true);
    assert.equal(choice.requiresPlaybackWitness,true);
    assert.equal(choice.fingerprint,undefined);
    assert.equal(app.sent.length,2);
    assert.deepEqual(new Set(app.sent.map(req=>req.candidates[0].kind)),new Set(['hls','dash']));
    for(const req of app.sent){
      assert.equal(req.type,'media-source-options');
      assert.deepEqual([...req.playbackFingerprints],scope.playerResourceFingerprints);
      assert.equal(req.authorized,undefined);
      assert.doesNotMatch(req.candidates[0].url,/stale/);
    }
    const selection=await app.message({...scope,type:'media-source-select',sourceChoice:choice.token},sender);
    assert.equal(selection.ok,true);
    const submit={...scope,type:'media-select',mediaSession:selection.data.mediaSession,formatChoice:0,mode:'download'};
    const other='2'.repeat(64);
    assert.equal((await app.message({...submit,playerResourceFingerprints:[other]},sender)).ok,false,'same count, different fragment');
    assert.equal((await app.message({...submit,generation:5},sender)).ok,false);
    assert.equal((await app.message({...submit,workerMediaSource:true},sender)).ok,false);
    assert.ok(app.sent.slice(2).every(req=>req.type==='media-selection-status'), 'only receipt reconciliation is allowed');
    assert.equal((await app.message({...submit,playerResourceFingerprints:['1'.repeat(64)]},sender)).ok,true);
  } finally {app.stopWorker();}
});

for(const fault of ['count-only','incomplete','unchecked','wrong-digest','no-track','wrong-duration','live','shared','aged','scope','worker','prefetch','refusal']) {
  test(`unproven parent stays unconfirmed or unavailable: ${fault}`,async()=>{
    const {app,scope,sender,add}=parentFixture({'media-source-options':()=>{
      const r=parentReply();
      if(fault==='count-only') delete r.data.playbackWitnesses;
      if(fault==='incomplete') r.data.playbackCatalogueComplete=false;
      if(fault==='wrong-digest') r.data.playbackWitnesses=['0'.repeat(64)];
      if(fault==='no-track') delete r.data.choices[0].hasVideo;
      if(fault==='wrong-duration') r.data.duration=170;
      if(fault==='live') r.data.isLive=true;
      return fault==='refusal'?{ok:false,code:'rate-limited'}:r;
    }});
    try {
      for(let i=0;i<(fault==='unchecked'?3:2);i++) await add('https://third-cdn.example/'+i+'.m3u8','hls',fault==='scope'?{frameId:1}:{});
      const r=await app.message({...scope,type:'media-options',recentAppendFingerprints:fault==='aged'?[]:scope.recentAppendFingerprints,workerMediaSource:fault==='worker',prefetch:fault==='prefetch'},sender);
      assert.equal(r.data?.choices,undefined);
      assert.equal(r.data?.sourceChoices,undefined);
      assert.equal(app.sent.length,['unchecked','aged','worker','scope','prefetch'].includes(fault)?0:fault==='refusal'?1:2);
      if(fault==='refusal') {
        assert.equal(r.code,'rate-limited');
        assert.equal((await app.message({...scope,type:'media-options',refresh:true},sender)).code,'rate-limited');
        assert.equal(app.sent.length,1);
      }
    } finally {app.stopWorker();}
  });
}

test('Meta duration hints prioritize the active reel before the slice and probe caps', async () => {
  const page='https://www.instagram.com/reel/FixtureCode/';
  const sender={url:page,tab:{id:199},frameId:0,documentId:'duration-order'};
  const now=Date.now();
  const scope={pageUrl:page,playerPageUrl:page,playerUrl:'blob:https://www.instagram.com/player',
    playerKey:'player-1',generation:1,mediaChangedAt:now,playerHasMedia:true,multiplePlayers:false,
    serviceWorkerPlayback:true,playerFacts:{durationSeconds:61,height:720,kind:'video'}};
  const urls=[];
  const app=load({'media-options':{ok:false,code:'browser-context'},'media-range-options':request=>
    checkedSource(request.candidates[0].url===urls[8]?61:12),'media-select':{ok:true}});
  try {
    for(let i=0;i<9;i++){
      const efg=Buffer.from(JSON.stringify({xpv_asset_id:String(123450+i),duration_s:i===8?61:12})).toString('base64url');
      const url='https://video.fbcdn.net/item-'+i+'.mp4?efg='+efg;
      urls.push(url);
      await app.onMedia({url:url+'&bytestart=0&byteend=199999',tabId:199,frameId:0,documentId:sender.documentId,
        method:'GET',statusCode:200,type:'xmlhttprequest',timeStamp:now+i,
        responseHeaders:responseHeaders({'Content-Type':'video/mp4','Content-Length':'200000'})});
    }
    const result=await app.message({type:'media-options',...scope},sender);
    const probes=app.sent.filter(m=>m.type==='media-range-options');
    assert.equal(probes[0].candidates[0].url,urls[8]);
    assert.ok(probes.every(probe=>probe.expectedPlaybackDuration===61));
    assert.ok(probes.length<=5);
    assert.equal(result.ok,true);
    assert.equal(result.data.sourceChoices.length,1);
    assert.equal(result.data.sourceChoices[0].independentConfirmation,true);
  }finally{app.stopWorker();}
});

test('Meta range groups preserve every member witness and require independent confirmation', async () => {
  const page='https://www.instagram.com/reel/FixtureCode/';
  const sender={url:page,tab:{id:199},frameId:0,documentId:'meta-range-group'};
  const scope={pageUrl:page,playerPageUrl:page,playerUrl:'blob:https://www.instagram.com/player',
    playerKey:'player-1',generation:1,mediaChangedAt:Date.now(),playerHasMedia:true,multiplePlayers:false,
    serviceWorkerPlayback:true,playerFacts:{durationSeconds:61,height:720,kind:'video'}};
  const token=raw=>Buffer.from(raw).toString('base64url');
  const id=token('{"xpv_asset_id":1234567890123456789}');
  const other=token('{"xpv_asset_id":1234567890123456790}');
  const duplicate=token('{"xpv_asset_id":1234567890123456789,"xpv_asset_id":1234567890123456790}');
  const base=(name,efg,host='video.fbcdn.net')=>'https://'+host+'/'+name+'.mp4?efg='+efg;
  const first=base('video',id),second=base('audio',id);
  const app=load({'media-options':{ok:false,code:'browser-context'},'media-range-options':{ok:false,code:'no-media'},
    'media-group-options':checkedSource(61),'media-select':{ok:true}});
  try {
    for (const url of [first,second,base('unrelated',other),base('duplicate',duplicate),base('spoof',id,'fbcdn.net.invalid')]) {
      await app.onMedia({url:url+'&bytestart=0&byteend=199999',tabId:199,frameId:0,documentId:sender.documentId,
        method:'GET',statusCode:200,type:'xmlhttprequest',timeStamp:scope.mediaChangedAt,
        responseHeaders:responseHeaders({'Content-Type':'video/mp4','Content-Length':'200000'})});
    }
    const result=await app.message({type:'media-options',...scope},sender);
    const groups=app.sent.filter(m=>m.type==='media-group-options');
    assert.equal(groups.length,1);
    assert.deepEqual(Array.from(groups[0].candidates,c=>c.url).sort(),[first,second].sort());
    assert.ok(groups[0].candidates.every(c=>c.observedMinimumLength===200000));
    assert.equal(result.ok,true);
    assert.equal(result.data.sourceChoices[0].independentConfirmation,true);
    const selected=await app.message({type:'media-source-select',...scope,sourceChoice:result.data.sourceChoices[0].token},sender);
    assert.equal(selected.ok,true);
  }finally{app.stopWorker();}
});

test('byte-slice-only feeds offer verified independent source choices on object and worker playback', async () => {
  for (const mime of ['video/mp4','application/octet-stream']) for(const controlled of [true,false]) for(const unmatched of [false,true]){
    const base=mime==='video/mp4'?'https://cdn.test/video.mp4?sig=opaque':'https://cdn.test/opaque?sig=opaque';
    const page=controlled?'https://www.instagram.com/reel/FixtureCode/':'https://www.facebook.com/reel/123456789';
    const sender={url:page,tab:{id:199},frameId:0,documentId:'sliced-feed'};
    const scope={pageUrl:page,playerPageUrl:page,playerUrl:controlled?'blob:https://www.instagram.com/player':'',
      playerKey:'player-1',generation:1,mediaChangedAt:Date.now(),playerHasMedia:true,multiplePlayers:false,
      serviceWorkerPlayback:controlled,workerMediaSource:!controlled,playerFacts:{durationSeconds:61,height:720,kind:'video'}};
    if (unmatched) scope.playerFragmentUrls=['https://cdn.test/expired-init-segment'];
    const app=load({'media-options':{ok:false,code:'browser-context'},'media-range-options':checkedSource(61),'media-select':{ok:true}});
    try{
      for(const [start,end] of [[0,99999],[100000,199999]]){
        await app.onMedia({url:base+(mime==='video/mp4'?'&bytestart='+start+'&byteend='+end:'&range='+start+'-'+end),tabId:199,frameId:0,documentId:sender.documentId,
          method:'GET',statusCode:200,type:'xmlhttprequest',timeStamp:scope.mediaChangedAt,
          responseHeaders:responseHeaders({'Content-Type':mime,'Content-Length':'100000'})});
      }
      const result=await app.message({type:'media-options',...scope},sender);
      assert.equal(result.ok,true);
      assert.equal(result.data.choices,undefined);
      const row=result.data.sourceChoices[0];
      assert.equal(row.independentConfirmation,true);
      const probe=app.sent.find(m=>m.type==='media-range-options');
      assert.equal(probe.candidates[0].url,base);
      assert.equal(probe.candidates[0].observedMinimumLength,200000);
      const selected=await app.message({type:'media-source-select',...scope,sourceChoice:row.token},sender);
      assert.equal(selected.ok,true);
      assert.equal((await app.message({type:'media-select',...scope,multiplePlayers:true,
        mediaSession:selected.data.mediaSession,formatChoice:0,mode:'download'},sender)).ok,false);
      assert.equal((await app.message({type:'media-select',...scope,
        mediaSession:selected.data.mediaSession,formatChoice:0,mode:'download'},sender)).ok,true);
    }finally{app.stopWorker();}
  }
});

test('probe-shape experience transfers across sites without learning media identity', async () => {
  const app=load({'media-source-options':message=>message.candidates[0].kind==='direct'
    ? checkedSource(61) : {ok:false,code:'no-media'}});
  try {
    for (let i=0;i<4;i++) {
      const page='https://fixture-'+i+'.example/watch',sender={url:page,tab:{id:200+i},frameId:0,documentId:'shape-'+i};
      const scope={pageUrl:page,playerPageUrl:page,playerUrl:'blob:'+new URL(page).origin+'/player',
        playerKey:'player-1',generation:1,mediaChangedAt:Date.now(),playerHasMedia:true,multiplePlayers:false,
        serviceWorkerPlayback:true,playerFacts:{durationSeconds:61,height:720,kind:'video'}};
      for (const [suffix,mime] of [['master.m3u8','application/vnd.apple.mpegurl'],['video.mp4','video/mp4']]) {
        await app.onMedia({url:'https://cdn.test/program-'+i+'/'+suffix,tabId:sender.tab.id,frameId:0,
          documentId:sender.documentId,method:'GET',statusCode:200,type:'xmlhttprequest',timeStamp:scope.mediaChangedAt,
          responseHeaders:responseHeaders({'Content-Type':mime,'Content-Length':'900000','ETag':'"v1"'})});
      }
      const before=app.sent.length;
      const result=await app.message({type:'media-options',...scope},sender);
      assert.equal(result.ok,true);
      assert.equal(result.data.choices,undefined);
      assert.equal(result.data.sourceChoices[0].independentConfirmation,true);
      const probes=app.sent.slice(before).filter(m=>m.type==='media-source-options');
      if(i===0) assert.equal(probes[0].candidates[0].kind,'hls');
      if(i===3) assert.equal(probes[0].candidates[0].kind,'direct','verified shape history must affect a different site');
    }
  } finally {app.stopWorker();}
});

test('specialist structural failure falls back to scoped media on a single object player', async () => {
  const page='https://www.tiktok.com/@fixture/video/1234567890123456789',url='https://cdn.test/stream.mp4?sig=opaque';
  const sender={url:page,tab:{id:196},frameId:0,documentId:'regression-tiktok'};
  const scope={pageUrl:page,playerPageUrl:page,playerUrl:'blob:https://www.tiktok.com/player',playerKey:'player-1',
    generation:1,mediaChangedAt:Date.now(),playerHasMedia:true,multiplePlayers:false,serviceWorkerPlayback:true,
    playerFacts:{durationSeconds:61,height:720,kind:'video'}};
  for (const code of ['source-changed','browser-context','rate-limited','protected','sign-in','site-refused']) {
    const app=load({'media-options':{ok:false,code},'media-source-options':checkedSource(61)});
    try {
      await app.onMedia({url,tabId:196,frameId:0,documentId:sender.documentId,method:'GET',statusCode:200,type:'xmlhttprequest',
        timeStamp:scope.mediaChangedAt,responseHeaders:responseHeaders({'Content-Type':'video/mp4','Content-Length':'900000','ETag':'"v1"'})});
      const reply=await app.message({type:'media-options',...scope},sender);
      const fallback=['source-changed','browser-context'].includes(code);
      assert.equal(reply.ok,fallback);
      assert.equal(app.sent.some(m=>m.type==='media-source-options'),fallback);
      if(fallback) assert.equal(reply.data.sourceChoices[0].independentConfirmation,true);
      else assert.equal(reply.code,code);
    } finally { app.stopWorker(); }
  }
});

test('generic exact post proof is accepted but a generic media ID is not identity proof', async () => {
  const page='https://www.tiktok.com/@fixture/video/1234567890123456789', id='1234567890123456789';
  const sender={url:page,tab:{id:197},frameId:0,documentId:'generic-proof'};
  for (const verifiedPostId of [id,undefined,'wrong']) {
    const reply=checkedSource(61);
    Object.assign(reply.data,{provider:'generic',mediaId:id,verifiedPostId});
    const app=load({'media-options':reply});
    try {
      const result=await app.message({type:'media-options',pageUrl:page,playerPageUrl:page,
        playerUrl:'blob:https://www.tiktok.com/player',playerKey:'player-1',generation:1,
        mediaChangedAt:Date.now(),playerHasMedia:true,serviceWorkerPlayback:true,playerFacts:{durationSeconds:61,height:720,kind:'video'}},sender);
      assert.equal(result.ok,verifiedPostId===id);
    } finally { app.stopWorker(); }
  }
});

test('Instagram independent post resolution uses verified shortcode, not numeric media id',async()=>{
  const page='https://www.instagram.com/reel/FixtureCode/';
  const sender={url:page,tab:{id:94},frameId:0,documentId:'controlled-ig'};
  for(const verifiedPostId of ['FixtureCode','OtherCode',undefined]){
    const reply=checkedSource(61);
    Object.assign(reply.data,{provider:'instagram',mediaId:'123456789',verifiedPostId});
    const app=load({'media-options':reply});
    try{
      const result=await app.message({type:'media-options',pageUrl:page,playerPageUrl:page,playerUrl:'blob:https://www.instagram.com/player',
        playerKey:'player-1',generation:1,mediaChangedAt:Date.now(),playerHasMedia:true,serviceWorkerPlayback:true,
        playerFacts:{durationSeconds:61,height:720,kind:'video'}},sender);
      assert.equal(result.ok,verifiedPostId==='FixtureCode');
    }finally{app.stopWorker()}
  }
});

test('worker-only player declaration is a confirmation choice, not an observed source', async () => {
  const page = 'https://www.facebook.com/';
  const url = 'https://cdn.test/worker.mpd';
  const sender = { url: page, tab: { id: 90 }, frameId: 0, documentId: 'worker-declaration' };
  const app = load({ 'media-source-options': checkedSource(15) });
  const request = { type: 'media-options', pageUrl: page, playerPageUrl: page, playerUrl: '',
    manifestUrl: url, manifestOnPlayer: true, workerMediaSource: true, playerHasMedia: true,
    playerKey: 'player-worker', generation: 1, mediaChangedAt: Date.now() };
  try {
    for (const change of [{workerMediaSource:false}, {manifestOnPlayer:false}, {playerKey:''},
      {manifestUrl:url+'?signature=x'}, {manifestUrl:'http://cdn.test/worker.mpd'}, {manifestUrl:'https://cdn.test/segment-1.m4s'}]) {
      const refused = await app.message({...request,...change},sender);
      assert.equal(refused.code,'no-reusable-source');
    }
    await app.message({...request,prefetch:true},sender);
    assert.equal(app.sent.length,0);
    const select = async change => {
      const options = await app.message(request,sender);
      assert.equal(options.ok,true);
      assert.equal(options.data.choices,undefined);
      const source = options.data.sourceChoices[0];
      assert.equal(source.requiresConfirmation,true);
      assert.equal(source.fingerprint,undefined);
      return app.message({type:'media-source-select',sourceChoice:source.token,pageUrl:page,
        playerUrl:'',playerKey:request.playerKey,generation:1,workerMediaSource:true,manifestUrl:url,...change},sender);
    };
    assert.equal((await select({manifestUrl:'https://cdn.test/new.mpd'})).code,'expired-selection');
    assert.equal((await select({generation:2})).code,'expired-selection');
    assert.equal((await select({workerMediaSource:false})).code,'expired-selection');
    assert.equal((await select({serviceWorkerPlayback:true})).code,'expired-selection');
    assert.equal(app.sent.length,0);
    const reply=await select({});
    assert.equal(reply.ok,true);
    assert.equal(app.sent.length,1);
    assert.equal(app.sent[0].candidates[0].url,url);
    assert.equal(app.sent[0].authorized,undefined);
    assert.equal(app.sent[0].hostCredentials,undefined);
  } finally { app.stopWorker(); }
});

test('worker without a declaration offers only bounded current-document choices, not automatic formats', async () => {
  const page = 'https://www.facebook.com/';
  const url = 'https://cdn.test/worker.mp4';
  const sender = { url: page, tab: { id: 91 }, frameId: 0, documentId: 'worker-observed' };
  const app = load({ 'media-source-options': { ok: true, data: {duration:15, choices:[{index:0,hasVideo:true}] } } });
  const at = Date.now();
  const request = { type:'media-options', pageUrl:page, playerPageUrl:page, playerUrl:'',
    workerMediaSource:true, playerHasMedia:true, playerKey:'worker-player', generation:1, mediaChangedAt:at,
    playerFacts:{kind:'video',durationSeconds:15,height:720} };
  const observe = (address, documentId=sender.documentId, seen=at) => app.onMedia({
    url:address, tabId:91, frameId:0, documentId, method:'GET', statusCode:200,
    type:'xmlhttprequest', timeStamp:seen, responseHeaders:[
      {name:'Content-Type',value:'video/mp4'},{name:'Content-Length',value:'2000000'}] });
  try {
    await observe('https://cdn.test/foreign.mp4','other-document');
    await observe('https://cdn.test/old.mp4',sender.documentId,at-5000);
    assert.equal((await app.message(request,sender)).code,'no-reusable-source');
    await observe(url);
    assert.equal((await app.message({...request,multiplePlayers:true},sender)).code,'no-reusable-source');
    await app.message({...request,prefetch:true},sender);
    assert.equal(app.sent.length,0);
    const options = await app.message(request,sender);
    assert.equal(options.ok,true);
    assert.equal(options.data.choices,undefined);
    assert.equal(options.data.sourceChoices.length,1);
    const choice = options.data.sourceChoices[0];
    assert.equal(choice.requiresConfirmation,true);
    assert.equal(choice.requiresDeclaration,false);
    assert.equal(choice.fingerprint,undefined);
    assert.equal(app.sent.length,0);
    const select = (token, change = {}) => app.message({type:'media-source-select',sourceChoice:token,pageUrl:page,
      playerUrl:'',playerKey:request.playerKey,generation:1,workerMediaSource:true,manifestUrl:'',multiplePlayers:false,...change},sender);
    assert.equal((await select(choice.token,{multiplePlayers:true})).code,'expired-selection');
    const next = await app.message({...request,refresh:true},sender);
    const reply = await select(next.data.sourceChoices[0].token);
    assert.equal(reply.ok,true);
    assert.equal(app.sent.length,1);
    assert.equal(app.sent[0].candidates[0].url,url);
    assert.equal(app.sent[0].authorized,undefined);
    const stale = await app.message({...request,refresh:true},sender);
    await observe('https://cdn.test/another.mp4');
    assert.equal((await select(stale.data.sourceChoices[0].token)).code,'expired-selection');
    const both = await app.message({...request,refresh:true},sender);
    assert.equal(both.data.sourceChoices.length,2);
    await observe('https://cdn.test/opaque.mp4?token=secret');
    assert.equal((await select(both.data.sourceChoices[0].token)).code,'expired-selection');
    assert.equal((await app.message({...request,refresh:true},sender)).code,'no-reusable-source');
    assert.equal(app.sent.length,1);
  } finally {app.stopWorker();}
});

test('confirmed opaque-worker format session rechecks its evidence before the actual download, including restart', async () => {
  const page='https://example.test/watch', url='https://cdn.test/worker.mp4';
  const sender={url:page,tab:{id:93},frameId:0,documentId:'worker-receipt'};
  const mediaSession='e'.repeat(32), sessionData={};
  const responses={'media-source-options':{ok:true,data:{mediaSession,duration:15,choices:[{index:0,hasVideo:true}]}},
    'media-select':{ok:true}};
  const app=load(responses,{sessionData});
  const at=Date.now();
  const scope={pageUrl:page,playerPageUrl:page,playerKey:'player-93',generation:1,playerUrl:''};
  const request={...scope,type:'media-options',workerMediaSource:true,playerHasMedia:true,multiplePlayers:false,
    mediaChangedAt:at,playerFacts:{kind:'video',durationSeconds:15,height:720}};
  const select={...scope,type:'media-select',mediaSession,formatChoice:0,mode:'download',
    workerMediaSource:true,manifestUrl:'',multiplePlayers:false};
  const observe=(target,address)=>target.onMedia({url:address,tabId:93,frameId:0,documentId:sender.documentId,
    method:'GET',statusCode:200,type:'xmlhttprequest',timeStamp:at,responseHeaders:[
      {name:'Content-Type',value:'video/mp4'},{name:'Content-Length',value:'2000000'}]});
  let restarted;
  try {
    await observe(app,url);
    const options=await app.message(request,sender);
    assert.equal(options.data.sourceChoices.length,1);
    const source=options.data.sourceChoices[0];
    const result=await app.message({...scope,type:'media-source-select',sourceChoice:source.token,
      workerMediaSource:true,manifestUrl:'',multiplePlayers:false},sender);
    assert.equal(result.data.mediaSession,mediaSession);
    assert.equal(JSON.stringify(sessionData.vesperFormatSessions).includes(url),false);
    assert.equal((await app.message({...select,multiplePlayers:true},sender)).code,'expired-selection');
    assert.equal((await app.message(select,sender)).ok,true);
    restarted=load(responses,{sessionData});
    assert.equal((await restarted.message(select,sender)).ok,true);
    await observe(restarted,'https://cdn.test/competing.mp4');
    assert.equal((await restarted.message(select,sender)).code,'expired-selection');
    assert.equal(restarted.sent.filter(r=>r.type==='media-select').length,1);
  } finally {app.stopWorker();restarted?.stopWorker();}
});

test('generic worker handle cannot bypass confirmation via ordinary traffic or a matched declaration', async () => {
  const page='https://example.test/watch';
  const url='https://cdn.test/worker.mpd';
  const sender={url:page,tab:{id:92},frameId:0,documentId:'generic-worker'};
  const app=load({'media-source-options':checkedSource(15)});
  const at=Date.now();
  const request={type:'media-options',pageUrl:page,playerPageUrl:page,playerUrl:'',
    workerMediaSource:true,playerHasMedia:true,playerKey:'worker',generation:1,mediaChangedAt:at,
    playerFacts:{kind:'video',durationSeconds:15,height:720}};
  try {
    await app.onMedia({url,tabId:92,frameId:0,documentId:sender.documentId,method:'GET',statusCode:200,
      type:'xmlhttprequest',timeStamp:at,responseHeaders:[{name:'Content-Type',value:'application/dash+xml'}]});
    const prefetch=await app.message({...request,prefetch:true},sender);
    assert.equal(prefetch.data.prefetchSkipped,true);
    for(const change of [{},{manifestUrl:url,manifestOnPlayer:true}]){
      const reply=await app.message({...request,...change,refresh:true},sender);
      assert.equal(reply.ok,true);
      assert.equal(reply.data.choices,undefined);
      assert.equal(reply.data.sourceChoices[0].requiresConfirmation,true);
    }
    assert.equal(app.sent.length,0);
  } finally {app.stopWorker();}
});


test('copied-buffer path hint admits a unique current source only for explicit verification', async () => {
  const page = 'https://www.facebook.com/';
  const path = 'https://cdn.test/opaque-media';
  const url = path + '?token=first';
  const sender = { url: page, tab: { id: 89 }, frameId: 0, documentId: 'copy-hint' };
  const app = load({ 'media-source-options': checkedSource(15) });
  const changedAt = Date.now();
  const observe = (address, documentId = sender.documentId) => app.onMedia({
    url: address, tabId: 89, frameId: 0, documentId, method: 'GET', statusCode: 200,
    type: 'xmlhttprequest', timeStamp: changedAt,
    responseHeaders: [{ name: 'Content-Type', value: 'video/mp4' }] });
  try {
    await observe(url);
    await observe('https://cdn.test/neighbor.mp4');
    const request = { type: 'media-options', pageUrl: page, playerPageUrl: page, playerUrl: '',
      playerFragmentUrls: [path], playerHasMedia: true, generation: 1, mediaChangedAt: changedAt };
    assert.equal((await app.message(request, { ...sender, documentId: 'foreign' })).code, 'no-reusable-source');
    await app.message({ ...request, prefetch: true }, sender);
    assert.equal(app.sent.length, 0);
    const reply = await app.message(request, sender);
    assert.equal(reply.ok, true);
    assert.equal(reply.data.sourceChoices.length, 1);
    assert.equal(reply.data.choices, undefined);
    assert.equal(app.sent[0].candidates[0].url, url);
    await observe(path + '?token=second');
    const ambiguous = await app.message({ ...request, refresh: true }, sender);
    assert.equal(ambiguous.code, 'no-reusable-source');
    assert.equal(app.sent.length, 1);
  } finally { app.stopWorker(); }
});

test('Facebook looks up the active story source without resolving the surrounding page', async () => {
  const page = 'https://www.facebook.com/stories/12345/UzpfTEST=/';
  const playerUrl = 'https://video.example/story.mp4';
  const sender = { url: page, tab: { id: 14 }, frameId: 0, documentId: 'facebook-story' };
  const app = load({ 'media-source-options': checkedSource(14) });
  try {
    const request = { type: 'media-options', pageUrl: page, playerPageUrl: page, playerHasMedia: true,
      generation: 1, mediaChangedAt: Date.now() };
    const unavailable = await app.message(request, sender);
    assert.equal(unavailable.code, 'no-reusable-source');
    assert.deepEqual(app.sent, []);

    const formats = await app.message({ ...request, playerUrl }, sender);
    assert.equal(formats.ok, true);
    assert.deepEqual(app.sent.map(message => message.type), ['media-source-options']);
    assert.equal(app.sent[0].candidates[0].url, playerUrl);
  } finally { app.stopWorker(); }
});

test('a complete direct player file falls back to Chrome when VESPER reports no media', async () => {
  const app = load({ 'media-options': { ok: false, code: 'no-media', message: 'No downloadable media was found.' } });
  const page = 'https://www.youtube.com/shorts/bbbbbbbbbbb';
  const playerUrl = 'https://video.example/current.mp4';
  const sender = { url: page, tab: { id: 9 }, frameId: 0, documentId: 'current' };
  await app.onMedia({ url: playerUrl, documentId: 'current', frameId: 0, tabId: 9, method: 'GET', statusCode: 200,
    type: 'media', timeStamp: Date.now(), responseHeaders: [{ name: 'Content-Type', value: 'video/mp4' }] });

  const options = await app.message({ type: 'media-options', pageUrl: page, playerPageUrl: page,
    playerUrl, mediaChangedAt: Date.now() }, sender);

  assert.equal(options.ok, true);
  assert.ok(options.data.browserChoice);
  assert.equal(app.actions.filter(action => action === 'native').length, 1);
  assert.equal(app.actions.includes('chrome-start'), false);
});

test('the Chrome fallback uses one observed complete file and rejects stale or foreign selections', async () => {
  const app = load({ 'media-options': { ok: false, code: 'no-media' } }, { localData: { vesperPaused: true } });
  const current = 'https://www.youtube.com/shorts/bbbbbbbbbbb';
  const playerUrl = 'https://video.example/current.mp4';
  const sender = { url: current, tab: { id: 9 }, frameId: 0, documentId: 'current' };
  await app.onMedia({ url: playerUrl, documentId: 'current', frameId: 0, tabId: 9, method: 'GET', statusCode: 200,
    type: 'media', timeStamp: Date.now(), responseHeaders: [{ name: 'Content-Type', value: 'video/mp4' }] });
  const options = await app.message({ type: 'media-options', pageUrl: current, playerPageUrl: current, playerUrl }, sender);
  assert.equal(options.ok, true);
  assert.equal(options.data.choices[0].container, 'MP4');
  const select = { type: 'browser-media-select', pageUrl: current, playerUrl, browserChoice: options.data.browserChoice };
  assert.equal((await app.message({ ...select, generation: 4 }, sender)).code, 'expired-selection');
  assert.equal((await app.message({ ...select, playerUrl: 'https://video.example/next.mp4' }, sender)).code, 'expired-selection');
  assert.equal((await app.message(select, { ...sender, documentId: 'foreign' })).ok, false);
  assert.equal((await app.message({ ...select, pageUrl: 'https://www.youtube.com/shorts/ccccccccccc' }, sender)).ok, false);
  assert.equal((await app.message(select, sender)).ok, true);
  assert.equal((await app.message(select, sender)).ok, true);
  assert.deepEqual(app.actions, ['native', 'chrome-start']);
});

test('a new player generation cannot reuse an old direct-file response on the same URL', async () => {
  const app = load({ 'media-options': { ok: false, code: 'no-media' } });
  const page = 'https://video.example/watch/current';
  const playerUrl = 'https://video.example/player.mp4';
  const sender = { url: page, tab: { id: 9 }, frameId: 0, documentId: 'current' };
  const changedAt = Date.now();
  await app.onMedia({ url: playerUrl, documentId: 'current', frameId: 0, tabId: 9, method: 'GET', statusCode: 200,
    type: 'media', timeStamp: changedAt - 10_000, responseHeaders: [{ name: 'Content-Type', value: 'video/mp4' }] });
  const result = await app.message({ type: 'media-options', pageUrl: page, playerPageUrl: page, playerUrl,
    generation: 2, mediaChangedAt: changedAt }, sender);
  assert.equal(result.ok, false);
  assert.equal(result.data?.browserChoice, undefined);
});

test('a browser format choice survives a service worker restart without starting twice', async () => {
  const sessionData = {};
  const downloadHistory = [];
  const current = 'https://www.youtube.com/shorts/bbbbbbbbbbb';
  const playerUrl = 'https://video.example/current.mp4';
  const sender = { url: current, tab: { id: 9 }, frameId: 0, documentId: 'current' };
  const options = { sessionData, downloadHistory };
  const firstWorker = load({}, options);
  await firstWorker.onMedia({ url: playerUrl, documentId: 'current', frameId: 0, tabId: 9, method: 'GET', statusCode: 200,
    type: 'media', timeStamp: Date.now(), responseHeaders: [{ name: 'Content-Type', value: 'video/mp4' }] });
  const formats = await firstWorker.message({ type: 'media-options', pageUrl: current, playerPageUrl: current, playerUrl }, sender);

  const workerAfterRestart = load({}, options);
  const select = { type: 'browser-media-select', pageUrl: current, playerUrl, browserChoice: formats.data.browserChoice };
  assert.equal((await workerAfterRestart.message(select, sender)).ok, true);
  assert.equal((await workerAfterRestart.message(select, sender)).ok, true);
  assert.deepEqual(workerAfterRestart.actions, ['chrome-start']);
});

test('concurrent browser format selections start Chrome once', async () => {
  const sessionData = {};
  const downloadHistory = [];
  const current = 'https://www.youtube.com/shorts/bbbbbbbbbbb';
  const playerUrl = 'https://video.example/current.mp4';
  const sender = { url: current, tab: { id: 9 }, frameId: 0, documentId: 'current' };
  const app = load({ 'media-options': { ok: false, code: 'no-media' } }, { sessionData, downloadHistory });
  await app.onMedia({ url: playerUrl, documentId: 'current', frameId: 0, tabId: 9, method: 'GET', statusCode: 200,
    type: 'media', timeStamp: Date.now(), responseHeaders: [{ name: 'Content-Type', value: 'video/mp4' }] });
  const formats = await app.message({ type: 'media-options', pageUrl: current, playerPageUrl: current, playerUrl }, sender);
  const select = { type: 'browser-media-select', pageUrl: current, playerUrl, browserChoice: formats.data.browserChoice };

  const results = await Promise.all([app.message(select, sender), app.message(select, sender)]);

  assert.deepEqual(results.map(result => result.ok), [true, true]);
  assert.deepEqual(app.actions, ['native', 'chrome-start']);
});

test('a choice reconciles a Chrome start whose reply was lost during worker restart', async () => {
  const sessionData = {};
  const downloadHistory = [];
  const current = 'https://www.youtube.com/shorts/bbbbbbbbbbb';
  const playerUrl = 'https://video.example/current.mp4';
  const sender = { url: current, tab: { id: 9 }, frameId: 0, documentId: 'current' };
  const options = { sessionData, downloadHistory };
  const firstWorker = load({}, options);
  await firstWorker.onMedia({ url: playerUrl, documentId: 'current', frameId: 0, tabId: 9, method: 'GET', statusCode: 200,
    type: 'media', timeStamp: Date.now(), responseHeaders: [{ name: 'Content-Type', value: 'video/mp4' }] });
  const formats = await firstWorker.message({ type: 'media-options', pageUrl: current, playerPageUrl: current, playerUrl }, sender);
  const saved = sessionData.vesperBrowserChoices.find(([token]) => token === formats.data.browserChoice)[1];
  saved.started = true;
  saved.startedAt = Date.now();
  downloadHistory.push({ id: 40, url: playerUrl, startTime: new Date(saved.startedAt).toISOString(),
    state: 'in_progress', byExtensionId: 'vesper-test' });

  const workerAfterRestart = load({}, options);
  const select = { type: 'browser-media-select', pageUrl: current, playerUrl, browserChoice: formats.data.browserChoice };
  assert.equal((await workerAfterRestart.message(select, sender)).ok, true);
  assert.deepEqual(workerAfterRestart.actions, []);
  assert.equal(sessionData.vesperBrowserChoices.find(([token]) => token === formats.data.browserChoice)[1].downloadId, 40);
});

test('a choice restarts Chrome when the worker died before the download began', async () => {
  const sessionData = {};
  const downloadHistory = [];
  const current = 'https://www.youtube.com/shorts/bbbbbbbbbbb';
  const playerUrl = 'https://video.example/current.mp4';
  const sender = { url: current, tab: { id: 9 }, frameId: 0, documentId: 'current' };
  const options = { sessionData, downloadHistory };
  const firstWorker = load({}, options);
  await firstWorker.onMedia({ url: playerUrl, documentId: 'current', frameId: 0, tabId: 9, method: 'GET', statusCode: 200,
    type: 'media', timeStamp: Date.now(), responseHeaders: [{ name: 'Content-Type', value: 'video/mp4' }] });
  const formats = await firstWorker.message({ type: 'media-options', pageUrl: current, playerPageUrl: current, playerUrl }, sender);
  const saved = sessionData.vesperBrowserChoices.find(([token]) => token === formats.data.browserChoice)[1];
  saved.started = true;
  saved.startedAt = Date.now();

  const workerAfterRestart = load({}, options);
  const select = { type: 'browser-media-select', pageUrl: current, playerUrl, browserChoice: formats.data.browserChoice };
  assert.equal((await workerAfterRestart.message(select, sender)).ok, true);
  assert.deepEqual(workerAfterRestart.actions, ['chrome-start']);
  assert.equal(workerAfterRestart.downloadHistory.length, 1);
});

test('carousel slides and TikTok embed players keep the exact item identity', () => {
  const app = load();
  const identity = url => app.evaluate(`VesperPlayerSource.identity(${JSON.stringify(url)})`);
  assert.notEqual(identity('https://www.instagram.com/p/clip/?img_index=2'), identity('https://www.instagram.com/p/clip/'));
  assert.notEqual(identity('https://www.instagram.com/p/clip/?img_index=1'), identity('https://www.instagram.com/p/clip/'));
  for (const id of ['7704503448573578527', '7688010685061664021'])
    assert.equal(identity(`https://www.tiktok.com/player/v1/${id}`), identity(`https://www.tiktok.com/@fixture/video/${id}`));
  app.stopWorker();
});

test('known fragments never reach the native picker as complete direct files', async () => {
  const page = 'https://example.com/player';
  const sender = { url: page, tab: { id: 5 }, frameId: 0, documentId: 'fragment-fixture' };
  for (const [url, range] of [['https://cdn.example/asset.mp4?ByteStart=50', null],
    ['https://cdn.example/asset.mp4', 'bytes 50-99/120']]) {
    const app = load({ 'media-options': { ok: false, code: 'no-media' } });
    await app.onMedia({ url, documentId: sender.documentId, frameId: 0, tabId: 5, method: 'GET', statusCode: 200,
      type: 'media', timeStamp: Date.now(), responseHeaders: [{ name: 'Content-Type', value: 'video/mp4' },
        ...(range ? [{ name: 'Content-Range', value: range }] : [])] });
    await app.message({ type: 'media-options', pageUrl: page, playerPageUrl: page, playerUrl: url }, sender);
    assert.equal(app.sent.find(r => r.type === 'media-options').candidates.length, 0);
    app.stopWorker();
  }
  const app = load({ 'media-options': { ok: false, code: 'no-media' } });
  const url = 'https://cdn.example/seekable.mp4';
  await app.onMedia({ url, documentId: sender.documentId, frameId: 0, tabId: 5, method: 'GET', statusCode: 206,
    type: 'media', timeStamp: Date.now(), responseHeaders: [{ name: 'Content-Type', value: 'video/mp4' },
      { name: 'Content-Range', value: 'bytes 50-99/120' }] });
  await app.message({ type: 'media-options', pageUrl: page, playerPageUrl: page, playerUrl: url }, sender);
  const check = app.sent.find(r => r.type === 'media-range-options');
  assert.equal(check.candidates[0].url, url);
  assert.equal(check.candidates[0].observedLength, 120);
  app.stopWorker();
});

test('blob and data media context-menu actions show failure feedback', async () => {
  const app = load();
  await app.onContextClicked({ menuItemId: 'vesper-download', mediaType: 'video', srcUrl: 'blob:https://example.com/media' }, { id: 3 });
  await app.onContextClicked({ menuItemId: 'vesper-download', mediaType: 'video', srcUrl: 'data:video/mp4;base64,AAAA' }, { id: 3 });
  assert.deepEqual(JSON.parse(JSON.stringify(app.badges)), [{ tabId: 3, text: '!' }, { tabId: 3, text: '!' }]);
  const notices = app.tabMessages.filter(entry => entry.message.type === 'vesper-context-notice');
  assert.equal(notices.length, 2);
  assert.ok(notices.every(entry => entry.message.reply.message.length > 0));
});

test('a rate-limited lookup does not start a new request using Chrome', async () => {
  const rateLimit = { ok: false, code: 'rate-limited', data: { retryAt: new Date(Date.now() + 60_000).toISOString() } };
  const app = load({ 'media-options': rateLimit });
  const pageUrl = 'https://www.instagram.com/reel/current/';
  const playerUrl = 'https://media.example/current.mp4';
  await app.onMedia({ url: playerUrl, documentId: 'current', frameId: 0, tabId: 3, method: 'GET', statusCode: 200,
    type: 'media', timeStamp: Date.now(), responseHeaders: [{ name: 'Content-Type', value: 'video/mp4' }] });
  const reply = await app.message({ type: 'media-options', pageUrl, playerPageUrl: pageUrl, playerUrl },
    { url: pageUrl, tab: { id: 3 }, documentId: 'current' });
  assert.equal(reply.code, rateLimit.code);
  assert.equal(reply.data.retryAt, rateLimit.data.retryAt);
  assert.equal(reply.data.mediaFailure.postLookup, rateLimit.code);
  assert.deepEqual(app.actions, ['native']);
});

test('a managed watch leaves Chrome-owned download destinations unchanged', async () => {
  const download = { id: 7, url: 'blob:https://example.com/private',
    filename: 'C:\\Downloads\\archive.zip', state: 'in_progress',
    danger: 'safe', startTime: '2026-10-10T08:00:00.000Z', totalBytes: 500,
    bytesReceived: 20, canResume: true };
  const app = load({}, { download, activity: true, localData: { vesperExplicitManagedDownloads: [{id: download.id, startTime: download.startTime}] } });
  await app.onCreated(download);
  await app.recover();
  const port = app.ports[0];
  assert.ok(port);
  assert.equal(port.posted[0].type, 'browser-managed');
  assert.equal(port.posted[0].operation, 'watch');
  assert.equal(port.posted[0].files[0].received, 20);
  assert.equal(port.posted[0].files[0].hosts[0], 'example.com');
  assert.deepEqual(app.sent, []);
  assert.deepEqual(app.actions, []);
  assert.equal(download.state, 'in_progress');
  assert.equal(app.filename(download), undefined);
  port.reply({ ok: true, data: { managedDownloads: true, siteRules: { neverCaptureHosts: ['blocked.example'] } } });
  assert.equal(app.filename(download), undefined, 'A live watch must not redirect Chrome-owned files.');
  assert.equal(app.filename({ ...download, referrer: 'https://blocked.example/' }), undefined);
  assert.equal(app.filename({ ...download, incognito: true }), undefined);
});

test('managed Chrome controls require a current safe enrolled item and an explicit desktop command', async () => {
  const download = {...activeDownload(), danger:'safe', canResume:true};
  const app=load({}, {download,activity:true,localData:{vesperExplicitManagedDownloads:[{id:download.id,startTime:download.startTime}]}});
  try {
    await app.onCreated(download);
    await app.recover();
    const port=app.ports[0];
    const id=port.posted[0].files[0].id;
    assert.deepEqual(app.actions,[]);
    port.reply({ok:true,data:{commands:[{id:'unknown',action:'cancel'},{id,action:'pause'}]}});
    await waitFor(()=>download.paused===true && port.posted.length>=2,'pause command and refreshed watch');
    assert.deepEqual(app.actions,['pause']);
    port.reply({ok:true,data:{commands:[{id,action:'resume'}]}});
    await waitFor(()=>download.paused===false && port.posted.length>=3,'resume command and refreshed watch');
    assert.deepEqual(app.actions,['pause','resume']);
    download.danger='content';
    port.reply({ok:true,data:{commands:[{id,action:'cancel'}]}});
    await waitFor(()=>port.posted.length>=4,'updated watch after unsafe item');
    assert.deepEqual(app.actions,['pause','resume']);
  } finally { app.stopWorker(); }
});

test('a late Chrome response stays outside VESPER without attempting a second download', async () => {
  const download={...activeDownload(),url:'',finalUrl:'',referrer:''};
  const app=load({}, {download,activity:true});
  try {
    await app.onCreated(download);
    assert.equal(app.ports.length,0);
    download.url='https://example.com/opaque/file';
    download.finalUrl=download.url;
    await app.onChanged({id:download.id,finalUrl:{current:download.url}});
    await app.recover();
    assert.equal(app.ports.length,0);
    assert.deepEqual(app.actions,[]);
  } finally {app.stopWorker();}
});

test('explicit managed cancellation does not erase or restart a Chrome file', async () => {
  const download={...activeDownload(),danger:'safe'};
  const app=load({}, {download,activity:true,localData:{vesperExplicitManagedDownloads:[{id:download.id,startTime:download.startTime}]}});
  try {
    await app.onCreated(download);
    await app.recover();
    const port=app.ports[0];
    const id=port.posted[0].files[0].id;
    port.reply({ok:true,data:{commands:[{id,action:'cancel'}]}});
    await waitFor(()=>download.state==='interrupted','cancel command');
    assert.deepEqual(app.actions,['cancel']);
  } finally {app.stopWorker();}
});

test('Chrome fallback while paused keeps its destination after a managed watch', async () => {
  const download = { ...activeDownload(), url: 'blob:https://example.com/report', filename: 'C:\\Downloads\\report.xlsx' };
  const app = load({}, { download, activity: true, localData: {
    vesperPaused: true, vesperExplicitManagedDownloads: [{ id: download.id, startTime: download.startTime }]
  } });
  await app.recover();
  const port = app.ports[0];
  assert.ok(port);
  assert.equal(port.posted[0].files.length, 1);
  port.reply({ ok: true, data: { managedDownloads: true, siteRules: { neverCaptureHosts: [] } } });

  assert.equal(app.filename(download), undefined);
  assert.equal(download.state, 'in_progress');
  assert.deepEqual(app.actions, []);
});

test('Continue in VESPER follows a non-resumable transfer without acting on the Chrome connection', async () => {
  const download = { id: 9, url: 'https://example.com/export', filename: 'C:\\Downloads\\export.zip',
    state: 'in_progress', danger: 'safe', startTime: '2026-10-10T08:00:00.000Z',
    bytesReceived: 25, canResume: false };
  const app = load({ 'browser-managed': { ok: true } }, { download, activity: true, prefs: { intercept: false } });
  const list = await app.message({ type: 'managed-downloads' });
  assert.equal(list.files[0].id, download.id);
  const action = { type: 'continue-managed', id: download.id, startTime: download.startTime };
  const page = { tab: { id: 2, url: download.url } };
  assert.equal((await app.message(action, page)).ok, false);
  assert.equal((await app.message({ ...action, startTime: '2026-10-10T08:00:01.000Z' })).ok, false);
  assert.equal((await app.message(action)).ok, true);
  assert.deepEqual(app.actions, ['native']);
  assert.equal(app.sent[0].operation, 'connect');
  assert.equal((await app.message({ type: 'managed-downloads' })).files.length, 0);
  assert.equal(download.state, 'in_progress');
});

test('toolbar follows an interrupted resumable Chrome item without restarting or discarding bytes', async () => {
  const file = {...newLargeAttachment(), state:'interrupted',error:'NETWORK_FAILED',canResume:true,bytesReceived:65536};
  const app = load({'browser-managed':{ok:true}}, {download:file,activity:true});
  try {
    const list = await app.message({type:'managed-downloads'});
    assert.equal(list.files.length,1);
    const result = await app.evaluate('followActiveBrowserDownloads()');
    assert.equal(result.ok,true);
    assert.deepEqual(app.actions,['native']);
    const offer=app.sent.find(x=>x.type==='browser-managed'&&x.operation==='connect');
    assert.equal(offer.files[0].received,65536);
    assert.equal(offer.files[0].paused,true);
    assert.equal(file.state,'interrupted');
  } finally {app.stopWorker();}
});

test('manual reservation prevents late capture while connecting and after durable enrollment', async () => {
  const file = newLargeAttachment();
  const app = load({'browser-managed': {ok:true}, 'browser-capture':started,
    'browser-transfer':m=>transfer(m.operation==='accept'?'active':'failed')}, {download:file,activity:true});
  try {
    await app.evaluate('capturePreferencesReady');
    await app.onCreated(file);
    const action = {type:'continue-managed',id:file.id,startTime:file.startTime};
    const manual = app.message(action);
    await observe(app,file);
    assert.equal((await manual).ok,true);
    await app.onChanged({id:file.id,filename:{current:file.filename}});
    assert.equal(app.sent.filter(isBrowserSubmission).length,0);
    assert.equal(app.sent.filter(m=>m.type==='browser-managed'&&m.operation==='connect').length,1);
    assert.equal(file.state,'in_progress');
    assert.equal(file.paused,false);
    assert.ok(app.localData.vesperExplicitManagedDownloads.some(e=>e.id===file.id));
  } finally {app.stopWorker();}
});

test('native reservation refuses competing manual management', async () => {
  const file = newLargeAttachment();
  let release;
  const gate = new Promise(resolve => { release = resolve; });
  const app=load({'browser-capture':async()=>{await gate;return started;},'browser-transfer':m=>transfer(m.operation==='accept'?'active':'failed'),
    'browser-managed':{ok:true}}, {download:file,activity:true});
  try {
    await app.evaluate('capturePreferencesReady');
    await observe(app,file);
    const pending=app.onCreated(file);
    try {
      await waitFor(()=>app.sent.some(isBrowserSubmission),'Missing staged request');
      assert.equal((await app.message({type:'continue-managed',id:file.id,startTime:file.startTime})).ok,false);
    } finally {release();await pending;}
    assert.equal(app.sent.filter(m=>m.type==='browser-managed'&&m.operation==='connect').length,0);
    assert.equal(file.error,'USER_CANCELED');
  } finally {app.stopWorker();}
});

test('uncertain manual connect retains consent and prevents native replay after worker restart', async () => {
  const file=newLargeAttachment();
  const first=load({'browser-managed':{ok:false,code:'timeout'}},{download:file,activity:true});
  try {
    await first.evaluate('capturePreferencesReady');
    const result=await first.message({type:'continue-managed',id:file.id,startTime:file.startTime});
    assert.equal(result.ok,false);
    assert.equal(first.localData.vesperExplicitManagedDownloads.length,1);
  } finally {first.stopWorker();}
  const second=load({'browser-capture':started,'browser-transfer':m=>transfer(m.operation==='accept'?'active':'failed')},
    {download:file,activity:true,localData:first.localData});
  try {
    await second.evaluate('capturePreferencesReady');
    await observe(second,file);
    await second.onCreated(file);
    assert.equal(second.sent.filter(isBrowserSubmission).length,0);
    assert.equal(file.state,'in_progress');
    assert.equal(file.paused,false);
  } finally {second.stopWorker();}
});

test('an enrolled Chrome file can finish while the extension worker is asleep', async () => {
  const download = { id: 12, url: 'blob:https://example.com/export', filename: 'D:\\Chosen\\export.zip',
    state: 'in_progress', danger: 'safe', startTime: '2026-10-10T08:00:00.000Z', bytesReceived: 25 };
  const first = load({}, { download, activity: true, localData: { vesperExplicitManagedDownloads: [{id: download.id, startTime: download.startTime}] } });
  await first.onCreated(download);
  await first.recover();
  first.stopWorker();
  Object.assign(download, { state: 'complete', fileSize: 50, exists: true });
  const next = load({ 'browser-managed': { ok: true } }, { download, activity: true, localData: first.localData });
  await next.recover();
  assert.equal(next.sent.some(message => message.operation === 'complete'), false);
  assert.equal(download.state, 'complete');
  assert.deepEqual(next.actions, []);
});

test('format submission uses an opaque selection and rejects an out-of-range choice', async () => {
  const app = load({ 'media-select': { ok: true } });
  const mediaSession = 'edc1604be3d34136a798fca8addbcbcd';
  const msg = { type: 'media-select', mediaSession, formatChoice: 2, mode: 'queue', url: 'https://unrelated.example' };
  assert.equal((await app.message(msg)).ok, true);
  assert.equal((await app.message({ ...msg, formatChoice: 64 })).ok, false);
  assert.equal(app.sent.length, 1);
  assert.equal(app.sent[0].id, mediaSession + '-2-queue');
  assert.equal(app.sent[0].url, undefined);
});

test('manual requests to take ownership of an existing Chrome download are forbidden', async () => {
  const file = activeDownload();
  const app = load({ 'browser-submit': started }, { download: file });
  const result = await app.message({ type: 'move-download', downloadId: file.id });
  assert.equal(result.code, 'forbidden');
  assert.equal(file.paused, false);
  assert.equal(file.state, 'in_progress');
  assert.deepEqual(app.sent, []);
  assert.deepEqual(app.actions, []);
});

test('unsafe downloads remain exclusively Chrome-owned and are not exposed for manual moving', async () => {
  const file = { ...activeDownload(), danger: 'uncommon' };
  const app = load({}, { download: file });
  assert.equal((await app.message({ type: 'chrome-downloads' })).code, 'forbidden');
  assert.equal((await app.message({ type: 'move-download', downloadId: file.id })).code, 'forbidden');
  await app.onCreated(file);
  assert.equal(app.sent.length, 0);
  assert.equal(file.paused, false);
});

// The browser stamps this sender; a web page cannot forge the extension's own origin.
const contentScript = { tab: { id: 7, url: 'https://shop.example/item' }, url: 'https://shop.example/item', frameId: 0, documentId: 'doc-1' };

test('the native collection picker rejects a page-supplied cross-origin URL instead of opening the wrong page', async () => {
  const app = load({ 'media-review-open': { ok: true } });
  const result = await app.message({ type: 'native-picker', pageUrl: 'https://attacker.example/playlist' }, contentScript);

  assert.equal(result.ok, false);
  assert.equal(result.code, 'invalid');
  assert.equal(app.sent.some(message => message.type === 'media-review-open'), false);
});

test('a content script cannot use the commands reserved for VESPER pages', async () => {
  const file = activeDownload();
  const app = load({ 'browser-submit': started, 'browser-transfer': transfer('active'), hello: { ok: true },
    probe: { ok: true, data: { kind: 'direct' } }, submit: { ok: true }, 'media-review-open': { ok: true } },
    { download: file, signInPermission: true, prefs: { useSignIn: true } });
  await observe(app, file);
  const privileged = [
    { type: 'tab-state', tabId: 99 }, { type: 'chrome-downloads' }, { type: 'move-download', downloadId: file.id },
    { type: 'retry', id: 'anything' }, { type: 'submit', items: [{ url: 'https://bank.example/export.csv' }] },
    { type: 'describe', url: 'https://example.com/a.mp4' }, { type: 'hello' },
    { type: 'not-a-command' }
  ];
  for (const message of privileged)
    assert.equal((await app.message(message, contentScript)).code, 'forbidden', message.type);
  assert.equal(app.sent.length, 0, 'nothing reached VESPER');
  assert.equal(app.cookieLookups.length, 0, 'no cookies were read');
  assert.equal(file.paused, false);
});

test('in-page media picking works while even VESPER extension pages cannot claim Chrome downloads', async () => {
  const file = activeDownload();
  const app = load({ hello: { ok: true, message: 'VESPER is running.' } }, { download: file });
  await observe(app, file);
  assert.equal((await app.message({ type: 'media-select', mediaSession: 'bad' }, contentScript)).code, 'invalid');
  assert.equal((await app.message({ type: 'media-element' }, contentScript)).ok, true);

  const transfersPage = { tab: { id: 3, url: 'chrome-extension://vesper-test/transfers.html' },
    url: 'chrome-extension://vesper-test/transfers.html' };
  assert.equal((await app.message({ type: 'chrome-downloads' }, transfersPage)).code, 'forbidden');
  assert.equal((await app.message({ type: 'move-download', downloadId: file.id }, transfersPage)).code, 'forbidden');
  assert.equal((await app.message({ type: 'tab-state' }, transfersPage)).ok, true);
  assert.equal((await app.message({ type: 'hello' })).ok, true);
  assert.equal(file.paused, false);
});

test('messages from another extension or without a browser-stamped sender are refused', async () => {
  const app = load({ hello: { ok: true } });
  const page = 'chrome-extension://vesper-test/popup.html';
  for (const sender of [undefined, {}, { url: page }, { id: 'other-extension', url: 'chrome-extension://other-extension/popup.html' },
    { id: 'other-extension', url: page }, { id: 'vesper-test', url: 'https://vesper-test.example/popup.html' },
    { id: 'vesper-test', url: 'chrome-extension://vesper-test-evil/popup.html' }, { id: 'vesper-test', tab: { id: 1 }, url: 'file:///C:/page.html' }])
    assert.equal((await app.rawMessage({ type: 'hello' }, sender)).code, 'forbidden', JSON.stringify(sender));
  assert.equal((await app.rawMessage(null, { id: 'vesper-test', url: page })).code, 'forbidden');
  assert.equal(app.sent.length, 0);
});

// ---------------------------------------------------------------- sign-in cookies follow SameSite (VES-003)

const mediaOptionsReply = { ok: true, data: { title: 'Example video', choices: [{ index: 0, label: '720p' }] } };
const videoPage = 'https://www.youtube.com/watch?v=EK3tCffac5k';
const videoSender = { tab: { id: 17, url: videoPage }, url: videoPage, frameId: 0, documentId: 'doc-17' };
const videoOptionsMessage = (pageUrl, extra = {}) => ({
  type: 'media-options', pageUrl, playerPageUrl: pageUrl, playerUrl: '', generation: 1,
  mediaChangedAt: 0, playerPlaying: false, ...extra
});

test('passive media options are skipped on Facebook and X, and on a YouTube home preview', async () => {
  for (const page of ['https://www.facebook.com/reel/123456789012', 'https://fb.watch/abc123/',
    'https://x.com/home', 'https://twitter.com/home']) {
    const app = load({ 'media-options': mediaOptionsReply });
    const result = await app.message(videoOptionsMessage(page, { prefetch: true }),
      { url: page, tab: { id: 52, url: page, active: true }, frameId: 0, documentId: 'feed-doc' });
    assert.equal(result?.data?.prefetchSkipped, true, page);
    assert.equal(app.sent.some(message => message.type === 'media-options'), false, page);
    app.stopWorker();
  }

  const home = 'https://www.youtube.com/';
  const preview = videoPage;
  const app = load({ 'media-options': mediaOptionsReply });
  const result = await app.message(videoOptionsMessage(preview, { prefetch: true }),
    { url: home, tab: { id: 53, url: home, active: true }, frameId: 0, documentId: 'home-doc' });
  assert.equal(result?.data?.prefetchSkipped, true);
  assert.equal(app.sent.some(message => message.type === 'media-options'), false);
  app.stopWorker();
});

test('opening any HTTPS video picker uses sign-in after Chrome approves it', async () => {
  const pageUrl = 'https://www.tiktok.com/@author/video/1234567';
  const sender = { ...videoSender, tab: { id: 17, url: pageUrl }, url: pageUrl };
  const app = load({ 'media-options': mediaOptionsReply }, { signInPermission: true });
  const result = await app.message(videoOptionsMessage(pageUrl), sender);
  assert.equal(result.ok, true);
  assert.deepEqual(app.cookieLookups, [pageUrl]);
  assert.equal(app.sent[0].mediaAuth.cookie, 'session=test-value');
  assert.equal(app.sent[0].authorized, true);

  const unfamiliar = 'https://example.com/video';
  const generic = load({ 'media-options': mediaOptionsReply }, { signInPermission: true });
  await generic.message(videoOptionsMessage(unfamiliar), { ...sender, url: unfamiliar, tab: { id: 17, url: unfamiliar } });
  assert.deepEqual(generic.cookieLookups, [unfamiliar]);
  assert.equal(generic.sent[0].mediaAuth.cookie, 'session=test-value');

  for (const [address, opts, extra] of [
    [pageUrl, { signInPermission: false }, {}],
    [pageUrl, { signInPermission: true, prefs: { useSignIn: false } }, {}],
    [pageUrl, { signInPermission: true }, { prefetch: true }],
    ['http://example.com/video', { signInPermission: true }, {}]
  ]) {
    const blocked = load({ 'media-options': mediaOptionsReply }, opts);
    const reply = await blocked.message(videoOptionsMessage(address, extra), { ...sender, url: address, tab: { id: 17, url: address } });
    assert.deepEqual(blocked.cookieLookups, []);
    if (extra.prefetch) {
      assert.equal(reply.data.prefetchSkipped, true);
      assert.equal(blocked.sent.length, 0);
    } else assert.equal(blocked.sent[0].mediaAuth, undefined);
  }
});

test('video format prefetch defaults on and skips paused or unbound pages', async () => {
  const app = load({ 'media-options': mediaOptionsReply });
  const enabled = await app.message(videoOptionsMessage(videoPage, { prefetch: true }), videoSender);
  assert.equal(enabled.ok, true);
  assert.equal(app.sent.length, 1);

  const disabled = load({ 'media-options': mediaOptionsReply }, { localData: { vesperPaused: true } });
  const skipped = await disabled.message(videoOptionsMessage(videoPage, { prefetch: true }), videoSender);
  assert.equal(skipped.data.prefetchSkipped, true);
  assert.equal(disabled.sent.length, 0);

  const unsupported = load({ 'media-options': mediaOptionsReply });
  const page = 'https://example.com/article';
  const result = await unsupported.message(videoOptionsMessage(page, { prefetch: true }), {
    tab: { id: 17, url: page }, url: page, frameId: 0, documentId: 'doc-17'
  });
  assert.equal(result.data.prefetchSkipped, true);
  assert.equal(unsupported.sent.length, 0);
});

test('prefetched native session is promoted only for a scoped explicit picker', async () => {
  const token = 'aa'.repeat(16);
  const reply = {...mediaOptionsReply,data:{...mediaOptionsReply.data,mediaSession:token,speculativeMedia:true}};
  const app = load({'media-options':reply,'media-session-promote':{ok:true}});
  try {
    const input=videoOptionsMessage(videoPage,{playerKey:'player-1'});
    assert.equal((await app.message({...input,prefetch:true},videoSender)).ok,true);
    assert.deepEqual(app.sent.map(m=>m.type),['media-options']);
    assert.equal(app.sent[0].speculativeMedia,true);
    const click=await app.message(input,videoSender);
    assert.equal(click.ok,true);
    assert.deepEqual(app.sent.map(m=>m.type),['media-options','media-session-promote']);
    assert.equal(app.sent[1].mediaSession,token);
    assert.equal(app.sent[1].formatChoice,undefined);
    assert.equal((await app.message(input,videoSender)).ok,true);
    assert.equal(app.sent.length,2);
  } finally {app.stopWorker();}
});

test('evicted prefetch is discarded rather than displayed as usable', async () => {
  const reply = {...mediaOptionsReply,data:{...mediaOptionsReply.data,mediaSession:'bb'.repeat(16),speculativeMedia:true}};
  const app=load({'media-options':reply,'media-session-promote':{ok:false,code:'expired-selection'}});
  try {
    const input=videoOptionsMessage(videoPage,{playerKey:'player-1'});
    await app.message({...input,prefetch:true},videoSender);
    assert.equal((await app.message(input,videoSender)).code,'expired-selection');
    assert.equal((await app.message(input,videoSender)).code,'expired-selection');
    assert.equal(app.sent.filter(m=>m.type==='media-options').length,2);
  } finally {app.stopWorker();}
});

test('picker joins an in-flight anonymous prefetch of the exact same player', async () => {
  let complete, started;
  const ready = new Promise(resolve => { started = resolve; });
  const reply = new Promise(resolve => { complete = resolve; });
  const app = load({ 'media-options': () => { started(); return reply; } });
  const warm = app.message(videoOptionsMessage(videoPage, { prefetch: true }), videoSender);
  await ready;
  const click = app.message(videoOptionsMessage(videoPage, { playerFacts: { durationSeconds: 60, height: 720 } }), videoSender);
  await new Promise(resolve => setImmediate(resolve));
  assert.equal(app.sent.filter(message => message.type === 'media-options').length, 1);
  complete(mediaOptionsReply);
  assert.deepEqual((await click).data.choices, mediaOptionsReply.data.choices);
  assert.equal((await warm).ok, true);
});

test('prefetch never uses cookies or starts on a hidden, incognito, unbound or paused tab', async () => {
  for (const [sender, extra, localData] of [
    [{ ...videoSender, tab: { ...videoSender.tab, active: false } }, {}, {}],
    [{ ...videoSender, tab: { ...videoSender.tab, incognito: true } }, {}, {}],
    [{ ...videoSender, documentId: undefined }, {}, {}],
    [videoSender, { generation: 0 }, {}],
    [videoSender, {}, { vesperPaused: true }]
  ]) {
    const app = load({ 'media-options': mediaOptionsReply }, { signInPermission: true, localData });
    const result = await app.message(videoOptionsMessage(videoPage, { prefetch: true, ...extra }), sender);
    assert.equal(result?.data?.prefetchSkipped, true);
    assert.equal(app.sent.length, 0);
    assert.equal(app.cookieLookups.length, 0);
  }
});

test('warm formats stay usable beyond thirty seconds, but not beyond the native expiry', async () => {
  const expiresAt = new Date(Date.now() + 70_000).toISOString();
  const reply = { ...mediaOptionsReply, data: { ...mediaOptionsReply.data, formatsExpireAt: expiresAt } };
  const app = load({ 'media-options': reply });
  await app.message(videoOptionsMessage(videoPage, { prefetch: true }), videoSender);
  app.advanceTime(40_000);
  await app.message(videoOptionsMessage(videoPage), videoSender);
  assert.equal(app.sent.length, 1);
  app.advanceTime(26_000);
  await app.message(videoOptionsMessage(videoPage), videoSender);
  assert.equal(app.sent.length, 2);
});

test('a changed video generation cannot reuse an earlier prepared selection', async () => {
  const app = load({ 'media-options': mediaOptionsReply });
  await app.message(videoOptionsMessage(videoPage, { prefetch: true }), videoSender);
  await app.message(videoOptionsMessage(videoPage, { generation: 2 }), videoSender);
  assert.equal(app.sent.length, 2);
});

test('background prefetch obeys site retry deadlines without delaying explicit picker clicks', async () => {
  const retryAt = new Date(Date.now() + 180_000).toISOString();
  const app = load({ 'media-options': { ok: false, code: 'rate-limited', data: { retryAt } } });
  const first = await app.message(videoOptionsMessage(videoPage, { prefetch: true }), videoSender);
  assert.equal(first.code, 'rate-limited');
  app.advanceTime(20_000);
  const other = 'https://www.youtube.com/watch?v=abcdefghijk';
  const sender = { ...videoSender, tab: { id: 18, url: other }, url: other, documentId: 'doc-18' };
  const second = await app.message(videoOptionsMessage(other, { prefetch: true }), sender);
  assert.equal(second.data.prefetchSkipped, true);
  assert.equal(app.sent.length, 1);
  app.advanceTime(161_000);
  await app.message(videoOptionsMessage(other, { prefetch: true }), sender);
  assert.equal(app.sent.length, 2);
});

test('a signed-in picker click gets fresh formats after anonymous prefetch', async () => {
  const app = load({ 'media-options': mediaOptionsReply }, {
    signInPermission: true,
    cookies: [{ name: 'session', value: 'test-value', path: '/' }, { name: 'watch-only', value: 'restricted', path: '/watch' }]
  });
  await app.message(videoOptionsMessage(videoPage, { prefetch: true }), videoSender);
  await app.message(videoOptionsMessage(videoPage), videoSender);
  const requests = app.sent.filter(request => request.type === 'media-options');
  assert.equal(requests.length, 2);
  assert.equal(requests[0].mediaAuth, undefined);
  assert.equal(requests[1].mediaAuth.cookie, 'session=test-value');
});

test('an identified Dailymotion embed loads formats before listing observed streams', async () => {
  const app = load({ 'media-options': mediaOptionsReply });
  const page = 'https://geo.dailymotion.com/player.html?video=x7abc1';
  const sender = { url: page, tab: { id: 7 }, frameId: 2, documentId: 'active-player' };
  const now = Date.now();
  for (const name of ['master', 'alternate']) {
    await app.onMedia({ url: `https://cdn.example/${name}.m3u8`, tabId: 7, frameId: 2,
      documentId: sender.documentId, method: 'GET', statusCode: 200, type: 'xmlhttprequest', timeStamp: now });
  }
  const result = await app.message(videoOptionsMessage(page, {
    playerUrl: 'blob:https://geo.dailymotion.com/player', playerPlaying: true, mediaChangedAt: now
  }), sender);
  assert.equal(app.sent[0].url, page);
  assert.deepEqual(result.data.choices, mediaOptionsReply.data.choices);
  assert.equal(result.data.sourceChoices, undefined);
});

test('prepared formats are reused, refreshed on request and expire quickly', async () => {
  const app = load({ 'media-options': mediaOptionsReply });
  const prefetched = await app.message(videoOptionsMessage(videoPage, { prefetch: true }), videoSender);
  assert.equal(prefetched.ok, true);
  assert.equal(app.sent.filter(message => message.type === 'media-options').length, 1);

  const click = await app.message(videoOptionsMessage(videoPage, { playerFacts: { durationSeconds: 61, height: 720 } }), videoSender);
  assert.deepEqual(click.data.choices, mediaOptionsReply.data.choices);
  assert.equal(app.sent.filter(message => message.type === 'media-options').length, 1);

  await app.message(videoOptionsMessage(videoPage, { refresh: true }), videoSender);
  assert.equal(app.sent.filter(message => message.type === 'media-options').length, 2);

  app.advanceTime(31_000);
  await app.message(videoOptionsMessage(videoPage), videoSender);
  assert.equal(app.sent.filter(message => message.type === 'media-options').length, 3);
});

test('generic player prefetch requires a media URL observed by Chrome', async () => {
  const app = load({ 'media-options': mediaOptionsReply });
  const pageUrl = 'https://example.com/watch';
  const mediaUrl = 'https://media.example/video.mp4';
  const sender = { tab: { id: 22, url: pageUrl }, url: pageUrl, frameId: 0, documentId: 'doc-22' };
  await app.onMedia({ url: mediaUrl, method: 'GET', type: 'media', statusCode: 200, tabId: 22, frameId: 0, documentId: 'doc-22',
    responseHeaders: [{ name: 'Content-Type', value: 'video/mp4' }, { name: 'Content-Length', value: '1000' }] });

  await app.message(videoOptionsMessage(pageUrl, { playerUrl: mediaUrl, prefetch: true }), sender);
  const request = app.sent.find(message => message.type === 'media-options');
  assert.equal(request.candidates[0].url, mediaUrl);
});

test('a click during range prefetch gets picker choices from a single verification', async () => {
  const page = 'https://example.com/watch/current';
  const url = 'https://media.example/current.webm';
  const sender = { tab: { id: 22, url: page }, url: page, frameId: 0, documentId: 'range-doc' };
  let started, complete;
  const verifying = new Promise(resolve => { started = resolve; });
  const result = new Promise(resolve => { complete = resolve; });
  const app = load({ 'media-range-options': () => { started(); return result; } });
  const message = videoOptionsMessage(page, { playerUrl: url, playerHasMedia: true,
    playerKey: 'media-1', mediaChangedAt: Date.now(), title: 'Current video' });
  try {
    await app.onMedia({ url, method: 'GET', type: 'media', statusCode: 206, tabId: 22,
      frameId: 0, documentId: sender.documentId, timeStamp: Date.now(),
      responseHeaders: responseHeaders({ 'Content-Type': 'video/webm', 'Content-Range': 'bytes 0-999/700000',
        'Content-Length': '1000', ETag: '"current"' }) });

    const preview = await app.message({ ...message, prefetch: true, mutedLoop: true }, sender);
    assert.equal(preview.data.prefetchSkipped, true);
    assert.equal(app.sent.length, 0);

    const warm = app.message({ ...message, prefetch: true }, sender);
    await verifying;
    const click = app.message(message, sender);
    await new Promise(resolve => setImmediate(resolve));
    complete(mediaOptionsReply);
    const prepared = await warm;
    assert.equal(prepared.data.prepared, true);
    const reply = await click;
    assert.equal(reply.ok, true);
    assert.ok(reply.data.choices?.length || reply.data.sourceChoices?.length);
    assert.deepEqual(app.sent.map(request => request.type), ['media-range-options']);
    assert.equal(app.sent[0].candidates[0].observedETag, '"current"');

    await app.message({ ...message, generation: 2 }, sender);
    assert.equal(app.sent.length, 2, 'A recycled player gets a fresh check.');
  } finally { app.stopWorker(); }
});

test('verified playback evidence prepares an unfamiliar stream and reuses the check on click', async () => {
  const page = 'https://example.com/watch/current';
  const manifest = 'https://media.example/asset-481562/master.m3u8';
  const fragment = 'https://media.example/asset-481562/segment.m4s';
  const digest = Buffer.from(await webcrypto.subtle.digest('SHA-256', new TextEncoder().encode(fragment))).toString('hex');
  const sender = { tab: { id: 22, url: page }, url: page, frameId: 0, documentId: 'stream-doc' };
  const app = load({ 'media-source-options': { ...mediaOptionsReply, data: { ...mediaOptionsReply.data, playbackMatches: 1 } } });
  const message = videoOptionsMessage(page, { playerUrl: 'blob:https://example.com/current', playerHasMedia: true,
    playerKey: 'media-1', mediaChangedAt: Date.now(), title: 'Current stream',
    playerResourceFingerprints: [digest], playerFragmentUrls: [fragment] });
  try {
    await app.onMedia({ url: manifest, method: 'GET', type: 'xmlhttprequest', statusCode: 200, tabId: 22,
      frameId: 0, documentId: sender.documentId, timeStamp: Date.now(),
      responseHeaders: [{ name: 'Content-Type', value: 'application/vnd.apple.mpegurl' }] });

    const skipped = await app.message({ ...message, prefetch: true, playerResourceFingerprints: [] }, sender);
    assert.equal(skipped.data?.prefetchSkipped, true);
    assert.equal(app.sent.length, 0);

    const prepared = await app.message({ ...message, prefetch: true }, sender);
    assert.deepEqual(structuredClone(prepared.data), { prepared: true });
    assert.deepEqual(app.sent.map(request => request.type), ['media-source-options']);
    assert.equal(app.sent[0].candidates[0].url, manifest);
    const opened = await app.message(message, sender);
    assert.equal(opened.ok, true);
    assert.equal(app.sent.length, 1, 'The click reuses the successful verification.');

    assert.equal((await app.message({ ...message, generation: 2 }, sender)).ok, true);
    assert.equal(app.sent.length, 2, 'A new player generation gets its own check.');
  } finally { app.stopWorker(); }
});

test('unconfirmed signed submissions stay in session storage and expire', async () => {
  const url = 'https://cdn.example/video.mp4?sig=short-lived-token';
  const app = load({ submit: { ok: false, code: 'host-error', message: 'VESPER did not answer.' } });
  await app.message({ type: 'submit', pageUrl: 'https://example/page', items: [{ url }] });

  assert.equal((await app.local.get('pending')).pending, undefined);
  assert.ok(JSON.stringify(app.sessionData.pending).includes(url));
  const id = app.sent[0].id;
  assert.equal(app.sessionData.pending[id].request.authorized, false);

  app.advanceTime(31 * 60_000);
  await app.message({ type: 'tab-state', tabId: 1 });
  assert.deepEqual(app.sessionData.pending, {});
});

test('legacy persistent pending entries migrate without cookie headers', async () => {
  const url = 'https://cdn.example/video.mp4?sig=legacy-token';
  const localData = { pending: { old: { at: Date.now(), request: { id: 'old', authorized: true, items: [{ url, cookie: 'sid=secret' }] } } } };
  const app = load({}, { localData });
  await app.evaluate('pendingReady');

  assert.equal((await app.local.get('pending')).pending, undefined);
  assert.equal(app.sessionData.pending.old.request.authorized, false);
  assert.equal(app.sessionData.pending.old.request.items[0].cookie, undefined);
  assert.equal(app.sessionData.pending.old.request.items[0].url, url);
});

const cookieJar = [
  { name: 'strict', value: 's', sameSite: 'strict' }, { name: 'lax', value: 'l', sameSite: 'lax' },
  { name: 'none', value: 'n', sameSite: 'no_restriction' }, { name: 'plain', value: 'p', sameSite: 'unspecified' }
];
const everyCookie = 'strict=s; lax=l; none=n; plain=p';
const withoutStrict = 'lax=l; none=n; plain=p';

test('a link on another site never carries SameSite=Strict cookies to VESPER', async () => {
  const cases = [
    [{ pageUrl: 'https://bank.example/home' }, everyCookie],                       // same site
    [{ pageUrl: 'https://www.bank.example/home' }, withoutStrict],                 // exact-host fallback withholds across subdomains
    [{ pageUrl: 'https://forum.example/thread' }, withoutStrict],                  // another site
    [{ pageUrl: 'https://evilbank.example/' }, withoutStrict],                     // look-alike host
    [{ pageUrl: 'https://bank.example.evil.test/' }, withoutStrict],
    [{ pageUrl: 'http://bank.example/home' }, withoutStrict],                      // same host over plain http
    [{ pageUrl: 'https://example/' }, withoutStrict],                              // a bare suffix is not a parent site
    [{ pageUrl: 'https://bank.example/home', frameUrl: 'https://ads.example/frame' }, withoutStrict],   // the link sits in a foreign frame
    [{}, withoutStrict]                                                            // unknown origin is treated as another site
  ];
  for (const [where, expected] of cases) {
    const app = load({ submit: { ok: true } }, { signInPermission: true, prefs: { useSignIn: true },
      localData: { signInHosts: ['bank.example'] }, cookies: cookieJar });
    await app.onContextClicked({ menuItemId: 'vesper-download', linkUrl: 'https://bank.example/export.csv', ...where }, undefined);
    assert.equal(app.sent[0].items[0].cookie, expected, JSON.stringify(where));
    assert.equal(app.sent[0].authorized, true);
  }
});

test('sibling subdomains are treated as different sites, which can only withhold a cookie', async () => {
  const app = load({ submit: { ok: true } }, { signInPermission: true, prefs: { useSignIn: true },
    localData: { signInHosts: ['alice.pages.example'] }, cookies: cookieJar });
  await app.onContextClicked({ menuItemId: 'vesper-download', linkUrl: 'https://alice.pages.example/file.zip', pageUrl: 'https://mallory.pages.example/' }, undefined);
  assert.equal(app.sent[0].items[0].cookie, withoutStrict);
});

test('public-suffix tenant hosts do not receive each other’s Strict cookies', async () => {
  const app = load({ submit: { ok: true } }, { signInPermission: true, prefs: { useSignIn: true },
    localData: { signInHosts: ['user.github.io'] }, cookies: cookieJar });
  await app.onContextClicked({ menuItemId: 'vesper-download', linkUrl: 'https://user.github.io/export.zip', pageUrl: 'https://github.io/' }, undefined);
  assert.equal(app.sent[0].items[0].cookie, withoutStrict);
});

// ---------------------------------------------------------------- matching Chrome's download to its response

const responseHeaders = headers => Object.entries(headers).map(([name, value]) => ({ name, value }));
const zipHeaders = { 'Content-Length': '1000', ETag: '"version-1"', 'Content-Type': 'application/zip', 'Content-Disposition': 'attachment' };
const decisions = app => app.sessionData.vesperCaptureDecisions || [];
const outcomeOf = app => decisions(app)[0]?.outcome;

// ---------------------------------------------------------------- telling the user why Chrome kept a download (VES-021)

test('legacy modes migrate once and keep other preferences and a later resume', async () => {
  for (const [legacy, localPause, paused] of [
    [{ intercept: true, route: 'auto', handoff: 'download' }, false, false],
    [{ intercept: false }, false, true],
    [{ route: 'chrome' }, false, true],
    [{ handoff: 'queue' }, false, true],
    [{ intercept: true }, true, true]
  ]) {
    const syncData = { ...legacy, theme: 'dark', useSignIn: false };
    const app = load({}, { syncData, localData: { vesperPaused: localPause, prefetchFormats: false, vesperSeen: true } });
    await app.evaluate('browserPreferencesReady');
    assert.equal(app.localData.vesperPaused, paused);
    assert.equal(app.localData.vesperPauseMigrated, true);
    for (const key of ['intercept', 'route', 'handoff']) assert.equal(Object.hasOwn(syncData, key), false);
    for (const key of ['prefetchFormats', 'vesperSeen']) assert.equal(Object.hasOwn(app.localData, key), false);
    assert.equal(syncData.theme, 'dark');
    assert.equal(syncData.useSignIn, false);
    await app.local.set({ vesperPaused: false });
    const restarted = load({}, { syncData, localData: app.localData });
    await restarted.evaluate('browserPreferencesReady');
    assert.equal(restarted.localData.vesperPaused, false);
    if (!localPause && paused) {
      const otherProfile = load({}, { syncData });
      await otherProfile.evaluate('browserPreferencesReady');
      assert.equal(otherProfile.localData.vesperPaused, true);
    }
  }
});

// ---------------------------------------------------------------- right-clicking a player-made video (issue 5)

test('the download action opens Find media for the clicked YouTube Mix card', async () => {
  const page = 'https://www.youtube.com/watch?v=abcdefghijk&list=RDabcdefghijk';
  const tab = { id: 9, url: 'https://www.youtube.com/' };
  const app = load({ 'media-review-open': { ok: true } });
  for (const media of [
    {}, { mediaType: 'video', srcUrl: 'blob:https://www.youtube.com/preview' }, { mediaType: 'video' }
  ]) {
    await app.onContextClicked({ menuItemId: 'vesper-download', linkUrl: page, pageUrl: tab.url, ...media }, tab);
    assert.equal(app.sent.at(-1).type, 'media-review-open');
    assert.equal(app.sent.at(-1).url, page);
  }
  assert.equal(app.sent.length, 3);
});

test('the clicked TikTok card takes precedence over its temporary preview file', async () => {
  const page = 'https://www.tiktok.com/@owner/video/12345';
  const tab = { id: 9, url: 'https://www.tiktok.com/' };
  const app = load({ 'media-review-open': { ok: true } });
  await app.onContextClicked({ menuItemId: 'vesper-download', mediaType: 'video', linkUrl: page,
    srcUrl: 'https://cdn.example/preview.mp4', pageUrl: tab.url }, tab);
  assert.equal(app.sent[0].type, 'media-review-open');
  assert.equal(app.sent[0].url, page);
});

test('an unavailable generated file explains the failure in the clicked frame', async () => {
  const app = load();
  await app.onContextClicked({ menuItemId: 'vesper-download', linkUrl: 'blob:https://example.com/item', frameId: 2 }, { id: 3 });
  assert.equal(app.sent.length, 0);
  const notice = app.tabMessages.at(-1);
  assert.equal(notice.options.frameId, 2);
  assert.equal(notice.message.type, 'vesper-context-notice');
  assert.match(notice.message.reply.message, /browser file is no longer available/);
});

test('right-clicking a blob video opens the media picker for the page instead of failing silently', async () => {
  const app = load({ 'media-review-open': { ok: true } });
  const tab = { id: 9, url: 'https://video.example/watch?v=abc' };
  await app.onContextClicked({ menuItemId: 'vesper-download', mediaType: 'video', srcUrl: 'blob:https://video.example/6f1c-uuid', pageUrl: tab.url }, tab);
  assert.equal(app.sent.length, 1);
  assert.equal(app.sent[0].type, 'media-review-open');
  assert.equal(app.sent[0].url, tab.url);
  assert.equal([...app.badges].at(-1).text, '✓');
});

test('right-clicking an ordinary video still downloads it directly', async () => {
  const app = load({ submit: { ok: true } });
  const tab = { id: 9, url: 'https://cdn.example/page' };
  await app.onContextClicked({ menuItemId: 'vesper-download', mediaType: 'video', srcUrl: 'https://cdn.example/clip.mp4', pageUrl: tab.url }, tab);
  assert.equal(app.sent[0].type, 'submit');
  assert.equal(app.sent[0].items[0].url, 'https://cdn.example/clip.mp4');
});

test('download action queues context submissions and verified early captures', async () => {
  const app = load({ submit: { ok: true }, 'browser-submit': started, 'browser-transfer': transfer('active') },
    { prefs: { downloadAction: 'queue' }, earlyFetch: async url => earlyHeaders(url) });
  try {
    const tab = { id: 9, url: 'https://cdn.example/page' };
    await app.onContextClicked({ menuItemId: 'vesper-download', mediaType: 'video', srcUrl: 'https://cdn.example/clip.mp4', pageUrl: tab.url }, tab);
    assert.equal(app.sent.find(r => r.type === 'submit').mode, 'queue');
    assert.equal((await app.message({type:'early-download',url:earlyUrl},earlySender)).ok,true);
    assert.equal(app.sent.find(isBrowserSubmission).mode,'queue');
  } finally { app.stopWorker(); }
});

test('right-clicking a blob video in a frame uses that frame for discovery and sign-in', async () => {
  const frameUrl = 'https://player.example/embed';
  const app = load({ 'media-review-open': { ok: true } }, {
    prefs: { useSignIn: true }, signInPermission: true,
    localData: { signInHosts: ['player.example'] },
    cookies: [{ name: 'session', value: 'authorized', sameSite: 'lax', path: '/' }]
  });
  const tab = { id: 9, url: 'https://video.example/watch' };
  await app.onContextClicked({ menuItemId: 'vesper-download', mediaType: 'video',
    srcUrl: 'blob:https://player.example/video', pageUrl: tab.url, frameUrl, frameId: 2 }, tab);

  assert.equal(app.sent.length, 1);
  assert.equal(app.sent[0].type, 'media-review-open');
  assert.equal(app.sent[0].url, frameUrl);
  assert.equal(app.sent[0].authorized, true);
  assert.equal(app.sent[0].mediaAuth.cookie, 'session=authorized');
  assert.equal(app.sent.some(message => message.type === 'submit'), false);
  assert.equal(app.tabMessages[0].message.type, 'vesper-open-picker');
});

test('the download action opens the existing picker for a blob-backed player', async () => {
  const app = load({}, { playerPicker: true });
  const tab = { id: 11, url: 'https://video.example/watch' };

  await app.onContextClicked({ menuItemId: 'vesper-download', mediaType: 'video',
    srcUrl: 'blob:https://video.example/watch', pageUrl: tab.url, frameUrl: tab.url, frameId: 0 }, tab);

  assert.equal(app.tabMessages[0].message.type, 'vesper-open-picker');
  assert.equal(app.tabMessages[0].options.frameId, 0);
  assert.equal(app.sent.length, 0);
});

test('Only supported Chrome right-click actions are registered', async () => {
  const app = load();
  await app.install();
  const registered = app.contextMenuItems.map(menu => [menu.id, Array.from(menu.contexts).join(',')]);
  assert.deepEqual(registered, [
    ['vesper-download', 'link,video,audio'], ['vesper-transfers', 'action'], ['vesper-follow-active', 'action']
  ]);
});



test('right-clicking a blob video on a page that cannot be inspected says so', async () => {
  const app = load({ 'media-review-open': { ok: true } });
  await app.onContextClicked({ menuItemId: 'vesper-download', mediaType: 'video', srcUrl: 'blob:file:///tmp/x', pageUrl: 'file:///tmp/page.html' },
    { id: 9, url: 'file:///tmp/page.html' });
  assert.equal(app.sent.length, 0);
  assert.equal([...app.badges].at(-1).text, '!');
});

// ---------------------------------------------------------------- ownership (issue 4)
test('a download that finishes in Chrome before any handoff is left entirely alone', async () => {
  const file = { ...activeDownload(), state: 'complete' };
  const app = load({ 'browser-submit': started }, { download: file });
  await observe(app, file);
  await app.onCreated(file);
  await app.onChanged({ id: file.id, state: { current: 'complete' } });
  assert.equal(app.sent.length, 0);
  assert.deepEqual(app.actions, []);
});

test('media responses no longer wake the download-capture listeners', async () => {
  // The capture listeners register with document types only (VES-020).
  const source = readFileSync(new URL('../../extension/browser-downloads.js', import.meta.url), 'utf8');
  assert.match(source, /DOWNLOAD_TYPES = \['main_frame', 'sub_frame', 'other'\]/);
  assert.doesNotMatch(source.split('DOWNLOAD_TYPES')[0], /'xmlhttprequest'/);
});

// ---------------------------------------------------------------- "Download part" from the extension (VES-023)

test('a media selection carries its time range to VESPER and refuses an impossible one', async () => {
  const session = 'a'.repeat(32);
  const app = load({ 'media-select': { ok: true }, 'media-options': { ok: true,
    data: { mediaSession: session, choices: [{ index: 1, label: '720p' }] } } });
  const scope = { pageUrl: contentScript.url, playerPageUrl: contentScript.url, playerUrl: '', playerKey: 'player-1', generation: 1 };
  assert.equal((await app.message({ type: 'media-options', ...scope }, contentScript)).ok, true);
  const base = { type: 'media-select', mediaSession: session, formatChoice: 1, mode: 'download', ...scope };
  const ok = await app.message({ ...base, range: { start: 72, end: 102 } }, contentScript);
  assert.equal(ok.ok, true);
  assert.deepEqual(structuredClone(app.sent.at(-1).range), { start: 72, end: 102 });
  assert.notEqual(app.sent.at(-1).id, `${session}-1-download`, 'a clipped request has its own id');
  for (const range of [{ start: 10, end: 5 }, { start: -1, end: 5 }, { start: 0, end: Infinity }, { start: 'a', end: 5 }])
    assert.equal((await app.message({ ...base, range }, contentScript)).code, 'invalid');
  const plain = await app.message(base, contentScript);
  assert.equal(plain.ok, true);
  assert.equal(app.sent.at(-1).range, undefined);
});

test('native format sessions are bound to the requesting document, player and generation', async () => {
  const token = 'b'.repeat(32);
  const app = load({ 'media-options': { ok: true, data: { mediaSession: token, choices: [{ index: 0 }] } },
    'media-select': { ok: true } });
  const scope = { pageUrl: videoPage, playerPageUrl: videoPage, playerKey: 'player-1', generation: 1, playerUrl: '' };
  const select = { type: 'media-select', mediaSession: token, formatChoice: 0, mode: 'download', ...scope };
  assert.equal((await app.message(select, videoSender)).code, 'expired-selection');
  assert.equal((await app.message({ type: 'media-options', ...scope }, videoSender)).ok, true);
  for (const [changes, sender] of [
    [{ playerKey: 'player-2' }, videoSender],
    [{ generation: 2 }, videoSender],
    [{ playerUrl: 'https://example.com/other.mp4' }, videoSender],
    [{ pageUrl: 'https://www.youtube.com/watch?v=abcdefghijk' }, videoSender],
    [{}, { ...videoSender, documentId: 'other-document' }],
    [{}, { ...videoSender, frameId: 1 }],
    [{}, { ...videoSender, tab: { ...videoSender.tab, id: 99 } }]
  ]) assert.equal((await app.message({ ...select, ...changes }, sender)).code, 'expired-selection');
  assert.equal(app.sent.filter(r => r.type === 'media-select').length, 0);
  assert.equal((await app.message(select, videoSender)).ok, true);
  assert.equal((await app.message(select, videoSender)).ok, true);
  assert.equal(app.sent.at(-1).id, app.sent.at(-2).id);
});

test('prefetch alone cannot establish a native download selection', async () => {
  const token = 'c'.repeat(32);
  const app = load({ 'media-options': { ok: true, data: { mediaSession: token, choices: [{ index: 0 }] } },
    'media-select': { ok: true } });
  const scope = { pageUrl: videoPage, playerPageUrl: videoPage, playerKey: 'player-1', generation: 1, playerUrl: '' };
  const select = { type: 'media-select', mediaSession: token, formatChoice: 0, mode: 'download', ...scope };
  assert.equal((await app.message({ type: 'media-options', prefetch: true, ...scope }, videoSender)).ok, true);
  assert.equal((await app.message(select, videoSender)).code, 'expired-selection');
  assert.equal((await app.message({ type: 'media-options', ...scope }, videoSender)).ok, true);
  assert.equal((await app.message(select, videoSender)).ok, true);
});

test('scoped format sessions survive worker restart without retaining raw player URLs', async () => {
  const sessionData = {};
  const token = 'd'.repeat(32);
  const replies = { 'media-options': { ok: true, data: { mediaSession: token, choices: [{ index: 0 }] } },
    'media-select': { ok: true } };
  const app = load(replies, { sessionData });
  const scope = { pageUrl: videoPage, playerPageUrl: videoPage, playerKey: 'player-1', generation: 1, playerUrl: 'blob:https://www.youtube.com/secret-test-source' };
  assert.equal((await app.message({ type: 'media-options', ...scope }, videoSender)).ok, true);
  assert.ok(sessionData.vesperFormatSessions.length === 1);
  assert.equal(JSON.stringify(sessionData.vesperFormatSessions).includes('secret-test-source'), false);
  const restarted = load(replies, { sessionData });
  const select = { type: 'media-select', mediaSession: token, formatChoice: 0, mode: 'download', ...scope };
  assert.equal((await restarted.message(select, videoSender)).ok, true);
  restarted.advanceTime(601_000);
  assert.equal((await restarted.message(select, videoSender)).code, 'expired-selection');
});

test('revoked media policy allows only a prior receipt, never a new submission', async () => {
  const token = 'e'.repeat(32);
  let blocked = false;
  const accepted = new Set();
  const app = load({
    hello: () => ({ ok: true, data: { siteRules: { neverCaptureHosts: blocked ? ['www.youtube.com'] : [] } } }),
    'media-options': { ok: true, data: { mediaSession: token, choices: [{ index: 0 }] } },
    'media-select': request => { accepted.add(request.id); return { ok: true }; },
    'media-selection-status': request => ({ ok: accepted.has(request.id) })
  });
  const scope = { pageUrl: videoPage, playerPageUrl: videoPage, playerKey: 'player-1', generation: 1, playerUrl: '' };
  const select = { type: 'media-select', mediaSession: token, formatChoice: 0, mode: 'download', ...scope };
  assert.equal((await app.message({ type: 'media-options', ...scope }, videoSender)).ok, true);
  assert.equal((await app.message(select, videoSender)).ok, true);
  blocked = true;
  assert.equal((await app.message(select, videoSender)).ok, true);
  assert.equal((await app.message({ ...select, mode: 'queue' }, videoSender)).code, 'expired-selection');
  assert.equal(app.sent.filter(r => r.type === 'media-select').length, 1);
  assert.equal(app.sent.filter(r => r.type === 'media-selection-status').length, 2);
});

test('lost media acceptance is reconciled by receipt without replaying the enqueue',async()=>{
  const token='e'.repeat(32);
  for(const mode of ['accepted','unknown','refused']){
    const app=load({
      'media-options':{ok:true,data:{mediaSession:token,choices:[{index:0}]}},
      'media-select':{ok:false,code:mode==='refused'?'site-capture-disabled':'timeout'},
      'media-selection-status':{ok:mode==='accepted',results:[{status:'already-submitted'}]}
    });
    try{
      const scope={pageUrl:videoPage,playerPageUrl:videoPage,playerKey:'player-1',generation:1,playerUrl:''};
      assert.equal((await app.message({type:'media-options',...scope},videoSender)).ok,true);
      const reply=await app.message({type:'media-select',mediaSession:token,formatChoice:0,mode:'download',...scope},videoSender);
      const submitted=app.sent.filter(r=>r.type==='media-select');
      const receipts=app.sent.filter(r=>r.type==='media-selection-status');
      assert.equal(submitted.length,1,mode);
      assert.equal(receipts.length,mode==='refused'?0:1,mode);
      if(receipts.length)assert.equal(receipts[0].id,submitted[0].id);
      assert.equal(reply.ok,mode==='accepted',mode);
      if(mode==='accepted')assert.equal(reply.recoveredReceipt,true);
      if(mode==='unknown')assert.equal(reply.code,'timeout');
    }finally{app.stopWorker();}
  }
});


test('long media intent keys satisfy the native protocol and recover the same durable receipt', async () => {
  const token = 'e'.repeat(32);
  const accepted = new Set();
  const app = load({
    'media-select': request => {
      assert.match(request.id, /^[a-zA-Z0-9_-]{8,64}$/);
      accepted.add(request.id);
      return {ok:false,code:'timeout'};
    },
    'media-selection-status': request => ({ok:accepted.has(request.id),results:[{status:'already-submitted'}]})
  });
  try {
    const base = {type:'media-select',mediaSession:token,formatChoice:63,mode:'download'};
    const clip = {start:12345678.123,end:12345679.456};
    const intent = {audioTrack:'en.original',subtitles:['en','es'],includeAutoSubtitles:true,embedSubtitles:true,range:clip};
    for (const value of [base,{...base,...intent},{...base,...intent,subtitles:['es','en']},
      {...base,...intent,range:{...clip,end:clip.end+1}},{...base,...intent,mode:'queue'}]) {
      const result = await app.message(value);
      assert.equal(result.ok,true);
      assert.equal(result.recoveredReceipt,true);
    }
    const ids = app.sent.filter(r=>r.type==='media-select').map(r=>r.id);
    const receipts = app.sent.filter(r=>r.type==='media-selection-status').map(r=>r.id);
    assert.deepEqual(ids,receipts);
    assert.equal(ids[0],token+'-63-download');
    assert.equal(ids[1],ids[2]);
    assert.notEqual(ids[1],ids[3]);
    assert.notEqual(ids[1],ids[4]);
  } finally {app.stopWorker();}
});

test('removed page scanning commands cannot submit downloads', async () => {
  const app = load();
  try {
    const reply = await app.message({ type: 'smart-submit', items:[{url:'https://files.example/a.zip'}] },
      {tab:{id:7,url:'https://page.example/list'},frameId:0,documentId:'doc'});
    assert.notEqual(reply?.ok,true);
    assert.equal(app.sent.length,0);
  } finally {app.stopWorker();}
});

test('media track intents get safe distinct idempotency keys', async () => {
  const app = load({ 'media-select': { ok: true } });
  const base = { type: 'media-select', mediaSession: 'edc1604be3d34136a798fca8addbcbcd', formatChoice: 1, mode: 'queue' };
  await app.message({ ...base, audioTrack: 'en.original', subtitles: ['en', 'es'] });
  await app.message({ ...base, audioTrack: 'es.dubbed', subtitles: ['en', 'es'] });
  await app.message({ ...base, audioTrack: 'en.original', subtitles: ['es', 'en'] });
  await app.message({ ...base, audioTrack: 'en.original', subtitles: ['en', 'es'], embedSubtitles: true });
  const requests = app.sent.filter(value => value.type === 'media-select');
  assert.notEqual(requests[0].id, requests[1].id);
  assert.equal(requests[0].id, requests[2].id);
  assert.notEqual(requests[0].id, requests[3].id);
  assert.equal(requests[0].embedSubtitles, false);
  assert.equal(requests[3].embedSubtitles, true);
  assert.match(requests[0].id, /^[a-z0-9-]+$/i);
  for (const request of requests) assert.match(request.id, /^[a-zA-Z0-9_-]{8,64}$/);
});

test('CHIPS lookup uses the browser-stamped frame partition without serializing cookie reads', async () => {
  const app = load({}, { signInPermission: true, prefs: { useSignIn: true } });
  app.evaluate(`globalThis.cookieQueries = [];
    chrome.cookies.getAllCookieStores = async () => [{id:'current-store',tabIds:[7]}];
    chrome.cookies.getPartitionKey = async frame => {
      if (frame.tabId !== 7 || frame.frameId !== 3 || frame.documentId !== 'current') throw Error('wrong frame');
      return { partitionKey: { topLevelSite: 'https://top.example' } };
    };
    chrome.cookies.getAll = async query => { cookieQueries.push(query); return query.partitionKey
      ? [{ name: 'partition', value: 'scoped', sameSite: 'no_restriction', partitionKey: query.partitionKey }]
      : new Promise(resolve => { globalThis.finishPlainCookies = () => resolve([{ name: 'strict', value: 'withheld', sameSite: 'strict' }]); }); };`);
  const pending = app.evaluate(`signInCookies('https://media.example/file', 'https://top.example/',
    { frame: { tabId: 7, frameId: 3, documentId: 'current' }, userGesture: false })`);
  try {
    await new Promise(resolve => setImmediate(resolve));
    assert.equal(app.evaluate('cookieQueries.length'), 2, 'partition lookup starts while ordinary cookies are pending');
    assert.equal(app.evaluate('cookieQueries.every(query => query.storeId === "current-store")'), true);
    assert.equal(app.evaluate('cookieQueries[1].partitionKey.topLevelSite'), 'https://top.example');
  } finally {
    app.evaluate('finishPlainCookies()');
  }
  const result = await pending;
  assert.equal(result.length, 1);
  assert.equal(result[0].name, 'partition');
  app.stopWorker();
});

test('resource witnesses enter the five-source verification budget before weaker candidates', async () => {
  const page = 'https://video.example/watch/resource-witness';
  const sender = { url: page, tab: { id: 38 }, frameId: 0, documentId: 'witness-budget-doc' };
  const changedAt = Date.now();
  const app = load({ 'media-options': { ok: false, code: 'no-media' },
    'media-source-options': checkedSource() });
  const actual = 'https://cdn.video.example/actual.m3u8';
  try {
    for (let index = 0; index < 7; index++) {
      await app.onMedia({ url: `https://cdn.video.example/noise-${index}.m3u8`, tabId: 38, frameId: 0,
        documentId: sender.documentId, method: 'GET', statusCode: 200, type: 'xmlhttprequest',
        timeStamp: changedAt + index, responseHeaders: [{ name: 'Content-Type', value: 'application/vnd.apple.mpegurl' }] });
    }
    await app.onMedia({ url: actual, tabId: 38, frameId: 0, documentId: sender.documentId,
      method: 'GET', statusCode: 200, type: 'xmlhttprequest', timeStamp: changedAt - 12000,
      responseHeaders: [{ name: 'Content-Type', value: 'application/vnd.apple.mpegurl' }] });
    const result = await app.message({ type: 'media-options', pageUrl: page, playerPageUrl: page,
      playerUrl: 'blob:https://video.example/player', generation: 10, playerPlaying: true,
      mediaChangedAt: changedAt, resourceUrls: [actual] }, sender);
    const checks = app.sent.filter(message => message.type === 'media-source-options');
    assert.equal(checks.length, 5);
    assert.equal(checks[0].candidates[0].url, actual);
    assert.ok(result.data?.sourceChoices?.length);
  } finally { app.stopWorker(); }
});

test('exact current file can recover a refused page resolver without checking unrelated streams', async () => {
  const page='https://video.example/feed',url='https://cdn.example/movie.mp4',changedAt=Date.now();
  const sender={url:page,tab:{id:41},frameId:0,documentId:'exact-recovery-doc'};
  for(const code of ['site-refused','protected','blocked','source-expired']) {
    const app=load({'media-options':{ok:false,code},'media-source-options':checkedSource(60)});
    try {
      await app.onMedia({url,tabId:41,frameId:0,documentId:sender.documentId,method:'GET',statusCode:200,type:'media',
        timeStamp:changedAt,responseHeaders:responseHeaders({'Content-Type':'video/mp4','Content-Length':'700000',ETag:'"asset-v1"'})});
      const result=await app.message({type:'media-options',pageUrl:page,playerPageUrl:page,playerUrl:url,
        generation:1,playerPlaying:true,mediaChangedAt:changedAt},sender);
      const checks=app.sent.filter(m=>m.type==='media-source-options');
      const recoverable = ['site-refused', 'source-expired'].includes(code);
      assert.equal(checks.length,recoverable?1:0);
      if(recoverable) {
        assert.equal(checks[0].candidates[0].url,url);
        assert.equal(result.ok,true);
      } else assert.equal(result.code,code);
    } finally {app.stopWorker();}
  }
});

test('same-origin browser proof obeys the current sign-in preference', async()=>{
  const page='https://video.example/watch',url='https://video.example/movie.mp4',changedAt=Date.now();
  const sender={url:page,tab:{id:42},frameId:0,documentId:'cookie-mode-doc'};
  for(const useSignIn of [false,true]) {
    const app=load({}, {prefs:{useSignIn}});
    try {
      await app.onMedia({url,tabId:42,frameId:0,documentId:sender.documentId,method:'GET',statusCode:200,type:'media',
        timeStamp:changedAt,responseHeaders:responseHeaders({'Content-Type':'video/mp4','Content-Length':'700000',ETag:'"asset-v1"'})});
      const result=await app.message({type:'browser-body-media-proof',pageUrl:page,playerPageUrl:page,playerUrl:url,
        generation:1,playerPlaying:true,mediaChangedAt:changedAt},sender);
      assert.equal(result.ok,true);
      assert.equal(result.data.credentials,useSignIn?'same-origin':'omit');
    } finally {app.stopWorker();}
  }
});

test('playback membership can recover a correct manifest beyond the first usable candidate wave', async () => {
  const page = 'https://video.example/feed';
  const sender = { url:page, tab:{id:40}, frameId:0, documentId:'manifest-membership-doc' };
  const changedAt = Date.now();
  const actual = 'https://elsewhere.example/program.m3u8';
  const fingerprint = 'b'.repeat(64);
  const app = load({'media-source-options': message => {
    const reply = checkedSource(60);
    reply.data.playbackMatches = message.candidates[0].url === actual && message.playbackFingerprints?.includes(fingerprint) ? 1 : 0;
    reply.data.playbackWitnesses=reply.data.playbackMatches?[fingerprint]:[];
    reply.data.playbackCatalogueComplete=true;
    return reply;
  }});
  try {
    for (let i=0;i<7;i++) {
      await app.onMedia({url:'https://cdn.video.example/noise-'+i+'.m3u8',tabId:40,frameId:0,documentId:sender.documentId,
        method:'GET',statusCode:200,type:'xmlhttprequest',timeStamp:changedAt+i,
        responseHeaders:[{name:'Content-Type',value:'application/vnd.apple.mpegurl'}]});
    }
    await app.onMedia({url:actual,tabId:40,frameId:0,documentId:sender.documentId,
      method:'GET',statusCode:200,type:'xmlhttprequest',timeStamp:changedAt-12000,
      responseHeaders:[{name:'Content-Type',value:'application/vnd.apple.mpegurl'}]});
    const msg={type:'media-options',pageUrl:page,playerPageUrl:page,playerUrl:'blob:https://video.example/player',
      generation:1,playerPlaying:true,mediaChangedAt:changedAt};
    await app.message(msg,sender);
    assert.equal(app.sent.filter(m=>m.type==='media-source-options').length,5);
    const result=await app.message({...msg,playerResourceFingerprints:[fingerprint]},sender);
    const checks=app.sent.filter(m=>m.type==='media-source-options').slice(5);
    assert.equal(checks.length,8,'bounded second wave, even though unrelated sources were usable');
    assert.ok(checks.some(m=>m.candidates[0].url===actual));
    assert.ok(checks.every(m=>m.playbackFingerprints?.[0]===fingerprint));
    assert.ok(result.data.sourceChoices.length);
    assert.equal(app.evaluate('sourceSelections.get(' + JSON.stringify(result.data.sourceChoices[0].token) + ').url'), actual);
  } finally {app.stopWorker();}
});
test('exact player resource fingerprint prioritizes a signed source without authorizing automatic selection', async () => {
  const page = 'https://video.example/feed';
  const sender = { url: page, tab: { id: 39 }, frameId: 0, documentId: 'exact-resource-doc' };
  const changedAt = Date.now(), base = 'https://cdn.video.example/movie-1234/video.mp4';
  const actual = base + '?signature=actual', other = base + '?signature=other';
  const app = load({ 'media-source-options': checkedSource(60) });
  try {
    for (const [url, at] of [[actual, changedAt-1000],[other, changedAt]]) {
      await app.onMedia({url, tabId:39, frameId:0, documentId:sender.documentId,
        method:'GET', statusCode:200, type:'xmlhttprequest', timeStamp:at,
        responseHeaders:[{name:'Content-Type',value:'video/mp4'},{name:'Content-Length',value:'300000'}]});
    }
    const digest = await webcrypto.subtle.digest('SHA-256',new TextEncoder().encode(actual));
    const fingerprint = Buffer.from(digest).toString('hex');
    const result = await app.message({type:'media-options',pageUrl:page,playerPageUrl:page,
      playerUrl:'blob:https://video.example/player',generation:1,playerPlaying:true,
      mediaChangedAt:changedAt,playerFragmentUrls:[base],playerResourceFingerprints:[fingerprint]},sender);
    const checks=app.sent.filter(message=>message.type==='media-source-options');
    assert.equal(checks.length,2);
    assert.equal(checks[0].candidates[0].url,actual);
    assert.equal(result.data.sourceChoices.length,2);
    assert.equal(JSON.stringify(result.data.sourceChoices).includes('signature='),false);
  } finally {app.stopWorker();}
});

test('watched video tabs discover extensionless complete media without accepting segments or unrelated data', async () => {
  const app = load({ 'media-source-options': checkedSource() });
  const page = 'https://video.example/watch/typed-media';
  const sender = { url: page, tab: { id: 34 }, frameId: 0, documentId: 'typed-media-doc' };
  const changedAt = Date.now();
  const actual = 'https://unfamiliar-cdn.example/object?id=42';
  try {
    await app.message({ type: 'media-element', watching: true }, sender);
    const observe = app.manifestWatchers.get(34);
    const report = (url, mime, overrides = {}) => observe({ url, tabId: 34, frameId: 0,
      documentId: sender.documentId, method: 'GET', statusCode: 200, type: 'xmlhttprequest',
      timeStamp: changedAt, responseHeaders: [{ name: 'Content-Type', value: mime }], ...overrides });
    await report(actual, 'video/mp4');
    await report('https://unfamiliar-cdn.example/object?segment=1', 'video/mp4');
    await report('https://unfamiliar-cdn.example/unrelated', 'application/json');
    await report('https://unfamiliar-cdn.example/other-tab', 'video/mp4', { tabId: 999 });
    await report('https://unfamiliar-cdn.example/post-only', 'video/mp4', { method: 'POST' });
    const result = await app.message({ type: 'media-options', pageUrl: page, playerPageUrl: page,
      playerUrl: 'blob:https://video.example/player', generation: 1, playerPlaying: true, mediaChangedAt: changedAt }, sender);
    assert.equal(result.data?.sourceChoices?.length, 1);
    assert.deepEqual(app.sent.filter(message => message.type === 'media-source-options')
      .map(message => message.candidates[0].url), [actual]);
  } finally { app.stopWorker(); }
});

test('watched tabs observe extensionless XHR redirect chains without duplicate hops',async()=>{
  const page='https://video.example/watch';
  const origin='https://video.example/opaque/object';
  const target='https://unfamiliar-cdn.example/opaque-media';
  const now=Date.now(),sender={url:page,tab:{id:34},frameId:0,documentId:'redirect-watch'};
  const app=load({'media-source-options':checkedSource(15.1)});
  try{
    await app.message({type:'media-element',watching:true},sender);
    const redirect=app.redirectWatchers.get(34);
    assert.equal(typeof redirect,'function');
    const event={url:origin,redirectUrl:target,requestId:'opaque',tabId:34,documentId:sender.documentId,
      frameId:0,method:'GET',type:'xmlhttprequest',statusCode:302,timeStamp:now};
    redirect({...event,tabId:99});
    assert.equal(app.evaluate('mediaRedirectRequests.size'),0);
    redirect(event);
    app.onRedirect(event);
    assert.equal(app.evaluate("mediaRedirectRequests.get('opaque').hops"),1);
    await app.manifestWatchers.get(34)({url:target,requestId:'opaque',tabId:34,documentId:sender.documentId,
      frameId:0,method:'GET',type:'xmlhttprequest',statusCode:200,timeStamp:now+1,
      responseHeaders:responseHeaders({'Content-Type':'video/mp4','Content-Length':'500000'})});
    const row=app.sessionData['tab:34'].redirects[0];
    assert.equal(row.complete,true);
    assert.equal(row.hops,1);
    app.evaluate('unwatchTab(34)');
    assert.equal(app.redirectWatchers.has(34),false);
    assert.equal(app.manifestWatchers.has(34),false);
  }finally{app.stopWorker();}
});

test('playback transitions renew a watched tab without adding duplicate listeners', async () => {
  const app = load();
  const sender = { url: 'https://video.example/watch', tab: { id: 52 }, frameId: 0, documentId: 'renew-doc' };
  try {
    await app.message({ type: 'media-element', watching: true }, sender);
    const first = app.manifestWatchers.get(52);
    app.advanceTime(120000);
    await app.message({ type: 'media-element', watching: true }, sender);
    assert.equal(app.manifestWatchers.get(52), first);
    app.advanceTime(120000);
    await app.message({ type: 'media-element', watching: true }, sender);
    assert.equal(app.manifestWatchers.get(52), first);
    assert.equal(app.manifestWatchers.size, 1);
  } finally { app.stopWorker(); }
});

test('probe diversity does not let signed variants crowd out other media families', () => {
  const app = load({});
  try {
    const rank = app.evaluate('rankObservedSources');
    const changedAt = 1000000;
    const variant = i => ({url: 'https://cdn.test/video.m3u8?quality=720&sig=' + i, kind:'hls', seen:changedAt+i});
    const other = {url:'https://cdn.test/video.m3u8?quality=1080&sig=x',kind:'hls',seen:changedAt+1000};
    const unrelated = {url:'https://cdn.test/other.mpd',kind:'dash',seen:changedAt+2000};
    const sources = [...Array.from({length:6},(_,i)=>variant(i)),other,unrelated];
    const ranked = rank(sources,changedAt);
    assert.equal(ranked[0].url, sources[0].url);
    assert.ok(ranked.slice(0,3).includes(other));
    assert.ok(ranked.slice(0,3).includes(unrelated));
    assert.deepEqual(new Set([...ranked]),new Set(sources));
  } finally { app.stopWorker(); }
});

test('a generated file selected while paused is sent only to the clicked frame', async () => {
  const app=load({}, { localData: { vesperPaused: true } });
  try {
    await app.onContextClicked({menuItemId:'vesper-download',linkUrl:'blob:https://example.com/test-blob',frameId:7}, {id:4,url:'https://example.com/'});
    assert.equal(app.sent.length,0);
    assert.ok(app.tabMessages.some(m=>m.tabId===4 && m.options.frameId===7 && m.message.type==='vesper-copy-generated'));
  } finally {app.stopWorker();}
});
test('body receipt is read-only and bound to the original tab, frame and document', async () => {
  const id='10945678-1234-1234-1234-123456789abc';
  const sender={tab:{id:8},frameId:1,documentId:'doc-receipt-01',url:'https://example.com/private'};
  const app=load({'browser-body':{ok:true,data:{accepted:true,jobId:'job',offset:12}}});
  try {
    await app.evaluate('rememberBodyReceipt') (id,{...sender,id:'vesper-test'});
    assert.equal((await app.message({type:'browser-body-status',transferId:id},{...sender,documentId:'other-document'})).ok,false);
    assert.equal(app.sent.length,0);
    assert.equal((await app.message({type:'browser-body-status',transferId:id},sender)).ok,true);
    assert.equal(app.sent[0].operation,'status');
    assert.equal(app.sent[0].origin,'https://example.com/');
  } finally {app.stopWorker();}
});
test('Chrome misses omit response hints shared by different documents', async () => {
  const file=activeDownload();
  const app=load({'browser-capture':started,'browser-transfer':transfer('active')},{download:file});
  try {
    for (const tabId of [3,4]) await app.onHeaders({url:file.url,requestId:'conflict-'+tabId,tabId,frameId:0,
      documentId:'document-'+tabId,method:'GET',type:'main_frame',statusCode:200,responseHeaders:responseHeaders(zipHeaders)});
    await app.onCreated(file);
    assert.equal(app.sent.filter(isBrowserSubmission).length,0);
    assert.equal(file.paused,false);
    assert.equal(outcomeOf(app), 'observed');
    assert.equal(decisions(app)[0].response, undefined);
  } finally {app.stopWorker();}
});

for (const refusal of ['sign-in', 'network', 'timeout']) {
test(`browser-session acquisition after ${refusal} requires the current document and a strong validator`, async () => {
  const page='https://video.example/watch/1', url='https://video.example/media/movie.mp4';
  const sender={tab:{id:71},frameId:0,documentId:'media-document-71',url:page};
  const failure={ok:false,code:refusal,message:'The native request did not succeed.'};
  const app=load({'media-options':failure,'media-range-options':async () => {
    await new Promise(resolve => setTimeout(resolve, 20)); return failure;
  }});
  const changedAt=Date.now();
  const selection={pageUrl:page,playerPageUrl:page,playerUrl:url,generation:1,mediaChangedAt:changedAt,playerHasMedia:true};
  const request={type:'browser-body-media-proof',...selection};
  try {
    const report=(tag,other={})=>app.onMedia({url,tabId:71,frameId:0,documentId:sender.documentId,
      method:'GET',statusCode:206,type:'media',timeStamp:changedAt,
      responseHeaders:responseHeaders({'Content-Type':'video/mp4','Content-Range':'bytes 0-999/700000',
        'Content-Length':'1000',ETag:tag}),...other});
    await report('"movie-v1"');
    const [options, concurrent]=await Promise.all([1,2].map(() => app.message({type:'media-options',...selection},sender)));
    assert.equal(options.data?.browserBodyAvailable,true);
    assert.equal(concurrent.data?.browserBodyAvailable,true);
    assert.equal(app.sent.filter(request => request.type === 'media-range-options').length,1);
    const proof=await app.message(request,sender);
    assert.equal(proof.ok,true);
    assert.equal(proof.data.etag,'"movie-v1"');
    assert.equal(proof.data.length,700000);
    await app.local.set({ vesperPaused: true });
    assert.deepEqual(await app.message(request, sender), proof, 'An explicit browser copy remains available while paused.');
    assert.equal((await app.message(request,{...sender,documentId:'other-document'})).ok,false);
    assert.equal((await app.message({...request,playerUrl:'https://cdn.example/movie.mp4'},sender)).ok,false);
    assert.equal((await app.message({...request,mediaChangedAt:changedAt+60000},sender)).ok,false);
    await report('"different-version"');
    assert.equal((await app.message(request,sender)).ok,false);
  } finally {app.stopWorker();}
});
}
test('incompatible installed helper produces one useful error and no unchecked stream choices', async()=>{
  const page='https://x.com/example/status/1234567890', changedAt=Date.now();
  const sender={url:page,tab:{id:74},frameId:0,documentId:'x-helper-version-test'};
  const app=load({'media-source-options':{ok:false,code:'invalid',message:'Unknown request type.'}});
  try {
    for(let i=0;i<9;i++) await app.onMedia({url:'https://cdn.test/video'+i+'.m3u8',tabId:74,frameId:0,documentId:sender.documentId,
      method:'GET',statusCode:200,type:'xmlhttprequest',timeStamp:changedAt,responseHeaders:responseHeaders({'Content-Type':'application/vnd.apple.mpegurl'})});
    const result=await app.message({type:'media-options',pageUrl:page,playerPageUrl:page,playerUrl:'blob:https://x.com/fixture',
      generation:1,playerPlaying:true,mediaChangedAt:changedAt},sender);
    assert.equal(result.code,'desktop-version-mismatch');
    assert.equal(result.data?.sourceChoices,undefined);
    assert.equal(app.sent.filter(m=>m.type==='media-source-options').length,1,
      'a global helper refusal must stop the serial verification queue');
  } finally {app.stopWorker();}
});
test('additional source candidates must pass verification before appearing in the picker', async()=>{
  const page='https://x.com/example/status/1234567890', changedAt=Date.now();
  const sender={url:page,tab:{id:75},frameId:0,documentId:'x-verified-sources-test'};
  let count=0;
  const app=load({'media-source-options':()=>++count===7?checkedSource(11):{ok:false,code:'source-unavailable'}});
  try {
    for(let i=0;i<9;i++) await app.onMedia({url:'https://cdn.test/video'+i+'.m3u8',tabId:75,frameId:0,documentId:sender.documentId,
      method:'GET',statusCode:200,type:'xmlhttprequest',timeStamp:changedAt,responseHeaders:responseHeaders({'Content-Type':'application/vnd.apple.mpegurl'})});
    const result=await app.message({type:'media-options',pageUrl:page,playerPageUrl:page,playerUrl:'blob:https://x.com/fixture',
      generation:1,playerPlaying:true,mediaChangedAt:changedAt},sender);
    assert.equal(result.ok,true);
    assert.equal(result.data.verifiedSources,true);
    assert.equal(result.data.sourceChoices.length,1);
    assert.equal(count,9);
  } finally {app.stopWorker();}
});
test('only identical verified delivery fingerprints collapse, not identical qualities',()=>{
  const app=load();
  try {
    const distinct=app.evaluate('distinctVerifiedDeliveries');
    const reply=fingerprint=>({reply:{ok:true,data:{deliveryFingerprint:fingerprint,choices:[{label:'480p'}]}}});
    const items=[reply('a'.repeat(64)),reply('a'.repeat(64)),reply('b'.repeat(64)),reply(undefined)];
    assert.deepEqual([...distinct(items,false)],[items[0],items[2],items[3]]);
    assert.equal(distinct(items,true).length,4);
  } finally {app.stopWorker();}
});
test('X post identity is stable across query strings and distinguishes explicit video indexes',()=>{
  const app=load();
  try {
    const identity=app.evaluate('VesperPlayerSource.identity');
    assert.equal(identity('https://x.com/example/status/1234567890?s=20'),'x:1234567890');
    assert.equal(identity('https://twitter.com/example/status/1234567890'),'x:1234567890');
    assert.notEqual(identity('https://x.com/example/status/1234567890/video/1'),identity('https://x.com/example/status/1234567890/video/2'));
    assert.equal(identity('https://x.com/example'),'https://x.com/example');
  } finally {app.stopWorker();}
});

test('X grouped picker checks same-asset variants together and separates different asset IDs',async()=>{
  const page='https://x.com/example/status/1234567890',changedAt=Date.now();
  const sender={url:page,tab:{id:78},frameId:0,documentId:'x-group-test'};
  const base='https://video.twimg.com/ext_tw_video/9876543210/pu/';
  const app=load({'media-group-options':checkedSource(18),'media-source-options':checkedSource(11)});
  try {
    for(const url of [base+'pl/master.m3u8',base+'vid/480x480/file.mp4','https://video.twimg.com/ext_tw_video/9876543211/pu/pl/other.m3u8']){
      const mime=url.endsWith('.mp4')?'video/mp4':'application/vnd.apple.mpegurl';
      await app.onMedia({url,tabId:78,frameId:0,documentId:sender.documentId,method:'GET',statusCode:200,type:'xmlhttprequest',
        timeStamp:changedAt,responseHeaders:responseHeaders({'Content-Type':mime})});
    }
    const request={type:'media-options',pageUrl:page,playerPageUrl:page,playerUrl:'blob:https://x.com/fixture',
      generation:1,playerPlaying:true,mediaChangedAt:changedAt};
    const result=await app.message(request,sender);
    assert.equal(result.ok,true);
    assert.equal(result.data.sourceChoices.length,2);
    assert.equal(app.sent.filter(m=>m.type==='media-group-options').length,1);
    const grouped=app.sent.find(m=>m.type==='media-group-options');
    assert.equal(grouped.candidates.length,2);
    assert.ok(grouped.candidates.every(c=>c.url.startsWith(base)));
    assert.equal(app.sent.filter(m=>m.type==='media-source-options').length,1);
    const row=result.data.sourceChoices.find(c=>c.label.startsWith('0:18'));
    const selected=await app.message({type:'media-source-select',sourceChoice:row.token,pageUrl:page,generation:1,playerUrl:request.playerUrl},sender);
    assert.equal(selected.ok,true);
    assert.equal(selected.data.duration,18);
  }finally{app.stopWorker();}
});
test('provider grouping never trusts a lookalike CDN or profile URL',()=>{
  const app=load();
  try{
    const group=app.evaluate('groupObservedAssets');
    const source=url=>({url,kind:'direct'});
    const urls=[source('https://video.twimg.com/ext_tw_video/9876543210/pu/vid/a.mp4'),
      source('https://video.twimg.com/ext_tw_video/9876543210/pu/vid/b.mp4'),
      source('https://video.twimg.com.evil.example/ext_tw_video/9876543210/pu/vid/c.mp4')];
    assert.equal(group(urls,'x:1234567890').length,2);
    assert.equal(group(urls,'https://x.com/example').length,3);
  }finally{app.stopWorker();}
});

test('rejected grouping checks original members independently rather than losing valid formats',async()=>{
  const app=load({'media-group-options':{ok:false,code:'invalid',message:'Different media asset'},
    'media-source-options':request=>request.candidates[0].url.endsWith('a.mp4')?checkedSource(18):{ok:false,code:'source-unavailable'}});
  const base='https://video.twimg.com/ext_tw_video/9876543210/pu/vid/';
  try{
    const verify=app.evaluate('verifyObservedSources');
    const members=[{url:base+'a.mp4',kind:'direct'},{url:base+'b.mp4',kind:'direct'}];
    const checked=await verify([{...members[0],group:members}],{auth:{},pageUrl:'https://x.com/user/status/1234567890',title:'Fixture'});
    assert.equal(checked.length,2);
    assert.equal(checked.filter(r=>r.reply.ok).length,1);
    assert.equal(checked.find(r=>r.reply.ok).source.url,base+'a.mp4');
    assert.equal(app.sent.length,3);
  }finally{app.stopWorker();}
});
test('parallel grouped fallback shares one bounded verification wave', async () => {
  const app = load({ 'media-group-options': { ok: false, code: 'invalid' },
    'media-source-options': checkedSource(18) });
  try {
    const verify = app.evaluate('verifyObservedSources');
    const members = Array.from({length: 8}, (_, i) => ({url:`https://cdn.example/${i}.mp4`,kind:'direct'}));
    const checked = await verify([{...members[0],group:members}], {auth:{},pageUrl:'https://example.com/watch'});
    assert.equal(app.sent.length, 5); // one group plus four members
    assert.equal(checked.length, 4);
    const before = app.sent.length;
    const groups = Array.from({length: 5}, (_, i) => ({...members[i],group:[members[i],members[i+1]]}));
    await verify(groups, {auth:{},pageUrl:'https://example.com/watch'});
    assert.equal(app.sent.length - before, 5); // no room for expansions
  } finally { app.stopWorker(); }
});

test('parallel grouped fallback does not expand after a refusal', async () => {
  const app = load({ 'media-group-options': {ok:false,code:'invalid'},
    'media-source-options': {ok:false,code:'rate-limited'} });
  try {
    const verify = app.evaluate('verifyObservedSources');
    const members = [{url:'https://cdn.example/a.mp4',kind:'direct'}, {url:'https://cdn.example/b.mp4',kind:'direct'}];
    await verify([{...members[0],group:members},{url:'https://cdn.example/c.mp4',kind:'direct'}],
      {auth:{},pageUrl:'https://example.com/watch'});
    assert.equal(app.sent.length, 2);
  } finally { app.stopWorker(); }
});

test('strict recipe subset is suppressed only when auxiliary tracks are also identical',()=>{
  const app=load();
  try {
    const distinct=app.evaluate('distinctVerifiedDeliveries');
    const a='a'.repeat(64),b='b'.repeat(64),x='c'.repeat(64),y='d'.repeat(64);
    const source=(recipes,tracks)=>({reply:{ok:true,data:{deliveryRecipeFingerprints:recipes,deliveryTrackFingerprint:tracks,choices:[{label:'Video'}]}}});
    const smaller=source([a],x),larger=source([a,b],x),different=source([a],y),unknown=source([a],undefined);
    assert.deepEqual([...distinct([smaller,larger,different,unknown],false)],[larger,different,unknown]);
    assert.equal(distinct([smaller,larger],true).length,2);
  } finally {app.stopWorker();}
});
test('cross-origin browser proof requires observed exposed validator and exact CORS permission',async()=>{
  const page='https://video.example/watch',url='https://cdn.example/file.mp4',changedAt=Date.now();
  const sender={tab:{id:83},frameId:0,documentId:'cors-proof-83',url:page};
  const request={type:'browser-body-media-proof',pageUrl:page,playerPageUrl:page,playerUrl:url,generation:1,mediaChangedAt:changedAt,playerHasMedia:true};
  const app=load({}, {prefs:{useSignIn:true}});
  try {
    const report=headers=>app.onMedia({url,tabId:83,frameId:0,documentId:sender.documentId,method:'GET',statusCode:200,type:'media',
      timeStamp:changedAt,responseHeaders:responseHeaders({'Content-Type':'video/mp4','Content-Length':'10000',ETag:'"asset-v1"',...headers})});
    await report({'Access-Control-Allow-Origin':'*'});
    assert.equal((await app.message(request,sender)).ok,false);
    await report({'Access-Control-Allow-Origin':'*','Access-Control-Expose-Headers':'ETag'});
    assert.equal((await app.message(request,sender)).data.credentials,'omit');
    assert.equal((await app.message({...request,playerCrossOrigin:'use-credentials'},sender)).ok,false);
    await report({'Access-Control-Allow-Origin':'https://video.example','Access-Control-Allow-Credentials':'true','Access-Control-Expose-Headers':'ETag'});
    assert.equal((await app.message({...request,playerCrossOrigin:'use-credentials'},sender)).data.credentials,'include');
    assert.equal((await app.message(request,{...sender,documentId:'cors-other-doc'})).ok,false);
  } finally {app.stopWorker();}
});

test('Chrome misses omit old response hints', async()=>{
  const file=activeDownload();
  const app=load({'browser-capture':started,'browser-submit':started},{download:file,prefs:{intercept:true,route:'auto'}});
  await observe(app,file,{requestId:'old-attachment'});
  app.advanceTime(31_000);
  await app.onCreated(file);
  assert.equal(decisions(app)[0].response, undefined);
  assert.equal(app.sent.filter(isBrowserSubmission).length,0);
  assert.equal(file.paused,false);
});
test('verified XHR media accepts anonymous CORS wildcard exposure but not credentialed wildcard',async()=>{
  const app=load(), page='https://example.com/watch', url='https://cdn.example.com/movie.mp4';
  const changedAt=Date.now();
  const sender={url:page,tab:{id:7},frameId:0,documentId:'doc-body-1'};
  const msg={playerUrl:url,pageUrl:page,playerPageUrl:page,generation:1,mediaChangedAt:changedAt};
  await app.onMedia({url,tabId:7,frameId:0,documentId:sender.documentId,method:'GET',statusCode:200,
    type:'xmlhttprequest',timeStamp:changedAt,responseHeaders:[
      {name:'Content-Type',value:'video/mp4'},{name:'Content-Length',value:'700000'},
      {name:'ETag',value:'"v1"'},{name:'Access-Control-Allow-Origin',value:'*'},
      {name:'Access-Control-Expose-Headers',value:'*'}]});
  const proof=await app.message({...msg,type:'browser-body-media-proof'},sender);
  assert.equal(proof.ok,true);
  assert.equal(proof.data.credentials,'omit');
  const refused=await app.message({...msg,type:'browser-body-media-proof',playerCrossOrigin:'use-credentials'},sender);
  assert.equal(refused.ok,false);
});
test('an exact observed XHR range permits browser continuation but a slice URL or another player does not',async()=>{
  const page='https://video.example/watch',url='https://video.example/movie.mp4',changedAt=Date.now();
  const sender={tab:{id:84},frameId:0,documentId:'xhr-range-doc',url:page};
  const app=load({}, {prefs:{useSignIn:true}});
  try {
    const report=address=>app.onMedia({url:address,tabId:84,frameId:0,documentId:sender.documentId,method:'GET',
      statusCode:206,type:'xmlhttprequest',timeStamp:changedAt,
      responseHeaders:responseHeaders({'Content-Type':'video/mp4','Content-Length':'1000',
        'Content-Range':'bytes 0-999/700000',ETag:'"asset-v1"'})});
    const request={type:'browser-body-media-proof',pageUrl:page,playerPageUrl:page,playerUrl:url,
      generation:1,mediaChangedAt:changedAt};
    await report(url);
    assert.equal((await app.message(request,sender)).data.length,700000);
    assert.equal((await app.message({...request,playerUrl:url+'?other=1'},sender)).ok,false);
    const slice=url+'?bytestart=0&byteend=999';
    await report(slice);
    assert.equal((await app.message({...request,playerUrl:slice},sender)).ok,false);
  } finally {app.stopWorker();}
});
test('out-of-order media callbacks cannot restore an obsolete ETag or CORS policy',async()=>{
  const app=load(), url='https://cdn.example.com/movie.mp4', at=Date.now();
  const base={url,documentId:'doc-body-1',frameId:0,kind:'direct',mime:'video/mp4',bytes:700000};
  await app.evaluate('addSource(7,'+JSON.stringify({...base,seen:at,validator:'"v2"',corsOrigin:null})+')');
  await app.evaluate('addSource(7,'+JSON.stringify({...base,seen:at-500,validator:'"v1"',corsOrigin:'*'})+')');
  const state=await app.evaluate('tabState(7)');
  assert.equal(state.sources.length,1);
  assert.equal(state.sources[0].validator,'"v2"');
  assert.equal(state.sources[0].corsOrigin,null);
  assert.equal(state.sources[0].conflictingValidator,true);
});

test('a contradictory current HTTP representation invalidates the picker and existing session', async () => {
  const page='https://video.example/watch', url='https://cdn.example/movie.mp4', token='b'.repeat(32);
  const sender={url:page,tab:{id:87},frameId:0,documentId:'changed-current-file'};
  const app=load({'media-options':{ok:true,data:{mediaSession:token,choices:[{index:0}]}},'media-select':{ok:true}});
  const seen=Date.now();
  const base={url,tabId:87,frameId:0,documentId:sender.documentId,method:'GET',statusCode:200,type:'media'};
  const report=(tag,timeStamp)=>app.onMedia({...base,timeStamp,responseHeaders:responseHeaders({
    'Content-Type':'video/mp4','Content-Length':'700000',ETag:tag})});
  const scope={pageUrl:page,playerPageUrl:page,playerUrl:url,playerKey:'player-1',generation:1,mediaChangedAt:seen};
  try {
    await report('"v1"',seen);
    assert.equal((await app.message({type:'media-options',...scope},sender)).ok,true);
    await report('"v2"',seen+1);
    assert.equal((await app.message({type:'media-select',...scope,mediaSession:token,formatChoice:0,mode:'download'},sender)).ok,false);
    assert.equal(app.sent.filter(r=>r.type==='media-select').length,0);
    assert.equal((await app.message({type:'media-options',...scope},sender)).code,'source-changed');
    assert.equal((await app.message({type:'media-options',...scope,refresh:true},sender)).code,'source-changed');
  } finally {app.stopWorker();}
});

test('normal range progression preserves a verified picker but changed or missing identity does not',async()=>{
  const page='https://video.example/watch',url='https://cdn.example/movie.mp4',token='c'.repeat(32);
  const sender={url:page,tab:{id:87},frameId:0,documentId:'progressing-file'};
  for(const [nextTag,nextTotal,allowed] of [['"v1"',700000,true],['"v2"',700000,false],['"v1"',800000,false],[null,700000,false]]){
    const reply={ok:true,data:{mediaSession:token,choices:[{index:0}]}};
    const app=load({'media-options':reply,'media-range-options':reply,'media-source-options':reply,'media-select':{ok:true}});
    const seen=Date.now();
    const base={url,tabId:87,frameId:0,documentId:sender.documentId,method:'GET',statusCode:206,type:'media'};
    const report=(tag,total,start,stamp)=>app.onMedia({...base,timeStamp:stamp,responseHeaders:responseHeaders({
      'Content-Type':'video/mp4','Content-Length':'1000','Content-Range':'bytes '+start+'-'+(start+999)+'/'+total,
      ...(tag?{ETag:tag}:{})})});
    const scope={pageUrl:page,playerPageUrl:page,playerUrl:url,playerKey:'player-1',generation:1,mediaChangedAt:seen};
    try{
      await report('"v1"',700000,0,seen);
      assert.equal((await app.message({type:'media-options',...scope},sender)).ok,true);
      await report(nextTag,nextTotal,1000,seen+1);
      const result=await app.message({type:'media-select',...scope,mediaSession:token,formatChoice:0,mode:'download'},sender);
      assert.equal(result.ok,allowed);
      assert.equal(app.sent.filter(r=>r.type==='media-select').length,allowed?1:0);
    }finally{app.stopWorker()}
  }
});

test('preloaded blob media is admitted only by a recent exact witness in the same document', async () => {
  const page = 'https://video.example/feed';
  const sender = { url: page, tab: { id: 81 }, frameId: 0, documentId: 'preloaded-doc' };
  const now = Date.now();
  const actual = 'https://cdn.example.com/actual.mp4?signature=one';
  const other = 'https://cdn.example.com/other.mp4?signature=two';
  const app = load({ 'media-options': { ok: false, code: 'site-refused' }, 'media-source-options': checkedSource(60) });
  try {
    for (const [url, documentId] of [[actual, sender.documentId], [other, sender.documentId], ['https://cdn.example.com/wrong.mp4', 'other-doc']]) {
      await app.onMedia({ url, tabId: 81, frameId: 0, documentId, method: 'GET', statusCode: 200, type: 'media',
        timeStamp: now - 180_000, responseHeaders: [{ name: 'Content-Type', value: 'video/mp4' }, { name: 'Content-Length', value: '300000' }] });
    }
    const hash = async url => Buffer.from(await webcrypto.subtle.digest('SHA-256', new TextEncoder().encode(url))).toString('hex');
    const message = { type: 'media-options', pageUrl: page, playerPageUrl: page, playerUrl: 'blob:https://video.example/active',
      generation: 1, playerPlaying: true, mediaChangedAt: now };
    const noWitness = await app.message(message, sender);
    assert.equal(noWitness.ok, false);
    assert.equal(app.sent.filter(m => m.type === 'media-source-options').length, 0);
    const result = await app.message({ ...message, playerResourceFingerprints: [await hash(actual), await hash('https://cdn.example.com/wrong.mp4')] }, sender);
    const checks = app.sent.filter(m => m.type === 'media-source-options');
    assert.equal(checks.length, 1);
    assert.equal(checks[0].candidates[0].url, actual);
    assert.equal(result.data.sourceChoices.length, 1, 'witness ranks verified media but does not auto-select');
  } finally { app.stopWorker(); }
});
const earlySender = {tab:{id:81,url:'https://example.com/releases'},frameId:0,documentId:'early-document',url:'https://example.com/releases'};
const earlyUrl = 'https://example.com/files/setup.msi';

test('torrent bridge preserves encoded magnet and remote torrent URLs', async () => {
  const app = load({'torrent-add':{ok:true}});
  try {
    const magnet='magnet:?xt=urn%3Abtih%3A0123456789012345678901234567890123456789&dn=Fixture';
    assert.equal((await app.message({type:'torrent-add',url:magnet},earlySender)).ok,true);
    assert.equal((await app.message({type:'torrent-add',url:'https://example.com/files/fixture.torrent'},earlySender)).ok,true);
    assert.equal((await app.message({type:'torrent-add',url:'file:///C:/private.torrent'},earlySender)).ok,false);
    assert.equal((await app.message({type:'torrent-add',url:'https://example.com/export?id=fixture',explicitMetadata:true},earlySender)).ok,true);
    assert.equal((await app.message({type:'torrent-add',url:'https://example.com/export?id=fixture'},earlySender)).ok,false);
    assert.equal((await app.message({type:'torrent-add',url:'https://example.com/export?unknown=one-time',explicitMetadata:true},earlySender)).ok,false);
    const sent=app.sent.filter(message=>message.type==='torrent-add');
    assert.equal(sent.length,3);
    assert.equal(sent[0].url,magnet);
  } finally { app.stopWorker(); }
});

test('explicit download context menu routes magnet and torrent metadata to the torrent bridge', async () => {
  const app = load({'torrent-add':{ok:true}});
  try {
    const magnet='magnet:?xt=urn:btih:0123456789012345678901234567890123456789&dn=Fixture';
    const torrent='https://example.com/files/fixture.torrent';
    for (const linkUrl of [magnet,torrent])
      await app.onContextClicked({menuItemId:'vesper-download',linkUrl,pageUrl:earlySender.url},earlySender.tab);
    assert.deepEqual(app.sent.filter(m=>m.type==='torrent-add').map(m=>m.url),[magnet,torrent]);
    await app.onContextClicked({menuItemId:'vesper-download',linkUrl:magnet,pageUrl:earlySender.url},{...earlySender.tab,incognito:true});
    assert.equal(app.sent.filter(m=>m.type==='torrent-add').length,2);
  } finally { app.stopWorker(); }
});
test('an uncertain early acceptance retains only a receipt and reconciles after worker restart', async () => {
  const app = load({ 'browser-capture': started, 'browser-transfer': {ok:false, code:'timeout'} },
    { earlyFetch: async () => earlyHeaders() });
  let localData, receiptKey;
  try {
    const reply = await app.message({type:'early-download',url:earlyUrl}, earlySender);
    assert.equal(reply.fallback, false);
    const [entry] = Object.entries(app.localData.browserDownloads);
    receiptKey = entry[0];
    assert.equal(entry[1].stage, 'early-accepting');
    assert.equal(entry[1].transferId, app.sent.find(isBrowserSubmission).id);
    assert.equal(entry[1].sourceHash.length, 64);
    assert.ok(!JSON.stringify(entry).includes(earlyUrl));
    localData = structuredClone(app.localData);
  } finally { app.stopWorker(); }

  const restarted = load({'browser-transfer': transfer('active')}, {localData,
    earlyFetch: async () => { throw new Error('Unexpected replay'); }});
  try {
    const repeated = await restarted.message({type:'early-download',url:earlyUrl}, earlySender);
    assert.equal(repeated.fallback, false);
    assert.equal(restarted.sent.filter(isBrowserSubmission).length, 0);
    await restarted.recover();
    assert.equal(restarted.localData.browserDownloads[receiptKey], undefined);
    assert.deepEqual(restarted.sent.filter(m=>m.type==='browser-transfer').map(m=>m.operation), ['status']);
    assert.ok(!restarted.actions.includes('cancel'));
  } finally { restarted.stopWorker(); }
});

test('receipt recovery never abandons an accepted job needing attention or a still-staged request', async () => {
  for (const [state, accepted, retained] of [['failed', true, false], ['staged', false, true], ['failed', false, true]]) {
    const id = 'receipt-test-123', key = 'early-' + id;
    const app = load({'browser-transfer': {ok:true, data:{state, accepted}}}, {localData: {
      browserDownloads: {[key]: {stage:'early-accepting', transferId:id, at:Date.now(), sourceHash:'a'.repeat(64)}}
    }});
    try {
      await app.recover();
      assert.deepEqual(app.sent.filter(m=>m.type==='browser-transfer').map(m=>m.operation), ['status']);
      assert.equal(!!app.localData.browserDownloads[key], retained);
      if (retained) assert.equal(app.localData.browserDownloads[key].stage, state === 'staged' ? 'early-accepting' : 'early-failed');
      assert.ok(!app.actions.includes('cancel'));
    } finally { app.stopWorker(); }
  }
});

test('two early requests for the same click never send the second download to Chrome', async () => {
  let finishProbe, enteredProbe;
  const probeStarted = new Promise(resolve => { enteredProbe = resolve; });
  const probe = new Promise(resolve => { finishProbe = resolve; });
  const app = load({ 'browser-capture': started, 'browser-transfer': transfer('active') }, {
    earlyFetch: () => { enteredProbe(); return probe; }
  });
  try {
    const request = { type: 'early-download', url: earlyUrl };
    const first = app.message(request, earlySender);
    await probeStarted;
    assert.equal((await app.message(request, earlySender)).ok, true);
    finishProbe(earlyHeaders());
    assert.equal((await first).ok, true);
    assert.equal(app.sent.filter(message => message.type === 'browser-capture').length, 1);
    assert.deepEqual(app.downloadHistory, []);
  } finally { app.stopWorker(); }
});
test('Chrome creation during the response probe suppresses native and default replay', async () => {
  let finish, entered;
  const probeEntered = new Promise(resolve => { entered = resolve; });
  const probe = new Promise(resolve => { finish = resolve; });
  const file = {...activeDownload(),url:earlyUrl,finalUrl:earlyUrl,bytesReceived:0};
  const app = load({'browser-capture':started,'browser-transfer':transfer('active')},
    {download:file,earlyFetch:()=>{entered();return probe;}});
  try {
    const pending = app.message({type:'early-download',url:earlyUrl},earlySender);
    await probeEntered;
    await app.onCreated(file);
    finish(earlyHeaders());
    assert.equal((await pending).browserOwned,true);
    assert.equal(app.sent.filter(m=>m.type==='browser-capture').length,0);
    assert.deepEqual(app.actions,[]);
  } finally { app.stopWorker(); }
});
test('Chrome creation during native staging abandons before accepting', async () => {
  let finish, entered;
  const stageEntered = new Promise(resolve=>{entered=resolve;});
  const stage = new Promise(resolve=>{finish=resolve;});
  const file = {...activeDownload(),url:earlyUrl,finalUrl:earlyUrl,bytesReceived:0};
  const app = load({'browser-capture':()=>{entered();return stage;},'browser-transfer':transfer('failed')},
    {download:file,earlyFetch:async()=>earlyHeaders()});
  try {
    const pending=app.message({type:'early-download',url:earlyUrl},earlySender);
    await stageEntered;
    await app.onCreated(file);
    finish(started);
    assert.equal((await pending).browserOwned,true);
    assert.deepEqual(app.sent.filter(m=>m.type==='browser-transfer').map(m=>m.operation),['abandon']);
    assert.deepEqual(app.actions.filter(action=>action!=='native'),[]);
  } finally {app.stopWorker();}
});
function earlyHeaders(url=earlyUrl, changes={}) {
  return {status:200,url,headers:new Headers({'Content-Type':'application/octet-stream','Content-Length':'500000','ETag':'"v1"','Content-Disposition':'attachment',...changes})};
}
test('Microsoft signed ISO tickets retain their query and use the GET contract', async () => {
  const url = 'https://software.download.prss.microsoft.com/dbazure/Windows11_Client_x64.iso?t=test-ticket&P1=1796392514&P2=602&P3=2&P4=opaque%2f%2b%3d';
  const size = 8745431040;
  const requests = [];
  const app = load({'browser-capture':started,'browser-transfer':transfer('active')}, {
    earlyFetch: async (address, opts) => {
      requests.push([address, opts.method, opts.headers?.Range]);
      return {...earlyHeaders(address, {'Content-Length':'1', 'Content-Range':'bytes 0-0/'+size,
        'Content-Disposition':'', 'Accept-Ranges':'bytes'}), status:206};
    }
  });
  try {
    const candidate = app.evaluate('VesperEarlyDownload.candidate');
    assert.equal(candidate(url, earlySender.url), url);
    assert.equal(app.evaluate('VesperEarlyDownload.probeEligible')(url.replace('software.download.prss.microsoft.com', 'example.com')), false);
    assert.equal(candidate(url + '&extra=unknown', earlySender.url), url + '&extra=unknown');
    assert.equal(app.evaluate('VesperEarlyDownload.probeEligible')(url + '&extra=unknown'), false);
    assert.equal(app.evaluate('VesperEarlyDownload.probeEligible')(url.replace('P1=1796392514','P1=invalid')), false);
    const reply = await app.message({type:'early-download',url}, earlySender);
    assert.equal(reply.ok,true);
    assert.deepEqual(requests, [[url,'GET','bytes=0-0']]);
    assert.equal(app.sent[0].items[0].url,url);
    assert.equal(app.sent[0].browserProof.length,size);
    assert.equal(app.sent[1].operation,'accept');
    assert.deepEqual(app.downloadHistory,[]);
  } finally { app.stopWorker(); }
});
test('a zero-byte attachment needs a matching strong ETag and carries the exact zero length', async () => {
  for (const etag of ['"v1"', 'W/"v1"']) {
    const app = load({'browser-capture':started,'browser-transfer':transfer('active')}, {
      earlyFetch: async () => earlyHeaders(earlyUrl, {'Content-Length':'0', ETag:etag})
    });
    try {
      const reply = await app.message({type:'early-download',url:earlyUrl}, earlySender);
      if (etag === '"v1"') {
        assert.equal(reply.ok, true);
        assert.equal(app.sent[0].browserProof.length, 0);
      } else {
        assert.equal(reply.fallback, true);
        assert.deepEqual(app.sent, []);
      }
    } finally { app.stopWorker(); }
  }
});
test('a cross-origin ISO with the EFI disk image MIME type is accepted before Chrome owns it', async()=>{
  const url='https://download.example.net/bazzite-nvidia-open-stable-live-amd64.iso';
  const app=load({'browser-capture':started,'browser-transfer':transfer('active')},{earlyFetch:async(address,opts)=>{
    assert.equal(address,url); assert.equal(opts.method,'HEAD');
    return earlyHeaders(url,{'Content-Type':'application/vnd.efi.iso','Content-Length':'9102135296','Content-Disposition':'','Accept-Ranges':'bytes'});
  }});
  try {
    const reply=await app.message({type:'early-download',url},earlySender);
    assert.equal(reply.ok,true);
    assert.equal(app.sent[0].browserProof.length,9102135296);
    assert.equal(app.sent[0].browserProof.contentType,'application/vnd.efi.iso');
    assert.equal(app.sent[0].browserProof.attachment,false);
    assert.equal(app.sent[1].operation,'accept');
    assert.equal(app.downloadHistory.length,0);
  } finally {app.stopWorker()}
});
test('GitHub installer release uses bounded anonymous GET even when Chrome sign-in is enabled',async()=>{
  const page='https://github.com/FedoraQt/MediaWriter/releases';
  const url=page+'/download/5.3.2/FedoraMediaWriter-win64-5.3.2.exe';
  const target='https://release-assets.githubusercontent.com/github-production-release-asset/123/fixture?sig=fixture';
  for(const mode of ['ok','refused','unrelated','inline']){
    const calls=[];
    const app=load({'browser-capture':started,'browser-transfer':transfer('active')},{
      prefs:{useSignIn:true},signInPermission:true,earlyFetch:async(address,options)=>{
        calls.push(options);
        assert.equal(address,url);
        assert.equal(options.method,'GET');
        assert.equal(options.credentials,'omit');
        assert.equal(options.redirect,'follow');
        assert.equal(options.headers.Range,'bytes=0-0');
        return {...earlyHeaders(mode==='unrelated'?'https://other.example/setup.exe':target,{
          'Content-Length':'30187764','Content-Disposition':mode==='inline'?'':'attachment',
          'Accept-Ranges':'bytes'}),redirected:true,status:mode==='refused'?403:200};
      }});
    try{
      const reply=await app.message({type:'early-download',url},{...earlySender,url:page});
      assert.equal(reply.ok,mode==='ok',mode);
      assert.equal(calls.length,1,mode);
      if(mode==='ok'){
        assert.equal(app.sent[0].items[0].url,target);
        assert.equal(app.sent[0].items[0].cookie,undefined);
        assert.equal(app.sent[0].browserProof.length,30187764);
        assert.equal(app.sent[1].operation,'accept');
        assert.deepEqual(app.downloadHistory,[]);
      }else assert.equal(app.sent.length,0);
    }finally{app.stopWorker()}
  }
});

test('anonymous HEAD transport failure or method refusal permits one bounded GET',async()=>{
  for(const mode of ['transport','403','429']){
    const calls=[];
    const app=load({'browser-capture':started,'browser-transfer':transfer('active')},{
      earlyFetch:async(address,opts)=>{
        calls.push(opts);
        if(opts.method==='HEAD'){
          if(mode==='transport')throw new TypeError('HEAD transport failed');
          return {...earlyHeaders(address),status:Number(mode)};
        }
        assert.equal(opts.headers.Range,'bytes=0-0');
        return earlyHeaders(address);
      }});
    try{
      const reply=await app.message({type:'early-download',url:earlyUrl},earlySender);
      const mayGet = mode !== '429';
      assert.equal(reply.ok, mayGet);
      assert.deepEqual(calls.map(x=>x.method), mayGet ? ['HEAD','GET'] : ['HEAD']);
      if(mayGet)assert.equal(calls[0].signal,calls[1].signal);
      else assert.equal(app.sent.length,0);
    }finally{app.stopWorker()}
  }
});

test('concrete binary links admit verified vendor MIME types but not structured documents',async()=>{
  for(const [mime,ranges,ok] of [
    ['application/vnd.vendor.installer',true,true],
    ['application/x-custom-disk-image',true,true],
    ['application/vnd.vendor.installer',false,false],
    ['application/vnd.vendor.error+json',true,false],
    ['application/vnd.vendor.document+xml',true,false],
    ['application/x-httpd-php',true,false],
    ['text/html',true,false]
  ]){
    const app=load({'browser-capture':started,'browser-transfer':transfer('active')},{
      earlyFetch:async address=>earlyHeaders(address,{
        'Content-Type':mime,'Content-Disposition':'','Accept-Ranges':ranges?'bytes':'none'
      })});
    try{
      const reply=await app.message({type:'early-download',url:earlyUrl},earlySender);
      assert.equal(reply.ok,ok,mime);
      if(!ok)assert.equal(app.sent.length,0);
    }finally{app.stopWorker()}
  }
});


test('trusted direct intent stages and accepts before any Chrome download exists', async()=>{
  const app=load({'browser-capture':started,'browser-transfer':transfer('active')},{earlyFetch:async(url,opts)=>{
    assert.equal(url,earlyUrl);assert.equal(opts.method,'HEAD');assert.equal(opts.credentials,'omit');return earlyHeaders();
  }});
  try{
    const reply=await app.message({type:'early-download',url:earlyUrl,clickAt:Date.now()-20},earlySender);
    assert.equal(reply.ok,true);
    for (const key of ['dispatchMs','probeMs','stageMs','acceptMs','clickToAcceptMs'])
      assert.ok(Number.isSafeInteger(reply.timing[key]) && reply.timing[key]>=0, key);
    assert.ok(reply.timing.clickToAcceptMs>=reply.timing.dispatchMs);
    assert.deepEqual(app.sent.map(m=>m.type),['browser-capture','browser-transfer']);
    assert.equal(app.sent[0].browserProof.etag,'"v1"');
    assert.equal(app.sent[1].operation,'accept');
    assert.equal(app.downloadHistory.length,0);
  }finally{app.stopWorker()}
});
test('development timing joins the native acquisition diagnostic queue', async () => {
  const app = load({'browser-diagnostics': {ok:true}}, {diagnosticBuild:'2.0.0-aaa.35'});
  const caseId = '7e00b2c5-84ec-4f4a-bca1-8b8b9d8f90f0', attempt = '0a2540f8-02bf-4b44-9187-2e5274749c3a';
  try {
    await app.evaluate('recordStartupTiming')({clickToAcceptMs:42,stageMs:12},{caseId,attempt});
    await app.evaluate('exportPendingFailures()');
    const events = app.sent.filter(m=>m.type==='browser-diagnostics').flatMap(m=>m.entries);
    const row = events.find(e=>e.kind==='startup-timing');
    assert.equal(row.facts.caseId,caseId);
    assert.equal(row.facts.attempt,attempt);
    assert.equal(row.facts.clickToAcceptMs,42);
    assert.equal(app.localData.vesperStartupTimings,undefined);
  } finally { app.stopWorker(); }
});

test('successful startup timing is local, bounded and contains no source identifiers', async () => {
  const localData = { vesperStartupTimings: Array.from({ length: 64 }, () => ({ kind: 'startup-timing' })) };
  const app = load({ 'browser-capture': started, 'browser-transfer': transfer('active') }, {
    diagnosticBuild: 'timing-test', localData, earlyFetch: async () => earlyHeaders()
  });
  try {
    const reply = await app.message({ type: 'early-download', url: earlyUrl, clickAt: Date.now() - 10 }, earlySender);
    assert.equal(reply.ok, true);
    await new Promise(resolve => setImmediate(resolve));
    const entries = app.localData.vesperStartupTimings;
    assert.equal(entries.length, 64);
    const last = entries.at(-1);
    assert.equal(last.kind, 'startup-timing');
    assert.equal(last.build, 'timing-test');
    assert.equal(last.facts.clickToAcceptMs, reply.timing.clickToAcceptMs);
    assert.deepEqual(Object.keys(last).sort(), ['build', 'facts', 'kind', 'utc']);
    assert.ok(!JSON.stringify(last).includes('example.com'));
    const acceptance = app.localData.vesperFailureLog.find(e => e.code === 'early-intercepted');
    assert.ok(acceptance?.facts.caseId);
    assert.equal(acceptance.facts.state, 'accepted');
    assert.notEqual(acceptance.facts.caseId, acceptance.facts.attempt);
  } finally { app.stopWorker(); }
});
test('public GitHub archives use the correct codeload URL even without size or a strong validator', async () => {
  const page = 'https://github.com/owner/project';
  const url = page + '/archive/refs/heads/main.zip';
  const target = 'https://codeload.github.com/owner/project/zip/refs/heads/main';
  const requests = [];
  const app = load({ 'browser-capture': started, 'browser-transfer': transfer('active') }, {
    prefs: { useSignIn: true }, signInPermission: true,
    earlyFetch: async (address, options) => {
      requests.push([address, options.credentials, options.redirect]);
      return { status: 200, url: target, redirected: true, headers: new Headers({
        'Content-Type': 'application/zip', 'Content-Disposition': 'attachment; filename="project-main.zip"', ETag: 'W/"commit"'
      }) };
    }
  });
  try {
    const sender = { ...earlySender, url: page, tab: { ...earlySender.tab, url: page } };
    assert.equal((await app.message({ type: 'early-download', url }, sender)).ok, true);
    assert.deepEqual(requests, [[url, 'omit', 'follow']]);
    assert.equal(app.sent[0].items[0].url, target);
    assert.equal(app.sent[0].items[0].originalUrl, url);
    assert.equal(app.sent[0].browserProof.length, undefined);
    assert.equal(app.sent[0].browserProof.basis, 'github-archive');
    assert.deepEqual(app.cookieLookups, []);
    assert.deepEqual(app.downloadHistory, []);
  } finally { app.stopWorker(); }
});

test('direct codeload archives accept weak ETags without length, but not unrelated endpoints', async () => {
  const url='https://codeload.github.com/owner/project/zip/refs/heads/main';
  const sender={...earlySender,url:'https://github.com/owner/project'};
  for(const [address,final,expected] of [[url,url,true],[url,url+'/wrong',false],
    ['https://codeload.github.com/zip/file', 'https://codeload.github.com/zip/file', false],
    ['https://example.com/owner/project/zip/refs/heads/main','https://example.com/owner/project/zip/refs/heads/main',false]]){
    const app=load({'browser-capture':started,'browser-transfer':transfer('active')},{
      prefs:{useSignIn:true},signInPermission:true,earlyFetch:async()=>({status:200,url:final,headers:new Headers({
        'Content-Type':'application/zip','Content-Disposition':'attachment; filename="project-main.zip"',ETag:'W/"commit"'
      })})
    });
    try{
      const reply=await app.message({type:'early-download',url:address},sender);
      assert.equal(reply.ok===true,expected);
      assert.equal(app.sent.length,expected?2:0);
      if(expected){
        assert.equal(app.sent[0].browserProof.basis,'github-archive');
        assert.equal(app.sent[0].items[0].url,url);
        assert.deepEqual(app.cookieLookups,[]);
      }
    }finally{app.stopWorker()}
  }
});

test('a failed pre-click probe explains the resulting Chrome miss without reopening it', async () => {
  const file = { ...activeDownload(), url: earlyUrl, bytesReceived: 1 };
  const app = load({}, { download: file, earlyFetch: async () => { throw new Error('probe failed'); } });
  try {
    const reply = await app.message({ type: 'early-download', url: earlyUrl }, earlySender);
    assert.equal(reply.fallback, true);
    await app.onCreated(file);
    assert.equal(app.sessionData.vesperCaptureDecisions[0].reason, 'probe-failed');
    assert.equal(app.sessionData.vesperCaptureDecisions[0].received, 1);
    assert.deepEqual(app.actions, []);
  } finally { app.stopWorker(); }
});
test('trusted direct intent accepts a seasoned Last-Modified only without an ETag', async () => {
  for (const [etag, date, allowed] of [
    ['', 'Tue, 03 Nov 2026 10:02:00 GMT', true],
    ['', 'Tue, 03 Nov 2026 10:00:30 GMT', false],
    ['W/"v1"', 'Tue, 03 Nov 2026 10:02:00 GMT', false]
  ]) {
    const modified = 'Tue, 03 Nov 2026 10:00:00 GMT';
    const app = load({'browser-capture':started,'browser-transfer':transfer('active')}, {
      earlyFetch: async () => earlyHeaders(earlyUrl, {ETag: etag, 'Last-Modified': modified, Date: date})
    });
    try {
      const reply = await app.message({type:'early-download', url:earlyUrl}, earlySender);
      assert.equal(reply.ok === true, allowed);
      if (allowed) assert.equal(app.sent[0].browserProof.lastModified, modified);
      else assert.equal(app.sent.length, 0);
    } finally { app.stopWorker(); }
  }
});
test('explicit download labels admit arbitrary routes with verified attachment responses',async()=>{
  const url='https://example.com/d/opaque-route?id=45';
  for(const [attachment,expected] of [['attachment; filename="report.pdf"',true],['inline',false]]){
    const app=load({'browser-capture':started,'browser-transfer':transfer('active')},
      {earlyFetch:async()=>earlyHeaders(url,{'Content-Type':'application/pdf','Content-Disposition':attachment})});
    try{
      const cand=app.evaluate('VesperEarlyDownload.candidate');
      assert.equal(cand(url,earlySender.url),null);
      assert.equal(cand(url,earlySender.url,null,true),url);
      assert.equal(cand(url+'&token=opaque',earlySender.url,null,true),url+'&token=opaque');
      assert.equal(app.evaluate('VesperEarlyDownload.probeEligible')(url+'&token=opaque'),false);
      const click=app.evaluate('VesperEarlyDownload.clickCandidate');
      const anchor={tagName:'A',href:url,textContent:'Download file',hasAttribute:()=>false,getAttribute:()=>null};
      const event={isTrusted:true,defaultPrevented:false,cancelable:true,button:0,composedPath:()=>[anchor]};
      for (const label of ['Download file','Download now','Download installer','Download setup','Download EXE','Download MSI','Download APK','Download CSV','Download ISO','Download DMG','Download 7z','Download RAR']) {
        assert.equal(click({...event,composedPath:()=>[{...anchor,textContent:label}]},earlySender.url)?.explicitIntent,true,label);
      }
      for (const label of ['Download instructions','Download page','Download manager settings','Learn more','Do not download','Download now to read more']) {
        assert.equal(click({...event,composedPath:()=>[{...anchor,textContent:label}]},earlySender.url),null,label);
      }
      assert.equal(click({...event,composedPath:()=>[{...anchor,textContent:'Learn more'}]},earlySender.url),null);
      const reply=await app.message({type:'early-download',url,explicitIntent:true},earlySender);
      assert.equal(reply.ok,expected);
      if(expected) assert.equal(app.sent[0].browserProof.acceptsRanges,false);
      assert.equal(app.sent.filter(x=>x.type==='browser-capture').length,expected?1:0);
    }finally{app.stopWorker();}
  }
});

test('explicit same-origin named exports admit extensionless URLs and safe query parameters',async()=>{
  for(const [url,name,mime] of [
    ['https://example.com/export','archive.zip','application/zip'],
    ['https://example.com/export?id=45&format=csv','report.csv','text/csv'],
    ['https://example.com/export?format=md','notes.md','text/markdown'],
    ['https://example.com/export?format=patch','fix.patch','text/x-diff'],
    ['https://example.com/export','unknown-format','application/x-custom'],
    ['https://example.com/export','', 'application/x-custom']
  ]){
    const app=load({'browser-capture':started,'browser-transfer':transfer('active')},{earlyFetch:async()=>earlyHeaders(url,{'Content-Type':mime})});
    try{
      assert.equal((await app.message({type:'early-download',url,downloadName:name},earlySender)).ok,true);
      assert.equal(app.sent[0].items[0].url,url);
    }finally{app.stopWorker()}
  }
});

test('synthetic navigation requires attachment even for an otherwise replayable executable',async()=>{
  const url='https://example.com/files/installer.exe';
  for(const attachment of ['inline','attachment; filename="installer.exe"']){
    const app=load({'browser-capture':started,'browser-transfer':transfer('active')},
      {earlyFetch:async()=>earlyHeaders(url,{'Content-Type':'application/octet-stream','Content-Disposition':attachment})});
    try{
      const reply=await app.message({type:'early-download',url,explicitIntent:true,requireAttachment:true},earlySender);
      assert.equal(reply.ok,attachment.startsWith('attachment'));
      assert.equal(app.sent.filter(x=>x.type==='browser-capture').length,attachment.startsWith('attachment')?1:0);
    }finally{app.stopWorker();}
  }
});

test('trusted nested accessible control gesture has bounded explicit intent',()=>{
  const app=load({});
  try{
    const gesture=app.evaluate('VesperEarlyDownload.controlGesture');
    const control={matches:()=>true,getAttribute:n=>n==='aria-labelledby'?'download-label':null,
      ownerDocument:{getElementById:()=>({textContent:'Export report'})},textContent:'',disabled:false};
    const event={isTrusted:true,button:0,composedPath:()=>[{},control]};
    assert.equal(gesture(event)?.explicit,true);
    assert.equal(gesture({...event,ctrlKey:true}),null);
    assert.equal(gesture({...event,isTrusted:false}),null);
    assert.equal(gesture({...event,composedPath:()=>[{}]}),null);
    assert.equal(gesture({...event,composedPath:()=>[{...control,disabled:true}]}),null);
  }finally{app.stopWorker();}
});
test('explicit names cannot turn opaque tokens, HTML or unrelated origins into verified downloads',async()=>{
  for(const [url,name,mime] of [
    ['https://example.com/export?token=single-use','archive.zip','application/zip'],
    ['https://example.com/export','report.csv','text/html'],
    ['https://other.example/export','archive.zip','application/zip'],
    ['https://example.com/export','../paper.pdf','application/pdf']
  ]){
    const app=load({}, {earlyFetch:async()=>earlyHeaders(url,{'Content-Type':mime})});
    try{assert.equal((await app.message({type:'early-download',url,downloadName:name},earlySender)).fallback,true);assert.equal(app.sent.length,0)}
    finally{app.stopWorker()}
  }
});
test('ambiguous links, HTML, missing validators, private mode and explicit queue preferences remain browser-owned',async()=>{
  for(const [url,changes,prefs,sender] of [
    [earlyUrl+'?token=x',{}, {},earlySender],
    ['https://example.com/article.pdf',{}, {},earlySender],
    [earlyUrl,{'Content-Type':'text/html'}, {},earlySender],
    [earlyUrl,{'ETag':'W/"v1"'}, {},earlySender],
    [earlyUrl,{}, {handoff:'queue'},earlySender],
    [earlyUrl,{}, {},{...earlySender,tab:{...earlySender.tab,incognito:true}}]
  ]){
    const app=load({}, {prefs,earlyFetch:async()=>earlyHeaders(url,changes)});
    try{assert.equal((await app.message({type:'early-download',url},sender)).fallback,true);assert.equal(app.sent.length,0)}
    finally{app.stopWorker()}
  }
});
test('same-origin signed-in early download requires permission and never follows a credentialed redirect',async()=>{
  for(const scenario of ['approved','disabled','no-permission','other-origin','redirect']){
    const url=scenario==='other-origin'?'https://other.example/setup.msi':earlyUrl;
    const requests=[];
    const app=load({'browser-submit':started,'browser-transfer':transfer('active')},{
      prefs:{useSignIn:scenario!=='disabled'},signInPermission:scenario!=='no-permission',
      earlyFetch:async(address,options)=>{
        requests.push(options);
        if(options.credentials==='omit')return earlyHeaders(address, {'ETag':'"guest-file"'});
        assert.equal(options.redirect,'error');
        return scenario==='redirect'?{...earlyHeaders('https://other.example/setup.msi'),redirected:true}:earlyHeaders(address);
      }});
    try{
      const reply=await app.message({type:'early-download',url},earlySender);
      assert.equal(reply.ok,scenario!=='redirect',scenario);
      assert.equal(requests.length,1,scenario);
      if(scenario==='approved'){
        assert.equal(app.sent[0].type,'browser-submit');
        assert.equal(app.sent[0].authorized,true);
        assert.equal(app.sent[0].items[0].cookie,'session=test-value');
        assert.equal(app.sent[0].browserProof.etag,'"v1"');
      }else if(scenario==='redirect') assert.equal(app.sent.length,0);
      else {
        assert.equal(requests[0].credentials,'omit');
        assert.equal(app.sent[0].type,'browser-capture');
        assert.equal(app.sent[0].items[0].cookie,undefined);
      }
    }finally{app.stopWorker()}
  }
});
test('early handoff protects the referring document path across origins',async()=>{
  const source='https://example.com/private/report?access=internal';
  const url='https://cdn.example.net/report.zip';
  const app=load({'browser-capture':started,'browser-transfer':transfer('active')},{earlyFetch:async address=>earlyHeaders(address)});
  try{
    const policy=app.evaluate('VesperEarlyDownload.referrer');
    assert.equal(policy(source,url,''),'https://example.com/');
    assert.equal(policy(source,url,'same-origin'),undefined);
    assert.equal(policy(source,'https://example.com/report.zip','origin'),'https://example.com/');
    assert.equal(policy(source,'https://example.com/report.zip','no-referrer'),undefined);
    assert.equal(policy(source,'http://example.com/report.zip','unsafe-url'),undefined);
    const sender={...earlySender,url:source};
    assert.equal((await app.message({type:'early-download',url},sender)).ok,true);
    assert.equal(app.sent[0].items[0].referer,'https://example.com/');
  }finally{app.stopWorker()}
});
test('refused native stage permits replay but uncertain acceptance never starts a duplicate',async()=>{
  for(const uncertain of [false,true]){
    const app=load({'browser-capture':uncertain?started:{ok:false,code:'site-refused'},
      'browser-transfer':()=>uncertain?{ok:false,code:'host-unavailable'}:transfer('failed')},
      {earlyFetch:async()=>earlyHeaders()});
    try{
      const reply=await app.message({type:'early-download',url:earlyUrl},earlySender);
      assert.equal(reply.fallback,!uncertain);
      assert.equal(app.sent.some(m=>m.operation==='accept'),uncertain);
      assert.equal(app.sent.at(-1).operation,'abandon');
    }finally{app.stopWorker()}
  }
});

test('F-46: archive paths and repository query parameters are recognized as early download candidates', () => {
  const app = load({});
  try {
    const page = 'https://github.com/DarkOrbitWeaver/VESPER';
    const cand = app.evaluate('VesperEarlyDownload.candidate');
    // GitHub zip endpoint
    assert.equal(cand('https://github.com/DarkOrbitWeaver/VESPER/archive/refs/heads/main.zip', page),
      'https://github.com/DarkOrbitWeaver/VESPER/archive/refs/heads/main.zip');
    // Codeload extensionless zip path
    assert.equal(cand('https://codeload.github.com/DarkOrbitWeaver/VESPER/zip/refs/heads/main', page),
      'https://codeload.github.com/DarkOrbitWeaver/VESPER/zip/refs/heads/main');
    // GitLab archive with ref query parameter
    assert.equal(cand('https://gitlab.com/group/repo/-/archive/main/repo-main.tar.gz?ref=main', 'https://gitlab.com/group/repo'),
      'https://gitlab.com/group/repo/-/archive/main/repo-main.tar.gz?ref=main');
    // Tarball path
    assert.equal(cand('https://github.com/DarkOrbitWeaver/VESPER/tarball/main', page),
      'https://github.com/DarkOrbitWeaver/VESPER/tarball/main');
  } finally { app.stopWorker(); }
});

test('a Chrome-completed archive is never imported into VESPER history', async () => {
  const codeloadUrl = 'https://codeload.github.com/DarkOrbitWeaver/VESPER/zip/refs/heads/main';
  const download = {
    id: 1046, url: codeloadUrl, finalUrl: codeloadUrl,
    filename: 'C:\\Downloads\\VESPER-main.zip', state: 'in_progress',
    danger: 'file', startTime: '2026-11-26T18:00:00.000Z', totalBytes: 6882236,
    bytesReceived: 0, canResume: false
  };
  const app = load({ 'browser-managed': { ok: true } }, { download, activity: true });
  await app.onCreated(download);
  // Chrome downloads it and danger becomes safe once SafeBrowsing finishes
  download.danger = 'safe';
  await app.onChanged({ id: download.id, danger: { previous: 'file', current: 'safe' } });
  // Simulated long download finishing 30 seconds later (well past 15s window)
  Object.assign(download, { state: 'complete', fileSize: 6882236, exists: true });
  await app.onChanged({ id: download.id, state: { current: 'complete' } });
  await app.recover();
  assert.equal(app.sent.some(message => message.type === 'browser-managed' && message.operation === 'complete'), false);
  assert.equal(download.state, 'complete');
  assert.equal(download.filename, 'C:\\Downloads\\VESPER-main.zip');
});

test('player identity recognizes TikTok /video/ID, Facebook share/watch, Instagram stories, and Reanime', () => {
  const app = load({});
  try {
    const id = app.evaluate('VesperPlayerSource.identity');
    assert.equal(id('https://www.tiktok.com/video/7704503448573578527'), 'tiktok:7704503448573578527');
    assert.equal(id('https://vm.tiktok.com/video/7704503448573578527'), 'tiktok:7704503448573578527');
    assert.equal(id('https://fb.watch/xyz123'), 'facebook:watch:xyz123');
    assert.equal(id('https://www.facebook.com/share/r/abc789/'), 'facebook:share:abc789');
    assert.equal(id('https://www.facebook.com/stories/12345/UzpfTEST=/?bucket_count=5'), 'facebook:story:12345:UzpfTEST=');
    assert.equal(id('https://www.instagram.com/stories/creator/350123456789/'), 'instagram:story:creator:350123456789');
    assert.equal(id('https://reanime.to/watch/demon-slayer/episode-1'), 'reanime:demon-slayer:episode-1');
  } finally { app.stopWorker(); }
});

test('YouTube and Bilibili fall back to browser-observed streams when desktop lookup is rate-limited or blocked', async () => {
  for (const [pageUrl, streamUrl, failureCode] of [
    ['https://www.youtube.com/watch?v=EK3tCffac5k', 'https://cdn.example/yt-hls/master.m3u8', 'rate-limited'],
    ['https://www.bilibili.com/video/BV1xx411c7mD', 'https://cdn.example/bili/master.m3u8', 'blocked']
  ]) {
    const app = load({
      'media-options': { ok: false, code: failureCode, message: 'Blocked on VPN' },
      'media-source-options': { ...mediaOptionsReply, data: { ...mediaOptionsReply.data, playbackMatches: 1 } }
    });
    const sender = { url: pageUrl, tab: { id: 19 }, frameId: 0, documentId: 'vpn-doc' };
    const now = Date.now();
    try {
      await app.onMedia({
        url: streamUrl, tabId: 19, frameId: 0, documentId: sender.documentId,
        method: 'GET', statusCode: 200, type: 'xmlhttprequest', timeStamp: now,
        responseHeaders: [{ name: 'Content-Type', value: 'application/vnd.apple.mpegurl' }]
      });
      const reply = await app.message(videoOptionsMessage(pageUrl, {
        playerUrl: `blob:${new URL(pageUrl).origin}/player`, playerPlaying: true, mediaChangedAt: now
      }), sender);
      assert.equal(reply.ok, true, `${pageUrl} should fall back to observed traffic after ${failureCode}`);
      assert.equal(app.sent[0].type, 'media-options');
      assert.equal(app.sent[1].type, 'media-source-options');
      assert.equal(app.sent[1].candidates[0].url, streamUrl);
    } finally { app.stopWorker(); }
  }
});

test('explicit click joins in-flight anonymous prefetch instead of starting a duplicate lookup', async () => {
  let resolveLookup;
  const app = load({ 'media-options': () => new Promise(resolve => { resolveLookup = resolve; }) });
  try {
    const p1 = app.message(videoOptionsMessage(videoPage, { prefetch: true }), videoSender);
    await waitFor(() => !!resolveLookup);
    const p2 = app.message(videoOptionsMessage(videoPage, { playerFacts: { durationSeconds: 120, height: 1080 } }), videoSender);
    assert.equal(app.sent.filter(m => m.type === 'media-options').length, 1);
    resolveLookup(mediaOptionsReply);
    const [r1, r2] = await Promise.all([p1, p2]);
    assert.equal(r1.ok, true);
    assert.equal(r2.ok, true);
    assert.deepEqual(r2.data.choices, mediaOptionsReply.data.choices);
  } finally { app.stopWorker(); }
});

test('early-download catches target=_blank, noreferrer privacy, and 405 HEAD -> 1-byte Range fallback', async () => {
  const methods = [];
  const app = load({ 'browser-capture': started, 'browser-transfer': transfer('active') }, {
    earlyFetch: async (url, opts) => {
      methods.push(opts.method);
      if (opts.method === 'HEAD') return { status: 405, url, headers: new Headers() };
      return {
        status: 206, url,
        headers: new Headers({
          'Content-Type': 'application/octet-stream',
          'Content-Range': 'bytes 0-0/500000',
          'ETag': '"ranged-v1"',
          'Content-Disposition': 'attachment'
        }),
        body: { cancel: async () => {} }
      };
    }
  });
  try {
    const click = app.evaluate('VesperEarlyDownload.clickCandidate');
    const anchor = {
      tagName: 'A', href: earlyUrl, target: '_blank', rel: 'noopener noreferrer',
      hasAttribute: () => false, getAttribute: n => n === 'download' ? null : null
    };
    const clicked = click({
      isTrusted: true, defaultPrevented: false, cancelable: true, button: 0,
      composedPath: () => [anchor]
    }, 'https://example.com/releases');
    assert.equal(clicked.url, earlyUrl);

    const reply = await app.message({ type: 'early-download', url: earlyUrl, omitReferrer: true }, earlySender);
    assert.equal(reply.ok, true);
    assert.deepEqual(methods, ['HEAD', 'GET']);
    assert.equal(app.sent[0].items[0].referer, undefined);
    assert.equal(app.sent[0].browserProof.length, 500000);
    assert.equal(app.sent[0].browserProof.etag, '"ranged-v1"');
  } finally { app.stopWorker(); }
});

test('a refused file stays Chrome-owned without a native handoff', async () => {
  for (const status of [401, 403, 404, 429]) {
    const methods = [];
    const app = load({}, { earlyFetch: async (url, options) => {
      methods.push(options.method);
      return { status, url, headers: new Headers() };
    } });
    try {
      const reply = await app.message({ type: 'early-download', url: earlyUrl }, earlySender);
      assert.equal(reply.fallback, true);
      assert.deepEqual(methods, status === 403 ? ['HEAD', 'GET'] : ['HEAD'], `HTTP ${status}`);
      assert.deepEqual(app.sent, []);
    } finally { app.stopWorker(); }
  }
});

test('TikTok lookup returning source-changed falls back to observed CDN stream', async () => {
  const pageUrl = 'https://www.tiktok.com/@creator/video/7608248907960814879';
  const cdnUrl = 'https://v16-webapp-prime.tiktokcdn.com/video/tos/clip.mp4';
  const sender = { url: pageUrl, tab: { id: 44 }, frameId: 0, documentId: 'tt-doc' };
  const now = Date.now();
  const app = load({
    'media-options': { ok: false, code: 'source-changed', message: 'TikTok player state was not found.' },
    'media-source-options': checkedSource(18)
  });
  try {
    await app.onMedia({
      url: cdnUrl, tabId: 44, frameId: 0, documentId: sender.documentId,
      method: 'GET', statusCode: 200, type: 'media', timeStamp: now,
      responseHeaders: [{ name: 'Content-Type', value: 'video/mp4' }, { name: 'Content-Length', value: '800000' }]
    });
    const reply = await app.message(videoOptionsMessage(pageUrl, {
      playerUrl: cdnUrl, playerPlaying: true, mediaChangedAt: now
    }), sender);
    assert.equal(reply.ok, true);
    assert.equal(app.sent[0].type, 'media-options');
    assert.equal(app.sent[1].type, 'media-source-options');
    assert.equal(app.sent[1].candidates[0].url, cdnUrl);
  } finally { app.stopWorker(); }
});

test('Instagram and TikTok do not start automatic format lookups', async () => {
  for (const page of ['https://www.instagram.com/reels/VesperFixture/', 'https://www.tiktok.com/@owner/video/7849240376246100000']) {
    const app = load({ 'media-options': mediaOptionsReply });
    try {
      const request = videoOptionsMessage(page, { prefetch: true, playerPlaying: true });
      const reply = await app.message(request, { tab: { id: 8, active: true }, url: page, documentId: 'social-fixture' });
      assert.equal(reply.data.prefetchSkipped, true);
      assert.equal(app.sent.length, 0);
    } finally { app.stopWorker(); }
  }
});

test('social source access refusals stop, while no-media may try the post without leaking private details', async () => {
  for (const [page, code] of [
    ['https://www.instagram.com/reel/sample/', 'site-refused'],
    ['https://www.tiktok.com/@sample/video/7849240376246100000', 'no-media'],
    ['https://www.instagram.com/reel/sample/', 'blocked']
  ]) {
    const url = 'https://media.example/clip.mp4?token=private-source';
    const fingerprint = Buffer.from(await webcrypto.subtle.digest('SHA-256', new TextEncoder().encode(url))).toString('hex');
    const sender = { url: page, tab: { id: 73 }, frameId: 0, documentId: 'private-document' };
    const now = Date.now();
    const app = load({ 'media-options': checkedSource(18), 'media-source-options': { ok: false, code } });
    try {
      await app.onMedia({ url, tabId: 73, frameId: 0, documentId: sender.documentId,
        method: 'GET', statusCode: 200, type: 'media', timeStamp: now,
        responseHeaders: responseHeaders({ 'Content-Type': 'video/mp4' }) });
      const reply = await app.message(videoOptionsMessage(page, {
        playerUrl: 'blob:' + new URL(page).origin + '/media-id',
        playerPlaying: true, mediaChangedAt: now, playerResourceFingerprints: [fingerprint]
      }), sender);
      assert.equal(app.sent[0].type, 'media-source-options');
      if (code === 'site-refused') {
        assert.equal(app.sent.length, 1, 'a browser-only option makes no second native site request');
        assert.equal(reply.data.browserBodyAvailable, true);
        assert.equal(reply.data.browserBodyProof.url, url);
      } else if (code === 'blocked') {
        assert.equal(app.sent.length, 1);
        assert.equal(reply.code, code);
        const report = reply.data.mediaFailure;
        assert.equal(report.boundPost, true);
        assert.equal(report.exactMatches, 1);
        assert.deepEqual([...report.observedLookups], [code]);
        assert.equal(report.postLookup, null);
        assert.doesNotMatch(JSON.stringify(report), /https:|private-source|private-document|media-id/);
      } else {
        assert.equal(app.sent[1].type, 'media-options');
        assert.equal(app.sent[1].url, page);
        assert.equal(reply.ok, true);
      }
    } finally { app.stopWorker(); }
  }
});

test('an Instagram picker can use the current Chrome file after a source-changed refusal', async () => {
  const page = 'https://www.instagram.com/reels/VesperFixture/';
  const url = 'https://video.cdninstagram.com/reel.mp4';
  const now = Date.now();
  const sender = { url: page, tab: { id: 44 }, documentId: 'reel-document', frameId: 0 };
  const failure = { ok: false, code: 'source-changed' };
  const app = load({ 'media-options': failure, 'media-source-options': failure });
  try {
    await app.onMedia({ url, tabId: 44, documentId: sender.documentId, frameId: 0,
      method: 'GET', type: 'media', statusCode: 200, timeStamp: now,
      responseHeaders: responseHeaders({ 'Content-Type': 'video/mp4', 'Content-Length': '800000' }) });
    const request = videoOptionsMessage(page, { playerUrl: url, playerPlaying: true, mediaChangedAt: now });
    const result = await app.message(request, sender);
    assert.equal(result.data.browserBodyProof.url, url);
    assert.equal(result.data.browserBodyProof.length, 800000);
    assert.equal(result.data.browserBodyProof.workerFetch, true);
    assert.equal((await app.message(request, { ...sender, documentId: 'other-document' })).data?.browserBodyAvailable, undefined);
  } finally { app.stopWorker(); }
});

test('controlled HTTP discovery retains a multi-hop redirect across intermediate worker restarts',async()=>{
  const page='https://www.tiktok.com/@fixture/video/1234567890123456789';
  const origin='https://www.tiktok.com/video/opaque?secret=origin-token';
  const target='https://v16.tiktokcdn.com/video/current.mp4?secret=cdn-token';
  for(const mode of ['exact','overlong','foreign-frame','wrong-request','superseded']){
    const now=Date.now(),sender={url:page,tab:{id:198},frameId:0,documentId:'multi-hop-restart'};
    const scope={pageUrl:page,playerPageUrl:page,playerUrl:origin,playerKey:'player-1',generation:1,
      mediaChangedAt:now,playerHasMedia:true,multiplePlayers:false,serviceWorkerPlayback:true,
      playerFacts:{durationSeconds:15.1,height:3816,kind:'video'}};
    const replies={'media-options':{ok:false,code:'source-changed'},'media-source-options':checkedSource(15.1)};
    const sessionData={};
    const hops=mode==='overlong'?6:3;
    let from=origin;
    for(let i=1;i<=hops;i++){
      const app=load(replies,{sessionData});
      try{
        const to=i===hops?target:target+'&hop='+i;
        const details={url:from,redirectUrl:to,requestId:'chain',tabId:198,documentId:sender.documentId,
          frameId:mode==='foreign-frame'&&i===2?1:0,method:'GET',type:'media',statusCode:302,timeStamp:now+i/10};
        if(mode==='superseded'&&i===2)app.onRedirect({...details,url:origin,redirectUrl:target+'&new=1',requestId:'new'});
        app.onRedirect(details);app.onRedirect(details);
        await app.evaluate('sourceStorageReady');await app.evaluate('sourceWrites.get(198)');
        from=to;
      }finally{app.stopWorker();}
    }
    const last=load(replies,{sessionData});
    try{
      await last.onMedia({url:target,requestId:mode==='wrong-request'?'other':'chain',tabId:198,
        documentId:sender.documentId,frameId:0,method:'GET',type:'media',statusCode:200,timeStamp:now+10,
        responseHeaders:responseHeaders({'Content-Type':'video/mp4','Content-Length':'500000'})});
      await last.onMedia({url:target+'&neighbor=1',requestId:'neighbor',tabId:198,
        documentId:sender.documentId,frameId:0,method:'GET',type:'media',statusCode:200,timeStamp:now+11,
        responseHeaders:responseHeaders({'Content-Type':'video/mp4','Content-Length':'500000'})});
      const result=await last.message({type:'media-options',...scope},sender);
      assert.equal(result.ok,mode==='exact',mode);
      const probes=last.sent.filter(m=>m.type==='media-source-options');
      assert.deepEqual(probes.map(m=>m.candidates[0].url),mode==='exact'?[target]:[],mode);
      if(mode==='exact')assert.equal(result.data.sourceChoices[0].independentConfirmation,true);
    }finally{last.stopWorker();}
  }
});

test('authorized controlled TikTok recovers a declared rendition without a browser redirect, and rechecks the post witness',async()=>{
  const page='https://www.tiktok.com/@fixture/video/7712183433530871060';
  const candidate='https://v16-webapp-prime.tiktok.com/video/tos/current/?sig=exact';
  for(const controlled of [true,false]) for(const mode of ['valid','sign-in','disabled','neighbor','foreign-page','changed','submit-changed','protected','refused','mismatch','partial','conflict']){
    const sender={url:mode==='foreign-page'?'https://www.tiktok.com/@fixture/video/7712183433530871061':page,
      tab:{id:199},frameId:0,documentId:'declared-post'};
    const now=Date.now(),scope={pageUrl:page,playerPageUrl:page,playerUrl:'https://www.tiktok.com/video/opaque',
      playerKey:'player-1',generation:1,mediaChangedAt:now,playerHasMedia:true,multiplePlayers:false,serviceWorkerPlayback:controlled,
      playerFacts:{durationSeconds:15.1,height:3816,kind:'video'},
      postResourceUrls:[mode==='partial'?candidate+'&bytestart=0&byteend=99':mode==='neighbor'?'https://unrelated.example/clip.mp4':candidate]};
    const code=mode==='sign-in'?'sign-in':mode==='protected'?'protected':mode==='refused'?'site-refused':'source-changed';
    const app=load({'media-options':{ok:false,code},'media-source-options':checkedSource(mode==='mismatch'?2.07:15.1),'media-select':{ok:true}},
      {signInPermission:true,prefs:{useSignIn:mode!=='disabled'}});
    try{
      const response=(url,tag)=>app.onMedia({url,tabId:199,frameId:0,documentId:sender.documentId,method:'GET',
        statusCode:200,type:'xmlhttprequest',timeStamp:now,responseHeaders:responseHeaders({'Content-Type':'video/mp4','Content-Length':'500000','ETag':tag})});
      await response(candidate+'-neighbor','"neighbor"');
      if(mode==='conflict'){await response(candidate,'"a"');await response(candidate,'"b"');}
      const options=await app.message({type:'media-options',...scope},sender);
      const allowed=['valid','sign-in','changed','submit-changed'].includes(mode);
      assert.equal(options.ok,allowed,mode+': '+JSON.stringify(options));
      const probes=app.sent.filter(m=>m.type==='media-source-options');
      assert.deepEqual(probes.map(m=>m.candidates[0].url),allowed||mode==='mismatch'?[candidate]:[],mode);
      if(!allowed)continue;
      const source=options.data.sourceChoices[0];
      assert.equal(source.requiresConfirmation,true);
      assert.equal(source.requiresPostWitness,true);
      assert.equal(source.fingerprint,undefined);
      const selected=await app.message({type:'media-source-select',...scope,
        ...(mode==='changed'?{postResourceUrls:[candidate+'-changed']}:{}),sourceChoice:source.token},sender);
      assert.equal(selected.ok,mode!=='changed',mode);
      if(!selected.ok)continue;
      const submit=await app.message({type:'media-select',...scope,mediaSession:selected.data.mediaSession,
        ...(mode==='submit-changed'?{postResourceUrls:[]}:{}),formatChoice:0,mode:'download'},sender);
      assert.equal(submit.ok,mode!=='submit-changed',mode);
    }finally{app.stopWorker();}
  }
});

test('Instagram live post declarations take precedence over unrelated fresh traffic',async()=>{
  const page='https://www.instagram.com/reels/DgY9ukQzYh9/',feed='https://www.instagram.com/reels/';
  const candidate='https://scontent.cdninstagram.com/selected.mp4?token=fixture';
  for(const mode of ['valid','neighbor','stale','changed','multiple']){
    const now=Date.now(),sender={url:feed,tab:{id:198},frameId:0,documentId:'ig-live-declaration'};
    const scope={pageUrl:page,playerPageUrl:page,playerUrl:'blob:https://www.instagram.com/current',
      playerKey:'player-1',generation:1,mediaChangedAt:now,playerHasMedia:true,multiplePlayers:mode==='multiple',
      serviceWorkerPlayback:true,playerFacts:{durationSeconds:28,height:720,kind:'video'},postResourceUrls:[candidate]};
    const app=load({'media-options':{ok:false,code:'source-changed'},'media-source-options':checkedSource(28),'media-select':{ok:true}},
      {signInPermission:true,prefs:{useSignIn:true}});
    try{
      const observe=(url,at)=>app.onMedia({url,tabId:198,frameId:0,documentId:sender.documentId,method:'GET',
        statusCode:200,type:'xmlhttprequest',timeStamp:at,responseHeaders:responseHeaders({'Content-Type':'video/mp4','Content-Length':'500000','ETag':'"media"'})});
      await observe(candidate+'-neighbor',now);
      if(mode!=='neighbor')await observe(candidate,mode==='stale'?now-30000:now);
      const result=await app.message({type:'media-options',...scope},sender);
      const probes=app.sent.filter(m=>m.type==='media-source-options');
      if(mode==='valid'||mode==='changed'){
        assert.equal(result.ok,true,JSON.stringify(result));
        assert.deepEqual(probes.map(m=>m.candidates[0].url),[candidate]);
        const choice=result.data.sourceChoices[0];
        assert.equal(choice.requiresPostWitness,true);
        const selected=await app.message({...scope,type:'media-source-select',sourceChoice:choice.token,
          postResourceUrls:mode==='changed'?[]:[candidate]},sender);
        assert.equal(selected.ok,mode!=='changed');
        if(selected.ok)assert.equal((await app.message({...scope,type:'media-select',mediaSession:selected.data.mediaSession,formatChoice:0,mode:'download'},sender)).ok,true);
      }else{
        // Weak observed routes may present a confirmation choice, but must
        // not claim a current post declaration for stale or ambiguous media.
        assert.equal(result.data?.sourceChoices?.some(choice=>choice.requiresPostWitness)||false,false);
        assert.equal(probes.some(m=>m.candidates[0].url===candidate),false);
      }
    }finally{app.stopWorker();}
  }
});


test('signed-in TikTok feed declarations require a fresh observed rendition of the selected post',async()=>{
  const page='https://www.tiktok.com/embed/v2/7712183433530871060',feed='https://www.tiktok.com/';
  const candidate='https://v16-webapp-prime.tiktok.com/video/tos/current/?sig=exact';
  for(const mode of ['valid','unobserved','stale','foreign','neighbor','changed','disabled','multiple']){
    const now=Date.now(),sender={url:feed,tab:{id:199},frameId:0,documentId:'feed-declaration'};
    const scope={pageUrl:page,playerPageUrl:page,playerUrl:'https://www.tiktok.com/video/opaque',
      playerKey:'player-1',generation:1,mediaChangedAt:now,playerHasMedia:true,multiplePlayers:mode==='multiple',
      serviceWorkerPlayback:false,playerFacts:{durationSeconds:15.1,height:3816,kind:'video'},
      postResourceUrls:[candidate]};
    const app=load({'media-options':{ok:false,code:'source-changed'},'media-source-options':checkedSource(15.1),'media-select':{ok:true}},
      {signInPermission:true,prefs:{useSignIn:mode!=='disabled'}});
    try{
      if(mode!=='unobserved')await app.onMedia({url:mode==='neighbor'?candidate+'-other':candidate,
        tabId:199,frameId:0,documentId:mode==='foreign'?'old-document':sender.documentId,method:'GET',
        statusCode:200,type:'xmlhttprequest',timeStamp:mode==='stale'?now-30000:now,
        responseHeaders:responseHeaders({'Content-Type':'video/mp4','Content-Length':'500000','ETag':'"media"'})});
      const result=await app.message({type:'media-options',...scope},sender);
      const allowed=mode==='valid'||mode==='changed';
      assert.equal(result.ok,allowed,mode+': '+JSON.stringify(result));
      const probes=app.sent.filter(m=>m.type==='media-source-options');
      assert.deepEqual(probes.map(m=>m.candidates[0].url),allowed?[candidate]:[],mode);
      if(!allowed)continue;
      const choice=result.data.sourceChoices[0];
      assert.equal(choice.requiresPostWitness,true);
      const selected=await app.message({...scope,type:'media-source-select',sourceChoice:choice.token,
        mediaChangedAt:mode==='changed'?now+1:now},sender);
      assert.equal(selected.ok,mode!=='changed',mode);
      if(selected.ok)assert.equal((await app.message({...scope,type:'media-select',mediaSession:selected.data.mediaSession,formatChoice:0,mode:'download'},sender)).ok,true);
    }finally{app.stopWorker();}
  }
});

test('declared post recovery retains observed byte ranges and invalidates changed extents',async()=>{
  const page='https://www.tiktok.com/@fixture/video/7712183433530871060';
  const candidate='https://v16-webapp-prime.tiktok.com/video/tos/current/?sig=exact';
  for(const changed of [false,true]){
    const sender={url:page,tab:{id:199},frameId:0,documentId:'declared-range'};
    const now=Date.now(),scope={pageUrl:page,playerPageUrl:page,playerUrl:'https://www.tiktok.com/video/opaque',
      playerKey:'player-1',generation:1,mediaChangedAt:now,playerHasMedia:true,multiplePlayers:false,serviceWorkerPlayback:true,
      playerFacts:{durationSeconds:15.1,height:3816,kind:'video'},postResourceUrls:[candidate]};
    const app=load({'media-options':{ok:false,code:'source-changed'},'media-range-options':checkedSource(15.1),'media-select':{ok:true}},
      {signInPermission:true,prefs:{useSignIn:true}});
    try{
      const observe=async(start,end)=>app.onMedia({url:candidate+'&bytestart='+start+'&byteend='+end,tabId:199,frameId:0,documentId:sender.documentId,
        method:'GET',statusCode:200,type:'xmlhttprequest',timeStamp:now,
        responseHeaders:responseHeaders({'Content-Type':'video/mp4','Content-Length':String(end-start+1)})});
      await observe(0,99999); await observe(100000,199999);
      const result=await app.message({type:'media-options',...scope},sender);
      assert.equal(result.ok,true,JSON.stringify(result));
      const probe=app.sent.find(m=>m.type==='media-range-options');
      assert.equal(probe.candidates[0].url,candidate);
      assert.equal(probe.candidates[0].observedMinimumLength,200000);
      assert.equal(app.sent.some(m=>m.type==='media-source-options'),false);
      const selected=await app.message({type:'media-source-select',...scope,sourceChoice:result.data.sourceChoices[0].token},sender);
      assert.equal(selected.ok,true,JSON.stringify(selected));
      if(changed)await observe(200000,299999);
      const submitted=await app.message({type:'media-select',...scope,mediaSession:selected.data.mediaSession,formatChoice:0,mode:'download'},sender);
      assert.equal(submitted.ok,!changed);
    }finally{app.stopWorker();}
  }
});

test('controlled playback can offer only a scoped independently identified validated browser representation after native refusal', async()=>{
  const page='https://www.tiktok.com/@fixture/video/1234567890123456789';
  const origin='https://www.tiktok.com/video/opaque',target='https://v16.tiktokcdn.com/video/current.mp4';
  for(const mode of ['valid','no-etag','foreign','new-chain','disabled','protected','multiple']){
    const now=Date.now(),sender={url:page,tab:{id:198},frameId:0,documentId:'redirect-body'};
    const scope={pageUrl:page,playerPageUrl:page,playerUrl:origin,playerKey:'player-1',generation:1,
      mediaChangedAt:now,playerHasMedia:true,multiplePlayers:mode==='multiple',serviceWorkerPlayback:true,
      playerFacts:{durationSeconds:15.1,height:720,kind:'video'}};
    const refusal={ok:false,code:mode==='protected'?'protected':'site-refused'};
    const app=load({'media-options':{ok:false,code:'source-changed'},'media-range-options':refusal,'media-source-options':refusal},
      {signInPermission:true,prefs:{useSignIn:mode!=='disabled'}});
    try{
      const redirect=(id,url,doc=sender.documentId)=>app.onRedirect({url:origin,redirectUrl:url,requestId:id,tabId:198,
        documentId:doc,frameId:0,method:'GET',type:'media',statusCode:302,timeStamp:id==='replacement'?now+2:now});
      redirect('original',target,mode==='foreign'?'foreign-document':sender.documentId);
      await app.onMedia({url:target,requestId:'original',tabId:198,documentId:sender.documentId,frameId:0,
        method:'GET',type:'media',statusCode:206,timeStamp:now+1,responseHeaders:responseHeaders({
          'Content-Type':'video/mp4','Content-Length':'100000','Content-Range':'bytes 0-99999/500000',
          ...(mode==='no-etag'?{}:{ETag:'"exact"'})})});
      if(mode==='new-chain')redirect('replacement',target+'?changed=1');
      const result=await app.message({type:'media-options',...scope},sender);
      assert.equal(result.data?.browserBodyAvailable===true,mode==='valid',mode+': '+JSON.stringify(result));
      if(mode==='valid'){
        assert.equal(result.data.browserBodyProof.url,target);
        assert.equal(result.data.browserBodyProof.etag,'"exact"');
        assert.equal(result.data.browserBodyProof.controlledRedirect,true);
        assert.equal(result.data.browserBodyProof.length,500000);
      }
    }finally{app.stopWorker();}
  }
});

test('long segmented playback retains its parent and uses all 24 witnesses without probing partial bodies',async()=>{
  const page='https://video.example/watch/long', parent='https://cdn.example/asset12345/index.mpd';
  const now=Date.now(),sender={url:page,tab:{id:199},frameId:0,documentId:'long-stream'};
  const manifestReply=checkedSource(238.4);
  const app=load({'media-options':{ok:false,code:'no-media'},'media-source-options':manifestReply});
  try{
    const report=(url,mime,at)=>app.onMedia({url,tabId:199,frameId:0,documentId:sender.documentId,
      method:'GET',statusCode:200,type:'xmlhttprequest',timeStamp:at,
      responseHeaders:responseHeaders({'Content-Type':mime,'Content-Length':'500000'})});
    await report(parent,'application/dash+xml',now-60000);
    const fragments=Array.from({length:40},(_,i)=>'https://cdn.example/asset12345/object.mp4?partid='+i);
    for(const [i,url] of fragments.entries())await report(url,'video/mp4',now-40000+i*1000);
    const hashes=await Promise.all(fragments.slice(-24).map(async url=>Buffer.from(await webcrypto.subtle.digest('SHA-256',new TextEncoder().encode(url))).toString('hex')));
    const request={type:'media-options',pageUrl:page,playerPageUrl:page,playerUrl:'blob:https://video.example/player',
      playerKey:'player-1',generation:1,playerHasMedia:true,playerPlaying:true,multiplePlayers:false,mediaChangedAt:now-61000,
      playerFacts:{durationSeconds:238.4,height:1080,kind:'video'},playerResourceFingerprints:hashes,
      playerPartialFingerprints:hashes,playerFragmentUrls:['https://cdn.example/asset12345/object.mp4']};
    const result=await app.message(request,sender);
    const probes=app.sent.filter(m=>m.type==='media-source-options'||m.type==='media-range-options');
    assert.deepEqual(probes.map(m=>m.candidates[0].url),[parent]);
    assert.equal(probes[0].playbackFingerprints.length,24);
    assert.ok(result.ok);
    const retained=await app.evaluate('tabState(199)');
    assert.ok(retained.sources.some(x=>x.url===parent));
    assert.equal(retained.sources.length,25);
  }finally{app.stopWorker();}
});

test('the newest half of a full witness window still prioritizes the matching signed resource',async()=>{
  const page='https://video.example/watch/42',actual='https://cdn.example/movie.mp4?sig=current',neighbor='https://cdn.example/movie.mp4?sig=neighbor';
  const now=Date.now(),sender={url:page,tab:{id:199},frameId:0,documentId:'late-witness'};
  const app=load({'media-source-options':checkedSource(60)});
  try{
    for(const url of [neighbor,actual])await app.onMedia({url,tabId:199,frameId:0,documentId:sender.documentId,
      method:'GET',statusCode:200,type:'xmlhttprequest',timeStamp:now,responseHeaders:responseHeaders({'Content-Type':'video/mp4','Content-Length':'500000'})});
    const fingerprint=Buffer.from(await webcrypto.subtle.digest('SHA-256',new TextEncoder().encode(actual))).toString('hex');
    const hashes=[...Array.from({length:23},(_,i)=>i.toString(16).padStart(64,'0')),fingerprint];
    await app.message({type:'media-options',pageUrl:page,playerPageUrl:page,playerUrl:'blob:https://video.example/player',
      playerKey:'player-1',generation:1,playerHasMedia:true,mediaChangedAt:now,playerResourceFingerprints:hashes,
      playerFacts:{durationSeconds:60,kind:'video'}},sender);
    const checks=app.sent.filter(x=>x.type==='media-source-options');
    assert.equal(checks[0].candidates[0].url,actual);
    assert.equal(checks[0].playbackFingerprints.length,24);
  }finally{app.stopWorker();}
});

test('one retained fragment is not an original file fallback after native discovery refuses it',async()=>{
  const page='https://video.example/watch/42',url='https://cdn.example/opaque.mp4';
  const now=Date.now(),sender={url:page,tab:{id:199},frameId:0,documentId:'fragment-body'};
  const app=load({'media-options':{ok:false,code:'no-media'},'media-source-options':{ok:false,code:'site-refused'}});
  try{
    await app.onMedia({url,tabId:199,frameId:0,documentId:sender.documentId,method:'GET',statusCode:200,type:'xmlhttprequest',
      timeStamp:now,responseHeaders:responseHeaders({'Content-Type':'video/mp4','Content-Length':'500000',ETag:'"fragment"'})});
    const digest=Buffer.from(await webcrypto.subtle.digest('SHA-256',new TextEncoder().encode(url))).toString('hex');
    const request={type:'media-options',pageUrl:page,playerPageUrl:page,playerUrl:'blob:https://video.example/player',
      playerKey:'player-1',generation:1,playerHasMedia:true,mediaChangedAt:now,playerResourceFingerprints:[digest],
      playerPartialFingerprints:[digest],playerFacts:{durationSeconds:60,kind:'video'}};
    const result=await app.message(request,sender);
    assert.equal(result.data?.browserBodyAvailable,undefined);
    assert.equal(app.sent.some(m=>m.type==='media-source-options'),false);
  }finally{app.stopWorker();}
});

test('an unusable standalone response does not consume the parent-catalogue recovery route',async()=>{
  const direct='https://media.example/observed.mp4';
  const parent='https://catalog.example/video.mpd';
  const digest=Buffer.from(await webcrypto.subtle.digest('SHA-256',new TextEncoder().encode(direct))).toString('hex');
  for(const mode of ['structural','mismatch','long-playback','site-refused','protected','expired-parent','stale-player']){
    const {app,scope,sender,add}=parentFixture({'media-source-options':req=>{
      if(req.candidates[0].url===parent)return parentReply();
      if(mode==='mismatch')return checkedSource(2);
      return {ok:false,code:mode==='site-refused'||mode==='protected'?mode:'no-media'};
    },'media-select':{ok:true}},()=>mode!=='stale-player');
    try{
      if(mode==='long-playback')scope.mediaChangedAt-=5*60_000;
      const manifest=mode==='expired-parent'?parent+'?expires=1600000000':parent;
      await add(manifest,'dash');
      scope.playerResourceFingerprints=[digest,'1'.repeat(64)];
      scope.recentAppendFingerprints=['1'.repeat(64)];
      await app.onMedia({url:direct,tabId:221,frameId:0,documentId:sender.documentId,method:'GET',statusCode:200,type:'xmlhttprequest',
        timeStamp:Date.now(),responseHeaders:responseHeaders({'Content-Type':'video/mp4','Content-Length':'500000'})});
      const reply=await app.message({...scope,type:'media-options'},sender);
      const probes=app.sent.filter(req=>req.type==='media-source-options');
      const allowed=['structural','mismatch','long-playback'].includes(mode);
      assert.equal(!!reply.data?.sourceChoices?.[0]?.requiresPlaybackWitness,allowed,mode+': '+JSON.stringify(reply));
      assert.deepEqual(probes.map(r=>r.candidates[0].url),allowed?[direct,parent]:[direct],mode);
      if(allowed){
        const selected=await app.message({...scope,type:'media-source-select',sourceChoice:reply.data.sourceChoices[0].token},sender);
        assert.equal(selected.ok,true,mode);
      }
    }finally{app.stopWorker();}
  }
});

test('a non-controlled object player can investigate a cross-CDN parent using the same current append proof',async()=>{
  const {app,scope,sender,add}=parentFixture({'media-options':{ok:false,code:'no-media'},'media-source-options':()=>parentReply()},message=>message.controlled===false);
  try{
    scope.serviceWorkerPlayback=false;
    scope.pageUrl=scope.playerPageUrl=sender.url='https://x.com/home';
    scope.playerUrl='blob:https://x.com/fixture';
    await add('https://lists.example/path/main.m3u8');
    const options=await app.message({...scope,type:'media-options'},sender);
    assert.equal(options.ok,true,JSON.stringify(options));
    assert.equal(options.data.sourceChoices[0].requiresPlaybackWitness,true);
    assert.equal(app.sent.filter(req=>req.type==='media-source-options').length,1);
    const selected=await app.message({...scope,type:'media-source-select',sourceChoice:options.data.sourceChoices[0].token},sender);
    assert.equal(selected.ok,true,JSON.stringify(selected));
  }finally{app.stopWorker();}
});

test('active media observation leases survive worker restart without reviving expired or paused tabs',async()=>{
  const sessionData={};
  const first=load({}, {sessionData});
  const sender={url:'https://example.test/watch',tab:{id:88},frameId:0,documentId:'lease-doc'};
  try{
    await first.message({type:'media-element',watching:true},sender);
    assert.equal(sessionData.vesperMediaWatches[0][0],88);
    const expiry=sessionData.vesperMediaWatches[0][1];
    sessionData.vesperMediaWatches.push([89,Date.now()-10000],[90,Date.now()+86400000]);
    first.stopWorker();
    const next=load({}, {sessionData});
    try{
      await next.evaluate('mediaWatchesReady');
      assert.deepEqual([...next.manifestWatchers.keys()],[88]);
      assert.equal(sessionData.vesperMediaWatches[0][1],expiry,'restoration must not extend a lease');
      const observe=next.manifestWatchers.get(88);
      const now=Date.now(),url='https://unfamiliar.example/opaque?id=1';
      await observe({url,tabId:88,frameId:0,documentId:sender.documentId,method:'GET',type:'xmlhttprequest',
        statusCode:200,timeStamp:now,responseHeaders:responseHeaders({'Content-Type':'application/dash+xml'})});
      assert.ok((await next.evaluate('tabState(88)')).sources.some(x=>x.url===url));
      await next.evaluate('unwatchTab(88)');
      await observe({url:url+'&later=1',tabId:88,frameId:0,documentId:sender.documentId,method:'GET',type:'xmlhttprequest',
        statusCode:200,timeStamp:now,responseHeaders:responseHeaders({'Content-Type':'application/dash+xml'})});
      assert.equal((await next.evaluate('tabState(88)')).sources.length,1);
      assert.deepEqual(sessionData.vesperMediaWatches,[]);
    }finally{next.stopWorker();}
    sessionData.vesperMediaWatches=[[88,expiry]];
    const paused=load({}, {sessionData,localData:{vesperPaused:true}});
    try{
      await paused.evaluate('mediaWatchesReady');
      assert.equal(paused.manifestWatchers.size,0);
      assert.deepEqual(sessionData.vesperMediaWatches,[]);
    }finally{paused.stopWorker();}
  }finally{first.stopWorker();}
});

test('independent acquisition passes playback fingerprints into native catalogue verification and prioritizes matched delivery',async()=>{
  const page='https://example.test/watch',direct='https://cdn.example/independent.mp4',parent='https://catalog.example/current.mpd';
  const now=Date.now(),sender={url:page,tab:{id:93},frameId:0,documentId:'independent-verified-parent'};
  const digest=async url=>Buffer.from(await webcrypto.subtle.digest('SHA-256',new TextEncoder().encode(url))).toString('hex');
  const fingerprints=[await digest(direct),await digest(parent),...Array.from({length:22},(_,i)=>i.toString(16).padStart(64,'0'))];
  const app=load({'media-source-options':req=>req.candidates[0].url===parent?parentReply(fingerprints):checkedSource(61)});
  try{
    for(const [url,mime] of [[direct,'video/mp4'],[parent,'application/dash+xml']])
      await app.onMedia({url,tabId:93,frameId:0,documentId:sender.documentId,method:'GET',type:'xmlhttprequest',
        statusCode:200,timeStamp:now,responseHeaders:responseHeaders({'Content-Type':mime,'Content-Length':'500000'})});
    const result=await app.message({type:'media-options',pageUrl:page,playerPageUrl:page,playerUrl:'blob:https://example.test/player',
      playerKey:'player-1',generation:1,mediaChangedAt:now,playerHasMedia:true,multiplePlayers:false,serviceWorkerPlayback:true,
      playerFacts:{durationSeconds:61,height:720,kind:'video'},playerResourceFingerprints:fingerprints},sender);
    assert.equal(result.ok,true,JSON.stringify(result));
    assert.equal(result.data.sourceChoices.length,2);
    assert.ok(app.sent.filter(req=>req.type==='media-source-options').every(req=>req.playbackFingerprints.length===24));
    assert.equal(app.evaluate('sourceSelections.get('+JSON.stringify(result.data.sourceChoices[0].token)+').url'),parent);
    assert.equal(result.data.sourceChoices[0].requiresConfirmation,true);
  }finally{app.stopWorker();}
});

test('a metadata-compatible but weakly attributed file does not suppress a corroborated parent stream',async()=>{
  const direct='https://media.example/assets/observed.mp4';
  const parent='https://catalog.example/video.mpd';
  const digest=Buffer.from(await webcrypto.subtle.digest('SHA-256',new TextEncoder().encode(direct))).toString('hex');
  for(const mode of ['weak','exact','no-membership','protected','duplicate-proof']){
    const {app,scope,sender,add}=parentFixture({'media-source-options':req=>{
      if(req.candidates[0].url!==parent)return checkedSource(61);
      if(mode==='protected')return {ok:false,code:'protected'};
      if(mode==='duplicate-proof')return parentReply(['1'.repeat(64),'1'.repeat(64)]);
      return parentReply(mode==='no-membership'?[]:['1'.repeat(64)]);
    }});
    try{
      await add(parent,'dash');
      scope.playerFragmentUrls=[direct];
      if(mode==='exact')scope.playerResourceFingerprints=[digest,'1'.repeat(64)];
      scope.recentAppendFingerprints=['1'.repeat(64)];
      await app.onMedia({url:direct,tabId:221,frameId:0,documentId:sender.documentId,method:'GET',statusCode:200,type:'xmlhttprequest',
        timeStamp:Date.now(),responseHeaders:responseHeaders({'Content-Type':'video/mp4','Content-Length':'500000'})});
      const reply=await app.message({...scope,type:'media-options'},sender);
      const probes=app.sent.filter(req=>req.type==='media-source-options');
      assert.deepEqual(probes.map(r=>r.candidates[0].url),mode==='exact'?[direct]:[direct,parent],mode);
      if(mode==='protected'){assert.equal(reply.code,'protected');continue;}
      assert.ok(reply.ok,mode);
      const first=reply.data.sourceChoices[0];
      assert.equal(!!first.requiresPlaybackWitness,mode==='weak',mode);
      assert.equal(first.requiresConfirmation,true);
    }finally{app.stopWorker();}
  }
});

test('an empty successful page response is not a terminal discovery result',async()=>{
  const page='https://www.instagram.com/reel/EmptyFixture/', manifest='https://cdn.example/program.m3u8';
  const now=Date.now(),sender={url:page,tab:{id:222},frameId:0,documentId:'empty-options'};
  const app=load({'media-options':{ok:true,data:{choices:[]}},'media-source-options':checkedSource(61)});
  try{
    await app.onMedia({url:manifest,tabId:222,frameId:0,documentId:sender.documentId,method:'GET',statusCode:200,type:'xmlhttprequest',
      timeStamp:now,responseHeaders:responseHeaders({'Content-Type':'application/vnd.apple.mpegurl'})});
    const reply=await app.message({type:'media-options',pageUrl:page,playerPageUrl:page,playerUrl:'blob:https://www.instagram.com/player',
      generation:1,playerHasMedia:true,playerPlaying:true,mediaChangedAt:now,playerFacts:{durationSeconds:61,kind:'video'}},sender);
    assert.equal(reply.ok,true,JSON.stringify(reply));
    assert.ok(reply.data.sourceChoices?.length||reply.data.choices?.length);
    assert.deepEqual(app.sent.map(x=>x.type),['media-options','media-source-options']);
  }finally{app.stopWorker();}
});

test('signed-in range confirmation preserves the original verification constraints',async()=>{
  const page='https://video.example/watch/private',url='https://video.example/media/opaque';
  const now=Date.now(),sender={url:page,tab:{id:223},frameId:0,documentId:'signed-range-confirm'};
  const scope={pageUrl:page,playerPageUrl:page,playerUrl:url,playerKey:'player-1',generation:1,
    mediaChangedAt:now,playerHasMedia:true,multiplePlayers:false,serviceWorkerPlayback:true,
    playerFacts:{durationSeconds:61,height:720,kind:'video'}};
  for(const revoked of [false,true]){
    const app=load({'media-range-options':req=>req.authorized?checkedSource(61):{ok:false,code:'sign-in'}},
      {signInPermission:true,prefs:{useSignIn:true}});
    try{
      await app.onMedia({url,tabId:223,frameId:0,documentId:sender.documentId,method:'GET',statusCode:206,type:'media',
        timeStamp:now,responseHeaders:responseHeaders({'Content-Type':'video/mp4','Content-Range':'bytes 0-99999/700000',
          'Content-Length':'100000','ETag':'"fixture"'})});
      const options=await app.message({...scope,type:'media-options'},sender);
      assert.equal(options.ok,true,JSON.stringify(options));
      if(revoked)await app.setPrefs({useSignIn:false});
      const selected=await app.message({...scope,type:'media-source-select',sourceChoice:options.data.sourceChoices[0].token},sender);
      assert.equal(selected.ok,!revoked,JSON.stringify(selected));
      const requests=app.sent.filter(m=>m.type==='media-range-options');
      assert.equal(requests.length,2);
      for(const req of requests){
        assert.equal(req.expectedPlaybackDuration,61);
        assert.equal(req.candidates[0].url,url);
        assert.equal(req.candidates[0].observedLength,700000);
        assert.equal(req.candidates[0].observedETag,'"fixture"');
      }
      assert.equal(requests[0].authorized,true);
      assert.equal(!!requests[1].authorized,!revoked);
    }finally{app.stopWorker();}
  }
});

test('path-limited sign-in stays on the current document path and never becomes origin-wide authorization',async()=>{
  const page='https://video.example/watch/clip',sender={url:page,tab:{id:224},frameId:0,documentId:'path-auth'};
  for(const mode of ['exact','other-document','no-document','incognito','disabled','passive','wrong-path']){
    const app=load({'media-options':req=>req.hostCredentials?.some(x=>x.url===page)?checkedSource(61):{ok:false,code:'sign-in'}},
      {signInPermission:true,prefs:{useSignIn:mode!=='disabled'},
        cookies:[{name:'fixture',value:'path-only',path:mode==='wrong-path'?'/watcher':'/watch',sameSite:'strict'}]});
    try{
      const actual={...sender, ...(mode==='other-document'?{url:'https://video.example/other'}:{}),
        ...(mode==='no-document'?{documentId:undefined}:{}),
        ...(mode==='incognito'?{tab:{id:224,incognito:true}}:{})};
      const auth=await app.evaluate('mediaAuthorization('+JSON.stringify(page)+','+JSON.stringify(actual)+','+JSON.stringify({userGesture:mode!=='passive'})+')');
      assert.equal(!!auth.authorized,mode==='exact',mode);
      assert.equal(auth.mediaAuth?.cookie,undefined,mode);
      if(mode==='exact'){
        assert.deepEqual(structuredClone(auth.hostCredentials),[{url:page,cookie:'fixture=path-only'}]);
        const reply=await app.message(videoOptionsMessage(page),sender);
        assert.equal(reply.ok,true,JSON.stringify(reply));
        assert.equal(app.sent[0].mediaAuth.cookie,undefined);
        assert.deepEqual(structuredClone(app.sent[0].hostCredentials),[{url:page,cookie:'fixture=path-only'}]);
      }else assert.equal(auth.hostCredentials,undefined,mode);
    }finally{app.stopWorker();}
  }
});

test('copied append hints distinguish scoped signed range families without granting exact source authority',async()=>{
  const page='https://video.example/watch',now=Date.now(),sender={url:page,tab:{id:225},frameId:0,documentId:'sample-family'};
  const scope={pageUrl:page,playerPageUrl:page,playerUrl:'blob:https://video.example/player',playerKey:'player-1',generation:1,
    mediaChangedAt:now,playerHasMedia:true,multiplePlayers:false,serviceWorkerPlayback:true,playerFacts:{durationSeconds:61,height:720,kind:'video'}};
  const actual='https://cdn.example/media.mp4?sig=actual',other='https://cdn.example/media.mp4?sig=neighbor';
  const slice=url=>url+'&bytestart=0&byteend=199999';
  const digest=async url=>Buffer.from(await webcrypto.subtle.digest('SHA-256',new TextEncoder().encode(url))).toString('hex');
  for(const mode of ['sample','exact','foreign','expired']){
    const app=load({'media-range-options':checkedSource(61)});
    try{
      for(const url of [other,actual])await app.onMedia({url:slice(url),tabId:225,frameId:0,
        documentId:mode==='foreign'&&url===actual?'other-document':sender.documentId,
        method:'GET',statusCode:200,type:'xmlhttprequest',timeStamp:mode==='expired'&&url===actual?now-31*60000:now,
        responseHeaders:responseHeaders({'Content-Type':'video/mp4','Content-Length':'200000'})});
      const evidence=mode==='exact'?{playerResourceFingerprints:[await digest(slice(actual))]}:{playerSampleFingerprints:[await digest(slice(actual))]};
      const result=await app.message({...scope,...evidence,type:'media-options'},sender);
      const probes=app.sent.filter(m=>m.type==='media-range-options');
      assert.deepEqual(probes.map(m=>m.candidates[0].url),mode==='sample'||mode==='exact'?[actual]:[other],mode);
      assert.equal(result.data.weakSourceChoices,mode!=='exact',mode);
      assert.ok(result.data.sourceChoices.every(choice=>choice.requiresConfirmation===true),mode);
    }finally{app.stopWorker();}
  }
});

test('a policy refusal does not promote retained playback above unconfirmed native alternatives',async()=>{
  const page='https://video.example/watch',now=Date.now(),sender={url:page,tab:{id:226},frameId:0,documentId:'refusal-alternative'};
  const scope={pageUrl:page,playerPageUrl:page,playerUrl:'blob:https://video.example/player',playerKey:'player-1',generation:1,
    mediaChangedAt:now,playerHasMedia:true,multiplePlayers:false,serviceWorkerPlayback:true,playerFacts:{durationSeconds:61,height:720,kind:'video'}};
  const app=load({'media-source-options':req=>req.candidates[0].url.includes('blocked')?{ok:false,code:'protected'}:checkedSource(61)});
  try{
    for(const url of ['https://cdn.example/allowed.mp4','https://cdn.example/blocked.mp4'])
      await app.onMedia({url,tabId:226,frameId:0,documentId:sender.documentId,method:'GET',statusCode:200,type:'xmlhttprequest',
        timeStamp:now,responseHeaders:responseHeaders({'Content-Type':'video/mp4','Content-Length':'500000'})});
    const result=await app.message({...scope,type:'media-options'},sender);
    assert.equal(result.ok,true,JSON.stringify(result));
    assert.equal(result.data.weakSourceChoices,false);
    assert.equal(result.data.sourceChoices.length,1);
    assert.equal(result.data.sourceChoices[0].requiresConfirmation,true);
  }finally{app.stopWorker();}
});

test('an enrollment arriving during a managed snapshot schedules a trailing refresh',async()=>{
  const app=load({}, {activity:true});
  try {
    await app.recover();
    await app.evaluate('refreshManagedDownloads()');
    app.evaluate(`globalThis.qaRefreshCount=0; globalThis.qaRelease=null;
      refreshManaged=async()=>{if(++qaRefreshCount===1)await new Promise(resolve=>{qaRelease=resolve})};`);
    const first=app.evaluate('refreshManagedDownloads()');
    const second=app.evaluate('refreshManagedDownloads()');
    const third=app.evaluate('refreshManagedDownloads()');
    assert.equal(app.evaluate('qaRefreshCount'),1);
    app.evaluate('qaRelease()');
    await Promise.all([first,second,third]);
    assert.equal(app.evaluate('qaRefreshCount'),2);
  }finally{app.stopWorker();}
});

test('archive HTTP 404 remains a refused probe and does not start an unverified transfer',async()=>{
  const page='https://github.com/owner/project',url=page+'/archive/refs/heads/main.zip';
  const app=load({}, {diagnosticBuild:'handoff-test',earlyFetch:async()=>({status:404,url,headers:new Headers({'Content-Type':'text/plain','Content-Length':'29'})})});
  try {
    const result=await app.message({type:'early-download',url},{...earlySender,url:page});
    assert.equal(result.fallback,true);
    assert.equal(app.sent.some(x=>x.type==='browser-capture'||x.type==='browser-submit'),false);
    assert.equal(app.evaluate('earlyFailures.get('+JSON.stringify(url)+').reason'),'probe-status');
  }finally{app.stopWorker();}
});

test('known archive links use their GET contract without retrying a refused request',async()=>{
  const page='https://github.com/owner/project',url=page+'/archive/refs/heads/main.zip';
  const target='https://codeload.github.com/owner/project/zip/refs/heads/main';
  for(const denied of [false,true]){
    const calls=[];
    const app=load({'browser-capture':started,'browser-transfer':transfer('active')},{
      prefs:{useSignIn:true},signInPermission:true,earlyFetch:async(address,options)=>{
        calls.push([address,options.method,options.credentials,options.redirect]);
        if(options.method!=='GET'||denied)return {status:404,url,headers:new Headers()};
        return {status:200,url:target,redirected:true,headers:new Headers({'Content-Type':'application/zip',
          'Content-Disposition':'attachment; filename="project-main.zip"',ETag:'W/"commit"'})};
      }
    });
    try{
      const result=await app.message({type:'early-download',url},{...earlySender,url:page});
      assert.deepEqual(calls,[[url,'GET','omit','follow']]);
      assert.equal(result.ok,!denied);
      if(denied)assert.equal(app.sent.some(x=>x.type==='browser-capture'||x.type==='browser-submit'),false);
      else {assert.equal(result.state,'active');assert.equal(app.sent[0].items[0].url,target);}
    }finally{app.stopWorker();}
  }
});

test('probe diversity and weak slices cannot displace independently witnessed resources', () => {
  const app=load({});
  try {
    const rank=app.evaluate('rankObservedSources'), now=Date.now();
    const direct=url=>({url,kind:'direct',wholeRepresentation:true,mime:'video/mp4',seen:now});
    const first=direct('https://cdn.test/movie.mp4?sig=one');
    const second=direct('https://cdn.test/movie.mp4?sig=two');
    const range=direct('https://cdn.test/other.mp4');
    range.sliceEvidence=[{url:range.url+'?bytestart=0&byteend=999'}];
    const sample=direct('https://cdn.test/sample.mp4');
    const weak=Array.from({length:8},(_,i)=>({url:'https://cdn.test/other'+i+'.mpd',kind:'dash',typedManifest:true,seen:now}));
    const ranked=rank([range,...weak,first,second,sample],now,new Set([sample.url]),[],new Set([first.url,second.url]));
    assert.deepEqual(Array.from(ranked.slice(0,3),item=>item.url),[first.url,second.url,sample.url]);
    assert.equal(ranked.length,12);
  }finally{app.stopWorker();}
});

test('payload samples rank native candidates but do not authorize automatic selection', async () => {
  const page='https://video.example/watch',now=Date.now(),sender={url:page,tab:{id:227},frameId:0,documentId:'payload-ranking'};
  const actual='https://cdn.example/current.mp4',other='https://cdn.example/neighbor.mp4';
  const hash='a'.repeat(64);
  for(const mode of ['matched','foreign','duplicate','audio-only']){
    const app=load({'media-source-options':req=>{
      const reply=checkedSource(61);
      if(req.candidates[0].url===actual){
        reply.data.playbackVideoSamples=mode==='matched'?[hash]:mode==='foreign'?['b'.repeat(64)]:mode==='duplicate'?[hash,hash]:[];
        reply.data.playbackAudioSamples=mode==='audio-only'?[hash]:[];
      }
      return reply;
    }});
    try{
      for(const url of [other,actual])await app.onMedia({url,tabId:227,frameId:0,documentId:sender.documentId,method:'GET',statusCode:200,type:'xmlhttprequest',
        timeStamp:now,responseHeaders:responseHeaders({'Content-Type':'video/mp4','Content-Length':'500000'})});
      const result=await app.message({type:'media-options',pageUrl:page,playerPageUrl:page,playerUrl:'blob:https://video.example/player',
        playerKey:'player-1',generation:1,mediaChangedAt:now,playerHasMedia:true,multiplePlayers:false,serviceWorkerPlayback:true,
        playerFacts:{durationSeconds:61,height:720,kind:'video'},playerPayloadFingerprints:[hash]},sender);
      assert.equal(result.ok,true,JSON.stringify(result));
      assert.equal(result.data.weakSourceChoices,true);
      assert.ok(result.data.sourceChoices.every(choice=>choice.requiresConfirmation));
      assert.equal(result.data.sourceChoices.filter(choice=>choice.payloadSampleMatch).length,mode==='matched'?1:0,mode);
      if(mode==='matched')assert.equal(app.evaluate('sourceSelections.get('+JSON.stringify(result.data.sourceChoices[0].token)+').url'),actual);
      assert.ok(app.sent.filter(req=>req.type==='media-source-options').every(req=>req.playbackPayloadFingerprints.length===1));
    }finally{app.stopWorker();}
  }
});

test('complete sample coverage stops weak probes but still requires current player evidence at submission',async()=>{
  const page='https://video.example/watch',now=Date.now(),sender={url:page,tab:{id:228},frameId:0,documentId:'payload-guard'};
  const actual='https://cdn.example/actual.mp4',other='https://cdn.example/other.mp4';
  const hashes=['a'.repeat(64),'b'.repeat(64),'c'.repeat(64)];
  const scope={pageUrl:page,playerPageUrl:page,playerUrl:'blob:https://video.example/player',playerKey:'player-1',generation:1,
    mediaChangedAt:now,playerHasMedia:true,multiplePlayers:false,serviceWorkerPlayback:true,playerFacts:{durationSeconds:61,height:720,kind:'video'},playerPayloadFingerprints:hashes};
  for(const mode of ['current','changed-at-choice','changed-at-submit']){
    const app=load({'media-source-options':req=>{
      const reply=checkedSource(61);
      if(req.candidates[0].url===actual){reply.data.playbackVideoSamples=hashes.slice(0,2);reply.data.playbackAudioSamples=hashes.slice(2);}
      return reply;
    },'media-select':{ok:true},'media-selection-status':{ok:false,code:'unavailable'}});
    try{
      for(const url of [actual,other])await app.onMedia({url,tabId:228,frameId:0,documentId:sender.documentId,method:'GET',statusCode:200,type:'xmlhttprequest',
        timeStamp:now,responseHeaders:responseHeaders({'Content-Type':'video/mp4','Content-Length':'500000'})});
      const result=await app.message({...scope,type:'media-options'},sender);
      assert.equal(result.ok,true,JSON.stringify(result));
      assert.equal(app.sent.filter(req=>req.type==='media-source-options').length,1);
      assert.equal(result.data.sourceChoices[0].requiresConfirmation,true);
      const selected=await app.message({...scope,type:'media-source-select',sourceChoice:result.data.sourceChoices[0].token,
        playerPayloadFingerprints:mode==='changed-at-choice'?[]:hashes},sender);
      assert.equal(selected.ok,mode!=='changed-at-choice',mode);
      if(!selected.ok)continue;
      const submit=await app.message({...scope,type:'media-select',mediaSession:selected.data.mediaSession,formatChoice:0,mode:'download',
        playerPayloadFingerprints:mode==='changed-at-submit'?[]:hashes},sender);
      assert.equal(submit.ok,mode==='current',mode);
      assert.equal(app.sent.some(req=>req.type==='media-select'),mode==='current',mode);
    }finally{app.stopWorker();}
  }
});

test('multi-player pages and attached objects admit only anonymously verified current payload matches, not nearby lookalikes',async()=>{
  const page='https://video.example/watch',now=Date.now(),sender={url:page,tab:{id:229},frameId:0,documentId:'multi-payload'};
  const actual='https://cdn.example/actual.mp4',other='https://cdn.example/other.mp4';
  const hashes=['a'.repeat(64),'b'.repeat(64),'c'.repeat(64)];
  for(const mode of ['current','changed','one-sample','wrong-track','no-witness','attached','attached-empty']){
    const app=load({'media-source-options':req=>{
      const reply=checkedSource(61);
      if(req.candidates[0].url===actual){
        reply.data.playbackVideoSamples=mode==='wrong-track'?[]:mode==='one-sample'?hashes.slice(0,1):hashes.slice(0,2);
        reply.data.playbackAudioSamples=mode==='wrong-track'?hashes:hashes.slice(2);
      }
      return reply;
    },'media-select':{ok:true},'media-selection-status':{ok:false,code:'unavailable'}},
      {prefs:{useSignIn:true},signInPermission:true});
    try{
      for(const url of [other,actual])await app.onMedia({url,tabId:229,frameId:0,documentId:sender.documentId,method:'GET',statusCode:200,type:'xmlhttprequest',
        timeStamp:now,responseHeaders:responseHeaders({'Content-Type':'video/mp4','Content-Length':'500000'})});
      const attached=mode.startsWith('attached'), missing=mode==='no-witness'||mode==='attached-empty';
      const scope={pageUrl:page,playerPageUrl:page,playerUrl:attached?'':'blob:https://video.example/player',playerKey:'player-1',generation:1,
        mediaChangedAt:now,playerHasMedia:true,multiplePlayers:!attached,serviceWorkerPlayback:true,
        playerFacts:{durationSeconds:61,height:720,kind:'video'},playerPayloadFingerprints:missing?[]:hashes};
      const result=await app.message({...scope,type:'media-options'},sender);
      const expected=['current','changed','attached'].includes(mode);
      assert.equal(result.ok,expected,mode+': '+JSON.stringify(result));
      assert.ok(app.sent.filter(req=>req.type==='media-source-options').every(req=>!req.authorized&&!req.mediaAuth&&!req.hostCredentials));
      if(missing)assert.equal(app.sent.filter(req=>req.type==='media-source-options').length,0);
      if(!expected)continue;
      assert.equal(result.data.sourceChoices.length,1);
      const choice=result.data.sourceChoices[0];
      assert.equal(choice.requiresConfirmation,true);
      assert.equal(choice.payloadSampleMatch,true);
      assert.equal(app.evaluate('sourceSelections.get('+JSON.stringify(choice.token)+').url'),actual);
      const selected=await app.message({...scope,type:'media-source-select',sourceChoice:choice.token},sender);
      assert.equal(selected.ok,true,mode);
      const submit=await app.message({...scope,type:'media-select',mediaSession:selected.data.mediaSession,formatChoice:0,mode:'download',
        playerPayloadFingerprints:mode==='changed'?[]:hashes},sender);
      assert.equal(submit.ok,mode!=='changed',mode);
      assert.equal(app.sent.filter(req=>req.type==='media-select').length,mode!=='changed'?1:0);
      assert.ok(app.sent.filter(req=>req.type==='media-source-options').every(req=>!req.authorized&&!req.mediaAuth&&!req.hostCredentials));
    }finally{app.stopWorker();}
  }
});

test('ordinary multi-player object discovery prefers anonymous sample matches over nearby lookalikes',async()=>{
  const page='https://video.example/watch',now=Date.now(),sender={url:page,tab:{id:230},frameId:0,documentId:'ordinary-payload'};
  const actual='https://cdn.example/actual.mp4',other='https://cdn.example/other.mp4';
  const hashes=['a'.repeat(64),'b'.repeat(64)];
  for(const mode of ['matched','attached','foreign','one-sample','changed']){
    const app=load({'media-source-options':req=>{
      const reply=checkedSource(61);
      if(mode!=='foreign'&&req.candidates[0].url===actual&&req.playbackPayloadFingerprints?.length===2)
        reply.data.playbackVideoSamples=mode==='one-sample'?hashes.slice(0,1):hashes;
      return reply;
    },'media-select':{ok:true}}, {prefs:{useSignIn:true},signInPermission:true});
    try{
      for(const url of [other,actual])await app.onMedia({url,tabId:230,frameId:0,documentId:sender.documentId,method:'GET',statusCode:200,type:'xmlhttprequest',
        timeStamp:now,responseHeaders:responseHeaders({'Content-Type':'video/mp4','Content-Length':'500000'})});
      const attached=mode==='attached';
      const scope={pageUrl:page,playerPageUrl:page,playerUrl:attached?'':'blob:https://video.example/player',playerKey:'player-1',generation:1,
        mediaChangedAt:now,playerHasMedia:true,multiplePlayers:!attached,playerFacts:{durationSeconds:61,height:720,kind:'video'},playerPayloadFingerprints:hashes};
      const result=await app.message({...scope,type:'media-options'},sender);
      const matched=mode!=='foreign'&&mode!=='one-sample';
      assert.equal(result.ok,matched,JSON.stringify(result));
      assert.ok(app.sent.filter(req=>req.type==='media-source-options').every(req=>!req.authorized&&!req.mediaAuth&&!req.hostCredentials));
      if(!matched)continue;
      assert.equal(result.data.sourceChoices.length,1);
      const choice=result.data.sourceChoices[0];
      assert.equal(choice.payloadSampleMatch,true);
      assert.equal(choice.requiresConfirmation,true);
      assert.equal(app.evaluate('sourceSelections.get('+JSON.stringify(choice.token)+').url'),actual);
      const selected=await app.message({...scope,type:'media-source-select',sourceChoice:choice.token},sender);
      assert.equal(selected.ok,true,mode);
      const submitted=await app.message({...scope,type:'media-select',mediaSession:selected.data.mediaSession,formatChoice:0,mode:'download',
        playerPayloadFingerprints:mode==='changed'?[]:hashes},sender);
      assert.equal(submitted.ok,mode!=='changed',mode);
      assert.equal(app.sent.some(req=>req.type==='media-select'),mode!=='changed',mode);
    }finally{app.stopWorker();}
  }
});

test('named social object playback tries independently matching public bytes before a login-gated page', async()=>{
  const page='https://www.instagram.com/reels/DgYHJYnixZa/', now=Date.now();
  const sender={url:page,tab:{id:232},frameId:0,documentId:'social-sample-preflight'};
  const actual='https://cdn.example/actual.mp4',other='https://cdn.example/other.mp4';
  const hashes=['a'.repeat(64),'b'.repeat(64)];
  for(const mode of ['matched','mismatch','changed','foreign']){
    const app=load({'media-options':{ok:false,code:'sign-in'},'media-source-options':req=>{
      const reply=checkedSource(61);
      if(req.candidates[0].url===actual&&mode!=='mismatch')reply.data.playbackVideoSamples=hashes;
      return reply;
    },'media-select':{ok:true}}, {prefs:{useSignIn:true},signInPermission:true});
    try{
      for(const url of [other,actual])await app.onMedia({url,tabId:232,frameId:0,
        documentId:mode==='foreign'?'previous-document':sender.documentId,method:'GET',statusCode:200,type:'xmlhttprequest',
        timeStamp:now,responseHeaders:responseHeaders({'Content-Type':'video/mp4','Content-Length':'500000'})});
      const scope={pageUrl:page,playerPageUrl:page,playerUrl:'blob:https://www.instagram.com/player',playerKey:'player-1',generation:1,
        mediaChangedAt:now,playerHasMedia:true,multiplePlayers:false,playerFacts:{durationSeconds:61,height:720,kind:'video'},playerPayloadFingerprints:hashes};
      const result=await app.message({...scope,type:'media-options'},sender);
      const matched=mode==='matched'||mode==='changed';
      assert.equal(result.ok,matched,mode+': '+JSON.stringify(result));
      const probes=app.sent.filter(req=>req.type==='media-source-options');
      assert.ok(probes.every(req=>!req.authorized&&!req.mediaAuth&&!req.hostCredentials));
      if(mode==='foreign')assert.equal(probes.length,0);
      assert.equal(app.sent.some(req=>req.type==='media-options'),!matched,mode);
      if(!matched)continue;
      assert.equal(result.data.sourceChoices.length,1);
      const choice=result.data.sourceChoices[0];
      assert.equal(choice.payloadSampleMatch,true);
      assert.equal(choice.requiresConfirmation,true);
      const selected=await app.message({...scope,type:'media-source-select',sourceChoice:choice.token},sender);
      assert.equal(selected.ok,true,JSON.stringify(selected));
      const submitted=await app.message({...scope,type:'media-select',mediaSession:selected.data.mediaSession,formatChoice:0,mode:'download',
        playerPayloadFingerprints:mode==='changed'?[]:hashes},sender);
      assert.equal(submitted.ok,mode!=='changed',mode);
    }finally{app.stopWorker();}
  }
});

test('ordinary observed source verification carries playback sample evidence through explicit selection',async()=>{
  const page='https://www.facebook.com/reel/4558256667773386', now=Date.now(),sender={url:page,tab:{id:233},frameId:0,documentId:'ordinary-observed-samples'};
  const actual='https://cdn.example/current.mp4',other='https://cdn.example/neighbor.mp4';
  const hashes=['a'.repeat(64),'b'.repeat(64)];
  const digest=async value=>Buffer.from(await webcrypto.subtle.digest('SHA-256',new TextEncoder().encode(value))).toString('hex');
  const witnesses=await Promise.all([actual,other].map(digest));
  for(const changed of [false,true]){
    const app=load({'media-source-options':req=>{
      const reply=checkedSource(61);
      if(req.candidates[0].url===actual&&req.playbackPayloadFingerprints?.length===2)reply.data.playbackVideoSamples=hashes;
      return reply;
    },'media-select':{ok:true}});
    try{
      for(const url of [other,actual])await app.onMedia({url,tabId:233,frameId:0,documentId:sender.documentId,
        method:'GET',statusCode:200,type:'xmlhttprequest',timeStamp:now,responseHeaders:responseHeaders({'Content-Type':'video/mp4','Content-Length':'500000'})});
      const scope={pageUrl:page,playerPageUrl:page,playerUrl:'blob:https://www.facebook.com/player',playerKey:'player-1',generation:1,
        mediaChangedAt:now,playerHasMedia:true,multiplePlayers:true,playerFacts:{durationSeconds:61,height:720,kind:'video'},
        playerResourceFingerprints:witnesses,playerPayloadFingerprints:hashes};
      const result=await app.message({...scope,type:'media-options'},sender);
      assert.equal(result.ok,true,JSON.stringify(result));
      assert.equal(result.data.sourceChoices.length,1);
      const choice=result.data.sourceChoices[0];
      assert.equal(choice.payloadSampleMatch,true);
      assert.equal(choice.requiresConfirmation,true);
      assert.equal(app.evaluate('sourceSelections.get('+JSON.stringify(choice.token)+').url'),actual);
      const selected=await app.message({...scope,type:'media-source-select',sourceChoice:choice.token},sender);
      assert.equal(selected.ok,true,JSON.stringify(selected));
      const submitted=await app.message({...scope,type:'media-select',mediaSession:selected.data.mediaSession,formatChoice:0,mode:'download',
        playerPayloadFingerprints:changed?[]:hashes},sender);
      assert.equal(submitted.ok,!changed);
    }finally{app.stopWorker();}
  }
});

test('sample-only Meta verification groups same-asset ranges without authenticating neighbors', async()=>{
  const page='https://www.instagram.com/reel/FixtureCode/', now=Date.now();
  const sender={url:page,tab:{id:234},frameId:0,documentId:'sample-group'};
  const id=Buffer.from('{"xpv_asset_id":"1234567890123456789"}').toString('base64url');
  const first='https://video.fbcdn.net/video.mp4?efg='+id, second='https://video.fbcdn.net/audio.mp4?efg='+id;
  const hashes=['a'.repeat(64),'b'.repeat(64)];
  const app=load({'media-options':{ok:false,code:'sign-in'},'media-range-options':{ok:false,code:'no-media'},
    'media-group-options':req=>{const reply=checkedSource(61);reply.data.playbackVideoSamples=hashes;return reply;}}, {prefs:{useSignIn:true},signInPermission:true});
  try {
    for(const url of [first,second])await app.onMedia({url:url+'&bytestart=0&byteend=199999',tabId:234,frameId:0,documentId:sender.documentId,method:'GET',statusCode:200,type:'xmlhttprequest',
      timeStamp:now,responseHeaders:responseHeaders({'Content-Type':'video/mp4','Content-Length':'200000'})});
    const result=await app.message({type:'media-options',pageUrl:page,playerPageUrl:page,playerUrl:'blob:https://www.instagram.com/player',playerKey:'player-1',generation:1,
      mediaChangedAt:now,playerHasMedia:true,multiplePlayers:true,playerFacts:{durationSeconds:61,height:720,kind:'video'},playerPayloadFingerprints:hashes},sender);
    const groups=app.sent.filter(req=>req.type==='media-group-options');
    assert.equal(groups.length,1);
    assert.deepEqual(Array.from(groups[0].candidates,c=>c.url).sort(),[first,second].sort());
    assert.ok(!groups[0].authorized&&!groups[0].mediaAuth&&!groups[0].hostCredentials);
    assert.equal(result.ok,true,JSON.stringify(result));
    assert.equal(result.data.sourceChoices[0].payloadSampleMatch,true);
    assert.equal(result.data.sourceChoices[0].requiresConfirmation,true);
  } finally {app.stopWorker();}
});

test('picker detach cancels orphaned page discovery without disrupting a shared subscriber', async () => {
  let finishPage;
  const app = load({
    'media-options': () => new Promise(resolve => { finishPage = resolve; }),
    'media-discovery-cancel': () => { finishPage?.({ ok: false, code: 'cancelled' }); return { ok: true }; }
  });
  try {
    const base = videoOptionsMessage(videoPage, { playerKey: 'player-1', generation: 3 });
    const prefetch = app.message({ ...base, prefetch: true }, videoSender);
    await waitFor(() => !!finishPage);
    const picker = app.message({ ...base, attempt: '11111111-1111-4111-8111-111111111111' }, videoSender);
    await new Promise(resolve => setImmediate(resolve));
    assert.equal(app.sent.filter(m => m.type === 'media-options').length, 1);

    const detached = await app.message({
      type: 'media-discovery-detach', attempt: '11111111-1111-4111-8111-111111111111',
      playerKey: 'player-1', generation: 3
    }, videoSender);
    assert.equal(detached.ok, true);
    assert.equal(detached.detached, 1);
    assert.equal((await picker).code, 'cancelled');
    assert.equal(app.sent.filter(m => m.type === 'media-discovery-cancel').length, 0);

    const detachedPrefetch = await app.message({ type: 'media-discovery-detach', prefetchOnly: true }, videoSender);
    assert.equal(detachedPrefetch.detached, 1);
    assert.equal((await prefetch).code, 'cancelled');
    await waitFor(() => app.sent.some(m => m.type === 'media-discovery-cancel'));
    const cancels = app.sent.filter(m => m.type === 'media-discovery-cancel');
    assert.equal(cancels.length, 1);
    assert.equal(cancels[0].operationId, app.sent.find(m => m.type === 'media-options').id);
  } finally { app.stopWorker(); }
});

test('hedged observed-source probes carry speculativeMedia and recover explicitly if page fails under session pressure', async () => {
  let finishPage;
  const app = load({
    'media-options': () => new Promise(resolve => { finishPage = resolve; }),
    'media-source-options': req => req.speculativeMedia
      ? { ok: false, code: 'session-pressure', message: 'All format sessions are in use.' }
      : { ok: true, data: { mediaSession: 'cc'.repeat(16), choices: [{ index: 0, label: '720p' }] } }
  });
  try {
    const result = singleVideoPlayer(app, 'https://www.dailymotion.com/video/x123abc')(4);
    await waitFor(() => app.sent.some(m => m.type === 'media-source-options'));
    assert.equal(app.sent.find(m => m.type === 'media-source-options').speculativeMedia, true);
    finishPage({ ok: false, code: 'no-media', message: 'No formats on page.' });
    const resolved = await result;
    assert.equal(resolved.reply.ok, true, JSON.stringify(resolved.reply));
    const probes = app.sent.filter(m => m.type === 'media-source-options');
    assert.equal(probes.length, 2);
    assert.equal(probes[0].speculativeMedia, true);
    assert.equal(probes[1].speculativeMedia, undefined);
  } finally { app.stopWorker(); }
});
test('right-clicking HTTP audio or video tries frame picker first before falling back to direct submit', async () => {
  const pickerApp = load({}, { playerPicker: true });
  try {
    const tab = { id: 12, url: 'https://video.example/watch' };
    await pickerApp.onContextClicked({
      menuItemId: 'vesper-download', mediaType: 'video',
      srcUrl: 'https://cdn.example/stream.mp4', pageUrl: tab.url, frameUrl: tab.url, frameId: 0
    }, tab);
    assert.equal(pickerApp.tabMessages[0].message.type, 'vesper-open-picker');
    assert.equal(pickerApp.sent.length, 0);
  } finally { pickerApp.stopWorker(); }
});

test('playback-copy-gate enforces pause, private mode, and never-capture host policy', async () => {
  const page = 'https://video.example/watch';
  const sender = { tab: { id: 31, url: page }, url: page, frameId: 0, documentId: 'copy-gate-doc' };
  const app = load({ hello: { ok: true, data: { siteRules: { neverCaptureHosts: ['blocked.example'] } } } });
  try {
    const allowed = await app.message({ type: 'playback-copy-gate', pageUrl: page, playerPageUrl: page }, sender);
    assert.equal(allowed.ok, true);

    const incognito = await app.message({ type: 'playback-copy-gate', pageUrl: page, playerPageUrl: page },
      { ...sender, tab: { ...sender.tab, incognito: true } });
    assert.equal(incognito.ok, false);
    assert.equal(incognito.code, 'blocked');

    const blockedPage = 'https://blocked.example/watch';
    const blocked = await app.message({ type: 'playback-copy-gate', pageUrl: blockedPage, playerPageUrl: blockedPage },
      { ...sender, tab: { id: 32, url: blockedPage }, url: blockedPage });
    assert.equal(blocked.ok, false);
    assert.equal(blocked.code, 'blocked');

    await app.evaluate('chrome.storage.local.set({ vesperPaused: true })');
    const paused = await app.message({ type: 'playback-copy-gate', pageUrl: page, playerPageUrl: page }, sender);
    assert.equal(paused.ok, false);
    assert.equal(paused.code, 'paused');
  } finally { app.stopWorker(); }
});
test('generated-policy-pending diagnostic is accepted when emitted after preferences settle', async () => {
  const page = 'https://app.example/export';
  const sender = { tab: { id: 44, url: page }, url: page, frameId: 0, documentId: 'gen-exit-doc' };
  const app = load({ 'browser-diagnostics': { ok: true } }, { diagnosticBuild: 'generated-test' });
  try {
    const res = await app.message({
      type: 'diagnostic-failure', category: 'generated-fallback', code: 'generated-policy-pending',
      facts: { stage: 'generated-copy', reason: 'preferences-pending', mime: 'image/png', bytes: 1024 }
    }, sender);
    assert.equal(res.ok, true);
    assert.equal(res.data.kind, 'handoff');
    assert.equal(res.data.code, 'generated-policy-pending');
    assert.equal(res.data.facts.reason, 'preferences-pending');
    assert.equal(res.data.facts.mime, 'image/png');
  } finally { app.stopWorker(); }
});

test('late-capture capacity wake drains a queued third download when an active slot finishes', async () => {
  const startTime = new Date().toISOString(); const d1 = { ...activeDownload(), startTime, id: 71, url: 'https://cdn.example/one.zip', finalUrl: 'https://cdn.example/one.zip' };
  const d2 = { ...activeDownload(), startTime, id: 72, url: 'https://cdn.example/two.zip', finalUrl: 'https://cdn.example/two.zip' };
  const d3 = { ...activeDownload(), startTime, id: 73, url: 'https://cdn.example/three.zip', finalUrl: 'https://cdn.example/three.zip' };
  let finishFirst;
  const app = load({
    'browser-capture': req => {
      if (req.items[0].url === d1.url) return new Promise(resolve => { finishFirst = resolve; });
      if (req.items[0].url === d2.url) return new Promise(() => {});
      return started(req);
    },
    'browser-transfer': transfer('active')
  }, { downloadHistory: [d1, d2, d3] });
  try {
    for (const d of [d1, d2, d3]) await observe(app, d, { requestId: 'req-' + d.id });
    const p1 = app.onCreated(d1);
    const p2 = app.onCreated(d2);
    await waitFor(() => app.sent.filter(m => m.type === 'browser-capture').length === 2);
    await app.onCreated(d3);
    await waitFor(() => !!finishFirst);
    assert.equal(app.sent.filter(m => m.type === 'browser-capture').length, 2);
    assert.equal(app.evaluate('lateWakeQueue.size'), 1);

    finishFirst({ ok: true, results: [{ status: 'staged', transferReady: false, transferReason: 'slow' }] });
    await waitFor(() => app.sent.some(m => m.type === 'browser-capture' && m.items[0].url === d3.url));
    assert.equal(app.evaluate('lateWakeQueue.size'), 0);
    await p1;
  } finally { app.stopWorker(); }
});

test('crash before pause commit preserves concurrent user pause without resuming Chrome', async () => {
  for (const pauseAttempted of [false, true]) {
    const file = { ...activeDownload(), id: 88, paused: true, bytesReceived: 1024 };
    const app = load({ 'browser-transfer': transfer('failed') }, { diagnosticBuild: 'pause-test',
      download: file,
      localData: {
        browserDownloads: {
          [file.id]: {
            startTime: file.startTime, transferId: 'late-pause-prov', stage: 'late-parking',
            resumeChrome: false, ...(pauseAttempted ? { pauseAttempted: true } : {})
          }
        }
      }
    });
    try {
      await app.recover();
      assert.deepEqual(app.actions, ['native']);
      assert.equal(file.paused, true);
      assert.equal(Object.keys(app.localData.browserDownloads || {}).length, 0);
      if (pauseAttempted) {
        const log = app.localData.vesperFailureLog || [];
        assert.ok(log.some(entry => entry.kind === 'handoff' && entry.code === 'late-pause-uncertain'));
      }
    } finally { app.stopWorker(); }
  }
});

test('catalogue source token cannot be exchanged after a same-generation playback reset', async()=>{
  let current=true;
  const {app,scope,sender,add}=parentFixture({
    'media-source-options':()=>parentReply(),
    'media-select':{ok:true}
  },()=>current);
  try{
    await add('https://catalog.example/stream.mpd','dash');
    const options=await app.message({...scope,type:'media-options'},sender);
    assert.equal(options.ok,true,JSON.stringify(options));
    const choice=options.data.sourceChoices[0];
    current=false;
    const selected=await app.message({...scope,type:'media-source-select',sourceChoice:choice.token},sender);
    assert.equal(selected.code,'expired-selection');
    assert.equal(app.sent.filter(r=>r.type==='media-select').length,0);
  }finally{app.stopWorker();}
});

test('catalogue submission rechecks live playback and reconciles only an existing receipt after reset',async()=>{
  let current=true;
  const accepted=new Set();
  const {app,scope,sender,add}=parentFixture({
    'media-source-options':()=>parentReply(),
    'media-select':r=>{accepted.add(r.id);return {ok:true};},
    'media-selection-status':r=>({ok:accepted.has(r.id)})
  },()=>current);
  try{
    await add('https://catalog.example/stream.mpd','dash');
    const options=await app.message({...scope,type:'media-options'},sender);
    assert.equal(options.ok,true,JSON.stringify(options));
    const selection=await app.message({...scope,type:'media-source-select',sourceChoice:options.data.sourceChoices[0].token},sender);
    assert.equal(selection.ok,true,JSON.stringify(selection));
    const submit={...scope,type:'media-select',mediaSession:selection.data.mediaSession,formatChoice:0,mode:'download'};
    assert.equal((await app.message(submit,sender)).ok,true,'live request can submit');
    current=false;
    assert.equal((await app.message(submit,sender)).ok,true,'existing receipt survives reset');
    const refused=await app.message({...submit,mode:'queue'},sender);
    assert.equal(refused.code,'expired-selection','a different job cannot be submitted after reset');
    assert.equal(app.sent.filter(r=>r.type==='media-select').length,1);
    assert.equal(app.sent.filter(r=>r.type==='media-selection-status').length,2);
  }finally{app.stopWorker();}
});

test('late catalogue discovery cannot issue a token after playback changes during native verification',async()=>{
  let current=true,finish;
  const {app,scope,sender,add}=parentFixture({
    'media-source-options':()=>new Promise(resolve=>{finish=resolve;})
  },()=>current);
  try{
    await add('https://catalog.example/stream.mpd','dash');
    const pending=app.message({...scope,type:'media-options'},sender);
    await waitFor(()=>!!finish);
    current=false;finish(parentReply());
    const reply=await pending;
    assert.ok(!reply.ok&&!reply.data?.sourceChoices?.length,JSON.stringify(reply));
    assert.equal(app.sent.filter(r=>r.type==='media-select').length,0);
  }finally{app.stopWorker();}
});


test('verified parent choice survives worker restart with scoped redacted state and remains single-use',async()=>{
  const replies={'media-source-options':()=>parentReply(),'media-select':{ok:true}};
  const {app,scope,sender,add}=parentFixture(replies);
  let restarted;
  try{
    const parent='https://catalog.example/private-path/stream.mpd?signature=fixture-secret';
    await add(parent,'dash');
    scope.title='fixture private title';
    const options=await app.message({...scope,type:'media-options'},sender);
    assert.equal(options.ok,true,JSON.stringify(options));
    const token=options.data.sourceChoices[0].token;
    const leases=app.sessionData.vesperSourceLeases;
    assert.ok(Array.isArray(leases)&&leases.length===1,'publish a bounded session lease');
    assert.doesNotMatch(JSON.stringify(leases),/fixture-secret|private-path|fixture private title|blob:https|new-player\.example/);
    app.stopWorker();
    restarted=load(replies,{sessionData:app.sessionData,currentProbe:()=>true,uuidSeed:1000});
    const exchange={...scope,type:'media-source-select',sourceChoice:token};
    const selected=await restarted.message(exchange,sender);
    assert.equal(selected.ok,true,JSON.stringify(selected));
    assert.equal(restarted.sent.filter(r=>r.type==='media-source-options').length,0,'reuse already verified native session');
    assert.equal((await restarted.message(exchange,sender)).code,'expired-selection','capability is single-use');
    assert.equal(restarted.sessionData.vesperSourceLeases.length,0);
  }finally{app.stopWorker();restarted?.stopWorker();}
});

test('restored parent choice refuses a different document and refuses a reset with shared evidence',async()=>{
  for(const wrongDocument of [true,false]){
    const replies={'media-source-options':()=>parentReply()};
    const {app,scope,sender,add}=parentFixture(replies);
    let restarted;
    try{
      await add('https://catalog.example/stream.mpd','dash');
      const options=await app.message({...scope,type:'media-options'},sender);
      assert.equal(options.ok,true,JSON.stringify(options));
      app.stopWorker();
      restarted=load(replies,{sessionData:app.sessionData,currentProbe:()=>false,uuidSeed:1000});
      const exchange={...scope,type:'media-source-select',sourceChoice:options.data.sourceChoices[0].token};
      const selected=await restarted.message(exchange,wrongDocument?{...sender,documentId:'different-document'}:sender);
      assert.equal(selected.code,'expired-selection');
      assert.equal(restarted.sent.filter(r=>r.type==='media-source-options'||r.type==='media-select').length,0);
    }finally{app.stopWorker();restarted?.stopWorker();}
  }
});


test('generation revocation survives worker restart and cannot be rolled back by an old beacon',async()=>{
  const replies={'media-source-options':()=>parentReply()};
  const {app,scope,sender,add}=parentFixture(replies);
  let restarted;
  try{
    await add('https://catalog.example/stream.mpd','dash');
    const options=await app.message({...scope,type:'media-options'},sender);
    assert.equal(options.ok,true,JSON.stringify(options));
    const token=options.data.sourceChoices[0].token;
    assert.equal((await app.message({type:'media-generation-revoke',playerKey:scope.playerKey,generation:scope.generation},sender)).ok,true);
    assert.equal((await app.message({type:'media-generation-revoke',playerKey:scope.playerKey,generation:scope.generation-1},sender)).ok,true);
    app.stopWorker();
    restarted=load(replies,{sessionData:app.sessionData,currentProbe:()=>true,uuidSeed:1000});
    assert.equal((await restarted.message({...scope,type:'media-source-select',sourceChoice:token},sender)).code,'expired-selection');
    assert.equal((await restarted.message({...scope,type:'media-options'},sender)).code,'expired-selection');
    assert.equal(restarted.sent.filter(r=>r.type==='media-source-options'||r.type==='media-select').length,0);
  }finally{app.stopWorker();restarted?.stopWorker();}
});

test('revoked generation cannot submit a new native job but can reconcile an accepted receipt',async()=>{
  const accepted=new Set();
  const {app,scope,sender,add}=parentFixture({
    'media-source-options':()=>parentReply(),
    'media-select':r=>{accepted.add(r.id);return {ok:true};},
    'media-selection-status':r=>({ok:accepted.has(r.id)})
  });
  try{
    await add('https://catalog.example/stream.mpd','dash');
    const opts=await app.message({...scope,type:'media-options'},sender);
    const selected=await app.message({...scope,type:'media-source-select',sourceChoice:opts.data.sourceChoices[0].token},sender);
    assert.equal(selected.ok,true,JSON.stringify(selected));
    const submit={...scope,type:'media-select',mediaSession:selected.data.mediaSession,formatChoice:0,mode:'download'};
    assert.equal((await app.message(submit,sender)).ok,true);
    assert.equal((await app.message({type:'media-generation-revoke',playerKey:scope.playerKey,generation:scope.generation},sender)).ok,true);
    assert.equal((await app.message(submit,sender)).ok,true);
    assert.equal((await app.message({...submit,mode:'queue'},sender)).code,'expired-selection');
    assert.equal(app.sent.filter(r=>r.type==='media-select').length,1);
  }finally{app.stopWorker();}
});

test('generation revocation is scoped to the exact document and player and permits the next generation',async()=>{
  const {app,scope,sender,add}=parentFixture({'media-source-options':()=>parentReply()});
  try{
    await add('https://catalog.example/stream.mpd','dash');
    assert.equal((await app.message({type:'media-generation-revoke',playerKey:scope.playerKey,generation:scope.generation},{...sender,documentId:'other-document'})).ok,true);
    assert.equal((await app.message({type:'media-generation-revoke',playerKey:'player-7',generation:99},sender)).ok,true);
    assert.equal((await app.message({...scope,type:'media-options'},sender)).ok,true);
    assert.equal((await app.message({type:'media-generation-revoke',playerKey:scope.playerKey,generation:scope.generation},sender)).ok,true);
    assert.equal((await app.message({...scope,type:'media-options'},sender)).code,'expired-selection');
    const fresh=await app.message({...scope,type:'media-options',generation:scope.generation+1,attempt:'abcd1234-0000-0000-0000-123456789013'},sender);
    assert.ok(fresh.ok||fresh.code==='rate-limited',JSON.stringify(fresh));
  }finally{app.stopWorker();}
});


test('generation fence aborts delayed parent discovery even while the old live witness answers true',async()=>{
  let finish;
  const {app,scope,sender,add}=parentFixture({'media-source-options':()=>new Promise(resolve=>{finish=resolve;})});
  try{
    await add('https://catalog.example/stream.mpd','dash');
    const pending=app.message({...scope,type:'media-options'},sender);
    await waitFor(()=>!!finish);
    assert.equal((await app.message({type:'media-generation-revoke',playerKey:scope.playerKey,generation:scope.generation},sender)).ok,true);
    finish(parentReply());
    const reply=await pending;
    assert.ok(!reply.ok&&!reply.data?.sourceChoices?.length,JSON.stringify(reply));
    assert.equal(app.sent.filter(r=>r.type==='media-select').length,0);
  }finally{app.stopWorker();}
});

test('newer player generation is not blocked by an older revocation and establishes a monotone floor',async()=>{
  const {app,scope,sender,add}=parentFixture({'media-source-options':()=>parentReply()});
  try{
    await add('https://catalog.example/stream.mpd','dash');
    assert.equal((await app.message({type:'media-generation-revoke',playerKey:scope.playerKey,generation:scope.generation-1},sender)).ok,true);
    const opts=await app.message({...scope,type:'media-options'},sender);
    assert.equal(opts.ok,true,JSON.stringify(opts));
    const stale=await app.message({...scope,type:'media-options',generation:scope.generation-1},sender);
    assert.equal(stale.code,'expired-selection');
  }finally{app.stopWorker();}
});

test('duplicate generation beacons wait for durable storage and failed writes are retried',async()=>{
  const sessionData={}, app=load({}, {sessionData});
  const sender={url:'https://video.example/watch',tab:{id:9},frameId:0,documentId:'doc'};
  const revoke={type:'media-generation-revoke',playerKey:'player-1',generation:7};
  try{
    app.evaluate(`globalThis.originalFenceSet=chrome.storage.session.set;
      globalThis.fenceGate=null;
      chrome.storage.session.set=async v=>{
        if(v.vesperGenerationFences)await new Promise((resolve,reject)=>{globalThis.fenceGate={resolve,reject}});
        return originalFenceSet(v);
      };`);
    const first=app.message(revoke,sender);
    await waitFor(()=>app.evaluate('!!fenceGate'));
    let duplicateResolved=false;
    const duplicate=app.message(revoke,sender).then(r=>{duplicateResolved=true;return r});
    await new Promise(resolve=>setTimeout(resolve,20));
    assert.equal(duplicateResolved,false);
    app.evaluate('fenceGate.reject(new Error("simulated persistence failure"))');
    assert.equal((await first).ok,false);
    assert.equal((await duplicate).ok,false);
    app.evaluate('chrome.storage.session.set=originalFenceSet');
    assert.equal((await app.message(revoke,sender)).ok,true);
    assert.equal(sessionData.vesperGenerationFences[0][1].through,7);
    const restarted=load({}, {sessionData});
    try{
      assert.equal((await restarted.message({...revoke,type:'media-options'},sender)).code,'expired-selection');
    }finally{restarted.stopWorker();}
  }finally{app.stopWorker();}
});

test('revoked browser fallback cannot start a new download but can reconcile an already-started one',async()=>{
  for(const startedFirst of [false,true]){
    const sessionData={},downloadHistory=[];
    const app=load({'media-options':{ok:false,code:'no-media'}},{sessionData,downloadHistory,localData:{vesperPaused:true}});
    const current='https://www.youtube.com/shorts/bbbbbbbbbbb',playerUrl='https://video.example/current.mp4';
    const sender={url:current,tab:{id:9},frameId:0,documentId:'current'};
    const scope={pageUrl:current,playerPageUrl:current,playerUrl,playerKey:'player-1',generation:2,mediaChangedAt:Date.now()-1};
    let restarted;
    try{
      await app.onMedia({url:playerUrl,documentId:'current',frameId:0,tabId:9,method:'GET',statusCode:200,type:'media',timeStamp:Date.now(),responseHeaders:[{name:'Content-Type',value:'video/mp4'}]});
      const formats=await app.message({...scope,type:'media-options'},sender);
      assert.ok(formats.ok&&formats.data.browserChoice,JSON.stringify(formats));
      const select={...scope,type:'browser-media-select',browserChoice:formats.data.browserChoice};
      if(startedFirst){
        const both=await Promise.all([app.message(select,sender),app.message(select,sender)]);
        assert.ok(both.every(r=>r.ok));
      }
      assert.equal((await app.message({...scope,type:'media-generation-revoke'},sender)).ok,true);
      app.stopWorker();
      restarted=load({}, {sessionData,downloadHistory,localData:{vesperPaused:true}});
      const selected=await restarted.message(select,sender);
      assert.equal(selected.ok,startedFirst);
      if(!startedFirst)assert.equal(selected.code,'expired-selection');
      assert.equal(app.actions.filter(a=>a==='chrome-start').length,startedFirst?1:0);
      assert.equal(restarted.actions.filter(a=>a==='chrome-start').length,0);
    }finally{app.stopWorker();restarted?.stopWorker();}
  }
});
