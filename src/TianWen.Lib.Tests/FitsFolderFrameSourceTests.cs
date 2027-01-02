using System;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Calibration;
using TianWen.Lib.Imaging.Stacking;
using Xunit;
using TianWen.Lib.Devices;

namespace TianWen.Lib.Tests;

public class FitsFolderFrameSourceTests : IDisposable
{
    private readonly TempFolders _folders = new TempFolders();

    public void Dispose() => _folders.Dispose();

    // Smallest possible synthetic FITS file: 4x4 mono float32. Constructor
    // signature mirrors the real ImageMeta layout so the only thing the tests
    // vary per call is what we want to assert against.
    private static Image MakeSynthetic(FrameType type, float exposureSec, Filter? filter = null, float ccdTempC = -10f)
    {
        var channel = new float[4, 4];
        for (var h = 0; h < 4; h++)
            for (var w = 0; w < 4; w++)
                channel[h, w] = 0.1f * (h * 4 + w);

        var meta = new ImageMeta(
            Instrument: "synthetic",
            ExposureStartTime: new DateTimeOffset(2026, 5, 14, 21, 0, 0, TimeSpan.Zero),
            ExposureDuration: TimeSpan.FromSeconds(exposureSec),
            FrameType: type,
            Telescope: "TestScope",
            PixelSizeX: 3.76f,
            PixelSizeY: 3.76f,
            FocalLength: 400,
            FocusPos: FocuserPositions.None,
            Filter: filter ?? Filter.Luminance,
            BinX: 1,
            BinY: 1,
            CCDTemperature: ccdTempC,
            SensorType: SensorType.Monochrome,
            BayerOffsetX: 0,
            BayerOffsetY: 0,
            RowOrder: RowOrder.TopDown,
            Latitude: float.NaN,
            Longitude: float.NaN);

        return new Image([channel], BitDepth.Float32, maxValue: 1f, minValue: 0f, pedestal: 0f, imageMeta: meta);
    }

    private static string WriteFits(string folder, string name, Image image)
    {
        var path = Path.Combine(folder, name);
        image.WriteToFitsFile(path);
        return path;
    }

    private string CreateTempDir([System.Runtime.CompilerServices.CallerMemberName] string? name = null)
        => _folders.Create((name ?? "unnamed") + "-").FullName;

    [Fact]
    public async Task ConstructingWithMissingFolderThrows()
    {
        var nonExistent = Path.Combine(Path.GetTempPath(), $"does-not-exist-{Guid.NewGuid():N}");
        Should.Throw<DirectoryNotFoundException>(() => new FitsFolderFrameSource(nonExistent));
        await Task.CompletedTask;
    }

    [Fact]
    public async Task EmptyFolderYieldsNothing()
    {
        var dir = CreateTempDir();
        var source = new FitsFolderFrameSource(dir);

        var ct = TestContext.Current.CancellationToken;
        var frames = await CollectAsync(source.EnumerateAsync(ct), ct);

        frames.ShouldBeEmpty();
    }

    [Fact]
    public async Task EnumeratesOnlyFitsFiles()
    {
        var dir = CreateTempDir();
        WriteFits(dir, "light_01.fits", MakeSynthetic(FrameType.Light, 30f));
        WriteFits(dir, "light_02.fits", MakeSynthetic(FrameType.Light, 30f));
        File.WriteAllText(Path.Combine(dir, "log.txt"), "not a fits file");
        File.WriteAllText(Path.Combine(dir, "image.png"), "not a fits file");

        var source = new FitsFolderFrameSource(dir);
        var ct = TestContext.Current.CancellationToken;
        var frames = await CollectAsync(source.EnumerateAsync(ct), ct);

        frames.Count.ShouldBe(2);
        frames.All(f => f.Path.EndsWith(".fits")).ShouldBeTrue();
    }

