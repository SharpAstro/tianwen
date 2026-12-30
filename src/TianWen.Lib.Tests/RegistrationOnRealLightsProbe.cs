using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using Shouldly;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Calibration;
using TianWen.Lib.Imaging.Stacking;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// Env-gated: how a folder of real lights registers. It says which try places each light and how much of its picture it shares with the reference (#1543), and how far the stars at the edge lie off
/// theirs by the place that a stack takes, by a shift, a turn and a scale fitted to every star, and by those with a shear. And which light shows its stars twice, whether or not it has a place.
///
/// <para>Set <c>TIANWEN_REGISTER_DIR</c> to the lights' folder, and <c>TIANWEN_REGISTER_FRAMES</c> to take only so many of them. The lights are read as they are, with no dark and no flat, so what the
/// detector takes for a star may differ a little from a stack's.</para>
/// </summary>
public sealed class RegistrationOnRealLightsProbe(ITestOutputHelper output)
{
    [Fact(Timeout = 1_200_000)]
    public async Task WhichTryPlacesWhichLight()
    {
        var folder = Environment.GetEnvironmentVariable("TIANWEN_REGISTER_DIR");
        Assert.SkipWhen(string.IsNullOrWhiteSpace(folder), "TIANWEN_REGISTER_DIR not set");
        var ct = TestContext.Current.CancellationToken;
        var most = int.TryParse(Environment.GetEnvironmentVariable("TIANWEN_REGISTER_FRAMES"), out var asked) ? asked : int.MaxValue;
        var files = Directory.EnumerateFiles(folder, "*.fit*", new EnumerationOptions { RecurseSubdirectories = true }).Order(StringComparer.OrdinalIgnoreCase).Take(most)
            .Select(static path => Image.TryReadFitsHeader(path, out var info) ? info : null).OfType<FrameInfo>().ToArray();
        Assert.SkipWhen(files.Length < 2, $"fewer than two lights in {folder}");

        var lights = new List<(string Name, StarList Stars, FrameMetrics Metrics, int Width, int Height)>();
        await foreach (var light in SideBySide.SelectAsync(files, 4, async (file, stop) =>
        {
            var raw = await file.LoadFullAsync(pooled: true, stop);
            var (stars, _) = await FrameRegistration.FindStarsAsync(raw, snrMin: 5f, minStars: 2000, cancellationToken: stop);
            var (width, height) = (raw.Width, raw.Height);
            raw.Release();
            return (Path.GetFileNameWithoutExtension(file.Path), stars, FrameRegistration.MetricsFrom(stars), width, height);
        }, ct))
        {
            lights.Add(light);
        }

        FrameRegistration.TryPickReference(lights, static light => FrameRegistration.ReferenceScore(light.Metrics), static light => light.Stars, out var reference).ShouldBeTrue();
        output.WriteLine($"{lights.Count} lights, reference {reference.Name}: {reference.Stars.Count} stars, {reference.Width} x {reference.Height}");
        using var loop = await RegisterLoop.CreateAsync(reference.Stars, FrameRegistration.DefaultQuadStars, reference.Width, reference.Height, ct);
        using var referenceStars = new SortedStarList(reference.Stars);
        var outcomes = new List<string>();
        var edges = new List<(float Today, float Turned, float Sheared)>();
        var twice = 0;
        foreach (var light in lights)
        {
            var apart = FrameRegistration.TwiceBy(light.Stars);
            twice += apart is null ? 0 : 1;
            if (light == reference || (light.Width, light.Height) != (reference.Width, reference.Height))
            {
                continue;
            }
            var attempt = await loop.RegisterAsync(light.Stars, light.Metrics, ct);
            var outcome = (attempt.Skip is RegisterLoop.SkipCause.None ? $"placed by {attempt.QuadStars} stars" : $"left out: {attempt.Skip}") + (apart is null ? "" : ", its stars shown twice");
            outcomes.Add(outcome);
            var place = attempt.Transform ?? attempt.FarOff;
            var edge = "";
            if (attempt.Transform is { } today)
            {
                using var stars = new SortedStarList(light.Stars);
                if (EdgeOff(stars, referenceStars, today, light.Width, light.Height) is { } off)
                {
                    edges.Add(off);
                    edge = $"; the stars at the edge lie {off.Today:F3} px off, {off.Turned:F3} without shear, {off.Sheared:F3} with a fitted one";
                }
            }
            output.WriteLine($"{light.Name}: {light.Stars.Count} stars, {outcome}" + (place is { } at
                ? $", {attempt.InCommon:P0} in common, {at.M31:F0}, {at.M32:F0} px off at {MathF.Atan2(at.M12, at.M11) * 180f / MathF.PI:F1} degrees" : "") + (apart is { } by ? $"; its stars twice, {by.X:F1}, {by.Y:F1} px apart" : "") + edge);
        }

        foreach (var outcome in outcomes.CountBy(static outcome => outcome).OrderByDescending(static each => each.Value))
        {
            output.WriteLine($"{outcome.Value} {outcome.Key}");
        }
        output.WriteLine($"{twice} of {lights.Count} show their stars twice");
        if (edges.Count > 0)
        {
            static float Middle(IEnumerable<float> values) => values.Order().ElementAt(values.Count() / 2);
            output.WriteLine($"at the edge, the middle light of {edges.Count}: {Middle(edges.Select(static e => e.Today)):F3} px off by the place a stack takes, "
                + $"{Middle(edges.Select(static e => e.Turned)):F3} without shear, {Middle(edges.Select(static e => e.Sheared)):F3} with a fitted one");
        }
    }

