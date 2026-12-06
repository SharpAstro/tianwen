using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using DIR.Lib;
using Shouldly;
using SharpAstro.Png;
using TianWen.Lib.Astrometry.MeteorShowers;
using TianWen.Lib.Astrometry.SOFA;
using TianWen.Lib.Devices;
using TianWen.Lib.Sequencing;
using TianWen.UI.Abstractions;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// The night calendar's shower mark: the data travels beside each night's summary (never in its verdict), the cell says it
/// by SHAPE and its tooltip and the detail strip by words, and the one widget draws it in every theme at every DPI
/// (docs/plans/yearly-planner.md, E).
/// </summary>
[Collection(ThemeCollection.Name)]
public class MeteorShowerCalendarMarkTests
{
    private const double Latitude = 50.1;
    private const double Longitude = 8.7;
    private static readonly TimeSpan Cest = TimeSpan.FromHours(2);

    private static Transform Site() => new Transform(SystemTimeProvider.Instance)
    {
        SiteLatitude = Latitude,
        SiteLongitude = Longitude,
        SiteElevation = 100,
        SiteTemperature = 15,
        DateTimeOffset = new DateTimeOffset(2026, 8, 12, 12, 0, 0, TimeSpan.Zero),
    };

    private static PlannerState MonthOf(DateOnly month)
    {
        var state = new PlannerState { SiteLatitude = Latitude, SiteLongitude = Longitude, SiteTimeZone = Cest };
        state.Calendar.Publish(NightCalendarData.Empty with { Generation = 1 });
        state.Calendar.Month = month;
        NightCalendarActions.EnsureMonth(state, Site(), month);
        return state;
    }

    private static DateOnly NightOf(NightCalendarData data, Func<MeteorShowerNight, bool> peak)
        => data.Showers.First(kv => kv.Value.Any(peak)).Key;

    [Fact]
    public void AMonthHoldingThePerseidsPeakMarksThePeakNightAndNamesTheShower()
    {
        var state = MonthOf(new DateOnly(2026, 8, 1));
        var data = state.Calendar.Data;
        var peak = data.Showers.Where(kv => kv.Value.Any(s => s.IsPeakNight && s.Shower.Code == "PER")).Select(kv => kv.Key).ToArray();

        peak.Length.ShouldBe(1, "one night of the grid holds the Perseids' peak");
        peak[0].Month.ShouldBe(8);
        peak[0].Day.ShouldBeInRange(11, 13);
        var line = NightCalendarPopover<RgbaImage>.DetailLines(state, peak[0], data).Single(l => l.StartsWith("Perseids"));
        line.ShouldContain("peak tonight");
        line.ShouldContain("an hour here");
        NightCalendarPopover<RgbaImage>.CellTooltip(peak[0], data).ShouldNotBeNull()
            .ShouldStartWith("Perseids peak tonight", Case.Sensitive, "the peak leads the showers that are only active");
        NightCalendarPopover<RgbaImage>.DetailLines(state, peak[0], data).First(l => l.Contains(" active") || l.Contains("peak tonight"))
            .ShouldStartWith("Perseids");
    }

    [Fact]
    public void TheShowersTravelBesideTheSummaryAndNeverMoveTheVerdict()
    {
        var state = MonthOf(new DateOnly(2026, 8, 1));
        var data = state.Calendar.Data;
        var night = NightOf(data, s => s.IsPeakNight);

        data.Showers.Count.ShouldBe(data.Nights.Count, "every summarised night has its shower answer");
        var without = data with { Showers = data.Showers.Remove(night) };
        NightVerdict.For(without.Nights[night]).ShouldBe(NightVerdict.For(data.Nights[night]));
    }

