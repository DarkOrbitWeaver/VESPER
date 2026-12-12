# Architecture

VESPER is a Windows desktop download manager with a Chromium companion. The desktop owns transfer state, persistence, decisions and presentation; the browser supplies user intent and source evidence.

| Component | Responsibility |
| --- | --- |
| Desktop | Botanical WinForms UI, queue, preferences, transfer and collection review, torrent lifecycle and shell activation |
| `src/Vesper.Engine` | HTTP transport, adaptive scheduling, recovery, persistence, native media processing and browser-body acquisition |
| `src/Vesper.MediaResolver` | Bounded source discovery, format verification, collections and provider adapters |
| `src/Vesper.MediaPlanning` | Media selection and acquisition plans |
| `src/Vesper.Intelligence` | Bounded evidence ranking and local learning |
| `src/Vesper.Protocol` | Validated browser bridge messages and network policy |
| `src/Vesper.NativeHost` | Browser native messaging to the desktop |
| `src/Vesper.Setup` | Per-user installation, repair, rollback and Windows associations |
| `src/Vesper.Maintenance` | Compact standalone native uninstaller using the shared setup transaction code |
| `extension` | Chrome companion, early capture, late recovery, source evidence and retained playback |
| `tests`, `tools` | Regression tests and isolated qualification tools |

## Transfer ownership and recovery

The browser retains ownership when safe replay or native acceptance cannot be verified. Early interception and late recovery are separate routes. Missed transfers remain in Chrome by default; safe late recovery is an explicit extension preference. The torrent file picker renders visible rows directly instead of using WinForms data binding. A supported pointer-inert Vimeo embed may expose a parent-page companion that opens a desktop review; the diagnostic export counts correlated acquisition cases rather than individual observations. The engine verifies file identity before resuming and preserves recoverable data.

The browser bridge does not accept arbitrary filesystem paths. Windows torrent file and magnet activation uses a separate current-user channel. Credentials remain scoped to authorized origins. Public-address checks, including tracker DNS and peer endpoints, apply unless private-network access is explicitly enabled.

## Torrent lifecycle

Torrent metadata is acquired separately from payload downloads. Users select files and priorities before starting a transfer. Public discovery can use trackers and DHT; metadata progress reports discovery activity. Idle or canceled lookups can release the unused client, while active transfers and intentional seeding retain it. Tray operation keeps the desktop available for browser requests and ongoing transfers.

## Native publication and maintenance

The supported desktop build uses composite ReadyToRun; the browser helper and maintenance utility use Native AOT. The optional full-native desktop and setup use WinForms with unsupported framework trimming, so they require separate qualification. Windows Native AOT uses the portable .NET thread pool to avoid the reproduced overlapped allocation race ([dotnet/runtime#137737](https://github.com/dotnet/runtime/issues/137737)).

Current packages retain the compact maintenance utility rather than the full installer. The original installer provides repair and upgrade; transactions verify staged payloads and preserve the ability to roll back failed installation changes.

## Media and intelligence

See [media support](../MEDIA_ENGINE_LIMITATIONS.md). Source discovery ranks bounded evidence and abstains when identity is ambiguous. Social feed identity can be bound to one exact loaded resource in observed post declarations; matching duration alone is insufficient. A pending picker may rebind and retry once when new evidence arrives, without carrying an old selection across a generation change. Supported retained playback copies use verified browser-held bytes rather than guessing a source. The browser retains its existing bounded memory and disk budgets, prioritizes the selected and recently playing program over feed preloads, and only restores evicted tracks after a demonstrably fresh initialization on an empty buffer. Observed Instagram JSON, Relay text envelopes and bounded consumed byte responses can supply post declarations without additional requests. Diagnostic outcomes distinguish the retention budget that was exhausted and whether a post was bound. Models and training tools do not authorize transfers independently.

See [installation and build instructions](RELEASE.md) for reproduction and release verification.
