#!/usr/bin/env node
// Replays the ordinary-download corpus through the extension's real takeover code.
//
//   node scripts/replay-interception-corpus.mjs [--extension=<dir>] [--json=<file>]
//
// What is real: the HTTP responses (tests/fixture-server), and the extension scripts, loaded unmodified.
// What is modeled: Chrome's download item (its byte counts follow the scenario) and the desktop app's answer,
// which makes a headers-only request and approximates the desktop's proof and receipt handling.
// The replay measures modeled ownership. It does not verify browser behavior or file integrity.
import { readFileSync, writeFileSync } from 'node:fs';
import http from 'node:http';
import { resolve, sep } from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';
import vm from 'node:vm';
import { webcrypto } from 'node:crypto';
import { createFixtureServer } from '../tests/fixture-server/server.mjs';
import { assessHandoff } from './interception/ownership-oracle.mjs';

const root = new URL('../', import.meta.url);
const option = name => process.argv.find(arg => arg.startsWith(`--${name}=`))?.slice(name.length + 3);
const extensionDir = option('extension') ? pathToFileURL(resolve(option('extension')) + sep) : new URL('extension/', root);
const corpus = JSON.parse(readFileSync(new URL('tests/corpus/interception-corpus.json', root), 'utf8'));
const sleep = ms => new Promise(resolve => setTimeout(resolve, ms));

// One request, headers only: the body is never read.
function headers(url, { method = 'GET', cookie } = {}) {
  return new Promise((resolve, reject) => {
    const request = http.request(url, { method, headers: { ...(cookie ? { Cookie: cookie } : {}), ...(method === 'POST' ? { 'Content-Length': 7 } : {}) } },
      response => {
        const list = [];
        for (let index = 0; index < response.rawHeaders.length; index += 2)
          list.push({ name: response.rawHeaders[index], value: response.rawHeaders[index + 1] });
        response.destroy();
        resolve({ status: response.statusCode, list, get: name => response.headers[name] });
      });
    request.on('error', reject);
    request.end(method === 'POST' ? 'order=1' : undefined);
  });
}

function storageArea() {
  const data = {};
  const pick = keys => keys == null ? data : typeof keys === 'string' ? { [keys]: data[keys] }
    : Array.isArray(keys) ? Object.fromEntries(keys.map(key => [key, data[key]]))
      : Object.fromEntries(Object.keys(keys).map(key => [key, key in data ? data[key] : keys[key]]));
  return { data, get: async keys => structuredClone(pick(keys)),
    set: async values => { Object.assign(data, structuredClone(values)); },
    remove: async keys => { for (const key of [].concat(keys)) delete data[key]; } };
}

// Everything the scripts touch but this replay does not model answers "nothing".
function permissive(path, hooks) {
  return new Proxy(function () {}, {
    get(_, key) {
      if (key === 'then' || typeof key === 'symbol') return undefined;
      const name = `${path}.${key}`;
      return name in hooks ? hooks[name] : permissive(name, hooks);
    },
    apply: () => Promise.resolve(undefined)
  });
}

