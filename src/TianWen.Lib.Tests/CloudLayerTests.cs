using Shouldly;
using System;
using System.Linq;
using System.Threading.Tasks;
using TianWen.Lib.Devices.Fake;
using TianWen.Lib.Imaging;
using Xunit;
using TianWen.Lib.Devices;

namespace TianWen.Lib.Tests;

/// <summary>
/// <see cref="CloudLayer"/> exists so a session can be given three genuinely different kinds of bad
/// night, not three shades of one. These tests assert that difference rather than any particular
/// star count, because a count is a property of this fixture while the ORDERING is a property of the
/// model: at the same coverage, cirrus must cost least and the low decks must cost most.
/// </summary>
[Collection("Scheduling")]
public sealed class CloudLayerTests
{
    private const int Width = 640;
    private const int Height = 480;
    private const int Seed = 42;
    private const double Exposure = 10.0;

    private static async Task<int> StarsAsync(double coverage, CloudLayer layer)
    {
        var data = SyntheticStarFieldRenderer.Render(
            Width, Height, defocusSteps: 0, exposureSeconds: Exposure,
            starCount: 120, seed: Seed, noiseSeed: 1,
            cloudCoverage: coverage, cloudSeed: 77, cloudLayer: layer);

        var (min, max) = (float.MaxValue, float.MinValue);
        foreach (var v in data)
        {
            if (v < min) min = v;
            if (v > max) max = v;
        }

        var meta = new ImageMeta("synth", DateTime.UtcNow, TimeSpan.FromSeconds(Exposure),
            FrameType.Light, "", 3.76f, 3.76f, 500, FocuserPositions.None, Filter.Luminance, 1, 1,
            float.NaN, SensorType.Monochrome, 0, 0, RowOrder.TopDown, float.NaN, float.NaN);
        return (await new Image([data], BitDepth.Float32, max, min, 0, meta)
            .FindStarsAsync(0, snrMin: 5, maxStars: 400,
                cancellationToken: TestContext.Current.CancellationToken)).Count;
    }

    /// <summary>
    /// The whole point of the enum, at two coverages so it is a trend and not one lucky pattern.
    /// </summary>
    [Theory]
    [InlineData(0.6)]
    [InlineData(0.8)]
    public async Task AtOneCoverageTheLayerDecidesHowMuchOfTheFieldSurvives(double coverage)
    {
        var clear = await StarsAsync(0.0, CloudLayer.Altocumulus);
        var cirrus = await StarsAsync(coverage, CloudLayer.Cirrus);
        var alto = await StarsAsync(coverage, CloudLayer.Altocumulus);
        var stratus = await StarsAsync(coverage, CloudLayer.Stratus);

        var report = $"clear={clear} cirrus={cirrus} alto={alto} stratus={stratus} at coverage {coverage:F2}";

        cirrus.ShouldBeGreaterThan(alto, $"thin ice cloud must cost less than a droplet deck ({report})");
        alto.ShouldBeGreaterThanOrEqualTo(stratus,
            $"a patchy mid deck leaves gaps a broad low deck does not ({report})");
    }

    /// <summary>
    /// Cirrus is the night that degrades without ending. It is the case a session should NOT react to,
    /// so it has to stay clearly above the condition-deterioration gate (default 0.5 of baseline).
    /// </summary>
    [Fact]
    public async Task CirrusThinsTheFieldWithoutClosingIt()
    {
        var clear = await StarsAsync(0.0, CloudLayer.Cirrus);
        var thick = await StarsAsync(0.95, CloudLayer.Cirrus);

        thick.ShouldBeLessThan(clear, $"cirrus must still cost something (clear={clear} covered={thick})");
        thick.ShouldBeGreaterThan(clear * 4 / 10,
            $"0.76 mag of ice cloud must not read as a closed sky (clear={clear} covered={thick})");
    }

    /// <summary>
    /// And the low decks are the opposite: where they sit, the sky is gone and no recovery is coming.
    /// Distinct from the <c>coverage &gt;= 1.0</c> blackout, which renders no stars at all.
    /// </summary>
    [Fact]
    public Task AnAltocumulusDeckClosesTheSkyOnceItIsNearlyComplete()
        => ADropletDeckClosesTheSkyAsync(CloudLayer.Altocumulus);

    [Fact]
    public Task AStratusDeckClosesTheSkyOnceItIsNearlyComplete()
        => ADropletDeckClosesTheSkyAsync(CloudLayer.Stratus);

    // Two facts over a private helper rather than a [Theory]: CloudLayer is internal, and an internal
    // type cannot be the parameter of the public method xUnit needs to discover (CS0051).
    private static async Task ADropletDeckClosesTheSkyAsync(CloudLayer layer)
    {
        var clear = await StarsAsync(0.0, layer);
        var closed = await StarsAsync(0.95, layer);

        closed.ShouldBeLessThanOrEqualTo(clear / 20,
            $"{layer} at 95% coverage must be all but starless (clear={clear} covered={closed})");
    }

    /// <summary>A colour camera's field is under the same cloud. It was drawn clear whatever the coverage said, so no run with one could be clouded in a test.</summary>
    [Fact]
    public void AColourCamerasFieldIsUnderTheCloudToo()
    {
        const int Apart = 64;
        ProjectedStar[] stars = [.. from y in Enumerable.Range(0, 7) from x in Enumerable.Range(0, 9) select new ProjectedStar(Apart / 2 + Apart * x, Apart / 2 + Apart * y, 7.0)];
        float[,] Under(double coverage) => SyntheticStarFieldRenderer.RenderBayer(Width, Height, defocusSteps: 0, stars, exposureSeconds: Exposure, noiseSeed: 1, cloudCoverage: coverage);
        // The green photosites of one row pair, so no colour's sky is read for another's.
        static float[] Green(float[,] data, int left, int top)
            => [.. from y in Enumerable.Range(top, Apart) from x in Enumerable.Range(left, Apart) where ((x ^ y) & 1) == 1 orderby data[y, x] select data[y, x]];
        (int Seen, float Lowest, float Highest) Read(float[,] data)
        {
            var (seen, lowest, highest) = (0, float.MaxValue, 0f);
            foreach (var star in stars)
            {
                var tile = Green(data, (int)star.PixelX - Apart / 2, (int)star.PixelY - Apart / 2);
                var sky = tile[tile.Length / 2];
                seen += tile[^1] - sky > 10 * (sky - tile[tile.Length / 6]) ? 1 : 0;
                (lowest, highest) = (Math.Min(lowest, sky), Math.Max(highest, sky));
            }
            return (seen, lowest, highest);
        }

        var (clear, patchy, closed) = (Read(Under(0)), Read(Under(0.6)), Read(Under(1.0)));

        clear.Seen.ShouldBe(stars.Length, "premise: every star stands out of a clear sky");
        closed.Seen.ShouldBe(0, "an overcast lets none through");
        closed.Lowest.ShouldBeGreaterThan(clear.Highest, "and is brighter than the clear sky all over");
        (patchy.Highest / patchy.Lowest).ShouldBeGreaterThan(1.1f, "a broken deck is brighter where it is");
        (clear.Highest / clear.Lowest).ShouldBeLessThan(1.02f);
    }
}
