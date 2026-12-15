'use strict';

// A single explicit desktop-issued refresh. Storage is extension-private and
// session-only; the page never receives the ticket.
const REFRESH_KEY = 'vesperBrowserRefresh';
const refreshTicket = value => typeof value === 'string' && /^[0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12}$/i.test(value);
let refreshWrites = Promise.resolve();
async function readRefresh() {
  const { [REFRESH_KEY]: value } = await chrome.storage.session.get(REFRESH_KEY);
  return value && refreshTicket(value.ticket) && Number.isSafeInteger(value.tabId)
    && value.expires > Date.now() ? value : null;
}
function writeRefresh(action) {
  const pending = refreshWrites.then(action);
  refreshWrites = pending.catch(()=>{});
  return pending;
}
async function refreshNative(ticket, operation) {
  return nativeRequest(envelope('browser-refresh',{refreshSession:ticket,operation}),3000);
}
async function closeRefresh(scope, cancel = false) {
  await writeRefresh(async()=>{
    const { [REFRESH_KEY]: current } = await chrome.storage.session.get(REFRESH_KEY);
    if (current?.ticket !== scope.ticket) return;
    await chrome.storage.session.remove(REFRESH_KEY);
    if (cancel) await refreshNative(scope.ticket,'cancel').catch(()=>{});
  });
}
async function claimBrowserRefresh(message,sender) {
  const ticket = message.ticket;
  if (!refreshTicket(ticket) || sender.tab?.incognito || !Number.isSafeInteger(sender.tab?.id)
      || sender.url !== chrome.runtime.getURL('refresh.html')+'#'+ticket) return {ok:false};
  const result = await refreshNative(ticket,'claim');
  const page = VesperPlayerSource.http(result?.data?.page || '');
  if (!result?.ok || result.data.state !== 'waiting' || !page) return {ok:false};
  const scope = {ticket,tabId:sender.tab.id,page:page.href,expires:Date.now()+5*60_000};
  await writeRefresh(()=>chrome.storage.session.set({[REFRESH_KEY]:scope}));
  try { await chrome.tabs.update(scope.tabId,{url:scope.page}); }
  catch { await closeRefresh(scope,true); return {ok:false}; }
  return {ok:true};
}
async function refreshScopeFor(tabId,page) {
  const scope = await readRefresh();
  return scope && scope.tabId === tabId && scope.page === VesperPlayerSource.http(page || '')?.href ? scope : null;
}
async function refreshPageStatus(sender) {
  if (sender.tab?.incognito || sender.frameId !== 0 || !Number.isSafeInteger(sender.tab?.id)) return {active:false};
  const scope = await refreshScopeFor(sender.tab.id,sender.url);
  if (!scope) return {active:false};
  const result = await refreshNative(scope.ticket,'status').catch(()=>null);
  if (result?.ok && result.data?.state === 'waiting') return {active:true};
  await closeRefresh(scope);
  return {active:false};
}
async function refreshForDownload(item,candidate,originalPage) {
  const facts = recentDownloadFact(responseFacts,candidate.url);
  if (!facts || facts.ambiguous || !Number.isSafeInteger(facts.tabId) || !originalPage) return null;
  const scope = await refreshScopeFor(facts.tabId,originalPage);
  if (!scope) return null;
  const tab = await chrome.tabs.get(scope.tabId).catch(()=>null);
  if (!tab || tab.incognito || VesperPlayerSource.http(tab.url || '')?.href !== scope.page) return null;
  return scope.ticket;
}
chrome.tabs.onRemoved.addListener(tabId=>{
  void readRefresh().then(scope=>{if(scope?.tabId===tabId)return closeRefresh(scope,true);}).catch(()=>{});
});
