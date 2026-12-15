# R11 (#2684): ../r10/export-synth.ps1 with one parameter more, -GiantAureole, --giant-aureole's value, which holds commas that
# -Extra would split (R11's first start, 2026-12-08 11:30: "Unrecognized command or argument '1.8'"). Nothing else changes.
# A star remover's training export (docs/plans/star-remover-training.md, R3): `tianwen dataset degrade --mode stars` over the
# training sessions in chunks of ten, with synth18's recipe (R3l's) and the arm's own options after it. Resumable: a chunk
# whose " <tag> exit 0" line is in export.log is skipped. Writes export.done at the end; stop it between chunks with
# export.stop in -Root, never by stopping the process.
#
# The recipe, written once here so every arm's export is this line plus its -Extra options:
#   --mode stars --shape warped --warp-sigma 0.5 --warp-sigma-drizzle 0 --cells 40 --draws 4 --seed 1
#   --background synthetic --steer 0.5,2,0.8,1 --nebula-knots --bright-knots-wide --stretch-from master
#   --star-beta-draw 0.3,1.3,6   (-BetaDraw: R3s's export gives it a fourth value, the channel spread)
# synth18 (R3l) is that line alone; synth20 (R3q) added --saturated-own-share --saturated-measured at "a measured saturated
# star's amplitude floor stands on its own sky"; R3r's export adds the same two at the fixed injector (the plan's R3q/R3r
# section). -Extra is split on commas (see below), so it takes flags and no option whose value holds a comma; such an option
# gets a parameter of its own, as -BetaDraw has. Record the binary's commit beside the export (-Bin's folder holds HEAD.txt when it was built for one): R3r's
# synth21 used bh-bin6, R3s's synth22 and R3t's synth23 bh-bin7, their commits' subjects in the plan.
#
# Since 2026-11-19 (#1786) the binary holds each session's noise level to its starless plate's reading by default. An arm that
# repeats a recipe of synth29 or earlier passes -Extra '--noise-as-recorded' (or exports from the frozen binary it used).
#
# Run DETACHED, with no window (from a PowerShell session: Start-Process pwsh -ArgumentList ... -NoNewWindow).
#   pwsh -NoProfile -File export-synth.ps1 -Root <rounds>/r3-train-synth21 -Name synth21 `
#        -Bin <scratch>/bh-bin6/tianwen.exe -Extra '--saturated-own-share','--saturated-measured'
param(
$MachinePaths = "$PSScriptRoot/../../../denoise/machine-paths.ps1"
    [Parameter(Mandatory)][string]$Root,
    [Parameter(Mandatory)][string]$Name,
    [Parameter(Mandatory)][string]$Bin,
    [string[]]$Extra = @(),
    # --star-beta-draw's value: share,low,high[,channel spread]. synth18 to synth21 drew 0.3,1.3,6.
    [string]$BetaDraw = '0.3,1.3,6',
    # --faint-stars' value, <floor>[,<cap>] (Synthetics S2): empty draws none. A parameter of its own because a cap puts a
    # comma in the value, which -Extra would split.
    [string]$FaintStars = '',
    # --giant-aureole's value, betaMin,betaMax,at3Min,at3Max (R11): empty passes none.
    [string]$GiantAureole = '',
    # --reflection-offset's value, min,max (R14): empty passes none. Its own parameter for the same reason as the two above.
    [string]$ReflectionOffset = '',
    [string]$Store = "$(& "$PSScriptRoot/../../../denoise/machine-paths.ps1" datasets)/2026-10-12-full",
    # The starless root the plates are read from (its plates/ and stats/ folders). Empty is the store's own. R4f's
    # export names a root whose plates went through plate_grain.py, with the store's side files beside them.
    [string]$PlatesRoot = '',
    # The 138 training sessions synth4 to synth20 were exported over, one session id per line.
    [string]$Sessions = (Join-Path $PSScriptRoot 'synth-sessions.txt'),
    [int]$Chunk = 10
)
$ErrorActionPreference = 'Stop'
$plates = if ($PlatesRoot) { $PlatesRoot } else { "$Store/starless" }
$out = "$Root/$Name"
$exportLog = "$Root/export.log"
$status = "$Root/export.status"
$log = "$Root/export-chain.log"
$stop = "$Root/export.stop"
$done = "$Root/export.done"
function Say([string]$what) { "$(Get-Date -Format o) $what" | Out-File $log -Append -Encoding utf8; "$what $(Get-Date -Format o)" | Out-File $status -Encoding utf8 }

