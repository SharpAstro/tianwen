using System;
using System.Collections.Generic;
using System.Linq;
using TianWen.Lib.Imaging;

namespace TianWen.Lib.Tests.Helpers;

/// <summary>
/// One CPU stretched render: a small synthetic frame plus every argument <see cref="Image.RenderStretchedRgba"/> and
/// <see cref="Image.RenderStretchedRgba16"/> take. <see cref="StageOff"/> builds the same case with the stage it exercises
/// switched off, so a test can prove the case really reaches that stage; <see cref="StageIgnored"/> marks a case whose stage
/// must change nothing (a star plate of another size).
/// </summary>
internal sealed record StretchRenderCase(
    string Name,
    Image Image,
    StretchUniforms U,
    float CurvesBoost = 0f,
    int CurvesMode = 0,
    float[]? Lut = null,
    float Midpoint = 0.25f,
    float HdrAmount = 0f,
    float HdrKnee = 0.8f,
    ScreenedStars? Stars = null,
    bool StageIgnored = false)
{
    /// <summary>The same case with its stage switched off.</summary>
    public Func<StretchRenderCase> StageOff { get; init; } = null!;

    public byte[] Render8()
    {
        var buffer = new byte[Image.Width * Image.Height * 4];
        Image.RenderStretchedRgba(U, buffer, CurvesBoost, CurvesMode, Lut, Midpoint, HdrAmount, HdrKnee, Stars);
        return buffer;
    }

    public ushort[] Render16()
    {
        var buffer = new ushort[Image.Width * Image.Height * 4];
        Image.RenderStretchedRgba16(U, buffer, CurvesBoost, CurvesMode, Lut, Midpoint, HdrAmount, HdrKnee, Stars);
        return buffer;
    }
}

/// <summary>
/// The case matrix of the CPU stretched renders (#2734): small in-memory frames, so that every stage of the render fires in
/// at least one case. Used by <c>StretchRenderAgreementTests</c> and, until the next leg deletes it, by
/// the agreement tests.
/// </summary>
internal static class StretchRenderCases
{
    private const int W = 16;
    private const int H = 12;

    public static IEnumerable<string> Names => Build().Select(c => c.Name);

    public static IEnumerable<object[]> NameData => Names.Select(n => new object[] { n });

    public static StretchRenderCase Get(string name) => Build().Single(c => c.Name == name);

    private static float[] Lut33()
    {
        var lut = new float[33];
        for (var i = 0; i < 33; i++)
        {
            var t = i / 32f;
            lut[i] = t + 0.5f * (t * t * (3f - 2f * t) - t);
        }
        return lut;
    }

    private static Image Frame(int channels, float scale, int? nanAt = null, int w = W, int h = H, int seed = 0)
    {
        var planes = new float[channels][,];
        for (var c = 0; c < channels; c++)
        {
            planes[c] = new float[h, w];
            for (var y = 0; y < h; y++)
            {
                for (var x = 0; x < w; x++)
                {
                    planes[c][y, x] = (((x * 7) + (y * 13) + (c * 5) + seed) % 31) / 30f * scale;
                }
            }
        }
        if (nanAt is { } i)
        {
            for (var c = 0; c < channels; c++)
            {
                planes[c][i / w, i % w] = float.NaN;
            }
        }
        return new Image(planes, BitDepth.Float32, 1f, 0f, 0f, new ImageMeta());
    }

    // Every second column of cells is half as bright as what lies round it, which is 0.4 bright, so some of the frame's pixels are brighter than that.
    private static DustMap DarkColumn()
    {
        const int columns = W / 4, rows = H / 4;
        var cells = new float[2 * columns * rows];
        for (var cell = 0; cell < columns * rows; cell++)
        {
            (cells[2 * cell], cells[(2 * cell) + 1]) = (cell % columns % 2 == 0 ? MathF.Log(0.5f) : 0f, 0.4f);
        }
        return new DustMap(cells, columns, rows);
    }

    private static StretchUniforms Stretched(StretchMode mode = StretchMode.Linked, float mid = 0.3f)
        => new(mode, 1f, (0f, 0f, 0f), (0f, 0f, 0f), (mid, mid, mid), (1f, 1f, 1f), (1f, 1f, 1f))
        {
            LumaStretch = (0f, 0.3f, 1f),
        };

