using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TianWen.AI.Imaging;
using TianWen.Cli;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Astrometry.Catalogs;
using TianWen.Lib.Astrometry.PlateSolve;
using TianWen.Lib.Devices;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Dataset;
using TianWen.Lib.Imaging.StarRemoval;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// The star remover's training data made the way a round makes it, on a small made-up night (#2813): raw lights are stacked and solved, the
/// stack gets its starless plate, the plate is repaired, and the degrade verb draws stars with the shipped model's own command line.
/// Then the finished tiles are read. Nothing here asks whether an option did its part: the tests ask what a model would learn from the tiles.
/// </summary>
public sealed class TrainingDataPathTests(TrainingDataPathTests.Night night, ITestOutputHelper output) : IClassFixture<TrainingDataPathTests.Night>
{
    /// <summary>The shipped model's drawn-star command (R22's, which is R17's), less the sessions and the lists of galaxies it names.</summary>
    private const string ShippedRecipe =
        "--mode stars --shape warped --warp-sigma 0.5 --warp-sigma-drizzle 0 --cells 12 --draws 2 --seed 1 --background synthetic --steer 0.5,2,0.8,1 "
        + "--nebula-knots --bright-knots-wide --stretch-from master --star-beta-draw 0.3,1.3,6,3 --faint-stars 3,1 --giant-aureole 1.0,1.8,0.001,0.02 "
        + "--reflection-offset 0.5,2 --saturated-own-share --saturated-measured --halo-over-plate --noise-as-recorded --giant-stars 0.03 --giant-on-plain "
        + "--giant-chromatic --giant-pedestal --star-spikes --reflection-nebulae 0.1 --reflection-wide-colour --kept-cores --synthetic-galaxies 0.1 "
        + "--burnt-cores 0.35 --stretch-well-covered --black-point-quantile 1e-5 --catalogue";

    /// <summary>The same with a giant beside every bright core the answer keeps, and what that option needs: what R18 and R25 added.</summary>
    private static readonly string AStarBesideEveryCore =
        ShippedRecipe.Replace("--star-spikes", "--spikes-by-optics --giants-listed-by-size --burnt-core-star", StringComparison.Ordinal);

    /// <summary>The real photos' half of the recipe: the photo is the input and its starless plate the answer.</summary>
    private const string RealPhotos = "--mode stars --background real --cells 40 --draws 1 --seed 1 --stretch-from master --stretch-well-covered --black-point-quantile 1e-5 --catalogue";

    [Fact(Timeout = 120_000)]
    public async Task TheShippedRecipeAsksForTheStarsAndLeavesTheNebulaAlone()
    {
        var export = await night.DegradeAsync("shipped", ShippedRecipe, night.Repaired);

        var tiles = await TrainingDataCheck.MeasureAsync(export, TestContext.Current.CancellationToken);

        output.WriteLine(tiles.ToString());
        tiles.Broken.ShouldBe(0, tiles.FirstBroken);
        tiles.ShortCells.ShouldBe(0);
        // With a giant beside every bright core this night reads 0.021 and 0.0084.
        tiles.Light.ShouldBeInRange(0.002, 0.018, "the stars, and no more");
        tiles.CoreDraws.ShouldBeGreaterThan(0, "the night's nebula gives the model bright cores to leave alone");
        tiles.CoreGlow.ShouldBeLessThan(0.003, "what glows round a bright core stays");
        tiles.CatalogueShare.ShouldBe(1.0, "the stack is solved, so every draw carries its catalogue's stars");
    }

    [Fact(Timeout = 120_000)]
    public async Task AGiantBesideEveryBrightCoreMustNotBeTrainedOn()
    {
        var shipped = await night.DegradeAsync("shipped", ShippedRecipe, night.Repaired);
        var spoilt = await night.DegradeAsync("beside", AStarBesideEveryCore, night.Repaired);

        var (exit, said) = await night.RunAsync(["check-training", spoilt, "--reference", shipped]);

        output.WriteLine(string.Join('\n', said));
        exit.ShouldBe(1);
        said.ShouldContain(static l => l.StartsWith("WRONG glow round bright cores", StringComparison.Ordinal));
        said.ShouldContain(static l => l.Contains("--burnt-core-star (new)", StringComparison.Ordinal), "the verb left its command in the export, so the check can name what changed");
    }

