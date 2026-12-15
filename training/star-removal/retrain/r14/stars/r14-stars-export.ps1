param([Parameter(Mandatory)][string]$Out, [string[]]$More = @(), [string]$GiantShare = '0', [string]$ReflectionShare = '0.1',
$MachinePaths = "$PSScriptRoot/../../../../denoise/machine-paths.ps1"
  [Parameter(Mandatory)][string]$Bin)
$MachinePaths = "$PSScriptRoot/../../../../denoise/machine-paths.ps1"
# One session (Running Chicken 2026-02-20, a training session) with R13's recipe word for word, through the build $Bin names
# (mandatory: the build of the branch that made the record is not in this repo; main's serves the identity check), at below-normal priority; $More adds R14's options.
$bin = $Bin
$n = "$(& $MachinePaths experiments)/r10/nuclei"
$a = @('dataset', 'degrade', '--bake', "$(& $MachinePaths datasets)/2026-10-12-full", '--plates', "$(& $MachinePaths datasets)/2026-10-12-full/starless", '--mode', 'stars', '--shape', 'warped',
  '--warp-sigma', '0.5', '--warp-sigma-drizzle', '0', '--cells', '40', '--draws', '4', '--seed', '1',
  '--background', 'synthetic', '--steer', '0.5,2,0.8,1', '--nebula-knots', '--bright-knots-wide', '--stretch-from', 'master',
  '--star-beta-draw', '0.3,1.3,6,3', '--faint-stars', '3,1', '--giant-aureole', '1.0,1.8,0.001,0.02',
  '--saturated-own-share', '--saturated-measured', '--halo-over-plate', '--noise-as-recorded',
  '--giant-stars', $GiantShare, '--reflection-nebulae', $ReflectionShare, '--kept-cores', '--burnt-cores', '0.35',
  '--keep-nuclei', "$n/store-nuclei.tsv", '--extra-cells', "$n/store-cells.tsv",
  '--stretch-well-covered', '--black-point-quantile', '1e-5') + $More + @('--out', $Out,
  '--session', 'QHYCCD-QHY294C/IDAS-LPS-D3/Running-Chicken-Nebula/2026-02-20|QHY294PROC|Running Chicken Nebula|IDAS LPS D3')
if (Test-Path $Out) { throw "$Out exists" }
New-Item -ItemType Directory -Force (Split-Path $Out) | Out-Null
$t = Get-Date
$p = Start-Process $bin -ArgumentList ($a | ForEach-Object { if ($_ -match '[ |+]') { "`"$_`"" } else { $_ } }) -NoNewWindow -PassThru `
  -RedirectStandardOutput "$Out.log" -RedirectStandardError "$Out.err.log"
$p.PriorityClass = 'BelowNormal'
$p.WaitForExit()
"exit $($p.ExitCode) in $([int]((Get-Date) - $t).TotalSeconds) s"
