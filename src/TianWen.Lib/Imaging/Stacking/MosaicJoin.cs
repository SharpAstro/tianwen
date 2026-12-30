using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Geometry;
using TianWen.Lib.Stat;

namespace TianWen.Lib.Imaging.Stacking;

/// <summary>
/// Puts the stacks of a mosaic's panels together (docs/plans/wcs-reprojection.md, "Brightness and seams"). They all lie on the pixels of the one canvas, so none is resampled. A panel gets the
/// brightness of its neighbours from the stars that both show, and their height from the sky that both show, and it fades out towards its edge.
/// </summary>
/// <remarks>
/// Each light of a stack is scaled by its own sky, so a panel comes in units of its own sky, colour by colour, and one full of nebula is darker than its neighbours for it. The stars say by how much,
/// for a star is as bright in one panel as in the next.
/// </remarks>
internal static class MosaicJoin
{
    /// <summary>A panel's own stack, and where it lies.</summary>
    /// <param name="Stack">Its master and maps, a window of the canvas.</param>
    /// <param name="X">The window's first column on the canvas.</param>
    /// <param name="Y">Its first row.</param>
    /// <param name="Stars">Where the canvas has stars that the panel shows, the brightest first.</param>
    public sealed record Panel(IntegrationResult Stack, int X, int Y, ImmutableArray<Vector2> Stars)
    {
        /// <summary>The panel's window on the canvas.</summary>
        public PixelRect Window => new(X, Y, Stack.Master.Width, Stack.Master.Height);
    }

    /// <summary>What is done to a channel of a panel: its values times <paramref name="Scale"/>, and a tilted bowl added.</summary>
    /// <param name="Scale">The factor.</param>
    /// <param name="Height">What is added in the middle of the panel's window.</param>
    /// <param name="Right">How much more of it the tilt makes at the window's right edge.</param>
    /// <param name="Down">How much more at the window's lower edge.</param>
    /// <param name="Bowl">How much more the bowl makes at the middle of every edge, and twice that in the corners: a flat that does not fit the lights leaves them darker, or brighter, all round.</param>
    public readonly record struct Fitting(double Scale, double Height, double Right, double Down, double Bowl)
    {
        /// <summary>By how much its corners are raised against its middle, on the whole, as a share of the picture's sky: what a flat that does not fit the lights left missing there. NaN where no sky is.</summary>
        public double Corners { get; init; } = double.NaN;

        /// <summary>
        /// How far its sky still stands off its neighbours' after that, as a share of the picture's: in nine of ten squares that it has in common with one of them it is less. NaN where it has no square
        /// in common with another.
        /// </summary>
        public double StillOff { get; init; } = double.NaN;

        /// <summary>What is added at a place, counted from the window's middle in halves of its sides.</summary>
        public double At(double across, double down) => Height + (Right * across) + (Down * down) + (Bowl * ((across * across) + (down * down)));
    }

    // Fewer stars than this do not say how bright one panel is beside another.
    private const int LeastStars = 5;

    // As many as this say it to a few thousandths.
    private const int MostStars = 1000;

    // The sky is held against the neighbour's in squares of this side, which are the canvas's own.
    private const int Block = 64;

    // Over so many pixels a panel fades out, or over a quarter of its smaller side.
    private const int Fade = 256;

    /// <summary>
    /// One picture of all <paramref name="panels"/>, in the units of the one with the number <paramref name="middle"/>.
    /// </summary>
    /// <param name="panels">The panels' stacks, all with the same channels. They are used up: where none of its lights reached, a stack's master is set to no data.</param>
    /// <param name="middle">The panel that keeps its brightness and its height.</param>
    /// <param name="width">The canvas's width.</param>
    /// <param name="height">Its height.</param>
    /// <param name="starRadius">How far a star's light is counted from its middle, px: two or three times as wide as stars are at half their height in the softest panel.</param>
    /// <param name="cancellationToken">Ends it.</param>
    /// <returns>The picture with its maps, and what was done to each channel of each panel.</returns>
    public static (IntegrationResult Mosaic, ImmutableArray<ImmutableArray<Fitting>> Fittings) Join(
        IReadOnlyList<Panel> panels, int middle, int width, int height, float starRadius, CancellationToken cancellationToken = default)
    {
        var channels = panels[middle].Stack.Master.ChannelCount;
        if (panels.FirstOrDefault(panel => panel.Stack.Master.ChannelCount != channels) is { } odd)
        {
            throw new ArgumentException($"a panel has {odd.Stack.Master.ChannelCount} channels and the middle one {channels}", nameof(panels));
        }
        foreach (var panel in panels)
        {
            MarkWhereNoLightReached(panel.Stack);
        }
        var meetings = new List<Meeting>();
        for (var one = 0; one < panels.Count; one++)
        {
            for (var other = one + 1; other < panels.Count; other++)
            {
                if (PixelRect.Intersect(panels[one].Window, panels[other].Window) is { IsEmpty: false } where)
                {
                    meetings.Add(new Meeting(one, other, where));
                }
            }
        }

        var fittings = Enumerable.Range(0, panels.Count).Select(_ => new Fitting[channels]).ToArray();
        for (var channel = 0; channel < channels; channel++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var scales = Scales(panels, middle, meetings, channel, starRadius);
            var fitted = Heights(panels, middle, meetings, channel, scales);
            for (var p = 0; p < panels.Count; p++)
            {
                fittings[p][channel] = fitted[p];
            }
        }
        var mosaic = Blend(panels, middle, width, height, fittings, cancellationToken);
        return (mosaic, [.. fittings.Select(static each => each.ToImmutableArray())]);
    }

