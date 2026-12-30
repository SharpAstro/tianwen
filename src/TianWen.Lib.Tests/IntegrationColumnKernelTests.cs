using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using Shouldly;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Stacking;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// #2735, the integration column kernel: <see cref="Integrator"/> and <see cref="StreamingIntegrator"/> differ only in where
/// a column's samples come from, so the same frames through both must give the same master, rejection map, coverage and
/// standard-error planes bit for bit. Each case prints the SHA-256 of every plane so a refactor can be compared with the
/// digests of the code before it.
/// </summary>
public class IntegrationColumnKernelTests(ITestOutputHelper output)
{
    // 70 rows: one full strip of 64 and a partial one of 6. 40 columns, 11 frames: not a multiple of Vector<float>.Count.
    private const int Width = 40;
    private const int Height = 70;
    private const int FrameCount = 11;

    public static IEnumerable<object[]> Cases()
    {
        foreach (var channels in new[] { 1, 3 })
        {
            foreach (var normalise in new[] { false, true })
            {
                foreach (var rejector in new[] { "none", "sigma", "winsorized", "linearfit", "minmax", "percentile" })
                {
                    yield return [channels, normalise, rejector];
                }
            }
        }
    }

    private static IPixelRejector? RejectorOf(string name) => name switch
    {
        "none" => null,
        "sigma" => new SigmaClipRejector(),
        "winsorized" => new WinsorizedSigmaClipRejector(),
        "linearfit" => new LinearFitClipRejector(),
        "minmax" => new MinMaxClipRejector(),
        "percentile" => new PercentileClipRejector(),
        _ => throw new ArgumentOutOfRangeException(nameof(name)),
    };

    /// <summary>Frames over one sky that drifts between them, noisy, with outliers, and NaN margins of a different depth on each.</summary>
    internal static List<Image> BuildFrames(int channels, int seed = 2735)
    {
        var rng = new Random(seed);
        var frames = new List<Image>(FrameCount);
        for (var f = 0; f < FrameCount; f++)
        {
            var planes = new float[channels][,];
            var sky = 0.10f + (0.013f * f);
            var gradient = 0.0004f * (f - (FrameCount / 2));
            var leftMargin = (f % 4) * 3;
            var bottomMargin = (f % 3) * 2;
            for (var c = 0; c < channels; c++)
            {
                var plane = new float[Height, Width];
                for (var y = 0; y < Height; y++)
                {
                    for (var x = 0; x < Width; x++)
                    {
                        if (x < leftMargin || y >= Height - bottomMargin)
                        {
                            plane[y, x] = float.NaN;
                            continue;
                        }
                        var v = sky + (0.05f * c) + (gradient * x) + (0.02f * (float)((rng.NextDouble() * 2) - 1));
                        if (rng.Next(0, 97) == 0)
                        {
                            v += 0.5f;
                        }
                        plane[y, x] = v;
                    }
                }
                planes[c] = plane;
            }
            frames.Add(new Image(planes, BitDepth.Float32, 1f, 0f, 0f, new ImageMeta()));
        }
        return frames;
    }

    private static List<StagedAlignedFrame> Stage(IReadOnlyList<Image> images, bool normalise, bool withDrift = true)
    {
        var staged = new List<StagedAlignedFrame>(images.Count);
        using var drift = new FrameDrift.Reader();
        foreach (var image in images)
        {
            float[]? floor = null;
            float[]? median = null;
            float[]? scale = null;
            if (normalise)
            {
                var stats = Normalizer.ComputeStats(image);
                floor = stats.PerChannelFloor;
                median = stats.PerChannelMedian;
                scale = Normalizer.ComputeScales(stats, new IntegrationOptions().NormalizationTarget);
            }
            staged.Add(new StagedAlignedFrame(StreamingFrameReader.InMemoryOnly(image), image.ImageMeta, image.MaxValue, image.Pedestal, floor, median)
            {
                Sky = withDrift ? drift.Read(image, floor, scale) : null,
            });
        }
        return staged;
    }

    private static byte[] BytesOf(Image image)
    {
        var (channels, width, height) = image.Shape;
        var bytes = new byte[channels * width * height * sizeof(int)];
        var at = 0;
        for (var c = 0; c < channels; c++)
        {
            var plane = image.GetChannelArray(c);
            for (var y = 0; y < height; y++)
            {
                for (var x = 0; x < width; x++)
                {
                    BitConverter.TryWriteBytes(bytes.AsSpan(at, sizeof(int)), BitConverter.SingleToInt32Bits(plane[y, x]));
                    at += sizeof(int);
                }
            }
        }
        return bytes;
    }

