# R22: omega Cen out of the teacher half too, on the R14 s0 start (registered on its issue; the owner's standing permission).
#   R21 removed omega Cen 2026-02-20 from the synthetic half only; its 40 real cells stayed in R18's teacher half. R22 trains
#   R21's four arms again with R18's teacher less omega Cen's cells, so each R22 arm has an R21 twin (same synthetic cache,
#   same seed, same start):  r22n_s0 / r22n_s1 (R21's cache-none)   r22h_s0 / r22h_s1 (R21's cache-half).
# Steps (each skipped when its done file exists; stop between steps with ./stop; log ./chain.log, status ./status.txt):
#   1. the teacher cache: R18's teacher root packed again by R16's frozen trainer with R18's prepare line but R18's 15
#      teacher sessions less omega Cen (teacher-sessions.txt, 14); its mask by R18's frozen verb with R18's lists; both
#      checked against R18's to the byte (verify_teach.py);
#   2. a 40-step smoke of each arm's exact training line through the GPU lock;
#   3. waits for ./train.go, then r22n_s0, r22h_s0, r22n_s1, r22h_s1 through the GPU lock.
#   Start-Process pwsh -NoNewWindow -ArgumentList '-NoProfile','-File','<rounds>/r22/chain.ps1'
$MachinePaths = "$PSScriptRoot/../../../denoise/machine-paths.ps1"
$MachinePaths = "$PSScriptRoot/../../../denoise/machine-paths.ps1"
$ErrorActionPreference = 'Stop'
$T = "$(& $MachinePaths rounds)/r22"
$R21 = "$(& $MachinePaths rounds)/r21"
$R18 = "$(& $MachinePaths rounds)/r18"
$R16 = "$(& $MachinePaths rounds)/r16/test"
$trainer = "$R16/trainer/denoise"
$log = "$T/chain.log"
$exe = "$R18/bin/tianwen.exe"
$nuc = "$(& $MachinePaths experiments)/r10/nuclei"
$ellipses = "$(& $MachinePaths scratch)/r14-teach-masks/ellipses.tsv"
$quantile = '1e-5'
$teachRoot = "$R18/teach"
$teachCache = "$T/cache-teach"
$teachKeep = "$T/teach.keep.u8"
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
function Quote([string[]]$a) { $a | ForEach-Object { if ($_ -match '[ |+]') { "`"$_`"" } else { $_ } } }
function RunExe([string[]]$a, [string]$name) {
    "$exe $($a -join ' ')" | Out-File "$T/$name.command.txt" -Encoding utf8
    $p = Start-Process $exe -ArgumentList (Quote $a) -NoNewWindow -PassThru -Wait -RedirectStandardOutput "$T/$name.log" -RedirectStandardError "$T/$name.err.log"
    if ($p.ExitCode -ne 0) { throw "$name exited $($p.ExitCode) (see $T/$name.err.log)" }
}
# R19's CheckAndStretch (r19/chain.ps1), unchanged but for its arguments.
function CheckAndStretch([string]$rootDir, [string]$cacheDir) {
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
"@ $rootDir $quantile $cacheDir
    if ($LASTEXITCODE -ne 0) { throw "the root or cache is wrong ($cacheDir): $check" }
    $m = Get-Content "$cacheDir/meta.json" -Raw | ConvertFrom-Json -AsHashtable
    $m['stretch_well_covered'] = $true; $m['stretch_black_point_quantile'] = [double]$quantile
    [System.IO.File]::WriteAllText("$cacheDir/meta.json", ($m | ConvertTo-Json -Depth 20))
    Say "cache $(Split-Path $cacheDir -Leaf): $check"
}
$env:TEMP = "$T/tmp"; $env:TMP = "$T/tmp"; New-Item -ItemType Directory -Force "$T/tmp" | Out-Null
try {
    if ((Get-Content "$R18/bin/HEAD.txt" -Raw) -notmatch '^main at 12c1a3af7') { throw "R18's frozen binary is not main at 12c1a3af7" }
    foreach ($f in @("$teachRoot/degradations.jsonl", "$R18/nucleus-cells-teach.tsv", "$R18/exclude.tsv", "$R18/teach.keep.u8", "$T/teacher-sessions.txt",
            "$R21/cache-none.done", "$R21/cache-half.done", "$(& $MachinePaths experiments)/r14/r14_s0.pt", $ellipses, "$nuc/store-nuclei.tsv", "$nuc/r8-nuclei.tsv")) {
        if (-not (Test-Path $f)) { throw "missing input $f" }
    }
    $ts = @(Get-Content "$T/teacher-sessions.txt" | Where-Object { $_ })
    if ($ts.Count -ne 14 -or @($ts | Where-Object { $_ -like '*Omega-Cen-Cluster/2026-02-20*' }).Count -ne 0) { throw "teacher-sessions.txt must hold R18's 14 other sessions" }

    # 1. the teacher cache and its mask
    if (-not (Test-Path "$T/cache-teach.done")) {
        Step 'teacher cache'
        Free ((& $MachinePaths rounds).Substring(0, 1)) 15 'the teacher cache'
        if (Test-Path $teachCache) { Remove-Item -LiteralPath $teachCache -Recurse -Force }
        $p = Start-Process python -ArgumentList 'n2n_smoke.py', '--prepare', '--root', $teachRoot, '--cache', $teachCache,
            '--train-from-list', "$T/teacher-sessions.txt", '--val-sessions', '0', '--cells-per-session', '40',
            '--exclude-cells', "$R18/nucleus-cells-teach.tsv", '--extra-cells', "$R18/nucleus-cells-teach.tsv" `
            -WorkingDirectory $trainer -NoNewWindow -PassThru -Wait -RedirectStandardOutput "$T/prepare-teach.log" -RedirectStandardError "$T/prepare-teach.err.log"
        if ($p.ExitCode -ne 0) { throw "the teacher's prepare exited $($p.ExitCode) (see $T/prepare-teach.err.log)" }
        CheckAndStretch $teachRoot $teachCache
        'done' | Out-File "$T/cache-teach.done"
    }
    if (-not (Test-Path "$T/mask.done")) {
        Step 'teacher mask'
        RunExe @('dataset', 'teacher-mask', '--cache', $teachCache, '--ellipses', $ellipses, '--nuclei', "$nuc/store-nuclei.tsv", "$nuc/r8-nuclei.tsv",
            '--big-star-export', $teachRoot, '--exclude', "$R18/exclude.tsv", '--out', $teachKeep) 'mask'
        Say "teacher mask: $((Get-Content "$T/mask.log" | Select-Object -Last 2) -join ' | ')"
        $p = Start-Process python -ArgumentList '-I', "$T/verify_teach.py", $teachCache, $teachKeep -NoNewWindow -PassThru -Wait `
            -RedirectStandardOutput "$T/verify-teach.log" -RedirectStandardError "$T/verify-teach.err.log"
        if ($p.ExitCode -ne 0) { throw "the teacher cache or mask is not R18's less omega Cen (see $T/verify-teach.log and .err.log)" }
        Say "teacher verified: $((Get-Content "$T/verify-teach.log") -join ' | ')"
        'done' | Out-File "$T/mask.done"
    }

    # 2. the arms' lines (R21's to the option but for the teacher cache and mask) and their smokes
    $base = @('--train', '--synthetic', '--loss', 'l2', '--upsample', '--cond-map', '--band-loss', '3',
        '--band-scales', '2,4 4,8', '--base', '32', '--schedule', 'plateau', '--steps', '480000', '--val-every', '500', '--patience', '24',
        '--max-decays', '4', '--min-improve', '0.001', '--gate-every', '0', '--seed', '0', '--checkpoint-every', '2000', '--resume',
        '--levels', '4', '--max-ch', '384', '--base', '48', '--clip-grad', '8',
        '--schedule-on', 'main', '--grey-share', '0.33',
        '--schedule', 'cosine', '--steps', '30000', '--lr', '5e-5',
        '--ground-weight', '3', '--ground-sigma', '5', '--undershoot-weight', '3e-5', '--coarse-loss', '3', '--steps', '6000',
        '--extra-loss-mask')
    $cat = @('--catalogue', '--catalogue-blank', '0.2', '--catalogue-lr', '1e-3')
    $arms = @(
        @{ Name = 'r22n_s0'; Cache = "$R21/cache-none"; Seed = '0' },
        @{ Name = 'r22h_s0'; Cache = "$R21/cache-half"; Seed = '0' },
        @{ Name = 'r22n_s1'; Cache = "$R21/cache-none"; Seed = '1' },
        @{ Name = 'r22h_s1'; Cache = "$R21/cache-half"; Seed = '1' })
    $init = "$(& $MachinePaths experiments)/r14/r14_s0.pt"
    foreach ($r in $arms) {
        if (Test-Path "$T/smoke-$($r.Name).done") { continue }
        Step "smoke $($r.Name)"
        $line = $base + @('--extra-keep', $teachKeep, '--cache', $r.Cache, '--extra-cache', $teachCache) + @('--seed', $r.Seed, '--init-from', $init) + $cat + @('--steps', '40', '--val-every', '20')
        Push-Location $trainer
        try { & pwsh -NoProfile -File "$(& $MachinePaths experiments)/gpu-run.ps1" python n2n_smoke.py @line --out "$($r.Name)_smoke.pt" *>> "$T/smoke-$($r.Name).log" }
        finally { Pop-Location }
        if ($LASTEXITCODE -ne 0) { throw "the $($r.Name) smoke failed (exit $LASTEXITCODE, see $T/smoke-$($r.Name).log)" }
        $s = Get-Content "$T/smoke-$($r.Name).log" -Raw
        if ($s -notmatch 'catalogue ON' -or $s -notmatch 'step\s+40/40' -or $s -match 'nan|inf ') { throw "the $($r.Name) smoke log lacks the catalogue line or step 40, or shows a non-finite loss" }
        if ($s -notmatch 'extra cache ON: 579 training cells') { throw "the $($r.Name) smoke did not train on the 579-cell teacher cache" }
        Say "smoke $($r.Name): $((Select-String -Path "$T/smoke-$($r.Name).log" -Pattern 'step\s+40/40' | Select-Object -Last 1).Line.Trim())"
        'done' | Out-File "$T/smoke-$($r.Name).done"
    }
    Say 'ready: the four smokes done; the arms wait for train.go'

    # 3. train.go, then the arms
    WaitFor "$T/train.go" "train.go"
    foreach ($r in $arms) {
        if (Test-Path "$T/$($r.Name).pt") { continue }
        Step "train $($r.Name)"
        $line = $base + @('--extra-keep', $teachKeep, '--cache', $r.Cache, '--extra-cache', $teachCache) + @('--seed', $r.Seed, '--init-from', $init) + $cat
        Push-Location $trainer
        try { & pwsh -NoProfile -File "$(& $MachinePaths experiments)/gpu-run.ps1" python n2n_smoke.py @line --out "$($r.Name).pt" *>> "$T/$($r.Name).log" }
        finally { Pop-Location }
        if ($LASTEXITCODE -ne 0) { throw "train $($r.Name) failed (exit $LASTEXITCODE)" }
        Copy-Item -Force "$($r.Cache)/$($r.Name).pt" "$T/"
        Say "trained $($r.Name)"
    }
    Say 'done: the four arms trained; next the scoring (score/r22-score.ps1, plates on E:)'
}
catch {
    Say "FAILED: $_"
    throw
}
