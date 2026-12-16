// MAIN-world universal media provenance, MSE SourceBuffer reconstruction, byte-slice association,
// shadow-DOM player discovery, and live player-config inspection across any website.
(() => {
  'use strict';
  // Registered exactly once by the static MAIN-world manifest entry.
  // Do not let a page-controlled global disable this witness or serve as auth.

  if (typeof WeakRef !== 'function') return;

  const MAX_SOURCES = 24;
  const MAX_BUFFERS = 256;
  const MAX_URLS_PER_TRACK = 64;
  const MAX_INIT_BYTES = 256 * 1024;
  const RETAINED_CHUNK_BYTES = 256 * 1024;
  const MAX_TRACK_BUFFER_BYTES = 24 * 1024 * 1024;
  const MAX_TOTAL_MSE_BYTES = 64 * 1024 * 1024;
  const SPILL_THRESHOLD = 12 * 1024 * 1024;
  const MAX_SPILL_BYTES = 16 * 1024 * 1024 * 1024;
  const spillAvailable = typeof globalThis.navigator?.storage?.getDirectory === 'function';
  // Include retired files until deletion succeeds. Otherwise rapid track
  // replacement can exceed the document budget while cleanup is pending.
  let totalSpillBytes = 0;
  const retiringSpills = new Set();
  const MAX_SPILL_READS = 4;
  let activeSpillReads = 0;
  let spillSerial = 0;
  let scratchDirectory;
  // A directory's age does not prove its owner is dead. Only the new namespace
  // uses a lifetime Web Lock, which is released automatically on document death.
  const QUOTA_USAGE_FRACTION = 0.8;
  const scratchLocks = globalThis.navigator?.locks;
  const lockAvailable = typeof scratchLocks?.request === 'function';
  let spillQuotaBlocked = false;
  let nextQuotaCheck = 0;
  let ownScratchName, releaseScratch;
  const scratchName = () => ownScratchName ??=
    (lockAvailable ? 'vesper-playback-v2-' : 'vesper-playback-') + crypto.randomUUID();

  async function refreshSpillQuota() {
    if (Date.now() < nextQuotaCheck) return;
    nextQuotaCheck = Date.now() + 10000;
    try {
      const estimate = await globalThis.navigator.storage.estimate?.();
      if (estimate && estimate.quota > 0)
        spillQuotaBlocked = estimate.usage / estimate.quota > QUOTA_USAGE_FRACTION;
    } catch {}
  }

  async function pruneOrphanScratch(root) {
    if (!lockAvailable) return;
    try {
      for await (const [name, handle] of root.entries()) {
        if (handle.kind !== 'directory' || name === ownScratchName
            || !/^vesper-playback-v2-[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i.test(name)) continue;
        // Never delete a directory owned by another live tab or frame.
        await scratchLocks.request(name, {ifAvailable:true}, async lock => {
          if (lock) await root.removeEntry(name, {recursive:true});
        }).catch(() => {});
      }
    } catch {}
  }

  async function openScratch(root) {
    const name = scratchName();
    await refreshSpillQuota();
    if (spillQuotaBlocked) throw new Error('Playback storage quota is low.');
    if (!lockAvailable) return {root, dir:await root.getDirectoryHandle(name,{create:true})};
    return new Promise((resolve,reject) => {
      const lifetime = new Promise(done => { releaseScratch = done; });
      void scratchLocks.request(name, async () => {
        try {
          const dir = await root.getDirectoryHandle(name,{create:true});
          resolve({root,dir});
          void pruneOrphanScratch(root);
          await lifetime;
        } catch (error) { reject(error); }
      }).catch(reject);
    });
  }
  const TTL = 120_000;
  const apply = Reflect.apply;
  const now = Date.now.bind(Date);

  const objectUrls = new Map();       // blobUrl -> { ref: WeakRef<MediaSource|Blob>, createdAt, tracks: Set<TrackState>, paths: Map }
  const playerRecords = new WeakMap(); // active element -> exact object URL and weak object reference
  // A structural reset can change the program without changing the MediaSource URL.
  // This counter is a negative continuity signal, never an identity or acquisition proof.
  const invalidateContinuity = track => {
    const owner = track?.ownerRef.deref(), state = owner && mediaSources.get(owner);
    if (state) state.epoch = (state.epoch || 0) + 1;
  };
  const sourceOwners = new WeakMap(); // SourceBuffer -> TrackState
  const mediaSources = new WeakMap(); // MediaSource -> tracks
  const bufferProvenance = new WeakMap(); // ArrayBuffer | Blob -> ProvenanceRecord
  const streamProvenance = new WeakMap(); // ReadableStream -> SourceDescriptor
  const readerProvenance = new WeakMap(); // ReadableStreamDefaultReader -> SourceDescriptor
  const readerAssemblies = new Map();
  const MAX_READER_BYTES = 2 * 1024 * 1024;
  let nextReader = 0;
  const requestMeta = new WeakMap();      // XMLHttpRequest -> { method, url, rangeHeader }
  const bufferRing = [];
  const retainedMseOrder = [];
  let totalRetainedBytes = 0;
  let activePlayback, selectedPlayback;
  const MAX_RETAINED_TRACKS = 32;
  // The isolated extension supplies this policy. Until it has loaded, keep
  // only cheap attribution, never copied playback bytes.
  let retentionEnabled = false;
  let pendingDigests = 0;
  const postRecords = new Map();
  const postSource = globalThis.VesperPlayerSource;
  const observedJson = new WeakSet();
  const MAX_POST_JSON = 2 * 1024 * 1024;

  function postResponseSite(address, type) {
    const url = parseHttpUrl(address);
    if (!postSource || !url || url.origin !== globalThis.location?.origin) return null;
    const json = /json/i.test(type || '');
    if (json && /(?:^|\.)tiktok\.com$/.test(url.hostname)
        && /^\/(?:api\/|aweme\/)/.test(url.pathname)) return 'tiktok';
    if (/(?:^|\.)instagram\.com$/.test(url.hostname)
        && (json && /^\/(?:api\/v1\/|graphql\/query(?:\/|$))/.test(url.pathname)
          || /^\/graphql\/query\/?$/.test(url.pathname) && /^text\/plain(?:;|$)/i.test(type||''))) return 'instagram';
    return null;
  }

  function rememberPostResponse(response, address, type, value) {
    const site = postResponseSite(address,type);
    if (!site || !value || typeof value !== 'object' || observedJson.has(response)) return;
    observedJson.add(response);
    const at = now();
    for (const row of postSource.responsePostRecords(value,site)) {
      postRecords.delete(row.identity);
      postRecords.set(row.identity,{...row,at});
    }
    for (const [key,row] of postRecords) if (at-row.at>TTL) postRecords.delete(key);
    while (postRecords.size>64) postRecords.delete(postRecords.keys().next().value);
  }

  function rememberPostText(response, address, type, value) {
    if (observedJson.has(response) || !postResponseSite(address,type)
        || typeof value !== 'string' || value.length > MAX_POST_JSON) return;
    // Some Relay and XHR clients consume JSON as text. Only inspect the
    // original successful response, not arbitrary page-created JSON.
    try {
      const raw = value.replace(/^for\s*\(;;\);\s*/, '');
      let parsed;
      try { parsed = JSON.parse(raw); }
      catch {
        // Relay may deliver several independent JSON envelopes in one
        // consumed response. Parse only bounded, wholly valid records.
        if (postResponseSite(address,type)!=='instagram') return;
        const lines=raw.split(/\r?\n/).filter(line=>line.trim());
        if (lines.length<2 || lines.length>32) return;
        parsed=lines.map(line=>JSON.parse(line.replace(/^\s*for\s*\(;;\);\s*/, '')));
      }
      rememberPostResponse(response,address,type,parsed);
    } catch {}
  }

  function rememberXhrPost(xhr, value) {
    const meta = requestMeta.get(xhr);
    if (!meta || xhr.readyState !== 4 || xhr.status < 200 || xhr.status >= 300
        || observedJson.has(meta)) return;
    meta.completedAt ??= now();
    if (now()-meta.completedAt>TTL) return;
    const type=xhr.getResponseHeader?.('content-type');
    if (xhr.responseType==='json') rememberPostResponse(meta,xhr.responseURL,type,value);
    else if (!xhr.responseType || xhr.responseType==='text') rememberPostText(meta,xhr.responseURL,type,value);
  }

  // The content script asks for one selected post, never the cached feed.
  document.addEventListener('vesper-post-declaration-request',event=>{
    const player=event.composedPath?.()[0] || event.target;
    if (!(player instanceof HTMLMediaElement) || player.mediaKeys || player.readyState<2) return;
    try {
      const identity=player.getAttribute('data-vesper-post-identity');
      const row=postRecords.get(identity);
      if (!row || now()-row.at>TTL || !Number.isFinite(player.duration)
          || Math.abs(row.duration-player.duration)>Math.max(1,player.duration*.03)) return;
      player.setAttribute('data-vesper-post-declaration',JSON.stringify(row.urls));
    } catch {}
  },true);

  // Answer a reverse lookup from the player's exact loaded source or byte
  // provenance of its active buffers; never use feed order, titles or timing.
  document.addEventListener('vesper-playback-post-request',event=>{
    const player=event.composedPath?.()[0] || event.target;
    if (!(player instanceof HTMLMediaElement) || player.mediaKeys || player.readyState<2) return;
    try {
      const host=location.hostname;
      const site=/(?:^|\.)tiktok\.com$/.test(host)?'tiktok':/(?:^|\.)instagram\.com$/.test(host)?'instagram':null;
      if (!site) return;
      const at=now(), addresses=new Set();
      const direct=!player.srcObject && postSource.declaredMediaUrl(player.currentSrc,site);
      if (direct) addresses.add(direct);
      const state=mediaSourceState(player);
      const record=player.srcObject ? null : currentObjectRecord(player);
      const collect=entries=>{
        for(const item of entries) {
          const e=item.evidence;
          if(at-item.seen>TTL || at-e.at>TTL || e.fragmentOnly || !e.fingerprint) continue;
          const exact=postSource.declaredMediaUrl(e.address,site);
          if(exact && addresses.size<24) addresses.add(exact);
        }
      };
      if(state) for(const track of state.tracks) { if(activeBuffer(track)) collect(track.paths.values()); }
      else if(record?.paths) collect(record.paths.values());
      const records=[...postRecords.values()].filter(row=>at-row.at<=TTL);
      const identity=postSource.postIdentityForPlayback(records,[...addresses],player.duration,site);
      if(identity) player.setAttribute('data-vesper-playback-post',identity);
    } catch {}
  },true);

  const SLICE_QUERY_KEYS = new Set(['bytestart', 'byteend', 'range', 'sq', 'segment', 'seg', 'chunk', 'frag', 'part']);

  function replace(object, name, wrapper) {
    try {
      const descriptor = Object.getOwnPropertyDescriptor(object, name);
      if (!descriptor || typeof descriptor.value !== 'function') return false;
      Object.defineProperty(object, name, { ...descriptor, value: wrapper(descriptor.value) });
      return true;
    } catch { return false; }
  }

  function parseHttpUrl(address) {
    if (typeof address !== 'string' || !address || address.length > 4096 || /[\r\n\0]/.test(address)) return null;
    try {
      const url = new URL(address, globalThis.location?.href);
      if (!['http:', 'https:'].includes(url.protocol) || url.username || url.password) return null;
      url.hash = '';
      return url;
    } catch { return null; }
  }

  function extractSliceRange(url, contentRange, requestRange, byteLength) {
    if (typeof contentRange === 'string') {
      const match = /^bytes\s+(\d+)-(\d+)\/(\d+|\*)$/i.exec(contentRange.trim());
      if (match) {
        const start = Number(match[1]), end = Number(match[2]);
        const total = match[3] === '*' ? null : Number(match[3]);
        if (Number.isSafeInteger(start) && Number.isSafeInteger(end) && end >= start)
          return { start, end, total: Number.isSafeInteger(total) && total > 0 ? total : null, mode: 'http-range' };
      }
    }
    const bs = url.searchParams.get('bytestart');
    const be = url.searchParams.get('byteend');
    if (bs !== null && /^\d+$/.test(bs)) {
      const start = Number(bs);
      const end = be !== null && /^\d+$/.test(be) ? Number(be) : (byteLength > 0 ? start + byteLength - 1 : start);
      if (Number.isSafeInteger(start) && Number.isSafeInteger(end) && end >= start)
        return { start, end, total: null, mode: 'query-bytestart' };
    }
    const rangeParam = url.searchParams.get('range');
    if (rangeParam && /^\d+-\d+$/.test(rangeParam)) {
      const [s, e] = rangeParam.split('-').map(Number);
      if (Number.isSafeInteger(s) && Number.isSafeInteger(e) && e >= s)
        return { start: s, end: e, total: null, mode: 'query-range' };
    }
    if (typeof requestRange === 'string') {
      const m = /^bytes=(\d+)-(\d*)$/i.exec(requestRange.trim());
      if (m) {
        const start = Number(m[1]);
        const end = m[2] ? Number(m[2]) : (byteLength > 0 ? start + byteLength - 1 : start);
        if (Number.isSafeInteger(start) && Number.isSafeInteger(end) && end >= start)
          return { start, end, total: null, mode: 'request-range' };
      }
    }
    return null;
  }

  function canonicalizeSliceUrl(url) {
    const copy = new URL(url.href);
    const parts = copy.search.slice(1).split('&');
    const kept = parts.filter(part => part && !/^(?:bytestart|byteend|range)=/i.test(part));
    if (kept.length === parts.length || !copy.search) return null;
    copy.search = kept.length ? '?' + kept.join('&') : '';
    return copy.href;
  }

  function describeNetworkSource(address, mime = '', contentRange = '', requestRange = '', contentLength = null) {
    const url = parseHttpUrl(address);
    if (!url) return null;
    const cleanMime = String(mime || '').split(';')[0].trim().toLowerCase();
    const isManifest = /\.(?:m3u8|mpd)(?:[?#]|$)/i.test(url.href) || /(?:mpegurl|dash\+xml)/i.test(cleanMime);
    const isMediaLike = isManifest
      || /^(?:video\/|audio\/|application\/(?:octet-stream|mp4|ogg|vnd\.yt-ump))/i.test(cleanMime)
      || /\.(?:m4s|cmfv|cmfa|ts|aac|mp4|m4v|m4a|webm|mp3|ogg|opus|flac)(?:[?#]|$)/i.test(url.pathname)
      || [...url.searchParams.keys()].some(k => SLICE_QUERY_KEYS.has(k.toLowerCase()));
    if (!isMediaLike) return null;
    const declaredLen = /^\d+$/.test(String(contentLength ?? '')) ? Number(contentLength) : null;
    const slice = extractSliceRange(url, contentRange, requestRange, declaredLen || 0);
    return {
      address: url.href,
      path: url.origin + url.pathname,
      canonicalUrl: slice ? canonicalizeSliceUrl(url) : null,
      mime: cleanMime,
      isManifest,
      slice,
      declaredLength: declaredLen,
      at: now(),
      fingerprint: null
    };
  }

  function computeDigestAsync(record) {
    if (record.fingerprint || pendingDigests >= 24 || typeof TextEncoder !== 'function' || !globalThis.crypto?.subtle) return;
    pendingDigests++;
    try {
      globalThis.crypto.subtle.digest('SHA-256', new TextEncoder().encode(record.address))
        .then(buf => {
          record.fingerprint = Array.from(new Uint8Array(buf), b => b.toString(16).padStart(2, '0')).join('');
        }, () => {})
        .finally(() => { pendingDigests--; });
    } catch { pendingDigests--; }
  }


  // Only a complete 206 body with an independently visible Content-Range can
  // establish an exact range witness. Request hints and copied samples cannot.
  function confirmedHttpRange(descriptor, status, encoding) {
    const range=descriptor?.slice;
    if (status!==206 || !range || range.mode!=='http-range' || range.start<0
        || !Number.isSafeInteger(range.total) || range.total<=range.end
        || encoding && String(encoding).toLowerCase()!=='identity') return null;
    const length=range.end-range.start+1;
    return Number.isSafeInteger(length) && length>0 ? {start:range.start,end:range.end} : null;
  }

  function appendRangeWitness(prov, exact, bytes, inspected, item) {
    const range=prov?.httpRange;
    if (prov!==exact || !range || !prov.sample || !inspected?.hasMedia || inspected.hasInit
        || inspected.container==='unknown' || prov.slice?.start!==range.start || prov.slice?.end!==range.end
        || bytes.byteOffset!==prov.start || bytes.byteLength!==prov.end-prov.start
        || bytes.byteLength!==range.end-range.start+1) return null;
    const key='vesper-range-v1\n'+prov.address+'\n'+range.start+'\n'+bytes.byteLength;
    if (pendingDigests<24 && typeof TextEncoder==='function' && globalThis.crypto?.subtle) {
      pendingDigests++;
      try {
        globalThis.crypto.subtle.digest('SHA-256',new TextEncoder().encode(key))
          .then(buf=>{item.rangeFingerprint=Array.from(new Uint8Array(buf),b=>b.toString(16).padStart(2,'0')).join('');},()=>{})
          .finally(()=>{pendingDigests--;});
      }catch{pendingDigests--;}
    }
    return key;
  }

  function inspectMediaBytes(input) {
    try {
      const bytes = ArrayBuffer.isView(input)
        ? new Uint8Array(input.buffer, input.byteOffset, input.byteLength)
        : input instanceof ArrayBuffer ? new Uint8Array(input) : null;
      if (!bytes || bytes.length < 8) return null;
      const view = new DataView(bytes.buffer, bytes.byteOffset, bytes.byteLength);
      const firstWord = view.getUint32(0);

      // WebM / Matroska EBML header (0x1A45DFA3) vs Cluster (0x1F43B675)
      if (firstWord === 0x1a45dfa3) return { container: 'webm', hasInit: true, hasMedia: bytes.length > 4096 };
      if (firstWord === 0x1f43b675) return { container: 'webm', hasInit: false, hasMedia: true, fragmentOnly: true };

      // MPEG-TS 188-byte packets
      if (bytes.length >= 376 && bytes[0] === 0x47 && bytes[188] === 0x47)
        return { container: 'ts', hasInit: false, hasMedia: true };

      // ISO BMFF / MP4 / fMP4 box scan
      let offset = 0, hasFtyp = false, hasMoov = false, hasMoof = false, hasMdat = false, initEnd = 0;
      let partialMedia = false;
      for (let i = 0; i < 64 && offset + 8 <= bytes.length; i++) {
        let size = view.getUint32(offset), header = 8;
        const type = view.getUint32(offset + 4);
        if (size === 1) {
          if (offset + 16 > bytes.length) break;
          size = view.getUint32(offset + 8) * 4294967296 + view.getUint32(offset + 12);
          header = 16;
        } else if (size === 0) {
          size = bytes.length - offset;
        }
        if (!Number.isSafeInteger(size) || size < header) break;
        if (offset + size > bytes.length) {
          partialMedia = hasMoov && offset === initEnd && (type === 0x6d6f6f66 || type === 0x6d646174);
          break;
        }
        if (type === 0x66747970) { hasFtyp = true; if (!hasMoof && !hasMdat) initEnd = offset + size; } // ftyp
        else if (type === 0x6d6f6f76) { hasMoov = true; if (!hasMoof && !hasMdat) initEnd = offset + size; } // moov
        else if (type === 0x73696478 && hasMoov && !hasMoof && !hasMdat) { initEnd = offset + size; } // sidx
        else if (type === 0x6d6f6f66) hasMoof = true; // moof
        else if (type === 0x6d646174) hasMdat = true; // mdat
        offset += size;
      }
      if (hasFtyp || hasMoov || hasMoof || hasMdat) {
        return {
          container: 'mp4',
          hasInit: hasMoov,
          hasFtyp,
          initEnd: hasMoov ? initEnd : 0,
          hasMedia: hasMdat || hasMoof,
          partialMedia,
          // Only classify a completely parsed body. A prefix of a full
          // representation may contain no moov or no media yet.
          fragmentOnly: offset === bytes.length && (!hasMoov || !(hasMdat || hasMoof))
        };
      }
      return bytes.length >= 128 ? { container: 'unknown', hasInit: false, hasMedia: true } : null;
    } catch { return null; }
  }

  // Match the native verifier's bounded MP4 payload samples. Keep only
  // digests of accepted appends, not the media bytes or a new body cache.
  function rememberPayloadSamples(track, bytes) {
    if (track.payloadSamples.length >= 4 || !globalThis.crypto?.subtle) return;
    // SourceBuffer appends are byte partitions, not MP4 box boundaries.
    // Retain only a header and one sample, never a whole unfinished box.
    let state = track.payloadParser;
    if (state?.samples !== track.payloadSamples) {
      state = track.payloadParser = { samples:track.payloadSamples, header:new Uint8Array(16),
        used:0, needed:8, remaining:0, sample:null, sampled:0, stopped:false };
    }
    if (state.stopped) return;
    const hash = sample => {
      if (pendingDigests >= 24 || new Set(sample).size < 32
          || !sample.subarray(0,32).some((v,j)=>v!==sample[480+j])) return;
      const record = {digest:null};
      track.payloadSamples.push(record);
      pendingDigests++;
      try {
        globalThis.crypto.subtle.digest('SHA-256', sample).then(value => {
          record.digest = Array.from(new Uint8Array(value), b=>b.toString(16).padStart(2,'0')).join('');
        }, () => {}).finally(()=>{pendingDigests--;});
      } catch { pendingDigests--; }
    };
    let offset = 0, boxes = 0;
    while (offset < bytes.length && track.payloadSamples.length < 4) {
      if (state.remaining > 0) {
        const count = Math.min(state.remaining, bytes.length-offset);
        if (state.sample) {
          const take = Math.min(count,512-state.sampled);
          state.sample.set(bytes.subarray(offset,offset+take),state.sampled);
          state.sampled += take;
          if (state.sampled === 512) {
            hash(state.sample);
            state.sample = null;
          }
        }
        state.remaining -= count;
        offset += count;
        continue;
      }
      if (++boxes > 64) { state.stopped = true; break; }
      const count = Math.min(state.needed-state.used,bytes.length-offset);
      state.header.set(bytes.subarray(offset,offset+count),state.used);
      state.used += count;
      offset += count;
      if (state.used < state.needed) break;
      const view = new DataView(state.header.buffer);
      let size = view.getUint32(0);
      if (size === 1 && state.needed === 8) { state.needed = 16; continue; }
      if (size === 1) size = view.getUint32(8)*4294967296+view.getUint32(12);
      // A zero-size box extends to EOF. Its prefix can be sampled, but
      // never interpret any following bytes as another top-level box.
      if (size === 0 ? state.needed !== 8 : !Number.isSafeInteger(size) || size < state.needed) {
        state.stopped = true; break; }
      state.remaining = size === 0 ? Infinity : size-state.needed;
      state.sample = view.getUint32(4) === 0x6d646174 && state.remaining >= 512 ? new Uint8Array(512) : null;
      state.sampled = 0;
      state.used = 0;
      state.needed = 8;
    }
  }

  function distinctiveSample(bytes, start, end, kind) {
    if (end - start < 128) return null;
    const first = bytes.slice(start, start + 32), last = bytes.slice(end - 32, end);
    const middleAt = start + Math.floor((end - start - 32) / 2);
    const middle = bytes.slice(middleAt, middleAt + 32);
    return new Set(first).size >= 12 && new Set(last).size >= 12
      && first.some((value, j) => value !== last[j])
      ? {kind, length: end - start, first, middle, last} : null;
  }
  function equalSample(a, b) {
    if (a?.kind === 'mp4-multi' || b?.kind === 'mp4-multi')
      return a?.kind === b?.kind && a.samples.length === b.samples.length
        && a.samples.every((part,i) => equalSample(part,b.samples[i]));
    return !!a && !!b && a.kind === b.kind && a.length === b.length
      && a.first.every((value, i) => value === b.first[i])
      && a.middle.every((value, i) => value === b.middle[i])
      && a.last.every((value, i) => value === b.last[i]);
  }
  function mediaSample(input) {
    try {
      const bytes = ArrayBuffer.isView(input)
        ? new Uint8Array(input.buffer, input.byteOffset, input.byteLength)
        : input instanceof ArrayBuffer ? new Uint8Array(input) : null;
      if (!bytes || bytes.length < 136) return null;
      const view = new DataView(bytes.buffer, bytes.byteOffset, bytes.byteLength);
      // Whole copied WebM clusters and MPEG-TS packet sequences can provide
      // the same non-authoritative hint as a copied MP4 mdat. No decoder or
      // whole-body hash; require recognizable framing and distinctive samples.
      const signature = view.getUint32(0);
      if (signature === 0x1f43b675 || signature === 0x1a45dfa3)
        return distinctiveSample(bytes, 0, bytes.length, 'webm');
      if (bytes.length >= 188 * 4 && bytes.length % 188 === 0
          && [0,188,376,564,bytes.length-188].every(i => bytes[i] === 0x47 && (bytes[i+3] & 0x30) !== 0))
        return distinctiveSample(bytes, 0, bytes.length, 'ts');
      let offset = 0;
      const samples = [];
      for (let i = 0; i < 128 && offset + 8 <= bytes.length; i++) {
        let size = view.getUint32(offset), header = 8;
        const type = view.getUint32(offset + 4);
        if (size === 1) {
          if (offset + 16 > bytes.length || view.getUint32(offset + 8) !== 0) return null;
          size = view.getUint32(offset + 12); header = 16;
        } else if (size === 0) size = bytes.length - offset;
        if (size < header || size > bytes.length - offset) return null;
        if (type === 0x6d646174) {
          // Compare every complete distinctive payload in order. A shared
          // final mdat alone is never sufficient; cap observation work.
          const part = distinctiveSample(bytes, offset + header, offset + size, 'mp4');
          if (!part || samples.length >= 8) return null;
          samples.push(part);
        }
        offset += size;
      }
      return offset !== bytes.length || !samples.length ? null
        : samples.length === 1 ? samples[0] : {kind:'mp4-multi',samples};
    } catch { return null; }
  }
  function rememberBuffer(buffer, descriptor, view, observedAt = now()) {
    if (!descriptor || !(buffer instanceof ArrayBuffer || (typeof Blob === 'function' && buffer instanceof Blob))) return;
    const start = view?.byteOffset ?? 0;
    const end = start + (view?.byteLength ?? buffer.byteLength ?? buffer.size);
    const existing = bufferProvenance.get(buffer);
    if (existing?.address === descriptor.address && existing.start === start && existing.end === end && now() - existing.at <= TTL) return;
    const sample = buffer instanceof ArrayBuffer ? mediaSample(view || buffer) : null;
    const fragmentOnly = descriptor.fragmentOnly ?? (descriptor.completeResponse === true && !descriptor.slice
      && buffer instanceof ArrayBuffer && inspectMediaBytes(view || buffer)?.fragmentOnly === true);
    const record = { ...descriptor, at: observedAt, sample, start, end, fragmentOnly };
    computeDigestAsync(record);
    bufferProvenance.set(buffer, record);
    bufferRing.push({ ref: new WeakRef(buffer), record });
    while (bufferRing.length > MAX_BUFFERS) {
      const evicted = bufferRing.shift();
      const target = evicted?.ref.deref();
      if (target && bufferProvenance.get(target) === evicted.record) bufferProvenance.delete(target);
    }
  }

  // Propagate ArrayBuffer provenance across .slice() so players slicing ring buffers keep exact URL + byte offset!
  replace(ArrayBuffer.prototype, 'slice', original => function (begin, end) {
    const sliced = apply(original, this, [begin, end]);
    try {
      const parent = bufferProvenance.get(this);
      if (parent && now() - parent.at <= TTL) {
        // A copied view cannot restore exact evidence after mutation, nor
        // renew the observation lifetime of the original network response.
        if (parent.sample && !equalSample(parent.sample,
            mediaSample(new Uint8Array(this, parent.start, parent.end - parent.start)))) return sliced;
        const index = Math.trunc(Number(begin) || 0);
        const offset = index < 0 ? Math.max(0, this.byteLength + index) : Math.min(this.byteLength, index);
        if (offset < parent.start || offset + sliced.byteLength > parent.end) return sliced;
        const childSlice = parent.slice ? {
          ...parent.slice,
          start: parent.slice.start + offset - parent.start,
          end: parent.slice.start + offset - parent.start + Math.max(0, sliced.byteLength - 1)
        } : null;
        rememberBuffer(sliced, { ...parent, slice: childSlice }, undefined, parent.at);
      }
    } catch {}
    return sliced;
  });

  function hookNetwork() {
    // 1. Fetch hook (captures request Range headers + manifest URLs + response bodies)
    if (typeof globalThis.fetch === 'function') {
      replace(globalThis, 'fetch', original => function (input, init) {
        let reqRange = '';
        try {
          const h = init?.headers || (typeof Request === 'function' && input instanceof Request ? input.headers : null);
          if (h) {
            if (typeof h.get === 'function') reqRange = h.get('range') || h.get('Range') || '';
            else if (typeof h === 'object') reqRange = h.Range || h.range || '';
          }
        } catch {}
        const promise = apply(original, this, [input, init]);
        try {
          promise.then(response => {
            try {
              if (response && reqRange) streamProvenance.set(response, { reqRange });
            } catch {}
          }, () => {});
        } catch {}
        return promise;
      });
    }

    // 2. Response body readers
    if (typeof Response === 'function') {
      replace(Response.prototype,'json',original=>function(...args) {
        const promise=apply(original,this,args);
        try {
          const type=this.headers?.get('content-type');
          if (this.ok && postResponseSite(this.url,type))
            promise.then(value=>rememberPostResponse(this,this.url,type,value),()=>{}).catch(()=>{});
        } catch {}
        return promise;
      });
      replace(Response.prototype,'text',original=>function(...args) {
        const promise=apply(original,this,args);
        try {
          const type=this.headers?.get('content-type');
          if (this.ok && postResponseSite(this.url,type))
            promise.then(value=>rememberPostText(this,this.url,type,value),()=>{}).catch(()=>{});
        } catch {}
        return promise;
      });
      for (const method of ['arrayBuffer', 'blob', 'bytes']) {
        replace(Response.prototype, method, original => function (...args) {
          const promise = apply(original, this, args);
          try {
            const type=this.headers?.get('content-type');
            if (method!=='blob' && this.ok && postResponseSite(this.url,type)) {
              promise.then(value=>{
                const bytes=ArrayBuffer.isView(value)
                  ? new Uint8Array(value.buffer,value.byteOffset,value.byteLength)
                  : value instanceof ArrayBuffer ? new Uint8Array(value) : null;
                if(bytes && bytes.byteLength<=MAX_POST_JSON && typeof TextDecoder==='function')
                  rememberPostText(this,this.url,type,new TextDecoder('utf-8',{fatal:true}).decode(bytes));
              },()=>{}).catch(()=>{});
            }
            const meta = streamProvenance.get(this);
            const desc = describeNetworkSource(
              this.url,
              this.headers?.get('content-type'),
              this.headers?.get('content-range'),
              meta?.reqRange || '',
              this.headers?.get('content-length')
            );
            if (desc) {
              desc.completeResponse = this.status === 200 && !desc.slice;
              desc.httpRange = confirmedHttpRange(desc,this.status,this.headers?.get('content-encoding'));
              promise.then(buf => ArrayBuffer.isView(buf)
                ? rememberBuffer(buf.buffer, desc, buf) : rememberBuffer(buf, desc), () => {});
            }
          } catch {}
          return promise;
        });
      }
      if (typeof ReadableStream === 'function' && typeof ReadableStreamDefaultReader === 'function') {
        try {
          const bodyDesc = Object.getOwnPropertyDescriptor(Response.prototype, 'body');
          if (bodyDesc?.get && bodyDesc.configurable) {
            Object.defineProperty(Response.prototype, 'body', {
              ...bodyDesc,
              get() {
                const stream = apply(bodyDesc.get, this, []);
                try {
                  if (stream) {
                    const meta = streamProvenance.get(this);
                    const desc = describeNetworkSource(
                      this.url,
                      this.headers?.get('content-type'),
                      this.headers?.get('content-range'),
                      meta?.reqRange || '',
                      this.headers?.get('content-length')
                    );
                    if (desc) streamProvenance.set(stream, desc);
                  }
                } catch {}
                return stream;
              }
            });
          }
          replace(ReadableStream.prototype, 'getReader', original => function (...args) {
            const reader = apply(original, this, args);
            try {
              const desc = streamProvenance.get(this);
              if (reader && desc) {
                const id = ++nextReader;
                readerProvenance.set(reader, { id, desc, bytes: 0 });
                if (desc.declaredLength === null || desc.declaredLength <= MAX_READER_BYTES) {
                  if (readerAssemblies.size >= 8) readerAssemblies.delete(readerAssemblies.keys().next().value);
                  readerAssemblies.set(id, { bytes: 0, chunks: [] });
                }
              }
            } catch {}
            return reader;
          });
          for (const method of ['cancel', 'releaseLock']) {
            replace(ReadableStreamDefaultReader.prototype, method, original => function (...args) {
              readerAssemblies.delete(readerProvenance.get(this)?.id);
              return apply(original, this, args);
            });
          }
          replace(ReadableStreamDefaultReader.prototype, 'read', original => function (...args) {
            const promise = apply(original, this, args);
            try {
              const reader = readerProvenance.get(this);
              if (reader) {
                promise.then(chunk => {
                  const { desc, id } = reader;
                  const assembly = readerAssemblies.get(id);
                  if (chunk?.done) {
                    readerAssemblies.delete(id);
                    if (!assembly || assembly.chunks.length < 2) return;
                    const whole = new Uint8Array(assembly.bytes);
                    let offset = 0;
                    for (const bytes of assembly.chunks) { whole.set(bytes, offset); offset += bytes.byteLength; }
                    if (mediaSample(whole)) rememberBuffer(whole.buffer, desc, whole);
                    return;
                  }
                  const val = chunk?.value;
                  if (!ArrayBuffer.isView(val) || !val.byteLength) return;
                  const start = desc.slice && desc.slice.start + reader.bytes;
                  const slice = desc.slice && { ...desc.slice, start, end: start + val.byteLength - 1 };
                  rememberBuffer(val.buffer, { ...desc, slice }, val);
                  reader.bytes += val.byteLength;
                  if (!assembly) return;
                  if (assembly.bytes + val.byteLength > MAX_READER_BYTES || assembly.chunks.length >= 128) {
                    readerAssemblies.delete(id);
                    return;
                  }
                  assembly.chunks.push(new Uint8Array(val.buffer, val.byteOffset, val.byteLength).slice());
                  assembly.bytes += val.byteLength;
                }, () => readerAssemblies.delete(reader.id)).catch(() => readerAssemblies.delete(reader.id));
              }
            } catch {}
            return promise;
          });
        } catch {}
      }
    }

    // A fetched immutable Blob may be converted back to bytes by a player.
    // Carry its existing response provenance through that conversion, not
    // through a new Blob assembled from arbitrary page-owned data.
    if (typeof Blob === 'function') {
      for (const method of ['arrayBuffer', 'bytes']) {
        replace(Blob.prototype, method, original => function (...args) {
          const promise = apply(original, this, args);
          try {
            const parent = bufferProvenance.get(this);
            if (parent && now() - parent.at <= TTL) {
              promise.then(value => {
                if (now() - parent.at > TTL) return;
                if (ArrayBuffer.isView(value)) {
                  if (value.byteLength === parent.end - parent.start)
                    rememberBuffer(value.buffer, { ...parent, fragmentOnly: undefined }, value, parent.at);
                } else if (value instanceof ArrayBuffer && value.byteLength === parent.end - parent.start)
                  rememberBuffer(value, { ...parent, fragmentOnly: undefined }, undefined, parent.at);
              }, () => {}).catch(() => {});
            }
          } catch {}
          return promise;
        });
      }
      replace(Blob.prototype, 'slice', original => function (...args) {
        const child = apply(original, this, args);
        try {
          const parent = bufferProvenance.get(this);
          if (!parent || now() - parent.at > TTL || !child.size
              || parent.start !== 0 || parent.end !== this.size
              || args.slice(0, 2).some(value => value !== undefined && typeof value !== 'number')) return child;
          const index = Math.trunc(args[0] || 0);
          const start = index < 0 ? Math.max(0, this.size + index) : Math.min(this.size, index);
          if (start + child.size > this.size) return child;
          const slice = parent.slice ? { ...parent.slice, start: parent.slice.start + start,
            end: parent.slice.start + start + child.size - 1 } : null;
          rememberBuffer(child, { ...parent, slice, completeResponse: parent.completeResponse
            && start === 0 && child.size === this.size }, undefined, parent.at);
        } catch {}
        return child;
      });
    }

    // 3. XMLHttpRequest hook
    if (typeof XMLHttpRequest === 'function') {
      replace(XMLHttpRequest.prototype, 'open', original => function (method, url, ...rest) {
        const prior = requestMeta.get(this);
        let meta;
        try { meta = { method: String(method || 'GET'), url: String(url || ''), rangeHeader: '' }; }
        catch { return apply(original, this, [method, url, ...rest]); }
        requestMeta.set(this, meta);
        try { return apply(original, this, [method, url, ...rest]); }
        catch (error) {
          if (requestMeta.get(this) === meta) {
            if (prior) requestMeta.set(this, prior);
            else requestMeta.delete(this);
          }
          throw error;
        }
      });
      replace(XMLHttpRequest.prototype, 'send', original => function (...args) {
        const meta = requestMeta.get(this);
        const finished = () => {
          if (requestMeta.get(this) === meta && meta) meta.completedAt ??= now();
        };
        try { if (meta) this.addEventListener('loadend', finished, { once: true }); } catch {}
        try {
          const result = apply(original, this, args);
          if (this.readyState === 4) finished(); // synchronous XHR
          return result;
        } catch (error) {
          try { this.removeEventListener('loadend', finished); } catch {}
          throw error;
        }
      });
      replace(XMLHttpRequest.prototype, 'setRequestHeader', original => function (name, value) {
        try {
          if (String(name || '').toLowerCase() === 'range') {
            const meta = requestMeta.get(this);
            if (meta) meta.rangeHeader = String(value || '');
          }
        } catch {}
        return apply(original, this, [name, value]);
      });
      try {
        const textDesc = Object.getOwnPropertyDescriptor(XMLHttpRequest.prototype, 'responseText');
        if (textDesc?.get && textDesc.configurable) {
          Object.defineProperty(XMLHttpRequest.prototype,'responseText',{
            ...textDesc, get() {
              const value=apply(textDesc.get,this,[]);
              try { rememberXhrPost(this,value); } catch {}
              return value;
            }
          });
        }
        const respDesc = Object.getOwnPropertyDescriptor(XMLHttpRequest.prototype, 'response');
        if (respDesc?.get && respDesc.configurable) {
          Object.defineProperty(XMLHttpRequest.prototype, 'response', {
            ...respDesc,
            get() {
              const val = apply(respDesc.get, this, []);
              try {
                if (this.readyState === 4 && this.status >= 200 && this.status < 300) {
                  if (this.responseType === 'json' || !this.responseType || this.responseType === 'text')
                    rememberXhrPost(this,val);
                  if (this.responseType === 'arraybuffer' || this.responseType === 'blob') {
                    const meta = requestMeta.get(this);
                    // Reading the same completed XHR again is not new traffic.
                    // Never re-sample a page-mutated response or renew its TTL.
                    if (!meta || meta.observed || !val) return val;
                    meta.observed = true;
                    meta.completedAt ??= now();
                    if (now() - meta.completedAt > TTL) return val;
                    // Enumerate only CORS-visible headers, once per media body.
                    const headers = new Map(String(this.getAllResponseHeaders?.() || '').split(/\r?\n/).map(line => {
                      const at = line.indexOf(':');
                      return at > 0 ? [line.slice(0, at).trim().toLowerCase(), line.slice(at + 1).trim()] : ['', ''];
                    }));
                    const ct = headers.get('content-type') || '';
                    const desc = describeNetworkSource(
                      this.responseURL || meta?.url || '',
                      ct,
                      headers.get('content-range') || '',
                      meta?.rangeHeader || '',
                      headers.get('content-length')
                    );
                    if (desc) {
                      desc.completeResponse = this.status === 200 && !desc.slice;
                      desc.httpRange = confirmedHttpRange(desc,this.status,headers.get('content-encoding'));
                      rememberBuffer(val, desc, undefined, meta.completedAt);
                    }
                  }
                }
              } catch {}
              return val;
            }
          });
        }
      } catch {}
    }
  }

  function discardTrack(track, reason = null, cause = null) {
    const index = retainedMseOrder.indexOf(track);
    if (index >= 0) retainedMseOrder.splice(index, 1);
    track.revision++;
    const spill = track.spill;
    if (spill) {
      spill.dead = true;
      // Pending write buffers remain charged until the asynchronous write releases them.
      // Keep disk reservations until the underlying file is actually gone.
      spill.queue = spill.queue.then(async () => {
        try { await spill.writer?.abort(); } catch {}
        try {
          await spill.directory?.removeEntry(spill.name);
        } catch (error) {
          if (error?.name !== 'NotFoundError') return;
        }
        totalSpillBytes -= spill.length;
      }).catch(() => {});
      const cleanup = spill.queue;
      retiringSpills.add(cleanup);
      void cleanup.finally(() => retiringSpills.delete(cleanup));
      track.spill = null;
    }
    totalRetainedBytes -= track.memoryBytes - (spill?.pending || 0);
    track.memoryBytes = 0;
    track.initBytes = null;
    track.initEnd = 0;
    track.prefix = null;
    track.prefixLength = 0;
    track.tail = null;
    track.tailUsed = 0;
    track.initHasMedia = false;
    track.container = null;
    track.chunks = [];
    track.retainedBytes = 0;
    track.trimmedThrough = 0;
    track.evicted = true;
    track.retentionLoss = reason;
    track.retentionCause = cause;
    track.awaitingEmpty = false;
  }

  document.addEventListener('vesper-retention-policy', event => {
    if (typeof event.detail !== 'boolean' || retentionEnabled === event.detail) return;
    retentionEnabled = event.detail;
    if (!retentionEnabled) {
      for (const track of [...retainedMseOrder]) if (!track.evicted) discardTrack(track, null, 'policy-disabled');
      retainedMseOrder.length = 0;
    }
  });
  if (typeof Event === 'function') document.dispatchEvent?.(new Event('vesper-retention-policy-request'));

  function markPlayback(player, selected = false) {
    if (!(player instanceof HTMLMediaElement) || player.mediaKeys) return;
    if (!selected && (player.paused || player.ended || player.isConnected === false)) return;
    const state = mediaSourceState(player);
    if (!state) return;
    const mark = {player:new WeakRef(player), state:new WeakRef(state), at:now()};
    if (selected) selectedPlayback = mark;
    else activePlayback = mark;
  }

  function protectedState(mark, lifetime) {
    if (!mark || now()-mark.at > lifetime) return null;
    const player = mark.player.deref(), state = mark.state.deref();
    return player && player.isConnected !== false && state && mediaSourceState(player) === state ? state : null;
  }

  function priority(track, selected, playing) {
    const owner = track.ownerRef.deref();
    const group = owner && mediaSources.get(owner);
    if (!group || !track.bufferRef.deref()) return -1;
    return group === selected ? 2 : group === playing ? 1 : 0;
  }

  function evictFor(incoming, cause) {
    const selected = protectedState(selectedPlayback, 15000);
    const playing = protectedState(activePlayback, 8000);
    const incomingPriority = priority(incoming, selected, playing);
    let victim = null, lowest = Infinity;
    for (const candidate of retainedMseOrder) {
      if (candidate === incoming || candidate.evicted) continue;
      const rank = priority(candidate, selected, playing);
      // Do not sacrifice the current program for a preload or its own companion track.
      if (rank > incomingPriority || rank > 0 && rank === incomingPriority) continue;
      if (rank < lowest) { victim = candidate; lowest = rank; }
    }
    if (!victim) { discardTrack(incoming, 'playback-storage-limit', cause); return false; }
    discardTrack(victim, 'playback-storage-limit', cause);
    return true;
  }

  function retainTrack(track) {
    if (track.evicted) return false;
    const previous = retainedMseOrder.indexOf(track);
    if (previous >= 0) retainedMseOrder.splice(previous, 1);
    while (retainedMseOrder.length >= MAX_RETAINED_TRACKS)
      if (!evictFor(track, 'track-count')) return false;
    retainedMseOrder.push(track);
    return true;
  }

  function reserveMseBytes(track, count) {
    if (track.evicted || track.retainedBytes + count > (track.spill ? MAX_SPILL_BYTES : MAX_TRACK_BUFFER_BYTES)) {
      if (!track.evicted) discardTrack(track, 'playback-storage-limit', 'track-bytes');
      return false;
    }
    if (!retainTrack(track)) return false;
    while (totalRetainedBytes + count > MAX_TOTAL_MSE_BYTES)
      if (!evictFor(track, 'document-memory')) return false;
    totalRetainedBytes += count;
    track.retainedBytes += count;
    track.memoryBytes += count;
    return true;
  }

  function playbackScratch() {
    if (scratchDirectory) return scratchDirectory;
    const opening = navigator.storage.getDirectory().then(openScratch);
    scratchDirectory = opening;
    void opening.catch(() => { if (scratchDirectory === opening) scratchDirectory = undefined; });
    return opening;
  }

  function queueSpill(track, bytes) {
    const spill = track.spill;
    const length = bytes.byteLength;
    if (!spill || spill.dead || spill.pendingWrites >= 1024 || spillQuotaBlocked
        || totalSpillBytes + length > MAX_SPILL_BYTES) {
      discardTrack(track, 'playback-storage-limit', spillQuotaBlocked ? 'origin-quota'
        : totalSpillBytes + length > MAX_SPILL_BYTES ? 'disk-budget' : 'pending-writes');
      return false;
    }
    spill.pending += length;
    spill.pendingWrites++;
    spill.length += length;
    totalSpillBytes += length;
    spill.queue = spill.queue.then(async () => {
      try {
        if (spill.dead) return;
        if (!spill.directory) {
          spill.directory = (await playbackScratch()).dir;
          if (spill.dead) return;
          spill.handle = await spill.directory.getFileHandle(spill.name, {create:true});
        }
        if (!spill.writer) {
          spill.writer = await spill.handle.createWritable({keepExistingData:spill.written > 0});
          if (spill.written) await spill.writer.seek(spill.written);
        }
        spill.file = null;
        await spill.writer.write(bytes);
        spill.written += length;
        void refreshSpillQuota();
      } catch (error) {
        if (track.spill === spill) discardTrack(track, spillQuotaBlocked || error?.name === 'QuotaExceededError'
          ? 'playback-storage-limit' : 'playback-storage-unavailable',
          spillQuotaBlocked || error?.name === 'QuotaExceededError' ? 'origin-quota' : 'disk-write');
      } finally {
        spill.pending -= length;
        spill.pendingWrites--;
        totalRetainedBytes -= length;
        if (track.spill === spill) track.memoryBytes -= length;
      }
    });
    return true;
  }

  function beginSpill(track) {
    if (!spillAvailable || track.spill || track.evicted) return;
    if (spillQuotaBlocked) {
      // A low-quota result must expire even when it prevented every write.
      void refreshSpillQuota();
      return;
    }
    track.spill = {name:'track-' + (++spillSerial), queue:Promise.resolve(), length:0, written:0, pending:0, pendingWrites:0, dead:false};
    const chunks = track.chunks;
    track.chunks = [];
    track.tail = null;
    track.tailUsed = 0;
    for (const chunk of chunks) if (!queueSpill(track, chunk)) break;
  }

  async function readSpill(track, offset, count) {
    const spill = track.spill;
    if (!spill || spill.dead) throw new Error('Playback storage expired.');
    if (spill.reading || activeSpillReads >= MAX_SPILL_READS) throw new Error('Playback storage busy.');
    spill.reading = true;
    activeSpillReads++;
    let result;
    const read = spill.queue.then(async () => {
      if (spill.dead || spill.written !== spill.length) throw new Error('Playback storage incomplete.');
      if (spill.writer) {
        await spill.writer.close();
        spill.writer = null;
      }
      spill.file ||= await spill.handle.getFile();
      if (spill.file.size !== spill.length) throw new Error('Playback storage changed.');
      result = new Uint8Array(await spill.file.slice(offset, offset + count).arrayBuffer());
      if (result.byteLength !== count) throw new Error('Playback storage incomplete.');
    });
    spill.queue = read.catch(() => { if (track.spill === spill) discardTrack(track, 'playback-storage-unavailable'); });
    try {
      await read;
      return result;
    } finally {
      spill.reading = false;
      activeSpillReads--;
    }
  }

  globalThis.addEventListener?.('pagehide', event => {
    if (event.persisted) return;
    retentionEnabled = false;
    for (const track of [...retainedMseOrder]) if (!track.evicted) discardTrack(track);
    void Promise.all([...retiringSpills]).then(async () => {
      if (!scratchDirectory) return;
      const {root,dir} = await scratchDirectory;
      await root.removeEntry(dir.name, {recursive:true});
    }).catch(() => {}).finally(() => releaseScratch?.());
  });

  // Small streaming appends share a fixed-size page. The byte cap also
  // bounds the number of retained objects, even for one-byte appends.
  function appendRetained(track, bytes) {
    if (spillAvailable && track.retainedBytes + bytes.byteLength > SPILL_THRESHOLD) beginSpill(track);
    if (!reserveMseBytes(track, bytes.byteLength)) return;
    if (track.spill) {
      queueSpill(track, bytes.slice());
      return;
    }
    for (let offset = 0; offset < bytes.byteLength;) {
      if (!track.tail || track.tailUsed === RETAINED_CHUNK_BYTES) {
        track.tail = new Uint8Array(RETAINED_CHUNK_BYTES);
        track.tailUsed = 0;
        track.chunks.push(track.tail.subarray(0, 0));
      }
      const count = Math.min(bytes.byteLength - offset, RETAINED_CHUNK_BYTES - track.tailUsed);
      track.tail.set(bytes.subarray(offset, offset + count), track.tailUsed);
      track.tailUsed += count;
      offset += count;
      track.chunks[track.chunks.length - 1] = track.tail.subarray(0, track.tailUsed);
    }
  }

  function rememberInit(track, bytes, inspected) {
    track.initBytes = bytes;
    track.initEnd = inspected.container === 'mp4' ? inspected.initEnd : bytes.byteLength;
    track.initHasMedia = inspected.hasMedia;
    track.container = inspected.container;
    if (track.container === 'mp4') track.role = mp4Role(bytes.subarray(0, inspected.initEnd)) || inferRole(track.mimeType);
  }

  // MSE accepts arbitrary byte partitions, not just whole initialization
  // boxes. Collect the initial prefix once, with bounded geometric growth.
  function appendInitial(track, rawBytes, inspected) {
    if (inspected?.container === 'mp4' && inspected.hasInit && inspected.initEnd > MAX_INIT_BYTES) {
      discardTrack(track, null, 'init-prefix-limit');
      return;
    }
    if (!track.prefix && inspected?.hasInit && track.totalAppendedBytes === 0) {
      const split = spillAvailable && inspected.container === 'mp4' && rawBytes.byteLength > SPILL_THRESHOLD
        ? inspected.initEnd : rawBytes.byteLength;
      if (reserveMseBytes(track, split)) {
        rememberInit(track, rawBytes.subarray(0, split).slice(), inspected);
        if (split < rawBytes.byteLength) appendRetained(track, rawBytes.subarray(split));
      }
      return;
    }
    const remaining = MAX_INIT_BYTES - track.prefixLength;
    const count = Math.min(rawBytes.byteLength, remaining);
    if (count <= 0 || !reserveMseBytes(track, count)) {
      if (!track.evicted) discardTrack(track, null, 'init-prefix-limit');
      return;
    }
    const length = track.prefixLength + count;
    if (!track.prefix || track.prefix.length < length) {
      const next = new Uint8Array(Math.min(MAX_INIT_BYTES, Math.max(length, (track.prefix?.length || 128) * 2)));
      if (track.prefix) next.set(track.prefix.subarray(0, track.prefixLength));
      track.prefix = next;
    }
    track.prefix.set(rawBytes.subarray(0, count), track.prefixLength);
    track.prefixLength = length;
    const prefix = track.prefix.subarray(0, length);
    const info = inspectMediaBytes(prefix);
    if (info?.hasInit) {
      rememberInit(track, prefix, info);
      track.prefix = null;
      track.prefixLength = 0;
      if (count < rawBytes.byteLength) appendRetained(track, rawBytes.subarray(count));
    } else if (length === MAX_INIT_BYTES) discardTrack(track, null, 'init-prefix-limit');
  }

  function inferRole(mimeType) {
    const m = String(mimeType || '').toLowerCase();
    if (m.startsWith('audio/')) return 'audio';
    if (m.startsWith('video/')) {
      const codecs = /codecs\s*=\s*"?([^";]+)/i.exec(m)?.[1] || '';
      if (codecs.includes(',') && /(?:mp4a|opus|vorbis|ac-3|ec-3|flac)/i.test(codecs)) return 'muxed';
      return 'video';
    }
    return 'muxed';
  }

  function mp4Role(init) {
    const view = new DataView(init.buffer, init.byteOffset, init.byteLength);
    const parents = [0x6d6f6f76, 0x7472616b, 0x6d646961]; // moov, trak, mdia
    let video = false, audio = false, remaining = 128;
    function scan(start, end, depth) {
      for (let offset = start; offset < end;) {
        if (offset + 8 > end || remaining-- <= 0) return false;
        let size = view.getUint32(offset), header = 8;
        const type = view.getUint32(offset + 4);
        if (size === 1) {
          if (offset + 16 > end) return false;
          size = view.getUint32(offset + 8) * 4294967296 + view.getUint32(offset + 12);
          header = 16;
        } else if (size === 0) size = end - offset;
        if (size < header || size > end - offset) return false;
        const payload = offset + header;
        if (type === parents[depth] && !scan(payload, offset + size, depth + 1)) return false;
        if (depth === 3 && type === 0x68646c72 && size >= header + 12) { // hdlr
          const handler = view.getUint32(payload + 8);
          video ||= handler === 0x76696465; // vide
          audio ||= handler === 0x736f756e; // soun
        }
        offset += size;
      }
      return true;
    }
    if (!scan(0, view.byteLength, 0)) return null;
    if (video && audio) return 'muxed';
    if (video) return 'video';
    if (audio) return 'audio';
    return null;
  }

  function matchBySample(sample) {
    if (!sample) return null;
    let match = null;
    for (const { record } of bufferRing) {
      if (now() - record.at > TTL || !equalSample(sample, record.sample)) continue;
      if (match && match.address !== record.address) return null;
      match = record;
    }
    // A copied payload is only a ranking hint. Preserve the original
    // response digest separately from exact object provenance, including
    // when its digest completes after the append.
    return match && { path: match.path, at: match.at, address: 'sample:' + match.address,
      sampleOnly: true, sampleRecord: match };
  }

  if (typeof MediaSource === 'function' && typeof SourceBuffer === 'function') {
    replace(URL, 'createObjectURL', original => function (...args) {
      const url = apply(original, this, args);
      try {
        const obj = args[0];
        if (obj instanceof MediaSource) {
          let msState = mediaSources.get(obj);
          if (!msState) {
            msState = { tracks: new Set(), epoch: 0 };
            mediaSources.set(obj, msState);
          }
          objectUrls.set(url, { kind: 'mse', ref: new WeakRef(obj), msState, createdAt: now() });
          while (objectUrls.size > MAX_SOURCES) objectUrls.delete(objectUrls.keys().next().value);
        } else if (typeof Blob === 'function' && obj instanceof Blob) {
          const prov = bufferProvenance.get(obj);
          const paths = new Map();
          if (prov && now() - prov.at <= TTL) paths.set(prov.address, { evidence: prov, seen: prov.at });
          objectUrls.set(url, { kind: 'blob', ref: new WeakRef(obj), blobType: obj.type, blobSize: obj.size, paths, createdAt: now() });
          while (objectUrls.size > MAX_SOURCES) objectUrls.delete(objectUrls.keys().next().value);
        }
      } catch {}
      return url;
    });

    let trackCounter = 0;
    replace(MediaSource.prototype, 'addSourceBuffer', original => function (mimeType, ...rest) {
      const sb = apply(original, this, [mimeType, ...rest]);
      try {
        let msState = mediaSources.get(this);
        if (!msState) {
          msState = { tracks: new Set(), epoch: 0 };
          mediaSources.set(this, msState);
        }
        const track = {
          id: 'sb-' + (++trackCounter),
          revision: 0,
          mimeType: String(mimeType || ''),
          role: inferRole(mimeType),
          ownerRef: new WeakRef(this),
          bufferRef: new WeakRef(sb),
          paths: new Map(),
          payloadSamples: [],
          initBytes: null,
          initEnd: 0,
          prefix: null,
          prefixLength: 0,
          tail: null,
          tailUsed: 0,
          initHasMedia: false,
          chunks: [],
          retainedBytes: 0,
          memoryBytes: 0,
          spill: null,
          totalAppendedBytes: 0,
          evicted: false,
          timelineAdjusted: false
        };
        msState.tracks.add(track);
        sourceOwners.set(sb, track);
        for (const event of ['error', 'abort']) sb.addEventListener?.(event, () => {
          invalidateContinuity(track);
          track.paths.clear();
          track.payloadSamples = [];
          discardTrack(track, null, 'buffer-event');
        });
        // Admit only when bytes are retained, not for empty preload buffers.
      } catch {}
      return sb;
    });

    replace(SourceBuffer.prototype, 'remove', original => function (start, end, ...rest) {
      const track = sourceOwners.get(this);
      let removesAll = start === 0 && end === Infinity;
      let prefixTrim = false;
      if (track && Number.isFinite(start) && Number.isFinite(end)) {
        try {
          const ranges = this.buffered;
          const first = ranges.length ? ranges.start(0) : NaN;
          const last = ranges.length ? ranges.end(ranges.length - 1) : NaN;
          removesAll = start <= first && end >= last;
          const player = activePlayback?.player.deref();
          const owner = track.ownerRef.deref();
          // Only retain a contiguous prefix removed behind the playing cursor.
          // Full resets, seeks, middle cuts and edited timelines still invalidate.
          prefixTrim = retentionEnabled && !track.evicted && !!track.initBytes
            && !track.timelineAdjusted && track.container === 'mp4'
            && player && !player.paused && !player.ended && !player.seeking && !player.mediaKeys
            && protectedState(activePlayback, 8000) === mediaSources.get(owner)
            && ranges.length === 1 && first <= (track.trimmedThrough || 0) + 0.15
            && start >= 0 && start <= first && end > first
            && end < last && end <= player.currentTime - 0.15
            && activeBuffer(track) === this;
        } catch {}
      }
      const result = apply(original, this, [start, end, ...rest]);
      if (track) {
        if (prefixTrim && !removesAll) {
          track.trimmedThrough = Math.max(track.trimmedThrough || 0, end);
          track.revision++;
        } else {
          discardTrack(track, null, 'buffer-removed');
          track.awaitingEmpty = removesAll;
          if (track.awaitingEmpty) {
            invalidateContinuity(track);
            track.paths.clear();
            track.payloadSamples = [];
          }
        }
      }
      return result;
    });
    replace(SourceBuffer.prototype, 'changeType', original => function (mimeType, ...rest) {
      const result = apply(original, this, [mimeType, ...rest]);
      const track = sourceOwners.get(this);
      if (track) {
        invalidateContinuity(track);
        discardTrack(track, null, 'codec-changed');
        track.paths.clear();
        track.payloadSamples = [];
        track.awaitingEmpty = true;
        if (typeof mimeType === 'string') {
          track.mimeType = mimeType;
          track.role = inferRole(mimeType);
        }
      }
      return result;
    });
    replace(MediaSource.prototype, 'removeSourceBuffer', original => function (buffer) {
      const result = apply(original, this, [buffer]);
      const track = sourceOwners.get(buffer);
      if (track) {
        invalidateContinuity(track);
        discardTrack(track);
        mediaSources.get(this)?.tracks.delete(track);
        sourceOwners.delete(buffer);
      }
      return result;
    });

    replace(SourceBuffer.prototype, 'appendBuffer', original => function (data, ...rest) {
      const track = sourceOwners.get(this);
      let empty = false;
      // changeType can leave old frames buffered. Those frames cannot prove a new copy is complete.
      try { empty = Boolean(track && (track.awaitingEmpty || track.evicted) && this.buffered.length === 0); } catch {}
      const res = apply(original, this, [data, ...rest]);
      try {
        if (!track) return res;
        if (!retentionEnabled) {
          if (!track.evicted) discardTrack(track, null, 'policy-disabled');
          return res;
        }
        // Even an equal-length replacement invalidates an open export snapshot.
        track.revision++;
        const rawBytes = ArrayBuffer.isView(data)
          ? new Uint8Array(data.buffer, data.byteOffset, data.byteLength)
          : data instanceof ArrayBuffer ? new Uint8Array(data) : null;
        if (!rawBytes || rawBytes.byteLength === 0) return res;

        const backing = ArrayBuffer.isView(data) ? data.buffer : data;
        const sample = mediaSample(rawBytes);
        const exact = bufferProvenance.get(backing);
        const backingSample = exact?.sample && (exact.start === rawBytes.byteOffset && exact.end === rawBytes.byteOffset + rawBytes.byteLength
          ? sample : mediaSample(new Uint8Array(backing, exact.start, exact.end - exact.start)));
        const prov = exact && rawBytes.byteOffset >= exact.start && rawBytes.byteOffset + rawBytes.byteLength <= exact.end
          && (!exact.sample || equalSample(exact.sample, backingSample))
          ? exact : matchBySample(sample);
        const inspected = inspectMediaBytes(rawBytes);

        // A new initialization after retained bytes were discarded cannot
        // establish continuity with the previous program.
        // A first initialization arriving in pieces is not a replacement.
        const freshInit = empty && (inspected?.hasInit || inspected?.hasFtyp && !inspected.hasMedia);
        if ((inspected?.hasInit || freshInit) && track.evicted && track.totalAppendedBytes > 0 && !track.initBytes) {
          if (!empty && !track.awaitingEmpty) invalidateContinuity(track);
          track.paths.clear();
          track.payloadSamples = [];
        }

        if (freshInit) {
          track.awaitingEmpty = false;
          track.evicted = false;
          track.retentionLoss = null;
          track.retentionCause = null;
          track.timelineAdjusted = false;
          track.totalAppendedBytes = 0;
        }
        // Raw retained bytes cannot reproduce a SourceBuffer timeline that
        // applies sequence mode, offsets, or clipping. Keep attribution but
        // do not advertise an unedited reconstruction.
        if (this.mode !== 'segments' || this.timestampOffset !== 0
            || this.appendWindowStart !== 0 || this.appendWindowEnd !== Infinity) {
          track.timelineAdjusted = true;
          // Raw bytes cannot reproduce an edited timeline. Release them now, not on eviction.
          if (!track.evicted) discardTrack(track, null, 'timeline-edited');
        }
        if (!track.evicted && !track.initBytes) {
          appendInitial(track, rawBytes, inspected);
        } else if (!track.evicted && track.initBytes) {
          if (inspected?.hasInit) {
            // Skip an identical MP4 initialization prefix, not a new initialization.
            // Keep subsequent media bytes exactly as for separate appends.
            const samePrefix = (inspected.hasMedia || inspected.partialMedia)
              && inspected.container === 'mp4' && track.container === 'mp4'
              && inspected.initEnd === track.initEnd && track.initEnd <= rawBytes.byteLength
              && track.initBytes.subarray(0, track.initEnd).every((byte, index) => byte === rawBytes[index]);
            const repeated = samePrefix || !inspected.hasMedia && track.initEnd === rawBytes.byteLength
              && track.initBytes.subarray(0, track.initEnd).every((byte, index) => byte === rawBytes[index]);
            if (samePrefix) appendRetained(track, rawBytes.subarray(track.initEnd));
            if (!repeated) {
              invalidateContinuity(track);
              track.paths.clear();
              track.payloadSamples = [];
              discardTrack(track, null, 'init-replaced');
            }
          }
          else appendRetained(track, rawBytes);
        }
        if (!track.awaitingEmpty && (inspected?.container === 'mp4' || track.container === 'mp4'
            || /^(?:video|audio)\/mp4(?:\s*;|$)/i.test(track.mimeType)))
          rememberPayloadSamples(track, rawBytes);
        track.totalAppendedBytes += rawBytes.byteLength;

        if (prov && now() - prov.at <= TTL) {
          const seenAt = now();
          const item={evidence:prov,seen:seenAt};
          item.rangeKey=appendRangeWitness(prov,exact,rawBytes,inspected,item);
          const key=item.rangeKey || prov.address;
          track.paths.delete(key);
          track.paths.set(key,item);
          while (track.paths.size > MAX_URLS_PER_TRACK) track.paths.delete(track.paths.keys().next().value);
        }
      } catch {}
      return res;
    });
  }

  // A connected host can attach a root without a document child-list change.
  if (typeof Element === 'function' && Element.prototype.attachShadow) {
    replace(Element.prototype, 'attachShadow', original => function (init) {
      const root = apply(original, this, [init]);
      // Custom-element constructors must return with no added attributes.
      // Defer the discovery marker until the constructor stack has unwound;
      // mutating the host synchronously breaks React/custom-element creation.
      queueMicrotask(() => { try { this.setAttribute('data-vesper-shadow-host', ''); } catch {} });
      return root;
    });
  }

  hookNetwork();

  function encodeBase64(bytes) {
    if (typeof bytes.toBase64 === 'function') return bytes.toBase64();
    let binary = '';
    for (let offset = 0; offset < bytes.length; offset += 8192)
      binary += String.fromCharCode(...bytes.subarray(offset, offset + 8192));
    return btoa(binary);
  }

  // Universal player identity inspection.
  document.addEventListener('vesper-youtube-identity-request', event => {
    const video = event.composedPath?.()[0] || event.target;
    if (video?.tagName !== 'VIDEO') return;
    video.removeAttribute('data-vesper-youtube-video-id');
    video.removeAttribute('data-vesper-player-manifest');
    if (video.readyState < 1) return;
    try {
      const ytPlayer = video.closest?.('.html5-video-player');
      if (ytPlayer && typeof ytPlayer.getVideoData === 'function' && ytPlayer.contains(video)) {
        const id = ytPlayer.getVideoData()?.video_id;
        if (/^[A-Za-z0-9_-]{11}$/.test(id || '')) video.setAttribute('data-vesper-youtube-video-id', id);
      }
      // Attached-library declarations are hints, not observations of worker
      // SourceBuffers. Read data properties only (never run arbitrary getters),
      // and abstain if the active element exposes conflicting source URLs.
      const own = (obj, key) => obj && typeof obj === 'object'
        ? Object.getOwnPropertyDescriptor(obj, key)?.value : undefined;
      const candidates = new Set();
      const consider = (value, type, manifestField = false) => {
        const parsed = typeof value === 'string' ? parseHttpUrl(value) : null;
        if (!parsed) return;
        const mime = typeof type === 'string' ? type.split(';')[0].trim().toLowerCase() : '';
        if (manifestField || /\.(?:m3u8|mpd)(?:[?#]|$)/i.test(parsed.href)
            || /(?:mpegurl|dash\+xml)/i.test(mime)
            || /^(?:audio|video)\//.test(mime)
            || /\.(?:mp4|m4a|webm|mp3|ogg|opus|flac)(?:[?#]|$)/i.test(parsed.href))
          candidates.add(parsed.href);
      };
      for (const key of Object.getOwnPropertyNames(video).slice(0, 40)) {
        try {
          const val = own(video, key);
          if (!val || typeof val !== 'object') continue;
          consider(own(val, 'manifestUri_'), '', true);
          consider(own(val, 'manifestUrl'), '', true);
          // A generic url property alone is meaningful only for a manifest.
          const url = own(val, 'url');
          if (typeof url === 'string' && /\.(?:m3u8|mpd)(?:[?#]|$)/i.test(url)) consider(url);
          const current = own(val, 'currentSource');
          consider(own(current, 'src'), own(current, 'type') || own(current, 'mimeType'));
          consider(own(val, 'src_'), own(val, 'type_') || own(val, 'mimeType'));
        } catch { /* one unavailable property must not hide other declarations */ }
      }
      if (candidates.size === 1) video.setAttribute('data-vesper-player-manifest', candidates.values().next().value);
    } catch {}
  }, true);

  function coversPlayback(buffered, duration, tolerance = 0.15, retainedPrefix = 0) {
    return buffered?.length === 1 && buffered.start(0) <= retainedPrefix + 0.15
      && buffered.end(0) >= duration - tolerance && buffered.end(0) <= duration + tolerance;
  }

  function activeBuffer(track) {
    const buffer = track.bufferRef.deref();
    const active = track.ownerRef.deref()?.activeSourceBuffers;
    return buffer && active && Array.prototype.includes.call(active, buffer) ? buffer : null;
  }

  function completeTrack(player, track) {
    const buffer = activeBuffer(track), owner = track.ownerRef.deref();
    const finiteOpen = owner?.readyState === 'open' && Number.isFinite(owner.duration)
      && Math.abs(owner.duration - player.duration) <= 0.05
      && !Array.from(owner.activeSourceBuffers || []).some(item => item.updating);
    const prefix = track.trimmedThrough || 0;
    const playerPrefix = Math.max(0, ...[...(mediaSources.get(owner)?.tracks || [])]
      .filter(activeBuffer).map(t => t.trimmedThrough || 0));
    return track.initBytes && !track.evicted && !track.timelineAdjusted
      && (owner?.readyState === 'ended' || finiteOpen)
      && (track.initHasMedia || track.chunks.length > 0 || track.spill?.length > 0)
      && (!track.spill || !track.spill.dead && track.spill.pending === 0) && buffer && !buffer.updating
      && Number.isFinite(player.duration) && player.duration > 0
      && coversPlayback(player.buffered, player.duration, 0.15, playerPrefix)
      // AAC audio tails end up to one priming/frame group short of the video.
      && coversPlayback(buffer.buffered, player.duration, track.role === 'audio' ? 0.35 : 0.15, prefix);
  }

  function currentObjectRecord(player) {
    if (player.srcObject) { playerRecords.delete(player); return null; }
    const url = player.currentSrc || player.src;
    const record = objectUrls.get(url);
    if (record?.ref.deref()) {
      playerRecords.set(player, { url, record });
      return record;
    }
    const previous = playerRecords.get(player);
    if (previous?.url === url && previous.record.ref.deref()) return previous.record;
    playerRecords.delete(player);
    return null;
  }

  // Pin an attached element across unrelated object URL creation in feeds.
  // Never carry its record forward after a source change.
  for (const type of ['loadstart', 'loadedmetadata', 'playing', 'emptied']) {
    document.addEventListener(type, event => {
      const player = event.composedPath?.()[0] || event.target;
      if (!(player instanceof HTMLMediaElement)) return;
      if (type === 'emptied') playerRecords.delete(player);
      else if (player.currentSrc) currentObjectRecord(player);
      if (type === 'playing') markPlayback(player);
    }, true);
  }

  function mediaSourceState(player) {
    // srcObject overrides the URL, even when an old src remains on the element.
    const source = player.srcObject;
    if (source) return typeof source === 'object' ? mediaSources.get(source) : null;
    const record = currentObjectRecord(player);
    return record?.kind === 'mse' ? record.msState : null;
  }

  document.addEventListener('vesper-retention-focus', event => {
    markPlayback(event.composedPath?.()[0] || event.target, true);
  }, true);
  document.addEventListener('timeupdate', event => {
    const player = event.composedPath?.()[0] || event.target;
    if (activePlayback?.player.deref() === player && now()-activePlayback.at < 1000) return;
    markPlayback(player);
  }, true);

  // A cheap, on-demand snapshot: do not serialize paths, tracks or retained bytes.
  // Missing state (including opaque worker handles) is not a continuity witness.
  document.addEventListener('vesper-media-epoch-request', event => {
    const player = event.composedPath?.()[0] || event.target;
    if (!(player instanceof HTMLMediaElement) || player.mediaKeys) return;
    const state = mediaSourceState(player);
    if (state) player.setAttribute('data-vesper-media-epoch', String(state.epoch || 0));
  }, true);

  // Rich provenance inspection for isolated content script
  document.addEventListener('vesper-media-provenance-request', event => {
    const player = event.composedPath?.()[0] || event.target;
    if (!(player instanceof HTMLMediaElement)) return;
    try {
      const record = currentObjectRecord(player);
      const msState = mediaSourceState(player);
      if ((!record?.ref.deref() && !msState) || player.mediaKeys) return;
      const at = now();
      // Only active buffers can witness this player's current sources. Keep
      // each track's evidence independent across replacement and codec changes.
      const observed = new Map();
      const collect = entries => {
        for (const item of entries) {
          if (at - item.seen > TTL || at - item.evidence.at > TTL) continue;
          const key=item.rangeKey || item.evidence.address;
          const previous = observed.get(key);
          if (!previous || previous.seen <= item.seen) observed.set(key, item);
        }
      };
      if (msState) {
        for (const track of msState.tracks) if (activeBuffer(track)) collect(track.paths.values());
      } else if (record?.paths) collect(record.paths.values());
      const paths = [...observed.values()]
        .sort((a, b) => a.seen - b.seen)
        .slice(-24)
        .map(({ evidence, seen, rangeFingerprint }) => ({
          path: evidence.path,
          seen,
          ...(evidence.canonicalUrl ? { canonicalUrl: evidence.canonicalUrl } : {}),
          ...(evidence.fragmentOnly ? { fragmentOnly: true } : {}),
          ...(evidence.slice?.mode==='http-range'||evidence.slice?.mode==='request-range'?{rangeObserved:true}:{}),
          ...(rangeFingerprint?{rangeFingerprint}:{}),
          ...(evidence.fingerprint ? { fingerprint: evidence.fingerprint } : {}),
          ...(evidence.sampleOnly && evidence.sampleRecord?.fingerprint
            ? { sampleFingerprint: evidence.sampleRecord.fingerprint } : {})
        }));

      const tracks = [];
      if (msState) {
        for (const track of msState.tracks) {
          if (!activeBuffer(track)) continue;
          const bufferedComplete = Boolean(completeTrack(player, track));
          tracks.push({
            id: track.id,
            revision: track.revision,
            role: track.role,
            mimeType: track.container ? (track.role === 'audio' ? 'audio/' : 'video/') + track.container : track.mimeType,
            hasInit: Boolean(track.initBytes),
            initLength: track.initBytes?.byteLength || 0,
            retainedBytes: track.retainedBytes,
            ...(track.spill ? {diskBacked:true} : {}),
            totalAppendedBytes: track.totalAppendedBytes,
            bufferedComplete,
            ...(track.retentionLoss ? {retentionLoss:track.retentionLoss} : {}),
            ...(track.retentionCause ? {retentionCause:track.retentionCause} : {}),
            payloadFingerprints: [...new Set(track.payloadSamples.map(sample=>sample.digest).filter(Boolean))],
            timelineAdjusted: track.timelineAdjusted,
            ...(track.trimmedThrough > 0 ? {trimmed:true} : {}),
            ended: track.ownerRef.deref()?.readyState === 'ended',
            ...(bufferedComplete && Number.isFinite(player.duration) ? {durationMs:Math.round(player.duration*1000)} : {})
          });
        }
      }

      player.setAttribute('data-vesper-media-provenance', JSON.stringify({
        kind: record?.kind || 'mse',
        paths,
        tracks
      }));
    } catch {}
  }, true);

  // Export buffered MSE track chunks on demand (chunked by index so DOM attribute stays < 768 KiB)
  document.addEventListener('vesper-mse-export-request', event => {
    if (!retentionEnabled) return;
    const player = event.composedPath?.()[0] || event.target;
    if (!(player instanceof HTMLMediaElement) || player.mediaKeys) return;
    try {
      const reqText = player.getAttribute('data-vesper-mse-export-query');
      player.removeAttribute('data-vesper-mse-export-query');
      if (!reqText) return;
      const req = JSON.parse(reqText);
      const msState = mediaSourceState(player);
      if (!msState) return;
      const active = [...msState.tracks].filter(activeBuffer);
      const open = active.some(t => t.ownerRef.deref()?.readyState !== 'ended' || t.trimmedThrough > 0);
      if ((open || req.durationMs !== undefined) && (!Number.isSafeInteger(req.durationMs)
          || Math.round(player.duration*1000) !== req.durationMs)) return;
      if (!Array.isArray(req.tracks) || req.tracks.length !== active.length || active.length < 1 || active.length > 2
          || new Set(req.tracks.map(t => t?.id)).size !== active.length
          || !active.every(t => req.tracks.some(expected => expected?.id === t.id
            && expected.revision === t.revision && expected.length === t.retainedBytes) && completeTrack(player, t))) return;
      if (req.validateOnly === true) {
        player.setAttribute('data-vesper-mse-export-chunk', JSON.stringify({ valid: true }));
        return;
      }
      const track = active.find(t => t.id === req.trackId);
      if (!track) return;

      const SLICE = 384 * 1024;
      const spill = track.spill;
      const partCount = 1 + (spill ? Math.ceil(spill.length / SLICE) : track.chunks.length);
      const index = req.partIndex;
      if (!Number.isSafeInteger(index) || index < 0 || index >= partCount) {
        player.setAttribute('data-vesper-mse-export-chunk', JSON.stringify({ done: true, totalParts: partCount }));
        return;
      }
      if (spill && index > 0) {
        if (req.subOffset !== 0 || typeof req.requestId !== 'string' || req.requestId.length > 80) return;
        // MAIN-world events are untrusted. Do not enqueue arbitrary reads or
        // overwrite an outstanding reply marker for a busy track.
        if (spill.reading || activeSpillReads >= MAX_SPILL_READS) return;
        const attr = 'data-vesper-mse-export-chunk';
        const marker = JSON.stringify({pending:true,requestId:req.requestId});
        player.setAttribute(attr, marker);
        const offset = (index - 1) * SLICE;
        const revision = track.revision;
        void readSpill(track, offset, Math.min(SLICE, spill.length - offset)).then(bytes => {
          if (player.getAttribute(attr) !== marker) return;
          if (player.mediaKeys || mediaSourceState(player) !== msState || track.revision !== revision
              || track.spill !== spill
              || !active.every(t => req.tracks.some(e => e.id === t.id && e.revision === t.revision && e.length === t.retainedBytes)
                && completeTrack(player,t))) throw new Error('Playback changed.');
          player.setAttribute(attr,JSON.stringify({requestId:req.requestId,done:false,chunk:encodeBase64(bytes),
            byteLength:bytes.byteLength,nextPartIndex:index+1,nextSubOffset:0,finishedAfterThis:index+1>=partCount}));
        }).catch(() => {
          if (player.getAttribute(attr) === marker) player.setAttribute(attr,JSON.stringify({requestId:req.requestId,error:true}));
        });
        return;
      }
      const bytes = index === 0 ? track.initBytes : track.chunks[index - 1];
      // Slice large single appends into <= 384 KiB pieces
      const subOffset = req.subOffset;
      if (!Number.isSafeInteger(subOffset) || subOffset < 0 || subOffset >= bytes.byteLength) return;
      const slice = bytes.subarray(subOffset, Math.min(bytes.byteLength, subOffset + SLICE));
      const nextSubOffset = subOffset + slice.byteLength < bytes.byteLength ? subOffset + slice.byteLength : 0;
      const nextPartIndex = nextSubOffset === 0 ? index + 1 : index;
      player.setAttribute('data-vesper-mse-export-chunk', JSON.stringify({
        done: false,
        chunk: encodeBase64(slice),
        byteLength: slice.byteLength,
        nextPartIndex,
        nextSubOffset,
        finishedAfterThis: nextPartIndex >= partCount
      }));
    } catch {}
  }, true);
})();
