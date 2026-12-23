using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;
using Shouldly;
using TianWen.AI.Imaging;
using TianWen.AI.Imaging.Onnx;
using TianWen.Lib.Imaging;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// <see cref="OnnxTianWenStarRemover"/> stretches as its models' contracts state (#2309): the depth travels from the
/// contract through <c>Open</c> into the whole-frame pass, models that disagree are refused, and a depth asked for at
/// <c>Open</c> is the one used. The stand-in is the denoiser's graph, as in <see cref="StarRemoverRunnerTests"/>, copied
/// beside a contract that states a depth.
/// </summary>
public sealed class StarRemoverBlackPointTests : IDisposable
{
    private readonly TempFolders _temp = new TempFolders();

    public void Dispose() => _temp.Dispose();

    /// <summary>A copy of the stand-in model in a folder of its own, its contract stating <paramref name="depth"/> as the
    /// stretch's black point (null leaves the contract silent, which is the minimum).</summary>
    private string CopyWithBlackPoint(string modelPath, double? depth)
    {
        var folder = _temp.Create("blackpoint");
        var copy = Path.Combine(folder.FullName, Path.GetFileName(modelPath));
        File.Copy(modelPath, copy);
        var text = File.ReadAllText(ModelContract.PathBeside(modelPath));
        if (depth is { } sigma)
        {
            const string median = "\"stretchMedianTarget\": 0.25,";
            text.ShouldContain(median);
            text = text.Replace(median, $"{median} \"stretchBlackPointSigma\": {sigma.ToString(CultureInfo.InvariantCulture)},", StringComparison.Ordinal);
        }
        File.WriteAllText(ModelContract.PathBeside(copy), text);
        return copy;
    }

    /// <summary>A flat noisy sky inside a canvas ring, and with <paramref name="hole"/> one pixel far under it.</summary>
    private static Image SkyWithHole(bool hole)
    {
        const int width = 300, height = 280, ring = 6;
        var rng = new Random(7);
        var data = new float[3][,];
        for (var c = 0; c < 3; c++)
        {
            data[c] = new float[height, width];
            for (var y = ring; y < height - ring; y++)
            {
                for (var x = ring; x < width - ring; x++)
                {
                    data[c][y, x] = 0.05f + 0.0015f * (float)rng.NextDouble();
                }
            }
            if (hole)
            {
                data[c][230, 250] = 0.001f;
            }
        }
        return new Image(data, BitDepth.Float32, 1f, 0f, 0f, default);
    }

    /// <summary>The largest difference between two frames over the sky far from the hole of <see cref="SkyWithHole"/>.</summary>
    private static float FarFromTheHole(Image a, Image b)
    {
        var (_, width, _) = a.Shape;
        var worst = 0f;
        for (var c = 0; c < 3; c++)
        {
            var left = a.GetChannelSpan(c);
            var right = b.GetChannelSpan(c);
            for (var y = 20; y < 120; y++)
            {
                for (var x = 20; x < 120; x++)
                {
                    worst = MathF.Max(worst, MathF.Abs(left[y * width + x] - right[y * width + x]));
                }
            }
        }
        return worst;
    }

    private static bool TryStandIn(out string modelPath)
    {
        if (new ModelResolver().TryResolve(N2nDenoiser.ModelFileName, out var found) && found is not null)
        {
            modelPath = found;
            return true;
        }
        modelPath = string.Empty;
        return false;
    }

