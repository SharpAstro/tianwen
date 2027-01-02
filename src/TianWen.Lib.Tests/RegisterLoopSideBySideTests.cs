using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using Shouldly;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Stacking;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>Several frames are held against the reference at once (<see cref="RegisterLoop.PlaceAsync"/>) and counted afterwards, in their order.</summary>
public class RegisterLoopSideBySideTests
{
    /// <summary>A stack's log, its manifest and its census say of every frame what they said when one was taken after the other.</summary>
    [Fact]
    public async Task WhatIsToldOfFramesPlacedAtOnceIsWhatIsToldOneByOne()
    {
        var ct = TestContext.Current.CancellationToken;
        var (reference, photo, _) = RegisterLoopLittleInCommonTests.PairOf(seed: 3, stars: 700, share: 0.98f);
        StarList[] frames = [.. Enumerable.Range(0, 24).Select(i => (i % 4) switch
        {
            0 => photo,
            1 => new StarList(new ConcurrentBag<ImagedStar>(photo.Take(4 + (i / 8)))),
            2 => FrameThatShowsItsStarsTwiceTests.Twice(photo, new Vector2(2.4f, -2.6f - i)),
            // Of another sky, each of its own.
            _ => RegisterLoopLittleInCommonTests.PairOf(seed: 100 + i, stars: 400 + (20 * i), share: 0.98f).Photo,
        })];
        using var oneByOne = await RegisterLoop.CreateAsync(reference, FrameRegistration.DefaultQuadStars, 3000, 3000, ct);
        var expected = new List<RegisterLoop.Attempt>();
        foreach (var frame in frames)
        {
            expected.Add(await oneByOne.RegisterAsync(frame, FrameRegistration.MetricsFrom(frame), ct));
        }
        expected.Select(static attempt => attempt.Skip).Distinct().Count().ShouldBe(4, "premise: frames of every fate that these can have");

        using var atOnce = await RegisterLoop.CreateAsync(reference, FrameRegistration.DefaultQuadStars, 3000, 3000, ct);
        var placed = await Task.WhenAll(frames.Select(frame => Task.Run(() => atOnce.PlaceAsync(frame, ct), ct)));

        (atOnce.Skipped, atOnce.MeasureCensus()).ShouldBe((0, null), "a frame is counted when its turn comes, and not as it is placed");
        for (var i = 0; i < frames.Length; i++)
        {
            atOnce.Count(placed[i], frames[i].Count, FrameRegistration.MetricsFrom(frames[i])).ShouldBe(expected[i], $"frame {i}");
        }
        atOnce.SkippedFor.ShouldBe(oneByOne.SkippedFor);
        var (census, expectedCensus) = (atOnce.MeasureCensus().ShouldNotBeNull(), oneByOne.MeasureCensus().ShouldNotBeNull());
        census.StarHistogram.ToArray().ShouldBe(expectedCensus.StarHistogram.ToArray());
        census.QuadHistogram.ToArray().ShouldBe(expectedCensus.QuadHistogram.ToArray());
        (census with { StarHistogram = expectedCensus.StarHistogram, QuadHistogram = expectedCensus.QuadHistogram }).ShouldBe(expectedCensus);
    }
}