    private static string Digest(Image? image) => image is null ? "null" : Convert.ToHexString(SHA256.HashData(BytesOf(image)));

    private string Report(string label, IntegrationResult r)
    {
        var line = $"{label} master={Digest(r.Master)} rejection={Digest(r.RejectionMap)} coverage={Digest(r.Coverage)} standardError={Digest(r.StandardError)} " +
                   $"total={r.TotalRejections}";
        output.WriteLine(line);
        return line;
    }

    private static void ShouldBeBitIdentical(Image? a, Image? b, string what)
    {
        if (a is null || b is null)
        {
            (a is null).ShouldBe(b is null, what + " presence");
            return;
        }
        a.Shape.ShouldBe(b.Shape, what + " shape");
        BytesOf(a).AsSpan().SequenceEqual(BytesOf(b)).ShouldBeTrue(what + " differs");
    }

    /// <summary>
    /// A hand-built column (finite samples, a NaN, an outlier, each frame with its own floor and scale) through the kernel
    /// gives the value, the rejected count and the standard error both integrators wrote at that pixel.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AHandBuiltColumnGivesWhatBothIntegratorsWroteAtThatPixel(bool withRejector)
    {
        const int row = 5, col = 7;
        float[] samples = [0.20f, 0.22f, 0.19f, float.NaN, 0.21f, 0.95f, 0.18f, 0.23f, 0.20f, 0.21f, float.NaN];
        var images = BuildFrames(1);
        for (var f = 0; f < FrameCount; f++)
        {
            images[f].GetChannelArray(0)[row, col] = samples[f];
        }
        var rejector = withRejector ? new SigmaClipRejector(LowSigma: 2f, HighSigma: 2f) : null;
        var options = new IntegrationOptions(Rejector: rejector, ApplyNormalization: true);

        var inMemory = Integrator.Integrate(images, options);
        var staged = Stage(images, true);
        IntegrationResult streamed;
        try
        {
            streamed = StreamingIntegrator.Integrate(staged, options);
        }
        finally
        {
            foreach (var s in staged)
            {
                s.Dispose();
            }
        }

        // The column's floor, scale and drift, measured as both integrators measure them.
        var min = new float[FrameCount];
        var scale = new float[FrameCount];
        var skies = new List<SkyReading?>();
        using var reader = new FrameDrift.Reader();
        for (var f = 0; f < FrameCount; f++)
        {
            var stats = Normalizer.ComputeStats(images[f]);
            min[f] = stats.PerChannelFloor[0];
            scale[f] = Normalizer.ComputeScale(stats.PerChannelMedian[0], min[f], options.NormalizationTarget);
            skies.Add(reader.Read(images[f], stats.PerChannelFloor, Normalizer.ComputeScales(stats, options.NormalizationTarget)));
        }
        var drift = FrameDrift.From(skies, Width, Height, rejector).ShouldNotBeNull();
        var driftRow = new float[drift.RowLength];
        drift.Row(0, row, driftRow);

        var settings = new IntegrationColumnKernel.Settings(FrameCount, Width, rejector, new MeanCombiner(), drift);
        var value = IntegrationColumnKernel.Column(new HandColumn(samples), 0, row, col, settings, min, scale,
            new float[FrameCount], new float[FrameCount], driftRow,
            out var finite, out var kept, out var standardError);

        finite.ShouldBe(FrameCount - 2);
        if (withRejector)
        {
            kept.ShouldBeLessThan(finite, "the outlier is rejected");
        }
        else
        {
            kept.ShouldBe(FrameCount);
        }
        foreach (var result in new[] { inMemory, streamed })
        {
            BitConverter.SingleToInt32Bits(result.Master.GetChannelArray(0)[row, col]).ShouldBe(BitConverter.SingleToInt32Bits(value));
            BitConverter.SingleToInt32Bits(result.StandardError.ShouldNotBeNull().GetChannelArray(0)[row, col])
                .ShouldBe(BitConverter.SingleToInt32Bits(standardError));
            BitConverter.SingleToInt32Bits(result.RejectionMap.ShouldNotBeNull().GetChannelArray(0)[row, col])
                .ShouldBe(BitConverter.SingleToInt32Bits(rejector is null ? 0f : (FrameCount - kept) / (float)FrameCount));
        }
    }

