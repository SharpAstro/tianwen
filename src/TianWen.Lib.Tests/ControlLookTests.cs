using System;
using System.Collections.Generic;
using System.Linq;
using Console.Lib;
using DIR.Lib;
using SharpAstro.Raster;
using Shouldly;
using TianWen.UI.Abstractions;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// The edge that says at night what is chosen (<see cref="GuiTheme.Chosen"/>), as a control gets it from <see cref="ControlLookExtensions"/>. It is laid over the
/// control: nothing moves when a choice does, it is as wide on a tree laid out in device pixels as on one in design units, and a press goes through it.
/// </summary>
[Collection(ThemeCollection.Name)]
public class ControlLookTests
{
    private const int Width = 420;
    private const int Height = 80;

    private static ControlLook Resting => new ControlLook(GuiTheme.NeutralButtonBg, GuiTheme.Hover(GuiTheme.NeutralButtonBg), GuiTheme.Palette.BodyText);

    private sealed class Host : PixelWidgetBase<RgbaImage>
    {
        private readonly RgbaImageRenderer _target;

        public Host(RgbaImageRenderer target) : base(target) => _target = target;

        /// <summary>Paints a frame of the tree, which is in design units, or in this surface's pixels.</summary>
        public void Paint(Layout.Node tree, bool inPixels)
        {
            _target.Surface.Clear(GuiTheme.Palette.ContentBg);
            BeginFrame();
            var all = new RectF32(0, 0, Width, Height);
            _ = inPixels ? RenderLayout(tree, all, scale: DesignScale.One) : RenderLayout(tree, all);
        }

        public RGBAColor32 At(int x, int y)
        {
            var i = (y * Width + x) * 4;
            var px = _target.Surface.Pixels;
            return new RGBAColor32(px[i], px[i + 1], px[i + 2], 0xff);
        }

        /// <summary>Where each control takes a press.</summary>
        public List<(string Name, float X, float Y, float W, float H)> Places()
            => [.. GetRegisteredRegions().Select(static r => (Name: (r.Result as HitResult.ButtonHit)?.Action ?? "", r.X, r.Y, r.Width, r.Height))];
    }

    private static void In(UiThemeState theme, Action look)
    {
        try
        {
            GuiTheme.Apply(theme, desktopIsDark: theme != UiThemeState.Light);
            look();
        }
        finally
        {
            GuiTheme.Apply(UiThemeState.Dark, desktopIsDark: true);
        }
    }

    /// <summary>
    /// A row with a control as wide as its word, one of a stated width, and one that takes the rest, all three in
    /// <paramref name="look"/>, and one after them that never changes. <paramref name="unit"/> is the pixels per design unit where the row is laid out in pixels.
    /// </summary>
    private static Layout.Node Row(ControlLook look, float unit = 1f)
        => Layout.Builder.HStack(
                Control("Word", look, unit).HStar().WithEdgeOf(look, unit),
                Control("Fixed", look, unit).WFixed(70f * unit).HStar().WithEdgeOf(look, unit),
                Control("Rest", look, unit).WStar().HFixed(30f * unit).WithEdgeOf(look, unit),
                Control("After", Resting, unit).HStar())
            .WithGap(6f * unit).CrossCenter();

    /// <summary>One control, 70 units wide and as tall as the surface, 10 units from its left: whole pixels at every scale asked for here.</summary>
    private static Layout.Node Alone(ControlLook look, float unit = 1f, Action? pressed = null)
        => Layout.Builder.HStack(
            Layout.Builder.Spacer().WFixed(10f * unit),
            Control("Alone", look, unit, pressed).WFixed(70f * unit).HStar().WithEdgeOf(look, unit));

    private static Layout.Node Control(string word, ControlLook look, float unit, Action? pressed = null)
        => Layout.Builder.Text(word, 14f * unit, look.Ink, TextAlign.Center, TextAlign.Center)
            .PadX(8f * unit).Bg(look.Fill).BgHover(look.Lit).Clickable(new HitResult.ButtonHit(word), _ => pressed?.Invoke());

