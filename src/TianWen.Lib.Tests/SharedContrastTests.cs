using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using Shouldly;
using TianWen.Lib.Geometry;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Stacking;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// The frames of a drizzle at one contrast (<see cref="SharedContrast"/>). A night whose sky fell by a fifth gave its last frames a fifth more contrast than its first, and in a bright nebula, where
/// neighbouring cells are fed by different frames, that was a grid of dots: Orion's core on 31 lights of 2022-12-03.
/// </summary>
public class SharedContrastTests(ITestOutputHelper output)
{
    private const int Size = 256, Margin = 8, Canvas = Size + (2 * Margin);
    private const float Full = 65535f, Target = 0.5f;

    // The nebula's bright core: so steep that its blocks say nothing of the sky (LocalSky.SteepBlocks), as Orion's do.
    private static readonly Vector2 Core = new(Canvas / 2f, Canvas / 2f);
    private const float CoreWidth = 9f, CorePeak = 14_000f;
    private static readonly Vector3 NebulaColour = new(1f, 0.8f, 0.5f);

    /// <summary>Seven by seven stars round the nebula, no two alike in brightness and place between the pixels.</summary>
    private static readonly (Vector2 At, float Peak, Vector3 Colour)[] Stars =
        [.. from row in Enumerable.Range(0, 7)
            from column in Enumerable.Range(0, 7)
            where Math.Abs(row - 3) > 1 || Math.Abs(column - 3) > 1
            let i = (7 * row) + column
            select (new Vector2(Margin + 18 + (36 * column) + (0.37f * (i % 5)), Margin + 18 + (36 * row) + (0.29f * (i % 7))), 2500f * MathF.Pow(1.045f, i),
                new Vector3(0.6f + (0.1f * (i % 6)), 1f, 1.3f - (0.12f * (i % 7))))];

    /// <summary>What a night did to a frame: where it lies, its sky, how much of the light came through, and how wide it draws a star.</summary>
    private sealed record Seen(Vector2 Moved, Vector3 Sky, Vector3 Through, float Fwhm = 2.8f, float NoiseOfSky = 0.4f);

    [Theory]
    [InlineData(20, true)]
    [InlineData(20, false)]
    [InlineData(40, true)]
    public async Task ASkyThatFellLeavesNoDotsInABrightNebula(int count, bool levelsLocalSky)
    {
        var night = Enumerable.Range(0, count).Select(i => new Seen(PlaceOf(i * 4 / count), new Vector3(3000f, 4000f, 3400f) * (1f - (0.2f * i / (count - 1))), Vector3.One));
        var frames = night.Select(Draw).ToList();

        var before = await StackAsync(frames, levelsLocalSky);
        var after = await StackAsync(AtOneContrast(frames), levelsLocalSky);
        for (var c = 0; c < 3; c++)
        {
            var (was, now) = (ContrastApart(before, c), ContrastApart(after, c));
            output.WriteLine($"colour {c}: the four cells of the pattern show the nebula {100 * was:0.0} % apart by the sky, {100 * now:0.00} % by the stars");
            was.ShouldBeGreaterThan(0.1, "or the night shows no dots, and this test says nothing");
            now.ShouldBeLessThan(0.01);
        }
    }

    [Fact]
    public async Task CloudThatTookHalfOfTheLightChangesNothingEither()
    {
        // The sky of the later half is as bright, for the cloud is lit from below, and half of the light comes through.
        var night = Enumerable.Range(0, 20).Select(i => new Seen(PlaceOf(i / 5), new Vector3(3000f, 4000f, 3400f), i < 10 ? Vector3.One : new Vector3(0.55f, 0.5f, 0.45f)));
        var after = await StackAsync(AtOneContrast([.. night.Select(Draw)]), levelsLocalSky: true);
        for (var c = 0; c < 3; c++)
        {
            ContrastApart(after, c).ShouldBeLessThan(0.015);
        }
    }

