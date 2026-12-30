using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using TianWen.Cli;
using TianWen.Lib.Astrometry.Catalogs;
using TianWen.Lib.Imaging.Enhancement;
using TianWen.Lib.Imaging.Stacking;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary><c>tianwen stack --device</c>: which card a stack is added up on, and what there is to choose from.</summary>
public sealed class StackDeviceOptionTests : IDisposable
{
    private readonly TempFolders _folders = new();

    public void Dispose() => _folders.Dispose();

    [Theory]
    [InlineData("auto", null)]
    [InlineData("cpu", "--device", "cpu")]
    [InlineData("gpu1", "--device", "gpu1")]
    [InlineData("1070", "--device", "1070")]
    public async Task TheLineSaysWhichDevice(string device, params string?[]? args)
    {
        var (exit, resolved, _) = await RunAsync(sink: true, [_folders.Create("device-").FullName, .. (args ?? []).OfType<string>()]);

        exit.ShouldBe(0);
        resolved.ShouldNotBeNull().Device.ShouldBe(ComputeDevice.Parse(device));
    }

    [Fact]
    public async Task Alone_ItListsTheDevicesAndAsksForNoFrames()
    {
        var (exit, resolved, host) = await RunAsync(sink: true, ["--device"]);

        exit.ShouldBe(0);
        resolved.ShouldBeNull("nothing was stacked");
        foreach (var line in CardsOfTheTest.Lines)
        {
            host.Received(1).WriteScrollable(line);
        }
    }

    /// <summary>Listing the cards and exiting 0 would read to a script as a finished stack.</summary>
    [Theory]
    [InlineData("--device")]
    [InlineData("--device", "--output", "x")]
    public async Task WithFramesAndNoDevice_ItIsRefused(params string[] args)
    {
        var (exit, resolved, host) = await RunAsync(sink: true, [_folders.Create("device-").FullName, .. args]);

        exit.ShouldNotBe(0);
        resolved.ShouldBeNull("nothing was stacked");
        host.DidNotReceive().WriteScrollable(Arg.Any<string>());
    }

    [Fact]
    public async Task WithNeither_TheFramesAreAskedFor()
    {
        var (exit, resolved, _) = await RunAsync(sink: true, []);

        exit.ShouldNotBe(0);
        resolved.ShouldBeNull();
    }

    /// <summary>Said before the first frame is read, for a stack takes minutes to come to its drizzle.</summary>
    [Fact]
    public async Task ACardThatIsNotThere_IsRefusedAtOnce()
    {
        var (exit, _, host) = await RunAsync(sink: false, [_folders.Create("device-").FullName, "--device", "gpu7"]);

        exit.ShouldBe(1);
        host.Received(1).WriteError("--device gpu7: " + CardsOfTheTest.WhyNot);
    }

    private static async Task<(int Exit, StackingOptions? Resolved, IConsoleHost Host)> RunAsync(bool sink, string[] args)
    {
        StackingOptions? resolved = null;
        var host = Substitute.For<IConsoleHost>();
        var command = new StackSubCommand(host, NullLogger<StackingPipeline>.Instance, Substitute.For<ICelestialObjectDB>(), new SharpenPipeline(), Substitute.For<TianWen.Lib.Devices.IExternal>(),
            graphicsCards: new CardsOfTheTest())
        {
            OptionsSink = !sink ? null : options =>
            {
                resolved = options;
                return 0;
            },
        }.Build();
        var exit = await command.Parse(args).InvokeAsync(cancellationToken: TestContext.Current.CancellationToken);
        return (exit, resolved, host);
    }

    private sealed class CardsOfTheTest : IGraphicsCards
    {
        public const string WhyNot = "no graphics card is gpu7";

        public static readonly ImmutableArray<string> Lines = ["gpu0  a card", "cpu   the processor"];

        public ImmutableArray<string> Describe() => Lines;

        public bool TryChoose(ComputeDevice device, [NotNullWhen(true)] out IGraphicsCard? card, [NotNullWhen(false)] out string? whyNot)
        {
            (card, whyNot) = (null, WhyNot);
            return false;
        }
    }
}