    [Fact]
    public async Task PopulatesFrameInfoFromHeaders()
    {
        var dir = CreateTempDir();
        WriteFits(dir, "bias.fits", MakeSynthetic(FrameType.Bias, 0.001f, filter: Filter.Luminance, ccdTempC: -10f));
        WriteFits(dir, "dark.fits", MakeSynthetic(FrameType.Dark, 300f, filter: Filter.Luminance, ccdTempC: -10f));
        WriteFits(dir, "flat.fits", MakeSynthetic(FrameType.Flat, 0.5f, filter: Filter.HydrogenAlpha, ccdTempC: -10f));

        var source = new FitsFolderFrameSource(dir);
        var ct = TestContext.Current.CancellationToken;
        var frames = await CollectAsync(source.EnumerateAsync(ct), ct);

        frames.Count.ShouldBe(3);
        var byType = frames.ToDictionary(f => f.FrameType);

        byType[FrameType.Bias].Width.ShouldBe(4);
        byType[FrameType.Bias].Height.ShouldBe(4);
        byType[FrameType.Bias].ChannelCount.ShouldBe(1);
        byType[FrameType.Bias].Meta.ExposureDuration.ShouldBe(TimeSpan.FromSeconds(0.001));

        byType[FrameType.Dark].Meta.ExposureDuration.ShouldBe(TimeSpan.FromSeconds(300));
        // Filter.HydrogenAlpha's RawName differs after FITS round-trip but the
        // canonical Name + Bandpass survive: those are what downstream grouping
        // by filter cares about.
        byType[FrameType.Flat].Meta.Filter.Name.ShouldBe(Filter.HydrogenAlpha.Name);
        byType[FrameType.Flat].Meta.Filter.Bandpass.ShouldBe(Filter.HydrogenAlpha.Bandpass);
    }

    [Fact]
    public async Task ResultsAreOrderedByPathCaseInsensitive()
    {
        var dir = CreateTempDir();
        // Lexicographic case-insensitive order: a, B, c, Z
        WriteFits(dir, "Z_last.fits", MakeSynthetic(FrameType.Light, 30f));
        WriteFits(dir, "a_first.fits", MakeSynthetic(FrameType.Light, 30f));
        WriteFits(dir, "B_second.fits", MakeSynthetic(FrameType.Light, 30f));
        WriteFits(dir, "c_third.fits", MakeSynthetic(FrameType.Light, 30f));

        var source = new FitsFolderFrameSource(dir);
        var ct = TestContext.Current.CancellationToken;
        var frames = await CollectAsync(source.EnumerateAsync(ct), ct);

        var fileNames = frames.Select(f => Path.GetFileName(f.Path)).ToList();
        fileNames.ShouldBe(["a_first.fits", "B_second.fits", "c_third.fits", "Z_last.fits"]);
    }

    [Fact]
    public async Task RecursiveModeDescendsIntoSubdirectories()
    {
        var dir = CreateTempDir();
        var sub = Path.Combine(dir, "session_01");
        Directory.CreateDirectory(sub);
        WriteFits(dir, "top.fits", MakeSynthetic(FrameType.Light, 30f));
        WriteFits(sub, "nested.fits", MakeSynthetic(FrameType.Light, 30f));

        var topOnly = new FitsFolderFrameSource(dir, recursive: false);
        var ct = TestContext.Current.CancellationToken;
        (await CollectAsync(topOnly.EnumerateAsync(ct), ct)).Count.ShouldBe(1);

        var recursive = new FitsFolderFrameSource(dir, recursive: true);
        (await CollectAsync(recursive.EnumerateAsync(ct), ct)).Count.ShouldBe(2);
    }

    [Fact]
    public async Task LoadFullAsyncRoundTripsTheImage()
    {
        var dir = CreateTempDir();
        var original = MakeSynthetic(FrameType.Light, 60f);
        WriteFits(dir, "frame.fits", original);

        var source = new FitsFolderFrameSource(dir);
        var ct = TestContext.Current.CancellationToken;
        var frames = await CollectAsync(source.EnumerateAsync(ct), ct);
        frames.Count.ShouldBe(1);

        var loaded = await frames[0].LoadFullAsync(ct);
        loaded.Width.ShouldBe(original.Width);
        loaded.Height.ShouldBe(original.Height);
        loaded.ChannelCount.ShouldBe(original.ChannelCount);
        // Spot-check one pixel: FITS round-trip preserves float32 exactly
        loaded[0, 1, 1].ShouldBe(original[0, 1, 1], tolerance: 1e-6f);
    }