    [Fact]
    public void ANightOutsideEveryWindowHasNoMarkNoTooltipAndNoShowerLine()
    {
        var bare = Enumerable.Range(0, 12).Select(m => MonthOf(new DateOnly(2026, m + 1, 1)).Calendar.Data)
            .SelectMany(d => d.Showers.Where(kv => kv.Value.IsEmpty).Select(kv => (Data: d, Night: kv.Key)))
            .FirstOrDefault();
        if (bare.Data is null)
        {
            Assert.Skip("the IMO list covers every night of 2026 at this site, so there is no bare night to look at");
        }

        NightCalendarPopover<RgbaImage>.CellTooltip(bare.Night, bare.Data).ShouldBeNull();
        var state = new PlannerState { SiteLatitude = Latitude, SiteLongitude = Longitude, SiteTimeZone = Cest };
        NightCalendarPopover<RgbaImage>.DetailLines(state, bare.Night, bare.Data)
            .ShouldNotContain(l => l.Contains(" active,") || l.Contains("peak tonight"));
    }

    [Fact]
    public void ANightWithTwoActiveShowersSaysEachOnItsOwnLine()
    {
        var state = MonthOf(new DateOnly(2026, 8, 1));
        var data = state.Calendar.Data;
        var night = data.Showers.Where(kv => kv.Value.Length >= 2).Select(kv => kv.Key).First();

        var lines = NightCalendarPopover<RgbaImage>.DetailLines(state, night, data);
        lines.Count(l => l.Contains(" active,") || l.Contains("peak tonight")).ShouldBeGreaterThanOrEqualTo(2);
        NightCalendarPopover<RgbaImage>.CellTooltip(night, data)!.Split('\n').Length.ShouldBe(data.Showers[night].Length);
    }

    [Fact]
    public void ARateThatVariesSaysSoAndARadiantBelowTheHorizonSaysThat()
    {
        var shower = MeteorShowerTable.All[0];
        var peak = new DateTimeOffset(2026, 8, 12, 22, 0, 0, TimeSpan.Zero);
        var night = new MeteorShowerNight(shower, 0, 0, 0.5, 6.5, double.NaN, peak, TimeSpan.Zero);
        NightCalendarPopover<RgbaImage>.ShowerLine(night).ShouldContain("rate varies");
        NightCalendarPopover<RgbaImage>.ShowerLine(night with { ExpectedRate = 10, MeanSinAltitude = 0 }).ShouldContain("radiant not up");
        NightCalendarPopover<RgbaImage>.ShowerLine(night with { ExpectedRate = 10 }).ShouldContain("about 10 an hour here");
    }

    [Fact]
    public void ANightOffThePeakSaysHowFarThePeakIsAndNoRate()
    {
        // The table holds a shower's maximum, not how fast it falls away, so a rate off the peak would be the peak's.
        var shower = MeteorShowerTable.All[0];
        var peak = new DateTimeOffset(2026, 8, 12, 22, 0, 0, TimeSpan.Zero);
        var before = new MeteorShowerNight(shower, 0, 0, 0.5, 6.5, 60, peak, TimeSpan.FromDays(-5));

        before.IsPeakNight.ShouldBeFalse();
        before.IsMajorPeak.ShouldBeFalse();
        var line = NightCalendarPopover<RgbaImage>.ShowerLine(before);
        line.ShouldBe($"{shower.Name} active, peak in 5 d");
        NightCalendarPopover<RgbaImage>.ShowerLine(before with { PeakOffset = TimeSpan.FromDays(3) }).ShouldEndWith("peak 3 d ago");

        var onIt = before with { PeakOffset = TimeSpan.FromHours(2) };
        onIt.IsMajorPeak.ShouldBeTrue();
        (onIt with { ExpectedRate = 4 }).IsMajorPeak.ShouldBeFalse("a peak under the floor is a minor one");
        (onIt with { ExpectedRate = double.NaN }).IsMajorPeak.ShouldBeFalse();
    }

