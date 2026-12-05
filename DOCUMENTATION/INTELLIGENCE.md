# VESPER Intelligence

## Goal

Find the intended file or media program even when a site's presentation changes. Use provider adapters as specialist evidence, not as the only route. Keep inference portable, local, bounded, inspectable and replaceable. Intelligence must not be able to authorize a download, bypass protection or compromise file ownership.

## Components and current implementation

| Layer | Source | Responsibility |
|---|---|---|
| Player/control intent | extension/vesper-intelligence.js, vesper-control-evidence.js | Pure bounded facts, ranking, explicit abstention, control relationships and batch intent |
| Browser observation | extension/content.js, media-source-witness.js, player-source.js | Observe actual playback, generation changes, document scope, MSE provenance and user interaction |
| Source association | extension/media-evidence.js, background.js | Rank independently verified sources; ambiguous sources require a selection |
| Structured discovery | src/Vesper.MediaResolver/Discovery/PlayerConfigDiscovery.cs, PageScanner.cs, CandidateProcessor.cs | Bounded declared player configuration, generic extraction, protocol/format verification |
| Specialist knowledge | src/Vesper.MediaResolver/Extractors | Provider identities, metadata, known API and stream semantics |
| Acquisition | src/Vesper.Engine, Vesper.MediaPlanning, extension/browser-downloads.js | Validate transfer plan and actual bytes; preserve ownership; recover safely |

The new player model has versioned feature names, independent weights and a decision margin. Its default weights are an authored baseline, not a trained neural model or a calibrated probability. `createPlayerRanker({version:1,weights,margin})` accepts a validated independent model; `playerFeatures` exposes the exact feature transformation used at runtime. The browser supplies facts only. The model cannot perform network calls, modify the DOM or trigger actions.

The configuration discovery component tolerates common structural changes but still understands a bounded vocabulary of player and source concepts. It does not evaluate arbitrary JavaScript, crawl every URL, or combine unrelated source groups.

## Implemented subsystem (v2)

| Module | Responsibility |
|---|---|
| extension/vesper-inference.js, src/Vesper.Intelligence/RankingModel.cs | Versioned feature schemas (`vesper.player-intent/2`, `vesper.source-association/1`), validated `vesper.model/1` artifacts with checksums, sign constraints, safety vetoes, missing-evidence robustness, calibrated confidence, abstention and baseline fallback |
| extension/vesper-evidence-graph.js | Bounded program-identity graph scoped by document, player and source generation; actual picker verdict with execution context, resource, URL-witness artifact and acquisition hypotheses; signed-URL expiry; strong-validator interchangeability. A worker handle is opaque, not a proven worker-resource link. |
| extension/vesper-planner.js | Bounded acquisition route planner, ownership route contract and prefetch governor |
| extension/vesper-model.js, intelligence/models | Shipped model artifacts, history for rollback, unpromoted candidates |
| src/Vesper.Intelligence/SourceEvidence.cs | Source evidence, verification-budget ordering used by GenericAdapter, resource compatibility |

Train, evaluate, promote and roll back with `scripts/train-intelligence.mjs` (`fit`, `review`, `promote`, `rollback`, `verify`); the controlled corpus and adapter-knowledge distillation live in `tools/intelligence`. The shipped models are conservative baselines (authored weights, validation-chosen thresholds) because independent real-world labels do not yet meet the promotion coverage gates; `promote` refuses synthetic-only candidates. See VESPER_INTELLIGENCE_COMPLETE_IMPLEMENTATION.md.

Run `node scripts/train-intelligence.mjs review <reviewed-corpus.json>` before fitting or promoting to see independent-label coverage, missing chosen/ambiguous cases, missing site families, and active-model metrics on reviewed validation and holdout data. The report is read-only. Each independently reviewed row needs opaque stable caseId, programId and sessionId. Count one case per program per model schema; alternate encodings and repeated captures are not independent programs. Sessions and site families cannot cross partitions. The reviewer must independently establish labels and group related cases; IDs cannot certify provenance. Promotion requires measured holdout improvement without precision or recall regression, no newly wrong decisive selections, and no site-family recall regression. Reports include case-level 95% Wilson intervals, family-macro metrics, calibration coverage and a deterministic paired family-bootstrap recall interval. These intervals are descriptive, not population guarantees; 200 correct decisions out of 200 are not sufficient to establish 99% precision with 95% confidence. Calibration-only promotion requires confidence coverage of every unambiguous case. No model has been promoted on independent real data.

