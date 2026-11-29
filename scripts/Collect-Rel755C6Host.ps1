[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_OS -cne 'Windows' -or
    $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or $env:GITHUB_EVENT_NAME -cne 'pull_request' -or
    $env:FMCG_REL755C6_WITNESS -cne '1' -or $env:GITHUB_SHA -cnotmatch '^[0-9a-f]{40}$' -or
    $env:GITHUB_RUN_ID -notmatch '^[1-9][0-9]*$' -or $env:GITHUB_RUN_ATTEMPT -notmatch '^[1-9][0-9]*$') {
    throw 'Hosted diagnostic only'
}
$dir = Join-Path (Get-Location).Path 'TestResults'
if (!(Test-Path $dir -PathType Container) -or ((Get-Item $dir).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
    throw 'Unowned output'
}
$path = Join-Path $dir 'rel755c6-host.ndjson'
$stop = Join-Path $dir 'rel755c6-host.stop'
if ((Test-Path $path) -or (Test-Path $stop)) { throw 'Host collector output already exists' }
$writer = [IO.StreamWriter]::new([IO.File]::Open($path,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::Read))
$watch = [Diagnostics.Stopwatch]::StartNew()
$ordinal = 0
function Write-Row([string]$kind, $data) {
    $script:ordinal++
    $row = [ordered]@{schema='REL755C6_HOST_V1'; source=$env:GITHUB_SHA; run=$env:GITHUB_RUN_ID;
        attempt=$env:GITHUB_RUN_ATTEMPT; collectorPid=$PID; ordinal=$script:ordinal; kind=$kind;
        utc=[DateTime]::UtcNow.ToString('O'); elapsedMs=$watch.Elapsed.TotalMilliseconds; data=$data}
    $writer.WriteLine(($row | ConvertTo-Json -Depth 6 -Compress))
    $writer.Flush()
}
try {
    Write-Row 'start' @{intervalMs=1000; scope='runner-wide-logical-disk-and-cpu'; maxSeconds=1200}
    while (!(Test-Path $stop) -and $watch.Elapsed.TotalSeconds -lt 1200 -and $ordinal -lt 1200) {
        $begin=[DateTime]::UtcNow.ToString('O')
        $disk=$null; $cpu=$null; $queue=$null; $errors=@()
        $diskStart=[DateTime]::UtcNow.ToString('O')
        try {
            $disk=@(Get-CimInstance -ClassName Win32_PerfRawData_PerfDisk_LogicalDisk -OperationTimeoutSec 2 |
                Where-Object { $_.Name -cmatch '^[A-Z]:$' } | Select-Object -First 26 |
                ForEach-Object { [ordered]@{drive=$_.Name;timestampPerfTime=$_.Timestamp_PerfTime;
                    frequencyPerfTime=$_.Frequency_PerfTime; avgDiskSecPerRead=$_.AvgDisksecPerRead;
                    avgDiskSecPerReadBase=$_.AvgDisksecPerRead_Base; avgDiskSecPerWrite=$_.AvgDisksecPerWrite;
                    avgDiskSecPerWriteBase=$_.AvgDisksecPerWrite_Base; diskReads=$_.DiskReadsPersec;
                    diskWrites=$_.DiskWritesPersec; currentDiskQueueLength=$_.CurrentDiskQueueLength} })
        } catch { $errors+='diskUnavailable' }
        $diskEnd=[DateTime]::UtcNow.ToString('O')
        $cpuStart=[DateTime]::UtcNow.ToString('O')
        try {
            $p=Get-CimInstance -ClassName Win32_PerfRawData_PerfOS_Processor -Filter "Name='_Total'" -OperationTimeoutSec 2
            if ($null -ne $p) { $cpu=@{timestamp100ns=$p.Timestamp_Sys100NS; percentProcessorTime=$p.PercentProcessorTime} }
        } catch { $errors+='cpuUnavailable' }
        try {
            $q=Get-CimInstance -ClassName Win32_PerfRawData_PerfOS_System -OperationTimeoutSec 2
            if ($null -ne $q) { $queue=$q.ProcessorQueueLength }
        } catch { $errors+='queueUnavailable' }
        Write-Row 'sample' @{startedUtc=$begin;diskStartedUtc=$diskStart;diskEndedUtc=$diskEnd;
            cpuStartedUtc=$cpuStart;cpuEndedUtc=[DateTime]::UtcNow.ToString('O');disk=$disk;cpu=$cpu;
            processorQueueLength=$queue;unavailable=$errors}
        Start-Sleep -Milliseconds 1000
    }
    Write-Row 'stop' @{reason=$(if (Test-Path $stop) {'parentEnded'} else {'budget'})}
} finally { $writer.Dispose() }
