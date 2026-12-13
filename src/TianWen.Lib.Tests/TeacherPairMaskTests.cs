using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using Shouldly;
using TianWen.Lib.Imaging.Dataset;
using TianWen.Lib.Imaging.StarRemoval;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// The teacher pairs' loss mask (<see cref="TeacherPairMask"/>, #2738), which reproduces teacher_masks.py to the bit: its
/// clipped-top regions and zones, its galaxy ellipses and nucleus discs, the cache's keys digest and the keep file's layout.
/// </summary>
public class TeacherPairMaskTests : IDisposable
{
    private const int T = TeacherPairMask.Tile;
    private readonly TempFolders _temp = new();
    private readonly TeacherMaskRule _rule = TeacherMaskRule.Default;

    public void Dispose() => _temp.Dispose();

    private static Half[] Tile(int channels = 3) => new Half[channels * T * T];

    private static void Square(Half[] tile, int channel, int x0, int y0, int side)
    {
        for (var y = y0; y < y0 + side; y++)
        {
            for (var x = x0; x < x0 + side; x++)
            {
                tile[channel * T * T + y * T + x] = (Half)1.0f;
            }
        }
    }

    private bool[] StarMask(Half[] tile, int channels, out System.Collections.Generic.List<TeacherTop> tops)
    {
        var mask = new bool[T * T];
        tops = TeacherPairMask.Stars(tile, channels, _rule, mask);
        return mask;
    }

    [Fact]
    public void ATopJustUnderTheRadiusRuleCountsNothingAndJustOverCounts()
    {
        // pi * 8 * 8 = 201.06 pixels: 14 x 14 = 196 is under, 15 x 15 = 225 over.
        var under = Tile();
        Square(under, 0, 100, 100, 14);
        StarMask(under, 3, out var none).ShouldAllBe(static v => !v);
        none.ShouldBeEmpty();

        var over = Tile();
        Square(over, 0, 100, 100, 15);
        var mask = StarMask(over, 3, out var tops);
        tops.Count.ShouldBe(1);
        tops[0].Radius.ShouldBe(Math.Sqrt(225 / Math.PI), 1e-12);
        tops[0].CentreX.ShouldBe(107.0);
        tops[0].CentreY.ShouldBe(107.0);
        mask[107 * T + 107].ShouldBeTrue();
    }

    [Fact]
    public void TwoTopsTouchingOnlyAtACornerAreTwoRegions()
    {
        // 11 x 11 = 121 each: together 242 would pass the rule were the corner to join them (8-connectivity), apart each fails.
        var tile = Tile();
        Square(tile, 0, 50, 50, 11);
        Square(tile, 0, 61, 61, 11);
        StarMask(tile, 3, out var tops).ShouldAllBe(static v => !v);
        tops.ShouldBeEmpty();
    }

    [Fact]
    public void TheZoneReachesTwentyPlusSixRadii()
    {
        var tile = Tile();
        Square(tile, 0, 60, 100, 15);
        var mask = StarMask(tile, 3, out var tops);
        var reach = 20 + 6 * tops[0].Radius; // 70.8 px from the centre (67, 107)
        reach.ShouldBeInRange(70.0, 71.0);
        mask[107 * T + 67 + 70].ShouldBeTrue();
        mask[107 * T + 67 + 72].ShouldBeFalse();
        mask[(107 - 70) * T + 67].ShouldBeTrue();
        mask[(107 - 72) * T + 67].ShouldBeFalse();
    }

    [Fact]
    public void ATopInOneChannelOnlyCounts()
    {
        var tile = Tile();
        Square(tile, 2, 100, 100, 15);
        StarMask(tile, 3, out var tops);
        tops.Count.ShouldBe(1);
    }

    private static TeacherEllipse Circle(double x, double y, double a) => new("g", x, y, a, a, 0.0);

    private bool[] Galaxy(int cx, int cy, TeacherEllipse[] ellipses, TeacherNucleus[]? nuclei = null)
    {
        var mask = new bool[T * T];
        TeacherPairMask.Galaxies(cx, cy, ellipses, nuclei ?? [], _rule, mask);
        return mask;
    }

    [Fact]
    public void AGalaxyIsGrownByTheScale()
    {
        var mask = Galaxy(0, 0, [Circle(128, 128, 20)]); // 20 * 1.25 = 25
        mask[128 * T + 128 + 25].ShouldBeTrue();
        mask[128 * T + 128 + 26].ShouldBeFalse();
    }

