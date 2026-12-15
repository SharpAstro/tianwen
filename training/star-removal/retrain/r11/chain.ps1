# R11's data chain (the registration: its issue; docs/plans/star-remover-training.md's R11 entry with the code's PR). R10's
# chain (../r10/chain.ps1) with R10's read applied (#2674, 2026-12-08), the last round of the owner's goal of the same day:
#   both arms: the well-covered stretch (the owner's rule of 2026-12-07) with the black point at the 1e-5 QUANTILE of each
#        channel's pixels (#2309), not R10's 40 sky sigma, which took the Tarantula's peaks as R4i's did; the burnt cores
#        (#2642, held every line in R10) and the kept nuclei with their cells (#1658), as R10;
#   a:   also the giants (#2292) with R11's far wing (--giant-aureole 1.0,1.8,0.001,0.02: a halo, where R10's was the
#        Pleiades' nebula) and placed on the brightest background of their tries (--giant-on-nebula);
#   b:   no giants. Arm b's teacher cache is arm a's (real pairs draw no giant), so b exports the synthetic side only.
# Steps, each skipped when its done-file exists (resumable), every export through the frozen binary at
# <rounds>/r11/bin (the star-remover-r11 branch at bin/HEAD.txt):
#   1. synth32's 138 sessions by ./export-synth.ps1 (../r10's with -GiantAureole, whose value -Extra would split on its
#      commas; synth32's recipe: -BetaDraw 0.3,1.3,6,3 -FaintStars 3,1 and four extras) plus the arm's options, the store's
#      nucleus list and cells (<experiments>/r10/nuclei);
#   2. R8's nine by R8's export line plus the same, R8's nucleus list;
#   3. one synthetic root (session folders by junction, the three manifests concatenated), as R10;
#   4. (arm a only) the teacher's 113 sessions by r5-export.ps1's line plus the real-pairs options;
#   5. the caches by R9c's prepare lines, each with --exclude-cells/--extra-cells over the nucleus cells its own root holds
#      (75 synthetic, 26 teacher, as R10), then meta.json given "stretch_well_covered": true and
#      "stretch_black_point_quantile": 1e-5, which the frozen prepares predate, after checking every export row says so.
# Nothing trains or uploads here. Stop between steps with <experiments>/r11/chain-<arm>.stop.
#   Start-Process pwsh -ArgumentList '-NoProfile','-File','<experiments>/r11/chain.ps1','-Arm','a' -NoNewWindow
param([Parameter(Mandatory)][ValidateSet('a', 'b')][string]$Arm)
$ErrorActionPreference = 'Stop'
$MachinePaths = "$PSScriptRoot/../../../denoise/machine-paths.ps1"
$bin = "$(& $MachinePaths rounds)/r11/bin/tianwen.exe"
$n = "$(& $MachinePaths experiments)/r10/nuclei"
$w = "$(& $MachinePaths rounds)/r11-$Arm"
$log = "$(& $MachinePaths experiments)/r11/chain-$Arm.log"
$stop = "$(& $MachinePaths experiments)/r11/chain-$Arm.stop"
$synthCache = "$(& $MachinePaths scratch)/r2-synth32r11$Arm"
$teachCache = "$(& $MachinePaths rounds)/r2-teach1r11"
$r8 = "$(& $MachinePaths scratch)/r8"
$quantile = '1e-5'
$stretch = @('--stretch-well-covered', '--black-point-quantile', $quantile)
$aureole = '1.0,1.8,0.001,0.02'
$giants = if ($Arm -eq 'a') { @('--giant-stars', '0.1', '--giant-on-nebula') } else { @() }
# The 138 go through ./export-synth.ps1, whose -Extra splits on commas, so --giant-aureole goes as -GiantAureole there and
# as an option of its own on R8's nine, which call the binary directly.
$synthStore = $giants + @('--burnt-cores', '0.35', '--keep-nuclei', "$n/store-nuclei.tsv", '--extra-cells', "$n/store-cells.tsv") + $stretch
$synthR8 = $giants + $(if ($Arm -eq 'a') { @('--giant-aureole', $aureole) } else { @() }) +
    @('--burnt-cores', '0.35', '--keep-nuclei', "$n/r8-nuclei.tsv", '--extra-cells', "$n/r8-cells.tsv") + $stretch
