using System;
using System.Collections.Generic;
using System.Numerics.Tensors;
using TianWen.Lib.Stat;

namespace TianWen.Lib.Imaging.StarRemoval.Halos;

/// <summary>
/// One star's surroundings in the two pictures that a star removal gives, the starless one and the one of the stars: whether a halo lies round the star, and both pictures
/// without it. Everything is in units of each colour's noise. One instance serves star after star.
/// </summary>
/// <remarks>
/// <para><b>Either picture can hold the halo.</b> RC-Astro's remover leaves it in the starless one, ours puts it with the stars, and each leaves a part of it in the other. So a
/// disc is looked for in both, and measured in the two together, where it is whole, over the glow that is the star's own (<see cref="StarGlow"/>).</para>
/// <para><b>What comes off</b> comes off the starless picture first, as far as it stands over the sky beyond, and then off the stars, as far as it stands over the star's own glow.
/// So neither is left with a hole where the halo is weaker than its shape says.</para>
/// <para><b>What the star removal gave to the wrong picture goes back</b>, and the two put together do not change by that: what stands in the starless picture where the star's own
/// glow is strong is of the star, and the grain that went with the halo is of the sky, wherever the star's glow is too faint to hide that it is missing.</para>
/// </remarks>
internal sealed class HaloSurroundings
{
    /// <summary>How many pixels a window has.</summary>
    public const int Pixels = HaloBoard.Side * HaloBoard.Side;

    // How much higher than at its rim a disc may stand in its middle: in the starless picture, where the star removal filled its middle in; and over a star's own glow.
    private const double InTheSky = 1.3, OverTheGlow = 1;

    // The most of a star's light that its halo can hold.
    private const double MostOfItsStar = 0.5;

    // Where the star's own glow stands this high in all colours together, what is left there counts as the star's, and where it stands this low, as the sky's; between them in part.
    private const double TheStars = 3, TheSkys = 1;

    // A pixel with more than this over the glow, the mean of it and those round it, all colours together, holds a star's light, and no grain that could go back.
    private const double Lit = 1.5;

    private readonly int _colours;
    private readonly float[] _starless, _stars, _both, _work, _starlessChange, _starsChange, _rest, _sum;
    private readonly double[] _fields, _together;
    private readonly bool[] _lit = new bool[Pixels];

    /// <summary>For pictures of so many colours.</summary>
    public HaloSurroundings(int colours)
    {
        _colours = colours;
        (_starless, _stars, _both, _work) = (new float[colours * Pixels], new float[colours * Pixels], new float[colours * Pixels], new float[colours * Pixels]);
        (_starlessChange, _starsChange, _rest, _sum) = (new float[colours * Pixels], new float[colours * Pixels], new float[Pixels], new float[Pixels]);
        (_fields, _together) = (new double[colours * HaloBoard.FieldsEach], new double[HaloBoard.FieldsEach]);
    }

    /// <summary>One colour of the starless picture round the star, to be filled in; not a number where there is no data, in both pictures alike.</summary>
    public Span<float> Starless(int colour) => _starless.AsSpan(colour * Pixels, Pixels);

    /// <summary>One colour of the picture of the stars round the star, to be filled in.</summary>
    public Span<float> Stars(int colour) => _stars.AsSpan(colour * Pixels, Pixels);

    /// <summary>What <see cref="TakeOff"/> changed in one colour of the starless picture.</summary>
    public ReadOnlySpan<float> StarlessChange(int colour) => _starlessChange.AsSpan(colour * Pixels, Pixels);

    /// <summary>What <see cref="TakeOff"/> changed in one colour of the picture of the stars.</summary>
    public ReadOnlySpan<float> StarsChange(int colour) => _starsChange.AsSpan(colour * Pixels, Pixels);

    /// <summary>Whether a disc lies round the star in one of the two pictures: the first of the questions <see cref="Find"/> asks.</summary>
    public bool ShowADisc() => Look() is not null;

