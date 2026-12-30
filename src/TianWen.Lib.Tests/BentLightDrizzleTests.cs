using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using Shouldly;
using TianWen.Lib.Geometry;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Stacking;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// Lights that lie bent on their canvas, as those of a mosaic do: the sky is round, the canvas is flat about a place 12 degrees off, and the lens draws the corners farther out. Their patches put
/// every photosite, and what is measured by its place, where it belongs.
/// </summary>
/// <remarks>The pixels are ten times as large as a real camera's behind such a lens, for a light of 400 of them to bend as one of 3,000 does, so the patches are a quarter as long.</remarks>
public class BentLightDrizzleTests
{
    private const int Width = 400, Height = 300, PatchSide = 32;
    private const double FocalLength = 1000.0, Farther = 0.004;
    private const int CanvasWidth = 460, CanvasHeight = 360;
    private static readonly int[,] Pattern = SensorType.RGGB.GetBayerPatternMatrix(0, 0);

    [Fact]
    public void SeveralPatchesAtATime_GiveTheSumsOfOneAfterTheOther()
    {
        var light = Light.Number(3);
        var raw = Drawn(light, static (_, _) => 800f, 3);
        var place = light.InPatches();
        var bad = new BitMatrix(Height, Width);
        (bad[5, 5], bad[64, 131], bad[299, 399]) = (true, true, true);
        var shifts = new ChannelShifts(new Vector2(0.7f, -0.4f), default, new Vector2(-1.3f, 0.6f), new Vector3(0.0004f, 0f, -0.0003f), new Vector2(Width / 2f, Height / 2f));
        var (flux, weight, fluxByOne, weightByOne) = (Planes(), Planes(), Planes(), Planes());

        DrizzleKernel.IterateAndDepositParallel(raw, default(AlreadyLevel), place, Pattern, 0.5f, flux, weight, CanvasWidth, CanvasHeight, bad, true, shifts);
        foreach (var (part, toCanvas) in place.Turns.SelectMany(static turn => turn))
        {
            DrizzleKernel.IterateAndDeposit(raw, toCanvas, Pattern, 0.5f, fluxByOne, weightByOne, 0, CanvasWidth, 0, CanvasHeight, part, bad, true, shifts);
        }

        for (var c = 0; c < 3; c++)
        {
            flux[c].Cast<float>().ShouldBe(fluxByOne[c].Cast<float>());
            weight[c].Cast<float>().ShouldBe(weightByOne[c].Cast<float>());
        }
        // A photosite is a pixel of the canvas, less what the sky makes of it here, and none is added twice where patches meet.
        weight.Sum(static plane => plane.Cast<float>().Sum()).ShouldBe(Width * Height, 0.12f * Width * Height);

        static float[][,] Planes() => [new float[CanvasHeight, CanvasWidth], new float[CanvasHeight, CanvasWidth], new float[CanvasHeight, CanvasWidth]];
    }

    /// <summary>Two dozen lights, each pointed a little elsewhere and turned, drizzled onto one canvas: every star comes out where the sky has it. With each light in one piece those at the edge lie
    /// pixels off.</summary>
    [Fact(Timeout = 60_000)]
    public async Task StarsLandWhereTheSkyHasThem()
    {
        const int Lights = 24;
        var random = new Random(11);
        // Far enough apart that none moves the middle of another.
        var stars = Enumerable.Range(0, 70).Select(i => new Vector2(52f + (38f * (i % 10)) + (10f * random.NextSingle()), 50f + (40f * (i / 10)) + (10f * random.NextSingle()))).ToArray();
        var lights = Enumerable.Range(0, Lights).Select(Light.Number).ToArray();
        var drawn = lights.Select((light, i) => Drawn(light, static (_, _) => 500f, i, stars)).ToArray();

        var bent = await OffAsync(i => lights[i].InPatches());
        var inOnePiece = await OffAsync(i => lights[i].InPatches(Math.Max(Width, Height)));

        bent.Length.ShouldBe(stars.Length);
        bent.Max().ShouldBeLessThan(0.15f);
        inOnePiece.Max().ShouldBeGreaterThan(1f);

        async Task<float[]> OffAsync(Func<int, LightPatches> placeOf)
        {
            var frames = Enumerable.Range(0, Lights).Select(i => new RawBayerFrame(drawn[i], placeOf(i).Whole) { Bent = placeOf(i) }).ToList();
            var job = DrizzleParallelBitIdentityTests.Job(frames, StackingPipeline.BuildRejector(Lights), CanvasWidth, CanvasHeight) with { BadPixelMask = null };
            var master = (await new DrizzleStrategy().RunAsync(job, TestContext.Current.CancellationToken)).Master.GetChannelArray(1);
            return Array.ConvertAll(stars, star => Vector2.Distance(MiddleNear(master, star), star));
        }
    }

