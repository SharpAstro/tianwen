using System;
using System.Linq;
using System.Threading.Tasks;
using DIR.Lib;
using SharpAstro.Raster;
using Shouldly;
using TianWen.Lib.Devices;
using TianWen.UI.Abstractions;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// The time controls in the atlas's info strip (2026-09-28): the strip showed the time with nothing to
/// press, so moving the atlas in time took the arrow keys, which a touch screen does not have. Pressed
/// through the regions the strip REGISTERED, the geometry a user clicks, never through the tree it meant
/// to build.
/// </summary>
[Collection("Astrometry")]
public class SkyMapTimeControlsTests
{
    private static readonly DateTimeOffset Evening = new(2026, 6, 21, 12, 0, 0, TimeSpan.Zero);

    private static async Task<(SkyMapTab<RgbaImage> Tab, PlannerState Planner, ITimeProvider Clock, RectF32 Content)>
        RenderedAsync(RgbaImageRenderer renderer, float dpiScale = 1f)
    {
        var db = await SharedCatalogDB.InitAsync(TestContext.Current.CancellationToken);
        var tab = new SkyMapTab<RgbaImage>(renderer) { FontPath = AppFace.Text, DpiScale = dpiScale };
        var planner = new PlannerState
        {
            ObjectDb = db,
            SiteLatitude = -37.9,
            SiteLongitude = 145.2,
            SiteTimeZone = TimeSpan.FromHours(10),
            PlanningDate = Evening,
            AstroDark = Evening.AddHours(7.5),
            AstroTwilight = Evening.AddHours(16.5),
        };
        var clock = new FakeTimeProviderWrapper(Evening);
        var content = new RectF32(0, 0, 1000, 600);
        tab.Render(planner, content, clock);
        return (tab, planner, clock, content);
    }

    private static ClickableRegion Button(SkyMapTab<RgbaImage> tab, string action)
        => tab.GetRegisteredRegions().Single(r => r.Result is HitResult.ButtonHit b && b.Action == action);

    private static bool HasButton(SkyMapTab<RgbaImage> tab, string action)
        => tab.GetRegisteredRegions().Any(r => r.Result is HitResult.ButtonHit b && b.Action == action);

    private static void Press(ClickableRegion region)
        => region.OnClick.ShouldNotBeNull($"{region.Result} is a button").Invoke(InputModifier.None);

    /// <summary>
    /// A step leaves every step button where it was: Now, which appears once the view is off live, comes in on the group's LEFT,
    /// and the time is sized for a scrubbed date with its offset, so neither the new button nor the longer text moves a button
    /// the next press is aimed at (reported by the owner: Now on the right moved them all). Nor does Now take a step away: the
    /// strip chooses its steps with Now's room kept, so a 1000 px strip at 1.5x, which holds every step but not Now as well,
    /// shows the hour steps live and scrubbed alike (it showed all six live and lost the outer four at the press, #2611).
    /// Measured in the app's face, so Windows sees what Linux CI sees.
    /// </summary>
    [Theory]
    [InlineData(1f, 3)]
    [InlineData(1.5f, 1)]
    public async Task AStepLeavesEveryStepButtonWhereItWas(float dpiScale, int stepsPerSide)
    {
        using var renderer = new RgbaImageRenderer(1000, 600);
        var (tab, planner, clock, content) = await RenderedAsync(renderer, dpiScale);
        string[] steps = ["SkyTimeStep:-1d", "SkyTimeStep:-1h", "SkyTimeStep:-10m", "SkyTimeStep:+10m", "SkyTimeStep:+1h", "SkyTimeStep:+1d"];
        var shown = steps.Where(s => HasButton(tab, s)).ToArray();
        shown.Length.ShouldBe(2 * stepsPerSide, $"steps shown live: {string.Join(", ", shown)}");
        var before = shown.Select(s => Button(tab, s).X).ToArray();

        Press(Button(tab, shown[^1]));
        Press(Button(tab, shown[^1]));
        tab.Render(planner, content, clock);
        HasButton(tab, "SkyTimeNow").ShouldBeTrue();
        steps.Where(s => HasButton(tab, s)).ShouldBe(shown, "the steps shown changed at the press");
        var after = shown.Select(s => Button(tab, s).X).ToArray();

        for (var i = 0; i < shown.Length; i++)
        {
            after[i].ShouldBe(before[i], 0.5f, $"{shown[i]} moved");
        }
        Button(tab, "SkyTimeNow").X.ShouldBeLessThan(after[0], "Now is not left of the steps");
    }

    /// <summary>
    /// The time's width sample is at least as wide as every date and offset the strip shows within a year of weeks: two units, the
    /// widest pair hours and minutes. Measured through the engine, as the trim measures: the sample "(+00w 0d)" was narrower than
    /// "(+2h 50m)", and the owner saw the offset cut to "(+2h 50...".
    /// </summary>
    [Theory]
    [InlineData(12f)]
    [InlineData(20f)]
    public void TheTimesWidthSampleHoldsEveryOffsetWithinAYear(float fontSize)
    {
        using var renderer = new RgbaImageRenderer(1000, 600);
        var context = new PixelMeasureContext<RgbaImage>(renderer, AppFace.Text);
        float Width(string text) => Layout.Engine.Measure(Layout.Builder.Text(text, fontSize, trim: TextTrim.None),
            new Layout.Size<float>(float.MaxValue, float.MaxValue), context).Width;

        var sample = Width(SkyMapTab<RgbaImage>.TimeTextWidthSample);
        TimeSpan[] offsets =
        [
            new(2, 50, 0), new(23, 59, 0), new(6, 23, 0, 0), new(13, 23, 0, 0), new((52 * 7) + 6, 0, 0, 0),
            -new TimeSpan(23, 59, 0), -new TimeSpan((52 * 7) + 6, 23, 0, 0),
        ];
        foreach (var offset in offsets)
        {
            var text = $"2028-08-28 23:58  ({SkyMapState.FormatOffset(offset)})";
            Width(text).ShouldBeLessThanOrEqualTo(sample, $"\"{text}\" is wider than the sample");
        }
    }