    /// <summary>The sky stays on its level whatever the starlight says, or it would step where a frame ends.</summary>
    [Fact]
    public void TheSkyIsOnTheLevelAndTheStarlightAtTheContrast()
    {
        int[,] pattern = { { 0, 1 }, { 1, 2 } };
        var stats = new Normalizer.CfaNormalizationStats(new([100f], [1100f]), new([100f], [2100f]), new([100f], [900f]));
        var level = CfaLevel.AtContrast(stats, new FrameContrast(new Vector3(0.002f, 0.001f, 0.0005f), new Vector3(1.5f, 1f, 0.5f)), Target, pattern);

        level.Of(1100f, 0).ShouldBe(Target, 1e-6f);
        level.Of(2100f, 1).ShouldBe(Target, 1e-6f);
        level.Of(2100f, 2).ShouldBe(Target, 1e-6f);
        level.Of(900f, 3).ShouldBe(Target, 1e-6f);
        (level.Of(2100f, 0) - Target).ShouldBe(1f, 1e-5f, "a thousand counts over the sky are 1 at 0.002 for the level of 0.5");
        (level.Of(1900f, 3) - Target).ShouldBe(0.25f, 1e-5f);
        level.Counts.ToArray().ShouldBe([1.5f, 1f, 1f, 0.5f]);
        CfaLevel.Normalised(stats, Target, pattern).Counts.ToArray().ShouldBe([1f, 1f, 1f, 1f]);
    }

    [Fact]
    public void AFrameIsAsBrightAsItsStarsInEachColour()
    {
        Vector3[] through = [Vector3.One, new(0.97f, 0.95f, 0.9f), new(0.8f, 0.8f, 0.8f), new(1.05f, 1.02f, 1.1f)];
        // Moved, under a brighter sky and in other seeing: none of it is starlight.
        var frames = through.Select((share, i) => Draw(new Seen(new Vector2(Margin + (0.37f * i), Margin - (0.61f * i)), new Vector3(3000f, 4000f, 3400f) * (1f + (0.1f * i)), share, Fwhm: 2.6f + (0.4f * i)), i)).ToArray();

        var shares = SharedContrast.Starlight([.. frames.Select(frame => (BrightnessOf(frame).Stars, frame.Frame.Place))]);

        for (var i = 0; i < frames.Length; i++)
        {
            var share = shares[i].ShouldNotBeNull() / shares[0].ShouldNotBeNull();
            output.WriteLine($"frame {i}: {share} read, {through[i]} drawn");
            for (var c = 0; c < 3; c++)
            {
                share[c].ShouldBe(through[i][c], 0.015f * through[i][c]);
            }
        }
    }

    [Fact]
    public void AFrameSaysHowBrightItsSkyIsAndHowMuchItScatters()
    {
        var sky = new Vector3(3000f, 4000f, 2000f);
        var shown = BrightnessOf(Draw(new Seen(new Vector2(Margin, Margin), sky, Vector3.One), 1));
        for (var c = 0; c < 3; c++)
        {
            shown.Sky[c].ShouldBe(sky[c], 0.02f * sky[c]);
            // Among the sides of so many stars: with them a tenth more is read.
            shown.Noise[c].ShouldBe(0.4f * MathF.Sqrt(sky[c]), 0.05f * 0.4f * MathF.Sqrt(sky[c]));
        }
        // A star beside the edge has no ring round it for its sky, and one that is burnt out has lost light.
        shown.Stars.Length.ShouldBeInRange(20, Stars.Length);
        var (width, burnt) = (2.8f / 2.3548f, Draw(new Seen(new Vector2(Margin, Margin), sky, new Vector3(9f)), 1));
        BrightnessOf(burnt).Stars.Length.ShouldBeLessThan(shown.Stars.Length - 10, "nine times the light burns the brighter half out");
        foreach (var star in shown.Stars)
        {
            var drawn = Stars.MinBy(s => Vector2.Distance(s.At - new Vector2(Margin), star.At));
            (star.Light.Y / (2f * MathF.PI * width * width * drawn.Peak * drawn.Colour.Y)).ShouldBe(1f, 0.06f);
        }
    }

