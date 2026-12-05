# VESPER Phase 2 qualification

The Windows candidate starts from `786eca2`. The source reports `2.0.2-aaa.75`. The public `2.0.2-aaa.84` package at that revision was version-stamped during packaging. These results concern the candidate worktree and its disposable test profiles.

## Browser and native transfer

- The ownership replay uses the modeled Chrome item, exact native transfer receipt and cancellation target. It reports current-policy regressions and research-target misses. Of 64 scenarios, 13 of the 22 research-target scenarios transferred to VESPER. The other nine stayed with Chrome. The lost acceptance reply and ineffective Chrome cancellation recovered to the expected owner.
- Repeated observations of the same Chrome item contribute one initial miss within the browser session. The key uses the item ID and start time. Repeated creation notifications retain the late-attempt state so a refused replay stays in Chrome without another native submission.
- The late handoff can carry Chrome's basename when its suffix agrees with the native fallback name. A valid server disposition and a locked user filename keep precedence. Five cases verified names, output bytes, and one HTTP request per file.
- When a known playback track has incomplete retained bytes, the picker explains why it cannot offer a complete copy. The diagnostic records the cause alongside the original discovery failure.
- Windows qualification passed 2,285 .NET tests and 887 extension tests. Seventeen opt-in .NET cases were skipped. Separate isolated runs checked five native bridge cases, the real Chrome ownership smoke, 12 byte-exact publications through the Chrome-to-helper QA relay, and retained playback. The playback fixture matched 125 samples across its video and audio tracks after the new picker explanation.

For the Chrome-to-helper QA relay, set the test process's `TEMP` and `TMP` to a short, disposable directory. Long bridge temp paths can cause Chromium's extension database to fail opening its lock file. The relay builds and uses a test-only helper and named pipe.

## Experimental changes

| ID | Classification | Tested result and rollout |
| --- | --- | --- |
| E01 | Experimental and high risk | The early range probe remains disabled unless a qualification caller names one exact origin. Four paired Windows loopback runs on a paced 32 MiB file had median completion of 3.83 s on the control and 2.10 s with the probe. All eight hashes matched. The control used one or two requests and the probe used two. The fixture establishes a result for the tested origin and pacing. Qualify range errors, cancellation, shared bandwidth, extra transferred bytes and fair scheduling before wider exposure. The rollback is to omit the test origin and use the ordinary connection scheduler. |
| E02 | High risk | The candidate preserves the existing proof and cancellation rules while suppressing duplicate replay after a refusal. The replay and Chrome tests verify safe fallback. Wider changes to ownership still require same-item testing across worker and helper restarts. |
| E10 | Experimental | Offline case-balanced training gave 157 correct and zero wrong player decisions on the synthetic holdout. Per-pair training gave 151 correct and zero wrong. The shipped model gave 157 correct and one wrong. Source association gave 89 correct in all three runs. The shipped models remain the release baseline. A reviewed independent campaign must clear the existing precision, recall and safety gates before promotion. |

Use the experimental and high-risk register to record scope, default exposure, evidence and rollback before widening an experiment. Matched GD3 runs, live Instagram and Facebook qualification, broader playback coverage, and independent model labels are open.

Reproduce the E01 comparison with `dotnet test tests/Vesper.Tests/Vesper.Tests.csproj -c Release --filter Experiment=E01 --logger "console;verbosity=detailed"`. Reproduce the E10 challenger with `node scripts/train-intelligence.mjs fit - release/qa-case-balanced --case-balanced`. Use a separate directory for the per-pair control and omit the final switch.
