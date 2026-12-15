# Pilot's review of #2677/#2678 (2026-12-07): do the two exporter changes move R10's data? Runs on the CPU beside R10's own
# export, writes only under <rounds>/r10-review.
#   1. synthetic: proof5's line (all five switches at full share, three of R8's sessions) through the reviewed binary, to be
#      compared with <rounds>/r10-proof5/export (made by R10's frozen binary, the same bytes);
#   2. real pairs: the teacher's line with R10's arm options, --listed-only on the four teacher sessions that hold a nucleus,
#      through R10's frozen binary and the reviewed one.
$MachinePaths = "$PSScriptRoot/../../../denoise/machine-paths.ps1"
$ErrorActionPreference = 'Stop'
$w = "$(& $MachinePaths rounds)/r10-review"
$log = "$w/compare.log"
$new = "$w/bin/tianwen.exe"
$old = "$(& $MachinePaths rounds)/r10/bin/tianwen.exe"
$n = "$(& $MachinePaths experiments)/r10/nuclei"
$r8 = "$(& $MachinePaths scratch)/r8"
function Say([string]$what) { "$(Get-Date -Format o) $what" | Out-File $log -Append -Encoding utf8 }
function Run([string]$bin, [string]$name, [string[]]$a) {
    Say "start $name"
    $p = Start-Process $bin -ArgumentList ($a | ForEach-Object { if ($_ -match '[ |+]') { "`"$_`"" } else { $_ } }) -NoNewWindow -PassThru `
        -RedirectStandardOutput "$w/$name.log" -RedirectStandardError "$w/$name.err.log"
    $null = $p.Handle
    if (-not $p.WaitForExit(3 * 3600 * 1000)) { $p.Kill(); throw "$name ran over three hours" }
    if ($p.ExitCode -ne 0) { throw "$name exited $($p.ExitCode)" }
    Say "done $name"
}
try {
    $synth = @('dataset', 'degrade', '--bake', "$r8/bake", '--plates', "$r8/starless",
        '--mode', 'stars', '--shape', 'warped', '--warp-sigma', '0.5', '--warp-sigma-drizzle', '0', '--cells', '40', '--draws', '4', '--seed', '1',
        '--background', 'synthetic', '--steer', '0.5,2,0.8,1', '--nebula-knots', '--bright-knots-wide', '--stretch-from', 'master',
        '--star-beta-draw', '0.3,1.3,6,3', '--faint-stars', '3,1', '--saturated-own-share', '--saturated-measured', '--halo-over-plate', '--noise-as-recorded',
        '--giant-stars', '1', '--burnt-cores', '1', '--stretch-well-covered', '--black-point-sigma', '40', '--keep-nuclei', "$n/r8-nuclei.tsv", '--extra-cells', "$n/r8-cells.tsv",
        '--out', "$w/synth-new",
        '--session', '2025-03-07|QHY294PROC|M83|IDAS D3 LPS',
        '--session', '2026-05-11|ZWO ASI533MC Pro|eta Car Neb|Optolong L-Quad Enhance',
        '--session', '2026-05-14|ZWO ASI533MC Pro|Eagle + Omega Nebula|Optolong L-Quad Enhance')
    if (-not (Test-Path "$w/synth-new/tiles-manifest.jsonl")) { Run $new 'synth-new' $synth }
    $sessions = @('QHYCCD-QHY294C/IDAS-LPS-D3/10P-Tempel/2026-08-16|QHY294PROC|10P/Tempel 2|IDAS LPS-D3',
        'ZWO-ASI533MC-Pro/IDAS-LPS-D3/Centaurus-A/2023-04-02|ZWO ASI533MC Pro|Cen A 120s 135mm ASI533mc|IDAS LPS D3',
        'ZWO-ASI533MC-Pro/IDAS-LPS-D3/Omega-Cen-Cluster/2024-02-16|ZWO ASI533MC Pro|Omega Cen 120s|IDAS LPS D3',
        'ZWO-ASI533MC-Pro/IDAS-LPS-D3/Southern-Pinwheel-Galaxy/2023-05-15|ZWO ASI533MC Pro|M83 OSC 135mm ASI533mc|IDAS LPS D3')
    foreach ($v in @(@{ Name = 'teach-old'; Bin = $old }, @{ Name = 'teach-new'; Bin = $new })) {
        if (Test-Path "$w/$($v.Name)/tiles-manifest.jsonl") { continue }
        $a = @('dataset', 'degrade', '--bake', "$(& $MachinePaths datasets)/2026-10-12-full", '--plates', "$(& $MachinePaths fast_scratch)/h4/teacher-med", '--mode', 'stars',
            '--background', 'real', '--cells', '40', '--draws', '1', '--seed', '1', '--keep-nuclei', "$n/store-nuclei.tsv", '--extra-cells', "$n/store-cells.tsv",
            '--stretch-well-covered', '--black-point-sigma', '40', '--listed-only', '--out', "$w/$($v.Name)")
        foreach ($s in $sessions) { $a += '--session'; $a += $s }
        Run $v.Bin $v.Name $a
    }
    Say 'all done'
}
catch { Say "FAILED: $_"; throw }