    [Fact]
    public void FramesAreComparedByTheStarsTheyShareAlongAMosaic()
    {
        // Three frames side by side, each sharing a third with the next: the one at the far end has no star of the first, which shows the most, and it comes before the one between them.
        var sky = Field(900, wide: 700);
        var frames = new[] { (From: 0f, Faintest: 0f, Share: new Vector3(1f, 1f, 1f)), (From: 400f, Faintest: 9000f, Share: new Vector3(0.7f, 0.75f, 0.65f)), (From: 200f, Faintest: 9000f, Share: new Vector3(0.9f, 0.85f, 0.8f)) }
            .Select(frame => (sky.Where(star => star.At.X >= frame.From && star.At.X < frame.From + 300f && star.Light.Y >= frame.Faintest)
                    .Select(star => new StarLight(star.At - new Vector2(frame.From, 0f), star.Light * frame.Share)).ToImmutableArray(),
                LightPatches.InOnePiece(300, 300, Matrix3x2.CreateTranslation(frame.From, 0f)))).ToArray();

        var shares = SharedContrast.Starlight(frames);

        shares[0].ShouldBe(Vector3.One, "the others are compared with the one that shows the most stars");
        ShouldBeAbout(shares[1].ShouldNotBeNull(), new Vector3(0.7f, 0.75f, 0.65f), 1e-3f);
        ShouldBeAbout(shares[2].ShouldNotBeNull(), new Vector3(0.9f, 0.85f, 0.8f), 1e-3f);
    }

    [Fact]
    public void AFrameWithoutStarsInCommonHasNoShareAndTheRestKeepTheirs()
    {
        var stars = Field(60, wide: 300);
        var place = LightPatches.InOnePiece(300, 300, Matrix3x2.Identity);
        ImmutableArray<StarLight> few = [.. stars.Take(SharedContrast.LeastStars - 1)];
        ImmutableArray<StarLight> others = [.. Field(60, wide: 300, seed: 9)];

        // Neither the first nor the last of them has what the others could be compared with.
        var shares = SharedContrast.Starlight([([], place), (few, place), (stars, place), ([.. stars.Select(static star => star with { Light = star.Light * 0.5f })], place), (others, place)]);

        shares[0].ShouldBeNull("it shows no star");
        shares[1].ShouldBeNull("eleven stars are too few");
        shares[4].ShouldBeNull("its stars are others");
        ShouldBeAbout(shares[3].ShouldNotBeNull() / shares[2].ShouldNotBeNull(), new Vector3(0.5f), 1e-4f);
    }

    /// <summary>Stars that contradict each other say nothing: a share that may be a tenth off is worse than the frame's sky.</summary>
    [Fact]
    public void AFrameWhoseStarsContradictEachOtherHasNoShare()
    {
        var random = new Random(5);
        var stars = Field(40, wide: 300);
        var place = LightPatches.InOnePiece(300, 300, Matrix3x2.Identity);
        ImmutableArray<StarLight> Seen(float scatter) => [.. stars.Select(star => star with { Light = star.Light * (1f + (scatter * Gaussian(random))) })];

        SharedContrast.Starlight([(stars, place), (Seen(0.6f), place)])[1].ShouldBeNull("forty stars that scatter by 60 % say it to a tenth");
        ShouldBeAbout(SharedContrast.Starlight([(stars, place), (Seen(0.05f), place)])[1].ShouldNotBeNull(), Vector3.One, 0.03f);
    }

    /// <summary>A variable star, a neighbour that seeing brings in and a cosmic ray are a few of many: the share stays what the rest say.</summary>
    [Fact]
    public void AFewStarsThatAreOffDoNotMoveTheShare()
    {
        var random = new Random(3);
        var stars = Field(120, wide: 300);
        var place = LightPatches.InOnePiece(300, 300, Matrix3x2.Identity);
        ImmutableArray<StarLight> seen = [.. stars.Select((star, i) => star with { Light = star.Light * (i % 20 == 0 ? 4f : 0.8f * (1f + (0.02f * ((float)random.NextDouble() - 0.5f)))) })];

        var shares = SharedContrast.Starlight([(stars, place), (seen, place)]);

        ShouldBeAbout(shares[1].ShouldNotBeNull() / shares[0].ShouldNotBeNull(), new Vector3(0.8f), 0.01f);
    }

