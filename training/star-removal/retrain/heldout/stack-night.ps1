# Stacks one of the owner's unstacked E: nights (the owner, 2026-12-01: "do stack the unstacked nights, if you can make
# sense of the flats and stuff") as a held-out test master, never training. E: is read only (never written: the capture folder on it
# is the owner's); it has 9 GB free, so the night's frames are COPIED to a scratch root on D: beside hard links to the
# QHY294 library's matching darks and bias, stacked with the frozen CLI (bh-bin14), and the copies deleted afterwards
# (the originals stay on E:). -FlatFilter writes a FILTER card into the COPIED flats that lack one (09-10's flats carry
# none while that night's lights say 'IDAS D3 LPS'); the originals are untouched.
#   pwsh -NoProfile -File stack-night.ps1 -Name ngc1365-1017 -Lights <folder>/2026-10-17/LIGHT -Flats <folder>/2026-10-17/FLAT,<folder>/2026-10-17/DARK
param(
    [Parameter(Mandatory)][string]$Name,
    [Parameter(Mandatory)][string[]]$Lights,
    [string[]]$Flats = @(),
    [string]$FlatFilter = '',
    [string]$Dark = "$(& "$PSScriptRoot/../../../denoise/machine-paths.ps1" archive)/calibration/QHYCCD-QHY294C/DARK/2026-08-22-g1600-o20-t-5-e60s",
    [string]$Bias = "$(& "$PSScriptRoot/../../../denoise/machine-paths.ps1" archive)/calibration/QHYCCD-QHY294C/BIAS/2026-08-22-g1600-o20-t-5"
)
$MachinePaths = if ($env:TIANWEN_REPO) { "$env:TIANWEN_REPO/training/denoise/machine-paths.ps1" } else { "$PSScriptRoot/../../../denoise/machine-paths.ps1" }
$ErrorActionPreference = 'Stop'
$Lights = @($Lights | ForEach-Object { $_ -split ',' }); $Flats = @($Flats | ForEach-Object { $_ -split ',' })
$src = "$(& $MachinePaths rounds)/stack-src-$Name"; $out = "$(& $MachinePaths rounds)/stack-$Name"
$log = "$(& $MachinePaths experiments)/stack-e-nights/$Name.log"
function Say([string]$m) { "$(Get-Date -Format o) $m" | Add-Content $log }
$free = (Get-PSDrive ((& $MachinePaths rounds).Substring(0, 1))).Free / 1GB
if ($free -lt 60) { throw "$((& $MachinePaths rounds).Substring(0, 2)) has $([int]$free) GB free; a night's copy wants about 10 and the drive stays over 50" }
New-Item -ItemType Directory -Force $src, $out | Out-Null
Say "start $Name ($((& $MachinePaths rounds).Substring(0, 2)) $([int]$free) GB free)"
$i = 0
foreach ($d in $Lights + $Flats) {
    $i++; $dst = "$src/part$i-$(Split-Path $d -Leaf)"
    New-Item -ItemType Directory -Force $dst | Out-Null
    Get-ChildItem $d -File -Recurse -Filter '*.fit*' | ForEach-Object { Copy-Item $_.FullName (Join-Path $dst $_.Name) }
    Say "copied $((Get-ChildItem $dst -File).Count) from $d"
}
if ($FlatFilter) {
    $n = 0
    Get-ChildItem $src -Recurse -File -Filter '*.fit*' | ForEach-Object {
        $p = $_.FullName
        $t = & python -I -c "import sys; from astropy.io import fits; h=fits.getheader(sys.argv[1]); print(h.get('IMAGETYP',''), '|', h.get('FILTER') or '')" $p
        if ($t -match '^FLAT\s*\|\s*$') {
            & python -I -c "import sys; from astropy.io import fits; fits.setval(sys.argv[1], 'FILTER', value=sys.argv[2], comment='set from the night''s lights (copy only)')" $p $FlatFilter
            $n++
        }
    }
    Say "FILTER '$FlatFilter' written into $n copied flats that had none"
}
foreach ($pair in @(@('DARK', $Dark), @('BIAS', $Bias))) {
    $dst = "$src/library-$($pair[0])"; New-Item -ItemType Directory -Force $dst | Out-Null
    Get-ChildItem $pair[1] -File -Filter '*.fit*' | ForEach-Object { New-Item -ItemType HardLink -Path (Join-Path $dst $_.Name) -Target $_.FullName | Out-Null }
    Say "linked $((Get-ChildItem $dst -File).Count) library $($pair[0]) frames from $($pair[1])"
}
$p = Start-Process "$(& $MachinePaths rounds)/bh-bin14/tianwen.exe" -ArgumentList 'stack', $src, '-o', $out -NoNewWindow -PassThru -Wait `
    -RedirectStandardOutput "$out/stack.log" -RedirectStandardError "$out/stack.err"
Say "stack exited $($p.ExitCode)"
Select-String -Path "$out/stack.log" -Pattern '\[stack\] .*(matched|done)|no dark|no bias' | ForEach-Object { Say $_.Line.Trim() }
# The copies go; the hard-linked library frames are links into <archive> and are only unlinked.
Get-ChildItem $src -Directory | Where-Object Name -like 'part*' | Remove-Item -Recurse -Force
Get-ChildItem $src -Directory | Where-Object Name -like 'library-*' | ForEach-Object { Get-ChildItem $_.FullName -File | ForEach-Object { [System.IO.File]::Delete($_.FullName) }; [System.IO.Directory]::Delete($_.FullName) }
[System.IO.Directory]::Delete($src)
Say "copies removed; $((& $MachinePaths rounds).Substring(0, 2)) $([int]((Get-PSDrive ((& $MachinePaths rounds).Substring(0, 1))).Free / 1GB)) GB free; done"
