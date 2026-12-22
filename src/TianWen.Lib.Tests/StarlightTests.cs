using System;
using System.Linq;
using Shouldly;
using TianWen.Lib.Devices;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Grading;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// <see cref="Starlight"/>: how much of the starlight of a clear light a later frame of the same field shows, which is what ends a pause for cloud.
/// </summary>
public sealed class StarlightTests
{
    private const int Side = 64;
    private const float FullScale = 65535f;
    private static readonly TimeSpan Light = TimeSpan.FromMinutes(3);

    /// <summary>The stars of the test field, brightest first, in light per second: each a tenth fainter than the one before.</summary>
    private static double PerSecond(int rank) => 5000 * Math.Pow(0.9, rank);

    /// <summary>Where a star of the field stands: ten to a row.</summary>
    private static (int X, int Y) PlaceOf(int rank) => (4 + 6 * (rank % 10), 4 + 6 * (rank / 10));

    /// <summary>A frame of the field whose first <paramref name="saturated"/> stars reach the camera's full scale.</summary>
    private static Image Frame(int saturated = 0)
    {
        var data = new float[Side, Side];
        for (var rank = 0; rank < saturated; rank++)
        {
            var (x, y) = PlaceOf(rank);
            data[y, x] = FullScale;
        }
        var meta = new ImageMeta("cam", new DateTimeOffset(2026, 12, 9, 0, 0, 0, TimeSpan.Zero), Light, FrameType.Light, "", 3.76f, 3.76f, 500,
            FocuserPositions.None, Filter.Luminance, 1, 1, float.NaN, SensorType.Monochrome, 0, 0, RowOrder.TopDown, float.NaN, float.NaN)
        {
            SensorFullScaleAdu = FullScale,
        };
        return new Image([data], BitDepth.Int16, FullScale, 0f, 0f, meta);
    }

    /// <summary>
    /// The stars found on a frame of <paramref name="exposure"/> seconds through a sky that lets <paramref name="through"/> of their light by. The first
    /// <paramref name="saturated"/> are cut off at the light of the first that is not.
    /// </summary>
    private static ImagedStar[] Stars(double exposure, double through = 1, int shown = 60, int saturated = 0, double snr = 100)
        => [.. Enumerable.Range(0, shown).Select(rank =>
        {
            var (x, y) = PlaceOf(rank);
            var flux = PerSecond(Math.Max(rank, saturated)) * exposure * through;
            return new ImagedStar(2f, 2.2f, (float)snr, (float)flux, x, y, 0.1f);
        })];

    private static Starlight Of(ImagedStar[] stars, double exposure, int saturated = 0)
        => Starlight.Of(Frame(saturated), new StarList([.. stars]), TimeSpan.FromSeconds(exposure));

    /// <summary>A test frame is seconds long and the light it is held against minutes, and through one sky they show the same.</summary>
    [Theory]
    [InlineData(5)]
    [InlineData(60)]
    [InlineData(180)]
    public void OneSkyShowsTheSameStarlightHoweverLongTheFrame(double exposure)
        => Of(Stars(exposure), exposure).ShareOf(Of(Stars(180), 180)).ShouldNotBeNull().ShouldBe(1f, 0.001f);

    [Theory]
    [InlineData(0.63)]
    [InlineData(0.40)]
    [InlineData(0.06)]
    public void ACloudTakesFromTheShareWhatItTakesFromTheStars(double through)
        => Of(Stars(10, through), 10).ShareOf(Of(Stars(180), 180)).ShouldNotBeNull().ShouldBe((float)through, 0.001f);

    /// <summary>A star that is not found any more counts as no light. Left out, the few that a cloud lets through would say the sky is clear.</summary>
    [Fact]
    public void AStarThatIsNotFoundAnyMoreIsNoLight()
    {
        var clear = Of(Stars(180), 180);

        Of(Stars(10, shown: 12), 10).ShareOf(clear).ShouldBe(0f);
        Of([], 10).ShareOf(clear).ShouldBe(0f);
    }

