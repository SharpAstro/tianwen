# R11 (#2684): the registered scoring of R11's four models, R10's chain (../../r10/score/r10-score.ps1) through R11's binary
# (<rounds>/r11/bin, which gives bin-fix's plates bit for bit on R10 s0's contract and bh-bin14's within 3.3e-6
# on R9c s0's: <rounds>/r11/repro), with:
#   0. it waits for run.ps1's "done: the four runs" (scoring holds the GPU lock for hours, and a training run waits for the
#      lock three hours at most), then exports each model by the branch's n2n_export.py (<experiments>/r11/export-run) against
#      its own arm's synthetic cache, so the contract states the well-covered stretch and the 1e-5 quantile;
#   1. r11-step.sh per model (the contract check asks the quantile), 2. the plants, 3. the held-out masters and the split's,
#   4. the question at one view and at two (R9c's seeds read again beside), 5. the readers: r11_faults.py (P2, P3),
#      r11_bright_read.py (P1 and the clipped-star guard), r11_m45.py (the M45 guard), r11_owner_sheets.py (the 1:1 sheet).
# Started under the shared GPU lock: pwsh -File <experiments>/gpu-run.ps1 pwsh -NoProfile -File r11-score.ps1 (after the wait,
# so the lock is taken only once the training is done: see the bottom). Stop with <experiments>/r11/score/stop.
# NOTHING IS DECIDED HERE: the sheets are looked at first, then the rows are read by hand against the registration.
param([switch]$Locked)
$ErrorActionPreference = 'Stop'
$MachinePaths = "$PSScriptRoot/../../../../denoise/machine-paths.ps1"
$D = "$(& $MachinePaths experiments)/r11/score"
$log = "$D/score.log"
$status = "$D/status.txt"
$bash = "$env:ProgramFiles/Git/bin/bash.exe"
$env:CUDA_VISIBLE_DEVICES = $null
$models = @('r11a_s0', 'r11a_s1', 'r11b_s0', 'r11b_s1')
function CacheOf([string]$m) { "$(& $MachinePaths scratch)/r2-synth32r11$($m.Substring(3, 1))" }
function Say([string]$what) { "$(Get-Date -Format o) $what" | Out-File $log -Append -Encoding utf8 }
function Set-Status([string]$t) { "$(Get-Date -Format o) $t" | Out-File $status -Encoding utf8; Say $t }
function Stopped { if (Test-Path "$D/stop") { Set-Status 'stopped by the stop file'; return $true }; return $false }
function Run-Py([string]$dir, [string]$script, [string[]]$rest, [string]$out) {
    $p = Start-Process python -ArgumentList (@('-I', $script) + $rest) -WorkingDirectory $dir -NoNewWindow -PassThru -Wait `
        -RedirectStandardOutput $out -RedirectStandardError "$out.err"
    if ($p.ExitCode -ne 0) { throw "$script exited $($p.ExitCode) (see $out and $out.err)" }
}
if (-not $Locked) {
    # The wait, outside the lock; then the rest under it.
    while ($true) {
        if (Stopped) { return }
        $run = if (Test-Path "$(& $MachinePaths experiments)/r11/status.txt") { Get-Content "$(& $MachinePaths experiments)/r11/status.txt" -Raw } else { '' }
        if ($run -match 'failed') { Set-Status "the training failed, nothing scored: $run"; return }
        if ($run -match 'done: the four runs') { break }
        Set-Status 'waiting for the four runs'
        Start-Sleep -Seconds 300
    }
    & pwsh -NoProfile -File "$(& $MachinePaths experiments)/gpu-run.ps1" pwsh -NoProfile -File "$D/r11-score.ps1" -Locked
    exit $LASTEXITCODE
}
try {
    foreach ($m in $models) {
        $logs = "$(& $MachinePaths scratch)/f2-logs-master/score-$m"
        if (Test-Path "$logs/$m.contract.json") { continue }
        if (Stopped) { return }
        Set-Status "export $m"
        New-Item -ItemType Directory -Force $logs, "$(& $MachinePaths experiments)/explore/$m" | Out-Null
        Copy-Item "$(& $MachinePaths experiments)/r11/$m.pt" "$(CacheOf $m)/$m.pt" -Force
        $p = Start-Process python -ArgumentList 'n2n_export.py', '--cache', (CacheOf $m), '--ckpt', "$m.pt", '--eval', (CacheOf $m), '--out', $logs, '--name', "$m.onnx" `
            -WorkingDirectory "$(& $MachinePaths experiments)/r11/export-run" -NoNewWindow -PassThru -Wait -RedirectStandardOutput "$(& $MachinePaths experiments)/explore/$m/export.log" -RedirectStandardError "$(& $MachinePaths experiments)/explore/$m/export.err.log"
        if ($p.ExitCode -ne 0) { throw "the export of $m exited $($p.ExitCode)" }
    }
    foreach ($m in $models) {
        if (Test-Path "$(& $MachinePaths experiments)/explore/$m/done") { Say "$m is scored already"; continue }
        if (Stopped) { return }
        $free = [math]::Round((Get-PSDrive ((& $MachinePaths rounds).Substring(0, 1))).Free / 1GB, 1)
        if ($free -lt 57) { throw "$((& $MachinePaths rounds).Substring(0, 2)) holds $free GB free, under 57: $m not started" }
        Set-Status "r11-step.sh $m ($((& $MachinePaths rounds).Substring(0, 2)) $free GB free)"
        $p = Start-Process $bash -ArgumentList "$D/r11-step.sh", $m, (CacheOf $m), 'none' -WorkingDirectory "$(& $MachinePaths experiments)" -NoNewWindow -PassThru -Wait `
            -RedirectStandardOutput "$D/step-$m.log" -RedirectStandardError "$D/step-$m.err.log"
        Say "r11-step.sh $m exited $($p.ExitCode)"
        if ($p.ExitCode -ne 0 -or -not (Test-Path "$(& $MachinePaths experiments)/explore/$m/done")) { throw "r11-step.sh $m failed (see $D/step-$m.log)" }
    }
    foreach ($script in 'r11-plant.sh', 'r11-plant-stamps.sh') {
        $out = "$D/$script.log"
        if ((Test-Path $out) -and ((Get-Content $out -Raw) -match 'done|beside them')) { Say "$script ran already"; continue }
        if (Stopped) { return }
        Set-Status $script
        $p = Start-Process $bash -ArgumentList (@("$D/$script") + $models) -WorkingDirectory "$(& $MachinePaths experiments)" -NoNewWindow -PassThru -Wait `
            -RedirectStandardOutput $out -RedirectStandardError "$out.err"
        if ($p.ExitCode -ne 0) { throw "$script failed (see $out)" }
    }
    foreach ($s in @(@('r11_heldout.py', 'heldout.log'), @('r11_split_heldout.py', 'split-heldout.log'))) {
        $out = "$D/$($s[1])"
        if ((Test-Path $out) -and ((Get-Content $out -Raw) -match ' done')) { Say "$($s[0]) ran already"; continue }
        if (Stopped) { return }
        Set-Status $s[0]
        Run-Py $D "$D/$($s[0])" @() $out
    }
    $q = 'r9c_w3f5_s0,r9c_w3f5_s1,r11a_s0,r11a_s1,r11b_s0,r11b_s1'
    foreach ($s in @(@('question', 'r11_question.py'), @('question-v2', 'r11_question_v2.py'))) {
        $out = "$D/$($s[0])/$($s[1] -replace '\.py$', '.log')"
        if ((Test-Path $out) -and ((Get-Content $out -Raw) -match ' done')) { Say "$($s[1]) ran already"; continue }
        if (Stopped) { return }
        Set-Status "$($s[1]) --models $q"
        Run-Py "$D/$($s[0])" "$D/$($s[0])/$($s[1])" @('--models', $q) $out
    }
    if (Stopped) { return }
    Set-Status 'the readers'
    Run-Py $D "$D/r11_faults.py" @() "$D/faults.txt"
    Run-Py $D "$D/r11_bright_read.py" @() "$D/bright.txt"
    Run-Py $D "$D/r11_m45.py" @() "$D/m45.txt"
    Run-Py $D "$D/r11_owner_sheets.py" @() "$D/owner-sheets.txt"
    Set-Status 'done: R11 scored; LOOK AT THE SHEETS FIRST, then read the rows against the registration'
}
catch {
    Set-Status "failed: $_"
    throw
}
