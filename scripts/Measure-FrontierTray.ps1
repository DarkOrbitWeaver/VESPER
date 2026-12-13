param(
    [Parameter(Mandatory=$true)][string]$BaselineExe,
    [Parameter(Mandatory=$true)][string]$CandidateExe,
    [Parameter(Mandatory=$true)][string]$EvidenceDirectory,
    [ValidateSet('Empty','Populated')][string]$Fixture='Populated',
    [ValidateSet('Light','Dark')][string]$Theme='Dark',
    [switch]$Reverse
)
$ErrorActionPreference='Stop'
$baseline=(Resolve-Path -LiteralPath $BaselineExe).Path
$candidate=(Resolve-Path -LiteralPath $CandidateExe).Path
if($baseline -eq $candidate){throw 'Require distinct baseline/candidate executables.'}
foreach($exe in @($baseline,$candidate)){
    if([IO.Path]::GetFileName($exe) -ne 'Vesper.StartupProbe.exe'){throw 'Require isolated native startup probe.'}
}
$evidence=[IO.Path]::GetFullPath($EvidenceDirectory)
if(Test-Path -LiteralPath $evidence){throw 'Evidence directory already exists; use a unique campaign destination.'}
[IO.Directory]::CreateDirectory($evidence) | Out-Null
$mode=if($Theme -eq 'Dark'){'--tray-soak-dark'}else{'--tray-soak'}
$seed=if($Fixture -eq 'Populated'){'--seed-populated'}else{'--seed'}
function Snapshot([string]$label) {
    $os=Get-CimInstance Win32_OperatingSystem
    $cpu=Get-CimInstance Win32_Processor
    [pscustomobject]@{
        label=$label; utc=[DateTime]::UtcNow.ToString('o')
        freePhysicalKiB=$os.FreePhysicalMemory; freeVirtualKiB=$os.FreeVirtualMemory
        cpuPercent=@($cpu | ForEach-Object {$_.LoadPercentage})
        developmentProcesses=@(Get-Process | Where-Object {$_.ProcessName -match '^(dotnet|msbuild|cl|link|ilc|python|Unity|node|testhost)$'} | Select-Object ProcessName,Id,CPU,WorkingSet64)
    }
}
function OwnedTree([int]$processId) {
    $all=@(Get-CimInstance Win32_Process | Select-Object ProcessId,ParentProcessId,Name)
    $ids=@($processId)
    do {
        $before=$ids.Count
        $ids=@($ids + @($all | Where-Object {$ids -contains [int]$_.ParentProcessId} | ForEach-Object {[int]$_.ProcessId}) | Sort-Object -Unique)
    } while($ids.Count -gt $before)
    @($all | Where-Object {$ids -contains [int]$_.ProcessId})
}
$trials=@(
    @{label='baseline';exe=$baseline},
    @{label='candidate';exe=$candidate}
)
if($Reverse){[array]::Reverse($trials)}
$metadata=@()
foreach($trial in $trials){
    $label=$trial.label
    $exe=$trial.exe
    $root=Join-Path ([IO.Path]::GetTempPath()) ('vesper-startup-qa-agentb-'+[guid]::NewGuid().ToString('N'))
    [IO.Directory]::CreateDirectory($root) | Out-Null
    $process=$null
    try {
        $before=Snapshot "$label-before"
        if($before.freeVirtualKiB -lt 1048576){throw 'Insufficient commit headroom.'}
        Write-Output "TRIAL $label $Theme $Fixture"
        & $exe $seed $root
        if($LASTEXITCODE -ne 0){throw "Seed failed: $label"}
        $stdout=Join-Path $evidence "$label.log"
        $stderr=Join-Path $evidence "$label.stderr.log"
        $start=[Diagnostics.Stopwatch]::StartNew()
        $info=New-Object Diagnostics.ProcessStartInfo
        $info.FileName=$exe
        $info.Arguments=('{0} "{1}"' -f $mode,$root)
        $info.WorkingDirectory=[IO.Path]::GetDirectoryName($exe)
        $info.UseShellExecute=$false
        $info.CreateNoWindow=$true
        $info.RedirectStandardOutput=$true
        $info.RedirectStandardError=$true
        $process=[Diagnostics.Process]::Start($info)
        if($null -eq $process){throw "Failed to launch: $label"}
        # Hold the original process handle and drain both streams concurrently.
        # PowerShell Start-Process -PassThru can lose the exit code on Refresh.
        $outputTask=$process.StandardOutput.ReadToEndAsync()
        $errorTask=$process.StandardError.ReadToEndAsync()
        Start-Sleep -Seconds 15
        if($process.HasExited){throw "Probe terminated early: $label"}
        $earlyTree=OwnedTree $process.Id
        $during=Snapshot "$label-hidden"
        Start-Sleep -Seconds 75
        if($process.HasExited){throw "Probe terminated before soak completed: $label"}
        $lateTree=OwnedTree $process.Id
        if(-not $process.WaitForExit(60000)){throw "Probe timed out: $label"}
        $code=$process.ExitCode
        [IO.File]::WriteAllText($stdout,$outputTask.GetAwaiter().GetResult())
        [IO.File]::WriteAllText($stderr,$errorTask.GetAwaiter().GetResult())
        if($code -ne 0){throw "Probe failed: $label ($code)"}
        $log=Get-Content -LiteralPath $stdout
        if(-not ($log -contains 'TRAY_SOAK verified=true')){throw "Missing lifecycle success marker: $label"}
        if(@($log | Where-Object {$_ -like 'TRAY_SAMPLE phase=hidden *'}).Count -ne 25){throw "Incomplete hidden samples: $label"}
        if(@($log | Where-Object {$_ -like 'TRAY_WAKE *'}).Count -ne 5){throw "Incomplete wake cycles: $label"}
        $metadata+= [pscustomobject]@{
            label=$label; executableSha256=(Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash
            fixture=$Fixture; theme=$Theme; wallMs=$start.ElapsedMilliseconds
            processCountEarly=@($earlyTree).Count; processCountLate=@($lateTree).Count
            earlyTree=$earlyTree; lateTree=$lateTree
            before=$before; during=$during; after=(Snapshot "$label-after")
        }
        $metadata | ConvertTo-Json -Depth 7 | Set-Content -LiteralPath (Join-Path $evidence 'metadata.json') -Encoding UTF8
        $log | Where-Object {$_ -like '{*' -or $_ -like 'TRAY_SAMPLE phase=visible *' -or $_ -like 'TRAY_SAMPLE phase=hidden sample=24 *' -or $_ -like 'TRAY_WAKE *' -or $_ -like 'TRAY_SOAK *'} | Write-Output
        Write-Output "OWNED_PROCESS_COUNT early=$(@($earlyTree).Count) late=$(@($lateTree).Count)"
    } finally {
        if($null -ne $process){
            if(-not $process.HasExited){$process.Kill(); $process.WaitForExit()}
            $process.Dispose()
        }
        # Only the exact directory this trial created. Never clean shared temp.
        if([IO.Directory]::Exists($root)){Remove-Item -LiteralPath $root -Recurse -Force}
    }
}
Write-Output 'PAIRED_TRAY_SOAK verified=true'
