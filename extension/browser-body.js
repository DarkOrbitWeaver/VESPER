// Universal Chrome-authenticated byte transport into VESPER's native engine & lossless remuxer.
// Supports:
//   1. Finite & streaming browser objects (blob:, data:, redirect-safe HTTP/HTTPS streams, ranged slices)
//   2. Service worker fetch of an observed complete media file
//   3. Direct MAIN-world MSE SourceBuffer track export when URLs use one-shot tokens.
'use strict';
globalThis.VesperBrowserBody = (() => {
  const PROTOCOL = 2;
  const CHUNK = 512 * 1024;
  const WINDOW = 4;
  const MAX_BYTES = 16 * 1024 * 1024 * 1024;
  const PORT = 'vesper-browser-body-v2';
  const pendingReceipts = new Map();
  const MAX_PENDING_RECEIPTS = 32;

  const EXTENSIONS = Object.freeze({
    'video/mp4': 'mp4', 'video/webm': 'webm', 'video/quicktime': 'mov',
    'video/x-matroska': 'mkv', 'video/mp2t': 'ts', 'audio/mp4': 'm4a', 'audio/m4a': 'm4a', 'audio/x-m4a': 'm4a',
    'audio/mpeg': 'mp3', 'audio/webm': 'webm', 'audio/ogg': 'ogg', 'video/ogg': 'ogv',
    'audio/wav': 'wav', 'audio/x-wav': 'wav', 'audio/flac': 'flac', 'audio/aac': 'aac', 'audio/opus': 'opus'
  });

  const GENERATED_EXTENSIONS = Object.freeze({
    'application/zip': 'zip', 'application/x-zip-compressed': 'zip', 'application/x-7z-compressed': '7z',
    'application/pdf': 'pdf', 'application/json': 'json', 'text/csv': 'csv', 'text/markdown': 'md',
    'text/plain': 'txt', 'text/vtt': 'vtt', 'application/x-subrip': 'srt',
    'image/png': 'png', 'image/jpeg': 'jpg', 'image/webp': 'webp', 'image/svg+xml': 'svg', 'image/avif': 'avif',
    'application/gzip': 'gz', 'application/epub+zip': 'epub',
    'application/vnd.openxmlformats-officedocument.spreadsheetml.sheet': 'xlsx',
    'application/vnd.openxmlformats-officedocument.wordprocessingml.document': 'docx',
    'application/vnd.openxmlformats-officedocument.presentationml.presentation': 'pptx'
  });

  function safeName(value) {
    return String(value || '').replace(/[<>:"/\\|?*\u0000-\u001f\u007f\u202a-\u202e\u2066-\u2069]/g, '_')
      .trim().replace(/[. ]+$/g, '').slice(0, 180).replace(/[. ]+$/g, '');
  }

  function localBlob(url, origin) {
    try {
      const value = new URL(url);
      return value.protocol === 'blob:' && value.origin === origin
        && /^https?:\/\//.test(origin) && url.length <= 4096;
    } catch { return false; }
  }

  function dataUrl(url) {
    return typeof url === 'string' && /^data:[a-z0-9!#$&^_.+-]+\/[a-z0-9!#$&^_.+-]+(?:;[^,]*)?,/i.test(url)
      && url.length <= 64 * 1024 * 1024;
  }

  function generatedLink(links, url, origin) {
    if (!localBlob(url, origin) && !dataUrl(url)) return null;
    const names = new Set();
    for (const link of links) {
      if (!link.isConnected || !link.hasAttribute('download') || link.href !== url) continue;
      names.add(safeName(link.getAttribute('download')));
      if (names.size > 1) return null;
    }
    return names.size === 1 ? { url, fileName: [...names][0] } : null;
  }

  function restrictedGeneratedMime(mime) {
    return /(?:javascript|executable|x-msdownload|x-msi|x-sh|x-bat)/i.test(mime);
  }

  function generatedFileRejection(proposal, origin) {
    const { url, fileName, size, mime } = proposal || {};
    if (!localBlob(url, origin) && !dataUrl(url)) return 'generated-url';
    if (size !== undefined && (!Number.isSafeInteger(size) || size < 0 || size > MAX_BYTES)) return 'generated-size';
    if (typeof fileName !== 'string' || !fileName || safeName(fileName) !== fileName || fileName.length > 180)
      return 'generated-name';
    if (typeof mime !== 'string') return 'generated-mime';
    if (restrictedGeneratedMime(mime)) return 'generated-script-policy';
    return null;
  }

  function automaticGeneratedFile(proposal, origin) {
    if (generatedFileRejection(proposal, origin)) return null;
    const { url, fileName, size } = proposal;
    return { url, fileName, expectedLength: Number.isSafeInteger(size) && size >= 0 ? size : null, automatic: true };
  }

  function eligibleHttpMedia(url) {
    try {
      const value = new URL(url);
      return value.protocol === 'https:' && !value.username && !value.password
        && !value.hash && url.length <= 4096
        && !/\.(?:m3u8|mpd|m4s|cmfv|cmfa|ts|aac)(?:\?|$)/i.test(value.href)
        && ![...value.searchParams.keys()].some(key => /^(?:range|sq|segment|chunk|frag|bytestart|byteend)$/i.test(key));
    } catch { return false; }
  }

  function sameOriginMedia(url, origin) {
    return eligibleHttpMedia(url) && new URL(url).origin === origin;
  }

  function validMediaProof(proof, url, origin) {
    return proof?.url === url && eligibleHttpMedia(url)
      && (sameOriginMedia(url, origin) && [undefined, 'same-origin', 'omit'].includes(proof.credentials) || proof.corsOrigin === origin
        && ['omit', 'include'].includes(proof.credentials))
      && typeof proof.etag === 'string' && /^"[^"\x00-\x20\x7f]{1,254}"$/.test(proof.etag)
      && Object.hasOwn(EXTENSIONS, proof.mime)
      && Number.isSafeInteger(proof.length) && proof.length > 0 && proof.length <= MAX_BYTES;
  }

  // A picker approves one observed representation. Re-probing may renew its
  // evidence, but cannot silently replace the approved delivery or credentials.
  function sameMediaProof(expected, current) {
    return !!expected && !!current && typeof expected.url === 'string'
      && ['url','etag','length','minimumLength','mime','credentials','corsOrigin','workerFetch','controlledRedirect','redirectReceipt']
        .every(key => (expected[key] ?? null) === (current[key] ?? null));
  }

  function makeMediaFileName(title, extension) {
    const stem = String(title || 'Video').replace(/[<>:"/\\|?*\u0000-\u001f]/g, ' ')
      .replace(/\s+/g, ' ').replace(/[. ]+$/g, '').trim().slice(0, 140) || 'Video';
    return stem + '.' + extension;
  }

  function fileFacts(response, title, generated = null, verifiedPart = null, allowUnknownLength = false, localMime = null) {
    const mime = localMime || (response.headers.get('content-type') || '').split(';')[0].trim().toLowerCase();
    const lengthText = response.headers.get('content-length');
    const length = lengthText === null && allowUnknownLength ? null
      : /^\d+$/.test(lengthText || '') ? Number(lengthText) : NaN;
    const encoding = response.headers.get('content-encoding');
    if ((!verifiedPart && response.status !== 200 || verifiedPart && response.status !== 206) || !response.body || response.type === 'opaque'
        || response.redirected || encoding && encoding.toLowerCase() !== 'identity'
        || (!verifiedPart && response.headers.has('content-range')) || (!generated && !Object.hasOwn(EXTENSIONS, mime))
        || length !== null && (!Number.isSafeInteger(length) || length < 0 || length === 0 && !generated || length > MAX_BYTES))
      throw new Error('This browser object is not a complete, finite file.');
    if (generated) {
      // A MAIN-world proposal is advisory; enforce the automatic policy
      // again on the actual finite response before any native connection.
      if (generated.automatic && restrictedGeneratedMime(mime))
        throw new Error('This generated file must continue in Chrome.');
      const name = safeName(generated.fileName);
      const extension = Object.hasOwn(EXTENSIONS, mime) ? EXTENSIONS[mime]
        : Object.hasOwn(GENERATED_EXTENSIONS, mime) ? GENERATED_EXTENSIONS[mime] : 'bin';
      return { length, fileName: name || 'download.' + extension };
    }
    const extension = EXTENSIONS[mime];
    const stem = String(title || 'Video').replace(/[<>:"/\\|?*\u0000-\u001f]/g, ' ')
      .replace(/\s+/g, ' ').replace(/[. ]+$/g, '').trim().slice(0, 140) || 'Video';
    return { length: verifiedPart ? verifiedPart.total : length, fileName: stem + '.' + extension };
  }

  // Only the exact resource, with a strong observed validator and a known total,
  // can be continued after a server caps a browser response to a byte range.
  function verifiedHttpPart(response, proof, start) {
    const mime = (response.headers.get('content-type') || '').split(';')[0].trim().toLowerCase();
    const length = response.headers.get('content-length');
    const encoding = response.headers.get('content-encoding');
    if (response.redirected || response.type === 'opaque' || !response.body
        || response.url && response.url !== proof.url
        || response.headers.get('etag') !== proof.etag || mime !== proof.mime
        || encoding && encoding.toLowerCase() !== 'identity')
      throw new Error('The media representation changed. No copy was accepted.');
    if (response.status === 200 && start === 0 && !response.headers.has('content-range')
        && /^\d+$/.test(length || '') && Number(length) === proof.length)
      return null;
    const range = /^bytes (\d+)-(\d+)\/(\d+)$/.exec(response.headers.get('content-range') || '');
    if (response.status !== 206 || !range || !/^\d+$/.test(length || ''))
      throw new Error('The browser did not return a verifiable media range.');
    const [first, last, total] = range.slice(1).map(Number);
    if (![first,last,total].every(Number.isSafeInteger) || first !== start || last < first
        || total !== proof.length || last >= total || Number(length) !== last - first + 1)
      throw new Error('The browser returned an inconsistent media range.');
    return { end: last + 1, total };
  }

  // A MediaSource object URL has the same syntax as a file Blob, but cannot
  // be fetched as a finite file. Only offer a format after inspecting the
  // local object's response metadata; never consume or buffer the body here.
  const unspecifiedMime = mime => !mime || mime === 'application/octet-stream' || mime === 'binary/octet-stream';
  const responseMime = response => (response.headers.get('content-type') || '').split(';')[0].trim().toLowerCase();
  function localMediaMime(bytes, kind, total) {
    if (!['audio','video'].includes(kind)) return null;
    const text=(start,end)=>String.fromCharCode(...bytes.subarray(start,end));
    if(bytes.length>=16 && text(4,8)==='ftyp'){
      const size=bytes[0]*0x1000000+bytes[1]*0x10000+bytes[2]*256+bytes[3];
      if(size<16 || size>total || !/^(?:isom|iso[2-9]|mp4[12]|avc1|dash|M4[AV] |qt  )$/.test(text(8,12)))return null;
      return text(8,12)==='qt  ' ? 'video/quicktime' : kind+'/mp4';
    }
    if(bytes.length>=8 && bytes[0]===0x1a&&bytes[1]===0x45&&bytes[2]===0xdf&&bytes[3]===0xa3)
      for(let i=4;i+6<bytes.length;i++)
        if(bytes[i]===0x42&&bytes[i+1]===0x82&&bytes[i+2]===0x84&&text(i+3,i+7)==='webm')return kind+'/webm';
    return null;
  }

  async function inspectLocalMedia(url, origin, fetcher = globalThis.fetch, playbackKind = null) {
    if (!localBlob(url, origin)) return null;
    const controller = new AbortController();
    const timer = setTimeout(() => controller.abort(), 3000);
    let response;
    try {
      response = await fetcher(url, { signal: controller.signal, credentials: 'same-origin', redirect: 'error' });
      if (response.url && response.url !== url) return null;
      let mime=responseMime(response),sniffed=false;
      if(unspecifiedMime(mime)&&['audio','video'].includes(playbackKind)){
        // Blob URLs are immutable browser-local objects. Inspect a tiny range
        // only when the selected, loaded player already proves it is media.
        const length=Number(response.headers.get('content-length'));
        if(response.status!==200||!response.body||response.redirected||response.type==='opaque'
            ||response.headers.has('content-range')||response.headers.get('content-encoding')
            ||!Number.isSafeInteger(length)||length<16||length>MAX_BYTES)return null;
        await response.body.cancel().catch(()=>{});
        const end=Math.min(127,length-1);
        response=await fetcher(url,{signal:controller.signal,credentials:'same-origin',redirect:'error',
          headers:{Range:'bytes=0-'+end}});
        if(response.status!==206||!response.body||response.redirected||response.type==='opaque'
            ||response.url&&response.url!==url||response.headers.get('content-range')!=='bytes 0-'+end+'/'+length
            ||Number(response.headers.get('content-length'))!==end+1||!unspecifiedMime(responseMime(response))
            ||response.headers.get('content-encoding'))return null;
        const bytes=new Uint8Array(await response.arrayBuffer());
        mime=bytes.length===end+1?localMediaMime(bytes,playbackKind,length):null;
        if(!mime)return null;
        return {url,mime,sizeBytes:length,container:EXTENSIONS[mime].toUpperCase(),sniffed:true};
      }
      const facts=fileFacts(response,'Media');
      return {url,mime,sizeBytes:facts.length,container:EXTENSIONS[mime].toUpperCase(),sniffed};
    } catch { return null; }
    finally {
      clearTimeout(timer);
      if (response?.body) void response.body.cancel().catch(() => {});
    }
  }

  function encode(bytes) {
    if (typeof bytes.toBase64 === 'function') return bytes.toBase64();
    let binary = '';
    for (let offset = 0; offset < bytes.length; offset += 8192)
      binary += String.fromCharCode(...bytes.subarray(offset, offset + 8192));
    return btoa(binary);
  }

  function decodeBase64(text) {
    if (typeof Uint8Array.fromBase64 === 'function') return Uint8Array.fromBase64(text);
    const bin = atob(text);
    const out = new Uint8Array(bin.length);
    for (let i = 0; i < bin.length; i++) out[i] = bin.charCodeAt(i);
    return out;
  }

  const hex = buffer => Array.from(new Uint8Array(buffer), value => value.toString(16).padStart(2, '0')).join('');

  function openChannel(connect, signal, onProgress = () => {}, onFinalizing = () => {}) {
    const port = connect({ name: PORT });
    const pending = [];
    let closed = false, sequence = 0;
    const fail = message => {
      if (closed) return;
      closed = true;
      for (const call of pending.splice(0)) {
        clearTimeout(call.timer);
        call.reject(new Error(message));
      }
      signal?.removeEventListener('abort', onAbort);
      try { port.disconnect(); } catch {}
    };
    const onAbort = () => fail('Browser copy cancelled.');
    signal?.addEventListener('abort', onAbort, { once: true });
    port.onDisconnect.addListener(() => {
      void globalThis.chrome?.runtime?.lastError;
      fail('VESPER browser copy connection closed.');
    });
    port.onMessage.addListener(reply => {
      const call = pending[0];
      if (!call || reply?.sequence !== call.sequence) {
        fail('Unexpected browser copy response.');
        return;
      }
      clearTimeout(call.timer);
      if (reply.finalizing) {
        call.timer = setTimeout(() => fail('VESPER browser copy timed out.'), 620_000);
        onFinalizing(reply.transferId, reply.received);
        return;
      }
      if (reply.progress) {
        call.timer = setTimeout(() => fail('VESPER browser copy timed out.'), 120_000);
        onProgress(reply.received, reply.total);
        return;
      }
      pending.shift();
      if (reply.ok) call.resolve(reply.data || {});
      else {
        const error = new Error(reply.message || 'VESPER could not accept the browser stream.');
        error.code = reply.code;
        error.status = reply.status;
        call.reject(error);
        fail(reply.message || 'VESPER could not accept the browser stream.');
      }
    });
    return {
      send(message) {
        if (closed || signal?.aborted || pending.length >= WINDOW)
          return Promise.reject(new Error('Browser copy connection unavailable.'));
        return new Promise((resolve, reject) => {
          const id = ++sequence;
          const timer = setTimeout(() => fail('VESPER browser copy timed out.'), message.operation === 'finish' ? 620_000 : 120_000);
          pending.push({ sequence: id, timer, resolve, reject });
          try { port.postMessage({ ...message, sequence: id }); }
          catch { fail('VESPER browser copy connection failed.'); }
        });
      },
      close: () => fail('Browser copy closed.')
    };
  }

  async function resolveReceipt(queryReceipt, receipt) {
    try {
      const reply = await queryReceipt(receipt.transferId);
      if (reply?.ok && reply.data?.accepted && typeof reply.data.jobId === 'string'
          && reply.data.offset === receipt.length)
        return reply.data;
    } catch {}
    return null;
  }

  function uncertainFinish() {
    const error = new Error('VESPER could not confirm the final browser stream. Check the desktop queue before retrying.');
    error.code = 'uncertain-finish';
    return error;
  }

  function requireNativeBegin(begin, mediaCheck) {
    if (begin.offset !== 0 || begin.accepted) throw new Error('Unexpected initial browser copy state.');
    if (mediaCheck && begin.mediaCheck !== mediaCheck) {
      const error = new Error('Update the desktop helper to verify this browser media.');
      error.code = 'desktop-version-mismatch';
      throw error;
    }
  }

  function mediaCheckFor(mime) {
    return EXTENSIONS[mime] === 'webm' ? 'webm' : ['mp4', 'm4a', 'mov'].includes(EXTENSIONS[mime]) ? 'mp4' : undefined;
  }

  async function copyBlob({ url, origin, title, generated = null, mediaProof = null, localMediaProof = null, signal, onProgress = () => {}, correlation,
    fetcher = globalThis.fetch, connect = options => chrome.runtime.connect(options),
    queryReceipt = transferId => chrome.runtime.sendMessage({ type: 'browser-body-status', transferId }) }) {
    const generatedData = Boolean(generated && dataUrl(url));
    const isBlob = localBlob(url, origin) || generatedData;
    const httpMedia = !generated && validMediaProof(mediaProof, url, origin);
    if (!isBlob && !httpMedia) throw new Error('The file is not available in this browser document.');
    if (signal?.aborted) throw new Error('Browser copy cancelled.');
    const receiptKey = JSON.stringify([origin, url]);
    const prior = pendingReceipts.get(receiptKey);
    if (prior) {
      const accepted = await resolveReceipt(queryReceipt, prior);
      if (!accepted) throw uncertainFinish();
      pendingReceipts.delete(receiptKey);
      return accepted; // The previous job exists; never fetch or publish it again.
    }
    if (pendingReceipts.size >= MAX_PENDING_RECEIPTS) throw uncertainFinish();
    // A separate, explicitly requested conditional GET in the browser's own
    // session. No cookies leave Chrome and redirects are rejected.
    // This is not original-response interception.
    const options = { signal, credentials: 'same-origin', redirect: 'error' };
    if (httpMedia) {
      const sameOrigin = sameOriginMedia(url, origin);
      options.mode = sameOrigin ? 'same-origin' : 'cors';
      // Browser-enforced CORS only. A cross-origin request cannot inherit
      // this page's credentials unless explicitly approved for that player.
      options.credentials = sameOrigin ? (mediaProof.credentials === 'same-origin' ? 'same-origin' : 'omit') : mediaProof.credentials;
      options.cache = 'no-store';
      options.headers = { 'If-Match': mediaProof.etag };
    }
    let response = await fetcher(url, options);
    let facts, part = null;
    try {
      if (response.url && response.url !== url) throw new Error('Browser file identity changed.');
      if (httpMedia) part = verifiedHttpPart(response, mediaProof, 0);
      const localMime=localMediaProof?.sniffed === true && !generated && localBlob(url,origin)
        && unspecifiedMime(responseMime(response)) && mediaCheckFor(localMediaProof.mime) ? localMediaProof.mime : null;
      facts = fileFacts(response, title, generated, part, generatedData,localMime);
      if(localMediaProof && (!localBlob(url,origin)||generated||localMediaProof.url!==url
          ||localMediaProof.sizeBytes!==facts.length||localMediaProof.mime!==(localMime||responseMime(response))))
        throw new Error('The selected browser object changed. Refresh the formats.');
      if (generated?.automatic && (!generatedData || generated.expectedLength != null)
          && facts.length !== generated.expectedLength)
        throw new Error('The generated file length changed.');
      if (httpMedia && (response.headers.get('etag') !== mediaProof.etag
          || facts.length !== mediaProof.length
          || (response.headers.get('content-type') || '').split(';')[0].trim().toLowerCase() !== mediaProof.mime))
        throw new Error('The media representation changed. No copy was accepted.');
    }
    catch (error) {
      await response.body?.cancel().catch(() => {});
      error.code = 'browser-response';
      error.status = response.status;
      throw error;
    }
    let channel, reader, transferId = null, finishing = false;
    const unanswered = [];
    let sent = 0;
    try {
      channel = openChannel(connect, signal);
      const mime = mediaProof?.mime ?? localMediaProof?.mime ?? responseMime(response);
      const mediaCheck = generated ? undefined : mediaCheckFor(mime);
      const begin = await channel.send({ operation: 'begin', ...correlationFields(correlation), ...facts, ...(generated?.automatic ? { automatic: true } : {}), ...(mediaCheck ? { mediaCheck } : {}) });
      transferId = begin.transferId;
      requireNativeBegin(begin, mediaCheck);
      reader = response.body.getReader();
      onProgress(0, facts.length);
      // Aggregate small stream reads into one fixed buffer. SubtleCrypto copies its input
      // when digest() is called and Base64 encoding copies it too, so the buffer is reused at once.
      const buffer = new Uint8Array(Number.isSafeInteger(begin.chunkBytes) && begin.chunkBytes >= 256 && begin.chunkBytes <= CHUNK ? begin.chunkBytes : CHUNK);
      let used = 0;
      async function flush() {
        if (!used) return;
        if (signal?.aborted) throw new Error('Browser copy cancelled.');
        const bytes = buffer.subarray(0, used);
        const digest = crypto.subtle.digest('SHA-256', bytes);
        const chunk = encode(bytes);
        const offset = sent, next = sent + used;
        sent = next;
        used = 0;
        const call = channel.send({ operation: 'append', offset, chunk, digest: hex(await digest) }).then(reply => {
          if (reply.offset !== next || reply.accepted)
            throw new Error('VESPER returned an inconsistent browser copy offset.');
          onProgress(next, facts.length);
        });
        call.catch(() => {});            // Observed below; this only prevents an unhandled-rejection report.
        unanswered.push(call);
        while (unanswered.length >= WINDOW) await unanswered.shift();
      }
      let parts = 1;
      while (true) {
        if (signal?.aborted) throw new Error('Browser copy cancelled.');
        const { done, value } = await reader.read();
        if (done) {
          if (!part) break;
          if (sent + used !== part.end) throw new Error('The browser range ended before its declared length.');
          if (part.end === facts.length) break;
          if (++parts > 256) throw new Error('The browser returned too many small ranges.');
          const next = part.end;
          reader.releaseLock(); reader = null;
          response = await fetcher(url, { ...options, headers: { ...options.headers, Range: `bytes=${next}-` } });
          part = verifiedHttpPart(response, mediaProof, next);
          reader = response.body.getReader();
          continue;
        }
        const limit = part?.end ?? facts.length ?? Math.min(MAX_BYTES, url.length * 4);
        if (!(value instanceof Uint8Array) || value.length > limit - sent - used)
          throw new Error('The browser returned more bytes than allowed.');
        for (let start = 0; start < value.length;) {
          const count = Math.min(buffer.length - used, value.length - start);
          buffer.set(value.subarray(start, start + count), used);
          used += count;
          start += count;
          if (used === buffer.length) await flush();
        }
      }
      if (sent + used === 0 && !(generated && facts.length === 0) || facts.length !== null && sent + used !== facts.length)
        throw new Error('The browser file ended before its declared length.');
      await flush();
      while (unanswered.length) await unanswered.shift();
      finishing = true;
      const done = await channel.send({ operation: 'finish' });
      if (!done.accepted || done.offset !== sent || typeof done.jobId !== 'string')
        throw new Error('VESPER did not confirm acceptance of the browser file.');
      return done;
    } catch (error) {
      if (finishing && transferId && error?.code !== 'invalid-media') {
        // Even explicit cancellation can race the durable native commit. A
        // receipt query is read-only and must never start a second transfer.
        const receipt = { transferId, length: sent };
        pendingReceipts.set(receiptKey, receipt);
        const accepted = await resolveReceipt(queryReceipt, receipt);
        if (accepted) {
          pendingReceipts.delete(receiptKey);
          return accepted;
        }
        throw uncertainFinish();
      }
      if (!finishing && channel && transferId && !signal?.aborted) await channel.send({ operation: 'abort' }).catch(() => {});
      throw error;
    } finally {
      for (const call of unanswered) call.catch(() => {});
      if (reader) { await reader.cancel().catch(() => {}); reader.releaseLock(); }
      else await response.body?.cancel().catch(() => {});
      channel?.close();
    }
  }

  // Runs in the extension worker, not the page. Only content-script ports from an
  // identified browser document are accepted. Native provenance is derived here.
  // Export already-buffered MSE SourceBuffer tracks (1 or 2 tracks) directly from MAIN world into native remuxer!
  function waitForPlaybackSlice(player, attribute, marker, deadline, signal) {
    // Some development harnesses use a media element without DOM observers.
    if (typeof MutationObserver !== 'function') return new Promise(resolve => setTimeout(resolve, 10));
    return new Promise((resolve, reject) => {
      let timer;
      const observer = new MutationObserver(check);
      function finish(error) {
        observer.disconnect();
        clearTimeout(timer);
        signal?.removeEventListener('abort', abort);
        if (error) reject(error);
        else resolve();
      }
      function abort() { finish(new Error('The selected playback changed.')); }
      function check() {
        if (player.getAttribute(attribute) !== marker) finish();
      }
      observer.observe(player, { attributes: true, attributeFilter: [attribute] });
      signal?.addEventListener('abort', abort, { once: true });
      timer = setTimeout(() => finish(new Error('Playback storage read timed out.')), Math.max(0, deadline - Date.now()));
      if (signal?.aborted) abort();
      else check();
    });
  }

  async function exportMseBuffer({ player, tracks, title, pageUrl, signal, onProgress = () => {}, correlation,
    isCurrent = () => true, connect = options => chrome.runtime.connect(options),
    queryReceipt = transferId => chrome.runtime.sendMessage({ type: 'browser-body-status', transferId }) }) {
    if (!player || !Array.isArray(tracks) || tracks.length < 1 || tracks.length > 2)
      throw new Error('No buffered MSE tracks available.');
    const isWebm = tracks.every(t => String(t.mimeType || '').toLowerCase().includes('webm'));
    const outputContainer = tracks.length === 1 && String(tracks[0].mimeType || '').toLowerCase().startsWith('audio/')
      ? (isWebm ? 'webm' : 'm4a') : (isWebm ? 'webm' : 'mp4');
    const fileName = makeMediaFileName(title, outputContainer);
    const totalEstimate = tracks.reduce((sum, t) => sum + (t.retainedBytes || 0), 0);
    const trackSpecs = tracks.map(t => ({
      role: t.role,
      container: String(t.mimeType || '').toLowerCase().includes('webm') ? 'webm' : (t.role === 'audio' ? 'm4a' : 'mp4'),
      length: t.retainedBytes
    }));

    const durationMs = tracks.some(t => t.ended === false || t.trimmed === true) ? Math.round(player.duration*1000) : undefined;
    if (durationMs !== undefined && (!Number.isSafeInteger(durationMs) || durationMs <= 0 || durationMs > 604800000
        || tracks.some(t => t.durationMs !== durationMs))) throw new Error('The selected finite playback duration changed.');
    const snapshot = tracks.map(t => ({ id: t.id, revision: t.revision, length: t.retainedBytes }));
    if (snapshot.some(t => typeof t.id !== 'string' || !Number.isSafeInteger(t.revision) || t.revision < 0))
      throw new Error('Refresh the playback copy before downloading.');
    // A changed revision is not permission to retry an uncertain publication.
    const receiptKey = JSON.stringify(['mse', pageUrl, snapshot.map(t => t.id)]);
    const prior = pendingReceipts.get(receiptKey);
    if (prior) {
      const accepted = await resolveReceipt(queryReceipt, prior);
      if (!accepted) throw uncertainFinish();
      pendingReceipts.delete(receiptKey);
      return accepted;
    }
    if (pendingReceipts.size >= MAX_PENDING_RECEIPTS) throw uncertainFinish();
    let requestSerial = 0;
    async function readSnapshot(query) {
      if (signal?.aborted || !isCurrent()) throw new Error('The selected playback changed.');
      const responseAttribute = 'data-vesper-mse-export-chunk';
      player.removeAttribute(responseAttribute);
      const requestId = 'copy-' + (++requestSerial);
      player.setAttribute('data-vesper-mse-export-query', JSON.stringify({ ...query, requestId, tracks: snapshot, ...(durationMs !== undefined ? {durationMs} : {}) }));
      try {
        player.dispatchEvent(new Event('vesper-mse-export-request', { bubbles: true, composed: true }));
        const deadline = Date.now() + 30000;
        while (true) {
          if (signal?.aborted || !isCurrent()) throw new Error('The selected playback changed.');
          const raw = player.getAttribute(responseAttribute);
          if (!raw) throw new Error('MSE buffer is no longer available in the player.');
          const parsed = JSON.parse(raw);
          if (parsed.requestId !== undefined && parsed.requestId !== requestId || parsed.error)
            throw new Error('Playback storage changed during the copy.');
          if (!parsed.pending) return parsed;
          if (Date.now() >= deadline) throw new Error('Playback storage read timed out.');
          await waitForPlaybackSlice(player, responseAttribute, raw, deadline, signal);
        }
      } finally {
        player.removeAttribute('data-vesper-mse-export-query');
        player.removeAttribute(responseAttribute);
      }
    }
    if (!(await readSnapshot({ validateOnly: true })).valid) throw new Error('The selected playback changed.');
    const channel = openChannel(connect, signal);
    let transferId = null, finishing = false, sent = 0;
    const unanswered = [];
    try {
      const mediaCheck = tracks.length === 1 && !isWebm ? 'mp4' : undefined;
      const begin = await channel.send({
        operation: 'begin',
        ...correlationFields(correlation),
        fileName,
        automatic: false,
        pageUrl,
        outputContainer,
        length: totalEstimate,
        tracks: trackSpecs,
        ...(durationMs !== undefined ? {expectedPlaybackMs:durationMs} : {}),
        ...(mediaCheck ? { mediaCheck } : {})
      });
      transferId = begin.transferId;
      requireNativeBegin(begin, mediaCheck);
      if (durationMs !== undefined && begin.expectedPlaybackMs !== durationMs)
        throw new Error('Update the native VESPER helper to verify finite playback snapshots.');
      const buffer = new Uint8Array(Number.isSafeInteger(begin.chunkBytes) && begin.chunkBytes >= 256 && begin.chunkBytes <= CHUNK ? begin.chunkBytes : CHUNK);
      let used = 0, activeTrackIdx = 0;

      async function flush(trackIdx) {
        if (!used) return;
        const bytes = buffer.subarray(0, used);
        const digest = await crypto.subtle.digest('SHA-256', bytes);
        const chunk = encode(bytes);
        const offset = sent, next = sent + used;
        sent = next;
        used = 0;
        const call = channel.send({ operation: 'append', offset, chunk, digest: hex(digest), trackIndex: trackIdx }).then(reply => {
          if (reply.offset !== next || reply.accepted) throw new Error('Inconsistent MSE export offset.');
          onProgress(next, Math.max(totalEstimate, next));
        });
        call.catch(() => {});
        unanswered.push(call);
        while (unanswered.length >= WINDOW) await unanswered.shift();
      }

      for (let ti = 0; ti < tracks.length; ti++) {
        activeTrackIdx = ti;
        const trackStart = sent;
        let partIndex = 0, subOffset = 0;
        while (true) {
          const parsed = await readSnapshot({ trackId: tracks[ti].id, partIndex, subOffset });
          if (parsed.done || typeof parsed.chunk !== 'string' || parsed.chunk.length > 524288
              || !Number.isSafeInteger(parsed.nextPartIndex) || !Number.isSafeInteger(parsed.nextSubOffset)
              || parsed.nextPartIndex !== partIndex + 1 && (parsed.nextPartIndex !== partIndex || parsed.nextSubOffset <= subOffset))
            throw new Error('The MSE buffer changed during the copy.');
          const bytes = decodeBase64(parsed.chunk);
          if (bytes.length < 1 || sent + used + bytes.length - trackStart > snapshot[ti].length)
            throw new Error('The MSE buffer changed during the copy.');
          for (let start = 0; start < bytes.length;) {
            const count = Math.min(buffer.length - used, bytes.length - start);
            buffer.set(bytes.subarray(start, start + count), used);
            used += count;
            start += count;
            if (used === buffer.length) await flush(activeTrackIdx);
          }
          partIndex = parsed.nextPartIndex;
          subOffset = parsed.nextSubOffset;
          if (parsed.finishedAfterThis) break;
        }
        await flush(activeTrackIdx);
        if (sent - trackStart !== snapshot[ti].length) throw new Error('The MSE track ended early.');
      }

      while (unanswered.length) await unanswered.shift();
      if (sent !== totalEstimate || !(await readSnapshot({ validateOnly: true })).valid)
        throw new Error('The selected playback changed before publication.');
      finishing = true;
      const done = await channel.send({ operation: 'finish' });
      if (!done.accepted || done.offset !== totalEstimate || typeof done.jobId !== 'string')
        throw new Error('VESPER did not confirm the MSE stream.');
      return done;
    } catch (error) {
      if (finishing && transferId && error?.code !== 'invalid-media') {
        const receipt = { transferId, length: sent };
        pendingReceipts.set(receiptKey, receipt);
        const accepted = await resolveReceipt(queryReceipt, receipt);
        if (accepted) {
          pendingReceipts.delete(receiptKey);
          return accepted;
        }
        throw uncertainFinish();
      }
      if (!finishing && transferId && !signal?.aborted) await channel.send({ operation: 'abort' }).catch(() => {});
      throw error;
    } finally {
      for (const call of unanswered) call.catch(() => {});
      channel.close();
    }
  }

  async function streamFromWorker({ proof, title, origin, nativeHost, connectNative, makeId,
    transferId, signal, onProgress, onFinalizing = () => {}, fetcher = globalThis.fetch, correlation }) {
    if (signal.aborted) throw new Error('Browser copy cancelled.');
    const { url, etag, mime, length, minimumLength, credentials } = proof;
    const headers = etag ? { 'If-Match': etag } : undefined;
    const fetchOptions = { credentials, redirect: 'error', cache: 'no-store', signal, headers };
    let response = await fetcher(url, fetchOptions);
    const type = response.headers.get('content-type')?.split(';', 1)[0]?.trim().toLowerCase();
    const encoding = response.headers.get('content-encoding');
    const lengthHeader = response.headers.get('content-length');
    const declared = /^\d+$/.test(lengthHeader || '') ? Number(lengthHeader) : null;
    let part = null;
    try {
      if (response.status === 206 && etag && length) {
        part = verifiedHttpPart(response, proof, 0);
      } else if (response.status !== 200 || !response.body || response.url && response.url !== url
          || response.headers.get('content-range') || encoding && encoding.toLowerCase() !== 'identity'
          || !Object.hasOwn(EXTENSIONS, type) || mime && mime !== type
          || etag && response.headers.get('etag') !== etag
          || declared !== null && (!Number.isSafeInteger(declared) || declared < 1 || declared > MAX_BYTES
              || length && declared !== length || minimumLength && declared < minimumLength)) {
        throw new Error('Chrome did not return the selected complete media file.');
      }
    } catch (error) {
      await response.body?.cancel().catch(() => {});
      error.code = 'browser-response';
      error.status = response.status;
      throw error;
    }

    let native, reader, sent = 0, finishing = false, closed = false;
    const pending = new Map(), unanswered = [];
    const rangeAbort = new AbortController();
    const connectionError = () => Object.assign(new Error(signal.aborted
      ? 'Browser copy cancelled.' : 'The native VESPER connection closed.'),
      { code: signal.aborted ? 'cancelled' : 'host-error' });
    const close = () => {
      if (closed) return;
      closed = true;
      // No native request need be pending while read() or the next range's
      // headers stall. Stop both, rather than waiting for the page timeout.
      rangeAbort.abort();
      if (reader) void reader.cancel().catch(() => {});
      else void response.body?.cancel().catch(() => {});
      for (const call of pending.values()) call.reject(connectionError());
      pending.clear();
      try { native?.disconnect(); } catch {}
    };
    const sendNative = (operation, payload = {}) => new Promise((resolve, reject) => {
      if (signal.aborted || closed) return reject(connectionError());
      const id = makeId();
      pending.set(id, { resolve, reject });
      try { native.postMessage({ v: PROTOCOL, id, type: 'browser-body', transferId, operation, session: true, ...(operation === 'append' ? {} : correlationFields(correlation)), ...payload }); }
      catch (error) { close(); }
    });
    signal.addEventListener('abort', close, { once: true });
    try {
      native = connectNative(nativeHost);
      native.onDisconnect.addListener(() => {
        // Read lastError while Chrome exposes it, even after an intentional close.
        void globalThis.chrome?.runtime?.lastError;
        close();
      });
      native.onMessage.addListener(reply => {
        const call = pending.get(reply?.id);
        if (!call) return close();
        pending.delete(reply.id);
        if (reply.ok) call.resolve(reply.data || {});
        else {
          const error = new Error(reply.message || 'Native receiver rejected the stream.');
          error.code = reply.code;
          call.reject(error);
        }
      });

      const expected = part?.total ?? declared ?? length;
      const mediaCheck = mediaCheckFor(type);
      const begin = await sendNative('begin', {
        origin: origin + '/',
        fileName: makeMediaFileName(title, EXTENSIONS[type]),
        automatic: false,
        ...(expected ? { length: expected } : {}),
        ...(mediaCheck ? { mediaCheck } : {})
      });
      requireNativeBegin(begin, mediaCheck);
      reader = response.body.getReader();
      const buffer = new Uint8Array(Number.isSafeInteger(begin.chunkBytes) && begin.chunkBytes >= 256 && begin.chunkBytes <= CHUNK ? begin.chunkBytes : CHUNK);
      let used = 0;
      // The native body session processes frames in order. Use the same bounded
      // window as the page relay; distinguish queued bytes from acknowledged bytes.
      async function drain() {
        const next = await unanswered.shift();
        onProgress(next, expected || 0);
      }
      async function flush() {
        if (!used) return;
        if (signal.aborted) throw new Error('Browser copy cancelled.');
        const bytes = buffer.subarray(0, used);
        const digest = hex(await crypto.subtle.digest('SHA-256', bytes));
        const offset = sent, next = offset + used;
        const chunk = encode(bytes);
        sent = next;
        used = 0;
        const call = sendNative('append', { offset, chunk, digest }).then(reply => {
          if (reply.offset !== next || reply.accepted) throw new Error('Native copy offset mismatch.');
          return next;
        });
        call.catch(() => {}); // Always observe later failures while draining in order.
        unanswered.push(call);
        while (unanswered.length >= WINDOW) await drain();
      }
      let parts = 1;
      while (!signal.aborted) {
        const { done, value } = await reader.read();
        if (closed) throw connectionError();
        if (done) {
          if (!part) break;
          if (sent + used !== part.end) throw new Error('The browser range ended before its declared length.');
          if (part.end === expected) break;
          if (++parts > 256) throw new Error('The browser returned too many small ranges.');
          const offset = part.end;
          reader.releaseLock();
          reader = null;
          response = await fetcher(url, { ...fetchOptions, signal: rangeAbort.signal,
            headers: { ...headers, Range: `bytes=${offset}-` } });
          part = verifiedHttpPart(response, proof, offset);
          reader = response.body.getReader();
          continue;
        }
        if (sent + used + value.length > (part?.end ?? expected ?? MAX_BYTES)) throw new Error('Browser file length changed.');
        for (let start = 0; start < value.length;) {
          const count = Math.min(buffer.length - used, value.length - start);
          buffer.set(value.subarray(start, start + count), used);
          used += count;
          start += count;
          if (used === buffer.length) await flush();
        }
      }
      if (signal.aborted) throw new Error('Browser copy cancelled.');
      await flush();
      if (sent <= 0 || expected && sent !== expected || minimumLength && sent < minimumLength)
        throw new Error('Browser file ended before the selected media was complete.');
      while (unanswered.length) await drain();
      if (signal.aborted) throw new Error('Browser copy cancelled.');
      onFinalizing(sent);
      finishing = true;
      const done = await sendNative('finish');
      if (!done.accepted || done.offset !== sent || typeof done.jobId !== 'string') throw uncertainFinish();
      return done;
    } catch (error) {
      if (finishing && error.code !== 'invalid-media') throw uncertainFinish();
      if (closed) throw connectionError();
      throw error;
    } finally {
      for (const call of unanswered) call.catch(() => {});
      signal.removeEventListener('abort', close);
      if (reader) await reader.cancel().catch(() => {});
      else await response.body.cancel().catch(() => {});
      close();
    }
  }

  async function copyWorkerMedia({ player, proof, title, signal, onProgress, correlation, connect = options => chrome.runtime.connect(options),
    queryReceipt = transferId => chrome.runtime.sendMessage({ type: 'browser-body-status', transferId }) }) {
    const key = JSON.stringify(['worker', player.pageUrl, player.playerKey, player.playerUrl, player.generation, player.mediaChangedAt]);
    const prior = pendingReceipts.get(key);
    if (prior) {
      const accepted = await resolveReceipt(queryReceipt, prior);
      if (!accepted) throw uncertainFinish();
      pendingReceipts.delete(key);
      return accepted;
    }
    if (pendingReceipts.size >= MAX_PENDING_RECEIPTS) throw uncertainFinish();
    let receipt;
    const channel = openChannel(connect, signal, onProgress, (transferId, length) => {
      if (typeof transferId === 'string' && Number.isSafeInteger(length) && length > 0) receipt = { transferId, length };
    });
    try { return await channel.send({ operation: 'worker', player, proof, title, ...correlationFields(correlation) }); }
    catch (error) {
      if (!receipt || error?.code === 'invalid-media') throw error;
      pendingReceipts.set(key, receipt);
      const accepted = await resolveReceipt(queryReceipt, receipt);
      if (!accepted) throw uncertainFinish();
      pendingReceipts.delete(key);
      return accepted;
    } finally { channel.close(); }
  }

  // Extension worker relay for content-script ports
  function relay(port, { nativeHost, canBegin, connectNative, makeId, stream, rememberReceipt = async () => {} }) {
    const sender = port.sender;
    let origin;
    try { origin = new URL(sender.url).origin; } catch {}
    if (port.name !== PORT || !sender || !Number.isSafeInteger(sender.tab?.id)
        || sender.tab.id < 0 || sender.tab.incognito
        || !globalThis.VesperIntelligence.safeScope({ tabId: sender.tab.id, frameId: sender.frameId ?? 0, documentId: sender.documentId })
        || !/^https?:\/\//.test(origin || '')) return false;

    const transferId = makeId();
    const calls = [];
    let workerController, correlation = {};
    let native = null, phase = 'new', sequence = 0, forwarded = 0, expectedLength = null, closed = false;
    const close = () => {
      if (closed) return;
      closed = true;
      workerController?.abort();
      try { native?.disconnect(); } catch {}
      try { port.disconnect(); } catch {}
    };
    const refuse = (message, code) => {
      try { port.postMessage({ sequence: calls[0]?.sequence ?? sequence, ok: false, message, ...(code ? {code} : {}) }); } catch {}
      close();
    };
    const forward = (call, data) => {
      calls.push(call);
      try { native.postMessage({ v: PROTOCOL, id: call.id, type: 'browser-body', transferId, operation: call.operation, session: true, ...(call.operation === 'append' ? {} : correlation), ...data }); }
      catch { refuse('The native VESPER helper could not receive the stream.'); }
    };
    const onNativeReply = reply => {
      const call = calls[0];
      if (closed || !call || reply?.id !== call.id) return close();
      if (!reply.ok) {
        if (call.operation !== 'finish' || reply.code !== 'invalid-media')
          return refuse(reply.message || 'The native VESPER receiver rejected the stream.');
        calls.shift();
        phase = 'finished';
        try { port.postMessage({ sequence: call.sequence, ok: false, code: reply.code, message: reply.message }); }
        catch { close(); }
        return;
      }
      calls.shift();
      const result = reply.data || {};
      if (call.operation === 'begin') {
        if (result.offset !== 0 || result.accepted) return refuse('Invalid initial native copy state.');
        phase = 'receiving';
        result.transferId = transferId;
      } else if (call.operation === 'append') {
        if (result.offset !== call.next || result.accepted) return refuse('Native copy offset mismatch.');
      } else if (call.operation === 'finish') {
        if (!result.accepted || (expectedLength !== null && result.offset !== expectedLength) || typeof result.jobId !== 'string')
          return refuse('Native copy acceptance was not confirmed.');
        phase = 'finished';
      } else phase = 'finished';
      try { port.postMessage({ sequence: call.sequence, ok: true, data: result }); }
      catch { close(); }
    };
    const onPageMessage = async message => {
      if (closed || !Number.isSafeInteger(message?.sequence) || message.sequence !== sequence + 1) return close();
      sequence = message.sequence;
      const operation = message.operation;
      if (operation === 'worker' && phase === 'new' && stream) {
        correlation = correlationFields(message);
        phase = 'streaming';
        workerController = new AbortController();
        try {
          await rememberReceipt(transferId, sender, correlation);
          if (closed) return;
          const data = await stream(message, sender, {
            transferId, signal: workerController.signal, correlation,
            onProgress(received, total) {
              if (!closed) port.postMessage({ sequence, progress: true, received, total });
            },
            onFinalizing(received) {
              if (!closed) port.postMessage({ sequence, finalizing: true, transferId, received });
            }
          });
          if (!closed) port.postMessage({ sequence, ok: true, data });
        } catch (error) {
          if (!closed) port.postMessage({ sequence, ok: false, code: error.code, status: error.status, message: error.message });
        }
        phase = 'finished';
      } else if (operation === 'begin' && phase === 'new') {
        const hasLen = message.length !== undefined && message.length !== null;
        if (message.expectedPlaybackMs !== undefined && (!Number.isSafeInteger(message.expectedPlaybackMs)
            || message.expectedPlaybackMs <= 0 || message.expectedPlaybackMs > 604800000 || !Array.isArray(message.tracks)
            || !hasLen || message.automatic === true)) return refuse('Invalid finite playback metadata.');
        if (message.mediaCheck !== undefined && !['mp4', 'webm'].includes(message.mediaCheck)
            || (hasLen && (!Number.isSafeInteger(message.length) || message.length < 0 || message.length === 0 && (message.mediaCheck || message.tracks) || message.length > MAX_BYTES))
            || typeof message.fileName !== 'string' || !message.fileName || message.fileName.length > 255
            || /[\\/:\u0000-\u001f]/.test(message.fileName))
          return refuse('Invalid browser file metadata.');
        correlation = correlationFields(message);
        phase = 'opening';
        if (!(await canBegin(sender, message.automatic === true)) || closed) return refuse('VESPER is not accepting browser copies.');
        await rememberReceipt(transferId, sender, correlation);
        if (closed) return;
        expectedLength = hasLen ? message.length : null;
        try {
          native = connectNative(nativeHost);
          native.onDisconnect.addListener(() => {
            void globalThis.chrome?.runtime?.lastError;
            if (!closed && phase !== 'finished') refuse('The native VESPER connection closed.', 'host-error');
          });
          native.onMessage.addListener(onNativeReply);
        } catch { return refuse('The native VESPER helper is unavailable.', 'host-error'); }
        forward({ id: makeId(), sequence, operation }, {
          origin: origin + '/',
          fileName: message.fileName,
          ...(expectedLength !== null ? { length: expectedLength } : {}),
          ...(typeof message.pageUrl === 'string' ? { pageUrl: message.pageUrl } : {}),
          ...(typeof message.outputContainer === 'string' ? { outputContainer: message.outputContainer } : {}),
          ...(Array.isArray(message.tracks) ? { tracks: message.tracks } : {}),
          ...(message.expectedPlaybackMs !== undefined ? {expectedPlaybackMs:message.expectedPlaybackMs} : {}),
          automatic: message.automatic === true,
          ...(message.mediaCheck ? { mediaCheck: message.mediaCheck } : {})
        });
      } else if (operation === 'append' && phase === 'receiving') {
        if (calls.length >= WINDOW) return refuse('Too many browser copy chunks are waiting.');
        if (message.offset !== forwarded || typeof message.chunk !== 'string'
            || message.chunk.length > Math.ceil(CHUNK / 3) * 4
            || !/^[A-Za-z0-9+/]+={0,2}$/.test(message.chunk) || message.chunk.length % 4 !== 0
            || !/^[a-f0-9]{64}$/i.test(message.digest || '')) return refuse('Invalid browser copy chunk.');
        const size = message.chunk.length / 4 * 3 - (message.chunk.endsWith('==') ? 2 : message.chunk.endsWith('=') ? 1 : 0);
        const maxRemaining = (expectedLength ?? MAX_BYTES) - forwarded;
        if (size < 1 || size > CHUNK || size > maxRemaining) return refuse('Invalid browser copy length.');
        const offset = forwarded;
        forwarded += size;
        const trackIndex = Number.isInteger(message.trackIndex) && message.trackIndex >= 0 && message.trackIndex <= 1 ? message.trackIndex : 0;
        forward({ id: makeId(), sequence, operation, next: forwarded }, { offset, chunk: message.chunk, digest: message.digest, trackIndex });
      } else if (operation === 'finish' && phase === 'receiving' && (forwarded > 0 || expectedLength === 0) && (expectedLength === null || forwarded === expectedLength) && calls.length === 0) {
        phase = 'finishing';
        forward({ id: makeId(), sequence, operation }, {});
      } else if (operation === 'abort' && phase === 'receiving') {
        phase = 'aborting';
        forward({ id: makeId(), sequence, operation }, {});
      } else return refuse('Invalid browser copy sequence.');
    };
    port.onDisconnect.addListener(() => { void globalThis.chrome?.runtime?.lastError; close(); });
    port.onMessage.addListener(message => void onPageMessage(message).catch(() => refuse('Browser copy failed.')));
    return true;
  }

  function correlationFields(value) {
    const guid = text => typeof text === 'string' && /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i.test(text);
    const attemptId = value?.attemptId ?? value?.attempt;
    return guid(value?.caseId) && guid(attemptId) ? { caseId: value.caseId, attemptId } : {};
  }

  // Diagnostics must never override a proven receipt, or turn an uncertain
  // finish into a cancellation merely because the user pressed Cancel.
  function noteOutcome(caseId, attempt, stage, receipt, error, cancelled = false,
    send = message => chrome.runtime.sendMessage(message)) {
    if (!caseId || !attempt) return;
    const code = receipt?.accepted === true && typeof receipt.jobId === 'string' ? 'copy-accepted'
      : error?.code === 'uncertain-finish' ? 'copy-uncertain'
      : cancelled ? 'copy-cancelled' : error ? 'copy-failed' : 'copy-uncertain';
    // A failed diagnostics channel must not affect transfer ownership.
    void Promise.resolve().then(() => send({ type: 'acquisition-outcome', caseId, attempt, stage, code,
      job: code === 'copy-accepted' ? receipt.jobId : undefined, reason: error?.code })).catch(() => {});
  }

  return Object.freeze({
    PORT, CHUNK, WINDOW, MAX_BYTES, noteOutcome,
    localBlob, dataUrl, eligibleHttpMedia, sameOriginMedia, validMediaProof, sameMediaProof,
    generatedLink, generatedFileRejection, automaticGeneratedFile, fileFacts, inspectLocalMedia,
    copyBlob, copyWorkerMedia, exportMseBuffer, streamFromWorker, relay
  });
})();