    // A stack that is not drizzled holds nought where none of its lights reached. Taken for a sky, that tilts the panel, and its rim is laid over what its neighbours show there.
    private static void MarkWhereNoLightReached(IntegrationResult stack)
    {
        for (var channel = 0; channel < stack.Master.ChannelCount; channel++)
        {
            var plane = stack.Master.GetChannelArray(channel);
            var counts = stack.Coverage is { } coverage ? coverage.GetChannelArray(Math.Min(channel, coverage.ChannelCount - 1)) : null;
            ParallelFor.RunBands(plane.GetLength(0), (from, to) =>
            {
                for (var y = from; y < to; y++)
                {
                    for (var x = 0; x < plane.GetLength(1); x++)
                    {
                        // At a light's very edge a pixel can have one colour and not the others, and is counted as a part of a light.
                        if (counts is null ? plane[y, x] == 0f : counts[y, x] <= 0f || (counts[y, x] < 1f && plane[y, x] == 0f))
                        {
                            plane[y, x] = float.NaN;
                        }
                    }
                }
            });
        }
    }

    /// <summary>Two panels whose windows have a part of the canvas in common.</summary>
    private readonly record struct Meeting(int One, int Other, PixelRect Where);

    // The factor of each panel by which its stars are as bright as its neighbours' show them: the logarithms' least squares over all pairs of panels at once.
    private static double[] Scales(IReadOnlyList<Panel> panels, int middle, List<Meeting> meetings, int channel, float starRadius)
    {
        var ratios = new (double Log, double Weight)?[meetings.Count];
        ParallelFor.Run(meetings.Count, m => ratios[m] = Ratio(panels[meetings[m].One], panels[meetings[m].Other], meetings[m].Where, channel, starRadius));

        var (normal, right) = (new double[panels.Count, panels.Count], new double[panels.Count]);
        for (var p = 0; p < panels.Count; p++)
        {
            // A panel that no star ties to the others keeps its own scale.
            normal[p, p] = p == middle ? Fixed : Loose;
        }
        for (var m = 0; m < meetings.Count; m++)
        {
            if (ratios[m] is not { } ratio)
            {
                continue;
            }
            var (one, other, weight) = (meetings[m].One, meetings[m].Other, ratio.Weight);
            normal[one, one] += weight;
            normal[other, other] += weight;
            normal[one, other] -= weight;
            normal[other, one] -= weight;
            right[one] -= weight * ratio.Log;
            right[other] += weight * ratio.Log;
        }
        return Array.ConvertAll(PolynomialLeastSquares.SolveNormalEquations(normal, right) ?? new double[panels.Count], Math.Exp);
    }

    // What holds an unknown to its place, and what only keeps the equations solvable.
    private const double Fixed = 1e9, Loose = 1e-4;

