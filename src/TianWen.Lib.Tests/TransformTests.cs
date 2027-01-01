using TianWen.Lib.Astrometry.SOFA;
using TianWen.Lib.Devices;
using Shouldly;
using System;
using System.Collections.Generic;
using System.Globalization;
using Xunit;


namespace TianWen.Lib.Tests;

[Collection("Astrometry")]
public class TransformTests
{
    [Theory]
    [InlineData("2022-11-06T09:11:14.6430197+11:00", EventType.SunRiseSunset, -37.884546970458274d, 145.1663117892053d, 110, false, 1, 1, 2, "06:07:00", "19:59:00")]
    [InlineData("2012-01-13T00:00:00-05:00", EventType.MoonRiseMoonSet, 75d, -75d, 100, true, 1, 1, 15, "22:41:40", "09:33:00")]
    [InlineData("2012-01-14T00:00:00-05:00", EventType.MoonRiseMoonSet, 75d, -75d, 100, true, 0, 1, 15, "09:00:00")]
    [InlineData("2022-12-03T00:00:00+11:00", EventType.MoonRiseMoonSet, -37.88444444444444, 145.16583333333335, 120, true, 1, 1, 5, "15:36:00", "02:57:08.5871021")]
    [InlineData("2022-12-01T00:00:00+11:00", EventType.SunRiseSunset, -37.8845, 145.1663, 100, false, 1, 1, 1, "05:51:00", "20:25:00")]
    [InlineData("2022-11-06T00:00:00+11:00", EventType.AstronomicalTwilight, -37.8845, 145.1663, 120, false, 1, 1, 1, "04:27:00", "21:40:00")]
    [InlineData("2022-12-01T00:00:00+11:00", EventType.AstronomicalTwilight, -37.8845, 145.1663, 120, false, 1, 1, 1, "04:00:00", "22:17:00")]
    [InlineData("2022-12-01T23:59:59+11:00", EventType.AstronomicalTwilight, -37.8845, 145.1663, 120, false, 1, 1, 1, "04:00:00", "22:17:00")]
    [InlineData("2022-12-01T00:00:00+1:00", EventType.AstronomicalTwilight, 51.395, 8.064, 400, false, 1, 1, 3, "06:09:00", "18:23:00")]
    [InlineData("2022-12-21T00:00:00+1:00", EventType.AstronomicalTwilight, 51.395, 8.064, 400, false, 1, 1, 3, "06:26:14", "18:25:00")]
    [InlineData("2022-12-01T23:59:59+1:00", EventType.AstronomicalTwilight, 51.395, 8.064, 400, false, 1, 1, 3, "06:09:00", "18:23:00")]
    public void GivenDateEventPositionAndOffsetWhenCalcRiseAndSetTimesTheyAreReturned(string dtoStr, EventType eventType, double lat, double @long, double elevation, bool expAbove, int expRise, int expSet, double accuracy, params string[] dateTimeStrs)
    {
        var dto = DateTimeOffset.Parse(dtoStr, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);

        bool actualAboveHorizon;
        IReadOnlyList<TimeSpan> actualRiseEvents;
        IReadOnlyList<TimeSpan> actualSetEvents;
        var transform = new Transform(SystemTimeProvider.Instance)
        {
            SiteLatitude = lat,
            SiteLongitude = @long,
            SiteElevation = elevation,
            SitePressure = 1024,
            SiteTemperature = 20,
            Refraction = true,
            DateTimeOffset = dto - dto.TimeOfDay
        };

        (actualAboveHorizon, actualRiseEvents, actualSetEvents) = transform.EventTimes(eventType);

        transform.DateTime.ShouldBe(transform.DateTimeOffset.UtcDateTime);
        actualAboveHorizon.ShouldBe(expAbove);
        actualRiseEvents.Count.ShouldBe(expRise);
        actualSetEvents.Count.ShouldBe(expSet);

        int idx = 0;

        for (var i = 0; i < expRise; i++)
        {
            var expHours = TimeSpan.ParseExact(dateTimeStrs[idx++], "c", CultureInfo.InvariantCulture);

            actualRiseEvents[i].ShouldBeInRange(expHours - TimeSpan.FromMinutes(accuracy), expHours + TimeSpan.FromMinutes(accuracy));
        }

        for (var i = 0; i < expSet; i++)
        {
            var expHours = TimeSpan.ParseExact(dateTimeStrs[idx++], "c", CultureInfo.InvariantCulture);

            actualSetEvents[i].ShouldBeInRange(expHours - TimeSpan.FromMinutes(accuracy), expHours + TimeSpan.FromMinutes(accuracy));
        }
    }

