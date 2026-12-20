# R2a (docs/plans/star-remover-training.md, section 6, R2): the star remover's first training, on the R1 training
# export, the shipped denoiser's recipe (convmapb_s2's training line: L2 on the rim-masked tile, the 2-4 and 4-8 px
# DoG bands at 3, the stored per-pixel noise plane as the conditioning input, plateau schedule) regressing an injected
# draw onto its starless plate.
#
# WHAT THIS IS, AND IS NOT. Three arms from one export binary: random (the field profile, the training arm), gaussian
# (H2: the profile's shape) and at-site (H3's control: the stars put back where R0 took them out), three seeds each,
# interleaved so a stop leaves matched sets. It is NOT yet the plan's full recipe: the speckle teacher (a port of
# StarlessSpeckles with its parity fixture) and the stars plate's flux penalty (H5) are not written, so these models are
# taught L2 and bands alone and SCORED for speckles. Nothing here is read until R2's eval exists (completeness by flux bin,
# background under the injected footprints, speckles per band against their null, 1:1 spot checks); its predictions are
# registered in the plan with the eval, before any of these models is scored.
#
# DATA. <scratch>/r1-train/<arm> (run-r1-train.ps1 in <experiments>: 138 sessions asked, 136 written, 40 cells
# and 4 draws each). The trainer is 3-channel, so the 15 mono sessions drop out (H7). Split by NIGHT: arms\r2-train.txt
# (113) and arms\r2-val.txt (8 ids, 4 nights), the same names for every arm. --gate-every 0: the denoiser's selection gate
# keeps only a checkpoint that cuts the noise, which a remover must not do.
#
# Run DETACHED; read the status file, never the log. To stop it between stages or runs, create <experiments>\r2.stop; NEVER
# stop the process itself. Every stage is skipped when its output exists, so a re-launch resumes. An arm waits until its
# export's last chunk has exited 0 (<experiments>/r1-train.log), so this may start while the export still runs.
#   $s = (Resolve-Path .\run-r2.ps1).Path
#   Start-Process pwsh -ArgumentList '-NoProfile','-File',$s -WindowStyle Hidden
param(
    [string]$Export = "$(& "$PSScriptRoot/machine-paths.ps1" scratch)/r1-train",
    [string]$ExportLog = "$(& "$PSScriptRoot/machine-paths.ps1" experiments)/r1-train.log",
    [string]$LastChunk = '130',
    [string]$Scratch = (& "$PSScriptRoot/machine-paths.ps1" scratch),
    [string]$LogDir = (& "$PSScriptRoot/machine-paths.ps1" experiments),
    [string[]]$Arms = @('random', 'gaussian', 'at-site'),
    [int]$SeedCount = 3,
    [string]$Tag = 'r2',
    # Free space kept on the cache's drive after a cache is written (one arm's cache is about 27 GiB).
    [int]$ReserveGb = 15,
    # The plateau schedule's patience in evaluations (every 500 steps). R2a ran 4, which stopped runs at 21,000 to 51,500
    # of 60,000 steps; R2b runs 12 (docs/plans/star-remover-training.md, "R2b, pre-registered").
    [int]$Patience = 4,
    # A process to wait for before the first training (R2b waits for the E16c S4 bake: the owner's choice, 2026-10-05).
    [int]$AfterPid = 0,
    # The step cap. R2a and R2b ran 60,000, and every R2b run reached it still improving; R2c's convergence run raises it
    # so the plateau schedule, not the cap, ends the run ("R2c: convergence, pre-registered").
    [int]$Steps = 60000,
    # R2d's D4: leave the sky near the plate's own sources out of the loss (keep.u8 beside the cache: tianwen dataset
    # plate-masks over the export, then n2n_smoke.py --prepare-keep).
    [switch]$LossMask,
    # R2h: the first seed to run (seeds FirstSeed..FirstSeed+SeedCount-1), and a step whose weights are also saved
    # (n2n_smoke.py --snapshot-at; 0 saves none).
    [int]$FirstSeed = 0,
    [int]$SnapshotAt = 0,
    # R2j: weigh each channel's error by the inverse of its share of the noise (n2n_smoke.py --channel-noise).
    [switch]$ChannelNoise,
    # Write a resume checkpoint every N steps and continue from it when it exists (n2n_smoke.py --checkpoint-every,
    # --resume), so a reboot or a killed shell costs at most N steps; 0 (default) writes none. Changes nothing trained.
    [int]$CheckpointEvery = 0,
    # R2l: weigh the pixels where the star layer stands BrightSigma or more of the draw's own noise this many times
    # (n2n_smoke.py --bright-weight, --bright-sigma); 0 (default) keeps the plain objective.
    [double]$BrightWeight = 0,
    [double]$BrightSigma = 100,
    # #1362: add the speckle teacher (the one-sided penalty on the output's cores at the removed stars' sites, n2n_speckle.py) to
    # the objective, this many times (n2n_smoke.py --speckle-weight, --speckle-sigma: the star layer's floor, in the draw's own
    # noise sigma, for a site); 0 (default) leaves the run, its fingerprint and its steps as they were.
    [double]$SpeckleWeight = 0,
    [double]$SpeckleSigma = 100,
    # #1947: draw the training cells of the sessions listed in this file this many times as often (n2n_smoke.py
    # --oversample-sessions, --oversample-factor); 1 (default) leaves the run, its rng stream and its fingerprint as they were.
    [string]$OversampleSessions = '',
    [double]$OversampleFactor = 1,
    # R2n: how many times the U-Net halves the tile (n2n_smoke.py --levels; 2, the default, is every model before R2n) and
    # the cap on any level's channels (--max-ch; 0 is none).
    [int]$Levels = 2,
    [int]$MaxCh = 0,
    # R2o: train each sample in a random one of its 8 flips and turns (n2n_smoke.py --dihedral), and keep a running average
    # of the weights with this decay, saved as the output with the live weights beside it as _raw (--ema; 0 is none).
    [switch]$Dihedral,
    [double]$Ema = 0,
    # R2nc: hold each step's gradient norm to this many times the median of the last 200 (n2n_smoke.py --clip-grad; 0 is
    # none). R2p: regress each draw onto a teacher's output from n2n_teacher.py instead of the clean tile (--teacher).
    [double]$ClipGrad = 0,
    [string]$Teacher = '',
    # R2q: a second synthetic cache (the synthetic clusters, clusters-cache.sh) whose training cells join the draw by their share
    # of the input tiles, each regressing onto its own truth; the plateau stops on both caches' held-out objectives weighed by
    # that share (n2n_smoke.py --extra-cache).
    [string]$ExtraCache = ''
)
$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot
. "$PSScriptRoot/pilot-progress.ps1"

