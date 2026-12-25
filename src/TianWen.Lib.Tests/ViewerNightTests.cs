using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using DIR.Lib;
using SharpAstro.Raster;
using Shouldly;
using TianWen.Lib.Imaging;
using TianWen.UI.Abstractions;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// The viewer's own colours at night: what lies round a picture, and the three that stand for its channels on the toolbar and in the histogram. No screen spending blue
/// is <c>WireframeSweepTests.NoScreenSpendsBlueAtNight</c>'s to ask and <c>ViewerNightGpuTests</c>'; these hold what the colours were chosen for.
/// </summary>
[Collection(ThemeCollection.Name)]
public class ViewerNightTests
{
    private static void InTheTheme(UiThemeState state, Action check)
    {
        try
        {
            GuiTheme.Apply(state, desktopIsDark: true);
            check();
        }
        finally
        {
            GuiTheme.Apply(UiThemeState.Dark, desktopIsDark: true);
        }
    }

    private static RGBAColor32[] Three(ViewerTheme.ChannelColors colors) => [colors.Red, colors.Green, colors.Blue];

    private static double ClosestTwo(IReadOnlyList<RGBAColor32> colors)
        => colors.SelectMany((a, i) => colors.Skip(i + 1).Select(b => ColorDistance.Between(a, b))).Min();

    [Fact]
    public void WhatLiesRoundAPictureIsBlackAtNightAndTheHostsByDay()
    {
        var stated = new RGBAColor32(0x12, 0x12, 0x18, 0xff);
        foreach (var day in new[] { UiThemeState.Dark, UiThemeState.Light })
        {
            InTheTheme(day, () => ViewerTheme.Ground(stated).ShouldBe(stated, $"{day}"));
        }

        InTheTheme(UiThemeState.Night, () => ViewerTheme.Ground(stated).ShouldBe(new RGBAColor32(0x00, 0x00, 0x00, 0xff)));
    }

    /// <summary>On a button and in the histogram alike: which channel is which is told by the hue, without blue, and each is seen on what it stands on.</summary>
    [Fact]
    public void TheChannelsAreToldApartAtNight()
        => InTheTheme(UiThemeState.Night, static () =>
        {
            var channels = Three(ViewerTheme.ChannelMarks);
            Three(ViewerTheme.HistogramCurves).ShouldBe(channels, "a channel has one colour at night");
            channels.ShouldAllBe(static c => c.Blue == 0);
            ClosestTwo(channels).ShouldBeGreaterThan(27);

            // In the one hue of the night, each with its own light, red and blue are the same colour: what this set is instead of.
            ClosestTwo([.. Three(ViewerTheme.DayChannelMarks).Select(GuiTheme.InHueAtNight)]).ShouldBeLessThan(5);

        });

    /// <summary>
    /// The toolbar draws them as they are. A mark that is not seen on its button, at rest and lit, is moved toward the theme's ink there (<c>GuiTheme.SeenOn</c>), which at
    /// night takes a red and a green that are too dark for it to two oranges.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task TheToolbarsMarksAreInTheseColoursAndNotMovedTowardOrange()
    {
        var document = await ViewerInfoPanelCollapseTests.NewColourDocumentAsync(TestContext.Current.CancellationToken);
        InTheTheme(UiThemeState.Night, () =>
        {
            using var renderer = new RgbaImageRenderer(1280, 400);
            var viewer = new SweepViewer(renderer, 1f) { Offer = ToolbarOffer.FileViewer };
            viewer.UploadChannelTexture(ReadOnlySpan<float>.Empty, 0, 8, 6);
            viewer.Render(document, new ViewerState { StretchMode = StretchMode.None });

            var toolbar = renderer.Surface.Pixels.AsSpan(0, (int)viewer.ToolbarRect.Height * 1280 * 4).ToArray();
            foreach (var channel in Three(ViewerTheme.ChannelMarks))
            {
                Enumerable.Range(0, toolbar.Length / 4).Count(i => toolbar[4 * i] == channel.Red && toolbar[(4 * i) + 1] == channel.Green && toolbar[(4 * i) + 2] == channel.Blue)
                    .ShouldBeGreaterThan(30, $"{channel}");
            }
        });
    }

    /// <summary>The dials keep red, green and blue: there the hue is what the dial is, and nothing else beside them says it as fast.</summary>
    [Fact]
    public void TheWhiteBalanceDialsAreTheSameInEveryTheme()
    {
        var byDay = ViewerTheme.WhiteBalanceDials;
        InTheTheme(UiThemeState.Night, () => ViewerTheme.WhiteBalanceDials.ShouldBe(byDay));
    }
}