    /// <summary>A light's own sky is read in the blocks of the canvas, so the bend moves what a block says; and what is left out for something that stands before the sky is what lies there.</summary>
    [Fact]
    public void TheSkyIsReadAndLeftOutWhereItIs()
    {
        // A slope of 2 a pixel, so a photosite taken a pixel off its place reads 2 off.
        static float Sky(double x, double y) => (float)(1000.0 + (2.0 * x) + y);
        const int Dark = 4;
        var lights = Enumerable.Range(0, 9).Select(Light.Number).ToArray();
        var drawn = lights.Select((light, i) => Drawn(light, (x, y) => i == Dark && x < 170 && y > 200 ? 0.2f * Sky(x, y) : Sky(x, y), i)).ToArray();

        var bent = WorstReading(LightPatchesOf(0, PatchSide));
        var inOnePiece = WorstReading(LightPatchesOf(0, Math.Max(Width, Height)));
        bent.ShouldBeLessThan(0.6f);
        inOnePiece.ShouldBeGreaterThan(4f);

        var steep = new LocalSky.SteepBlocks();
        var skies = drawn.Select((raw, i) => LocalSky.Of(Read(raw, LightPatchesOf(i, PatchSide)), steep)).ToArray();
        var clip = LocalSky.ClipOf(skies, [.. Enumerable.Range(0, skies.Length)], 3f, 3f).ShouldNotBeNull();
        clip.Touches(Dark).ShouldBeTrue();
        var leftOut = skies[Dark].LeftOut(drawn[Dark], clip, Dark, null);
        var (marked, elsewhere) = (0, 0);
        for (var y = 0; y < Height; y++)
        {
            for (var x = 0; x < Width; x++)
            {
                var (atX, atY) = lights[Dark].ToCanvas(x, y);
                var (column, row) = (Math.Clamp((int)Math.Round(atX), 0, CanvasWidth - 1), Math.Clamp((int)Math.Round(atY), 0, CanvasHeight - 1));
                marked += leftOut[y, x] ? 1 : 0;
                elsewhere += leftOut[y, x] == clip.LeavesOut(Dark, Pattern[y & 1, x & 1], column, row) ? 0 : 1;
            }
        }
        marked.ShouldBeGreaterThan(5000);
        // Only photosites that lie on the line between two pixels can fall to either side.
        elsewhere.ShouldBeLessThan(60);

        LightPatches LightPatchesOf(int light, int side) => lights[light].InPatches(side);

        float WorstReading(LightPatches place)
        {
            var read = Read(drawn[0], place);
            var worst = 0f;
            for (var block = 0; block < read.Grid.Blocks; block++)
            {
                // Those whole on the light: at its edge a block's reading is carried to its middle later on.
                if (read.Values.All(values => float.IsFinite(values[block])) && read.AtX.All(at => MathF.Abs(at[block] - (((block % read.Grid.Columns) + 0.5f) * read.Grid.ColumnWidth) + 0.5f) < 1f))
                {
                    for (var p = 0; p < 4; p++)
                    {
                        worst = MathF.Max(worst, MathF.Abs(read.Values[p][block] - Sky(read.AtX[p][block], read.AtY[p][block])));
                    }
                }
            }
            return worst;
        }

        static LocalSky.Readings Read(Image raw, LightPatches place) => LocalSky.Read(raw, CfaLevel.Unchanged, Pattern, place, default, CanvasWidth, CanvasHeight);
    }

    /// <summary>The brightest place near <paramref name="around"/>: the middle of the light over the sky within 6 px.</summary>
    private static Vector2 MiddleNear(float[,] plane, Vector2 around)
    {
        var (left, top) = ((int)around.X - 6, (int)around.Y - 6);
        var sky = float.MaxValue;
        for (var y = top; y <= top + 13; y++)
        {
            for (var x = left; x <= left + 13; x++)
            {
                sky = MathF.Min(sky, plane[y, x]);
            }
        }
        var at = around;
        for (var round = 0; round < 8; round++)
        {
            var (sum, all) = (Vector2.Zero, 0f);
            for (var y = top; y <= top + 13; y++)
            {
                for (var x = left; x <= left + 13; x++)
                {
                    var weight = (plane[y, x] - sky) * MathF.Exp(-Vector2.DistanceSquared(new Vector2(x, y), at) / 9f);
                    (sum, all) = (sum + (weight * new Vector2(x, y)), all + weight);
                }
            }
            // A star half as wide again as the window it is seen through moves by two thirds of what is left.
            at += 1.6f * ((sum / all) - at);
        }
        return at;
    }

