# R7's seeds (the plan's "R7, pre-registered 2026-12-01"): R6's line exactly (R6b's width, the teacher's real-tile cache as
# the extra cache, the plateau on the main cache alone, --grey-share 0.33) on R7's main cache r2-synth32m (R6's cache plus
# 480 cells of twelve real mono sessions as three equal channels, --prepare --mono-as-rgb, #2612). The trainer copy is
# <experiments>/r7-run: R6's frozen copy (r6-run) with only #2612's n2n_smoke.py hunks applied (<experiments>/r7/r7-check.sh).
# A Batch job on a low-priority T4 that removes itself, 48 hours at most.
#   pwsh -NoProfile -File r7az-launch.ps1 -Seed 0|1 [-DryRun]
# Refuses unless both markers exist: registration-on-main.txt (R7's registration merged, patch id proven) and owner-go.txt
# (the owner's words, quoted, with the date), and unless both caches are uploaded.
param([Parameter(Mandatory)] [ValidateSet(0, 1)] [int]$Seed, [switch]$DryRun)
$MachinePaths = "$env:TIANWEN_REPO/training/denoise/machine-paths.ps1"
foreach ($u in "$(& $MachinePaths experiments)/upload-r2-teach1-cache.done", "$(& $MachinePaths experiments)/upload-r2-synth32m-cache.done") {
    if (-not (Test-Path $u)) { Write-Error "$u is missing: the cache is not uploaded"; exit 1 }
}
if (-not $DryRun) {
    foreach ($m in "$(& $MachinePaths experiments)/r7/registration-on-main.txt", "$(& $MachinePaths experiments)/r7/owner-go.txt") {
        if (-not (Test-Path $m)) { Write-Error "refused: $m is missing (the arm is held)"; exit 1 }
    }
}
$a = @{
    Seed = $Seed; Run = "$(& $MachinePaths experiments)/r7-run"
    CacheBlob = 'r2-synth32m/cache'; ExtraBlob = 'r2-teach1/cache'
    Tag = "r7baz$Seed"; Name = "r7b_synth32twgm_s$Seed"; MaxHours = 48
    TrainFlags = '--levels 4 --max-ch 384 --base 48 --clip-grad 8 --save-best --schedule-on main --grey-share 0.33'
}
& "$env:TIANWEN_REPO/training/azure/launch-batch.ps1" @a -DryRun:$DryRun
exit $LASTEXITCODE
