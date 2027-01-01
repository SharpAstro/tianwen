using System;
using System.Buffers;
using System.Linq;
using Shouldly;
using TianWen.AI.Imaging.Onnx;
using TianWen.Lib.Geometry;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Degradation;
using TianWen.Lib.Imaging.Stacking;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// A routine that works through a whole plane takes no array of .NET's shared pool for it. The pool rounds it up to a power of two and keeps one for each thread that gave one back: 400 MB of them lay
/// beside photos of 5.8 megapixels when a stack without a drizzle ran out of the 2.6 GB it was given (2026-12-31), and one for a mosaic's plane is 512 MB.
/// </summary>
public class NoWholePlaneFromTheSharedPoolTests
{
    // Just past the megabyte from which on ScratchMemory is the system's.
    private const int Width = 520;
    private const int Height = 510;
    private const float Mark = -7.25f;

    [Theory]
    [InlineData("a frame's level")]
    [InlineData("a frame's level inside a box")]
    [InlineData("a quantile and the median over it")]
    [InlineData("the least value and the median over it")]
    [InlineData("a planet's stretch")]
    [InlineData("a line through two images")]
    [InlineData("a noise map without its gaps")]
    [InlineData("the noise by coverage")]
    public void ARoutineLeavesThePoolsPlanesAlone(string routine)
    {
        var plane = Noise();
        var image = new Image([plane], BitDepth.Float32, 1f, 0f, 0f, default);
        Action run = routine switch
        {
            "a frame's level" => () => Normalizer.ComputeStats(image),
            "a frame's level inside a box" => () => Normalizer.ComputeStats(image, new PixelRect(1, 1, Width - 2, Height - 2)),
            "a quantile and the median over it" => () => image.QuantileAndShiftedMedian(0, 0.25),
            "the least value and the median over it" => () => image.MinAndShiftedMedian(0),
            "a planet's stretch" => () => image.ComputePlanetaryStretchUniforms(),
            "a line through two images" => () => LinearFit.Measure(image, image),
            "a noise map without its gaps" => () => StretchedNoise.SmoothedLikeThePlane([.. plane.Cast<float>()], Width, Height, planeSigmaPx: 0f),
            "the noise by coverage" => () => N2nLinearRunner.CoverageNoiseScales(image, 1, Width, Height),
            _ => throw new ArgumentOutOfRangeException(nameof(routine), routine, "no such routine"),
        };

        TakesAPlaneOfThePool(run).ShouldBeFalse();
    }

    /// <summary>What the test above goes by: one that does take a plane of the pool shows.</summary>
    [Fact]
    public void ARoutineThatTakesOneShows()
        => TakesAPlaneOfThePool(static () =>
        {
            using var plane = ArrayPoolHelper.Rent<float>(Width * Height);
            plane.AsSpan().Fill(1f);
        }).ShouldBeTrue();

    /// <summary>
    /// Whether <paramref name="routine"/> writes into an array of the pool as long as the plane, or as two of them. The pool hands a thread the array that this thread last gave back, so two that hold a
    /// mark lie ready here, and one that was taken holds something else afterwards.
    /// </summary>
    private static bool TakesAPlaneOfThePool(Action routine)
    {
        float[][] marked = [ArrayPool<float>.Shared.Rent(Width * Height), ArrayPool<float>.Shared.Rent(2 * Width * Height)];
        foreach (var array in marked)
        {
            array.AsSpan().Fill(Mark);
            ArrayPool<float>.Shared.Return(array);
        }

        // Four times, for a loop of a single round may run on another thread, which the marks do not lie ready for.
        for (var time = 0; time < 4; time++)
        {
            routine();
        }

        return marked.Any(static array => array.AsSpan().ContainsAnyExcept(Mark));
    }

    /// <summary>A plane of noise with a rim that has no data, as a warped frame's, and one star far above it, so that no routine that goes by the highest value leaves the noise out.</summary>
    private static float[,] Noise()
    {
        var plane = new float[Height, Width];
        var random = new Random(20261231);
        for (var y = 0; y < Height; y++)
        {
            for (var x = 0; x < Width; x++)
            {
                plane[y, x] = x is 0 or Width - 1 || y is 0 or Height - 1 ? float.NaN : 0.1f + (0.01f * random.NextSingle());
            }
        }
        plane[Height / 2, Width / 2] = 1f;
        return plane;
    }
}
