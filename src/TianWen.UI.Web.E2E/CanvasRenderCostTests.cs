using System.Text.Json;
using Microsoft.Playwright;
using Xunit;

namespace TianWen.UI.Web.E2E;

/// <summary>
/// Browser E2E for the COST of a continuous gesture, as opposed to <see cref="CanvasGestureTests"/>
/// which asserts its effect. Both fixes these pin were found by reading a Chrome trace of a real touch
/// session by hand; the point of these tests is that the next regression does not need that.
///
/// <para>Two independent properties, asserted separately because each one hides the other:</para>
/// <list type="number">
/// <item><b>Repaints coalesce onto the frame clock.</b> The web host has no render loop, so every input
/// event used to paint a full frame synchronously. In the traced session 1096 of 1535 move-driven
/// repaints (71%) were superseded inside their own 16.67 ms window, 275 windows carrying four each.</item>
/// <item><b>The object-overlay candidate cache survives a zoom.</b> Its key quantizes the centre into
/// FOV/8 cells, but the step was taken from the RAW field of view, so a zoom rescaled the grid
/// continuously and the rounded centre moved on every event even with the centre perfectly still - the
/// cache missed per tick and re-walked the catalog. Measured over a 60->30 degree pinch: 69 gathers
/// against 8. That is why a pinch was the app's most expensive gesture (touchmove p95 91 ms, max
/// 246 ms) while a pan of 1.4h of RA cost 3 gathers.</item>
/// </list>
///
/// <para>Read through the <c>?e2e=1</c> render-stats hook (<c>window.__tianwenTest.getRenderStats()</c>).
/// A cache miss and a superseded repaint both produce the byte-identical picture, just later, so there is
/// nothing in the output - pixels included - that could distinguish either from correct behaviour. Only a
/// count can, which is the same reason <c>SkyMapState.PlanetCacheRebuilds</c> exists.</para>
/// </summary>
[Collection(TianWenWebCollection.Name)]
public sealed class CanvasRenderCostTests(TianWenWebFixture fixture, ITestOutputHelper output)
{
    private const float BootTimeout = 120_000;

    /// <summary>
    /// Prints what a test actually measured, not just whether it stayed inside its bound. Every
    /// assertion here is a generous ceiling -- a gather count "under 12" is equally true at 2 and at 11,
    /// and only one of those is the fix still working. Without the number a run says the suite is green
    /// and says nothing about whether the win eroded, which is the thing a perf test exists to notice.
    /// Surfaced with <c>--logger "console;verbosity=detailed"</c>.
    /// </summary>
    private void Report(string measurement) => output.WriteLine($"[perf] {measurement}");

    private readonly record struct RenderStats(
        int Frames, int Coalesced, int Gathers, bool Overlay, bool Horizon, int Uploads,
        double LabelMs, double RenderMs, double GatherMs, double ProjectMs, double MarkerMs,
        int Pins, int Candidates, int HoverFrames);

    private static async Task<RenderStats> GetStatsAsync(IPage page)
    {
        var json = await page.EvaluateAsync<string>("async () => await window.__tianwenTest.getRenderStats()");
        using var doc = JsonDocument.Parse(json);
        var r = doc.RootElement;
        return new RenderStats(
            r.GetProperty("frames").GetInt32(),
            r.GetProperty("coalesced").GetInt32(),
            r.GetProperty("gathers").GetInt32(),
            r.GetProperty("overlay").GetBoolean(),
            r.GetProperty("horizon").GetBoolean(),
            r.GetProperty("uploads").GetInt32(),
            // Only ever advances on a frame that actually DREW labels, which is what makes it the
            // observable for "did the labels come back" -- the pixels cannot say, since a frame with
            // labels and a frame without are both correct renders of their own moment.
            r.GetProperty("labelMs").GetDouble(),
            // Cumulative totals: a DELTA over a known gesture divided by the frames it painted is the
            // per-frame cost. These are the only numbers here about how much a frame costs rather than
            // how often one happens, which is the axis every other assertion in this file is on -- and
            // the two are independent, so a gesture can be perfectly coalesced and still miss vsync.
            r.GetProperty("renderMs").GetDouble(),
            r.GetProperty("gatherMs").GetDouble(),
            r.GetProperty("projectMs").GetDouble(),
            r.GetProperty("markerMs").GetDouble(),
            // Pinned planner targets, and what the last gather produced. The overlay pass takes a
            // DIFFERENT branch once anything is pinned (a pin is a landmark and stays visible with [O]
            // off), so an empty planner measures an early-out -- read `overlay` here as the analogous
            // guard on the other branch.
            r.GetProperty("pins").GetInt32(),
            r.GetProperty("cands").GetInt32(),
            // Frames the atlas hover asked for, one per changed answer: what a hover's paints are held to.
            r.GetProperty("hoverFrames").GetInt32());
    }