    [Fact]
    public async Task LoadFullAsyncThrowsIfFileDisappeared()
    {
        var dir = CreateTempDir();
        WriteFits(dir, "frame.fits", MakeSynthetic(FrameType.Light, 60f));

        var source = new FitsFolderFrameSource(dir);
        var ct = TestContext.Current.CancellationToken;
        var frames = await CollectAsync(source.EnumerateAsync(ct), ct);
        frames.Count.ShouldBe(1);

        File.Delete(frames[0].Path);

        await Should.ThrowAsync<IOException>(async () => await frames[0].LoadFullAsync(ct));
    }

    /// <summary>PR #3090: as many frames are worked on at once as there are threads, but at most four files are read at once. The
    /// file is written only after the load was asked for, so a load that did not wait for a place has found none.</summary>
    [Fact(Timeout = 60_000)]
    public async Task AFrameIsReadOnlyWhenOneOfFourPlacesIsFree()
    {
        var ct = TestContext.Current.CancellationToken;
        var path = Path.Combine(CreateTempDir(), "late.fits");
        var frame = new FrameInfo(path, 4, 4, 1, BitDepth.Float32, MakeSynthetic(FrameType.Light, 30f).ImageMeta);

        var taken = 0;
        try
        {
            for (; taken < 4; taken++)
            {
                await FrameInfo.FileReads.WaitAsync(ct);
            }

            var load = frame.LoadFullAsync(ct);
            WriteFits(Path.GetDirectoryName(path) ?? "", "late.fits", MakeSynthetic(FrameType.Light, 30f));
            FrameInfo.FileReads.Release();
            taken--;

            (await load).Width.ShouldBe(4);
        }
        finally
        {
            if (taken > 0)
            {
                FrameInfo.FileReads.Release(taken);
            }
        }
    }

    [Fact(Timeout = 60_000)]
    public async Task ALoadCancelledWhileItWaitsTakesNoPlace()
    {
        var ct = TestContext.Current.CancellationToken;
        var frame = new FrameInfo(Path.Combine(CreateTempDir(), "never.fits"), 4, 4, 1, BitDepth.Float32, MakeSynthetic(FrameType.Light, 30f).ImageMeta);

        var taken = 0;
        try
        {
            for (; taken < 4; taken++)
            {
                await FrameInfo.FileReads.WaitAsync(ct);
            }

            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var load = frame.LoadFullAsync(cancel.Token);
            cancel.Cancel();

            await Should.ThrowAsync<OperationCanceledException>(async () => await load);
        }
        finally
        {
            if (taken > 0)
            {
                FrameInfo.FileReads.Release(taken);
            }
        }

        // All four can be had again, so none was lost; one given back too many would have thrown above.
        for (var i = 0; i < 4; i++)
        {
            await FrameInfo.FileReads.WaitAsync(ct);
        }
        FrameInfo.FileReads.Release(4);
    }

    /// <summary>PR #3090: the stacker's loops that read a light's file by itself wait for one of the four places too. With all four
    /// taken, a read that did not wait would be done by the time its call returns.</summary>
    [Fact(Timeout = 60_000)]
    public async Task WhatReadsALightByItselfWaitsForAPlaceToo()
    {
        var ct = TestContext.Current.CancellationToken;
        var dir = CreateTempDir();
        var path = Path.Combine(dir, "light.fits");
        WriteFits(dir, "light.fits", MakeSynthetic(FrameType.Light, 30f));
        var frame = new FrameInfo(path, 4, 4, 1, BitDepth.Float32, MakeSynthetic(FrameType.Light, 30f).ImageMeta);
        var recorded = new ManifestFrame(path, StackManifest.DigestData(path), default, default, null);

        var taken = 0;
        try
        {
            for (; taken < 4; taken++)
            {
                await FrameInfo.FileReads.WaitAsync(ct);
            }

            var digest = StackingPipeline.DataDigestOfAsync(frame, ct);
            var ofAPlate = StackingPipeline.ReadLightOfAPlateAsync(recorded, ct);
            var clipped = SaturationCounter.ClippedOfAsync(new RawLightSource(path, Matrix3x2.Identity), noted: null, NullLogger.Instance, ct);
            digest.IsCompleted.ShouldBeFalse("the digest of a light's data");
            ofAPlate.IsCompleted.ShouldBeFalse("the light that a plate was made from");
            clipped.IsCompleted.ShouldBeFalse("a light read again for its clipped photosites");

            FrameInfo.FileReads.Release();
            taken--;

            (await digest).ShouldBe(recorded.DataDigest);
            (await ofAPlate).ShouldNotBeNull().Width.ShouldBe(4);
            (await clipped).ShouldBeEmpty("it states no ceiling");
        }
        finally
        {
            if (taken > 0)
            {
                FrameInfo.FileReads.Release(taken);
            }
        }
    }

