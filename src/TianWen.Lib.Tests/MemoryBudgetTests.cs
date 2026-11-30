using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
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

        var fit = new Float16StagedStrategy().Evaluate(probe, budget);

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
                .RunIntoAsync(new StackSettings(), [OperationInput.FromFile(frames)], into, say: null, ct);
            results.Outcome.Failure.ShouldBe(OperationFailure.None, results.Outcome.Message);
            return Directory.GetFiles(into, "master_*.fits", SearchOption.AllDirectories).OrderBy(p => p, StringComparer.Ordinal).First();
        }

        var without = await StackAsync(null);
        var with = await StackAsync(SmallBudget);

        Path.GetFileName(with).ShouldBe(Path.GetFileName(without));
        File.ReadAllBytes(with).ShouldBe(File.ReadAllBytes(without), "a budget is a plan, never a change to a pixel");
    }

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
