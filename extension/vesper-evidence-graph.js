// Program identity and evidence association. A bounded, typed graph of what the browser actually
// observed: documents, frames, players, source generations, requests, manifests, representations,
// tracks, declared configuration and user interaction. It answers association questions with
// explicit provenance and never treats a shared host, filename, resolution, codec, model score
// or temporal proximity alone as proof that two resources are the same program.
'use strict';
globalThis.VesperEvidenceGraph = (() => {
  const SCHEMA = 'vesper.evidence/1';
  const NODE_TYPES = new Set(['document', 'frame', 'player', 'generation', 'request', 'manifest',
    'representation', 'track', 'config', 'control', 'interaction', 'execution-context', 'byte-artifact', 'acquisition']);
  // Format verification is evidence of recoverability, not of program identity.
  const RELATIONS = Object.freeze({
    contains: 'structural', hosts: 'structural', generation: 'structural', 'runs-in': 'structural',
    plays: 'strong', fingerprint: 'strong', 'selected-by-user': 'strong',
    'requested-during': 'medium', 'segment-of': 'medium', 'representation-of': 'medium', 'track-of': 'medium',
    declares: 'weak', 'controls': 'weak', hypothesizes: 'weak', 'url-witness': 'medium',
    'candidate-for': 'weak', 'format-checked': 'medium', 'contradicts': 'negative'
  });
  const LIMITS = Object.freeze({ nodes: 384, edges: 768, keyLength: 4608, lifetimeMs: 60 * 60_000 });
  // Signed-URL expiry parameters distilled from the resolver adapters and common CDN conventions
  // (see tools/intelligence/adapter-knowledge.json). Values are interpreted, never trusted for identity.
  const EXPIRY_PARAMS = Object.freeze(['expire', 'expires', 'exp', 'e', 'x-amz-expires', 'deadline', 'validto', 'hdnts', 'hdnea', 'policy']);

  function parseHttp(value) {
    if (typeof value !== 'string' || value.length > 4096 || /[\r\n\0]/.test(value)) return null;
    try {
      const url = new URL(value);
      if (!/^https?:$/.test(url.protocol) || url.username || url.password) return null;
      url.hash = '';
      return url;
    } catch { return null; }
  }

  // Milliseconds since epoch from a signed URL, or null. Akamai-style tokens embed exp= inside a value.
  function expiresAt(value, now = Date.now()) {
    const url = parseHttp(value);
    if (!url) return null;
    for (const [rawName, rawValue] of url.searchParams) {
      const name = rawName.toLowerCase();
      if (!EXPIRY_PARAMS.includes(name)) continue;
      const embedded = /(?:^|[~&])exp=(\d{9,11})/.exec(rawValue);
      const digits = embedded ? embedded[1] : /^\d{9,11}$/.test(rawValue) ? rawValue : null;
      if (digits) return Number(digits) * 1000;
      if (name === 'x-amz-expires' && /^\d{1,7}$/.test(rawValue)) {
        const date = url.searchParams.get('X-Amz-Date') || url.searchParams.get('x-amz-date');
        const parsed = date && /^(\d{4})(\d{2})(\d{2})T(\d{2})(\d{2})(\d{2})Z$/.exec(date);
        if (parsed) return Date.UTC(+parsed[1], parsed[2] - 1, +parsed[3], +parsed[4], +parsed[5], +parsed[6]) + Number(rawValue) * 1000;
      }
    }
    return null;
  }

  function directoryOf(url) {
    const parsed = parseHttp(url);
    if (!parsed) return null;
    return parsed.origin + parsed.pathname.slice(0, parsed.pathname.lastIndexOf('/') + 1);
  }

  // Shared projection for live probe ordering, verified picker ranking and independent offline observations.
  // Unknown facts remain null; a reference label never supplies model inputs.
  function sourceFeatures(id, row, facts = {}) {
    const strong = row.exact === true || row.witnessed === true;
    return { id, exactPlayerUrl: row.exact === true, playerBound: strong,
      currentGeneration: facts.stale === true ? false : strong ? true : null,
      manifestParent: facts.manifestParent === true ? true : null,
      resourceWitness: row.witnessed === true, wholeFile: facts.wholeFile ?? null,
      declared: facts.declared === true, durationAgreement: facts.durationAgreement ?? null,
      adContext: facts.adContext === true, hypothesized: !strong,
      stale: facts.stale === true, fragmentOnly: row.recoverability === 'partial-only' };
  }

  function create({ now = Date.now, limits = {} } = {}) {
    const maxNodes = Math.min(Number.isSafeInteger(limits.nodes) && limits.nodes > 0 ? limits.nodes : LIMITS.nodes, LIMITS.nodes);
    const maxEdges = Math.min(Number.isSafeInteger(limits.edges) && limits.edges > 0 ? limits.edges : LIMITS.edges, LIMITS.edges);
    const nodes = new Map();
    const edges = new Map();
    let evicted = 0;

    const id = (type, key) => type + ':' + key;
    const scopedKey = (...parts) => JSON.stringify(parts);
    const playerId = (scope, key) => id('player', scopedKey(scope, key));
    const generationId = (scope, key, generation) => id('generation', scopedKey(scope, key, generation));
    const validScope = scope => typeof scope === 'string' && scope.length > 0 && scope.length <= 256;
    const validPlayer = key => typeof key === 'string' && key.length > 0 && key.length <= 128;
    const addSource = (scope, url, kind, attrs = {}) => {
      const type = kind === 'hls' || kind === 'dash' ? 'manifest' : 'request';
      return add(type, scopedKey(scope, url), { ...attrs, scope, url, kind });
    };
    function touch(nodeId) {
      const node = nodes.get(nodeId);
      if (!node) return;
      nodes.delete(nodeId); nodes.set(nodeId, node);
    }
    function removeNode(nodeId) {
      nodes.delete(nodeId);
      for (const [edgeId, edge] of edges) if (edge.from === nodeId || edge.to === nodeId) edges.delete(edgeId);
    }
    function expire() {
      const cutoff = now() - LIMITS.lifetimeMs;
      for (const [nodeId, node] of nodes) if (node.at < cutoff) removeNode(nodeId);
    }

    function add(type, key, attrs = {}) {
      if (!NODE_TYPES.has(type) || typeof key !== 'string' || !key || key.length > LIMITS.keyLength) return null;
      const nodeId = id(type, key);
      const existing = nodes.get(nodeId);
      const clean = {};
      for (const [name, value] of Object.entries(attrs || {}).slice(0, 16)) {
        if (typeof value === 'string') clean[name] = value.slice(0, name === 'url' ? 4096 : 512);
        else if (typeof value === 'number' && Number.isFinite(value)) clean[name] = value;
        else if (typeof value === 'boolean' || value === null) clean[name] = value;
      }
      if (existing) { Object.assign(existing.attrs, clean); existing.at = now(); touch(nodeId); return nodeId; }
      nodes.set(nodeId, { id: nodeId, type, key, attrs: clean, at: now() });
      while (nodes.size > maxNodes) { removeNode(nodes.keys().next().value); evicted++; }
      return nodeId;
    }

    function link(from, to, relation, attrs = {}) {
      const left = nodes.get(from), right = nodes.get(to);
      if (!left || !right || !Object.hasOwn(RELATIONS, relation)) return false;
      if (left.attrs.scope && right.attrs.scope && left.attrs.scope !== right.attrs.scope) return false;
      const edgeId = JSON.stringify([from, relation, to]);
      const at = Number.isFinite(attrs.at) ? attrs.at : now();
      edges.delete(edgeId);
      edges.set(edgeId, { from, to, relation, strength: RELATIONS[relation], at });
      while (edges.size > maxEdges) { edges.delete(edges.keys().next().value); evicted++; }
      return true;
    }

    const out = (nodeId, relation) => [...edges.values()].filter(edge => edge.from === nodeId && (!relation || edge.relation === relation));
    const into = (nodeId, relation) => [...edges.values()].filter(edge => edge.to === nodeId && (!relation || edge.relation === relation));

    // A player's source generation changes whenever its program may have changed. Evidence bound to an
    // older generation remains in the graph for diagnostics but is reported as stale.
    function observePlayer({ scope, playerKey, generation, sourceUrl = '', duration = null, interacted = false, at = now() }) {
      if (!validScope(scope) || !validPlayer(playerKey) || !Number.isSafeInteger(generation) || generation < 1 || !Number.isFinite(at)) return null;
      expire();
      const previous = nodes.get(playerId(scope, playerKey));
      if (previous && generation < previous.attrs.current) return null;
      const priorGen = nodes.get(generationId(scope, playerKey, generation));
      const doc = add('document', scope, { scope });
      const player = add('player', scopedKey(scope, playerKey), { scope, current: generation });
      const gen = add('generation', scopedKey(scope, playerKey, generation), { scope, generation, startedAt: priorGen?.attrs.startedAt ?? at,
        duration: Number.isFinite(duration) || duration === Infinity ? (duration === Infinity ? -1 : duration) : null });
      if (![doc, player, gen].every(key => nodes.has(key))) return null;
      link(doc, player, 'contains', { at });
      link(player, gen, 'generation', { at });
      nodes.get(player).attrs.current = generation;
      const source = parseHttp(sourceUrl);
      if (source) {
        const prior = out(gen, 'plays').map(edge => nodes.get(edge.to)?.attrs.url);
        if (prior.some(url => url !== source.href)) nodes.get(gen).attrs.conflictingSource = true;
        link(gen, addSource(scope, source.href, /\.m3u8$/i.test(source.pathname) ? 'hls' : /\.mpd$/i.test(source.pathname) ? 'dash' : 'direct'), 'plays', { at });
      }
      if (interacted) link(gen, add('interaction', gen + ':user', { scope, at }), 'selected-by-user', { at });
      return gen;
    }

    function observeRequest({ scope, url, kind = 'unknown', playerKey = null, generation = null, at = now(),
      etag = null, length = null, rangeTotal = null }) {
      const parsed = parseHttp(url);
      if (!parsed || !validScope(scope) || !Number.isFinite(at)) return null;
      const nodeId = addSource(scope, parsed.href, kind, { etag: typeof etag === 'string' ? etag : null,
        length: Number.isSafeInteger(length) ? length : null, rangeTotal: Number.isSafeInteger(rangeTotal) ? rangeTotal : null,
        expiresAt: expiresAt(parsed.href) });
      const player = validPlayer(playerKey) ? nodes.get(playerId(scope, playerKey)) : null;
      const gen = player?.attrs.current === generation ? nodes.get(generationId(scope, playerKey, generation)) : null;
      if (gen && at >= gen.attrs.startedAt) link(gen.id, nodeId, 'requested-during', { at });
      // Shared directories are not manifest membership. Only independently checked membership
      // can produce a segment-of relation through the explicit graph link API.
      return nodeId;
    }

    function observeDeclared({ scope, url, playerKey = null, generation = null }) {
      const parsed = parseHttp(url);
      if (!parsed || !validScope(scope)) return null;
      const config = add('config', scopedKey(scope, 'declared'), { scope });
      const kind = /\.m3u8$/i.test(parsed.pathname) ? 'hls' : /\.mpd$/i.test(parsed.pathname) ? 'dash' : 'unknown';
      const nodeId = addSource(scope, parsed.href, kind);
      link(config, nodeId, playerKey ? 'declares' : 'hypothesizes');
      const player = validPlayer(playerKey) ? nodes.get(playerId(scope, playerKey)) : null;
      const gen = player?.attrs.current === generation ? generationId(scope, playerKey, generation) : null;
      if (gen && nodes.has(gen)) link(gen, nodeId, 'declares');
      return nodeId;
    }

    function observeFingerprint({ scope, playerKey, generation, url }) {
      const player = validScope(scope) && validPlayer(playerKey) ? nodes.get(playerId(scope, playerKey)) : null;
      const gen = generationId(scope, playerKey, generation);
      const parsed = parseHttp(url);
      if (player?.attrs.current !== generation || !nodes.has(gen) || !parsed) return false;
      const kind = /\.m3u8$/i.test(parsed.pathname) ? 'hls' : /\.mpd$/i.test(parsed.pathname) ? 'dash' : 'unknown';
      const existing = [...nodes.values()].find(node => node.attrs.scope === scope && node.attrs.url === parsed.href);
      return link(gen, existing?.id || addSource(scope, parsed.href, kind), 'fingerprint');
    }

    // Candidate sources for one player generation, each with source-association features and provenance.
    function associate({ scope, playerKey, adSources = [] }) {
      expire();
      const player = nodes.get(playerId(scope, playerKey));
      if (!player) return { generation: null, candidates: [] };
      const current = player.attrs.current;
      const gens = out(player.id, 'generation').map(edge => nodes.get(edge.to)).filter(Boolean);
      const currentGen = gens.find(node => node.attrs.generation === current);
      const byUrl = new Map();
      const ads = new Set(adSources);
      for (const gen of gens) {
        const isCurrent = gen === currentGen;
        for (const edge of out(gen.id)) {
          const target = nodes.get(edge.to);
          if (!target || !['request', 'manifest'].includes(target.type)) continue;
          if (target.attrs.scope !== scope || !target.attrs.url) continue;
          const url = target.attrs.url;
          const entry = byUrl.get(url) || { url, kind: target.attrs.kind || target.type,
            current: new Set(), old: new Set(), expiresAt: target.attrs.expiresAt ?? expiresAt(url), manifestId: target.type === 'manifest' ? target.id : null };
          (isCurrent ? entry.current : entry.old).add(edge.relation);
          byUrl.set(url, entry);
        }
      }
      const candidates = [...byUrl.values()].map((entry, index) => {
        const currentOnly = entry.current.size > 0;
        const relations = currentOnly ? entry.current : entry.old;
        const segmentsUnder = entry.manifestId ? into(entry.manifestId, 'segment-of').some(edge =>
          edge.at >= (currentGen?.attrs.startedAt ?? Infinity)) : null;
        const strong = !currentGen?.attrs.conflictingSource && (relations.has('plays') || relations.has('fingerprint'));
        return {
          id: 'source-' + index, url: entry.url, kind: entry.kind, expiresAt: entry.expiresAt,
          provenance: strong ? 'observed' : relations.has('requested-during') ? 'associated' : 'declared',
          exactPlayerUrl: strong && relations.has('plays'),
          playerBound: strong || relations.has('requested-during'),
          currentGeneration: currentOnly,
          manifestParent: segmentsUnder,
          resourceWitness: strong && relations.has('fingerprint'),
          wholeFile: entry.kind === 'fragment' ? false : null,
          declared: relations.has('declares'),
          durationAgreement: null,
          adContext: ads.has(entry.url),
          hypothesized: !strong && !relations.has('requested-during'),
          stale: !currentOnly,
          fragmentOnly: entry.kind === 'fragment'
        };
      });
      return { generation: current, candidates };
    }

    function forget(scopePrefix) {
      for (const [nodeId, node] of nodes)
        if (node.attrs.scope === scopePrefix) removeNode(nodeId);
    }

    // Build acquisition hypotheses from already admitted evidence. This graph
    // is per picker, not a persistent store of URLs or media bytes. A URL
    // witness is explicitly not a byte hash or proof of a complete artifact.
    function assessPicker({ scope, playerKey, generation, sourceUrl = '', worker = false, candidates = [] }) {
      if (!Array.isArray(candidates) || candidates.length > 32) return { verdict: 'abstain', rows: [] };
      const gen = observePlayer({ scope, playerKey, generation, sourceUrl: worker ? '' : sourceUrl });
      if (!gen) return { verdict: 'abstain', rows: [] };
      const execution = add('execution-context', scopedKey(scope, playerKey, generation), {
        scope, kind: worker ? 'worker-handle-opaque' : 'window', attributable: !worker
      });
      link(gen, execution, 'runs-in');
      const rows = [];
      for (const [index, item] of candidates.entries()) {
        const url = parseHttp(item?.url);
        if (!url) continue;
        const resource = addSource(scope, url.href, item.kind || 'unknown');
        const recoverability = item.kind === 'fragment' || item.fragmentOnly === true ? 'partial-only'
          : item.verified === true ? 'checked-formats' : 'unknown';
        const expiry = expiresAt(url.href);
        const contradicted = item.compatible !== true || item.conflictingValidator === true
          || expiry !== null && expiry <= now()
          || nodes.get(gen)?.attrs.conflictingSource === true;
        const acquisition = add('acquisition', scopedKey(scope, playerKey, generation, index), {
          scope, index, recoverability, compatible: !contradicted
        });
        if (!link(gen, acquisition, 'candidate-for') || !link(acquisition, resource, 'representation-of')) continue;
        if (item.verified === true) link(resource, acquisition, 'format-checked');
        if (contradicted || recoverability === 'partial-only') link(gen, acquisition, 'contradicts');
        if (item.witnessed === true && !worker) {
          const artifact = add('byte-artifact', scopedKey(scope, playerKey, generation, index), {
            scope, kind: 'resource-url-witness', complete: false
          });
          link(gen, artifact, 'url-witness');
          link(artifact, resource, 'url-witness');
        }
        const exact = !contradicted && !worker && item.direct === true && out(gen, 'plays').some(edge =>
          nodes.get(edge.to)?.attrs.url === url.href);
        const witnessed = !contradicted && !worker && item.witnessed === true;
        const compatible = !contradicted && recoverability !== 'partial-only';
        const row = { index, exact, witnessed, recoverability,
          identity: exact ? 'current-url' : witnessed ? 'resource-witness' : worker ? 'opaque-context' : 'unconfirmed',
          verified: item.verified === true, compatible,
          verdict: !compatible ? 'reject' : item.verified !== true ? 'verify'
            : exact ? 'exact' : 'confirm' };
        rows.push({ ...row, features: sourceFeatures('source-' + index, row, item) });
      }
      // Eviction, malformed input or a lost generation cannot silently turn
      // an incomplete set of hypotheses into a unique automatic choice.
      if (evicted || rows.length !== candidates.length || !nodes.has(gen) || !nodes.has(execution))
        return { verdict: 'abstain', rows: [] };
      const exact = rows.filter(row => row.verdict === 'exact');
      return { verdict: exact.length === 1 ? 'exact' : rows.some(row => row.verdict === 'confirm' || row.verdict === 'exact')
        ? 'confirm' : 'abstain', selected: exact.length === 1 ? exact[0].index : null, rows };
    }

    // A retained playback artifact is a reconstruction, not an original HTTP
    // representation. Admission requires a complete unedited active track set.
    function assessRetained({scope,playerKey,generation,worker=false,tracks=[],protectedMedia=false,live=false,durationMs=null}) {
      const gen=observePlayer({scope,playerKey,generation});
      if(!gen||worker||protectedMedia||live||!Array.isArray(tracks)||tracks.length<1||tracks.length>2)
        return {verdict:'abstain'};
      const ids=new Set(), containers=new Set(), roles=new Set();
      let size=0;
      for(const track of tracks){
        const match=/^(audio|video)\/(mp4|webm)(?:;|$)/i.exec(track?.mimeType||'');
        if (match && track.timelineAdjusted === true) return {verdict:'abstain',reason:'playback-edited-timeline'};
        if (match && track.bufferedComplete === false
            && ['playback-storage-limit', 'playback-storage-unavailable'].includes(track.retentionLoss))
          return {verdict:'abstain',reason:track.retentionLoss};
        if (match && track.hasInit === false) return {verdict:'abstain',reason:'playback-start-missing'};
        if (match && track.bufferedComplete === false) return {verdict:'abstain',reason:'playback-incomplete'};
        if(!match||typeof track.id!=='string'||track.id.length>100||ids.has(track.id)
          || !Number.isSafeInteger(track.revision)||track.revision<0
          || !['audio','video','muxed'].includes(track.role)||track.bufferedComplete!==true
          || ((track.ended!==true || track.trimmed===true) && !((track.ended===true || track.ended===false)
            && Number.isSafeInteger(durationMs) && durationMs>0 && durationMs<=604800000 && track.durationMs===durationMs))
          ||track.timelineAdjusted!==false||track.hasInit!==true
          || !Number.isSafeInteger(track.retainedBytes)||track.retainedBytes<=0||track.retainedBytes>(track.diskBacked===true?16*1024*1024*1024:24*1024*1024)
          || !Number.isSafeInteger(track.initLength)||track.initLength<=0||track.initLength>track.retainedBytes
          || !Number.isSafeInteger(track.totalAppendedBytes)||track.totalAppendedBytes<track.retainedBytes)
          return {verdict:'abstain'};
        if((match[1].toLowerCase()==='audio') !== (track.role==='audio'))return {verdict:'abstain'};
        ids.add(track.id);containers.add(match[2].toLowerCase());roles.add(track.role);size+=track.retainedBytes;
        const node=add('track',scopedKey(scope,playerKey,generation,track.id),{scope,role:track.role});
        const artifact=add('byte-artifact',scopedKey(scope,playerKey,generation,track.id,'retained'),
          {scope,kind:'retained-playback',complete:true,bytes:track.retainedBytes});
        if(!link(gen,node,'track-of')||!link(node,artifact,'representation-of'))return {verdict:'abstain'};
      }
      if(size>16*1024*1024*1024||containers.size!==1||tracks.length===2&&(!roles.has('audio')||!roles.has('video')))return {verdict:'abstain'};
      const acquisition=add('acquisition',scopedKey(scope,playerKey,generation,'retained'),{
        scope,recoverability:'reconstructable-playback',originalBytes:false,bytes:size
      });
      if(!link(gen,acquisition,'candidate-for')||evicted)return {verdict:'abstain'};
      const mime=tracks.find(t=>t.role!=='audio')?.mimeType||tracks[0].mimeType;
      return {verdict:'reconstructable-playback',sizeBytes:size,mime,
        container:containers.has('webm')?'WebM':tracks.length===1&&roles.has('audio')?'M4A':'MP4'};
    }

    return Object.freeze({ add, link, observePlayer, observeRequest, observeDeclared, observeFingerprint, associate, forget, assessPicker, assessRetained,
      snapshot: () => ({ schema: SCHEMA, nodes: nodes.size, edges: edges.size, evicted }) });
  }

  // Whether saved bytes may continue from a replacement source. Requires matching strong validators;
  // a model, URL similarity or shared metadata never qualifies. 'verify' means the engine must
  // independently confirm identity (its existing refresh checks) before appending anything.
  function interchangeable(saved, replacement) {
    const reasons = [];
    if (!saved || !replacement) return { verdict: 'incompatible', reasons: ['missing-identity'] };
    if (saved.programId && replacement.programId && saved.programId !== replacement.programId) reasons.push('program-differs');
    if (saved.formatId && replacement.formatId && saved.formatId !== replacement.formatId) reasons.push('format-differs');
    if (Number.isSafeInteger(saved.length) && Number.isSafeInteger(replacement.length) && saved.length !== replacement.length) reasons.push('length-differs');
    const strongTag = tag => typeof tag === 'string' && /^"[\x21\x23-\x7e\x80-\xff]*"$/.test(tag);
    if (strongTag(saved.etag) && strongTag(replacement.etag) && saved.etag !== replacement.etag) reasons.push('validator-differs');
    if (reasons.length) return { verdict: 'incompatible', reasons };
    const savedUrl = parseHttp(saved.url), replacementUrl = parseHttp(replacement.url);
    const exact = !!savedUrl && savedUrl.href === replacementUrl?.href
      && strongTag(saved.etag) && saved.etag === replacement.etag
      && Number.isSafeInteger(saved.length) && saved.length > 0 && saved.length === replacement.length;
    return exact ? { verdict: 'exact', reasons: ['same-resource-strong-validator-and-length'] }
      : { verdict: 'verify', reasons: ['identity-not-proven'] };
  }

  return Object.freeze({ SCHEMA, LIMITS, RELATIONS, EXPIRY_PARAMS, create, expiresAt, interchangeable, directoryOf });
})();
