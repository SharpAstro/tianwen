using System;
using Shouldly;
using TianWen.Lib.Devices;
using TianWen.Lib.Imaging;
using TianWen.UI.Abstractions;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// Whether the float planes of the picture on show stay in memory once the card has them: they do up to a budget, and wherever
/// nothing could give them back.
/// </summary>
/// <remarks>
/// <para>The budget is on the image's OWN footprint, not on free system memory: available memory
/// changes between the decision and its consequence, so keying on it would make the viewer behave
/// differently on identical input for reasons the user cannot see.</para>
/// <para>What an enhance replaced is off the screen and is not asked about: its planes go back to its file whatever its size
/// (<see cref="ViewerBeforeAfterTests"/>).</para>
/// </remarks>
public class PlaneResidencyPolicyTests
{
    private static ImageMeta Meta() => new ImageMeta(
        "synth", DateTimeOffset.UtcNow, TimeSpan.FromSeconds(1),
        FrameType.Light, "", 2.9f, 2.9f, 1180, FocuserPositions.None, Filter.None, 1, 1,
        float.NaN, SensorType.Color, 0, 0, RowOrder.TopDown, float.NaN, float.NaN);

    private static Image OfShape(int width, int height, int channels)
    {
        var planes = new float[channels][,];
        for (var c = 0; c < channels; c++)
        {
            planes[c] = new float[height, width];
        }
        return new Image(planes, BitDepth.Float32, 1f, 0f, 0f, Meta());
    }

    [Fact]
    public void AFourKColourMasterStays()
    {
        // 3840x2160x3 floats is ~95 MB: read, measured and switched between its channels without a wait.
        var image = OfShape(3840, 2160, 3);

        PlaneResidencyPolicy.FootprintBytes(image).ShouldBeLessThan(PlaneResidencyPolicy.BudgetBytes);
        PlaneResidencyPolicy.Decide(image, canReload: true).ShouldBe(PlaneResidency.Keep);
    }

    [Fact]
    public void AnythingLargerGoesBackToItsFileAndOnlyWhereThatCanGiveItBack()
    {
        var image = OfShape(8200, 4096, 1);
        PlaneResidencyPolicy.FootprintBytes(image).ShouldBeGreaterThan(PlaneResidencyPolicy.BudgetBytes);

        PlaneResidencyPolicy.Decide(image, canReload: true).ShouldBe(PlaneResidency.Release);
        PlaneResidencyPolicy.Decide(image, canReload: false).ShouldBe(PlaneResidency.Keep, "the budget yields where nothing can restore");
        PlaneResidencyPolicy.Decide(image, canReload: true, budgetBytes: long.MaxValue).ShouldBe(PlaneResidency.Keep);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public void TheFootprintCountsEveryChannel(int channels)
    {
        // Channel count is half the answer on a colour master, so a footprint that ignored it would
        // let a 3-channel image through a budget sized for one plane.
        var image = OfShape(1000, 1000, channels);

        PlaneResidencyPolicy.FootprintBytes(image).ShouldBe(1000L * 1000 * channels * sizeof(float));
    }
}
