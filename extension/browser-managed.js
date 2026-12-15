'use strict';

// Only transfers explicitly added by the user are watched. Old automatic entries are not reused.
const MANAGED_DOWNLOADS_KEY = 'vesperExplicitManagedDownloads';
const MAX_MANAGED_DOWNLOADS = 128;

let managedWrites = Promise.resolve();
let managedRefresh;
let managedRefreshAgain = false;
let managedPort;
let managedWatchPending = false;
let managedWatchHasFiles = false;
let managedProfile;
let managedWatchEntries = new Map();

function managedHosts(item) {
  const hosts = new Set();
  for (const address of [item.referrer, item.url, item.finalUrl]) {
    try {
      const source = new URL(address);
      const origin = new URL(source.origin);
      if (/^https?:$/.test(origin.protocol)) {
        const host = normalizeRuleHost(origin.hostname);
        if (host) hosts.add(host);
      }
    } catch { /* Local downloads can lack a website. */ }
  }
  return [...hosts];
}

function managedCandidate(item) {
  const notMalicious = !['content', 'url', 'unwanted'].includes(item?.danger);
  const safeState = item?.state === 'complete' ? isSafe(item) : notMalicious;
  return safeState && !item?.incognito && !startedByVesper(item) && Number.isSafeInteger(item?.id)
    && Number.isFinite(Date.parse(item?.startTime))
    && /^(https?:|blob:|data:)/i.test(item?.finalUrl || item?.url || '')
    && managedHosts(item).length > 0;
}

function managesChromeDownloads() {
  return typeof chrome.runtime.connectNative === 'function';
}

async function managedItems() {
  await managedWrites;
  const { [MANAGED_DOWNLOADS_KEY]: items = [] } = await chrome.storage.local.get(MANAGED_DOWNLOADS_KEY);
  return items;
}

function updateManagedItems(update) {
  const job = managedWrites.then(async () => {
    const { [MANAGED_DOWNLOADS_KEY]: items = [] } = await chrome.storage.local.get(MANAGED_DOWNLOADS_KEY);
    const next = update(items);
    if (next !== items) await chrome.storage.local.set({ [MANAGED_DOWNLOADS_KEY]: next });
  });
  managedWrites = job.catch(() => {});
  return job;
}

function managedProfileId() {
  managedProfile ??= (async () => {
    const { vesperManagedProfile } = await chrome.storage.local.get('vesperManagedProfile');
    if (/^[a-z0-9-]{8,36}$/i.test(vesperManagedProfile || '')) return vesperManagedProfile;
    const id = crypto.randomUUID();
    await chrome.storage.local.set({ vesperManagedProfile: id });
    return id;
  })().catch(error => { managedProfile = null; throw error; });
  return managedProfile;
}

const managedId = (item, profile) => `c-${profile}-${item.id.toString(36)}-${Date.parse(item.startTime).toString(36)}`;

function managedProgress(item, profile) {
  return {
    id: managedId(item, profile), name: (chromeFileName(item) || 'Chrome download').slice(0, 255),
    start: Date.parse(item.startTime), received: byteCount(item.bytesReceived) ?? 0,
    length: [item.fileSize, item.totalBytes].find(value => Number.isSafeInteger(value) && value > 0),
    paused: item.paused === true || item.state === 'interrupted', canResume: item.canResume === true,
    hosts: managedHosts(item)
  };
}

async function rememberManaged(item, correlation) {
  let added = false;
  await updateManagedItems(items => {
    const prior = items.find(row => row.id === item.id && sameDownload(row, item));
    if (prior) return items;
    const retained = items.filter(row => row.id !== item.id);
    // Never evict a live consent fence just to fit a new enrollment.
    if (retained.length >= MAX_MANAGED_DOWNLOADS) return items;
    added = true;
    return [...retained, { id: item.id, startTime: item.startTime,
      ...acquisitionCorrelation(correlation) }];
  });
  return added;
}

async function forgetManaged(entries) {
  if (entries.length)
    await updateManagedItems(items => items.filter(item => !entries.some(entry => entry.id === item.id && sameDownload(entry, item))));
}

const managedContinuable = item => item?.state === 'in_progress'
  || item?.state === 'interrupted' && item.canResume === true && !['USER_CANCELED','USER_SHUTDOWN'].includes(item.error);

