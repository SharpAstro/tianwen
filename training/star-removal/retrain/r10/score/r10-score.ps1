# R10 (#2674): the registered scoring of R10's three models (docs/plans/star-remover-training.md, "R10: the known faults
# taught in the training truth"), R9c's chain with the binary changed (r10-step.sh's header says why and what was checked):
#   1. r10-step.sh per model (the scorecard as trained and through the chain, the faint-star audit, nebula rows, the
#      bright stars of bright_star_list.tsv: prediction 1 and the clipped-star guard), DEPTH 40, the ONNX exported before;
#   2. r10-plant.sh and r10-plant-stamps.sh (the planted rows, the dark-sky plants);
#   3. r10_heldout.py (NGC 1365 and the held-out masters of 12-01) and r10_split_heldout.py (the comet frame's core and
#      the newer split's held-out masters), as trained and through the chain;
#   4. the question at one view and at two (question/, question-v2/), R9c's seeds read again beside R10's;
#   5. r10_faults.py (predictions 2 and 3's rows) into faults.txt.
# Started under the shared GPU lock: pwsh -File <experiments>/gpu-run.ps1 pwsh -NoProfile -File r10-score.ps1
# Every stage is skipped when its output exists, so a relaunch resumes. Stop between stages: <experiments>/r10/score/stop.
# Disk guard as R9c's: a model is started only while D: holds at least 57 GB. NOTHING IS DECIDED HERE: the sheets are
# looked at first, then the rows are read by hand against the registration.
$MachinePaths = "$PSScriptRoot/../../../../denoise/machine-paths.ps1"
$ErrorActionPreference = 'Stop'
$D = "$(& $MachinePaths experiments)/r10/score"
$log = "$D/score.log"
$status = "$D/status.txt"
$bash = "$env:ProgramFiles/Git/bin/bash.exe"
$env:CUDA_VISIBLE_DEVICES = $null   # #2679: an inherited -1 makes DirectML fail in ORT's Run
$models = @('r10_s0', 'r10_s1', 'r10ctl_s0')
$caches = @{ r10_s0 = "$(& $MachinePaths scratch)/r2-synth32r10arm"; r10_s1 = "$(& $MachinePaths scratch)/r2-synth32r10arm";
             r10ctl_s0 = "$(& $MachinePaths scratch)/r2-synth32r10ctl" }
function Say([string]$what) { "$(Get-Date -Format o) $what" | Out-File $log -Append -Encoding utf8 }
function Set-Status([string]$t) { "$(Get-Date -Format o) $t" | Out-File $status -Encoding utf8; Say $t }
function Stopped { if (Test-Path "$D/stop") { Set-Status 'stopped by the stop file'; return $true }; return $false }
function Run-Py([string]$dir, [string]$script, [string[]]$rest, [string]$out) {
    $p = Start-Process python -ArgumentList (@('-I', $script) + $rest) -WorkingDirectory $dir -NoNewWindow -PassThru -Wait `
        -RedirectStandardOutput $out -RedirectStandardError "$out.err"
    if ($p.ExitCode -ne 0) { throw "$script exited $($p.ExitCode) (see $out and $out.err)" }
}
try {
    foreach ($m in $models) {
        if (Test-Path "$(& $MachinePaths experiments)/explore/$m/done") { Say "$m is scored already"; continue }
        if (Stopped) { return }
        $free = [math]::Round((Get-PSDrive ((& $MachinePaths rounds).Substring(0, 1))).Free / 1GB, 1)
        if ($free -lt 57) { throw "$((& $MachinePaths rounds).Substring(0, 2)) holds $free GB free, under 57: $m not started (the clean-up needs the owner's go)" }
        Set-Status "r10-step.sh $m ($((& $MachinePaths rounds).Substring(0, 2)) $free GB free)"
        $p = Start-Process $bash -ArgumentList "$D/r10-step.sh", $m, $caches[$m], '40' -WorkingDirectory "$(& $MachinePaths experiments)" -NoNewWindow -PassThru -Wait `
            -RedirectStandardOutput "$D/step-$m.log" -RedirectStandardError "$D/step-$m.err.log"
        Say "r10-step.sh $m exited $($p.ExitCode)"
        if ($p.ExitCode -ne 0 -or -not (Test-Path "$(& $MachinePaths experiments)/explore/$m/done")) { throw "r10-step.sh $m failed (see $D/step-$m.log)" }
    }
    foreach ($script in 'r10-plant.sh', 'r10-plant-stamps.sh') {
        $out = "$D/$script.log"
        if ((Test-Path $out) -and ((Get-Content $out -Raw) -match 'done|beside them')) { Say "$script ran already"; continue }
        if (Stopped) { return }
        Set-Status $script
        $p = Start-Process $bash -ArgumentList (@("$D/$script") + $models) -WorkingDirectory "$(& $MachinePaths experiments)" -NoNewWindow -PassThru -Wait `
            -RedirectStandardOutput $out -RedirectStandardError "$out.err"
        Say "$script exited $($p.ExitCode)"
        if ($p.ExitCode -ne 0) { throw "$script failed (see $out)" }
    }
    foreach ($s in @(@('r10_heldout.py', 'heldout.log'), @('r10_split_heldout.py', 'split-heldout.log'))) {
        $out = "$D/$($s[1])"
        if ((Test-Path $out) -and ((Get-Content $out -Raw) -match ' done')) { Say "$($s[0]) ran already"; continue }
        if (Stopped) { return }
        Set-Status $s[0]
        Run-Py $D "$D/$($s[0])" @() $out
    }
    $q = 'r9c_w3f5_s0,r9c_w3f5_s1,r10_s0,r10_s1,r10ctl_s0'
    foreach ($s in @(@('question', 'r10_question.py'), @('question-v2', 'r10_question_v2.py'))) {
        $out = "$D/$($s[0])/$($s[1] -replace '\.py$', '.log')"
        if ((Test-Path $out) -and ((Get-Content $out -Raw) -match ' done')) { Say "$($s[1]) ran already"; continue }
        if (Stopped) { return }
        Set-Status "$($s[1]) --models $q"
        Run-Py "$D/$($s[0])" "$D/$($s[0])/$($s[1])" @('--models', $q) $out
    }
    if (Stopped) { return }
    Set-Status 'r10_faults.py'
    Run-Py $D "$D/r10_faults.py" @() "$D/faults.txt"
    Set-Status 'done: R10 scored; LOOK AT THE SHEETS FIRST, then read the rows against the registration'
}
catch {
    Set-Status "failed: $_"
    throw
}
