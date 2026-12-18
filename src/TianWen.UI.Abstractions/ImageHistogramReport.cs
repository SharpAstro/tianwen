using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using DIR.Lib;
using SharpAstro.Raster;
using TianWen.Lib.Imaging;
using static TianWen.UI.Abstractions.ReportChart;

namespace TianWen.UI.Abstractions;

/// <summary>
/// An image's histogram as a picture (<c>tianwen image histogram -o</c>, #514): a panel for each colour, one above the other over the
/// same values, so a colour is told by its name and its place and not by its colour alone.
/// </summary>
public static class ImageHistogramReport
{
    /// <summary>The picture's width, px.</summary>
    public const uint Width = 1200;

    private const int PanelHeight = 260;
    private const float Label = 15f;

    private static readonly RGBAColor32 Red = new RGBAColor32(0xff, 0x7a, 0x7a, 0xff);
    private static readonly RGBAColor32 Green = new RGBAColor32(0x6a, 0xd0, 0x84, 0xff);
    private static readonly RGBAColor32 Blue = new RGBAColor32(0x7f, 0xb4, 0xff, 0xff);

    /// <summary>The picture's height for a view of so many colours, px.</summary>
    public static uint HeightOf(ImageHistogramView view) => (uint)(TitleHeight + (view.Channels.Length * (PanelHeight + PanelGap)) + (int)(Label * 2f));

    private static int TitleHeight => (int)(Label * 2.4f);

    private static int PanelGap => (int)(Label * 4.6f);

    /// <summary>Renders <paramref name="view"/> as a PNG at <paramref name="path"/>, its counts as they are or, with <paramref name="log"/>,
    /// by their logarithm, which shows the stars' few pixels beside the sky's many.</summary>
    public static Task WritePngAsync(ImageHistogramView view, string title, string path, bool log, CancellationToken cancellationToken = default)
        => ReportChart.WritePngAsync(Width, HeightOf(view), (renderer, font) => Render(renderer, view, title, log, font), path, cancellationToken);

    /// <summary>Draws <paramref name="view"/> over the whole of <paramref name="renderer"/>'s surface and gives back each colour's plot.</summary>
    public static IReadOnlyList<RectInt> Render<TSurface>(Renderer<TSurface> renderer, ImageHistogramView view, string title, bool log, string fontFamily)
    {
        var (w, h) = ((int)renderer.Width, (int)renderer.Height);
        FillRect(renderer, 0, 0, w, h, Background);
        var (left, right) = ((int)(Label * 6.4f), (int)(Label * 2.4f));
        var plotWidth = w - left - right;
        // A capture program's file names are long: the title gets smaller until the whole of it fits.
        var titleSize = Label * 1.3f;
        if (!string.IsNullOrEmpty(fontFamily)
            && Layout.Engine.Measure(Layout.Builder.Text(title, titleSize, trim: TextTrim.None), new Layout.Size<float>(float.MaxValue, float.MaxValue),
                new PixelMeasureContext<TSurface>(renderer, fontFamily)).Width is var titleWidth && titleWidth > plotWidth)
        {
            titleSize *= plotWidth / titleWidth;
        }
        Text(renderer, title, fontFamily, titleSize, Ink, left, (int)(Label * 0.7f), plotWidth, (int)(Label * 1.9f), TextAlign.Near);

        var plots = new List<RectInt>(view.Channels.Length);
        var y = TitleHeight + (int)(Label * 2.2f);
        foreach (var channel in view.Channels)
        {
            var plot = MakeRect(left, y, plotWidth, PanelHeight);
            DrawPanel(renderer, view, channel, plot, log, fontFamily);
            plots.Add(plot);
            y += PanelHeight + PanelGap;
        }

        var peakNote = log ? "pixels in each bin, on a logarithmic scale" : "pixels in each bin";
        Text(renderer, string.Create(CultureInfo.InvariantCulture, $"Along: the pixel value, counted up to {Value(view.Top, view)}. Up: {peakNote}."),
            fontFamily, Label, DimInk, left, h - (int)(Label * 2f), plotWidth, (int)(Label * 1.6f), TextAlign.Near);
        return plots;
    }

