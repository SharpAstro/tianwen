using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using Shouldly;
using TianWen.AI.Imaging.Onnx;
using TianWen.Lib.Imaging;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// #2652 (E18a): the runner's per-chunk level restore, as one linear pedestal (<see cref="N2nLevelRestore.Pedestal"/>, the
/// default since the owner adopted it, 2026-12-07), as shipped before it (<see cref="N2nLevelRestore.Stretched"/>, kept for
/// a probe) and off (<see cref="N2nLevelRestore.None"/>), and the scorer's copy of it (<c>n2n_smoke.restore_level</c>) held
/// to it on a real tile.
/// </summary>
public class N2nLevelRestoreTests(ITestOutputHelper output)
{
    /// <summary>The owner's choice after E18a ("Adopt it", 2026-12-07): the runner restores the level as one linear
    /// pedestal unless a probe asks otherwise. The denoiser's name says so (<c>N2nDenoiserTests.TheNameFitsTheHeaderCardWhole</c>).</summary>
    [Fact]
    public void TheRunnersDefaultIsTheLinearPedestal()
        => N2nLinearRunner.DefaultLevelRestore.ShouldBe(N2nLevelRestore.Pedestal);

    // A chunk's stretched source: sky about the median, one core near the top.
    private static float[] Source() => [0.20f, 0.24f, 0.25f, 0.26f, 0.30f, 0.997f];

    private static float[] Denoised() => [0.199f, 0.238f, 0.248f, 0.259f, 0.297f, 0.9985f];

    [Fact]
    public void StretchedAddsOneConstant()
    {
        var src = Source();
        var den = Denoised();
        var before = den.ToArray();

        var offset = N2nLinearRunner.RestoreLevel(src, den, N2nLevelRestore.Stretched, balance: 0.002);

        offset.ShouldBe(((0.25f + 0.26f) * 0.5f) - ((0.248f + 0.259f) * 0.5f), 1e-7f);
        for (var i = 0; i < den.Length; i++)
        {
            den[i].ShouldBe(before[i] + offset);
        }
    }

    [Fact]
    public void ThePedestalIsTheConstantAtTheMedianAndAlmostNothingAtTheTop()
    {
        const double balance = 0.002;
        var src = Source();
        var den = Denoised();
        var before = den.ToArray();

        var offset = N2nLinearRunner.RestoreLevel(src, den, N2nLevelRestore.Pedestal, balance);

        // The pixel next to the median takes the stretched constant to a few percent (the median lies between two pixels).
        (den[2] - before[2]).ShouldBe(offset, Math.Abs(offset) * 0.1f);
        // At 0.997 the stretch is some 10,000 times flatter than at the sky: the core keeps the net's answer.
        Math.Abs(den[5] - before[5]).ShouldBeLessThan(Math.Abs(offset) * 1e-3f);
        // A darker pixel takes more than the constant, a brighter one less: one linear offset, read in the stretch.
        (den[0] - before[0]).ShouldBeGreaterThan(den[4] - before[4]);
    }

    [Fact]
    public void AtTheIdentityStretchThePedestalIsTheConstant()
    {
        var src = Source();
        var a = Denoised();
        var b = Denoised();

        N2nLinearRunner.RestoreLevel(src, a, N2nLevelRestore.Stretched, balance: 0.5);
        N2nLinearRunner.RestoreLevel(src, b, N2nLevelRestore.Pedestal, balance: 0.5);

        b.ShouldBe(a);
    }

    [Fact]
    public void NoneAddsNothing()
    {
        var den = Denoised();

        N2nLinearRunner.RestoreLevel(Source(), den, N2nLevelRestore.None, balance: 0.002).ShouldBe(0f);

        den.ShouldBe(Denoised());
    }

    /// <summary>
    /// The scorer's restore (Python, <c>training/denoise/n2n_restore_parity.py</c> writes the tile, the net's output and
    /// its two restores as raw float32) against the runner's on the same bytes. Opt-in: <c>TIANWEN_N2N_RESTORE_PARITY</c>
    /// names the directory.
    /// </summary>
    [Fact]
    public void TheScorersRestoreIsTheRunners()
    {
        var dir = Environment.GetEnvironmentVariable("TIANWEN_N2N_RESTORE_PARITY");
        Assert.SkipWhen(string.IsNullOrWhiteSpace(dir), "TIANWEN_N2N_RESTORE_PARITY not set");
        using var meta = JsonDocument.Parse(File.ReadAllText(Path.Combine(dir!, "meta.json")));
        var channels = meta.RootElement.GetProperty("channels").GetInt32();
        var size = meta.RootElement.GetProperty("size").GetInt32();
        var balances = meta.RootElement.GetProperty("balances").EnumerateArray().Select(e => e.GetDouble()).ToArray();
        var n = size * size;
        var src = Read(dir!, "src.f32");
        foreach (var (mode, file) in new[] { (N2nLevelRestore.Stretched, "py_stretched.f32"), (N2nLevelRestore.Pedestal, "py_pedestal.f32") })
        {
            var den = Read(dir!, "out.f32");
            var python = Read(dir!, file);
            for (var c = 0; c < channels; c++)
            {
                N2nLinearRunner.RestoreLevel(src.AsSpan(c * n, n), den.AsSpan(c * n, n), mode, balances[c]);
            }
            var differing = 0;
            var worst = 0f;
            for (var i = 0; i < den.Length; i++)
            {
                if (den[i] != python[i])
                {
                    differing++;
                    worst = MathF.Max(worst, MathF.Abs(den[i] - python[i]));
                }
            }
            output.WriteLine($"{mode}: {differing} of {den.Length} channel-pixels differ, largest {worst:E2}");
            worst.ShouldBeLessThanOrEqualTo(1.2e-7f, "the two restores agree to the last float bit or one step of it");
        }
    }

    private static float[] Read(string dir, string name)
        => MemoryMarshal.Cast<byte, float>(File.ReadAllBytes(Path.Combine(dir, name))).ToArray();
}
