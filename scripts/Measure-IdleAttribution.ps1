param([Parameter(Mandatory=$true)][string]$ProbeExe,
      [Parameter(Mandatory=$true)][string]$EvidenceDirectory)
$ErrorActionPreference='Stop'
$exe=(Resolve-Path -LiteralPath $ProbeExe).Path
if([IO.Path]::GetFileName($exe) -ne 'Vesper.StartupProbe.exe'){throw 'Require the isolated native probe.'}
$evidence=[IO.Path]::GetFullPath($EvidenceDirectory)
if(Test-Path -LiteralPath $evidence){throw 'Choose a new evidence directory.'}
[IO.Directory]::CreateDirectory($evidence) | Out-Null
$trials=@(
    @('warm-populated-1','--seed-populated','--idle-attribution-dark'),
    @('release-populated-1','--seed-populated','--idle-attribution-release-dark'),
    @('cold-populated','--seed-populated','--idle-attribution-cold-dark'),
    @('cold-empty','--seed','--idle-attribution-cold-dark'),
    @('warm-empty','--seed','--idle-attribution-dark'),
    @('release-populated-2','--seed-populated','--idle-attribution-release-dark'),
    @('warm-populated-2','--seed-populated','--idle-attribution-dark')
)
$meta=@()
foreach($trial in $trials){
    $name=$trial[0]
    $root=Join-Path ([IO.Path]::GetTempPath()) ('vesper-startup-qa-agentb-idle-'+[guid]::NewGuid().ToString('N'))
    [IO.Directory]::CreateDirectory($root) | Out-Null
    $p=$null
    try{
        $os=Get-CimInstance Win32_OperatingSystem
        if($os.FreeVirtualMemory -lt 1048576){throw 'Insufficient commit headroom.'}
        $cpu=Get-CimInstance Win32_Processor
        & $exe $trial[1] $root
        if($LASTEXITCODE -ne 0){throw "Seed failed: $name"}
        $info=New-Object Diagnostics.ProcessStartInfo
        $info.FileName=$exe
        $info.Arguments=('{0} "{1}"' -f $trial[2],$root)
        $info.WorkingDirectory=[IO.Path]::GetDirectoryName($exe)
        $info.UseShellExecute=$false
        $info.CreateNoWindow=$true
        $info.RedirectStandardOutput=$true
        $info.RedirectStandardError=$true
        $p=[Diagnostics.Process]::Start($info)
        $out=$p.StandardOutput.ReadToEndAsync()
        $err=$p.StandardError.ReadToEndAsync()
        if(-not $p.WaitForExit(70000)){throw "Probe timeout: $name"}
        $code=$p.ExitCode
        $stdout=$out.GetAwaiter().GetResult()
        [IO.File]::WriteAllText((Join-Path $evidence "$name.log"),$stdout)
        [IO.File]::WriteAllText((Join-Path $evidence "$name.stderr.log"),$err.GetAwaiter().GetResult())
        if($code -ne 0){throw "Probe exit $code : $name"}
        $lines=$stdout -split '\r?\n'
        if(-not ($lines -contains 'TRAY_SOAK verified=true')){throw "Lifecycle verification missing: $name"}
        if(@($lines|Where-Object {$_ -like 'TRAY_SAMPLE phase=hidden *'}).Count -ne 25){throw "Missing hidden samples: $name"}
        if(@($lines|Where-Object {$_ -like 'IDLE_ATTR phase=hidden *'}).Count -ne 25){throw "Missing heap samples: $name"}
        if(@($lines|Where-Object {$_ -like 'TRAY_WAKE *'}).Count -ne 5){throw "Missing wakes: $name"}
        if($trial[2] -eq '--idle-attribution-release-dark' -and -not ($lines -contains 'IDLE_ATTR bufferInvalidated=true sample=12')){throw "Missing invalidation: $name"}
        $meta+=[pscustomobject]@{name=$name;mode=$trial[2];seed=$trial[1];sha256=(Get-FileHash -LiteralPath $exe).Hash;utc=[DateTime]::UtcNow.ToString('o');freePhysicalKiB=$os.FreePhysicalMemory;freeVirtualKiB=$os.FreeVirtualMemory;cpuPercent=@($cpu|ForEach-Object {$_.LoadPercentage})}
        $meta|ConvertTo-Json -Depth 4|Set-Content -LiteralPath (Join-Path $evidence 'metadata.json') -Encoding UTF8
        Write-Output "IDLE_ATTR_TRIAL verified=true name=$name"
    }finally{
        if($null -ne $p){if(-not $p.HasExited){$p.Kill();$p.WaitForExit()};$p.Dispose()}
        if([IO.Directory]::Exists($root)){Remove-Item -LiteralPath $root -Recurse -Force}
    }
}
Write-Output 'IDLE_ATTR_CAMPAIGN verified=true'
