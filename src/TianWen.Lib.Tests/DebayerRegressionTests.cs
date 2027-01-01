using System;
using System.Buffers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading.Tasks;
using Shouldly;
using TianWen.Lib.Imaging;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// Byte-level snapshot of <see cref="Image.DebayerAsync"/> output for each
/// algorithm on the real 3008x3008 IMX533M Bayer fixture (RGGB OSC, 60s
/// exposure of the Statue of Liberty Nebula -- the same one
/// <c>FindStarsBenchmarks</c> and <c>DebayerBenchmarks</c> use).
///
/// <para>Each test loads the fixture, runs one debayer algorithm, and asserts
/// the SHA-256 of the resulting channel data matches a pinned value. Any
/// change to the algorithm -- intentional (algorithm fix) or accidental
/// (perf regression that shifts FP order) -- changes the hash and trips the
/// test. If the change is intentional, re-run, copy the printed actual hash,
/// and update the expected value here with a one-line explanation.</para>
///
/// <para>This was the missing regression guard during the AHD perf work.
/// Without it a "pre-compute (luma, chroma)" rewrite could silently change
/// which pixels fall on which side of the homogeneity tie-break, producing
/// visually identical but bit-different output -- the kind of thing E2E
/// numeric tolerances would absorb.</para>
/// </summary>
public class DebayerRegressionTests
{
    private const string FixtureName = "2026-02-15_00-56-23__-5.00_60.00s_0058";

    [Fact]
    public async Task DebayerBilinearMono_OnIMX533Fixture_OutputHashStable()
        => await AssertDebayerHashAsync(
            DebayerAlgorithm.BilinearMono,
            // Pinned 2026-05-16 against the post-Parallel.For refactor build.
            expectedSha256: "495f78d47c8c2bd94b102f4376f73f8827d4e7335d097d4b744c2b5467bab05c");

    [Fact]
    public async Task DebayerVNG_OnIMX533Fixture_OutputHashStable()
        => await AssertDebayerHashAsync(
            DebayerAlgorithm.VNG,
            // Re-pinned 2026-09-14: every VNG gradient now compares two samples of the SAME colour,
            // so it is zero on a flat field instead of measuring the sky's colour. See
            // VngFlatFieldBiasTests and Image.InterpolateGreenAtRBVNG for the measurement -- the old
            // gradients biased green at blue sites by +99 ADU and striped every OSC sub.
            // Re-pinned 2026-12-16 (#2785): the thresholds' floor is on the frame's own scale, so this ADU frame's sky no longer lets
            // its noise pick the direction. Red and blue noise falls by 18 and 19 percent and by 4 and 5 percent over 4 by 4 pixels,
            // green and the stars' peaks do not move, and VngFrameScaleTests holds it to the same frame on [0, 1].
            expectedSha256: "91ecba5b7c40483fa05975343978ae3c5a5c7642b96e637b85a1dbeda3de7597");

    [Fact]
    public async Task DebayerAHD_OnIMX533Fixture_OutputHashStable()
        => await AssertDebayerHashAsync(
            DebayerAlgorithm.AHD,
            // Re-pinned 2026-11-04 (#1991): AHD now equalises the CFA gains before interpolating and undoes
            // them afterwards, so a colour-cast mosaic gives different bits. The new value was confirmed
            // correct by AHD_OnIMX533Fixture_ChannelLevelsAgreeWithMhc (same per-channel levels as MHC)
            // and by DebayerAhdGainEqualisationTests (colour ratio and centroid of undersampled sources).
            // Re-pinned again by #2053 (AHD's phase 3 and 4 made flux-neutral on a compact star), with the same level check.
            // Re-pinned 2026-12-31: a direction's light is a plain sum of products and no longer a fused one, which a released x64 program
            // calls a function for. Where both directions are equally good the last digit picks one: 469 of this photo's 9 million pixels, by a ninth of its noise.
            expectedSha256: "eb383e9ecddb43c35a222ea055f091dec43f9ad1791575b61e9221d62206ca93");

    [Fact]
    public async Task AHD_OnIMX533Fixture_ChannelLevelsAgreeWithMhc()
    {
        var raw = await SharedTestData.ExtractGZippedFitsImageAsync(FixtureName, isReadOnly: false);
        var ahd = await raw.DebayerAsync(DebayerAlgorithm.AHD);
        var mhc = await raw.DebayerAsync(DebayerAlgorithm.MHC);
        for (var ch = 0; ch < 3; ch++)
        {
            var a = StridedMedian(ahd.GetChannelSpan(ch));
            var m = StridedMedian(mhc.GetChannelSpan(ch));
            (a / m).ShouldBe(1f, 0.03f, $"channel {ch}: AHD median {a}, MHC median {m}");
        }
    }

    private static float StridedMedian(ReadOnlySpan<float> plane)
    {
        var sample = new float[(plane.Length + 996) / 997];
        for (int i = 0, k = 0; i < plane.Length; i += 997, k++)
        {
            sample[k] = plane[i];
        }
        Array.Sort(sample);
        return sample[sample.Length / 2];
    }

    [Fact]
    public async Task DebayerMHC_OnIMX533Fixture_OutputHashStable()
        => await AssertDebayerHashAsync(
            DebayerAlgorithm.MHC,
            // Pinned 2026-06-23 when MHC landed (Phase 5 of the multi-source previewer); re-pinned 2026-10-05 when its two-pixel
            // border began mirroring the mosaic instead of repeating the edge sample (#1258), the interior untouched.
            expectedSha256: "a75a37359218880c6a00fdbbc18b566ec170260dd0d98794ad9f58922f7fd897");

    private static async Task AssertDebayerHashAsync(DebayerAlgorithm algo, string expectedSha256)
    {
        var raw = await SharedTestData.ExtractGZippedFitsImageAsync(FixtureName, isReadOnly: false);
        var debayered = await raw.DebayerAsync(algo);
        var hash = HashChannelData(debayered);
        hash.ShouldBe(expectedSha256, $"{algo} debayer output changed -- update expectedSha256 here if intentional. " +
            $"Actual hash: {hash}");
    }

    private static string HashChannelData(Image image)
    {
        // Hash every channel's raw float bytes in order so the hash is
        // sensitive to: pixel values, channel ordering, channel count, dims.
        using var sha = SHA256.Create();
        var (channels, width, height) = image.Shape;
        Span<byte> dimBytes = stackalloc byte[12];
        BitConverter.TryWriteBytes(dimBytes[0..4], channels);
        BitConverter.TryWriteBytes(dimBytes[4..8], height);
        BitConverter.TryWriteBytes(dimBytes[8..12], width);
        sha.TransformBlock(dimBytes.ToArray(), 0, dimBytes.Length, null, 0);

        var pool = ArrayPool<byte>.Shared;
        for (var ch = 0; ch < channels; ch++)
        {
            var bytes = MemoryMarshal.AsBytes(image.GetChannelSpan(ch));
            // SHA256.TransformBlock needs byte[]; copy via ArrayPool to avoid
            // a 100+ MB heap allocation per channel.
            var buf = pool.Rent(bytes.Length);
            try
            {
                bytes.CopyTo(buf);
                sha.TransformBlock(buf, 0, bytes.Length, null, 0);
            }
            finally
            {
                pool.Return(buf);
            }
        }
        sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
        return Convert.ToHexString(sha.Hash!).ToLowerInvariant();
    }
}
