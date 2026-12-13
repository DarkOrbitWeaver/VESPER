# Frontier performance research — Agent B

## Isolation and ownership

- Production source: 2.0.14-aaa.100, `cab05c1a8fd719207123fc75158b84db04ede6c1`; verified on main, clean, local origin/main tracking reference matches.
- Experimental branch: `research/native-performance`.
- Dedicated worktree: `C:\DarkOrbitWeaver\VESPER\.scratchpad\worktrees\native-performance` (ignored by production Git).
- The initially created RAMCA sandbox worktree was not in the trusted workspace list; removed only that newly created empty worktree using the normal Git worktree tool. No changes to trust configuration. Created the project-local worktree instead.
- Ownership: desktop lifecycle/appearance, HTTP transfer performance, performance-only probes and tests. No extension, intelligence, protocol, packaging or release-script modifications. No shared changes requested.
- Never merge/push/install/publish without promotion approval. Main and the installed application are outside this campaign.

## Batch P0 — source audit and rendering candidate (2026-12-12/13)

Status: **candidate authored; static checks only; not qualified or promoted**.

Sources inspected: current architecture/release docs and version, Form1.cs, Form1.Designer.cs, DownloadGrid.cs, BotanicalArt.cs, VesperPanel.cs, VesperWindowChrome.cs, Program.cs, Pacing.cs, HttpTransferBuffers.cs, CheckpointCoordinator.cs, existing StartupProbe and desktop tests, transfer instrumentation locations.

Observed:
- Production already suspends presentation on hide/minimize; releases botanical art (reference counted), poster caches, empty-state font, disk-space cache and search state. The full form, controls, engine, snapshots, tray and browser bridge remain. A second launch signals an event rather than polling.
- ShowFromTray originally calls Show before restoring a minimized window. Presentation restoration is triggered from VisibleChanged/Resize, which reacquires art and reconciles the rows. A first-visible-frame ordering race is plausible. The default palette field is Light until ApplyAppearance; handle initialization can use it. The reported video is not available in this session; compositor behavior is not yet established.
- Candidate: set the selected palette earlier in the form constructor and restore presentation before ShowFromTray exposes the window. No fades, delays, new dependencies or security changes. Added two regression cases for hidden/minimized wake ordering with current history. These cases do not replace frame capture or native qualification.
- Candidate probe: StartupProbe --tray-soak and --tray-soak-dark use actual close-to-tray, two minutes of quiet hidden samples at five-second intervals, bridge checks at boundaries, five wake cycles, separate total working set/private working set/private commit, CPU, handles, GDI/USER counts. The probe reports unavailable private WS rather than substituting another metric. The Windows EX2 structure is documented at https://learn.microsoft.com/en-us/windows/win32/api/psapi/ns-psapi-process_memory_counters_ex2. The wake metric includes synchronous UI Update, not compositor presentation. No working-set trim or forced GC.
- Existing --soak deliberately positions a *visible* form off-screen, not an actual hidden tray lifecycle. It is not a sufficient idle baseline. New probe uses real Form1 with a private seeded profile and pipe, but bypasses normal single-instance registration; it does not establish full packaged-process qualification or browser-helper process count.

Files changed:
- Form1.cs
- tests/Vesper.Windows.Tests/DownloadGridTests.cs
- tools/Vesper.StartupProbe/Program.cs
- DOCUMENTATION/FRONTIER-PERFORMANCE-LEDGER.md

No generated build artifacts or payloads created. Shared-machine read-only snapshot: 1,716,800 KiB free physical memory (~1.64 GiB); three Unity processes; ~80.5 GiB free C: disk; no RAMCA jobs running at the earlier check. Avoid heavy builds and controlled benchmark claims until adequate headroom and no concurrent intensive training/builds. No Unity or owner process stopped.

## Batch P1 — first unfinished: qualify rendering and establish exact idle baseline

1. Recheck Git state and machine headroom; coordinate an uncontended benchmark window with Agent A. Verify the actual packaging flags used for aaa.100 from retained local release evidence; user identifies production as Native AOT while current architecture docs distinguish supported composite and experimental full AOT.
2. Run focused Windows tests: `dotnet test tests/Vesper.Windows.Tests/Vesper.Windows.Tests.csproj -c Release --filter FullyQualifiedName~TrayWakeRestoresPresentationBeforeExposingWindow`. Include existing presentation suspension, startup and setup exit tests if first pass succeeds. No install.
3. Use identical probe instrumentation in a separate detached baseline worktree at cab05c1 and this candidate. Never modify main. Verify exact executable build flags/SDK and hashes. Use only private fixtures; existing probe accepts a freshly created temp directory named vesper-startup-qa-*. Seed separate directories using --seed and --seed-populated (250 paused items); run --tray-soak and --tray-soak-dark. Preserve logs, discard owned temp profiles/binaries after campaign. No forced collection, trimming or foreground interference.
4. Run repeated paired/interleaved trials; capture working set, private WS, private commit, CPU delta/elapsed, process/helper count (external observer), GDI/USER resources and latency. Include visible, actual hide, settled hidden, wake and hidden-start; current probe covers close-to-tray only. Compare empty and populated histories. Observe genuine browser requests while hidden, active HTTP/torrent operations, notifications and scheduled work. Separately qualify actual packaged executable lifecycle in an isolated Windows account or an explicitly approved test harness with unique mutex/event/pipe names; never launch a competing production instance against the owner's profile or installed app.
5. Record actual on-screen composed frames from fresh launch, tray restore and deep idle wake in dark and light modes, including populated history. Compare identical capture settings and launch traces. DrawToBitmap/Update are not compositor evidence. If candidate does not remove the flash, inspect background erasure, parent/child painting, DWM activation and native theme order; do not assert cause. Preserve original appearance and compare latency.
6. Promote only if actual capture, correctness and latency evidence supports it.

