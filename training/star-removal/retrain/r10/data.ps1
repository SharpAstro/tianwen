# R10's data, the arm first and then the control (#2674): chain.ps1 for each, one after the other so the two exports never
# share the CPU. The control starts only when the arm's chain ended well.
$MachinePaths = "$PSScriptRoot/../../../denoise/machine-paths.ps1"
$ErrorActionPreference = 'Stop'
foreach ($v in 'arm', 'ctl') {
    $p = Start-Process pwsh -ArgumentList '-NoProfile', '-File', "$(& $MachinePaths experiments)/r10/chain.ps1", '-Variant', $v -NoNewWindow -PassThru -Wait
    if ($p.ExitCode -ne 0 -or -not (Test-Path "$(& $MachinePaths rounds)/r10-$v/cache-teach.done")) {
        "$(Get-Date -Format o) the $v chain ended without its caches (exit $($p.ExitCode)); see chain-$v.log" | Out-File "$(& $MachinePaths experiments)/r10/data.log" -Append -Encoding utf8
        exit 1
    }
    "$(Get-Date -Format o) the $v chain is done" | Out-File "$(& $MachinePaths experiments)/r10/data.log" -Append -Encoding utf8
}