    /// <summary>
    /// Turns the [O] catalog overlay ON, which is what makes the gather run at all -- it is off by
    /// default (the sky map is already dense), and with it off <c>RenderObjectOverlayPrimitive</c>
    /// early-outs before gathering. Presses until the state hook confirms it rather than pressing once,
    /// so the test cannot silently measure nothing.
    /// </summary>
    private static Task EnsureObjectOverlayOnAsync(IPage page, ILocator canvas) => SetObjectOverlayAsync(page, canvas, on: true);

    /// <summary>
    /// Drives the [O] toggle to a known state. Restoring it afterwards matters because the warm page is
    /// SHARED for the whole suite and the fixture's contract is that each warm test arranges its own
    /// start state - leaving the overlay on would hand every later test a different (and heavier) app
    /// than the one it expects.
    /// </summary>
    private static Task SetObjectOverlayAsync(IPage page, ILocator canvas, bool on)
        => SetLayerAsync(page, canvas, "o", static stats => stats.Overlay, on);

    private static async Task SetLayerAsync(IPage page, ILocator canvas, string key, Func<RenderStats, bool> isOn, bool on)
    {
        for (var attempt = 0; attempt < 4; attempt++)
        {
            if (isOn(await GetStatsAsync(page)) == on) return;
            await canvas.PressAsync(key);
            await page.EvaluateAsync("() => new Promise(r => requestAnimationFrame(() => r()))");
        }
        Assert.Fail($"could not drive the layer of [{key}] to {on}; the assertions would measure nothing");
    }

    /// <summary>
    /// Waits on the app rather than the clock: until the page has painted nothing for
    /// <paramref name="quietFrames"/> animation frames in a row. A delayed repaint (a hover settling,
    /// 120 ms) lands inside that window or it was never coming. Bounded, and a page that is still painting
    /// at the bound fails the test, since that is itself the regression these tests exist for.
    /// </summary>
    private static async Task<RenderStats> WaitForPaintingToStopAsync(IPage page, int quietFrames = 20, int maxFrames = 600)
    {
        var last = await GetStatsAsync(page);
        var quiet = 0;
        for (var frame = 0; frame < maxFrames; frame++)
        {
            await page.EvaluateAsync("() => new Promise(r => requestAnimationFrame(() => r()))");
            var now = await GetStatsAsync(page);
            quiet = now.Frames == last.Frames ? quiet + 1 : 0;
            last = now;
            if (quiet >= quietFrames)
            {
                return now;
            }
        }

        Assert.Fail($"the page was still painting after {maxFrames} animation frames with nothing happening");
        return last;
    }

    private async Task<IPage> WarmSkyAtlasAsync()
    {
        var page = await fixture.WarmPageAsync();
        await AtlasPage.TurnToAsync(page, BootTimeout);
        // Let any in-flight repaint land so the before-stats are a settled baseline.
        await page.EvaluateAsync("() => new Promise(r => requestAnimationFrame(() => r()))");
        return page;
    }

