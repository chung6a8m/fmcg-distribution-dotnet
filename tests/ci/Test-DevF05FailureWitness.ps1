# Hosted diagnostic regression only: never re-run a command or rewrite original JUnit.
$ErrorActionPreference = 'Stop'
function Require([bool] $condition, [string] $message) {
    if (!$condition) { throw "F189 regression: $message" }
}
function One([string] $root, [string] $name) {
    $matches = @(Get-ChildItem -LiteralPath $root -Recurse -File -Filter $name)
    Require ($matches.Count -eq 1) "expected exactly one $name"
    return $matches[0]
}
function Read-Json([string] $path) { Get-Content -LiteralPath $path -Raw | ConvertFrom-Json }
$arm = $env:ARM
Require ($arm -cin @('controlled-applied','controlled-rejected','controlled-missing-row','controlled-missing-handoff','controlled-sql-timeout')) 'invalid arm'
Require ($env:CONTROLLED_OUTCOME -ceq 'failure') 'original scenario must fail'
$comparison = Read-Json 'TestResults/dev-f05-comparison.json'
Require ($comparison.schema -ceq 'DEV_F05_CONTROLLED_V1' -and $comparison.arm -ceq $arm -and $comparison.checkout -ceq $env:GITHUB_SHA -and $comparison.run -ceq $env:GITHUB_RUN_ID -and $comparison.attempt -ceq $env:GITHUB_RUN_ATTEMPT) 'comparison identity'
$stateFile = One 'TestResults/dev-f05' 'f05-load-failure-state.json'
$state = Read-Json $stateFile.FullName
Require ($state.schema -ceq 'DEV_F05_LOAD_FAILURE_V1' -and $state.control -ceq $arm -and $state.source -ceq $comparison.checkout -and $state.runId -cmatch '^[0-9a-f]{32}$' -and $state.tenant -ceq 'tenant-a' -and $state.origin -ceq 'browser-exit' -and $state.browserExitCode -ne 0 -and $null -ne $state.browserExitCode) 'failure identity or original browser exit'
$run = $state.runId
$dir = Join-Path 'TestResults/dev-f05' $run
$browserDir = Join-Path 'web/test-results-app02c5' $run
$hostReceipt = Read-Json (Join-Path $dir 'f05-load-host.json')
$cleanup = Read-Json (Join-Path $dir 'f05-load-cleanup.json')
$observer = Read-Json (Join-Path $dir 'd2-peer-browser-tenant-a-observer.json')
$observerCleanup = Read-Json (Join-Path $dir 'd2-peer-browser-tenant-a-cleanup.json')
foreach ($receipt in @($hostReceipt,$cleanup,$observer,$observerCleanup)) {
    Require ($receipt.source -ceq $comparison.checkout -and $receipt.runId -ceq $run -and $receipt.tenant -ceq 'tenant-a') 'receipt source/run/tenant'
}
Require ($hostReceipt.control -ceq $arm -and $hostReceipt.observerStarted -eq $true -and $observer.status -ceq 'ready') 'observer not ready'
Require ($observerCleanup.cleanup -ceq 'exited' -and $observerCleanup.exitCode -eq 0) 'observer cleanup'
Require ($cleanup.control -ceq $arm -and $cleanup.cleanupSucceeded -eq $true -and $cleanup.handoffRemoved -eq $true -and $cleanup.captureAttempted -eq $true) 'parent cleanup'
Require (!(Test-Path -LiteralPath (Join-Path $env:RUNNER_TEMP "dev-f05-$run-command.private"))) 'private handoff remains'
Require (@(Get-ChildItem -LiteralPath $dir,$browserDir -Recurse -File -Filter '*.private').Count -eq 0) 'private file in artifact roots'
Require (!(Test-Path -LiteralPath (Join-Path $dir 'sql-result.json'))) 'negative must not create success oracle'
[xml] $junit = Get-Content -LiteralPath (Join-Path $browserDir 'junit.xml') -Raw
# Playwright classifies an explicit Error (rather than an expect assertion)
# as a JUnit error. Require exactly that single intentional error, not a
# generic nonzero result, and keep original JUnit and scenario FAIL.
Require ($junit.testsuites.tests -eq '1' -and $junit.testsuites.failures -eq '0' -and $junit.testsuites.skipped -eq '0' -and $junit.testsuites.errors -eq '1') 'JUnit must retain one original intentional error'
$errorNodes = @($junit.SelectNodes('//testcase/error'))
Require ($errorNodes.Count -eq 1 -and $junit.SelectNodes('//testcase/failure').Count -eq 0 -and $errorNodes[0].GetAttribute('type') -ceq 'Error' -and $errorNodes[0].GetAttribute('message') -ceq "F189_INTENTIONAL_$arm" -and $errorNodes[0].InnerText.Contains("F189_INTENTIONAL_$arm")) 'unexpected browser failure (not intended control)'
$browserFile = One $browserDir 'f05-load-browser.ndjson'
$rows = @(Get-Content -LiteralPath $browserFile.FullName | ForEach-Object { $_ | ConvertFrom-Json })
foreach ($row in $rows) {
    Require ($row.source -ceq $comparison.checkout -and $row.runId -ceq $run -and $row.tenant -ceq 'tenant-a') 'browser identity'
}
Require (@($rows | Where-Object phase -CEQ 'controlled-failure').Count -eq 1) 'controlled boundary'
$loads = @($rows | Where-Object { $_.route -ceq 'C3_LOAD' -and $_.phase -ceq 'network-start' })
$expectedSends = if ($arm -ceq 'controlled-missing-handoff') { 0 } else { 1 }
Require ($loads.Count -eq $expectedSends) 'original Load send count'
Require (@($rows | Where-Object phase -CEQ 'additional-load-observed').Count -eq 0) 'extra load'
if ($expectedSends -eq 1) {
    $id = $loads[0].id
    Require ($id -cmatch '^[0-9a-f]{32}$') 'load correlation'
    $expectedHttp = switch ($arm) { 'controlled-rejected' {422} 'controlled-missing-row' {400} default {200} }
    Require (@($rows | Where-Object { $_.id -ceq $id -and $_.phase -ceq 'network-headers' -and $_.status -eq $expectedHttp }).Count -eq 1) 'load response'
    Require (@($rows | Where-Object { $_.id -ceq $id -and $_.phase -ceq 'network-finished' }).Count -eq 1) 'load terminal'
    Require (@($rows | Where-Object { $_.id -ceq $id -and $_.phase -ceq 'private-handoff-captured' }).Count -eq 1) 'original command handoff'
}
if ($arm -ceq 'controlled-missing-handoff') {
    Require ($state.disposition -ceq 'NOT_CAPTURED' -and $state.durableOutcomeKnown -eq $false -and $state.ownershipVerified -eq $false) 'missing handoff must remain incomplete'
} elseif ($arm -ceq 'controlled-sql-timeout') {
    Require ($state.disposition -ceq 'SQL_UNAVAILABLE' -and $state.sqlNumber -eq -2 -and $state.blockHeld -eq $true -and $state.ownershipVerified -eq $true -and $state.durableOutcomeKnown -eq $false) 'real bounded SQL timeout must remain incomplete'
} else {
    Require ($state.disposition -ceq 'OBSERVED_READ_COMMITTED' -and $state.ownershipVerified -eq $true -and $state.blockHeld -eq $false) 'owned read'
    $row = $state.row
    $expected = switch ($arm) {
        'controlled-applied' { @(1,1,0,1,2,0,2) }
        'controlled-rejected' { @(1,0,1,0,0,2,0) }
        'controlled-missing-row' { @(0,0,0,0,0,2,0) }
    }
    $actual = @($row.CommandRows,$row.AppliedRows,$row.RejectedRows,$row.LoadSources,$row.LoadLedgerEffects,$row.Main,$row.Truck)
    Require ($actual.Count -eq $expected.Count) 'SQL cell count'
    for ($i = 0; $i -lt $expected.Count; $i++) {
        Require ($null -ne $actual[$i] -and $actual[$i] -eq $expected[$i]) "SQL cell $i mismatch"
    }
    Require ($state.durableOutcomeKnown -eq ($arm -cne 'controlled-missing-row')) 'missing row is not a durable outcome'
}
[ordered]@{schema='DEV_F05_FAILURE_REGRESSION_V1'; sourceHead=$comparison.sourceHead; checkout=$comparison.checkout; run=$comparison.run; attempt=$comparison.attempt; arm=$arm; runId=$run; originalScenarioDisposition='FAIL'; regressionDisposition='PASS'; loadSends=$loads.Count; readDisposition=$state.disposition; durableOutcomeKnown=$state.durableOutcomeKnown; cleanupVerified=$true; utc=[DateTime]::UtcNow.ToString('O')} |
    ConvertTo-Json | Set-Content -LiteralPath 'TestResults/dev-f05-controlled-regression.json' -Encoding utf8
