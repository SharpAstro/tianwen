using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Shouldly;
using TianWen.Compute;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Stacking;
using Vortice.Vulkan;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// A drizzle added up on a graphics card is the processor's to the bit, whatever the card: the programs keep to operations that are exactly rounded everywhere, and to an order (TianWen.Compute's
/// Shaders/drizzle.glsl). In CI the card is Mesa's, played by the processor.
/// </summary>
[Collection(GpuCollection.Name)]
public sealed class CardDrizzleTests(ITestOutputHelper output)
{
    // One for all tests, and kept to the end of the process: opening and closing Vulkan again and again is what Mesa's card has died of at the exit (OffscreenGpuFixtureBase).
    private static readonly Lazy<(VulkanCards? Cards, string? WhyNone)> Found = new(static () => (VulkanCards.Find(out var whyNone), whyNone));

    [Fact]
    public void EveryCardOfThisComputer_AddsUpAsTheProcessorDoes()
    {
        var cards = Cards();
        foreach (var card in cards.Cards)
        {
            output.WriteLine($"gpu{card.Number}: {card.Name}, {card.Kind}, {card.Bytes >> 20} MB{(card.WhyNot is { } why ? $", {why}" : "")}");
            if (card.WhyNot is null)
            {
                CardCheck.Fails(cards, card).ShouldBeNull(card.Name);
            }
        }
    }

    /// <summary>Windows lists a card twice, behind its maker's driver and behind Microsoft's: gpu0 and gpu1 are two cards all the same, and one with Microsoft's driver alone is still there.</summary>
    [Fact]
    public void ACardIsListedOnce()
    {
        CardInfo[] listed =
        [
            Card("Fast 9000", throughDirect3D: false), Card("Microsoft Direct3D12 (Fast 9000)", throughDirect3D: true), Card("Small 630", throughDirect3D: false),
            Card("Microsoft Direct3D12 (Small 630)", throughDirect3D: true), Card("Microsoft Direct3D12 (Without a driver)", throughDirect3D: true),
        ];

        VulkanCards.EachOnce([.. listed]).Select(static card => (card.Number, card.Name)).ShouldBe([(0, "Fast 9000"), (1, "Small 630"), (2, "Microsoft Direct3D12 (Without a driver)")]);

        static CardInfo Card(string name, bool throughDirect3D) => new(0, name, VkPhysicalDeviceType.DiscreteGpu, 1 << 30, false, null, throughDirect3D, default);
    }

    /// <summary>The whole strategy on the card, and the master with its two halves at once, as the dataset bake asks for them: the masters, their coverage, their standard errors and what was left
    /// out are those of the processor. Of frames as they are, and of frames that a stack puts on its level, each at a contrast of its own and counting as much as it should.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AStackOnACard_IsTheProcessors(bool atOneContrast)
    {
        const int Frames = 60;
        var ct = TestContext.Current.CancellationToken;
        var cards = Cards();
        var info = cards.Cards.FirstOrDefault(static card => card.WhyNot is null) ?? Skipped<CardInfo>("no card here can compute");
        var (width, height) = DrizzleParallelBitIdentityTests.CanvasFor("rotation", Frames);
        var frames = Enumerable.Range(0, Frames).Select(static f => new RawBayerFrame(DrizzleParallelBitIdentityTests.Frame(f), DrizzleParallelBitIdentityTests.TransformFor("rotation", f))).ToList();
        // Every third one bent, as in a mosaic: it goes to the card patch by patch.
        for (var f = 0; f < Frames; f += 3)
        {
            var (raw, toCanvas) = (frames[f].RawCfa, frames[f].TransformToCanvas);
            frames[f] = frames[f] with
            {
                Bent = LightPatches.Bent(raw.Width, raw.Height, (x, y) => Vector2.Transform(new Vector2((float)(x + (1e-5 * x * y)), (float)(y - (8e-6 * x * x))), toCanvas) is var at ? (at.X, at.Y) : null, side: 32),
            };
        }
        var all = Enumerable.Range(0, Frames).ToImmutableArray();
        DrizzleSubset[] subsets =
        [
            new(all, StackingPipeline.BuildRejector(Frames)),
            new([.. all.Where(static i => i % 2 == 0)], StackingPipeline.BuildRejector(Frames / 2)),
            new([.. all.Where(static i => i % 2 == 1)], StackingPipeline.BuildRejector(Frames / 2)),
        ];
        if (atOneContrast)
        {
            var rng = new Random(11);
            for (var f = 0; f < Frames; f++)
            {
                frames[f] = frames[f] with
                {
                    Contrast = new FrameContrast(new Vector3(0.0021f, 0.0017f, 0.0019f) * (0.8f + (0.4f * rng.NextSingle())), new Vector3(0.5f + rng.NextSingle(), 0.5f + rng.NextSingle(), 0.5f + rng.NextSingle())),
                };
            }
        }
        var job = DrizzleParallelBitIdentityTests.Job(frames, null, width, height);
        job = job with { Options = job.Options with { ApplyNormalization = atOneContrast } };

        var expected = await new DrizzleStrategy().RunSubsetsAsync(job, subsets, ct);
        var onTheCard = await new DrizzleStrategy().RunSubsetsAsync(job with { Card = new GraphicsCard(cards, info), CardOnly = true }, subsets, ct);

        for (var t = 0; t < subsets.Length; t++)
        {
            var (a, b) = (onTheCard[t], expected[t]);
            (a.DrizzleRejectedDeposits, a.DrizzleTotalDeposits).ShouldBe((b.DrizzleRejectedDeposits, b.DrizzleTotalDeposits), $"target {t}");
            b.DrizzleRejectedDeposits.ShouldBeGreaterThan(0, "there are outliers to leave out");
            ShouldBeTheSame(a.Master, b.Master, $"master {t}");
            ShouldBeTheSame(a.Coverage.ShouldNotBeNull(), b.Coverage.ShouldNotBeNull(), $"coverage {t}");
            ShouldBeTheSame(a.StandardError.ShouldNotBeNull(), b.StandardError.ShouldNotBeNull(), $"standard error {t}");
        }
    }

