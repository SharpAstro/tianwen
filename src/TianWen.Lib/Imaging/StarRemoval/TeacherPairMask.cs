using System;
using System.Collections.Generic;

namespace TianWen.Lib.Imaging.StarRemoval;

/// <summary>One catalogued galaxy's extent in a master's frame pixels (a row of <c>tianwen dataset galaxy-nuclei --ellipses-out</c>).</summary>
/// <param name="AngleRad">The position angle as CPython's <c>math.radians</c> makes it from the TSV's degrees, see <see cref="TeacherPairMask.RadiansOf"/>.</param>
public readonly record struct TeacherEllipse(string Name, double X, double Y, double SemiMajor, double SemiMinor, double AngleRad);

/// <summary>A listed nucleus the export put back, in a master's frame pixels.</summary>
public readonly record struct TeacherNucleus(string Name, int X, int Y);

/// <summary>One clipped top found in a cell: its centre (cell pixel coordinates) and equivalent radius.</summary>
public readonly record struct TeacherTop(double CentreX, double CentreY, double Radius);

/// <summary>The knobs of the teacher pairs' loss mask (the defaults are R14's).</summary>
public readonly record struct TeacherMaskRule(
    double GalaxyScale = 1.25, double MinSemiPx = 16.0, double NucleusKeepPx = 8.0, double MaxSemiPx = 1000.0,
    double TopLevel = 0.95, double TopRadius = 8.0, double ReachBase = 20.0, double ReachPerRadius = 6.0)
{
    /// <summary>R14's rule. A struct's parameterless <c>new()</c> is all zeros, never the parameters' defaults, so ask for this.</summary>
    public static TeacherMaskRule Default { get; } = new(1.25, 16.0, 8.0, 1000.0, 0.95, 8.0, 20.0, 6.0);
}

/// <summary>
/// The loss mask of the teacher's real pairs (docs/plans/star-remover-training.md, "R14" and "The teacher pairs' mask in
/// our own code", #2738), per 256 px cell: the pixels left out of the loss are the catalogued galaxies' grown ellipses
/// (less a disc about each listed nucleus inside) and the zones round the big clipped stars, where the teacher's target is
/// known to be wrong. It was <c>training/star-removal/teacher_masks.py</c>; every arithmetic step is that script's, to the
/// bit, so the keep file it wrote is reproduced byte for byte.
/// </summary>
public static class TeacherPairMask
{
    /// <summary>The side of a cache cell in pixels.</summary>
    public const int Tile = 256;

    /// <summary>Degrees to radians as CPython's <c>math.radians</c> computes it (<c>x * (pi / 180)</c>), which differs from
    /// <see cref="double.DegreesToRadians"/> in the last bit for some inputs.</summary>
    public static double RadiansOf(double degrees) => degrees * (Math.PI / 180.0);

    /// <summary>
    /// Adds to <paramref name="leftOut"/> (<c>[row * 256 + column]</c>) the cell's pixels inside a grown ellipse, less the discs
    /// about the listed nuclei inside that ellipse. A galaxy whose UNSCALED semi-major axis passes
    /// <see cref="TeacherMaskRule.MaxSemiPx"/> is left alone. Returns the names of the galaxies that reach the cell.
    /// </summary>
    public static List<string> Galaxies(int cx, int cy, ReadOnlySpan<TeacherEllipse> ellipses, ReadOnlySpan<TeacherNucleus> nuclei,
        in TeacherMaskRule rule, bool[] leftOut)
    {
        var names = new List<string>();
        var part = new bool[Tile * Tile];
        foreach (var e in ellipses)
        {
            if (e.SemiMajor > rule.MaxSemiPx)
            {
                continue;
            }
            var a2 = Math.Max(e.SemiMajor * rule.GalaxyScale, rule.MinSemiPx);
            var b2 = Math.Max(e.SemiMinor * rule.GalaxyScale, rule.MinSemiPx);
            if (e.X + a2 < cx || e.X - a2 >= cx + Tile || e.Y + a2 < cy || e.Y - a2 >= cy + Tile)
            {
                continue;
            }
            var c = Math.Cos(e.AngleRad);
            var s = Math.Sin(e.AngleRad);
            var any = false;
            for (var y = 0; y < Tile; y++)
            {
                for (var x = 0; x < Tile; x++)
                {
                    var inside = Inside(e.X, e.Y, a2, b2, c, s, cx + x, cy + y);
                    part[y * Tile + x] = inside;
                    any |= inside;
                }
            }
            if (!any)
            {
                continue;
            }
            names.Add(e.Name);
            var keepSq = rule.NucleusKeepPx * rule.NucleusKeepPx;
            foreach (var n in nuclei)
            {
                if (!Inside(e.X, e.Y, a2, b2, c, s, n.X, n.Y))
                {
                    continue;
                }
                for (var y = 0; y < Tile; y++)
                {
                    for (var x = 0; x < Tile; x++)
                    {
                        double dx = cx + x - n.X, dy = cy + y - n.Y;
                        if (!(dx * dx + dy * dy > keepSq))
                        {
                            part[y * Tile + x] = false;
                        }
                    }
                }
            }
            for (var i = 0; i < part.Length; i++)
            {
                leftOut[i] |= part[i];
            }
        }
        return names;
    }

