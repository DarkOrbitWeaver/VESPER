// Arm the existing tab-scoped observer before the picker loads at document_idle.
// This is a hint, not player identity or permission to download anything.
(() => {
  'use strict';
  if (chrome.extension?.inIncognitoContext) return;
  let retentionEnabled = false;
  const sendRetentionPolicy = () => document.dispatchEvent(new CustomEvent('vesper-retention-policy', {detail:retentionEnabled}));
  document.addEventListener('vesper-retention-policy-request', sendRetentionPolicy);
  VesperBrowserPreferences.watchPause(({paused, ready}) => {
    retentionEnabled = ready && !paused;
    sendRetentionPolicy();
  });
  let nextHintAt = 0;
  document.addEventListener('loadstart', event => {
    if (!retentionEnabled || !event.isTrusted || !(event.target instanceof HTMLMediaElement)) return;
    const now = performance.now();
    if (now < nextHintAt) return;
    nextHintAt = now + 60000;
    try {
      chrome.runtime.sendMessage({type:'media-element', watching:true}).catch(() => {});
    } catch { /* extension reload or invalidated context */ }
  }, true);
})();