    [Fact]
    public async Task CancellationStopsEnumeration()
    {
        var dir = CreateTempDir();
        for (var i = 0; i < 5; i++)
        {
            WriteFits(dir, $"frame_{i:D2}.fits", MakeSynthetic(FrameType.Light, 30f));
        }

        var source = new FitsFolderFrameSource(dir);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Should.ThrowAsync<OperationCanceledException>(async () =>
        {
            await foreach (var _ in source.EnumerateAsync(cts.Token))
            {
                // never reached
            }
        });
    }

    /// <summary>
    /// A frame N.I.N.A. graded out carries a BAD_ prefix, and every consumer of this source -- the
    /// stacker, the calibration resolver, the dataset bake -- must never see it. It is the one
    /// judgement made with the sky in view, and the scan used to read only DIRECTORY names, so 21
    /// BAD_ lights of one session (a roof cutting the aperture for the whole run) baked into a master
    /// that no rejector could clean: a defect in every frame is the consensus, not an outlier.
    ///
    /// <para>The prefix is matched on the file name only. A folder called "BAD LIGHT EXAMPLES" is a
    /// deliberately kept negative set with its own path exclusion, and a directory that merely
    /// contains those letters says nothing about the frames under it.</para>
    /// </summary>
    [Fact]
    public async Task AFrameRejectedAtCaptureIsNeverEnumerated()
    {
        var ct = TestContext.Current.CancellationToken;
        var dir = CreateTempDir();
        WriteFits(dir, "light_01.fits", MakeSynthetic(FrameType.Light, 30f));
        WriteFits(dir, "BAD_light_02.fits", MakeSynthetic(FrameType.Light, 30f));
        WriteFits(dir, "bad_light_03.fits", MakeSynthetic(FrameType.Light, 30f));
        WriteFits(dir, "not_BAD_light_04.fits", MakeSynthetic(FrameType.Light, 30f));

        var source = new FitsFolderFrameSource(dir);
        var frames = await CollectAsync(source.EnumerateAsync(ct), ct);

        frames.Select(f => Path.GetFileName(f.Path)).ShouldBe(
            new[] { "light_01.fits", "not_BAD_light_04.fits" }, ignoreOrder: true,
            "the prefix is a prefix: a name that merely contains it was not graded out");
        source.RejectedAtCapture.ShouldBe(2, "lower case counts too, and the count is what keeps the drop visible");
    }

