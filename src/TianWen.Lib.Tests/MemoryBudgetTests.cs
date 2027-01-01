using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using TianWen.Cli;
using TianWen.Lib.Astrometry.Catalogs;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Enhancement;
using TianWen.Lib.Imaging.Stacking;
using TianWen.Lib.Imaging.Workbench;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// The memory budget a stack plans against (<see cref="MemoryBudget"/>): one source of the RAM figure, a plan the stacker
/// keeps to and not a cap, never part of a step's key, and never a change to a pixel.
/// </summary>
public sealed class MemoryBudgetTests : IDisposable
{
    private const long SmallBudget = 64L * 1024 * 1024;

    // Small beside this computer's RAM, big enough for the staged plan of the 512 px test set (its output buffer is about 10 MB).
    private const long BitingBudget = 48L * 1024 * 1024;

    private readonly TempFolders _folders = new();

    public void Dispose() => _folders.Dispose();

    [Theory]
    [InlineData("1073741824", 1L << 30)]
    [InlineData("512MiB", 512L << 20)]
    [InlineData("8GiB", 8L << 30)]
    [InlineData("8 GB", 8L << 30)]
    [InlineData("1.5g", 3L << 29)]
    [InlineData("64k", 64L << 10)]
    public void ASizeParsesToBytes(string text, long expected)
    {
        MemoryBudget.TryParse(text, out var bytes).ShouldBeTrue();
        bytes.ShouldBe(expected);
    }

    [Theory]
    [InlineData("")]
    [InlineData("lots")]
    [InlineData("0")]
    [InlineData("-4GiB")]
    [InlineData("8XB")]
    public void ANonSizeIsRefused(string text) => MemoryBudget.TryParse(text, out _).ShouldBeFalse();

    [Fact]
    public void TheStatedBudgetIsTheRamEveryPlanningReadAnswers()
    {
        using var scope = MemoryBudget.Scope(new MemoryBudget(SmallBudget));

        HostSnapshot.Take(Path.GetTempPath(), Stopwatch.StartNew()).FreeRamBytes.ShouldBe(SmallBudget);
        var probe = Probe(frameCount: 100);
        probe.AvailableRamBytes.ShouldBe(SmallBudget);
        probe.FreeRamBytes.ShouldBe(SmallBudget);
    }

    /// <summary>What this program has let go of counts as used until a collection, so a plan that wants more than seems to be free has it given back first. A stated budget is an answer by itself.</summary>
    [Fact]
    public void APlanThatWantsMoreThanSeemsFreeHasWhatWasLetGoOfGivenBack()
    {
        var letGo = LetGoOfAnArray();

        MemoryBudget.Unstated.FreeFor(long.MaxValue).ShouldBeGreaterThan(0);

        letGo.IsAlive.ShouldBeFalse();
        new MemoryBudget(SmallBudget).FreeFor(long.MaxValue).ShouldBe(SmallBudget);
    }

    // Large enough to lie where only a full collection looks.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference LetGoOfAnArray() => new(new float[1 << 20]);

    [Fact]
    public void TheFrameCachePlansToFitUnderTheBudget()
    {
        const long frameBytes = 4_000_000;
        using (MemoryBudget.Scope(new MemoryBudget(SmallBudget)))
        {
            var cap = FrameCache.DecideCacheCap(frameCount: 1000, frameBytes);

            cap.ShouldBeGreaterThan(0);
            cap.ShouldBeLessThan(1000);
            (cap * frameBytes).ShouldBeLessThanOrEqualTo(SmallBudget);
        }

        // The scope ends with the using: a later plan is not held to it.
        MemoryBudget.Current.StatedBytes.ShouldBeNull();
    }

    [Fact]
    public void AStrategyPlanFitsTheBudgetItWasGiven()
    {
        using var scope = MemoryBudget.Scope(new MemoryBudget(SmallBudget));
        var probe = Probe(frameCount: 200);
        var budget = new ResourceBudget();

        var fit = StagedStrategy.Float16().Evaluate(probe, budget);

        fit.EstimatedRamBytes.ShouldBeLessThanOrEqualTo(budget.AllowedRam(probe));
    }