    [Fact]
    public void ASmallGalaxyIsFlooredAtTheMinimumSemiAxis()
    {
        var mask = Galaxy(0, 0, [Circle(128, 128, 4)]); // 4 * 1.25 = 5, floored to 16
        mask[128 * T + 128 + 16].ShouldBeTrue();
        mask[128 * T + 128 + 17].ShouldBeFalse();
    }

    [Fact]
    public void TheMaximumSemiAxisIsTestedOnTheUnscaledAxis()
    {
        Galaxy(0, 0, [Circle(128, 128, 1001)]).ShouldAllBe(static v => !v);
        // 900 passes the cut though 900 * 1.25 does not.
        Galaxy(0, 0, [Circle(128, 128, 900)]).ShouldAllBe(static v => v);
    }

    [Fact]
    public void AGalaxyWhoseBoxMissesTheCellIsSkipped()
    {
        Galaxy(0, 0, [Circle(-100, 128, 20)]).ShouldAllBe(static v => !v);
        // the box test uses the grown semi-major axis on both axes: a box edge at ex + a2 = 0 still meets column 0
        Galaxy(0, 0, [Circle(-25, 128, 20)])[128 * T].ShouldBeTrue();
    }

    [Fact]
    public void ANucleusInsideTheGrownEllipseClearsItsDiscAndOneOutsideDoesNot()
    {
        var inside = Galaxy(0, 0, [Circle(128, 128, 40)], [new TeacherNucleus("n", 128, 128)]); // a2 = 50
        inside[128 * T + 128 + 8].ShouldBeFalse(); // 8 px is on the disc: put back
        inside[128 * T + 128 + 9].ShouldBeTrue();
        inside[128 * T + 128].ShouldBeFalse();

        // 52 px from the centre is outside the grown ellipse, so its disc (172 to 188) clears nothing
        var outside = Galaxy(0, 0, [Circle(128, 128, 40)], [new TeacherNucleus("n", 180, 128)]);
        outside[128 * T + 175].ShouldBeTrue();
    }

    [Fact]
    public void ANucleusClearsOnlyTheEllipseItIsInside()
    {
        var mask = Galaxy(0, 0, [Circle(60, 128, 40), Circle(200, 128, 40)], [new TeacherNucleus("n", 60, 128)]);
        mask[128 * T + 60].ShouldBeFalse();
        mask[128 * T + 200].ShouldBeTrue();
    }

    [Fact]
    public void TheKeysDigestMatchesPythonsJsonDumps()
    {
        var keys = new[]
        {
            new TeacherCacheKey("a\"b\\c", 1, -2),
            new TeacherCacheKey("é☃\U0001F600", 3, 4),
            new TeacherCacheKey("x\ty", 0, 0),
        };
        TeacherCache.PythonJson(keys).ShouldBe("[[\"a\\\"b\\\\c\",1,-2],[\"\\u00e9\\u2603\\ud83d\\ude00\",3,4],[\"x\\ty\",0,0]]");
        // python -I -c "import json,hashlib; ..." of the same list
        TeacherCache.KeysDigest(keys).ShouldBe("bb21cb63e0ca88be0fe8ba9226d7c213e875c31ffcdd88e9bb4a2f5d111e30cf");
    }

