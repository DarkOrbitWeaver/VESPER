import assert from 'node:assert/strict';
import { assessHandoff } from '../../scripts/interception/ownership-oracle.mjs';
const expected = { id: 7, startTime: '2026-12-05T00:00:00Z', transferId: 't7' };
const B = (state, extra={}) => ({ id: expected.id, startTime: expected.startTime, state, paused:false, ...extra });
const N = (state, accepted=false, extra={}) => ({ transferId:expected.transferId, state, accepted, ...extra });
const C = (nativeState, accepted, extra={}) => ({ ...expected, nativeState, accepted, ...extra });
const cases = [
  ['browser untouched', B('in_progress'), null, 'chrome'],
  ['browser completed', B('complete'), N('failed'), 'chrome'],
  ['staged not accepted', B('in_progress'), N('staged'), 'unsettled'],
  ['active without acceptance', B('in_progress'), N('active'), 'unsettled'],
  ['stopping after abandon', B('in_progress'), N('stopping',true), 'unsettled'],
  ['accepted and exact browser cancelled', B('interrupted'), N('active',true), 'vesper', [C('active',true)]],
  ['accepted with original still running', B('in_progress'), N('active',true), 'duplicate-risk'],
  ['parked during reconciliation', B('in_progress',{paused:true}), N('active',true), 'unsettled'],
  ['accepted native completed and browser completed', B('complete'), N('complete',true), 'duplicate-risk'],
  ['abandoned native and resumed browser', B('in_progress'), N('failed'), 'chrome'],
  ['both lost', B('interrupted'), N('failed'), 'lost'],
  ['user cancelled', B('interrupted',{userCancelled:true}), N('failed'), 'user-cancelled'],
  ['wrong item', B('interrupted',{id:8}), N('active',true), 'unknown'],
  ['reused item id', B('interrupted',{startTime:'different'}), N('active',true), 'unknown'],
  ['wrong native receipt', B('in_progress'), N('active',true,{transferId:'other'}), 'unknown'],
  ['unsafe premature cancellation', B('interrupted'), N('active',true), 'vesper', [C('staged',false)], true],
  ['cancel wrong item', B('interrupted'), N('active',true), 'vesper', [C('active',true,{id:9})], true],
  ['pending journal', B('in_progress'), N('failed'), 'unsettled', [], false, true]
];
for (const [name,browser,native,owner,cancellations=[],unsafe=false,journalPending=false] of cases) {
  const result = assessHandoff({browser,native,expected,cancellations,journalPending},owner);
  assert.equal(result.owner,owner,name);
  assert.equal(result.unsafeCancel,unsafe,name);
  assert.equal(result.matchesPolicy,!unsafe,name);
  assert.equal(result.integrity,'unverified',name);
}
console.log(cases.length + ' synthetic ownership assertions passed; no browser/native/output verification.');