## Batch P2 — deep idle architecture

Current design already retires major art and poster allocations; HTTP buffer cache is capped at 1 MiB, trimmed to 256 KiB when no active leases. Checkpoint coordinator starts lanes on demand and waits asynchronously on channels (not dedicated idle threads). Do not reimplement these.
- Measure memory attribution first: managed heap, GDI objects, native allocations, committed/private vs resident memory, control handles and history model duplication. Compare cold-hidden and visible-then-hidden lifecycles.
- Prototype retirement of presentation-only controls/caches with a short grace interval only where memory attribution shows material benefit. Keep an event-driven stable UI dispatch/notification/bridge anchor. Form1 currently owns engine events, tray, bridge and torrent lifecycle; disposing the whole form would also disrupt those obligations. Do not start there.
- If necessary test lazy presentation reconstruction behind stable lifecycle controller, preserving exact job/selection state, security and UI. Stop if incremental gains cannot justify complexity. Single-digit MiB is an exploratory target, not promised. Historical 37.95 MiB and Downbound reported 9.7 MB are context only; different metrics/workloads and original competitor server unavailable.

## Batch P3 — adaptive transfer intelligence

Source facts: Pacing.cs ConnectionAdvisor uses measured throughput, adaptive probing (including downward probes retaining 95% throughput), plateau/reprobe interval, diminishing-return thresholds, hard configured/host ceilings (24), memory pressure and server throttling; response windows adapt to rate (8–128 MiB), small-file split requires observed bytes and remaining horizon. RetryPolicy honors Retry-After as a floor and uses jitter. JobRunner already integrates these decisions and bounded buffers. No transfer algorithm edit without evidence.
- Profile per-host fairness across simultaneous jobs, changing network rates, RTT vs storage bottlenecks, range-tail completion, connection churn and noisy measurement windows. Compare present controller to bounded deterministic variants on controlled fixture servers; only consider lightweight learned tuning if it materially outperforms deterministic control and retains limits, explicit user settings, safety and backoff.
- Existing tests/Vesper.Engine.Native.Qa/AdaptiveTransferChecks.cs and tools/Vesper.PerformanceProbe are starting points. Use identical payloads and independently computed hashes.

## Batch P4 — throughput

Source facts: native engine already instruments first request, host slot wait, transfer, checkpoint commit/group, disk flush, hash, recovery manifest and publish; bounded range queue and buffer budgeting exist. Inspect existing measurement results and actual phase timings before altering architecture.
- Controlled repeat pairs: small/large, one/multiple jobs, range/nonrange, fast/rate-limited, latency, throttling/retry, cancellation/resume and forced-crash recovery. Track actual completion (including integrity/finalization), CPU, peak/private memory, disk activity, responsiveness. Randomize/interleave order; report medians, spread and any noisy trials. No unverified performance percentages.
- Prioritize bottlenecks whose effect exceeds variance and has meaningful practical value. Do not alter durability or checksum contracts; preserve native browser/torrent behavior. If engine is near practical optimum, stop and document.
- Preserve compact evidence and scripts; clean only campaign-owned outputs. No third-party competitor execution.

## Handoff / promotion

Superseded by the continuation results below.

## Batch P1a — managed and Native AOT tray qualification (2026-12-13)

Resumed clean candidate `3536e7fb785305dd672a256fd31a3ec26c1d0a19`. Created separate detached baseline worktree `.scratchpad/worktrees/native-performance-baseline` at exact production `cab05c1`; only its StartupProbe Program.cs was replaced with byte-identical candidate instrumentation (SHA256 ECA8D4589C0296FB147F1602A79DF1CAB399036E755BC9BEE7D65A6530DE4129). Main and Agent A untouched.

### Compilation and functional evidence

