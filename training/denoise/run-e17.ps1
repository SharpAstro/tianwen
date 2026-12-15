# E17 (docs/plans/denoiser-training.md, run log, "E17, pre-registered"; the issue holds the registration as filed): the
# SHIPPED denoiser (tianwen_denoise_osc_convmapb_s2.onnx, through onnxruntime on the CPU, n2n_smoke.denoise_onnx) averaged
# over 1, 2, 4 and 8 views of each tile at inference, on E16b's eval: the fourteen fields in both plane conditions
# (n2n_starsplit.py). No training. The crowded check could not be rebuilt (the amendment on #2647).
#
# E16b's eval caches were deleted on 2026-10-11 (the inventory); this rebuilds them from the same bakes with run-e16b.ps1's
# own prepare lines and the bright-cell lists it wrote (<experiments>\e16b-lists, re-keyed for the full store in
# <experiments>\e17-lists). D1 (read before any views row): the 1-view row reproduces convmapb_s2's published rows.
#
# Run DETACHED; read the status file, never the log:
#   $s = (Resolve-Path .\run-e17.ps1).Path
#   Start-Process pwsh -ArgumentList '-NoProfile','-File',$s -NoNewWindow
# To stop between stages, create <experiments>\e17.stop. Every stage is skipped when its output exists, so a re-launch resumes.
param(
    [string]$Bake = "$(& "$PSScriptRoot/machine-paths.ps1" datasets)/2026-09-29-full",
    [string]$EvalBake = "$(& "$PSScriptRoot/machine-paths.ps1" datasets)/2026-09-28-evalplanes-pc",
    [string]$Scratch = (& "$PSScriptRoot/machine-paths.ps1" scratch),
    [string]$LogDir = (& "$PSScriptRoot/machine-paths.ps1" experiments),
    [string]$Lists = "$(& "$PSScriptRoot/machine-paths.ps1" experiments)\e16b-lists",
    [string]$Tianwen = "$PSScriptRoot\..\..\src\TianWen.Cli\bin\Release\net10.0\tianwen.exe",
    [string]$Model = "$PSScriptRoot\..\..\src\TianWen.AI.Imaging\models\tianwen_denoise_osc_convmapb_s2.onnx",
    [string]$Tag = 'e17',
    # Scores these models (slug=path#vN, n2n_starsplit.py's form) in place of the shipped model's four view counts: how a
    # later arm (E18, #2652) is scored on E17's rebuilt eval with E17's own lines. Unset, E17 as it ran.
    [string[]]$Models = @()
)
$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot

$status = Join-Path $LogDir "$Tag.status"
$log = Join-Path $LogDir "$Tag.log"
$stopFile = Join-Path $LogDir "$Tag.stop"
$PID | Out-File (Join-Path $LogDir "$Tag.pid") -Encoding ascii
function Set-Status([string]$what) { "running $(Get-Date -Format o): $what" | Out-File $status -Encoding utf8 }
function Read-List([string]$path) {
    Get-Content $path | Where-Object { $_.Trim() -and -not $_.StartsWith('#') } | ForEach-Object { $_.Trim() }
}
function Stop-Requested([string]$before) {
    if (Test-Path $stopFile) {
        "stop file present before $before; ending here" | Tee-Object -FilePath $log -Append
        "stopped $(Get-Date -Format o): before $before" | Out-File $status -Encoding utf8
        return $true
    }
    return $false
}
Set-Status 'starting'

