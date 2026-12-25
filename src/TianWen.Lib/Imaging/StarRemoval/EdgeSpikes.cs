using System;
using System.Collections.Immutable;
using System.Linq;
using TianWen.Lib.Stat;

namespace TianWen.Lib.Imaging.StarRemoval;

/// <summary>
/// The spikes that one bright star has along the sensor's sides, up and down or left and right, whether the photo's other stars have any or not.
/// </summary>
/// <remarks>
/// <para>
/// An off-axis guider's prism stands beside the sensor and close to it, and only the light of the stars near it passes its straight edge. That bends a part of the
/// light into a line across the edge: on the photo of the Pleiades of 2025-10-28 two bright stars at the lower edge have one, and none of the other 200. So
/// <see cref="SharedSpikes"/>, which reads what all of them have in common, finds nothing there, and the ends of those lines stood in the plate (#2939).
/// </para>
/// <para>
/// One star alone tells little of a spike, for there are neighbours and nebulae beside it. What an edge does to its light tells it from both: the line goes to both
/// sides of the star and along the sensor's own sides, is as wide as a star, and has a quarter of the light at twice the distance. Run by itself on each of the
/// 17 photos of the camera with that guider, without the giant step or the shared spikes before it, it reads 28 of their 1,448 bright stars as having one: 27 up
/// and down, 21 of them in the lowest 272 px and five within 320 px of the upper edge, and one false one along the row of a star beside the Trapezium, which the
/// builder, with the giant step first, does not have.
/// </para>
/// <para>
/// A sensor whose pixels have small lenses in rows and columns gives every bright star a faint cross of the same kind. On four photos of a QSI camera 58 of 136 have
/// it up and down and 54 left and right. Where a photo's stars share it <see cref="SharedSpikes"/> has it already, and no
/// star is asked for another along it: beside the cross of a spider on a photo of Omega Centauri nine of 81 stars were given one, and it changed no more than a
/// noise of what was left there, as often for the worse.
/// </para>
/// </remarks>
internal sealed class EdgeSpikes
{
    // Read from here on, px from the star's middle, past its burnt top, and no further than so many.
    private const int FromPx = 8;
    private const int MostPx = 72;

    // Whether there is one is told from here on and up to here: further out next to nothing of its light is left over the noise.
    private const int TellFromPx = 9;
    private const int TellToPx = 41;

    // Just past the burnt top the round light is steep and its edge ragged, and what is left of taking it off there is several noises either way: the first rows of
    // both of the Rosette photo's stars with a line were 5 to 13 noises low, which hid it. So a star that says nothing from TellFromPx is asked once more from here.
    private const int PastTopPx = 13;

    // From there on the range is short enough for a filament, as bright far out as near, to pass for the form. So then the light has to fall as well, on one
    // side of the star at least: from FarFromPx out it stands at most at this share of what it does before NearToPx. An edge's line has about a quarter there.
    // Nebula can rise along one half of a line, as on the Horsehead photo, but a filament falls on neither.
    private const int NearToPx = 21, FarFromPx = 28;
    private const double MostFar = 2.0 / 3.0;

    // A line that only the second look finds, having said nothing from as near, also has to stand over what is left of it and over what is right of it, each by
    // itself, up and down the star: at least LeastSides of those four by so many times the noise. Where nebula rises across the star its middle stands over the
    // middle of both sides, but over one side only. All four are not asked, for a neighbour can lie on one side. The least of the lines that this look adds on the
    // photos had 0.7 noises on its third side. The first look's are not asked: the short lines of a QSI camera's photos hold next to nothing that far out.
    private const double LeastOverSide = 0.3;
    private const int LeastSides = 3;

    // The light just beside it, px from its middle, which is what it is read against.
    private const int BesideFromPx = 4;
    private const int BesideToPx = 8;

    // It is searched so far off the sensor's sides, in such steps, degrees: the prism's lines are half a degree off at most. The rays of a camera lens's iris point
    // anywhere, and all of its stars have them. Near the star one of those a few degrees off looks the same, so along no direction as far off as that may both
    // sides have so many times as much light: a neighbour there makes one of them higher, a ray both.
    private const double MostTilt = 1.0;
    private const double RaysTilt = 8.0;
    private const double TiltStep = 0.5;
    private const double LeastBetter = 1.05;

    // On each side of the star it stands so many times over what is left of the light beside the form that an edge gives it, and with this share of the most that it
    // does in any direction it is about as clear, ...
    private const double LeastTimes = 6.0, AboutAsClear = 0.7;

    // ... on the one side at most so many times as high as on the other, ...
    private const double MostUneven = 3.0;

    // ... and three to five pixels beside its middle it has at most this share of the light there.
    private const double MostWide = 0.35;