    // How many times as bright a star is in one panel's units as in the other's, as a logarithm, and how surely.
    private static (double Log, double Weight)? Ratio(Panel one, Panel other, PixelRect where, int channel, float starRadius)
    {
        // Both panels show the same stars there, and one list of them will do.
        var (first, second) = (Within(one), Within(other));
        var ratios = new List<(double Log, double Variance)>();
        foreach (var star in first.Length >= second.Length ? first : second)
        {
            if (Flux(one, channel, star, starRadius) is { } a && Flux(other, channel, star, starRadius) is { } b)
            {
                ratios.Add((Math.Log(a.Net / b.Net), (a.Variance / (a.Net * a.Net)) + (b.Variance / (b.Net * b.Net))));
                if (ratios.Count == MostStars)
                {
                    break;
                }
            }
        }
        if (ratios.Count < LeastStars)
        {
            return null;
        }
        var (usual, spread) = StatisticsHelper.MedianAndMad(ratios.Select(static each => (float)each.Log).ToArray().AsSpan());
        // A star that varies, one that lies on another one's edge, a trail across it in one panel.
        var within = 3 * Math.Max(1.4826 * spread, 0.01);
        var kept = ratios.Where(each => Math.Abs(each.Log - usual) <= within).ToArray();
        if (kept.Length < LeastStars)
        {
            return null;
        }
        // A bright star is no surer than this: the two panels' stars are not equally wide, and no flat is quite right.
        const double Surest = 0.02 * 0.02;
        var weight = kept.Sum(static each => 1 / (each.Variance + Surest));
        var mean = kept.Sum(static each => each.Log / (each.Variance + Surest)) / weight;
        var scatter = kept.Sum(each => (each.Log - mean) * (each.Log - mean) / (each.Variance + Surest)) / (kept.Length - 1);
        return (mean, 1 / ((Math.Max(1, scatter) / weight) + 1e-6));

        Vector2[] Within(Panel panel)
            => [.. panel.Stars.Where(star => where.Contains((int)star.X, (int)star.Y))];
    }

    // A star's light within the radius over the sky round it, or null where the panel does not say: no data, a photosite at the camera's ceiling, too faint.
    private static (double Net, double Variance)? Flux(Panel panel, int channel, Vector2 star, float radius)
    {
        var plane = panel.Stack.Master.GetChannelArray(channel);
        var clipped = panel.Stack.Saturation?.GetChannelArray(0);
        var (x, y, outer) = (star.X - panel.X, star.Y - panel.Y, radius + 5f);
        var (left, top, last, bottom) = ((int)MathF.Ceiling(x - outer), (int)MathF.Ceiling(y - outer), (int)MathF.Floor(x + outer), (int)MathF.Floor(y + outer));
        if (left < 0 || top < 0 || last >= plane.GetLength(1) || bottom >= plane.GetLength(0))
        {
            return null;
        }
        var sky = new float[(last - left + 1) * (bottom - top + 1)];
        var (sum, inside, around) = (0.0, 0, 0);
        for (var row = top; row <= bottom; row++)
        {
            for (var column = left; column <= last; column++)
            {
                var from = ((column - x) * (column - x)) + ((row - y) * (row - y));
                var value = plane[row, column];
                if (from <= radius * radius)
                {
                    if (!float.IsFinite(value) || clipped is not null && clipped[row, column] > 0f)
                    {
                        return null;
                    }
                    (sum, inside) = (sum + value, inside + 1);
                }
                else if (from >= (radius + 2f) * (radius + 2f) && from <= outer * outer && float.IsFinite(value))
                {
                    sky[around++] = value;
                }
            }
        }
        if (around < 30)
        {
            return null;
        }
        var (level, spread) = StatisticsHelper.MedianAndMad(sky.AsSpan(0, around));
        var noise = 1.4826 * spread;
        var net = sum - (inside * (double)level);
        var variance = noise * noise * inside * (1 + (Math.PI / 2 * inside / around));
        return net > 5 * Math.Sqrt(variance) && net > 0 ? (net, variance) : null;
    }

    /// <summary>A square of the canvas that two panels show: where it lies in each, from the window's middle in halves of its sides, and how much higher the first one's sky is.</summary>
    private readonly record struct Step(int One, int Other, (double Across, double Down) InOne, (double Across, double Down) InOther, double Higher);

