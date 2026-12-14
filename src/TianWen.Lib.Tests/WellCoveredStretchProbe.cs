using System;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.ML.OnnxRuntime;
using Shouldly;
using TianWen.AI.Imaging;
using TianWen.AI.Imaging.Onnx;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Stacking;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// What the well-covered stretch (<see cref="WellCoveredStretch"/>) does to the SHIPPED models, forced on against off, before
/// any model is trained with it: the star remover (R9c) on a master and the denoiser on its starless plate. R9c left
/// <c>models/</c> when R22 half's seed 0, trained on that stretch, shipped; git and LFS keep it, and the probe runs where
/// both R9c files (the ONNX and its contract) are put back where <see cref="ModelResolver"/> looks. Opt-in:
/// <c>TIANWEN_WELLCOVERED_MASTER</c> names the master (its coverage sidecar beside it is read when there is one),
/// <c>TIANWEN_WELLCOVERED_PLATE</c> the starless plate on the master's grid and scale (optional). Prints the area, both
/// stretches and how far each output moves, in each pixel's own noise, inside the area and outside it.
/// </summary>
[Collection("Imaging")]
public class WellCoveredStretchProbe(ITestOutputHelper output)
{
    [Fact]
    public async Task ReportWhatTheWellCoveredStretchDoesToTheShippedModels()
    {
        var masterPath = Environment.GetEnvironmentVariable("TIANWEN_WELLCOVERED_MASTER");
        Assert.SkipWhen(string.IsNullOrWhiteSpace(masterPath), "TIANWEN_WELLCOVERED_MASTER not set");
        var resolver = new ModelResolver();
        Assert.SkipUnless(resolver.TryResolve("tianwen_starremover_r9c_s0.onnx", out var removerPath) && removerPath is not null,
            "R9c not resolvable (its ONNX and contract both left models/ when R22 half's seed 0 shipped; put both back to run this probe)");
        Assert.SkipUnless(resolver.TryResolve(N2nDenoiser.ModelFileName, out var denoiserPath) && denoiserPath is not null, "denoiser not resolvable");
        var ct = TestContext.Current.CancellationToken;
        Image.TryReadFitsFile(masterPath!, out var raw).ShouldBeTrueForProbe(output, "could not read the master");
        if (raw is null) return;
        var master = DatasetTileExporter.ToUnitRange(raw);
        var coverage = IntegrationFitsWriter.TryReadCoverageMap(masterPath!, out var plane) ? plane : null;
        var area = WellCoveredStretch.Area(master, coverage);
        output.WriteLine($"{masterPath}: {master.Width}x{master.Height}, well-covered {area} from {(coverage is null ? "the autocrop estimate" : "the coverage plane")}, " +
            $"{100.0 * (1.0 - (double)area.Width * area.Height / ((double)master.Width * master.Height)):F1} % of the frame outside");

        Describe("master", master, coverage);
        Image starlessOff, starlessOn;
        using (var remover = OnnxTianWenStarRemover.Open([removerPath], wellCoveredStretch: false))
        {
            starlessOff = await remover.EnhanceAsync(master, ct);
        }
        using (var remover = OnnxTianWenStarRemover.Open([removerPath], wellCoveredStretch: true))
        {
            starlessOn = await remover.EnhanceAsync(master, ct);
        }
        Moves("R9c starless", master, starlessOff, starlessOn, area);

        if (Environment.GetEnvironmentVariable("TIANWEN_WELLCOVERED_PLATE") is not { Length: > 0 } platePath) return;
        Image.TryReadFitsFile(platePath, out var plate).ShouldBeTrueForProbe(output, "could not read the plate");
        if (plate is null) return;
        Describe("plate", plate, coverage);
        using var options = TianWen.AI.Inference.ExecutionProviderResolver.CreateSessionOptions(deviceId: 0);
        using var session = new InferenceSession(denoiserPath, options);
        var (imageName, planeName, outputName) = OnnxIoNames.ImagePlusPlane(session);
        var offRun = await Task.Run(() => N2nLinearRunner.Run(plate, session, imageName, null, planeName, outputName, blend: 1f, overlap: 64,
            views: N2nDenoiser.DefaultViews, ct: ct, coverage: coverage, wellCoveredStretch: false), ct);
        var onRun = await Task.Run(() => N2nLinearRunner.Run(plate, session, imageName, null, planeName, outputName, blend: 1f, overlap: 64,
            views: N2nDenoiser.DefaultViews, ct: ct, coverage: coverage, wellCoveredStretch: true), ct);
        output.WriteLine($"  denoiser (the coverage-scaled bound): held {offRun.BoundPixels} channel-pixels off, {onRun.BoundPixels} on");
        Moves("denoised plate", plate, offRun.Output, onRun.Output, area);
    }