    // With fewer rows of pixels on a side, by the photo's edge or where there is no data, nothing is said.
    private const int LeastRows = 16;

    // A small star on the line is a bump in it: so many rows at most, no nearer to the star than this, px, and so many times over what is left beside the form;
    // and so many rows on either side of those have some of its light.
    private const int MostBumpRows = 8, BumpFromPx = 14, BumpSkirtRows = 2;
    private const double LeastBump = 4.0;

    // How it is told how wide it is: in such steps, px, and out to where it has this share of its middle's light.
    private const double AcrossStep = 0.5;
    private const int AcrossSteps = (int)(BesideFromPx / AcrossStep) + 1;
    private const double LeastAcross = 0.05;

    // Its light along it is told in pieces, each so many times as far out as the one before.
    private const double PieceRatio = 1.2;

    private readonly ImmutableArray<Line> _lines;

    // Where the middle of the star's round light lies from the middle that it was given, px.
    private readonly double _offX, _offY;

    private EdgeSpikes(ImmutableArray<Line> lines, double offX, double offY) => (_lines, _offX, _offY) = (lines, offX, offY);

    // One line through the star: along a column of pixels or along a row, by how much it leaves it a pixel, its light across it for a middle of one, and the light of
    // its middle by colour, side (up or left first) and piece.
    private sealed record Line(bool IsUpright, double Slope, float[] Across, float[][][] Light, int Pieces);

    /// <summary>How many lines go through the star: one or two.</summary>
    public int Count => _lines.Length;

    /// <summary>How far they reach from the star's middle, px.</summary>
    public int ReachPx { get; private init; }

    /// <summary>Their light at an offset from the star's middle.</summary>
    public double At(int channel, double dx, double dy)
    {
        var most = 0.0;
        (dx, dy) = (dx - _offX, dy - _offY);
        foreach (var line in _lines)
        {
            var (along, beside) = line.IsUpright ? (dy, dx - (line.Slope * dy)) : (dx, dy - (line.Slope * dx));
            var share = Across(line.Across, Math.Abs(beside));
            if (share > 0)
            {
                most = Math.Max(most, share * Along(line.Light[channel][along < 0 ? 0 : 1], line.Pieces, Math.Abs(along)));
            }
        }
        return most;
    }

    /// <summary>Reads them off a photo; null where the star has none.</summary>
    /// <param name="planes">The photo's colours, row by row.</param>
    /// <param name="absent">The pixels without data.</param>
    /// <param name="star">The star, bright enough to have light of its own <see cref="FromPx"/> px from its middle.</param>
    /// <param name="shared">Where the spikes point that all of the photo's stars have, degrees (<see cref="SharedSpikes.Degrees"/>). Those are out already, and
    /// along a side of the sensor that one of them runs along no line is asked for: what is left there is by how much this star's spike is unlike the others'.</param>
    public static EdgeSpikes? Read(float[][] planes, int width, int height, BitMatrix? absent, in BrightStar star, ImmutableArray<double> shared)
    {
        const int Half = MostPx + BesideToPx + 6;
        const int Side = (2 * Half) + 1;
        var channels = planes.Length;
        var (x0, y0) = ((int)Math.Round(star.X) - Half, (int)Math.Round(star.Y) - Half);
        // The light about the star in every colour and in all of them together, less what is the same all round it; NaN where there is none.
        using var patch = ScratchMemory.Rent<float>((channels + 2) * Side * Side);
        var light = patch.Memory.Span[..((channels + 1) * Side * Side)];
        var scratch = patch.Memory.Span.Slice((channels + 1) * Side * Side, Side * Side);
        for (var c = 0; c < channels; c++)
        {
            Cut(planes[c], width, height, absent, x0, y0, Side, light.Slice(c * Side * Side, Side * Side));
        }
        var (cx, cy) = MiddleOfItsLight(light[..(channels * Side * Side)], Side, star.X - x0, star.Y - y0, star.Noise);
        for (var c = 0; c < channels; c++)
        {
            LevelRings(light.Slice(c * Side * Side, Side * Side), Side, cx, cy, scratch);
        }
        var all = light.Slice(channels * Side * Side, Side * Side);
        for (var i = 0; i < all.Length; i++)
        {
            var sum = 0f;
            for (var c = 0; c < channels; c++)
            {
                sum += light[(c * Side * Side) + i];
            }
            all[i] = sum / channels;
        }

        var lines = ImmutableArray.CreateBuilder<Line>(2);
        var reach = 0;
        foreach (var isUpright in (ReadOnlySpan<bool>)[true, false])
        {
            if (shared.Any(degrees => Math.Abs(Math.IEEERemainder(degrees - (isUpright ? 90 : 0), 180)) <= RaysTilt))
            {
                continue;
            }
            var about = new About(Side, cx, cy, isUpright);
            // Told from as near as TellFromPx, and where that says nothing once more from past the burnt top's ragged edge.
            var (slope, fromPx) = (Find(all, about, star.Noise, TellFromPx), TellFromPx);
            if (slope is null)
            {
                (slope, fromPx) = (Find(all, about, star.Noise, PastTopPx), PastTopPx);
                slope = slope is { } found && (Falls(all, about, found, -1) || Falls(all, about, found, +1))
                    && SidesItStandsOver(all, about, found, star.Noise) >= LeastSides ? found : null;
            }
            if (slope is not { } tilt)
            {
                continue;
            }
            var across = AcrossIt(all, about, tilt);
            if ((across[(int)(3 / AcrossStep)] + across[(int)(3.5 / AcrossStep)] + across[(int)(4 / AcrossStep)]) / 3.0 > MostWide)
            {
                continue;
            }
            var (starsUp, starsDown) = (RowsOfStars(all, about, tilt, -1, star.Noise, fromPx), RowsOfStars(all, about, tilt, +1, star.Noise, fromPx));
            var along = new float[channels][][];
            var (upPieces, downPieces) = (0, 0);
            for (var c = 0; c < channels; c++)
            {
                var own = light.Slice(c * Side * Side, Side * Side);
                along[c] = [SideOfIt(own, about, tilt, -1, across, starsUp, out var up), SideOfIt(own, about, tilt, +1, across, starsDown, out var down)];
                (upPieces, downPieces) = (Math.Max(upPieces, up), Math.Max(downPieces, down));
            }
            var pieces = Math.Max(upPieces, downPieces);
            // An edge's line goes to both sides: without light on one of them there is none to take.
            if (upPieces > 0 && downPieces > 0)
            {
                lines.Add(new Line(isUpright, tilt, across, along, pieces));
                reach = Math.Max(reach, (int)Math.Ceiling(EndOf(pieces - 1)));
            }
        }
        var (offX, offY) = (cx - (star.X - x0), cy - (star.Y - y0));
        return lines.Count == 0 ? null : new EdgeSpikes(lines.ToImmutable(), offX, offY) { ReachPx = reach + (int)Math.Ceiling(Math.Max(Math.Abs(offX), Math.Abs(offY))) };
    }

