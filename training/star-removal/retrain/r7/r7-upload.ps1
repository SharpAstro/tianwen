# R7's main cache r2-synth32m (about 29 GB: R6's cache plus 480 mono cells) up to the blob folder r2-synth32m/cache for the
# two Batch jobs, by the uploader on main (training/azure/upload-cache.ps1, which continues where a stopped pass left off),
# capped by <experiments>/upload-cap-mbps.txt (the owner's live cap; read at each pass, followed within 5 s by a running one).
# Up to twelve passes. An upload is no training run and no score (the owner's go for R7: <experiments>/r7/owner-go.txt).
# Stop with <experiments>/r7/upload.stop (checked between passes). Log <experiments>/r7/upload.log.
$MachinePaths = "$env:TIANWEN_REPO/training/denoise/machine-paths.ps1"
$ErrorActionPreference = 'Stop'
$log = "$(& $MachinePaths experiments)/r7/upload.log"
function Say([string]$m) { "$(Get-Date -Format o) $m" | Add-Content $log }
$azure = "$env:TIANWEN_REPO/training/azure"
$source = "$(& $MachinePaths rounds)/r2-synth32m"
$blob = 'r2-synth32m/cache'
$tag = 'upload-r2-synth32m-cache'
$capFile = "$(& $MachinePaths experiments)/upload-cap-mbps.txt"
try {
    if (-not (Test-Path "$source/meta.json")) { throw "no cache at $source" }
    foreach ($pass in 1..12) {
        if (Test-Path "$(& $MachinePaths experiments)/$tag.done") { Say "upload $blob done"; return }
        if (Test-Path "$(& $MachinePaths experiments)/r7/upload.stop") { Say 'stopped by the stop file'; return }
        $cap = 8
        if (Test-Path $capFile) { $c = 0; if ([int]::TryParse((Get-Content $capFile -Raw).Trim(), [ref]$c) -and $c -ge 1) { $cap = $c } }
        Say "upload $blob, pass $pass, capped at $cap Mb/s"
        $p = Start-Process pwsh -ArgumentList '-NoProfile', '-File', "$azure/upload-cache.ps1", '-Source', $source, '-Blob', $blob, '-CapMbps', "$cap" `
            -NoNewWindow -PassThru -RedirectStandardOutput "$(& $MachinePaths experiments)/$tag.out" -RedirectStandardError "$(& $MachinePaths experiments)/$tag.err"
        $null = $p.Handle
        $p.WaitForExit()
        Say "pass $pass exited $($p.ExitCode)"
        Start-Sleep -Seconds 20
    }
    if (Test-Path "$(& $MachinePaths experiments)/$tag.done") { Say "upload $blob done" } else { Say "FAILED: $blob did not finish in twelve passes" }
}
catch {
    Say "FAILED: $_"
    throw
}
