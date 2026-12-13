using System;
using System.Collections.Generic;

namespace TianWen.Lib.Imaging.StarRemoval;

/// <summary>One big clipped top of a whole stretched master: its centre in frame pixels (0-based, the centroid of the
/// 4-connected region) and its equivalent radius.</summary>
public readonly record struct BigTop(double X, double Y, double Radius, double Reach);

/// <summary>Which plate a big clipped star's target is taken from.</summary>
public enum BigStarChoice
{
    /// <summary>Neither plate takes the star's core: its zone stays out of the loss, as without the option.</summary>
    None = 0,

    /// <summary>The export's own plate (the teacher's, or the classical one when the export has no other) takes the core.</summary>
    Teacher = 1,

    /// <summary>Only the classical plate takes the core: its pixels are put into the truth inside the inner disc.</summary>
    Classical = 2,
}

/// <summary>
/// The knobs of the right target for big clipped stars (#2738 point 2). The top rule is <see cref="TeacherMaskRule"/>'s:
/// the zone the teacher mask leaves out is the zone this gives a target.
/// </summary>
/// <param name="CoreShare">A plate takes a star's core when it leaves under this share of the master's light in the 0 to 8 px
/// ring. 0.05: on the 2026-02-20 Newtonian masters lambda Cen's teacher leaves 0.5 % and its classical plate 0.3 %, Antares'
/// classical plate 0.2 % and its teacher 33 %; a plate that takes a core leaves well under a tenth of it and one that does
/// not leaves a third, so any value between sits in a gap.</param>
/// <param name="HaloShare">The disc stops at the first ring past the core where the chosen plate leaves more than this share
/// of the master's light. 0.1: at lambda Cen both plates leave 3 to 5 % at 8 to 22 px and 18 to 24 % at 22 to 40 px, so the
/// disc ends where both start keeping halo, which is where a target from either would teach the keeping.</param>
/// <param name="SpikeSigma">Inside the disc a pixel of the chosen plate standing this many of its 1 px ring's MAD sigmas over
/// that ring's median is a kept spike (the classical plate keeps Newtonian spikes whole, the teacher keeps Antares' rays),
/// which no target should teach, so it is not counted. 4: the speckle teacher's own cut.</param>
/// <param name="TopLevel">Brightest channel of the stretched master at or over this makes a pixel part of a top.</param>
/// <param name="TopRadius">A top counts from this equivalent radius.</param>
/// <param name="ReachBase">The zone's reach is <c>ReachBase + ReachPerRadius * r</c>.</param>
/// <param name="ReachPerRadius">See <paramref name="ReachBase"/>.</param>
public readonly record struct BigStarRule(
    double CoreShare = 0.05, double HaloShare = 0.1, double SpikeSigma = 4.0,
    double TopLevel = 0.95, double TopRadius = 8.0, double ReachBase = 20.0, double ReachPerRadius = 6.0)
{
    /// <summary>The defaults. A struct's parameterless <c>new()</c> is all zeros, so ask for this.</summary>
    public static BigStarRule Default { get; } = new(0.05, 0.1, 4.0, 0.95, 8.0, 20.0, 6.0);
}

/// <summary>What was measured and chosen for one big clipped top.</summary>
/// <param name="EdgesPx">The rings' edges: 0, 8, then every 4 px out to the reach (the last ring ends at the reach or past it).</param>
/// <param name="TeacherShares">The export's plate's share of the master's light per ring (plate ring over master ring, each
/// less its own sky); 1 where the master has no light to compare.</param>
/// <param name="ClassicalShares">The classical plate's, or null when none was given.</param>
/// <param name="InnerRadiusPx">The disc's radius (0 when the choice is <see cref="BigStarChoice.None"/>).</param>
/// <param name="SpikePixels">The disc's pixels (frame x, y) left out as kept spikes.</param>
public sealed record BigStarFinding(
    BigTop Top, double[] EdgesPx, double[] TeacherShares, double[]? ClassicalShares,
    BigStarChoice Choice, double InnerRadiusPx, IReadOnlyList<(int X, int Y)> SpikePixels)
{
    /// <summary>The core ring's share, by plate.</summary>
    public double TeacherCoreShare => TeacherShares[0];

    /// <summary>The classical plate's core share, or NaN when none was given.</summary>
    public double ClassicalCoreShare => ClassicalShares is null ? double.NaN : ClassicalShares[0];
}

