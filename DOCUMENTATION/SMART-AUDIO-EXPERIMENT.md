# Smart audio experiment — candidate for AAA.102

Base: main at 0e7c00a; existing version remains 2.0.14-aaa.100. No commit, push, installer, or installed extension update authorized in this experiment.

## Implemented

- Chrome-local `vesperSmartAudio` preference; explicit true enables generic hidden-audio discovery. Existing native/explicitly bound audio remains unchanged.
- Event-driven admission for connected hidden audio with a recent trusted control gesture, audible finite playback, duration >= 8 s, no protected/ad context, and no competing active audio at admission.
- Presentation uses the existing butterfly and live player generation. The inferred control is geometry, not source authorization. Source/page changes and disabling the preference invalidate the inferred anchor.
- Existing native acquisition, source verification, browser-body and retained MSE transport are unchanged.

## Evidence (2026-12-15)

- Existing extension tests: 966/966 (exec_20261215_165437_b2e0ea6d).
- New smart-audio policy tests: 4/4 (exec_20261215_165519_8c5da551).
- Isolated real Chrome fixture: default off, late audio, hidden player, reused player, control handoff and live disable passed (exec_20261215_165649_5812f78b).
- Public Suno qualification: both V6-MINI songs played and presented the butterfly. Both V6 Preview pages resolved but their Play buttons were obscured in the isolated viewport; no playback qualification.
- Suno MINI qRbSUj8s8OvdkJnl: 224 s, blob MediaSource, audio/mp4 initialization present, 410098 retained/appended bytes at first inspection, incomplete, zero bound resource paths.
- Suno MINI KOUbZTbzH7ZUP09Y: 270.36 s, blob MediaSource, audio/mp4 initialization present, 443310 retained/appended bytes, incomplete, zero bound resource paths.
- Both exposed a separate 0.096 s paused audio element and MP3/MP4 network responses. Finite local Blob inspection returned null, as expected for MediaSource. No download completion claimed. Raw probe: exec_20261215_170145_edf2bdcf lines 5–6.

## Remaining qualification / next action

1. Run actual picker discovery against the two playable public tracks with isolated native host/desktop; verify whether existing exact-payload/duration matching resolves a complete source. Do not trust a coincident audio response just because it is the only recent candidate.
2. Exercise audio-only retained MSE copy with full coverage, verify output duration/container and byte provenance. If Suno retains only an initial window, investigate independently verified network audio first; do not weaken completeness or DRM/refusal checks.
3. Test signed-in creation workspace in an authorized browser, switching songs with no reload. Preview pages remain unqualified. Detached players/Web Audio are not supported by this experimental discovery path; evaluate evidence before adding a new bridge.
4. Measure detection latency and idle overhead, run native AOT regression where appropriate. No backend changes were made, no native transfer acceptance was executed.
5. Release/AAA.102 remains blocked pending acquisition qualification.

## Reproduction

```powershell
node --test tests/extension/*.test.mjs
$env:CHROME_PATH='C:\Program Files\Google\Chrome\Application\chrome.exe'
$env:VESPER_SMART_AUDIO_TEST='1'
node tests/extension/chrome-owned-smoke.mjs
# Optional live public Suno diagnostics; no installed host used:
$env:VESPER_SMART_AUDIO_PUBLIC='1'
node tests/extension/chrome-owned-smoke.mjs
```

## Acquisition and artwork follow-up (2026-12-15)

- Audio-only retained MediaSource fixture: real Chrome → isolated Native AOT helper → desktop engine → M4A; 48/48 encoded samples byte-identical, one audio track. Input 9544 bytes, output 9151 bytes. Passed exec_20261215_173043_81ebdd50. The short isolated TEMP path avoids Chrome LevelDB failures under the long RAMCA path.
- Native engine audio conversion, artwork and browser-body tests: 71/71 (exec_20261215_174158_d8a0d000). Full extension suite: 972/972 before final metadata normalization; focused revised smart-audio tests: 6/6 (exec_20261215_174459_0e1aee52).
- Added standard Media Session and exact song-page artwork presentation, square audio thumbnail and music-note fallback, audio-specific unavailable/incomplete-buffer messaging. Existing compatible M4A/native format selection retained; no forced transcoding. Picker artwork is presentation only, not proof of source or a claim of embedded artwork.
- Live public acquisition QA: both playable MINI songs reached the picker and exact native discovery, but neither resolved a verified downloadable source (0/2). No submission was made. Reports in ignored release/smart-audio-qa/public-669c362cda1b4800bc99a8a961bf8ef5.json and public-5d26717938db47868f82b3e345da4333.json. Separate short silent audio was not accepted as the track.
- For one observed CDN candidate, the response declared audio/mp4 but lacked recognizable MP4 structure in the inspected prefix and did not match any of the four playback fingerprints. This is not proof of a specific protection scheme. Do not bypass access/protection or weaken identity/completeness checks. Initial clear MSE buffers were incomplete; full-track publication remains unverified.
- Both live picker checks showed a 41x41 placeholder rather than actual song artwork. Final metadata identity normalization passes focused tests but is not yet qualified on the real site.

