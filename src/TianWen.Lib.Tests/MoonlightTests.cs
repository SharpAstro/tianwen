using System;
using Shouldly;
using TianWen.Lib.Astrometry;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>The scattered moonlight of a clear sky (Krisciunas and Schaefer 1991), which the grading tells from a cloud's light.</summary>
public class MoonlightTests
{
    private const double Up = 45;
    private const double Away = 60;
    private const double Altitude = 60;

    /// <summary>
    /// A full Moon takes a dark site's 21.9 magnitudes to between 18 and 19 well away from it, a quarter Moon to about 21: the figures an observer knows, and
    /// what makes a clear sky read as many times its night's darkest.
    /// </summary>
    [Theory]
    [InlineData(45, 1.0, 60, 18.5)]
    [InlineData(60, 1.0, 90, 18.8)]
    [InlineData(45, 0.9, 60, 19.4)]
    [InlineData(30, 0.5, 90, 21.0)]
    public void AMoonBrightensADarkSkyAsAnObserverKnowsIt(double moonAltitude, double illumination, double separation, double expectedMagnitude)
    {
        var sky = SimulatedNights.Nanolamberts(21.9) + Moonlight.SkyNl(moonAltitude, illumination, separation, Altitude);

        ((20.7233 - Math.Log(sky / 34.08)) / 0.92104).ShouldBe(expectedMagnitude, 0.1);
    }

    [Fact]
    public void AMoonThatIsDownOrOfWhichTheFrameDoesNotSayAddsNothing()
    {
        Moonlight.SkyNl(0, 1, Away, Altitude).ShouldBe(0);
        Moonlight.SkyNl(-12, 1, Away, Altitude).ShouldBe(0);
        Moonlight.SkyNl(double.NaN, 1, Away, Altitude).ShouldBe(0);
        Moonlight.SkyNl(Up, double.NaN, Away, Altitude).ShouldBe(0);
        Moonlight.SkyNl(Up, 1, double.NaN, Altitude).ShouldBe(0);
        Moonlight.SkyNl(Up, 1, Away, double.NaN).ShouldBe(Moonlight.SkyNl(Up, 1, Away, 50), "a target whose altitude is not known is read at 50 degrees");
    }

    [Fact]
    public void MoreMoonCloserToItAndMoreAirAllAddLight()
    {
        var there = Moonlight.SkyNl(Up, 0.8, Away, Altitude);

        Moonlight.SkyNl(Up, 0.9, Away, Altitude).ShouldBeGreaterThan(there, "a fuller Moon");
        Moonlight.SkyNl(Up + 20, 0.8, Away, Altitude).ShouldBeGreaterThan(there, "a higher Moon");
        Moonlight.SkyNl(Up, 0.8, Away - 30, Altitude).ShouldBeGreaterThan(there, "a target closer to it");
        Moonlight.SkyNl(Up, 0.8, Away, Altitude - 25).ShouldBeGreaterThan(there, "a lower target, through more air");
        Moonlight.SkyNl(Up, 0.8, Away, Altitude, Moonlight.HazyAir).ShouldBeGreaterThan(there, "haze scatters more of it");
        Moonlight.SkyNl(3, 0.8, Away, Altitude, Moonlight.HazyAir).ShouldBeLessThan(Moonlight.SkyNl(3, 0.8, Away, Altitude),
            "a Moon at the horizon shines through so much of the haze that less of its light arrives");
        Moonlight.SkyNl(Up, 0.8, 2, Altitude).ShouldBe(Moonlight.SkyNl(Up, 0.8, 10, Altitude), "the model ends at 10 degrees from the Moon");
    }
}