    [Fact]
    public void ARunWritesTheKeepFileAndASidecarCountingInsideTheBorderOnly()
    {
        var folder = _temp.Create("teachmask").FullName;
        var cache = Path.Combine(folder, "cache-teach");
        Directory.CreateDirectory(cache);
        const int cells = 3, slots = 2, channels = 3;
        File.WriteAllText(Path.Combine(cache, "meta.json"),
            "{\"cells\":3,\"draws\":2,\"slots\":2,\"channels\":3,\"train_cells\":2,\"keys\":[[\"s\",0,0],[\"s\",256,0],[\"t\",0,0]]}");
        var all = new Half[cells * slots * channels * T * T];
        // cell 1's input (slot 1) holds one big clipped top in channel 0
        var input = Tile();
        Square(input, 0, 100, 100, 15);
        input.CopyTo(all, ((1 * slots) + 1) * channels * T * T);
        File.WriteAllBytes(Path.Combine(cache, "tiles.f16"), MemoryMarshal.AsBytes(all.AsSpan()).ToArray());
        // session s has a galaxy at the corner of cell 0, so its rim-side pixels fall in the border and out of the count
        var ellipses = Path.Combine(folder, "ellipses.tsv");
        File.WriteAllText(ellipses, "# header\n\ns\tg\t5\t5\t4\t4\t0\t1\n");
        var nuclei = Path.Combine(folder, "nuclei.tsv");
        File.WriteAllText(nuclei, "s\tg\t200\t200\t1\t1\n");
        var outPath = Path.Combine(folder, "teach.keep.u8");

        var stats = TeacherMaskRun.Run(cache, ellipses, [nuclei], outPath, _rule, "20,6");

        var bytes = File.ReadAllBytes(outPath);
        bytes.Length.ShouldBe(cells * 2 * T * T);
        for (var c = 0; c < cells; c++)
        {
            bytes.AsSpan((c * 2) * T * T, T * T).SequenceEqual(bytes.AsSpan((c * 2 + 1) * T * T, T * T)).ShouldBeTrue();
        }
        long ZerosInside(int cell)
        {
            long n = 0;
            for (var y = 16; y < T - 16; y++)
            {
                for (var x = 16; x < T - 16; x++)
                {
                    n += bytes[cell * 2 * T * T + y * T + x] == 0 ? 1 : 0;
                }
            }
            return n;
        }
        // the galaxy (16 px floor) covers the cell's corner: mostly rim, which is not counted
        bytes[(0 * 2) * T * T + 5 * T + 5].ShouldBe((byte)0);
        stats.GalaxyCells.ShouldBe(1);
        stats.GalaxyPx.ShouldBe(ZerosInside(0));
        stats.StarCells.ShouldBe(1);
        stats.StarTrainCells.ShouldBe(1);
        stats.StarPx.ShouldBe(ZerosInside(1));
        stats.AnyPx.ShouldBe(ZerosInside(0) + ZerosInside(1) + ZerosInside(2));
        stats.AnyTrainPx.ShouldBe(ZerosInside(0) + ZerosInside(1));

        using var side = JsonDocument.Parse(File.ReadAllText(outPath + ".json"));
        var root = side.RootElement;
        root.GetProperty("cells").GetInt32().ShouldBe(3);
        root.GetProperty("draws").GetInt32().ShouldBe(2);
        root.GetProperty("cache").GetString().ShouldBe("cache-teach");
        root.GetProperty("keys_sha256").GetString().ShouldBe(TeacherCache.KeysDigest([new("s", 0, 0), new("s", 256, 0), new("t", 0, 0)]));
        root.GetProperty("any_px").GetInt64().ShouldBe(stats.AnyPx);
        root.GetProperty("star_px").GetInt64().ShouldBe(stats.StarPx);
        root.GetProperty("rule").GetProperty("star_reach").GetString().ShouldBe("20,6");
    }

    // ---- the big-star export and the exclusion list (#2738 points 2 and 3)

    private string MakeCache(string folder, string keysJson, int cells, int trainCells, params (int Cell, int X, int Y, int Side)[] tops)
    {
        var cache = Path.Combine(folder, "cache-teach");
        Directory.CreateDirectory(cache);
        File.WriteAllText(Path.Combine(cache, "meta.json"),
            $"{{\"cells\":{cells},\"draws\":1,\"slots\":2,\"channels\":3,\"train_cells\":{trainCells},\"keys\":{keysJson}}}");
        var all = new Half[cells * 2 * 3 * T * T];
        foreach (var (cell, x, y, side) in tops)
        {
            var input = Tile();
            Square(input, 0, x, y, side);
            input.CopyTo(all, ((cell * 2) + 1) * 3 * T * T);
        }
        File.WriteAllBytes(Path.Combine(cache, "tiles.f16"), MemoryMarshal.AsBytes(all.AsSpan()).ToArray());
        return cache;
    }

    private static string Empty(string folder, string name)
    {
        var path = Path.Combine(folder, name);
        File.WriteAllText(path, "");
        return path;
    }

    private static BigStarExport Export(string root, params string[] sessions)
        => new(root, s => Array.IndexOf(sessions, s) >= 0, (s, x, y) => Path.Combine(root, s, $"x{x}_y{y}.bigstar.f16"));