    /// <summary>
    /// A transform keeps the altitudes it worked out for the last two days, since a night's window and its twilights ask for
    /// them in turn. Whatever it was asked before, it answers as a new one does.
    /// </summary>
    [Fact]
    public void GivenOtherDaysAndEventsAskedBeforeWhenAskedForEventTimesThenTheyAreThoseOfANewTransform()
    {
        static Transform At(double latitude, DateTimeOffset day) => new Transform(SystemTimeProvider.Instance)
        {
            SiteLatitude = latitude,
            SiteLongitude = 18.96,
            SiteElevation = 100,
            SiteTemperature = 5,
            DateTimeOffset = day
        };

        var day = new DateTimeOffset(2026, 12, 31, 0, 0, 0, TimeSpan.FromHours(1));
        var asked = At(47.5, day);
        foreach (var latitude in (double[])[47.5, 69.65, 47.5])
        {
            foreach (var after in (int[])[0, 1, 0, 2, 1])
            {
                foreach (var eventType in (EventType[])[EventType.SunRiseSunset, EventType.AstronomicalTwilight, EventType.MoonRiseMoonSet, EventType.CivilTwilight, EventType.JupiterRiseSet])
                {
                    asked.SiteLatitude = latitude;
                    asked.DateTimeOffset = day.AddDays(after);

                    var (aboveHorizon, rises, sets) = asked.EventTimes(eventType);
                    var (expectedAboveHorizon, expectedRises, expectedSets) = At(latitude, day.AddDays(after)).EventTimes(eventType);

                    var which = $"{eventType} {after} days on, at {latitude}";
                    aboveHorizon.ShouldBe(expectedAboveHorizon, which);
                    rises.ShouldBe(expectedRises, which);
                    sets.ShouldBe(expectedSets, which);
                }
            }
        }
    }

    [Theory]
    [InlineData(10.7382722222222, -59.8841527777778, 2459885.98737d, 145.1663117892053d, -37.884546970458274d, 120, 9.41563888888889d, 169.50725d, 10.752333552022904d, -59.99747614464261d)]
    public void GivenJ2000CoordsAndLocationWhenTransformingThenAltAzAndTopocentricIsReturned(double ra2000, double dec2000, double julianUTC, double @long, double lat, double elevation, double expAlt, double expAz, double expRaTopo, double expDecTopo)
    {
        // given
        var transform = new Transform(SystemTimeProvider.Instance)
        {
            SiteLatitude = lat,
            SiteLongitude = @long,
            SiteElevation = elevation,
            JulianDateUTC = julianUTC
        };
        transform.SetJ2000(ra2000, dec2000);

        // when/then
        transform.ElevationTopocentric.ShouldBeInRange(expAlt - 0.2, expAlt + 0.2);
        transform.AzimuthTopocentric.ShouldBeInRange(expAz - 0.2, expAz + 0.2);
        transform.RATopocentric.ShouldBeInRange(expRaTopo - 0.2, expRaTopo + 0.2);
        transform.DECTopocentric.ShouldBeInRange(expDecTopo - 0.2, expDecTopo + 0.2);
    }

    [Theory]
    [InlineData("2021-11-28T12:37:30.8322741+11:00", 145.1663117892053d, 15.781732997527493d)]
    [InlineData("2021-11-28T11:37:30.8322741+10:00", 145.1663117892053d, 15.781732997527493d)]
    [InlineData("2024-10-29T20:04:00.0000000+11:00", 145.1663117892053d, 21.2901893215026d)]
    [InlineData("1998-08-10T23:10:00.0000000Z", 1.916666666d, 20.576062887455556d)]
    public void GivenLocalDateTimeAndSiteLongitudeWhenSiderealTimeThenItIsReturnedFrom0To24h(string utc, double @long, double expected)
    {
        // given
        var dto = DateTimeOffset.ParseExact(utc, "o", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);
        var transform = new Transform(new FakeTimeProviderWrapper(dto)) { SiteLongitude = @long };

        // when / then
        transform.LocalSiderealTime.ShouldBeInRange(expected - 0.01, expected + 0.01);
    }
}
