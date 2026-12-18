using System.Collections.Generic;
using System.Linq;
using DIR.Lib;
using SharpAstro.Raster;
using Shouldly;
using TianWen.Lib.Devices;
using TianWen.UI.Abstractions;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// DSN-1 v4's stepper: <c>FormRowLayout.StepperControl</c> draws its buttons rounded and edged when the style states a
/// <c>ButtonEdge</c> and a <c>ButtonRadius</c>, and as the square, unedged blocks every other caller draws when it does not.
/// The screens that use the look (the Session tab's form and the live session's polar setup) are painted whole and read at
/// their own stepper buttons, so a screen whose style stops passing the edge or the radius fails here; the primitive is
/// pinned beside them, both ways.
/// </summary>
[Collection(ThemeCollection.Name)]
public class StepperEdgeTests
{
    private const int Width = 200;
    private const int Height = 30;

    private static readonly RGBAColor32 Fill = new(0x2a, 0x2a, 0x35, 0xff);

    private sealed class Host : PixelWidgetBase<RgbaImage>
    {
        private readonly RgbaImageRenderer _target;

        public Host(RgbaImageRenderer target) : base(target) => _target = target;

        public void Paint(Layout.Node tree)
        {
            _target.Surface.Clear(GuiTheme.Palette.ContentBg);
            BeginFrame();
            RenderLayout(tree, new RectF32(0, 0, Width, Height));
        }
    }

    private static RGBAColor32 At(RgbaImageRenderer renderer, int surfaceWidth, int x, int y)
    {
        var i = (y * surfaceWidth + x) * 4;
        var px = renderer.Surface.Pixels;
        return new RGBAColor32(px[i], px[i + 1], px[i + 2], 255);
    }

    /// <summary>
    /// What a painted stepper button shows at its own hit region: its top-left corner, the two top rows mid-button (clear of the
    /// rounded corner and of the centred mark) and its fill, read just inside its left side at mid-height.
    /// </summary>
    private static (RGBAColor32 Corner, RGBAColor32[] TopEdge, RGBAColor32 Inside) ReadButton(
        RgbaImageRenderer renderer, int surfaceWidth, (float X, float Y, float W, float H) b)
    {
        var x = (int)b.X;
        var y = (int)b.Y;
        var midX = (int)(b.X + b.W / 2f);
        return (At(renderer, surfaceWidth, x, y),
            [At(renderer, surfaceWidth, midX, y), At(renderer, surfaceWidth, midX, y + 1)],
            At(renderer, surfaceWidth, x + 4, (int)(b.Y + b.H / 2f)));
    }

    private static (float X, float Y, float W, float H) Button<T>(IEnumerable<T> regions, string action, System.Func<T, (HitResult Hit, float X, float Y, float W, float H)> read)
    {
        var found = regions.Select(read).Where(r => r.Hit is HitResult.ButtonHit h && h.Action == action).ToList();
        found.Count.ShouldBe(1, $"exactly one stepper button named {action}");
        return (found[0].X, found[0].Y, found[0].W, found[0].H);
    }

    private static void ShouldBeRoundedAndEdged((RGBAColor32 Corner, RGBAColor32[] TopEdge, RGBAColor32 Inside) button, string where)
    {
        button.TopEdge.ShouldContain(GuiTheme.Palette.SeparatorStrong, $"{where}: the button's edge is drawn in SeparatorStrong");
        button.Inside.ShouldNotBe(GuiTheme.Palette.SeparatorStrong, $"{where}: inside the edge is the button's fill");
        button.Corner.ShouldNotBe(button.Inside, $"{where}: the corner is cut by the radius, so it shows what is behind the button, not its fill");
        button.Corner.ShouldNotBe(GuiTheme.Palette.SeparatorStrong, $"{where}: and the edge is cut with it");
    }

