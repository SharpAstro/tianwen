using System.Collections.Generic;
using Shouldly;
using TianWen.Lib.Imaging.Optics;
using TianWen.Lib.Imaging.Planetary;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// The curves a sharpening asks for again and again are worked out once (<see cref="DiffractionCurves"/>, #2895): 25 asked for in one of the
/// viewer's tests were 4 different ones, and working the same ones out again took most of that test's time.
/// </summary>
public class DiffractionCurvesTests
{
    private static readonly DiffractionCurves.Asked Green = new(new Pupil(0.28, 0.34), 530e-9, 0.1, 512);

    // The curve is a fresh object every time it is worked out, so the same object back is one that was kept.
    private static (DiffractionCurves Curves, List<DiffractionCurves.Asked> WorkedOut) Keeping(int kept)
    {
        var workedOut = new List<DiffractionCurves.Asked>();
        var curves = new DiffractionCurves(kept, asked =>
        {
            workedOut.Add(asked);
            return new RadialTransfer([1, asked.WavelengthM * 1e9, 0], 1);
        });
        return (curves, workedOut);
    }

    [Fact]
    public void ACurveAskedForAgainIsHandedBack()
    {
        var (curves, workedOut) = Keeping(3);

        var first = curves.Of(Green);
        curves.Of(Green with { WavelengthM = 650e-9 });

        curves.Of(Green).ShouldBeSameAs(first);
        workedOut.Count.ShouldBe(2);
    }

    [Fact]
    public void AnythingElseInTheQuestionIsAnotherCurve()
    {
        var (curves, workedOut) = Keeping(8);
        DiffractionCurves.Asked[] others =
        [
            Green with { Pupil = new Pupil(0.28) },
            Green with { Pupil = new Pupil(0.28, 0.34, Vanes: 4, VaneWidthM: 0.001) },
            Green with { WavelengthM = 531e-9 },
            Green with { ArcsecPerPixel = 0.1001 },
            Green with { ReachPx = 256 },
            Green with { ReachPx = null },
        ];

        var green = curves.Of(Green);
        foreach (var other in others)
        {
            curves.Of(other).ShouldNotBeSameAs(green, other.ToString());
        }

        workedOut.ShouldBe([Green, .. others]);
    }

    [Fact]
    public void OnlyTheLastFewAreKept()
    {
        var (curves, workedOut) = Keeping(2);
        var (red, blue) = (Green with { WavelengthM = 650e-9 }, Green with { WavelengthM = 450e-9 });

        curves.Of(Green);
        curves.Of(red);
        curves.Of(blue);
        curves.Of(red);
        curves.Of(blue);
        workedOut.ShouldBe([Green, red, blue], "the two last ones are kept");

        curves.Of(Green);
        workedOut.ShouldBe([Green, red, blue, Green], "the one before them had gone");
    }

    [Fact]
    public void TheSharpeningsCurveIsKept()
    {
        // A wavelength no other test asks for, since the kept curves are the process's: this one can only be the first call's own.
        var pupil = new Pupil(0.2801, 0.3401);

        var first = PlanetaryInverse.Diffraction(pupil, 531.25e-9, 0.1, reachPx: 64);

        PlanetaryInverse.WorkOutDiffraction(pupil, 531.25e-9, 0.1, 64).Values.ShouldBe(first.Values);
        first.At(0).ShouldBe(1, 1e-12);
    }
}
