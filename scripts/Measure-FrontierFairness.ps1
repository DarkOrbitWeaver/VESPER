param(
    [Parameter(Mandatory=$true)][string]$ProbeExe,
    [Parameter(Mandatory=$true)][string]$EvidenceDirectory,
    [ValidateSet('fairness','shared','backoff')][string]$Workload='fairness'
)
$ErrorActionPreference='Stop'
$exe=(Resolve-Path -LiteralPath $ProbeExe).Path
if([IO.Path]::GetFileName($exe) -ne 'vesper-engine-native-qa.exe'){throw 'Require isolated native QA executable.'}
$evidence=[IO.Path]::GetFullPath($EvidenceDirectory)
if(Test-Path -LiteralPath $evidence){throw 'Choose a unique evidence directory.'}
[IO.Directory]::CreateDirectory($evidence)|Out-Null
$meta=@()
for($pair=1;$pair -le 3;$pair++){
    $order=if($pair%2 -eq 0){@('cap4','automatic')}else{@('automatic','cap4')}
    foreach($variant in $order){
        $name="$pair-$variant"
        $os=Get-CimInstance Win32_OperatingSystem
        $cpu=Get-CimInstance Win32_Processor
        if($os.FreeVirtualMemory -lt 1048576){throw 'Insufficient commit headroom.'}
        $info=New-Object Diagnostics.ProcessStartInfo
        $info.FileName=$exe
        $info.Arguments="--frontier-$Workload"+$(if($variant -eq 'cap4'){'-cap4'}else{''})
        $info.WorkingDirectory=[IO.Path]::GetDirectoryName($exe)
        $info.UseShellExecute=$false
        $info.CreateNoWindow=$true
        $info.RedirectStandardOutput=$true
        $info.RedirectStandardError=$true
        $info.EnvironmentVariables['VESPER_PHASE_TIMINGS']='0'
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
            $lines=@($stdout -split '\r?\n'|Where-Object {$_ -like 'FAIRNESS *'})
            if($lines.Count -ne 1 -or $lines[0] -notmatch ' verified=2$'){throw "Missing verified result: $name"}
            $meta+=[pscustomobject]@{name=$name;workload=$Workload;pair=$pair;variant=$variant;sha256=(Get-FileHash -LiteralPath $exe).Hash;utc=[DateTime]::UtcNow.ToString('o');freePhysicalKiB=$os.FreePhysicalMemory;freeVirtualKiB=$os.FreeVirtualMemory;cpuPercent=@($cpu|ForEach-Object {$_.LoadPercentage});result=$lines[0]}
            $meta|ConvertTo-Json -Depth 5|Set-Content -LiteralPath (Join-Path $evidence 'metadata.json') -Encoding UTF8
            Write-Output "$name $($lines[0])"
        }finally{
            if($null -ne $p){if(-not $p.HasExited){$p.Kill();$p.WaitForExit()};$p.Dispose()}
        }
    }
}
Write-Output 'FRONTIER_FAIRNESS_CAMPAIGN verified=true'
