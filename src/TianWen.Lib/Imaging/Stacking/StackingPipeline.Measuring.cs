using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Imaging.Calibration;
using TianWen.Lib.Imaging.Grading;

namespace TianWen.Lib.Imaging.Stacking;

public sealed partial class StackingPipeline
{
    /// <summary>What the lights of a group are measured with (<see cref="MeasureLightAsync"/>). Nothing of it changes while they are.</summary>
    /// <param name="Calibration">What each light is calibrated by, and the photosites that its masters know to be defective.</param>
    /// <param name="VotesOnBadPixels">Whether each light says which photosites stand out in it (<see cref="BadPixelAccumulator.VotesOf"/>).</param>
    /// <param name="Grades">Whether each light is graded (<see cref="LightGrading"/>).</param>
    /// <param name="ReadsColours">Whether each light's colour offsets are read.</param>
    /// <param name="ReadsDemosaiced">Whether what the stack's demosaic leaves of them is read at once: not where that waits for the pick of a strategy, nor where no colours are read.</param>
    /// <param name="ReadsBrightness">Whether it is read how bright each light shows its sky and its stars, colour by colour (<see cref="SharedContrast"/>).</param>
    /// <param name="NotesClipped">Whether the photosites at the ceiling are noted (<see cref="SaturationCounter.NoteOf"/>).</param>
    /// <param name="ManifestEntryOf">A light's entry in the manifest that drives the run, by the light and its data's digest; null where no manifest does.</param>
    private sealed record Measuring(
        GroupCalibration Calibration,
        bool VotesOnBadPixels,
        bool Grades,
        bool ReadsColours,
        bool ReadsDemosaiced,
        bool ReadsBrightness,
        bool NotesClipped,
        Func<FrameInfo, string, ManifestFrame?>? ManifestEntryOf);

    /// <summary>What one light says by itself. It keeps no picture, only what was read off it.</summary>
    /// <param name="Light">The light.</param>
    /// <param name="Stars">Its stars, which the registration needs too.</param>
    /// <param name="Metrics">Their middle size and shape.</param>
    private sealed record LightReading(FrameInfo Light, StarList Stars, FrameMetrics Metrics)
    {
        /// <summary>How many samples were read.</summary>
        public required long Pixels { get; init; }

        /// <summary>What it said of itself as it was calibrated, which the passes that combine the lights need not ask again.</summary>
        public required LightSays Says { get; init; }

        /// <summary>The photosites that stand out in it; null where nobody asks, or it cannot vote.</summary>
        public BadPixelVotes? Votes { get; init; }

        /// <summary>What is darker on it than its darkest sky (<see cref="SensorDroplets.PatchesOn"/>).</summary>
        public required DarkPatches Dark { get; init; }

        /// <summary>Its data's digest, by which the manifest of this run names it; null where it could not be read.</summary>
        public string? DataDigest { get; init; }

        /// <summary>The digest that the manifest which drives the run knows it by, a plate's being its light's; null without one.</summary>
        public string? Digest { get; init; }

        /// <summary>Its entry in that manifest, where that holds its colour offsets: they are taken from there, and not measured.</summary>
        public ManifestFrame? OffsetsFrom { get; init; }

        /// <summary>Its colours' offsets, read on its calibrated mosaic; null where nobody asks, where it has no colours, or where the manifest holds them.</summary>
        public ChannelOffsetsResult? Mosaic { get; init; }

        /// <summary>What the stack's demosaic leaves of them; null where that is not read, or not yet.</summary>
        public DemosaicedReading? Demosaiced { get; init; }

        /// <summary>How bright it shows its sky and its stars, colour by colour; null where nobody asks, or it is no mosaic.</summary>
        public FrameBrightness? Brightness { get; init; }

        /// <summary>Its photosites at the ceiling; null where nobody asks, or they are too many to note.</summary>
        public SaturationCounter.Noted? Clipped { get; init; }

        /// <summary>Its grade; null where nobody asks, or it has none.</summary>
        public LightGrade? Grade { get; init; }
    }

    /// <summary>On what the offsets that a demosaic leaves were read.</summary>
    private enum DemosaicedOn
    {
        /// <summary>On the light itself.</summary>
        TheLight,

        /// <summary>For a plate: on the light it was made from.</summary>
        ThePlatesLight,