    // What to add to each panel for the sky that two of them show to come out equally high: least squares over all squares of the canvas at once, in which one that says something else than the others (a
    // trail, a reflection) counts little.
    private static Fitting[] Heights(IReadOnlyList<Panel> panels, int middle, List<Meeting> meetings, int channel, double[] scales)
    {
        const int Terms = 4;
        var steps = Steps(panels, meetings, channel, scales);
        Fitting[] fitted = [.. scales.Select(static scale => new Fitting(scale, 0, 0, 0, 0))];
        var weights = new double[steps.Count];
        weights.AsSpan().Fill(1);
        Span<(int At, double By)> terms = stackalloc (int, double)[2 * Terms];
        for (var round = 0; round < 5 && steps.Count > 0; round++)
        {
            var (normal, right) = (new double[Terms * panels.Count, Terms * panels.Count], new double[Terms * panels.Count]);
            for (var p = 0; p < panels.Count; p++)
            {
                normal[Terms * p, Terms * p] = p == middle ? Fixed : Loose;
                // As if half a square said that a panel is not tilted. Where two panels meet over a narrow strip the squares say little on how one tilts away from the other, and what they say wrongly
                // would grow from panel to panel; this keeps all of them as level as they can be.
                normal[(Terms * p) + 1, (Terms * p) + 1] = normal[(Terms * p) + 2, (Terms * p) + 2] = 0.5;
                // And a tenth of that for the bowl. Where every panel has corners a little dark, tilts that grow with the way from the middle of the mosaic fit the panels to each other just as well, and
                // make a bowl of the whole picture. No sky tilts them so, and a flat that does not quite fit is common, so the bowls have to be the cheaper answer.
                normal[(Terms * p) + 3, (Terms * p) + 3] = 0.05;
            }
            for (var s = 0; s < steps.Count; s++)
            {
                var (one, other, inOne, inOther, higher) = steps[s];
                (terms[0], terms[1], terms[2], terms[3]) = ((Terms * one, 1), ((Terms * one) + 1, inOne.Across), ((Terms * one) + 2, inOne.Down), ((Terms * one) + 3, Out(inOne)));
                (terms[4], terms[5], terms[6], terms[7]) = ((Terms * other, -1), ((Terms * other) + 1, -inOther.Across), ((Terms * other) + 2, -inOther.Down), ((Terms * other) + 3, -Out(inOther)));
                foreach (var (row, a) in terms)
                {
                    right[row] -= weights[s] * a * higher;
                    foreach (var (column, b) in terms)
                    {
                        normal[row, column] += weights[s] * a * b;
                    }
                }
            }
            if (PolynomialLeastSquares.SolveNormalEquations(normal, right) is not { } solved)
            {
                break;
            }
            for (var p = 0; p < panels.Count; p++)
            {
                fitted[p] = new Fitting(scales[p], solved[Terms * p], solved[(Terms * p) + 1], solved[(Terms * p) + 2], solved[(Terms * p) + 3]);
            }
            var left = steps.Select(Left).ToArray();
            var usual = Math.Max(3 * 1.4826 * StatisticsHelper.MedianFast(Array.ConvertAll(left, static each => (float)Math.Abs(each))), 1e-12);
            for (var s = 0; s < weights.Length; s++)
            {
                weights[s] = 1 / (1 + (left[s] * left[s] / (usual * usual)));
            }
        }
        LevelIslands(panels, middle, steps, channel, fitted);
        var sky = LevelOf(panels[middle], channel) is { } level ? scales[middle] * level : double.NaN;
        return [.. fitted.Select((each, p) => each with
        {
            Corners = 2 * each.Bowl / Math.Abs(sky),
            StillOff = steps.Where(step => step.One == p || step.Other == p).Select(step => (float)Math.Abs(Left(step))).ToArray() is { Length: > 0 } own
                ? StatisticsHelper.PercentileFast(own, 0.9) / Math.Abs(sky) : double.NaN,
        })];

        double Left(Step step) => step.Higher + fitted[step.One].At(step.InOne.Across, step.InOne.Down) - fitted[step.Other].At(step.InOther.Across, step.InOther.Down);

        static double Out((double Across, double Down) at) => (at.Across * at.Across) + (at.Down * at.Down);
    }

