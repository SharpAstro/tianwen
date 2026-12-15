# R11's composed export, proved before any registration: arm A's switches with the giants and burnt cores at full share
# (--giant-stars 1 with R11's aureole 1.0,1.8,0.001,0.02 and --giant-on-nebula, --burnt-cores 1, --keep-nuclei R8's list
# with its cells, the well-covered stretch, the black point at the 1e-5 quantile), on R10's three proof sessions of R8:
# M83 of 2025-03-07 (NGC 5236's nucleus) and the eta Carinae and Eagle nights. CPU only, nothing trained. The build is the
# frozen copy of the star-remover-r11 branch (<rounds>/r11/bin, HEAD.txt). Stop with proof.stop.
$MachinePaths = "$PSScriptRoot/../../../denoise/machine-paths.ps1"
$ErrorActionPreference = 'Stop'
$w = "$(& $MachinePaths rounds)/r11-proof"
$log = "$(& $MachinePaths experiments)/r11/proof.log"
$repoRoot = if ($env:TIANWEN_REPO) { $env:TIANWEN_REPO } else { (Resolve-Path (Join-Path $PSScriptRoot '../../../..')).Path }
$nuclei = Join-Path $repoRoot 'training/star-removal/retrain/nuclei'
if (-not (Test-Path -LiteralPath $nuclei)) { throw "nuclei folder not found: $nuclei (set TIANWEN_REPO to the tianwen folder)" }
$r8 = "$(& $MachinePaths scratch)/r8"
$bin = "$(& $MachinePaths rounds)/r11/bin/tianwen.exe"
function Say([string]$what) { "$(Get-Date -Format o) $what" | Out-File $log -Append -Encoding utf8 }
try {
    if (Test-Path "$(& $MachinePaths experiments)/r11/proof.stop") { Say 'stopped'; exit 0 }
    New-Item -ItemType Directory -Force $w | Out-Null
    $a = @('dataset', 'degrade', '--bake', "$r8/bake", '--plates', "$r8/starless",
        '--mode', 'stars', '--shape', 'warped', '--warp-sigma', '0.5', '--warp-sigma-drizzle', '0', '--cells', '40', '--draws', '4', '--seed', '1',
        '--background', 'synthetic', '--steer', '0.5,2,0.8,1', '--nebula-knots', '--bright-knots-wide', '--stretch-from', 'master',
        '--star-beta-draw', '0.3,1.3,6,3', '--faint-stars', '3,1', '--saturated-own-share', '--saturated-measured', '--halo-over-plate', '--noise-as-recorded',
        '--giant-stars', '1', '--giant-aureole', '1.0,1.8,0.001,0.02', '--giant-on-nebula', '--burnt-cores', '1',
        '--stretch-well-covered', '--black-point-quantile', '1e-5', '--keep-nuclei', "$nuclei/r8-nuclei.tsv", '--extra-cells', "$nuclei/r8-cells.tsv",
        '--out', "$w/export",
        '--session', '2025-03-07|QHY294PROC|M83|IDAS D3 LPS',
        '--session', '2026-05-11|ZWO ASI533MC Pro|eta Car Neb|Optolong L-Quad Enhance',
        '--session', '2026-05-14|ZWO ASI533MC Pro|Eagle + Omega Nebula|Optolong L-Quad Enhance')
    "$bin $($a -join ' ')" | Out-File "$w/command.txt" -Encoding utf8
    Say "start export with $(Get-Content "$(& $MachinePaths rounds)/r11/bin/HEAD.txt")"
    $p = Start-Process $bin -ArgumentList ($a | ForEach-Object { if ($_ -match '[ |+]') { "`"$_`"" } else { $_ } }) -NoNewWindow -PassThru `
        -RedirectStandardOutput "$w/export.log" -RedirectStandardError "$w/export.err.log"
    $null = $p.Handle
    if (-not $p.WaitForExit(4 * 3600 * 1000)) { $p.Kill(); throw 'the export ran over four hours' }
    if ($p.ExitCode -ne 0) { throw "the export exited $($p.ExitCode) ($w/export.err.log)" }
    Say 'done'
}
catch { Say "FAILED: $_"; throw }