    [Theory]
    [InlineData(UiThemeState.Dark, 1f)]
    [InlineData(UiThemeState.Dark, 1.5f)]
    [InlineData(UiThemeState.Night, 1f)]
    [InlineData(UiThemeState.Night, 1.5f)]
    public void TheMarkIsDrawnAndHoldsThreeToOneAgainstItsCell(UiThemeState theme, float dpi)
    {
        GuiTheme.Apply(theme, desktopIsDark: true);
        try
        {
            var state = MonthOf(new DateOnly(2026, 8, 1));
            var data = state.Calendar.Data;
            // A major peak (the Perseids) and a minor one (a peak under the floor): a ring around a dot, and a ring.
            var peakNight = NightOf(data, s => s.IsMajorPeak);
            var minorNight = data.Showers.Where(kv => kv.Value.Any(s => s.IsPeakNight) && !kv.Value.Any(s => s.IsMajorPeak)).Select(kv => kv.Key).First();

            var (pixels, popover, width, height) = Render(state, dpi);
            var palette = GuiTheme.Palette;
            foreach (var night in new[] { peakNight, minorNight })
            {
                var cell = CellRect(popover, night);
                // The cell's own tint, from the left margin at mid height, which only the cell's fill occupies.
                var fill = PixelAt(pixels, width, (int)(cell.X + (2f * dpi)), (int)(cell.Y + (cell.Height / 2f)));
                Contrast(palette.BodyText, fill).ShouldBeGreaterThanOrEqualTo(3.0, $"{theme} {night}: the mark's ink against its cell");

                // The mark's own rectangle, between the day number and the Moon: the Moon is lit in the same ink, so the
                // cell's whole top row would count it.
                InkCount(pixels, width, MarkBand(cell), palette.BodyText)
                    .ShouldBeGreaterThan(0, $"{theme} {night}: a mark is painted between the day number and the Moon");
            }

            InkCount(pixels, width, MarkBand(CellRect(popover, peakNight)), palette.BodyText)
                .ShouldBeGreaterThan(InkCount(pixels, width, MarkBand(CellRect(popover, minorNight)), palette.BodyText),
                    "a major peak's solid dot carries more ink than a minor peak's ring: shape, not colour");

            Save($"shower_{theme}_{dpi:0.0}_wide", pixels, width, height);
        }
        finally
        {
            GuiTheme.Apply(UiThemeState.Dark, desktopIsDark: true);
        }
    }

    [Fact]
    public void ANarrowWindowStillPaintsTheMonthWithItsMarks()
    {
        GuiTheme.Apply(UiThemeState.Dark, desktopIsDark: true);
        var state = MonthOf(new DateOnly(2026, 8, 1));
        var (pixels, _, width, height) = Render(state, 1.5f, windowWidth: 480, windowHeight: 520);
        Save("shower_Dark_1.5_narrow", pixels, width, height);
        pixels.Length.ShouldBe(width * height * 4);
    }

    [Fact]
    public void AMonthWithNoShowerDrawsNoMark()
    {
        GuiTheme.Apply(UiThemeState.Dark, desktopIsDark: true);
        var state = MonthOf(new DateOnly(2026, 8, 1));
        var all = state.Calendar.Data;
        state.Calendar.Publish(all with { Showers = all.Showers.Clear() });
        var (pixels, popover, width, _) = Render(state, 1f);

        foreach (var night in all.Nights.Keys.Where(n => n.Month == 8))
        {
            var cell = CellRect(popover, night);
            InkCount(pixels, width, MarkBand(cell), GuiTheme.Palette.BodyText)
                .ShouldBe(0, $"{night}: nothing between the day number and the Moon");
        }
    }

    [Fact]
    public void ANightAShowerIsOnlyActiveOnIsNamedInWordsAndCarriesNoMark()
    {
        GuiTheme.Apply(UiThemeState.Dark, desktopIsDark: true);
        var state = MonthOf(new DateOnly(2026, 8, 1));
        var data = state.Calendar.Data;
        var offPeak = data.Showers.Where(kv => kv.Key.Month == 8 && kv.Value.Length > 0 && !kv.Value.Any(s => s.IsPeakNight))
            .Select(kv => kv.Key).ToArray();
        var marked = data.Showers.Count(kv => kv.Key.Month == 8 && kv.Value.Any(s => s.IsPeakNight));

        offPeak.ShouldNotBeEmpty("most August nights have a shower active and none at its peak");
        marked.ShouldBeGreaterThan(0);
        marked.ShouldBeLessThan(8, "a mark on most nights of a month says nothing");

        var (pixels, popover, width, _) = Render(state, 1f);
        foreach (var night in offPeak)
        {
            InkCount(pixels, width, MarkBand(CellRect(popover, night)), GuiTheme.Palette.BodyText)
                .ShouldBe(0, $"{night}: no mark for a shower that is only active");
            var tooltip = NightCalendarPopover<RgbaImage>.CellTooltip(night, data).ShouldNotBeNull();
            tooltip.ShouldNotContain("an hour");
        }
    }