    /// <summary>
    /// One pixel far under the sky moves the minimum's black point and with it the whole frame's stretch, so a model
    /// whose contract is silent answers differently 100 px away. A model whose contract states a depth is stretched from
    /// the sky noise, which one pixel does not move.
    /// </summary>
    [Fact(Timeout = 600_000)]
    public async Task AContractThatStatesADepthIsStretchedFromTheSkyNoiseAndNotTheMinimum()
    {
        if (!TryStandIn(out var modelPath))
        {
            Assert.Skip($"{N2nDenoiser.ModelFileName} not found (or is an LFS pointer); run 'git lfs pull' to enable this test.");
            return;
        }
        var ct = TestContext.Current.CancellationToken;
        using var silent = OnnxTianWenStarRemover.Open([CopyWithBlackPoint(modelPath, depth: null)], views: 1);
        using var stated = OnnxTianWenStarRemover.Open([CopyWithBlackPoint(modelPath, depth: 40)], views: 1);
        silent.BlackPointSigma.ShouldBeNull();
        stated.BlackPointSigma.ShouldBe(40);

        var byTheMinimum = FarFromTheHole(await silent.EnhanceAsync(SkyWithHole(false), ct), await silent.EnhanceAsync(SkyWithHole(true), ct));
        var byTheSkyNoise = FarFromTheHole(await stated.EnhanceAsync(SkyWithHole(false), ct), await stated.EnhanceAsync(SkyWithHole(true), ct));

        byTheSkyNoise.ShouldBeLessThan(1e-5f, "one pixel does not move a black point set by the sky noise");
        byTheMinimum.ShouldBeGreaterThan(10f * MathF.Max(byTheSkyNoise, 1e-6f), "and it does move one set by the minimum");
    }

    [Fact]
    public void ModelsWhoseContractsDisagreeOnTheBlackPointAreRefused()
    {
        if (!TryStandIn(out var modelPath))
        {
            Assert.Skip($"{N2nDenoiser.ModelFileName} not found (or is an LFS pointer); run 'git lfs pull' to enable this test.");
            return;
        }
        var silent = CopyWithBlackPoint(modelPath, depth: null);
        var at40 = CopyWithBlackPoint(modelPath, depth: 40);
        var at60 = CopyWithBlackPoint(modelPath, depth: 60);

        Should.Throw<NotSupportedException>(() => OnnxTianWenStarRemover.Open([silent, at40], views: 1)).Message.ShouldContain("one black point");
        Should.Throw<NotSupportedException>(() => OnnxTianWenStarRemover.Open([at40, at60], views: 1)).Message.ShouldContain("one black point");

        // Two models that agree open, and a depth asked for at Open is the one used, over the contracts'.
        using var agreed = OnnxTianWenStarRemover.Open([at40, CopyWithBlackPoint(modelPath, depth: 40)], views: 1);
        agreed.BlackPointSigma.ShouldBe(40);
        using var asked = OnnxTianWenStarRemover.Open([silent], views: 1, blackPointSigma: 60);
        asked.BlackPointSigma.ShouldBe(60);
    }

    /// <summary>A copy of the stand-in model whose contract states the stretch measured over the well-covered area.</summary>
    private string CopyWellCovered(string modelPath)
    {
        var folder = _temp.Create("wellcovered");
        var copy = Path.Combine(folder.FullName, Path.GetFileName(modelPath));
        File.Copy(modelPath, copy);
        var text = File.ReadAllText(ModelContract.PathBeside(modelPath));
        const string median = "\"stretchMedianTarget\": 0.25,";
        text.ShouldContain(median);
        File.WriteAllText(ModelContract.PathBeside(copy), text.Replace(median, $"{median} \"stretchWellCovered\": true,", StringComparison.Ordinal));
        return copy;
    }

    [Fact]
    public void ModelsWhoseContractsDisagreeOnTheStretchAreaAreRefusedAndTheAreaAskedForIsTheOneUsed()
    {
        if (!TryStandIn(out var modelPath))
        {
            Assert.Skip($"{N2nDenoiser.ModelFileName} not found (or is an LFS pointer); run 'git lfs pull' to enable this test.");
            return;
        }
        var every = CopyWithBlackPoint(modelPath, depth: null);
        var well = CopyWellCovered(modelPath);

        Should.Throw<NotSupportedException>(() => OnnxTianWenStarRemover.Open([every, well], views: 1)).Message.ShouldContain("one stretch area");

        using var agreed = OnnxTianWenStarRemover.Open([well, CopyWellCovered(modelPath)], views: 1);
        agreed.WellCoveredStretch.ShouldBeTrue();
        using var silent = OnnxTianWenStarRemover.Open([every], views: 1);
        silent.WellCoveredStretch.ShouldBeFalse();
        using var asked = OnnxTianWenStarRemover.Open([every], views: 1, wellCoveredStretch: true);
        asked.WellCoveredStretch.ShouldBeTrue();
        using var overridden = OnnxTianWenStarRemover.Open([well], views: 1, wellCoveredStretch: false);
        overridden.WellCoveredStretch.ShouldBeFalse();
    }

