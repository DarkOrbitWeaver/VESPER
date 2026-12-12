'use strict';

const failureLogKey = 'vesperFailureLog';
const diagnosticToken = value => typeof value === 'string' && /^[a-z0-9_.+:-]{1,96}$/i.test(value) ? value : undefined;

function diagnosticRoute(value) {
  if (typeof value !== 'string') return undefined;
  if (/^(blob|data):/i.test(value)) return value.split(':', 1)[0].toLowerCase();
  const url = VesperPlayerSource.http(value);
  if (!url) return undefined;
  const parts = url.pathname.split('/').filter(Boolean).slice(0, 8).map(part => {
    if (/^(archive|attachments?|downloads?|exports?|files?|refs|heads|tags|releases?|zip|tar\.gz|reels?|p|video|videos|status|watch|shorts|embed|stories|foryou)$/i.test(part))
      return part.toLowerCase();
    const suffix = /\.(?:zip|gz|7z|rar|msi|exe|mp4|webm|m3u8|mpd|pdf|csv|xlsx|docx|md|patch|diff)$/i.exec(part);
    return '*' + (suffix?.[0]?.toLowerCase() || '');
  });
  return url.origin + '/' + parts.join('/');
}

const failureFields = new Set([
  'stage', 'caseId', 'attempt', 'job', 'browserId', 'state', 'method', 'status', 'mime', 'bytes', 'total',
  'proof', 'attachment', 'ranges', 'redirected', 'query', 'named', 'signedIn', 'reuse', 'native', 'finalRoute',
  'chromeError', 'chromeStarted', 'routeMatch', 'elapsedMs', 'nativeMs', 'dispatchMs', 'probeMs', 'acceptMs', 'stageMs', 'clickToAcceptMs',
  'source', 'ready', 'generation', 'playing', 'height', 'durationMs', 'preview', 'refresh', 'quick', 'serviceWorker',
  'route', 'reason', 'worker', 'multiplePlayers', 'sourceKind', 'scoped', 'eligible', 'rejected', 'ranked', 'verified', 'compatible', 'selected', 'expired', 'conflict', 'expectedDurationMs', 'actualDurationMs', 'expectedHeight', 'actualHeight', 'fingerprints', 'paths', 'groups', 'direct', 'witnessed', 'index', 'budget', 'hasAudio', 'hasVideo', 'cacheHit', 'prefetch', 'policy', 'dropped',
  'boundPlayer', 'boundPost', 'responses', 'exactMatches', 'directMatches', 'candidates', 'postLookup', 'observedLookups',
  'witnesses', 'witnessPaths', 'objectKind', 'contentBuild', 'tracks', 'completeTracks', 'retainedBytes', 'retentionCause', 'postDeclarations', 'bodyProof', 'attemptedBody', 'subtitleFailures', 'reservedParents'
]);

const diagnosticCaseId = value => typeof value === 'string' && /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i.test(value) ? value.toLowerCase() : undefined;

function acquisitionCorrelation(value) {
  const caseId = diagnosticCaseId(value?.caseId), attemptId = diagnosticCaseId(value?.attemptId ?? value?.attempt);
  return caseId && attemptId ? { caseId, attemptId } : {};
}

