using Shouldly;
using System;
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Astrometry.PlateSolve;
using TianWen.Lib.Devices;
using TianWen.Lib.Imaging;
using Xunit;

namespace TianWen.Lib.Tests.Functional;

/// <summary>
/// An external solver's tool must never outlive the call that started it. On 2026-09-27 a wedged WSL
/// service made <c>wsl solve-field -h</c> hang for good: the probe had no bound, so every plate solve in the
/// process waited on it (the factory awaits every probe first), and every process that probed left its
/// <c>wsl.exe</c> pair behind (2,444 of them). These tests stand a tool that never exits in for the real
/// one, started one process down as <c>wsl.exe</c> and <c>bash -l -c</c> start theirs.
/// </summary>
/// <remarks>
/// Here and not among the unit tests because every test starts real processes and waits on them (#2549). Every test hands the
/// stand-in its output, so a test that runs out of time shows each stage and each line the tool printed.
/// </remarks>
public class ExternalPlateSolverProcessTests(ITestOutputHelper output)
{
    [Fact(Timeout = 60_000)]
    public async Task AProbeThatNeverExitsCountsAsAbsentAndLeavesNothingRunning()
    {
        var solver = new StandInToolSolver(hang: true, SystemTimeProvider.Instance, output);

        // Bounded by the test's own timeout, never a stopwatch (CLAUDE.md): the stand-in sleeps 120 s, so a probe that did not stop it
        // fails at 60. A budget of the probe's bound plus 10 read 15.5 on a CI runner whose cores a parallel test held.
        var supported = await solver.CheckSupportAsync(TestContext.Current.CancellationToken);

        supported.ShouldBeFalse();
        await ShouldAllExitAsync(solver);
    }

    [Fact(Timeout = 60_000)]
    public async Task ACancelledSolveKillsTheToolAndRethrows()
    {
        // Every line the tool prints and every stage, live: on windows-latest this test once ran to its 60 s timeout having printed
        // nothing (run 42885521250, #2054), which left no way to tell a tool that never started from one that never printed or a
        // cancel that never ended it.
        var solver = new StandInToolSolver(hang: true, SystemTimeProvider.Instance, output);
        var ct = TestContext.Current.CancellationToken;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var fits = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName() + ".fits");