    // Where a star stands in its patch, and which way is along.
    private readonly record struct About(int Side, double X, double Y, bool IsUpright)
    {
        private (double Along, double Beside) Middle => IsUpright ? (Y, X) : (X, Y);

        // The row of pixels (a column, for a line along a row) so many px to one side of the star, and how far along that is; and where the line is in it.
        public int RowAt(int sign, int r) => (int)Math.Round(Middle.Along + (sign * r));

        public double AlongAt(int row) => row - Middle.Along;

        public double LineAt(int row, double slope) => Middle.Beside + (slope * AlongAt(row));

        public bool Has(int row, int beside) => row >= 0 && beside >= 0 && row < Side && beside < Side;

        public int Index(int row, int beside) => IsUpright ? (row * Side) + beside : (beside * Side) + row;
    }

    private static void Cut(float[] plane, int width, int height, BitMatrix? absent, int x0, int y0, int side, Span<float> into)
    {
        for (var y = 0; y < side; y++)
        {
            for (var x = 0; x < side; x++)
            {
                var (px, py) = (x0 + x, y0 + y);
                into[(y * side) + x] = px < 0 || py < 0 || px >= width || py >= height || (absent is { } without && without[py, px]) ? float.NaN : plane[(py * width) + px];
            }
        }
    }

