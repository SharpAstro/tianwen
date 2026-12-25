using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DIR.Lib;
using SharpAstro.Raster;
using DotNext.Threading;
using NSubstitute;
using Shouldly;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Astrometry.Catalogs;
using TianWen.Lib.Astrometry.PlateSolve;
using TianWen.Lib.Devices;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.StarRemoval;
using TianWen.UI.Abstractions;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// The star overlay in the viewer (#2206): a ring round every star found in the frame, ticks about every star the catalogue
/// puts on it, a legend that says which is which, and a tap on either.
/// </summary>
[Collection("Viewer")]
public class StarMarkOverlayTests
{
    private const int FrameW = 460;
    private const int FrameH = 350;

    /// <summary>A quarter of a degree of sky by the Pleiades, at 5 arcsec a pixel.</summary>
    private static readonly WCS Solution = new WCS(3.79, 24.1)
    {
        CRPix1 = FrameW / 2.0,
        CRPix2 = FrameH / 2.0,
        CD1_1 = -5.0 / 3600.0,
        CD1_2 = 0.0,
        CD2_1 = 0.0,
        CD2_2 = -5.0 / 3600.0,
    };

    private static string WriteFrame(ViewerE2E e2e, string name, IEnumerable<(float X, float Y)> stars, WCS? wcs)
    {
        var random = new Random(2206);
        var plane = new float[FrameH, FrameW];
        for (var y = 0; y < FrameH; y++)
        {
            for (var x = 0; x < FrameW; x++)
            {
                plane[y, x] = 1000f + (40f * (random.NextSingle() + random.NextSingle() - 1f));
            }
        }
        foreach (var (sx, sy) in stars)
        {
            for (var y = Math.Max(0, (int)sy - 8); y < Math.Min(FrameH, (int)sy + 9); y++)
            {
                for (var x = Math.Max(0, (int)sx - 8); x < Math.Min(FrameW, (int)sx + 9); x++)
                {
                    plane[y, x] += 4000f * MathF.Exp(-(((x - sx) * (x - sx)) + ((y - sy) * (y - sy))) / 3.2f);
                }
            }
        }

        var image = new Image([plane], BitDepth.Int16, 65535f, 0f, 0f,
            new ImageMeta("e2e", DateTimeOffset.UnixEpoch, TimeSpan.FromSeconds(1), FrameType.Light, "",
                0f, 0f, -1, FocuserPositions.None, Filter.None, 1, 1, float.NaN, SensorType.Monochrome, 0, 0,
                RowOrder.TopDown, float.NaN, float.NaN));
        var path = Path.Combine(e2e.Folder, name);
        if (wcs is { } solution)
        {
            image.WriteToFitsFile(path, solution);
        }
        else
        {
            image.WriteToFitsFile(path);
        }
        return path;
    }

    /// <summary>The catalogue's stars on the frame, the brightest first, clear of the edge and of each other.</summary>
    private static async Task<(ICelestialObjectDB Db, FrameStar[] Stars)> CataloguedAsync(CancellationToken ct)
    {
        var db = await SharedCatalogDB.InitAsync(ct);
        var (result, why) = await CatalogFrameStars.ReadAsync(Solution, FrameW, FrameH, installed: null, db, ct);
        why.ShouldBeNull();
        var kept = new List<FrameStar>();
        foreach (var star in result.ShouldNotBeNull().Stars.Where(static s => s.X is > 20 and < FrameW - 20 && s.Y is > 20 and < FrameH - 20).OrderBy(static s => s.Magnitude))
        {
            if (kept.All(other => MathF.Abs(other.X - star.X) > 12f || MathF.Abs(other.Y - star.Y) > 12f))
            {
                kept.Add(star);
            }
        }
        kept.Count.ShouldBeGreaterThan(6, "a field with stars to speak of");
        return (db, [.. kept]);
    }

    private static async Task<StarMarks> MarksAsync(ViewerE2E e2e, CancellationToken ct)
    {
        await e2e.PumpUntilAsync(() => e2e.Controller.Document?.Findings.Marks is not null && !e2e.State.IsFindingStarMarks, "the frame's stars to be found", ct);
        return e2e.Controller.Document.ShouldNotBeNull().Findings.Marks.ShouldNotBeNull();
    }

