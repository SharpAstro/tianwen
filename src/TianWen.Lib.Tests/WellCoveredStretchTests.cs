using System;
using System.Collections.Generic;
using System.Text.Json;
using Shouldly;
using TianWen.AI.Imaging;
using TianWen.AI.Imaging.Onnx;
using TianWen.Lib.Geometry;
using TianWen.Lib.Imaging;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// The owner's rule of 2026-12-07 (<see cref="WellCoveredStretch"/>): a model's stretch statistics read the well-covered
/// area alone when its contract says so, and every covered pixel otherwise, as before.
/// </summary>
public class WellCoveredStretchTests
{
    private const int Size = 96;

    /// <summary>The thin border's width: more than half the crop's 16 px block, so a block that holds it reads thin by its
    /// median (a border of exactly half a block passes, the block's upper median being the full count).</summary>
    private const int Border = 12;

    /// <summary>A sky at 0.01 with a little texture, a thin border 12 px wide whose few frames left it darker (0.004) and
    /// noisier, and one junk pixel there at 0.0001: the minimum, as a border pixel was in 53 of 54 channels measured.</summary>
    private static Image Frame()
    {
        var data = new float[3][,];
        for (var c = 0; c < 3; c++)
        {
            data[c] = new float[Size, Size];
            for (var y = 0; y < Size; y++)
            {
                for (var x = 0; x < Size; x++)
                {
                    var thin = x < Border || y < Border || x >= Size - Border || y >= Size - Border;
                    var wobble = 0.0005f * (((x * 7) + (y * 13) + c) % 5);
                    data[c][y, x] = (thin ? 0.004f : 0.01f) + wobble;
                }
            }
            data[c][2, 3] = 0.0001f;
        }
        return new Image(data, BitDepth.Float32, 1f, 0f, 0f, default);
    }

    /// <summary>Its coverage: 40 frames inside, 3 in the border.</summary>
    private static Image Coverage()
    {
        var counts = new float[Size, Size];
        for (var y = 0; y < Size; y++)
        {
            for (var x = 0; x < Size; x++)
            {
                counts[y, x] = x < Border || y < Border || x >= Size - Border || y >= Size - Border ? 3f : 40f;
            }
        }
        return new Image([counts], BitDepth.Float32, 40f, 0f, 0f, default);
    }

    [Fact]
    public void TheMaskLeavesOutTheRingAndEverythingOutsideTheArea()
    {
        var ring = new BitMatrix(Size, Size);
        ring[50, 50] = true;
        var mask = WellCoveredStretch.Excluding(Size, Size, ring, new PixelRect(16, 16, 64, 64));

        mask.ShouldNotBeNull();
        var m = mask.Value;
        m[0, 0].ShouldBeTrue();
        m[15, 40].ShouldBeTrue();
        m[16, 16].ShouldBeFalse();
        m[79, 79].ShouldBeFalse();
        m[80, 40].ShouldBeTrue();
        m[50, 50].ShouldBeTrue("the ring stays left out inside the area");
        m.PopCount().ShouldBe((Size * Size) - (64 * 64) + 1);
    }

    [Fact]
    public void AWholeFrameAreaIsTheRingAlone()
    {
        var ring = new BitMatrix(Size, Size);
        ring[1, 1] = true;

        var mask = WellCoveredStretch.Excluding(Size, Size, ring, new PixelRect(0, 0, Size, Size));

        mask.ShouldNotBeNull();
        mask.Value.PopCount().ShouldBe(1);
        WellCoveredStretch.Excluding(Size, Size, null, new PixelRect(0, 0, Size, Size)).ShouldBeNull();
    }

    [Fact]
    public void TheAreaIsTheCoveragePlanesCrop()
    {
        var frame = Frame();

        var area = WellCoveredStretch.Area(frame, Coverage());

        area.ShouldBe(frame.CoverageCropRectangle(Coverage()));
        area.X.ShouldBeGreaterThanOrEqualTo(Border);
        area.Right.ShouldBeLessThanOrEqualTo(Size - Border);
    }

    [Fact]
    public void WithTheOptionTheBlackPointIsTheWellCoveredAreasAndWithoutItTheJunkPixels()
    {
        var frame = Frame();
        var absent = frame.AbsentPixels();

        var (offApplied, offMin, _) = ChunkedNafnetRunner.InputStretchParameters(frame, absent, blackPointSigma: null, wellCovered: false);
        var (onApplied, onMin, onBalances) = ChunkedNafnetRunner.InputStretchParameters(frame, absent, blackPointSigma: null, wellCovered: true, Coverage());

        offApplied.ShouldBeTrue();
        onApplied.ShouldBeTrue();
        offMin.ShouldNotBeNull();
        onMin.ShouldNotBeNull();
        onBalances.ShouldNotBeNull();
        for (var c = 0; c < 3; c++)
        {
            offMin[c].ShouldBe(0.0001f, "every covered pixel: the border's junk pixel is the floor");
            onMin[c].ShouldBeGreaterThanOrEqualTo(0.01f, "the well-covered area's own floor");
        }
    }

