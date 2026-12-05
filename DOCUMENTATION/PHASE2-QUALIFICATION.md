# VESPER Phase 2 qualification

The Windows candidate starts from `786eca2`. The source reports `2.0.2-aaa.75`. The public `2.0.2-aaa.84` package at that revision was version-stamped during packaging. These results concern the candidate worktree and its disposable test profiles.

## Browser and native transfer

- The ownership replay uses the modeled Chrome item, exact native transfer receipt and cancellation target. It reports current-policy regressions and research-target misses. Of 64 scenarios, 14 of the 22 research-target scenarios transferred to VESPER. The zero-byte change from 13 to 14 corrects the model's Chrome resumability assumption. Seven remaining cases put Chrome at 30% by native proof. The eighth gives a 2 GiB file a head start above the 8 MiB cap. The lost acceptance reply and ineffective Chrome cancellation recovered to the expected owner.
- Repeated observations of the same Chrome item contribute one initial miss within the browser session. The key uses the item ID and start time. Repeated creation notifications retain the late-attempt state so a refused replay stays in Chrome without another native submission.
- A temporarily missing Chrome snapshot leaves the pre-stage attempt eligible for a later check. Pausing integration before dispatch prevents staging. Isolated Chrome verified that a stopped native stage leaves a progressing Chrome download byte-exact and that two concurrent responses at the same URL keep both distinct files in Chrome without native acceptance.
- The late handoff can carry Chrome's basename when its suffix agrees with the native fallback name. A valid server disposition and a locked user filename keep precedence. Five cases verified names, output bytes, and one HTTP request per file.
- When a known playback track has incomplete retained bytes, the picker explains why it cannot offer a complete copy. The diagnostic records the cause alongside the original discovery failure.
- The earlier full Windows qualification passed 2,285 .NET tests and 887 extension tests. Seventeen opt-in .NET cases were skipped. Follow-up suites passed 889 extension tests and 820 resolver tests, with five opt-in resolver cases skipped. Separate isolated runs checked five native bridge cases, 12 byte-exact publications through the Chrome-to-helper QA relay, and retained playback. The playback fixture matched 125 samples across its video and audio tracks.
- The opt-in Windows long-media run paused and restarted native HLS and DASH jobs with separate 10-minute renditions. Both outputs matched all 42,526 audio and video packets against their references and passed independent validation.

For the Chrome-to-helper QA relay, set the test process's `TEMP` and `TMP` to a short, disposable directory. Long bridge temp paths can cause Chromium's extension database to fail opening its lock file. The relay builds and uses a test-only helper and named pipe.

## Public Instagram and Facebook samples

Two Instagram reference reels completed through the native resolver and passed a full independent decode with audio present. On Facebook, the candidate recognizes a descriptive video URL when the original, final and canonical public post agree on the numeric ID. An exact, single finite embed remains required. On the same three anonymous public URLs, `e85c420` found no media and `7f1ffee` found two. The descriptive URL and reel both completed and passed a full independent decode with audio and video. The third sample still produced `NoDownloadableMedia`. These runs qualify the tested samples and the native resolver path.

## Paired Windows transfer comparison

VESPER `7f1ffee` and GD3 `2bd5556` used the same loopback server, payloads, one job per process and up to four connections or workers. Each of the four rounds checked the published SHA-256. All 28 outputs matched. GD3 used its HTTP probe and task path. VESPER used the native engine admission path. Times below include probe, transfer and publication within the corresponding engine entry point.

| Fixture | VESPER median | VESPER E01 median | GD3 median |
| --- | ---: | ---: | ---: |
| 4 MiB bulk | 225 ms |  | 31 ms |
| 32 MiB bulk | 391 ms |  | 49 ms |
| 32 MiB paced | 4.17 s | 2.27 s | 1.01 s |

On the paced case, median fresh-process times were 4.37 s, 2.47 s and 1.29 s respectively. VESPER used one request, E01 used two and GD3 used five including its probe. Bulk VESPER used one request and GD3 used five to eleven across the two sizes. These times describe the loopback fixtures. Installed startup, field reliability, shared caps and WAN behavior remain separate qualification work.

## Experimental changes

| ID | Classification | Tested result and rollout |
| --- | --- | --- |
| E01 | Experimental and high risk | The early range probe remains disabled unless a qualification caller names one exact origin. Four paired Windows loopback runs on a paced 32 MiB file had median completion of 3.83 s on the control and 2.10 s with the probe. All eight hashes matched. The control used one or two requests and the probe used two. The fixture establishes a result for the tested origin and pacing. Qualify range errors, cancellation, shared bandwidth, extra transferred bytes and fair scheduling before wider exposure. The rollback is to omit the test origin and use the ordinary connection scheduler. |
| E02 | High risk | The candidate preserves the existing proof and cancellation rules while suppressing duplicate replay after a refusal. It can recheck a transient local miss before staging. The replay and Chrome tests verify safe fallback. Wider changes to ownership still require same-item testing across worker and helper restarts. |
| E10 | Experimental | Offline case-balanced training gave 157 correct and zero wrong player decisions on the synthetic holdout. Per-pair training gave 151 correct and zero wrong. The shipped model gave 157 correct and one wrong. Source association gave 89 correct in all three runs. The shipped models remain the release baseline. A reviewed independent campaign must clear the existing precision, recall and safety gates before promotion. |

Use the experimental and high-risk register to record scope, default exposure, evidence and rollback before widening an experiment. Broader GD3 workloads, additional live Instagram and Facebook cases, long browser playback copy, and independent model labels are open.