    private static (float X, float Y) ScreenOf(ViewerE2E e2e, float x, float y)
    {
        var placement = e2e.Viewer.Placement;
        return (placement.OffsetX + ((x + 0.5f) * placement.Scale), placement.OffsetY + ((y + 0.5f) * placement.Scale));
    }

    private static RGBAColor32 PixelAt(ViewerE2E e2e, float x, float y)
    {
        var pixels = e2e.Pixels();
        var i = (((int)y * e2e.Width) + (int)x) * 4;
        return new RGBAColor32(pixels[i], pixels[i + 1], pixels[i + 2], pixels[i + 3]);
    }

    /// <summary>Whether the last frame has the catalogue's ticks about a place: the middle of the one on its left.</summary>
    private static bool HasTicks(ViewerE2E e2e, float imageX, float imageY, float radius, float dpi)
    {
        var (x, y) = ScreenOf(e2e, imageX, imageY);
        return PixelAt(e2e, x - radius - (4f * dpi), y) == SkyMapColors.Current.CatalogueStar;
    }

    [Theory]
    [InlineData(1f)]
    [InlineData(1.5f)]
    public async Task ASolvedFrameShowsTheStarsItHasAndTheOnesTheCataloguePutsThere(float dpi)
    {
        var ct = TestContext.Current.CancellationToken;
        var (db, stars) = await CataloguedAsync(ct);
        // The brightest star is left out of the picture, and one is put in that no catalogue has.
        var (missing, present) = (stars[0], stars[1..]);
        var stranger = (X: 31f, Y: 33f);
        present.ShouldAllBe(s => MathF.Abs(s.X - stranger.X) > 12f || MathF.Abs(s.Y - stranger.Y) > 12f, "the stranger stands alone");

        await using var e2e = ViewerE2E.Start(dpi);
        e2e.Controller.CelestialObjectDB = new AsyncLazy<ICelestialObjectDB>(db);
        await e2e.OpenAsync(WriteFrame(e2e, "solved.fits", present.Select(static s => (s.X, s.Y)).Append(stranger), Solution), ct);
        await e2e.PumpUntilAsync(() => e2e.Controller.Document?.Findings.Stars is not null, "the frame's star detection", ct);
        e2e.Frame();
        e2e.Controller.Document.ShouldNotBeNull().Findings.Marks.ShouldBeNull("nothing is looked for with the overlay off");

        e2e.Key(InputKey.S);
        var marks = await MarksAsync(e2e, ct);

        marks.WhyNoCatalogue.ShouldBeNull();
        present.ShouldAllBe(s => marks.Found.Any(m => m.Catalogue == s));
        marks.CatalogueOnly.ShouldContain(missing);
        marks.Found.Single(m => MathF.Abs(m.X - stranger.X) < 1f && MathF.Abs(m.Y - stranger.Y) < 1f).Catalogue.ShouldBeNull();

        e2e.Viewer.Ellipses.Clear();
        e2e.Frame();
        var rings = e2e.Viewer.Ellipses.ToArray();
        bool Ringed(float x, float y) => ScreenOf(e2e, x, y) is var at && rings.Any(r => MathF.Abs(r.Cx - at.X) < 2f * dpi && MathF.Abs(r.Cy - at.Y) < 2f * dpi);

        var both = present[0];
        var bothAt = ScreenOf(e2e, both.X, both.Y);
        var radius = rings.First(r => MathF.Abs(r.Cx - bothAt.X) < 2f * dpi && MathF.Abs(r.Cy - bothAt.Y) < 2f * dpi).SemiMajor;
        (Ringed(both.X, both.Y), HasTicks(e2e, both.X, both.Y, radius, dpi)).ShouldBe((true, true), "found and catalogued has both marks");
        (Ringed(missing.X, missing.Y), HasTicks(e2e, missing.X, missing.Y, radius, dpi)).ShouldBe((false, true), "catalogued alone has the ticks");
        (Ringed(stranger.X, stranger.Y), HasTicks(e2e, stranger.X, stranger.Y, radius, dpi)).ShouldBe((true, false), "found alone has the ring");

        // A tap on each says what it is.
        Tap(e2e, missing.X, missing.Y);
        var catalogued = e2e.State.SelectedStar.ShouldNotBeNull("a catalogue mark can be clicked");
        StarInfoPanel.TitleOf(in catalogued).ShouldBe(StarInfoPanel.CatalogueTitle);
        Tap(e2e, both.X, both.Y);
        var found = e2e.State.SelectedStar.ShouldNotBeNull();
        StarInfoPanel.TitleOf(in found).ShouldBe(StarInfoPanel.Title);
        StarInfoPanel.Lines(in found, Solution, marks).ShouldContain(FormattableString.Invariant($"Tycho-2 star of magnitude {both.Magnitude:F2}"));

        // A tap on a visible tick, out beside the ring's place, is a tap on the mark too.
        var (tickX, tickY) = ScreenOf(e2e, missing.X, missing.Y);
        e2e.Click(tickX - radius - (4f * dpi), tickY);
        var viaTick = e2e.State.SelectedStar.ShouldNotBeNull("a tick can be clicked, not only the centre");
        StarInfoPanel.TitleOf(in viaTick).ShouldBe(StarInfoPanel.CatalogueTitle);
    }

