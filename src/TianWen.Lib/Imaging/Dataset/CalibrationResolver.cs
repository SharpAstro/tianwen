using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Imaging.Calibration;

namespace TianWen.Lib.Imaging.Dataset;

/// <summary>
/// Resolves the calibration (bias/dark/flat) for a dataset session by <b>archive-wide header
/// match</b>, never by session folder (docs/plans/ai-denoise-deconv.md §2.4: dark/bias libraries are
/// shared across sessions). Calibration frames are grouped by the stacker's <see cref="MasterGroupKey"/>
/// identity; a session's representative light is matched to the best-fitting dark + flat group, and the
/// masters are built once + cached via <see cref="MasterCache"/> (build-once holds across all sessions
/// and re-runs). The assembled <see cref="Calibrator"/> carries <b>no bias</b>; a matched-exposure
/// master dark built from raw darks already contains the bias signal, so subtracting both would
/// double-subtract the pedestal (same reasoning as <c>StackingPipeline</c>).
///
/// <para>Dark subtraction is the load-bearing step for the dataset: dark current is a FIXED pattern
/// that would be identical in two subs of an N2N pair and violate the noise-independence assumption,
/// so an uncalibrated pair is not a valid N2N sample. Flats (vignetting/dust) are a lesser concern for
/// denoise and are applied when available.</para>
/// </summary>
public static class CalibrationResolver
{
    /// <summary>A set of calibration frames that combine into one master, scoped both to their
    /// sensor-config <see cref="MasterGroupKey"/> and to the optical train (<see cref="CalTrain"/>)
    /// they were captured through. <paramref name="IsMaster"/> marks a group of already-integrated
    /// FOREIGN masters (IMAGETYP=MASTER*): such a group is served by loading the master file directly
    /// (a single frame is enough, no &gt;=2-raw median), whereas a raw group builds its master by
    /// combination. Raw and master frames of the same sensor-config + train are kept in SEPARATE
    /// groups (the flag is part of the grouping key), so a camera whose dark library survives only as
    /// a master still resolves while raw libraries build normally.
    /// <para>A group is also ONE EPOCH (<see cref="CalibrationEpochs"/>): frames of the same
    /// sensor-config shot years apart land in separate groups, so a 2021 and a 2026 dark library can
    /// never blend into one master. <paramref name="EpochStart"/>/<paramref name="EpochEnd"/> carry
    /// the capture-date span (default = undated); <paramref name="EpochSuffix"/> is non-empty only
    /// when the config actually split into several epochs, and keeps their cached masters on
    /// distinct paths while a single-epoch archive keeps its legacy filenames.</para></summary>
    public sealed record CalGroup(
        MasterGroupKey Key, CalTrain Train, ImmutableArray<FrameInfo> Frames, bool IsMaster = false,
        DateTimeOffset EpochStart = default, DateTimeOffset EpochEnd = default, string EpochSuffix = "");

    /// <summary>
    /// Optical-train identity a light and its calibration must share, ON TOP of the sensor-config
    /// <see cref="MasterGroupKey"/>. The dataset builder is the one context that scans a whole
    /// MULTI-camera archive in a single pass, so -- unlike the single-capture stacker, which only
    /// ever sees one camera -- it can be handed two bodies that share a sensor model (e.g. an IMX533
    /// in both a ZWO ASI533MC Pro and an SVBONY SV605CC): identical dimensions + Bayer pattern, yet
    /// their darks (amp glow + unit-to-unit fixed pattern) and especially their flats (vignetting +
    /// dust of a DIFFERENT scope) are NOT interchangeable. Darks/bias are scoped to the CAMERA (the
    /// sensor sees no optics); flats to the full optical train (camera + telescope + focal length) --
    /// which is also the grain at which the PSF / field-radius profile is characterised, since a
    /// Newtonian's coma grows with field radius while a refractor's does not, so their profiles must
    /// never be merged. Comparisons treat an unknown (empty / non-positive) field as a WILDCARD, so a
    /// missing FITS header never wrongly drops otherwise-matching calibration.
    /// </summary>
    public readonly record struct CalTrain(string Instrument, string Telescope, int FocalLength)
    {
        /// <summary>Camera-only scope: darks, bias, dark-flats -- captured with no light path, so the
        /// telescope + focal length are irrelevant to the fixed pattern they carry.</summary>
        public static CalTrain Camera(FrameInfo frame) => new(Norm(frame.Meta.Instrument), "", -1);

        /// <summary>Full optical-train scope: flats + the PSF field-radius profile (vignetting, dust,
        /// and off-axis aberrations are all optics-specific).</summary>
        public static CalTrain OpticalTrain(FrameInfo frame) =>
            new(Norm(frame.Meta.Instrument), Norm(frame.Meta.Telescope), frame.Meta.FocalLength);

        /// <summary>The scope a calibration frame was captured through: a flat sees the whole optical
        /// train, every other calibration type (dark / bias / dark-flat) only the camera.</summary>
        public static CalTrain ForFrame(FrameInfo frame) =>
            frame.FrameType is FrameType.Flat ? OpticalTrain(frame) : Camera(frame);

        /// <summary>Two KNOWN instruments that differ is a hard mismatch (the cross-camera bug); an
        /// unknown instrument on either side is a wildcard. The gate a dark/bias must pass.</summary>
        public bool CameraCompatibleWith(CalTrain light) => !KnownAndDiffer(Instrument, light.Instrument);

        /// <summary>Same camera AND telescope AND focal length (each lenient on unknown) -- the gate a
        /// flat must pass against its light so one scope's vignetting/dust is never borrowed for another.
        /// Lenient means NOT REFUSED, never proven: <see cref="ProvesOpticsOf"/> is the other half.</summary>
        public bool TrainCompatibleWith(CalTrain light) =>
            !KnownAndDiffer(Instrument, light.Instrument)
            && !KnownAndDiffer(Telescope, light.Telescope)
            && !KnownAndDiffer(FocalLength, light.FocalLength);

        /// <summary>Do the CARDS show these are the same optics? Compatible, and at least one optics
        /// card (telescope or focal length) stated on BOTH sides. Every card unknown on one side is
        /// compatible with anything and proves nothing, which is the whole SharpCap era: its flats
        /// carry neither card, so on cards alone a 24 mm lens and a 289 mm refractor on one body are
        /// indistinguishable (<see cref="BestFlat"/> then asks the capture date instead).</summary>
        public bool ProvesOpticsOf(CalTrain light) =>
            TrainCompatibleWith(light)
            && ((Telescope.Length > 0 && light.Telescope.Length > 0) || (FocalLength > 0 && light.FocalLength > 0));

        /// <summary>Filename-safe suffix appended to the master slug so two trains that share a
        /// <see cref="MasterGroupKey"/> (same sensor/gain/temp/filter) never collide on the shared
        /// cache path or in the in-flight build map. Empty when the camera is unknown (preserves the
        /// legacy single-camera master filename for header-less archives).</summary>
        public string SlugSuffix()
        {
            if (Instrument.Length == 0) return "";
            var sb = new System.Text.StringBuilder(32);
            sb.Append('_').Append(Sanitize(Instrument));
            if (Telescope.Length > 0) sb.Append('_').Append(Sanitize(Telescope));
            if (FocalLength > 0) sb.Append('_').Append(FocalLength.ToString(System.Globalization.CultureInfo.InvariantCulture)).Append("mm");
            return sb.ToString();
        }

        /// <summary>What <see cref="Describe"/> writes for an empty instrument, and what
        /// <see cref="TryParseDescription"/> reads back as empty. One constant so the two directions
        /// cannot drift apart.</summary>
        private const string UnknownCamera = "unknown camera";

        /// <summary>Human label for the PSF/noise report, e.g. "ZWO ASI533MC Pro / Askar @ 1000mm".</summary>
        public string Describe()
        {
            var sb = new System.Text.StringBuilder(Instrument.Length > 0 ? Instrument : UnknownCamera);
            if (Telescope.Length > 0) sb.Append(" / ").Append(Telescope);
            if (FocalLength > 0) sb.Append(" @ ").Append(FocalLength.ToString(System.Globalization.CultureInfo.InvariantCulture)).Append("mm");
            return sb.ToString();
        }

        /// <summary>
        /// Inverse of <see cref="Describe"/>: recovers a train from its rendered label. Needed
        /// because a session read back from <see cref="DatasetPsfStore"/> carries ONLY that label
        /// (its frames were never re-read), so anything wanting to reason about the telescope of a
        /// stored session has nothing else to go on. <b>Keep this beside <see cref="Describe"/></b>
        /// -- they are one grammar written twice, and a parser living in another file is one edit
        /// away from silently disagreeing with its producer.
        /// </summary>
        /// <returns><c>false</c> for a blank label; otherwise true, with unrecognised trailing text
        /// left in the telescope rather than being dropped, so nothing is invented.</returns>
        public static bool TryParseDescription(string label, out CalTrain train)
        {
            // Not `default`: this is a record struct, so that would hand back null strings.
            train = new CalTrain("", "", -1);
            if (string.IsNullOrWhiteSpace(label))
            {
                return false;
            }

            var rest = label.AsSpan().Trim();

            // Trailing " @ <n>mm", omitted by Describe when the focal length was unknown. Parsed
            // off first because a telescope name may itself contain " / " but cannot contain this.
            var focalLength = -1;
            var at = rest.LastIndexOf(" @ ");
            if (at >= 0)
            {
                var tail = rest[(at + 3)..];
                if (tail.EndsWith("mm")
                    && int.TryParse(tail[..^2], System.Globalization.NumberStyles.None,
                        System.Globalization.CultureInfo.InvariantCulture, out var parsed))
                {
                    focalLength = parsed;
                    rest = rest[..at];
                }
            }

            // First " / " splits camera from telescope; omitted when the telescope was unknown.
            var slash = rest.IndexOf(" / ");
            var camera = slash >= 0 ? rest[..slash] : rest;
            var telescope = slash >= 0 ? rest[(slash + 3)..] : [];

            // Describe writes this placeholder for an empty instrument, so map it back to empty
            // rather than inventing a camera literally named "unknown camera".
            if (camera.SequenceEqual(UnknownCamera))
            {
                camera = [];
            }

            train = new CalTrain(camera.ToString(), telescope.ToString(), focalLength);
            return true;
        }

        private static string Norm(string? s) => s?.Trim() ?? "";

        private static bool KnownAndDiffer(string a, string b) =>
            a.Length > 0 && b.Length > 0 && !string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

        private static bool KnownAndDiffer(int a, int b) => a > 0 && b > 0 && a != b;

        private static string Sanitize(string raw)
        {
            var sb = new System.Text.StringBuilder(raw.Length);
            foreach (var c in raw)
            {
                if (char.IsLetterOrDigit(c)) sb.Append(c);
                else if (c is '+' or '-') sb.Append(c);
            }
            return sb.Length > 0 ? sb.ToString() : "cam";
        }
    }