try {
    $Model = (Resolve-Path $Model).Path
    if ((Get-Item $Model).Length -lt 1MB) { throw "$Model is not the weights (an LFS pointer?)" }
    $sha = (Get-FileHash $Model -Algorithm SHA256).Hash.ToLowerInvariant()
    $contract = Get-Content ([IO.Path]::ChangeExtension($Model, '.contract.json')) -Raw | ConvertFrom-Json
    if ($contract.onnxSha256 -and $contract.onnxSha256.ToLowerInvariant() -ne $sha) { throw "the weights do not match their contract ($sha)" }
    "E17 at $(git -C $PSScriptRoot rev-parse --short HEAD), weights $sha" | Tee-Object -FilePath $log -Append
    $snap = Join-Path $LogDir "scripts-$Tag"
    New-Item -ItemType Directory -Force $snap | Out-Null
    Copy-Item *.py, run-e17.ps1 $snap -Force

    $evalSolved = Join-Path $LogDir "gaia\solved-$(Split-Path -Leaf $EvalBake)"
    # The full store was re-keyed on 2026-10-02 (the filter appended to some session ids; the cells did not move), so the
    # three added fields' list and their bright cells are read through the ids it holds now: e17_rekey_lists.py (here)
    # writes <experiments>\e17-lists from E16b's own lists (the amendment on #2647).
    $rekeyed = Join-Path $LogDir 'e17-lists'
    $addedVal = Join-Path $rekeyed 'e16b-eval-bright.txt'
    if (-not (Test-Path $addedVal)) { throw "the re-keyed lists are not written: python -I $PSScriptRoot\e17_rekey_lists.py $PSScriptRoot" }
    $caches = @(
        @{ Name = 'n2n-bb-eval4'; Train = 'arms\bb-eval-train-2.txt'; Val = 'arms\bb-eval-4.txt'; Cells = 60; Root = $EvalBake; Solved = $evalSolved
           List = Join-Path $Lists 'bright-eval.txt'; Cache = Join-Path $Scratch 'n2n-bb-eval4-rfpcb'
           Fields = @('Small-Magellanic-Cloud/2026-08-01', 'Lagoon-and-Trifid/2023-08-03', 'Small-Magellanic-Cloud/2023-07-29', 'Carina-Wide/2025-03-19') },
        @{ Name = 'n2n-e2-eval4b'; Train = 'arms\eval-rf-train-1.txt'; Val = 'arms\eval4b-25full.txt'; Cells = 60; Root = $EvalBake; Solved = $evalSolved
           List = Join-Path $Lists 'bright-eval.txt'; Cache = Join-Path $Scratch 'n2n-e2-eval4b-rfpcb'
           Fields = @('HIP-34710/2025-12-28', 'HIP-85088/2025-05-20', 'V1045-Ori/2026-01-18', 'eta-Car-Nebula/2026-02-20') },
        @{ Name = 'n2n-eval4'; Train = 'arms\eval-rf-train-1.txt'; Val = 'arms\eval4-25full.txt'; Cells = 48; Root = $EvalBake; Solved = $evalSolved
           List = Join-Path $Lists 'bright-eval.txt'; Cache = Join-Path $Scratch 'n2n-eval4-rfpcb'
           Fields = @('Rim-Nebula/2025-05-02', 'Horsehead-Nebula/2025-10-28', 'Skull-and-Crossbones-Nebula/2026-02-14') },
        @{ Name = 'n2n-e16b-evalb'; Train = 'arms\eval-rf-train-1.txt'; Val = $addedVal; Cells = 60; Root = $Bake
           Solved = Join-Path $LogDir "gaia\solved-$(Split-Path -Leaf $Bake)"
           List = Join-Path $rekeyed 'bright-eval-added.txt'; Cache = Join-Path $Scratch 'n2n-e16b-evalb'
           Fields = @(Read-List $addedVal | ForEach-Object { ($_ -split '\|', 2)[0] }) })

    # 1. The eval caches, as run-e16b.ps1 prepared them, and the crowded cache as the plan's crowded check describes it.
    foreach ($c in $caches) {
        if (Test-Path (Join-Path $c.Cache 'meta.json')) { continue }
        if (-not (Test-Path $c.List)) { throw "the bright-cell list $($c.List) is gone" }
        if (Stop-Requested "prepare $($c.Name)") { return }
        Set-Status "prepare $(Split-Path -Leaf $c.Cache)"
        & python n2n_smoke.py --prepare --root $c.Root --cache $c.Cache --train-from-list $c.Train `
            --val-from-list $c.Val --cells-per-session 5 --val-cells-per-session $c.Cells --extra-cells $c.List *>> $log
        if ($LASTEXITCODE -ne 0) { throw "prepare $($c.Cache) failed (exit $LASTEXITCODE)" }
    }
    # The crowded check is NOT rebuilt (the amendment on #2647): the re-key dropped the Sgr Star Cloud's half pairs from
    # the store and their tiles are gone from disk, so its CROWDED population has no half B to be read against.

    # 2. Score. One run per field holds all four view counts, so they share the field's cells, masks and solves.
    if (Stop-Requested 'scoring') { return }
    if (Test-Path $Tianwen) { $env:TIANWEN_CLI = (Resolve-Path $Tianwen).Path }
    $models = if ($Models) { $Models } else { @(foreach ($v in 1, 2, 4, 8) { "convmapb_s2_v$v=$Model#v$v" }) }
    "scoring with n2n_starsplit.py sha256 $((Get-FileHash n2n_starsplit.py).Hash.Substring(0, 12)), n2n_smoke.py $((Get-FileHash n2n_smoke.py).Hash.Substring(0, 12))" | Tee-Object -FilePath $log -Append
    $failed = @()
    foreach ($cond in @('orc', 'est')) {
        $extra = @(if ($cond -eq 'orc') { '--plane-truth-anchor' })
        foreach ($c in $caches) {
            $env:TIANWEN_BAKES = $c.Root
            $env:TIANWEN_SOLVED_MASTERS = $c.Solved
            foreach ($f in $c.Fields) {
                $out = Join-Path $LogDir "$Tag-score-$cond-$($c.Name)-$($f -replace '[/\\ ]', '_').txt"
                if (Test-Path $out) { continue }
                if (Stop-Requested "score $cond $f") { return }
                Set-Status "score $cond $($c.Name) $f"
                & python n2n_starsplit.py --cache $c.Cache --models @models --only $f --per-session @extra *> "$out.partial"
                if ($LASTEXITCODE -ne 0) { $failed += "$cond $f (exit $LASTEXITCODE)" } else { Move-Item "$out.partial" $out -Force }
            }
        }
    }
    $summary = if ($failed) { "scoring failed: $($failed -join ', ')" } else { 'scored in both conditions' }
    "done $(Get-Date -Format o): $summary" | Out-File $status -Encoding utf8
}
catch {
    "failed $(Get-Date -Format o): $_" | Out-File $status -Encoding utf8
    $_ | Out-String | Tee-Object -FilePath $log -Append
    throw
}