/// <summary>
/// A right target for a big clipped star (docs/plans/star-remover-training.md, "The teacher pairs' mask in our own code",
/// #2738). The teacher pairs leave each big clipped top's zone out of the loss because the plate builder's target is wrong
/// there. The review of 2026-12-13 (fork B) read what each plate leaves round 26 bright stars: lambda Cen's teacher and
/// classical plates both take the core, Antares' teacher keeps 33 % of it and the classical plate takes it. So a star whose
/// core a plate takes can have a target after all, out to where that plate starts keeping halo. This finds the tops, measures
/// each plate's share per ring (the review's <c>rings.py</c> measure), chooses, and says which pixels are kept spikes.
/// </summary>
public static class BigStarTarget
{
    /// <summary>The first ring's outer edge in pixels, and every later ring's width.</summary>
    public const double CoreRadiusPx = 8.0, RingWidthPx = 4.0;

    /// <summary>The sky of a frame about a star is the median of its pixels between these radii.</summary>
    public const double SkyInnerPx = 300.0, SkyOuterPx = 400.0;

    /// <summary>
    /// The big clipped tops of a whole stretched master by <see cref="TeacherPairMask.Stars"/>' rule: a pixel whose brightest
    /// channel is at <see cref="BigStarRule.TopLevel"/> or over (a pixel with any NaN channel never), 4-connected, kept from
    /// an equivalent radius of <see cref="BigStarRule.TopRadius"/>. In raster order of each top's first pixel.
    /// </summary>
    public static List<BigTop> FindTops(Image stretched, in BigStarRule rule)
    {
        var tops = new List<BigTop>();
        var w = stretched.Width;
        var h = stretched.Height;
        var channels = stretched.ChannelCount;
        var level = (float)rule.TopLevel;
        var top = new bool[w * h];
        long total = 0;
        // Any NaN channel makes the pixel's brightest NaN (as TeacherPairMask.Stars reads it), so it is no top.
        var nan = new bool[w * h];
        var best = new float[w * h];
        for (var c = 0; c < channels; c++)
        {
            var span = stretched.GetChannelSpan(c);
            for (var i = 0; i < span.Length; i++)
            {
                var v = span[i];
                if (float.IsNaN(v))
                {
                    nan[i] = true;
                }
                else if (v > best[i] || c == 0)
                {
                    best[i] = v;
                }
            }
        }
        for (var i = 0; i < top.Length; i++)
        {
            if (!nan[i] && best[i] >= level)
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
        var seen = new bool[w * h];
        var stack = new Stack<int>();
        for (var start = 0; start < top.Length; start++)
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
                int py = p / w, px = p % w;
                count++;
                sumX += px;
                sumY += py;
                if (px > 0) { Visit(p - 1); }
                if (px < w - 1) { Visit(p + 1); }
                if (py > 0) { Visit(p - w); }
                if (py < h - 1) { Visit(p + w); }
            }
            if (count < minCount)
            {
                continue;
            }
            var r = Math.Sqrt(count / Math.PI);
            tops.Add(new BigTop((double)sumX / count, (double)sumY / count, r, rule.ReachBase + (rule.ReachPerRadius * r)));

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

    /// <summary>The channels' mean of a frame, NaN where any channel is.</summary>
    public static float[] MeanPlane(Image img)
    {
        var channels = img.ChannelCount;
        var mean = new float[img.Width * img.Height];
        for (var c = 0; c < channels; c++)
        {
            var span = img.GetChannelSpan(c);
            for (var i = 0; i < mean.Length; i++)
            {
                mean[i] += span[i];
            }
        }
        var inv = 1f / channels;
        for (var i = 0; i < mean.Length; i++)
        {
            mean[i] *= inv;
        }
        return mean;
    }

    /// <summary>The rings' edges for a zone reaching <paramref name="reach"/> px: 0, 8, then every 4 px until one is at the reach or past it.</summary>
    public static double[] RingEdges(double reach)
    {
        var edges = new List<double> { 0.0, CoreRadiusPx };
        while (edges[^1] < reach)
        {
            edges.Add(edges[^1] + RingWidthPx);
        }
        return [.. edges];
    }

    /// <summary>
    /// Measures one top and chooses its target. <paramref name="master"/>, <paramref name="teacher"/> and
    /// <paramref name="classical"/> are the LINEAR unit frames' channel means (<see cref="MeanPlane"/>), the same shape,
    /// <paramref name="width"/> by <paramref name="height"/>; <paramref name="classical"/> null means no second plate (the
    /// choice is then the teacher or none).
    /// </summary>
    public static BigStarFinding Evaluate(in BigTop top, ReadOnlySpan<float> master, ReadOnlySpan<float> teacher,
        ReadOnlySpan<float> classical, bool hasClassical, int width, int height, in BigStarRule rule)
    {
        var edges = RingEdges(top.Reach);
        var masterRings = RingMedians(top, master, width, height, edges);
        var teacherShares = Shares(RingMedians(top, teacher, width, height, edges), masterRings);
        double[]? classicalShares = hasClassical ? Shares(RingMedians(top, classical, width, height, edges), masterRings) : null;

        var choice = BigStarChoice.None;
        double[]? chosen = null;
        if (teacherShares[0] < rule.CoreShare)
        {
            choice = BigStarChoice.Teacher;
            chosen = teacherShares;
        }
        else if (classicalShares is not null && classicalShares[0] < rule.CoreShare)
        {
            choice = BigStarChoice.Classical;
            chosen = classicalShares;
        }
        if (chosen is null)
        {
            return new BigStarFinding(top, edges, teacherShares, classicalShares, BigStarChoice.None, 0.0, []);
        }
        // The first ring past the core that keeps halo; the disc ends at its inner edge, never past the reach.
        var inner = Math.Min(edges[^1], top.Reach);
        for (var ring = 1; ring < chosen.Length; ring++)
        {
            if (chosen[ring] > rule.HaloShare)
            {
                inner = Math.Min(edges[ring], top.Reach);
                break;
            }
        }
        var plate = choice == BigStarChoice.Teacher ? teacher : classical;
        var spikes = KeptSpikes(top, plate, width, height, inner, rule.SpikeSigma);
        return new BigStarFinding(top, edges, teacherShares, classicalShares, choice, inner, spikes);
    }

    /// <summary>The window a top's measure reads: the frame inside <see cref="SkyOuterPx"/> of the star.</summary>
    private static (int X0, int Y0, int X1, int Y1) Window(in BigTop top, int width, int height)
    {
        var x0 = Math.Max(0, (int)Math.Floor(top.X - SkyOuterPx));
        var y0 = Math.Max(0, (int)Math.Floor(top.Y - SkyOuterPx));
        var x1 = Math.Min(width - 1, (int)Math.Ceiling(top.X + SkyOuterPx));
        var y1 = Math.Min(height - 1, (int)Math.Ceiling(top.Y + SkyOuterPx));
        return (x0, y0, x1, y1);
    }

    // Each ring's median less the frame's own sky (the median 300 to 400 px out), NaN where a ring holds no pixel.
    private static double[] RingMedians(in BigTop top, ReadOnlySpan<float> plane, int width, int height, double[] edges)
    {
        var rings = edges.Length - 1;
        var lists = new List<float>[rings];
        for (var i = 0; i < rings; i++)
        {
            lists[i] = [];
        }
        var sky = new List<float>();
        var (x0, y0, x1, y1) = Window(top, width, height);
        for (var y = y0; y <= y1; y++)
        {
            for (var x = x0; x <= x1; x++)
            {
                var v = plane[(y * width) + x];
                if (float.IsNaN(v))
                {
                    continue;
                }
                var d = Math.Sqrt(((x - top.X) * (x - top.X)) + ((y - top.Y) * (y - top.Y)));
                if (d >= SkyInnerPx && d < SkyOuterPx)
                {
                    sky.Add(v);
                }
                else if (d < edges[^1])
                {
                    // Rings are 0 to 8 then 4 px wide: index by edge.
                    var ring = d < CoreRadiusPx ? 0 : 1 + (int)((d - CoreRadiusPx) / RingWidthPx);
                    if (ring < rings)
                    {
                        lists[ring].Add(v);
                    }
                }
            }
        }
        var skyLevel = sky.Count > 0 ? Median(sky) : 0.0;
        var result = new double[rings];
        for (var i = 0; i < rings; i++)
        {
            result[i] = lists[i].Count > 0 ? Median(lists[i]) - skyLevel : double.NaN;
        }
        return result;
    }

    // Plate ring over master ring; 1 where the master's ring is no light (the plate cannot be said to have taken any).
    private static double[] Shares(double[] plate, double[] master)
    {
        var shares = new double[plate.Length];
        for (var i = 0; i < shares.Length; i++)
        {
            shares[i] = double.IsNaN(plate[i]) || double.IsNaN(master[i]) || !(master[i] > 0) ? 1.0 : plate[i] / master[i];
        }
        return shares;
    }

    // Inside the disc: a pixel standing over its own 1 px ring's median by more than sigmas of that ring's MAD sigma.
    private static List<(int X, int Y)> KeptSpikes(in BigTop top, ReadOnlySpan<float> plane, int width, int height, double inner, double sigmas)
    {
        var rings = new List<(int X, int Y, float V)>[(int)Math.Ceiling(inner) + 1];
        var r2 = inner * inner;
        var x0 = Math.Max(0, (int)Math.Floor(top.X - inner));
        var y0 = Math.Max(0, (int)Math.Floor(top.Y - inner));
        var x1 = Math.Min(width - 1, (int)Math.Ceiling(top.X + inner));
        var y1 = Math.Min(height - 1, (int)Math.Ceiling(top.Y + inner));
        for (var y = y0; y <= y1; y++)
        {
            for (var x = x0; x <= x1; x++)
            {
                var v = plane[(y * width) + x];
                double dx = x - top.X, dy = y - top.Y;
                var d2 = (dx * dx) + (dy * dy);
                if (float.IsNaN(v) || d2 >= r2)
                {
                    continue;
                }
                var ring = (int)Math.Sqrt(d2);
                (rings[ring] ??= []).Add((x, y, v));
            }
        }
        var spikes = new List<(int X, int Y)>();
        foreach (var ring in rings)
        {
            if (ring is null || ring.Count < 3)
            {
                continue;
            }
            var values = new List<float>(ring.Count);
            foreach (var p in ring)
            {
                values.Add(p.V);
            }
            var median = Median(values);
            var deviations = new List<float>(ring.Count);
            foreach (var p in ring)
            {
                deviations.Add((float)Math.Abs(p.V - median));
            }
            var sigma = 1.4826 * Median(deviations);
            if (!(sigma > 0))
            {
                continue;
            }
            foreach (var p in ring)
            {
                if (p.V - median > sigmas * sigma)
                {
                    spikes.Add((p.X, p.Y));
                }
            }
        }
        return spikes;
    }

    private static double Median(List<float> values)
    {
        values.Sort();
        var n = values.Count;
        return n % 2 == 1 ? values[n / 2] : 0.5 * ((double)values[(n / 2) - 1] + values[n / 2]);
    }
}