    /// <summary>A wait that timed out is a result above zero, which <c>CheckResult</c> lets pass: the sums would be taken for done while the card is at work on them.</summary>
    [Theory]
    [InlineData(VkResult.Timeout)]
    [InlineData(VkResult.ErrorDeviceLost)]
    public void AWaitThatDoesNotSucceed_IsTheCardGivingUp(VkResult waited)
    {
        Should.Throw<VkException>(() => Card.Answered(waited, "a card")).Message.ShouldContain("a card");
        Should.NotThrow(() => Card.Answered(VkResult.Success, "a card"));
    }

    /// <summary><c>auto</c> goes on to the next card where one will not do, and the log says why it was not the first.</summary>
    [Fact]
    public void ACardThatIsPassedOver_IsSaidInTheLog()
    {
        ImmutableArray<CardInfo> cards =
        [
            new(0, "Fast 9000", VkPhysicalDeviceType.DiscreteGpu, 8L << 30, false, null, false, default),
            new(1, "Small 630", VkPhysicalDeviceType.IntegratedGpu, 1 << 30, false, null, false, default),
        ];
        var log = new Lines();

        var chosen = GraphicsCards.Choose(cards, ComputeDevice.Auto, static card => card.Number == 0 ? "3 numbers of its check are not the processor's" : null, log, out var whyNot);

        chosen.ShouldNotBeNull().Number.ShouldBe(1);
        whyNot.ShouldBeNull();
        log.Said.ShouldHaveSingleItem().ShouldContain("gpu0, Fast 9000: 3 numbers of its check are not the processor's");
    }

    /// <summary>An adder lets go of its card itself where it cannot be made, so whoever opened the card does not do so a second time.</summary>
    [Fact]
    public void ACardWhoseAdderCannotBeMade_IsLetGoOfOnce()
    {
        var cards = Cards();
        var info = cards.Cards.FirstOrDefault(static card => card.WhyNot is null) ?? Skipped<CardInfo>("no card here can compute");
        Card? handed = null;
        IGraphicsCard card = new GraphicsCard(cards, info, (opened, _, _, _, _) =>
        {
            handed = opened;
            opened.Dispose();
            throw new VkException(VkResult.ErrorOutOfDeviceMemory, "no room after all");
        });

        card.TryDrizzle(150, 112, 0.5f, [null], out var whyNot).ShouldBeNull();

        whyNot.ShouldNotBeNull().ShouldContain("no room after all");
        handed.ShouldNotBeNull().Disposals.ShouldBe(1);
    }

    private sealed class Lines : ILogger
    {
        public List<string> Said { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Said.Add(formatter(state, exception));
    }

    private static VulkanCards Cards() => Found.Value.Cards ?? Skipped<VulkanCards>(Found.Value.WhyNone ?? "no Vulkan here");

    private static T Skipped<T>(string why)
    {
        Assert.Skip(why);
        throw new InvalidOperationException("not reached");
    }

    private static void ShouldBeTheSame(Image actual, Image expected, string what)
    {
        for (var c = 0; c < expected.ChannelCount; c++)
        {
            MemoryMarshal.AsBytes(actual.GetChannelSpan(c)).SequenceEqual(MemoryMarshal.AsBytes(expected.GetChannelSpan(c))).ShouldBeTrue($"{what}, channel {c}");
        }
    }
}
