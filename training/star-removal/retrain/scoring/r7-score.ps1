# R7's registered scoring (plan: "R7, pre-registered 2026-12-01": "the training, the seeds, the scoring ... R6's, word
# for word"). This is <experiments>/r6/r6-score.ps1 with R7's weights folder, log and stop file, nothing else (the cache
# r2-synth32 stays R6's: the scoring reads it only for the export, and R7's cache holds R6's held-out cells unchanged).
# R6's scoring, as it stood: "scored as R5b was (explore/r4h1-step.sh through
# h4/r5-score.ps1: the frozen copy for the export, bh-bin14, the last step's weights, as trained and through the chain, the
# planted rows with --keep-overshoot), the best step's weights reported beside". This is h4/r5-score.ps1 with R6's weights
# folder, log and stop file, nothing else: each model through explore/r4h1-step.sh (R4h's frozen copy r4hi-run for the
# export, as R5b; R6's copy differs from it only in the trainer's grey-share switch, not the model; R7's from R6's only in
# the cache preparation), then the planted rows.
#   pwsh -NoProfile -File r7-score.ps1 -Names r7b_synth32twgm_s0,r7b_synth32twgm_s0best[,...]
# A name ending in "best" reads <base>.best.pt from <experiments>/r7/batch-peek, any other <name>.pt there.
# Disk guard: a model is started only while D: holds at least 57 GB free (a scored model writes about 6.7 GB there, and D:
# writes slowly under 50 GB); otherwise it is skipped and logged. Waits for no trainer on the 1070 first.
# NOTHING IS DECIDED HERE: the sheets are looked at first, then the rows are read by hand against the registration.
# Every child -NoNewWindow. Stop file: <experiments>/r7/r7-score.stop (read between models).
param([Parameter(Mandatory)] [string[]]$Names, [double]$MinFreeGB = 57)
$MachinePaths = if ($env:TIANWEN_REPO) { "$env:TIANWEN_REPO/training/denoise/machine-paths.ps1" } else { "$PSScriptRoot/../../../denoise/machine-paths.ps1" }
$Names = @($Names | ForEach-Object { $_ -split ',' })   # pwsh -File hands "a,b" over as one string
$ErrorActionPreference = 'Stop'
$log = "$(& $MachinePaths experiments)/r7/r7-score.log"
$stop = "$(& $MachinePaths experiments)/r7/r7-score.stop"
$bash = "$env:ProgramFiles/Git/bin/bash.exe"
$cache = "$(& $MachinePaths rounds)/r2-synth32"
$peek = "$(& $MachinePaths experiments)/r7/batch-peek"
function Say([string]$what) { "$(Get-Date -Format o) $what" | Out-File $log -Append -Encoding utf8 }
function TrainerOnGpu { Get-CimInstance Win32_Process -Filter "Name='python.exe'" | Where-Object { $_.CommandLine -match 'n2n_smoke\.py --train' } }
$deadline = (Get-Date).AddHours(72)
while (TrainerOnGpu) {
    if ((Get-Date) -gt $deadline) { Say 'a trainer still holds the 1070 after 72 hours; giving up'; return }
    if (Test-Path $stop) { Say 'stopped by the stop file while waiting for the 1070'; return }
    Start-Sleep -Seconds 120
}
$models = @()
foreach ($n in $Names) {
    if (Test-Path $stop) { Say 'stopped by the stop file'; break }
    $w = if ($n -like '*best') { "$peek/$($n.Substring(0, $n.Length - 4)).best.pt" } else { "$peek/$n.pt" }
    if (-not (Test-Path $w)) { Say "FAILED: no weights $w"; continue }
    if (Test-Path "$(& $MachinePaths experiments)/explore/$n/done") { Say "$n is scored already"; $models += $n; continue }
    $free = [math]::Round((Get-PSDrive ((& $MachinePaths rounds).Substring(0, 1))).Free / 1GB, 1)
    if ($free -lt $MinFreeGB) { Say "SKIPPED $n`: $((& $MachinePaths rounds).Substring(0, 2)) holds $free GB free, under $MinFreeGB (the clean-up needs the owner's go)"; continue }
    Say "r4h1-step.sh $n ($w; $((& $MachinePaths rounds).Substring(0, 2)) $free GB free)"
    $p = Start-Process $bash -ArgumentList "$(& $MachinePaths experiments)/explore/r4h1-step.sh", $n, $cache, 'none', $w `
        -WorkingDirectory "$(& $MachinePaths experiments)" -NoNewWindow -PassThru -Wait -RedirectStandardOutput "$(& $MachinePaths experiments)/h4/step-$n.log" -RedirectStandardError "$(& $MachinePaths experiments)/h4/step-$n.err.log"
    Say "r4h1-step.sh $n exited $($p.ExitCode)"
    if ($p.ExitCode -eq 0) { $models += $n } else { Say "FAILED: see h4/step-$n.log" }
}
if ($models.Count -gt 0) {
    foreach ($script in 'r4j-plant.sh', 'r4j-plant-stamps.sh') {
        if (Test-Path $stop) { Say 'stopped by the stop file'; return }
        Say "$script`: $($models -join ', ')"
        $p = Start-Process $bash -ArgumentList (@("$(& $MachinePaths experiments)/explore/$script") + $models) -WorkingDirectory "$(& $MachinePaths experiments)" -NoNewWindow -PassThru -Wait `
            -RedirectStandardOutput "$(& $MachinePaths experiments)/h4/$script-$($models -join '+').log" -RedirectStandardError "$(& $MachinePaths experiments)/h4/$script-$($models -join '+').err.log"
        Say "$script exited $($p.ExitCode)"
    }
}
Say "done: $($models -join ', ') scored; LOOK AT THE SHEETS FIRST, then read the rows against the registration"
