using NSubstitute;
using Shouldly;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using TianWen.AI.Imaging;
using TianWen.Cli;
using TianWen.Lib.Imaging;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// <c>dataset check-training</c> (#2813) on tiles written by hand, one fault at a time: each test takes data that passes against itself, puts
/// in one fault a round was once trained on, and asks that the check stops it and names it.
/// </summary>
public sealed class TrainingDataCheckTests : IDisposable
{
    private const int Size = 256;
    private static readonly string[] Nights = ["cam/L/Nebula/2026-01-01|cam|Nebula|L", "cam/L/Galaxy/2026-01-02|cam|Galaxy|L"];
    private readonly TempFolders _folders = new();

    public void Dispose() => _folders.Dispose();

    /// <summary>What one draw is made of; the defaults are data that may be trained on.</summary>
    private sealed record Draw
    {
        /// <summary>How deep the answer is dug under each bright star, in the answer's noise.</summary>
        public float Pit { get; init; }

        /// <summary>How much of the bright core's glow the input holds and the answer does not.</summary>
        public float Glow { get; init; }

        /// <summary>A star as wide as the tile in this many of every ten draws.</summary>
        public int Giants { get; init; }

        /// <summary>The height of a pixel grid in the input, in its noise.</summary>
        public float Grid { get; init; }

        /// <summary>How far the answer's red stands higher on one row of pixels than on the next, in its noise; the inputs are made of it.</summary>
        public float Stripes { get; init; }

        /// <summary>No star is drawn at all: the input is the answer.</summary>
        public bool Starless { get; init; }

        /// <summary>How much brighter the five stars are drawn.</summary>
        public float Brighter { get; init; } = 1f;

        /// <summary>The share of draws whose catalogue planes are blank, in tenths.</summary>
        public int Blank { get; init; }
    }

    private string Export(string name, Draw draw, string[]? nights = null, int cells = 5, Action<string>? spoil = null)
    {
        var root = Path.Combine(_folders.Create("check-").FullName, name);
        var rows = new List<string>();
        var made = 0;
        foreach (var night in nights ?? Nights)
        {
            var folder = $"tiles/{DatasetTileExporter.Sanitize(night)}";
            Directory.CreateDirectory(Path.Combine(root, folder));
            for (var cell = 0; cell < cells; cell++)
            {
                var rng = new Random((cell * 7) + 1);
                var answer = new float[3][];
                for (var c = 0; c < 3; c++)
                {
                    answer[c] = new float[Size * Size];
                    for (var i = 0; i < answer[c].Length; i++)
                    {
                        answer[c][i] = 0.25f + (0.01f * Noise(rng));
                    }
                }
                for (var i = 0; i < Size * Size; i++)
                {
                    answer[0][i] += (i / Size & 1) == 0 ? 0.005f * draw.Stripes : -0.005f * draw.Stripes;
                }
                // A bright core the model must leave alone, and five bright stars it must take, on their own sky.
                Add(answer, 70, 70, (r, _) => 0.6f * MathF.Exp(-(r * r) / (2 * 14f * 14f)));
                (int X, int Y)[] stars = [(190, 40), (200, 120), (190, 200), (120, 200), (40, 200)];
                foreach (var (x, y) in stars)
                {
                    Add(answer, x, y, (r, _) => r <= 4 ? -0.01f * draw.Pit : 0f);
                }
                Write(root, $"{folder}/x{cell}_y0_master.f16", answer);
                rows.Add(Row(night, cell, "master", $"{folder}/x{cell}_y0_master.f16", null));
                for (var d = 0; d < 4; d++, made++)
                {
                    var input = answer.Select(static p => (float[])[.. p]).ToArray();
                    foreach (var (x, y) in draw.Starless ? [] : stars)
                    {
                        Add(input, x, y, (r, _) => draw.Brighter * 0.6f * MathF.Exp(-(r * r) / (2 * 2f * 2f)));
                    }
                    Add(input, 70, 70, (r, _) => draw.Glow * MathF.Exp(-(r * r) / (2 * 30f * 30f)));
                    if (made % 10 < draw.Giants)
                    {
                        Add(input, 128, 128, static (r, _) => 0.3f * MathF.Exp(-r / 90f));
                    }
                    Add(input, 0, 0, (_, at) => (at.X & 1) == 0 && (at.Y & 1) == 0 ? 0.01f * draw.Grid : -0.01f * draw.Grid / 3f);
                    var file = $"{folder}/x{cell}_y0_deg{d:D3}.f16";
                    Write(root, file, input);
                    rows.Add(Row(night, cell, $"deg{d:D3}", file, made % 10 >= draw.Blank));
                }
            }
        }
        File.WriteAllLines(Path.Combine(root, DatasetTileExporter.ManifestFileName), rows);
        spoil?.Invoke(root);
        return root;

        static string Row(string night, int cell, string frame, string tile, bool? solved) => JsonSerializer.Serialize(new DatasetTileExporter.TileManifestRow(
            tile, night, "cam", frame, "", cell, 0, Size, 3, 100, 60, 0.01, CatalogueVersion: solved is null ? null : 1, CatalogueSolved: solved));
    }