    [Fact(Timeout = 120_000)]
    public async Task AnswersDugWhereStarsStoodMustNotBeTrainedOn()
    {
        var good = await night.DegradeAsync("real", RealPhotos, night.Repaired);
        var dug = await night.DegradeAsync("real-dug", RealPhotos, night.Dug);

        // The plate builder's and the repair's own answers first: nothing is dug in them.
        var answers = await TrainingDataCheck.MeasureAsync(good, TestContext.Current.CancellationToken);
        answers.Stars.ShouldBeGreaterThan(100);
        answers.DugShare.ShouldBeLessThan(0.05);

        var (exit, said) = await night.RunAsync(["check-training", dug, "--reference", good]);

        output.WriteLine(string.Join('\n', said));
        exit.ShouldBe(1);
        said.ShouldContain(static l => l.StartsWith("WRONG holes in the answers", StringComparison.Ordinal));
    }

    [Fact(Timeout = 120_000)]
    public async Task AnExportThatLostASessionEndsWithAnErrorThoughTheOthersAreThere()
    {
        var (exit, said) = await night.DegradeWithABrokenSessionAsync(RealPhotos);

        output.WriteLine(string.Join('\n', said));
        said.ShouldContain(static l => l.Contains("1 sessions, 30 degraded tiles", StringComparison.Ordinal) && l.Contains("failed 1", StringComparison.Ordinal));
        said.ShouldContain(static l => l.StartsWith("ERROR 1 of 2 sessions FAILED", StringComparison.Ordinal));
        exit.ShouldBe(2);
    }

    /// <summary>The made-up night, stacked, solved, made starless and repaired once for all the tests.</summary>
    public sealed class Night : IAsyncLifetime
    {
        // The bake measures a star's shape over 40 stars of one brightness with nothing within 16 px, which no smaller field holds.
        private const int Size = 1024;
        private const double Scale = 15.0;
        private readonly TempFolders _folders = new();
        private readonly SemaphoreSlim _one = new(1, 1);
        private readonly Dictionary<string, string> _exports = [];
        private ICelestialObjectDB? _db;
        private string _root = "";

        private string Bake => Path.Combine(_root, "bake");

        /// <summary>The plates a round trains on.</summary>
        public string Repaired => Path.Combine(_root, "repaired");

        /// <summary>The same plates with a pit in the middle of every star the builder took, as the builder once left them (#2449).</summary>
        public string Dug => Path.Combine(_root, "dug");

        public async ValueTask InitializeAsync()
        {
            var ct = TestContext.Current.CancellationToken;
            _root = _folders.Create("night").FullName;
            _db = await SharedCatalogDB.InitAsync(ct);
            await WriteLightsAsync(Path.Combine(_root, "archive", "Nebula", "LIGHT"), _db, ct);

            var baked = await DatasetBuildRunner.RunAsync(new DatasetBuildOptions
            {
                ArchiveRoots = [Path.Combine(_root, "archive")],
                OutputDir = Bake,
                MinExposure = TimeSpan.FromSeconds(0.5),
                MaxExposure = TimeSpan.FromMinutes(5),
                MinSubsPerSession = 4,
                TileSize = 256,
                CellsPerSession = 40,
                SubsPerCell = 2,
                TestFraction = 0,
            }, plateSolver: new CatalogPlateSolver(_db, NullLogger.Instance), cancellationToken: ct);
            baked.Registered.ShouldBe(1);

            var masters = Path.Combine(Bake, "session-masters");
            (await RunAsync(["starless-plates", "--masters", masters, "--out", Path.Combine(_root, "plates")])).Exit.ShouldBe(0);
            (await RunAsync(["repair-plates", "--plates", Path.Combine(_root, "plates"), "--masters", masters, "--out", Repaired, "--core-catalogue", "embedded"])).Exit.ShouldBe(0);
            await DigPlatesAsync(ct);
        }

        public ValueTask DisposeAsync()
        {
            _one.Dispose();
            _folders.Dispose();
            return ValueTask.CompletedTask;
        }

        /// <summary>Runs one <c>dataset</c> verb and returns its exit code and every line it said.</summary>
        public async Task<(int Exit, IReadOnlyList<string> Said)> RunAsync(string[] arguments)
        {
            var said = new List<string>();
            var host = Substitute.For<IConsoleHost>();
            host.When(static h => h.WriteScrollable(Arg.Any<string>(), Arg.Any<bool>())).Do(call => { lock (said) { said.Add(call.Arg<string>()); } });
            host.When(static h => h.WriteError(Arg.Any<string>())).Do(call => { lock (said) { said.Add("ERROR " + call.Arg<string>()); } });
            var exit = await new DatasetSubCommand(host, logger: new SaidLog(said), objectDb: _db).Build().Parse(arguments).InvokeAsync(cancellationToken: TestContext.Current.CancellationToken);
            lock (said)
            {
                return (exit, [.. said]);
            }
        }

