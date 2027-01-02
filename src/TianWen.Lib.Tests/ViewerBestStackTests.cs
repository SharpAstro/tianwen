using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using DIR.Lib;
using SharpAstro.Ser;
using Shouldly;
using TianWen.Lib.Astrometry.Catalogs;
using TianWen.Lib.Imaging;
using TianWen.UI.Abstractions;
using Xunit;
using TianWen.Lib.Devices;

namespace TianWen.Lib.Tests;

/// <summary>
/// The viewer's Auto stack (#1159, A4 #1391; the Best stack folded into it, #817) end to end through the host <c>tianwen-fits</c> runs
/// (<see cref="ViewerE2E"/>): a SER opened, Shift+K, and the capture is identified and stacked by the routine <c>planetary stack --auto</c>
/// runs, both masters written beside it under that verb's names, its view shown over the capture.
/// </summary>
[Collection(ViewerPlanetaryCollection.Name)]
public class ViewerBestStackTests
{
    [Theory(Timeout = 180_000)]
    [InlineData(1f)]
    [InlineData(1.5f)]
    public async Task ShiftKShowsTheWholeCaptureAsTheAutoViewAndWritesBothMasters(float dpi)
    {
        await using var e2e = ViewerE2E.StartBesideOthers(dpi);
        var ct = TestContext.Current.CancellationToken;
        var capture = WriteCapture(Path.Combine(e2e.Folder, "2024-12-15-1256_7-Jupiter.ser"));
        e2e.Host.HandleDropFile(capture);
        await e2e.PumpUntilAsync(() => e2e.State.SequencePath == capture, "the capture to open", ct);

        e2e.Key(InputKey.K, InputModifier.Shift);
        await AutoOnShowAsync(e2e, ct);

        // What the run did is said once its Auto view is on screen (its upload clears the status line first).
        await e2e.PumpUntilAsync(() => e2e.State.StatusMessage?.StartsWith("Full stack:", StringComparison.Ordinal) == true,
            "the Auto stack's note", ct);

        File.Exists(Path.Combine(e2e.Folder, "master_2024-12-15-1256_7-Jupiter_auto.fits")).ShouldBeTrue();
        File.Exists(Path.Combine(e2e.Folder, "master_2024-12-15-1256_7-Jupiter_auto_sharpened.fits")).ShouldBeTrue();
        e2e.State.AutoStackProgress.ShouldBeNull();
        // The capture stays open: Auto is a view of it (#1314 part 2), never a file opened in its place.
        e2e.State.SequencePath.ShouldBe(capture);
        e2e.State.PlanetaryView.ShouldBe(PlanetaryView.Auto);
        // No telescope given, read or last used, so the sharpening is the preset's, and the note says so.
        e2e.State.StatusMessage.ShouldNotBeNull().ShouldContain("PlanetaryDefault");
        // The master names its planet, and shows in the stretch planetary stack's preview is rendered with, never the deep-sky
        // auto-stretch: the same uniforms, so the viewer shows what the PNG shows.
        var document = e2e.Controller.ShownDocument.ShouldNotBeNull();
        document.UnstretchedImage.ImageMeta.ObjectName.ShouldBe("Jupiter");
        e2e.State.StretchMode.ShouldBe(StretchMode.Planetary);
        var shown = document.ComputeStretchUniforms(e2e.State.StretchMode, e2e.State.StretchParameters);
        var preview = document.UnstretchedImage.ComputePlanetaryStretchUniforms();
        (shown.Mode, shown.Pedestal, shown.Rescale, shown.Midtones).ShouldBe((preview.Mode, preview.Pedestal, preview.Rescale, preview.Midtones));
    }

