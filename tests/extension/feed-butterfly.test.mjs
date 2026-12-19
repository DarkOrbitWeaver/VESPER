// Regression tests for the signed-in feed Butterfly and picker evidence at fc20451.
// Deterministic DOM fixture; no network, no site mocks standing in for live proof.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import vm from 'node:vm';

const src = name => readFileSync(new URL(`../../extension/${name}.js`, import.meta.url), 'utf8');

function makeContentHarness({ href = 'https://www.tiktok.com/', videos = [], respond = () => ({ok:true}) } = {}) {
  const docListeners = new Map();
  const winListeners = new Map();
  let rafQueue = [];
  let mountedHost = null;
  let lastPerch = null;
  let flyVisible = false;
  const fetchCalls = [];

  class Media {
    constructor(props = {}) {
      this.tagName = 'VIDEO';
      this.nodeType = 1;
      this.isConnected = true;
      this.readyState = 0;
      this.paused = true;
      this.ended = false;
      this.currentTime = 0;
      this.duration = 15;
      this.videoHeight = 1080;
      this.src = '';
      this.currentSrc = '';
      this.controls = false;
      this.autoplay = false;
      this.loop = false;
      this.muted = false;
      this.defaultMuted = false;
      this.poster = '';
      this.attributes = new Map();
      this._rect = { left: 200, top: 40, right: 600, bottom: 740, width: 400, height: 700 };
      this._visible = true;
      Object.assign(this, props);
    }
    get parentNode() { return this.parentElement || null; }
    getBoundingClientRect() { return this._rect; }
    checkVisibility() { return this._visible; }
    getAttribute(k) { return this.attributes.get(k) ?? null; }
    setAttribute(k, v) { this.attributes.set(k, String(v)); }
    removeAttribute(k) { this.attributes.delete(k); }
    hasAttribute(k) { return this.attributes.has(k); }
    querySelector() { return null; }
    querySelectorAll() { return []; }
    dispatchEvent() { return true; }
    matches() { return false; }
    closest() { return null; }
  }
  class Video extends Media {}
  class Elem {
    constructor(tag = 'div') {
      this.tagName = tag.toUpperCase();
      this.localName = tag.toLowerCase();
      this.nodeType = 1;
      this.isConnected = true;
      this.children = [];
      this.dataset = {};
      this.style = { cssText: '', setProperty(key, value) { this[key] = value; } };
      this.attributes = new Map();
      const set = new Set();
      this.classList = {
        add: (...c) => c.forEach(x => set.add(x)),
        remove: (...c) => c.forEach(x => set.delete(x)),
        toggle: (c, f) => (f === undefined ? !set.has(c) : f) ? (set.add(c), true) : (set.delete(c), false),
        contains: c => set.has(c)
      };
      this._listeners = new Map();
    }
    append(...nodes) { for (const n of nodes) this.appendChild(n); }
    appendChild(n) {
      if (typeof n === 'string') n = {textContent:n, nodeType:3};
      n.parentElement = this;
      n.isConnected = true;
      this.children.push(n);
      if (n.dataset && 'vesperPlayer' in n.dataset) mountedHost = n;
      return n;
    }
    remove() {
      if (this === mountedHost) mountedHost = null;
      const siblings = this.parentElement?.children;
      const at = siblings ? siblings.indexOf(this) : -1;
      if (at >= 0) siblings.splice(at, 1);
      this.isConnected = false;
      this.parentElement = null;
    }
    get parentNode() { return this.parentElement || null; }
    attachShadow() { const s = new Elem('#shadow'); s.host = this; return s; }
    addEventListener(type, fn) {
      if (!this._listeners.has(type)) this._listeners.set(type, []);
      this._listeners.get(type).push(fn);
    }
    dispatchEvent(ev) { for (const fn of this._listeners.get(ev.type) || []) fn(ev); return true; }
    getAttribute(k) { return this.attributes.get(k) ?? null; }
    setAttribute(k, v) { this.attributes.set(k, String(v)); }
    toggleAttribute(k, f) { if (f) this.attributes.set(k, ''); else this.attributes.delete(k); }
    hasAttribute(k) { return this.attributes.has(k); }
    contains(other) { for (let n = other; n; n = n.parentElement) if (n === this) return true; return false; }
    getBoundingClientRect() { return this._rect || { left: 200, top: 40, right: 600, bottom: 740, width: 400, height: 700 }; }
    checkVisibility() { return this._visible ?? true; }
    matches(sel) { return sel.includes('article') && this.tagName === 'ARTICLE'; }
    closest() { return null; }
    focus() {}
    blur() {}
    setPointerCapture() {}
    replaceChildren(...nodes) { this.children = nodes; }
    querySelector(selector) {
      for (const child of this.children) {
        if (selector.startsWith('.') && (String(child.className || '').split(/\s+/).includes(selector.slice(1)) || child.classList?.contains(selector.slice(1)))) return child;
        const nested = child.querySelector?.(selector);
        if (nested) return nested;
      }
      return null;
    }
    querySelectorAll() { return []; }
  }

  let ioCallback = null;
  class IO {
    constructor(cb) { ioCallback = cb; }
    observe() {}
    unobserve() {}
    disconnect() {}
  }
  class RO { observe() {} disconnect() {} }
  const moCallbacks = [];
  class MO {
    constructor(cb) { moCallbacks.push(cb); }
    observe() {}
    disconnect() {}
  }

  const docEl = new Elem('html');
  const body = new Elem('body');
  docEl.appendChild(body);

  const doc = {
    documentElement: docEl,
    body,
    hidden: false,
    title: 'TikTok - Make Your Day',
    fullscreenElement: null,
    createElement: tag => new Elem(tag),
    getElementsByTagName: tag => tag === 'video' ? videos : [],
    querySelector: () => null,
    querySelectorAll: () => [],
    elementFromPoint: () => null,
    elementsFromPoint: () => [],
    // Live pre-order traversal, as in a browser: a detached cursor has no way back to its former
    // siblings, so nextNode() ends there. A snapshot of the tree would hide exactly that.
    createTreeWalker: root => {
      let current = root;
      const following = node => {
        if (node.children?.length) return node.children[0];
        for (let n = node; n && n !== root; n = n.parentElement) {
          const siblings = n.parentElement?.children || [];
          const at = siblings.indexOf(n);
          if (at < 0) return null;
          if (at + 1 < siblings.length) return siblings[at + 1];
        }
        return null;
      };
      return {
        root,
        get currentNode() { return current; },
        set currentNode(node) { current = node; },
        nextNode() { const next = following(current); if (next) current = next; return next; }
      };
    },
    addEventListener(type, fn) {
      if (!docListeners.has(type)) docListeners.set(type, []);
      docListeners.get(type).push(fn);
    },
    removeEventListener(type, fn) {
      const list = docListeners.get(type);
      if (list) docListeners.set(type, list.filter(x => x !== fn));
    },
    dispatch(type, ev) { for (const fn of [...(docListeners.get(type) || [])]) fn({ type, ...ev }); }
  };

  const sentMessages = [];
  const context = vm.createContext({
    window: null,
    document: doc,
    Element: Elem,
    Node: class { static [Symbol.hasInstance](value) { return value instanceof Elem || value instanceof Media; } },
    ShadowRoot: class {},
    HTMLMediaElement: Media,
    HTMLVideoElement: Video,
    HTMLIFrameElement: class {},
    NodeFilter: { SHOW_ELEMENT: 1 },
    IntersectionObserver: IO,
    ResizeObserver: RO,
    MutationObserver: MO,
    AbortController,
    Event,
    CustomEvent: class extends Event { constructor(t, o) { super(t, o); this.detail = o?.detail; } },
    URL,
    Date,
    performance,
    innerWidth: 1280,
    innerHeight: 800,
    scrollX: 0,
    scrollY: 0,
    screen: { width: 1920, height: 1080 },
    getComputedStyle: el => ({ visibility: 'visible', opacity: '1', display: 'block', position: 'static', ...el._computedStyle }),
    requestAnimationFrame: fn => { rafQueue.push(fn); return rafQueue.length; },
    cancelAnimationFrame: () => {},
    setTimeout,
    clearTimeout,
    fetch: (...args) => { fetchCalls.push(args); return Promise.reject(new Error('unexpected network fetch')); },
    location: { href, origin: new URL(href).origin, hostname: new URL(href).hostname },
    navigator: { userActivation: { isActive: false } },
    VesperTheme: {
      css: '',
      available: () => true,
      contextGone: () => false,
      watch: () => () => {},
      watchPreference: (k, d, cb) => { cb(d); return () => {}; }
    },
    VesperCompanion: {
      footY: 36,
      create: () => ({
        setPerch: (x, y, faceLeft) => { lastPerch = { x, y, faceLeft }; },
        setVisible: v => { flyVisible = v; },
        scheduleIdle: () => {}, stopIdle: () => {}, setPickerOpen: () => {},
        pointerMove: () => {}, setStill: () => {}, dispose: () => {}
      })
    },
    chrome: {
      runtime: {
        id: 'test-ext',
        getURL: p => 'chrome-extension://test-ext/' + p,
        getManifest: () => ({ version: '2.0.0' }),
        sendMessage: async msg => { sentMessages.push(msg); return respond(msg); },
        onMessage: { addListener() {} }
      },
      storage: {
        local: { get: async () => ({ vesperPauseMigrated: true, vesperPaused: false, vesperHiddenButterflyHosts: [] }) },
        onChanged: { addListener() {}, removeListener() {} }
      }
    }
  });
  context.window = context;
  context.window.addEventListener = (type, fn) => {
    if (!winListeners.has(type)) winListeners.set(type, []);
    winListeners.get(type).push(fn);
  };
  context.window.dispatch = (type, ev = {}) => { for (const fn of [...(winListeners.get(type) || [])]) fn({ type, ...ev }); };
  vm.runInContext(src('player-source'), context);
  vm.runInContext(src('vesper-intelligence'), context);
  vm.runInContext(src('vesper-model'), context);
  vm.runInContext(src('vesper-inference'), context);
  vm.runInContext(src('browser-preferences'), context);
  vm.runInContext(src('browser-body'), context);
  vm.runInContext(src('vesper-evidence-graph'), context);
  vm.runInContext(src('content').replace(/\}\)\(\);\s*$/, 'globalThis.testWitness = playerFragmentWitness; globalThis.testCurrentVideo = () => video; globalThis.testButtonDisabled = () => !!button?.disabled; globalThis.testRecordPlacementMiss = () => { lastPlacementFailure = Date.now(); }; globalThis.testErrorMessage = errorMessage; globalThis.testLoad = loadFormats; globalThis.testClose = closePanel; globalThis.testPanel = () => panel; globalThis.testLookup = () => panelMedia; })();'), context);

  const flushRaf = () => {
    for (let i = 0; i < 10 && rafQueue.length; i++) {
      const q = rafQueue; rafQueue = [];
      for (const fn of q) fn(performance.now());
    }
  };
  const stepRaf = () => { const q = rafQueue; rafQueue = []; for (const fn of q) fn(performance.now()); };
  const tick = (ms = 10) => new Promise(r => setTimeout(r, ms));
  return {
    Media, Video, Elem, doc, context, window: context.window, flushRaf, stepRaf, tick, sentMessages, fetchCalls,
    triggerMO: records => moCallbacks.forEach(cb => cb(records)),
    triggerIntersection: entries => ioCallback(entries),
    get host() { return mountedHost; },
    get perch() { return lastPerch; },
    get flyVisible() { return flyVisible; }
  };
}

