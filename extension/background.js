// VESPER service worker. Event-driven only: it wakes for a message, a context-menu click, a download the
// user opted to hand off, a media request, or recovery of an unfinished handoff. It holds no native connection.
'use strict';

importScripts('native-session.js', 'vesper-experience.js', 'player-source.js', 'media-evidence.js', 'vesper-intelligence.js',
  'vesper-model.js', 'vesper-inference.js', 'vesper-evidence-graph.js', 'vesper-planner.js', 'vesper-batch-events.js',
  'browser-preferences.js', 'browser-body.js', 'early-download.js', 'diagnostics.js');

const HOST = 'com.vesper.downloader';
const PROTOCOL = 2;
const MAX_SOURCES = 25;
const MAX_MANIFESTS = 6;
const MAX_PLAYBACK_WITNESSES = 24;
const MAX_TOTAL_SOURCES = 200;
const SOURCE_TTL = 10 * 60_000;
const PLAYER_SOURCE_TTL = 60 * 60_000;
const VERIFY_LIMIT = 5;
const VERIFY_DEADLINE_MS = 20_000;
const LOOKUP_HEDGE_MS = 450;
const LOOKUP_REFUSALS = ['browser-context', 'sign-in', 'site-refused', 'source-changed', 'no-media', 'unavailable', 'source-expired', 'blocked', 'rate-limited', 'network'];
const SOCIAL_LOOKUP_STOPS = new Set(['site-refused', 'sign-in', 'browser-context', 'blocked', 'region-restricted', 'protected', 'rate-limited', 'desktop-version-mismatch']);
const MEDIA_BODY_REFUSALS = ['no-media', 'no-reusable-source', 'source-unavailable', 'browser-context', 'unavailable',
  'site-refused', 'source-changed', 'source-expired', 'sign-in', 'unsupported', 'network', 'timeout'];
const mediaLookupOutcome = reply => reply?.ok ? 'ok' : [...MEDIA_BODY_REFUSALS, 'protected', 'blocked', 'region-restricted', 'rate-limited',
  'desktop-version-mismatch', 'host-missing', 'app-unavailable', 'host-error'].includes(reply?.code) ? reply.code : 'other';
const mediaLookupTrace = reply => Number.isInteger(reply?.data?.status)
  ? mediaLookupOutcome(reply) + ':' + reply.data.status : mediaLookupOutcome(reply);
const MANIFEST_WATCH_MS = 15 * 60_000;
const MAX_WATCHED_TABS = 16;
const SOURCE_EXPIRY_ALARM = 'vesper-media-sources';
const browserPreferencesReady = VesperBrowserPreferences.migrate().catch(() => {});

// native messaging

// Requests share one multiplexed native connection (native-session.js). Older hosts that do not
// understand sessions are detected by the handshake and get one process per message, as before.
function nativeRequest(message, timeoutMs = 330000) {
  return VesperNativeSession.request(HOST, message, timeoutMs).then(reply => {
    if (message.type === 'hello' && reply?.ok) {
      logRetryAfter = 0;
      if (typeof reply.data?.build === 'string' && reply.data.build.length <= 128) logPeerBuild = reply.data.build;
      scheduleFailureExport();
    }
    return reply;
  });
}

const envelope = (type, extra = {}) => ({ v: PROTOCOL, id: crypto.randomUUID(), type, ...extra });

const discoveryCancelled = () => ({ok:false,code:'cancelled',message:'Media discovery was cancelled.'});
async function cancellableDiscoveryRequest(request, timeout, signal) {
  if (signal?.aborted) return discoveryCancelled();
  let cancellation;
  const cancel = () => {
    cancellation ??= nativeRequest(envelope('media-discovery-cancel', {operationId:request.id}), 5000).catch(() => null);
  };
  signal?.addEventListener('abort', cancel, {once:true});
  try {
    const reply = await nativeRequest(request, timeout);
    if (!signal?.aborted) return reply;
    await cancellation;
    return discoveryCancelled();
  } finally { signal?.removeEventListener('abort', cancel); }
}
async function useBrowserSignIn() {
  const { useSignIn } = await chrome.storage.sync.get({ useSignIn: true });
  return useSignIn === true;
}

// Keep only opaque receipt capabilities, not file names, URLs or body bytes.
// A service worker restart must not turn a lost finish reply into another copy.
const BODY_RECEIPTS = 'vesperBodyReceiptsV1';
let bodyReceiptWrites = Promise.resolve();
function bodyScope(sender) {
  if (sender?.tab?.incognito || sender?.id !== chrome.runtime.id) return null;
  return VesperIntelligence.safeScope({tabId: sender?.tab?.id, frameId: sender?.frameId ?? 0, documentId: sender?.documentId});
}
async function rememberBodyReceipt(transferId, sender, correlation) {
  const scope = bodyScope(sender);
  if (!scope) throw new Error('Invalid browser copy scope');
  const write = bodyReceiptWrites.catch(() => {}).then(async () => {
    const stored = (await chrome.storage.session.get(BODY_RECEIPTS))[BODY_RECEIPTS];
    const now = Date.now();
    const entries = (Array.isArray(stored) ? stored : []).filter(entry => entry.expires > now);
    entries.push({transferId, scope, ...acquisitionCorrelation(correlation), expires: now + 2 * 60 * 60_000});
    await chrome.storage.session.set({[BODY_RECEIPTS]: entries.slice(-64)});
  });
  bodyReceiptWrites = write;
  await write;
}
async function bodyReceiptStatus(message, sender) {
  const scope = bodyScope(sender);
  const id = message.transferId;
  if (!scope || typeof id !== 'string' || !/^[a-f0-9-]{36}$/i.test(id))
    return {ok:false,code:'missing'};
  await bodyReceiptWrites.catch(() => {});
  const stored = (await chrome.storage.session.get(BODY_RECEIPTS))[BODY_RECEIPTS];
  const entry = Array.isArray(stored) && stored.find(entry => entry.transferId === id
      && entry.scope === scope && entry.expires > Date.now());
  if (!entry)
    return {ok:false,code:'missing'};
  return nativeRequest(envelope('browser-body', {operation:'status',transferId:id,origin:new URL(sender.url).origin + '/',...acquisitionCorrelation(entry)}), 8000);
}

// A native port exists only during an explicit browser-body copy. No new
// permission, cookie export, or connection to the desktop while idle.
chrome.runtime.onConnect?.addListener(port => {
  if (port.name !== VesperBrowserBody.PORT) return;
  if (port.sender?.id !== chrome.runtime.id || !VesperBrowserBody.relay(port, {
    nativeHost: HOST, makeId: () => crypto.randomUUID(),
    connectNative: host => chrome.runtime.connectNative(host),
    rememberReceipt: rememberBodyReceipt,
    async stream(message, sender, options) {
      const reply = await browserBodyMediaProof(message.player, sender, { worker: true });
      if (!reply.ok || !reply.data.workerFetch) throw new Error(reply.message || 'No verified browser file is available.');
      if (!VesperBrowserBody.sameMediaProof(message.proof, reply.data))
        throw Object.assign(new Error('The selected browser file changed. Refresh the formats.'), {code:'source-changed'});
      if (reply.data.credentials === 'include' && !await signInEnabled())
        throw new Error('Browser sign-in was disabled; refresh the formats.');
      return VesperBrowserBody.streamFromWorker({
        ...options, proof: reply.data, title: message.title,
        origin: new URL(sender.url).origin,
        nativeHost: HOST, connectNative: host => chrome.runtime.connectNative(host),
        makeId: () => crypto.randomUUID()
      });
    },
    canBegin: async (sender, automatic) => {
      if (!automatic)
        return await refreshNeverCaptureHosts() && !matchesNeverCaptureHost({ url: sender.url });
      const generation = captureGeneration;
      return await captureCanBegin(generation) && await refreshNeverCaptureHosts()
        && await captureCanBegin(generation) && !matchesNeverCaptureHost({ url: sender.url });
    }
  })) port.disconnect();
});

const SITE_CAPTURE_RULES_KEY = 'vesperSiteNeverCaptureHosts';
const SITE_POLICY_TIMEOUT = 15_000;
let siteNeverCaptureHosts = new Set();
let siteRulesLoaded = chrome.storage.local.get(SITE_CAPTURE_RULES_KEY).then(async saved => {
  const hosts = normalizeNeverCaptureHosts(saved[SITE_CAPTURE_RULES_KEY]);
  siteNeverCaptureHosts = new Set(hosts);
}).catch(() => {});
let siteRulesRefresh = null;
let siteRulesCacheWrites = Promise.resolve();

function normalizeRuleHost(value) {
  if (typeof value !== 'string' || value.length > 253) return null;
  const text = value.trim().replace(/\.+$/, '');
  if (!text || /[\\/@?#*\s]/.test(text)
      || text.startsWith('[') !== text.endsWith(']')) return null;
  try {
    const host = text.includes(':') && !text.startsWith('[') ? `[${text}]` : text;
    const parsed = new URL(`https://${host}/`);
    if (parsed.username || parsed.password || parsed.port || parsed.pathname !== '/' || parsed.search || parsed.hash) return null;
    return parsed.hostname.toLowerCase().replace(/^\[|\]$/g, '').replace(/\.$/, '') || null;
  } catch { return null; }
}

function normalizeNeverCaptureHosts(value) {
  if (!Array.isArray(value) || value.length > 100) return null;
  const hosts = [];
  for (const host of value) {
    const normalized = normalizeRuleHost(host);
    if (!normalized) return null;
    if (!hosts.includes(normalized)) hosts.push(normalized);
  }
  return hosts;
}

async function cacheNeverCaptureHosts(reply) {
  const hosts = normalizeNeverCaptureHosts(reply?.data?.siteRules?.neverCaptureHosts);
  if (reply?.ok !== true || !hosts) return false;
  const write = siteRulesCacheWrites.then(async () => {
    await siteRulesLoaded;
    // The native reply remains the authority. Write to disk only when its
    // current host rules differ from the list already loaded or saved.
    if (hosts.length !== siteNeverCaptureHosts.size || hosts.some(host => !siteNeverCaptureHosts.has(host))) {
      await chrome.storage.local.set({ [SITE_CAPTURE_RULES_KEY]: hosts });
      siteNeverCaptureHosts = new Set(hosts);
    }
    return true;
  });
  siteRulesCacheWrites = write.catch(() => {});
  return write;
}

async function refreshNeverCaptureHosts() {
  await siteRulesLoaded;
  if (siteRulesRefresh) return siteRulesRefresh;
  siteRulesRefresh = (async () => {
    try {
      const reply = await nativeRequest(envelope('hello'), SITE_POLICY_TIMEOUT);
      return await cacheNeverCaptureHosts(reply);
    } catch { return false; }
  })().finally(() => { siteRulesRefresh = null; });
  return siteRulesRefresh;
}

function matchesNeverCaptureHost(item) {
  for (const address of [item?.referrer, item?.url, item?.finalUrl]) {
    try {
      const candidate = new URL(address);
      if (candidate.protocol === 'http:' || candidate.protocol === 'https:') {
        const host = normalizeRuleHost(candidate.hostname);
        if (host && siteNeverCaptureHosts.has(host)) return true;
      }
    } catch { /* Invalid sources have no site host to compare. */ }
  }
  return false;
}

async function captureSiteDecision(item, signedIn) {
  await siteRulesLoaded;
  // Unsigned capture checks live rules in the same native call that stages the transfer.
  // Refresh a cached block so removing a site rule takes effect without an extension restart.
  if (!signedIn && !matchesNeverCaptureHost(item)) return 'allowed';
  if (!(await refreshNeverCaptureHosts())) return 'policy-unavailable';
  return matchesNeverCaptureHost(item) ? 'site-rule' : 'allowed';
}

// submission (durable and idempotent)

// Pending signed URLs are short-lived and kept in session storage only.
const PENDING_TTL_MS = 30 * 60_000;
const MAX_PENDING = 50;
let pendingWrites = Promise.resolve();

function prunePending(pending) {
  const now = Date.now();
  for (const [id, entry] of Object.entries(pending)) {
    if (!Number.isFinite(entry?.at) || entry.at > now + 60_000 || now - entry.at > PENDING_TTL_MS
        || !Array.isArray(entry.request?.items)) delete pending[id];
  }
  while (Object.keys(pending).length > MAX_PENDING) {
    const oldest = Object.entries(pending).sort((a, b) => a[1].at - b[1].at)[0]?.[0];
    if (oldest === undefined) break;
    delete pending[oldest];
  }
  return pending;
}

// Move pre-update entries out of persistent storage and remove any stored cookie headers.
const pendingReady = (async () => {
  const [legacy, session] = await Promise.all([
    chrome.storage.local.get('pending'), chrome.storage.session.get('pending')
  ]);
  const pending = prunePending({ ...(legacy.pending || {}), ...(session.pending || {}) });
  for (const entry of Object.values(pending)) {
    if (entry.request.authorized === true) entry.requiresSignIn = true;
    entry.request.authorized = false;
    entry.request.items = entry.request.items.map(stripSecrets);
  }
  await chrome.storage.session.set({ pending });
  await chrome.storage.local.remove('pending');
})();

function readPending() {
  return pendingReady.then(async () => {
    return prunePending({ ...(await chrome.storage.session.get('pending')).pending });
  });
}
function changePending(change) {
  const write = pendingWrites.then(async () => {
    await pendingReady;
    const pending = { ...(await chrome.storage.session.get('pending')).pending };
    const originalCount = Object.keys(pending).length;
    prunePending(pending);
    if (!change && Object.keys(pending).length === originalCount) return pending;
    change?.(pending);
    prunePending(pending);
    await chrome.storage.session.set({ pending });
    await updateBadge(pending).catch(() => {});
    return pending;
  });
  pendingWrites = write.catch(() => {});
  return write;
}

async function submit(items, mode, { authorized = false, review = false, correlation } = {}) {
  const request = envelope(review ? 'batch-review' : 'submit', { mode: mode || await VesperBrowserPreferences.readDownloadAction(), items, authorized, ...acquisitionCorrelation(correlation) });
  await changePending(pending => {
    pending[request.id] = { request: { ...request, authorized: false, items: items.map(stripSecrets) },
      at: Date.now(), requiresSignIn: authorized };
  });
  return sendSubmission(request);
}

async function sendSubmission(request) {
  const reply = await nativeRequest(request);
  if (reply.ok || reply.code === 'duplicate' || reply.code === 'cancelled') {
    await changePending(pending => { delete pending[request.id]; });
  }
  return reply;
}

function stripSecrets(item) {
  const { cookie, authorization, ...safe } = item;
  return safe;
}

async function retryPending(id) {
  if (typeof id === 'string' && id.startsWith('early-')) return earlyReceiptStatus(id);
  const pending = await readPending();
  const entry = pending[id];
  if (!entry) return { ok: false, code: 'gone', message: 'That request is no longer pending.' };
  if (entry.chromeDownloadId !== undefined) {
    await changePending(entries => { delete entries[id]; });
    return { ok: false, code: 'gone', message: 'Chrome kept this download. Check Chrome for the file.' };
  }
  if (entry.requiresSignIn) return { ok: false, code: 'sign-in-context', message: 'Return to the original page to retry this download.' };
  // Preserve the idempotent native request ID; only the retry attempt changes.
  const correlation = acquisitionCorrelation(entry.request);
  return sendSubmission({ ...entry.request, ...(correlation.caseId ? { attemptId: crypto.randomUUID() } : {}) });
}

async function updateBadge(pending) {
  pending ??= await readPending();
  const count = Object.keys(pending).length;
  await chrome.action.setBadgeBackgroundColor({ color: '#B25247' });
  await chrome.action.setBadgeText({ text: count ? '!' : '' });
}

// Without a public-suffix list, only an exact host match is treated as same-site.
// This may withhold some valid cookies, but it cannot send Strict cookies across uncertain site boundaries.
function isSameSite(targetUrl, initiatorUrl) {
  try {
    const target = new URL(targetUrl), initiator = new URL(initiatorUrl);
    return target.protocol === initiator.protocol && target.hostname === initiator.hostname;
  } catch { return false; }
}

// Only the cookies Chrome itself would attach. Every caller is something the user started at the top level
// (a clicked link, a download Chrome already began), so Lax cookies go along. SameSite=Strict cookies are for
// requests that come from the cookie's own site, so a link on another site never gets them.
async function signInCookies(url, initiatorUrl, { frame, userGesture = true } = {}) {
  let storeId;
  if (frame && chrome.cookies.getAllCookieStores) {
    const stores = await chrome.cookies.getAllCookieStores();
    storeId = stores.find(store => store.tabIds.includes(frame.tabId))?.id;
    if (!storeId) return []; // Never read another profile's cookies when a frame was supplied.
  }
  const query = { url, ...(storeId ? { storeId } : {}) };
  const plain = chrome.cookies.getAll(query);
  const partitioned = frame && chrome.cookies.getPartitionKey ? (async () => {
    try {
      const { partitionKey } = await chrome.cookies.getPartitionKey(frame);
      if (partitionKey?.topLevelSite) return await chrome.cookies.getAll({ ...query, partitionKey });
    } catch { /* Detached frames cannot authorize a partition. Unpartitioned cookies remain scoped. */ }
    return [];
  })() : [];
  const [regular, isolated] = await Promise.all([plain, partitioned]);
  const cookies = [...regular, ...isolated];
  const fromSameSite = isSameSite(url, initiatorUrl);
  const seen = new Set();
  return cookies.filter(cookie => {
    if (cookie.sameSite === 'strict' && !fromSameSite) return false;
    if (cookie.sameSite !== 'no_restriction' && !fromSameSite && !userGesture) return false;
    const key = JSON.stringify([cookie.name, cookie.domain, cookie.path, cookie.partitionKey]);
    if (seen.has(key)) return false;
    seen.add(key); return true;
  });
}

async function signInEnabled() {
  return await useBrowserSignIn() && await chrome.permissions.contains({ permissions: ['cookies'] }).catch(() => false);
}

async function withSignIn(items, context = {}) {
  const safe = items.map(stripSecrets);
  if (context.incognito || !await signInEnabled()) return { items: safe, authorized: false };
  const enriched = [], scopedCredentials = [];
  for (const item of safe) {
    let allowed = false;
    try {
      const target = new URL(item.url);
      allowed = target.protocol === 'https:' && !target.username && !target.password
        && (!context.mediaPicker || context.userGesture && context.frame
          && target.origin === new URL(item.referer).origin);
    } catch {}
    if (!allowed) {
      enriched.push(item);
      continue;
    }
    let cookie;
    try {
      const matches = await signInCookies(item.url, item.referer, context);
      const usable = context.mediaPicker ? matches.filter(cookie => cookie.path === '/') : matches;
      const header = usable.map(c => `${c.name}=${c.value}`).join('; ');
      if (header && header.length <= 8192 && !/[\r\n\0]/.test(header)) cookie = header;
      // A path-limited page session must not become an origin-wide cookie.
      // Reuse the same lookup only for the actual current document, through
      // the existing native exact-path credential contract.
      if (context.mediaPicker && context.frame?.documentId && context.pageScope
          && VesperPlayerSource.http(item.url)?.href === VesperPlayerSource.http(context.pageScope)?.href
          && matches.some(c=>typeof c.path==='string' && c.path!=='/')) {
        const target = VesperPlayerSource.http(item.url);
        const scoped = matches.filter(c=>typeof c.path==='string' && c.path.startsWith('/')
          && (target.pathname===c.path || target.pathname.startsWith(c.path)
            && (c.path.endsWith('/') || target.pathname[c.path.length]==='/')));
        const exactHeader = scoped.map(c=>`${c.name}=${c.value}`).join('; ');
        if (exactHeader && exactHeader!==cookie && exactHeader.length<=8192 && !/[\r\n\0]/.test(exactHeader))
          scopedCredentials.push({url:target.origin+target.pathname,cookie:exactHeader});
      }
    } catch {}
    enriched.push(cookie ? { ...item, cookie } : item);
  }
  return { items: enriched, authorized: enriched.some(item => item.cookie !== undefined),
    ...(scopedCredentials.length ? {scopedCredentials} : {}) };
}

async function collectHostCredentials(urls, pageUrl, sender) {
  if (sender?.tab?.incognito || !await signInEnabled()) return [];
  const frame = Number.isInteger(sender?.tab?.id) ? {
    tabId: sender.tab.id, frameId: sender.frameId ?? 0,
    ...(sender.documentId ? { documentId: sender.documentId } : {})
  } : undefined;
  if (!frame) return [];
  const byPath = new Map();
  for (const raw of urls.slice(0, 16)) {
    const parsed = VesperPlayerSource.http(raw);
    if (!parsed || parsed.protocol !== 'https:') continue;
    const scope = parsed.origin + parsed.pathname;
    if (byPath.has(scope)) continue;
    try {
      const matches = await signInCookies(parsed.href, pageUrl, { frame, userGesture: false });
      const header = matches.map(c => `${c.name}=${c.value}`).join('; ');
      if (header && header.length <= 8192 && !/[\r\n\0]/.test(header))
        byPath.set(scope, { url: scope, cookie: header });
    } catch {}
    if (byPath.size >= 12) break;
  }
  return [...byPath.values()];
}

// media sources per tab (kept in session storage)

const SEGMENT = /\.(ts|m4s|aac|vtt|webvtt|cmfv|cmfa|key)(\?|$)/i;
const DIRECT = /\.(mp4|webm|m4v|mov|mkv|mp3|m4a|flac|wav|ogg|opus)(\?|$)/i;
const sourceWrites = new Map();
const mediaLookups = new Map();
const sourceSelections = new Map();
const formatSessions = new Map();
// Internal provenance follows cached replies without exposing guard data to content scripts.
const formatReplyEvidence = new WeakMap();
const formatSessionsKey = 'vesperFormatSessions';
let formatSessionWrites = Promise.resolve();
const formatSessionsReady = chrome.storage.session.get(formatSessionsKey).then(({ [formatSessionsKey]: saved }) => {
  for (const [token, entry] of (Array.isArray(saved) ? saved : []).slice(-64))
    if (/^[a-f0-9]{32}$/i.test(token) && /^[a-f0-9]{64}$/.test(entry?.scope || '')
        && Number.isSafeInteger(entry.tab) && Number.isFinite(entry.expires) && entry.expires > Date.now())
      formatSessions.set(token, entry);
}).catch(() => {});

async function formatScope(message, sender) {
  const page = mediaPage(message, sender);
  if (!page || !Number.isSafeInteger(sender.tab?.id) || typeof sender.documentId !== 'string'
      || !sender.documentId || sender.documentId.length > 128
      || typeof message.playerKey !== 'string' || !/^player-\d{1,12}$/.test(message.playerKey)
      || !Number.isSafeInteger(message.generation) || message.generation < 0
      || typeof message.playerUrl !== 'string' || message.playerUrl.length > 4096) return null;
  const bytes = new TextEncoder().encode(JSON.stringify([sender.tab.id, sender.frameId ?? 0,
    sender.documentId, page.href, message.playerKey, message.generation, message.playerUrl]));
  const digest = await crypto.subtle.digest('SHA-256', bytes);
  return [...new Uint8Array(digest)].map(byte => byte.toString(16).padStart(2, '0')).join('');
}

function persistFormatSessions() {
  const now = Date.now();
  for (const [token, entry] of formatSessions) if (entry.expires <= now) formatSessions.delete(token);
  while (formatSessions.size > 64) formatSessions.delete(formatSessions.keys().next().value);
  const write = formatSessionWrites.then(() => chrome.storage.session.set({ [formatSessionsKey]: [...formatSessions] }));
  formatSessionWrites = write.catch(() => {});
  return write;
}

const expiredFormats = () => ({ ok: false, code: 'expired-selection', message: 'Refresh the formats for the current video.' });

async function evidenceDigest(value) {
  const digest = await crypto.subtle.digest('SHA-256', new TextEncoder().encode(value));
  return [...new Uint8Array(digest)].map(byte => byte.toString(16).padStart(2, '0')).join('');
}

// Persist only digests of the admitted resource set, not signed URLs.
function evidenceSignature(item) {
  const url = VesperPlayerSource.http(item.url);
  // A range is a location within a representation, not its identity.
  // Only a strong validator and known full extent justify ignoring its bounds.
  if (item.kind === 'direct' && url && !isPartialMediaUrl(url)
      && !item.querySlice && !item.unexpectedRange && !item.conflictingValidator
      && typeof item.validator === 'string' && /^"[^"\x00-\x20\x7f]{1,254}"$/.test(item.validator)
      && Number.isSafeInteger(item.bytes) && item.bytes > 0 && item.bytes <= MAX_MEDIA_RANGE_LENGTH
      && (item.wholeRepresentation === true || item.rangeResource === true
        && Number.isSafeInteger(item.rangeStart) && Number.isSafeInteger(item.rangeEnd)
        && item.rangeStart >= 0 && item.rangeEnd >= item.rangeStart && item.rangeEnd < item.bytes)) {
    return JSON.stringify(['strong-representation', item.url, item.kind, item.validator, item.bytes, item.mime]);
  }
  return JSON.stringify([item.url, item.kind, item.validator, item.bytes, item.mime,
    item.rangeResource === true, item.querySlice === true, item.rangeStart, item.rangeEnd,
    item.minimumLength, item.wholeRepresentation === true, item.unexpectedRange === true]);
}

// A native whole-object proof survives range progression and observation-ring
// eviction. This applies only to an explicitly confirmed, scoped source.
async function pinnedObjectEvidence(selection) {
  const proof = selection.objectProof;
  if (!selection.independentObject || !proof || !Number.isFinite(proof.expiresAt)
      || proof.expiresAt <= Date.now() || !Array.isArray(proof.resources)
      || !/^[a-f0-9]{64}$/i.test(proof.fingerprint || '')) return null;
  const members = [];
  for (const item of selection.group || [selection]) {
    const url = byteSliceFamily(item.url);
    if (!url || url !== item.url || !isRangedMediaCandidate(item)) return null;
    const digest = await evidenceDigest(url);
    const resource = proof.resources.find(value => value?.urlDigest?.toLowerCase() === digest);
    if (!resource || !Number.isSafeInteger(resource.bytes) || resource.bytes <= 0
        || resource.bytes > MAX_MEDIA_RANGE_LENGTH || (item.bytes != null && item.bytes !== resource.bytes)
        || (item.minimumLength || 0) > resource.bytes) return null;
    members.push({digest, bytes:resource.bytes, mime:item.mime, validator:item.validator ?? null});
  }
  if (!members.length || members.length > 5) return null;
  return {kind:'pinned-observed', members, expiresAt:proof.expiresAt, redirectDigest:selection.redirectDigest,
    independentObject:true, independentDirect:selection.independentDirect === true,
    independentControlled:selection.independentControlled !== false,
    independentSinglePlayer:selection.independentSinglePlayer === true,
    independentWorker:selection.independentWorker === true,
    ...(selection.payloadWitnesses?.length ? {payloadWitnesses:selection.payloadWitnesses} : {})};
}

function recentParents(sources, documentId, frame, changedAt, now) {
  return sources.filter(item=>item.documentId===documentId&&(item.frameId??0)===frame
    && ['hls','dash'].includes(item.kind)&&item.seen>=Math.max(now-sourceLifetime(item),changedAt-15000)
    && item.seen<=now+1000&&(VesperEvidenceGraph.expiresAt(item.url)??Infinity)>now);
}
const parentSetDigest = sources => evidenceDigest(JSON.stringify(sources.map(item=>
  [evidenceSignature(item),item.conflictingValidator===true]).sort()));

async function formatEvidence(selection, selectedEvidence) {
  if (selection.postDeclaration) return { kind:'post-declaration', postDigest:selection.postDigest,
    independentObject:true, independentDirect:selection.independentDirect === true,
    independentControlled:selection.independentControlled !== false, independentSinglePlayer:true, signed:true, postEvidence:selection.postEvidence,
    postChangedAt:selection.postChangedAt };
  if (selection.workerDeclaration) return { kind: 'worker-declaration', digest: await evidenceDigest(selection.url) };
  if (selection.workerObserved) return { kind: 'worker-observed', digest: await evidenceDigest(selection.workerEvidence),
    changedAt: selection.workerChangedAt, player: selection.workerPlayerFacts };
  return { kind: 'observed', redirectDigest:selection.redirectDigest,
    ...(selection.payloadWitnesses?.length ? {payloadWitnesses:selection.payloadWitnesses} : {}), ...(selection.parentWitnesses ? {parentWitnesses:selection.parentWitnesses,parentFacts:selection.playerFacts,
      parentSet:selection.parentSet,parentChangedAt:selection.parentChangedAt} : {}), ...(selection.independentObject ? {independentObject:true, independentDirect:selection.independentDirect === true, independentControlled:selection.independentControlled !== false, independentSinglePlayer:selection.independentSinglePlayer === true, independentWorker:selection.independentWorker === true} : {}), members: await Promise.all(selectedEvidence.map(async item => ({
    digest: await evidenceDigest(evidenceSignature(item)), seen: item.seen
  }))) };
}

