using System;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Shouldly;
using TianWen.Lib.Imaging.Dataset;
using TianWen.Lib.Imaging.StarRemoval;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// What the truth plates keep because the star catalogue has no star there is out of the real-photo pairs' loss (<see cref="TeacherMaskKnots"/>, #2948):
/// the older models whose pictures are those pairs' answers took it for stars.
/// </summary>
public class TeacherMaskKnotsTests : IDisposable
{
    private const int T = TeacherPairMask.Tile;
    private const double Fwhm = 3.0;
    private readonly TempFolders _temp = new();

    public void Dispose() => _temp.Dispose();

    private static FittedStar Source(float x, float y, StarFitOutcome outcome, CatalogueWord word) =>
        new(x, y, 30f, 0.05f, 1.6f, 0.02f, 0.002f, outcome, false, false, 0f, 0f, false, 0f, Catalogue: word);

    /// <summary>A cache of three cells of the session "s" (the second beside the first, the third far off), two draws each, and a mask for it that counts
    /// everywhere but in one row.</summary>
    private static async Task<(string Cache, string Keep)> CacheAsync(string folder, string? keysDigest = null)
    {
        var cache = Path.Combine(folder, "cache-teach");
        Directory.CreateDirectory(cache);
        await File.WriteAllTextAsync(Path.Combine(cache, "meta.json"),
            "{\"cells\":3,\"draws\":2,\"slots\":2,\"channels\":3,\"train_cells\":3,\"keys\":[[\"s\",1000,500],[\"s\",1256,500],[\"s\",3000,3000]]}", TestContext.Current.CancellationToken);
        var mask = Enumerable.Repeat((byte)1, 3 * 2 * T * T).ToArray();
        for (var plane = 0; plane < 6; plane++)
        {
            mask.AsSpan((plane * T * T) + (200 * T), T).Clear();
        }
        var keep = Path.Combine(folder, "teach.keep.u8");
        await File.WriteAllBytesAsync(keep, mask, TestContext.Current.CancellationToken);
        var digest = keysDigest ?? TeacherCache.KeysDigest([new("s", 1000, 500), new("s", 1256, 500), new("s", 3000, 3000)]);
        await File.WriteAllTextAsync(keep + ".json", $"{{\"cells\":3,\"keys_sha256\":\"{digest}\",\"rule\":{{\"top_level\":0.95}}}}", TestContext.Current.CancellationToken);
        return (cache, keep);
    }

    private static async Task<string> PlatesAsync(string folder, string name, params FittedStar[] stars)
    {
        var root = Path.Combine(folder, name);
        var plates = Path.Combine(root, "plates");
        Directory.CreateDirectory(plates);
        var stem = DatasetPlateRepair.StemOf("s");
        await StarlessCatalogue.WriteAsync(StarlessCatalogue.PathFor(plates, stem), [.. stars], TestContext.Current.CancellationToken);
        var channel = new FieldChannelProfile(MoffatPsf.AlphaFor(Fwhm, 3.0), 3.0, 1.5, ImmutableArray<float>.Empty);
        await StarlessFieldProfile.WriteAsync(StarlessFieldProfile.PathFor(plates, stem), new StarlessFieldProfile([channel, channel, channel], channel), TestContext.Current.CancellationToken);
        return root;
    }