test('first feed video: src + loadstart without prior poster or metadata still raises the Butterfly', async () => {
  const h = makeContentHarness();
  const v = new h.Video({ paused: false });
  h.doc.body.appendChild(v);
  h.triggerMO([{ type: 'childList', target: h.doc.body, addedNodes: [v], removedNodes: [] }]);
  h.flushRaf();
  await h.tick();
  h.flushRaf();
  v.src = 'blob:https://www.tiktok.com/first-video';
  v.currentSrc = v.src;
  h.doc.dispatch('loadstart', { target: v });
  h.flushRaf();
  await h.tick();
  h.flushRaf();
  assert.ok(h.host && h.flyVisible, 'Butterfly must appear on the first loadstart, without a scroll or refresh');
});

test('mouse movement over the active feed card keeps the perch at the upper right', async () => {
  const h = makeContentHarness();
  const article = new h.Elem('article');
  const overlay = new h.Elem('div');
  const link = new h.Elem('a');
  link.href = 'https://www.tiktok.com/@creator/video/7400000000000000001';
  const v = new h.Video({
    src: 'blob:https://www.tiktok.com/vid1', currentSrc: 'blob:https://www.tiktok.com/vid1',
    readyState: 4, paused: false, autoplay: true, loop: true, defaultMuted: true
  });
  article.append(v, overlay, link);
  h.doc.body.appendChild(article);
  h.triggerMO([{ type: 'childList', target: h.doc.body, addedNodes: [article], removedNodes: [] }]);
  await h.tick();
  h.flushRaf();
  assert.ok(h.host && h.flyVisible, 'initial Butterfly visible');
  assert.equal(h.perch.faceLeft, true, 'initial perch is the upper-right corner');
  h.doc.dispatch('pointermove', { target: overlay, clientX: 450, clientY: 120, composedPath: () => [overlay, article, h.doc.body] });
  h.flushRaf();
  assert.equal(h.perch.faceLeft, true, 'the attached main player must not become a hover preview of itself');
  assert.ok(h.flyVisible, 'the control stays visible while the pointer moves over its own card');
});