    /// <summary>What is drawn is what is clickable: a star left out for want of room is not under the pointer, and bare sky clears the selection.</summary>
    [Fact]
    public async Task AStarLeftOutOfACrowdedViewCannotBeClicked()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var e2e = ViewerE2E.Start(1f, width: 900, height: 420);
        var stars = from row in Enumerable.Range(0, 24) from column in Enumerable.Range(0, 32) select (X: 14f + (column * 14f), Y: 14f + (row * 14f));
        await e2e.OpenAsync(WriteFrame(e2e, "crowd-click.fits", stars, wcs: null), ct);
        e2e.Key(InputKey.S);
        var marks = await MarksAsync(e2e, ct);
        e2e.Frame();

        var drawn = e2e.Viewer.StarMarksDrawn;
        drawn.LeftSomeOut.ShouldBeTrue("premise: some stars have no mark");
        // The ones past what was drawn, in the order the overlay draws (the whole frame is in view). A click on one lands where a drawn
        // neighbour's mark would also reach unless it is far from them all, so take the undrawn star farthest from every drawn one.
        var shown = marks.Found.Take(drawn.FoundShown).ToArray();
        // A press on the legend, the star's panel (both floated left) or the toolbar is theirs, never the picture's, so keep to the right and below the bar.
        var undrawn = marks.Found.Skip(drawn.FoundShown)
            .Where(s => ScreenOf(e2e, s.X, s.Y) is var at && at.X >= 450f && at.Y >= 60f)
            .OrderByDescending(s => shown.Min(d => ((d.X - s.X) * (d.X - s.X)) + ((d.Y - s.Y) * (d.Y - s.Y))))
            .First();

        Tap(e2e, marks.Found[0].X, marks.Found[0].Y);
        e2e.State.SelectedStar.ShouldNotBeNull("premise: a star that is drawn can be clicked");

