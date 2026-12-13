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
