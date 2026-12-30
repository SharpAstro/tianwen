using System;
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

/// <summary>
/// A frame that shares little sky with the reference has other brightest stars, so the shapes of the hundred brightest are not the same ones. It is tried again with more stars, held against
/// all of them, and stacked where it shares a third of its picture.
/// </summary>
public class RegisterLoopLittleInCommonTests
{
    private const int Side = 3000;

    // The sky the reference and the frame share holds faint stars alone, and the rest of either the bright ones: the hundred brightest of the two have not one in common.
    private static List<(Vector2 At, float Flux)> Sky(Random random, float share, int faint, int bright)
    {
        var from = (1f - share) * Side;
        var sky = new List<(Vector2 At, float Flux)>();
        for (var i = 0; i < faint; i++)
        {
            sky.Add((new Vector2(random.NextSingle() * (Side + from), random.NextSingle() * Side), 200f + (300f * random.NextSingle())));
        }
        for (var i = 0; i < bright; i++)
        {
            var x = random.NextSingle() * from;
            sky.Add((new Vector2(random.Next(2) == 0 ? x : Side + x, random.NextSingle() * Side), 5000f + (50_000f * random.NextSingle())));
        }
        return sky;
    }

    private static StarList Seen(Random random, List<(Vector2 At, float Flux)> sky, Matrix3x2 toPixels)
    {
        var seen = new ConcurrentBag<ImagedStar>();
        foreach (var (at, flux) in sky)
        {
            var pixel = Vector2.Transform(at, toPixels) + new Vector2((random.NextSingle() - 0.5f) * 0.4f, (random.NextSingle() - 0.5f) * 0.4f);
            // A faint star is missed now and then.
            if (pixel.X >= 0f && pixel.Y >= 0f && pixel.X < Side && pixel.Y < Side && (flux > 1000f || random.Next(6) > 0))
            {
                seen.Add(new ImagedStar(2f, 2f, 20f, flux, pixel.X, pixel.Y, 0.1f));
            }
        }
        return new StarList(seen);
    }

    private static Matrix3x2 PlaceOf(float share, float turn) =>
        Matrix3x2.CreateRotation(turn, new Vector2(Side / 2f, Side / 2f)) * Matrix3x2.CreateTranslation((1f - share) * Side, 0f);

    private static async Task<RegisterLoop.Attempt> RegisterAsync(int seed, float share, float turn, int faint, int bright, Action<RegisterLoop>? after = null)
    {
        var random = new Random(seed);
        var sky = Sky(random, share, faint, bright);
        Matrix3x2.Invert(PlaceOf(share, turn), out var toFrame).ShouldBeTrue();
        var reference = Seen(random, sky, Matrix3x2.Identity);
        var frame = Seen(random, sky, toFrame);
        using var loop = await RegisterLoop.CreateAsync(reference, FrameRegistration.DefaultQuadStars, Side, Side, TestContext.Current.CancellationToken);
        var attempt = await loop.RegisterAsync(frame, FrameRegistration.MetricsFrom(frame), TestContext.Current.CancellationToken);
        after?.Invoke(loop);
        return attempt;
    }

    private static float Between(Random random, float from, float to) => from + ((to - from) * random.NextSingle());

    internal static float FarthestOff(Matrix3x2 place, Matrix3x2 truth)
    {
        var farthest = 0f;
        foreach (var corner in (Vector2[])[Vector2.Zero, new(Side, 0f), new(0f, Side), new(Side, Side)])
        {
            farthest = MathF.Max(farthest, Vector2.Distance(Vector2.Transform(corner, place), Vector2.Transform(corner, truth)));
        }
        return farthest;
    }

    [Theory]
    [InlineData(1, 0.01f)]
    [InlineData(2, MathF.PI)] // after a meridian flip
    [InlineData(3, 0.6f)]
    public async Task AFrameWhoseBrightestStarsAreOthersIsPlacedByMoreOfThem(int seed, float turn)
    {
        var attempt = await RegisterAsync(seed, share: 0.5f, turn, faint: 900, bright: 260);

        attempt.Skip.ShouldBe(RegisterLoop.SkipCause.None);
        attempt.QuadStars.ShouldBeGreaterThan(FrameRegistration.DefaultQuadStars, "the first try finds nothing, or this test asks nothing");
        FarthestOff(attempt.Transform.ShouldNotBeNull(), PlaceOf(0.5f, turn)).ShouldBeLessThan(1.5f);
        attempt.FarOff.ShouldBeNull();
    }