    /// <summary>A frame whose thin border is darker and holds one pixel far under the sky, so a stretch measured over the
    /// well-covered area differs from one measured over every pixel.</summary>
    private static Image ThinBorderFrame()
    {
        const int width = 300, height = 280, ring = 6, thin = 20;
        var rng = new Random(11);
        var data = new float[3][,];
        for (var c = 0; c < 3; c++)
        {
            data[c] = new float[height, width];
            for (var y = ring; y < height - ring; y++)
            {
                for (var x = ring; x < width - ring; x++)
                {
                    var border = x < ring + thin || y < ring + thin || x >= width - ring - thin || y >= height - ring - thin;
                    data[c][y, x] = border ? 0.02f + 0.02f * (float)rng.NextDouble() : 0.05f + 0.0015f * (float)rng.NextDouble();
                }
            }
            data[c][ring + 2, ring + 3] = 0.0005f;
        }
        return new Image(data, BitDepth.Float32, 1f, 0f, 0f, default);
    }

    /// <summary>The flag reaches the whole-frame pass (<c>StarRemoverRunner.Run</c>), not only the property: a frame whose
    /// thin border is darker and holds one pixel far under the sky is stretched otherwise over its well-covered area, so the
    /// same model answers otherwise in the middle.</summary>
    [Fact(Timeout = 600_000)]
    public async Task TheWellCoveredFlagReachesTheWholeFramesStretch()
    {
        if (!TryStandIn(out var modelPath))
        {
            Assert.Skip($"{N2nDenoiser.ModelFileName} not found (or is an LFS pointer); run 'git lfs pull' to enable this test.");
            return;
        }
        var ct = TestContext.Current.CancellationToken;
        const int width = 300;
        var frame = ThinBorderFrame();
        using var everyPixel = OnnxTianWenStarRemover.Open([modelPath], views: 1, wellCoveredStretch: false);
        using var wellCovered = OnnxTianWenStarRemover.Open([modelPath], views: 1, wellCoveredStretch: true);

        var a = await everyPixel.EnhanceAsync(frame, ct);
        var b = await wellCovered.EnhanceAsync(frame, ct);

        var worst = 0f;
        for (var c = 0; c < 3; c++)
        {
            var left = a.GetChannelSpan(c);
            var right = b.GetChannelSpan(c);
            for (var y = 120; y < 160; y++)
            {
                for (var x = 130; x < 170; x++)
                {
                    worst = MathF.Max(worst, MathF.Abs(left[y * width + x] - right[y * width + x]));
                }
            }
        }
        worst.ShouldBeGreaterThan(1e-5f, "the two stretches differ, so the flag reached the pass");
    }

    /// <summary>The denoiser's pass-through: a contract that says <c>stretchWellCovered</c>, opened as an
    /// <see cref="N2nDenoiser"/>, hands the flag on to <c>N2nLinearRunner.Run</c>, so the same graph answers otherwise in the
    /// middle of a thin-border frame than the same graph with a silent contract.</summary>
    [Fact(Timeout = 600_000)]
    public async Task TheWellCoveredFlagReachesTheDenoisersStretch()
    {
        if (!TryStandIn(out var modelPath))
        {
            Assert.Skip($"{N2nDenoiser.ModelFileName} not found (or is an LFS pointer); run 'git lfs pull' to enable this test.");
            return;
        }
        var ct = TestContext.Current.CancellationToken;
        const int width = 300;
        var frame = ThinBorderFrame();
        var wellCoveredModel = CopyWellCovered(modelPath);
        using var everyPixel = new N2nDenoiser(new ModelResolver([Path.GetDirectoryName(modelPath)!]));
        using var wellCovered = new N2nDenoiser(new ModelResolver([Path.GetDirectoryName(wellCoveredModel)!]));

        var a = await everyPixel.EnhanceAsync(frame, ct);
        var b = await wellCovered.EnhanceAsync(frame, ct);

        var worst = 0f;
        for (var c = 0; c < 3; c++)
        {
            var left = a.GetChannelSpan(c);
            var right = b.GetChannelSpan(c);
            for (var y = 120; y < 160; y++)
            {
                for (var x = 130; x < 170; x++)
                {
                    worst = MathF.Max(worst, MathF.Abs(left[y * width + x] - right[y * width + x]));
                }
            }
        }
        worst.ShouldBeGreaterThan(1e-5f, "the two stretches differ, so the flag reached the denoiser's pass");
    }