    /// <summary>The light of a saturated star is cut off, in the long frame or in the short one, so the comparison starts past it.</summary>
    [Fact]
    public void AStarSaturatedInEitherFrameIsNotCompared()
    {
        var clear = Of(Stars(180), 180);
        var cutOff = Of(Stars(180, saturated: 25), 180, saturated: 25);

        Of(Stars(10), 10).ShareOf(cutOff).ShouldNotBeNull().ShouldBe(1f, 0.001f);
        Of(Stars(10, saturated: 25), 10, saturated: 25).ShareOf(clear).ShouldNotBeNull().ShouldBe(1f, 0.001f);
        Of(Stars(10, through: 0.4), 10).ShareOf(cutOff).ShouldNotBeNull().ShouldBe(0.4f, 0.001f);
    }

    /// <summary>A meridian flip turns the field round and a drift moves it, so no star has to be where it was, nor come in the same order.</summary>
    [Fact]
    public void AFieldTurnedRoundReadsTheSame()
    {
        var clear = Of(Stars(180), 180);
        ImagedStar[] turned = [.. Stars(10, through: 0.5).Reverse().Select(static star => star with { XCentroid = Side - 1 - star.XCentroid, YCentroid = Side - 1 - star.YCentroid })];

        Of(turned, 10).ShareOf(clear).ShouldNotBeNull().ShouldBe(0.5f, 0.001f);
    }

    /// <summary>With no star of its own, or only saturated ones, a light is nothing to compare with.</summary>
    [Fact]
    public void AgainstALightWithNoStarToCompareThereIsNoAnswer()
    {
        var frame = Of(Stars(10), 10);

        frame.ShareOf(Of([], 180)).ShouldBeNull();
        frame.ShareOf(Of(Stars(180, shown: 8, saturated: 8), 180, saturated: 8)).ShouldBeNull();
    }

    /// <summary>
    /// A test frame is long enough for the last of the stars compared to stand 20 above the noise, in whole seconds from 5 s to a minute, and no longer than
    /// the light it is held against.
    /// </summary>
    [Theory]
    [InlineData(180, 400, 9)]
    [InlineData(180, 390, 10)] // 9.2 s
    [InlineData(180, 3000, 5)] // 1.2 s
    [InlineData(1800, 100, 60)] // 360 s
    [InlineData(20, 11, 20)] // 36 s
    [InlineData(2, 100, 2)]
    public void ATestFrameIsAsLongAsTheFieldNeeds(double exposure, double snr, double seconds)
        => Of(Stars(exposure, snr: snr), exposure).TestExposure.ShouldBe(TimeSpan.FromSeconds(seconds));

    /// <summary>It is the last of the thirty compared that has to be found, past the saturated ones: the faint stars after it do not ask for a longer frame.</summary>
    [Fact]
    public void TheFaintestStarComparedSaysHowLong()
    {
        ImagedStar[] stars = [.. Stars(180, saturated: 5).Select(static (star, rank) => star with { SNR = rank < 5 + Starlight.Ranks ? 300f : 12f })];

        Of(stars, 180, saturated: 5).TestExposure.ShouldBe(TimeSpan.FromSeconds(12));
        Of(stars, 180).TestExposure.ShouldBe(TimeSpan.FromSeconds(12), "without a saturated star the thirtieth is asked, which stands as high");
        Of([.. stars.Select(static (star, rank) => rank == 34 ? star with { SNR = 100f } : star)], 180, saturated: 5).TestExposure
            .ShouldBe(TimeSpan.FromSeconds(36), "the thirtieth past the five");
    }

    [Fact]
    public void AFrameThatStatesNoExposureEndsNothing()
    {
        var odd = Of(Stars(10), 0);

        odd.TestExposure.ShouldBe(TimeSpan.Zero);
        odd.ShareOf(Of(Stars(180), 180)).ShouldNotBeNull().ShouldBeGreaterThan(1f);
    }
}
