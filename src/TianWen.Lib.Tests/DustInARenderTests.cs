using System;
using System.IO;
using System.Threading.Tasks;
using SharpAstro.Png;
using Shouldly;
using TianWen.Lib.Geometry;
using TianWen.Lib.Imaging;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// Dust lanes made darker as a picture is drawn (<see cref="StretchUniforms.Dust"/>): the same as the step <c>darken-dust</c> between the stretch and the tone, without a stretched picture being kept for it.
/// </summary>
public sealed class DustInARenderTests : IDisposable
{
    // No multiple of a cell of the map either way, and not square.
    internal const int Width = 323;
    internal const int Height = 262;
    private const float Sky = 0.12f;
    private const float Shadows = 0.006f;
    private const float Midtones = 0.0286f;

    private readonly TempFolders _folders = new();

    public void Dispose() => _folders.Dispose();

    /// <summary>A picture that no stretch has touched, a nebula with a slanting lane before it and stars, which <see cref="Stretched"/> shows with its sky at 0.12.</summary>
    /// <param name="channels">Three, or one.</param>
    /// <param name="stars">Whether the stars are in it.</param>
    /// <param name="ring">How wide the border without a picture is.</param>
    /// <param name="lane">How much of the light the lane lets through.</param>
    internal static Image Linear(int channels = 3, bool stars = true, int ring = 0, float lane = 0.7f)
    {
        float[] tint = channels == 1 ? [1f] : [1.25f, 0.95f, 0.8f];
        var planes = new float[channels][,];
        for (var c = 0; c < channels; c++)
        {
            // Every colour has a grain of its own, and the same one whatever else is asked for.
            var random = new Random(7 + c);
            planes[c] = new float[Height, Width];
            for (var y = 0; y < Height; y++)
            {
                for (var x = 0; x < Width; x++)
                {
                    var grain = 0.008f * (random.NextSingle() + random.NextSingle() - 1f);
                    var isPicture = Math.Min(Math.Min(x, Width - 1 - x), Math.Min(y, Height - 1 - y)) >= ring;
                    planes[c][y, x] = isPicture ? Unstretched((Light(x, y, lane) * tint[c]) + grain) + (stars ? Star(x, y) : 0f) : 0f;
                }
            }
        }

        return new Image(planes, BitDepth.Float32, 1f, 0f, 0f, new ImageMeta
        {
            Instrument = "drawn",
            FrameType = FrameType.Light,
            SensorType = channels == 1 ? SensorType.Monochrome : SensorType.Color,
            TargetRA = double.NaN,
            TargetDec = double.NaN,
        });
    }

    /// <summary>The stars of <see cref="Linear"/> by themselves.</summary>
    internal static Image Stars()
    {
        var (picture, starless) = (Linear(), Linear(stars: false));
        var stars = Image.CreateChannelData(3, Height, Width);
        for (var c = 0; c < 3; c++)
        {
            for (var y = 0; y < Height; y++)
            {
                for (var x = 0; x < Width; x++)
                {
                    stars[c][y, x] = picture[c, y, x] - starless[c, y, x];
                }
            }
        }

        return new Image(stars, BitDepth.Float32, 1f, 0f, 0f, picture.ImageMeta);
    }

    /// <summary>How bright a saved picture of <see cref="Linear"/> shows the lane, where nothing but the nebula lies round it, and the nebula beside it: green, of 255.</summary>
    internal static (double Lane, double Beside) LaneIn(PngImage png)
    {
        (png.Width, png.Height).ShouldBe((Width, Height));
        // Three colours or four, of one byte each or of two with the greater first.
        var size = png.Pixels.Length / (Width * Height);
        return LaneIn((x, y) => png.Pixels[(((y * Width) + x) * size) + (size >= 6 ? 2 : 1)]);
    }

    /// <summary>The same of anything that shows the picture, asked for a pixel's brightness.</summary>
    internal static (double Lane, double Beside) LaneIn(Func<int, int, double> shown)
    {
        return (Mean(static off => off < 4f), Mean(static off => off is > 14f and < 20f));

        double Mean(Func<float, bool> where)
        {
            var (sum, count) = (0.0, 0);
            for (var y = 70; y < 150; y++)
            {
                for (var x = 90; x < 130; x++)
                {
                    if (where(FromLane(x, y)))
                    {
                        sum += shown(x, y);
                        count++;
                    }
                }
            }
            return sum / count;
        }
    }

