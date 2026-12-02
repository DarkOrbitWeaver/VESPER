# Install and build VESPER

VESPER is under development. The Linux x64 preview includes graphical setup and a portable app. Windows has a separate installer.

## Linux preview

Extract the whole Linux x64 bundle and double-click **VESPER-Setup**. Setup installs VESPER for your account, adds an application-menu entry, and offers to connect the native browser helper. Quit any running VESPER window or tray instance before updating. Setup replaces the installed app files and keeps your downloads, settings, and history.

The finish screen opens the installed extension folder. In Chrome, Edge, Brave, or Chromium, open **Extensions**, enable **Developer mode**, and choose **Load unpacked**. Select the folder setup opened. The browser starts the included service worker when it loads the extension. If you were using a portable copy, use the installed folder for the browser extension as well.

Setup installs under `$XDG_DATA_HOME/vesper-app`, usually `~/.local/share/vesper-app`. The default package includes `VESPER` for portable use. From that copy, use **Settings → Browser → Connect browser helper**, then **Open extension files**. A registration follows the absolute helper path. Use the browser settings in VESPER to repair it after moving a portable copy.

Build the bundle with `./scripts/Build-Linux.sh`. It writes `release/vesper-linux-x64/`. VESPER uses X11 or XWayland and includes the Native AOT desktop, native browser helper, and extension. A .NET runtime is not required.

## Windows install

Run the standalone `VESPER-Setup.exe` on Windows 11 x64. To connect an unpacked development extension, open Browser settings in VESPER, choose **Open extension files**, then use **Load unpacked** at `chrome://extensions` with Developer mode enabled. Select the extension folder VESPER opened.

The installer runs per user. Ordinary uninstall keeps downloads and app data.

## Development preview versioning

The current preview is `2.0.5-aaa.78`. Every user-testable change milestone must increment the shared release version in `Directory.Build.props` and keep the numeric `version` and display `version_name` in `extension/manifest.json` in sync. Increment the numeric patch version even for previews; changing only the preview suffix does not trigger a Chromium extension version increase.

Package the desktop, native helper and extension together after verification. Report the exact package path and extension version. Pushing source alone does not update an installed extension. For an unpacked installation, install the matching desktop build, reload the existing extension at `chrome://extensions`, then refresh the pages being tested. Preserve the extension manifest key and existing browser integration identity. Never claim an installed build has been updated without checking it.

## Build from source

Use the .NET 10 SDK and Node.js on Windows. Linux packaging also needs the native AOT toolchain (`clang`, `binutils`, and zlib development headers), Python 3 for the native smoke check, and an X11 or XWayland session to run the app.

```powershell
.\scripts\Run-Tests.ps1
.\scripts\Build-Release.ps1 -AllowUnsigned
```

The Windows build writes the offline installer and its SHA-256 checksum to `release/setup-<version>/`. Unsigned builds are for local testing. Use Authenticode signing for public distribution.

```bash
node --test --test-reporter=dot tests/extension/*.test.mjs
dotnet test tests/Vesper.Desktop.Tests/Vesper.Desktop.Tests.csproj -c Release
./scripts/Build-Linux.sh
python3 tests/linux-native-smoke.py release/vesper-linux-x64
```

Set `ObjCopyName=/path/to/objcopy` when the AOT toolchain's `objcopy` is not on `PATH`. Windows installer execution and signing require Windows; Use the separate Windows build to produce the Windows setup package.

See [media support](../MEDIA_ENGINE_LIMITATIONS.md) for available formats, clipping, and conversion.
