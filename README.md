<div align="center">

<img src="Assets/vesper-banner.jpeg" alt="VESPER — Download Manager" width="100%">

[![Windows 11](https://img.shields.io/badge/Windows_11-x64-536b50?style=flat)](DOCUMENTATION/RELEASE.md)
[![Chrome](https://img.shields.io/badge/Browser-Chrome-536b50?style=flat)](DOCUMENTATION/RELEASE.md)
[![Releases](https://img.shields.io/github/v/release/DarkOrbitWeaver/VESPER?style=flat&color=536b50)](https://github.com/DarkOrbitWeaver/VESPER/releases)

A lightweight Windows download manager with a botanical interface.

[Releases](https://github.com/DarkOrbitWeaver/VESPER/releases) · [Installation](DOCUMENTATION/RELEASE.md) · [Media support](MEDIA_ENGINE_LIMITATIONS.md) · [License](LICENSE)

</div>

## Features

- HTTP/HTTPS downloads with adaptive connections, resume, queues and speed limits.
- Chrome integration with automatic download capture and link recovery.
- Video and audio downloads, format selection, remuxing, conversion and Playback Copy.
- Playlist and batch downloads.
- Torrents and magnet links with file selection and optional seeding.
- Download history, scheduling and tray support.

## Installation

Download [VESPER-Setup.exe](https://github.com/DarkOrbitWeaver/VESPER/releases/latest) (Windows 11 x64). Follow the [Chrome extension setup](DOCUMENTATION/RELEASE.md) after installing.

The current release uses Native AOT. The installer is unsigned and some websites are not supported.

## Development

C# / .NET 10, WinForms and a Chromium extension. See [build instructions](DOCUMENTATION/RELEASE.md), [architecture](DOCUMENTATION/ARCHITECTURE.md) and [media support](MEDIA_ENGINE_LIMITATIONS.md).
