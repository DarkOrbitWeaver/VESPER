# VESPER reliability audit

Baseline `583af27`. Product fixes `7b123c9` in preview `2.0.1-aaa.74`. The failures below explain specific lost downloads. The overall failure rate on the owner's sites is unknown. The preview earns another round of real use. I would still keep another download manager available.

## Findings

### The bandwidth limiter manufactured network stalls

- **Verdict** Release-blocking correctness defect under a configured speed limit.
- **Evidence** A healthy 128 KiB loopback transfer at 64 KiB/s produced “The connection stalled. Retrying in 1 s.” on the baseline. [Read timeout](../src/Vesper.Engine/Engine/JobRunner.cs#L996)
- **Root cause** The network read timer kept running while VESPER waited on its own limiter or wrote to disk. The next read inherited the cancelled token.
- **User impact** A bandwidth cap could make a working server look unreliable.
- **Criticism** The app told the network to wait, then blamed it for waiting.
- **Fix** Disarm the timer immediately after the read. Start it again for the next read.
- **Verification** Same fixture, one request, complete file equal to the original bytes. [Regression](../tests/Vesper.Tests/EngineReliabilityTests.cs)

### A failed range request was allowed to veto a working download

- **Verdict** Compatibility defect in both the transfer engine and direct media discovery.
- **Evidence** One origin replied HTTP 400 to a request with `Range`. Another replied with a valid 206 and `Content-Range: bytes 0-0/*`. Both served the whole file on a plain GET. The baseline failed both and also rejected the direct MP4 on the first origin. [Transfer](../src/Vesper.Engine/Engine/JobRunner.cs#L292) · [Media probe](../src/Vesper.MediaResolver/Core/SecureHttpClient.cs#L449)
- **Root cause** Two independent paths used an optimistic range as their first attempt and treated unusable metadata as the origin's final answer.
- **User impact** A legitimate direct file could fail, and an already detected MP4 could disappear before the picker offered it.
- **Criticism** Range support is an optimization. Promoting it to an admission exam gave a working GET the same outcome as a dead link.
- **Fix** Fresh HTTP jobs retry an unusable initial range once as a plain GET. The media probe retries HTTP 400 once without `Range` and keeps its existing prefix read limit. Resume and observed-range identity checks still apply.
- **Verification** Both file cases completed in two requests with exact bytes. The MP4 fixture resolved from a browser candidate and was published byte-for-byte by the engine. The production media planner has a separate loopback-address guard. [Regression](../tests/Vesper.Tests/DiscoveryAndNativeOutputTests.cs)

### Some interrupted files could safely recover and VESPER refused to try

- **Verdict** Recovery defect for sequential files with a known size and no validator.
- **Evidence** The baseline kept the partial and made no second request after the loopback origin cut the first response at 60%. [Recovery decision](../src/Vesper.Engine/Engine/JobRunner.cs#L292)
- **Root cause** The validator gate ran before the existing full-response replay path could compare the saved prefix.
- **User impact** A transient disconnect required manual action even when the same full response was still available.
- **Criticism** VESPER had the byte-checking machinery and refused to use it exactly when it was needed.
- **Fix** Request one whole response at the previously bound destination and require the expected length. Compare every saved byte against that response before writing its tail. Keep the partial on mismatch.
- **Verification** The unchanged file recovered in two requests. The changed file stopped with `changed`, preserved the partial, and published nothing. [Regression](../tests/Vesper.Tests/EngineReliabilityTests.cs)

### Browser handoff confused metadata availability with file identity

- **Verdict** Compatibility defect in early interception. A separate stale QA assertion hid handoff results on previews.
- **Evidence** The old extension exited when an anonymous same-target HEAD got 403 and rejected ordinary attachments without a positive length even with a strong ETag. The preview benchmark waited for stable-build timing storage after receiving a successful native acceptance and observing zero Chrome starts. [Handoff](../extension/browser-downloads.js#L401) · [Proof](../extension/browser-downloads.js#L469) · [Timing harness](../tests/extension/chrome-native-startup.mjs#L234)
- **Root cause** The extension treated one method's refusal as universal and required size where identity and completion could be established separately. The benchmark watched the wrong diagnostic stream for the shipped preview version.
- **User impact** Chrome took over eligible downloads. The benchmark timed out even when native ownership succeeded.
- **Criticism** Requiring a byte count before trusting a strong validator imposed a rule HTTP never promised. A benchmark that reads the wrong log gives the resulting timeout a convincing disguise.
- **Fix** Permit one same-context bounded GET after an anonymous non-redirected HEAD 403. Accept strong-ETag attachments with zero or unknown length and require complete framing when native size is unknown. Read both timing streams in QA.
- **Verification** Twelve real Chromium fixture runs published exact files with zero Chrome download starts. HEAD-blocked cases took three HTTP requests. Streamed attachments took two. The zero-byte extension decision was verified with a simulated host. The benchmark relays Chrome's native port to the compiled helper through loopback and checks the desktop engine's output.

### The binary prefix was routinely decoded and discarded

- **Verdict** Measured allocation waste in the file path.
- **Evidence** Sixty-four checks of the same 128 KiB binary prefix allocated 126,679,048 bytes on .NET 10.0.15 before the change. [Prefix sniff](../src/Vesper.Engine/Http/HttpFacts.cs#L47)
- **Root cause** The check decoded the first chunk as UTF-8 even when its first meaningful byte ruled out HTML.
- **User impact** Binary downloads could allocate large temporary strings and extra decoder state before the first write. The app-wide effect depends on payload and request mix.
- **Criticism** A first-byte decision commissioned a text conversion of the whole first chunk.
- **Fix** Skip the supported BOM and whitespace in bytes and decode only plausible markup.
- **Verification** Allocation fell below 1 KiB for all 64 checks combined. Existing BOM, comments and HTML refusal cases passed. This measurement covers the allocation path alone.

### The profiler depended on a stale copy of the build graph

- **Verdict** Maintainability defect with a reproduced verification failure.
- **Evidence** The profiler failed with NETSDK1004 for Vesper.Intelligence and Vesper.MediaPlanning. Its manually maintained project list omitted both and copied restore files containing original source paths.
- **Root cause** The script reimplemented dependency discovery alongside MSBuild.
- **User impact** The project could ship performance claims without a runnable before-and-after check.
- **Criticism** The build already knows its dependencies. A second answer in PowerShell lasted until the next project reference.
- **Fix** Build and restore each revision using its own project graph. Removed the 35-line copy path. [Benchmark build](../scripts/Measure-Performance.ps1#L65)
- **Verification** The same baseline and current build both restored and compiled after the change.

## Product path and open concerns

| Area | Observed design and remaining work |
| --- | --- |
| Acceptance | Desktop Add enters engine admission directly. Page classification, HTTP(S) URL checks, path validation, and byte framing have different jobs. Blanket relaxation would invite login pages, incomplete output, or unsafe paths. Provider-specific signed URL compatibility still needs end-to-end coverage. [Admission](../src/Vesper.Engine/Engine/DownloadEngine.Commands.cs#L78) |
| Browser | A supported explicit click can be cancelled before its browser default action, then staged and accepted by native. Chrome's download event already has an item. POST, nonreplayable or single-use responses, service-worker responses, and unsupported generated downloads need browser ownership or an independently proven copy. Automatic enrollment preserves Chrome ownership there. A slow failed handoff can wait through the probe and native deadlines before replaying the click. Whether popup blocking suppresses this delayed fallback remains unverified. [Click handling](../extension/early-download-click.js) · [Chrome-owned transfers](../extension/browser-managed.js#L226) · [Chrome download events](https://developer.chrome.com/docs/extensions/reference/api/downloads#event-onCreated) · [Chrome webRequest limitations](https://developer.chrome.com/docs/extensions/reference/api/webRequest) |
| Media | The browser combines player events, request observation, evidence ranking, adapter lookup, and native plan validation. These layers can reject real playback before submission. Two live direct-file samples and one controlled MSE source passed. The authored ranking models still lack independent real-world promotion data. Verify observed-source coverage and wrong-source rates before retiring overlapping routes. [Browser source selection](../extension/background.js) · [Ranking evidence](INTELLIGENCE.md) |
| Networking | The engine pools connections, honors cooldowns, and scopes credentials to approved origins. Browser verification still costs a metadata request and a native request. Source probing and byte transfer can independently read the same prefixes. The matched benchmark shows real origin overhead on some fixtures. Profile reused response handling before adding more heuristics. [Transport](../src/Vesper.Engine/Http/HttpTransport.cs) |
| Recovery and disk | The engine writes before recording durable extents, verifies data before publication, and checks owned paths on cleanup. Controlled failures cover restart, invalid ranges and cancellation. Real VPN switches, sleep/wake, disk exhaustion, and signed-session renewal still need workstation testing. Keep the durability and ownership barriers. [Checkpointing](../src/Vesper.Engine/Engine/JobSession.cs) · [Recovery](../src/Vesper.Engine/Engine/DownloadEngine.Lifecycle.cs#L478) |
| Architecture | Keeping a second build graph was pure waste. The broader expense is fragmented ownership and acquisition across the worker, helper and desktop, plus several overlapping evidence routes and provider exceptions. The current evidence justifies removing the stale benchmark path and reusing full-response recovery. Replacing the transfer engine or the media stack needs matched output and recovery evidence. |
| Diagnostics and security | Browser observation, native staging, accepted ownership and file publication are different outcomes. Report them individually. The handoff test exposed a mismatch in observability. File-path ownership checks, redirect identity, credential scoping, private-network protection, and DRM refusal each protect a concrete boundary. [Finalization](../src/Vesper.Engine/Engine/DownloadEngine.Lifecycle.cs#L16) · [Native messaging](https://developer.chrome.com/docs/extensions/develop/concepts/native-messaging) |

## Acceptance matrix

Windows build 26300, .NET 10.0.15, Node 24.22.3, Chrome 158. The regular suite ran 2,230 .NET passes with 10 opt-in skips and passed the extension suite before the last prefix check and empty-file regression. Focused runs on those changes passed. The native suite exercises loopback HTTP, disk writes, and SQLite. Many resolver and extension tests use fake HTTP or Chrome APIs and establish decision behavior within those fixtures. The browser tests below used a fresh isolated profile and a relay in place of installed native registration.

| Case | Result | Evidence or remaining gap |
| --- | --- | --- |
| Ordinary and small files | Verified success | Loopback engine, 256 KiB browser downloads, direct browser capture and byte checks. Empty handoff has simulated coverage. |
| Large files and sustained parallel download | Verified success on loopback | The profiler downloads and verifies 96 MiB test files. Multi-gigabyte real network behavior remains unverified. |
| Redirects | Verified success | Engine loopback and browser-independent benchmark produced exact bytes. Redirect loops refused. |
| Unknown size | Verified success | Framed body and strong-ETag attachment. Close-delimited body without proof remains unverified by the engine and unpublished. |
| Authenticated file and media | Partial support | Controlled cookies, credentials and consented origin scope passed. Installed signed-in Chrome flows remain unverified. |
| Temporary signed links | Partial support | Controlled expiration, refreshed links and handoff decisions. Real one-time URLs and cross-site CDN session compatibility remain unverified. |
| Range refusal or no range support | Verified success | Plain GET fallback and byte-exact output. Invalid extents still refused. |
| Interruptions and restart | Verified success on fixtures | Range resume, known-size full replay, changed-prefix refusal and restart recovery. Physical sleep, VPN and disk-full recovery remain unverified as a combined workstation flow. |
| Browser preemption | Verified success on eligible fixtures | Chrome reported zero download starts in 12 runs. 42–698 ms from click to first native body read across the mixed timing scenarios. Installed native host registration remains unverified. |
| JavaScript and POST | Partial support | A delayed script-generated anchor took the native path. Arbitrary scripts, POST and one-use results cannot be assumed replayable. |
| Direct media and Butterfly | Verified success on two public URLs | Clicked Butterfly on playing MDN MP4 and WebM. Published size and SHA-256 independently matched both originals. |
| HLS, DASH and separate audio/video | Verified success on controlled media, plus one public separate-track case | Network and disk fixtures cover fragments, merged output, interrupts, and protected or malformed inputs. The live YouTube first-upload case published a 542,981-byte AV1/AAC MP4 through the production resolver and native merger. VESPER's track validation passed. Independent decoding and representative live HLS/DASH coverage remain unverified. |
| Blob and worker-backed media | Partial support | Chrome retained MSE fixture published two tracks and matched all 125 original sample payloads. Browser-generated Blob has lower-layer coverage. Opaque worker handles and arbitrary playback have no general replay guarantee. |
| Extension reconnect | Partial support | Controlled Chrome showed cold reconnect and warm session use. Worker suspension with pending ownership and installed registration remain unverified. |
| Cancellation and cleanup | Verified success on fixtures | Active transfer stops before removal. Replaced files and unproven paths kept. |
| Invalid and protected content | Verified safe refusal on fixtures | Invalid ranges, HTML instead of payload, URL/path safety and protected media. DRM is an external limitation for clear-file download. |

## Competitor evidence

The matched CLI run used the repository's 337,757-byte loopback fixture and three alternating runs per case. VESPER produced exact output on 21/21 attempts. yt-dlp 2026.11.23 produced exact output on 18/21 and declined the fixture's custom structured-JSON page. The direct-URL medians were 775 ms and 1,605 ms respectively. On the HTML5 page, VESPER recorded 731 ms, three requests and 599,992 bytes sent by the origin. yt-dlp recorded 2,176 ms, two requests and 337,848 bytes sent by the origin. These figures capture startup and origin-side fixture counters, with limited relevance to real-network speed, supported sites or desktop responsiveness. Its HTTP implementation validates Content-Range before resuming and can restart a full file when the server ignores ranges. [yt-dlp documentation](https://github.com/yt-dlp/yt-dlp) · [HTTP downloader source](https://github.com/yt-dlp/yt-dlp/blob/master/yt_dlp/downloader/http.py)

| Competitor | Verified source evidence |
| --- | --- |
| IDM | Official docs describe browser click takeover, configurable file types and integration troubleshooting. No matched desktop run or evidence of proprietary internals. [IDM manual](https://www.internetdownloadmanager.com/support/using_idm/starting.html) |
| FDM | Official docs describe resuming, per-download connections, and traffic controls. The historical owner comparison remains unreplicated. [FDM features](https://www.freedownloadmanager.org/features.htm) |
| AB Download Manager | Its desktop integration exposes a documented local REST interface. VESPER uses Chrome native messaging and a named pipe. Replacing the transport would change the trust boundary and needs concrete reliability evidence. No matched run here. [Desktop integration API](https://github.com/amir1376/ab-download-manager/blob/master/REST-API.yml) · [Browser integration](https://github.com/amir1376/ab-download-manager-browser-integration) |
| Ghost Downloader 3 | Public implementation and CLI. No matched run or evidence of a speed or memory lead. [GD3 source](https://github.com/XiaoYouChR/Ghost-Downloader-3) |
| MDM | The name “Modern Download Manager” remains unconfirmed. Mister Download Manager uses MDM and publishes an extension and its own benchmark. No matched comparison. [Mister Download Manager](https://misterdownloadmanager.com/) |
| aria2 | Official documentation exposes independent controls for concurrent files, per-file splits, minimum split size, retries and verified continuation. A useful comparison point for connection policy. No measured engine replacement case here. [aria2 manual](https://aria2.github.io/manual/en/html/aria2c.html) |

## Desktop measurements

The repaired profiler compared `583af27` with `429df39` using isolated desktop instances, five window-start samples per revision, ten seconds of idle sampling per revision, and three alternating invocations of the transfer and remux benchmarks. The overall performance gate failed.

| Metric | Baseline | Preview | Gate |
| --- | ---: | ---: | --- |
| Median time to window handle | 402.44 ms | 381.02 ms | Pass |
| Idle private memory | 20.89 MiB | 21.21 MiB | Pass |
| Idle CPU | 0.013% | 0.000% | Pass |
| 10,000-row grid draw p95 | 5.07 ms | 6.42 ms | Fail |
| 16 KiB direct download median | 32.72 ms | 34.04 ms | Pass |
| 96 MiB loopback throughput, 1 connection | 183.05 MiB/s | 168.12 MiB/s | Fail |
| 96 MiB loopback throughput, up to 4 connections | 194.25 MiB/s | 177.07 MiB/s | Fail |
| HLS merge median | 98.23 ms | 100.79 ms | Pass |
| DASH merge median | 93.04 ms | 97.87 ms | Fail |

The isolated throughput repeat alternated revisions across three invocations apiece, with 15 samples per revision and connection limit. The pooled medians were 183.03 to 187.38 MiB/s for one connection and 190.06 to 189.88 MiB/s for four. The original throughput drops did not reproduce. Three isolated grid runs gave a median draw p95 of 5.30 ms before and 4.99 ms after, with one preview run at 6.95 ms. DASH elapsed medians across the three repeated invocations were 98.23 ms and 97.43 ms. DASH validation still exceeded the 5% threshold, moving from 1.048 ms to 1.131 ms. The full comparison remains a failed gate, and the differences remain unattributed. The window measurement is handle availability. First paint and long-duration idle behavior remain unverified.

Local raw artifacts are under `release/reality-check/`, `release/test-results/`, and `release/performance-20261203-123834/`. The unsigned installer is `release/setup-2.0.1-aaa.74/VESPER-Setup.exe`. Its embedded payload and the setup checksum were verified. Installation and registration with the owner's Chrome profile remain unverified.
