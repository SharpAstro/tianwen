# E18 (docs/plans/denoiser-training.md, run log, "E18"; #2652 item 1): the runner's bound taught to the net. The shipped
# weights (convmapb_s2, rebuilt from the ONNX by n2n_from_onnx.py) fine-tuned on E16b's arm cache with --top-hinge, the
# squared excess of |output - truth| over 32 times each channel-pixel's own noise, against a control fine-tuned the same
# way without it. The plan's entry is the record; this header is its copy. Written 2026-12-07 by an investigator, launched
# the same day at the owner's word (#2673); the GPU is taken through <experiments>/gpu-run.ps1, one trainer at a time.
#
# ---------------------------------------------------------------------------------------------------
# ARMS. Both from convmapb_s2 (--init-from), E16b's line otherwise, with --lr 5e-5 --steps 20000 --max-decays 2
#   --clip-grad 8, seeds 0 and 1 interleaved (control 0, arm 0, control 1, arm 1). e18ctl: no hinge. e18arm:
#   --top-hinge 1e4 --top-sigmas 32. Final weights (_final.pt), as E16b scored.
# DATA. E16b's arm cache, prepared again from the surviving export (<rounds>/degraded/e16b) with E16b's own
#   prepare line and lists (<experiments>\e16b-lists): the same export and the same seeded pick, so the same cells.
# CHECKS before training: D1 the rebuilt weights equal the ONNX on the CPU to 1e-6 (n2n_from_onnx.py refuses otherwise);
#   D2 the prepared cache holds 675 training cells (630 picked, 45 bright) and 240 val cells over E16b's two val sessions,
#   as E16b's arm logged (<experiments>\e16b.log); D3 over the arm's first
#   500 steps the weighted hinge is 1 to 100 percent of the pixel term (its log's "top" column against "loss"); outside,
#   the weight is wrong for this cache and the run stops before seed 1.
# PREDICTIONS (arm against control, seed means; the plan states them in full):
#   P1 the net's own moves over 32 own sigma at 0.97 stretched and up on the twelve starless plates (N2nBrightPixelProbe.
#      CompareTheLevelRestoresAtTheTop, restore None, no bound) fall to at most 10 percent of the control's;
#   P2 under 0.97 they do not rise (at most the control's plus 10 percent);
#   P3 E17's eval rows (run-e17.ps1 -Models, four views, orc and est): error left within 0.02 of the control's in every
#      level and band, detail kept 1-2 px at the two bright levels at least 0.97, star spend at 10 percent within 0.3, R
#      within 2 points.
#   KILL: P3's detail kept under 0.97 or any error left 0.05 over the control's; or P1 above 50 percent.
# APART FROM the controller's well-covered stretch option (the owner's ask of 2026-12-07: stretch statistics, unit range and
#   tile placement from the well-covered area): E18 is the shipped stretch. --top-hinge reads the stored plane and the
#   truth's own level whatever stretch wrote them, so the two compose; an arm with both has the well-covered option alone
#   as its control.
# ---------------------------------------------------------------------------------------------------
#
# Run DETACHED; read the status file, never the log:
#   $s = (Resolve-Path .\run-e18.ps1).Path
#   Start-Process pwsh -ArgumentList '-NoProfile','-File',$s -NoNewWindow
# Stop between stages with <experiments>\e18.stop. Every stage is skipped when its output exists.
param(
    [string]$Export = "$(& "$PSScriptRoot/machine-paths.ps1" rounds)/degraded/e16b",
    [string]$Lists = "$(& "$PSScriptRoot/machine-paths.ps1" experiments)\e16b-lists",
    [string]$Scratch = (& "$PSScriptRoot/machine-paths.ps1" scratch),
    [string]$LogDir = (& "$PSScriptRoot/machine-paths.ps1" experiments),
    [string]$Model = "$PSScriptRoot\..\..\src\TianWen.AI.Imaging\models\tianwen_denoise_osc_convmapb_s2.onnx",
    [double]$TopHinge = 1e4,
    [int]$SeedCount = 2,
    [string]$Tag = 'e18'
)
$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot
$status = Join-Path $LogDir "$Tag.status"
$log = Join-Path $LogDir "$Tag.log"
$stopFile = Join-Path $LogDir "$Tag.stop"
$PID | Out-File (Join-Path $LogDir "$Tag.pid") -Encoding ascii
function Set-Status([string]$what) { "running $(Get-Date -Format o): $what" | Out-File $status -Encoding utf8 }
$cache = Join-Path $Scratch 'n2n-e18-arm'
$init = Join-Path $Scratch 'n2n-e18-init\convmapb_s2_from_onnx.pt'
try {
    $Model = (Resolve-Path $Model).Path
    $sha = (Get-FileHash $Model -Algorithm SHA256).Hash.ToLowerInvariant()
    $contract = Get-Content ([IO.Path]::ChangeExtension($Model, '.contract.json')) -Raw | ConvertFrom-Json
    if ($contract.onnxSha256 -and $contract.onnxSha256.ToLowerInvariant() -ne $sha) { throw "the weights do not match their contract ($sha)" }
    "E18 at $(git -C $PSScriptRoot rev-parse --short HEAD), from $sha" | Tee-Object -FilePath $log -Append
    $snap = Join-Path $LogDir "scripts-$Tag"
    New-Item -ItemType Directory -Force $snap | Out-Null
    Copy-Item *.py, run-e18.ps1 $snap -Force

    # D1: the shipped weights as a checkpoint, proved against onnxruntime.
    if (-not (Test-Path $init)) {
        Set-Status 'D1 rebuild the weights'
        New-Item -ItemType Directory -Force (Split-Path $init) | Out-Null
        & python n2n_from_onnx.py --onnx $Model --eval-cache (Join-Path $Scratch 'n2n-e2-eval4b-rfpcb') --out $init *>> $log
        if ($LASTEXITCODE -ne 0) { throw "D1 failed; see $log" }
    }
    # The arm cache, E16b's prepare line.
    if (-not (Test-Path (Join-Path $cache 'meta.json'))) {
        Set-Status 'prepare'
        & python n2n_smoke.py --prepare --root $Export --cache $cache --train-from-list (Join-Path $Lists 'arm-train.txt') `
            --val-from-list arms\bb-val-2.txt --cells-per-session 45 --val-cells-per-session 120 `
            --exclude-cells (Join-Path $Lists 'bright-arm.txt') --extra-cells (Join-Path $Lists 'bright-arm.txt') *>> $log
        if ($LASTEXITCODE -ne 0) { throw "prepare failed; see $log" }
    }
    $meta = Get-Content (Join-Path $cache 'meta.json') -Raw | ConvertFrom-Json
    "D2: $($meta.train_cells) training cells, $($meta.val_cells) val, val sessions $($meta.val_sessions -join '; ')" | Tee-Object -FilePath $log -Append
    if ($meta.train_cells -ne 675 -or $meta.val_cells -ne 240) { throw "D2 failed: not E16b's arm cache (675 / 240)" }

    $line = @('--train', '--cache', $cache, '--synthetic', '--loss', 'l2', '--upsample', '--cond-map', '--band-loss', '3',
        '--band-scales', '2,4 4,8', '--base', '32', '--schedule', 'plateau', '--steps', '20000', '--val-every', '500',
        '--patience', '4', '--max-decays', '2', '--min-improve', '0.001', '--gate-every', '500', '--lr', '5e-5',
        '--clip-grad', '8', '--init-from', $init)
    :seeds foreach ($seed in 0..($SeedCount - 1)) {
        foreach ($t in @(@{ Name = "e18ctl_s$seed"; More = @() }, @{ Name = "e18arm_s$seed"; More = @('--top-hinge', "$TopHinge", '--top-sigmas', '32') })) {
            if (Test-Path $stopFile) { "stop file present before $($t.Name)" | Tee-Object -FilePath $log -Append; break seeds }
            if (Test-Path (Join-Path $cache "$($t.Name).pt")) { continue }
            Set-Status "train $($t.Name)"
            "train $($t.Name) $(Get-Date -Format o)" | Tee-Object -FilePath $log -Append
            & pwsh -NoProfile -File "$(& "$PSScriptRoot/machine-paths.ps1" experiments)/gpu-run.ps1" python n2n_smoke.py @line --seed $seed --out "$($t.Name).pt" @($t.More) *>> (Join-Path $LogDir "$Tag-$($t.Name).log")
            if ($LASTEXITCODE -ne 0) { throw "train $($t.Name) failed" }
        }
    }
    "done $(Get-Date -Format o): trained; score with run-e17.ps1 -Tag $Tag -Models (the plan's E18 entry) and the probe" | Out-File $status -Encoding utf8
}
catch {
    "failed $(Get-Date -Format o): $_" | Out-File $status -Encoding utf8
    $_ | Out-String | Tee-Object -FilePath $log -Append
    throw
}
