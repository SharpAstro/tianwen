# R9n, the kept-nuclei arm (#1658), for the controller to launch once chain.ps1 beside this file has prepared its caches:
# R9c's run (retrain/r9c/run.ps1) word for word, the same trainer (<experiments>/r9a-run), the same start (R7's seed 0) and
# the same 30,000 steps of a cosine from 5e-5 with --ground-weight 3 --ground-sigma 5, with one change: the two caches,
# whose training sessions holding a catalogued galaxy nucleus keep it in the truth and add the cells holding it. R9c is
# its control. Not launched by the session that wrote it. To stop between stages, create <experiments>/fix-nuclei/run.stop.
$MachinePaths = if ($env:TIANWEN_REPO) { "$env:TIANWEN_REPO/training/denoise/machine-paths.ps1" } else { "$PSScriptRoot/../../../denoise/machine-paths.ps1" }
$ErrorActionPreference = 'Stop'
$D = "$(& $MachinePaths experiments)/fix-nuclei/r9n"
$cache = "$(& $MachinePaths scratch)/r2-synth32nk"
$extra = "$(& $MachinePaths rounds)/r2-teach1n"
$init = "$(& $MachinePaths experiments)/r7/batch-peek/r7b_synth32twgm_s0.pt"
$line = @('--train', '--cache', $cache, '--synthetic', '--loss', 'l2', '--upsample', '--cond-map', '--band-loss', '3',
    '--band-scales', '2,4 4,8', '--base', '32', '--schedule', 'plateau', '--steps', '480000', '--val-every', '500', '--patience', '24',
    '--max-decays', '4', '--min-improve', '0.001', '--gate-every', '0', '--seed', '0', '--checkpoint-every', '2000', '--resume',
    '--extra-cache', $extra, '--levels', '4', '--max-ch', '384', '--base', '48', '--clip-grad', '8', '--save-best',
    '--schedule-on', 'main', '--grey-share', '0.33',
    '--schedule', 'cosine', '--steps', '30000', '--lr', '5e-5', '--init-from', $init)
New-Item -ItemType Directory -Force $D | Out-Null
$name = 'r9n_w3f5_s0'
if (Test-Path "$D/$name.pt") { return }
if (Test-Path "$(& $MachinePaths experiments)/fix-nuclei/run.stop") { return }
foreach ($c in $cache, $extra) { if (-not (Test-Path "$c/meta.json")) { throw "no prepared cache at $c; run chain.ps1 first" } }
Push-Location "$(& $MachinePaths experiments)/r9a-run"
try { & python -I n2n_smoke.py @line --out "$name.pt" --ground-weight 3 --ground-sigma 5 *>> "$D/$name.log" } finally { Pop-Location }
if ($LASTEXITCODE -ne 0) { throw "train $name failed (exit $LASTEXITCODE)" }
foreach ($f in Get-ChildItem $cache -Filter "$name*.pt") { Move-Item -Force $f.FullName $D }
