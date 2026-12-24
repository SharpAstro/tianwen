using Shouldly;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Dataset;
using TianWen.Lib.Imaging.StarRemoval;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// The starless-plates run over a pool, hours long, ends through its stop file and never by ending the process: the stop is
/// honoured between masters, the next run skips what the store holds, and a stop file left from an earlier stop does not
/// end a fresh run before it starts.
/// </summary>
[Collection("Imaging")]
public class DatasetStarlessReportTests(ITestOutputHelper output) : IDisposable
{
    private const int Size = 192;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "tianwen-starless-report-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch (IOException)
        {
            // A leftover temp directory is not worth failing a test over.
        }
        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task AStopFileEndsTheRunBeforeTheNextMasterAndTheNextRunPicksUpThere()
    {
        var mastersDir = Path.Combine(_root, "masters");
        Directory.CreateDirectory(mastersDir);
        var masters = new List<string>();
        for (var k = 0; k < 3; k++)
        {
            var path = Path.Combine(mastersDir, $"master{k}.fits");
            var master = SyntheticMaster(seed: k + 1);
            master.WriteToFitsFile(path);
            master.Release();
            masters.Add(path);
        }
        var outRoot = Path.Combine(_root, "out");
        Directory.CreateDirectory(outRoot);
        var stopPath = Path.Combine(outRoot, DatasetStarlessReport.StopFileName);
        await File.WriteAllTextAsync(stopPath, "", TestContext.Current.CancellationToken);

        var lines = new List<string>();
        var options = new DatasetStarlessReport.RunOptions([.. masters], outRoot, ProbeHoles: 0);
        var first = await DatasetStarlessReport.RunAsync(options, progress: new Immediate(line =>
        {
            lines.Add(line);
            // The stop is created while the first master's record is written, as a person would between two masters.
            if (line.Contains(" subtracted, ", StringComparison.Ordinal))
            {
                File.WriteAllText(stopPath, "");
            }
        }), cancellationToken: TestContext.Current.CancellationToken);
        foreach (var line in lines)
        {
            output.WriteLine(line);
        }

        lines.ShouldContain(static l => l.Contains("cleared a stop file", StringComparison.Ordinal), "a stop left from before must not end a fresh run");
        first.Stopped.ShouldBeTrue();
        first.Measured.ShouldBe(1);
        File.Exists(stopPath).ShouldBeFalse("the run deletes the stop file it honoured");

        var second = await DatasetStarlessReport.RunAsync(options, cancellationToken: TestContext.Current.CancellationToken);
        second.Stopped.ShouldBeFalse();
        second.Skipped.ShouldBe(1);
        second.Measured.ShouldBe(2);
        foreach (var path in masters)
        {
            var stem = Path.GetFileNameWithoutExtension(path);
            File.Exists(Path.Combine(outRoot, "plates", stem + "_plate.fits")).ShouldBeTrue();
            File.Exists(StarlessCatalogue.PathFor(Path.Combine(outRoot, "plates"), stem)).ShouldBeTrue();
        }
    }

    // #2449: every run says what built its plates, once, before its first master, beside the store: the library's version
    // and commit (the one the SDK appends to the informational version, which the bake's launcher reads off the binary),
    // when it started, and the builder's options. A second run adds a line of its own, so a run resumed under another
    // commit does not take the first run's plates for its own.
    [Fact]
    public async Task EachRunRecordsTheCommitAndTheOptionsItBuildsWith()
    {
        var ct = TestContext.Current.CancellationToken;
        var masterPath = Path.Combine(_root, "master.fits");
        Directory.CreateDirectory(_root);
        var master = SyntheticMaster(seed: 1);
        master.WriteToFitsFile(masterPath);
        master.Release();
        var outRoot = Path.Combine(_root, "out");
        var options = new DatasetStarlessReport.RunOptions([masterPath], outRoot, ProbeHoles: 0);
        var started = DateTimeOffset.UtcNow;

        (await DatasetStarlessReport.RunAsync(options, cancellationToken: ct)).Measured.ShouldBe(1);
        (await DatasetStarlessReport.RunAsync(options, cancellationToken: ct)).Skipped.ShouldBe(1);

        var lines = await File.ReadAllLinesAsync(Path.Combine(outRoot, "stats", DatasetStarlessReport.ProvenanceFileName), ct);
        foreach (var line in lines)
        {
            output.WriteLine(line);
        }
        lines.Length.ShouldBe(2, "one line per run");
        foreach (var line in lines)
        {
            var record = JsonSerializer.Deserialize(line, DatasetStarlessJsonContext.Default.StarlessRunProvenance).ShouldNotBeNull();
            record.Commit.ShouldNotBeNullOrEmpty("a build of a git checkout carries its commit");
            record.Commit.ShouldMatch("^[0-9a-f]{40}$");
            record.Commit.ShouldBe(BuildInfo.CommitSha);
            record.Version.ShouldBe(BuildInfo.Version);
            record.StartedUtc.ShouldBeGreaterThanOrEqualTo(started);
            record.Builder.ShouldBe(StarlessPlateOptions.Default);
            record.Masters.ShouldBe(1);
            record.WritePlates.ShouldBeTrue();
        }
    }