    private static List<Step> Steps(IReadOnlyList<Panel> panels, List<Meeting> meetings, int channel, double[] scales)
    {
        var squares = new List<(Meeting Meeting, PixelRect Square)>();
        foreach (var meeting in meetings)
        {
            for (var y = meeting.Where.Y / Block * Block; y < meeting.Where.Bottom; y += Block)
            {
                for (var x = meeting.Where.X / Block * Block; x < meeting.Where.Right; x += Block)
                {
                    squares.Add((meeting, PixelRect.Intersect(new PixelRect(x, y, Block, Block), meeting.Where)));
                }
            }
        }
        var steps = new Step?[squares.Count];
        ParallelFor.RunBands(squares.Count, (from, to) =>
        {
            var differences = new float[Block / 2 * (Block / 2)];
            for (var s = from; s < to; s++)
            {
                var ((one, other, _), square) = squares[s];
                var (a, b) = (panels[one], panels[other]);
                var (first, second) = (a.Stack.Master.GetChannelArray(channel), b.Stack.Master.GetChannelArray(channel));
                var count = 0;
                // Every second pixel of every second row: enough to know a square's middle to a thirtieth of a pixel's noise.
                for (var y = square.Y; y < square.Bottom; y += 2)
                {
                    for (var x = square.X; x < square.Right; x += 2)
                    {
                        var difference = (float)((scales[one] * first[y - a.Y, x - a.X]) - (scales[other] * second[y - b.Y, x - b.X]));
                        if (float.IsFinite(difference))
                        {
                            differences[count++] = difference;
                        }
                    }
                }
                if (count >= differences.Length / 2)
                {
                    steps[s] = new Step(one, other, In(a.Window, square), In(b.Window, square), StatisticsHelper.MedianFast(differences.AsSpan(0, count)));
                }
            }
        });
        return [.. steps.OfType<Step>()];

        static (double Across, double Down) In(PixelRect window, PixelRect square)
            => (((square.X + (square.Width / 2.0) - window.X) / (window.Width / 2.0)) - 1, ((square.Y + (square.Height / 2.0) - window.Y) / (window.Height / 2.0)) - 1);
    }

    // Panels that show no sky in common with the middle one, or with one that does, get its sky's height.
    private static void LevelIslands(IReadOnlyList<Panel> panels, int middle, List<Step> steps, int channel, Fitting[] fitted)
    {
        var land = Enumerable.Range(0, panels.Count).ToArray();
        foreach (var step in steps)
        {
            var (from, to) = (Of(step.One), Of(step.Other));
            land[from] = to;
        }
        var wanted = Level(middle);
        foreach (var island in Enumerable.Range(0, panels.Count).GroupBy(Of).Where(island => island.Key != Of(middle)))
        {
            var higher = wanted - island.Average(Level);
            foreach (var p in island)
            {
                fitted[p] = fitted[p] with { Height = fitted[p].Height + higher };
            }
        }

        int Of(int panel)
        {
            while (land[panel] != panel)
            {
                panel = land[panel];
            }
            return panel;
        }

        double Level(int panel) => (fitted[panel].Scale * (LevelOf(panels[panel], channel) ?? 0)) + fitted[panel].Height;
    }

    // The middle one of some of a panel's pixels; null where it has none.
    private static double? LevelOf(Panel panel, int channel)
    {
        var plane = panel.Stack.Master.GetChannelArray(channel);
        var some = new List<float>();
        for (var y = 0; y < plane.GetLength(0); y += 7)
        {
            for (var x = 0; x < plane.GetLength(1); x += 7)
            {
                if (float.IsFinite(plane[y, x]))
                {
                    some.Add(plane[y, x]);
                }
            }
        }
        return some.Count == 0 ? null : StatisticsHelper.MedianFast(CollectionsMarshal.AsSpan(some));
    }