    /// <summary>The halo round the star, or null where there is none.</summary>
    /// <param name="light">The star's light, the colours added up.</param>
    public Found? Find(double light)
    {
        if (Look() is not { } disc)
        {
            return null;
        }

        TensorPrimitives.Add(_starless, _stars, _both);

        // The glow is what stands over the sky: with the sky left in it, whatever is read over it keeps a part of the sky, and what comes off would depend on how bright the sky is.
        Span<double> under = stackalloc double[_colours], atTheStar = stackalloc double[_colours];
        ReadBoard(_both, disc.X, disc.Y);
        for (var c = 0; c < _colours; c++)
        {
            if (SkyPlane.Through(_fields.AsSpan(c * HaloBoard.FieldsEach, HaloBoard.FieldsEach), HaloBoard.Rings - SkyPlane.Rings) is not { } plane)
            {
                return null;
            }

            (under[c], atTheStar[c]) = (plane.Middle, plane.At(-disc.X, -disc.Y));
        }

        ReadBoard(_both, 0, 0);
        if (StarGlow.About(_fields, atTheStar) is not { } glow)
        {
            return null;
        }

        // The disc lies under the ring that the glow is read on, too, as high as inside its edge; so the glow is read again without it.
        Span<double> inside = stackalloc double[_colours], notTheStars = stackalloc double[_colours];
        for (var round = 0; round < 2; round++)
        {
            LessTheGlow(_both, glow);
            ReadBoard(_work, disc.X, disc.Y);
            for (var c = 0; c < _colours; c++)
            {
                var height = disc.Edge.InsideOf(_fields.AsSpan(c * HaloBoard.FieldsEach, HaloBoard.FieldsEach));
                inside[c] = height - under[c] > 0 ? height - under[c] : 0;
                notTheStars[c] = atTheStar[c] + inside[c];
            }

            ReadBoard(_both, 0, 0);
            glow = StarGlow.About(_fields, notTheStars) ?? glow;
        }

        LessTheGlow(_both, glow);
        // Where it is whole its middle and its edge are told best.
        disc = Clearest(_work, OverTheGlow) ?? disc;
        ReadBoard(_work, disc.X, disc.Y);
        if (!disc.Edge.Ends(_together) || Halo.Measure(_fields, _together, disc.Edge) is not { } halo || halo.Light > MostOfItsStar * light)
        {
            return null;
        }

        ReadBoard(_starless, disc.X, disc.Y);
        var sky = new SkyPlane[_colours];
        for (var c = 0; c < _colours; c++)
        {
            if (SkyPlane.Through(_fields.AsSpan(c * HaloBoard.FieldsEach, HaloBoard.FieldsEach), halo.FirstBeyond) is not { } plane)
            {
                return null;
            }

            sky[c] = plane;
        }

        return new Found(halo, disc.X, disc.Y, glow, sky);
    }

    /// <summary>Takes the halo off both pictures, and says in <see cref="StarlessChange"/> and <see cref="StarsChange"/> what that changed.</summary>
    public void TakeOff(Found found)
    {
        Array.Clear(_starlessChange);
        Array.Clear(_starsChange);
        for (var c = 0; c < _colours; c++)
        {
            TakeOffOne(found, c);
        }

        GiveTheGrainBack(found);
    }

    private void TakeOffOne(Found found, int colour)
    {
        var (halo, glow, sky) = (found.Halo, found.Glow, found.Sky[colour]);
        var starless = Starless(colour);
        var stars = Stars(colour);
        var over = _work.AsSpan(0, Pixels);
        for (var pixel = 0; pixel < Pixels; pixel++)
        {
            var (dx, dy) = found.From(pixel);
            over[pixel] = starless[pixel] - (float)sky.At(dx, dy);
            _rest[pixel] = 0;
        }

        foreach (var pixel in found)
        {
            if (!float.IsFinite(starless[pixel]))
            {
                continue;
            }

            // The middle value of five by five pixels: a grain is not taken for light, and what is told by it is no wider than a star.
            var (dx, dy) = found.From(pixel);
            var (stands, disc) = (MiddleAround(over, pixel), (float)halo.At(colour, dx, dy));
            var first = Math.Min(disc, Math.Max(stands, 0));
            var itsOwn = MathF.Max((stands - first) * (float)(1 - SkysShare(glow, pixel)), -Held(stars[pixel]));
            Change(colour, pixel, -first - itsOwn, itsOwn);
            _rest[pixel] = disc - first;
        }

        for (var pixel = 0; pixel < Pixels; pixel++)
        {
            over[pixel] = StarGlow.IsCore(pixel) ? float.NaN : stars[pixel] - (float)glow.At(colour, pixel);
        }

        foreach (var pixel in found)
        {
            if (_rest[pixel] <= 0)
            {
                continue;
            }

            // In the star's core it cannot be told how much is the halo's: there its shape says.
            var most = StarGlow.IsCore(pixel) ? _rest[pixel] : Math.Max(MiddleAround(over, pixel) + 0.5f, 0);
            Change(colour, pixel, 0, -Math.Min(Math.Min(_rest[pixel], most), Held(stars[pixel])));
        }
    }