    private static IReadOnlyList<StretchRenderCase> Build()
    {
        var cases = new List<StretchRenderCase>();

        void Add(StretchRenderCase c, Func<StretchRenderCase> off) => cases.Add(c with { StageOff = off });

        StretchRenderCase Colour(string name, StretchUniforms u) => new(name, Frame(3, 0.3f), u);

        // Colour, Luma stretch.
        {
            var u = Stretched(StretchMode.Luma);
            Add(Colour("luma-blend-1", u), () => Colour("luma-blend-1-off", Stretched()));
            Add(Colour("luma-blend-half", u with { LumaBlend = 0.5f }), () => Colour("luma-blend-half-off", u));
        }

        // Colour, no stretch, a white balance that is not neutral; and pixels pushed past 1.
        {
            var wb = (1.4f, 1f, 0.7f);
            Add(new("colour-none-wb", Frame(3, 0.8f), Stretched(StretchMode.None) with { WhiteBalance = wb }),
                () => new("colour-none-wb-off", Frame(3, 0.8f), Stretched(StretchMode.None)));
            Add(new("gamut-scale-past-1", Frame(3, 1f), Stretched(StretchMode.None) with { WhiteBalance = (2f, 1.5f, 1f) }),
                () => new("gamut-scale-past-1-off", Frame(3, 0.4f), Stretched(StretchMode.None) with { WhiteBalance = (2f, 1.5f, 1f) }));
        }

        // Mono, none and stretched.
        Add(new("mono-none", Frame(1, 0.8f), Stretched(StretchMode.None)),
            () => new("mono-none-off", Frame(1, 0.8f), Stretched()));
        Add(new("mono-stretched", Frame(1, 0.3f), Stretched()),
            () => new("mono-stretched-off", Frame(1, 0.3f), Stretched(StretchMode.None)));

        // Linked, and unlinked (a curve of its own per channel).
        Add(Colour("linked", Stretched()), () => Colour("linked-off", Stretched(StretchMode.None)));
        Add(Colour("unlinked", Stretched(StretchMode.Unlinked) with { Midtones = (0.2f, 0.3f, 0.45f) }),
            () => Colour("unlinked-off", Stretched(StretchMode.Unlinked)));

        // The background reduce.
        Add(Colour("background-reduce", Stretched() with { BackgroundSky = 0.1f }),
            () => Colour("background-reduce-off", Stretched()));

        // The dust lanes, over a map of its own, in colour and in mono.
        Add(Colour("dust", Stretched() with { DustAmount = 1f, Dust = DarkColumn() }), () => Colour("dust-off", Stretched()));
        Add(new("dust-mono", Frame(1, 0.3f), Stretched() with { DustAmount = 1f, Dust = DarkColumn() }), () => new("dust-mono-off", Frame(1, 0.3f), Stretched()));

        // Curves: by LUT, and by boost.
        Add(new("curves-lut", Frame(3, 0.3f), Stretched(), CurvesBoost: 0.8f, CurvesMode: 1, Lut: Lut33()),
            () => Colour("curves-lut-off", Stretched()));
        Add(new("curves-boost", Frame(3, 0.3f), Stretched(), CurvesBoost: 0.6f),
            () => Colour("curves-boost-off", Stretched()));

        // HDR.
        Add(new("hdr", Frame(3, 0.3f), Stretched(), HdrAmount: 0.7f, HdrKnee: 0.4f),
            () => Colour("hdr-off", Stretched()));

        // The finish.
        Add(Colour("finish", Stretched() with { FinishContrast = 0.6f, FinishSaturation = 1.5f }),
            () => Colour("finish-off", Stretched()));
        Add(Colour("finish-mono-contrast", Stretched() with { FinishContrast = 0.6f }) with { Image = Frame(1, 0.3f) },
            () => new("finish-mono-contrast-off", Frame(1, 0.3f), Stretched()));

        // Normalise.
        Add(Colour("normalize", Stretched() with { NormalizeScale = 1.3f }), () => Colour("normalize-off", Stretched()));

        // Star screens: a colour plate and a mono plate on the frame's grid, and a plate of another size, which is ignored.
        Add(new("stars-colour", Frame(3, 0.3f), Stretched(), Stars: new ScreenedStars(StarPlate(3, W, H), 20f, 1f)),
            () => Colour("stars-colour-off", Stretched()));
        Add(new("stars-mono-plate", Frame(3, 0.3f), Stretched(), Stars: new ScreenedStars(StarPlate(1, W, H), 20f, 1f)),
            () => Colour("stars-mono-plate-off", Stretched()));
        Add(new("stars-on-mono", Frame(1, 0.3f), Stretched(), Stars: new ScreenedStars(StarPlate(1, W, H), 20f, 1f)),
            () => new("stars-on-mono-off", Frame(1, 0.3f), Stretched()));
        Add(new("stars-wrong-size", Frame(3, 0.3f), Stretched(), Stars: new ScreenedStars(StarPlate(3, 8, 8), 20f, 1f), StageIgnored: true),
            () => Colour("stars-wrong-size-off", Stretched()));

        // A NaN pixel.
        Add(new("nan-pixel", Frame(3, 0.3f, nanAt: 5), Stretched()),
            () => Colour("nan-pixel-off", Stretched()));

        return cases;
    }

    private static Image StarPlate(int channels, int w, int h)
    {
        var planes = new float[channels][,];
        for (var c = 0; c < channels; c++)
        {
            planes[c] = new float[h, w];
            for (var y = 0; y < h; y++)
            {
                for (var x = 0; x < w; x++)
                {
                    planes[c][y, x] = (((x * 5) + (y * 3) + c) % 11) == 0 ? 0.3f + (0.1f * c) : 0.001f;
                }
            }
        }
        return new Image(planes, BitDepth.Float32, 1f, 0f, 0f, new ImageMeta());
    }
}