## Offline learning, not production self-modification

`scripts/train-player-intent.mjs` fits a small pairwise logistic ranking model to labeled pages. Separate train, validation and untouched holdout partitions must have disjoint site-family identifiers. Validation selects the margin; the holdout compares the candidate with the baseline. The script produces a candidate report, never overwrites a bundled model and never deploys it.

Example command (all inputs are independently labeled JSON arrays; use Git-ignored release/qa-* output):

```
node scripts/train-player-intent.mjs train.json validation.json holdout.json candidate.json
```

Each case has a stable site-family group, a chosen ephemeral candidate ID or null for ambiguity, and bounded numerical/boolean player facts. Required candidate fields: id, area, visibleFraction, playing, ready, progressed, controls, muted, incidentalLoop, interacted, incumbent. Do not record signed URLs, cookies, authorization, private text or persistent user identifiers.

Adapter results are useful as weak teachers: extract the expected program ID, source relationships, known format combinations and verified outcomes. They are not automatically correct labels. Actual user-selected player identity, independently observed provenance, decoded media, byte comparison and manual review determine ground truth. Group all variations of the same site or fixture family in the same partition, including mirrors and structural mutations. Keep a later time-based holdout for site changes. For promotion, assign every independently verified or user-reviewed case a unique opaque `caseId` (8–80 ASCII letters, digits, underscores or hyphens) stable across copies. Duplicate IDs across or within partitions are rejected; IDs do not certify ground truth, and the operator must independently review and deduplicate observations.

The training implementation has been exercised against synthetic fixtures and 54 controlled browser observations. These are not an independent public-site label set.

The opt-in public reference collector (`node tools/intelligence/collect-public-reference.mjs <isolated-chrome.exe> <new-output.json> [public-manifest.json]`) uses a new Chrome profile and per-case browser contexts. A manifest predeclares the exact public resource. A label requires a unique current media element, actual playback progress, and an observed successful media response. It persists separate sanitized observations, reference labels, and inference decisions, plus manifest, feature schema, graph and model hashes. Direct public samples only validate this narrow reference path; inaccessible/opaque cases remain unlabelled. An optional explicit public manifest can include probe-only cases without creating labels. Do not use private URLs, credentials or a personal profile. The default manifest is intentionally small; it cannot meet the release promotion threshold. No model is promoted by the collector. Acquisition outcomes and measured delivery speeds inform route ordering locally; they do not turn unverified player choices into training labels. A production learned model requires enough independent real labels, measured holdout improvement, regression checks, and explicit release review. Runtime never retrains itself or downloads executable model code.

## Roadmap and release gates

1. **Collect and label**: document/frame/generation-scoped evidence, actual target identity, structured sources, independent media facts, user gesture, final ownership and result. Create public/consented fixtures; no normal browser profile instrumentation. Store only bounded, redacted features and reproducible public case references.
2. **Generalize**: add generic DOM/JSON/accessibility relationships; model negative evidence, multiple players, stale generations, nested frames, delayed controls, and independent source proofs. Keep one reusable policy rather than provider-specific ranking branches.
3. **Plan and verify**: choose bounded candidate acquisition routes; independently verify selected identity, file/stream compatibility and permissions. Use adapters as specialist providers or fallback. Expired/failed sources go through existing recovery state machines, never a blind retry.
4. **Learn and compare**: fit lightweight local candidate models offline, compare to the baseline and adapters on disjoint site families. Promote only after holdout improvement without integrity or latency regressions. Keep a versioned rollback model.
5. **Scale QA**: public direct files and downloads, content-disposition/redirects/ranges/countdowns, HLS/DASH/HTTP, selected audio/subtitles/clips, feeds and reused players, blob/MSE/authorized session paths, negative/protected cases, crash/restart, app and extension together. Preserve real failures and rerun after remediation. Include novel site families, not just permutations of known fixtures.
6. **Benchmark and ship**: use matched eligible tasks against IDM, FDM, MDM and yt-dlp; compare coverage, correct native acquisition, output integrity, latency and resource use. Do not declare a competitor surpassed without measured evidence.