    // Where the middle of the star's round light lies, in its patch: what is left after that light is taken off about a middle a quarter of a pixel wrong is higher
    // on one side of the star than on the other, and that halved how clear the line of a star of the Rosette photo of 2025-12-17 was. A burnt-out star's middle is
    // often off by so much. So the middle is moved until as little as can be is left of the slope of the round light. What is far brighter than that slope explains
    // (a neighbour) has no say.
    private static (double X, double Y) MiddleOfItsLight(ReadOnlySpan<float> colours, int side, double x, double y, double noise)
    {
        const int Times = 4, NearestPx = 6, FarthestPx = 40;
        const double Farthest = 1.5;
        var channels = colours.Length / (side * side);
        using var work = ScratchMemory.Rent<float>(3 * side * side);
        var mean = work.Memory.Span[..(side * side)];
        var level = work.Memory.Span.Slice(side * side, side * side);
        var byRing = work.Memory.Span.Slice(2 * side * side, side * side);
        for (var i = 0; i < mean.Length; i++)
        {
            var sum = 0f;
            for (var c = 0; c < channels; c++)
            {
                sum += colours[(c * side * side) + i];
            }
            mean[i] = sum / channels;
        }
        var (atX, atY) = (x, y);
        for (var time = 0; time < Times; time++)
        {
            mean.CopyTo(level);
            LevelRings(level, side, atX, atY, byRing);
            // What was taken off: the round light.
            for (var i = 0; i < level.Length; i++)
            {
                level[i] = mean[i] - level[i];
            }
            var (xx, xy, yy, xr, yr) = (0.0, 0.0, 0.0, 0.0, 0.0);
            for (var py = 1; py < side - 1; py++)
            {
                for (var px = 1; px < side - 1; px++)
                {
                    var far = Math.Sqrt(((px - atX) * (px - atX)) + ((py - atY) * (py - atY)));
                    if (far < NearestPx || far > FarthestPx)
                    {
                        continue;
                    }
                    var i = (py * side) + px;
                    var (gx, gy) = ((level[i + 1] - level[i - 1]) / 2.0, (level[i + side] - level[i - side]) / 2.0);
                    var left = (double)mean[i] - level[i];
                    if (!double.IsFinite(gx) || !double.IsFinite(gy) || !double.IsFinite(left)
                        || Math.Abs(left) > (Farthest * Math.Sqrt((gx * gx) + (gy * gy))) + (3.0 * noise))
                    {
                        continue;
                    }
                    (xx, xy, yy, xr, yr) = (xx + (gx * gx), xy + (gx * gy), yy + (gy * gy), xr + (gx * left), yr + (gy * left));
                }
            }
            var det = (xx * yy) - (xy * xy);
            if (!(det > 1e-6 * xx * yy))
            {
                break;
            }
            // The light of a star a step to one side of the middle taken is that about the middle, less that step times its slope.
            (atX, atY) = (atX - (((yy * xr) - (xy * yr)) / det), atY - (((xx * yr) - (xy * xr)) / det));
            if (!(Math.Abs(atX - x) <= Farthest && Math.Abs(atY - y) <= Farthest))
            {
                return (x, y);
            }
        }
        return (atX, atY);
    }

    // Takes from every pixel the middle of all that are as far from the star: its own round light, and the sky. Twice, for in a ring a pixel wide the light of a star
    // falls by some tenths, and the line in it moves its middle by a part of that: a tenth of the round light was missing on a line. What the first time leaves is flat.
    private static void LevelRings(Span<float> patch, int side, double x, double y, Span<float> byRing)
    {
        var rings = side / 2;
        double From(int i) => Math.Sqrt((((i % side) - x) * ((i % side) - x)) + (((i / side) - y) * ((i / side) - y)));
        // Where each ring starts among the pixels sorted by ring, and how many of it are there so far.
        Span<int> starts = stackalloc int[rings + 2];
        Span<int> counts = stackalloc int[rings + 1];
        Span<float> middles = stackalloc float[rings + 1];
        for (var time = 0; time < 2; time++)
        {
            starts.Clear();
            counts.Clear();
            for (var i = 0; i < patch.Length; i++)
            {
                if (float.IsFinite(patch[i]) && (int)Math.Round(From(i)) is var ring && ring <= rings)
                {
                    starts[ring + 1]++;
                }
            }
            for (var ring = 0; ring <= rings; ring++)
            {
                starts[ring + 1] += starts[ring];
            }
            for (var i = 0; i < patch.Length; i++)
            {
                if (float.IsFinite(patch[i]) && (int)Math.Round(From(i)) is var ring && ring <= rings)
                {
                    byRing[starts[ring] + counts[ring]++] = patch[i];
                }
            }
            for (var ring = 0; ring <= rings; ring++)
            {
                middles[ring] = counts[ring] > 0 ? StatisticsHelper.NthSmallest(byRing.Slice(starts[ring], counts[ring]), counts[ring] / 2) : float.NaN;
            }
            for (var i = 0; i < patch.Length; i++)
            {
                patch[i] = From(i) is var r && r < rings ? patch[i] - (float)Between(middles, r) : float.NaN;
            }
        }
    }

    // On the curve through the rings on either side and the next ones, for a star's light bends too much for a straight piece from one to the next.
    private static double Between(ReadOnlySpan<float> middles, double r)
    {
        var ring = (int)r;
        var t = r - ring;
        var (at, next) = ((double)middles[ring], (double)middles[ring + 1]);
        if (ring == 0 || ring + 2 >= middles.Length || !float.IsFinite(middles[ring - 1]) || !float.IsFinite(middles[ring + 2]))
        {
            return at + (t * (next - at));
        }
        var (before, after) = ((double)middles[ring - 1], (double)middles[ring + 2]);
        return at + (0.5 * t * (next - before + (t * ((2.0 * before) - (5.0 * at) + (4.0 * next) - after + (t * ((3.0 * (at - next)) + after - before))))));
    }

