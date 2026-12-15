# Where this machine keeps things: prints the folder for a key, from the settings file (issue #2777).
#   [string]$Scratch = (& "$PSScriptRoot/machine-paths.ps1" scratch)
# As a parameter default it stops the calling script (exit 1) when nothing is stated, and a value given on the
# command line skips it. The order, the file and the messages are machine_paths.py's: the variable TIANWEN_ plus
# the key in upper snake case, else the key in machine-paths.json in TianWen's data folder (or the file
# TIANWEN_MACHINE_PATHS names), else a throw naming the key, the file and the variable. The value is returned as
# written. Keys are matched by case, as in the other two readers. Keys starting with an underscore are comments.
param([Parameter(Mandatory = $true)][string]$Key)
$ErrorActionPreference = 'Stop'

$variable = 'TIANWEN_' + $Key.ToUpperInvariant()

# TianWen's data folder, by the rule of TianWenDataRoot in the apps (machine_paths.py data_root is the same rule):
# the folder TIANWEN_DATA_ROOT names (not blank), else TianWen in the per-user data folder.
function Get-DataRoot {
    $named = $env:TIANWEN_DATA_ROOT
    if ($named -and $named.Trim()) { return [System.IO.Path]::GetFullPath($named) }
    if ($IsWindows -or $PSVersionTable.PSEdition -eq 'Desktop') {
        $base = if ($env:LOCALAPPDATA) { $env:LOCALAPPDATA } else { Join-Path $HOME 'AppData/Local' }
    }
    elseif ($IsMacOS) { $base = Join-Path $HOME 'Library/Application Support' }
    else { $base = if ($env:XDG_DATA_HOME) { $env:XDG_DATA_HOME } else { Join-Path $HOME '.local/share' } }
    return Join-Path $base 'TianWen'
}

$file = if ($env:TIANWEN_MACHINE_PATHS) { $env:TIANWEN_MACHINE_PATHS } else { Join-Path (Get-DataRoot) 'machine-paths.json' }

function Stop-NoValue([string]$why) {
    throw "machine-paths: no value for '$Key': $why. Set the variable $variable, or put `"$Key`" in the settings file $file (the file is named by TIANWEN_MACHINE_PATHS, else it is machine-paths.json in TianWen's data folder; see machine-paths.example.json)."
}

$fromVariable = [Environment]::GetEnvironmentVariable($variable)
if ($fromVariable) { return $fromVariable }
if ($Key.StartsWith('_')) { Stop-NoValue 'a key starting with an underscore is a comment' }
if (-not (Test-Path -LiteralPath $file -PathType Leaf)) { Stop-NoValue 'the settings file does not exist' }
# As a hashtable where the shell can (not Windows PowerShell 5.1): the default object refuses a file whose keys
# differ only by case. The key is compared with -ceq because a property or hashtable lookup may ignore case.
$asTable = if ($PSVersionTable.PSEdition -eq 'Desktop') { @{} } else { @{ AsHashtable = $true } }
try { $settings = Get-Content -LiteralPath $file -Raw -Encoding UTF8 | ConvertFrom-Json @asTable }
catch { Stop-NoValue "the settings file cannot be read ($($_.Exception.Message))" }
$entries = if ($settings -is [System.Collections.IDictionary]) { $settings.GetEnumerator() } elseif ($settings) { $settings.PSObject.Properties }
$value = $null
foreach ($entry in $entries) { if ($entry.Name -ceq $Key) { $value = $entry.Value } }
if ($value -isnot [string] -or -not $value) { Stop-NoValue 'the settings file does not hold it' }
return $value
