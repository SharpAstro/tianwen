using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using Shouldly;
using TianWen.AI.Imaging;
using TianWen.AI.Imaging.Onnx;
using TianWen.Lib.Imaging;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// #1708: the in-house denoiser throws a few bright pixels of a starless plate to its ceiling. This probe runs the shipped
/// <see cref="N2nDenoiser"/> on a real plate exactly as the enhance pipeline hands it over (the plate as it is), lists the
/// channel-pixels it raises by more than 0.1, and for each one reads the mechanism the plan suspects: the pixel's value in
/// the stretched domain the net works in, the net's raw output there (one tile centred on the pixel), and what the
/// inverse stretch makes of it. Beside that it measures how far the denoiser moves every pixel in units of that pixel's own
/// noise (the runner's own calibration, <see cref="N2nLinearRunner.FrameNoise"/>), which is what a guard would bound.
/// Opt-in: <c>TIANWEN_N2N_BRIGHT_FITS</c> names the plate. <c>TIANWEN_N2N_BRIGHT_BOUND=off</c> runs the net without
/// <see cref="N2nLinearRunner.MaxMoveInSigmas"/>, so the moves over 32 times a pixel's noise are the ones the bound would
/// hold (#2652: what a model trained to make no such move would have to learn); unset, the shipped bound is in force.
/// <c>TIANWEN_N2N_BRIGHT_MAP=&lt;stem&gt;</c> also writes every channel-pixel's signed move in its own noise
/// (<c>&lt;stem&gt;_moves.fits</c>) and the noise it was measured in (<c>_sigma.fits</c>), both NaN where nothing was
/// counted, and every pixel's stretched input (<c>_stretched.fits</c>), so where the large moves sit can be read beyond the
/// listed few.
/// </summary>
[Collection("Imaging")]
public class N2nBrightPixelProbe(ITestOutputHelper output)
{
    private const string PathVar = "TIANWEN_N2N_BRIGHT_FITS";
    private const string BoundVar = "TIANWEN_N2N_BRIGHT_BOUND";
    private const string MapVar = "TIANWEN_N2N_BRIGHT_MAP";
    private const float RaisedBy = 0.1f;
    private const int Listed = 12;
    /// <summary>A pixel raised by more than this many times its own noise is listed too, so the mechanism can be read on a
    /// plate where nothing crosses <see cref="RaisedBy"/>.</summary>
    private const double ListedFromSigmas = 32;
    private static readonly double[] Multiples = [3, 4, 6, 8, 12, 16, 24, 32, 64, 128];