    /// <summary>A contract's depth is refused with the contract, not at the first frame's stretch.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(-3)]
    public void AContractWhoseDepthIsNotOverZeroIsRefusedAtOpen(double depth)
    {
        if (!TryStandIn(out var modelPath))
        {
            Assert.Skip($"{N2nDenoiser.ModelFileName} not found (or is an LFS pointer); run 'git lfs pull' to enable this test.");
            return;
        }
        var stated = CopyWithBlackPoint(modelPath, depth);

        var refused = Should.Throw<Exception>(() => OnnxTianWenStarRemover.Open([stated], views: 1));

        refused.Message.ShouldContain("a depth is a finite number over 0");
    }

    /// <summary>A folder of stars tiles holds one black point's rule; rows written before the option read as the minimum.</summary>
    [Fact]
    public void AnExportIntoAFolderWrittenWithAnotherBlackPointIsRefused()
    {
        IReadOnlyList<double?> none = [];
        IReadOnlyList<double?> minimum = [null];
        IReadOnlyList<double?> at40 = [40];

        DatasetDegradationExporter.AnotherBlackPointRefusal(none, 40).ShouldBeNull();
        DatasetDegradationExporter.AnotherBlackPointRefusal(none, null).ShouldBeNull();
        DatasetDegradationExporter.AnotherBlackPointRefusal(minimum, null).ShouldBeNull();
        DatasetDegradationExporter.AnotherBlackPointRefusal(at40, 40).ShouldBeNull();

        DatasetDegradationExporter.AnotherBlackPointRefusal(minimum, 40).ShouldNotBeNull().ShouldContain("at each channel's minimum");
        DatasetDegradationExporter.AnotherBlackPointRefusal(at40, null).ShouldNotBeNull().ShouldContain("40 sky-noise sigma");
        DatasetDegradationExporter.AnotherBlackPointRefusal(at40, 60).ShouldNotBeNull().ShouldContain("export into an empty folder");
    }

    /// <summary>A copy of the stand-in model whose contract states <paramref name="quantile"/> as the black point's quantile,
    /// and with <paramref name="depth"/> a depth beside it (a contract no export writes, for the refusal).</summary>
    private string CopyWithQuantile(string modelPath, double quantile, double? depth = null)
    {
        var folder = _temp.Create("quantile");
        var copy = Path.Combine(folder.FullName, Path.GetFileName(modelPath));
        File.Copy(modelPath, copy);
        var text = File.ReadAllText(ModelContract.PathBeside(modelPath));
        const string median = "\"stretchMedianTarget\": 0.25,";
        text.ShouldContain(median);
        var stated = $"\"stretchBlackPointQuantile\": {quantile.ToString("R", CultureInfo.InvariantCulture)},";
        if (depth is { } sigma)
        {
            stated += $" \"stretchBlackPointSigma\": {sigma.ToString(CultureInfo.InvariantCulture)},";
        }
        File.WriteAllText(ModelContract.PathBeside(copy), text.Replace(median, $"{median} {stated}", StringComparison.Ordinal));
        return copy;
    }

