param(
    [Parameter(Mandatory=$true)][string]$ProbeExe,
    [Parameter(Mandatory=$true)][string]$EvidenceDirectory
)
$ErrorActionPreference='Stop'
$exe=(Resolve-Path -LiteralPath $ProbeExe).Path
if([IO.Path]::GetFileName($exe) -ne 'vesper-engine-native-qa.exe'){throw 'Require isolated engine QA executable.'}
$evidence=[IO.Path]::GetFullPath($EvidenceDirectory)
if(Test-Path -LiteralPath $evidence){throw 'Choose a unique evidence directory.'}
[IO.Directory]::CreateDirectory($evidence) | Out-Null
$meta=@()
# Three paired uninstrumented repetitions of each workload. Reverse order
# on the second pair to reduce order bias. Timing traces are separate trials
# because the existing trace implementation flushes on every record.
foreach($workload in @('fast','paced','norange')){
    for($pair=1;$pair -le 4;$pair++){
        $trace=$pair -eq 4
        $order=if($pair%2 -eq 0){@('grouped','control')}else{@('control','grouped')}
        foreach($variant in $order){
            $name="$workload-$pair-$variant"
            $os=Get-CimInstance Win32_OperatingSystem
            $cpu=Get-CimInstance Win32_Processor
            if($os.FreeVirtualMemory -lt 1048576){throw 'Insufficient commit headroom.'}
            $info=New-Object Diagnostics.ProcessStartInfo
            $info.FileName=$exe
            $info.Arguments="--frontier-$workload"+$(if($variant -eq 'grouped'){'-grouped'}else{''})
            $info.WorkingDirectory=[IO.Path]::GetDirectoryName($exe)
            $info.UseShellExecute=$false
            $info.CreateNoWindow=$true
            $info.RedirectStandardOutput=$true
            $info.RedirectStandardError=$true
            $info.EnvironmentVariables['VESPER_PHASE_TIMINGS']=$(if($trace){'1'}else{'0'})
            # Never allow diagnostics to fall back to the owner's profile.
            $traceDir=Join-Path $evidence "$name-phases"
            $info.EnvironmentVariables['VESPER_PHASE_TIMINGS_DIRECTORY']=$traceDir
            $info.EnvironmentVariables['VESPER_DEV_TRACE']='0'
            $p=$null
            try{
                $p=[Diagnostics.Process]::Start($info)
                if($null -eq $p){throw "Launch failed: $name"}
                $out=$p.StandardOutput.ReadToEndAsync()
                $err=$p.StandardError.ReadToEndAsync()
                if(-not $p.WaitForExit(105000)){throw "Timeout: $name"}
                $code=$p.ExitCode
                $stdout=$out.GetAwaiter().GetResult()
                $stderr=$err.GetAwaiter().GetResult()
                [IO.File]::WriteAllText((Join-Path $evidence "$name.log"),$stdout)
                [IO.File]::WriteAllText((Join-Path $evidence "$name.stderr.log"),$stderr)
                if($code -ne 0){throw "Native QA exit $code : $name"}
                $lines=@($stdout -split '\r?\n'|Where-Object {$_ -like 'FRONTIER *'})
                if($lines.Count -ne 1 -or $lines[0] -notmatch ' verified=6$'){throw "Missing verified result: $name"}
                if($trace -and !(Test-Path -LiteralPath $traceDir)){throw "Missing phase trace: $name"}
                $meta+=[pscustomobject]@{name=$name;workload=$workload;pair=$pair;variant=$variant;trace=$trace;sha256=(Get-FileHash -LiteralPath $exe).Hash;utc=[DateTime]::UtcNow.ToString('o');freePhysicalKiB=$os.FreePhysicalMemory;freeVirtualKiB=$os.FreeVirtualMemory;cpuPercent=@($cpu|ForEach-Object {$_.LoadPercentage});result=$lines[0]}
                $meta|ConvertTo-Json -Depth 5|Set-Content -LiteralPath (Join-Path $evidence 'metadata.json') -Encoding UTF8
                Write-Output "$name trace=$trace $($lines[0])"
            }finally{
                if($null -ne $p){if(-not $p.HasExited){$p.Kill();$p.WaitForExit()};$p.Dispose()}
            }
        }
    }
}
Write-Output 'FRONTIER_TRANSFER_CAMPAIGN verified=true'
