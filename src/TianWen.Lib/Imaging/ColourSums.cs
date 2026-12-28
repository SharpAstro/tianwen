using System;
using System.Numerics;
using TianWen.Lib.Stat;

namespace TianWen.Lib.Imaging;

/// <summary>A star a colour is read at: where the reference colour has it, and its light there, by which every star counts alike.</summary>
internal readonly record struct ColourSite(float X, float Y, float Flux);

/// <summary>
/// Where one colour's light lies against the places of a frame's stars, asked of all the stars together: a shift, and by what share the colour is
/// drawn larger about the frame's middle (#2916).
/// </summary>
/// <remarks>
/// <para><b>Not star by star.</b> On a raw mosaic red and blue have a photosite every second pixel. A star 1.5 to 2 px wide, as a wide lens draws it,
/// lights one or two of them, and its centroid there is its nearest photosite, wherever the star stands: half a pixel of scatter a star. A middle
/// over such stars leans as soon as a gate passes some places in the cell and not others. Stars were counted when red and blue both read within a
/// pixel of green, so a red that lies to one side chose the stars by their place in the cell, and blue came out 0.2 to 0.3 px off behind a lens that
/// draws it in place.</para>
/// <para><b>So the light is added up first.</b> Each star's light under a round weight, and that light's first and second moment about the place the
/// law gives it, are added over the stars, and the division comes once, at the end. A sum is linear in the light: what the photosites miss of one star
/// they have too much of in another, and over stars that stand anywhere in the cell the sum is that of a picture without cells. No form of a star is
/// assumed, and no star is left out for what its colour says, which is what made the middle lean.</para>
/// </remarks>
internal static class ColourSums
{
    /// <summary>What a colour's light says of its place.</summary>
    /// <param name="Dx">How far off it lies at the frame's middle along x, px.</param>
    /// <param name="Dy">As <paramref name="Dx"/>, along y.</param>
    /// <param name="Larger">By what share it is drawn larger; 0 where that was not asked.</param>
    /// <param name="LargerError">What <paramref name="Larger"/> is off by; NaN where it was not asked.</param>
    /// <param name="SpreadX">How far one star alone would be off along x, px. The sums over all of them are off by this over the square root of the stars.</param>
    /// <param name="SpreadY">As <paramref name="SpreadX"/>, along y.</param>
    /// <param name="Stars">The stars the sums are over: those whose whole window lies on the frame and holds data.</param>
    /// <param name="Weight">The weight they were read under, px. Two colours are compared under one: a star that is lopsided, as a lens draws it in a
    /// corner, has its middle elsewhere for every width of the window.</param>
    public readonly record struct Law(double Dx, double Dy, double Larger, double LargerError, double SpreadX, double SpreadY, int Stars, double Weight);

    // The weight's sigma is this many times the stars' own in the colour, held between the two, px. A narrower one asks a star between two photosites
    // for light it has none of; a wider one takes in the neighbours.
    private const double WeightOverStar = 1.2, LeastWeight = 2, MostWeight = 4;

    // The weight is cut this many sigmas out, and the sky round a star is read in a ring this wide beyond.
    private const double Reach = 3;
    private const int Ring = 4;

    /// <summary>The ground a star needs about it that no other one stands on, px: the widest window and the ring round it.</summary>
    public const int Ground = (int)(Reach * MostWeight) + Ring;

    // The pixels across the widest window, and those of the ring round it (352) with room to spare.
    private const int MostAcross = (2 * (int)(Reach * MostWeight)) + 2, MostInRing = 512;

    // A star's sums this many sigmas from the others' middle are held there: a neighbour, a defect, a cosmic ray.
    private const float HeldAt = 4f;

    // A colour's light has to stand this many times over its own error, or there is none to read.
    private const double LeastLight = 5;

    private const int MostRounds = 40;
    private const double WidthSettled = 0.02, SettledPx = 1e-3, SettledAtCornerPx = 3e-3;

    /// <summary>The weight to begin with for stars of this sigma, px.</summary>
    public static double WeightFor(double starSigma) => Math.Clamp(WeightOverStar * starSigma, LeastWeight, MostWeight);