    [Fact]
    public async Task AFrameThatSharesLessThanAThirdIsLeftOutAndSaysWhereItLies()
    {
        var attempt = await RegisterAsync(seed: 4, share: 0.2f, turn: 0.01f, faint: 1500, bright: 260, loop =>
        {
            loop.SkippedTooLittleInCommon.ShouldBe(1);
            loop.SkippedNoQuadFit.ShouldBe(0);
        });

        attempt.Skip.ShouldBe(RegisterLoop.SkipCause.TooLittleInCommon);
        attempt.Transform.ShouldBeNull("nothing that reads a skipped frame's transform may take it");
        attempt.InCommon.ShouldBe(0.2f, 0.01f);
        FarthestOff(attempt.FarOff.ShouldNotBeNull(), PlaceOf(0.2f, 0.01f)).ShouldBeLessThan(3f);
    }

    /// <summary>More stars make more shapes that look alike. None of these has any sky in common with its reference, and none is given a place.</summary>
    [Fact]
    public async Task AFrameOfAnotherSkyIsNeverPlaced()
    {
        for (var seed = 0; seed < 60; seed++)
        {
            var random = new Random(seed);
            var stars = 100 + (seed * 40);
            List<(Vector2 At, float Flux)> Another()
            {
                var sky = new List<(Vector2 At, float Flux)>();
                for (var i = 0; i < stars; i++)
                {
                    sky.Add((new Vector2(random.NextSingle() * Side, random.NextSingle() * Side), 200f / MathF.Pow(1f - random.NextSingle(), 1.1f)));
                }
                return sky;
            }
            using var loop = await RegisterLoop.CreateAsync(Seen(random, Another(), Matrix3x2.Identity), FrameRegistration.DefaultQuadStars, Side, Side, TestContext.Current.CancellationToken);
            var frame = Seen(random, Another(), Matrix3x2.Identity);

            var attempt = await loop.RegisterAsync(frame, FrameRegistration.MetricsFrom(frame), TestContext.Current.CancellationToken);

            attempt.Skip.ShouldBe(RegisterLoop.SkipCause.NoQuadFit, $"seed {seed}, {stars} stars");
            attempt.FarOff.ShouldBeNull();
        }
    }

    /// <summary>
    /// The stars of a photo and of its reference as a night of few stars gives them: a quarter of the faint ones missed in each, a tenth of what is found no star. And where the photo lies.
    /// </summary>
    internal static (StarList Reference, StarList Photo, Matrix3x2 Place) PairOf(int seed, int stars, float share)
    {
        var random = new Random(seed);
        var place = PlaceOf(share, (seed % 3) switch { 0 => 0.01f, 1 => MathF.PI, _ => random.NextSingle() * MathF.Tau });
        Matrix3x2.Invert(place, out var toFrame).ShouldBeTrue();
        var sky = new (Vector2 At, float Flux)[9 * stars];
        for (var i = 0; i < sky.Length; i++)
        {
            sky[i] = (new Vector2(Between(random, -Side, 2 * Side), Between(random, -Side, 2 * Side)), 200f / MathF.Pow(1f - random.NextSingle(), 1f / 1.1f));
        }
        StarList Found(Matrix3x2 toPixels)
        {
            var found = new ConcurrentBag<ImagedStar>();
            foreach (var (at, flux) in sky)
            {
                var pixel = Vector2.Transform(at, toPixels) + new Vector2(Between(random, -0.3f, 0.3f), Between(random, -0.3f, 0.3f));
                if (pixel.X >= 0f && pixel.Y >= 0f && pixel.X < Side && pixel.Y < Side && (flux >= 600f || random.Next(4) > 0))
                {
                    found.Add(new ImagedStar(2f, 2f, 20f, flux * Between(random, 0.85f, 1.15f), pixel.X, pixel.Y, 0.1f));
                }
            }
            for (var i = 0; i < stars / 10; i++)
            {
                found.Add(new ImagedStar(2f, 2f, 20f, Between(random, 200f, 800f), Between(random, 0f, Side), Between(random, 0f, Side), 0.1f));
            }
            return new StarList(found);
        }
        var reference = Found(Matrix3x2.Identity);
        return (reference, Found(toFrame), place);
    }

