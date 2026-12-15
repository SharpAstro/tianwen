# R21 (draft, NOT registered, NOT trained): omega Cen 2026-02-20's draws by dose, on the R14 s0 start (proposed on #2766).
#   R20 found lambda Cen follows the start weights (R14 s0 arms take it out, R14 s1 arms do not), but the R14 s0 pair misses
#   the colour question (23.50 vs 22.8) and r20a Antares. Hypothesis: omega Cen's draws (the same night and telescope as
#   lambda Cen) both teach the burnt core and cost the colour question. R21 trains four arms from R14 s0 on r19tea's recipe:
#     r21n_s0, r21n_s1: no omega Cen draws (seeds 0, 1)      r21h_s0, r21h_s1: half of them, 20 of its 40 cells (seeds 0, 1)
#   beside r19tea_s0 and r20a (all of them; seeds 0, 1), trained already.
#   Recipe: r19tea's to the option (R19's root-tea: R17's synthetic root plus omega Cen; R18's teacher cache and mask), R16's
#   frozen trainer, 6,000 steps, the catalogue on; only the synthetic cache differs (make_lists.py, verify_caches.py).
# Steps (each skipped when its done file exists; stop between steps with ./stop; log ./chain.log, status ./status.txt):
#   1. the two caches from R19's root (n2n_smoke.py --prepare, R19's line but for the train list and the exclusions), each
#      checked against cache-tea to the byte (verify_caches.py);
#   2. a 40-step smoke of each arm's exact training line through the GPU lock;
#   3. waits for ./train.go (the owner's word), then r21n_s0, r21h_s0, r21n_s1, r21h_s1 through the GPU lock.
#   Start-Process pwsh -NoNewWindow -ArgumentList '-NoProfile','-File','<rounds>/r21/chain.ps1'
$MachinePaths = "$PSScriptRoot/../../../denoise/machine-paths.ps1"
$MachinePaths = "$PSScriptRoot/../../../denoise/machine-paths.ps1"
$ErrorActionPreference = 'Stop'
$T = "$(& $MachinePaths rounds)/r21"
$R19 = "$(& $MachinePaths rounds)/r19"
$R18 = "$(& $MachinePaths rounds)/r18"
$R16 = "$(& $MachinePaths rounds)/r16/test"
$trainer = "$R16/trainer/denoise"
$log = "$T/chain.log"
$root = "$R19/root-tea"
$teaTeachCache = "$R18/cache-teach"
$teaKeep = "$R18/teach.keep.u8"
$quantile = '1e-5'
$nucleus = "$R19/nucleus-cells-root-tea.tsv"
$doses = @(
    @{ Dose = 'none'; Cache = "$T/cache-none"; List = "$T/sessions-none.txt"; Exclude = $nucleus },
    @{ Dose = 'half'; Cache = "$T/cache-half"; List = "$T/sessions-half.txt"; Exclude = "$T/exclude-half.tsv" })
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
# R19's CheckAndStretch (r19/chain.ps1), unchanged: the root's rows carry R19's stretch, the cache its catalogue; the cache's
# meta then records the stretch as R19's did.
function CheckAndStretch([string]$cacheDir) {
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
"@ $root $quantile $cacheDir
    if ($LASTEXITCODE -ne 0) { throw "the root or cache is wrong ($cacheDir): $check" }
    $m = Get-Content "$cacheDir/meta.json" -Raw | ConvertFrom-Json -AsHashtable
    $m['stretch_well_covered'] = $true; $m['stretch_black_point_quantile'] = [double]$quantile
    [System.IO.File]::WriteAllText("$cacheDir/meta.json", ($m | ConvertTo-Json -Depth 20))
    Say "cache $(Split-Path $cacheDir -Leaf): $check"
}
$env:TEMP = "$T/tmp"; $env:TMP = "$T/tmp"; New-Item -ItemType Directory -Force "$T/tmp" | Out-Null
try {
    foreach ($f in @("$root/degradations.jsonl", "$R19/root-tea.done", "$R19/cache-tea/meta.json", $teaKeep, $nucleus, "$(& $MachinePaths experiments)/r14/r14_s0.pt",
            "$T/sessions-none.txt", "$T/sessions-half.txt", "$T/exclude-half.tsv", "$T/omega-half-kept.tsv")) {
        if (-not (Test-Path $f)) { throw "missing input $f" }
    }
    if (-not (Test-Path $teaTeachCache)) { throw "missing input folder $teaTeachCache" }

    # 1. the caches
    foreach ($d in $doses) {
        if (Test-Path "$T/cache-$($d.Dose).done") { continue }
        Step "cache $($d.Dose)"
        Free ((& $MachinePaths rounds).Substring(0, 1)) 20 "the $($d.Dose) cache"
        if (Test-Path $d.Cache) { Remove-Item -LiteralPath $d.Cache -Recurse -Force }
        $p = Start-Process python -ArgumentList 'n2n_smoke.py', '--prepare', '--mono-as-rgb', '--root', $root, '--cache', $d.Cache,
            '--train-from-list', $d.List, '--val-sessions', '0', '--cells-per-session', '40',
            '--exclude-cells', $d.Exclude, '--extra-cells', $nucleus `
            -WorkingDirectory $trainer -NoNewWindow -PassThru -Wait -RedirectStandardOutput "$T/prepare-$($d.Dose).log" -RedirectStandardError "$T/prepare-$($d.Dose).err.log"
        if ($p.ExitCode -ne 0) { throw "the $($d.Dose) prepare exited $($p.ExitCode) (see $T/prepare-$($d.Dose).err.log)" }
        CheckAndStretch $d.Cache
        $p = Start-Process python -ArgumentList '-I', "$T/verify_caches.py", $d.Cache, $d.Dose -NoNewWindow -PassThru -Wait `
            -RedirectStandardOutput "$T/verify-$($d.Dose).log" -RedirectStandardError "$T/verify-$($d.Dose).err.log"
        if ($p.ExitCode -ne 0) { throw "the $($d.Dose) cache is not cache-tea less the cells it should lack (see $T/verify-$($d.Dose).log and .err.log)" }
        Say "cache $($d.Dose) verified: $((Get-Content "$T/verify-$($d.Dose).log") -join ' | ')"
        'done' | Out-File "$T/cache-$($d.Dose).done"
    }

    # 2. the arms' lines (R20's to the option but for the cache) and their smokes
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
        @{ Name = 'r21n_s0'; Cache = "$T/cache-none"; Seed = '0' },
        @{ Name = 'r21h_s0'; Cache = "$T/cache-half"; Seed = '0' },
        @{ Name = 'r21n_s1'; Cache = "$T/cache-none"; Seed = '1' },
        @{ Name = 'r21h_s1'; Cache = "$T/cache-half"; Seed = '1' })
    $init = "$(& $MachinePaths experiments)/r14/r14_s0.pt"
    foreach ($r in $arms) {
        if (Test-Path "$T/smoke-$($r.Name).done") { continue }
        Step "smoke $($r.Name)"
        $line = $base + @('--extra-keep', $teaKeep, '--cache', $r.Cache, '--extra-cache', $teaTeachCache) + @('--seed', $r.Seed, '--init-from', $init) + $cat + @('--steps', '40', '--val-every', '20')
        Push-Location $trainer
        try { & pwsh -NoProfile -File "$(& $MachinePaths experiments)/gpu-run.ps1" python n2n_smoke.py @line --out "$($r.Name)_smoke.pt" *>> "$T/smoke-$($r.Name).log" }
        finally { Pop-Location }
        if ($LASTEXITCODE -ne 0) { throw "the $($r.Name) smoke failed (exit $LASTEXITCODE, see $T/smoke-$($r.Name).log)" }
        $s = Get-Content "$T/smoke-$($r.Name).log" -Raw
        if ($s -notmatch 'catalogue ON' -or $s -notmatch 'step\s+40/40' -or $s -match 'nan|inf ') { throw "the $($r.Name) smoke log lacks the catalogue line or step 40, or shows a non-finite loss" }
        Say "smoke $($r.Name): $((Select-String -Path "$T/smoke-$($r.Name).log" -Pattern 'step\s+40/40' | Select-Object -Last 1).Line.Trim())"
        'done' | Out-File "$T/smoke-$($r.Name).done"
    }
    Say 'ready: the four smokes done; the arms wait for the owner''s word (train.go)'

    # 3. the owner's word, then the arms
    WaitFor "$T/train.go" "the owner's word to train"
    foreach ($r in $arms) {
        if (Test-Path "$T/$($r.Name).pt") { continue }
        Step "train $($r.Name)"
        $line = $base + @('--extra-keep', $teaKeep, '--cache', $r.Cache, '--extra-cache', $teaTeachCache) + @('--seed', $r.Seed, '--init-from', $init) + $cat
        Push-Location $trainer
        try { & pwsh -NoProfile -File "$(& $MachinePaths experiments)/gpu-run.ps1" python n2n_smoke.py @line --out "$($r.Name).pt" *>> "$T/$($r.Name).log" }
        finally { Pop-Location }
        if ($LASTEXITCODE -ne 0) { throw "train $($r.Name) failed (exit $LASTEXITCODE)" }
        Copy-Item -Force "$($r.Cache)/$($r.Name).pt" "$T/"
        Say "trained $($r.Name)"
    }
    Say 'done: the four arms trained; next the scoring (score/r21-score.ps1, plates on E:)'
}
catch {
    Say "FAILED: $_"
    throw
}