        // Cancelled once the tool has started its inner process and printed its id (#1315), never after a fixed time, which a cold
        // pwsh on a loaded machine could outlast: the cancel then killed the tool before the id came, and the test read none. A solve
        // that ends before the id comes is the failure at once, with its own exception, rather than a wait out to the timeout.
        var solve = solver.SolveFileAsync(fits, cancellationToken: cts.Token);
        if (await Task.WhenAny(solver.InnerPidPrinted, solve).WaitAsync(ct) == solve)
        {
            await solve;
            throw new ShouldAssertException("the solve ended before its tool printed the inner process's id");
        }
        solver.Stage("inner process id read; cancelling");
        await cts.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(() => solve);
        solver.Stage("the solve rethrew the cancellation");
        await ShouldAllExitAsync(solver);
    }

    [Fact(Timeout = 60_000)]
    public async Task AToolThatAnswersIsStillFound()
    {
        var solver = new StandInToolSolver(hang: false, SystemTimeProvider.Instance, output);

        (await solver.CheckSupportAsync(TestContext.Current.CancellationToken)).ShouldBeTrue();
    }

    /// <summary>
    /// The way to a tool of Cygwin's goes over a login shell, which reads its own short script and nothing of the words after it, and
    /// each of its programs takes its words out of one line by rules of its own. Asked of real ones: on Windows of Git's, whose runtime
    /// is Cygwin's, or of a Cygwin where there is one.
    /// </summary>
    [Theory(Timeout = 60_000)]
    [InlineData(ExternalProcessPlateSolverBase.CygwinPlatformId)]
    [InlineData(ExternalProcessPlateSolverBase.CygwinProgramPlatformId)]
    public async Task AProgramOfCygwinsGetsTheWordsAsTheyAre(PlatformID way)
    {
        string[] folders = OperatingSystem.IsWindows() ? CygwinFolders() : [""];
        Assert.SkipWhen(folders.Length == 0, "neither Git nor a Cygwin is installed where they usually are");
        string[] words =
        [
            "/data/M 31 $(id) `id`; & | > 'x' \"y\" \\ $HOME.fits", "C:\\data\\O'Brien\\a.fits", "M31_{1,2}.fits", "*.fits", "@words", "~", "a\\\\\"b\\", "",
            "C:\\data\\M 31 O'Brien_{1,2} \u00E9 \u99AC\u982D.fits", "last",
        ];
        var solver = new StandInToolSolver(hang: false, SystemTimeProvider.Instance, output);

        foreach (var folder in folders)
        {
            var start = solver.StartInfoOf("printf", ["[%s]\n", .. words], way);
            start.FileName = Path.Combine(folder, start.FileName);
            using var tool = Process.Start(start).ShouldNotBeNull();
            var printed = await tool.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
            await tool.WaitForExitAsync(TestContext.Current.CancellationToken);

            printed.ReplaceLineEndings("\n").ShouldBe(string.Concat(words.Select(static word => $"[{word}]\n")), folder);
        }
    }

    /// <summary>
    /// A solver of Cygwin's is given a file's path as Cygwin writes it, which <c>cygpath</c> says: the file's own name comes back from a
    /// real one, whatever letters are in it.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task APathInCygwinsWritingHasTheFilesOwnName()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows() && CygwinFolders().Length > 0, "neither Git nor a Cygwin is installed where they usually are");

        foreach (var folder in CygwinFolders())
        {
            var path = await new CygwinSolver(folder).PathAsync("C:\\data\\M 31 O'Brien_{1,2} \u00E9 \u99AC\u982D.fits", TestContext.Current.CancellationToken);

            path.ShouldStartWith("/", customMessage: folder);
            path.ShouldEndWith("/data/M 31 O'Brien_{1,2} \u00E9 \u99AC\u982D.fits", customMessage: folder);
        }
    }

    // Where a Cygwin with a solver for Windows usually is, and Git, whose programs run on Cygwin's runtime.
    private static string[] CygwinFolders() =>
    [
        .. new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "cygwin_ansvr", "bin"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Git", "usr", "bin"),
        }.Where(Directory.Exists),
    ];

    /// <summary>A solver whose tool would be one of Cygwin's in <paramref name="folder"/>, for the path that it is given.</summary>
    private sealed class CygwinSolver(string folder) : ExternalProcessPlateSolverBase(SystemTimeProvider.Instance)
    {
        public Task<string> PathAsync(string file, CancellationToken cancellationToken) => NormaliseFilePathAsync(file, cancellationToken);

        public override string Name => "a solver of Cygwin's";

        public override float Priority => 0f;

        protected override PlatformID CommandPlatform => CygwinPlatformId;

        protected override string? CommandFolder => folder;

        protected override string CommandFile => "solve-field";

        protected override ImmutableArray<string> FormatImageDimenstions(ImageDim? imageDim, float range) => [];

        protected override ImmutableArray<string> FormatSearchPosition(WCS? searchOrigin, double? searchRadius) => [];

        protected override ImmutableArray<string> FormatSolveProcessArgs(string normalisedFilePath, ImmutableArray<string> pixelScale, ImmutableArray<string> searchPosition) => [];
    }

    /// <summary>
    /// The probe's bound runs on the injected clock, so it is the fake clock's advance that ends it, never the wall clock: the
    /// bound is an hour, the tool never exits, and the clock is advanced by that hour ONCE, once the tool has started its inner
    /// process and the bound's timer exists. On the wall clock the probe would hold for the hour (the test's own timeout ends it).
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task AProbeThatNeverExitsEndsWhenTheInjectedClockReachesItsBoundAndLeavesNothingRunning()
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = new FakeTimeProviderWrapper();
        var solver = new StandInToolSolver(hang: true, clock, output, probeBound: TimeSpan.FromHours(1));

        var probe = solver.CheckSupportAsync(ct).AsTask();
        await solver.InnerPidPrinted.WaitAsync(ct);
        await clock.WaitForTimerDueAfterAsync(TimeSpan.FromMinutes(30), ct);
        probe.IsCompleted.ShouldBeFalse("the tool never exits and the clock has not moved");
        clock.Advance(TimeSpan.FromHours(1));

        (await probe).ShouldBeFalse();
        await ShouldAllExitAsync(solver);
    }

    /// <summary>
    /// The tool and the process it started are both gone. The wrapper prints the inner process's id first,
    /// and the probe's bound is long enough for it to arrive, so a missing id is a failure, not a skip.
    /// </summary>
    private static async Task ShouldAllExitAsync(StandInToolSolver solver)
    {
        var outer = solver.StartedPid.ShouldNotBeNull();
        // Awaited, not read: the line is raised on the output reader's thread, so it can still be in flight when the call that killed
        // the tool returns (#1315).
        var inner = await solver.InnerPidPrinted.WaitAsync(TestContext.Current.CancellationToken);
        // The id is all the stand-in prints. When the inner process wrote to the same output, its text and the id could land in one
        // line ("Pinging 127.0.0.1 68352with 32 bytes of data:"), which is no id, and the test waited for one to its timeout
        // (#2195, #2549): 1 run in 120 on a quiet machine.
        solver.Printed.ShouldBe([inner.ToString(CultureInfo.InvariantCulture)]);

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while ((IsRunning(outer) || IsRunning(inner)) && DateTime.UtcNow < deadline)
        {
            await Task.Delay(100, TestContext.Current.CancellationToken);
        }

        IsRunning(outer).ShouldBeFalse("the tool's own process is still running");
        IsRunning(inner).ShouldBeFalse("the process the tool started is still running");
    }

    private static bool IsRunning(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    /// <summary>
    /// A solver whose "tool" is a shell that starts a second process and prints its id: one that never
    /// exits (<paramref name="hang"/>) or one that exits 0 at once.
    /// </summary>
    private sealed class StandInToolSolver(bool hang, ITimeProvider clock, ITestOutputHelper log, TimeSpan? probeBound = null)
        : ExternalProcessPlateSolverBase(clock)
    {
        // Measures only, for the log: how long each stage took from the solver's creation. Nothing waits on it.
        private readonly Stopwatch _since = Stopwatch.StartNew();

        /// <summary>Writes a stage to the test's output, with the seconds since the solver was made.</summary>
        public void Stage(string what)
        {
            // The tool's output reader can raise a line after the test ended, on its own thread.
            TestOutputLine.Write(log, $"+{_since.Elapsed.TotalSeconds:0.000} s {what}");
        }

        // The probe's bound on the hanging stand-in: long enough for it to print its inner process's id first, since pwsh's cold start
        // alone passed 5 s under a loaded full suite (2026-10-03). Still well inside the tests' 60 s, so a tool left running fails them.
        // The cancel test waits for the id itself rather than for a time (#1315).
        public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

        private readonly TaskCompletionSource<int> _innerPid = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ConcurrentQueue<string> _printed = new ConcurrentQueue<string>();

        public int? StartedPid { get; private set; }

        /// <summary>The id of the process the tool started, once the tool has printed it.</summary>
        public Task<int> InnerPidPrinted => _innerPid.Task;

        /// <summary>Every line the tool has printed on its output so far.</summary>
        public string[] Printed => [.. _printed];

        public override string Name => "stand-in tool";

        public override float Priority => 0f;

        protected override PlatformID CommandPlatform => Environment.OSVersion.Platform;

        protected override string? CommandFolder => null;

        protected override string CommandFile => "stand-in";

        // The shorter bound is for the tool that never exits. One that answers must not race it: pwsh's cold start alone took more
        // than 5 s under a loaded full suite (2026-09-30) and read an answering tool as absent, so it gets a bound well inside
        // the test's own timeout.
        protected override TimeSpan ProbeTimeout => probeBound ?? (hang ? Timeout : TimeSpan.FromSeconds(45));

        protected override ImmutableArray<string> FormatImageDimenstions(ImageDim? imageDim, float range) => [];

        protected override ImmutableArray<string> FormatSearchPosition(WCS? searchOrigin, double? searchRadius) => [];

        protected override ImmutableArray<string> FormatSolveProcessArgs(string normalisedFilePath, ImmutableArray<string> pixelScale, ImmutableArray<string> searchPosition) => [];

        protected override Process? StartRedirectedProcess(string proc, ImmutableArray<string> arguments, PlatformID? executionPlatform = default)
        {
            // On Windows the inner process is started through .NET, not Start-Process: a cmdlet is found by module auto-loading,
            // which reads the module analysis cache of every module on PSModulePath (a hosted runner carries the Az modules), and
            // the stand-in's first command is the one place a cold cache would show. [Process]::Start needs no module. ping's output
            // goes to a pipe of its own, so the id is the only thing on the tool's (ShouldAllExitAsync says why); its error output is
            // still the tool's, so it holds on to the tool's pipes as a real tool's child does.
            var startInfo = OperatingSystem.IsWindows()
                ? new ProcessStartInfo("pwsh")
                {
                    ArgumentList =
                    {
                        "-NoProfile", "-NonInteractive", "-Command",
                        hang
                            ? "$i = [System.Diagnostics.ProcessStartInfo]::new('ping', '-n 120 127.0.0.1'); $i.RedirectStandardOutput = $true; $c = [System.Diagnostics.Process]::Start($i); [Console]::Out.WriteLine($c.Id); [Console]::Out.Flush(); $c.WaitForExit()"
                            : "$c = [System.Diagnostics.Process]::Start('cmd', '/c exit 0'); [Console]::Out.WriteLine($c.Id); $c.WaitForExit(); exit 0",
                    },
                }
                : new ProcessStartInfo("/bin/sh")
                {
                    ArgumentList = { "-c", hang ? "sleep 120 & echo $!; wait" : "true & echo $!; wait; exit 0" },
                };
            startInfo.UseShellExecute = false;
            startInfo.CreateNoWindow = true;
            startInfo.RedirectStandardOutput = true;
            startInfo.RedirectStandardError = true;

            Stage($"starting {startInfo.FileName}");
            var process = Process.Start(startInfo);
            if (process is not null)
            {
                StartedPid = process.Id;
                Stage($"the tool runs as {process.Id}");
                // Subscribed before the base calls BeginOutputReadLine, so the first line is not missed.
                process.OutputDataReceived += (_, e) =>
                {
                    if (e.Data is { } line)
                    {
                        Stage($"tool: {line}");
                        _printed.Enqueue(line);
                    }
                    if (int.TryParse(e.Data?.Trim(), out var pid))
                    {
                        _innerPid.TrySetResult(pid);
                    }
                };
                process.ErrorDataReceived += (_, e) =>
                {
                    if (e.Data is { } line)
                    {
                        Stage($"tool, stderr: {line}");
                    }
                };
            }
            return process;
        }
    }
}