function loadExtension(item, native, fault, rangeResumable, clock) {
  const listeners = { created: [], changed: [], headers: [], redirect: [], alarm: [] };
  const on = list => ({ addListener: listener => list.push(listener) });
  const actions = [], cancellations = [];
  const local = storageArea(), session = storageArea(), sync = storageArea();
  const chrome = permissive('chrome', {
    'chrome.runtime.id': 'vesper-replay',
    'chrome.storage.local': local, 'chrome.storage.session': session, 'chrome.storage.sync': sync,
    'chrome.downloads.onCreated': on(listeners.created), 'chrome.downloads.onChanged': on(listeners.changed),
    'chrome.webRequest.onHeadersReceived': on(listeners.headers), 'chrome.webRequest.onBeforeRedirect': on(listeners.redirect),
    'chrome.alarms.onAlarm': on(listeners.alarm),
    'chrome.downloads.search': async ({ id } = {}) => id === undefined || id === item.id ? [{ ...item }] : [],
    'chrome.downloads.pause': async id => {
      actions.push('pause');
      // The real Chrome zero-byte fixture can resume a paused transfer even
      // with an origin that does not serve ranges.
      if (id === item.id) Object.assign(item, { paused: true, canResume: item.bytesReceived === 0 || rangeResumable });
    },
    'chrome.downloads.resume': async id => {
      actions.push('resume');
      if (id === item.id) Object.assign(item, { paused: false, canResume: false });
    },
    'chrome.downloads.cancel': async id => {
      actions.push('cancel');
      const receipt = native.snapshot();
      const transferId = local.data.browserDownloads?.[id]?.transferId;
      cancellations.push({ id, startTime: id === item.id ? item.startTime : undefined, transferId,
        nativeState: receipt.transferId === transferId ? receipt.state : undefined, accepted: receipt.accepted });
      if (id !== item.id || fault === 'cancel-noop') return;
      Object.assign(item, { state: 'interrupted', paused: false, canResume: false, error: 'USER_CANCELED' });
    },
    'chrome.downloads.erase': async () => { actions.push('erase'); }
  });
  const context = { chrome, URL, URLSearchParams, TextEncoder, TextDecoder, Uint8Array, crypto: webcrypto, structuredClone,
    Date: clock?.Date || Date, navigator: { userAgent: 'Mozilla/5.0 (replay) Chrome/140.0.0.0' }, setTimeout, clearTimeout, setInterval, clearInterval, console };
  vm.createContext(context);
  context.self = context;
  context.importScripts = (...files) => {
    for (const file of files) vm.runInContext(readFileSync(new URL(file, extensionDir), 'utf8'), context, { filename: file });
  };
  vm.runInContext(readFileSync(new URL('background.js', extensionDir), 'utf8'), context, { filename: 'background.js' });
  context.__native = native;
  vm.runInContext('nativeRequest = message => Promise.resolve(globalThis.__native(message));', context);
  const each = (list, ...args) => Promise.all(list.map(listener => listener(...args)));
  return { actions, cancellations, local: local.data, session: session.data,
    headers: details => each(listeners.headers, details), redirect: details => each(listeners.redirect, details),
    created: details => each(listeners.created, details) };
}

// The desktop app, modeled: one real request, judged by the rule in JobRunner.CheckBrowserResponse.
function nativeModel(item, scenario, length, counters, fault, clock) {
  let transferId = null, state = 'failed', accepted = false;
  const request = async message => {
    if (message.type === 'hello' || message.type === 'capture-preflight') {

      return { ok: true, data: { ready: true, siteRules: { neverCaptureHosts: [] }, proofs: ['etag', 'last-modified'] } };
    }
    if (message.type === 'browser-capture' || message.type === 'browser-submit') {
      counters.secondRequests++;
      const proof = message.browserProof || {};
      const answer = await headers(message.items[0].url, { cookie: message.items[0].cookie });
      // Charge the actual browser-capture request, not the unused preflight.
      // The fixed corpus keeps its original progress snapshots. The timing
      // fixtures derive received bytes from elapsed virtual transfer time.
      if (clock) {
        const elapsed = scenario.stageMs;
        clock.advance(elapsed);
        if (!item.paused && item.state === 'in_progress')
          item.bytesReceived = Math.min(length, item.bytesReceived + Math.floor(scenario.bytesPerSecond * elapsed / 1000));
      } else if (!item.paused && item.state === 'in_progress') {
        item.bytesReceived = Math.max(item.bytesReceived, Math.floor(length * scenario.duringProof));
      }
      counters.bytesAtStage = item.bytesReceived;
      const refusal = { 401: 'auth', 403: 'forbidden', 404: 'expired', 410: 'expired' }[answer.status]
        || (![200, 206].includes(answer.status) ? 'unavailable' : null);
      const etag = answer.get('etag');
      const sameValidator = proof.basis === 'last-modified'
        ? !etag && answer.get('last-modified') === proof.lastModified
          && Date.parse(answer.get('date')) - Date.parse(proof.lastModified) >= 60_000
        : !!proof.etag && etag === proof.etag;
      const encoding = answer.get('content-encoding');
      const same = sameValidator && (!encoding || encoding.toLowerCase() === 'identity')
        && (proof.length === undefined || Number(answer.get('content-length')) === proof.length)
        && (!proof.contentType || (answer.get('content-type') || '').split(';')[0] === proof.contentType);
      if (!refusal && same) { transferId = message.id; state = 'staged'; }
      return { ok: true, results: [{ status: 'started', transferReady: state === 'staged',
        transferReason: state === 'staged' ? undefined : refusal || 'browser-fallback' }] };
    }
    if (message.type === 'browser-transfer') {
      if (!transferId || message.transferId !== transferId) return { ok: true, data: { state: 'failed', accepted: false } };
      if (message.operation === 'abandon') { state = 'failed'; accepted = false; }
      else if (message.operation === 'accept') {
        if (state !== 'staged' && state !== 'active') return { ok: false, code: 'unavailable' };
        state = 'active'; accepted = true;
        if (fault === 'accept-reply-lost') return undefined;
      } else if (message.operation !== 'status') return { ok: false, code: 'unsupported' };
      return { ok: true, data: { state, accepted } };
    }
    return { ok: false, code: 'unsupported' };
  };
  request.snapshot = () => ({ transferId, state, accepted });
  return request;
}