Proposed release acceptance targets (not measured current percentages):

| Metric | Target and denominator |
|---|---|
| Ordinary native interception | At least 99% of eligible actual user-initiated attachment/download cases; Chrome-owned completions remain misses |
| Clear supported media | At least 95% correct native publication on independent eligible cases, including requested output semantics |
| Decisive player intent | At least 99% correct decisive selections, at least 95% recall on unambiguous labeled cases; ambiguity decisions counted separately |
| Integrity and ownership | Zero observed wrong-file publications, silent truncations, duplicate ownership, unauthorized actions, credential leaks or lost Chrome downloads |
| Crash recovery | Every supported fault point passes byte/identity/ownership recovery checks; distinguish safe attention from automatic recovery |

Require at least 200 independent real eligible inputs per ordinary-file and clear-media track, stratified by mechanism and site family, with actual registered browser-to-native handoff in the test population. Include sample counts and uncertainty. Do not exclude a failed supported case simply because the implementation missed it. Report unavailable/refused/protected/ambiguous cases separately with the reason; never convert safe refusals into successful downloads. Tests of parser or decision variants are useful but not substitutes for real independent inputs.

Before promoting a model, require no new safety violations, meaningful recall at the required precision, no regressions in exact identity cases, bounded CPU/memory, and real browser integration. Compare matched source/output requests, not marketing claims.

## Limits

No browser observer can guarantee universal success. Unavailable servers, DRM, one-use responses, protected content, signed-session constraints, unknown codecs, and ambiguous user intent are fundamentally different from resolvable code bugs. The engine should recognize these limitations, preserve the working browser path and report truthful outcomes.

No new GPU, paid model, external API, runtime Python/Node dependency, remote inference, telemetry, or bundled yt-dlp is required for this architecture. Keep the existing native Windows app and MV3 extension.

## Acquisition timeline (aaa.32 development checkpoint)

The existing browser diagnostics queue now records explicit media resolution/submission observations and early HTTP acceptance, in addition to failures. Each explicit picker case has an opaque random case ID, with distinct attempt IDs for lookup, source selection and submission. Same-player refresh retains the case when the target binding remains identical. Chrome miss decisions retain an anonymous case ID across service-worker suspension and link subsequent terminal observations by exact Chrome item ID and start time. The initial early-click-to-Chrome association is best-effort, not identity proof.

The existing SQLite events table has an append-only schema migration: event ID, case ID and attempt ID are indexed separately from the native job ID. Browser event retries are idempotent, including already-ingested legacy records. A case timeline includes its browser observations and native events for linked job IDs. Existing log retention remains bounded. The support archive includes schema-versioned `acquisition-events.json`; raw native detail is omitted from the structured export to limit exposure of local filenames. The existing human-readable log remains available.

Resolution success, accepted submission, and verified delivery are distinct. This checkpoint does not establish a verified player/source training label, and the new observations must not be automatically promoted as one.

### aaa.33 extension

Browser-copy receipts and failures now correlate Blob, retained MSE, worker fetch and generated-file copies to cases and distinct attempts. Smart Select generated-file batches share a case across individual attempts. Smart Select review and direct context submissions are also observed. SQLite schema 14 stores explicit outcome code, stage and type; support export schema 2 adds the earliest observed case-specific failure and linked native job IDs. A native run completion is not independent evidence of correct player identity. Older events without structured fields remain unclassified; shared or unowned native rows remain inspectable separately and are not silently attributed to a specific case. Uncertain finishes and cancellation are distinct; diagnostics cannot authorize a retry.

Resolver results are finalized before route selection; unusable or expired results no longer suppress permitted fallback, while access/security refusals remain terminal. The remaining work includes authoritative case propagation through all native paths (especially managed/recovery), a unified route coordinator, adapter health, and verified learning eligibility. No model promotion, real-site coverage claim or V-01/V-06 completion.

### aaa.34 extension