    [Fact]
    public async Task TheOptionParsesAndAStatedBudgetReachesTheOptions()
    {
        (await ResolveAsync()).MemoryBudgetBytes.ShouldBeNull();
        (await ResolveAsync("--memory-budget", "512MiB")).MemoryBudgetBytes.ShouldBe(512L << 20);
    }

    [Fact]
    public async Task ABadSizeIsRefusedByTheCommand()
    {
        var command = Command(_ => 0);
        var exit = await command.Parse([_folders.Create("bad-").FullName, "--memory-budget", "lots"])
            .InvokeAsync(cancellationToken: TestContext.Current.CancellationToken);

        exit.ShouldNotBe(0);
    }

    [Fact(Timeout = 300_000)]
    public async Task ASmallBudgetWritesTheSameMasterBytesAsNone()
    {
        var ct = TestContext.Current.CancellationToken;
        var frames = Path.Combine(_folders.Create("night-").FullName, "2026-12-21");
        var lights = Path.Combine(frames, "LIGHT");
        Directory.CreateDirectory(lights);
        StackingCloudEmptiedGroupTest.WriteFrames(lights, FrameType.Light, skyBackground: 100.0);

        async Task<string> StackAsync(long? budget)
        {
            var into = _folders.Create(budget is null ? "none-" : "budget-").FullName;
            var results = await new StackOperation(NullLogger<StackingPipeline>.Instance) { MemoryBudgetBytes = budget }
                .RunIntoAsync(new StackSettings { Strategy = IntegrationStrategyKind.Float16Staged }, [OperationInput.FromFile(frames)], into, say: null, ct);
            results.Outcome.Failure.ShouldBe(OperationFailure.None, results.Outcome.Message);
            return Directory.GetFiles(into, "master_*.fits", SearchOption.AllDirectories).OrderBy(p => p, StringComparer.Ordinal).First();
        }

        // Both runs state the staged strategy: the one the stack picks alone (every frame in RAM) is refused under a small
        // budget. The budget is the smallest the staged plan fits (its output buffer and a tile), so the stacker plans its
        // tiles and cache to it and a stated figure must still leave every pixel as it was.
        // The budget bites: against the set's own probe it allows less RAM than this computer does, and the staged plan still fits it.
        var unbudgetedAllowed = new ResourceBudget().AllowedRam(ProbeOfTheStackTestSet());
        using (MemoryBudget.Scope(new MemoryBudget(BitingBudget)))
        {
            var budgetProbe = ProbeOfTheStackTestSet();
            var allowed = new ResourceBudget().AllowedRam(budgetProbe);
            allowed.ShouldBeLessThan(unbudgetedAllowed, "the stated budget must change what the stacker may plan");
            StagedStrategy.Float16().Evaluate(budgetProbe, new ResourceBudget()).EstimatedRamBytes.ShouldBeLessThanOrEqualTo(allowed);
        }

        var without = await StackAsync(null);
        var with = await StackAsync(BitingBudget);

        Path.GetFileName(with).ShouldBe(Path.GetFileName(without));
        File.ReadAllBytes(with).ShouldBe(File.ReadAllBytes(without), "a budget is a plan, never a change to a pixel");
    }