    /// <summary>A value of the image as the view's axis writes it: enough decimals to tell one bin from the next.</summary>
    public static string Value(double value, ImageHistogramView view)
    {
        var step = (view.To - view.From) / view.BinCount;
        var decimals = step >= 1 ? 0 : Math.Min(7, (int)Math.Ceiling(-Math.Log10(step)));
        return value.ToString("N" + decimals.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
    }

    /// <summary>What a colour's panel, and the verb's line for it, says.</summary>
    public static string Words(ImageHistogramViewChannel channel, ImageHistogramView view)
        => string.Create(CultureInfo.InvariantCulture,
            $"{channel.Name}: median {channel.Median:G5}, MAD {channel.Mad:G3}; {channel.ShareShown:0.0%} of {channel.Counted:N0} pixels shown")
            + (channel.Counted < channel.Pixels
                ? string.Create(CultureInfo.InvariantCulture, $", {channel.Pixels - channel.Counted:N0} more are empty or above {Value(view.Top, view)}")
                : "");

    private static void DrawPanel<TSurface>(Renderer<TSurface> renderer, ImageHistogramView view, ImageHistogramViewChannel channel, RectInt plot, bool log, string fontFamily)
    {
        var (x, y) = (plot.UpperLeft.X, plot.UpperLeft.Y);
        var (pw, ph) = (plot.LowerRight.X - x, plot.LowerRight.Y - y);
        var colour = channel.Name switch { "red" => Red, "green" => Green, "blue" => Blue, _ => Ink };
        FillRect(renderer, x, y, pw, ph, PlotBackground);
        Text(renderer, Words(channel, view), fontFamily, Label, Ink, x, y - (int)(Label * 1.8f), pw, (int)(Label * 1.6f), TextAlign.Near);

        var peak = 1L;
        foreach (var count in channel.Counts)
        {
            peak = Math.Max(peak, count);
        }

        double Share(double count) => log ? Math.Log(1 + count) / Math.Log(1 + peak) : count / peak;
        // The counts' levels: the peak, and below it halves, or every factor of ten on a logarithmic scale.
        var levels = new List<double> { 0, peak };
        if (log)
        {
            // None in the top tenth, where its label would run into the peak's.
            for (var level = 10.0; Share(level) < 0.9; level *= 10)
            {
                levels.Add(level);
            }
        }
        else if (peak >= 4)
        {
            levels.Add(peak / 2);
        }
        foreach (var level in levels)
        {
            var levelY = plot.LowerRight.Y - (float)(Share(level) * ph);
            renderer.DrawLine(x, levelY, plot.LowerRight.X, levelY, Grid, 1);
            Text(renderer, level.ToString("N0", CultureInfo.InvariantCulture), fontFamily, Label * 0.9f, DimInk,
                0, (int)(levelY - (Label * 0.75f)), x - 8, (int)(Label * 1.5f), TextAlign.Far);
        }

        for (var bin = 0; bin < view.BinCount; bin++)
        {
            // Edge to edge, so no gap shows where the bins are not a whole number of pixels wide.
            var (from, to) = ((int)((long)bin * pw / view.BinCount), (int)((long)(bin + 1) * pw / view.BinCount));
            var height = (int)Math.Round(Share(channel.Counts[bin]) * ph);
            FillRect(renderer, x + from, plot.LowerRight.Y - height, Math.Max(1, to - from), height, colour);
        }

        foreach (var tick in Ticks(view.From, view.To))
        {
            var tickX = x + (float)((tick - view.From) / (view.To - view.From) * pw);
            renderer.DrawLine(tickX, plot.LowerRight.Y, tickX, plot.LowerRight.Y + 5, DimInk, 1);
            Text(renderer, Value(tick, view), fontFamily, Label * 0.9f, DimInk, (int)tickX - 60, plot.LowerRight.Y + 7, 120, (int)(Label * 1.5f), TextAlign.Center);
        }
    }

    // Round values inside the range: a step of 1, 2 or 5 times a power of ten that gives about eight of them.
    private static IEnumerable<double> Ticks(double from, double to)
    {
        var rough = (to - from) / 8;
        var power = Math.Pow(10, Math.Floor(Math.Log10(rough)));
        var step = (rough / power) switch { <= 1 => 1, <= 2 => 2, <= 5 => 5, _ => 10 } * power;
        for (var tick = (long)Math.Ceiling(from / step); tick * step <= to; tick++)
        {
            yield return tick * step;
        }
    }
}