    /// <summary>
    /// R11 (#2309): a contract that states a quantile is stretched from that quantile, which one pixel far under the sky
    /// does not move (84,000 pixels a channel, so the 1e-3 quantile is the 84th darkest), where the minimum's black point
    /// moves with it and the frame answers otherwise 100 px away.
    /// </summary>
    [Fact(Timeout = 600_000)]
    public async Task AContractThatStatesAQuantileIsStretchedFromItAndNotTheMinimum()
    {
        if (!TryStandIn(out var modelPath))
        {
            Assert.Skip($"{N2nDenoiser.ModelFileName} not found (or is an LFS pointer); run 'git lfs pull' to enable this test.");
            return;
        }
        var ct = TestContext.Current.CancellationToken;
        using var silent = OnnxTianWenStarRemover.Open([CopyWithBlackPoint(modelPath, depth: null)], views: 1);
        using var stated = OnnxTianWenStarRemover.Open([CopyWithQuantile(modelPath, 1e-3)], views: 1);
        silent.BlackPointQuantile.ShouldBeNull();
        stated.BlackPointQuantile.ShouldBe(1e-3);
        stated.BlackPointSigma.ShouldBeNull();

        var byTheMinimum = FarFromTheHole(await silent.EnhanceAsync(SkyWithHole(false), ct), await silent.EnhanceAsync(SkyWithHole(true), ct));
        var byTheQuantile = FarFromTheHole(await stated.EnhanceAsync(SkyWithHole(false), ct), await stated.EnhanceAsync(SkyWithHole(true), ct));

        byTheQuantile.ShouldBeLessThan(1e-5f, "one pixel does not move a black point at a quantile above it");
        byTheMinimum.ShouldBeGreaterThan(10f * MathF.Max(byTheQuantile, 1e-6f), "and it does move one set by the minimum");
    }

    [Fact]
    public void ModelsWhoseContractsDisagreeOnTheQuantileAreRefusedAndADepthAskedForReplacesIt()
    {
        if (!TryStandIn(out var modelPath))
        {
            Assert.Skip($"{N2nDenoiser.ModelFileName} not found (or is an LFS pointer); run 'git lfs pull' to enable this test.");
            return;
        }
        var silent = CopyWithBlackPoint(modelPath, depth: null);
        var low = CopyWithQuantile(modelPath, 1e-5);
        var high = CopyWithQuantile(modelPath, 1e-3);

        Should.Throw<NotSupportedException>(() => OnnxTianWenStarRemover.Open([silent, low], views: 1)).Message.ShouldContain("one black point");
        Should.Throw<NotSupportedException>(() => OnnxTianWenStarRemover.Open([low, high], views: 1)).Message.ShouldContain("one black point");

        using var agreed = OnnxTianWenStarRemover.Open([low, CopyWithQuantile(modelPath, 1e-5)], views: 1);
        agreed.BlackPointQuantile.ShouldBe(1e-5);
        // A depth asked for at Open, to measure with, replaces the models' rule whole.
        using var asked = OnnxTianWenStarRemover.Open([low], views: 1, blackPointSigma: 40);
        asked.BlackPointSigma.ShouldBe(40);
        asked.BlackPointQuantile.ShouldBeNull();
    }

    /// <summary>A contract's quantile outside (0, 0.5) is refused with the contract, beside a depth or alone.</summary>
    [Theory]
    [InlineData(0.0, null, "a quantile for a black point lies in (0, 0.5)")]
    [InlineData(0.5, null, "a quantile for a black point lies in (0, 0.5)")]
    [InlineData(0.5, 10.5, "a quantile for a black point lies in (0, 0.5)")]
    public void AContractWhoseQuantileCannotBeUsedIsRefusedAtOpen(double quantile, double? depth, string why)
    {
        if (!TryStandIn(out var modelPath))
        {
            Assert.Skip($"{N2nDenoiser.ModelFileName} not found (or is an LFS pointer); run 'git lfs pull' to enable this test.");
            return;
        }
        var stated = CopyWithQuantile(modelPath, quantile, depth);

        var refused = Should.Throw<Exception>(() => OnnxTianWenStarRemover.Open([stated], views: 1));

        refused.Message.ShouldContain(why);
    }