    [Theory]
    [InlineData(1f, false)]
    [InlineData(1.5f, false)]
    [InlineData(1.5f, true)]
    public void NothingMovesWhenAChoiceDoes(float dpi, bool inPixels) => In(UiThemeState.Night, () =>
    {
        using var renderer = new RgbaImageRenderer(Width, Height);
        var host = new Host(renderer) { DpiScale = dpi, FontPath = AppFace.Text };
        var unit = inPixels ? dpi : 1f;

        host.Paint(Row(Resting, unit), inPixels);
        var resting = host.Places();
        host.Paint(Row(GuiTheme.Chosen, unit), inPixels);

        resting.Select(static p => p.Name).ShouldBe(["Word", "Fixed", "Rest", "After"], "premise: every control is on the surface");
        host.Places().ShouldBe(resting);
    });

    /// <summary>A row reads the same of a control with an edge round it: the room it asks for before itself in a row that wraps, and the width under which it goes.</summary>
    [Fact]
    public void ARowReadsTheSameOfAControlWithItsEdge() => In(UiThemeState.Night, () =>
    {
        using var renderer = new RgbaImageRenderer(Width, Height);
        var host = new Host(renderer) { DpiScale = 1f, FontPath = AppFace.Text };

        foreach (var look in new[] { Resting, GuiTheme.Chosen })
        {
            host.Paint(Layout.Builder.WrapH(Control("Before", look, 1f).WithEdgeOf(look), Control("Apart", look, 1f).WithLeadingGap(20f).WithEdgeOf(look)).WithGap(6f), inPixels: false);
            var (before, apart) = (host.Places()[0], host.Places()[1]);
            (apart.X - before.X - before.W).ShouldBeGreaterThan(20f, "the row's gap and the control's own");

            host.Paint(Layout.Builder.HStack(Control("Goes", look, 1f).WStar().CollapseBelow(60f).WithEdgeOf(look), Control("Stays", Resting, 1f).WFixed(Width - 40f)), inPixels: false);
            host.Places().Select(static p => p.Name).ShouldBe(["Stays"], "40 units are left for the other, which goes under 60");
        }
    });

    [Theory]
    [InlineData(1f, false, 2)]
    [InlineData(1.5f, false, 3)]
    [InlineData(1.5f, true, 3)]
    [InlineData(2f, true, 4)]
    public void TheEdgeIsTwoUnitsWideOnEveryKindOfSurface(float dpi, bool inPixels, int pixels) => In(UiThemeState.Night, () =>
    {
        using var renderer = new RgbaImageRenderer(Width, Height);
        var host = new Host(renderer) { DpiScale = dpi, FontPath = AppFace.Text };
        var look = GuiTheme.Chosen;

        host.Paint(Alone(look, inPixels ? dpi : 1f), inPixels);

        var (left, right, middle) = ((int)(10f * dpi), (int)(80f * dpi) - 1, Height / 2);
        host.At(left - 1, middle).ShouldBe(GuiTheme.Palette.ContentBg, "outside it");
        for (var i = 0; i < pixels; i++)
        {
            host.At(left + i, middle).ShouldBe(GuiTheme.Palette.Accent, $"the left side, pixel {i}");
            host.At(right - i, middle).ShouldBe(GuiTheme.Palette.Accent, $"the right side, pixel {i}");
            host.At(left + pixels + 1, i).ShouldBe(GuiTheme.Palette.Accent, $"the upper side, pixel {i}");
            host.At(left + pixels + 1, Height - 1 - i).ShouldBe(GuiTheme.Palette.Accent, $"the lower side, pixel {i}");
        }

        host.At(left + pixels, middle).ShouldBe(look.Fill, "inside the left side");
        host.At(right - pixels, middle).ShouldBe(look.Fill, "inside the right side");
        host.At(left + pixels + 1, pixels).ShouldBe(look.Fill, "inside the upper side");
    });

    /// <summary>The edge goes round the corners the control has: over a round one a square edge would stand out, and leave the control's own corner bare inside it.</summary>
    [Theory]
    [InlineData(0f)]
    [InlineData(8f)]
    public void TheEdgeGoesRoundTheControlsOwnCorners(float corners) => In(UiThemeState.Night, () =>
    {
        using var renderer = new RgbaImageRenderer(Width, Height);
        var host = new Host(renderer) { DpiScale = 1f, FontPath = AppFace.Text };

        host.Paint(Layout.Builder.HStack(Control("Corner", GuiTheme.Chosen, 1f).WFixed(70f).HStar().Radius(corners).WithEdgeOf(GuiTheme.Chosen)), inPixels: false);

        host.At(0, 0).ShouldBe(corners > 0f ? GuiTheme.Palette.ContentBg : GuiTheme.Palette.Accent, "the corner itself");
        host.At(0, Height / 2).ShouldBe(GuiTheme.Palette.Accent, "the left side");
        host.At(35, 0).ShouldBe(GuiTheme.Palette.Accent, "the upper side");
    });