    // The light of the row beside the line; NaN where too little of it is there.
    private static float Beside(ReadOnlySpan<float> light, in About about, int row, double line)
    {
        Span<float> beside = stackalloc float[2 * (BesideToPx - BesideFromPx + 1)];
        var (middle, n) = ((int)Math.Round(line), 0);
        for (var t = BesideFromPx; t <= BesideToPx; t++)
        {
            foreach (var at in (ReadOnlySpan<int>)[middle - t, middle + t])
            {
                if (about.Has(row, at) && float.IsFinite(light[about.Index(row, at)]))
                {
                    beside[n++] = light[about.Index(row, at)];
                }
            }
        }
        return n < beside.Length / 2 ? float.NaN : StatisticsHelper.MedianFast(beside[..n]);
    }

    // Whether the light on one side of the star falls on its way out, by the middle of its rows near and far.
    private static bool Falls(ReadOnlySpan<float> light, in About about, double slope, int sign)
    {
        Span<float> near = stackalloc float[NearToPx - PastTopPx];
        Span<float> far = stackalloc float[TellToPx - FarFromPx];
        var (n, f) = (0, 0);
        for (var r = PastTopPx; r < TellToPx; r++)
        {
            if (LightAt(light, about, slope, sign, r) is { } here)
            {
                if (r < NearToPx)
                {
                    near[n++] = (float)here;
                }
                else if (r >= FarFromPx)
                {
                    far[f++] = (float)here;
                }
            }
        }
        return n > 0 && f > 0 && StatisticsHelper.MedianFast(far[..f]) <= MostFar * StatisticsHelper.MedianFast(near[..n]);
    }

    // Over how many of its sides, left and right of each half, the line stands by more than so many times the noise.
    private static int SidesItStandsOver(ReadOnlySpan<float> light, in About about, double slope, double noise)
    {
        Span<float> over = stackalloc float[TellToPx - PastTopPx];
        Span<float> beside = stackalloc float[BesideToPx - BesideFromPx + 1];
        var sides = 0;
        foreach (var sign in (ReadOnlySpan<int>)[-1, +1])
        {
            foreach (var side in (ReadOnlySpan<int>)[-1, +1])
            {
                var n = 0;
                for (var r = PastTopPx; r < TellToPx; r++)
                {
                    var row = about.RowAt(sign, r);
                    var middle = (int)Math.Round(about.LineAt(row, slope));
                    if (!about.Has(row, middle - 1) || !about.Has(row, middle + 1))
                    {
                        continue;
                    }
                    var m = 0;
                    for (var t = BesideFromPx; t <= BesideToPx; t++)
                    {
                        var at = middle + (side * t);
                        if (about.Has(row, at) && float.IsFinite(light[about.Index(row, at)]))
                        {
                            beside[m++] = light[about.Index(row, at)];
                        }
                    }
                    var on = (light[about.Index(row, middle - 1)] + light[about.Index(row, middle)] + light[about.Index(row, middle + 1)]) / 3f;
                    if (m > beside.Length / 2 && float.IsFinite(on))
                    {
                        over[n++] = on - StatisticsHelper.MedianFast(beside[..m]);
                    }
                }
                sides += n >= LeastRows / 2 && StatisticsHelper.MedianFast(over[..n]) > LeastOverSide * noise ? 1 : 0;
            }
        }
        return sides;
    }

    // How far the line leaves the sensor's side a pixel, where there is one: of the directions in which the less clear one of its two sides is about as clear as in any,
    // the one with the most light. By its light alone it leant over to a small star close beside it.
    private static double? Find(ReadOnlySpan<float> light, in About about, double noise, int fromPx)
    {
        const int Most = (int)(MostTilt / TiltStep), Rays = (int)(RaysTilt / TiltStep);
        Span<(double Up, double Down, double Times)> at = stackalloc (double, double, double)[(2 * Most) + 1];
        var clearest = 0.0;
        for (var k = -Most; k <= Most; k++)
        {
            var (up, upTimes, _) = HalfOf(light, about, SlopeOf(k), -1, noise, fromPx);
            var (down, downTimes, _) = HalfOf(light, about, SlopeOf(k), +1, noise, fromPx);
            at[k + Most] = (up, down, Math.Min(upTimes, downTimes));
            clearest = Math.Max(clearest, at[k + Most].Times);
        }
        if (clearest < LeastTimes)
        {
            return null;
        }
        var (bestUp, bestDown, slope) = (0.0, 0.0, 0.0);
        for (var k = -Most; k <= Most; k++)
        {
            var (up, down, times) = at[k + Most];
            if (times >= Math.Max(LeastTimes, AboutAsClear * clearest) && up + down > bestUp + bestDown)
            {
                (bestUp, bestDown, slope) = (up, down, SlopeOf(k));
            }
        }
        var holds = Math.Max(bestUp, bestDown) <= MostUneven * Math.Min(bestUp, bestDown);
        for (var k = Most + 1; holds && k <= Rays; k++)
        {
            foreach (var tilt in (ReadOnlySpan<double>)[SlopeOf(k), SlopeOf(-k)])
            {
                holds &= HalfOf(light, about, tilt, -1, noise, fromPx).Height <= LeastBetter * bestUp || HalfOf(light, about, tilt, +1, noise, fromPx).Height <= LeastBetter * bestDown;
            }
        }
        return holds ? slope : null;

        static double SlopeOf(int step) => Math.Tan(double.DegreesToRadians(step * TiltStep));
    }