        /// <summary>For a plate: on the plate, whose light is gone or says nothing.</summary>
        ThePlate,

        /// <summary>For a plate: on neither.</summary>
        Nothing,
    }

    /// <summary>What the stack's demosaic leaves of one light's colour offsets.</summary>
    private readonly record struct DemosaicedReading(ChannelOffsetsResult? Offsets, DemosaicedOn On);

    /// <summary>
    /// How many lights the measure pass works on at once: one for each of the computer's threads, which every light then has to itself (<see cref="SideBySide.ThreadsForEach"/>). One light alone keeps
    /// only a part of the processor busy, for most of its steps cannot be split.
    /// </summary>
    /// <remarks>
    /// Each one under way holds its picture several times over, so there are never more than fit into half of the memory that is free. It changes no result, only the time:
    /// what adds up over the lights is added in the lights' order (docs/architecture/stacking-render-pipeline.md has the times).
    /// </remarks>
    /// <param name="width">The lights' width.</param>
    /// <param name="height">The lights' height.</param>
    /// <param name="processors">The computer's threads.</param>
    /// <param name="freeBytes">The memory to plan into (<see cref="MemoryBudget.FreeBytes"/>).</param>
    internal static int LightsAtOnce(int width, int height, int processors, long freeBytes)
    {
        var byMemory = freeBytes / 2 / Math.Max(1L, (long)width * height * sizeof(float) * PlanesPerLight);
        return (int)Math.Max(1, Math.Min(processors, byMemory));
    }

    internal const int PlanesPerLight = 8;

    /// <summary>The most for a strategy or a bake that demosaics and warps whole frames and keeps them: the memory of more under way is taken from what those that stay have.</summary>
    internal const int MostWholeFramesAtOnce = 4;

    /// <summary>What each of <paramref name="lights"/> says by itself, several read at once and handed on in their order.</summary>
    private async IAsyncEnumerable<LightReading> MeasureLightsAsync(
        IReadOnlyList<FrameInfo> lights, int atOnce, Measuring setup, int width, int height, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        // Or those that the pool has no room for would be made anew for every light.
        using var kept = Array2DPool<float>.Hold(atOnce * PlanesPerLight, height, width);
        await foreach (var reading in SideBySide.SelectAsync(lights, atOnce, (light, stop) => MeasureLightAsync(light, setup, stop), cancellationToken))
        {
            yield return reading;
        }
    }

