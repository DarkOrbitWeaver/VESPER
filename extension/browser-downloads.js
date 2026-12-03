'use strict';

const RECOVERY_ALARM = 'vesper-chrome-downloads';
const DECISIONS_KEY = 'vesperCaptureDecisions';
const MAX_DECISIONS = 20;
const EVIDENCE_AGE = 30_000;
const responseFacts = new Map();
const earlyFailures = new Map();
const nativeAttempts = new Map();
const chromeStarts = new Map();
const observedDownloads = new Map();
const browserOperations = new Map();
let decisionWrites = Promise.resolve();
let capturePaused = null;
let captureGeneration = 0;
let captureClear = Promise.resolve();

const isSafe = item => !!item && !item.incognito && ['safe', 'deepScannedSafe'].includes(item.danger);
const startedByVesper = item => !!item?.byExtensionId && item.byExtensionId === chrome.runtime.id;
const byteCount = value => Number.isSafeInteger(value) && value >= 0 ? value : undefined;
const mimeType = value => {
  const mime = value?.split(';', 1)[0].trim().toLowerCase();
  return mime && /^[a-z0-9!#$&^_.+-]+\/[a-z0-9!#$&^_.+-]+$/.test(mime) && mime.length <= 100 ? mime : undefined;
};

const capturePreferencesReady = browserPreferencesReady.then(() => new Promise(resolve => {
  VesperBrowserPreferences.watchPause(({ paused }) => {
    if (paused !== capturePaused) {
      if (capturePaused !== null) captureGeneration++;
      capturePaused = paused;
      if (paused) {
        responseFacts.clear();
        earlyFailures.clear();
        nativeAttempts.clear();
        chromeStarts.clear();
        observedDownloads.clear();
        captureClear = decisionWrites.then(() => chrome.storage.session.remove(DECISIONS_KEY)).catch(() => {});
      }
    }
    resolve();
    return captureClear;
  });
}));

function captureAllowed(generation = captureGeneration) {
  return capturePaused === false && generation === captureGeneration;
}

async function captureCanBegin(generation = captureGeneration) {
  await capturePreferencesReady;
  await captureClear;
  return captureAllowed(generation);
}

function rememberDownloadFact(map, key, facts) {
  map.delete(key);
  map.set(key, { ...facts, seen: Date.now() });
  if (map.size > 64) map.delete(map.keys().next().value);
}

function recentDownloadFact(map, key) {
  const entry = map.get(key);
  return entry && Date.now() - entry.seen <= EVIDENCE_AGE ? entry : undefined;
}

const DOWNLOAD_TYPES = ['main_frame', 'sub_frame', 'other'];
chrome.webRequest.onHeadersReceived.addListener(async details => {
  const generation = captureGeneration;
  if (details.incognito || capturePaused === true || typeof details.url !== 'string' || details.url.length > 8192) return;
  const header = name => details.responseHeaders?.find(h => h.name.toLowerCase() === name)?.value;
  const attachment = /^attachment\b/i.test(header('content-disposition') || '');
  const type = mimeType(header('content-type'));
  if (!attachment && !['application/octet-stream', 'application/zip', 'application/x-zip-compressed',
    'application/gzip', 'application/x-7z-compressed', 'application/pdf'].includes(type)) return;
  if (!await captureCanBegin(generation)) return;
  const earlier = recentDownloadFact(responseFacts, details.url);
  const ambiguous = earlier?.ambiguous || earlier?.documentId && details.documentId
    && earlier.documentId !== details.documentId
    || earlier?.requestId && details.requestId && earlier.requestId !== details.requestId;
  const rawEtag = header('etag')?.trim();
  const etag = /^"[^"\x00-\x20\x7f]{0,254}"$/.test(rawEtag || '') ? rawEtag : undefined;
  const lengthText = header('content-length') || '';
  const encoding = header('content-encoding');
  rememberDownloadFact(responseFacts, details.url, {
    requestId: details.requestId, documentId: details.documentId, ambiguous,
    method: ['GET', 'POST', 'HEAD'].includes(details.method) ? details.method : 'other',
    status: details.statusCode, type, attachment, etag, strongEtag: !!etag,
    length: /^\d+$/.test(lengthText) ? byteCount(Number(lengthText)) : undefined,
    identityEncoding: !encoding || encoding.toLowerCase() === 'identity',
    ranges: /\bbytes\b/i.test(header('accept-ranges') || '')
  });
}, { urls: ['http://*/*', 'https://*/*'], types: DOWNLOAD_TYPES }, ['responseHeaders']);

