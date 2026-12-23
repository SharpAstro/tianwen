using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Shouldly;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Astrometry.Catalogs;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Optics;
using TianWen.Lib.Imaging.Planetary;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// The planetary Fourier work and the wavelet layers work in <see cref="ScratchMemory"/> (#2895). A 256-wide grid is a megabyte, a derived
/// sharpening takes hundreds of them, and made anew each time they took one viewer test's heap to 2.7 GB with 52 MB of it in use. Two things
/// have to hold for each routine: its answer does not depend on what a block held before, and it allocates what it hands back and little else.
/// </summary>
public class PlanetaryScratchTests
{
    private const int Width = 96, Height = 90;
    private const double Wavelength = 650e-9, Scale = 0.35;
    private static readonly Pupil Telescope = new(0.254, ObstructionRatio: 0.23);
    private static readonly MetricDisk Disk = new(47.5, 44.5, 34);
    private static readonly float[] Plane = Planet(Width, Height, 34, seed: 5);
    private static readonly float[] Truth = Planet(Width, Height, 34, seed: 6);
    // A smaller planet, so that there is sky about it, and two moons in that.
    private static readonly MetricDisk SmallDisk = new(47.5, 44.5, 16);
    private static readonly float[] WithMoons = Spotted(Planet(Width, Height, 16, seed: 5), (8, 9, 0.5), (87, 80, 0.3));
    // Wide enough that its padded grid is transformed on every core (Fft2D.EveryCoreFrom).
    private static readonly float[] WidePlane = Planet(400, 380, 150, seed: 7);
    private static readonly PlanetMap Uniform = new([.. Enumerable.Repeat(1f, 36 * 18)], 36, 18);
    private static readonly PlanetAspect Jupiter = PhysicalEphemeris.Compute(CatalogIndex.Jupiter, new DateTimeOffset(2024, 12, 15, 12, 56, 44, TimeSpan.Zero));

    // Each routine that works on a Fourier grid, and the most bytes a call may allocate on its caller's thread. The smallest grid here,
    // 128 samples wide, is 256 KB of Complex, so one grid made anew breaks any of these.
    private static readonly Dictionary<string, (Func<Array> Run, int AllowedBytes)> Routines = new()
    {
        ["a plane through a transfer"] = (() => PlanetaryInverse.Apply(Plane, Width, Height, Seeing), 60_000),
        ["a plane through a transfer of two axes"] = (() => PlanetaryInverse.Apply(Plane, Width, Height, (fx, fy) => Seeing(Math.Sqrt((fx * fx) + (2 * fy * fy)))), 60_000),
        ["a wide plane, on every core"] = (() => PlanetaryInverse.Apply(WidePlane, 400, 380, Seeing), 700_000),
        ["a stack's transfer against its truth"] = (() => Copy(PlanetaryInverse.Measure(Plane, Truth, Width, Height)), 30_000),
        ["the white noise"] = (() => new[] { PlanetaryInverse.WhiteNoise(Plane, Width, Height) }, 10_000),
        ["the power-law prior"] = (() => Pair(PlanetaryInverse.PowerLawPrior(Plane, Width, Height, Seeing, 1e-6)), 20_000),
        ["Wiener"] = (() => PlanetaryInverse.Wiener(Plane, Width, Height, Seeing, 1e-3), 60_000),
        ["Wiener under a power law"] = (() => PlanetaryInverse.WienerPowerLaw(Plane, Width, Height, Seeing, 1e-3, 3, 1e-6, 1), 60_000),
        ["Richardson-Lucy, three steps"] = (() => Lucy(3), 450_000),
        // Worked out anew: asked for again, a curve is handed back (DiffractionCurves) and no grid is needed.
        ["a pupil's diffraction"] = (() => Copy(PlanetaryInverse.WorkOutDiffraction(Telescope, Wavelength, Scale, null)), 100_000),
        ["a pupil's diffraction on a window's reach"] = (() => Copy(PlanetaryInverse.WorkOutDiffraction(Telescope, Wavelength, Scale, Width)), 300_000),
        ["the power ring by ring"] = (() => PlanetaryWaveletGains.RingPower(Plane, Width, Height).ToArray(), 20_000),
        ["the composite kernel's rows"] = (() => PlanetaryDering.CompositeRows(Seeing, 4).Rows.SelectMany(row => row).ToArray(), 200_000),
        // The scene on its fine grid and what the pupil makes of it are planes of its own, 192 by 180 here; the two Fourier grids are not.
        ["a planet through a pupil"] = (() => PlanetaryRender.RenderDiffracted(Uniform, Jupiter, new DiskPlacement(47.5, 44.5, 34, 12), Width, Height, 0.95, Telescope, Wavelength, Scale), 1_000_000),
        ["the moons"] = (() => PlanetaryMetrics.CompactSources(WithMoons, Width, Height, SmallDisk).SelectMany(at => new double[] { at.X, at.Y }).ToArray(), 40_000),
        ["the layers sharpened"] = (() => PlanetaryDering.Sharpen(Plane, Width, Height, [1.6, 1.4, 1.2, 1.1], [0.001, 0, 0, 0]), 120_000),
        ["the gains on the layers"] = (() => PlanetaryWaveletGains.Apply(Plane, Width, Height, [1.6, 1.4, 1.2]), 120_000),
        // Seven splits into four layers, 173 KB of planes each, and what running each split's rows and columns on every core takes.
        ["the gains' normal equations"] = (() => Equations(PlanetaryCeilings.JointNormalEquations(Plane, Truth, Width, Height, Disk, 4)), 300_000),
    };