$teach = @('--keep-nuclei', "$n/store-nuclei.tsv", '--extra-cells', "$n/store-cells.tsv") + $stretch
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
# The listed nucleus cells this prepare's root holds (../r10/cells_in_root.py, its count pinned), as R10.
function CellsIn([string]$trainer, [string]$cellRoot, [string]$out, [int]$expect, [switch]$MonoAsRgb) {
    $a = @("$(& $MachinePaths experiments)/r10/cells_in_root.py", '--trainer', $trainer, '--root', $cellRoot, '--list', "$w/nucleus-cells.tsv", '--out', $out, '--expect', $expect)
    if ($MonoAsRgb) { $a += '--mono-as-rgb' }
    $p = Start-Process python -ArgumentList $a -NoNewWindow -PassThru -Wait -RedirectStandardOutput "$out.log" -RedirectStandardError "$out.err.log"
    if ($p.ExitCode -ne 0) { throw "cells_in_root.py exited $($p.ExitCode) for $cellRoot (see $out.err.log)" }
    Say (Get-Content "$out.log" -TotalCount 1)
}
# Every export row of $root says the quantile and the well-covered stretch, and none a depth; then the cache's meta says the
# same, which the frozen prepares do not write and n2n_export.py reads into the contract.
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
    Say "R11 arm $Arm with $bin at $(Get-Content (Join-Path (Split-Path $bin) 'HEAD.txt'))"
    # 1. the 138
    if (-not (Test-Path "$w/synth/export.done")) {
        Step 'export 138'
        Free ((& $MachinePaths rounds).Substring(0, 1)) 100 "the export (about 17 GB) with $((& $MachinePaths rounds).Substring(0, 2)) kept over its slow point"
        $p = Start-Process pwsh -ArgumentList (@('-NoProfile', '-File', "$(& $MachinePaths experiments)/r11/export-synth.ps1", '-Root', "$w/synth", '-Name', 'synth',
            '-Bin', $bin, '-BetaDraw', '0.3,1.3,6,3', '-FaintStars', '3,1', '-Sessions', "$(& $MachinePaths experiments)/r10/synth-sessions.txt") +
            $(if ($Arm -eq 'a') { @('-GiantAureole', $aureole) } else { @() }) +
            @("-Extra:$((@('--saturated-own-share', '--saturated-measured', '--halo-over-plate', '--noise-as-recorded') + $synthStore) -join ',')")) -NoNewWindow -PassThru -Wait
        if (-not (Test-Path "$w/synth/export.done")) { throw "the 138's export did not finish (exit $($p.ExitCode)); see $w/synth/export-chain.log" }
    }
    # 2. R8's nine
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
        'done' | Out-File "$w/export9.done"
    }
    # 3. one synthetic root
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
    # 4. the teacher's 113 (real pairs), arm a only: arm b trains on the same teacher cache
    if ($Arm -eq 'a' -and -not (Test-Path "$w/teach.done")) {
        Step 'export teacher'
        Free ((& $MachinePaths rounds).Substring(0, 1)) 90 "the teacher's export"
        $sessions = @(Get-Content "$(& $MachinePaths experiments)/h4/sessions.txt" | Where-Object { $_.Trim() -ne '' })
        $a = @('dataset', 'degrade', '--bake', "$(& $MachinePaths datasets)/2026-10-12-full", '--plates', "$(& $MachinePaths fast_scratch)/h4/teacher-med", '--mode', 'stars',
            '--background', 'real', '--cells', '40', '--draws', '1', '--seed', '1') + $teach + @('--out', "$w/teach")
        foreach ($s in $sessions) { $a += '--session'; $a += $s }
        Run 'export-teach' $a 24
        'done' | Out-File "$w/teach.done"
    }
    # 5. the caches
    if (-not (Test-Path "$w/cache-synth.done")) {
        Step 'cache synth'
        Free ((& $MachinePaths scratch).Substring(0, 1)) 60 'the synthetic cache (about 31 GB)'
        CellsIn "$(& $MachinePaths experiments)/r7-run/n2n_smoke.py" $root "$w/nucleus-cells-synth.tsv" 75 -MonoAsRgb
        $p = Start-Process python -ArgumentList 'n2n_smoke.py', '--prepare', '--mono-as-rgb', '--root', $root, '--cache', $synthCache,
            '--train-from-list', "$r8/r8-train.txt", '--val-from-list', 'arms/r2-val.txt', '--cells-per-session', '40', '--val-cells-per-session', '40',
            '--exclude-cells', "$w/nucleus-cells-synth.tsv", '--extra-cells', "$w/nucleus-cells-synth.tsv" `
            -WorkingDirectory "$(& $MachinePaths experiments)/r7-run" -NoNewWindow -PassThru -Wait -RedirectStandardOutput "$w/prepare-synth.log" -RedirectStandardError "$w/prepare-synth.err.log"
        if ($p.ExitCode -ne 0) { throw "the synthetic prepare exited $($p.ExitCode)" }
        SetStretch $root $synthCache
        'done' | Out-File "$w/cache-synth.done"
    }
    if ($Arm -eq 'a' -and -not (Test-Path "$w/cache-teach.done")) {
        Step 'cache teacher'
        Free ((& $MachinePaths rounds).Substring(0, 1)) 70 "the teacher's cache (about 27 GB)"
        CellsIn "$(& $MachinePaths experiments)/r4hi-run/n2n_smoke.py" "$w/teach" "$w/nucleus-cells-teach.tsv" 26
        $p = Start-Process python -ArgumentList 'n2n_smoke.py', '--prepare', '--root', "$w/teach", '--cache', $teachCache,
            '--train-from-list', "$(& $MachinePaths experiments)/h4/train.txt", '--val-from-list', "$(& $MachinePaths experiments)/h4/val.txt", '--cells-per-session', '40', '--val-cells-per-session', '40',
            '--exclude-cells', "$w/nucleus-cells-teach.tsv", '--extra-cells', "$w/nucleus-cells-teach.tsv" `
            -WorkingDirectory "$(& $MachinePaths experiments)/r4hi-run" -NoNewWindow -PassThru -Wait -RedirectStandardOutput "$w/prepare-teach.log" -RedirectStandardError "$w/prepare-teach.err.log"
        if ($p.ExitCode -ne 0) { throw "the teacher's prepare exited $($p.ExitCode)" }
        SetStretch "$w/teach" $teachCache
        'done' | Out-File "$w/cache-teach.done"
    }
    Say "done: arm $Arm's $synthCache prepared$(if ($Arm -eq 'a') { " and $teachCache" })"
}
catch {
    Say "FAILED: $_"
    throw
}
