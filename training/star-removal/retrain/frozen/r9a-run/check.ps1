# R9a's frozen trainer copy (C:/temp/e2/r9a-run = r7-run plus --ground-weight and --init-from) checked against its parent:
# with the switches off, 40 steps of R7's line on R8's cache must end on r7-run's weights to the bit; with them on it must
# train, print its objective line and begin at R7 seed 0's weights. Logs and weights in D:/temp/tianwen-scratch/r9a-check.
$ErrorActionPreference = 'Stop'
$W = 'D:/temp/tianwen-scratch/r9a-check'
New-Item -ItemType Directory -Force $W | Out-Null
$cache = 'C:/temp/tianwen-scratch/r2-synth32n'
$extra = 'D:/temp/tianwen-scratch/r2-teach1'
$line = @('--train', '--cache', $cache, '--synthetic', '--loss', 'l2', '--upsample', '--cond-map', '--band-loss', '3',
    '--band-scales', '2,4 4,8', '--base', '32', '--schedule', 'plateau', '--steps', '40', '--val-every', '500', '--patience', '24',
    '--max-decays', '4', '--min-improve', '0.001', '--gate-every', '0', '--seed', '0', '--extra-cache', $extra,
    '--levels', '4', '--max-ch', '384', '--base', '48', '--clip-grad', '8', '--save-best', '--schedule-on', 'main', '--grey-share', '0.33')
function Run([string]$dir, [string]$name, [string[]]$more) {
    Push-Location $dir
    try { & python -I n2n_smoke.py @line --out "$name.pt" @more *> "$W/$name.log" } finally { Pop-Location }
    if ($LASTEXITCODE -ne 0) { throw "$name failed (exit $LASTEXITCODE); see $W/$name.log" }
    Move-Item -Force (Join-Path $cache "$name.pt") "$W/$name.pt"
    foreach ($f in Get-ChildItem $cache -Filter "$name*") { Move-Item -Force $f.FullName $W }
}
Run 'C:/temp/e2/r7-run' 'r9acheck_parent' @()
Run 'C:/temp/e2/r9a-run' 'r9acheck_off' @()
Run 'C:/temp/e2/r9a-run' 'r9acheck_on' @('--ground-weight', '10', '--init-from', 'C:/temp/e2/r7/batch-peek/r7b_synth32twgm_s0.pt')
& python -I -c @"
import hashlib, sys, torch
def h(p):
    sd = torch.load(p, map_location='cpu', weights_only=False)['model']
    m = hashlib.sha256()
    for k in sorted(sd): m.update(k.encode()); m.update(sd[k].cpu().numpy().tobytes())
    return m.hexdigest()[:16]
W = sys.argv[1]
a, b, c = (h(f'{W}/r9acheck_{n}.pt') for n in ('parent', 'off', 'on'))
print('parent', a, 'off', b, 'on', c); print('off equals parent:', a == b, '; on differs:', c != a)
"@ $W
