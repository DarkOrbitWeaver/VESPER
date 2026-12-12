<div align="center">

<img src="Assets/vesper-banner.jpeg" alt="VESPER — Download Manager" width="100%">

[![Windows 11](https://img.shields.io/badge/Windows_11-x64-536b50?style=flat)](DOCUMENTATION/RELEASE.md)
[![Chrome](https://img.shields.io/badge/Browser-Chrome-536b50?style=flat)](DOCUMENTATION/RELEASE.md)
[![Releases](https://img.shields.io/github/v/release/DarkOrbitWeaver/VESPER?style=flat&color=536b50)](https://github.com/DarkOrbitWeaver/VESPER/releases)

A lightweight Windows download manager with a botanical interface.

[Releases](https://github.com/DarkOrbitWeaver/VESPER/releases) · [Installation](DOCUMENTATION/RELEASE.md) · [Media support](MEDIA_ENGINE_LIMITATIONS.md) · [License](LICENSE)

</div>

## Features

- Accelerated HTTP/HTTPS transfers with adaptive scheduling, verified resume, bandwidth limits and queues.
- Chrome companion with early download interception, safe browser handoff, generated-file capture and media discovery.
- Video and audio format selection, native remuxing, supported conversion and clipping, and complete retained playback copying when available.
- Media collection and batch review: select items and confirm before adding downloads.
- BitTorrent and magnet links, per-file selection and priorities, optional seeding, and Windows file/protocol association support.
- Local history, scheduling, tray operation and on-demand torrent networking.
- Compact native maintenance utility instead of a retained copy of the full installer in current packages.

## Installation

Download `VESPER-Setup.exe` from [Releases](https://github.com/DarkOrbitWeaver/VESPER/releases) when available. Run it on Windows 11 x64 and connect the matching Chrome companion using the [installation guide](DOCUMENTATION/RELEASE.md).

The current experimental full-Native-AOT build retains the botanical WinForms interface. The supported composite ReadyToRun desktop remains the compatibility option. Experimental candidates are not a guarantee of universal website or framework compatibility.

## Development

See the [build and test instructions](DOCUMENTATION/RELEASE.md), [architecture overview](DOCUMENTATION/ARCHITECTURE.md) and [media support guide](MEDIA_ENGINE_LIMITATIONS.md).