    private static float Noise(Random rng) => (float)(Math.Sqrt(-2 * Math.Log(1 - rng.NextDouble())) * Math.Cos(2 * Math.PI * rng.NextDouble()));

    private static void Add(float[][] planes, int cx, int cy, Func<float, (int X, int Y), float> light)
    {
        for (var y = 0; y < Size; y++)
        {
            for (var x = 0; x < Size; x++)
            {
                var v = light(MathF.Sqrt(((x - cx) * (x - cx)) + ((y - cy) * (y - cy))), (x, y));
                foreach (var plane in planes)
                {
                    plane[(y * Size) + x] = Math.Min(1f, plane[(y * Size) + x] + v);
                }
            }
        }
    }

    private static void Write(string root, string tile, float[][] planes)
    {
        using var file = new BinaryWriter(File.Create(Path.Combine(root, tile)));
        foreach (var plane in planes)
        {
            foreach (var v in plane)
            {
                file.Write((Half)v);
            }
        }
    }

    private static async Task<ImmutableArray<string>> WrongAsync(string data, string reference, TrainingDataCheck.Around? around = null)
    {
        var ct = TestContext.Current.CancellationToken;
        var findings = TrainingDataCheck.Judge(
            await TrainingDataCheck.MeasureAsync(data, ct), await TrainingDataCheck.MeasureAsync(reference, ct), around ?? TrainingDataCheck.Around.Nothing);
        foreach (var finding in findings)
        {
            TestContext.Current.TestOutputHelper?.WriteLine(finding.ToString());
        }
        return [.. findings.Where(static f => f.Fails).Select(static f => f.What)];
    }

    [Fact(Timeout = 60_000)]
    public async Task GoodDataMayBeTrainedOn()
    {
        var good = Export("good", new Draw());
        (await WrongAsync(good, good, TrainingDataCheck.Around.Nothing with { Sessions = [.. Nights], HeldOut = ["cam/L/Other/2026-01-03|cam|Other|L"] })).ShouldBeEmpty();
    }

    /// <summary>One fault at a time, each by the size it had: #2449's dug answers, the glow R18 and R25 asked away, R25's giants, the
    /// Lagoon's and eta Carinae's pixel grid, and the blank planes of #2740.</summary>
    [Theory(Timeout = 60_000)]
    [InlineData("pit", "holes in the answers")]
    [InlineData("bump", "spots in the answers")]
    [InlineData("glow", "glow round bright cores", "light to take", "stars without the giants")]
    [InlineData("giants", "light to take", "giants", "glow round bright cores")]
    [InlineData("grid", "grain")]
    [InlineData("stripes", "stripes")]
    [InlineData("starless", "stars without the giants", "holes in the answers", "spots in the answers")]
    [InlineData("blank", "star catalogue")]
    public async Task AFaultIsStoppedAndNamed(string fault, params string[] wrong)
    {
        var spoilt = fault switch
        {
            "pit" => new Draw { Pit = 1f },
            "bump" => new Draw { Pit = -1f },
            "glow" => new Draw { Glow = 0.1f },
            "giants" => new Draw { Giants = 3 },
            "grid" => new Draw { Grid = 3f },
            "stripes" => new Draw { Stripes = 0.2f },
            "starless" => new Draw { Starless = true },
            _ => new Draw { Blank = 3 },
        };
        (await WrongAsync(Export("spoilt", spoilt), Export("good", new Draw()))).ShouldBe(wrong, ignoreOrder: true);
    }