async function logChromeMiss(item, generation, useEarlyFailure = true) {
  if (!item || item.incognito || item.byExtensionId || !Number.isSafeInteger(item.id)
      || !/^(https?:|blob:|data:)/i.test(item.url || '') || !await captureCanBegin(generation)) return;
  await siteRulesLoaded;
  if (!captureAllowed(generation) || matchesNeverCaptureHost(item)) return;

  const original = (item.url || '').split('#', 1)[0];
  const final = (item.finalUrl || original).split('#', 1)[0];
  const evidence = recentDownloadFact(responseFacts, final);
  const observed = evidence?.ambiguous ? undefined : evidence;
  const failure = useEarlyFailure && recentDownloadFact(earlyFailures, original);
  const native = recentDownloadFact(nativeAttempts, original) || recentDownloadFact(nativeAttempts, final);
  const received = byteCount(item.bytesReceived);
  const entry = {
    id: item.id, startTime: item.startTime, at: Date.now(), outcome: 'failed',
    caseId: failure?.caseId || native?.caseId || crypto.randomUUID(),
    attempt: failure?.attempt || native?.attempt, job: native?.job,
    reason: failure?.reason || (/^(blob:|data:)/i.test(original) ? 'browser-generated'
      : observed?.method === 'POST' ? 'post' : 'chrome-created'),
    original: diagnosticRoute(original), final: diagnosticRoute(final),
    redirected: original !== final, hasQuery: original.includes('?') || final.includes('?'),
    received, size: byteCount(item.totalBytes), state: item.state,
    response: observed && { method: observed.method, status: observed.status, type: observed.type,
      attachment: observed.attachment, strongEtag: observed.strongEtag, ranges: observed.ranges }
  };
  if (failure) earlyFailures.delete(original);
  const write = decisionWrites.then(async () => {
    if (!captureAllowed(generation)) return;
    const { [DECISIONS_KEY]: saved } = await chrome.storage.session.get(DECISIONS_KEY);
    const older = Array.isArray(saved) ? saved : [];
    const prior = older.find(old => old.id === entry.id && old.startTime === entry.startTime);
    if (!useEarlyFailure && !prior) return;
    if (prior) {
      entry.reason = prior.reason;
      entry.caseId = diagnosticCaseId(prior.caseId) || entry.caseId;
      entry.attempt = prior.attempt || entry.attempt;
      entry.job = prior.job || entry.job;
      entry.received = Math.max(entry.received ?? 0, prior.received ?? 0);
      entry.response ??= prior.response;
    }
    await chrome.storage.session.set({ [DECISIONS_KEY]: [entry, ...older.filter(old => old.id !== entry.id)].slice(0, MAX_DECISIONS) });
    return entry;
  });
  decisionWrites = write.catch(() => {});
  const savedEntry = await decisionWrites;
  if (!savedEntry) return;
  if (useEarlyFailure) {
    await recordFailure('chrome-miss', entry.reason, item.referrer, original, {
      caseId: entry.caseId, attempt: entry.attempt, job: entry.job, native: native?.state,
      browserId: item.id, chromeStarted: true, state: item.state,
      finalRoute: final, redirected: entry.redirected, query: entry.hasQuery, bytes: received, total: entry.size,
      method: observed?.method, status: observed?.status, mime: observed?.type,
      attachment: observed?.attachment, ranges: observed?.ranges, proof: observed?.strongEtag ? 'etag' : undefined
    });
  }
  return savedEntry;
}

// RFC 9110 permits a one-second difference with trusted clocks. Use 60 seconds here.
function strongLastModified(value, date) {
  const stamp = value?.trim();
  if (!stamp || stamp.length > 64) return undefined;
  const modified = Date.parse(stamp), served = Date.parse(date?.trim() || '');
  return Number.isFinite(modified) && Number.isFinite(served) && served - modified >= 60_000
    && new Date(modified).toUTCString() === stamp ? stamp : undefined;
}

function chromeFileName(item) {
  const name = item?.filename?.split(/[\\/]/).at(-1);
  return name && !/\.crdownload$/i.test(name) ? name : undefined;
}

const sameDownload = (item, record) => !!item && item.startTime === record.startTime && !item.incognito;

