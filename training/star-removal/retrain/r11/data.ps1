# R11's data, arm a first (the teacher's cache with it) and then arm b: chain.ps1 for each, one after the other so the two
# exports never share the CPU. Arm b starts only when arm a's chain ended well.
$MachinePaths = "$PSScriptRoot/../../../denoise/machine-paths.ps1"
$ErrorActionPreference = 'Stop'
foreach ($arm in 'a', 'b') {
    $p = Start-Process pwsh -ArgumentList '-NoProfile', '-File', "$(& $MachinePaths experiments)/r11/chain.ps1", '-Arm', $arm -NoNewWindow -PassThru -Wait
    if ($p.ExitCode -ne 0 -or -not (Test-Path "$(& $MachinePaths rounds)/r11-$arm/cache-synth.done")) {
        "$(Get-Date -Format o) arm $arm's chain ended without its caches (exit $($p.ExitCode)); see chain-$arm.log" | Out-File "$(& $MachinePaths experiments)/r11/data.log" -Append -Encoding utf8
        exit 1
    }
    "$(Get-Date -Format o) arm $arm's chain is done" | Out-File "$(& $MachinePaths experiments)/r11/data.log" -Append -Encoding utf8
}
