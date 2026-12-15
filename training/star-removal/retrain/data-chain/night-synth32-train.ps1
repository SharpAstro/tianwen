# R4h after its export (the plan's "R4h and R4i, pre-registered 2026-11-21", plan PR #2387): the cache, its upload and the
# Batch run, with the trainer copy the registration names (<experiments>/r4hi-run, the same bytes as for R4i).
#   1. waits for synth32's export (night-synth32.ps1);
#   2. the cache prepared on D: by r4hi-run. The registration's contract check for the control: the prepare prints
#      "each channel's minimum" and meta.json carries NO stretch_black_point_sigma; a cache of R4h's that carries one is
#      not trained from, since that would spoil the control;
#   3. that cache up to the container, capped at 10 Mb/s for the whole upload (the owner's rule for uploads from home);
#   4. the Batch job r4haz launched (r4haz-launch.ps1), which removes itself. It runs BESIDE R4i's job: the owner, 2026-11-22
#      14:15, "you can launch beside" (the first version of this script waited for R4i's weights, so two pools were never
#      asked for at once; the Batch account's low-priority quota is 350 cores, a T4 node takes 4).
# Every step skips itself when its output exists. Stop it with <experiments>/night-synth32-train.stop.
$MachinePaths = "$env:TIANWEN_REPO/training/denoise/machine-paths.ps1"
$ErrorActionPreference = 'Stop'
$azure = "$env:TIANWEN_REPO/training/azure"
$log = "$(& $MachinePaths experiments)/night-synth32-train.log"
$stop = "$(& $MachinePaths experiments)/night-synth32-train.stop"
$root = "$(& $MachinePaths rounds)/r3-train-synth32"
$cache = "$(& $MachinePaths rounds)/r2-synth32"
$run = "$(& $MachinePaths experiments)/r4hi-run"
function Say([string]$what) { "$(Get-Date -Format o) $what" | Out-File $log -Append -Encoding utf8 }
# One folder up to one blob folder, capped at 10 Mb/s or lower. The uploader continues where a stopped pass left off
# (upload-cache.ps1, blockupload.py), so a pass that ends early is followed by another. Each pass reads its cap from
# <experiments>/upload-cap-mbps.txt (1 to 10; anything else or no file is 10): the owner, 2026-11-22 15:45, asked for 5 for
# a while. To change it, write the file and stop the running blockupload.py by its pid; the next pass takes the new cap.
$capFile = "$(& $MachinePaths experiments)/upload-cap-mbps.txt"
function Send([string]$source, [string]$blob) {
    $tag = 'upload-' + ($blob.Trim('/') -replace '[/\\]', '-')
    if (Test-Path "$(& $MachinePaths experiments)/$tag.done") { return }
    foreach ($pass in 1..12) {
        if (Test-Path $stop) { return }
        $cap = 10
        if (Test-Path $capFile) { $c = 0; if ([int]::TryParse((Get-Content $capFile -Raw).Trim(), [ref]$c) -and $c -ge 1 -and $c -le 10) { $cap = $c } }
        $a = @('-NoProfile', '-File', "$azure/upload-cache.ps1", '-Source', $source, '-Blob', $blob, '-CapMbps', "$cap")
        Say "upload $blob, pass $pass, capped at $cap Mb/s"
        $p = Start-Process pwsh -ArgumentList $a -NoNewWindow -PassThru -RedirectStandardOutput "$(& $MachinePaths experiments)/$tag.out" -RedirectStandardError "$(& $MachinePaths experiments)/$tag.err"
        $null = $p.Handle
        $p.WaitForExit()
        if (Test-Path "$(& $MachinePaths experiments)/$tag.done") { Say "upload $blob done"; return }
        Start-Sleep -Seconds 20
    }
    throw "upload $blob did not finish in twelve passes; see $(& $MachinePaths experiments)/$tag.log"
}

