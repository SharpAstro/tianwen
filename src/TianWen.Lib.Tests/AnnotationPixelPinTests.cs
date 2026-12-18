using System;
using System.Security.Cryptography;
using DIR.Lib;
using Shouldly;
using TianWen.Lib.Astrometry.Focus;
using TianWen.Lib.Astrometry.PlateSolve;
using TianWen.Lib.Imaging;
using TianWen.Lib.Stat;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// Pins the exact RGBA bytes of the two drawings TianWen.Lib makes through DIR.Lib's <see cref="RgbaImageRenderer"/>:
/// the plate-solve annotation's star marks and the focus V-curve chart (#2826). The digest constants were taken on
/// SharpAstro.DIR 12.0's RgbaImageRenderer and must NOT change when the drawing moves to SharpAstro.Raster: that
/// move is only proved when these same digests still hold.
/// Everything is in memory: an opaque flat background (no stretch, no WCS, no catalog, no file), mark positions
/// whose fractions stay well away from .0 and .5 so rounding and truncation cannot flip between platforms.
/// </summary>
public class AnnotationPixelPinTests
{
    private const string AnnotationDigest = "65F0E599A4822247EB7437DFC1B0F9CE16A56CB83BAA294CFDA5C7982AF1C903";
    private const string ChartDigest = "1E65004E8478020BC55AF91E9B05F129C7BDC6C2F721D3FBEBF437B3FA2E7CA7";

    private static readonly RGBAColor32 Background = new(60, 60, 60, 255);

    private static string Digest(RgbaImageRenderer renderer) =>
        Convert.ToHexString(SHA256.HashData(renderer.Surface.Pixels.AsSpan()));

    /// <summary>Pixels equal to <paramref name="c"/> in every channel, within <paramref name="tol"/>.</summary>
    private static int Count(RgbaImageRenderer renderer, RGBAColor32 c, int tol = 0)
    {
        var px = renderer.Surface.Pixels.AsSpan();
        var n = 0;
        for (var i = 0; i + 3 < px.Length; i += 4)
        {
            if (Math.Abs(px[i] - c.Red) <= tol && Math.Abs(px[i + 1] - c.Green) <= tol
                && Math.Abs(px[i + 2] - c.Blue) <= tol && Math.Abs(px[i + 3] - c.Alpha) <= tol)
            {
                n++;
            }
        }
        return n;
    }

    /// <summary>What a colour of alpha <paramref name="alpha"/> looks like over <see cref="Background"/>.</summary>
    private static RGBAColor32 OverBackground(byte r, byte g, byte b, int alpha) => new(
        (byte)((r * alpha + Background.Red * (255 - alpha)) / 255),
        (byte)((g * alpha + Background.Green * (255 - alpha)) / 255),
        (byte)((b * alpha + Background.Blue * (255 - alpha)) / 255),
        255);

    [Fact]
    public void AnnotationMarksDrawTheSamePixels()
    {
        using var renderer = new RgbaImageRenderer(400, 300);
        renderer.Surface.Clear(Background);

        // Detected circle on its own.
        PlateSolveAnnotator.DrawDetectedMark(renderer, 40.3f, 40.7f);
        // Accepted cross, line within tolerance.
        PlateSolveAnnotator.DrawCatalogMark(renderer, 100.3f, 150.2f, 131.7, 161.4, accepted: true, PlateSolveAnnotator.ResidualBand.Within);
        // Rejected cross, line 1 to 3x tolerance.
        PlateSolveAnnotator.DrawCatalogMark(renderer, 200.3f, 40.2f, 231.7, 81.4, accepted: false, PlateSolveAnnotator.ResidualBand.Close);
        // Rejected cross, line beyond 3x tolerance.
        PlateSolveAnnotator.DrawCatalogMark(renderer, 300.2f, 40.3f, 341.6, 101.7, accepted: false, PlateSolveAnnotator.ResidualBand.Far);
        // One residual of 250 px or more (long diagonal): 380 px across, 160 px down.
        PlateSolveAnnotator.DrawCatalogMark(renderer, 10.3f, 120.2f, 391.6, 281.4, accepted: true, PlateSolveAnnotator.ResidualBand.Far);

        // Floors: a blank or half-drawn picture fails here before the digest is read.
        Count(renderer, new RGBAColor32(0, 255, 0, 255)).ShouldBeGreaterThan(30, "detected circle");
        Count(renderer, new RGBAColor32(0, 255, 255, 255)).ShouldBeGreaterThan(15, "accepted crosses");
        Count(renderer, new RGBAColor32(255, 64, 64, 255)).ShouldBeGreaterThan(15, "rejected crosses");
        Count(renderer, OverBackground(64, 255, 64, 220), 3).ShouldBeGreaterThan(20, "within-tolerance line");
        Count(renderer, OverBackground(255, 220, 0, 220), 3).ShouldBeGreaterThan(30, "close line");
        Count(renderer, OverBackground(255, 64, 64, 220), 3).ShouldBeGreaterThan(300, "far lines");

        Digest(renderer).ShouldBe(AnnotationDigest);
    }

    [Fact]
    public void FocusChartDrawsTheSamePixels()
    {
        var map = new MetricSampleMap(SampleKind.HFD, AggregationMethod.Average);
        foreach (var (pos, hfd) in new (int, float)[] { (4000, 9.4f), (4250, 6.3f), (4500, 3.7f), (4750, 2.4f), (5000, 2.1f), (5250, 2.6f), (5500, 3.9f), (5750, 6.1f), (6000, 9.2f) })
        {
            map.AddSampleAtFocusPosition(pos, hfd).ShouldBeTrue();
        }
        var solution = new FocusSolution(5000.0, 2.0, 600.0, 0.01, 7);

        using var renderer = new RgbaImageRenderer(400, 300);
        renderer.Surface.Clear(new RGBAColor32(0, 0, 0, 0));
        map.Draw(solution, 4000, 6000, renderer, xMargin: 40, yMargin: 30);

        var orange = new RGBAColor32(0xFF, 0x45, 0x00, 0xFF);
        Count(renderer, orange).ShouldBeGreaterThan(500, "curve, dashed axes and dots");
        Count(renderer, new RGBAColor32(0, 0, 0, 0)).ShouldBeGreaterThan(100_000, "the transparent canvas stays");

        Digest(renderer).ShouldBe(ChartDigest);
    }
}
