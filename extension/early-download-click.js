// Intercept only the default action of a real, ordinary file-link click.
// No global browser UI changes, no synthetic-click trapping, no polling.
(() => {
  'use strict';
  if (chrome.extension?.inIncognitoContext) return;
  let paused = true, pendingUrl = null, intentAt = 0;
  VesperBrowserPreferences.watchPause(state => {
    paused = state.paused;
    if (paused) intentAt = 0;
  });
  const canIntercept = () => !paused && !!chrome.runtime.id;
  // A document worker can synthesize different bytes for the original click.
  // The extension worker's HEAD/GET is not evidence of that representation.
  const canReplayHttp = () => canIntercept() && !navigator.serviceWorker?.controller;
  window.addEventListener('click', event => {
    if (canIntercept() && event.isTrusted && navigator.userActivation?.isActive
        && event.composedPath().some(node => node?.matches?.('button,a,input[type=button],input[type=submit],[role=button]')))
      intentAt = Date.now();
  }, true);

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
    if (!canReplayHttp() || !event.cancelable || !intentAt || Date.now() - intentAt > 15_000
        || typeof event.detail !== 'string' || event.detail.length > 6000) return;
    let proposal;
    try { proposal = JSON.parse(event.detail); } catch { return; }
    if (!proposal || typeof proposal.downloadName !== 'string' || !proposal.downloadName) return;
    const url = VesperEarlyDownload.candidate(proposal.url, location.href, proposal.downloadName);
    if (!url || !VesperEarlyDownload.probeEligible(url)) return;
    if (pendingUrl) {
      if (pendingUrl === url) {
        event.preventDefault();
        intentAt = 0;
      }
      return;
    }
    const original = document.createElement('a');
    original.href = url;
    original.download = proposal.downloadName;
    if (typeof proposal.referrerPolicy === 'string') original.setAttribute('referrerpolicy', proposal.referrerPolicy.slice(0, 64));
    event.preventDefault();
    start(url, original);
  });

  function start(url, original, explicitIntent = false) {
    pendingUrl = url;
    const clickAt = intentAt || Date.now();
    intentAt = 0;
    const update = announce('Checking download…');
    void (async () => {
      try {
        const referrerPolicy = original.getAttribute('referrerpolicy')
          || document.querySelector('meta[name="referrer" i]')?.getAttribute('content') || '';
        const omitReferrer = original.rel?.toLowerCase().split(/\s+/).includes('noreferrer')
          || referrerPolicy.toLowerCase() === 'no-referrer';
        const reply = await chrome.runtime.sendMessage({type:'early-download', url, clickAt,
          downloadName:original.getAttribute('download'), explicitIntent, referrerPolicy:referrerPolicy.slice(0,64),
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