try {
    if (Test-Path $stop) { return }
    Say 'waiting for synth32 to finish exporting'
    $deadline = (Get-Date).AddHours(48)
    while (-not (Test-Path "$root/export.done")) {
        if ((Get-Date) -gt $deadline) { throw 'synth32 did not finish exporting within 48 hours' }
        if (Test-Path $stop) { return }
        if (Test-Path "$(& $MachinePaths experiments)/night-synth32.stop") { throw 'the synth32 export chain was stopped' }
        if (Test-Path "$root/export.stop") { throw "the export stopped itself; see $root/export-chain.log" }
        Start-Sleep -Seconds 120
    }
    if (-not (Test-Path "$cache/meta.json")) {
        $free = (Get-PSDrive ((& $MachinePaths rounds).Substring(0, 1))).Free / 1GB
        if ($free -lt 32) { throw "$((& $MachinePaths rounds).Substring(0, 2)) has $([int]$free) GB free; a cache takes 27" }
        Say "prepare the synth32 cache on $((& $MachinePaths rounds).Substring(0, 2)) (r4hi-run); $((& $MachinePaths rounds).Substring(0, 2)) has $([int]$free) GB free"
        New-Item -ItemType Directory -Force $cache | Out-Null
        $p = Start-Process python -ArgumentList 'n2n_smoke.py', '--prepare', '--root', "$root/synth32", '--cache', $cache, '--train-from-list', 'arms\r2-train.txt',
            '--val-from-list', 'arms\r2-val.txt', '--cells-per-session', '40', '--val-cells-per-session', '40' `
            -WorkingDirectory $run -NoNewWindow -PassThru -Wait -RedirectStandardOutput "$(& $MachinePaths experiments)/night-synth32-prepare.log" -RedirectStandardError "$(& $MachinePaths experiments)/night-synth32-prepare.err"
        if ($p.ExitCode -ne 0 -or -not (Test-Path "$cache/meta.json")) { throw "prepare exited $($p.ExitCode); see night-synth32-prepare.err" }
    }
    $meta = Get-Content "$cache/meta.json" -Raw | ConvertFrom-Json
    if ($meta.draws -ne 4 -or -not $meta.injected) { throw "the synth32 cache holds $($meta.draws) draws, injected=$($meta.injected); expected 4 injected" }
    if ($meta.PSObject.Properties.Name -contains 'stretch_black_point_sigma') { throw "the synth32 cache's meta.json carries stretch_black_point_sigma '$($meta.stretch_black_point_sigma)': the control must carry none" }
    if ((Test-Path "$(& $MachinePaths experiments)/night-synth32-prepare.log") -and -not (Select-String -Path "$(& $MachinePaths experiments)/night-synth32-prepare.log" -SimpleMatch "each channel's minimum" -Quiet)) {
        throw "the prepare did not print that it stretched from each channel's minimum; see night-synth32-prepare.log"
    }
    Say "prepared: $($meta.cells) cells, $($meta.train_cells) train, $($meta.val_cells) val, black point at each channel's minimum (no key in meta.json)"
    if (Test-Path $stop) { return }
    Send $cache 'r2-synth32/cache'
    if (Test-Path $stop) { return }
    if (-not (Test-Path "$(& $MachinePaths experiments)/r4haz-batch/started.txt")) {
        Say 'launch r4haz'
        $l = Start-Process pwsh -ArgumentList '-NoProfile', '-File', "$(& $MachinePaths experiments)/r4haz-launch.ps1" `
            -NoNewWindow -PassThru -Wait -RedirectStandardOutput "$(& $MachinePaths experiments)/night-synth32-launch.out" -RedirectStandardError "$(& $MachinePaths experiments)/night-synth32-launch.err"
        Say "launch r4haz exit $($l.ExitCode)"
        if ($l.ExitCode -ne 0) { throw "the launch exited $($l.ExitCode); see night-synth32-launch.err" }
    }
    Say "all done; $((& $MachinePaths rounds).Substring(0, 2)) has $([int]((Get-PSDrive ((& $MachinePaths rounds).Substring(0, 1))).Free / 1GB)) GB free"
    'done' | Out-File "$(& $MachinePaths experiments)/night-synth32-train.done"
}
catch {
    Say "FAILED: $_"
    'failed' | Out-File "$(& $MachinePaths experiments)/night-synth32-train.failed"
    throw
}