    // The real StackOperation as the worker's catalog builds it: nothing sets its MemoryBudgetBytes, so the only way the pipeline
    // can plan to the worker's budget is the scope StepWorker opened. Returns the verb's exit code and its last line's text.
    private async Task<(int Exit, string Closing)> StackInWorkerAsync(string frames, long? budget)
    {
        var catalog = new OperationCatalog([new StackOperation(NullLogger<StackingPipeline>.Instance)]);
        var request = new StepRequest
        {
            Operation = StackOperation.Id,
            Inputs = [frames],
            Outputs = [new StepRequestOutput { Path = _folders.Create("worker-out-").FullName }],
            MemoryBudgetBytes = budget,
        };
        using var output = new StringWriter();

        var exit = await StepWorker.RunAsync(StepWorkerProtocol.Write(request), catalog, output, memoryBudgetBytes: null, TestContext.Current.CancellationToken);

        var last = output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)[^1];
        StepWorkerProtocol.TryRead(last, out var line).ShouldBeTrue(last);
        return (exit, line.Text);
    }

    private string FramesFolder()
    {
        var frames = Path.Combine(_folders.Create("night-").FullName, "2026-12-21");
        var lights = Path.Combine(frames, "LIGHT");
        Directory.CreateDirectory(lights);
        StackingCloudEmptiedGroupTest.WriteFrames(lights, FrameType.Light, skyBackground: 100.0);
        return frames;
    }

    [Fact(Timeout = 300_000)]
    public async Task TheBudgetTheWorkerIsToldReachesTheStackersPlanningNotJustTheStepsScope()
    {
        var frames = FramesFolder();

        var told = await StackInWorkerAsync(frames, budget: 1L << 20);
        var untold = await StackInWorkerAsync(frames, budget: null);

        untold.Exit.ShouldBe(StepWorker.ExitResult, untold.Closing);
        // A one-mebibyte budget cannot hold what the stack chose: the stacker's own check of this computer reads the stated RAM
        // (through the pipeline's scope), so the plan differs from the run with none, which succeeds.
        told.Exit.ShouldNotBe(StepWorker.ExitResult, "the budget the worker was told is the RAM the stacker plans against");
        // The exit is the plan's refusal (not a crash, which is ExitBroken) and its closing line says the memory could not hold it.
        told.Exit.ShouldBe(StepWorker.ExitRefused, told.Closing);
        told.Closing.ShouldContain("memory", Case.Insensitive, told.Closing);
    }

    [Fact]
    public void ABudgetBitesTheFrameCacheOfTheSetTheStackTestsUse()
    {
        // 512 x 512 floats a frame: a budget of a few frames' worth cuts the cache below the frame count that a computer's own
        // memory leaves whole.
        const long frameBytes = 512L * 512 * sizeof(float);
        const int frameCount = 12;
        var unbudgeted = FrameCache.DecideCacheCap(frameCount, frameBytes);
        int budgeted;
        using (MemoryBudget.Scope(new MemoryBudget(4 * frameBytes)))
        {
            budgeted = FrameCache.DecideCacheCap(frameCount, frameBytes);
        }

        unbudgeted.ShouldBe(frameCount);
        budgeted.ShouldBeLessThan(frameCount, "the plan differs under the budget");
    }

    // The 512 px set the stack tests write (StackingCloudEmptiedGroupTest.WriteFrames).
    private static IntegrationProbe ProbeOfTheStackTestSet() => IntegrationProbe.Snapshot(
        frameCount: CloudRejection.MinGradedForCloud, frameWidth: 512, frameHeight: 512, channelCount: 1, canvasWidth: 512, canvasHeight: 512,
        stagingDir: Path.GetTempPath(), sensorType: SensorType.Monochrome, stagingDiskKind: DiskKind.Ssd);

    private static IntegrationProbe Probe(int frameCount) => IntegrationProbe.Snapshot(
        frameCount: frameCount, frameWidth: 1000, frameHeight: 1000, channelCount: 1, canvasWidth: 1000, canvasHeight: 1000,
        stagingDir: Path.GetTempPath(), sensorType: SensorType.Monochrome, stagingDiskKind: DiskKind.Ssd);

    private static System.CommandLine.Command Command(Func<StackingOptions, int> sink) => new StackSubCommand(
        Substitute.For<IConsoleHost>(),
        NullLogger<StackingPipeline>.Instance,
        Substitute.For<ICelestialObjectDB>(),
        new SharpenPipeline(),
        Substitute.For<TianWen.Lib.Devices.IExternal>())
    {
        OptionsSink = sink,
    }.Build();

    private async Task<StackingOptions> ResolveAsync(params string[] args)
    {
        StackingOptions? resolved = null;
        var command = Command(options =>
        {
            resolved = options;
            return 0;
        });
        var exit = await command.Parse([_folders.Create("opts-").FullName, .. args]).InvokeAsync(cancellationToken: TestContext.Current.CancellationToken);
        exit.ShouldBe(0);
        return resolved.ShouldNotBeNull();
    }
}
