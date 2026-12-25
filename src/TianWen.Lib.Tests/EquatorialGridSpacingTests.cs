using System;
using System.Linq;
using Shouldly;
using TianWen.UI.Abstractions.Overlays;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// The spacing of the grid over a picture. Its meridians were as far apart in right ascension near a pole as on the equator, which on the sky is next to nothing: with the
/// pole in view they closed up into one sheet over the picture, and a polar alignment turns the grid on.
/// </summary>
public class EquatorialGridSpacingTests
{
    public static TheoryData<double, double> Views
    {
        get
        {
            var views = new TheoryData<double, double>();
            foreach (var degrees in new[] { 0.02, 0.3, 1.1, 2.5, 8, 20 })
            {
                foreach (var dec in new[] { 0, 30, -47.5, 75, -88, 89.8, -90 })
                {
                    views.Add(degrees, dec);
                }
            }

            return views;
        }
    }

    /// <summary>On the sky, at the edge of the view that is nearest to a pole or half a view from one that is in it, no two meridians are closer than a sixteenth of the view.</summary>
    [Theory]
    [MemberData(nameof(Views))]
    public void TheLinesLeaveThePictureToBeSeenWhereverItLooks(double viewDegrees, double dec)
    {
        var spacing = EquatorialGridSpacing.For(viewDegrees * 3600, dec);

        var fromPole = Math.Max(90 - Math.Abs(dec), viewDegrees / 2);
        var meridians = spacing.RaSeconds * 15 / 3600 * Math.Sin(fromPole * Math.PI / 180);
        meridians.ShouldBeGreaterThanOrEqualTo(viewDegrees / 8 * 0.999, "the meridians");
        spacing.DecDegrees.ShouldBeGreaterThanOrEqualTo(viewDegrees / 8 * 0.999, "the parallels");

        // And there is a grid to see: a view wider than it is far from the pole has a few of either.
        spacing.DecDegrees.ShouldBeLessThan(viewDegrees / 2);
        (24 * 3600 / spacing.RaSeconds).ShouldBeGreaterThanOrEqualTo(4);
        if (fromPole > viewDegrees)
        {
            meridians.ShouldBeLessThan(viewDegrees / 2);
        }
    }

    /// <summary>The meridian of 0h is one of the grid's, and the one before it is as far from it as the one after.</summary>
    [Theory]
    [MemberData(nameof(Views))]
    public void TheMeridiansClose(double viewDegrees, double dec)
    {
        var steps = 24 * 3600 / EquatorialGridSpacing.For(viewDegrees * 3600, dec).RaSeconds;
        steps.ShouldBe(Math.Round(steps), 1e-6);
    }

    /// <summary>A line four minutes of time further on was labelled with the same hour, and one forty seconds further on with the same minute.</summary>
    [Theory]
    [MemberData(nameof(Views))]
    public void NoTwoNeighboursAreLabelledAlike(double viewDegrees, double dec)
    {
        var spacing = EquatorialGridSpacing.For(viewDegrees * 3600, dec);
        var meridians = Enumerable.Range(0, (int)Math.Min(400, 24 * 3600 / spacing.RaSeconds)).Select(i => spacing.RaLabel(i * spacing.RaHours)).ToArray();
        meridians.Zip(meridians.Skip(1)).ShouldAllBe(static pair => pair.First != pair.Second);
        var parallels = Enumerable.Range(0, (int)Math.Min(400, 90 / spacing.DecDegrees)).Select(i => spacing.DecLabel(i * spacing.DecDegrees)).ToArray();
        parallels.Zip(parallels.Skip(1)).ShouldAllBe(static pair => pair.First != pair.Second);
    }

    /// <summary>
    /// A 24 mm lens's frame zoomed far out is several hundred degrees across. Half such a view is more than the 90 degrees to a pole, which was asked of a clamp whose
    /// min then lay over its max, and it threw on the render thread.
    /// </summary>
    [Theory]
    [InlineData(181)]
    [InlineData(199.14)]
    [InlineData(744)]
    public void AViewOverHalfTheSkyStillHasAGrid(double viewDegrees)
    {
        foreach (var dec in new[] { 0, 30, -88, 90 })
        {
            var spacing = EquatorialGridSpacing.For(viewDegrees * 3600, dec);

            var steps = 24 * 3600 / spacing.RaSeconds;
            steps.ShouldBe(Math.Round(steps), 1e-6);
            steps.ShouldBeGreaterThanOrEqualTo(4);
            spacing.DecDegrees.ShouldBeInRange(Math.Min(viewDegrees / 8, 50), 50);
        }
    }

    [Fact]
    public void ALabelIsWrittenToTheUnitOfItsStep()
    {
        new EquatorialGridSpacing(3600, 3600).RaLabel(5).ShouldBe("5h");
        new EquatorialGridSpacing(120, 1800).RaLabel(5 + (34 / 60.0)).ShouldBe("5h34m");
        new EquatorialGridSpacing(30, 600).RaLabel(5 + (34.5 / 60)).ShouldBe("5h34m30s");
        new EquatorialGridSpacing(0.5, 5).RaLabel(5 + (34 / 60.0) + (30.5 / 3600)).ShouldBe("5h34m30.5s");
        new EquatorialGridSpacing(0.5, 5).DecLabel(-(5 + (23 / 60.0) + (15 / 3600.0))).ShouldBe("-5\u00b023'15.0\"");

        // Rounded before it is split into units, and wrapped after (#1994).
        new EquatorialGridSpacing(60, 600).RaLabel(0.9).ShouldBe("0h54m");
        new EquatorialGridSpacing(60, 600).DecLabel(-29.9).ShouldBe("-29\u00b054'");
        new EquatorialGridSpacing(1, 10).RaLabel(24 - (0.04 / 3600)).ShouldBe("0h00m00s");
    }
}
