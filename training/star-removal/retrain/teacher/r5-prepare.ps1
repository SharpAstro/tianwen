# R5's extra cache (the plan's registration of 2026-11-28, PR #2556): waits for the real-tile export (export.done), then
# prepares r2-teach1 with R4h's frozen trainer copy (C:/temp/e2/r4hi-run) from C:/temp/e2/h4/train.txt and val.txt (105
# and 8 sessions), 40 cells a session. NO --prepare-keep: the whole tile counts, since the teacher's plate is the answer
# everywhere. Writes only D:/temp/tianwen-scratch/r2-teach1. Detached from the PowerShell tool; log
# C:/temp/e2/h4/prepare.log; marker C:/temp/e2/h4/prepare.done; stop while waiting with C:/temp/e2/h4/prepare.stop.
param([Parameter(Mandatory)] [int]$ExportDriverPid)
$ErrorActionPreference = 'Stop'
$log = 'C:/temp/e2/h4/prepare.log'
function Say([string]$m) { "$(Get-Date -Format o) $m" | Add-Content $log }
$root = 'D:/temp/tianwen-scratch/r3-train-teach1/teach1'
$cache = 'D:/temp/tianwen-scratch/r2-teach1'
$run = 'C:/temp/e2/r4hi-run'
try {
    Say 'waiting for the export'
    $deadline = (Get-Date).AddHours(48)
    while (-not (Test-Path 'C:/temp/e2/h4/export.done')) {
        if ((Get-Date) -gt $deadline) { throw 'the export was not done within 48 hours' }
        if (Test-Path 'C:/temp/e2/h4/prepare.stop') { Say 'stopped'; return }
        $d = Get-Process -Id $ExportDriverPid -ErrorAction SilentlyContinue
        if (-not $d) { Start-Sleep -Seconds 5; if (-not (Test-Path 'C:/temp/e2/h4/export.done')) { throw 'the export driver ended without export.done; see export.log' } }
        Start-Sleep -Seconds 60
    }
    if (-not (Test-Path "$cache/meta.json")) {
        $free = [math]::Floor((Get-PSDrive D).Free / 1GB)
        if ($free -lt 78) { throw "D: has $free GB free; the cache (about 27 GB) wants 78 or more so the drive stays over its slow point" }
        New-Item -ItemType Directory -Force $cache | Out-Null
        Say "prepare $cache (D: $free GB free)"
        $p = Start-Process python -ArgumentList 'n2n_smoke.py', '--prepare', '--root', $root, '--cache', $cache,
            '--train-from-list', 'C:/temp/e2/h4/train.txt', '--val-from-list', 'C:/temp/e2/h4/val.txt',
            '--cells-per-session', '40', '--val-cells-per-session', '40' `
            -WorkingDirectory $run -NoNewWindow -PassThru -Wait -RedirectStandardOutput 'C:/temp/e2/h4/prepare-cache.log' -RedirectStandardError 'C:/temp/e2/h4/prepare-cache.err'
        if ($p.ExitCode -ne 0 -or -not (Test-Path "$cache/meta.json")) { throw "prepare exited $($p.ExitCode); see prepare-cache.err" }
    }
    $meta = Get-Content "$cache/meta.json" -Raw | ConvertFrom-Json
    Say "prepared: $($meta.cells) cells, $($meta.train_cells) train, $($meta.val_cells) val, $($meta.draws) draw(s)"
    Get-Date -Format o | Set-Content 'C:/temp/e2/h4/prepare.done'
}
catch {
    Say "FAILED: $_"
    throw
}
