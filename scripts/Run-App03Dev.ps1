[CmdletBinding()]
param(
    [ValidateSet('Start', 'Stop', 'Resume', 'Remove', 'NextDay', 'Verify', 'VerifyWorkspace', 'VerifyHandoff', 'VerifyField', 'VerifySettlement', 'VerifyFinance', 'VerifyAcceptance', 'VerifyCloseReadiness', 'VerifyCloseReadinessUpgrade', 'VerifyTripClosure', 'VerifyASuccessor', 'VerifyDailyClose', 'VerifyB01E3Admission', 'VerifyB01E3OwnerPreparation', 'VerifyB01E3OwnerWarehouse', 'VerifyB01E3W1Address', 'VerifyB01E3W2Cash', 'VerifyB01E3W3BProduct', 'VerifyB01E3W3CProduct', 'VerifyB01E3W3DIntegrated', 'CheckOwnerTrial', 'VerifyB01E4Preparation', 'AdvanceTrialCutoff', 'ProvisionTrialCaseRoles')]
    [string] $Action = 'Start',
    [ValidatePattern('^[a-f0-9]{32}$')]
    [string] $RunId,
    [string] $BusinessDate,
    [switch] $CloseReadiness,
    [switch] $TripClosure,
    [switch] $ASuccessor,
    [ValidateSet('CashOnlyB','MixedAB')]
    [string] $OwnerTrialPreparation,
    [ValidateSet('tenant-a','tenant-b')]
    [string] $CaseTenant,
    [guid] $CaseTrip
)