        Tap(e2e, undrawn.X, undrawn.Y);
        e2e.State.SelectedStar.ShouldBeNull("a star with no mark is not selected, and the click on bare sky clears the selection");
    }

    private static void Tap(ViewerE2E e2e, float imageX, float imageY)
    {
        var (x, y) = ScreenOf(e2e, imageX, imageY);
        e2e.Click(x, y);
    }

    [Fact]
    public async Task WithNoPlateSolutionOnlyTheFoundStarsAreShownUntilOneLands()
    {
        var ct = TestContext.Current.CancellationToken;
        var (db, stars) = await CataloguedAsync(ct);
        await using var e2e = ViewerE2E.Start(1f);
        e2e.Controller.CelestialObjectDB = new AsyncLazy<ICelestialObjectDB>(db);
        await e2e.OpenAsync(WriteFrame(e2e, "unsolved.fits", stars.Select(static s => (s.X, s.Y)), wcs: null), ct);

        e2e.Key(InputKey.S);
        var unsolved = await MarksAsync(e2e, ct);

        unsolved.Found.Length.ShouldBeGreaterThanOrEqualTo(stars.Length);
        unsolved.Catalogued.ShouldBe(0);
        unsolved.WhyNoCatalogue.ShouldBe("No catalogue stars: this frame has no plate solution");
        e2e.Frame();
        e2e.Host.WantsFrame().ShouldBeFalse("the stars are on show, so the window owes no frame");

        var solver = Substitute.For<IPlateSolverFactory>();
        solver.SolveFileAsync(Arg.Any<string>(), Arg.Any<ImageDim?>(), Arg.Any<float>(), Arg.Any<WCS?>(), Arg.Any<double?>(), Arg.Any<CancellationToken>())
            .ReturnsForAnyArgs(Task.FromResult(new PlateSolveResult(Solution, TimeSpan.Zero)));
        (await e2e.Controller.Document.ShouldNotBeNull().PlateSolveAsync(solver, ct)).ShouldBeTrue();
        await e2e.PumpUntilAsync(() => e2e.Controller.Document?.Findings.Marks is { WhyNoCatalogue: null }, "the catalogue to be looked up", ct);

        var solved = e2e.Controller.Document.ShouldNotBeNull().Findings.Marks.ShouldNotBeNull();
        solved.Found.Select(static m => (m.X, m.Y)).ShouldBe(unsolved.Found.Select(static m => (m.X, m.Y)), "the stars found before are kept");
        stars.ShouldAllBe(s => solved.Found.Any(m => m.Catalogue == s));
    }

    /// <summary>A new plate solution whose catalogue cannot be read leaves no star claiming a catalogue entry of the old one.</summary>
    [Fact(Timeout = 120_000)]
    public async Task ANewSolutionWithNoCatalogueReadDropsTheOldMatches()
    {
        var ct = TestContext.Current.CancellationToken;
        var (db, stars) = await CataloguedAsync(ct);
        await using var e2e = ViewerE2E.Start(1f);
        e2e.Controller.CelestialObjectDB = new AsyncLazy<ICelestialObjectDB>(db);
        await e2e.OpenAsync(WriteFrame(e2e, "resolved.fits", stars.Select(static s => (s.X, s.Y)), Solution), ct);
        e2e.Key(InputKey.S);
        var first = await MarksAsync(e2e, ct);
        first.Matched.ShouldBeGreaterThan(0, "premise: the first solution's catalogue matched stars");

        // The host has no catalogue to read for the next solution.
        e2e.Controller.CelestialObjectDB = null;
        var other = new WCS(3.79, 24.3) { CRPix1 = FrameW / 2.0, CRPix2 = FrameH / 2.0, CD1_1 = -5.0 / 3600.0, CD1_2 = 0.0, CD2_1 = 0.0, CD2_2 = -5.0 / 3600.0 };
        var solver = Substitute.For<IPlateSolverFactory>();
        solver.SolveFileAsync(Arg.Any<string>(), Arg.Any<ImageDim?>(), Arg.Any<float>(), Arg.Any<WCS?>(), Arg.Any<double?>(), Arg.Any<CancellationToken>())
            .ReturnsForAnyArgs(Task.FromResult(new PlateSolveResult(other, TimeSpan.Zero)));
        (await e2e.Controller.Document.ShouldNotBeNull().PlateSolveAsync(solver, ct)).ShouldBeTrue();
        await e2e.PumpUntilAsync(() => e2e.Controller.Document?.Findings.Marks is { WhyNoCatalogue: not null } && !e2e.State.IsFindingStarMarks, "the new solution's look", ct);

        var second = e2e.Controller.Document.ShouldNotBeNull().Findings.Marks.ShouldNotBeNull();
        second.Found.ShouldAllBe(static star => star.Catalogue == null, "no star keeps a catalogue entry of the earlier solution");
        (second.Matched, second.Catalogued).ShouldBe((0, 0));
        second.WhyNoCatalogue.ShouldNotBeNull().ShouldNotContain("ASTAP", Case.Insensitive, "the overlay never asks ASTAP, so its wording does not name it");
    }

    /// <summary>A catalogue read that fails says it failed, keeps the stars found, and is asked again when another solution lands.</summary>
    [Fact(Timeout = 120_000)]
    public async Task AFailedCatalogueReadSaysSoAndTheNextSolutionAsksAgain()
    {
        var ct = TestContext.Current.CancellationToken;
        var (db, stars) = await CataloguedAsync(ct);
        await using var e2e = ViewerE2E.Start(1f);
        // A SOLVED frame, and a catalogue whose read throws.
        e2e.Controller.CelestialObjectDB = new AsyncLazy<ICelestialObjectDB>(static _ => Task.FromException<ICelestialObjectDB>(new InvalidOperationException("the catalogue cannot be read")));
        await e2e.OpenAsync(WriteFrame(e2e, "failed.fits", stars.Select(static s => (s.X, s.Y)), Solution), ct);
        e2e.Key(InputKey.S);
        await e2e.PumpUntilAsync(() => e2e.Controller.Document?.Findings.Marks is { WhyNoCatalogue: { } why } && why.Contains("failed") && !e2e.State.IsFindingStarMarks, "the failed catalogue read to be noted", ct);

        var document = e2e.Controller.Document.ShouldNotBeNull();
        var failed = document.Findings.Marks.ShouldNotBeNull();
        failed.Found.Length.ShouldBeGreaterThanOrEqualTo(stars.Length, "the stars found stay on show");
        failed.Catalogued.ShouldBe(0);
        StarMarkLegend.Words(failed, measured: 1, looking: false, default).Catalogue.ShouldBe(failed.WhyNoCatalogue, "not 'yet', for ever");
        e2e.State.StatusMessage.ShouldNotBeNull().ShouldContain("Reading the star catalogue failed");
        failed.Wcs.ShouldBe(document.Findings.Wcs, "the failure is of the solution that was asked");

        // The same solution is not asked again, though the catalogue now reads.
        e2e.Controller.CelestialObjectDB = new AsyncLazy<ICelestialObjectDB>(db);
        for (var i = 0; i < 5; i++)
        {
            e2e.Frame();
            e2e.State.IsFindingStarMarks.ShouldBeFalse("a solution already asked is not asked again");
        }
        document.Findings.Marks.ShouldBeSameAs(failed);

        // A solution that lands later is looked up again.
        var later = new WCS(3.79, 24.12) { CRPix1 = FrameW / 2.0, CRPix2 = FrameH / 2.0, CD1_1 = -5.0 / 3600.0, CD1_2 = 0.0, CD2_1 = 0.0, CD2_2 = -5.0 / 3600.0 };
        var solver = Substitute.For<IPlateSolverFactory>();
        solver.SolveFileAsync(Arg.Any<string>(), Arg.Any<ImageDim?>(), Arg.Any<float>(), Arg.Any<WCS?>(), Arg.Any<double?>(), Arg.Any<CancellationToken>())
            .ReturnsForAnyArgs(Task.FromResult(new PlateSolveResult(later, TimeSpan.Zero)));
        (await document.PlateSolveAsync(solver, ct)).ShouldBeTrue();
        await e2e.PumpUntilAsync(() => document.Findings.Marks is { WhyNoCatalogue: null } && !e2e.State.IsFindingStarMarks, "the catalogue to be looked up", ct);
    }

    /// <summary>A solution that lands while the catalogue read is pending was never asked: the failure is of the one that was.</summary>
    [Fact(Timeout = 120_000)]
    public async Task AFailureIsNotedForTheSolutionThatWasAskedNotTheOneThatLandedSince()
    {
        var ct = TestContext.Current.CancellationToken;
        var (db, stars) = await CataloguedAsync(ct);
        await using var e2e = ViewerE2E.Start(1f);
        // The star detection awaits the catalogue of a solved frame, so the frame is measured with none; the overlay's read comes after.
        await e2e.OpenAsync(WriteFrame(e2e, "asked.fits", stars.Select(static s => (s.X, s.Y)), Solution), ct);
        await e2e.PumpUntilAsync(() => e2e.Controller.Document?.Findings.Stars is not null, "the frame's stars to be measured", ct, untilTimeout: true);
        // A catalogue read that stays pending until the test lets it fail.
        var gate = new TaskCompletionSource<ICelestialObjectDB>(TaskCreationOptions.RunContinuationsAsynchronously);
        var asking = false;
        e2e.Controller.CelestialObjectDB = new AsyncLazy<ICelestialObjectDB>(_ =>
        {
            Volatile.Write(ref asking, true);
            return gate.Task;
        });
        e2e.Key(InputKey.S);
        // The run has decided which solution it asks when it reaches the catalogue.
        await e2e.PumpUntilAsync(() => Volatile.Read(ref asking) && e2e.Controller.Document?.Findings.Marks is not null, "the run to wait on the catalogue", ct, untilTimeout: true);
        var document = e2e.Controller.Document.ShouldNotBeNull();
        e2e.State.IsFindingStarMarks.ShouldBeTrue("the run is still waiting on the catalogue");
        // The solution as the frame carries it (read back from the file's header, so not bit-equal to the one written).
        var asked = document.Findings.Wcs.ShouldNotBeNull();

        // A different solution lands while the run is pending.
        var other = new WCS(3.79, 24.3) { CRPix1 = FrameW / 2.0, CRPix2 = FrameH / 2.0, CD1_1 = -5.0 / 3600.0, CD1_2 = 0.0, CD2_1 = 0.0, CD2_2 = -5.0 / 3600.0 };
        var solver = Substitute.For<IPlateSolverFactory>();
        solver.SolveFileAsync(Arg.Any<string>(), Arg.Any<ImageDim?>(), Arg.Any<float>(), Arg.Any<WCS?>(), Arg.Any<double?>(), Arg.Any<CancellationToken>())
            .ReturnsForAnyArgs(Task.FromResult(new PlateSolveResult(other, TimeSpan.Zero)));
        (await document.PlateSolveAsync(solver, ct)).ShouldBeTrue();

        // The look for the later solution starts as soon as the failure is noted: it waits on a second gate, so the failure stays
        // on view and is not overwritten by that look's own outcome.
        var later = new TaskCompletionSource<ICelestialObjectDB>(TaskCreationOptions.RunContinuationsAsynchronously);
        e2e.Controller.CelestialObjectDB = new AsyncLazy<ICelestialObjectDB>(_ => later.Task);
        gate.SetException(new InvalidOperationException("the catalogue cannot be read"));
        await e2e.PumpUntilAsync(() => document.Findings.Marks is { WhyNoCatalogue: { } why } && why.Contains("failed"), "the failed read to be noted", ct, untilTimeout: true);

        var failed = document.Findings.Marks.ShouldNotBeNull();
        failed.Wcs.ShouldBe(asked, "stamped with the solution the failed run asked for");
        failed.Wcs.ShouldNotBe(document.Findings.Wcs, "so the solution that landed since is still looked up");

        later.SetResult(db);
        await e2e.PumpUntilAsync(() => document.Findings.Marks is { WhyNoCatalogue: null } && !e2e.State.IsFindingStarMarks, "the later solution to be looked up", ct, untilTimeout: true);
        document.Findings.Marks.ShouldNotBeNull().Wcs.ShouldBe(document.Findings.Wcs, "the later solution is the one looked up");
    }

    /// <summary>Where there is no room for every mark, the brightest are drawn and the legend says so; zoomed in, all are.</summary>
    [Fact]
    public async Task ACrowdedViewDrawsTheBrightestAndSaysSo()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var e2e = ViewerE2E.Start(1f, width: 900, height: 420);
        var stars = from row in Enumerable.Range(0, 24) from column in Enumerable.Range(0, 32) select (X: 14f + (column * 14f), Y: 14f + (row * 14f));
        await e2e.OpenAsync(WriteFrame(e2e, "crowd.fits", stars, wcs: null), ct);

        e2e.Key(InputKey.S);
        var marks = await MarksAsync(e2e, ct);
        e2e.Frame();

        var all = e2e.Viewer.StarMarksDrawn;
        all.FoundInView.ShouldBe(marks.Found.Length, "the whole frame is in view");
        all.FoundShown.ShouldBeLessThan(all.FoundInView);
        all.LeftSomeOut.ShouldBeTrue();
        StarMarkLegend.Words(marks, measured: 5, looking: false, all).Note.ShouldBe(FormattableString.Invariant($"Showing the brightest {all.FoundShown:N0} in view. Zoom in for more."));

        e2e.State.ZoomToFit = false;
        e2e.State.Zoom = 4f;
        e2e.Frame();
        e2e.Viewer.StarMarksDrawn.LeftSomeOut.ShouldBeFalse("zoomed in there is room for all in view");
    }

    /// <summary>The legend stays inside the picture's pane at any width, its words inside its box: it wraps, and nothing is cut or hangs out.</summary>
    [Theory]
    [InlineData(1600u, 1f)]
    [InlineData(900u, 1f)]
    [InlineData(1300u, 1.5f)]
    public async Task TheLegendFitsThePictureAtAnyWidth(uint width, float dpi)
    {
        var ct = TestContext.Current.CancellationToken;
        var (db, stars) = await CataloguedAsync(ct);
        await using var e2e = ViewerE2E.Start(dpi, width, height: 700);
        e2e.Controller.CelestialObjectDB = new AsyncLazy<ICelestialObjectDB>(db);
        await e2e.OpenAsync(WriteFrame(e2e, "legend.fits", stars.Select(static s => (s.X, s.Y)), Solution), ct);
        e2e.Key(InputKey.S);
        await MarksAsync(e2e, ct);
        // The picture small and in the middle, so no star's mark is beside the legend.
        e2e.State.ZoomToFit = false;
        e2e.State.Zoom = 0.1f;
        e2e.Frame();

        var legend = e2e.Region(static hit => hit is HitResult.ButtonHit { Action: "StarLegendBackground" }, "the star legend");
        var pane = e2e.Viewer.ImageArea;
        (legend.X >= pane.X && legend.X + legend.Width <= pane.X + pane.Width && legend.Y + legend.Height <= pane.Y + pane.Height)
            .ShouldBeTrue($"the legend {legend} lies in the pane {pane}");

        // Right of and below the box, where words would hang out, every pixel is the pane's own.
        var ground = PixelAt(e2e, pane.X + 2f, pane.Y + 2f);
        for (var y = legend.Y; y < legend.Y + legend.Height; y += 1f)
        {
            PixelAt(e2e, legend.X + legend.Width + 2f, y).ShouldBe(ground, $"nothing hangs out of the legend's right edge at {y}");
        }
        for (var x = legend.X; x < legend.X + legend.Width; x += 1f)
        {
            PixelAt(e2e, x, legend.Y + legend.Height + 2f).ShouldBe(ground, $"nothing hangs out of the legend's lower edge at {x}");
        }
    }

    /// <summary>
    /// A look that ends while a frame is being drawn has its redraw cleared with that frame's; the window asks for one more all the same.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task ALookThatEndsDuringAFrameIsStillShown()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var e2e = ViewerE2E.Start(1f);
        await e2e.OpenAsync(WriteFrame(e2e, "race.fits", [(100f, 100f), (200f, 150f)], wcs: null), ct);
        await e2e.PumpUntilAsync(() => e2e.Controller.Document?.Findings.Stars is not null, "the frame's star detection", ct);

        e2e.State.ShowStarOverlay = true;
        e2e.Controller.TickStarMarks(ct);
        // The search runs between this frame's start and its end, seen by polling since it runs on the pool.
        while (!e2e.Controller.StarMarksWantFrame)
        {
            await Task.Delay(5, ct);
        }
        e2e.Host.AfterFrame();

        e2e.State.NeedsRedraw.ShouldBeFalse("premise: the frame's end cleared the run's own redraw");
        e2e.Host.WantsFrame().ShouldBeTrue("the stars were found and nothing shows them yet");
        e2e.Frame();
        e2e.Host.WantsFrame().ShouldBeFalse("now they are on show");
    }

    [Fact]
    public void TheLegendSaysWhatIsKnownAndWhatIsNot()
    {
        var found = StarMarks.OfFrame([new StarMark(1f, 1f, 9f, null), new StarMark(5f, 5f, 7f, null)], null, "No catalogue stars: this frame has no plate solution");

        StarMarkLegend.Words(marks: null, measured: 1234, looking: true, default).ShouldBe(("Measured in this frame: 1,234", null, "Looking for the fainter ones..."));
        StarMarkLegend.Words(marks: null, measured: 1234, looking: false, default).ShouldBe(("Measured in this frame: 1,234", null, null));
        StarMarkLegend.Words(found, measured: 1, looking: true, default).ShouldBe(("Found in this frame: 2", "Looking up the catalogue...", null));
        StarMarkLegend.Words(found, measured: 1, looking: false, default).ShouldBe(("Found in this frame: 2", "No catalogue stars: this frame has no plate solution", null));
        StarMarkLegend.Words(found.WithCatalogue([new FrameStar(1f, 1f, 8f), new FrameStar(40f, 40f, 9f)], Solution, 3f), measured: 1, looking: false, default)
            .ShouldBe(("Found in this frame: 2", "In the Tycho-2 catalogue: 2, 1 of them found", null));
        StarMarkLegend.Words(found.WithCatalogue([], Solution, 3f), measured: 1, looking: false, default)
            .ShouldBe(("Found in this frame: 2", "No Tycho-2 catalogue stars on this frame", null), "none, not 'all of them found'");
    }

    [Fact]
    public void AStarNothingMeasuredSaysSoInsteadOfShowingNumbersItHasNot()
    {
        var star = new ImagedStar(HFD: float.NaN, StarFWHM: float.NaN, SNR: 12.4f, Flux: float.NaN, XCentroid: 10f, YCentroid: 20f, Ellipticity: float.NaN);

        StarInfoPanel.Lines(in star, wcs: null).ShouldBe(["Centroid  x 10.00   y 20.00", "12 times the noise. Not measured: no size or flux"]);
    }
}