    /// <summary>
    /// Loads, calibrates and reads one light: its stars, their size, what is dark on it, its votes on bad pixels, its colours' offsets and its grade. It looks at no other light and
    /// writes nothing that another one reads, so several are measured at once (<see cref="LightsAtOnce"/>); what the lights say together is made of it by the caller.
    /// </summary>
    private async Task<LightReading> MeasureLightAsync(FrameInfo light, Measuring setup, CancellationToken cancellationToken)
    {
        // Its planes are the pool's and go back at the end, so the next light is read into them.
        var raw = await light.LoadFullAsync(pooled: true, cancellationToken);
        var pixels = (long)raw.Width * raw.Height;
        // Its file still lies in the memory it was just read into: 4 ms for 18 MB. Taken at the end of the run, for the manifest, every light was read once more, from the disk where
        // the memory does not hold them all.
        var dataDigest = await DataDigestOfAsync(light, cancellationToken);
        // The grade's sky LEVEL is the raw light's, the scale the viewer's references and NightSkyCloudFrom are on (#2003), and so
        // is the patchiness a clear-night reference is compared with (#2005); read here because calibration consumes the frame.
        var (rawSky, rawPatchiness) = setup.Grades
            ? (LightGrading.RawSkyLevel(raw), raw.SkyPatchiness(raw.ReferenceStarChannel))
            : (float.NaN, float.NaN);
        var clipped = setup.NotesClipped ? SaturationCounter.NoteOf(raw) : null;
        var own = setup.Calibration.OfLight(light);
        var calibrated = own.Masters.Apply(raw, out LightSays says);
        // The votes see the same values the integration producers' own Apply emits.
        // (The outlier test is scale-invariant per frame, but seeing the producer's values
        // is the invariant worth stating.)
        var votes = setup.VotesOnBadPixels ? BadPixelAccumulator.VotesOf(calibrated, options.HotPixelSigma) : null;
        var dark = SensorDroplets.PatchesOn(calibrated);
        // Shared detect site (FrameRegistration.FindStarsAsync): pre-debayer luminance, which this
        // path used to reach by detecting on channel 0 of the VNG-debayered frame. That is the
        // interpolated RED plane, and measured on a real session its top-K detections could not
        // produce even 20 mutual matches between consecutive subs where the mono route
        // reproduced at 92%.
        // Known defects read as their neighbours for it, in the photo itself, which has them again afterwards.
        // The colours are read on the CALIBRATED MOSAIC, before any demosaic pulls red and blue toward green
        // (Image.ChannelOffsets: a 0.28 px red shift reads 0.22 px on an AHD frame), with the stars detection just found:
        // no second detection pass. A mono frame has no colours to read; a colour frame with too few stars reads
        // nothing and aligns with zero offsets, which the run's summary counts.
        // A frame the manifest recorded offsets for takes them and is NOT measured: on a derived plate (a starless layer) there is
        // nothing to read, and on a raw re-run the recorded reading is the one the transforms were solved beside. A frame it
        // holds none for (written before colour alignment, or unmeasured then) is measured on this plate as ever.
        string? digest = null;
        ManifestFrame? offsetsFrom = null;
        if (setup.ManifestEntryOf is { } entryOf)
        {
            digest = FrameProvenance.SourceDigestOf(light.Path, dataDigest);
            offsetsFrom = setup.ReadsColours && entryOf(light, digest) is { } entry && entry.TryGetColourShifts(out _, out _) ? entry : null;
        }
        StarList stars;
        ChannelOffsetsResult? mosaic = null;
        FrameBrightness? brightness = null;
        using (var hidden = BadPixelDetection.Hide(calibrated, own.KnownBad))
        {
            (stars, _) = await FrameRegistration.FindStarsAsync(hidden.Image, options.SnrMin, options.MinStars, cancellationToken: cancellationToken);
            if (offsetsFrom is null && setup.ReadsColours && (calibrated.IsCfaMosaic || calibrated.ChannelCount == 3))
            {
                // On the frame the stars were found on, known defects read as their neighbours: a defect beside a star would
                // otherwise pull its colour's centroid.
                mosaic = hidden.Image.ChannelOffsets(stars);
            }
            if (setup.ReadsBrightness && calibrated.IsCfaMosaic)
            {
                brightness = hidden.Image.BrightnessOf(stars);
            }
        }
        DemosaicedReading? demosaiced = null;
        if (offsetsFrom is not null)
        {
            if (setup.ReadsDemosaiced && offsetsFrom.TryGetColourShifts(out _, out var known) && known is null)
            {
                demosaiced = await ReadDemosaicedAsync(light, calibrated, stars, offsetsFrom, cancellationToken);
            }
        }
        else if (setup.ReadsDemosaiced && mosaic is { IsMeasured: true })
        {
            demosaiced = await ReadDemosaicedAsync(light, calibrated, stars, recorded: null, cancellationToken);
        }
        // Patchiness within the run stays the calibrated frame's: the flat divides out vignetting a raw frame's surface fit
        // cannot absorb, which halves the frame-to-frame noise the local tests read (2026-09-10: 51-62 % of the raw
        // patchiness). A clear-night reference was recorded from raw frames, 2x that scale (5.40 against 2.64 at the
        // clearest), so the raw light's is carried for that one comparison (#2005, LightGrade.OnReferenceScale).
        var grade = setup.Grades && LightGrading.Grade(calibrated, stars) is { } read
            ? read with { SkyLevel = float.IsFinite(read.SkyLevel) ? rawSky : read.SkyLevel, ReferencePatchiness = rawPatchiness }
            : (LightGrade?)null;
        calibrated.Release();
        return new LightReading(light, stars, FrameRegistration.MetricsFrom(stars))
        {
            Pixels = pixels,
            Says = says,
            Votes = votes,
            Dark = dark,
            DataDigest = dataDigest,
            Digest = digest,
            OffsetsFrom = offsetsFrom,
            Mosaic = mosaic,
            Demosaiced = demosaiced,
            Brightness = brightness,
            Clipped = clipped,
            Grade = grade,
        };
    }