- Managed Release focused lifecycle tests: **12 passed, 0 failed/skipped**. Both hidden/minimized pre-show restoration tests, suspension/history reconciliation, startup failure/bridge ordering, setup exit and active-download confirmation. RAMCA exec `exec_20261213_000947_2669328a`. The offline ordering tests exercise the intended invariant, not compositor output.
- StartupProbe managed build: 0 errors, 0 warnings (exec `exec_20261213_001132_7ed54e78`). Real populated dark Form1 smoke: 250 paused rows, two minutes hidden (25 samples), five successful wakes, bridge checks, private WS API working; isolated temporary profile removed (exec `exec_20261213_001158_86f7cc1a`). Managed numbers are not comparable to native.
- Both isolated Native AOT probes published with identical flags: `dotnet publish tools/Vesper.StartupProbe/Vesper.StartupProbe.csproj -c Release -r win-x64 --self-contained -p:PublishAot=true -p:PublishReadyToRun=false -p:_SuppressWinFormsTrimError=true -p:IlcSingleThreaded=true -m:1 -p:UseSharedCompilation=false --disable-build-servers -o tools/Vesper.StartupProbe/bin/agent-b-native`. Build targets retain the portable Windows thread pool policy. Expected upstream WinForms unsupported-trimming warnings (IL3053/IL3000); no new native build failure. Jobs `job_20261213_001443_461f5ed4` and `job_20261213_001658_5cbfaf25`.
- Executable hashes: baseline `45CD71AE293EBFC5ACFA6A7422432943FC3CC48EFBE85B9982B8E0AE9B6C8897`, candidate `0C7A9880E167378F7A999B770E5F770F4B0ABE8A733D1B273B14AF23155070E7`.

### Reproducible genuine tray measurements

Added performance-only `scripts/Measure-FrontierTray.ps1`: independent private seeded profile per trial, serial baseline/candidate order (optional reverse), separately recorded stdout/stderr, actual process exit, 25 hidden samples and 5 wake marker checks, external process-tree count twice, machine load snapshots, SHA256, targeted fixture cleanup. No installed app, normal registration or daily profile.

First baseline (pair-01): probe emitted success marker and all expected samples/wakes; wrapper lost exit code using PowerShell Start-Process -PassThru/Refresh, so exclude from fully qualified pairs. Preserved raw baseline log; corrected wrapper with Diagnostics.Process, retained process handle, concurrent stream drain. Exploratory first baseline settled median total WS 42.32 MiB, private WS 9.39 MiB, private commit 14.42 MiB, wake 27.87 ms.

Corrected pair-02 (candidate then baseline): both exited 0, all checks passed (RAMCA `job_20261213_002329_31e9dbf9`). Dark theme, 250 paused jobs, no active download, quiet bridge between boundary checks. Settled memory = median of hidden samples 12–24 (60–120 seconds); CPU = cumulative process CPU / elapsed, one logical-core equivalent, not normalized to machine CPU count.

| Metric | Exact source baseline | Candidate |
| --- | ---: | ---: |
| Total WS settled median MiB | 42.14 | 42.72 |
| Private WS settled median MiB | 9.57 | 10.14 |
| Private commit settled median MiB | 14.59 | 14.59 |
| Private WS settled range MiB | 9.54–10.09 | 9.75–10.17 |
| Idle CPU % of one logical core | 0.130 | 0.143 |
| Median UI update wake ms | 23.58 | 21.21 |
| Median bridge ready wake ms | 24.01 | 21.69 |
| Startup wall ready ms (single observation) | 116.42 | 145.52 |
| Final GDI / USER objects | 51 / 45 | 51 / 45 |
| Process tree early and late | probe + conhost | probe + conhost |

Raw logs and host metadata: `DOCUMENTATION/frontier-performance-evidence/pair-01-dark-populated` and `pair-02-dark-populated`. The second process is Windows conhost for the console QA executable, not a new VESPER service; this does not count packaged production helper processes. Host CPU snapshots candidate 12/29/8%, baseline 2/8/6%; Unity processes remained present and host load differed. Same-machine exploratory paired measurement, not sufficiently controlled or repeated to claim a speed improvement/regression. No frame capture in this campaign. Native build success and functional tray recovery do not demonstrate first-visible-frame correctness.

### Decisions and next work

