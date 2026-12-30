using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Numerics;
using CommunityToolkit.HighPerformance;
using Shouldly;
using TianWen.Lib.Geometry;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Stacking;
using TianWen.Lib.Stat;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// The stacks of a mosaic's panels become one picture: as bright as the middle panel everywhere, without a line where a panel ends, and as sure of itself as its maps say. The panels are made of one
/// sky whose stars and nebula are known, each with a brightness of its own in every colour, a tilted sky, its own seeing and its own number of lights.
/// </summary>
public class MosaicJoinTests(ITestOutputHelper output)
{
    private const int Width = 1500, Height = 1000, Channels = 3;

    // Two rows of three, a quarter of each in common with the next.
    private static readonly PixelRect[] Grid = [new(0, 0, 600, 580), new(450, 0, 600, 580), new(900, 0, 600, 580), new(0, 420, 600, 580), new(450, 420, 600, 580), new(900, 420, 600, 580)];

    /// <summary>Every panel's stars come out as bright as the middle one's, colour by colour, though some panels came more than half as bright again as others.</summary>
    [Fact]
    public void APanelGetsTheBrightnessOfItsNeighboursFromTheStarsTheyShare()
    {
        var sky = new Sky(1);
        var panels = sky.Panels(Grid);

        var (_, fittings) = MosaicJoin.Join(panels, 1, Width, Height, Sky.StarRadius, TestContext.Current.CancellationToken);

        for (var p = 0; p < panels.Length; p++)
        {
            var off = Enumerable.Range(0, Channels).Select(c => (fittings[p][c].Scale * sky.Brightness[p][c] / sky.Brightness[1][c]) - 1).ToArray();
            output.WriteLine($"panel {p}: came {string.Join(", ", sky.Brightness[p].Select(static b => b.ToString("F3")))} times as bright; off after it {string.Join(", ", off.Select(static each => each.ToString("P2")))}");
            off.ShouldAllBe(static each => Math.Abs(each) < 0.01);
        }
        fittings[1].ShouldAllBe(static each => Math.Abs(each.Scale - 1) < 1e-6 && Math.Abs(each.Height) < 1e-6);
    }

    /// <summary>
    /// No line where a panel ends: with the stars and the nebula taken out, the sky of one small square is nowhere much higher than that of the next. Laid over each other as they come, or only made equally
    /// bright, the panels leave steps many times as high.
    /// </summary>
    [Fact]
    public void NoLineStaysWhereAPanelEnds()
    {
        var sky = new Sky(2) { Ghost = new Vector2(970, 250) };
        var panels = sky.Panels(Grid);

        var (mosaic, fittings) = MosaicJoin.Join(panels, 1, Width, Height, Sky.StarRadius, TestContext.Current.CancellationToken);

        for (var c = 0; c < Channels; c++)
        {
            var joined = sky.HighestStep(mosaic.Master, c, 1);
            var overlaid = sky.HighestStep(Overlay(panels, static (_, _) => 1f), c, 1);
            var scaled = sky.HighestStep(Overlay(panels, (p, channel) => (float)fittings[p][channel].Scale), c, 1);
            output.WriteLine($"channel {c}: the highest step is {joined:F4}; as they come {overlaid:F4}, only equally bright {scaled:F4}");
            joined.ShouldBeLessThan(0.003);
            scaled.ShouldBeGreaterThan(5 * joined);
        }
    }

    /// <summary>
    /// A flat that leaves the corners a little dark in every panel makes no bowl of the whole picture, though tilts that grow from panel to panel would fit them to each other just as well: the sky of the
    /// four corners and of the middle stand as they do with flats that fit.
    /// </summary>
    [Fact]
    public void DarkCornersOfEveryPanelMakeNoBowlOfThePicture()
    {
        for (var channel = 0; channel < Channels; channel++)
        {
            var (right, dark) = (Bowl(cornersDarker: 0f, channel), Bowl(cornersDarker: 0.03f, channel));

            output.WriteLine($"channel {channel}: the corners stand {right:P2} higher than the middle where every flat fits, and {dark:P2} where every flat leaves its corners 3 % darker");
            Math.Abs(dark - right).ShouldBeLessThan(0.003);
        }

        double Bowl(float cornersDarker, int channel)
        {
            var sky = new Sky(5) { EveryCornerDarker = cornersDarker };
            var (mosaic, _) = MosaicJoin.Join(sky.Panels(Grid), 1, Width, Height, Sky.StarRadius, TestContext.Current.CancellationToken);
            var levels = sky.Levels(mosaic.Master, channel, 1);
            var (bottom, last) = (levels.GetLength(0) - 1, levels.GetLength(1) - 1);
            return ((levels[0, 0] + levels[0, last] + levels[bottom, 0] + levels[bottom, last]) / 4) - levels[(bottom + 1) / 2, (last + 1) / 2];
        }
    }

