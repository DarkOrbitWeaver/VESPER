# Installation and development

## Windows installation

Run `VESPER-Setup.exe` on Windows 11 x64. VESPER installs for the current Windows user. Current packages retain a compact native maintenance utility instead of copying the entire installer. Uninstall through Windows Installed Apps. Ordinary uninstall preserves downloaded files and user data unless you opt to remove application data.

Keep the original installer for offline repair and a previous installer for rollback. Back up the profile before changing experimental versions.

VESPER advertises itself as a handler for `.torrent` files and `magnet:` links. Choose VESPER under Windows Settings > Apps > Default apps if desired; installation does not override an existing default. Torrent files opened from VESPER history use its internal selection dialog.

To connect the Chrome companion:

1. Open VESPER's browser settings and choose **Open extension files**.
2. Open `chrome://extensions`, enable Developer mode, and choose **Load unpacked**.
3. Select the extension directory opened by VESPER.

After upgrading, reload the existing extension and refresh the pages you intend to use. Keep the matching desktop and extension versions together.

## Build and test

Use the .NET 10 SDK and Node.js on Windows. Native AOT publication also requires Visual Studio Build Tools with the C++ toolchain and Windows SDK.

```powershell
.\scripts\Run-Tests.ps1
.\scripts\Build-Release.ps1 -AllowUnsigned
```

The supported default uses composite ReadyToRun for the desktop and Native AOT for the browser helper and maintenance utility. The full-native desktop and setup are opt-in; use the shared source version with the experimental suffix. For example, the 2.0.11-aaa.97 candidate:

```powershell
.\scripts\Build-Release.ps1 -Version 2.0.11-aaa.97-native-experimental -ExperimentalDesktopAot -ExperimentalSetupAot -AllowUnsigned
```

WinForms Native AOT requires unsupported framework trimming. The experimental installer replaces the normal installation. Qualification includes native desktop behavior, staged helper communication, payload verification and isolated upgrade/rollback. A passing regression suite does not guarantee every site or UI path will work.
Output: `release/setup-<version>/VESPER-Setup.exe` and `SHA256SUMS.txt`. Unsigned preview builds are clearly identified as such and may trigger Windows security warnings. Configure an Authenticode certificate for general distribution.

## Maintenance

Increment the shared version in `Directory.Build.props` and the numeric and display extension versions in `extension/manifest.json` together. Preserve the extension identity. Package the matching desktop, helper, maintenance utility, setup and extension from a clean Git tree. Keep historical qualification records separate from current user-facing documentation.
