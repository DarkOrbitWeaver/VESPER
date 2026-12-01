// Developer-only upstream review. Never execute upstream Python or deploy rules from a diff.
import { execFileSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import { readFileSync, writeFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';

const upstream = 'https://github.com/yt-dlp/yt-dlp.git';
const files = ['tiktok.py', 'instagram.py', 'facebook.py', 'bilibili.py', 'youtube/_video.py',
  'youtube/_base.py', 'twitter.py', 'generic.py', 'vimeo.py'];
const schema = 'vesper.upstream-adapter-review/1';
const maxBytes = 2 * 1024 * 1024;

export function fingerprint(text) {
  if (typeof text !== 'string' || Buffer.byteLength(text) > maxBytes) throw new Error('Invalid upstream source');
  // Only report bounded, media-related field vocabulary. Never copy executable
  // extraction logic or interpret a static hint as a verified download label.
  const fields = new Set();
  for (const match of text.matchAll(/['"]([A-Za-z][A-Za-z0-9_]{1,63})['"]/g)) {
    if (/video|audio|format|stream|play|manifest|bitrate|codec|duration|source|quality|url|track/i.test(match[1]))
      fields.add(match[1]);
  }
  return { sha256: createHash('sha256').update(text).digest('hex'), fields: [...fields].sort().slice(0, 256) };
}

export function compare(baseline, current) {
  if (current.schema !== schema || baseline && baseline.schema !== schema) throw new Error('Unknown upstream review schema');
  const previous = baseline?.files ?? {};
  return Object.entries(current.files).map(([file, value]) => {
    const prior = previous[file];
    const before = new Set(prior?.fields ?? []);
    const after = new Set(value.fields);
    return { file, state: !prior ? 'new' : prior.sha256 === value.sha256 ? 'unchanged' : 'changed',
      added: value.fields.filter(field => !before.has(field)),
      removed: (prior?.fields ?? []).filter(field => !after.has(field)) };
  });
}

async function readBounded(response) {
  if (!response.ok || !response.body) throw new Error('Upstream source HTTP ' + response.status);
  const reader = response.body.getReader();
  const chunks = [];
  let bytes = 0;
  try {
    while (true) {
      const { value, done } = await reader.read();
      if (done) break;
      bytes += value.byteLength;
      if (bytes > maxBytes) throw new Error('Upstream source exceeds review limit');
      chunks.push(value);
    }
    return Buffer.concat(chunks).toString('utf8');
  } finally { await reader.cancel().catch(() => {}); }
}

async function run() {
  const revision = execFileSync('git', ['ls-remote', upstream, 'refs/heads/master'], { encoding: 'utf8', timeout: 20000 }).split(/\s+/)[0];
  if (!/^[0-9a-f]{40}$/.test(revision)) throw new Error('Could not resolve a pinned upstream revision');
  const baselinePath = fileURLToPath(new URL('upstream-adapter-baseline.json', import.meta.url));
  const output = process.argv[2];
  if (!output) throw new Error('Usage: node tools/intelligence/upstream-adapter-review.mjs <report.json> [--record-baseline]');
  const current = { schema, revision, files: {} };
  for (const file of files) {
    const url = 'https://raw.githubusercontent.com/yt-dlp/yt-dlp/' + revision + '/yt_dlp/extractor/' + file;
    const response = await fetch(url, { redirect: 'error', signal: AbortSignal.timeout(20000) });
    current.files[file] = fingerprint(await readBounded(response));
  }
  const record = process.argv[3] === '--record-baseline';
  const baseline = record ? null : JSON.parse(readFileSync(baselinePath, 'utf8'));
  const changes = compare(baseline, current);
  writeFileSync(output, JSON.stringify({ ...current, previousRevision: baseline?.revision ?? null, changes }, null, 2) + '\n');
  if (record) writeFileSync(baselinePath, JSON.stringify(current, null, 2) + '\n');
  console.log('Pinned upstream: ' + revision);
  for (const row of changes) console.log(row.state + ': ' + row.file + ' (' + row.added.length + ' added, ' + row.removed.length + ' removed fields)');
  console.log('Review changed extraction patterns, create fixtures, and independently verify before signing a new rule pack. No automatic deployment.');
}

if (process.argv[1] === fileURLToPath(import.meta.url)) run().catch(error => { console.error(error.message); process.exitCode = 1; });