### Next gate

Use the signed-in owner's authorized creation workspace; qualify a verified download or permitted complete clear-buffer copy, exact song changes and actual title/artwork in the picker. Validate completeness/duration and output metadata before calling it a release. Run full regression/native desktop AOT and installer checks only after acquisition passes. No version change, commit, push or installer publication. AAA.102 remains blocked.

## Extension polish and multi-player qualification (2026-12-15, 18:13)

- Normal popup simplified; diagnostics and connection test moved to extension Options; desktop Browser settings control the default-off developer diagnostics flag. Session permissions and late recovery remain per browser profile in Options. Normal popup does not initiate native messaging. Legacy hello JSON unchanged when developer flag is false.
- Frame visibility inherits the authoritative top-level hostname from the extension background. Unknown nested scope fails closed. Re-evaluate on visibility/pageshow; do not infer permissions from the iframe URL.
- Smart audio opt-in now supports multiple independent visible perches using the existing scheduler, shared overlay and existing picker. Secondary art rests statically; cap 24 visible secondary perches. Trusted gesture, generation, source, page and anchor checks remain. Existing main-video ranking retained. One picker per document; cross-frame picker exclusivity and secondary switching still need explicit qualification. Existing hover grace preserved, not separately reworked.
- Public song share redirects include a share query absent from canonical song metadata. Same-origin, exact-path canonical matching for music.song presentation corrects the artwork without a provider adapter or acquisition identity relaxation.

### Verified

- Full extension suite 972/972 (exec_20261215_180527_bd923a68).
- Desktop settings/protocol suite 53/53, successful build and legacy wire compatibility (exec_20261215_180536_2a361499).
- Real Chrome: four independent audio controls (three native, one ARIA-bound hidden), late playback, disable, track replacement, cross-origin iframe site visibility and tab return (exec_20261215_180630_459c7e47).
- Both playable public Suno pickers now report What a Gentle World and an assigned 41x41 cover background (2/2). Report release/smart-audio-qa/public-96e89b7e89a84dd39cc4947733dfc28e.json. CSS assignment verified, not decoded pixels or embedded file artwork. Acquisition still 0/2 (exec_20261215_180635_6d033890).
- Read-only installed database audit: five recent Dailymotion embedded HTTP 403 failures, including two with exact observed resource matches, no complete retained tracks (exec_20261215_180436_4ecd9119). Public demo metadata endpoint remains reachable (exec_20261215_180957_2189406d). Missing ID alone is not established as root cause. Existing deduplication requires native verified recipe equivalence; do not merge TS choices based on display labels/duration.
- Patch whitespace checked; failed isolated Chrome profile removed after confirming no matching process (exec_20261215_181316_8e3becdf).

### Remaining release gates (supersedes prior next gate)

1. Qualify owner's authorized creation workspace and exact media identity; verify a valid complete file or complete permitted playback copy. Public Suno acquisition remains unqualified; do not publish partial data. If artwork is absent, keep the music-note fallback.
2. Reproduce failing embedded Dailymotion/YouTube cases with authoritative player identity and permitted request context; confirm duplicates by executable recipe evidence. No speculative authorization changes.
3. Verify secondary picker switching, cross-frame menu exclusivity, hover continuity, actual settings layout, cover decoding and embedded output metadata where available. Measure CPU/memory and detection latency.
4. Full native desktop AOT, installer/update/rollback and release checks. No commit, push, version bump or installer yet. Main remains at 0e7c00a.

## Browser acquisition and refresh foundation (2026-12-15, 18:37)

