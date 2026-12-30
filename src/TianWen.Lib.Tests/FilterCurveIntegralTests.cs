using System;
using System.Collections.Immutable;
using Shouldly;
using TianWen.Lib.Imaging;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>What a spectrum gives through a throughput is to the bit the sum over every Angstrom that is written out here, each value searched for by itself.</summary>
public class FilterCurveIntegralTests
{
    [Theory]
    [InlineData(1150.0, 25_000.0, 5.0, 3000.0, 11_000.0, 1.0)] // a spectrum of the library through a throughput on its Angstrom grid
    [InlineData(3000.3, 9000.7, 3.7, 3100.1, 8000.9, 0.31)] // starts whose steps do not land on each other, and several points to an Angstrom
    [InlineData(4000.0, 7000.0, 900.0, 4000.0, 7000.0, 750.0)] // a handful of points
    [InlineData(3000.0, 4000.0, 10.0, 3999.2, 6000.0, 10.0)] // hardly any wavelength in common: under one Angstrom
    [InlineData(3000.0, 4000.0, 10.0, 5000.0, 6000.0, 10.0)] // none
    public void ASpectrumThroughAThroughputIsTheSumOverItsAngstroms(double sedFrom, double sedTo, double sedStep, double tsysFrom, double tsysTo, double tsysStep)
    {
        var random = new Random(5);
        for (var trial = 0; trial < 8; trial++)
        {
            var (sed, tsys) = (Curve(random, sedFrom, sedTo, sedStep), Curve(random, tsysFrom, tsysTo, tsysStep));

            FilterCurve.IntegrateSedThroughput(sed, tsys).ShouldBe(StepByStep(sed, tsys));
        }
    }

    // Points at uneven distances, so that no search can be right by counting alone.
    private static FilterCurve Curve(Random random, double from, double to, double step)
    {
        var (wavelengths, throughputs) = (ImmutableArray.CreateBuilder<double>(), ImmutableArray.CreateBuilder<double>());
        for (var at = from; at < to; at += step * (0.2 + (1.6 * random.NextDouble())))
        {
            wavelengths.Add(at);
            throughputs.Add(random.NextDouble());
        }
        wavelengths.Add(to);
        throughputs.Add(random.NextDouble());
        return new FilterCurve("made up", "", wavelengths.ToImmutable(), throughputs.ToImmutable());
    }

    private static double StepByStep(FilterCurve sed, FilterCurve tsys)
    {
        var from = Math.Max(sed.WavelengthAt(0), tsys.WavelengthAt(0));
        var to = Math.Min(sed.WavelengthAt(sed.Count - 1), tsys.WavelengthAt(tsys.Count - 1));
        var flux = 0.0;
        for (var i = 0; from < to && i < (int)(to - from); i++)
        {
            var one = from + i;
            var next = one + 1;
            flux += ((sed.Interpolate(one) * tsys.Interpolate(one)) + (sed.Interpolate(next) * tsys.Interpolate(next))) * 0.5;
        }
        return flux;
    }
}
