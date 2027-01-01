using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using DIR.Lib;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TianWen.Lib.Astrometry;
using TianWen.UI.Abstractions;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// The status line says what the picture is and then what was just done. It was cut at the window's edge with nothing to say so, and since what was just done comes
/// last, that is what went: a comparison that went off for want of memory said "Close other" and no more.
/// </summary>
[Collection("Viewer")]
public class ViewerStatusLineTests
{
    private const string Said = "Not enough memory to show the picture from before. Close other programs, then try again.";

    [Theory(Timeout = 120_000)]
    [InlineData(700u, 1f)]
    [InlineData(900u, 1.5f)]
    public async Task ABarTooNarrowForItAllSaysWhatWasJustDoneFirstAndTheWholeOfItOnHover(uint width, float dpi)
    {
        await using var e2e = await StartAsync(width, dpi);
        var clock = new FakeTimeProvider(new DateTimeOffset(2027, 1, 1, 12, 0, 0, TimeSpan.Zero));
        e2e.Host.Router.Clock = clock;

        var (words, bar) = Line(e2e);
        words.ShouldStartWith(Said);
        words.ShouldContain("WCS: solved");
        e2e.Host.HandlePointer(new InputEvent.MouseMove(bar.X + (bar.Width / 2f), bar.Y + (bar.Height / 2f)));
        e2e.Frame();
        clock.Advance(e2e.Host.Router.TooltipDelay);
        e2e.Frame();

        var whole = e2e.Host.Router.Tooltip.ShouldNotBeNull().Text;
        whole.ShouldStartWith("WCS: solved");
        whole.ShouldEndWith(Said);
    }

    [Fact(Timeout = 120_000)]
    public async Task ABarWithRoomForItAllSaysItOnceInItsOrder()
    {
        await using var e2e = await StartAsync(2400, 1f);

        var (words, bar) = Line(e2e);
        words.ShouldStartWith("WCS: solved");
        words.ShouldEndWith(Said);
        e2e.Viewer.PaintedRegions().ShouldNotContain(region => region.Tooltip != null && region.Y >= bar.Y, "it is all there to read");
    }

    private static async Task<ViewerE2E> StartAsync(uint width, float dpi)
    {
        var e2e = ViewerE2E.Start(dpi, width, 700);
        var ct = TestContext.Current.CancellationToken;
        await e2e.OpenAsync(e2e.WriteSolvedFits("solved.fits", 64, 48, new WCS(5.5, -5.4) { CRPix1 = 32, CRPix2 = 24, CD1_1 = -0.001, CD1_2 = 0, CD2_1 = 0, CD2_2 = 0.001 }), ct);
        await e2e.PumpUntilAsync(() => !e2e.Controller.IsMeasuringPicture, "the stars", ct);
        e2e.State.StatusMessage = Said;
        e2e.Frame();
        return e2e;
    }

    private static (string Words, RectF32 Bounds) Line(ViewerE2E e2e)
    {
        var nodes = new List<Layout.ArrangedNode<float>>();
        e2e.Viewer.CollectPaintedNodes(nodes);
        return nodes.Where(static n => n.Node is Layout.Node.Leaf { Content: Layout.Content.Text { Value: var words } } && words.Contains(Said, StringComparison.Ordinal))
            .Select(static n => (((Layout.Content.Text)((Layout.Node.Leaf)n.Node).Content).Value, new RectF32(n.Bounds.X, n.Bounds.Y, n.Bounds.Width, n.Bounds.Height)))
            .ShouldHaveSingleItem();
    }
}
