[CmdletBinding()]
param([Parameter(Mandatory)][ValidateSet('control','instance-mount')][string]$ExperimentArm,
      [Parameter(Mandatory)][ValidateRange(1,2)][int]$ExperimentIteration)
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
. (Join-Path $PSScriptRoot 'Invoke-Rel75LocalDbSample.ps1')
. (Join-Path $PSScriptRoot 'Rel755-ReadOnlyEvidence.ps1')
. (Join-Path $PSScriptRoot 'Rel755B3-EarlyStartup.ps1')
. (Join-Path $PSScriptRoot 'Rel755B4-NativeIo.ps1')

if (!(Test-LocalDbHostedWindows) -or $env:GITHUB_REPOSITORY -cne 'chung6a8m/fmcg-distribution-dotnet' -or
    $env:GITHUB_EVENT_NAME -cne 'pull_request' -or $env:GITHUB_BASE_REF -cne 'test/rel755b3-early-engine-startup' -or
    $env:GITHUB_HEAD_REF -cne 'test/rel755b4-native-file-io' -or
    $env:REL755B4_EXPERIMENT -cne 'DISPOSABLE_HOSTED_VM_ONLY' -or
    $env:REL755B4_PARENT_SHA -cne '6c15673eb2111f714d908299196fe142fbe715c1' -or
    $env:PR_BASE_SHA -cne $env:REL755B4_PARENT_SHA) { throw 'REL755B4_BOUNDARY' }
Assert-Rel75Runner 'win22-auto'
$previous=git rev-parse HEAD^
if ($LASTEXITCODE -ne 0 -or "$previous".Trim() -cne 'd6d5f8d96d39105c12ad377c224098a547f83f5d') { throw 'REL755B4_PREVIOUS_SOURCE' }
$parent=git rev-parse HEAD^^
if ($LASTEXITCODE -ne 0 -or "$parent".Trim() -cne $env:REL755B4_PARENT_SHA) { throw 'REL755B4_PARENT' }

$report=[ordered]@{
    schema='REL755B4_INSTANCE_ROUTE_V1'; scope='PREMERGE_NATIVE_FILE_IO_DIAGNOSTIC_ONLY_NOT_OFFICIAL'
    sourceHeadSha=$env:REL75_SOURCE_SHA; workflowSha=$env:GITHUB_SHA; parentSha=$env:REL755B4_PARENT_SHA
    runId=$env:GITHUB_RUN_ID; runAttempt=$env:GITHUB_RUN_ATTEMPT; arm=$ExperimentArm; iteration=$ExperimentIteration
    osBuild=[Environment]::OSVersion.Version.Build
    imageVersion=if ($env:ImageVersion -cmatch '\A[0-9.]{1,32}\z') { $env:ImageVersion } else { $null }
    startedUtc=[DateTime]::UtcNow.ToString('o'); completedUtc=$null
    phase='PREFLIGHT'; disposition='INCOMPLETE'; failure=$null; failureHResult=$null; selectedVersion=$null
    originalVolume=$null; targetVolume=$null; targetVolumeAfter=$null
    coldVerified=$false; localAppDataUnchanged=$false; parentInitiallyPresent=$null
    createdNewDisk=$false; newDiskVerified=$false; formatVerified=$false
    mountAttempted=$false; mountVerified=$false; coldAfterRouting=$false; childRouteVerified=$false
    bootstrapStatus=$null; bootstrapSha256=$null; systemFiles=@(); systemFilesVerified=$false
    filesAfter=@(); logErrors=@(); engineDisposition='NOT_STARTED'; mountRemoved=$false
    originalDirectoryRestored=$false; cleanupVerified=$false; cleanupFailure=$null; cleanupHResult=$null
    diskDisposition='NOT_CREATED'; earlyStartup=$null; nativeIo=$null; logOpenErrors=@(); nativeCaptureStatus='NOT_RUN'; nativeCaptureHResult=$null
}
$output=Join-Path $PSScriptRoot '../TestResults/REL755B4'
if ((Get-Rel75PathState $output) -ne 'MISSING') { throw 'REL755B4_OUTPUT_EXISTS' }
[IO.Directory]::CreateDirectory($output) | Out-Null
$originalFolder=$null; $originalEnv=$env:LOCALAPPDATA; $route=$null; $logicalInstance=$null
$directRoot=$null; $directInstance=$null; $image=$null; $prior=@(); $bound=$null
$mountAttempted=$false; $bootInvoked=$false; $coldProved=$false; $createObserved=$false
$createdDirs=[Collections.Generic.List[string]]::new()
$early=$null; $native=$null

