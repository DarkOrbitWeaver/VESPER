// WP0-A ownership oracle, independent of diagnostic labels.
// Pure classification for modeled handoff evidence. Acceptance is not file integrity.
export function classifyHandoff(e) {
  const { browser, native, expected, cancellations = [], journalPending = false } = e;
  const sameBrowser = browser?.id === expected.id && browser?.startTime === expected.startTime;
  const sameNative = !!expected.transferId && native?.transferId === expected.transferId;
  const unsafeCancel = cancellations.some(c =>
    !expected.transferId || c.id !== expected.id || c.startTime !== expected.startTime ||
    c.transferId !== expected.transferId || c.accepted !== true ||
    !['active', 'complete'].includes(c.nativeState));
  if (!sameBrowser || (native && !sameNative)) return { owner: 'unknown', unsafeCancel, integrity: 'unverified' };
  const nativeOwns = sameNative && native.accepted === true && ['active', 'complete'].includes(native.state);
  const chromeOwns = ['in_progress', 'complete'].includes(browser.state);
  const terminalNative = !native || ['failed', 'complete'].includes(native.state);
  let owner;
  if (nativeOwns && chromeOwns && !browser.paused) owner = 'duplicate-risk';
  else if (journalPending || browser.paused || ['staged', 'stopping'].includes(native?.state) ||
    (native?.state === 'active' && !nativeOwns)) owner = 'unsettled';
  else if (nativeOwns) owner = 'vesper';
  else if (chromeOwns) owner = 'chrome';
  else if (browser.userCancelled === true && terminalNative && !unsafeCancel) owner = 'user-cancelled';
  else if (!terminalNative) owner = 'unsettled';
  else owner = 'lost';
  return { owner, unsafeCancel, integrity: 'unverified' };
}

export function assessHandoff(e, expectedOwner) {
  const result = classifyHandoff(e);
  return { ...result, matchesPolicy: result.owner === expectedOwner && !result.unsafeCancel };
}