    /// <summary>A round that leaves the giants out on purpose has lost no star (#2953): the check said "stars are missing" of data whose other
    /// stars were all there, because a few tiles that a giant fills hold a third of the reference's light.</summary>
    [Fact(Timeout = 60_000)]
    public async Task GiantsLeftOutOnPurposeAreSaidAndDoNotStopTheTraining()
    {
        var ct = TestContext.Current.CancellationToken;
        var data = await TrainingDataCheck.MeasureAsync(Export("capped", new Draw()), ct);
        var reference = await TrainingDataCheck.MeasureAsync(Export("giants", new Draw { Giants = 1 }), ct);
        (data.Light / reference.Light).ShouldBeLessThan(TrainingDataCheck.LeastLight, "premise: in all, the light is far less");

        var findings = TrainingDataCheck.Judge(data, reference, TrainingDataCheck.Around.Nothing);

        findings.Where(static f => f.Fails).ShouldBeEmpty();
        findings.Single(static f => f.What == "giants").Words.ShouldContain("Far fewer");
    }

    /// <summary>The other way round: giants as in the reference, and every other star gone. In all the light is nearly the same.</summary>
    [Fact(Timeout = 60_000)]
    public async Task StarsMissingBesideTheGiantsAreFound()
    {
        var ct = TestContext.Current.CancellationToken;
        var data = await TrainingDataCheck.MeasureAsync(Export("starless", new Draw { Giants = 1, Starless = true }), ct);
        var reference = await TrainingDataCheck.MeasureAsync(Export("giants", new Draw { Giants = 1 }), ct);
        (data.Light / reference.Light).ShouldBeInRange(TrainingDataCheck.LeastLight, TrainingDataCheck.Limit, "premise: in all, the light is as good as the same");

        TrainingDataCheck.Judge(data, reference, TrainingDataCheck.Around.Nothing).Single(static f => f.What == "stars without the giants").Fails.ShouldBeTrue();
    }

    /// <summary>With the giants left out, the bound over all draws lets the other stars ask far more than the reference's; their own bound does
    /// not.</summary>
    [Fact(Timeout = 60_000)]
    public async Task TooMuchLightBesideLeftOutGiantsIsFound()
    {
        var ct = TestContext.Current.CancellationToken;
        var data = await TrainingDataCheck.MeasureAsync(Export("bright", new Draw { Brighter = 1.6f }), ct);
        var reference = await TrainingDataCheck.MeasureAsync(Export("giants", new Draw { Giants = 1 }), ct);
        (data.Light / reference.Light).ShouldBeLessThan(TrainingDataCheck.Limit, "premise: in all, there is not too much light");

        var findings = TrainingDataCheck.Judge(data, reference, TrainingDataCheck.Around.Nothing);

        findings.Where(static f => f.Fails).ShouldHaveSingleItem().What.ShouldBe("stars without the giants");
    }