    [Fact]
    public void InAWindowTooShortForTheGridTheRowsHoldStillAsThePointerMovesBetweenNights()
    {
        GuiTheme.Apply(UiThemeState.Dark, desktopIsDark: true);
        var state = MonthOf(new DateOnly(2026, 8, 1));
        var data = state.Calendar.Data;
        var counts = NightCalendarActions.MonthGrid(new DateOnly(2026, 8, 1), NightCalendarActions.FirstDayOfWeek)
            .ToDictionary(n => n, n => NightCalendarPopover<RgbaImage>.DetailLines(state, n, data).Count);
        var most = counts.MaxBy(kv => kv.Value).Key;
        var fewest = counts.MinBy(kv => kv.Value).Key;
        counts[most].ShouldBeGreaterThan(counts[fewest], "the August grid has nights whose details differ in length");

        const int windowWidth = 1000;
        // Short enough that the rows give way, tall enough that they sit above 34 units (the scan's lower bound, well above the
        // measured floor of about 29): there the strip's measured
        // height moves the rows, which a window at the floor would hide.
        var windowHeight = SqueezedWindowHeight(state);
        var renderer = new RgbaImageRenderer((uint)windowWidth, (uint)windowHeight);
        var popover = new NightCalendarPopover<RgbaImage>(renderer) { DpiScale = 1f, FontPath = FontResolver.ResolveSystemFont() };
        state.Calendar.Popover.Open();
        var clock = new FakeTimeProviderWrapper(new DateTimeOffset(2026, 8, 12, 12, 0, 0, TimeSpan.Zero));
        void Paint() => popover.Render(state, new RectF32(windowWidth / 2f - 100f, 0f, 200f, 28f),
            new RectF32(0f, 0f, windowWidth, windowHeight), clock);

        Paint();
        var probe = counts.Keys.First(n => n != most && n != fewest);
        var resting = CellRect(popover, probe);
        resting.Height.ShouldBeLessThan(44f, "the rows are squeezed in this window");
        resting.Height.ShouldBeGreaterThan(34f, "and above the scan's lower bound, so above the floor, where the strip's height decides them");

        foreach (var night in new[] { most, fewest, most })
        {
            var cell = CellRect(popover, night);
            popover.Pointer = (cell.X + (cell.Width / 2f), cell.Y + (cell.Height / 2f));
            Paint();
            Paint();
            CellRect(popover, probe).ShouldBe(resting, $"hovering {night} must not move the grid");
        }
    }