test('a playing muted feed loop outranks a paused neighbour before any post binding exists', async () => {
  const h = makeContentHarness();
  const playing = new h.Video({
    src: 'blob:https://www.tiktok.com/playing', currentSrc: 'blob:https://www.tiktok.com/playing',
    readyState: 4, paused: false, autoplay: true, loop: true, defaultMuted: true,
    _rect: { left: 300, top: 40, right: 700, bottom: 760, width: 400, height: 720 }
  });
  const neighbor = new h.Video({
    src: 'blob:https://www.tiktok.com/neighbor', currentSrc: 'blob:https://www.tiktok.com/neighbor',
    readyState: 2, paused: true,
    _rect: { left: 300, top: 640, right: 700, bottom: 900, width: 400, height: 260 }
  });
  h.doc.body.append(playing, neighbor);
  h.triggerMO([{ type: 'childList', target: h.doc.body, addedNodes: [playing, neighbor], removedNodes: [] }]);
  await h.tick();
  h.flushRaf();
  assert.ok(h.perch && h.perch.y < 100, `Butterfly belongs to the centred playing video, got y=${h.perch?.y}`);
});

test('request budget: TikTok load, hover, autoplay and scroll send zero format lookups and zero fetches', async () => {
  const h = makeContentHarness();
  const v = new h.Video({
    src: 'blob:https://www.tiktok.com/vid1', currentSrc: 'blob:https://www.tiktok.com/vid1',
    readyState: 4, paused: false, autoplay: true, loop: true, defaultMuted: true
  });
  h.doc.body.appendChild(v);
  h.triggerMO([{ type: 'childList', target: h.doc.body, addedNodes: [v], removedNodes: [] }]);
  await h.tick();
  h.flushRaf();
  h.doc.dispatch('pointermove', { target: v, clientX: 400, clientY: 300, composedPath: () => [v, h.doc.body] });
  h.doc.dispatch('playing', { target: v });
  h.window.dispatch('scroll');
  h.flushRaf();
  await h.tick(400); // longer than the 250 ms prefetch delay
  h.flushRaf();
  assert.equal(h.sentMessages.filter(m => m.type === 'media-options').length, 0,
    'no VESPER-initiated format probe on load/hover/autoplay/scroll');
  assert.equal(h.fetchCalls.length, 0, 'no page-context network fetch on passive paths');
});

test('a queued offscreen entry uses the video position when the feed has already scrolled', async () => {
  const h = makeContentHarness();
  const v = new h.Video({ src: 'blob:https://www.tiktok.com/next', readyState: 4, paused: false, _visible: false });
  h.doc.body.appendChild(v);
  h.triggerMO([{ type: 'childList', target: h.doc.body, addedNodes: [v], removedNodes: [] }]);
  await h.tick();
  h.flushRaf();
  assert.equal(h.flyVisible, false);

  v._visible = true;
  h.triggerIntersection([{ target: v, isIntersecting: false }]);
  h.flushRaf();
  assert.ok(h.flyVisible);
});

test('scroll recovers a recycled feed player without a new intersection or playback event', async () => {
  const h = makeContentHarness();
  const first = new h.Video({ src: 'blob:https://www.tiktok.com/first', readyState: 4, paused: false });
  const second = new h.Video({ src: 'blob:https://www.tiktok.com/second', readyState: 4, paused: false, _visible: false });
  second._rect = { left: 500, top: 40, right: 900, bottom: 740, width: 400, height: 700 };
  h.doc.body.append(first, second);
  h.triggerIntersection([{ target: first, isIntersecting: true }, { target: second, isIntersecting: false }]);
  await h.tick();
  h.flushRaf();
  assert.ok(h.flyVisible);
  const firstPerch = h.perch;

  first._visible = false;
  second._visible = true;
  let hitTests = 0;
  h.doc.elementsFromPoint = (x, y) => {
    if (y !== h.context.innerHeight / 2) return [];
    hitTests++;
    return [second];
  };
  for (let i = 0; i < 8; i++) h.window.dispatch('scroll');
  h.flushRaf();
  assert.ok(h.flyVisible);
  assert.notEqual(h.perch.x, firstPerch.x);
  assert.equal(hitTests, 1);
  h.window.dispatch('scroll');
  h.flushRaf();
  assert.equal(hitTests, 1, 'a visible player does not trigger another recovery');
  assert.equal(h.sentMessages.filter(message => message.type === 'media-options').length, 0);
  assert.equal(h.fetchCalls.length, 0);
});

test('scroll discovers a playing card away from the middle row even with a paused incumbent', async () => {
  const h = makeContentHarness();
  const first = new h.Video({ src: 'blob:https://www.tiktok.com/first', readyState: 4, paused: true });
  first._rect = { left: 150, top: 20, right: 550, bottom: 280, width: 400, height: 260 };
  const next = new h.Video({ src: 'blob:https://www.tiktok.com/next', readyState: 4, paused: false, _visible: false });
  next._rect = { left: 650, top: 480, right: 1050, bottom: 790, width: 400, height: 310 };
  h.doc.body.append(first, next);
  h.triggerIntersection([{ target: first, isIntersecting: true }]);
  await h.tick();
  h.flushRaf();
  const old = h.perch;
  assert.ok(h.flyVisible);
  assert.ok(old.x < 550);
  next._visible = true;
  h.doc.elementsFromPoint = (x, y) => x >= 650 && x <= 1050 && y >= 480 ? [next] : [];
  h.window.dispatch('scroll');
  h.flushRaf();
  assert.ok(h.flyVisible);
  assert.notEqual(h.perch.x, old.x);
  assert.equal(h.sentMessages.filter(m => m.type === 'media-options').length, 0);
  assert.equal(h.fetchCalls.length, 0);
});