    /// <summary>How far off such a photo is placed, at the worst corner of it; null where it is not placed.</summary>
    internal static async Task<float?> PlaceAsync(int seed, int stars, float share)
    {
        var (reference, photo, place) = PairOf(seed, stars, share);
        using var loop = await RegisterLoop.CreateAsync(reference, FrameRegistration.DefaultQuadStars, Side, Side, TestContext.Current.CancellationToken);
        var attempt = await loop.RegisterAsync(photo, FrameRegistration.MetricsFrom(photo), TestContext.Current.CancellationToken);
        return (attempt.Transform ?? attempt.FarOff) is { } its ? FarthestOff(its, place) : null;
    }

    /// <summary>
    /// The first try placed about one in a hundred such photos 12 to 210 px off, on the word of a handful of stars or of those at one end of the photo. These are some of them, and none is now:
    /// each is found again where it lies, or left out.
    /// </summary>
    [Theory]
    [InlineData(150, 0.3f, new[] { 344, 408, 582, 1252, 3232 })]
    [InlineData(150, 0.5f, new[] { 311, 713, 1120, 2165, 2830 })]
    [InlineData(400, 0.15f, new[] { 554, 1932, 3748 })]
    [InlineData(400, 0.3f, new[] { 470, 560, 1016, 3572 })]
    public async Task APhotoThatAHandfulOfStarsPlaceWronglyIsNot(int stars, float share, int[] pairs)
    {
        foreach (var pair in pairs)
        {
            if (await PlaceAsync(pair, stars, share) is { } off)
            {
                off.ShouldBeLessThan(5f, $"pair {pair}");
            }
        }
    }
    [Theory]
    [InlineData(RegisterLoop.SkipCause.TooFewStars, "a: left out, 40 stars are too few to match")]
    [InlineData(RegisterLoop.SkipCause.NoQuadFit, "a: left out, 40 stars did not match the reference")]
    [InlineData(RegisterLoop.SkipCause.TooLittleInCommon, "a: left out, too little sky in common with the reference")]
    [InlineData(RegisterLoop.SkipCause.StarsTwice, "a: left out, every star twice, the telescope moved")]
    [InlineData(null, "a: left out, not a matched frame in the manifest")]
    public void ALightThatIsLeftOutSaysWhy(RegisterLoop.SkipCause? skip, string line)
        => StackingPipeline.LeftOutText("a", 40, skip).ShouldBe(line);

    [Theory]
    [InlineData(1f, 1f, true)]
    [InlineData(1f, -1f, true)] // a mirrored one keeps its size
    [InlineData(0.0004f, 0.0003f, false)] // the whole frame drawn together on one star
    [InlineData(0f, 0f, false)]
    [InlineData(40f, 40f, false)]
    public void AMatchThatDrawsAFrameTogetherIsNoPlace(float across, float down, bool keeps)
        => FrameRegistration.KeepsItsSize(Matrix3x2.CreateScale(across, down) * Matrix3x2.CreateTranslation(700f, 300f)).ShouldBe(keeps);

    [Theory]
    [InlineData(0f, 0f, 0f, 1f)]
    [InlineData(1500f, 0f, 0f, 0.5f)]
    [InlineData(-1500f, 1500f, 0f, 0.25f)]
    [InlineData(3000f, 0f, 0f, 0f)]
    [InlineData(0f, 0f, MathF.PI, 1f)]
    [InlineData(0f, 0f, MathF.PI / 4f, 0.8284271f)] // two squares turned by an eighth: an octagon of 2 (sqrt 2 - 1)
    public void TheShareInCommonIsTheAreaTheTwoShare(float x, float y, float turn, float expected)
        => CanvasGeometry.ShareInCommon(Matrix3x2.CreateRotation(turn, new Vector2(Side / 2f, Side / 2f)) * Matrix3x2.CreateTranslation(x, y), Side, Side).ShouldBe(expected, 1e-4f);
}
