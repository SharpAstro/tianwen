using Microsoft.Extensions.Logging;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using TianWen.AI.Imaging.Onnx;
using TianWen.Lib;
using TianWen.Lib.Geometry;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Dataset;
using TianWen.Lib.Imaging.Degradation;
using TianWen.Lib.Imaging.StarRemoval;

namespace TianWen.AI.Imaging;

/// <summary>
/// The Stars mode (docs/plans/star-remover-training.md, R1): the clean tile is a session's starless plate, each draw the
/// plate plus injected stars and their own noise, and every injected star is recorded in <see cref="InjectionManifestFileName"/>.
/// </summary>
public static partial class DatasetDegradationExporter
{
    /// <summary>Every injected star, one row per draw.</summary>
    public const string InjectionManifestFileName = "injections.jsonl";

    /// <summary>Stars are placed this far past a cell's edge too, so a tile's edge cuts stars as a real tile's does.</summary>
    public const int InjectionMarginPx = 8;

    /// <summary>A star is rendered out to where its light falls below this fraction of the sky's noise at the master's depth.</summary>
    public const double InjectionFloorSigma = 0.02;

    /// <summary>With <see cref="Options.MeasureInjection"/>: the injected stars read back, one row per session.</summary>
    public const string InjectionMeasureFileName = "injection-measures.jsonl";

    /// <summary>An injected star is fitted back only at this significance in a channel (its peak over the sky's noise at the
    /// master's depth) and up to <see cref="MeasureMaxSignificance"/>, R1's prediction's band.</summary>
    public const double MeasureMinSignificance = 30.0;

    /// <summary>The upper end of the band <see cref="MeasureMinSignificance"/> opens.</summary>
    public const double MeasureMaxSignificance = 1000.0;

    /// <summary>
    /// One session's injected stars read back (docs/plans/star-remover-training.md, R1's predictions): each channel's fitted
    /// FWHM and beta over the drawn ones at the median (unsaturated stars in the significance band, isolated from the other
    /// injected stars), the fitted beta itself (the Gaussian arm's check), the injected saturated stars' plateaus and edges
    /// against the master's own (<see cref="InjectionMeasure.SaturatedShape"/>, one definition), the placement, and the
    /// pixels that passed a saturated star's clip in the noise-free render.
    /// </summary>
    public sealed record InjectionMeasureRow(
        string SessionId, string Placement, string Profile, int Draws, int Requested, int Placed,
        int[] Fitted, double[] FwhmRatio, double[] BetaRatio, double[] BetaFitted, double AxisRatioDrawn, double AxisRatioFitted,
        int InjectedSaturated, double InjectedPlateauPx, double InjectedEdgePx, int RealSaturated, double RealPlateauPx, double RealEdgePx,
        int ClipExceeded);

    /// <summary>What one session's draws collect for its <see cref="InjectionMeasureRow"/>.</summary>
    internal sealed class InjectionMeasures
    {
        public InjectionMeasures(int channels)
        {
            FwhmRatio = new List<double>[channels];
            BetaRatio = new List<double>[channels];
            BetaFitted = new List<double>[channels];
            for (var c = 0; c < channels; c++)
            {
                FwhmRatio[c] = new List<double>();
                BetaRatio[c] = new List<double>();
                BetaFitted[c] = new List<double>();
            }
        }

        public List<double>[] FwhmRatio { get; }

        public List<double>[] BetaRatio { get; }

        public List<double>[] BetaFitted { get; }

        public List<double> AxisRatioDrawn { get; } = new List<double>();

        public List<double> AxisRatioFitted { get; } = new List<double>();

        public List<SaturatedStarShape> Injected { get; } = new List<SaturatedStarShape>();

        public List<SaturatedStarShape> Real { get; } = new List<SaturatedStarShape>();

        public int Requested { get; set; }

        public int Placed { get; set; }

        public int ClipExceeded { get; set; }

        // Keyed by the drawn width as well as the channel: under --star-width-spread each star has a FWHM of its own, and the
        // reference a star is read back against is that of its own drawn width, not the first star's; its wing gain, which a
        // star shape (--star-shapes) sets by brightness, is in the key for the same reason.
        private readonly Dictionary<(int Channel, double FwhmPx, double Beta, double HaloLogGain), (double FwhmPx, double Beta)?> _reference = new();

        // What a star of this channel's profile is read back against: its drawn FWHM and beta for a Moffat or a Gaussian, the
        // noise-free fit of the profile alone for the field profile, which is no single Moffat (InjectionMeasure.ReferenceFit).
        public (double FwhmPx, double Beta)? ReferenceFor(int channel, StarProfile drawn)
        {
            if (drawn.Family != StarProfileFamily.Field)
            {
                return (drawn.FwhmPx, drawn.Beta);
            }
            var key = (channel, drawn.FwhmPx, drawn.Beta, drawn.HaloLogGain);
            if (!_reference.TryGetValue(key, out var reference))
            {
                reference = InjectionMeasure.ReferenceFit(drawn);
                _reference[key] = reference;
            }
            return reference;
        }
    }

    /// <summary>#2824: refuses a night whose drawn stars come out wider than <paramref name="maxSwelling"/> times its own faint stars.</summary>
    internal static void RefuseSwollenNight(string sessionId, FaintStarWidth.Reading swelling, double maxSwelling)
    {
        if (swelling.Swelling > maxSwelling)
        {
            throw new InvalidOperationException(string.Create(CultureInfo.InvariantCulture,
                $"{sessionId}: its drawn stars come out {swelling.Swelling:F2} times as wide as its own faint stars, over --max-field-swelling {maxSwelling}: its field profile was fitted on swollen bright stars (#2824)"));
        }
    }

