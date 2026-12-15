# Puts R7's drivers back at the scratch paths they call each other by (<experiments>/..., <scratch>/...), and
# rebuilds the two frozen trainer folders from the repo's training/denoise (minus eight files they never held) plus their frozen files. A DRY RUN
# unless -Apply: it prints what it would copy. It never overwrites a file that exists and differs, unless -Overwrite.
# The copies read the checkout from TIANWEN_REPO (set it before running them), which this script also sets for the
# current process only. See README.md beside this file and docs/architecture/star-remover-retrain.md.
#   pwsh -NoProfile -File restore-scratch.ps1 [-Apply] [-Overwrite]
param([switch]$Apply, [switch]$Overwrite)
$MachinePaths = "$PSScriptRoot/../../denoise/machine-paths.ps1"
$ErrorActionPreference = 'Stop'
$here = $PSScriptRoot
$repo = (Resolve-Path "$here/../../..").Path
$sr = "$repo/training/star-removal"
$e2 = "$(& $MachinePaths experiments)"
$map = [ordered]@{}
foreach ($n in 'r4h1-step.sh', 'pcs-run.sh', 'pcs_check.py', 'floor5-chain.sh', 'audit_bp.py', 'seeds_look.py', 'arm_look.py', 'pc_zoom.py',
    'r4j-plant.sh', 'r4j-plant-stamps.sh', 'plant-run.sh') { $map["$here/scoring/$n"] = "$e2/explore/$n" }
$map["$here/scoring/r7-score.ps1"] = "$e2/r7/r7-score.ps1"
$map["$here/scoring/r5a-reported.sh"] = "$e2/h4/r5a-reported.sh"
$map["$here/scoring/r5-look.sh"] = "$e2/h4/r5-look.sh"
$map["$here/scoring/knots.py"] = "$e2/union/knots.py"
foreach ($n in 'mono_test2.py', 'mono_plant.py', 'true_mono_plant.py', 'neb_curve.py', 'star_take.py', 'core_cover.py') { $map["$here/review/$n"] = "$e2/h4/review/$n" }
foreach ($n in 'r7_other_lagoons.py', 'r7_heldout.py', 'stall_rule.py', 'crop_cols.py', 'r7-train.txt', 'r7-train.README.txt', 'r7az-launch.ps1',
    'r7-upload.ps1', 'r7-check.sh', 'watch-r7-seeds.ps1') { $map["$here/r7/$n"] = "$e2/r7/$n" }
foreach ($n in 'night-synth32.ps1', 'night-synth32-train.ps1', 'r4haz-launch.ps1') { $map["$here/data-chain/$n"] = "$e2/$n" }
$map["$here/heldout/stack-night.ps1"] = "$e2/stack-e-nights/stack-night.ps1"
foreach ($n in 'export-synth.ps1', 'synth-sessions.txt') { $map["$sr/$n"] = "$e2/r4hi/$n" }   # the repo's own, byte for byte on 2026-12-03
foreach ($n in 'r5-export.ps1', 'r5-prepare.ps1', 'teacher-plates8.sh', 'restart-generator8.ps1', 'rules4.txt', 'sessions.txt', 'train.txt',
    'val.txt', 'teacher_combine.py') { $map["$here/teacher/$n"] = "$e2/h4/$n" }
# The frozen scorer variants, and beside them the files of their folders that were identical to the repo's on 2026-12-03.
$map["$here/frozen/r3g-src/score_whole.py"] = "$(& $MachinePaths scratch)/r3g-src/training/star-removal/score_whole.py"
# remover_check2.py and glow_ring.py were the repo's own until their measures moved into our own code (#2693, `tianwen
# dataset starless-check`; the repo's glow_ring.py keeps only the stretch nebula_faint_stars.py imports): the frozen ones are kept.
foreach ($n in 'remover_check2.py', 'glow_ring.py') {
    $map["$here/frozen/r3g-src/$n"] = "$(& $MachinePaths scratch)/r3g-src/training/star-removal/$n" }
foreach ($n in 'm31_nucleus.py', 'profiles.py', 'gaia_remover_check.py') {
    $map["$sr/$n"] = "$(& $MachinePaths scratch)/r3g-src/training/star-removal/$n" }