    // #2203: dataset starless-plates --detection-sigma. A run given the finder's threshold builds its plates with it and says
    // so in its provenance line, so a store built with another threshold is never read as the default one.
    [Fact]
    public async Task ARunGivenAnotherThresholdBuildsWithItAndRecordsIt()
    {
        var ct = TestContext.Current.CancellationToken;
        var masterPath = Path.Combine(_root, "master.fits");
        Directory.CreateDirectory(_root);
        var master = SyntheticMaster(seed: 1);
        master.WriteToFitsFile(masterPath);
        master.Release();
        // The stars are found at the default 5; the finder's threshold is in the matched-filtered plane's noise, where the stars
        // stand higher than in the raw pixels, so the high threshold is out of reach of any master, not just of this one.
        var defaultRoot = Path.Combine(_root, "out-default");
        var highRoot = Path.Combine(_root, "out-high");
        var plate = StarlessPlateOptions.Default with { DetectionSigma = 1e6f };

        (await DatasetStarlessReport.RunAsync(new DatasetStarlessReport.RunOptions([masterPath], defaultRoot, ProbeHoles: 0), cancellationToken: ct))
            .Measured.ShouldBe(1);
        (await DatasetStarlessReport.RunAsync(new DatasetStarlessReport.RunOptions([masterPath], highRoot, ProbeHoles: 0, Plate: plate), cancellationToken: ct))
            .Measured.ShouldBe(1);

        var name = Path.GetFileName(masterPath);
        var defaultStore = await DatasetStarlessReport.ReadAsync(Path.Combine(defaultRoot, "stats", DatasetStarlessReport.StoreFileName), cancellationToken: ct);
        var highStore = await DatasetStarlessReport.ReadAsync(Path.Combine(highRoot, "stats", DatasetStarlessReport.StoreFileName), cancellationToken: ct);
        defaultStore[name].Found.ShouldBeGreaterThan(0, "the default threshold finds the stars");
        highStore[name].Found.ShouldBe(0, "no star reaches 1e6 sigma, so the plate was built with the threshold given");

        var line = (await File.ReadAllLinesAsync(Path.Combine(highRoot, "stats", DatasetStarlessReport.ProvenanceFileName), ct)).ShouldHaveSingleItem();
        var record = JsonSerializer.Deserialize(line, DatasetStarlessJsonContext.Default.StarlessRunProvenance).ShouldNotBeNull();
        record.Builder.ShouldBe(plate);
        record.Builder.DetectionSigma.ShouldBe(1e6f);
    }

    // #2910: a run that takes the giant stars out first says so in its provenance, in the store and in the star table; the stars' file holds
    // the giant's light, so it still is the master less the plate; and the profile measured by itself is the one the plate was built with.
    [Fact]
    public async Task ARunThatTakesTheGiantsOutFirstSaysSo()
    {
        var ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(_root);
        var masterPath = Path.Combine(_root, "master.fits");
        // The strongest star left on this photo is one of those a star's form is read off. Without the giant's word it passes for burnt out and
        // is left aside, and the profile comes out another.
        var scene = GiantStarScene.Draw(size: 320, channels: 1, spikes: false, reflection: false, stars: 120, nebula: 0, seed: 7);
        scene.PhotoImage.WriteToFitsFile(masterPath);
        var (outRoot, platesDir) = (Path.Combine(_root, "out"), Path.Combine(_root, "out", "plates"));
        var options = new DatasetStarlessReport.RunOptions([masterPath], outRoot, ProbeHoles: 0, GiantsFirst: true);

        (await DatasetStarlessReport.RunAsync(options, cancellationToken: ct)).Measured.ShouldBe(1);

        var line = (await File.ReadAllLinesAsync(Path.Combine(outRoot, "stats", DatasetStarlessReport.ProvenanceFileName), ct)).ShouldHaveSingleItem();
        JsonSerializer.Deserialize(line, DatasetStarlessJsonContext.Default.StarlessRunProvenance).ShouldNotBeNull().GiantsFirst.ShouldBeTrue();
        var store = await DatasetStarlessReport.ReadAsync(Path.Combine(outRoot, "stats", DatasetStarlessReport.StoreFileName), cancellationToken: ct);
        store["master.fits"].Giants.ShouldBe(1);
        var giant = (await StarlessCatalogue.ReadAsync(StarlessCatalogue.PathFor(platesDir, "master"), ct))[^1];
        (giant.Model, giant.Saturated).ShouldBe((StarFitModel.Profile, true));
        ((double)giant.X).ShouldBe(scene.X, .5);

        Image.TryReadFitsFile(Path.Combine(platesDir, "master_plate.fits"), out var plate, out _).ShouldBeTrue();
        Image.TryReadFitsFile(Path.Combine(platesDir, "master_stars.fits"), out var stars, out _).ShouldBeTrue();
        var (x, y) = ((int)scene.X, (int)scene.Y);
        foreach (var (px, py) in (ReadOnlySpan<(int, int)>)[(x, y), (x + 30, y), (x, y - 70)])
        {
            var (starless, light) = (plate.ShouldNotBeNull().GetChannelSpan(0)[(py * scene.Size) + px], stars.ShouldNotBeNull().GetChannelSpan(0)[(py * scene.Size) + px]);
            (starless + light).ShouldBe(scene.Photo[0][py, px], 1e-6f);
            light.ShouldBeGreaterThan(5 * GiantStarScene.Noise, "the giant reaches there");
        }

        var profilePath = StarlessFieldProfile.PathFor(platesDir, "master");
        var written = await File.ReadAllTextAsync(profilePath, ct);
        File.Delete(profilePath);
        (await DatasetStarlessReport.RunAsync(options with { ProfilesOnly = true }, cancellationToken: ct)).Measured.ShouldBe(1);
        (await File.ReadAllTextAsync(profilePath, ct)).ShouldBe(written);
    }