    [Fact]
    public void TheNightTheStripRestsOnInAnotherMonthIsMeasuredToo()
    {
        GuiTheme.Apply(UiThemeState.Dark, desktopIsDark: true);
        var aug = new DateOnly(2026, 8, 1);
        var oct = new DateOnly(2026, 10, 1);
        var probe = NightCalendarActions.MonthGrid(oct, NightCalendarActions.FirstDayOfWeek).First();
        // DetailLines needs the state only for the site time zone and the data: build August's once.
        var augState = MonthOf(aug);
        var data = augState.Calendar.Data;
        var counts = NightCalendarActions.MonthGrid(aug, NightCalendarActions.FirstDayOfWeek)
            .ToDictionary(n => n, n => NightCalendarPopover<RgbaImage>.DetailLines(augState, n, data).Count);
        var most = counts.MaxBy(kv => kv.Value).Key;

        // October has no data, so every night on its grid has fewer lines than the cursor's August night.
        NightCalendarActions.MonthGrid(oct, NightCalendarActions.FirstDayOfWeek)
            .Max(n => NightCalendarPopover<RgbaImage>.DetailLines(augState, n, data).Count)
            .ShouldBeLessThan(counts[most]);

        PlannerState Paged(DateOnly month)
        {
            var state = augState;
            state.Calendar.Month = month;
            state.Calendar.Cursor = most;
            return state;
        }

        float ProbeHeight(DateOnly month, int windowHeight)
        {
            var (_, popover, _, _) = Render(Paged(month), 1f, 1000, windowHeight);
            return CellRect(popover, month == oct ? probe : NightCalendarActions.MonthGrid(month, NightCalendarActions.FirstDayOfWeek).First()).Height;
        }

        var windowHeight = 0;
        for (var h = 330; h <= 800 && windowHeight == 0; h += 2)
        {
            var rows = ProbeHeight(aug, h);
            windowHeight = rows is > 34.5f and < 43.5f ? h : 0;
        }
        windowHeight.ShouldBeGreaterThan(0, "some window squeezes the rows without flooring them");
        ProbeHeight(oct, windowHeight).ShouldBe(ProbeHeight(aug, windowHeight), 0.5f,
            "paged to October, the strip still shows the cursor's August night, so the rows are sized for it");
    }

    /// <summary>
    /// In a window too short for the full grid, the cells give way to their floor, the engine's measurement of a day number and
    /// a pin strip inside the padding and the ring: the verdict word leaves the cell for its tooltip, a pinned night's strip is
    /// painted inside its cell, and the detail strip under the grid shows fewer lines where even the floor leaves too little room (#2665). With <c>TIANWEN_WIREFRAME_PICTURES</c> naming a folder, each frame is saved there to look at.
    /// </summary>
    [Theory]
    [InlineData(520, 1.5f, 460)]
    [InlineData(1000, 1f, 300)]
    public void BelowTheFloorAPinnedNightsStripIsPaintedInsideItsCell(int windowWidth, float dpi, int windowHeight)
    {
        GuiTheme.Apply(UiThemeState.Dark, desktopIsDark: true);
        var month = new DateOnly(2026, 8, 1);
        var state = new PlannerState { SiteLatitude = Latitude, SiteLongitude = Longitude, SiteTimeZone = Cest };
        // A target that rises in the night from 50 degrees north in August: every night has a pinned pointing, and its strip
        // shows both the usable slice (accent) and the faint track of the rest of the dark window.
        state.Proposals = [new ProposedObservation(new Target(3.0, 20.0, "Late riser", null))];
        state.Calendar.Publish(NightCalendarData.Empty with { Generation = 1 });
        state.Calendar.Month = month;
        NightCalendarActions.EnsureMonth(state, Site(), month);
        NightCalendarActions.HasPins(state.Calendar.Data, NightCalendarActions.PinsKey(state), month).ShouldBeTrue("the month's pins are worked out");

        var (pixels, popover, _, _) = Render(state, dpi, windowWidth, windowHeight);
        if (Environment.GetEnvironmentVariable("TIANWEN_WIREFRAME_PICTURES") is { Length: > 0 } folder)
        {
            var path = System.IO.Path.Combine(System.IO.Directory.CreateDirectory(folder).FullName,
                $"night_calendar_below_floor_{windowWidth}x{windowHeight}_{dpi:0.0}.png");
            System.IO.File.WriteAllBytes(path, SharpAstro.Png.PngWriter.Encode(pixels, windowWidth, windowHeight));
        }

        // A night in the middle of the month, not the planned (ringed) one: its cell is the plain cell at the floor.
        var night = new DateOnly(2026, 8, 20);
        var cell = CellRect(popover, night);
        var (floor, showsWords, _) = popover.CellFit;
        cell.Height.ShouldBe(floor * dpi, 0.5f, "the window is short enough that the rows sit at the floor");
        showsWords.ShouldBeFalse("a cell at the floor draws no verdict word: its tint and its tooltip say it");
        NightCalendarPopover<RgbaImage>.CellTooltip(night, state.Calendar.Data, withVerdict: true).ShouldNotBeNull()
            .ShouldStartWith(NightVerdict.For(state.Calendar.Data.Nights[night]).Label, Case.Sensitive, "the tooltip names the verdict the cell no longer writes");
        // The strip is the cell's last row, a faint track the width of the dark window: its ink is in the cell's bottom band.
        var track = GuiTheme.Mix(GuiTheme.Palette.PanelBg, GuiTheme.Palette.BodyText, 0.15f);
        var accent = GuiTheme.Palette.Accent;
        var band = new RectF32(cell.X, cell.Y + cell.Height - (8f * dpi), cell.Width, 8f * dpi);
        (InkCount(pixels, windowWidth, band, track) + InkCount(pixels, windowWidth, band, accent))
            .ShouldBeGreaterThan(0, "the pin strip is painted inside the cell");
        var below = new RectF32(cell.X, cell.Y + cell.Height, cell.Width, 2f * dpi);
        (InkCount(pixels, windowWidth, below, track) + InkCount(pixels, windowWidth, below, accent))
            .ShouldBe(0, "and none of it falls in the gap under the cell");

        // The planned night is ringed in the accent: its strip ends above the ring, whose bottom edge stays whole.
        var planned = CellRect(popover, new DateOnly(2026, 8, 12));
        var ringPx = (int)MathF.Floor(2f * dpi);
        var ringEdge = new RectF32(planned.X + ringPx, planned.Y + planned.Height - ringPx, planned.Width - (2 * ringPx), ringPx - 1);
        var edgePixels = (int)ringEdge.Width * (int)ringEdge.Height;
        InkCount(pixels, windowWidth, ringEdge, accent).ShouldBeGreaterThanOrEqualTo(edgePixels, "the ring's bottom edge is whole: no strip is painted over it");
        InkCount(pixels, windowWidth, ringEdge, track).ShouldBe(0, "and none of the strip's faint track is on it");
        var inside = new RectF32(planned.X + ringPx, planned.Y + planned.Height - ringPx - (6f * dpi), planned.Width - (2 * ringPx), 6f * dpi);
        InkCount(pixels, windowWidth, inside, track).ShouldBeGreaterThan(0, "the planned night's strip is painted inside its ring");
    }

