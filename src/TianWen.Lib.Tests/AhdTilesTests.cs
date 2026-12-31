using System;
using System.Threading.Tasks;
using Shouldly;
using TianWen.Lib.Geometry;
using TianWen.Lib.Imaging;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>The demosaic that a stack and a bake use works on many pixels at a time, and gives what one value at a time gives (<see cref="AhdByTheBook"/>), to the bit.</summary>
public class AhdTilesTests(ITestOutputHelper output)
{
    private const float Untouched = -99f;

    // For each of two rows and two columns: 0 red, 1 green, 2 blue.
    private static readonly int[][,] Patterns = [new[,] { { 0, 1 }, { 1, 2 } }, new[,] { { 1, 0 }, { 2, 1 } }, new[,] { { 1, 2 }, { 0, 1 } }, new[,] { { 2, 1 }, { 1, 0 } }];

    /// <summary>
    /// Every size from one without a photosite that is voted on to several tiles, each pattern, whole or a part of the frame, with places without data and without any. What lies outside of the part is left as it was.
    /// </summary>
    [Theory]
    [InlineData(2, 2)]
    [InlineData(3, 3)]
    [InlineData(5, 5)]
    [InlineData(8, 8)]
    [InlineData(9, 9)]
    [InlineData(7, 40)]
    [InlineData(40, 7)]
    [InlineData(37, 131)]
    [InlineData(64, 48)]
    [InlineData(65, 49)]
    [InlineData(1037, 40)]
    [InlineData(523, 210)]
    public void EachPixelIsWhatOneValueAtATimeGives(int width, int height)
    {
        var random = new Random((width * 1000) + height);
        for (var p = 0; p < Patterns.Length; p++)
        {
            foreach (var hasHoles in new[] { false, true })
            {
                var mosaic = Sky(width, height, hasHoles, random);
                var (redGain, blueGain, scale) = (0.7f, 1.31f, p == 1 ? 1f / 65535 : 1f);
                var expected = AhdByTheBook.Demosaic(mosaic, Patterns[p], redGain, blueGain, scale);
                foreach (var rect in new[]
                {
                    new PixelRect(0, 0, width, height),
                    new PixelRect(0, height / 3, width, Math.Max(1, height / 4)),
                    new PixelRect((width / 3) | 1, height / 5, Math.Max(1, width / 3), Math.Max(1, height / 2)),
                    new PixelRect(-3, -2, width + 9, height + 5),
                })
                {
                    var colours = new[] { Blank(width, height), Blank(width, height), Blank(width, height) };
                    new AhdTiles(mosaic, Patterns[p], redGain, blueGain, scale, colours).Fill(rect, TestContext.Current.CancellationToken);
                    for (var c = 0; c < 3; c++)
                    {
                        FirstDifference(expected[c], colours[c], rect).ShouldBeNull($"{width} x {height}, pattern {p}, colour {c}, {rect}, {(hasHoles ? "with" : "without")} holes");
                    }
                }
            }
        }
    }

    /// <summary>
    /// Dew on the sensor leaves places without data. A pixel beside one takes its colour from those of its neighbours that have some: it had none whenever the middle one of the nine happened to be one without, and a single
    /// photosite without data then cost red and blue nine pixels each. Now it costs them what it costs green.
    /// </summary>
    [Fact]
    public async Task APixelBesideAPlaceWithoutDataKeepsItsColour()
    {
        const int Side = 200;
        var mosaic = Sky(Side, Side, hasHoles: false, new Random(4));
        var whole = await Demosaiced(mosaic);
        var holes = 0;
        for (var y = 20; y < Side - 20; y += 20)
        {
            for (var x = 20; x < Side - 20; x += 20)
            {
                // One after the other on a red, a green and a blue photosite.
                mosaic[y + (holes % 2), x + (holes % 3 % 2)] = float.NaN;
                holes++;
            }
        }

        var colours = await Demosaiced(mosaic);

        var lost = new int[3];
        for (var y = 6; y < Side - 6; y++)
        {
            for (var x = 6; x < Side - 6; x++)
            {
                for (var c = 0; c < 3; c++)
                {
                    lost[c] += float.IsNaN(colours.GetChannelArray(c)[y, x]) ? 1 : 0;
                }
                // The sky steps by 0.2 from one square to the next, and a star stands 1 over it at most.
                if (!float.IsNaN(colours.GetChannelArray(0)[y, x]))
                {
                    colours.GetChannelArray(0)[y, x].ShouldBe(whole.GetChannelArray(0)[y, x], 1.2f);
                }
            }
        }
        output.WriteLine($"{holes} photosites without data: {lost[0]} pixels without red, {lost[1]} without green, {lost[2]} without blue");
        lost[0].ShouldBe(lost[1]);
        lost[2].ShouldBe(lost[1]);
        // The photosite itself, and those without green beside it or above it, whose green it is half of.
        lost[1].ShouldBeLessThanOrEqualTo(5 * holes);

        static Task<Image> Demosaiced(float[,] mosaic)
            => new Image([mosaic], BitDepth.Float32, 1f, 0f, 0f, default(ImageMeta) with { SensorType = SensorType.RGGB }).DebayerAsync(DebayerAlgorithm.AHD, cancellationToken: TestContext.Current.CancellationToken);
    }

    // Grain, stars, and squares of two levels, whose edges decide which way green is taken.
    private static float[,] Sky(int width, int height, bool hasHoles, Random random)
    {
        var sky = new float[height, width];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                sky[y, x] = 0.05f + (0.01f * random.NextSingle()) + (random.Next(40) == 0 ? random.NextSingle() : 0f) + (0.2f * (((x / 9) + (y / 7)) & 1));
            }
        }
        for (var i = 0; hasHoles && i < Math.Max(1, sky.Length / 300); i++)
        {
            sky[random.Next(height), random.Next(width)] = float.NaN;
        }
        return sky;
    }

    private static float[,] Blank(int width, int height)
    {
        var plane = new float[height, width];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                plane[y, x] = Untouched;
            }
        }
        return plane;
    }

    // Said by a word rather than by the planes themselves, which a failed comparison would print.
    private static string? FirstDifference(float[,] expected, float[,] colours, PixelRect rect)
    {
        for (var y = 0; y < expected.GetLength(0); y++)
        {
            for (var x = 0; x < expected.GetLength(1); x++)
            {
                var isInside = x >= rect.X && x < rect.Right && y >= rect.Y && y < rect.Bottom;
                var (should, does) = (isInside ? expected[y, x] : Untouched, colours[y, x]);
                if (BitConverter.SingleToInt32Bits(should) != BitConverter.SingleToInt32Bits(does) && !(float.IsNaN(should) && float.IsNaN(does)))
                {
                    return $"row {y}, column {x}: {should:R} by the book, {does:R} in tiles";
                }
            }
        }
        return null;
    }
}