- Production baseline already has single-digit private WS median (9.39–9.57 MiB in two observations), although sampled range crosses 10 MiB. Total WS includes resident shared/file-backed pages; private commit is ~14.4–14.6 MiB. Do not equate either with Downbound's unspecified reported 9.7 MB. Current candidate does not establish idle-memory improvement. No wholesale UI architecture rewrite justified by these observations. Attribute private commit (history/model, native controls, bitmap caches, SQLite, etc.) before new deep idle experiments; compare empty/populated and cold-hidden/visible-then-hidden. Retain security and service obligations.
- Recovered historical qualification batches 8–12: early ramp was promoted after paired paced gains; bounded scheduler was 2–3x slower, buffered writes no meaningful gain, single-stream shortcut rejected (~46.93 vs 46.90 ms), larger HTTP/2 windows/default H2 not supported by local profile. Grouped checkpoints showed ~6.8% at 20x16 MiB and inconsistent ~15.4% at 20x64 MiB but remained disabled; durability qualification needed before any reconsideration. Current EngineHost enables early ramp, not the other experimental flags. Do not rerun discarded variants without a new hypothesis. Focus P3/P4 on fresh phase attribution, concurrent-host fairness, varying latency/rate, tails and controlled checkpoint candidates where measured.
- Cleaned only this campaign's owned intermediate bin/obj outputs and PDBs: 1733.32 MiB removed; retained two runnable 42.42 MiB native probe directories for pending visual capture (hashes verified unchanged). Every temporary fixture created by the smoke/paired scripts was removed in finally. No broad cache cleanup, no agent/Unity process stop.
- **First unfinished:** capture composed frames of isolated native dark and light fresh launch and actual tray restore with populated history. The timing probe hides immediately after its UI/bridge check; use a test-only visual capture mode holding the visible fixture long enough to observe onset and settled frame, plus an external target-window-only screen/compositor recorder. Do not instrument capture during timed benchmarks or substitute DrawToBitmap. Repeat candidate and baseline when needed. Original named video not retrievable from Library title search in this session. No arbitrary production delays. Deep-idle wake visual qualification follows any genuine resource-retirement candidate. Follow P2–P4 only where evidence warrants.
- Promotion recommendation: **HOLD**, not a release blocker. No demonstrated memory/throughput gain; visual defect remains unverified. No production merge/push/install/publish. Local candidate only.

## Batch P1b — visual observation attempt and P2 memory attribution (2026-12-13)

### Visual qualification

- Initial external actual-screen observation (job `job_20261213_004006_c4a62d9d`) completed the original dark baseline tray lifecycle but produced zero eligible frames. Added a test-only `--visual-tray` / `--visual-tray-dark` mode: 900 ms visible intervals, 3 s initial hidden interval, five tray wakes with 750 ms hidden intervals. Production Form1 behavior was not changed in this batch.
- Both Native AOT probes built successfully using identical StartupProbe source (SHA256 `7c7ccb1c21789212b937b351b1136aa7112550a97a89caa5a2dfdf57d892c686`); build job `job_20261213_011505_1bc5cecc`, same publish settings as P1a.
- The four visual trials (baseline and candidate, dark and light, 250 seeded paused rows each) exited zero and all passed the tray lifecycle. Job `job_20261213_012128_95558820`. External observer captured **zero frames** in all four, rejecting respectively 793, 792, 795 and 792 samples. The recorder restricts CopyFromScreen to the isolated test process's foreground client area and checks window ownership across the crop before and after capture. It never obtained eligible geometry; exact rejection reason was not instrumented. No unrelated desktop frames were captured. No focus stealing or weakened capture guard attempted.
- Evidence: `visual-01-baseline-dark` and four `visual-02-*` directories. These contain probe lifecycle logs and empty frame manifests, **not visual evidence**. First-frame flash elimination remains unverified. A target-only capture technique that observes composition, or an owner-assisted recording, is required; DrawToBitmap/PrintWindow do not substitute for composed-frame evidence.

### Deep-idle attribution

Added probe-only `--idle-attribution-dark`, `--idle-attribution-release-dark` and `--idle-attribution-cold-dark`. `scripts/Measure-IdleAttribution.ps1` runs seven fresh processes in fixed alternating control/release order with dedicated temporary profiles, empty or 250 paused job fixtures, 25 samples at one-second intervals and five verified tray wakes per trial. Cold-hidden uses the existing real start-hidden Form1 path. Release experiment calls `BufferedGraphicsManager.Current.Invalidate()` once at sample 12 while hidden; no forced GC, working-set trim, security or production logic changes. Managed estimate is `GC.GetTotalMemory(false)`; last-collection GC heap/commit fields were zero (no recorded collection), not evidence of zero managed memory.

All seven trials and 35 wakes succeeded, including bridge checks. Job `job_20261213_012235_77459d4b`. Raw logs and machine metadata: `DOCUMENTATION/frontier-performance-evidence/idle-03-attribution`. Medians: pre = hidden samples 6–11; post = 18–24. MiB = 1048576 bytes.

| Trial | Pre private commit MiB | Post private commit MiB | Post total WS MiB | Post private WS MiB | Managed estimate MiB | Final GDI/USER | Median wake ms | First wake ms |
| --- | ---: | ---: | ---: | ---: | ---: | --- | ---: | ---: |
| Warm populated 1 | 14.39 | 14.76 | 42.59 | 9.73 | 3.85 | 51/45 | 21.69 | 21.69 |
| Release populated 1 | 14.80 | 14.63 | 42.36 | 9.50 | 3.87 | 50/45 | 21.39 | 21.64 |
| Cold populated | 14.43 | 14.39 | 40.42 | 9.91 | 3.72 | 29/26 | 19.54 | 27.82 |
| Cold empty | 11.97 | 11.95 | 37.89 | 7.65 | 2.21 | 29/26 | 22.37 | 36.82 |
| Warm empty | 12.41 | 12.39 | 39.84 | 7.91 | 2.25 | 50/44 | 22.17 | 23.15 |
| Release populated 2 | 14.16 | 14.39 | 42.32 | 9.78 | 3.87 | 50/45 | 20.12 | 24.45 |
| Warm populated 2 | 14.54 | 14.56 | 44.59 | 9.75 | 3.88 | 51/48 | 24.90 | 25.14 |