    /// <summary>
    /// Whether <paramref name="frame"/> is a copy of a calibration frame already met in ANOTHER folder:
    /// the same camera, start time, exposure and size. The first one met is kept, so the root listed
    /// first wins, which is why a bake lists the curated archive before the unsorted one.
    /// </summary>
    /// <remarks>
    /// <para>Lights are deduplicated this way (<see cref="SessionDiscovery.GroupSessions"/>) and
    /// calibration frames were not, so a frame reached under two names counted twice wherever both
    /// names landed in one group: the ASI533 2024-02-10 dark-flats, a curated copy in Astro-Organized
    /// and the original in Astro-Unsorted, made a group of 398 out of 199 frames, and three copies of
    /// the 2024-07 L-Ultimate dark-flats one of 600. Which twins collided depended on whether their
    /// FILTER cards agreed, so writing the curated filter into the archive (2026-10-01) halved those
    /// groups and doubled the SMC 2024-09-27 flats, whose Astro-Unsorted name is a hard link that now
    /// states the filter too.</para>
    /// <para>Another FOLDER, not merely the same identity: a short calibration exposure stamped to the
    /// whole second gives several frames of one run the same start time, and a run sits in one folder,
    /// so frames that share a folder are never taken for copies. A frame with no start time proves
    /// nothing and is always kept.</para>
    /// </remarks>
    internal static bool IsCopyOfAFrameSeen(
        FrameInfo frame, Dictionary<(string Instrument, DateTimeOffset Start, TimeSpan Duration, int Width, int Height), string> firstSeenIn)
    {
        if (frame.Meta.ExposureStartTime == default)
        {
            return false;
        }
        var identity = (frame.Meta.Instrument ?? "", frame.Meta.ExposureStartTime, frame.Meta.ExposureDuration, frame.Width, frame.Height);
        var folder = System.IO.Path.GetDirectoryName(frame.Path) ?? "";
        if (firstSeenIn.TryGetValue(identity, out var seenIn))
        {
            return !string.Equals(seenIn, folder, StringComparison.OrdinalIgnoreCase);
        }
        firstSeenIn[identity] = folder;
        return false;
    }