    /// <summary>
    /// The calendar fitted to a short window is the same frame after frame: nothing is carried from one frame's fitting into the
    /// next, so the rows and the detail strip hold still under the pointer (#2665).
    /// </summary>
    [Fact]
    public void ACalendarFittedToAShortWindowIsTheSameFrameAfterFrame()
    {
        GuiTheme.Apply(UiThemeState.Dark, desktopIsDark: true);
        var state = MonthOf(new DateOnly(2026, 8, 1));
        // A window where the strip gives way but not to its last line: the fitting there accepts a cap, which a frame that kept
        // it would read and then fit the rows to a larger room (the window where the cap runs out to one line cannot show it).
        const int width = 520, height = 520;
        const float dpi = 1.5f;
        var renderer = new RgbaImageRenderer(width, height);
        var popover = new NightCalendarPopover<RgbaImage>(renderer) { DpiScale = dpi, FontPath = FontResolver.ResolveSystemFont() };
        state.Calendar.Popover.Open();
        var clock = new FakeTimeProviderWrapper(new DateTimeOffset(2026, 8, 12, 12, 0, 0, TimeSpan.Zero));
        void Paint() => popover.Render(state, new RectF32(width / 2f - 100f, 0f, 200f, 28f * dpi), new RectF32(0f, 0f, width, height), clock);
        var night = new DateOnly(2026, 8, 20);

        Paint();
        var (firstCell, firstFit) = (CellRect(popover, night), popover.CellFit);
        firstFit.DetailLineCap.ShouldBeLessThan(int.MaxValue, "the window is short enough that the detail strip gives way");
        firstFit.DetailLineCap.ShouldBeGreaterThan(1, "and the fitting accepted a cap, rather than running out at one line");
        for (var frame = 0; frame < 3; frame++)
        {
            Paint();
            CellRect(popover, night).ShouldBe(firstCell, $"frame {frame + 2} lays the rows out as the first did");
            popover.CellFit.ShouldBe(firstFit, $"frame {frame + 2} fits as the first did");
        }
    }