- Cold-hidden saves native presentation handles until first show, but only about 0.27 MiB private commit relative to the mean of warm populated trial medians. The history/model fixture adds about 2.45 MiB private commit comparing cold empty/populated, with a ~1.51 MiB increase in estimated managed memory. This is directional attribution, not a precise object-level allocation breakdown. Empty warm/empty cold and history cold comparisons are single trials.
- Buffer invalidation: pre-to-post commit changed -0.17 MiB and +0.22 MiB, versus +0.37 and +0.02 MiB for corresponding warm controls; the difference-in-differences changes direction. One fewer GDI object than warm populated controls does not establish material memory savings. **Reject promotion.** Existing suspension already retires expensive artwork/posters and idle transfer buffers; no evidence justifies a full UI/service separation or new grace-period timer. P2 scoped investigation concludes without a new production optimization; revisit only with concrete evidence of material private committed-memory retention under real larger histories or workloads. Do not relabel the ~38–45 MiB total WS as single-digit memory: private WS is the measured single-digit metric in most trials.
- Native executable SHA256 candidate `B41CAB625293C6D2E99DCBE4F2067C53E2C33EA05C35E67217EFB8C0314407E4`; baseline `FCEE23B2CEC75D3928E0154D0B3407A366CB4CEDE0E0D1188224EF87EE7B70F0`. Both retained under `tools/Vesper.StartupProbe/bin/agent-b-visual` in their respective worktrees for pending visual capture. Removed 1683.47 MiB of obsolete owned binaries/intermediate outputs/PDBs; each retained probe is 42.42 MiB; hashes checked unchanged. Temporary fixtures cleaned in runner finally blocks. No shared caches or other agent files touched.
- **Next:** P3/P4 controlled HTTP phase attribution and concurrent-host fairness; reconsider already disabled grouped checkpoint candidate only if measured benefit survives repeated paired tests and recovery qualification. P1 visual gate stays explicitly open; neither visual fix nor experimental buffer retirement is eligible for promotion. No new production-code changes in P1b/P2. Main/installed release unchanged.

## Batch P3a/P4a — desktop-default HTTP profiling and late-arrival fairness (2026-12-13)

Resumed clean `a488ab8`; prior P1b/P2 results already committed. No active RAMCA jobs at initial checks; Unity and other dotnet processes remained running. Work is entirely QA/profiling: only Agent B test harness, scripts and evidence modified in this batch. No transfer engine, release, browser, intelligence or desktop production changes.

### P4a — checkpoint-path comparison

Extended existing Native AOT independent-process loopback fixture with `--frontier-fast`, `--frontier-paced`, `--frontier-norange` and corresponding `-grouped` switches. Six files × 16 MiB per trial; desktop default 3 concurrent jobs, 2 jobs/host, automatic ceiling 16/job, host ceiling 24, existing early range ramp. Explicit expected SHA256 supplied to engine; engine completion includes integrity verification and publication. Independent streamed file length/digest check afterwards and database reopening verify correctness. No internet or competitor software. Only grouped-checkpoint flag varies. Pacing = 60 ms response-header delay plus 5 ms application delay per 64 KiB write (not WAN latency simulation). Non-range fixture ignores range and returns 200/Accept-Ranges:none. Completion timestamp obtained from Completed event; process CPU sampled after completion, and peak memory/worker/progress samples at ~25 ms. Non-range connections are not represented by the segmented worker counter: zero in that field does not mean zero HTTP connections, so use fixture server responses and request counts for that workload.

Native publish job `job_20261213_095608_be440954` succeeded; `dotnet publish tests/Vesper.Engine.Native.Qa/Vesper.Engine.Native.Qa.csproj -c Release -r win-x64 --self-contained -p:IlcSingleThreaded=true -m:1 -p:UseSharedCompilation=false --disable-build-servers -o tests/Vesper.Engine.Native.Qa/bin/agent-b-transfer`. SHA256 `E37FD5EF9E73D8403ED3F6B9E3C37C0702415F04FE1DD78FBA3ACFA48C6DF0F9`. Runner `scripts/Measure-FrontierTransfers.ps1` (three alternating uninstrumented pairs plus one separately traced pair per workload; tracing flushes per record and is not included in throughput medians). Job `job_20261213_095719_70397ced` exit 0; all 24 trials, 144 files and 2304 MiB useful bytes verified. Raw stdout/stderr, JSONL traces and per-trial host snapshots in `DOCUMENTATION/frontier-performance-evidence/transfer-04-checkpoints`. Shared workload was not fully controlled: host CPU snapshots varied (including concurrent development workload); observed differences are exploratory.