    /// <summary>#2870: a contract stating a depth and a quantile is the depth bounded by the quantile: it opens, and the remover
    /// stretches by both.</summary>
    [Fact]
    public void AContractWithADepthAndAQuantileOpensAsTheBoundedDepth()
    {
        if (!TryStandIn(out var modelPath))
        {
            Assert.Skip($"{N2nDenoiser.ModelFileName} not found (or is an LFS pointer); run 'git lfs pull' to enable this test.");
            return;
        }
        using var bounded = OnnxTianWenStarRemover.Open([CopyWithQuantile(modelPath, 1e-3, 10.5)], views: 1);
        bounded.BlackPointSigma.ShouldBe(10.5);
        bounded.BlackPointQuantile.ShouldBe(1e-3);
        StarRemoverRunner.DescribeBlackPoint(10.5, 1e-3).ShouldContain("never above its 0.001 quantile");
    }

    /// <summary>
    /// #2870: the depth alone clips a frame's real dark sky; bounded by a quantile it clips no more than the quantile's share.
    /// A noisy sky at 0.05 with its left third 30 sky sigma darker (a deep stack's dark corner, a dust lane, the edge of a
    /// frame-filling galaxy): at 10.5 sigma under the median the dark third stretches to zero in every channel; bounded at
    /// 1e-3 less three sky sigma, next to none does (the quantile alone would leave its thousandth, all in the dark third),
    /// and the bright sky's median still lands on the target. A flat
    /// frame, whose sky reaches nowhere near 10.5 sigma under its median, is stretched by the bounded rule exactly as by
    /// the depth.
    /// </summary>
    [Fact]
    public void ADepthBoundedByAQuantileClipsNoRealDarkSky()
    {
        const int width = 300, height = 240;
        const float sky = 0.05f, sigma = 0.0005f;
        Image Frame(bool darkThird)
        {
            var rng = new Random(11);
            var data = new float[3][,];
            for (var c = 0; c < 3; c++)
            {
                data[c] = new float[height, width];
                for (var y = 0; y < height; y++)
                {
                    for (var x = 0; x < width; x++)
                    {
                        // Box-Muller: a Gaussian sky.
                        var g = Math.Sqrt(-2.0 * Math.Log(1.0 - rng.NextDouble())) * Math.Cos(2.0 * Math.PI * rng.NextDouble());
                        data[c][y, x] = (float)(sky - (darkThird && x < width / 3 ? 30.0 * sigma : 0.0) + (sigma * g));
                    }
                }
            }
            return new Image(data, BitDepth.Float32, 1f, 0f, 0f, default);
        }
        static double ZeroShare(Image stretched, int channel, int x0, int x1)
        {
            var (_, w, h) = stretched.Shape;
            var span = stretched.GetChannelSpan(channel);
            var zeros = 0;
            for (var y = 0; y < h; y++)
            {
                for (var x = x0; x < x1; x++)
                {
                    zeros += span[(y * w) + x] <= 0f ? 1 : 0;
                }
            }
            return zeros / (double)(h * (x1 - x0));
        }

        var dark = Frame(darkThird: true);
        var (depthApplied, depthMin, depthBalances) = ChunkedNafnetRunner.InputStretchParameters(dark, absent: null, blackPointSigma: 10.5);
        var (boundApplied, boundMin, boundBalances) = ChunkedNafnetRunner.InputStretchParameters(dark, absent: null, blackPointSigma: 10.5, blackPointQuantile: 1e-3);
        depthApplied.ShouldBeTrue();
        boundApplied.ShouldBeTrue();
        var byDepth = dark.MtfStretchWith(depthMin.ShouldNotBeNull(), depthBalances.ShouldNotBeNull());
        var byBound = dark.MtfStretchWith(boundMin.ShouldNotBeNull(), boundBalances.ShouldNotBeNull());
        for (var c = 0; c < 3; c++)
        {
            ZeroShare(byDepth, c, 0, width / 3).ShouldBeGreaterThan(0.99, $"channel {c}: the depth alone clips the dark third");
            ZeroShare(byBound, c, 0, width).ShouldBeLessThan(1e-4, $"channel {c}: bounded with the margin, next to nothing");
            boundMin[c].ShouldBeLessThan(depthMin[c]);
            // The bright sky's median lands on the target either way.
            var bright = new List<float>();
            var span = byBound.GetChannelSpan(c);
            for (var y = 0; y < height; y++)
            {
                for (var x = width / 2; x < width; x++)
                {
                    bright.Add(span[(y * width) + x]);
                }
            }
            bright.Sort();
            ((double)bright[bright.Count / 2]).ShouldBeInRange(AiNafnetInputs.TargetMedian - 0.08, AiNafnetInputs.TargetMedian + 0.08);
        }

        var flat = Frame(darkThird: false);
        var flatDepth = ChunkedNafnetRunner.InputStretchParameters(flat, absent: null, blackPointSigma: 10.5);
        var flatBound = ChunkedNafnetRunner.InputStretchParameters(flat, absent: null, blackPointSigma: 10.5, blackPointQuantile: 1e-3);
        flatBound.OrigMin.ShouldBe(flatDepth.OrigMin, "a flat sky keeps the depth's black point");
        flatBound.Balances.ShouldBe(flatDepth.Balances);
    }

