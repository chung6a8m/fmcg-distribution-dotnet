$ErrorActionPreference = 'Stop'
$root = Join-Path $PSScriptRoot '../..'
$writer = Join-Path $root 'scripts/Write-App03HttpComparisonReceipt.ps1'
$workflow = Get-Content -LiteralPath (Join-Path $root '.github/workflows/app03-http-investigation.yml') -Raw
# Guard the real workflow wiring, not a test-only copy of the upload manifest.
$checkoutIndex = $workflow.IndexOf('      - name: Checkout')
$initIndex = $workflow.IndexOf('      - name: Record diagnostic source, attempt and arm')
$setupIndex = $workflow.IndexOf('      - name: Use runner temporary NuGet package directory')
$finalIndex = $workflow.IndexOf('      - name: Record outcome without replacing it')
$uploadIndex = $workflow.IndexOf('      - name: Preserve diagnostic evidence even on failure')
if ($checkoutIndex -lt 0 -or $initIndex -le $checkoutIndex -or $setupIndex -le $initIndex -or
    $finalIndex -le $setupIndex -or $uploadIndex -le $finalIndex -or
    $workflow.Substring($finalIndex, $uploadIndex - $finalIndex) -notmatch 'if: always\(\)' -or
    $workflow.Substring($uploadIndex) -notmatch 'if: always\(\)' -or
    $workflow.Substring($uploadIndex) -notmatch '(?m)^\s+TestResults/LAB-E02/\*\.json\s*$' -or
    $workflow.Substring($uploadIndex) -notmatch '(?m)^\s+TestResults/app03-http-comparison\.json\s*$') {
    throw 'Early-failure comparison evidence is not retained by the workflow.'
}

$temp = Join-Path ([IO.Path]::GetTempPath()) ('app03-comparison-test-' + [Guid]::NewGuid().ToString('N'))
$names = @('GITHUB_SHA', 'SOURCE_HEAD', 'GITHUB_RUN_ID', 'GITHUB_RUN_ATTEMPT',
    'SCENARIO', 'ARM', 'ITERATION', 'SETUP_OUTCOME', 'SCENARIO_OUTCOME', 'ORIGINAL_JOB_STATUS')
$saved = @{}
foreach ($name in $names) { $saved[$name] = [Environment]::GetEnvironmentVariable($name) }
try {
    $env:GITHUB_SHA = (git -C $root rev-parse HEAD).Trim()
    if ($LASTEXITCODE -ne 0) { throw 'Cannot obtain test checkout SHA.' }
    $env:SOURCE_HEAD = 'a' * 40
    $env:GITHUB_RUN_ID = '123456'
    $env:GITHUB_RUN_ATTEMPT = '2'
    $env:SCENARIO = 'VerifySettlement'
    $env:ARM = 'instrumented'
    $env:ITERATION = '2'
    $cases = @(
        @('skipped', 'skipped', 'failure', 'FAILED', 'NOT_EXECUTED'),
        @('failure', 'skipped', 'failure', 'FAILED', 'NOT_EXECUTED'),
        @('skipped', 'skipped', 'cancelled', 'CANCELLED', 'NOT_EXECUTED'),
        @('success', 'success', 'success', 'COMPLETED', 'PASS'),
        @('success', 'failure', 'failure', 'COMPLETED', 'FAIL'),
        @('success', 'cancelled', 'cancelled', 'COMPLETED', 'CANCELLED'),
        @('success', 'skipped', 'failure', 'COMPLETED', 'NOT_EXECUTED')
    )
    for ($i = 0; $i -lt $cases.Count; $i++) {
        $case = $cases[$i]
        $path = Join-Path $temp "cell-$i/TestResults/app03-http-comparison.json"
        & $writer -Phase Initialize -ReceiptPath $path
        $before = Get-Content -LiteralPath $path -Raw | ConvertFrom-Json
        if ($before.sourceHead -cne $env:SOURCE_HEAD -or $before.checkout -cne $env:GITHUB_SHA -or
            $before.run -cne '123456' -or $before.attempt -cne '2' -or
            $before.scenario -cne 'VerifySettlement' -or $before.arm -cne 'instrumented' -or
            $before.iteration -ne 2 -or -not $before.witnessEnabled -or
            $before.setupDisposition -cne 'NOT_COMPLETED' -or $before.scenarioDisposition -cne 'NOT_EXECUTED') {
            throw 'Invalid initialized comparison receipt.'
        }
        # First case models a bootstrap failure before scenario execution, with a
        # redacted collector JSON emitted next to the initialized receipt.
        if ($i -eq 0) {
            $collector = Join-Path (Split-Path $path) 'LAB-E02'
            New-Item -ItemType Directory -Path $collector | Out-Null
            '{"status":"SYNTHETIC_TEST_FIXTURE"}' | Set-Content -LiteralPath (Join-Path $collector 'localdb-test.json')
        }
        $env:SETUP_OUTCOME = $case[0]
        $env:SCENARIO_OUTCOME = $case[1]
        $env:ORIGINAL_JOB_STATUS = $case[2]
        & $writer -Phase Finalize -ReceiptPath $path
        $after = Get-Content -LiteralPath $path -Raw | ConvertFrom-Json
        foreach ($field in @('schema', 'sourceHead', 'checkout', 'run', 'attempt', 'scenario', 'arm', 'iteration', 'witnessEnabled', 'utc')) {
            if ($before.$field -cne $after.$field) { throw "Comparison identity changed: $field" }
        }
        if ($after.setupOutcome -cne $case[0] -or $after.scenarioOutcome -cne $case[1] -or
            $after.originalJobStatus -cne $case[2] -or $after.setupDisposition -cne $case[3] -or
            $after.scenarioDisposition -cne $case[4] -or -not $after.endedUtc) {
            throw "Invalid comparison disposition for case $i."
        }
        if ($i -eq 0 -and -not (Test-Path -LiteralPath (Join-Path $collector 'localdb-test.json') -PathType Leaf)) {
            throw 'Finalization removed the early-failure collector report.'
        }
    }
    $missingRejected = $false
    try { & $writer -Phase Finalize -ReceiptPath (Join-Path $temp 'missing.json') }
    catch { $missingRejected = $true }
    if (-not $missingRejected) { throw 'Missing comparison receipt silently accepted.' }
    Write-Host 'APP-03 early-failure comparison retention: seven disposition cases and missing receipt passed.'
} finally {
    foreach ($name in $names) { [Environment]::SetEnvironmentVariable($name, $saved[$name]) }
    if (Test-Path -LiteralPath $temp) { Remove-Item -LiteralPath $temp -Recurse -Force }
}
