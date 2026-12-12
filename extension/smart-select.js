// Runs only when explicitly opened from VESPER's context menu. No background page scanning.
(() => {
  'use strict';
  let panel;
  const LINK_SELECTOR = 'a[href],area[href],button[data-url],button[data-href],[data-download-url],[role=button][data-url]';
  const FILE_TYPES = {
    Video: /^(mp4|m4v|webm|mov|mkv|avi|wmv|mpg|mpeg|ogv)$/i,
    Audio: /^(mp3|m4a|aac|flac|wav|ogg|opus|wma|aiff)$/i,
    Archive: /^(zip|7z|rar|tar|gz|bz2|xz|zst|tgz)$/i,
    Document: /^(pdf|txt|rtf|epub|docx?|xlsx?|pptx?|odt|ods|csv)$/i,
    Image: /^(png|jpe?g|webp|avif|gif|svg|bmp|tiff?|ico)$/i,
    Installer: /^(exe|msi|msix|appx|apk|dmg|pkg|deb|rpm)$/i,
    File: /^(json|xml|srt|vtt|torrent|bin|iso|wasm|ps1|patch|diff|cs|csproj|mjs|js|ts)$/i
  };
  const http = value => {
    if (!value) return null;
    try {
      const url = new URL(value, location.href);
      return /^https?:$/.test(url.protocol) && !url.username && !url.password ? url.href : null;
    } catch { return null; }
  };

  function generatedAnchor(element) {
    const value = element.href;
    return element.hasAttribute('download') && globalThis.VesperBrowserBody?.localBlob(value, location.origin)
      ? value : null;
  }

  function fileAddress(element) {
    const raw = element.getAttribute('href')?.trim();
    const href = raw && !raw.startsWith('#') ? http(raw) : null;
    const download = http(element.dataset.downloadUrl);
    if (href && download && href !== download) return null;
    return download || href || http(element.dataset.url) || http(element.dataset.href);
  }

  function fileDetails(element, url, player) {
    const name = element.getAttribute('download') || new URL(url).pathname.split('/').pop() || '';
    const extension = /\.([a-z0-9]{1,8})$/i.exec(name)?.[1];
    const kind = Object.keys(FILE_TYPES).find(type => FILE_TYPES[type].test(extension || ''));
    if (!kind && !player && !element.hasAttribute('download') && !element.dataset.downloadUrl) return null;
    const media = player ? (player.tagName === 'VIDEO' ? 'Video' : 'Audio') : kind;
    const type = extension && kind ? `${extension.toUpperCase()} ${media.toLowerCase()}` : media || 'File';
    const duration = player?.duration;
    return { type, media, duration: Number.isFinite(duration) && duration > 0 && duration <= 31_536_000 ? duration : undefined };
  }

  function durationText(seconds) {
    const total = Math.floor(seconds);
    const hours = Math.floor(total / 3600);
    const minutes = Math.floor(total / 60) % 60;
    const tail = String(total % 60).padStart(2, '0');
    return hours ? `${hours}:${String(minutes).padStart(2, '0')}:${tail}` : `${minutes}:${tail}`;
  }
  function publisherChecksum(element, url) {
    if (typeof element.getClientRects === 'function' && element.getClientRects().length === 0) return null;
    let scope = element.parentElement;
    for (let depth = 0; scope && depth < 3; depth++, scope = scope.parentElement) {
      if (typeof scope.getClientRects === 'function' && scope.getClientRects().length === 0) continue;
      const text = typeof scope.innerText === 'string' ? scope.innerText : '';
      if (!text || text.length > 4096) continue;
      const links = scope.querySelectorAll(LINK_SELECTOR);
      let count = 0, onlyUrl;
      for (const link of links) {
        const target = fileAddress(link);
        if (target) { count++; onlyUrl = target; if (count > 1) break; }
      }
      if (count !== 1 || onlyUrl !== url) continue;
      const matches = [...text.matchAll(/\bsha[\s-]?256(?:sum)?\b(?:\s+checksum)?\s*(?::|=)?\s*([a-f\d]{64})(?![a-f\d])/gi)];
      if (matches.length === 1) return matches[0][1].toUpperCase();
    }
    return null;
  }
  function open() {
    if (panel) return;
    const host = document.createElement('div');
    panel = host;
    const shadow = host.attachShadow({ mode: 'closed' });
    const style = document.createElement('style');
    style.textContent = `:host{all:initial;position:fixed;inset:0;z-index:2147483647;display:grid;place-items:center;background:#0008;font:14px system-ui;color:#203b2b}*{box-sizing:border-box}section{width:min(650px,94vw);max-height:90vh;display:flex;flex-direction:column;background:#faf9f3;border:1px solid #829780;border-radius:10px;padding:20px;gap:12px;box-shadow:0 10px 50px #0005}h2,p{margin:0}input[type=search]{font:inherit;padding:8px;width:100%}ul{margin:0;padding:0;overflow:auto;min-height:70px;max-height:45vh;list-style:none}li{padding:7px 0;border-bottom:1px solid #dde2d5}label{display:flex;gap:9px;align-items:start}span{overflow-wrap:anywhere}small{display:block;color:#556653}footer{display:flex;gap:8px;align-items:center;flex-wrap:wrap}button{font:inherit;padding:8px 13px;cursor:pointer;background:#edf1e5;border:1px solid #829780;border-radius:4px}button:last-child{background:#315a3c;color:white}button:disabled{opacity:.5;cursor:default}:focus-visible{outline:3px solid #678b4d;outline-offset:2px}`;
    const section = document.createElement('section');
    section.setAttribute('role', 'dialog'); section.setAttribute('aria-modal', 'true'); section.setAttribute('aria-label', 'Smart Select files');
    const heading = document.createElement('h2'); heading.textContent = 'Smart Select';
    const filter = document.createElement('input'); filter.type = 'search'; filter.placeholder = 'Filter by name, address or file type'; filter.setAttribute('aria-label', 'Filter files');
    const list = document.createElement('ul');
    const mediaHeading = document.createElement('h3'); mediaHeading.textContent = 'Media on this page';
    mediaHeading.style.cssText = 'font-size:13px;margin:0';
    const mediaList = document.createElement('ul');
    mediaList.style.cssText = 'min-height:0;max-height:23vh';
    const status = document.createElement('p'); status.setAttribute('role', 'status');
    status.style.cssText = 'max-height:8em;overflow:auto;overflow-wrap:anywhere';
    const footer = document.createElement('footer');
    const close = document.createElement('button'); close.textContent = 'Cancel';
    const all = document.createElement('button'); all.textContent = 'Select matches';
    const clear = document.createElement('button'); clear.textContent = 'Clear selection';
    const guided = document.createElement('button'); guided.textContent = 'Guided batch…';
    guided.addEventListener('click', () => { finish(); globalThis.VesperSmartBatch?.open(); });
    const review = document.createElement('button'); review.textContent = 'Review in VESPER';
    const selected = new Map(), settled = new Set(), uncertain = new Set();
    const checks = new Map();
    let observer, hiddenReview = '';
    let candidates = [], mediaCandidates = [], scheduled = false, copying = false, reviewing = false, copyController = null;
    let copyStatus = '', selectionChanged = false;
    const previousFocus = document.activeElement;
    function scheduleCollect() {
      if (scheduled || copying || reviewing) return;
      scheduled = true;
      queueMicrotask(() => { if (panel === host) collect(); });
    }
    function finish() {
      if (panel !== host) return;
      copyController?.abort();
      document.removeEventListener('loadedmetadata', scheduleCollect, true);
      observer?.disconnect(); observer = null;
      host.remove(); panel = null; previousFocus?.focus?.();
    }
    function collect() {
      scheduled = false;
      const found = new Map(), generated = new Map(), ambiguous = new Set();
      const players = new Map();
      for (const player of document.querySelectorAll('video, audio')) {
        const source = player.currentSrc && http(player.currentSrc);
        if (source && player.readyState >= 1) players.set(source, player);
      }
      for (const element of document.querySelectorAll(LINK_SELECTOR)) {
        if (found.size >= 1000) break;
        const blob = generatedAnchor(element);
        if (blob) {
          const filename = element.getAttribute('download') || '';
          if (generated.has(blob) && generated.get(blob) !== filename) ambiguous.add(blob);
          else generated.set(blob, filename);
          if (ambiguous.has(blob)) { found.delete(blob); continue; }
        }
        const url = blob || fileAddress(element);
        if (!url || found.has(url) || url.split('#')[0] === location.href.split('#')[0]) continue;
        const details = fileDetails(element, url, players.get(url));
        if (!details) continue;
        const label = (element.textContent?.trim() || element.getAttribute('aria-label') || element.getAttribute('download') || new URL(url).pathname.split('/').pop() || 'File').trim().replace(/\s+/g, ' ').slice(0, 200);
        const originalName = element.getAttribute('download');
        const sha256 = blob ? null : publisherChecksum(element, url);
        const identity = JSON.stringify([Boolean(blob), originalName, sha256]);
        found.set(url, { url, label, ...details, generated: Boolean(blob), originalName, sha256, identity });
      }
      candidates = [...found.values()];
      mediaCandidates = globalThis.VesperMediaPicker?.candidates() || [];
      for (const [url, identity] of selected) {
        if (found.get(url)?.identity === identity) continue;
        selected.delete(url);
        selectionChanged = true;
      }
      render();
    }
    const matchesFilter = (candidate, query) => `${candidate.label} ${candidate.type} ${candidate.url}`.toLowerCase().includes(query);
    function render(rebuild = true) {
      const query = filter.value.toLowerCase().trim();
      const visible = candidates.filter(candidate => matchesFilter(candidate, query));
      const focused = shadow.activeElement;
      if (rebuild) {
        const media = mediaCandidates.filter(item => `${item.label} ${item.kind}`.toLowerCase().includes(query));
        mediaList.replaceChildren();
        mediaHeading.hidden = mediaList.hidden = media.length === 0;
        for (const candidate of media) {
          const row = document.createElement('li');
          const action = document.createElement('button');
          action.type = 'button';
          action.textContent = `${candidate.kind} · ${candidate.label}${candidate.duration ? ' · ' + durationText(candidate.duration) : ''} · Choose formats`;
          action.style.cssText = 'width:100%;text-align:left;overflow-wrap:anywhere';
          action.disabled = copying || reviewing;
          action.addEventListener('click', () => {
            if (copying || reviewing) return;
            // Do not export source URLs or submit a raw streaming fragment.
            // Close the overlay before opening the same verified player picker.
            finish();
            if (!globalThis.VesperMediaPicker?.open(candidate)) open();
          });
          row.append(action); mediaList.append(row);
        }
      }
      let restoreFocus;
      if (rebuild) {
        restoreFocus = [...checks].find(([, check]) => check === focused)?.[0];
        checks.clear();
        list.replaceChildren();
      }
      for (const candidate of rebuild ? visible : []) {
        const item = document.createElement('li'), label = document.createElement('label');
        const check = document.createElement('input'); check.type = 'checkbox'; check.checked = selected.has(candidate.url);
        check.addEventListener('change', () => {
          if (check.checked) selected.set(candidate.url, candidate.identity);
          else selected.delete(candidate.url);
          selectionChanged = false;
          hiddenReview = '';
          render(false);
        });
        const text = document.createElement('span'); text.textContent = candidate.label;
        const address = document.createElement('small');
        // Signed query strings are never copied into a label or tooltip.
        const url = new URL(candidate.url);
        const duration = candidate.duration !== undefined ? ` · ${durationText(candidate.duration)}`
          : ['Audio', 'Video'].includes(candidate.media) ? ' · Duration unknown' : '';
        address.textContent = candidate.generated
          ? `${candidate.type} · Generated browser file${settled.has(candidate.url) ? ' · Accepted' : uncertain.has(candidate.url) ? ' · Check VESPER' : ''}`
          : `${candidate.type}${duration} · ${url.host}${url.pathname}`;
        text.append(address);
        if (candidate.sha256) { const checksum = document.createElement('small'); checksum.textContent = 'Page SHA-256 available for desktop review'; text.append(checksum); }
        label.append(check, text); item.append(label); list.append(item);
        checks.set(candidate.url, check);
      }
      for (const [url, check] of checks) {
        check.checked = selected.has(url);
        check.disabled = copying || reviewing || settled.has(url) || uncertain.has(url)
          || !check.checked && selected.size >= 50;
      }
      if (restoreFocus) {
        const next = checks.get(restoreFocus);
        (next && !next.disabled ? next : filter).focus({ preventScroll: true });
      }
      const selectedFiles = candidates.filter(item => selected.has(item.url));
      const hidden = selectedFiles.filter(item => !matchesFilter(item, query)).length;
      const blobs = selectedFiles.filter(item => item.generated).length;
      const mixed = blobs > 0 && blobs < selectedFiles.length;
      review.textContent = blobs ? 'Copy with VESPER' : 'Review in VESPER';
      status.textContent = copying || copyStatus ? copyStatus : mixed ? 'Select generated browser files separately from ordinary links.'
        : selectionChanged ? 'Some selected files changed. Review your selection.'
        : candidates.length ? `${selected.size} selected${hidden ? ` · ${hidden} hidden by filter` : ''} · ${visible.length} matches${selected.size >= 45 ? ' · Up to 50 files' : ''}`
        : mediaCandidates.length ? 'Choose a media player above to see available formats.' : 'No direct files or visible media players found on this page.';
      all.disabled = copying || reviewing || visible.length === 0 || selected.size >= 50;
      close.textContent = reviewing ? 'Close' : 'Cancel';
      clear.disabled = copying || reviewing || selected.size === 0;
      guided.disabled = copying;
      filter.disabled = copying;
      review.disabled = copying || reviewing || selectionChanged || selected.size === 0 || mixed;
    }
    filter.addEventListener('input', () => { hiddenReview = ''; render(); });
    clear.addEventListener('click', () => {
      selected.clear(); hiddenReview = ''; selectionChanged = false;
      render(false);
      filter.focus({ preventScroll: true });
    });
    all.addEventListener('click', () => {
      const query = filter.value.toLowerCase().trim();
      for (const candidate of candidates) if (selected.size < 50 && matchesFilter(candidate, query)
          && !settled.has(candidate.url) && !uncertain.has(candidate.url)) selected.set(candidate.url, candidate.identity);
      selectionChanged = false;
      hiddenReview = '';
      render(false);
    });
    close.addEventListener('click', finish);
    async function copyGeneratedFiles(files) {
      if (copying || files.length === 0 || files.some(item => !item.generated)) return;
      copying = true; copyController = new AbortController();
      const signal = copyController.signal;
      let accepted = 0;
      const caseId = globalThis.crypto?.randomUUID?.();
      try {
        for (const item of files) {
          if (signal.aborted || panel !== host) break;
          const link = VesperBrowserBody.generatedLink(document.querySelectorAll('a[download],area[download]'), item.url, location.origin);
          const anchors = [...document.querySelectorAll('a[download],area[download]')]
            .filter(el => el.href === item.url);
          if (!link || !anchors.length || anchors.some(el => (el.getAttribute('download') || '') !== item.originalName)) {
            copyStatus = 'A generated file changed or disappeared. Remaining copies were not started.';
            break;
          }
          copyStatus = `Copying ${accepted + 1} of ${files.length}…`; render();
          let lastUpdate = 0;
          const attempt = globalThis.crypto?.randomUUID?.();
          try {
            const receipt = await VesperBrowserBody.copyBlob({ url: link.url, origin: location.origin, generated: link, signal, correlation: { caseId, attempt },
              onProgress(received, total) {
                const now = Date.now();
                if (now - lastUpdate < 300 && received !== total) return;
                lastUpdate = now;
                copyStatus = `Copying ${accepted + 1} of ${files.length} · ${Math.floor(received * 100 / total)}%`;
                if (panel === host) status.textContent = copyStatus;
              } });
            VesperBrowserBody.noteOutcome(caseId, attempt, 'generated-copy', receipt);
            settled.add(item.url); selected.delete(item.url); accepted++;
          } catch (error) {
            VesperBrowserBody.noteOutcome(caseId, attempt, 'generated-copy', null, error, signal.aborted);
            if (error?.code === 'uncertain-finish') {
              uncertain.add(item.url); selected.delete(item.url);
              copyStatus = `${accepted} accepted · one copy unconfirmed. Check VESPER before retrying.`;
            } else {
              copyStatus = `${accepted} accepted · one file wasn’t accepted. ${error?.message || 'Try the original link.'}`;
            }
            break;
          }
        }
        if (accepted === files.length) copyStatus = `${accepted} browser files accepted by VESPER.`;
      } finally {
        copying = false; copyController = null;
        if (panel === host) collect();
      }
    }
    review.addEventListener('click', async () => {
      if (copying || reviewing) return;
      collect();
      const files = candidates.filter(item => selected.has(item.url));
      if (selectionChanged || !files.length) return;
      if (files.every(item => item.generated)) {
        const query = filter.value.toLowerCase().trim();
        const hidden = files.filter(item => !matchesFilter(item, query));
        const key = JSON.stringify(files.map(item => [item.url, item.identity]));
        if (hidden.length && hiddenReview !== key) {
          hiddenReview = key;
          status.textContent = `Also selected: ${hidden.map(item => item.label).join(', ')}`;
          review.textContent = 'Copy selected files';
          review.focus({ preventScroll: true });
          return;
        }
        hiddenReview = '';
        return copyGeneratedFiles(files);
      }
      if (files.some(item => item.generated)) return;
      reviewing = true;
      render();
      status.textContent = 'Opening review in VESPER…';
      try {
        const reply = await chrome.runtime.sendMessage({ type: 'smart-submit', caseId: globalThis.crypto?.randomUUID?.(),
          attempt: globalThis.crypto?.randomUUID?.(), items: files.map(candidate => ({
          url: candidate.url, reviewLabel: candidate.label, reviewType: candidate.type, reviewDurationSeconds: candidate.duration,
          ...(candidate.sha256 ? { sha256: candidate.sha256 } : {})
        })) });
        if (panel !== host) return;
        if (reply?.ok) { finish(); return; }
        reviewing = false;
        render();
        status.textContent = reply?.message || 'VESPER did not open the review. Try again.';
      } catch {
        if (panel !== host) return;
        reviewing = false;
        render();
        status.textContent = 'The extension connection was closed. Refresh this page and try again.';
      }
    });
    section.addEventListener('keydown', event => {
      if (event.key === 'Escape') { event.stopPropagation(); finish(); }
      if (event.key !== 'Tab') return;
      const focusable = [...section.querySelectorAll('button:not(:disabled),input:not(:disabled)')];
      const index = focusable.indexOf(shadow.activeElement);
      if (event.shiftKey && index <= 0) { event.preventDefault(); focusable.at(-1)?.focus(); }
      else if (!event.shiftKey && index === focusable.length - 1) { event.preventDefault(); focusable[0]?.focus(); }
    });
    footer.append(close, all, clear, guided, review); section.append(heading, filter, mediaHeading, mediaList, list, status, footer); shadow.append(style, section); document.documentElement.append(host);
    document.addEventListener('loadedmetadata', scheduleCollect, true);
    observer = new MutationObserver(scheduleCollect);
    observer.observe(document.body || document.documentElement, { childList: true, subtree: true, attributes: true, attributeFilter: ['href', 'download', 'src', 'data-url', 'data-href', 'data-download-url'] });
    collect(); filter.focus();
  }
  globalThis.VesperSmartSelect = Object.freeze({ open });
  chrome.runtime.onMessage.addListener((message, sender) => {
    if (sender.id === chrome.runtime.id && message?.type === 'vesper-smart-select') open();
  });
})();