async function listManagedCandidates() {
  if (!managesChromeDownloads()) return [];
  const [active, interrupted, enrolled, records] = await Promise.all([
    chrome.downloads.search({ state: 'in_progress', orderBy: ['-startTime'], limit: 32 }),
    chrome.downloads.search({ state: 'interrupted', orderBy: ['-startTime'], limit: 32 }),
    managedItems(), readBrowserRecords(), siteRulesLoaded
  ]);
  const items = [...new Map([...active,...interrupted].map(item=>[item.id,item])).values()];
  return items.filter(item => managedCandidate(item) && managedContinuable(item)
      && !enrolled.some(entry => entry.id === item.id && sameDownload(item, entry)) && !nativeOwnsManagedItem(item, records)
      && !matchesNeverCaptureHost(item))
    .map(item => ({ id: item.id, startTime: item.startTime, name: chromeFileName(item) || 'Chrome download' }));
}

function nativeOwnsManagedItem(item, records) {
  const record = records[item.id];
  return browserOperations.has(item.id) || sameDownload(item, record || {})
    && ['attempted', 'parking', 'parked', 'releasing', 'done', 'late-staging', 'late-parking', 'late-accepting', 'late-cancelling'].includes(record.stage);
}

async function continueManagedDownload(id, startTime) {
  const unavailable = () => ({ ok: false, message: 'This download is no longer available to add. Check Chrome’s Downloads page.' });
  if (!managesChromeDownloads() || !Number.isSafeInteger(id) || browserOperations.has(id)) return unavailable();
  // Reserve synchronously before looking at storage or Chrome. The automatic
  // handoff and recovery use the same item reservation.
  const reservation = {};
  browserOperations.set(id, reservation);
  let enrolled = false;
  try {
    await siteRulesLoaded;
    const [item, entries, records] = await Promise.all([getChromeDownload(id), managedItems(), readBrowserRecords()]);
    if (!managedCandidate(item) || !managedContinuable(item) || item.startTime !== startTime
        || matchesNeverCaptureHost(item) || sameDownload(item, records[id] || {})
        || entries.some(entry => entry.id === id && sameDownload(item, entry))) return unavailable();
    const profile = await managedProfileId();
    const prior = await logChromeMiss(item, captureGeneration, false).catch(() => null);
    const correlation = { caseId: diagnosticCaseId(prior?.caseId) || crypto.randomUUID(), attemptId: crypto.randomUUID() };
    const live = await getChromeDownload(id);
    if (!sameDownload(live, item) || !managedCandidate(live) || !managedContinuable(live)
        || matchesNeverCaptureHost(live)) return unavailable();
    // Durable explicit consent is the ownership fence even if connect's reply
    // is lost or the service worker restarts. A watch can reconcile the same
    // stable managed identity; it never creates a native file transfer.
    enrolled = await rememberManaged(live, correlation);
    if (!enrolled) return unavailable();
    const reply = await nativeRequest(envelope('browser-managed', {
      operation: 'connect', explicit: true, profile, files: [managedProgress(live, profile)], ...acquisitionCorrelation(correlation)
    }), 15000);
    if (reply?.code === 'site-capture-disabled' || reply?.data?.blocked?.includes(managedId(live, profile))) {
      await forgetManaged([live]);
      enrolled = false;
      return { ok: false, message: 'This site is set to keep downloads in Chrome.' };
    }
    if (!reply?.ok) return { ok: false, message: 'Chrome is still downloading this file. VESPER will reconcile the requested tracking when connected.' };
    return { ok: true, message: 'You can follow this browser download in VESPER without losing its progress.' };
  } finally {
    if (browserOperations.get(id) === reservation) {
      browserOperations.delete(id);
      drainLateWake();
    }
    if (enrolled) void refreshManagedDownloads();
  }
}

// An explicit toolbar action, not a second browser download manager.
async function followActiveBrowserDownloads() {
  const candidates = await listManagedCandidates();
  if (!candidates.length) return {ok:false,message:'No available browser downloads to follow.'};
  let followed=0;
  for (const item of candidates.slice(0,32)) {
    const result=await continueManagedDownload(item.id,item.startTime);
    if(result?.ok)followed++;
  }
  return {ok:followed>0,message:followed
    ? (followed===1?'Browser download added to VESPER.':followed+' browser downloads added to VESPER.')
    : 'No browser downloads could be added. Your existing transfers were left in Chrome.'};
}

function refreshManagedDownloads() {
  if (!managesChromeDownloads()) return Promise.resolve();
  if (managedRefresh) {
    managedRefreshAgain = true;
    return managedRefresh;
  }
  // An enrollment can arrive while the old snapshot is being read. Preserve
  // one trailing refresh instead of dropping the event (including empty snapshots).
  managedRefresh = (async () => {
    do {
      managedRefreshAgain = false;
      await refreshManaged().catch(() => {});
    } while (managedRefreshAgain);
  })().finally(() => { managedRefresh = null; });
  return managedRefresh;
}