    // #2920 review: a back-fill follows what each plate was built from, never the run's option. The command takes the giants out by
    // default, and a plate built without the step (every stored one) would be given the profile of another calibration.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AProfileIsMeasuredAsItsPlateWasBuilt(bool plateWithGiantsOut)
    {
        var ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(_root);
        var masterPath = Path.Combine(_root, "master.fits");
        GiantStarScene.Draw(size: 320, channels: 1, spikes: false, reflection: false, stars: 120, nebula: 0, seed: 7).PhotoImage.WriteToFitsFile(masterPath);
        var (outRoot, platesDir) = (Path.Combine(_root, "out"), Path.Combine(_root, "out", "plates"));
        var options = new DatasetStarlessReport.RunOptions([masterPath], outRoot, ProbeHoles: 0, GiantsFirst: plateWithGiantsOut);
        (await DatasetStarlessReport.RunAsync(options, cancellationToken: ct)).Measured.ShouldBe(1);
        var profilePath = StarlessFieldProfile.PathFor(platesDir, "master");
        var written = await File.ReadAllTextAsync(profilePath, ct);

        File.Delete(profilePath);
        (await DatasetStarlessReport.RunAsync(options with { ProfilesOnly = true, GiantsFirst = !plateWithGiantsOut }, cancellationToken: ct))
            .Measured.ShouldBe(1);

        (await File.ReadAllTextAsync(profilePath, ct)).ShouldBe(written);
        var lines = await File.ReadAllLinesAsync(Path.Combine(outRoot, "stats", DatasetStarlessReport.ProvenanceFileName), ct);
        JsonSerializer.Deserialize(lines[^1], DatasetStarlessJsonContext.Default.StarlessRunProvenance).ShouldNotBeNull().GiantsFirst.ShouldBeFalse();
        var report = await File.ReadAllTextAsync(Path.Combine(outRoot, "stats", DatasetStarlessReport.ReportFileName), ct);
        var row = report.Split('\n').Where(static l => l.StartsWith("| master.fits ", StringComparison.Ordinal)).ShouldHaveSingleItem();
        row.Contains("(no giant step)", StringComparison.Ordinal).ShouldBe(!plateWithGiantsOut);
        row.Contains("(1 giants)", StringComparison.Ordinal).ShouldBe(plateWithGiantsOut);
    }

