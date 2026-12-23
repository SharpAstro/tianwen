<#
.SYNOPSIS
    Runs one program, and everything it starts, under a hard memory limit: for a test run or a build on a computer that is also in use.

.DESCRIPTION
    A test run is sized for a CI runner that has its machine to itself. On a laptop with 16 GB, beside an editor, a browser and a few
    sessions, it is not: on 2026-12-23 134 test classes on four threads took 4.5 GB and left 0.4 GB free (#2895).

    The program runs in a Windows job object of a limited size, below normal priority. .NET takes three quarters of the limit for the
    computer's memory and keeps its heap under it, so a run that needs more fails with an OutOfMemoryException in the test that asked, and
    nothing else on the computer pays for it. Nothing is started while less than the limit and 700 MB are free.

    What the program started ends with it, and all of it ends after -Seconds. The last line says how much the hungriest process took at
    most, which is the figure to choose the next limit by. The exit code is the program's, 3 when it was not started, and 124 when
    its time was up.

    A build works inside the job as well: the compiler and MSBuild are kept from handing it to a server that an earlier build left
    running, and the compiler, which asks for a heap for each processor, gets one.

.PARAMETER LimitMB
    What the program, everything it starts and this script (about 70 MB) may take together. 1200 when it is not given: those 134 classes
    pass under it since (853 MB at most).

.PARAMETER Seconds
    When to end it; 600 when it is not given.

.EXAMPLE
    pwsh tools/run-capped.ps1 -LimitMB 1200 src/TianWen.Lib.Tests/bin/Release/net10.0/TianWen.Lib.Tests.exe -class TianWen.Lib.Tests.ViewerE2ETests -maxThreads 2

.EXAMPLE
    pwsh tools/run-capped.ps1 -LimitMB 2100 -Seconds 1200 dotnet build src/TianWen.UI.Abstractions -c Release /m:1 /p:RunAnalyzers=false

    One project at a time and without the analyzers, which CI runs: the compiler took 1.4 GB for TianWen.Lib and ran out of memory with
    them under 1.7 GB. An option with a colon is written with a slash; PowerShell takes -p:Name=value apart.
#>

$ErrorActionPreference = 'Stop'

# Read by hand: to a param block the program would be the next parameter by position, and its own -verbose this script's.
$LimitMB = 1200
$Seconds = 600
$command = @($args)
while ($command.Count -ge 2 -and $command[0] -in '-LimitMB', '-Seconds') {
    if ($command[0] -eq '-LimitMB') { $LimitMB = [int]$command[1] } else { $Seconds = [int]$command[1] }
    $command = @($command | Select-Object -Skip 2)
}

if (-not $IsWindows) { throw 'run-capped.ps1 uses a Windows job object; elsewhere use systemd-run or ulimit.' }
if ($command.Count -eq 0) { throw 'Say what to run: pwsh tools/run-capped.ps1 -LimitMB 1200 <program> <arguments>' }
$program = (Get-Command $command[0] -CommandType Application | Select-Object -First 1).Source

$free = (Get-CimInstance Win32_OperatingSystem).FreePhysicalMemory / 1KB
if ($free -lt $LimitMB + 700) {
    Write-Host ('Not started: {0:N0} MB are free, and a limit of {1:N0} MB asks for 700 MB more than itself. Lower -LimitMB, or close something.' -f $free, $LimitMB)
    exit 3
}

Add-Type -TypeDefinition @'
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;

public static class CappedJob
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Basic
    {
        public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize, MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass, SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters { public ulong Reads, Writes, Others, ReadBytes, WriteBytes, OtherBytes; }

    [StructLayout(LayoutKind.Sequential)]
    private struct Extended
    {
        public Basic Basic;
        public IoCounters Io;
        public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }

    private const int ExtendedLimitInformation = 9;
    private const uint LimitPriorityClass = 0x20, LimitJobMemory = 0x200, KillOnJobClose = 0x2000, BelowNormal = 0x4000;

    [DllImport("kernel32", SetLastError = true)] private static extern IntPtr CreateJobObjectW(IntPtr attributes, IntPtr name);
    [DllImport("kernel32", SetLastError = true)] private static extern bool SetInformationJobObject(IntPtr job, int kind, ref Extended info, int size);
    [DllImport("kernel32", SetLastError = true)] private static extern bool QueryInformationJobObject(IntPtr job, int kind, ref Extended info, int size, IntPtr returned);
    [DllImport("kernel32", SetLastError = true)] private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
    [DllImport("kernel32")] private static extern IntPtr GetCurrentProcess();

    private static IntPtr s_job;

    // This process and what it starts from here on. The job closes with this process, and what is left in it ends then.
    public static void Enter(long bytes)
    {
        s_job = CreateJobObjectW(IntPtr.Zero, IntPtr.Zero);
        var info = new Extended { JobMemoryLimit = (UIntPtr)(ulong)bytes };
        info.Basic.LimitFlags = LimitJobMemory | KillOnJobClose | LimitPriorityClass;
        info.Basic.PriorityClass = BelowNormal;
        if (!SetInformationJobObject(s_job, ExtendedLimitInformation, ref info, Marshal.SizeOf<Extended>())
            || !AssignProcessToJobObject(s_job, GetCurrentProcess()))
        {
            throw new Win32Exception();
        }
    }

    public static long MostOfOneProcess()
    {
        var info = new Extended();
        return QueryInformationJobObject(s_job, ExtendedLimitInformation, ref info, Marshal.SizeOf<Extended>(), IntPtr.Zero)
            ? (long)(ulong)info.PeakProcessMemoryUsed
            : throw new Win32Exception();
    }
}
'@

[CappedJob]::Enter([long]$LimitMB * 1MB)

# A build's: without them the compiler works for a server outside this job, if one is running, and keeps a heap for each processor.
$env:UseSharedCompilation = 'false'
$env:MSBUILDDISABLENODEREUSE = '1'
$env:DOTNET_gcServer = '0'

$start = [Diagnostics.ProcessStartInfo]::new($program)
$start.UseShellExecute = $false
foreach ($argument in $command | Select-Object -Skip 1) { $start.ArgumentList.Add([string]$argument) }
$clock = [Diagnostics.Stopwatch]::StartNew()
$process = [Diagnostics.Process]::Start($start)
$code = 124
$end = "ended after $Seconds s, its time"
if ($process.WaitForExit($Seconds * 1000)) {
    $code = $process.ExitCode
    $end = "exit $code after {0:N0} s" -f $clock.Elapsed.TotalSeconds
}
else {
    $process.Kill($true)
    $process.WaitForExit()
}

Write-Host ('{0}; the hungriest process took {1:N0} MB at most, of {2:N0} allowed' -f $end, ([CappedJob]::MostOfOneProcess() / 1MB), $LimitMB)
exit $code
