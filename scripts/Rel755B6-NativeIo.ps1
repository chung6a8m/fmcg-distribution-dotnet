# Called only by the guarded REL755B6 runner on a fresh hosted VM.
function Get-B6FileFamily([string]$Path,[string]$Logical,[string]$Direct) {
    $allowed='master.mdf','mastlog.ldf','model.mdf','modellog.ldf','msdbdata.mdf','msdblog.ldf','model_msdbdata.mdf','model_msdblog.ldf','model_replicatedmaster.mdf','model_replicatedmaster.ldf','tempdb.mdf','templog.ldf','error.log','error1.log','error2.log'
    foreach ($root in @($Logical,$Direct)) {
        $prefix=$root.TrimEnd('\')+'\'
        if ($Path.StartsWith($prefix,[StringComparison]::OrdinalIgnoreCase)) {
            $leaf=$Path.Substring($prefix.Length).ToLowerInvariant()
            if ($leaf -cin $allowed) { return $leaf }
        }
    }
    return 'OUTSIDE_OR_UNKNOWN'
}
function Get-B6LogProjection([string]$Text,[string]$Logical,[string]$Direct) {
    $lines=$Text -split '\r?\n'
    $rows=[Collections.Generic.List[object]]::new()
    $header=$null
    for ($i=0;$i -lt $lines.Count;$i++) {
        $line=$lines[$i]
        # SQL header and detail share a timestamp/spid prefix. Never associate a
        # detail with another context or a later Error header.
        if ($line -match '^\s*(?<prefix>\d{4}-\d\d-\d\d\s+\d\d:\d\d:\d\d(?:\.\d+)?\s+\S+)\s+Error:\s*(?<sql>\d+),\s*Severity:\s*(?<sev>\d+),\s*State:\s*(?<state>\d+)\.\s*$') {
            if ($null -ne $header) {
                $rows.Add(@{sql=$header.sql;severity=$header.severity;state=$header.state;line=$header.index+1;fileFamily='OUTSIDE_OR_UNKNOWN';osError=$null;detailStatus='UNMATCHED'})
                if ($rows.Count -gt 64) { return @{status='TRUNCATED';rows=@()} }
            }
            $header=$null
            if ($Matches.sql -in '17204','5120') {
                $header=@{prefix=$Matches.prefix;sql=[int]$Matches.sql;severity=[int]$Matches.sev;state=[int]$Matches.state;index=$i}
            }
            continue
        }
        if ($null -eq $header) {continue}
        if ($i -ne $header.index+1 -or !$line.StartsWith($header.prefix,[StringComparison]::Ordinal) -or
            $line.Length -le $header.prefix.Length -or ![char]::IsWhiteSpace($line[$header.prefix.Length])) {
            $rows.Add(@{sql=$header.sql;severity=$header.severity;state=$header.state;line=$header.index+1;fileFamily='OUTSIDE_OR_UNKNOWN';osError=$null;detailStatus='UNMATCHED'})
            $header=$null
            if ($rows.Count -gt 64) { return @{status='TRUNCATED';rows=@()} }
            continue
        }
        $detail=$line.Substring($header.prefix.Length).Trim()
        $path=$null; $os=$null
        if ($header.sql -eq 17204 -and $detail -match '(?i)\bCould not open file\s+(.+?)\s+for file number\s+\d+\.\s*OS error:\s*(\d{1,10})\b') {
            $path=$Matches[1].Trim('"',"'"); $code=$Matches[2]
        } elseif ($header.sql -eq 5120 -and $detail -match '(?i)\bUnable to open the physical file\s+"([^"]+)"\.\s*Operating system error\s+(\d{1,10})\b') {
            $path=$Matches[1];$code=$Matches[2]
        }
        if ($null -ne $path) {
            $n=[uint32]0
            if ([uint32]::TryParse($code,[ref]$n)) {$os=$n}
        }
        $family=if ($null -ne $path) { Get-B6FileFamily $path $Logical $Direct } else {'OUTSIDE_OR_UNKNOWN'}
        $rows.Add(@{sql=$header.sql;severity=$header.severity;state=$header.state;line=$header.index+1;fileFamily=$family;osError=$os;
            detailStatus=if ($null -ne $os) {'PARSED'} else {'UNMATCHED'}})
        $header=$null
        if ($rows.Count -gt 64) { return @{status='TRUNCATED';rows=@()} }
    }
    if ($null -ne $header) {
        $rows.Add(@{sql=$header.sql;severity=$header.severity;state=$header.state;line=$header.index+1;fileFamily='OUTSIDE_OR_UNKNOWN';osError=$null;detailStatus='UNMATCHED'})
    }
    if ($rows.Count -gt 64) { return @{status='TRUNCATED';rows=@()} }
    return @{status='OK';rows=@($rows.ToArray())}
}
function Read-B6LogOpenErrors([string]$Direct,[string]$Logical,[string]$Name) {
    if ($Name -cnotin 'error.log','error1.log','error2.log') { throw 'LOG_NAME_DENIED' }
    $path=Join-Path $Direct $Name
    $state=Get-Rel75PathState $path
    $r=[ordered]@{name=$Name;status=$state;bytesRead=0;rows=@();hresult=$null}
    if ($state -cne 'PRESENT') {return $r}
    $stream=$null
    try {
        if (([IO.File]::GetAttributes($path) -band [IO.FileAttributes]::Directory)) {$r.status='UNSAFE';return $r}
        $stream=[IO.File]::Open($path,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::ReadWrite -bor [IO.FileShare]::Delete)
        if ($stream.Length -gt 65536) {$r.status='TRUNCATED';return $r}
        $b=[byte[]]::new($stream.Length);$stream.ReadExactly($b);$r.bytesRead=$b.Length
        if ($stream.Length -ne $b.Length) {$r.status='CHANGED';return $r}
        $offset=0
        if ($b.Length -ge 2 -and $b[0] -eq 255 -and $b[1] -eq 254) {$enc=[Text.UnicodeEncoding]::new($false,$false,$true);$offset=2}
        elseif ($b.Length -ge 2 -and $b[0] -eq 254 -and $b[1] -eq 255) {$enc=[Text.UnicodeEncoding]::new($true,$false,$true);$offset=2}
        else {$enc=[Text.UTF8Encoding]::new($false,$true);if ($b.Length -ge 3 -and $b[0] -eq 239 -and $b[1] -eq 187 -and $b[2] -eq 191) {$offset=3}}
        $p=Get-B6LogProjection ($enc.GetString($b,$offset,$b.Length-$offset)) $Logical $Direct
        $r.status=$p.status;$r.rows=$p.rows
    } catch {$r.status='UNAVAILABLE';$r.hresult=$_.Exception.GetBaseException().HResult}
    finally {if ($null -ne $stream) {$stream.Dispose()}}
    return $r
}
function Start-B6Collector([string]$Route,[string]$Logical,[string]$Direct,[string]$Arm,[int]$Iteration) {
    $root=[IO.Path]::GetFullPath($env:RUNNER_TEMP)
    if ((Get-Rel75PathState $root) -cne 'PRESENT') {throw 'COLLECTOR_TEMP_UNSAFE'}
    $nonce=[Guid]::NewGuid().ToString('N')
    $dir=Join-Path $root ('rel755b6-trace-'+$nonce)
    if ((Get-Rel75PathState $dir) -cne 'MISSING') {throw 'COLLECTOR_TEMP_EXISTS'}
    [IO.Directory]::CreateDirectory($dir) | Out-Null
    $dll=Join-Path $PSScriptRoot '../tools/Rel755B6NativeIo/bin/Release/net10.0/Rel755B6NativeIo.dll'
    if ((Get-Rel75PathState $dll) -cne 'PRESENT') {throw 'COLLECTOR_BUILD_MISSING'}
    $pi=[Diagnostics.ProcessStartInfo]::new('dotnet.exe')
    $pi.UseShellExecute=$false;$pi.CreateNoWindow=$true
    $pi.RedirectStandardOutput=$true;$pi.RedirectStandardError=$true
    $pi.ArgumentList.Add([IO.Path]::GetFullPath($dll))
    $pi.Environment['REL755B6_CAPTURE_DIR']=$dir
    $pi.Environment['REL755B6_LAUNCHER_PID']=[string]$PID
    $pi.Environment['REL755B6_CAPTURE_NONCE']=$nonce
    $pi.Environment['REL755B6_LOGICAL']=$Logical
    $pi.Environment['REL755B6_DIRECT']=$Direct
    $pi.Environment['REL755B6_ARM']=$Arm
    $pi.Environment['REL755B6_ITERATION']=[string]$Iteration
    # Mount parent already proven. Additional aliases do not bypass B.2 guard.
    $parent=Split-Path -Parent $Direct
    $pi.Environment['REL755B6_RESOLVED']=if ([IO.Directory]::Exists($parent)) {(Get-RouteFinal $parent)+'\MSSQLLocalDB'} else {''}
    $process=[Diagnostics.Process]::Start($pi)
    $ctx=@{process=$process;stdout=$process.StandardOutput.ReadToEndAsync();stderr=$process.StandardError.ReadToEndAsync();dir=$dir;nonce=$nonce;status='UNAVAILABLE';bootstrapEndUtc=$null}
    $watch=[Diagnostics.Stopwatch]::StartNew()
    do {
        $ready=Join-Path $dir 'ready'
        if ([IO.File]::Exists($ready)) {
            if ([IO.File]::ReadAllText($ready) -ceq $nonce -and !$process.HasExited) {$ctx.status='ARMED'}
            break
        }
        if ($process.HasExited) {break}
        Start-Sleep -Milliseconds 100
    } while ($watch.ElapsedMilliseconds -lt 20000)
    return $ctx
}
function Complete-B6Collector($Context) {
    try {
        $stop=Join-Path $Context.dir 'stop'
        if (!$Context.process.HasExited) {
            $value=if ($null -eq $Context.bootstrapEndUtc) {'NOT_RUN'} else {$Context.bootstrapEndUtc}
            [IO.File]::WriteAllText($stop+'.tmp',$value,[Text.UTF8Encoding]::new($false))
            [IO.File]::Move($stop+'.tmp',$stop)
            if (!$Context.process.WaitForExit(15000)) {throw 'COLLECTOR_STOP_TIMEOUT'}
        }
        $file=Join-Path $Context.dir 'native.json'
        if ((Get-Rel75PathState $file) -cne 'PRESENT' -or ([IO.FileInfo]::new($file)).Length -gt 4194304) {return $null}
        $r=[IO.File]::ReadAllText($file) | ConvertFrom-Json -AsHashtable -Depth 20
        if ($r.nonce -cne $Context.nonce -or $r.schema -cne 'REL755B6_NATIVE_IO_V1') {throw 'COLLECTOR_IDENTITY_MISMATCH'}
        return $r
    } finally {
        # Do not stop or kill any SQL engine. Collector owns its session and has
        # its own hard watchdog; disposable VM handles any orphan on hard failure.
        $Context.process.Dispose()
    }
}