    /// <summary>The lowest window height at which the August grid's rows are squeezed but still above the floor.</summary>
    private static int SqueezedWindowHeight(PlannerState state)
    {
        var first = NightCalendarActions.MonthGrid(new DateOnly(2026, 8, 1), NightCalendarActions.FirstDayOfWeek).First();
        for (var h = 330; h <= 800; h += 2)
        {
            var (_, popover, _, _) = Render(state, 1f, 1000, h);
            if (CellRect(popover, first).Height is > 34.5f and < 43.5f)
            {
                return h;
            }
        }
        throw new InvalidOperationException("no window height squeezes the rows above the floor");
    }

    /// <summary>The part of a cell's top row the shower mark is drawn in: right of the day number, left of the Moon.</summary>
    private static RectF32 MarkBand(RectF32 cell)
        => new(cell.X + (cell.Width * 0.4f), cell.Y, cell.Width * 0.3f, cell.Height * 0.4f);

    private static (byte[] Pixels, NightCalendarPopover<RgbaImage> Popover, int Width, int Height) Render(
        PlannerState state, float dpi, int windowWidth = 1000, int windowHeight = 700)
    {
        var renderer = new RgbaImageRenderer((uint)windowWidth, (uint)windowHeight);
        var popover = new NightCalendarPopover<RgbaImage>(renderer) { DpiScale = dpi, FontPath = FontResolver.ResolveSystemFont() };
        state.Calendar.Popover.Open();
        var clock = new FakeTimeProviderWrapper(new DateTimeOffset(2026, 8, 12, 12, 0, 0, TimeSpan.Zero));
        popover.Render(state, new RectF32(windowWidth / 2f - 100f, 0f, 200f, 28f * dpi), new RectF32(0f, 0f, windowWidth, windowHeight), clock);
        return (renderer.Surface.Pixels.ToArray(), popover, windowWidth, windowHeight);
    }

    private static RectF32 CellRect(PixelWidgetBase<RgbaImage> popover, DateOnly night)
    {
        var action = "Night:" + night.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        var r = popover.GetRegisteredRegions().Single(x => x.Result is HitResult.ButtonHit { Action: var a } && a == action);
        return new RectF32(r.X, r.Y, r.Width, r.Height);
    }

    private static RGBAColor32 PixelAt(byte[] pixels, int width, int x, int y)
    {
        var i = ((y * width) + x) * 4;
        return new RGBAColor32(pixels[i], pixels[i + 1], pixels[i + 2], 0xff);
    }

    private static int InkCount(byte[] pixels, int width, RectF32 rect, RGBAColor32 ink)
    {
        var n = 0;
        for (var y = (int)rect.Y; y < (int)(rect.Y + rect.Height); y++)
        {
            for (var x = (int)rect.X; x < (int)(rect.X + rect.Width); x++)
            {
                n += PixelAt(pixels, width, x, y) == ink ? 1 : 0;
            }
        }

        return n;
    }

    private static double Contrast(RGBAColor32 a, RGBAColor32 b)
    {
        double x = Luminance(a), y = Luminance(b);
        return (Math.Max(x, y) + 0.05) / (Math.Min(x, y) + 0.05);
    }

    private static double Luminance(RGBAColor32 c)
    {
        static double L(byte v)
        {
            var s = v / 255.0;
            return s <= 0.04045 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }

        return (0.2126 * L(c.Red)) + (0.7152 * L(c.Green)) + (0.0722 * L(c.Blue));
    }

    /// <summary>Written to the test's own output folder, deleted when the test ends unless <c>TIANWEN_KEEP_TEST_OUTPUT=1</c> keeps it for a person to look at.</summary>
    private static void Save(string name, byte[] pixels, int width, int height)
    {
        var dir = SharedTestData.CreateTempTestOutputDir("MeteorShowerCalendar");
        File.WriteAllBytes(Path.Combine(dir, name + ".png"), PngWriter.Encode(pixels, width, height));
    }
}
