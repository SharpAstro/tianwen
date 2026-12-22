using System;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using TianWen.Lib.Imaging;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// On demand (TIANWEN_GRAINPROBE_OUT; #1241): what the stacker's own demosaic makes of a colour sensor's noise. Flat sky with
/// white noise on an RGGB mosaic, demosaiced by VNG as a bake before recipe 5 did, written as raw float32 planes (R, G, B of each frame in
/// turn), one file per line of TIANWEN_GRAINPROBE_LEVELS (tab separated: name, frames, sky level R G B, one frame's noise
/// R G B), for a reader that shifts and averages the frames as a stack does and compares the grain with that master's.
/// </summary>
[Collection("Imaging")]
public sealed class SensorGrainProbe(ITestOutputHelper output)
{
    private const int Size = 264, Frames = 192;

    [Fact]
    public async Task TheStackersDemosaicOfASensorsNoise()
    {
        var folder = Environment.GetEnvironmentVariable("TIANWEN_GRAINPROBE_OUT");
        Assert.SkipWhen(folder is null, "TIANWEN_GRAINPROBE_OUT not set");
        var levels = Environment.GetEnvironmentVariable("TIANWEN_GRAINPROBE_LEVELS");
        Assert.SkipWhen(levels is null, "TIANWEN_GRAINPROBE_LEVELS not set");
        var index = 0;
        foreach (var line in await File.ReadAllLinesAsync(levels, TestContext.Current.CancellationToken))
        {
            // With no noise floor, so the noise picks VNG's directions, as in every master baked before recipe 5 (#2785).
            // TIANWEN_GRAINPROBE_FLOOR=1 demosaics the same frames as a bake does today, a hundredth of full scale under the thresholds.
            var floor = Environment.GetEnvironmentVariable("TIANWEN_GRAINPROBE_FLOOR") == "1";
            var v = Array.ConvertAll(line.Split('\t')[2..], t => double.Parse(t, CultureInfo.InvariantCulture));
            var path = Path.Combine(folder, string.Create(CultureInfo.InvariantCulture, $"sensor-{(floor ? "floor" : "photo")}{index++}-{Size}x{Size}x3x{Frames}.f32"));
            await using var file = File.Create(path);
            for (var frame = 0; frame < Frames; frame++)
            {
                var rng = new Random(1000 + frame);
                var mosaic = new float[Size, Size];
                for (var y = 0; y < Size; y++)
                {
                    for (var x = 0; x < Size; x++)
                    {
                        // RGGB: red on the even row and column, blue on the odd ones, green on the rest.
                        var c = (y & 1) == (x & 1) ? ((y & 1) == 0 ? 0 : 2) : 1;
                        mosaic[y, x] = (float)(v[c] + (v[3 + c] * Math.Sqrt(-2.0 * Math.Log(1.0 - rng.NextDouble())) * Math.Cos(2.0 * Math.PI * rng.NextDouble())));
                    }
                }
                var raw = new Image([mosaic], BitDepth.Float32, ushort.MaxValue, 0f, 0f, new ImageMeta { SensorType = SensorType.RGGB });
                var colour = floor
                    ? await raw.DebayerAsync(DebayerAlgorithm.VNG, cancellationToken: TestContext.Current.CancellationToken)
                    : raw.DebayerVNG(1f, noiseFloor: 0f, TestContext.Current.CancellationToken);
                Assert.Equal(3, colour.ChannelCount);
                for (var c = 0; c < 3; c++)
                {
                    file.Write(MemoryMarshal.AsBytes(colour.GetChannelSpan(c)));
                }
            }
            output.WriteLine(path);
        }
    }
}