async function matchesFormatEvidence(guard, message, sender) {
  if (!guard || typeof guard.kind !== 'string') return false;
  if (guard.payloadWitnesses?.length) {
    const current=playbackWitnesses(message.playerPayloadFingerprints,16);
    if (!guard.payloadWitnesses.every(value=>current.includes(value))) return false;
  }
  if (message.serviceWorkerPlayback === true && guard.kind !== 'independent-post'
      && !(guard.independentObject && (!!VesperPlayerSource.http(message.playerUrl) === (guard.independentDirect === true)))) return false;
  if (guard.independentObject && ((message.serviceWorkerPlayback === true) !== (guard.independentControlled !== false) || sender.tab?.incognito
      || (!!VesperPlayerSource.http(message.playerUrl) !== (guard.independentDirect === true))
      || guard.independentSinglePlayer && message.multiplePlayers !== false
      || guard.independentWorker && (message.workerMediaSource !== true || message.multiplePlayers !== false))) return false;

  if (guard.parentWitnesses) {
    const current = playbackWitnesses(message.playerResourceFingerprints);
    const facts = VesperMediaEvidence.playerFacts(message.playerFacts);
    if (!facts.durationSeconds || facts.live === true || !facts.kind || facts.kind !== guard.parentFacts?.kind
        || !VesperMediaEvidence.matchesPlayback(facts,guard.parentFacts) || message.workerMediaSource===true
        || !Array.isArray(guard.parentWitnesses)||guard.parentWitnesses.length>12
        || !guard.parentWitnesses.some(digest=>current.includes(digest))) return false;
  }
  if (guard.signed && (sender.tab?.incognito || !await signInEnabled())) return false;
  if (sender.tab?.incognito && guard.kind.startsWith('worker-')) return false;
  if (!await refreshNeverCaptureHosts() || matchesNeverCaptureHost({url:mediaPage(message, sender)?.href,referrer:sender.url})) return false;
  if (guard.redirectDigest) {
    const redirect=await currentMediaRedirect(message,sender);
    if (!redirect || await evidenceDigest(redirect.target)!==guard.redirectDigest) return false;
  }
  if (guard.kind === 'post-declaration') {
    const page = mediaPage(message, sender);
    if (!page || !await signInEnabled()) return false;
    const state = await tabState(sender.tab.id);
    for (const url of postDeclarationUrls(message,sender,page)) {
      if (matchesNeverCaptureHost({url,referrer:sender.url}) || await evidenceDigest(url)!==guard.postDigest) continue;
      if (guard.postChangedAt != null && message.mediaChangedAt !== guard.postChangedAt) return false;
      const candidate=declaredPostCandidate(url,state.sources,sender,guard.postChangedAt);
      return !!candidate && await evidenceDigest(evidenceSignature(candidate))===guard.postEvidence;
    }
    return false;
  }
  if (guard.kind === 'independent-post')
    return message.serviceWorkerPlayback === true
      && (guard.directPost === true ? !!VesperPlayerSource.http(message.playerUrl) && message.multiplePlayers === false : !VesperPlayerSource.http(message.playerUrl))
      && VesperPlayerSource.identity(mediaPage(message, sender)?.href) === guard.identity;
  if (guard.kind === 'page') {
    const url = VesperPlayerSource.http(message.playerUrl);
    if ((url && matchesNeverCaptureHost({url:url.href,referrer:sender.url}))
        || (guard.expiresAt != null && guard.expiresAt <= Date.now())) return false;
    if (!url || !sender.documentId) return !guard.currentResource;
    const state = await tabState(sender.tab.id);
    const current = state.sources.find(item => item.url === url.href && item.documentId === sender.documentId
      && (item.frameId ?? 0) === (sender.frameId ?? 0));
    if (current?.conflictingValidator) return false;
    return !guard.currentResource || !!current
      && await evidenceDigest(evidenceSignature(current)) === guard.currentResource;
  }
  if (guard.kind === 'worker-declaration') {
    const url = VesperPlayerSource.http(message.manifestUrl);
    return message.workerMediaSource === true && !!url && await evidenceDigest(url.href) === guard.digest
      && !matchesNeverCaptureHost({url:url.href,referrer:sender.url});
  }
  const now = Date.now(), frame = sender.frameId ?? 0;
  const state = await tabState(sender.tab.id);
  if (guard.parentWitnesses) {
    const parents=recentParents(state.sources,sender.documentId,frame,guard.parentChangedAt,now);
    if(!parents.length||parents.length>2||await parentSetDigest(parents)!==guard.parentSet) return false;
  }
  if (guard.kind === 'worker-observed') {
    if (message.workerMediaSource !== true || message.manifestUrl || message.multiplePlayers !== false) return false;
    const sources = workerObservedCandidates(state.sources, sender.documentId, frame, guard.changedAt, now, guard.player);
    return !!sources && await evidenceDigest(workerCandidateSnapshot(sources)) === guard.digest
      && sources.every(source => !matchesNeverCaptureHost({url:source.url,referrer:sender.url}));
  }
  if (guard.kind === 'pinned-observed') {
    if (!guard.independentObject || !Number.isFinite(guard.expiresAt) || guard.expiresAt <= now
        || !Array.isArray(guard.members) || !guard.members.length || guard.members.length > 5) return false;
    for (const source of state.sources) {
      if (source.documentId !== sender.documentId || (source.frameId ?? 0) !== frame) continue;
      const family = byteSliceFamily(source.url);
      if (!family) continue;
      const digest = await evidenceDigest(family);
      const member = guard.members.find(item => item.digest === digest);
      if (!member) continue;
      if (source.conflictingValidator || source.unexpectedRange
          || source.validator && source.validator !== member.validator
          || source.mime && source.mime !== member.mime
          || !source.querySlice && source.bytes != null && source.bytes !== member.bytes
          || Number.isSafeInteger(source.rangeEnd) && source.rangeEnd >= member.bytes
          || matchesNeverCaptureHost({url:source.url,referrer:sender.url})) return false;
    }
    return true;
  }
  if (guard.kind !== 'observed' || !Array.isArray(guard.members) || !guard.members.length || guard.members.length > MAX_SOURCES) return false;
  const sources = await Promise.all(state.sources.filter(source => source.documentId === sender.documentId
    && (source.frameId ?? 0) === frame && Number.isFinite(source.seen) && source.seen <= now + 1000
    && source.seen >= now - (source.kind === 'direct' ? 120_000 : sourceLifetime(source))
    && !source.conflictingValidator && !matchesNeverCaptureHost({url:source.url,referrer:sender.url})
    && (VesperEvidenceGraph.expiresAt(source.url) ?? Infinity) > now)
    .map(async source => ({digest: await evidenceDigest(evidenceSignature(source)), seen: source.seen})));
  return guard.members.every(member => sources.some(source => source.digest === member.digest && source.seen >= member.seen));
}

async function bindFormatSession(reply, message, sender, evidence = formatReplyEvidence.get(reply)) {
  const token = reply?.data?.mediaSession;
  if (!reply?.ok || !reply.data?.choices?.length || !/^[a-f0-9]{32}$/i.test(token || '')
      || message.prefetch === true || !sender.tab) return reply;
  const scope = await formatScope(message, sender);
  await generationFencesReady;
  if(generationRevoked(message,sender))return expiredFormats();
  // A result from an older content script can still be displayed, but must
  // not authorize a native submission without a scoped selection.
  if (!scope) return reply;
  if (!evidence) return expiredFormats();
  await formatSessionsReady;
  const old = formatSessions.get(token);
  if (old && old.expires > Date.now() && old.scope !== scope) return expiredFormats();
  // Keep the binding long enough to resolve a lost acknowledgement after the
  // desktop session expires. The desktop still decides whether it can submit.
  if (old?.evidence && JSON.stringify(old.evidence) !== JSON.stringify(evidence)) return expiredFormats();
  if (reply.data.speculativeMedia === true && !old) {
    // Promotion is a status-only request: it cannot submit or activate VESPER.
    const promoted = await nativeRequest(envelope('media-session-promote', {mediaSession:token}), 5000);
    if (!promoted?.ok) {
      for (const [key, entry] of mediaPrefetchCache)
        if (entry.reply?.data?.mediaSession === token) mediaPrefetchCache.delete(key);
      for (const [key, entry] of recentPageLookups)
        if (entry.reply?.data?.mediaSession === token) recentPageLookups.delete(key);
      return expiredFormats();
    }
    const concurrent = formatSessions.get(token);
    if (concurrent && (concurrent.scope !== scope || JSON.stringify(concurrent.evidence) !== JSON.stringify(evidence)))
      return expiredFormats();
    if (!await matchesFormatEvidence(evidence, message, sender)) return expiredFormats();
  }
  if(generationRevoked(message,sender))return expiredFormats();
  formatSessions.set(token, { scope, tab: sender.tab.id, expires: Date.now() + 600_000, ...(evidence ? { evidence } : {}) });
  await persistFormatSessions();
  return generationRevoked(message,sender)?expiredFormats():reply;
}


// Source choices normally live in the worker heap. A short session lease can
// restore simple independently observed, unsigned choices after worker sleep.
// Store only digests and the native opaque session's display metadata, never
// raw page/player/source URLs, titles, credentials or authorization material.
const sourceLeases = new Map();
const sourceLeasesKey = 'vesperSourceLeases';
let sourceLeaseWrites = Promise.resolve();
const sourceLeaseDigest = value => typeof value === 'string' && /^[a-f0-9]{64}$/i.test(value);
const sourceLeaseToken = value => typeof value === 'string' && /^[a-f0-9-]{36}$/i.test(value);

function sourceLeaseReply(reply) {
  const data = reply?.data;
  if (!reply?.ok || !/^[a-f0-9]{32}$/i.test(data?.mediaSession || '')
      || !Array.isArray(data.choices) || !data.choices.length || data.choices.length > 64) return null;
  const clean = {};
  for (const key of ['mediaSession','formatsExpireAt','deliveryFingerprint','deliveryRecipeFingerprints',
    'deliveryTrackFingerprint','duration','isLive','height','videoHeight','hasVideo','hasAudio',
    'choices','originalChoices','audioM4a','audioOutputs','more','audioTracks','subtitleOptions',
    'playbackVideoSamples','playbackAudioSamples','playbackMatches','playbackCatalogueComplete',
    'playbackWitnesses','hasMoreUnverifiedFormats','speculativeMedia'])
    if (data[key] !== undefined) clean[key] = data[key];
  const encoded = JSON.stringify(clean);
  if (encoded.length > 32768 || /(?:https?:|blob:|data:|file:|cookie|authorization|credential)/i.test(encoded)) return null;
  return {ok:true,data:JSON.parse(encoded)};
}

function sourceLeaseContext(selection) {
  if (!selection || selection.signed !== false || selection.group || selection.sliceEvidence || selection.objectProof
      || selection.postDeclaration || selection.workerDeclaration || selection.workerObserved || selection.independentWorker
      || !Number.isFinite(selection.seen) || !['hls','dash','direct'].includes(selection.kind)) return null;
  const context = {signed:false};
  for (const key of ['independentObject','independentDirect','independentControlled','independentSinglePlayer','anonymousSampleOnly'])
    if (typeof selection[key] === 'boolean') context[key] = selection[key];
  context.playerFacts = VesperMediaEvidence.playerFacts(selection.playerFacts || {});
  if (selection.redirectDigest !== undefined) {
    if (!sourceLeaseDigest(selection.redirectDigest)) return null;
    context.redirectDigest = selection.redirectDigest;
  }
  if (selection.payloadWitnesses?.length) {
    const witnesses=playbackWitnesses(selection.payloadWitnesses,16);
    if (witnesses.length !== selection.payloadWitnesses.length) return null;
    context.payloadWitnesses=witnesses;
  }
  if (selection.parentWitnesses) {
    const witnesses=playbackWitnesses(selection.parentWitnesses,12);
    if (!witnesses.length || witnesses.length !== selection.parentWitnesses.length
        || !sourceLeaseDigest(selection.parentSet) || !Number.isFinite(selection.parentChangedAt)) return null;
    Object.assign(context,{parentWitnesses:witnesses,parentSet:selection.parentSet,parentChangedAt:selection.parentChangedAt});
  }
  return context;
}

const sourceLeasesReady = chrome.storage.session.get(sourceLeasesKey).then(saved => {
  const now = Date.now();
  for (const row of (Array.isArray(saved?.[sourceLeasesKey]) ? saved[sourceLeasesKey] : []).slice(-32)) {
    if (!Array.isArray(row) || row.length !== 2) continue;
    const [token,lease]=row;
    if (!sourceLeaseToken(token) || !sourceLeaseDigest(lease?.scope) || !sourceLeaseDigest(lease.digest)
        || !Number.isSafeInteger(lease.tab) || lease.tab < 0 || !Number.isFinite(lease.seen)
        || !Number.isFinite(lease.expires) || lease.expires <= now || lease.expires > now+60_000
        || !lease.context || lease.context.signed !== false || !['direct','hls','dash'].includes(lease.kind)) continue;
    const verified=sourceLeaseReply(lease.verified);
    const context=sourceLeaseContext({...lease.context,kind:lease.kind,seen:lease.seen});
    if (!verified || !context) continue;
    sourceLeases.set(token,{scope:lease.scope,digest:lease.digest,tab:lease.tab,seen:lease.seen,
      expires:lease.expires,kind:lease.kind,context,verified});
  }
}).catch(()=>{});

function saveSourceLeases() {
  const now=Date.now();
  for (const [token,lease] of sourceLeases) if (lease.expires<=now) sourceLeases.delete(token);
  while (sourceLeases.size>32) sourceLeases.delete(sourceLeases.keys().next().value);
  const snapshot=[...sourceLeases];
  const write=sourceLeaseWrites.then(()=>chrome.storage.session.set({[sourceLeasesKey]:snapshot}));
  sourceLeaseWrites=write.catch(()=>{});
  return write;
}

async function preserveSourceLeases(reply,message,sender) {
  if (sender.tab?.incognito || message.prefetch===true || !reply?.ok || !reply.data?.sourceChoices?.length) return;
  const scope=await formatScope(message,sender);
  if (!scope) return;
  await sourceLeasesReady;
  let changed=false;
  for (const choice of reply.data.sourceChoices.slice(0,32)) {
    const token=choice.token, selection=sourceSelections.get(token);
    if (!sourceLeaseToken(token) || !selection || selection.expires<=Date.now()) continue;
    const context=sourceLeaseContext(selection), verified=sourceLeaseReply(selection.verified);
    if (!context || !verified) continue;
    const digest=await evidenceDigest(evidenceSignature(selection));
    if (sourceSelections.get(token)!==selection || selection.expires<=Date.now()) continue;
    sourceLeases.set(token,{scope,digest,tab:selection.tab,kind:selection.kind,seen:selection.seen,
      expires:selection.expires,context,verified});
    changed=true;
  }
  if(changed) await saveSourceLeases().catch(()=>{});
}

async function takeSourceSelection(token,message,sender) {
  await sourceLeasesReady;
  const live=sourceSelections.get(token), lease=sourceLeases.get(token);
  // A transient context mismatch (e.g. another visible player) must not eat
  // the user's choice. The caller rejects it before using the capability.
  // Once context is eligible, claim synchronously before any further await.
  const context=live || lease?.context;
  if (context && (message.serviceWorkerPlayback===true && !context.independentObject
      || context.independentObject && ((message.serviceWorkerPlayback===true)!==(context.independentControlled!==false)
        || sender.tab?.incognito || context.independentSinglePlayer && message.multiplePlayers!==false
        || context.independentWorker && (message.workerMediaSource!==true || message.multiplePlayers!==false))))
    return live || null;
  // A persisted removal must precede verification.
  sourceSelections.delete(token);
  if (lease) {
    sourceLeases.delete(token);
    try { await saveSourceLeases(); } catch { return null; }
  }
  if (live) return live;
  if (!lease || sender.tab?.incognito || lease.expires<=Date.now() || lease.tab!==sender.tab?.id
      || lease.scope!==await formatScope(message,sender)) return null;
  const state=await tabState(lease.tab);
  const candidates=state.sources.filter(item=>item.documentId===sender.documentId
    && (item.frameId??0)===(sender.frameId??0) && item.kind===lease.kind && item.seen>=lease.seen
    && !item.conflictingValidator);
  const matches=[];
  for (const item of candidates)
    if (await evidenceDigest(evidenceSignature(item))===lease.digest) matches.push(item);
  if (matches.length!==1 || lease.expires<=Date.now()) return null;
  const page=mediaPage(message,sender);
  if (!page) return null;
  return {...matches[0],...lease.context,seen:lease.seen,expires:lease.expires,verified:lease.verified,
    identity:VesperPlayerSource.identity(page.href),tab:lease.tab,frame:sender.frameId??0,
    documentId:sender.documentId,generation:message.generation,playerKey:message.playerKey,playerUrl:message.playerUrl||''};
}

async function clearSourceLeasesForTab(tabId) {
  await sourceLeasesReady;
  let changed=false;
  for (const [token,selection] of sourceSelections) if (selection.tab===tabId) sourceSelections.delete(token);
  for (const [token,lease] of sourceLeases) if (lease.tab===tabId) { sourceLeases.delete(token); changed=true; }
  if(changed) await saveSourceLeases();
}


// A revocation is a monotone denial, never acquisition authority. Retain it
// across worker restarts for longer than any existing picker capability.
const generationFences = new Map();
const generationFencesKey = 'vesperGenerationFences';
const generationFenceLifetime = 20 * 60_000;
let generationFenceWrites = Promise.resolve();
function generationFenceKey(message,sender) {
  if (!Number.isSafeInteger(sender.tab?.id) || typeof sender.documentId !== 'string'
      || !sender.documentId || sender.documentId.length > 128
      || !/^player-\d{1,12}$/.test(message.playerKey || '')
      || !Number.isSafeInteger(message.generation) || message.generation <= 0) return null;
  return JSON.stringify([sender.tab.id,sender.frameId??0,sender.documentId,message.playerKey]);
}
const generationFencesReady = chrome.storage.session.get(generationFencesKey).then(saved=>{
  for(const row of (Array.isArray(saved?.[generationFencesKey])?saved[generationFencesKey]:[]).slice(-512)){
    if(!Array.isArray(row)||row.length!==2)continue;
    const [key,v]=row;
    if(typeof key==='string'&&key.length<=256&&Number.isSafeInteger(v?.through)&&v.through>=0
      &&Number.isFinite(v.expires)&&v.expires>Date.now()&&v.expires<=Date.now()+generationFenceLifetime)
      generationFences.set(key,{through:v.through,expires:v.expires,private:false,persisted:true});
  }
}).catch(()=>{});
function generationRevoked(message,sender){
  const key=generationFenceKey(message,sender),entry=key&&generationFences.get(key);
  return !!entry&&entry.expires>Date.now()&&message.generation<=entry.through;
}
function persistGenerationFence(entry){
  if(entry.private||entry.persisted)return Promise.resolve(true);
  if(entry.pending)return entry.pending;
  const snapshot=[...generationFences].filter(([,v])=>!v.private).map(([k,{through,expires}])=>[k,{through,expires}]);
  const write=generationFenceWrites.then(()=>chrome.storage.session.set({[generationFencesKey]:snapshot}));
  generationFenceWrites=write.catch(()=>{});
  // A repeated beacon must not acknowledge an in-memory floor before
  // its durable write succeeds. A failed write remains retryable.
  entry.pending=write.then(()=>{entry.persisted=true;return true;},()=>false)
    .finally(()=>{entry.pending=null;});
  return entry.pending;
}
async function recordGenerationFence(message,sender,revoke=false){
  await generationFencesReady;
  const key=generationFenceKey(message,sender);
  if(!key)return !revoke;
  const through=message.generation-(revoke?0:1),now=Date.now();
  const old=generationFences.get(key);
  if(old&&old.expires>now&&old.through>=through)return persistGenerationFence(old);
  for(const [k,v] of generationFences)if(v.expires<=now)generationFences.delete(k);
  if(!generationFences.has(key)&&generationFences.size>=512)return false;
  const entry={through,expires:now+generationFenceLifetime,private:sender.tab.incognito===true,persisted:false};
  generationFences.set(key,entry);
  return persistGenerationFence(entry);
}

async function scopedFormatSession(token, message, sender) {
  await formatSessionsReady;
  const entry = formatSessions.get(token);
  return entry && entry.expires > Date.now() && entry.scope === await formatScope(message, sender) ? entry : null;
}

function withFormatEvidence(reply, guard) {
  if (reply?.ok && reply.data?.choices?.length) formatReplyEvidence.set(reply, guard);
  return reply;
}

async function checkedSourceReply(reply, source, auth) {
  if (!reply?.ok || !reply.data?.choices?.length) return reply;
  const members = source.sliceEvidence || source.group || [source];
  // Only real observations qualify for a response receipt.
  const guard = members.every(member => Number.isFinite(member.seen))
    ? await formatEvidence(source, members)
    : { kind: 'page', expiresAt: VesperEvidenceGraph.expiresAt(source.url) };
  return withFormatEvidence(reply, { ...guard, signed: auth.authorized === true });
}

async function clearFormatSessions(tabId) {
  await formatSessionsReady;
  for (const [token, entry] of formatSessions) if (entry.tab === tabId) formatSessions.delete(token);
  await persistFormatSessions();
}
const browserChoices = new Map();
const browserChoiceStarts = new Map();
const browserChoicesKey = 'vesperBrowserChoices';
let browserChoiceWrites = Promise.resolve();
const browserChoicesReady = chrome.storage.session.get(browserChoicesKey).then(({ [browserChoicesKey]: saved }) => {
  const now = Date.now();
  for (const [token, choice] of Array.isArray(saved) ? saved : []) {
    if (typeof token === 'string' && typeof choice?.url === 'string' && /^https?:\/\//i.test(choice.url)
        && Number.isSafeInteger(choice.tab) && Number.isSafeInteger(choice.frame) && typeof choice.documentId === 'string'
        && Number.isFinite(choice.expires) && choice.expires > now)
      browserChoices.set(token, choice);
  }
}).catch(() => {});

function saveBrowserChoices() {
  const now = Date.now();
  for (const [token, choice] of browserChoices)
    if (choice.expires <= now) browserChoices.delete(token);
  while (browserChoices.size > 32) browserChoices.delete(browserChoices.keys().next().value);
  const write = browserChoiceWrites.then(() => chrome.storage.session.set({ [browserChoicesKey]: [...browserChoices] }));
  browserChoiceWrites = write.catch(() => {});
  return write;
}

async function findStartedBrowserChoice(choice) {
  if (Number.isSafeInteger(choice.downloadId)) {
    const [download] = await chrome.downloads.search({ id: choice.downloadId });
    if (download?.url === choice.url && download.byExtensionId === chrome.runtime.id) return download;
  }
  if (!Number.isFinite(choice.startedAt)) return null;
  const startedAfter = new Date(choice.startedAt - 1000).toISOString();
  const startedBefore = new Date(choice.startedAt + 10_000).toISOString();
  const downloads = await chrome.downloads.search({ startedAfter, startedBefore, limit: 128 });
  return downloads.find(download => download.url === choice.url && download.byExtensionId === chrome.runtime.id) || null;
}

async function startBrowserChoice(choice,stillCurrent=()=>true) {
  choice.started = true;
  choice.startedAt = Date.now();
  delete choice.downloadId;
  await saveBrowserChoices();
  if(!stillCurrent()){
    choice.started=false;delete choice.startedAt;
    await saveBrowserChoices().catch(()=>{});
    return false;
  }
  try {
    choice.downloadId = await chrome.downloads.download({ url: choice.url, saveAs: false, conflictAction: 'uniquify' });
    await saveBrowserChoices().catch(() => {});
    void recordFailure('handoff', 'chrome-browser-choice', choice.page, choice.url, {
      browserId: choice.downloadId, chromeStarted: true, native: choice.nativeFailure
    });
    return true;
  } catch {
    choice.started = false;
    delete choice.startedAt;
    delete choice.downloadId;
    await saveBrowserChoices().catch(() => {});
    return false;
  }
}

async function clearBrowserChoicesForTab(tabId) {
  await browserChoicesReady;
  for (const [token, choice] of browserChoices)
    if (choice.tab === tabId) browserChoices.delete(token);
  await saveBrowserChoices();
}

function inTabOrder(tabId, work) {
  const write = (sourceWrites.get(tabId) || Promise.resolve()).catch(() => {}).then(work);
  sourceWrites.set(tabId, write);
  return write.finally(() => { if (sourceWrites.get(tabId) === write) sourceWrites.delete(tabId); });
}

// The worker is woken for every media response on a busy video site. Keep each tab's state in memory and
// write it back at most once a second, and only when something actually changed.
const tabStates = new Map();
const tabStateWrites = new Map();
const tabFlushTimers = new Map();
const mediaPrefetchCache = new Map();
const MEDIA_PREFETCH_TTL = 120_000;
const MEDIA_PREFETCH_LIMIT = 12;
// Early format lookups: per-tab and per-site cooldowns, two concurrent lookups, Retry-After and refusal backoff.
const prefetchGovernor = VesperPlanner.createPrefetchGovernor();
const parentGovernor = VesperPlanner.createPrefetchGovernor();
const formatLookups = new Map();
const recentPageLookups = new Map();
const observedFlights = new Map();
const activeDiscoverySubscribers = new Set();

function joinDiscoveryFlight(map, key, start, { signal, onSuccess, onTimeout } = {}) {
  let flight = map.get(key);
  if (!flight) {
    flight = { controller: new AbortController(), subscribers: 0, finished: false };
    const current = flight;
    map.set(key, current);
    current.work = (async () => await start(current.controller.signal))().then(reply => {
      if (map.get(key) === current && !current.controller.signal.aborted) onSuccess?.(reply);
      return reply;
    }).finally(() => {
      current.finished = true;
      if (map.get(key) === current) map.delete(key);
    });
  }
  flight.subscribers++;
  let detach;
  const detached = new Promise(resolve => {
    detach = () => resolve(discoveryCancelled());
    if (signal?.aborted) detach();
    else signal?.addEventListener('abort', detach, { once: true });
  });
  return Promise.race([flight.work, detached, ...(onTimeout ? [onTimeout()] : [])]).finally(() => {
    signal?.removeEventListener('abort', detach);
    if (--flight.subscribers === 0 && !flight.finished) {
      if (map.get(key) === flight) map.delete(key);
      flight.controller.abort();
    }
  });
}
// Short-lived browser-observed redirect chains. Never replay an intermediate URL.
const mediaRedirectRequests = new Map(), mediaRedirectBindings = new Map();
let sourceExpiryScheduled = false;
let sourceStorageReady = null;
let sourceBudgetWrites = Promise.resolve();

function forgetTab(tabId) {
  clearTimeout(tabFlushTimers.get(tabId));
  tabFlushTimers.delete(tabId);
  tabStates.delete(tabId);
  tabStateWrites.delete(tabId);
  for (const map of [mediaRedirectRequests, mediaRedirectBindings])
    for (const [key,row] of map) if (row.tab === tabId) map.delete(key);
}

function clearMediaPrefetch(tabId) {
  prefetchGovernor.forgetTab(tabId);
  parentGovernor.forgetTab(tabId);
  for (const [key, entry] of mediaPrefetchCache)
    if (entry.tab === tabId) mediaPrefetchCache.delete(key);
  for (const [key, entry] of recentPageLookups)
    if (entry.tab === tabId) recentPageLookups.delete(key);
  for (const sub of activeDiscoverySubscribers)
    if (sub.tab === tabId) sub.controller.abort();
  for (const [key, flight] of mediaLookups)
    if (key.startsWith(String(tabId) + '|')) {
      mediaLookups.delete(key);
      flight.controller?.abort();
    }
  for (const [key, flight] of formatLookups)
    if (key.startsWith(String(tabId) + '|')) {
      formatLookups.delete(key);
      flight.controller?.abort();
    }
  for (const [key, flight] of observedFlights)
    if (key.startsWith(String(tabId) + '|')) {
      observedFlights.delete(key);
      flight.controller.abort();
    }
}

function cachedMediaOptions(key) {
  const now = Date.now();
  for (const [cacheKey, entry] of mediaPrefetchCache)
    if (entry.expires <= now) mediaPrefetchCache.delete(cacheKey);
  return mediaPrefetchCache.get(key)?.reply;
}

function sourceLifetime(source) {
  return ['hls', 'dash'].includes(source?.kind) ? PLAYER_SOURCE_TTL : SOURCE_TTL;
}

function pruneSourceList(sources, now = Date.now()) {
  const fresh = (Array.isArray(sources) ? sources : [])
    .filter(source => Number.isFinite(source.seen) && source.seen >= now - sourceLifetime(source) && source.seen <= now + 1000);
  const binary = new Set(fresh.filter(source => source.binaryRange).slice(-8));
  const eligible = fresh.filter(source => !source.binaryRange || binary.has(source));
  if (eligible.length <= MAX_SOURCES) return eligible;
  // Segment traffic must not evict the catalogue needed to interpret it.
  // Reserve a bounded share of the existing budget, not an extra cache.
  const parents = new Set(eligible.filter(source => ['hls','dash'].includes(source.kind)
    && (VesperEvidenceGraph.expiresAt(source.url) ?? Infinity) > now).slice(-MAX_MANIFESTS));
  const keep = new Set([...parents, ...eligible.filter(source => !parents.has(source)).slice(-(MAX_SOURCES - parents.size))]);
  return eligible.filter(source => keep.has(source));
}

// How strongly one observed request suggests it carries the selected player's media. Strength only
// orders verification; identity still comes from the exact-source check of that one URL.
function evidenceStrength(source, changedAt) {
  let score = ['hls', 'dash'].includes(source.kind) ? 3 : isWholeDirectSource(source) ? 2 : 0;
  if (source.requestType === 'media') score += 1;          // requested by a media element itself
  if (source.typedManifest) score += 1;                     // identified by its Content-Type, not its name
  const distance = Math.abs(source.seen - changedAt);
  if (distance <= 3000) score += 2;
  else if (distance <= 15_000) score += 1;
  return score;
}

// Group only for probe diversity. These are not identity keys, and every actual probe
// uses the untouched observed URL. Keep content, quality and track parameters distinct.
function sourceProbeFamily(source) {
  const url = VesperPlayerSource.http(source.url);
  if (!url) return source.url;
  for (const key of [...url.searchParams.keys()])
    if (/^(?:token|sig|signature|expires|expiry|x-amz-(?:signature|date|expires|credential|security-token|algorithm|signedheaders))$/i.test(key))
      url.searchParams.delete(key);
  url.searchParams.sort();
  return source.kind + ':' + url.origin + url.pathname + url.search;
}

// Segment paths the player fetched after its current source began (path only, no query). A manifest whose
// directory contains those segments is that player's media; ads and neighbouring feed videos use other paths.
// Only a shared distinctive path segment (an asset id, not "/video/hls/") counts.
function fragmentAffinity(candidateUrl, fragments) {
  const url = VesperPlayerSource.http(candidateUrl);
  if (!url || !fragments.length) return 0;
  const directory = url.pathname.split('/').filter(Boolean).slice(0, -1);
  const distinctive = part => part.length >= 6 && /\d/.test(part) || /^[0-9a-f-]{8,}$/i.test(part);
  let best = 0;
  for (const fragment of fragments) {
    if (fragment.host !== url.host) continue;
    let shared = 0;
    while (shared < directory.length && shared < fragment.parts.length - 1 && directory[shared] === fragment.parts[shared]) shared++;
    if (shared && directory.slice(0, shared).some(distinctive)) best = Math.max(best, shared);
  }
  return best;
}

function sourceAffinity(source, fragments) {
  return Math.max(fragmentAffinity(source.url, fragments), ...(source.group || []).map(member => fragmentAffinity(member.url, fragments)));
}

// Automatic selection uses VesperMediaEvidence.associate; timing and
// fragment-directory hints may rank sources but cannot establish ownership.

function rankObservedSources(sources, changedAt, resourceWitness = new Set(), fragments = [], exactResources = new Set(), playerUrl = '') {
  const proven = source => exactResources.has(source.url)
    || Boolean(source.sliceEvidence?.length && source.sliceEvidence.every(member => exactResources.has(member.url)));
  const sampled = source => resourceWitness.has(source.url)
    || Boolean(source.sliceEvidence?.some(member=>resourceWitness.has(member.url)));
  // Keep evidence classes ahead of model preference and diversity. A large
  // collection of unrelated families must not consume the budget before a
  // second independently witnessed rendition can be verified.
  const tier = source => source.url === playerUrl || proven(source) ? 2 : sampled(source) ? 1 : 0;
  // The model may prioritize a proven candidate for verification, not admit
  // new candidates or grant acquisition authority. On abstention retain the
  // deterministic evidence order and probe-family diversity.
  const graph = VesperEvidenceGraph.create();
  const projection = graph.assessPicker({scope:'probe-ranking',playerKey:'player',generation:1,
    sourceUrl:playerUrl,candidates:sources.slice(0,32).map(source=>({
      url:source.url,kind:source.kind,direct:source.url===playerUrl,witnessed:proven(source),
      verified:false,compatible:!source.conflictingValidator,wholeFile:isWholeDirectSource(source),
      declared:source.declared===true
    }))});
  const model = globalThis.VesperInference?.rankSources(projection.rows.filter(row=>row.compatible).map(row=>row.features));
  const preferred = model?.decisive ? sources[Number(model.selected.slice('source-'.length))] : null;
  const ranked = sources.map(source => ({ source, score: evidenceStrength(source, changedAt)
    + (proven(source) ? 24 : 0)
    + (sampled(source) ? 8 : 0) + (source.playerPathHint ? 10 : 0) + 4 * sourceAffinity(source, fragments),
    distance: Math.abs(source.seen - changedAt) }))
    .sort((a, b) => tier(b.source) - tier(a.source)
      || Number(b.source === preferred) - Number(a.source === preferred)
      || b.score - a.score || a.distance - b.distance)
    .map(entry => entry.source);
  const result = [];
  for (const level of [2,1,0]) {
    const first = [], alternatives = [], families = new Set();
    for (const source of ranked) {
      if (tier(source) !== level) continue;
      const family = sourceProbeFamily(source);
      if (families.has(family)) alternatives.push(source);
      else { families.add(family); first.push(source); }
    }
    result.push(...first,...alternatives);
  }
  return result;
}

// Checks each candidate separately with the exact-source command, in parallel, under one deadline.
// A candidate that fails is never replaced with another source.
function explainMediaProtocol(reply) {
  if (!reply?.ok && reply?.code === 'invalid'
      && /^unknown request(?: type)?\.?$/i.test(String(reply.message || '').trim()))
    return { ok: false, code: 'desktop-version-mismatch',
      message: 'The desktop helper and browser extension are different versions. Update VESPER and its browser helper together.' };
  return reply;
}

function xAssetKey(source) {
  const url = VesperPlayerSource.http(source.url);
  if (!url || url.origin !== 'https://video.twimg.com') return null;
  const parts = url.pathname.split('/').filter(Boolean);
  if (parts.length < 4 || !['ext_tw_video','amplify_video','tweet_video'].includes(parts[0])
      || !/^\d{5,24}$/.test(parts[1]) || parts.some(part => part.includes('%'))) return null;
  return 'x:' + parts[0] + ':' + parts[1];
}

