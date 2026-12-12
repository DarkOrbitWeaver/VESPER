# Media support

VESPER supports file downloads, media discovery, direct stream acquisition and browser-assisted acquisition. Available formats depend on the source, the tracks VESPER can verify, and the codecs installed in Windows. A supported acquisition path does not imply compatibility with every page on a site.

## Finding and acquiring media

- The Chrome companion associates sources with the selected player, ranks bounded evidence and offers verified alternatives when the source is ambiguous. The desktop can review supported page media and collections (including playlists) and add only the selected items after confirmation.
- Direct HTTP/HTTPS media, completed HLS and supported clear DASH plans can be acquired natively. Compatible HTTP, HLS and DASH delivery changes can retain independently verified completed bytes.
- Early capture handles verified ordinary file links, named same-origin exports, supported generated downloads and qualified archive routes. A late handoff requires verified identity and native readiness; otherwise Chrome retains ownership.
- Supported Blob/data downloads can use the browser-body bridge. The media witness can also offer a **Playback copy** when complete retained playback is available and validated. It does not need to guess the source URL. Partial or unsupported retained data is not presented as a complete recording.
- Copied MP4, WebM and MPEG-TS samples can establish source identity. Witnessed byte-addressed MP4 slices can suggest a complete resource only when the range, length and validator checks support it. This is not arbitrary fragment reconstruction.

## Output formats and editing

| Capability | Current support |
| --- | --- |
| Remuxing | Compatible tracks into MP4, M4A, WebM or Matroska without re-encoding, including supported HLS video with separate packed AAC audio. |
| Conversion | Eligible MP4/M4A sources through Windows Media Foundation. M4A prefers compatible AAC copy. MP3 requires a confirmed encoder and supported input. WAV uses a supported decoder and can write RF64. |
| Audio source formats | Supported Opus packets can be copied; FLAC can be saved in its original format. Native FLAC encoding is not provided. |
| Clipping | Completed HLS/DASH can fetch needed segments and cut at supported boundaries. Eligible direct MP4 can copy a selected interval after acquisition. Supported single-video VP8/VP9 WebM can cut at decodable keyframes; actual boundaries may differ. WAV trim decodes the source before saving selected samples. |
| Metadata | Tags, cover art and chapters depend on the source and output. Supported SRT/WebVTT captions can be embedded in eligible MP4/Matroska or saved separately where supported. |
| Live HLS | Supported single renditions with audio included. Changes in codec, initialization data or program layout may be refused to preserve integrity. |

Remuxing copies encoded samples rather than changing codecs. Conversion requires decoding and encoding, so it takes more processing. Some combined streams cannot be separated or converted into the requested output.

## Compatibility and safety

- A direct MP4's track table can establish codec, resolution and audio details. Unavailable or conflicting evidence remains unconfirmed.
- Some browser requests are invisible to the extension. Opaque one-use URLs, POST responses, protected media and worker-controlled playback are not universally capturable. VESPER does not bypass DRM or site access controls.
- Approved sign-in credentials remain scoped to the permitted origin; credentialed redirects are not followed with those credentials.
- Adaptive HTTP/2 is opt-in; the normal transport remains the default. Native AOT is a publication choice, not a guarantee that a site or codec is supported.

See [architecture](DOCUMENTATION/ARCHITECTURE.md) and [installation](DOCUMENTATION/RELEASE.md). The regression fixtures prove supported structures and ownership behavior; live website compatibility is separately qualified.