    /// <summary>A colour in which the stars show next to nothing takes the share of all colours together.</summary>
    [Fact]
    public void AColourWithoutLightTakesTheShareOfTheOthers()
    {
        var random = new Random(4);
        var place = LightPatches.InOnePiece(300, 300, Matrix3x2.Identity);
        var stars = Field(40, wide: 300);
        ImmutableArray<StarLight> With(float share) => [.. stars.Select(star => star with { Light = new Vector3(star.Light.X * share, star.Light.Y * share, 40f * ((float)random.NextDouble() - 0.5f)) })];

        var shares = SharedContrast.Starlight([(With(1f), place), (With(0.7f), place)]);

        ShouldBeAbout(shares[1].ShouldNotBeNull() / shares[0].ShouldNotBeNull(), new Vector3(0.7f), 0.01f);
    }

    [Fact]
    public void EveryFrameGetsTheContrastOfTheOthersAndCountsByItsNoise()
    {
        var (sky, noise) = (new Vector3(1000f, 2000f, 800f), new Vector3(10f, 14f, 9f));
        var contrasts = SharedContrast.Of([
            (sky, noise, Vector3.One),
            // A darker sky with the same stars: the same contrast, and it counts more, for it scatters less.
            (0.5f * sky, 0.5f * noise, Vector3.One),
            // Half of the light came through: twice the scale, and with it twice the noise.
            (sky, noise, new Vector3(0.5f)),
        ]);

        var (first, dark, veiled) = (contrasts[0].ShouldNotBeNull(), contrasts[1].ShouldNotBeNull(), contrasts[2].ShouldNotBeNull());
        ShouldBeAbout(dark.Scale / first.Scale, Vector3.One, 1e-5f);
        ShouldBeAbout(veiled.Scale / first.Scale, new Vector3(2f), 1e-5f);
        ShouldBeAbout(dark.Counts / first.Counts, new Vector3(4f), 1e-4f);
        ShouldBeAbout(veiled.Counts / first.Counts, new Vector3(0.25f), 1e-5f);
        ShouldBeAbout((first.Counts + dark.Counts + veiled.Counts) / 3f, Vector3.One, 1e-5f);
        // The middle one is multiplied by what puts its sky on the level, as every frame was: 1 over the sky for a frame that shows all of the light.
        ShouldBeAbout(first.Scale * sky, Vector3.One, 1e-5f);
    }

    [Fact]
    public void AFrameWithoutItsStarsGoesByItsSkyAndAStackWithoutAnyAsEver()
    {
        var (sky, noise) = (new Vector3(1000f, 2000f, 800f), new Vector3(10f, 14f, 9f));

        var contrasts = SharedContrast.Of([(sky, noise, Vector3.One), (sky, noise, Vector3.One), (0.8f * sky, noise, null), null]);
        ShouldBeAbout(contrasts[2].ShouldNotBeNull().Scale * sky, new Vector3(1.25f), 1e-5f);
        contrasts[3].ShouldBeNull("nothing was read of it");

        SharedContrast.Of([(sky, noise, null), (sky, noise, null), (sky, noise, Vector3.One)]).ShouldAllBe(static contrast => contrast == null, "one frame's stars compare with nothing");
        SharedContrast.Of([(Vector3.Zero, noise, Vector3.One), (-sky, noise, Vector3.One)]).ShouldAllBe(static contrast => contrast == null, "a sky that is under the pedestal is no measure of anything");
        SharedContrast.Of([(sky, Vector3.Zero, Vector3.One), (sky, noise, Vector3.One)]).ShouldAllBe(static contrast => contrast != null && contrast.Value.Counts == Vector3.One, "a frame without noise would count without end");
    }

    /// <summary>
    /// By its sky a frame counted as little as its sky was bright, by the way. At one contrast it has to be told, or a stack of which one half was taken under three times the sky is an eighth
    /// noisier for it.
    /// </summary>
    [Fact]
    public async Task AFrameUnderABrightSkyCountsLess()
    {
        var rng = new Random(8);
        var night = Enumerable.Range(0, 24).Select(i => new Seen(new Vector2(Margin + (3f * rng.NextSingle()), Margin + (3f * rng.NextSingle())), new Vector3(2000f) * (i % 2 == 0 ? 1f : 3f), Vector3.One, NoiseOfSky: 2f));
        var frames = night.Select(Draw).ToList();
        var bySky = await StackAsync(frames, levelsLocalSky: false);
        var atOne = AtOneContrast(frames);
        var weighed = await StackAsync(atOne, levelsLocalSky: false);
        var alike = await StackAsync([.. atOne.Select(static each => (each.Frame with { Contrast = each.Frame.Contrast is { } own ? own with { Counts = Vector3.One } : null }, each.Seen))], levelsLocalSky: false);

        // Over the contrast that the stack shows its nebula with, for a stack's scale is its own.
        var (was, now, without) = (NoiseOverContrast(bySky), NoiseOverContrast(weighed), NoiseOverContrast(alike));
        output.WriteLine($"noise over contrast: {was:0.0000} by the sky, {now:0.0000} at one contrast, {without:0.0000} at one contrast with all frames alike");
        now.ShouldBeLessThan(1.02 * was);
        without.ShouldBeGreaterThan(1.08 * now);
    }

