using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using DIR.Lib;
using SharpAstro.Raster;
using SharpAstro.Png;

namespace TianWen.UI.Abstractions;

/// <summary>
/// What the charts written as a picture share (<see cref="PlanetaryQualityReport"/>, <see cref="ImageHistogramReport"/>): the colours,
/// the words and the file. Such a chart is read outside the app, so it has one look whatever the app's theme is.
/// </summary>
internal static class ReportChart
{
    public static readonly RGBAColor32 Background = new RGBAColor32(0x14, 0x18, 0x22, 0xff);
    public static readonly RGBAColor32 PlotBackground = new RGBAColor32(0x1b, 0x20, 0x2c, 0xff);
    public static readonly RGBAColor32 Grid = new RGBAColor32(0x33, 0x3a, 0x48, 0xff);
    public static readonly RGBAColor32 Ink = new RGBAColor32(0xd8, 0xdc, 0xe4, 0xff);
    public static readonly RGBAColor32 DimInk = new RGBAColor32(0x9a, 0xa2, 0xb0, 0xff);

    public static void Text<TSurface>(Renderer<TSurface> renderer, string text, string fontFamily, float size, RGBAColor32 colour,
        int x, int y, int w, int h, TextAlign horizontal)
    {
        if (string.IsNullOrEmpty(fontFamily) || w <= 0 || h <= 0)
        {
            return;
        }
        renderer.DrawText(text, fontFamily, size, colour, MakeRect(x, y, w, h), horizontal, TextAlign.Center);
    }

    public static void FillRect<TSurface>(Renderer<TSurface> renderer, int x, int y, int w, int h, RGBAColor32 colour)
    {
        if (w > 0 && h > 0)
        {
            renderer.FillRectangle(MakeRect(x, y, w, h), colour);
        }
    }

    // RectInt is (LowerRight, UpperLeft).
    public static RectInt MakeRect(int x, int y, int w, int h) => new RectInt((x + w, y + h), (x, y));

    /// <summary>Draws with <paramref name="draw"/>, which is handed the app's own text face, and writes the picture as a PNG at <paramref name="path"/>.</summary>
    public static async Task WritePngAsync(uint width, uint height, Action<RgbaImageRenderer, string> draw, string path, CancellationToken cancellationToken)
    {
        using var renderer = new RgbaImageRenderer(width, height);
        draw(renderer, BundledFonts.Resolve().Text);
        var png = PngWriter.Encode(renderer.Surface.Pixels, (int)width, (int)height, new PngWriteOptions { Cicp = CicpChunk.Srgb });
        if (Path.GetDirectoryName(Path.GetFullPath(path)) is { } folder)
        {
            Directory.CreateDirectory(folder);
        }
        await File.WriteAllBytesAsync(path, png, cancellationToken).ConfigureAwait(false);
    }
}
