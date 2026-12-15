# Where this machine keeps things: prints the folder for a key, from the settings file (issue #2777).
#   [string]$Scratch = (& "$PSScriptRoot/machine-paths.ps1" scratch)
# As a parameter default it stops the calling script (exit 1) when nothing is stated, and a value given on the
# command line skips it. The order, the file and the messages are machine_paths.py's: the variable TIANWEN_ plus
# the key in upper snake case, else the key in <home>/.tianwen/machine-paths.local.json (or the file
# TIANWEN_MACHINE_PATHS names), else a throw naming the key, the file and the variable. The value is returned as
# written. Keys starting with an underscore are comments.
param([Parameter(Mandatory = $true)][string]$Key)
$ErrorActionPreference = 'Stop'

$variable = 'TIANWEN_' + $Key.ToUpperInvariant()
$file = if ($env:TIANWEN_MACHINE_PATHS) { $env:TIANWEN_MACHINE_PATHS } else { Join-Path $HOME '.tianwen/machine-paths.local.json' }

function Stop-NoValue([string]$why) {
    throw "machine-paths: no value for '$Key': $why. Set the variable $variable, or put `"$Key`" in the settings file $file (the file is named by TIANWEN_MACHINE_PATHS, else it is <home>/.tianwen/machine-paths.local.json; see machine-paths.example.json)."
}

$fromVariable = [Environment]::GetEnvironmentVariable($variable)
if ($fromVariable) { return $fromVariable }
if ($Key.StartsWith('_')) { Stop-NoValue 'a key starting with an underscore is a comment' }
if (-not (Test-Path -LiteralPath $file -PathType Leaf)) { Stop-NoValue 'the settings file does not exist' }
try { $settings = Get-Content -LiteralPath $file -Raw -Encoding UTF8 | ConvertFrom-Json }
catch { Stop-NoValue "the settings file cannot be read ($($_.Exception.Message))" }
$property = if ($settings) { $settings.PSObject.Properties[$Key] } else { $null }
if (-not $property -or $property.Value -isnot [string] -or -not $property.Value) { Stop-NoValue 'the settings file does not hold it' }
return $property.Value
