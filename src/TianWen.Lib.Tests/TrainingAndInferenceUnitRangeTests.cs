using System;
using System.Linq;
using Shouldly;
using TianWen.AI.Imaging;
using TianWen.Lib.Imaging;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// Training and inference put a frame on <c>[0, 1]</c> by ONE rule, <see cref="Image.ModelInputDivisor"/> (#2736): the exporter's
/// <c>ToUnitRange</c> and inference's <c>ScaleFloatValuesToUnit().ScaleFloatValuesIntoModelRange()</c> give the same samples,
/// bit for bit, and the member is the divisor both used.
/// </summary>
public sealed class TrainingAndInferenceUnitRangeTests
{
    private const int Size = 16;

    private static Image Frame(float peak, float? labelMax = null, ImageMeta? meta = null)
    {
        var plane = new float[Size, Size];
        for (var y = 0; y < Size; y++)
        {
            for (var x = 0; x < Size; x++)
            {
                plane[y, x] = peak * (0.1f + (0.9f * ((x * Size) + y) / (Size * Size)));
            }
        }
        plane[3, 5] = peak;
        return new Image([plane], BitDepth.Float32, labelMax ?? peak, 0f, 0f, meta ?? default);
    }

    private static void ShouldAgree(Image frame, float expectedDivisor)
    {
        var divisor = frame.ModelInputDivisor;
        var training = DatasetTileExporter.ToUnitRange(frame);
        var inference = frame.ScaleFloatValuesToUnit().ScaleFloatValuesIntoModelRange();

        divisor.ShouldBe(expectedDivisor);
        var a = training.GetChannelSpan(0);
        var b = inference.GetChannelSpan(0);
        a.Length.ShouldBe(b.Length);
        for (var i = 0; i < a.Length; i++)
        {
            BitConverter.SingleToInt32Bits(a[i]).ShouldBe(BitConverter.SingleToInt32Bits(b[i]), $"sample {i}");
        }

        // And both are the source over the member's divisor, the way each divides.
        var src = frame.GetChannelSpan(0);
        var inv = 1f / divisor;
        for (var i = 0; i < src.Length; i++)
        {
            var expected = divisor == 1f ? src[i] : src[i] * inv;
            BitConverter.SingleToInt32Bits(a[i]).ShouldBe(BitConverter.SingleToInt32Bits(expected), $"sample {i} over the divisor");
        }
    }

    [Fact]
    public void AnAduFrameWithASaturateAbovePeakIsDividedByTheFullScaleNotThePeak()
    {
        var frame = Frame(9000f, meta: default(ImageMeta) with { SensorFullScaleAdu = 16383f });

        ShouldAgree(frame, 16383f);
    }

    [Fact]
    public void AnAduFrameWithNoSaturateIsDividedByItsPeak() => ShouldAgree(Frame(9000f), 9000f);

    [Fact]
    public void AUnitMasterIsPassedThrough() => ShouldAgree(Frame(1f), 1f);

    [Fact]
    public void AnUndeclaredPeakOfOnePointOhFiveIsDividedByItsPeakInTrainingAndAtInference() => ShouldAgree(Frame(1.05f), 1.05f);

    [Fact]
    public void AFrameDeclaredUnitReferredAndPeakingAtTwoNineNineFiveIsDividedByItsPeak()
        => ShouldAgree(Frame(2.995f, meta: default(ImageMeta) with { UnitReferred = true }), 2.995f);

    [Fact]
    public void ALabelBelowItsDataDividesBothByTheLabel() => ShouldAgree(Frame(120f, labelMax: 100f), 100f);

    [Fact]
    public void ADrizzledMasterPeakingAtOnePointOhFiveKeepsTheBytesTheExporterAlwaysWrote()
    {
        var frame = Frame(1.05f);
        var unit = DatasetTileExporter.ToUnitRange(frame);

        // The pre-#2736 rule: max(1, label, data max) = 1.05, and the brightest sample lands exactly at 1.
        unit.GetChannelSpan(0).ToArray().Max().ShouldBe(1f, 1e-6f);
        frame.ModelInputDivisor.ShouldBe(1.05f);
    }

    [Fact]
    public void ANanOrInfPeakIsPassedThroughAtInferenceAndByTheExporter()
    {
        foreach (var label in new[] { float.NaN, float.PositiveInfinity })
        {
            var frame = Frame(9000f, labelMax: label);
            if (!float.IsFinite(frame.MaxValue))
            {
                frame.ModelInputDivisor.ShouldBe(1f);
                frame.ScaleFloatValuesIntoModelRange().ShouldBeSameAs(frame);
            }
        }
    }

    [Fact]
    public void TheWellCoveredPeakIsTheAreasAndNotTheBordersAndIsOneWhereTheFrameNeedsNoDivision()
    {
        var plane = new float[Size, Size];
        for (var y = 0; y < Size; y++)
        {
            for (var x = 0; x < Size; x++)
            {
                plane[y, x] = 1000f;
            }
        }
        plane[0, 0] = 8000f; // the thin border's pixel
        var frame = new Image([plane], BitDepth.Float32, 8000f, 0f, 0f, default);
        var area = new TianWen.Lib.Geometry.PixelRect(2, 2, Size - 4, Size - 4);

        frame.ModelInputDivisor.ShouldBe(8000f);
        frame.ModelInputDivisorWithin(area).ShouldBe(1000f);
        Frame(1f).ModelInputDivisorWithin(area).ShouldBe(1f);
    }

    [Fact]
    public void AWarpedSubWhoseDataExceedsItsLabelGetsATrueLabelAndALabelThatCoversTheDataIsKept()
    {
        var over = Frame(120f, labelMax: 100f);
        var trued = DatasetTileExporter.WithTrueLabel(over);
        trued.MaxValue.ShouldBe(120f);
        trued.ModelInputDivisor.ShouldBe(120f);

        var fine = Frame(90f, labelMax: 100f);
        DatasetTileExporter.WithTrueLabel(fine).ShouldBeSameAs(fine);
    }

    [Fact]
    public void ACrossNightPairDivisorFollowsTheBrighterNight()
    {
        var a = Frame(1f);
        float[][,] Planes(float peak)
        {
            var p = new float[Size, Size];
            p[1, 1] = peak;
            return [p];
        }

        DatasetCrossNightExporter.PairDivisor(a, Planes(0.9f), Planes(1.3f)).ShouldBe(1.3f);
        DatasetCrossNightExporter.PairDivisor(a, Planes(0.9f), Planes(0.8f)).ShouldBe(1f);
        DatasetCrossNightExporter.PairDivisor(Frame(9000f), Planes(8000f), Planes(9500f)).ShouldBe(9500f);
    }
}