    /// <summary>A tile no model can learn from: #2276's square of zeros, its NaN, an empty slot (R2a), a star far past full scale
    /// (#1867), a file cut short and a file gone.</summary>
    [Theory(Timeout = 60_000)]
    [InlineData("zeros", "16 px square of exact zeros")]
    [InlineData("nan", "not numbers")]
    [InlineData("empty", "an empty tile")]
    [InlineData("huge", "outside 0 to 1")]
    [InlineData("short", "fp16 planes")]
    [InlineData("gone", "not on disk")]
    public async Task ABrokenTileIsStoppedAndNamed(string fault, string words)
    {
        var good = Export("good", new Draw());
        var broken = Export("broken", new Draw(), spoil: root =>
        {
            var file = Directory.GetFiles(Path.Combine(root, "tiles"), "x3_y0_deg002.f16", SearchOption.AllDirectories)[0];
            var bytes = File.ReadAllBytes(file);
            var plane = Size * Size * 2;
            void Put(int x, int y, Half v)
            {
                for (var c = 0; c < 3; c++)
                {
                    BitConverter.TryWriteBytes(bytes.AsSpan((c * plane) + (((y * Size) + x) * 2)), v).ShouldBeTrue();
                }
            }
            switch (fault)
            {
                case "zeros":
                    for (var i = 0; i < 40 * 40; i++)
                    {
                        Put(100 + (i % 40), 100 + (i / 40), Half.Zero);
                    }
                    break;
                case "nan":
                    Put(9, 9, Half.NaN);
                    break;
                case "empty":
                    Array.Clear(bytes);
                    break;
                case "huge":
                    Put(9, 9, (Half)3000f);
                    break;
                case "short":
                    bytes = bytes[..^512];
                    break;
                default:
                    File.Delete(file);
                    return;
            }
            File.WriteAllBytes(file, bytes);
        });
        var measured = await TrainingDataCheck.MeasureAsync(broken, TestContext.Current.CancellationToken);
        measured.Broken.ShouldBe(1);
        measured.FirstBroken.ShouldNotBeNull().ShouldContain(words);
        (await WrongAsync(broken, good)).ShouldContain("tiles");
    }

    /// <summary>The trainer's cache, made here from an export as its prepare step makes it, reads as the export did; with R2a's fault, a cache that
    /// states more draws than its slots were filled with, the model would be fed empty tiles.</summary>
    [Fact(Timeout = 60_000)]
    public async Task ACacheReadsAsItsExportAndItsEmptySlotsAreStopped()
    {
        var ct = TestContext.Current.CancellationToken;
        var export = Export("good", new Draw { Blank = 2 });
        var cache = Cache(export, draws: 4);

        var fromExport = await TrainingDataCheck.MeasureAsync(export, ct);
        var fromCache = await TrainingDataCheck.MeasureAsync(cache, ct);
        (fromCache with { Source = export, Sessions = [] }).ShouldBe(fromExport with { Sessions = [] });
        fromCache.Sessions.ShouldBe(fromExport.Sessions);
        fromCache.CatalogueShare.ShouldBe(0.8, 0.001);

        var empty = await TrainingDataCheck.MeasureAsync(Cache(export, draws: 6), ct);
        empty.Broken.ShouldBe(20, "two empty slots in each of ten cells");
        empty.FirstBroken.ShouldNotBeNull().ShouldContain("an empty tile");
    }

