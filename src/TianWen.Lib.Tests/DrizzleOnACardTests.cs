using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Shouldly;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Stacking;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>What the stacker does with a graphics card that cannot add its drizzle up, or gives up in the middle of it. That a real one gives the processor's sums is TianWen.Lib.Tests.Gpu's to say.</summary>
public class DrizzleOnACardTests
{
    private const int Frames = 60;

    /// <summary>A driver can be reset at any time: the frames are still there, so the processor starts over and the stack is the one it would have made.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(17)]
    [InlineData(Frames + 5)] // in the second pass, with the first one's sums gone with the card
    public async Task ACardThatGivesUp_LeavesTheStackToTheProcessor(int after)
    {
        var ct = TestContext.Current.CancellationToken;
        var job = Job();
        var expected = await new DrizzleStrategy().RunAsync(job, ct);

        var card = new CardOfTheTest((w, h, halfDrop, clips) => new GivesUp(after, new ProcessorDrizzle(w, h, halfDrop, clips)));
        var stack = await new DrizzleStrategy().RunAsync(job with { Card = card }, ct);

        card.Asked.ShouldBe(1);
        ShouldBeTheSame(stack, expected);
    }

    [Fact]
    public async Task ACardWithTooLittleMemory_LeavesTheStackToTheProcessor()
    {
        var ct = TestContext.Current.CancellationToken;
        var job = Job();
        var card = new CardOfTheTest(static (_, _, _, _) => null);

        ShouldBeTheSame(await new DrizzleStrategy().RunAsync(job with { Card = card }, ct), await new DrizzleStrategy().RunAsync(job, ct));

        card.Asked.ShouldBe(1);
    }

    /// <summary>Whoever names a card wants to know that it did the work, so nobody else does it instead.</summary>
    [Fact]
    public async Task ACardThatWasAskedForAndCannot_EndsTheStack()
    {
        var ct = TestContext.Current.CancellationToken;
        var job = Job() with { CardOnly = true };

        var full = new CardOfTheTest(static (_, _, _, _) => null);
        (await Should.ThrowAsync<InvalidOperationException>(async () => await new DrizzleStrategy().RunAsync(job with { Card = full }, ct))).Message.ShouldContain(CardOfTheTest.WhyNot);

        var lost = new CardOfTheTest(static (w, h, halfDrop, clips) => new GivesUp(3, new ProcessorDrizzle(w, h, halfDrop, clips)));
        await Should.ThrowAsync<DrizzleAdderException>(async () => await new DrizzleStrategy().RunAsync(job with { Card = lost }, ct));
    }

    /// <summary>
    /// A cell of few frames is judged together with its neighbours, which no card does. That is no fault of a card's, so it ends nobody's stack who asked for one, as a stack that is demosaiced does not: the processor
    /// does the work, and whoever asked is told.
    /// </summary>
    [Theory]
    [InlineData(12, false)]
    [InlineData(12, true)]
    [InlineData(DrizzleClip.LeastForACellAlone, true)]
    public async Task FewFramesAreTheProcessors(int count, bool cardOnly)
    {
        var ct = TestContext.Current.CancellationToken;
        var few = count < DrizzleClip.LeastForACellAlone;
        var job = Job(count);
        var card = new CardOfTheTest(static (w, h, halfDrop, clips) => new ProcessorDrizzle(w, h, halfDrop, clips));
        var logger = new RecordingLogger();

        var stack = await new DrizzleStrategy().RunAsync(job with { Card = card, CardOnly = cardOnly, Logger = logger }, ct);

        card.Asked.ShouldBe(few ? 0 : 1);
        ShouldBeTheSame(stack, await new DrizzleStrategy().RunAsync(job, ct));
        logger.Entries.Where(static entry => entry.Message.Contains("judged together with its neighbours, which the test's card does not do")).Select(static entry => entry.Level)
            .ShouldBe(few ? [cardOnly ? LogLevel.Warning : LogLevel.Information] : []);
    }