    /// <summary>
    /// Reads a colour's law about <paramref name="stars"/>, on the photosites of <paramref name="colour"/> (every pixel where <paramref name="pattern"/>
    /// is null). Null where fewer than <paramref name="leastStars"/> have their window on the frame, the colour has no light there, its law does not
    /// settle, or the settled law lies further than <paramref name="mostShift"/> px off at the frame's middle along an axis or draws the colour larger
    /// by more than <paramref name="mostLarger"/>.
    /// </summary>
    /// <param name="weight">The weight to begin with (<see cref="WeightFor"/>); it follows the colour's own width from there, unless it is
    /// <paramref name="held"/>.</param>
    /// <param name="held">Whether the weight stays as it is: another colour's <see cref="Law.Weight"/>, to be compared with it.</param>
    /// <param name="sized">Whether the share is read too; without it the law is a shift alone.</param>
    /// <param name="ground">Where the plane holds data round the stars only, what it holds: null is answered where a law on the way leaves it. Null for a whole frame.</param>
    public static Law? Read(float[,] plane, int[,]? pattern, int colour, ReadOnlySpan<ColourSite> stars, Vector2 middle, double weight,
        bool held, bool sized, double mostShift, double mostLarger, int leastStars, StarGround? ground = null)
    {
        var (u, v, sky) = (new float[stars.Length], new float[stars.Length], new float[stars.Length]);
        var (light, alongX, alongY, size) = (new float[stars.Length], new float[stars.Length], new float[stars.Length], new float[stars.Length]);
        var scratch = new float[Math.Max(stars.Length, MostInRing)];
        var (dx, dy, larger) = (0.0, 0.0, 0.0);
        var isSettling = true;
        for (var round = 0; round < MostRounds; round++)
        {
            var count = 0;
            for (var i = 0; i < stars.Length; i++)
            {
                var star = stars[i];
                var (fromX, fromY) = ((double)star.X - middle.X, (double)star.Y - middle.Y);
                var (offX, offY) = (dx + (larger * fromX), dy + (larger * fromY));
                if (ground is not null && !ground.Reaches(offX, offY))
                {
                    return null;
                }
                var (x, y) = (star.X + offX, star.Y + offY);
                if (isSettling)
                {
                    sky[i] = SkyRound(plane, pattern, colour, x, y, weight, scratch);
                }
                var (sum, sumX, sumY, squares) = Under(plane, pattern, colour, x, y, weight, sky[i]);
                if (!double.IsFinite(sum))
                {
                    continue; // over the frame's edge, or on a pixel without data
                }
                (u[count], v[count]) = ((float)fromX, (float)fromY);
                // Over the star's own light, so that a bright one says no more than another.
                (light[count], alongX[count], alongY[count], size[count]) =
                    ((float)(sum / star.Flux), (float)(sumX / star.Flux), (float)(sumY / star.Flux), (float)(squares / star.Flux));
                count++;
            }
            if (count < leastStars)
            {
                return null;
            }
            Hold(light.AsSpan(0, count), scratch);
            Hold(alongX.AsSpan(0, count), scratch);
            Hold(alongY.AsSpan(0, count), scratch);
            Hold(size.AsSpan(0, count), scratch);

            var (all, atU, atV, lever, offAlongX, offAlongY, turned, wide) = (0.0, 0.0, 0.0, 0.0, 0.0, 0.0, 0.0, 0.0);
            for (var i = 0; i < count; i++)
            {
                all += light[i];
                atU += (double)light[i] * u[i];
                atV += (double)light[i] * v[i];
                lever += light[i] * (((double)u[i] * u[i]) + ((double)v[i] * v[i]));
                offAlongX += alongX[i];
                offAlongY += alongY[i];
                turned += ((double)alongX[i] * u[i]) + ((double)alongY[i] * v[i]);
                wide += size[i];
            }
            if (!(all > 0))
            {
                return null;
            }
            // The stars' own width in the colour, freed of the weight's: where both are round, 1 / measured = 1 / own + 1 / weight, in squares.
            var own = 1 / Math.Max((all / Math.Max(wide, 0.05 * all)) - (1 / (weight * weight)), 0.04);
            // Under the weight a star that is off by one pixel shows this much less of it.
            var gain = 1 + (own / (weight * weight));
            var about = lever - (((atU * atU) + (atV * atV)) / all);
            var share = sized && about > 0 ? (turned - (((atU * offAlongX) + (atV * offAlongY)) / all)) / about : 0;
            var (stepX, stepY) = ((offAlongX - (atU * share)) / all, (offAlongY - (atV * share)) / all);
            (dx, dy, larger) = (dx + (gain * stepX), dy + (gain * stepY), larger + (gain * share));

            if (isSettling)
            {
                var wanted = held ? weight : WeightFor(Math.Sqrt(own));
                isSettling = Math.Abs(wanted - weight) > WidthSettled;
                weight += 0.7 * (wanted - weight);
            }
            else if (Math.Max(Math.Abs(stepX), Math.Abs(stepY)) < SettledPx && Math.Abs(share) * middle.Length() < SettledAtCornerPx)
            {
                // Asked of the law that settled, never of a step on the way to it: a first step can overshoot a colour that lies within both (#2916).
                return Math.Max(Math.Abs(dx), Math.Abs(dy)) > mostShift || Math.Abs(larger) > mostLarger
                    ? null
                    : Settled(count, all, gain, about, atU / all, atV / all);
            }
        }
        return null;

        // The law, with what it is off by: how far the stars' moments scatter about the nothing they now add up to.
        Law? Settled(int count, double all, double gain, double about, double middleU, double middleV)
        {
            var (uneven, acrossX, acrossY, turning) = (0.0, 0.0, 0.0, 0.0);
            for (var i = 0; i < count; i++)
            {
                var over = light[i] - (all / count);
                var turn = (alongX[i] * (u[i] - middleU)) + (alongY[i] * (v[i] - middleV));
                uneven += over * over;
                acrossX += (double)alongX[i] * alongX[i];
                acrossY += (double)alongY[i] * alongY[i];
                turning += turn * turn;
            }
            if (all < LeastLight * Math.Sqrt(uneven))
            {
                return null;
            }
            var ofOne = gain * Math.Sqrt(count) / all;
            return new Law(dx, dy, larger, sized && about > 0 ? gain * Math.Sqrt(turning) / about : double.NaN,
                ofOne * Math.Sqrt(acrossX), ofOne * Math.Sqrt(acrossY), count, weight);
        }
    }