    // How high one side of it stands 10 px from the star, by the form that an edge gives it, how many times over what that form leaves, and that.
    private static (double Height, double Times, double Left) HalfOf(ReadOnlySpan<float> light, in About about, double slope, int sign, double noise, int fromPx)
    {
        Span<double> read = stackalloc double[TellToPx - TellFromPx];
        Span<double> form = stackalloc double[TellToPx - TellFromPx];
        var n = 0;
        for (var r = fromPx; r < TellToPx; r++)
        {
            if (LightAt(light, about, slope, sign, r) is { } here)
            {
                (read[n], form[n++]) = (here, FormAt(about.AlongAt(about.RowAt(sign, r))));
            }
        }
        if (n < LeastRows)
        {
            return default;
        }
        var whole = FitWithout(read[..n], form[..n], 0, 0, noise);
        Span<double> over = stackalloc double[n];
        for (var i = 0; i < n; i++)
        {
            over[i] = read[i] - (whole.Height * form[i]);
        }
        // A small star on the line is no word against it: one 38 px out had a star of the Sculptor photo refused whose line is as clear as the others'. Without
        // its rows the rest has to say on its own that there is a line.
        var (top, from, to) = BumpIn(over, form[..n]);
        if (n - (to - from) >= LeastRows && FitWithout(read[..n], form[..n], from, to, noise) is var rest && read[top] - (rest.Height * form[top]) >= LeastBump * rest.Left)
        {
            return rest;
        }
        return whole;
    }

    // The light of the line's middle, three pixels wide, so many px to one side of the star, over what is beside it; null where either is missing.
    private static double? LightAt(ReadOnlySpan<float> light, in About about, double slope, int sign, int r)
    {
        var row = about.RowAt(sign, r);
        var line = about.LineAt(row, slope);
        var middle = (int)Math.Round(line);
        if (!about.Has(row, middle - 1) || !about.Has(row, middle + 1))
        {
            return null;
        }
        var over = ((light[about.Index(row, middle - 1)] + light[about.Index(row, middle)] + light[about.Index(row, middle + 1)]) / 3f) - Beside(light, about, row, line);
        return float.IsFinite(over) ? over : null;
    }

    // Whether a small star stands on the line, by how far that is from this one, px.
    private static bool[] RowsOfStars(ReadOnlySpan<float> light, in About about, double slope, int sign, double noise, int fromPx)
    {
        var (height, _, left) = HalfOf(light, about, slope, sign, noise, fromPx);
        var rows = new bool[MostPx];
        for (var r = BumpFromPx; r < MostPx; r++)
        {
            if (LightAt(light, about, slope, sign, r) is { } here && here - (height * FormAt(r)) >= LeastBump * left)
            {
                var from = Math.Max(BumpFromPx, r - BumpSkirtRows);
                rows.AsSpan(from, Math.Min(MostPx, r + BumpSkirtRows + 1) - from).Fill(true);
            }
        }
        return rows;
    }

    // The form fitted to the rows but those of a bump: its height, how many times that is over what it leaves, and that.
    private static (double Height, double Times, double Left) FitWithout(ReadOnlySpan<double> read, ReadOnlySpan<double> form, int from, int to, double noise)
    {
        var (own, all, left) = (0.0, 0.0, 0.0);
        for (var i = 0; i < read.Length; i++)
        {
            if (i < from || i >= to)
            {
                own += read[i] * form[i];
                all += form[i] * form[i];
            }
        }
        var height = own / all;
        for (var i = 0; i < read.Length; i++)
        {
            if (i < from || i >= to)
            {
                var off = read[i] - (height * form[i]);
                left += off * off;
            }
        }
        left = Math.Max(Math.Sqrt(left / (read.Length - (to - from))), noise / Math.Sqrt(3.0));
        return (height, height * Math.Sqrt(all) / left, left);
    }

