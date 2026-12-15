# R12's training (the registration: its issue). R9c's run line word for word (training/star-removal/retrain/r9c/run.ps1) in
# R11's frozen trainer (<experiments>/r11-run, R9c's plus --oversample-cells, which R12 does not give: the nucleus cells are
# drawn at their own share again), with the cache and the starting weights changed:
#   r12_s0 from R9c's seed 0 and r12_s1 from R9c's seed 1, on R12's synthetic cache and R11's teacher cache.
# Waits for the cache (chain.ps1's done file, a deadline of 72 hours) and trains through the shared GPU lock
# (<experiments>/gpu-run.ps1). Status in status.txt; stop with <experiments>/r12/stop.
$MachinePaths = "$PSScriptRoot/../../../denoise/machine-paths.ps1"
$ErrorActionPreference = 'Stop'
$D = "$(& $MachinePaths experiments)/r12"
$status = "$D/status.txt"
function Set-Status([string]$t) { "$(Get-Date -Format o) $t" | Out-File $status -Encoding utf8 }
$base = @('--train', '--synthetic', '--loss', 'l2', '--upsample', '--cond-map', '--band-loss', '3',
    '--band-scales', '2,4 4,8', '--base', '32', '--schedule', 'plateau', '--steps', '480000', '--val-every', '500', '--patience', '24',
    '--max-decays', '4', '--min-improve', '0.001', '--gate-every', '0', '--seed', '0', '--checkpoint-every', '2000', '--resume',
    '--levels', '4', '--max-ch', '384', '--base', '48', '--clip-grad', '8', '--save-best',
    '--schedule-on', 'main', '--grey-share', '0.33',
    '--schedule', 'cosine', '--steps', '30000', '--lr', '5e-5')
$runs = @(
    @{ Name = 'r12_s0'; Init = "$(& $MachinePaths experiments)/r9c/r9c_w3f5_s0.pt"; Seed = '0' },
    @{ Name = 'r12_s1'; Init = "$(& $MachinePaths experiments)/r9c-s1/r9c_w3f5_s1.pt"; Seed = '1' })
$cache = "$(& $MachinePaths scratch)/r2-synth32r12"
$extra = "$(& $MachinePaths rounds)/r2-teach1r11"
$done = "$(& $MachinePaths rounds)/r12-data/cache-synth.done"
try {
    foreach ($r in $runs) {
        if (Test-Path "$D/$($r.Name).pt") { continue }
        $deadline = (Get-Date).AddHours(72)
        while (-not (Test-Path $done)) {
            if ((Get-Date) -gt $deadline) { throw 'the cache was not prepared within 72 hours' }
            if (Test-Path "$D/stop") { Set-Status 'stopped waiting for the cache'; return }
            Set-Status 'waiting for the cache'
            Start-Sleep -Seconds 120
        }
        if (Test-Path "$D/stop") { Set-Status "stopped before $($r.Name)"; return }
        if (-not (Test-Path $r.Init)) { throw "no starting weights at $($r.Init)" }
        if (-not (Test-Path "$extra/meta.json")) { throw "no teacher cache at $extra" }
        $line = $base + @('--cache', $cache, '--extra-cache', $extra, '--seed', $r.Seed, '--init-from', $r.Init, '--ground-weight', '3', '--ground-sigma', '5')
        Set-Status "train $($r.Name)"
        Push-Location "$(& $MachinePaths experiments)/r11-run"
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
