# R14's data chain (the registration: #2698; docs/plans/star-remover-training.md, "R14"). R13's chain (../r13/chain.ps1)
# with what the investigators of 2026-12-09 found the data lacks, after the owner's "Data + loss now, context next" and
# "lets do R14 as already planned and repair the plates for R15" (2026-12-10):
#   R13's: the well-covered stretch with the black point at the 1e-5 quantile (#2309), the burnt cores (#2642), the kept
#        nuclei with their cells and the kept cores (#1658), reflection nebulae with a giant at each centre (M45);
#   new (#2697, #2699): galaxies with structure kept whole in the truth (--synthetic-galaxies 0.1); spikes on the saturated
#        stars and giants of sessions whose own stars show them (--star-spikes, no angle set by hand); the giant's halo
#        bluer outward and a pedestal (--giant-chromatic, --giant-pedestal); the nebula lit 0.5 to 2 of its scales off its
#        star in a wider range of colour (--reflection-offset 0.5,2, --reflection-wide-colour); and a few giants on plain
#        ground (--giant-stars 0.03 --giant-on-plain), so a whole halo is seen taken with nothing round it to keep.
# The teacher's cache is R11's (<rounds>/r2-teach1r11), masked in the loss by run.ps1, so only the synthetic
# side is exported. Steps, each skipped when its done-file exists, every export through the frozen binary at
# <rounds>/r14/bin (main plus #2699 and #2700, bin/HEAD.txt):
#   1. synth32's 138 sessions by ./export-synth.ps1 (R11's copy) plus the options above;
#   2. R8's nine by R8's export line plus the same;
#   3. one synthetic root, as R10 to R12;
#   4. the synthetic cache by R9c's prepare line with the nucleus cells its root holds (75), then meta.json given the
#      well-covered stretch and the quantile, after checking every export row says so.
# Nothing trains or uploads here. Stop between steps with <experiments>/r14/chain.stop.
$MachinePaths = "$PSScriptRoot/../../../denoise/machine-paths.ps1"
$MachinePaths = "$PSScriptRoot/../../../denoise/machine-paths.ps1"
$ErrorActionPreference = 'Stop'
$bin = "$(& $MachinePaths rounds)/r14/bin/tianwen.exe"
$n = "$(& $MachinePaths experiments)/r10/nuclei"
$w = "$(& $MachinePaths rounds)/r14-data"
$log = "$(& $MachinePaths experiments)/r14/chain.log"
$stop = "$(& $MachinePaths experiments)/r14/chain.stop"
$synthCache = "$(& $MachinePaths scratch)/r2-synth32r14"
$r8 = "$(& $MachinePaths scratch)/r8"
$quantile = '1e-5'
$stretch = @('--stretch-well-covered', '--black-point-quantile', $quantile)
$aureole = '1.0,1.8,0.001,0.02'
$offset = '0.5,2'
$giants = @('--giant-stars', '0.03', '--giant-on-plain', '--giant-chromatic', '--giant-pedestal', '--star-spikes',
    '--reflection-nebulae', '0.1', '--reflection-wide-colour', '--kept-cores', '--synthetic-galaxies', '0.1')
