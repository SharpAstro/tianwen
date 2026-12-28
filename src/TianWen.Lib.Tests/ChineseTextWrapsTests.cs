using System;
using System.Collections.Generic;
using System.Linq;
using DIR.Lib;
using SharpAstro.Raster;
using Shouldly;
using TianWen.Lib.Sequencing;
using TianWen.UI.Abstractions;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// #3018: a long Chinese message in the Notifications tab wraps between its characters and shows all of them, at a narrow
/// and a wide width. Read off the painted tree and measured by <see cref="FullWidthRenderer"/>, so it needs no Chinese face.
/// </summary>
// The tab reads GuiTheme's palette, which the theme tests change (process-wide).
[Collection(ThemeCollection.Name)]
public class ChineseTextWrapsTests
{
    private const string Message =
        "望远镜已经停在安全位置，导星相机失去连接，程序正在重新打开设备并等待它回应。如果五分钟内仍然没有回应，本次拍摄将会结束，请检查电缆和电源，然后再开始新的拍摄。";

    // A path is one run with no place a Chinese line would break at, and longer than a narrow row.
    private const string WithAPath = "拍摄的文件已经保存在 D:/Astro-Pics/2026-12-28/NGC2023/Light_300s_gain100_0001.fits 这个位置，请检查。";

    private static readonly DateTimeOffset Instant = new DateTimeOffset(2026, 12, 28, 20, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(420, 1f, Message, true)]
    [InlineData(420, 1.5f, Message, true)]
    [InlineData(1400, 1f, Message, false)]
    [InlineData(420, 1.5f, WithAPath, true)]
    public void ALongChineseNotificationShowsEveryCharacterInsideItsRow(int width, float dpiScale, string message, bool wraps)
    {
        using var renderer = new FullWidthRenderer((uint)width, 1200);
        var app = new GuiAppState();
        app.AppendNotification(Instant, NotificationSeverity.Warning, message);
        var tab = new NotificationsTab<RgbaImage>(renderer) { DpiScale = dpiScale, FontPath = AppFace.Text, Bus = new SignalBus() };

        tab.Render(app, new ViewContexts().Local, new RectF32(0, 0, renderer.Width, renderer.Height));

        var nodes = new List<Layout.ArrangedNode<float>>();
        tab.CollectPaintedNodes(nodes);

        var parts = new List<(string Text, float FontSize, Rect<float> Bounds)>();
        var ancestors = new List<Layout.ArrangedNode<float>>();
        foreach (var node in nodes)
        {
            while (ancestors.Count > 0 && ancestors[^1].Depth >= node.Depth)
            {
                ancestors.RemoveAt(ancestors.Count - 1);
            }

            if (node.Node is Layout.Node.Leaf { Content: Layout.Content.Text { Value: var value, FontSize: var fontSize } }
                && message.Contains(value, StringComparison.Ordinal))
            {
                var bounds = node.Bounds;
                bounds.X.ShouldBeGreaterThanOrEqualTo(0f, value);
                (bounds.X + bounds.Width).ShouldBeLessThanOrEqualTo(renderer.Width + 0.5f, value);
                (bounds.Y + bounds.Height).ShouldBeLessThanOrEqualTo(renderer.Height + 0.5f, value);
                foreach (var row in ancestors)
                {
                    bounds.X.ShouldBeGreaterThanOrEqualTo(row.Bounds.X - 0.5f, value);
                    (bounds.X + bounds.Width).ShouldBeLessThanOrEqualTo(row.Bounds.X + row.Bounds.Width + 0.5f, value);
                    bounds.Y.ShouldBeGreaterThanOrEqualTo(row.Bounds.Y - 0.5f, value);
                    (bounds.Y + bounds.Height).ShouldBeLessThanOrEqualTo(row.Bounds.Y + row.Bounds.Height + 0.5f, value);
                }

                // A box narrower than its text is what paints an ellipsis.
                renderer.MeasureText(value, AppFace.Text, fontSize * dpiScale).Width
                    .ShouldBeLessThanOrEqualTo(bounds.Width + 0.5f, value);
                parts.Add((value, fontSize, bounds));
            }

            ancestors.Add(node);
        }

        string.Concat(parts.Select(static p => p.Text)).ShouldBe(message);
        var lines = parts.Select(static p => MathF.Round(p.Bounds.Y)).Distinct().Count();
        if (wraps)
        {
            lines.ShouldBeGreaterThan(1, "the message is wider than the row");
        }
        else
        {
            lines.ShouldBe(1, "the message fits its row");
        }
    }

    /// <summary>
    /// The CPU renderer, with each Chinese character and full-width mark one em wide, as a Chinese face draws it. The app's
    /// face has none of them and measures them as nothing, which would leave no line to wrap, and whether a machine has a
    /// Chinese face at all differs.
    /// </summary>
    private sealed class FullWidthRenderer(uint width, uint height) : RgbaImageRenderer(width, height)
    {
        public override (float Width, float Height) MeasureText(ReadOnlySpan<char> text, string fontFamily, float fontSize)
        {
            var width = 0f;
            var rest = new System.Text.StringBuilder(text.Length);
            foreach (var c in text)
            {
                if (c >= 0x3000)
                {
                    width += fontSize;
                }
                else
                {
                    rest.Append(c);
                }
            }

            var other = base.MeasureText(rest.ToString(), fontFamily, fontSize);
            return (width + other.Width, width > 0f ? MathF.Max(other.Height, fontSize) : other.Height);
        }
    }
}