    /// <summary>
    /// The training board's photo of a cache that records a depth and a quantile (#2870): the quantile alone, as the board once
    /// stretched it, puts its whole share under the black point, and in a frame with one dark corner that share is that corner.
    /// Here the corner is twice the quantile's share of the frame, 30 sky sigma under a flat sky: half of it goes to zero by the
    /// quantile, and by the bounded rule only what the noise throws past three sigma, a pixel or two of the corner's 144.
    /// <see cref="Image.TryBoundedSkyNoiseBlackPoint"/> is held against the rule's own words, the lower of the median less the
    /// depth and the quantile less three sigma, and gives the runner's stretch to the bit.
    /// </summary>
    [Fact]
    public void ADarkCornerGoesToZeroByTheQuantileAloneAndStaysByTheBoundedRule()
    {
        const int width = 300, height = 240, corner = 12;
        const float sky = 0.05f, sigma = 0.0005f;
        const double depth = 10.5, quantile = 1e-3;
        var rng = new Random(17);
        var data = new float[3][,];
        for (var c = 0; c < 3; c++)
        {
            data[c] = new float[height, width];
            for (var y = 0; y < height; y++)
            {
                for (var x = 0; x < width; x++)
                {
                    // Box-Muller: a Gaussian sky.
                    var g = Math.Sqrt(-2.0 * Math.Log(1.0 - rng.NextDouble())) * Math.Cos(2.0 * Math.PI * rng.NextDouble());
                    data[c][y, x] = (float)(sky - (x < corner && y < corner ? 30.0 * sigma : 0.0) + (sigma * g));
                }
            }
        }
        var frame = new Image(data, BitDepth.Float32, 1f, 0f, 0f, default);
        static double ZerosInCorner(Image stretched, int channel)
        {
            var span = stretched.GetChannelSpan(channel);
            var zeros = 0;
            for (var y = 0; y < corner; y++)
            {
                for (var x = 0; x < corner; x++)
                {
                    zeros += span[(y * width) + x] <= 0f ? 1 : 0;
                }
            }
            return zeros / (double)(corner * corner);
        }

        var (quantileMin, quantileBalances) = frame.MtfStretchParametersFromQuantile(AiNafnetInputs.TargetMedian, quantile);
        var (_, boundMin, boundBalances) = ChunkedNafnetRunner.InputStretchParameters(frame, absent: null, depth, quantile);
        var byQuantile = frame.MtfStretchWith(quantileMin, quantileBalances);
        var byBound = frame.MtfStretchWith(boundMin.ShouldNotBeNull(), boundBalances.ShouldNotBeNull());
        for (var c = 0; c < 3; c++)
        {
            ZerosInCorner(byQuantile, c).ShouldBeInRange(0.45, 0.55, $"channel {c}: the quantile's whole share lies in the corner");
            ZerosInCorner(byBound, c).ShouldBeLessThan(0.02, $"channel {c}: the bounded rule keeps the corner, but for the noise's tail past three sigma");

            frame.TryBoundedSkyNoiseBlackPoint(c, depth, quantile, exclude: null, out var black, out var medianAbove).ShouldBeTrue();
            black.ShouldBe(boundMin[c], "the runner takes its black point from this routine");
            Image.MidtonesBalanceFor(medianAbove, AiNafnetInputs.TargetMedian).ShouldBe(boundBalances[c]);
            frame.TryEstimateSkyNoise(c, null, out var noise).ShouldBeTrue();
            var (min, above) = frame.MinAndShiftedMedian(c);
            var byDepth = min + (double)above - (depth * noise);
            var byFloor = frame.QuantileAndShiftedMedian(c, quantile).BlackPoint - (3.0 * noise);
            byFloor.ShouldBeLessThan(byDepth, "the corner lies under the depth, so the bound decides");
            ((double)black).ShouldBe(byFloor, 1e-7);
            (black + medianAbove).ShouldBe(min + (double)above, 1e-7);
        }
    }