- Owner decisions: desktop is the sole download/job UI and authority; no separate browser download list or engine. Reuse existing Sent to VESPER notice. Approved botanical wave capture indicator and refresh dialog; add explicit Cancel capture and retain manual link entry. No capture of unrelated downloads into a refresh job.
- Implemented Chromium filename determination gate using the existing staged native ownership transaction, bounded deadlines/concurrency and 250 ms fallback grace. Default eligible recovery replaces the retired Missed downloads preference; no global suppression of Chrome download UI. Erase history only after native acceptance and confirmed browser cancellation, never completed files. File identity/safety gates retained.
- 975/975 extension tests (exec_20261215_183119_b1bf2c8f); 91 desktop tests passed, 5 opt-in skipped (exec_20261215_183128_4480eecd). Real Chrome + isolated AOT native host: two byte-identical 256 KiB extensionless HTTP fixtures, no HEAD or leftover Chrome file/history, 249/67 ms second run (exec_20261215_182919_87f257f9). Headless test cannot prove absence of a visible transient download bubble. CDP download override bypasses filename determination; actual profile preferences required.
- Added optional OriginalPageUrl browser protocol metadata and engine propagation; actual HTTP referrer available, but full new field is missing in the gate's real Chrome request. Rebuilt QA host successfully. Extended strict source-page assertion FAILS (exec_20261215_183701_5f1f252e). This remains a diagnostic blocker, not a qualified refresh feature. Do not infer replacement identity from a URL or filename.
- Next: trace the original-page field at request construction and native-session serialization, retain only authoritative navigation hints, pass real Chrome/native assertion; then implement one desktop-issued, expiring, cancellable refresh session scoped to the exact selected job and browser tab/document. Require existing verified adoption checks, reject unrelated/ambiguous candidates; no automatic replacement for unknown zero-byte identity. Close/Esc/Cancel capture revokes session and removes indicator; normal acquisition continues. Wire approved visual design after backend tests. Qualify refusal, cancellation, concurrent unrelated downloads and explicit takeover with actual browser; keep desktop only. Live Google Drive, POST/generated/single-use cases and prior media gates remain open.
- No version bump, commit, push, installed extension update or installer. AAA.102 is not qualified.

## Refresh, browser continuation and regression batch (2026-12-15, 19:42)

- Supersedes the original-page/refresh implementation blocker above. Fixed original navigation/referrer propagation: Chromium's original URL may identify the referring page, not the final response. Two real Chrome/native fixtures preserve OriginalPageUrl and produce byte-identical files (exec_20261215_191222_11ea8ecd).
- Desktop-issued refresh ticket binds one waiting HTTP job, exact original page and one claimed browser tab, with a five-minute expiry. Extension-only bootstrap avoids sending the ticket to the site. Offers are verified by the existing retained-byte/representation checks and committed atomically; closing or cancelling revokes pending offers. No automatic replacement of an unknown zero-byte job or unverified changed resource. Manual link entry remains available. Production launcher currently targets standard Chrome installations and its normal profile; installed launch/layout are not qualified.
- Approved sage wave edge and status pill implemented in noninteractive Shadow DOM; reduced motion respected. Real Chrome test verified overlay existence, pointer-events none, same-site second-tab isolation and removal after successful replacement. Actual pixel appearance and desktop dialog interaction still require inspection.
- Scoped engine test passed: unclaimed/wrong token and wrong page refused, cancel invalidates offer without losing retained bytes, new session adopts correct replacement (exec_20261215_193212_948185ba).
- Real Chrome plus freshly published isolated AOT helper: genuine 2 MiB interrupted download, 403, desktop ticket, bootstrap, verified fresh redirect to the same final representation, same job resumed and completed byte-for-byte, no duplicate or browser artifact. Two other filename-gate fixtures also passed (161/85 ms; exec_20261215_193559_88f8b07b). Earlier changed-final-resource fixture correctly refused automatic adoption; the guard was not relaxed.
- Existing managed-download route now includes resumable interrupted items. Toolbar context action explicitly follows eligible browser transfers in the desktop UI; paused/interrupted state and progress retained. This is browser-owned transport, NOT native partial-file migration. No separate download list added.
- Full Run-Tests.ps1 passed, exit 0 (exec_20261215_193847_dfc5a28f): engine 1422, resolver 876, intelligence 31, setup 53, Windows 201, extension 976; total 3559 passed, zero failures, 21 .NET skips. Real Chrome/native refresh was separately qualified. git diff --check passed (exec_20261215_194218_589d4097).

### Open gates and next concrete action

1. Qualify signed-in Suno creation and song switching, complete playable source or verified full retained-buffer publication, actual decoded/embedded artwork; public Suno acquisition remains 0/2. Reproduce embedded Dailymotion/YouTube failures and verify recipe equivalence before deduplication.
2. Test actual installed Chrome/desktop refresh launch, dialog layout, zero-byte manual workflow, visible browser bubble, same-tab unrelated download and navigation, Cancel/Esc at the UI. Do not auto-adopt unknown identity.
3. Qualify actual browser-owned continuation UI and resume; true native migration of Chrome partial files remains unimplemented. Retain original browser data unless verified native ownership is established.
4. Verify real Drive, POST/generated/single-use routes, cross-frame picker exclusivity, hover continuity, secondary switching, default-off diagnostic detail gating and idle overhead. Existing successful fixtures do not establish universal live-site success.
5. Full native desktop AOT and installer/update/rollback remain release gates; only isolated QA native helper AOT was qualified in this batch. No version change, commit, push, installed update or installer. Keep AAA.102 blocked.