| Workload | Control individual wall ms | Grouped individual wall ms | Median control/grouped ms | Median control/grouped process CPU ms |
| --- | --- | --- | --- | --- |
| Fast | 431.35,420.43,377.50 | 410.75,466.44,387.58 | 420.43 / 410.75 | 406.25 / 500.00 |
| Paced | 12554.31,10989.00,10849.41 | 11411.87,12543.85,10026.58 | 10989.00 / 11411.87 | 2171.88 / 1156.25 |
| No range | 330.93,387.76,361.43 | 353.51,351.88,446.35 | 361.43 / 353.51 | 328.12 / 453.12 |

- Zero multi-job commit groups in all 24 trials, even when grouped mode enabled; asynchronous lane scheduling differs but grouping itself has not contributed. All runs issued 6 requests, exact 96 MiB useful/wire bytes; range fixtures sampled peak two connections (no additional range ramp justified for these short workloads), fixture peak two active responses for all. Uninstrumented paced shared intervals: control 1029/1030 and grouped 1018/1018 samples showed progress in both concurrent jobs. Peak private commit across uninstrumented trials about 12.6 MiB fast, 15.75 MiB paced, 11.99 MiB no-range.
- Traced control aggregate scope durations, not disjoint critical-path times (overlap/nesting possible): fast Transfer 311.50 ms, DiskFlush 135.61, CheckpointCommit 46.53, RecoveryManifest 124.88, Hash 78.32, Publish 188.61, StoreWrite 124.50; paced Transfer 18906.35 ms, DiskFlush 82.05, CheckpointCommit 20.82, RecoveryManifest 144.00, Hash 80.62, Publish 386.92; no-range Transfer 314.12 ms, DiskFlush 159.93, CheckpointCommit 48.73, RecoveryManifest 129.67, Hash 77.26, Publish 461.05. The grouped single-row commit path lacks the same CheckpointCommit scope, so its missing phase records do NOT imply zero commit overhead. These are single instrumented pairs, directional only; process I/O counters include non-disk operations. Fast-path flush/manifest/publication are worth examining only with a durability-preserving specific hypothesis; pacing dominates the slower workload.
- **Do not promote grouped checkpoints** based on these results. Default desktop concurrency did not produce batching; prior high-concurrency improvement remains historical and inconsistent. No artificial commit-delay or reduced durability cadence proposed.

### P3a — late-arriving download fairness

Added `--frontier-fairness` and `--frontier-fairness-cap4`: 64 MiB ordinary paced range-capable file, second 16 MiB same-host download submitted after nominal 1000 ms (actual recorded ~1014–1087 ms). Identical fixture, same desktop policy except conservative adaptive ceiling of 4 instead of automatic ceiling 16. Both configurations retain measurement-based ramp, independent host semaphore, integrity checking and resource limits; cap4 is a policy comparator, NOT a newly implemented algorithm. Separate native publication `job_20261213_100124_581092e9` succeeded, same flags except output `agent-b-fairness`, SHA256 `92DF3DE6D6E1A8BD554D49BD0085A8AE4347FDA186441CDFD43841595EF780C9`. Runner `scripts/Measure-FrontierFairness.ps1`, 3 alternating fresh-process pairs, job `job_20261213_100225_6ed8d108` exit 0; all 6 trials, 12 files, independent SHA256 checks and persisted completion after reopening. Evidence `transfer-05-fairness`.

| Metric | Automatic cap 16 | Conservative cap 4 |
| --- | ---: | ---: |
| Completion ms, each run | 4726.24,5415.93,5823.66 | 4793.27,5163.42,5194.45 |
| Median total ms | 5415.93 | 5163.42 |
| Median late job first body ms | 101.87 | 81.57 |
| Median late job completion ms from submission | 4370.92 | 3778.83 |
| Median CPU ms | 703.12 | 562.50 |
| Median request count | 10 | 6 |
| Median wire bytes (useful 83886080) | 85196800 | 84213760 |
| Observed peak first-job workers | 5–6 | 4 |
| Observed peak combined workers | 6–7 | 5–6 |
| Shared intervals both progressing | 130/130 | 137/137 |

Cap4 showed ~4.7% shorter median total and ~13.5% shorter median late-job completion with fewer requests and less redundant wire data, but pair 1 favored automatic; workload is one local per-response-paced origin, and host load was uneven (one cap4 pretrial snapshot 100% host CPU). No causal performance guarantee or global cap change supported. Both actively progress; no starvation observed in sampled windows, not proof of global fairness under saturation or variable bandwidth. Automatic correctly ramps only to 5–6 first-job workers, not blindly to 16. Small second job mostly uses one worker. More representative bottleneck/latency/rate-change tests would be required to justify a candidate policy. No online-learning complexity justified by present evidence.

### Cleanup and resumption

