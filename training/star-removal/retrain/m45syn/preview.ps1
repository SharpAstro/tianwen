# The M45 synthetic's preview (owner 2026-12-09): R11 arm a's giants with --reflection-nebulae 1 on two nebula nights of R8,
# 12 cells x 2 draws each, so every cell holds a nebula lit by a star and every draw its giant. CPU only, nothing trained.
$MachinePaths = if ($env:TIANWEN_REPO) { "$env:TIANWEN_REPO/training/denoise/machine-paths.ps1" } else { "$PSScriptRoot/../../../denoise/machine-paths.ps1" }
$ErrorActionPreference = 'Stop'
$w = "$(& $MachinePaths rounds)/m45syn"
$r8 = "$(& $MachinePaths scratch)/r8"
$bin = "$w/bin/tianwen.exe"
$a = @('dataset', 'degrade', '--bake', "$r8/bake", '--plates', "$r8/starless",
    '--mode', 'stars', '--shape', 'warped', '--warp-sigma', '0.5', '--warp-sigma-drizzle', '0', '--cells', '12', '--draws', '2', '--seed', '1',
    '--background', 'synthetic', '--steer', '0.5,2,0.8,1', '--nebula-knots', '--bright-knots-wide', '--stretch-from', 'master',
    '--star-beta-draw', '0.3,1.3,6,3', '--faint-stars', '3,1', '--saturated-own-share', '--saturated-measured', '--halo-over-plate', '--noise-as-recorded',
    '--giant-stars', '1', '--giant-aureole', '1.0,1.8,0.001,0.02', '--giant-on-nebula', '--reflection-nebulae', '1',
    '--stretch-well-covered', '--black-point-quantile', '1e-5',
    '--out', "$w/export",
    '--session', '2026-05-11|ZWO ASI533MC Pro|eta Car Neb|Optolong L-Quad Enhance',
    '--session', '2026-05-14|ZWO ASI533MC Pro|Eagle + Omega Nebula|Optolong L-Quad Enhance')
"$bin $($a -join ' ')" | Out-File "$w/command.txt" -Encoding utf8
$p = Start-Process $bin -ArgumentList ($a | ForEach-Object { if ($_ -match '[ |+]') { "`"$_`"" } else { $_ } }) -NoNewWindow -PassThru `
    -RedirectStandardOutput "$w/export.log" -RedirectStandardError "$w/export.err.log"
$null = $p.Handle
$p.WaitForExit()
"exit $($p.ExitCode)"