    /// <summary>
    /// A finger reaches the app TWICE: once as the touch events webgl-canvas.js bridges, and once as the
    /// pointer stream, which fires for touch as well. <c>WebGlCanvas.HandlePointerMoveAsync</c> discards
    /// the second, but only AFTER Blazor has serialized a full <c>PointerEventArgs</c> and crossed into
    /// .NET, which is the entire cost of an event that was never going to be used: 812 dispatches and
    /// 0.657 s in the traced session, every one thrown away.
    ///
    /// <para>The canvas now stops a touch-sourced pointermove at the target. This asserts the mechanism
    /// at the exact boundary that matters: Blazor DELEGATES, registering one listener per event type on
    /// <c>document</c>, and uses the capture phase only for its non-bubbling set (focus / blur /
    /// mouseenter / pointerenter), which pointermove is not in. So a document-level bubble listener sees
    /// precisely what Blazor's dispatcher would see.</para>
    ///
    /// <para>Mouse and pen must still get through: they have no bridge, so the pointer stream IS their
    /// input, and blanket-stopping it would delete mouse dragging entirely.</para>
    /// </summary>
    [Fact]
    public async Task ATouchPointerMoveIsStoppedBeforeBlazorButMouseAndPenGetThrough()
    {
        var page = await WarmSkyAtlasAsync();
        var canvas = page.Locator("#planner");

        var reached = await canvas.EvaluateAsync<string>("""
            (el) => {
              const seen = [];
              const spy = (e) => seen.push(e.pointerType);
              // Same target and phase as Blazor's own delegated listener.
              document.addEventListener('pointermove', spy);
              try {
                for (const t of ['touch', 'mouse', 'pen']) {
                  el.dispatchEvent(new PointerEvent('pointermove', {
                    pointerType: t, bubbles: true, cancelable: true, clientX: 10, clientY: 10,
                  }));
                }
              } finally {
                document.removeEventListener('pointermove', spy);
              }
              return seen.join(',');
            }
            """);

        Assert.Equal("mouse,pen", reached);
    }

    /// <summary>
    /// A dense gesture must not paint per event. The burst puts every wheel event in one JS task, so the
    /// browser has no chance to paint between them: a coalescing app paints once for the whole run, and
    /// one that does not paints 40 frames of which 39 are never seen.
    /// </summary>
    [Fact]
    public async Task ADenseTrackpadPinchPaintsOncePerFrameNotOncePerEvent()
    {
        var page = await WarmSkyAtlasAsync();
        var canvas = page.Locator("#planner");
        const int events = 40;

        var before = await GetStatsAsync(page);
        await CanvasGestures.TrackpadPinchAsync(page, canvas, events, deltaPerEvent: -1.0, burst: true);
        // Give the scheduled repaint its frame, then one more so a second would have landed too.
        await page.EvaluateAsync("() => new Promise(r => requestAnimationFrame(() => requestAnimationFrame(() => r())))");
        var after = await GetStatsAsync(page);

        var painted = after.Frames - before.Frames;
        var coalesced = after.Coalesced - before.Coalesced;

        Report($"burst pinch: {events} events -> {painted} painted, {coalesced} coalesced away "
            + $"({(events == 0 ? 0 : 100.0 * coalesced / events):F0}% of events)");

        Assert.True(coalesced > 0,
            $"a {events}-event burst in one task must coalesce; coalesced={coalesced}, painted={painted}");
        Assert.True(painted < events,
            $"painted {painted} frames for {events} events - repaints are not coalescing onto the frame clock");
    }

