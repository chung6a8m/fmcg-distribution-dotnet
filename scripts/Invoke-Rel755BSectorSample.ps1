[CmdletBinding()]
param([Parameter(Mandatory)][ValidateSet('control','compatible-volume')][string]$ExperimentArm,
      [Parameter(Mandatory)][ValidateRange(1,12)][int]$ExperimentIteration)
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
. (Join-Path $PSScriptRoot 'Invoke-Rel75LocalDbSample.ps1')
. (Join-Path $PSScriptRoot 'Rel755-ReadOnlyEvidence.ps1')

if (!(Test-LocalDbHostedWindows) -or $env:GITHUB_REPOSITORY -cne 'chung6a8m/fmcg-distribution-dotnet' -or
    $env:GITHUB_EVENT_NAME -cne 'pull_request' -or $env:GITHUB_BASE_REF -cne 'test/rel75-5-native-disposition' -or
    $env:GITHUB_HEAD_REF -cne 'test/rel755b-sector-volume-experiment' -or
    $env:REL755B_EXPERIMENT -cne 'DISPOSABLE_HOSTED_VM_ONLY' -or
    $env:REL755B_PARENT_SHA -cne 'f66415729e3b6d0f5cc0e4298bc0c8be821b0498') { throw 'REL755B_BOUNDARY' }
Assert-Rel75Runner 'win22-auto'
$parent=git rev-parse HEAD^
if ($LASTEXITCODE -ne 0 -or "$parent".Trim() -cne $env:REL755B_PARENT_SHA) { throw 'REL755B_PARENT' }

$report=[ordered]@{
    schema='REL755B_SECTOR_INTERVENTION_V1'; scope='PREMERGE_EXPERIMENT_ONLY'
    sourceHeadSha=$env:REL75_SOURCE_SHA; workflowSha=$env:GITHUB_SHA; parentSha=$env:REL755B_PARENT_SHA
    runId=$env:GITHUB_RUN_ID; runAttempt=$env:GITHUB_RUN_ATTEMPT; arm=$ExperimentArm; iteration=$ExperimentIteration
    osBuild=[Environment]::OSVersion.Version.Build
    imageVersion=if ($env:ImageVersion -cmatch '\A[0-9.]{1,32}\z') { $env:ImageVersion } else { $null }
    startedUtc=[DateTime]::UtcNow.ToString('o'); completedUtc=$null
    phase='PREFLIGHT'; disposition='NOT_EXECUTED'; failure=$null; selectedVersion=$null
    originalVolume=$null; targetVolume=$null; originalFolderUnchanged=$null
    createdNewDisk=$false; newDiskVerified=$false; formatVerified=$false; folderRedirected=$false
    childFolderVerified=$false; captureStatus=$null; captureExitCode=$null
    sampleStatus=$null; sampleSha256=$null; nativeSha256=$null
    systemFiles=@(); systemFilesVerified=$false; folderRestored=$false; diskDisposition='NOT_CREATED'
}
$originalFolder=$null; $originalEnv=$env:LOCALAPPDATA; $restoreNeeded=$false
$output=Join-Path $PSScriptRoot '../TestResults/REL755B'
$nativeOutput=Join-Path $output 'native'
if ((Get-Rel75PathState $output) -ne 'MISSING') { throw 'REL755B_OUTPUT_EXISTS' }
[IO.Directory]::CreateDirectory($nativeOutput) | Out-Null