    // The middle of the colour's photosites in the ring round a star's window; NaN where the ring leaves the frame.
    private static float SkyRound(float[,] plane, int[,]? pattern, int colour, double x, double y, double weight, float[] scratch)
    {
        var (inner, outer) = (Reach * weight, (Reach * weight) + Ring);
        var (inside, outside) = (inner * inner, outer * outer);
        var (top, bottom, left, right) = ((int)Math.Ceiling(y - outer), (int)Math.Floor(y + outer), (int)Math.Ceiling(x - outer), (int)Math.Floor(x + outer));
        if (top < 0 || left < 0 || bottom >= plane.GetLength(0) || right >= plane.GetLength(1))
        {
            return float.NaN;
        }
        var count = 0;
        for (var py = top; py <= bottom; py++)
        {
            for (var px = left; px <= right; px++)
            {
                var away = ((px - x) * (px - x)) + ((py - y) * (py - y));
                if (away > inside && away <= outside && (pattern is null || pattern[py & 1, px & 1] == colour) && !float.IsNaN(plane[py, px]))
                {
                    scratch[count++] = plane[py, px];
                }
            }
        }
        return count == 0 ? float.NaN : StatisticsHelper.MedianFast(scratch.AsSpan(0, count));
    }

    // A star's light over its sky under the weight, its first moment about (x, y) along each axis, and half its second. NaN where the window leaves the
    // frame or a pixel in it holds none.
    private static (double Sum, double AlongX, double AlongY, double Squares) Under(
        float[,] plane, int[,]? pattern, int colour, double x, double y, double weight, float sky)
    {
        var reach = Reach * weight;
        var (cut, falls) = (reach * reach, 1 / (2 * weight * weight));
        var (top, bottom, left, right) = ((int)Math.Ceiling(y - reach), (int)Math.Floor(y + reach), (int)Math.Ceiling(x - reach), (int)Math.Floor(x + reach));
        if (float.IsNaN(sky) || top < 0 || left < 0 || bottom >= plane.GetLength(0) || right >= plane.GetLength(1))
        {
            return (double.NaN, 0, 0, 0);
        }
        // The weight is one along x times one along y.
        Span<double> across = stackalloc double[MostAcross];
        for (var px = left; px <= right; px++)
        {
            across[px - left] = Math.Exp(-(px - x) * (px - x) * falls);
        }
        var step = pattern is null ? 1 : 2;
        var (sum, alongX, alongY, squares) = (0.0, 0.0, 0.0, 0.0);
        for (var py = top; py <= bottom; py++)
        {
            var offY = py - y;
            var down = Math.Exp(-offY * offY * falls);
            for (var phase = 0; phase < step; phase++)
            {
                if (pattern is not null && pattern[py & 1, (left + phase) & 1] != colour)
                {
                    continue;
                }
                for (var px = left + phase; px <= right; px += step)
                {
                    var offX = px - x;
                    var away = (offX * offX) + (offY * offY);
                    if (away <= cut)
                    {
                        var value = across[px - left] * down * (plane[py, px] - sky);
                        sum += value;
                        alongX += value * offX;
                        alongY += value * offY;
                        squares += value * away / 2;
                    }
                }
            }
        }
        return (sum, alongX, alongY, squares);
    }

    // Holds what stands far off the others at the edge of them, on both sides alike.
    private static void Hold(Span<float> values, float[] scratch)
    {
        var copy = scratch.AsSpan(0, values.Length);
        values.CopyTo(copy);
        var (middle, mad) = StatisticsHelper.MedianAndMad(copy);
        var most = HeldAt * StatisticsHelper.MAD_TO_SD * mad;
        foreach (ref var value in values)
        {
            value = Math.Clamp(value, middle - most, middle + most);
        }
    }
}