    private static void WritePlane(string path, Func<int, int, bool> on, int side = T)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var halves = new Half[side * side];
        for (var y = 0; y < side; y++)
        {
            for (var x = 0; x < side; x++)
            {
                halves[y * side + x] = on(x, y) ? (Half)1.0f : (Half)0.0f;
            }
        }
        File.WriteAllBytes(path, MemoryMarshal.AsBytes(halves.AsSpan()).ToArray());
    }

    private static byte[] Keep(string path, int cell) => File.ReadAllBytes(path).AsSpan(cell * T * T, T * T).ToArray();

    [Fact]
    public void APlaneCountsItsPixelsAgainInsideTheZoneAndNothingElseChanges()
    {
        var folder = _temp.Create("bigplane").FullName;
        var cache = MakeCache(folder, "[[\"s\",0,0]]", 1, 1, (0, 100, 100, 15));
        var plain = Path.Combine(folder, "plain.u8");
        var withPlane = Path.Combine(folder, "plane.u8");
        TeacherMaskRun.Run(cache, Empty(folder, "e.tsv"), [], plain, _rule, "20,6");
        var export = Path.Combine(folder, "export");
        WritePlane(Path.Combine(export, "s", "x0_y0.bigstar.f16"), (x, y) => Math.Abs(x - 107) <= 5 && Math.Abs(y - 107) <= 5);
        var stats = TeacherMaskRun.Run(cache, Empty(folder, "e.tsv"), [], withPlane, _rule, "20,6", bigStar: Export(export, "s"));
        var a = Keep(plain, 0);
        var b = Keep(withPlane, 0);
        var changed = 0;
        for (var i = 0; i < a.Length; i++)
        {
            var inPlane = Math.Abs(i % T - 107) <= 5 && Math.Abs(i / T - 107) <= 5;
            if (a[i] != b[i])
            {
                inPlane.ShouldBeTrue();
                a[i].ShouldBe((byte)0);
                b[i].ShouldBe((byte)1);
                changed++;
            }
            else if (inPlane)
            {
                a[i].ShouldBe((byte)1, "a plane pixel outside the zone was never left out");
            }
        }
        changed.ShouldBe(121);
        stats.BigStarCountedPx.ShouldBe(121);
        stats.BigStarCells.ShouldBe(1);
        using var side = JsonDocument.Parse(File.ReadAllText(withPlane + ".json"));
        side.RootElement.GetProperty("big_star_counted_px").GetInt64().ShouldBe(121);
        side.RootElement.GetProperty("big_star_export").GetString().ShouldBe(export);
        stats.Summary().ShouldContain("big-star export counts 121 px in 1 cells");
    }

    [Fact]
    public void GalaxyPixelsStayOutUnderAPlane()
    {
        var folder = _temp.Create("biggalaxy").FullName;
        var cache = MakeCache(folder, "[[\"s\",0,0]]", 1, 1, (0, 100, 100, 15));
        var ellipses = Path.Combine(folder, "ell.tsv");
        File.WriteAllText(ellipses, "s\tg\t107\t107\t10\t10\t0\t1\n"); // a 16 px floored disc on the top
        var export = Path.Combine(folder, "export");
        WritePlane(Path.Combine(export, "s", "x0_y0.bigstar.f16"), (_, _) => true);
        var outPath = Path.Combine(folder, "o.u8");
        TeacherMaskRun.Run(cache, ellipses, [], outPath, _rule, "20,6", bigStar: Export(export, "s"));
        var keep = Keep(outPath, 0);
        keep[107 * T + 107].ShouldBe((byte)0);
        keep[107 * T + 107 + 16].ShouldBe((byte)0);
        keep[107 * T + 107 + 30].ShouldBe((byte)1);
    }

    [Fact]
    public void AKeyWithNoPlaneKeepsItsZone()
    {
        var folder = _temp.Create("bignoplane").FullName;
        var cache = MakeCache(folder, "[[\"s\",0,0]]", 1, 1, (0, 100, 100, 15));
        var export = Path.Combine(folder, "export");
        Directory.CreateDirectory(Path.Combine(export, "s"));
        var plain = Path.Combine(folder, "p.u8");
        var with = Path.Combine(folder, "w.u8");
        TeacherMaskRun.Run(cache, Empty(folder, "e.tsv"), [], plain, _rule, "20,6");
        var stats = TeacherMaskRun.Run(cache, Empty(folder, "e.tsv"), [], with, _rule, "20,6", bigStar: Export(export, "s"));
        File.ReadAllBytes(with).ShouldBe(File.ReadAllBytes(plain));
        stats.BigStarCells.ShouldBe(0);
    }

    [Fact]
    public void AWrongSizedPlaneAndAnExportMissingASessionAreRefused()
    {
        var folder = _temp.Create("bigrefuse").FullName;
        var cache = MakeCache(folder, "[[\"s\",0,0],[\"t\",0,0]]", 2, 2);
        var export = Path.Combine(folder, "export");
        WritePlane(Path.Combine(export, "s", "x0_y0.bigstar.f16"), (_, _) => true, 128);
        var small = Should.Throw<InvalidDataException>(() => TeacherMaskRun.Run(cache, Empty(folder, "e.tsv"), [],
            Path.Combine(folder, "a.u8"), _rule, "20,6", bigStar: Export(export, "s", "t")));
        small.Message.ShouldContain("bytes");
        var missing = Should.Throw<InvalidDataException>(() => TeacherMaskRun.Run(cache, Empty(folder, "e.tsv"), [],
            Path.Combine(folder, "b.u8"), _rule, "20,6", bigStar: Export(export, "s")));
        missing.Message.ShouldContain("'t'");
    }

    [Fact]
    public void AnExclusionLeavesOutEveryCellWhoseWindowComesWithinTheRadius()
    {
        var folder = _temp.Create("exclude").FullName;
        // cells at x = 0 and 256 (window 256..511) and 600; the star is at x = 300, y = 100, radius 40
        var cache = MakeCache(folder, "[[\"s\",0,0],[\"s\",256,0],[\"s\",600,0],[\"t\",256,0]]", 4, 4);
        var tsv = Path.Combine(folder, "x.tsv");
        File.WriteAllText(tsv, "# comment\n\ns\t300\t100\t40\tstar\n");
        var outPath = Path.Combine(folder, "o.u8");
        var stats = TeacherMaskRun.Run(cache, Empty(folder, "e.tsv"), [], outPath, _rule, "20,6", excludePath: tsv);
        // cell 0's window ends at x = 255: 45 px from 300, outside 40; cell 1 holds the star; cell 2 starts at 600; session t is not named
        Keep(outPath, 0).ShouldAllBe(static v => v == 1);
        Keep(outPath, 1).ShouldAllBe(static v => v == 0);
        Keep(outPath, 2).ShouldAllBe(static v => v == 1);
        Keep(outPath, 3).ShouldAllBe(static v => v == 1);
        stats.ExcludedCells.ShouldBe(1);
        stats.ExcludedPx.ShouldBe((long)(T - 32) * (T - 32));
        stats.AnyPx.ShouldBe(stats.ExcludedPx);

        File.WriteAllText(tsv, "s\t300\t100\t45\tnear\n"); // 45 px reaches cell 0's last column at 255
        TeacherMaskRun.Run(cache, Empty(folder, "e.tsv"), [], outPath, _rule, "20,6", excludePath: tsv).ExcludedCells.ShouldBe(2);
        using var side = JsonDocument.Parse(File.ReadAllText(outPath + ".json"));
        side.RootElement.GetProperty("excluded_cells").GetInt32().ShouldBe(2);
        side.RootElement.GetProperty("exclude").GetString().ShouldBe(tsv);
    }

    [Fact]
    public void AnExclusionRowOfASessionTheCacheLacksIsRefused()
    {
        var folder = _temp.Create("excludetypo").FullName;
        var cache = MakeCache(folder, "[[\"s\",0,0]]", 1, 1);
        var tsv = Path.Combine(folder, "x.tsv");
        File.WriteAllText(tsv, "ss\t10\t10\t5\ttypo\n");
        Should.Throw<InvalidDataException>(() => TeacherMaskRun.Run(cache, Empty(folder, "e.tsv"), [], Path.Combine(folder, "o.u8"),
            _rule, "20,6", excludePath: tsv)).Message.ShouldContain("'ss'");
    }

    [Fact]
    public void WithNeitherOptionTheOutputAndSidecarAreTheOnesWithoutThem()
    {
        var folder = _temp.Create("neither").FullName;
        var cache = MakeCache(folder, "[[\"s\",0,0]]", 1, 1, (0, 100, 100, 15));
        var a = Path.Combine(folder, "a.u8");
        var b = Path.Combine(folder, "b.u8");
        TeacherMaskRun.Run(cache, Empty(folder, "e.tsv"), [], a, _rule, "20,6");
        TeacherMaskRun.Run(cache, Empty(folder, "e.tsv"), [], b, _rule, "20,6", bigStar: null, excludePath: null);
        File.ReadAllBytes(b).ShouldBe(File.ReadAllBytes(a));
        File.ReadAllText(b + ".json").ShouldBe(File.ReadAllText(a + ".json").Replace("\"a.u8\"", "\"b.u8\""));
        File.ReadAllText(a + ".json").ShouldNotContain("big_star");
        File.ReadAllText(a + ".json").ShouldNotContain("excluded");
    }
}
