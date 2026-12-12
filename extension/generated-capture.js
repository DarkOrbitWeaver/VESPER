// Automatic generated-file receiver must be ready before document_idle.
 // The isolated world owns transfer authority; page proposals are untrusted.
 (() => {
  'use strict';
  if (globalThis.VesperGeneratedCapture || chrome.extension?.inIncognitoContext) return;
  const lifetime = new AbortController(), { signal } = lifetime;
  let extensionPaused = true, preferencesReady = false, pendingPolicyMiss = null, generatedCopy = null, generatedIntentAt = 0;
  let integration = null, pendingNotice = null;
  let unwatch = null;
  function alive() {
    if (signal.aborted) return false;
    try { return Boolean(chrome.runtime.id); } catch { return false; }
  }
  function uiBusy() { return Boolean(integration?.busy()); }
  function publishNotice(message, persistent) {
    if (integration) integration.notice(message, persistent);
    else pendingNotice = { message, persistent, at: Date.now() };
  }
  function send(message) {
    try { return alive() ? chrome.runtime.sendMessage(message).catch(() => null) : Promise.resolve(null); }
    catch { return Promise.resolve(null); }
  }
  const noteBrowserCopy = (caseId, attempt, stage, receipt, error) =>
    VesperBrowserBody.noteOutcome(caseId, attempt, stage, receipt, error, false, send);
  // The MAIN-world hook owns the short-lived object URL; only this isolated
  // script can start an automatic native copy. Never block the browser before
  // preferences are loaded or on a page with no current user activation.
  // Independently witness a real same-document gesture for delayed exports.
  // A page-authored event cannot mint or extend this one-shot intent.
  window.addEventListener('click', event => {
    if (!extensionPaused && event.isTrusted && navigator.userActivation?.isActive
        && event.composedPath().some(node => node instanceof Element && node.matches('button,a,input[type=button],input[type=submit],[role=button]')))
      generatedIntentAt = Date.now();
  }, { capture: true, signal });
  let lastGeneratedDeclineAt = 0;
  const validDiagnosticMime = value => typeof value === 'string' && /^[a-z0-9!#$&^_.+-]{1,48}\/[a-z0-9!#$&^_.+-]{1,48}$/i.test(value) ? value.toLowerCase() : undefined;
  function noteGeneratedFallback(code, reason, mime, bytes) {
    const now = Date.now();
    if (now - lastGeneratedDeclineAt < 1000) return;
    lastGeneratedDeclineAt = now;
    void send({ type: 'diagnostic-failure', category: 'generated-fallback', code,
      facts: { stage: 'generated-copy', reason, ...(validDiagnosticMime(mime) ? { mime: validDiagnosticMime(mime) } : {}),
        ...(Number.isSafeInteger(bytes) && bytes >= 0 ? { bytes } : {}) } });
  }
  function onGeneratedExit(event) {
    if (!alive() || !preferencesReady || extensionPaused || chrome.extension?.inIncognitoContext
        || (!globalThis.navigator?.userActivation?.isActive
          && !(generatedIntentAt > 0 && Date.now() - generatedIntentAt <= 15_000))
        || typeof event.detail !== 'string' || event.detail.length > 512) return;
    let exit;
    try { exit = JSON.parse(event.detail); } catch { return; }
    if (!['generated-name', 'generated-size', 'generated-url'].includes(exit?.code)) return;
    noteGeneratedFallback(exit.code, 'witness-rejected', exit.mime, exit.size);
  }
  function onGeneratedDownload(event) {
    // No passive diagnostics while paused, private, or without a trusted
    // gesture. Treat MAIN-world proposals as untrusted, not authorization.
    if (!alive() || chrome.extension?.inIncognitoContext
        || (!globalThis.navigator?.userActivation?.isActive
          && !(generatedIntentAt > 0 && Date.now() - generatedIntentAt <= 15_000)) || !event.cancelable
        || typeof event.detail !== 'string' || event.detail.length > 6000) return;
    let proposal;
    try { proposal = JSON.parse(event.detail); } catch { return; }
    if (!preferencesReady) {
      pendingPolicyMiss = { mime: validDiagnosticMime(proposal?.mime), bytes: Number.isSafeInteger(proposal?.size) ? proposal.size : undefined };
      return;
    }
    if (extensionPaused) return;
    const link = VesperBrowserBody.automaticGeneratedFile(proposal, location.origin);
    if (generatedCopy || uiBusy() || !link) {
      // Bounded diagnostic only; do not claim, cancel, or start a copy.
      // No filename, object identifier, payload, or arbitrary page-supplied MIME.
      const code = generatedCopy || uiBusy() ? 'generated-busy' : VesperBrowserBody.generatedFileRejection(proposal, location.origin);
      noteGeneratedFallback(code, 'browser-fallback', proposal?.mime, proposal?.size);
      return;
    }
    const controller = new AbortController();
    const copy = { controller, caseId: globalThis.crypto?.randomUUID?.(), attempt: globalThis.crypto?.randomUUID?.() };
    generatedCopy = copy;
    generatedIntentAt = 0;
    event.preventDefault();
    const notify = (message, persistent = false) => {
      try { if (!signal.aborted) publishNotice(message, persistent); } catch { /* UI is not transfer authority. */ }
    };
    let last = 0;
    notify('Opening browser file…', true);
    void (async () => {
      let outcome = 'failed';
      try {
        const receipt = await VesperBrowserBody.copyBlob({ url: link.url, origin: location.origin,
          generated: link, signal: controller.signal, correlation: copy,
          onProgress(received, total) {
            const now = Date.now();
            if (received !== 0 && received !== total && now - last < 1000) return;
            last = now;
            notify(received === total ? 'Checking and accepting browser file…'
              : 'Copying browser file · ' + Math.floor(received * 100 / total) + '%', true);
          } });
        noteBrowserCopy(copy.caseId, copy.attempt, 'generated-copy', receipt);
        outcome = 'accepted';
        notify('Browser file accepted by VESPER.');
      } catch (error) {
        noteBrowserCopy(copy.caseId, copy.attempt, 'generated-copy', null, error);
        if (!controller.signal.aborted)
          void send({ type: 'diagnostic-failure', category: 'download', code: error?.code || 'generated-copy-failed',
            resource: link.url, facts: { stage: 'generated-copy', caseId: copy.caseId, attempt: copy.attempt, native: error?.name, status: error?.status, total: link.expectedLength } });
        if (error?.code === 'uncertain-finish') {
          outcome = 'uncertain';
          notify('Browser file outcome is uncertain. Check VESPER before retrying.');
        } else if (!signal.aborted) {
          // No native publication was attempted. Retry the retained immutable
          // object URL once through Chrome; do not recapture this alias.
          try {
            notify('Continuing in Chrome…');
            const anchor = document.createElement('a');
            anchor.href = link.url;
            anchor.download = link.fileName;
            anchor.click();
          } catch { notify('Browser file could not be saved. Try the original download again.'); }
        }
      } finally {
        if (generatedCopy === copy) generatedCopy = null;
        document.dispatchEvent(new CustomEvent('vesper-generated-download-result', {
          detail: JSON.stringify({ url: link.url, outcome })
        }));
      }
    })();
  }
  document.addEventListener('vesper-generated-download-request', onGeneratedDownload, { signal });
  document.addEventListener('vesper-generated-download-exit', onGeneratedExit, { signal });

  unwatch = VesperBrowserPreferences.watchPause(({paused}) => {
    preferencesReady = true;
    extensionPaused = paused;
    if (paused) {
      generatedIntentAt = 0;
      pendingPolicyMiss = null;
      return;
    }
    if (pendingPolicyMiss) {
      const miss = pendingPolicyMiss;
      pendingPolicyMiss = null;
      noteGeneratedFallback('generated-policy-pending', 'preferences-pending', miss.mime, miss.bytes);
    }
  });
  window.addEventListener('pagehide', event => {
    generatedCopy?.controller.abort();
    generatedIntentAt = 0;
    pendingNotice = null;
    if (!event.persisted) {
      lifetime.abort();
      try { unwatch?.(); } catch {}
      integration = null;
    }
  }, {signal});
  globalThis.VesperGeneratedCapture = Object.freeze({
    active: () => Boolean(generatedCopy),
    abort: () => generatedCopy?.controller.abort(),
    bind(value) {
      integration = value;
      if (pendingNotice && Date.now() - pendingNotice.at < 5000) {
        try { publishNotice(pendingNotice.message, pendingNotice.persistent); } catch {}
      }
      pendingNotice = null;
      return () => { if (integration === value) integration = null; };
    }
  });
})();
