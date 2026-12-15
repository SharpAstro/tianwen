# R8's data chain after its bake (the plan's "R8, pre-registered 2026-12-03", PR #2639): the nine sessions' starless
# plates, their export by synth32's line and binary, one export root holding synth32's sessions and the nine, R8's
# training list, and the cache r2-synth32n by R7's trainer copy and R7's prepare line. Resumable: each step is skipped
# when its done-file exists. Nothing on D: is written (the export root joins synth32's session folders by junction);
# nothing is uploaded or launched here. Stop it between steps with <experiments>/r8/chain.stop.
#   Start-Process pwsh -ArgumentList '-NoProfile','-File','<experiments>/r8/chain.ps1' -NoNewWindow
$MachinePaths = "$env:TIANWEN_REPO/training/denoise/machine-paths.ps1"
$ErrorActionPreference = 'Stop'
$w = "$(& $MachinePaths scratch)/r8"
$log = "$(& $MachinePaths experiments)/r8/chain.log"
$stop = "$(& $MachinePaths experiments)/r8/chain.stop"
$build = "$(& $MachinePaths rounds)/bin-plates-1203/tianwen.exe"   # the bake's build
$bin12 = "$(& $MachinePaths rounds)/bh-bin12/tianwen.exe"          # synth32's export binary
$synth32 = "$(& $MachinePaths rounds)/r3-train-synth32/synth32"
$run = "$(& $MachinePaths experiments)/r7-run"                                         # R7's trainer copy, unchanged
$cache = "$(& $MachinePaths scratch)/r2-synth32n"
$repo = $env:TIANWEN_REPO
if (-not $repo) { throw 'set TIANWEN_REPO to the tianwen checkout root (retrain/README.md)' }
function Say([string]$what) { "$(Get-Date -Format o) $what" | Out-File $log -Append -Encoding utf8 }
function Step([string]$name) { if (Test-Path $stop) { Say "stopped before $name"; exit 0 }; Say "step $name" }

