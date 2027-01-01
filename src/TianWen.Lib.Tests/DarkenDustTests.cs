using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Shouldly;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Workbench;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>Dust lanes made darker (#527), on drawn skies whose dust is known: what is dark between two bright things gets darker, and the sky beside one does not.</summary>
public sealed class DarkenDustTests : IDisposable
{
    private const int Size = 600;
    private const float Sky = 0.12f;

    private readonly TempFolders _folders = new();

    public void Dispose() => _folders.Dispose();

    /// <summary>A stretched picture of <paramref name="light"/> with the grain of a real one, in three colours of which red is the strongest.</summary>
    private static Image Draw(Func<int, int, float> light, float grain = 0.02f, int channels = 3, int width = Size, int height = Size)
    {
        var random = new Random(5);
        var planes = new float[channels][,];
        float[] tint = channels == 1 ? [1f] : [1.3f, 0.9f, 0.8f];
        var (min, max) = (float.PositiveInfinity, float.NegativeInfinity);
        for (var c = 0; c < channels; c++)
        {
            planes[c] = new float[height, width];
            for (var y = 0; y < height; y++)
            {
                for (var x = 0; x < width; x++)
                {
                    var drawn = light(x, y);
                    var value = drawn == 0f ? 0f : MathF.Max((drawn * tint[c]) + (grain * Gaussian(random)), 1e-4f);
                    planes[c][y, x] = value;
                    (min, max) = float.IsNaN(value) ? (min, max) : (MathF.Min(min, value), MathF.Max(max, value));
                }
            }
        }

        return new Image(planes, BitDepth.Float32, max, min, 0f, default);
    }

    private static float Gaussian(Random random) => (float)(Math.Sqrt(-2 * Math.Log(1 - random.NextDouble())) * Math.Cos(2 * Math.PI * random.NextDouble()));

    // The light of stars strewn over the picture, few bright ones and many faint ones.
    private static float[,] StarField(int count)
    {
        var random = new Random(4);
        var light = new float[Size, Size];
        for (var star = 0; star < count; star++)
        {
            var (x0, y0, height) = (random.NextSingle() * Size, random.NextSingle() * Size, MathF.Min(0.8f, 0.05f * MathF.Pow(random.NextSingle() + 1e-4f, -0.7f)));
            for (var y = Math.Max(0, (int)y0 - 7); y < Math.Min(Size, (int)y0 + 8); y++)
            {
                for (var x = Math.Max(0, (int)x0 - 7); x < Math.Min(Size, (int)x0 + 8); x++)
                {
                    light[y, x] += height * MathF.Exp(-(((x - x0) * (x - x0)) + ((y - y0) * (y - y0))) / (2 * 1.7f * 1.7f));
                }
            }
        }

        return light;
    }

    private static float FromMiddle(int x, int y) => MathF.Sqrt(((x - 300f) * (x - 300)) + ((y - 300f) * (y - 300)));

    private static float Nebula(int x, int y) => Sky + (0.5f * MathF.Exp(-FromMiddle(x, y) * FromMiddle(x, y) / (160f * 160)));

    // How far a pixel lies from the middle of a lane that runs slanting through the picture.
    private static float FromLane(int x, int y) => MathF.Abs(y - 210 - (x * 0.3f)) / 1.044f;

    /// <summary>What the pixels for which <paramref name="where"/> holds kept of their light: the least, the middle one and the most.</summary>
    private static (float Least, float Middle, float Most) Kept(Image was, Image became, Func<int, int, bool> where)
    {
        var kept = new List<float>();
        for (var y = 0; y < was.Height; y++)
        {
            for (var x = 0; x < was.Width; x++)
            {
                if (where(x, y))
                {
                    kept.Add(became[0, y, x] / was[0, y, x]);
                }
            }
        }

        kept.Sort();
        kept.Count.ShouldBeGreaterThan(50, "a place to look at");
        return (kept[0], kept[kept.Count / 2], kept[^1]);
    }

    /// <summary>A lane at 70 % of the nebula behind it comes down to about half of it, and the nebula beside it keeps its light: that is what a strength of 1 says, for every lane up to a quarter of the widest
    /// asked for.</summary>
    [Theory]
    [InlineData(8, 0.61f, 0.74f)]
    [InlineData(20, 0.55f, 0.68f)]
    [InlineData(50, 0.61f, 0.76f)]
    public void ALaneGetsAboutTwiceAsDeep(int wide, float least, float most)
    {
        var picture = Draw((x, y) => Nebula(x, y) * (FromLane(x, y) < wide / 2f ? 0.7f : 1f));

        var darker = picture.DarkenDust(1f, widest: 300, out var done);

        Kept(picture, darker, (x, y) => FromLane(x, y) < wide / 4f && FromMiddle(x, y) < 130).Middle.ShouldBeInRange(least, most);
        Kept(picture, darker, (x, y) => FromLane(x, y) > (wide / 2f) + 12 && FromLane(x, y) < (wide / 2f) + 40 && FromMiddle(x, y) < 130).Least.ShouldBeGreaterThan(0.96f, "the nebula beside the lane");
        done.Share.ShouldBeInRange(0.005f, 0.35f);
        done.Least.ShouldBeLessThan(0.8f);
    }

    /// <summary>The sky beside something bright has light on one side only. A filter that compares with a blurred copy draws a black rim there.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheSkyBesideSomethingBrightStaysAsItIs(bool hasASharpEdge)
    {
        var picture = Draw((x, y) => hasASharpEdge ? (FromMiddle(x, y) < 130 ? 0.7f : Sky) : Nebula(x, y));

        var darker = picture.DarkenDust(1f, widest: 300, out _);

        var (least, middle, _) = Kept(picture, darker, static (_, _) => true);
        least.ShouldBeGreaterThan(0.93f);
        middle.ShouldBeGreaterThan(0.995f);
    }

    /// <summary>What lies beyond the picture is not known. Sky along its edge beside a nebula is not taken for a lane, and a lane that runs out of the picture is one up to the edge.</summary>
    [Fact]
    public void AtTheEdgeALaneStaysALaneAndSkyStaysSky()
    {
        var strip = Draw(static (x, _) => x < 60 ? Sky : 0.6f);
        Kept(strip, strip.DarkenDust(1f, widest: 300, out _), static (x, _) => x < 50).Middle.ShouldBeGreaterThan(0.96f, "sky along the edge");

        var lane = Draw(static (x, y) => x > 450 ? Sky : MathF.Abs(y - 250) < 12 ? 0.35f : 0.5f);
        Kept(lane, lane.DarkenDust(1f, widest: 300, out _), static (x, y) => x < 8 && MathF.Abs(y - 250) < 6).Middle.ShouldBeLessThan(0.85f, "the lane where it leaves the picture");
    }

    /// <summary>A sky with grain, and with mottles wider than a pixel, has no dust in it. What is darker by chance is not made darker still.</summary>
    [Theory]
    [InlineData(0f)]
    [InlineData(0.008f)]
    public void ASkyOfGrainAndMottlesStaysAsItIs(float mottles)
    {
        var random = new Random(9);
        var patches = Enumerable.Range(0, 1000).Select(_ => mottles * Gaussian(random)).ToArray();
        var picture = Draw((x, y) => Sky + patches[(x / 24) + (y / 24 * 25)]);

        var (least, middle, _) = Kept(picture, picture.DarkenDust(1f, widest: null, out var done), static (_, _) => true);

        middle.ShouldBeGreaterThan(0.995f);
        least.ShouldBeGreaterThan(0.9f);
        done.Share.ShouldBeLessThan(0.01f);
    }

    /// <summary>A stretch may clip the sky to black, all of it or all but some grain. Nothing lies round such a place that is brighter than it, and the step does not say it made it darker.</summary>
    [Theory]
    [InlineData(-0.1f)]
    [InlineData(-0.02f)]
    public void ASkyThatWasClippedToBlackIsNoDust(float sky)
    {
        var picture = Draw((x, _) => x < 350 ? sky : 0.5f);

        Kept(picture, picture.DarkenDust(1f, widest: 160, out var done), static (_, _) => true).Least.ShouldBeGreaterThan(0.95f);

        done.Share.ShouldBeLessThan(0.001f);
        done.Least.ShouldBeGreaterThan(0.9f);
    }

    /// <summary>Between many stars lies sky with light on all sides of it. It is no lane, and the stars may stay in the picture.</summary>
    [Fact]
    public void TheSkyBetweenManyStarsStaysAsItIs()
    {
        var stars = StarField(2500);
        var picture = Draw((x, y) => MathF.Min(1f, Sky + stars[y, x]));

        var (least, middle, _) = Kept(picture, picture.DarkenDust(1f, widest: 300, out _), static (_, _) => true);

        middle.ShouldBeGreaterThan(0.995f);
        least.ShouldBeGreaterThan(0.9f);
    }

    /// <summary>A star in front of a lane loses what the lane behind it loses, and its own light stays.</summary>
    [Fact]
    public void AStarBeforeALaneKeepsItsOwnLight()
    {
        static bool IsStar(int x, int y) => ((x - 300) * (x - 300)) + ((y - 300) * (y - 300)) <= 4;
        var picture = Draw(static (x, y) => IsStar(x, y) ? 0.95f : Nebula(x, y) * (FromLane(x, y) < 10 ? 0.7f : 1f), grain: 0.004f);

        var darker = picture.DarkenDust(1f, widest: 300, out _);

        var lane = Kept(picture, darker, static (x, y) => FromLane(x, y) < 5 && FromMiddle(x, y) is > 6 and < 60).Middle;
        lane.ShouldBeLessThan(0.75f);
        // The lane stands at 0.43 and what lies round it at 0.62: of 0.62 the star loses the lane's share, and nothing of what it has above.
        Kept(Repeat(picture), Repeat(darker), static (x, y) => IsStar(300 + (x % 5) - 2, 300 + (y % 5) - 2)).Middle.ShouldBe(1 - ((1 - lane) * 0.62f / 0.95f), 0.04f);

        // The 25 pixels round the star, again and again, so that there are enough to read a middle from.
        static Image Repeat(Image of) => Draw((x, y) => of[1, 300 + (y % 5) - 2, 300 + (x % 5) - 2], grain: 0, channels: 1, width: 50, height: 50);
    }

    /// <summary>Every colour of a pixel is multiplied by the same number: the hue of the dust stays.</summary>
    [Fact]
    public void TheHueStays()
    {
        var picture = Draw(static (x, y) => Nebula(x, y) * (FromLane(x, y) < 10 ? 0.7f : 1f));

        var darker = picture.DarkenDust(1.5f, widest: null, out _);

        for (var i = 0; i < Size; i += 7)
        {
            var (x, y) = (i, Math.Min(Size - 1, 210 + (int)(i * 0.3f)));
            (darker[1, y, x] / darker[0, y, x]).ShouldBe(picture[1, y, x] / picture[0, y, x], 1e-4f);
            (darker[2, y, x] / darker[0, y, x]).ShouldBe(picture[2, y, x] / picture[0, y, x], 1e-4f);
        }
    }

    /// <summary>Half the strength twice is the whole strength once, place by place.</summary>
    [Fact]
    public void TheStrengthIsWhatTheDepthIsMultipliedBy()
    {
        var picture = Draw(static (x, y) => Nebula(x, y) * (FromLane(x, y) < 10 ? 0.7f : 1f), grain: 0.004f);
        static bool InLane(int x, int y) => FromLane(x, y) < 5 && FromMiddle(x, y) < 100;

        var half = Kept(picture, picture.DarkenDust(0.5f, widest: 300, out var byHalf), InLane).Middle;
        var whole = Kept(picture, picture.DarkenDust(1f, widest: 300, out var done), InLane).Middle;

        whole.ShouldBe(half * half, 0.01f);
        done.Least.ShouldBe(byHalf.Least * byHalf.Least, 0.01f, "what the step says it did");
        whole.ShouldBeLessThan(0.8f);
        Kept(picture, picture.DarkenDust(0f, widest: 300, out _), static (_, _) => true).Least.ShouldBe(1f);
    }

    /// <summary>What is not dark keeps its light to the last bit, whatever a processor makes of the exponential of 0.</summary>
    [Fact]
    public void WhatIsNotDarkKeepsEveryBit()
    {
        var picture = Draw(static (_, y) => MathF.Abs(y - 300) < 10 ? 0.35f : 0.5f, grain: 0f);

        var darker = picture.DarkenDust(1f, widest: 160, out _);

        Kept(picture, darker, static (_, y) => MathF.Abs(y - 300) > 40).ShouldBe((1f, 1f, 1f));
        Kept(picture, darker, static (_, y) => MathF.Abs(y - 300) < 5).Middle.ShouldBeLessThan(0.8f);
    }

    /// <summary>The darkness is looked for in cells of four pixels, with discs that have corners. Neither is to be seen: across a soft dark cloud what the pixels keep runs as softly as the cloud.</summary>
    [Fact]
    public void TheDarkeningHasNoSteps()
    {
        var picture = Draw(static (x, y) => 0.5f - (0.25f * MathF.Exp(-FromMiddle(x, y) * FromMiddle(x, y) / (50f * 50))), grain: 0f);

        var darker = picture.DarkenDust(1f, widest: 400, out _);

        var (step, least) = (0f, 1f);
        for (var y = 20; y < Size - 20; y++)
        {
            for (var x = 20; x < Size - 20; x++)
            {
                var kept = darker[0, y, x] / picture[0, y, x];
                step = MathF.Max(step, MathF.Max(MathF.Abs(kept - (darker[0, y, x + 1] / picture[0, y, x + 1])), MathF.Abs(kept - (darker[0, y + 1, x] / picture[0, y + 1, x]))));
                least = MathF.Min(least, kept);
            }
        }

        least.ShouldBeLessThan(0.5f);
        step.ShouldBeLessThan(0.02f);
    }

    /// <summary>A keyhole, all of one darkness: the widest disc goes into its round part and not into its bar. Where the disc ends nothing is to be seen in the picture, and what is kept goes over softly.</summary>
    [Fact]
    public void WhereADiscEndsNoEdgeIsDrawn()
    {
        static bool IsDark(int x, int y, int margin) => MathF.Sqrt(((x - 200f) * (x - 200)) + ((y - 300f) * (y - 300))) < 110 - margin || (x > 200 && MathF.Abs(y - 300) < 45 - margin);
        var picture = Draw(static (x, y) => IsDark(x, y, 0) ? 0.3f : 0.5f, grain: 0f);

        var darker = picture.DarkenDust(1.5f, widest: 160, out _);

        var (step, least, most) = (0f, 1f, 0f);
        for (var y = 100; y < 500; y++)
        {
            for (var x = 60; x < 560; x++)
            {
                if (IsDark(x, y, 20) && IsDark(x + 1, y + 1, 20))
                {
                    var kept = darker[0, y, x] / picture[0, y, x];
                    step = MathF.Max(step, MathF.Abs(kept - (darker[0, y + 1, x + 1] / picture[0, y + 1, x + 1])));
                    (least, most) = (MathF.Min(least, kept), MathF.Max(most, kept));
                }
            }
        }

        (most - least).ShouldBeGreaterThan(0.3f, "the bar counts and the round part does not");
        step.ShouldBeLessThan(0.028f);
    }

    /// <summary>In the Milky Way no two places are equally bright, for the many stars that are too faint to be seen apart. What cuts the stars off makes plates of such a field, as wide as its disc. In a soft
    /// dark cloud before one what the pixels keep runs softly all the same.</summary>
    [Fact]
    public void TheStarsLeaveNoPlates()
    {
        var random = new Random(6);
        var crowd = Enumerable.Range(0, 150 * 150).Select(_ => 0.03f * Gaussian(random)).ToArray();
        var picture = Draw((x, y) => 0.5f - (0.2f * MathF.Exp(-FromMiddle(x, y) * FromMiddle(x, y) / (90f * 90))) + crowd[(x / 4) + (y / 4 * 150)], grain: 0.005f);

        var darker = picture.DarkenDust(1.5f, widest: 500, out _);

        // How far a pixel keeps more or less than the mean of the two that lie eight pixels to its left and right.
        var bends = new List<float>();
        for (var y = 220; y < 380; y++)
        {
            for (var x = 220; x < 380; x++)
            {
                bends.Add(MathF.Abs(KeptAt(x, y) - ((KeptAt(x - 8, y) + KeptAt(x + 8, y)) / 2)));
            }
        }

        bends.Sort();
        bends[bends.Count * 9 / 10].ShouldBeLessThan(0.04f);
        KeptAt(300, 300).ShouldBeLessThan(0.5f);

        float KeptAt(int x, int y) => darker[1, y, x] / picture[1, y, x];
    }

    /// <summary>A picture turned by half a turn gives the answer turned by half a turn: nothing is moved by a part of a cell or leans to one side.</summary>
    [Fact]
    public void ATurnedPictureGivesTheTurnedAnswer()
    {
        static float Light(int x, int y) => Nebula(x, y) * (FromLane(x, y) < 10 ? 0.7f : 1f);
        var (upright, turned) = (Draw(Light, grain: 0f), Draw(static (x, y) => Light(Size - 1 - x, Size - 1 - y), grain: 0f));

        var (a, b) = (upright.DarkenDust(1f, widest: 300, out _), turned.DarkenDust(1f, widest: 300, out _));

        var most = 0f;
        for (var y = 0; y < Size; y++)
        {
            for (var x = 0; x < Size; x++)
            {
                most = MathF.Max(most, MathF.Abs(a[0, y, x] - b[0, Size - 1 - y, Size - 1 - x]));
            }
        }

        most.ShouldBeLessThan(1e-4f);
    }

    /// <summary>A hole 140 pixels wide, at 60 % of what lies round it: wider than asked for it is none, and the wider the dust that is asked for, the more of the five discs it counts in.</summary>
    [Theory]
    [InlineData(80, 0.98f, 1f)]
    [InlineData(200, 0.62f, 0.8f)]
    [InlineData(320, 0.42f, 0.62f)]
    [InlineData(640, 0.32f, 0.45f)]
    public void DarkPlacesCountTheLessTheWiderTheyAre(int widest, float least, float most)
    {
        var picture = Draw(static (x, y) => FromMiddle(x, y) < 70 ? 0.3f : 0.5f);

        Kept(picture, picture.DarkenDust(1f, widest, out _), static (x, y) => FromMiddle(x, y) < 40).Middle.ShouldBeInRange(least, most);
    }

    /// <summary>A dark spot is darker by so much that no ratio tells how much. It counts as a quarter of what lies round it, or the cells beside it would go black with it.</summary>
    [Fact]
    public void ABlackSpotDoesNotTakeWhatLiesBesideItWithIt()
    {
        var picture = Draw(static (x, y) => MathF.Max(MathF.Abs(x - 300), MathF.Abs(y - 300)) < 8 ? -0.1f : 0.5f);

        var darker = picture.DarkenDust(1f, widest: 160, out var done);

        Kept(picture, darker, static (x, y) => MathF.Max(MathF.Abs(x - 300), MathF.Abs(y - 300)) is > 11 and < 15).Least.ShouldBeGreaterThan(0.85f);
        done.Least.ShouldBeInRange(0.05f, 0.1f);
    }

    /// <summary>A stack's canvas has a ring without a picture, exact zeros or NaN. It stays as it is, it does not count as sky, and sky beside it is open to that side as at the picture's own edge.</summary>
    [Theory]
    [InlineData(0f)]
    [InlineData(float.NaN)]
    public void WhereThereIsNoPictureNothingIsDark(float nothing)
    {
        static bool IsRing(int x, int y) => x < 41 || y < 30 || x >= Size - 37;
        var picture = Draw((x, y) => IsRing(x, y) ? nothing : x < 110 ? Sky : 0.6f * (MathF.Abs(y - 300) < 10 ? 0.7f : 1f));

        var darker = picture.DarkenDust(1f, widest: 300, out var done);

        for (var y = 0; y < Size; y += 3)
        {
            (darker[0, y, 5], darker[2, y, Size - 5]).ShouldBe((nothing, nothing));
        }

        Kept(picture, darker, static (x, y) => !IsRing(x, y) && x < 100 && MathF.Abs(y - 300) > 40).Middle.ShouldBeGreaterThan(0.95f, "the sky beside the ring");
        Kept(picture, darker, static (x, y) => x is > 540 and < 560 && MathF.Abs(y - 300) < 5).Middle.ShouldBeLessThan(0.85f, "the lane up to the ring");
        done.Least.ShouldBeGreaterThan(0.1f);
    }

    /// <summary>Most of a mosaic's canvas may hold no picture. What counts as sky, and the share that is said to have become darker, are those of the picture in it.</summary>
    [Fact]
    public void ACanvasThatIsMostlyEmptyIsMeasuredByItsPicture()
    {
        static bool IsPicture(int x, int y) => x is >= 150 and < 450 && y is >= 150 and < 450;
        var random = new Random(9);
        var patches = Enumerable.Range(0, 1000).Select(_ => 0.008f * Gaussian(random)).ToArray();
        var sky = Draw((x, y) => IsPicture(x, y) ? Sky + patches[(x / 24) + (y / 24 * 25)] : 0f);
        var lane = Draw(static (x, y) => !IsPicture(x, y) ? 0f : MathF.Abs(y - 300) < 30 ? 0.3f : 0.5f);

        Kept(sky, sky.DarkenDust(1f, widest: 160, out _), IsPicture).Least.ShouldBeGreaterThan(0.9f);
        lane.DarkenDust(1f, widest: 300, out var done);

        done.Share.ShouldBeInRange(0.15f, 0.3f, "a fifth of the picture, which is a twentieth of the canvas");
    }

    /// <summary>Two panels may have a gap between them. The light beside it is not averaged with the nothing in it, which would draw a dark line along either side.</summary>
    [Fact]
    public void BesideAGapNothingGetsDarker()
    {
        static bool IsGap(int x, int y) => x is >= 290 and < 314 && y < 400;
        var picture = Draw(static (x, y) => IsGap(x, y) ? 0f : 0.5f);

        Kept(picture, picture.DarkenDust(1f, widest: 300, out _), static (x, y) => !IsGap(x, y)).Least.ShouldBeGreaterThan(0.95f);
    }

    /// <summary>A picture of one channel, one whose size is no multiple of a cell, and one smaller than a cell.</summary>
    [Fact]
    public void AnySizeAndASingleChannelWillDo()
    {
        var picture = Draw(static (x, y) => MathF.Abs(y - 101) < 8 ? 0.35f : x < 20 ? Sky : 0.5f, channels: 1, width: 203, height: 181);
        var darker = picture.DarkenDust(1f, widest: 120, out _);
        (darker.ChannelCount, darker.Width, darker.Height).ShouldBe((1, 203, 181));
        Kept(picture, darker, static (x, y) => x > 60 && MathF.Abs(y - 101) < 4).Middle.ShouldBeLessThan(0.85f);

        var tiny = Draw(static (_, _) => 0.4f, width: 3, height: 2);
        tiny.DarkenDust(1f, widest: null, out var done)[0, 1, 2].ShouldBe(tiny[0, 1, 2]);
        done.ShouldBe(new DarkenedDust(0f, 1f));
    }

    /// <summary>Each disc's filling, held to the plain reading of what it is: the least over the discs that hold a place, of the greatest in the disc.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(4)]
    [InlineData(6)]
    public void TheRunsFillUpWhatTheDiscsDo(int radius)
    {
        const int width = 29, height = 23;
        var random = new Random(radius);
        var plane = Enumerable.Range(0, width * height).Select(i => i % 41 == 7 ? float.NaN : random.NextSingle()).ToArray();
        var (straight, slanted) = GreyMorphology.OctagonOf(radius);
        var disc = (from a in Runs(straight) from b in Runs(straight) from c in Runs(slanted) from d in Runs(slanted) select (X: a + c + d, Y: b + c - d)).Distinct().ToArray();
        var (closed, opened) = (new float[plane.Length], new float[plane.Length]);

        GreyMorphology.Close(plane, width, height, radius, closed);
        GreyMorphology.Open(plane, width, height, radius, opened);

        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var i = (y * width) + x;
                if (float.IsNaN(plane[i]))
                {
                    (float.IsNaN(closed[i]), float.IsNaN(opened[i])).ShouldBe((true, true));
                    continue;
                }

                closed[i].ShouldBe(disc.Min(to => disc.Select(by => At(x + to.X + by.X, y + to.Y + by.Y)).Where(static v => !float.IsNaN(v)).Max()));
                opened[i].ShouldBe(disc.Max(to => disc.Select(by => At(x + to.X + by.X, y + to.Y + by.Y)).Where(static v => !float.IsNaN(v)).Min()));
            }
        }

        static IEnumerable<int> Runs(int reach) => Enumerable.Range(-reach, (2 * reach) + 1);
        float At(int x, int y) => x is >= 0 and < width && y is >= 0 and < height ? plane[(y * width) + x] : float.NaN;
    }

    [Fact]
    public void ThereAreFiveDiscsFromTheWidestDownToAQuarterOfIt()
    {
        DustLanes.RadiiOf(512).ShouldBe([64, 45, 32, 23, 16]);
        DustLanes.RadiiOf(40).ShouldBe([5, 4, 2]);
        DustLanes.RadiiOf(DustLanes.LeastWidth).ShouldBe([2]);
        DustLanes.WidestOf(3008, 2000).ShouldBe(333);
        DustLanes.WidestOf(40, 40).ShouldBe(DustLanes.LeastWidth);
    }

    /// <summary>The step: on the scale it read, with its plate solution kept by what every tone step shares, and a line that says what it did.</summary>
    [Theory]
    [InlineData(1f)]
    [InlineData(60000f)]
    public async Task TheStepWritesOnTheScaleItReadAndSaysWhatItDid(float scale)
    {
        var folder = _folders.Create("dust").FullName;
        var drawn = Draw(static (x, y) => Nebula(x, y) * (FromLane(x, y) < 10 ? 0.7f : 1f));
        var picture = new Image([.. Enumerable.Range(0, 3).Select(c => Scaled(drawn, c, scale))], BitDepth.Float32, drawn.MaxValue * scale, drawn.MinValue * scale, 0f, default);
        var (from, to) = (Path.Combine(folder, "m.fits"), Path.Combine(folder, "d.fits"));
        picture.WriteToFitsFile(from);
        var said = new List<string>();

        var outcome = await new DarkenDustOperation().RunAsync(new DarkenDustSettings { Widest = 300 }, [OperationInput.FromFile(from)], to, said.Add, TestContext.Current.CancellationToken);

        outcome.ShouldBe(OperationOutcome.Done);
        Image.TryReadFitsFile(to, out var darker).ShouldBeTrue();
        Kept(picture, darker.ShouldNotBeNull(), static (x, y) => FromLane(x, y) < 5 && FromMiddle(x, y) < 130).Middle.ShouldBeInRange(0.58f, 0.74f);
        said[0].ShouldContain("dark structures up to 300 pixels wide made darker");

        static float[,] Scaled(Image of, int channel, float by)
        {
            var plane = new float[of.Height, of.Width];
            for (var y = 0; y < of.Height; y++)
            {
                for (var x = 0; x < of.Width; x++)
                {
                    plane[y, x] = of[channel, y, x] * by;
                }
            }

            return plane;
        }
    }

    [Fact]
    public async Task APictureWithoutDustIsLeftAsItIsAndTheStepSaysSo()
    {
        var folder = _folders.Create("dust").FullName;
        var (from, to) = (Path.Combine(folder, "m.fits"), Path.Combine(folder, "d.fits"));
        Draw(static (_, _) => Sky).WriteToFitsFile(from);
        var said = new List<string>();

        (await new DarkenDustOperation().RunAsync(new DarkenDustSettings(), [OperationInput.FromFile(from)], to, said.Add, TestContext.Current.CancellationToken)).ShouldBe(OperationOutcome.Done);

        said[0].ShouldContain("up to 100 pixels wide: nothing of the picture loses more than a twentieth");
    }

    /// <summary>A small deep globule is less than a thousandth of the picture and loses most of its light. The line says both, and not that nothing happened.</summary>
    [Fact]
    public async Task ASmallDeepGlobuleIsSaidToHaveBecomeDarker()
    {
        var folder = _folders.Create("dust").FullName;
        var (from, to) = (Path.Combine(folder, "m.fits"), Path.Combine(folder, "d.fits"));
        Draw(static (x, y) => ((x - 600) * (x - 600)) + ((y - 600) * (y - 600)) < 12 * 12 ? 0.2f : 0.5f, width: 1200, height: 1200).WriteToFitsFile(from);
        var said = new List<string>();

        (await new DarkenDustOperation().RunAsync(new DarkenDustSettings(), [OperationInput.FromFile(from)], to, said.Add, TestContext.Current.CancellationToken)).ShouldBe(OperationOutcome.Done);

        said[0].ShouldContain("made darker: under 0.1 % of the picture");
    }

    /// <summary>What the step says of a narrow lane is read off its pixels: the cells it is found in are darker than any pixel becomes.</summary>
    [Fact]
    public void WhatIsSaidOfANarrowLaneIsWhatItsPixelsKept()
    {
        var picture = Draw(static (x, y) => FromLane(x, y) < 2 ? 0.2f : 0.5f, grain: 0f);

        var darker = picture.DarkenDust(1f, widest: 160, out var done);

        var (least, _, _) = Kept(picture, darker, static (_, _) => true);
        done.Least.ShouldBe(least, 1e-4f);
        var lost = 0;
        for (var y = 0; y < Size; y++)
        {
            for (var x = 0; x < Size; x++)
            {
                lost += darker[0, y, x] / picture[0, y, x] < 0.95f ? 1 : 0;
            }
        }

        done.Share.ShouldBe(lost / (float)(Size * Size), 1e-4f);
    }

    /// <summary>A width far past the picture asks for nothing more than four times its longer side does, and for no more room.</summary>
    [Fact]
    public void AWidthFarPastThePictureCountsAsTheMostThatSaysAnything()
    {
        var picture = Draw(static (x, y) => MathF.Abs(y - 101) < 8 ? 0.35f : 0.5f, width: 203, height: 181);

        var most = picture.DarkenDust(1f, DustLanes.MostWidthOf(203, 181), out var byMost);
        var past = picture.DarkenDust(1f, widest: int.MaxValue, out var byPast);

        DustLanes.MostWidthOf(203, 181).ShouldBe(812);
        byPast.ShouldBe(byMost);
        Kept(most, past, static (_, _) => true).ShouldBe((1f, 1f, 1f));
    }

    [Fact]
    public void ASettingThatCannotBeIsRefusedInWords()
    {
        var step = new DarkenDustOperation();
        step.Refusal(new DarkenDustSettings()).ShouldBeNull();
        step.Refusal(new DarkenDustSettings { Amount = 0f }).ShouldNotBeNull().ShouldContain("above 0");
        step.Refusal(new DarkenDustSettings { Amount = float.NaN }).ShouldNotBeNull();
        step.Refusal(new DarkenDustSettings { Amount = 6f }).ShouldNotBeNull().ShouldContain("at most 5");
        step.Refusal(new DarkenDustSettings { Widest = 15 }).ShouldNotBeNull().ShouldContain("16 pixels or more");
        step.CommandLine(new DarkenDustSettings { Amount = 0.5f, Widest = 90 }, ["in.fits"], "out.fits")
            .ShouldBe(["tianwen", "image", "darken-dust", "in.fits", "-o", "out.fits", "--amount", "0.5", "--widest", "90"]);
    }
}
