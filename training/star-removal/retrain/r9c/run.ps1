# R9c (pre-registered on its issue before any step trained): R9b's arm with the weight lowered from 10 to 3
# (--ground-weight 3), the star floor kept at 5 (--ground-sigma 5, so noise alone marks nothing). It reads the dose: R9a
# and R9b, both at weight 10, took the bright ground's stars and the nebula's light with them. R7 seed 0 fine-tuned on
# R8's cache with R7's line, 30,000 steps of a cosine from 5e-5, the same frozen trainer as R9a and R9b
# (<experiments>/r9a-run). The control is R9a's (r9a_ctl_s0): the weight and the floor enter only the weight map, so a run
# without the weight is the same run. Then the read (r9c_stars.py, r9c_where.py), with R9b beside.
# Every stage is skipped when its output exists, so a relaunch resumes (the trainer resumes from its checkpoint).
# To stop between stages, create <experiments>/r9c/stop.
$MachinePaths = if ($env:TIANWEN_REPO) { "$env:TIANWEN_REPO/training/denoise/machine-paths.ps1" } else { "$PSScriptRoot/../../../denoise/machine-paths.ps1" }
$ErrorActionPreference = 'Stop'
$D = "$(& $MachinePaths experiments)/r9c"
$cache = "$(& $MachinePaths scratch)/r2-synth32n"
$extra = "$(& $MachinePaths rounds)/r2-teach1"
$init = "$(& $MachinePaths experiments)/r7/batch-peek/r7b_synth32twgm_s0.pt"
$status = "$D/status.txt"
function Set-Status([string]$t) { "$(Get-Date -Format o) $t" | Out-File $status -Encoding utf8 }
$line = @('--train', '--cache', $cache, '--synthetic', '--loss', 'l2', '--upsample', '--cond-map', '--band-loss', '3',
    '--band-scales', '2,4 4,8', '--base', '32', '--schedule', 'plateau', '--steps', '480000', '--val-every', '500', '--patience', '24',
    '--max-decays', '4', '--min-improve', '0.001', '--gate-every', '0', '--seed', '0', '--checkpoint-every', '2000', '--resume',
    '--extra-cache', $extra, '--levels', '4', '--max-ch', '384', '--base', '48', '--clip-grad', '8', '--save-best',
    '--schedule-on', 'main', '--grey-share', '0.33',
    # R9a's own, last so they win: the fine-tune's schedule and its start.
    '--schedule', 'cosine', '--steps', '30000', '--lr', '5e-5', '--init-from', $init)
try {
    $name = 'r9c_w3f5_s0'
    if (-not (Test-Path "$D/$name.pt")) {
        if (Test-Path "$D/stop") { Set-Status "stopped before $name"; return }
        Set-Status "train $name"
        Push-Location "$(& $MachinePaths experiments)/r9a-run"
        try { & python -I n2n_smoke.py @line --out "$name.pt" --ground-weight 3 --ground-sigma 5 *>> "$D/$name.log" } finally { Pop-Location }
        if ($LASTEXITCODE -ne 0) { throw "train $name failed (exit $LASTEXITCODE)" }
        foreach ($f in Get-ChildItem $cache -Filter "$name*.pt") { Move-Item -Force $f.FullName $D }
    }
    if (-not (Test-Path "$D/stars.txt")) {
        Set-Status 'read stars'
        & python -I "$D/r9c_stars.py" --out "$D/stars.txt" *> "$D/stars.log"
        if ($LASTEXITCODE -ne 0) { throw "the stars read failed (exit $LASTEXITCODE)" }
    }
    if (-not (Test-Path "$D/where.txt")) {
        Set-Status 'read where'
        & python -I "$D/r9c_where.py" --out "$D/where.txt" *> "$D/where.log"
        if ($LASTEXITCODE -ne 0) { throw "the where read failed (exit $LASTEXITCODE)" }
    }
    Set-Status 'done'
}
catch {
    Set-Status "failed: $_"
    throw
}