    /// <summary>
    /// The controls sit in the MIDDLE of the strip, level with the info text beside them (reported
    /// 2026-09-28, a screenshot: the group measured to one line of text and hugged the strip's top). Each
    /// button spans the strip, and the ink of its label is centred in it, read off the pixels, since a
    /// region spanning the strip says nothing about where its text was drawn inside it.
    /// </summary>
    [Theory]
    [InlineData("SkyTimeStep:-1d")]
    [InlineData("SkyTimeMenu")]
    [InlineData("SkyTimeStep:+1h")]
    public async Task TheControlsAreCentredInTheStrip(string action)
    {
        using var renderer = new RgbaImageRenderer(1000, 600);
        var (tab, _, _, content) = await RenderedAsync(renderer);
        var StripH = MathF.Max(24f, GuiTheme.Metrics.ButtonHeight); // DPI 1: a strip is a button tall
        var stripTop = content.Y + content.Height - StripH;

        var button = Button(tab, action);
        button.Y.ShouldBe(stripTop, 0.5f, "the button starts at the strip's top edge");
        button.Height.ShouldBe(StripH, 0.5f, "and spans the strip");

        // The label's ink: the pixels of the button's own rect far brighter than its dark fill, weighted by
        // row. By brightness, not by colour, since the time is blue while shifted (as it is here, the
        // planner's date being set) and grey while live.
        var surface = renderer.Surface;
        double rowSum = 0, count = 0;
        for (var y = (int)button.Y; y < (int)(button.Y + button.Height); y++)
        {
            for (var x = (int)button.X; x < (int)(button.X + button.Width); x++)
            {
                var i = ((y * surface.Width) + x) * 4;
                if (surface.Pixels[i] + surface.Pixels[i + 1] + surface.Pixels[i + 2] > 250)
                {
                    rowSum += y;
                    count++;
                }
            }
        }
        count.ShouldBeGreaterThan(0, "the label drew");
        (rowSum / count + 0.5).ShouldBe(stripTop + (StripH / 2f), 2.5, "the label's ink is centred in the strip");
    }

    [Theory]
    [InlineData("SkyTimeStep:+10m", 10)]
    [InlineData("SkyTimeStep:+1h", 60)]
    [InlineData("SkyTimeStep:-1h", -60)]
    [InlineData("SkyTimeStep:-1d", -1440)]
    public async Task AStepButtonMovesTheTimeAsItsKeyDoes(string action, int minutes)
    {
        using var renderer = new RgbaImageRenderer(1000, 600);
        var (tab, _, _, _) = await RenderedAsync(renderer);

        Press(Button(tab, action));

        tab.State.TimeOffset.ShouldBe(TimeSpan.FromMinutes(minutes));
    }

    [Fact]
    public async Task NowShowsOnlyWhileScrubbedAndTakesTheViewBackToLive()
    {
        using var renderer = new RgbaImageRenderer(1000, 600);
        var (tab, planner, clock, content) = await RenderedAsync(renderer);
        HasButton(tab, "SkyTimeNow").ShouldBeFalse("live: there is nothing to go back to");

        Press(Button(tab, "SkyTimeStep:+1h"));
        tab.Render(planner, content, clock);
        Press(Button(tab, "SkyTimeNow"));

        tab.State.TimeOffset.ShouldBe(TimeSpan.Zero);
        tab.Render(planner, content, clock);
        HasButton(tab, "SkyTimeNow").ShouldBeFalse();
    }

    [Fact]
    public async Task TheTimeOpensTheNightsLandmarksAboveItAndDuskGoesToDusk()
    {
        using var renderer = new RgbaImageRenderer(1000, 600);
        var (tab, planner, clock, content) = await RenderedAsync(renderer);
        var time = Button(tab, "SkyTimeMenu");

        Press(time);
        tab.TimeMenu.IsOpen.ShouldBeTrue();
        tab.TimeMenu.Items.Select(i => i.Label).ShouldBe(["Dusk  05:30", "Midnight", "Dawn  14:30", "Now"],
            "the planned night's landmarks, in site-local time (UTC+10)");

        // A DROP-UP: the strip is at the bottom of the map, so the menu opens above the time, not under it.
        tab.Render(planner, content, clock);
        DropdownRows.First(tab).Y.ShouldBeLessThan(time.Y);

        tab.TimeMenu.TrySelect(0).ShouldBeTrue();
        (planner.PlanningDate.ShouldNotBeNull() + tab.State.TimeOffset).ShouldBe(planner.AstroDark,
            "the viewing time is the planner's date plus the offset, and Dusk puts it at astronomical dark");
    }
}