- Removed 386.19 MiB of exact owned transfer QA bin/obj outputs, including both native transfer publications, after completion. Repro scripts and raw compact evidence (230.83 KiB before ledger update) retained. Fixture roots deleted by QA finally blocks; only generated isolated payloads used. Native visual probe retained and SHA256 unchanged (`B41CAB625293C6D2E99DCBE4F2067C53E2C33EA05C35E67217EFB8C0314407E4`). No other agent/Unity/process or shared cache modification.
- Total current batch 30 Native AOT trials / 156 independently hash-verified completed files, both native builds successful, database reopen checks. No production transfer code changes, no new throughput or memory improvement claimed. No merge, push, install, publish or promotion.
- **Next unfinished:** P1 actual compositor-frame evidence remains blocked by foreground/geometry guard; retain probes for owner-assisted capture or target-window-only composition recorder. For independent P3/P4 continuation, qualify a shared bottleneck/variable rate and server backoff scenario with long range transfers, paired current-vs-conservative policy only if resource conditions are suitable. Use existing pause/reopen/crash tests for any actual durability-path candidate; current batch verified normal reopening, not abrupt crash/recovery. Do not rerun previously rejected algorithms without new evidence. Promotion recommendation HOLD.

## Batch P3b — final variable-link and server backoff qualification (2026-12-13)

Resumed clean `09978ef`. Extended the existing independent-process native QA fixture with `--frontier-shared[-cap4]` and `--frontier-backoff[-cap4]`, retaining the same 64 MiB first/16 MiB late-arriving file and desktop defaults. One shared semaphore serializes the server's writes and nominal 4/16 ms delay per 64 KiB block, alternating every two seconds; actual throughput includes scheduling and socket costs. This removes the per-response bandwidth advantage from the prior paced fixture; it is an application-level bottleneck, not WAN/TLS simulation. Backoff fixture rejects the late job's first request once with HTTP 429 and Retry-After: 1, records server-observed time to first subsequent request and asserts a 950 ms floor (50 ms tolerance). Every observed retry actually exceeded 1000 ms. Both variants verify SHA256 internally and independently, release transfer reservations, and reopen database to verify completed/hash-verified state. No production code changed.

Native publication job `job_20261213_101709_acf2d75b` succeeded with linker warnings treated as errors. Same engine QA publish flags as P3a, output `tests/Vesper.Engine.Native.Qa/bin/agent-b-final`, SHA256 `10DCB2D0A5CB2C103ECD6F58265A2D917C39055F210B67B64524FDB7C5CFA95B`. Extended `scripts/Measure-FrontierFairness.ps1` with Workload parameter; three alternating pairs per workload. Job `job_20261213_101759_22e09c9b` exit 0, all 12 trials / 24 files / 960 MiB useful payload verified. Raw logs and metadata in `transfer-06-shared` and `transfer-06-backoff`. Host CPU pretrial snapshots mostly 0–5%, one unavailable; no claim of fully isolated host.

| Metric | Shared automatic | Shared cap4 | Backoff automatic | Backoff cap4 |
| --- | ---: | ---: | ---: | ---: |
| Median wall ms | 25350.73 | 25056.05 | 24985.13 | 25074.32 |
| Median late completion ms | 10057.44 | 9995.91 | 11869.53 | 12155.41 |
| Median late first body ms | 111.83 | 110.89 | 1474.64 | 1825.59 |
| Median CPU ms | 1031.25 | 1015.62 | 968.75 | 1062.50 |
| Median requests | 13 | 11 | 8 | 8 |
| Median wire bytes (useful 83886080) | 84738048 | 84869120 | 84082688 | 84082688 |
| Peak combined sampled workers | 5 | 4 | 3 | 3 |
| Shared intervals with both progressing | 443/463 | 440/458 | 471/482 | 471/481 |
| Median sampled peak private commit MiB | 12.97 | 12.66 | 12.50 | 12.45 |

All six injected throttles recovered; retry delays 1564.00, 1648.29, 1681.50, 1361.31, 1072.87, 1823.55 ms. No starvation observed in these sampled shared windows, not a proof of general fairness. Shared-link median cap4 advantage ~1.16%, backoff cap4 ~0.36% slower; neither material nor consistent across workloads. Existing adaptive engine reduces connections on cooldown without a new policy. **Retain automatic defaults, reject global cap4 promotion.** No experimental new online learning, checkpoint delay, reduced verification or altered recovery durability. Previous experimental checkpoint/desktop conclusions unchanged.

Removed 306.67 MiB of owned transfer QA outputs after run; retained 17.06 KiB new compact evidence and the two 42.42 MiB native visual probes (SHA256 verified unchanged). Cleanup exec `exec_20261213_102341_54138fcd`. No other agent data, installation, daily profile or shared caches altered.

## Campaign closeout and promotion decision

Agent B's bounded performance investigation is **complete**. The remaining visual defect is explicitly **not qualified**: no valid compositor frames were captured in prior attempts, so the seven-line Form1 ordering/palette candidate cannot be recommended as a proven flash fix. Do not claim the defect solved. To unblock it, obtain a recording of the retained baseline and candidate native probes in an interactive foreground session, with the 250-row dark fixture and repeatable actual launch/tray restoration (or a valid target-window-only compositor recorder). Use `scripts/Capture-FrontierTray.ps1` with unique output directories and the retained `agent-b-visual/Vesper.StartupProbe.exe` paths. The script must obtain eligible frames; a successful probe exit alone is insufficient. If it still records zero frames, use an owner-assisted screen recording of the isolated test window. Light-mode comparison is secondary. No forced focus, delays or fades in production. The original user clip was unavailable in this research session.