    /// <summary>One injected star, in the cell's coordinates (pixel centres at integers), per channel where it varies. A
    /// <paramref name="Lobe"/> is part of the star before it (<see cref="InjectedStar.Lobe"/>): the eval does not score it.
    /// <paramref name="HaloGain"/> is each channel's wing factor where the export drew one (R2s2), null where it drew the
    /// measured profile. A <paramref name="Faint"/> star is one under the catalogue's limit, drawn from the master's luminosity
    /// function (S2); the field is written only when true, so an export without faint stars writes the rows it always did. A
    /// <paramref name="Giant"/> is #2292's giant saturated star (<see cref="Options.GiantStars"/>), written only when true.
    /// <paramref name="TopPx"/> (#2739) is a saturated star's or giant's clipped top (<see cref="ClippedTopMagnitude.TopRadiusPx"/>; a
    /// giant's is its designed one) and <paramref name="ListedV"/> the V its draw's catalogue lists it at (absent where it is not
    /// listed); both are written only when one of #2739's options is on (<see cref="RecordsTops"/>), so an export without them
    /// writes the rows it did.</summary>
    public sealed record InjectedStarRow(
        double X, double Y, double[] Amplitude, double[] FwhmPx, double[] Beta, double AxisRatio, double PositionAngleDeg,
        bool Saturated, double[]? ClipLevel, bool Lobe = false, double[]? HaloGain = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Faint = false,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] OuterHaloRow[]? OuterHalo = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Measured = false,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Giant = false,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SpikesRow? Spikes = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] PedestalRow? Pedestal = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? TopPx = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? ListedV = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool BesideBurnt = false);

    /// <summary>A star's diffraction spikes (<see cref="DiffractionSpikes"/>, R14), the same on every channel: the first line's
    /// angle in degrees, the lines through the centre, a line's centre value over the star's peak, its scale and fall-off along
    /// it, its FWHM across, where it ends (<see cref="DiffractionSpikes.TaperPx"/>; absent where it runs to the tile's edge), and how it
    /// opens (<see cref="DiffractionSpikes.FanRad"/>, degrees; absent for one width all along).</summary>
    public sealed record SpikesRow(double AngleDeg, int Lines, double Fraction, double AlphaPx, double Gamma, double WidthPx,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? TaperPx = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? FanDeg = null);

    /// <summary>A giant's pedestal (R14, <see cref="GiantStarDraw.Pedestal"/>): its flat level over the star's peak and the radius,
    /// pixels, where it has fallen to half of that.</summary>
    public sealed record PedestalRow(double Fraction, double HalfRadiusPx);

    /// <summary>One channel's outer halo (<see cref="TianWen.Lib.Imaging.StarRemoval.OuterHalo"/>, #1870) as drawn under a star: its
    /// rig's key, its centre value as a fraction of the star's peak, its scale radius in pixels and its Moffat exponent.</summary>
    public sealed record OuterHaloRow(string Rig, double Fraction, double AlphaPx, double Beta);

    /// <summary>One draw's injection: what was asked for, what was placed, and every star; on a synthetic background
    /// (R2d's D2), the knots its target keeps, the same in every draw of the cell; with channel relations (R2s2), whose
    /// relation the draw's stars took, as the plate stem it was measured on; with faint stars (S2), how many of them the tile's
    /// cap dropped, written only when any were; with the wing relation clamp (#1241), how many of the draw's stars had a channel's
    /// wing gain moved onto the real envelope's edge, written only when any were, and how many of those could not reach it within
    /// the gain's bounds and are still outside, written only when any are.</summary>
    public sealed record InjectionRow(
        string Tile, string SessionId, int CellX, int CellY, int Draw, string Placement, string Profile, int Requested, int Placed,
        bool SaturatedFallback, InjectedStarRow[] Stars, InjectedKnotRow[]? Knots = null, string? RelationFrom = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] KeptCoreRow? Core = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] int FaintCapped = 0,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] int WingClamped = 0,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] int WingUnreached = 0,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] BurntCoreRow? Burnt = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ReflectionNebulaRow? Reflection = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SyntheticGalaxyRow? Galaxy = null);

    /// <summary>A cell's synthetic galaxy (<see cref="SyntheticGalaxy"/>, R14), in the cell's coordinates, the same in every draw of
    /// it: its centre, its diameter, axis ratio and angle in degrees, its nucleus's FWHM, its bulge's effective radius and its disc's
    /// scale length in pixels, its bar's length (0 for none), its arms and their pitch in degrees, how many knots stand on them,
    /// the centre drawn in noise sigma, the centre per channel on the master's unit scale, and whether the ceiling held it lower.</summary>
    public sealed record SyntheticGalaxyRow(double X, double Y, double DiameterPx, double AxisRatio, double AngleDeg, double NucleusFwhmPx,
        double BulgeReffPx, double DiscScalePx, double BarLengthPx, int Arms, double PitchDeg, int Knots, double DrawnSigma, double[] Peak,
        bool Capped);

    /// <summary>A cell's reflection nebula (<see cref="ReflectionNebula"/>, M45), in the cell's coordinates, the same in every
    /// draw of it: the centre the giant stands at, the illumination's scale radius, the level 40 px out in the bluest channel's
    /// noise sigma, the texture's log-normal width, the streaks' angle in degrees and length ratio, and the colour per channel
    /// in noise sigma.</summary>
    public sealed record ReflectionNebulaRow(double X, double Y, double ScalePx, double LevelSigma, double Contrast, double StreakAngleDeg,
        double StreakRatio, double[] Colour,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? LightX = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? LightY = null);

    /// <summary>A cell's burnt-out emission core (<see cref="BurntCore"/>, #2642), in the cell's coordinates, the same in every
    /// draw of it: the window's centre, its Gaussian sigma along both axes in pixels, its major axis's angle in degrees, the
    /// first channel's drawn height over its clip, the scale the smoothed nebula was added at, that nebula's height at the
    /// centre in noise sigma before, which channel clips first, each channel's clip on the master's unit scale, how many
    /// pixels the noise-free core put at or past a clip, the lumps beside the main one and the dark lane's depth (0 for
    /// none).</summary>
    public sealed record BurntCoreRow(double X, double Y, double SigmaMajorPx, double SigmaMinorPx, double AngleDeg, double Over, double Gain,
        double NebulaSigma, int FirstClipped, double[] Clip, int ClippedPixels, int Lumps, double LaneDepth);

    /// <summary>A cell's kept core (<see cref="KeptCore"/>, #1658), in the cell's coordinates, the same in every draw of it:
    /// its FWHM across both axes in pixels, its major axis's angle in degrees, the bulge's share and scale, the peak drawn in
    /// noise sigma and the peak per channel on the master's unit scale, and whether the ceiling held it lower.</summary>
    public sealed record KeptCoreRow(double X, double Y, double FwhmMinorPx, double FwhmMajorPx, double AngleDeg, double BulgeShare,
        double BulgeScale, double DrawnSigma, double[] Peak, bool Capped);

    /// <summary>One knot of a synthetic background (<see cref="SyntheticBackground.Knot"/>), in the cell's coordinates: its
    /// widths in pixels, its major axis's angle in degrees and its peak per channel on the master's unit scale.</summary>
    public sealed record InjectedKnotRow(double X, double Y, double SigmaMajorPx, double SigmaMinorPx, double AngleDeg, double[] Peak);

    /// <summary>What the Stars mode reads once per run: the plates, the PSF store and, with R2s2, the channel relations.</summary>
    internal sealed class StarsContext
    {
        internal StarsContext(string platesDir, Dictionary<string, DatasetPsfNoiseReport.SessionPsf> psf, ChannelVariation? variation = null,
            Dictionary<string, StarShapeRow>? shapes = null, ChannelWingCut? wingCut = null, ChannelWingEnvelope? wingEnvelope = null,
            OuterHaloFit? outerHalos = null, ImmutableArray<(double Red, double Green, double Blue)> photoBetas = default,
            Dictionary<string, DatasetSessionLedger.SessionLedgerEntry>? ledger = null)
        {
            Ledger = ledger;
            PhotoBetas = photoBetas;
            OuterHalos = outerHalos;
            PlatesDir = platesDir;
            Psf = psf;
            Variation = variation;
            Shapes = shapes;
            WingCut = wingCut;
            WingEnvelope = wingEnvelope;
        }

        /// <summary>The per-rig outer halos fitted to <see cref="Options.OuterHaloPath"/>, or null for none.</summary>
        public OuterHaloFit? OuterHalos { get; }

        private readonly ConcurrentDictionary<string, byte> _outerHaloWarned = new(StringComparer.Ordinal);

        /// <summary>
        /// One outer halo per channel for <paramref name="rig"/>, or the default array without the option or for a rig the file
        /// lacks, which is said once.
        /// </summary>
        public ImmutableArray<OuterHalo> OuterHaloFor(string rig, int channels, ILogger? logger)
        {
            if (OuterHalos is not { } fit)
            {
                return default;
            }
            var halos = fit.For(rig, channels);
            if (halos.IsDefault && _outerHaloWarned.TryAdd(rig, 0))
            {
                logger?.LogWarning("[degrade] outer halo: the profile file has no {Channels}-channel reading for rig '{Rig}', so its stars are drawn with none", channels, rig);
            }
            return halos;
        }

        /// <summary>The channel wing relations the real masters span (<see cref="Options.ClampWingRelations"/>), or null for no clamp.</summary>
        public ChannelWingEnvelope? WingEnvelope { get; }

        /// <summary>The three betas of each colour master a held cell may take (<see cref="Options.StarBetaFromPhotos"/>), or the default array without it.</summary>
        public ImmutableArray<(double Red, double Green, double Blue)> PhotoBetas { get; }

        /// <summary>The bake's session ledger (<see cref="Options.GrainFromSensor"/> asks it which demosaic a master had), or null without that option.</summary>
        public Dictionary<string, DatasetSessionLedger.SessionLedgerEntry>? Ledger { get; }

        /// <summary>The wing cut every draw may take (<see cref="Options.ChannelWingCut"/>), or null for none.</summary>
        public ChannelWingCut? WingCut { get; }

        /// <summary>Each master's measured star shape (<see cref="Options.StarShapesPath"/>), or null for none.</summary>
        public Dictionary<string, StarShapeRow>? Shapes { get; }

        /// <summary>A session's measured star shape, or null without a shapes file; a session the file lacks is refused.</summary>
        public StarShapeRow? ShapeFor(string sessionId)
            => Shapes is null ? null
                : Shapes.TryGetValue(sessionId, out var row) ? row
                : throw new InvalidOperationException($"{sessionId}: the star-shapes file has no row for this session");

        public string PlatesDir { get; }

        public Dictionary<string, DatasetPsfNoiseReport.SessionPsf> Psf { get; }

        /// <summary>The measured channel relations every draw takes one of (<see cref="Options.ChannelRelationSessions"/>).</summary>
        public ChannelVariation? Variation { get; }

        public static async Task<StarsContext> OpenAsync(Options options, ILogger? logger, CancellationToken cancellationToken)
        {
            if (options.PlatesRoot is not { } platesRoot)
            {
                throw new ArgumentException("the Stars mode needs a starless-plates store (PlatesRoot)", nameof(options));
            }
            if (options.NoiseAnchor != NoiseAnchorKind.MasterCalibration)
            {
                // The injected stars' noise is the master's own at its depth, per channel: only the master's recorded
                // calibration says what that is (the sub anchors are on the subs' scales, the half pairs need the master's
                // cells, and the plate has none of its own).
                throw new ArgumentException("the Stars mode takes its noise from the master's recorded calibration (NoiseAnchor MasterCalibration)", nameof(options));
            }
            var platesDir = Path.Combine(platesRoot, "plates");
            if (!Directory.Exists(platesDir))
            {
                throw new DirectoryNotFoundException($"no plates folder in the starless-plates store {platesRoot}");
            }
            var psfPath = options.PsfStorePath ?? Path.Combine(options.BakeRoot, "stats", DatasetPsfStore.FileName);
            // A real pair draws no star and takes its FWHM from the plate's own field profile, so it needs no PSF store.
            var psf = options.RealPairs
                ? []
                : await DatasetPsfStore.ReadAsync(psfPath, logger, cancellationToken);
            if (!options.RealPairs && psf.Count == 0)
            {
                throw new FileNotFoundException("the PSF store is empty or missing; the injected stars take each channel's profile from it", psfPath);
            }
            if (options.StarShapesPath is not null && options.ChannelRelationSessions is not null)
            {
                // A master calibrated to its own stars keeps their shape; another master's relation would undo it.
                throw new ArgumentException("star shapes and channel relations are two arms; give one", nameof(options));
            }
            if (options.ClampWingRelations && options.StarShapesPath is null)
            {
                throw new ArgumentException("the wing relation clamp reads its envelope off the star-shapes file; give one", nameof(options));
            }
            if (options.ClampWingRelations && options.ChannelWingCut is not null)
            {
                throw new ArgumentException("a wing cut departs from the real envelope on purpose; the clamp would undo it", nameof(options));
            }
            if (options.ClampWingRelations && options.ChromaticWidthRatio is not null)
            {
                throw new ArgumentException("the wing relation clamp solves each wing against the master's own channel widths; it would not hold a star whose widths a chromatic width set", nameof(options));
            }
            if (options.ClampWingRelations && (options.StarBeta is not null || options.StarBetaDraw is not null))
            {
                throw new ArgumentException("the wing relation clamp solves each wing against the master's own profile; it would move the wings a held or drawn star beta set", nameof(options));
            }
            if (options.HaloOverPlate && !options.SaturatedMeasured)
            {
                throw new ArgumentException("the halo over the plate is read off the measured saturated stars; give SaturatedMeasured too", nameof(options));
            }
            if (options.HaloOverPlate && options.OuterHaloPath is not null)
            {
                throw new ArgumentException("the halo over the plate is the outer halo; it cannot be given with an OuterHaloPath", nameof(options));
            }
            if (options.BurntCores is { } burntShare)
            {
                if (!options.SyntheticBackground)
                {
                    throw new ArgumentException("a burnt core raises the synthetic background's own nebula; give SyntheticBackground too", nameof(options));
                }
                if (!BurntCores.IsShare(burntShare))
                {
                    throw new ArgumentOutOfRangeException(nameof(options), burntShare, "the share of cells with a burnt core is in (0, 1]");
                }
            }
            if (options.GiantStars is { Share: 0.0 } && options.ReflectionNebulae is null)
            {
                throw new ArgumentException("giant stars at a share of 0 stand only in reflection nebulae; give ReflectionNebulae too", nameof(options));
            }
            if (options.ReflectionNebulae is { } reflectionShare)
            {
                if (!options.SyntheticBackground || options.GiantStars is null)
                {
                    throw new ArgumentException("a reflection nebula is drawn into the synthetic background round a giant; give SyntheticBackground and GiantStars too", nameof(options));
                }
                if (!ReflectionNebulae.IsShare(reflectionShare))
                {
                    throw new ArgumentOutOfRangeException(nameof(options), reflectionShare, "the share of cells with a reflection nebula is in (0, 1]");
                }
            }
            if (options.SyntheticGalaxies is { } galaxyShare)
            {
                if (!options.SyntheticBackground)
                {
                    throw new ArgumentException("a synthetic galaxy is drawn into the synthetic background; give SyntheticBackground too", nameof(options));
                }
                if (!SyntheticGalaxies.IsShare(galaxyShare))
                {
                    throw new ArgumentOutOfRangeException(nameof(options), galaxyShare, "the share of cells with a galaxy is in (0, 1]");
                }
            }
            if (options.GalaxyPeakMax is { } galaxyPeakMax)
            {
                if (options.SyntheticGalaxies is null)
                {
                    throw new ArgumentException("the brightest galaxy centre shapes the synthetic galaxies; give SyntheticGalaxies too", nameof(options));
                }
                if (!SyntheticGalaxies.IsPeakSigmaTop(galaxyPeakMax))
                {
                    throw new ArgumentOutOfRangeException(nameof(options), galaxyPeakMax,
                        $"the brightest galaxy centre is finite and over the faintest, {SyntheticGalaxies.MinPeakSigma} sigma");
                }
            }
            if ((options.ReflectionOffset is not null || options.ReflectionWideColour || options.ReflectionThroughPsf) && options.ReflectionNebulae is null)
            {
                throw new ArgumentException("the offset, the wide colour and the blur shape the reflection nebulae; give ReflectionNebulae too", nameof(options));
            }
            if (options.ReflectionOffset is { } reflectionOffset && !ReflectionNebulae.IsOffset(reflectionOffset))
            {
                throw new ArgumentOutOfRangeException(nameof(options), reflectionOffset, "a reflection nebula's offset is min <= max in [0, 4] of its scales");
            }
            if (options.GiantStars is { OnBrightestBackground: true, OnFaintestBackground: true })
            {
                throw new ArgumentException("a giant stands on the brightest ground or the faintest, not both", nameof(options));
            }
            if (options.StarSpikeAngleDeg is { } spikeAngle && (!options.StarSpikes || !double.IsFinite(spikeAngle)))
            {
                throw new ArgumentException("a spike angle is the angle StarSpikes draws at; give StarSpikes too, and a finite angle", nameof(options));
            }
            if (options.SpikesByOptics)
            {
                if (options.StarSpikes || options.StarSpikeAngleDeg is not null)
                {
                    throw new ArgumentException("SpikesByOptics draws spikes by the optics; it is not given with StarSpikes or StarSpikeAngleDeg", nameof(options));
                }
                if (options.SpikeShare is { } spikeShare && !SpikesByOptics.IsShareRange(spikeShare))
                {
                    throw new ArgumentOutOfRangeException(nameof(options), spikeShare, "a spike share is 0 < min <= max <= 1");
                }
            }
            else if (options.SpikeShare is not null || options.SpikesAsMeasured || !options.SpikeOpticsOverrides.IsDefaultOrEmpty)
            {
                throw new ArgumentException("the optics overrides, the spike share and SpikesAsMeasured shape SpikesByOptics; give it too", nameof(options));
            }
            if (options is { SpikesAsMeasured: true, SpikeShare: not null })
            {
                throw new ArgumentException("SpikesAsMeasured puts the optics' rays on every star wide enough; it takes no spike share", nameof(options));
            }
            if (options.SpikesAsMeasured && !options.SpikeOpticsOverrides.IsDefaultOrEmpty
                && options.SpikeOpticsOverrides.FirstOrDefault(static o => o.Blades is { } blades && !SpikesByOptics.IsMeasured(blades)) is { } unmeasured)
            {
                throw new ArgumentException($"SpikesAsMeasured has the rays of lenses of eight and nine blades, not {unmeasured.Blades}", nameof(options));
            }
            if (options.GiantsListedBySize && (!options.Catalogue || options.GiantStars is null))
            {
                throw new ArgumentException("GiantsListedBySize lists the giants of GiantStars in the catalogue planes; give Catalogue and GiantStars too", nameof(options));
            }
            if (options.BurntCoreStar && (options.BurntCores is null || options.GiantStars is null || !options.SpikesByOptics || !options.Catalogue || !options.GiantsListedBySize))
            {
                throw new ArgumentException("BurntCoreStar draws a giant-shaped star beside each burnt core, spiked by the optics and listed by its size; give BurntCores, GiantStars, SpikesByOptics, Catalogue and GiantsListedBySize too", nameof(options));
            }
            Dictionary<string, StarShapeRow>? shapes = null;
            ChannelWingEnvelope? wingEnvelope = null;
            if (options.StarShapesPath is { } shapesPath)
            {
                shapes = await StarShape.ReadAllAsync(shapesPath, cancellationToken);
                if (shapes.Count == 0)
                {
                    throw new FileNotFoundException("the star-shapes file holds no master", shapesPath);
                }
                logger?.LogInformation("[degrade] star shapes measured on {Count} masters: each master's stars drawn at its real stars' wing gains", shapes.Count);
                if (options.ClampWingRelations)
                {
                    wingEnvelope = ChannelWingEnvelope.Read(shapes.Values);
                    logger?.LogInformation("[degrade] wing relation envelope over {Masters} masters (log light to green's, per channel, from / to): {Envelope}",
                        shapes.Count, wingEnvelope.InWords());
                }
            }
            ChannelVariation? variation = null;
            if (options.ChannelRelationSessions is { } relationSessions)
            {
                var pool = ImmutableArray.CreateBuilder<ChannelRelation>(relationSessions.Count);
                foreach (var session in relationSessions)
                {
                    var stem = DatasetTileExporter.Sanitize(session);
                    var path = StarlessFieldProfile.PathFor(platesDir, stem);
                    var field = await StarlessFieldProfile.ReadAsync(path, cancellationToken)
                        ?? throw new FileNotFoundException($"{session}: no field profile to measure its channel relation on", path);
                    pool.Add(ChannelRelation.Of(stem, field));
                }
                variation = new ChannelVariation(pool.ToImmutable());
                logger?.LogInformation("[degrade] channel relations measured on {Count} masters' field profiles, {Colour} of them in colour",
                    variation.Pool.Length, variation.Pool.Count(static r => r.Channels > 1));
            }
            ChannelWingCut? wingCut = null;
            if (options.ChannelWingCut is { } minFactor)
            {
                if (variation is not null)
                {
                    throw new ArgumentException("a wing cut and channel relations are two arms; give one", nameof(options));
                }
                wingCut = new ChannelWingCut(minFactor);
                logger?.LogInformation("[degrade] wing cut: {Share:P0} of the draws weaken one channel's wing by a factor from {Min} to 1",
                    ChannelWingCut.Share, minFactor);
            }
            if (options.ChromaticWidthRatio is { } chromaticRatio)
            {
                if (variation is not null || wingCut is not null)
                {
                    throw new ArgumentException("a chromatic width and channel relations or a wing cut are two arms; give one", nameof(options));
                }
                if (!ChromaticWidth.IsRatio(chromaticRatio))
                {
                    throw new ArgumentOutOfRangeException(nameof(options), chromaticRatio, "a chromatic width ratio is in [0.25, 4]");
                }
                logger?.LogInformation("[degrade] chromatic width: every star's channels but red drawn at {Ratio} times red's width", chromaticRatio);
            }
            if (options.StarBeta is { } heldBeta)
            {
                if (variation is not null || wingCut is not null)
                {
                    throw new ArgumentException("a held star beta and channel relations or a wing cut are two arms; give one", nameof(options));
                }
                if (!StarBeta.IsBeta(heldBeta))
                {
                    throw new ArgumentOutOfRangeException(nameof(options), heldBeta, "a held star beta is in [1.1, 20]");
                }
                logger?.LogInformation("[degrade] star beta: every star's channels drawn at Moffat beta {Beta}, their FWHM kept", heldBeta);
            }
            if (options.StarBetaDraw is { } betaDraw)
            {
                if (options.StarBeta is not null || variation is not null || wingCut is not null)
                {
                    throw new ArgumentException("a star beta draw and a held star beta, channel relations or a wing cut are two arms; give one", nameof(options));
                }
                logger?.LogInformation("[degrade] star beta draw: {Share:P0} of the cells at one beta in [{Low}, {High}], on any plate, red and blue within {Spread}x of green",
                    betaDraw.Share, betaDraw.Low, betaDraw.High, betaDraw.ChannelSpread);
            }
            if (options.GiantTopFromSession is { } topFactor && (options.GiantStars is null || !(topFactor >= 1.0)))
            {
                throw new ArgumentException($"GiantTopFromSession {topFactor} holds each session's giants to its own largest top, at least 1 times it; give GiantStars too");
            }
            if (options.RepairedMaxFill is { } maxFill && (!options.RepairedPlate || !(maxFill is > 0 and <= 1)))
            {
                throw new ArgumentException($"RepairedMaxFill {maxFill} is a share in (0, 1] of a repaired plate's cell (RepairedPlate)");
            }
            if (options.RepairedPlate && (!options.SyntheticBackground || options.BrightKnotsWide || options.NebulaKnots || options.Steering is not null))
            {
                throw new ArgumentException(
                    "a repaired plate is drawn onto as the synthetic background is, and has no texture or knots of its own; give SyntheticBackground, and no BrightKnotsWide, NebulaKnots or Steering",
                    nameof(options));
            }
            if (options.NoiseScale is { } noiseScale)
            {
                if (options.SyntheticBackground)
                {
                    throw new ArgumentException("a noise scale carries the plate's cell at more noise; a synthetic background has no plate", nameof(options));
                }
                if (!IsNoiseScale(noiseScale))
                {
                    throw new ArgumentOutOfRangeException(nameof(options), noiseScale, "a noise scale is in (1, 16]");
                }
                logger?.LogInformation("[degrade] noise scale: every plate cell carried at {Scale} times the master's noise, as if stacked from 1/{Frames} of its frames",
                    noiseScale, noiseScale * noiseScale);
            }
            if (options.Placement == InjectionPlacement.Anywhere && !options.SyntheticBackground)
            {
                throw new ArgumentException("stars placed anywhere land on the plate's own repairs, which only a synthetic background does not hold; give SyntheticBackground", nameof(options));
            }
            if (options.FaintStarFloor is { } faintFloor)
            {
                if (!options.SyntheticBackground)
                {
                    // The plate keeps the stars its builder left under the detection limit; more would count them twice.
                    throw new ArgumentException("the faint stars fill a synthetic background; the plate already holds its own", nameof(options));
                }
                if (options.Placement == InjectionPlacement.AtSite)
                {
                    throw new ArgumentException("the faint stars are placed at random, not at the catalogue's sites", nameof(options));
                }
                if (!(faintFloor >= LuminosityFunction.MinFloorSigma && faintFloor < LuminosityFunction.FitLowSigma))
                {
                    throw new ArgumentOutOfRangeException(nameof(options), faintFloor,
                        $"the faint stars' floor is in [{LuminosityFunction.MinFloorSigma}, {LuminosityFunction.FitLowSigma}) sigma");
                }
                if (!(options.FaintStarCap > 0 && double.IsFinite(options.FaintStarCap)))
                {
                    throw new ArgumentOutOfRangeException(nameof(options), options.FaintStarCap, "the faint stars' cap is a positive level in sigma");
                }
                logger?.LogInformation(
                    "[degrade] faint stars: each master's luminosity function extended below its catalogue down to {Floor} sigma, each tile's light under {Limit} sigma capped at {Cap} sigma",
                    faintFloor, LuminosityFunction.DetectionSigma, options.FaintStarCap);
            }
            OuterHaloFit? outerHalos = null;
            if (options.OuterHaloPath is { } haloPath)
            {
                outerHalos = await OuterHaloFit.ReadAsync(haloPath, cancellationToken);
                if (outerHalos.Rigs.Count == 0)
                {
                    throw new InvalidDataException($"the halo profile file {haloPath} holds no rig with a real clipped-star profile to fit");
                }
                foreach (var rig in outerHalos.Rigs.Order(StringComparer.Ordinal))
                {
                    logger?.LogInformation("[degrade] outer halo, {Fit}", outerHalos.InWords(rig));
                }
            }
            if (options.ColoursFromBright && options.StarLobes)
            {
                // A lobe IS a second-pass row, drawn as part of its bright star; a colour of its own would not be its star's.
                throw new ArgumentException("the colours from bright stars recolour every second-pass star, which is what a lobe travels as; give ColoursFromBright or StarLobes", nameof(options));
            }
            if (options.GrainFromSensor && (options.Shape != NoiseShape.Warped || options.ChannelNoiseCorrelation || options.ChannelNoiseStructure))
            {
                throw new ArgumentException("the grain of a demosaiced stack takes the warped shape's place and already carries what its colours share; give GrainFromSensor with Shape Warped and without ChannelNoiseCorrelation or ChannelNoiseStructure", nameof(options));
            }
            ImmutableArray<(double Red, double Green, double Blue)> photoBetas = default;
            if (options.StarBetaFromPhotos)
            {
                if (options.StarBetaDraw is not { ChannelSpread: 1.0 })
                {
                    throw new ArgumentException("the photos' betas are what a star beta draw's held cells take, in place of a channel spread; give StarBetaDraw without one", nameof(options));
                }
                photoBetas = await PhotoBetasAsync(options.BakeRoot, platesDir, psf.Keys, cancellationToken);
                if (photoBetas.IsEmpty)
                {
                    throw new InvalidOperationException($"no colour master outside the held-out sessions has a field profile in {platesDir} to take a star beta from");
                }
                logger?.LogInformation("[degrade] star beta draw: a held cell takes its three betas from one of {Photos} colour masters, the held-out ones left out", photoBetas.Length);
            }
            var ledger = options.GrainFromSensor
                ? await DatasetSessionLedger.ReadAsync(Path.Combine(options.BakeRoot, "stats", DatasetSessionLedger.FileName), logger, cancellationToken)
                : null;
            return new StarsContext(platesDir, psf, variation, shapes, wingCut, wingEnvelope, outerHalos, photoBetas, ledger);
        }

        // Each colour master's fitted betas, in the sessions' order so a draw is the same on every run. A flip side is its night's
        // own stars again, and a session the bake holds out gives nothing to a training tile, its wings included.
        private static async Task<ImmutableArray<(double Red, double Green, double Blue)>> PhotoBetasAsync(
            string bakeRoot, string platesDir, IEnumerable<string> sessions, CancellationToken cancellationToken)
        {
            var heldOut = DatasetSplitWriter.ReadPinned(Path.Combine(bakeRoot, DatasetSplitWriter.TestSessionsFileName)).ToHashSet(StringComparer.Ordinal);
            var betas = ImmutableArray.CreateBuilder<(double Red, double Green, double Blue)>();
            foreach (var session in sessions.Where(s => !s.Contains("|flip=", StringComparison.Ordinal) && !DatasetSplitWriter.NamesSession(heldOut, s)).Order(StringComparer.Ordinal))
            {
                if (await StarlessFieldProfile.ReadAsync(StarlessFieldProfile.PathFor(platesDir, DatasetTileExporter.Sanitize(session)), cancellationToken) is { Channels: { Length: 3 } c })
                {
                    betas.Add((c[0].Beta, c[1].Beta, c[2].Beta));
                }
            }
            return betas.ToImmutable();
        }

        public string PlatePath(string sessionId) => Path.Combine(PlatesDir, DatasetTileExporter.Sanitize(sessionId) + "_plate.fits");

        public string CataloguePath(string sessionId) => StarlessCatalogue.PathFor(PlatesDir, DatasetTileExporter.Sanitize(sessionId));

        public bool HasPlate(string sessionId) => File.Exists(PlatePath(sessionId)) && File.Exists(CataloguePath(sessionId));

        /// <summary>The plate builder's field profile beside the plate (<see cref="StarlessFieldProfile"/>).</summary>
        public string ProfilePath(string sessionId) => StarlessFieldProfile.PathFor(PlatesDir, DatasetTileExporter.Sanitize(sessionId));

        /// <summary>
        /// Each channel's FWHM and Moffat beta from the master's own profile fits. A channel the store could not measure takes
        /// the nearest measured channel's (the lower one on a tie): a line filter on a colour sensor leaves a channel too few
        /// stars to stack (the Rim Nebula's SII night has no blue profile), and its stars are still there to inject. Each
        /// borrowing is named in <paramref name="borrowed"/>; a session with no measured channel at all is refused.
        /// </summary>
        public (double Fwhm, double Beta)[] ChannelPsf(string sessionId, int channels, out string? borrowed)
        {
            borrowed = null;
            if (!Psf.TryGetValue(sessionId, out var record) || record.MasterProfiles is not { } profiles || profiles.Length != channels)
            {
                throw new InvalidOperationException($"{sessionId}: the PSF store has no per-channel master profile for this session");
            }
            static bool Measured(PsfProfileFit.Result? p) => p is { } r && r.Fwhm > 0 && r.MoffatBeta > 0;
            var result = new (double, double)[channels];
            for (var c = 0; c < channels; c++)
            {
                var source = -1;
                for (var d = 0; d < channels && source < 0; d++)
                {
                    if (c - d >= 0 && Measured(profiles[c - d]))
                    {
                        source = c - d;
                    }
                    else if (c + d < channels && Measured(profiles[c + d]))
                    {
                        source = c + d;
                    }
                }
                if (source < 0 || profiles[source] is not { } p)
                {
                    throw new InvalidOperationException($"{sessionId}: no channel has a measured master profile");
                }
                if (source != c)
                {
                    borrowed = (borrowed is null ? "" : borrowed + ", ") + $"channel {c} from channel {source}";
                }
                result[c] = (p.Fwhm, p.MoffatBeta);
            }
            return result;
        }
    }

    /// <summary>
    /// The stretch a stars session's pairs are written in (#1776): the plate's own parameters, or with
    /// <paramref name="fromMaster"/> the master's, the ones inference stretches that master with
    /// (<see cref="ChunkedNafnetRunner.InputStretchParameters"/>, the single source of both). <c>MtfStretch</c> anchors each
    /// channel on its minimum, and a plate's minimum sits in its few deepest subtraction holes, so the plate's sky stands
    /// further above its floor and the plate's stretch is gentler there: 1.9 to 3.8 times in red on 7 of the 8 validation
    /// sessions. Also returns, per channel, the master's MTF slope at its own sky over the plate's at the same pixel value,
    /// so every export measures that gap whichever stretch it writes.
    /// <para>With <paramref name="blackPointSigma"/> each side's black point lies that many sky-noise sigma under its own
    /// median (#2309) and not at its minimum; the plate's deepest holes then no longer set its stretch, and the ratio is
    /// read between the two stretches as they are written.</para>
    /// <para>With <paramref name="wellCovered"/> (<see cref="Options.StretchWellCovered"/>) every statistic of both sides, the
    /// black point, the median and the sky noise a depth is counted in, is read over the master's well-covered area alone
    /// (<paramref name="coverage"/>'s crop, else the autocrop estimate), or <paramref name="area"/> where the caller found it
    /// already: the one area the tiles were cut from, so the plate is never read over an estimate of its own. The plate lies on
    /// the master's grid.</para>
    /// </summary>
    internal static (float[] OrigMin, double[] Balances, double[] SkySlopeRatio) StarsStretch(
        string sessionId, Image master, float divisor, Image unitPlate, bool fromMaster, double? blackPointSigma = null,
        bool wellCovered = false, Image? coverage = null, PixelRect? area = null, double? blackPointQuantile = null)
    {
        var (plateApplied, plateMin, plateBalances) = ChunkedNafnetRunner.InputStretchParameters(unitPlate, unitPlate.AbsentPixels(), blackPointSigma,
            wellCovered, coverage, area, blackPointQuantile);
        if (!plateApplied || plateMin is null || plateBalances is null)
        {
            throw new InvalidOperationException($"{sessionId}: the starless plate did not read as linear, so it is not a valid injection target");
        }
        // A divisor of 1 leaves the master as it is (ToUnitRange's own rule), so only a scaled copy is ours to release.
        var scaled = divisor != 1f;
        var unitMaster = scaled ? DatasetTileExporter.ToUnitRange(master, divisor) : master;
        bool masterApplied;
        float[]? masterMin;
        double[]? masterBalances;
        try
        {
            (masterApplied, masterMin, masterBalances) = ChunkedNafnetRunner.InputStretchParameters(unitMaster, unitMaster.AbsentPixels(), blackPointSigma,
                wellCovered, coverage, area, blackPointQuantile);
        }
        finally
        {
            if (scaled)
            {
                unitMaster.Release();
            }
        }
        if (!masterApplied || masterMin is null || masterBalances is null)
        {
            throw new InvalidOperationException($"{sessionId}: the master did not read as linear, so its stretch cannot be measured");
        }
        var target = AiNafnetInputs.TargetMedian;
        var ratio = new double[plateMin.Length];
        for (var c = 0; c < ratio.Length; c++)
        {
            // The master's sky above its floor is where its stretch puts the target median; the MTF's inverse is the MTF at
            // the complementary balance.
            var skyAbove = Image.MidtonesTransferFunction(1.0 - masterBalances[c], target);
            var onPlate = Math.Max(0.0, masterMin[c] + skyAbove - plateMin[c]);
            ratio[c] = Image.MidtonesTransferFunctionSlope(masterBalances[c], skyAbove) / Image.MidtonesTransferFunctionSlope(plateBalances[c], onPlate);
        }
        return fromMaster ? (masterMin, masterBalances, ratio) : (plateMin, plateBalances, ratio);
    }

    private static async Task<SessionResult> ExportStarsSessionAsync(
        Options options,
        StarsContext stars,
        string sessionId,
        IReadOnlyList<CellSpec> cells,
        HashSet<(int X, int Y)>? extraCells,
        string outTileManifest,
        string outDegManifest,
        ImmutableArray<GalaxyNuclei.Nucleus> keptNuclei,
        ILogger? logger,
        CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();
        if (!RetainedMasterStore.TryRead(options.BakeRoot, sessionId, out var master, logger))
        {
            throw new IOException($"retained master for {sessionId} could not be read");
        }
        Image? plate = null;
        Image? unitPlate = null;
        Image? plateStretched = null;
        Image? masterStretched = null;
        Image? wellCoverage = null;
        try
        {
            if (!Image.TryReadFitsFile(stars.PlatePath(sessionId), out plate))
            {
                throw new IOException($"the starless plate of {sessionId} could not be read");
            }
            if (plate.Shape != master.Shape)
            {
                throw new InvalidOperationException($"{sessionId}: plate {plate.Shape} is not its master's shape {master.Shape}");
            }
            var catalogue = await StarlessCatalogue.ReadAsync(stars.CataloguePath(sessionId), cancellationToken);
            var channels = master.ChannelCount;
            var psf = stars.ChannelPsf(sessionId, channels, out var borrowed);
            if (borrowed is not null)
            {
                logger?.LogWarning("[degrade] {Session}: the PSF store measured no profile for {Borrowed}", sessionId, borrowed);
            }

            // The well-covered stretch (Options.StretchWellCovered): its area, and only the cells inside it.
            (wellCoverage, var wellArea, var wellCells, var wellExtra) = WellCoveredCells(options, sessionId, master, cells, extraCells, logger);
            var selected = SelectCells(options, sessionId, wellCells, wellExtra, static c => (c.X, c.Y));
            var slug = DatasetTileExporter.Sanitize(sessionId);
            var tilesDir = Path.Combine(options.OutDir, "tiles", slug);
            Directory.CreateDirectory(tilesDir);

            var masterPath = RetainedMasterStore.PathFor(options.BakeRoot, sessionId);
            var stackedFrames = ReadStackCount(masterPath);
            var strategy = DatasetGradientReport.ReadMasterCards(masterPath).Strategy;
            // The ledger has one entry a night; a night's flip sides were stacked with it, by the same recipe.
            var bakeRecipe = stars.Ledger?.GetValueOrDefault(DatasetSplitWriter.GroupIdOf(sessionId))?.RecipeVersion;
            var sessionOptions = SessionOptions(options, strategy, channels, bakeRecipe);
            if (options.GrainFromSensor)
            {
                logger?.LogInformation("[degrade] {Session}: grain {Grain} ({Strategy} master of {Channels} channels, bake recipe {Recipe})", sessionId,
                    sessionOptions.GrainFromSensor ? "from the sensor's mosaic" : "from the warped shape, not the sensor's",
                    strategy.Length > 0 ? strategy : "unlabelled", channels, bakeRecipe?.ToString(CultureInfo.InvariantCulture) ?? "unknown");
            }
            if (!stars.PhotoBetas.IsDefaultOrEmpty && sessionOptions.StarBetaDraw is { } heldBetas)
            {
                sessionOptions = sessionOptions with { StarBetaDraw = heldBetas with { Photos = stars.PhotoBetas } };
            }
            // The giants held to this session's own biggest stars (Options.GiantTopFromSession): every cell's draw, its giant's
            // keep-outs and the star beside a burnt core read the session's draw. A session with no saturated star that has a top
            // draws them at the least top a giant takes.
            if (options.GiantTopFromSession is { } topFactor && sessionOptions.GiantStars is { } sessionGiants)
            {
                var topPlanes = Enumerable.Range(0, channels).Select(c => master.GetChannelSpan(c).ToArray()).ToArray();
                var largestTop = ClippedTopMagnitude.LargestTopPx(topPlanes, master.Width, master.Height, catalogue);
                var held = sessionGiants.WithinSession(largestTop ?? 2.0, topFactor);
                sessionOptions = sessionOptions with { GiantStars = held };
                logger?.LogInformation("[degrade] {Session}: giants held to the session's largest real top {Top}: tops {Min:F1} to {Max:F1} px",
                    sessionId, largestTop is { } t ? t.ToString("F1", CultureInfo.InvariantCulture) + " px" : "(none read)", held.MinTopPx, held.MaxTopPx);
            }

            // The plate on its MASTER's scale, and both sides stretched with one set of parameters: the master's own by default
            // (StretchFromMaster), which is what inference stretches the master with (#1776), or the plate's (the target's, H6).
            var divisor = wellArea is { } area ? master.ModelInputDivisorWithin(area) : master.ModelInputDivisor;
            unitPlate = DatasetTileExporter.ToUnitRange(plate, divisor);
            var (origMin, balances, skySlopeRatio) = StarsStretch(sessionId, master, divisor, unitPlate, options.StretchFromMaster, options.BlackPointSigma,
                options.StretchWellCovered, wellCoverage, wellArea, options.BlackPointQuantile);
            logger?.LogInformation("[degrade] {Session}: stretched with the {Source}'s parameters, the black point {BlackPoint}; the master's slope at its sky over the plate's {Ratio}",
                sessionId, options.StretchFromMaster ? "master" : "plate",
                StarRemoverRunner.DescribeBlackPoint(options.BlackPointSigma, options.BlackPointQuantile),
                string.Join(" / ", skySlopeRatio.Select(static r => r.ToString("F2", CultureInfo.InvariantCulture))));
            plateStretched = unitPlate.MtfStretchWith(origMin, balances);
            // The photo beside each truth (Options.PhotoTiles): the master through the very stretch the truth and its draws take.
            if (options.PhotoTiles)
            {
                var unitMaster = DatasetTileExporter.ToUnitRange(master, divisor);
                masterStretched = unitMaster.MtfStretchWith(origMin, balances);
                if (!ReferenceEquals(unitMaster, master))
                {
                    unitMaster.Release();
                }
            }

            var absent = plate.AbsentPixels();
            // #1786: the master's recorded noise is read with its stars in; the plate's own reading bounds it from above too.
            LinearDegradation.NoiseCalibration[]? plateNoise = null;
            if (!options.NoiseAsRecorded && options.NoiseScale is null)
            {
                var stretches = new StretchedNoise.ChannelStretch[channels];
                for (var c = 0; c < channels; c++)
                {
                    stretches[c] = new StretchedNoise.ChannelStretch(balances[c], origMin[c]);
                }
                if (!StretchedNoise.TryEstimateCalibration(unitPlate, stretches, absent, out plateNoise))
                {
                    // As a plate too quiet to believe: the session is drawn at the recorded level, and says so.
                    logger?.LogWarning("[degrade] {Session}: the starless plate has no block to read its noise from; the session keeps the recorded level", sessionId);
                }
            }
            else if (options.NoiseScale is not null && !options.NoiseAsRecorded)
            {
                logger?.LogInformation("[degrade] {Session}: under a noise scale the level is the recorded one, not bounded by the plate's", sessionId);
            }
            // Synthetics S4: the plate is the master less its fitted stars, so its noise is the master's own, with most of the
            // shared light a faint star would add to a correlation taken out with the stars.
            var noiseCorrelation = options.ChannelNoiseCorrelation && channels > 1 ? ChannelNoiseCorrelation.Measure(unitPlate, absent) : null;
            if (noiseCorrelation is not null)
            {
                logger?.LogInformation("[degrade] {Session}: noise drawn correlated across channels as the plate's, {Correlation}{Shrunk}",
                    sessionId, noiseCorrelation.InWords(),
                    noiseCorrelation.Shrink < 1.0 ? string.Create(CultureInfo.InvariantCulture, $" (taken at {noiseCorrelation.Shrink:F2} to stay positive definite)") : "");
            }
            // Synthetics S4b: the same plate, read for each pair's correlation at every offset up to two pixels instead of at zero lag.
            if (options.ChannelNoiseStructure && options.ChannelNoiseCorrelation)
            {
                throw new InvalidOperationException("the noise's cross-structure and its zero-lag correlation are two arms; give one");
            }
            var noiseStructure = options.ChannelNoiseStructure && channels > 1 ? ChannelNoiseStructure.Measure(unitPlate, absent) : null;
            if (noiseStructure is not null)
            {
                logger?.LogInformation("[degrade] {Session}: noise drawn with the plate's cross-structure between channels, {Structure}{Shrunk}",
                    sessionId, noiseStructure.InWords(),
                    noiseStructure.Shrink < 1.0 ? string.Create(CultureInfo.InvariantCulture, $" (shrunk by {1.0 - noiseStructure.Shrink:P0} toward independent: the fit could not reach it)") : "");
            }
            // The field profile is the one every catalogued amplitude was fitted with; a plate store from before profiles were
            // kept has none, and drawing those amplitudes with another profile is what made saturated tops too wide.
            var field = await StarlessFieldProfile.ReadAsync(stars.ProfilePath(sessionId), cancellationToken);
            if (options.Profile == StarProfileFamily.Field && field is null)
            {
                throw new InvalidOperationException(
                    $"{sessionId}: the plate has no field profile ({stars.ProfilePath(sessionId)}); give the store its profiles with tianwen dataset starless-plates --profiles-only");
            }
            if (options.MaxFieldSwelling is { } maxSwelling)
            {
                if (field is null)
                {
                    throw new InvalidOperationException(
                        $"{sessionId}: the plate has no field profile ({stars.ProfilePath(sessionId)}) to read its drawn width from, --max-field-swelling; give the store its profiles with tianwen dataset starless-plates --profiles-only");
                }
                // #2824: the field profile is fitted on the night's brightest stars and every star is drawn with it, so a night
                // whose brightest stars are swollen draws all its stars that wide.
                var swelling = FaintStarWidth.Measure(catalogue, master, plate, field)
                    ?? throw new InvalidOperationException($"{sessionId}: too few isolated faint stars to read its drawn width against ({FaintStarWidth.MinFits} fits a channel needed, --max-field-swelling)");
                logger?.LogInformation("[degrade] {Session}: drawn stars over its faint stars {Ratios} (FWHM {Drawn} over {Faint} px, {Fits} fits)",
                    sessionId,
                    string.Join(" / ", Enumerable.Range(0, swelling.FaintFwhm.Length).Select(c => swelling.Ratio(c).ToString("F2", CultureInfo.InvariantCulture))),
                    string.Join(" / ", swelling.DrawnFwhm.Select(static w => w.ToString("F2", CultureInfo.InvariantCulture))),
                    string.Join(" / ", swelling.FaintFwhm.Select(static w => w.ToString("F2", CultureInfo.InvariantCulture))),
                    string.Join(" / ", swelling.FaintFits));
                RefuseSwollenNight(sessionId, swelling, maxSwelling);
            }
            if (options.SaturatedByLevel)
            {
                // Before anything reads the flag: the pools, the share, the halo, the spikes and the giants' relation all ask it.
                var reading = BurntOutLevel.Clear(catalogue, master, plate, InjectionPopulation.DrawnProfiles(field, psf), absent);
                catalogue = reading.Catalogue;
                if (reading.Levels.IsEmpty)
                {
                    logger?.LogWarning("[degrade] {Session}: {Flagged} stars flagged saturated, too few to read the burnt-out level from ({Rank} needed); drawn as without --saturated-by-level",
                        sessionId, reading.Flagged, BurntOutLevel.LevelRank);
                }
                else
                {
                    logger?.LogInformation("[degrade] {Session}: {Cleared} of {Flagged} stars flagged saturated never reach {Fraction:P0} of the burnt-out level ({Levels} above the sky); drawn as unsaturated",
                        sessionId, reading.Cleared, reading.Flagged, BurntOutLevel.LevelFraction,
                        string.Join(" / ", reading.Levels.Select(l => (l / divisor).ToString("F3", CultureInfo.InvariantCulture))));
                }
            }
            if (options.ColoursFromBright)
            {
                // After the burnt-out level, which turns bright stars into plain ones whose colours are measured well.
                var colours = StarColours.FromWellMeasured(catalogue, channels, new Random(options.Seed ^ 0x3c6ef372));
                catalogue = colours.Catalogue;
                logger?.LogInformation("[degrade] {Session}: {Recoloured} stars under {Significance:F0} sigma or beside a brighter one take the colour of one of {Donors} well measured ones",
                    sessionId, colours.Recoloured, StarColours.WellMeasuredFrom, colours.Donors);
            }
            var starShape = stars.ShapeFor(sessionId);
            if (starShape is not null)
            {
                logger?.LogInformation("[degrade] {Session}: wing gains per band {Gains}, from its real stars", sessionId,
                    string.Join("; ", starShape.Bands.Select(static b => string.Create(CultureInfo.InvariantCulture,
                        $"from {b.MinSignificance:F0}: {string.Join(" / ", b.Channels.Select(static c => c.WingGain.ToString("F2", CultureInfo.InvariantCulture)))}"))));
            }
            var population = InjectionPopulation.Build(catalogue, master, plate, 1.0 / divisor, psf, absent, field, options.StarLobes, starShape,
                options.FaintStarFloor, stars.WingEnvelope, outerHalo: stars.OuterHaloFor(selected.Count > 0 ? selected[0].Camera : "", channels, logger),
                measuredSaturated: options.SaturatedMeasured, haloOverPlate: options.HaloOverPlate, measuredBright: options.BrightMeasured,
                wholeDisc: options.SaturatedByLevel);
            if (options.BrightMeasured)
            {
                if (population.BrightSessionFellBack)
                {
                    logger?.LogWarning("[degrade] {Session}: fewer than {Min} unsaturated stars measured ({Fell} left on the field profile); drawn as without --bright-measured",
                        sessionId, InjectionPopulation.MinBrightMeasured, population.BrightFellBack);
                }
                else
                {
                    logger?.LogInformation("[degrade] {Session}: bright stars as the master shows them, {Measured} measured, {Fell} left on the field profile",
                        sessionId, population.BrightMeasured, population.BrightFellBack);
                }
            }
            if (options.HaloOverPlate)
            {
                if (population.HaloOverPlateStars > 0)
                {
                    logger?.LogInformation("[degrade] {Session}: the halo over the plate, read from {Stars} measured saturated stars", sessionId, population.HaloOverPlateStars);
                }
                else
                {
                    logger?.LogWarning("[degrade] {Session}: no halo over the plate, fewer than {Min} measured saturated stars with a readable stamp; drawn as without --halo-over-plate",
                        sessionId, InjectionPopulation.MinHaloOverPlateStars);
                }
            }
            if (options.SaturatedAtOwnShare)
            {
                logger?.LogInformation("[degrade] {Session}: saturated at its own share, {Share:P1} of its sites", sessionId, population.SaturatedShare);
            }
            if (stars.WingEnvelope is not null && !population.ClampsWingRelations)
            {
                logger?.LogWarning("[degrade] {Session}: the star-shapes file has no readable {Channels}-channel master, so its stars' wing relation is not clamped",
                    sessionId, channels);
            }
            if (population.Luminosity is { } luminosity)
            {
                logger?.LogInformation(
                    "[degrade] {Session}: luminosity function alpha {Alpha:F3} over {Fit} stars from {Lo} to {Hi} sigma; {Deficit:F0} stars lacking from {Floor} sigma, {Extra:P1} more than the {Counted} counted",
                    sessionId, luminosity.Alpha, luminosity.FitStars, LuminosityFunction.FitLowSigma, LuminosityFunction.FitHighSigma,
                    luminosity.Deficit, luminosity.FloorSigma, luminosity.ExtraPerCountedStar, luminosity.Counted);
            }
            if (options.StarLobes)
            {
                logger?.LogInformation("[degrade] {Session}: {Lobes} lobes carried with their stars; {Counted} of {Sites} subtracted sites counted",
                    sessionId, population.CarriedLobes, population.CountedSites, population.Sites);
            }
            // R16: the master's catalogue scene and its zero point, which every draw's catalogue planes are made from. Read before
            // the background, whose repair (#2288) leaves the scene's galaxies alone.
            var catalogueDraw = options.Catalogue
                ? await SessionCatalogueAsync(options, sessionId, master, divisor, field?.Luminance.Fwhm ?? psf.Average(static p => p.Fwhm), absent, logger, cancellationToken)
                : null;
            // R2d's D2: in place of the plate, a starless background from its coarse scales up (SyntheticBackground); or, with
            // RepairedPlate (#2288), the plate itself, repaired at its spots and nowhere else.
            SyntheticBackground? synthetic = null;
            if (options.SyntheticBackground && options.RepairedPlate)
            {
                var fwhm = field?.Luminance.Fwhm ?? psf.Average(static p => p.Fwhm);
                var catalogued = catalogueDraw?.Master.Galaxies ?? [];
                // The plate's own sources are cleared down to the floor the faint stars are drawn from, where that is lower.
                var sourceSigma = (float)Math.Min(PlateSources.DefaultThresholdSigma, options.FaintStarFloor ?? double.PositiveInfinity);
                var repair = PlateSpotRepair.Repair(unitPlate, absent, fwhm, catalogue, catalogued, DrawSeed(options.Seed, sessionId, 0, 0, -3), sourceSigma);
                try
                {
                    synthetic = SyntheticBackground.FromPlate(repair.Plate, fwhm);
                }
                finally
                {
                    repair.Plate.Release();
                }
                if (options.RepairedMaxFill is { } maxFill)
                {
                    // A crowded field's cell is mostly fill: picked again from the cells that are not, a listed one kept.
                    var crowded = wellCells.Where(c => repair.FilledShare(c.X, c.Y, c.TileSize) > maxFill).ToList();
                    if (crowded.Count > 0)
                    {
                        var before = selected.Count;
                        selected = SelectCells(options, sessionId, wellCells, wellExtra, static c => (c.X, c.Y), sampleFrom: [.. wellCells.Except(crowded)]);
                        logger?.LogInformation("[degrade] {Session}: {Crowded} of {Cells} cells more than {Max:P0} filled are never picked; {Selected} picked (was {Before})",
                            sessionId, crowded.Count, wellCells.Count, maxFill, selected.Count, before);
                    }
                }
                logger?.LogInformation(
                    "[degrade] {Session}: repaired plate as the background, {Share:P1} of it filled in {Spots} spots ({Flagged} of the builder's stars, each as far as its light reaches, {Leftovers} sources it left over {Sigma} sigma), {Protected} inside {Galaxies} of {Catalogued} catalogued galaxies left alone (one over half the frame protects nothing){Scene}, {NoStars} where the star catalogue has no star; {White} pixels took white grain, {Unfilled} left unfilled",
                    sessionId, repair.SpotShare, repair.Spots, repair.Flagged, repair.Leftovers, sourceSigma, repair.FlaggedProtected + repair.LeftoversProtected,
                    PlateSpotRepair.Protecting(catalogued, unitPlate.Width, unitPlate.Height).Count, catalogued.Length, catalogueDraw is null ? " (no catalogue read, so no galaxy protected)" : catalogueDraw.Master.Solved ? "" : " (no plate solution, so no galaxy protected)",
                    repair.NoStars, repair.WhitePixels, repair.Unfilled);
            }
            else if (options.SyntheticBackground)
            {
                synthetic = SyntheticBackground.Build(unitPlate, absent, field?.Luminance.Fwhm ?? psf.Average(static p => p.Fwhm), options.BrightKnotsWide,
                    steering: options.Steering, nebulaKnots: options.NebulaKnots);
                logger?.LogInformation("[degrade] {Session}: synthetic background, the plate's scales from {Kept} px kept{Knots}", sessionId, 1 << synthetic.FirstKept,
                    (synthetic.BrightKnotsWide ? ", compact knots kept faint" : "") + (synthetic.NebulaKnots ? ", knots drawn as the nebula's" : "")
                    + (synthetic.Steered is { } st ? string.Create(CultureInfo.InvariantCulture, $", steered {st.Strength},{st.Exponent},{st.Wander},{st.Fine}") : ""));
            }
            // #2739: a giant is listed at the V a real star of its clipped top has on this session.
            if (options.GiantsListedBySize && catalogueDraw is { Master.Solved: true } listedDraw)
            {
                var topPlanes = Enumerable.Range(0, channels).Select(c => master.GetChannelSpan(c).ToArray()).ToArray();
                var pairs = ClippedTopMagnitude.Match(topPlanes, master.Width, master.Height, catalogue, listedDraw.Master.Stars);
                var relation = ClippedTopMagnitude.Fit(pairs);
                catalogueDraw = listedDraw with { GiantRelation = relation };
                logger?.LogInformation("[degrade] {Session}: giants listed by size, {Matched} of {Saturated} saturated stars matched to the catalogue, {Relation}; tops and V: {Pairs}",
                    sessionId, pairs.Length, catalogue.Count(static s => s.Outcome == StarFitOutcome.Subtracted && s.Saturated), relation.Describe(),
                    string.Join(", ", pairs.OrderByDescending(static p => p.TopPx).Take(12).Select(static p => string.Create(CultureInfo.InvariantCulture, $"{p.TopPx:F1}px V{p.V:F1}"))));
            }
            // #1658: bright galaxy-like cores the target keeps, in a share of the synthetic background's cells.
            var keptCores = synthetic is not null && options.KeptCores
                ? new KeptCores(synthetic.Fwhm, KeptCores.RedderColours(population.Colours, channels), population.FallbackClips)
                : null;
            if (keptCores is not null)
            {
                logger?.LogInformation("[degrade] {Session}: kept cores in {Share:P0} of the cells, {Colours} redder colours to draw from",
                    sessionId, KeptCores.Share, keptCores.Colours.Length);
            }
            // #1658: a listed galaxy nucleus, the light the background's coarse part lacks there against the master, put back
            // into every cell's level (never more than the master holds over that coarse part), so the cell's input and target
            // hold it alike.
            Action<float[][], int, int, int>? putNuclei = null;
            if (synthetic is not null && !keptNuclei.IsDefaultOrEmpty)
            {
                var coarse = Enumerable.Range(0, synthetic.Channels).Select(synthetic.CoarsePlane).ToArray();
                var profiles = NucleusProfiles(sessionId, keptNuclei, master, divisor, unitTruth: null, coarse, logger);
                var inv = 1f / divisor;
                var width = master.Width;
                var height = master.Height;
                // A context export's window (R15) reaches past the frame, where a nucleus lacks nothing (NaN puts nothing back);
                // a cell inside the frame never asks there.
                putNuclei = (planes, size, x0, y0) => GalaxyNuclei.AddTo(profiles, planes, size, x0, y0,
                    (c, x, y) => x < 0 || y < 0 || x >= width || y >= height
                        ? float.NaN
                        : (master.GetChannelSpan(c)[(y * width) + x] * inv) - coarse[c].Span[(y * width) + x]);
            }
            // #2642: a burnt-out emission core, the cell's own brightest nebula raised past a channel's clip, in a share of the
            // synthetic background's cells; the clip is each channel's brightest pixel on the master's unit scale, where a
            // stack of this master clips.
            var burntCores = synthetic is not null && options.BurntCores is { } burntShare
                ? new BurntCores(synthetic.Fwhm, [.. population.FallbackClips.Select(static f => f / InjectionPopulation.FallbackClipFraction)], burntShare)
                : null;
            if (burntCores is not null)
            {
                logger?.LogInformation("[degrade] {Session}: burnt cores in {Share:P0} of the cells with nebula of {Min} sigma or more, clipped at {Clips}",
                    sessionId, burntCores.Share, BurntCores.MinNebulaSigma,
                    string.Join(" / ", burntCores.Clips.Select(static c => c.ToString("G4", CultureInfo.InvariantCulture))));
            }
            // M45: a nebula lit by a star round a centre in a share of the synthetic background's cells, the giant of every draw
            // standing at it.
            // The clip is a burnt core's: each channel's brightest pixel on the master's unit scale, where a stack of this master clips.
            var reflections = synthetic is not null && options.ReflectionNebulae is { } reflectionShare
                ? new ReflectionNebulae(reflectionShare, [.. population.FallbackClips.Select(static f => f / InjectionPopulation.FallbackClipFraction)])
                {
                    OffsetScales = options.ReflectionOffset ?? (0.0, 0.0),
                    WideColour = options.ReflectionWideColour,
                    PsfFwhmPx = options.ReflectionThroughPsf ? synthetic.Fwhm : null,
                }
                : null;
            if (reflections is not null)
            {
                logger?.LogInformation("[degrade] {Session}: reflection nebulae in {Share:P0} of the cells, {MinLevel} to {MaxLevel} sigma {At} px from the star{Offset}{Colour}{Blur}",
                    sessionId, reflections.Share, ReflectionNebulae.MinLevelSigma, ReflectionNebulae.MaxLevelSigma, ReflectionNebulae.ReferenceRadiusPx,
                    reflections.OffsetScales.Max > 0.0 ? string.Create(CultureInfo.InvariantCulture, $", lit from {reflections.OffsetScales.Min} to {reflections.OffsetScales.Max} scales away") : "",
                    reflections.WideColour ? ", coloured blue to brown" : "",
                    reflections.PsfFwhmPx is { } blur ? string.Create(CultureInfo.InvariantCulture, $", blurred by the stars' {blur:F2} px") : "");
            }
            // R14: the session's diffraction spikes, at the angle its own brightest saturated stars show; none where they show none.
            StarSpikeDraw? spikeDraw = null;
            if (options.StarSpikes && options.StarSpikeAngleDeg is { } givenAngle)
            {
                spikeDraw = new StarSpikeDraw(givenAngle * Math.PI / 180.0, synthetic?.Fwhm ?? psf.Average(static p => p.Fwhm));
                logger?.LogInformation("[degrade] {Session}: diffraction spikes at the given {Angle:F1} deg", sessionId, givenAngle);
            }
            else if (options.SpikesByOptics)
            {
                spikeDraw = ChooseSpikesByOptics(options, sessionId, master, channels, catalogue, absent, synthetic?.Fwhm ?? psf.Average(static p => p.Fwhm), logger);
            }
            else if (options.StarSpikes)
            {
                var spikePlanes = Enumerable.Range(0, channels).Select(c => master.GetChannelSpan(c).ToArray()).ToArray();
                var brightest = catalogue
                    .Where(static s => s.Outcome == StarFitOutcome.Subtracted && s.Saturated && float.IsFinite(s.X) && float.IsFinite(s.Y)
                        && s.ChannelAmplitudes.Length > 0 && s.ChannelAmplitudes.All(float.IsFinite))
                    .OrderByDescending(static s => s.ChannelAmplitudes.Max())
                    .Select(static s => ((double)s.X, (double)s.Y));
                var reading = StarSpikeDraw.Read(spikePlanes, master.Width, master.Height, absent, brightest);
                if (reading is { ShowsSpikes: true })
                {
                    spikeDraw = new StarSpikeDraw(reading.AngleRad, synthetic?.Fwhm ?? psf.Average(static p => p.Fwhm));
                    logger?.LogInformation("[degrade] {Session}: diffraction spikes at {Angle:F1} deg, {Stars} stars agreeing ({Coherence:F2}), median significance {Z:F1}",
                        sessionId, reading.AngleRad * 180.0 / Math.PI, reading.Stars, reading.Coherence, reading.MedianSignificance);
                }
                else if (reading is not null)
                {
                    logger?.LogInformation("[degrade] {Session}: its bright stars show no diffraction spikes they agree on ({Stars} stars at {Coherence:F2}, " +
                        "{Angle:F1} deg, median significance {Z:F1}; {MinStars} at {MinCoherence:F2} needed), so none are drawn",
                        sessionId, reading.Stars, reading.Coherence, reading.AngleRad * 180.0 / Math.PI, reading.MedianSignificance, StarSpikeDraw.MinStars, StarSpikeDraw.MinCoherence);
                }
                else
                {
                    logger?.LogInformation("[degrade] {Session}: its bright stars show no diffraction spikes, so none are drawn", sessionId);
                }
            }
            // R14: a galaxy with structure, kept whole in the target, in a share of the synthetic background's cells; its ceiling a
            // kept core's (the population's fallback clip).
            var galaxies = synthetic is not null && options.SyntheticGalaxies is { } galaxyShare
                ? new SyntheticGalaxies(galaxyShare, synthetic.Fwhm, KeptCores.RedderColours(population.Colours, channels),
                    SyntheticGalaxies.BluerColours(population.Colours, channels), population.FallbackClips,
                    options.GalaxyPeakMax ?? SyntheticGalaxies.MaxPeakSigma)
                : null;
            if (galaxies is not null)
            {
                logger?.LogInformation("[degrade] {Session}: synthetic galaxies in {Share:P0} of the cells, {MinD} to {MaxD} px across, {MinPeak} to {MaxPeak} sigma at the centre",
                    sessionId, galaxies.Share, SyntheticGalaxies.MinDiameterPx, SyntheticGalaxies.MaxDiameterPx, SyntheticGalaxies.MinPeakSigma, galaxies.PeakSigmaTop);
            }
            var drawnWith = options.Profile == StarProfileFamily.Field && field is { } f
                ? f.Channels.Select(static p => string.Create(CultureInfo.InvariantCulture, $"{p.Fwhm:F2} px b{p.Beta:F2} + table {p.Table.Length}"))
                : psf.Select(static p => string.Create(CultureInfo.InvariantCulture, $"{p.Fwhm:F2} px b{p.Beta:F2}"));
            logger?.LogInformation(
                "[degrade] {Session}: {Sites} subtracted sites, {Pool} stars to draw brightness from, {Saturated} saturated, {Moments} measured for elongation, {Refused} diverged fits refused, {TooFaint} under the faintest drawn left out; {Family} profile {Psf}",
                sessionId, population.Sites, population.AmplitudePool, population.SaturatedPool, population.MomentPool, population.Refused, population.TooFaint, options.Profile,
                string.Join(" / ", drawnWith));

            var measures = options.MeasureInjection ? new InjectionMeasures(channels) : null;
            if (measures is not null)
            {
                // The master's own saturated stars, read as the injected ones will be, on its luminance.
                var lum = Luminance(master);
                foreach (var star in catalogue)
                {
                    if (InjectionPopulation.InSaturatedPool(star, channels)
                        && InjectionMeasure.SaturatedShape(lum, master.Width, master.Height, star.X, star.Y) is { } shape)
                    {
                        measures.Real.Add(shape);
                    }
                }
            }

            var tileRows = ImmutableArray.CreateBuilder<DatasetTileExporter.TileManifestRow>();
            var degRows = ImmutableArray.CreateBuilder<DegradationRow>();
            var injectionRows = ImmutableArray.CreateBuilder<InjectionRow>();
            var halfDiagonal = Math.Sqrt(((double)master.Width * master.Width) + ((double)master.Height * master.Height)) / 2.0;
            var cleanTiles = 0;
            var degradedTiles = 0;

            // One cell: its clean tile and its draws, written to files of its own, and the rows they make, returned rather than
            // appended. Everything a cell reads (the plate, the population, the background, the stretch) is read only, and every
            // number it draws comes from its own seeds (DrawSeed of the cell and the draw), so the cells run in any order or at
            // once and make the same files; their rows are gathered in the cells' order below, so the manifests are the ones the
            // one-at-a-time loop wrote, byte for byte (#2688). The injection measures are one accumulator across the cells, so a
            // run that keeps them takes the cells one at a time.
            CellExport ExportCell(CellSpec cell)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var origin = new PixelPoint(cell.X, cell.Y);
                var cleanFile = $"x{cell.X}_y{cell.Y}_{FrameClean}{DatasetTileExporter.TileExtension}";
                var calibrations = CellMasterCalibration(cell, channels, stackedFrames)
                    ?? throw new InvalidOperationException($"{sessionId}: cell x{cell.X} y{cell.Y} has no master row with a recorded calibration");
                var masterDepth = 1.0 / Math.Sqrt(Math.Max(1, stackedFrames));
                // The scene (a synthetic background's knots and kept cores) keeps the recorded level its ranges were set against.
                var recorded = calibrations;
                double[]? plateNoiseRatio = null;
                if (plateNoise is not null)
                {
                    calibrations = StretchedNoise.BoundedByPlate(calibrations, plateNoise, masterDepth, out var ratios);
                    plateNoiseRatio = ratios;
                }
                var cellTiles = new List<DatasetTileExporter.TileManifestRow>(options.Draws + 1);
                var cellDegradations = new List<DegradationRow>(options.Draws);
                var cellInjections = new List<InjectionRow>(options.Draws);
                // R15: a context export draws the cell over its window (`drawn`) and cuts the tile from the window's middle. A source
                // drawn once per cell is placed in the tile (`cell`) as a tile drawn alone places it, with what it keeps off, and its
                // light is laid into the window; every name, seed and row is the tile's.
                var context = options.ContextPx is { } contextPx && options.ContextDown is { } contextDown
                    ? ContextDraw.For(cell.X, cell.Y, cell.TileSize, master.Width, master.Height, contextPx, contextDown, options.ContextMarginPx)
                    : null;
                var drawn = context is null ? cell : cell with { X = context.X, Y = context.Y, TileSize = context.Size };
                float[][]? background = null;
                var knots = ImmutableArray<SyntheticBackground.Knot>.Empty;
                KeptCore? core = null;
                BurntCore? burnt = null;
                ReflectionNebula? reflection = null;
                SyntheticGalaxy? galaxy = null;
                float[][]? plateCell = null;
                double cleanMad;
                if (synthetic is not null)
                {
                    // #2642 with #1658: a cell that holds a listed nucleus draws no burnt core. A burnt core raises the cell's
                    // brightest nebula, which on a galaxy is its inner disc, so it would clip the very region the nucleus cell is
                    // there to teach (the composed proof export of 2026-12-07 put one 46 px from M83's nucleus at 2.5 times the clip).
                    // Nor a reflection nebula, whose giant would stand beside the nucleus, nor a synthetic galaxy (R14) beside the
                    // real one.
                    var holdsNucleus = HoldsNucleus(keptNuclei, cell.X, cell.Y, cell.TileSize);
                    (background, knots, core, burnt, reflection, galaxy, cleanMad) = SyntheticCell(sessionOptions, synthetic, unitPlate, absent, drawn, calibrations, masterDepth,
                        stackedFrames, DrawSeed(options.Seed, sessionId, cell.X, cell.Y, -1), origMin, balances,
                        Path.Combine(tilesDir, cleanFile), Path.Combine(tilesDir, SigmaPathFor(cleanFile)), sessionId, keptCores, noiseCorrelation, noiseStructure,
                        sceneCalibrations: recorded, nuclei: putNuclei, burntCores: holdsNucleus ? null : burntCores,
                        reflections: holdsNucleus ? null : reflections,
                        reflectionKeepOut: sessionOptions.GiantStars is { } giantsForNebula
                            ? (b, k) => GiantKeepOuts(giantsForNebula, b, k, keptNuclei, cell.X, cell.Y, cell.TileSize)
                            : null,
                        galaxies: holdsNucleus ? null : galaxies, context: context);
                }
                else if (options.NoiseScale is { } scale)
                {
                    plateCell = NoisedPlateCell(sessionOptions, unitPlate, absent, cell, calibrations, masterDepth, stackedFrames, scale,
                        DrawSeed(options.Seed, sessionId, cell.X, cell.Y, -2), noiseCorrelation, noiseStructure);
                    cleanMad = WriteNoisedCleanTile(plateCell, cell.TileSize, unitPlate, origMin, balances, calibrations, masterDepth * scale,
                        Path.Combine(tilesDir, cleanFile), Path.Combine(tilesDir, SigmaPathFor(cleanFile)), sessionId);
                }
                else
                {
                    cleanMad = DatasetTileExporter.WriteTile(plateStretched, origin, cell.TileSize, Path.Combine(tilesDir, cleanFile), sessionId);
                    WriteMasterSigmaTile(unitPlate, origin, cell.TileSize, origMin, balances, calibrations, masterDepth,
                        Path.Combine(tilesDir, SigmaPathFor(cleanFile)));
                }
                cellTiles.Add(new DatasetTileExporter.TileManifestRow(
                    Tile: $"tiles/{slug}/{cleanFile}", SessionId: sessionId, Camera: cell.Camera, Frame: FrameClean,
                    SourceFile: "", CellX: cell.X, CellY: cell.Y, TileSize: cell.TileSize, Channels: channels,
                    Gain: cell.Gain, ExposureSeconds: cell.ExposureSeconds, NoiseMad: cleanMad));
                if (masterStretched is not null)
                {
                    DatasetTileExporter.WriteTile(masterStretched, origin, cell.TileSize, Path.Combine(tilesDir, PhotoPathFor(cleanFile)), sessionId);
                }

                var fieldRadius = halfDiagonal > 0
                    ? Math.Sqrt(Math.Pow(cell.X + (cell.TileSize / 2.0) - (master.Width / 2.0), 2) + Math.Pow(cell.Y + (cell.TileSize / 2.0) - (master.Height / 2.0), 2)) / halfDiagonal
                    : 0.0;
                for (var draw = 0; draw < options.Draws; draw++)
                {
                    var seed = DrawSeed(options.Seed, sessionId, cell.X, cell.Y, draw);
                    var (row, injection, catalogueSolved) = InjectCell(sessionOptions, unitPlate, absent, population, drawn, draw, seed, stackedFrames, fieldRadius,
                        origMin, balances, calibrations, tilesDir, slug, sessionId, measures, stars.Variation, background, knots, stars.WingCut, core,
                        noiseCorrelation, noiseStructure, plateCell, options.NoiseScale ?? 1.0, sceneCalibrations: recorded, burnt: burnt,
                        giantKeepOut: sessionOptions.GiantStars is { } giantOptions ? GiantKeepOuts(giantOptions, burnt, core, keptNuclei, cell.X, cell.Y, cell.TileSize, galaxy) : null,
                        reflection: reflection, galaxy: galaxy, spikes: spikeDraw, context: context, catalogue: catalogueDraw);
                    cellDegradations.Add(row with
                    {
                        Stretch = options.StretchFromMaster ? "master" : "plate",
                        StretchSkySlopeRatio = skySlopeRatio,
                        StretchBlackPointSigma = options.BlackPointSigma,
                        NoiseStructure = noiseStructure is null ? null : "cross-lags",
                        NoiseStructureShrink = noiseStructure?.Shrink,
                        NoiseScale = options.NoiseScale,
                        PlateNoiseRatio = plateNoiseRatio,
                        StretchWellCovered = options.StretchWellCovered ? true : null,
                        StretchBlackPointQuantile = options.BlackPointQuantile,
                    });
                    cellInjections.Add(injection);
                    cellTiles.Add(new DatasetTileExporter.TileManifestRow(
                        Tile: row.Tile, SessionId: sessionId, Camera: cell.Camera, Frame: row.Frame,
                        SourceFile: "", CellX: cell.X, CellY: cell.Y, TileSize: cell.TileSize, Channels: channels,
                        Gain: cell.Gain, ExposureSeconds: cell.ExposureSeconds, NoiseMad: row.OneSubSigma * row.DepthScale * (options.NoiseScale ?? 1.0),
                        ContextPx: context?.ContextPx, ContextDown: context?.ContextDown,
                        CatalogueVersion: catalogueDraw is null ? null : CataloguePlanes.Version, CatalogueSolved: catalogueSolved));
                }
                return new CellExport(cell, plateNoiseRatio, cellTiles, cellDegradations, cellInjections);
            }

            var exports = new CellExport[selected.Count];
            var cellsAtOnce = CellsAtOnce(options, measures is not null, selected);
            // The plate's noise said as the one-at-a-time loop said it: at the first cell, and at the first cell with a channel under
            // the believable share. Said in the cells' order from the cells that finished, even when a later cell throws, so a failed
            // session still says what the plate's noise was.
            double[]? saidRatio = null;
            var plateNoiseUnbelieved = false;
            void SayPlateNoise()
            {
                foreach (var export in exports)
                {
                    if (export is null || export.PlateNoiseRatio is not { } ratios)
                    {
                        continue;
                    }
                    if (saidRatio is null)
                    {
                        logger?.LogInformation("[degrade] {Session}: the plate's noise over the master's recorded {Ratio}; a channel from {Min} to under 1 is drawn at that share, any other at the recorded level",
                            sessionId, string.Join(" / ", ratios.Select(static r => r.ToString("F3", CultureInfo.InvariantCulture))), StretchedNoise.MinPlateNoiseRatio);
                        saidRatio = ratios;
                    }
                    if (!plateNoiseUnbelieved && ratios.Any(static r => r < StretchedNoise.MinPlateNoiseRatio))
                    {
                        plateNoiseUnbelieved = true;
                        logger?.LogWarning("[degrade] {Session}: a channel of the plate reads under {Min} of its master's noise ({Ratio}, cell x{X} y{Y}), which no master less its stars does; that channel keeps the recorded level",
                            sessionId, StretchedNoise.MinPlateNoiseRatio, string.Join(" / ", ratios.Select(static r => r.ToString("F3", CultureInfo.InvariantCulture))), export.Cell.X, export.Cell.Y);
                    }
                }
            }

            try
            {
                if (cellsAtOnce > 1)
                {
                    Parallel.For(0, selected.Count, new ParallelOptions { MaxDegreeOfParallelism = cellsAtOnce, CancellationToken = cancellationToken },
                        i => exports[i] = ExportCell(selected[i]));
                }
                else
                {
                    for (var i = 0; i < selected.Count; i++)
                    {
                        exports[i] = ExportCell(selected[i]);
                    }
                }
            }
            finally
            {
                SayPlateNoise();
            }

            // The rows in the cells' order.
            foreach (var export in exports)
            {
                tileRows.AddRange(export.Tiles);
                degRows.AddRange(export.Degradations);
                injectionRows.AddRange(export.Injections);
                cleanTiles++;
                degradedTiles += export.Degradations.Count;
            }

            await DatasetTileExporter.AppendManifestAsync(outTileManifest, tileRows.ToImmutable(), cancellationToken);
            if (population.ClampsWingRelations)
            {
                var unreached = injectionRows.Sum(static r => r.WingUnreached);
                logger?.LogInformation("[degrade] {Session}: wing relation clamp moved a channel of {Clamped} of {Stars} drawn stars onto the real envelope's edge{Unreached}",
                    sessionId, injectionRows.Sum(static r => r.WingClamped), injectionRows.Sum(static r => r.Stars.Length),
                    unreached == 0 ? "" : $"; {unreached} of them could not reach it within the gain's bounds and stay outside");
            }
            if (options.BurntCoreStar)
            {
                // #2739: the star beside each burnt core, counted off the rows: the draws of burnt cells, those that hold it, those
                // that found no place (so hold none), and how many of the held ones wear spikes (none where the optics give none).
                var burntDraws = injectionRows.Count(static r => r.Burnt is not null);
                var beside = injectionRows.SelectMany(static r => r.Stars).Where(static s => s.BesideBurnt).ToArray();
                logger?.LogInformation("[degrade] {Session}: a star beside the burnt core in {Held} of {Draws} burnt-core draws ({None} found no place and hold none); {Spiked} spiked, {Listed} listed in the catalogue{Optics}",
                    sessionId, beside.Length, burntDraws, burntDraws - beside.Length, beside.Count(static s => s.Spikes is not null),
                    beside.Count(static s => s.ListedV is not null),
                    spikeDraw is null ? ", the session's optics give no spikes so it is drawn unspiked" : "");
            }
            await AppendInjectionsAsync(Path.Combine(options.OutDir, InjectionManifestFileName), injectionRows.ToImmutable(), cancellationToken);
            if (measures is not null)
            {
                var measureRow = Summarise(measures, sessionId, options, selected.Count * options.Draws);
                await File.AppendAllTextAsync(Path.Combine(options.OutDir, InjectionMeasureFileName),
                    JsonSerializer.Serialize(measureRow, DatasetDegradationJsonContext.Default.InjectionMeasureRow) + "\n", cancellationToken);
                logger?.LogInformation(
                    "[degrade] {Session}: placed {Placed}/{Requested}; FWHM fitted/drawn {Fwhm}, beta {Beta} over {Fitted} stars; saturated plateau {InjectedPlateau} px against the master's {RealPlateau}, edge {InjectedEdge} against {RealEdge}; {Clip} px past a clip",
                    sessionId, measureRow.Placed, measureRow.Requested,
                    string.Join("/", measureRow.FwhmRatio.Select(static v => v.ToString("F3", CultureInfo.InvariantCulture))),
                    string.Join("/", measureRow.BetaRatio.Select(static v => v.ToString("F3", CultureInfo.InvariantCulture))),
                    string.Join("/", measureRow.Fitted),
                    measureRow.InjectedPlateauPx, measureRow.RealPlateauPx, measureRow.InjectedEdgePx, measureRow.RealEdgePx, measureRow.ClipExceeded);
            }
            // The degradation row last: it is what marks a session done for a resume.
            await DatasetDegradationStore.AppendAsync(outDegManifest, degRows.ToImmutable(), cancellationToken);

            // No P0 parity: the clean tile is the plate, which P0 never exported.
            return new SessionResult(sessionId, selected.Count, cleanTiles, degradedTiles, 0.0, sw.ElapsedMilliseconds);
        }
        finally
        {
            // Always a stretch of its own (MtfStretchWith), never the plate it was made from; the photo's likewise.
            plateStretched?.Release();
            masterStretched?.Release();
            if (!ReferenceEquals(unitPlate, plate))
            {
                unitPlate?.Release();
            }
            plate?.Release();
            master.Release();
            wellCoverage?.Release();
        }
    }

    /// <summary>One cell of a Stars export: its rows (the clean tile's first, then each draw's), and the plate's noise ratios it
    /// was drawn at (null where the plate bounds no noise).</summary>
    private sealed record CellExport(CellSpec Cell, double[]? PlateNoiseRatio, List<DatasetTileExporter.TileManifestRow> Tiles,
        List<DegradationRow> Degradations, List<InjectionRow> Injections);

    /// <summary>
    /// How many of a session's cells a Stars export makes at once: <see cref="Options.CellsAtOnce"/>, but one at a time where
    /// the injection measures are kept (one accumulator across the cells, read in their order) or where two selected cells
    /// share a place (their tiles would be one file).
    /// </summary>
    private static int CellsAtOnce(Options options, bool measured, IReadOnlyList<CellSpec> cells)
    {
        if (measured || options.CellsAtOnce <= 1 || cells.Count <= 1)
        {
            return 1;
        }
        var places = new HashSet<(int X, int Y)>();
        foreach (var cell in cells)
        {
            if (!places.Add((cell.X, cell.Y)))
            {
                return 1;
            }
        }
        return Math.Min(options.CellsAtOnce, cells.Count);
    }

    /// <summary>Whether <paramref name="scale"/> is one <see cref="Options.NoiseScale"/> takes, (1, 16].</summary>
    public static bool IsNoiseScale(double scale) => scale > 1.0 && scale <= 16.0;

    /// <summary>
    /// #1947's noise check: the plate's cell as a master of <paramref name="scale"/> times its noise, as if stacked from
    /// 1/scale^2 of its frames. Each pixel takes the master's own noise at its level, sqrt(scale^2 - 1) times over, on fields of
    /// the master's shape from the cell's own stream, so the clean tile and every draw of the cell carry the same added noise
    /// and only the stars differ between them. An absent pixel, and one past the frame's edge, stays as it is.
    /// </summary>
    private static float[][] NoisedPlateCell(Options options, Image unitPlate, BitMatrix? absent, CellSpec cell,
        LinearDegradation.NoiseCalibration[] calibrations, double masterDepth, int stackedFrames, double scale, int seed,
        ChannelNoiseCorrelation? noiseCorrelation, ChannelNoiseStructure? noiseStructure)
    {
        var size = cell.TileSize;
        var channels = unitPlate.ChannelCount;
        var (shape, warpSigma) = DrawNoiseShape(options, seed);
        var fields = NoiseFieldsFor(shape, warpSigma, size, stackedFrames, new Random(seed ^ 0x68e31da4), channels, noiseCorrelation,
            noiseStructure, noiseStructure is null ? null : new Random(seed ^ 0x1f83d9ab), SensorSigmasFor(options, calibrations));
        var gain = Math.Sqrt((scale * scale) - 1.0);
        var planes = new float[channels][];
        for (var c = 0; c < channels; c++)
        {
            var plane = CutClamped(unitPlate, c, cell.X, cell.Y, size, size);
            var field = fields[c];
            var calibration = calibrations[c];
            for (var y = 0; y < size; y++)
            {
                var fy = cell.Y + y;
                for (var x = 0; x < size; x++)
                {
                    var fx = cell.X + x;
                    var i = (y * size) + x;
                    var v = plane[i];
                    if (fx < 0 || fy < 0 || fx >= unitPlate.Width || fy >= unitPlate.Height || absent?[fy, fx] == true || !float.IsFinite(v))
                    {
                        continue;
                    }
                    plane[i] = (float)(v + (gain * calibration.SigmaAt(v, masterDepth) * field[i]));
                }
            }
            planes[c] = plane;
        }
        return planes;
    }

    /// <summary>
    /// The clean tile of a cell carried at more noise (<see cref="NoisedPlateCell"/>), stretched with the session's parameters,
    /// and its conditioning plane at <paramref name="noiseDepth"/>, the level read off the cell itself as
    /// <c>WriteMasterSigmaTile</c> reads it. Returns the tile's noise MAD.
    /// </summary>
    private static double WriteNoisedCleanTile(float[][] plateCell, int size, Image unitPlate, float[] origMin, double[] balances,
        LinearDegradation.NoiseCalibration[] calibrations, double noiseDepth, string tilePath, string sigmaPath, string sessionId)
    {
        var planes = new float[plateCell.Length][,];
        for (var c = 0; c < planes.Length; c++)
        {
            var plane = new float[size, size];
            Buffer.BlockCopy(plateCell[c], 0, plane, 0, plateCell[c].Length * sizeof(float));
            planes[c] = plane;
        }
        var linear = new Image(planes, BitDepth.Float32, 1f, 0f, unitPlate.Pedestal, unitPlate.ImageMeta);
        Image? stretched = null;
        try
        {
            stretched = linear.MtfStretchWith(origMin, balances);
            var mad = DatasetTileExporter.WriteTile(stretched, PixelPoint.Empty, size, tilePath, sessionId);
            WriteSigmaTile(stretched, origMin, balances, calibrations, noiseDepth, sigmaPath);
            return mad;
        }
        finally
        {
            stretched?.Release();
            linear.Release();
        }
    }

    private static InjectionPlan PlanStarsAt(Options options, InjectionPopulation population, ChannelVariation? variation, ChannelWingCut? wingCut, int seed,
        int x0, int y0, int span, Random rng, Random? faintRng, double saturatedFraction, bool overInFramePart = false, int widthStream = WidthStream)
        => population.Plan(x0, y0, span, InjectionMarginPx, options.Placement, options.Profile, saturatedFraction, rng,
            variation, variation is null && wingCut is null ? null : new Random(seed ^ 0x2545f491), wingCut,
            faintRng,
            options.ChromaticWidthRatio is { } ratio ? new ChromaticWidth(ratio) : null,
            options.StarBeta is { } beta ? new StarBeta(beta) : options.StarBetaDraw?.DrawCell(new Random(seed ^ 0x51ed270b)),
            options.SaturatedAtOwnShare, overInFramePart,
            options.StarWidthSpread, options.StarWidthSpread is null ? null : new Random(seed ^ widthStream));

    /// <summary>The stream each drawn star's own width (<see cref="Options.StarWidthSpread"/>) is drawn from.</summary>
    private const int WidthStream = 0x6b43a9b5;

    /// <summary>The stars of a context's draw square: the density of the draw's in-frame part (a square hanging off the frame
    /// would otherwise take the in-frame share twice), no extra saturated star, streams of their own.</summary>
    internal static InjectionPlan PlanContextRound(Options options, InjectionPopulation population, ChannelVariation? variation, ChannelWingCut? wingCut, int seed,
        int x0, int y0, int span)
        => PlanStarsAt(options, population, variation, wingCut, seed, x0, y0, span, new Random(seed ^ ContextStarsStream),
            population.Luminosity is null ? null : new Random(seed ^ ContextFaintStream), 0.0, overInFramePart: true, widthStream: ContextWidthStream);

    /// <summary>
    /// One draw of one cell: the plan, the render, the stars' own noise, the stretch, the tile and its plane, and the rows.
    /// The placement and brightness, the saturated stars' virtual subs and the noise each take a stream of their own from
    /// the draw's seed, so changing one never moves the others. With a <paramref name="plateCell"/> (#1947's noise scale) the draw
    /// is laid on that cell, and the stars' own noise and the conditioning plane are at <paramref name="noiseScale"/> times the
    /// master's depth, while the render's floors stay at the master's own, so the stars are rendered as without it.
    /// </summary>
    private static (DegradationRow Row, InjectionRow Injection, bool? CatalogueSolved) InjectCell(
        Options options,
        Image unitPlate,
        BitMatrix? absent,
        InjectionPopulation population,
        CellSpec cell,
        int draw,
        int seed,
        int stackedFrames,
        double fieldRadius,
        float[] origMin,
        double[] balances,
        LinearDegradation.NoiseCalibration[] calibrations,
        string tilesDir,
        string slug,
        string sessionId,
        InjectionMeasures? measures,
        ChannelVariation? variation,
        float[][]? background = null,
        ImmutableArray<SyntheticBackground.Knot> knots = default,
        ChannelWingCut? wingCut = null,
        KeptCore? core = null,
        ChannelNoiseCorrelation? noiseCorrelation = null,
        ChannelNoiseStructure? noiseStructure = null,
        float[][]? plateCell = null,
        double noiseScale = 1.0,
        LinearDegradation.NoiseCalibration[]? sceneCalibrations = null,
        BurntCore? burnt = null,
        IReadOnlyList<(double X, double Y, double RadiusPx)>? giantKeepOut = null,
        ReflectionNebula? reflection = null,
        SyntheticGalaxy? galaxy = null,
        StarSpikeDraw? spikes = null,
        ContextDraw? context = null,
        CatalogueDraw? catalogue = null)
    {
        // With a context (R15) the cell is its draw's square and the tile its middle. The tile's own stars (with the extra
        // saturated star and the faint ones) are the plan a tile drawn alone makes, from the same numbers, and the giant is placed
        // in the tile as a tile drawn alone places it; the square's other stars are a plan of the whole square from streams of their
        // own, less those on the tile's own region. Everything is rendered into the square; the tile, its plane, its file name
        // and its rows are the tile's, every recorded place in the tile's coordinates.
        var size = cell.TileSize;
        var channels = unitPlate.ChannelCount;
        var (planX, planY, planSize) = context is null ? (cell.X, cell.Y, size) : (context.TileX, context.TileY, context.TileSize);
        var plan = PlanStarsAt(options, population, variation, wingCut, seed, planX, planY, planSize, new Random(seed),
            population.Luminosity is null ? null : new Random(seed ^ 0x3c6ef372), options.SaturatedFraction);
        // The context's other stars by the same density: no extra saturated star (that is the tile's), faint ones as the tile has.
        var round = context is null ? null : PlanContextRound(options, population, variation, wingCut, seed, cell.X, cell.Y, size);

        // The plate's cell, the cell carried at more noise (NoisedPlateCell), or on R2d's synthetic background the cell's own
        // noisy planes (SyntheticCell).
        var basePlanes = new float[channels][];
        for (var c = 0; c < channels; c++)
        {
            basePlanes[c] = background?[c] ?? plateCell?[c] ?? CutClamped(unitPlate, c, cell.X, cell.Y, size, size);
        }
        BitMatrix? cellAbsent = null;
        if (absent is { } frameAbsent)
        {
            var mask = new BitMatrix(size, size);
            for (var y = 0; y < size; y++)
            {
                for (var x = 0; x < size; x++)
                {
                    var fx = cell.X + x;
                    var fy = cell.Y + y;
                    mask[y, x] = fx < 0 || fy < 0 || fx >= unitPlate.Width || fy >= unitPlate.Height || frameAbsent[fy, fx];
                }
            }
            cellAbsent = mask;
        }

        var masterDepth = 1.0 / Math.Sqrt(Math.Max(1, stackedFrames));
        var noiseDepth = masterDepth * noiseScale;
        var floors = calibrations.Select(k => InjectionFloorSigma * k.SigmaAt(k.BackgroundAdu, masterDepth)).ToArray();
        // The tile's own stars in the tile's coordinates (a tile drawn alone's are its cell's).
        var local = plan.Stars.Select(s => s with { X = s.X - planX, Y = s.Y - planY }).ToArray();
        if (spikes is not null)
        {
            // R14: the session's spikes on every drawn saturated star, three numbers of a stream of their own a star, in the
            // stars' order, so every other number of the draw is the one it was.
            var spikeRng = new Random(seed ^ 0x3c3ad5b1);
            for (var k = 0; k < local.Length; k++)
            {
                if (local[k] is { Saturated: true, Lobe: false } saturated)
                {
                    local[k] = WithSpikes(saturated, spikes, spikeRng);
                }
            }
        }
        // From the tile's coordinates into the square's, where a context draw renders; a spike that leaves the tile runs on into
        // the context as far as the star's own reach.
        InjectedStar[] IntoDraw(IEnumerable<InjectedStar> stars)
            => context is null ? [.. stars] : [.. stars.Select(s => s with { X = s.X + context.OffsetX, Y = s.Y + context.OffsetY })];
        var roundStars = round is not null && context is not null ? RoundTheTile(round.Stars, context, cell.X, cell.Y) : [];
        if (spikes is not null && roundStars.Length > 0)
        {
            // A context draw's saturated stars round the tile wear the session's spikes too, from a stream of their own.
            var roundSpikeRng = new Random(seed ^ ContextSpikesStream);
            for (var k = 0; k < roundStars.Length; k++)
            {
                if (roundStars[k] is { Saturated: true, Lobe: false } saturated)
                {
                    roundStars[k] = WithSpikes(saturated, spikes, roundSpikeRng);
                }
            }
        }
        // #2292's giant star, from a stream of its own and rendered after every other star (a saturated star's virtual subs
        // take their numbers in the stars' order), so the draw's other stars are the ones it makes without it. It is not in
        // `local`, which the faint stars' cap and the measures read.
        // With --giant-on-nebula the giant keeps off what the truth keeps (GiantKeepOuts): the burnt core, a kept core and a listed nucleus.
        // A cell with a reflection nebula has its giant in every draw, at the nebula's centre.
        // R14: its looks (a chromatic aureole, a pedestal, the session's spikes) from a stream of their own.
        // With a context the giant is placed in the tile, in its coordinates, its looks with it, and reaches over the whole square
        // (its spikes too); a context draw's other stars render after it.
        var giant = options.GiantStars is { } giants
            ? GiantFor(giants, population, new Random(seed ^ 0x7f4a7c15), size, basePlanes, cellAbsent, giantKeepOut,
                reflection is null ? null : (reflection.X, reflection.Y), spikes,
                giants.HasLooks || spikes is not null ? new Random(seed ^ 0x2b3c4d5f) : null, context?.Tile)
            : null;
        // #2739: the star beside a burnt core, in every draw of a cell with one: a giant's shape from streams of its own, placed in the
        // tile off the core (the keep-out always) on ground under half its clip, spiked by the optics always, rendered after the giant.
        var beside = options.BurntCoreStar && burnt is not null && options.GiantStars is { } besideGiants
            ? GiantFor(besideGiants.ForBurntCore(), population, new Random(seed ^ BurntStarStream), size, basePlanes, cellAbsent, giantKeepOut,
                null, spikes, new Random(seed ^ BurntStarLooksStream), context?.Tile)
            : null;
        var withGiant = giant is null ? local : [.. local, giant];
        // What the catalogue lists and the rows index (the star beside a core is listed apart, from a stream of its own), then the
        // star beside the core rendered last, so every other star's numbers are the ones the draw makes without it.
        var listing = context is null ? withGiant : [.. IntoDraw(withGiant), .. roundStars];
        var besideInDraw = beside is null ? null : IntoDraw([beside])[0];
        var drawn = besideInDraw is null ? listing : [.. listing, besideInDraw];
        var render = StarInjection.Render(basePlanes, size, size, cellAbsent, drawn, floors, new Random(seed ^ 0x6d2b79f5), options.StarSubs);
        // The faint stars (S2) on top, in a pass of their own with a stream of their own, so the other stars render as they do
        // without them, virtual subs and all; cut in their drawn order where the tile's faint light reaches the cap.
        var faintDrawn = plan.Faint.Select(s => s with { X = s.X - planX, Y = s.Y - planY }).ToArray();
        // The cap is the scene's, as the knots and kept cores are: read against the recorded level (sceneCalibrations), which
        // the plate's bound (#1786) does not move, so the faint stars are the ones an export at the recorded level draws.
        double[] FaintCapSigma() => [.. (sceneCalibrations ?? calibrations).Select(k => k.SigmaAt(k.BackgroundAdu, masterDepth))];
        var faintKept = faintDrawn.Length == 0 ? 0
            : LuminosityFunction.KeptUnderCap(local, faintDrawn, planSize, FaintCapSigma(), options.FaintStarCap);
        var faintLocal = faintDrawn[..faintKept];
        // A context draw's faint stars round the tile, capped by the same rule over the square.
        var roundFaint = round is not null && context is not null ? RoundTheTile(round.Faint, context, cell.X, cell.Y) : [];
        var roundFaintKept = roundFaint.Length == 0 ? 0
            : LuminosityFunction.KeptUnderCap(roundStars, roundFaint, size, FaintCapSigma(), options.FaintStarCap);
        InjectedStar[] faintToRender = context is null ? faintLocal : [.. IntoDraw(faintLocal), .. roundFaint[..roundFaintKept]];
        if (faintToRender.Length > 0)
        {
            var faintRender = StarInjection.Render(render.Planes, size, size, cellAbsent, faintToRender, floors, new Random(seed ^ 0x510e527f), options.StarSubs);
            render = render with { Planes = faintRender.Planes };
        }
        // #2739: the other saturated stars' tops are read off the draw without the star beside the core (its wing reaches the whole
        // tile and would move them), so their rows are the rows the draw has without it. Rendered a second time only in a draw that holds it.
        var topPlanes = render.Planes;
        if (beside is not null)
        {
            var noBeside = StarInjection.Render(basePlanes, size, size, cellAbsent, listing, floors, new Random(seed ^ 0x6d2b79f5), options.StarSubs);
            topPlanes = faintToRender.Length > 0
                ? StarInjection.Render(noBeside.Planes, size, size, cellAbsent, faintToRender, floors, new Random(seed ^ 0x510e527f), options.StarSubs).Planes
                : noBeside.Planes;
        }

        var (drawShape, drawSigma) = DrawNoiseShape(options, seed);

        // The stars' own shot noise at the master's depth: what the plate plus a star carries beyond what the plate already
        // does, on a field of the master's shape, and only the share of a saturated star's subs that did not clip.
        var noiseRng = new Random(seed ^ 0x1b873593);
        var fields = NoiseFieldsFor(drawShape, drawSigma, size, stackedFrames, noiseRng, channels, noiseCorrelation,
            noiseStructure, noiseStructure is null ? null : new Random(seed ^ 0x4f1bbcdc), SensorSigmasFor(options, calibrations));
        var planes = new float[channels][,];
        var levelPlanes = new float[channels][,];
        for (var c = 0; c < channels; c++)
        {
            var field = fields[c];
            var plane = new float[size, size];
            var level = new float[size, size];
            var calibration = calibrations[c];
            for (var y = 0; y < size; y++)
            {
                for (var x = 0; x < size; x++)
                {
                    var i = y * size + x;
                    var withStars = render.Planes[c][i];
                    var without = basePlanes[c][i];
                    level[y, x] = withStars;
                    if (!float.IsFinite(withStars) || withStars == without)
                    {
                        plane[y, x] = withStars;
                        continue;
                    }
                    var sigmaWith = calibration.SigmaAt(withStars, noiseDepth);
                    var sigmaWithout = calibration.SigmaAt(without, noiseDepth);
                    var extra = Math.Sqrt(Math.Max(0.0, sigmaWith * sigmaWith - sigmaWithout * sigmaWithout)) * render.UnclippedFraction[c][i];
                    plane[y, x] = (float)(withStars + extra * field[i]);
                }
            }
            planes[c] = plane;
            levelPlanes[c] = level;
        }
        if (burnt is not null)
        {
            // #2642: a cell with a burnt core is a stack that clipped, and its sensor clipped the sum: the stars on the core,
            // and their noise, go into the clip with it, so on the plateau the draw is the target.
            BurntCores.ClipInPlace(planes, burnt.Clip.AsSpan());
            BurntCores.ClipInPlace(levelPlanes, burnt.Clip.AsSpan());
        }

        if (measures is not null)
        {
            Measure(measures, plan, context is null ? local : IntoDraw(local), render, basePlanes, planes, floors, size);
        }

        var frame = FrameForDraw(draw);
        var (tileX, tileY) = context is null ? (cell.X, cell.Y) : (context.TileX, context.TileY);
        var file = $"x{tileX}_y{tileY}_{frame}{DatasetTileExporter.TileExtension}";
        var sigmaFile = SigmaPathFor(file);
        var cellImage = new Image(planes, BitDepth.Float32, 1f, 0f, unitPlate.Pedestal, unitPlate.ImageMeta);
        var levelCell = new Image(levelPlanes, BitDepth.Float32, 1f, 0f, unitPlate.Pedestal, unitPlate.ImageMeta);
        Image? stretchedCell = null;
        Image? levelStretched = null;
        Image? levelTile = null;
        try
        {
            stretchedCell = cellImage.MtfStretchWith(origMin, balances);
            if (context is null)
            {
                DatasetTileExporter.WriteTile(stretchedCell, PixelPoint.Empty, size, Path.Combine(tilesDir, file), sessionId);
                levelStretched = levelCell.MtfStretchWith(origMin, balances);
                WriteSigmaTile(levelStretched, origMin, balances, calibrations, noiseDepth, Path.Combine(tilesDir, sigmaFile));
            }
            else
            {
                // The tile is the square's middle and its plane is over that tile alone, as a tile drawn alone has them; its context
                // and context plane are the square's, beside it.
                DatasetTileExporter.WriteTile(stretchedCell, new PixelPoint(context.OffsetX, context.OffsetY), context.TileSize, Path.Combine(tilesDir, file), sessionId);
                levelStretched = levelCell.MtfStretchWith(origMin, balances);
                levelTile = CutTile(levelStretched, context.OffsetX, context.OffsetY, context.TileSize);
                WriteSigmaTile(levelTile, origMin, balances, calibrations, noiseDepth, Path.Combine(tilesDir, sigmaFile));
                WriteContexts(stretchedCell, levelStretched, context, origMin, balances, calibrations, noiseDepth, Path.Combine(tilesDir, file));
            }
        }
        finally
        {
            levelTile?.Release();
            levelStretched?.Release();
            stretchedCell?.Release();
            levelCell.Release();
            cellImage.Release();
        }

        // R16: the draw's catalogue planes beside its tile, the scene a catalogue would list for what it holds: the master's
        // galaxies and nebulae, the draw's stars by magnitude (in the draw's coordinates, its square on the frame at the cell's
        // place), its galaxy and reflection nebula (in the tile's), from a stream of their own. Burnt and kept cores never enter.
        bool? catalogueSolved = null;
        var listedV = RecordsTops(options) ? new Dictionary<int, double>() : null;
        double? besideListedV = null;
        if (catalogue is not null)
        {
            var scene = CatalogueEntries.ForSyntheticDraw(catalogue.Master, catalogue.ZeroPoint, catalogue.ApertureRadiusPx,
                [.. listing, .. faintToRender], cell.X, cell.Y, galaxy, reflection, tileX, tileY, new Random(seed ^ CatalogueStream),
                catalogue.GiantRelation, listedV, besideInDraw, new Random(seed ^ BurntStarCatalogueStream), v => besideListedV = v);
            WriteCatalogueTile(scene, tileX, tileY, context?.TileSize ?? size, Path.Combine(tilesDir, file));
            catalogueSolved = scene.Solved;
        }

        // The rows are the tile's own, in its coordinates: its stars, faint stars and giant, and its kept core, galaxy, burnt core
        // and reflection nebula, as a tile drawn alone records them. A context draw's other stars stand only in its context, and
        // its knots (drawn over the square) are recorded where they stand on the tile or near it.
        var (offsetX, offsetY) = context is null ? (0, 0) : (context.OffsetX, context.OffsetY);
        var saturatedCount = plan.Stars.Count(static s => s.Saturated);
        var row = new DegradationRow(
            Tile: $"tiles/{slug}/{file}",
            SessionId: sessionId,
            Frame: frame,
            CellX: tileX,
            CellY: tileY,
            Draw: draw,
            Mode: options.Mode.ToString(),
            Shape: drawShape == NoiseShape.Warped && options.GrainFromSensor ? "Sensor" : drawShape.ToString(),
            StackedFrames: stackedFrames,
            DepthScale: masterDepth,
            OneSubSigma: calibrations[0].OneSubSigmaAdu,
            BackgroundLevel: calibrations[0].BackgroundAdu,
            AdjacentDiffSigma: double.NaN,
            ExtraFwhmPx: 0.0,
            MoffatBeta: 0.0,
            Elongation: 1.0,
            PositionAngleDeg: 0.0,
            FieldRadius: fieldRadius,
            NoiseAnchor: "master-calibration",
            MasterDepth: masterDepth,
            Seed: seed,
            WarpSigma: drawShape == NoiseShape.Warped && !options.GrainFromSensor ? drawSigma : null,
            SigmaTile: $"tiles/{slug}/{sigmaFile}",
            OneSubSigmaPerChannel: [.. calibrations.Select(static k => k.OneSubSigmaAdu)],
            BackgroundPerChannel: [.. calibrations.Select(static k => k.BackgroundAdu)],
            InjectedStars: plan.Stars.Length,
            InjectedSaturated: saturatedCount,
            Placement: options.Placement.ToString(),
            Profile: options.Profile.ToString(),
            InjectionShortfall: plan.Requested - plan.Placed);

        // #2739: a saturated star's or giant's clipped top, read off what was rendered (a giant's is its designed one), and the V its
        // catalogue lists it at, for the rows' own stars. The rows run local, faint, giant, beside. The top is read at the star's own
        // place in the draw (the tile's coordinates moved into the square's, as IntoDraw moves them), so no index is needed for it.
        // The V is looked up by the star's index in the list the catalogue was given ([.. listing, .. faintToRender]): a local star
        // at its own index, a faint star after the listing, the giant after the local stars (listing is local, then the giant);
        // the star beside a burnt core is listed apart (besideListedV) and has no index there, so it gets none.
        int? CatalogueIndexOf(int k)
        {
            if (k < local.Length)
            {
                return k;
            }
            var j = k - local.Length;
            if (j < faintLocal.Length)
            {
                return listing.Length + j;
            }
            return giant is not null && j == faintLocal.Length ? local.Length : null;
        }
        double? topFor(InjectedStar s)
            => !RecordsTops(options) || !s.Saturated ? null
                : s.TopPx is { } designed ? designed
                : ClippedTopMagnitude.TopRadiusPx(topPlanes, size, size,
                    context is null ? s.X : s.X + context.OffsetX, context is null ? s.Y : s.Y + context.OffsetY);
        double? listedFor(InjectedStar s, int k)
            => !RecordsTops(options) || !s.Saturated ? null
                : ReferenceEquals(s, beside) ? besideListedV
                : listedV is not null && CatalogueIndexOf(k) is { } index && listedV.TryGetValue(index, out var v) ? v : null;
        var injection = new InjectionRow(
            Tile: row.Tile, SessionId: sessionId, CellX: tileX, CellY: tileY, Draw: draw,
            Placement: options.Placement.ToString(), Profile: options.Profile.ToString(), Requested: plan.Requested, Placed: plan.Placed,
            SaturatedFallback: plan.SaturatedFallback,
            Stars: [.. local.Concat(faintLocal).Concat(giant is null ? [] : [giant]).Concat(beside is null ? [] : [beside]).Select((s, k) => new InjectedStarRow(
                s.X, s.Y,
                [.. s.Amplitudes],
                [.. s.Profiles.Select(static p => p.FwhmPx)],
                [.. s.Profiles.Select(static p => p.Beta)],
                s.Profiles.Length > 0 ? s.Profiles[0].AxisRatio : 1.0,
                s.Profiles.Length > 0 ? s.Profiles[0].PositionAngleRad * 180.0 / Math.PI : 0.0,
                s.Saturated,
                s.Saturated ? [.. s.ClipLevels] : null,
                s.Lobe,
                s.Profiles.Any(static p => p.HaloLogGain != 0.0) ? [.. s.Profiles.Select(static p => p.HaloGain)] : null,
                s.Faint,
                s.Profiles.Any(static p => !p.Outer.IsNone) ? [.. s.Profiles.Select(p => new OuterHaloRow(p.Outer.Source ?? cell.Camera, p.Outer.Fraction, p.Outer.AlphaPx, p.Outer.Beta))] : null,
                s.Measured,
                ReferenceEquals(s, giant),
                s.Profiles.Length > 0 && !s.Profiles[0].Spikes.IsNone
                    ? new SpikesRow(s.Profiles[0].Spikes.AngleRad * 180.0 / Math.PI, s.Profiles[0].Spikes.Lines, s.Profiles[0].Spikes.Fraction,
                        s.Profiles[0].Spikes.AlphaPx, s.Profiles[0].Spikes.Gamma, s.Profiles[0].Spikes.WidthPx,
                        s.Profiles[0].Spikes.TaperPx > 0.0 ? s.Profiles[0].Spikes.TaperPx : null,
                        s.Profiles[0].Spikes.FanRad > 0.0 ? s.Profiles[0].Spikes.FanRad * 180.0 / Math.PI : null)
                    : null,
                (ReferenceEquals(s, giant) || ReferenceEquals(s, beside)) && options.GiantStars is { Pedestal: true } && s.Profiles.Length > 0 ? PedestalOf(s.Profiles[0].Outer.Table) : null,
                TopPx: topFor(s),
                ListedV: listedFor(s, k),
                BesideBurnt: beside is not null && ReferenceEquals(s, beside)))],
            Knots: background is null ? null
                : [.. knots.Where(k => context is null || context.NearTile(k.X, k.Y, InjectionMarginPx))
                    .Select(k => new InjectedKnotRow(k.X - offsetX, k.Y - offsetY, k.SigmaMajorPx, k.SigmaMinorPx, k.AngleRad * 180.0 / Math.PI, k.Peak))],
            RelationFrom: plan.RelationFrom,
            Core: core is null ? null
                : new KeptCoreRow(core.X, core.Y, core.FwhmMinorPx, core.FwhmMajorPx, core.AngleRad * 180.0 / Math.PI, core.BulgeShare,
                    core.BulgeScale, core.DrawnSigma, [.. core.Peak], core.Capped),
            FaintCapped: faintDrawn.Length - faintKept,
            WingClamped: plan.WingClamped,
            WingUnreached: plan.WingUnreached,
            Burnt: burnt is null ? null
                : new BurntCoreRow(burnt.X, burnt.Y, burnt.SigmaMajorPx, burnt.SigmaMinorPx, burnt.AngleRad * 180.0 / Math.PI, burnt.Over,
                    burnt.Gain, burnt.NebulaSigma, burnt.FirstClipped, [.. burnt.Clip], burnt.ClippedPixels, burnt.Lumps, burnt.LaneDepth),
            Reflection: reflection is null ? null
                : new ReflectionNebulaRow(reflection.X, reflection.Y, reflection.ScalePx, reflection.LevelSigma, reflection.Contrast,
                    reflection.StreakAngleRad * 180.0 / Math.PI, reflection.StreakRatio, [.. reflection.Colour], reflection.LightX, reflection.LightY),
            Galaxy: galaxy is null ? null
                : new SyntheticGalaxyRow(galaxy.X, galaxy.Y, galaxy.DiameterPx, galaxy.AxisRatio, galaxy.AngleRad * 180.0 / Math.PI,
                    galaxy.NucleusFwhmPx, galaxy.BulgeReffPx, galaxy.DiscScalePx, galaxy.BarLengthPx, galaxy.Arms, galaxy.PitchRad * 180.0 / Math.PI,
                    galaxy.Knots.Length, galaxy.DrawnSigma, [.. galaxy.Peak], galaxy.Capped));
        return (row, injection, catalogueSolved);
    }

    /// <summary>A giant's pedestal read back off its outer halo's table (<see cref="GiantStarDraw.PedestalTable"/>): its flat level
    /// and where it falls to half; null for no table.</summary>
    private static PedestalRow? PedestalOf(ImmutableArray<float> table)
    {
        if (table.IsDefaultOrEmpty || !(table[0] > 0f))
        {
            return null;
        }
        var half = 0.0;
        for (var k = 1; k < table.Length; k++)
        {
            if (table[k] <= table[0] / 2f)
            {
                half = k * OuterHalo.TableStepPx;
                break;
            }
        }
        return new PedestalRow(table[0], half);
    }

    /// <summary>How far outside a cell a listed nucleus still counts as the cell's (<see cref="HoldsNucleus"/>): a galaxy's inner
    /// disc reaches past its nucleus, and a burnt core is up to 12 PSF widths across.</summary>
    internal const int NucleusCellMarginPx = 64;

    /// <summary>Whether a listed nucleus (#1658) lies in the cell at (<paramref name="cellX"/>, <paramref name="cellY"/>) of
    /// <paramref name="tileSize"/> or within <see cref="NucleusCellMarginPx"/> of it, which is where a burnt core (#2642) is not
    /// drawn.</summary>
    internal static bool HoldsNucleus(ImmutableArray<GalaxyNuclei.Nucleus> nuclei, int cellX, int cellY, int tileSize)
    {
        if (nuclei.IsDefaultOrEmpty) return false;
        foreach (var n in nuclei)
        {
            if (n.X >= cellX - NucleusCellMarginPx && n.X < cellX + tileSize + NucleusCellMarginPx
                && n.Y >= cellY - NucleusCellMarginPx && n.Y < cellY + tileSize + NucleusCellMarginPx)
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>Whether the rows carry a saturated star's top and listed V (#2739): when one of that flight's options is on, so an
    /// export without them writes the rows it did.</summary>
    internal static bool RecordsTops(Options options) => options.SpikesByOptics || options.GiantsListedBySize || options.BurntCoreStar;

    /// <summary>#2739: the streams of the star beside a burnt core, each xor the draw's seed: its shape and place, its looks, and its
    /// catalogue entry. New constants, so every other stream reads as it did.</summary>
    private const int BurntStarStream = 0x1d8e4e27, BurntStarLooksStream = 0x5be0cd19, BurntStarCatalogueStream = 0x3b9a73c9;

    /// <summary>
    /// #2739: one session's spikes by its optics (<see cref="SpikesByOptics"/>), or null where its optics draw none. The kind is the
    /// first <see cref="Options.SpikeOpticsOverrides"/> that names the session, else the master's TELESCOP through
    /// <see cref="OpticalSystems.Classify"/>; the angle is the session's bright stars' reading where they show spikes at the fold
    /// the kind draws, else the override's, else one drawn once from the session's stream (<see cref="SpikesByOptics.SessionStream"/>,
    /// seeded by the export seed and the session, so no cell's or draw's); the share is drawn once from the same stream. The log
    /// line says the kind, where it came from, the angle and where that came from.
    /// </summary>
    private static StarSpikeDraw? ChooseSpikesByOptics(Options options, string sessionId, Image master, int channels, ImmutableArray<FittedStar> catalogue,
        BitMatrix? absent, double psfFwhmPx, ILogger? logger)
    {
        var telescope = master.ImageMeta.Telescope ?? "";
        SpikeOpticsOverride? given = null;
        if (!options.SpikeOpticsOverrides.IsDefaultOrEmpty)
        {
            given = options.SpikeOpticsOverrides.FirstOrDefault(o => o.Matches(sessionId));
        }
        var system = OpticalSystems.Classify(telescope);
        var measured = SpikesByOptics.Measured(telescope, master.ImageMeta.FocalLength);
        var kind = given?.Kind ?? (options.SpikesAsMeasured ? measured.Kind : SpikesByOptics.KindOf(system));
        var kindFrom = given is not null
            ? $"the option {given.Filter}={given.Kind}"
            : options.SpikesAsMeasured
                ? $"TELESCOP '{telescope}' ({measured.Kind}, classified {system.Label}) at {master.ImageMeta.FocalLength} mm"
                : $"TELESCOP '{telescope}' ({system.Label})";
        // The share and the angle's number, both taken whatever the kind, from the session's own stream.
        var stream = SpikesByOptics.SessionStream(DrawSeed(options.Seed, "spikes-by-optics:" + sessionId, 0, 0, 0));
        var share = SpikesByOptics.DrawShare(stream, options.SpikesAsMeasured ? (1.0, 1.0) : options.SpikeShare ?? SpikesByOptics.DefaultShare);
        if (kind == SpikeOptics.None)
        {
            logger?.LogInformation("[degrade] {Session}: optics {From} draw no spikes", sessionId, kindFrom);
            return null;
        }
        var planes = Enumerable.Range(0, channels).Select(c => master.GetChannelSpan(c).ToArray()).ToArray();
        var brightest = catalogue
            .Where(static s => s.Outcome == StarFitOutcome.Subtracted && s.Saturated && float.IsFinite(s.X) && float.IsFinite(s.Y)
                && s.ChannelAmplitudes.Length > 0 && s.ChannelAmplitudes.All(float.IsFinite))
            .OrderByDescending(static s => s.ChannelAmplitudes.Max())
            .Select(static s => ((double)s.X, (double)s.Y))
            .ToList();
        int fold;
        SpikeAngleReading? reading;
        string what;
        if (kind == SpikeOptics.Reflector)
        {
            fold = StarSpikeDraw.DefaultFold;
            reading = StarSpikeDraw.Measure(planes, master.Width, master.Height, absent, brightest, fold);
            what = "four-vane spikes";
        }
        else
        {
            // A given blade count, or the one the archive's stars show for the focal length; a few stars' own reading is weaker.
            int? blades = given?.Blades ?? (options.SpikesAsMeasured ? measured.Blades : null);
            reading = blades is { } count
                ? StarSpikeDraw.Measure(planes, master.Width, master.Height, absent, brightest, SpikesByOptics.RaysForBlades(count))
                : StarSpikeDraw.MeasureBestFold(planes, master.Width, master.Height, absent, brightest, SpikesByOptics.IrisFolds);
            fold = reading?.Fold ?? SpikesByOptics.RaysForBlades(blades ?? SpikesByOptics.DefaultBlades);
            what = blades is { } bladeCount
                ? $"iris rays, {fold} of them ({bladeCount} blades)"
                : reading is null
                    ? $"iris rays, {fold} of them (the default {SpikesByOptics.DefaultBlades} blades: no iris fold read)"
                    : $"iris rays, {fold} of them (read from its stars)";
        }
        var drawn = SpikesByOptics.DrawAngleRad(stream, fold);
        double angle;
        string angleFrom;
        if (reading is not null)
        {
            (angle, angleFrom) = (reading.AngleRad, $"read from {reading.Stars} stars agreeing ({reading.Coherence:F2})");
        }
        else if (given?.AngleDeg is { } deg)
        {
            (angle, angleFrom) = (deg * Math.PI / 180.0, "given by the option");
        }
        else
        {
            (angle, angleFrom) = (drawn, "drawn once for the session");
        }
        logger?.LogInformation("[degrade] {Session}: optics from {From}: {Kind}, {What}, one angle {Angle:F1} deg ({AngleFrom}), carried by {Share:P1} of its saturated stars with a top of {MinTop} px or more and of its giants",
            sessionId, kindFrom, kind, what, angle * 180.0 / Math.PI, angleFrom, share, StarSpikeDraw.MinTopPx);
        var drawnSpikes = new StarSpikeDraw(angle, psfFwhmPx) { LineCount = SpikesByOptics.LinesForFold(fold), Share = share };
        return options.SpikesAsMeasured ? SpikesByOptics.AsMeasured(drawnSpikes) : drawnSpikes;
    }

    /// <summary>#2292: one draw's giant star (<see cref="GiantStarDraw.Draw"/>) in the colour and at the clip levels of the master's
    /// own saturated stars (<see cref="InjectionPopulation.GiantSource"/>), or null where the draw gains none. Takes the same
    /// count of numbers from <paramref name="rng"/> whatever it draws.</summary>
    private static InjectedStar? GiantFor(GiantStarDraw giants, InjectionPopulation population, Random rng, int size, float[][] basePlanes, BitMatrix? absent,
        IReadOnlyList<(double X, double Y, double RadiusPx)>? keepOut, (double X, double Y)? standAt, StarSpikeDraw? spikes = null, Random? looks = null,
        TileInDraw? tile = null)
    {
        var (colour, clips) = population.GiantSource(rng);
        return giants.Draw(rng, size, basePlanes, absent, colour, clips, keepOut, standAt, spikes, looks, tile);
    }

    /// <summary>R14: a drawn saturated star with the session's spikes on every channel, scaled to its own top: its brightest
    /// clipped channel's clip over its peak, and where its profile falls to that. The spikes fade out by the star's reach
    /// (<see cref="InjectedStar.ReachPx"/>, else <see cref="StarInjection.MaxRadiusPx"/>), past which nothing of the star is
    /// drawn, so a long spike ends softly instead of at an edge. A star with no clipped channel is returned as it is. Takes
    /// <see cref="StarSpikeDraw.Numbers"/> numbers of <paramref name="rng"/> whatever it draws (<see cref="StarSpikeDraw.NumbersWithShare"/> where the session gives a share, which also leaves a star whose top is under <see cref="StarSpikeDraw.MinTopPx"/> bare).</summary>
    internal static InjectedStar WithSpikes(InjectedStar star, StarSpikeDraw spikes, Random rng)
    {
        var (u0, u1, u2) = (rng.NextDouble(), rng.NextDouble(), rng.NextDouble());
        // #2739: with a share the star's chance is a fourth number, taken whatever it draws, so no other star's numbers move.
        var chance = spikes.Share is null ? 0.0 : rng.NextDouble();
        var m = -1;
        var best = 0.0;
        for (var c = 0; c < star.Amplitudes.Length; c++)
        {
            if (c < star.ClipLevels.Length && double.IsFinite(star.ClipLevels[c]) && star.ClipLevels[c] > 0 && star.Amplitudes[c] > best)
            {
                (best, m) = (star.Amplitudes[c], c);
            }
        }
        if (m < 0)
        {
            return star;
        }
        var clipOverPeak = Math.Min(1.0, star.ClipLevels[m] / star.Amplitudes[m]);
        var top = star.Profiles[m].RadiusAtFraction(clipOverPeak);
        if (spikes.Share is not null && (!spikes.Carries(chance) || !(top >= StarSpikeDraw.MinTopPx)))
        {
            return star;
        }
        var set = spikes.For(double.IsFinite(top) ? top : 1.0, clipOverPeak, u0, u1, u2, star.ReachPx ?? StarInjection.MaxRadiusPx);
        return star with { Profiles = [.. star.Profiles.Select(p => p with { Spikes = set })] };
    }

    /// <summary>The discs, in the cell's coordinates, a giant on the nebula keeps off: the draw's burnt core and a kept core (three
    /// of their widths and the largest top round each) and a listed nucleus within <see cref="NucleusCellMarginPx"/> of the cell
    /// (that margin and the top round it), whose skirt can stand just under half the clip and so pass the half-clip rule; and a
    /// synthetic galaxy (R14) to where its taper begins and the top round it, so no giant stands on a galaxy the truth keeps.</summary>
    internal static List<(double X, double Y, double RadiusPx)> GiantKeepOuts(GiantStarDraw giants, BurntCore? burnt, KeptCore? core,
        ImmutableArray<GalaxyNuclei.Nucleus> nuclei, int cellX, int cellY, int tileSize, SyntheticGalaxy? galaxy = null)
    {
        var discs = new List<(double X, double Y, double RadiusPx)>();
        if (galaxy is not null)
        {
            discs.Add((galaxy.X, galaxy.Y, (SyntheticGalaxies.TaperFromScales * galaxy.DiscScalePx) + giants.MaxTopPx));
        }
        if (burnt is not null)
        {
            discs.Add((burnt.X, burnt.Y, (3.0 * burnt.SigmaMajorPx) + giants.MaxTopPx));
        }
        if (core is not null)
        {
            discs.Add((core.X, core.Y, (3.0 * core.FwhmMajorPx) + giants.MaxTopPx));
        }
        if (!nuclei.IsDefaultOrEmpty)
        {
            foreach (var n in nuclei)
            {
                if (n.X >= cellX - NucleusCellMarginPx && n.X < cellX + tileSize + NucleusCellMarginPx
                    && n.Y >= cellY - NucleusCellMarginPx && n.Y < cellY + tileSize + NucleusCellMarginPx)
                {
                    discs.Add((n.X - cellX, n.Y - cellY, NucleusCellMarginPx + giants.MaxTopPx));
                }
            }
        }
        return discs;
    }

    /// <summary>
    /// The noise a synthetic cell's pixel at <paramref name="level"/> is drawn with: the master's own at that level, or, over a
    /// level that already carries the master's grain (<paramref name="grainLevel"/>, a repaired plate's, #2288), only what the
    /// light drawn onto it adds, as a draw adds its stars' (zero where nothing was drawn).
    /// </summary>
    internal static double NoiseOver(LinearDegradation.NoiseCalibration calibration, double level, float? grainLevel, double masterDepth)
    {
        var sigma = calibration.SigmaAt(level, masterDepth);
        if (grainLevel is not { } carried)
        {
            return sigma;
        }
        var under = calibration.SigmaAt(carried, masterDepth);
        return Math.Sqrt(Math.Max(0.0, (sigma * sigma) - (under * under)));
    }

    /// <summary>
    /// R2d's D2: one cell's synthetic background (<see cref="SyntheticBackground.Cell"/>) with the master's own noise in its
    /// own shape at the master's depth, written as the clean tile with its conditioning plane (the noise-free level's, as an
    /// injected draw's is). Returns the noisy linear planes the cell's draws inject into, the knots, the kept core (#1658,
    /// with <paramref name="keptCores"/>, drawn from a stream of its own) and the clean tile's MAD. A pixel on the canvas ring
    /// keeps the plate's own value, so the ring stays what it was. <paramref name="sceneCalibrations"/>, where given, is the
    /// level the knots and kept cores are sized against in place of the one in <paramref name="calibrations"/>. With
    /// <paramref name="burntCores"/> (#2642) a share of the cells has its brightest nebula raised past a channel's clip, from a
    /// stream of its own; the noise is drawn at the raised level and the cell then clipped per channel, so a plateau carries
    /// no noise, as a stack's does where every sub clipped. With <paramref name="galaxies"/> (R14) a share of the cells without a
    /// kept core holds a galaxy with structure in its level, from a stream of its own; such a cell draws no burnt core and no
    /// reflection nebula.
    /// </summary>
    private static (float[][] Planes, ImmutableArray<SyntheticBackground.Knot> Knots, KeptCore? Core, BurntCore? Burnt, ReflectionNebula? Reflection, SyntheticGalaxy? Galaxy, double CleanMad) SyntheticCell(
        Options options, SyntheticBackground synthetic, Image unitPlate, BitMatrix? absent, CellSpec cell,
        LinearDegradation.NoiseCalibration[] calibrations, double masterDepth, int stackedFrames, int seed,
        float[] origMin, double[] balances, string tilePath, string sigmaPath, string sessionId, KeptCores? keptCores = null,
        ChannelNoiseCorrelation? noiseCorrelation = null, ChannelNoiseStructure? noiseStructure = null,
        LinearDegradation.NoiseCalibration[]? sceneCalibrations = null, Action<float[][], int, int, int>? nuclei = null,
        BurntCores? burntCores = null, ReflectionNebulae? reflections = null,
        Func<BurntCore?, KeptCore?, IReadOnlyList<(double X, double Y, double RadiusPx)>>? reflectionKeepOut = null,
        SyntheticGalaxies? galaxies = null, ContextDraw? context = null)
    {
        // With a context (R15) the cell is its draw's square, the tile that square's middle (context's offset); without, the
        // cell is the tile. The background, its texture and knots and the noise are drawn over the square; the kept core, the
        // galaxy, the burnt core and the reflection nebula are placed in the tile (`tile`), in its coordinates, as a tile drawn
        // alone places them, and their light is laid into the square.
        var size = cell.TileSize;
        var channels = unitPlate.ChannelCount;
        var tile = context?.Tile;
        // The knots' and kept cores' peaks are in noise sigma of the level their ranges were set against: the recorded one, which
        // the plate's bound (#1786) does not move. The noise below is drawn at the level of calibrations.
        var noiseSigma = (sceneCalibrations ?? calibrations).Select(k => k.SigmaAt(k.BackgroundAdu, masterDepth)).ToArray();
        // A window's knots are as many a tile's area as a tile's own (a 256 px square counts one), so the tile in it holds as many.
        var level = synthetic.Cell(cell.X, cell.Y, size, noiseSigma, new Random(seed), out var knots, knotsByArea: context is not null);
        // #2288: a repaired plate holds the master's own grain, so the noise below is only what the light drawn onto it adds;
        // its level before anything is drawn is kept to say how much that is.
        var grainLevel = synthetic.CarriesGrain ? Array.ConvertAll<float[], float[]>(level, static p => [.. p]) : null;
        var core = keptCores?.AddTo(level, size, noiseSigma, new Random(seed ^ 0x7f4a7c15), tile);
        // R14: a galaxy with structure, kept whole in the truth, in a cell without a kept core (a kept core is R13's lesson and is
        // left as R13 drew it). Its stream is its own, so every cell without a galaxy is as before.
        var galaxy = core is null ? galaxies?.AddTo(level, size, noiseSigma, new Random(seed ^ unchecked((int)0x9b05688c)), tile) : null;
        // #2642 before #1658: a burnt core raises the cell's brightest NEBULA, so it is placed before a nucleus is put in the
        // level, where it could otherwise pick the nucleus and clip it; a cell without a listed nucleus is the same either way.
        // A cell that holds a kept core draws no burnt core (R13, #2695): the core is the cell's brightest light, so a burnt core
        // would centre on it and clip a galaxy core the truth keeps, a bright clipped core kept, the lesson R11's arm b is read
        // as having learned (#2684). The burnt core's stream is its own, so every cell without a kept core is as before. A cell
        // that holds a synthetic galaxy (R14) draws none for the same reason.
        var burnt = core is null && galaxy is null ? burntCores?.AddTo(level, size, noiseSigma, new Random(seed ^ 0x2c1b3c6d), tile) : null;
        // #1658: a listed nucleus is in the level, so the noise below is drawn at its light and the stars land on it.
        nuclei?.Invoke(level, size, cell.X, cell.Y);
        // M45: a nebula lit by a star, kept off the burnt core, the kept core and a listed nucleus, and off the canvas ring; never
        // in a cell that holds a synthetic galaxy (R14), whose giant would stand on the galaxy.
        ReflectionNebula? reflection = null;
        if (reflections is not null && galaxy is null)
        {
            BitMatrix? cellAbsent = null;
            if (absent is { } frameAbsent)
            {
                var mask = new BitMatrix(size, size);
                for (var y = 0; y < size; y++)
                {
                    for (var x = 0; x < size; x++)
                    {
                        var (fx, fy) = (cell.X + x, cell.Y + y);
                        mask[y, x] = fx < 0 || fy < 0 || fx >= unitPlate.Width || fy >= unitPlate.Height || frameAbsent[fy, fx];
                    }
                }
                cellAbsent = mask;
            }
            reflection = reflections.AddTo(level, size, noiseSigma, cellAbsent, reflectionKeepOut?.Invoke(burnt, core), new Random(seed ^ 0x6a09e667), tile);
        }
        var (shape, warpSigma) = DrawNoiseShape(options, seed);
        var noiseRng = new Random(seed ^ 0x5bd1e995);
        var fields = NoiseFieldsFor(shape, warpSigma, size, stackedFrames, noiseRng, channels, noiseCorrelation,
            noiseStructure, noiseStructure is null ? null : new Random(seed ^ 0x2e8d1f6b), SensorSigmasFor(options, calibrations));
        var noisy = new float[channels][];
        var noisyPlanes = new float[channels][,];
        var levelPlanes = new float[channels][,];
        for (var c = 0; c < channels; c++)
        {
            var field = fields[c];
            var plate = CutClamped(unitPlate, c, cell.X, cell.Y, size, size);
            var plane = new float[size * size];
            var noisyPlane = new float[size, size];
            var levelPlane = new float[size, size];
            for (var y = 0; y < size; y++)
            {
                for (var x = 0; x < size; x++)
                {
                    var i = (y * size) + x;
                    var fx = cell.X + x;
                    var fy = cell.Y + y;
                    var ring = fx < 0 || fy < 0 || fx >= unitPlate.Width || fy >= unitPlate.Height || (absent is { } a && a[fy, fx]);
                    var l = ring ? plate[i] : level[c][i];
                    var v = ring ? plate[i] : (float)(l + (NoiseOver(calibrations[c], l, grainLevel?[c][i], masterDepth) * field[i]));
                    if (burnt is not null && !ring)
                    {
                        var clip = (float)burnt.Clip[c];
                        v = Math.Min(v, clip);
                        l = Math.Min(l, clip);
                    }
                    plane[i] = v;
                    noisyPlane[y, x] = v;
                    levelPlane[y, x] = l;
                }
            }
            noisy[c] = plane;
            noisyPlanes[c] = noisyPlane;
            levelPlanes[c] = levelPlane;
        }

        var noisyImage = new Image(noisyPlanes, BitDepth.Float32, 1f, 0f, unitPlate.Pedestal, unitPlate.ImageMeta);
        var levelImage = new Image(levelPlanes, BitDepth.Float32, 1f, 0f, unitPlate.Pedestal, unitPlate.ImageMeta);
        Image? noisyStretched = null;
        Image? levelStretched = null;
        try
        {
            noisyStretched = noisyImage.MtfStretchWith(origMin, balances);
            double cleanMad;
            if (context is null)
            {
                cleanMad = DatasetTileExporter.WriteTile(noisyStretched, PixelPoint.Empty, size, tilePath, sessionId);
                levelStretched = levelImage.MtfStretchWith(origMin, balances);
                WriteSigmaTile(levelStretched, origMin, balances, calibrations, masterDepth, sigmaPath);
            }
            else
            {
                // The clean tile is the window's middle, its plane over that tile alone as a tile drawn alone has it; a target
                // gets no context.
                cleanMad = DatasetTileExporter.WriteTile(noisyStretched, new PixelPoint(context.OffsetX, context.OffsetY), context.TileSize, tilePath, sessionId);
                levelStretched = levelImage.MtfStretchWith(origMin, balances);
                var levelTile = CutTile(levelStretched, context.OffsetX, context.OffsetY, context.TileSize);
                try
                {
                    WriteSigmaTile(levelTile, origMin, balances, calibrations, masterDepth, sigmaPath);
                }
                finally
                {
                    levelTile.Release();
                }
            }
            return (noisy, knots, core, burnt, reflection, galaxy, cleanMad);
        }
        finally
        {
            levelStretched?.Release();
            noisyStretched?.Release();
            levelImage.Release();
            noisyImage.Release();
        }
    }

    /// <summary>
    /// Reads one draw's injected stars back off its linear planes: each unsaturated star in the significance band, clear of
    /// the tile's edge and of every other injected star, fitted per channel on the draw minus the plate (its own noise in
    /// it); each saturated star's plateau and edge on the draw's luminance; and any pixel the noise-free render put past a
    /// saturated star's clip within 3 px of its centre, where the plate was under the clip.
    /// </summary>
    private static void Measure(
        InjectionMeasures measures, InjectionPlan plan, InjectedStar[] stars, InjectionRender render, float[][] basePlanes, float[][,] planes,
        double[] floors, int size)
    {
        measures.Requested += plan.Requested;
        measures.Placed += plan.Placed;
        var channels = basePlanes.Length;
        var lum = new float[size * size];
        for (var c = 0; c < channels; c++)
        {
            for (var y = 0; y < size; y++)
            {
                for (var x = 0; x < size; x++)
                {
                    lum[(y * size) + x] += planes[c][y, x] / channels;
                }
            }
        }
        float[][]? diff = null;
        foreach (var star in stars)
        {
            if (star.Saturated)
            {
                if (InjectionMeasure.SaturatedShape(lum, size, size, star.X, star.Y) is { } shape)
                {
                    measures.Injected.Add(shape);
                }
                for (var c = 0; c < channels; c++)
                {
                    for (var y = Math.Max(0, (int)star.Y - 3); y <= Math.Min(size - 1, (int)star.Y + 3); y++)
                    {
                        for (var x = Math.Max(0, (int)star.X - 3); x <= Math.Min(size - 1, (int)star.X + 3); x++)
                        {
                            if ((x - star.X) * (x - star.X) + (y - star.Y) * (y - star.Y) <= 9.0
                                && render.Planes[c][(y * size) + x] > star.ClipLevels[c] + 1e-6
                                && basePlanes[c][(y * size) + x] < star.ClipLevels[c])
                            {
                                measures.ClipExceeded++;
                            }
                        }
                    }
                }
                continue;
            }
            var widest = star.Profiles.Max(static p => p.FwhmPx);
            var reach = Math.Max(4.0, 2.5 * 1.2 * widest) + 1.0;
            if (star.X < reach || star.Y < reach || star.X > size - 1 - reach || star.Y > size - 1 - reach)
            {
                continue;
            }
            var clear = Math.Max(12.0, 4.0 * widest);
            if (stars.Any(o => !ReferenceEquals(o, star) && ((o.X - star.X) * (o.X - star.X)) + ((o.Y - star.Y) * (o.Y - star.Y)) < clear * clear))
            {
                continue;
            }
            if (diff is null)
            {
                diff = new float[channels][];
                for (var c = 0; c < channels; c++)
                {
                    diff[c] = new float[size * size];
                    for (var y = 0; y < size; y++)
                    {
                        for (var x = 0; x < size; x++)
                        {
                            diff[c][(y * size) + x] = planes[c][y, x] - basePlanes[c][(y * size) + x];
                        }
                    }
                }
            }
            for (var c = 0; c < channels; c++)
            {
                var significance = star.Amplitudes[c] / (floors[c] / InjectionFloorSigma);
                if (!(significance >= MeasureMinSignificance && significance <= MeasureMaxSignificance))
                {
                    continue;
                }
                var drawn = star.Profiles[c];
                if (measures.ReferenceFor(c, drawn) is { } reference
                    && InjectionMeasure.FitMoffat(diff[c], size, size, star.X, star.Y, drawn.FwhmPx * 1.2) is { Converged: true } fit)
                {
                    measures.FwhmRatio[c].Add(fit.FwhmPx / reference.FwhmPx);
                    measures.BetaRatio[c].Add(fit.Beta / reference.Beta);
                    measures.BetaFitted[c].Add(fit.Beta);
                    if (c == 0)
                    {
                        measures.AxisRatioDrawn.Add(drawn.AxisRatio);
                        measures.AxisRatioFitted.Add(fit.AxisRatio);
                    }
                }
            }
        }
    }

    private static InjectionMeasureRow Summarise(InjectionMeasures m, string sessionId, Options options, int draws)
    {
        var channels = m.FwhmRatio.Length;
        return new InjectionMeasureRow(
            sessionId, options.Placement.ToString(), options.Profile.ToString(), draws, m.Requested, m.Placed,
            [.. Enumerable.Range(0, channels).Select(c => m.FwhmRatio[c].Count)],
            [.. Enumerable.Range(0, channels).Select(c => MedianOf(m.FwhmRatio[c]))],
            [.. Enumerable.Range(0, channels).Select(c => MedianOf(m.BetaRatio[c]))],
            [.. Enumerable.Range(0, channels).Select(c => MedianOf(m.BetaFitted[c]))],
            MedianOf(m.AxisRatioDrawn), MedianOf(m.AxisRatioFitted),
            m.Injected.Count, MedianOf([.. m.Injected.Select(static s => (double)s.PlateauPx)]),
            MedianOf([.. m.Injected.Select(static s => s.EdgePx).Where(double.IsFinite)]),
            m.Real.Count, MedianOf([.. m.Real.Select(static s => (double)s.PlateauPx)]),
            MedianOf([.. m.Real.Select(static s => s.EdgePx).Where(double.IsFinite)]),
            m.ClipExceeded);
    }

    /// <summary>The mean of an image's channels, row-major.</summary>
    internal static float[] Luminance(Image image)
    {
        var (channels, width, height) = image.Shape;
        var lum = new float[width * height];
        for (var c = 0; c < channels; c++)
        {
            var plane = image.GetChannelSpan(c);
            for (var i = 0; i < lum.Length; i++)
            {
                lum[i] += plane[i] / channels;
            }
        }
        return lum;
    }

    private static async Task AppendInjectionsAsync(string path, ImmutableArray<InjectionRow> rows, CancellationToken cancellationToken)
    {
        if (rows.IsDefaultOrEmpty)
        {
            return;
        }
        var sb = new System.Text.StringBuilder();
        foreach (var row in rows)
        {
            sb.AppendLine(JsonSerializer.Serialize(row, DatasetDegradationJsonContext.Default.InjectionRow));
        }
        await File.AppendAllTextAsync(path, sb.ToString(), cancellationToken);
    }
}