    // What a pixel of the stars' picture holds over zero, which is the most that can be taken from it: stars are never less than nothing (#2433).
    private static float Held(float value) => value > 0 ? value : 0;

    // Grain is what a pixel has over the mean of those round it, where no star's light is.
    private void GiveTheGrainBack(Found found)
    {
        LessTheGlow(_stars, found.Glow);
        Array.Clear(_sum);
        for (var c = 0; c < _colours; c++)
        {
            var own = _work.AsSpan(c * Pixels, Pixels);
            for (var pixel = 0; pixel < Pixels; pixel++)
            {
                _sum[pixel] += own[pixel] / MathF.Sqrt(_colours);
            }
        }

        for (var y = 1; y < HaloBoard.Side - 1; y++)
        {
            for (var x = 1; x < HaloBoard.Side - 1; x++)
            {
                var pixel = (y * HaloBoard.Side) + x;
                _lit[pixel] = !(MeanAround(_sum, pixel, 1) <= Lit);
            }
        }

        for (var c = 0; c < _colours; c++)
        {
            var own = _work.AsSpan(c * Pixels, Pixels);
            for (var y = 2; y < HaloBoard.Side - 2; y++)
            {
                for (var x = 2; x < HaloBoard.Side - 2; x++)
                {
                    var pixel = (y * HaloBoard.Side) + x;
                    _rest[pixel] = LitAround(pixel) ? float.NaN : own[pixel];
                }
            }

            foreach (var pixel in found)
            {
                if (float.IsFinite(_rest[pixel]))
                {
                    var grain = MathF.Min((_rest[pixel] - MeanAround(_rest, pixel, 2)) * (float)SkysShare(found.Glow, pixel), Held(Stars(c)[pixel]));
                    Change(c, pixel, grain, -grain);
                }
            }
        }
    }

    private void Change(int colour, int pixel, float starless, float stars)
    {
        var at = (colour * Pixels) + pixel;
        (_starless[at], _starlessChange[at]) = (_starless[at] + starless, _starlessChange[at] + starless);
        (_stars[at], _starsChange[at]) = (_stars[at] + stars, _starsChange[at] + stars);
    }

    // How much of what is found at a pixel is the sky's, and not of the star that glows over it.
    private static double SkysShare(StarGlow glow, int pixel) => Math.Clamp((TheStars - glow.Together(pixel)) / (TheStars - TheSkys), 0, 1);

    // The disc round the star, or null: in the starless picture, or else among the stars, over the glow of its own.
    private Disc? Look()
    {
        if (Clearest(_starless, InTheSky) is { } inTheSky)
        {
            return inTheSky;
        }

        ReadBoard(_stars, 0, 0);
        if (StarGlow.About(_fields, default) is not { } glow)
        {
            return null;
        }

        LessTheGlow(_stars, glow);
        return Clearest(_work, OverTheGlow);
    }

    // The disc about the star, with its middle where its edge is clearest: up to so many pixels beside the star, in steps of four pixels, then two, then one.
    private Disc? Clearest(float[] windows, double mostInTheMiddle)
    {
        if (EdgeAbout(windows, 0, 0, mostInTheMiddle) is not { } about)
        {
            return null;
        }

        var best = new Disc(about, 0, 0);
        for (var step = 4; step > 0; step /= 2)
        {
            var (fromX, fromY) = (best.X, best.Y);
            for (var y = fromY - step; y <= fromY + step; y += step)
            {
                for (var x = fromX - step; x <= fromX + step; x += step)
                {
                    if ((x, y) != (fromX, fromY) && (x * x) + (y * y) <= HaloBoard.AsidePx * HaloBoard.AsidePx
                        && EdgeAbout(windows, x, y, mostInTheMiddle) is { } edge && edge.Clear > best.Edge.Clear)
                    {
                        best = new Disc(edge, x, y);
                    }
                }
            }
        }

        return best;
    }

