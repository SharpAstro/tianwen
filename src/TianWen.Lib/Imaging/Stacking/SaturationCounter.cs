using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using TianWen.Lib.Imaging.Calibration;

namespace TianWen.Lib.Imaging.Stacking;

/// <summary>
/// Counts, per master pixel, how many lights had that spot saturated at the ADC ceiling (#1991). Registration and
/// rejection smear a star that was clipped in every sub to a peak well under the master's own, so SPCC's peak gate
/// cannot see it; this count can.
///
/// <para><b>Beside the strategies rather than inside each.</b> The five integration strategies
/// calibrate, demosaic and warp in five different shapes (a tile re-read, a staged canvas, a drizzle deposit), and the
/// ceiling has to be judged on the RAW photosite before any of them runs. So each light's clipped photosites are noted
/// while it is measured, which has the raw frame in its hands (<see cref="NoteOf"/>), and carried through the SAME
/// source-to-canvas transform every strategy uses (<see cref="RawLightSource.TransformToCanvas"/>): that gives all of
/// them one answer, linear in frames, with nothing for a parallel strip to disagree about. Until 2027 every light was
/// read once more for it. One with too many of them to note still is.</para>
///
/// <para><b>Geometry.</b> A clipped photosite lands on the canvas pixel its centre maps to, and the pixel inherits the
/// mark across the demosaic's one-pixel footprint (a debayered pixel is built from its neighbours; a drizzle deposit
/// spreads over its drop), so the mark is that pixel and its eight neighbours. A frame counts once per master pixel
/// however many of its photosites reach it, so a count never exceeds the frame count.</para>
/// </summary>
internal static class SaturationCounter
{
    /// <summary>The photosites of one light that were at its ceiling.</summary>
    /// <param name="At">Each by its number in the light, row by row.</param>
    /// <param name="Width">The light's width.</param>
    /// <param name="Height">The light's height.</param>
    internal sealed record Noted(int[] At, int Width, int Height);

    /// <summary>Every light's note is kept to the end of the run, so one with more than one in so many of its photosites at the ceiling gets none, and is read again.</summary>
    internal const int NotedUpToOneIn = 256;

    /// <summary>The photosites of <paramref name="raw"/> at its ceiling, none for one that states no ceiling or is no raw frame; null where they are too many to keep a note of.</summary>
    internal static Noted? NoteOf(Image raw)
    {
        if (CeilingOf(raw) is not { } ceiling || raw.ChannelCount != 1)
        {
            return new Noted([], raw.Width, raw.Height);
        }
        return PhotositesAt(raw.GetChannelArray(0), ceiling, atMost: raw.Width * raw.Height / NotedUpToOneIn) is { } at ? new Noted([.. at], raw.Width, raw.Height) : null;
    }

    /// <summary>
    /// The count image on the canvas, or null when no light had a clipped photosite (nothing is then written).
    /// </summary>
    /// <param name="sources">The lights, and where each lies.</param>
    /// <param name="noted">What was noted of them, by path; a light it does not hold is read, at most <paramref name="atOnce"/> of them at a time.</param>
    /// <param name="canvasWidth">The canvas's width.</param>
    /// <param name="canvasHeight">The canvas's height.</param>
    /// <param name="atOnce">How many are read at once, which no count depends on.</param>
    /// <param name="logger">The log.</param>
    /// <param name="ct">Cancellation.</param>
    public static async Task<Image?> CountAsync(
        IReadOnlyList<RawLightSource> sources, IReadOnlyDictionary<string, Noted>? noted, int canvasWidth, int canvasHeight, int atOnce, ILogger logger, CancellationToken ct)
    {
        if (canvasWidth <= 0 || canvasHeight <= 0)
        {
            return null;
        }

        int[]? counts = null;
        int[]? lastBy = null;
        var clippedFrames = 0;
        var readAgain = sources.Count(source => noted is null || !noted.ContainsKey(source.Path));
        await foreach (var clipped in SideBySide.SelectAsync(sources, atOnce, (source, stop) => ClippedOfAsync(source, noted, logger, stop), ct))
        {
            if (clipped.Count > 0)
            {
                counts ??= new int[canvasWidth * canvasHeight];
                lastBy ??= new int[canvasWidth * canvasHeight];
                CountFrame(clipped, ++clippedFrames, canvasWidth, canvasHeight, lastBy, counts);
            }
        }

        if (counts is null)
        {
            return null;
        }

        var plane = new float[canvasHeight, canvasWidth];
        var maxCount = 1;
        for (var y = 0; y < canvasHeight; y++)
        {
            for (var x = 0; x < canvasWidth; x++)
            {
                var c = counts[(y * canvasWidth) + x];
                plane[y, x] = c;
                if (c > maxCount)
                {
                    maxCount = c;
                }
            }
        }
        logger.LogInformation("  [saturation] {Frames}/{Total} lights have photosites at the ADC ceiling; peak count {Peak}{Again}",
            clippedFrames, sources.Count, maxCount, readAgain > 0 ? $"; {readAgain} read again for it" : "");
        return new Image([plane], BitDepth.Float32, maxCount, 0f, 0f, new ImageMeta { SensorType = SensorType.Monochrome });
    }