// A delivery asset ID is a grouping proposal, never the selected post's identity.
// Use only in the independently confirmed route, not automatic source association.
function metaAssetFacts(source) {
  const url = VesperPlayerSource.http(source.url);
  if (!url || url.protocol !== 'https:' || url.port || url.username || url.password
      || !/(?:^|\.)(?:cdninstagram\.com|fbcdn\.net)$/i.test(url.hostname)) return null;
  const values = [...url.searchParams].filter(([key]) => key.toLowerCase() === 'efg');
  if (values.length !== 1 || values[0][0] !== 'efg' || !/^[A-Za-z0-9+/_-]{8,1024}={0,2}$/.test(values[0][1])) return null;
  try {
    const encoded = values[0][1].replace(/-/g,'+').replace(/_/g,'/').replace(/=+$/,'');
    const raw = atob(encoded);
    // Reject escaped or duplicate keys and preserve integer identifiers losslessly.
    if (raw.includes('\\')) return null;
    const keys = [...raw.matchAll(/"xpv_asset_id"\s*:\s*(?:"(\d{5,32})"|(\d{5,32})(?=\s*[,}]))/g)];
    const data = JSON.parse(raw);
    if (keys.length !== 1 || (raw.match(/"xpv_asset_id"\s*:/g)||[]).length !== 1
        || !data || !Object.hasOwn(data,'xpv_asset_id')) return null;
    const id = keys[0][1] || keys[0][2];
    if (typeof data.xpv_asset_id === 'string' ? data.xpv_asset_id !== id
        : typeof data.xpv_asset_id !== 'number' || data.xpv_asset_id !== Number(id)) return null;
    const duration = Object.hasOwn(data,'duration_s') && (raw.match(/"duration_s"\s*:/g)||[]).length === 1
      && Number.isFinite(data.duration_s) && data.duration_s > 0 && data.duration_s <= 86400
      ? data.duration_s : null;
    return {key:'meta:' + id, duration};
  } catch { return null; }
}

const metaAssetKey = source => metaAssetFacts(source)?.key || null;

// Cheap metadata guides the order of probes only. A missing or wrong hint
// never excludes a source or changes the proof required for selection.
function durationPriority(source, playerDuration) {
  if (!Number.isFinite(playerDuration) || playerDuration <= 0) return 0;
  const durations = (source.group || [source]).map(item => metaAssetFacts(item)?.duration).filter(Number.isFinite);
  if (!durations.length) return 0;
  const tolerance = Math.max(2, playerDuration * 0.08);
  return durations.every(duration => Math.abs(duration-playerDuration) <= tolerance) ? 1
    : durations.every(duration => Math.abs(duration-playerDuration) > tolerance) ? -1 : 0;
}