/// <summary>
/// The star overlay's colours in every palette (#2206). Apart from <see cref="StarMarkOverlayTests"/> because it switches the
/// process-wide theme, which only <see cref="ThemeCollection"/> may do (#2169).
/// </summary>
[Collection(ThemeCollection.Name)]
public class StarMarkPaletteTests
{
    /// <summary>The two marks against a picture's dark sky and the legend's, in every palette: 3 to 1, as a mark must have.</summary>
    [Fact]
    public void TheMarksStandOutFromTheSkyAndNightsHaveNoBlue()
    {
        var before = GuiTheme.State;
        try
        {
            foreach (var palette in Enum.GetValues<UiThemeState>())
            {
                GuiTheme.Apply(palette, desktopIsDark: true);
                foreach (var color in new[] { SkyMapColors.Current.FoundStar, SkyMapColors.Current.CatalogueStar })
                {
                    Contrast(color, new RGBAColor32(0x10, 0x10, 0x10, 0xFF)).ShouldBeGreaterThan(3.0, $"{palette}");
                    if (palette is UiThemeState.Night)
                    {
                        color.Blue.ShouldBe((byte)0);
                    }
                }
            }
        }
        finally
        {
            GuiTheme.Apply(before, GuiTheme.DesktopIsDark);
        }
    }

    private static double Contrast(RGBAColor32 a, RGBAColor32 b)
    {
        var (la, lb) = (Luminance(a), Luminance(b));
        return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);

        static double Luminance(RGBAColor32 c) => (0.2126 * Linear(c.Red)) + (0.7152 * Linear(c.Green)) + (0.0722 * Linear(c.Blue));
        static double Linear(byte v) => v / 255.0 is var s && s <= 0.04045 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
    }
}