$ErrorActionPreference = 'Stop'
$requiresRunId = $Action -in 'Stop', 'Resume', 'Remove', 'NextDay', 'AdvanceTrialCutoff', 'ProvisionTrialCaseRoles'
if ($requiresRunId -ne [bool] $RunId) {
    throw 'Supply -RunId for Stop, Resume, Remove, NextDay, AdvanceTrialCutoff or ProvisionTrialCaseRoles only.'
}
if (($Action -in 'NextDay','AdvanceTrialCutoff') -ne [bool] $BusinessDate) {
    throw 'Supply -BusinessDate (yyyy-MM-dd) for NextDay or AdvanceTrialCutoff only.'
}
if (@($CloseReadiness, $TripClosure, $ASuccessor).Where({ $_.IsPresent }).Count -gt 1) {
    throw 'Choose one APP-05 profile switch.'
}
if (($CloseReadiness -or $TripClosure -or $ASuccessor) -and $Action -notin 'Start', 'Resume') {
    throw 'Supply -CloseReadiness, -TripClosure or -ASuccessor only for Start or Resume. NextDay reads the persisted profile.'
}
if ($OwnerTrialPreparation -and ($Action -ne 'Start' -or $CloseReadiness -or $TripClosure -or $ASuccessor)) {
    throw 'OwnerTrialPreparation requires a fresh Start without other profile switches.'
}
if ($Action -eq 'ProvisionTrialCaseRoles') {
    if (!$CaseTenant -or !$PSBoundParameters.ContainsKey('CaseTrip') -or $CaseTrip -eq [guid]::Empty) {
        throw 'ProvisionTrialCaseRoles requires explicit -CaseTenant and -CaseTrip.'
    }
} elseif ($PSBoundParameters.ContainsKey('CaseTenant') -or $PSBoundParameters.ContainsKey('CaseTrip')) {
    throw 'CaseTenant and CaseTrip are only supported for ProvisionTrialCaseRoles.'
}
# Read-only admission assessment. Never start LocalDB, build or create a session here.
# A successful W3D evidence run is not an Owner trial authorization.
if ($Action -eq 'CheckOwnerTrial') {
    $repo = Split-Path -Parent $PSScriptRoot
    $source = git -C $repo rev-parse HEAD
    if ($LASTEXITCODE -ne 0 -or $source -cnotmatch '\A[a-f0-9]{40}\z') {
        throw 'Cannot resolve source commit.'
    }
    $changes = git -C $repo status --porcelain --untracked-files=all
    if ($LASTEXITCODE -ne 0) { throw 'Cannot check source state.' }
    [ordered]@{
        schema = 'B01E4_OWNER_TRIAL_PREFLIGHT_V1'
        sourceHeadSha = $source
        cleanSource = !$changes
        windows = [bool]$IsWindows
        admission = 'OWNER_LOT_WRITE_DISABLED'
        disposition = 'BLOCKED'
        blockers = @(
            'NEGATIVE_MATRIX_INCOMPLETE',
            'PREPARATION_PROFILE_NOT_QUALIFIED_FOR_ADMISSION',
            'CASE_ROLE_PROVISIONING_NOT_QUALIFIED',
            'PRODUCT_CUTOFF_NOT_QUALIFIED',
            'FINAL_HEAD_AND_LAPTOP_NOT_VERIFIED'
        )
    } | ConvertTo-Json -Depth 3
    throw 'Owner DEV trial not admitted; no session or database was opened.'
}
if ($Action -eq 'Stop') {
    if (!$IsWindows) { throw 'The APP-03 session requires Windows.' }
    if ($RunId -cnotmatch '\A[a-f0-9]{32}\z') { throw 'Invalid RunId.' }
    $app03Home = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'FmcgDms/App03Dev'
    $folder = Join-Path $app03Home $RunId
    $manifestPath = Join-Path $folder 'session.json'
    $lockPath = Join-Path $app03Home "$RunId.lock"
    $signalName = "Local\FmcgDms.APP03.$RunId"

    function Assert-StopManifest {
        if (![IO.File]::Exists($manifestPath)) { throw 'APP-03 session manifest does not exist.' }
        if ([IO.File]::GetAttributes($folder).HasFlag([IO.FileAttributes]::ReparsePoint)) {
            throw 'APP-03 session directory cannot be a reparse point.'
        }
        $file = [IO.File]::Open($manifestPath, 'Open', 'Read', [IO.FileShare]::Read -bor [IO.FileShare]::Delete)
        try {
            $reader = [IO.StreamReader]::new($file)
            try { $manifest = $reader.ReadToEnd() | ConvertFrom-Json -AsHashtable }
            finally { $reader.Dispose() }
        }
        finally { $file.Dispose() }
        if ($manifest.Format -cne 'APP-03-session-v1' -or $manifest.RunId -cne $RunId) {
            throw 'APP-03 session manifest does not match this run.'
        }
    }

    Assert-StopManifest
    $wait = [Diagnostics.Stopwatch]::StartNew()
    while ($wait.Elapsed.TotalSeconds -lt 30) {
        $sessionLock = $null
        try { $sessionLock = [IO.File]::Open($lockPath, 'OpenOrCreate', 'ReadWrite', 'None') }
        catch [IO.IOException] { }
        if ($null -ne $sessionLock) {
            try { Assert-StopManifest }
            finally { $sessionLock.Dispose() }
            Write-Host "APP-03 DEV stopped $RunId; databases retained."
            return
        }

        $stopSignal = $null
        try { $stopSignal = [Threading.EventWaitHandle]::OpenExisting($signalName) }
        catch [Threading.WaitHandleCannotBeOpenedException] { }
        if ($null -ne $stopSignal) {
            try { [void] $stopSignal.Set() }
            finally { $stopSignal.Dispose() }
        }
        Start-Sleep -Milliseconds 100
    }
    throw 'APP-03 launcher did not stop within 30 seconds.'
}

