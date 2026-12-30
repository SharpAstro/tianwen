using System;
using TianWen.Lib.Astrometry;

namespace TianWen.Lib.Tests;

/// <summary>A lens and a sensor of <paramref name="side"/> by as many pixels of 3.76 um: a place that the lens draws at r from the middle lies at r (1 + bend r^2), r in half sides.</summary>
internal sealed class LensCamera(double focalLength, double bend, int side)
{
    private readonly double _middle = (side - 1) / 2.0;

    public double DegreesPerPixel { get; } = double.RadiansToDegrees(0.00376 / focalLength);

    public WCS Pointed(double ra, double dec, double turned, bool mirrored)
    {
        var (sin, cos) = Math.SinCos(turned);
        var parity = mirrored ? -1 : 1;
        var wcs = new WCS(ra, dec)
        {
            CRPix1 = _middle, CRPix2 = _middle,
            CD1_1 = -DegreesPerPixel * cos * parity, CD1_2 = DegreesPerPixel * sin, CD2_1 = DegreesPerPixel * sin * parity, CD2_2 = DegreesPerPixel * cos,
        };
        if (bend == 0)
        {
            return wcs;
        }
        var k = bend / (side * (double)side / 4.0);
        var (a, b) = (new double[4, 4], new double[4, 4]);
        (a[3, 0], a[1, 2], b[0, 3], b[2, 1]) = (k, k, k, k);
        return wcs with { SipA = a, SipB = b, SipOrder = 3 };
    }

    /// <summary>
    /// How bright a star is at a place of a light beside one in its middle, once a flat has made the sky even: where the lens draws the sky smaller a pixel sees more of it, and the flat takes that
    /// off, stars and all.
    /// </summary>
    public double AfterItsFlat(double x, double y)
    {
        var r2 = (((x - _middle) * (x - _middle)) + ((y - _middle) * (y - _middle))) / (side * (double)side / 4.0);
        return 1 / ((1 + (bend * r2)) * (1 + (3 * bend * r2)));
    }

    /// <summary>Where a light has a place of the sky, to the last digit: the inverse of <see cref="WCS.PixelToSky"/>.</summary>
    public (double X, double Y)? Drawn(WCS light, double ra, double dec)
    {
        if ((light with { SipA = null, SipB = null, SipOrder = 0 }).SkyToPixel(ra, dec) is not { } straight)
        {
            return null;
        }
        var (u, v) = (straight.X - _middle, straight.Y - _middle);
        var (x, y) = (u, v);
        for (var round = 0; round < 30; round++)
        {
            var farther = 1 + (bend * ((x * x) + (y * y)) / (side * (double)side / 4.0));
            (x, y) = (u / farther, v / farther);
        }
        return (x + _middle, y + _middle);
    }
}