    /// <summary>
    /// The configuration a real user is in, and the one every earlier measurement here missed: targets
    /// pinned, catalog overlay OFF.
    ///
    /// <para>The overlay pass runs on every frame regardless of [O], because a pinned target is a
    /// landmark that has to stay visible with its layer off. It used to run the FULL grid walk to do
    /// that -- and worse than full, since the walk's cheap magnitude/type gate was disabled outright
    /// whenever a pin existed -- and the caller then discarded everything but the pins. Measured on the
    /// real catalog at a 30 degree field: <b>1,260 candidates gathered, labelled and sorted to draw two
    /// markers</b>; at a wide zoom, the whole sphere.</para>
    ///
    /// <para>The count is the only observable. Both versions draw the same two markers, so the pixels,
    /// the frame count and the gather COUNT are all identical -- what differs is what one gather did.
    /// Hence <c>cands</c>, asserted with <c>pins</c> beside it so the test cannot pass by measuring an
    /// unpinned app, which is precisely how this escaped a whole investigation.</para>
    /// </summary>
    [Fact]
    public async Task PinnedTargetsWithTheOverlayOffGatherOnlyThePins()
    {
        var page = await WarmSkyAtlasAsync();
        var canvas = page.Locator("#planner");
        await SetObjectOverlayAsync(page, canvas, on: false);

        RenderStats before, after;
        var pinned = 0;
        try
        {
            before = await GetStatsAsync(page);
            // Two real DSOs, pinned through the same PlannerActions path the sky map's pin button uses.
            foreach (var name in new[] { "M8", "NGC6611" })
            {
                var result = await page.EvaluateAsync<string>(
                    "async (n) => await window.__tianwenTest.pinObject(n)", name);
                Assert.True(int.TryParse(result, out pinned),
                    $"could not pin {name}: the hook answered {result} (a count means it pinned)");
            }

            // A pan, so the cache key moves and a gather genuinely runs in the pinned configuration
            // rather than the assertion reading a set left over from before the pins existed.
            var box = await canvas.BoundingBoxAsync() ?? throw new InvalidOperationException("no canvas box");
            var y = box.Y + (box.Height / 2);
            await page.Mouse.MoveAsync(box.X + (box.Width * 0.6f), y);
            await page.Mouse.DownAsync();
            for (var i = 1; i <= 20; i++)
            {
                await page.Mouse.MoveAsync(box.X + (box.Width * 0.6f) - (i * 6), y);
                await page.EvaluateAsync("() => new Promise(r => requestAnimationFrame(() => r()))");
            }
            await page.Mouse.UpAsync();
            await page.EvaluateAsync("() => new Promise(r => requestAnimationFrame(() => r()))");
            after = await GetStatsAsync(page);
        }
        finally
        {
            // Hand the shared warm page back unpinned, however this ends: every later test's baseline
            // assumes an empty planner.
            foreach (var name in new[] { "M8", "NGC6611" })
            {
                await page.EvaluateAsync("async (n) => await window.__tianwenTest.pinObject(n)", name);
            }
        }

        var painted = after.Frames - before.Frames;
        var gathers = after.Gathers - before.Gathers;
        Report($"pinned={after.Pins} overlay={after.Overlay} -> {after.Candidates} candidates gathered");
        if (painted > 0)
        {
            // The cost side of the same fact. A gather that returns 2 costs nothing; one that returns
            // thousands is a walk of the catalog, and this pan pays for however many it triggers.
            Report($"  pan: {painted} painted, {gathers} gathers, per painted frame "
                + $"render {(after.RenderMs - before.RenderMs) / painted:F2} ms "
                + $"(gather {(after.GatherMs - before.GatherMs) / painted:F2}, "
                + $"labels {(after.LabelMs - before.LabelMs) / painted:F2}) of a 16.67 ms frame");
        }

        Assert.Equal(2, pinned);
        Assert.Equal(2, after.Pins);
        Assert.False(after.Overlay, "the [O] overlay is on, so the walk is legitimately gathering the catalog");
        Assert.Equal(after.Pins, after.Candidates);
    }

