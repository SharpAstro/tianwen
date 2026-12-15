# R10's data chain (the registration: its issue; docs/plans/star-remover-training.md's R10 entry with the code's PR). R9c's
# two caches rebuilt with the owner's fixes of 2026-12-07 ("fix the issues we know", "only feed ... well-covered ... also for
# training", "Launch both"):
#   arm: --giant-stars 0.1 (#2292), --burnt-cores 0.35 (#2642), --keep-nuclei (#1658), --stretch-well-covered and
#        --black-point-sigma 40 (the stretch from the well-covered area with a sky-noise black point; #2309's depth);
#   ctl: the same build and the same cells, only the two stretch switches: it separates the data fixes from the stretch.
# Steps, each skipped when its done-file exists (resumable), each export through the frozen binary at
# <rounds>/r10/bin (the star-remover-r10-compose branch at bin/HEAD.txt):
#   1. synth32's 138 sessions by export-synth.ps1 (synth32's recipe: -BetaDraw 0.3,1.3,6,3 -FaintStars 3,1 and four extras)
#      plus the variant's options, the store's nucleus list and cells (<experiments>/r10/nuclei);
#   2. R8's nine by R8's export line (<scratch>/r8/export.command.txt) plus the same, R8's nucleus list;
#   3. one synthetic root (session folders by junction, the three manifests concatenated), as R8's chain step 3;
#   4. the teacher's 113 sessions by r5-export.ps1's line (real pairs; the giants and burnt cores are synthetic-only) plus the
#      variant's real-pairs options;
#   5. the two caches by R9c's prepare lines (R8's chain step 5 in <experiments>/r7-run, r5-prepare.ps1 in <experiments>/r4hi-run),
#      each plus --exclude-cells/--extra-cells over the nucleus cells its own root holds (CellsIn below), then
#      meta.json given "stretch_well_covered": true, which those frozen prepares predate (the export records it in
#      degradations.jsonl; the 2026-12-07 check on the proof export: the prepare carries the black point, 40, itself).
# Nothing trains or uploads here. Stop between steps with <experiments>/r10/chain-<variant>.stop.
#   Start-Process pwsh -ArgumentList '-NoProfile','-File','<experiments>/r10/chain.ps1','-Variant','arm' -NoNewWindow
param([Parameter(Mandatory)][ValidateSet('arm', 'ctl')][string]$Variant)
$ErrorActionPreference = 'Stop'
$MachinePaths = "$PSScriptRoot/../../../denoise/machine-paths.ps1"
# The owner's choice of 2026-12-07 ("Switch to the fix"): every step not yet run takes the binary with the nucleus-disc fix
# (RealPairMask.AddNucleusDiscs), bin-fix (the denoiser branch at bin-fix/HEAD.txt). The arm's 138 were exported by the first
# binary (bin, its HEAD.txt); measured, the fixed binary writes the same synthetic data byte for byte (the composed proof
# export, 1,210 files and 484 rows) and changes only the teacher's nucleus-cell masks (13 of 26 cells, 4,358 counted pixels
# removed, none added; <rounds>/r10-review, <experiments>/r10/review_compare.py).
$bin = "$(& $MachinePaths rounds)/r10/bin-fix/tianwen.exe"
$n = "$(& $MachinePaths experiments)/r10/nuclei"
$w = "$(& $MachinePaths rounds)/r10-$Variant"
$log = "$(& $MachinePaths experiments)/r10/chain-$Variant.log"
$stop = "$(& $MachinePaths experiments)/r10/chain-$Variant.stop"
$synthCache = "$(& $MachinePaths scratch)/r2-synth32r10$Variant"
$teachCache = "$(& $MachinePaths rounds)/r2-teach1r10$Variant"
$r8 = "$(& $MachinePaths scratch)/r8"
$stretch = @('--stretch-well-covered', '--black-point-sigma', '40')
$synthStore = if ($Variant -eq 'arm') { @('--giant-stars', '0.1', '--burnt-cores', '0.35', '--keep-nuclei', "$n/store-nuclei.tsv", '--extra-cells', "$n/store-cells.tsv") + $stretch }
              else { @('--extra-cells', "$n/store-cells.tsv") + $stretch }
$synthR8 = if ($Variant -eq 'arm') { @('--giant-stars', '0.1', '--burnt-cores', '0.35', '--keep-nuclei', "$n/r8-nuclei.tsv", '--extra-cells', "$n/r8-cells.tsv") + $stretch }
           else { @('--extra-cells', "$n/r8-cells.tsv") + $stretch }
