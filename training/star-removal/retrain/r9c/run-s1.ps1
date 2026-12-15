# R9c's second seed (#2664, pre-registered on the issue before any step trained): R9c's arm on R7's seed 1, and its control.
#   r9c_w3f5_s1: R7 seed 1 fine-tuned as R9c was (--ground-weight 3 --ground-sigma 5), --seed 1;
#   r9c_ctl_s1:  the same run without the weight (R9a-c's line on seed 1).
# Then the cell read (r9cs1_stars.py, r9cs1_where.py: seed 1's three and seed 0's three beside), R8's scoring chain for
# both (r9cs1-score.ps1), and the question at one view and at two (question/, question-v2/), R7 seed 1 beside.
# The line is R9c's run.ps1's word for word but for --init-from (R7 seed 1) and --seed 1, last so they win.
# Every stage is skipped when its output exists, so a relaunch resumes (the trainer resumes from its checkpoint).
# To stop between stages, create <experiments>/r9c-s1/stop.
$MachinePaths = if ($env:TIANWEN_REPO) { "$env:TIANWEN_REPO/training/denoise/machine-paths.ps1" } else { "$PSScriptRoot/../../../denoise/machine-paths.ps1" }
$ErrorActionPreference = 'Stop'
$D = "$(& $MachinePaths experiments)/r9c-s1"
$cache = "$(& $MachinePaths scratch)/r2-synth32n"
$extra = "$(& $MachinePaths rounds)/r2-teach1"
$init = "$(& $MachinePaths experiments)/r7/batch-peek/r7b_synth32twgm_s1.pt"
$status = "$D/status.txt"
function Set-Status([string]$t) { "$(Get-Date -Format o) $t" | Out-File $status -Encoding utf8 }
function Stopped { if (Test-Path "$D/stop") { Set-Status 'stopped by the stop file'; return $true }; return $false }
$line = @('--train', '--cache', $cache, '--synthetic', '--loss', 'l2', '--upsample', '--cond-map', '--band-loss', '3',
    '--band-scales', '2,4 4,8', '--base', '32', '--schedule', 'plateau', '--steps', '480000', '--val-every', '500', '--patience', '24',
    '--max-decays', '4', '--min-improve', '0.001', '--gate-every', '0', '--seed', '0', '--checkpoint-every', '2000', '--resume',
    '--extra-cache', $extra, '--levels', '4', '--max-ch', '384', '--base', '48', '--clip-grad', '8', '--save-best',
    '--schedule-on', 'main', '--grey-share', '0.33',
    # R9a's own, last so they win: the fine-tune's schedule and its start; then this run's seed.
    '--schedule', 'cosine', '--steps', '30000', '--lr', '5e-5', '--init-from', $init, '--seed', '1')
try {
    foreach ($run in @(@{ Name = 'r9c_w3f5_s1'; Extra = @('--ground-weight', '3', '--ground-sigma', '5') },
                       @{ Name = 'r9c_ctl_s1'; Extra = @() })) {
        $name = $run.Name
        if (Test-Path "$D/$name.pt") { continue }
        if (Stopped) { return }
        Set-Status "train $name"
        Push-Location "$(& $MachinePaths experiments)/r9a-run"
        try { & python -I n2n_smoke.py @line --out "$name.pt" @($run.Extra) *>> "$D/$name.log" } finally { Pop-Location }
        if ($LASTEXITCODE -ne 0) { throw "train $name failed (exit $LASTEXITCODE)" }
        foreach ($f in Get-ChildItem $cache -Filter "$name*.pt") { Move-Item -Force $f.FullName $D }
    }
    if (-not (Test-Path "$D/stars.txt")) {
        if (Stopped) { return }
        Set-Status 'read stars'
        & python -I "$D/r9cs1_stars.py" --out "$D/stars.txt" *> "$D/stars.log"
        if ($LASTEXITCODE -ne 0) { throw "the stars read failed (exit $LASTEXITCODE)" }
    }
    if (-not (Test-Path "$D/where.txt")) {
        if (Stopped) { return }
        Set-Status 'read where'
        & python -I "$D/r9cs1_where.py" --out "$D/where.txt" *> "$D/where.log"
        if ($LASTEXITCODE -ne 0) { throw "the where read failed (exit $LASTEXITCODE)" }
    }
    if (Stopped) { return }
    Set-Status 'scoring'
    & pwsh -NoProfile -File "$D/r9cs1-score.ps1" -Names 'r9c_w3f5_s1,r9c_ctl_s1'
    if ((Get-Content "$D/r9cs1-score.log" -Raw) -notmatch 'done: r9c_w3f5_s1, r9c_ctl_s1 scored') { throw 'the scoring did not score both (r9cs1-score.log)' }
    $models = 'r7b_synth32twgm_s1,r9c_w3f5_s1,r9c_ctl_s1'
    if (Stopped) { return }
    Set-Status 'question, one view'
    & python -I "$D/question/r9cs1_question.py" --models $models *> "$D/question/r9cs1-question.log"
    if ($LASTEXITCODE -ne 0) { throw "the one-view question failed (exit $LASTEXITCODE)" }
    if (Stopped) { return }
    Set-Status 'question, two views'
    & python -I "$D/question-v2/r9cs1_question_v2.py" --models $models *> "$D/question-v2/r9cs1-question-v2.log"
    if ($LASTEXITCODE -ne 0) { throw "the two-view question failed (exit $LASTEXITCODE)" }
    Set-Status 'done'
}
catch {
    Set-Status "failed: $_"
    throw
}