$status = Join-Path $LogDir "$Tag.status"
$log = Join-Path $LogDir "$Tag.log"
$stopFile = Join-Path $LogDir "$Tag.stop"
$PID | Out-File (Join-Path $LogDir "$Tag.pid") -Encoding ascii
# The status file and a pilot state line: state lines only here, since the trainer's own lines (passed through from its log by
# Invoke-PilotLogged) carry the numbers, and a reading is one line, the last wins.
function Set-Status([string]$what) { "running $(Get-Date -Format o): $what" | Out-File $status -Encoding utf8; if ($what -ne 'starting') { Write-PilotState $what } }
function Stop-Requested([string]$before) {
    if (Test-Path $stopFile) {
        "stop file present before $before; ending here" | Tee-Object -FilePath $log -Append
        "stopped $(Get-Date -Format o): before $before" | Out-File $status -Encoding utf8
        return $true
    }
    return $false
}
# An arm's export is complete once its last chunk exited 0; a chunk that exited otherwise stops the run.
function Export-Ready([string]$arm) {
    $lines = @(Get-Content $ExportLog | Select-String -SimpleMatch " $arm-")
    $bad = @($lines | Where-Object { $_.Line -match "$([regex]::Escape($arm))-\d+ exit (\d+)$" -and $Matches[1] -ne '0' })
    if ($bad) { throw "the $arm export has a failed chunk: $($bad[0].Line)" }
    return [bool]($lines | Where-Object { $_.Line.EndsWith("$arm-$LastChunk exit 0") })
}
Set-Status 'starting'

