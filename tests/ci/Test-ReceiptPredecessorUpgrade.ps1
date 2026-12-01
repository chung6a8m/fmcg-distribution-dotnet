# Hosted-only actual predecessor binaries GR-07 / SR-06. Never target an operator session.
[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
if (!$IsWindows -or $env:GITHUB_ACTIONS -cne 'true' -or !$env:RUNNER_TEMP -or !$env:GITHUB_RUN_ID) {
    throw 'Receipt predecessor proof requires a hosted Windows CI scratch runner.'
}
$repo = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$source = (git -C $repo rev-parse HEAD).Trim()
if ($LASTEXITCODE -ne 0 -or $source -cnotmatch '^[0-9a-f]{40}$') { throw 'Cannot bind checkout SHA.' }
function Invoke-ReceiptPredecessorProof([string] $prior) {
    $id = [guid]::NewGuid().ToString('N')
    $tree = Join-Path $env:RUNNER_TEMP "receipt-predecessor-$id"
    $folder = Join-Path $repo "TestResults/app03-2/$id/receipt-upgrade"
    $bridge = Join-Path $PSScriptRoot 'ReceiptPredecessor'
    $project = Join-Path $bridge 'ReceiptPredecessor.csproj'
    $dll = Join-Path $bridge 'bin/Release/net10.0/ReceiptPredecessor.dll'
    $demo = Join-Path $repo 'src/FmcgDms.Demo/bin/Release/net10.0/FmcgDms.Demo.dll'
    $manifest = Join-Path $env:LOCALAPPDATA "FmcgDms/App03Dev/$id/session.json"
    function Invoke-Checked([scriptblock] $Command) {
        & $Command
        if ($LASTEXITCODE -ne 0) { throw "Receipt predecessor operation failed ($LASTEXITCODE)." }
    }
    try {
        Invoke-Checked { git -C $repo fetch --no-tags --depth=1 origin $prior }
        Invoke-Checked { git -C $repo worktree add --detach $tree $prior }
        if ((git -C $tree rev-parse HEAD).Trim() -cne $prior) { throw 'Wrong predecessor checkout.' }
        Invoke-Checked { dotnet build (Join-Path $tree 'src/FmcgDms.Demo/FmcgDms.Demo.csproj') -c Release }
        Push-Location (Join-Path $tree 'web')
        try { Invoke-Checked { npm ci --no-audit --no-fund } } finally { Pop-Location }
        foreach ($name in @('bin', 'obj')) {
            $output = Join-Path $bridge $name
            if (Test-Path -LiteralPath $output) { Remove-Item -LiteralPath $output -Recurse -Force }
        }
        Invoke-Checked { dotnet build $project -c Release "-p:ReceiptRuntimeRoot=$tree" }
        Invoke-Checked { dotnet $dll prepare $tree $prior $id $folder $prior }
        # Rebuild only the bridge against the current checkout. The two runtime
        # assemblies are never loaded together or patched; both are source-bound.
        foreach ($name in @('bin', 'obj')) {
            $output = Join-Path $bridge $name
            if (Test-Path -LiteralPath $output) { Remove-Item -LiteralPath $output -Recurse -Force }
        }
        Invoke-Checked { dotnet build $project -c Release "-p:ReceiptRuntimeRoot=$repo" }
        Invoke-Checked { dotnet $dll upgrade $repo $source $id $folder $prior }
        $proof = Get-Content -LiteralPath (Join-Path $folder 'upgrade-result.json') -Raw | ConvertFrom-Json
        if ($proof.status -cne 'UPGRADE_VERIFIED' -or $proof.source -cne $source -or $proof.priorSource -cne $prior -or $proof.runId -cne $id) { throw 'Upgrade receipt mismatch.' }
    } finally {
        try {
            if (Test-Path -LiteralPath $manifest) {
                # The existing Remove command validates manifest, instance, both
                # tenant names, ownership and nonce before dropping scratch.
                Invoke-Checked { dotnet $demo App03Session Remove $repo $source $id }
            }
        } finally {
            if (Test-Path -LiteralPath $tree) { Invoke-Checked { git -C $repo worktree remove --force $tree } }
        }
    }

    if (Test-Path -LiteralPath $manifest) { throw 'Owned predecessor session manifest survived cleanup.' }
    @{ status = 'PASS'; source = $source; priorSource = $prior; runId = $id; workflowRunId = $env:GITHUB_RUN_ID; workflowAttempt = $env:GITHUB_RUN_ATTEMPT; sourceHeadSha = $env:APP03_GR_SOURCE_HEAD_SHA; upgradeSha256 = (Get-FileHash -LiteralPath (Join-Path $folder 'upgrade-result.json') -Algorithm SHA256).Hash } | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $folder 'completion.json') -Encoding utf8
}

# Keep the original 01A proof, then independently exercise the actual merged 01B binary.
Invoke-ReceiptPredecessorProof 'f9ee98ba6131096ffa23c196511e5fbd8694654a'
Invoke-ReceiptPredecessorProof '2af0a91984d7d6420de43dc8df95b948d428dab6'
# DEV-SALES-READY-01A is a third, separately built predecessor. Its live stock
# preparation and Confirm snapshots must survive only the new 004 migration.
Invoke-ReceiptPredecessorProof 'b41bba8f51e347b5ac797c71809dd59c576a015c'
