using TianWen.Lib.Astrometry.Catalogs;
using TianWen.Lib.Astrometry.VSOP87;

namespace TianWen.Lib.Astrometry.SOFA;

/// <summary>
/// A body's altitude at the whole hours of one day at one site, each worked out when it is first asked for.
/// </summary>
/// <remarks>
/// Sunrise and every twilight are read off the same hours of the same day (<see cref="SOFAHelpers.RiseSetEventTimes"/>), and a
/// night's window asks for three or more of them. To place the Sun is to sum the Earth's whole series, so once an hour is enough.
/// </remarks>
internal sealed class HourlyAltitudes(CatalogIndex body, double utc1, double utc2, double tt1, double tt2, double latitude, double longitude)
{
    // From the day's start to its end, both included.
    private readonly (double Altitude, double DistanceKM)?[] _hours = new (double, double)?[25];

    /// <summary>Whether these are the altitudes of that body on that day at that site.</summary>
    public bool AreFor(CatalogIndex otherBody, double otherUtc1, double otherUtc2, double otherTt1, double otherTt2, double otherLatitude, double otherLongitude)
        => (body, utc1, utc2, tt1, tt2, latitude, longitude)
            .Equals((otherBody, otherUtc1, otherUtc2, otherTt1, otherTt2, otherLatitude, otherLongitude));

    /// <summary>The body's altitude in degrees and its distance in kilometres, <paramref name="hour"/> hours into the day.</summary>
    public (double Altitude, double DistanceKM) At(int hour)
    {
        if (_hours[hour] is { } known)
        {
            return known;
        }

        VSOP87a.Reduce(body, utc1, utc2 + (hour / 24.0), tt1, tt2 + (hour / 24.0), latitude, longitude, out _, out _, out _, out var altitude, out var distance);
        var placed = (altitude, distance * 0.001);
        _hours[hour] = placed;
        return placed;
    }
}