    // The row that stands highest over the form, and the rows about it out to where the light is back on it.
    private static (int Top, int From, int To) BumpIn(ReadOnlySpan<double> over, ReadOnlySpan<double> form)
    {
        // Nearer to the star the line is highest and says the most, so nothing is left out there. The rows go outwards.
        var first = 0;
        while (first < form.Length && form[first] > FormAt(BumpFromPx))
        {
            first++;
        }
        if (first == form.Length)
        {
            return default;
        }
        var top = first;
        for (var i = first + 1; i < over.Length; i++)
        {
            top = over[i] > over[top] ? i : top;
        }
        var (from, to) = (top, top + 1);
        while (to - from < MostBumpRows)
        {
            var (before, after) = (from > first ? over[from - 1] : 0.0, to < over.Length ? over[to] : 0.0);
            if (Math.Max(before, after) <= 0.0)
            {
                break;
            }
            (from, to) = before > after ? (from - 1, to) : (from, to + 1);
        }
        return (top, from, to);
    }

    // A quarter of the light at twice the distance; one 10 px from the star.
    private static double FormAt(double along) => 100.0 / (along * along);

    // Its light so far beside its middle, both sides of the star and of the line together, for a middle of one.
    private static float[] AcrossIt(ReadOnlySpan<float> light, in About about, double slope)
    {
        Span<double> own = stackalloc double[AcrossSteps];
        Span<double> all = stackalloc double[AcrossSteps];
        own.Clear();
        all.Clear();
        for (var r = TellFromPx; r < TellToPx; r++)
        {
            foreach (var sign in (ReadOnlySpan<int>)[-1, +1])
            {
                var row = about.RowAt(sign, r);
                var line = about.LineAt(row, slope);
                var beside = Beside(light, about, row, line);
                var form = FormAt(about.AlongAt(row));
                for (var at = (int)Math.Ceiling(line - BesideFromPx); at <= (int)Math.Floor(line + BesideFromPx); at++)
                {
                    if (!about.Has(row, at) || !float.IsFinite(light[about.Index(row, at)] - beside))
                    {
                        continue;
                    }
                    var place = Math.Abs(at - line) / AcrossStep;
                    var k = Math.Min((int)place, AcrossSteps - 1);
                    for (var next = k; next <= Math.Min(k + 1, AcrossSteps - 1); next++)
                    {
                        var share = 1.0 - Math.Abs(place - next);
                        own[next] += share * form * (light[about.Index(row, at)] - beside);
                        all[next] += share * form * form;
                    }
                }
            }
        }
        var across = new float[AcrossSteps];
        // A line that keeps to its column has no pixel at some of the steps: they are as those beside them say.
        var middle = all[0] > 0 ? own[0] / all[0] : all[1] > 0 ? own[1] / all[1] : 0.0;
        for (var k = 0; k < AcrossSteps; k++)
        {
            var share = k == 0 ? 1.0 : middle > 0 && all[k] > 0 ? own[k] / all[k] / middle : across[k - 1];
            across[k] = share < LeastAcross ? 0f : (float)Math.Min(k == 0 ? 1.0 : across[k - 1], share);
        }
        return across;
    }

    private static double Across(float[] across, double beside)
    {
        var place = beside / AcrossStep;
        var k = (int)place;
        return k >= AcrossSteps ? 0.0 : across[k] + ((place - k) * ((k + 1 < AcrossSteps ? across[k + 1] : 0f) - across[k]));
    }

    private static double StartOf(int piece) => FromPx * Math.Pow(PieceRatio, piece);

    private static double EndOf(int piece) => Math.Min(StartOf(piece + 1), MostPx);

    private static double MiddleOf(int piece) => Math.Sqrt(StartOf(piece) * EndOf(piece));

    private static int PieceCount { get; } = (int)Math.Ceiling(Math.Log((double)MostPx / FromPx) / Math.Log(PieceRatio));

    // One side of it, read from FromPx; where that ends in the ragged rows past the burnt top, once more from past them, and the longer of the two.
    private static float[] SideOfIt(ReadOnlySpan<float> light, in About about, double slope, int sign, float[] across, bool[] stars, out int pieces)
    {
        var near = AlongIt(light, about, slope, sign, across, stars, FromPx, out pieces);
        if (pieces > 0 && EndOf(pieces - 1) > PastTopPx)
        {
            return near;
        }
        var past = AlongIt(light, about, slope, sign, across, stars, PastTopPx, out var further);
        if (further <= pieces)
        {
            return near;
        }
        pieces = further;
        return past;
    }