    /// <summary>
    /// Frames that carry no drift blocks leave the kernel's drift null, so the standard error comes from the plain scatter
    /// (<c>StandardErrorPlane.Of</c>): a hand-built column through the kernel with no drift gives, bit for bit, what the
    /// streaming integrator wrote at that pixel.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AColumnWithNoDriftGivesWhatTheStreamingIntegratorWroteAtThatPixel(bool withRejector)
    {
        const int row = 5, col = 7;
        float[] samples = [0.20f, 0.22f, 0.19f, float.NaN, 0.21f, 0.95f, 0.18f, 0.23f, 0.20f, 0.21f, float.NaN];
        var images = BuildFrames(1);
        for (var f = 0; f < FrameCount; f++)
        {
            images[f].GetChannelArray(0)[row, col] = samples[f];
        }
        var rejector = withRejector ? new SigmaClipRejector(LowSigma: 2f, HighSigma: 2f) : null;
        var options = new IntegrationOptions(Rejector: rejector, ApplyNormalization: true);

        var staged = Stage(images, true, withDrift: false);
        IntegrationResult streamed;
        try
        {
            streamed = StreamingIntegrator.Integrate(staged, options);
        }
        finally
        {
            foreach (var s in staged)
            {
                s.Dispose();
            }
        }

        var min = new float[FrameCount];
        var scale = new float[FrameCount];
        for (var f = 0; f < FrameCount; f++)
        {
            var stats = Normalizer.ComputeStats(images[f]);
            min[f] = stats.PerChannelFloor[0];
            scale[f] = Normalizer.ComputeScale(stats.PerChannelMedian[0], min[f], options.NormalizationTarget);
        }

        var settings = new IntegrationColumnKernel.Settings(FrameCount, Width, rejector, new MeanCombiner(), null);
        var value = IntegrationColumnKernel.Column(new HandColumn(samples), 0, row, col, settings, min, scale,
            new float[FrameCount], new float[FrameCount], [],
            out _, out var kept, out var standardError);

        standardError.ShouldBeGreaterThan(0f);
        BitConverter.SingleToInt32Bits(streamed.Master.GetChannelArray(0)[row, col]).ShouldBe(BitConverter.SingleToInt32Bits(value));
        BitConverter.SingleToInt32Bits(streamed.StandardError.ShouldNotBeNull().GetChannelArray(0)[row, col])
            .ShouldBe(BitConverter.SingleToInt32Bits(standardError));
        BitConverter.SingleToInt32Bits(streamed.RejectionMap.ShouldNotBeNull().GetChannelArray(0)[row, col])
            .ShouldBe(BitConverter.SingleToInt32Bits(rejector is null ? 0f : (FrameCount - kept) / (float)FrameCount));
    }

    private readonly struct HandColumn(float[] samples) : IColumnSamples
    {
        public float Sample(int frame, int row, int col) => samples[frame];

        public ReadOnlySpan<float> Row(int frame, int row) => throw new NotSupportedException("it is one column");
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void TheTwoIntegratorsGiveBitIdenticalPlanes(int channels, bool normalise, string rejectorName)
    {
        var label = $"case channels={channels} normalise={normalise} rejector={rejectorName}";
        var options = new IntegrationOptions(Rejector: RejectorOf(rejectorName), ApplyNormalization: normalise);
        var images = BuildFrames(channels);

        var inMemory = Integrator.Integrate(images, options);
        Report(label + " integrator", inMemory);

        var staged = Stage(images, normalise);
        IntegrationResult streamed;
        try
        {
            streamed = StreamingIntegrator.Integrate(staged, options);
        }
        finally
        {
            foreach (var s in staged)
            {
                s.Dispose();
            }
        }
        Report(label + " streaming", streamed);

        inMemory.StandardError.ShouldNotBeNull();
        inMemory.Coverage.ShouldNotBeNull();
        inMemory.TotalRejections.ShouldBe(streamed.TotalRejections);
        ShouldBeBitIdentical(inMemory.Master, streamed.Master, "master");
        ShouldBeBitIdentical(inMemory.RejectionMap, streamed.RejectionMap, "rejection map");
        ShouldBeBitIdentical(inMemory.Coverage, streamed.Coverage, "coverage");
        ShouldBeBitIdentical(inMemory.StandardError, streamed.StandardError, "standard error");
    }
}
