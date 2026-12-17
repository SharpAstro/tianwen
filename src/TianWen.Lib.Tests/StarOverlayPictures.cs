using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using DIR.Lib;
using DotNext.Threading;
using TianWen.Lib.Astrometry.Catalogs;
using TianWen.Lib.Imaging;
using TianWen.Lib.Tests.Helpers;
using TianWen.UI.Abstractions;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// Pictures of the viewer with the star overlay on (#2206), for someone to look at: each frame named by
/// <c>TIANWEN_STAR_OVERLAY_FRAMES</c> (paths, <c>;</c> between them), written into <c>TIANWEN_STAR_OVERLAY_OUT</c>, wide and narrow,
/// fitted and at 1:1, dark and Night. Skipped without both. In <see cref="ThemeCollection"/>, which runs alone as the Viewer
/// collection does, since it switches the process-wide theme to Night (#2169).
/// </summary>
[Collection(ThemeCollection.Name)]
public class StarOverlayPictures
{
    [Fact]
    public async Task PicturesOfTheStarOverlay()
    {
        var frames = Environment.GetEnvironmentVariable("TIANWEN_STAR_OVERLAY_FRAMES");
        var folder = Environment.GetEnvironmentVariable("TIANWEN_STAR_OVERLAY_OUT");
        Assert.SkipWhen(string.IsNullOrEmpty(frames) || string.IsNullOrEmpty(folder), "TIANWEN_STAR_OVERLAY_FRAMES and TIANWEN_STAR_OVERLAY_OUT name no frames");
        Directory.CreateDirectory(folder);

        var ct = TestContext.Current.CancellationToken;
        var db = await SharedCatalogDB.InitAsync(ct);
        foreach (var frame in frames.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var name = Path.GetFileNameWithoutExtension(frame);
            await using var e2e = ViewerE2E.StartBesideOthers(1f, 1600, 1000);
            e2e.Controller.CelestialObjectDB = new AsyncLazy<ICelestialObjectDB>(db);
            e2e.Viewer.PaintsPicture = true;
            await e2e.OpenAsync(frame, ct);
            await e2e.PumpUntilAsync(() => e2e.Controller.Document?.Findings.Stars is not null, "the measured stars", ct);

            var watch = Stopwatch.StartNew();
            e2e.State.ShowStarOverlay = true;
            await LookedForAsync(e2e);
            TestContext.Current.TestOutputHelper?.WriteLine($"{name}: {watch.Elapsed.TotalSeconds:F1} s, {Summary(e2e)}");

            Save("wide");
            e2e.Resize(900, 620);
            Save("narrow");
            e2e.Resize(1600, 1000);
            e2e.State.ZoomToFit = false;
            e2e.State.Zoom = 1f;
            Save("one-to-one");
            if (e2e.Controller.Document?.Findings.Marks?.CatalogueOnly is [var star, ..])
            {
                e2e.State.SelectedStar = new ImagedStar(HFD: float.NaN, StarFWHM: float.NaN, SNR: float.NaN, Flux: float.NaN, XCentroid: star.X, YCentroid: star.Y, Ellipticity: float.NaN);
                Save("selected");
                e2e.State.SelectedStar = null;
            }
            var before = GuiTheme.State;
            try
            {
                GuiTheme.Apply(UiThemeState.Night, GuiTheme.DesktopIsDark);
                Save("night");
            }
            finally
            {
                GuiTheme.Apply(before, GuiTheme.DesktopIsDark);
            }

            void Save(string what)
            {
                e2e.Frame();
                e2e.Frame();
                var surface = e2e.Renderer.Surface;
                File.WriteAllBytes(Path.Combine(folder, $"{name}-{what}.png"), DisplayImageWriter.EncodePng(surface.Pixels, surface.Width, surface.Height));
            }

            Task LookedForAsync(ViewerE2E viewer)
                => viewer.PumpUntilAsync(() => viewer.Controller.Document?.Findings.Marks is not null && !viewer.State.IsFindingStarMarks, "the overlay's stars", ct);

            static string Summary(ViewerE2E viewer)
                => viewer.Controller.Document?.Findings is { Marks: { } marks, Stars: { } measured }
                    ? $"{measured.Count} measured, {marks.Found.Length} found, {marks.Catalogued} in the catalogue, {marks.Matched} of them found, {marks.WhyNoCatalogue}"
                    : "nothing";
        }
    }
}