    /// <summary>#1977: a MAYBE_CLOUD_ frame is a suspicion, skipped by default, kept on request, counted apart from BAD_.</summary>
    [Fact]
    public async Task ASuspectedCloudFrameIsSkippedByDefaultIncludedOnRequestAndCountedApart()
    {
        var ct = TestContext.Current.CancellationToken;
        var dir = CreateTempDir();
        WriteFits(dir, "light_01.fits", MakeSynthetic(FrameType.Light, 30f));
        WriteFits(dir, "MAYBE_CLOUD_light_02.fits", MakeSynthetic(FrameType.Light, 30f));
        WriteFits(dir, "maybe_cloud_light_03.fits", MakeSynthetic(FrameType.Light, 30f));
        WriteFits(dir, "BAD_light_04.fits", MakeSynthetic(FrameType.Light, 30f));

        var byDefault = new FitsFolderFrameSource(dir);
        var kept = await CollectAsync(byDefault.EnumerateAsync(ct), ct);
        kept.Select(f => Path.GetFileName(f.Path)).ShouldBe(new[] { "light_01.fits" });
        byDefault.SuspectedCloudSkipped.ShouldBe(2);
        byDefault.RejectedAtCapture.ShouldBe(1, "a suspicion is not counted as a BAD_ rejection");

        var asked = new FitsFolderFrameSource(dir) { IncludeSuspectedCloud = true };
        var all = await CollectAsync(asked.EnumerateAsync(ct), ct);
        all.Select(f => Path.GetFileName(f.Path)).ShouldBe(
            new[] { "light_01.fits", "MAYBE_CLOUD_light_02.fits", "maybe_cloud_light_03.fits" }, ignoreOrder: true);
        asked.SuspectedCloudSkipped.ShouldBe(0);
        asked.RejectedAtCapture.ShouldBe(1);
    }

    /// <summary>PR #2818: a map beside a master is no frame, and is left out by name before the header read, which for a
    /// <c>.fits.gz</c> one would inflate it whole on every scan.</summary>
    [Fact]
    public async Task AMapSidecarIsLeftOutByNameBeforeTheRead()
    {
        var ct = TestContext.Current.CancellationToken;
        var dir = CreateTempDir();
        WriteFits(dir, "light_01.fits", MakeSynthetic(FrameType.Light, 30f));
        var master = Path.Combine(dir, "master_L.fits");
        WriteFits(dir, "master_L.fits", MakeSynthetic(FrameType.Light, 30f));
        WriteFits(dir, Path.GetFileName(IntegrationFitsWriter.RejectionPathFor(master)), MakeSynthetic(FrameType.Light, 30f));
        WriteFits(dir, Path.GetFileName(IntegrationFitsWriter.CoveragePathFor(master)), MakeSynthetic(FrameType.Light, 30f));

        var source = new FitsFolderFrameSource(dir);
        var frames = await CollectAsync(source.EnumerateAsync(ct), ct);

        frames.Select(f => Path.GetFileName(f.Path)).ShouldBe(new[] { "light_01.fits", "master_L.fits" }, ignoreOrder: true);
        source.MapSidecarsSkipped.ShouldBe(2);
    }

    /// <summary>PR #2818: the archive scan leaves a map sidecar out by name and carries the count, so a dataset run can log it.</summary>
    [Fact]
    public async Task TheArchiveScanCarriesTheMapSidecarCount()
    {
        var ct = TestContext.Current.CancellationToken;
        var dir = CreateTempDir();
        WriteFits(dir, "light_01.fits", MakeSynthetic(FrameType.Light, 30f));
        var master = Path.Combine(dir, "master_L.fits");
        WriteFits(dir, "master_L.fits", MakeSynthetic(FrameType.Light, 30f));
        WriteFits(dir, Path.GetFileName(IntegrationFitsWriter.RejectionPathFor(master)), MakeSynthetic(FrameType.Light, 30f));

        var scan = await TianWen.Lib.Imaging.Dataset.SessionDiscovery.ScanAsync(
            new TianWen.Lib.Imaging.Dataset.DatasetBuildOptions { ArchiveRoots = [dir], OutputDir = CreateTempDir(), UseHeaderIndex = false },
            cancellationToken: ct);

        scan.MapSidecarsSkipped.ShouldBe(1);
        scan.Frames.Select(f => Path.GetFileName(f.Frame.Path)).ShouldBe(new[] { "light_01.fits", "master_L.fits" }, ignoreOrder: true);
    }

    private static async Task<System.Collections.Generic.List<FrameInfo>> CollectAsync(System.Collections.Generic.IAsyncEnumerable<FrameInfo> source, CancellationToken ct)
    {
        var list = new System.Collections.Generic.List<FrameInfo>();
        await foreach (var item in source.WithCancellation(ct))
        {
            list.Add(item);
        }
        return list;
    }
}