New-Item -ItemType Directory -Force $Root | Out-Null
if (Test-Path $done) { return }
if (Test-Path $stop) { return }

try {
    if (-not (Test-Path $exportLog)) { New-Item -ItemType File $exportLog | Out-Null }
    # Through `pwsh -File` an array arrives as one comma-joined string, which the CLI refuses as one unknown option.
    $Extra = @($Extra | ForEach-Object { $_ -split ',' } | Where-Object { $_ })
    $list = @(Get-Content $Sessions | Where-Object { $_ })
    if ($list.Count -ne 138) { Say "FAILED: $($list.Count) sessions, the training set has 138"; return }
    "bin $Bin; beta draw $BetaDraw; faint stars $FaintStars; giant aureole $GiantAureole; reflection offset $ReflectionOffset; extra $($Extra -join ' '); plates $plates" | Out-File "$Root/export.recipe" -Encoding utf8

    $common = @('dataset', 'degrade', '--bake', "`"$Store`"", '--plates', "`"$plates`"", '--mode', 'stars', '--shape', 'warped',
        '--warp-sigma', '0.5', '--warp-sigma-drizzle', '0', '--cells', '40', '--draws', '4', '--seed', '1',
        '--background', 'synthetic', '--steer', '0.5,2,0.8,1', '--nebula-knots', '--bright-knots-wide', '--stretch-from', 'master',
        '--star-beta-draw', $BetaDraw) + $(if ($FaintStars) { @('--faint-stars', $FaintStars) } else { @() }) +
        $(if ($GiantAureole) { @('--giant-aureole', $GiantAureole) } else { @() }) +
        $(if ($ReflectionOffset) { @('--reflection-offset', $ReflectionOffset) } else { @() }) + $Extra + @('--out', "`"$out`"")
    for ($i = 0; $i -lt $list.Count; $i += $Chunk) {
        $tag = '{0}-{1:D3}' -f $Name, $i
        if (Select-String -Path $exportLog -SimpleMatch " $tag exit 0" -Quiet) { continue }
        if (Test-Path $stop) { Say "stopped before $tag"; return }
        $a = $common
        foreach ($s in $list[$i..([Math]::Min($i + $Chunk, $list.Count) - 1)]) { $a += '--session'; $a += "`"$s`"" }
        "$(Get-Date -Format o) $tag start" | Out-File $exportLog -Append -Encoding utf8
        Say "export $tag"
        $p = Start-Process -FilePath $Bin -ArgumentList $a -RedirectStandardOutput "$Root/export-$tag.log" `
            -RedirectStandardError "$Root/export-$tag.err.log" -NoNewWindow -PassThru
        $null = $p.Handle  # held, or ExitCode reads empty once the process is gone
        # Normal priority: a BelowNormal chunk starves on a busy machine.
        $p.WaitForExit()
        "$(Get-Date -Format o) $tag exit $($p.ExitCode)" | Out-File $exportLog -Append -Encoding utf8
        if ($p.ExitCode -ne 0) { Say "FAILED: export $tag exited $($p.ExitCode)"; New-Item -ItemType File $stop -Force | Out-Null; return }
    }
    "exported $(Get-Date -Format o)" | Out-File $done -Encoding utf8
    Say "done: $Name exported"
}
catch {
    Say "FAILED: $_"
    throw
}