try {
    # 0. the bake must have ended well
    $deadline = (Get-Date).AddHours(48)
    while (-not (Select-String -Path "$(& $MachinePaths experiments)/r8/bake.log" -Pattern ' exit ' -Quiet)) {
        if ((Get-Date) -gt $deadline) { throw "the bake wrote no exit line in 48 hours ($(& $MachinePaths experiments)/r8/bake.log)" }
        if (Test-Path $stop) { Say 'stopped by the stop file while waiting for the bake'; exit 0 }
        Start-Sleep -Seconds 60
    }
    if (-not (Select-String -Path "$(& $MachinePaths experiments)/r8/bake.log" -Pattern ' exit 0$' -Quiet)) { throw "the bake did not exit 0 ($(& $MachinePaths experiments)/r8/bake.log)" }
    # The ids parsed as JSON (the manifest escapes "+" as +). A night with a meridian flip also holds its two halves
    # (|flip=a, |flip=b); the registration adds the nine whole-night masters, 40 cells each (360), so the halves are
    # left out: no plate is built for them and the export skips a session without a plate.
    $all = @(Get-Content "$w/bake/tiles-manifest.jsonl" | Where-Object { $_ } | ForEach-Object { ($_ | ConvertFrom-Json).SessionId } | Sort-Object -Unique)
    $sessions = @($all | Where-Object { $_ -notmatch '\|flip=[ab]$' })
    $halves = @($all | Where-Object { $_ -match '\|flip=[ab]$' })
    if ($sessions.Count -ne 9) { throw "the bake holds $($sessions.Count) whole-night sessions, nine expected: $($sessions -join '; ')" }
    foreach ($h in $halves) { if ($sessions -notcontains ($h -replace '\|flip=[ab]$', '')) { throw "flip half $h has no whole-night session" } }
    [System.IO.File]::WriteAllText("$w/r8-new-sessions.txt", ($sessions -join "`n") + "`n")
    [System.IO.File]::WriteAllText("$w/r8-flip-halves-left-out.txt", ($halves -join "`n") + "`n")
    Say "the bake: $($sessions.Count) whole-night sessions, $($halves.Count) flip halves left out"
    $masters = @(foreach ($s in $sessions) {
        $m = "$w/bake/session-masters/$($s.Replace('|', '_')).fits"
        if (-not (Test-Path -LiteralPath $m)) { throw "no master for $s ($m)" }
        $m
    })

    # 1. the starless plates (today's classical builder; the store skips a master it already holds)
    if (-not (Test-Path "$w/plates.done")) {
        Step 'plates'
        $pa = @('dataset', 'starless-plates', '-o', "$w/starless")
        foreach ($m in $masters) { $pa += '--masters'; $pa += $m }
        & $build @pa *> "$(& $MachinePaths experiments)/r8/plates.log"
        if ($LASTEXITCODE -ne 0) { throw "starless-plates exited $LASTEXITCODE" }
        'done' | Out-File "$w/plates.done"
    }

    # 2. the export, synth32's line (export-synth.ps1's recipe and synth32's -BetaDraw, -FaintStars and four extras)
    if (-not (Test-Path "$w/export.done")) {
        Step 'export'
        $a = @('dataset', 'degrade', '--bake', "$w/bake", '--plates', "$w/starless", '--mode', 'stars', '--shape', 'warped',
            '--warp-sigma', '0.5', '--warp-sigma-drizzle', '0', '--cells', '40', '--draws', '4', '--seed', '1',
            '--background', 'synthetic', '--steer', '0.5,2,0.8,1', '--nebula-knots', '--bright-knots-wide', '--stretch-from', 'master',
            '--star-beta-draw', '0.3,1.3,6,3', '--faint-stars', '3,1',
            '--saturated-own-share', '--saturated-measured', '--halo-over-plate', '--noise-as-recorded', '--out', "$w/export/synth32r8")
        foreach ($s in $sessions) { $a += '--session'; $a += $s }
        "$bin12 $($a -join ' ')" | Out-File "$w/export.command.txt" -Encoding utf8
        & $bin12 @a *> "$(& $MachinePaths experiments)/r8/export.log"
        if ($LASTEXITCODE -ne 0) { throw "the export exited $LASTEXITCODE" }
        $got = @(Get-Content "$w/export/synth32r8/tiles-manifest.jsonl" | Where-Object { $_ } | ForEach-Object { ($_ | ConvertFrom-Json).SessionId } | Sort-Object -Unique)
        if (Compare-Object $got $sessions) { throw "the export holds $($got.Count) sessions, not the nine: $($got -join '; ')" }
        Say "the export holds the nine"
        'done' | Out-File "$w/export.done"
    }

    # 3. one export root: synth32's session folders and the nine's, joined by junction; the three manifests concatenated
    if (-not (Test-Path "$w/root.done")) {
        Step 'root'
        $root = "$w/synth32n"
        New-Item -ItemType Directory -Force "$root/tiles" | Out-Null
        foreach ($src in @("$synth32/tiles", "$w/export/synth32r8/tiles")) {
            foreach ($d in Get-ChildItem -Directory $src) {
                $j = Join-Path "$root/tiles" $d.Name
                if (-not (Test-Path $j)) { New-Item -ItemType Junction -Path $j -Target $d.FullName | Out-Null }
            }
        }
        foreach ($f in 'tiles-manifest.jsonl', 'injections.jsonl', 'degradations.jsonl') {
            $parts = @("$synth32/$f", "$w/export/synth32r8/$f")
            $out = [System.IO.File]::Create("$root/$f")
            try {
                foreach ($p in $parts) {
                    # streamed: synth32's injections.jsonl is over 2 GB
                    $in = [System.IO.File]::OpenRead($p)
                    try {
                        $in.CopyTo($out, 8MB)
                        if ($in.Length -gt 0) {
                            $in.Seek(-1, [System.IO.SeekOrigin]::End) | Out-Null
                            if ($in.ReadByte() -ne 10) { $out.WriteByte(10) }
                        }
                    } finally { $in.Dispose() }
                }
            } finally { $out.Dispose() }
        }
        'done' | Out-File "$w/root.done"
    }

    # 4. R8's training list: R7's 125 less the Rosette's H-alpha (the owner, 2026-12-03), plus the nine
    $list = "$w/r8-train.txt"
    if (-not (Test-Path $list)) {
        $r7 = @(Get-Content "$repo/training/star-removal/retrain/r7/r7-train.txt" | Where-Object { $_ })
        $keep = @($r7 | Where-Object { $_ -ne 'ZWO-ASI183MM/Ha/Rosette-Nebula/2021-12-31|ZWO ASI183MM|Rosette 4min Ha|HydrogenAlpha' })
        if ($keep.Count -ne 124) { throw "R7's list less the Rosette has $($keep.Count) lines, 124 expected" }
        $all = @($keep + $sessions)
        if ($all.Count -ne 133) { throw "R8's list has $($all.Count) lines, 133 expected" }
        [System.IO.File]::WriteAllText($list, ($all -join "`n") + "`n")
    }

    # 5. the cache, R7's prepare line on R8's list
    if (-not (Test-Path "$w/cache.done")) {
        Step 'cache'
        $free = (Get-PSDrive ((& $MachinePaths scratch).Substring(0, 1))).Free / 1GB
        if ($free -lt 60) { throw "$((& $MachinePaths scratch).Substring(0, 2)) has $([int]$free) GB free; the cache takes about 31" }
        $p = Start-Process python -ArgumentList 'n2n_smoke.py', '--prepare', '--mono-as-rgb', '--root', "$w/synth32n", '--cache', $cache,
            '--train-from-list', $list, '--val-from-list', 'arms/r2-val.txt', '--cells-per-session', '40', '--val-cells-per-session', '40' `
            -WorkingDirectory $run -NoNewWindow -PassThru -Wait -RedirectStandardOutput "$(& $MachinePaths experiments)/r8/prepare.log" -RedirectStandardError "$(& $MachinePaths experiments)/r8/prepare.err.log"
        if ($p.ExitCode -ne 0) { throw "prepare exited $($p.ExitCode)" }
        'done' | Out-File "$w/cache.done"
    }
    Say 'done: the cache is prepared; next the cell check, then the upload (not here)'
}
catch {
    Say "FAILED: $_"
    throw
}