test('feed layout changes recover a previously hidden player without scrolling or playback events', async () => {
  const h=makeContentHarness();
  const first=new h.Video({src:'blob:https://www.tiktok.com/first',readyState:4,paused:false});
  const next=new h.Video({src:'blob:https://www.tiktok.com/next',readyState:4,paused:true,_visible:false});
  next._rect={left:650,top:40,right:1050,bottom:740,width:400,height:700};
  h.doc.body.append(first,next);
  h.triggerMO([{type:'childList',target:h.doc.body,addedNodes:[first,next],removedNodes:[]}]);
  await h.tick();
  h.flushRaf();
  assert.equal(h.flyVisible,true);
  const old=h.perch;
  first._visible=false;
  next._visible=true;
  h.triggerMO([{type:'attributes',target:first,attributeName:'class'}]);
  h.flushRaf();
  assert.equal(h.flyVisible,true);
  assert.notDeepEqual(h.perch,old);
  assert.equal(h.sentMessages.filter(m=>m.type==='media-options').length,0);
  assert.equal(h.fetchCalls.length,0);
});

test('SPA navigation recovers a late visible paused player without a scroll or intersection event', async () => {
  const h=makeContentHarness();
  const first=new h.Video({src:'blob:https://www.tiktok.com/first',readyState:4,paused:false});
  const next=new h.Video({src:'blob:https://www.tiktok.com/next',readyState:4,paused:true,_visible:false});
  next._rect={left:650,top:40,right:1050,bottom:740,width:400,height:700};
  h.doc.body.append(first,next);
  h.triggerIntersection([{target:first,isIntersecting:true}]);
  await h.tick();
  h.flushRaf();
  assert.equal(h.flyVisible,true);
  const old=h.perch;
  first._visible=false;
  h.context.location.href='https://www.tiktok.com/@fixture/video/1234567890123456789';
  h.window.dispatch('popstate');
  h.flushRaf();
  next._visible=true;
  h.doc.elementsFromPoint=()=>[next];
  await h.tick(220);
  h.flushRaf();
  assert.equal(h.flyVisible,true);
  assert.notDeepEqual(h.perch,old);
  assert.equal(h.context.testButtonDisabled(),false);
});

test('the final scroll event gets one delayed recovery when the next card settles late', async () => {
  const h = makeContentHarness();
  const first = new h.Video({ src: 'blob:https://www.tiktok.com/first', readyState: 4, paused: false });
  const next = new h.Video({ src: 'blob:https://www.tiktok.com/next', readyState: 4, paused: false, _visible: false });
  next._rect = { left: 650, top: 40, right: 1050, bottom: 740, width: 400, height: 700 };
  h.doc.body.append(first, next);
  h.triggerIntersection([{ target: first, isIntersecting: true }]);
  await h.tick();
  h.flushRaf();
  const old = h.perch;
  first._visible = false;
  h.window.dispatch('scroll');
  h.flushRaf();
  assert.equal(h.flyVisible, false, 'old social-feed perch must disappear during a missing-player transition');
  assert.equal(h.context.testButtonDisabled(), true, 'old media cannot be acquired during transition');
  next._visible = true;
  h.doc.elementsFromPoint = () => [next];
  await h.tick(180);
  h.flushRaf();
  assert.ok(h.flyVisible);
  assert.equal(h.context.testButtonDisabled(), false);
  assert.notEqual(h.perch.x, old.x);
  assert.equal(h.sentMessages.filter(m => m.type === 'media-options').length, 0);
  assert.equal(h.fetchCalls.length, 0);
});

test('a Facebook story with decoded video gets the Butterfly without a URL source', async () => {
  const h = makeContentHarness({ href: 'https://www.facebook.com/stories/12345/UzpfTEST=/' });
  const v = new h.Video({ srcObject: {}, readyState: 4, paused: false, autoplay: true, defaultMuted: true, loop: true });
  h.doc.body.appendChild(v);
  h.triggerMO([{ type: 'childList', target: h.doc.body, addedNodes: [v], removedNodes: [] }]);
  await h.tick();
  h.flushRaf();
  assert.ok(h.flyVisible);
  assert.equal(h.sentMessages.some(message => message.type === 'media-options'), false);
});

test('content requests object-backed provenance only for the current bound object', () => {
  const h = makeContentHarness();
  const object = {};
  const v = new h.Video({ srcObject: object, readyState: 4 });
  let requests = 0;
  v.dispatchEvent = () => {
    requests++;
    v.setAttribute('data-vesper-media-provenance', JSON.stringify({ paths: [{ path: 'https://cdn.test/media', seen: Date.now() }], tracks: [{ id: 'sb-1' }] }));
  };
  const binding = { src: '', srcObject: object };
  assert.equal(h.context.testWitness(v, binding).tracks.length, 1);
  assert.equal(requests, 1);
  v.srcObject = {};
  assert.equal(h.context.testWitness(v, binding).tracks.length, 0);
  assert.equal(requests, 1);
  v.srcObject = object;
  v.mediaKeys = {};
  assert.equal(h.context.testWitness(v, binding).tracks.length, 0);
  assert.equal(requests, 1);
});

test('Instagram reel alias is preferred to the generic post link in either order', () => {
  const h = makeContentHarness();
  const origin = 'https://www.instagram.com';
  const reel = { href: origin + '/reels/AbC123/' };
  const post = { href: origin + '/p/AbC123/' };
  assert.equal(h.context.VesperPlayerSource.cardPage([reel, post], origin), reel.href);
  assert.equal(h.context.VesperPlayerSource.cardPage([post, reel], origin), reel.href);
  assert.equal(h.context.VesperPlayerSource.cardPage([post, {href: origin + '/reel/different/'}], origin), null);
});

test('Instagram permalinks with a username prefix keep their post identity', () => {
  const ctx = vm.createContext({ URL });
  vm.runInContext(src('player-source'), ctx);
  const id = ctx.VesperPlayerSource.identity;
  assert.equal(id('https://www.instagram.com/creator.name/reel/CxYz123AbC/'), 'instagram:CxYz123AbC');
  assert.equal(id('https://www.instagram.com/creator.name/p/DpQr987XyZ/'), 'instagram:DpQr987XyZ');
  assert.equal(id('https://www.instagram.com/reel/CxYz123AbC/?img_index=2'), 'instagram:CxYz123AbC:2');
  assert.equal(id('https://www.instagram.com/reel/CxYz123AbC/?img_index=1'), 'instagram:CxYz123AbC:1');
  assert.equal(id('https://www.instagram.com/reel/CxYz123AbC/?img_index=1&img_index=2'),
    'https://www.instagram.com/reel/CxYz123AbC/?img_index=1&img_index=2');
  assert.equal(id('https://www.instagram.com/stories/user/123/'), 'instagram:story:user:123');
  assert.equal(id('https://www.instagram.com/reel/CxYz123AbC/?img_index=abc'),
    'https://www.instagram.com/reel/CxYz123AbC/?img_index=abc');
});