$repo = Split-Path -Parent $PSScriptRoot
$previousAcceptanceTree = $env:APP03_ACCEPTANCE_TREE
$previousApp05EvidenceTree = $env:APP05_EVIDENCE_TREE
Push-Location -LiteralPath $repo
try {
    $source = git rev-parse HEAD
    if ($LASTEXITCODE -ne 0) { throw 'Cannot resolve source commit.' }
    $changes = git status --porcelain --untracked-files=all
    if ($LASTEXITCODE -ne 0) { throw 'Cannot check source state.' }
    if ($changes) {
        if ($OwnerTrialPreparation -or $Action -in 'AdvanceTrialCutoff','ProvisionTrialCaseRoles') { throw 'Trial preparation requires a clean source.' }
        $source += '+working-tree'
    }
    if ($Action -in 'VerifyAcceptance', 'VerifyCloseReadiness', 'VerifyCloseReadinessUpgrade', 'VerifyTripClosure', 'VerifyASuccessor', 'VerifyDailyClose') {
        $evidenceTree = if (!$changes) {
            git rev-parse 'HEAD^{tree}'
            if ($LASTEXITCODE -ne 0) { throw 'Cannot resolve the evidence source tree.' }
        } else { '' }
        if ($Action -eq 'VerifyAcceptance') { $env:APP03_ACCEPTANCE_TREE = $evidenceTree }
        else { $env:APP05_EVIDENCE_TREE = $evidenceTree }
    }

    $demo = 'src/FmcgDms.Demo/bin/Release/net10.0/FmcgDms.Demo.dll'
    . (Join-Path $PSScriptRoot 'Use-CiPrebuiltDemo.ps1')
    $usePrebuilt = Test-CiPrebuiltDemo -RepositoryRoot $repo -SourceCommit $source
    if (!$usePrebuilt -and ($Action -ne 'Remove' -or !(Test-Path -LiteralPath $demo))) {
        dotnet build src/FmcgDms.Demo/FmcgDms.Demo.csproj -c Release
        if ($LASTEXITCODE -ne 0) { throw 'APP-03 DEV host build failed.' }
    }
    sqllocaldb start MSSQLLocalDB
    if ($LASTEXITCODE -ne 0) { throw 'MSSQLLocalDB did not start.' }
    $id = if ($RunId) { $RunId } else { '-' }
    $actionName = [char]::ToUpperInvariant($Action[0]) + $Action.Substring(1).ToLowerInvariant()
    $sessionArgs = @('App03Session', $actionName, $repo, $source, $id)
    if ($Action -eq 'NextDay') { $sessionArgs[1] = 'NextDay'; $sessionArgs += $BusinessDate }
    if ($Action -eq 'AdvanceTrialCutoff') { $sessionArgs[1] = 'AdvanceTrialCutoff'; $sessionArgs += $BusinessDate }
    if ($Action -eq 'ProvisionTrialCaseRoles') {
        $sessionArgs[1] = 'ProvisionTrialCaseRoles'
        $sessionArgs += @($CaseTenant.ToLowerInvariant(), $CaseTrip.ToString('D'))
    }
    if ($Action -eq 'VerifyWorkspace') { $sessionArgs[1] = 'VerifyWorkspace' }
    if ($Action -eq 'VerifyHandoff') { $sessionArgs[1] = 'VerifyHandoff' }
    if ($Action -eq 'VerifyField') { $sessionArgs[1] = 'VerifyField' }
    if ($Action -eq 'VerifySettlement') { $sessionArgs[1] = 'VerifySettlement' }
    if ($Action -eq 'VerifyAcceptance') { $sessionArgs[1] = 'VerifyAcceptance' }
    if ($Action -eq 'VerifyFinance') { $sessionArgs[1] = 'VerifyFinance' }
    if ($Action -eq 'VerifyCloseReadiness') { $sessionArgs[1] = 'VerifyCloseReadiness' }
    if ($Action -eq 'VerifyCloseReadinessUpgrade') { $sessionArgs[1] = 'VerifyCloseReadinessUpgrade' }
    if ($Action -in 'VerifyTripClosure', 'VerifyASuccessor', 'VerifyDailyClose', 'VerifyB01E3Admission', 'VerifyB01E3OwnerPreparation', 'VerifyB01E3OwnerWarehouse', 'VerifyB01E3W1Address', 'VerifyB01E3W2Cash', 'VerifyB01E3W3BProduct', 'VerifyB01E3W3CProduct', 'VerifyB01E3W3DIntegrated', 'VerifyB01E4Preparation') { $sessionArgs[1] = $Action }
    if ($OwnerTrialPreparation) { $sessionArgs += @('OwnerTrialPreparation', $OwnerTrialPreparation) }
    elseif ($ASuccessor) { $sessionArgs += 'ASuccessor' }
    elseif ($TripClosure) { $sessionArgs += 'TripClosure' }
    elseif ($CloseReadiness) { $sessionArgs += 'CloseReadiness' }
    dotnet $demo @sessionArgs
    if ($LASTEXITCODE -ne 0) { throw "APP-03 DEV $Action failed." }
}
finally {
    if ($Action -eq 'VerifyAcceptance') {
        [Environment]::SetEnvironmentVariable('APP03_ACCEPTANCE_TREE', $previousAcceptanceTree, 'Process')
    }
    if ($Action -in 'VerifyCloseReadiness', 'VerifyCloseReadinessUpgrade', 'VerifyTripClosure', 'VerifyASuccessor', 'VerifyDailyClose') {
        [Environment]::SetEnvironmentVariable('APP05_EVIDENCE_TREE', $previousApp05EvidenceTree, 'Process')
    }
    Pop-Location
}