$teach = if ($Variant -eq 'arm') { @('--keep-nuclei', "$n/store-nuclei.tsv", '--extra-cells', "$n/store-cells.tsv") + $stretch }
         else { @('--extra-cells', "$n/store-cells.tsv") + $stretch }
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
# The listed nucleus cells this prepare's root holds (cells_in_root.py, its count pinned). Both prepares were first handed the
# whole joined list and the synthetic one refused it (2026-12-07 20:40, "22 listed cells are not in this root"): the store
# list covers sessions no export holds (M33 2021-12-29, Leo Triplet 2022-03-26) and the trainer adds a listed cell only from
# its own root. 75 synthetic and 26 teacher cells: the kept-nuclei chain's (../nuclei/chain.ps1) 77 and 28
# less one 10P and one Centaurus A edge tile
# that neither root holds.
function CellsIn([string]$trainer, [string]$cellRoot, [string]$out, [int]$expect, [switch]$MonoAsRgb) {
    $a = @("$(& $MachinePaths experiments)/r10/cells_in_root.py", '--trainer', $trainer, '--root', $cellRoot, '--list', "$w/nucleus-cells.tsv", '--out', $out, '--expect', $expect)
    if ($MonoAsRgb) { $a += '--mono-as-rgb' }
    $p = Start-Process python -ArgumentList $a -NoNewWindow -PassThru -Wait -RedirectStandardOutput "$out.log" -RedirectStandardError "$out.err.log"
    if ($p.ExitCode -ne 0) { throw "cells_in_root.py exited $($p.ExitCode) for $cellRoot (see $out.err.log)" }
    Say (Get-Content "$out.log" -TotalCount 1)
}
function SetWellCovered([string]$cache) {
    $m = Get-Content "$cache/meta.json" -Raw | ConvertFrom-Json -AsHashtable
    if ($m['stretch_black_point_sigma'] -ne 40) { throw "$cache/meta.json carries black point $($m['stretch_black_point_sigma']), 40 expected" }
    $m['stretch_well_covered'] = $true
    [System.IO.File]::WriteAllText("$cache/meta.json", ($m | ConvertTo-Json -Depth 20))
}
New-Item -ItemType Directory -Force $w | Out-Null
try {
    Say "R10 $Variant with $bin at $(Get-Content (Join-Path (Split-Path $bin) 'HEAD.txt'))"
    # 1. the 138
    if (-not (Test-Path "$w/synth/export.done")) {
        Step 'export 138'
        Free ((& $MachinePaths rounds).Substring(0, 1)) 100 "the export (about 17 GB) with $((& $MachinePaths rounds).Substring(0, 2)) kept over its slow point"
        $p = Start-Process pwsh -ArgumentList (@('-NoProfile', '-File', "$(& $MachinePaths experiments)/r10/export-synth.ps1", '-Root', "$w/synth", '-Name', 'synth',
            '-Bin', $bin, '-BetaDraw', '0.3,1.3,6,3', '-FaintStars', '3,1', '-Sessions', "$(& $MachinePaths experiments)/r10/synth-sessions.txt",
            # -Extra:<value>, bound by the colon: through Start-Process a value that starts with "--" is read as a parameter name
            # and -Extra arrives empty ("Missing an argument for parameter 'Extra'", R10's first start, 2026-12-07)
            "-Extra:$((@('--saturated-own-share', '--saturated-measured', '--halo-over-plate', '--noise-as-recorded') + $synthStore) -join ',')")) -NoNewWindow -PassThru -Wait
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
    # 4. the teacher's 113 (real pairs)
    if (-not (Test-Path "$w/teach.done")) {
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
        SetWellCovered $synthCache
        'done' | Out-File "$w/cache-synth.done"
    }
    if (-not (Test-Path "$w/cache-teach.done")) {
        Step 'cache teacher'
        Free ((& $MachinePaths rounds).Substring(0, 1)) 70 "the teacher's cache (about 27 GB)"
        CellsIn "$(& $MachinePaths experiments)/r4hi-run/n2n_smoke.py" "$w/teach" "$w/nucleus-cells-teach.tsv" 26
        $p = Start-Process python -ArgumentList 'n2n_smoke.py', '--prepare', '--root', "$w/teach", '--cache', $teachCache,
            '--train-from-list', "$(& $MachinePaths experiments)/h4/train.txt", '--val-from-list', "$(& $MachinePaths experiments)/h4/val.txt", '--cells-per-session', '40', '--val-cells-per-session', '40',
            '--exclude-cells', "$w/nucleus-cells-teach.tsv", '--extra-cells', "$w/nucleus-cells-teach.tsv" `
            -WorkingDirectory "$(& $MachinePaths experiments)/r4hi-run" -NoNewWindow -PassThru -Wait -RedirectStandardOutput "$w/prepare-teach.log" -RedirectStandardError "$w/prepare-teach.err.log"
        if ($p.ExitCode -ne 0) { throw "the teacher's prepare exited $($p.ExitCode)" }
        SetWellCovered $teachCache
        'done' | Out-File "$w/cache-teach.done"
    }
    Say "done: $synthCache and $teachCache prepared"
}
catch {
    Say "FAILED: $_"
    throw
}