    // One picture: at each pixel the panels' values by how sure each of them is there, which is as many lights as it has there, by what one of them says, and by how far from its edge it is.
    private static IntegrationResult Blend(IReadOnlyList<Panel> panels, int middle, int width, int height, Fitting[][] fittings, CancellationToken cancellationToken)
    {
        var first = panels[middle].Stack;
        var channels = first.Master.ChannelCount;
        var measured = panels.All(static panel => panel.Stack.StandardError is not null);
        var counted = panels.All(static panel => panel.Stack.Coverage is not null);
        // As a drizzle counts, colour by colour, where all of them were drizzled; else how many lights reached a pixel, on the whole.
        var countChannels = counted ? panels.Min(static panel => panel.Stack.Coverage?.ChannelCount ?? 1) : 0;
        var clipped = panels.Any(static panel => panel.Stack.Saturation is not null);
        var rejected = panels.Any(static panel => panel.Stack.RejectionMap is not null);
        var laid = panels.Select((panel, p) => new Laid(panel, fittings[p], measured, countChannels)).ToArray();

        var master = Image.CreateChannelData(channels, height, width);
        var error = measured ? Image.CreateChannelData(channels, height, width) : [];
        var counts = counted ? Image.CreateChannelData(countChannels, height, width) : [];
        var clips = clipped ? new float[height, width] : null;
        var rejections = rejected ? new float[height, width] : null;
        Parallel.For(0, height, new ParallelOptions { CancellationToken = cancellationToken }, () => new Rows(channels, width), (y, _, rows) =>
        {
            rows.Clear();
            foreach (var panel in laid)
            {
                if (y >= panel.Window.Y && y < panel.Window.Bottom)
                {
                    panel.AddTo(rows, y);
                    panel.AddMaps(y, counts, clips, rejections);
                }
            }
            for (var c = 0; c < channels; c++)
            {
                var row = rows.Of[c];
                for (var x = 0; x < width; x++)
                {
                    var weight = row.Weight[x];
                    master[c][y, x] = weight > 0 ? (float)(row.Sum[x] / weight) : float.NaN;
                    if (measured)
                    {
                        error[c][y, x] = weight > 0 ? (float)(Math.Sqrt(row.Error[x]) / weight) : float.NaN;
                    }
                }
            }
            return rows;
        }, static _ => { });

        if (rejections is not null)
        {
            ShareOf(rejections, laid, cancellationToken);
        }
        var meta = first.Master.ImageMeta;
        var image = IntegratedMaster.Labelled(new Image(master, BitDepth.Float32, first.Master.MaxValue, first.Master.MinValue, first.Master.Pedestal, meta), normalised: false);
        var lights = panels.Sum(static panel => panel.Stack.FrameCount);
        return new IntegrationResult(
            Master: image,
            RejectionMap: rejections is null ? null : new Image([rejections], BitDepth.Float32, 1f, 0f, 0f, meta),
            FrameCount: lights,
            TotalRejections: panels.Sum(static panel => panel.Stack.TotalRejections),
            MeanRejectionRate: panels.Sum(static panel => panel.Stack.MeanRejectionRate * panel.Stack.FrameCount) / Math.Max(lights, 1))
        {
            Coverage = !counted ? null : countChannels > 1 ? CoveragePlane.FromDrizzleWeights(counts, meta) : new Image(counts, BitDepth.Float32, Peak(counts), 0f, 0f, meta),
            StandardError = measured ? StandardErrorPlane.FromPlanes(error, meta) : null,
            Saturation = clips is null ? null : new Image([clips], BitDepth.Float32, Peak([clips]), 0f, 0f, new ImageMeta { SensorType = SensorType.Monochrome }),
            DrizzleRejectedDeposits = panels.Sum(static panel => panel.Stack.DrizzleRejectedDeposits),
            DrizzleTotalDeposits = panels.Sum(static panel => panel.Stack.DrizzleTotalDeposits),
        };

        static float Peak(float[][,] planes)
        {
            var (_, peak) = Image.ObservedRange(planes);
            return peak > 0f ? peak : 1f;
        }
    }

    // The rejections of the panels that reach a pixel are added up by their lights; this makes a share of all the lights there of it.
    private static void ShareOf(float[,] rejections, Laid[] laid, CancellationToken cancellationToken)
        => Parallel.For(0, rejections.GetLength(0), new ParallelOptions { CancellationToken = cancellationToken }, y =>
        {
            var lights = new float[rejections.GetLength(1)];
            foreach (var panel in laid)
            {
                if (y >= panel.Window.Y && y < panel.Window.Bottom)
                {
                    panel.AddLights(y, lights);
                }
            }
            for (var x = 0; x < lights.Length; x++)
            {
                rejections[y, x] = lights[x] > 0f ? rejections[y, x] / lights[x] : 0f;
            }
        });

    /// <summary>A row of the canvas under way, channel by channel: what is added up, by how much it counts, and the squares of its errors.</summary>
    private sealed class Rows(int channels, int width)
    {
        public (double[] Sum, double[] Weight, double[] Error)[] Of { get; } = [.. Enumerable.Range(0, channels).Select(_ => (new double[width], new double[width], new double[width]))];

        /// <summary>How much a panel counts for where it lies, along the row.</summary>
        public float[] Fades { get; } = new float[width];

        public void Clear()
        {
            foreach (var (sum, weight, error) in Of)
            {
                sum.AsSpan().Clear();
                weight.AsSpan().Clear();
                error.AsSpan().Clear();
            }
        }
    }

    /// <summary>A panel as it is laid down: its planes, how it is fitted, and how it fades.</summary>
    private sealed class Laid
    {
        // The way to the panel's edge is read off squares of this side.
        private const int Cell = 8;

        private readonly Fitting[] _fittings;
        private readonly float[][,] _master;
        private readonly float[][,]? _error;
        private readonly float[][,]? _counts;
        private readonly float[,]? _clips;
        private readonly float[,]? _rejections;
        private readonly double[] _sure; // by channel: how sure the panel is for each light it has
        private readonly float[,] _depth; // of each cell, in fades
        private readonly int _countChannels;

