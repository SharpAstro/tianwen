using System;
using System.Collections.Concurrent;
using System.Numerics;
using System.Threading.Tasks;
using Shouldly;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Stacking;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>Where the telescope moved while a frame was exposed, each star is on it twice. It finds no place, says why, and is not what the others are laid on.</summary>
public class FrameThatShowsItsStarsTwiceTests
{
    // The first image has its share of the light, the second the rest, a few pixels off; either is found a third of a pixel off at most.
    internal static StarList Twice(StarList once, Vector2 by, float share = 0.5f)
    {
        var random = new Random(7);
        float Off() => (random.NextSingle() - 0.5f) * 0.6f;
        var twice = new ConcurrentBag<ImagedStar>();
        foreach (var star in once)
        {
            twice.Add(star with { Flux = share * star.Flux, XCentroid = star.XCentroid + Off(), YCentroid = star.YCentroid + Off() });
            twice.Add(star with { Flux = (1f - share) * star.Flux, XCentroid = star.XCentroid + by.X + Off(), YCentroid = star.YCentroid + by.Y + Off() });
        }
        return new StarList(twice);
    }

    [Theory]
    [InlineData(2.4f, -2.6f, 0.5f)] // as on six lights of M33
    [InlineData(0.2f, 5f, 0.5f)]
    [InlineData(-31f, 12f, 0.3f)]
    public async Task ItFindsNoPlaceAndSaysWhy(float byX, float byY, float share)
    {
        var (reference, photo, _) = RegisterLoopLittleInCommonTests.PairOf(seed: 3, stars: 700, share: 0.98f);
        var by = new Vector2(byX, byY);
        var frame = Twice(photo, by, share);
        using var loop = await RegisterLoop.CreateAsync(reference, FrameRegistration.DefaultQuadStars, 3000, 3000, TestContext.Current.CancellationToken);

        var asItWas = await loop.RegisterAsync(photo, FrameRegistration.MetricsFrom(photo), TestContext.Current.CancellationToken);
        var attempt = await loop.RegisterAsync(frame, FrameRegistration.MetricsFrom(frame), TestContext.Current.CancellationToken);

        asItWas.Skip.ShouldBe(RegisterLoop.SkipCause.None, "the same stars seen once have a place, or this test asks nothing");
        asItWas.TwiceBy.ShouldBeNull();
        attempt.Skip.ShouldBe(RegisterLoop.SkipCause.StarsTwice);
        (loop.SkippedStarsTwice, loop.Skipped).ShouldBe((1, 1));
        var apart = attempt.TwiceBy.ShouldNotBeNull();
        // Which of the two came first the frame does not say.
        MathF.Min(Vector2.Distance(apart, by), Vector2.Distance(-apart, by)).ShouldBeLessThan(0.2f);
    }

    /// <summary>With the first image much the brighter one the brightest stars are the same as on the others, and it had a place.</summary>
    [Fact]
    public async Task ItIsLeftOutToWhereItWouldFindAPlace()
    {
        var (reference, photo, _) = RegisterLoopLittleInCommonTests.PairOf(seed: 3, stars: 700, share: 0.98f);
        var frame = Twice(photo, new Vector2(4.6f, -2.9f), share: 0.95f);
        using var sorted = new SortedStarList(frame);
        using var others = new SortedStarList(reference);
        (await FrameRegistration.TryMatchAsync(sorted, others, FrameRegistration.DefaultQuadStars)).Solution.ShouldNotBeNull("its brightest stars have a place, or this test asks nothing");
        using var loop = await RegisterLoop.CreateAsync(reference, FrameRegistration.DefaultQuadStars, 3000, 3000, TestContext.Current.CancellationToken);

        (await loop.RegisterAsync(frame, FrameRegistration.MetricsFrom(frame), TestContext.Current.CancellationToken)).Skip.ShouldBe(RegisterLoop.SkipCause.StarsTwice);
    }

    /// <summary>Where every frame shows them twice the optics draw them so: the telescope never moved the same way each time, and there would be nothing left to stack.</summary>
    [Fact]
    public async Task WhereEveryFrameShowsThemTwiceNoneIsLeftOut()
    {
        var (reference, photo, place) = RegisterLoopLittleInCommonTests.PairOf(seed: 3, stars: 700, share: 0.98f);
        var by = new Vector2(2.4f, -2.6f);
        using var loop = await RegisterLoop.CreateAsync(Twice(reference, by), FrameRegistration.DefaultQuadStars, 3000, 3000, TestContext.Current.CancellationToken);
        var frame = Twice(photo, by);

        var attempt = await loop.RegisterAsync(frame, FrameRegistration.MetricsFrom(frame), TestContext.Current.CancellationToken);

        attempt.Skip.ShouldBe(RegisterLoop.SkipCause.None);
        RegisterLoopLittleInCommonTests.FarthestOff(attempt.Transform.ShouldNotBeNull(), place).ShouldBeLessThan(1f);
    }

    [Theory]
    [InlineData(20)]
    [InlineData(700)]
    [InlineData(9000)]
    public void AFrameThatShowsThemOnceIsNotTakenForOne(int stars)
    {
        for (var seed = 0; seed < 10; seed++)
        {
            FrameRegistration.TwiceBy(RegisterLoopLittleInCommonTests.PairOf(seed, stars, share: 0.98f).Photo).ShouldBeNull($"seed {seed}");
        }
    }

    [Fact]
    public void ItIsTheReferenceOnlyWhereThereIsNoOther()
    {
        var (once, photo, _) = RegisterLoopLittleInCommonTests.PairOf(seed: 5, stars: 700, share: 0.98f);
        var twice = Twice(photo, new Vector2(2.4f, -2.6f));
        static float Score(StarList frame) => FrameRegistration.ReferenceScore(FrameRegistration.MetricsFrom(frame));
        Score(twice).ShouldBeGreaterThan(Score(once), "it has twice as many stars to speak for it, or this test asks nothing");

        FrameRegistration.TryPickReference([twice, once], Score, static frame => frame, out var reference).ShouldBeTrue();
        reference.ShouldBeSameAs(once);
        FrameRegistration.TryPickReference([twice], Score, static frame => frame, out reference).ShouldBeTrue();
        reference.ShouldBeSameAs(twice);
        FrameRegistration.TryPickReference([once], static _ => float.NaN, static frame => frame, out reference).ShouldBeFalse();
    }
}