    /// <summary>A folder of stars tiles holds one quantile, or none: the rule's own refusal beside the depth's.</summary>
    [Fact]
    public void AnExportIntoAFolderWrittenAtAnotherQuantileIsRefused()
    {
        IReadOnlyList<double?> none = [];
        IReadOnlyList<double?> without = [null];
        IReadOnlyList<double?> atLow = [1e-5];

        DatasetDegradationExporter.AnotherBlackPointQuantileRefusal(none, 1e-5).ShouldBeNull();
        DatasetDegradationExporter.AnotherBlackPointQuantileRefusal(without, null).ShouldBeNull();
        DatasetDegradationExporter.AnotherBlackPointQuantileRefusal(atLow, 1e-5).ShouldBeNull();

        DatasetDegradationExporter.AnotherBlackPointQuantileRefusal(without, 1e-5).ShouldNotBeNull().ShouldContain("with no quantile");
        DatasetDegradationExporter.AnotherBlackPointQuantileRefusal(atLow, null).ShouldNotBeNull().ShouldContain("export into an empty folder");
        DatasetDegradationExporter.AnotherBlackPointQuantileRefusal(atLow, 1e-3).ShouldNotBeNull().ShouldContain("0.001 quantile");
    }

    /// <summary>
    /// The quantile is the order statistic at rank floor(q * (n - 1)) of the measured pixels, the median above it is the
    /// median less it, the excluded pixels are not measured, and a quantile under one pixel's share is the minimum.
    /// </summary>
    [Fact]
    public void TheQuantileIsTheOrderStatisticOfTheMeasuredPixels()
    {
        // 10 x 10, one channel: the values 0.01 .. 1.00 shuffled.
        const int side = 10;
        var values = new float[side, side];
        var rng = new Random(3);
        var order = new int[side * side];
        for (var i = 0; i < order.Length; i++) order[i] = i;
        rng.Shuffle(order);
        for (var i = 0; i < order.Length; i++)
        {
            values[order[i] / side, order[i] % side] = (i + 1) / 100f;
        }
        var image = new Image([values], BitDepth.Float32, 1f, 0f, 0f, default);

        // Every pixel: rank floor(0.1 * 99) = 9 is the tenth smallest, 0.10; the median of 0.01 .. 1.00 is 0.505.
        var (black, shifted) = image.QuantileAndShiftedMedian(0, 0.1);
        black.ShouldBe(0.10f, 1e-6f);
        shifted.ShouldBe(0.505f - 0.10f, 1e-6f);

        // A quantile under one pixel's share is the minimum, and the stretch's parameters agree with the pair.
        image.QuantileAndShiftedMedian(0, 1e-5).BlackPoint.ShouldBe(0.01f, 1e-6f);
        var (origMin, _) = image.MtfStretchParametersFromQuantile(0.25, 0.1);
        origMin[0].ShouldBe(0.10f, 1e-6f);

        // Column 0 excluded: the measured values are those of the other 90 pixels.
        var exclude = new BitMatrix(side, side);
        for (var y = 0; y < side; y++) exclude[y, 0] = true;
        var kept = new List<float>();
        for (var y = 0; y < side; y++)
        {
            for (var x = 1; x < side; x++) kept.Add(values[y, x]);
        }
        kept.Sort();
        image.QuantileAndShiftedMedian(0, 0.1, exclude).BlackPoint.ShouldBe(kept[(int)Math.Floor(0.1 * (kept.Count - 1))], 1e-6f);

        Should.Throw<ArgumentOutOfRangeException>(() => image.MtfStretchParametersFromQuantile(0.25, 0.5));
    }
}
