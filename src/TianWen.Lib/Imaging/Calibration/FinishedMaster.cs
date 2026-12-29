using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace TianWen.Lib.Imaging.Calibration;

/// <summary>
/// A finished calibration master of another program (<see cref="FrameInfo.IsMaster"/>), read so that it goes onto raw frames as one we built:
/// the one loader of the dataset bake (<c>MasterCache</c>) and <c>tianwen stack</c> (#682).
/// </summary>
/// <remarks>
/// <para>The frame already IS the master, so nothing is combined. What differs from ours is its scale, by kind. Astro Pixel Processor (APP)
/// stores a master from 0 to 1 since its version 1.083, and in the raw frames' own numbers before:</para>
/// <list type="bullet">
/// <item><b>Dark, dark flat and bias</b> are subtracted (<c>light - dark</c>), so they must be in the raw frames' numbers. One whose peak is at
/// or below <see cref="NormalizedMaxThreshold"/> is brought back by the raw frames' full scale; any other is taken as it is. With no full scale known
/// it is left out rather than subtracted wrongly: a dark of 0 to 1 would take nothing off.</item>
/// <item><b>Flat</b> is divided by (<c>light / flat</c>), so its scale is no matter, but the <see cref="Calibrator"/> wants a mean near 1: it goes
/// through the raw flat builder's own normalisation, colour by colour, and its repair of what lay on the sensor (<see cref="FlatDefects"/>), as far
/// as a flat without its frames can show it.</item>
/// </list>
/// </remarks>
public static class FinishedMaster
{
    /// <summary>A master to subtract whose maximum is at or below this is stored from 0 to 1 and not in the raw frames' numbers (a real dark or
    /// bias tops out in the hundreds or more).</summary>
    private const float NormalizedMaxThreshold = 1.5f;

    /// <summary>
    /// <paramref name="file"/> as it lies on <paramref name="onto"/>, a raw frame of its camera and size: with that frame's colour pattern, whatever its
    /// own card says. APP repeats the pattern a capture program stated and drops the offset stated beside it, so three of the owner's flats say GBRG over
    /// an RGGB sensor (2026-12-29), and read as they say, red and blue are each evened out against a green.
    /// </summary>
    /// <remarks>The rows need nothing: of 51 of APP's flats held against raw ones of their camera, every one lay as they do, most without a
    /// <c>ROWORDER</c> card.</remarks>
    public static FrameInfo On(FrameInfo file, FrameInfo onto)
        => file with { Meta = file.Meta with { BayerOffsetX = onto.Meta.BayerOffsetX, BayerOffsetY = onto.Meta.BayerOffsetY } };

    /// <summary>
    /// The master in <paramref name="file"/>, ready for a <see cref="Calibrator"/>; null, with the reason in the log, where it cannot be read or
    /// its scale cannot be told. The range it comes to is logged too, so what it is measured in can be seen.
    /// </summary>
    /// <param name="file">The master's file. Its kind and its colour pattern are this record's and not the file's own cards', which may say
    /// others (a person's word; <see cref="On"/>).</param>
    /// <param name="rawFullScale">The full scale of the raw frames it goes onto, or null where they have none (they are stored as fractions).</param>
    /// <param name="logger">Where the outcome is said.</param>
    /// <param name="copies">How many copies of this one master were found, for the log.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    public static async Task<Image?> LoadAsync(FrameInfo file, float? rawFullScale, ILogger? logger, int copies = 1, CancellationToken cancellationToken = default)
    {
        var name = Path.GetFileName(file.Path);
        var master = await Task.Run(() => Image.TryReadFitsFile(file.ReadPath, out var read) ? read : null, cancellationToken);
        if (master is null)
        {
            logger?.LogWarning("  master {File} could not be read, skipped.", name);
            return null;
        }

        if (file.FrameType is FrameType.Flat)
        {
            // As floats, whatever the file stores: the 16-bit numbers of APP's older flats would hold nothing of a mean of 1.
            var flat = Relabelled(master, file, 1f, BitDepth.Float32);
            MasterFrameBuilder.NormalizeFlatInPlace(flat);
            MasterFrameBuilder.RepairFlatInPlace(flat, frames: [], logger);
            logger?.LogInformation("  master {File} loaded directly (foreign flat master, normalised to mean~1, {Count} copy/copies)", name, copies);
            return flat;
        }

        if (master.MaxValue <= NormalizedMaxThreshold)
        {
            if (rawFullScale is not { } scale)
            {
                logger?.LogWarning(
                    "  master {File} is normalised to [0,1] (max={Max:F3}) but the lights' ADU full-scale is unknown (float light?); skipped (can't reconcile scale for subtraction).",
                    name, master.MaxValue);
                master.Release();
                return null;
            }

            var rescaled = Relabelled(master, file, scale, BitDepth.Float32);
            logger?.LogInformation(
                "  master {File} loaded directly (foreign {Type} master, normalised -> rescaled x{Scale:F0} to ADU, range [{Min:F1}, {Max:F1}], {Count} copy/copies)",
                name, file.FrameType, scale, rescaled.MinValue, rescaled.MaxValue, copies);
            return rescaled;
        }

        logger?.LogInformation(
            "  master {File} loaded directly (foreign {Type} master, raw ADU, range [{Min:F1}, {Max:F1}], {Count} copy/copies)",
            name, file.FrameType, master.MinValue, master.MaxValue, copies);
        return Relabelled(master, file, 1f, master.BitDepth);
    }

    // The planes of the master just read, which are ours to write in (no camera buffer is behind them), times the scale, under labels that
    // follow them; its kind and its colour pattern are the caller's record's.
    private static Image Relabelled(Image master, FrameInfo file, float scale, BitDepth depth)
    {
        var data = new float[master.ChannelCount][,];
        for (var c = 0; c < data.Length; c++)
        {
            data[c] = master.GetChannelArray(c);
            if (scale == 1f)
            {
                continue;
            }

            var span = MemoryMarshal.CreateSpan(ref data[c][0, 0], data[c].Length);
            for (var i = 0; i < span.Length; i++)
            {
                span[i] *= scale;
            }
        }

        return new Image(data, depth, master.MaxValue * scale, master.MinValue * scale, master.Pedestal,
            master.ImageMeta with { FrameType = file.FrameType, BayerOffsetX = file.Meta.BayerOffsetX, BayerOffsetY = file.Meta.BayerOffsetY });
    }
}