    [Theory]
    [InlineData("Dec:Cooldown Rate")]
    [InlineData("Inc:Cooldown Rate")]
    [InlineData("Dec:Dither Every Nth")]
    public void TheSessionTabsStepperButtonsAreRoundedAndEdged(string action)
    {
        const int w = 900, h = 2600; // the whole form on the surface: a row scrolled out is not painted
        using var renderer = new RgbaImageRenderer(w, h);
        var tab = new SessionTab<RgbaImage>(renderer);
        tab.State.Configuration = SessionTabState.DefaultConfiguration;
        tab.Render(new GuiAppState(), new PlannerState(), new RectF32(0, 0, w, h));

        var button = Button(tab.GetRegisteredRegions(), action, r => (r.Result, r.X, r.Y, r.Width, r.Height));
        ShouldBeRoundedAndEdged(ReadButton(renderer, w, button), $"Session tab {action}");
    }

    [Theory]
    [InlineData("PolarSetupRotMinus")]
    [InlineData("PolarSetupRotPlus")]
    [InlineData("PolarSetupReseedMinus")]
    public void ThePolarSetupsStepperButtonsAreRoundedAndEdged(string action)
    {
        const int w = 1280, h = 800;
        using var renderer = new RgbaImageRenderer(w, h);
        var tab = new LiveSessionTab<RgbaImage>(renderer) { DpiScale = 1f, FontPath = AppFace.Text };
        tab.Render(new LiveSessionState { Mode = LiveSessionMode.PolarAlign }, new RectF32(0f, 0f, w, h), SystemTimeProvider.Instance);

        var button = Button(tab.GetRegisteredRegions(), action, r => (r.Result, r.X, r.Y, r.Width, r.Height));
        ShouldBeRoundedAndEdged(ReadButton(renderer, w, button), $"polar setup {action}");
    }

    private static (RGBAColor32 Corner, RGBAColor32[] TopEdge, RGBAColor32 Inside) Paint(float radius, bool edged)
    {
        var style = new FormRowLayout.StepperStyle(
            Fill, new RGBAColor32(0xff, 0xff, 0xff, 0xff),
            new RGBAColor32(0x33, 0x33, 0x33, 0xff), new RGBAColor32(0x80, 0x80, 0x80, 0xff),
            12f, 24f,
            ButtonEdge: edged ? GuiTheme.Palette.SeparatorStrong : null, ButtonRadius: radius);
        var tree = FormRowLayout.StepperControl(style,
            "-", "Dec", _ => { }, "+", "Inc", _ => { },
            "5s", 12f, new RGBAColor32(0xff, 0xff, 0xff, 0xff), enabled: true);

        using var renderer = new RgbaImageRenderer(Width, Height);
        new Host(renderer).Paint(tree);

        // The dec button is the first 24 units; its top edge is the first rows, mid-button (clear of the rounded corner).
        return (At(renderer, Width, 0, 0), [At(renderer, Width, 12, 0), At(renderer, Width, 12, 1)], At(renderer, Width, 12, Height / 2 - 6));
    }

    [Fact]
    public void ARoundedEdgedButtonHasASeparatorStrongEdgeAndACornerThatIsNotTheFill()
    {
        var (corner, topEdge, _) = Paint(radius: 6f, edged: true);

        topEdge.ShouldContain(GuiTheme.Palette.SeparatorStrong, "the button's edge is drawn in SeparatorStrong");
        corner.ShouldNotBe(Fill, "the corner is cut by the radius, so it shows what is behind the button, not its fill");
        corner.ShouldNotBe(GuiTheme.Palette.SeparatorStrong, "and the edge is cut with it");
    }

    [Fact]
    public void AStyleThatStatesNoEdgeOrRadiusIsTheSquareUnedgedBlock()
    {
        var (corner, topEdge, _) = Paint(radius: 0f, edged: false);

        corner.ShouldBe(Fill, "no radius: the fill reaches the corner");
        topEdge.ShouldNotContain(GuiTheme.Palette.SeparatorStrong);
        topEdge.All(p => p == Fill).ShouldBeTrue("no edge: the fill runs to the top row");
    }
}