    // One colour's light of its middle on one side of the star, piece by piece: of each the middle of its rows, and falling all the way out, as an edge's does. A
    // small star on it is no part of it. How many pieces stand over their own noise comes with it, and past them it has none.
    private static float[] AlongIt(ReadOnlySpan<float> light, in About about, double slope, int sign, float[] across, bool[] stars, int firstRow, out int pieces)
    {
        var along = new float[PieceCount];
        var weights = new float[PieceCount];
        Span<float> rows = stackalloc float[MostPx];
        Span<float> off = stackalloc float[MostPx];
        var noise = new float[PieceCount];
        for (var piece = 0; piece < PieceCount; piece++)
        {
            var n = 0;
            var middle = MiddleOf(piece);
            for (var r = (int)Math.Ceiling(StartOf(piece)); r < EndOf(piece); r++)
            {
                if (stars[r] || r < firstRow)
                {
                    continue;
                }
                var row = about.RowAt(sign, r);
                var line = about.LineAt(row, slope);
                var beside = Beside(light, about, row, line);
                var (own, all) = (0.0, 0.0);
                for (var at = (int)Math.Ceiling(line - 3.0); at <= (int)Math.Floor(line + 3.0); at++)
                {
                    if (about.Has(row, at) && Across(across, Math.Abs(at - line)) is > 0 and var share)
                    {
                        own += share * (light[about.Index(row, at)] - beside);
                        all += share * share;
                    }
                }
                if (all > 0 && double.IsFinite(own))
                {
                    // As much as that is at the piece's middle: nearer in than 12 px a piece has two rows, and there the light falls by a fifth from one to the next.
                    rows[n++] = (float)(own / all * Math.Pow(about.AlongAt(row) / middle, 2));
                }
            }
            if (n == 0)
            {
                if (piece > 0 && weights[piece - 1] > 0 && stars[(int)middle])
                {
                    // It goes on beneath the small star by its form.
                    (along[piece], weights[piece], noise[piece]) = ((float)(along[piece - 1] * Math.Pow(MiddleOf(piece - 1) / middle, 2)), 1f, 0f);
                }
                continue;
            }
            rows[..n].CopyTo(off);
            along[piece] = StatisticsHelper.MedianFast(off[..n]);
            weights[piece] = n;
            for (var i = 0; i < n; i++)
            {
                off[i] = Math.Abs(rows[i] - along[piece]);
            }
            noise[piece] = 1.4826f * StatisticsHelper.MedianFast(off[..n]) / MathF.Sqrt(n);
        }
        // Nearer in than what was read there is as much as at the first piece read, and no more.
        var read = 0;
        while (read < PieceCount && weights[read] == 0)
        {
            read++;
        }
        if (EndOf(0) <= firstRow && read < PieceCount)
        {
            along.AsSpan(0, read).Fill(along[read]);
            weights.AsSpan(0, read).Fill(1e-3f);
            noise.AsSpan(0, read).Fill(noise[read]);
        }
        Falling(along, weights);
        pieces = 0;
        while (pieces < PieceCount && weights[pieces] > 0 && along[pieces] > noise[pieces])
        {
            pieces++;
        }
        along.AsSpan(pieces).Clear();
        return along;
    }

    // Holds it to fall from piece to piece: where one is higher than the one before, both have their mean, and so on back.
    private static void Falling(float[] values, float[] weights)
    {
        for (var i = 1; i < values.Length; i++)
        {
            var (from, sum, weight) = (i, (double)values[i] * weights[i], (double)weights[i]);
            while (from > 0 && weight > 0 && sum / weight > values[from - 1])
            {
                from--;
                (sum, weight) = (sum + ((double)values[from] * weights[from]), weight + weights[from]);
            }
            if (from < i && weight > 0)
            {
                values.AsSpan(from, i - from + 1).Fill((float)(sum / weight));
            }
        }
    }

    // The light of its middle so far out: between the middles of two pieces what lies between them, nearer in than the first by the form an edge gives it as far as it
    // was read, and from there on no more.
    private static double Along(float[] light, int pieces, double r)
    {
        if (r >= EndOf(pieces - 1))
        {
            return 0.0;
        }
        var first = MiddleOf(0);
        if (r <= first)
        {
            var from = Math.Max(r, FromPx);
            return light[0] * first * first / (from * from);
        }
        var piece = 0;
        while (piece + 1 < pieces && MiddleOf(piece + 1) < r)
        {
            piece++;
        }
        var (here, next) = (MiddleOf(piece), piece + 1 < pieces ? MiddleOf(piece + 1) : EndOf(piece));
        return light[piece] + ((r - here) / (next - here) * ((piece + 1 < pieces ? light[piece + 1] : 0f) - light[piece]));
    }
}
