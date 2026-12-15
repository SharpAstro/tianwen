# R4h (the plan's registration of 2026-11-21, plan PR #2387): synth32's cache (the control: the black point at each channel's
# minimum), R4d's recipe, seed 0, from the trainer copy frozen for R4h and R4i (<experiments>/r4hi-run: R4f's rerun copy plus the
# black point parts of #2328), as a Batch job on a low-priority T4 that removes itself, capped at 36 hours. The same line as
# R4i's launch (r4iaz-launch.ps1) but for the tag, the name and the cache.
$MachinePaths = "$env:TIANWEN_REPO/training/denoise/machine-paths.ps1"
& "$env:TIANWEN_REPO/training/azure/launch-batch.ps1" -Tag r4haz -Name r4h_synth32_s0 -Seed 0 -Run "$(& $MachinePaths experiments)/r4hi-run" -CacheBlob r2-synth32/cache -TrainFlags '--levels 4 --max-ch 256 --clip-grad 8 --save-best' -MaxHours 36
exit $LASTEXITCODE
