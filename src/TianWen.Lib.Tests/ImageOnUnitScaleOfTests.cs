using System;
using Shouldly;
using TianWen.Lib.Imaging;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// <see cref="Image.OnUnitScaleOf"/> draws a step's result from [0, 1] by its SOURCE's divisor, not by the result's own peak
/// (which a step moves): what <c>image flatten --output-format</c> writes its picture copy by (#2202).
/// </summary>
[Collection("Imaging")]
public sealed class ImageOnUnitScaleOfTests
{
    [Fact]
    public void AnAduSourceDividesEverySampleOfTheResultByTheSourcesDivisor()
    {
        var unit = WorkbenchFixtures.Master(seed: 1);
        var source = unit.MultipliedBy(30000f, unit.ImageMeta with { UnitReferred = false }, unitReferred: false);
        source.IsUnitReferred.ShouldBeFalse("premise: the source is in ADU");
        // A result whose peak moved: here every sample scaled by 0.4, so its peak is not the source's peak.
        var result = source.MultipliedBy(0.4f, source.ImageMeta.Rescale(0.4f) with { UnitReferred = false }, unitReferred: false);
        var divisor = source.UnitScaleDivisor;
        divisor.ShouldBeGreaterThan(1f, "premise: an ADU source has a divisor above 1");
        Math.Abs(result.MaxValue / divisor - 1f).ShouldBeGreaterThan(1e-3f, "premise: the result's own peak is not the divisor, so a divide by the peak would differ");

        var shown = result.OnUnitScaleOf(source);

        shown.ShouldNotBeSameAs(result);
        // The flag itself, not IsUnitReferred: a peak at or under 2 reads as unit-referred with no card, so only the flag pins the argument.
        shown.SamplesAreUnitReferred.ShouldBeTrue("the copy's samples are labelled as on a unit scale");
        shown.IsUnitReferred.ShouldBeTrue("the copy is on a unit scale");
        shown.Shape.ShouldBe(result.Shape);
        var expected = result.GetChannelSpan(0);
        var actual = shown.GetChannelSpan(0);
        for (var i = 0; i < expected.Length; i++)
        {
            actual[i].ShouldBe(expected[i] / divisor, Math.Max(1e-6f, Math.Abs(expected[i] / divisor) * 1e-5f));
        }
    }

    [Fact]
    public void AUnitReferredSourceReturnsTheSameInstance()
    {
        var source = WorkbenchFixtures.Master(seed: 2);
        source.IsUnitReferred.ShouldBeTrue("premise: the fixture master is on a unit scale");

        source.OnUnitScaleOf(source).ShouldBeSameAs(source);
    }
}