    /// <summary>
    /// The overlay cache across a zoom, measured where a burst cannot help: one event per animation
    /// frame, so every event genuinely paints. The gathers must then be bounded by the FOV buckets the
    /// zoom crossed, NOT by the number of frames painted.
    ///
    /// <para>The delta is small on purpose (~1.4x total zoom, ~4 buckets of 10%), which is what makes the
    /// assertion discriminating: before the fix this cost a gather on every one of the 30 events.</para>
    /// </summary>
    [Fact]
    public async Task APacedZoomDoesNotReGatherTheOverlayOnEveryFrame()
    {
        var page = await WarmSkyAtlasAsync();
        var canvas = page.Locator("#planner");
        const int events = 30;
        await EnsureObjectOverlayOnAsync(page, canvas);

        RenderStats before, after;
        try
        {
            before = await GetStatsAsync(page);
            await CanvasGestures.TrackpadPinchAsync(page, canvas, events, deltaPerEvent: -1.5, burst: false);
            await page.EvaluateAsync("() => new Promise(r => requestAnimationFrame(() => r()))");
            after = await GetStatsAsync(page);
        }
        finally
        {
            // Hand the shared warm page back with the overlay off, however this test ends.
            await SetObjectOverlayAsync(page, canvas, on: false);
        }

        var painted = after.Frames - before.Frames;
        var gathers = after.Gathers - before.Gathers;

        Report($"paced zoom: {events} events -> {painted} painted, {gathers} overlay gathers "
            + $"(per-event would be {painted})");
        // The per-frame BUDGET, which no assertion in this file covers: everything else here asserts
        // that work does not repeat, and a frame that never repeats can still miss vsync on its own.
        // 16.67 ms is the whole frame, so these four are the share of it the overlay spends.
        if (painted > 0)
        {
            Report($"  per painted frame: render {(after.RenderMs - before.RenderMs) / painted:F2} ms "
                + $"(gather {(after.GatherMs - before.GatherMs) / painted:F2}, "
                + $"project {(after.ProjectMs - before.ProjectMs) / painted:F2}, "
                + $"markers {(after.MarkerMs - before.MarkerMs) / painted:F2}, "
                + $"labels {(after.LabelMs - before.LabelMs) / painted:F2}) of a 16.67 ms frame");
        }

        // The zoom really happened, so SOME repaints landed - otherwise the test proves nothing.
        Assert.True(painted >= events / 2,
            $"expected the paced gesture to paint per event; painted={painted} for {events} events");
        // Non-zero, or the assertion below would pass on a gather that never ran. This is the guard the
        // first version of this test lacked: the overlay is off by default, so it passed on gathers=0
        // even with the fix reverted.
        Assert.True(gathers > 0,
            "the overlay never gathered, so the bound below would be vacuous");
        // Bounded well under the painted count. Generous (the exact bucket count depends on the starting
        // FOV the warm page happens to be at) but far below per-event, which is the regression.
        Assert.True(gathers <= 12,
            $"overlay re-gathered {gathers} times over {painted} painted frames - the cache key is "
            + "missing per event, which is the raw-FOV grid-step regression");
    }

