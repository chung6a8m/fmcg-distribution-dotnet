[CmdletBinding()]
param()
$ErrorActionPreference='Stop'
if ($env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or
    $env:RUNNER_OS -cne 'Windows' -or $env:GITHUB_EVENT_NAME -cne 'pull_request' -or
    $env:FMCG_REL755C6_WITNESS -cne '1') { throw 'Hosted diagnostic only' }
$job=$null
$started=[DateTime]::UtcNow.ToString('O')
$cleanup='notStarted'
try {
    try {
        $job=Start-Job -FilePath "$PSScriptRoot/Collect-Rel755C6Host.ps1" -WorkingDirectory (Get-Location).Path
    } catch { Write-Warning 'Host collector unavailable' }
    # Original launcher, exactly once; no diagnostic retry or increased request deadline.
    & "$PSScriptRoot/Run-App02D2.ps1"
    if ($LASTEXITCODE -ne 0) { throw 'Original D2 launcher failed' }
} finally {
    try {
        if ($null -ne $job) {
            New-Item -Path TestResults/rel755c6-host.stop -ItemType File -ErrorAction Stop | Out-Null
            if ($null -eq (Wait-Job $job -Timeout 8)) { Stop-Job $job; $cleanup='forced' }
            else { $cleanup=$job.State.ToString() }
        }
    } catch { $cleanup='unconfirmed' }
    finally {
        if ($null -ne $job) {
            try { Remove-Job $job -Force -ErrorAction Stop } catch { $cleanup='unconfirmed' }
        }
        try {
            [ordered]@{schema='REL755C6_HOST_CLEANUP_V1';source=$env:GITHUB_SHA;run=$env:GITHUB_RUN_ID;
                attempt=$env:GITHUB_RUN_ATTEMPT;startedUtc=$started;endedUtc=[DateTime]::UtcNow.ToString('O');
                cleanup=$cleanup} | ConvertTo-Json | Set-Content TestResults/rel755c6-host-cleanup.json -Encoding utf8
        } catch { Write-Warning 'Host cleanup receipt unavailable' }
    }
}
