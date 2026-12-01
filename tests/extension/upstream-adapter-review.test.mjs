import test from 'node:test';
import assert from 'node:assert/strict';
import { fingerprint, compare } from '../../tools/intelligence/upstream-adapter-review.mjs';

test('upstream review detects changed source without treating static fields as labels', () => {
  const schema = 'vesper.upstream-adapter-review/1';
  const before = fingerprint("x = {'video_url': 'unused', 'duration': 3}");
  const after = fingerprint("x = {'manifest_url': 'unused', 'duration': 3}");
  const result = compare({ schema, files: { 'tiktok.py': before } }, { schema, files: { 'tiktok.py': after } });
  assert.deepEqual(result, [{ file: 'tiktok.py', state: 'changed', added: ['manifest_url'], removed: ['video_url'] }]);
  assert.equal(compare({ schema, files: { 'tiktok.py': before } }, { schema, files: { 'tiktok.py': before } })[0].state, 'unchanged');
  assert.throws(() => fingerprint('x'.repeat(2 * 1024 * 1024 + 1)));
  assert.throws(() => compare({ schema: 'unknown' }, { schema, files: {} }));
});
