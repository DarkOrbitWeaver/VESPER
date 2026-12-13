// Intercept only the default action of a real, ordinary file-link click.
// No global browser UI changes, no synthetic-click trapping, no polling.
(() => {
  'use strict';
  if (chrome.extension?.inIncognitoContext) return;
  let paused = true, pendingUrl = null, intentAt = 0, intentEvent = null, explicitControl = false;
  let deferredBlockedUntil = 0;
  const clearIntent = () => { intentAt = 0; intentEvent = null; explicitControl = false; };
  VesperBrowserPreferences.watchPause(state => {
    paused = state.paused;
    if (paused) clearIntent();
  });
  const canIntercept = () => !paused && !!chrome.runtime.id;
  // A document worker can synthesize different bytes for the original click.
  // The extension worker's HEAD/GET is not evidence of that representation.
  const canReplayHttp = () => canIntercept() && !navigator.serviceWorker?.controller;
  window.addEventListener('click', event => {
    if (!event.isTrusted) return;
    // Every intervening trusted click consumes the earlier gesture, including
    // clicks that are not download controls. Never inherit a stale intent.
    if (intentAt && explicitControl) deferredBlockedUntil = Math.max(deferredBlockedUntil, intentAt + 15_000);
    clearIntent();
    if (!canIntercept() || !navigator.userActivation?.isActive) return;
    const control = VesperEarlyDownload.controlGesture(event);
    if (!control) return;
    intentAt = Date.now();
    intentEvent = new WeakRef(event);
    explicitControl = control.explicit;
  }, true);
  window.addEventListener('pagehide', () => { clearIntent(); deferredBlockedUntil = 0; });

  function claimTorrent(event) {
    if (canIntercept() && event.isTrusted && !event.defaultPrevented && event.cancelable && event.button === 0
        && !event.ctrlKey && !event.altKey && !event.shiftKey && !event.metaKey) {
      const anchor = event.composedPath().find(node=>node?.tagName==='A');
      const url = anchor?.href || '';
      let torrent = false, explicitMetadata = false;
      try {
        const parsed=new URL(url);
        torrent = parsed.protocol === 'magnet:' && parsed.searchParams.getAll('xt').some(value=>/^urn:(?:btih|btmh):/i.test(value))
          || /^https?:$/.test(parsed.protocol) && parsed.pathname.toLowerCase().endsWith('.torrent');
        if (!torrent && /^https?:$/.test(parsed.protocol) && canReplayHttp()
            && VesperEarlyDownload.probeEligible(url)) {
          const label=(anchor?.getAttribute('aria-label') || anchor?.textContent || '').trim().replace(/\s+/g,' ');
          explicitMetadata=/^(?:download\s+)?(?:\.torrent|torrent file)(?:\s+only)?$/i.test(label)
            || /\.torrent$/i.test(anchor?.getAttribute('download') || '');
          torrent=explicitMetadata;
        }
      } catch {}
      if (torrent && url.length <= 16384 && !anchor?.hasAttribute('onclick') && !anchor?.hasAttribute('ping') && !anchor?.hasAttribute('attributionsrc')
          && (!pendingUrl || pendingUrl === url)) {
        event.preventDefault();
        if (pendingUrl) return true;
        const original = document.createElement('a');
        original.href = url;
        for (const name of ['download','referrerpolicy','rel','target'])
          if (anchor.hasAttribute(name)) original.setAttribute(name,anchor.getAttribute(name));
        pendingUrl=url;
        const update=announce('Opening torrent in VESPER…');
        void chrome.runtime.sendMessage({type:'torrent-add',url,...(explicitMetadata ? {explicitMetadata:true} : {})}).then(reply=>{
          if (reply?.fallback === true) { update('Continuing in Chrome…',true); original.click(); }
          else update(reply?.ok ? 'Choose torrent files in VESPER' : 'VESPER could not open the torrent',true);
        }).catch(()=>update('VESPER could not open the torrent',true)).finally(()=>{pendingUrl=null;});
        return true;
      }
    }
    return false;
  }

  function claimHttp(event, chosen) {
    const {anchor, url, explicitIntent} = chosen;
    if (pendingUrl) {
      if (pendingUrl === url) event.preventDefault();
      return;
    }
    const original = document.createElement('a');
    original.href = url;
    for (const name of ['download', 'referrerpolicy', 'rel', 'target'])
      if (anchor.hasAttribute(name)) original.setAttribute(name, anchor.getAttribute(name));
    event.preventDefault();
    start(url, original, explicitIntent);
  }

  window.addEventListener('click', event => {
    if (claimTorrent(event)) return;
    if (!canReplayHttp() || document.querySelector('base[target]')) return;
    const chosen = VesperEarlyDownload.clickCandidate(event, location.href);
    if (chosen && VesperEarlyDownload.probeEligible(chosen.url) && VesperEarlyDownload.strongDefaultClick(chosen, location.href))
      claimHttp(event, chosen);
  }, true);

  window.addEventListener('click', event => {
    if (claimTorrent(event)) return;
    if (!canReplayHttp() || document.querySelector('base[target]')) return;
    const chosen = VesperEarlyDownload.clickCandidate(event, location.href);
    if (chosen && VesperEarlyDownload.probeEligible(chosen.url)) claimHttp(event, chosen);
  });

  document.addEventListener('vesper-early-download-request', event => {
    // Page-authored events are only proposals. Independently verify a recent,
    // one-shot trusted gesture and a supported download link.
    if (!canReplayHttp() || document.querySelector('base[target]') || !event.cancelable || !intentAt || Date.now() - intentAt > 15_000
        || typeof event.detail !== 'string' || event.detail.length > 6000) return;
    let proposal;
    try { proposal = JSON.parse(event.detail); } catch { return; }
    if (!proposal || !(proposal.downloadName === null || typeof proposal.downloadName === 'string')) return;
    const unnamed = proposal.downloadName === '';
    const navigation = proposal.downloadName === null;
    // A detached synthetic anchor without a download attribute is not
    // independently download intent. Only a positively labelled control
    // whose original trusted event is still dispatching may propose it.
    const synchronous = (intentEvent?.deref()?.eventPhase || 0) > 0;
    if (navigation && !(synchronous && explicitControl)) return;
    // Without the original dispatch, a positive, uncontested control is the
    // minimum evidence. Two unresolved gestures cannot identify which file
    // a delayed synthetic click belongs to, even if both labels say Download.
    if (!synchronous && (!explicitControl || Date.now() <= deferredBlockedUntil)) return;
    const url = VesperEarlyDownload.candidate(proposal.url, location.href, proposal.downloadName, navigation);
    if ((unnamed || navigation) && (!url || new URL(url).origin !== location.origin)) return;
    if (!url || !VesperEarlyDownload.probeEligible(url)) return;
    if (pendingUrl) {
      if (pendingUrl === url) {
        event.preventDefault();
        clearIntent();
      }
      return;
    }
    const original = document.createElement('a');
    original.href = url;
    if (!navigation) original.download = proposal.downloadName;
    if (typeof proposal.referrerPolicy === 'string') original.setAttribute('referrerpolicy', proposal.referrerPolicy.slice(0, 64));
    event.preventDefault();
    start(url, original, navigation, navigation);
  });

  function start(url, original, explicitIntent = false, requireAttachment = false) {
    pendingUrl = url;
    const clickAt = intentAt || Date.now();
    clearIntent();
    const update = announce('Checking download…');
    void (async () => {
      try {
        const referrerPolicy = original.getAttribute('referrerpolicy')
          || document.querySelector('meta[name="referrer" i]')?.getAttribute('content') || '';
        const omitReferrer = original.rel?.toLowerCase().split(/\s+/).includes('noreferrer')
          || referrerPolicy.toLowerCase() === 'no-referrer';
        const reply = await chrome.runtime.sendMessage({type:'early-download', url, clickAt,
          downloadName:original.getAttribute('download'), explicitIntent, referrerPolicy:referrerPolicy.slice(0,64),
          ...(requireAttachment ? { requireAttachment: true } : {}),
          ...(omitReferrer ? { omitReferrer: true } : {})});
        if (reply?.ok) {
          update(reply.browserOwned ? 'Downloading in Chrome'
            : reply.pending ? 'Download already being checked'
            : reply.state === 'complete' ? 'Download completed in VESPER' : 'Sent to VESPER', true);
          return;
        }
        if (reply?.fallback === true) {
          update('Continuing in Chrome…', true);
          original.click();
          return;
        }
        // A lost reply may mean native accepted. Never silently start a second copy.
        update(reply?.message || 'VESPER could not confirm this download. Check VESPER before retrying.', true);
      } catch {
        update('VESPER could not confirm this download. Check VESPER before retrying.', true);
      } finally { pendingUrl = null; }
    })();
  }
  function announce(message) {
    const node = document.createElement('div');
    node.setAttribute('role','status');
    node.textContent = message;
    node.style.cssText='all:initial;position:fixed;top:16px;right:16px;z-index:2147483647;pointer-events:none;max-width:320px;padding:12px;background:#202b23;color:white;border:1px solid #536c57;border-radius:8px;font:13px/1.4 Segoe UI,sans-serif';
    try { document.documentElement.append(node); } catch {}
    return (text, done = false) => {
      node.textContent = text;
      if (done) setTimeout(() => node.remove(),5000);
    };
  }
})();
