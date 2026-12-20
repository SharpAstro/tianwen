# The lines a long pwsh job prints so that pilot reads it as moving (tianwen #2875, SharpAstro/pilot#262). Dot-source it:
#   . "$PSScriptRoot/pilot-progress.ps1"
#   Write-PilotProgress 3 10 steps 'training v19d'      # pilot: progress 3/10 steps: training v19d
#   Write-PilotState 'waiting: another trainer holds the GPU'   # pilot: state waiting: another trainer holds the GPU
#   Invoke-PilotLogged -Log $log { & python n2n_smoke.py --train ... }
# This is the one place a pilot line is worded in pwsh, as pilot_progress.py is in Python, and both word the same grammar
# (pilot README, "A job progress"; ReportedProgress in src/Pilot.Node/Flights/JobProgressReaders.cs): numbers are invariant,
# a unit is one word, a state is one line. A line is written with Write-Host, which a pwsh -File child with redirected stdout
# puts on stdout at once.

function ConvertTo-PilotNumber([double]$Value, [string]$Name) {
    if ([double]::IsNaN($Value) -or [double]::IsInfinity($Value)) { throw "$Name must be finite, not $Value" }
    if ($Value -lt 0) { throw "$Name must not be negative, not $Value" }
    # A decimal prints with a point and no exponent, whatever the culture.
    ([decimal]$Value).ToString('0.############################', [cultureinfo]::InvariantCulture)
}

function Get-PilotProgressLine([double]$Done, $Total = $null, [string]$Unit = '', [string]$State = '') {
    $parts = ConvertTo-PilotNumber $Done 'done'
    if ($null -ne $Total) {
        if ([double]$Done -gt [double]$Total) { throw "done $Done is above total $Total" }
        $parts += '/' + (ConvertTo-PilotNumber ([double]$Total) 'total')
    }
    if ($Unit) {
        if ($Unit -notmatch '^[A-Za-z_][\w.-]*$') { throw "unit must be one word, not '$Unit'" }
        $parts += " $Unit"
    }
    $line = "pilot: progress $parts"
    $note = ($State -split '\s+' | Where-Object { $_ }) -join ' '
    if ($note) { "${line}: $note" } else { $line }
}

function Write-PilotProgress([double]$Done, $Total = $null, [string]$Unit = '', [string]$State = '') {
    Write-Host (Get-PilotProgressLine $Done $Total $Unit $State)
}

function Write-PilotState([Parameter(Mandatory)][string]$Words) {
    $note = ($Words -split '\s+' | Where-Object { $_ }) -join ' '
    if (-not $note) { throw 'a state line needs words' }
    Write-Host "pilot: state $note"
}

# Runs a native command (a script block) and appends every stdout and stderr line to -Log, in order and UTF-8, as *>> does;
# a line that starts, after whitespace, with "pilot: progress " or "pilot: state " is also written to the host, so the job
# sees it. $LASTEXITCODE is the command's. It reads the pipeline as lines come: nothing polls or sleeps.
function Invoke-PilotLogged([Parameter(Mandatory)][string]$Log, [Parameter(Mandatory)][scriptblock]$Command) {
    $stream = [IO.FileStream]::new($Log, [IO.FileMode]::Append, [IO.FileAccess]::Write, [IO.FileShare]::ReadWrite)
    $writer = [IO.StreamWriter]::new($stream, [Text.UTF8Encoding]::new($false))
    $writer.AutoFlush = $true
    try {
        & $Command *>&1 | ForEach-Object {
            $line = if ($_ -is [Management.Automation.ErrorRecord]) { $_.ToString() } else { "$_" }
            $writer.WriteLine($line)
            if ($line -match '^\s*pilot: (progress|state) ') { Write-Host $line }
        }
        $code = $LASTEXITCODE
    }
    finally { $writer.Dispose() }
    $global:LASTEXITCODE = $code
}
