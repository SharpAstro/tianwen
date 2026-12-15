# R4h's export, 2026-11-22 (the plan's "R4h and R4i, pre-registered 2026-11-21", plan PR #2387, on main): synth32 on D:, the
# control. It is R4i's line (night-synth33.ps1) without --black-point-sigma, so the black point sits at each channel's minimum
# as in every export before: R4d's line (synth29's) with --noise-as-recorded, from the build frozen for these two arms
# (bh-bin12, main at the merge of #2377, its files dated 2026-11-21 20:12), with the export script frozen in <experiments>/r4hi.
# It could not run on 2026-11-21 for want of disk; the owner freed D: on 2026-11-22 (the data of r3-train-synth13 to 16).
# The cache, its upload and the Batch run follow in a chain of their own (night-synth32-train.ps1).
# Stop it with <experiments>/night-synth32.stop (and <rounds>/r3-train-synth32/export.stop between chunks).
$MachinePaths = if ($env:TIANWEN_REPO) { "$env:TIANWEN_REPO/training/denoise/machine-paths.ps1" } else { "$PSScriptRoot/../../../denoise/machine-paths.ps1" }
$ErrorActionPreference = 'Stop'
$log = "$(& $MachinePaths experiments)/night-synth32.log"
$stop = "$(& $MachinePaths experiments)/night-synth32.stop"
$root = "$(& $MachinePaths rounds)/r3-train-synth32"
$bin = "$(& $MachinePaths rounds)/bh-bin12/tianwen.exe"
function Say([string]$what) { "$(Get-Date -Format o) $what" | Out-File $log -Append -Encoding utf8 }

try {
    if (Test-Path $stop) { return }
    if (-not (Test-Path "$root/export.done")) {
        $free = (Get-PSDrive ((& $MachinePaths rounds).Substring(0, 1))).Free / 1GB
        if ($free -lt 70) { throw "$((& $MachinePaths rounds).Substring(0, 2)) has $([int]$free) GB free; the export takes up to 34 and its cache 27" }
        Say "export synth32 (export-synth.ps1 frozen in $(& $MachinePaths experiments)/r4hi, bh-bin12, no --black-point-sigma: the control)"
        $e = Start-Process pwsh -ArgumentList '-NoProfile', '-File', "$(& $MachinePaths experiments)/r4hi/export-synth.ps1", '-Root', $root, '-Name', 'synth32',
            '-Bin', $bin, '-BetaDraw', '0.3,1.3,6,3', '-Extra', '--saturated-own-share,--saturated-measured,--halo-over-plate,--noise-as-recorded',
            '-FaintStars', '3,1', '-Sessions', "$(& $MachinePaths experiments)/r4hi/synth-sessions.txt" `
            -NoNewWindow -PassThru -Wait -RedirectStandardOutput "$(& $MachinePaths experiments)/night-synth32-export.out" -RedirectStandardError "$(& $MachinePaths experiments)/night-synth32-export.err"
        if (-not (Test-Path "$root/export.done")) { throw "the export left no export.done (exit $($e.ExitCode)); see $root/export-chain.log" }
    }
    Say "done: synth32 exported; $((& $MachinePaths rounds).Substring(0, 2)) has $([int]((Get-PSDrive ((& $MachinePaths rounds).Substring(0, 1))).Free / 1GB)) GB free"
    'done' | Out-File "$(& $MachinePaths experiments)/night-synth32.done"
}
catch {
    Say "FAILED: $_"
    throw
}
