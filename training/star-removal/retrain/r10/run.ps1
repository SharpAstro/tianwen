# R10's training (the registration: its issue). R9c's run line word for word (training/star-removal/retrain/r9c/run.ps1),
# R9c's frozen trainer (<experiments>/r9a-run), only the caches and the starting weights changed:
#   r10_s0    from R9c's seed 0, on the arm's caches          r10_s1    from R9c's seed 1, on the arm's caches
#   r10ctl_s0 from R9c's seed 0, on the control's caches (the stretch switches alone)
# Each waits for its caches (chain.ps1's done files, a deadline of 72 hours) and trains through the shared GPU lock
# (<experiments>/gpu-run.ps1), so it never shares the 1070 with E18 or a probe. Status in status.txt; stop with <experiments>/r10/stop.
$MachinePaths = "$PSScriptRoot/../../../denoise/machine-paths.ps1"
$ErrorActionPreference = 'Stop'
$D = "$(& $MachinePaths experiments)/r10"
$status = "$D/status.txt"
function Set-Status([string]$t) { "$(Get-Date -Format o) $t" | Out-File $status -Encoding utf8 }
$base = @('--train', '--synthetic', '--loss', 'l2', '--upsample', '--cond-map', '--band-loss', '3',
    '--band-scales', '2,4 4,8', '--base', '32', '--schedule', 'plateau', '--steps', '480000', '--val-every', '500', '--patience', '24',
    '--max-decays', '4', '--min-improve', '0.001', '--gate-every', '0', '--seed', '0', '--checkpoint-every', '2000', '--resume',
    '--levels', '4', '--max-ch', '384', '--base', '48', '--clip-grad', '8', '--save-best',
    '--schedule-on', 'main', '--grey-share', '0.33',
    '--schedule', 'cosine', '--steps', '30000', '--lr', '5e-5')
$runs = @(
    @{ Name = 'r10_s0'; Variant = 'arm'; Init = "$(& $MachinePaths experiments)/r9c/r9c_w3f5_s0.pt"; Seed = '0' },
    @{ Name = 'r10_s1'; Variant = 'arm'; Init = "$(& $MachinePaths experiments)/r9c-s1/r9c_w3f5_s1.pt"; Seed = '1' },
    @{ Name = 'r10ctl_s0'; Variant = 'ctl'; Init = "$(& $MachinePaths experiments)/r9c/r9c_w3f5_s0.pt"; Seed = '0' })
try {
    foreach ($r in $runs) {
        if (Test-Path "$D/$($r.Name).pt") { continue }
        $w = "$(& $MachinePaths rounds)/r10-$($r.Variant)"
        $deadline = (Get-Date).AddHours(72)
        while (-not ((Test-Path "$w/cache-synth.done") -and (Test-Path "$w/cache-teach.done"))) {
            if ((Get-Date) -gt $deadline) { throw "the $($r.Variant) caches were not prepared within 72 hours" }
            if (Test-Path "$D/stop") { Set-Status "stopped waiting for the $($r.Variant) caches"; return }
            Set-Status "waiting for the $($r.Variant) caches"
            Start-Sleep -Seconds 120
        }
        if (Test-Path "$D/stop") { Set-Status "stopped before $($r.Name)"; return }
        if (-not (Test-Path $r.Init)) { throw "no starting weights at $($r.Init)" }
        $cache = "$(& $MachinePaths scratch)/r2-synth32r10$($r.Variant)"
        $extra = "$(& $MachinePaths rounds)/r2-teach1r10$($r.Variant)"
        # R9c's line, the seed set to the run's (R9c's seed 1 ran at --seed 1 from R7's seed 1), the caches and init last so they win
        $line = $base + @('--cache', $cache, '--extra-cache', $extra, '--seed', $r.Seed, '--init-from', $r.Init, '--ground-weight', '3', '--ground-sigma', '5')
        Set-Status "train $($r.Name)"
        Push-Location "$(& $MachinePaths experiments)/r9a-run"
        try { & pwsh -NoProfile -File "$(& $MachinePaths experiments)/gpu-run.ps1" python -I n2n_smoke.py @line --out "$($r.Name).pt" *>> "$D/$($r.Name).log" }
        finally { Pop-Location }
        if ($LASTEXITCODE -ne 0) { throw "train $($r.Name) failed (exit $LASTEXITCODE)" }
        foreach ($f in Get-ChildItem $cache -Filter "$($r.Name)*.pt") { Move-Item -Force $f.FullName $D }
    }
    Set-Status 'done: the three runs; next the export and the scoring (the registration)'
}
catch {
    Set-Status "failed: $_"
    throw
}
