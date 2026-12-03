# R5's real tiles (the plan's registration of 2026-11-28, PR #2556): R4k's export line with one change, --plates names
# the TEACHER's plates (teacher_combine.py --off med on the ten members' plates, then image fill-digs), each beside the
# plate builder's side files of that session. The 113 session ids of C:/temp/e2/h4/sessions.txt (R4k's real-train.txt
# and real-val.txt), 40 cells a session, one draw, seed 1. Build bh-bin15, as R4k's.
# Waits for the generator's marker (teacher.done), checks every session has its plate and side files, then exports.
# Resumable: the exporter skips a session already in degradations.jsonl. No StarXTerminator output is read.
# Launched detached from the PowerShell tool; log C:/temp/e2/h4/export.log; done marker C:/temp/e2/h4/export.done;
# stop while waiting with C:/temp/e2/h4/export.stop.
$ErrorActionPreference = 'Stop'
$log = 'C:/temp/e2/h4/export.log'
function Say([string]$m) { "$(Get-Date -Format o) $m" | Add-Content $log }
$bin = 'D:/temp/tianwen-scratch/bh-bin15/tianwen.exe'
$store = 'D:/Astro-Dataset/2026-10-12-full'
$plates = 'E:/tianwen-scratch/h4/teacher-med'
$out = 'D:/temp/tianwen-scratch/r3-train-teach1/teach1'
$sessions = Get-Content 'C:/temp/e2/h4/sessions.txt' | Where-Object { $_.Trim() -ne '' }
try {
    Say "waiting for the teacher's plates ($($sessions.Count) sessions)"
    $deadline = (Get-Date).AddHours(48)
    while (-not (Test-Path 'C:/temp/e2/h4/teacher.done')) {
        if ((Get-Date) -gt $deadline) { throw "the teacher's plates were not done within 48 hours" }
        if (Test-Path 'C:/temp/e2/h4/export.stop') { Say 'stopped'; return }
        Start-Sleep -Seconds 60
    }
    $missing = @()
    foreach ($s in $sessions) {
        $slug = $s -replace '[/|]', '_'
        foreach ($suffix in '_plate.fits', '_plate.profile.json', '_plate.stars.csv', '_plate.subtracted.fits.gz') {
            if (-not (Test-Path -LiteralPath "$plates/plates/$slug$suffix")) { $missing += "$slug$suffix" }
        }
    }
    if ($missing.Count -gt 0) { throw "missing in the plate store: $($missing.Count) files, first $($missing[0])" }
    $free = [math]::Floor((Get-PSDrive D).Free / 1GB)
    if ($free -lt 62) { throw "D: has $free GB free; the export wants 62 or more so the drive stays over its slow point" }
    Say "export of $($sessions.Count) sessions into $out with $bin, plates from $plates (D: $free GB free)"
    $a = @('dataset', 'degrade', '--bake', "`"$store`"", '--plates', "`"$plates`"", '--mode', 'stars', '--background', 'real',
        '--cells', '40', '--draws', '1', '--seed', '1', '--out', "`"$out`"")
    foreach ($s in $sessions) { $a += '--session'; $a += "`"$s`"" }
    $r = Start-Process $bin -ArgumentList $a -NoNewWindow -PassThru -Wait `
        -RedirectStandardOutput 'C:/temp/e2/h4/export.out.log' -RedirectStandardError 'C:/temp/e2/h4/export.err.log'
    Say "exporter exited $($r.ExitCode)"
    if ($r.ExitCode -eq 0) { Get-Date -Format o | Set-Content 'C:/temp/e2/h4/export.done' }
}
catch {
    Say "FAILED: $_"
    throw
}