Reproduce the E01 comparison with `dotnet test tests/Vesper.Tests/Vesper.Tests.csproj -c Release --filter Experiment=E01 --logger "console;verbosity=detailed"`. Reproduce the E10 challenger with `node scripts/train-intelligence.mjs fit - release/qa-case-balanced --case-balanced`. Use a separate directory for the per-pair control and omit the final switch.

## Integrated overhaul awaiting qualification

The results above are from earlier revisions. Assemble the overhaul in the engineering worktree, then run Windows package, browser, media, transfer and model qualification together on the final revision.

- Redirect filenames use the final response URL when the original suffix or response type supports it. Server disposition and explicit names keep precedence.
- Browser copies require the exact native byte count when recovering a lost finish reply. Modern browsers encode chunks with native Base64 support and older versions use the existing encoder.
- Automatic media recovery spends its bounded attempt budget on eligible replacements and rechecks that the job still needs recovery. The engine still verifies the original format and committed bytes.
- Desktop queue updates gather footer counts and disk forecast inputs in one pass. Development traces include the number of observations written before the batch and explicit loss counts.
- Queue admission compares eligible jobs without repeatedly parsing their host inside sort keys. Desktop activity and torrent sleep checks avoid building a sorted download history.
- Public media lookups that request playback samples or a duration check use their own discovery result. Signed declarative rules reuse the runtime's bounded regex cache with the existing validation and matching options.
- Observed-source verification respects each caller's deadline, including when it shares an in-progress lookup. The trace records the budget after reserving parent probes and filtering blocked candidates. The picker names missing track starts and edited playback timelines when retained bytes cannot produce a complete file.
- The browser popup can check the desktop connection on demand and show the responding desktop and helper builds beside the extension's own version. Older helpers can still connect and may omit their version.
- When a current player has only unconfirmed sources or a supported discovery miss, the picker can open an explicit same-origin page lookup in the desktop chooser. The chooser requires its own confirmation.
- Playback storage can recover on later tracks after a failed scratch-directory open or a temporary quota limit. The picker distinguishes storage failures from missing track starts. The existing retention limits and full-track requirement still apply.
- Offline evaluation reports whether the reviewed target appears in the ranked candidates and whether it reaches the first five. These metrics describe the supplied candidates. Live candidate discovery and verified delivery need their own measurements.
- Valid server filenames keep intentional extensionless names. An empty extended name falls back to the ordinary disposition name before URL and MIME-derived hints are considered.
- Adding a job computes its queue position in one history scan. Late collection progress reports cannot overwrite the final ready/skipped summary or touch a closed chooser.
- The browser-body receiver checks available space once when staging and destination share a volume.
- Media discovery reads each route's history once per decision. A site-rule refresh still asks the running desktop for its current rules and skips the browser storage write when the verified rules match the saved rules.
- Exact observed-source lookups pass their remaining budget to the desktop. If that budget expires, the resolver cancels the outstanding check and reports a timeout. Browser-side timeouts, source verification, and transfer ownership rules still apply.

| ID | Classification | Scope and rollback |
| --- | --- | --- |
| E01 | Experimental and high risk | The existing exact-origin opt-in can make one earlier follow-up decision after measuring two streams. Increasing parallelism requires a measured gain, sufficient remaining work and spare host slots. The follow-up can reach four streams. Omit the experiment origin to restore ordinary scheduling. |
| E02 | High risk | Before discarding a handoff journal, check whether the exact parked Chrome item resumed or stopped. When the journal has 32 unresolved late handoffs, leave new items in Chrome. The trace distinguishes progress limits, ended items, policy, pauses and changed proof. Qualify absent snapshots, worker restarts and Chrome requests that return without changing the item. The change preserves the existing eligibility and proof requirements. |
| E03 | High risk | Anonymous public Meta discovery may check one canonical-post embed after the page's candidates expire or disappear. The original, final and canonical post must agree and the embed must identify one exact rendition. Access and policy refusals stop the route. Roll back by limiting the existing embed path to pages with zero candidates. |
| E05 | Experimental and high risk | Disk-backed playback slices wake the exporter when the browser publishes the requested slice. The picker can accept a playback-copy choice while format discovery runs, then checks the result and verifies a fresh complete track snapshot before starting. The native byte checks, storage caps and receipt rules apply. Qualify source swaps, stalled storage, cancellation, and blocked lookups before release. Roll back by restoring the polling reader and offering playback copy after discovery. |
| E10 | Experimental | `node scripts/train-intelligence.mjs fit - release/qa-family-balanced --family-balanced` produces an offline candidate. It balances informative cases within each family. It needs independent reviewed labels and the existing promotion gates before it can replace the packaged model. |

List all experimental and high-risk changes for the owner before implementation, including the exposure, qualification and rollback for each. Record that list in this document and in the experimental and high-risk register before enabling a wider rollout.

The earlier GD3 measurements are the comparison baseline. The final paced comparison uses the same four-worker limit for the control and E01, checks the published hash, and records the request count. Broader qualification still needs interrupted handoffs, failed Instagram and Facebook examples, long browser playback, installed readiness, mixed transfers, and reviewed model labels. Source inspection alone cannot establish how often those failures recur or whether the candidate closes the GD3 speed gap.

The temporary Windows family-balanced fit on `7ca289f` used the existing controlled corpus. On its synthetic holdout it reported 157 correct decisive player choices and 89 correct decisive source choices, with zero wrong or ambiguous decisive choices in that run. It incorporated no new GD3 labels and did not qualify either model for release. The reference trainer is available for redacted, versioned outcomes tied to competing candidates.
