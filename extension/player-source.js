'use strict';

globalThis.VesperPlayerSource = (() => {
  const TRACKING_PARAMS = new Set([
    'utm_source', 'utm_medium', 'utm_campaign', 'utm_term', 'utm_content', 'fbclid', 'gclid',
    'igshid', 'igsh', 'si', 'feature', 'pp', 'ref_src', 'ref_url', 'spm_id_from', 'vd_source',
    'is_from_webapp', 'sender_device', 'web_id'
  ]);

  function http(value) {
    if (typeof value !== 'string' || !value || value.length > 4096 || /[\r\n\0]/.test(value)) return null;
    try {
      const url = new URL(value);
      if (!['https:', 'http:'].includes(url.protocol) || url.username || url.password) return null;
      url.hash = '';
      return url;
    } catch { return null; }
  }

  function normalizedPageHref(url) {
    const clean = new URL(url.href);
    for (const key of [...clean.searchParams.keys()]) {
      if (TRACKING_PARAMS.has(key.toLowerCase())) clean.searchParams.delete(key);
    }
    return clean.href;
  }

  function instagramPost(parts) {
    const kinds = ['p', 'reel', 'reels', 'tv'];
    const kindAt = kinds.includes(parts[0]) ? 0
      : parts[0] !== 'stories' && /^[a-z0-9_.]{1,30}$/i.test(parts[0] || '') && kinds.includes(parts[1]) ? 1 : -1;
    if (kindAt < 0 || parts.length !== kindAt + 2) return null;
    const id = parts[kindAt + 1];
    return id !== 'audio' && /^[a-z0-9_-]{1,128}$/i.test(id) ? { kind: parts[kindAt], id } : null;
  }

  const isFacebookHost = host => /(?:^|\.)(?:facebook\.com|fb\.watch)$/.test(host);

  function identity(value) {
    const url = http(value);
    if (!url) return null;
    const host = url.hostname;
    const parts = url.pathname.split('/').filter(Boolean);
    if (/(?:^|\.)(?:youtube\.com|youtube-nocookie\.com|youtu\.be)$/.test(host)) {
      const id = host === 'youtu.be' ? parts[0] : parts[0] === 'watch' ? url.searchParams.get('v')
        : ['shorts', 'embed', 'live'].includes(parts[0]) ? parts[1] : null;
      if (/^[\w-]{11}$/.test(id || '')) return `youtube:${id}`;
    } else if (/(?:^|\.)instagram\.com$/.test(host)) {
      const post = instagramPost(parts);
      if (post) {
        const index = url.searchParams.get('img_index');
        if (index !== null && (!/^[1-9]\d{0,3}$/.test(index) || url.searchParams.getAll('img_index').length !== 1)) return url.href;
        return `instagram:${post.id}${index ? ':' + index : ''}`;
      }
      if (parts[0] === 'stories' && /^[\w.-]+$/.test(parts[1] || '') && /^\d+$/.test(parts[2] || ''))
        return `instagram:story:${parts[1]}:${parts[2]}`;
    } else if (/(?:^|\.)(?:tiktok\.com|v[mt]\.tiktok\.com)$/.test(host)) {
      const id = parts[0]?.startsWith('@') && parts[1] === 'video' ? parts[2]
        : (parts[0] === 'embed' && parts[1] === 'v2' || parts[0] === 'player' && parts[1] === 'v1') ? parts[2]
        : parts[0] === 'video' ? parts[1] : null;
      if (/^\d+$/.test(id || '')) return `tiktok:${id}`;
    } else if (host === 'dai.ly' || /(?:^|\.)dailymotion\.com$/.test(host)) {
      const video = parts.indexOf('video');
      const id = host === 'dai.ly' ? parts[0] : url.searchParams.get('video')
        || (video >= 0 ? parts[video + 1]?.split('_')[0] : null);
      if (/^[a-z0-9]{5,12}$/i.test(id || '')) return `dailymotion:${id}`;
    } else if (['x.com', 'www.x.com', 'twitter.com', 'www.twitter.com', 'mobile.twitter.com'].includes(host)) {
      // Timeline/profile URLs are not video identities. Keep explicit media
      // indexes separate; a multi-video post must not merge two different clips.
      const status = parts[0] === 'i' && parts[1] === 'web' ? 2 : 1;
      const id = parts[status] === 'status' ? parts[status + 1] : null;
      if (/^\d{5,24}$/.test(id || '')) {
        const rest = parts.slice(status + 2);
        if (!rest.length) return 'x:' + id;
        if (rest.length === 2 && rest[0] === 'video' && /^[1-9]\d?$/.test(rest[1]))
          return 'x:' + id + ':video:' + rest[1];
      }
    } else if (isFacebookHost(host)) {
      if (host === 'fb.watch' && parts[0]) return `facebook:watch:${parts[0]}`;
      if (parts[0] === 'stories' && /^\d+$/.test(parts[1] || '')) {
        const item = parts[2] || url.searchParams.get('story_fbid');
        if (/^[a-z0-9_=-]{1,160}$/i.test(item || '')) return `facebook:story:${parts[1]}:${item}`;
      }
      const index = parts.findIndex(part => part === 'reel' || part === 'videos' || part === 'watch');
      const id = url.searchParams.get('v') || (index >= 0 ? parts[index + 1] : null);
      if (/^\d+$/.test(id || '')) return `facebook:${id}`;
      if (parts[0] === 'share' && (parts[1] === 'r' || parts[1] === 'v') && parts[2])
        return `facebook:share:${parts[2]}`;
    } else if (/(?:^|\.)reanime\.[a-z]+$/.test(host)) {
      const ep = parts.findIndex(p => p === 'watch' || p === 'episode');
      if (ep >= 0 && parts[ep + 1])
        return `reanime:${parts.slice(ep + 1).join(':')}`;
    } else if (host === 'redd.it' || host === 'v.redd.it') {
      const id = parts[0];
      if (/^[a-z0-9]+$/i.test(id || '')) return host === 'v.redd.it' ? `reddit-video:${id}` : `reddit:${id}`;
    } else if (/(?:^|\.)reddit\.com$/.test(host)) {
      const comments = parts.indexOf('comments');
      const id = comments >= 0 ? parts[comments + 1] : null;
      if (/^[a-z0-9]+$/i.test(id || '')) return `reddit:${id}`;
    } else if (/(?:^|\.)vimeo\.com$/.test(host)) {
      const idIndex = host === 'player.vimeo.com' && parts[0] === 'video' ? 1
        : parts.findIndex(part => part.length >= 3 && /^\d+$/.test(part));
      const id = parts[idIndex];
      if (/^\d+$/.test(id || '') && (host !== 'player.vimeo.com' || idIndex === 1)) {
        const pathHash = host === 'player.vimeo.com' ? null : parts[idIndex + 1];
        const queryHash = url.searchParams.get('h');
        const hash = pathHash && /^[0-9a-f]{8,12}$/i.test(pathHash) ? pathHash
          : queryHash && /^[0-9a-f]{8,12}$/i.test(queryHash) ? queryHash : null;
        if (queryHash && !/^[0-9a-f]{8,12}$/i.test(queryHash)) return url.href;
        return `vimeo:${id}${hash ? ':h:' + hash : ''}`;
      }
    } else if (/(?:^|\.)bilibili\.com$/.test(host)) {
      const video = parts.indexOf('video');
      const id = video >= 0 ? parts[video + 1] : null;
      if (/^BV[A-Za-z0-9]{10}$/.test(id || '')) {
        const page = url.searchParams.get('p');
        if (page !== null && !/^[1-9]\d{0,4}$/.test(page)) return url.href;
        return `bilibili:${id}${page && page !== '1' ? ':p:' + page : ''}`;
      }
      if (/^av\d+$/i.test(id || '')) {
        const page = url.searchParams.get('p');
        if (page !== null && !/^[1-9]\d{0,4}$/.test(page)) return url.href;
        return `bilibili:${id.toLowerCase()}${page && page !== '1' ? ':p:' + page : ''}`;
      }
    } else {
      const peertubeId = parts.length === 2 && parts[0] === 'w' ? parts[1]
        : parts.length === 3 && parts[0] === 'videos' && ['watch', 'embed'].includes(parts[1]) ? parts[2] : null;
      if (/^[a-z0-9_-]{6,40}$/i.test(peertubeId || '')) return `peertube:${url.origin}:${peertubeId}`;
    }
    return normalizedPageHref(url);
  }

  // The page of the one post a feed card shows, from the card's own same-origin links. A site identity
  // (a watch page, a status, a reel) names it directly. On other sites a card names its post through a
  // timestamp link or an explicit permalink attribute. Two different posts in one card name neither.
  function cardPage(links, origin) {
    const known = new Map();
    const permalinks = new Map();
    for (const link of Array.isArray(links) ? links.slice(0, 32) : []) {
      const url = http(link?.href);
      if (!url || url.origin !== origin) continue;
      const name = identity(url.href);
      if (name && !/^https?:/.test(name)) {
        // An Instagram post and its reel alias refer to the same identity. Keep
        // the more specific video permalink regardless of DOM link order.
        const previous = known.get(name);
        const reel = value => ['reel', 'reels'].includes(instagramPost(new URL(value).pathname.split('/').filter(Boolean))?.kind);
        if (!previous || !name.startsWith('instagram:') || !reel(previous) || reel(url.href)) known.set(name, url.href);
      }
      else if (link.permalink === true && url.pathname.length > 1) permalinks.set(url.href, url.href);
    }
    if (known.size === 1) return known.values().next().value;
    if (known.size === 2) {
      const post = [...known.keys()].find(key => /^x:\d{5,24}$/.test(key));
      if (post) for (const [key, href] of known)
        if (key.startsWith(post + ':video:')) return href;
    }
    if (known.size === 0 && permalinks.size === 1) return permalinks.values().next().value;
    return null;
  }

  function kind(url, mime = '') {
    if (/\.mpd(?:[?#]|$)/i.test(url) || /dash\+xml/i.test(mime)) return 'dash';
    if (/\.m3u8(?:[?#]|$)/i.test(url) || /mpegurl/i.test(mime)) return 'hls';
    return 'direct';
  }

  function isSocialFeedSite(pageUrl) {
    const host = http(pageUrl)?.hostname || '';
    return /(?:^|\.)(?:instagram|tiktok)\.com$/i.test(host) || isFacebookHost(host);
  }

  function blocksPassiveProbe(pageUrl) {
    const host = http(pageUrl)?.hostname || '';
    return isSocialFeedSite(pageUrl) || /(?:^|\.)(?:x|twitter)\.com$/i.test(host)
      || /(?:^|\.)fb\.watch$/i.test(host);
  }

  // Chromium's standalone audio documents can use a VIDEO element even
  // when the loaded resource has no visual track. Once metadata is ready,
  // dimensions describe playback more accurately than the wrapper tag.
  function playbackKind(player) {
    if (player?.tagName === 'AUDIO') return 'audio';
    return player?.tagName === 'VIDEO' && player.readyState >= 1
      && player.videoWidth === 0 && player.videoHeight === 0 ? 'audio' : 'video';
  }

  // Exact already-loaded post declarations, not an arbitrary JSON/URL crawl.
  function tiktokMediaUrl(value) {
    const url = http(typeof value === 'string' && value.startsWith('//') ? 'https:' + value : value);
    return url?.protocol === 'https:' && !url.port
      && /(?:^|\.)(?:tiktok\.com|tiktokcdn\.com|tiktokcdn-us\.com|tiktokv\.com)$/i.test(url.hostname)
      && !/\/(?:aweme\/v1\/play|embed\/v2|player\/v1)(?:\/|$)/i.test(url.pathname)
      ? url.href : null;
  }

  function declaredMediaUrl(value, site) {
    if (site === 'tiktok') return tiktokMediaUrl(value);
    const url = http(value);
    return site === 'instagram' && url?.protocol === 'https:' && !url.port
      && /(?:^|\.)(?:cdninstagram\.com|fbcdn\.net)$/i.test(url.hostname)
      && /\.mp4$/i.test(url.pathname) ? url.href : null;
  }

  // Extract only explicitly named video records from an already-consumed JSON
  // response. Do not inspect captions, account data, arbitrary URL fields or
  // other response bodies. The caller retains only the bounded declarations.
  function responsePostRecords(root, site) {
    if (!['instagram','tiktok'].includes(site) || !root || typeof root !== 'object') return [];
    if (root.status === 'fail' || root.statusCode != null && ![0,'0'].includes(root.statusCode)
        || root.status_code != null && ![0,'0'].includes(root.status_code)) return [];
    const pending = [[root,0]], records = new Map(), ambiguous = new Set();
    let visited = 0;
    while (pending.length) {
      if (++visited > 12000) return [];
      const [node,depth] = pending.pop();
      if (!node || typeof node !== 'object') continue;
      let id, duration, urls = new Set();
      const add = value => {
        if (urls.size >= 12) return;
        const url = declaredMediaUrl(value,site);
        if (url) urls.add(url);
      };
      const addresses = value => {
        if (typeof value === 'string') add(value);
        else if (Array.isArray(value)) for (const entry of value.slice(0,8))
          add(typeof entry === 'string' ? entry : entry?.src || entry?.url);
        else if (value && typeof value === 'object') {
          const list=value.UrlList || value.urlList || value.url_list;
          if (Array.isArray(list)) for (const entry of list.slice(0,8))
            add(typeof entry === 'string' ? entry : entry?.src || entry?.url);
          else add(value.src || value.url);
        }
      };
      if (node.status === 'fail' || node.statusCode != null && ![0,'0'].includes(node.statusCode)
          || node.status_code != null && ![0,'0'].includes(node.status_code)) continue;
      if (site === 'tiktok' && node.video && !node.imagePost && !node.image_post_info) {
        const video = node.video;
        id = node.id ?? node.aweme_id;
        if (typeof id !== 'string' || !/^\d{10,24}$/.test(id)
            || node.id != null && node.aweme_id != null && node.id !== node.aweme_id) id = null;
        duration = video.duration;
        if (node.aweme_id && video.play_addr && Number.isFinite(duration)) duration /= 1000;
        if (id) {
          addresses(video.playAddr || video.play_addr);
          addresses(video.downloadAddr || video.download_addr);
          addresses(video.download?.url);
          const bitrates = video.bitrateInfo || video.bit_rate;
          if (Array.isArray(bitrates)) for (const bitrate of bitrates.slice(0,6)) {
            const address = bitrate?.PlayAddr || bitrate?.playAddr || bitrate?.play_addr;
            if (/bytevc2/i.test(String(bitrate?.CodecType || bitrate?.codec_type || '')+' '+String(address?.UrlKey || address?.url_key || ''))) continue;
            addresses(address);
          }
        }
      } else if (site === 'instagram' && !node.carousel_media && !node.edge_sidecar_to_children) {
        id = node.code ?? node.shortcode;
        if (typeof id !== 'string' || !/^[\w-]{1,128}$/.test(id)
            || node.code != null && node.shortcode != null && node.code !== node.shortcode) id = null;
        duration = node.video_duration;
        if (id) {
          if (Array.isArray(node.video_versions)) for (const version of node.video_versions.slice(0,12)) add(version?.url);
          add(node.video_url);
        }
      }
      if (id && urls.size && Number.isFinite(duration) && duration > 0 && duration <= 86400) {
        const key = site+':'+id, value = {identity:key,duration,urls:[...urls]};
        const prior = records.get(key);
        if (prior && (prior.duration !== duration || prior.urls.length !== value.urls.length
            || !prior.urls.every(url=>urls.has(url)))) ambiguous.add(key);
        else records.set(key,value);
      }
      if (depth >= 16) continue;
      for (const child of Object.values(node)) if (child && typeof child === 'object') {
        if (pending.length+visited >= 12000) return [];
        pending.push([child,depth+1]);
      }
    }
    return [...records.values()].filter(row=>!ambiguous.has(row.identity)).slice(0,64);
  }

  // Reverse identity binding is allowed only by exact resource equality.
  // Duration is a corroboration, never a way to choose a neighbouring post.
  function postIdentityForPlayback(records, addresses, duration, site) {
    if (!['tiktok','instagram'].includes(site) || !Number.isFinite(duration) || duration <= 0) return null;
    const actual = new Set((Array.isArray(addresses) ? addresses : []).slice(0,24)
      .map(value => declaredMediaUrl(value, site)).filter(Boolean));
    if (!actual.size) return null;
    const matches = (Array.isArray(records) ? records : []).slice(0,64).filter(row =>
      typeof row?.identity === 'string' && row.identity.startsWith(site+':')
      && Array.isArray(row.urls) && row.urls.some(url => actual.has(url)));
    if (matches.length !== 1 || !Number.isFinite(matches[0].duration)
        || Math.abs(matches[0].duration-duration) > Math.max(1,duration*.03)) return null;
    return matches[0].identity;
  }

  function tiktokPostMedia(page, scripts, playbackDuration) {
    const match = /^tiktok:(\d{10,24})$/.exec(identity(page) || '');
    if (!match || !Number.isFinite(playbackDuration) || playbackDuration <= 0) return [];
    const id = match[1], urls = new Set();
    const add = value => {
      if (urls.size >= 12) return;
      const url = tiktokMediaUrl(value);
      if (url) urls.add(url);
    };
    const addresses = value => {
      if (typeof value === 'string') add(value);
      else if (Array.isArray(value)) {
        for (const entry of value.slice(0, 8)) add(typeof entry === 'string' ? entry : entry?.src || entry?.url);
      } else {
        const list = value?.UrlList || value?.urlList || value?.url_list;
        if (Array.isArray(list)) for (const entry of list.slice(0, 8)) add(typeof entry === 'string' ? entry : entry?.src || entry?.url);
        else add(value?.src || value?.url);
      }
    };
    for (const name of ['__UNIVERSAL_DATA_FOR_REHYDRATION__', 'SIGI_STATE', 'sigi-persisted-data', '__NEXT_DATA__']) {
      const raw = scripts(name);
      if (typeof raw !== 'string' || !raw || raw.length > 2 * 1024 * 1024) continue;
      let state;
      try { state = JSON.parse(raw); } catch { continue; }
      const detail = name === '__UNIVERSAL_DATA_FOR_REHYDRATION__'
        ? state?.__DEFAULT_SCOPE__?.['webapp.video-detail'] || state?.__DEFAULT_SCOPE__?.['webapp.reflow.video.detail']
        : name === '__NEXT_DATA__' ? state?.props?.pageProps : state?.VideoPage;
      if (detail?.statusCode != null && detail.statusCode !== 0 && detail.statusCode !== '0') continue;
      let item = name === 'SIGI_STATE' || name === 'sigi-persisted-data' ? state?.ItemModule?.[id] : detail?.itemInfo?.itemStruct;
      // Feed hydration can wrap exact items in a list instead of itemInfo.
      // Match the complete string ID; no title, timing or neighboring URL
      // can substitute for it. Only run on an explicit picker request.
      if (!item) {
        const pending = [[state, 0]];
        let visited = 0, incomplete = false;
        while (pending.length && visited++ < 12000) {
          const [node, depth] = pending.pop();
          if (!node || typeof node !== 'object') continue;
          if (node.id === id && node.video && typeof node.video === 'object') {
            if (item) { incomplete = true; break; }
            item = node;
          }
          if (depth >= 16) continue;
          for (const child of Object.values(node)) {
            if (child && typeof child === 'object') {
              if (pending.length + visited >= 12000) { incomplete = true; break; }
              pending.push([child, depth + 1]);
            }
          }
          if (incomplete) break;
        }
        if (incomplete || pending.length || visited > 12000) continue;
      }
      const video = item?.video;
      if (item?.id !== id || item.imagePost || !video || !Number.isFinite(video.duration)
          || video.duration <= 0 || Math.abs(video.duration - playbackDuration) > Math.max(1, playbackDuration * 0.03)) continue;
      addresses(video.playAddr);
      addresses(video.downloadAddr);
      addresses(video.download?.url);
      if (Array.isArray(video.bitrateInfo)) for (const bitrate of video.bitrateInfo.slice(0, 6)) {
        const address = bitrate?.PlayAddr || bitrate?.playAddr;
        if (/bytevc2/i.test(String(bitrate?.CodecType || '') + ' ' + String(address?.UrlKey || ''))) continue;
        addresses(address);
      }
    }
    return [...urls];
  }

  return { http, identity, cardPage, kind, playbackKind, isSocialFeedSite, blocksPassiveProbe, instagramPost, isFacebookHost,
    tiktokMediaUrl, tiktokPostMedia, declaredMediaUrl, responsePostRecords, postIdentityForPlayback };
})();
