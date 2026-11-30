using System.Linq;
using DIR.Lib;
using Shouldly;
using TianWen.UI.Abstractions;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// DSN-1 v4's stepper: <c>FormRowLayout.StepperControl</c> draws its buttons rounded and edged when the style states a
/// <c>ButtonEdge</c> and a <c>ButtonRadius</c> (the Session tab's and the polar-alignment steppers do), and as the square,
/// unedged blocks every other caller draws when it does not. Read off the painted pixels, so a style whose edge or radius
/// stopped reaching the engine fails here.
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

        RGBAColor32 At(int x, int y)
        {
            var i = (y * Width + x) * 4;
            var px = renderer.Surface.Pixels;
            return new RGBAColor32(px[i], px[i + 1], px[i + 2], 255);
        }

        // The dec button is the first 24 units; its top edge is the first rows, mid-button (clear of the rounded corner).
        return (At(0, 0), [At(12, 0), At(12, 1)], At(12, Height / 2 - 6));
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