    /// <summary>
    /// The one panel whose flat leaves its corners dark gets them raised by as much, and the join says so; then it stands off its neighbours no more than the others do.
    /// </summary>
    [Fact]
    public void ThePanelWhoseFlatLeavesItsCornersDarkGetsThemRaised()
    {
        var sky = new Sky(5) { CornersDarker = 0.05f };

        var (_, fittings) = MosaicJoin.Join(sky.Panels(Grid), 1, Width, Height, Sky.StarRadius, TestContext.Current.CancellationToken);

        for (var channel = 0; channel < Channels; channel++)
        {
            var raised = fittings.Select(each => each[channel].Corners).ToArray();
            var off = fittings.Select(each => each[channel].StillOff).ToArray();
            output.WriteLine($"channel {channel}: corners raised by {string.Join(" / ", raised.Select(static each => each.ToString("P2")))}; still off by {string.Join(" / ", off.Select(static each => each.ToString("P2")))}");
            (raised[^1] - raised[..^1].Average()).ShouldBe(0.05 * fittings[^1][channel].Scale, 0.01, "what its flat left missing, in the picture's units");
            off.ShouldAllBe(static each => each < 0.003);
        }
    }

    /// <summary>The picture is off by what its standard error says, with one panel and with several, and what several say together is surer than what each does.</summary>
    [Fact]
    public void WhatSeveralPanelsShowIsSurerAndSaysSo()
    {
        var sky = new Sky(3);
        var panels = sky.Panels(Grid);

        var (mosaic, _) = MosaicJoin.Join(panels, 1, Width, Height, Sky.StarRadius, TestContext.Current.CancellationToken);

        var error = mosaic.StandardError.ShouldNotBeNull();
        // Deep in the first panel, and where it meets the one beside it.
        foreach (var (name, where) in new[] { ("one panel", new PixelRect(150, 100, 250, 250)), ("two panels", new PixelRect(490, 60, 70, 300)) })
        {
            var off = sky.NoiseIn(mosaic.Master, 1, where, 1);
            var said = Middle(error.GetChannelArray(1), where);
            output.WriteLine($"{name}: off by {off:F5}, says {said:F5}");
            off.ShouldBe(said, 0.08 * said);
        }
        var alone = Enumerable.Range(0, 2).Select(p => Middle(panels[p].Stack.StandardError.ShouldNotBeNull().GetChannelArray(1), new PixelRect(490, 60, 70, 300).Offset(-panels[p].X, -panels[p].Y))
            * sky.Brightness[1][1] / sky.Brightness[p][1]).ToArray();
        Middle(error.GetChannelArray(1), new PixelRect(490, 60, 70, 300)).ShouldBeLessThan(0.98 * alone.Min());

        mosaic.FrameCount.ShouldBe(panels.Sum(static panel => panel.Stack.FrameCount));
        var (lights, a, b) = (mosaic.Coverage.ShouldNotBeNull().GetChannelArray(0), panels[0].Stack.Coverage.ShouldNotBeNull().GetChannelArray(0), panels[1].Stack.Coverage.ShouldNotBeNull().GetChannelArray(0));
        lights[200, 300].ShouldBe(a[200, 300]);
        lights[200, 520].ShouldBe(a[200, 520] + b[200, 520 - 450]);
        mosaic.Coverage.MaxValue.ShouldBe(lights.Cast<float>().Max());
    }