    /// <summary>The digest of a light's data (<see cref="StackManifest.DigestData"/>); null where its file cannot be read just now, and whoever needs it asks again.</summary>
    internal static async Task<string?> DataDigestOfAsync(FrameInfo light, CancellationToken cancellationToken)
    {
        try
        {
            return await FrameInfo.ReadInAPlaceAsync(() => StackManifest.DigestData(light.ReadPath), cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// What the stack's demosaic leaves of one light's offsets. No frame is demosaiced whole for it, only the ground of the stars it is read at. A frame
    /// that is already three planes has nothing to demosaic: the mosaic reading IS the debayered one. This reads the demosaic of the unmasked calibrated frame while the mosaic
    /// reading is on the masked one: that is what the stack itself demosaics, so the correction removes what the stack's own planes hold.
    /// </summary>
    /// <param name="light">The light, or the plate that stands in for it.</param>
    /// <param name="calibrated">Its pixels.</param>
    /// <param name="stars">The stars found on them.</param>
    /// <param name="recorded">Where the light is a plate: the entry of the manifest it came with. Null for a light.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    private async Task<DemosaicedReading> ReadDemosaicedAsync(FrameInfo light, Image calibrated, StarList stars, ManifestFrame? recorded, CancellationToken cancellationToken)
    {
        // A manifest written by a drizzle run holds the mosaic's reading only (recorded). This run debayers, so the half it lacks is
        // read on the light that this plate was made from, where that is another file and still there: what a star remover leaves of a
        // star passes for one, and is not one. Else it is read on this frame itself (a run over the lights, or their lights gone); a
        // plate with neither stays uncorrected (counted, and said below), never corrected by the mosaic's full shift, which overshoots.
        if (recorded is null)
        {
            return new(await calibrated.DemosaicedChannelOffsetsAsync(options.StackDebayerAlg, stars, cancellationToken: cancellationToken), DemosaicedOn.TheLight);
        }
        if (await ReadOnItsLightAsync(light, recorded, cancellationToken) is { IsMeasured: true } onItsLight)
        {
            return new(onItsLight, DemosaicedOn.ThePlatesLight);
        }
        return stars.Count > 0 && (calibrated.IsCfaMosaic || calibrated.ChannelCount == 3)
            && await calibrated.DemosaicedChannelOffsetsAsync(options.StackDebayerAlg, stars, cancellationToken: cancellationToken) is { IsMeasured: true } onThePlate
            ? new(onThePlate, DemosaicedOn.ThePlate)
            : new(null, DemosaicedOn.Nothing);
    }

    /// <summary>
    /// The same on the light that a plate was made from, as the plate's manifest names it: by its path, and by its data's digest, which says it is that light still. Not
    /// calibrated, for a run of plates has no masters: a star stands where it stands without them, and the reading is the middle of many stars.
    /// </summary>
    private async Task<ChannelOffsetsResult?> ReadOnItsLightAsync(FrameInfo plate, ManifestFrame recorded, CancellationToken cancellationToken)
    {
        if (string.Equals(recorded.Path, plate.Path, StringComparison.OrdinalIgnoreCase)
            || await ReadLightOfAPlateAsync(recorded, cancellationToken) is not { IsCfaMosaic: true } light)
        {
            return null;
        }
        var mosaic = Calibrator.NoMasters.Apply(light);
        var (stars, _) = await FrameRegistration.FindStarsAsync(mosaic, options.SnrMin, options.MinStars, cancellationToken: cancellationToken);
        return stars.Count > 0 ? await mosaic.DemosaicedChannelOffsetsAsync(options.StackDebayerAlg, stars, cancellationToken: cancellationToken) : null;
    }

    /// <summary>The light that <paramref name="recorded"/> names; null where it is gone, is another one by its data's digest, or cannot be read.</summary>
    internal static async Task<Image?> ReadLightOfAPlateAsync(ManifestFrame recorded, CancellationToken cancellationToken)
        => File.Exists(recorded.Path)
            ? await FrameInfo.ReadInAPlaceAsync(
                () => StackManifest.DigestData(recorded.Path) == recorded.DataDigest && Image.TryReadFitsFile(recorded.Path, out var light) ? light : null,
                cancellationToken)
            : null;
}
