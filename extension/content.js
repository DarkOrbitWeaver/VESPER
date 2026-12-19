// Observe the current player and prepare formats without starting a download.
(() => {
  'use strict';
  if (window.__vesperContent) return;          // never inject twice
  window.__vesperContent = true;

  const lifetime = new AbortController();
  const { signal } = lifetime;
  const MIN_WIDTH = 220, MIN_HEIGHT = 120, FLY_SIZE = 44, FULLSCREEN_IDLE = 2300, ENDED_PLAYER_TTL = 10 * 60_000;
  const PREVIEW_EXIT_GRACE = 900, PREVIEW_MAX_LATCH = 2200;
  const LINKED_PREVIEW_EXIT_GRACE = 600, LINKED_PREVIEW_MAX_LATCH = 1200;
  const PLAYER_LAYOUT_GRACE = 180;
  let video = null;            // the player the butterfly is attached to
  let host = null, root = null, button = null, panel = null, receipt = null;
  let frame = 0, listening = false, pointer = null, pointerTarget = null, panelRequest = 0, unwatchTheme = null;
  let perch = null, companion = null, receiptTimer = 0, retryTimer = 0, previewExitTimer = 0;
  let previewRemovedAt = 0, previewPointerDistance = Infinity, panelMotion = null, fullscreenTimer = 0, endedPlayerTimer = 0;
  let layoutLostAt = null, layoutGraceTimer = 0;
  let fullscreenPlayer = false;
  let manualPlayer = null; // A deliberate drag overrides automatic largest-player selection.
  let drag = null, movedPerch = null, suppressDragClick = false, suppressDragClickTimer = 0, pointerMovedAt = 0;
  let lastPointerPosition = null;
  let contextNotice = null, contextNoticeTimer = 0;
  let activePreview = null;
  let endedPlayer = null;
  const pageAddress = () => location.href.split('#', 1)[0];
  const feedPage = VesperPlayerSource.isSocialFeedSite(pageAddress())
    || /(?:^|\.)(?:x|twitter)\.com$/i.test(location.hostname || '');
  let pageUrl = pageAddress(), mediaChangedAt = 0, panelMedia = null;
  let motionMode = 'animate', unwatchMotion = null;
  let extensionPaused = true, unwatchPause = null, contextPicker = false;
  let smartAudioEnabled = false, audioGesture = null, audioPreferenceChanged = false;
  let audioPerchHost = null, audioPerchRoot = null;
  const audioPerches = new Map();
  let smartLinkedAudioControls = new WeakMap();
  let prefetchTimer = 0, prefetchTarget = null;
  let hiddenButterflyHosts;
  let retainedPickerDraft = null;
  const chosenSources = new WeakMap();
  let activeBrowserCopy = null;
  let generatedCopy = null;
  let unbindGeneratedCapture = null;
  let placementTimer = 0, lastPlacementFailure = 0, navigationSettleTimer = 0;
  const placementRecoveryAt = new WeakMap();
  const still = () => motionMode === 'still';
  let embeddedParentPerch = false, refreshEmbedded = null;
  const ownHost = (location.hostname || new URL(location.href).hostname || '').toLowerCase();
  const nestedFrame = window.top != null && window.top !== window;
  let butterflySiteHost = nestedFrame ? null : ownHost;
  let siteScopeRequest = 0;
  const butterflyHidden = () => embeddedParentPerch || extensionPaused || !hiddenButterflyHosts
    || !butterflySiteHost || hiddenButterflyHosts.has(butterflySiteHost);
  function refreshButterflySiteScope() {
    if (!nestedFrame || !alive()) return;
    const request = ++siteScopeRequest;
    void chrome.runtime.sendMessage({type:'butterfly-site-scope'}).catch(()=>null).then(reply=>{
      if (!alive() || request !== siteScopeRequest) return;
      const next = reply?.ok && typeof reply.host === 'string' && reply.host ? reply.host : null;
      if (next === butterflySiteHost) return;
      butterflySiteHost = next;
      refreshPlayers();
      refreshEmbedded?.();
    });
  }
  function setHiddenButterflyHosts(hosts) {
    hiddenButterflyHosts = new Set(Array.isArray(hosts)
      ? hosts.filter(host => typeof host === 'string').map(host => host.toLowerCase()) : []);
    watchLayoutAgain = true;
    refreshPlayers();
    refreshEmbedded?.();
  }
  function onExtensionPreferencesChanged(changes, areaName) {
    if (areaName === 'local' && changes.vesperHiddenButterflyHosts)
      setHiddenButterflyHosts(changes.vesperHiddenButterflyHosts.newValue);
    if (areaName === 'local' && changes.vesperSmartAudio) {
      audioPreferenceChanged = true;
      setSmartAudio(changes.vesperSmartAudio.newValue);
    }
  }
  chrome.storage?.onChanged?.addListener?.(onExtensionPreferencesChanged);
  const protectedVideos = new WeakSet();
  const playback = new WeakMap();
  const mediaLedger = VesperIntelligence.createMediaLedger();
  const playerEvidenceKeys = new WeakMap();
  let playerInteraction = null;
  const audioControls = new WeakMap();
  let smartAudioAnchors = new WeakMap();
  let intentCertain = true;
  let evidenceSerial = 0, resourceObserver = null;
  function viewportCenterDistance(rect) {
    const width = globalThis.innerWidth || 1, height = globalThis.innerHeight || 1;
    const dx = (rect.left + rect.right) / 2 - width / 2, dy = (rect.top + rect.bottom) / 2 - height / 2;
    return Math.min(1, Math.hypot(dx, dy) / Math.hypot(width / 2, height / 2));
  }
  // Structural advertisement context: ad-slot tokens on the element or its nearest containers, or an
  // ad-skip control inside the same container. A weak negative feature; never a reason to act.
  const AD_TOKEN = /^(?:ad|ads|advert|adverts|advertisement|adslot|adunit|sponsor|sponsored|promoted|preroll|midroll|postroll|ima)$/;
  function advertisementContext(el) {
    let node = el;
    for (let depth = 0; node && node.nodeType === 1 && depth < 5; depth++, node = node.parentElement) {
      const text = [node.id, typeof node.className === 'string' ? node.className : '', node.getAttribute?.('aria-label') || '',
        node.getAttribute?.('aria-roledescription') || ''].join(' ').slice(0, 400);
      const tokens = text.replace(/([a-z])([A-Z])/g, '$1 $2').toLowerCase().split(/[^a-z0-9]+/);
      if (tokens.some(token => AD_TOKEN.test(token))) return true;
      if (node.dataset && Object.keys(node.dataset).slice(0, 24).some(name => /^(?:ad|ads|adSlot|adUnit|sponsored)$/.test(name))) return true;
    }
    return false;
  }
  function evidenceKey(el) {
    if (!playerEvidenceKeys.has(el)) playerEvidenceKeys.set(el, 'player-' + ++evidenceSerial);
    return playerEvidenceKeys.get(el);
  }
  const prefetchedPlayers = new WeakMap();
  const prefetchRetried = new WeakMap();
  let activePrefetchCount = 0;
  let generation = 0;
  function detachDiscovery(criteria) {
    if (!alive()) return;
    void send({ type: 'media-discovery-detach', ...criteria });
  }
  const observed = new Set();
  const nearby = new Set();
  const discoveryNodes = new Set();
  let discoveryObserver = null, discoveryFrame = 0, discoveryWalker = null, refreshAfterDiscovery = false, prunePlayers = false;
  let discoveryTrail = null, discoveryResumes = 0;
  let scrolled = false, scrollSettleTimer = 0;
  const discoveryOptions = { childList: true, subtree: true, attributes: true,
    attributeFilter: ['src', 'href', 'controls', 'poster', 'id', 'data-permalink', 'data-video-id', 'data-item-id', 'data-aweme-id', 'data-vesper-shadow-host'] };
  const observedRoots = new WeakSet();
  const intersecting = new WeakMap();
  const resize = new ResizeObserver(schedule);
  let layoutChanged = false;
  const layout = typeof MutationObserver === 'function' ? new MutationObserver(() => {
    layoutChanged = true;
    schedule();
  }) : null;
  let watchLayoutAgain = true;
  const visibility = new IntersectionObserver((entries) => {
    if (!alive()) return;
    for (const entry of entries) {
      if (!entry.target.isConnected) {
        visibility.unobserve(entry.target);
        observed.delete(entry.target);
        nearby.delete(entry.target);
      } else {
        // The player may already be visible by the time a queued off-screen entry arrives.
        const inView = entry.isIntersecting || Boolean(visiblePlayer(entry.target));
        intersecting.set(entry.target, inView);
        if (inView) {
          nearby.add(entry.target);
          consider(entry.target);
        } else nearby.delete(entry.target);
      }
    }
    watchLayoutAgain = true;
    schedule();
  }, { rootMargin: '160px', threshold: 0 });

  function retire() {
    if (signal.aborted) return;
    lifetime.abort();
    clearTimeout(placementTimer);
    clearTimeout(scrollSettleTimer);
    clearTimeout(navigationSettleTimer);
    activeBrowserCopy?.controller.abort();
    generatedCopy?.controller.abort();
    globalThis.VesperGeneratedCapture?.abort();
    unbindGeneratedCapture?.();
    visibility.disconnect();
    layout?.disconnect();
    discoveryObserver?.disconnect();
    if (discoveryFrame) cancelAnimationFrame(discoveryFrame);
    discoveryFrame = 0;
    discoveryNodes.clear();
    discoveryWalker = null;
    discoveryTrail = null;
    resourceObserver?.disconnect();
    resourceObserver = null;
    observed.clear();
    nearby.clear();
    unwatchMotion?.();
    retainedPickerDraft = null;
    // An extension reload can invalidate storage before page listeners are removed.
    try { unwatchPause?.(); } catch {}
    try { chrome.storage.onChanged.removeListener(onExtensionPreferencesChanged); } catch {}
    clearTimeout(contextNoticeTimer);
    clearTimeout(endedPlayerTimer);
    contextNotice?.remove();
    clearAudioPerches();
    detach();
    delete window.__vesperContent;
  }

  function alive() {
    if (signal.aborted) return false;
    if (VesperTheme.available()) return true;
    // Reloading the extension can leave page listeners behind until the tab reloads.
    retire();
    return false;
  }

  async function send(message) {
    if (!alive()) return null;
    try { return await chrome.runtime.sendMessage(message); }
    catch (error) {
      if (VesperTheme.contextGone(error)) { retire(); return null; }
      return { ok: false, code: 'extension-error' };
    }
  }

  function syncPage() {
    if (!alive()) return;
    const current = pageAddress();
    if (current === pageUrl) return;
    const changed = VesperPlayerSource.identity(current) !== VesperPlayerSource.identity(pageUrl);
    pageUrl = current;
    if (!changed) return;
    retainedPickerDraft = null;
    mediaChangedAt = Date.now();
    endedPlayer = null;
    clearTimeout(endedPlayerTimer);
    manualPlayer = null;
    movedPerch = null;
    activePreview = null;
    playerInteraction = null;
    pointerTarget = null;
    if(panelMedia&&!panelMedia.preview)revokePickerGeneration(panelMedia.player,playback.get(panelMedia.player));
    if (panelMedia || receiptTimer) closePanel();
    if (video && !video.isConnected) losePlayer();
  }
  window.navigation?.addEventListener('currententrychange', refreshNavigation, { signal });
  window.addEventListener('popstate', refreshNavigation, { signal });

  function playerSource(player) {
    return player.srcObject ? '' : player.currentSrc || player.src || '';
  }

  function hasOtherPlayer(player) {
    for (const other of nearby) {
      if (other !== player && visiblePlayer(other) && !advertisementContext(other)) return true;
    }
    return false;
  }

  function isMutedLoop(player, source) {
    if (!player.defaultMuted || !player.autoplay || !player.loop || player.controls) return false;
    const selected = VesperPlayerSource.http(source)?.href;
    return !!selected && (VesperPlayerSource.http(player.src)?.href === selected
      || [...player.querySelectorAll(':scope > source[src]')].some(child => VesperPlayerSource.http(child.src)?.href === selected));
  }

  // Read only the structural-reset marker for object-backed playback. The page
  // can never gain authority from this marker; a change only invalidates old work.
  function playerMediaEpoch(player) {
    if (!player || player.mediaKeys || workerMediaSource(player)
        || !(player.srcObject || /^blob:https?:/i.test(playerSource(player)))) return null;
    const attribute = 'data-vesper-media-epoch';
    try {
      player.removeAttribute(attribute);
      player.dispatchEvent(new Event('vesper-media-epoch-request', { bubbles: true, composed: true }));
      const value = player.getAttribute(attribute);
      return typeof value === 'string' && /^\d{1,16}$/.test(value) && Number.isSafeInteger(Number(value)) ? Number(value) : null;
    } catch { return null; } finally { try { player.removeAttribute(attribute); } catch {} }
  }

  // Revalidate live identity before acting on a cached picker. Media events
  // and mutation observers may not yet have observed a recycled feed card.
  function pickerPlayerState(player) {
    return {
      identity: VesperPlayerSource.identity(pageForPlayer(player)),
      current: playerSource(player),
      srcObject: player.srcObject || null,
      mediaEpoch: playerMediaEpoch(player),
      assigned: player.src || '',
      alternatives: [...player.querySelectorAll(':scope > source[src]')].slice(0, 12).map(el => el.src)
    };
  }

  function workerMediaSource(player) {
    return player?.srcObject?.constructor?.name === 'MediaSourceHandle';
  }

  // Service workers can replace an ordinary resource with synthetic/cache bytes.
  // A replayed HTTP request cannot establish identity with that playback.
  function serviceWorkerPlayback(player) {
    try {
      if (globalThis.navigator?.serviceWorker?.controller) return true;
      const http = VesperPlayerSource.http(playerSource(player));
      return !!http && performance.getEntriesByName(http.href, 'resource').some(entry => entry.workerStart > 0);
    } catch { return false; }
  }

  function matchesWorkerDeclaration(media) {
    if (!media.workerConfirmation) return true;
    inspectPlayerWitnessAttributes(media.player);
    return workerMediaSource(media.player)
      && (VesperPlayerSource.http(media.player.getAttribute('data-vesper-player-manifest'))?.href || '') === media.workerManifest;
  }

  function matchesPickerPlayer(media) {
    const { player, playerState: before } = media;
    if (!player?.isConnected || !before || player.mediaKeys || protectedVideos.has(player)) return false;
    const now = pickerPlayerState(player);
    return before.identity === now.identity && before.current === now.current
      && before.srcObject === now.srcObject && (before.mediaEpoch ?? null) === now.mediaEpoch
      && before.assigned === now.assigned
      && before.alternatives.length === now.alternatives.length
      && before.alternatives.every((src, i) => src === now.alternatives[i])
      && matchesWorkerDeclaration(media);
  }

  function revokePickerGeneration(player,binding) {
    if(!binding?.generation||binding.fenceRevoked)return;
    binding.fenceRevoked=true;
    void send({type:'media-generation-revoke',playerKey:evidenceKey(player),generation:binding.generation});
  }

  function isCurrentRequest(request) {
    if (!alive() || request !== panelRequest || !panelMedia) return false;
    const pageMatches = panelMedia.documentIdentity === VesperPlayerSource.identity(pageAddress());
    const previewMatches = !activePreview || activePreview.key === panelMedia.targetKey;
    const binding = panelMedia.player && playback.get(panelMedia.player);
    const sourceMatches = !panelMedia.generation || binding?.generation === panelMedia.generation;
    if (panelMedia.awaitingBinding) {
      if (!pageMatches || !sameRecoveryTarget(panelMedia, panelMedia.player,
          playerSource(panelMedia.player), pageForPlayer(panelMedia.player))) closePanel();
      return false;
    }
    const pickerMatches=panelMedia.preview?false:sourceMatches&&matchesPickerPlayer(panelMedia);
    if (pageMatches && previewMatches && (panelMedia.preview
      ? watchPreviewCurrent(panelMedia.preview, true) && watchPreviewInView(panelMedia.preview)
        && !panelMedia.player.mediaKeys && !protectedVideos.has(panelMedia.player)
      : pickerMatches)) return true;
    if(!panelMedia.preview&&binding?.generation===panelMedia.generation&&(!pageMatches||!pickerMatches))
      revokePickerGeneration(panelMedia.player,binding);
    retainedPickerDraft = null;
    closePanel();
    return false;
  }

  // noticing media

  function nativeAudioPlayer(el) {
    return el?.tagName === 'AUDIO' && el.controls === true;
  }

  function setSmartAudio(value) {
    const enabled = value === true;
    if (smartAudioEnabled === enabled) return;
    smartAudioEnabled = enabled;
    if (!enabled) {
      audioGesture = null;
      smartAudioAnchors = new WeakMap();
      smartLinkedAudioControls = new WeakMap();
      clearAudioPerches();
      if (video?.tagName === 'AUDIO' && !playerAnchor(video)) losePlayer();
    } else if (document.documentElement) {
      discoveryNodes.add(document.documentElement);
      scheduleDiscovery();
    }
    refreshPlayers();
  }

  // A custom control supplies geometry, never download authority.
  function smartAudioAnchor(el) {
    if (!smartAudioEnabled || !el?.isConnected) return null;
    const binding = smartAudioAnchors.get(el);
    return binding?.control.isConnected && binding.page === pageAddress()
      && binding.src === playerSource(el) && !el.mediaKeys && !protectedVideos.has(el)
      ? binding.control : null;
  }

  function admitSmartAudio(el) {
    if (!smartAudioEnabled || butterflyHidden() || document.hidden || el.tagName !== 'AUDIO'
        || !el.isConnected || el.paused || el.ended || el.muted || el.volume === 0
        || el.readyState < 2 || !Number.isFinite(el.duration) || el.duration < 8
        || !playerSource(el) || el.mediaKeys || protectedVideos.has(el) || advertisementContext(el)
        || nativeAudioPlayer(el)) return false;
    if (smartAudioAnchor(el)) return true;
    const gesture = audioGesture;
    if (!gesture || gesture.page !== pageAddress() || Date.now() - gesture.at > 5000
        || !gesture.control.isConnected || advertisementContext(gesture.control)
        || !renderedPlayerBox(gesture.control)
        || !clippedPlayerRect(gesture.control.getBoundingClientRect(), 20, 20)) return false;
    for (const other of document.querySelectorAll('audio')) {
      if (other !== el && !other.paused && !other.ended && !other.muted && other.volume !== 0
          && other.readyState >= 2) return false;
    }
    const src = playerSource(el);
    if (gesture.player && (gesture.player !== el || gesture.src !== src)) return false;
    gesture.player = el;
    gesture.src = src;
    smartAudioAnchors.set(el, { control: gesture.control, src, page: gesture.page });
    return true;
  }

  function playerAnchor(el) {
    if (el?.tagName !== 'AUDIO' || nativeAudioPlayer(el)) return el;
    const control = audioControls.get(el);
    if (control?.isConnected && controlledPlayer(control) === el) return control;
    const linked = smartAudioEnabled && smartLinkedAudioControls.get(el);
    return linked?.isConnected && controlledPlayer(linked) === el ? linked : smartAudioAnchor(el);
  }

  function controlledPlayer(control) {
    const controls = control.getAttribute('aria-controls')?.trim();
    if (controls) {
      const target = document.getElementById(controls);
      return target instanceof HTMLMediaElement ? target : null;
    }
    const label = control.getAttribute('aria-label') || control.getAttribute('title') || control.textContent || '';
    if (!/^(?:play|pause|resume|stop)(?:\s|$)/i.test(label.trim().slice(0, 80))) return null;
    for (let parent = control.parentElement, depth = 0; parent && parent !== document.body && depth < 4;
        parent = parent.parentElement, depth++) {
      const media = parent.querySelectorAll('video,audio');
      if (media.length) return media.length === 1 ? media[0] : null;
    }
    return null;
  }

  function renderedPlayerBox(el) {
    // Unlike getBoundingClientRect, this detects opacity and content visibility
    // inherited through containers (including virtualized feed cards).
    if (typeof el.checkVisibility === 'function')
      return el.checkVisibility({ checkOpacity: true, checkVisibilityCSS: true, contentVisibilityAuto: true });
    const style = getComputedStyle(el);
    if (style.visibility === 'hidden' || style.visibility === 'collapse' || style.opacity === '0') return false;
    return !hiddenPlayerContainer(el);
  }

  function hiddenPlayerContainer(el) {
    for (let parent = el.parentElement; parent; parent = parent.parentElement) {
      const style = getComputedStyle(parent);
      if (style.opacity === '0' || style.display === 'none' || style.contentVisibility === 'hidden') return true;
    }
    return false;
  }

  // Some feeds present a composited surface while the underlying, active
  // video is transparent. Its own visible card can establish presentation,
  // not acquisition authority. Never admit an offscreen/preloaded player.
  function visiblePlaybackSurface(el, box, rect) {
    if (!feedPage || el.tagName !== 'VIDEO' || el.readyState < 2 || el.ended
        || !(el.videoWidth > 0 && el.videoHeight > 0)
        || (el.paused && !(el.currentTime > 0))) return false;
    const style = getComputedStyle(el);
    if (style.opacity !== '0' || style.visibility !== 'visible' || style.display === 'none'
        || style.contentVisibility === 'hidden' || hiddenPlayerContainer(el)) return false;
    // Overlay controls can be siblings of a deeply wrapped video. A single
    // center hit can also land on an unrelated floating control. Require
    // several samples inside the same closely fitting, rendered surface.
    const width = rect.right - rect.left, height = rect.bottom - rect.top;
    const hits = [[.5,.5],[.2,.2],[.8,.2],[.2,.8],[.8,.8]].map(([x,y]) =>
      document.elementFromPoint(rect.left + width*x, rect.top + height*y));
    const area = width * height;
    for (let parent = el.parentElement, depth = 0; parent && parent !== document.body
        && parent !== document.documentElement && depth < 12; parent = parent.parentElement, depth++) {
      if (hits.filter(hit=>hit && parent.contains(hit)).length < 3 || !renderedPlayerBox(parent)) continue;
      const p = parent.getBoundingClientRect();
      // Portrait video can be composited in a full-width feed stage with
      // controls and captions beside it. Vertical fit and sampled overlap
      // still exclude the feed shell, unrelated overlays and offscreen cards.
      if (p.width < box.width * 0.8 || p.width > Math.max(box.width * 1.5, innerWidth + 2)
          || p.height < box.height * 0.8 || p.height > box.height * 1.5) continue;
      const overlap = Math.max(0, Math.min(p.right, rect.right) - Math.max(p.left, rect.left))
        * Math.max(0, Math.min(p.bottom, rect.bottom) - Math.max(p.top, rect.top));
      if (overlap >= area * 0.9) return true;
    }
    return false;
  }

  function visiblePlayer(el, minWidth = MIN_WIDTH, minHeight = MIN_HEIGHT) {
    const anchor = playerAnchor(el);
    if (el?.tagName === 'AUDIO') {
      minWidth = anchor === el ? 160 : 20;
      minHeight = anchor === el ? 24 : 20;
    }
    if (!el?.isConnected || !anchor) return null;
    const r = anchor.getBoundingClientRect();
    const rect = clippedPlayerRect(r, minWidth, minHeight);
    if (rect && (renderedPlayerBox(anchor) || (anchor === el && visiblePlaybackSurface(el, r, rect)))) return rect;
    if (anchor !== el || !isCurrentEndedPlayer(el) || hiddenPlayerContainer(el)) return null;

    for (let parent = el.parentElement, depth = 0; parent && parent !== document.body && depth < 5; parent = parent.parentElement, depth++) {
      if (!renderedPlayerBox(parent)) continue;
      const parentBox = parent.getBoundingClientRect();
      const original = endedPlayer.frame;
      const left = parentBox.left + scrollX, top = parentBox.top + scrollY;
      const right = parentBox.right + scrollX, bottom = parentBox.bottom + scrollY;
      const overlapsFrame = Math.max(0, Math.min(right, original.right) - Math.max(left, original.left))
        * Math.max(0, Math.min(bottom, original.bottom) - Math.max(top, original.top));
      const frameArea = Math.max(1, (original.right - original.left) * (original.bottom - original.top));
      const closeSize = parentBox.width >= original.width * 0.5 && parentBox.width <= original.width * 2
        && parentBox.height >= original.height * 0.5 && parentBox.height <= original.height * 2;
      if (overlapsFrame >= frameArea * 0.5 && closeSize) {
        const parentRect = clippedPlayerRect(parentBox, minWidth, minHeight);
        if (parentRect) return parentRect;
      }
    }
    return null;
  }

  function clippedPlayerRect(rect, minWidth = MIN_WIDTH, minHeight = MIN_HEIGHT) {
    if (!rect) return null;
    const left = Math.max(0, rect.left), right = Math.min(innerWidth, rect.right);
    const top = Math.max(0, rect.top), bottom = Math.min(innerHeight, rect.bottom);
    return right - left < minWidth || bottom - top < minHeight ? null : { left, top, right, bottom };
  }

  function isCurrentEndedPlayer(el) {
    return !!endedPlayer && endedPlayer.player === el && Date.now() < endedPlayer.expires
      && endedPlayer.pageIdentity === VesperPlayerSource.identity(pageForPlayer(el))
      && el?.isConnected;
  }

  function rememberEndedPlayer(el) {
    if (el !== video || !observed.has(el)) return;
    const binding = playback.get(el);
    if (!binding) return;
    const rect = (playerAnchor(el) || el).getBoundingClientRect();
    endedPlayer = {
      player: el,
      binding,
      pageIdentity: VesperPlayerSource.identity(binding.page),
      frame: { left: rect.left + scrollX, top: rect.top + scrollY,
        right: rect.right + scrollX, bottom: rect.bottom + scrollY,
        width: rect.width, height: rect.height },
      expires: Date.now() + ENDED_PLAYER_TTL
    };
    clearTimeout(endedPlayerTimer);
    endedPlayerTimer = setTimeout(() => {
      endedPlayerTimer = 0;
      if (endedPlayer?.player !== el) return;
      endedPlayer = null;
      selectPlayer();
    }, ENDED_PLAYER_TTL);
  }

  function cardLinks(card, budget) {
    const walker = document.createTreeWalker(card, 1); // elements only
    const links = new Map();
    for (let element = card; element; element = walker.nextNode()) {
      if (--budget.remaining < 0) return null;
      if (element.tagName === 'A' && element.href) {
        if (links.size >= 32) return null;
        links.set(element, { element, href: element.href, permalink: element.hasAttribute('data-permalink') });
      } else if (element.tagName === 'TIME' && element.hasAttribute('datetime')) {
        const link = links.get(element.closest('a[href]'));
        if (link) link.permalink = true;
      }
    }
    return [...links.values()];
  }

  function cardContext(node, includePlayer) {
    if (!(node instanceof Element)) return null;
    const origin = location.origin;
    const candidates = [...nearby].filter(el => el.tagName === 'VIDEO' && el.isConnected
      && clippedPlayerRect(el.getBoundingClientRect()) && renderedPlayerBox(el));
    const budget = { remaining: 768 };
    for (let card = node, depth = 0; card && depth < 12 && card !== document.body
        && card !== document.documentElement; card = composedParent(card), depth++) {
      const visibleVideos = candidates.filter(el => containsPlayer(card, el));
      // Allow carousels (Instagram/X/feeds) that pre-mount offscreen slide <video> elements inside one post card;
      // stop climbing only when multiple distinct cards' visible players share a feed wrapper.
      if (visibleVideos.length > 1 && card.tagName !== 'ARTICLE') break;
      if (includePlayer && !visibleVideos.length) continue;
      if (!includePlayer && visibleVideos.length && !visibleVideos.includes(node)) break;
      const links = cardLinks(card, budget);
      if (!links) return null;
      try {
        const own = card.getAttribute?.('data-permalink');
        if (own) links.push({ href: new URL(own, origin).href, permalink: true });
      } catch { /* A malformed permalink attribute names nothing. */ }
      const page = VesperPlayerSource.cardPage(links, origin);
      if (!page) {
        if (card.matches?.('article,[role="article"],[data-permalink]')) return null;
        continue;
      }
      visibleVideos.sort((a, b) => {
        const area = el => { const r = el.getBoundingClientRect(); return r.width * r.height * (el.paused ? 1 : 1.15); };
        return area(b) - area(a);
      });
      return { page, player: visibleVideos[0], card, links, playerCount: visibleVideos.length };
    }
    return null;
  }

  function cardPage(node) {
    // Instagram's feed cards can contain hundreds of decorative nodes and
    // profile links. Prefer a unique timestamp permalink inside the nearest
    // semantic card; do not climb across cards to guess a post identity.
    if (/(?:^|\.)instagram\.com$/i.test(location.hostname || '') && node?.tagName === 'VIDEO') {
      for (let card = composedParent(node), depth = 0; card && card !== document.body && depth < 24;
          card = composedParent(card), depth++) {
        if (!card.matches?.('article,[role="article"]')) continue;
        const videos = [...card.querySelectorAll('video')].filter(el => el === node || visiblePlayer(el));
        if (videos.length !== 1 || videos[0] !== node) break;
        const times = [...card.querySelectorAll('time[datetime]')].slice(0, 32);
        const links = times.map(time => time.closest('a[href]')).filter(link => link && card.contains(link))
          .map(link => ({ href: link.href, permalink: true }))
          .filter(link => VesperPlayerSource.identity(link.href)?.startsWith('instagram:'));
        const page = VesperPlayerSource.cardPage(links, location.origin);
        if (page) return page;
        break;
      }
    }
    return cardContext(node, false)?.page || null;
  }

  function cardPreview(target) {
    if (VesperPlayerSource.isSocialFeedSite(pageAddress())) return null;
    const context = cardContext(target, true);
    if (context?.player) {
      const { page, player, card, links } = context;
      const here = VesperPlayerSource.http(pageAddress());
      const watch = VesperPlayerSource.http(page);
      if (here && /(?:^|\.)youtube\.com$/.test(here.hostname) && watch?.pathname === '/watch'
          && VesperPlayerSource.identity(page)?.startsWith('youtube:')
          && !VesperPlayerSource.identity(here.href)?.startsWith('youtube:')
          && context.playerCount === 1) {
        const linked = linkedPreviewCard({ player, page, card, links });
        if (linked) return linked;
      }
      const src = playerSource(player) || (activePreview?.player === player ? activePreview.binding?.src : '') || '';
      const key = `${VesperPlayerSource.identity(page)}|${page}|${src}|${playback.get(player)?.generation || 0}`;
      return { player, page, key };
    }
    return null;
  }

  // Preserve the smallest verified card unless a nearby parent independently
  // contains a second permalink for the same program (e.g. its title link).
  // Never widen into a competing card or the feed shell.
  function competingCardPlayer(card, player) {
    return [...(card.querySelectorAll?.('video') || [])].some(other => other !== player
      && other.isConnected && visiblePlayer(other, 88, 64));
  }

  function linkedPreviewCard({ player, page, card, links }) {
    if (competingCardPlayer(card, player)) return null;
    let watchLink = links.findLast(link => link.element?.isConnected
      && VesperPlayerSource.http(link.href)?.href === page)?.element;
    if (!watchLink) return null;
    const identity = VesperPlayerSource.identity(page);
    const bounds = card.getBoundingClientRect?.();
    const budget = { remaining: 512 };
    for (let outer = composedParent(card), depth = 0; outer && depth < 4
        && outer !== document.body && outer !== document.documentElement; outer = composedParent(outer), depth++) {
      const rect = outer.getBoundingClientRect?.();
      if (!bounds || !rect || rect.width > bounds.width * 2 || rect.height > bounds.height * 3) break;
      if (competingCardPlayer(outer, player)) break;
      const more = cardLinks(outer, budget);
      if (!more || VesperPlayerSource.identity(VesperPlayerSource.cardPage(more, location.origin)) !== identity) break;
      const independent = more.findLast(link => link.element?.isConnected && !containsPlayer(card, link.element)
        && VesperPlayerSource.http(link.href)?.pathname === '/watch'
        && VesperPlayerSource.identity(link.href) === identity);
      if (independent) {
        card = outer;
        watchLink = independent.element;
        page = VesperPlayerSource.http(independent.href).href;
      }
    }
    return { player, page, card, watchLink, key: page };
  }

  function watchPreviewCurrent(preview, verifyLinks = false) {
    if (!preview?.watchLink || !preview.card?.isConnected) return false;
    const link = preview.watchLink;
    const present = link.isConnected && containsPlayer(preview.card, link);
    // A changed connected link is a recycled identity, never a recovery hint.
    if (present && VesperPlayerSource.http(link.href)?.href !== preview.page) return false;
    if (present && !verifyLinks) return true;
    if (competingCardPlayer(preview.card, preview.player)) return false;
    const links = cardLinks(preview.card, { remaining: 768 });
    if (!links || VesperPlayerSource.identity(VesperPlayerSource.cardPage(links, location.origin))
        !== VesperPlayerSource.identity(preview.page)) return false;
    if (present) return true;
    // A framework may replace the link node without changing its identity.
    const replacement = links.findLast(item => item.element?.isConnected
      && VesperPlayerSource.http(item.href)?.href === preview.page)?.element;
    if (!replacement) return false;
    preview.watchLink = replacement;
    return true;
  }

  function watchPreviewInView(preview) {
    return watchPreviewCurrent(preview) && !!clippedPlayerRect(preview.card.getBoundingClientRect())
      && renderedPlayerBox(preview.card);
  }

  function activatePreview(preview) {
    if (!preview || (preview.player === activePreview?.player && preview.key === activePreview?.key)) return false;
    // The attached main player is not a hover preview of itself. Latching one
    // moves the perch and arms the preview-exit timer on ordinary mouse moves.
    if (!preview.watchLink && preview.player === video && video.readyState >= 1 && !previewMissing()) return false;
    if (activePreview && activePreview.key !== preview.key || panelMedia && panelMedia.targetKey !== preview.key)
      retainedPickerDraft = null;
    clearTimeout(previewExitTimer);
    previewExitTimer = previewRemovedAt = 0;
    activePreview = preview;
    consider(preview.player);
    if (panelMedia && panelMedia.targetKey !== preview.key) closePanel();
    return true;
  }

  function refreshHoveredPreview(player) {
    // Shadow-host hit testing must not search the feed's ancestors for another card.
    if (!pointer || panelMedia || pointerTarget === host || pointerOnButterfly()) return false;
    const target = document.elementFromPoint(pointer.x, pointer.y) || pointerTarget;
    if (target === host) return false;
    if (activePreview?.player === player && watchPreviewCurrent(activePreview)
        && containsPlayer(activePreview.card, target)) return false;
    const preview = cardPreview(target);
    return preview?.player === player && activatePreview(preview);
  }

  function refreshPlayer(el) {
    if (!nearby.has(el) && el !== video) return;
    if (el === video || pointerTarget) refreshHoveredPreview(el);
    schedule();
  }

  function composedParent(node) {
    if (!(node instanceof Node)) return null;
    const tree = node.getRootNode?.();
    // Document can expose named page elements as properties (including host).
    // Only a real shadow root may supply a composed-tree parent.
    return node.parentElement || (tree instanceof ShadowRoot ? tree.host : null);
  }

  function containsPlayer(container, player) {
    if (!(container instanceof Node)) return false;
    for (let node = player; node instanceof Node;) {
      if (container === node || container.contains(node)) return true;
      const tree = node.getRootNode?.();
      node = tree instanceof ShadowRoot ? tree.host : null;
    }
    return false;
  }

  function shadowRoot(node) {
    if (!node?.localName || node === host) return null;
    // Skip elements that cannot host a page shadow tree, including native media controls.
    if (!node.localName.includes('-') && !/^(?:address|article|aside|blockquote|body|div|footer|h[1-6]|header|main|nav|p|section|span)$/.test(node.localName)) return null;
    return node.shadowRoot || chrome.dom?.openOrClosedShadowRoot?.(node) || null;
  }

  function fullscreenTarget() {
    let target = document.fullscreenElement;
    while (target) {
      const inner = shadowRoot(target)?.fullscreenElement;
      if (!inner || inner === target) break;
      target = inner;
    }
    return target;
  }

  function inspectPlayerWitnessAttributes(el) {
    try { el?.dispatchEvent(new Event('vesper-youtube-identity-request', { bubbles: true, composed: true })); }
    catch {}
  }

  function activeYouTubePage(el, contextPage) {
    if (!/(?:^|\.)youtube\.com$/i.test(location.hostname || '')) return null;
    inspectPlayerWitnessAttributes(el);
    const id = el?.getAttribute?.('data-vesper-youtube-video-id');
    if (!/^[A-Za-z0-9_-]{11}$/.test(id || '')) return null;
    const page = new URL('/watch', location.origin);
    page.searchParams.set('v', id);
    try {
      // The live watch page may retain a playlist that the player card omits.
      for (const value of [location.href, contextPage]) {
        if (!value) continue;
        const context = new URL(value);
        if (context.origin !== page.origin || context.pathname !== '/watch' || context.searchParams.get('v') !== id) continue;
        const list = context.searchParams.get('list');
        if (list === null) continue;
        // Match native list validation. Retain invalid explicit intent so
        // collection review can refuse it instead of silently choosing another list.
        page.searchParams.set('list', /^[\w-]{2,64}$/.test(list) && context.searchParams.getAll('list').length === 1 ? list : '');
        if (context.searchParams.get('start_radio') === '1') page.searchParams.set('start_radio', '1');
        break;
      }
    } catch { /* The player ID still identifies the video without a playlist context. */ }
    return page.href;
  }

  const witnessedPostPages = new WeakMap();
  function witnessedSocialPage(player) {
    if (player?.tagName !== 'VIDEO' || player.readyState < 2 || player.mediaKeys
        || protectedVideos.has(player) || !VesperPlayerSource.isSocialFeedSite(pageAddress())) return null;
    const site=/(?:^|\.)tiktok\.com$/.test(location.hostname||'')?'tiktok':
      /(?:^|\.)instagram\.com$/.test(location.hostname||'')?'instagram':null;
    if (!site) return null;
    const src=playerSource(player), duration=player.duration, at=Date.now();
    if ((!src && !player.srcObject) || !Number.isFinite(duration) || duration<=0) return null;
    const prior=witnessedPostPages.get(player);
    if(prior && prior.src===src && prior.object===player.srcObject && prior.duration===duration
        && prior.document===pageAddress() && at-prior.at<300) return prior.page;
    let page=null;
    const attribute='data-vesper-playback-post';
    try {
      player.removeAttribute(attribute);
      player.dispatchEvent(new Event('vesper-playback-post-request',{bubbles:true,composed:true}));
      const id=player.getAttribute(attribute)||'';
      if (site==='tiktok' && /^tiktok:\d{10,24}$/.test(id)) page=new URL('/embed/v2/'+id.slice(7),location.origin).href;
      else if(site==='instagram' && /^instagram:[\w-]{1,128}$/.test(id)) page=new URL('/reel/'+id.slice(10)+'/',location.origin).href;
    } catch {} finally { player.removeAttribute?.(attribute); }
    witnessedPostPages.set(player,{src,object:player.srcObject,duration,document:pageAddress(),at,page});
    return page;
  }

  function pageForPlayer(el) {
    const page = pageAddress();
    if (VesperPlayerSource.isFacebookHost(location.hostname || '') && VesperPlayerSource.identity(page)?.startsWith('facebook:story:'))
      return page;
    const contextPage = cardPage(el) || (activePreview?.player === el ? activePreview.page : page);
    const explicit=activeYouTubePage(el, contextPage) || activeTikTokPage(el, contextPage) || instagramSlide(contextPage);
    const identity=VesperPlayerSource.identity(explicit);
    return identity && /^https?:/.test(identity) ? witnessedSocialPage(el) || explicit : explicit;
  }
  function instagramSlide(contextPage) {
    if (!/(?:^|\.)instagram\.com$/i.test(location.hostname || '')) return contextPage;
    const page = new URL(pageAddress());
    if (!page.searchParams.has('img_index')) return contextPage;
    const context = VesperPlayerSource.http(contextPage);
    if (!context) return contextPage;
    const contextIndex = context.searchParams.get('img_index');
    context.searchParams.delete('img_index');
    page.searchParams.delete('img_index');
    const post = VesperPlayerSource.identity(page.href);
    if (!post?.startsWith('instagram:') || post !== VesperPlayerSource.identity(context.href)) return contextPage;
    // The exact card can itself name a slide; do not overwrite a different
    // explicit target with the document's selection.
    return contextIndex !== null ? contextPage : pageAddress();
  }

  // Presentation hints never establish source identity or authorize acquisition.
  // Do not borrow page-wide cover art for a reused player on a multi-song page.
  function audioPresentation(player, targetPage) {
    if (!smartAudioEnabled || player?.tagName !== 'AUDIO' || player.readyState < 1
        || player.mediaKeys || protectedVideos.has(player) || advertisementContext(player)) return null;
    const others = [...document.querySelectorAll('video,audio')].filter(el => el !== player
      && el.readyState >= 1 && (!Number.isFinite(el.duration) || el.duration >= 8));
    if (others.some(el => !el.paused && !el.ended && !el.muted && el.volume !== 0)) return null;
    const safeImage = value => {
      const url = VesperPlayerSource.http(value || '');
      return url?.protocol === 'https:' && !url.username && !url.password && !url.search
        && url.href.length <= 2048 ? url.href : '';
    };
    const text = value => typeof value === 'string' ? value.trim().slice(0, 300) : '';
    // Media Session is a browser-standard now-playing record. Prefer a site
    // that explicitly declares playing state, never a paused or inactive record.
    const session = globalThis.navigator?.mediaSession;
    if (!player.paused && !player.ended && session?.playbackState === 'playing') {
      const metadata = session.metadata;
      const title = text(metadata?.title);
      if (title) {
        const images = (metadata.artwork || []).slice(0, 16).map(item => ({
          url: safeImage(item.src),
          pixels: Math.min(4096, Number.parseInt(item.sizes, 10) || 0)
        })).filter(item => item.url).sort((a,b) => b.pixels-a.pixels);
        return { title, poster: images[0]?.url || '' };
      }
    }
    const meta = name => document.querySelector('meta[property="' + name + '"]')?.content || '';
    // Only song-specific Open Graph records on the exact current page.
    const declared = [meta('og:url'), document.querySelector('link[rel="canonical"]')?.href].filter(Boolean);
    const page = pageAddress();
    const identity = VesperPlayerSource.identity(page);
    const title = text(meta('og:title'));
    const currentUrl = VesperPlayerSource.http(page);
    // Canonical song links may omit share/tracking parameters. This is
    // presentation metadata only; never relax the acquisition identity.
    const sameSongDocument = value => {
      if (VesperPlayerSource.identity(value) === identity) return true;
      const canonical = VesperPlayerSource.http(value);
      return !!(currentUrl && canonical && canonical.origin === currentUrl.origin
        && canonical.pathname === currentUrl.pathname && canonical.pathname.split('/').filter(Boolean).length >= 2
        && !canonical.search);
    };
    if (!title || !identity || VesperPlayerSource.identity(targetPage) !== identity
        || !declared.length || declared.some(value => !sameSongDocument(value))
        || !/^music\.song$/i.test(meta('og:type'))) return null;
    // An exact song page can corroborate the standard now-playing record even
    // when the site leaves the optional playbackState property at "none".
    const corroborated = session?.metadata && !player.paused && !player.ended
      && session.playbackState !== 'paused' && text(session.metadata.title) === title;
    if (others.length && !corroborated) return null;
    const sessionArt = corroborated
      ? (session.metadata.artwork || []).slice(0,16).map(item=>safeImage(item.src)).find(Boolean) : '';
    return { title, poster: sessionArt || safeImage(meta('og:image')) };
  }

  function titleForPlayer(player, targetPage, useDocumentTitle) {
    const identity = VesperPlayerSource.identity(targetPage);
    const documentIdentity = VesperPlayerSource.identity(pageAddress());
    // Timeline titles may describe the outer quoted post or the site itself.
    // Only use page metadata when it identifies this exact media page.
    const social = /(?:^|\.)(?:x\.com|twitter\.com|facebook\.com|instagram\.com|tiktok\.com)$/i.test(location.hostname || '');
    const specific = identity && (!/^https?:/.test(identity)
      || !social && document.querySelectorAll('video,audio').length === 1);
    const dynamicMeta = /(?:^|\.)(?:instagram\.com|facebook\.com)$/i.test(location.hostname || '');
    return (useDocumentTitle && !dynamicMeta && specific && identity === documentIdentity && document.title.replace(/\s+- YouTube$/, ''))
      || player.getAttribute?.('aria-label')?.trim().slice(0, 300)
      || (VesperPlayerSource.playbackKind(player) === 'audio' ? 'This audio' : 'This video');
  }
  function activeTikTokPage(el, contextPage) {
    if (!/(?:^|\.)tiktok\.com$/i.test(location.hostname || '') || el?.tagName !== 'VIDEO') return null;
    // The feed keeps its address at /, but its player wrapper carries the
    // actual post ID. Only use the nearest wrapper enclosing this exact video.
    for (let node = el, depth = 0; node && depth < 12; node = node.parentElement, depth++) {
      const wrapperId = /^xgwrapper-(?:\d+-)?(\d{10,24})$/.exec(node.id || '')?.[1];
      const values = [wrapperId, ...['data-video-id','data-item-id','data-aweme-id'].map(name => node.getAttribute?.(name))]
        .filter(value => /^\d{10,24}$/.test(value || ''));
      const ids = new Set(values);
      if (!ids.size) continue;
      if (ids.size !== 1) return null;
      const videos = node === el ? [el] : [...node.querySelectorAll('video')].filter(player => player === el || visiblePlayer(player, 110, 70));
      if (videos.length !== 1 || videos[0] !== el) return null;
      const id = 'tiktok:' + values[0];
      if (VesperPlayerSource.identity(contextPage) === id) return contextPage;
      // A DOM hint is not permission or proof of bytes. The native adapter
      // requires its returned item ID to match this explicit ID.
      return new URL('/embed/v2/' + values[0], location.origin).href;
    }
    return null;
  }

  function setIntentCertainty(certain) {
    if (intentCertain === certain) return;
    intentCertain = certain;
    if (!certain) cancelPrefetch();
  }

  function selectPlayer(continuous = false) {
    if (!alive()) return;
    if (butterflyHidden()) {
      if (panelMedia && (contextPicker || activeBrowserCopy?.player === panelMedia.player)) place(continuous);
      else if (host) detach(true);
      return;
    }
    if (drag?.player === video && video?.isConnected) {
      if (visiblePlayer(video, 110, 70)) { place(true); return; }
      // Do not leave a draggable companion suspended over an unrelated card.
      drag = null;
      movedPerch = null;
    }
    // Opening the picker is an explicit selection. Do not switch to a
    // larger or newly autoplaying neighbour until the picker closes.
    // Source-generation and navigation handlers still invalidate stale media.
    if (panelMedia && (panelMedia.preview || !panelMedia.player?.isConnected)) isCurrentRequest(panelRequest);
    if (activePreview?.watchLink && (!watchPreviewCurrent(activePreview, previewMissing())
        || previewMissing() && !watchPreviewInView(activePreview))) {
      if (video === activePreview.player) { losePlayer(); return; }
      activePreview = null;
    }
    if (panelMedia && video === panelMedia.player) {
      place(continuous);
      if (panelMedia) return;
    }
    if (holdMissingPreview()) { place(); return; }
    const fullscreen = fullscreenTarget();
    if (manualPlayer && (!manualPlayer.isConnected || !visiblePlayer(manualPlayer, 110, 70))) {
      manualPlayer = null;
      movedPerch = null;
    }
    if (manualPlayer && (!fullscreen || containsPlayer(fullscreen, manualPlayer))) {
      setIntentCertainty(true);
      if (video !== manualPlayer) attach(manualPlayer, continuous);
      else place(continuous);
      return;
    }
    let best = null;
    if (activePreview && (!fullscreen || containsPlayer(fullscreen, activePreview.player))
        && visiblePlayer(activePreview.player)) best = activePreview.player;
    if (!best && isCurrentEndedPlayer(endedPlayer?.player)
        && (!fullscreen || containsPlayer(fullscreen, endedPlayer.player))) {
      const newPlayerPlaying = [...nearby].some(el => el !== endedPlayer.player && !el.paused && !el.ended
        && (!fullscreen || containsPlayer(fullscreen, el)) && visiblePlayer(el));
      const videoAvailable = endedPlayer.player.tagName === 'AUDIO' && [...nearby].some(el =>
        el.tagName === 'VIDEO' && (!fullscreen || containsPlayer(fullscreen, el)) && visiblePlayer(el) && !advertisementContext(el));
      if (!newPlayerPlaying && !videoAvailable && visiblePlayer(endedPlayer.player)) best = endedPlayer.player;
    }
    const previouslyCertain = intentCertain;
    if (best) setIntentCertainty(true);
    else {
      const candidates = [], players = new Map();
      const socialFeed = VesperPlayerSource.isSocialFeedSite(pageAddress())
        || /(?:^|\.)(?:x|twitter)\.com$/i.test(location.hostname || '');
      const now = Date.now();
      for (const el of nearby) {
        if (fullscreen && !containsPlayer(fullscreen, el)) continue;
        const r = visiblePlayer(el);
        if (!r) continue;
        const area = (r.right - r.left) * (r.bottom - r.top);
        const anchor = playerAnchor(el);
        const bounds = anchor?.getBoundingClientRect?.();
        const fullArea = bounds ? bounds.width * bounds.height : area;
        const id = evidenceKey(el);
        const binding = playback.get(el);
        const post = binding && VesperPlayerSource.identity(binding.page);
        const feedPost = socialFeed || /^(?:tiktok|instagram|x):/.test(post || '');
        candidates.push({ id, area, visibleFraction: fullArea > 0 ? area / fullArea : 0,
          playing: !el.paused && !el.ended, ready: el.readyState >= 1,
          progressed: el.currentTime > 1, controls: el.controls || anchor !== el, muted: el.muted,
          incidentalLoop: !!(el.defaultMuted && el.autoplay && el.loop && !el.controls && !feedPost),
          interacted: !!(binding && playerInteraction?.id === id && playerInteraction.generation === binding.generation
            && now - playerInteraction.at <= 30_000),
          incumbent: el === video,
          centerDistance: viewportCenterDistance(r),
          duration: Number.isNaN(el.duration) ? null : el.duration,
          networkBound: !!binding && mediaLedger.matches(id).some(entry => entry.bound),
          declaredSource: !!VesperPlayerSource.http(el.getAttribute?.('src') || el.querySelector?.('source[src]')?.getAttribute?.('src') || ''),
          adContext: advertisementContext(el) });
        players.set(id, el);
        if (candidates.length > VesperIntelligence.PLAYER_POLICY.limit) break;
      }
      // The v2 model abstains on ads, incidental loops, conflicting interaction and missing evidence;
      // VesperIntelligence keeps the v1 ranker as the fallback if the inference runtime is absent.
      const interacted = candidates.filter(candidate => candidate.interacted);
      const main = candidates.filter(candidate => !candidate.adContext && !candidate.incidentalLoop);
      const videos = main.filter(candidate => players.get(candidate.id).tagName !== 'AUDIO');
      const playing = socialFeed ? videos.filter(candidate => candidate.playing && candidate.ready && candidate.visibleFraction >= 0.55) : [];
      let eligible = main.length ? main : candidates;
      if (playing.length === 1) eligible = playing;
      else if (interacted.length) eligible = interacted;
      else if (videos.length) eligible = videos;
      const intent = (globalThis.VesperInference || VesperIntelligence).rankPlayers(eligible);
      setIntentCertainty(intent.decisive);
      best = players.get(intent.selected);
      // Presentation is not authority to download. Keep the unique active
      // social video accessible even if the inference model abstains.
      if (socialFeed && playing.length === 1 && !interacted.some(c => c.id !== playing[0].id))
        best = players.get(playing[0].id);
      else if (!best && socialFeed && !interacted.length) {
        const loaded = videos.filter(candidate => candidate.ready && candidate.visibleFraction >= 0.55);
        if (loaded.length === 1) best = players.get(loaded[0].id);
      }
    }
    if (best) {
      const same = best === video;
      attach(best, continuous);
      if (same && !previouslyCertain && intentCertain) schedulePrefetch(best);
    }
    else if (video && !video.isConnected && !(scrollSettleTimer && perch)) losePlayer();
    else if (video) place(continuous);
    else if (host) detach();
  }

  // Lets the background briefly watch this tab for manifests named only by Content-Type.
  let announcedVideoAt = 0;
  // Segment paths the page fetched for media, without query strings. The worker compares them with candidate
  // manifests: a player's own segments live under its manifest's path, while ads and neighbours do not.
  const fragmentLog = [];
  function rememberFragment(url, entry) {
    const parsed = VesperIntelligence.http(url);
    if (!parsed) return;
    const at = Number.isFinite(entry.startTime) ? performance.timeOrigin + entry.startTime : Date.now();
    const path = parsed.origin + parsed.pathname;
    const existing = fragmentLog.findIndex(item => item.path === path);
    if (existing >= 0) fragmentLog.splice(existing, 1);
    fragmentLog.push({ path, at });
    const cutoff = Date.now() - 120_000;
    while (fragmentLog.length > 64 || fragmentLog.length && fragmentLog[0].at < cutoff) fragmentLog.shift();
  }
  function recentFragments(since) {
    const result = [], directories = new Set();
    for (let i = fragmentLog.length - 1; i >= 0 && result.length < 8; i--) {
      const item = fragmentLog[i];
      if (item.at < since - 2000) continue;
      const directory = item.path.slice(0, item.path.lastIndexOf('/') + 1);
      if (directories.has(directory)) continue;
      directories.add(directory);
      result.push(item.path);
    }
    return result;
  }
  function playerFragmentWitness(player, binding) {
    if (!player || !binding || player.srcObject !== binding.srcObject || playerSource(player) !== binding.src
        || !(player.srcObject || /^blob:https?:/i.test(playerSource(player)))
        || player.mediaKeys || protectedVideos.has(player))
      return { paths: [], canonicalUrls: [], fingerprints: [], tracks: [] };
    const attribute = 'data-vesper-media-provenance';
    try {
      player.removeAttribute(attribute);
      player.dispatchEvent(new Event('vesper-media-provenance-request', { bubbles: true, composed: true }));
      const value = player.getAttribute(attribute);
      player.removeAttribute(attribute);
      if (!value || value.length > 131_072) return { paths: [], canonicalUrls: [], fingerprints: [], tracks: [] };
      const data = JSON.parse(value);
      const rawPaths = Array.isArray(data.paths) ? data.paths : [];
      const now = Date.now();
      const valid = rawPaths.slice(0, 24).filter(item => Number.isFinite(item?.seen)
        && item.seen >= now - 30 * 60_000 && item.seen <= now + 2000);
      const paths = [...new Set(valid.map(item => VesperPlayerSource.http(item.path)?.href).filter(Boolean))];
      const canonicalUrls = [...new Set(valid.map(item => VesperPlayerSource.http(item.canonicalUrl || item.url)?.href).filter(Boolean))];
      const fingerprints = [...new Set(valid.map(item => item.fingerprint).filter(v => typeof v === 'string' && /^[a-f0-9]{64}$/.test(v)))];
      const sampleFingerprints = [...new Set(valid.map(item=>item.sampleFingerprint)
        .filter(value=>typeof value==='string' && /^[a-f0-9]{64}$/.test(value)))];
      const tracks = Array.isArray(data.tracks) ? data.tracks.slice(0, 4) : [];
      const payloadFingerprints = [...new Set(tracks.flatMap(track=>Array.isArray(track?.payloadFingerprints)
        ? track.payloadFingerprints.slice(0,4) : []).filter(value=>typeof value==='string' && /^[a-f0-9]{64}$/.test(value)))];
      const cutoff = Math.max(now - 120_000, binding.changedAt - 2000);
      const recent = [...new Set(valid.filter(item=>item.seen>=cutoff).sort((a,b)=>b.seen-a.seen)
        .map(item=>item.rangeObserved===true ? item.rangeFingerprint : item.fingerprint)
        .filter(value=>typeof value==='string' && /^[a-f0-9]{64}$/.test(value)))].slice(0,12);
      const partial = [...new Set(valid.filter(item => item.fragmentOnly === true).map(item => item.fingerprint)
        .filter(value => typeof value === 'string' && /^[a-f0-9]{64}$/.test(value)))];
      return { paths, canonicalUrls, fingerprints, sampleFingerprints, payloadFingerprints, recent, tracks, partial };
    } catch { return { paths: [], canonicalUrls: [], fingerprints: [], tracks: [] }; }
  }
  function watchMediaResources() {
    if (resourceObserver || typeof PerformanceObserver === 'undefined') return;
    try {
      resourceObserver = new PerformanceObserver(list => {
        if (!nearby.size || !alive()) return;
        // Only build the exact player index when this batch actually has media.
        // A feed can report many unrelated resources per callback.
        let playerByUrl;
        for (const entry of list.getEntries().slice(-24)) {
          if (entry.entryType !== 'resource'
              || !['fetch', 'xmlhttprequest', 'video', 'audio', 'other'].includes(entry.initiatorType)) continue;
          const url = VesperIntelligence.http(entry.name)?.href;
          const mime = typeof entry.contentType === 'string' ? entry.contentType : '';
          const kind = VesperIntelligence.sourceKind(url || '', mime);
          if (url && (kind === 'fragment' || ['fetch', 'xmlhttprequest'].includes(entry.initiatorType)
              && /^(?:video|audio)\/|mp2t/i.test(mime))) rememberFragment(url, entry);
          if (!url || kind === 'fragment'
              || kind === 'unknown' && !['video', 'audio'].includes(entry.initiatorType)) continue;
          if (!playerByUrl) {
            playerByUrl = new Map();
            for (const el of nearby) {
              if (!el.isConnected || el.readyState < 1 && el.paused) continue;
              const current = VesperPlayerSource.http(playerSource(el))?.href;
              if (current) playerByUrl.set(current, playerByUrl.has(current) ? null : el);
            }
          }
          // Being the sole playing element does not bind all fetches on the page to it.
          const player = playerByUrl.get(url) || null;
          const start = Number.isFinite(entry.startTime) && entry.startTime >= 0
            ? performance.timeOrigin + entry.startTime : null;
          if (!Number.isFinite(start)) continue;
          mediaLedger.record({ scope: location.origin, url, mime, type: 'resource',
            playerKey: player ? evidenceKey(player) : null, at: start });
        }
      });
      resourceObserver.observe({ type: 'resource', buffered: true });
    } catch { resourceObserver = null; }
  }
  function announceVideoElement(force = false) {
    const now = Date.now();
    if (!force && now - announcedVideoAt < 60_000) return;
    announcedVideoAt = now;
    watchMediaResources();
    send({ type: 'media-element', watching: true }).catch(() => {});   // a hint only; never surfaces errors
  }

  function sameRecoveryTarget(lookup, player, src, page) {
    if (!lookup || lookup.player !== player || lookup.preview || activePreview
        || !player.isConnected || player.mediaKeys || protectedVideos.has(player)
        || lookup.documentIdentity !== VesperPlayerSource.identity(pageAddress())) return false;
    const identity = VesperPlayerSource.identity(page);
    const old=VesperPlayerSource.identity(lookup.pageUrl);
    if (identity && identity===old)
      return !/^https?:/.test(identity) || !!src && src===lookup.src;
    // Only promote a generic feed binding if exact playback evidence names
    // this very player; a new neighbouring card is not a recovery target.
    return lookup.phase==='discover' && !!old && /^https?:/.test(old)
      && /^(?:tiktok|instagram):/.test(identity||'') && !!lookup.playerState
      && src===lookup.src && (player.srcObject||null)===lookup.playerState.srcObject
      && VesperPlayerSource.identity(witnessedSocialPage(player))===identity;
  }

  function holdDiscoveryReload(player, page) {
    const lookup = panelMedia;
    if (lookup?.phase !== 'discover' || !sameRecoveryTarget(lookup, player, playerSource(player), page)
        || !panel?.classList.contains('show')) return false;
    if (lookup.awaitingBinding) return true;
    if (lookup.recovery) return false;
    // Invalidate the old lookup before metadata arrives. No selected
    // format or submission survives this generation change.
    if (lookup.phase === 'discover' && !lookup.discoverySettled && lookup.attempt) {
      lookup.discoverySettled = true;
      detachDiscovery({ attempt: lookup.attempt, playerKey: lookup.playerKey, generation: lookup.generation });
    }
    const request = ++panelRequest;
    lookup.awaitingBinding = true;
    lookup.recovery = 1;
    lookup.generation = 0;
    clearTimeout(retryTimer);
    retryTimer = setTimeout(() => {
      if (panelRequest === request && panelMedia === lookup && lookup.awaitingBinding) closePanel();
    }, 2500);
    return true;
  }

  function canAdoptInitialBinding(player, previous, src, page) {
    if (previous || !panelMedia || panelMedia.preview || panelMedia.player !== player || panelMedia.generation !== 0
        || !panel?.classList.contains('show') || !player.isConnected
        || panelMedia.documentIdentity !== VesperPlayerSource.identity(pageAddress())) return false;
    const identity = VesperPlayerSource.identity(page);
    return !!identity && identity === VesperPlayerSource.identity(panelMedia.pageUrl)
      && (panelMedia.awaitingBinding ? sameRecoveryTarget(panelMedia, player, src, page)
        : !panelMedia.src || panelMedia.src === src);
  }

  function consider(el, checkEpoch = false) {
    if (!alive() || !(el instanceof HTMLMediaElement)) return;
    const src = playerSource(el);
    if (!observed.has(el)) {
      if (!(el instanceof HTMLVideoElement || el.tagName === 'AUDIO' && playerAnchor(el))
          || !(src || el.srcObject || el.readyState >= 1 || el.querySelector('source[src]')
            || el instanceof HTMLVideoElement && el.poster)) return;
      observed.add(el);
      if (playerAnchor(el) === el) visibility.observe(el);
      else nearby.add(el);
      watchLayoutAgain = true;
    }
    // Playback can start while the intersection observer still has an older layout.
    if (!nearby.has(el) && visiblePlayer(el)) {
      nearby.add(el);
      watchLayoutAgain = true;
    }
    if (!nearby.has(el) && el !== video) return;
    announceVideoElement();
    const page = pageForPlayer(el);
    mediaLedger.playback({ key: evidenceKey(el), scope: location.origin, pageUrl: page,
      mediaUrl: src, stableId: VesperPlayerSource.identity(page) || '', duration: el.duration });
    const previous = playback.get(el) || (isCurrentEndedPlayer(el) ? endedPlayer.binding : null);
    const samePage = previous?.page === page || previous && VesperPlayerSource.identity(previous.page) === VesperPlayerSource.identity(page);
    // Only explicit lookup boundaries query the page bridge; ordinary playback
    // observation does not add a per-frame or per-timeupdate DOM roundtrip.
    const mediaEpoch = checkEpoch ? pickerPlayerState(el).mediaEpoch : undefined;
    const epochChanged = checkEpoch && (previous?.fenceRevoked===true || previous?.mediaEpoch !== undefined && previous.mediaEpoch !== mediaEpoch);
    if (checkEpoch && previous && previous.mediaEpoch === undefined) previous.mediaEpoch = mediaEpoch;
    if ((el.readyState >= 1 || epochChanged) && (epochChanged || previous?.src !== src || previous?.srcObject !== el.srcObject || !samePage)
        && !(isCurrentEndedPlayer(el) && !src)) {
      const adoptInitial = !epochChanged && canAdoptInitialBinding(el, previous, src, page);
      const recoverDiscovery = !epochChanged && !adoptInitial && panelMedia?.phase === 'discover' && !panelMedia.recovery
        && sameRecoveryTarget(panelMedia, el, src, page);
      const changedAt = Date.now();
      const binding = { src, srcObject: el.srcObject, page, generation: ++generation, changedAt,
        ...(checkEpoch ? { mediaEpoch } : {}) };
      if(previous?.fenceIssued)revokePickerGeneration(el,previous);
      playback.set(el, binding);
      if (endedPlayer?.player === el && binding.generation !== endedPlayer.binding.generation) {
        endedPlayer = null;
        clearTimeout(endedPlayerTimer);
      }
      if (activePreview?.player === el && !activePreview.watchLink) {
        activePreview = { ...activePreview, page, src,
          key: `${VesperPlayerSource.identity(page)}|${page}|${src}|${binding.generation}`, binding };
        if (!adoptInitial && panelMedia && panelMedia.targetKey !== activePreview.key) closePanel();
      }
      if (el === video) mediaChangedAt = changedAt;
      if (el === video && panelMedia?.player === el && !panelMedia.preview) {
        retainedPickerDraft = null;
        if (adoptInitial || recoverDiscovery) {
          if (panelMedia.phase === 'discover' && !panelMedia.discoverySettled && panelMedia.attempt) {
            panelMedia.discoverySettled = true;
            detachDiscovery({ attempt: panelMedia.attempt, playerKey: panelMedia.playerKey, generation: panelMedia.generation });
          }
          // Reverify against the newly established generation.
          const request = ++panelRequest;
          clearTimeout(retryTimer);
          retryTimer = 0;
          panelMedia = { ...panelMedia, awaitingBinding:false, pageUrl: page, src, formatSrc: src, generation: binding.generation,
            playerState: pickerPlayerState(el),
            targetKey: activePreview?.player === el ? activePreview.key
              : `${VesperPlayerSource.identity(page)}|${page}|${src}|${binding.generation}` };
          Promise.resolve().then(() => {
            if (isCurrentRequest(request) && video === el)
              void loadFormats(true, false, false, recoverDiscovery || panelMedia.recovery ? 1 : 0);
          });
        } else closePanel();
      }
      if (el === video && retainedPickerDraft && !watchPreviewCurrent(activePreview)) retainedPickerDraft = null;
    }
  }

  function mediaTreeChanged(records) {
    if (!alive()) return;
    for (const { type, target, attributeName, addedNodes, removedNodes } of records) {
      if (target === host) continue;
      if (type === 'attributes') {
        if (attributeName === 'data-vesper-shadow-host') {
          discoverShadow(target);
        } else if (target instanceof HTMLMediaElement || target.tagName === 'SOURCE') {
          consider(target.tagName === 'SOURCE' ? target.parentElement : target);
          schedule();
        } else if ((['data-permalink','id','data-video-id','data-item-id','data-aweme-id'].includes(attributeName) || target.tagName === 'A')
            && touchesCurrentCard(target)) {
          // Post identity can change while the site reuses the same video element and URL.
          refreshAfterDiscovery = true;
        }
        continue;
      }
      for (const node of addedNodes) {
        if (node.nodeType !== 1 || node === host) continue;
        // An unstarted ancestor walk will already see its descendants.
        // Do not skip descendants of the active walker: it may have passed them.
        let pending = node;
        while (pending && !discoveryNodes.has(pending)) pending = pending.parentNode;
        if (!pending) discoveryNodes.add(node);
      }
      if (Array.from(removedNodes).some(node => node.nodeType === 1)) {
        prunePlayers = true;
        if (touchesCurrentCard(target)) refreshAfterDiscovery = true;
      }
      if (target instanceof HTMLMediaElement) consider(target);
    }
    scheduleDiscovery();
  }

  function touchesCurrentCard(node) {
    if (!video || node === document.body || node === document.documentElement) return false;
    if (activePreview?.card && containsPlayer(activePreview.card, node)) return true;
    if (containsPlayer(node, video)) return true;
    for (let parent = composedParent(video), depth = 0; parent && parent !== document.body && depth < 6;
      parent = composedParent(parent), depth++) {
      if (parent.matches?.('article,[role="article"],[data-permalink]')) return containsPlayer(parent, node);
    }
    return false;
  }

  function discoverShadow(node) {
    const shadow = shadowRoot(node);
    if (!shadow || observedRoots.has(shadow)) return;
    observedRoots.add(shadow);
    discoveryObserver?.observe(shadow, discoveryOptions);
    watchMediaEvents(shadow);
    discoveryNodes.add(shadow);
  }

  function scheduleDiscovery() {
    if (discoveryFrame || !(discoveryWalker || discoveryNodes.size || refreshAfterDiscovery || prunePlayers)) return;
    discoveryFrame = requestAnimationFrame(() => {
      discoveryFrame = 0;
      if (!alive()) return;
      const deadline = performance.now() + 4;
      let remaining = 384;
      let playersChanged = false;
      while (remaining-- > 0 && performance.now() < deadline) {
        if (!discoveryWalker) {
          const node = discoveryNodes.values().next().value;
          if (!node) break;
          discoveryNodes.delete(node);
          if (!node.isConnected) continue;
          discoveryWalker = document.createTreeWalker(node, NodeFilter.SHOW_ELEMENT);
          discoveryResumes = 0;
          if (node.nodeType !== 1) discoveryWalker.nextNode();
        }
        let node = discoveryWalker.currentNode;
        if (!node.isConnected) {
          // The cursor was detached while the walk was paused between frames. A detached node
          // cannot reach its former siblings, so the walk used to end here and the rest of its
          // root was never scanned. Resume from the nearest surviving ancestor instead. Its
          // subtree is scanned again, which is bounded and idempotent.
          const root = discoveryWalker.root;
          const resume = discoveryTrail?.find(ancestor => ancestor.isConnected
            && (ancestor === root || root?.contains?.(ancestor)));
          discoveryTrail = null;
          if (!resume || discoveryResumes++ >= 8) { discoveryWalker = null; continue; }
          discoveryWalker.currentNode = node = resume;
        }
        if (node instanceof HTMLMediaElement) {
          consider(node);
          playersChanged = true;
        } else if (node.tagName === 'SOURCE') {
          consider(node.parentElement);
          playersChanged = true;
        } else if (smartAudioEnabled && node.getAttribute?.('aria-controls') && node.matches?.('button,[role="button"]')) {
          const linked = controlledPlayer(node);
          if (linked?.tagName === 'AUDIO' && !nativeAudioPlayer(linked) && !playerAnchor(linked)) {
            smartLinkedAudioControls.set(linked, node);
            consider(linked);
            playersChanged = true;
          }
        } else if (node.tagName === 'A' && touchesCurrentCard(node)) {
          refreshAfterDiscovery = true;
        }
        discoverShadow(node);
        if (!discoveryWalker.nextNode()) discoveryWalker = null;
      }
      // Remember where a paused cursor hangs, nearest ancestor first, up to the walk's root.
      discoveryTrail = null;
      if (discoveryWalker) {
        discoveryTrail = [];
        for (let ancestor = discoveryWalker.currentNode, depth = 0; ancestor && depth < 64; ancestor = ancestor.parentNode, depth++) {
          discoveryTrail.push(ancestor);
          if (ancestor === discoveryWalker.root) break;
        }
      }
      if (prunePlayers) {
        prunePlayers = false;
        playersChanged = pruneObservedPlayers() || playersChanged || Boolean(host && !host.isConnected);
      }
      if (refreshAfterDiscovery) {
        refreshAfterDiscovery = false;
        if (video?.isConnected) consider(video);
        if (panelMedia) isCurrentRequest(panelRequest);
        playersChanged = true;
      }
      if (playersChanged) schedule();
      scheduleDiscovery();
    });
  }

  function pruneObservedPlayers() {
    let changed = false;
    for (const el of observed) {
      if (el.isConnected && playerAnchor(el)) continue;
      visibility.unobserve(el);
      observed.delete(el);
      nearby.delete(el);
      watchLayoutAgain = true;
      changed = true;
    }
    return changed;
  }

  // SPA route changes can reuse an existing hidden element without a new
  // intersection or playback event. Reconcile once immediately and once after layout settles.
  function refreshNavigation() {
    if (!alive()) return;
    refreshPlayers();
    scrolled = true;
    schedule();
    clearTimeout(navigationSettleTimer);
    navigationSettleTimer = setTimeout(() => {
      navigationSettleTimer = 0;
      if (!alive() || document.hidden || butterflyHidden()) return;
      refreshPlayers();
      scrolled = true;
      schedule();
      if (!video) {
        navigationSettleTimer = setTimeout(() => {
          navigationSettleTimer = 0;
          if (!alive() || document.hidden || butterflyHidden()) return;
          refreshPlayers();
          scrolled = true;
          schedule();
        }, 320);
      }
    }, 180);
  }

  function refreshPlayers() {
    if (!alive()) return;
    syncPage();
    pruneObservedPlayers();
    for (const el of observed) consider(el);
    if (panelMedia) isCurrentRequest(panelRequest);
    schedule();
  }

  function cancelPrefetch(detachRemote = true) {
    if (prefetchTimer) clearTimeout(prefetchTimer);
    prefetchTimer = 0;
    prefetchTarget = null;
    if (detachRemote && activePrefetchCount > 0) detachDiscovery({ prefetchOnly: true });
  }

  function schedulePrefetch(el, delay = 250) {
    if (!intentCertain || !el || butterflyHidden() || document.hidden || panelMedia || el !== video
        || VesperPlayerSource.blocksPassiveProbe(pageAddress())) return;
    if (prefetchTimer && prefetchTarget === el) return;
    cancelPrefetch();
    prefetchTarget = el;
    prefetchTimer = setTimeout(() => {
      prefetchTimer = 0;
      prefetchTarget = null;
      prefetchPlayer(el);
    }, delay);
  }

  function prefetchPlayer(el) {
    if (!alive() || !intentCertain || document.hidden || butterflyHidden() || panelMedia || el !== video || !(el instanceof HTMLVideoElement) || !observed.has(el)
        || protectedVideos.has(el) || el.mediaKeys || !visiblePlayer(el) || VesperPlayerSource.blocksPassiveProbe(pageAddress())) return;
    const ended = isCurrentEndedPlayer(el);
    const src = playerSource(el) || (ended ? endedPlayer.binding.src : '');
    const targetPage = pageForPlayer(el);
    const identity = VesperPlayerSource.identity(targetPage);
    if (!identity) return;
    const binding = playback.get(el) || (ended ? endedPlayer.binding : null);
    const current = binding?.src === src && VesperPlayerSource.identity(binding.page) === identity;
    if (!current || el.readyState < 1 || !src || el.duration === Infinity) return;
    const key = `${identity}|${targetPage}|${src}|${binding.generation}`;
    if (prefetchedPlayers.get(el) === key) return;
    prefetchedPlayers.set(el, key);
    const witness = playerFragmentWitness(el, binding);
    const title = titleForPlayer(el, targetPage, current && activePreview?.player !== el);
    activePrefetchCount++;
    void send({ type: 'media-options', prefetch: true, pageUrl: targetPage, multiplePlayers: hasOtherPlayer(el),
      mediaChangedAt: current ? binding.changedAt : mediaChangedAt, title,
      playerPlaying: !el.paused && !el.ended, playerHasMedia: current && (el.readyState >= 1 || el.ended || ended), playerPageUrl: targetPage,
      playerUrl: current ? src : '', playerKey: evidenceKey(el), generation: current ? binding.generation : 0,
      mutedLoop: current && activePreview?.player !== el && isMutedLoop(el, src),
      playerResourceFingerprints: witness?.fingerprints, playerPartialFingerprints: witness?.partial, playerFragmentUrls: witness?.paths,
      workerMediaSource: workerMediaSource(el), serviceWorkerPlayback: serviceWorkerPlayback(el),
      manifestUrl: current && !VesperPlayerSource.http(src) ? declaredManifest(identity,el) : undefined
    }).then(reply => {
      if (!reply?.data?.prefetchSkipped || prefetchedPlayers.get(el) !== key) return;
      const retry = reply.data.retryAfterMs;
      if (Number.isFinite(retry) && retry > 0 && retry <= 15_000 && prefetchRetried.get(el) !== key) {
        prefetchRetried.set(el, key);
        prefetchedPlayers.delete(el);
        schedulePrefetch(el, retry + 100);
      }
    }).finally(() => { activePrefetchCount = Math.max(0, activePrefetchCount - 1); });
  }

  // Most media events stay inside their shadow tree.
  function watchMediaEvents(target) {
    for (const type of ['loadedmetadata', 'loadeddata', 'canplay', 'playing', 'durationchange', 'pause',
      'seeking', 'ended', 'emptied', 'loadstart', 'encrypted']) {
      target.addEventListener(type, onMediaEvent, { capture: true, passive: true, signal });
    }
    target.addEventListener('timeupdate', onMediaEvent, { capture: true, passive: true, signal });
  }

  function onMediaEvent({ type, target: player }) {
    if (!alive() || !(player instanceof HTMLMediaElement)) return;
    if (player.tagName === 'AUDIO' && smartAudioEnabled
        && (type === 'playing' || type === 'loadeddata' || type === 'durationchange')
        && !playerAnchor(player) && admitSmartAudio(player)) {
      consider(player);
      const binding = playback.get(player);
      if (binding) playerInteraction = { id: evidenceKey(player), generation: binding.generation, at: Date.now() };
      schedule();
    }
    if (type === 'timeupdate') {
      // A long playing video can outlive the extension worker or its watch lease.
      // The existing announcement throttle limits renewal to once per minute.
      if (player === video && !player.paused && !player.ended && !document.hidden
          && !butterflyHidden() && !player.mediaKeys && !protectedVideos.has(player))
        announceVideoElement();
      // Playback can continue after its last layout/playing notification.
      // Reconcile on actual playback progress, not polling. For a visible
      // incumbent only inspect cheap source changes, plus an open picker's
      // identity (recycled DOM can change it without emitting a media event).
      const actionable = host?.isConnected && button?.classList.contains('show') && !button.hidden && !button.disabled;
      if (butterflyHidden() || document.hidden || document.fullscreenElement || drag
          || player.tagName !== 'VIDEO' || player.paused || player.readyState < 2) return;
      const now = Date.now();
      if (now - (placementRecoveryAt.get(player) ?? -Infinity) < 750) return;
      placementRecoveryAt.set(player, now);
      if (video === player && actionable) {
        if (pageAddress() !== pageUrl) syncPage();
        const binding = playback.get(player);
        if (!binding || binding.src !== playerSource(player) || binding.srcObject !== player.srcObject
            || panelMedia && VesperPlayerSource.identity(binding.page) !== VesperPlayerSource.identity(pageForPlayer(player))) {
          consider(player);
          schedule();
        }
        return;
      }
      if (!visiblePlayer(player) || advertisementContext(player)) return;
      // A stale visible flag is not evidence that an old player is still on
      // screen. Preserve a live picker or playing incumbent only while visible.
      if (video !== player && video && visiblePlayer(video)
          && (panelMedia || !video.paused && !video.ended
            && actionable)) return;
      consider(player);
      schedule();
      return;
    }
    if (type === 'seeking') {
      if (player === video) announceVideoElement();
      return;
    }
    if (type === 'encrypted') {
      protectedVideos.add(player);
      if (player === video) closePanel();
      consider(player);
      if (smartAudioEnabled && player.tagName === 'AUDIO') schedule();
      return;
    }
    if (type === 'emptied' || type === 'loadstart') {
      resetPlayerSource(player, type);
      return;
    }
    if (type === 'ended') rememberEndedPlayer(player);
    if (type === 'playing' && player === video) {
      endedPlayer = null;
      clearTimeout(endedPlayerTimer);
    }
    consider(player);
    refreshPlayer(player);
    if (type === 'playing') checkButterflyPlacement(player);
    if (player === video && type !== 'ended') schedulePrefetch(player);
  }

  function checkButterflyPlacement(player) {
    // Arm on geometry, not on rendered visibility. A card that is still fading in when playback
    // starts raises no later event, so this single bounded recheck is its only re-evaluation.
    // A recent miss must not disarm it either: the report below is rate limited, recovery is not.
    if (butterflyHidden() || document.hidden
        || document.fullscreenElement || !player.isConnected || player.tagName !== 'VIDEO' || player.readyState < 2
        || !clippedPlayerRect(playerAnchor(player)?.getBoundingClientRect(), 220, 140) || advertisementContext(player)) return;
    const shown = () => video === player && host?.isConnected && button?.classList.contains('show');
    if (shown()) return;
    clearTimeout(placementTimer);
    const time = player.currentTime;
    // Two bounded looks, then nothing. The early one keeps a short fade from leaving the control
    // absent for a second; the one at 900 ms is the original check and may also report.
    const recheck = final => {
      placementTimer = 0;
      if (!alive() || butterflyHidden() || document.hidden || document.fullscreenElement
          || !player.isConnected || player.readyState < 2 || shown()) return;
      if (visiblePlayer(player, 220, 140)) {
        if (!panelMedia && !manualPlayer && !drag && !advertisementContext(player)) {
          consider(player);
          selectPlayer(true);
          if (shown()) return;
        }
        if (final) {
          // Only feeds report. Elsewhere the model may correctly prefer another player or abstain.
          if (!feedPage || player.paused || player.currentTime <= time || Date.now() - lastPlacementFailure < 30_000) return;
          lastPlacementFailure = Date.now();
          void reportMediaFailure('placement', 'butterfly-missing', { player, generation: playback.get(player)?.generation, caseId: globalThis.crypto?.randomUUID?.(),
            attempt: globalThis.crypto?.randomUUID?.() },
            { state: video === player ? 'hidden' : video ? 'different-player' : 'unattached' });
          return;
        }
      }
      if (!final) placementTimer = setTimeout(recheck, 650, true);
    };
    placementTimer = setTimeout(recheck, 250, false);
  }

  function resetPlayerSource(player, type) {
    if (type === 'loadstart' && panelMedia?.player === player && panelMedia.generation && matchesPickerPlayer(panelMedia)) {
      announceVideoElement();
      return;
    }
    protectedVideos.delete(player);
    if (!nearby.has(player) && player !== video && playback.get(player) === undefined) {
      // The first loadstart can be the only event before steady playback; the
      // newly observed player must reach selection without waiting for scroll.
      if (type === 'loadstart') { consider(player); refreshPlayer(player); }
      return;
    }
    const page = pageForPlayer(player);
    const keepPreview = activePreview?.player === player && watchPreviewCurrent(activePreview);
    mediaLedger.playback({ key: evidenceKey(player), scope: location.origin,
      pageUrl: page, mediaUrl: playerSource(player),
      stableId: VesperPlayerSource.identity(page) || '', event: type });
    if (type === 'loadstart') {
      playback.delete(player);
      if (activePreview?.player === player && !keepPreview) activePreview = null;
      if (player === video) {
        mediaChangedAt = Date.now();
        if (!keepPreview) retainedPickerDraft = null;
      }
      if (panelMedia?.player === player && !(keepPreview && panelMedia.preview)) {
        retainedPickerDraft = null;
        if (!holdDiscoveryReload(player, page)) closePanel();
      }
      if (endedPlayer?.player === player) {
        endedPlayer = null;
        clearTimeout(endedPlayerTimer);
      }
      consider(player);
      refreshPlayer(player);
    } else if (isCurrentEndedPlayer(player)) {
      playback.set(player, endedPlayer.binding);
    } else {
      if (activePreview?.player === player && playback.has(player))
        activePreview = { ...activePreview, binding: playback.get(player) };
      playback.delete(player);
      if (panelMedia?.player === player && !(keepPreview && panelMedia.preview)) {
        retainedPickerDraft = null;
        if (!holdDiscoveryReload(player, page)) closePanel();
      }
    }
    if (player !== video) return;
    if (type === 'emptied') {
      mediaChangedAt = Date.now();
      schedule();
    }
    if (!panelMedia && receiptTimer) closePanel();
  }
  watchMediaEvents(document);

  // the butterfly

  // "1:23", "01:23:45" or plain seconds -> seconds. Empty or nonsense -> null (the field's default applies).
  function parseClock(text) {
    const value = String(text || '').trim();
    if (!value) return null;
    if (!/^\d+(?::[0-5]?\d){0,2}(?:\.\d+)?$/.test(value)) return null;
    const parts = value.split(':').map(Number);
    if (parts.some(part => !Number.isFinite(part))) return null;
    return parts.reduce((total, part) => total * 60 + part, 0);
  }
  function clockText(seconds) {
    const tenths = Math.max(0, Math.round(seconds * 10));
    const total = Math.floor(tenths / 10);
    const fraction = tenths % 10;
    const h = Math.floor(total / 3600), m = Math.floor(total % 3600 / 60), s = total % 60;
    const secondsText = String(s).padStart(2, '0') + (fraction ? `.${fraction}` : '');
    return (h ? `${h}:${String(m).padStart(2, '0')}` : String(m)) + ':' + secondsText;
  }

  function clipAvailability(option, seconds, live = false) {
    if (live) return { available: false, reason: "Trim isn't available for live streams." };
    if (!Number.isFinite(seconds) || seconds < 0.1 || seconds > 31_536_000)
      return { available: false, reason: 'Trim needs a known media length.' };
    if (option?.canClip !== true)
      return { available: false, reason: "This format can't be trimmed. Choose another format." };
    return { available: true, reason: option.clipUsesWholeFile
      ? String(option.container || '').toLowerCase() === 'webm' ? 'Downloads the full video, then cuts at keyframe and frame boundaries; the range may shift.'
        : seconds > 1200 ? 'Downloads the full video, then trims it on your PC.' : ''
      : 'The cut follows segment boundaries and may shift slightly.' };
  }

  function element(tag, className, text = '') {
    const el = document.createElement(tag);
    if (className) el.className = className;
    if (text) el.textContent = text;
    if (tag === 'button') el.type = 'button';
    return el;
  }

  function build(atlasUrl) {
    host = document.createElement('div');
    host.dataset.vesperPlayer = '';
    // Protect our host from broad page CSS without changing any website element.
    host.style.cssText = 'all:initial!important;display:block!important;position:fixed!important;z-index:2147483647!important;inset:0 auto auto 0!important;width:0!important;height:0!important;margin:0!important;padding:0!important;border:0!important;overflow:visible!important;background:none!important;pointer-events:none!important;';
    root = host.attachShadow({ mode: 'closed' });
    const style = element('style');
    style.textContent = VesperTheme.css + `
        :host{all:initial}
        *{box-sizing:border-box;font-family:'Segoe UI',system-ui,sans-serif}
        .fly{position:fixed;left:0;top:0;width:${FLY_SIZE}px;height:${FLY_SIZE}px;border-radius:6px;border:0;background:none;display:flex;
          align-items:center;justify-content:center;cursor:pointer;padding:0;opacity:0;pointer-events:none;
          transition:opacity .18s ease;touch-action:none}
        .fly.dragging{cursor:grabbing}
        .fly[hidden]{display:none}.fly.show,.fly:focus-visible{opacity:1;pointer-events:auto}
        .fly canvas{transition:translate 160ms ease-out}.fly:hover canvas{translate:0 -2px}
        @media (prefers-reduced-motion:reduce){.fly canvas{transition:none}.fly:hover canvas{translate:none}}
        .fly:focus-visible{outline:2px solid #fffbee;outline-offset:2px;box-shadow:0 0 0 4px #1f3d2b;border-radius:8px}
        .fly canvas{width:100%;height:100%;pointer-events:none;filter:drop-shadow(0 1px 2px #0008)}
        .fly-fallback{display:grid;place-items:center;width:29px;height:29px;border-radius:7px;
          background:var(--green);color:#fffbee;font-size:19px;pointer-events:none}
        .fly.companion-ready .fly-fallback{display:none}
        .panel{position:fixed;width:340px;max-width:calc(100vw - 16px);max-height:min(630px,calc(100vh - 16px));
          background:var(--surface);color:var(--text);border:1px solid var(--border);border-radius:10px;display:none;
          box-shadow:0 7px 22px #0003;overflow-x:hidden;overflow-y:auto;font-size:13px;transform-origin:top right}
        .panel.show{display:block;pointer-events:auto;animation:picker-open .16s ease-out}
        .panel.show[inert]{pointer-events:none}
        @keyframes picker-open{from{opacity:0;transform:translateY(-4px)}to{opacity:1;transform:none}}
        .receipt{position:fixed;max-width:calc(100vw - 16px);padding:6px 10px;border-radius:7px;border:1px solid var(--border);
          background:var(--surface);color:var(--sage);box-shadow:0 3px 10px #0003;font-size:12px;line-height:1.4;
          pointer-events:none;opacity:0;transform:translateX(4px);transition:opacity .16s ease,transform .16s ease-out}
        .receipt.show{opacity:1;transform:none}
        :host([data-vesper-still]) :is(.fly,.panel.show,.receipt){animation:none;transition:none}
        :host([data-vesper-still]) .receipt{transform:none}
        .head{display:flex;gap:10px;min-width:0;padding:13px 12px;border-bottom:1px solid var(--border);align-items:center;background:var(--paper)}
        .head>div:nth-child(2){flex:1 1 auto;min-width:0;overflow:hidden}
        .thumb{width:64px;height:41px;border-radius:6px;background:var(--wash) center/cover;flex:none}
        .audio-thumb{width:41px;display:grid;place-items:center;font-size:21px;line-height:1;color:var(--muted)}
        .t{display:-webkit-box;-webkit-box-orient:vertical;-webkit-line-clamp:2;font:600 14px/1.25 Georgia,serif;
          overflow:hidden;overflow-wrap:anywhere}.d{font-size:11px;color:var(--muted);margin-top:3px;overflow-wrap:anywhere}
        .x{flex:none;margin-left:auto;border:0;background:none;font-size:18px;color:var(--muted);cursor:pointer;align-self:flex-start;padding:0 2px}
        .source-back{display:inline-flex;align-items:center;gap:5px;width:max-content;border:0;background:transparent;color:var(--muted);font:inherit;font-size:11px;font-weight:600;line-height:1.3;cursor:pointer;padding:2px 0 0}.source-back:hover,.source-back:focus-visible{color:var(--ink)}
        .output{display:flex;flex-wrap:wrap;min-width:0;justify-content:flex-end;align-items:center;gap:8px;padding:8px 12px 0;color:var(--muted);font-size:11px}
        .clip{box-sizing:border-box;display:grid;gap:9px;width:calc(100% - 16px);margin:8px 8px 0;padding:10px 11px;
          border:1px solid var(--border);border-radius:8px;background:var(--surface);font-size:12px;color:var(--text)}
        .clip:not(.expanded){gap:0;padding:5px 10px}
        .clip[hidden],.clip .fields[hidden],.hint[hidden]{display:none}
        .clip .fields{display:grid;gap:8px;width:100%}
        .clip .trim-values{display:flex;align-items:center;gap:10px;width:100%}
        .clip .trim-value{display:grid;grid-template-columns:minmax(0,1fr) minmax(64px,92px);flex:1 1 0;min-width:0;gap:7px;align-items:center;color:var(--muted);font-size:11px}
        .clip .trim-value input{box-sizing:border-box;width:100%;min-width:0;border:1px solid var(--border);border-radius:6px;background:var(--surface);color:var(--text);font:inherit;padding:5px 7px;text-align:center}
        .clip .trim-range{--range-start:0%;--range-end:100%;position:relative;width:100%;height:28px;touch-action:none;
          background:linear-gradient(to right,var(--border) 0,var(--border) var(--range-start),var(--green) var(--range-start),var(--green) var(--range-end),var(--border) var(--range-end),var(--border) 100%) center/100% 4px no-repeat}
        .clip .trim-range input[type=range]{position:absolute;inset:0;width:100%;height:100%;margin:0;appearance:none;background:transparent;pointer-events:none;accent-color:var(--green)}
        .clip .trim-range input[type=range]::-webkit-slider-runnable-track{height:4px;background:transparent}
        .clip .trim-range input[type=range]::-webkit-slider-thumb{appearance:none;width:16px;height:16px;margin-top:-6px;border:2px solid var(--green);border-radius:50%;background:var(--surface);pointer-events:auto;cursor:ew-resize}
        .clip .trim-range input[type=range]:focus-visible::-webkit-slider-thumb{outline:2px solid var(--text);outline-offset:2px}
        .clip input[type=checkbox]{accent-color:var(--green);margin:0}
        .clip>label{display:flex;gap:8px;align-items:center;min-height:20px;font-weight:600}
        .clip-error{color:var(--red);font-size:11px}
        .clip-note{color:var(--muted);font-size:11px;line-height:1.35}
        small.hint{display:block;padding:4px 12px 0;color:var(--muted);font-size:11px}
        .hint.bad{color:var(--red)}
        .collection-browse{flex:none;margin-right:auto}
        .output[hidden]{display:none}
        :is(.output,.audio-track) select{max-width:100%;min-width:0;border:1px solid var(--border);border-radius:6px;background:var(--surface);color:var(--text);
          color-scheme:inherit;padding:4px 6px;font:inherit;cursor:pointer}
        .list{min-width:0;padding:7px 8px}.opt{display:flex;gap:8px;align-items:center;width:100%;min-width:0;min-height:43px;border:1px solid transparent;
          background:none;text-align:left;padding:7px 8px;border-radius:7px;cursor:pointer;font-size:13px;color:var(--text)}
        .opt:hover,.opt[aria-checked=true]{background:var(--wash)}
        .opt[aria-checked=true]{border-color:var(--border)}
        .opt>span:nth-child(2){flex:1 1 auto;min-width:0;overflow-wrap:anywhere}
        .opt b{font-weight:600}.opt small{display:block;color:var(--muted);font-size:11px;margin-top:2px}
        .icon{width:14px;flex:none;color:var(--sage);text-align:center}
        .icon.best{color:var(--gold)}.icon.balanced{color:var(--blue)}.icon.audio{color:var(--violet)}
        .kind{flex:none;max-width:35%;overflow:hidden;text-overflow:ellipsis;font-size:10px;color:var(--sage);padding:2px 4px;border-radius:4px;background:var(--wash);margin-left:auto}
        .tick{width:13px;flex:none;color:var(--sage)}
        .more{display:block;width:calc(100% - 16px);margin:8px 8px 0;font-size:12px;min-height:32px}
        .languages summary{box-sizing:border-box;list-style:none;text-align:center}
        .languages summary::-webkit-details-marker{display:none}
        .languages summary::after{content:' ▾'}
        .languages[open] summary::after{content:' ▴'}
        .language-fields{display:grid;gap:8px;padding:3px 12px 12px;font-size:12px}
        .audio-track{display:grid;grid-template-columns:auto minmax(0,1fr);align-items:center;gap:8px}
        .subtitle-choice{display:flex;align-items:flex-start;gap:8px;overflow-wrap:anywhere}
        .subtitle-choice[hidden],.language-fields .hint[hidden]{display:none}
        .subtitle-choice input{flex:none;margin:2px 0 0;accent-color:var(--green)}
        .subtitle-choice:has(input:disabled){color:var(--muted)}
        .language-fields small.hint{padding:0 0 0 21px}
        .foot{display:flex;gap:8px;align-items:center;justify-content:flex-end;padding:10px 12px;border-top:1px solid var(--border);
          position:sticky;bottom:0;background:var(--surface)}
        .picker-foot{margin-top:8px}
        .msg{padding:14px;font-size:12.5px;line-height:1.45}.msg.bad{color:var(--red)}
        .link{border:0;background:none;color:var(--blue);text-decoration:underline;cursor:pointer;font-size:12.5px;padding:0}
    `;
    button = element('button', 'fly');
    button.title = 'Download media with VESPER (Alt+Shift+V · Shift+Click for quick download)';
    button.setAttribute('aria-label', button.title);
    button.setAttribute('aria-expanded', 'false');
    const fallback = element('span', 'fly-fallback', '↓');
    fallback.setAttribute('aria-hidden', 'true');
    button.append(fallback);
    companion = VesperCompanion.create(button, atlasUrl, still());
    host.toggleAttribute('data-vesper-still', still());
    panel = element('div', 'panel');
    panel.setAttribute('role', 'dialog');
    panel.setAttribute('aria-label', 'VESPER download options');
    receipt = element('div', 'receipt');
    receipt.setAttribute('role', 'status');
    root.append(style, button, panel, receipt);
    button.addEventListener('pointerenter', () => {
      if (alive() && video && !panel?.classList.contains('show')) prefetchPlayer(video);
    }, { passive: true, signal });
    button.addEventListener('click', (e) => {
      e.preventDefault();
      e.stopPropagation();
      if (suppressDragClick && e.detail !== 0) {
        suppressDragClick = false;
        clearTimeout(suppressDragClickTimer);
        suppressDragClickTimer = 0;
        return;
      }
      if (!video) return;
      if (e.shiftKey) void quickDownload();
      else void togglePanel();
    }, { signal });
    // Feed players often handle pointer/mouse events on a common ancestor.
    // Do not let interaction with our overlay toggle their playback controls.
    for (const type of ['pointerdown','pointerup','mousedown','mouseup','click','dblclick'])
      root.addEventListener(type, e => e.stopPropagation(), { signal });
    button.draggable = false;
    button.addEventListener('pointerdown', startDrag, { signal });
    button.addEventListener('pointermove', moveDrag, { signal });
    button.addEventListener('pointerup', finishDrag, { signal });
    button.addEventListener('pointercancel', finishDrag, { signal });
    button.addEventListener('lostpointercapture', finishDrag, { signal });
    button.addEventListener('focus', updateFlyVisibility, { signal });
    button.addEventListener('blur', () => {
      updateFlyVisibility();
      holdMissingPreview();
    }, { signal });
    root.addEventListener('keydown', (e) => {
      if (e.key === 'Escape' && panel.classList.contains('show')) {
        e.stopPropagation();
        closePanel();
        button.focus();
      }
    }, { signal });
    unwatchTheme = VesperTheme.watch(host);
    mount();
  }

  function mount() {
    const fullscreen = fullscreenTarget();
    const parent = fullscreen && !(fullscreen instanceof HTMLVideoElement) ? fullscreen : document.documentElement;
    if (host.parentElement !== parent) parent.appendChild(host);
  }
  document.addEventListener('fullscreenchange', () => {
    if (!alive()) return;
    pointer = null;
    lastPointerPosition = null;
    button?.blur();
    stopFullscreenIdle();
    fullscreenPlayer = false;
    if (host) mount();
    selectPlayer();
    if (smartAudioEnabled || audioPerchHost) updateAudioPerches();
  }, { passive: true, signal });
  document.addEventListener('visibilitychange', () => {
    if (!alive()) return;
    if (document.hidden) { stopFullscreenIdle(); clearAudioPerches(); }
    else if (fullscreenPlayer) wakeFullscreen();
    updateFlyVisibility();
  }, { signal });
  function editableShortcutTarget(event) {
    const target = event.composedPath?.()[0] || event.target;
    return target instanceof Element && (target.matches('input,textarea,select') || target.isContentEditable);
  }

  document.addEventListener('keydown', e => {
    if (!alive() || !e.altKey || !e.shiftKey || e.key.toLowerCase() !== 'v' || e.repeat || extensionPaused || editableShortcutTarget(e)) return;
    const fullscreen = fullscreenTarget();
    if (fullscreen instanceof HTMLVideoElement && fullscreen === video) {
      // Chrome sends pointer input to the native fullscreen video. Open the
      // picker on the same player after an explicit shortcut leaves fullscreen.
      e.preventDefault();
      const media = { player: video, playerState: pickerPlayerState(video),
        playerKey: evidenceKey(video), generation: playback.get(video)?.generation || 0 };
      void document.exitFullscreen().then(() => {
        if (!alive() || video !== media.player || !matchesPickerPlayer(media)) return;
        mount();
        place();
        openMediaIntent({ player: video, playerKey: media.playerKey, generation: media.generation,
          expectedState: media.playerState, reason: 'shortcut' });
      }).catch(() => {});
      return;
    }
    const perched = perch && !button?.hidden && !button?.disabled && video ? video : null;
    if (openMediaIntent({
      player: perched,
      playerKey: perched ? evidenceKey(perched) : '',
      generation: perched ? (playback.get(perched)?.generation || 0) : 0,
      reason: 'shortcut'
    })) e.preventDefault();
  }, { signal });

  function attach(el, continuous = false) {
    if (video === el && host) {
      clearTimeout(previewExitTimer);
      previewExitTimer = previewRemovedAt = 0;
      place(continuous);
      return;
    }
    const switching = Boolean(video);
    if (switching) movedPerch = null;
    clearLayoutGrace();
    cancelPrefetch();
    if (video && video !== el) retainedPickerDraft = null;
    clearTimeout(previewExitTimer);
    previewExitTimer = previewRemovedAt = 0;
    if (drag) finishDrag({ pointerId: drag.id });
    closePanel();
    resize.disconnect();
    video = el;
    if (activePreview?.player !== el) activePreview = null;
    // A preview can start under a stationary cursor before the overlay's
    // pointer listener exists. Bind its card while the player is still alive.
    if (!activePreview && el.tagName === 'VIDEO' && el.matches?.(':hover') && !fullscreenTarget()) {
      const preview = cardPreview(el);
      if (preview?.watchLink && preview.player === el) activePreview = preview;
    }
    if (!host) {
      try { build(chrome.runtime.getURL('icons/vesper-companion-atlas.png')); }
      catch (error) { if (!VesperTheme.contextGone(error)) throw error; retire(); return; }
    }
    button.title = 'Download media with VESPER (Alt+Shift+V · Shift+Click for quick download)';
    button.setAttribute('aria-label', button.title);
    resize.observe(playerAnchor(el) || el);
    companion?.scheduleIdle(idleContext);
    if (!listening) {
      listening = true;
      document.addEventListener('pointermove', onPointer, { passive: true, capture: true, signal });
      document.addEventListener('pointerleave', clearPointer, { passive: true, signal });

    }
    place(continuous, switching);
    schedulePrefetch(el);
  }

  function losePlayer() { detach(); }

  function detach(preservePickerDraft = false) {
    cancelPrefetch();
    if (!preservePickerDraft) retainedPickerDraft = null;
    manualPlayer = null;
    listening = false;
    activePreview = null;
    companion?.stopIdle();
    stopFullscreenIdle();
    fullscreenPlayer = false;
    drag = null;
    clearTimeout(previewExitTimer);
    clearLayoutGrace();
    previewExitTimer = previewRemovedAt = 0;
    closePanel();
    resize.disconnect();
    unwatchTheme?.(); unwatchTheme = null;
    document.removeEventListener('pointermove', onPointer, true);
    document.removeEventListener('pointerleave', clearPointer);

    cancelAnimationFrame(frame);
    frame = 0;
    perch = null;
    video = null;
    movedPerch = null;

    companion?.dispose();
    companion = null;
    host?.remove(); host = root = button = panel = receipt = null;
  }

  function pickerTransitionRect(player) {
    // Some players briefly hide their video element when the pointer leaves the
    // controls. An explicit picker is already bound to a concrete source.
    // Never use this exception to select an invisible player automatically.
    if (!perch || !panelMedia || panelMedia.player !== player || !panelMedia.generation
        || !panel?.classList.contains('show') || player.readyState < 1
        || intersecting.get(player) === false || document.fullscreenElement
        || panelMedia.documentIdentity !== VesperPlayerSource.identity(pageAddress())
        || playback.get(player)?.generation !== panelMedia.generation
        || playerSource(player) !== panelMedia.src || !panelMedia.src
        || activePreview && activePreview.key !== panelMedia.targetKey) return null;
    const style = getComputedStyle(player);
    if (style.opacity !== '0' || style.visibility !== 'visible' || style.display === 'none'
        || hiddenPlayerContainer(player)) return null;
    return clippedPlayerRect(player.getBoundingClientRect());
  }

  function place(continuous = false, switching = false) {
    if (!alive()) return;
    if (!video) { if (host) detach(); return; }
    if (host?.isConnected === false) mount();
    const fullscreen = fullscreenTarget();
    if (activePreview?.watchLink && previewMissing() && !watchPreviewInView(activePreview)) return losePlayer();
    const held = holdMissingPreview();
    // Keep the current perch through a brief layout transition while the player is still on screen.
    const rect = !held && video.isConnected && (
      (manualPlayer === video ? visiblePlayer(video, 110, 70)
        : visiblePlayer(video) || (perch && !switching && visiblePlayer(video, 88, 64)))
      || pickerTransitionRect(video));
    if (rect) clearLayoutGrace();
    // Presentation is allowed to outlive the old player for one scroll-settle
    // window. Acquisition is not: close the old picker and disable the button.
    if (!rect && !held && scrollSettleTimer && perch && !fullscreen && !fullscreenPlayer
        && !butterflyHidden() && !document.hidden) {
      if (panelMedia) closePanel();
      // Social feeds can recycle a video into an image-only card while scrolling.
      // Never show the old perch in empty space during that transition.
      button.hidden = VesperPlayerSource.isSocialFeedSite(pageAddress());
      button.disabled = true;
      updateFlyVisibility();
      return;
    }
    button.disabled = false;
    if (held || (!rect && !switching && !fullscreen && !fullscreenPlayer
        && !VesperPlayerSource.isSocialFeedSite(pageAddress()) && holdPlayerLayout())) {
      // A detached inline video cannot supply geometry. Follow the verified
      // card, never leave a clickable perch above a different scrolled card.
      if (held && activePreview?.watchLink && activePreview.perchOffset) {
        const bounds = activePreview.card.getBoundingClientRect();
        const { x: dx, y: dy } = activePreview.perchOffset;
        const x = bounds.left + dx, y = bounds.top + dy;
        if (x < 0 || y < 0 || x + FLY_SIZE > innerWidth || y + FLY_SIZE > innerHeight
            || dx < -FLY_SIZE || dy < -FLY_SIZE || x >= bounds.right || y >= bounds.bottom)
          return losePlayer();
        if (x !== perch.x || y !== perch.y) {
          perch = { ...perch, x, y };
          companion.setPerch(x, y, perch.faceLeft, false, { continuous: true, immediate: true });
        }
      }
      button.hidden = false;
    } else if (!video.isConnected) {
      if (!perch || !panelMedia || !panel?.classList.contains('show')) return losePlayer();
      button.hidden = true;
    } else {
      button.hidden = !rect || !!fullscreen && (fullscreen instanceof HTMLVideoElement
        || fullscreen instanceof HTMLIFrameElement || !containsPlayer(fullscreen, video));
      if (button.hidden) {
        if (!rect && !fullscreen && !fullscreenPlayer && !butterflyHidden()) return losePlayer();
        fullscreenPlayer = false;
        stopFullscreenIdle();
        perch = null;
        closePanel();
        updateFlyVisibility();
        return;
      }
      const watchingFullscreen = Boolean(fullscreen) || fillsFullscreen(rect);
      if (watchingFullscreen !== fullscreenPlayer) {
        fullscreenPlayer = watchingFullscreen;
        if (watchingFullscreen) wakeFullscreen();
        else stopFullscreenIdle();
      }
      perch = playerPerch(rect, fullscreenPlayer);
      if (!perch) {
        button.hidden = true;
        updateFlyVisibility();
        closePanel();
        return;
      }
      if (activePreview?.watchLink && activePreview.player === video && !fullscreenPlayer) {
        const bounds = activePreview.card.getBoundingClientRect();
        activePreview.perchOffset = { x: perch.x - bounds.left, y: perch.y - bounds.top };
      }
      companion.setPerch(perch.x, perch.y, perch.faceLeft, fullscreenPlayer, { continuous, immediate: switching || !!drag?.moved });
    }
    if (!perch) return losePlayer();
    const { x, y, faceLeft } = perch;
    updateFlyVisibility();
    if (panel.classList.contains('show')) {
      const left = faceLeft ? x + FLY_SIZE - panel.offsetWidth : x;
      panel.style.left = `${Math.max(8, Math.min(left, innerWidth - panel.offsetWidth - 8))}px`;
      panel.style.top = `${Math.max(8, Math.min(y + FLY_SIZE + 5, innerHeight - panel.offsetHeight - 8))}px`;
    }
    if (receiptTimer) {
      const left = x - receipt.offsetWidth - 8;
      const beside = left >= 8;
      receipt.style.left = `${beside ? left : Math.max(8, x + FLY_SIZE - receipt.offsetWidth)}px`;
      receipt.style.top = `${Math.max(8, beside ? y + (FLY_SIZE - receipt.offsetHeight) / 2 : y + FLY_SIZE + 5)}px`;
    }
  }

  function holdPlayerLayout() {
    if (!perch || !video.isConnected || !clippedPlayerRect(playerAnchor(video)?.getBoundingClientRect(), 88, 64)) return false;
    if (layoutLostAt === null) {
      layoutLostAt = Date.now();
      layoutGraceTimer = setTimeout(schedule, PLAYER_LAYOUT_GRACE);
    }
    return Date.now() - layoutLostAt < PLAYER_LAYOUT_GRACE;
  }

  function clearLayoutGrace() {
    clearTimeout(layoutGraceTimer);
    layoutGraceTimer = 0;
    layoutLostAt = null;
  }

  function fillsFullscreen(rect) {
    const fillsWidth = rect.left <= 8 && rect.right >= innerWidth - 8;
    const fillsHeight = rect.top <= 8 && rect.bottom >= innerHeight - 8;
    if (!fillsWidth || !fillsHeight) return false;
    const display = window.screen;
    // The parent can fullscreen a cross-origin iframe without setting fullscreenElement inside it.
    if (VesperPlayerSource.isSocialFeedSite(pageAddress())) return false;
    if (display && Math.abs(display.width - innerWidth) <= 8 && Math.abs(display.height - innerHeight) <= 8) return true;
    for (let node = video, depth = 0; node && depth < 6; node = composedParent(node), depth++) {
      if (getComputedStyle(node).position === 'fixed') return true;
    }
    return false;
  }

  function audioPlacementRect(anchor, rect) {
    // A small play button can sit inside an invisible cover-sized click target.
    // Place outside that target instead of covering another part of the cover.
    let bounds = rect;
    for (let node = anchor, depth = 0; node && depth < 4 && node !== document.body; node = node.parentElement, depth++) {
      const style = getComputedStyle(node);
      if (style.pointerEvents === 'none' || !(style.position === 'absolute' || style.position === 'fixed'
          || node.matches?.('button,a[href],[role="button"]'))) continue;
      const box = node.getBoundingClientRect();
      if (box.left > bounds.left || box.top > bounds.top || box.right < bounds.right || box.bottom < bounds.bottom
          || box.width > Math.min(640, innerWidth * 0.75) || box.height > Math.min(640, innerHeight * 0.75)) continue;
      bounds = box;
    }
    return bounds;
  }

  function audioPerchClear(x, y, size) {
    if (document.querySelector?.('dialog:modal')) return false;
    for (const dx of [6, size / 2, size - 6]) for (const dy of [6, size / 2, size - 6]) {
      const stack = document.elementsFromPoint?.(x + dx, y + dy) || [];
      if (stack.some(el => el !== host && el !== audioPerchHost
          && el.closest?.('button,a[href],input,select,textarea,[role="button"],dialog,[popover]:popover-open,[role="dialog"]'))) return false;
    }
    return true;
  }

  function playerPerch(rect, fullscreen) {
    if (movedPerch) {
      // Bind manual positions to the *unclipped* element box. A clipped rect
      // changes as the page scrolls and otherwise makes the butterfly jump.
      const anchor = (playerAnchor(video) || video).getBoundingClientRect();
      const width = anchor.right - anchor.left - FLY_SIZE;
      const height = anchor.bottom - anchor.top - FLY_SIZE;
      const x = Math.max(8, Math.min(anchor.left + width * movedPerch.x, innerWidth - FLY_SIZE - 8));
      const y = Math.max(8, Math.min(anchor.top + height * movedPerch.y, innerHeight - FLY_SIZE - 8));
      if (video.tagName !== 'AUDIO' || audioPerchClear(x,y,FLY_SIZE)) return { x, y, faceLeft: movedPerch.x > 0.5 };
    }
    if (video.tagName === 'AUDIO') {
      const anchor = playerAnchor(video);
      const bounds = audioPlacementRect(anchor, rect);
      const corners = [{x:bounds.right-FLY_SIZE-10,faceLeft:true},{x:bounds.left+10,faceLeft:false}];
      const candidates = [
        ...corners.map(p=>({...p,y:bounds.top-FLY_SIZE-4})),
        ...corners.map(p=>({...p,y:bounds.bottom+4})),
        {x:bounds.right+4,y:bounds.top,faceLeft:true},
        {x:bounds.left-FLY_SIZE-4,y:bounds.top,faceLeft:false}
      ];
      return candidates.find(({x,y})=>x>=4&&y>=4&&x+FLY_SIZE<=innerWidth-4
        && y+FLY_SIZE<=innerHeight-4&&audioPerchClear(x,y,FLY_SIZE)) || null;
    }
    const preview = activePreview?.player === video && !fullscreen;
    const right = { x: rect.right - FLY_SIZE - 10, faceLeft: true };
    const left = { x: rect.left + 10, faceLeft: false };
    const corners = preview ? [left, right] : [right, left];
    const clear = (x, y) => y >= 4 && ![8, FLY_SIZE / 2, FLY_SIZE - 8].some(offset =>
      (document.elementsFromPoint?.(x + offset, y + FLY_SIZE / 2) || [])
        .some(el => {
          if (el === host || el === video) return false;
          const control = el.closest?.('button, a[href], input, [role="button"]');
          if (!control || control === host || control.contains?.(video)) return false;
          return true;
        }));
    const border = Math.abs(video.getBoundingClientRect().top - rect.top) < 2;
    const positions = fullscreen || !border ? [rect.top + 8] : [rect.top - VesperCompanion.footY, rect.top + 8];
    if (rect.bottom - rect.top >= 180) positions.push(rect.top + 56);
    for (const y of positions) {
      const corner = corners.find(({ x }) => clear(x, y));
      if (corner) return { ...corner, y };
    }
    const middle = rect.top + (rect.bottom - rect.top - FLY_SIZE) / 2;
    const side = corners.find(({ x }) => clear(x, middle));
    if (side) return { ...side, y: middle };
    return { ...corners[0], y: rect.top + 8 };
  }

  function startDrag(e) {
    if (e.button !== 0 || !e.isPrimary || !perch || !video) return;
    suppressDragClick = false;
    clearTimeout(suppressDragClickTimer);
    suppressDragClickTimer = 0;
    const box = button.getBoundingClientRect();
    drag = { id: e.pointerId, player: video, x: e.clientX, y: e.clientY,
      grabX: e.clientX - box.left, grabY: e.clientY - box.top, moved: false };
    button.setPointerCapture(e.pointerId);
  }

  function dragPerch(rect, x, y, grabX, grabY) {
    // A manual perch can occupy any visible free space, not only 44px outside
    // the player's rectangle. The viewport clamp keeps the control clickable.
    const left = Math.max(8, Math.min(x - grabX, innerWidth - FLY_SIZE - 8));
    const top = Math.max(8, Math.min(y - grabY, innerHeight - FLY_SIZE - 8));
    return {
      x: (left - rect.left) / Math.max(1, rect.right - rect.left - FLY_SIZE),
      y: (top - rect.top) / Math.max(1, rect.bottom - rect.top - FLY_SIZE)
    };
  }

  function moveDrag(e) {
    if (drag?.id !== e.pointerId || drag.player !== video) return;
    if (!drag.moved && Math.hypot(e.clientX - drag.x, e.clientY - drag.y) < 5) return;
    const rect = manualPlayer === video ? visiblePlayer(video, 110, 70) : visiblePlayer(video);
    if (!rect) return;
    drag.moved = true;
    drag.lastX = e.clientX;
    drag.lastY = e.clientY;
    button.classList.add('dragging');
    movedPerch = dragPerch((playerAnchor(video) || video).getBoundingClientRect(), e.clientX, e.clientY, drag.grabX, drag.grabY);
    place(true);
  }

  function dropTarget(x, y) {
    if (!Number.isFinite(x) || !Number.isFinite(y)) return null;
    let closest = null, bestDistance = 68;
    for (const player of nearby) {
      if (player === video || !player.isConnected) continue;
      const fullscreen = fullscreenTarget();
      if (fullscreen && !containsPlayer(fullscreen, player)) continue;
      if (player.readyState < 1 && !playerSource(player)) continue;
      const rect = visiblePlayer(player, 110, 70);
      if (!rect) continue;
      const dx = Math.max(rect.left - x, x - rect.right, 0);
      const dy = Math.max(rect.top - y, y - rect.bottom, 0);
      const distance = Math.hypot(dx, dy);
      if (distance < bestDistance) { closest = player; bestDistance = distance; }
    }
    return closest;
  }

  function finishDrag(e) {
    if (drag?.id !== e.pointerId) return;
    const last = drag;
    suppressDragClick = last.moved;
    clearTimeout(suppressDragClickTimer);
    suppressDragClickTimer = last.moved ? setTimeout(() => {
      suppressDragClick = false;
      suppressDragClickTimer = 0;
    }, 300) : 0;
    drag = null;
    button?.classList.remove('dragging');
    if (last.moved && e.type !== 'pointercancel') {
      const x = Number.isFinite(e.clientX) ? e.clientX : last.lastX;
      const y = Number.isFinite(e.clientY) ? e.clientY : last.lastY;
      const next = dropTarget(x, y);
      if (next && visiblePlayer(next, 110, 70)) {
        movedPerch = dragPerch((playerAnchor(next) || next).getBoundingClientRect(), x, y, last.grabX, last.grabY);
        manualPlayer = next;
        attach(next); // The companion animates the flight unless reduced motion is on.
      } else manualPlayer = video;
    }
    updateFlyVisibility();
  }

  // A bounded scan must reach the players nearest the reader. Insertion order lists the oldest
  // first, so a long session spent the whole allowance on cards far above the viewport.
  function recentPlayers(players, limit) {
    if (players.size <= limit) return players;
    // Keep only a bounded window even on very long feeds.
    const recent = new Array(limit);
    let count = 0;
    for (const player of players) recent[count++ % limit] = player;
    const start = count % limit;
    return recent.slice(start).concat(recent.slice(0, start));
  }

  // One lightweight shared root and one existing picker, not a resolver per track.
  const AUDIO_PERCH_SIZE = 36, MAX_AUDIO_PERCHES = 24;
  function clearAudioPerches() {
    audioPerches.clear();
    audioPerchHost?.remove();
    audioPerchHost = audioPerchRoot = null;
  }

  function audioPerchPosition(rect, used, clear, width = innerWidth, height = innerHeight, size = AUDIO_PERCH_SIZE) {
    const candidates = [
      {x:rect.right+3,y:(rect.top+rect.bottom-size)/2},
      {x:rect.right-size,y:rect.top-size-3},
      {x:rect.left-size-3,y:(rect.top+rect.bottom-size)/2},
      {x:rect.right-size,y:rect.bottom+3}
    ];
    return candidates.find(p => p.x>=3 && p.y>=3 && p.x+size<=width-3 && p.y+size<=height-3
      && !used.some(r=>p.x<r.right&&p.x+size>r.left&&p.y<r.bottom&&p.y+size>r.top) && clear(p)) || null;
  }

  function createAudioPerch(player) {
    if (!audioPerchHost) {
      audioPerchHost = document.createElement('div');
      audioPerchHost.dataset.vesperAudioPerches = '';
      audioPerchHost.style.cssText = 'all:initial!important;position:fixed!important;inset:0 auto auto 0!important;width:0!important;height:0!important;overflow:visible!important;pointer-events:none!important;z-index:2147483646!important;';
      audioPerchRoot = audioPerchHost.attachShadow({mode:'closed'});
      const style = document.createElement('style');
      const size = AUDIO_PERCH_SIZE;
      style.textContent = `button{all:initial;position:fixed;width:${size}px;height:${size}px;pointer-events:auto;cursor:pointer;border-radius:6px;touch-action:manipulation;background-image:url("${chrome.runtime.getURL('icons/vesper-companion-atlas.png')}");background-size:${size*10}px ${size*15}px;background-position:-${size}px 0}button:hover{filter:brightness(1.12)}button:focus-visible{outline:2px solid #8eab85;outline-offset:1px}`;
      audioPerchRoot.append(style);
      document.documentElement.append(audioPerchHost);
    }
    const action = document.createElement('button');
    action.type = 'button';
    action.title = 'Find this audio with VESPER';
    action.setAttribute('aria-label', action.title);
    action.className = 'audio-perch';
    const row = {action,binding:null};
    action.addEventListener('click', e=>{
      if (!e.isTrusted || butterflyHidden() || document.hidden || !smartAudioEnabled
          || !player.isConnected || player.mediaKeys || protectedVideos.has(player)
          || advertisementContext(player)) return;
      const shown = row.binding, current = playback.get(player);
      if (!shown || !current || shown.generation!==current.generation
          || shown.src!==playerSource(player) || shown.page!==pageAddress()
          || shown.anchor!==playerAnchor(player) || !visiblePlayer(player)) { schedule(); return; }
      openMediaIntent({player,playerKey:evidenceKey(player),generation:shown.generation,
        reason:'butterfly',quick:e.shiftKey});
    });
    audioPerchRoot.append(action);
    audioPerches.set(player,row);
    return row;
  }

  function updateAudioPerches() {
    if (!smartAudioEnabled || butterflyHidden() || document.hidden || fullscreenTarget()) {
      if (audioPerchHost) clearAudioPerches();
      return;
    }
    const used = [];
    if (perch && button && !button.hidden) used.push({left:perch.x,top:perch.y,right:perch.x+FLY_SIZE,bottom:perch.y+FLY_SIZE});
    const keep = new Set();
    for (const player of nearby) {
      if (keep.size>=MAX_AUDIO_PERCHES) break;
      if (player===video || player.tagName!=='AUDIO' || !player.isConnected || player.mediaKeys
          || protectedVideos.has(player) || advertisementContext(player) || !playerSource(player)) continue;
      const binding = playback.get(player), anchor = playerAnchor(player), rect = visiblePlayer(player);
      if (!binding || binding.src!==playerSource(player) || !anchor || !rect) continue;
      const bounds = audioPlacementRect(anchor, rect);
      const p = audioPerchPosition(bounds,used,position=>audioPerchClear(position.x,position.y,AUDIO_PERCH_SIZE));
      if (!p) continue;
      const row = audioPerches.get(player) || createAudioPerch(player);
      row.binding = {generation:binding.generation,src:binding.src,page:pageAddress(),anchor};
      row.action.style.left = Math.round(p.x)+'px'; row.action.style.top = Math.round(p.y)+'px';
      keep.add(player);
      used.push({left:p.x,top:p.y,right:p.x+AUDIO_PERCH_SIZE,bottom:p.y+AUDIO_PERCH_SIZE});
    }
    for (const [player,row] of audioPerches) if (!keep.has(player)) {
      row.action.remove(); audioPerches.delete(player);
    }
    if (!keep.size && audioPerchHost) clearAudioPerches();
  }

  function schedule() {
    if (alive() && !frame) frame = requestAnimationFrame(() => {
      frame = 0;
      if (scrolled) {
        scrolled = false;
        recoverFeedPlayer();
      }
      if (layoutChanged) {
        layoutChanged = false;
        if (feedPage && (!video || !visiblePlayer(video))) {
          for (const player of recentPlayers(observed, VesperIntelligence.PLAYER_POLICY.limit)) {
            if (!nearby.has(player) && visiblePlayer(player)) consider(player);
          }
        }
      }
      refreshPlayerLayout();
      selectPlayer(true);
      if (smartAudioEnabled || audioPerchHost) updateAudioPerches();
    });
  }

  function recoverFeedPlayer() {
    if (butterflyHidden() || document.hidden) return;
    const loaded = el => el?.tagName === 'VIDEO' && el.readyState >= 1 && !advertisementContext(el) && visiblePlayer(el);
    const playing = el => !el?.paused && !el?.ended && loaded(el);
    // A small, partly scrolled-out incumbent or a paused card must not prevent recovery.
    const dominant = el => {
      const r = playing(el);
      if (!r) return false;
      const bounds = playerAnchor(el)?.getBoundingClientRect();
      return bounds && (r.right - r.left) * (r.bottom - r.top) >= bounds.width * bounds.height * 0.55
        && viewportCenterDistance(r) <= 0.45;
    };
    if (dominant(video)) return;
    for (const el of recentPlayers(nearby, VesperIntelligence.PLAYER_POLICY.limit)) {
      if (!dominant(el)) continue;
      consider(el);
      return;
    }
    // Hit-test a bounded viewport grid before scanning DOM; no network work here.
    // The new card can be visible with no intersection/playback notification yet.
    const seen = new Set();
    for (const y of [0.5, 0.75, 0.25]) {
      for (const x of [0.5, 0.7, 0.3, 0.85, 0.15]) {
        const stack = document.elementsFromPoint?.(innerWidth * x, innerHeight * y) || [];
        for (const el of stack.slice(0, 12)) {
          if (!(el instanceof HTMLVideoElement) || seen.has(el) || !visiblePlayer(el)) continue;
          seen.add(el);
          consider(el);
          if (dominant(el) && nearby.has(el)) return;
        }
      }
    }
    // Covered or newly recycled videos may not be hit-test targets. Reconcile a
    // bounded set of already observed players as well.
    for (const el of recentPlayers(observed, VesperIntelligence.PLAYER_POLICY.limit)) {
      if (loaded(el)) consider(el);
    }
  }

  function refreshPlayerLayout() {
    if (!layout || !watchLayoutAgain) return;
    watchLayoutAgain = false;
    layout.disconnect();
    if (butterflyHidden() && !panelMedia) return;
    const targets = new Set();
    const options = { attributes: true, attributeFilter: ['class', 'style', 'hidden', 'aria-hidden', 'inert'] };
    const players = new Set(recentPlayers(nearby, VesperIntelligence.PLAYER_POLICY.limit));
    // A CSS-hidden feed card may become visible without an intersection event.
    if (feedPage) for (const player of [...recentPlayers(observed, VesperIntelligence.PLAYER_POLICY.limit)].reverse()) {
      if (players.size >= VesperIntelligence.PLAYER_POLICY.limit) break;
      players.add(player);
    }
    for (const player of players) {
      for (let node = playerAnchor(player), depth = 0; node && depth < 8; node = composedParent(node), depth++) {
        if (targets.has(node)) break;
        targets.add(node);
        layout.observe(node, options);
      }
    }
  }

  function stopFullscreenIdle() {
    clearTimeout(fullscreenTimer);
    fullscreenTimer = 0;
  }

  function wakeFullscreen() {
    pointerMovedAt = Date.now();
    if (fullscreenTimer || document.hidden) return;
    function idle() {
      fullscreenTimer = 0;
      if (!alive() || !fullscreenPlayer || document.hidden) return;
      const remaining = FULLSCREEN_IDLE - (Date.now() - pointerMovedAt);
      if (remaining > 0) fullscreenTimer = setTimeout(idle, remaining);
      else updateFlyVisibility();
    }
    fullscreenTimer = setTimeout(idle, FULLSCREEN_IDLE);
  }

  function updateFlyVisibility() {
    if (!button || !companion) return;
    if (!perch || button.hidden) {
      button.classList.remove('show');
      companion.setVisible(false);
      return;
    }
    const awake = Date.now() - pointerMovedAt < FULLSCREEN_IDLE;
    const show = !butterflyHidden() && !document.hidden && (!fullscreenPlayer || awake || drag
      || panel.classList.contains('show') || !!receiptTimer || button.matches(':focus-visible'));
    button.classList.toggle('show', show);
    companion.setVisible(Boolean(show));
  }

  // What the butterfly needs to know before it may stir on its own (vesper-companion.js scheduleIdle).
  const idleContext = {
    paused: () => !video || video.paused || video.ended,
    mostlyVisible: () => {
      if (!video) return false;
      const r = video.getBoundingClientRect();
      const visible = Math.max(0, Math.min(r.bottom, innerHeight) - Math.max(r.top, 0)) * Math.max(0, Math.min(r.right, innerWidth) - Math.max(r.left, 0));
      return visible >= r.width * r.height * 0.5;
    },
    pointerIdle: ms => Date.now() - pointerMovedAt >= ms
  };

  let lastHitRepair = -Infinity;
  function recoverButterflyHit(e) {
    // An equal-z-index sibling inserted later can cover the visible butterfly.
    // Repair only our own host, on an actual pointer approach, and never
    // displace a modal, popover, fullscreen surface or interactive control.
    if (!host || !button || button.hidden || button.disabled || drag || panelMedia
        || !button.classList.contains('show') || fullscreenTarget()
        || host.parentElement !== document.documentElement
        || e.target === host || e.composedPath?.().includes(host)) return false;
    const rect = button.getBoundingClientRect();
    if (e.clientX < rect.left || e.clientX > rect.right || e.clientY < rect.top || e.clientY > rect.bottom
        || Date.now() - lastHitRepair < 750) return false;
    if (document.querySelector?.('dialog:modal')
        || e.target?.closest?.('dialog,[popover]:popover-open,button,a[href],input,select,textarea,[role="button"],[role="dialog"]')) return false;
    lastHitRepair = Date.now();
    // Same stacking order, later paint order; no top-layer promotion.
    host.parentElement.appendChild(host);
    return document.elementFromPoint?.(e.clientX, e.clientY) === host;
  }

  function onPointer(e) {
    if (!alive()) return;
    const moved = !lastPointerPosition || lastPointerPosition.x !== e.clientX || lastPointerPosition.y !== e.clientY;
    if (!moved && !drag && e.target === pointerTarget) return;
    lastPointerPosition = { x: e.clientX, y: e.clientY };
    pointerMovedAt = Date.now();
    if (fullscreenPlayer) {
      wakeFullscreen();
      if (!drag && !panel?.classList.contains('show') && button?.matches(':focus-visible')) button.blur();
    }
    pointer = { x: e.clientX, y: e.clientY };
    if (recoverButterflyHit(e)) {
      pointerTarget = host;
      updateFlyVisibility();
      return;
    }
    if (drag || panelMedia || host && (e.target === host || e.composedPath?.().includes(host))) {
      pointerTarget = e.target;
      updateFlyVisibility();
      return;
    }
    if (e.target !== pointerTarget) {
      pointerTarget = e.target;
      const preview = activePreview?.player.isConnected && watchPreviewCurrent(activePreview) && containsPlayer(activePreview.card, e.target)
        ? activePreview : cardPreview(e.target);
      if (activatePreview(preview)) selectPlayer();
      else if (!preview && activePreview?.watchLink && !containsPlayer(activePreview.card, e.target)
          && !pointerOnButterfly()) {
        // A new card may not have created a video yet. Its own distinct
        // permalink is enough to revoke the old interaction, not to acquire.
        const next = cardContext(e.target, false);
        if (next && VesperPlayerSource.identity(next.page) !== VesperPlayerSource.identity(activePreview.page)) {
          losePlayer();
          return;
        }
        if (!previewMissing() && !previewLatched()) {
          activePreview = null;
          selectPlayer();
        }
      }
      else if (!preview && activePreview && !previewMissing() && !previewLatched()) {
        activePreview = null;
        selectPlayer();
      }
    }
    updateFlyVisibility();
    holdMissingPreview();
    companion?.pointerMove(e.clientX, e.clientY);
  }
  function clearPointer() {
    pointer = pointerTarget = null;
    lastPointerPosition = null;
    companion?.pointerMove(-Infinity, -Infinity);
    updateFlyVisibility();
    holdMissingPreview();
  }

  function previewLatched() {
    if (panel?.classList.contains('show') || button?.matches(':hover,:focus-visible')) return true;
    return !!pointer && !!perch && Math.hypot(pointer.x - perch.x - FLY_SIZE / 2, pointer.y - perch.y - FLY_SIZE / 2) <= 90;
  }

  function pointerOnButterfly() {
    return !!button?.matches(':hover,:focus-visible');
  }

  function butterflyDistance() {
    return pointer && perch ? Math.hypot(pointer.x - perch.x - FLY_SIZE / 2, pointer.y - perch.y - FLY_SIZE / 2) : Infinity;
  }

  function previewMissing() {
    return !!video && activePreview?.player === video && (video.readyState < 1 || !visiblePlayer(video));
  }

  function holdMissingPreview() {
    if (document.fullscreenElement || !perch || !previewMissing()) return false;
    if (activePreview?.watchLink) {
      if (!watchPreviewInView(activePreview)) return false;
      const target = pointer && document.elementFromPoint(pointer.x, pointer.y);
      if (panelMedia?.preview || pointerOnButterfly() || target && containsPlayer(activePreview.card, target)) {
        clearTimeout(previewExitTimer);
        previewExitTimer = previewRemovedAt = 0;
        return true;
      }
    }
    if (panelMedia?.player === video) return true;
    if (!previewRemovedAt) {
      previewRemovedAt = Date.now();
      previewPointerDistance = butterflyDistance();
    }
    if (!previewExitTimer) {
      const player = video, key = activePreview?.key, card = activePreview?.card;
      const elapsed = Date.now() - previewRemovedAt;
      // A site ends its hover preview the moment the pointer leaves the thumbnail for the butterfly.
      // While the pointer rests on the butterfly it stays, however long the user takes to click.
      const linked = !!activePreview?.watchLink;
      const grace = linked ? LINKED_PREVIEW_EXIT_GRACE : PREVIEW_EXIT_GRACE;
      const limit = linked ? LINKED_PREVIEW_MAX_LATCH : PREVIEW_MAX_LATCH;
      const delay = pointerOnButterfly() ? grace : Math.min(grace, Math.max(0, limit - elapsed));
      previewExitTimer = setTimeout(() => {
        previewExitTimer = 0;
        if (video !== player || !previewMissing()) { previewRemovedAt = 0; return; }
        if (activePreview?.key !== key || activePreview?.card !== card) {
          previewRemovedAt = 0;
          holdMissingPreview();
          return;
        }
        if (panelMedia) return;
        const distance = butterflyDistance();
        const approaching = distance < previewPointerDistance - 6;
        previewPointerDistance = distance;
        if (pointerOnButterfly()) {
          holdMissingPreview();
          return;
        }
        // Near the butterfly, or still heading for it: wait, but not forever.
        if ((previewLatched() || approaching) && Date.now() - previewRemovedAt < limit) {
          holdMissingPreview();
          return;
        }
        activePreview = null;
        losePlayer();
        selectPlayer();
      }, delay);
    }
    return true;
  }

  // the quality picker

  let choice = null;
  function pickerOptionKey(option) {
    return JSON.stringify([option?.label || '', option?.detail || '', option?.container || '',
      option?.canClip === true, option?.clipUsesWholeFile === true]);
  }

  function restorePickerDraft(formats, targetKey, player) {
    const saved = retainedPickerDraft?.targetKey === targetKey
      && (!player || retainedPickerDraft.player === player) ? retainedPickerDraft : null;
    if (!saved) {
      if (retainedPickerDraft) retainedPickerDraft = null;
      return { choice: formats.choices[0], useOriginal: false, useM4a: true };
    }

    const availableTracks = formats.audioTracks || [];
    const availableSubtitles = formats.subtitleOptions || [];
    const audioTrack = availableTracks.some(track => track.id === saved.intent.audioTrack) ? saved.intent.audioTrack : null;
    const subtitles = saved.intent.subtitles.filter(language => availableSubtitles.some(track => track.language === language));
    const embedSubtitles = saved.intent.embedSubtitles && availableSubtitles.some(track =>
      track.embedSupported && subtitles.includes(track.language));
    formats.audioNeedsChoice = !!saved.intent.audioTrack && !audioTrack;
    formats.subtitlesNeedChoice = subtitles.length !== saved.intent.subtitles.length
      || saved.intent.embedSubtitles && !embedSubtitles;
    formats.intent = {
      audioTrack,
      subtitles,
      includeAutoSubtitles: saved.intent.includeAutoSubtitles && subtitles.some(language =>
        availableSubtitles.some(track => track.language === language && track.auto)),
      embedSubtitles
    };
    formats.trimDraft = { ...saved.trimDraft };

    const choices = [
      ...(saved.useOriginal ? formats.originalChoices || [] : formats.choices || []),
      ...formats.more || [],
      ...(formats.audioOutputs || []).map(entry => entry.choice),
      formats.audioM4a,
      ...formats.choices || [],
      ...formats.originalChoices || []
    ].filter(Boolean);
    const selected = choices.find(option => pickerOptionKey(option) === saved.choiceKey);
    if (!selected) {
      formats.selectionNeedsChoice = true;
      formats.selectionNotice = 'Your previous format is no longer available. Choose another before downloading.';
    }
    const selectedOriginal = selected && (formats.originalChoices || []).some(option => pickerOptionKey(option) === saved.choiceKey);
    const selectedAudio = selected && (formats.audioOutputs || []).find(entry => pickerOptionKey(entry.choice) === saved.choiceKey);
    if (selectedAudio) formats.selectedAudio = selectedAudio.choice.index;
    return {
      choice: selected || formats.choices[0],
      useOriginal: selectedOriginal || false,
      useM4a: saved.useM4a
    };
  }

  function dismissReceipt() {
    clearTimeout(receiptTimer);
    receiptTimer = 0;
    receipt?.classList.remove('show');
  }

  function closePanel(acknowledged = false) {
    const wasContextPicker = contextPicker;
    contextPicker = false;
    const invisibleTransition = video?.isConnected && pickerTransitionRect(video);
    if (panelMedia?.phase === 'discover' && !panelMedia.discoverySettled && panelMedia.attempt) {
      panelMedia.discoverySettled = true;
      detachDiscovery({ attempt: panelMedia.attempt, playerKey: panelMedia.playerKey, generation: panelMedia.generation });
    }
    panelRequest++;
    panelMedia = null;
    panelMotion?.cancel();
    panelMotion = null;
    clearTimeout(retryTimer);
    retryTimer = 0;
    dismissReceipt();
    if (receipt) receipt.textContent = '';
    if (panel) {
      panel.classList.remove('show');
      panel.inert = false;
    }
    button?.setAttribute('aria-expanded', 'false');
    companion?.setPickerOpen(false, acknowledged);
    if (invisibleTransition && button) button.hidden = true;
    updateFlyVisibility();
    holdMissingPreview();
    if (wasContextPicker && butterflyHidden()) {
      layout?.disconnect();
      watchLayoutAgain = true;
    }
    if ((wasContextPicker || activeBrowserCopy) && butterflyHidden()) queueMicrotask(() => {
      if (host && !panelMedia && !receiptTimer && butterflyHidden() && alive()) detach(true);
    });
  }

  async function quickDownload() {
    openMediaIntent({
      player: video,
      playerKey: video ? evidenceKey(video) : '',
      generation: video ? (playback.get(video)?.generation || 0) : 0,
      reason: 'quick',
      quick: true
    });
  }

  async function togglePanel() {
    openMediaIntent({
      player: video,
      playerKey: video ? evidenceKey(video) : '',
      generation: video ? (playback.get(video)?.generation || 0) : 0,
      reason: 'butterfly'
    });
  }

  // One bounded refresh for discovery; never replay access refusals or
  // uncertain submissions. Recovery returns to explicit source choices.
  async function recoverPicker(reply, lookup, request, stage, witness) {
    if (!lookup || lookup.recovery || !isCurrentRequest(request) || document.hidden
        || butterflyHidden() || Date.parse(reply?.data?.retryAt) > Date.now()
        || [401,403,404,429].includes(reply?.data?.status)) return false;
    const code = reply?.ok ? 'no-choices' : reply?.code;
    const transient = ['extension-error','host-error','network','unavailable','resolver-error'].includes(code);
    const stale = ['source-changed','source-expired','expired-selection','source-unavailable'].includes(code);
    const missing = ['no-media','no-reusable-source','no-choices','browser-context'].includes(code);
    if (stage === 'submit' ? !stale : !transient && !stale && !missing) return false;
    lookup.recovery = 1;
    await new Promise(resolve => setTimeout(resolve, 350));
    // Evidence may arrive during the short recovery delay. Rebind before
    // the ordinary stale-request check invalidates the generic feed lookup.
    if (stage === 'formats' && panelMedia === lookup && panelRequest === request
        && lookup.player === video && !document.hidden && !butterflyHidden()) {
      const player = lookup.player, discovered = pageForPlayer(player);
      if (VesperPlayerSource.identity(discovered) !== VesperPlayerSource.identity(lookup.pageUrl)
          && sameRecoveryTarget(lookup, player, playerSource(player), discovered)) {
        lookup.recovery = 0;
        consider(player);
        return true;
      }
    }
    if (!isCurrentRequest(request)) return true;
    if (document.hidden || butterflyHidden()) { closePanel(); return true; }
    if (stage === 'formats' && missing) {
      const binding = playback.get(lookup.player);
      const current = playerFragmentWitness(lookup.player, binding);
      const evidence = value => JSON.stringify([value?.fingerprints, value?.sampleFingerprints,
        value?.payloadFingerprints, value?.recent, value?.tracks?.map(t=>[t.retainedBytes,t.bufferedComplete])]);
      // Structural misses warrant another lookup only when evidence changes
      // or the original request started during initial playback.
      const declarations = freshPostEvidence(lookup.player, lookup.pageUrl).postResourceUrls || [];
      const newDeclaration = declarations.some(url=>!(lookup.postEvidence||[]).includes(url));
      if (evidence(current) === evidence(witness) && !newDeclaration
          && lookup.started - (binding?.changedAt ?? 0) > 2000 && lookup.initialReady >= 2) return false;
    }
    retainedPickerDraft = null;
    chosenSources.delete(lookup.player);
    await loadFormats(true, false, false, 1);
    return true;
  }

  function assessRetainedPlayback(player, binding, tracks, playerFacts) {
    if (!tracks?.length) return null;
    return globalThis.VesperEvidenceGraph?.create().assessRetained({
      scope: location.origin, playerKey: evidenceKey(player), generation: binding.generation,
      worker: workerMediaSource(player), tracks, protectedMedia: !!player.mediaKeys || protectedVideos.has(player),
      live: playerFacts?.live === true, durationMs: Math.round((playerFacts?.durationSeconds || 0) * 1000)
    });
  }

  // Pending copies only wait for the selected clear playback to complete.
  // They do not seek, replay requests, alter the player, or synthesize bytes.
  function pendingPlaybackTracks(tracks, duration, previous = null) {
    return pendingPlaybackProblem(tracks, duration, previous) === null;
  }

  function pendingPlaybackProblem(tracks, duration, previous = null) {
    if (!Number.isFinite(duration) || duration <= 0 || duration > 604800) return 'invalid-duration';
    if (!Array.isArray(tracks) || tracks.length < 1 || tracks.length > 2
        || previous && previous.length !== tracks.length) return 'track-count-changed';
    const ids = new Set(), roles = new Set(), containers = new Set();
    let size = 0;
    for (const t of tracks) {
      const mime = /^(audio|video)\/(mp4|webm)(?:;|$)/i.exec(t?.mimeType || '');
      if (!mime || !['audio','video','muxed'].includes(t.role) || (mime[1].toLowerCase() === 'audio') !== (t.role === 'audio')
          || typeof t.id !== 'string' || !t.id || t.id.length > 100 || ids.has(t.id)
          || !Number.isSafeInteger(t.revision) || t.revision < 0) return 'invalid-track';
      if (t.timelineAdjusted !== false) return 'edited-timeline';
      if (t.retentionLoss) return 'retention-lost';
      if (t.hasInit !== true || !Number.isSafeInteger(t.initLength) || t.initLength <= 0) return 'missing-initialization';
      if (!Number.isSafeInteger(t.retainedBytes) || t.retainedBytes < t.initLength
          || t.retainedBytes > (t.diskBacked === true ? 16*1024**3 : 24*1024**2)
          || !Number.isSafeInteger(t.totalAppendedBytes) || t.totalAppendedBytes < t.retainedBytes
          || typeof t.bufferedComplete !== 'boolean') return 'invalid-retention';
      if (previous) {
        const p = previous.find(v => v.id === t.id);
        if (!p || p.mimeType !== t.mimeType || p.role !== t.role || p.initLength !== t.initLength)
          return 'track-changed';
        if (t.revision < p.revision || t.retainedBytes < p.retainedBytes
            || t.totalAppendedBytes < p.totalAppendedBytes) return 'retention-reset';
      }
      ids.add(t.id); roles.add(t.role); containers.add(mime[2].toLowerCase()); size += t.retainedBytes;
    }
    if (size > 16*1024**3) return 'retention-limit';
    if (containers.size !== 1 || tracks.length !== 1 && !(roles.has('audio') && roles.has('video')))
      return 'incompatible-tracks';
    return null;
  }

  function mayWaitForPlayback(result, tracks, duration) {
    // Do not offer new acquisition after an explicit access or policy refusal.
    return (result?.ok === true || ['no-media','no-reusable-source','browser-context','source-unavailable','unsupported'].includes(result?.code))
      && ![401,403,404,429,451].includes(Number(result?.data?.status))
      && !['AuthorizationRequired','RegionRestricted','Protected','DrmProtected'].includes(result?.data?.resolver)
      && !(Date.parse(result?.data?.retryAt) > Date.now())
      && pendingPlaybackTracks(tracks,duration) && tracks.some(t=>!t.bufferedComplete);
  }

  async function awaitPlaybackCopy({ initial, duration, signal, isCurrent, currentProblem, inspect, assess, authorize, onStatus,
      clock = Date.now, delay = 1000, idleLimit = 5*60_000, totalLimit = 6*60*60_000 }) {
    const fail = (code, message, reason) => Object.assign(new Error(message), {code, reason});
    const check = () => {
      if (signal.aborted) throw fail('source-changed','Playback copy cancelled.','cancelled');
      const reason = currentProblem ? currentProblem() : !isCurrent() ? 'player-changed' : null;
      if (reason) throw fail('source-changed','The selected playback is no longer available.',reason);
    };
    const pause = () => new Promise((resolve,reject)=>{
      if (signal.aborted) { reject(fail('source-changed','Playback copy cancelled.','cancelled')); return; }
      const stop = () => { clearTimeout(timer); reject(fail('source-changed','Playback copy cancelled.','cancelled')); };
      const timer = setTimeout(()=>{ signal.removeEventListener('abort',stop); resolve(); },delay);
      signal.addEventListener('abort',stop,{once:true});
    });
    check();
    const initialProblem = pendingPlaybackProblem(initial,duration);
    if (initialProblem) throw fail('playback-incomplete','Playback is not eligible for a waiting copy.',initialProblem);
    if (!(await authorize())?.ok) throw fail('blocked','Playback copy is not permitted on this site.');
    const start = clock();
    let progress = start, previous = initial, bytes = initial.reduce((n,t)=>n+t.retainedBytes,0);
    let lastStatus = '';
    const report = (tracks, idle) => {
      const retained = tracks.reduce((n,t)=>n+t.retainedBytes,0);
      const size = retained < 1024*1024 ? Math.floor(retained/1024)+' KiB' : (retained/(1024*1024)).toFixed(2)+' MiB';
      const complete = tracks.filter(t=>t.bufferedComplete).length;
      const waiting = idle >= 15_000 ? 'No new data for '+Math.floor(idle/1000)+' s. Keep playback running.'
        : 'Waiting for complete playback. Keep playback running.';
      const status = waiting+' '+size+' retained · '+complete+'/'+tracks.length+' tracks ready';
      if (status !== lastStatus) {lastStatus=status;onStatus(status);}
    };
    report(initial,0);
    while (true) {
      check();
      if (clock()-start >= totalLimit || clock()-progress >= idleLimit)
        throw fail('playback-wait-timeout','Playback copy stopped waiting for missing data.');
      const tracks = inspect();
      const problem = pendingPlaybackProblem(tracks,duration,previous);
      if (problem) throw fail('source-changed','The retained playback changed or became unavailable.',problem);
      if (assess(tracks)?.verdict === 'reconstructable-playback') {
        if (!(await authorize())?.ok) throw fail('blocked','Playback copy is no longer permitted.');
        check();
        const latest = inspect();
        const finalProblem = pendingPlaybackProblem(latest,duration,tracks);
        if (finalProblem || assess(latest)?.verdict !== 'reconstructable-playback')
          throw fail('source-changed','Playback changed during final verification.',finalProblem || 'coverage-changed');
        return latest;
      }
      const next = tracks.reduce((n,t)=>n+t.retainedBytes,0);
      if (next > bytes) { bytes = next; progress = clock(); }
      report(tracks,clock()-progress);
      previous = tracks;
      await pause();
    }
  }

  async function loadFormats(refresh = false, keepSource = true, quick = false, recovery = 0) {
    if (button?.disabled) return;
    syncPage();
    const started = Date.now(), attempt = globalThis.crypto?.randomUUID?.();
    const newCaseId = globalThis.crypto?.randomUUID?.();
    if (!video || (!video.isConnected && activePreview?.player !== video) || !panel) {
      void reportMediaFailure('player', 'player-missing', { player: video, started, attempt, caseId: newCaseId }, { refresh, quick });
      return;
    }
    if (activePreview?.watchLink && (!watchPreviewCurrent(activePreview, true) || !watchPreviewInView(activePreview))) {
      void reportMediaFailure('player', 'source-changed', { player: video, started, attempt, caseId: newCaseId }, { preview: true, refresh, quick });
      losePlayer();
      return;
    }
    // A new click also renews the bounded script-response watcher after MV3
    // worker suspension. Existing evidence remains scoped to this document.
    announceVideoElement(true);
    dismissReceipt();
    receipt.textContent = '';
    const player = video;
    const watchPreview = activePreview?.player === player && watchPreviewCurrent(activePreview, true) ? activePreview : null;
    cancelPrefetch(false);
    // Give the explicit picker target short-lived retention priority.
    if (!watchPreview && !player.mediaKeys && !protectedVideos.has(player))
      try { player.dispatchEvent(new Event('vesper-retention-focus',{bubbles:true,composed:true})); } catch {}
    // The first click can arrive before the observer has bound a loaded player.
    // Establish the current generation synchronously before opening the picker.
    if (player?.isConnected && (player.readyState >= 1 || playback.has(player)) && !activeBrowserCopy && !watchPreview) consider(player, true);
    const request = ++panelRequest;
    // Reopening the butterfly must not start a second copy of the same Blob.
    if (activeBrowserCopy && activeBrowserCopy.player === player) {
      panelMedia = { ...activeBrowserCopy.panelMedia };
      panel.classList.add('show');
      button.setAttribute('aria-expanded', 'true');
      companion.setPickerOpen(true, false, true);
      updateFlyVisibility();
      return showBrowserCopy(activeBrowserCopy, request);
    }
    const preview = activePreview?.player === player ? activePreview : null;
    const ended = isCurrentEndedPlayer(player);
    // Resolve the watch link. The inline player can be reset or only serve a preview.
    const src = watchPreview ? '' : playerSource(player) || preview?.binding?.src || (ended ? endedPlayer.binding.src : '');
    const targetPage = activePreview?.player === player ? activePreview.page : pageForPlayer(player);
    const identity = VesperPlayerSource.identity(targetPage);
    const binding = playback.get(player) || preview?.binding || (ended ? endedPlayer.binding : null);
    const current = !watchPreview && !previewMissing() && binding?.src === src
      && binding.srcObject === player.srcObject && VesperPlayerSource.identity(binding.page) === identity;
    const targetKey = activePreview?.player === player ? activePreview.key
      : `${identity}|${targetPage}|${src}|${current ? binding.generation : 0}`;
    const savedDraft = retainedPickerDraft?.targetKey === targetKey && retainedPickerDraft.player === player;
    if (retainedPickerDraft && !savedDraft) retainedPickerDraft = null;
    refresh = refresh || savedDraft;
    const caseId = refresh && panelMedia?.targetKey === targetKey && panelMedia?.player === player
      ? panelMedia.caseId || newCaseId : newCaseId;
    panelMedia = { documentIdentity: VesperPlayerSource.identity(pageAddress()), documentPage: pageAddress(), targetKey,
      player, pageUrl: targetPage, src, formatSrc: current ? src : '', playerKey: evidenceKey(player),
      preview: watchPreview, playerState: watchPreview ? null : pickerPlayerState(player), generation: current ? binding.generation : 0,
      attempt, started, caseId, recovery, phase:'discover', initialReady:player.readyState };
    const lookup = panelMedia;
    panel.classList.add('show');
    button.setAttribute('aria-expanded', 'true');
    companion.setPickerOpen(true, false, true);
    updateFlyVisibility();
    const isPreview = !!preview;
    const onPlayerPage = current && !isPreview && identity === panelMedia.documentIdentity;
    const audioInfo = current && player.tagName === 'AUDIO' ? audioPresentation(player, targetPage) : null;
    const title = watchPreview ? watchPreview.watchLink.textContent?.trim().slice(0, 300) || 'This video'
      : audioInfo?.title || titleForPlayer(player, targetPage, onPlayerPage);
    // A feed's page-wide Open Graph image often belongs to the site rather than this player.
    const playerPageIsSpecific = identity && !/^https?:/.test(identity);
    const dynamicMeta = /(?:^|\.)(?:instagram\.com|facebook\.com)$/i.test(location.hostname || '');
    const poster = current ? audioInfo?.poster || player.poster || (onPlayerPage && playerPageIsSpecific && !dynamicMeta && document.querySelector('meta[property="og:image"]')?.content) || '' : '';
    const duration = current && Number.isFinite(player.duration) ? player.duration : null;
    const playerFacts = current ? {} : null;
    if (playerFacts) {
      if (Number.isFinite(player.duration) && player.duration > 0) playerFacts.durationSeconds = player.duration;
      if (Number.isFinite(player.videoHeight) && player.videoHeight > 0) playerFacts.height = player.videoHeight;
      playerFacts.kind = VesperPlayerSource.playbackKind(player);
      if (player.duration === Infinity) playerFacts.live = true;
    }
    if (player.mediaKeys || protectedVideos.has(player)) {
      const message = element('div', 'msg bad', 'This video is protected by DRM.');
      appendMediaFailureDetails(message, reportMediaFailure('player', 'protected', lookup, { refresh, quick }));
      return renderShell(title, poster, duration, message);
    }

    const loading = element('div', 'msg', 'Loading formats…');
    loading.setAttribute('role', 'status');
    renderShell(title, poster, duration, loading);
    if (!isCurrentRequest(request)) {
      void reportMediaFailure('binding', 'source-changed', lookup, { refresh, quick });
      return;
    }
    inspectPlayerWitnessAttributes(player);
    const attachedManifest = VesperPlayerSource.http(player?.getAttribute?.('data-vesper-player-manifest'));
    const playerWitness = current ? playerFragmentWitness(player, binding) : null;
    let copyRequested = false;
    let resolveCopyShortcut = null;
    const copyShortcut = new Promise(resolve => { resolveCopyShortcut = resolve; });
    if (!quick && !activeBrowserCopy && playerWitness &&
        assessRetainedPlayback(player, binding, playerWitness.tracks, playerFacts)?.verdict === 'reconstructable-playback') {
      const copy = element('button', 'link', 'Copy this playback');
      copy.onclick = async () => {
        if (!copy.isConnected || !isCurrentRequest(request) || copyRequested) return;
        copyRequested = true;
        loading.textContent = 'Playback copy selected. Checking the source…';
        const gate = await send({ type: 'playback-copy-gate', pageUrl: targetPage, playerPageUrl: targetPage });
        if (!isCurrentRequest(request) || lookup.discoverySettled) return;
        if (!gate?.ok) {
          lookup.discoverySettled = true;
          if (lookup.attempt) detachDiscovery({ attempt: lookup.attempt, playerKey: lookup.playerKey, generation: lookup.generation });
          resolveCopyShortcut?.({ __vesperCopyGate: gate });
          return;
        }
        const rechecked = playerFragmentWitness(player, binding);
        if (matchesPickerPlayer(lookup) && !player.mediaKeys && !protectedVideos.has(player) && playerFacts?.live !== true
            && assessRetainedPlayback(player, binding, rechecked.tracks, playerFacts)?.verdict === 'reconstructable-playback') {
          lookup.discoverySettled = true;
          if (lookup.attempt) detachDiscovery({ attempt: lookup.attempt, playerKey: lookup.playerKey, generation: lookup.generation });
          resolveCopyShortcut?.({ __vesperCopyReady: true, tracks: rechecked.tracks });
        }
      };
      loading.append(' ', copy);
    }
    const bestManifest = current && !VesperPlayerSource.http(src)
      ? (attachedManifest?.href || declaredManifest(identity,player))
      : undefined;
    const initialPostEvidence = current && !isPreview ? freshPostEvidence(player, targetPage) : {};
    lookup.postEvidence = initialPostEvidence.postResourceUrls || [];
    if(current&&binding)binding.fenceIssued=true;
    const result = await Promise.race([
      send({ type: 'media-options', caseId, attempt, refresh, pageUrl: targetPage, multiplePlayers: hasOtherPlayer(player),
      firstVerifiedFormat: !refresh && !quick,
      mediaChangedAt: current ? binding.changedAt : mediaChangedAt,
      title, playerPlaying: current && !player.paused && !player.ended,
      playerHasMedia: current && (player.readyState >= 1 || player.ended || ended), playerPageUrl: targetPage,
      playerUrl: current ? src : '', playerKey: evidenceKey(player), generation: current ? binding.generation : 0,
      mutedLoop: current && !isPreview && isMutedLoop(player, src),
      playerCrossOrigin: current ? player.crossOrigin : undefined,
      playerFacts: playerFacts && Object.keys(playerFacts).length ? playerFacts : undefined,
      resourceUrls: current ? mediaLedger.matches(evidenceKey(player)).map(item => item.url).slice(0, 12) : undefined,
      fragmentUrls: current ? recentFragments(binding.changedAt) : undefined,
      playerFragmentUrls: playerWitness?.paths,
      playerCanonicalUrls: playerWitness?.canonicalUrls,
      playerResourceFingerprints: playerWitness?.fingerprints, playerSampleFingerprints: playerWitness?.sampleFingerprints,
      playerPayloadFingerprints: playerWitness?.payloadFingerprints,
      playerPartialFingerprints: playerWitness?.partial, recentAppendFingerprints: playerWitness?.recent,
      ...initialPostEvidence,
      manifestUrl: bestManifest, manifestOnPlayer: Boolean(bestManifest && attachedManifest),
      workerMediaSource: current && workerMediaSource(player), serviceWorkerPlayback: current && serviceWorkerPlayback(player) }),
      copyShortcut
    ]);
    lookup.discoverySettled = true;
    if ((!result?.ok || !result.data?.choices?.length && !result.data?.sourceChoices?.length && !result.data?.hasRelatedCollection)
        && !result?.__vesperCopyGate && !result?.__vesperCopyReady
        && !lookup.recovery && panelMedia===lookup && request===panelRequest
        && lookup.player===video && !lookup.preview && !document.hidden
        && (result?.ok || ['no-media','no-reusable-source','browser-context','unavailable','source-changed','source-expired','source-unavailable','unsupported','network','timeout'].includes(result?.code))
        && ![401,403,404,429].includes(result?.data?.status)
        && !(Date.parse(result?.data?.retryAt)>Date.now())) {
      const discovered=pageForPlayer(player);
      if (VesperPlayerSource.identity(discovered)!==VesperPlayerSource.identity(lookup.pageUrl)
          && sameRecoveryTarget(lookup,player,playerSource(player),discovered)) {
        consider(player); // new generation; existing recovery logic schedules one lookup
        return;
      }
    }
    if (result?.__vesperCopyGate) {
      const gate = result.__vesperCopyGate;
      const msg = element('div', 'msg bad', gate?.message || 'VESPER could not confirm that this site permits native acquisition.');
      appendMediaFailureDetails(msg, reportMediaFailure('policy', gate?.code || 'blocked', lookup, { refresh, quick }));
      return renderShell(title, poster, duration, msg);
    }
    if (result?.__vesperCopyReady && isCurrentRequest(request) && !activeBrowserCopy
        && !player.mediaKeys && !protectedVideos.has(player) && playerFacts?.live !== true) {
      return startBrowserCopy({ player, src, title, poster, duration, formats: { mseExportTracks: result.tracks } });
    }
    if (!isCurrentRequest(request)) {
      const stale = lookup.preview ? !watchPreviewCurrent(lookup.preview) : !matchesPickerPlayer(lookup);
      if (stale || !result?.ok)
        void reportMediaFailure('binding', stale ? 'source-changed' : result?.code, lookup, { refresh, quick });
      return;
    }
    if (result?.ok && result.data?.hasRelatedCollection
        && !result.data?.choices?.length && !result.data?.sourceChoices?.length) {
      lookup.phase = 'choices';
      const name = collectionName(result.data.collectionKind);
      const note = result.data.collectionIsDynamic
        ? `This is a changing ${name} snapshot. Choose its entries and one quality in VESPER.`
        : 'Choose the items and quality in VESPER. Nothing is added until you confirm.';
      const controls = collectionPickerControls(title, request, result.data);
      const footer = element('div', 'foot');
      footer.append(controls.browse);
      return renderShell(result.data.title || title, poster, duration,
        element('div', 'msg', note), controls.status, footer);
    }
    let formats = result?.data;
    let currentWitness = playerWitness;
    let attemptedBody = false;
    let playbackCopyReason;
    const missingFormats = !result?.ok || (!formats?.choices?.length && !formats?.sourceChoices?.length);
    // A desktop page lookup can be region restricted while Chrome already
    // holds the complete clear playback. This does not authorize a new HTTP request.
    const localOnlyRefusal = (result?.code === 'region-restricted'
        || result?.code === 'blocked' && result?.data?.resolver === 'RegionRestricted')
        && current && player.readyState >= 2;
    const weakSources = result?.ok === true && formats?.weakSourceChoices === true
      && formats.sourceChoices?.length > 0 && formats.sourceChoices.every(source=>source.requiresConfirmation === true);
    const recoverableMediaMiss = missingFormats && ['no-media', 'no-reusable-source', 'browser-context', 'unavailable',
      'site-refused', 'source-changed', 'source-expired', 'source-unavailable', 'sign-in', 'unsupported', 'network', 'timeout'].includes(result?.code);
    if (copyRequested && (result?.ok || localOnlyRefusal || recoverableMediaMiss)
        && current && !activeBrowserCopy && !player.mediaKeys && !protectedVideos.has(player) && playerFacts?.live !== true) {
      currentWitness = playerFragmentWitness(player, binding);
      if (assessRetainedPlayback(player, binding, currentWitness.tracks, playerFacts)?.verdict === 'reconstructable-playback'
          && isCurrentRequest(request)) {
        return startBrowserCopy({ player, src, title, poster, duration,
          formats: { mseExportTracks: currentWitness.tracks } });
      }
    }
    // Acquisition is a delivery recipe, not a second download UI. Only fall
    // back to the exact current player and never offer a speculative Blob URL.
    if ((missingFormats || weakSources || formats?.browserChoice || formats?.browserBodyAvailable)
        && current && !activeBrowserCopy && !player.mediaKeys && !protectedVideos.has(player)
        && playerFacts?.live !== true) {
      let original = formats?.browserBodyAvailable === true ? formats.browserBodyFormat : null;
      let mseExportTracks = null, localMediaProof = null;
      if (!original && (weakSources || localOnlyRefusal || recoverableMediaMiss)) {
        attemptedBody = true;
        if (!weakSources && !localOnlyRefusal) original = await globalThis.VesperBrowserBody?.inspectLocalMedia(src, location.origin,undefined,
          player.readyState>=1 && playerFacts?.durationSeconds>0 ? playerFacts.kind : null);
        localMediaProof = original;
        if (!isCurrentRequest(request)) {
          void reportMediaFailure('binding', result?.code || 'source-changed', lookup, { refresh, quick, attemptedBody }, currentWitness);
          return;
        }
        if (!original) currentWitness = playerFragmentWitness(player, binding);
        const tracks = !original && currentWitness?.tracks;
        const retained = assessRetainedPlayback(player, binding, tracks, playerFacts);
        playbackCopyReason = retained?.reason;
        if(retained?.verdict==='reconstructable-playback'){
          mseExportTracks=tracks;
          original=retained;
        }
      }
      if (!isCurrentRequest(request)) return;
      if (original && playerSource(player) === src && playback.get(player) === binding
          && player.srcObject === binding.srcObject && !player.mediaKeys && !protectedVideos.has(player)) {
        const audio = original.mime.startsWith('audio/');
        const height = !audio && player.videoHeight > 0 ? player.videoHeight + 'p' : '';
        const copyFormats = {
          browserBody: true,
          browserBodyProof: formats?.browserBodyProof || null,
          mseExportTracks, localMediaProof,
          title: formats?.title || title,
          selectionNeedsChoice: formats?.browserBodyProof?.controlledRedirect === true,
          selectionNotice: formats?.browserBodyProof?.controlledRedirect === true
            ? 'Select the detected browser file to confirm this independent source.' : undefined,
          choices: [{
            index: 0, label: mseExportTracks ? 'Playback copy' : formats?.browserBodyProof?.controlledRedirect ? 'Detected browser file' : audio ? 'Original audio' : 'Original quality',
            detail: formats?.browserBodyProof?.controlledRedirect ? 'Unconfirmed playback match' : height || (audio ? 'Audio' : 'Video'), container: original.container,
            sizeBytes: original.sizeBytes, canClip: false
          }]
        };
        if (weakSources) formats = { ...formats, retainedAlternative: copyFormats };
        else formats = copyFormats;
      }
    }
    if (!formats?.browserBody && missingFormats) {
      if (await recoverPicker(result, lookup, request, 'formats', playerWitness)) return;
      if (!isCurrentRequest(request)) return;
      lookup.phase = 'choices';
      const isAudio = playerFacts?.kind === 'audio';
      const message = errorMessage(result, current && player.readyState >= 1, isAudio);
      if (playbackCopyReason === 'playback-incomplete')
        message.append(isAudio
          ? ' Only part of this audio is buffered.'
          : ' Chrome has only part of this playback available to copy.');
      else if (playbackCopyReason === 'playback-start-missing')
        message.append(' Chrome did not retain the start of every track.');
      else if (playbackCopyReason === 'playback-edited-timeline')
        message.append(' The player edited the playback timeline, so VESPER cannot make a complete copy.');
      else if (playbackCopyReason === 'playback-storage-limit')
        message.append(' Chrome reached the storage limit for this playback copy.');
      else if (playbackCopyReason === 'playback-storage-unavailable')
        message.append(' Chrome could not access temporary storage for this playback copy.');
      if (!['protected', 'blocked', 'region-restricted'].includes(result?.code))
        appendRetry(message, () => loadFormats(true), result?.data?.retryAt);
      appendMediaFailureDetails(message, reportMediaFailure('formats', result?.ok ? 'no-choices' : result?.code,
        lookup, { ...result?.data?.mediaFailure, refresh, quick, attemptedBody,
          ...(playbackCopyReason ? { reason: playbackCopyReason } : {}),
          status: result?.data?.status, native: result?.data?.resolver }, currentWitness));
      if (playbackCopyReason === 'playback-incomplete' && current && !lookup.preview
          && !workerMediaSource(player) && !activeBrowserCopy && !player.mediaKeys && !protectedVideos.has(player)
          && mayWaitForPlayback(result,currentWitness?.tracks,duration)) {
        const footer = element('div','foot');
        const wait = element('button','vesper-button primary','Copy when ready');
        wait.onclick = () => {
          if (!isCurrentRequest(request) || !wait.isConnected) return;
          void startBrowserCopy({player,src,title,poster,duration,formats:{pendingMseTracks:currentWitness.tracks}});
        };
        message.append(' Keep playback running to complete the copy.');
        footer.append(wait);
        return renderShell(title,poster,duration,message,footer);
      }
      if (await tryAddressBarFallback(result, lookup, request, title, poster, duration)) return;
      if (result?.ok || ['no-media', 'no-reusable-source', 'browser-context', 'source-unavailable',
        'source-changed', 'source-expired'].includes(result?.code))
        return renderShell(title, poster, duration, message, ...desktopPageAction(title, request));
      return renderShell(title, poster, duration, message);
    }
    lookup.phase = 'choices';
    formats.playerLive = playerFacts?.live === true || formats.isLive === true;
    const pickerDuration = formats.playerLive ? null : formats.duration ?? duration;
    if (formats.sourceChoices?.length) {
      if (formats.sourceChoices.some(source => source.requiresConfirmation && !source.independentConfirmation)) {
        lookup.workerConfirmation = true;
        lookup.workerManifest = attachedManifest?.href || '';
        if (formats.sourceChoices.some(source => source.requiresDeclaration) && !lookup.workerManifest
            || !isCurrentRequest(request)) return;
      }
      const savedSource = keepSource ? chosenSources.get(player) : null;
      if (savedSource?.targetKey === targetKey) {
        const matches = formats.sourceChoices.filter(source => !source.requiresConfirmation && source.fingerprint === savedSource.fingerprint);
        if (matches.length === 1) return inspectSource(matches[0], title, poster, pickerDuration, formats.playerLive, true);
      }
      return renderSourceChoices(title, poster, pickerDuration, formats);
    }
    const restored = restorePickerDraft(formats, targetKey, player);
    choice = restored.choice;
    if (quick && choice && !formats.sourceChoices?.length && !formats.selectionNeedsChoice
        && !formats.audioNeedsChoice && !formats.subtitlesNeedChoice) {
      return deliver(formats.title || title, formats.thumbnail || poster, pickerDuration,
        formats, choice.index, formats.browserBody || formats.browserChoice ? 'download' : await VesperBrowserPreferences.readDownloadAction(), request, restored.intent);
    }
    renderChoices(formats.title || title, formats.thumbnail || poster, pickerDuration,
      formats, false, restored.useOriginal, restored.useM4a);
  }

  // Last resort: ask the desktop for formats from the actual address bar.
  // A page-wide result is not proof of player identity; require a format choice.
  async function tryAddressBarFallback(result, lookup, request, title, poster, duration) {
    const code = result?.ok ? 'no-choices' : result?.code;
    const player = lookup?.player;
    if (!player || lookup.addressBarAttempted || !isCurrentRequest(request) || document.hidden
        || result?.ok && (result.data?.choices?.length || result.data?.sourceChoices?.length)
        || player.mediaKeys || protectedVideos.has(player) || player.duration === Infinity
        || Date.parse(result?.data?.retryAt) > Date.now() || [401,429].includes(result?.data?.status)
        || !['no-choices','no-media','no-reusable-source','browser-context','unavailable','unsupported',
          'source-unavailable','source-changed','source-expired','site-refused','network','timeout','resolver-error',
          'copy-failed','proof-unavailable','playback-wait-timeout'].includes(code)) return false;
    lookup.addressBarAttempted = true;
    lookup.phase = 'discover';
    lookup.discoverySettled = false;
    lookup.attempt = globalThis.crypto?.randomUUID?.();
    const loading = element('div', 'msg', 'Checking page address…');
    loading.setAttribute('role', 'status');
    renderShell(title, poster, duration, loading);
    const reply = await send({type:'media-options', addressBarFallback:true, caseId:lookup.caseId,
      attempt:lookup.attempt, pageUrl:lookup.pageUrl, generation:lookup.generation,
      playerKey:lookup.playerKey, playerUrl:lookup.formatSrc});
    lookup.discoverySettled = true;
    if (!isCurrentRequest(request)) return true;
    lookup.phase = 'choices';
    if (!reply?.ok || !reply.data?.choices?.length) return false;
    const formats = reply.data;
    formats.selectionNeedsChoice = true;
    formats.selectionNotice = 'Found media from the page address. Confirm the intended format before downloading.';
    formats.playerLive = formats.isLive === true;
    retainedPickerDraft = null;
    choice = formats.choices[0];
    renderChoices(formats.title || 'Page media', formats.thumbnail || '',
      formats.playerLive ? null : formats.duration ?? null, formats);
    return true;
  }

  function showBrowserCopy(copy, request) {
    const status = element('div', 'msg', copy.status);
    status.setAttribute('role', 'status');
    copy.statusElement = status;
    copy.request = request;
    const footer = element('div', 'foot');
    const cancel = element('button', 'vesper-button', 'Cancel');
    cancel.onclick = () => {
      copy.cancelledByUser = true;
      copy.controller.abort();
      cancel.disabled = true;
      status.textContent = 'Cancelling…';
    };
    footer.append(cancel);
    renderShell(copy.title, copy.poster, copy.duration, status, footer);
  }

  const noteBrowserCopy = (caseId, attempt, stage, receipt, error, cancelled) =>
    VesperBrowserBody.noteOutcome(caseId, attempt, stage, receipt, error, cancelled, send);

  async function startBrowserCopy({ player, src, title, poster, duration, formats }) {
    if (activeBrowserCopy || generatedCopy || globalThis.VesperGeneratedCapture?.active() || !panelMedia || !isCurrentRequest(panelRequest)
        || player.mediaKeys || protectedVideos.has(player) || playerSource(player) !== src) return;
    const controller = new AbortController();
    const copy = { player, src, title, poster, duration, controller,
      panelMedia: { ...panelMedia, copyAttempt: globalThis.crypto?.randomUUID?.() }, status: 'Preparing download…' };
    activeBrowserCopy = copy;
    showBrowserCopy(copy, panelRequest);
    // The copy can outlive the picker. Navigation, extension retirement and Cancel stop it.
    let lastUpdate = 0;
    try {
      const binding = playback.get(player);
      if (!binding || binding.src !== src || binding.generation !== copy.panelMedia.generation)
        throw new Error('The selected player changed.');
      const onProgress = (received, total) => {
        copy.received = received;
        copy.total = total;
        if (player.mediaKeys || protectedVideos.has(player) || playback.get(player) !== binding) {
          controller.abort();
          return;
        }
        const now = Date.now();
        if (received !== total && now - lastUpdate < 150) return;
        lastUpdate = now;
        copy.status = !total ? 'Downloading…' : received === total ? 'Verifying download…'
          : 'Downloading · ' + Math.floor(received * 100 / total) + '%';
        if (copy.statusElement?.isConnected) copy.statusElement.textContent = copy.status;
      };
      const options = { title, signal: controller.signal, onProgress,
        correlation: { caseId: copy.panelMedia.caseId, attempt: copy.panelMedia.copyAttempt } };
      let receipt;
      if (formats.mseExportTracks || formats.pendingMseTracks) {
        const isCurrent = () => playback.get(player) === binding && matchesPickerPlayer(copy.panelMedia)
          && copy.panelMedia.documentIdentity === VesperPlayerSource.identity(pageAddress());
        let tracks = formats.mseExportTracks;
        if (formats.pendingMseTracks) {
          const currentProblem = () => {
            if (!alive() || butterflyHidden()) return 'capture-disabled';
            if (!isCurrent()) return 'player-changed';
            if (!Number.isFinite(player.duration) || Math.abs(player.duration-duration)>0.05) return 'duration-changed';
            if (workerMediaSource(player)) return 'worker-source';
            return null;
          };
          tracks = await awaitPlaybackCopy({initial:formats.pendingMseTracks,duration,signal:controller.signal,
            currentProblem,inspect:()=>playerFragmentWitness(player,binding).tracks,
            assess:t=>assessRetainedPlayback(player,binding,t,{durationSeconds:player.duration}),
            authorize:()=>send({type:'playback-copy-gate',pageUrl:copy.panelMedia.pageUrl,playerPageUrl:copy.panelMedia.pageUrl}),
            onStatus:status=>{copy.status=status;if(copy.statusElement?.isConnected)copy.statusElement.textContent=status;}});
        }
        receipt = await VesperBrowserBody.exportMseBuffer({ ...options, player, tracks,
          pageUrl: copy.panelMedia.pageUrl, isCurrent });
      } else if (formats.browserBodyProof?.workerFetch) {
        const witness = playerFragmentWitness(player, binding);
        receipt = await VesperBrowserBody.copyWorkerMedia({ ...options, proof: formats.browserBodyProof, player: {
          playerKey: copy.panelMedia.playerKey, playerUrl: src, pageUrl: copy.panelMedia.pageUrl, playerPageUrl: copy.panelMedia.pageUrl,
          generation: binding.generation, mediaChangedAt: binding.changedAt, playerCanonicalUrls: witness.canonicalUrls,
          multiplePlayers: hasOtherPlayer(player),
          playerResourceFingerprints: witness.fingerprints, playerPartialFingerprints: witness.partial, workerMediaSource: workerMediaSource(player),
          serviceWorkerPlayback: serviceWorkerPlayback(player)
        } });
      } else {
        let mediaProof;
        if (formats.browserBodyProof) {
          const reply = await send({ type: 'browser-body-media-proof', playerUrl: src,
            pageUrl: copy.panelMedia.pageUrl, playerPageUrl: copy.panelMedia.pageUrl,
            generation: binding.generation, mediaChangedAt: binding.changedAt, playerCrossOrigin: player.crossOrigin,
            workerMediaSource: workerMediaSource(player), serviceWorkerPlayback: serviceWorkerPlayback(player) });
          if (!reply?.ok || reply.data.workerFetch || !VesperBrowserBody.sameMediaProof(formats.browserBodyProof, reply.data)
              || playback.get(player) !== binding || !matchesPickerPlayer(copy.panelMedia) || controller.signal.aborted)
            throw Object.assign(new Error('No verified browser file is available.'), { code: reply?.code || 'proof-unavailable' });
          mediaProof = reply.data;
        }
        receipt = await VesperBrowserBody.copyBlob({ ...options, url: src, origin: location.origin, mediaProof,
          localMediaProof:formats.localMediaProof });
      }
      noteBrowserCopy(copy.panelMedia.caseId, copy.panelMedia.copyAttempt, 'browser-copy', receipt);
      if (copy.request === panelRequest && isCurrentRequest(copy.request))
        await confirmSend('Sent to VESPER', copy.request).catch(() => {});
    } catch (error) {
      noteBrowserCopy(copy.panelMedia.caseId, copy.panelMedia.copyAttempt, 'browser-copy', null, error, copy.cancelledByUser);
      const failedBinding = playback.get(player);
      const failedWitness = !copy.cancelledByUser && (formats.mseExportTracks || formats.pendingMseTracks)
        && failedBinding?.generation === copy.panelMedia.generation && failedBinding.src === src
        ? playerFragmentWitness(player, failedBinding) : undefined;
      const report = !copy.cancelledByUser && reportMediaFailure('browser-copy',
        error?.code || (controller.signal.aborted ? 'source-changed' : 'copy-failed'), copy.panelMedia, {
          bytes: copy.received, total: copy.total, native: error?.name, status: error?.status, reason: error?.reason,
          expectedDurationMs: formats.pendingMseTracks && Number.isFinite(duration) ? Math.round(duration*1000) : undefined,
          bodyProof: (formats.mseExportTracks || formats.pendingMseTracks) ? 'mse' : formats.browserBodyProof ? 'http' : 'blob'
        }, failedWitness);
      if (copy.request === panelRequest && isCurrentRequest(copy.request)) {
        const uncertain = error?.code === 'uncertain-finish';
        const message = element('div', 'msg bad', uncertain
          ? 'Copy outcome is uncertain. Check the VESPER queue before attempting another copy.'
          : controller.signal.aborted ? 'Browser copy stopped. No completion was confirmed.'
          : error?.code === 'playback-wait-timeout' ? 'Playback copy stopped waiting for missing data. No partial file was saved.'
          : error?.reason === 'retention-lost' || error?.reason === 'retention-reset' || error?.reason === 'edited-timeline'
            ? 'Chrome no longer has a complete copy of this playback.'
          : error?.code === 'source-changed' ? 'Playback changed. Try again from the same song or video.'
          : 'Could not download this format.');
        if (!uncertain) appendRetry(message, () => loadFormats(true));
        if (report) appendMediaFailureDetails(message, report);
        if (!uncertain && !copy.cancelledByUser && !controller.signal.aborted) {
          if (activeBrowserCopy === copy) activeBrowserCopy = null;
          const failure = {code:error?.code || 'copy-failed', data:{status:error?.status}};
          if (await tryAddressBarFallback(failure, panelMedia, copy.request, title, poster, duration)) return;
        }
        renderShell(title, poster, duration, message);
      }
    } finally {
      if (activeBrowserCopy === copy) activeBrowserCopy = null;
    }
  }

  function declaredManifest(identity, player) {
    if (!identity) return;
    const urls = new Set();
    for (const script of [...document.querySelectorAll('script[type="application/ld+json"]')].slice(0, 6)) {
      if (script.textContent.length > 64 * 1024) continue;
      try {
        const json = JSON.parse(script.textContent);
        const entries = Array.isArray(json) ? json : Array.isArray(json?.['@graph']) ? json['@graph'] : [json];
        for (const entry of entries.slice(0, 12)) {
          if (entry?.['@type'] !== (player?.tagName === 'AUDIO' ? 'AudioObject' : 'VideoObject') || ![entry.url, entry['@id'], entry.embedUrl].some(url => VesperPlayerSource.identity(url) === identity)) continue;
          const url = VesperPlayerSource.http(entry.contentUrl);
          if (url) urls.add(url.href);
        }
      } catch { /* This page did not expose usable media metadata. */ }
    }
    if (urls.size === 1) return urls.values().next().value;
  }

  function renderShell(title, poster, seconds, ...body) {
    const clock = seconds ? `${Math.floor(seconds / 3600) ? Math.floor(seconds / 3600) + ':' : ''}${String(Math.floor(seconds / 60) % 60).padStart(Math.floor(seconds / 3600) ? 2 : 1, '0')}:${String(Math.floor(seconds % 60)).padStart(2, '0')}` : '';
    const head = element('div', 'head');
    const audio = panelMedia?.player?.tagName === 'AUDIO';
    const thumb = element('div', audio ? 'thumb audio-thumb' : 'thumb');
    if (audio && !/^https?:\/\//i.test(poster || '')) {
      thumb.textContent = '♫';
      thumb.setAttribute('aria-hidden', 'true');
    }
    if (/^https?:\/\//i.test(poster || '')) thumb.style.backgroundImage = `url("${poster.replace(/"/g, '%22')}")`;
    const labels = element('div');
    labels.append(element('div', 't', title), element('div', 'd', clock));
    const close = element('button', 'x', '×');
    close.setAttribute('aria-label', 'Close');
    close.onclick = () => { closePanel(); button.focus({ preventScroll: true }); };
    head.append(thumb, labels, close);
    panel.replaceChildren(head, ...body);
    place();
    return close;
  }

  function collectionName(kind) {
    return ({ playlist: 'playlist', dynamicmix: 'mix', album: 'album',
      channel: 'channel', feed: 'feed', shortformfeed: 'feed' })[kind] || 'collection';
  }

  function desktopPageAction(title, request) {
    const selected = VesperPlayerSource.http(panelMedia?.pageUrl);
    const frame = VesperPlayerSource.http(pageAddress());
    if (!selected || selected.origin !== frame?.origin) return [];
    const footer = element('div', 'foot');
    const controls = collectionPickerControls(title, request);
    footer.append(controls.browse);
    return [controls.status, footer];
  }

  function collectionPickerControls(title, request, formats = null) {
    const name = formats ? collectionName(formats.collectionKind) : 'page';
    const actionLabel = formats ? `Browse ${name}` : 'Find media on this page in VESPER';
    const openedPage = panelMedia?.documentPage || pageAddress();
    const browse = element('button', 'vesper-button collection-browse', actionLabel);
    browse.title = actionLabel;
    browse.setAttribute('aria-label', actionLabel);
    const status = element('small', 'hint');
    status.setAttribute('role', 'status');
    status.hidden = true;
    browse.onclick = async () => {
      if (!browse.isConnected || !panelMedia || !isCurrentRequest(request) || browse.disabled) return;
      const selected = VesperPlayerSource.http(panelMedia.pageUrl);
      const collection = VesperPlayerSource.http(formats?.collectionUrl);
      const frame = VesperPlayerSource.http(pageAddress());
      // Keep the resolver's collection URL when it belongs to this frame's origin.
      const pageUrl = collection && collection.origin === frame?.origin ? collection.href
        : selected && selected.origin === frame?.origin ? selected.href : null;
      if (!pageUrl || openedPage !== pageAddress()) {
        status.hidden = false;
        status.textContent = 'The page changed or the address is unavailable. Reopen the picker.';
        status.classList.add('bad');
        place(true);
        return;
      }
      browse.disabled = true;
      browse.title = 'Opening VESPER…';
      status.hidden = false;
      status.textContent = formats ? 'Choose checked entries and confirm in VESPER.'
        : 'Choose the intended media in the desktop window.';
      status.classList.remove('bad');
      place(true);
      try {
        const reply = await send({ type: 'native-picker', pageUrl, title, ...(formats ? {reviewCollection: true} : {}) });
        if (!browse.isConnected || !isCurrentRequest(request)) return;
        browse.disabled = false;
        browse.title = actionLabel;
        if (reply?.ok && ['review-opened','review-submitting'].includes(reply.code)) {
          status.textContent = 'Continue in the desktop media review. Downloads are added only after you confirm.';
        } else if (reply?.ok) {
          const results = reply.results || [];
          const accepted = results.filter(result => !result.subtitle && acceptedMediaResult(result)).length;
          const refused = results.filter(result => !acceptedMediaResult(result)).length;
          status.textContent = `${accepted} ${accepted === 1 ? 'item' : 'items'} added${refused ? ` · ${refused} couldn’t be added` : ''}.`;
        } else {
          status.textContent = errorMessage(reply).textContent;
          status.classList.toggle('bad', reply?.code !== 'cancelled');
        }
        place(true);
      } catch {
        if (!browse.isConnected || !isCurrentRequest(request)) return;
        browse.disabled = false;
        browse.title = actionLabel;
        status.textContent = `VESPER could not open this ${name}.`;
        status.classList.add('bad');
        place(true);
      }
    };
    return { browse, status };
  }

  function renderChoices(title, poster, seconds, formats, expanded = false, useOriginal = false, useM4a = true) {
    const request = panelRequest;
    const originalPresets = useOriginal ? formats.originalChoices : formats.choices;
    const selectedAudio = formats.audioOutputs?.find(entry => entry.choice.index === formats.selectedAudio)?.choice;
    const audioChoice = selectedAudio || (useM4a ? formats.audioM4a : null);
    const presets = audioChoice ? originalPresets.map(c => c.label === 'Audio only' ? audioChoice : c) : originalPresets;
    const intent = formats.intent ||= { audioTrack: null, subtitles: [], includeAutoSubtitles: false, embedSubtitles: false };
    const draft = formats.trimDraft ||= { enabled: false, start: '', end: '' };
    const visibleIndexes = new Set(presets.map(option => option.index));
    const moreFormats = (formats.more || []).filter(option => {
      if (visibleIndexes.has(option.index)) return false;
      visibleIndexes.add(option.index);
      return true;
    });
    const all = expanded ? [...presets, ...moreFormats] : presets;
    const output = element('label', 'output', 'Output');
    const mode = element('select');
    output.append(mode);
    const list = element('div', 'list');
    list.setAttribute('role', 'radiogroup');
    list.setAttribute('aria-label', 'Download format');
    const rows = [];
    const downloadButtons = [];
    let collectionControls = null;
    let selectionNotice = null;
    const noticeText = () => [formats.selectionNotice,
      formats.audioNeedsChoice && 'Your selected audio track is unavailable. Choose an audio track.',
      formats.subtitlesNeedChoice && 'Your subtitle selection changed. Review it before downloading.'
    ].filter(Boolean).join(' ');
    const needsChoice = () => formats.selectionNeedsChoice || formats.audioNeedsChoice || formats.subtitlesNeedChoice;
    function updateNotice() {
      if (!selectionNotice) return;
      const text = noticeText();
      selectionNotice.textContent = text;
      selectionNotice.hidden = !text;
    }
    function saveDraft() {
      if (!panelMedia?.targetKey || needsChoice()) return;
      retainedPickerDraft = {
        targetKey: panelMedia.targetKey,
        player: panelMedia.player,
        choiceKey: pickerOptionKey(choice),
        useOriginal,
        useM4a,
        intent: { ...intent, subtitles: [...intent.subtitles] },
        trimDraft: { ...draft }
      };
    }
    function updateOutput(index) {
      const isPreset = index >= 0 && index < presets.length;
      const audio = isPreset && choice.label === 'Audio only';
      output.hidden = !isPreset || !(audio ? formats.audioOutputs?.length > 1 || formats.audioM4a : formats.originalChoices?.length);
      if (output.hidden) return;
      const kind = audio ? 'audio' : 'video';
      if (mode.dataset.kind !== kind) {
        const labels = audio ? formats.audioOutputs?.map(entry => entry.label) || ['M4A (compatible)', 'Original audio'] : ['MP4 (compatible)', 'Original format'];
        mode.replaceChildren(...labels.map(name => element('option', '', name)));
        mode.dataset.kind = kind;
      }
      mode.selectedIndex = audio && formats.audioOutputs ? Math.max(0, formats.audioOutputs.findIndex(entry => entry.choice.index === choice.index)) : (audio ? !useM4a : useOriginal) ? 1 : 0;
    }
    function select(index, focus, userSelected = false) {
      if (index >= 0) choice = all[index];
      if (userSelected) {
        formats.selectionNeedsChoice = false;
        formats.selectionNotice = '';
        updateNotice();
      }
      if (pinned && presets.includes(choice)) { pinned.remove(); pinned = null; }
      for (const [i, option] of rows.entries()) {
        option.setAttribute('aria-checked', String(i === index));
        option.querySelector('.tick').textContent = i === index ? '✓' : '';
        option.tabIndex = i === index ? 0 : -1;
      }
      updateOutput(index);
      refreshClip();
      if (userSelected || !formats.selectionNeedsChoice) saveDraft();
      if (focus) rows[index].focus();
    }
    for (const c of all) {
      const option = element('button', 'opt');
      option.setAttribute('role', 'radio');
      const labels = element('span');
      const size = Number.isSafeInteger(c.sizeBytes) && c.sizeBytes > 0
        ? (c.sizeEstimated ? '≈ ' : '') + (c.sizeBytes >= 1073741824
          ? (c.sizeBytes / 1073741824).toFixed(2) + ' GiB'
          : (c.sizeBytes / 1048576).toFixed(1) + ' MiB') : '';
      labels.append(element('b', '', c.label),
        element('small', '', [c.detail, size].filter(Boolean).join(' · ')));
      const [icon, tone] = { 'Best quality': ['♕', 'best'], Balanced: ['▣', 'balanced'],
        Smallest: ['▪', ''], 'Audio only': ['♫', 'audio'] }[c.label] || ['›', ''];
      const mark = element('span', 'icon ' + tone, icon);
      mark.setAttribute('aria-hidden', 'true');
      option.append(mark, labels);
      if (c.container) option.append(element('span', 'kind', c.container));
      option.append(element('span', 'tick'));
      const index = rows.length;
      option.onclick = () => {
        if (option.isConnected && isCurrentRequest(request)) select(index, false, true);
      };
      option.onkeydown = e => {
        const offset = { ArrowUp: -1, ArrowLeft: -1, ArrowDown: 1, ArrowRight: 1 }[e.key];
        if (!offset || !option.isConnected || !isCurrentRequest(request)) return;
        e.preventDefault();
        e.stopPropagation();
        select((index + offset + all.length) % all.length, true, true);
      };
      rows.push(option);
      list.append(option);
    }
    mode.onchange = () => {
      if (!mode.isConnected || output.hidden || !isCurrentRequest(request)) return;
      let original = useOriginal, m4a = useM4a;
      if (mode.dataset.kind === 'audio') {
        m4a = mode.selectedIndex === 0;
        choice = formats.audioOutputs?.[mode.selectedIndex]?.choice || (m4a ? formats.audioM4a : originalPresets.find(c => c.label === 'Audio only'));
        formats.selectedAudio = choice?.index;
      } else {
        original = mode.selectedIndex === 1;
        const next = original ? formats.originalChoices : formats.choices;
        choice = next.find(c => c.label === choice.label) || next[0];
      }
      renderChoices(title, poster, seconds, formats, expanded, original, m4a);
      saveDraft();
      panel.querySelector('.output select')?.focus({ preventScroll: true });
    };
    // A choice picked from the expanded list stays visible when the list collapses.
    let pinned = null;
    if (!expanded && moreFormats.includes(choice)) {
      pinned = element('button', 'opt pinned');
      pinned.setAttribute('role', 'radio');
      pinned.setAttribute('aria-checked', 'true');
      pinned.append(element('b', '', 'Selected: ' + choice.label));
      pinned.onclick = () => {
        if (isCurrentRequest(request)) renderChoices(title, poster, seconds, formats, true, useOriginal, useM4a);
      };
      pinned.onkeydown = event => {
        const direction = { ArrowUp: -1, ArrowLeft: -1, ArrowDown: 1, ArrowRight: 1 }[event.key];
        if (!direction || !pinned?.isConnected || !isCurrentRequest(request)) return;
        event.preventDefault(); event.stopPropagation();
        select(direction > 0 ? 0 : rows.length - 1, true, true);
      };
      list.prepend(pinned);
    }
    const clip = element('div', 'clip');
    const clipToggle = element('label');
    const clipBox = element('input');
    clipBox.type = 'checkbox';
    clipBox.checked = draft.enabled;
    clip.classList.toggle('expanded', clipBox.checked);
    clipToggle.append(clipBox, element('span', '', 'Trim'));
    const clipFields = element('div', 'fields');
    const clipError = element('div', 'clip-error');
    clipError.setAttribute('role', 'status');
    clipError.hidden = true;
    const hasDuration = formats.playerLive !== true && Number.isFinite(seconds)
      && seconds >= 0.1 && seconds <= 31_536_000;
    const startField = element('input'), endField = element('input');
    const timeFields = element('div', 'trim-values');
    for (const [field, key, label] of [[startField, 'start', 'Start'], [endField, 'end', 'End']]) {
      const row = element('label', 'trim-value');
      row.append(element('small', '', label));
      field.type = 'text';
      field.inputMode = 'numeric';
      field.value = clockText(parseClock(draft[key]) ?? (key === 'start' ? 0 : hasDuration ? seconds : 60));
      draft[key] = field.value;
      field.placeholder = key === 'start' ? '0:00' : hasDuration ? clockText(seconds) : '1:00';
      field.setAttribute('aria-label', label + ' time');
      field.oninput = () => { draft[key] = field.value; clipError.hidden = true; saveDraft(); };
      row.append(field);
      timeFields.append(row);
    }
    let rangeTrack = null, startSlider = null, endSlider = null;
    let selectedStart = parseClock(startField.value) ?? 0;
    let selectedEnd = parseClock(endField.value) ?? (hasDuration ? seconds : 60);
    const sliderMax = hasDuration ? Math.floor(seconds * 10) / 10 : 0;
    const timeStep = 0.1;
    const clampTime = value => Math.max(0, Math.min(sliderMax, Math.round(value * 10) / 10));

    if (hasDuration && sliderMax >= timeStep) {
      rangeTrack = element('div', 'trim-range');
      startSlider = element('input');
      endSlider = element('input');
      for (const [slider, label] of [[startSlider, 'Start'], [endSlider, 'End']]) {
        slider.type = 'range';
        slider.min = '0';
        slider.max = String(sliderMax);
        slider.step = String(timeStep);
        slider.setAttribute('aria-label', 'Trim ' + label.toLowerCase());
        rangeTrack.append(slider);
      }
      selectedStart = clampTime(selectedStart);
      selectedEnd = clampTime(selectedEnd);
      if (selectedEnd - selectedStart < timeStep) {
        selectedStart = 0;
        selectedEnd = sliderMax;
      }

      function syncRange(active, updateText) {
        const gap = Math.min(timeStep, sliderMax);
        if (active === 'start') selectedStart = clampTime(startSlider.valueAsNumber);
        if (active === 'end') selectedEnd = clampTime(endSlider.valueAsNumber);
        selectedStart = Math.min(selectedStart, Math.max(0, selectedEnd - gap));
        selectedEnd = Math.max(selectedEnd, Math.min(sliderMax, selectedStart + gap));
        startSlider.max = String(Math.max(0, selectedEnd - gap));
        endSlider.min = String(Math.min(sliderMax, selectedStart + gap));
        startSlider.value = String(selectedStart);
        endSlider.value = String(selectedEnd);
        rangeTrack.style.setProperty('--range-start', `${selectedStart / sliderMax * 100}%`);
        rangeTrack.style.setProperty('--range-end', `${selectedEnd / sliderMax * 100}%`);
        if (updateText) {
          startField.value = draft.start = clockText(selectedStart);
          endField.value = draft.end = clockText(selectedEnd);
        }
      }

      startSlider.oninput = () => { syncRange('start', true); clipError.hidden = true; saveDraft(); };
      endSlider.oninput = () => { syncRange('end', true); clipError.hidden = true; saveDraft(); };
      for (const [field, key] of [[startField, 'start'], [endField, 'end']]) {
        field.onchange = () => {
          const value = parseClock(field.value);
          if (value === null || value < 0 || value > seconds) return;
          const nextStart = key === 'start' ? value : parseClock(startField.value);
          const nextEnd = key === 'end' ? value : parseClock(endField.value);
          if (nextStart === null || nextEnd === null || nextEnd <= nextStart) return;
          selectedStart = clampTime(nextStart);
          selectedEnd = clampTime(nextEnd);
          if (selectedEnd <= selectedStart) return;
          syncRange('', true);
          clipError.hidden = true;
          saveDraft();
        };
      }
      syncRange('', true);
    }
    clipFields.append(timeFields);
    if (rangeTrack) clipFields.append(rangeTrack);
    const clipNote = element('small', 'hint');
    clipNote.className = 'clip-note';
    clipNote.setAttribute('role', 'status');
    clipBox.onchange = () => {
      draft.enabled = clipBox.checked;
      clip.classList.toggle('expanded', clipBox.checked);
      refreshClip();
      saveDraft();
      place(true);
    };
    clip.append(clipToggle, clipFields, clipNote, clipError);

    function refreshClip() {
      const support = clipAvailability(choice, seconds, formats.playerLive === true);
      const canClip = support.available;
      clip.hidden = false;
      clipBox.disabled = !canClip && !draft.enabled;
      clipFields.hidden = !canClip || !draft.enabled;
      clipNote.hidden = canClip && !draft.enabled;
      clipError.hidden = true;
      clipNote.textContent = support.reason;
      for (const action of downloadButtons)
        action.disabled = !!needsChoice() || draft.enabled && !canClip;
    }
    const body = [output, list];
    if (!formats.browserBody || draft.enabled) body.push(clip);
    if (noticeText()) {
      selectionNotice = element('div', 'msg', noticeText());
      body.unshift(selectionNotice);
    }
    if (formats.audioTracks?.length > 1 || formats.subtitleOptions?.length || formats.audioNeedsChoice || formats.subtitlesNeedChoice) {
      const advanced = element('details', 'languages');
      advanced.open = !!(formats.audioNeedsChoice || formats.subtitlesNeedChoice);
      const fields = element('div', 'language-fields');
      advanced.append(element('summary', 'vesper-button more', 'Language and subtitles'), fields);
      advanced.ontoggle = () => { if (advanced.isConnected) place(true); };
      if (formats.audioTracks?.length > 1 || formats.audioNeedsChoice) {
        const label = element('label', 'audio-track', 'Audio track'), tracks = element('select');
        const automatic = element('option', '', 'Original / automatic'); automatic.value = ''; tracks.append(automatic);
        for (const track of formats.audioTracks || []) { const option = element('option', '', track.label); option.value = track.id; tracks.append(option); }
        tracks.value = intent.audioTrack || '';
        if (formats.audioNeedsChoice) tracks.selectedIndex = -1;
        tracks.onchange = () => {
          intent.audioTrack = tracks.value || null;
          formats.audioNeedsChoice = false;
          updateNotice();
          refreshClip();
          saveDraft();
        };
        label.append(tracks); fields.append(label);
      }
      let embedSubtitleControl = null, embedLabel = null, embedHint = null;
      function updateEmbedAvailability() {
        const canEmbed = (formats.subtitleOptions || []).some(option =>
          option.embedSupported && intent.subtitles.includes(option.language));
        if (embedLabel) embedLabel.hidden = !canEmbed;
        if (embedHint) embedHint.hidden = !canEmbed;
        if (embedSubtitleControl) {
          embedSubtitleControl.disabled = !canEmbed;
          if (!canEmbed) {
            intent.embedSubtitles = false;
            embedSubtitleControl.checked = false;
          }
        }
      }
      for (const subtitle of formats.subtitleOptions || []) {
        const label = element('label', 'subtitle-choice'), check = element('input'); check.type = 'checkbox';
        check.checked = intent.subtitles.includes(subtitle.language);
        check.onchange = () => {
          intent.subtitles = check.checked ? [...new Set([...intent.subtitles, subtitle.language])] : intent.subtitles.filter(language => language !== subtitle.language);
          intent.includeAutoSubtitles = !!advanced.querySelector('input[data-auto=true]:checked');
          updateEmbedAvailability();
          saveDraft();
        };
        check.dataset.auto = String(subtitle.auto);
        label.append(check, element('span', '', subtitle.label + (subtitle.auto ? ' (automatic)' : '')));
        fields.append(label);
      }
      if ((formats.subtitleOptions || []).some(subtitle => subtitle.embedSupported)) {
        embedLabel = element('label', 'subtitle-choice');
        embedSubtitleControl = element('input');
        embedSubtitleControl.type = 'checkbox';
        embedSubtitleControl.checked = !!intent.embedSubtitles;
        embedSubtitleControl.onchange = () => { intent.embedSubtitles = embedSubtitleControl.checked; saveDraft(); };
        embedLabel.append(embedSubtitleControl, element('span', '', 'Add subtitles to video'));
        embedHint = element('small', 'hint', 'Adds a subtitle track inside the video. Separate subtitle files remain available.');
        fields.append(embedLabel, embedHint);
        updateEmbedAvailability();
      }
      if (formats.subtitlesNeedChoice) {
        const keep = element('button', 'vesper-button', intent.subtitles.length ? 'Confirm subtitles' : 'Continue without subtitles');
        keep.onclick = () => {
          if (!isCurrentRequest(request)) return;
          formats.subtitlesNeedChoice = false;
          keep.remove();
          updateNotice();
          refreshClip();
          saveDraft();
          (downloadButtons.find(action => !action.disabled) || panel.querySelector('.audio-track select') || list.querySelector('[tabindex="0"]'))?.focus({ preventScroll: true });
        };
        fields.append(keep);
      }
      body.push(advanced);
    }
    if (formats.hasMoreUnverifiedFormats) {
      body.push(element('div', 'msg', 'This format is verified. Other qualities have not been compared yet.'));
      const more = element('button', 'vesper-button more', 'Check more formats');
      more.onclick = () => {
        if (!isCurrentRequest(request) || more.disabled) return;
        more.disabled = true;
        void loadFormats(true, false);
      };
      body.push(more);
    } else if (moreFormats.length) {
      const more = element('button', 'vesper-button more', expanded ? 'Fewer formats ▴' : 'More formats ▾');
      more.setAttribute('aria-expanded', String(expanded));
      more.onclick = () => {
        if (!isCurrentRequest(request)) return;
        renderChoices(title, poster, seconds, formats, !expanded, useOriginal, useM4a);
        panel.querySelector('button.more')?.focus({ preventScroll: true });
      };
      body.push(more);
    }
    if (formats.hasRelatedCollection && !formats.browserChoice && !formats.browserBody) {
      collectionControls = collectionPickerControls(title, request, formats);
      body.push(collectionControls.status);
    }
    const footer = element('div', 'foot picker-foot');
    if (collectionControls) footer.append(collectionControls.browse);
    for (const mode of formats.browserChoice || formats.browserBody ? ['download'] : ['queue', 'download']) {
      const label = mode === 'download' ? 'Download' : 'Queue';
      const action = element('button', mode === 'download' ? 'vesper-button primary' : 'vesper-button', label);
      action.disabled = !!needsChoice() || draft.enabled && !clipAvailability(choice, seconds, formats.playerLive === true).available;
      downloadButtons.push(action);
      action.onclick = () => {
        if (!action.isConnected) return;
        let range;
        if (draft.enabled) {
          const support = clipAvailability(choice, seconds, formats.playerLive === true);
          const start = draft.start.trim() ? parseClock(draft.start) : 0;
          let end = draft.end.trim() ? parseClock(draft.end) : hasDuration ? seconds : null;
          if (hasDuration && end !== null && end <= seconds + 0.005) end = Math.min(end, seconds);
          if (!support.available || start === null || end === null || end <= start || end > seconds) {
            clipError.textContent = !support.available ? support.reason : 'Enter a valid start and end time within the media.';
            clipError.hidden = false;
            place(true);
            return;
          }
          range = { start, end };
        }
        void deliver(title, poster, seconds, formats, choice.index, mode, request, { ...intent, range });
      };
      footer.append(action);
    }
    select(pinned ? -1 : Math.max(0, all.indexOf(choice)), false);
    renderShell(title, poster, seconds, ...body, footer);
    if (formats.fromSourceChoice) {
      const sources = element('button', 'source-back', '← Sources');
      sources.setAttribute('aria-label','Back to sources');
      sources.onclick = () => { if (isCurrentRequest(request)) void loadFormats(true,false); };
      panel.querySelector('.head > div:nth-child(2)')?.prepend(sources);
      place(true);
    }
  }

  function renderSourceChoices(title, poster, seconds, formats) {
    const list = element('div', 'list');
    list.setAttribute('role', 'group');
    list.setAttribute('aria-label', 'Media sources');
    const matchesLength = source => Number.isFinite(seconds) && seconds > 0
      && Number.isFinite(source.durationSeconds) && Math.abs(source.durationSeconds - seconds) <= Math.max(1, seconds * 0.03);
    const hasMatch = formats.sourceChoices.some(matchesLength);
    const retained = formats.retainedAlternative;
    const sampledNative = formats.sourceChoices.some(source=>source.payloadSampleMatch === true);
    let copyOption = null;
    if (retained) {
      const request = panelRequest;
      const option = element('button', 'opt');
      const labels = element('span');
      labels.append(element('b', '', 'Playback copy'),
        element('small', '', 'Complete retained playback · no source guessing'));
      option.append(element('span', 'icon balanced', '›'), labels);
      option.onclick = () => {
        if (option.isConnected && isCurrentRequest(request))
          renderChoices(title, poster, seconds, { ...retained, fromSourceChoice:true }, false);
      };
      copyOption = option;
      if (!sampledNative) list.append(option);
    }
    const other = element('details', 'languages');
    other.append(element('summary', 'vesper-button more', 'Other detected sources'));
    const alternateList = element('div', 'list');
    other.append(alternateList);
    other.ontoggle = () => { if (other.isConnected) place(true); };
    for (const source of formats.sourceChoices) {
      const option = element('button', 'opt');
      const labels = element('span');
      labels.append(element('b', '', source.displayLabel || source.label),
        element('small', '', source.displayDetail || source.detail));
      option.append(element('span', 'icon balanced', '›'), labels);
      option.onclick = () => { if (option.isConnected) void inspectSource(source, title, poster, seconds, formats.playerLive === true); };
      // Duration can rank alternatives, but never establishes identity. Keep
      // other videos accessible instead of silently replacing the user's video.
      (retained && !source.payloadSampleMatch || hasMatch && !matchesLength(source) ? alternateList : list).append(option);
    }
    if (copyOption && sampledNative) list.append(copyOption);
    const prompt = retained && sampledNative ? 'A native source matches sampled playback bytes. Confirm the source, or copy the complete playback.'
      : retained ? 'The current playback is complete. Other detected sources have not been matched to this player.'
      : formats.sourceChoices.some(source => source.requiresConfirmation)
      ? 'Playback identity is unconfirmed. Choose a matching source before VESPER checks its formats.'
      : formats.sourceChoices.length === 1 ? 'Choose the source to see formats.'
        : 'Choose the source that matches your player.';
    const pageAction = !retained && formats.sourceChoices.every(source => source.requiresConfirmation)
      ? desktopPageAction(title, panelRequest) : [];
    renderShell(title, poster, seconds, element('div', 'msg', prompt), list,
      ...(alternateList.childElementCount ? [other] : []), ...pageAction);
  }

  // Explicitly selected post metadata is an independent rendition hint.
  function freshPostEvidence(player, page) {
    if (!player?.isConnected || player.readyState < 2 || player.mediaKeys || protectedVideos.has(player)
        || !/^(?:tiktok:\d{10,24}|instagram:[\w-]{1,128})$/.test(VesperPlayerSource.identity(page)||'')
        || hasOtherPlayer(player)
        || VesperPlayerSource.identity(pageForPlayer(player)) !== VesperPlayerSource.identity(page)) return {};
    const documentIdentity=VesperPlayerSource.identity(pageAddress());
    const feed=documentIdentity!==VesperPlayerSource.identity(page);
    const binding=playback.get(player);
    if (feed && (!/^https?:/.test(documentIdentity||'') || !binding?.changedAt
        || VesperPlayerSource.http(page)?.origin!==location.origin)) return {};
    const identity = VesperPlayerSource.identity(page);
    const site = identity.split(':')[0];
    const urls = site==='tiktok' ? VesperPlayerSource.tiktokPostMedia(page, id => document.getElementById?.(id)?.textContent, player.duration) : [];
    try {
      player.removeAttribute('data-vesper-post-declaration');
      player.setAttribute('data-vesper-post-identity',identity);
      player.dispatchEvent(new Event('vesper-post-declaration-request',{bubbles:true,composed:true}));
      const raw=player.getAttribute('data-vesper-post-declaration');
      if (raw && raw.length<=50000) {
        const declared=JSON.parse(raw);
        if (Array.isArray(declared)) for (const value of declared.slice(0,12)) {
          const url=VesperPlayerSource.declaredMediaUrl(value,site);
          if (url && !urls.includes(url) && urls.length<12) urls.push(url);
        }
      }
    } catch {} finally {
      player.removeAttribute('data-vesper-post-identity');
      player.removeAttribute('data-vesper-post-declaration');
    }
    return urls.length ? { postResourceUrls: urls, ...(feed ? {playerPageUrl:page,
      mediaChangedAt:binding.changedAt,playerHasMedia:true} : {}) } : {};
  }

  function freshParentEvidence(player) {
    const fingerprints = !player.mediaKeys && !protectedVideos.has(player)
      ? playerFragmentWitness(player, playback.get(player)).recent || [] : [];
    return {playerResourceFingerprints:fingerprints, playerFacts:{kind:VesperPlayerSource.playbackKind(player),
      durationSeconds:Number.isFinite(player.duration)&&player.duration>0?player.duration:undefined,
      height:Number.isFinite(player.videoHeight)&&player.videoHeight>0?player.videoHeight:undefined,
      live:player.duration===Infinity||undefined}};
  }

  async function inspectSource(source, title, poster, seconds, playerLive, remembered = false) {
    if (!panelMedia || !isCurrentRequest(panelRequest)) return;
    const request = panelRequest;
    const lookup = panelMedia;
    const { player, targetKey } = lookup;
    const loading = element('div', 'msg', 'Checking selected stream…');
    loading.setAttribute('role', 'status');
    renderShell(title, poster, seconds, loading);
    lookup.sourceAttempt = globalThis.crypto?.randomUUID?.();
    const result = await send({ type: 'media-source-select', caseId: lookup.caseId, attempt: lookup.sourceAttempt, sourceChoice: source.token,
      serviceWorkerPlayback: serviceWorkerPlayback(panelMedia.player),
      pageUrl: panelMedia.pageUrl, generation: panelMedia.generation, playerKey: panelMedia.playerKey, playerUrl: panelMedia.formatSrc,
      ...(source.requiresPlaybackWitness ? freshParentEvidence(player) : {}),
      ...(source.payloadSampleMatch ? {playerPayloadFingerprints:playerFragmentWitness(player,playback.get(player)).payloadFingerprints||[]} : {}),
      ...(source.requiresPostWitness ? freshPostEvidence(player, lookup.pageUrl) : {}),
      ...(source.requiresConfirmation && !remembered ? {
        workerMediaSource: workerMediaSource(player), manifestUrl: lookup.workerManifest,
        multiplePlayers: hasOtherPlayer(player)
      } : {}) });
    if (!isCurrentRequest(request)) {
      if (!result?.ok) void reportMediaFailure('source', result?.code, lookup);
      return;
    }
    if (result?.ok && result.data?.choices?.length) {
      const formats = result.data;
      const fingerprint = /^[a-f0-9]{64}$/i.test(formats.deliveryFingerprint || '') ? formats.deliveryFingerprint : null;
      if (remembered && source.fingerprint !== fingerprint) {
        chosenSources.delete(player);
        return loadFormats(true, false);
      }
      const previous = chosenSources.get(player);
      if (!fingerprint || previous?.fingerprint !== fingerprint) retainedPickerDraft = null;
      if (fingerprint && !source.requiresConfirmation) chosenSources.set(player, { targetKey, fingerprint });
      else chosenSources.delete(player);
      formats.requiresPlaybackWitness = source.requiresPlaybackWitness;
      formats.payloadSampleMatch = source.payloadSampleMatch;
      formats.requiresPostWitness = source.requiresPostWitness;
      formats.fromSourceChoice = true;
      formats.playerLive = playerLive || formats.isLive === true;
      const restored = restorePickerDraft(formats, targetKey, player);
      choice = restored.choice;
      return renderChoices(formats.title || title, formats.thumbnail || poster,
        formats.playerLive ? null : formats.duration ?? seconds, formats, false, restored.useOriginal, restored.useM4a);
    }
    if (remembered) chosenSources.delete(player);
    if (await recoverPicker(result, lookup, request, 'source')) return;
    if (!isCurrentRequest(request)) return;
    const message = result?.code === 'unavailable'
      ? element('div', 'msg bad', 'This source couldn’t be opened.')
      : errorMessage(result);
    appendRetry(message, () => loadFormats(true, false), result?.data?.retryAt, 'Back to sources');
    appendMediaFailureDetails(message, reportMediaFailure('source', result?.ok ? 'no-choices' : result?.code, lookup,
      { status: result?.data?.status, native: result?.data?.resolver }));
    if (await tryAddressBarFallback(result, lookup, request, title, poster, seconds)) return;
    renderShell(title, poster, seconds, message);
  }

  const acceptedMediaResult = result => ['started', 'queued', 'already-submitted'].includes(result?.status);

  async function deliver(title, poster, seconds, formats, formatChoice, mode, request, intent = {}) {
    if (!isCurrentRequest(request)) return;
    if (formats.browserBody) {
      if (mode !== 'download' || intent.range || intent.audioTrack || intent.subtitles?.length) return;
      return startBrowserCopy({ player: panelMedia.player, src: panelMedia.src, title, poster, duration: seconds, formats });
    }
    const sending = element('div', 'msg', formats.browserChoice ? 'Starting in Chrome…' : 'Sending to VESPER…');
    sending.setAttribute('role', 'status');
    const hadFocus = panel.contains(root.activeElement);
    const close = renderShell(title, poster, seconds, sending);
    if (hadFocus) close.focus({ preventScroll: true });
    const lookup = panelMedia;
    const worker = workerMediaSource(lookup.player);
    if (worker) inspectPlayerWitnessAttributes(lookup.player);
    const workerManifest = worker ? VesperPlayerSource.http(lookup.player?.getAttribute?.('data-vesper-player-manifest'))?.href || '' : '';
    lookup.submitAttempt = globalThis.crypto?.randomUUID?.();
    const reply = await send(formats.browserChoice ? { type: 'browser-media-select', caseId: lookup.caseId, attempt: lookup.submitAttempt, browserChoice: formats.browserChoice,
      pageUrl: panelMedia.pageUrl, generation: panelMedia.generation, playerKey:panelMedia.playerKey, playerUrl: panelMedia.src,
      serviceWorkerPlayback: serviceWorkerPlayback(lookup.player) }
      : { type: 'media-select', caseId: lookup.caseId, attempt: lookup.submitAttempt, mediaSession: formats.mediaSession, formatChoice, mode, ...intent,
        pageUrl: panelMedia.pageUrl, generation: panelMedia.generation, playerKey: panelMedia.playerKey, playerUrl: panelMedia.formatSrc,
        ...(formats.requiresPlaybackWitness ? freshParentEvidence(lookup.player) : {}),
        ...(formats.payloadSampleMatch ? {playerPayloadFingerprints:playerFragmentWitness(lookup.player,playback.get(lookup.player)).payloadFingerprints||[]} : {}),
        ...(formats.requiresPostWitness ? freshPostEvidence(lookup.player, lookup.pageUrl) : {}),
        workerMediaSource: worker, manifestUrl: workerManifest, multiplePlayers: hasOtherPlayer(lookup.player),
        serviceWorkerPlayback: serviceWorkerPlayback(lookup.player) });
    if (!isCurrentRequest(request)) {
      if (!reply?.ok) void reportMediaFailure('submit', reply?.code, lookup);
      return;
    }
    if (reply?.ok) {
      if (formats.browserChoice) return confirmSend('Downloading in Chrome', request);
      const [main, ...subtitles] = reply.results || [];
      const failed = subtitles.filter(result => !acceptedMediaResult(result)).length;
      if (acceptedMediaResult(main)) {
        const status = main.status === 'queued' ? 'Queued in VESPER' :
          main.status === 'already-submitted' ? 'Already in VESPER' : 'Sent to VESPER';
        if (reply.recoveredReceipt && intent.subtitles?.length) {
          const summary = element('div', 'msg', status + '. Check the requested subtitle jobs in VESPER.');
          summary.setAttribute('role', 'status');
          renderShell(title, poster, seconds, summary);
          return;
        }
        if (!failed) return confirmSend(status, request);
        void reportMediaFailure('submit', 'subtitles-failed', lookup, { subtitleFailures: failed, job: main.jobId });
        const summary = element('div', 'msg', `${status}. ${failed} ${failed === 1 ? 'subtitle' : 'subtitles'} couldn’t be added.`);
        summary.setAttribute('role', 'status');
        const close = renderShell(title, poster, seconds, summary);
        if (hadFocus) close.focus({ preventScroll: true });
        return;
      }
      if (subtitles.some(acceptedMediaResult)) {
        void reportMediaFailure('submit', main?.status || 'rejected', lookup, { subtitleFailures: failed });
        const summary = element('div', 'msg', 'Media wasn’t added. Check VESPER for the accepted subtitles.');
        summary.setAttribute('role', 'status');
        const close = renderShell(title, poster, seconds, summary);
        if (hadFocus) close.focus({ preventScroll: true });
        return;
      }
    }
    if (await recoverPicker(reply, lookup, request, 'submit')) return;
    if (!isCurrentRequest(request)) return;
    const error = errorMessage(reply);
    appendMediaFailureDetails(error, reportMediaFailure('submit', reply?.ok ? 'rejected' : reply?.code, lookup));
    const refresh = ['expired-selection', 'source-expired', 'source-changed'].includes(reply?.code);
    appendRetry(error, refresh ? () => loadFormats(true)
      : () => deliver(title, poster, seconds, formats, formatChoice, mode, request, intent), reply?.data?.retryAt);
    const hasFocus = panel.contains(root.activeElement);
    renderShell(title, poster, seconds, error);
    if (hasFocus) error.querySelector('button')?.focus({ preventScroll: true });
  }

  async function confirmSend(message, request) {
    if (panel.contains(root.activeElement)) button.focus({ preventScroll: true });
    panel.inert = true;
    if (!still()) {
      panelMotion = panel.animate([{ opacity: 1, transform: 'none' },
        { opacity: 0, transform: 'translate(5px,-7px) scale(.96)' }], { duration: 145, easing: 'ease-in', fill: 'forwards' });
      await panelMotion.finished.catch(() => {});
    }
    if (!isCurrentRequest(request)) return;
    closePanel(true);
    receipt.textContent = message;
    receipt.classList.add('show');
    receiptTimer = setTimeout(() => {
      dismissReceipt();
      if (butterflyHidden() && !panelMedia) detach(true);
      else updateFlyVisibility();
    }, 1750);
    place();
  }

  function appendRetry(message, action, when, label = 'Try again') {
    const retry = element('button', 'link', label);
    retry.onclick = action;
    const retryAt = Date.parse(when);
    if (retryAt > Date.now()) {
      const time = new Date(retryAt).toLocaleTimeString([], { hour: 'numeric', minute: '2-digit', second: '2-digit' });
      message.append(` Try again after ${time}.`);
      retry.hidden = true;
      clearTimeout(retryTimer);
      retryTimer = setTimeout(() => { retry.hidden = false; }, retryAt - Date.now());
    }
    message.append(' ', retry);
  }

  async function reportMediaFailure(stage, code, lookup, extra = {}, witness) {
    const player = lookup?.player, src = lookup?.src || (player ? playerSource(player) : '');
    const tracks = witness?.tracks?.slice(0, 4);
    const facts = {
      ...extra, stage, caseId: lookup?.caseId, attempt: stage === 'submit' ? lookup?.submitAttempt : stage === 'source' ? lookup?.sourceAttempt : stage === 'browser-copy' ? lookup?.copyAttempt : lookup?.attempt, elapsedMs: lookup?.started ? Date.now() - lookup.started : undefined,
      source: /^blob:/i.test(src) ? 'blob' : VesperPlayerSource.http(src) ? 'http' : player?.srcObject ? 'object' : 'none',
      ready: player?.readyState, generation: lookup?.generation, playing: player && !player.paused && !player.ended,
      serviceWorker: player ? serviceWorkerPlayback(player) : undefined,
      height: player?.videoHeight, durationMs: Number.isFinite(player?.duration) ? Math.round(player.duration * 1000) : undefined,
      preview: !!lookup?.preview || extra.preview, witnesses: witness?.fingerprints?.length,
      tracks: tracks?.length, completeTracks: tracks?.filter(track => track.bufferedComplete).length,
      retentionCause: [...new Set((tracks||[]).map(t=>t.retentionCause).filter(c=>
        ['track-count','document-memory','track-bytes','origin-quota','disk-budget','pending-writes','disk-write','policy-disabled','init-prefix-limit','buffer-event','buffer-removed','codec-changed','timeline-edited','init-replaced'].includes(c)))].join('+') || undefined,
      boundPost: !!lookup?.pageUrl && /^(?:tiktok|instagram):/.test(VesperPlayerSource.identity(lookup.pageUrl)||''),
      postDeclarations: lookup?.postEvidence?.length,
      retainedBytes: tracks?.reduce((sum, track) => sum + (Number.isSafeInteger(track.retainedBytes) ? track.retainedBytes : 0), 0)
    };
    const category = stage === 'browser-copy' || stage === 'submit' ? 'download' : 'media';
    const manifest = chrome.runtime.getManifest?.();
    facts.contentBuild = manifest?.version_name || manifest?.version;
    if (player?.srcObject) {
      const type = player.srcObject.constructor?.name;
      facts.objectKind = ['MediaSource', 'MediaSourceHandle', 'MediaStream', 'Blob', 'File'].includes(type) ? type : 'unknown';
    }
    facts.witnessPaths = witness?.paths?.length;
    const reply = await send({ type: 'diagnostic-failure', category, code, resource: src,
      pageUrl: lookup?.pageUrl, facts });
    return reply?.data || { utc: new Date().toISOString(), code: code || 'unknown', stage, source: facts.source };
  }

  function appendMediaFailureDetails(message, details) {
    const copy = element('button', 'link', 'Copy details');
    copy.onclick = async () => {
      const entry = await details;
      const utc = typeof entry.utc === 'number' ? new Date(entry.utc).toISOString() : entry.utc;
      const text = JSON.stringify({ ...entry, utc }, null, 2);
      try {
        await navigator.clipboard.writeText(text);
        copy.textContent = 'Copied';
      } catch {
        const report = element('pre', '', text);
        report.style.cssText = 'white-space:pre-wrap;overflow-wrap:anywhere;user-select:text';
        copy.replaceWith(report);
      }
    };
    message.append(' ', copy);
  }

  // Identical to BridgeFailure.PrivilegeMismatch in the desktop helper. A test compares the two sources.
  const PRIVILEGE_MISMATCH = 'VESPER could not access the desktop connection. It may be running with different Windows privileges than your browser. Close VESPER and start it normally.';

  function errorMessage(reply, playbackReady = false, audio = false) {
    const text = {
      'host-missing': 'Open VESPER → Settings → Browser to connect or repair the helper.',
      // The desktop is running but refuses this helper. Reporting only a failed connection
      // would send the user to repair an installation that is not broken.
      'app-unavailable': reply?.message === PRIVILEGE_MISMATCH ? PRIVILEGE_MISMATCH : 'Could not connect to the desktop helper.',
      'host-error': 'The connection to VESPER failed.',
      'desktop-version-mismatch': 'Update VESPER and its browser helper together. This extension needs a newer desktop build.',
      duplicate: 'This link is already in VESPER.',
      cancelled: 'Cancelled in VESPER.',
      timeout: 'VESPER didn’t answer in time.',
      'no-media': playbackReady ? 'VESPER couldn’t verify a downloadable stream from this playback.'
        : audio ? 'Play the audio in Chrome, then try again.' : 'Play the video in Chrome, then try again.',
      'no-reusable-source': audio ? 'VESPER couldn’t verify a complete audio source.' : 'This player’s video isn’t available as a file or stream VESPER can reuse.',
      'site-refused': playbackReady ? (audio ? 'The site refused access to this audio source.' : 'The site refused access to this video source.')
        : reply?.message || (audio ? 'The site refused the audio request.' : 'The site refused the video request.'),
      unavailable: audio ? 'VESPER couldn’t open this audio. Refresh the page and try again.' : 'VESPER couldn’t open this video. Refresh the page and try again.',
      'source-expired': audio ? 'The audio link expired. Try again to look for a fresh link.' : 'The video link expired. Try again to look for a fresh link.',
      'source-changed': 'The source no longer matches this media. Refresh the formats.',
      'expired-selection': 'Those choices expired. Try again to refresh them.',
      'sign-in': 'Sign in on this site, then try again.',
      'browser-context': playbackReady ? 'VESPER couldn’t verify a downloadable stream from this playback.'
        : 'Start playback in Chrome, then try again.',
      blocked: reply?.message || 'VESPER couldn’t access this source.',
      'region-restricted': 'The site reported a regional restriction for this request.',
      network: 'VESPER couldn’t reach the media source.',
      'resolver-error': 'VESPER couldn’t load the video choices. Try again in a moment.',
      invalid: reply?.message || 'The current media selection is invalid.',
      unsupported: reply?.message || 'This source can’t be downloaded.'
    }[reply?.code] || reply?.message || 'Something went wrong.';
    return element('div', 'msg bad', text);
  }

  function showContextNotice(reply, persistent = false) {
    clearTimeout(contextNoticeTimer);
    contextNotice?.remove();
    contextNotice = element('div');
    contextNotice.style.cssText = 'all:initial;position:fixed;right:18px;top:18px;z-index:2147483647;pointer-events:none';
    const root = contextNotice.attachShadow({ mode: 'closed' });
    const style = element('style');
    style.textContent = VesperTheme.css + `
      .notice{max-width:min(310px,calc(100vw - 36px));padding:11px 14px;border:1px solid var(--border);
        border-radius:8px;background:var(--surface);color:var(--text);font:13px/1.4 'Segoe UI',sans-serif}
    `;
    const notice = element('div', 'notice', errorMessage(reply).textContent);
    notice.setAttribute('role', 'status');
    root.append(style, notice);
    const fullscreen = document.fullscreenElement;
    (fullscreen?.tagName === 'DIV' ? fullscreen : document.documentElement).append(contextNotice);
    contextNotice.dataset.vesperTheme = host?.dataset.vesperTheme || 'system';
    if (!persistent) contextNoticeTimer = setTimeout(() => { contextNotice?.remove(); contextNotice = null; }, 5000);
  }

  // Explicit browser context-menu action; no interception of the site's own click.
  // The same finite-body route is used for files generated locally in the page.
  function copyGeneratedLink(url) {
    if (generatedCopy || activeBrowserCopy || globalThis.VesperGeneratedCapture?.active())
      return { ok: false, message: 'Another browser copy is active.' };
    const link = VesperBrowserBody.generatedLink(document.querySelectorAll('a[download],area[download]'), url, location.origin);
    if (!link) return { ok: false, message: 'The original download link is no longer available or has an ambiguous filename.' };
    const controller = new AbortController();
    const copy = { controller, caseId: globalThis.crypto?.randomUUID?.(), attempt: globalThis.crypto?.randomUUID?.() };
    generatedCopy = copy;
    let last = 0;
    showContextNotice({ message: 'Opening browser file…' }, true);
    void VesperBrowserBody.copyBlob({ url: link.url, origin: location.origin, generated: link, signal: controller.signal, correlation: copy,
      onProgress(received, total) {
        const now = Date.now();
        if (received !== total && now - last < 1000) return;
        last = now;
        showContextNotice({ message: received === total ? 'Checking and accepting browser file…'
          : 'Copying browser file · ' + Math.floor(received * 100 / total) + '%' }, true);
      } }).then(receipt => {
      noteBrowserCopy(copy.caseId, copy.attempt, 'generated-copy', receipt);
      showContextNotice({ message: 'Browser file accepted by VESPER.' });
    }).catch(error => {
      noteBrowserCopy(copy.caseId, copy.attempt, 'generated-copy', null, error);
      if (!controller.signal.aborted) showContextNotice({ message: error?.code === 'uncertain-finish'
        ? 'Browser copy could not be confirmed. Check VESPER before retrying.'
        : error?.message || 'VESPER couldn’t accept this browser file. Try the original download link.' });
    }).finally(() => { if (generatedCopy === copy) generatedCopy = null; });
    return { ok: true };
  }

  function applyMotion() {
    if (!alive()) return;
    host?.toggleAttribute('data-vesper-still', still());
    companion?.setStill(still());
    if (still()) panelMotion?.cancel();
  }

  function notePlayerGesture(event) {
    if (!event.isTrusted || event.composedPath().includes(host)) return null;
    const control = event.target.closest?.('button, [role="button"], input[type="range"], [role="slider"]');
    const player = observed.has(event.target) ? event.target : control && controlledPlayer(control);
    if (smartAudioEnabled && !butterflyHidden() && !document.hidden && control
        && !player && control.matches('button, [role="button"]')) {
      audioGesture = { control, page: pageAddress(), at: Date.now(), player: null };
    } else if (smartAudioEnabled) {
      audioGesture = null;
    }
    if (!player?.isConnected) return null;
    if (player.tagName === 'AUDIO' && !nativeAudioPlayer(player) && control) {
      if (audioControls.get(player) !== control) {
        audioControls.set(player, control);
        if (video === player) {
          resize.disconnect();
          resize.observe(control);
        }
      }
      consider(player);
    }
    const binding = playback.get(player);
    if (binding) playerInteraction = { id: evidenceKey(player), generation: binding.generation, at: Date.now() };
    if (!panelMedia) selectPlayer();
    return player;
  }

  // Keep an open picker when the user operates its player or the player's controls.
  document.addEventListener('pointerdown', (e) => {
    if (!alive()) return;
    const player = e.button === 0 ? notePlayerGesture(e) : null;
    if (!panel?.classList.contains('show') || e.composedPath().includes(host)) return;
    if (player && player === video) return;
    const rect = video?.isConnected ? playerAnchor(video)?.getBoundingClientRect() : null;
    if (rect && e.clientX >= rect.left && e.clientX <= rect.right && e.clientY >= rect.top && e.clientY <= rect.bottom) return;
    closePanel();
  }, { capture: true, passive: true, signal });
  document.addEventListener('click', e => {
    if (e.detail === 0 && alive()) notePlayerGesture(e);
  }, { capture: true, passive: true, signal });
  // Only an explicit extension UI action may open these player candidates.
  // Keep the live element and its source identity in the isolated world.
  function explicitMediaCandidates() {
    if (!alive() || document.hidden) return [];
    const result = [];
    for (const player of new Set([...nearby, ...document.querySelectorAll('video,audio')])) {
      if (result.length >= 50) break;
      if (!player.isConnected || player.readyState < 1 || player.mediaKeys
          || protectedVideos.has(player) || advertisementContext(player) || !visiblePlayer(player, 110, 70)) continue;
      const playerState = pickerPlayerState(player);
      const page = pageForPlayer(player);
      result.push({ player, playerState,
        label: titleForPlayer(player, page, true) || (player.tagName === 'AUDIO' ? 'Audio player' : 'Video player'),
        kind: player.tagName === 'AUDIO' ? 'Audio' : 'Video',
        duration: Number.isFinite(player.duration) && player.duration > 0 ? player.duration : undefined });
    }
    return result;
  }

  function openMediaIntent({ frame: intentFrame = 0, doc = (typeof pageAddress === 'function' ? pageAddress() : ''), player = null, playerKey = '',
    generation: expectedGen = 0, expectedState = null, url = '', reason = 'butterfly', quick = false } = {}) {
    syncPage();
    const paused = typeof extensionPaused === 'boolean' && extensionPaused;
    if (!alive() || document.hidden || paused) return false;
    if ((reason === 'butterfly' || reason === 'quick') && butterflyHidden()) return false;
    const preview = typeof activePreview !== 'undefined' ? activePreview : null;
    const hasPerch = typeof perch !== 'undefined' ? perch : null;
    const playerPlayback = typeof playback !== 'undefined' ? playback : null;
    const keyOf = typeof evidenceKey === 'function' ? evidenceKey : null;
    let target = player;
    if (!target && url) {
      const current = video && (playerSource(video) || preview?.binding?.src);
      if (current === url && (video.isConnected || preview?.player === video)) target = video;
      else {
        const players = [...new Set([...nearby, ...document.querySelectorAll('video,audio')])]
          .filter(el => playerSource(el) === url && !el.mediaKeys && !protectedVideos.has(el)
            && !advertisementContext(el) && visiblePlayer(el));
        if (players.length !== 1) return false;
        target = players[0];
      }
    }
    if (!target && !url) {
      const candidates = explicitMediaCandidates();
      if (candidates.length === 1) target = candidates[0].player;
      else return false;
    }
    if (preview?.watchLink && preview.player === target && (!watchPreviewCurrent(preview, true) || !watchPreviewInView(preview))) {
      if (video === target) losePlayer();
      return false;
    }
    if (!target || (!target.isConnected && preview?.player !== target)
        || target.mediaKeys || protectedVideos.has(target) || advertisementContext(target)) return false;
    if (expectedState && !matchesPickerPlayer({ player: target, playerState: expectedState })) return false;
    if (playerKey && keyOf && keyOf(target) !== playerKey) return false;
    if (expectedGen && playerPlayback && (playerPlayback.get(target)?.generation || 0) !== expectedGen) return false;
    if (reason !== 'butterfly' && reason !== 'quick' && preview?.player !== target
        && !(hasPerch && !button?.hidden && video === target) && !visiblePlayer(target, 110, 70)) return false;

    const explicit = reason !== 'butterfly' && reason !== 'quick';
    if (explicit) manualPlayer = target;
    attach(target);
    if (!panel || video !== target) return false;
    if (!explicit && (button?.hidden || button?.disabled)) return false;
    if (explicit) {
      contextPicker = true;
      watchLayoutAgain = true;
    }
    if (quick) {
      if (panel.classList.contains('show')) closePanel();
      void loadFormats(false, true, true);
    } else if (reason === 'butterfly' && panel.classList.contains('show')) {
      closePanel();
    } else {
      void loadFormats();
    }
    schedule();
    return true;
  }

  globalThis.VesperMediaPicker = Object.freeze({ openIntent: openMediaIntent });

  function openContextPicker(url) {
    if (!url) return false;
    return openMediaIntent({ url, reason: 'context-picker' });
  }
  chrome.runtime.onMessage.addListener((message, sender, sendResponse) => {
    if (sender?.id !== chrome.runtime.id) return false;
    if (message?.type === 'vesper-probe-current') {
      const expectedAttempt = message.stage === 'source' ? panelMedia?.sourceAttempt
        : message.stage === 'submit' ? panelMedia?.submitAttempt
        : !message.stage || message.stage === 'discover' ? panelMedia?.attempt : null;
      const same = panelMedia && message.attempt && expectedAttempt === message.attempt
        && panelMedia.playerKey === message.playerKey && panelMedia.generation === message.generation
        && isCurrentRequest(panelRequest) && !document.hidden
        && serviceWorkerPlayback(panelMedia.player) === (message.controlled === true)
        && !workerMediaSource(panelMedia.player);
      const fresh = same ? freshParentEvidence(panelMedia.player).playerResourceFingerprints : [];
      sendResponse({ok:Array.isArray(message.witnesses)&&message.witnesses.slice(0,12).some(value=>fresh.includes(value))});
      return false;
    }
    if (message?.type === 'vesper-context-notice' && alive()) {
      showContextNotice(message.reply);
      sendResponse({ ok: true });
      return false;
    }
    if (message?.type === 'vesper-copy-generated' && alive()) {
      sendResponse(copyGeneratedLink(message.url));
      return false;
    }
    if (message?.type === 'vesper-open-picker' && alive())
      sendResponse(openContextPicker(message.playerUrl) ? { ok: true } : { ok: false, code: 'no-player' });
    return false;
  });
  document.addEventListener('visibilitychange', () => {
    if (document.hidden) cancelPrefetch();
    else { refreshButterflySiteScope(); refreshPlayers(); schedulePrefetch(video); }
  }, { signal });
  window.addEventListener('pagehide', e => {
    cancelPrefetch();
    activeBrowserCopy?.controller.abort();
    generatedCopy?.controller.abort();
    if (e.persisted) companion?.setVisible(false); else retire();
  }, { signal });
  window.addEventListener('pageshow', () => { refreshButterflySiteScope(); refreshPlayers(); }, { signal });
  const geometryChanged = () => { if ((!butterflyHidden() || panelMedia) && (nearby.size || video || host)) schedule(); };
  window.addEventListener('scroll', () => {
    if (butterflyHidden() && !panelMedia) return;
    if (!feedPage) return geometryChanged();
    scrolled = true;
    schedule();
    clearTimeout(scrollSettleTimer);
    // Snap-scrolling and recycled cards can settle after the final scroll event.
    // One bounded recheck; never poll continuously or start a lookup.
    scrollSettleTimer = setTimeout(() => {
      scrollSettleTimer = 0;
      if (!alive() || document.hidden || butterflyHidden()) return;
      scrolled = true;
      schedule();
    }, 160);
  }, { passive: true, capture: true, signal });
  window.addEventListener('resize', geometryChanged, { passive: true, signal });
  if (typeof MutationObserver !== 'undefined' && document.documentElement) {
    // Start with existing videos instead of waiting for the subtree walk to reach them.
    let remaining = 16;
    for (const player of document.getElementsByTagName?.('video') || []) {
      if (remaining-- === 0) break;
      consider(player);
    }
    if (nearby.size) schedule();
    discoveryObserver = new MutationObserver(mediaTreeChanged);
    discoveryObserver.observe(document.documentElement, discoveryOptions);
    discoveryNodes.add(document.documentElement);
    scheduleDiscovery();
  }
  unwatchMotion = VesperTheme.watchPreference('motion', 'animate', value => {
    motionMode = value;
    applyMotion();
  });
  const hiddenHostsKey = 'vesperHiddenButterflyHosts';
  refreshButterflySiteScope();
  void chrome.storage.local.get('vesperSmartAudio').catch(() => ({})).then(prefs => {
    if (!audioPreferenceChanged && alive()) setSmartAudio(prefs.vesperSmartAudio);
  });
  void chrome.storage.local.get(hiddenHostsKey).catch(() => ({})).then(prefs => {
    if (!hiddenButterflyHosts && alive()) setHiddenButterflyHosts(prefs[hiddenHostsKey]);
  });
  unbindGeneratedCapture = globalThis.VesperGeneratedCapture?.bind({
    busy: () => Boolean(generatedCopy || activeBrowserCopy),
    notice: (message, persistent) => { if (alive()) showContextNotice({ message }, persistent); }
  });
  unwatchPause = VesperBrowserPreferences.watchPause(({ paused }) => {
    if (!alive() || extensionPaused === paused) return;
    extensionPaused = paused;
    watchLayoutAgain = true;
    if (paused) {
      cancelPrefetch();
    }
    refreshPlayers();
    refreshEmbedded?.();
  });
  if (globalThis.VesperEmbeddedCompanion) {
    refreshEmbedded = VesperEmbeddedCompanion.start({signal, hidden: butterflyHidden, send,
      notice: message => showContextNotice({message})});
    // This message only controls local artwork. It cannot trigger discovery,
    // credentials or a download. The actual review requires a trusted click.
    if (window.parent !== window) window.addEventListener('message', e => {
      if (e.source !== window.parent || e.data?.type !== 'vesper-parent-perch' ||
          typeof e.data.enabled !== 'boolean') return;
      embeddedParentPerch = e.data.enabled;
      refreshPlayers();
      refreshEmbedded?.();
    }, {signal});
  }
})();
