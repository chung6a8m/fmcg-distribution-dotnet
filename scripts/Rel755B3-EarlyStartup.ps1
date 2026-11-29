# Read-only projection for the already fenced REL-75.5B.3 disposable VM experiment.
# No database bytes, raw paths, raw event messages, SDDL, account names or command lines are emitted.
function Initialize-B3Native {
    if ('Rel755Early.Native' -as [type]) { return }
    Add-Type -TypeDefinition @'
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;
namespace Rel755Early {
    public sealed class OpenResult {
        public int Win32 {get;set;}
        public uint? Attributes {get;set;}
        public uint? ReparseTag {get;set;}
        public int? MetadataWin32 {get;set;}
        public int? ResolveWin32 {get;set;}
        public string FinalPathSha256 {get;set;}
    }
    public static class Native {
        [StructLayout(LayoutKind.Sequential)]
        struct TagInfo { public uint Attributes, Tag; }
        [DllImport("kernel32.dll", CharSet=CharSet.Unicode, ExactSpelling=true, SetLastError=true)]
        static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security,
            uint disposition, uint flags, IntPtr template);
        [DllImport("kernel32.dll", SetLastError=true)]
        static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int cls, out TagInfo info, uint size);
        [DllImport("kernel32.dll", CharSet=CharSet.Unicode, ExactSpelling=true, SetLastError=true)]
        static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, StringBuilder path, uint len, uint flags);
        public static OpenResult Probe(string path, uint access, bool noFollow, bool resolve) {
            var result = new OpenResult();
            using (var h = CreateFileW(path, access, 7, IntPtr.Zero, 3,
                       0x02000000u | (noFollow ? 0x00200000u : 0u), IntPtr.Zero)) {
                if (h.IsInvalid) { result.Win32 = Marshal.GetLastWin32Error(); return result; }
                TagInfo tag;
                if (GetFileInformationByHandleEx(h, 9, out tag, 8)) {
                    result.Attributes=tag.Attributes; result.ReparseTag=tag.Tag;
                } else result.MetadataWin32=Marshal.GetLastWin32Error();
                if (resolve) {
                    var s=new StringBuilder(4096);
                    uint n=GetFinalPathNameByHandleW(h,s,(uint)s.Capacity,1);
                    if (n==0) result.ResolveWin32=Marshal.GetLastWin32Error();
                    else if (n>=s.Capacity) result.ResolveWin32=122;
                    else {
                        using (var sha=SHA256.Create()) {
                            result.FinalPathSha256=BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(
                                s.ToString().TrimEnd('\\').ToUpperInvariant()))).Replace("-","").ToLowerInvariant();
                        }
                    }
                }
            }
            return result;
        }
    }
}
'@
}
function Get-B3Acl([string]$Path) {
    try {
        $acl=Get-Acl -LiteralPath $Path -ErrorAction Stop
        $sid=[Security.Principal.WindowsIdentity]::GetCurrent().User
        $rules=@($acl.GetAccessRules($true,$true,[Security.Principal.SecurityIdentifier]))
        $owner=$acl.GetOwner([Security.Principal.SecurityIdentifier])
        $sddl=$acl.GetSecurityDescriptorSddlForm([Security.AccessControl.AccessControlSections]::Access)
        $digest=[Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($sddl))).ToLowerInvariant()
        return @{status='OK'; currentUserOwns=($owner -eq $sid); ruleCount=$rules.Count
            inheritedCount=@($rules | Where-Object IsInherited).Count; protected=$acl.AreAccessRulesProtected; daclSha256=$digest}
    } catch { return @{status='UNAVAILABLE'; hresult=$_.Exception.GetBaseException().HResult} }
}
function Get-B3Open([string]$Path,[bool]$NoFollow=$false) {
    # OPEN_EXISTING with full sharing. Request rights, close immediately; never write/read data.
    # Probes are outside the cold engine startup interval and only for proven experiment paths.
    $a=[Rel755Early.Native]::Probe($Path,0x80,$NoFollow,$true)
    if ($NoFollow -or $a.Win32 -ne 0) { return @{attributes=$a; read=$null; write=$null; acl=$null} }
    return @{attributes=$a
        read=[Rel755Early.Native]::Probe($Path,0x1,$false,$false).Win32
        write=[Rel755Early.Native]::Probe($Path,0x2,$false,$false).Win32
        acl=Get-B3Acl $Path}
}
function Get-B3FilePairs([string]$Route,[string]$LogicalInstance,[string]$DirectInstance,[string]$Arm) {
    Initialize-B3Native
    $directParent=[IO.Directory]::GetParent($DirectInstance).FullName
    $rows=[Collections.Generic.List[object]]::new()
    foreach ($name in 'parent','instance','master.mdf','mastlog.ldf','model.mdf','modellog.ldf','msdbdata.mdf','msdblog.ldf','model_msdbdata.mdf','model_msdblog.ldf','model_replicatedmaster.mdf','model_replicatedmaster.ldf','tempdb.mdf','templog.ldf','error.log','error1.log','error2.log') {
        $logical=switch ($name) { 'parent' {$Route} 'instance' {$LogicalInstance} default {Join-Path $LogicalInstance $name} }
        $direct=switch ($name) { 'parent' {$directParent} 'instance' {$DirectInstance} default {Join-Path $DirectInstance $name} }
        $state=Get-Rel75PathState $direct
        if ($state -notin 'MISSING','PRESENT') { $rows.Add(@{name=$name; state='UNSAFE_DIRECT'}); continue }
        # A missing file has no rights probe. For a present file first check same resolved handle path.
        if ($state -ceq 'MISSING') { $rows.Add(@{name=$name;state='MISSING'}); continue }
        $d=[Rel755Early.Native]::Probe($direct,0x80,$false,$true)
        $l=[Rel755Early.Native]::Probe($logical,0x80,$false,$true)
        $same=$d.Win32 -eq 0 -and $l.Win32 -eq 0 -and $null -ne $d.FinalPathSha256 -and $d.FinalPathSha256 -ceq $l.FinalPathSha256
        $row=@{name=$name;state='PRESENT';sameFinalPath=$same; directAttributes=$d; logicalAttributes=$l
            direct=$null;logical=$null;sizeBytes=$null;modifiedUtc=$null;mountObject=$null}
        if ($same) {
            $row.direct=Get-B3Open $direct
            $row.logical=Get-B3Open $logical
            if ($name -notin 'parent','instance') {
                $f=[IO.FileInfo]::new($direct)
                if ($f.Exists) { $row.sizeBytes=$f.Length; $row.modifiedUtc=$f.LastWriteTimeUtc.ToString('o') }
            }
        }
        if ($name -ceq 'parent' -and $Arm -ceq 'instance-mount') { $row.mountObject=Get-B3Open $logical $true }
        $rows.Add($row)
    }
    return @($rows.ToArray())
}
function Start-B3Early([string]$Route,[string]$LogicalInstance,[string]$DirectInstance,[string]$Arm) {
    $receipt=[ordered]@{schema='REL755B3_EARLY_STARTUP_V1'; before=@();after=@();eventStatus='NOT_RUN';traceStatus='NOT_RUN'
        eventCursor=$null;eventEndCursor=$null;eventScanned=0;events=@();processEvents=@()
        beforeStatus='NOT_RUN';afterStatus='NOT_RUN';fileErrorHResult=$null
        windowStartUtc=$null;bootstrapEndUtc=$null;windowEndUtc=$null;traceErrorHResult=$null;eventErrorHResult=$null}
    $context=@{receipt=$receipt; ids=@(); session=[Diagnostics.Process]::GetCurrentProcess().SessionId}
    try {
        $receipt.before=@(Get-B3FilePairs $Route $LogicalInstance $DirectInstance $Arm)
        $receipt.beforeStatus='OK'
    } catch {
        $receipt.beforeStatus='UNAVAILABLE';$receipt.fileErrorHResult=$_.Exception.GetBaseException().HResult
    }
    try {
        $last=Get-WinEvent -LogName Application -MaxEvents 1 -ErrorAction Stop
        $receipt.eventCursor=[long]$last.RecordId
        $last.Dispose()
        $receipt.eventStatus='ARMED'
    } catch { $receipt.eventStatus='UNAVAILABLE'; $receipt.eventErrorHResult=$_.Exception.GetBaseException().HResult }
    try {
        foreach ($kind in 'Start','Stop') {
            $id='rel755b3-'+$kind+'-'+[Guid]::NewGuid().ToString('N')
            Register-CimIndicationEvent -Namespace root/cimv2 -Query ("SELECT * FROM Win32_Process"+$kind+"Trace WHERE ProcessName = 'sqlservr.exe' AND SessionID = "+$context.session) -SourceIdentifier $id -ErrorAction Stop | Out-Null
            $context.ids+=@(@{id=$id;kind=$kind})
        }
        $receipt.traceStatus='ARMED'
    } catch { $receipt.traceStatus='UNAVAILABLE'; $receipt.traceErrorHResult=$_.Exception.GetBaseException().HResult }
    $receipt.windowStartUtc=[DateTime]::UtcNow.ToString('o')
    return $context
}
function Get-B3NumericCodes([string]$Message) {
    # Preserve numeric fields only; do not treat arbitrary numbers in paths as error codes.
    $sql=@([regex]::Matches($Message,'(?i)\b(?:SQL Server error|Error:)\s*(\d{3,5})\s*(?:,|\b)') | ForEach-Object {[int]$_.Groups[1].Value} | Sort-Object -Unique)
    $os=@([regex]::Matches($Message,'(?i)\b(?:operating system error|Win32 error|system error|OS error)\s*[:=]?\s*(\d{1,9})\b') | ForEach-Object {[int]$_.Groups[1].Value} | Sort-Object -Unique)
    $hex=@([regex]::Matches($Message,'(?i)\b(?:HRESULT|exception code|error code)\s*[:=]?\s*(0x[0-9a-f]{8})\b') | ForEach-Object {$_.Groups[1].Value.ToLowerInvariant()} | Sort-Object -Unique)
    return @{sql=$sql;os=$os;hex=$hex}
}
function Complete-B3Early($Context) {
    $r=$Context.receipt
    $r.bootstrapEndUtc=[DateTime]::UtcNow.ToString('o')
    # Bounded flush AFTER original bootstrap returned; not a retry or extra readiness budget.
    Start-Sleep -Milliseconds 1500
    $r.windowEndUtc=[DateTime]::UtcNow.ToString('o')
    $start=[DateTime]::Parse($r.windowStartUtc).ToUniversalTime()
    $end=[DateTime]::Parse($r.windowEndUtc).ToUniversalTime()
    try {
        $rows=[Collections.Generic.List[object]]::new()
        foreach ($s in $Context.ids) {
            foreach ($e in @(Get-Event -SourceIdentifier $s.id -ErrorAction SilentlyContinue)) {
                $v=$e.SourceEventArgs.NewEvent
                $utc=[DateTime]::FromFileTimeUtc([long]$v.TIME_CREATED)
                if ($utc -lt $start -or $utc -gt $end -or [int]$v.SessionID -ne $Context.session -or $v.ProcessName -ine 'sqlservr.exe') { continue }
                if ($rows.Count -ge 32) { $r.traceStatus='TRUNCATED'; break }
                $rows.Add(@{kind=$s.kind;utc=$utc.ToString('o');pid=[int]$v.ProcessID
                    parentPid=if ($s.kind -ceq 'Start') {[int]$v.ParentProcessID} else {$null}
                    exitStatus=if ($s.kind -ceq 'Stop') {[long]$v.ExitStatus} else {$null}})
            }
        }
        $r.processEvents=@($rows.ToArray() | Sort-Object utc,kind)
        if ($r.traceStatus -ceq 'ARMED') { $r.traceStatus='OK' }
    } catch { $r.traceStatus='UNAVAILABLE';$r.traceErrorHResult=$_.Exception.GetBaseException().HResult }
    finally {
        foreach ($s in $Context.ids) {
            Unregister-Event -SourceIdentifier $s.id -ErrorAction SilentlyContinue
            Remove-Event -SourceIdentifier $s.id -ErrorAction SilentlyContinue
        }
    }
    if ($r.eventStatus -cne 'ARMED') { return }
    try {
        $last=Get-WinEvent -LogName Application -MaxEvents 1 -ErrorAction Stop
        $r.eventEndCursor=[long]$last.RecordId
        $last.Dispose()
        if ($r.eventEndCursor -lt $r.eventCursor) { $r.eventStatus='CURSOR_RESET'; return }
        $events=@()
        if ($r.eventEndCursor -gt $r.eventCursor) {
            $q="*[System[(EventRecordID > "+$r.eventCursor+") and (EventRecordID <= "+$r.eventEndCursor+")]]"
            try { $events=@(Get-WinEvent -LogName Application -FilterXPath $q -MaxEvents 257 -ErrorAction Stop) }
            catch { if ($_.FullyQualifiedErrorId.Split(',')[0] -ne 'NoMatchingEventsFound') { throw } }
        }
        $r.eventScanned=$events.Count
        $rows=[Collections.Generic.List[object]]::new()
        foreach ($e in $events) {
            try {
                if ($e.TimeCreated.ToUniversalTime() -lt $start -or $e.TimeCreated.ToUniversalTime() -gt $end) { continue }
                $family=switch -Regex ($e.ProviderName) {
                    '^(SQLLocalDB.*|SQL Server Local Database Runtime .*)$' {'LOCALDB';break}
                    '^MSSQL(\$.*|SERVER)$' {'ENGINE';break}
                    '^Application Error$' {'APP_ERROR';break}
                    '^Windows Error Reporting$' {'WER';break}
                    default {$null}
                }
                if (!$family) {continue}
                $message='';$messageStatus='OK'
                try { $message=[string]$e.FormatDescription() } catch {$messageStatus='UNAVAILABLE'}
                $properties=@($e.Properties | ForEach-Object {[string]$_.Value})
                if ($family -in 'APP_ERROR','WER' -and ($message+' '+($properties -join ' ')) -notmatch '(?i)(?:^|[\\\s:])(?:sqlservr|sqllocaldb)\.exe(?:$|[\s,;])') {continue}
                $codes=Get-B3NumericCodes $message
                # Application Error 1000 insertion 6 is exception code; only retain when exactly 8 hex digits.
                if ($family -eq 'APP_ERROR' -and $e.Id -eq 1000 -and $properties.Count -gt 6 -and $properties[6] -match '^(?:0x)?([0-9a-fA-F]{8})$') {
                    $codes.hex=@($codes.hex+('0x'+$Matches[1].ToLowerInvariant()) | Sort-Object -Unique)
                }
                $xml=[xml]$e.ToXml()
                $rows.Add(@{recordId=[long]$e.RecordId;utc=$e.TimeCreated.ToUniversalTime().ToString('o');family=$family
                    eventId=[int]$e.Id;level=[int]$e.Level;providerPid=[long]$xml.Event.System.Execution.ProcessID
                    messageStatus=$messageStatus;codes=$codes})
            } finally {$e.Dispose()}
        }
        $r.events=@($rows.ToArray() | Sort-Object recordId)
        $r.eventStatus=if ($events.Count -gt 256 -or $r.eventEndCursor-$r.eventCursor -ne $events.Count) {'TRUNCATED_OR_GAP'} else {'OK'}
    } catch { $r.eventStatus='UNAVAILABLE'; $r.eventErrorHResult=$_.Exception.GetBaseException().HResult }
}
