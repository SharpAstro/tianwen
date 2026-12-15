# The kept-nuclei arm's data chain (#1658; docs/plans/star-remover-training.md, the pre-registration in
# <experiments>/fix-nuclei/README.md until it is moved into the plan). R9c's two caches, with every training session that
# holds a catalogued galaxy nucleus exported again with --keep-nuclei and the bake's cells holding a nucleus added:
#   1. the synthetic export: the five store sessions by synth32's line and the three R8 sessions by R8's, each plus
#      --keep-nuclei and --extra-cells (the nuclei lists beside this file, by tianwen dataset galaxy-nuclei);
#   2. the teacher's export: its four sessions with a nucleus by R5's line (retrain/teacher/r5-export.ps1), the same two
#      options;
#   3. two export roots joining the earlier roots' session folders (junctions) with the re-exported ones in place of
#      their sessions, and their manifests merged (merge_manifests.py);
#   4. the two caches by the prepare lines R9c's caches were made with (retrain/r8/chain.ps1 step 5, the teacher's
#      r5-prepare.ps1), each plus --exclude-cells and --extra-cells over the nucleus cells, so every cell R9c's caches
#      picked is picked again and the nucleus cells join.
# NOT RUN, and as written it would refuse as R10's first run did: it hands the joined store and R8 lists to both prepares,
# and 'listed cells are not in this root' follows for the cells no root holds. R10 fixed that with a per-root filter
# (../r10/cells_in_root.py); copy that step in before running this chain.
# Nothing trains or uploads here. Resumable (a step is skipped when its done-file exists); stop between steps with
# <experiments>/fix-nuclei/chain.stop.
#   Start-Process pwsh -ArgumentList '-NoProfile','-File','<this file>' -NoNewWindow
$MachinePaths = if ($env:TIANWEN_REPO) { "$env:TIANWEN_REPO/training/denoise/machine-paths.ps1" } else { "$PSScriptRoot/../../../denoise/machine-paths.ps1" }
$ErrorActionPreference = 'Stop'
$here = $PSScriptRoot
$bin = "$(& $MachinePaths rounds)/fix-nuclei/bin3/tianwen.exe"   # this branch, at "Kept nuclei: never more light than the master holds"
$w = "$(& $MachinePaths rounds)/r9n"
$log = "$(& $MachinePaths experiments)/fix-nuclei/chain.log"
$stop = "$(& $MachinePaths experiments)/fix-nuclei/chain.stop"
$store = "$(& $MachinePaths datasets)/2026-10-12-full"
$r8 = "$(& $MachinePaths scratch)/r8"
$synth32 = "$(& $MachinePaths rounds)/r3-train-synth32/synth32"
$teach1 = "$(& $MachinePaths rounds)/r3-train-teach1/teach1"
$synthCache = "$(& $MachinePaths scratch)/r2-synth32nk"
$teachCache = "$(& $MachinePaths rounds)/r2-teach1n"
function Say([string]$what) { "$(Get-Date -Format o) $what" | Out-File $log -Append -Encoding utf8 }
function Step([string]$name) { if (Test-Path $stop) { Say "stopped before $name"; exit 0 }; Say "step $name" }
function Run([string]$name, [string[]]$a) {
    "$bin $($a -join ' ')" | Out-File "$w/$name.command.txt" -Encoding utf8
    $p = Start-Process $bin -ArgumentList ($a | ForEach-Object { if ($_ -match '[ |+]') { "`"$_`"" } else { $_ } }) -NoNewWindow -PassThru `
        -RedirectStandardOutput "$w/$name.log" -RedirectStandardError "$w/$name.err.log"
    $null = $p.Handle
    if (-not $p.WaitForExit(6 * 3600 * 1000)) { $p.Kill(); throw "$name ran over six hours" }
    if ($p.ExitCode -ne 0) { throw "$name exited $($p.ExitCode) ($w/$name.err.log)" }
}
# synth32's line (export-synth.ps1's recipe with its -BetaDraw, -FaintStars and four extras), as R8's chain step 2 has it
$line = @('--mode', 'stars', '--shape', 'warped', '--warp-sigma', '0.5', '--warp-sigma-drizzle', '0', '--cells', '40', '--draws', '4', '--seed', '1',
    '--background', 'synthetic', '--steer', '0.5,2,0.8,1', '--nebula-knots', '--bright-knots-wide', '--stretch-from', 'master',
    '--star-beta-draw', '0.3,1.3,6,3', '--faint-stars', '3,1', '--saturated-own-share', '--saturated-measured', '--halo-over-plate', '--noise-as-recorded')
$storeSynth = @(
    'QHYCCD-QHY294C/IDAS-LPS-D3/10P-Tempel/2026-08-16|QHY294PROC|10P/Tempel 2|IDAS LPS-D3',
    'ZWO-ASI294MM/Luminance/Centaurus-A/2022-03-12|ZWO ASI294MM|Cen A 250mm|Luminance',
    'ZWO-ASI533MC-Pro/IDAS-LPS-D3/Centaurus-A/2023-04-02|ZWO ASI533MC Pro|Cen A 120s 135mm ASI533mc|IDAS LPS D3',
    'ZWO-ASI533MC-Pro/IDAS-LPS-D3/Omega-Cen-Cluster/2024-02-16|ZWO ASI533MC Pro|Omega Cen 120s|IDAS LPS D3',
    'ZWO-ASI533MC-Pro/IDAS-LPS-D3/Southern-Pinwheel-Galaxy/2023-05-15|ZWO ASI533MC Pro|M83 OSC 135mm ASI533mc|IDAS LPS D3')
$r8Synth = @(
    '2025-03-07|QHY294PROC|M83|IDAS D3 LPS',
    '2026-05-11|ZWO ASI533MC Pro|HD 115236|Optolong L-Quad Enhance',
    '2026-05-14|ZWO ASI533MC Pro|Virgo|Optolong L-Quad Enhance')
$teach = @($storeSynth | Where-Object { $_ -notlike 'ZWO-ASI294MM/*' })   # the teacher's list holds four of the five
function Sessions([string[]]$ids) { foreach ($s in $ids) { '--session'; $s } }

try {
    New-Item -ItemType Directory -Force $w | Out-Null
    # 1. the synthetic exports
    if (-not (Test-Path "$w/export-synth.done")) {
        Step 'export-synth'
        if ((Get-PSDrive ((& $MachinePaths rounds).Substring(0, 1))).Free / 1GB -lt 70) { throw "$((& $MachinePaths rounds).Substring(0, 2)) has under 70 GB free; the exports take about 2 and $((& $MachinePaths rounds).Substring(0, 2)) stays over its slow point" }
        Run 'export-store' (@('dataset', 'degrade', '--bake', $store, '--plates', "$store/starless") + $line +
            @('--keep-nuclei', "$here/store-nuclei.tsv", '--extra-cells', "$here/store-cells.tsv", '--out', "$w/export/store") + (Sessions $storeSynth))
        Run 'export-r8' (@('dataset', 'degrade', '--bake', "$r8/bake", '--plates', "$r8/starless") + $line +
            @('--keep-nuclei', "$here/r8-nuclei.tsv", '--extra-cells', "$here/r8-cells.tsv", '--out', "$w/export/r8") + (Sessions $r8Synth))
        'done' | Out-File "$w/export-synth.done"
    }
    # 2. the teacher's export, R5's line
    if (-not (Test-Path "$w/export-teach.done")) {
        Step 'export-teach'
        Run 'export-teach' (@('dataset', 'degrade', '--bake', $store, '--plates', "$(& $MachinePaths fast_scratch)/h4/teacher-med", '--mode', 'stars',
            '--background', 'real', '--cells', '40', '--draws', '1', '--seed', '1',
            '--keep-nuclei', "$here/store-nuclei.tsv", '--extra-cells', "$here/store-cells.tsv", '--out', "$w/export/teach") + (Sessions $teach))
        'done' | Out-File "$w/export-teach.done"
    }
    # 3. the two roots: every earlier session folder by junction, a re-exported session's from its new export
    if (-not (Test-Path "$w/roots.done")) {
        Step 'roots'
        foreach ($r in @(@{ Root = "$w/synth"; Base = @("$synth32/tiles", "$r8/export/synth32r8/tiles"); New = @("$w/export/store/tiles", "$w/export/r8/tiles") },
                         @{ Root = "$w/teach"; Base = @("$teach1/tiles"); New = @("$w/export/teach/tiles") })) {
            New-Item -ItemType Directory -Force "$($r.Root)/tiles" | Out-Null
            $new = @{}
            foreach ($n in $r.New) { foreach ($d in Get-ChildItem -Directory $n) { $new[$d.Name] = $d.FullName } }
            foreach ($b in $r.Base) {
                foreach ($d in Get-ChildItem -Directory $b) {
                    $j = Join-Path "$($r.Root)/tiles" $d.Name
                    $target = if ($new.ContainsKey($d.Name)) { $new[$d.Name] } else { $d.FullName }
                    if (-not (Test-Path $j)) { New-Item -ItemType Junction -Path $j -Target $target | Out-Null }
                }
            }
        }
        Copy-Item "$teach1/plate-masks.rule" "$w/teach/plate-masks.rule"
        & python -I "$here/merge_manifests.py" "$w/synth" --base $synth32 "$r8/export/synth32r8" --replace "$w/export/store" "$w/export/r8" *>> $log
        if ($LASTEXITCODE -ne 0) { throw "merging the synthetic manifests exited $LASTEXITCODE" }
        & python -I "$here/merge_manifests.py" "$w/teach" --base $teach1 --replace "$w/export/teach" *>> $log
        if ($LASTEXITCODE -ne 0) { throw "merging the teacher's manifests exited $LASTEXITCODE" }
        # the nucleus cells of both bakes in one list (comment lines are skipped by every reader)
        Get-Content "$here/store-cells.tsv", "$here/r8-cells.tsv" | Set-Content "$w/nucleus-cells.tsv" -Encoding utf8NoBOM
        'done' | Out-File "$w/roots.done"
    }
    # 4. the caches, by the prepare lines R9c's were made with, the nucleus cells added after the seeded pick
    if (-not (Test-Path "$w/cache-synth.done")) {
        Step 'cache-synth'
        if ((Get-PSDrive ((& $MachinePaths scratch).Substring(0, 1))).Free / 1GB -lt 60) { throw "$((& $MachinePaths scratch).Substring(0, 2)) has under 60 GB free; the cache takes about 31" }
        # R8's prepare line word for word (no -I, as there), plus the two cell lists
        $p = Start-Process python -ArgumentList 'n2n_smoke.py', '--prepare', '--mono-as-rgb', '--root', "$w/synth", '--cache', $synthCache,
            '--train-from-list', "$r8/r8-train.txt", '--val-from-list', 'arms/r2-val.txt', '--cells-per-session', '40', '--val-cells-per-session', '40',
            '--exclude-cells', "$w/nucleus-cells.tsv", '--extra-cells', "$w/nucleus-cells.tsv" `
            -WorkingDirectory "$(& $MachinePaths experiments)/r7-run" -NoNewWindow -PassThru -Wait -RedirectStandardOutput "$w/prepare-synth.log" -RedirectStandardError "$w/prepare-synth.err.log"
        if ($p.ExitCode -ne 0) { throw "the synthetic prepare exited $($p.ExitCode)" }
        'done' | Out-File "$w/cache-synth.done"
    }
    if (-not (Test-Path "$w/cache-teach.done")) {
        Step 'cache-teach'
        if ((Get-PSDrive ((& $MachinePaths rounds).Substring(0, 1))).Free / 1GB -lt 78) { throw "$((& $MachinePaths rounds).Substring(0, 2)) has under 78 GB free; the cache takes about 27 and $((& $MachinePaths rounds).Substring(0, 2)) stays over its slow point" }
        # r5-prepare.ps1's line word for word, plus the two cell lists
        $p = Start-Process python -ArgumentList 'n2n_smoke.py', '--prepare', '--root', "$w/teach", '--cache', $teachCache,
            '--train-from-list', "$(& $MachinePaths experiments)/h4/train.txt", '--val-from-list', "$(& $MachinePaths experiments)/h4/val.txt", '--cells-per-session', '40', '--val-cells-per-session', '40',
            '--exclude-cells', "$w/nucleus-cells.tsv", '--extra-cells', "$w/nucleus-cells.tsv" `
            -WorkingDirectory "$(& $MachinePaths experiments)/r4hi-run" -NoNewWindow -PassThru -Wait -RedirectStandardOutput "$w/prepare-teach.log" -RedirectStandardError "$w/prepare-teach.err.log"
        if ($p.ExitCode -ne 0) { throw "the teacher's prepare exited $($p.ExitCode)" }
        'done' | Out-File "$w/cache-teach.done"
    }
    Say "done: $synthCache and $teachCache prepared; the run is the controller's (run.ps1 beside this file)"
}
catch {
    Say "FAILED: $_"
    throw
}