// Only explicit desktop controls may act on Chrome-owned downloads. Match the
// watched item and its start time again so an old command cannot affect a new file.
async function applyManagedCommands(commands, watched, profile) {
  if (!Array.isArray(commands) || !commands.length) return;
  const [enrolled, records] = await Promise.all([managedItems(), readBrowserRecords(), siteRulesLoaded]);
  for (const command of commands.slice(0, 32)) {
    const entry = watched.get(command?.id);
    if (!entry || !['pause', 'resume', 'cancel'].includes(command.action)
        || !enrolled.some(row => row.id === entry.id && sameDownload(row, entry))) continue;
    try {
      const item = await getChromeDownload(entry.id);
      if (!sameDownload(item, entry) || managedId(item, profile) !== command.id || !isSafe(item)
          || !managedCandidate(item) || nativeOwnsManagedItem(item, records) || matchesNeverCaptureHost(item)) continue;
      if (command.action === 'pause' && item.state === 'in_progress' && !item.paused)
        await chrome.downloads.pause(item.id);
      else if (command.action === 'resume' && (item.paused || item.state === 'interrupted') && item.canResume)
        await chrome.downloads.resume(item.id);
      else if (command.action === 'cancel' && (item.state === 'in_progress' || item.state === 'interrupted' && item.canResume))
        await chrome.downloads.cancel(item.id);
      else continue;
      void recordAcquisitionEvent('managed-chrome-command', item.referrer, item.url, {
        caseId: entry.caseId, attempt: entry.attemptId, stage:'chrome-managed', browserId:item.id, reason:command.action
      }).catch(() => {});
    } catch { /* Chrome may have completed or changed the item before the command. */ }
  }
}

async function refreshManaged() {
  const [entries, records] = await Promise.all([managedItems(), readBrowserRecords()]);
  if (!entries.length) {
    const port = managedPort;
    managedPort = null;
    managedWatchPending = false;
    if (port) port.disconnect();
    return;
  }

  const profile = await managedProfileId();
  const files = [];
  const forget = [];
  for (const entry of entries) {
    const item = await getChromeDownload(entry.id);
    if (!item || !sameDownload(item, entry) || ['USER_CANCELED', 'USER_SHUTDOWN'].includes(item.error)) {
      forget.push(entry);
      continue;
    }
    const record = records[item.id];
    if (record?.stage === 'done' && sameDownload(item, record)) { forget.push(entry); continue; }
    if (nativeOwnsManagedItem(item, records) || !managedCandidate(item)) continue;
    if (item.state === 'in_progress' || item.state === 'interrupted' && item.canResume === true) {
      if (files.length < 32) files.push(managedProgress(item, profile));
    } else if (item.state === 'complete') {
      const correlation = acquisitionCorrelation(entry);
      if (correlation.caseId && await captureCanBegin() && !matchesNeverCaptureHost(item))
        await recordAcquisitionEvent('managed-chrome-completed', item.referrer, item.url, {
          caseId: correlation.caseId, attempt: correlation.attemptId, stage: 'chrome-managed', browserId: item.id, state: item.state });
      forget.push(entry);
    }
  }
  await forgetManaged(forget);
  if (!files.length && !managedPort) return;
  if (!managedPort) {
    const port = chrome.runtime.connectNative(HOST);
    managedPort = port;
    port.onMessage.addListener(reply => {
      if (managedPort !== port) return;
      const watched = managedWatchEntries;
      if (!reply?.ok) {
        managedWatchPending = false;
        managedPort = null;
        port.disconnect();
        if (reply?.code === 'app-unavailable') void armBrowserRecovery().catch(() => {});
        return;
      }
      if (!managedWatchHasFiles) {
        managedWatchPending = false;
        managedPort = null;
        port.disconnect();
        return;
      }
      const blocked = reply.data?.blocked || [];
      void (async () => {
        try {
          await forgetManaged([...watched.entries()].filter(([id]) => blocked.includes(id)).map(([, entry]) => entry));
          await applyManagedCommands(reply.data?.commands, watched, profile);
        } finally {
          if (managedPort === port) {
            managedWatchPending = false;
            void refreshManagedDownloads();
          }
        }
      })().catch(() => {});
    });
    port.onDisconnect.addListener(() => {
      const error = chrome.runtime.lastError;
      if (managedPort !== port) return;
      managedPort = null;
      managedWatchPending = false;
      if (!/not found|forbidden/i.test(error?.message || ''))
        void armBrowserRecovery().catch(() => {});
    });
  }
  if (managedWatchPending) return;
  managedWatchPending = true;
  managedWatchHasFiles = files.length > 0;
  const ids = new Set(files.map(file => file.id));
  managedWatchEntries = new Map(entries.map(entry => [managedId(entry, profile), entry]).filter(([id]) => ids.has(id)));
  managedPort.postMessage(envelope('browser-managed', { operation: 'watch', explicit: true, profile, files }));
}
