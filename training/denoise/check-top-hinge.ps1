# #2652's --top-hinge checked against its parent trainer, on the CPU (CUDA_VISIBLE_DEVICES -1), so it needs no GPU lock:
# with the switch off, 40 steps of E16b's line from the shipped weights end on the parent's weights to the bit; with it on
# the run trains, logs its term and ends elsewhere. The parent is training/denoise at -ParentRef, taken out of git; the
# child is this checkout's. The cache is a small one cut from E16b's export (-Cache, prepared with n2n_smoke.py --prepare);
# the weights are the shipped ONNX rebuilt as a checkpoint (n2n_from_onnx.py). Logs and weights land in -Work.
param(
    [Parameter(Mandatory = $true)][string]$Cache,
    [Parameter(Mandatory = $true)][string]$InitFrom,
    [string]$Work = "$(& "$PSScriptRoot/machine-paths.ps1" experiments)/fix-denoise-top/check",
    [string]$ParentRef = 'main',
    [double]$TopHinge = 1000
)
$ErrorActionPreference = 'Stop'
$child = $PSScriptRoot
$parent = Join-Path $Work 'parent'
New-Item -ItemType Directory -Force $Work, $parent | Out-Null
Push-Location (git -C $child rev-parse --show-toplevel)
try {
    # The bytes as committed, through an archive file (which tar is first on PATH depends on the shell).
    git archive --format=tar -o "$Work/parent.tar" "$ParentRef" training/denoise
    if ($LASTEXITCODE -ne 0) { throw "could not take training/denoise out of $ParentRef" }
}
finally { Pop-Location }
& python -I -c @"
import os, sys, tarfile
with tarfile.open(sys.argv[1]) as t:
    for m in t.getmembers():
        if m.isfile() and m.name.startswith('training/denoise/') and m.name.count('/') == 2:
            with open(os.path.join(sys.argv[2], os.path.basename(m.name)), 'wb') as fh:
                fh.write(t.extractfile(m).read())
"@ "$Work/parent.tar" $parent
# -1, not empty: pwsh deletes a variable assigned the empty string, and the trainer then finds the GPU.
$env:CUDA_VISIBLE_DEVICES = '-1'
$line = @('--train', '--cache', $Cache, '--synthetic', '--loss', 'l2', '--upsample', '--cond-map', '--band-loss', '3',
    '--band-scales', '2,4 4,8', '--base', '32', '--schedule', 'plateau', '--steps', '40', '--val-every', '20', '--patience', '4',
    '--max-decays', '4', '--min-improve', '0.001', '--gate-every', '0', '--seed', '0', '--log-every', '10', '--init-from', $InitFrom)
function Run([string]$dir, [string]$name, [string[]]$more) {
    Push-Location $dir
    try { & python n2n_smoke.py @line --out "$name.pt" @more *> "$Work/$name.log" } finally { Pop-Location }
    if ($LASTEXITCODE -ne 0) { throw "$name failed (exit $LASTEXITCODE); see $Work/$name.log" }
    Move-Item -Force (Join-Path $Cache "$name.pt") "$Work/$name.pt"
}
Run $parent 'tophinge_parent' @()
Run $child 'tophinge_off' @()
Run $child 'tophinge_on' @('--top-hinge', "$TopHinge")
& python -I -c @"
import hashlib, sys, torch
def h(p):
    sd = torch.load(p, map_location='cpu', weights_only=False)['model']
    m = hashlib.sha256()
    for k in sorted(sd): m.update(k.encode()); m.update(sd[k].cpu().numpy().tobytes())
    return m.hexdigest()[:16]
W = sys.argv[1]
a, b, c = (h(f'{W}/tophinge_{n}.pt') for n in ('parent', 'off', 'on'))
print('parent', a, 'off', b, 'on', c); print('off equals parent:', a == b, '; on differs:', c != a)
"@ $Work
Select-String -Path "$Work/tophinge_on.log" -Pattern 'objective: \+|top ' | Select-Object -First 6 | ForEach-Object { $_.Line }