test('MSE: a full-buffer quality switch rebuilds the track; a partial remove still invalidates it', () => {
  let time = 100000, serial = 0;
  const listeners = new Map();
  class WitnessURL extends URL { static createObjectURL() { return 'blob:https://www.instagram.com/' + ++serial; } }
  class Buffer {
    mode='segments'; timestampOffset=0; appendWindowStart=0; appendWindowEnd=Infinity;
    appendBuffer() {}
    remove(start, end) {
      if (start === 0 && end === Infinity) this.buffered = { length: 0 };
    }
    changeType() {}
    buffered = { length: 1, start: () => 0, end: () => 14.78 };
  }
  class Source {
    readyState='ended';
    activeSourceBuffers = [];
    addSourceBuffer() { const b = new Buffer(); this.activeSourceBuffers.push(b); return b; }
  }
  class Player {
    constructor(s) { this.currentSrc = s; this.attributes = new Map(); this.duration = 15; this.buffered = { length: 1, start: () => 0, end: () => 15 }; }
    setAttribute(k, v) { this.attributes.set(k, v); }
  }
  const ctx = vm.createContext({
    URL: WitnessURL, MediaSource: Source, SourceBuffer: Buffer, HTMLMediaElement: Player,
    WeakRef, ArrayBuffer, Blob, Date: class extends Date { static now() { return time; } },
    document: { addEventListener: (t, f) => listeners.set(t, f) }
  });
  vm.runInContext(src('media-source-witness'), ctx);
  listeners.get('vesper-retention-policy')({detail:true});
  const ms = new Source();
  const el = new Player(WitnessURL.createObjectURL(ms));
  const audio = ms.addSourceBuffer('audio/mp4; codecs="mp4a.40.2"');
  const box = t => Uint8Array.of(0, 0, 0, 8, ...[...t].map(c => c.charCodeAt(0)));
  const init1 = Uint8Array.of(...box('ftyp'), ...box('moov'));
  const init2 = Uint8Array.of(0, 0, 0, 12, ...[...'ftyp'].map(c => c.charCodeAt(0)), 1, 2, 3, 4, ...box('moov'));
  const provenance = () => {
    el.attributes.delete('data-vesper-media-provenance');
    listeners.get('vesper-media-provenance-request')({ target: el });
    return JSON.parse(el.attributes.get('data-vesper-media-provenance'));
  };
  audio.appendBuffer(init1);
  audio.appendBuffer(box('mdat'));
  assert.equal(provenance().tracks[0].bufferedComplete, true, 'AAC tail up to 0.35 s short of the video is still a complete audio buffer');
  const wholeRange = audio.buffered;
  audio.changeType('audio/mp4; codecs="mp4a.40.2"');
  audio.appendBuffer(init2);
  audio.appendBuffer(box('mdat'));
  assert.equal(provenance().tracks[0].bufferedComplete, false, 'old buffered frames cannot verify a changed track');
  audio.remove(0, Infinity);
  audio.appendBuffer(init2);
  audio.appendBuffer(box('mdat'));
  audio.buffered = wholeRange;
  assert.equal(provenance().tracks[0].bufferedComplete, true, 'a full-buffer ABR reset must not permanently evict the track');
  audio.remove(0, 1);
  assert.equal(provenance().tracks[0].bufferedComplete, false, 'a partial remove still invalidates the retained copy');

  // A SourceBuffer can advertise both codecs while its init holds only video.
  const makeBox = (type, payload) => Uint8Array.of(0, 0, 0, payload.length + 8, ...box(type).slice(4), ...payload);
  const handler = makeBox('hdlr', Uint8Array.of(0, 0, 0, 0, 0, 0, 0, 0, 118, 105, 100, 101));
  const moov = makeBox('moov', makeBox('trak', makeBox('mdia', handler)));
  const video = ms.addSourceBuffer('video/mp4; codecs="avc1.640028,mp4a.40.2"');
  video.appendBuffer(moov);
  video.appendBuffer(box('mdat'));
  assert.equal(provenance().tracks[1].role, 'video');
  assert.equal(provenance().tracks[1].mimeType, 'video/mp4');
});

test('SPA navigation promotes an already-observed offscreen player once layout makes it visible', async () => {
  const hiddenAtMount = { left: 200, top: 2400, right: 600, bottom: 3100, width: 400, height: 700 };
  const visibleAfterNav = { left: 200, top: 40, right: 600, bottom: 740, width: 400, height: 700 };
  const h = makeContentHarness({ href: 'https://www.instagram.com/' });
  const reelVideo = new h.Video({
    src: 'blob:https://www.instagram.com/reel-1', currentSrc: 'blob:https://www.instagram.com/reel-1',
    readyState: 4, paused: false, _rect: hiddenAtMount
  });
  h.doc.body.appendChild(reelVideo);
  h.triggerMO([{ type: 'childList', target: h.doc.body, addedNodes: [reelVideo], removedNodes: [] }]);
  await h.tick();
  h.flushRaf();
  assert.equal(h.flyVisible, false);

  // SPA navigates to the Reel and reveals the pre-mounted observed video without firing a new intersection callback.
  reelVideo._rect = visibleAfterNav;
  h.doc.elementsFromPoint = () => [reelVideo];
  h.context.location.href = 'https://www.instagram.com/reel/CxNav999/';
  h.window.dispatch('popstate');
  h.flushRaf();
  await h.tick();
  h.flushRaf();
  assert.equal(h.flyVisible, true);
});

// ---- aaa.54: discovery, recovery and scan-order regressions -------------------------------

test('a discovery walk whose cursor is removed between frames still reaches the rest of its root', async () => {
  const h = makeContentHarness();
  h.flushRaf(); await h.tick(); h.flushRaf();
  const container = new h.Elem('main');
  const churn = new h.Elem('div');
  const fillers = [];
  for (let i = 0; i < 1200; i++) { const filler = new h.Elem('span'); fillers.push(filler); churn.appendChild(filler); }
  const card = new h.Elem('article');
  const v = new h.Video({ src: 'blob:https://www.tiktok.com/late', currentSrc: 'blob:https://www.tiktok.com/late',
    readyState: 4, paused: false });
  card.appendChild(v);
  container.append(churn, card);
  h.doc.body.appendChild(container);
  h.triggerMO([{ type: 'childList', target: h.doc.body, addedNodes: [container], removedNodes: [] }]);
  h.stepRaf();   // One bounded frame: the cursor pauses inside the churn.
  assert.equal(h.host, null, 'the walk is still in progress');
  // The page replaces the subtree holding the paused cursor, as a hydrating feed does.
  for (const filler of fillers) filler.isConnected = false;
  churn.remove();
  h.triggerMO([{ type: 'childList', target: container, addedNodes: [], removedNodes: [churn] }]);
  h.flushRaf(); await h.tick(); h.flushRaf();
  assert.ok(h.host && h.flyVisible, 'the playing video after the removed subtree must still be discovered');
});

