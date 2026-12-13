using System;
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
    public void AnUndeclaredPeakOfOnePointOhFiveIsLeftAsItIs() => ShouldAgree(Frame(1.05f), 1f);

    [Fact]
    public void AFrameDeclaredUnitReferredAndPeakingAtTwoNineNineFiveIsDividedByItsPeak()
        => ShouldAgree(Frame(2.995f, meta: default(ImageMeta) with { UnitReferred = true }), 2.995f);

    [Fact]
    public void ALabelBelowItsDataDividesBothByTheLabel() => ShouldAgree(Frame(120f, labelMax: 100f), 100f);
}