    [Fact]
    public async Task ReportPixelsTheDenoiserRaises()
    {
        var path = Environment.GetEnvironmentVariable(PathVar);
        Assert.SkipWhen(string.IsNullOrWhiteSpace(path), $"{PathVar} not set");
        var resolver = new ModelResolver();
        Assert.SkipUnless(resolver.TryResolve(N2nDenoiser.ModelFileName, out var modelPath) && modelPath is not null,
            $"{N2nDenoiser.ModelFileName} not resolvable");

        var ct = TestContext.Current.CancellationToken;
        Image.TryReadFitsFile(path!, out var input).ShouldBeTrueForProbe(output, "could not read the plate");
        if (input is null) return;
        var (channels, width, height) = input.Shape;
        var inv = CultureInfo.InvariantCulture;

        var unbounded = string.Equals(Environment.GetEnvironmentVariable(BoundVar), "off", StringComparison.OrdinalIgnoreCase);
        using var denoiser = new N2nDenoiser(resolver, maxMoveInSigmas: unbounded ? double.PositiveInfinity : N2nLinearRunner.MaxMoveInSigmas);
        output.WriteLine(denoiser.Name);
        var denoised = await denoiser.EnhanceAsync(input, 1.0f, ct);

        var absent = input.AbsentPixels();
        var (stretched, applied, origMin, balances) = ChunkedNafnetRunner.ApplyInputStretch(input, absent);
        var (stretches, calibrations) = N2nLinearRunner.FrameNoise(input, applied, origMin, balances, absent);
        output.WriteLine($"{path}: {width}x{height}x{channels}, peak {input.MaxValue.ToString("G4", inv)}, stretched {applied}");
        if (applied && origMin is not null && balances is not null)
        {
            output.WriteLine("  black points " + string.Join(" / ", origMin.Select(m => m.ToString("G4", inv))) +
                ", balances " + string.Join(" / ", balances.Select(b => b.ToString("G4", inv))));
        }

        // Every channel-pixel's move in units of its own noise, the input's level deciding the noise.
        var above = new long[Multiples.Length];
        var upAbove = new long[Multiples.Length];
        // Where the large moves sit: by the pixel's own stretched input, the top of the stretched range being where the
        // inverse stretch is steep.
        double[] levelEdges = [0.5, 0.9, 0.97, 0.99];
        var byLevel = new long[Multiples.Length, levelEdges.Length + 1];
        long counted = 0;
        var raised = new List<(int C, int X, int Y, float In, float Out, double Sigmas)>();
        var outPeak = 0f;
        // The three maps, only when asked for: on V1045 Ori they are about 380 MB together.
        var mapStem = Environment.GetEnvironmentVariable(MapVar);
        var mapped = !string.IsNullOrWhiteSpace(mapStem);
        var moveMap = new float[channels][,];
        var levelMap = new float[channels][,];
        var sigmaMap = new float[channels][,];
        for (var c = 0; c < channels; c++)
        {
            var src = input.GetChannelSpan(c);
            var dst = denoised.GetChannelSpan(c);
            var str = stretched.GetChannelSpan(c);
            if (mapped)
            {
                moveMap[c] = new float[height, width];
                levelMap[c] = new float[height, width];
                sigmaMap[c] = new float[height, width];
            }
            for (var i = 0; i < src.Length; i++)
            {
                var a = src[i];
                var b = dst[i];
                if (mapped)
                {
                    moveMap[c][i / width, i % width] = float.NaN;
                    levelMap[c][i / width, i % width] = str[i];
                    sigmaMap[c][i / width, i % width] = float.NaN;
                }
                if (!float.IsFinite(a) || !float.IsFinite(b) || (absent is { } ring && ring[i / width, i % width])) continue;
                outPeak = MathF.Max(outPeak, b);
                var sigma = calibrations[c].SigmaAt(a, N2nLinearRunner.MasterPlaneDepth);
                var moved = Math.Abs(b - a) / sigma;
                if (mapped)
                {
                    moveMap[c][i / width, i % width] = (float)((b - a) / sigma);
                    sigmaMap[c][i / width, i % width] = (float)sigma;
                }
                counted++;
                for (var k = 0; k < Multiples.Length; k++)
                {
                    if (moved > Multiples[k])
                    {
                        above[k]++;
                        if (b > a) upAbove[k]++;
                        var bin = 0;
                        while (bin < levelEdges.Length && str[i] >= levelEdges[bin]) bin++;
                        byLevel[k, bin]++;
                    }
                }
                if (b - a > RaisedBy || (b > a && moved > ListedFromSigmas))
                {
                    raised.Add((c, i % width, i / width, a, b, (b - a) / sigma));
                }
            }
        }
        if (mapped)
        {
            foreach (var (suffix, planes) in new[] { ("moves", moveMap), ("stretched", levelMap), ("sigma", sigmaMap) })
            {
                new Image(planes, BitDepth.Float32, 1.0f, 0f, 0f, input.ImageMeta).WriteToFitsFile($"{mapStem}_{suffix}.fits");
            }
            output.WriteLine($"  maps written: {mapStem}_moves.fits, _stretched.fits, _sigma.fits");
        }
        output.WriteLine($"  output peak {outPeak.ToString("G4", inv)}; {raised.Count(r => r.Out - r.In > RaisedBy)} channel-pixels raised by more than {RaisedBy}, " +
            $"{raised.Count} by that or more than {ListedFromSigmas} times their own noise");
        output.WriteLine($"  moved by more than k times the pixel's own noise, of {counted} channel-pixels (raised among them):");
        for (var k = 0; k < Multiples.Length; k++)
        {
            output.WriteLine($"    k {Multiples[k],4}: {above[k],10} ({(above[k] / (double)counted).ToString("E2", inv)}), raised {upAbove[k]}; " +
                $"by stretched input <0.5 / 0.5-0.9 / 0.9-0.97 / 0.97-0.99 / >=0.99: " +
                string.Join(" / ", Enumerable.Range(0, levelEdges.Length + 1).Select(bin => byLevel[k, bin])));
        }

        if (raised.Count == 0) return;
        using var session = new InferenceSession(modelPath);
        var (imageName, planeName, outputName) = OnnxIoNames.ImagePlusPlane(session);
        const int tile = 256;
        output.WriteLine("  c     x     y   linear in -> out   sigmas   stretched in   net raw out   unstretched   inverse slope");
        foreach (var p in raised.OrderByDescending(r => r.Sigmas).Take(Listed))
        {
            var x0 = Math.Clamp(p.X - tile / 2, 0, Math.Max(0, width - tile));
            var y0 = Math.Clamp(p.Y - tile / 2, 0, Math.Max(0, height - tile));
            var chw = new float[channels * tile * tile];
            for (var c = 0; c < channels; c++)
            {
                var plane = stretched.GetChannelSpan(c);
                for (var y = 0; y < tile; y++)
                {
                    var sy = Math.Min(y0 + y, height - 1);
                    for (var x = 0; x < tile; x++)
                    {
                        chw[(c * tile + y) * tile + x] = plane[sy * width + Math.Min(x0 + x, width - 1)];
                    }
                }
            }
            var cond = N2nLinearRunner.ChunkPlane(chw, channels, tile, tile, stretches, calibrations);
            using var result = session.Run(
            [
                NamedOnnxValue.CreateFromTensor(imageName, new DenseTensor<float>(chw.AsMemory(), [1, channels, tile, tile])),
                NamedOnnxValue.CreateFromTensor(planeName, new DenseTensor<float>(cond.AsMemory(), [1, 1, tile, tile])),
            ]);
            var raw = result.First(r => r.Name == outputName).AsTensor<float>().ToDenseTensor().Buffer.Span;
            var at = (p.C * tile + (p.Y - y0)) * tile + (p.X - x0);
            var yIn = chw[at];
            var yOut = raw[at];
            var beta = balances?[p.C] ?? 0.5;
            var min = origMin?[p.C] ?? 0f;
            var unstretched = Image.MidtonesTransferFunction(1.0 - beta, yOut) + min;
            // dx/dy of the inverse stretch at the input's stretched value: what one stretched unit costs in linear units.
            var slope = 1.0 / Image.MidtonesTransferFunctionSlope(beta, Image.MidtonesTransferFunction(1.0 - beta, yIn));
            output.WriteLine(string.Create(inv,
                $"  {p.C} {p.X,5} {p.Y,5}   {p.In,7:F4} -> {p.Out,7:F4}  {p.Sigmas,7:F0}   {yIn,12:F5}   {yOut,11:F5}   {unstretched,11:F4}   {slope,13:F1}"));
        }
    }
}