    /// <summary>What a camera has of a sky that is given on the canvas, and of <paramref name="stars"/> on it.</summary>
    private static Image Drawn(Light light, Func<double, double, float> sky, int seed, params ReadOnlySpan<Vector2> stars)
    {
        var random = new Random(seed);
        var plane = new float[Height, Width];
        for (var y = 0; y < Height; y++)
        {
            for (var x = 0; x < Width; x++)
            {
                var (atX, atY) = light.ToCanvas(x, y);
                plane[y, x] = sky(atX, atY) + (2f * (random.NextSingle() + random.NextSingle() - 1f));
            }
        }
        foreach (var star in stars)
        {
            var (starX, starY) = light.FromCanvas(star.X, star.Y);
            for (var y = Math.Max(0, (int)starY - 9); y <= Math.Min(Height - 1, (int)starY + 9); y++)
            {
                for (var x = Math.Max(0, (int)starX - 9); x <= Math.Min(Width - 1, (int)starX + 9); x++)
                {
                    plane[y, x] += 9000f * (float)Math.Exp(-(((x - starX) * (x - starX)) + ((y - starY) * (y - starY))) / (2 * 1.7 * 1.7));
                }
            }
        }
        return new Image([plane], BitDepth.Float32, 65535f, 0f, 0f, new ImageMeta { Instrument = "synth-bent", SensorType = SensorType.RGGB });
    }

    /// <summary>A camera that points somewhere: <paramref name="along"/> and <paramref name="up"/> from the place about which the canvas is flat, and turned, all in radians.</summary>
    private sealed class Light(double along, double up, double turned)
    {
        /// <summary>One of a panel's lights: 11 degrees along and 5 up, a few pixels beside each other, and half a degree of turn between the first and the last.</summary>
        public static Light Number(int i) => new(0.192 + (0.0041 * Math.Sin(1.7 * i)), 0.087 + (0.0033 * Math.Cos(2.3 * i)), 0.02 + (0.0004 * i));

        // The canvas's first pixel lies there from the place about which it is flat.
        private static readonly Vector2 First = new(-32f, -92f);

        public LightPatches InPatches(int side = PatchSide)
            => LightPatches.Bent(Width, Height, (x, y) => ToCanvas(x, y), side) ?? throw new InvalidOperationException("a part of the light has no place on the canvas");

        public (double X, double Y) ToCanvas(double x, double y)
        {
            var (dx, dy) = (x - (Width / 2.0), y - (Height / 2.0));
            var straight = 1 + (Farther * ((dx * dx) + (dy * dy)) / (Width * Width / 4.0));
            var (u, v, w) = Turn(dx * straight, dy * straight, FocalLength, turned);
            (v, w) = Mixed(v, w, up);
            (u, w) = Mixed(u, w, along);
            return ((FocalLength * u / w) - First.X, (FocalLength * v / w) - First.Y);
        }

        public (double X, double Y) FromCanvas(double x, double y)
        {
            var (u, v, w) = (x + First.X, y + First.Y, FocalLength);
            (u, w) = Mixed(u, w, -along);
            (v, w) = Mixed(v, w, -up);
            (u, v, _) = Turn(FocalLength * u / w, FocalLength * v / w, FocalLength, -turned);
            var (dx, dy) = (u, v);
            for (var round = 0; round < 20; round++)
            {
                var straight = 1 + (Farther * ((dx * dx) + (dy * dy)) / (Width * Width / 4.0));
                (dx, dy) = (u / straight, v / straight);
            }
            return (dx + (Width / 2.0), dy + (Height / 2.0));
        }

        private static (double U, double V, double W) Turn(double u, double v, double w, double angle)
        {
            var (sin, cos) = Math.SinCos(angle);
            return ((cos * u) - (sin * v), (sin * u) + (cos * v), w);
        }

        private static (double Across, double Depth) Mixed(double across, double depth, double angle)
        {
            var (sin, cos) = Math.SinCos(angle);
            return ((cos * across) + (sin * depth), (cos * depth) - (sin * across));
        }
    }
}