// A playing video whose rendered box is rejected (opacity 0) when playback starts. Preferences
// are settled first: until the hidden-hosts preference loads the Butterfly is suppressed, and
// loading it re-evaluates every player, which would hide the defect these tests exist to expose.
async function playingWhileInvisible(href, prepare = () => {}) {
  const h = makeContentHarness({ href });
  await h.tick(); h.flushRaf();
  prepare(h);
  const origin = new URL(href).origin;
  const article = new h.Elem('article');
  const v = new h.Video({ src: `blob:${origin}/fade`, currentSrc: `blob:${origin}/fade`, readyState: 4, paused: false, _visible: false });
  article.appendChild(v);
  h.doc.body.appendChild(article);
  h.triggerMO([{ type: 'childList', target: h.doc.body, addedNodes: [article], removedNodes: [] }]);
  h.flushRaf(); await h.tick(); h.flushRaf();
  h.doc.dispatch('playing', { target: v });
  h.flushRaf(); await h.tick(20); h.flushRaf();
  assert.ok(!h.flyVisible, 'an invisible player is never selected');
  return { h, v };
}
const reportedMissing = h => h.sentMessages.some(message => JSON.stringify(message).includes('butterfly-missing'));

test('a feed video still fading in when playback starts gets the Butterfly once it is visible', async () => {
  const { h, v } = await playingWhileInvisible('https://www.tiktok.com/');
  v._visible = true;     // The transition progresses. The page raises no event for it.
  v.currentTime = 1.5;
  await h.tick(500); h.flushRaf();
  assert.ok(h.host && h.flyVisible, 'the early bounded recheck attaches the now-visible playing video');
});

test('the same recovery runs on a site VESPER has no special knowledge of, without reporting', async () => {
  const { h, v } = await playingWhileInvisible('https://videos.example.org/watch/abc');
  v._visible = true;
  v.currentTime = 1.5;
  await h.tick(500); h.flushRaf();
  assert.ok(h.host && h.flyVisible);
  assert.ok(!reportedMissing(h));
});

test('a player paused during its fade still becomes eligible when visible', async () => {
  const { h, v } = await playingWhileInvisible('https://www.tiktok.com/');
  v.paused = true;
  v._visible = true;
  await h.tick(500); h.flushRaf();
  assert.ok(h.host && h.flyVisible, 'a ready paused player is still downloadable');
  assert.ok(!reportedMissing(h));
});

test('a fade longer than the early recheck is still caught by the final one', async () => {
  const { h, v } = await playingWhileInvisible('https://www.tiktok.com/');
  v.currentTime = 0.4;
  await h.tick(450); h.flushRaf();
  assert.ok(!h.flyVisible, 'still invisible at the early recheck');
  v._visible = true;
  v.currentTime = 1.2;
  await h.tick(700); h.flushRaf();
  assert.ok(h.host && h.flyVisible, 'the final recheck attaches it');
});

test('a recorded placement miss does not disarm recovery for the next card', async () => {
  const { h, v } = await playingWhileInvisible('https://www.tiktok.com/', harness => harness.context.testRecordPlacementMiss());
  v._visible = true;
  v.currentTime = 1.5;
  await h.tick(500); h.flushRaf();
  assert.ok(h.host && h.flyVisible, 'recovery runs inside the diagnostic rate limit');
  assert.ok(!reportedMissing(h), 'a recovered placement is not reported as missing');
});

test('a long feed session still reaches the newest card when CSS alone reveals it', async () => {
  const h = makeContentHarness();
  const feed = new h.Elem('main');
  for (let i = 0; i < 300; i++) {
    feed.appendChild(new h.Video({ src: `blob:https://www.tiktok.com/old-${i}`, currentSrc: `blob:https://www.tiktok.com/old-${i}`,
      readyState: 4, paused: true, _visible: false }));
  }
  const newest = new h.Video({ src: 'blob:https://www.tiktok.com/newest', currentSrc: 'blob:https://www.tiktok.com/newest',
    readyState: 4, paused: false, _visible: false });
  feed.appendChild(newest);
  h.doc.body.appendChild(feed);
  h.triggerMO([{ type: 'childList', target: h.doc.body, addedNodes: [feed], removedNodes: [] }]);
  h.flushRaf(); await h.tick(); h.flushRaf();
  assert.equal(h.host, null, 'nothing is visible yet');
  newest._visible = true;
  h.window.dispatch('scroll');
  h.flushRaf(); await h.tick(); h.flushRaf();
  assert.ok(h.host && h.flyVisible, 'the 301st observed player must be inside the bounded recovery scan');
});

test('an elevated desktop is explained instead of reported as a failed connection', async () => {
  // The helper and the page script each hold this sentence. Read the helper's copy from its source
  // so the two cannot drift apart unnoticed.
  const helper = readFileSync(new URL('../../src/Vesper.Protocol/BridgeFailure.cs', import.meta.url), 'utf8');
  const declared = /PrivilegeMismatch =\s*"([^"]+)"/.exec(helper)?.[1];
  assert.ok(declared, 'the helper declares its privilege explanation');
  const h = makeContentHarness();
  await h.tick();
  const shown = reply => h.context.testErrorMessage(reply).textContent;
  assert.equal(shown({ ok: false, code: 'app-unavailable', message: declared }), declared);
  assert.equal(shown({ ok: false, code: 'app-unavailable', message: 'The desktop connection is unavailable.' }),
    'Could not connect to the desktop helper.');
});

test('a long fade that outlasts both placement checks recovers on playback progress', async () => {
  const { h, v } = await playingWhileInvisible('https://www.tiktok.com/');
  await h.tick(1000); h.flushRaf();
  assert.equal(h.flyVisible, false);
  v._visible=true; v.currentTime=2;
  h.doc.dispatch('timeupdate',{target:v});
  h.flushRaf();
  assert.ok(h.host && h.flyVisible);
  assert.equal(h.sentMessages.filter(m=>m.type==='media-options').length,0);
});