    [Theory]
    [InlineData("auto", ComputeDeviceKind.Auto, null, null, "auto")]
    [InlineData("", ComputeDeviceKind.Auto, null, null, "auto")]
    [InlineData("CPU", ComputeDeviceKind.Processor, null, null, "cpu")]
    [InlineData("gpu", ComputeDeviceKind.Card, null, null, "gpu")]
    [InlineData("gpu1", ComputeDeviceKind.Card, 1, null, "gpu1")]
    [InlineData("GPU12", ComputeDeviceKind.Card, 12, null, "gpu12")]
    [InlineData(" GTX 1070 ", ComputeDeviceKind.Card, null, "GTX 1070", "GTX 1070")]
    [InlineData("gpu-z", ComputeDeviceKind.Card, null, "gpu-z", "gpu-z")]
    public void ADeviceIsNamedInTheWordsOfRcAstro_OrByAPartOfItsName(string text, ComputeDeviceKind kind, int? number, string? name, string word)
    {
        var device = ComputeDevice.Parse(text);

        device.ShouldBe(new ComputeDevice(kind, number, name));
        device.ToString().ShouldBe(word);
        ComputeDevice.Parse(device.ToString()).ShouldBe(device);
    }

    private static IntegrationJob Job(int count = Frames)
    {
        var (width, height) = DrizzleParallelBitIdentityTests.CanvasFor("rotation", count);
        var frames = Enumerable.Range(0, count).Select(static f => new RawBayerFrame(DrizzleParallelBitIdentityTests.Frame(f), DrizzleParallelBitIdentityTests.TransformFor("rotation", f))).ToList();
        return DrizzleParallelBitIdentityTests.Job(frames, StackingPipeline.BuildRejector(count), width, height);
    }

    private static void ShouldBeTheSame(IntegrationResult actual, IntegrationResult expected)
    {
        (actual.DrizzleRejectedDeposits, actual.DrizzleTotalDeposits, actual.FrameCount).ShouldBe((expected.DrizzleRejectedDeposits, expected.DrizzleTotalDeposits, expected.FrameCount));
        Planes(actual.Master, expected.Master, "master");
        Planes(actual.Coverage.ShouldNotBeNull(), expected.Coverage.ShouldNotBeNull(), "coverage");
        Planes(actual.StandardError.ShouldNotBeNull(), expected.StandardError.ShouldNotBeNull(), "standard error");

        static void Planes(Image actual, Image expected, string what)
        {
            for (var c = 0; c < expected.ChannelCount; c++)
            {
                MemoryMarshal.AsBytes(actual.GetChannelSpan(c)).SequenceEqual(MemoryMarshal.AsBytes(expected.GetChannelSpan(c))).ShouldBeTrue($"{what}, channel {c}");
            }
        }
    }

    private sealed class CardOfTheTest(Func<int, int, float, IReadOnlyList<DrizzleClip?>, IDrizzleAdder?> drizzle) : IGraphicsCard
    {
        public const string WhyNot = "no room to swing a cat";

        public string Name => "the test's card";

        public int Asked { get; private set; }

        IDrizzleAdder? IGraphicsCard.TryDrizzle(int canvasWidth, int canvasHeight, float halfDrop, IReadOnlyList<DrizzleClip?> clips, out string? whyNot)
        {
            Asked++;
            var adder = drizzle(canvasWidth, canvasHeight, halfDrop, clips);
            whyNot = adder is null ? WhyNot : null;
            return adder;
        }
    }

    /// <summary>Adds up as told, and is lost at the frame after the first <paramref name="after"/>.</summary>
    private sealed class GivesUp(int after, IDrizzleAdder adder) : IDrizzleAdder
    {
        private int _added;

        public void Add(in DrizzleFrame frame, IReadOnlyList<DrizzleShare> shares)
        {
            if (_added++ == after)
            {
                throw new DrizzleAdderException("the test's card was reset", new InvalidOperationException("device lost"));
            }
            adder.Add(frame, shares);
        }

        public void EndMoments() => adder.EndMoments();

        public DrizzlePlanes End(int target) => adder.End(target);

        public void Dispose() => adder.Dispose();
    }
}
