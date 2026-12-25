using System;
using SharpAstro.Raster;
using Shouldly;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>How far apart two colours look (CIEDE2000), for a set whose colours have to be told apart. 1 is about the least that is seen side by side, 10 is seen at a glance.</summary>
internal static class ColorDistance
{
    public static double Between(RGBAColor32 a, RGBAColor32 b) => Between(LabOf(a), LabOf(b));

    /// <summary>CIE L*a*b* of an sRGB colour under D65, its alpha left out. L* is how light it is, 0 to 100.</summary>
    public static (double L, double A, double B) LabOf(RGBAColor32 color)
    {
        static double Linear(float v) => v <= 0.04045 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);
        static double F(double t) => t > 216.0 / 24389 ? Math.Cbrt(t) : ((24389.0 / 27 * t) + 16) / 116;

        var (r, g, b) = (Linear(color.RedF), Linear(color.GreenF), Linear(color.BlueF));
        var x = F(((0.4124564 * r) + (0.3575761 * g) + (0.1804375 * b)) / 0.95047);
        var y = F((0.2126729 * r) + (0.7151522 * g) + (0.0721750 * b));
        var z = F(((0.0193339 * r) + (0.1191920 * g) + (0.9503041 * b)) / 1.08883);
        return ((116 * y) - 16, 500 * (x - y), 200 * (y - z));
    }

    /// <summary>CIEDE2000 (Sharma, Wu and Dalal, 2005), every weight 1.</summary>
    public static double Between((double L, double A, double B) p, (double L, double A, double B) q)
    {
        static double Hue(double a, double b) => a == 0 && b == 0 ? 0 : ((Math.Atan2(b, a) * 180 / Math.PI) + 360) % 360;
        static double Cos(double degrees) => Math.Cos(degrees * Math.PI / 180);
        static double Chromatic(double c) => Math.Sqrt(Math.Pow(c, 7) / (Math.Pow(c, 7) + Math.Pow(25, 7)));

        var stretch = 1 + (0.5 * (1 - Chromatic((Math.Sqrt((p.A * p.A) + (p.B * p.B)) + Math.Sqrt((q.A * q.A) + (q.B * q.B))) / 2)));
        var (c1, c2) = (Math.Sqrt((p.A * p.A * stretch * stretch) + (p.B * p.B)), Math.Sqrt((q.A * q.A * stretch * stretch) + (q.B * q.B)));
        var (h1, h2) = (Hue(p.A * stretch, p.B), Hue(q.A * stretch, q.B));
        var isGrey = c1 * c2 == 0;
        var turn = isGrey ? 0 : h2 - h1 > 180 ? h2 - h1 - 360 : h2 - h1 < -180 ? h2 - h1 + 360 : h2 - h1;
        var meanHue = isGrey ? h1 + h2 : Math.Abs(h1 - h2) <= 180 ? (h1 + h2) / 2 : (h1 + h2 + (h1 + h2 < 360 ? 360 : -360)) / 2;
        var (meanL, meanC) = ((p.L + q.L) / 2, (c1 + c2) / 2);

        var t = 1 - (0.17 * Cos(meanHue - 30)) + (0.24 * Cos(2 * meanHue)) + (0.32 * Cos((3 * meanHue) + 6)) - (0.20 * Cos((4 * meanHue) - 63));
        var light = (q.L - p.L) / (1 + (0.015 * (meanL - 50) * (meanL - 50) / Math.Sqrt(20 + ((meanL - 50) * (meanL - 50)))));
        var chroma = (c2 - c1) / (1 + (0.045 * meanC));
        var hue = 2 * Math.Sqrt(c1 * c2) * Math.Sin(turn / 2 * Math.PI / 180) / (1 + (0.015 * meanC * t));
        var blue = -2 * Chromatic(meanC) * Math.Sin(60 * Math.Exp(-Math.Pow((meanHue - 275) / 25, 2)) * Math.PI / 180);
        return Math.Sqrt((light * light) + (chroma * chroma) + (hue * hue) + (blue * chroma * hue));
    }
}

/// <summary><see cref="ColorDistance"/> against pairs of the paper's own table.</summary>
public class ColorDistanceTests
{
    [Theory]
    [InlineData(50, 2.6772, -79.7751, 50, 0, -82.7485, 2.0425)]
    [InlineData(50, 2.5, 0, 73, 25, -18, 27.1492)]
    [InlineData(50, 2.5, 0, 61, -5, 29, 22.8977)]
    [InlineData(50, 2.5, 0, 58, 24, 15, 19.4535)]
    public void ItIsThePapersOwn(double l1, double a1, double b1, double l2, double a2, double b2, double expected)
        => ColorDistance.Between((l1, a1, b1), (l2, a2, b2)).ShouldBe(expected, 1e-4);
}