test('a recycled playing incumbent does not hide a newly visible active feed video',async()=>{
  const h=makeContentHarness();
  await h.tick();h.flushRaf();
  const old=new h.Video({src:'https://cdn.test/old.mp4',currentSrc:'https://cdn.test/old.mp4',readyState:4,paused:false});
  const next=new h.Video({src:'https://cdn.test/new.mp4',currentSrc:'https://cdn.test/new.mp4',readyState:4,paused:false,_visible:false});
  h.doc.body.appendChild(old);h.doc.body.appendChild(next);
  h.triggerMO([{type:'childList',target:h.doc.body,addedNodes:[old,next],removedNodes:[]}]);
  h.flushRaf();await h.tick();h.flushRaf();
  assert.ok(h.flyVisible);
  assert.equal(h.context.testCurrentVideo(),old);
  // Recycled incumbent still playing but no longer rendered. No scroll, IO,
  // layout or new playing notification accompanies the replacement.
  old._visible=false;
  next._visible=true;next.currentTime=2;
  h.doc.dispatch('timeupdate',{target:next});h.flushRaf();
  assert.ok(h.flyVisible);
  assert.equal(h.context.testCurrentVideo(),next);
  assert.equal(h.sentMessages.filter(m=>m.type==='media-options').length,0);
});

test('transparent active video on a visible composited feed card retains its Butterfly', async () => {
  for (const scenario of ['active', 'wide-stage', 'wide-paused', 'hidden-container', 'unplayed', 'covered', 'tiny']) {
    const h = makeContentHarness();
    const card = new h.Elem('article');
    const surface = new h.Elem('div');
    const v = new h.Video({
      src: 'blob:https://www.tiktok.com/composited', currentSrc: 'blob:https://www.tiktok.com/composited',
      readyState: 4, videoWidth: 608, paused: false, currentTime: 2,
      _visible: false, _computedStyle: { opacity: '0' }
    });
    card.append(v, surface);
    h.doc.body.appendChild(card);
    h.doc.elementFromPoint = () => surface;
    if (scenario.startsWith('wide-')) card._rect = {left:40,top:40,right:950,bottom:740,width:910,height:700};
    if (scenario === 'wide-paused') v.paused = true;
    if (scenario === 'hidden-container') card._computedStyle = { opacity: '0' };
    if (scenario === 'unplayed') { v.paused = true; v.currentTime = 0; }
    if (scenario === 'covered') h.doc.elementFromPoint = () => h.doc.body;
    if (scenario === 'tiny') v._rect = { left: 200, top: 40, right: 250, bottom: 90, width: 50, height: 50 };
    h.triggerMO([{ type: 'childList', target: h.doc.body, addedNodes: [card], removedNodes: [] }]);
    h.doc.dispatch('playing', { target: v });
    h.flushRaf(); await h.tick(); h.flushRaf();
    const expected = ['active','wide-stage','wide-paused'].includes(scenario);
    assert.equal(h.flyVisible, expected, scenario);
    if (expected) assert.equal(h.context.testCurrentVideo(), v);
    assert.equal(h.sentMessages.filter(m => m.type === 'media-options').length, 0, 'presentation must not initiate acquisition');
  }
});
test('fresh parent evidence keeps the newest twelve append witnesses',async()=>{
  const h=makeContentHarness();
  const v=new h.Video({src:'blob:https://www.tiktok.com/append',currentSrc:'blob:https://www.tiktok.com/append',readyState:4});
  const now=Date.now(), rows=Array.from({length:24},(_,i)=>({path:'https://cdn.test/part'+i,seen:now-24000+i*1000,fingerprint:i.toString(16).padStart(64,'0')}));
  v.dispatchEvent=event=>{if(event.type==='vesper-media-provenance-request')v.setAttribute('data-vesper-media-provenance',JSON.stringify({paths:rows,tracks:[]}));return true;};
  const evidence=h.context.testWitness(v,{src:v.currentSrc,srcObject:v.srcObject,changedAt:now-25000});
  assert.equal(evidence.fingerprints.length,24);
  assert.deepEqual([...evidence.recent],rows.slice(-12).reverse().map(row=>row.fingerprint));
});

test('deep composited playback surfaces tolerate a center overlay but reject mostly covered media',async()=>{
  for(const covered of [false,true]){
    const h=makeContentHarness(), card=new h.Elem('article'),surface=new h.Elem('div');
    const player=new h.Video({src:'blob:https://www.tiktok.com/fixture',currentSrc:'blob:https://www.tiktok.com/fixture',
      readyState:4,videoWidth:608,paused:false,currentTime:2,_visible:false,_computedStyle:{opacity:'0'}});
    let parent=card;
    for(let i=0;i<7;i++){const wrap=new h.Elem('div');parent.appendChild(wrap);parent=wrap;}
    parent.appendChild(player);card.appendChild(surface);h.doc.body.appendChild(card);
    h.doc.elementFromPoint=(x,y)=>covered||x>340&&x<460&&y>300&&y<500?h.doc.body:surface;
    h.triggerMO([{type:'childList',target:h.doc.body,addedNodes:[card],removedNodes:[]}]);
    h.doc.dispatch('playing',{target:player});h.flushRaf();await h.tick();h.flushRaf();
    assert.equal(h.flyVisible,!covered);
    if(!covered)assert.equal(h.context.testCurrentVideo(),player);
    assert.equal(h.sentMessages.filter(m=>m.type==='media-options').length,0);
  }
});

test('ordinary video pages recover a butterfly after a prolonged layout fade', async () => {
  const { h, v } = await playingWhileInvisible('https://video.example/watch');
  await h.tick(1000); h.flushRaf();
  assert.equal(h.flyVisible, false);
  v._visible=true; v.currentTime=2;
  h.doc.dispatch('timeupdate',{target:v});
  h.flushRaf();
  assert.ok(h.host && h.flyVisible);
  assert.equal(h.sentMessages.filter(m=>m.type==='media-options').length,0);
});

