param(
    [Parameter(Mandatory)]
    [ValidateSet('Initialize', 'Finalize')]
    [string]$Phase,
    [string]$ReceiptPath = (Join-Path $PSScriptRoot '../TestResults/app03-http-comparison.json')
)
$ErrorActionPreference = 'Stop'

# Only source-bound identifiers and fixed status values enter this receipt.
# Never include exception text, environment dumps, connection strings or tokens.
if ($Phase -ceq 'Initialize') {
    $checkout = (git -C (Join-Path $PSScriptRoot '..') rev-parse HEAD).Trim()
    if ($LASTEXITCODE -ne 0 -or $checkout -cne $env:GITHUB_SHA -or
        $checkout -cnotmatch '^[0-9a-f]{40}$' -or $env:SOURCE_HEAD -cnotmatch '^[0-9a-f]{40}$' -or
        $env:GITHUB_RUN_ID -cnotmatch '^[1-9][0-9]*$' -or $env:GITHUB_RUN_ATTEMPT -cnotmatch '^[1-9][0-9]*$' -or
        $env:SCENARIO -cnotin @('VerifyField', 'VerifySettlement') -or
        $env:ARM -cnotin @('baseline', 'instrumented') -or $env:ITERATION -cnotin @('1', '2')) {
        throw 'Invalid APP-03 comparison source or matrix identity.'
    }
    $receipt = [ordered]@{
        schema = 'APP03_HTTP_COMPARISON_V1'; sourceHead = $env:SOURCE_HEAD; checkout = $checkout
        run = $env:GITHUB_RUN_ID; attempt = $env:GITHUB_RUN_ATTEMPT
        scenario = $env:SCENARIO; arm = $env:ARM; iteration = [int]$env:ITERATION
        witnessEnabled = ($env:ARM -ceq 'instrumented')
        utc = [DateTime]::UtcNow.ToString('O')
        setupDisposition = 'NOT_COMPLETED'
        scenarioDisposition = 'NOT_EXECUTED'
        scenarioOutcome = 'not_started'
    }
    Write-Host "Diagnostic only: source=$env:SOURCE_HEAD checkout=$checkout run=$env:GITHUB_RUN_ID attempt=$env:GITHUB_RUN_ATTEMPT scenario=$env:SCENARIO arm=$env:ARM iteration=$env:ITERATION"
} else {
    if (-not (Test-Path -LiteralPath $ReceiptPath -PathType Leaf)) {
        throw 'APP-03 comparison receipt missing; evidence incomplete.'
    }
    $receipt = Get-Content -LiteralPath $ReceiptPath -Raw | ConvertFrom-Json -AsHashtable
    if ($receipt.schema -cne 'APP03_HTTP_COMPARISON_V1' -or
        $receipt.setupDisposition -cne 'NOT_COMPLETED' -or $receipt.scenarioOutcome -cne 'not_started') {
        throw 'Unexpected APP-03 comparison receipt state.'
    }
    $allowed = @('success', 'failure', 'cancelled', 'skipped')
    $setup = if ($env:SETUP_OUTCOME -cin $allowed) { $env:SETUP_OUTCOME } else { 'not_recorded' }
    $scenario = if ($env:SCENARIO_OUTCOME -cin $allowed) { $env:SCENARIO_OUTCOME } else { 'not_recorded' }
    $job = if ($env:ORIGINAL_JOB_STATUS -cin @('success', 'failure', 'cancelled')) { $env:ORIGINAL_JOB_STATUS } else { 'not_recorded' }
    $receipt.setupOutcome = $setup
    $receipt.originalJobStatus = $job
    $receipt.setupDisposition = if ($setup -ceq 'success') { 'COMPLETED' }
        elseif ($setup -ceq 'failure' -or $job -ceq 'failure') { 'FAILED' }
        elseif ($setup -ceq 'cancelled' -or $job -ceq 'cancelled') { 'CANCELLED' }
        else { 'NOT_COMPLETED' }
    $receipt.scenarioOutcome = $scenario
    $receipt.scenarioDisposition = if ($receipt.setupDisposition -cne 'COMPLETED') { 'NOT_EXECUTED' }
        else {
            switch -CaseSensitive ($scenario) {
                'success' { 'PASS' }
                'failure' { 'FAIL' }
                'cancelled' { 'CANCELLED' }
                default { 'NOT_EXECUTED' }
            }
        }
    $receipt.endedUtc = [DateTime]::UtcNow.ToString('O')
}

# A failed finalization must not truncate the initialized receipt.
$fullPath = [IO.Path]::GetFullPath($ReceiptPath)
[IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($fullPath)) | Out-Null
$temporary = "$fullPath.$([Guid]::NewGuid().ToString('N')).tmp"
try {
    $receipt | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $temporary -Encoding utf8
    [IO.File]::Move($temporary, $fullPath, $true)
} finally {
    [IO.File]::Delete($temporary)
}
