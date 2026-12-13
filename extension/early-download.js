// High-confidence download intent, shared by the isolated click listener and worker.
(() => {
  'use strict';
  const file = /\.(?:zip|7z|rar|tar|gz|xz|bz2|zst|tgz|msi|exe|msix|msixbundle|appx|apk|appimage|pkg|iso|dmg|deb|rpm|bin|whl|patch|diff)$/i;
  const archivePath = /(?:^|\/)(?:zip|tar\.gz|tarball|archive)(?:\/|$)/i;
  const downloadLabel = /^(?:download(?:\s+(?:file|archive|attachment|document|report|video|audio|pdf|zip|now|installer|setup|exe|msi|apk|csv|iso|dmg|7z|rar))?|télécharger(?:\s+le\s+fichier)?|descargar(?:\s+archivo)?|تنزيل(?:\s+الملف)?|تحميل(?:\s+الملف)?)$/iu;
  const queryKeys = new Set(['id','file','filename','name','format','download','version','arch','platform','lang',
    'ref','tag','branch','commit','sha','rev','release','path']);
  const signedKey = /^(?:x-amz-(?:algorithm|credential|date|expires|signedheaders|signature|security-token)|x-goog-(?:algorithm|credential|date|expires|signedheaders|signature)|response-content-(?:disposition|type)|sv|sp|st|se|sr|spr|sig|rscd)$/i;

  function signedDownload(url) {
    const keys = [...url.searchParams.keys()];
    // Microsoft software delivery signs GET URLs with t/P1/P2/P3/P4.
    // Keep the query untouched and scope this ticket format to the delivery host.
    if (url.origin === 'https://software.download.prss.microsoft.com'
        && url.pathname.startsWith('/dbazure/') && concreteFile(url.href)
        && keys.length === 5 && ['t','P1','P2','P3','P4'].every(key => url.searchParams.get(key))
        && /^\d+$/.test(url.searchParams.get('P1')) && /^\d+$/.test(url.searchParams.get('P2'))
        && /^\d+$/.test(url.searchParams.get('P3'))) return true;
    const signed = ['X-Amz-Signature', 'X-Goog-Signature', 'sig'].some(key => url.searchParams.has(key));
    return url.protocol === 'https:' && signed && keys.every(key => queryKeys.has(key.toLowerCase()) || signedKey.test(key));
  }

  function explicitName(url, page, name) {
    return url.origin === page.origin && typeof name === 'string' && name.length <= 255
      && !/[<>:"/\\|?*\x00-\x1f\x7f\u202a-\u202e\u2066-\u2069]|[. ]$/.test(name) ? name : null;
  }
  function candidate(address, page, downloadName, explicitIntent = false) {
    try {
      const url = new URL(address), origin = new URL(page);
      if (!['http:', 'https:'].includes(url.protocol) || !['http:', 'https:'].includes(origin.protocol)
          || url.username || url.password || url.hash || url.href === origin.href
          || (url.protocol !== 'https:' && url.origin !== origin.origin)) return null;
      let name = '';
      try { name = decodeURIComponent(url.pathname.split('/').at(-1)); } catch { return null; }
      const explicit = explicitName(url, origin, downloadName);

      if (explicit !== null) return url.href;
      // An explicit download label is independent of the server's route naming.
      // The worker still requires a verified attachment before taking ownership.
      if (explicitIntent === true) return url.href;
      return (file.test(name) || archivePath.test(url.pathname)) && !/[\\/\x00-\x1f\x7f]/.test(name) ? url.href : null;
    } catch { return null; }
  }
  // Intent is independent of replay safety. Unknown query tickets keep
  // the original browser request instead of receiving a speculative probe.
  function probeEligible(address) {
    try {
      const url = new URL(address);
      return !url.search || [...url.searchParams.keys()].every(key => queryKeys.has(key.toLowerCase())) || signedDownload(url);
    } catch { return false; }
  }
  function concreteFile(url) {
    try {
      const name = decodeURIComponent(new URL(url).pathname.split('/').at(-1));
      return file.test(name) && !/[\\/\x00-\x1f\x7f]/.test(name);
    } catch { return false; }
  }
  function referrer(page, target, policy) {
    try {
      const from = new URL(page), to = new URL(target);
      if (!['https:', 'http:'].includes(from.protocol) || from.username || from.password
          || from.protocol === 'https:' && to.protocol !== 'https:') return undefined;
      const rule = String(policy || '').trim().toLowerCase();
      if (rule === 'no-referrer' || rule === 'same-origin' && from.origin !== to.origin) return undefined;
      // Do not disclose a private document path or query to an unrelated CDN.
      if (from.origin !== to.origin || rule === 'origin' || rule === 'strict-origin') return from.origin + '/';
      from.hash = '';
      return from.href;
    } catch { return undefined; }
  }
  function controlLabel(control) {
    const refs = (control.getAttribute('aria-labelledby') || '').trim().split(/\s+/).filter(Boolean).slice(0, 8);
    const referenced = refs.map(id => control.ownerDocument?.getElementById(id)?.textContent || '').join(' ').trim();
    return (referenced || control.getAttribute('aria-label') || control.textContent
      || control.value || control.getAttribute('title') || '').trim().replace(/\s+/g, ' ');
  }
  function explicitDownloadLabel(label) {
    return label.length <= 120 && (downloadLabel.test(label)
      || /^download\s+(?:[\w .()+-]+)\.(?:zip|7z|rar|tar\.gz|exe|msi|apk|pdf|csv|iso|dmg|deb|rpm|bin)$/i.test(label)
      || /^(?:get|save|export)\s+(?:file|archive|attachment|document|report|installer|pdf|csv|zip)$/i.test(label));
  }
  function controlGesture(event) {
    if (!event.isTrusted || event.button !== 0 || event.ctrlKey || event.altKey || event.shiftKey || event.metaKey) return null;
    const control = event.composedPath().find(node => node?.matches?.('button,a,input[type=button],input[type=submit],[role=button],[role=link]'));
    if (!control || control.disabled || control.getAttribute('aria-disabled') === 'true') return null;
    return { explicit: explicitDownloadLabel(controlLabel(control)) };
  }
  function clickCandidate(event, page) {
    if (!event.isTrusted || event.defaultPrevented || !event.cancelable || event.button !== 0
        || event.ctrlKey || event.altKey || event.shiftKey || event.metaKey) return null;
    const anchor = event.composedPath().find(node => node?.tagName === 'A');
    if (!anchor || anchor.hasAttribute('ping') || anchor.hasAttribute('onclick')
        || anchor.hasAttribute('attributionsrc')) return null;
    const explicitIntent = explicitDownloadLabel(controlLabel(anchor));
    const url = candidate(anchor.href, page, anchor.getAttribute('download'), explicitIntent);
    return url && { anchor, url, explicitIntent };
  }
  // Claim only well-defined default actions before bubbling listeners run.
  function strongDefaultClick(chosen, page) {
    try {
      const url = new URL(chosen.url), source = new URL(page);
      if (url.origin === source.origin && chosen.anchor.hasAttribute('download')) return true;
      return source.origin === 'https://github.com' && !url.search && !url.hash
        && (url.origin === source.origin && (/^\/[\w.-]+\/[\w.-]+\/archive\/.+\.(?:zip|tar\.gz)$/.test(url.pathname)
          || /^\/[\w.-]+\/[\w.-]+\/releases\/download\/[^/]+\/[^/]+$/.test(url.pathname) && concreteFile(url.href))
          || url.origin === 'https://codeload.github.com' && /^\/[\w.-]+\/[\w.-]+\/(?:zip|tar\.gz)\/.+$/.test(url.pathname));
    } catch { return false; }
  }
  globalThis.VesperEarlyDownload = Object.freeze({candidate, clickCandidate, strongDefaultClick, explicitName, signedDownload, concreteFile, referrer, probeEligible, controlGesture});
})();