    /// <summary>
    /// The overlay's GPU instance buffer across a PAN. The candidate gather is already cached across a
    /// pan; the instances additionally depend on the arcmin-to-pixel scale and the wide-FOV fade, which
    /// a pan does not move either -- so a drag must upload nothing, and the buffer is ~311 KB at a wide
    /// zoom.
    ///
    /// <para>Stated as "no more uploads than gathers" rather than "zero", because a re-gather is a
    /// legitimate reason to re-upload: the assertion is that the pan itself is not one. That also keeps
    /// it valid at any field of view, where a flat zero would only hold above the wide threshold.</para>
    ///
    /// <para>Like the gather counter beside it, this cannot be observed from the output: a stale-keyed
    /// re-upload draws the byte-identical frame, just after a needless megabyte of interop.</para>
    /// </summary>
    [Fact]
    public async Task APanDoesNotReUploadTheOverlayInstanceBuffer()
    {
        var page = await WarmSkyAtlasAsync();
        var canvas = page.Locator("#planner");
        await EnsureObjectOverlayOnAsync(page, canvas);

        RenderStats before, afterPan, afterZoom;
        try
        {
            // Without the ground. The markers under it are left out of the buffer and it moves with the sky, so the buffer is
            // rightly made again at every 30 s of sidereal time, and the pan was charged with that upload whenever such a step
            // fell into it or into the quiet wait before it. About one run in six, for the pan alone takes over four seconds
            // in a headless browser (replayed: 3 of 3 pans with a step in them, 0 of 6 without, 0 of 9 without the ground).
            await SetLayerAsync(page, canvas, "h", static stats => stats.Horizon, on: false);

            // One upload has to have happened before the pan, or "it did not upload" is vacuous.
            await CanvasGestures.WheelZoomAsync(page, canvas, events: 2, deltaPerEvent: 1.5, burst: false);
            // Until the zoom has finished painting, not one frame after it: a zoom's last effect can land
            // a frame or two late, and its upload then counted against the PAN (uploads +2 against gathers
            // +1, 2026-09-23, once stray hover wakes stopped flushing it early).
            before = await WaitForPaintingToStopAsync(page);
            Assert.True(before.Uploads > 0,
                "no instance buffer was ever uploaded; the pan assertion below would measure nothing");

            var box = await canvas.BoundingBoxAsync() ?? throw new InvalidOperationException("no canvas box");
            var y = box.Y + (box.Height / 2);
            await page.Mouse.MoveAsync(box.X + (box.Width * 0.6f), y);
            await page.Mouse.DownAsync();
            for (var i = 1; i <= 20; i++)
            {
                await page.Mouse.MoveAsync(box.X + (box.Width * 0.6f) - (i * 6), y);
                await page.EvaluateAsync("() => new Promise(r => requestAnimationFrame(() => r()))");
            }
            await page.Mouse.UpAsync();
            await page.EvaluateAsync("() => new Promise(r => requestAnimationFrame(() => r()))");
            afterPan = await GetStatsAsync(page);

            // A zoom, by contrast, MUST re-upload: it changes the scale every marker is sized by. Without
            // this half the test would also pass on a buffer that is never uploaded again at all.
            await CanvasGestures.WheelZoomAsync(page, canvas, events: 6, deltaPerEvent: 1.5, burst: false);
            await page.EvaluateAsync("() => new Promise(r => requestAnimationFrame(() => r()))");
            afterZoom = await GetStatsAsync(page);
        }
        finally
        {
            await SetLayerAsync(page, canvas, "h", static stats => stats.Horizon, on: true);
            await SetObjectOverlayAsync(page, canvas, on: false);
        }

        var painted = afterPan.Frames - before.Frames;
        Report($"20-step pan: {painted} painted, uploads +{afterPan.Uploads - before.Uploads}, "
            + $"gathers +{afterPan.Gathers - before.Gathers}; the zoom after it uploaded "
            + $"+{afterZoom.Uploads - afterPan.Uploads}");

        Assert.True(painted > 0, "the pan painted nothing, so it measured nothing");
        Assert.True(afterPan.Uploads - before.Uploads <= afterPan.Gathers - before.Gathers,
            $"a pan re-uploaded the instance buffer without re-gathering; uploads +{afterPan.Uploads - before.Uploads}, "
            + $"gathers +{afterPan.Gathers - before.Gathers} over {painted} painted frames");
        Assert.True(afterZoom.Uploads > afterPan.Uploads,
            "a zoom must re-upload the instance buffer; it changes the scale every marker is sized by");
    }