    /// <summary>
    /// The star remover's export stretch (<c>DatasetDegradationExporter.StarsStretch</c>, the master's parameters) on a master
    /// and its starless plate, four ways: the minimum, 40 sky sigma, 40 sky sigma over the well-covered area, and 40 sky sigma
    /// on the master and plate CROPPED to that area. The third equals the fourth when the border no longer has any part in the
    /// stretch. Opt-in: <c>TIANWEN_WELLCOVERED_STARS_MASTER</c> and <c>TIANWEN_WELLCOVERED_STARS_PLATE</c>. CPU only.
    /// </summary>
    [Fact]
    public void ReportWhetherTheBorderSetsTheStarsStretch()
    {
        var masterPath = Environment.GetEnvironmentVariable("TIANWEN_WELLCOVERED_STARS_MASTER");
        var platePath = Environment.GetEnvironmentVariable("TIANWEN_WELLCOVERED_STARS_PLATE");
        Assert.SkipWhen(string.IsNullOrWhiteSpace(masterPath) || string.IsNullOrWhiteSpace(platePath), "TIANWEN_WELLCOVERED_STARS_MASTER / _PLATE not set");
        Image.TryReadFitsFile(masterPath!, out var master).ShouldBeTrueForProbe(output, "could not read the master");
        Image.TryReadFitsFile(platePath!, out var plate).ShouldBeTrueForProbe(output, "could not read the plate");
        if (master is null || plate is null) return;
        var coverage = IntegrationFitsWriter.TryReadCoverageMap(masterPath!, out var c) ? c : null;
        var area = WellCoveredStretch.Area(master, coverage);
        var inv = CultureInfo.InvariantCulture;
        output.WriteLine($"{masterPath}: {master.Width}x{master.Height}, well-covered {area} from {(coverage is null ? "the autocrop estimate" : "the coverage plane")}");

        string Row(string what, Image m, Image p, double? depth, bool wellCovered, Image? cov, float divisor)
        {
            var unitPlate = DatasetTileExporter.ToUnitRange(p, divisor);
            var (min, balances, _) = DatasetDegradationExporter.StarsStretch("probe", m, divisor, unitPlate, fromMaster: true, depth, wellCovered, cov);
            return $"  {what,-34} divisor {divisor.ToString("G6", inv)}; black points {string.Join(" / ", min.Select(v => v.ToString("G6", inv)))}; " +
                $"balances {string.Join(" / ", balances.Select(v => v.ToString("G6", inv)))}";
        }

        output.WriteLine(Row("minimum, whole frame", master, plate, null, false, null, master.ModelInputDivisor));
        output.WriteLine(Row("40 sky sigma, whole frame", master, plate, 40, false, null, master.ModelInputDivisor));
        output.WriteLine(Row("minimum, well-covered", master, plate, null, true, coverage, master.ModelInputDivisorWithin(area)));
        output.WriteLine(Row("40 sky sigma, well-covered", master, plate, 40, true, coverage, master.ModelInputDivisorWithin(area)));
        // The cropped frame's divisor is its own, by the one rule.
        var croppedMaster = master.Crop(area);
        var croppedPlate = plate.Crop(area);
        var croppedDivisor = croppedMaster.ModelInputDivisor;
        output.WriteLine(Row("40 sky sigma, cropped to the area", croppedMaster, croppedPlate, 40, false, null, croppedDivisor));
        output.WriteLine(Row("minimum, cropped to the area", croppedMaster, croppedPlate, null, false, null, croppedDivisor));
    }

    /// <summary>Each channel's black point and balance both ways, and the frame's peak over the whole and the area.</summary>
    private void Describe(string what, Image image, Image? coverage)
    {
        var inv = CultureInfo.InvariantCulture;
        var absent = image.AbsentPixels();
        var (_, offMin, offBal) = ChunkedNafnetRunner.InputStretchParameters(image, absent, null, wellCovered: false);
        var (_, onMin, onBal) = ChunkedNafnetRunner.InputStretchParameters(image, absent, null, wellCovered: true, coverage);
        if (offMin is null || offBal is null || onMin is null || onBal is null)
        {
            output.WriteLine($"  {what}: not stretched (read as already in band)");
            return;
        }
        output.WriteLine($"  {what} black points off / on: " + string.Join("; ", offMin.Select((m, c) => $"{m.ToString("G4", inv)} / {onMin[c].ToString("G4", inv)}")) +
            "; balances off / on: " + string.Join("; ", offBal.Select((b, c) => $"{b.ToString("G4", inv)} / {onBal[c].ToString("G4", inv)}")));
    }

    /// <summary>How far <paramref name="on"/> lies from <paramref name="off"/> in each pixel's own noise (the input's
    /// calibration at its level), inside the area and outside it: the mean and the 99.9th percentile.</summary>
    private void Moves(string what, Image input, Image off, Image on, TianWen.Lib.Geometry.PixelRect area)
    {
        var inv = CultureInfo.InvariantCulture;
        var absent = input.AbsentPixels();
        var (applied, origMin, balances) = ChunkedNafnetRunner.InputStretchParameters(input, absent, null);
        var (_, calibrations) = N2nLinearRunner.FrameNoise(input, applied, origMin, balances, absent);
        var width = input.Width;
        var inside = new System.Collections.Generic.List<float>();
        var outside = new System.Collections.Generic.List<float>();
        for (var c = 0; c < input.ChannelCount; c++)
        {
            var src = input.GetChannelSpan(c);
            var a = off.GetChannelSpan(c);
            var b = on.GetChannelSpan(c);
            for (var i = 0; i < src.Length; i++)
            {
                if (!float.IsFinite(a[i]) || !float.IsFinite(b[i]) || (absent is { } ring && ring[i / width, i % width])) continue;
                var sigma = calibrations[c].SigmaAt(src[i], N2nLinearRunner.MasterPlaneDepth);
                if (!(sigma > 0)) continue;
                var moved = (float)(Math.Abs(b[i] - a[i]) / sigma);
                (area.Contains(i % width, i / width) ? inside : outside).Add(moved);
            }
        }
        string Of(System.Collections.Generic.List<float> v)
        {
            if (v.Count == 0) return "no pixels";
            v.Sort();
            return $"{v.Count} channel-pixels, mean {v.Average().ToString("F3", inv)}, p99.9 {v[(int)(0.999 * (v.Count - 1))].ToString("F2", inv)}, max {v[^1].ToString("F1", inv)}";
        }
        output.WriteLine($"  {what}, on against off, in own sigma: inside the area {Of(inside)}; outside {Of(outside)}");
    }
}
