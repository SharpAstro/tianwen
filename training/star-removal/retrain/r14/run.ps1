# R14's training (the registration: #2698). R13's run (../r13/run.ps1) with R14's cache and names, in R14's frozen trainer
# (<experiments>/r14-run: main's training/denoise with #2700, FROZEN-AT.txt), and #2700's three switches:
#   --extra-loss-mask --extra-keep <mask>: the teacher cache's catalogued galaxy ellipses (beyond 8 px of a listed nucleus)
#       and its clipped tops of 8 px or more left out of the loss (48 galaxy cells, 21 big-star cells, 0.21 % of pixels);
#   --undershoot-weight 3e-5: output under the truth near removed stars charged (the dig);
#   --coarse-loss 3: the error's mean over 32 / 64 / 128 px blocks charged (a glow or a bulge taken).
# R9c's run line word for word otherwise (training/star-removal/retrain/r9c/run.ps1): r14_s0 from R9c's seed 0 and r14_s1
# from R9c's seed 1, on R14's synthetic cache and R11's teacher cache. Waits for the cache (chain.ps1's done file, a deadline
# of 48 hours) and trains through the shared GPU lock (<experiments>/gpu-run.ps1). Status in status.txt; stop with
# <experiments>/r14/stop.
$MachinePaths = "$PSScriptRoot/../../../denoise/machine-paths.ps1"
$MachinePaths = "$PSScriptRoot/../../../denoise/machine-paths.ps1"
$ErrorActionPreference = 'Stop'
$D = "$(& $MachinePaths experiments)/r14"
$status = "$D/status.txt"
function Set-Status([string]$t) { "$(Get-Date -Format o) $t" | Out-File $status -Encoding utf8 }
$base = @('--train', '--synthetic', '--loss', 'l2', '--upsample', '--cond-map', '--band-loss', '3',
    '--band-scales', '2,4 4,8', '--base', '32', '--schedule', 'plateau', '--steps', '480000', '--val-every', '500', '--patience', '24',
    '--max-decays', '4', '--min-improve', '0.001', '--gate-every', '0', '--seed', '0', '--checkpoint-every', '2000', '--resume',
    # No --save-best (2026-12-11): R9c's line has it, but under the cosine schedule R11's trainer never computes the held-out
    # objective, so it kept nothing and R9c and R13 were scored on their last step; main's trainer refuses it (#2334).
    '--levels', '4', '--max-ch', '384', '--base', '48', '--clip-grad', '8',
    '--schedule-on', 'main', '--grey-share', '0.33',
    '--schedule', 'cosine', '--steps', '30000', '--lr', '5e-5')
$r14 = @('--extra-loss-mask', '--extra-keep', "$(& $MachinePaths scratch)/r14-teach-masks/teach1r11-r14.keep.u8",
    '--undershoot-weight', '3e-5', '--coarse-loss', '3')
$runs = @(
    @{ Name = 'r14_s0'; Init = "$(& $MachinePaths experiments)/r9c/r9c_w3f5_s0.pt"; Seed = '0' },
    @{ Name = 'r14_s1'; Init = "$(& $MachinePaths experiments)/r9c-s1/r9c_w3f5_s1.pt"; Seed = '1' })
$cache = "$(& $MachinePaths scratch)/r2-synth32r14"
$extra = "$(& $MachinePaths rounds)/r2-teach1r11"
$done = "$(& $MachinePaths rounds)/r14-data/cache-synth.done"
try {
    foreach ($r in $runs) {
        if (Test-Path "$D/$($r.Name).pt") { continue }
        $deadline = (Get-Date).AddHours(48)
        while (-not (Test-Path $done)) {
            if ((Get-Date) -gt $deadline) { throw 'the cache was not prepared within 48 hours' }
            if (Test-Path "$D/stop") { Set-Status 'stopped waiting for the cache'; return }
            Set-Status 'waiting for the cache'
            Start-Sleep -Seconds 120
        }
        if (Test-Path "$D/stop") { Set-Status "stopped before $($r.Name)"; return }
        if (-not (Test-Path $r.Init)) { throw "no starting weights at $($r.Init)" }
        if (-not (Test-Path "$extra/meta.json")) { throw "no teacher cache at $extra" }
        $line = $base + @('--cache', $cache, '--extra-cache', $extra, '--seed', $r.Seed, '--init-from', $r.Init, '--ground-weight', '3', '--ground-sigma', '5') + $r14
        Set-Status "train $($r.Name)"
        Push-Location "$(& $MachinePaths experiments)/r14-run"
        try { & pwsh -NoProfile -File "$(& $MachinePaths experiments)/gpu-run.ps1" python -I n2n_smoke.py @line --out "$($r.Name).pt" *>> "$D/$($r.Name).log" }
        finally { Pop-Location }
        if ($LASTEXITCODE -ne 0) { throw "train $($r.Name) failed (exit $LASTEXITCODE)" }
        foreach ($f in Get-ChildItem $cache -Filter "$($r.Name)*.pt") { Copy-Item -Force $f.FullName $D }
    }
    Set-Status 'done: the two runs; next the export and the scoring (the registration)'
}
catch {
    Set-Status "failed: $_"
    throw
}
