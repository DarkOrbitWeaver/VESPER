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

First unfinished action: P1 focused managed tests and paired native qualification once safe resource headroom exists. No runtime results, frame capture, throughput gains or idle savings claimed yet. No full-build, release or integration qualification. Promotion recommendation: **hold** pending evidence. Candidate branch local only.