    /// <summary>A panel that touches no other keeps its brightness and gets the middle one's sky, and what no panel shows has no value.</summary>
    [Fact]
    public void APanelThatStandsAloneGetsTheSkyOfTheMiddleOne()
    {
        var sky = new Sky(4);
        var panels = sky.Panels([Grid[0], Grid[1], new(1100, 500, 400, 500)]);

        var (mosaic, fittings) = MosaicJoin.Join(panels, 1, Width, Height, Sky.StarRadius, TestContext.Current.CancellationToken);

        fittings[2].ShouldAllBe(static each => Math.Abs(each.Scale - 1) < 1e-6);
        for (var c = 0; c < Channels; c++)
        {
            var plane = mosaic.Master.GetChannelArray(c);
            Middle(plane, new PixelRect(1150, 550, 300, 400)).ShouldBe(Middle(plane, new PixelRect(500, 50, 500, 480)), 0.03);
            float.IsNaN(plane[900, 200]).ShouldBeTrue();
            float.IsNaN(plane[200, 1300]).ShouldBeTrue();
        }
        float.IsNaN(mosaic.StandardError.ShouldNotBeNull().GetChannelArray(0)[900, 200]).ShouldBeTrue();
        mosaic.Coverage.ShouldNotBeNull().GetChannelArray(0)[900, 200].ShouldBe(0f);
    }

    /// <summary>
    /// Where none of its lights reached, a stack that is not drizzled holds nought. That is no dark sky, neither where two panels meet nor in the picture: it comes out as from stacks that say there is
    /// nothing.
    /// </summary>
    [Fact]
    public void WhereNoLightReachedThereIsNoData()
    {
        var (said, nought) = (Joined(float.NaN), Joined(0f));

        for (var c = 0; c < Channels; c++)
        {
            nought.Master.GetChannelArray(c).AsSpan().SequenceEqual(said.Master.GetChannelArray(c).AsSpan()).ShouldBeTrue($"channel {c}");
            // Below the last row that any light of the lower panels reached.
            float.IsNaN(nought.Master.GetChannelArray(c)[Height - 10, 200]).ShouldBeTrue();
        }

        static IntegrationResult Joined(float empty)
            => MosaicJoin.Join(new Sky(6) { Rim = 50, Empty = empty }.Panels(Grid), 1, Width, Height, Sky.StarRadius, TestContext.Current.CancellationToken).Mosaic;
    }

    /// <summary>The number of lights that were at the camera's ceiling is that of all panels together, and a star that was in one of them does not say how bright the panel is.</summary>
    [Fact]
    public void StarsAtTheCeilingAreCountedAndNotAsked()
    {
        var sky = new Sky(5) { Clipped = true };
        var panels = sky.Panels(Grid);

        var (mosaic, fittings) = MosaicJoin.Join(panels, 1, Width, Height, Sky.StarRadius, TestContext.Current.CancellationToken);

        for (var p = 0; p < panels.Length; p++)
        {
            for (var c = 0; c < Channels; c++)
            {
                (fittings[p][c].Scale * sky.Brightness[p][c] / sky.Brightness[1][c]).ShouldBe(1.0, 0.01, $"panel {p}, channel {c}");
            }
        }
        var clips = mosaic.Saturation.ShouldNotBeNull().GetChannelArray(0);
        var (one, other) = (panels[0].Stack.Saturation.ShouldNotBeNull().GetChannelArray(0), panels[1].Stack.Saturation.ShouldNotBeNull().GetChannelArray(0));
        var seen = 0;
        for (var y = 0; y < 400; y++)
        {
            for (var x = 450; x < 600; x++)
            {
                clips[y, x].ShouldBe(one[y, x] + other[y, x - 450]);
                seen += clips[y, x] > 0f ? 1 : 0;
            }
        }
        seen.ShouldBeGreaterThan(50);
    }

    // The panels one over the other, the last on top, each channel times a factor.
    private static Image Overlay(MosaicJoin.Panel[] panels, Func<int, int, float> factor)
    {
        var planes = Image.CreateChannelData(Channels, Height, Width);
        for (var c = 0; c < Channels; c++)
        {
            planes[c].AsSpan2D().Fill(float.NaN);
            for (var p = 0; p < panels.Length; p++)
            {
                var plane = panels[p].Stack.Master.GetChannelArray(c);
                for (var y = 0; y < plane.GetLength(0); y++)
                {
                    for (var x = 0; x < plane.GetLength(1); x++)
                    {
                        if (float.IsFinite(plane[y, x]))
                        {
                            planes[c][y + panels[p].Y, x + panels[p].X] = plane[y, x] * factor(p, c);
                        }
                    }
                }
            }
        }
        return new Image(planes, BitDepth.Float32, 1f, 0f, 0f, new ImageMeta { SensorType = SensorType.Color });
    }

