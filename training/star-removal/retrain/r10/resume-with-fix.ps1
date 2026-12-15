# The owner's "Switch to the fix" (2026-12-07): waits for the data driver (data.ps1, pid given) to end after the arm chain
# stopped at its stop file, checks the chain stopped before a step and not on a failure, then removes the stop file and starts
# data.ps1 again: the arm resumes at R8's nine with bin-fix (chain.ps1), then the control runs whole with it.
param([Parameter(Mandatory)][int]$DataPid)
$MachinePaths = "$PSScriptRoot/../../../denoise/machine-paths.ps1"
$ErrorActionPreference = 'Stop'
$log = "$(& $MachinePaths experiments)/r10/resume.log"
function Say([string]$what) { "$(Get-Date -Format o) $what" | Out-File $log -Append -Encoding utf8 }
try {
    $p = Get-Process -Id $DataPid -ErrorAction SilentlyContinue
    if ($p) { Say "waiting for data.ps1 ($DataPid)"; $p.WaitForExit() }
    $last = (Get-Content "$(& $MachinePaths experiments)/r10/chain-arm.log" -Tail 1)
    Say "the arm chain's last line: $last"
    if ($last -notmatch 'stopped before') { Say 'not a stop at a step boundary: nothing started'; exit 1 }
    if (-not (Test-Path "$(& $MachinePaths rounds)/r10-arm/synth/export.done")) { Say 'the 138 are not exported: nothing started'; exit 1 }
    Remove-Item "$(& $MachinePaths experiments)/r10/chain-arm.stop"
    $d = Start-Process pwsh -ArgumentList '-NoProfile', '-File', "$(& $MachinePaths experiments)/r10/data.ps1" -NoNewWindow -PassThru
    Say "data.ps1 started again, pid $($d.Id), with bin-fix for every step not yet run"
}
catch { Say "FAILED: $_"; throw }