    /// <summary>A container-derived threshold is this fraction of the container's full scale: N.I.N.A. and SharpCap
    /// left-align a 14-bit ADC into the 16-bit container (clip 65532; 12-bit 65520; 10-bit 65472) and write no
    /// <c>SATURATE</c> card, so the container's own maximum is never reached. 0.999 (65469 of 65535) admits all of them.</summary>
    internal const float ContainerCeilingFraction = 0.999f;

    /// <summary>The level at or above which a photosite counts as clipped, from what the raw frame states: its declared
    /// full scale exactly, else just under its container's (see <see cref="ContainerCeilingFraction"/>).</summary>
    internal static float? CeilingOf(Image raw)
        => raw.ImageMeta.SensorFullScaleAdu is { } declared and > 0
            ? declared
            : raw.BitDepth.UnsignedFullScale is { } container ? container * ContainerCeilingFraction : null;

    /// <summary>Where on the canvas one light's clipped photosites land; none for a light that cannot be read, states no ceiling or is no raw frame.</summary>
    internal static async Task<List<(int X, int Y)>> ClippedOfAsync(RawLightSource source, IReadOnlyDictionary<string, Noted>? noted, ILogger logger, CancellationToken ct)
    {
        if (noted is not null && noted.TryGetValue(source.Path, out var known))
        {
            return OnCanvas(known.At, known.Width, source.Bent ?? LightPatches.InOnePiece(known.Width, known.Height, source.TransformToCanvas));
        }
        Image? raw;
        try
        {
            // Pooled: the frame is this method's alone and is given back below.
            raw = await FrameInfo.ReadInAPlaceAsync(() => Image.TryReadFitsFile(source.Path, out var read, out _, pooled: true) ? read : null, ct);
            if (raw is null)
            {
                return [];
            }
        }
        catch (IOException ex)
        {
            logger.LogDebug(ex, "  [saturation] could not read {Path}", source.Path);
            return [];
        }

        try
        {
            // What the RAW frame states, never the observed peak of a calibrated one.
            return CeilingOf(raw) is { } limit && raw.ChannelCount == 1
                ? ClippedOn(raw.GetChannelArray(0), limit, source.Bent ?? LightPatches.InOnePiece(raw.Width, raw.Height, source.TransformToCanvas)) : [];
        }
        finally
        {
            raw.Release();
        }
    }

    /// <summary>The canvas pixels that the centres of <paramref name="plane"/>'s photosites at or above <paramref name="ceiling"/> map to.</summary>
    internal static List<(int X, int Y)> ClippedOn(float[,] plane, float ceiling, LightPatches place)
        => OnCanvas(PhotositesAt(plane, ceiling, plane.Length) ?? [], plane.GetLength(1), place);

    /// <summary>The canvas pixels that the centres of the photosites <paramref name="at"/> map to, each given by its number in a light of <paramref name="width"/>.</summary>
    private static List<(int X, int Y)> OnCanvas(IReadOnlyList<int> at, int width, LightPatches place)
    {
        var clipped = new List<(int X, int Y)>(at.Count);
        foreach (var number in at)
        {
            var (y, x) = Math.DivRem(number, width);
            var p = Vector2.Transform(new Vector2(x, y), place.Of(x, y).ToCanvas);
            clipped.Add(((int)MathF.Round(p.X), (int)MathF.Round(p.Y)));
        }
        return clipped;
    }

    /// <summary>The photosites of <paramref name="plane"/> at or above <paramref name="ceiling"/>, each by its number, row by row; null where there are more than <paramref name="atMost"/>.</summary>
    private static List<int>? PhotositesAt(float[,] plane, float ceiling, int atMost)
    {
        var clipped = new List<int>();
        var width = plane.GetLength(1);
        var limit = new Vector<float>(ceiling);
        for (var y = 0; y < plane.GetLength(0); y++)
        {
            var row = MemoryMarshal.CreateReadOnlySpan(ref plane[y, 0], width);
            for (var x = 0; x < width;)
            {
                // Nearly every photosite is far below the ceiling, so whole lanes of them are passed over.
                if (x <= width - Vector<float>.Count && Vector.LessThanAll(new Vector<float>(row[x..]), limit))
                {
                    x += Vector<float>.Count;
                    continue;
                }
                if (!(row[x] < ceiling))
                {
                    clipped.Add((y * width) + x);
                }
                x++;
            }
            if (clipped.Count > atMost)
            {
                return null;
            }
        }
        return clipped;
    }

    /// <summary>
    /// Adds one frame to <paramref name="counts"/>: 1 on every canvas pixel that is one of <paramref name="clipped"/> or beside one, however many of them reach it.
    /// <paramref name="lastBy"/> holds the frame that counted last on each pixel, as its <paramref name="number"/> from 1.
    /// </summary>
    internal static void CountFrame(List<(int X, int Y)> clipped, int number, int canvasWidth, int canvasHeight, int[] lastBy, int[] counts)
    {
        foreach (var (cx, cy) in clipped)
        {
            for (var y = Math.Max(0, cy - 1); y <= Math.Min(canvasHeight - 1, cy + 1); y++)
            {
                for (var x = Math.Max(0, cx - 1); x <= Math.Min(canvasWidth - 1, cx + 1); x++)
                {
                    var at = (y * canvasWidth) + x;
                    if (lastBy[at] != number)
                    {
                        lastBy[at] = number;
                        counts[at]++;
                    }
                }
            }
        }
    }
}