    private static double Middle(float[,] plane, PixelRect where)
    {
        var some = new List<float>();
        for (var y = where.Y; y < where.Bottom; y++)
        {
            for (var x = where.X; x < where.Right; x++)
            {
                if (float.IsFinite(plane[y, x]))
                {
                    some.Add(plane[y, x]);
                }
            }
        }
        return StatisticsHelper.MedianFast(some.ToArray());
    }

    /// <summary>A sky with stars and a nebula, and the panels that lights of it were stacked to.</summary>
    private sealed class Sky
    {
        /// <summary>Two and a half times the width of the widest panel's stars.</summary>
        public const float StarRadius = 9f;

        private const float Level = 0.5f, LightNoise = 0.02f;

        private readonly Random _random;
        private readonly (Vector2 At, float[] Light)[] _stars;
        private readonly float[][,] _nebula = Image.CreateChannelData(Channels, Height, Width);
        private readonly float[][,] _light = Image.CreateChannelData(Channels, Height, Width); // the stars as the middle of all panels' seeing draws them

        public Sky(int seed)
        {
            _random = new Random(seed);
            _stars = [.. Enumerable.Range(0, 1400).Select(_ => (new Vector2(_random.NextSingle() * Width, _random.NextSingle() * Height), Light: MathF.Pow(10f, 0.3f + (2.2f * MathF.Pow(_random.NextSingle(), 2f)))))
                .Select(star => (star.Item1, Enumerable.Range(0, Channels).Select(_ => star.Light * (0.8f + (0.4f * _random.NextSingle()))).ToArray()))];
            for (var i = 0; i < 14; i++)
            {
                var (at, wide, high) = (new Vector2(_random.NextSingle() * Width, _random.NextSingle() * Height), 60f + (140f * _random.NextSingle()), 0.02f + (0.08f * _random.NextSingle()));
                for (var c = 0; c < Channels; c++)
                {
                    var bright = high * (0.4f + _random.NextSingle());
                    for (var y = 0; y < Height; y++)
                    {
                        for (var x = 0; x < Width; x++)
                        {
                            _nebula[c][y, x] += bright * MathF.Exp(-Vector2.DistanceSquared(at, new Vector2(x, y)) / (2 * wide * wide));
                        }
                    }
                }
            }
            Draw(_light, new PixelRect(0, 0, Width, Height), 1.4f, static _ => 1f);
        }

        /// <summary>How bright each panel came, by channel.</summary>
        public List<float[]> Brightness { get; } = [];

        /// <summary>Where a reflection lies on the third panel, which meets the second one there; null for none.</summary>
        public Vector2? Ghost { get; init; }

        private bool OnTheGhost(int x, int y, float beside = 0f) => Ghost is { } at && Vector2.Distance(at, new Vector2(x, y)) < 50f + beside;

        /// <summary>Whether bright stars are at the camera's ceiling in some lights.</summary>
        public bool Clipped { get; init; }

        /// <summary>How wide a strip at the right and the lower edge of each panel's window none of its lights reaches, px.</summary>
        public int Rim { get; init; }

        /// <summary>What a stack holds where none of its lights reached.</summary>
        public float Empty { get; init; } = float.NaN;

        /// <summary>The share of the sky that the last panel's flat leaves missing in its corners.</summary>
        public float CornersDarker { get; init; }

        /// <summary>The same for every panel.</summary>
        public float EveryCornerDarker { get; init; }

        private float Shade(int number, float across, float down)
            => 1 - ((EveryCornerDarker + (number == Grid.Length - 1 ? CornersDarker : 0f)) * ((across * across) + (down * down)) / 2);

