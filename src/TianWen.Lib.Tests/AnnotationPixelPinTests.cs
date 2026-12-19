using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using Shouldly;
using SharpAstro.Raster;
using TianWen.Lib.Astrometry.Focus;
using TianWen.Lib.Astrometry.PlateSolve;
using TianWen.Lib.Imaging;
using TianWen.Lib.Stat;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// Pins the exact RGBA bytes of the two drawings TianWen.Lib makes through SharpAstro.Raster's <see cref="RgbaImage"/>:
/// the plate-solve annotation's star marks and the focus V-curve chart (#2826). The digests were first taken on
/// SharpAstro.DIR 12.0's RgbaImageRenderer and held unchanged when the drawing moved to SharpAstro.Raster (#2826). They
/// were re-taken once, on SharpAstro.Raster 4.4, whose ellipses follow the pixel-centre rule (SharpAstro/Codecs#132): the
/// detected circle's box became 2r + 1 wide so the circle stays on its star, and the chart's dots became the 4 by 4 discs
/// their box asks for, where the old fill drew 3 by 4; the chart's dots sit on the pixel corner nearest their sample, and the
/// residual line's ends round like the circle's and the cross's centres. A changed digest is a moved pixel: look at the drawing first.
/// Everything is in memory: an opaque flat background (no stretch, no WCS, no catalog, no file), mark positions
/// whose fractions stay well away from .0 and .5 so rounding and truncation cannot flip between platforms.
/// </summary>
public class AnnotationPixelPinTests
{
    private const string AnnotationDigest = "2D20247D86576B7D50F7E8656D05DDD213E4EBB72AB3F7A298AA3C2D380A9699";
    private const string ChartDigest = "8C73BBFADD1B4D9692688DCC5503869E61F06303C4E8C9B3325442256F6D7A35";

    private static readonly RGBAColor32 Background = new(60, 60, 60, 255);

    private static string Digest(RgbaImage renderer) =>
        Convert.ToHexString(SHA256.HashData(renderer.Pixels.AsSpan()));

    /// <summary>Pixels equal to <paramref name="c"/> in every channel, within <paramref name="tol"/>.</summary>
    private static int Count(RgbaImage renderer, RGBAColor32 c, int tol = 0)
    {
        var px = renderer.Pixels.AsSpan();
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
        var renderer = new RgbaImage(400, 300);
        renderer.Clear(Background);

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

    /// <summary>
    /// The detected circle is centred on the pixel its star rounds to, mirror-symmetric about it across and down. Raster
    /// draws an ellipse inscribed in its box, so a box an even number of pixels wide centres it on a pixel corner, half a
    /// pixel up and left of the star.
    /// </summary>
    [Fact]
    public void TheDetectedCircleIsCentredOnItsStarsPixel()
    {
        var renderer = new RgbaImage(80, 80);
        renderer.Clear(Background);
        PlateSolveAnnotator.DrawDetectedMark(renderer, 40.3f, 40.7f); // the pixel (40, 41)

        var green = new RGBAColor32(0, 255, 0, 255);
        var lit = new HashSet<(int X, int Y)>();
        var px = renderer.Pixels.AsSpan();
        for (var y = 0; y < renderer.Height; y++)
        {
            for (var x = 0; x < renderer.Width; x++)
            {
                var i = ((y * renderer.Width) + x) * 4;
                if (px[i] == green.Red && px[i + 1] == green.Green && px[i + 2] == green.Blue && px[i + 3] == green.Alpha)
                {
                    lit.Add((x, y));
                }
            }
        }

        lit.Count.ShouldBeGreaterThan(30, "the circle is drawn");
        lit.Min(p => p.X).ShouldBe(80 - lit.Max(p => p.X), "the circle's columns are centred on the star's column, 40");
        lit.Min(p => p.Y).ShouldBe(82 - lit.Max(p => p.Y), "the circle's rows are centred on the star's row, 41");
        lit.Where(p => !lit.Contains((80 - p.X, p.Y)) || !lit.Contains((p.X, 82 - p.Y)))
            .ShouldBeEmpty("every pixel of the circle has its mirror across the star's column and its row");
    }

    /// <summary>The residual line starts at the pixel the detected circle is centred on, not a pixel up and left of it.</summary>
    [Fact]
    public void TheResidualLineStartsAtTheCircleCentre()
    {
        var renderer = new RgbaImage(120, 120);
        renderer.Clear(Background);
        PlateSolveAnnotator.DrawCatalogMark(renderer, 40.3f, 40.7f, 71.7, 61.4, accepted: true, PlateSolveAnnotator.ResidualBand.Far);

        var width = renderer.Width;
        var px = renderer.Pixels.ToArray();
        bool IsBackground(int x, int y)
        {
            var i = ((y * width) + x) * 4;
            return px[i] == Background.Red && px[i + 1] == Background.Green && px[i + 2] == Background.Blue;
        }

        IsBackground(40, 41).ShouldBeFalse("the line starts on the star's pixel, (40, 41)");
        IsBackground(40, 40).ShouldBeTrue("not a row above it");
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

        var renderer = new RgbaImage(400, 300);
        renderer.Clear(new RGBAColor32(0, 0, 0, 0));
        map.Draw(solution, 4000, 6000, renderer, xMargin: 40, yMargin: 30);

        var orange = new RGBAColor32(0xFF, 0x45, 0x00, 0xFF);
        Count(renderer, orange).ShouldBeGreaterThan(500, "curve, dashed axes and dots");
        Count(renderer, new RGBAColor32(0, 0, 0, 0)).ShouldBeGreaterThan(100_000, "the transparent canvas stays");

        Digest(renderer).ShouldBe(ChartDigest);
    }
}