    /// <summary>How far a pixel lies from the middle of the lane.</summary>
    internal static float FromLane(int x, int y) => MathF.Abs(y - 90 - (x * 0.25f)) / 1.031f;

    private static float Light(int x, int y, float lane)
    {
        var (dx, dy) = (x - 160f, y - 130f);
        return (Sky + (0.5f * MathF.Exp(-((dx * dx) + (dy * dy)) / (75f * 75f)))) * (FromLane(x, y) < 7f ? lane : 1f);
    }

    // One star in the lane, one beside it, one in the sky.
    private static float Star(int x, int y) => Spot(x - 150, y - 128) + Spot(x - 190, y - 180) + Spot(x - 30, y - 220);

    private static float Spot(int dx, int dy) => 0.12f * MathF.Exp(-((dx * dx) + (dy * dy)) / 5f);

    // What the stretch below makes `shown` of: the midtones transfer turned round is one itself.
    private static float Unstretched(float shown) => Shadows + ((1f - Shadows) * (float)Image.MidtonesTransferFunction(1 - Midtones, shown));

    private static StretchUniforms Stretched(string how = "linked")
    {
        var linked = new StretchUniforms(StretchMode.Linked, 1f, (0f, 0f, 0f), (Shadows, Shadows, Shadows), (Midtones, Midtones, Midtones), (1f, 1f, 1f),
            (1f / (1f - Shadows), 1f / (1f - Shadows), 1f / (1f - Shadows)));
        return how switch
        {
            "linked" => linked,
            "luma" => linked with { Mode = StretchMode.Luma, LumaStretch = (Shadows, Midtones, 1f / (1f - Shadows)) },
            "reduced" => linked with { BackgroundSky = 0.06f },
            "foraxx" => linked with { Palette = LinePalette.Foraxx, Lines = new LinesTakenApart((1.06f, 1.15f, 1.095f), (-0.06f, -0.15f, -0.095f), (0f, 0f, 0f)), Oxygen = new OxygenCurve((Sky, Sky), (0.02f, 0.02f), 0.3f) },
            _ => throw new ArgumentOutOfRangeException(nameof(how), how, "no such stretch"),
        };
    }

    /// <summary>What a tone does after the stretch: to the uniforms, and as arguments of the render.</summary>
    private sealed record Tone(Func<StretchUniforms, StretchUniforms> On, float Boost = 0f, float[]? Curve = null, float Hdr = 0f, float Knee = 0.8f)
    {
        public ushort[] Render(Image picture, in StretchUniforms stretch, float background)
        {
            var rgba = new ushort[picture.Width * picture.Height * 4];
            picture.RenderStretchedRgba16(On(stretch), rgba, Boost, Curve is null ? 0 : 1, Curve, background, Hdr, Knee);
            return rgba;
        }
    }

    private static Tone ToneOf(string name) => name switch
    {
        "none" => new(static u => u),
        "boost" => new(static u => u, Boost: 0.6f),
        "curve" => new(static u => u, Boost: 1f, Curve: [0f, 0.1f, 0.3f, 0.75f, 1f]),
        "highlights" => new(static u => u, Hdr: 0.7f, Knee: 0.4f),
        "finish" => new(static u => u with { FinishContrast = 0.6f, FinishSaturation = 1.5f }),
        "normalized" => new(static u => u with { NormalizeScale = 1.1f }),
        _ => throw new ArgumentOutOfRangeException(nameof(name), name, "no such tone"),
    };

    private static Image PictureOf(ushort[] rgba, Image like)
    {
        var planes = Image.CreateChannelData(like.ChannelCount, like.Height, like.Width);
        for (var c = 0; c < planes.Length; c++)
        {
            for (var i = 0; i < like.Width * like.Height; i++)
            {
                planes[c][i / like.Width, i % like.Width] = rgba[(i * 4) + c] / 65535f;
            }
        }

        return new Image(planes, BitDepth.Float32, 1f, 0f, 0f, like.ImageMeta);
    }

    private static (int Most, int Moved) Apart(ushort[] a, ushort[] b)
    {
        var (most, moved) = (0, 0);
        for (var i = 0; i < a.Length; i++)
        {
            most = Math.Max(most, Math.Abs(a[i] - b[i]));
            moved += Math.Abs(a[i] - b[i]) > 1000 ? 1 : 0;
        }

        return (most, moved);
    }