Do not repeat the completed source-page or scoped refresh implementation. Start from the first open live-site qualification gate, then close the remaining UI/ownership gates.

## Final investigation and owner checkpoint (2026-12-15, 20:19)

- Owner authorized local checkpoint and a bounded investigation; previous implementation committed at f67fd8b9. Release scope may be reduced to the verified audio/UI/acquisition improvements without claiming unsupported providers.
- Shared collection picker: compact lazy thumbnails, select-visible, search, hidden-selection count, preserved paging; 201 desktop tests passed, dark-mode capture and focused final test passed (exec_20261215_201336_3a7c5861). Test art is illustrative; actual live thumbnail rendering remains unverified.
- Public Chrome smoke (exec_20261215_201754_3a0fc3dc): four independent audio controls and frame visibility passed; Suno MINI 224/270.36 s blob/MSE playback detected, only 410098/443310 bytes retained and incomplete, no verified finite source. Two Preview links had obscured Play controls. No new acquisition success claimed. Signed-in workspace unavailable in the connected tabs; anonymous create URL redirects to sign-in.
- Suno current download entitlement is distinct from playback: https://help.suno.com/en/articles/13876865. Do not implement a bypass or speculate about encrypted response formats.
- Public HTML/metadata probe (exec_20261215_201851_570d49f4): Dailymotion legacy embed redirects to default player and returns 403; configured public example player and watch page return 200; public metadata returns HLS. Modern video query already recognized by resolver. YouTube example embed returns 200 and initializes dynamically. Exact historical failing frames unavailable in redacted records. No proof of improved live provider acquisition; no speculative adapter added.
- Useful generic correction: smart-audio gesture is consumed by the exact player/source combination; old gesture cannot admit a different source. Focused 6/6 tests (exec_20261215_201818_e49fee57), real Chrome audio smoke and full extension regression (exec_20261215_201922_81772a70) passed.
- Next: package a local AAA.102 native-experimental candidate and verify installer/upgrade/runtime before publication. Signing configuration absent; unsigned build is local testing only. Retain documented limitations for unsupported sources, browser-owned continuation and unqualified live-site cases. Do not advertise complete Suno acquisition or true native partial migration. No push yet.

## Deferred clear playback experiment (2026-12-15, 20:38)

- Packaged AAA.102 baseline remains at 96f6612; installer is unsigned and was qualified separately. No baseline overwrite.
- Existing native HLS/DASH acquisition retained; generic AudioObject JSON-LD content hints now feed the existing identity-bound manifest discovery route, without relaxing background/native admission. No separate player, engine, adapter, simulated seeking, credential impersonation or protection bypass.
- Added explicit Copy when ready for eligible incomplete clear MSE audio/video playback. Uses existing browser-copy lifecycle, one pending copy per document, one-second checks only during the requested operation, same source/generation/epoch/track continuity, stable finite duration, five-minute no-progress and six-hour overall limits. Rechecks permission before publication; rejects explicit access refusal, protected/live/worker playback, missing init, invalid timeline, storage loss and ambiguous/changing tracks. Existing completeness and export checks remain authoritative. Cancellation aborts the wait; no partial job is published.
- 983/983 extension tests, including 7 focused tests; real isolated Chrome + AOT QA helper + engine verified actual waiting UI before remaining fragments were released and zero native begin calls before readiness. Video preserved all 125 encoded samples in two tracks (36,302-byte output); audio preserved all 48 encoded samples (9,151-byte M4A). Exactly one begin/finish per successful copy, no media-select or Chrome download. Evidence exec_20261215_203800_45924ee9.
- Existing segmented engine suite 173/173 and manifest/discovery suite 58/58 passed (exec_20261215_203818_3466332c). git diff --check passed (exec_20261215_203833_26c04e93).
- Remaining: live long-duration/eviction behavior and provider-specific authorization remain unqualified; pending copy cannot supply data the browser never receives and can stop if retention is lost. No claim of Suno success or accelerated retrieval of hidden/restricted segments. No new installer, commit, push or installed update in this batch. Keep current AAA.102 installer intact.
