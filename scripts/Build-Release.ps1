<#
.SYNOPSIS  Builds, tests and packages the VESPER Windows 11 x64 installer.
.EXAMPLE   .\scripts\Build-Release.ps1 -AllowUnsigned
.NOTES     Output: release\setup-<version>\VESPER-Setup.exe.
           The browser helper uses Native AOT by default. Use -NativeHostAot:$false for a managed compatibility build.
           The desktop uses composite ReadyToRun with the native helper. Use -CompositeReadyToRun:$false for standard R2R.
           Experimental desktop: -ExperimentalDesktopAot -Version 2.0.8-aaa.91-native-experimental (unsupported WinForms trimming; replaces existing install).
           Experimental full native package: additionally pass -ExperimentalSetupAot (same WinForms compatibility caveat).
           Signing requires VESPER_SIGN_CERT_SHA1 (Windows certificate store). Use -AllowUnsigned only for local development.
           Release packages require a clean Git tree. Use -AllowDirtyWorkingTreeForDevelopment only for local testing;
           those binaries are stamped `local-dirty`, never with the current commit ID.
#>
param(
    [ValidatePattern('^[0-9]+\.[0-9]+\.[0-9]+(?:-[0-9A-Za-z.-]+)?$')]
    [string]$Version,
    [switch]$SkipTests,
    [string]$SigningCertificateThumbprint = $env:VESPER_SIGN_CERT_SHA1,
    [uri]$TimestampServer = 'https://timestamp.digicert.com',
    [switch]$AllowUnsigned,
    [switch]$AllowDirtyWorkingTreeForDevelopment,
    [switch]$NativeHostAot = $true,
    [switch]$CompositeReadyToRun = $true,
    [switch]$ExperimentalDesktopAot,
    [switch]$ExperimentalSetupAot,
    [ValidatePattern('^10\.0\.[0-9]+$')][string]$RuntimeVersion
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
Set-Location $root

function Run($label, [scriptblock]$block) {
    Write-Host "==> $label" -ForegroundColor Green
    & $block
    if ($LASTEXITCODE -ne 0) { throw "$label failed (exit code $LASTEXITCODE)" }
}

function Resolve-SourceRevision([string]$revision, [string[]]$status, [bool]$allowDirty) {
    if ($revision -notmatch '^[0-9a-f]{40}$') { throw 'Release packaging requires a valid Git commit.' }
    if ($status.Count -gt 0) {
        if (-not $allowDirty) { throw 'Release packaging requires a clean Git tree. Commit the candidate or use -AllowDirtyWorkingTreeForDevelopment for local testing.' }
        Write-Warning 'Packaging a dirty working tree for development; binaries will be stamped local-dirty.'
        return 'local-dirty'
    }
    return $revision
}

function Get-SourceRevision([bool]$allowDirty) {
    if (-not (Get-Command git -ErrorAction SilentlyContinue)) { throw 'Release packaging requires Git to identify the source revision.' }
    $revision = (& git -C $root rev-parse --verify HEAD 2>$null | Out-String).Trim()
    if ($LASTEXITCODE -ne 0) { throw 'Git could not identify the current source revision.' }
    $status = @(& git -C $root status --porcelain --untracked-files=all)
    if ($LASTEXITCODE -ne 0) { throw 'Git could not verify the working tree state.' }
    return Resolve-SourceRevision $revision $status $allowDirty
}

$sourceRevision = Get-SourceRevision ([bool]$AllowDirtyWorkingTreeForDevelopment)

if (-not $PSBoundParameters.ContainsKey('Version')) {
    [xml]$props = Get-Content -LiteralPath (Join-Path $root 'Directory.Build.props') -Raw
    $Version = [string]$props.Project.PropertyGroup.Version.InnerText
}
$sourceManifest = Get-Content -LiteralPath (Join-Path $root 'extension/manifest.json') -Raw | ConvertFrom-Json
if (-not $PSBoundParameters.ContainsKey('Version') -and
    ($sourceManifest.version_name -ne $Version -or $sourceManifest.version -ne ($Version -split '-')[0])) {
    throw 'Desktop and source extension versions disagree. Update both before packaging.'
}
if (-not $SigningCertificateThumbprint -and -not $AllowUnsigned) {
    throw 'A release needs an Authenticode certificate. Set VESPER_SIGN_CERT_SHA1, or explicitly use -AllowUnsigned for local development.'
}
if ($TimestampServer.Scheme -ne 'https') { throw 'The signing timestamp service must use HTTPS.' }
if ($ExperimentalDesktopAot) {
    if (!$NativeHostAot -or $Version -notlike '*-native-experimental') {
        throw 'Experimental desktop AOT requires the native helper and an explicit version ending in -native-experimental.'
    }
    Write-Warning 'EXPERIMENTAL: WinForms Native AOT requires unsupported trimming. This package replaces the normal installation if installed.'
} elseif ($Version -like '*-native-experimental') {
    throw 'The native-experimental suffix requires -ExperimentalDesktopAot.'
}
if ($ExperimentalSetupAot -and -not $ExperimentalDesktopAot) {
    throw 'Experimental native setup requires the explicitly experimental native desktop package.'
}

function Sign-ReleaseFile([string]$path) {
    if (-not $SigningCertificateThumbprint) { Write-Warning "Unsigned development binary: $path"; return }
    $tool = Get-Command signtool.exe -ErrorAction Stop
    Run "Sign $path" { & $tool.Source sign /sha1 $SigningCertificateThumbprint /fd SHA256 /tr $TimestampServer.AbsoluteUri /td SHA256 $path }
    Run "Verify signature $path" { & $tool.Source verify /pa $path }
}

if (-not $SkipTests) {
    Run "Release tests" { & (Join-Path $PSScriptRoot 'Run-Tests.ps1') }
}

$setupOut = Join-Path $root "release\setup-$Version"
if (Test-Path -LiteralPath $setupOut) { throw "Setup output already exists: $setupOut. Archive it or choose another version; nothing was overwritten." }

$buildArgs = @("-p:Version=$Version", "-p:DebugType=none", "-p:SourceRevisionId=$sourceRevision")
if ($RuntimeVersion) { $buildArgs += "-p:RuntimeFrameworkVersion=$RuntimeVersion" }

Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem
$package = Join-Path $root ("release\.setup-" + [guid]::NewGuid().ToString('N'))
$stage = Join-Path $package "stage"
$helperStage = Join-Path $package "helper"
$payloadPath = Join-Path $package "payload.zip"
$manifestPath = Join-Path $package "payload.json"
[IO.Directory]::CreateDirectory($stage) | Out-Null
$payload = $null

try {
    # Publish independently. The helper must never overwrite desktop assemblies,
    # native libraries or the desktop runtime. Both managed products use the same
    # pinned runtime; the desktop is the owner of all shared payload files.
    # The managed compatibility helper shares desktop assemblies. Keep the
    # established standard R2R layout in that fallback, not an unqualified
    # combination of the helper's R2R image and desktop composite components.
    $useComposite = $CompositeReadyToRun -and $NativeHostAot -and -not $ExperimentalDesktopAot
    if ($CompositeReadyToRun -and -not $NativeHostAot) {
        Write-Host 'Managed helper compatibility build uses standard ReadyToRun.'
    }
    $desktopArgs = @("-p:PublishReadyToRunComposite=$($useComposite.ToString().ToLowerInvariant())")
    if ($ExperimentalDesktopAot) {
        Run "Publish experimental Native AOT desktop" {
            dotnet publish VESPER.csproj -c Release -r win-x64 --self-contained -p:PublishAot=true -p:PublishReadyToRun=false -p:_SuppressWinFormsTrimError=true @buildArgs -o $stage
        }
        foreach ($name in @('coreclr.dll','clrjit.dll','VESPER.dll','VESPER.runtimeconfig.json')) {
            if (Test-Path -LiteralPath (Join-Path $stage $name)) { throw "Unexpected managed desktop payload: $name" }
        }
        # The project-reference build can leave an unused managed helper config.
        $unused = Join-Path $stage 'vesper-host.runtimeconfig.json'
        if (Test-Path -LiteralPath $unused) { Remove-Item -LiteralPath $unused }
        Get-ChildItem -LiteralPath $stage -Recurse -File -Filter '*.pdb' | Remove-Item -Force
    } else {
        Run "Publish desktop app" { dotnet publish VESPER.csproj -c Release -r win-x64 --self-contained -p:PublishReadyToRun=true @desktopArgs @buildArgs -o $stage }
    }
    if ($NativeHostAot) {
        Run "Publish Native AOT host" {
            dotnet publish src/Vesper.NativeHost/Vesper.NativeHost.csproj -c Release -r win-x64 --self-contained -p:PublishAot=true -p:PublishReadyToRun=false -p:ILLinkTreatWarningsAsErrors=true @buildArgs -o $helperStage
        }
        Copy-Item -LiteralPath (Join-Path $helperStage 'vesper-host.exe') -Destination $stage
    } else {
        Run "Publish managed native-messaging host" {
            dotnet publish src/Vesper.NativeHost/Vesper.NativeHost.csproj -c Release -r win-x64 --self-contained -p:PublishReadyToRun=true @buildArgs -o $helperStage
        }
        # Share the desktop's exact Core runtime version, not an arbitrary
        # union of independently published framework facades.
        $hostConfig = Get-Content (Join-Path $helperStage 'vesper-host.runtimeconfig.json') -Raw | ConvertFrom-Json
        $desktopConfig = Get-Content (Join-Path $stage 'VESPER.runtimeconfig.json') -Raw | ConvertFrom-Json
        $hostCore = @($hostConfig.runtimeOptions.includedFrameworks | Where-Object name -eq 'Microsoft.NETCore.App')
        $desktopCore = @($desktopConfig.runtimeOptions.includedFrameworks | Where-Object name -eq 'Microsoft.NETCore.App')
        if ($hostCore.Count -ne 1 -or $desktopCore.Count -ne 1 -or $hostCore[0].version -ne $desktopCore[0].version) {
            throw 'Desktop and helper Core runtime versions differ.'
        }
        $deps = Get-Content (Join-Path $helperStage 'vesper-host.deps.json') -Raw | ConvertFrom-Json
        $allowedLibraries = @("vesper-host/$Version", "Vesper.Protocol/$Version", "runtimepack.Microsoft.NETCore.App.Runtime.win-x64/$($hostCore[0].version)")
        foreach ($library in $deps.libraries.PSObject.Properties.Name) {
            if ($library -notin $allowedLibraries) { throw "Unexpected helper dependency: $library" }
        }
        $runtime = $deps.targets.PSObject.Properties.Value.PSObject.Properties
        foreach ($target in $deps.targets.PSObject.Properties) {
            foreach ($library in $target.Value.PSObject.Properties) {
                if ($library.Name -notlike 'runtimepack.*') { continue }
                foreach ($asset in $library.Value.runtime.PSObject.Properties) {
                    if (!(Test-Path -LiteralPath (Join-Path $stage ([IO.Path]::GetFileName($asset.Name))))) {
                        throw "Missing desktop runtime asset: $($asset.Name)"
                    }
                }
                foreach ($asset in $library.Value.native.PSObject.Properties) {
                    $name = [IO.Path]::GetFileName($asset.Name)
                    $desktopFile = Join-Path $stage $name
                    $helperFile = Join-Path $helperStage $name
                    if (!(Test-Path -LiteralPath $desktopFile) -or
                        (Get-FileHash -LiteralPath $desktopFile).Hash -ne (Get-FileHash -LiteralPath $helperFile).Hash) {
                        throw "Different shared native runtime asset: $name"
                    }
                }
            }
        }
        $protocol = 'Vesper.Protocol.dll'
        if ([Reflection.AssemblyName]::GetAssemblyName((Join-Path $stage $protocol)).FullName -ne
            [Reflection.AssemblyName]::GetAssemblyName((Join-Path $helperStage $protocol)).FullName) {
            throw 'Shared protocol identity differs.'
        }
        foreach ($name in @('vesper-host.exe','vesper-host.dll','vesper-host.deps.json','vesper-host.runtimeconfig.json')) {
            Copy-Item -LiteralPath (Join-Path $helperStage $name) -Destination $stage
        }
    }

    # Exercise the actual staged binary, never the daily installation or its
    # bridge. A session-open is local to the helper and must not wake VESPER.
    $start = [Diagnostics.ProcessStartInfo]::new()
    $start.FileName = Join-Path $stage 'vesper-host.exe'
    $start.WorkingDirectory = $stage
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardInput = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $child = [Diagnostics.Process]::Start($start)
    $replyBuffer = [IO.MemoryStream]::new()
    try {
        $read = $child.StandardOutput.BaseStream.CopyToAsync($replyBuffer)
        $errorRead = $child.StandardError.ReadToEndAsync()
        $request = [Text.Encoding]::UTF8.GetBytes('{"v":2,"id":"package-check-0001","type":"session-open"}')
        $inputStream = $child.StandardInput.BaseStream
        $header = [BitConverter]::GetBytes([int]$request.Length)
        $inputStream.Write($header, 0, $header.Length)
        $inputStream.Write($request, 0, $request.Length)
        $inputStream.Flush()
        $child.StandardInput.Close()
        if (!$child.WaitForExit(10000)) { $child.Kill(); throw 'Staged helper handshake timed out.' }
        if (!$read.Wait(2000) -or !$errorRead.Wait(2000)) { throw 'Staged helper output did not close.' }
        if ($child.ExitCode -ne 0) { throw "Staged helper failed: $($errorRead.Result)" }
        $reply = $replyBuffer.ToArray()
        if ($reply.Length -lt 4 -or [BitConverter]::ToInt32($reply, 0) -ne $reply.Length - 4) {
            throw 'Invalid staged helper frame.'
        }
        $hello = [Text.Encoding]::UTF8.GetString($reply, 4, $reply.Length - 4) | ConvertFrom-Json
        if (!$hello.ok -or $hello.id -ne 'package-check-0001' -or !$hello.data.mux -or $hello.data.maxInFlight -ne 16) {
            throw 'Invalid staged helper handshake.'
        }
        Write-Host 'Staged helper handshake verified.'
    } finally { $replyBuffer.Dispose(); $child.Dispose() }

    # Sign first-party code and the generated composite native image before
    # hashing the payload. Do not re-sign vendor-provided components.
    $firstParty = @('VESPER.exe', 'vesper-host.exe')
    if (-not $ExperimentalDesktopAot) {
        $firstParty += @('VESPER.dll', 'Vesper.Engine.dll', 'Vesper.MediaResolver.dll',
            'Vesper.Intelligence.dll', 'Vesper.MediaPlanning.dll', 'Vesper.Protocol.dll')
    }
    if ($useComposite) { $firstParty += 'VESPER.r2r.dll' }
    if (-not $NativeHostAot) { $firstParty += 'vesper-host.dll' }
    foreach ($name in $firstParty) {
        $binary = Join-Path $stage $name
        if (-not (Test-Path -LiteralPath $binary -PathType Leaf)) { throw "Missing first-party binary: $name" }
        Sign-ReleaseFile $binary
    }

    Write-Host "==> Publish compact native maintenance" -ForegroundColor Green
    $maintenanceOut = Join-Path $package 'maintenance'
    Run "Publish maintenance" {
        dotnet publish src/Vesper.Maintenance/Vesper.Maintenance.csproj -c Release -r win-x64 --self-contained -o $maintenanceOut @buildArgs
    }
    $maintenance = Join-Path $maintenanceOut 'VESPER-Maintenance.exe'
    if (!(Test-Path -LiteralPath $maintenance -PathType Leaf)) { throw 'Missing compact maintenance executable' }
    $check = Start-Process -FilePath $maintenance -ArgumentList '--verify-maintenance' -Wait -PassThru
    if ($check.ExitCode -ne 0) { throw "Compact maintenance verification failed: $($check.ExitCode)" }
    Copy-Item -LiteralPath $maintenance -Destination $stage
    Sign-ReleaseFile (Join-Path $stage 'VESPER-Maintenance.exe')

    Write-Host "==> Extension" -ForegroundColor Green
    Copy-Item (Join-Path $root "extension") (Join-Path $stage "extension") -Recurse -Force
    Copy-Item -LiteralPath (Join-Path $root 'LICENSE') -Destination (Join-Path $stage 'extension/LICENSE')
    $manifestFile = Join-Path $stage 'extension/manifest.json'
    $extensionManifest = Get-Content -LiteralPath $manifestFile -Raw | ConvertFrom-Json
    $extensionManifest.version = ($Version -split '-')[0]
    $extensionManifest | Add-Member -NotePropertyName version_name -NotePropertyValue $Version -Force
    [IO.File]::WriteAllText($manifestFile, ($extensionManifest | ConvertTo-Json -Depth 10), [Text.UTF8Encoding]::new($false))

    Write-Host "==> Build First Flight setup" -ForegroundColor Green
    $payload = [IO.Compression.ZipFile]::Open($payloadPath, [IO.Compression.ZipArchiveMode]::Create)
    $files = @(
        foreach ($file in Get-ChildItem -LiteralPath $stage -Recurse -File | Sort-Object FullName) {
            if (($file.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) { throw "Unexpected link in the payload." }
            $name = $file.FullName.Substring($stage.Length + 1).Replace('\', '/')
            [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($payload, $file.FullName, $name, 'Optimal') | Out-Null
            @{ Path = $name; Size = $file.Length; Sha256 = (Get-FileHash -LiteralPath $file.FullName).Hash }
        }
    )
    $payload.Dispose(); $payload = $null
    [IO.File]::WriteAllText($manifestPath, (@{ Version = $Version; Files = $files } | ConvertTo-Json -Depth 4), [Text.UTF8Encoding]::new($false))

    if ($ExperimentalSetupAot) {
        Run "Publish native First Flight" {
            dotnet publish src/Vesper.Setup/Vesper.Setup.csproj -c Release -r win-x64 --self-contained -o $setupOut `
                -p:PublishAot=true -p:PublishReadyToRun=false -p:_SuppressWinFormsTrimError=true `
                "-p:SetupPayload=$payloadPath" "-p:SetupManifest=$manifestPath" @buildArgs
        }
        foreach ($name in @('coreclr.dll','clrjit.dll','VESPER-Setup.dll','VESPER-Setup.runtimeconfig.json')) {
            if (Test-Path -LiteralPath (Join-Path $setupOut $name)) { throw "Unexpected managed setup payload: $name" }
        }
        Get-ChildItem -LiteralPath $setupOut -Recurse -File -Filter '*.pdb' | Remove-Item -Force
    } else {
        Run "Publish First Flight" {
            dotnet publish src/Vesper.Setup/Vesper.Setup.csproj -c Release -r win-x64 --self-contained -o $setupOut `
                -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
                -p:EnableCompressionInSingleFile=true "-p:SetupPayload=$payloadPath" "-p:SetupManifest=$manifestPath" @buildArgs
        }
    }

    $setupExe = Join-Path $setupOut 'VESPER-Setup.exe'
    Run 'Verify embedded setup payload' {
        $verification = Start-Process -FilePath $setupExe -ArgumentList '--verify-package' -Wait -PassThru
        $global:LASTEXITCODE = $verification.ExitCode
    }
    if ($ExperimentalDesktopAot) {
        Run 'Verify embedded experimental upgrade and injected rollback' {
            $verification = Start-Process -FilePath $setupExe -ArgumentList '--verify-upgrade-package' -Wait -PassThru
            $global:LASTEXITCODE = $verification.ExitCode
        }
    }
    Sign-ReleaseFile $setupExe
    "$((Get-FileHash -LiteralPath $setupExe).Hash)  VESPER-Setup.exe" | Set-Content -LiteralPath (Join-Path $setupOut 'SHA256SUMS.txt')
    Write-Host "Setup: $setupExe" -ForegroundColor Green
}
finally {
    if ($payload) { $payload.Dispose() }
    if (Test-Path -LiteralPath $package) { Remove-Item -LiteralPath $package -Recurse -Force }
}