- P1 rendering candidate: HOLD pending real visual evidence. Managed focused regression 12/12 and native lifecycle successful; no compositor proof.
- P2 idle retirement: CLOSE, reject buffer invalidation and full desktop/service rewrite; tested private WS ~7.65–10.14 MiB, private commit ~11.95–14.76 MiB; total WS materially higher. No new idle-memory gain claimed.
- P3 adaptive HTTP: CLOSE, keep present automatic ceiling, range ramp and retry policy; no generalizable benefit from cap4. Local independent fixtures only; no public internet/competitor claims.
- P4 throughput: CLOSE, keep current checkpoint path; zero actual grouped commits in desktop-default experiments. No justification to weaken disk flush, manifest or integrity semantics.
- Combined transfer batches P3a/P4a/P3b: 42 native trials, 180 independently hash-verified files, 3744 MiB useful payload, completion persisted across normal reopen. These experiments do not prove abrupt-crash recovery or full-release qualification. No fresh production engine changes requiring promotion. Existing historical native I/O issue remains outside demonstrated fixes.
- Recommend **no production promotion** of Agent B branch as a whole. If actual visual recording confirms candidate fixes the defect without regression, selectively review the small Form1 change and its regression tests from `3536e7f` for explicit promotion. Keep measurement-only scripts/docs in isolated research branch unless separately approved. No competitor benchmark or claim of beating IDM/Downbound/GD3. Production main and installed app are not modified; no merge, push, installation or release publication.
- No remaining performance task justifies another open-ended experimental cycle on the present evidence. Next concrete action, if owner elects to close the visual bug, is the foreground composition capture above. Agent A's work remains independent.

## Owner-approved integration and selected-theme initialization (2026-12-13)

Owner explicitly approved merging the Agent B research branch into local main and clarified the desired behavior: use the selected saved theme on the very first load, keep live dark/light switching unchanged. This approval supersedes the prior recommendation to keep the entire research branch isolated; it does not constitute visual proof that the Windows-composited flash has been eliminated, nor authorization to push, install or publish a release.

- Production Program already loads persisted preferences and applies the native color mode before starting Form1. The original candidate selected the form palette before InitializeComponent and restored suspended presentation before ShowFromTray. Inspection also identified hardcoded light backgrounds/foregrounds during designer initialization. Form1 now initializes its palette field directly from the supplied preferences, Form1.Designer initializes its main surfaces, text, search frame and custom controls with that palette, and DownloadGrid has an internal selected-palette/density constructor while retaining the public parameterless designer entry point. Existing ApplyAppearance/settings update path remains unchanged for live switching. No artificial startup delay, fade, theme lock or engine changes.
- New two-case managed regression test FirstShowUsesSelectedThemeAndLiveSwitchPreservesPresentation verifies both initial palettes before show and on VisibleChanged, then flips and restores the theme while the same window is open, preserving download row and selection. Existing tray, search, startup and setup-exit coverage remains. Focused Windows tests 29/29 passed, job `job_20261213_104424_706cc3f8`, execution `exec_20261213_104424_3bbbf491`.
- Final Native AOT startup probe publish succeeded, job `job_20261213_104500_35fae4dc`, with pre-existing WinForms/ILC compatibility warnings (IL3053/IL3000). Same single-worker native publish flags as prior probes, output `tools/Vesper.StartupProbe/bin/agent-b-promote`, executable SHA256 `3DB91F957A8AACB19C5C9BD0A2A8101BE7D8A1B56D37C94F21F9FAE4A3DE5175`.
- Native dark/light isolated 250-row lifecycle smoke both exited 0; all 10 wakes and bridge responses passed, job `job_20261213_104708_03a4b32b`. Raw logs `frontier-performance-evidence/theme-07-approved-integration`. This is functional qualification, not first-frame capture. No actual compositor observation in this batch; original rendering symptom remains visually unconfirmed. Retained new candidate and existing exact-source baseline for direct capture. Use candidate executable from agent-b-promote instead of superseded agent-b-visual in candidate worktree; baseline agent-b-visual unchanged.
- Removed 934.43 MiB of exclusively owned integration build intermediates, obsolete candidate and symbols, retaining new candidate 42.43 MiB (hash verified unchanged) and baseline 42.42 MiB. Cleanup exec `exec_20261213_104753_b8436a88`; temporary profiles removed. No production installation or other agent worktree touched.
- Integration decision: fast-forward local main to fully qualified research checkpoint per owner approval, preserving all reproducibility scripts, evidence, documentation and startup repair. Engine production defaults unchanged. Do not include QA executables or research logs as new runtime components. No release version bump, push, install or packaging in this assignment. Final visual confirmation remains recommended on the next actual application launch/restore; do not claim a guaranteed compositor fix without it.
