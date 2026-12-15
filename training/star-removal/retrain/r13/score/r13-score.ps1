# R13 (#2695): the registered scoring of R13's two models, R12's chain (../../r12/score/r12-score.ps1) word for word with
# R13's names, through R11's binary (<rounds>/r11/bin: R13 changes only the training data, so the scoring
# binary is R11's and R11's, R12's and R9c's rows stand beside R13's unchanged), with:
#   0. it waits for run.ps1's "done: the two runs" (scoring holds the GPU lock for hours), then exports each model by main's
#      n2n_export.py (<experiments>/r11/export-run) against R13's synthetic cache, so the contract states the well-covered
#      stretch and the 1e-5 quantile;
#   1. r13-step.sh per model, 2. the plants, 3. the held-out masters and the split's (R12's plates reused beside), 4. the
#      question at one view and at two (R9c's seeds read again beside), 5. the readers: r13_faults.py, r13_bright_read.py
#      (P2, the clipped stars), r13_m45.py (the M45 guard), r13_owner_sheets.py (the 1:1 sheet).
# Started outside the lock (Start-Process pwsh -File r13-score.ps1); it takes the lock (<experiments>/gpu-run.ps1) only once the
# training is done. Stop with <experiments>/r13/score/stop.
# NOTHING IS DECIDED HERE: the sheets are looked at first, then the rows are read by hand against the registration.
param([switch]$Locked)
$ErrorActionPreference = 'Stop'
$MachinePaths = "$PSScriptRoot/../../../../denoise/machine-paths.ps1"
$D = "$(& $MachinePaths experiments)/r13/score"
$log = "$D/score.log"
$status = "$D/status.txt"
$bash = "$env:ProgramFiles/Git/bin/bash.exe"
$env:CUDA_VISIBLE_DEVICES = $null
$models = @('r13_s0', 'r13_s1')
$cache = "$(& $MachinePaths scratch)/r2-synth32r13"
function Say([string]$what) { "$(Get-Date -Format o) $what" | Out-File $log -Append -Encoding utf8 }
function Set-Status([string]$t) { "$(Get-Date -Format o) $t" | Out-File $status -Encoding utf8; Say $t }
function Stopped { if (Test-Path "$D/stop") { Set-Status 'stopped by the stop file'; return $true }; return $false }
function Run-Py([string]$dir, [string]$script, [string[]]$rest, [string]$out) {
    $p = Start-Process python -ArgumentList (@('-I', $script) + $rest) -WorkingDirectory $dir -NoNewWindow -PassThru -Wait `
        -RedirectStandardOutput $out -RedirectStandardError "$out.err"
    if ($p.ExitCode -ne 0) { throw "$script exited $($p.ExitCode) (see $out and $out.err)" }
}
if (-not $Locked) {
    # A deadline, so the wait ends with its owner: run.ps1 waits up to 72 hours for the cache, then trains both seeds in
    # about 6.5 hours.
    $deadline = (Get-Date).AddHours(96)
    while ($true) {
        if (Stopped) { return }
        if ((Get-Date) -gt $deadline) { Set-Status 'failed: the two runs were not done within 96 hours'; throw 'the two runs were not done within 96 hours' }
        $run = if (Test-Path "$(& $MachinePaths experiments)/r13/status.txt") { Get-Content "$(& $MachinePaths experiments)/r13/status.txt" -Raw } else { '' }
        if ($run -match 'failed') { Set-Status "the training failed, nothing scored: $run"; return }
        if ($run -match 'done: the two runs') { break }
        Set-Status 'waiting for the two runs'
        Start-Sleep -Seconds 300
    }
    & pwsh -NoProfile -File "$(& $MachinePaths experiments)/gpu-run.ps1" pwsh -NoProfile -File "$D/r13-score.ps1" -Locked
    exit $LASTEXITCODE
}
try {
    foreach ($m in $models) {
        $logs = "$(& $MachinePaths scratch)/f2-logs-master/score-$m"
        if (Test-Path "$logs/$m.contract.json") { continue }
        if (Stopped) { return }
        Set-Status "export $m"
        New-Item -ItemType Directory -Force $logs, "$(& $MachinePaths experiments)/explore/$m" | Out-Null
        Copy-Item "$(& $MachinePaths experiments)/r13/$m.pt" "$cache/$m.pt" -Force
        $p = Start-Process python -ArgumentList 'n2n_export.py', '--cache', $cache, '--ckpt', "$m.pt", '--eval', $cache, '--out', $logs, '--name', "$m.onnx" `
            -WorkingDirectory "$(& $MachinePaths experiments)/r11/export-run" -NoNewWindow -PassThru -Wait -RedirectStandardOutput "$(& $MachinePaths experiments)/explore/$m/export.log" -RedirectStandardError "$(& $MachinePaths experiments)/explore/$m/export.err.log"
        if ($p.ExitCode -ne 0) { throw "the export of $m exited $($p.ExitCode)" }
    }
    foreach ($m in $models) {
        if (Test-Path "$(& $MachinePaths experiments)/explore/$m/done") { Say "$m is scored already"; continue }
        if (Stopped) { return }
        $free = [math]::Round((Get-PSDrive ((& $MachinePaths rounds).Substring(0, 1))).Free / 1GB, 1)
        if ($free -lt 57) { throw "$((& $MachinePaths rounds).Substring(0, 2)) holds $free GB free, under 57: $m not started" }
        Set-Status "r13-step.sh $m ($((& $MachinePaths rounds).Substring(0, 2)) $free GB free)"
        $p = Start-Process $bash -ArgumentList "$D/r13-step.sh", $m, $cache, 'none' -WorkingDirectory "$(& $MachinePaths experiments)" -NoNewWindow -PassThru -Wait `
            -RedirectStandardOutput "$D/step-$m.log" -RedirectStandardError "$D/step-$m.err.log"
        Say "r13-step.sh $m exited $($p.ExitCode)"
        if ($p.ExitCode -ne 0 -or -not (Test-Path "$(& $MachinePaths experiments)/explore/$m/done")) { throw "r13-step.sh $m failed (see $D/step-$m.log)" }
    }
    foreach ($script in 'r13-plant.sh', 'r13-plant-stamps.sh') {
        $out = "$D/$script.log"
        if ((Test-Path $out) -and ((Get-Content $out -Raw) -match 'done|beside them')) { Say "$script ran already"; continue }
        if (Stopped) { return }
        Set-Status $script
        $p = Start-Process $bash -ArgumentList (@("$D/$script") + $models) -WorkingDirectory "$(& $MachinePaths experiments)" -NoNewWindow -PassThru -Wait `
            -RedirectStandardOutput $out -RedirectStandardError "$out.err"
        if ($p.ExitCode -ne 0) { throw "$script failed (see $out)" }
    }
    foreach ($s in @(@('r13_heldout.py', 'heldout.log'), @('r13_split_heldout.py', 'split-heldout.log'))) {
        $out = "$D/$($s[1])"
        if ((Test-Path $out) -and ((Get-Content $out -Raw) -match ' done')) { Say "$($s[0]) ran already"; continue }
        if (Stopped) { return }
        Set-Status $s[0]
        Run-Py $D "$D/$($s[0])" @() $out
    }
    $q = 'r9c_w3f5_s0,r9c_w3f5_s1,r13_s0,r13_s1'
    foreach ($s in @(@('question', 'r13_question.py'), @('question-v2', 'r13_question_v2.py'))) {
        $out = "$D/$($s[0])/$($s[1] -replace '\.py$', '.log')"
        if ((Test-Path $out) -and ((Get-Content $out -Raw) -match ' done')) { Say "$($s[1]) ran already"; continue }
        if (Stopped) { return }
        Set-Status "$($s[1]) --models $q"
        Run-Py "$D/$($s[0])" "$D/$($s[0])/$($s[1])" @('--models', $q) $out
    }
    if (Stopped) { return }
    Set-Status 'the readers'
    Run-Py $D "$D/r13_faults.py" @() "$D/faults.txt"
    Run-Py $D "$D/r13_bright_read.py" @() "$D/bright.txt"
    Run-Py $D "$D/r13_m45.py" @() "$D/m45.txt"
    Run-Py $D "$D/r13_owner_sheets.py" @() "$D/owner-sheets.txt"
    Set-Status 'done: R13 scored; LOOK AT THE SHEETS FIRST, then read the rows against the registration'
}
catch {
    Set-Status "failed: $_"
    throw
}