        /// <summary>The export of the night by a degrade command line, made once per name.</summary>
        public async Task<string> DegradeAsync(string name, string options, string plates)
        {
            await _one.WaitAsync(TestContext.Current.CancellationToken);
            try
            {
                if (!_exports.TryGetValue(name, out var export))
                {
                    export = Path.Combine(_root, "export-" + name);
                    var (exit, said) = await RunAsync(["degrade", "--bake", Bake, "--plates", plates, .. options.Split(' '), "--out", export]);
                    exit.ShouldBe(0, string.Join('\n', said));
                    said.ShouldContain(static l => l.Contains("failed 0", StringComparison.Ordinal), string.Join('\n', said));
                    _exports[name] = export;
                }
                return export;
            }
            finally
            {
                _one.Release();
            }
        }

        /// <summary>The night beside a second one whose stack cannot be read, exported together.</summary>
        public async Task<(int Exit, IReadOnlyList<string> Said)> DegradeWithABrokenSessionAsync(string options)
        {
            var two = _folders.Create("two").FullName;
            foreach (var folder in (string[])[Bake, Repaired])
            {
                foreach (var file in Directory.GetFiles(folder, "*", SearchOption.AllDirectories))
                {
                    var relative = Path.GetRelativePath(_root, file);
                    var lost = relative.Replace("SynthBayer", "LostBayer", StringComparison.Ordinal);
                    foreach (var to in new HashSet<string> { relative, lost }.Select(r => Path.Combine(two, r)))
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(to) ?? two);
                        File.Copy(file, to);
                    }
                }
            }
            foreach (var rows in Directory.GetFiles(Path.Combine(two, "bake"), "*.jsonl", SearchOption.AllDirectories))
            {
                var lines = await File.ReadAllLinesAsync(rows, TestContext.Current.CancellationToken);
                await File.AppendAllLinesAsync(rows, lines.Select(static l => l.Replace("SynthBayer", "LostBayer", StringComparison.Ordinal)), TestContext.Current.CancellationToken);
            }
            foreach (var master in Directory.GetFiles(Path.Combine(two, "bake", "session-masters"), "*LostBayer*.fits"))
            {
                await using var cut = File.OpenWrite(master);
                cut.SetLength(cut.Length / 2);
            }
            return await RunAsync(["degrade", "--bake", Path.Combine(two, "bake"), "--plates", Path.Combine(two, "repaired"), .. options.Split(' '), "--out", Path.Combine(two, "export")]);
        }

        // Eight lights of lambda Centauri's field: its catalogued stars at their places and magnitudes, and a round red nebula in the middle.
        private static async Task WriteLightsAsync(string folder, ICelestialObjectDB db, CancellationToken ct)
        {
            Directory.CreateDirectory(folder);
            const double step = Scale / 3600.0;
            var wcs = new WCS(11.5964, -63.0198)
            {
                CRPix1 = (Size - 1) / 2.0, CRPix2 = (Size - 1) / 2.0, CD1_1 = -step, CD1_2 = 0, CD2_1 = 0, CD2_2 = step,
            };
            // The field's brightest 1,000: enough to measure a star's shape on, and the plate builder fits each one.
            var stars = (await CatalogueScene.FromSolutionAsync(wcs, Size, Size, db, ct)).Stars.OrderBy(static s => s.Magnitude).Take(1000);
            for (var i = 0; i < RgbBayerSyntheticFixture.LightCount; i++)
            {
                var (dx, dy) = RgbBayerSyntheticFixture.DitherOffsets[i];
                var sky = new float[Size, Size];
                for (var y = 0; y < Size; y++)
                {
                    for (var x = 0; x < Size; x++)
                    {
                        double ux = x - dx - 500, uy = y - dy - 520;
                        sky[y, x] = (float)(100 + (900 * Math.Exp(-((ux * ux) + (uy * uy)) / (2 * 60.0 * 60.0))));
                    }
                }
                foreach (var star in stars)
                {
                    const double sigma = 1.3;
                    double sx = star.X + dx, sy = star.Y + dy, peak = 900 * Math.Pow(10, -0.4 * (star.Magnitude - 8.0));
                    var reach = peak > 4000 ? 12 : 7;
                    for (var y = Math.Max(0, (int)sy - reach); y <= Math.Min(Size - 1, (int)sy + reach); y++)
                    {
                        for (var x = Math.Max(0, (int)sx - reach); x <= Math.Min(Size - 1, (int)sx + reach); x++)
                        {
                            sky[y, x] += (float)(peak * Math.Exp(-(((x - sx) * (x - sx)) + ((y - sy) * (y - sy))) / (2 * sigma * sigma)));
                        }
                    }
                }
                var mosaic = RgbBayerSyntheticFixture.BuildBayerMosaic(sky, RgbBayerSyntheticFixture.DarkLevel);
                var rng = new Random(1337 + i);
                for (var y = 0; y < Size; y++)
                {
                    for (var x = 0; x < Size; x++)
                    {
                        var noise = Math.Sqrt(-2 * Math.Log(1 - rng.NextDouble())) * Math.Cos(2 * Math.PI * rng.NextDouble());
                        mosaic[y, x] = (float)Math.Clamp(mosaic[y, x] + (noise * Math.Sqrt(25 + (mosaic[y, x] / 4))), 0, 4095);
                    }
                }
                new Image([mosaic], BitDepth.Int16, maxValue: 4096f, minValue: 0f, pedestal: 0f, new ImageMeta
                {
                    Instrument = "SynthBayer",
                    ExposureStartTime = new DateTimeOffset(2026, 5, 18, 0, 0, i, TimeSpan.Zero),
                    ExposureDuration = TimeSpan.FromSeconds(1),
                    FrameType = FrameType.Light,
                    PixelSizeX = 3.76f,
                    PixelSizeY = 3.76f,
                    FocalLength = 52,
                    Telescope = "SWQ8",
                    BinX = 1,
                    BinY = 1,
                    CCDTemperature = -5f,
                    SensorType = SensorType.RGGB,
                    ObjectName = "Nebula",
                    TargetRA = 11.5964,
                    TargetDec = -63.0198,
                    Gain = 100,
                    Offset = 25,
                }).WriteToFitsFile(Path.Combine(folder, $"light_{i:D2}.fits"));
            }
        }

        private async Task DigPlatesAsync(CancellationToken ct)
        {
            foreach (var file in Directory.GetFiles(Repaired, "*", SearchOption.AllDirectories))
            {
                var to = Path.Combine(Dug, Path.GetRelativePath(Repaired, file));
                Directory.CreateDirectory(Path.GetDirectoryName(to) ?? Dug);
                File.Copy(file, to);
            }
            foreach (var file in Directory.GetFiles(Path.Combine(Dug, "plates"), "*" + DatasetPlateRepair.PlateSuffix))
            {
                Image.TryReadFitsFile(file, out var plate, out var wcs).ShouldBeTrue();
                var planes = new float[plate.ChannelCount][,];
                for (var c = 0; c < planes.Length; c++)
                {
                    var from = plate.GetChannelSpan(c);
                    var to = planes[c] = new float[plate.Height, plate.Width];
                    for (var i = 0; i < from.Length; i++)
                    {
                        to[i / plate.Width, i % plate.Width] = from[i];
                    }
                }
                var stem = Path.GetFileName(file)[..^DatasetPlateRepair.PlateSuffix.Length];
                foreach (var star in await StarlessCatalogue.ReadAsync(StarlessCatalogue.PathFor(Path.Combine(Dug, "plates"), stem), ct))
                {
                    int sx = (int)MathF.Round((float)star.X), sy = (int)MathF.Round((float)star.Y);
                    for (var y = Math.Max(0, sy - 3); y <= Math.Min(plate.Height - 1, sy + 3); y++)
                    {
                        for (var x = Math.Max(0, sx - 3); x <= Math.Min(plate.Width - 1, sx + 3); x++)
                        {
                            for (var c = 0; c < planes.Length; c++)
                            {
                                planes[c][y, x] *= 0.97f;
                            }
                        }
                    }
                }
                new Image(planes, plate.BitDepth, plate.MaxValue, plate.MinValue, plate.Pedestal, plate.ImageMeta).WriteToFitsFile(file, wcs);
            }
        }

        // The verbs say why a session failed in their log alone.
        private sealed class SaidLog(List<string> said) : ILogger<DatasetSubCommand>
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (IsEnabled(logLevel))
                {
                    lock (said)
                    {
                        said.Add($"{logLevel} {formatter(state, exception)} {exception?.Message}");
                    }
                }
            }
        }
    }
}