async function replay(base, testCase, scenario, sequence, fault) {
  const counters = { secondRequests: 0 };
  let now = Date.now();
  const clock = scenario.stageMs === undefined ? null : {
    Date: class extends Date {
      constructor(...args) { super(...(args.length ? args : [now])); }
      static now() { return now; }
    },
    advance(ms) { now += ms; }
  };
  const start = testCase.blob ? 'blob:' + base + '/' + webcrypto.randomUUID()
    : base + testCase.path + (testCase.uniqueToken ? `?token=${webcrypto.randomUUID()}` : '');
  const item = { id: 100 + sequence, url: start, finalUrl: start, state: 'in_progress', danger: 'safe', paused: false,
    incognito: testCase.incognito === true, startTime: new Date(now).toISOString(), bytesReceived: 0,
    totalBytes: 0, fileSize: 0, filename: 'C:\\Downloads\\fixture.bin', mime: 'application/octet-stream',
    referrer: base + '/', exists: true, canResume: false };
  const expected = { id: item.id, startTime: item.startTime };
  const transferCommands = [];
  let length = 0;
  let native = nativeModel(item, scenario, length, counters, fault, clock);
  const dispatch = message => {
    if (message.type === 'browser-capture' || message.type === 'browser-submit') expected.transferId = message.id;
    if (message.type === 'browser-transfer') transferCommands.push(message.operation);
    return native(message);
  };
  dispatch.snapshot = () => native.snapshot();
  const extension = loadExtension(item, dispatch, fault, testCase.chromeResumable === true, clock);
  await sleep(5);

  if (!testCase.blob) {
    const method = testCase.method || 'GET';
    const requestId = `request-${sequence}`;
    let url = start, answer;
    for (let hop = 0; hop < 10; hop++) {
      answer = await headers(url, { method, cookie: testCase.cookie ? 'fixture_session=ok' : undefined });
      if (answer.status < 300 || answer.status >= 400 || !answer.get('location')) break;
      const next = new URL(answer.get('location'), url).href;
      await extension.redirect({ requestId, url, redirectUrl: next, method, type: 'main_frame', incognito: item.incognito });
      url = next;
    }
    length = Number(answer.get('content-length')) || 0;
    Object.assign(item, { finalUrl: url, totalBytes: length, fileSize: length });
    await extension.headers({ requestId, url, method, type: 'main_frame', statusCode: answer.status,
      responseHeaders: answer.list, tabId: 1, frameId: 0, incognito: item.incognito });
  }
  native = nativeModel(item, scenario, length, counters, fault, clock);
  await sleep(scenario.helper === 'warm' ? 30 : 5);
  item.bytesReceived = Math.floor(length * scenario.atCreation);
  await extension.created({ ...item });

  const diagnostic = (extension.session.vesperCaptureDecisions || [])
    .find(entry => entry.id === item.id && entry.startTime === expected.startTime);
  const receipt = dispatch.snapshot();
  const journalPending = !!extension.local.browserDownloads?.[item.id];
  const currentOwner = fault === 'cancel-noop' || !testCase.expectedVesper?.includes(scenario.id) ? 'chrome' : 'vesper';
  const outcome = assessHandoff({ browser: item, native: receipt.transferId ? receipt : null, expected,
    cancellations: extension.cancellations, journalPending }, currentOwner);
  const exercisedFault = fault === 'accept-reply-lost'
    ? transferCommands.includes('accept') && transferCommands.includes('status') && extension.actions.includes('cancel')
    : fault === 'cancel-noop'
      ? extension.actions.includes('cancel') && transferCommands.includes('abandon') && extension.actions.includes('resume')
      : undefined;
  return { case: testCase.id, scenario: scenario.id, ...(fault ? { fault } : {}), currentOwner, ...outcome,
    ...(fault ? { exercisedFault } : {}),
    diagnostic: diagnostic?.reason || (item.incognito ? 'private' : 'none'),
    secondRequests: counters.secondRequests, bytesAtStage: counters.bytesAtStage, chromePaused: item.paused, chromeState: item.state,
    nativeState: receipt.state, nativeAccepted: receipt.accepted, journalPending, actions: [...extension.actions] };
}