    /// <summary>
    /// The picture that is drawn is the one that comes of stretching it into a file, running the step on that file and doing the tone to what it wrote: with any stretch, with any tone, in one colour, and with a
    /// border that holds no picture.
    /// </summary>
    [Theory]
    [InlineData("linked", "none")]
    [InlineData("linked", "boost")]
    [InlineData("linked", "curve")]
    [InlineData("linked", "highlights")]
    [InlineData("linked", "finish")]
    [InlineData("linked", "normalized")]
    [InlineData("luma", "curve")]
    [InlineData("reduced", "finish")]
    [InlineData("foraxx", "boost")]
    [InlineData("linked", "boost", 1)]
    [InlineData("reduced", "none", 1)]
    [InlineData("linked", "curve", 3, 9)]
    public void WhatIsDrawnIsWhatTheStepMakesBetweenTheStretchAndTheTone(string stretch, string tone, int channels = 3, int ring = 0)
    {
        var (picture, shown, after) = (Linear(channels, ring: ring), Stretched(stretch), ToneOf(tone));

        var step = PictureOf(ToneOf("none").Render(picture, shown, Sky), picture).DarkenDust(1f, widest: null, out var done);
        var expected = after.Render(step, new StretchUniforms(StretchMode.None, 1f, default, default, default, default, default), shown.ReducedBackground(Sky));
        var drawn = after.Render(picture, shown with { DustAmount = 1f, Dust = DustMap.Of(picture, stars: null, after.On(shown), Sky) }, Sky);

        done.Share.ShouldBeGreaterThan(0.02f, "premise: there is a lane");
        Apart(drawn, after.Render(picture, shown, Sky)).Moved.ShouldBeGreaterThan(5000, "premise: and it is drawn darker");
        Apart(drawn, expected).Most.ShouldBeLessThan(65);
    }

    /// <summary>Where the structures lie depends on the picture, its stretch and its sky alone: a tone or an amount that is moved asks for no new search.</summary>
    [Fact]
    public void OnlyWhatComesBeforeTheDustAsksForANewSearch()
    {
        var (stretch, map) = (Stretched(), new DustMap(new float[2], 1, 1));
        var sought = stretch.BeforeTheDust;

        StretchUniforms[] same =
        [
            stretch with { DustAmount = 1.3f }, stretch with { Dust = map }, stretch with { CurvesMode = 1, CurveData = [0f, 0.4f, 1f] }, stretch with { FinishContrast = 0.4f },
            stretch with { FinishSaturation = 1.4f }, stretch with { NormalizeScale = 1.2f },
        ];
        StretchUniforms[] others =
        [
            stretch with { Midtones = (0.03f, 0.03f, 0.03f) }, stretch with { Shadows = (0f, 0f, 0f) }, stretch with { WhiteBalance = (1.1f, 1f, 1f) }, stretch with { BackgroundNeutralization = (1f, 0.9f, 1f) },
            stretch with { BackgroundSky = 0.05f }, stretch with { Mode = StretchMode.Unlinked }, stretch with { LumaBlend = 0.5f }, Stretched("luma"), Stretched("foraxx"),
            Stretched("foraxx") with { Oxygen = default }, Stretched("foraxx") with { Lines = default },
        ];

        Array.ForEach(same, u => u.BeforeTheDust.ShouldBe(sought));
        Array.ForEach(others, u => u.BeforeTheDust.ShouldNotBe(sought));
        others[^1].BeforeTheDust.ShouldNotBe(others[^2].BeforeTheDust);
    }

    /// <summary>Off, and where nobody has looked yet, a picture is drawn to the last bit as it always was.</summary>
    [Fact]
    public void OffOrNotFoundYetNothingChanges()
    {
        var (picture, stretch, plain) = (Linear(), Stretched(), ToneOf("none"));
        var (without, map) = (plain.Render(picture, stretch, Sky), DustMap.Of(picture, stars: null, stretch, Sky));

        plain.Render(picture, stretch with { Dust = map }, Sky).AsSpan().SequenceEqual(without).ShouldBeTrue("no amount");
        plain.Render(picture, stretch with { Dust = map, DustAmount = -1f }, Sky).AsSpan().SequenceEqual(without).ShouldBeTrue("nothing is made brighter");
        plain.Render(picture, stretch with { DustAmount = 1f }, Sky).AsSpan().SequenceEqual(without).ShouldBeTrue("no map");
        plain.Render(picture, stretch with { Dust = map, DustAmount = 1f }, Sky).AsSpan().SequenceEqual(without).ShouldBeFalse();
    }