    // The middle distance from their counterparts of the quarter of the stars that lies farthest from the frame's middle. Every second pair is fitted to, the others judge.
    private static (float Today, float Turned, float Sheared)? EdgeOff(SortedStarList stars, SortedStarList others, Matrix3x2 today, int width, int height)
    {
        var there = others.Select(static star => new Vector2(star.XCentroid, star.YCentroid)).OrderBy(static at => at.X).ToArray();
        var across = Array.ConvertAll(there, static at => at.X);
        var middle = new Vector2(width / 2f, height / 2f);
        var pairs = new List<(Vector2 From, Vector2 To)>();
        foreach (var star in stars)
        {
            var from = new Vector2(star.XCentroid, star.YCentroid);
            var to = Vector2.Transform(from, today);
            var (nearest, hit) = (2f, -1);
            var i = Array.BinarySearch(across, to.X - nearest);
            for (i = i < 0 ? ~i : i; i < there.Length && across[i] <= to.X + 2f; i++)
            {
                if (Vector2.Distance(there[i], to) is var distance && distance < nearest)
                {
                    (nearest, hit) = (distance, i);
                }
            }
            if (hit >= 0)
            {
                pairs.Add((from - middle, there[hit]));
            }
        }
        if (pairs.Count < 100)
        {
            return null;
        }
        var fitted = pairs.Where(static (_, i) => i % 2 == 0).ToArray();
        var judges = pairs.Where(static (_, i) => i % 2 == 1).OrderByDescending(static pair => pair.From.LengthSquared()).Take(pairs.Count / 8).ToArray();
        var fromMiddle = Matrix3x2.CreateTranslation(middle) * today;
        return (Off(fromMiddle), Off(Fit(fitted, shear: false)), Off(Fit(fitted, shear: true)));

        float Off(Matrix3x2 place) => judges.Select(pair => Vector2.Distance(Vector2.Transform(pair.From, place), pair.To)).Order().ElementAt(judges.Length / 2);
    }

    // The least squares of a shift, a turn and a scale, or of any affine.
    private static Matrix3x2 Fit((Vector2 From, Vector2 To)[] pairs, bool shear)
    {
        var (from, to) = (Vector2.Zero, Vector2.Zero);
        foreach (var pair in pairs)
        {
            (from, to) = (from + (pair.From / pairs.Length), to + (pair.To / pairs.Length));
        }
        double xx = 0, xy = 0, yy = 0, xu = 0, xv = 0, yu = 0, yv = 0;
        foreach (var pair in pairs)
        {
            var (p, q) = (pair.From - from, pair.To - to);
            (xx, xy, yy) = (xx + ((double)p.X * p.X), xy + ((double)p.X * p.Y), yy + ((double)p.Y * p.Y));
            (xu, xv, yu, yv) = (xu + ((double)p.X * q.X), xv + ((double)p.X * q.Y), yu + ((double)p.Y * q.X), yv + ((double)p.Y * q.Y));
        }
        var determinant = (xx * yy) - (xy * xy);
        var turned = shear
            ? new Matrix3x2((float)(((xu * yy) - (yu * xy)) / determinant), (float)(((xv * yy) - (yv * xy)) / determinant),
                (float)(((yu * xx) - (xu * xy)) / determinant), (float)(((yv * xx) - (xv * xy)) / determinant), 0f, 0f)
            : new Matrix3x2((float)((xu + yv) / (xx + yy)), (float)((xv - yu) / (xx + yy)), (float)((yu - xv) / (xx + yy)), (float)((xu + yv) / (xx + yy)), 0f, 0f);
        turned.Translation = to - Vector2.Transform(from, turned);
        return turned;
    }
}