$map["$here/frozen/explore-reg/nebula_rows.py"] = "$e2/explore/reg/nebula_rows.py"
$map["$here/frozen/explore-frozen/nebula_stars_row.py"] = "$e2/explore/frozen/star-removal/nebula_stars_row.py"
foreach ($n in 'gaia_compact.py', 'bright_star_sheet.py') { $map["$sr/$n"] = "$e2/explore/frozen/star-removal/$n" }
$map["$repo/training/denoise/gaia_vizier.py"] = "$e2/explore/frozen/denoise/gaia_vizier.py"
$map["$here/frozen/explore/plant_stars.py"] = "$e2/explore/plant_stars.py"
# The two frozen trainer folders: the repo's training/denoise as of 2026-12-03, with the frozen files over it. Keyed by
# DESTINATION (both folders take the same repo sources, so a map keyed by source lost the first folder). The repo has
# eight files the folders never held (they were built from a branch plus patches), which a restore must not add; the folders' test_n2n_extra_cache.py is
# the older one (no ExtraRowsMaskAlone), frozen once under frozen/r7-run and the same in both.
$notInTheFolders = 'crowd_weight_share.py', 'test_n2n_black_point.py', 'test_n2n_crowd_weight.py', 'test_n2n_flux.py',
    'test_n2n_grey_share.py', 'test_n2n_init_from.py', 'test_n2n_mono_as_rgb.py', 'test_n2n_save_best.py'
$denoise = (Resolve-Path "$repo/training/denoise").Path
$frozenFiles = @{
    'r7-run' = 'n2n_smoke.py', 'test_n2n_extra_cache.py', 'FROZEN-AT.txt', 'CHECK-2026-11-21.txt', 'CHECK-2026-11-30.txt',
        'CHECK-2026-11-30-b.txt', 'low-beta-sessions.txt'
    'r4hi-run' = 'n2n_smoke.py', 'test_n2n_extra_cache.py', 'FROZEN-AT.txt', 'CHECK-2026-11-21.txt', 'low-beta-sessions.txt' }
$dstMap = [ordered]@{}
foreach ($run in 'r7-run', 'r4hi-run') {
    Get-ChildItem $denoise -Recurse -File | Where-Object { $_.FullName -notmatch '[\\/]__pycache__[\\/]' -and $notInTheFolders -notcontains $_.Name } | ForEach-Object {
        $rel = $_.FullName.Substring($denoise.Length).TrimStart('\', '/')
        $dstMap["$e2/$run/$rel"] = $_.FullName }
    foreach ($n in $frozenFiles[$run]) {
        $from = if ($n -eq 'test_n2n_extra_cache.py') { "$here/frozen/r7-run/$n" } else { "$here/frozen/$run/$n" }
        $dstMap["$e2/$run/$n"] = $from }
}
$pairs = @(foreach ($k in $map.Keys) { [pscustomobject]@{ Src = $k; Dst = $map[$k] } }) +
    @(foreach ($d in $dstMap.Keys) { [pscustomobject]@{ Src = $dstMap[$d]; Dst = $d } })

$copied = $skipped = $same = 0
foreach ($pair in $pairs) {
    $src = $pair.Src; $dst = $pair.Dst
    if (Test-Path $dst) {
        if ((Get-FileHash $src).Hash -eq (Get-FileHash $dst).Hash) { $same++; continue }
        if (-not $Overwrite) { "DIFFERS, kept: $dst"; $skipped++; continue }
    }
    if ($Apply) {
        New-Item -ItemType Directory -Force (Split-Path $dst) | Out-Null
        Copy-Item $src $dst -Force
    }
    "$(if ($Apply) { 'copied' } else { 'would copy' }): $dst"
    $copied++
}
"$copied $(if ($Apply) { 'copied' } else { 'to copy' }), $same already the same, $skipped kept because they differ (-Overwrite replaces them)"
if ($Apply) { $env:TIANWEN_REPO = $repo; "TIANWEN_REPO=$repo for this process; set it in the shell that runs the drivers" }