    [Fact]
    public void OffItIsTheStretchAsItWas()
    {
        var frame = Frame();
        var absent = frame.AbsentPixels();

        var (_, before, beforeBalances) = ChunkedNafnetRunner.InputStretchParameters(frame, absent, blackPointSigma: null);
        var (_, after, afterBalances) = ChunkedNafnetRunner.InputStretchParameters(frame, absent, blackPointSigma: null, wellCovered: false, Coverage());

        after.ShouldBe(before);
        afterBalances.ShouldBe(beforeBalances);
    }

    /// <summary>
    /// The training board's photo beside a truth stretched by a depth and a quantile over the well-covered area (#2870): the
    /// board's steps (the area, the mask, <see cref="Image.TryBoundedSkyNoiseBlackPoint"/>) give the runner's parameters to the
    /// bit. Over the whole frame the same rule goes by the thin border's darker pixels, and its black point lies far lower.
    /// </summary>
    [Fact]
    public void TheBoundedRuleOverTheAreaIsTheRunnersAndOverTheWholeFrameItIsAnother()
    {
        const int size = 224;
        const float sky = 0.05f, sigma = 0.0005f;
        const double depth = 10.5, quantile = 1e-3;
        var rng = new Random(23);
        var data = new float[3][,];
        for (var c = 0; c < 3; c++)
        {
            data[c] = new float[size, size];
        }
        var counts = new float[size, size];
        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                var thin = x < Border || y < Border || x >= size - Border || y >= size - Border;
                counts[y, x] = thin ? 3f : 40f;
                for (var c = 0; c < 3; c++)
                {
                    // Box-Muller: a Gaussian sky, 20 sigma darker in the thin border.
                    var g = Math.Sqrt(-2.0 * Math.Log(1.0 - rng.NextDouble())) * Math.Cos(2.0 * Math.PI * rng.NextDouble());
                    data[c][y, x] = (float)(sky - (thin ? 20.0 * sigma : 0.0) + (sigma * g));
                }
            }
        }
        var frame = new Image(data, BitDepth.Float32, 1f, 0f, 0f, default);
        var coverage = new Image([counts], BitDepth.Float32, 40f, 0f, 0f, default);

        var (applied, min, balances) = ChunkedNafnetRunner.InputStretchParameters(frame, frame.AbsentPixels(), depth, wellCovered: true, coverage,
            blackPointQuantile: quantile);

        applied.ShouldBeTrue();
        min.ShouldNotBeNull();
        balances.ShouldNotBeNull();
        var outside = WellCoveredStretch.Excluding(frame, frame.AbsentPixels(), coverage, WellCoveredStretch.Area(frame, coverage));
        for (var c = 0; c < 3; c++)
        {
            frame.TryBoundedSkyNoiseBlackPoint(c, depth, quantile, outside, out var black, out var medianAbove).ShouldBeTrue();
            black.ShouldBe(min[c]);
            Image.MidtonesBalanceFor(medianAbove, AiNafnetInputs.TargetMedian).ShouldBe(balances[c]);

            frame.TryBoundedSkyNoiseBlackPoint(c, depth, quantile, exclude: null, out var wholeFrame, out _).ShouldBeTrue();
            wholeFrame.ShouldBeLessThan(black - (10f * sigma), $"channel {c}: the border's sky sets the whole frame's black point");
        }
    }

    /// <summary>A flat 0.5 frame with an interior peak of 2 and, in its thin border, one pixel 8 times that.</summary>
    private static Image PeakFrame()
    {
        var plane = new float[Size, Size];
        for (var y = 0; y < Size; y++)
        {
            for (var x = 0; x < Size; x++)
            {
                plane[y, x] = 0.5f;
            }
        }
        plane[50, 50] = 2f;
        plane[3, 3] = 16f;
        return new Image([plane], BitDepth.Float32, 16f, 0f, 0f, default);
    }

    [Fact]
    public void TheUnitRangeOverTheAreaIsTheInteriorPeakAndNotTheBorderPixel()
    {
        var frame = PeakFrame();

        frame.ModelInputDivisor.ShouldBe(16f, "the whole frame's divisor is the border pixel");
        frame.ModelInputDivisorWithin(new PixelRect(Border, Border, Size - (2 * Border), Size - (2 * Border))).ShouldBe(2f);
        frame.ModelInputDivisorWithin(new PixelRect(Border, Border, 20, 20)).ShouldBe(1f, "nothing inside reaches past 1");
    }

    [Fact]
    public void ATileStraddlingTheAreasEdgeIsNotInsideIt()
    {
        var area = new PixelRect(16, 16, 64, 64);

        DatasetDegradationExporter.TileInside(16, 16, 32, area).ShouldBeTrue();
        DatasetDegradationExporter.TileInside(48, 48, 32, area).ShouldBeTrue("its far corner is the area's");
        DatasetDegradationExporter.TileInside(8, 16, 32, area).ShouldBeFalse();
        DatasetDegradationExporter.TileInside(49, 16, 32, area).ShouldBeFalse();
        DatasetDegradationExporter.TileInside(16, 49, 32, area).ShouldBeFalse();
    }

    [Fact]
    public void ARowWithoutTheOptionCarriesNoKeyForItAndOneWithItDoes()
    {
        var row = JsonSerializer.Deserialize("{}", DatasetDegradationJsonContext.Default.DegradationRow).ShouldNotBeNull();

        JsonSerializer.Serialize(row, DatasetDegradationJsonContext.Default.DegradationRow)
            .ShouldNotContain("StretchWellCovered", Case.Insensitive);
        JsonSerializer.Serialize(row with { StretchWellCovered = true }, DatasetDegradationJsonContext.Default.DegradationRow)
            .ShouldContain("StretchWellCovered", Case.Insensitive);
    }

    [Fact]
    public void AnAreaFoundOnTheMasterIsTheOneAPlateIsReadOver()
    {
        var frame = Frame();
        var absent = frame.AbsentPixels();
        var area = new PixelRect(Border, Border, Size - (2 * Border), Size - (2 * Border));

        var (_, byArea, _) = ChunkedNafnetRunner.InputStretchParameters(frame, absent, blackPointSigma: null, wellCovered: true, coverage: null, area);
        var (_, byCoverage, _) = ChunkedNafnetRunner.InputStretchParameters(frame, absent, blackPointSigma: null, wellCovered: true, Coverage());

        byArea.ShouldBe(byCoverage);
    }

    /// <summary>The cell rule <c>WellCoveredCells</c> applies (lifted out as <see cref="DatasetDegradationExporter.CellsInside"/>,
    /// since its cells are the exporter's own private type): a listed cell inside the area is kept, and one whose tile
    /// straddles the edge is dropped with that tile; no list stays no list.</summary>
    [Fact]
    public void AListedCellInsideTheAreaIsKeptAndOneOutsideIsDroppedWithItsTile()
    {
        var area = new PixelRect(16, 16, 512, 512);
        (int X, int Y, int TileSize)[] cells = [(16, 16, 256), (272, 272, 256), (300, 16, 256), (0, 300, 256)];
        HashSet<(int X, int Y)> listed = [(272, 272), (300, 16)];

        var (inside, kept) = DatasetDegradationExporter.CellsInside(area, cells, static c => c, listed);

        inside.ShouldBe([(16, 16, 256), (272, 272, 256)]);
        kept.ShouldNotBeNull().ShouldBe([(272, 272)], ignoreOrder: true);
        DatasetDegradationExporter.CellsInside(area, cells, static c => c, null).Listed.ShouldBeNull();
    }

    /// <summary>A stars pair's stretch (<c>StarsStretch</c>) under the option with the area handed down: a thin border
    /// holding a pixel 8 times the area's peak and a junk pixel at the bottom sets neither side, both sides read over that
    /// one rectangle, and the result is the coverage plane's own, as R10's export takes it from the master.</summary>
    [Fact]
    public void AStarsPairsStretchWithTheAreaHandedDownIsTheCoveragePlanesOnBothSides()
    {
        Image Pair(float level)
        {
            var frame = Frame();
            var data = new float[3][,];
            for (var c = 0; c < 3; c++)
            {
                data[c] = new float[Size, Size];
                var src = frame.GetChannelSpan(c);
                for (var i = 0; i < src.Length; i++)
                {
                    data[c][i / Size, i % Size] = src[i] * level;
                }
                data[c][Size - 4, Size / 2] = 0.08f * level;
            }
            return new Image(data, BitDepth.Float32, 0.08f * level, 0f, 0f, default);
        }
        // In counts (a hundred times the unit frame), so the unit divisor is a peak and not its floor of 1.
        var master = Pair(100f);
        var plate = Pair(97f);
        var area = WellCoveredStretch.Area(master, Coverage());
        var divisor = master.ModelInputDivisorWithin(area);
        var unitPlate = DatasetTileExporter.ToUnitRange(plate, divisor);

        var byArea = DatasetDegradationExporter.StarsStretch("area", master, divisor, unitPlate, fromMaster: true, wellCovered: true, area: area);
        var byCoverage = DatasetDegradationExporter.StarsStretch("coverage", master, divisor, unitPlate, fromMaster: true, wellCovered: true, coverage: Coverage());
        // Without the option the unit range is the whole frame's, as an export without it takes it.
        var everyDivisor = master.ModelInputDivisor;
        var everyPixel = DatasetDegradationExporter.StarsStretch("every", master, everyDivisor, DatasetTileExporter.ToUnitRange(plate, everyDivisor), fromMaster: true);

        divisor.ShouldBeGreaterThan(1f);
        divisor.ShouldBeLessThan(2f, "the area's peak (1.2), not the border pixel's 8");
        byArea.OrigMin.ShouldBe(byCoverage.OrigMin);
        byArea.Balances.ShouldBe(byCoverage.Balances);
        byArea.SkySlopeRatio.ShouldBe(byCoverage.SkySlopeRatio, "the plate's side is read over the same area");
        byArea.OrigMin.ShouldNotBe(everyPixel.OrigMin, "over every pixel the border's junk pixel is the black point");
    }
}