    // #2926: a plate whose stars went out of red where red lies says so in the store and the report, and a profile measured by itself later follows that
    // record: it is measured on the master with its colours laid together, or as it is, never by the run's option.
    [Theory]
    [InlineData(0f)]
    [InlineData(.1f)]
    [InlineData(.5f)] // red is laid by it and blue is not, though the profile run's default would lay both
    public async Task AProfileIsMeasuredOnTheColoursItsPlateWasBuiltFrom(float colourGapPx)
    {
        var ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(_root);
        var masterPath = Path.Combine(_root, "master.fits");
        ColourMaster(redX: .7, redY: -.3, blueX: -.25).WriteToFitsFile(masterPath);
        var (statsDir, platesDir) = (Path.Combine(_root, "out", "stats"), Path.Combine(_root, "out", "plates"));
        var options = new DatasetStarlessReport.RunOptions([masterPath], Path.Combine(_root, "out"), ProbeHoles: 0,
            Plate: StarlessPlateOptions.Default with { ColourGapPx = colourGapPx });
        (await DatasetStarlessReport.RunAsync(options, cancellationToken: ct)).Measured.ShouldBe(1);
        var profilePath = StarlessFieldProfile.PathFor(platesDir, "master");
        var written = await File.ReadAllTextAsync(profilePath, ct);

        File.Delete(profilePath);
        var lines = new List<string>();
        (await DatasetStarlessReport.RunAsync(options with { ProfilesOnly = true, Plate = null }, progress: new Immediate(lines.Add), cancellationToken: ct)).Measured.ShouldBe(1);

        (await File.ReadAllTextAsync(profilePath, ct)).ShouldBe(written);
        lines.ShouldContain(static l => l.Contains("matches the plate's beta", StringComparison.Ordinal));
        var off = (await DatasetStarlessReport.ReadAsync(Path.Combine(statsDir, DatasetStarlessReport.StoreFileName), cancellationToken: ct))["master.fits"].ColoursOffPx;
        var report = await File.ReadAllTextAsync(Path.Combine(statsDir, DatasetStarlessReport.ReportFileName), ct);
        var colours = report.Split('\n').Where(static l => l.StartsWith("| master.fits ", StringComparison.Ordinal)).ShouldHaveSingleItem().Split('|')[7].Trim();
        output.WriteLine($"{off:0.000} px off, in the report {colours}");
        if (colourGapPx > 0f)
        {
            ((double)off).ShouldBe(Math.Sqrt((.7 * .7) + (.3 * .3)), .05);
            colours.ShouldBe(off.ToString("F2", CultureInfo.InvariantCulture));
        }
        else
        {
            (off, colours).ShouldBe((0f, "-"));
        }
    }

    /// <summary>A small colour master, its red and blue off green by so much.</summary>
    private static Image ColourMaster(double redX, double redY, double blueX)
    {
        const int size = 320;
        var rng = new Random(3);
        var stars = Enumerable.Range(0, 130).Select(_ => (X: 12 + (rng.NextDouble() * (size - 24)), Y: 12 + (rng.NextDouble() * (size - 24)), Peak: .02 + (rng.NextDouble() * .3))).ToArray();
        var profile = StarProfile.Round(StarProfileFamily.Moffat, 3.0, 3.0);
        var planes = new float[3][,];
        for (var c = 0; c < planes.Length; c++)
        {
            var plane = planes[c] = new float[size, size];
            for (var i = 0; i < plane.Length; i++)
            {
                plane[i / size, i % size] = (float)(0.1 + (0.001 * StarInjection.Gaussian(rng)));
            }
            foreach (var star in stars)
            {
                var (cx, cy) = c switch { 0 => (star.X + redX, star.Y + redY), 2 => (star.X + blueX, star.Y), _ => (star.X, star.Y) };
                for (var y = Math.Max(0, (int)cy - 12); y <= Math.Min(size - 1, (int)cy + 12); y++)
                {
                    for (var x = Math.Max(0, (int)cx - 12); x <= Math.Min(size - 1, (int)cx + 12); x++)
                    {
                        plane[y, x] += (float)(star.Peak * profile.PixelMean(x, y, cx, cy));
                    }
                }
            }
        }
        return new Image(planes, BitDepth.Float32, 1f, 0f, 0f, new ImageMeta { SensorType = SensorType.Color });
    }

    /// <summary>A small mono master: a flat sky, white noise and a scatter of round Moffat stars.</summary>
    private static Image SyntheticMaster(int seed)
    {
        var rng = new Random(seed);
        var plane = new float[Size, Size];
        for (var y = 0; y < Size; y++)
        {
            for (var x = 0; x < Size; x++)
            {
                plane[y, x] = (float)(0.1 + (0.001 * StarInjection.Gaussian(rng)));
            }
        }
        var profile = StarProfile.Round(StarProfileFamily.Moffat, 3.0, 3.0);
        for (var s = 0; s < 25; s++)
        {
            var cx = 12 + (rng.NextDouble() * (Size - 24));
            var cy = 12 + (rng.NextDouble() * (Size - 24));
            var amplitude = 0.02 + (rng.NextDouble() * 0.3);
            for (var y = Math.Max(0, (int)cy - 12); y <= Math.Min(Size - 1, (int)cy + 12); y++)
            {
                for (var x = Math.Max(0, (int)cx - 12); x <= Math.Min(Size - 1, (int)cx + 12); x++)
                {
                    plane[y, x] += (float)(amplitude * profile.PixelMean(x, y, cx, cy));
                }
            }
        }
        return new Image([plane], BitDepth.Float32, 1f, 0f, 0f, new ImageMeta());
    }

    private sealed class Immediate(Action<string> report) : IProgress<string>
    {
        public void Report(string value) => report(value);
    }
}