Optional paired acquisition case/attempt identifiers now travel through native submission, media selection, browser-body begin/finish/abort, early capture stage/accept/status, managed browser connections, and persisted pending retries. New native HTTP/media and browser-body admissions atomically record the case-to-job link alongside the job and submission claim. Receipt replay is idempotent; staging is not acceptance, and browser-managed completion is not a native transfer. Correlation is diagnostic context, never authorization or proof of source identity. Shared anonymous lookup results are not arbitrarily assigned to one caller.

The planner separates structural discovery misses from access refusal and expiry. A negative adapter-health observation requires an independently usable alternative, not merely an ambiguous timing match. Receipt deduplication is bounded and salted; transport history also deduplicates exact unknown-program resources. Uncertain ownership requires reconciliation before another acquisition. The authored models remain unchanged; no independent-label or representative real-site gate is waived.

### Shared acquisition recovery (aaa.38)

The existing planner now executes bounded independent evidence routes for service-worker-controlled playback, rather than a separate terminal branch. Exact playback witnesses take precedence over specialist page lookup; structural misses permit another eligible route, while access, protection, rate limits and unavailable native helpers remain terminal. The same independent verifier handles ordinary opaque worker and single object players on unfamiliar sites. Timing-only candidates remain unconfirmed choices, even if their metadata matches; signed resources require existing scoped authorization and exact verification, never replay of controlled HTTP bytes. Current document/player/generation and resource receipts are rechecked at selection and submission.

### Temporary comparative training

`node scripts/train-intelligence.mjs fit-reference <observation.json>...` accepts normalized outcome files from comparison tools such as GD3 and from independent output checkers. Keep the tools, fixtures, raw reports and observations in a disposable directory. The command writes the candidate models and a digest-only provenance report to an OS temporary directory. VESPER's runtime uses its existing native and browser components.

Each file has format `vesper.reference-teacher/1`, a tool and version identifier, and a player or source array. Each row includes an opaque program ID and family group, the chosen ID, and the same competing candidates and bounded numeric or Boolean facts that VESPER sees. Use `reviewed-player` evidence for player intent and `matched-bytes` or `decoded-tracks` for a source tied to that program. Keep raw URLs, cookies, account identifiers, page text and library code out of the observation files. A tool reporting a format or starting a job is insufficient evidence.

The fitter treats these observations as weak training labels. It deduplicates by program within each model, keeps teacher rows out of validation and holdout, and writes the tool versions and input digests alongside the candidate. Production promotion still uses independently reviewed holdout evidence. **Experimental E10. Refer to E14 before collecting from any new user profile or expanding data scope.**

Reusable address knowledge (nested typed stream objects, bitrate entries and CDN mirror lists) is part of the generic JSON scanner, not a TikTok-only patch. After a specialist structural SourceChanged failure, a bounded exact-program scan may reuse the already fetched same-origin page. Only a unique structured response record containing the requested exact program ID (not URL affinity, title or matching duration) qualifies; page-wide HTML, arbitrary scripts, embeds and neighboring items cannot substitute. The generic reply reports the independently matched post ID. If no such record exists, preserve the specialist failure.

Independent verification now records salted, deduplicated transport-shape outcomes in the existing bounded experience store. This is reusable probe-viability learning across sites, not program identity or successful file delivery. History may reorder weak candidates within the same bounded verification budget; it cannot admit sources, bypass policy, or confirm a player. Negative observations require a structural miss and a usable alternative, never an access or expiry failure. The shipped supervised ranking models remain unchanged and require independently labeled holdout evidence before promotion.

### Controlled direct and sliced playback (aaa.39)

A service worker controller alone no longer prevents exact-post discovery for an explicitly selected single HTTP player. Independently resolving the post does not replay the player URL. The controlled direct rendition route requires a current same-document/frame network observation for the exact player URL, positive native playback compatibility checks, a single player and explicit source confirmation. It does not assert equality with potentially transformed playback bytes; no automatic takeover, passive probe or cross-player substitution is permitted. Single object/worker playback can consider canonical candidates from recent byte-sliced responses under the existing bounded verification budget; every selected slice receipt is rechecked. Unknown workers, incomplete tracks and protected media still abstain. SPA navigation rechecks player attachment immediately and once after layout settles, including loaded paused players.

Ghost-inspired sample attribution now compares all distinctive MP4 payload samples in order (maximum eight); an isolated shared final payload cannot identify a multi-payload response. These are bounded path hints, not whole-byte proof. No raw packet sniffer, debugger permission or worker-script injection is added. Development diagnostics include candidate shape and eligibility for scoped responses.