    /// <summary>What is kept of a search is small: two numbers for sixteen pixels, a twenty-fourth of the picture.</summary>
    [Fact]
    public void AMapIsATwentyFourthOfThePicture()
    {
        var map = DustMap.Of(Linear(), stars: null, Stretched(), Sky);

        (map.Columns, map.Rows, map.Cells.Length).ShouldBe((81, 66, 2 * 81 * 66));
    }

    /// <summary>
    /// A star split is drawn as the picture without its stars, with the stars over it. The lanes are looked for in the former, which nobody makes for it: each few rows are freed of their stars as they are read.
    /// </summary>
    [Fact]
    public void OfAStarSplitTheLanesAreThoseOfThePictureWithoutItsStars()
    {
        var (picture, stretch) = (Linear(), Stretched());

        var expected = DustMap.Of(Linear(stars: false), stars: null, stretch, Sky);
        var map = DustMap.Of(picture, Stars(), stretch, Sky);

        MostApart(map, expected).ShouldBeLessThan(1e-3f);
        MostApart(DustMap.Of(picture, stars: null, stretch, Sky), expected).ShouldBeGreaterThan(0.02f, "premise: the stars make a difference");
    }

    /// <summary>The most by which two maps of pictures of one size differ.</summary>
    internal static float MostApart(DustMap a, DustMap b)
    {
        a.Cells.Length.ShouldBe(b.Cells.Length);
        var most = 0f;
        for (var i = 0; i < a.Cells.Length; i++)
        {
            most = MathF.Max(most, MathF.Abs(a.Cells[i] - b.Cells[i]));
        }

        return most;
    }

    /// <summary>A part of a part lies where the two cuts together put it.</summary>
    [Fact]
    public void APartOfAPartIsThatPartOfTheWhole()
    {
        var map = DustMap.Of(Linear(), stars: null, Stretched(), Sky);
        var (once, twice) = (map.CutTo(37, 22), map.CutTo(30, 2).CutTo(7, 20));
        var (scratch, other) = (new float[map.ScratchLength], new float[map.ScratchLength]);

        var (least, most) = (1f, 0f);
        for (var y = 0; y < Height - 22; y += 7)
        {
            var a = once.Row(y, 1f, scratch);
            var b = twice.Row(y, 1f, other);
            for (var x = 0; x < Width - 37; x++)
            {
                b.Of(x, 0f).ShouldBe(a.Of(x, 0f));
                (least, most) = (MathF.Min(least, a.Of(x, 0f)), MathF.Max(most, a.Of(x, 0f)));
            }
        }

        least.ShouldBeLessThan(0.9f, "premise: there is a lane in it");
        most.ShouldBe(1f, "premise: and more than the lane");
    }

    /// <summary>A part of a picture that is saved by itself shows the lanes as the whole does, in the same places, with the sky and the sizes of the whole.</summary>
    [Theory]
    [InlineData(37, 22, 201, 150)]
    [InlineData(0, 0, 160, 262)]
    [InlineData(90, 61, 233, 201)]
    public async Task ASavedCropIsTheSameAsInTheWhole(int left, int top, int width, int height)
    {
        var (picture, folder, ct) = (Linear(), _folders.Create("dust-crop").FullName, TestContext.Current.CancellationToken);
        var stretch = Stretched() with { DustAmount = 1f, Dust = DustMap.Of(picture, stars: null, Stretched(), Sky) };

        var whole = await SavedAsync(null);
        var crop = await SavedAsync(new PixelRect(left, top, width, height));

        (crop.Width, crop.Height).ShouldBe((width, height));
        var size = whole.Pixels.Length / (Width * Height);
        for (var y = 0; y < height; y++)
        {
            crop.Pixels.AsSpan(y * width * size, width * size).SequenceEqual(whole.Pixels.AsSpan((((top + y) * Width) + left) * size, width * size)).ShouldBeTrue($"row {y}");
        }

        async Task<(int Width, int Height, byte[] Pixels)> SavedAsync(PixelRect? region)
        {
            var path = Path.Combine(folder, region is null ? "whole.png" : "crop.png");
            await DisplayRasterExport.WriteAsync(picture, path, DisplayRasterFormat.Png8, stretch, curvesMidpoint: Sky, crop: region, cancellationToken: ct);
            var png = PngReader.Decode(await File.ReadAllBytesAsync(path, ct));
            return (png.Width, png.Height, png.Pixels);
        }
    }
}