    /// <summary>
    /// One of four places a pixel apart, which the telescope is moved to one after the other through a night: each cell of red or blue is fed by the frames of one of them, and each of green by
    /// those of the first two or of the last two.
    /// </summary>
    private static Vector2 PlaceOf(int number) => new(Margin + (number is 1 or 2 ? 1 : 0), Margin + (number is 1 or 3 ? 1 : 0));

    private static (RawBayerFrame Frame, Seen Seen) Draw(Seen seen, int seed)
    {
        var (rng, plane, width) = (new Random(seed), new float[Size, Size], seen.Fwhm / 2.3548f);
        // As much light in a star whatever the seeing.
        var peak = 2.8f * 2.8f / (seen.Fwhm * seen.Fwhm);
        for (var y = 0; y < Size; y++)
        {
            for (var x = 0; x < Size; x++)
            {
                var (at, colour) = (new Vector2(x, y) + seen.Moved, (x & 1) + (y & 1));
                var light = CorePeak * NebulaColour[colour] * MathF.Exp(-Vector2.DistanceSquared(at, Core) / (2f * CoreWidth * CoreWidth));
                foreach (var star in Stars)
                {
                    var away = Vector2.DistanceSquared(at, star.At);
                    if (away < 400f)
                    {
                        light += peak * star.Peak * star.Colour[colour] * MathF.Exp(-away / (2f * width * width));
                    }
                }
                plane[y, x] = MathF.Min(Full, seen.Sky[colour] + (seen.Through[colour] * light) + (seen.NoiseOfSky * MathF.Sqrt(seen.Sky[colour]) * Gaussian(rng)));
            }
        }
        var meta = new ImageMeta { Instrument = "synth-contrast", SensorType = SensorType.RGGB, SensorFullScaleAdu = Full };
        return (new RawBayerFrame(new Image([plane], BitDepth.Float32, maxValue: Full, minValue: 0f, pedestal: 0f, imageMeta: meta), Matrix3x2.CreateTranslation(seen.Moved)), seen);
    }

    /// <summary>What the pipeline reads of a frame, with the stars as its detection would find them.</summary>
    private static FrameBrightness BrightnessOf((RawBayerFrame Frame, Seen Seen) drawn)
    {
        var found = Stars.Select(star => (star, At: star.At - drawn.Seen.Moved)).Where(static s => s.At.X is > 2 and < Size - 3 && s.At.Y is > 2 and < Size - 3)
            .Select(s => new ImagedStar(drawn.Seen.Fwhm, drawn.Seen.Fwhm, 100f, s.star.Peak * 50f, s.At.X, s.At.Y, 0f));
        return drawn.Frame.RawCfa.BrightnessOf(new StarList(new ConcurrentBag<ImagedStar>(found)));
    }

    /// <summary>The frames as the pipeline hands them to a drizzle.</summary>
    private static List<(RawBayerFrame Frame, Seen Seen)> AtOneContrast(List<(RawBayerFrame Frame, Seen Seen)> frames)
    {
        var shown = frames.Select(BrightnessOf).ToArray();
        var shares = SharedContrast.Starlight([.. frames.Select((frame, i) => (shown[i].Stars, frame.Frame.Place))]);
        var contrasts = SharedContrast.Of([.. shown.Select((one, i) => ((Vector3, Vector3, Vector3?)?)(one.Sky, one.Noise, shares[i]))]);
        return [.. frames.Select((frame, i) => (frame.Frame with { Contrast = contrasts[i].ShouldNotBeNull() }, frame.Seen))];
    }