    [Theory(Timeout = 180_000)]
    [InlineData(1f)]
    [InlineData(1.5f)]
    public async Task TheAutoStacksNoteWaitsForTheViewsReSharpenAndStaysOnScreen(float dpi)
    {
        // #2090: the Auto view's dials, swapped in as it comes on show, ask its master sharpened again, and that master's upload clears the
        // status line. A note said before it landed was gone for good, and a loaded Windows runner waited three minutes for it. Held here,
        // so the order is the test's, not the machine's.
        await using var e2e = ViewerE2E.Start(dpi);
        var ct = TestContext.Current.CancellationToken;
        var capture = WriteCapture(Path.Combine(e2e.Folder, "2024-12-15-1256_7-Jupiter.ser"));
        e2e.Host.HandleDropFile(capture);
        await e2e.PumpUntilAsync(() => e2e.State.SequencePath == capture, "the capture to open", ct);

        var gate = new TaskCompletionSource();
        e2e.Controller.AutoLayerSharpenGate = gate.Task;
        e2e.Key(InputKey.K, InputModifier.Shift);
        await e2e.PumpUntilAsync(() => e2e.Controller.ViewLayers.Auto is { HasMaster: true, IsSettled: false } layer
            && ReferenceEquals(e2e.Controller.Source, layer) && !e2e.Controller.IsAutoStackPending, "the Auto view on show, its re-sharpen held", ct,
            untilTimeout: true);

        for (var i = 0; i < 20; i++)
        {
            e2e.Frame();
            e2e.State.StatusMessage?.StartsWith("Full stack:", StringComparison.Ordinal).ShouldNotBe(true,
                "the note is said only once the view's re-sharpen has landed: '" + e2e.State.StatusMessage + "'");
        }

        // It is waited for, and nothing is drawn for that: every refresh of the display was, for as long as it took.
        e2e.Settle();
        e2e.Loop.LeftAloneFor.ShouldBe(TimeSpan.Zero, "nobody reports that it is done, so the window looks for it");

        gate.SetResult();
        await e2e.PumpUntilAsync(() => e2e.State.StatusMessage?.StartsWith("Full stack:", StringComparison.Ordinal) == true,
            "the Auto stack's note", ct, untilTimeout: true);
        for (var i = 0; i < 20; i++)
        {
            e2e.Frame();
        }
        e2e.Controller.ViewLayers.Auto.ShouldNotBeNull().IsSettled.ShouldBeTrue();
        e2e.State.StatusMessage.ShouldNotBeNull().ShouldStartWith("Full stack:");
    }

    [Theory(Timeout = 180_000)]
    [InlineData(1f)]
    [InlineData(1.5f)]
    public async Task TheAutoSegmentNamesTheStageTheRunIsInAndReturnsToAutoWhenDone(float dpi)
    {
        // #1879: Stacking with its percent, then a later stage by its word, never a percent frozen at 99.
        // One design size at both scales, or at 1.5x the controls leave the scrub track no width (#1509).
        await using var e2e = ViewerE2E.StartBesideOthers(dpi, width: (uint)(1600 * dpi), height: (uint)(1000 * dpi));
        var ct = TestContext.Current.CancellationToken;
        var capture = WriteCapture(Path.Combine(e2e.Folder, "2024-12-15-1256_7-Jupiter.ser"));
        e2e.Host.HandleDropFile(capture);
        await e2e.PumpUntilAsync(() => e2e.State.SequencePath == capture, "the capture to open", ct);
        e2e.State.AutoSegmentLabel.ShouldBe("Full");
        bool IsTheTrack(HitResult hit) => hit is HitResult.SliderStateHit { State: var slider } && ReferenceEquals(slider, e2e.Viewer.Scrub);
        await e2e.PumpUntilAsync(() => e2e.Viewer.PaintedRegions().Any(r => IsTheTrack(r.Result)), "the scrub track to be painted", ct);
        var trackX = e2e.Region(IsTheTrack, "the scrub track").X;

        var seen = new System.Collections.Generic.List<string>();
        e2e.Key(InputKey.K, InputModifier.Shift);
        await e2e.PumpUntilAsync(() =>
        {
            var label = e2e.State.AutoSegmentLabel;
            // The scrub track starts where it did at "Full" whatever the segment says: a stage's word must neither resize the view
            // switch nor push the track off. Read each tick, so it holds for any stage the pump happens to see.
            e2e.Region(IsTheTrack, "the scrub track").X.ShouldBe(trackX, 0.5f, "the scrub track's left edge at " + label);
            if (seen.Count == 0 || seen[^1] != label)
            {
                seen.Add(label);
            }
            return label == "Full" && seen.Count > 1 && !e2e.Controller.IsAutoStackPending;
        }, "the Auto stack to end", ct, untilTimeout: true);

        seen.ShouldContain(l => l.StartsWith("Stacking", StringComparison.Ordinal));
        seen.ShouldContain(l => !l.StartsWith("Stacking", StringComparison.Ordinal) && l != "Full" && !l.Contains('%'),
            "a stage after Stacking is named, with no percent: " + string.Join(" | ", seen));
        seen[^1].ShouldBe("Full");
    }