    private static bool Inside(double ex, double ey, double a, double b, double c, double s, double px, double py)
    {
        var dx = px - ex;
        var dy = py - ey;
        var u = (dx * c + dy * s) / a;
        var v = (-dx * s + dy * c) / b;
        return u * u + v * v <= 1.0;
    }

    /// <summary>
    /// Adds to <paramref name="leftOut"/> the pixels within <c>ReachBase + ReachPerRadius * r</c> of each clipped top of
    /// equivalent radius <c>r</c> at least <see cref="TeacherMaskRule.TopRadius"/>. A top is a 4-connected region of pixels
    /// whose brightest channel is at <see cref="TeacherMaskRule.TopLevel"/> or over; <paramref name="input"/> is the
    /// cell's planes (<c>[channel, row, column]</c> float16) in order.
    /// </summary>
    public static List<TeacherTop> Stars(ReadOnlySpan<Half> input, int channels, in TeacherMaskRule rule, bool[] leftOut)
    {
        var tops = new List<TeacherTop>();
        var level = (float)rule.TopLevel;
        var plane = Tile * Tile;
        var top = new bool[plane];
        var total = 0;
        for (var i = 0; i < plane; i++)
        {
            var best = (float)input[i];
            for (var ch = 1; ch < channels; ch++)
            {
                var v = (float)input[ch * plane + i];
                if (float.IsNaN(v) || v > best && !float.IsNaN(best))
                {
                    best = v;
                }
            }
            if (best >= level)
            {
                top[i] = true;
                total++;
            }
        }
        var minCount = Math.PI * rule.TopRadius * rule.TopRadius;
        if (total < minCount)
        {
            return tops;
        }
        var seen = new bool[plane];
        var stack = new Stack<int>();
        for (var start = 0; start < plane; start++)
        {
            if (!top[start] || seen[start])
            {
                continue;
            }
            long count = 0, sumX = 0, sumY = 0;
            seen[start] = true;
            stack.Push(start);
            while (stack.Count > 0)
            {
                var p = stack.Pop();
                int py = p / Tile, px = p % Tile;
                count++;
                sumX += px;
                sumY += py;
                if (px > 0) { Visit(p - 1); }
                if (px < Tile - 1) { Visit(p + 1); }
                if (py > 0) { Visit(p - Tile); }
                if (py < Tile - 1) { Visit(p + Tile); }
            }
            if (count < minCount)
            {
                continue;
            }
            var r = Math.Sqrt(count / Math.PI);
            var reach = rule.ReachBase + rule.ReachPerRadius * r;
            var mx = (double)sumX / count;
            var my = (double)sumY / count;
            var reachSq = reach * reach;
            for (var y = 0; y < Tile; y++)
            {
                for (var x = 0; x < Tile; x++)
                {
                    var dx = x - mx;
                    var dy = y - my;
                    if (dx * dx + dy * dy <= reachSq)
                    {
                        leftOut[y * Tile + x] = true;
                    }
                }
            }
            tops.Add(new TeacherTop(mx, my, r));

            void Visit(int q)
            {
                if (top[q] && !seen[q])
                {
                    seen[q] = true;
                    stack.Push(q);
                }
            }
        }
        return tops;
    }
}