        /// <summary>How high the picture's own sky stands, by squares of 50 pixels: one is what a panel shows.</summary>
        public double[,] Levels(Image picture, int channel, int asIn)
        {
            const int Square = 50;
            var levels = new double[Height / Square, Width / Square];
            for (var row = 0; row < levels.GetLength(0); row++)
            {
                for (var column = 0; column < levels.GetLength(1); column++)
                {
                    var some = new List<float>();
                    for (var y = row * Square; y < (row + 1) * Square; y++)
                    {
                        for (var x = column * Square; x < (column + 1) * Square; x++)
                        {
                            if (Left(picture, channel, asIn, x, y) is var left && float.IsFinite(left))
                            {
                                some.Add(left);
                            }
                        }
                    }
                    levels[row, column] = some.Count < 300 ? double.NaN : StatisticsHelper.MedianFast(some.ToArray()) / Level;
                }
            }
            return levels;
        }

        public MosaicJoin.Panel[] Panels(PixelRect[] windows) => [.. windows.Select((window, p) => PanelOf(window, p))];

        private MosaicJoin.Panel PanelOf(PixelRect window, int number)
        {
            var bright = Enumerable.Range(0, Channels).Select(_ => 0.75f + (0.6f * _random.NextSingle())).ToArray();
            Brightness.Add(bright);
            var lights = 20 + _random.Next(40);
            var (master, error, counts, clips) = (Image.CreateChannelData(Channels, window.Height, window.Width), Image.CreateChannelData(Channels, window.Height, window.Width),
                new float[window.Height, window.Width], new float[window.Height, window.Width]);
            // Each light lies up to 20 pixels beside the others, and the window holds them all.
            for (var i = 0; i < lights; i++)
            {
                var (left, top) = (_random.Next(20), _random.Next(20));
                for (var y = top; y < Math.Min(window.Height - 20 + top, window.Height - Rim); y++)
                {
                    for (var x = left; x < Math.Min(window.Width - 20 + left, window.Width - Rim); x++)
                    {
                        counts[y, x]++;
                    }
                }
            }
            Draw(master, window, 1.25f + (0.3f * _random.NextSingle()), c => bright[c]);
            for (var c = 0; c < Channels; c++)
            {
                var (across, down) = (0.02f * (_random.NextSingle() - 0.5f), 0.02f * (_random.NextSingle() - 0.5f));
                for (var y = 0; y < window.Height; y++)
                {
                    for (var x = 0; x < window.Width; x++)
                    {
                        if (counts[y, x] == 0f)
                        {
                            (master[c][y, x], error[c][y, x]) = (Empty, Empty);
                            continue;
                        }
                        var noise = LightNoise / MathF.Sqrt(counts[y, x]);
                        master[c][y, x] += (bright[c] * _nebula[c][y + window.Y, x + window.X]) + (Level * Shade(number, (2f * x / window.Width) - 1, (2f * y / window.Height) - 1)) + (across * ((2f * x / window.Width) - 1)) + (down * ((2f * y / window.Height) - 1)) + (noise * Normal());
                        error[c][y, x] = noise * (0.9f + (0.2f * _random.NextSingle()));
                        if (number == 2 && OnTheGhost(x + window.X, y + window.Y))
                        {
                            master[c][y, x] += 0.05f;
                        }
                    }
                }
            }
            if (Clipped)
            {
                foreach (var (at, light) in _stars.Where(static star => star.Light[1] > 40f))
                {
                    for (var y = (int)at.Y - 2; y <= (int)at.Y + 2; y++)
                    {
                        for (var x = (int)at.X - 2; x <= (int)at.X + 2; x++)
                        {
                            if (window.Contains(x, y))
                            {
                                clips[y - window.Y, x - window.X] = lights / 2;
                                for (var c = 0; c < Channels; c++)
                                {
                                    // What a star at the ceiling has lost.
                                    master[c][y - window.Y, x - window.X] *= 0.7f + (0.1f * number / 3f);
                                }
                            }
                        }
                    }
                }
            }
            var meta = new ImageMeta { SensorType = SensorType.Color };
            var stack = new IntegrationResult(new Image(master, BitDepth.Float32, 1f, 0f, 0f, meta), null, lights, 0, 0)
            {
                StandardError = new Image(error, BitDepth.Float32, 1f, 0f, 0f, meta),
                Coverage = new Image([counts], BitDepth.Float32, lights, 0f, 0f, meta),
                Saturation = Clipped ? new Image([clips], BitDepth.Float32, lights, 0f, 0f, meta) : null,
            };
            var shown = _stars.Where(star => window.Contains((int)star.At.X, (int)star.At.Y)).OrderByDescending(static star => star.Light[1])
                .Select(star => star.At + new Vector2(0.2f * (_random.NextSingle() - 0.5f), 0.2f * (_random.NextSingle() - 0.5f)));
            return new MosaicJoin.Panel(stack, window.X, window.Y, [.. shown]);
        }