    public static TheoryData<string> EachRoutine => [.. Routines.Keys];


    [Theory]
    [MemberData(nameof(EachRoutine))]
    public void AnAnswerDoesNotDependOnWhatARentedGridHeldBefore(string routine)
    {
        var run = Routines[routine].Run;
        var first = Cells(run());
        ScratchMemory.StartsAsNaN = true;
        double[] second;
        try
        {
            second = Cells(run());
        }
        finally
        {
            ScratchMemory.StartsAsNaN = false;
        }

        first.Length.ShouldBeGreaterThan(0);
        first.Count(double.IsFinite).ShouldBe(first.Length, "every value is a number, or the comparison says nothing");
        second.Length.ShouldBe(first.Length);
        var changed = Enumerable.Range(0, first.Length).Count(i => BitConverter.DoubleToInt64Bits(first[i]) != BitConverter.DoubleToInt64Bits(second[i]));
        changed.ShouldBe(0, $"of {first.Length} values, with every block full of NaN to begin with");
    }

    [Theory]
    [MemberData(nameof(EachRoutine))]
    public void ACallAllocatesWhatItHandsBackAndNoGrid(string routine)
    {
        var (run, allowed) = Routines[routine];
        run();
        var least = AllocationReadings.Least(() => run().Length, out _, out var readings);
        TestContext.Current.TestOutputHelper?.WriteLine($"{least:N0} bytes, at most {allowed:N0} allowed; the readings: {string.Join(", ", readings.Select(r => r.ToString("N0")))}");
        least.ShouldBeLessThan(allowed);
    }

    private static double Seeing(double f) => Math.Exp(-2 * Math.PI * Math.PI * 1.2 * 1.2 * f * f);

    private static float[] Lucy(int steps)
    {
        float[] last = [];
        PlanetaryInverse.RichardsonLucy(Plane, Width, Height, Seeing, steps, (_, plane) => last = plane);
        return last;
    }

    private static double[] Copy(RadialTransfer transfer) => [.. transfer.Values];

    private static double[] Pair((double First, double Second) pair) => [pair.First, pair.Second];

    private static double[] Equations((double[,] A, double[] B) equations) => [.. equations.A.Cast<double>(), .. equations.B];

    private static double[] Cells(Array answer) => answer switch
    {
        float[] floats => Array.ConvertAll(floats, value => (double)value),
        double[] doubles => doubles,
        _ => throw new ArgumentException($"An answer of {answer.GetType()} is not read here.", nameof(answer)),
    };

    // A disk with a texture on it, on a sky of zero.
    private static float[] Planet(int width, int height, double radius, int seed)
    {
        var random = new Random(seed);
        var plane = new float[width * height];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var (dx, dy) = (x - ((width - 1) / 2.0), y - ((height - 1) / 2.0));
                var texture = 0.8 + (0.1 * Math.Sin(dy / 3)) + (0.05 * (random.NextDouble() - 0.5));
                plane[(y * width) + x] = (float)((dx * dx) + (dy * dy) < radius * radius ? texture : 0);
            }
        }
        return plane;
    }

    // The plane with a small round spot of a height at each place.
    private static float[] Spotted(float[] plane, params ReadOnlySpan<(int X, int Y, double Peak)> spots)
    {
        float[] spotted = [.. plane];
        foreach (var (atX, atY, peak) in spots)
        {
            for (var y = atY - 4; y <= atY + 4; y++)
            {
                for (var x = atX - 4; x <= atX + 4; x++)
                {
                    spotted[(y * Width) + x] += (float)(peak * Math.Exp(-(((x - atX) * (x - atX)) + ((y - atY) * (y - atY))) / 3.0));
                }
            }
        }
        return spotted;
    }
}