The CPU-only controlled run (seed 20261129, 48 cases per lineage, four lineages per archetype) generated 5,052 cases: 3,132 player and 1,920 source cases. Held-out player candidate decisive precision 99.58%, unambiguous recall 92.45%; source candidate 100% / 94.53%. Both candidates fail promotion gates (including independent real data); active models are unchanged. Synthetic and adapter-weak labels are not real-site evidence. The new `merge-reviewed` command merges independently reviewed campaigns into a separate corpus, strips unrelated raw observation fields, deduplicates identical case rows and rejects conflicting cases, repeated programs, weak labels and cross-partition family/session leakage. It does not infer labels from logs or grant promotion. Run `node scripts/train-intelligence.mjs merge-reviewed release/qa-intelligence/combined.json campaign1.json campaign2.json` followed by `review` and, only when coverage is ready, `fit-reviewed`. Keep collected data local and do not treat the number of generated cases as independent live coverage.

### Finite open playback and binary range discovery (aaa.40)

Complete, finite MSE playback may be exported before endOfStream only when the current MediaSource duration agrees with the player, all active tracks are fully buffered, no buffer is updating, and the existing immutable snapshot guards hold. The bridge requires native acknowledgement of the expected playback duration; older helpers cannot silently accept it. Native merge checks decoded track sample durations and continuity before publishing; incomplete snapshots retain their bytes and need attention. Dedicated-worker handles remain opaque to window hooks. No new debugger permission or arbitrary worker injection is used.

Watched media contexts retain at most eight generic binary range observations within the existing bounded source list. Explicit byte slices can identify a canonical candidate, not the playback identity. Extensionless MP4/WebM ranges require exact HTTP representation checks, strong validators, recognizable bounded container metadata, compatible tracks and existing source confirmation rules. Generic binary whole responses are not treated as verified media merely because of MIME. The 10,044-case controlled CPU campaign (seed 20261130, 96 cases per lineage, four lineages per archetype) produced held-out player decisive precision 99.08% and recall 91.02% (calibrated baseline 99.02% / 85.81%); source 100% / 92.06%, equal to its calibrated baseline. Neither candidate passes all promotion gates. Isolated Chrome collected 54 controlled player observations and verified 18 singleton public playback references; those singleton observations do not supply independent competitive labels. Shipped models unchanged. Artifacts: release/qa-intelligence-aaa40/.

### Development trace (aaa.36)

Development builds (`-aaa.`) append browser diagnostics, native bridge observations, atomic admissions, native log events and job-state/reason/retry transitions to one local native JSONL file, `%LOCALAPPDATA%/VESPER/development-trace.jsonl`. Production builds do not enable this trace. The existing SQLite operational state and bounded extension retry buffer remain internal, not separate development evidence sources. Browser timing is relayed through the same diagnostic queue in development builds. Entries are scrubbed, correlated by case/attempt/job where available, and marked `trainingEligible: false`. Schema 2 adds process-session identity, a monotonic writer sequence, original and receipt timestamps, and explicit overflow observations. A bounded asynchronous native writer batches disk writes off transfer threads; stable builds do not allocate the writer. The existing lightweight operational event log and support export remain available; development-mode export also includes complete, flushed trace records if the file is available, while production export excludes old development files. Explicit picker traces cover input, candidate filtering, cache decisions, playback compatibility, worker ambiguity, adapter route/finalization, and browser-body fallback; interception records ownership decisions and native acceptance; HTTP traces record sanitized headers, range metadata, status, redirects and protocol fallback; HLS records playlist, segment and track-validation evidence. These observations intentionally omit credentials and payloads, and shared/cache-only requests can lack a unique case association. No per-byte logging. Do not log raw cookies, authorization, signed query strings, payload bytes or arbitrary page contents. Diagnostic write errors must not abort a transfer. Trace entries are observations, not root-cause proof; an independently verified reproduction and fix with a regression result is required before promoting an observation to training data. Retain distinct recovered failures, unresolved failures, interception misses and unsupported/intentional abstentions. Extend coverage for missing Butterfly placement and legacy recovery rather than assuming all failures are observable.