function groupObservedAssets(sources, identity, independentMeta = false) {
  const x = identity?.startsWith('x:');
  const meta = independentMeta && (/^(?:instagram|facebook):/.test(identity || '')
    || /^https:\/\/(?:[\w-]+\.)?(?:instagram\.com|facebook\.com|fb\.watch)\//i.test(identity || ''));
  if (!x && !meta) return sources;
  const result = [], groups = new Map();
  for (const source of sources) {
    const key = meta ? source.kind === 'direct' ? metaAssetKey(source) : null
      : isRangedMediaCandidate(source) && !isWholeDirectSource(source) ? null : xAssetKey(source);
    if (!key) { result.push(source); continue; }
    const group = groups.get(key);
    if (!group) {
      const entry = { ...source, assetKey: key, group: [source] };
      groups.set(key, entry); result.push(entry);
    } else if (group.group.length < (meta ? 3 : 5)) group.group.push(source);
    else if (meta) result.push(source);
  }
  return result.map(source => source.group?.length === 1 ? source.group[0] : source);
}

function exactSourceRequest(source, auth, pageUrl, title, playbackFingerprints, expectedPlaybackDuration, playbackPayloadFingerprints, speculative = false) {
  const group = source.group || [source];
  const rangedItem = item => isRangedMediaCandidate(item) && !isWholeDirectSource(item);
  const ranged = group.length === 1 && rangedItem(group[0]);
  return envelope(ranged ? 'media-range-options' : group.length > 1 ? 'media-group-options' : 'media-source-options', {
    ...auth, url: pageUrl, pageTitle: title,
    ...(speculative ? { speculativeMedia: true } : {}),
    ...(playbackFingerprints?.length ? { playbackFingerprints } : {}),
    ...(playbackPayloadFingerprints?.length && group.every(item=>item.kind==='direct') ? { playbackPayloadFingerprints } : {}),
    ...((ranged || group.length > 1) && Number.isFinite(expectedPlaybackDuration)
      && expectedPlaybackDuration > 0 && expectedPlaybackDuration <= 86400 ? {expectedPlaybackDuration} : {}),
    candidates: group.map(item => ({ url: item.url, kind: item.kind, mimeType: item.mime || undefined,
      ...(rangedItem(item) ? { observedLength: item.bytes ?? undefined, observedMinimumLength: item.minimumLength,
        observedETag: item.validator } : {}) }))
  });
}

async function verifyObservedSource(source, { auth, pageUrl, title, playbackFingerprints, tab, verificationScope,
  deadline = Date.now() + VERIFY_DEADLINE_MS, trace, expectedPlaybackDuration, playbackPayloadFingerprints, signal, speculative = false }) {
  const timedOut = () => ({ ok: false, code: 'timeout', message: 'VESPER ran out of time checking this source.' });
  if (signal?.aborted) return discoveryCancelled();
  if (Date.now() >= deadline) return timedOut();
  const request = exactSourceRequest(source, auth, pageUrl, title, playbackFingerprints, expectedPlaybackDuration, playbackPayloadFingerprints, speculative);
  const verify = async (flightSignal) => {
    trace?.('candidate-verification-started', { sourceKind:source.kind, bytes:source.bytes, groups:source.group?.length || 0,
      signedIn:auth.authorized === true }, source.url);
    const remaining = deadline - Date.now();
    const reply = remaining > 0
      ? explainMediaProtocol(await cancellableDiscoveryRequest({ ...request, discoveryBudgetMs: Math.min(42_000, remaining) }, remaining, flightSignal))
      : timedOut();
    if (trace) {
      const facts = VesperMediaEvidence.mediaFacts(reply);
      trace('candidate-verification-returned', { sourceKind:source.kind, native:mediaLookupTrace(reply),
        candidates:reply?.data?.choices?.length || 0, actualDurationMs:Math.round((facts.durationSeconds || 0)*1000),
        actualHeight:facts.height, hasAudio:facts.hasAudio, hasVideo:facts.hasVideo },source.url);
    }
    return reply;
  };
  if (!verificationScope) return verify(signal);
  const observed = (source.group || [source]).map(item => [item.validator, item.bytes, item.conflictingValidator]);
  const key = `${verificationScope}|verified-source|${JSON.stringify([request.type, request.candidates, request.playbackFingerprints, request.playbackPayloadFingerprints, request.expectedPlaybackDuration, observed, title])}`;
  const cached = cachedMediaOptions(key);
  if (cached) { trace?.('candidate-cache-hit', { sourceKind:source.kind }, source.url); return cached; }
  if (observedFlights.has(key)) trace?.('candidate-shared-lookup', { sourceKind:source.kind }, source.url);
  const generation = captureGeneration;
  let timer;
  try {
    return await joinDiscoveryFlight(observedFlights, key, verify, {
      signal,
      onSuccess: reply => { if (captureAllowed(generation)) rememberMediaOptions(key, tab, reply); },
      onTimeout: () => new Promise(resolve => { timer = setTimeout(() => resolve(timedOut()), Math.max(0, deadline - Date.now())); })
    });
  } finally {
    clearTimeout(timer);
  }
}

async function verifyObservedSerial(sources, options, budget) {
  const queue = sources.slice(), checked = [];
  while (queue.length && budget-- > 0 && Date.now() < options.deadline) {
    const candidate = queue.shift();
    if(options.stillCurrent&&!await options.stillCurrent(candidate)){checked.push({source:candidate,reply:expiredFormats()});break;}
    const reply = await verifyObservedSource(candidate, options);
    if (SOCIAL_LOOKUP_STOPS.has(reply?.code) && !(options.allowIndependentAlternatives && reply.code === 'browser-context')) {
      checked.push({ source: candidate, reply });
      break;
    }
    if (candidate.group?.length > 1 && !candidate.assetKey?.startsWith('meta:') && !reply?.ok && reply.code === 'invalid')
      queue.unshift(...candidate.group);
    else {
      checked.push({ source: candidate, reply });
      if (options.stopWhen?.(reply)) break;
    }
  }
  return checked;
}

async function verifyObservedSources(sources, options, budget = VERIFY_LIMIT) {
  const deadline = options.deadline ?? Date.now() + VERIFY_DEADLINE_MS;
  const limit = Math.max(0, Math.min(VERIFY_LIMIT, Number.isSafeInteger(budget) ? budget : 0));
  const initial = sources.slice(0, limit);
  const verify = source => verifyObservedSource(source, { ...options, deadline });
  const results = await Promise.all(initial.map(async source => ({ source, reply: await verify(source) })));
  let remaining = limit - initial.length;
  // Spend the same wave budget on original members after an invalid grouping.
  // A refusal anywhere in the wave stops follow-up probes, not just that group.
  let stopped = results.some(result => SOCIAL_LOOKUP_STOPS.has(result.reply?.code));
  const groups = [];
  for (const result of results) {
    if (!stopped && remaining > 0 && Date.now() < deadline && result.source.group?.length > 1
        && !result.reply?.ok && result.reply?.code === 'invalid') {
      const members = result.source.group.slice(0, remaining);
      remaining -= members.length;
      const checked = await Promise.all(members.map(async source => ({ source, reply: await verify(source) })));
      stopped ||= checked.some(item => SOCIAL_LOOKUP_STOPS.has(item.reply?.code));
      groups.push(checked);
    } else groups.push([result]);
  }
  return groups.flat();
}

const clockText = seconds => {
  if (!Number.isFinite(seconds) || seconds <= 0) return '';
  const total = Math.round(seconds), h = Math.floor(total / 3600), m = Math.floor(total % 3600 / 60), sec = total % 60;
  return h ? `${h}:${String(m).padStart(2, '0')}:${String(sec).padStart(2, '0')}` : `${m}:${String(sec).padStart(2, '0')}`;
};

// Only native-proven identical executable recipes are duplicates. Identical
// resolution, duration or protocol never prove that two videos are the same.
// Signed requests may carry different transient context; keep those separate.
function distinctVerifiedDeliveries(results, signed) {
  const usable = results.filter(result => result.reply?.ok && result.reply.data?.choices?.length);
  if (signed) return usable;
  const digest = value => typeof value === 'string' && /^[a-f0-9]{64}$/i.test(value) ? value.toLowerCase() : null;
  const recipes = data => {
    if (!Array.isArray(data.deliveryRecipeFingerprints) || !data.deliveryRecipeFingerprints.length
        || data.deliveryRecipeFingerprints.length > 64 || !data.deliveryRecipeFingerprints.every(digest)) return null;
    return new Set(data.deliveryRecipeFingerprints.map(digest));
  };
  const evidence = usable.map(result => ({key:digest(result.reply.data.deliveryFingerprint),
    tracks:digest(result.reply.data.deliveryTrackFingerprint), recipes:recipes(result.reply.data)}));
  return usable.filter((result,i) => {
    const own = evidence[i];
    return !evidence.some((other,j) => {
      if (i === j) return false;
      // Compare only opaque fingerprints of executable recipes, not resolution,
      // media length or a guessed CDN name. Preserve unknown and richer sources.
      if (own.recipes && other.recipes && own.tracks && own.tracks === other.tracks
          && (other.recipes.size > own.recipes.size || other.recipes.size === own.recipes.size && j < i)
          && [...own.recipes].every(key => other.recipes.has(key))) return true;
      return j < i && own.key && own.key === other.key
        && (!own.tracks || !other.tracks || own.tracks === other.tracks);
    });
  });
}

// The most specific reason none of the candidates could be used, so the picker can say what to do.
function bestRefusal(results) {
  const order = ['desktop-version-mismatch', 'protected', 'blocked', 'sign-in', 'site-refused', 'source-changed', 'source-expired', 'rate-limited',
    'browser-context', 'unsupported', 'network', 'host-missing', 'app-unavailable', 'host-error', 'timeout'];
  const failures = results.map(result => result.reply).filter(reply => reply && !reply.ok && reply.code);
  for (const code of order) {
    const reply = failures.find(item => item.code === code);
    if (reply) return reply;
  }
  return null;
}

const watchedTabs = new Map();
const MEDIA_WATCH_KEY = 'vesperMediaWatches';
let mediaWatchWrites = Promise.resolve();
function saveMediaWatches() {
  const snapshot = [...watchedTabs].map(([tab, watch]) => [tab, watch.expires]);
  mediaWatchWrites = mediaWatchWrites.catch(()=>{}).then(() =>
    chrome.storage.session.set({[MEDIA_WATCH_KEY]:snapshot})).catch(()=>{});
  return mediaWatchWrites;
}

// Script-driven players may fetch manifests or full media from extensionless URLs.
// Only recently active video tabs are watched; unrelated response types are discarded.
function watchTabForManifests(tabId, expires = Date.now() + MANIFEST_WATCH_MS, restore = false) {
  const now = Date.now();
  if (!Number.isSafeInteger(tabId) || tabId < 0 || !Number.isFinite(expires)
      || expires <= now || expires > now + MANIFEST_WATCH_MS) return;
  for (const [id, watch] of watchedTabs) if (watch.expires <= now) unwatchTab(id);
  const existing = watchedTabs.get(tabId);
  if (existing) {
    clearTimeout(existing.timer);
    existing.expires = expires;
    existing.timer = setTimeout(() => {
      if (watchedTabs.get(tabId) === existing) unwatchTab(tabId);
    }, expires - now);
    return restore ? undefined : saveMediaWatches();
  }
  while (watchedTabs.size >= MAX_WATCHED_TABS) unwatchTab(watchedTabs.keys().next().value);
  const listener = details => {
    if (details.tabId !== tabId || details.method !== 'GET' || details.incognito
        || capturePaused === true || !(watchedTabs.get(tabId)?.expires > Date.now())) return;
    const type = (details.responseHeaders?.find(h => h.name.toLowerCase() === 'content-type')?.value || '').trim();
    const manifest = /mpegurl|dash\+xml/i.test(type);
    if (manifest) {
      if (/\.(m3u8|mpd)(\?|$)/i.test(details.url)) return;
      return observeMediaResponse({ ...details, typedManifest: true });
    }
    const binary = isBinaryRangeMime(type.split(';')[0].trim().toLowerCase());
    if ((!/^(?:audio|video)\//i.test(type) && !binary) || DIRECT.test(details.url)) return;
    // Segment/range responses must never become full-file suggestions just because
    // their MIME says video. The normal observer still validates headers and kind.
    const url = VesperPlayerSource.http(details.url);
    const slice = mediaSliceRange(url, Number(details.responseHeaders?.find(h => h.name.toLowerCase() === 'content-length')?.value));
    if (!url || isPartialMediaUrl(url) && !slice
        || VesperIntelligence.sourceKind(url.href, type) === 'fragment' && !slice) return;
    return observeMediaResponse(details);
  };
  try {
    chrome.webRequest.onResponseStarted.addListener(listener,
      { urls: ['http://*/*', 'https://*/*'], types: ['xmlhttprequest', 'other'], tabId }, ['responseHeaders']);
  } catch { return; }
  const redirectListener = details => {
    if (details.tabId === tabId && watchedTabs.get(tabId)?.expires > Date.now()) observeMediaRedirect(details);
  };
  try {
    chrome.webRequest.onBeforeRedirect.addListener(redirectListener,
      { urls: ['https://*/*'], types: ['xmlhttprequest', 'other'], tabId });
  } catch { /* ordinary media observation still works */ }
  const watch = { listener, redirectListener, expires };
  watch.timer = setTimeout(() => { if (watchedTabs.get(tabId) === watch) unwatchTab(tabId); }, expires - now);
  watchedTabs.set(tabId, watch);
  return restore ? undefined : saveMediaWatches();
}

function unwatchTab(tabId) {
  const watch = watchedTabs.get(tabId);
  if (!watch) return;
  watchedTabs.delete(tabId);
  clearTimeout(watch.timer);
  try { chrome.webRequest.onResponseStarted.removeListener(watch.listener); } catch { /* already gone */ }
  try { chrome.webRequest.onBeforeRedirect.removeListener(watch.redirectListener); } catch { /* already gone */ }
  return saveMediaWatches();
}

async function restoreMediaWatches() {
  const stored = (await chrome.storage.session.get(MEDIA_WATCH_KEY))[MEDIA_WATCH_KEY];
  if (!Array.isArray(stored)) return;
  if (await captureCanBegin()) {
    for (const row of stored.slice(-MAX_WATCHED_TABS)) {
      if (Array.isArray(row) && row.length === 2)
        watchTabForManifests(row[0], row[1], true);
    }
  }
  await saveMediaWatches();
}

async function loadObservedSources() {
  const stored = await chrome.storage.session.get(null);
  const now = Date.now();
  for (const [key, value] of Object.entries(stored)) {
    if (!/^tab:\d+$/.test(key)) continue;
    const tabId = Number(key.slice(4));
    if (!Number.isSafeInteger(tabId)) continue;
    const state = tabStates.get(tabId) || (value && typeof value === 'object' ? value : null);
    if (!state) continue;
    state.sources = pruneSourceList(state.sources, now);
    tabStates.set(tabId, state);
  }
  await enforceSourceBudget();
}

function ensureObservedSourcesLoaded() {
  if (!sourceStorageReady)
    sourceStorageReady = loadObservedSources().catch(error => {
      sourceStorageReady = null;
      throw error;
    });
  return sourceStorageReady;
}

function enforceSourceBudget() {
  const work = sourceBudgetWrites.catch(() => {}).then(async () => {
    const entries = [];
    for (const [tabId, state] of tabStates)
      for (const source of state.sources || []) entries.push({ tabId, source });
    if (entries.length <= MAX_TOTAL_SOURCES) return;

    entries.sort((a, b) => a.source.seen - b.source.seen);
    const excess = entries.length - MAX_TOTAL_SOURCES;
    const removed = new Map();
    for (const { tabId, source } of entries.slice(0, excess)) {
      if (!removed.has(tabId)) removed.set(tabId, new Set());
      removed.get(tabId).add(source);
    }

    for (const [tabId, sources] of removed) await inTabOrder(tabId, async () => {
      const state = await tabState(tabId, { skipSourceLoad: true });
      const count = state.sources.length;
      state.sources = state.sources.filter(source => !sources.has(source));
      if (state.sources.length !== count) await saveTabState(tabId, state, { force: true });
    });
  });
  sourceBudgetWrites = work.catch(() => {});
  return work;
}

async function scheduleSourceExpiry() {
  if (sourceExpiryScheduled) return;
  const alarm = await chrome.alarms.get(SOURCE_EXPIRY_ALARM);
  if (!alarm) await chrome.alarms.create(SOURCE_EXPIRY_ALARM, { delayInMinutes: SOURCE_TTL / 60_000 });
  sourceExpiryScheduled = true;
}

async function pruneObservedSources() {
  sourceExpiryScheduled = false;
  const stored = await chrome.storage.session.get(null);
  const now = Date.now();
  for (const key of Object.keys(stored)) {
    if (!key.startsWith('tab:') || !/^tab:\d+$/.test(key)) continue;
    const tabId = Number(key.slice(4));
    await inTabOrder(tabId, async () => {
      const state = tabStates.get(tabId) || (await chrome.storage.session.get(key))[key];
      if (!state || typeof state !== 'object') return;
      state.sources = pruneSourceList(state.sources, now);
      state.redirects = pruneRedirects(state.redirects,now);
      tabStates.set(tabId, state);
      await chrome.storage.session.set({ [key]: state });
    });
  }
  await enforceSourceBudget();
  let nextExpiry = Infinity;
  for (const state of tabStates.values()) {
    for (const source of state.sources || []) nextExpiry = Math.min(nextExpiry, source.seen + sourceLifetime(source));
    for (const row of state.redirects || []) nextExpiry=Math.min(nextExpiry,row.seen+120000);
  }
  if (Number.isFinite(nextExpiry)) {
    await chrome.alarms.create(SOURCE_EXPIRY_ALARM, { when: Math.max(Date.now() + 30_000, nextExpiry) });
    sourceExpiryScheduled = true;
  }
}

function rememberMediaOptions(key, tab, reply) {
  // Source choices are single-use. A new picker request needs fresh tokens.
  if (!reply?.ok || !reply.data?.choices?.length || reply.data.browserChoice || reply.data.sourceChoices || reply.data.hasMoreUnverifiedFormats) return;
  const now = Date.now();
  const deadline = Date.parse(reply.data.formatsExpireAt || '');
  const expires = Math.min(now + MEDIA_PREFETCH_TTL, Number.isFinite(deadline) ? deadline - 5000 : now + 30_000);
  if (expires <= now) return;
  mediaPrefetchCache.delete(key);
  while (mediaPrefetchCache.size >= MEDIA_PREFETCH_LIMIT)
    mediaPrefetchCache.delete(mediaPrefetchCache.keys().next().value);
  mediaPrefetchCache.set(key, { tab, reply, expires });
}

function supportsMediaPrefetch(page) {
  const host = page.hostname.toLowerCase();
  return ['youtube.com', 'youtube-nocookie.com', 'youtu.be', 'tiktok.com', 'instagram.com',
    'vimeo.com', 'dailymotion.com', 'bilibili.com', 'reddit.com', 'redd.it']
    .some(domain => host === domain || host.endsWith('.' + domain));
}

async function prepareMediaFormats(tab, site, verify) {
  if (!captureAllowed()) return { ok: true, data: { prefetchSkipped: true } };
  const admission = prefetchGovernor.admit({ tab, site });
  if (!admission.allow) return { ok: true, data: { prefetchSkipped: true,
    ...(admission.retryAfterMs ? { retryAfterMs: admission.retryAfterMs } : {}) } };
  let reply;
  try { reply = await verify(); return reply; }
  finally {
    prefetchGovernor.settle({ ticket: admission.ticket, code: reply?.ok ? 'ok' : reply?.code,
      retryAt: Date.parse(reply?.data?.retryAt || '') });
  }
}

function isPartialMediaUrl(url) {
  return isMediaSegment(url.pathname) || [...url.searchParams.keys()]
    .some(key => /^(?:range|sq|segment|chunk|frag|bytestart|byteend)$/i.test(key));
}

function isMediaSegment(path) {
  return SEGMENT.test(path) || /\/(?:init-\d+|chunk-\d+-\d+)\.[^/]+\.(?:webm|mp4)$/i.test(path);
}

const MAX_MEDIA_RANGE_LENGTH = 17_179_869_184;

function queryByteRange(url) {
  const starts = url.searchParams.getAll('bytestart'), ends = url.searchParams.getAll('byteend');
  if (starts.length !== 1 || ends.length !== 1 || !/^\d+$/.test(starts[0]) || !/^\d+$/.test(ends[0])) return null;
  const start = Number(starts[0]), end = Number(ends[0]);
  if (Number.isSafeInteger(start) && Number.isSafeInteger(end) && start <= end && end < MAX_MEDIA_RANGE_LENGTH)
    return { start, end };
  return null;
}

const TYPED_RANGE_MIME = new Set(['video/mp4','audio/mp4','audio/m4a','audio/x-m4a','video/webm','audio/webm']);
function isBinaryRangeMime(mime) { return ['application/mp4','application/octet-stream','binary/octet-stream'].includes(mime); }
function rangeMime(mime) { return TYPED_RANGE_MIME.has(mime) || isBinaryRangeMime(mime); }

function mediaSliceRange(url, contentLength) {
  if (!url) return null;
  const starts = url.searchParams.getAll('bytestart'), ends = url.searchParams.getAll('byteend'), ranges = url.searchParams.getAll('range');
  if (starts.length > 1 || ends.length > 1 || ranges.length > 1 || ranges.length && (starts.length || ends.length)) return null;
  const pair = queryByteRange(url);
  if (pair) return pair;
  let start, end;
  if (starts.length === 1 && !ends.length && /^\d+$/.test(starts[0]) && Number.isSafeInteger(contentLength) && contentLength > 0) {
    start = Number(starts[0]); end = start + contentLength - 1;
  } else if (ranges.length === 1 && /^\d+-\d+$/.test(ranges[0])) {
    [start,end] = ranges[0].split('-').map(Number);
  }
  return Number.isSafeInteger(start) && Number.isSafeInteger(end) && start >= 0 && end >= start && end < MAX_MEDIA_RANGE_LENGTH ? {start,end} : null;
}

function isRangedMediaCandidate(source) {
  const url = VesperPlayerSource.http(source.url);
  const length = source.bytes ?? source.minimumLength;
  return source.kind === 'direct' && source.rangeResource === true && !source.conflictingValidator
    && Number.isSafeInteger(length) && length > 0 && length <= MAX_MEDIA_RANGE_LENGTH
    && rangeMime(source.mime)
    && !!url && !isPartialMediaUrl(url);
}

// Preserve every non-range parameter byte-for-byte. A shared path, changed
// signature or arbitrary query rewrite is not a relationship between files.
function byteSliceFamily(value) {
  const url = VesperPlayerSource.http(value);
  if (!url || url.hash || url.username || url.password || isMediaSegment(url.pathname)) return null;
  const fields = ['bytestart','byteend','range'];
  if (fields.some(key => url.searchParams.getAll(key).length > 1)) return null;
  if ([...url.searchParams.keys()].some(key => /^(?:bytestart|byteend|range)$/i.test(key) && !fields.includes(key))) return null;
  if (url.searchParams.has('range') && (url.searchParams.has('bytestart') || url.searchParams.has('byteend'))) return null;
  if (url.searchParams.has('byteend') && !url.searchParams.has('bytestart')) return null;
  if (fields.some(key => url.searchParams.has(key) && !(key === 'range' ? /^\d+-\d+$/ : /^\d+$/).test(url.searchParams.get(key)))) return null;
  if (url.searchParams.has('byteend') && !queryByteRange(url)) return null;
  if (url.searchParams.has('range') && !mediaSliceRange(url, 0)) return null;
  const parts = url.search.slice(1).split('&');
  const kept = parts.filter(part => part && !/^(?:bytestart|byteend|range)=/.test(part));
  url.search = kept.length ? '?' + kept.join('&') : '';
  return isPartialMediaUrl(url) ? null : url.href;
}

// Reconstructs canonical full-stream URLs from even a SINGLE byte-sliced request (?bytestart=, ?range=, or 206).
function observedSliceCandidates(sources, witnessed, playerDuration) {
  const groups = new Map();
  for (const source of sources) {
    if (!(source.rangeResource || source.querySlice)
        || !rangeMime(source.mime)
        || !Number.isSafeInteger(source.rangeStart) || !Number.isSafeInteger(source.rangeEnd)) continue;
    const url = VesperPlayerSource.http(source.url);
    if (!url || url.hash || url.username || url.password) continue;
    const range = mediaSliceRange(url, source.rangeEnd - source.rangeStart + 1);
    const conflictingRange = range && (range.start !== source.rangeStart || range.end !== source.rangeEnd);
    const family = byteSliceFamily(source.url);
    if (!family) continue;
    const group = groups.get(family) || { members: [], invalid: false };
    group.invalid ||= !!conflictingRange || source.conflictingValidator;
    group.members.push(source);
    groups.set(family, group);
  }
  const candidates = [];
  for (const [url, { members, invalid }] of groups) {
    if (invalid) continue;
    const witnessedMembers = members.filter(source => witnessed.size === 0 || witnessed.has(source.url));
    if (!witnessedMembers.length) continue;
    const first = witnessedMembers[0];
    // A 200 response to a query slice can identify just the slice, not the full file.
    const tags = new Set(members.filter(source => !source.querySlice).map(source => source.validator).filter(Boolean));
    const totals = new Set(members.filter(source => !source.querySlice).map(source => source.bytes).filter(Boolean));
    if (tags.size > 1 || totals.size > 1 || members.some(source => source.mime !== first.mime)) continue;
    const [total] = totals;
    const [validator] = tags;
    const minimum = Math.max(...witnessedMembers.map(source => source.rangeEnd + 1));
    if (total && minimum > total) continue;
    const candidate = {
      ...first, url, validator,
      seen: Math.max(...witnessedMembers.map(source => source.seen)),
      rangeResource: true, bytes: total ?? null,
      minimumLength: total ? undefined : minimum, wholeRepresentation: false,
      sliceEvidence: witnessedMembers
    };
    if (isRangedMediaCandidate(candidate)) candidates.push(candidate);
  }
  return candidates.map((source,index)=>({source,index,priority:durationPriority(source,playerDuration)}))
    .sort((a,b)=>b.priority-a.priority || a.index-b.index).slice(0,6).map(row=>row.source);
}

function isWholeDirectSource(source) {
  if (!source.wholeRepresentation || source.kind !== 'direct' || source.binaryRange) return false;
  const url = VesperPlayerSource.http(source.url);
  if (!url || isPartialMediaUrl(url)) return false;
  return /^(?:audio|video)\//i.test(source.mime || '') || DIRECT.test(url.href);
}

async function tabState(tabId, { skipSourceLoad = false } = {}) {
  if (!skipSourceLoad) await ensureObservedSourcesLoaded();
  const key = `tab:${tabId}`;
  const cached = tabStates.get(tabId);
  const state = cached || (await chrome.storage.session.get(key))[key]
    || { sources: [], unsupported: null, title: '', duration: null, poster: '' };
  const previousCount = Array.isArray(state.sources) ? state.sources.length : 0;
  state.sources = pruneSourceList(state.sources);
  if (state.sources.length !== previousCount) await chrome.storage.session.set({ [key]: state });
  tabStates.set(tabId, state);
  return state;
}

async function saveTabState(tabId, state, { force = false } = {}) {
  state.sources = pruneSourceList(state.sources);
  if(state.redirects)state.redirects=pruneRedirects(state.redirects);
  tabStates.set(tabId, state);
  const now = Date.now();
  const lastWrite = tabStateWrites.get(tabId) || 0;
  if (!force && now - lastWrite < 1000) {
    if (!tabFlushTimers.has(tabId)) tabFlushTimers.set(tabId, setTimeout(() => {
      tabFlushTimers.delete(tabId);
      void inTabOrder(tabId, async () => {
        const current = tabStates.get(tabId);
        if (current) await saveTabState(tabId, current, { force: true });
      }).catch(() => {});
    }, Math.max(1, 1000 - (now - lastWrite))));
    return;
  }            // the in-memory copy is current; storage catches up later
  tabStateWrites.set(tabId, now);
  await chrome.storage.session.set({ [`tab:${tabId}`]: state });
}

function mediaPage(message, sender) {
  try {
    const frame = new URL(sender.url || sender.tab?.url);
    if (!['http:', 'https:'].includes(frame.protocol)) return null;
    const live = message.pageUrl ? new URL(message.pageUrl) : frame;
    const page = live.protocol === frame.protocol && live.origin === frame.origin ? live : frame;
    page.hash = '';
    return page;
  } catch { return null; }
}

function isYouTubePage(page) {
  return /(?:^|\.)(?:youtube\.com|youtube-nocookie\.com|youtu\.be)$/i.test(page.hostname);
}

async function addSource(tabId, source, redirect = null, requestId = null) {
  const url = VesperPlayerSource.http(source.url);
  if (!Number.isSafeInteger(tabId) || tabId < 0 || !source.documentId || !url
      || isMediaSegment(url.pathname) || !Number.isFinite(source.seen ?? Date.now())) return;
  await ensureObservedSourcesLoaded();
  await inTabOrder(tabId, async () => {
    const state = await tabState(tabId);
    const seen = source.seen ?? Date.now();
    const match = s => s.documentId === source.documentId && s.frameId === source.frameId && s.url === source.url;
    const previous = state.sources.find(match);
    state.sources = state.sources.filter(s => !match(s));
    // The same document can reuse a URL for different programs. Don't use an
    // older strong validator if the latest observation omitted or changed it.
    const conflictingValidator = Boolean(previous && Math.abs(previous.seen - seen) <= SOURCE_TTL
      && (previous.conflictingValidator
        || previous.validator && source.validator && previous.validator !== source.validator
        || previous.bytes && source.bytes && previous.bytes !== source.bytes
        || previous.mime && source.mime && previous.mime !== source.mime));
    // An older callback can arrive after a newer response (including across
    // worker wakeups). Never let it reinstate an old ETag, range or CORS policy.
    const latest = previous && previous.seen > seen ? previous : { ...previous, ...source, seen };
    state.sources.push({ ...latest, conflictingValidator });
    state.sources.sort((a, b) => a.seen - b.seen);
    // The serialized ledger owns completion, including chains continued after restart.
    const recovered = requestId && await completeStoredRedirect(state, { ...source, seen }, requestId);
    await saveTabState(tabId, state,{force:!!redirect || !!recovered});
    await scheduleSourceExpiry();
  });
  await enforceSourceBudget();
}

function sourceLabel(source) {
  const media = source.kind === 'direct' && source.mime.startsWith('audio/') ? 'Audio' : 'Video';
  const format = source.kind === 'direct' ? typeName(source.mime) : source.kind.toUpperCase();
  const size = Number.isSafeInteger(source.bytes) && source.bytes >= 524288 ? mb(source.bytes) : '';
  return {
    token: source.token,
    label: source.kind === 'direct' ? `${format} ${media.toLowerCase()}` : `${format} stream`,
    detail: size ? `${format} · ${size}` : format
  };
}

function verifiedSourceLabel(source, reply) {
  const data = reply.data;
  const facts = VesperMediaEvidence.mediaFacts(reply);
  const format = source.group?.length > 1 ? 'Video' : source.kind === 'direct' ? typeName(source.mime) : source.kind.toUpperCase();
  const count = new Set([...data.choices, ...(data.more || [])].map(choice => choice.index)).size;
  const duration = facts.live === true ? '' : clockText(facts.durationSeconds);
  const best = data.choices[0];
  const tracks = VesperMediaEvidence.trackLabel(facts);
  const media = facts.hasVideo === false && facts.hasAudio === true ? 'Audio' : 'Video';
  const countText = count > 1 ? `${count} formats` : '1 format';
  return {
    token: source.token,
    fingerprint: /^[a-f0-9]{64}$/i.test(data.deliveryFingerprint || '') ? data.deliveryFingerprint : undefined,
    label: [duration, facts.live === true ? 'Live' : '', facts.height ? `${facts.height}p` : '',
      tracks, format, countText].filter(Boolean).join(' · '),
    detail: best?.detail || best?.label || '',
    displayLabel: [media, duration || (facts.live === true ? 'Live' : ''), facts.height ? `${facts.height}p` : ''].filter(Boolean).join(' · '),
    displayDetail: [tracks, countText, best?.container,
      Number.isSafeInteger(best?.sizeBytes) && best.sizeBytes > 0
        ? (best.sizeEstimated ? '≈ ' : '') + mb(best.sizeBytes) : ''].filter(Boolean).join(' · '),
    durationSeconds: facts.durationSeconds
  };
}

function rememberSourceSelections(sources, context) {
  sources = sources.slice(0, 32);
  const now = Date.now();
  for (const [token, selection] of sourceSelections)
    if (selection.expires <= now) sourceSelections.delete(token);
  while (sourceSelections.size + sources.length > 32)
    sourceSelections.delete(sourceSelections.keys().next().value);
  return sources.map((source, index) => {
    const token = crypto.randomUUID();
    sourceSelections.set(token, { ...context, url: source.url, kind: source.kind, mime: source.mime,
      seen: source.seen, validator: source.validator, bytes: source.bytes, minimumLength: source.minimumLength,
      rangeResource: source.rangeResource, querySlice: source.querySlice, rangeStart: source.rangeStart, rangeEnd: source.rangeEnd,
      wholeRepresentation: source.wholeRepresentation, group: source.group,
      sliceEvidence: source.sliceEvidence, experienceCase: source.experienceCase, parentWitnesses:source.parentWitnesses,
      payloadWitnesses:source.payloadWitnesses,
      postDeclaration:source.postDeclaration === true, postDigest:source.postDigest, postEvidence:source.postEvidence, postChangedAt:source.postChangedAt,
      redirectDigest:source.redirectDigest || source.group?.find(item=>item.redirectDigest)?.redirectDigest, missedPost:source.missedPost,
      workerDeclaration: source.workerDeclaration === true, workerObserved: source.workerObserved === true,
      expires: now + 60_000, verified: context.signed ? undefined : source.verified,
      objectProof: context.independentObject && Array.isArray(source.verified?.data?.wholeObjectResources)
        ? {resources:source.verified.data.wholeObjectResources, fingerprint:source.verified.data.deliveryFingerprint,
           expiresAt:Date.parse(source.verified.data.formatsExpireAt || '')} : null });
    if (source.workerDeclaration || source.workerObserved) return {
      token, requiresConfirmation: true, requiresDeclaration: source.workerDeclaration === true,
      label: source.workerDeclaration ? 'Declared ' + source.kind.toUpperCase() + ' stream'
        : 'Detected ' + (source.kind === 'direct' ? typeName(source.mime) + ' file' : source.kind.toUpperCase() + ' stream'),
      detail: new URL(source.url).hostname + (sources.length > 1 ? ' · Source ' + (index + 1) : '')
        + ' · Unconfirmed player match'
    };
    const label = source.verified
      ? verifiedSourceLabel({ ...source, token }, source.verified)
      : sourceLabel({ ...source, token });
    if (context.independentObject || source.payloadSampleMatch) {
      if(source.parentWitnesses)label.requiresPlaybackWitness=true;
      if(source.postDeclaration)label.requiresPostWitness=true;
      delete label.fingerprint;
      label.requiresConfirmation = label.independentConfirmation = true;
      label.payloadSampleMatch = source.payloadSampleMatch === true;
      label.displayDetail = [label.displayDetail, label.payloadSampleMatch
        ? 'Sampled media bytes match · confirm source' : 'Unconfirmed player match'].filter(Boolean).join(' · ');
    }
    return label;
  });
}

// Redirect association is a candidate hint, not proof of playback bytes.
// Only actual GET redirect events and their final successful media response
// may create a binding. Completed associations survive worker suspension in
// session storage as digests; no additional signed resource URLs are retained.
function mediaRedirectScope(details) {
  return !details.incognito && Number.isSafeInteger(details.tabId) && details.tabId >= 0
    && typeof details.documentId === 'string' && details.documentId
    && typeof details.requestId === 'string' && details.method === 'GET';
}
function redirectBindingKey(tab, document, frame, url) {
  return JSON.stringify([tab,document,frame??0,url]);
}
function rememberMediaRedirect(map,key,row,ttl) {
  for (const [id,entry] of map) if (entry.seen < row.seen-ttl) map.delete(id);
  map.delete(key);
  while (map.size >= 128) map.delete(map.keys().next().value);
  map.set(key,row);
}
function pruneRedirects(rows, now=Date.now()) {
  return (Array.isArray(rows)?rows:[]).filter(row=>Number.isFinite(row.seen)
    && row.seen>=now-120000 && row.seen<=now+1000).slice(-16);
}
async function recordRedirect(state,row) {
  const declaredOrigin = await evidenceDigest(row.origin), from = await evidenceDigest(row.from);
  const target = await evidenceDigest(row.target), rows = pruneRedirects(state.redirects);
  const scoped = item => item.document === row.document && item.frame === row.frame;
  const requests = rows.filter(item => scoped(item) && item.requestId === row.requestId);
  if (requests.length > 1) return;
  const pending = requests[0];
  let origin = declaredOrigin, hops = 1;
  if (pending) {
    // Static and tab-scoped listeners can report the same hop, even after restart.
    if (pending.seen === row.seen && pending.target === target
        && (!pending.from || pending.from === from)) return;
    // A request can continue only from its last destination. The persisted
    // root and hop count, not the restarted worker's globals, own continuity.
    if (pending.complete || row.seen < pending.seen) return;
    if (pending.target !== from || row.seen - pending.seen > 30000
        || !Number.isSafeInteger(pending.hops) || pending.hops < 1) {
      // A newer discontinuity cannot certify either the old or the new target.
      state.redirects = rows.map(item => item === pending ? {...item, seen:row.seen, hops:6} : item);
      return;
    }
    origin = pending.origin;
    hops = Math.min(6, pending.hops + 1);
  } else if (declaredOrigin !== from || row.hops !== 1) {
    // A known continuation whose root was superseded/evicted is not a new chain.
    return;
  }
  const match = item => scoped(item) && item.origin === origin;
  const previous = rows.find(match);
  if (previous && (previous.seen > row.seen || pending && previous !== pending)) return;
  state.redirects = [...rows.filter(item => !match(item)), {origin,from,target,document:row.document,
    frame:row.frame,requestId:row.requestId,seen:row.seen,hops,complete:false}].slice(-16);
}
// MV3 may suspend between redirect and response events. The pending
// record already contains the exact request and destination digest.
async function completeStoredRedirect(state, source, requestId) {
  const rows = pruneRedirects(state.redirects);
  const pending = rows.filter(row => !row.complete && row.requestId === requestId
    && row.document === source.documentId && row.frame === (source.frameId ?? 0)
    && Number.isSafeInteger(row.hops) && row.hops >= 1 && row.hops <= 5
    && source.seen >= row.seen && source.seen - row.seen <= 30000);
  if (pending.length !== 1 || pending[0].target !== await evidenceDigest(source.url)) return false;
  state.redirects = rows.map(row => row === pending[0] ? {...row, seen:source.seen, complete:true} : row);
  return true;
}
async function saveRedirect(row) {
  await ensureObservedSourcesLoaded();
  return inTabOrder(row.tab,async()=>{
    const state=await tabState(row.tab,{skipSourceLoad:true});
    await recordRedirect(state,row);
    await saveTabState(row.tab,state,{force:true});
    await scheduleSourceExpiry();
  });
}
function observeMediaRedirect(details) {
  if (!mediaRedirectScope(details) || capturePaused === true
      || !Number.isFinite(details.timeStamp) || ![301,302,303,307,308].includes(details.statusCode)) return;
  const from=VesperPlayerSource.http(details.url), to=VesperPlayerSource.http(details.redirectUrl);
  if (!from || !to || from.protocol!=='https:' || to.protocol!=='https:' || from.href===to.href) return;
  const prior=mediaRedirectRequests.get(details.requestId);
  // A tab-scoped listener can overlap a static media listener.
  if (prior && prior.tab===details.tabId && prior.document===details.documentId
      && prior.frame===(details.frameId??0) && prior.from===from.href
      && prior.target===to.href && prior.seen===details.timeStamp) return;
  const same=prior && prior.tab===details.tabId && prior.document===details.documentId
    && prior.frame===(details.frameId??0) && prior.target===from.href && details.timeStamp>=prior.seen
    && details.timeStamp-prior.seen<=30000;
  // Revoke a previous binding as soon as a new chain starts.
  const origin=same?prior.origin:from.href, hops=same?prior.hops+1:1;
  const key=redirectBindingKey(details.tabId,details.documentId,details.frameId,origin);
  const current=mediaRedirectBindings.get(key);
  // A slower, older request must not replace a newer chain for a reused URL.
  if(current && (same && current.requestId!==details.requestId || current.seen>details.timeStamp)){
    mediaRedirectRequests.delete(details.requestId);return;
  }
  mediaRedirectBindings.delete(key);
  const chain={tab:details.tabId,document:details.documentId,frame:details.frameId??0,origin,
    from:from.href,target:to.href,seen:details.timeStamp,hops,requestId:details.requestId,complete:false};
  // Persist invalidation as well as completion, including rejected overlong chains.
  void saveRedirect(chain).catch(()=>{});
  if (hops>5) { mediaRedirectRequests.delete(details.requestId); return; }
  rememberMediaRedirect(mediaRedirectRequests,details.requestId,chain,30000);
  rememberMediaRedirect(mediaRedirectBindings,key,chain,120000);
}
function finishMediaRedirect(details) {
  if (!mediaRedirectScope(details)) return;
  const chain=mediaRedirectRequests.get(details.requestId);
  if (!chain) return;
  mediaRedirectRequests.delete(details.requestId);
  if (chain.tab!==details.tabId || chain.document!==details.documentId || chain.frame!==(details.frameId??0)
      || chain.target!==VesperPlayerSource.http(details.url)?.href || !Number.isFinite(details.timeStamp)
      || details.timeStamp<chain.seen || details.timeStamp-chain.seen>30000) return;
  const key=redirectBindingKey(chain.tab,chain.document,chain.frame,chain.origin);
  const active=mediaRedirectBindings.get(key);
  if(active?.requestId!==details.requestId || active.target!==chain.target)return;
  const completed={...chain,seen:details.timeStamp,complete:true};
  rememberMediaRedirect(mediaRedirectBindings,key,completed,120000);
  return completed;
}
async function currentMediaRedirect(message,sender) {
  const original=VesperPlayerSource.http(message.playerUrl),tab=sender.tab?.id;
  if (!original || !sender.documentId || !Number.isSafeInteger(tab) || sender.tab?.incognito
      || !Number.isFinite(message.mediaChangedAt) || message.mediaChangedAt<=0
      || matchesNeverCaptureHost({url:original.href,referrer:sender.url})) return null;
  await ensureObservedSourcesLoaded();
  await sourceWrites.get(tab)?.catch(()=>{});
  const state=await tabState(tab),now=Date.now(),origin=await evidenceDigest(original.href);
  const live=mediaRedirectBindings.get(redirectBindingKey(tab,sender.documentId,sender.frameId,original.href));
  const row=pruneRedirects(state.redirects,now).find(item=>item.document===sender.documentId
    && item.frame===(sender.frameId??0) && item.origin===origin);
  if(!row?.complete || live && (!live.complete || live.requestId!==row.requestId)
      || row.seen<message.mediaChangedAt-15000)return null;
  // Require the actual final response to remain in the ordinary scoped source
  // ledger. A digest alone never grants permission to replay a URL.
  for(const item of state.sources) {
    if(item.documentId!==sender.documentId || (item.frameId??0)!==(sender.frameId??0)
        || item.seen<row.seen || item.conflictingValidator
        || matchesNeverCaptureHost({url:item.url,referrer:sender.url}))continue;
    if(await evidenceDigest(item.url)===row.target){
      const latest=mediaRedirectBindings.get(redirectBindingKey(tab,sender.documentId,sender.frameId,original.href));
      if(latest && (!latest.complete || latest.requestId!==row.requestId))return null;
      if(!state.redirects?.includes(row) || !state.sources.includes(item))return null;
      return {...row,target:item.url};
    }
  }
  return null;
}
chrome.webRequest.onBeforeRedirect.addListener(observeMediaRedirect,
  {urls:['http://*/*','https://*/*'],types:['media']});
chrome.webRequest.onBeforeRedirect.addListener(observeMediaRedirect,
  {urls:['*://*.tiktok.com/*','*://*.tiktokcdn.com/*','*://*.tiktokcdn-us.com/*','*://*.tiktokv.com/*'],types:['xmlhttprequest','other']});

// Narrow listeners: only media requests, plus playlist-looking URLs. The worker sleeps otherwise.
const observeMediaResponse = (details) => {
  if (details.incognito || details.method !== 'GET' || ![200, 206].includes(details.statusCode)) return;
  const header = (name) => details.responseHeaders?.find((h) => h.name.toLowerCase() === name)?.value;
  const type = header('content-type') || '';
  const range = header('content-range');
  const rangeMatch = /^bytes\s+(\d+)-(\d+)\/(\d+)$/i.exec(range || '');
  const rangeStart = rangeMatch ? Number(rangeMatch[1]) : null;
  const rangeEnd = rangeMatch ? Number(rangeMatch[2]) : null;
  const total = rangeMatch ? Number(rangeMatch[3]) : null;
  const contentLength = header('content-length') === undefined ? null : Number(header('content-length'));
  const bytes = Number.isSafeInteger(total) && total > 0 ? total
    : Number.isSafeInteger(contentLength) && contentLength > 0 ? contentLength : null;
  const fullRange = !!(details.statusCode === 206 && rangeMatch
    && Number.isSafeInteger(rangeStart) && Number.isSafeInteger(rangeEnd) && Number.isSafeInteger(total)
    && rangeStart === 0 && rangeEnd + 1 === total && total > 0
    && (contentLength === null || Number.isSafeInteger(contentLength) && contentLength === total));
  const isPlaylist = /\.(m3u8|mpd)(\?|$)/i.test(details.url) || /mpegurl|dash\+xml/i.test(type);
  const rawTag = header('etag')?.trim();
  const encoding = header('content-encoding')?.trim().toLowerCase();
  const validRange = details.statusCode === 206 && rangeMatch
    && Number.isSafeInteger(rangeStart) && Number.isSafeInteger(rangeEnd)
    && Number.isSafeInteger(total) && rangeStart >= 0 && rangeEnd >= rangeStart && rangeEnd < total
    && (contentLength === null || contentLength === rangeEnd - rangeStart + 1);
  const validator = !isPlaylist && (!encoding || encoding === 'identity')
    && (details.statusCode === 200 && !range || validRange)
    && rawTag && /^"[^"\x00-\x20\x7f]{1,254}"$/.test(rawTag) ? rawTag : null;
  const mime = type.split(';')[0].trim().toLowerCase();
  const binary = !isPlaylist && isBinaryRangeMime(mime);
  const sliceUrl = details.statusCode === 200 && !range
    && rangeMime(mime)
    && (details.url.includes('bytestart=') || details.url.includes('range='))
    ? VesperPlayerSource.http(details.url) : null;
  const slice = sliceUrl && mediaSliceRange(sliceUrl, contentLength);
  const querySlice = !!slice && (contentLength === null || contentLength === slice.end - slice.start + 1);
  const binaryRange = binary && !!(validRange || querySlice);
  if (!isPlaylist && !(details.type === 'media' || DIRECT.test(details.url) || /^(?:audio|video)\//i.test(type) || binaryRange)) return;
  const redirect=finishMediaRedirect(details);
  return addSource(details.tabId, {
    url: details.url,
    kind: VesperPlayerSource.kind(details.url, type), mime, bytes, validator,
    // Store only the CORS policy, not request cookies or response secrets.
    corsOrigin: (() => {
      const value = header('access-control-allow-origin')?.trim();
      if (value === '*') return value;
      try { return new URL(value).origin === value ? value : null; } catch { return null; }
    })(),
    corsCredentials: header('access-control-allow-credentials')?.trim() === 'true',
    corsExposeEtag: (header('access-control-expose-headers') || '').split(',').some(name => name.trim().toLowerCase() === 'etag'),
    corsExposeWildcard: (header('access-control-expose-headers') || '').split(',').some(name => name.trim() === '*'),
    // This means headers describe the whole representation; VESPER still fetches and validates the URL itself.
    wholeRepresentation: !isPlaylist && !binaryRange && (details.statusCode === 200 && !range && !querySlice || fullRange),
    binaryRange,
    rangeResource: !isPlaylist && !!validRange,
    querySlice,
    rangeStart: validRange ? rangeStart : querySlice ? slice.start : null,
    rangeEnd: validRange ? rangeEnd : querySlice ? slice.end : null,
    unexpectedRange: details.statusCode === 200 && !!range,
    requestType: details.type, typedManifest: details.typedManifest === true,
    documentId: details.documentId, frameId: details.frameId, seen: details.timeStamp
  },redirect,mediaRedirectScope(details) ? details.requestId : null).catch(() => {});
 };
chrome.webRequest.onResponseStarted.addListener(observeMediaResponse,
  { urls: ['http://*/*', 'https://*/*'], types: ['media'] }, ['responseHeaders']);
chrome.webRequest.onResponseStarted.addListener(observeMediaResponse, {
  urls: ['*://*/*.m3u8*', '*://*/*.mpd*', '*://*/*.mp4*', '*://*/*.m4v*', '*://*/*.webm*', '*://*/*.m4a*',
    '*://*/*.mp3*', '*://*/*.opus*', '*://*/*.flac*', '*://*/*.wav*', '*://*/*manifest*', '*://*/*playlist*',
    '*://*/*videoplayback*', '*://*/*bytestart=*', '*://*.googlevideo.com/*',
    '*://*.bilivideo.com/*', '*://*.bilivideo.cn/*', '*://video.twimg.com/*',
    '*://*.tiktok.com/video/*', '*://*.tiktokcdn.com/*', '*://*.tiktokcdn-us.com/*', '*://*.tiktokv.com/*',
    '*://*.vimeocdn.com/*', '*://*.fbcdn.net/*', '*://*.cdninstagram.com/*', '*://*.redd.it/*'],
  types: ['xmlhttprequest', 'other']
}, ['responseHeaders']);

chrome.tabs.onUpdated.addListener((tabId, change) => {
  if (change.status === 'loading' && change.url) {
    void inTabOrder(tabId, async () => {
      await mediaWatchesReady;
      forgetTab(tabId);                        // the page is gone; its sources go with it
      await unwatchTab(tabId);
      clearMediaPrefetch(tabId);
      await chrome.storage.session.remove(`tab:${tabId}`);
      await clearBrowserChoicesForTab(tabId);
      await clearFormatSessions(tabId);
      await clearSourceLeasesForTab(tabId);
      await chrome.action.setBadgeText({ tabId, text: '' });
    }).catch(() => {});
  }
});
chrome.tabs.onRemoved.addListener(tabId => inTabOrder(tabId, async () => {
  await mediaWatchesReady;
  forgetTab(tabId);
  await unwatchTab(tabId);
  clearMediaPrefetch(tabId);
  await chrome.storage.session.remove(`tab:${tabId}`);
  await clearBrowserChoicesForTab(tabId);
  await clearFormatSessions(tabId);
  await clearSourceLeasesForTab(tabId);
}).catch(() => {}));

async function mediaAuthorization(pageUrl, sender, { userGesture = false, candidateUrls = [] } = {}) {
  if (!userGesture || sender?.tab?.incognito) return {};
  const frame = Number.isInteger(sender?.tab?.id) ? {
    tabId: sender.tab.id, frameId: sender.frameId ?? 0,
    ...(sender.documentId ? { documentId: sender.documentId } : {})
  } : undefined;
  const [enriched, candidateCredentials] = await Promise.all([
    withSignIn([{ url: pageUrl, referer: sender?.url || pageUrl, userAgent: navigator.userAgent }],
      { frame, userGesture, mediaPicker: true, pageScope:sender?.url }),
    collectHostCredentials(candidateUrls, pageUrl, sender)
  ]);
  const pageCredentials = enriched.scopedCredentials || [];
  const hostCredentials = [...new Map([...pageCredentials,...candidateCredentials.filter(item=>!pageCredentials.some(page=>page.url===item.url))]
    .map(item=>[item.url,item])).values()].slice(0,12);
  if (!enriched.authorized && !hostCredentials.length) return {};
  return {
    authorized: true,
    mediaAuth: enriched.authorized ? enriched.items[0] : { url: pageUrl, kind: 'http', referer: sender?.url || pageUrl, userAgent: navigator.userAgent },
    ...(hostCredentials.length ? { hostCredentials } : {})
  };
}

function frameBrowserBodyProof(state, message, sender, useSignIn = false) {
  const page = mediaPage(message, sender);
  const url = VesperPlayerSource.http(message.playerUrl);
  if (!page || !url || sender.tab?.incognito || !bodyScope(sender)
      || VesperPlayerSource.identity(message.playerPageUrl || message.pageUrl) !== VesperPlayerSource.identity(page.href)
      || !Number.isInteger(message.generation) || message.generation < 1
      || !Number.isFinite(message.mediaChangedAt) || message.mediaChangedAt <= 0
      || !VesperBrowserBody.eligibleHttpMedia(url.href)
      || message.workerMediaSource === true || message.serviceWorkerPlayback === true
      || (VesperEvidenceGraph.expiresAt(url.href) ?? Infinity) <= Date.now()
      || isPartialMediaUrl(url)) return null;
  const now = Date.now();
  const observed = state.sources.find(source => source.url === url.href
    && source.documentId === sender.documentId && (source.frameId ?? 0) === (sender.frameId ?? 0)
    && source.kind === 'direct' && !source.conflictingValidator
    && (source.wholeRepresentation && ['media', 'xmlhttprequest', 'other'].includes(source.requestType)
      || ['media', 'xmlhttprequest'].includes(source.requestType) && source.rangeResource === true)
    && source.seen >= Math.max(now - SOURCE_TTL, message.mediaChangedAt - 15000) && source.seen <= now + 1000);
  if (!observed) return null;
  const proof = { url: url.href, etag: observed.validator, length: observed.bytes, mime: observed.mime };
  const origin = new URL(sender.url).origin;
  if (url.origin === origin) proof.credentials = useSignIn ? 'same-origin' : 'omit';
  if (url.origin !== origin) {
    // Only an actual CORS-readable media representation with an exposed
    // validator can be copied from a different origin. The server must
    // permit the subsequent If-Match preflight and expose the new ETag too.
    const credentialed = message.playerCrossOrigin === 'use-credentials';
    if ((!observed.corsExposeEtag && !(observed.corsExposeWildcard && !credentialed))
        || ![origin, '*'].includes(observed.corsOrigin)) return null;
    if (credentialed && (observed.corsOrigin !== origin || !observed.corsCredentials)) return null;
    proof.corsOrigin = origin;
    proof.credentials = credentialed ? 'include' : 'omit';
  }
  return VesperBrowserBody.validMediaProof(proof, url.href, origin) ? proof : null;
}

async function observedBrowserBodyProof(state, message, sender, useSignIn) {
  if (!message || message.workerMediaSource === true) return null;
  if (message.serviceWorkerPlayback === true) {
    // Never replay the opaque player URL: a service worker may serve different
    // bytes for a fetch. Only a completed browser-observed redirect to a
    // separately identifiable representation may be offered for confirmation.
    const page = mediaPage(message, sender);
    const original = VesperPlayerSource.http(message.playerUrl);
    if (!page || !original || !bodyScope(sender) || !useSignIn || !await signInEnabled()
        || message.prefetch === true || message.multiplePlayers !== false
        || !Number.isSafeInteger(message.generation) || message.generation < 1
        || !/^player-\d{1,12}$/.test(message.playerKey || '')
        || VesperPlayerSource.identity(message.playerPageUrl) !== VesperPlayerSource.identity(page.href)) return null;
    const redirect = await currentMediaRedirect(message,sender);
    if (!redirect || redirect.target===original.href || !VesperBrowserBody.eligibleHttpMedia(redirect.target)) return null;
    const current = await tabState(sender.tab.id);
    const candidate = declaredPostCandidate(redirect.target,current.sources,sender);
    if (!candidate || candidate.querySlice || !candidate.validator
        || !Number.isSafeInteger(candidate.bytes) || candidate.bytes <= 0 || candidate.bytes > MAX_MEDIA_RANGE_LENGTH
        || !/^(?:audio|video)\/(?:mp4|webm)$/.test(candidate.mime || '')
        || (VesperEvidenceGraph.expiresAt(candidate.url)??Infinity)<=Date.now()
        || !(isWholeDirectSource(candidate) || isRangedMediaCandidate(candidate))) return null;
    return {url:candidate.url,etag:candidate.validator,length:candidate.bytes,mime:candidate.mime,
      workerFetch:true,credentials:'include',controlledRedirect:true,
      redirectReceipt:await evidenceDigest(JSON.stringify([redirect.requestId,redirect.target]))};
  }
  const frameProof = frameBrowserBodyProof(state, message, sender, useSignIn);
  if (frameProof && (frameProof.credentials !== 'include' || useSignIn))
    return frameProof;

  const page = mediaPage(message, sender);
  if (!page || !bodyScope(sender)
      || VesperPlayerSource.identity(message.playerPageUrl) !== VesperPlayerSource.identity(page.href)
      || !Number.isInteger(message.generation) || message.generation < 1) return null;
  const now = Date.now();
  const changedAt = message.mediaChangedAt;
  if (!Number.isFinite(changedAt) || changedAt <= 0 || changedAt > now + 1000) return null;
  const scoped = (state.sources || []).filter(s =>
    s.documentId === sender.documentId && (s.frameId ?? 0) === (sender.frameId ?? 0)
    && !s.conflictingValidator && (VesperEvidenceGraph.expiresAt(s.url) ?? Infinity) > now
    && s.seen >= Math.max(now - sourceLifetime(s), changedAt - 15000) && s.seen <= now + 1000
  );
  const playerUrl = VesperPlayerSource.http(message.playerUrl);
  // A segmented append is not a self-contained playback file. Do not turn
  // the last remaining standalone-looking track into an automatic copy.
  if (!playerUrl && (await partialPlaybackResources(scoped, message)).size) return null;
  const canonical = new Set((Array.isArray(message.playerCanonicalUrls) ? message.playerCanonicalUrls : [])
    .slice(0, MAX_PLAYBACK_WITNESSES).map(raw => VesperPlayerSource.http(raw)?.href).filter(Boolean));
  const witnessedUrls = await matchPlaybackFingerprints(scoped, message.playerResourceFingerprints);
  if (playerUrl && isPartialMediaUrl(playerUrl)) witnessedUrls.add(playerUrl.href);
  const slices = observedSliceCandidates(scoped, witnessedUrls).filter(s =>
    (s.seen >= changedAt - 15_000 && canonical.has(s.url))
    || s.sliceEvidence.some(member => witnessedUrls.has(member.url)));
  const options = playerUrl
    ? isPartialMediaUrl(playerUrl) ? slices : scoped.filter(s => s.url === playerUrl.href
        && !s.conflictingValidator && (isWholeDirectSource(s) || s.validator && isRangedMediaCandidate(s))
        && (s.validator || s.bytes > 0 && /^(?:video|audio)\/mp4$/.test(s.mime)))
    : [
        ...scoped.filter(s => (canonical.has(s.url) || witnessedUrls.has(s.url)) && isWholeDirectSource(s)),
        ...slices
      ];

  // A single file can replace the player only when its identity is unambiguous.
  const unique = new Map(options.map(option => [option.url, option]));
  if (unique.size !== 1) return null;
  const [source] = unique.values();
  if (!VesperBrowserBody.eligibleHttpMedia(source.url) || source.sliceEvidence && !source.validator) return null;
  const scope = bodyScope(sender);
  const graph = VesperEvidenceGraph.create({ limits: { nodes: 16, edges: 24 } });
  const decision = graph.assessPicker({ scope, playerKey: 'body', generation: message.generation,
    sourceUrl: playerUrl?.href || '', candidates: [{
      url: source.url, kind: source.kind, direct: playerUrl?.href === source.url,
      witnessed: witnessedUrls.has(source.url) || canonical.has(source.url)
        || source.sliceEvidence?.some(member => witnessedUrls.has(member.url)),
      verified: false, compatible: !source.conflictingValidator
    }] });
  if (!decision.rows[0]?.compatible || !decision.rows[0].exact && !decision.rows[0].witnessed) return null;
  return {
    url: source.url, etag: source.validator || undefined, length: source.bytes || null,
    minimumLength: source.minimumLength, mime: source.mime, workerFetch: true,
    credentials: useSignIn && new URL(source.url).protocol === 'https:' ? 'include' : 'omit'
  };
}

function playbackWitnesses(values, limit = MAX_PLAYBACK_WITNESSES) {
  return [...new Set((Array.isArray(values)?values:[]).slice(0,limit)
    .filter(value=>typeof value==='string'&&/^[a-f0-9]{64}$/.test(value)))].sort();
}
async function matchPlaybackFingerprints(sources, fingerprints) {
  const expected = new Set(playbackWitnesses(fingerprints));
  if (!expected.size) return new Set();
  const matches = await Promise.all(sources.slice(0, MAX_SOURCES).map(async source => {
    try { return expected.has(await sourceIdentity(source.url)) ? source.url : null; }
    catch { return null; }
  }));
  return new Set(matches.filter(Boolean));
}

// Negative evidence only: exact full-body initialization/fragment witnesses
// cannot authorize a resource, but can rule it out as a standalone file.
async function partialPlaybackResources(scoped, message) {
  const witnessed = new Set(playbackWitnesses(message.playerResourceFingerprints));
  const partial = playbackWitnesses(message.playerPartialFingerprints).filter(digest => witnessed.has(digest));
  if (!partial.length) return new Set();
  return matchPlaybackFingerprints(scoped, partial);
}

async function browserBodyMediaProof(message, sender, { worker = false } = {}) {
  if (!message || !Number.isSafeInteger(sender.tab?.id)) return { ok: false, code: 'missing' };
  const useSignIn = await useBrowserSignIn();
  const state = await tabState(sender.tab.id);
  const proof = worker ? await observedBrowserBodyProof(state, message, sender, useSignIn)
    : frameBrowserBodyProof(state, message, sender, useSignIn);
  if (proof?.credentials === 'include' && !useSignIn)
    return { ok: false, code: 'sign-in', message: 'Browser sign-in is disabled.' };
  if (!proof) return { ok: false, code: 'missing', message: 'No current verified browser file is available.' };
  // Fetch only after current site rules are confirmed. Nothing from the browser's
  // cookie store is sent to the native engine.
  if (!(await refreshNeverCaptureHosts()) || matchesNeverCaptureHost({url:proof.url,referrer:sender.url}))
    return { ok:false,code:'blocked',message:'VESPER could not confirm that this site permits native acquisition.' };
  // Recheck the observation after asynchronous policy and consent queries.
  const currentSignIn = await useBrowserSignIn();
  const latest = await tabState(sender.tab.id);
  const current = worker ? await observedBrowserBodyProof(latest, message, sender, currentSignIn)
    : frameBrowserBodyProof(latest, message, sender, currentSignIn);
  if (!VesperBrowserBody.sameMediaProof(proof, current)
      || matchesNeverCaptureHost({url:proof.url,referrer:sender.url}))
    return {ok:false,code:'source-changed',message:'The verified browser file changed. Refresh the formats.'};
  return { ok:true, data:proof };
}

// Which evidence route is asked first for a single-video page with observed player traffic. The evidence
// graph binds the observed sources to the player's current generation; if they compete without a clear
// association, the site's own identity lookup goes first. Both routes remain fallbacks for each other.
function lookupPlan({ scope, message, source, possibleSources, changedAt, adapterPromising }) {
  const graph = VesperEvidenceGraph.create({ limits: { nodes: 96, edges: 192 } });
  const playerKey = 'player';
  const generation = Number.isSafeInteger(message.generation) && message.generation > 0 ? message.generation : 1;
  // Matches the observed-source window used by playerOptions: manifests often precede loadstart.
  graph.observePlayer({ scope, playerKey, generation, sourceUrl: source?.href || '', at: changedAt ? changedAt - 15_000 : 0 });
  for (const item of possibleSources.slice(0, 16))
    graph.observeRequest({ scope, url: item.url, kind: item.kind || 'unknown', playerKey, generation,
      at: Number.isFinite(item.seen) ? item.seen : 0 });
  const { candidates } = graph.associate({ scope, playerKey });
  // This short-lived graph has only player and request edges. Ranking cannot
  // manufacture stronger provenance here; exact current evidence decides the
  // lookup order, never permission to download or source identity on its own.
  const decisive = candidates.filter(candidate => candidate.exactPlayerUrl
    && candidate.currentGeneration && !candidate.fragmentOnly && !candidate.stale
    && (candidate.expiresAt == null || candidate.expiresAt > Date.now())
    && possibleSources.some(item => item.url === candidate.url)).length === 1;
  return VesperPlanner.createRun({
    intent: { explicit: true, scoped: true, wants: 'media' },
    selection: { decisive, exactObserved: decisive, ambiguous: false },
    sources: candidates.map(candidate => ({ key: candidate.url, kind: candidate.kind, provenance: candidate.provenance, verified: false })),
    capabilities: { adapter: true, generic: false },
    experience: { adapterPromising: adapterPromising || !decisive && candidates.length > 1 }
  });
}

// Keep the entire plausible set, not just the selected URL. New or changed
// competing responses invalidate an unconfirmed worker choice.
function workerObservedCandidates(sources, documentId, frame, changedAt, now, player, trace) {
  const plausible = sources.filter(item => item.documentId === documentId
    && (item.frameId ?? 0) === frame && Number.isFinite(item.seen)
    && item.seen >= now - sourceLifetime(item) && item.seen <= now + 1000
    && item.seen >= changedAt - 2000 && item.seen >= now - 30000);
  trace?.('worker-candidate-scope', { responses: sources.length, scoped: plausible.length });
  // Count viable whole-resource candidates, not every fragment response.
  // Fragment and initialization traffic is not a complete competing delivery.
  const complete = plausible.filter(item => ['hls','dash'].includes(item.kind) || isWholeDirectSource(item));
  const eligible = complete.filter(item => {
    const url = VesperPlayerSource.http(item.url);
    const accepted = url?.protocol === 'https:' && !url.search && !isPartialMediaUrl(url)
      && !item.conflictingValidator && (['hls', 'dash'].includes(item.kind)
        || item.kind === 'direct' && isWholeDirectSource(item)
          && Number.isSafeInteger(item.bytes) && item.bytes >= 1024
          && (player.kind === 'audio' ? item.mime?.startsWith('audio/') : item.mime?.startsWith('video/')));
    trace?.('worker-candidate-checked', { sourceKind: item.kind, mime: item.mime, bytes: item.bytes,
      query: !!url?.search, conflict: !!item.conflictingValidator, eligible: !!accepted }, item.url);
    return accepted;
  });
  // An opaque signed/conflicting whole source remains ambiguous; do not ignore it.
  if (eligible.length !== complete.length || !eligible.length || eligible.length > 3) {
    trace?.('worker-candidates-refused', { reason: eligible.length ? 'too-many-eligible-candidates' : 'no-eligible-responses', candidates: eligible.length });
    return null;
  }
  return eligible;
}

function workerCandidateSnapshot(sources) {
  return JSON.stringify(sources.map(item => JSON.stringify([
    item.url, item.kind, item.validator, item.bytes, item.mime
  ])).sort());
}

function playerActiveForWatch(message) {
  return message.playerPlaying === true || message.playerHasMedia === true;
}

// The resolver may verify an independently downloadable rendition of
// controlled playback without claiming that it is the service worker's bytes.
// Only explicit source confirmation can authorize a subsequent format choice.
function independentMediaMatch(player, reply) {
  const facts = VesperMediaEvidence.mediaFacts(reply);
  return !!reply?.ok && !!reply.data?.choices?.length && !!facts.durationSeconds
    && facts.live !== true && (player.kind === 'audio' ? facts.hasAudio === true
      : facts.hasVideo === true || !!facts.height)
    && VesperMediaEvidence.matchesPlayback(player, facts);
}

// Search only observed parent manifests. Native parsing must enumerate every
// segment of each competing single-rendition catalogue and establish a unique
// edge back to a recent append witness. Never authorize an opaque worker.
// Both object discovery paths reserve the same bounded budget, and never
// probe a catalogue already included in the first wave.
function reservedParentCandidates(message,sender,state,ranked,now) {
  if (!sender.documentId || !Number.isSafeInteger(sender.tab?.id) || message.workerMediaSource
      || !diagnosticCaseId(message.attempt) || !playbackWitnesses(message.recentAppendFingerprints,12).length
      || !Number.isFinite(message.mediaChangedAt) || message.mediaChangedAt <= 0 || message.mediaChangedAt > now+1000) return [];
  const parents = recentParents(state.sources,sender.documentId,sender.frameId??0,message.mediaChangedAt,now);
  return parents.length <= 2 && parents.every(parent=>!parent.conflictingValidator
    && !matchesNeverCaptureHost({url:parent.url,referrer:sender.url})
    && !ranked.some(item=>(item.group||[item]).some(member=>member.url===parent.url))) ? parents : [];
}

async function recoverReservedParent(parents,checked,message,sender,page,player,trace,deadline,signal) {
  if (signal?.aborted) return discoveryCancelled();
  if (!parents.length || Date.now() >= deadline
      || checked.some(({reply})=>SOCIAL_LOOKUP_STOPS.has(reply?.code) || reply?.code==='expired-selection'
        || !reply?.ok && !VesperPlanner.discoveryCanContinue(reply))) return null;
  const latest = await tabState(sender.tab.id);
  const current = recentParents(latest.sources,sender.documentId,sender.frameId??0,message.mediaChangedAt,Date.now());
  if (await parentSetDigest(current) !== await parentSetDigest(parents)) return null;
  return recoverObservedParent(message,sender,page,player,latest,trace,deadline,signal);
}

// Recheck the exact document, player, request and currently appended witness at
// asynchronous boundaries. This is a negative guard, not new acquisition proof.
async function currentParentPlayback(message, sender, witnesses, stage = 'discover') {
  if (!Number.isSafeInteger(sender.tab?.id) || !sender.documentId
      || !diagnosticCaseId(message.attempt) || !Array.isArray(witnesses) || !witnesses.length) return false;
  let timer;
  try {
    const reply = await Promise.race([
      chrome.tabs.sendMessage(sender.tab.id, {type:'vesper-probe-current', stage,
        attempt:message.attempt, generation:message.generation, playerKey:message.playerKey,
        witnesses:witnesses.slice(0,12), controlled:message.serviceWorkerPlayback===true},
      {documentId:sender.documentId,frameId:sender.frameId??0}),
      new Promise(resolve=>{timer=setTimeout(()=>resolve(null),750)})
    ]);
    return reply?.ok===true;
  } catch { return false; } finally { clearTimeout(timer); }
}

async function recoverObservedParent(message,sender,page,player,state,trace,deadline=Date.now()+VERIFY_DEADLINE_MS,signal) {
  if (signal?.aborted) return discoveryCancelled();
  if(message.workerMediaSource===true
      || VesperPlayerSource.http(message.playerUrl) || !player.kind || !diagnosticCaseId(message.attempt)
      || Date.now()>=deadline) return null;
  const witnesses=playbackWitnesses(message.recentAppendFingerprints,12);
  if(!witnesses.length)return null;
  const tab=sender.tab.id,frame=sender.frameId??0,changedAt=message.mediaChangedAt;
  const parents=recentParents(state.sources,sender.documentId,frame,changedAt,Date.now());
  if(!parents.length||parents.length>2||parents.some(item=>item.conflictingValidator
    || matchesNeverCaptureHost({url:item.url,referrer:sender.url})))return null;
  const parentSet=await parentSetDigest(parents);
  const stillCurrent=async candidate=>{
    if(!await refreshNeverCaptureHosts()||matchesNeverCaptureHost({url:candidate.url,referrer:sender.url}))return false;
    return currentParentPlayback(message, sender, witnesses);
  };
  const admission=parentGovernor.admit({tab,site:page.hostname});
  if(!admission.allow)return {ok:false,code:'rate-limited',data:{retryAt:new Date(Date.now()+(admission.retryAfterMs||5000)).toISOString()}};
  let checked,stop;
  try{
    checked=await verifyObservedSerial(parents,{auth:{},pageUrl:page.href,title:message.title,tab,
      deadline,trace,stillCurrent,playbackFingerprints:witnesses,signal,
      verificationScope:message.refresh!==true?await formatScope(message,sender):null},2);
    stop=checked.find(row=>SOCIAL_LOOKUP_STOPS.has(row.reply?.code)||row.reply?.code==='expired-selection')?.reply;
  }finally{parentGovernor.settle({ticket:admission.ticket,code:stop?.code??(checked?.every(row=>row.reply?.ok)?'ok':undefined),
    retryAt:Date.parse(stop?.data?.retryAt||'')});}
  if(stop)return stop;
  if(checked.length!==parents.length||checked.some(({reply})=>!reply?.ok||reply.data?.playbackCatalogueComplete!==true))return bestRefusal(checked)||null;
  // An incomplete or malformed competing catalogue cannot establish uniqueness.
  if(checked.some(({reply})=>!Number.isInteger(reply.data.playbackMatches) || reply.data.playbackMatches<0
      || !Array.isArray(reply.data.playbackWitnesses)
      || reply.data.playbackWitnesses.length!==reply.data.playbackMatches
      || reply.data.playbackMatches>0 && !VesperMediaEvidence.manifestMatches(reply,witnesses)))return null;
  const matched=checked.filter(({reply})=>VesperMediaEvidence.manifestMatches(reply,witnesses)>0);
  if(matched.length!==1)return null;
  const {source,reply}=matched[0], proof=reply.data.playbackWitnesses, choice=reply.data.choices?.[0];
  if(!independentMediaMatch(player,reply)||reply.data.isLive!==false||!(player.kind==='audio'?choice?.hasAudio===true:choice?.hasVideo===true)
      ||!Array.isArray(proof)||!proof.length||proof.length!==reply.data.playbackMatches||!proof.every(digest=>witnesses.includes(digest)))return null;
  if(await parentSetDigest(recentParents((await tabState(tab)).sources,sender.documentId,frame,changedAt,Date.now()))!==parentSet
      || !await stillCurrent(source))return expiredFormats();
  return {ok:true,data:{title:message.title,sourceChoices:rememberSourceSelections([{...source,verified:reply,parentWitnesses:proof}],{
    identity:VesperPlayerSource.identity(page.href),tab,frame,documentId:sender.documentId,generation:message.generation,playerKey:message.playerKey,
    playerUrl:message.playerUrl||'',playerFacts:player,title:message.title,signed:false,independentObject:true,independentDirect:false,
    independentControlled:message.serviceWorkerPlayback===true,independentSinglePlayer:false,independentWorker:false,parentSet,parentChangedAt:changedAt
  })}};
}

// A site-declared independent rendition is not the service worker's bytes.
function feedDeclarationChangedAt(message,sender,page) {
  const frame=VesperPlayerSource.http(sender.url);
  const frameIdentity=VesperPlayerSource.identity(sender.url);
  if (!frame || frame.origin!==page?.origin || !/^https?:/.test(frameIdentity||'')
      || VesperPlayerSource.identity(message.playerPageUrl)!==VesperPlayerSource.identity(page.href)
      || !sender.documentId || !Number.isFinite(message.mediaChangedAt) || message.mediaChangedAt<=0
      || message.mediaChangedAt>Date.now()+1000 || !playerActiveForWatch(message)) return null;
  return message.mediaChangedAt;
}

function postDeclarationUrls(message,sender,page) {
  const identity=VesperPlayerSource.identity(page?.href)||'';
  if (message.prefetch === true || sender.tab?.incognito
      || message.multiplePlayers !== false || !/^(?:tiktok:\d{10,24}|instagram:[\w-]{1,128})$/.test(identity)
      || VesperPlayerSource.identity(sender.url) !== VesperPlayerSource.identity(page.href)
        && feedDeclarationChangedAt(message,sender,page)===null
      || !Array.isArray(message.postResourceUrls)) return [];
  return [...new Set(message.postResourceUrls.slice(0,12).map(value=>VesperPlayerSource.declaredMediaUrl(value,identity.split(':')[0]))
    .filter(url=>url && VesperBrowserBody.eligibleHttpMedia(url) && byteSliceFamily(url)===url
      && (VesperEvidenceGraph.expiresAt(url)??Infinity)>Date.now()))];
}

// Preserve observed extent/validator constraints for a declared rendition.
// An unusable or contradictory observed family must not become an unconstrained URL probe.
function declaredPostCandidate(url,sources,sender,changedAt=null) {
  const now=Date.now();
  const family=sources.filter(item=>item.documentId===sender.documentId && (item.frameId??0)===(sender.frameId??0)
    && item.seen>=now-sourceLifetime(item) && item.seen<=now+1000 && byteSliceFamily(item.url)===url);
  if (family.some(item=>item.conflictingValidator || item.unexpectedRange)) return null;
  // Feed state can contain many posts. Require actual current-document traffic
  // for the named rendition; never promote a preloaded or unobserved URL.
  if (changedAt!==null && !family.some(item=>item.seen>=changedAt-15000)) return null;
  if (!family.length) return {url,kind:'direct',mime:'video/mp4',seen:now};
  const whole=family.find(item=>item.url===url && isWholeDirectSource(item));
  const ranges=family.filter(item=>item.rangeResource || item.querySlice);
  if (ranges.length) {
    const ranged=observedSliceCandidates(family,new Set(family.map(item=>item.url))).find(item=>item.url===url);
    if (!ranged || whole && (ranged.bytes!=null && ranged.bytes!==whole.bytes
        || ranged.validator && whole.validator && ranged.validator!==whole.validator
        || ranged.minimumLength>whole.bytes)) return null;
    return ranged;
  }
  return whole || family.find(item=>item.url===url && isRangedMediaCandidate(item)) || null;
}

function verifiedPayloadSamples(reply, requested, kind) {
  const values=kind==='audio' ? reply?.data?.playbackAudioSamples : reply?.data?.playbackVideoSamples;
  return reply?.ok && Array.isArray(values) && values.length<=16 && new Set(values).size===values.length
    && values.every(value=>requested.includes(value)) ? values : [];
}

// A window MediaSource can be attached via srcObject rather than a Blob URL.
function attachedObjectEvidence(message) {
  return !message.playerUrl && message.workerMediaSource !== true && message.playerHasMedia === true
    && (playbackWitnesses(message.playerResourceFingerprints).length > 0
      || playbackWitnesses(message.playerPayloadFingerprints,16).length >= 2);
}

async function independentObjectOptions(message, sender, page, player, missedPost = null, requireExact = false, requireSamples = false, signal = undefined) {
  if (signal?.aborted) return discoveryCancelled();
  const trace = developmentDiagnosticsEnabled() && !sender.tab?.incognito && message.prefetch !== true
    ? (code, facts, resource) => developmentStep(message, sender, page, 'independent-object', code, facts, resource) : null;
  const direct = (message.serviceWorkerPlayback === true || requireExact)
    && message.multiplePlayers === false && VesperPlayerSource.http(message.playerUrl);
  const attached = attachedObjectEvidence(message);
  trace?.('object-route-entered', { worker: message.workerMediaSource === true, multiplePlayers: message.multiplePlayers === true,
    expectedDurationMs: Math.round((player.durationSeconds || 0) * 1000), generation: message.generation });
  if (message.prefetch === true || sender.tab?.incognito || !sender.documentId || !Number.isSafeInteger(sender.tab?.id)
      || VesperPlayerSource.identity(message.playerPageUrl) !== VesperPlayerSource.identity(page.href)
      || !/^player-\d{1,12}$/.test(message.playerKey || '') || !Number.isSafeInteger(message.generation)
      || message.generation < 1 || !player.durationSeconds || player.live === true || !playerActiveForWatch(message)
      || (!direct && !attached && !/^blob:/i.test(message.playerUrl || '') && message.workerMediaSource !== true)) return null;
  const now = Date.now(), frame = sender.frameId ?? 0, tab = sender.tab.id;
  const changedAt = message.mediaChangedAt;
  if (!Number.isFinite(changedAt) || changedAt <= 0 || changedAt > now + 1000) return null;
  await ensureObservedSourcesLoaded();
  await sourceWrites.get(tab)?.catch(()=>{});
  const state = await tabState(tab);
  const scoped = state.sources.filter(item => item.documentId === sender.documentId && (item.frameId ?? 0) === frame
    && item.seen >= now - sourceLifetime(item) && item.seen <= now + 1000
    && !item.conflictingValidator && (VesperEvidenceGraph.expiresAt(item.url) ?? Infinity) > now);
  const exact = await matchPlaybackFingerprints(scoped, message.playerResourceFingerprints);
  // Sample hints cannot authorize a replay or enter an exact/login-only
  // route. They can distinguish existing observed range families for
  // explicit confirmation, without removing stronger evidence.
  const sampled = !direct && !requireExact && message.workerMediaSource !== true
    ? await matchPlaybackFingerprints(scoped, message.playerSampleFingerprints) : new Set();
  const partial = !direct ? await partialPlaybackResources(scoped, message) : new Set();
  const paths = new Set((Array.isArray(message.playerFragmentUrls) ? message.playerFragmentUrls : []).slice(0,MAX_PLAYBACK_WITNESSES)
    .map(VesperPlayerSource.http).filter(url=>url && !url.search).map(url=>url.origin+url.pathname));
  const fragments = [...paths].map(value=>{const u=new URL(value);return {host:u.host,parts:u.pathname.split('/').filter(Boolean)}});
  // An opaque dedicated worker has no window-level append witness. A
  // single visible player permits a bounded explicit source confirmation,
  // never automatic identity or a training label.
  const worker = message.workerMediaSource === true && message.multiplePlayers === false;
  const recent = item => item.seen >= Math.max(changedAt - 15000, now - 120000);
  const eligible = item => ['hls','dash'].includes(item.kind)
    || !partial.has(item.url) && (isWholeDirectSource(item) || isRangedMediaCandidate(item));
  const variants = new Map();
  for(const item of scoped){
    const u=VesperPlayerSource.http(item.url);
    if(u){const key=u.origin+u.pathname;variants.set(key,(variants.get(key)||0)+1);}
  }
  const bound = item => {
    const u=VesperPlayerSource.http(item.url), key=u && u.origin+u.pathname;
    return exact.has(item.url) || !attached && recent(item) && (sampled.has(item.url) || paths.has(key) && variants.get(key)===1
      || ['hls','dash'].includes(item.kind) && fragmentAffinity(item.url,fragments)>0);
  };
  // Unmatched append paths are not evidence against fresh scoped observations.
  // Never substitute another source when a current observation actually matches.
  const unbound = !requireExact && !direct && !exact.size && !scoped.some(bound);
  const weak = unbound && !attached && message.multiplePlayers === false;
  const payloadFingerprints=playbackWitnesses(message.playerPayloadFingerprints,16);
  // Multiple visible players rule out timing-only guesses. They do not rule
  // out independently verified public objects matching the selected player's
  // actual samples. Never attach browser credentials to these weak probes.
  const sampleOnly = unbound && (requireSamples || attached || message.multiplePlayers === true)
    && message.workerMediaSource !== true && payloadFingerprints.length >= 2;
  if (requireSamples && !sampleOnly) return null;
  const nearbyProbe = weak || sampleOnly;
  const directFamily = direct && byteSliceFamily(direct.href);
  const redirect = direct && await currentMediaRedirect(message,sender);
  const redirectedFamily = redirect && byteSliceFamily(redirect.target);
  const directMatch = item => item.url === direct.href || !!directFamily && byteSliceFamily(item.url) === directFamily;
  const redirectMatch = item => !!redirect && (item.url===redirect.target || !!redirectedFamily&&byteSliceFamily(item.url)===redirectedFamily);
  const matchesDirect = item => directMatch(item) || redirectMatch(item);
  // A login-only recovery must be based on a fresh exact player association,
  // never nearby network traffic or duration similarity.
  const matches = item => requireExact ? recent(item) && (direct ? matchesDirect(item) : exact.has(item.url))
    : direct ? matchesDirect(item) : bound(item) || nearbyProbe && recent(item);
  const candidates = scoped.filter(item=>eligible(item) && matches(item) && (!sampleOnly || item.kind==='direct'));
  if (trace) for (const item of scoped) trace('object-candidate-checked', {
    sourceKind:item.kind, mime:item.mime, bytes:item.bytes, eligible:eligible(item),
    conflict:!!item.conflictingValidator, routeMatch:!!matches(item), reason:item.querySlice ? 'query-slice' : item.rangeResource ? 'range' : item.wholeRepresentation ? 'whole' : 'other'
  },item.url);
  const sliceWitnesses = new Set(scoped.filter(requireExact ? matches : direct ? matchesDirect : bound).map(item=>item.url));
  if(sliceWitnesses.size || nearbyProbe){
    // Byte-sliced CDN responses may be the only network evidence in a feed.
    // The canonical object is independently probed and remains a confirmation choice.
    const slices=observedSliceCandidates(requireExact ? scoped.filter(matches) : nearbyProbe ? scoped.filter(recent) : scoped,sliceWitnesses,nearbyProbe ? player.durationSeconds : undefined);
    for(const item of slices) if(!candidates.some(other=>other.url===item.url)) candidates.push(item);
  }
  trace?.('object-candidates-filtered', { responses: state.sources.length, scoped: scoped.length, candidates: candidates.length,
    exactMatches: exact.size, paths: paths.size, directMatches: direct ? sliceWitnesses.size : 0, redirected:!!redirect, worker });
  // Try already-loaded, exact-post declarations only after stronger evidence
  // is absent, with signed-in permission and explicit source confirmation.
  if (!sampleOnly && !candidates.some(item=>bound(item) || direct && matchesDirect(item))
      && message.multiplePlayers === false && player.kind === 'video' && await signInEnabled()) {
    const declared = postDeclarationUrls(message,sender,page).filter(url=>url!==direct?.href
      && !matchesNeverCaptureHost({url,referrer:sender.url}));
    const observed = new Set(scoped.filter(recent).map(item=>byteSliceFamily(item.url)));
    const ordered = [...declared.filter(url=>observed.has(url)),...declared.filter(url=>!observed.has(url))];
    for (const url of ordered) {
      if (candidates.filter(item=>item.postDeclaration).length>=VERIFY_LIMIT) break;
      const postChangedAt=feedDeclarationChangedAt(message,sender,page);
      const candidate=declaredPostCandidate(url,state.sources,sender,postChangedAt);
      if (candidate) candidates.push({...candidate,postDeclaration:true,postDigest:await evidenceDigest(url),
        postEvidence:await evidenceDigest(evidenceSignature(candidate)),postChangedAt});
    }
  }
  if(!candidates.length) return requireExact ? null : recoverObservedParent(message,sender,page,player,state,trace,undefined,signal);
  if (redirect) {
    const digest=await evidenceDigest(redirect.target);
    for (let i=0;i<candidates.length;i++)
      if (!directMatch(candidates[i]) && redirectMatch(candidates[i]))
        candidates[i]={...candidates[i],redirectDigest:digest};
  }
  const identity=VesperPlayerSource.identity(page.href);
  const declarations=candidates.filter(item=>item.postDeclaration);
  let ranked=declarations.length ? declarations : rankObservedSources(candidates,changedAt,sampled,fragments,exact);
  // Separate audio/video resources of one validated asset can be checked
  // anonymously together. The sample-only admission gate still applies.
  if (!ranked[0]?.postDeclaration) ranked=groupObservedAssets(ranked,identity,message.multiplePlayers === false || sampleOnly);
  if (sampleOnly) ranked.sort((a,b)=>durationPriority(b,player.durationSeconds)-durationPriority(a,player.durationSeconds));
  // Transfer learning at the transport-shape level: only weak candidates may
  // be reordered. The model cannot change admission or select an identity.
  const shape = item => item.group?.length > 1 ? 'group' : item.sliceEvidence ? 'slice'
    : item.kind === 'direct' ? isWholeDirectSource(item) ? 'whole' : 'range' : item.kind;
  const strategy = 'independent-probe-v1';
  if (weak && !ranked[0]?.postDeclaration && ranked.length > 1) {
    const shapes = [...new Set(ranked.map(shape))];
    const history = new Map(await Promise.all(shapes.map(async key =>
      [key, await VesperExperience.standing('shape:' + key, strategy)])));
    const preference = item => {
      const {verified,refused} = history.get(shape(item)) || {};
      return (verified || 0) + (refused || 0) >= 2 ? (verified-refused)/(verified+refused+2) : 0;
    };
    ranked = ranked.map((item,index)=>({item,index,priority:durationPriority(item,player.durationSeconds),preference:preference(item)}))
      .sort((a,b)=>b.priority-a.priority || b.preference-a.preference || a.index-b.index).map(row=>row.item);
  }
  const deadline=Date.now()+VERIFY_DEADLINE_MS;
  // Preserve room for a stronger catalogue investigation when standalone
  // candidates are structurally unusable. Never repeat a probed parent or
  // continue after a policy/authorization refusal.
  const parents = !requireExact && !direct ? reservedParentCandidates(message,sender,state,ranked,now) : [];
  const reserve = parents.length;
  const budget = VERIFY_LIMIT-reserve;
  const permitted = ranked.filter(item=>!(item.group||[item]).some(member=>matchesNeverCaptureHost({url:member.url,referrer:sender.url})));
  const options = permitted.slice(0,budget);
  trace?.('independent-probe-budget', { ranked:ranked.length, budget, eligible:options.length,
    rejected:ranked.length - permitted.length, reservedParents:reserve });
  const auth=sampleOnly ? {} : await mediaAuthorization(page.href,sender,{userGesture:true,candidateUrls:options.flatMap(item=>(item.group||[item]).map(member=>member.url))});
  if((requireExact || options.some(item=>item.postDeclaration)) && !auth.authorized) return null;
  const fingerprints=playbackWitnesses(message.playerResourceFingerprints);
  const matchedSamples = reply => verifiedPayloadSamples(reply,payloadFingerprints,player.kind);
  const sampleCount = reply => matchedSamples(reply).length;
  // An independently verified candidate matching every sampled track makes
  // additional nearby, weak guesses unnecessary. Keep explicit confirmation,
  // and never displace a known exact resource or catalogue with sample evidence.
  const fullySampled = reply => {
    const other=verifiedPayloadSamples(reply,payloadFingerprints,player.kind==='audio'?'video':'audio');
    return nearbyProbe && sampleCount(reply)>=2
      && payloadFingerprints.every(value=>matchedSamples(reply).includes(value)||other.includes(value))
      && independentMediaMatch(player,reply);
  };
  const checked=await verifyObservedSerial(options,{auth,pageUrl:page.href,title:message.title,tab,
    deadline, trace, allowIndependentAlternatives:true,playbackFingerprints:fingerprints,
    playbackPayloadFingerprints:payloadFingerprints,stopWhen:fullySampled,signal,
    expectedPlaybackDuration:player.durationSeconds,
    verificationScope: !auth.authorized && message.refresh !== true ? await formatScope(message,sender) : null},budget);
  const usable=distinctVerifiedDeliveries(checked.filter(result=>independentMediaMatch(player,result.reply)
    && (!sampleOnly || sampleCount(result.reply)>=2))
    .sort((a,b)=>VesperMediaEvidence.manifestMatches(b.reply,fingerprints)-VesperMediaEvidence.manifestMatches(a.reply,fingerprints)
      || sampleCount(b.reply)-sampleCount(a.reply)),auth.authorized===true);
  trace?.('object-verification-finished', { verified:checked.length, compatible:usable.length });
  // Compatible metadata does not establish the selected program. A stronger
  // parent catalogue deserves the reserved probes unless an existing delivery
  // is already corroborated by a current resource or catalogue witness.
  const corroborated = usable.some(({source,reply})=>
    VesperMediaEvidence.manifestMatches(reply,fingerprints)>0
    || (source.group||[source]).every(item=>exact.has(item.url) && !partial.has(item.url))
    || source.sliceEvidence?.length && source.sliceEvidence.every(item=>exact.has(item.url)));
  if (!corroborated) {
    const recovered = await recoverReservedParent(parents,checked,message,sender,page,player,trace,deadline,signal);
    if(recovered && (recovered.ok || !usable.length
        || SOCIAL_LOOKUP_STOPS.has(recovered.code) || recovered.code==='expired-selection'))return recovered;
  }
  if(!usable.length) return bestRefusal(checked) || null;
  // These are successful format probes, not correct-player or delivery labels.
  // Count each shape once per scope; access/expiry/timeout never teach failure.
  const receipt = await formatScope(message,sender);
  if (receipt && !sampleOnly && !auth.authorized && !await signInEnabled()) {
    const successful = new Set(usable.map(result=>shape(result.source)));
    const missed = new Set(checked.filter(result=>['no-media','unsupported','no-choices'].includes(result.reply?.code))
      .map(result=>shape(result.source)).filter(key=>!successful.has(key)));
    await Promise.all([...successful].map(key=>VesperExperience.note('shape:'+key,strategy,'verified',Date.now(),receipt))
      .concat([...missed].map(key=>VesperExperience.note('shape:'+key,strategy,'refused',Date.now(),receipt)))).catch(()=>{});
  }
  const context={identity,tab,frame,documentId:sender.documentId,generation:message.generation,playerKey:message.playerKey,
    playerUrl:message.playerUrl || '',playerFacts:player,title:message.title,signed:auth.authorized===true,independentObject:true,independentDirect:!!direct,independentControlled:message.serviceWorkerPlayback===true,independentSinglePlayer:weak||!!direct||options.some(item=>item.postDeclaration),independentWorker:worker && weak,
    anonymousSampleOnly:sampleOnly};
  return {ok:true,data:{title:message.title,weakSourceChoices:!corroborated && !direct && !checked.some(({reply})=>SOCIAL_LOOKUP_STOPS.has(reply?.code)),
    sourceChoices:rememberSourceSelections(usable.map(result=>({...result.source,verified:result.reply,
      payloadSampleMatch:sampleCount(result.reply)>0,
      payloadWitnesses:matchedSamples(result.reply),
    missedPost:!auth.authorized && (direct || (result.source.group || [result.source]).every(item=>exact.has(item.url))) ? missedPost : null})),context)}};
}

async function playerOptions(message, sender, signal) {
  if (signal?.aborted) return discoveryCancelled();
  const page = mediaPage(message, sender);
  if (!page) return { ok: false, code: 'invalid', message: 'This page cannot be inspected.' };
  const identity = VesperPlayerSource.identity(page.href);
  const youTube = isYouTubePage(page);
  const binding = VesperPlayerSource.identity(message.playerPageUrl) === identity;
  const facebookPlayback = VesperPlayerSource.isFacebookHost(page.hostname) && binding
    && message.generation > 0 && playerActiveForWatch(message);
  const socialSite = VesperPlayerSource.isSocialFeedSite(page.href);
  const serialLookups = VesperPlayerSource.blocksPassiveProbe(page.href);
  const socialFeed = (socialSite || /(?:^|\.)(?:x|twitter)\.com$/i.test(page.hostname))
    && (!binding || /^https?:/.test(identity));
  let candidateCount = 0, postBound = false;
  let independentAttempted = false;
  async function independentFallback(requireSamples = false, fallbackSignal = signal) {
    if (independentAttempted) return null;
    independentAttempted = true;
    return independentObjectOptions(message,sender,page,player,null,false,requireSamples,fallbackSignal);
  }
  let pageOutcome = null, observedOutcomes = [];
  const player = binding ? VesperMediaEvidence.playerFacts(message.playerFacts) : {};
  const trace = developmentDiagnosticsEnabled() && !sender.tab?.incognito && message.prefetch !== true
    ? (code, facts, resource) => developmentStep(message, sender, page, 'media-discovery', code, facts, resource) : null;
  trace?.('player-input', { boundPlayer:binding, boundPost:!!identity && !/^https?:/.test(identity),
    generation:message.generation, worker:message.workerMediaSource === true, serviceWorker:message.serviceWorkerPlayback === true,
    multiplePlayers:message.multiplePlayers === true, playing:message.playerPlaying === true,
    expectedHeight:player.height, expectedDurationMs:Math.round((player.durationSeconds || 0)*1000),
    fingerprints:message.playerResourceFingerprints?.length || 0, paths:message.playerFragmentUrls?.length || 0, payloadFingerprints:message.playerPayloadFingerprints?.length||0, postDeclarations:message.postResourceUrls?.length||0 }, message.playerUrl);
  const mismatchedUrls = new Set();
  function forCurrentPlayer(reply, url) {
    reply = explainMediaProtocol(reply);
    if (!reply?.ok || !reply.data?.choices?.length || VesperMediaEvidence.matchesPlayback(player, VesperMediaEvidence.mediaFacts(reply))) return reply;
    if (trace) {
      const actual = VesperMediaEvidence.mediaFacts(reply);
      trace('playback-mismatch', { expectedDurationMs:Math.round((player.durationSeconds || 0)*1000),
        actualDurationMs:Math.round((actual.durationSeconds || 0)*1000), expectedHeight:player.height,
        actualHeight:actual.height, hasAudio:actual.hasAudio, hasVideo:actual.hasVideo },url);
    }
    if (url) mismatchedUrls.add(url);
    return { ok: false, code: 'source-changed', message: 'The available format does not match this playback.' };
  }
  const source = binding && VesperPlayerSource.http(message.playerUrl);
  const manifest = binding && VesperPlayerSource.http(message.manifestUrl);
  const mutedLoop = message.mutedLoop === true && !!source && (sender.frameId ?? 0) === 0;
  const frame = sender.frameId ?? 0;
  const tab = sender.tab?.id;
  const prefetch = message.prefetch === true;
  if (binding && message.serviceWorkerPlayback === true) {
    if (prefetch) return { ok: true, data: { prefetchSkipped: true } };
    if (!(await refreshNeverCaptureHosts()) || matchesNeverCaptureHost({url:page.href,referrer:sender.url}))
      return { ok:false, code:'blocked', message:'VESPER could not confirm that this site permits native acquisition.' };
    // A page controller is not proof that a post-specific resolver is unsafe.
    // Never replay the potentially transformed HTTP resource here. On an
    // explicit click, independently resolve the exact post, with no browser
    // media hints or CDN credentials, and check the returned program ID.
    const match = /^(youtube|tiktok|instagram):([\w-]+)$/.exec(identity || '');
    // The native Instagram adapter must verify the exact post ID; a carousel
    // collection or a result without matching playback facts still abstains.
    const post = match && (match[1] !== 'instagram'
      || ['p','tv','reel','reels'].includes(VesperPlayerSource.instagramPost(page.pathname.split('/').filter(Boolean))?.kind));
    trace?.('service-worker-route', { boundPost:!!post, boundPlayer:binding, worker:message.workerMediaSource === true, direct:!!source });
    const canPost = (!source || message.multiplePlayers === false) && !!post && !!sender.documentId && message.generation > 0
      && playerActiveForWatch(message) && !!player.durationSeconds && player.live !== true;
    const canObserve = !sender.tab?.incognito && (source ? message.multiplePlayers === false
      : message.workerMediaSource === true || /^blob:/i.test(message.playerUrl || '') || attachedObjectEvidence(message));
    const witnessed = !!message.playerResourceFingerprints?.length || !!message.playerFragmentUrls?.length;
    // Only anonymous, distinct post observations inform persistent route
    // health. A transient failure or an unconfirmed choice teaches nothing.
    const postStrategy = canPost && canObserve && !await signInEnabled()
      ? 'controlled-post-v1:'+(source?'direct':'object') : null;
    const promising = !postStrategy || await VesperExperience.promising(page.hostname,postStrategy).catch(()=>true);
    let missedPost=null, observedAttempted=false;
    const observed = async (requireExact=false) => {
      if(observedAttempted) return null;
      observedAttempted=true;
      return independentObjectOptions(message,sender,page,player,missedPost,requireExact);
    };
    const discovery = await VesperPlanner.discover({
      intent:{explicit:true,scoped:true,wants:'media'}, capabilities:{adapter:canPost,observedDiscovery:canObserve},
      experience:{adapterPromising:!witnessed&&promising}
    }, {
      'adapter-lookup': async () => {
      const auth = await mediaAuthorization(page.href, sender, {userGesture:true});
      const reply = explainMediaProtocol(await cancellableDiscoveryRequest(envelope('media-options', {
        ...auth, url:page.href, pageTitle:message.title,
        ...(!sender.tab?.incognito ? acquisitionCorrelation(message) : {})
      }), 60000, signal));
      const postMatches = reply?.data?.provider === match[1]
        ? (match[1] === 'instagram' ? reply.data.verifiedPostId : reply.data.mediaId) === match[2]
        : reply?.data?.provider === 'generic' && reply.data.verifiedPostId === match[2];
      if (trace) {
        const actual = VesperMediaEvidence.mediaFacts(reply);
        trace('independent-post-returned', { native:mediaLookupTrace(reply), routeMatch:postMatches,
          actualDurationMs:Math.round((actual.durationSeconds||0)*1000), actualHeight:actual.height,
          candidates:reply?.data?.choices?.length||0 });
      }
      if (reply?.ok && reply.data?.choices?.length && postMatches
          && VesperMediaEvidence.mediaFacts(reply).durationSeconds
          && VesperMediaEvidence.mediaFacts(reply).live !== true && VesperMediaEvidence.matchesPlayback(player, VesperMediaEvidence.mediaFacts(reply)))
      {
        if(postStrategy&&!auth.authorized)await VesperExperience.note(page.hostname,postStrategy,'verified',Date.now(),identity).catch(()=>{});
        return withFormatEvidence(reply, {kind:'independent-post', identity, directPost:!!source, signed:auth.authorized === true});
      }
      if(postStrategy&&!auth.authorized&&(reply?.ok||VesperPlanner.lookupDisposition(reply).health==='structural-miss'))
        missedPost=postStrategy;
      if (reply?.ok) return {ok:false, code:'source-changed', message:'The independently resolved post could not be matched to this playback.'};
      // LoginRequired is distinct from a resource refusal, geographic block,
      // challenge, or protection verdict. Only a current authenticated browser
      // and independently observed exact media resource can answer it.
      if (reply?.code === 'sign-in' && canObserve && !observedAttempted && await signInEnabled())
        return await observed(true) || reply;
      return reply;
      },
      'verify-observed': () => observed()
    }, (route,code,reason)=>trace?.('discovery-route-result',{route,native:code,reason}));
    // A failed native transfer probe does not establish whether the current
    // browser can read the same authorized representation. Reuse the ordinary
    // browser-copy transport, with a confirmation requirement for this route.
    if (observedAttempted && source && (!discovery || !discovery.ok && MEDIA_BODY_REFUSALS.includes(discovery.code))) {
      const proof = await browserBodyMediaProof(message,sender,{worker:true});
      trace?.('browser-body-checked',{bodyProof:proof.ok,redirected:true,bytes:proof.data?.length});
      if (proof.ok) return {ok:true,code:'ok',data:{browserBodyAvailable:true,browserBodyProof:proof.data,
        browserBodyFormat:{mime:proof.data.mime,sizeBytes:proof.data.length,container:typeName(proof.data.mime)}}};
    }
    if (discovery) return discovery;
    trace?.('service-worker-route-exhausted', { reason:'no-independent-source', boundPost:!!post });
    return { ok:false, code:'no-reusable-source', message:'The browser service worker may transform the playback bytes. Only an independently identified post or a complete retained playback copy can be verified.',
      data:{mediaFailure:{boundPlayer:binding,boundPost:!!post,postLookup:'service-worker'}} };
  }
  if (prefetch && (message.workerMediaSource === true || VesperPlayerSource.blocksPassiveProbe(page.href) || message.refresh === true
      || sender.tab?.active === false || sender.tab?.incognito || !sender.documentId || !binding
      || VesperPlayerSource.identity(sender.url) !== identity
      || !Number.isInteger(message.generation) || message.generation < 1))
    return { ok: true, data: { prefetchSkipped: true } };
  const preState = prefetch ? null : await tabState(tab);
  const scoped = (preState?.sources || []).filter(entry => sender.documentId
    && entry.documentId === sender.documentId && (entry.frameId ?? 0) === frame);
  const currentUrls = [
    source?.href, manifest?.href,
    ...(binding && Array.isArray(message.playerCanonicalUrls) ? message.playerCanonicalUrls.slice(0, MAX_PLAYBACK_WITNESSES) : [])
  ];
  const scopedUrls = new Set([...scoped.map(entry => entry.url),
    ...observedSliceCandidates(scoped, new Set()).map(entry => entry.url)]);
  const observedUrls = binding && !prefetch ? await matchPlaybackFingerprints(scoped, message.playerResourceFingerprints) : new Set();
  const extraAuthUrls = [...currentUrls.filter(url => scopedUrls.has(url)), ...observedUrls];
  const auth = prefetch ? {} : await mediaAuthorization(page.href, sender, { userGesture: true, candidateUrls: extraAuthUrls });
  const playbackFingerprints = binding && Number.isInteger(message.generation) && message.generation > 0
    && sender.documentId && Array.isArray(message.playerResourceFingerprints)
    ? playbackWitnesses(message.playerResourceFingerprints) : [];
  const playerPaths = binding && message.generation > 0 && sender.documentId
    ? [...new Set((Array.isArray(message.playerFragmentUrls) ? message.playerFragmentUrls : []).slice(0, MAX_PLAYBACK_WITNESSES)
      .map(value => VesperPlayerSource.http(value)).filter(url => url && !url.search)
      .map(url => url.origin + url.pathname))].sort() : [];
  const playerScope = [tab, frame, sender.documentId, identity, page.href, message.playerKey, message.generation, source?.href, manifest?.href,
    message.manifestOnPlayer === true, message.workerMediaSource === true, mutedLoop, message.multiplePlayers === true, message.mediaChangedAt].join('|');
  const partialFingerprints = binding && !source && message.generation > 0 && sender.documentId
    ? playbackWitnesses(message.playerPartialFingerprints).filter(digest => playbackFingerprints.includes(digest)) : [];
  const playbackPayloadFingerprints = binding && !source && message.generation > 0 && sender.documentId
    ? playbackWitnesses(message.playerPayloadFingerprints,16) : [];
  // A partial format comparison is strictly an explicit, anonymous, post-bound
  // request. Never share it with a full/quick lookup or a proof-constrained route.
  const firstVerifiedFormat = message.firstVerifiedFormat === true && !prefetch && !message.refresh
    && !auth.authorized && !sender.tab?.incognito && binding && !!sender.documentId
    && Number.isInteger(message.generation) && message.generation > 0
    && message.multiplePlayers !== true && message.workerMediaSource !== true
    && !playbackFingerprints.length && !playbackPayloadFingerprints.length
    && /^tiktok:\d{10,24}$/.test(identity || '');
  const lookupKey = [playerScope, playbackFingerprints.join(','), partialFingerprints.join(','), JSON.stringify(playerPaths), playbackPayloadFingerprints.join(','), firstVerifiedFormat ? 'first-format' : 'full-formats'].join('|');
  const verificationScope = !auth.authorized && !message.refresh && binding && sender.documentId
    && Number.isInteger(message.generation) && message.generation > 0 ? playerScope : null;
  if (message.refresh === true && message.prefetch !== true) {
    mediaPrefetchCache.delete(lookupKey);
    for (const key of recentPageLookups.keys())
      if (key.startsWith(lookupKey + '|')) recentPageLookups.delete(key);
  }
  const cached = !auth.authorized && cachedMediaOptions(lookupKey);
  if (cached) {
    const guard = formatReplyEvidence.get(cached);
    if (!guard || await matchesFormatEvidence(guard, message, sender)) {
      trace?.('format-cache-hit', { cacheHit:true });
      return forCurrentPlayer(cached);
    }
    trace?.('format-cache-rejected', { reason:'evidence-changed' });
    mediaPrefetchCache.delete(lookupKey);
  }
  // Page lookups and exact-source checks can share work. The picker must still
  // run its own selection path because prefetch can return only a status.
  const pendingKey = [lookupKey, prefetch ? 'prefetch' : 'picker', auth.authorized ? 'signed' : ''].join('|');
  if (mediaLookups.has(pendingKey)) trace?.('format-shared-lookup', {});
  const runPlayerOptions = (flightSignal) => {
  const trafficCancellation = new AbortController();
  const onFlightAbort = () => trafficCancellation.abort();
  if (flightSignal?.aborted) trafficCancellation.abort();
  else flightSignal?.addEventListener('abort', onFlightAbort, { once: true });
  const task = (async () => {
    const state = await tabState(tab);
    const now = Date.now();
    const changedAt = Number.isFinite(message.mediaChangedAt) ? message.mediaChangedAt : 0;
    const directCutoff = changedAt > 0 ? changedAt - 2_000 : 0;
    const currentEvidence = source => sender.documentId && source.documentId === sender.documentId
      && (source.frameId ?? 0) === frame && Number.isFinite(source.seen)
      && source.seen >= now - sourceLifetime(source) && source.seen <= now + 1000;
    const observed = url => state.sources.find(s => currentEvidence(s) && s.seen >= directCutoff && s.url === url.href);
    const matching = source ? observed(source) : null;
    trace?.('current-resource-checked', { responses:state.sources.length, direct:!!matching,
      conflict:!!matching?.conflictingValidator, expired:!!source && (VesperEvidenceGraph.expiresAt(source.href) ?? Infinity)<=now });
    if (matching?.conflictingValidator || (source && (VesperEvidenceGraph.expiresAt(source.href) ?? Infinity) <= now))
      return prefetch ? { ok:true, data:{prefetchSkipped:true} }
        : { ok:false, code:'source-changed', message:'The current playback resource changed. Refresh the video before trying again.' };
    // A completed, current player redirect is stronger than a fresh request
    // to a different page endpoint. Verify the actual authorized resource
    // first, rather than treating a page refusal as a media refusal.
    if (!prefetch && binding && source && !matching
        && message.multiplePlayers === false && playerActiveForWatch(message)
        && !sender.tab?.incognito && await signInEnabled()
        && await currentMediaRedirect(message,sender)) {
      if (!(await refreshNeverCaptureHosts()) || matchesNeverCaptureHost({url:page.href,referrer:sender.url}))
        return {ok:false,code:'blocked',message:'VESPER could not confirm that this site permits native acquisition.'};
      independentAttempted = true;
      const recovered = await independentObjectOptions(message,sender,page,player,null,true);
      if (recovered?.ok || SOCIAL_LOOKUP_STOPS.has(recovered?.code)
          || recovered?.code === 'expired-selection') return recovered;
    }

    const candidate = url => {
      const evidence = observed(url);
      return { url: url.href, kind: evidence?.kind || VesperPlayerSource.kind(url.href), mimeType: evidence?.mime || undefined };
    };
    const matchedManifest = manifest && Number.isInteger(message.generation) && message.generation > 0 && changedAt > 0
      && state.sources.find(item => item.url === manifest.href && ['hls', 'dash'].includes(item.kind)
        && currentEvidence(item) && (item.seen >= changedAt - 15_000 || !prefetch && message.manifestOnPlayer === true));
    const resourceWitness = new Set((Array.isArray(message.resourceUrls) ? message.resourceUrls : [])
      .slice(0, 12).map(url => VesperIntelligence.http(url)?.href).filter(Boolean));
    const fragments = binding ? (Array.isArray(message.fragmentUrls) ? message.fragmentUrls : []).slice(0, 8)
      .map(value => VesperPlayerSource.http(value)).filter(url => url && !url.search)
      .map(url => ({ host: url.host, origin: url.origin, parts: url.pathname.split('/').filter(Boolean) })) : [];
    const playerFragments = binding && message.generation > 0 ? (Array.isArray(message.playerFragmentUrls) ? message.playerFragmentUrls : [])
      .slice(0, MAX_PLAYBACK_WITNESSES).map(value => VesperPlayerSource.http(value)).filter(url => url && !url.search)
      .map(url => ({ host: url.host, origin: url.origin, parts: url.pathname.split('/').filter(Boolean) })) : [];
    const rankingFragments = playerFragments.length ? playerFragments : fragments;
    const possibleSources = [];
    const exactResources = new Set();
    const fingerprints = new Set(playbackFingerprints);
    const playerActiveOrLoaded = playerActiveForWatch(message);
    const slicedPlayer = source && isPartialMediaUrl(source);
    if (!matchedManifest && (source === null || slicedPlayer) && playerActiveOrLoaded && Number.isInteger(message.generation) && message.generation > 0
        && changedAt > 0 && sender.documentId && Number.isInteger(tab)) {
      const scoped = state.sources.filter(currentEvidence);
      const partial = await matchPlaybackFingerprints(scoped, partialFingerprints);
      // Preloaded media can precede loadedmetadata by many seconds. Only a
      // current object's exact URL fingerprint may widen the timing window.
      // It admits a candidate for independent verification, not auto-selection.
      if (fingerprints.size) {
        for (const url of await matchPlaybackFingerprints(scoped, playbackFingerprints)) exactResources.add(url);
      }
      if (slicedPlayer) exactResources.add(source.href);
      if (exactResources.size && !prefetch)
        possibleSources.push(...observedSliceCandidates(scoped, exactResources));
      // A transformed buffer may retain a path hint without an exact URL
      // fingerprint. A single currently observed URL at that exact path can
      // be independently checked on an explicit click, never auto-selected.
      // Count ALL current variants, including partial and older requests, so
      // filtering cannot accidentally turn a shared CDN path into identity.
      const pathVariants = new Map();
      if (!prefetch && playerPaths.length) {
        const wanted = new Set(playerPaths);
        for (const item of scoped) {
          const url = VesperPlayerSource.http(item.url);
          const key = url && url.origin + url.pathname;
          if (!wanted.has(key)) continue;
          const variants = pathVariants.get(key) || new Set();
          variants.add(item.url);
          pathVariants.set(key, variants);
        }
      }
      for (const evidence of scoped) {
        const sourceCutoff = Math.max(now - sourceLifetime(evidence), changedAt - 15_000);
        const witnessed = exactResources.has(evidence.url);
        const isManifest = ['hls', 'dash'].includes(evidence.kind);
        if (!isManifest && partial.has(evidence.url)) continue;
        const url = VesperPlayerSource.http(evidence.url);
        const pathHint = !prefetch && url && pathVariants.get(url.origin + url.pathname)?.size === 1
          && evidence.seen >= directCutoff && !evidence.conflictingValidator
          && (isWholeDirectSource(evidence) || isRangedMediaCandidate(evidence));
        if (slicedPlayer || (socialFeed || facebookPlayback) && !witnessed && !pathHint
            && !(isManifest && fragmentAffinity(evidence.url, playerFragments) > 0)) continue;
        if ((witnessed || evidence.seen >= sourceCutoff)
            && (isManifest || (witnessed || evidence.seen >= directCutoff)
              && (isWholeDirectSource(evidence) || isRangedMediaCandidate(evidence)))
            && !possibleSources.some(item => item.url === evidence.url))
          possibleSources.push(pathHint && !witnessed ? { ...evidence, playerPathHint: true } : evidence);
      }
    }
    // Exact, independently observed declarations may be checked on request,
    // including a library attached to an object-backed/worker-backed player.
    // Generic page-level metadata is not a player binding. Do not widen the
    // generation window for a generic page, and never auto-select this hint.
    const specificIdentity = identity && !/^https?:/.test(identity);
    if (!prefetch && binding && !source && !matchedManifest && manifest
        && (specificIdentity || message.manifestOnPlayer === true)
        && playerActiveOrLoaded && message.generation > 0 && changedAt > 0 && sender.documentId) {
      const declared = state.sources.find(item => item.url === manifest.href && currentEvidence(item)
        && (item.seen >= changedAt - 15_000 || specificIdentity && message.manifestOnPlayer === true)
        && (isWholeDirectSource(item) || isRangedMediaCandidate(item)));
      if (declared && !possibleSources.some(item => item.url === declared.url))
        possibleSources.push({ ...declared, declared: true });
    }
    // A page-specific adapter may identify a single video without guessing among feed resources.
    const singleVideo = binding && identity && (identity.startsWith('tiktok:')
      || identity.startsWith('dailymotion:')
      || identity.startsWith('youtube:')
      || identity.startsWith('bilibili:')
      || identity.startsWith('instagram:') && ['reel', 'reels'].includes(VesperPlayerSource.instagramPost(page.pathname.split('/').filter(Boolean))?.kind));
    postBound = Boolean(singleVideo);
    // Ordinary object playback needs the same sample-only admission as a
    // controlled player. Nearby lookalikes are not evidence of the selected
    // program, and must not receive browser credentials merely for a probe.
    if (!prefetch && binding && !specificIdentity && !source && !manifest
        && !exactResources.size && !playerFragments.length && !message.playerSampleFingerprints?.length
        && (message.multiplePlayers === true || attachedObjectEvidence(message))
        && (/^blob:/i.test(message.playerUrl || '') || attachedObjectEvidence(message))
        && message.workerMediaSource !== true && playerActiveOrLoaded && player.durationSeconds
        && player.live !== true && playbackPayloadFingerprints.length >= 2) {
      if (!(await refreshNeverCaptureHosts()) || matchesNeverCaptureHost({url:page.href,referrer:sender.url}))
        return {ok:false,code:'blocked',message:'VESPER could not confirm that this site permits native acquisition.'};
      return await independentFallback() || {ok:false,code:'no-reusable-source',
        message:'No observed media could be matched to the selected player.'};
    }
    // A named social post can be login-gated in standalone resolution even
    // while its already-observed media plays. Try anonymous sample proof
    // before the page resolver, never after an explicit access refusal.
    if (!prefetch && binding && specificIdentity && socialSite && !source && !manifest
        && !exactResources.size && !playerFragments.length && !possibleSources.some(item => item.playerPathHint)
        && !message.playerSampleFingerprints?.length && message.workerMediaSource !== true
        && (/^blob:/i.test(message.playerUrl || '') || attachedObjectEvidence(message))
        && playerActiveOrLoaded && player.durationSeconds && player.live !== true
        && playbackPayloadFingerprints.length >= 2) {
      if (!(await refreshNeverCaptureHosts()) || matchesNeverCaptureHost({url:page.href,referrer:sender.url}))
        return {ok:false,code:'blocked',message:'VESPER could not confirm that this site permits native acquisition.'};
      const sampled = await independentFallback(true);
      if (sampled?.ok || SOCIAL_LOOKUP_STOPS.has(sampled?.code)) return sampled;
    }
    const observedRange = matching && isRangedMediaCandidate(matching) && !isWholeDirectSource(matching);
    if (observedRange) possibleSources.unshift(matching);
    candidateCount = possibleSources.length;
    trace?.('observed-candidate-summary', { responses:state.sources.length, scoped:scoped.length,
      candidates:candidateCount, exactMatches:exactResources.size, paths:playerPaths.length, boundPost:postBound,
      direct:!!matching, sourceKind:matching?.kind });
    if (prefetch && possibleSources.length === 1) {
      const observed = possibleSources[0];
      const witnessed = observedRange ? playerActiveOrLoaded && !mutedLoop
        : fingerprints.size > 0 && (exactResources.has(observed.url)
          || ['hls', 'dash'].includes(observed.kind) && fragmentAffinity(observed.url, playerFragments) > 0);
      if (witnessed) {
        const reply = await prepareMediaFormats(tab, page.hostname, () => verifyObservedSource(observed, {
          auth, pageUrl: page.href, title: message.title, playbackFingerprints, tab, verificationScope
        }));
        // The foreground picker still associates sources and binds the selection to this player.
        return reply.ok && reply.data?.choices?.length ? { ok: true, data: { prepared: true } } : reply;
      }
    }
    if (prefetch && possibleSources.length > 0 && (observedRange || !singleVideo))
      return { ok: true, data: { prefetchSkipped: true } };
    if (prefetch && !(supportsMediaPrefetch(page) && identity && !/^https?:/.test(identity)) && !matching && !matchedManifest)
      return { ok: true, data: { prefetchSkipped: true } };
    const usableSource = source && !isPartialMediaUrl(source) && !matching?.unexpectedRange
      && !observedRange ? source : null;
    const candidates = [];
    if (usableSource) {
      const hint = candidate(usableSource);
      if (mutedLoop && hint.kind === 'direct') hint.mutedLoop = true;
      candidates.push(hint);
    }
    if (matchedManifest) candidates.push({ url: matchedManifest.url, kind: matchedManifest.kind, mimeType: matchedManifest.mime || undefined });
    const wholeRepresentation = usableSource && matching && isWholeDirectSource(matching)
      && /^(?:audio|video)\//.test(matching.mime);
    const title = binding || !youTube ? message.title : undefined;
    // A dedicated-worker MediaSourceHandle has no window-observable buffers.
    // Offer explicit confirmation only; no native request before selection.
    function workerChoice() {
      if (prefetch || !binding || source
          || message.workerMediaSource !== true
          || !sender.documentId || sender.tab?.incognito || !Number.isInteger(tab)
          || typeof message.playerKey !== 'string' || !message.playerKey || message.playerKey.length > 100
          || !Number.isInteger(message.generation) || message.generation < 1
          || !playerActiveOrLoaded || changedAt <= 0 || changedAt > now + 1000) return null;
      let choices, workerEvidence;
      if (manifest) {
        if (message.manifestOnPlayer !== true || manifest.protocol !== 'https:' || manifest.search
            || !/\.(?:m3u8|mpd)$/i.test(manifest.pathname) || isPartialMediaUrl(manifest)) return null;
        choices = [{ url: manifest.href, kind: VesperPlayerSource.kind(manifest.href), workerDeclaration: true }];
      } else {
        if (message.multiplePlayers === true || !player.durationSeconds || player.live === true) return null;
        const eligible = workerObservedCandidates(state.sources, sender.documentId, frame, changedAt, now, player, trace);
        if (!eligible) return null;
        workerEvidence = workerCandidateSnapshot(eligible);
        choices = eligible.map(item => ({ ...item, workerObserved: true }));
      }
      const context = { identity, tab, frame, documentId: sender.documentId, signed: false,
        generation: message.generation, playerKey: message.playerKey, playerUrl: message.playerUrl || '', title,
        workerPlayerFacts: player, workerChangedAt: changedAt, workerEvidence };
      candidateCount = choices.length;
      return { ok: true, data: { title, sourceChoices: rememberSourceSelections(choices, context) } };
    }
    // Generic worker playback has no independently attributable current URL.
    // Do not let the ordinary page/traffic path bypass explicit confirmation.
    // A specific post identity can still use its existing resolver checks.
    if (message.workerMediaSource === true && !source && !specificIdentity)
      return workerChoice() || await independentFallback()
        || { ok: false, code: 'no-reusable-source', message: 'VESPER couldn’t verify a source for this player.' };
    async function browserFallback(failure) {
      if (!wholeRepresentation || !['host-missing', 'host-error', 'app-unavailable', 'network',
        'sign-in', 'no-media', 'unavailable', 'timeout'].includes(failure?.code)) return failure;
      await browserChoicesReady;
      const token = crypto.randomUUID();
      for (const [key, choice] of browserChoices)
        if (choice.expires <= Date.now()) browserChoices.delete(key);
      while (browserChoices.size >= 32) browserChoices.delete(browserChoices.keys().next().value);
      browserChoices.set(token, { url: source.href, generation: message.generation ?? 0,
        ...(typeof message.playerKey==='string'?{playerKey:message.playerKey}:{}),
        identity, page: page.origin, nativeFailure: mediaLookupTrace(failure),
        tab, frame, documentId: sender.documentId, expires: Date.now() + 120_000 });
      await saveBrowserChoices();
      return { ok: true, data: { browserChoice: token, title, choices: [{ index: 0,
        label: matching.mime.startsWith('audio/') ? 'Original audio' : 'Original file',
        detail: 'Saves with Chrome', container: typeName(matching.mime) }] } };
    }

    // A page-wide result could describe a different player on an unfamiliar page.
    if ((socialFeed || facebookPlayback || binding && message.multiplePlayers === true && /^https?:/.test(identity))
        && !possibleSources.length) {
      if (prefetch) return { ok: true, data: { prefetchSkipped: true } };
      const exact = usableSource ? candidate(usableSource) : matchedManifest;
      if (exact) {
        const reply = forCurrentPlayer(await cancellableDiscoveryRequest(
          exactSourceRequest(exact, auth, page.href, title, playbackFingerprints, undefined, undefined, prefetch), 20000, flightSignal), exact.url);
        observedOutcomes = [mediaLookupTrace(reply)];
        return browserFallback(await checkedSourceReply(reply, matching?.url === exact.url ? matching : exact, auth));
      }
      return workerChoice() || await independentFallback()
        || { ok: false, code: 'no-reusable-source', message: 'VESPER couldn’t verify a source for this player.' };
    }
    // A single-video page can give the resolver a better identity than nearby network traffic.
    const pageInput = { ...auth, url: page.href, pageTitle: title,
      candidates: !youTube || candidates.length ? candidates : undefined,
      ...(firstVerifiedFormat ? { firstVerifiedFormat: true } : {}),
      ...(playbackFingerprints.length ? { playbackFingerprints } : {}) };
    // Only anonymous, exact-input requests share a flight. Signed-in clicks retain their own authorization.
    const pageKey = lookupKey + '|' + JSON.stringify([pageInput.candidates, pageInput.pageTitle]);
    const pageLookup = async () => {
      // Anonymous shared discovery can belong to multiple explicit cases; do not
      // assign a shared native lookup to whichever waiter happened to start it.
      const lookup = (pageSignal) => cancellableDiscoveryRequest(envelope('media-options', { ...pageInput,
        ...(prefetch ? { speculativeMedia: true } : {}),
        ...(!prefetch && !sender.tab?.incognito && (auth.authorized || message.refresh === true) ? acquisitionCorrelation(message) : {}) }), 60000, pageSignal);
      const checkedPage = async result => {
        let reply = forCurrentPlayer(result);
        if (!prefetch && reply?.ok && !VesperPlanner.hasDiscoveryResult(reply))
          reply = {ok:false,code:'no-media',message:'The resolver returned no executable media choices.'};
        pageOutcome = mediaLookupTrace(reply);
        trace?.('page-lookup-returned', { native:pageOutcome, candidates:reply?.data?.choices?.length || 0 });
        return withFormatEvidence(reply, { kind: 'page', signed: auth.authorized === true,
          expiresAt: source ? VesperEvidenceGraph.expiresAt(source.href) : null,
          ...(matching ? { currentResource: await evidenceDigest(evidenceSignature(matching)) } : {}) });
      };
      if (auth.authorized || message.refresh === true)
        return checkedPage(await lookup(flightSignal));
      const shareLookup = async () => {
        const nowTs = Date.now();
        for (const [key, entry] of recentPageLookups)
          if (entry.expires <= nowTs) recentPageLookups.delete(key);
        if (!formatLookups.has(pageKey)) {
          const recent = recentPageLookups.get(pageKey);
          if (recent && recent.expires > nowTs) return recent.reply;
        }
        return joinDiscoveryFlight(formatLookups, pageKey, lookup, {
          signal: flightSignal,
          onSuccess: reply => {
            if (reply?.ok && reply.data?.choices?.length && !reply.data.browserChoice
                && !reply.data.sourceChoices && !reply.data.hasMoreUnverifiedFormats) {
              recentPageLookups.delete(pageKey);
              while (recentPageLookups.size >= MEDIA_PREFETCH_LIMIT)
                recentPageLookups.delete(recentPageLookups.keys().next().value);
              recentPageLookups.set(pageKey, { tab, reply, expires: Date.now() + 10_000 });
            }
          }
        });
      };
      // Skipped prefetch is a local decision and must never become a shared reply.
      const reply = prefetch ? await prepareMediaFormats(tab, page.hostname, shareLookup) : await shareLookup();
      return checkedPage(reply);
    };
    // Both routes can answer for this player. Where the page lookup keeps being refused, the player's own
    // traffic is asked first and the page lookup becomes the fallback, instead of failing slowly on every click.
    const lookupStrategy = auth.authorized ? 'page-lookup-signed-v3' : 'page-lookup-v3';
    if (prefetch) return pageLookup();
    const bothRoutes = !!singleVideo && possibleSources.length > 0;
    const trafficStrategy = 'observed-lookup-v2';
    const experienceCase = sender.documentId && typeof message.playerKey === 'string' && message.playerKey.length <= 100
      && Number.isInteger(message.generation) && message.generation > 0
      ? [sender.documentId, frame, message.playerKey, message.generation].join(':') : null;
    let adapterPromising = true;
    if (bothRoutes) {
      const observedAt = Date.now();
      const [adapter, traffic] = await Promise.all([
        VesperExperience.lookupMetrics(page.hostname, lookupStrategy, observedAt),
        VesperExperience.lookupMetrics(page.hostname, trafficStrategy, observedAt)
      ]);
      // Reliability gates both routes; among reliable routes, one that verified clearly faster here goes first.
      adapterPromising = adapter.promising && traffic.score <= adapter.score + 0.35
        && !VesperExperience.clearlyFaster(traffic.pace, adapter.pace);
    }
    const lookupRun = bothRoutes ? lookupPlan({ scope: [tab, frame, sender.documentId].join(':'), message, source,
      possibleSources, changedAt, adapterPromising }) : null;
    const witnessedPlayback = possibleSources.some(candidate => exactResources.has(candidate.url) || candidate.sliceEvidence?.length);
    const trafficFirst = serialLookups && witnessedPlayback || lookupRun?.next().next?.route === 'verify-observed';
    trace?.('route-planned', { route:trafficFirst?'verify-observed':'adapter-lookup', candidates:possibleSources.length,
      witnessed:witnessedPlayback, signedIn:auth.authorized===true, reuse:adapterPromising });
    let pageHealth = null, lookupStartedAt = 0, trafficStartedAt = 0;
    const learnLookup = reply => {
      const disposition = VesperPlanner.lookupDisposition(reply);
      lookupRun?.report({ route: 'adapter-lookup', outcome: disposition.outcome });
      pageHealth = disposition.health;
      return bothRoutes && pageHealth === 'usable' && experienceCase && !reply?.data?.hasMoreUnverifiedFormats
        ? VesperExperience.note(page.hostname, lookupStrategy, 'verified', Date.now(), experienceCase,
        lookupStartedAt ? Date.now() - lookupStartedAt : null).catch(() => {}) : undefined;
    };
    let trafficWork, trafficSpeculative = false;
    const startTraffic = (speculative = false) => {
      if (trafficWork && trafficSpeculative && !speculative) trafficWork = null;
      if (!trafficWork) {
        trafficSpeculative = speculative;
        trafficStartedAt = Date.now();
        trafficWork = (async () => {
          const pickerTitle = binding ? message.title : undefined;
          const context = { identity, tab, frame, documentId: sender.documentId, signed: auth.authorized === true,
            playerFacts: player,
            generation: message.generation, playerKey: message.playerKey, playerUrl: message.playerUrl, title: pickerTitle };
          // Include exact witnesses for recently observed direct/range candidates
          // too; the earlier scoped pass already covered blob-backed players.
          if (fingerprints.size && !prefetch && source !== null) {
            for (const url of await matchPlaybackFingerprints(possibleSources, playbackFingerprints)) exactResources.add(url);
          }
          // Resource witnesses must influence the verification budget, not only the display order.
          const ranked = groupObservedAssets(rankObservedSources(possibleSources, changedAt, resourceWitness, rankingFragments, exactResources, source?.href || '')
            .slice(0, VERIFY_LIMIT + 4), identity);
          // Reserve the existing probe budget for a distinct corroborated parent
          // rather than spending it entirely on standalone responses.
          const parents = binding && !source ? reservedParentCandidates(message,sender,state,ranked,now) : [];
          const reserve = parents.length;
          const budget = VERIFY_LIMIT - reserve;
          const options = { auth, pageUrl: page.href, title: pickerTitle, playbackFingerprints: [...fingerprints], tab, verificationScope,
            playbackPayloadFingerprints: binding && !source && playbackPayloadFingerprints.length >= 2 ? playbackPayloadFingerprints : undefined,
            expectedPlaybackDuration: player.durationSeconds, deadline: Date.now() + VERIFY_DEADLINE_MS, trace, signal: trafficCancellation.signal, speculative };
          const checked = [];
          if (serialLookups) {
            // Respect refusals and a single shared verification budget, even
            // when a grouped source falls back to its original observed members.
            checked.push(...await verifyObservedSerial(ranked.slice(0, budget), options, budget));
          } else checked.push(...await verifyObservedSources(ranked.slice(0, budget), options, budget));
          return { pickerTitle, context, fingerprints, exactResources, ranked, options, checked, parents, reserve, speculative };
        })();
        // A quick successful page answer may win before a speculative check finishes.
        // The speculative route only asks for formats; it never dispatches a download.
        void trafficWork.catch(() => {});
      }
      return trafficWork;
    };
    if ((possibleSources.length === 0 || singleVideo) && !trafficFirst) {
      // Preserve the page's policy/identity verdict. If it is slow, overlap a
      // bounded exact-source check so a refusal does not cost two serial waits.
      const hedge = bothRoutes && !serialLookups && !formatLookups.has(pageKey) ? setTimeout(() => startTraffic(true), LOOKUP_HEDGE_MS) : null;
      let reply;
      lookupStartedAt = Date.now();
      try { reply = await pageLookup(); }
      finally { if (hedge !== null) clearTimeout(hedge); }
      await learnLookup(reply);
      // The page endpoint may require login even while the current browser
      // has access to its media. Only fresh exact observed resources may
      // answer that failure, not timing-only candidates or another post.
      if (!prefetch && binding && !independentAttempted && !trafficWork
          && (reply.code === 'sign-in' || VesperPlanner.lookupDisposition(reply).health === 'structural-miss'
            && postDeclarationUrls(message,sender,page).length > 0) && await signInEnabled()) {
        independentAttempted = true;
        const recovered = await independentObjectOptions(message,sender,page,player,null,true);
        if (recovered) return recovered;
      }
      // Page-only access/rate refusals on non-social sites do not invalidate a distinct,
      // already observed resource. Its own native verification remains mandatory.
      if (VesperPlanner.lookupDisposition(reply).stop && (serialLookups
          || !['blocked', 'rate-limited'].includes(reply.code))) return reply;
      if (possibleSources.length === 0) {
        if (reply.ok) return reply;
        // An exact observed player resource can be checked without the page
        // adapter. Do not retry policy/protection or uncertain identity failures.
        const exact = wholeRepresentation ? matching : matchedManifest;
        if (!prefetch && exact && Number.isInteger(message.generation) && message.generation > 0
            && !(serialLookups && SOCIAL_LOOKUP_STOPS.has(reply.code) && reply.code !== 'browser-context')
            && ['browser-context', 'sign-in', 'site-refused', 'source-changed', 'no-media', 'unavailable', 'source-unavailable', 'source-expired'].includes(reply.code)) {
          const checked = forCurrentPlayer(await cancellableDiscoveryRequest(exactSourceRequest(exact, auth, page.href, title, playbackFingerprints), 20000, flightSignal), exact.url);
          observedOutcomes = [mediaLookupTrace(checked)];
          if (checked.ok && checked.data?.choices?.length) return checkedSourceReply(checked, exact, auth);
          if (['protected','blocked','region-restricted','rate-limited','desktop-version-mismatch'].includes(checked.code)) return checked;
        }
        if (['no-media', 'no-reusable-source', 'unsupported'].includes(reply.code) && !observedOutcomes.length) {
          const declared = workerChoice();
          if (declared) return declared;
        }
        return browserFallback(reply);
      } else if (reply.ok || serialLookups && SOCIAL_LOOKUP_STOPS.has(reply.code) || !LOOKUP_REFUSALS.includes(reply.code)) {
        return reply;
      }
    }
    if (possibleSources.length > 0) {
      let traffic = await startTraffic(false);
      if (traffic.speculative && !flightSignal?.aborted && traffic.checked.length > 0
          && traffic.checked.every(result => result.reply?.code === 'session-pressure'))
        traffic = await startTraffic(false);
      const { pickerTitle, context, fingerprints, exactResources, ranked, options, checked, parents, reserve } = traffic;
      const usableReply = result => result.reply?.ok && result.reply.data?.choices?.length;
      // A global failure is not a reason to ask the user to retry every URL.
      const incompatible = checked.find(result => result.reply?.code === 'desktop-version-mismatch');
      if (incompatible && !checked.some(usableReply)) return incompatible.reply;
      // An unrelated usable stream must not exhaust the search when real playback evidence exists.
      // One additional bounded wave is allowed if no verified source matches it.
      const boundMatch = result => usableReply(result) && (exactResources.has(result.source.url)
        || result.source.group?.some(member => exactResources.has(member.url))
        || result.source.sliceEvidence?.every(member => exactResources.has(member.url))
        || VesperMediaEvidence.manifestMatches(result.reply,[...fingerprints])>0);
      const needsMore = !checked.some(usableReply) || fingerprints.size > 0 && !checked.some(boundMatch);
      if (!reserve && !socialSite && needsMore && ranked.length > VERIFY_LIMIT && options.deadline - Date.now() >= 1000
          && !checked.some(result => SOCIAL_LOOKUP_STOPS.has(result.reply?.code)
            || ['host-missing', 'app-unavailable', 'host-error'].includes(result.reply?.code))) {
        const remaining = ranked.slice(VERIFY_LIMIT, VERIFY_LIMIT + 4);
        checked.push(...await (serialLookups
          ? verifyObservedSerial(remaining, options, 4) : verifyObservedSources(remaining, options, 4)));
      }
      observedOutcomes = checked.slice(0, 8).map(result => mediaLookupTrace(result.reply));
      const socialRefusal = serialLookups && checked.find(result => SOCIAL_LOOKUP_STOPS.has(result.reply?.code));
      if (socialRefusal && !checked.some(usableReply)) return browserFallback(socialRefusal.reply);
      const association = VesperMediaEvidence.associate({
        sources: checked, player, currentUrl: source?.href || '',
        resources: [...resourceWitness], exactResources: [...exactResources], playbackFingerprints:[...fingerprints], fragments: rankingFragments.map(fragment =>
          fragment.origin + '/' + fragment.parts.join('/')),
        scope: [tab, frame, sender.documentId].join(':'), playerKey: message.playerKey || 'player',
        generation: Number.isSafeInteger(message.generation) && message.generation > 0 ? message.generation : 1,
        worker: message.workerMediaSource === true
      });
      for (const node of association.nodes) {
        if (!node.compatible) mismatchedUrls.add(node.entry.source.url);
        trace?.('source-association', { compatible:node.compatible, direct:!!node.direct, witnessed:!!node.witnessed,
          selected:association.selected===node.entry, sourceKind:node.entry.source.kind,
          mime:node.entry.source.mime, status:node.entry.reply?.data?.status,
          reason:node.direct ? 'direct-match' : node.witnessed ? 'witnessed-match' : node.compatible ? 'duration-compatible' : 'candidate-rejected' },node.entry.source.url);
      }
      const ordered = association.nodes.map(node => node.entry);
      const usable = distinctVerifiedDeliveries(association.nodes.filter(node => node.compatible).map(node => node.entry),
        auth.authorized === true);
      // The ordinary route also sees exact samples. Preserve independent
      // matching through the source token rather than ranking by duration.
      const samples = new Map(usable.map(result => [result, verifiedPayloadSamples(result.reply,playbackPayloadFingerprints,player.kind)]));
      const sampled = usable.filter(result => samples.get(result).length >= 2);
      if (!sampled.length && association.selected && !association.selected.source.sliceEvidence && usable.includes(association.selected)) {
        if (bothRoutes && experienceCase) {
          await VesperExperience.note(page.hostname, trafficStrategy, 'verified', Date.now(), experienceCase,
            trafficStartedAt ? Date.now() - trafficStartedAt : null).catch(() => {});
          if (pageHealth === 'structural-miss')
            await VesperExperience.note(page.hostname, lookupStrategy, 'refused', Date.now(), experienceCase).catch(() => {});
        }
        return checkedSourceReply(association.selected.reply, association.selected.source, auth);
      }
      // Timing found these, so the user confirms which one is this player, even when only one
      // verified. Each row shows checked facts, and choosing it reuses the verified reply at once.
      // A matching duration or label does not prove two URLs are the same source.
      if (!usable.length) {
        const recovered = await recoverReservedParent(parents,checked,message,sender,page,player,trace,options.deadline);
        if (recovered) return recovered;
      }
      if (usable.length > 0) {
        // A verified list may still describe a different program. Do not
        // reward traffic until an independently bound selection is confirmed.
        const sourceChoices = rememberSourceSelections((sampled.length ? sampled : usable).map(result =>
          ({ ...result.source, verified: result.reply,
            payloadSampleMatch: samples.get(result).length >= 2,
            payloadWitnesses: samples.get(result).length >= 2 ? samples.get(result) : undefined,
            experienceCase: bothRoutes && experienceCase && association.nodes.some(node =>
              node.entry === result && node.compatible && (node.direct || node.witnessed)
              && !result.source.group && !result.source.sliceEvidence) ? experienceCase : null })), context);
        const labels = new Map();
        for (const choice of sourceChoices) {
          const key = choice.displayLabel;
          labels.set(key, (labels.get(key) || 0) + 1);
        }
        const ordinal = new Map();
        for (const choice of sourceChoices) {
          const key = choice.displayLabel;
          if (labels.get(key) > 1) {
            const index = (ordinal.get(key) || 0) + 1;
            ordinal.set(key, index);
            choice.displayLabel = key + ' · Source ' + index;
          }
        }
        return { ok: true, data: { title: pickerTitle, sourceChoices, verifiedSources: true } };
      }
      const refusal = bestRefusal(ordered);
      lookupRun?.report({ route: 'verify-observed', outcome: 'failed' });
      // A witnessed stream can fail even when the exact post remains usable.
      const retryPost = socialSite ? singleVideo && !pageOutcome : lookupRun?.next().next?.route === 'adapter-lookup';
      if (!socialFeed && trafficFirst && retryPost && !socialRefusal
          && !checked.some(result => ['protected', 'blocked', 'rate-limited', 'desktop-version-mismatch'].includes(result.reply?.code))) {
        const reply = await pageLookup();
        await learnLookup(reply);
        if (!refusal || reply.ok || ['protected', 'blocked', 'region-restricted', 'rate-limited', 'desktop-version-mismatch'].includes(reply.code)) return reply;
      }
      if (refusal) return browserFallback(refusal);
    }
    return { ok: false, code: 'no-reusable-source',
      message: 'This player’s video isn’t available as a file or stream VESPER can reuse.' };
  })();
  // Share the fully decorated answer (including browser-body availability), not
  // the raw native reply. Otherwise concurrent opens can render different formats.
  return (async () => {
    let rawReply;
    try { rawReply = await task; }
    finally {
      flightSignal?.removeEventListener('abort', onFlightAbort);
      trafficCancellation.abort();
    }
    if (flightSignal?.aborted) return discoveryCancelled();
    let reply = explainMediaProtocol(rawReply);
    // Recover a scoped object player through the same independent evidence route,
    // regardless of whether Chrome reports a service worker or a native worker.
    if (!prefetch && binding && !source && !candidateCount && !reply?.ok && VesperPlanner.discoveryCanContinue(reply)
        && !independentAttempted) {
      const alternative = await independentFallback(false, flightSignal);
      if (alternative) reply = alternative;
    }
    if (flightSignal?.aborted) return discoveryCancelled();
    // A native resolver failure may also allow a verified browser copy.
    if (!prefetch && (reply.data?.browserChoice || !reply.ok && MEDIA_BODY_REFUSALS.includes(reply.code))) {
      const useSignIn = await useBrowserSignIn();
      const proof = await observedBrowserBodyProof(await tabState(tab), message, sender, useSignIn);
      trace?.('browser-body-checked', { bodyProof:!!proof, conflict:!!proof && mismatchedUrls.has(proof.url),
        signedIn:useSignIn === true, bytes:proof?.length, mime:proof?.mime,
        finalRoute:proof?.url || page.href,
        reason:proof ? (mismatchedUrls.has(proof.url) ? 'mismatched-candidate' : 'eligible') : (message.workerMediaSource ? 'worker-ineligible' : source ? 'http-body-ineligible' : 'no-body-proof') });
      if (proof && !mismatchedUrls.has(proof.url) && (proof.credentials !== 'include' || useSignIn)) {
        return { ok: true, code: 'ok', data: { ...reply.data, browserBodyAvailable: true,
          browserBodyProof: proof,
          browserBodyFormat: { mime: proof.mime, sizeBytes: proof.length, container: typeName(proof.mime), url: proof.url } } };
      }
    }
    if (!prefetch && !reply.ok) {
      return { ...reply, data: { ...reply.data, mediaFailure: {
        code: mediaLookupOutcome(reply), boundPlayer: binding, boundPost: postBound, signedIn: auth.authorized === true,
        responses: scoped.length, exactMatches: observedUrls.size, candidates: candidateCount,
        postLookup: pageOutcome, observedLookups: observedOutcomes
      } } };
    }
    return reply;
  })();
  };
  return forCurrentPlayer(await joinDiscoveryFlight(mediaLookups, pendingKey, runPlayerOptions, {
    signal,
    onSuccess: reply => {
      if (!auth.authorized && reply?.ok && !reply.data?.prefetchSkipped) rememberMediaOptions(lookupKey, tab, reply);
      for (const key of recentPageLookups.keys())
        if (key.startsWith(lookupKey + '|')) recentPageLookups.delete(key);
    }
  }));
}

async function selectBrowserFile(message, sender) {
  if (message.serviceWorkerPlayback === true) return { ok:false, code:'expired-selection', message:'Refresh the formats for the current video.' };
  await browserChoicesReady;
  await generationFencesReady;
  const choice = browserChoices.get(message.browserChoice);
  if (!choice || choice.expires <= Date.now() || choice.tab !== sender.tab?.id || choice.frame !== (sender.frameId ?? 0)
    || !sender.documentId || choice.documentId !== sender.documentId
    || choice.generation !== (message.generation ?? 0) || choice.playerKey&&choice.playerKey!==message.playerKey || choice.url !== VesperPlayerSource.http(message.playerUrl)?.href
    || choice.identity !== VesperPlayerSource.identity(mediaPage(message, sender)?.href))
    return { ok: false, code: 'expired-selection', message: 'Refresh the formats for the current video.' };
  const inFlight = browserChoiceStarts.get(message.browserChoice);
  if (inFlight) return await inFlight;
  const operation = confirmOrStartBrowserChoice(choice,()=>!generationRevoked(message,sender));
  browserChoiceStarts.set(message.browserChoice, operation);
  try { return await operation; }
  finally { if (browserChoiceStarts.get(message.browserChoice) === operation) browserChoiceStarts.delete(message.browserChoice); }
}

async function selectMediaSource(message, sender) {
  await generationFencesReady;
  if(generationRevoked(message,sender))return expiredFormats();
  const token = message.sourceChoice;
  const selection = await takeSourceSelection(token,message,sender);
  const refuse = reason => {
    const page = mediaPage(message, sender);
    if (page) developmentStep(message, sender, page, 'source-selection', 'source-selection-refused', {reason});
    return expiredFormats();
  };
  if (!selection || selection.expires <= Date.now()) {
    sourceSelections.delete(token);
    return refuse('token-expired');
  }
  if (message.serviceWorkerPlayback === true && !selection.independentObject) return refuse('controlled-playback');
  if (selection.independentObject && ((message.serviceWorkerPlayback === true) !== (selection.independentControlled !== false) || sender.tab?.incognito
      || selection.independentSinglePlayer && message.multiplePlayers !== false
      || selection.independentWorker && (message.workerMediaSource !== true || message.multiplePlayers !== false))) return refuse('player-context');
  const page = mediaPage(message, sender);
  if (!page || selection.tab !== sender.tab?.id || selection.frame !== (sender.frameId ?? 0)
      || selection.documentId !== sender.documentId || selection.identity !== VesperPlayerSource.identity(page.href)
      || selection.generation !== message.generation || selection.playerKey !== message.playerKey || selection.playerUrl !== (message.playerUrl || '')) {
    sourceSelections.delete(token);
    return refuse('scope-changed');
  }
  sourceSelections.delete(token);
  if (selection.workerDeclaration) {
    if (sender.tab?.incognito || message.workerMediaSource !== true
        || VesperPlayerSource.http(message.manifestUrl)?.href !== selection.url)
      return { ok: false, code: 'expired-selection', message: 'The player declaration changed. Refresh the formats.' };
    if (!(await refreshNeverCaptureHosts()) || matchesNeverCaptureHost({url:selection.url,referrer:sender.url}))
      return { ok: false, code: 'blocked', message: 'VESPER could not confirm that this site permits native acquisition.' };
    const reply = explainMediaProtocol(await nativeRequest(exactSourceRequest(selection, {}, page.href, selection.title), 20000));
    if (reply?.ok && reply.data?.choices?.length
        && !VesperMediaEvidence.matchesPlayback(selection.workerPlayerFacts, VesperMediaEvidence.mediaFacts(reply)))
      return { ok: false, code: 'source-changed', message: 'The declared stream does not match this playback.' };
    // Explicit declaration checks do not become independently verified identity labels.
    return bindFormatSession(reply, message, sender, await formatEvidence(selection));
  }
  const state = await tabState(selection.tab);
  const now = Date.now();
  const current = selected => state.sources.some(source => source.url === selected.url && source.documentId === selection.documentId
    && (source.frameId ?? 0) === selection.frame && source.seen >= selected.seen && source.kind === selected.kind
    && source.seen >= now - (selected.kind === 'direct' ? 120_000 : sourceLifetime(selected)) && source.seen <= now + 1000
    && (source.kind !== 'direct' || (isWholeDirectSource(source) || isRangedMediaCandidate(source)
      || selected.sliceWitness === true && (source.rangeResource === true || source.querySlice === true)
        && source.querySlice === selected.querySlice
        && source.rangeStart === selected.rangeStart && source.rangeEnd === selected.rangeEnd) && !source.conflictingValidator
      && source.validator === selected.validator && source.bytes === selected.bytes && source.mime === selected.mime));
  const selectedEvidence = (selection.group || [selection]).flatMap(item =>
    item.sliceEvidence?.map(source => ({...source, sliceWitness:true})) || [item]);
  const pinned = selection.postDeclaration ? null : await pinnedObjectEvidence(selection);
  if (!selection.postDeclaration && !pinned && !selectedEvidence.every(current)) return refuse('witness-changed');
  if (selection.workerObserved) {
    const stillEligible = workerObservedCandidates(state.sources, selection.documentId, selection.frame,
      selection.workerChangedAt, now, selection.workerPlayerFacts);
    if (sender.tab?.incognito || message.workerMediaSource !== true || message.manifestUrl
        || message.multiplePlayers !== false || selection.seen < now - 30000
        || !stillEligible || workerCandidateSnapshot(stillEligible) !== selection.workerEvidence)
      return { ok: false, code: 'expired-selection', message: 'The worker source changed. Refresh the formats.' };
    if (!(await refreshNeverCaptureHosts()) || matchesNeverCaptureHost({url:selection.url,referrer:sender.url}))
      return { ok: false, code: 'blocked', message: 'VESPER could not confirm that this site permits native acquisition.' };
    const reply = explainMediaProtocol(await nativeRequest(exactSourceRequest(selection, {}, page.href, selection.title), 20000));
    const latest = workerObservedCandidates((await tabState(selection.tab)).sources, selection.documentId, selection.frame,
      selection.workerChangedAt, Date.now(), selection.workerPlayerFacts);
    if (!latest || workerCandidateSnapshot(latest) !== selection.workerEvidence)
      return { ok: false, code: 'expired-selection', message: 'The worker source changed during verification. Refresh the formats.' };
    const facts = VesperMediaEvidence.mediaFacts(reply);
    // Unlike a declared manifest, a timing-only candidate needs positive
    // duration and track agreement in addition to the user's confirmation.
    if (reply?.ok && reply.data?.choices?.length && (!facts.durationSeconds || facts.live === true
        || (selection.workerPlayerFacts.kind === 'audio' ? facts.hasAudio !== true : facts.hasVideo !== true)
        || !VesperMediaEvidence.matchesPlayback(selection.workerPlayerFacts, facts)))
      return { ok: false, code: 'source-changed', message: 'The detected stream could not be matched to this playback.' };
    return bindFormatSession(reply, message, sender, await formatEvidence(selection));
  }
  const guard = pinned || await formatEvidence(selection, selectedEvidence);
  if (!await matchesFormatEvidence(guard, message, sender)) return refuse('guard-changed');
  const auth = selection.parentWitnesses || selection.anonymousSampleOnly ? {} : await mediaAuthorization(page.href, sender, { userGesture: true,
    candidateUrls: (selection.group || [selection]).map(source => source.url) });
  if (selection.postDeclaration && !auth.authorized) return refuse('sign-in-changed');
  // Signed choices get a fresh check so changing sign-in permissions cannot reuse the earlier session.
  const expiry = Date.parse(selection.verified?.data?.formatsExpireAt || '');
  const reusable = !selection.signed && !auth.authorized && selection.verified?.ok && (!Number.isFinite(expiry) || expiry > now);
  if(selection.parentWitnesses&&!reusable)return refuse('parent-proof-expired');
  const reply = reusable
    ? selection.verified
    : explainMediaProtocol(await nativeRequest(exactSourceRequest(selection, auth, page.href, selection.title, undefined, selection.playerFacts?.durationSeconds, selection.payloadWitnesses), 60000));
  if (selection.payloadWitnesses?.length
      && verifiedPayloadSamples(reply,selection.payloadWitnesses,selection.playerFacts?.kind).length!==selection.payloadWitnesses.length)
    return refuse('payload-match-changed');
  if (reply?.ok && reply.data?.choices?.length
      && (selection.independentObject ? !independentMediaMatch(selection.playerFacts,reply)
        : !VesperMediaEvidence.matchesPlayback(selection.playerFacts || {}, VesperMediaEvidence.mediaFacts(reply))))
    return { ok: false, code: 'source-changed', message: 'The selected source no longer matches this playback.' };
  if (pinned && (!reply?.ok || reply.data?.deliveryFingerprint !== selection.objectProof.fingerprint
      || !Array.isArray(reply.data?.wholeObjectResources))) return refuse('proof-changed');
  const finalGuard = { ...guard, signed: auth.authorized === true };
  if (!await matchesFormatEvidence(finalGuard, message, sender)) return refuse('final-guard-changed');
  if (finalGuard.parentWitnesses && !await currentParentPlayback(message, sender, finalGuard.parentWitnesses, 'source'))
    return refuse('playback-changed');
  const bound=await bindFormatSession(reply,message,sender,finalGuard);
  if(bound?.ok&&bound.data?.choices?.length){
    if(selection.experienceCase)await VesperExperience.note(page.hostname,'observed-lookup-v2','verified',Date.now(),selection.experienceCase).catch(()=>{});
    if(selection.missedPost&&!auth.authorized&&!await signInEnabled())
      await VesperExperience.note(page.hostname,selection.missedPost,'refused',Date.now(),selection.identity).catch(()=>{});
  }
  return bound;
}

async function confirmOrStartBrowserChoice(choice,stillCurrent=()=>true) {
  if (choice.started) {
    let existing;
    try { existing = await findStartedBrowserChoice(choice); }
    catch { return { ok: false, code: 'chrome-download-status-unavailable', message: 'Chrome could not confirm this download. Try again shortly.' }; }
    if (existing) {
      choice.downloadId = existing.id;
      await saveBrowserChoices();
      return { ok: true };
    }
    choice.started = false;
    delete choice.startedAt;
    delete choice.downloadId;
    await saveBrowserChoices();
  }
  if(!stillCurrent())return expiredFormats();
  const started=await startBrowserChoice(choice,stillCurrent);
  if(!started&&!stillCurrent())return expiredFormats();
  return started
    ? { ok: true }
    : { ok: false, code: 'chrome-download-failed', message: 'Chrome could not start this download.' };
}

// describing a source: honest quality choices

const mb = n => n < 1024 ? `${n} B` : n < 104858 ? `${(n / 1024).toFixed(1)} KiB`
  : n >= 1073741824 ? `${(n / 1073741824).toFixed(2)} GiB` : `${(n / 1048576).toFixed(n >= 104857600 ? 0 : 1)} MiB`;
const typeName = (mime) => ({ 'video/mp4': 'MP4', 'video/webm': 'WebM', 'audio/mpeg': 'MP3', 'audio/mp4': 'M4A', 'audio/ogg': 'Ogg' }[mime] || (mime ? mime.split('/')[1]?.toUpperCase() : 'File'));

async function describe(url, durationSeconds) {
  const probe = await nativeRequest(envelope('probe', { url }), 20000);
  if (!probe.ok) return { ok: false, code: probe.code, message: probe.message };
  const p = probe.data;
  const eta = (bandwidth) => (durationSeconds > 0 ? `~${mb((bandwidth * durationSeconds) / 8)}` : '');

  if (p.kind === 'direct')
    return { ok: true, choices: [{ id: 'original', label: 'Original', detail: [typeName(p.contentType), p.contentLength ? mb(p.contentLength) : ''].filter(Boolean).join(' · '),
      url, kind: 'http', recommended: true }], more: [] };

  if (p.kind === 'hls-media')
    return { ok: true, choices: [{ id: 'stream', label: 'Stream', detail: 'HLS video', url, kind: 'hls', recommended: true }], more: [] };

  if (p.kind !== 'hls-master') return { ok: false, code: 'unsupported', message: p.message || 'This source cannot be downloaded.' };

  // Deduplicate equivalent qualities (same height): keep the richest stream for each.
  const byHeight = new Map();
  for (const v of p.variants.filter((v) => !v.audioOnly)) {
    const current = byHeight.get(v.height);
    if (!current || v.bandwidth > current.bandwidth) byHeight.set(v.height, v);
  }
  const video = [...byHeight.values()].sort((a, b) => b.height - a.height || b.bandwidth - a.bandwidth);
  const audio = p.variants.filter((v) => v.audioOnly).sort((a, b) => b.bandwidth - a.bandwidth)[0];
  const make = (v, label) => ({ id: `${label}-${v.height}`, label: `${v.height ? v.height + 'p' : 'Auto'} · ${label}`,
    detail: ['HLS', eta(v.bandwidth)].filter(Boolean).join(' · '), url: v.url, kind: 'hls', bandwidth: v.bandwidth });

  const choices = [];
  if (video.length) {
    const best = video[0], smallest = video.reduce((a, b) => (b.bandwidth < a.bandwidth ? b : a));
    choices.push({ ...make(best, 'Best'), recommended: true });
    const balanced = video.filter((v) => v !== best && v !== smallest).sort((a, b) => Math.abs(a.height - 720) - Math.abs(b.height - 720))[0];
    if (balanced) choices.push(make(balanced, 'Balanced'));
    if (smallest !== best) choices.push(make(smallest, 'Smaller'));
  }
  if (audio) choices.push({ id: 'audio', label: 'Audio only', detail: ['HLS audio', eta(audio.bandwidth)].filter(Boolean).join(' · '), url: audio.url, kind: 'hls', audio: true });
  const shown = new Set(choices.map((c) => c.url));
  const more = video.filter((v) => !shown.has(v.url)).map((v) => make(v, `${Math.round(v.bandwidth / 1000)} kbps`));
  return choices.length ? { ok: true, choices, more } : { ok: false, code: 'unsupported', message: 'No downloadable quality was found.' };
}

// messages from the popup and content scripts

// Content scripts run inside web pages, and a page that breaks out of its sandbox can forge their messages.
// They get only what the in-page picker needs. Link submissions and settings stay with extension pages.
const EXTENSION_PAGES = `chrome-extension://${chrome.runtime.id}/`;
const CONTENT_COMMANDS = new Set(['refresh-page-status', 'butterfly-site-scope', 'early-download', 'embedded-media-review', 'torrent-add', 'smart-submit', 'media-element', 'media-options', 'media-generation-revoke', 'media-discovery-detach', 'playback-copy-gate', 'media-select', 'media-source-select', 'browser-media-select', 'native-picker',
  'diagnostic-failure', 'acquisition-outcome',
  'batch-arm', 'batch-status', 'batch-clear', 'batch-disarm', 'batch-journal-read', 'batch-journal-write', 'batch-journal-ack', 'browser-body-status', 'browser-body-media-proof']);
const PAGE_COMMANDS = new Set([...CONTENT_COMMANDS, 'refresh-claim', 'tab-state', 'hello',
  'native-picker', 'describe', 'retry', 'submit', 'managed-downloads', 'continue-managed']);

function commandsFor(sender) {
  if (!sender || sender.id !== chrome.runtime.id) return null;
  const url = typeof sender.url === 'string' ? sender.url : '';
  if (url.startsWith(EXTENSION_PAGES)) return PAGE_COMMANDS;        // the transfers page lives in a tab, so sender.tab says nothing
  if (sender.tab && /^https?:\/\//i.test(url)) return CONTENT_COMMANDS;
  return null;
}

// Browser-copy observations are scoped to the actual sender document. They are
// receipt observations, not proof of a correctly selected or published file.
async function observeBrowserCopyOutcome(message, sender) {
  const caseId = diagnosticCaseId(message.caseId), attempt = diagnosticCaseId(message.attempt);
  const job = diagnosticCaseId(message.job);
  if (!caseId || !attempt || !sender.tab || sender.tab.incognito
      || !['browser-copy', 'generated-copy'].includes(message.stage)
      || !['copy-accepted', 'copy-failed', 'copy-uncertain', 'copy-cancelled'].includes(message.code)) return { ok: false };
  const page = VesperPlayerSource.http(sender.url);
  if (!page) return { ok: false };
  const generation = captureGeneration;
  await siteRulesLoaded;
  if (!await captureCanBegin(generation) || matchesNeverCaptureHost({ url: page.href })) return { ok: false };
  const code = message.code === 'copy-accepted' && !job ? 'copy-uncertain' : message.code;
  const entry = await recordAcquisitionEvent(code, page.href, undefined, {
    caseId, attempt, stage: message.stage,
    job: code === 'copy-accepted' ? job : undefined,
    state: diagnosticToken(message.reason)
  });
  return { ok: !!entry };
}

// A single diagnostic contract for explicit picker decisions and submissions.
async function observeMediaAcquisition(message, sender, reply) {
  const caseId = diagnosticCaseId(message.caseId);
  if (!caseId || message.prefetch === true || !sender.tab || sender.tab.incognito
      || !['media-options', 'media-source-select', 'media-select', 'browser-media-select', 'smart-submit', 'context-submit'].includes(message.type)) return;
  const page = mediaPage(message, sender) || VesperPlayerSource.http(sender.url);
  if (!page) return;
  const generation = captureGeneration;
  await siteRulesLoaded;
  if (!await captureCanBegin(generation) || matchesNeverCaptureHost({ url: page.href })) return;
  const resolving = message.type === 'media-options' || message.type === 'media-source-select';
  const results = Array.isArray(reply?.results) ? reply.results : [];
  const facts = { caseId, attempt: diagnosticCaseId(message.attempt), stage: message.type,
    generation: message.generation, candidates: Array.isArray(reply?.data?.choices) ? reply.data.choices.length : undefined };
  if (!reply?.ok) {
    await recordAcquisitionEvent(diagnosticToken(reply?.code) || 'request-failed', page.href, undefined, { ...facts, state: 'failed' });
  } else if (resolving) {
    await recordAcquisitionEvent('resolution-returned', page.href, undefined, facts);
  } else if (message.type === 'browser-media-select') {
    await recordAcquisitionEvent('browser-submission-returned', page.href, undefined, facts);
  } else {
    // Record each receipt, including rejected ones. Native job logs own the
    // final delivery outcome; an accepted receipt is not a verified file.
    for (const result of results.slice(0, 26)) {
      await recordAcquisitionEvent(diagnosticToken(result.status) || 'submission-returned', page.href, undefined,
        { ...facts, job: diagnosticCaseId(result.jobId) });
    }
    if (!results.length) await recordAcquisitionEvent('submission-returned', page.href, undefined, facts);
  }
}

chrome.runtime.onMessage.addListener((message, sender, sendResponse) => {
  if (!commandsFor(sender)?.has(message?.type)) {
    sendResponse({ ok: false, code: 'forbidden', message: 'This page can’t ask VESPER for that.' });
    return false;
  }
  (async () => {
    if (message.type === 'refresh-claim') return claimBrowserRefresh(message,sender);
    if (message.type === 'refresh-page-status') return refreshPageStatus(sender);
    if (message.type === 'butterfly-site-scope') {
      const top = VesperPlayerSource.http(sender.tab?.url || '');
      return top && !sender.tab?.incognito ? {ok:true,host:top.hostname.toLowerCase()} : {ok:false};
    }
    if (message.type === 'torrent-add') return requestTorrent(message.url, sender, message.explicitMetadata === true);
    if (message.type === 'embedded-media-review') {
      const page = VesperPlayerSource.http(sender.url), embed = VesperPlayerSource.http(message.url);
      if (!page || !embed || sender.tab?.incognito || !Number.isSafeInteger(sender.tab?.id)
          || embed.origin !== 'https://player.vimeo.com' || !/^\/video\/\d+$/.test(embed.pathname))
        return {ok:false,code:'invalid',message:'This embedded player is not supported.'};
      await siteRulesLoaded;
      if (!await captureCanBegin() || matchesNeverCaptureHost({url:embed.href,referrer:page.href}))
        return {ok:false,code:'capture-disabled',message:'VESPER is paused or disabled for this site.'};
      // Explicit review only: no automatic download or cross-origin cookies.
      return openNativeMediaReview({url:embed.href,pageTitle:'',candidates:[]});
    }
    if (message.type === 'early-download') return earlyDirectDownload(message, sender);
    if (message.type === 'acquisition-outcome') return observeBrowserCopyOutcome(message, sender);
    if (message.type === 'diagnostic-failure') {
      const page = VesperPlayerSource.http(sender.url);
      if (!page || sender.tab?.incognito) return { ok: false };
      await siteRulesLoaded;
      if (matchesNeverCaptureHost({ url: page.href })) return { ok: false };
      const generatedFallback = message.category === 'generated-fallback'
        && ['generated-busy', 'generated-url', 'generated-size', 'generated-name',
          'generated-mime', 'generated-script-policy', 'generated-policy-pending'].includes(message.code);
      if (message.category === 'generated-fallback' && (!generatedFallback || !await captureCanBegin()))
        return { ok: false };
      const kind = generatedFallback ? 'handoff' : message.category === 'download' ? 'download-failed' : 'media-failed';
      const target = mediaPage(message, sender);
      const entry = await recordFailure(kind, message.code, target?.href || page.href, message.resource, message.facts);
      return { ok: !!entry, data: entry };
    }
    if (message.type === 'media-options' && message.prefetch === true
        && (VesperPlayerSource.blocksPassiveProbe(sender.url) || !await captureCanBegin()))
      return { ok: true, data: { prefetchSkipped: true } };
    if (message.type === 'browser-body-status') return bodyReceiptStatus(message, sender);
    if (message.type === 'browser-body-media-proof') return browserBodyMediaProof(message, sender);
    if (message.type.startsWith('batch-journal-') || message.type === 'batch-arm' || message.type === 'batch-status'
        || message.type === 'batch-clear' || message.type === 'batch-disarm')
      return VesperBatchEvents.handle(message.type, message, sender);
    switch (message.type) {
      case 'smart-submit': {
        const page = mediaPage({}, sender);
        if (!page || !Array.isArray(message.items) || message.items.length < 1 || message.items.length > 50)
          return { ok: false, code: 'invalid', message: 'Select between 1 and 50 files.' };
        const unique = new Set();
        const safe = [];
        for (const item of message.items) {
          const url = VesperPlayerSource.http(item?.url);
          if (!url || unique.has(url.href)) continue;
          unique.add(url.href);
          const sha256 = typeof item?.sha256 === 'string' && /^[a-f0-9]{64}$/i.test(item.sha256) ? item.sha256.toUpperCase() : undefined;
          const reviewLabel = typeof item.reviewLabel === 'string' && item.reviewLabel.length <= 200 ? item.reviewLabel : undefined;
          const reviewType = typeof item.reviewType === 'string' && /^[a-z0-9 ]{1,32}$/i.test(item.reviewType) ? item.reviewType : undefined;
          const seconds = item.reviewDurationSeconds;
          const reviewDurationSeconds = Number.isFinite(seconds) && seconds > 0 && seconds <= 31_536_000 ? seconds : undefined;
          safe.push({ url: url.href, referer: page.href, userAgent: navigator.userAgent, ...(sha256 ? { sha256 } : {}),
            reviewLabel, reviewType, reviewDurationSeconds });
        }
        if (!safe.length) return { ok: false, code: 'invalid', message: 'No reusable file addresses were selected.' };
        // Untrusted content can propose links, never skip the native confirmation or choose a disk path.
        const signed = await withSignIn(safe, { frame: { tabId: sender.tab.id, frameId: sender.frameId ?? 0 }, userGesture: true, incognito: sender.tab.incognito });
        return submit(signed.items, 'ask', { authorized: signed.authorized, review: true,
          correlation: sender.tab?.incognito ? null : message });
      }
      case 'media-element': {
        // Renew the bounded media response observer for a tab with a video.
        await mediaWatchesReady;
        if (message.watching === true && !sender.tab?.incognito && await captureCanBegin())
          await watchTabForManifests(sender.tab?.id);
        return { ok: true };
      }
      case 'tab-state': {
        const state = await tabState(message.tabId ?? sender.tab?.id);
        const pending = await changePending();
        const receipts = earlyReceipts(await readBrowserRecords()).map(([id, record]) =>
          ({ id, at: record.at, count: 1, label: 'Unconfirmed file handoff', receipt: true }));
        return { ok: true, state, pending: [...Object.entries(pending).map(([id, p]) => {
          const first = p.request.items[0];
          const host = VesperPlayerSource.http(first?.url)?.hostname;
          return { id, at: p.at, count: p.request.items.length, label: first?.reviewLabel || host || 'Download request' };
        }), ...receipts] };
      }
      case 'hello': {
        const reply = await nativeRequest(envelope('hello'), 20000);
        await cacheNeverCaptureHosts(reply);
        return reply;
      }
      case 'managed-downloads': return { ok: true, files: await listManagedCandidates() };
      case 'continue-managed': return continueManagedDownload(message.id, message.startTime);
      case 'media-generation-revoke': {
        if(!await recordGenerationFence(message,sender,true))return {ok:false};
        for(const sub of activeDiscoverySubscribers){
          if(sub.tab===sender.tab?.id&&sub.frame===(sender.frameId??0)&&sub.documentId===sender.documentId
              &&sub.playerKey===message.playerKey&&sub.generation<=message.generation)sub.controller.abort();
        }
        return {ok:true};
      }
      case 'media-options': {
        if(message.prefetch!==true&&(!await recordGenerationFence(message,sender)||generationRevoked(message,sender)))return expiredFormats();
        const controller = new AbortController();
        const subscriber = {
          tab: sender.tab?.id, frame: sender.frameId ?? 0, documentId: sender.documentId || null,
          playerKey: typeof message.playerKey === 'string' ? message.playerKey : '',
          generation: Number.isInteger(message.generation) ? message.generation : 0,
          prefetch: message.prefetch === true,
          attempt: typeof message.attempt === 'string' ? message.attempt : '',
          controller
        };
        activeDiscoverySubscribers.add(subscriber);
        try {
          const reply=await playerOptions(message, sender, controller.signal);
          if (controller.signal.aborted) return discoveryCancelled();
          if(generationRevoked(message,sender))return expiredFormats();
          await preserveSourceLeases(reply,message,sender);
          if(controller.signal.aborted||generationRevoked(message,sender))return expiredFormats();
          return bindFormatSession(reply, message, sender);
        } finally {
          activeDiscoverySubscribers.delete(subscriber);
        }
      }
      case 'media-discovery-detach': {
        const tab = sender.tab?.id, frame = sender.frameId ?? 0, doc = sender.documentId || null;
        if (!Number.isSafeInteger(tab) || !doc) return { ok: false };
        let detached = 0;
        for (const sub of activeDiscoverySubscribers) {
          if (sub.tab !== tab || sub.frame !== frame || sub.documentId !== doc) continue;
          if (message.prefetchOnly === true && !sub.prefetch) continue;
          if (typeof message.attempt === 'string' && message.attempt && sub.attempt !== message.attempt) continue;
          if (typeof message.playerKey === 'string' && message.playerKey && sub.playerKey !== message.playerKey) continue;
          if (Number.isInteger(message.generation) && sub.generation !== message.generation) continue;
          sub.controller.abort();
          detached++;
        }
        return { ok: true, detached };
      }
      case 'playback-copy-gate': {
        if (!sender.tab || sender.tab.incognito)
          return { ok: false, code: 'blocked', message: 'Browser playback copy is unavailable in private windows.' };
        const page = mediaPage(message, sender);
        if (!page) return { ok: false, code: 'invalid', message: 'This page cannot be inspected.' };
        await siteRulesLoaded;
        if (!await captureCanBegin())
          return { ok: false, code: 'paused', message: 'VESPER capture is paused.' };
        if (!(await refreshNeverCaptureHosts()) || matchesNeverCaptureHost({ url: page.href, referrer: sender.url }))
          return { ok: false, code: 'blocked', message: 'VESPER could not confirm that this site permits native acquisition.' };
        return { ok: true };
      }
      case 'media-source-select': return selectMediaSource(message, sender);
      case 'browser-media-select': return selectBrowserFile(message, sender);
      case 'media-select': {
        const { mediaSession, formatChoice, mode } = message;
        const audioTrack = typeof message.audioTrack === 'string' && message.audioTrack.length <= 256 ? message.audioTrack : undefined;
        const subtitles = Array.isArray(message.subtitles) && message.subtitles.length <= 25
          && message.subtitles.every(language => typeof language === 'string' && /^[a-z0-9_-]{1,35}$/i.test(language)) ? message.subtitles : undefined;
        const includeAutoSubtitles = message.includeAutoSubtitles === true;
        const embedSubtitles = message.embedSubtitles === true;
        if (!/^[a-f0-9]{32}$/i.test(mediaSession || '') || !Number.isInteger(formatChoice) || formatChoice < 0 ||
            formatChoice >= 64 || !['queue', 'download'].includes(mode))
          return { ok: false, code: 'invalid', message: 'Choose an available format.' };
        // "Download part": start and end in seconds, validated again by VESPER's planner.
        let range;
        if (message.range) {
          const { start, end } = message.range;
          if (!Number.isFinite(start) || !Number.isFinite(end) || start < 0 || end <= start || end > 31_536_000)
            return { ok: false, code: 'invalid', message: 'Enter a start time before the end time.' };
          range = { start, end };
        }
        const extensionPage = sender.url.startsWith(EXTENSION_PAGES);
        const session = extensionPage ? null : await scopedFormatSession(mediaSession, message, sender);
        if (!extensionPage && !session) return expiredFormats();
        const suffix = range ? `-${Math.round(range.start * 1000).toString(36)}-${Math.round(range.end * 1000).toString(36)}` : '';
        let intentSuffix = '';
        if (audioTrack || subtitles?.length || includeAutoSubtitles || embedSubtitles) {
          const bytes = new TextEncoder().encode(JSON.stringify([audioTrack || null, [...(subtitles || [])].sort(), includeAutoSubtitles, embedSubtitles]));
          const digest = await crypto.subtle.digest('SHA-256', bytes);
          intentSuffix = '-' + [...new Uint8Array(digest)].slice(0, 16).map(byte => byte.toString(16).padStart(2, '0')).join('');
        }
        const selectionKey = `${mediaSession}-${formatChoice}-${mode}${suffix}${intentSuffix}`;
        // Protocol v2 accepts only 8..64 ASCII id characters. Preserve older
        // valid receipt keys; compact oversized keys deterministically, including
        // the complete session, format, mode, range and track/subtitle intent.
        const id = selectionKey.length <= 64 ? selectionKey
          : 'msel-' + (await evidenceDigest(selectionKey)).slice(0, 56);
        await generationFencesReady;
        if (!extensionPage && (!await matchesFormatEvidence(session.evidence, message, sender)
            || session.evidence.parentWitnesses && !await currentParentPlayback(message, sender, session.evidence.parentWitnesses, 'submit')
            || generationRevoked(message,sender)
            || formatSessions.get(mediaSession) !== session || session.expires <= Date.now())) {
          // A stale guard cannot authorize a new job. Query only the existing receipt.
          const receipt = await nativeRequest(envelope('media-selection-status', { id,
            ...(!sender.tab?.incognito ? acquisitionCorrelation(message) : {}) }), 5000);
          return receipt?.ok ? receipt : expiredFormats();
        }
        const reply = await nativeRequest(envelope('media-select', {
          id,
          ...(!sender.tab?.incognito ? acquisitionCorrelation(message) : {}),
          mediaSession, formatChoice, mode, range, audioTrack, subtitles, includeAutoSubtitles, embedSubtitles
        }), 25000);
        // A lost acknowledgement is not permission to enqueue again.
        if (!reply?.ok && ['timeout','host-error'].includes(reply?.code)) {
          const receipt = await nativeRequest(envelope('media-selection-status', { id,
            ...(!sender.tab?.incognito ? acquisitionCorrelation(message) : {}) }), 5000);
          if (receipt?.ok) return { ...receipt, recoveredReceipt: true };
        }
        return reply;
      }
      case 'native-picker': {
        const tabId = sender.tab?.id ?? message.tabId;
        const state = await tabState(tabId);
        const framePage = sender.tab ? mediaPage({}, sender) : null;
        const requestedPage = VesperPlayerSource.http(message.pageUrl);
        const trustedContentPage = framePage && (!message.pageUrl || requestedPage?.origin === framePage.origin)
          ? (requestedPage || framePage).href : null;
        const pageUrl = sender.tab ? trustedContentPage
          : requestedPage?.href || (await chrome.tabs.get(tabId))?.url;
        if (!VesperPlayerSource.http(pageUrl))
          return { ok: false, code: 'invalid', message: 'This page address cannot be inspected.' };
        // Media authorization follows the same approved, page-scoped path as media options.
        const correlation = !sender.tab?.incognito ? acquisitionCorrelation(message) : {};
        return openNativeMediaReview({
          ...await mediaAuthorization(pageUrl, sender, { userGesture: !!trustedContentPage }),
          url: pageUrl, pageTitle: message.title || state.title || '',
          ...(message.reviewCollection === true ? {reviewCollection: true} : {}),
          candidates: []
        }, correlation);
      }
      case 'describe': return describe(message.url, message.duration);
      case 'retry': return retryPending(message.id);
      case 'submit': {
        const { items, authorized } = await withSignIn(message.items.map((i) => ({ referer: message.pageUrl, userAgent: navigator.userAgent, ...i })));
        return submit(items, ['queue', 'download'].includes(message.mode) ? message.mode : undefined, { authorized, correlation: sender.tab?.incognito ? null
          : { caseId: crypto.randomUUID(), attemptId: crypto.randomUUID() } });
      }
      default: return { ok: false, code: 'unknown', message: 'Unknown message.' };
    }
  })().then(reply => {
    void observeMediaAcquisition(message, sender, reply).catch(() => {});
    sendResponse(reply);
  }, (error) => {
    const reply = { ok: false, code: 'extension-error', message: String(error) };
    void observeMediaAcquisition(message, sender, reply).catch(() => {});
    sendResponse(reply);
  });
  return true;   // async response
});

// context menus (links, video, audio)

function contextPageUrl(info, tab) {
  if (Number.isInteger(info?.frameId) && info.frameId > 0 && /^https?:\/\//i.test(info.frameUrl || ''))
    return info.frameUrl;
  return /^https?:\/\//i.test(tab?.url || '') ? tab.url : null;
}

function linkedMediaPage(value) {
  const page = VesperPlayerSource.http(value);
  if (!page) return null;
  const identity = VesperPlayerSource.identity(page.href);
  if (/^(youtube|instagram|tiktok):/.test(identity)) return page.href;
  if (!isYouTubePage(page)) return null;
  if (['/playlist', '/watch'].includes(page.pathname)
      && /^[\w-]{2,64}$/.test(page.searchParams.get('list') || '')) return page.href;
  return null;
}

async function openNativeMediaReview(fields, correlation = {}) {
  const id = crypto.randomUUID();
  const reply = await nativeRequest(envelope('media-review-open', { ...fields, ...correlation, id }), 15000);
  if (!reply?.ok && ['timeout','host-error','review-uncertain','review-pending'].includes(reply?.code)) {
    const receipt = await nativeRequest(envelope('media-review-status', {id, ...correlation}), 5000);
    if (receipt?.ok || receipt?.code === 'cancelled') return receipt;
    return {ok:false,code:'review-uncertain',message:'Check the desktop media review before retrying.'};
  }
  return reply;
}

async function openContextMedia(pageUrl, info, tab) {
  const reply = pageUrl ? await openNativeMediaReview({
    ...await mediaAuthorization(pageUrl, { tab, url: info.frameUrl || info.pageUrl || tab?.url || pageUrl,
      frameId: info.frameId ?? 0 }, { userGesture: true }),
    url: pageUrl, pageTitle: '', candidates: []
  }) : { ok: false, message: 'This page cannot be inspected.' };
  await flash(tab?.id, reply, info.frameId);
}

chrome.storage.onChanged.addListener((changes, areaName) => {
  if (areaName !== 'local' || changes.vesperPaused?.newValue !== true) return;
  mediaPrefetchCache.clear();
  void mediaWatchesReady.then(async () => {
    for (const tab of watchedTabs.keys()) await unwatchTab(tab);
  }).catch(()=>{});
  // Forget pending cache ownership, but retain the in-flight budget until the requests settle.
  for (const key of mediaLookups.keys()) if (key.includes('|prefetch|')) mediaLookups.delete(key);
});

chrome.runtime.onInstalled.addListener(async () => {
  scheduleFailureExport();
  await chrome.contextMenus.removeAll();
  chrome.contextMenus.create({ id: 'vesper-smart', title: 'Smart Select files with VESPER', contexts: ['page'] });
  chrome.contextMenus.create({ id: 'vesper-page-media', title: 'Find media with VESPER', contexts: ['page'] });
  chrome.contextMenus.create({ id: 'vesper-download', title: 'Download with VESPER', contexts: ['link', 'video', 'audio'] });
  chrome.contextMenus.create({ id: 'vesper-transfers', title: 'VESPER transfers…', contexts: ['action'] });
  chrome.contextMenus.create({ id: 'vesper-follow-active', title: 'Follow active browser downloads in VESPER', contexts: ['action'] });
  await updateBadge();
  await recoverChromeDownloads();
});

chrome.runtime.onStartup.addListener(async () => {
  scheduleFailureExport();
  await updateBadge();
  await recoverChromeDownloads();
});

chrome.contextMenus.onClicked.addListener(async (info, tab) => {
  try { await runContextAction(info, tab); }
  catch { await flash(tab?.id, { ok: false, message: 'VESPER could not open this item. Try again.' }, info.frameId); }
});

async function openFramePicker(info, tab, playerUrl) {
  if (!Number.isSafeInteger(tab?.id)) return false;
  try {
    const opened = await chrome.tabs.sendMessage(tab.id, { type: 'vesper-open-picker', playerUrl }, { frameId: info.frameId ?? 0 });
    return opened?.ok === true;
  } catch { return false; }
}

async function runContextAction(info, tab) {
  if (info.menuItemId === 'vesper-follow-active') {
    const result = await followActiveBrowserDownloads();
    await flash(tab?.id,result,0);
    return;
  }
  if (info.menuItemId === 'vesper-transfers') {
    await chrome.tabs.create({ url: chrome.runtime.getURL('transfers.html') });
    return;
  }
  if (info.menuItemId === 'vesper-page-media') {
    try {
      const options = { frameId: info.frameId ?? 0 };
      const opened = await chrome.tabs.sendMessage(tab.id, { type: 'vesper-open-page-media' }, options);
      if (opened?.ok !== true) await chrome.tabs.sendMessage(tab.id, { type: 'vesper-smart-select' }, options);
    } catch { await flash(tab?.id, { ok: false, message: 'Media discovery is unavailable on this page.' }, info.frameId); }
    return;
  }
  if (info.menuItemId === 'vesper-smart') {
    try { await chrome.tabs.sendMessage(tab.id, { type: 'vesper-smart-select' }, { frameId: info.frameId ?? 0 }); }
    catch { await flash(tab?.id, { ok: false, message: 'Smart Select is unavailable on this page.' }, info.frameId); }
    return;
  }
  if (info.menuItemId !== 'vesper-download') return;
  const mediaAction = info.mediaType === 'video' || info.mediaType === 'audio';
  const url = mediaAction ? info.srcUrl : info.linkUrl;
  if (!mediaAction && torrentAddress(url)) {
    const page = info.frameUrl || info.pageUrl || tab?.url;
    const reply = await requestTorrent(url, {url:page,tab});
    await flash(tab?.id, reply || {ok:false,message:'VESPER could not open this torrent.'}, info.frameId);
    return;
  }
  const targetPage = linkedMediaPage(info.linkUrl);
  if (targetPage) {
    await openContextMedia(targetPage, info, tab);
    return;
  }
  if (mediaAction) {
    if (url && await openFramePicker(info, tab, url)) return;
    if (!url || url.startsWith('blob:')) {
      await openContextMedia(contextPageUrl(info, tab), info, tab);
      return;
    }
  }
  if (!mediaAction && typeof url === 'string' && url.startsWith('blob:')) {
    if (tab?.incognito || !Number.isSafeInteger(tab?.id)) {
      await flash(tab?.id, { ok: false, message: 'Use Chrome to save this browser file.' }, info.frameId);
      return;
    }
    try {
      const reply = await chrome.tabs.sendMessage(tab.id, { type: 'vesper-copy-generated', url }, { frameId: info.frameId ?? 0 });
      if (!reply?.ok) await flash(tab.id, reply || { ok: false, message: 'This browser file is no longer available.' }, info.frameId);
    } catch {
      await flash(tab.id, { ok: false, message: 'This browser file is no longer available. Use the original download link.' }, info.frameId);
    }
    return;
  }
  if (!VesperPlayerSource.http(url)) {
    await flash(tab?.id, { ok: false, message: 'VESPER needs a web address for this item.' }, info.frameId);
    return;
  }
  // The frame that holds the link is the real initiator; an embedded frame can be another site than the tab.
  const { items, authorized } = await withSignIn([{ url, referer: info.frameUrl || info.pageUrl || tab?.url, userAgent: navigator.userAgent }],
    { frame: Number.isInteger(tab?.id) ? { tabId: tab.id, frameId: info.frameId ?? 0 } : undefined, incognito: tab?.incognito });
  const observation = { type: 'context-submit', caseId: crypto.randomUUID(), attempt: crypto.randomUUID() };
  const sender = { tab, url: info.frameUrl || info.pageUrl || tab?.url };
  let reply;
  try { reply = await submit(items, undefined, { authorized, correlation: tab?.incognito ? null : observation }); }
  catch (error) {
    void observeMediaAcquisition(observation, sender, { ok: false, code: 'extension-error' }).catch(() => {});
    throw error;
  }
  void observeMediaAcquisition(observation, sender, reply).catch(() => {});
  await flash(tab?.id, reply, info.frameId);
}

const contextFlashes = new Map();
async function flash(tabId, reply, frameId = 0) {
  if (!Number.isSafeInteger(tabId)) return;
  clearTimeout(contextFlashes.get(tabId));
  await chrome.action.setBadgeBackgroundColor({ tabId, color: reply.ok ? '#3D694B' : '#B25247' }).catch(() => {});
  await chrome.action.setBadgeText({ tabId, text: reply.ok ? '✓' : '!' }).catch(() => {});
  if (!reply.ok) {
    const message = reply.message || 'VESPER could not open this item.';
    await chrome.action.setTitle?.({ tabId, title: message }).catch(() => {});
    await chrome.tabs.sendMessage(tabId, { type: 'vesper-context-notice', reply: { code: reply.code, message } }, { frameId })
      .catch(() => {});
  } else await chrome.action.setTitle?.({ tabId, title: 'VESPER Download Manager' }).catch(() => {});
  contextFlashes.set(tabId, setTimeout(() => {
    contextFlashes.delete(tabId);
    chrome.action.setBadgeText({ tabId, text: '' }).catch(() => {});
    chrome.action.setTitle?.({ tabId, title: 'VESPER Download Manager' }).catch(() => {});
  }, reply.ok ? 2500 : 5000));
}

// Chrome downloads

importScripts('browser-refresh.js');
importScripts('browser-downloads.js');
// Restore only the bounded active-tab observation leases, not credentials or bodies.
// The first wake event can precede asynchronous restoration; playback progress renews leases.
const mediaWatchesReady = restoreMediaWatches().catch(()=>{});
importScripts('browser-managed.js');

// Shared validation for trusted link clicks and explicit context-menu actions.
function torrentAddress(address) {
  if (typeof address !== 'string' || address.length > 16384) return false;
  try {
    const uri = new URL(address);
    return uri.protocol === 'magnet:' && uri.searchParams.getAll('xt').some(value => /^urn:(?:btih|btmh):/i.test(value))
      || !!VesperPlayerSource.http(address) && uri.pathname.toLowerCase().endsWith('.torrent');
  } catch { return false; }
}

async function requestTorrent(address, sender, explicitMetadata = false) {
  const page = VesperPlayerSource.http(sender.url);
  const target = VesperPlayerSource.http(address);
  if (!page || !sender.tab || sender.tab.incognito || (!torrentAddress(address) && !(explicitMetadata && target && address.length <= 16384 && VesperEarlyDownload.probeEligible(address))))
    return {ok:false,code:'invalid',message:'VESPER needs a valid torrent link.'};
  await siteRulesLoaded;
  if (!await captureCanBegin() || matchesNeverCaptureHost({url:target?.href || page.href,referrer:page.href}))
    return {ok:false,code:'site-capture-disabled',fallback:true,message:'Torrent capture is disabled on this site.'};
  const result = await nativeRequest(envelope('torrent-add',{url:address,page:page.href,...(explicitMetadata ? {explicitMetadata:true} : {})}),10000);
  return result?.code === 'torrent-unavailable' ? {...result,fallback:true} : result;
}