    [Theory(Timeout = 180_000)]
    [InlineData(1f)]
    [InlineData(1.5f)]
    public async Task AStrengthChosenInThePanelTakesTheAutoStackPastTheTruth(float dpi)
    {
        // #1251: the truth by default, a post's look as an option. The panel's strength reaches the run, and its note says so.
        await using var e2e = ViewerE2E.StartBesideOthers(dpi);
        var ct = TestContext.Current.CancellationToken;
        var capture = WriteCapture(Path.Combine(e2e.Folder, "2024-12-15-1256_7-Jupiter.ser"));
        e2e.Host.HandleDropFile(capture);
        await e2e.PumpUntilAsync(() => e2e.State.SequencePath == capture, "the capture to open", ct);
        e2e.State.PlanetaryStrength.ShouldBe(1, "the truth until the panel says otherwise");

        e2e.Click(e2e.EnhanceRegion(h => h is HitResult.ButtonHit { Action: "Strength2" }, "the strength 2 button"));
        e2e.Frame();
        e2e.State.PlanetaryStrength.ShouldBe(2);
        e2e.Key(InputKey.K, InputModifier.Shift);
        // The Auto view's upload clears the status line, so the note is waited for after it, and held as it is seen: the pump's last
        // frame may clear it again before the assertion reads it.
        await AutoOnShowAsync(e2e, ct);
        string? note = null;
        await e2e.PumpUntilAsync(() => (note = e2e.State.StatusMessage)?.StartsWith("Full stack:", StringComparison.Ordinal) == true,
            "the Auto stack's note", ct);

        note.ShouldNotBeNull().ShouldContain("strength 2 past the truth");
    }

    [Theory(Timeout = 180_000)]
    [InlineData(1f)]
    [InlineData(1.5f)]
    public async Task ACaptureWhoseNameGivesNoPlanetTakesThePlanetChosenInThePanel(float dpi)
    {
        // A twin named "calibrated" gave the run no planet, so its sharpening was the preset's (reported 2026-10-02).
        await using var e2e = ViewerE2E.StartBesideOthers(dpi);
        var ct = TestContext.Current.CancellationToken;
        var capture = WriteCapture(Path.Combine(e2e.Folder, "calibrated.ser"));
        e2e.Host.HandleDropFile(capture);
        await e2e.PumpUntilAsync(() => e2e.State.SequencePath == capture, "the capture to open", ct);

        e2e.State.PlanetaryBody = CatalogIndex.Jupiter;
        e2e.Key(InputKey.K, InputModifier.Shift);
        await AutoOnShowAsync(e2e, ct);

        File.Exists(Path.Combine(e2e.Folder, "master_calibrated_auto_sharpened.fits")).ShouldBeTrue();
        e2e.State.AutoIdentity.ShouldNotBeNull().PlanetFrom.ShouldBe("given");
        e2e.Controller.ShownDocument.ShouldNotBeNull().UnstretchedImage.ImageMeta.ObjectName.ShouldBe("Jupiter");
        e2e.State.StretchMode.ShouldBe(StretchMode.Planetary);
    }

    [Theory(Timeout = 60_000)]
    [InlineData(1f)]
    [InlineData(1.5f)]
    public async Task AFrameWhoseObjectNamesAPlanetOpensInThePlanetaryStretchBetweenDeepSkyFrames(float dpi)
    {
        await using var e2e = ViewerE2E.StartBesideOthers(dpi);
        var ct = TestContext.Current.CancellationToken;
        var deepSky = e2e.WriteColourFits("deep-sky.fits");
        await e2e.OpenAsync(deepSky, ct);
        e2e.State.StretchMode.ShouldNotBe(StretchMode.None, "a deep-sky frame takes the auto-stretch");

        var plane = new float[64, 64];
        plane[32, 32] = 0.8f;
        var planetary = Path.Combine(e2e.Folder, "planetary.fits");
        new Image([plane], BitDepth.Float32, 0.8f, 0f, 0f,
            new ImageMeta("e2e", DateTimeOffset.UnixEpoch, TimeSpan.FromSeconds(1), FrameType.Light, "",
                0f, 0f, -1, FocuserPositions.None, Filter.None, 1, 1, float.NaN, SensorType.Monochrome, 0, 0,
                RowOrder.TopDown, float.NaN, float.NaN, ObjectName: "Jupiter")).WriteToFitsFile(planetary);
        await e2e.OpenAsync(planetary, ct);
        e2e.State.StretchMode.ShouldBe(StretchMode.Planetary, "a planet's frame opens in the planetary stretch");

        // T to linear and back returns to the planetary stretch, not the deep-sky default.
        e2e.Key(InputKey.T);
        e2e.State.StretchMode.ShouldBe(StretchMode.None);
        e2e.Key(InputKey.T);
        e2e.State.StretchMode.ShouldBe(StretchMode.Planetary);

        // And a deep-sky frame after it takes the auto-stretch again.
        await e2e.OpenAsync(e2e.WriteColourFits("deep-sky-2.fits", level: 7f), ct);
        e2e.State.StretchMode.ShouldBe(ViewerActions.DefaultStretchMode);
    }