    private static async Task<Image> StackAsync(List<(RawBayerFrame Frame, Seen Seen)> frames, bool levelsLocalSky)
    {
        var job = new IntegrationJob(
            WarpedFrameAt: (_, _) => throw new InvalidOperationException("a drizzle asks for no warped frame"),
            ExpectedFrameCount: frames.Count,
            Options: new IntegrationOptions(NormalizationTarget: Target),
            StagingDir: "",
            StatsRect: PixelRect.Empty,
            RawBayerFrameAt: (i, _) => Task.FromResult(frames[i].Frame),
            DrizzleOptions: new DrizzleOptions { LevelsLocalSky = levelsLocalSky },
            CanvasWidth: Canvas,
            CanvasHeight: Canvas);
        return (await new DrizzleStrategy().RunAsync(job, TestContext.Current.CancellationToken)).Master;
    }

    /// <summary>
    /// How far apart the four cells of the pattern show the nebula's core, as a share of its contrast: the slope of each one's values against the light that was drawn there.
    /// </summary>
    private static double ContrastApart(Image master, int channel)
    {
        var plane = master.GetChannelArray(channel);
        var slopes = new double[4];
        for (var phase = 0; phase < 4; phase++)
        {
            slopes[phase] = Slope(plane, (int)Core.X - 12, (int)Core.Y - 12, 24, phase);
        }
        return (slopes.Max() - slopes.Min()) / slopes.Average();
    }

    private static double Slope(float[,] plane, int left, int top, int side, int? phase)
    {
        var (n, sumX, sumY, xx, xy) = (0, 0.0, 0.0, 0.0, 0.0);
        for (var y = top; y < top + side; y++)
        {
            for (var x = left; x < left + side; x++)
            {
                if ((phase is not { } only || (((y & 1) << 1) | (x & 1)) == only) && !float.IsNaN(plane[y, x]))
                {
                    var light = (double)MathF.Exp(-Vector2.DistanceSquared(new Vector2(x, y), Core) / (2f * CoreWidth * CoreWidth));
                    (n, sumX, sumY, xx, xy) = (n + 1, sumX + light, sumY + plane[y, x], xx + (light * light), xy + (light * plane[y, x]));
                }
            }
        }
        return ((n * xy) - (sumX * sumY)) / ((n * xx) - (sumX * sumX));
    }

    /// <summary>The sky's noise between the stars, green, over the contrast of the nebula.</summary>
    private static double NoiseOverContrast(Image master)
    {
        var plane = master.GetChannelArray(1);
        var values = new List<float>();
        for (var y = 3 * Margin; y < Canvas - (3 * Margin); y++)
        {
            for (var x = 3 * Margin; x < Canvas - (3 * Margin); x++)
            {
                var at = new Vector2(x, y);
                if (Vector2.Distance(at, Core) > 5f * CoreWidth && !Array.Exists(Stars, star => Vector2.Distance(star.At, at) < 9f))
                {
                    values.Add(plane[y, x]);
                }
            }
        }
        values.Sort();
        return (values[values.Count * 3 / 4] - values[values.Count / 4]) / 1.349 / Slope(plane, (int)Core.X - 20, (int)Core.Y - 20, 40, phase: null);
    }

    private static ImmutableArray<StarLight> Field(int count, float wide, int seed = 1)
    {
        var random = new Random(seed);
        // On a raster with room between them, or two would be one within the tolerance.
        var across = (int)(wide / 6f);
        var places = Enumerable.Range(0, across * 50).ToArray();
        random.Shuffle(places);
        return [.. places.Take(count).Select(place => new StarLight(
            new Vector2(1f + (6f * (place % across)) + random.NextSingle(), 1f + (6f * (place / across)) + random.NextSingle()),
            new Vector3(1f + random.NextSingle(), 1.5f, 1f + random.NextSingle()) * 2000f * MathF.Pow(40f, random.NextSingle())))];
    }

    private static void ShouldBeAbout(Vector3 value, Vector3 expected, float tolerance)
    {
        for (var c = 0; c < 3; c++)
        {
            value[c].ShouldBe(expected[c], tolerance);
        }
    }

    private static float Gaussian(Random rng) => (float)(Math.Sqrt(-2.0 * Math.Log(1.0 - rng.NextDouble())) * Math.Sin(2.0 * Math.PI * rng.NextDouble()));
}