function Assert-B([bool]$Condition,[string]$Code) { if (!$Condition) { Stop-Rel75 $Code } }
function Get-SafeErrorCode($ErrorRecord) {
    if ($ErrorRecord.Exception.Data.Contains('Rel75Code')) { return [string]$ErrorRecord.Exception.Data['Rel75Code'] }
    return 'UNEXPECTED_EXPERIMENT_FAILURE'
}
function Write-BReceipt([string]$Name,$Value) {
    $bytes=[Text.UTF8Encoding]::new($false).GetBytes(($Value | ConvertTo-Json -Depth 30))
    $stream=[IO.File]::Open((Join-Path $output $Name),[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::None)
    try { $stream.Write($bytes,0,$bytes.Length) } finally { $stream.Dispose() }
}
function Assert-NoSessionEngine {
    $session=[Diagnostics.Process]::GetCurrentProcess().SessionId
    Assert-B (@(Get-Process -Name sqlservr -ErrorAction SilentlyContinue | Where-Object SessionId -eq $session).Count -eq 0) 'SESSION_ENGINE_PRESENT'
}
function Get-RouteFinal([string]$Path) {
    # Open the existing directory/file through the normal link-following path.
    # VOLUME_NAME_GUID avoids drive-letter and lexical path alias ambiguity.
    return [Rel755B4.RouteNative]::Resolve($Path).TrimEnd('\')
}
function Assert-RouteSame([string]$Logical,[string]$Direct) {
    Assert-B ((Get-Rel75PathState $Direct) -ceq 'PRESENT') 'DIRECT_PATH_UNSAFE'
    Assert-B ((Get-RouteFinal $Logical) -ieq (Get-RouteFinal $Direct)) 'RESOLVED_PATH_MISMATCH'
}
function Assert-MountBinding {
    $d=Get-OwnedImageDisk $image $prior
    $parts=@(Get-Partition -DiskNumber $d.Number -PartitionNumber $bound[0].PartitionNumber)
    Assert-B ($parts.Count -eq 1 -and $parts[0].DriveLetter -eq $bound[0].DriveLetter -and
        ($route+'\' -iin @($parts[0].AccessPaths))) 'MOUNT_PARTITION_MISMATCH'
    Assert-B ((Get-Rel75PathState ([IO.Directory]::GetParent($route).FullName)) -ceq 'PRESENT' -and
        ([IO.File]::GetAttributes($route) -band [IO.FileAttributes]::ReparsePoint)) 'MOUNT_PATH_UNSAFE'
    Assert-RouteSame $route $directRoot
}
function Test-ChildRoute {
    # Independent process confirms that Known Folder/environment did not change
    # and the exact instance parent is reachable via its directory mount.
    $name='rel755b4-'+[Guid]::NewGuid().ToString('N')+'.probe'
    $nonce=[Guid]::NewGuid().ToString('N')
    $marker=Join-Path $directRoot $name
    Assert-B ((Get-Rel75PathState $marker) -ceq 'MISSING') 'PROBE_MARKER_EXISTS'
    $f=[IO.File]::Open($marker,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::None)
    try { $bytes=[Text.Encoding]::ASCII.GetBytes($nonce); $f.Write($bytes,0,$bytes.Length) } finally { $f.Dispose() }
    try {
        Assert-RouteSame (Join-Path $route $name) $marker
        $env:REL755B4_PROBE_NAME=$name
        $env:REL755B4_PROBE_NONCE=$nonce
        $q=Invoke-LocalDbProbe -Executable 'pwsh.exe' -Arguments @('-NoProfile','-NonInteractive','-Command',
            'if ([Environment]::GetFolderPath("LocalApplicationData") -ieq $env:LOCALAPPDATA -and $env:REL755B4_PROBE_NAME -cmatch "^rel755b4-[a-f0-9]{32}\.probe$" -and [IO.File]::ReadAllText((Join-Path (Join-Path $env:LOCALAPPDATA "Microsoft\Microsoft SQL Server Local DB\Instances") $env:REL755B4_PROBE_NAME)) -ceq $env:REL755B4_PROBE_NONCE) { [Console]::Write("1") } else { exit 2 }') -TimeoutMilliseconds 8000
        return $q.status -eq 'OK' -and $q.exitCode -eq 0 -and !$q.truncated -and $q.stdout.Trim() -ceq '1' -and !$q.stderr.Trim()
    } finally {
        Remove-Item Env:REL755B4_PROBE_NAME,Env:REL755B4_PROBE_NONCE -ErrorAction SilentlyContinue
        if ((Get-Rel75PathState $marker) -ceq 'PRESENT' -and [IO.File]::ReadAllText($marker) -ceq $nonce) { [IO.File]::Delete($marker) }
        else { Stop-Rel75 'PROBE_MARKER_CLEANUP_UNVERIFIED' }
    }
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
    Add-Type -TypeDefinition @'
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
namespace Rel755B4 {
    public static class RouteNative {
        [DllImport("kernel32.dll", CharSet=CharSet.Unicode, ExactSpelling=true, SetLastError=true)]
        static extern SafeFileHandle CreateFileW(string path, uint access, uint share,
            IntPtr security, uint disposition, uint flags, IntPtr template);
        [DllImport("kernel32.dll", CharSet=CharSet.Unicode, ExactSpelling=true, SetLastError=true)]
        static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, StringBuilder path, uint length, uint flags);
        public static string Resolve(string path) {
            using (var h = CreateFileW(path, 0, 7, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero)) {
                if (h.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
                var s = new StringBuilder(4096);
                uint n = GetFinalPathNameByHandleW(h, s, (uint)s.Capacity, 1);
                if (n == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
                if (n >= s.Capacity) throw new InvalidOperationException("ROUTE_PATH_TOO_LONG");
                string result = s.ToString();
                if (!result.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("ROUTE_VOLUME_GUID_REQUIRED");
                return result;
            }
        }
    }
}
'@
    $originalFolder=[IO.Path]::GetFullPath([Environment]::GetFolderPath('LocalApplicationData'))
    Assert-B ($originalFolder -ieq $originalEnv -and (Get-Rel75PathState $originalFolder) -ceq 'PRESENT') 'ORIGINAL_FOLDER_UNVERIFIED'
    $route=Join-Path $originalFolder 'Microsoft\Microsoft SQL Server Local DB\Instances'
    $logicalInstance=Join-Path $route 'MSSQLLocalDB'
    $pre=New-Rel75Context 15000
    $runtime=[ordered]@{ tools=@{}; installedVersions=@(); selectedVersion=$null }
    $report.selectedVersion=Get-Rel75Runtime $pre 'win22-auto' $runtime
    Assert-B ($report.selectedVersion -ceq '15.0.4382.1') 'ENGINE_STRATUM_CHANGED'
    Assert-Rel75Cold $pre 'MSSQLLocalDB' $logicalInstance
    Assert-NoSessionEngine
    $coldProved=$true; $report.coldVerified=$true
    $report.originalVolume=Get-Rel755Volume $logicalInstance
    Assert-B ($report.originalVolume.status -ceq 'OK') 'ORIGINAL_GEOMETRY_UNAVAILABLE'
    $routeState=Get-Rel75PathState $route
    Assert-B ($routeState -cin 'PRESENT','MISSING') 'ROUTE_PARENT_UNSAFE'
    $report.parentInitiallyPresent=$routeState -ceq 'PRESENT'
    if ($report.parentInitiallyPresent) {
        Assert-B ([IO.Directory]::Exists($route) -and [IO.Directory]::GetFileSystemEntries($route).Length -eq 0) 'ROUTE_PARENT_NOT_EMPTY'
    }
    $directInstance=$logicalInstance
    if ($ExperimentArm -ceq 'instance-mount') {
        $report.phase='CREATE_OWNED_VHDX'
        $admin=[Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent())
        Assert-B ($admin.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) 'ADMIN_REQUIRED'
        $temp=[IO.Path]::GetFullPath($env:RUNNER_TEMP)
        Assert-B ((Get-Rel75PathState $temp) -eq 'PRESENT') 'UNSAFE_RUNNER_TEMP'
        $scratch=Join-Path $temp ('rel755b4-'+[Guid]::NewGuid().ToString('N'))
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
        Format-Volume -Partition $bound[0] -FileSystem NTFS -NewFileSystemLabel 'REL755B4' -Confirm:$false | Out-Null
        $vol=@($bound[0] | Get-Volume)
        Assert-B ($vol.Count -eq 1 -and $vol[0].FileSystem -eq 'NTFS' -and $vol[0].FileSystemLabel -ceq 'REL755B4' -and $vol[0].DriveLetter -eq $bound[0].DriveLetter) 'NEW_VOLUME_UNVERIFIED'
        $report.formatVerified=$true
        $directRoot=([string]$bound[0].DriveLetter)+':\'
        $directInstance=Join-Path $directRoot 'MSSQLLocalDB'
        $report.targetVolume=Get-Rel755Volume $directInstance
        Assert-B ($report.targetVolume.status -ceq 'OK' -and
            $report.targetVolume.volumeIdentitySha256 -cne $report.originalVolume.volumeIdentitySha256 -and
            $report.targetVolume.sector.maxPhysicalBytes -in 512,4096 -and
            $report.targetVolume.sector.logicalBytes -in 512,4096) 'TARGET_GEOMETRY_UNSUPPORTED'
        Assert-B ((Get-Rel75PathState $directInstance) -ceq 'MISSING') 'TARGET_NOT_COLD'

        $report.phase='MOUNT_EXACT_INSTANCE_PARENT'
        # Create only missing directories below the already verified LocalAppData.
        # Do not rename, move, replace or remove any pre-existing directory.
        $cursor=$originalFolder
        foreach ($segment in 'Microsoft','Microsoft SQL Server Local DB','Instances') {
            $cursor=Join-Path $cursor $segment
            $state=Get-Rel75PathState $cursor
            Assert-B ($state -cin 'PRESENT','MISSING') 'ROUTE_ANCESTOR_UNSAFE'
            if ($state -ceq 'MISSING') {
                [IO.Directory]::CreateDirectory($cursor) | Out-Null
                $createdDirs.Add($cursor)
            }
            Assert-B ((Get-Rel75PathState $cursor) -ceq 'PRESENT' -and [IO.Directory]::Exists($cursor)) 'ROUTE_ANCESTOR_UNVERIFIED'
        }
        Assert-B ([IO.Directory]::GetFileSystemEntries($route).Length -eq 0) 'ROUTE_PARENT_NOT_EMPTY'
        $d=Get-OwnedImageDisk $image $prior
        $mountAttempted=$true; $report.mountAttempted=$true
        Add-PartitionAccessPath -DiskNumber $d.Number -PartitionNumber $bound[0].PartitionNumber -AccessPath ($route+'\')
        Assert-MountBinding
        $report.mountVerified=$true
        Assert-B (![IO.Directory]::Exists($logicalInstance) -and (Get-Rel75PathState $directInstance) -ceq 'MISSING') 'TARGET_NOT_COLD'
        Assert-B (Test-ChildRoute) 'CHILD_ROUTE_UNVERIFIED'
        $report.childRouteVerified=$true
    } else { $report.targetVolume=$report.originalVolume }
    $report.phase='RECHECK_COLD_AND_PROFILE'
    Assert-B ([Environment]::GetFolderPath('LocalApplicationData') -ieq $originalFolder -and $env:LOCALAPPDATA -ceq $originalEnv) 'PROFILE_CHANGED'
    $report.localAppDataUnchanged=$true
    # Native cold-state check again, without weakening the original no-reparse guard.
    $again=Invoke-Rel75Stage (New-Rel75Context 15000) 'info' @('info','MSSQLLocalDB')
    Assert-B (!$again.native.truncated -and $again.native.status -in 'OK','COMMAND_FAILED' -and
        $again.record.error -ceq 'AutomaticInstanceNotCreated' -and (Get-Rel75PathState $directInstance) -ceq 'MISSING') 'COLD_STATE_UNVERIFIED'
    Assert-NoSessionEngine
    if ($ExperimentArm -ceq 'instance-mount') { Assert-MountBinding }
    $report.coldAfterRouting=$true
    $report.phase='ORIGINAL_COLD_BOOTSTRAP'
    $env:CI_LOCALDB_SOURCE_HEAD_SHA=$env:REL75_SOURCE_SHA
    $early=Start-B3Early $route $logicalInstance $directInstance $ExperimentArm
    $report.earlyStartup=$early.receipt
    try {
        # The collector must prove a real kernel Create/OperationEnd canary before cold startup.
        $native=Start-B4Collector $route $logicalInstance $directInstance $ExperimentArm $ExperimentIteration
        $report.nativeCaptureStatus=$native.status
        Assert-B ($native.status -ceq 'ARMED') 'NATIVE_CAPTURE_NOT_ARMED'
        $early.receipt.windowStartUtc=[DateTime]::UtcNow.ToString('o')
        $bootInvoked=$true
        try { $boot=Initialize-LocalDb } finally { $native.bootstrapEndUtc=[DateTime]::UtcNow.ToString('o'); Complete-B3Early $early }
    } finally {
        if (!$bootInvoked -and $null -ne $early) { Complete-B3Early $early }
        if ($null -ne $native) {
            try {
                $report.nativeIo=Complete-B4Collector $native
                $report.nativeCaptureStatus=if ($null -ne $report.nativeIo) { $report.nativeIo.status } else { 'UNAVAILABLE' }
            } catch { $report.nativeCaptureStatus='UNAVAILABLE'; $report.nativeCaptureHResult=$_.Exception.GetBaseException().HResult }
        }
    }
    $createObserved=$boot.mode -ceq 'COLD' -and @($boot.attempts | Where-Object stage -CEQ 'create').Count -eq 1
    Write-BReceipt 'bootstrap.json' $boot
    $report.bootstrapSha256=(Get-FileHash -LiteralPath (Join-Path $output 'bootstrap.json') -Algorithm SHA256).Hash.ToLowerInvariant()
    $report.bootstrapStatus=$boot.status
    Assert-B ($boot.mode -ceq 'COLD' -and $boot.selectedVersion -ceq $report.selectedVersion -and
        @($boot.attempts | Where-Object stage -CEQ 'create').Count -eq 1) 'BOOTSTRAP_NOT_COLD'
    $report.phase='VERIFY_ACTUAL_VOLUME'
    if ($ExperimentArm -ceq 'instance-mount') { Assert-MountBinding }
    $report.targetVolumeAfter=Get-Rel755Volume $directInstance
    Assert-B ($report.targetVolumeAfter.status -ceq 'OK' -and
        $report.targetVolumeAfter.volumeIdentitySha256 -ceq $report.targetVolume.volumeIdentitySha256 -and
        $report.targetVolumeAfter.sector.logicalBytes -eq $report.targetVolume.sector.logicalBytes -and
        $report.targetVolumeAfter.sector.physicalAtomicityBytes -eq $report.targetVolume.sector.physicalAtomicityBytes -and
        $report.targetVolumeAfter.sector.physicalPerformanceBytes -eq $report.targetVolume.sector.physicalPerformanceBytes -and
        $report.targetVolumeAfter.sector.effectiveAtomicityBytes -eq $report.targetVolume.sector.effectiveAtomicityBytes) 'TARGET_VOLUME_CHANGED'
    $report.filesAfter=@(Get-Rel75Files $directInstance)
    $report.logErrors=@(foreach ($name in 'error.log','error1.log','error2.log') {
        $path=Join-Path $directInstance $name
        if ((Get-Rel75PathState $path) -ceq 'PRESENT') { @{ file=$name; observation=Get-LocalDbLogErrorCodes $path } }
    })
    if ($boot.status -ceq 'READY') {
        Assert-B ($boot.engineVersion -ceq $report.selectedVersion) 'ENGINE_VERSION_CHANGED'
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
            $prefix=if ($path.StartsWith($logicalInstance+'\',[StringComparison]::OrdinalIgnoreCase)) { $logicalInstance } else { $directInstance }
            Assert-B ($path.StartsWith($prefix+'\',[StringComparison]::OrdinalIgnoreCase)) 'SYSTEM_FILE_OUTSIDE_INSTANCE'
            $relative=$path.Substring($prefix.Length+1)
            $physical=Join-Path $directInstance $relative
            $logical=Join-Path $logicalInstance $relative
            Assert-B ((Get-Rel75PathState $physical) -ceq 'PRESENT' -and [IO.File]::Exists($physical)) 'SYSTEM_FILE_UNSAFE'
            Assert-RouteSame $path $physical
            Assert-RouteSame $logical $physical
            Assert-B ($seen.Add((Get-RouteFinal $physical))) 'DUPLICATE_SYSTEM_FILE'
            $volumeId=Get-Rel755VolumeIdentity $physical ([IO.Path]::GetPathRoot($physical))
            Assert-B ($volumeId -ceq $report.targetVolume.volumeIdentitySha256) 'SYSTEM_FILE_VOLUME_MISMATCH'
            $rows.Add(@{ database=$fields[0].Trim(); volumeIdentitySha256=$volumeId; resolvedPathVerified=$true })
        }
        foreach ($db in 'master','model','msdb','tempdb') {
            Assert-B (@($rows | Where-Object database -CEQ $db).Count -ge 2) 'SYSTEM_FILE_INVENTORY_INCOMPLETE'
        }
        $report.systemFiles=@($rows.ToArray()); $report.systemFilesVerified=$true
        $report.disposition='READY'
    } else { $report.disposition='BOOTSTRAP_FAILED' }
    $report.phase='COMPLETE'
} catch {
    $report.failure=Get-SafeErrorCode $_
    $report.failureHResult=$_.Exception.GetBaseException().HResult
    $report.disposition='INCOMPLETE'
    Write-Host ("REL755B4 stopped at "+$report.phase+": "+$report.failure)
} finally {
    try {
        if ($bootInvoked) {
            Assert-B $coldProved 'STOP_OWNERSHIP_UNVERIFIED'
            $ctx=New-Rel75Context 15000
            $info=Invoke-Rel75Stage $ctx 'info' @('info','MSSQLLocalDB')
            if ($info.record.error -ceq 'AutomaticInstanceNotCreated' -and !$info.native.truncated -and $info.native.status -in 'OK','COMMAND_FAILED') {
                $report.engineDisposition='NOT_CREATED'
            } else {
                $state=Get-Rel75Instance $ctx 'MSSQLLocalDB' $report.selectedVersion
                if ($state -ceq 'Running') {
                    Assert-B $createObserved 'STOP_CREATE_NOT_OBSERVED'
                    $stop=Invoke-LocalDbProbe -Executable 'SqlLocalDB.exe' -Arguments @('stop','MSSQLLocalDB') -TimeoutMilliseconds 15000 -KillEntireProcessTree:$false
                    Assert-B ($stop.status -ceq 'OK' -and $stop.exitCode -eq 0 -and !$stop.truncated -and !$stop.stderr.Trim() -and
                        $stop.stdout.Trim() -ceq 'LocalDB instance "MSSQLLocalDB" stopped.') 'OWNED_ENGINE_STOP_FAILED'
                    Assert-B ((Get-Rel75Instance (New-Rel75Context 15000) 'MSSQLLocalDB' $report.selectedVersion) -ceq 'Stopped') 'OWNED_ENGINE_NOT_STOPPED'
                }
                $report.engineDisposition='STOPPED'
            }
        }
        Assert-NoSessionEngine
        if ($null -ne $early) {
            if ($mountAttempted) { Assert-MountBinding }
            try {
                $early.receipt.after=@(Get-B3FilePairs $route $logicalInstance $directInstance $ExperimentArm)
                $early.receipt.afterStatus='OK'
            } catch {
                $early.receipt.afterStatus='UNAVAILABLE'
                $early.receipt.fileErrorHResult=$_.Exception.GetBaseException().HResult
            }
        }
        if ($bootInvoked) {
            $report.logOpenErrors=@(foreach ($name in 'error.log','error1.log','error2.log') {
                Read-B4LogOpenErrors $directInstance $logicalInstance $name
            })
        }
        if ($mountAttempted) {
            # Remove only the positively bound access path, never a disk or DB.
            $d=Get-OwnedImageDisk $image $prior
            $parts=@(Get-Partition -DiskNumber $d.Number -PartitionNumber $bound[0].PartitionNumber)
            Assert-B ($parts.Count -eq 1) 'CLEANUP_PARTITION_UNVERIFIED'
            if (($route+'\') -iin @($parts[0].AccessPaths)) {
                Assert-MountBinding
                Remove-PartitionAccessPath -DiskNumber $d.Number -PartitionNumber $bound[0].PartitionNumber -AccessPath ($route+'\')
            }
            $parts=@(Get-Partition -DiskNumber $d.Number -PartitionNumber $bound[0].PartitionNumber)
            Assert-B ($parts.Count -eq 1) 'CLEANUP_PARTITION_UNVERIFIED'
        }
        if ($mountAttempted) {
            Assert-B (($route+'\') -notin @($parts[0].AccessPaths) -and (Get-Rel75PathState $route) -ceq 'PRESENT' -and
                [IO.Directory]::GetFileSystemEntries($route).Length -eq 0) 'MOUNT_REMOVAL_UNVERIFIED'
            $report.mountRemoved=$true
        }
        for ($i=$createdDirs.Count-1; $i -ge 0; $i--) {
            $dir=$createdDirs[$i]
            Assert-B ((Get-Rel75PathState $dir) -ceq 'PRESENT' -and [IO.Directory]::GetFileSystemEntries($dir).Length -eq 0) 'OWNED_EMPTY_DIRECTORY_UNVERIFIED'
            [IO.Directory]::Delete($dir,$false)
        }
        if ($null -ne $route -and $null -ne $report.parentInitiallyPresent) {
            if ($ExperimentArm -ceq 'instance-mount') {
                $expected=if ($report.parentInitiallyPresent) { 'PRESENT' } else { 'MISSING' }
                $report.originalDirectoryRestored=(Get-Rel75PathState $route) -ceq $expected -and
                    (!$report.parentInitiallyPresent -or [IO.Directory]::GetFileSystemEntries($route).Length -eq 0)
            } else {
                # Control has no redirected path. Its own database files remain on disposable VM.
                $report.originalDirectoryRestored=!$mountAttempted
            }
        }
        $report.localAppDataUnchanged=$null -ne $originalFolder -and
            [Environment]::GetFolderPath('LocalApplicationData') -ieq $originalFolder -and $env:LOCALAPPDATA -ceq $originalEnv
        $report.cleanupVerified=$report.localAppDataUnchanged -and $report.originalDirectoryRestored -and
            (!$mountAttempted -or $report.mountRemoved)
        Assert-B $report.cleanupVerified 'CLEANUP_UNVERIFIED'
    } catch {
        $report.cleanupFailure=Get-SafeErrorCode $_
        $report.cleanupHResult=$_.Exception.GetBaseException().HResult
        $report.cleanupVerified=$false
        $report.disposition='INCOMPLETE'
        # A possibly live engine or ambiguous path is left for VM disposal.
        Write-Host ("REL755B4 cleanup incomplete: "+$report.cleanupFailure)
    }
    $report.completedUtc=[DateTime]::UtcNow.ToString('o')
    Write-BReceipt 'route.json' $report
}
Write-Host ("REL755B4 "+$ExperimentArm+"/"+$ExperimentIteration+": "+$report.disposition)
if ($report.disposition -cne 'READY' -or !$report.cleanupVerified -or !$report.systemFilesVerified -or $null -eq $report.earlyStartup -or $report.earlyStartup.eventStatus -cne 'OK' -or $report.nativeCaptureStatus -cne 'OK') { exit 1 }
exit 0
