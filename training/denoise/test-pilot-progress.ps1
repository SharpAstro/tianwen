# pilot-progress.ps1 writes lines pilot's own reader takes, refuses what it would not, and its pass-through keeps the log whole
# (tianwen #2875). Self-contained; exits non-zero on the first failure. Needs pwsh 7 and python, no torch.
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/pilot-progress.ps1"

# Copied from ReportedProgress in src/Pilot.Node/Flights/JobProgressReaders.cs (SharpAstro/pilot#262); a change there is made here too.
$NUM = '[0-9]+(?:\.[0-9]+)?'
$PERCENT = "^\s*pilot: progress (?<n>$NUM)%(?:: (?<s>\S.*?))?\s*`$"
$COUNT = "^\s*pilot: progress (?<d>$NUM)(?:/(?<t>$NUM))?(?: (?<u>[A-Za-z_][\w.-]*))?(?:: (?<s>\S.*?))?\s*`$"
$STATE = '^\s*pilot: state (?<s>\S.*?)\s*$'

function Fail([string]$what) { [Console]::Error.WriteLine("FAIL: $what"); exit 1 }
function Check([bool]$ok, [string]$what) { if (-not $ok) { Fail $what } }
function Throws([scriptblock]$code, [string]$what) {
    $threw = $false
    try { & $code } catch { $threw = $true }
    Check $threw "expected a throw: $what"
}

# Helper lines match the grammar.
$cases = @(
    @{ line = (Get-PilotProgressLine 3 10 'steps' 'training v19d'); rx = $COUNT; want = 'pilot: progress 3/10 steps: training v19d' },
    @{ line = (Get-PilotProgressLine 0.5 3.5 'cells'); rx = $COUNT; want = 'pilot: progress 0.5/3.5 cells' },
    @{ line = (Get-PilotProgressLine 7); rx = $COUNT; want = 'pilot: progress 7' },
    @{ line = (Get-PilotProgressLine 1 2 'steps' "a`n b `t c"); rx = $COUNT; want = 'pilot: progress 1/2 steps: a b c' }
)
foreach ($c in $cases) {
    Check ($c.line -eq $c.want) "got '$($c.line)', wanted '$($c.want)'"
    Check ($c.line -match $c.rx) "no match for '$($c.line)'"
}
$stateOut = (& { Write-PilotState "waiting:  another trainer`n holds the GPU" } 6>&1) | ForEach-Object { "$_" }
Check ($stateOut -eq 'pilot: state waiting: another trainer holds the GPU') "state line was '$stateOut'"
Check ($stateOut -match $STATE) 'the state line does not match'
$prev = [cultureinfo]::CurrentCulture
[cultureinfo]::CurrentCulture = [cultureinfo]'de-DE'
try { Check ((Get-PilotProgressLine 1.5 2.5 'x') -eq 'pilot: progress 1.5/2.5 x') 'a culture changed the number' }
finally { [cultureinfo]::CurrentCulture = $prev }
Check ((Get-PilotProgressLine 0.0000001) -eq 'pilot: progress 0.0000001') 'a small number printed with an exponent'

# Malformed calls throw.
Throws { Get-PilotProgressLine 1 2 'two words' } 'a two-word unit'
Throws { Get-PilotProgressLine -1 } 'a negative done'
Throws { Get-PilotProgressLine 1 -2 } 'a negative total'
Throws { Get-PilotProgressLine 5 2 } 'done above total'
Throws { Write-PilotState '   ' } 'an empty state'

# The pass-through, over a stub child that prints plain lines, pilot lines and a stderr line, then exits 3.
$tmp = Join-Path ([IO.Path]::GetTempPath()) "pilot-progress-test-$PID"
New-Item -ItemType Directory -Force $tmp | Out-Null
try {
    $log = Join-Path $tmp 'out.log'
    $stub = @'
import sys
print("plain one", flush=True)
print("pilot: progress 3/10 steps: training x", flush=True)
sys.stderr.write("an stderr line\n"); sys.stderr.flush()
print("  pilot: state converged", flush=True)
print("pilot: progressive is not a report", flush=True)
print("plain two", flush=True)
sys.exit(3)
'@
    $stubFile = Join-Path $tmp 'stub.py'
    Set-Content $stubFile $stub -Encoding utf8
    $hostLines = @(& { Invoke-PilotLogged -Log $log { & python $stubFile } } 6>&1 | ForEach-Object { "$_" })
    Check ($LASTEXITCODE -eq 3) "exit code was $LASTEXITCODE"
    $logged = @(Get-Content $log)
    # Two pipes have no order between them: the stderr line is in the log, and the stdout lines keep their own order.
    Check ($logged -contains 'an stderr line') "the stderr line is not in the log: $($logged -join ' | ')"
    $wantLog = @('plain one', 'pilot: progress 3/10 steps: training x', '  pilot: state converged', 'pilot: progressive is not a report', 'plain two')
    $stdoutOnly = @($logged | Where-Object { $_ -ne 'an stderr line' })
    Check (($stdoutOnly -join "`n") -eq ($wantLog -join "`n")) "the log was: $($logged -join ' | ')"
    $wantHost = @('pilot: progress 3/10 steps: training x', '  pilot: state converged')
    Check (($hostLines -join "`n") -eq ($wantHost -join "`n")) "the host got: $($hostLines -join ' | ')"
    # A second call appends, as *>> does.
    Invoke-PilotLogged -Log $log { & python -c 'print("again")' } 6>$null
    Check ($LASTEXITCODE -eq 0) 'a clean child did not leave exit 0'
    Check ((Get-Content $log)[-1] -eq 'again' -and @(Get-Content $log).Count -eq 7) 'a second call did not append'
}
finally { Remove-Item -Recurse -Force $tmp -ErrorAction SilentlyContinue }
'test-pilot-progress: ok'