try {
    "$Tag at $(git -C $PSScriptRoot rev-parse --short HEAD), $(Get-Date -Format o), patience $Patience, cap $Steps, loss mask $LossMask, seeds from $FirstSeed, snapshot at $SnapshotAt, channel noise $ChannelNoise, checkpoint every $CheckpointEvery, bright weight $BrightWeight over $BrightSigma sigma, speckle weight $SpeckleWeight over $SpeckleSigma sigma, oversample $OversampleFactor of '$OversampleSessions', levels $Levels, channel cap $MaxCh, dihedral $Dihedral, ema $Ema, clip $ClipGrad, teacher '$Teacher', extra cache '$ExtraCache'" | Tee-Object -FilePath $log -Append
    while ($AfterPid -gt 0 -and (Get-Process -Id $AfterPid -ErrorAction SilentlyContinue)) {
        if (Stop-Requested "waiting for process $AfterPid") { return }
        Set-Status "waiting for process $AfterPid"
        Start-Sleep -Seconds 300
    }
    $draws = Select-String -Path n2n_smoke.py -SimpleMatch 'draws = int(meta.get("draws", SUBS_PER_CELL))' -Quiet
    if (-not $draws) { throw 'this n2n_smoke.py samples all eight sub slots; the 4-draw export needs the draws fix' }
    $snap = Join-Path $LogDir "scripts-$Tag"
    New-Item -ItemType Directory -Force $snap | Out-Null
    Copy-Item *.py, run-r2.ps1, arms\r2-train.txt, arms\r2-val.txt $snap -Force

    :seeds foreach ($seed in $FirstSeed..($FirstSeed + $SeedCount - 1)) {
        foreach ($arm in $Arms) {
            $cache = Join-Path $Scratch "r2-$arm"
            $name = "$($Tag)_$($arm -replace '-', '')_s$seed"
            if (Test-Path (Join-Path $cache "$name.pt")) { "train ${name}: present, skipped" | Tee-Object -FilePath $log -Append; continue }

            # The arm's export, waited for.
            while (-not (Export-Ready $arm)) {
                if (Stop-Requested "waiting for the $arm export") { return }
                Set-Status "waiting for the $arm export"
                Start-Sleep -Seconds 300
            }

            # The arm's cache, once.
            if (-not (Test-Path (Join-Path $cache 'meta.json'))) {
                if (Stop-Requested "prepare $arm") { return }
                $free = (Get-PSDrive ((Resolve-Path $Scratch).Drive.Name)).Free / 1GB
                if ($free -lt 27 + $ReserveGb) { throw "prepare ${arm}: $([int]$free) GB free on the cache's drive, under the 27 GB a cache takes plus the $ReserveGb kept" }
                Set-Status "prepare $arm"
                Invoke-PilotLogged -Log $log { & python n2n_smoke.py --prepare --root (Join-Path $Export $arm) --cache $cache --train-from-list arms\r2-train.txt `
                    --val-from-list arms\r2-val.txt --cells-per-session 40 --val-cells-per-session 40 }
                if ($LASTEXITCODE -ne 0) { throw "prepare $arm failed (exit $LASTEXITCODE)" }
                $meta = Get-Content (Join-Path $cache 'meta.json') -Raw | ConvertFrom-Json
                if ($meta.draws -ne 4 -or -not $meta.injected) { throw "the $arm cache holds $($meta.draws) draws, injected=$($meta.injected); expected 4 injected" }
            }

            if (Test-Path $stopFile) { "stop file present before $name" | Tee-Object -FilePath $log -Append; break seeds }
            Set-Status "train $name"
            "train $name $(Get-Date -Format o)" | Tee-Object -FilePath $log -Append
            # Built as an array element by element: an if-expression returning @('--loss-mask') unrolls to a string, and
            # splatting a string passes its characters one by one (the first R2d launch, 2026-10-07).
            $mask = [System.Collections.Generic.List[string]]::new()
            if ($LossMask) { $mask.Add('--loss-mask') }
            if ($SnapshotAt -gt 0) { $mask.Add('--snapshot-at'); $mask.Add("$SnapshotAt") }
            if ($ChannelNoise) { $mask.Add('--channel-noise') }
            if ($CheckpointEvery -gt 0) { $mask.Add('--checkpoint-every'); $mask.Add("$CheckpointEvery"); $mask.Add('--resume') }
            if ($BrightWeight -gt 0) {
                $mask.Add('--bright-weight'); $mask.Add($BrightWeight.ToString([cultureinfo]::InvariantCulture))
                $mask.Add('--bright-sigma'); $mask.Add($BrightSigma.ToString([cultureinfo]::InvariantCulture))
            }
            if ($SpeckleWeight -gt 0) {
                $mask.Add('--speckle-weight'); $mask.Add($SpeckleWeight.ToString([cultureinfo]::InvariantCulture))
                $mask.Add('--speckle-sigma'); $mask.Add($SpeckleSigma.ToString([cultureinfo]::InvariantCulture))
            }
            if ($Levels -ne 2) { $mask.Add('--levels'); $mask.Add("$Levels") }
            if ($MaxCh -gt 0) { $mask.Add('--max-ch'); $mask.Add("$MaxCh") }
            if ($Dihedral) { $mask.Add('--dihedral') }
            if ($Ema -gt 0) { $mask.Add('--ema'); $mask.Add($Ema.ToString([cultureinfo]::InvariantCulture)) }
            if ($ClipGrad -gt 0) { $mask.Add('--clip-grad'); $mask.Add($ClipGrad.ToString([cultureinfo]::InvariantCulture)) }
            if ($Teacher) { $mask.Add('--teacher'); $mask.Add($Teacher) }
            if ($ExtraCache) { $mask.Add('--extra-cache'); $mask.Add($ExtraCache) }
            if ($OversampleFactor -ne 1) {
                $mask.Add('--oversample-sessions'); $mask.Add($OversampleSessions)
                $mask.Add('--oversample-factor'); $mask.Add($OversampleFactor.ToString([cultureinfo]::InvariantCulture))
            }
            Invoke-PilotLogged -Log $log { & python n2n_smoke.py --train --cache $cache --synthetic --loss l2 --upsample --cond-map `
                --band-loss 3 --band-scales "2,4 4,8" --base 32 --schedule plateau --steps $Steps `
                --val-every 500 --patience $Patience --max-decays 4 --min-improve 0.001 --gate-every 0 `
                --seed $seed --out "$name.pt" @mask }
            if ($LASTEXITCODE -ne 0) { throw "train $name failed (exit $LASTEXITCODE)" }
            "train $name done $(Get-Date -Format o)" | Tee-Object -FilePath $log -Append
        }
    }
    "done $(Get-Date -Format o)" | Out-File $status -Encoding utf8
}
catch {
    "failed $(Get-Date -Format o): $_" | Out-File $status -Encoding utf8
    "FAILED: $_" | Tee-Object -FilePath $log -Append
    throw
}