        public Laid(Panel panel, Fitting[] fittings, bool measured, int countChannels)
        {
            (Window, _fittings, _countChannels) = (panel.Window, fittings, countChannels);
            _master = Planes(panel.Stack.Master);
            _error = measured && panel.Stack.StandardError is { } error ? Planes(error) : null;
            _counts = countChannels > 0 && panel.Stack.Coverage is { } coverage ? Planes(coverage) : null;
            _clips = panel.Stack.Saturation?.GetChannelArray(0);
            _rejections = panel.Stack.RejectionMap?.GetChannelArray(0);
            _sure = [.. Enumerable.Range(0, _master.Length).Select(Sure)];
            _depth = DepthOf(_master[0]);

            static float[][,] Planes(Image image) => [.. Enumerable.Range(0, image.ChannelCount).Select(image.GetChannelArray)];
        }

        public PixelRect Window { get; }

        /// <summary>Adds the panel's part of row <paramref name="y"/> of the canvas.</summary>
        public void AddTo(Rows rows, int y)
        {
            FadeAlong(y, rows.Fades);
            for (var c = 0; c < _master.Length; c++)
            {
                Add(c, y, rows.Fades, rows.Of[c]);
            }
        }

        // From the first column of the panel's window on.
        private void FadeAlong(int y, float[] into)
        {
            var (rows, columns) = (_depth.GetLength(0), _depth.GetLength(1));
            var down = Math.Clamp(((y - Window.Y + 0.5f) / Cell) - 0.5f, 0f, rows - 1);
            var row = Math.Min((int)down, Math.Max(rows - 2, 0));
            var (next, past) = (Math.Min(row + 1, rows - 1), down - row);
            for (var x = 0; x < Window.Width; x++)
            {
                var across = Math.Clamp(((x + 0.5f) / Cell) - 0.5f, 0f, columns - 1);
                var column = Math.Min((int)across, Math.Max(columns - 2, 0));
                var (after, beyond) = (Math.Min(column + 1, columns - 1), across - column);
                var above = _depth[row, column] + ((_depth[row, after] - _depth[row, column]) * beyond);
                var below = _depth[next, column] + ((_depth[next, after] - _depth[next, column]) * beyond);
                var depth = Math.Min(above + ((below - above) * past), 1f);
                // Never nothing at all: where no other panel is, the very edge is all there is.
                into[x] = Math.Max(depth * depth * (3f - (2f * depth)), 1e-4f);
            }
        }

        private void Add(int channel, int y, float[] fades, (double[] Sum, double[] Weight, double[] Error) row)
        {
            var (plane, error, counts) = (_master[channel], _error?[channel], _counts?[Math.Min(channel, _counts.Length - 1)]);
            var (fitting, sure, inside) = (_fittings[channel], _sure[channel], y - Window.Y);
            var (halfWidth, down) = (Window.Width / 2.0, ((inside + 0.5) / (Window.Height / 2.0)) - 1);
            for (var x = 0; x < Window.Width; x++)
            {
                var value = plane[inside, x];
                if (!float.IsFinite(value))
                {
                    continue;
                }
                var weight = fades[x] * sure * (counts is null ? 1.0 : Math.Max(counts[inside, x], 1e-3f));
                var at = Window.X + x;
                row.Weight[at] += weight;
                row.Sum[at] += weight * ((fitting.Scale * value) + fitting.At(((x + 0.5) / halfWidth) - 1, down));
                if (error is not null)
                {
                    // Where the panel does not know its own error, neither does the picture.
                    var own = weight * fitting.Scale * error[inside, x];
                    row.Error[at] += own * own;
                }
            }
        }

        /// <summary>Adds what the panel counts in its row to the canvas's maps.</summary>
        public void AddMaps(int y, float[][,] counts, float[,]? clips, float[,]? rejections)
        {
            var inside = y - Window.Y;
            for (var x = 0; x < Window.Width; x++)
            {
                var at = Window.X + x;
                for (var c = 0; c < counts.Length; c++)
                {
                    counts[c][y, at] += Lights(c, inside, x);
                }
                if (clips is not null && _clips is not null)
                {
                    clips[y, at] += _clips[inside, x];
                }
                if (rejections is not null && _rejections is not null && float.IsFinite(_rejections[inside, x]))
                {
                    rejections[y, at] += _rejections[inside, x] * Math.Max(Lights(0, inside, x), 1e-3f);
                }
            }
        }

