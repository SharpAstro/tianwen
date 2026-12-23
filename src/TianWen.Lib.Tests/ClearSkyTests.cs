using System;
using System.Linq;
using Shouldly;
using TianWen.Lib.Devices;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Grading;
using TianWen.Lib.Sequencing;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary><see cref="ClearSky"/>: which of a target's lights a pause for cloud waits to see again.</summary>
public sealed class ClearSkyTests
{
    private const short Gain = 100;
    private const double Exposure = 120;

    /// <summary>A light of 40 stars through a sky that lets <paramref name="through"/> of their light by; its faintest stands <paramref name="snr"/> above the noise.</summary>
    private static Starlight Light(double through, float snr = 400f, int stars = 40)
    {
        var image = new Image([new float[8, 8]], BitDepth.Int16, 65535f, 0f, 0f,
            new ImageMeta("cam", new DateTimeOffset(2026, 12, 9, 0, 0, 0, TimeSpan.Zero), TimeSpan.FromSeconds(Exposure), FrameType.Light, "", 3.76f, 3.76f, 500,
                FocuserPositions.None, Filter.Luminance, 1, 1, float.NaN, SensorType.Monochrome, 0, 0, RowOrder.TopDown, float.NaN, float.NaN));
        var found = Enumerable.Range(0, stars).Select(rank => new ImagedStar(2f, 2.2f, snr, (float)(1e5 * Math.Pow(0.9, rank) * through), 1f, 1f, 0.1f));
        return Starlight.Of(image, new StarList([.. found]), TimeSpan.FromSeconds(Exposure));
    }

    private static FrameMetrics Setting(int filter = 0, short gain = Gain)
        => new(StarCount: 40, MedianHfd: 2f, MedianFwhm: 2.2f, Exposure: TimeSpan.FromSeconds(Exposure), Gain: gain, FilterPosition: filter);

    /// <summary>
    /// Fog that thickens slowly passes each light's own test. Were the newest kept, the run would wait for the thickest of them to come back, and take
    /// that for a clear sky.
    /// </summary>
    [Fact]
    public void FogThatThickensSlowlyIsHeldAgainstTheSkyBeforeIt()
    {
        var sky = new ClearSky();
        foreach (var through in new[] { 0.9, 1.0, 0.9, 0.8, 0.7, 0.6 })
        {
            sky.Add(Setting(), Light(through));
        }

        sky.ShareOf(Setting(), Light(0.4)).ShouldNotBeNull().ShouldBe(0.4f, 0.001f);
    }

    /// <summary>A light on which next to nothing was left is not one to come back to, whatever it was judged.</summary>
    [Fact]
    public void ALightWithoutStarsTakesNoOthersPlace()
    {
        var sky = new ClearSky();
        sky.Add(Setting(), Light(1));

        sky.Add(Setting(), Light(1, stars: 0));

        sky.ShareOf(Setting(), Light(0.5)).ShouldNotBeNull().ShouldBe(0.5f, 0.001f);
    }

    [Fact]
    public void AFirstLightWithoutStarsGivesItsPlaceToTheNext()
    {
        var sky = new ClearSky();
        sky.Add(Setting(), Light(1, stars: 0));

        sky.Add(Setting(), Light(0.8));

        sky.ShareOf(Setting(), Light(0.4)).ShouldNotBeNull().ShouldBe(0.5f, 0.001f);
    }

    /// <summary>Another filter or gain shows other light of the same stars.</summary>
    [Fact]
    public void ALightIsHeldAgainstItsOwnFilterAndGain()
    {
        var sky = new ClearSky();
        sky.Add(Setting(), Light(1));

        sky.ShareOf(Setting(filter: 1), Light(1)).ShouldBeNull();
        sky.ShareOf(Setting(gain: 200), Light(1)).ShouldBeNull();
    }

    [Fact]
    public void TheSkyIsTestedThroughTheFilterInPlace()
    {
        var sky = new ClearSky();
        sky.Add(Setting(filter: 0), Light(1, snr: 1000));
        sky.Add(Setting(filter: 2), Light(1, snr: 100));

        sky.TryGetForTest(2, Gain, out var through, out var clearest).ShouldBeTrue();

        through.ShouldBe(2);
        clearest.ShouldNotBeNull().TestExposure.ShouldBe(TimeSpan.FromSeconds(24));
    }

    /// <summary>A ladder can stand on a filter that has seen no clear sky yet. The wheel turns to the one that says it soonest.</summary>
    [Fact]
    public void AFilterThatSawNoClearSkyIsTestedThroughTheQuickestOther()
    {
        var sky = new ClearSky();
        sky.Add(Setting(filter: 0), Light(1, snr: 100));
        sky.Add(Setting(filter: 1), Light(1, snr: 300));
        sky.Add(Setting(filter: 2, gain: 0), Light(1, snr: 1000));

        sky.TryGetForTest(4, Gain, out var through, out var clearest).ShouldBeTrue();

        through.ShouldBe(1, "slot 2 is quicker, at a gain the camera is not at");
        clearest.ShouldNotBeNull().TestExposure.ShouldBe(TimeSpan.FromSeconds(8));
    }

    [Fact]
    public void WithoutAClearLightThereIsNothingToTestAgainst()
    {
        var sky = new ClearSky();
        sky.TryGetForTest(0, Gain, out _, out _).ShouldBeFalse();

        sky.Add(Setting(gain: 0), Light(1));
        sky.TryGetForTest(0, Gain, out _, out _).ShouldBeFalse("at another gain a star gives another reading");
    }
}