    [Theory(Timeout = 60_000)]
    [InlineData(1f)]
    [InlineData(1.5f)]
    public async Task ACaptureWhoseHeaderNamesItsTelescopeShowsThatTelescope(float dpi)
    {
        // A TianWen recording says in its header which telescope took it (#1179), and its Auto stack needs no telescope set by hand.
        await using var e2e = ViewerE2E.StartBesideOthers(dpi);
        var ct = TestContext.Current.CancellationToken;
        e2e.State.PlanetaryApertureMm = null;
        e2e.State.PlanetaryDesign = TianWen.Lib.Devices.OpticalDesign.Refractor;
        var capture = WriteCapture(Path.Combine(e2e.Folder, "Jupiter_Red_2024-12-15T12_56_44_OTA1.ser"), telescope: "254 mm f/4.7 Newtonian, Test OTA");
        e2e.Host.HandleDropFile(capture);
        await e2e.PumpUntilAsync(() => e2e.State.SequencePath == capture, "the capture to open", ct);

        (e2e.State.PlanetaryApertureMm, e2e.State.PlanetaryDesign).ShouldBe(((int?)254, TianWen.Lib.Devices.OpticalDesign.Newtonian));

        // A capture that names none leaves the panel's own.
        var other = WriteCapture(Path.Combine(e2e.Folder, "calibrated.ser"));
        e2e.Host.HandleDropFile(other);
        await e2e.PumpUntilAsync(() => e2e.State.SequencePath == other, "the second capture to open", ct);
        e2e.State.PlanetaryApertureMm.ShouldBe(254);
    }

    // The Auto view on show: its master built behind its layer, the source the viewer draws, and nothing left in flight.
    internal static async Task<LiveStackPreviewSource> AutoOnShowAsync(ViewerE2E e2e, System.Threading.CancellationToken ct)
    {
        await e2e.PumpUntilAsync(() => e2e.Controller.ViewLayers.Auto is { HasMaster: true, IsBusy: false } best
            && ReferenceEquals(e2e.Controller.Source, best) && !e2e.Controller.IsAutoStackPending, "the Auto view to show", ct, untilTimeout: true);
        return e2e.Controller.ViewLayers.Auto.ShouldNotBeNull();
    }

    // A short Jupiter capture: a textured disk wandering a pixel or two, 8 bits, a frame every 10 ms.
    internal static string WriteCapture(string path, string telescope = "", bool dispersed = false, string instrument = "")
    {
        const int n = 96, frames = 32;
        var random = new Random(7);
        var start = new DateTimeOffset(2024, 12, 15, 12, 56, 44, TimeSpan.Zero);
        using (var writer = new SerWriter(path, n, n, dispersed ? SerColorId.BayerRGGB : SerColorId.Mono, 8, instrument: instrument, telescope: telescope))
        {
            var frame = new byte[n * n];
            for (var i = 0; i < frames; i++)
            {
                var (cx, cy) = (48 + (random.NextDouble() * 3) - 1.5, 48 + (random.NextDouble() * 3) - 1.5);
                for (var y = 0; y < n; y++)
                {
                    for (var x = 0; x < n; x++)
                    {
                        // A dispersed capture's photosite (RGGB) sees its colour where the atmosphere put it: red 2 px up, blue 2 px down.
                        var colourDy = !dispersed ? 0 : ((x & 1) + (y & 1)) switch { 0 => -2, 2 => 2, _ => 0 };
                        var (dx, dy) = (x - cx, y - colourDy - cy);
                        var v = (dx * dx) + (dy * dy) < 26 * 26
                            ? 0.5 + (0.25 * Math.Sin(x * 0.6) * Math.Cos(y * 0.55)) + (0.12 * Math.Sin((x - y) * 0.3))
                            : 0.03;
                        frame[(y * n) + x] = (byte)Math.Clamp(v * 255, 0, 255);
                    }
                }
                writer.AppendFrame(frame, start.AddMilliseconds(10 * i));
            }
        }
        return path;
    }
}
