<#
.SYNOPSIS
    Runs one program, and everything it starts, under a hard memory limit: for a test run or a build on a computer that is also in use.

.DESCRIPTION
    A test run is sized for a CI runner that has its machine to itself. On a laptop with 16 GB, beside an editor, a browser and a few
    sessions, it is not: on 2026-12-23 134 test classes on four threads took 4.5 GB and left 0.4 GB free (#2895).

    The program runs in a Windows job object of a limited size, below normal priority. .NET takes three quarters of the limit for the
    computer's memory and keeps its heap under it, so a run that needs more fails with an OutOfMemoryException in the test that asked, and
    nothing else on the computer pays for it. Nothing is started while less than the limit and 700 MB are free.

    What the program started ends with it, and all of it ends after -Seconds. The last line says how much all of it took at most, which is
    the figure to choose the next limit by, and how much the hungriest process did. The exit code is the program's, 3 when it was not
    started, and 124 when its time was up.

    A limit that is only just too small need not end a .NET program: with no memory left its own runtime goes round at full speed and gets
    nowhere. So -Seconds is kept from outside the job. This script was in there until 2026-12-24, when a compiler under 1,560 MB went round
    for 41 minutes with -Seconds 1200, and the script beside it (#2912).

    A build works inside the job as well: the compiler and MSBuild are kept from handing it to a server that an earlier build left
    running, and the compiler, which asks for a heap for each processor, gets one.

.PARAMETER LimitMB
    What the program and everything it starts may take together. 1200 when it is not given: those 134 classes pass under it since (853 MB
    at most). This script takes about 150 MB beside it.

.PARAMETER Seconds
    When to end it; 600 when it is not given.

.EXAMPLE
    pwsh tools/run-capped.ps1 -LimitMB 1200 src/TianWen.Lib.Tests/bin/Release/net10.0/TianWen.Lib.Tests.exe -class TianWen.Lib.Tests.ViewerE2ETests -maxThreads 2

.EXAMPLE
    pwsh tools/run-capped.ps1 -LimitMB 2100 -Seconds 1200 dotnet build src/TianWen.UI.Abstractions -c Release /m:1 /p:RunAnalyzers=false

    One project at a time and without the analyzers, which CI runs. TianWen.Lib and TianWen.Lib.Tests are what needs the 2100: the compiler
    took 1.5 GB for them, and ran out of memory for TianWen.Lib under 1700 and under 1800. An option with a colon is written with a slash;
    PowerShell takes -p:Name=value apart.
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
using System.Text;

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

    [StructLayout(LayoutKind.Sequential)]
    private struct Startup
    {
        public int Size;
        public IntPtr Reserved, Desktop, Title;
        public int X, Y, Width, Height, Columns, Rows, Fill, Flags;
        public short Show, MoreSize;
        public IntPtr More, Input, Output, Error;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Started
    {
        public IntPtr Process, Thread;
        public int ProcessId, ThreadId;
    }

    private const int ExtendedLimitInformation = 9;
    private const uint LimitPriorityClass = 0x20, LimitJobMemory = 0x200, KillOnJobClose = 0x2000, BelowNormal = 0x4000;
    private const uint Suspended = 0x4, TimeIsUp = 0x102, Failed = 0xFFFFFFFF;

    [DllImport("kernel32", SetLastError = true)] private static extern IntPtr CreateJobObjectW(IntPtr attributes, IntPtr name);
    [DllImport("kernel32", SetLastError = true)] private static extern bool SetInformationJobObject(IntPtr job, int kind, ref Extended info, int size);
    [DllImport("kernel32", SetLastError = true)] private static extern bool QueryInformationJobObject(IntPtr job, int kind, ref Extended info, int size, IntPtr returned);
    [DllImport("kernel32", SetLastError = true)] private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
    [DllImport("kernel32", SetLastError = true)] private static extern bool TerminateJobObject(IntPtr job, uint code);
    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateProcessW(string program, StringBuilder commandLine, IntPtr processAttributes, IntPtr threadAttributes, bool inheritHandles,
        uint flags, IntPtr environment, string directory, ref Startup startup, out Started started);
    [DllImport("kernel32", SetLastError = true)] private static extern uint ResumeThread(IntPtr thread);
    [DllImport("kernel32", SetLastError = true)] private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);
    [DllImport("kernel32", SetLastError = true)] private static extern bool GetExitCodeProcess(IntPtr process, out int code);
    [DllImport("kernel32", SetLastError = true)] private static extern bool TerminateProcess(IntPtr process, uint code);
    [DllImport("kernel32", SetLastError = true)] private static extern bool CloseHandle(IntPtr handle);

    // The most that all of it took at once, and the most of any one process.
    public static long Most, MostOfOne;

    // Runs the program in a job of its own and waits for it: its exit code, or null when its time was up and all of it was ended. This process is not in the job, and
    // holds its only handle: what is left in the job ends as this lets go of it, or as this process ends, however it does.
    public static int? Run(string program, string[] arguments, string directory, long bytes, int seconds)
    {
        var job = CreateJobObjectW(IntPtr.Zero, IntPtr.Zero);
        try
        {
            var info = new Extended { JobMemoryLimit = (UIntPtr)(ulong)bytes };
            info.Basic.LimitFlags = LimitJobMemory | KillOnJobClose | LimitPriorityClass;
            info.Basic.PriorityClass = BelowNormal;
            Check(SetInformationJobObject(job, ExtendedLimitInformation, ref info, Marshal.SizeOf<Extended>()));

            var commandLine = new StringBuilder().Append('"').Append(program).Append('"');
            foreach (var argument in arguments) Append(commandLine, argument);

            // Suspended until it is in the job, so that nothing it starts can be outside.
            var startup = new Startup { Size = Marshal.SizeOf<Startup>() };
            Check(CreateProcessW(null, commandLine, IntPtr.Zero, IntPtr.Zero, true, Suspended, IntPtr.Zero, directory, ref startup, out var started));
            if (!AssignProcessToJobObject(job, started.Process))
            {
                var refusal = new Win32Exception();
                TerminateProcess(started.Process, 1); // # evidence: the child CreateProcessW made just above, by the handle it gave, still suspended, so it has run nothing
                throw refusal;
            }
            Check(ResumeThread(started.Thread) != Failed);

            var waited = WaitForSingleObject(started.Process, (uint)seconds * 1000);
            Check(waited != Failed);
            if (waited == TimeIsUp)
            {
                TerminateJobObject(job, 124); // # evidence: the unnamed job made at the top of this method, holding only the child put in it above and what that child started
                WaitForSingleObject(started.Process, 10000);
            }

            Check(QueryInformationJobObject(job, ExtendedLimitInformation, ref info, Marshal.SizeOf<Extended>(), IntPtr.Zero));
            Most = (long)(ulong)info.PeakJobMemoryUsed;
            MostOfOne = (long)(ulong)info.PeakProcessMemoryUsed;
            Check(GetExitCodeProcess(started.Process, out var code));
            return waited == TimeIsUp ? null : code;
        }
        finally
        {
            CloseHandle(job); // # evidence: that same job, whose only handle this is, so KillOnJobClose ends only what is left of the child and what it started
        }
    }

    private static void Check(bool worked)
    {
        if (!worked) throw new Win32Exception();
    }

    // As the program takes it apart again: a quote within is escaped, and so are the backslashes before one.
    private static void Append(StringBuilder commandLine, string argument)
    {
        commandLine.Append(' ');
        if (argument.Length > 0 && argument.IndexOfAny(new[] { ' ', '\t', '\n', '\v', '"' }) < 0)
        {
            commandLine.Append(argument);
            return;
        }

        commandLine.Append('"');
        var backslashes = 0;
        foreach (var c in argument)
        {
            if (c == '"') commandLine.Append('\\', backslashes + 1);
            backslashes = c == '\\' ? backslashes + 1 : 0;
            commandLine.Append(c);
        }
        commandLine.Append('\\', backslashes).Append('"');
    }
}
'@

# A build's: without them the compiler works for a server outside this job, if one is running, and keeps a heap for each processor.
$env:UseSharedCompilation = 'false'
$env:MSBUILDDISABLENODEREUSE = '1'
$env:DOTNET_gcServer = '0'

$clock = [Diagnostics.Stopwatch]::StartNew()
$here = (Get-Location -PSProvider FileSystem).ProviderPath
$code = [CappedJob]::Run($program, [string[]]@($command | Select-Object -Skip 1), $here, [long]$LimitMB * 1MB, $Seconds)
$end = $null -eq $code ? "ended after $Seconds s, its time" : ("exit $code after {0:N0} s" -f $clock.Elapsed.TotalSeconds)
Write-Host ('{0}; it took {1:N0} MB at most, of {2:N0} allowed, and its hungriest process {3:N0}' -f $end,
    ([CappedJob]::Most / 1MB), $LimitMB, ([CappedJob]::MostOfOne / 1MB))
exit ($code ?? 124)