        private float Normal() => MathF.Sqrt(-2f * MathF.Log(1f - _random.NextSingle())) * MathF.Cos(2f * MathF.PI * _random.NextSingle());

        private void Draw(float[][,] planes, PixelRect window, float sigma, Func<int, float> bright)
        {
            foreach (var (at, light) in _stars)
            {
                for (var y = Math.Max(window.Y, (int)(at.Y - (6 * sigma))); y <= Math.Min(window.Bottom - 1, (int)(at.Y + (6 * sigma))); y++)
                {
                    for (var x = Math.Max(window.X, (int)(at.X - (6 * sigma))); x <= Math.Min(window.Right - 1, (int)(at.X + (6 * sigma))); x++)
                    {
                        var share = MathF.Exp(-Vector2.DistanceSquared(at, new Vector2(x, y)) / (2 * sigma * sigma)) / (2 * MathF.PI * sigma * sigma);
                        for (var c = 0; c < planes.Length; c++)
                        {
                            planes[c][y - window.Y, x - window.X] += bright(c) * light[c] * share;
                        }
                    }
                }
            }
        }

        // The picture's own sky and noise: what is left of it without the stars and the nebula, as bright as a panel shows them. NaN near a star, where the seeing says more than the sky, and on the
        // reflection, which is part of what the panel shows.
        private float Left(Image picture, int channel, int asIn, int x, int y)
            => _light[channel][y, x] > 0.002f || OnTheGhost(x, y, 20f) ? float.NaN : picture.GetChannelArray(channel)[y, x] - (Brightness[asIn][channel] * (_nebula[channel][y, x] + _light[channel][y, x]));

        /// <summary>How much higher the sky of one square of 20 pixels is than that of the next, at the most.</summary>
        public double HighestStep(Image picture, int channel, int asIn)
        {
            const int Square = 20;
            var levels = new double[Height / Square, Width / Square];
            for (var row = 0; row < levels.GetLength(0); row++)
            {
                for (var column = 0; column < levels.GetLength(1); column++)
                {
                    var some = new List<float>();
                    for (var y = row * Square; y < (row + 1) * Square; y++)
                    {
                        for (var x = column * Square; x < (column + 1) * Square; x++)
                        {
                            if (Left(picture, channel, asIn, x, y) is var left && float.IsFinite(left))
                            {
                                some.Add(left);
                            }
                        }
                    }
                    levels[row, column] = some.Count < 150 ? double.NaN : StatisticsHelper.MedianFast(some.ToArray());
                }
            }
            var highest = 0.0;
            for (var row = 0; row < levels.GetLength(0); row++)
            {
                for (var column = 0; column < levels.GetLength(1); column++)
                {
                    foreach (var (down, across) in ((int, int)[])[(0, 1), (1, 0)])
                    {
                        if (row + down < levels.GetLength(0) && column + across < levels.GetLength(1) && Math.Abs(levels[row, column] - levels[row + down, column + across]) is var step && step > highest)
                        {
                            highest = step;
                        }
                    }
                }
            }
            return highest;
        }

        /// <summary>How much a pixel is off, from how much it differs from its neighbour.</summary>
        public double NoiseIn(Image picture, int channel, PixelRect where, int asIn)
        {
            var some = new List<float>();
            for (var y = where.Y; y < where.Bottom; y++)
            {
                for (var x = where.X; x < where.Right - 1; x++)
                {
                    if (MathF.Abs(Left(picture, channel, asIn, x, y) - Left(picture, channel, asIn, x + 1, y)) is var apart && float.IsFinite(apart))
                    {
                        some.Add(apart);
                    }
                }
            }
            return StatisticsHelper.MedianFast(some.ToArray()) / 0.9539;
        }
    }
}