function diagnosticFacts(facts) {
  const result = {};
  for (const [key, value] of Object.entries(facts || {})) {
    if (!failureFields.has(key)) continue;
    if (key === 'caseId') { result[key] = diagnosticCaseId(value); continue; }
    if (typeof value === 'boolean' || Number.isSafeInteger(value) && value >= 0) result[key] = value;
    else if (key === 'finalRoute') {
      result[key] = diagnosticRoute(value);
    } else if (key === 'mime') {
      if (typeof value === 'string' && /^[a-z0-9!#$&^_.+-]{1,48}\/[a-z0-9!#$&^_.+-]{1,48}$/i.test(value))
        result[key] = value;
    } else if (key === 'observedLookups' && Array.isArray(value)) {
      result[key] = value.slice(0, 8).map(item => diagnosticToken(item)?.slice(0, 48)).filter(Boolean).join(',') || undefined;
    } else if (diagnosticToken(value)) result[key] = value;
  }
  return JSON.stringify(result).length <= 2500 ? result : {};
}

const FAILURE_EXPORT_ALARM = 'vesper-failure-export';
let logWrites = Promise.resolve(), pendingLogBatch = null, logTimer, logSending = false, logRetryAfter = 0, logAddedWhileSending = false, logPeerBuild;
function armFailureRetry() {
  logRetryAfter = Date.now() + 60_000;
  // A timer alone disappears when Chrome suspends the MV3 worker.
  void chrome.alarms.create(FAILURE_EXPORT_ALARM, { when: logRetryAfter }).catch(() => {});
}

// Anonymous, bounded local timings. No URLs, job IDs, credentials or native
// export in stable builds; development builds relay timings through the same diagnostic queue.
const startupLogKey = 'vesperStartupTimings';
let startupWrites = Promise.resolve();
function recordStartupTiming(timing, correlation) {
  const build = diagnosticToken(chrome.runtime.getManifest?.()?.version_name || chrome.runtime.getManifest?.()?.version);
  if (!build || !timing) return Promise.resolve();
  const facts = {};
  for (const key of ['dispatchMs', 'probeMs', 'stageMs', 'acceptMs', 'clickToAcceptMs'])
    if (Number.isSafeInteger(timing[key]) && timing[key] >= 0 && timing[key] <= 120000) facts[key] = timing[key];
  if (facts.clickToAcceptMs === undefined) return Promise.resolve();
  if (build.includes('-aaa.')) return recordFailure('startup-timing', 'click-to-accept', undefined, undefined, { ...facts, stage: 'native-accept', caseId: correlation?.caseId, attempt: correlation?.attempt, job: correlation?.job });
  startupWrites = startupWrites.then(async () => {
    const saved = await chrome.storage.local.get(startupLogKey);
    const previous = Array.isArray(saved[startupLogKey]) ? saved[startupLogKey] : [];
    await chrome.storage.local.set({ [startupLogKey]: [...previous.slice(-63), { kind: 'startup-timing', build, utc: Date.now(), facts }] });
  }).catch(() => {});
  return startupWrites;
}

function developmentDiagnosticsEnabled() {
  const manifest = chrome.runtime.getManifest?.();
  return String(manifest?.version_name || manifest?.version || '').includes('-aaa.');
}

function developmentStep(message, sender, page, stage, code, facts = {}, resource) {
  if (!developmentDiagnosticsEnabled() || message.prefetch === true || sender.tab?.incognito
      || !diagnosticCaseId(message.caseId) || !captureAllowed(captureGeneration)
      || matchesNeverCaptureHost({ url:page.href, referrer:sender.url })) return;
  // No URLs beyond the existing route sanitizer, no credentials or payloads.
  void recordFailure('development-step', code, page.href, resource, {
    caseId: diagnosticCaseId(message.caseId), attempt: diagnosticCaseId(message.attempt),
    generation: message.generation, stage, ...facts
  });
}

function recordFailure(kind, code, page, resource, facts = {}) {
  const manifest = chrome.runtime.getManifest?.();
  const build = diagnosticToken(manifest?.version_name || manifest?.version);
  if (!build) return Promise.resolve(null);
  const entry = {
    id: crypto.randomUUID(), utc: Date.now(), build, kind, code: diagnosticToken(code) || 'unknown',
    page: diagnosticRoute(page), resource: diagnosticRoute(resource), facts: diagnosticFacts(facts)
  };
  // Coalesce records already waiting for the serialized storage writer. No
  // additional timer, and each caller still waits for durable persistence.
  if (!pendingLogBatch || pendingLogBatch.entries.length >= 64) {
    const batch = { entries: [], write: null };
    pendingLogBatch = batch;
    batch.write = logWrites.then(async () => {
      if (pendingLogBatch === batch) pendingLogBatch = null;
      const saved = await chrome.storage.local.get(failureLogKey);
      const previous = Array.isArray(saved[failureLogKey]) ? saved[failureLogKey] : [];
      const capacity = developmentDiagnosticsEnabled() ? 2048 : 192;
      let keep;
      if (capacity === 192) keep = [...previous, ...batch.entries].slice(-capacity);
      else {
        // Prefer unacknowledged evidence; report any bounded-queue loss.
        const pending = [...previous.filter(item => !item.exported), ...batch.entries];
        const lost = Math.max(0, pending.length - capacity);
        if (lost) batch.entries.at(-1).facts.dropped = lost;
        const room = Math.max(0, capacity - pending.length);
        keep = [...(room ? previous.filter(item => item.exported).slice(-room) : []), ...pending.slice(-capacity)];
      }
      await chrome.storage.local.set({ [failureLogKey]: keep });
      if (logSending) logAddedWhileSending = true;
      scheduleFailureExport();
      return true;
    }).catch(() => false);
    logWrites = batch.write;
  }
  const batch = pendingLogBatch;
  batch.entries.push(entry);
  return batch.write.then(ok => ok ? entry : null);
}

// Acceptance is not publication. These are observations, never training labels.
function recordAcquisitionEvent(code, page, resource, facts) {
  if (!diagnosticCaseId(facts?.caseId)) return Promise.resolve(null);
  return recordFailure('acquisition', code, page, resource, facts);
}

function scheduleFailureExport() {
  if (!chrome.runtime.getManifest || logTimer || logSending || Date.now() < logRetryAfter) return;
  logTimer = setTimeout(() => {
    logTimer = null;
    void exportPendingFailures();
  }, 500);
}

async function exportPendingFailures() {
  if (logSending) return;
  logSending = true;
  logAddedWhileSending = false;
  const build = chrome.runtime.getManifest?.()?.version_name || chrome.runtime.getManifest?.()?.version;
  const rejectionKey = logPeerBuild ? build + '|' + logPeerBuild : build;
  try {
    for (let batch = 0; batch < 12; batch++) {
      await logWrites;
      const saved = await chrome.storage.local.get(failureLogKey);
      let entries = (Array.isArray(saved[failureLogKey]) ? saved[failureLogKey] : [])
        .filter(entry => !entry.exported && entry.exportRejected !== rejectionKey).slice(0, 16);
      if (!entries.length) return;
      // Allow a cold host handshake and do not let a legacy invalid record
      // poison the rest of the queue. Bisect rejected batches to one entry.
      let reply = await nativeRequest(envelope('browser-diagnostics', { entries }), 10_000);
      while (reply?.code === 'invalid' && entries.length > 1) {
        entries = entries.slice(0, Math.ceil(entries.length / 2));
        reply = await nativeRequest(envelope('browser-diagnostics', { entries }), 10_000);
      }
      const rejected = reply?.code === 'invalid';
      if (!reply?.ok && !rejected) { armFailureRetry(); return; }
      const sent = new Set(entries.map(entry => entry.id));
      const ack = logWrites.then(async () => {
        const current = await chrome.storage.local.get(failureLogKey);
        if (!Array.isArray(current[failureLogKey])) return;
        await chrome.storage.local.set({ [failureLogKey]: current[failureLogKey].map(entry =>
          sent.has(entry.id) ? { ...entry, ...(rejected ? { exportRejected: rejectionKey } : { exported: true }) } : entry) });
      });
      logWrites = ack.catch(() => {});
      await ack;
    }
    // The bounded batch budget may be exhausted by rejected legacy records.
    armFailureRetry();
  } catch {
    armFailureRetry();
  } finally {
    logSending = false;
    if (logAddedWhileSending) scheduleFailureExport();
  }
}