function Assert-B([bool]$Condition,[string]$Code) { if (!$Condition) { Stop-Rel75 $Code } }
function Test-ChildFolder {
    $q=Invoke-LocalDbProbe -Executable 'pwsh.exe' -Arguments @('-NoProfile','-NonInteractive','-Command',
        'if ([Environment]::GetFolderPath("LocalApplicationData") -ieq $env:LOCALAPPDATA) { [Console]::Write("1") } else { exit 2 }') -TimeoutMilliseconds 8000
    return $q.status -eq 'OK' -and $q.exitCode -eq 0 -and !$q.truncated -and $q.stdout.Trim() -ceq '1' -and !$q.stderr.Trim()
}
function Get-OwnedImageDisk([string]$Image,[int[]]$PriorNumbers) {
    $images=@(Get-DiskImage -ImagePath $Image)
    Assert-B ($images.Count -eq 1 -and $images[0].Attached -and $images[0].ImagePath -ieq $Image) 'IMAGE_NOT_BOUND'
    $disks=@($images[0] | Get-Disk)
    Assert-B ($disks.Count -eq 1) 'IMAGE_DISK_NOT_UNIQUE'
    $d=$disks[0]
    Assert-B (!$d.IsBoot -and !$d.IsSystem -and !$d.IsReadOnly -and !$d.IsOffline -and
        $d.Number -notin $PriorNumbers -and $d.Size -eq 2GB -and $d.BusType -in 'File Backed Virtual','Virtual') 'FOREIGN_DISK_DENIED'
    return $d
}