    [Fact(Timeout = 60_000)]
    public async Task WhatTheCatalogueHasNoStarForIsOutOfTheLossAndNothingElseIs()
    {
        var folder = _temp.Create("teachknots").FullName;
        var (cache, keep) = await CacheAsync(folder);
        var before = await File.ReadAllBytesAsync(keep, TestContext.Current.CancellationToken);
        var galaxy = Source(1100, 600, StarFitOutcome.Knot, CatalogueWord.NoStar);
        var onTheSeam = Source(1256, 640, StarFitOutcome.Knot, CatalogueWord.NoStar);
        var plates = await PlatesAsync(folder, "plates-root", galaxy, onTheSeam,
            Source(1150, 550, StarFitOutcome.Subtracted, CatalogueWord.Star), Source(1050, 700, StarFitOutcome.Knot, CatalogueWord.Star),
            Source(1200, 700, StarFitOutcome.Knot, CatalogueWord.Silent), Source(1050, 540, StarFitOutcome.Subtracted, CatalogueWord.NoStar));
        var outPath = Path.Combine(folder, "teach-knots.keep.u8");

        var stats = await TeacherMaskKnots.LeaveOutAsync(cache, keep, [Path.Combine(folder, "nothing-here"), plates], outPath, TestContext.Current.CancellationToken);

        var after = await File.ReadAllBytesAsync(outPath, TestContext.Current.CancellationToken);
        after.Length.ShouldBe(before.Length);
        (await File.ReadAllBytesAsync(keep, TestContext.Current.CancellationToken)).ShouldBe(before, "the mask it starts from stays as it is");
        var radius = PlateSpotRepair.KeptRadiusPx(galaxy, Fwhm);
        radius.ShouldBeGreaterThan(2.0);
        var counted = 0L;
        (int X, int Y)[] cells = [(1000, 500), (1256, 500), (3000, 3000)];
        for (var plane = 0; plane < 6; plane++)
        {
            var (x0, y0) = cells[plane / 2];
            for (var at = 0; at < T * T; at++)
            {
                var (x, y) = ((at % T) + x0, (at / T) + y0);
                var inDisc = Math.Pow(x - 1100, 2) + Math.Pow(y - 600, 2) <= radius * radius || Math.Pow(x - 1256, 2) + Math.Pow(y - 640, 2) <= radius * radius;
                var i = (plane * T * T) + at;
                after[i].ShouldBe(inDisc ? (byte)0 : before[i], $"cell {plane / 2}, draw {plane % 2}, frame pixel {x}, {y}");
                var inside = at % T is >= 16 and < T - 16 && at / T is >= 16 and < T - 16;
                counted += plane % 2 == 0 && inside && before[i] != 0 && inDisc ? 1 : 0;
            }
        }
        stats.ShouldBe(new TeacherMaskKnotsStats(3, 2, 3, counted), "the galaxy on the first cell, and the one on the seam on both");
        counted.ShouldBeGreaterThan(10);

        using var note = JsonDocument.Parse(await File.ReadAllTextAsync(outPath + ".json", TestContext.Current.CancellationToken));
        note.RootElement.GetProperty("rule").GetProperty("top_level").GetDouble().ShouldBe(0.95, "the first mask's note is kept");
        note.RootElement.GetProperty("keys_sha256").GetString().ShouldBe(TeacherCache.KeysDigest([new("s", 1000, 500), new("s", 1256, 500), new("s", 3000, 3000)]));
        note.RootElement.GetProperty("kept_knots").GetProperty("px").GetInt64().ShouldBe(counted);
    }

    [Fact(Timeout = 60_000)]
    public async Task APhotoWithoutATableOrWithOneThatNeverAskedTheCatalogueIsRefused()
    {
        var folder = _temp.Create("teachknots-refused").FullName;
        var (cache, keep) = await CacheAsync(folder);
        var outPath = Path.Combine(folder, "out.keep.u8");
        var ct = TestContext.Current.CancellationToken;

        (await Should.ThrowAsync<InvalidDataException>(() => TeacherMaskKnots.LeaveOutAsync(cache, keep, [Path.Combine(folder, "none")], outPath, ct)))
            .Message.ShouldContain("no star table");
        var old = await PlatesAsync(folder, "old", Source(1100, 600, StarFitOutcome.Knot, CatalogueWord.Silent), Source(1150, 550, StarFitOutcome.Subtracted, CatalogueWord.Silent));
        (await Should.ThrowAsync<InvalidDataException>(() => TeacherMaskKnots.LeaveOutAsync(cache, keep, [old], outPath, ct)))
            .Message.ShouldContain("was not asked");
        File.Exists(outPath).ShouldBeFalse("a refused run writes no mask");
    }

    [Fact(Timeout = 60_000)]
    public async Task AMaskOfAnotherCacheOrOfAnotherSizeIsRefusedAndNoneIsWrittenOver()
    {
        var folder = _temp.Create("teachknots-other").FullName;
        var (cache, keep) = await CacheAsync(folder, keysDigest: "0000");
        var plates = await PlatesAsync(folder, "plates-root", Source(1100, 600, StarFitOutcome.Knot, CatalogueWord.NoStar));
        var outPath = Path.Combine(folder, "out.keep.u8");
        var ct = TestContext.Current.CancellationToken;

        (await Should.ThrowAsync<InvalidDataException>(() => TeacherMaskKnots.LeaveOutAsync(cache, keep, [plates], outPath, ct)))
            .Message.ShouldContain("another cache");
        (cache, keep) = await CacheAsync(folder);
        (await Should.ThrowAsync<InvalidDataException>(() => TeacherMaskKnots.LeaveOutAsync(cache, keep, [plates], keep, ct)))
            .Message.ShouldContain("not written over");
        var meta = await File.ReadAllBytesAsync(Path.Combine(cache, "meta.json"), ct);
        (await Should.ThrowAsync<InvalidDataException>(() => TeacherMaskKnots.LeaveOutAsync(cache, keep, [plates], Path.Combine(cache, "meta.json"), ct)))
            .Message.ShouldContain("never written to");
        (await File.ReadAllBytesAsync(Path.Combine(cache, "meta.json"), ct)).ShouldBe(meta, "the cache is only read");
        await File.WriteAllBytesAsync(keep, new byte[T * T], ct);
        (await Should.ThrowAsync<InvalidDataException>(() => TeacherMaskKnots.LeaveOutAsync(cache, keep, [plates], outPath, ct)))
            .Message.ShouldContain("bytes");
    }
}
