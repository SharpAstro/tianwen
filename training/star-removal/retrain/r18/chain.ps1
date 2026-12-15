# R18 (#2743, pre-registered 2026-12-13): R17's arms' recipe with the review's three C# data fixes, from R14 s0 / s1.
#   #2738 the teacher loss mask in C# (tianwen dataset teacher-mask), a right target inside each big clipped star's zone
#         (--big-star-plates on the teacher export, --big-star-export on the mask) and lambda Cen's own cells out of the
#         teacher loss (--exclude ./exclude.tsv), so its guard measures transfer;
#   #2739 spikes by the optics (one angle a session; the 2026-02-20 Newtonian's square to the sensor, R17's ridge fits),
#         giants listed at a real star's V for their size, a spiked big star beside every burnt core;
#   #2740 the ZS61 / ASI585 masters' zero point, so their draws carry catalogue planes;
#   plus omega Cen 2026-02-20 (the Newtonian) as a synthetic session and a teacher pair. Centaurus A 2026-02-20 stays out:
#   it is a held-out TEST session of the bake (<datasets>/2026-10-12-full/test-sessions.txt), which the
#   registration missed (said on #2743 before anything ran).
# Steps (each skipped when its done file exists; stop between steps with ./stop; log ./chain.log, status ./status.txt):
#   0. freeze: ./wt-cs (main at 12c1a3af7, detached) built Release into ./build, copied into ./bin; R16's frozen trainer;
#   1. proofs, CPU: (a) the mask verb on R16's teacher cache with R16's lists gives R16's teach.keep.u8 to the byte;
#      (b) the Running Chicken exported alone by ./bin with R16's exact recipe is R16's own export of it, every file and row;
#   2. the synthetic export: sessions.txt (19), R16's recipe with --star-spikes replaced by R18's options, three chunks;
#   3. the teacher export: a census pass (--cells 1) finds every teacher master's big tops, big_star_cells.py adds the cells
#      of those given a target to R16's nucleus cells, then teacher-sessions.txt (15) with R16's teacher recipe plus
#      --big-star-plates and that list;
#   4. root; 5. both caches on D: (R16's trainer's prepare); 6. the mask (refused unless the exclusion takes lambda Cen's
#      cells and no other);
#   7. the 40-step smoke of the exact training line through the GPU lock;
#   8. waits for ./train.go (the owner's word), then r18_s0 and r18_s1 through the GPU lock.
#   Start-Process pwsh -NoNewWindow -ArgumentList '-NoProfile','-File','<rounds>/r18/chain.ps1'
$MachinePaths = "$PSScriptRoot/../../../denoise/machine-paths.ps1"
$MachinePaths = "$PSScriptRoot/../../../denoise/machine-paths.ps1"
$ErrorActionPreference = 'Stop'
$T = "$(& $MachinePaths rounds)/r18"
$R16 = "$(& $MachinePaths rounds)/r16/test"
$trainer = "$R16/trainer/denoise"
$commit = '12c1a3af7a84ec0ee6e4840fec4e1006d2a19ea2'
$log = "$T/chain.log"
$n = "$(& $MachinePaths experiments)/r10/nuclei"
$quantile = '1e-5'
$synthCache = "$T/cache"
$teachCache = "$T/cache-teach"
$exe = "$T/bin/tianwen.exe"
$ellipses = "$(& $MachinePaths scratch)/r14-teach-masks/ellipses.tsv"
$r16Mask = 'CAF2C89B4555C90BAF52626CFF25B7F8C0FC8DF63B4A245A2A5F3B332A1B78DF'
$rcSession = 'QHYCCD-QHY294C/IDAS-LPS-D3/Running-Chicken-Nebula/2026-02-20|QHY294PROC|Running Chicken Nebula|IDAS LPS D3'
function Say([string]$what) { "$(Get-Date -Format o) $what" | Out-File $log -Append -Encoding utf8; "$(Get-Date -Format o) $what" | Out-File "$T/status.txt" -Encoding utf8 }
function Step([string]$name) { if (Test-Path "$T/stop") { Say "stopped before $name"; exit 0 }; Say "step $name" }
function Free([string]$drive, [int]$need, [string]$what) {
    $gb = (Get-PSDrive $drive).Free / 1GB
    if ($gb -lt $need) { throw "$($drive): has $([int]$gb) GB free; $what wants $need" }
}
function WaitFor([string]$file, [string]$why) {
    $deadline = (Get-Date).AddHours(48)
    while (-not (Test-Path $file)) {
        if (Test-Path "$T/stop") { Say "stopped waiting for $why"; exit 0 }
        if ((Get-Date) -gt $deadline) { throw "gave up waiting for $why ($file) after 48 hours" }
        Say "waiting for $why ($file)"
        Start-Sleep -Seconds 120
    }
}
function NoFailedSessions([string[]]$logs) {
    $bad = @(Get-Content $logs | Where-Object { $_ -match '^\[degrade\] \d+ sessions' -and $_ -notmatch 'failed 0;' })
    $sum = @(Get-Content $logs | Where-Object { $_ -match '^\[degrade\] \d+ sessions' })
    if ($sum.Count -ne $logs.Count) { throw "an export log has no summary line: $($logs -join ', ')" }
    if ($bad.Count -gt 0) { throw "a session failed in the export: $($bad -join ' | ')" }
    Say "every export summary in $($logs.Count) log(s) says failed 0"
}
function Quote([string[]]$a) { $a | ForEach-Object { if ($_ -match '[ |+]') { "`"$_`"" } else { $_ } } }
function RunExe([string[]]$a, [string]$name) {
    "$exe $($a -join ' ')" | Out-File "$T/$name.command.txt" -Encoding utf8
    $p = Start-Process $exe -ArgumentList (Quote $a) -NoNewWindow -PassThru -Wait -RedirectStandardOutput "$T/$name.log" -RedirectStandardError "$T/$name.err.log"
    if ($p.ExitCode -ne 0) { throw "$name exited $($p.ExitCode) (see $T/$name.err.log)" }
}
# The listed cells a root holds (<experiments>/r10/cells_in_root.py), asked once at -1 for its count and then pinned; the prepare
# takes them out of its 40-cell sample and back in as extra cells, so every listed cell is in the cache whatever the sample.
function CellsIn([string]$cellRoot, [string]$out, [string]$list, [switch]$MonoAsRgb) {
    $a = @("$(& $MachinePaths experiments)/r10/cells_in_root.py", '--trainer', "$trainer/n2n_smoke.py", '--root', $cellRoot, '--list', $list, '--out', $out)
    if ($MonoAsRgb) { $a += '--mono-as-rgb' }
    Start-Process python -ArgumentList ($a + @('--expect', '-1')) -NoNewWindow -Wait -RedirectStandardOutput "$out.count.log" -RedirectStandardError "$out.count.err.log"
    if ((Get-Content "$out.count.log" -TotalCount 1) -notmatch 'kept (\d+) listed cells') { throw "cells_in_root.py gave no count for $cellRoot (see $out.count.err.log)" }
    $kept = $Matches[1]
    $p = Start-Process python -ArgumentList ($a + @('--expect', $kept)) -NoNewWindow -PassThru -Wait -RedirectStandardOutput "$out.log" -RedirectStandardError "$out.err.log"
    if ($p.ExitCode -ne 0 -or -not (Test-Path $out)) { throw "cells_in_root.py failed at --expect $kept for $cellRoot (see $out.err.log)" }
    Say "nucleus cells in $(Split-Path $cellRoot -Leaf): $(Get-Content "$out.log" -TotalCount 1)"
}
function CheckAndStretch([string]$root, [string]$cache) {
    $check = & python -I -c @"
import json, sys
rows = 0
for line in open(sys.argv[1] + '/degradations.jsonl', encoding='utf-8'):
    if not line.strip(): continue
    r = json.loads(line); rows += 1
    if r.get('StretchBlackPointQuantile') != float(sys.argv[2]) or r.get('StretchWellCovered') is not True or r.get('StretchBlackPointSigma') is not None:
        print('BAD', r.get('Tile')); sys.exit(1)
m = json.load(open(sys.argv[3] + '/meta.json', encoding='utf-8'))
if m.get('catalogue_version') != 1: print('NO CATALOGUE in the cache', m.get('catalogue_version')); sys.exit(1)
if m.get('context_px'): print('a CONTEXT in the cache'); sys.exit(1)
print('rows', rows, 'catalogue', m.get('catalogue_version'), 'draws', m.get('catalogue_draws'), 'cells', m.get('cells'))
"@ $root $quantile $cache
    if ($LASTEXITCODE -ne 0) { throw "the root or cache is wrong ($cache): $check" }
    $m = Get-Content "$cache/meta.json" -Raw | ConvertFrom-Json -AsHashtable
    $m['stretch_well_covered'] = $true; $m['stretch_black_point_quantile'] = [double]$quantile
    [System.IO.File]::WriteAllText("$cache/meta.json", ($m | ConvertTo-Json -Depth 20))
    Say "cache $(Split-Path $cache -Leaf): $check"
}
$env:TEMP = "$T/tmp"; $env:TMP = "$T/tmp"; New-Item -ItemType Directory -Force "$T/tmp" | Out-Null
try {
    $sessions = @(Get-Content "$T/sessions.txt" | Where-Object { $_ })
    if ($sessions.Count -ne 19) { throw "sessions.txt holds $($sessions.Count), 19 expected" }
    $teachSessions = @(Get-Content "$T/teacher-sessions.txt" | Where-Object { $_ })
    if ($teachSessions.Count -ne 15) { throw "teacher-sessions.txt holds $($teachSessions.Count), 15 expected" }
    if (@($sessions + $teachSessions | Where-Object { $_ -like '*Centaurus-A/2026-02-20*' }).Count -gt 0) { throw 'Centaurus A 2026-02-20 is a held-out test session; it is not trained on' }
    if (-not (Test-Path "$T/bin.done")) {
        Step 'freeze'
        $cs = "$T/wt-cs"
        if ((git -C $cs rev-parse HEAD) -ne $commit) { throw "wt-cs is not at $commit" }
        if (git -C $cs status --porcelain) { throw 'wt-cs has uncommitted changes' }
        dotnet build "$cs/src/TianWen.Cli/TianWen.Cli.csproj" -c Release -o "$T/build" -v q -nologo *> "$T/build.log"
        if ($LASTEXITCODE -ne 0) { throw "the C# build failed (see $T/build.log)" }
        if (Test-Path "$T/bin") { throw "$T/bin exists" }
        New-Item -ItemType Directory "$T/bin" | Out-Null
        # A real copy, not the build folder's hard links (a later build would change the frozen binary under the run).
        $buildRoot = (Resolve-Path "$T/build").Path
        Get-ChildItem "$T/build" -Recurse -File | ForEach-Object { $rel = $_.FullName.Substring($buildRoot.Length + 1); $dst = Join-Path "$T/bin" $rel; New-Item -ItemType Directory -Force (Split-Path $dst) | Out-Null; [System.IO.File]::Copy($_.FullName, $dst) }
        "main at $commit (#2738, #2739, #2740 merged), built $(Get-Date -Format o)" | Out-File "$T/bin/HEAD.txt" -Encoding utf8
        Say "bin: $(Get-Content "$T/bin/HEAD.txt"); trainer: R16's frozen $trainer ($(Get-Content "$R16/trainer/FROZEN-AT.txt"))"
        'done' | Out-File "$T/bin.done"
    }
    $stretch = @('--stretch-well-covered', '--black-point-quantile', $quantile)
    # R16's synthetic recipe, as R16's chain and R17's proof ran it.
    $r16Recipe = @('dataset', 'degrade', '--bake', "$(& $MachinePaths datasets)/2026-10-12-full", '--plates', "$(& $MachinePaths datasets)/2026-10-12-full/starless",
        '--mode', 'stars', '--shape', 'warped', '--warp-sigma', '0.5', '--warp-sigma-drizzle', '0', '--cells', '40', '--draws', '4', '--seed', '1',
        '--background', 'synthetic', '--steer', '0.5,2,0.8,1', '--nebula-knots', '--bright-knots-wide', '--stretch-from', 'master',
        '--star-beta-draw', '0.3,1.3,6,3', '--faint-stars', '3,1', '--giant-aureole', '1.0,1.8,0.001,0.02', '--reflection-offset', '0.5,2',
        '--saturated-own-share', '--saturated-measured', '--halo-over-plate', '--noise-as-recorded',
        '--giant-stars', '0.03', '--giant-on-plain', '--giant-chromatic', '--giant-pedestal', '--star-spikes',
        '--reflection-nebulae', '0.1', '--reflection-wide-colour', '--kept-cores', '--synthetic-galaxies', '0.1',
        '--burnt-cores', '0.35', '--keep-nuclei', "$n/store-nuclei.tsv", '--extra-cells', "$n/store-cells.tsv") + $stretch + @('--catalogue')
    # R18's: --star-spikes (R14's four-fold reading, which drew vanes on Samyang sessions) gives way to #2739's options.
    # The two ZS61 / ASI585 masters of 2024-10-02 (SMC, Tarantula) carry no TELESCOP card, which the optics rule reads as a
    # camera lens: the first export drew 18-ray irises on them (the census, 2026-12-13). The ZS61 is a refractor, so none;
    # their ids name it ("SMC ZS61 ASI585 ...", "Tarantula Neb  ZS61 ASI585 ..."), and the Lagoon's ZS61 master says 'WO ZS61'.
    $recipe = @($r16Recipe | Where-Object { $_ -ne '--star-spikes' }) + @('--spikes-by-optics', '--optics', 'QHY294C/IDAS-LPS-D3=reflector@0',
        '--optics', 'ZS61=none', '--giants-listed-by-size', '--burnt-core-star')
    if ($recipe.Count -ne $r16Recipe.Count + 6) { throw 'the R18 recipe is not R16''s less --star-spikes plus its options' }
    $teachRecipe = @('dataset', 'degrade', '--bake', "$(& $MachinePaths datasets)/2026-10-12-full", '--plates', "$(& $MachinePaths fast_scratch)/h4/teacher-med", '--mode', 'stars',
        '--background', 'real', '--cells', '40', '--draws', '1', '--seed', '1', '--keep-nuclei', "$n/store-nuclei.tsv") + $stretch + @('--catalogue')
    $bigStar = @('--big-star-plates', "$(& $MachinePaths datasets)/2026-10-12-full/starless")
    if (-not (Test-Path "$T/proof.done")) {
        Step 'proofs'
        RunExe @('dataset', 'teacher-mask', '--cache', "$R16/cache-teach", '--ellipses', $ellipses, '--nuclei', "$n/store-nuclei.tsv", "$n/r8-nuclei.tsv",
            '--out', "$T/proof-mask.keep.u8") 'proof-mask'
        $h = (Get-FileHash -Algorithm SHA256 "$T/proof-mask.keep.u8").Hash
        if ($h -ne $r16Mask) { throw "the mask verb on R16's teacher cache gives $h, not R16's $r16Mask" }
        Say "proof a: the frozen mask verb on R16's teacher cache = R16's teach.keep.u8 ($h)"
        if (Test-Path "$T/proof-same") { Remove-Item -LiteralPath "$T/proof-same" -Recurse -Force }
        RunExe ($r16Recipe + @('--out', "$T/proof-same", '--session', $rcSession)) 'proof-same'
        NoFailedSessions @("$T/proof-same.log")
        $p = Start-Process python -ArgumentList '-I', "$T/proof_compare.py", "$T/proof-same" -NoNewWindow -PassThru -Wait `
            -RedirectStandardOutput "$T/proof_compare.log" -RedirectStandardError "$T/proof_compare.err.log"
        Say "proof b: $((Get-Content "$T/proof_compare.log") -join ' | ')"
        if ($p.ExitCode -ne 0) { throw "the frozen binary with R16's recipe does not give R16's Running Chicken (see $T/proof_compare.log)" }
        'done' | Out-File "$T/proof.done"
    }
    if (-not (Test-Path "$T/export.done")) {
        Step 'export'
        Free ((& $MachinePaths rounds).Substring(0, 1)) 40 'the synthetic export and caches'
        $chunks = @(0..2 | ForEach-Object { $i = $_; ,@($sessions | Where-Object { [array]::IndexOf($sessions, $_) % 3 -eq $i }) })
        $todo = @(0..2 | Where-Object { -not (Test-Path "$T/export-$_.done") })
        $running = @()
        $exportDeadline = (Get-Date).AddHours(48)
        foreach ($i in $todo) {
            while (@($running | Where-Object { -not $_.P.HasExited }).Count -ge 2) {
                if ((Get-Date) -gt $exportDeadline) { throw 'gave up waiting for an export chunk to end after 48 hours' }
                Start-Sleep -Seconds 20
            }
            if (Test-Path "$T/export-$i") { Remove-Item -LiteralPath "$T/export-$i" -Recurse -Force }
            $a = $recipe + @('--out', "$T/export-$i")
            foreach ($s in $chunks[$i]) { $a += '--session'; $a += $s }
            "$exe $($a -join ' ')" | Out-File "$T/export-$i.command.txt" -Encoding utf8
            $p = Start-Process $exe -ArgumentList (Quote $a) -NoNewWindow -PassThru -RedirectStandardOutput "$T/export-$i.log" -RedirectStandardError "$T/export-$i.err.log"
            $null = $p.Handle; $running += @{ I = $i; P = $p }
            Say "export chunk $i started (pid $($p.Id), $($chunks[$i].Count) entries)"
        }
        foreach ($r in $running) {
            $r.P.WaitForExit()
            if ($r.P.ExitCode -ne 0) { throw "export chunk $($r.I) exited $($r.P.ExitCode)" }
            NoFailedSessions @("$T/export-$($r.I).log")
            'done' | Out-File "$T/export-$($r.I).done"
        }
        NoFailedSessions @(0..2 | ForEach-Object { "$T/export-$_.log" })
        'done' | Out-File "$T/export.done"
    }
    if (-not (Test-Path "$T/teach.done")) {
        Step 'export teacher'
        if (-not (Test-Path "$T/teach-cells.tsv")) {
            if (Test-Path "$T/census") { Remove-Item -LiteralPath "$T/census" -Recurse -Force }
            $a = @($teachRecipe | Where-Object { $_ -ne '--catalogue' }) + $bigStar + @('--extra-cells', "$n/store-cells.tsv", '--out', "$T/census")
            $a[[array]::IndexOf($a, '--cells') + 1] = '1'
            foreach ($s in $teachSessions) { $a += '--session'; $a += $s }
            RunExe $a 'census'
            NoFailedSessions @("$T/census.log")
            $p = Start-Process python -ArgumentList '-I', "$T/big_star_cells.py", "$T/census", "$n/store-cells.tsv", "$T/exclude.tsv", "$T/teach-cells.tsv" `
                -NoNewWindow -PassThru -Wait -RedirectStandardOutput "$T/teach-cells.log" -RedirectStandardError "$T/teach-cells.err.log"
            if ($p.ExitCode -ne 0) { throw "big_star_cells.py exited $($p.ExitCode) (see $T/teach-cells.err.log)" }
            Say "teacher cells: $((Get-Content "$T/teach-cells.log") -join ' | ')"
        }
        if (Test-Path "$T/teach") { Remove-Item -LiteralPath "$T/teach" -Recurse -Force }
        $a = $teachRecipe + $bigStar + @('--extra-cells', "$T/teach-cells.tsv", '--out', "$T/teach")
        foreach ($s in $teachSessions) { $a += '--session'; $a += $s }
        RunExe $a 'teach'
        NoFailedSessions @("$T/teach.log")
        Say "teacher big stars: $((Select-String -Path "$T/teach.log" -Pattern 'big clipped tops' | ForEach-Object { $_.Line -replace '^.*\[degrade\] ', '' }) -join ' || ')"
        'done' | Out-File "$T/teach.done"
    }
    $root = "$T/root"
    if (-not (Test-Path "$T/root.done")) {
        Step 'root'
        # A base session exports its flip copies too, so a flip entry may be exported twice in different chunks: each folder
        # is taken from the first chunk holding it, and only that chunk's manifest rows for it are kept (R15's rule).
        if (Test-Path $root) { Remove-Item -LiteralPath $root -Recurse -Force }
        New-Item -ItemType Directory -Force "$root/tiles" | Out-Null
        $owner = @{}
        foreach ($i in 0..2) { foreach ($d in Get-ChildItem -Directory "$T/export-$i/tiles") { if (-not $owner.ContainsKey($d.Name)) { $owner[$d.Name] = $i; New-Item -ItemType Junction -Path (Join-Path "$root/tiles" $d.Name) -Target $d.FullName | Out-Null } } }
        $rx = [regex]'"Tile":"tiles/([^/]+)/'
        foreach ($f in 'tiles-manifest.jsonl', 'injections.jsonl', 'degradations.jsonl') {
            $w = [System.IO.StreamWriter]::new("$root/$f", $false, [System.Text.UTF8Encoding]::new($false))
            $kept = 0; $dropped = 0
            try {
                foreach ($i in 0..2) {
                    foreach ($line in [System.IO.File]::ReadLines("$T/export-$i/$f")) {
                        if (-not $line.Trim()) { continue }
                        $m = $rx.Match($line)
                        if (-not $m.Success) { throw "$f of chunk $i has a row with no Tile" }
                        if ($owner[$m.Groups[1].Value] -eq $i) { $w.Write($line); $w.Write("`n"); $kept++ } else { $dropped++ }
                    }
                }
            } finally { $w.Dispose() }
            Say "root ${f}: $kept rows kept, $dropped dropped as another chunk's copy of the same session"
        }
        'done' | Out-File "$T/root.done"
    }
    if (-not (Test-Path "$T/cache.done")) {
        Step 'cache'
        Free ((& $MachinePaths rounds).Substring(0, 1)) 20 'the synthetic cache'
        if (Test-Path $synthCache) { Remove-Item -LiteralPath $synthCache -Recurse -Force }
        Get-Content "$n/store-cells.tsv" | Set-Content "$T/nucleus-cells.tsv" -Encoding utf8NoBOM
        CellsIn $root "$T/nucleus-cells-root.tsv" "$T/nucleus-cells.tsv" -MonoAsRgb
        # Not -I: the trainer imports its sibling modules, and -I leaves the script's folder off the path.
        $p = Start-Process python -ArgumentList 'n2n_smoke.py', '--prepare', '--mono-as-rgb', '--root', $root, '--cache', $synthCache,
            '--train-from-list', "$T/sessions.txt", '--val-sessions', '0', '--cells-per-session', '40',
            '--exclude-cells', "$T/nucleus-cells-root.tsv", '--extra-cells', "$T/nucleus-cells-root.tsv" `
            -WorkingDirectory $trainer -NoNewWindow -PassThru -Wait -RedirectStandardOutput "$T/prepare.log" -RedirectStandardError "$T/prepare.err.log"
        if ($p.ExitCode -ne 0) { throw "the prepare exited $($p.ExitCode) (see $T/prepare.err.log)" }
        CheckAndStretch $root $synthCache
        'done' | Out-File "$T/cache.done"
    }
    if (-not (Test-Path "$T/cache-teach.done")) {
        Step 'cache teacher'
        if (Test-Path $teachCache) { Remove-Item -LiteralPath $teachCache -Recurse -Force }
        # The teacher's list is R16's nucleus cells plus the big stars' cells (teach-cells.tsv), so both are in the cache.
        CellsIn "$T/teach" "$T/nucleus-cells-teach.tsv" "$T/teach-cells.tsv"
        $p = Start-Process python -ArgumentList 'n2n_smoke.py', '--prepare', '--root', "$T/teach", '--cache', $teachCache,
            '--train-from-list', "$T/teacher-sessions.txt", '--val-sessions', '0', '--cells-per-session', '40',
            '--exclude-cells', "$T/nucleus-cells-teach.tsv", '--extra-cells', "$T/nucleus-cells-teach.tsv" `
            -WorkingDirectory $trainer -NoNewWindow -PassThru -Wait -RedirectStandardOutput "$T/prepare-teach.log" -RedirectStandardError "$T/prepare-teach.err.log"
        if ($p.ExitCode -ne 0) { throw "the teacher's prepare exited $($p.ExitCode) (see $T/prepare-teach.err.log)" }
        CheckAndStretch "$T/teach" $teachCache
        'done' | Out-File "$T/cache-teach.done"
    }
    if (-not (Test-Path "$T/mask.done")) {
        Step 'teacher mask'
        RunExe @('dataset', 'teacher-mask', '--cache', $teachCache, '--ellipses', $ellipses, '--nuclei', "$n/store-nuclei.tsv", "$n/r8-nuclei.tsv",
            '--big-star-export', "$T/teach", '--exclude', "$T/exclude.tsv", '--out', "$T/teach.keep.u8") 'mask'
        $j = Get-Content "$T/teach.keep.u8.json" -Raw | ConvertFrom-Json
        if (-not (Test-Path "$T/teach.keep.u8") -or $null -eq $j.excluded_cells) { throw "the mask wrote no keep file or no exclusion count (see $T/mask.log)" }
        # lambda Cen's cells the teacher export holds: the Running Chicken's 256 px windows (named by their top-left corner)
        # within 125 px of (3370, 284). The exclusion must take exactly those (one draw a cell, so one cache cell each).
        $rcDir = Get-ChildItem -Directory "$T/teach/tiles" | Where-Object { $_.Name -like '*Running-Chicken-Nebula_2026-02-20*' }
        $lam = @(Get-ChildItem -File $rcDir.FullName -Filter '*_master.f16' | ForEach-Object {
            if ($_.Name -match '^x(\d+)_y(\d+)_master\.f16$') {
                $x = [int]$Matches[1]; $y = [int]$Matches[2]
                $dx = [Math]::Max([Math]::Max($x - 3370, 0), 3370 - ($x + 255)); $dy = [Math]::Max([Math]::Max($y - 284, 0), 284 - ($y + 255))
                if ([Math]::Sqrt(($dx * $dx) + ($dy * $dy)) -le 125) { "x$($x)_y$y" }
            } })
        Say "teacher mask: $((Get-Content "$T/mask.log" | Select-Object -Last 2) -join ' | '); lambda Cen's cells in the export: $($lam -join ', ')"
        if ($lam.Count -lt 2 -or [int]$j.excluded_cells -ne $lam.Count) { throw "the exclusion left out $($j.excluded_cells) cells; lambda Cen's cells in the export: $($lam.Count)" }
        'done' | Out-File "$T/mask.done"
    }
    $base = @('--train', '--synthetic', '--loss', 'l2', '--upsample', '--cond-map', '--band-loss', '3',
        '--band-scales', '2,4 4,8', '--base', '32', '--schedule', 'plateau', '--steps', '480000', '--val-every', '500', '--patience', '24',
        '--max-decays', '4', '--min-improve', '0.001', '--gate-every', '0', '--seed', '0', '--checkpoint-every', '2000', '--resume',
        '--levels', '4', '--max-ch', '384', '--base', '48', '--clip-grad', '8',
        '--schedule-on', 'main', '--grey-share', '0.33',
        '--schedule', 'cosine', '--steps', '30000', '--lr', '5e-5',
        '--ground-weight', '3', '--ground-sigma', '5', '--undershoot-weight', '3e-5', '--coarse-loss', '3', '--steps', '6000',
        '--extra-loss-mask', '--extra-keep', "$T/teach.keep.u8")
    $cat = @('--catalogue', '--catalogue-blank', '0.2', '--catalogue-lr', '1e-3')
    if (-not (Test-Path "$T/smoke.done")) {
        Step 'smoke'
        $line = $base + @('--cache', $synthCache, '--extra-cache', $teachCache, '--seed', '0', '--init-from', "$(& $MachinePaths experiments)/r14/r14_s0.pt") + $cat + @('--steps', '40', '--val-every', '20')
        Push-Location $trainer
        try { & pwsh -NoProfile -File "$(& $MachinePaths experiments)/gpu-run.ps1" python n2n_smoke.py @line --out 'r18_smoke.pt' *>> "$T/smoke.log" }
        finally { Pop-Location }
        if ($LASTEXITCODE -ne 0) { throw "the smoke failed (exit $LASTEXITCODE, see $T/smoke.log)" }
        $s = Get-Content "$T/smoke.log" -Raw
        if ($s -notmatch 'catalogue ON' -or $s -notmatch 'step\s+40/40' -or $s -match 'nan|inf ') { throw "the smoke log lacks the catalogue line or step 40, or shows a non-finite loss (see $T/smoke.log)" }
        Say "smoke: $((Select-String -Path "$T/smoke.log" -Pattern 'step\s+40/40' | Select-Object -Last 1).Line.Trim())"
        'done' | Out-File "$T/smoke.done"
    }
    Say 'ready: proofs, exports, caches, mask and smoke done; the arms wait for the owner''s word (train.go)'
    WaitFor "$T/train.go" "the owner's word to train"
    $arms = @(
        @{ Name = 'r18_s0'; Init = "$(& $MachinePaths experiments)/r14/r14_s0.pt"; Seed = '0' },
        @{ Name = 'r18_s1'; Init = "$(& $MachinePaths experiments)/r14/r14_s1.pt"; Seed = '1' })
    foreach ($r in $arms) {
        if (Test-Path "$T/$($r.Name).pt") { continue }
        Step "train $($r.Name)"
        $line = $base + @('--cache', $synthCache, '--extra-cache', $teachCache, '--seed', $r.Seed, '--init-from', $r.Init) + $cat
        Push-Location $trainer
        try { & pwsh -NoProfile -File "$(& $MachinePaths experiments)/gpu-run.ps1" python n2n_smoke.py @line --out "$($r.Name).pt" *>> "$T/$($r.Name).log" }
        finally { Pop-Location }
        if ($LASTEXITCODE -ne 0) { throw "train $($r.Name) failed (exit $LASTEXITCODE)" }
        Copy-Item -Force "$synthCache/$($r.Name).pt" "$T/"
        Say "trained $($r.Name)"
    }
    Say 'done: the two arms trained; next the scoring (R17''s chain, plates on C:)'
}
catch {
    Say "FAILED: $_"
    throw
}
