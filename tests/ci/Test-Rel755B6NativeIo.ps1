. (Join-Path $PSScriptRoot '../../scripts/Rel755B6-NativeIo.ps1')
$ErrorActionPreference='Stop'
$logical='C:\profile\Instances\MSSQLLocalDB';$direct='D:\MSSQLLocalDB'
$text=@'
2026-11-29 07:00:01.10 spid9s Error: 17204, Severity: 16, State: 1.
2026-11-29 07:00:01.10 spid9s FCB::Open failed: Could not open file C:\profile\Instances\MSSQLLocalDB\master.mdf for file number 1. OS error: 5(Access is denied.).
2026-11-29 07:00:02.10 spid9s Error: 5120, Severity: 16, State: 101.
2026-11-29 07:00:02.10 spid9s Unable to open the physical file "D:\MSSQLLocalDB\mastlog.ldf". Operating system error 32: "sharing violation".
2026-11-29 07:00:03.10 spid9s Error: 17204, Severity: 16, State: 1.
2026-11-29 07:00:03.10 spid10s FCB::Open failed: Could not open file C:\secret\master.mdf for file number 1. OS error: 5(Access is denied.).
'@
$r=Get-B6LogProjection $text $logical $direct
if ($r.status -cne 'OK' -or $r.rows.Count -ne 3 -or $r.rows[0].osError -ne 5 -or $r.rows[0].fileFamily -cne 'master.mdf' -or
    $r.rows[1].osError -ne 32 -or $r.rows[1].fileFamily -cne 'mastlog.ldf' -or $r.rows[2].detailStatus -cne 'UNMATCHED' -or $null -ne $r.rows[2].osError) {throw 'LOG_PROJECTION_FAILED'}
if (($r|ConvertTo-Json -Depth 8) -match 'secret|profile|Access is denied|sharing violation') {throw 'RAW_LOG_LEAK'}
if ((Get-B6FileFamily 'C:\secret\master.mdf' $logical $direct) -cne 'OUTSIDE_OR_UNKNOWN') {throw 'FOREIGN_PATH'}
Write-Host 'REL755B6 numeric SQL log projection PASS'