const eligible = (testCase, scenario) => testCase.eligible === true
  && (Math.max(scenario.atCreation, scenario.duringProof) === 0
    || testCase.chromeResumable === true && Math.max(scenario.atCreation, scenario.duringProof) <= 0.5);

const fixture = createFixtureServer({ port: 0 });
const base = await fixture.listen();
const rows = [];
const faultRows = [], timingRows = [];
let sequence = 0;
try {
  for (const scenario of corpus.scenarios)
    for (const testCase of corpus.cases) {
      const row = await replay(base, testCase, scenario, ++sequence);
      row.eligible = eligible(testCase, scenario);
      row.asDefined = row.owner === (row.eligible ? 'vesper' : 'chrome') && !row.unsafeCancel;
      rows.push(row);
    }
  for (const fault of ['accept-reply-lost', 'cancel-noop'])
    faultRows.push(await replay(base, corpus.cases[0], corpus.scenarios[0], ++sequence, fault));
  const timingCase = { ...corpus.cases[0], expectedVesper: ['stage-fast'] };
  for (const [id, stageMs] of [['stage-fast', 100], ['stage-slow', 400]]) {
    timingRows.push(await replay(base, timingCase, {
      id, helper: 'warm', atCreation: 0, duringProof: 0, stageMs, bytesPerSecond: 2 * 1024 * 1024
    }, ++sequence));
  }
} finally {
  await fixture.close();
}

const count = filter => rows.filter(filter).length;
const summary = {
  extension: fileURLToPath(extensionDir), total: rows.length, eligible: count(row => row.eligible),
  interceptedEligible: count(row => row.eligible && row.owner === 'vesper'),
  missedEligible: count(row => row.eligible && row.owner !== 'vesper'),
  interceptedIneligible: count(row => !row.eligible && row.owner === 'vesper'),
  chromeLeftPaused: count(row => row.chromePaused),
  duplicateOwners: count(row => row.owner === 'duplicate-risk'),
  lostOwners: count(row => row.owner === 'lost'),
  unsettledOwners: count(row => row.owner === 'unsettled'),
  unsafeCancels: count(row => row.unsafeCancel),
  unexpectedCurrentOutcomes: count(row => !row.matchesPolicy),
  faultChecks: faultRows.length, faultFailures: faultRows.filter(row => !row.matchesPolicy || !row.exercisedFault).length,
  timingChecks: timingRows.length, timingFailures: timingRows.filter(row => !row.matchesPolicy || row.unsafeCancel || row.chromePaused || row.journalPending).length,
  secondRequestsOnIneligible: rows.filter(row => !row.eligible).reduce((sum, row) => sum + row.secondRequests, 0)
};
if (option('json')) writeFileSync(option('json'), JSON.stringify({ summary, rows, faultRows, timingRows }, null, 2));

const pad = (text, width) => String(text).padEnd(width);
console.log(pad('case', 22) + corpus.scenarios.map(scenario => pad(scenario.id, 30)).join(''));
for (const testCase of corpus.cases)
  console.log(pad(testCase.id, 22) + corpus.scenarios.map(scenario => {
    const row = rows.find(entry => entry.case === testCase.id && entry.scenario === scenario.id);
    return pad(`${row.eligible ? 'E' : '-'} ${row.owner}${row.asDefined ? '' : ' (!)'}${row.matchesPolicy ? '' : ' [regression]'}`, 30);
  }).join(''));
console.log('\nE = eligible under the research target, (!) = target unmet, [regression] = current outcome changed.');
console.log(JSON.stringify({summary, timingRows}, null, 2));
if (summary.unexpectedCurrentOutcomes || summary.faultFailures || summary.timingFailures || (process.argv.includes('--require-target')
    && rows.some(row => !row.asDefined))) process.exitCode = 1;
