using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Shouldly;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Enhancement;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// Several masters go through one denoise run on ONE scale (a peak above 1 divides them all by it), each with its own coverage plane
/// (#2652): the plane of master i reaches the denoiser on master i's call, in every pass.
/// </summary>
public class DenoiseCoveragePerPlaneTests
{
    [Fact]
    public async Task EachPlaneGetsItsOwnCoverageAndAllShareOneDivisor()
    {
        var low = Plane(0.5f);
        var high = Plane(3f);
        var lowCoverage = Plane(1f);
        var highCoverage = Plane(2f);
        var denoiser = new Recording();

        var result = await NarrowbandCombination.DenoisePassesAsync([low, high], denoiser, DenoiseVariant.Default,
            new EnhanceOptions(Tuning: new EnhanceTuning(DenoiseIterations: 2)), progress: null, logger: null,
            [lowCoverage, highCoverage], TestContext.Current.CancellationToken);

        result.Length.ShouldBe(2);
        // Two passes, each over both planes: the first pass is one scale (the peak 3), the second goes in on the first's result.
        denoiser.Calls.Count.ShouldBe(4);
        denoiser.Calls[0].Coverage.ShouldBeSameAs(lowCoverage);
        denoiser.Calls[1].Coverage.ShouldBeSameAs(highCoverage);
        denoiser.Calls[0].Peak.ShouldBe(0.5f / 3f, 1e-5f, "the low plane is divided by the HIGH plane's peak: one divisor");
        denoiser.Calls[1].Peak.ShouldBe(1f, 1e-5f);
        denoiser.Calls[2].Coverage.ShouldBeSameAs(lowCoverage);
        denoiser.Calls[3].Coverage.ShouldBeSameAs(highCoverage);
    }

    [Fact]
    public async Task APlaneWithoutCoverageIsDenoisedWithoutItAndTheOtherKeepsItsOwn()
    {
        var coverage = Plane(2f);
        var denoiser = new Recording();

        await NarrowbandCombination.DenoisePassesAsync([Plane(0.5f), Plane(0.5f)], denoiser, DenoiseVariant.Default,
            new EnhanceOptions(Tuning: new EnhanceTuning(DenoiseIterations: 1)), progress: null, logger: null,
            [null, coverage], TestContext.Current.CancellationToken);

        denoiser.Calls.Count.ShouldBe(2);
        denoiser.Calls[0].Coverage.ShouldBeNull();
        denoiser.Calls[1].Coverage.ShouldBeSameAs(coverage);
    }

    [Fact]
    public async Task ACoverageListOfAnotherLengthThanThePlanesIsRefused()
    {
        await Should.ThrowAsync<ArgumentException>(async () => await NarrowbandCombination.DenoisePassesAsync(
            [Plane(0.5f)], new Recording(), DenoiseVariant.Default, EnhanceOptions.Default, progress: null, logger: null,
            new Image?[2], TestContext.Current.CancellationToken));
    }

    private static Image Plane(float peak)
    {
        var plane = new float[8, 8];
        for (var y = 0; y < 8; y++)
        {
            for (var x = 0; x < 8; x++)
            {
                plane[y, x] = peak * 0.5f;
            }
        }
        plane[3, 3] = peak;
        return new Image([plane], BitDepth.Float32, peak, 0f, 0f, new ImageMeta { Instrument = "synth" });
    }

    private sealed class Recording : IDenoiseEnhancer
    {
        public List<(float Peak, Image? Coverage)> Calls { get; } = [];

        public string Name => "Test/Recording";

        public Task<Image> EnhanceAsync(Image input, CancellationToken cancellationToken = default)
        {
            Calls.Add((Peak(input), null));
            return Task.FromResult(input.Affine(1.0, 0.0));
        }

        public Task<Image> EnhanceWithCoverageAsync(Image input, Image coverage, DenoiseVariant variant, EnhanceOptions options,
            IProgress<float>? progress = null, CancellationToken cancellationToken = default)
        {
            Calls.Add((Peak(input), coverage));
            return Task.FromResult(input.Affine(1.0, 0.0));
        }

        private static float Peak(Image image)
        {
            var peak = float.NegativeInfinity;
            foreach (var v in image.GetChannelSpan(0))
            {
                peak = Math.Max(peak, v);
            }
            return peak;
        }
    }
}