$synthStore = $giants + @('--burnt-cores', '0.35', '--keep-nuclei', "$n/store-nuclei.tsv", '--extra-cells', "$n/store-cells.tsv") + $stretch
$synthR8 = $giants + @('--giant-aureole', $aureole, '--reflection-offset', $offset, '--burnt-cores', '0.35', '--keep-nuclei', "$n/r8-nuclei.tsv", '--extra-cells', "$n/r8-cells.tsv") + $stretch
function Say([string]$what) { "$(Get-Date -Format o) $what" | Out-File $log -Append -Encoding utf8 }
function Step([string]$name) { if (Test-Path $stop) { Say "stopped before $name"; exit 0 }; Say "step $name" }
function Free([string]$drive, [int]$need, [string]$what) {
    $free = (Get-PSDrive $drive).Free / 1GB
    if ($free -lt $need) { throw "$($drive): has $([int]$free) GB free; $what wants $need" }
}
function Run([string]$name, [string[]]$a, [int]$hours) {
    "$bin $($a -join ' ')" | Out-File "$w/$name.command.txt" -Encoding utf8
    $p = Start-Process $bin -ArgumentList ($a | ForEach-Object { if ($_ -match '[ |+]') { "`"$_`"" } else { $_ } }) -NoNewWindow -PassThru `
        -RedirectStandardOutput "$w/$name.log" -RedirectStandardError "$w/$name.err.log"
    $null = $p.Handle
    if (-not $p.WaitForExit($hours * 3600 * 1000)) { $p.Kill(); throw "$name ran over $hours hours" }
    if ($p.ExitCode -ne 0) { throw "$name exited $($p.ExitCode) ($w/$name.err.log)" }
}
function CellsIn([string]$trainer, [string]$cellRoot, [string]$out, [int]$expect, [switch]$MonoAsRgb) {
    $a = @("$(& $MachinePaths experiments)/r10/cells_in_root.py", '--trainer', $trainer, '--root', $cellRoot, '--list', "$w/nucleus-cells.tsv", '--out', $out, '--expect', $expect)
    if ($MonoAsRgb) { $a += '--mono-as-rgb' }
    $p = Start-Process python -ArgumentList $a -NoNewWindow -PassThru -Wait -RedirectStandardOutput "$out.log" -RedirectStandardError "$out.err.log"
    if ($p.ExitCode -ne 0) { throw "cells_in_root.py exited $($p.ExitCode) for $cellRoot (see $out.err.log)" }
    Say (Get-Content "$out.log" -TotalCount 1)
}
# `dataset degrade` exits 0 when a session fails (its summary says "failed N"), and the loss only shows at the prepare, as
# "train sessions not present in this root" (R14, 2026-12-10: HD 70414 threw in the spike measure and 15 hours went by).
# So every export's summary lines are read before the next step.
function NoFailedSessions([string[]]$logs) {
    $bad = @(Get-Content $logs | Where-Object { $_ -match '^\[degrade\] \d+ sessions' -and $_ -notmatch 'failed 0;' })
    if ($bad.Count -gt 0) { throw "a session failed in the export: $($bad -join ' | ')" }
    Say "every export summary in $($logs.Count) log(s) says failed 0"
}
function SetStretch([string]$root, [string]$cache) {
    $check = & python -I -c @"
import json, sys
rows = 0
for line in open(sys.argv[1] + '/degradations.jsonl', encoding='utf-8'):
    if not line.strip(): continue
    r = json.loads(line); rows += 1
    if r.get('StretchBlackPointQuantile') != float(sys.argv[2]) or r.get('StretchWellCovered') is not True or r.get('StretchBlackPointSigma') is not None:
        print('BAD', r.get('Tile'), r.get('StretchBlackPointQuantile'), r.get('StretchWellCovered'), r.get('StretchBlackPointSigma')); sys.exit(1)
print('rows', rows)
"@ $root $quantile
    if ($LASTEXITCODE -ne 0) { throw "$root holds a row not stretched at the $quantile quantile over the well-covered area: $check" }
    Say "$root`: $check, every one at the $quantile quantile over the well-covered area"
    $m = Get-Content "$cache/meta.json" -Raw | ConvertFrom-Json -AsHashtable
    if ($null -ne $m['stretch_black_point_sigma']) { throw "$cache/meta.json carries a depth, $($m['stretch_black_point_sigma'])" }
    $m['stretch_well_covered'] = $true
    $m['stretch_black_point_quantile'] = [double]$quantile
    [System.IO.File]::WriteAllText("$cache/meta.json", ($m | ConvertTo-Json -Depth 20))
}
New-Item -ItemType Directory -Force $w | Out-Null
try {
    Say "R14 with $bin at $(Get-Content (Join-Path (Split-Path $bin) 'HEAD.txt'))"
    if (-not (Test-Path "$w/synth/export.done")) {
        Step 'export 138'
        Free ((& $MachinePaths rounds).Substring(0, 1)) 70 'the export (about 38 GB)'
        $p = Start-Process pwsh -ArgumentList (@('-NoProfile', '-File', "$(& $MachinePaths experiments)/r14/export-synth.ps1", '-Root', "$w/synth", '-Name', 'synth',
            '-Bin', $bin, '-BetaDraw', '0.3,1.3,6,3', '-FaintStars', '3,1', '-Sessions', "$(& $MachinePaths experiments)/r10/synth-sessions.txt", '-GiantAureole', $aureole,
            '-ReflectionOffset', $offset,
            "-Extra:$((@('--saturated-own-share', '--saturated-measured', '--halo-over-plate', '--noise-as-recorded') + $synthStore) -join ',')")) -NoNewWindow -PassThru -Wait
        if (-not (Test-Path "$w/synth/export.done")) { throw "the 138's export did not finish (exit $($p.ExitCode)); see $w/synth/export-chain.log" }
        NoFailedSessions @(Get-ChildItem "$w/synth/export-synth-*.log" -Exclude '*.err.log' | ForEach-Object FullName)
    }
    if (-not (Test-Path "$w/export9.done")) {
        Step 'export 9'
        $sessions = @(Get-Content "$r8/r8-new-sessions.txt" | Where-Object { $_ })
        if ($sessions.Count -ne 9) { throw "R8's new-session list holds $($sessions.Count), nine expected" }
        $a = @('dataset', 'degrade', '--bake', "$r8/bake", '--plates', "$r8/starless", '--mode', 'stars', '--shape', 'warped', '--warp-sigma', '0.5',
            '--warp-sigma-drizzle', '0', '--cells', '40', '--draws', '4', '--seed', '1', '--background', 'synthetic', '--steer', '0.5,2,0.8,1',
            '--nebula-knots', '--bright-knots-wide', '--stretch-from', 'master', '--star-beta-draw', '0.3,1.3,6,3', '--faint-stars', '3,1',
            '--saturated-own-share', '--saturated-measured', '--halo-over-plate', '--noise-as-recorded') + $synthR8 + @('--out', "$w/nine")
        foreach ($s in $sessions) { $a += '--session'; $a += $s }
        Run 'export9' $a 6
        NoFailedSessions @("$w/export9.log")
        'done' | Out-File "$w/export9.done"
    }
    $root = "$w/root"
    if (-not (Test-Path "$w/root.done")) {
        Step 'root'
        New-Item -ItemType Directory -Force "$root/tiles" | Out-Null
        foreach ($src in @("$w/synth/synth/tiles", "$w/nine/tiles")) {
            foreach ($d in Get-ChildItem -Directory $src) {
                $j = Join-Path "$root/tiles" $d.Name
                if (-not (Test-Path $j)) { New-Item -ItemType Junction -Path $j -Target $d.FullName | Out-Null }
            }
        }
        foreach ($f in 'tiles-manifest.jsonl', 'injections.jsonl', 'degradations.jsonl') {
            $out = [System.IO.File]::Create("$root/$f")
            try {
                foreach ($part in @("$w/synth/synth/$f", "$w/nine/$f")) {
                    $in = [System.IO.File]::OpenRead($part)
                    try {
                        $in.CopyTo($out, 8MB)
                        if ($in.Length -gt 0) { $in.Seek(-1, [System.IO.SeekOrigin]::End) | Out-Null; if ($in.ReadByte() -ne 10) { $out.WriteByte(10) } }
                    } finally { $in.Dispose() }
                }
            } finally { $out.Dispose() }
        }
        Get-Content "$n/store-cells.tsv", "$n/r8-cells.tsv" | Set-Content "$w/nucleus-cells.tsv" -Encoding utf8NoBOM
        'done' | Out-File "$w/root.done"
    }
    if (-not (Test-Path "$w/cache-synth.done")) {
        Step 'cache synth'
        Free ((& $MachinePaths scratch).Substring(0, 1)) 40 'the synthetic cache (about 31 GB)'
        CellsIn "$(& $MachinePaths experiments)/r7-run/n2n_smoke.py" $root "$w/nucleus-cells-synth.tsv" 75 -MonoAsRgb
        $p = Start-Process python -ArgumentList 'n2n_smoke.py', '--prepare', '--mono-as-rgb', '--root', $root, '--cache', $synthCache,
            '--train-from-list', "$r8/r8-train.txt", '--val-from-list', 'arms/r2-val.txt', '--cells-per-session', '40', '--val-cells-per-session', '40',
            '--exclude-cells', "$w/nucleus-cells-synth.tsv", '--extra-cells', "$w/nucleus-cells-synth.tsv" `
            -WorkingDirectory "$(& $MachinePaths experiments)/r7-run" -NoNewWindow -PassThru -Wait -RedirectStandardOutput "$w/prepare-synth.log" -RedirectStandardError "$w/prepare-synth.err.log"
        if ($p.ExitCode -ne 0) { throw "the synthetic prepare exited $($p.ExitCode)" }
        SetStretch $root $synthCache
        'done' | Out-File "$w/cache-synth.done"
    }
    Say "done: $synthCache prepared"
}
catch {
    Say "FAILED: $_"
    throw
}