try {
    # Current-user Windows Known Folder API only; no driver registry or reboot.
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
namespace Rel755B {
    public static class Folder {
        private static Guid Id = new Guid("F1B32785-6FBA-4FCF-9D55-7B8E7F157091");
        [DllImport("shell32.dll", CharSet=CharSet.Unicode, ExactSpelling=true)]
        private static extern int SHGetKnownFolderPath(ref Guid id, uint flags, IntPtr token, out IntPtr path);
        [DllImport("shell32.dll", CharSet=CharSet.Unicode, ExactSpelling=true)]
        private static extern int SHSetKnownFolderPath(ref Guid id, uint flags, IntPtr token, string path);
        public static string Get() {
            IntPtr p=IntPtr.Zero;
            try { Marshal.ThrowExceptionForHR(SHGetKnownFolderPath(ref Id,0,IntPtr.Zero,out p)); return Marshal.PtrToStringUni(p); }
            finally { if(p!=IntPtr.Zero) Marshal.FreeCoTaskMem(p); }
        }
        public static void Set(string path) { Marshal.ThrowExceptionForHR(SHSetKnownFolderPath(ref Id,0,IntPtr.Zero,path)); }
    }
}
'@
    $originalFolder=[IO.Path]::GetFullPath([Rel755B.Folder]::Get())
    Assert-B ($originalFolder -ieq [Environment]::GetFolderPath('LocalApplicationData') -and $originalFolder -ieq $originalEnv -and
        (Get-Rel75PathState $originalFolder) -eq 'PRESENT') 'ORIGINAL_FOLDER_UNVERIFIED'
    $suffix='Microsoft\Microsoft SQL Server Local DB\Instances\MSSQLLocalDB'
    $originalInstance=Join-Path $originalFolder $suffix
    $pre=New-Rel75Context 15000
    $runtime=[ordered]@{ tools=@{}; installedVersions=@(); selectedVersion=$null }
    $report.selectedVersion=Get-Rel75Runtime $pre 'win22-auto' $runtime
    Assert-B ($report.selectedVersion -ceq '15.0.4382.1') 'ENGINE_STRATUM_CHANGED'
    Assert-Rel75Cold $pre 'MSSQLLocalDB' $originalInstance
    $report.originalVolume=Get-Rel755Volume $originalInstance
    Assert-B ($report.originalVolume.status -ceq 'OK') 'ORIGINAL_GEOMETRY_UNAVAILABLE'
    $expectedFolder=$originalFolder
    if ($ExperimentArm -ceq 'compatible-volume') {
        $report.phase='CREATE_OWNED_VHDX'
        $admin=[Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent())
        Assert-B ($admin.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) 'ADMIN_REQUIRED'
        $temp=[IO.Path]::GetFullPath($env:RUNNER_TEMP)
        Assert-B ((Get-Rel75PathState $temp) -eq 'PRESENT') 'UNSAFE_RUNNER_TEMP'
        $scratch=Join-Path $temp ('rel755b-'+[Guid]::NewGuid().ToString('N'))
        Assert-B ((Get-Rel75PathState $scratch) -eq 'MISSING') 'SCRATCH_EXISTS'
        [IO.Directory]::CreateDirectory($scratch) | Out-Null
        $image=Join-Path $scratch 'owned.vhdx'; $commands=Join-Path $scratch 'create.txt'
        Assert-B ((Get-Rel75PathState $image) -eq 'MISSING' -and $image -cnotmatch '["\r\n]' -and $image -cmatch '\A[\x20-\x7e]+\z') 'UNSAFE_IMAGE'
        $prior=@(Get-Disk | ForEach-Object { [int]$_.Number })
        # DiskPart creates a NEW file only. No select/clean/format/attach command.
        [IO.File]::WriteAllText($commands,('create vdisk file="' + $image + '" maximum=2048 type=expandable' + [Environment]::NewLine + 'exit' + [Environment]::NewLine),[Text.Encoding]::ASCII)
        $create=Invoke-LocalDbProbe -Executable 'diskpart.exe' -Arguments @('/s',$commands) -TimeoutMilliseconds 30000
        Assert-B ($create.status -eq 'OK' -and $create.exitCode -eq 0 -and !$create.truncated -and (Get-Rel75PathState $image) -eq 'PRESENT') 'VHDX_CREATE_FAILED'
        $report.createdNewDisk=$true; $report.diskDisposition='CREATED_ON_DISPOSABLE_VM'
        $report.phase='ATTACH_OWNED_VHDX'
        Mount-DiskImage -ImagePath $image -Access ReadWrite -NoDriveLetter | Out-Null
        $report.diskDisposition='ATTACHED_UNTIL_VM_DISPOSAL'
        $d=Get-OwnedImageDisk $image $prior
        Assert-B ($d.PartitionStyle -eq 'RAW' -and $d.NumberOfPartitions -eq 0) 'NOT_NEW_RAW_DISK'
        $report.newDiskVerified=$true
        Initialize-Disk -InputObject $d -PartitionStyle GPT | Out-Null
        $d=Get-OwnedImageDisk $image $prior
        Assert-B ($d.PartitionStyle -eq 'GPT') 'NEW_GPT_UNVERIFIED'
        $part=New-Partition -InputObject $d -UseMaximumSize -AssignDriveLetter
        $d=Get-OwnedImageDisk $image $prior
        $bound=@(Get-Partition -DiskNumber $d.Number -PartitionNumber $part.PartitionNumber)
        Assert-B ($bound.Count -eq 1 -and $bound[0].DiskNumber -eq $d.Number -and [string]$bound[0].DriveLetter -cmatch '\A[A-Z]\z') 'PARTITION_NOT_BOUND'
        Format-Volume -Partition $bound[0] -FileSystem NTFS -NewFileSystemLabel 'REL755B' -Confirm:$false | Out-Null
        $vol=@($bound[0] | Get-Volume)
        Assert-B ($vol.Count -eq 1 -and $vol[0].FileSystem -eq 'NTFS' -and $vol[0].FileSystemLabel -ceq 'REL755B' -and $vol[0].DriveLetter -eq $bound[0].DriveLetter) 'NEW_VOLUME_UNVERIFIED'
        $report.formatVerified=$true
        $expectedFolder=Join-Path (([string]$bound[0].DriveLetter)+':\') 'Rel755BLocalAppData'
        Assert-B ((Get-Rel75PathState $expectedFolder) -eq 'MISSING') 'TARGET_FOLDER_EXISTS'
        [IO.Directory]::CreateDirectory($expectedFolder) | Out-Null
        $report.targetVolume=Get-Rel755Volume (Join-Path $expectedFolder $suffix)
        Assert-B ($report.targetVolume.status -ceq 'OK' -and
            $report.targetVolume.volumeIdentitySha256 -cne $report.originalVolume.volumeIdentitySha256 -and
            $report.targetVolume.sector.maxPhysicalBytes -in 512,4096) 'TARGET_GEOMETRY_UNSUPPORTED'
        $report.phase='REDIRECT_CURRENT_USER_FOLDER'
        $restoreNeeded=$true
        [Rel755B.Folder]::Set($expectedFolder)
        $env:LOCALAPPDATA=$expectedFolder
        Assert-B ([Rel755B.Folder]::Get() -ieq $expectedFolder) 'FOLDER_REDIRECT_UNVERIFIED'
        $report.folderRedirected=$true
    } else { $report.targetVolume=$report.originalVolume }

    $report.phase='VERIFY_CHILD_FOLDER'
    Assert-B (Test-ChildFolder) 'CHILD_FOLDER_UNVERIFIED'
    $report.childFolderVerified=$true
    $expectedInstance=Join-Path $expectedFolder $suffix
    Assert-B ((Get-Rel75PathState $expectedInstance) -eq 'MISSING') 'TARGET_NOT_COLD'
    $report.phase='ORIGINAL_COLD_BOOTSTRAP'
    $argsForChild=@('-NoProfile','-NonInteractive','-File',(Join-Path $PSScriptRoot 'Invoke-Rel755LocalDbSample.ps1'),'-Arm','win22-auto','-Iteration',[string]$ExperimentIteration)
    $child=Invoke-LocalDbProbe -Executable 'pwsh.exe' -Arguments $argsForChild -TimeoutMilliseconds 150000 -KillEntireProcessTree:$false
    $report.captureStatus=$child.status; $report.captureExitCode=$child.exitCode
    $report.phase='BIND_NATIVE_RECEIPTS'
    $nativeDir=Join-Path $PSScriptRoot '../TestResults/REL75-Matrix'
    foreach ($name in 'sample.json','native.json') {
        $path=Join-Path $nativeDir $name
        if ((Get-Rel75PathState $path) -eq 'PRESENT') {
            $dest=Join-Path $nativeOutput $name
            [IO.File]::Copy($path,$dest,$false)
            $sha=(Get-FileHash -LiteralPath $dest -Algorithm SHA256).Hash.ToLowerInvariant()
            if ($name -ceq 'sample.json') { $report.sampleSha256=$sha } else { $report.nativeSha256=$sha }
        }
    }
    Assert-B ($null -ne $report.sampleSha256 -and $null -ne $report.nativeSha256) 'NATIVE_RECEIPT_MISSING'
    $sample=Get-Content -LiteralPath (Join-Path $nativeOutput 'sample.json') -Raw | ConvertFrom-Json -AsHashtable
    Assert-B ($sample.sourceHeadSha -ceq $report.sourceHeadSha -and $sample.workflowSha -ceq $report.workflowSha -and
        $sample.runId -ceq $report.runId -and $sample.runAttempt -ceq $report.runAttempt -and $sample.arm -ceq 'win22-auto' -and
        $sample.iteration -eq $ExperimentIteration -and $sample.instance -ceq 'MSSQLLocalDB' -and $sample.selectedVersion -ceq $report.selectedVersion) 'NATIVE_IDENTITY_MISMATCH'
    $report.sampleStatus=$sample.status
    $report.originalFolderUnchanged=if ($ExperimentArm -ceq 'compatible-volume') { (Get-Rel75PathState $originalInstance) -eq 'MISSING' } else { $true }
    Assert-B ($report.originalFolderUnchanged) 'OLD_INSTANCE_PATH_USED'
    if ($sample.status -ceq 'READY') {
        $report.phase='VERIFY_ACTUAL_SYSTEM_FILES'
        $query="SET NOCOUNT ON; SELECT DB_NAME(database_id),physical_name FROM sys.master_files WHERE database_id IN (1,3,4) UNION ALL SELECT N'tempdb',physical_name FROM tempdb.sys.database_files;"
        $read=Invoke-LocalDbProbe -Executable 'SQLCMD.EXE' -Arguments @('-S','(localdb)\MSSQLLocalDB','-d','master','-E','-b','-l','5','-t','5','-h','-1','-W','-s','|','-Q',$query) -TimeoutMilliseconds 12000
        Assert-B ($read.status -ceq 'OK' -and $read.exitCode -eq 0 -and !$read.truncated -and !$read.stderr.Trim()) 'SYSTEM_FILE_READ_FAILED'
        $rows=[Collections.Generic.List[object]]::new()
        $seen=[Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
        foreach ($line in ($read.stdout -split '\r?\n')) {
            if (!$line.Trim()) { continue }
            $fields=$line.Trim().Split('|')
            Assert-B ($fields.Length -eq 2 -and $fields[0].Trim() -cin 'master','model','msdb','tempdb' -and $rows.Count -lt 32) 'SYSTEM_FILE_ROW_INVALID'
            $path=[IO.Path]::GetFullPath($fields[1].Trim())
            Assert-B ($path.StartsWith($expectedInstance+'\',[StringComparison]::OrdinalIgnoreCase) -and
                (Get-Rel75PathState $path) -eq 'PRESENT' -and $seen.Add($path)) 'SYSTEM_FILE_OUTSIDE_TARGET'
            $volumeId=Get-Rel755VolumeIdentity $path ([IO.Path]::GetPathRoot($path))
            Assert-B ($volumeId -ceq $report.targetVolume.volumeIdentitySha256) 'SYSTEM_FILE_VOLUME_MISMATCH'
            $rows.Add(@{ database=$fields[0].Trim(); volumeIdentitySha256=$volumeId })
        }
        foreach ($db in 'master','model','msdb','tempdb') {
            Assert-B (@($rows | Where-Object database -CEQ $db).Count -ge 2) 'SYSTEM_FILE_INVENTORY_INCOMPLETE'
        }
        $report.systemFiles=@($rows.ToArray()); $report.systemFilesVerified=$true
    }
    $report.disposition='OBSERVED'; $report.phase='COMPLETE'
} catch {
    $report.failure=if ($_.Exception.Data.Contains('Rel75Code')) { $_.Exception.Data['Rel75Code'] } else { 'UNEXPECTED_EXPERIMENT_FAILURE' }
    $report.disposition=if ($null -eq $report.sampleStatus) { 'NOT_EXECUTED_OR_INCOMPLETE' } else { 'INCOMPLETE' }
    Write-Host ("REL755B stopped at "+$report.phase+": "+$report.failure)
} finally {
    # Never detach a disk while LocalDB may still hold open handles. VM disposal
    # owns the disk and scratch data; restore current-user folder only.
    try {
        if ($restoreNeeded) { [Rel755B.Folder]::Set($originalFolder) }
        $env:LOCALAPPDATA=$originalEnv
        $report.folderRestored=$null -ne $originalFolder -and [Rel755B.Folder]::Get() -ieq $originalFolder -and (Test-ChildFolder)
    } catch { $report.folderRestored=$false }
    if (!$report.folderRestored) {
        $report.disposition='INCOMPLETE'
        if ($null -eq $report.failure) { $report.failure='FOLDER_RESTORE_UNVERIFIED' }
    }
    $report.completedUtc=[DateTime]::UtcNow.ToString('o')
    $bytes=[Text.UTF8Encoding]::new($false).GetBytes(($report | ConvertTo-Json -Depth 30))
    $stream=[IO.File]::Open((Join-Path $output 'intervention.json'),[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::None)
    try { $stream.Write($bytes,0,$bytes.Length) } finally { $stream.Dispose() }
}
Write-Host ("REL755B "+$ExperimentArm+"/"+$ExperimentIteration+": "+$report.disposition+" / "+$report.sampleStatus)
if ($report.disposition -cne 'OBSERVED' -or $report.sampleStatus -cne 'READY' -or $report.captureStatus -cne 'OK' -or $report.captureExitCode -ne 0) { exit 1 }
exit 0