async function sourceIdentity(url) {
  if (typeof url !== 'string' || !/^https?:\/\//i.test(url) || url.length > 8192) return null;
  const bytes = new TextEncoder().encode(url.split('#', 1)[0]);
  const digest = await crypto.subtle.digest('SHA-256', bytes);
  return Array.from(new Uint8Array(digest), byte => byte.toString(16).padStart(2, '0')).join('');
}

const getChromeDownload = async id => (await chrome.downloads.search({ id }))[0];
const readBrowserRecords = async () => (await chrome.storage.local.get('browserDownloads')).browserDownloads || {};
const transferCommand = (transferId, operation, timeout, correlation) =>
  nativeRequest(envelope('browser-transfer', { transferId, operation, ...acquisitionCorrelation(correlation) }), timeout);

async function armBrowserRecovery() {
  if (!(await chrome.alarms.get(RECOVERY_ALARM)))
    await chrome.alarms.create(RECOVERY_ALARM, { delayInMinutes: 1 });
}

let browserRecordWrites = Promise.resolve();
function writeBrowserRecord(id, record) {
  const write = browserRecordWrites.then(async () => {
    const records = await readBrowserRecords();
    if (record) records[id] = record;
    else delete records[id];
    await chrome.storage.local.set({ browserDownloads: records });
  });
  browserRecordWrites = write.catch(() => {});
  return write;
}

// A journaled handoff can be interrupted at any await. Release only the exact
// Chrome item we parked, and only once the native copy is no longer running.
async function recoverLateCapture(id, record) {
  if (record.stage === 'late-cancelling') {
    const item = await getChromeDownload(id);
    if (!item || sameDownload(item, record) && item.state === 'interrupted' && item.error === 'USER_CANCELED')
      return true;
  }
  const stopped = await transferCommand(record.transferId, 'abandon', 5000, record);
  if (!stopped?.ok || !['failed', 'complete'].includes(stopped.data?.state)) return false;
  if (record.resumeChrome) {
    const item = await getChromeDownload(id);
    if (sameDownload(item, record) && item.paused && item.state === 'in_progress' && isSafe(item)) {
      // Publication cannot be undone. Resuming the parked original would create a second copy.
      if (stopped.data.state === 'complete') await chrome.downloads.cancel(id);
      else await chrome.downloads.resume(id);
    }
  }
  return true;
}

let recoveringChrome;
function recoverChromeDownloads() {
  recoveringChrome ??= (async () => {
    const records = await readBrowserRecords();
    let pending = false;
    for (const [key, record] of Object.entries(records)) {
      const id = Number(key);
      if (!Number.isSafeInteger(id) || !record?.transferId) continue;
      if (browserOperations.has(id)) { pending = true; continue; }
      const recovery = (async () => {
        if (['late-staging', 'late-parking', 'late-accepting', 'late-cancelling'].includes(record.stage))
          return recoverLateCapture(id, record);
        if (!['attempted', 'parking', 'parked', 'releasing'].includes(record.stage)) return true;
        // Older versions could park downloads. Stop the native copy before releasing a zero-byte pause.
        const stopped = await transferCommand(record.transferId, 'abandon', 5000, record);
        if (!stopped?.ok || !['failed', 'complete'].includes(stopped.data?.state)) return false;
        if (stopped.data.state === 'failed' && record.resumeChrome === true) {
          const item = await getChromeDownload(id);
          if (sameDownload(item, record) && item.paused && item.state === 'in_progress'
              && item.bytesReceived === 0 && isSafe(item)) await chrome.downloads.resume(id);
        }
        return true;
      })();
      browserOperations.set(id, recovery);
      try {
        if (await recovery.catch(() => false)) await writeBrowserRecord(id, null);
        else pending = true;
      } finally { browserOperations.delete(id); }
    }
    if (pending) await armBrowserRecovery();
    await refreshManagedDownloads();
  })().finally(() => { recoveringChrome = undefined; });
  return recoveringChrome;
}

chrome.alarms.onAlarm.addListener(alarm => {
  if (alarm.name === FAILURE_EXPORT_ALARM) {
    logRetryAfter = 0;
    return exportPendingFailures();
  }
  if (alarm.name === RECOVERY_ALARM) return recoverChromeDownloads().catch(() => {});
  if (alarm.name === SOURCE_EXPIRY_ALARM) return pruneObservedSources().catch(() => {});
});

// Use the actual browser response, not another HEAD/GET probe. A new large
// attachment may be parked only after native staging reproduces its identity.
const LATE_CAPTURE_AGE = 15_000;
const LATE_CAPTURE_BYTES = 1024 * 1024;
function lateCaptureProof(item, parked = false) {
  if (!isSafe(item) || item.byExtensionId || item.state !== 'in_progress'
      || !!item.paused !== parked || parked && item.canResume !== true
      || !Number.isSafeInteger(item.id) || byteCount(item.bytesReceived) === undefined
      || item.bytesReceived > LATE_CAPTURE_BYTES) return null;
  const started = Date.parse(item.startTime), age = Date.now() - started;
  if (!Number.isFinite(age) || age < 0 || age > LATE_CAPTURE_AGE) return null;
  let url, original;
  try { url = new URL(item.finalUrl || item.url); original = new URL(item.url); }
  catch { return null; }
  if ([url, original].some(address => !/^https?:$/.test(address.protocol)
      || address.username || address.password || address.href.length > 8192)
      || original.protocol === 'https:' && url.protocol !== 'https:') return null;
  url.hash = ''; original.hash = '';
  // Opaque query parameters are not evidence of replayability. Unlike early
  // click probing, this path stages one GET only after Chrome has its response.
  // A declined replay leaves the original connection untouched.
  if (recentDownloadFact(chromeStarts, url.href)?.id !== item.id) return null;
  const facts = recentDownloadFact(responseFacts, url.href);
  if (!facts || facts.ambiguous || Math.abs(facts.seen - started) > LATE_CAPTURE_AGE
      || facts.method !== 'GET' || facts.status !== 200 || !facts.attachment || !facts.etag
      || !facts.identityEncoding || !facts.type || /^(?:text\/html|application\/xhtml\+xml)$/.test(facts.type)
      || !(facts.length > 0)
      || item.bytesReceived > Math.min(LATE_CAPTURE_BYTES, Math.floor(facts.length / 16))
      || facts.length !== (byteCount(item.totalBytes) || byteCount(item.fileSize))) return null;
  return { url: url.href, original: original.href, proof: { basis: 'etag', etag: facts.etag, length: facts.length,
    contentType: facts.type, attachment: true, acceptsRanges: facts.ranges } };
}

async function tryLateCapture(item, generation, decision) {
  const seen = recentDownloadFact(observedDownloads, item?.id);
  if (!seen || !sameDownload(item, seen) || seen.lateAttempted || seen.skipLate
      || browserOperations.has(item.id) || browserOperations.size >= 2) return;
  const candidate = lateCaptureProof(item);
  if (!candidate || [candidate.url, candidate.original].some(address =>
      recentDownloadFact(nativeAttempts, address) || recentDownloadFact(earlyFailures, address)
        || [...earlyDirectInFlight.values()].includes(address))) return;
  if (decision?.reason && decision.reason !== 'chrome-created') { seen.skipLate = true; return; }
  seen.lateAttempted = true;

  const operation = (async () => {
    await siteRulesLoaded;
    if (!captureAllowed(generation) || matchesNeverCaptureHost(item)
        || await VesperBrowserPreferences.readDownloadAction() !== 'download') return;
    const current = await getChromeDownload(item.id);
    const currentProof = lateCaptureProof(current);
    if (!sameDownload(current, item) || currentProof?.url !== candidate.url
        || currentProof.proof.etag !== candidate.proof.etag
        || currentProof.proof.length !== candidate.proof.length
        || (await readBrowserRecords())[item.id]) return;
    const correlation = { caseId: diagnosticCaseId(decision?.caseId) || crypto.randomUUID(), attemptId: crypto.randomUUID() };
    const referer = VesperEarlyDownload.referrer(item.referrer, candidate.url);
    const request = envelope('browser-capture', { mode: 'download', browserProof: candidate.proof,
      items: [{ url: candidate.url, originalUrl: candidate.original, ...(referer ? { referer } : {}), userAgent: navigator.userAgent }],
      ...acquisitionCorrelation(correlation) });
    const record = { startTime: item.startTime, transferId: request.id, stage: 'late-staging', ...correlation };
    await armBrowserRecovery();
    await writeBrowserRecord(item.id, record);
    let finished = false;
    try {
      const staged = await nativeRequest(request, 10000);
      if (!staged?.ok || staged.results?.[0]?.transferReady !== true) return;
      const stillCurrent = async (parked = false) => {
        const live = await getChromeDownload(item.id);
        const proof = lateCaptureProof(live, parked);
        return captureAllowed(generation) && sameDownload(live, item) && !matchesNeverCaptureHost(live)
          && proof?.url === candidate.url && proof.proof.etag === candidate.proof.etag
          && proof.proof.length === candidate.proof.length;
      };
      if (!await stillCurrent()) return;
      record.stage = 'late-parking';
      record.resumeChrome = true;
      await writeBrowserRecord(item.id, record);
      if (!await stillCurrent()) {
        record.resumeChrome = false;
        await writeBrowserRecord(item.id, record);
        return;
      }
      await chrome.downloads.pause(item.id);
      if (!await stillCurrent(true)) return;
      record.stage = 'late-accepting';
      await writeBrowserRecord(item.id, record);
      let accepted = await transferCommand(request.id, 'accept', 5000, correlation);
      if (!accepted?.ok || !['active', 'complete'].includes(accepted.data?.state))
        accepted = await transferCommand(request.id, 'status', 5000, correlation);
      if (!accepted?.ok || !['active', 'complete'].includes(accepted.data?.state) || !await stillCurrent(true)) return;

      record.stage = 'late-cancelling';
      await writeBrowserRecord(item.id, record);
      // Only the original, still-parked item may be cancelled after native acceptance.
      if (!await stillCurrent(true)) {
        record.stage = 'late-accepting';
        await writeBrowserRecord(item.id, record);
        return;
      }
      seen.cancelRequested = true;
      await chrome.downloads.cancel(item.id);
      const cancelled = await getChromeDownload(item.id);
      if (!sameDownload(cancelled, item) || cancelled.state !== 'interrupted' || cancelled.error !== 'USER_CANCELED') return;
      finished = true;
      void recordAcquisitionEvent('native-accepted', item.referrer, candidate.url, {
        ...correlation, attempt: correlation.attemptId, stage: 'late-handoff', browserId: item.id,
        state: 'accepted', bytes: byteCount(cancelled.bytesReceived), total: candidate.proof.length
      }).catch(() => {});
    } finally {
      // A refusal, timeout or user action keeps Chrome running. If cancellation
      // was already successful, recovery keeps the accepted native job instead.
      if (finished || await recoverLateCapture(item.id, record).catch(() => false))
        await writeBrowserRecord(item.id, null);
      else await armBrowserRecovery();
    }
  })();
  browserOperations.set(item.id, operation);
  try { await operation; }
  finally { browserOperations.delete(item.id); }
}

chrome.downloads.onCreated.addListener(async item => {
  const generation = captureGeneration;
  // Record ownership synchronously, before policy/storage/diagnostic awaits.
  // A pending early native stage must see a browser-created entry at zero bytes.
  if (capturePaused !== true && item && !item.incognito && !item.byExtensionId
      && Number.isSafeInteger(item.id) && /^https?:/i.test(item.url || '')) {
    const original = item.url.split('#', 1)[0], final = (item.finalUrl || original).split('#', 1)[0];
    rememberDownloadFact(chromeStarts, original, {id:item.id});
    if (final !== original) rememberDownloadFact(chromeStarts, final, {id:item.id});
  }
  try {
    if (!await captureCanBegin(generation)) return;
    if (item?.state === 'in_progress' && !item.byExtensionId && !item.incognito)
      rememberDownloadFact(observedDownloads, item.id, { startTime: item.startTime,
        skipLate: !!recentDownloadFact(earlyFailures, item.url?.split('#', 1)[0]) });
    const decision = await logChromeMiss(item, generation).catch(() => null);
    await tryLateCapture(item, generation, decision).catch(() => {});
    void refreshManagedDownloads();
  } catch {}
});

chrome.downloads.onChanged.addListener(async change => {
  const generation = captureGeneration;
  try {
    if (change.state || change.error || change.finalUrl || change.totalBytes || change.bytesReceived || change.danger || change.fileSize || change.filename) {
      const seen = recentDownloadFact(observedDownloads, change.id);
      if (seen || ['complete', 'interrupted'].includes(change.state?.current) || change.error?.current) {
        const item = await getChromeDownload(change.id);
        // The decision survives service-worker suspension; use the exact Chrome
        // item ID and start time rather than guessing from a reused resource URL.
        const decision = item ? await logChromeMiss(item, generation, false).catch(() => null) : null;
        if (item && !item.incognito && (!item.byExtensionId || startedByVesper(item))
            && !(seen?.cancelRequested && item.error === 'USER_CANCELED')
            && (['complete', 'interrupted'].includes(change.state?.current) || change.error?.current)
            && await captureCanBegin(generation)) {
          await siteRulesLoaded;
          if (captureAllowed(generation) && !matchesNeverCaptureHost(item)
              && /^(https?:|blob:|data:)/i.test(item.url || ''))
            await recordFailure('chrome-result', item.state, item.referrer, item.url, {
              caseId: decision?.caseId, attempt: decision?.attempt, job: decision?.job,
              browserId: item.id, bytes: byteCount(item.bytesReceived), total: byteCount(item.totalBytes),
              chromeError: item.error || change.error?.current, finalRoute: item.finalUrl, state: item.state
            });
        }
        if (item?.state === 'in_progress' && seen?.startTime === item.startTime) {
          if (change.finalUrl && /^https?:/i.test(item.finalUrl || ''))
            rememberDownloadFact(chromeStarts, item.finalUrl.split('#', 1)[0], {id:item.id});
          await tryLateCapture(item, generation, decision).catch(() => {});
        }
        if (change.state?.current === 'complete' || change.state?.current === 'interrupted')
          observedDownloads.delete(change.id);
      }
    }
    void refreshManagedDownloads();
  } catch {}
});

// Old worker state contained signed response URLs. It has no consumers after the update.
void chrome.storage.session.remove('vesperDownloadCapture').catch(() => {});
void capturePreferencesReady.then(recoverChromeDownloads).catch(() => {});

// Early route for a trusted, unmodified click on a concrete file link.
// No browser download item exists yet. Stage a native GET against a read-only
// response proof, then commit ownership. Never replay an uncertain acceptance.
function githubArchiveTarget(address) {
  const url = new URL(address);
  if (url.search || url.hash || url.username || url.password) return null;
  // A direct codeload link has the same public archive contract as the
  // redirected GitHub link, including weak ETags and unknown lengths.
  if (url.origin === 'https://codeload.github.com')
    return /^\/[\w.-]+\/[\w.-]+\/(?:zip|tar\.gz)\/.+$/.test(url.pathname) ? url : null;
  if (url.origin !== 'https://github.com') return null;
  const match = /^\/([\w.-]+\/[\w.-]+)\/archive\/(.+)\.(zip|tar\.gz)$/.exec(url.pathname);
  if (!match) return null;
  const [, repo, ref, format] = match;
  return new URL('/' + repo + '/' + (format === 'zip' ? 'zip' : 'tar.gz') + '/' + ref, 'https://codeload.github.com');
}

// GitHub release assets use named download endpoints.
// The redirect to the asset CDN is a GET contract. Never export GitHub
// session cookies to that CDN; inaccessible assets remain browser-owned.
function githubReleaseAsset(address) {
  const url = new URL(address);
  return url.origin === 'https://github.com' && !url.search && !url.hash
    && /^\/[\w.-]+\/[\w.-]+\/releases\/download\/[^/]+\/[^/]+$/.test(url.pathname)
    && VesperEarlyDownload.concreteFile(url.href);
}

const earlyDirectInFlight = new Map();
async function earlyDirectDownload(message, sender) {
  const chromeFallback = { ok: false, fallback: true };
  const uncertain = { ok: false, fallback: false, message: 'VESPER could not confirm ownership. Check VESPER before retrying.' };
  const page = VesperPlayerSource.http(sender.url);
  const url = page && VesperEarlyDownload.candidate(message.url, page.href, message.downloadName, message.explicitIntent === true);
  const semanticOnly = !!url && !VesperEarlyDownload.candidate(message.url, page.href, message.downloadName);
  if (!url || !sender.tab || sender.tab.incognito || !Number.isSafeInteger(sender.tab.id)) return chromeFallback;
  const attempt = crypto.randomUUID(), caseId = crypto.randomUUID();
  const started = Date.now();
  const facts = { caseId, attempt, stage: 'click', named: typeof message.downloadName === 'string', query: url.includes('?') };
  // Client time is diagnostic only, never authority for capture or ownership.
  const clickAt = Number.isSafeInteger(message.clickAt) && message.clickAt <= started
    && message.clickAt >= started - 15000 ? message.clickAt : started;
  facts.dispatchMs = started - clickAt;
  const trace = developmentDiagnosticsEnabled()
    ? (code, extra = {}) => developmentStep(facts, sender, page, 'interception', code,
      { ...facts, ...extra }, url) : null;
  trace?.('click-received');
  let finalUrl;
  const browserOwns = () => [url, finalUrl].some(address =>
    (recentDownloadFact(chromeStarts, address)?.seen ?? 0) >= started);
  const chromeOwned = {ok:true,browserOwned:true};
  const fallback = reason => {
    if (browserOwns()) { trace?.('chrome-already-owns'); return chromeOwned; }
    trace?.('interception-fallback', { reason:reason || 'policy-or-generation' });
    if (reason && captureAllowed()) {
      rememberDownloadFact(earlyFailures, url, { reason, attempt, caseId });
      if (nativeAttempts.get(url)?.attempt === attempt) nativeAttempts.delete(url);
      void recordFailure('download-failed', reason, page.href, url, { ...facts, elapsedMs: Date.now() - started });
    }
    return chromeFallback;
  };
  const key = sender.tab.id + ':' + (sender.frameId ?? 0);
  if (earlyDirectInFlight.get(key) === url) {
    if (captureAllowed()) void recordFailure('handoff', 'repeat-suppressed', page.href, url, facts);
    return { ok: true, pending: true };
  }
  if (earlyDirectInFlight.has(key) || earlyDirectInFlight.size >= 8) return fallback('early-busy');
  earlyDirectInFlight.set(key, url);
  const generation = captureGeneration;
  let transferId, accepting = false;
  const accepted = state => {
    rememberDownloadFact(nativeAttempts, url, { caseId, attempt, job: facts.job, state: 'accepted' });
    const chrome = recentDownloadFact(chromeStarts, url);
    if (chrome?.seen >= started && captureAllowed(generation))
      void recordFailure('handoff', 'possible-dual-ownership', page.href, url, {
        caseId, attempt, job: facts.job, native: 'accepted', browserId: chrome.id, chromeStarted: true, routeMatch: true
      });
    const timing = {
      dispatchMs: facts.dispatchMs, probeMs: facts.probeMs,
      stageMs: facts.nativeMs, acceptMs: facts.acceptMs,
      clickToAcceptMs: Math.max(0, Date.now() - clickAt)
    };
    if (captureAllowed(generation)) {
      void recordStartupTiming(timing, facts);
      void recordAcquisitionEvent('native-accepted', page.href, url,
        { ...facts, stage: 'native-accept', state: 'accepted', elapsedMs: Date.now() - started });
    }
    return { ok: true, state, timing };
  };
  try {
    try {
      await siteRulesLoaded;
      if (!await captureCanBegin(generation) || matchesNeverCaptureHost({ url, referrer: page.href })) return fallback();
      // With permission, check the same signed-in representation the click would see.
      // A guest file can look valid while containing different data.
      const archiveTarget = githubArchiveTarget(url);
      const releaseAsset = githubReleaseAsset(url);
      const address = new URL(url);
      // Public source archives have a known CDN destination. Keep GitHub cookies out of this request.
      const allowCreds = !archiveTarget && !releaseAsset && page.protocol === 'https:' && await signInEnabled();
      const credMode = allowCreds && address.origin === page.origin ? 'include' : 'omit';
      const redirect = credMode === 'include' ? 'error' : 'follow';
      if (credMode === 'include' && await captureSiteDecision({ url, referrer: page.href }, true) !== 'allowed')
        return fallback('site-policy');
      if (!captureAllowed(generation)) return fallback();
      // Start only the local native-session handshake during the existing
      // response probe. No stage/accept message may precede verified evidence.
      VesperNativeSession.prepare?.(HOST);
      const controller = new AbortController();
      const timeout = setTimeout(() => controller.abort(), 3500);
      let response, signedItems = null;
      facts.stage = 'probe';
      const probeStarted = Date.now();
      try {
        // Generated archive endpoints and presigned links have a GET contract.
        // Probe using that method first, not a different identity after refusal.
        if (!archiveTarget && !releaseAsset && !VesperEarlyDownload.signedDownload(address)) {
          facts.method = 'HEAD';
          try {
            response = await fetch(url, { method: 'HEAD', credentials: credMode, redirect,
              cache: 'no-store', signal: controller.signal });
          } catch (error) {
            // Only an anonymous transport failure can justify another probe.
            // Keep the original deadline, request context and ownership checks.
            if (credMode !== 'omit' || controller.signal.aborted || !captureAllowed(generation) || browserOwns()) throw error;
            facts.headTransportFailed = true;
          }
        }
        const headRefused = facts.method === 'HEAD' && response?.status === 403
          && credMode === 'omit' && !response.redirected;
        if (!response || headRefused || [405, 501].includes(response.status)) {
          if (!captureAllowed(generation) || browserOwns()) return fallback();
          facts.method = 'GET';
          await response?.body?.cancel?.().catch(() => {});
          response = await fetch(url, { method: 'GET', headers: { Range: 'bytes=0-0' }, credentials: credMode, redirect,
            cache: 'no-store', signal: controller.signal });
        }
      } finally {
        clearTimeout(timeout);
        facts.probeMs = Math.max(0, Date.now() - probeStarted);
      }
      const rangeTotal = response.status === 206 ? /^bytes\s+0-0\/(\d+)$/i.exec(response.headers.get('content-range') || '')?.[1] : null;
      const acceptsRanges = response.status === 206 || (response.headers.get('accept-ranges') || '').toLowerCase().includes('bytes');
      if (response.body) await response.body.cancel().catch(() => {});
      const statusOk = response.status === 200 || (response.status === 206 && !!rangeTotal);
      const final = VesperPlayerSource.http(response.url || url);
      finalUrl = final?.href;
      const referer = message.omitReferrer ? undefined : VesperEarlyDownload.referrer(page.href, final?.href, message.referrerPolicy);
      if (credMode === 'include' && final?.origin === page.origin && !response.redirected) {
        if (!await signInEnabled()) return fallback('site-policy');
        // The cookie initiator is the document, even when it omits Referer.
        const matches = await signInCookies(final.href, page.href,
          { frame: { tabId: sender.tab.id, frameId: sender.frameId ?? 0, ...(sender.documentId ? { documentId: sender.documentId } : {}) }, userGesture: true });
        const cookie = matches.map(c => c.name + '=' + c.value).join('; ');
        if (matches.length && (!cookie || cookie.length > 8192 || /[\r\n\0]/.test(cookie))) return fallback('site-policy');
        if (cookie) signedItems = [{url:final.href,originalUrl:url,...(referer ? {referer} : {}),userAgent:navigator.userAgent,cookie}];
      }
      const mime = mimeType(response.headers.get('content-type'));
      const disposition = response.headers.get('content-disposition') || '';
      const attachment = /^\s*attachment\s*(?:;|$)/i.test(disposition);
      const explicitName = VesperEarlyDownload.explicitName(address, page, message.downloadName);
      const html = mime === 'text/html' || mime === 'application/xhtml+xml';
      const namedHtml = /\.(?:html?|xhtml)$/i.test(explicitName || '') && attachment;
      const binary = /^(?:video\/|audio\/|application\/(?:octet-stream|zip|x-zip-compressed|x-7z-compressed|x-rar-compressed|vnd\.rar|gzip|x-gzip|x-msdownload|x-msi|x-msdos-program|vnd\.android\.package-archive|x-iso9660-image|vnd\.efi\.iso|x-apple-diskimage|vnd\.debian\.binary-package|x-rpm|x-tar|x-xz|x-bzip2|zstd))/.test(mime || '');
      const lengthText = rangeTotal || response.headers.get('content-length') || '';
      const length = /^\d+$/.test(lengthText) ? Number(lengthText) : undefined;
      const rawEtag = response.headers.get('etag')?.trim();
      const strongEtag = rawEtag && /^"[^"\x00-\x20\x7f]{0,254}"$/.test(rawEtag) ? rawEtag : undefined;
      const lastModified = !rawEtag ? strongLastModified(response.headers.get('last-modified'), response.headers.get('date')) : undefined;
      const useAttachmentLength = !rawEtag && !lastModified && acceptsRanges && length >= 262_144 && attachment;
      const useGitHubArchive = !!archiveTarget && (!strongEtag && !useAttachmentLength
        && !(lastModified && length > 0) || length === 0);
      const encoding = response.headers.get('content-encoding');
      Object.assign(facts, {
        status: response.status, mime, total: byteCount(length), attachment, ranges: acceptsRanges,
        redirected: !!response.redirected, signedIn: !!signedItems, finalRoute: final?.href,
        proof: useGitHubArchive ? 'github-archive' : strongEtag ? 'etag'
          : lastModified ? 'last-modified' : useAttachmentLength ? 'attachment-length' : 'none'
      });
      trace?.('probe-evaluated');
      if (!statusOk) return fallback('probe-status');
      if (archiveTarget && (final?.href !== archiveTarget.href || !attachment
          || !['application/zip', 'application/x-zip-compressed', 'application/gzip', 'application/x-gzip'].includes(mime)))
        return fallback('archive-response');
      if (!final || credMode === 'include' && (response.redirected || final.origin !== page.origin)
          || final.protocol !== 'https:' && final.origin !== page.origin) return fallback('redirect-unverified');
      if (releaseAsset && (!attachment || !['https://release-assets.githubusercontent.com', 'https://objects.githubusercontent.com'].includes(final.origin)))
        return fallback('release-response');
      // Vendor binary types do not need an exhaustive MIME registry when a
      // concrete file click, stable extent, validator and range support agree.
      // Do not accept web documents, script or structured-data responses here.
      const vendorBinary = VesperEarlyDownload.concreteFile(url) && acceptsRanges && !!strongEtag
        && /^application\/(?:vnd\.|x-)[a-z0-9.+-]+$/i.test(mime || '')
        && !/(?:json|xml|html|javascript|ecmascript|php|script|x-www-form-urlencoded)(?:$|[.+-])/i.test(mime);
      if (semanticOnly && !attachment || html && !namedHtml || !attachment && explicitName === null && !binary && !vendorBinary) return fallback('file-intent-unverified');
      const validLength = Number.isSafeInteger(length) && length > 0;
      const verifiedStreamOrEmpty = attachment && !!strongEtag && (length === undefined || length === 0);
      if (!useGitHubArchive && !validLength && !verifiedStreamOrEmpty)
        return fallback('length-unverified');
      if (!useGitHubArchive && !strongEtag && !lastModified && !useAttachmentLength) return fallback('validator-unverified');
      if (encoding && encoding.toLowerCase() !== 'identity') return fallback('encoding-unverified');
      if (matchesNeverCaptureHost({ url, finalUrl: final.href, referrer: page.href }) || !captureAllowed(generation))
        return fallback();
      if (browserOwns()) return chromeOwned;
      const proof = {
        ...(validLength || length === 0 && !useGitHubArchive ? { length } : {}),
        ...(mime ? { contentType: mime } : {}),
        attachment,
        acceptsRanges,
        ...(useGitHubArchive ? { basis: 'github-archive' } : strongEtag ? { etag: strongEtag, basis: 'etag' }
          : lastModified ? { lastModified, basis: 'last-modified' }
          : { basis: 'attachment-length' })
      };
      const items = signedItems || [{ url: final.href, originalUrl: url,
        ...(referer ? { referer } : {}), userAgent: navigator.userAgent }];
      // A server-specified attachment filename wins over the HTML download name.
      if (explicitName && !/;\s*filename\*?\s*=/i.test(disposition)) items[0].fileName = explicitName;
      const mode = await VesperBrowserPreferences.readDownloadAction();
      if (!captureAllowed(generation)) return fallback();
      if (browserOwns()) return chromeOwned;
      const request = envelope(signedItems ? 'browser-submit' : 'browser-capture', { mode, authorized: !!signedItems, browserProof: proof, items, ...acquisitionCorrelation(facts) });
      transferId = request.id;
      facts.stage = 'native-stage';
      rememberDownloadFact(nativeAttempts, url, { caseId, attempt, state: 'pending' });
      const nativeStarted = Date.now();
      trace?.('native-stage-requested');
      const staged = await nativeRequest(request, 10000);
      facts.nativeMs = Date.now() - nativeStarted;
      facts.job = staged.results?.[0]?.jobId;
      facts.native = staged.results?.[0]?.transferReason || staged.code;
      trace?.('native-stage-returned', { eligible:staged.ok && staged.results?.[0]?.transferReady===true });
      if (browserOwns()) {
        // No native acceptance has been sent. Leave Chrome's original entry alone,
        // and tell the content script not to replay the suppressed default click.
        await transferCommand(transferId, 'abandon', 3000, facts).catch(() => {});
        return chromeOwned;
      }
      const route = VesperPlanner.ownershipRoute({approved:captureAllowed(generation),
        nativeReplayVerified:staged.ok && staged.results?.[0]?.transferReady === true,
        chromeExists:browserOwns()});
      trace?.('ownership-route', { route:route.route });
      if (route.route !== 'native-http') {
        // No accept has been dispatched, so a late staged job cannot publish.
        await transferCommand(transferId, 'abandon', 3000, facts).catch(() => {});
        return fallback(staged.code === 'site-capture-disabled' ? undefined : 'native-declined');
      }
      accepting = true;
      facts.stage = 'native-accept';
      const acceptStarted = Date.now();
      const result = await transferCommand(transferId, 'accept', 5000, facts);
      facts.acceptMs = Math.max(0, Date.now() - acceptStarted);
      trace?.('native-accept-returned', { native:result.code, state:result.data?.state });
      if (result.ok && ['active', 'complete'].includes(result.data?.state))
        return accepted(result.data.state);
    } catch { /* ambiguous acceptance must be reconciled below */ }
    if (!transferId) return fallback('probe-failed');
    if (!accepting) {
      await transferCommand(transferId, 'abandon', 3000, facts).catch(() => {});
      return fallback('native-unavailable');
    }
    // A lost acceptance can still own the file. Query it before deciding whether Chrome may start.
    try {
      const status = await transferCommand(transferId, 'status', 5000, facts);
      trace?.('ownership-reconciled', { native:status.code, state:status.data?.state });
      if (status.ok && ['active', 'complete'].includes(status.data?.state)) return accepted(status.data.state);
      const stopped = await transferCommand(transferId, 'abandon', 5000, facts);
      if (stopped.ok && stopped.data?.state === 'complete') return accepted('complete');
      if (stopped.ok && stopped.data?.state === 'failed') return fallback('native-accept-failed');
    } catch {}
    void recordFailure('download-failed', 'ownership-uncertain', page.href, url, { ...facts, elapsedMs: Date.now() - started });
    return uncertain;
  } finally { earlyDirectInFlight.delete(key); }
}