    /// <summary>Groups the calibration frames (Bias / Dark / DarkFlat / Flat) among
    /// <paramref name="frames"/> by <see cref="MasterGroupKey"/>. Lights and anything else are
    /// ignored, and so is a copy of a frame met in another folder (<see cref="IsCopyOfAFrameSeen"/>).
    /// Pure: the caller passes the already-scanned archive frames (one scan feeds this and
    /// <see cref="SessionDiscovery.GroupSessions"/>).</summary>
    public static IReadOnlyDictionary<FrameType, List<CalGroup>> GroupCalibration(IEnumerable<FrameInfo> frames)
    {
        // Compose the sensor-config key with the optical train so two cameras that share a sensor
        // model never fold their calibration into one master (their dark/flat patterns differ), and
        // with the master flag so a foreign already-integrated master is never medianed together with
        // raw subs of the same config (it is loaded directly, they are combined). Temperature is left
        // OUT of this key and decided below, by run rather than by degree.
        var byKey = new Dictionary<(MasterGroupKey Key, CalTrain Train, bool IsMaster, double? FocalRatio), List<FrameInfo>>();
        var firstSeenIn = new Dictionary<(string Instrument, DateTimeOffset Start, TimeSpan Duration, int Width, int Height), string>();
        foreach (var frame in frames)
        {
            if (frame.FrameType is not (FrameType.Bias or FrameType.Dark or FrameType.DarkFlat or FrameType.Flat))
            {
                continue;
            }
            if (IsCopyOfAFrameSeen(frame, firstSeenIn))
            {
                continue;
            }
            var composite = (CalibrationEpochs.SetGroupKey(frame), CalTrain.ForFrame(frame), frame.IsMaster, FocalRatio.GroupOf(frame));
            if (!byKey.TryGetValue(composite, out var list))
            {
                byKey[composite] = list = new List<FrameInfo>();
            }
            list.Add(frame);
        }

        var sets = new List<((CalTrain Train, bool IsMaster, double? FocalRatio) Scope, MasterGroupKey Key, CalibrationEpochs.CalibrationSet Set)>();
        foreach (var ((key, train, isMaster, focalRatio), list) in byKey)
        {
            // One CalGroup per EPOCH (task #25): a config whose library was re-shot years later
            // must not blend both shoots into one master (epoch merging attenuates recently-emerged
            // defects by frames-from-epoch/total and hides them from the mask detector). Applies to
            // foreign master groups too, so several archived masters of one config resolve to the
            // temporally nearest rather than the ordinally first. The suffix is minted only when a
            // config actually split, so single-epoch archives keep their legacy cache filenames.
            //
            // And one per temperature RUN within the epoch (#307 #96): an uncooled camera's run
            // drifts through several degrees, and keyed by the degree it became several groups the
            // matcher then chose between, two frames of fifty winning on the lights' degree. A
            // foreign master is one integrated file served as it is, so those keep the degree.
            foreach (var set in CalibrationEpochs.SplitSets(list, isMaster ? 0 : CalibrationEpochs.TemperatureToleranceC))
            {
                sets.Add(((train, isMaster, focalRatio), key with { TemperatureC = set.TemperatureC }, set));
            }
        }

        // And one per flat capture RUN whatever its exposures (sky flats), joined by folder.
        var byType = new Dictionary<FrameType, List<CalGroup>>();
        var joined = CalibrationEpochs.JoinFlatRuns(sets);
        foreach (var ((train, isMaster, focalRatio), key, set) in joined)
        {
            // Two that differ in the f-number alone would have one file for their masters.
            var alike = focalRatio is not null && joined.Exists(other => other.Key == key && other.Scope != (train, isMaster, focalRatio) && other.Scope.Train == train && other.Scope.IsMaster == isMaster
                && other.Set.EpochSuffix == set.EpochSuffix);
            if (!byType.TryGetValue(key.Type, out var groups))
            {
                byType[key.Type] = groups = new List<CalGroup>();
            }
            groups.Add(new CalGroup(key, train, [.. set.Frames], isMaster,
                EpochStart: set.Start, EpochEnd: set.End, EpochSuffix: alike ? string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{set.EpochSuffix}_f{focalRatio:0.#}") : set.EpochSuffix));
        }
        return byType;
    }

    /// <summary>The key a SESSION is matched on: its first light's sensor configuration, with the
    /// MEDIAN sensor temperature of all its lights. The first light alone decided it before
    /// (#307 #96), and a first frame read before the cooler settled then chose the dark for the whole
    /// night: Lagoon 2025-05-25 opened at -9.4 C against -10 for the rest, and was matched as a -9 C
    /// session.</summary>
    public static MasterGroupKey SessionKey(IReadOnlyList<FrameInfo> lights) =>
        MasterGroupKey.FromFrame(lights[0]) with { TemperatureC = TemperatureClusters.MedianTemperatureC(lights) };

    /// <summary>The calibration groups a session resolves to, chosen from their metadata alone:
    /// what <see cref="ResolveAsync"/> then builds masters from, and what the session ledger
    /// fingerprints, so the two cannot disagree about which frames calibrate a session.</summary>
    /// <param name="Dark">The light-dark, or null.</param>
    /// <param name="Flat">The flat, or null.</param>
    /// <param name="FlatPedestal">The bias / dark-flat the flat's own pedestal is taken from, or null.</param>
    /// <param name="DarkBias">The bias that separates the dark's offset from its thermal signal when the
    /// dark's exposure differs from the lights', or null.</param>
    /// <param name="Dark">The dark that is subtracted.</param>
    /// <param name="Flat">The flat that is divided out.</param>
    /// <param name="FlatPedestal">What takes the flat's own offset out.</param>
    /// <param name="DarkBias">What the dark is scaled about where its exposure is not the lights'.</param>
    /// <param name="DefectDark">Where no dark can be subtracted, the one that says which photosites are hot (<see cref="BestDefectDark"/>). It is never subtracted.</param>
    /// <param name="DefectDarkAcross">The one taken after the night (<see cref="IsAskedAcross"/>), for the photosites that went bad between the dark above and the lights. It is never subtracted either.</param>
    public sealed record CalibrationChoice(CalGroup? Dark, CalGroup? Flat, CalGroup? FlatPedestal, CalGroup? DarkBias, CalGroup? DefectDark = null, CalGroup? DefectDarkAcross = null)
    {
        /// <summary>The slugs of the darks that only say which photosites are hot; null for none.</summary>
        public string? DefectDarkSlugs => SlugsOf(DefectDark?.Key.Slug(), DefectDarkAcross?.Key.Slug());

        /// <summary>Several darks' slugs as one text; null for none.</summary>
        public static string? SlugsOf(params IEnumerable<string?> slugs)
        {
            string? all = null;
            foreach (var slug in slugs)
            {
                all = slug is null ? all : all is null ? slug : $"{all} + {slug}";
            }
            return all;
        }
    }

    /// <summary>
    /// Chooses a session's calibration groups without reading a pixel or building a master: the
    /// selection half of <see cref="ResolveAsync"/>, which builds from exactly this.
    /// </summary>
    public static CalibrationChoice Choose(
        ImagingSession session,
        IReadOnlyDictionary<FrameType, List<CalGroup>> calGroups,
        bool requireGainMatch = true,
        double? maxDarkTemperatureDelta = null)
    {
        var light = session.Lights[0];
        var lightKey = SessionKey(session.Lights);
        // The CALSTAT read guard (#466): a correction the lights' own software already applied is never
        // chosen again, so a dark-subtracted light gets no dark and a flat-fielded one no flat.
        var applied = PreCalibration.Across(session.Lights, out _);
        var darkGroup = applied.HasFlag(CalibrationApplied.Dark)
            ? null
            : BestDark(calGroups.GetValueOrDefault(FrameType.Dark), light, requireGainMatch, maxDarkTemperatureDelta, lightKey);
        var flatGroup = applied.HasFlag(CalibrationApplied.Flat)
            ? null
            : BestFlat(calGroups.GetValueOrDefault(FrameType.Flat), light, lightKey);
        // A flat's own pedestal (bias / dark-flat) is removed before normalising; a foreign master
        // flat was integrated by its own tool and is not re-pedestalled.
        var flatPedestalGroup = flatGroup is { IsMaster: false }
            ? BestFlatPedestal(calGroups.GetValueOrDefault(FrameType.Bias),
                calGroups.GetValueOrDefault(FrameType.DarkFlat),
                calGroups.GetValueOrDefault(FrameType.Dark), flatGroup)
            : null;
        // Dark scaling needs a bias only when the dark's exposure is not the lights'.
        CalGroup? darkBiasGroup = null;
        if (darkGroup is not null)
        {
            var darkSeconds = darkGroup.Key.Exposure.TotalSeconds;
            var lightSeconds = lightKey.Exposure.TotalSeconds;
            if (darkSeconds > 0.0 && lightSeconds > 0.0 && Math.Abs(lightSeconds - darkSeconds) > 0.01)
            {
                darkBiasGroup = BestDarkBias(calGroups.GetValueOrDefault(FrameType.Bias), darkGroup);
            }
        }
        var darks = calGroups.GetValueOrDefault(FrameType.Dark);
        var defectDark = darkGroup is null ? BestDefectDark(darks, light, lightKey) : null;
        return new CalibrationChoice(darkGroup, flatGroup, flatPedestalGroup, darkBiasGroup, defectDark,
            (darkGroup ?? defectDark) is { } known ? BestDefectDark(darks, light, lightKey, known) : null);
    }

    /// <summary>
    /// The provenance of a session no master of ours calibrated (<see cref="ResolveAsync"/> answered
    /// null): its lights' <c>CALSTAT</c> letters when they carry any, since such a session was calibrated
    /// before it reached the archive, else the empty record of a genuinely uncalibrated one.
    /// </summary>
    public static CalibrationProvenance ProvenanceWithoutMasters(ImagingSession session)
    {
        var applied = PreCalibration.Across(session.Lights, out _);
        return applied == CalibrationApplied.None
            ? new CalibrationProvenance()
            : new CalibrationProvenance(PreCalibrated: PreCalibration.Letters(applied));
    }

    /// <summary>
    /// The masters of the darks that only say which photosites of a session's sensor are hot, and their slugs: where none can be subtracted from it the one that stands in
    /// (<see cref="BestDefectDark"/>), and the one taken after the night (<see cref="IsAskedAcross"/>). Empty where the archive has none to add.
    /// </summary>
    public static async Task<ImmutableArray<(Image Master, string Slug)>> DefectDarksAsync(
        ImagingSession session,
        IReadOnlyDictionary<FrameType, List<CalGroup>> calGroups,
        MasterCache masterCache,
        bool requireGainMatch = true,
        double? maxDarkTemperatureDelta = null,
        ILogger? logger = null,
        CancellationToken cancellationToken = default)
    {
        var choice = Choose(session, calGroups, requireGainMatch, maxDarkTemperatureDelta);
        var scale = session.Lights[0].BitDepth.UnsignedFullScale is { } fullScale ? (float)fullScale : (float?)null;
        var masters = ImmutableArray.CreateBuilder<(Image Master, string Slug)>(2);
        foreach (var (group, why) in new[] { (choice.DefectDark, "no dark to subtract; which photosites are hot"), (choice.DefectDarkAcross, "which photosites went bad between the dark and the lights") })
        {
            if (group is not null
                && await masterCache.GetOrBuildAsync(group.Key, group.Train, group.Frames, group.IsMaster, scale, epochSuffix: group.EpochSuffix, cancellationToken: cancellationToken) is { } master)
            {
                logger?.LogInformation("  [{Session}] {Why} is read off {Dark}{Epoch}", session.Id, why, group.Key.Slug(), group.EpochSuffix);
                masters.Add((master, group.Key.Slug()));
            }
        }
        return masters.ToImmutable();
    }

    /// <summary>
    /// Resolves the best-matching <see cref="Calibrator"/> for a session (dark + flat, no bias),
    /// building/loading the matched masters through <paramref name="masterCache"/>. Returns
    /// <c>null</c> only when neither a compatible dark nor a compatible flat exists (the session must
    /// then register uncalibrated: logged as a warning, since that weakens N2N validity).
    /// </summary>
    public static async Task<Calibrator?> ResolveAsync(
        ImagingSession session,
        IReadOnlyDictionary<FrameType, List<CalGroup>> calGroups,
        MasterCache masterCache,
        bool requireGainMatch = true,
        double? maxDarkTemperatureDelta = null,
        ILogger? logger = null,
        CancellationToken cancellationToken = default)
    {
        var light = session.Lights[0];
        var lightKey = SessionKey(session.Lights);

        // The one selection, shared with the session ledger's fingerprint (Choose).
        var choice = Choose(session, calGroups, requireGainMatch, maxDarkTemperatureDelta);
        var darkGroup = choice.Dark;
        var flatGroup = choice.Flat;

        // A gain/offset-mismatched dark is only ever picked when no same-gain library exists (the
        // penalty guarantees a matching one wins) -- but it mis-scales the fixed pattern that dark
        // subtraction exists to remove for N2N independence, so the fallback must be LOUD, not
        // silent: the actionable fix is shooting a matching dark library, which the fingerprinted
        // master cache then picks up on the next run without invalidating anything else.
        if (darkGroup is not null
            && (GainMismatch(darkGroup.Key, lightKey) || OffsetMismatch(darkGroup.Key, lightKey)))
        {
            logger?.LogWarning(
                "  [{Session}] dark {Dark} gain/offset mismatch (dark g{DarkGain}/o{DarkOffset} vs lights g{LightGain}/o{LightOffset}) -- " +
                "no matching dark library in the archive; dark current will be mis-scaled (weakens N2N validity). " +
                "Shoot a dark library at the lights' gain/offset/exposure/temperature.",
                session.Id, darkGroup.Key.Slug(), darkGroup.Key.Gain, darkGroup.Key.Offset, lightKey.Gain, lightKey.Offset);
        }

        // The domain a normalised foreign master (dark/bias) must be rescaled INTO is the lights' own
        // storage full-scale: N.I.N.A. left-aligns the camera's ADC output into the light's integer
        // container (Int16 -> [0, 65535]), and a tool normalises a master by that same full-scale, so
        // rescaling by it recovers the ADU domain the lights live in. Derived from the light's bit
        // depth, never hard-coded -- a light stored at a different depth would carry a different scale
        // (null for a float light: no fixed container, so a normalised master can't be reconciled).
        var normalizedAduScale = light.BitDepth.UnsignedFullScale is { } fullScale ? (float)fullScale : (float?)null;

        // The flat's own pedestal. A raw flat is offset + signal, and normalising that to mean=1
        // divides the offset in, so the master under-corrects by offset/(offset+signal): about 2%
        // on the reference archive. Candidates are biases AND dark-flats (the DSS calibration
        // model's Flat column: master dark-flat subtracted from the flats, bias as the fallback);
        // an exposure-matched dark-flat also removes the thermal signal the flat accumulated,
        // which a bias cannot. Only a RAW flat group needs it: a foreign master flat arrives
        // already calibrated by whatever produced it.
        var flatPedestalGroup = choice.FlatPedestal;

        var dark = darkGroup is null ? null : await masterCache.GetOrBuildAsync(darkGroup.Key, darkGroup.Train, darkGroup.Frames, darkGroup.IsMaster, normalizedAduScale, epochSuffix: darkGroup.EpochSuffix, cancellationToken: cancellationToken);
        var flat = flatGroup is null ? null : await masterCache.GetOrBuildAsync(flatGroup.Key, flatGroup.Train,
            flatGroup.IsMaster ? [.. flatGroup.Frames.Select(frame => FinishedMaster.On(frame, light))] : flatGroup.Frames,
            flatGroup.IsMaster, normalizedAduScale, flatPedestalGroup, flatGroup.EpochSuffix, cancellationToken);

        logger?.LogInformation("  [{Session}] calibration: dark={Dark} flat={Flat} flat-pedestal={Pedestal}",
            session.Id, darkGroup is null ? "NONE" : darkGroup.Key.Slug(), flatGroup is null ? "NONE" : flatGroup.Key.Slug(),
            flatPedestalGroup is null ? "NONE" : flatPedestalGroup.Key.Slug());

        var preCalibrated = PreCalibration.Across(session.Lights, out var mixed);
        if (preCalibrated != CalibrationApplied.None)
        {
            logger?.LogInformation(
                "  [{Session}] lights arrive calibrated by their own software (CALSTAT={Letters}): none of that is applied again",
                session.Id, PreCalibration.Letters(preCalibrated));
            if (mixed)
            {
                logger?.LogWarning(
                    "  [{Session}] the lights' CALSTAT disagree; every correction any of them carries is skipped for all, so the " +
                    "lights that lack it go without it. Split the session if that matters.",
                    session.Id);
            }
        }

        if (dark is null && flat is null)
        {
            if (preCalibrated != CalibrationApplied.None)
            {
                // Nothing of ours to apply, and nothing missing: the session was calibrated before it
                // reached the archive. The run records that (PreCalibratedProvenance), not "uncalibrated".
                return null;
            }
            logger?.LogWarning(
                "  [{Session}] no compatible dark/flat found (sensor={Sensor} {W}x{H}x{Ch}, {Exp:F0}s, {Temp}) -- registering UNCALIBRATED (weakens N2N validity)",
                session.Id, lightKey.SensorType, lightKey.Width, lightKey.Height, lightKey.ChannelCount,
                lightKey.Exposure.TotalSeconds, lightKey.TemperatureC?.ToString() ?? "no-temp");
            return null;
        }
        // DARK SCALING. Dark current accumulates linearly with time, so a dark whose exposure does
        // not match the light's is corrected exactly by t_light / t_dark applied to its THERMAL
        // component. This is not a refinement: on the reference archive 47 of 64 sessions were
        // calibrated with a mismatched dark, 28 of them 60s lights against a 120s dark, and the
        // sub-PSF residue in the stacked masters concentrated in precisely those sessions.
        //
        // Only the thermal part scales. A master dark built from RAW darks carries the sensor's
        // electronic offset baked in, and that offset is a property of readout, not of exposure, so
        // splitting it out needs a bias for the DARK's own camera and gain. The bias is used solely
        // for that split and is never handed to the Calibrator as `Bias`, which would double-
        // subtract the offset the raw dark already carries.
        //
        // Note the noise asymmetry: scaling by k multiplies the dark's read noise by k, so scaling
        // DOWN (the 120s -> 60s case, k = 0.5) reduces injected noise while scaling up adds it.
        // ExposureCompatible bounds k to [0.5, 2.0], capping the worst case at 2x.
        var darkScale = 1f;
        Image? darkBias = null;
        // Named here rather than inside the scaling block so the provenance can state it either way:
        // its ABSENCE is the fact that the dark went on unscaled, which is the case the warning below
        // exists for.
        string? darkBiasSlug = null;
        if (darkGroup is not null && dark is not null)
        {
            var darkSeconds = darkGroup.Key.Exposure.TotalSeconds;
            var lightSeconds = lightKey.Exposure.TotalSeconds;
            if (darkSeconds > 0.0 && lightSeconds > 0.0 && Math.Abs(lightSeconds - darkSeconds) > 0.01)
            {
                var darkBiasGroup = choice.DarkBias;
                darkBias = darkBiasGroup is null
                    ? null
                    : await masterCache.GetOrBuildAsync(darkBiasGroup.Key, darkBiasGroup.Train, darkBiasGroup.Frames,
                        darkBiasGroup.IsMaster, normalizedAduScale, epochSuffix: darkBiasGroup.EpochSuffix,
                        cancellationToken: cancellationToken);

                // The GROUP is asked for first: it is what the master was built from, so a master
                // that exists proves it, and naming it in that order is what the log line needs.
                if (darkBiasGroup is not null && darkBias is not null)
                {
                    darkScale = (float)(lightSeconds / darkSeconds);
                    darkBiasSlug = darkBiasGroup.Key.Slug();
                    logger?.LogInformation(
                        "  [{Session}] dark scaled x{Scale:F3} ({DarkExp:F0}s dark -> {LightExp:F0}s lights) using bias {Bias}",
                        session.Id, darkScale, darkSeconds, lightSeconds, darkBiasGroup.Key.Slug());
                }
                else
                {
                    // Loud, because the alternative is the silent mis-subtraction this block exists
                    // to end, and the fix (shoot a bias at that camera/gain) is cheap and actionable.
                    logger?.LogWarning(
                        "  [{Session}] dark is {DarkExp:F0}s but lights are {LightExp:F0}s and no compatible bias exists to " +
                        "separate its offset from its thermal signal, so it is subtracted UNSCALED and dark current is " +
                        "mis-removed by ~{Pct:F0}%. Shoot a bias library at the dark's camera/gain.",
                        session.Id, darkSeconds, lightSeconds, Math.Abs(lightSeconds - darkSeconds) / darkSeconds * 100.0);
                }
            }
        }

        // Record WHICH masters these are. The run knows it here and nowhere else: an Image cannot
        // say what it was built from, so without this the only way to answer "which sessions used
        // this flat" is to re-run the whole bake.
        var provenance = new CalibrationProvenance(
            Dark: darkGroup?.Key.Slug(),
            Flat: flatGroup?.Key.Slug(),
            Bias: null,
            DarkBias: darkBiasSlug,
            PreCalibrated: preCalibrated == CalibrationApplied.None ? null : PreCalibration.Letters(preCalibrated));

        return new Calibrator(Bias: null, Dark: dark, Flat: flat, DarkScale: darkScale, DarkBias: darkBias)
        {
            Provenance = provenance.IsEmpty ? null : provenance
        }
            .EnsureValid();
    }

    /// <summary>Penalty for a gain mismatch. Sized deliberately: BELOW a grossly-wrong
    /// temperature+exposure alternative: on the reference archive the only choices for 60s/−5°C
    /// g121 lights are a 60s/−5°C g212 dark (this penalty, 200) and a 4.5s/+22°C g121 flat-wizard
    /// dark (~325), and the matched-exposure/temperature dark is the better of the two bad options; 
    /// but ABOVE any same-library temperature jitter, so a same-gain dark wins whenever one exists.</summary>
    private const double GainMismatchPenalty = 200.0;

    /// <summary>Half of <see cref="GainMismatchPenalty"/> when either side's gain is unknown (−1):
    /// a known-matching dark beats an unknown one, and an unknown beats a known mismatch.</summary>
    private const double GainUnknownPenalty = 100.0;

    /// <summary>Offset (black level) mismatch shifts the dark's pedestal, but is a smaller error
    /// than a gain mismatch (pattern amplitude): quarter weight.</summary>
    private const double OffsetMismatchPenalty = 50.0;
    private const double OffsetUnknownPenalty = 25.0;

    /// <summary>Score per YEAR of capture-date distance between a calibration epoch and the frames
    /// it would calibrate. Deliberately a TIE-BREAKER, not a physical axis: sized at one tenth of a
    /// single degree C (<see cref="TempPenalty"/> x10 = 10/degree), because the measured cost of
    /// staleness is tiny next to any physical mismatch -- new defects emerge at ~80 px/year on the
    /// reference sensor (~1.8% of the 18,393-px stable defect set over 4.3 years), while 1 C of
    /// temperature error mis-subtracts dark current by ~12%. So a four-year-old exact-temperature
    /// library still beats a fresh one that is 1 C off, and time only decides between epochs the
    /// physics cannot separate -- which, now that <see cref="CalibrationEpochs"/> splits re-shot
    /// libraries into distinct candidates, is exactly the choice that newly exists.</summary>
    internal const double TimePenaltyPerYear = 1.0;

    /// <summary>Distance of <see cref="TimePenaltyPerYear"/> charged when either side's capture
    /// date is unknown: a dated epoch at equal physics beats an undated one, and an undated epoch
    /// beats a dated one a couple of years away.</summary>
    internal const double TimeUnknownPenalty = 2.0;

    /// <summary>How far, in days, a flat whose cards cannot prove the light's optical train
    /// (<see cref="CalTrain.ProvesOpticsOf"/>) may lie from the lights and still be used. Being shot
    /// with the lights is then the only evidence the train was the same, so the window is a
    /// CAMPAIGN, not a staleness tolerance.
    ///
    /// <para>Measured on every SharpCap-era session in both bake roots (2026-09-17). A session's own
    /// flat set lies 0.03 to 1.97 days from its first light when it was shot with that night; a
    /// campaign's shared set lies further (the ASI533's Vela mosaic panels 5.9 to 7.0 days from their
    /// 2024-02-10 set, Seagull 4.1 days from the Rosette set, Oph 8.9 days from the "Cal Jun" set).
    /// The nearest flat from ANOTHER train that only the window can refuse lies 17.5 days away (the
    /// ASI585's 36 mm set against its 24 mm lights). Closer wrong trains exist (4.02 days on the
    /// ASI585, the Ha flat 12.03 days from Luminance lights), but each of those sessions has its own
    /// set nearer, and the nearest-first ordering picks it. Two weeks sits between 8.9 and 17.5.
    /// A tighter window is not the safer one: a session refused here falls through to whatever
    /// card-proven flat remains, which on the ASI533 is a narrowband set a year away.</para></summary>
    internal const double UnprovenFlatMaxDays = 14.0;

    /// <summary>How far a flat's filter is from the light's, as the leading ranking term. The same
    /// filter costs nothing; a filter stated on only ONE side costs 500, since nothing says it differs,
    /// unless it is the FLAT that states it and the flat was shot within <see cref="UnprovenFlatMaxDays"/>
    /// of the lights. Two stated filters that differ never reach here (<see cref="StatesAnotherFilter"/>).
    /// Treating "stated on one side" like "differs" is the optics mistake again: in
    /// Astro-Unsorted a session whose filter comes from a sidecar ("LPS") saw its own card-less flat
    /// from that morning as exactly as wrong as a narrowband set 575 days away, and the proven-train
    /// tier then chose the narrowband set.</summary>
    /// <remarks>
    /// <para>Against lights that state no filter, what the flat states is evidence only through its
    /// date. Shot in the lights' campaign, the flat's filter is most likely the lights' own, as the
    /// window already holds for an unproven train; shot a year away, a flat that names a filter is most
    /// likely another campaign's (the Rosette 2024-12-29 lights in Astro-Unsorted against a narrowband
    /// set on the same lens a year later). Charging it everywhere stopped being a proxy for "another
    /// campaign" once the curated flats all stated their filter: the 2024-02 Vela panels in
    /// Astro-Unsorted, which state none, moved from their 2024-02-10 set (0 to 7 days) to a card-less
    /// 2022-12-24 one (406 days) when the header merge wrote <c>IDAS LPS D3</c> into it (2026-10-01).</para>
    /// <para>Two unstated filters still cost nothing, as before the merge, so a card-proven flat keeps
    /// its tier over a card-less one against lights that state nothing either.</para>
    /// </remarks>
    /// <param name="days">Days between the flat and the lights (<see cref="DaysFromEpoch"/>); null when
    /// either is undated, which proves no campaign.</param>
    internal static double FlatFilterPenalty(MasterGroupKey flat, MasterGroupKey light, double? days)
    {
        if (flat.SameFilterAs(light))
        {
            return 0.0;
        }
        var flatStatesAloneInTheCampaign = light.FilterIdentity.Length == 0 && days <= UnprovenFlatMaxDays;
        return flatStatesAloneInTheCampaign ? 0.0 : 500.0;
    }

    /// <summary>
    /// Whether the flat and the lights both STATE a filter and the two differ: then the flat is the wrong
    /// optical train, filter included, and no rank can make it right.
    /// </summary>
    /// <remarks>
    /// A filter mismatch used to be only the leading RANK, so a session whose only candidate was another
    /// filter's flat still took it: the Uranus-C 2023-08-09 Lagoon, shot through a dual-band, was
    /// flat-fielded with the broadband Semi-APO set of 2023-07-29, which printed that filter's dust on it
    /// and left its own uncorrected. The owner's call, 2026-10-01: never. <c>tianwen stack</c> went on taking
    /// one where there was no other until 2026-12-29, when the owner said the same of it. A filter worked out
    /// from the colours of a night and written into its files (<c>docs/plans/filter-inference.md</c>) is stated
    /// like any other. One stated on one side only still ranks, because nothing says it differs.
    /// </remarks>
    internal static bool StatesAnotherFilter(MasterGroupKey flat, MasterGroupKey light) =>
        flat.FilterIdentity.Length > 0 && light.FilterIdentity.Length > 0 && !flat.SameFilterAs(light);

    /// <summary>
    /// How a flat stands against the lights it would divide, the better the smaller: the ONE order the dataset bake (<see cref="BestFlat"/>)
    /// and <c>tianwen stack</c> (<c>StackCalibration.BestFlat</c>) choose a flat by. The filter leads, then what the cards say of the optics,
    /// then the days between the two; gain and temperature only break a tie (<see cref="BestFlat"/> says why: a flat's own dark flats take
    /// its heat out, so a warm flat of the night is no worse for being warm).
    /// </summary>
    /// <remarks>
    /// <para>Neither ranks a flat of another stated filter (<see cref="StatesAnotherFilter"/>). Measured between the 54 flat runs of the owner's
    /// archive (2026-12-29), two by two: one through the same lens leaves 1.6 % rms on the middle pair, no flat at all 1.1 %, and one of another lens
    /// through the same filter 0.9 %, so the filter leads.</para>
    /// <para>The bake also refuses other optics, and unproven optics far from the lights (<see cref="IsFlatCandidate"/>). The stack's flats were put
    /// beside the lights by a person, so it takes the least bad of those, which is what the last step of <paramref name="Optics"/> is for.</para>
    /// </remarks>
    /// <param name="Filter">0 for the lights' own filter, 500 for one stated on one side only (<see cref="FlatFilterPenalty"/>).</param>
    /// <param name="Optics">0 where the cards prove the lights' optics, 1 where they do not say, 2 where they name others.</param>
    /// <param name="Days">Days between the flat and the lights, <see cref="TimeUnknownPenalty"/>'s years where either is undated, and <see cref="OtherFocalRatioDays"/> more for one shot at another f-number, by the share of the lights it differs from.</param>
    /// <param name="TieBreak">Gain and temperature.</param>
    internal readonly record struct FlatRank(double Filter, int Optics, double Days, double TieBreak) : IComparable<FlatRank>
    {
        public int CompareTo(FlatRank other) => (Filter, Optics, Days, TieBreak).CompareTo((other.Filter, other.Optics, other.Days, other.TieBreak));
    }

    /// <summary>The <see cref="FlatRank"/> of a flat for lights whose filter it does not contradict (<see cref="StatesAnotherFilter"/>).</summary>
    /// <param name="days">Days between the two; null where either is undated.</param>
    /// <param name="finished">The flat is another program's finished master (<see cref="FinishedMasterDays"/>).</param>
    /// <param name="atAnotherFocalRatio">The share of the lights, 0 to 1, taken at another f-number than the flat, by what both state (<see cref="FocalRatio.Differ"/>).</param>
    internal static FlatRank RankFlat(MasterGroupKey flat, CalTrain flatTrain, double? days, MasterGroupKey light, CalTrain lightTrain, bool finished, double atAnotherFocalRatio)
    {
        if (finished)
        {
            days += FinishedMasterDays;
        }

        return new FlatRank(
            FlatFilterPenalty(flat, light, days),
            !flatTrain.TrainCompatibleWith(lightTrain) ? 2 : flatTrain.ProvesOpticsOf(lightTrain) ? 0 : 1,
            (days ?? TimeUnknownPenalty * 365.25) + atAnotherFocalRatio * OtherFocalRatioDays,
            GainPenalty(flat, light) + TempPenalty(flat, light));
    }

    /// <summary>
    /// How much further from the lights a flat counts that was shot at another f-number than theirs, in days. Measured between the runs of one lens and filter (2026-12-30; green, the highest less the lowest
    /// over the frame): two at one f-number differ by 0.2 to 1.3 % within two months, two at f/3.2 and f/2.8 by 1.6 to 2.3 %, and one of the year before by 3.4 to 3.9 %, for dust moves. So a flat at the
    /// lights' own f-number goes before another for some months, and not for a year.
    /// </summary>
    internal const double OtherFocalRatioDays = 120;

    /// <summary>Days between <paramref name="target"/> and the group's capture span, zero inside it;
    /// null when either side is undated.</summary>
    internal static double? DaysFromEpoch(CalGroup g, DateTimeOffset target) => DaysFromSpan(g.EpochStart, g.EpochEnd, target);

    /// <summary>Days between <paramref name="target"/> and the span from <paramref name="start"/> to <paramref name="end"/>, zero inside
    /// it; null where the span or the target has no date.</summary>
    internal static double? DaysFromSpan(DateTimeOffset start, DateTimeOffset end, DateTimeOffset target)
    {
        if (start == default || target == default)
        {
            return null;
        }
        if (end == default)
        {
            end = start;
        }
        if (target >= start && target <= end)
        {
            return 0.0;
        }
        return (target < start ? start - target : target - end).TotalDays;
    }

    /// <summary>
    /// Whether a flat group may calibrate a light at all. The one gate, shared with
    /// <see cref="CalibrationCoverageReport"/> so its candidate counts cannot disagree with the pick.
    ///
    /// <para>Buildable, dimension-compatible, train-compatible, and not a filter the lights' own card
    /// contradicts (<see cref="StatesAnotherFilter"/>); then EITHER its cards
    /// prove the optics, OR it was shot within <see cref="UnprovenFlatMaxDays"/> of the lights. The
    /// second half is what the old wildcard lacked: an unknown card was taken as a match, so a flat
    /// with no train cards was a candidate for every light on that body, and temperature then picked
    /// among them.</para>
    /// </summary>
    /// <param name="unprovenDays">Null when the cards prove the train; otherwise the distance in
    /// days that admitted it, which <see cref="BestFlat"/> ranks on.</param>
    internal static bool IsFlatCandidate(
        CalGroup g, MasterGroupKey lightKey, CalTrain lightTrain, DateTimeOffset lightStart, out double? unprovenDays)
    {
        unprovenDays = null;
        if (!Buildable(g) || !DimensionCompatible(g.Key, lightKey) || !g.Train.TrainCompatibleWith(lightTrain)
            || StatesAnotherFilter(g.Key, lightKey))
        {
            return false;
        }
        if (g.Train.ProvesOpticsOf(lightTrain))
        {
            return true;
        }
        if (DaysFromEpoch(g, lightStart) is not { } days || days > UnprovenFlatMaxDays)
        {
            return false;
        }
        unprovenDays = days;
        return true;
    }

    /// <summary>Capture-date distance score between a calibration epoch and the frames it would
    /// calibrate; see <see cref="TimePenaltyPerYear"/>. <c>default</c> on either side means the
    /// date is unknown.</summary>
    internal static double TimePenalty(DateTimeOffset epoch, DateTimeOffset target) =>
        epoch == default || target == default
            ? TimeUnknownPenalty
            : Math.Abs((epoch - target).TotalDays) / 365.25 * TimePenaltyPerYear;

    /// <summary>
    /// How much further from what it calibrates a finished master of another program counts than its date says, in days: the one rule by which it
    /// stands behind raw frames, for a dark, a bias, a flat and a flat's pedestal, in the bake, the stack and the import page. Half a day: enough
    /// that the raw frames of its own night go before it whatever hour its card gives, and too little to put raw frames of another week before it.
    /// </summary>
    /// <remarks>It holds where the master states when its frames were taken. One that states only <c>DATE</c> is dated by the day it was made
    /// (<c>Image.Fits</c>), which is not before the capture and, of 16 of APP's that state both, up to 17 days after it: such a master can go
    /// before raw frames that were taken before the day it was made.</remarks>
    internal const double FinishedMasterDays = 0.5;

    /// <summary><see cref="FinishedMasterDays"/> in the currency of <see cref="TimePenalty"/>; 0 for raw frames.</summary>
    internal static double FinishedMasterPenalty(bool finished) => finished ? FinishedMasterDays / 365.25 * TimePenaltyPerYear : 0.0;

    /// <summary>How far off the flats a finished dark that states no temperature is taken to be as a flat's pedestal. Nothing says it was shot beside
    /// them, as raw frames at their exposure were: more than the 3 degrees the dark flats of the owner's uncooled nights lie off their flats, so those
    /// go first, and little enough that it still leaves less than a bias does. Nothing bounds that distance: raw dark flats more than 4 degrees warmer
    /// than their flats, or about 7.7 colder, lose to a finished one near enough in date.</summary>
    internal const double UnstatedFinishedDarkDegrees = 4.0;

    /// <summary>A light-dark must fall within this factor of the light's exposure to be a candidate.
    /// The pipeline DOES dark-scale now (see the dark-scaling block in <see cref="ResolveAsync"/>),
    /// so a mismatch inside this band is corrected rather than merely tolerated, but the band stays
    /// for two reasons: scaling by k multiplies the dark's read noise by k, so an unbounded ratio
    /// would trade a bias error for a noise one; and amp glow is not purely linear in exposure, so a
    /// far-off dark stays a bad subtraction however well its mean is scaled. Load-bearing: N.I.N.A. writes
    /// <b>dark-flats</b> (short darks matched to the FLAT exposure, e.g. 4.6s/6.7s) with
    /// <c>IMAGETYP=DARK</c>, only their <c>DARKFLAT\</c> folder distinguishes them, so without this
    /// gate a 6.7s dark-flat out-scores the matched-exposure 60s light-dark once gain is weighted, and
    /// silently calibrates 60s lights with a 9x-too-short frame. The stack pipeline sidesteps this by
    /// weighting exposure over gain in its matcher; the gate makes it explicit (and, with
    /// RequireDarkCalibration, a session whose only "dark" is a dark-flat is correctly skipped).</summary>
    internal const double ExposureCompatibleLow = 0.5;
    internal const double ExposureCompatibleHigh = 2.0;

    /// <summary>Best dark for a light: EXPOSURE-compatible first (see <see cref="ExposureCompatibleLow"/>
    ///; excludes dark-flats), same CAMERA (a dark is the body's own fixed pattern -- amp glow,
    /// unit-to-unit variation -- never borrowed across bodies even when they share a sensor model),
    /// dimension/sensor-compatible, then ranked by closest temperature, closest exposure (dark current
    /// scales with both), then matching gain/offset (a wrong-gain dark mis-scales the fixed pattern;
    /// see <see cref="GainMismatchPenalty"/>). Score ties break by ordinal <see cref="MasterGroupKey.Slug"/>
    /// so the pick never depends on dictionary / filesystem enumeration order (the build's determinism
    /// claim).</summary>
    /// <param name="lightKey">The session's key (<see cref="SessionKey"/>) where there is a session;
    /// <paramref name="light"/>'s own key otherwise.</param>
    internal static CalGroup? BestDark(List<CalGroup>? darks, FrameInfo light, bool requireGainMatch = true, double? maxTempDelta = null,
        MasterGroupKey? lightKey = null)
    {
        if (darks is null) return null;
        lightKey ??= MasterGroupKey.FromFrame(light);
        var lightCamera = CalTrain.Camera(light);
        CalGroup? best = null;
        var bestScore = double.PositiveInfinity;
        foreach (var g in darks)
        {
            // A raw group with <2 frames can never build a master (the median needs >=2), so it is
            // not a valid candidate -- selecting it would resolve to a null dark and, under
            // RequireDarkCalibration, wrongly skip a session that had a buildable (if worse-scoring)
            // dark. A foreign master group is exempt (a single already-integrated frame is served
            // directly). With requireGainMatch on, a KNOWN gain mismatch is a hard reject (not just a
            // score penalty) -- the "be strict" gate, so a wrong-gain dark is never silently used.
            if (!Buildable(g)
                || !ExposureCompatible(g.Key.Exposure, lightKey.Exposure)
                || !DimensionCompatible(g.Key, lightKey)
                || !g.Train.CameraCompatibleWith(lightCamera)
                || !GainCompatible(g.Key, lightKey, requireGainMatch)
                || !TemperatureCompatible(g.Key, lightKey, maxTempDelta)) continue;
            var score = TempPenalty(g.Key, lightKey) * 10.0
                + Math.Abs((g.Key.Exposure - lightKey.Exposure).TotalSeconds)
                + GainPenalty(g.Key, lightKey)
                + OffsetPenalty(g.Key, lightKey)
                + TimePenalty(g.EpochStart, light.Meta.ExposureStartTime)
                + FinishedMasterPenalty(g.IsMaster);
            if (score < bestScore || (score == bestScore && SlugBefore(g, best)))
            {
                bestScore = score;
                best = g;
            }
        }
        return best;
    }

    /// <summary>
    /// Of the darks of a light's own camera the one whose hot photosites stand in for a dark's that it has not (#453): any exposure, gain and temperature will do, since a
    /// photosite that is hot in one is hot in the others, but none is subtracted. Null where the archive has no dark of that camera.
    /// </summary>
    /// <param name="darks">The archive's darks.</param>
    /// <param name="light">A light of the session.</param>
    /// <param name="lightKey">The session's key, or null for the light's.</param>
    /// <param name="across">The dark already known: only of those asked beside it (<see cref="IsAskedAcross"/>); null for all.</param>
    internal static CalGroup? BestDefectDark(List<CalGroup>? darks, FrameInfo light, MasterGroupKey? lightKey = null, CalGroup? across = null)
    {
        lightKey ??= MasterGroupKey.FromFrame(light);
        CalGroup? best = null;
        var bestScore = double.PositiveInfinity;
        foreach (var g in darks ?? [])
        {
            if (Buildable(g) && (across is null || IsAskedAcross(g.Key, g.EpochStart, across.EpochStart, lightKey, light.Meta.ExposureStartTime))
                && DefectDarkPenalty(g.Key, g.EpochStart, lightKey, light.Meta.ExposureStartTime) is { } score
                && (score < bestScore || (score == bestScore && SlugBefore(g, best))))
            {
                (best, bestScore) = (g, score);
            }
        }
        return best;
    }

    /// <summary>
    /// What a dark costs as the map of a light's hot photosites, lower is better; null where it is another camera's or another read-out's. A dark whose camera is not
    /// named says nothing about this one.
    /// </summary>
    /// <remarks>
    /// It is how far the dark's heat, its exposure and its temperature together, lies from twice the light's, in doublings. Measured on the Seagull of 2022-02-05
    /// (240 s at -10 C, no dark of its own): of 321 dots that were hot photosites each of the camera's 23 darks, of 2022 to 2026, 30 s to 240 s, gain 100 to 252, held at least 307, those with
    /// one to six times the light's heat 309 to 320. Darks of under a second held 158 and 64. Three years further off cost three dots.
    /// </remarks>
    internal static double? DefectDarkPenalty(MasterGroupKey dark, DateTimeOffset darkDate, MasterGroupKey light, DateTimeOffset lightDate)
    {
        if (dark.Camera is not { Length: > 0 } || light.Camera is not { Length: > 0 } || !CameraCompatible(dark, light) || !DimensionCompatible(dark, light))
        {
            return null;
        }
        return HeatOff(dark, light) + (DefectDarkYear * TimePenalty(darkDate, lightDate));
    }

    // How far a dark's heat, its exposure and its temperature together, lies from twice the light's, in doublings.
    private static double HeatOff(MasterGroupKey dark, MasterGroupKey light)
    {
        var heat = dark.Exposure > TimeSpan.Zero && light.Exposure > TimeSpan.Zero
            ? Math.Log2(dark.Exposure / light.Exposure) + (dark.TemperatureC is { } own && light.TemperatureC is { } theirs ? (own - theirs) / DarkCurrentDoublingC : 0.0)
            : DefectDarkUnknownHeat;
        return Math.Abs(heat - 1.0);
    }

    // The dark taken after the night is asked beside another one, so one of a quarter of the light's heat to sixteen times it, or none: a shorter one holds too few of them, and a warmer one has its own.
    private const double DefectDarkAcrossHeatOff = 3.0;

    /// <summary>
    /// Whether a dark is asked beside the one of <paramref name="known"/> for the photosites that went bad between it and the lights of <paramref name="night"/>: the known one is from before the night
    /// and this one from after it, and its heat is near enough the lights'. Not asked where the known one is of those days itself or later, nor where a date is missing. The one rule for the dataset
    /// build and <c>tianwen stack</c>.
    /// </summary>
    /// <remarks>
    /// A photosite goes bad from one day to the next and stays so, which is why a dark from before the night adds nothing to one from after it. The Lobster, Prawn and Rim Nebula of 24 and
    /// 29 May 2022 have no dark of their own; the camera's darks of January and March hold nothing at some fifty places where each of their stacks has a dot, up to 1,400 noises high, and the one
    /// of July holds 147 of those 153 (#453).
    /// </remarks>
    internal static bool IsAskedAcross(MasterGroupKey dark, DateTimeOffset date, DateTimeOffset known, MasterGroupKey light, DateTimeOffset night)
        => date != default && known != default && night != default && (night - known).TotalDays > DefectDarkSameDays && date >= night
            && HeatOff(dark, light) <= DefectDarkAcrossHeatOff;

    // A dark that does not state its exposure is taken after every one that does; a year between it and the lights costs a fifth of a doubling.
    private const double DefectDarkUnknownHeat = -16.0, DefectDarkYear = 0.2;

    // A dark this many days from the lights or fewer knows the sensor as they saw it.
    private const double DefectDarkSameDays = 3.0;

    /// <summary>Best flat for a light: same OPTICAL TRAIN (camera + telescope + focal length -- a
    /// flat encodes this train's vignetting + dust, so a different scope / body / focal length flat
    /// is simply wrong), dimension/sensor-compatible, preferring the same filter (Name + Bandpass),
    /// then the flat shot nearest the lights, then matching gain and closest temperature as a
    /// tie-break (flat division normalises most of the gain away, but same-gain is still the better
    /// master when both exist). Exposure is irrelevant for flats; offset cancels in the flat
    /// normalisation. Ties break by ordinal slug, as for darks.
    ///
    /// <para><b>A flat whose cards cannot prove the train ranks BEHIND every flat whose cards can,
    /// and among its own kind the one shot nearest the lights wins</b> (see
    /// <see cref="IsFlatCandidate"/>). Temperature is the wrong axis there: it picked the Ha flat for
    /// Luminance lights 12 days away over their own flat the next day, because the Ha set happened
    /// to be shot 10 C nearer the lights' setpoint.</para>
    ///
    /// <para><b>And among card-proven flats the night decides too, never the temperature</b>
    /// (#307 #96). A flat lasts seconds and its own dark-flat removes the heat it gathered, so its
    /// temperature says nothing about its dust, while the days between it and the lights say what
    /// the dust had time to do. Ranked at 10 per degree, the ASI533's one L-Ultimate flat set shot
    /// cold (2026-01-21, -5.1 C against 20.9 to 27.0 C for every other night's) calibrated eighteen
    /// sessions up to 35 days away over their own sets, and two SY135 nights took a flat 265 days
    /// away over their same-night set. Temperature and gain now only break a tie between flats
    /// shot the same distance from the lights.</para></summary>
    /// <param name="lightKey">The session's key (<see cref="SessionKey"/>) where there is a session;
    /// <paramref name="light"/>'s own key otherwise.</param>
    internal static CalGroup? BestFlat(List<CalGroup>? flats, FrameInfo light, MasterGroupKey? lightKey = null)
    {
        if (flats is null) return null;
        lightKey ??= MasterGroupKey.FromFrame(light);
        var lightTrain = CalTrain.OpticalTrain(light);
        var lightRatio = FocalRatio.Of(light);
        var lightStart = light.Meta.ExposureStartTime;
        CalGroup? best = null;
        var bestRank = default(FlatRank);
        foreach (var g in flats)
        {
            // Unbuildable singletons are not candidates (see BestDark): a lone raw flat frame can't
            // build a master, so it must not out-rank a multi-frame flat and leave the session with
            // no flat at all. A foreign master flat is exempt (loaded directly).
            if (!IsFlatCandidate(g, lightKey, lightTrain, lightStart, out _)) continue;
            // The filter label decides first, for both kinds: a flat whose cards prove the lens but
            // state another filter must never outrank a same-night flat of the lights' own filter.
            // Then proven before date-admitted, then, within each kind, the days between the flat
            // and the lights (an undated flat sits as far out as TimeUnknownPenalty's years), and
            // only then gain and temperature, as a tie-break (FlatRank, which the stack ranks by too).
            var rank = RankFlat(g.Key, g.Train, DaysFromEpoch(g, lightStart), lightKey, lightTrain, g.IsMaster, FocalRatio.Differ(FocalRatio.Of(g.Frames[0]), lightRatio) ? 1 : 0);
            var order = best is null ? -1 : rank.CompareTo(bestRank);
            if (order < 0 || (order == 0 && SlugBefore(g, best)))
            {
                bestRank = rank;
                best = g;
            }
        }
        return best;
    }

    /// <summary>True when a dark's exposure is within <see cref="ExposureCompatibleLow"/>..
    /// <see cref="ExposureCompatibleHigh"/> of the light's, i.e. a plausible light-dark, not a
    /// dark-flat. A non-positive light exposure (unknown) disables the gate (accept any).</summary>
    internal static bool ExposureCompatible(TimeSpan dark, TimeSpan light)
    {
        var l = light.TotalSeconds;
        if (l <= 0) return true;
        var ratio = dark.TotalSeconds / l;
        return ratio >= ExposureCompatibleLow && ratio <= ExposureCompatibleHigh;
    }

    /// <summary>A group can serve a master when it is a foreign already-integrated master (a single
    /// frame is loaded directly) or it holds &gt;= 2 raw frames to combine. Guards the Best* candidate
    /// filters so an unbuildable raw singleton is never selected (which would resolve to a null master
    /// and, under RequireDarkCalibration, wrongly skip a session).</summary>
    /// <summary>
    /// Best pedestal to remove from a raw flat group before it is normalised: same CAMERA,
    /// dimension-compatible, ranked by closest temperature then matching gain/offset. Scored
    /// against the FLAT's own header, not the light's, because the offset being removed is the one
    /// the flat was recorded with.
    ///
    /// <para><b>Bias rather than dark-flat, deliberately.</b> At flat exposures the two are the
    /// same measurement: on the reference archive a 1.09 s dark-flat medians 784 ADU against the
    /// bias's 788, since dark current over a second on a cooled sensor is nil. Bias then wins on
    /// two counts. It needs no exposure match, so one library serves every flat set; and its
    /// <c>IMAGETYP</c> is trustworthy, whereas 2,220 of that archive's dark-flats are written as
    /// <c>DARK</c> and would have to be recovered by guessing from exposure. Preferring an
    /// exposure-matched dark-flat where one is unambiguously identifiable is a refinement, and it
    /// buys single-digit ADU.</para>
    /// </summary>
    /// <summary>
    /// Best bias for splitting a DARK into its electronic offset and its thermal signal, so the
    /// thermal part can be rescaled to the light's exposure. Matched to the dark, NOT to the light:
    /// the offset being separated belongs to the frame carrying it.
    ///
    /// <para>Camera identity is required for the same reason a dark is (fixed pattern and amp glow
    /// are unit-specific), and gain is weighted heavily because bias level tracks gain directly. A
    /// temperature difference matters far less here than for a dark, since the offset is a readout
    /// property rather than a thermal one, so it is scored but not gated.</para>
    /// </summary>
    internal static CalGroup? BestDarkBias(List<CalGroup>? biases, CalGroup darkGroup)
    {
        if (biases is null || darkGroup.Frames.Length == 0) return null;
        var dark = darkGroup.Frames[0];
        // The group's key, not its first frame's: it carries the SET's temperature (the run's median).
        var darkKey = darkGroup.Key;
        var darkCamera = CalTrain.Camera(dark);
        CalGroup? best = null;
        var bestScore = double.PositiveInfinity;
        foreach (var g in biases)
        {
            if (!Buildable(g) || !DimensionCompatible(g.Key, darkKey) || !g.Train.CameraCompatibleWith(darkCamera)) continue;
            // Gain dominates: a bias at the wrong gain has the wrong pedestal, which would put the
            // split in the wrong place and bias every scaled pixel. Temperature is a tiebreak, and
            // time (scored against the DARK being split, not the lights) separates re-shot bias
            // libraries the physics cannot.
            var score = GainPenalty(g.Key, darkKey) * 10.0 + TempPenalty(g.Key, darkKey)
                + TimePenalty(g.EpochStart, darkGroup.EpochStart) + FinishedMasterPenalty(g.IsMaster);
            if (score < bestScore || (score == bestScore && SlugBefore(g, best)))
            {
                best = g;
                bestScore = score;
            }
        }
        return best;
    }

    /// <summary>A frame that carries thermal signal may serve as a flat's pedestal only within this
    /// exposure ratio of the flat. The gate is applied by EXPOSURE and never by label, in both
    /// directions: it rescues the archive's mislabeled dark-flats (N.I.N.A. writes the 4.6 s / 6.7 s
    /// flat-matched sets as IMAGETYP=DARK) and it equally refuses a 300 s set that merely calls
    /// itself DARKFLAT. A frame shot at the flat's exposure IS a dark-flat whatever its header says,
    /// and a light-dark is never one.
    ///
    /// <para>Being out of gate means NO pedestal rather than a distant one, and that is the right
    /// trade even with nothing else available. The cost of no pedestal is a uniform offset left in
    /// the flat, and a flat is normalised, so a uniform term only compresses its dynamic range: on
    /// the pinned test case an 788 ADU offset moves a true 0.800 corner falloff to 0.804, a 0.5%
    /// vignetting error. The cost of a long dark is its AMP GLOW, a spatial pattern that divides
    /// into every light through the flat and cannot be normalised away. 0.5% beats that.</para></summary>
    internal const double FlatPedestalMaxExposureRatio = 4.0;

    /// <summary>Dark current roughly doubles every this many degrees C on a CMOS sensor. It is the
    /// conversion that lets a temperature mismatch be compared against an exposure mismatch at all,
    /// by expressing both in the same currency (see <see cref="FlatPedestalThermalError"/>).</summary>
    internal const double DarkCurrentDoublingC = 6.0;

    /// <summary>A per-degree weight that separates biases, which all carry the same t_flat. Only biases pay it: it is seconds whatever the flat's
    /// exposure, so charged to a dark flat too it put a bias before one 3 degrees off a flat of a few hundredths of a second.</summary>
    private const double FlatPedestalTempTiebreak = 0.01;

    /// <summary>The error a pedestal candidate leaves in the flat, expressed in SECONDS of the
    /// flat's own thermal signal at the flat's own temperature. This IS the ranking, because it is
    /// the whole physics of the choice: every candidate removes the offset, so what separates them
    /// is how much of the flat's thermal term survives, or how much foreign thermal signal is
    /// injected in its place.
    ///
    /// <para>A bias has no exposure and so scores exactly t_flat: it removes the offset and leaves
    /// the entire thermal term standing. An exposure- and temperature-matched dark-flat scores 0.
    /// What this buys over weighting temperature as a flat per-degree constant is the ORDER in the
    /// mismatched cases, which is where the preference actually has to hold: a dark-flat 1 C off
    /// still scores ~0.12 t_flat, an eighth of the bias's error, and must win. A constant per-degree
    /// weight made that 1 C outrank the entire thermal term on a 1 s flat and handed those sessions
    /// back to the bias.</para>
    ///
    /// <para>An unknown temperature on either side is read as matching rather than penalised. A
    /// frame shot at the flat's exposure was almost certainly shot beside it, and manufacturing a
    /// penalty for a missing header would push exactly those sessions onto a bias that is
    /// measurably worse.</para></summary>
    internal static double FlatPedestalThermalError(MasterGroupKey candidate, MasterGroupKey flat)
    {
        var candidateSeconds = candidate.Exposure.TotalSeconds;
        var flatSeconds = flat.Exposure.TotalSeconds;
        if (candidateSeconds <= 0.0) return flatSeconds;

        var scale = candidate.TemperatureC is { } candidateTemp && flat.TemperatureC is { } flatTemp
            ? Math.Pow(2.0, (candidateTemp - flatTemp) / DarkCurrentDoublingC)
            : 1.0;
        return Math.Abs(candidateSeconds * scale - flatSeconds);
    }

    /// <summary>What a pedestal candidate costs a flat, the least the best: the error it leaves (<see cref="FlatPedestalThermalError"/>), then gain,
    /// date and, for a bias, temperature, a hundredth of a second a degree. The bake (<see cref="BestFlatPedestal"/>) and <c>tianwen stack</c>
    /// both ask it.</summary>
    /// <remarks>
    /// <para>Raw frames with an exposure that state no temperature pay nothing for it, as <see cref="FlatPedestalThermalError"/> says, and nor does
    /// any where the flat states none. Until 2026-12-29 a tie-break charged them <see cref="TempPenalty"/>'s 100 degrees all the same, a whole
    /// second, and a bias went before the dark flats of every flat shorter than that.</para>
    /// <para>A finished dark that states none is taken to be <see cref="UnstatedFinishedDarkDegrees"/> off, so raw dark flats nearer their flats than
    /// that go before it and it goes before a bias of the same date. Like every finished master it stands behind raw frames by
    /// <see cref="FinishedMasterPenalty"/>.</para>
    /// </remarks>
    /// <param name="finished">The candidate is another program's finished master.</param>
    internal static double FlatPedestalScore(MasterGroupKey candidate, DateTimeOffset candidateDate, MasterGroupKey flat, DateTimeOffset flatDate, bool finished)
    {
        var isBias = candidate.Exposure <= TimeSpan.Zero;
        var assumed = finished && !isBias && candidate.TemperatureC is null
            ? flat.Exposure.TotalSeconds * (Math.Pow(2.0, UnstatedFinishedDarkDegrees / DarkCurrentDoublingC) - 1.0)
            : 0.0;
        return FlatPedestalThermalError(candidate, flat)
            + assumed
            + (isBias ? TempPenalty(candidate, flat) * FlatPedestalTempTiebreak : 0.0)
            + GainPenalty(candidate, flat)
            + TimePenalty(candidateDate, flatDate)
            + FinishedMasterPenalty(finished);
    }

    internal static CalGroup? BestFlatPedestal(List<CalGroup>? biases, List<CalGroup>? darkFlats, List<CalGroup>? darks, CalGroup flatGroup)
    {
        if ((biases is null && darkFlats is null && darks is null) || flatGroup.Frames.Length == 0) return null;
        var flat = flatGroup.Frames[0];
        // The group's key, not its first frame's: it carries the SET's temperature (the run's median).
        var flatKey = flatGroup.Key;
        var flatCamera = CalTrain.Camera(flat);
        CalGroup? best = null;
        var bestScore = double.PositiveInfinity;
        // ONE pool of biases, dark-flats and darks, ranked by the error each would leave behind
        // (FlatPedestalThermalError). The preference falls out of the ranking rather than being
        // asserted by a tier: a dark-flat that matches the flat's exposure scores ~0 against every
        // bias's t_flat, so it wins, and it keeps winning while its temperature mismatch costs less
        // than the whole thermal term the bias would leave. A mismatched dark-flat loses to a good
        // bias rather than injecting thermal signal the flat never accumulated.
        //
        // Every bias carries the same t_flat, so within an all-bias pool the ordering is exactly
        // what it was before dark-flats joined (temperature, then gain) via the tiebreak term.
        //
        // The exposure gate applies to anything carrying thermal signal, by exposure and never by
        // label, so a mislabeled dark-flat is rescued and a mislabeled light-dark is refused
        // symmetrically. A light-dark is therefore never scaled down onto a flat: it is not a
        // candidate at all, and the bias takes it.
        Consider(biases, exposureGate: false);
        Consider(darkFlats, exposureGate: true);
        Consider(darks, exposureGate: true);
        return best;

        void Consider(List<CalGroup>? candidates, bool exposureGate)
        {
            if (candidates is null) return;
            foreach (var g in candidates)
            {
                if (!Buildable(g) || !DimensionCompatible(g.Key, flatKey) || !g.Train.CameraCompatibleWith(flatCamera)) continue;
                if (exposureGate && !FlatPedestalExposureCompatible(g.Key.Exposure, flatKey.Exposure)) continue;
                var score = FlatPedestalScore(g.Key, g.EpochStart, flatKey, flatGroup.EpochStart, g.IsMaster);
                if (score < bestScore || (score == bestScore && SlugBefore(g, best)))
                {
                    bestScore = score;
                    best = g;
                }
            }
        }
    }

    internal static bool FlatPedestalExposureCompatible(TimeSpan candidate, TimeSpan flat)
    {
        var c = candidate.TotalSeconds;
        var f = flat.TotalSeconds;
        if (c <= 0 || f <= 0) return c <= f; // a zero-length candidate is bias-like: always safe
        var ratio = c > f ? c / f : f / c;
        return ratio <= FlatPedestalMaxExposureRatio;
    }

    private static bool Buildable(CalGroup g) => g.Frames.Length >= (g.IsMaster ? 1 : 2);

    /// <summary>The strict gain gate (RequireGainMatch, ON by default since 2026-08-17): when on, a dark whose gain is
    /// KNOWN and differs from the light's is rejected outright, so a wrong-gain dark can never be
    /// silently substituted. An unknown gain on either side stays a wildcard (a header-less library
    /// is not dropped) -- the same lenient-on-unknown policy the optical-train comparisons use. When
    /// off, gain only weights the score (see <see cref="GainPenalty"/>).</summary>
    internal static bool GainCompatible(MasterGroupKey g, MasterGroupKey light, bool requireGainMatch) =>
        !requireGainMatch || !(g.Gain >= 0 && light.Gain >= 0 && g.Gain != light.Gain);

    /// <summary>The strict temperature gate (opt-in via
    /// <see cref="DatasetBuildOptions.MaxDarkTemperatureDelta"/>): when set, a dark whose sensor
    /// temperature is KNOWN and further than the limit from the lights' is rejected outright rather
    /// than merely score-penalised. Without it temperature is only <see cref="TempPenalty"/>, which
    /// cannot exclude anything: when a badly-mismatched dark is the sole candidate it still wins,
    /// and the session is recorded as calibrated. An unknown temperature on either side stays a
    /// wildcard, matching how <see cref="GainCompatible"/> treats an unknown gain.</summary>
    private static bool TemperatureCompatible(MasterGroupKey g, MasterGroupKey light, double? maxTempDelta) =>
        maxTempDelta is not { } max
        || g.TemperatureC is not { } gt
        || light.TemperatureC is not { } lt
        || Math.Abs(gt - lt) <= max;

    // Internal rather than private: StackCalibration.Match consumes the same gates and
    // penalties, so the two paths' matching arithmetic cannot drift (the registrar collapse's
    // lesson applied to calibration matching).
    /// <summary>
    /// Whether a calibration group is read out as the light is: the same sensor type, channels and size, and no readout
    /// mode that disagrees. A mode is a hard gate, never a penalty: some modes keep the frame's size and change what the gain
    /// means or how the converter reads, and nothing else in the key would tell them apart. An unknown mode on either side
    /// stays a wildcard, as an unknown gain does (<see cref="GainCompatible"/>), so a library from software that writes no
    /// <c>READOUTM</c> is not dropped.
    /// </summary>
    internal static bool DimensionCompatible(MasterGroupKey g, MasterGroupKey light) =>
        g.SensorType == light.SensorType
        && g.ChannelCount == light.ChannelCount
        && g.Width == light.Width
        && g.Height == light.Height
        && ReadoutModeCompatible(g, light);

    /// <summary>
    /// Whether a calibration group is of the light's own camera: two cameras the frames name, and name differently, are never
    /// interchangeable (<see cref="CalTrain.CameraCompatibleWith"/>, the resolver's gate, asked of two keys: what the stack matches by).
    /// An unnamed camera on either side stays a wildcard, as an unknown gain does.
    /// </summary>
    internal static bool CameraCompatible(MasterGroupKey g, MasterGroupKey light) =>
        g.Camera is not { Length: > 0 } calibrationCamera
        || light.Camera is not { Length: > 0 } lightCamera
        || string.Equals(calibrationCamera, lightCamera, StringComparison.OrdinalIgnoreCase);

    internal static bool ReadoutModeCompatible(MasterGroupKey g, MasterGroupKey light) =>
        g.ReadoutMode is not { Length: > 0 } calibrationMode
        || light.ReadoutMode is not { Length: > 0 } lightMode
        || string.Equals(calibrationMode, lightMode, StringComparison.OrdinalIgnoreCase);

    internal static double TempPenalty(MasterGroupKey g, MasterGroupKey light) =>
        g.TemperatureC is { } gt && light.TemperatureC is { } lt ? Math.Abs(gt - lt) : 100.0;

    internal static double GainPenalty(MasterGroupKey g, MasterGroupKey light) =>
        g.Gain >= 0 && light.Gain >= 0
            ? g.Gain == light.Gain ? 0.0 : GainMismatchPenalty
            : GainUnknownPenalty;

    internal static double OffsetPenalty(MasterGroupKey g, MasterGroupKey light) =>
        g.Offset >= 0 && light.Offset >= 0
            ? g.Offset == light.Offset ? 0.0 : OffsetMismatchPenalty
            : OffsetUnknownPenalty;

    private static bool GainMismatch(MasterGroupKey g, MasterGroupKey light) =>
        g.Gain >= 0 && light.Gain >= 0 && g.Gain != light.Gain;

    private static bool OffsetMismatch(MasterGroupKey g, MasterGroupKey light) =>
        g.Offset >= 0 && light.Offset >= 0 && g.Offset != light.Offset;

    /// <summary>Deterministic tie-break: does <paramref name="g"/> order before the current best by
    /// ordinal slug? Two groups CAN tie exactly (e.g. two dark libraries differing only in a field
    /// the dark score ignores), and without this the winner would follow dictionary insertion /
    /// filesystem enumeration order.</summary>
    private static bool SlugBefore(CalGroup g, CalGroup? best) =>
        best is not null && string.CompareOrdinal(g.Key.Slug(), best.Key.Slug()) < 0;
}
