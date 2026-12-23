using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Grading;
using TianWen.Lib.Imaging.Stacking;
using Xunit;
using static TianWen.Lib.Tests.SimulatedNights;

namespace TianWen.Lib.Tests;

/// <summary>
/// The tables of <c>docs/measurements/moonlit-sky-2026-12.md</c>: how many lights of a clear lunation the grade calls cloud, and how much of a cloud it
/// still calls, with the Moon read off the night (now) and left out of it (before). Set <c>TIANWEN_MOON_PROBE=1</c> to run it, and
/// <c>TIANWEN_MOON_PROBE_OUT</c> to a file to keep the tables; a plain <c>dotnet test</c> skips it.
/// </summary>
public sealed class MoonlitSkyProbe(ITestOutputHelper output)
{
    private static readonly double[] Sites = [18.5, 19.5, 20.5, 21.5, 22.0];
    private readonly StringBuilder _tables = new();

    private static readonly Func<LightGrade[], ImmutableArray<LightGradeReference>, LightGradeVerdict[]> Live = AsTheyLand;
    private static readonly Func<LightGrade[], ImmutableArray<LightGradeReference>, LightGradeVerdict[]> Whole = AllAtOnce;

    [Fact]
    public void WhatTheMoonRuleCallsAndWhatItMisses()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("TIANWEN_MOON_PROBE") == "1", "set TIANWEN_MOON_PROBE=1 to run this measurement");

        Within("As the lights land, 10 minute subs, 60 clear nights", Live, 60, 10);
        Within("The whole night at once, 5 minute subs, 120 clear nights", Whole, 120, 5);
        AgainstAnotherNight(200, 5);
        foreach (var (sub, nights) in new[] { (1, 30), (5, 120), (10, 150) })
        {
            Trend(sub, nights);
        }
        Cost();

        if (Environment.GetEnvironmentVariable("TIANWEN_MOON_PROBE_OUT") is { Length: > 0 } path)
        {
            File.WriteAllText(path, _tables.ToString());
        }
    }

    /// <summary>The night read against itself, and with five clear nights of the rig on file.</summary>
    private void Within(string title, Func<LightGrade[], ImmutableArray<LightGradeReference>, LightGradeVerdict[]> read, int nights, double sub)
    {
        Say($"\n### {title}\n\n| site (mag) | clear lights called before | now | now, rig on file | cloud still called, bank | to the end | since moonrise | with the rig on file, bank | to the end | since moonrise |\n|---|---|---|---|---|---|---|---|---|---|");
        foreach (var magnitude in Sites)
        {
            var rows = Enumerable.Range(0, nights).AsParallel().Select(n =>
            {
                var night = NightOf(magnitude, n, nights, sub);
                var onFile = OnFile(70_000 + 10 * n, Site.Of(magnitude, 300 + n), sub);
                int Called(LightGrade[] lights, bool[]? cloudy, ImmutableArray<LightGradeReference> references)
                    => read(lights, references).Where((v, i) => v.BrightSky && (cloudy is null || cloudy[i])).Count();
                var counts = new List<int> { Called(WithoutItsMoon(night), null, default), Called(night, null, default), Called(night, null, onFile) };
                foreach (var when in new[] { CloudOver.APassingBank, CloudOver.TheRestOfTheNight, CloudOver.SinceMoonrise })
                {
                    if (Clouded(new Random(9000 + n), night, when) is var (lights, cloudy))
                    {
                        counts.AddRange([Called(WithoutItsMoon(lights), cloudy, default), Called(lights, cloudy, default), Called(lights, cloudy, onFile)]);
                    }
                    else
                    {
                        counts.AddRange([0, 0, 0]);
                    }
                }
                return counts;
            }).ToArray();
            int Sum(int at) => rows.Sum(r => r[at]);
            string On(int at) => $"{Sum(at)} on {rows.Count(r => r[at] > 0)}";
            string Share(int of, int at) => Percent(Sum(at), Sum(of));
            Say($"| {Site1(magnitude)} | {On(0)} | {On(1)} | {On(2)} | {Share(3, 4)} | {Share(6, 7)} | {Share(9, 10)} | {Share(3, 5)} | {Share(6, 8)} | {Share(9, 11)} |");
        }
    }

    /// <summary>A whole night under one kind of sky against the rig's nights on file: is a clear one called cloud, and one twice as bright.</summary>
    private void AgainstAnotherNight(int nights, double sub)
    {
        Say($"\n### Against the rig's clear nights on file, {nights} nights\n\n| site (mag) | clear nights called cloud before | now | nights twice as bright called before | now |\n|---|---|---|---|---|");
        foreach (var magnitude in Sites)
        {
            var rows = Enumerable.Range(0, nights).AsParallel().Select(n =>
            {
                var site = Site.Of(magnitude, 9000 + n / 6);
                var onFile = OnFile(77_000 + n, site, sub);
                ImmutableArray<LightGradeReference> before = [.. onFile.Select(static r => r with { Moonlight = float.NaN, MoonResponse = float.NaN })];
                var random = new Random(88_000 + n);
                var night = Clear(random, site, random.Next(30), sub, Evening);
                LightGrade[] twice = [.. night.Select(static g => g with { SkyLevel = g.SkyLevel * 2 })];
                bool Called(LightGrade[] lights, ImmutableArray<LightGradeReference> references)
                    => AllAtOnce(lights, references).Count(static v => v.BrightSky && v.ReferenceNight != default) * 2 > lights.Length;
                return (Clear: Called(WithoutItsMoon(night), before), ClearNow: Called(night, onFile), Twice: Called(WithoutItsMoon(twice), before), TwiceNow: Called(twice, onFile));
            }).ToArray();
            Say($"| {Site1(magnitude)} | {rows.Count(static r => r.Clear)} | {rows.Count(static r => r.ClearNow)} | {rows.Count(static r => r.Twice)} | {rows.Count(static r => r.TwiceNow)} |");
        }
    }

    /// <summary>The sky's trend: alarms on clear nights, and what is seen of a haze's first hour, by what the Moon was doing as it began.</summary>
    private void Trend(int sub, int nights)
    {
        Say($"\n### The sky's trend, {sub} minute subs, {nights} clear nights\n\n| site (mag) | alarms before | now | 15 minutes or more before | now | haze seen in the dark, before / now | under the Moon | at moonrise |\n|---|---|---|---|---|---|---|---|");
        foreach (var magnitude in Sites)
        {
            var rows = Enumerable.Range(0, nights).AsParallel().Select(n =>
            {
                var night = NightOf(magnitude, n, nights, sub);
                var (hazy, from) = Hazed(new Random(9000 + n), night, sub);
                var to = Math.Min(hazy.Length, from + 60 / sub);
                bool[] before = [.. AsTheyLand(WithoutItsMoon(night)).Select(static v => v.SkyRising)], now = [.. AsTheyLand(night).Select(static v => v.SkyRising)];
                var kind = !night[from].Covariates.MoonUp ? 0 : from > 0 && !night[from - 1].Covariates.MoonUp ? 2 : 1;
                return (Before: before, Now: now, Kind: kind, Hour: to - from,
                    SeenBefore: AsTheyLand(WithoutItsMoon(hazy))[from..to].Count(static v => v.SkyRising), SeenNow: AsTheyLand(hazy)[from..to].Count(static v => v.SkyRising));
            }).ToArray();
            string On(Func<(bool[] Before, bool[] Now, int Kind, int Hour, int SeenBefore, int SeenNow), bool[]> of)
                => $"{rows.Sum(r => of(r).Count(static x => x))} on {rows.Count(r => of(r).Any(static x => x))}";
            string Seen(int kind) => $"{Percent(rows.Where(r => r.Kind == kind).Sum(static r => r.SeenBefore), rows.Where(r => r.Kind == kind).Sum(static r => r.Hour))} / "
                + Percent(rows.Where(r => r.Kind == kind).Sum(static r => r.SeenNow), rows.Where(r => r.Kind == kind).Sum(static r => r.Hour));
            Say($"| {Site1(magnitude)} | {On(static r => r.Before)} | {On(static r => r.Now)} | {rows.Count(r => LongestSpell(r.Before, sub) >= 15)} | {rows.Count(r => LongestSpell(r.Now, sub) >= 15)} | {Seen(0)} | {Seen(1)} | {Seen(2)} |");
        }
    }

    /// <summary>What the first verdict of a new snapshot costs, which builds its baselines, with the Moon and without.</summary>
    private void Cost()
    {
        Say("\n### The first verdict of a new snapshot (its baselines), least of 40 builds\n\n| lights | without the Moon | with it |\n|---|---|---|");
        foreach (var count in new[] { 100, 300, 1000 })
        {
            var night = Clear(new Random(1), Site.Of(21.5, 1), 17, 540.0 / count, Evening);
            string Least(LightGrade[] lights)
            {
                var least = double.MaxValue;
                for (var n = 0; n < 40; n++)
                {
                    var grades = Table(lights);
                    var watch = Stopwatch.StartNew();
                    LightGrading.Verdict(grades, lights[0], selfFit: false);
                    least = Math.Min(least, watch.Elapsed.TotalMilliseconds);
                }
                return string.Create(CultureInfo.InvariantCulture, $"{least:0.00} ms");
            }
            Say($"| {night.Length} | {Least(WithoutItsMoon(night))} | {Least(night)} |");
        }
    }

    private static LightGrade[] NightOf(double magnitude, int n, int nights, double sub)
        => Clear(new Random(5000 + n), Site.Of(magnitude, 300 + n), n % 30 * 29.53 / 30, sub, Evening);

    private static string Site1(double magnitude) => magnitude.ToString("0.0", CultureInfo.InvariantCulture);

    private static string Percent(int part, int whole) => whole > 0 ? string.Create(CultureInfo.InvariantCulture, $"{100.0 * part / whole:0} %") : "none";

    private void Say(string line)
    {
        output.WriteLine(line);
        _tables.Append(line).Append('\n');
    }
}
