using System;
using System.Threading.Tasks;
using Shouldly;
using TianWen.Lib.Imaging;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// #2785: VNG averages every direction whose difference is below a hundredth of full scale, so the noise of a flat sky does not
/// pick one. The stacker demosaics frames in ADU, where a plain 0.01 is nothing: the noise did pick, and red and blue came out noisier
/// than the same frame on [0, 1] gave.
/// </summary>
[Collection("Imaging")]
public sealed class VngFrameScaleTests
{
    private const int Size = 256;
    private const float FullScale = 65535f;

    /// <summary>A frame in ADU and the same frame divided by its full scale are one picture.</summary>
    [Fact]
    public async Task AFrameInAduIsDemosaicedAsTheSameFrameOnTheUnitScale()
    {
        var ct = TestContext.Current.CancellationToken;
        var adu = await Sky(1f).DebayerAsync(DebayerAlgorithm.VNG, cancellationToken: ct);
        var unit = await Sky(FullScale).DebayerAsync(DebayerAlgorithm.VNG, cancellationToken: ct);
        for (var c = 0; c < 3; c++)
        {
            var a = adu.GetChannelSpan(c);
            var u = unit.GetChannelSpan(c);
            var worst = 0f;
            for (var i = 0; i < a.Length; i++)
            {
                worst = Math.Max(worst, MathF.Abs(a[i] - (u[i] * FullScale)));
            }
            worst.ShouldBeLessThan(0.05f, $"channel {c}, in ADU against 100 ADU of noise");
        }
    }

    /// <summary>On a flat sky every direction is averaged: a red or blue pixel filled in at a green site is the mean of two
    /// photosites and at the other colour's of four, which over the mosaic is (1 + 2/2 + 1/4) / 4 of a photosite's variance.</summary>
    [Fact]
    public async Task ASkysNoiseDoesNotPickTheDirection()
    {
        var rgb = await Sky(1f).DebayerAsync(DebayerAlgorithm.VNG, cancellationToken: TestContext.Current.CancellationToken);
        foreach (var (channel, level) in new[] { (0, 3000.0), (2, 5000.0) })
        {
            var data = rgb.GetChannelSpan(channel);
            var (sum, n) = (0.0, 0);
            for (var y = 4; y < Size - 4; y++)
            {
                for (var x = 4; x < Size - 4; x++)
                {
                    var d = data[(y * Size) + x] - level;
                    sum += d * d;
                    n++;
                }
            }
            Math.Sqrt(sum / n).ShouldBe(100.0 * Math.Sqrt(0.5625), 2.0, $"channel {channel}");
        }
    }

    private static Image Sky(float divisor)
    {
        var rng = new Random(21);
        var plane = new float[Size, Size];
        for (var y = 0; y < Size; y++)
        {
            for (var x = 0; x < Size; x++)
            {
                var level = (y & 1) != (x & 1) ? 8000.0 : (y & 1) == 0 ? 3000.0 : 5000.0;
                var noise = Math.Sqrt(-2.0 * Math.Log(1.0 - rng.NextDouble())) * Math.Cos(2.0 * Math.PI * rng.NextDouble());
                plane[y, x] = (float)((level + (100.0 * noise)) / divisor);
            }
        }
        return new Image([plane], BitDepth.Float32, FullScale / divisor, 0f, 0f, new ImageMeta { SensorType = SensorType.RGGB });
    }
}