    /// <summary>
    /// Labels must not blink back mid-drag. They are hidden while the view moves (about half a gesture's
    /// frame time, spent on text sliding past too fast to read) and drawn again once it stops -- and a
    /// pure DELAY cannot tell a pause from an end. Measured over a real touch session: 3.7% of the gaps
    /// between moves WITHIN one gesture were longer than the 120 ms debounce (33 of them), so the labels
    /// came back mid-drag and the next move hid them again. That is the reported flicker, and shortening
    /// the delay makes it worse (5.5% of gaps clear 60 ms).
    ///
    /// <para>So a pointer gesture states when it is over rather than being timed: the press holds the
    /// settle off, and the RELEASE brings the labels back by itself -- the release frame paints a view
    /// that has not moved since the last one, so nothing is suppressed.</para>
    /// </summary>
    [Fact]
    public async Task APauseInTheMiddleOfADragDoesNotFlashTheLabelsBack()
    {
        var page = await WarmSkyAtlasAsync();
        var canvas = page.Locator("#planner");
        var box = await canvas.BoundingBoxAsync() ?? throw new InvalidOperationException("canvas not visible");
        var cx = box.X + (box.Width / 2);
        var cy = box.Y + (box.Height / 2);

        await EnsureObjectOverlayOnAsync(page, canvas);
        try
        {
            await page.Mouse.MoveAsync((float)cx, (float)cy);
            await page.Mouse.DownAsync();
            for (var i = 1; i <= 6; i++)
            {
                await page.Mouse.MoveAsync((float)(cx + (i * 12)), (float)cy);
            }
            await page.EvaluateAsync("() => new Promise(r => requestAnimationFrame(() => r()))");
            var moving = await GetStatsAsync(page);

            // Hold still, fingers/button still DOWN, well past the 120 ms settle. A human pausing to
            // look at where they have dragged to is the everyday version of this.
            await Task.Delay(500, TestContext.Current.CancellationToken);
            var paused = await GetStatsAsync(page);

            await page.Mouse.UpAsync();
            await page.EvaluateAsync("() => new Promise(r => requestAnimationFrame(() => r()))");
            await Task.Delay(300, TestContext.Current.CancellationToken);
            var released = await GetStatsAsync(page);

            Report($"drag label settle: moving {moving.LabelMs:F1} ms -> paused {paused.LabelMs:F1} ms "
                + $"(+{paused.LabelMs - moving.LabelMs:F2} during a 500 ms hold) -> released {released.LabelMs:F1} ms "
                + $"(+{released.LabelMs - paused.LabelMs:F1} once the gesture ended)");

            Assert.True(paused.LabelMs - moving.LabelMs < 0.01,
                $"the labels were redrawn during a 500 ms pause inside a drag (+{paused.LabelMs - moving.LabelMs:F1} ms "
                + "of label work): the next move hides them again, which is the flicker");
            Assert.True(released.LabelMs - paused.LabelMs > 0,
                "the labels never came back after the drag ended, so the suppression is permanent");
        }
        finally
        {
            await SetObjectOverlayAsync(page, canvas, on: false);
        }
    }