    [Fact]
    public void APressGoesThroughTheEdge() => In(UiThemeState.Night, () =>
    {
        using var renderer = new RgbaImageRenderer(Width, Height);
        var host = new Host(renderer) { FontPath = AppFace.Text };
        var presses = 0;
        host.Paint(Alone(GuiTheme.Chosen, pressed: () => presses++), inPixels: false);

        var router = new InputRouter(host.Ui, new BackgroundTaskTracker(), static () => { }) { Widgets = () => [host] };
        Press(11f, 40f);
        presses.ShouldBe(1, "on the edge");
        Press(45f, 40f);
        presses.ShouldBe(2, "inside it");

        void Press(float x, float y)
        {
            router.Handle(new InputEvent.MouseDown(x, y));
            router.Handle(new InputEvent.MouseUp(x, y));
        }
    });

    /// <summary>A border costs a column either side on a cell grid, so there the ink alone says it, and a control is where it was.</summary>
    [Fact]
    public void ACellGridDrawsNoEdge() => In(UiThemeState.Night, () =>
    {
        var bounds = new Rect<int>(0, 0, 60, 2);
        var resting = Layout.Engine.Arrange(Row(Resting), bounds, CellMeasureContext.PixelAuthored);
        var chosen = Layout.Engine.Arrange(Row(GuiTheme.Chosen), bounds, CellMeasureContext.PixelAuthored);

        chosen.Count(static n => n.Node.BorderStyle is not null).ShouldBe(0);
        Pressable(chosen).ShouldBe(Pressable(resting));

        static List<Rect<int>> Pressable(IEnumerable<Layout.ArrangedNode<int>> nodes)
            => [.. nodes.Where(static n => n.Node.Hit is not null).Select(static n => n.Bounds)];
    });

    /// <summary>By day the fill says it, so the control is handed back as it came: no layer more in every row of the app.</summary>
    [Theory]
    [InlineData(UiThemeState.Light)]
    [InlineData(UiThemeState.Dark)]
    public void ByDayAControlIsItself(UiThemeState theme) => In(theme, () =>
    {
        Layout.Node control = Layout.Builder.Text("Word", 14f, GuiTheme.Chosen.Ink);

        control.WithEdgeOf(GuiTheme.Chosen).ShouldBeSameAs(control);
        GuiTheme.Chosen.InGroup(Resting.Fill, Resting.Ink, Resting.Lit).SelectedEdge.ShouldBeNull();
        GuiTheme.ChosenOr(Resting).ShouldBe(Resting);
        GuiTheme.ValueButtonOr(Resting).ShouldBe(Resting);
    });

    [Fact]
    public void AGroupsChosenSegmentTakesTheWholeLook() => In(UiThemeState.Night, () =>
    {
        var look = GuiTheme.Chosen;

        var inUnits = look.InGroup(Resting.Fill, Resting.Ink, Resting.Lit);
        (inUnits.SelectedFill, inUnits.SelectedContent, inUnits.SelectedEdgeWidth).ShouldBe((look.Fill, look.Ink, 2f));
        inUnits.SelectedEdge.ShouldBe(look.Edge);
        inUnits.UnselectedFill.ShouldBe(Resting.Fill);
        (inUnits.UnselectedContent, inUnits.HoverFill).ShouldBe((Resting.Ink, Resting.Lit));

        look.InGroup(Resting.Fill, Resting.Ink, Resting.Lit, scale: 1.5f).SelectedEdgeWidth.ShouldBe(3f, "a tree in device pixels");
        GuiTheme.ChosenOr(Resting).ShouldBe(look);
    });

