[CmdletBinding()]
param()
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '../../scripts/Initialize-LocalDb.ps1')

# Simulate only the native runner boundary; execute the real bootstrap policy,
# state machine, deadline, classifiers and receipt projection.
$script:hosted = $true
$script:build = 26100
$script:state = 'Missing'
$script:case = ''
$script:calls = [Collections.Generic.List[string]]::new()
$script:passed = 0
function Assert-That([bool]$Condition, [string]$Message) {
    if (!$Condition) { throw $Message }
}
function Test-LocalDbHostedWindows { return $script:hosted }
function Get-LocalDbRunnerBuild { return $script:build }
function Get-LocalDbToolVersion([string]$Name) {
    $version = if ($script:case -eq 'WrongTool' -and $Name -eq 'SqlLocalDB.exe') {
        '2019.150.4382.1'
    } elseif ($script:case -eq 'WrongToolPatch' -and $Name -eq 'SqlLocalDB.exe') {
        '2025.170.4026.3'
    } else { '2025.170.4025.3' }
    return @{status='OK'; executable=$Name; version=$version}
}
function Native-Result([string]$Text, [int]$Code = 0, [string]$Status = 'OK') {
    return @{status=$Status; exitCode=$Code; stdout=$Text; stderr=''; truncated=$false}
}
function Invoke-LocalDbProbe {
    param([string]$Executable, [string[]]$Arguments, [int]$TimeoutMilliseconds,
        [bool]$KillEntireProcessTree=$true, [Diagnostics.Stopwatch]$DeadlineWatch,
        [long]$DeadlineMilliseconds)
    Assert-That (!$KillEntireProcessTree) 'No engine shutdown.'
    Assert-That ($TimeoutMilliseconds -gt 0 -and $TimeoutMilliseconds -le 45000) 'Stage budget exceeded.'
    Assert-That ($DeadlineMilliseconds -eq 60000 -and $null -ne $DeadlineWatch) 'Shared budget changed.'
    $verb = if ($Executable -ieq 'SQLCMD.EXE') { 'readiness' } else { $Arguments[0] }
    $script:calls.Add($verb)
    switch ($verb) {
        'versions' {
            if ($script:case -eq 'MixedInventory') { return Native-Result "Microsoft SQL Server 2025 (17.0.4025.3)`nMicrosoft SQL Server 2019 (15.0.4382.1)" }
            if ($script:case -eq 'WrongInventory') { return Native-Result 'Microsoft SQL Server 2019 (15.0.4382.1)' }
            if ($script:case -eq 'EmptyInventory') { return Native-Result '' }
            return Native-Result 'Microsoft SQL Server 2025 (17.0.4025.3)'
        }
        'info' {
            Assert-That (($Arguments -join '|') -ceq 'info|MSSQLLocalDB') 'Foreign info target.'
            if ($script:state -eq 'Missing') { return Native-Result 'The automatic instance "MSSQLLocalDB" is not created.' }
            $version = if ($script:case -eq 'WrongInstancePatch') { '17.0.4026.3' } else { '17.0.4025.3' }
            return Native-Result "Name: MSSQLLocalDB`nVersion: $version`nAuto-create: Yes`nState: $script:state`n"
        }
        'create' {
            Assert-That (($Arguments -join '|') -ceq 'create|MSSQLLocalDB') 'Unexpected target.'
            Assert-That ($script:state -eq 'Missing') 'Recreate denied.'
            if ($script:case -eq 'CreateFailure') { return Native-Result 'SQL Server process failed to start' }
            if ($script:case -eq 'WrongCreateFamily') { return Native-Result 'LocalDB instance "MSSQLLocalDB" created with version 15.0.' }
            $script:state = 'Stopped'
            return Native-Result 'LocalDB instance "MSSQLLocalDB" created with version 17.0.'
        }
        'start' {
            Assert-That (($Arguments -join '|') -ceq 'start|MSSQLLocalDB') 'Foreign start.'
            Assert-That ($script:state -eq 'Stopped') 'Unexpected start.'
            $script:state = 'Running'
            return Native-Result 'LocalDB instance "MSSQLLocalDB" started.'
        }
        'readiness' {
            Assert-That ($script:state -eq 'Running') 'Not running.'
            Assert-That ($Arguments[1] -ceq '(localdb)\MSSQLLocalDB' -and $Arguments -contains '-E' -and $Arguments -contains '-b') 'SQL target/auth changed.'
            Assert-That ($Arguments[-1] -match 'IsLocalDB' -and $Arguments[-1].Contains("= '17.0.4025.3'") -and $Arguments[-1].Contains("DB_NAME() = 'master'")) 'Exact SQL identity not enforced.'
            if ($script:case -eq 'SqlMismatch') { return Native-Result '0' }
            return Native-Result '1'
        }
        default { throw "Unexpected verb: $verb" }
    }
}
function Run-Case([string]$Name,[string]$Initial,[string]$Want,[string]$Reason='', [switch]$Warm,
    [int]$Build=26100,[bool]$Hosted=$true,[string]$Event='pull_request',[string]$Target='MSSQLLocalDB') {
    $script:case=$Name; $script:state=$Initial; $script:build=$Build; $script:hosted=$Hosted
    $script:calls.Clear(); $env:GITHUB_EVENT_NAME=$Event
    $result=Initialize-LocalDb -EnginePolicy Win2025LocalDb17 -RequireWarm:$Warm -InstanceName $Target
    Assert-That ($result.status -ceq $Want) "$Name wanted $Want, got $($result.status)/$($result.failure)"
    if ($Reason) { Assert-That ($result.failure -ceq $Reason) "$Name wrong disposition: $($result.failure)" }
    if ($Want -ceq 'READY') {
        Assert-That ($result.selectedVersion -ceq '17.0.4025.3' -and $result.engineVersion -ceq $result.selectedVersion -and $result.runnerBuild -eq 26100 -and $result.compatibilityPolicy -ceq 'Win2025LocalDb17') 'Missing candidate identity.'
    }
    Assert-That (@($script:calls | Where-Object {$_ -eq 'create'}).Count -le 1) 'Create retry forbidden.'
    $script:passed++; Write-Host "PASS $Name"
    return $result
}
$savedEvent=$env:GITHUB_EVENT_NAME
try {
    $cold=Run-Case 'Cold17' 'Missing' 'READY'
    Assert-That (($script:calls -join ',') -ceq 'versions,info,create,info,start,info,readiness' -and $cold.mode -ceq 'COLD') 'Cold sequence wrong.'
    $warm=Run-Case 'Warm17' 'Running' 'READY' -Warm
    Assert-That (($script:calls -join ',') -ceq 'versions,info,readiness' -and $warm.mode -ceq 'WARM') 'Warm performed mutation.'
    $null=Run-Case 'WarmMissing' 'Missing' 'FAILED' 'WarmInstanceRequired' -Warm
    Assert-That (($script:calls -join ',') -ceq 'versions,info') 'Warm created instance.'
    $null=Run-Case 'WarmStopped' 'Stopped' 'FAILED' 'WarmInstanceRequired' -Warm
    Assert-That (($script:calls -join ',') -ceq 'versions,info') 'Warm started stopped instance.'
    foreach($name in 'MixedInventory','WrongInventory','EmptyInventory') {
        $null=Run-Case $name 'Missing' 'FAILED' 'InstanceMetadataMismatch'
        Assert-That (($script:calls -join ',') -ceq 'versions') 'Invalid inventory issued mutation.'
    }
    foreach($name in 'WrongTool','WrongToolPatch') {
        $null=Run-Case $name 'Missing' 'FAILED' 'VersionMismatch'
        Assert-That (($script:calls -join ',') -ceq 'versions') 'Wrong tool issued mutation.'
    }
    $null=Run-Case 'WrongInstancePatch' 'Stopped' 'FAILED' 'VersionMismatch'
    Assert-That (($script:calls -join ',') -ceq 'versions,info') 'Wrong instance started.'
    $null=Run-Case 'WrongCreateFamily' 'Missing' 'FAILED' 'UnclassifiedError'
    $null=Run-Case 'CreateFailure' 'Missing' 'FAILED' 'InstanceStartFailed'
    $null=Run-Case 'SqlMismatch' 'Running' 'FAILED' 'ReadinessResponseMismatch'
    $null=Run-Case 'WrongRunner' 'Missing' 'FAILED' 'CompatibilityRunnerMismatch' -Build 20348
    Assert-That ($script:calls.Count -eq 0) 'Wrong runner issued native command.'
    $null=Run-Case 'WrongEvent' 'Missing' 'FAILED' 'CompatibilityRunnerMismatch' -Event push
    Assert-That ($script:calls.Count -eq 0) 'Non-PR issued native command.'
    $null=Run-Case 'NonHosted' 'Missing' 'FAILED' 'HostedWindowsRequired' -Hosted $false
    Assert-That ($script:calls.Count -eq 0) 'Non-hosted issued native command.'
    $null=Run-Case 'Foreign' 'Missing' 'FAILED' 'ForeignInstanceDenied' -Target 'Other'
    Assert-That ($script:calls.Count -eq 0) 'Foreign issued native command.'
} finally { $env:GITHUB_EVENT_NAME=$savedEvent }
Write-Host "REL-75.5C.2 engine policy: $script:passed passed."