const recoveredSource = label => ({ok:true,data:{sourceChoices:[{token:'fixture',label,durationSeconds:15,requiresConfirmation:true,independentConfirmation:true}]}});
async function recoveryFixture(respond, href = 'https://www.tiktok.com/@fixture/video/7400000000000000001') {
  const h = makeContentHarness({href, respond: message => message.type === 'media-options' && !message.prefetch
    ? respond(message) : {ok:true}});
  const v = new h.Video({src:'blob:'+new URL(href).origin+'/first',currentSrc:'blob:'+new URL(href).origin+'/first',readyState:4,paused:false});
  h.doc.body.appendChild(v);
  h.triggerMO([{type:'childList',target:h.doc.body,addedNodes:[v],removedNodes:[]}]);
  h.flushRaf(); await h.tick(); h.flushRaf();
  assert.equal(h.context.testCurrentVideo(),v);
  return {h,v,requests:()=>h.sentMessages.filter(m=>m.type==='media-options'&&!m.prefetch)};
}
const pickerText = node => [node?.textContent,...(node?.children||[]).map(pickerText)].filter(Boolean).join(' ');

test('a region-restricted lookup does not hide a complete retained clear playback', async () => {
  for (const mode of ['region', 'security', 'protected', 'incomplete']) {
    const {h,v,requests}=await recoveryFixture(() => ({ok:false, code:mode==='protected'?'protected':mode==='region'?'region-restricted':'blocked',
      data:{resolver:mode==='security'?'BlockedBySecurityPolicy':mode==='protected'?'DrmProtected':'RegionRestricted'}}));
    const video={id:'video',revision:1,role:'video',mimeType:'video/mp4',bufferedComplete:mode!=='incomplete',
      ended:true,timelineAdjusted:false,hasInit:true,initLength:100,retainedBytes:1200,totalAppendedBytes:1200};
    const audio={...video,id:'audio',role:'audio',mimeType:'audio/mp4'};
    v.dispatchEvent=event=>{
      if(event.type==='vesper-media-provenance-request')
        v.setAttribute('data-vesper-media-provenance',JSON.stringify({paths:[],tracks:[video,audio]}));
      return true;
    };
    await h.context.testLoad();
    const text=pickerText(h.context.testPanel());
    if(mode==='region') assert.match(text,/Playback copy/);
    else assert.doesNotMatch(text,/Playback copy/);
    if(mode==='incomplete') {
      assert.match(text,/only part of this playback/);
      assert.ok(h.sentMessages.some(m=>m.type==='diagnostic-failure'&&m.facts.reason==='playback-incomplete'));
    } else {
      assert.doesNotMatch(text,/only part of this playback/);
    }
    assert.equal(requests().length,1,mode);
    assert.equal(h.fetchCalls.length,0,mode);
    assert.equal(h.sentMessages.filter(m=>m.type==='media-select').length,0,mode);
    h.context.testClose();
  }
});

test('a transient discovery failure is refreshed once without a second click or submission',async()=>{
  for(const mode of ['recovered','exhausted','refused','rate-limited','closed']){
    let calls=0;
    const {h,requests}=await recoveryFixture(()=>{
      calls++;
      if(mode==='refused')return {ok:false,code:'source-unavailable',data:{status:403}};
      if(mode==='rate-limited')return {ok:false,code:'network',data:{retryAt:new Date(Date.now()+60000).toISOString()}};
      return calls===2&&mode==='recovered'?recoveredSource('Recovered fixture'):{ok:false,code:'host-error'};
    });
    const pending=h.context.testLoad();
    if(mode==='closed'){await h.tick(30);h.context.testClose();}
    await pending;
    const primary = requests().filter(message=>!message.addressBarFallback);
    const fallbacks = requests().filter(message=>message.addressBarFallback);
    assert.equal(primary.length, ['recovered','exhausted'].includes(mode)?2:1,mode);
    // A refused observed source is not replayed; only the independent page address is tried.
    assert.equal(fallbacks.length,mode==='refused'?1:0,mode);
    if(mode==='recovered'){
      assert.equal(primary[1].refresh,true);
      assert.match(pickerText(h.context.testPanel()),/Recovered fixture/);
      assert.doesNotMatch(pickerText(h.context.testPanel()),/Try again/);
    }
    if(mode==='closed')assert.equal(h.context.testLookup(),null);
    assert.equal(h.sentMessages.filter(m=>m.type==='media-select').length,0,mode);
    h.context.testClose();
  }
});

test('address-bar formats render in the existing picker after a terminal miss',async()=>{
  const {h,requests}=await recoveryFixture(message=>message.addressBarFallback
    ? {ok:true,data:{title:'Page result',duration:15,mediaSession:'a'.repeat(32),
      choices:[{index:0,label:'Best quality',detail:'720p',container:'mp4'}]}}
    : {ok:false,code:'source-unavailable',data:{status:403}});
  await h.context.testLoad();
  assert.equal(requests().length,2);
  assert.equal(requests()[0].addressBarFallback,undefined);
  assert.equal(requests()[1].addressBarFallback,true);
  const text=pickerText(h.context.testPanel());
  assert.match(text,/Page result/);
  assert.match(text,/Best quality/);
  assert.match(text,/Confirm the intended format/);
  assert.equal(h.sentMessages.filter(m=>m.type==='media-select').length,0);
  h.context.testClose();
});

test('a same-post source reload refreshes discovery but a recycled post invalidates it',async()=>{
  for(const mode of ['same','silent','recycled']){
    let finish;
    const {h,v,requests}=await recoveryFixture(message=>message.refresh?recoveredSource('New source'):new Promise(r=>{finish=r}));
    const pending=h.context.testLoad();
    await h.tick(10);
    assert.equal(requests().length,1);
    if(mode==='silent'){
      v.src=v.currentSrc='blob:https://www.tiktok.com/second';
      h.doc.dispatch('timeupdate',{target:v});
    }else{
      v.readyState=0;
      h.doc.dispatch('emptied',{target:v});
      if(mode==='recycled')h.context.location.href='https://www.tiktok.com/@fixture/video/7400000000000000002';
      v.src=v.currentSrc='blob:https://www.tiktok.com/second';
      h.doc.dispatch('loadstart',{target:v});
      v.readyState=4;
      h.doc.dispatch('loadedmetadata',{target:v});
    }
    h.flushRaf();await h.tick();h.flushRaf();
    finish(recoveredSource('Stale source'));
    await pending;
    assert.equal(requests().length,mode!=='recycled'?2:1,mode);
    if(mode!=='recycled'){
      assert.notEqual(requests()[0].generation,requests()[1].generation);
      assert.equal(requests()[1].playerUrl,v.currentSrc);
      assert.match(pickerText(h.context.testPanel()),/New source/);
      assert.doesNotMatch(pickerText(h.context.testPanel()),/Stale source/);
    }else assert.equal(h.context.testLookup(),null);
    assert.equal(h.sentMessages.filter(m=>m.type==='media-select').length,0);
    h.context.testClose();
  }
});