    private string Cache(string export, int draws)
    {
        const int slots = 8;
        var cache = _folders.Create("cache-").FullName;
        var rows = File.ReadLines(Path.Combine(export, DatasetTileExporter.ManifestFileName))
            .Select(static l => JsonSerializer.Deserialize<DatasetTileExporter.TileManifestRow>(l) ?? throw new InvalidDataException(l)).ToList();
        var cells = rows.GroupBy(static r => (r.SessionId, r.CellX, r.CellY)).ToList();
        using var tiles = File.Create(Path.Combine(cache, "tiles.f16"));
        using var catalogue = File.Create(Path.Combine(cache, "catalogue.f16"));
        foreach (var cell in cells)
        {
            var filled = cell.OrderBy(static r => r.Frame == "master" ? "" : r.Frame, StringComparer.Ordinal).ToList();
            for (var slot = 0; slot < slots; slot++)
            {
                tiles.Write(slot < filled.Count ? File.ReadAllBytes(Path.Combine(export, filled[slot].Tile)) : new byte[3 * Size * Size * 2]);
            }
            foreach (var draw in filled.Skip(1))
            {
                var planes = new byte[4 * Size * Size * 2];
                planes[12345] = draw.CatalogueSolved is true ? (byte)0x3C : (byte)0;
                catalogue.Write(planes);
            }
        }
        File.WriteAllText(Path.Combine(cache, "meta.json"), JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["cells"] = cells.Count, ["slots"] = slots, ["channels"] = 3, ["draws"] = draws, ["catalogue_draws"] = 4, ["train_cells"] = cells.Count,
            ["keys"] = cells.Select(static c => new object[] { c.Key.SessionId, c.Key.CellX, c.Key.CellY }).ToArray(),
        }));
        return cache;
    }

    /// <summary>The session lists: one that failed in the export (R14's HD 70414), one nobody listed, one the model is judged on, and a
    /// night that lost most of its cells.</summary>
    [Fact(Timeout = 60_000)]
    public async Task ALostAnUnlistedAndAHeldOutSessionAreStoppedAndNamed()
    {
        var good = Export("good", new Draw());
        var one = Export("one", new Draw(), nights: [Nights[0]]);
        var around = TrainingDataCheck.Around.Nothing;

        (await WrongAsync(one, good, around with { Sessions = [.. Nights] })).ShouldContain("sessions");
        (await WrongAsync(good, good, around with { Sessions = [Nights[0]] })).ShouldBe(["sessions"]);
        // A half of a flipped night is that night.
        (await WrongAsync(good, one, around with { HeldOut = [Nights[1] + "|flip=a"] })).ShouldBe(["held-out sessions"]);
        // The reference was trained on it too: said, not failed, or nothing could ever be compared with the shipped model's data.
        (await WrongAsync(good, good, around with { HeldOut = [Nights[1]] })).ShouldBeEmpty();
        (await WrongAsync(Export("thin", new Draw(), cells: 2), good)).ShouldContain("cells");
    }

    [Fact(Timeout = 60_000)]
    public async Task TheVerbReadsTheListsTheGrainAndTheCommandsAndEndsWithOneOnAFault()
    {
        var folder = _folders.Create("verb-").FullName;
        string Text(string name, string text)
        {
            var path = Path.Combine(folder, name);
            File.WriteAllText(path, text);
            return path;
        }
        var good = Export("good", new Draw());
        var rng = new Random(3);
        var stack = new[] { new float[300, 300], new float[300, 300], new float[300, 300] };
        foreach (var plane in stack)
        {
            for (var y = 0; y < 300; y++)
            {
                for (var x = 0; x < 300; x++)
                {
                    plane[y, x] = 0.2f + (0.01f * Noise(rng)) + ((x & 1) == 0 && (y & 1) == 0 ? 0.02f : 0f);
                }
            }
        }
        var master = Path.Combine(folder, "stack.fits");
        new Image(stack, BitDepth.Float32, 1f, 0f, 0f, default).WriteToFitsFile(master);

        // The bake's own file marks a forced night after its id: read as part of the id, the night would never be found.
        var (exit, said) = await RunAsync("check-training", good, "--reference", good, "--sessions-file", Text("list.txt", string.Join('\n', Nights)),
            "--held-out", Text("test-sessions.txt", $"# split\n{Nights[1]}\t# FORCED\n"), "--masters", master,
            "--command", Text("mine.json", """["tianwen", "dataset", "degrade", "--bake", "x", "--draws", "4", "--burnt-core-star", "--star-beta-draw", "0.3,1.3,6"]"""),
            "--reference-command", Text("theirs.txt", "tianwen dataset degrade --bake y --draws 4 --star-spikes --star-beta-draw 0.3,1.3,6,3"));

        exit.ShouldBe(1);
        // The drawn stack's grid is both: grain that repeats every second pixel, and rows, columns and fields that stand off their neighbours.
        said.Where(static l => l.StartsWith("WRONG", StringComparison.Ordinal)).Select(static l => l[..l.IndexOf("the stack stack", StringComparison.Ordinal)])
            .ShouldBe(["WRONG grain: 1 repeat every second pixel, the sensor's colour grid showing through: ",
                "WRONG stripes: 1 have every second row, column or field of pixels at another level: "]);
        said.ShouldContain(static l => l.Contains("3 differ from the reference's: --burnt-core-star (new); --star-beta-draw 0.3,1.3,6 (was 0.3,1.3,6,3); --star-spikes (gone).", StringComparison.Ordinal));
        said.ShouldContain(l => l.Contains("held-out sessions: 1 are trained on", StringComparison.Ordinal) && l.Contains(Nights[1], StringComparison.Ordinal));
        said[^1].ShouldContain("must NOT be trained on");

        (await RunAsync("check-training", good, "--reference", good)).Exit.ShouldBe(0);
        (await RunAsync("check-training", folder, "--reference", good)).Exit.ShouldBe(2, "a folder that is neither an export nor a cache is no pass");
        (await RunAsync("check-training", good, "--reference", good, "--held-out", Path.Combine(folder, "missing.txt"))).Exit.ShouldBe(2, "a list that is not there is no pass");
    }

    [Fact]
    public void AnExportMadeByTwoRecipesIsRefused()
    {
        var path = Path.Combine(_folders.Create("mixed-").FullName, "degrade-commands.jsonl");
        File.WriteAllText(path, "[\"degrade\",\"--draws\",\"4\",\"--session\",\"a\"]\n[\"degrade\",\"--draws\",\"4\",\"--measure-shape\",\"--session\",\"b\"]\n");
        TrainingDataCheck.ReadOptions(path).ShouldBe(new Dictionary<string, string> { ["--draws"] = "4" });
        File.AppendAllText(path, "[\"degrade\",\"--draws\",\"4\",\"--burnt-core-star\"]\n");
        Should.Throw<InvalidDataException>(() => TrainingDataCheck.ReadOptions(path)).Message.ShouldContain("--burnt-core-star");
    }

    /// <summary>An option left out of the recipe under a name the verb does not have is not left out (<c>--measure</c> was listed for
    /// <c>--measure-shape</c>).</summary>
    [Fact]
    public void WhatIsLeftOutOfTheRecipeIsWhatTheDegradeVerbCallsIt()
    {
        var degrade = new DatasetSubCommand(Substitute.For<IConsoleHost>()).Build().Subcommands.Single(static c => c.Name == "degrade");
        var names = degrade.Options.SelectMany(static o => o.Aliases.Append(o.Name)).ToHashSet(StringComparer.Ordinal);
        TrainingDataCheck.NotTheRecipe.Except(names).ShouldBeEmpty();
    }

    /// <summary>Data that cannot be read ends with 2 and says so: 1 would claim that it was read and found wrong.</summary>
    [Theory(Timeout = 60_000)]
    [InlineData("tiles-manifest.jsonl", "not json", "not a tile's")]
    [InlineData("meta.json", "{}", "not a prepared cache's")]
    [InlineData("meta.json", """{"cells": 0, "draws": 8, "slots": 8, "train_cells": 0, "keys": []}""", "states 8 draws")]
    public async Task DataThatCannotBeReadEndsWithTwo(string file, string text, string words)
    {
        var good = Export("good", new Draw(), nights: [Nights[0]], cells: 1);
        var folder = _folders.Create("unread-").FullName;
        File.WriteAllText(Path.Combine(folder, file), text);
        File.WriteAllBytes(Path.Combine(folder, "tiles.f16"), []);

        var (exit, said) = await RunAsync("check-training", folder, "--reference", good);

        exit.ShouldBe(2);
        said.ShouldHaveSingleItem().ShouldContain(words);
    }

    private static async Task<(int Exit, List<string> Said)> RunAsync(params string[] arguments)
    {
        var said = new List<string>();
        var host = Substitute.For<IConsoleHost>();
        host.When(static h => h.WriteScrollable(Arg.Any<string>(), Arg.Any<bool>())).Do(call => said.Add(call.Arg<string>()));
        host.When(static h => h.WriteError(Arg.Any<string>())).Do(call => said.Add(call.Arg<string>()));
        return (await new DatasetSubCommand(host).Build().Parse(arguments).InvokeAsync(cancellationToken: TestContext.Current.CancellationToken), said);
    }
}
