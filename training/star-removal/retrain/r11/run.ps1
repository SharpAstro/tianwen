# R11's training (the registration: its issue). R9c's run line word for word (training/star-removal/retrain/r9c/run.ps1)
# in R11's frozen trainer (<experiments>/r11-run: R9c's, ../frozen/r9a-run, plus --oversample-cells and nothing else), with the
# caches, the starting weights and the nucleus dose changed:
#   r11a_s0 from R9c's seed 0 and r11a_s1 from R9c's seed 1 on arm a's caches (the giants with it);
#   r11b_s0 from R9c's seed 0 and r11b_s1 from R9c's seed 1 on arm b's (no giants); the teacher's cache is one for both;
#   every run draws the nucleus cells its synthetic root holds four times as often (--oversample-cells, #1658's dose).
# Each waits for its caches (chain.ps1's done files, a deadline of 72 hours) and trains through the shared GPU lock
# (<experiments>/gpu-run.ps1). Status in status.txt; stop with <experiments>/r11/stop.
$MachinePaths = "$PSScriptRoot/../../../denoise/machine-paths.ps1"
$ErrorActionPreference = 'Stop'
$D = "$(& $MachinePaths experiments)/r11"
$status = "$D/status.txt"
function Set-Status([string]$t) { "$(Get-Date -Format o) $t" | Out-File $status -Encoding utf8 }
$base = @('--train', '--synthetic', '--loss', 'l2', '--upsample', '--cond-map', '--band-loss', '3',
    '--band-scales', '2,4 4,8', '--base', '32', '--schedule', 'plateau', '--steps', '480000', '--val-every', '500', '--patience', '24',
    '--max-decays', '4', '--min-improve', '0.001', '--gate-every', '0', '--seed', '0', '--checkpoint-every', '2000', '--resume',
    '--levels', '4', '--max-ch', '384', '--base', '48', '--clip-grad', '8', '--save-best',
    '--schedule-on', 'main', '--grey-share', '0.33',
    '--schedule', 'cosine', '--steps', '30000', '--lr', '5e-5')
$runs = @(
    @{ Name = 'r11a_s0'; Arm = 'a'; Init = "$(& $MachinePaths experiments)/r9c/r9c_w3f5_s0.pt"; Seed = '0' },
    @{ Name = 'r11a_s1'; Arm = 'a'; Init = "$(& $MachinePaths experiments)/r9c-s1/r9c_w3f5_s1.pt"; Seed = '1' },
    @{ Name = 'r11b_s0'; Arm = 'b'; Init = "$(& $MachinePaths experiments)/r9c/r9c_w3f5_s0.pt"; Seed = '0' },
    @{ Name = 'r11b_s1'; Arm = 'b'; Init = "$(& $MachinePaths experiments)/r9c-s1/r9c_w3f5_s1.pt"; Seed = '1' })
$teachDone = "$(& $MachinePaths rounds)/r11-a/cache-teach.done"
try {
    foreach ($r in $runs) {
        if (Test-Path "$D/$($r.Name).pt") { continue }
        $w = "$(& $MachinePaths rounds)/r11-$($r.Arm)"
        $deadline = (Get-Date).AddHours(72)
        while (-not ((Test-Path "$w/cache-synth.done") -and (Test-Path $teachDone))) {
            if ((Get-Date) -gt $deadline) { throw "arm $($r.Arm)'s caches were not prepared within 72 hours" }
            if (Test-Path "$D/stop") { Set-Status "stopped waiting for arm $($r.Arm)'s caches"; return }
            Set-Status "waiting for arm $($r.Arm)'s caches"
            Start-Sleep -Seconds 120
        }
        if (Test-Path "$D/stop") { Set-Status "stopped before $($r.Name)"; return }
        if (-not (Test-Path $r.Init)) { throw "no starting weights at $($r.Init)" }
        $cache = "$(& $MachinePaths scratch)/r2-synth32r11$($r.Arm)"
        $extra = "$(& $MachinePaths rounds)/r2-teach1r11"
        $line = $base + @('--cache', $cache, '--extra-cache', $extra, '--seed', $r.Seed, '--init-from', $r.Init, '--ground-weight', '3', '--ground-sigma', '5',
            '--oversample-cells', "$w/nucleus-cells-synth.tsv", '--oversample-factor', '4')
        Set-Status "train $($r.Name)"
        Push-Location "$(& $MachinePaths experiments)/r11-run"
        try { & pwsh -NoProfile -File "$(& $MachinePaths experiments)/gpu-run.ps1" python -I n2n_smoke.py @line --out "$($r.Name).pt" *>> "$D/$($r.Name).log" }
        finally { Pop-Location }
        if ($LASTEXITCODE -ne 0) { throw "train $($r.Name) failed (exit $LASTEXITCODE)" }
        foreach ($f in Get-ChildItem $cache -Filter "$($r.Name)*.pt") { Move-Item -Force $f.FullName $D }
    }
    Set-Status 'done: the four runs; next the export and the scoring (the registration)'
}
catch {
    Set-Status "failed: $_"
    throw
}