    /// <summary>
    /// A button that shows a value and changes it is no choice: at night it stands as the buttons round it do, told from what is chosen by a thinner edge and by
    /// its words, which are the body's.
    /// </summary>
    [Fact]
    public void AValuesButtonIsReadAndIsNotTakenForAChoiceAtNight() => In(UiThemeState.Night, () =>
    {
        var palette = GuiTheme.Palette;
        var look = GuiTheme.ValueButtonOr(GuiTheme.Chosen);

        RGBAColor32.ContrastRatio(look.Ink, look.Fill).ShouldBeGreaterThanOrEqualTo((float)GuiTheme.WordContrast);
        RGBAColor32.ContrastRatio(look.Ink, look.Lit).ShouldBeGreaterThanOrEqualTo((float)GuiTheme.WordContrast);
        var edge = look.Edge.ShouldNotBeNull();
        foreach (var ground in new[] { palette.ContentBg, palette.PanelBg, palette.HeaderBg })
        {
            RGBAColor32.ContrastRatio(edge, ground).ShouldBeGreaterThanOrEqualTo(3f, $"the edge on {ground}");
        }

        look.EdgeWidth.ShouldBeLessThan(GuiTheme.Chosen.EdgeWidth);
        look.Ink.ShouldNotBe(GuiTheme.Chosen.Ink);
    });

    /// <summary>A word with a colour of its own keeps it by day where it is read, and says what the edge says at night.</summary>
    [Theory]
    [InlineData(UiThemeState.Light)]
    [InlineData(UiThemeState.Dark)]
    [InlineData(UiThemeState.Night)]
    public void AWordInsideTheEdgeTakesTheEdgesColour(UiThemeState theme) => In(theme, () =>
    {
        var look = GuiTheme.Chosen;
        var lesser = GuiTheme.Palette.DimText;

        look.InkFor(lesser).ShouldBe(theme is UiThemeState.Night ? GuiTheme.Palette.Accent : GuiTheme.ReadableInk(look.Fill, lesser));
        Resting.InkFor(lesser).ShouldBe(GuiTheme.ReadableInk(Resting.Fill, lesser), "where there is no edge a colour of its own is kept as far as it is read");
    });

    /// <summary>
    /// The object panel's View in Planner and Pin stand on a fill as dark as the panel at night, so its palette gives them an edge; Unpin has a fill that is seen
    /// there. No other palette states one. With it they stand as the engine's buttons in the same row do, so they take the corners of those as well.
    /// </summary>
    [Theory]
    [InlineData(false, new[] { "ObjectInfoViewInPlanner", "ObjectInfoPinToggle" })]
    [InlineData(true, new[] { "ObjectInfoViewInPlanner" })]
    public void TheObjectPanelsButtonsHaveTheEdgeItsPaletteStates(bool pinned, string[] withEdge)
    {
        // Orrery is the engine's Standard button, the neighbour whose corners the other two are to have.
        var actions = new ObjectInfoPanel.PanelActions(ViewInPlanner: static () => { }, TogglePin: static () => { }, IsPinned: pinned, Orrery: static () => { });
        var edge = new RGBAColor32(0xb8, 0x3c, 0x00, 0xff);
        var bare = new ObjectInfoPanel.PanelPalette(
            Background: new RGBAColor32(0x0c, 0x04, 0x00, 0xff), Border: edge, Text: edge, DimText: edge, ButtonText: new RGBAColor32(0xe0, 0x4a, 0x00, 0xff),
            DisabledBg: edge, ViewBg: new RGBAColor32(0x24, 0x0c, 0x00, 0xff), PinBg: new RGBAColor32(0x24, 0x0c, 0x00, 0xff), UnpinBg: edge, Link: edge);

        var (none, square) = Edged(bare);
        none.ShouldBeEmpty();
        var radius = GuiTheme.Metrics.ControlRadius;
        square.ShouldBe([0f, 0f, radius]);
        var (edged, round) = Edged(bare with { ButtonEdge = edge });
        edged.ShouldBe(withEdge);
        round.ShouldBe([radius, radius, radius]);

        (List<string> Edged, List<float> Corners) Edged(ObjectInfoPanel.PanelPalette palette)
        {
            using var renderer = new RgbaImageRenderer(Width, Height);
            var host = new Host(renderer) { FontPath = AppFace.Text };
            host.Paint(ObjectInfoPanel.BuildButtonRow(in actions, in palette).ShouldNotBeNull(), inPixels: false);
            var nodes = new List<Layout.ArrangedNode<float>>();
            host.CollectPaintedNodes(nodes);
            return ([.. nodes
                    .Where(button => nodes.Any(n => n.Node.BorderStyle is { Width: > 0f } style && style.Color == edge && n.Bounds == button.Bounds))
                    .Select(static n => n.Node.Hit).OfType<HitResult.ButtonHit>().Select(static hit => hit.Action)],
                [.. nodes.Where(static n => n.Node.Hit is HitResult.ButtonHit).Select(static n => n.Node.CornerRadius)]);
        }
    }
}