    /// <summary>
    /// An idle map must paint NOTHING. There is no render loop here, so a frame while nobody is touching
    /// it can only come from the app asking for one -- and the label-settle repaint is exactly such a
    /// request, scheduled by any frame that suppressed its labels for a moving view.
    ///
    /// <para><b>The failure mode is a self-feeding loop, not a wasted frame.</b> Motion is decided by
    /// comparing the view centre against the previous frame's, and in ALT-AZ mode the equatorial centre
    /// drifts with the live clock -- so a settle repaint arriving 120 ms later legitimately sees a moved
    /// view, suppresses its labels again, and schedules another. The map then repaints for ever at ~8 fps
    /// with the labels never landing, which is what a "flicker after the movement stops" looks like.</para>
    ///
    /// <para>Asserted over a window many times the settle delay, so one late repaint passes and a
    /// standing loop cannot.</para>
    /// </summary>
    [Fact]
    public async Task AnIdleMapPaintsNothingOnceTheLabelsHaveSettled()
    {
        var page = await WarmSkyAtlasAsync();
        var canvas = page.Locator("#planner");

        await EnsureObjectOverlayOnAsync(page, canvas);
        try
        {
            // Move the view, so the labels are suppressed and a settle repaint is genuinely owed.
            await CanvasGestures.WheelZoomAsync(page, canvas, events: 6, deltaPerEvent: -1.5, burst: false);

            // Well past the 120 ms settle: anything after this point is unrequested.
            await Task.Delay(800, TestContext.Current.CancellationToken);
            var settled = await GetStatsAsync(page);
            await Task.Delay(2000, TestContext.Current.CancellationToken);
            var idle = await GetStatsAsync(page);

            var painted = idle.Frames - settled.Frames;
            Report($"idle map: {painted} frames painted over 2 s with nobody touching it");

            Assert.True(painted <= 1,
                $"the map painted {painted} frames over 2 s while nobody touched it: the label-settle "
                + "repaint is re-arming itself, so the labels never land and the map never goes quiet");
        }
        finally
        {
            await SetObjectOverlayAsync(page, canvas, on: false);
        }
    }

    /// <summary>
    /// A pointer moving over the map with no button held must not repaint per move (#339). The page used
    /// to request a frame on EVERY pointer move, so a mouse drifting over the canvas redrew it at display
    /// rate for as long as it moved -- the browser twin of the desktop atlas hover that held an Adreno at
    /// 70 percent GPU. A move now paints only when it changed something the frame shows: a hover whose
    /// answer changed (and has settled), a lit highlight, a gesture.
    ///
    /// <para>Paced one move per animation frame, so every move COULD paint: that is what makes the bound
    /// discriminating (before the fix, 40 moves painted 49 frames). Not zero, because crossing a star or an
    /// object is a real change of the hover answer and legitimately paints once it settles. So the bound is
    /// held against the hover's OWN count of the frames it asked for (<c>hoverFrames</c>), not against a
    /// fraction of the moves: every paint must be explained by a changed answer. That also pins the settle
    /// wake, which must paint only when an answer is actually due.</para>
    /// </summary>
    [Fact]
    public async Task AHoverThatChangesNothingDoesNotPaintPerMove()
    {
        var page = await WarmSkyAtlasAsync();
        var canvas = page.Locator("#planner");
        var box = await canvas.BoundingBoxAsync() ?? throw new InvalidOperationException("canvas not visible");
        const int moves = 40;

        // No button: a hover, not a drag. A short path, so it crosses little that the hover could name.
        var y = (float)(box.Y + (box.Height * 0.4));
        var x0 = (float)(box.X + (box.Width * 0.4));
        await page.Mouse.MoveAsync(x0, y);
        var before = await WaitForPaintingToStopAsync(page); // the first move's frame has landed
        for (var i = 1; i <= moves; i++)
        {
            await page.Mouse.MoveAsync(x0 + i, y);
            await page.EvaluateAsync("() => new Promise(r => requestAnimationFrame(() => r()))");
        }
        var after = await WaitForPaintingToStopAsync(page); // and so has the last move's

        var painted = after.Frames - before.Frames;
        var asked = after.HoverFrames - before.HoverFrames;
        Report($"hover: {moves} moves, one per animation frame, painted {painted} frames, the hover asked for {asked}");

        // Every paint must be explained by a changed answer. The slack is for a frame straddling either end
        // of the window, not a per-change allowance. A hover once painted per move (48 frames against 7
        // changes), and while it settled its answers, per delayed wake (13 against 5).
        const int windowEdgeSlack = 2;
        Assert.True(painted <= asked + windowEdgeSlack,
            $"a {moves}-move hover painted {painted} frames but its answer changed only {asked} times: the "
            + "page is repainting per pointer move again rather than when something changed (#339)");
        Assert.True(painted < moves, $"a {moves}-move hover painted {painted} frames, one per move or more");
    }
}