        /// <summary>Adds how many lights the panel has at each pixel of its row.</summary>
        public void AddLights(int y, float[] into)
        {
            for (var x = 0; x < Window.Width; x++)
            {
                into[Window.X + x] += Math.Max(Lights(0, y - Window.Y, x), 1e-3f);
            }
        }

        // As many as reached a pixel: in one colour, or on the whole where not every panel tells the colours apart.
        private float Lights(int channel, int y, int x)
        {
            if (_counts is null)
            {
                return 0f;
            }
            if (_countChannels > 1 || _counts.Length == 1)
            {
                return Finite(_counts[Math.Min(channel, _counts.Length - 1)][y, x]);
            }
            var sum = 0f;
            foreach (var plane in _counts)
            {
                sum += Finite(plane[y, x]);
            }
            return sum / _counts.Length;

            static float Finite(float value) => float.IsFinite(value) ? value : 0f;
        }

        // One over the square of a light's noise, in the mosaic's units: from the panel's own standard error, or where not every panel has one, from how much neighbouring pixels differ.
        private double Sure(int channel)
        {
            var (plane, error, counts) = (_master[channel], _error?[channel], _counts?[Math.Min(channel, _counts.Length - 1)]);
            var some = new List<float>();
            for (var y = 0; y < plane.GetLength(0); y += 5)
            {
                for (var x = 0; x < plane.GetLength(1) - 1; x += 5)
                {
                    var noise = error is not null ? error[y, x] : MathF.Abs(plane[y, x] - plane[y, x + 1]) / 0.9539f;
                    if (float.IsFinite(noise) && noise > 0f)
                    {
                        some.Add(noise * MathF.Sqrt(counts is null ? 1f : Math.Max(counts[y, x], 1e-3f)));
                    }
                }
            }
            var one = some.Count == 0 ? 1.0 : _fittings[channel].Scale * StatisticsHelper.MedianFast(CollectionsMarshal.AsSpan(some));
            return 1 / (one * one);
        }

        // How far each cell lies from the nearest place without data, outside the window or in it, in fades and up to one: along the rows, the columns and the diagonals.
        private static float[,] DepthOf(float[,] plane)
        {
            var (height, width) = (plane.GetLength(0), plane.GetLength(1));
            var (rows, columns) = ((height + Cell - 1) / Cell, (width + Cell - 1) / Cell);
            var step = Cell / Math.Min(Fade, Math.Max(Math.Min(width, height) / 4f, Cell));
            // A ring of nothing round the cells spares every edge its own case.
            var depth = new float[rows + 2, columns + 2];
            for (var row = 0; row < rows; row++)
            {
                for (var column = 0; column < columns; column++)
                {
                    var (bottom, right) = (Math.Min((row + 1) * Cell, height), Math.Min((column + 1) * Cell, width));
                    var (some, all) = (0, 0);
                    for (var y = row * Cell; y < bottom; y++)
                    {
                        for (var x = column * Cell; x < right; x++, all++)
                        {
                            some += float.IsFinite(plane[y, x]) ? 1 : 0;
                        }
                    }
                    // A photosite here and there that no light has is no edge.
                    depth[row + 1, column + 1] = 2 * some >= all ? 1f : 0f;
                }
            }
            var diagonal = step * MathF.Sqrt(2f);
            for (var row = 1; row <= rows; row++)
            {
                for (var column = 1; column <= columns; column++)
                {
                    depth[row, column] = Least(depth[row, column], depth[row, column - 1] + step, depth[row - 1, column] + step, depth[row - 1, column - 1] + diagonal, depth[row - 1, column + 1] + diagonal);
                }
            }
            for (var row = rows; row >= 1; row--)
            {
                for (var column = columns; column >= 1; column--)
                {
                    depth[row, column] = Least(depth[row, column], depth[row, column + 1] + step, depth[row + 1, column] + step, depth[row + 1, column + 1] + diagonal, depth[row + 1, column - 1] + diagonal);
                }
            }
            var cells = new float[rows, columns];
            for (var row = 0; row < rows; row++)
            {
                for (var column = 0; column < columns; column++)
                {
                    cells[row, column] = depth[row + 1, column + 1];
                }
            }
            return cells;

            static float Least(float a, float b, float c, float d, float e) => Math.Min(a, Math.Min(Math.Min(b, c), Math.Min(d, e)));
        }
    }
}