    private HaloEdge? EdgeAbout(float[] windows, int x, int y, double mostInTheMiddle)
    {
        ReadBoard(windows, x, y);
        return HaloEdge.Clearest(_together, mostInTheMiddle);
    }

    private void ReadBoard(float[] windows, int x, int y)
    {
        for (var c = 0; c < _colours; c++)
        {
            HaloBoard.Read(windows.AsSpan(c * Pixels, Pixels), x, y, _fields.AsSpan(c * HaloBoard.FieldsEach, HaloBoard.FieldsEach));
        }

        HaloBoard.Together(_fields, _colours, _together);
    }

    // Into the working windows: these without the glow of the star, and without its core.
    private void LessTheGlow(float[] windows, StarGlow glow)
    {
        for (var c = 0; c < _colours; c++)
        {
            var from = windows.AsSpan(c * Pixels, Pixels);
            var to = _work.AsSpan(c * Pixels, Pixels);
            for (var pixel = 0; pixel < Pixels; pixel++)
            {
                to[pixel] = StarGlow.IsCore(pixel) ? float.NaN : from[pixel] - (float)glow.At(c, pixel);
            }
        }
    }

    private bool LitAround(int pixel)
    {
        for (var row = pixel - HaloBoard.Side; row <= pixel + HaloBoard.Side; row += HaloBoard.Side)
        {
            if (_lit[row - 1] || _lit[row] || _lit[row + 1])
            {
                return true;
            }
        }

        return false;
    }

    // The middle one of the values in five by five pixels; not a number where there is none.
    private static float MiddleAround(ReadOnlySpan<float> window, int pixel)
    {
        const int round = 2, wide = (2 * round) + 1;
        Span<float> own = stackalloc float[wide * wide];
        var count = 0;
        for (var row = -round; row <= round; row++)
        {
            foreach (var value in window.Slice(pixel + (row * HaloBoard.Side) - round, wide))
            {
                if (float.IsFinite(value))
                {
                    own[count++] = value;
                }
            }
        }

        return count == 0 ? float.NaN : StatisticsHelper.MedianFast(own[..count]);
    }

    // The mean of the values up to so many pixels round one, across and down; not a number where there is none.
    private static float MeanAround(ReadOnlySpan<float> window, int pixel, int round)
    {
        var (sum, count) = (0f, 0);
        for (var row = -round; row <= round; row++)
        {
            foreach (var value in window.Slice(pixel + (row * HaloBoard.Side) - round, (2 * round) + 1))
            {
                if (float.IsFinite(value))
                {
                    (sum, count) = (sum + value, count + 1);
                }
            }
        }

        return count == 0 ? float.NaN : sum / count;
    }

    // A disc and where its middle lies, pixels to the right of the star and below it.
    private readonly record struct Disc(HaloEdge Edge, int X, int Y);

    /// <summary>A halo that was found round the star.</summary>
    /// <param name="Halo">Its shape.</param>
    /// <param name="X">How far to the right of the star its middle lies, pixels.</param>
    /// <param name="Y">How far below the star its middle lies, pixels.</param>
    /// <param name="Glow">The glow that is the star's own.</param>
    /// <param name="Sky">The sky under it in the starless picture, for each colour.</param>
    internal sealed record Found(Halo Halo, int X, int Y, StarGlow Glow, SkyPlane[] Sky)
    {
        /// <summary>A pixel's place as seen from the halo's middle.</summary>
        public (int X, int Y) From(int pixel) => ((pixel % HaloBoard.Side) - HaloBoard.Half - X, (pixel / HaloBoard.Side) - HaloBoard.Half - Y);

        /// <summary>Every pixel of the window that the halo reaches, and two more round it.</summary>
        public IEnumerator<int> GetEnumerator()
        {
            var reach = (int)Halo.ReachPx + 2;
            for (var dy = -reach; dy <= reach; dy++)
            {
                for (var dx = -reach; dx <= reach; dx++)
                {
                    if ((dx * dx) + (dy * dy) <= reach * reach)
                    {
                        yield return ((HaloBoard.Half + Y + dy) * HaloBoard.Side) + HaloBoard.Half + X + dx;
                    }
                }
            }
        }
    }
}
