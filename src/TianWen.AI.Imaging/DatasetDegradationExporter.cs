using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics;
using TianWen.Lib.Geometry;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using TianWen.AI.Imaging.Onnx;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Dataset;
using TianWen.Lib.Imaging.Enhancement;
using TianWen.Lib.Imaging.Degradation;
using TianWen.Lib.Imaging.Stacking;
using TianWen.Lib.Imaging.StarRemoval;
using TianWen.Lib.Stat;

namespace TianWen.AI.Imaging
{
    /// <summary>
    /// The shared degradation exporter (docs/plans/model-training-roadmap.md section 1 item 3): it
    /// takes a bake's RETAINED LINEAR masters, degrades each one in linear units, and exports the
    /// result through the identical path <see cref="DatasetTileExporter"/> uses, so a degraded tile and
    /// a P0 tile of the same cell are bytes in one convention. One exporter serves three trainings
    /// because they need the same thing and differ only in what "degrade" means: noise injection for
    /// the denoiser (E1), blur plus noise for the deconvolver (E2), star injection for the star remover
    /// (R1, not implemented here because its classical starless plate builder does not exist yet).
    ///
    /// <para><b>Why the retained masters and not the P0 tiles.</b> The stored tiles are MTF-stretched,
    /// and every degradation worth injecting is linear in flux: convolution is, photon noise is. A
    /// stretch is not invertible per tile either, since its parameters are whole-frame and per channel
    /// and are not in the manifest. So the source has to be the linear master, and the export path
    /// afterwards has to be the P0 one, or the model meets a domain it was not trained on (which is the
    /// defect H0 found in the runner: two weeks of training in a stretched domain fed with linear
    /// pixels).</para>
    ///
    /// <para><b>Both sides of a pair share the TARGET's parameters.</b> The unit divisor and the MTF
    /// parameters are measured ONCE on the clean master and applied to every degraded draw
    /// (<see cref="Image.MtfStretchWith"/>). Taking each side's own would encode the stretch difference
    /// as signal: injected noise lifts a frame's maximum, so its unit divisor differs, and a pair would
    /// then differ by a global rescale the net can learn instead of the degradation. It also makes the
    /// transform pointwise, which is what lets a draw be applied to one CELL rather than to the whole
    /// canvas: 300 cells against 24 megapixels, per draw.</para>
    ///
    /// <para><b>Cells come from the P0 manifest, not from a fresh selection.</b> The structure-biased
    /// sampler needs the session's all-frames intersection, which a retained master does not carry, and
    /// re-deriving it would drift. Reading the cells back also gives the per-cell sub noise the level
    /// range is drawn against, and guarantees a degraded tile covers exactly the pixels its P0
    /// counterpart does.</para>
    ///
    /// <para><b>The manifest is P0-shaped on purpose.</b> Rows go into a
    /// <see cref="DatasetTileExporter.ManifestFileName"/> with <c>Frame</c> = <c>master</c> for the clean
    /// target and <c>deg000..</c> for the draws, which the trainer's <c>--prepare</c> already reads
    /// without a line of Python changing: anything that is not one of the three known frame names lands
    /// in its sub slots, so slot 0 is the clean target and slots 1..8 are independent degradations of
    /// it. The degradation PARAMETERS live in their own store beside it rather than as extra columns,
    /// keeping one authority per fact.</para>
    /// </summary>
    public static partial class DatasetDegradationExporter
    {
        /// <summary>Per-tile degradation parameters, one row per degraded tile.</summary>
        public const string DegradationManifestFileName = "degradations.jsonl";

        /// <summary>Frame name of the clean target: the same string P0 uses, so it lands in slot 0.</summary>
        public const string FrameClean = DatasetTileExporter.FrameMaster;

        /// <summary>Frame name of the n-th degraded draw.</summary>
        public static string FrameForDraw(int draw) => "deg" + draw.ToString("D3", CultureInfo.InvariantCulture);

        /// <summary>What the exporter does to a frame.</summary>
        public enum DegradationMode
        {
            /// <summary>Add noise only: the denoiser's supervised arm (denoiser-training.md E1).</summary>
            Noise = 0,

            /// <summary>Convolve with a drawn PSF, then add noise: the deconvolver's pairs (deconvolver-training.md E2).</summary>
            Blur = 1,

            /// <summary>Inject stars into a starless plate: the star remover's pairs (star-remover-training.md R1). The clean
            /// tile is the plate, each draw the plate plus injected stars and their own noise.</summary>
            Stars = 2,
        }

        /// <summary>The spatial shape of the injected noise; the one thing the H2 arms differ in.</summary>
        public enum NoiseShape
        {
            /// <summary>Uncorrelated. The S-white arm.</summary>
            White = 0,

            /// <summary>Correlated by a bilinear resample, as a registered stack's noise is. The S-warped arm.</summary>
            Warped = 1,
        }

        /// <summary>The <c>STRATEGY</c> card of a Bayer-drizzled master, as the integration writes it.</summary>
        private const string DrizzleStrategy = nameof(Lib.Imaging.Stacking.IntegrationStrategyKind.BayerDrizzle);

        /// <summary>What the injected noise is anchored on.</summary>
        public enum NoiseAnchorKind
        {
            /// <summary>Each cell on the MAD of its own subs' tiles, channel 0's calibration carried to every
            /// channel: every export up to E16a.</summary>
            SubMad = 0,

            /// <summary>Each session on its half pairs' scatter over quiet pixels, one calibration per channel
            /// (<see cref="HalfPairNoise"/>). A bright cell's structure cannot read as noise, and each channel carries its
            /// own noise; but the bake writes half pairs for some sessions only.</summary>
            HalfPairs = 1,

            /// <summary>Each cell on its subs' own recorded calibrations, one per channel: the median over the cell's
            /// subs of what each sub's manifest row records (<see cref="StretchedNoise.TryEstimateCalibration"/> on the
            /// sub's own frame, its quiet blocks, never the cell), carried to the master by sqrt(N). <b>It misses the
            /// master's noise</b>, which E16b's D2 measured: every frame of a bake is unit-scaled by its OWN divisor
            /// (<see cref="Image.ModelInputDivisor"/>), so a sub's calibration is on the sub's scale, 1.08 to 8.3
            /// times off the master's; and a Bayer-drizzled master's red and blue integrate a quarter of the photosites
            /// and its green half, so sqrt(N) is not its depth. Kept for the record of that check.</summary>
            SubCalibrations = 2,

            /// <summary>Each session on its master's own recorded calibration, one per channel: what the master's
            /// manifest rows record (<see cref="StretchedNoise.TryEstimateCalibration"/> on the master itself, the
            /// estimator a runner calls on its input), read as the master's own noise, so one sub is that sigma times
            /// sqrt(N). On the master's scale and at its depth by construction, whatever integrated it, and the
            /// conditioning plane's master term is then exactly what the runner would estimate. E16b, third
            /// amendment.</summary>
            MasterCalibration = 3,
        }

        /// <summary>
        /// One degraded tile's parameters. Joined to the tile manifest on
        /// (<see cref="SessionId"/>, <see cref="CellX"/>, <see cref="CellY"/>, <see cref="Frame"/>).
        /// </summary>
        /// <param name="Tile">Blob path relative to the output directory.</param>
        /// <param name="SessionId">Portable session id.</param>
        /// <param name="Frame">The draw's frame name (<see cref="FrameForDraw"/>).</param>
        /// <param name="CellX">Cell origin X on the session canvas.</param>
        /// <param name="CellY">Cell origin Y.</param>
        /// <param name="Draw">Draw index within the cell.</param>
        /// <param name="Mode">Degradation mode.</param>
        /// <param name="Shape">Noise shape.</param>
        /// <param name="StackedFrames">Frames integrated into the source master (its <c>STACK_N</c>).</param>
        /// <param name="DepthScale">Injected noise level as a multiple of ONE sub's noise, drawn log-uniform.
        /// <see cref="MasterDepth"/> is interior to that range by construction, because the bottom of the
        /// range is derived from it per session rather than fixed.</param>
        /// <param name="OneSubSigma">Measured noise of one sub at the cell's background, unit-scaled linear.</param>
        /// <param name="BackgroundLevel">The cell's robust background, unit-scaled linear.</param>
        /// <param name="AdjacentDiffSigma">The structure-insensitive noise estimate of the same cell, as a
        /// diagnostic: it reads lower than the MAD wherever the cell carries nebulosity, and lower again
        /// because a stacked frame's noise is correlated.</param>
        /// <param name="ExtraFwhmPx">Blur mode: the ADDED FWHM in pixels (composes in quadrature with the
        /// frame's own). Zero in noise mode.</param>
        /// <param name="MoffatBeta">Blur mode: the drawn Moffat exponent.</param>
        /// <param name="Elongation">Blur mode: major/minor axis ratio of the kernel.</param>
        /// <param name="PositionAngleDeg">Blur mode: kernel major-axis angle in the pixel frame.</param>
        /// <param name="FieldRadius">Cell centre distance from the frame centre over the half-diagonal, so
        /// 0 is the centre and 1 a corner. The covariate H7 (position-varying PSF) needs.</param>
        /// <param name="NoiseAnchor">Which measurement set the level: <c>sub-noisemad</c> (a real sub's
        /// measured noise, converted to linear through the MTF slope) or <c>master-mad</c> (the fallback
        /// when the cell has no sub rows, which reads a cell's structure as noise and overstates it).</param>
        /// <param name="MasterDepth">The session's own master depth, 1/sqrt(StackedFrames): the level the
        /// model meets at inference. It must be INTERIOR to the drawn range, which is what makes the
        /// bottom of that range a per-session value rather than a constant.</param>
        /// <param name="Seed">The draw's RNG seed, so one tile can be re-derived on its own.</param>
        /// <param name="Psf01Estimated">Blur mode: the conditioning scalar <see cref="HfdPsfEstimator"/>
        /// reads off the DEGRADED cell, in the LINEAR domain and under TianWen's own
        /// <c>[0.5, 4.0]</c> px contract. <b>This is the label a trained model may use</b>, because it
        /// is the only one inference can obtain: on a real frame there is no kernel, only what the
        /// estimator reads. NaN when the estimator found no stars and fell back to its default radius,
        /// so a consumer drops the row rather than training on a constant nothing measured.</param>
        /// <param name="Psf01FromKernel">Blur mode: the same scalar computed from the KERNEL instead,
        /// the clean cell's own measured width composed with the kernel as applied. Available
        /// only in training, which is exactly H2's point; recorded so the two labels can be compared
        /// as an arm rather than argued about. NaN when the clean cell yielded no measurement.</param>
        /// <param name="Psf01Stars">Stars the estimator measured <see cref="Psf01Estimated"/> from.
        /// Zero means the fallback fired.</param>
        /// <param name="CleanFwhmPx">The clean cell's own median star FWHM, measured once per cell by
        /// the same estimator. The frame's existing blur, which the drawn kernel adds to.</param>
        /// <param name="BlurRatioDrawn">Blur mode under the ratio draw (<see cref="Options.MinBlurRatio"/>):
        /// the drawn blurred/clean width ratio the kernel was solved for. Null under the pixel draw.</param>
        /// <param name="ComposedFwhmPx">Blur mode: the width the clean cell's core reaches under the kernel
        /// AS APPLIED, by Moffat composition with the sampled kernel; the realised blur, which the nominal
        /// <see cref="ExtraFwhmPx"/> under-states below about 1.5 px. Divided by <see cref="CleanFwhmPx"/>
        /// it is the realised ratio, to be read against <see cref="BlurRatioDrawn"/>.</param>
        /// <param name="EffectiveKernelFwhmPx">Blur mode: the continuous Moffat width the drawn kernel is
        /// worth AS SAMPLED on this cell's core (<c>MoffatComposition.EffectiveKernelFwhm</c>, E1f), the truth
        /// an estimated kernel width is read against; under about 1.5 px it is less than
        /// <see cref="ExtraFwhmPx"/>.</param>
        /// <param name="KernelSource">Under <see cref="Options.EstimateKernels"/>: "estimated" when both
        /// profile fits returned and the kernel columns are the estimator's, "drawn" when one refused and
        /// they carry the drawn kernel's effective width and exponent instead. Null when kernels were not
        /// estimated.</param>
        /// <param name="CleanFitFwhmPx">The profile fit's width on the linear clean cell's green plane.</param>
        /// <param name="CleanFitBeta">Its exponent (core fit, E1g-2's meaning).</param>
        /// <param name="ObservedFitFwhmPx">The profile fit's width on the linear degraded cell's green plane,
        /// at that plane's own detections.</param>
        /// <param name="ObservedFitBeta">Its exponent.</param>
        /// <param name="EstimatedKernelFwhmPx">The kernel the operator trains on: the difference width by
        /// Moffat composition of the two fits (0 when the degraded fit is no wider), or the drawn kernel's
        /// effective width when <see cref="KernelSource"/> is "drawn".</param>
        /// <param name="EstimatedKernelBeta">The degraded fit's exponent (the shape from the fit), or the drawn
        /// exponent when <see cref="KernelSource"/> is "drawn".</param>
        /// <param name="KernelEstimateRefusal">Which fit refused and why ("clean TooFewStacked", "observed
        /// PoorFit"), null when both returned.</param>
        /// <param name="WarpSigma">The extra smoothing THIS draw's warped noise carried, in pixels, or null for
        /// a white draw and for one drawn from the sensor (<see cref="Options.GrainFromSensor"/>, its Shape "Sensor"). Recorded per draw because <see cref="Options.WarpResampleSigmaMax"/> and
        /// <see cref="Options.WhiteFraction"/> make the shape vary within one export, and a row that named
        /// only the export's setting would say nothing about the tile beside it.</param>
        /// <param name="SigmaTile">The draw's per-pixel conditioning plane (E16), relative to the output root:
        /// the noise this INPUT carries after the stretch, the master's own depth and the injected one in
        /// quadrature, by <see cref="StretchedNoise.Plane"/> in its units, one channel of raw little-endian fp16
        /// like the tiles. Null in an export from before E16.</param>
        /// <param name="Stretch">Stars mode: whose parameters the pair was stretched with, "plate" or "master" (#1776); null
        /// in an export from before it was recorded, which is "plate".</param>
        /// <param name="StretchSkySlopeRatio">Stars mode: per channel, the master's MTF slope at its own sky over the plate's
        /// at the same value, whichever stretch the pair took: how much more steeply inference stretches this master.</param>
        /// <param name="NoiseStructure">Stars mode: "cross-lags" when the pair's noise was drawn with the master's spatial
        /// cross-structure between channels (S4b, #1781); null when it was not.</param>
        /// <param name="NoiseStructureShrink">With <paramref name="NoiseStructure"/>: the factor the session's measured
        /// cross-correlations were drawn at, 1 when the fit reached them, below it when they were shrunk toward independent.</param>
        /// <param name="NoiseScale">Stars mode: the times the master's noise the pair's plate carries (<see cref="Options.NoiseScale"/>,
        /// #1947); null when it carries the master's own.</param>
        /// <param name="PlateNoiseRatio">Stars mode (#1786): per channel, the starless plate's noise over the master's recorded
        /// one, AS READ. A channel from <c>StretchedNoise.MinPlateNoiseRatio</c> to under 1 was drawn at that share of the
        /// recorded level; a channel at 1 or more, or under the minimum (a plate too quiet to be the master less its stars),
        /// was drawn at the recorded level. A channel whose recorded sigma is not positive has no ratio to take and says 1.
        /// Null where nothing was read: with <see cref="Options.NoiseAsRecorded"/>, under
        /// a <see cref="Options.NoiseScale"/>, and for a plate with no block to read.</param>
        /// <param name="StretchBlackPointSigma">Stars mode (#2309): how many sky-noise sigma under its median each channel's
        /// black point was set for this pair's stretch (<see cref="Options.BlackPointSigma"/>); null where it is the
        /// channel's minimum, as every export before 2026-11-21 wrote. A model trained on such rows states the same
        /// number in its contract.</param>
        /// <param name="StretchWellCovered">True where this pair's unit range (<see cref="Image.ModelInputDivisorWithin"/>) and stretch statistics were read over
        /// the master's well-covered area alone and its cell lies inside it (<see cref="Options.StretchWellCovered"/>); null
        /// otherwise, and then not written, so a row without the option is the bytes it always was. A model trained on such rows
        /// says so in its contract.</param>
        /// <param name="StretchBlackPointQuantile">Stars mode (R11): the quantile of each channel's pixels its black point was
        /// set at for this pair's stretch (<see cref="Options.BlackPointQuantile"/>); null, and then not written, under the
        /// other two rules, so a row without it is the bytes it always was. A model trained on such rows states it in its
        /// contract.</param>
        public sealed record DegradationRow(
            string Tile,
            string SessionId,
            string Frame,
            int CellX,
            int CellY,
            int Draw,
            string Mode,
            string Shape,
            int StackedFrames,
            double DepthScale,
            double OneSubSigma,
            double BackgroundLevel,
            double AdjacentDiffSigma,
            double ExtraFwhmPx,
            double MoffatBeta,
            double Elongation,
            double PositionAngleDeg,
            double FieldRadius,
            string NoiseAnchor,
            double MasterDepth,
            int Seed,
            double? Psf01Estimated = null,
            double? Psf01FromKernel = null,
            int Psf01Stars = 0,
            double? CleanFwhmPx = null,
            double? BlurRatioDrawn = null,
            double? ComposedFwhmPx = null,
            double? EffectiveKernelFwhmPx = null,
            string? KernelSource = null,
            double? CleanFitFwhmPx = null,
            double? CleanFitBeta = null,
            double? ObservedFitFwhmPx = null,
            double? ObservedFitBeta = null,
            double? EstimatedKernelFwhmPx = null,
            double? EstimatedKernelBeta = null,
            string? KernelEstimateRefusal = null,
            double? WarpSigma = null,
            string? SigmaTile = null,
            double[]? OneSubSigmaPerChannel = null,
            double[]? BackgroundPerChannel = null,
            int? InjectedStars = null,
            int? InjectedSaturated = null,
            string? Placement = null,
            string? Profile = null,
            int? InjectionShortfall = null,
            string? Stretch = null,
            double[]? StretchSkySlopeRatio = null,
            string? NoiseStructure = null,
            double? NoiseStructureShrink = null,
            double? NoiseScale = null,
            double[]? PlateNoiseRatio = null,
            double? StretchBlackPointSigma = null,
            [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? StretchWellCovered = null,
            [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? StretchBlackPointQuantile = null);

        /// <summary>The extension of a tile's conditioning-plane sidecar, beside the tile.</summary>
        public const string SigmaTileExtension = ".sigma.f16";

        /// <summary>The extension of a truth's photo sidecar (<see cref="Options.PhotoTiles"/>): the stacked master itself at the
        /// cell, through the stretch the truth and its draws went through, beside the truth.</summary>
        public const string PhotoTileExtension = ".photo.f16";

        /// <summary>A truth's photo sidecar: beside it, its extension replaced by <see cref="PhotoTileExtension"/>.</summary>
        public static string PhotoPathFor(string tilePath)
            => tilePath.EndsWith(DatasetTileExporter.TileExtension, StringComparison.Ordinal)
                ? string.Concat(tilePath.AsSpan(0, tilePath.Length - DatasetTileExporter.TileExtension.Length), PhotoTileExtension)
                : throw new ArgumentException($"{tilePath} is not a {DatasetTileExporter.TileExtension} tile", nameof(tilePath));

        /// <summary>
        /// The one naming rule for a conditioning plane: beside its tile, the tile's extension replaced by
        /// <see cref="SigmaTileExtension"/>. The trainer's <c>--prepare</c> finds every slot's plane (master, draws,
        /// halves) by this rule, so a tile needs no manifest field to carry one.
        /// </summary>
        public static string SigmaPathFor(string tilePath)
            => tilePath.EndsWith(DatasetTileExporter.TileExtension, StringComparison.Ordinal)
                ? string.Concat(tilePath.AsSpan(0, tilePath.Length - DatasetTileExporter.TileExtension.Length), SigmaTileExtension)
                : throw new ArgumentException($"{tilePath} is not a {DatasetTileExporter.TileExtension} tile", nameof(tilePath));

        /// <summary>
        /// The one writer of a plane file: one channel, raw little-endian fp16 like the tiles, in
        /// <see cref="StretchedNoise.PlaneScale"/> units. Every exporter that writes a plane goes through it, so the
        /// trainer's reader has one format to know.
        /// </summary>
        internal static void WritePlaneFile(ReadOnlySpan<float> plane, string path)
        {
            var halfs = new Half[plane.Length];
            for (var i = 0; i < plane.Length; i++)
            {
                halfs[i] = (Half)plane[i];
            }
            File.WriteAllBytes(path, MemoryMarshal.AsBytes<Half>(halfs).ToArray());
        }

        /// <summary>What to export.</summary>
        /// <param name="BakeRoot">A dataset bake: it must hold <c>tiles-manifest.jsonl</c> and
        /// <c>session-masters/</c>.</param>
        /// <param name="OutDir">Where the degraded cache is written. Never the bake root: the manifest
        /// file name is the same and the trainer would then see both sets as one.</param>
        /// <param name="Mode">Noise only, or blur then noise.</param>
        /// <param name="Shape">Noise shape.</param>
        /// <param name="Draws">Degraded draws per cell. Eight fills the trainer's sub slots.</param>
        /// <param name="CellsPerSession">Cap on cells taken from the P0 manifest (the first N in canonical
        /// order), or 0 for all of them.</param>
        /// <param name="MaxSessions">Cap on sessions, or 0 for all.</param>
        /// <param name="Seed">Base seed; each (session, cell, draw) derives its own from it.</param>
        /// <param name="MinDepthScale">Hard floor of the log-uniform level range, in multiples of one sub.
        /// A CLAMP, not the value: the bottom actually used is the smaller of this and
        /// <paramref name="MasterDepthFraction"/> of the session's own master depth.</param>
        /// <param name="MasterDepthFraction">The bottom of the range as a fraction of the session's master
        /// depth (1/sqrt(StackedFrames)), so the level the model is DEPLOYED at is always interior to the
        /// range rather than at or past its edge.</param>
        /// <param name="MaxDepthScale">Top of the level range.</param>
        /// <param name="WarpResampleSigma">Warped shape only: extra smoothing per realisation, in pixels,
        /// standing in for a resampling kernel wider than bilinear. The knob that calibrates the arm
        /// against the shape a real frame has; measure with --measure-shape rather than guessing.</param>
        /// <param name="MinExtraFwhmPx">Blur mode: bottom of the added-FWHM range.</param>
        /// <param name="MaxExtraFwhmPx">Blur mode: outer limit of the added-FWHM range, in pixels.</param>
        /// <param name="MaxBlurRatio">Blur mode: the per-frame limit, as a multiple of the cell's OWN
        /// measured width, applied on top of <see cref="MaxExtraFwhmPx"/>. Default 2.0 because E1's
        /// oracle, handed the exact kernel, stays within 10 percent of the truth to 2x and leaves the
        /// star about 1.6x too wide beyond it: drawing past that teaches a problem nothing can solve.
        /// 1.0 or less disables it, leaving the pixel cap alone.</param>
        /// <param name="MinBlurRatio">Blur mode: the bottom of the blur-RATIO draw. Above 1.0, and with a
        /// measured clean width in hand, each draw is a ratio of the cell's own width log-uniform in
        /// [<see cref="MinBlurRatio"/>, <see cref="MaxBlurRatio"/>] and the nominal kernel width is SOLVED
        /// so the kernel AS SAMPLED realises it (E1d found a nominal 1 px kernel worth 0.6 to 0.8 px and
        /// a 0.5 px one a near-delta, so a pixel draw left the light end of the training set lighter than
        /// its rows said). 1.0 or less, or a cell with no measured width, falls back to the pixel draw in
        /// [<see cref="MinExtraFwhmPx"/>, <see cref="MaxExtraFwhmPx"/>]. The pixel bounds still clamp the
        /// solved width; <see cref="DegradationRow.ComposedFwhmPx"/> records what was realised either way.
        /// Default 1.05: a blur the oracle recovers in full, above the near-identity a 0.5 px draw was.</param>
        /// <param name="EstimateKernels">Blur mode: run the estimator step on every draw and write its kernel
        /// on the row (E3.0's ground-work). <c>PsfProfileFit</c> with the signal floor on the LINEAR clean
        /// cell's green plane (once per cell) and on the linear degraded cell's, the kernel width by Moffat
        /// composition of the two fits and its shape from the degraded fit
        /// (<see cref="DegradationRow.EstimatedKernelFwhmPx"/>, <see cref="DegradationRow.EstimatedKernelBeta"/>,
        /// <see cref="DegradationRow.KernelSource"/> "estimated"); where either fit refuses the row carries the
        /// drawn kernel's effective width instead, source "drawn", and says which check refused. Opt-in,
        /// because it is a window convolution, a star detection and a profile fit per draw, and
        /// <see cref="SessionResult.Estimator"/> says what each cost. <b>The convolution is the cost, not
        /// the detection</b>, measured 2026-09-13 on the Rosette session (12 cells by 4 draws, a 1024 px
        /// window): the observed window's build (cut, convolve, noise) is 246 ms of a 277 ms draw, a
        /// detection 20 ms, a fit 26 ms. Fitting the observed side at the CLEAN window's detections, one
        /// detection per cell, was built and measured against that: it saved 13 percent of the estimator
        /// and moved the estimated kernel by up to 0.07 px (22 of 46 rows past the pre-registered 0.02),
        /// because the fit's candidate set is the detection's and a blurred window detects a different
        /// set, so it was taken out again; inference detects on the frame it is given, and so does this.
        /// The stored tiles are stretched and a tone curve moves the half-maximum crossing, so this reading
        /// can only be taken here.</param>
        /// <param name="EstimateWindowPx">The square window, centred on the cell, the estimator reads
        /// (<see cref="EstimateKernels"/>); never smaller than the tile. A 256 px cell of a real master holds
        /// about 17 stars where the fit needs 40 (measured 2026-09-07 on the Rosette session: every cell
        /// refused), so the reading is taken over a wider field, as inference takes it over the whole image;
        /// the observed side is the window convolved with the draw's kernel and noised at the draw's level.
        /// Default 1024.</param>
        /// <param name="Force">Re-export a session already present in the degradation store. Refused before any work where
        /// the folder's rows for a session it would export again lie at cells the bake no longer has (it was baked again,
        /// #2980), since the export appends rows and removes none.</param>
        /// <param name="SessionFilters">Case-insensitive substrings of the session id; when non-empty only
        /// sessions matching at least one are exported. The way an arm names its pool without exporting
        /// the whole bake (the 51-session E2 export ran two and a half hours, and the widened arm of
        /// 2026-09-05 wanted nineteen sessions of a 76-session bake).</param>
        /// <param name="WarpResampleSigmaMax">Warped shape only: when above <see cref="WarpResampleSigma"/>,
        /// each DRAW takes its smoothing uniform in [<see cref="WarpResampleSigma"/>, this], one value for
        /// all its channels. A pool of many sensors and stacking paths is not one noise shape (real pairs
        /// read band1/band0 0.26 on a Lanczos bake and 0.46 to 0.62 on a bilinear one), so a model meant
        /// for all of them has to meet the range in training, and a shape-aware conditioning input has
        /// something to read only where the shape varies. 0 (the default) keeps one shape.</param>
        /// <param name="WhiteFraction">Warped shape only: the probability that a draw is white instead,
        /// taken before the smoothing draw. 0 (the default) keeps every draw warped.</param>
        /// <param name="NoiseAnchor">What the injected noise is anchored on (<see cref="NoiseAnchorKind"/>).</param>
        /// <param name="ExtraCellsPath">A cell list (<see cref="DatasetCellList"/>, as <c>tianwen dataset bright-cells</c>
        /// writes it) exported beside each session's seeded sample: a listed cell the sample already holds is not
        /// exported twice, and one the bake does not have fails its session. The sample itself does not change, so
        /// an export with a list holds every cell of the same export without one, byte for byte.</param>
        /// <param name="ListedCellsOnly">Export a session's LISTED cells and no sample: how a session joins an arm for
        /// its bright cells alone (E16b's widened pool). A session with none listed is skipped.</param>
        /// <param name="DrizzleWarpResampleSigma">Warped shape only: the smoothing for a session whose master is a Bayer
        /// drizzle (its <c>STRATEGY</c> card), in place of <see cref="WarpResampleSigma"/>; null keeps one value for
        /// every session. A bake mixes the two integrations and their noise has two shapes: a drizzled master's half
        /// pairs read band1/band0 0.31 to 0.33 in every channel, which bilinear alone (0) makes, and a demosaiced
        /// one's 0.45, which 0.5 makes (E16b, third amendment).</param>
        /// <param name="PlatesRoot">Stars mode: a <c>tianwen dataset starless-plates</c> output, whose <c>plates/</c> holds each
        /// session's starless plate and its catalogue.</param>
        /// <param name="Placement">Stars mode: random positions away from the plate's subtracted sites, on them (H3), or, on a synthetic
        /// background, anywhere (#1241, <see cref="InjectionPlacement.Anywhere"/>).</param>
        /// <param name="Profile">Stars mode: the injected stars' radial family (H2).</param>
        /// <param name="SaturatedFraction">Stars mode: the chance that a draw gains one saturated star beyond the cell's own
        /// count, the bright tail sampled on purpose.</param>
        /// <param name="PsfStorePath">Stars mode: the PSF store each session's per-channel FWHM and beta come from; null for
        /// the bake's own <c>stats/psf-sessions.jsonl</c>.</param>
        /// <param name="MeasureInjection">Stars mode: read every draw's injected stars back and write a row per session to
        /// <c>injection-measures.jsonl</c>, R1's predictions' checks.</param>
        /// <param name="MonoWarpResampleSigma">Warped shape only: the smoothing for a session whose master is MONO (one
        /// channel), in place of <see cref="WarpResampleSigma"/>; null keeps one value. A mono master is neither a demosaic,
        /// whose interpolation correlates its noise, nor a drizzle: its noise is the registration's warp on a near white
        /// field, and the demosaiced setting made it too blotchy (an ASI1600MM's injected pairs read 0.458 band1/band0
        /// against its half-master's 0.279, #1243). Measured 2026-10-04 over seven mono sessions' half pairs (0.290): 0 gives
        /// 0.313 (0.15 the same, 0.3 0.317, 0.5 0.435); bilinear is the floor, the bake's Lanczos-3 warp sharper still. The
        /// CLI defaults it to 0.</param>
        /// <param name="SyntheticBackground">Stars mode: inject into R2d's synthetic background (the plate's coarse scales,
        /// synthetic fine ones, the master's noise, keep knots; <see cref="TianWen.Lib.Imaging.StarRemoval.SyntheticBackground"/>)
        /// in place of the plate, whose faint stars the target would ask the net to keep.</param>
        /// <param name="BrightKnotsWide">With <paramref name="SyntheticBackground"/>: only a knot at least
        /// <see cref="TianWen.Lib.Imaging.StarRemoval.SyntheticBackground.BrightKnotMinWidths"/> PSF widths across peaks above
        /// <see cref="TianWen.Lib.Imaging.StarRemoval.SyntheticBackground.BrightKnotSigma"/> sigma (R2d's knots test).</param>
        /// <param name="NebulaKnots">With <paramref name="SyntheticBackground"/>: the knots drawn as a nebula's, where the plate's
        /// fine scales hold signal, at its colour and a few times its RMS
        /// (<see cref="TianWen.Lib.Imaging.StarRemoval.SyntheticBackground.NebulaKnots"/>).</param>
        /// <param name="Steering">With <paramref name="SyntheticBackground"/>: R2e's steered texture
        /// (<see cref="TianWen.Lib.Imaging.StarRemoval.SyntheticBackground.Steering"/>); null for arm B's isotropic one.</param>
        /// <param name="RepairedPlate">With <paramref name="SyntheticBackground"/> (#2288): the background is the plate itself, every
        /// scale kept, repaired only at the stars its builder subtracted (each as far as its light reaches) and at the point
        /// sources it still holds
        /// (<see cref="TianWen.Lib.Imaging.StarRemoval.PlateSpotRepair"/>), never inside a catalogued galaxy that covers no more than half the frame (a larger one, the Magellanic Clouds, is the field itself and protects nothing); nothing is redrawn,
        /// and a cell adds noise only for the light drawn onto it. Everything the synthetic background carries (galaxies,
        /// reflection nebulae, burnt and kept cores, a context) is drawn onto it as onto that; its texture options are refused.</param>
        /// <param name="RepairedMaxFill">With <paramref name="RepairedPlate"/>: a cell more of whose truth than this share was
        /// filled is never picked (a crowded field's cell is mostly fill, which a truth must not be); the session's cells are
        /// picked again from the rest, and a listed extra cell stays. Null picks as before.</param>
        /// <param name="GiantTopFromSession">With <paramref name="GiantStars"/>: each session's giants take their tops from its own
        /// largest real top (<see cref="TianWen.Lib.Imaging.StarRemoval.ClippedTopMagnitude.LargestTopPx"/>, read off the master)
        /// up to this factor, at least 1, times it (<see cref="TianWen.Lib.Imaging.StarRemoval.GiantStarDraw.WithinSession"/>),
        /// in place of the draw's one range for every session. Null draws as before.</param>
        /// <param name="PhotoTiles">Stars mode: beside each truth, the stacked master itself at the cell, stars and all, through
        /// the same stretch (<see cref="PhotoPathFor"/>), so a review sets the drawn stars against the photo's own. The trainer
        /// reads no photo; it is for the eye.</param>
        /// <param name="StarLobes">Stars mode: a real star is drawn whole, its second-pass rows carried beside it
        /// (<see cref="TianWen.Lib.Imaging.StarRemoval.InjectionPopulation.LobeReachFwhm"/>, R2k); off, every row is a star of
        /// its own.</param>
        /// <param name="StarSubs">Stars mode: every injected star rendered as the stack of virtual subs a saturated one is,
        /// so an unsaturated star carries the profile jitter a real master's does beyond its shot noise
        /// (<see cref="TianWen.Lib.Imaging.StarRemoval.StarInjection.Render"/>, R2m); off, an unsaturated star is its exact
        /// profile.</param>
        /// <param name="ChannelRelationSessions">Stars mode: the sessions whose field profiles (in the plates store) the
        /// channel relations are measured on; every draw of a cell then takes one of them
        /// (<see cref="TianWen.Lib.Imaging.StarRemoval.ChannelVariation"/>, R2s2), from a stream of its own, so the stars,
        /// their brightness and their colour are the draw's without it. Null draws every channel as its master measured it.</param>
        /// <param name="StarShapesPath">Stars mode: a <c>tianwen dataset star-shapes</c> file; each master's stars are drawn at
        /// the per-channel wing gains its real stars of the same brightness were measured to need
        /// (<see cref="TianWen.Lib.Imaging.StarRemoval.StarShape"/>, R2s2). Every exported session must have its row. Not
        /// with <paramref name="ChannelRelationSessions"/>: another master's relation would undo the calibration.</param>
        /// <param name="ChannelWingCut">Stars mode: the weakest wing a draw's one weakened channel is given, as a factor of
        /// its master's own (<see cref="TianWen.Lib.Imaging.StarRemoval.ChannelWingCut"/>, R2v), from a stream of its own, so
        /// the stars, their brightness and their colour are the draw's without it; half the draws keep every channel. Null
        /// cuts none. Not with <paramref name="ChannelRelationSessions"/>.</param>
        /// <param name="ClampWingRelations">With <paramref name="StarShapesPath"/> (#1241): every drawn star's channel wing
        /// relation (each channel's 3 to 8 px light over its core, against green's) is held to the envelope the real masters
        /// of the file span (<see cref="TianWen.Lib.Imaging.StarRemoval.ChannelWingEnvelope"/>), a channel outside it having
        /// its wing gain moved to the nearest edge (<see cref="TianWen.Lib.Imaging.StarRemoval.WingRelationClamp"/>); the
        /// stars moved are counted in each injection row's <c>WingClamped</c>. Draws no random number, so the stars keep
        /// their places, brightness and colour. Off, every export is what it was. Not with
        /// <paramref name="ChannelWingCut"/>, which departs from the envelope on purpose, nor with
        /// <paramref name="ChromaticWidthRatio"/>, whose widths the clamp's per-channel light never sees.</param>
        /// <param name="SaturatedAtOwnShare">Stars mode: each site is drawn saturated at the master's own share of saturated sites
        /// (<see cref="TianWen.Lib.Imaging.StarRemoval.InjectionPopulation.SaturatedShare"/>), beside <paramref name="SaturatedFraction"/>'s
        /// extra star; one more random number per site, so the draw differs from one without it.</param>
        /// <param name="SaturatedMeasured">Stars mode: every saturated star is drawn as its master shows it
        /// (<see cref="TianWen.Lib.Imaging.StarRemoval.InjectionPopulation.MeasureSaturated"/>): at the amplitude matching its own light
        /// 3 to 5 px out, with its own radial residual to 30 px as its halo, in place of the catalogued wing-fit amplitude the clip
        /// inflates, on the round profile it was measured against (no option that shapes the cell's stars moves a measured one, since
        /// its halo is the residual against that profile alone) and clipped only in the channels its own light says it clipped.
        /// Each such star's <c>OuterHalo</c> rows record only that it was a measured saturated star (their numbers are zero); its
        /// halo table is not written. Draws no random number.</param>
        /// <param name="BrightMeasured">Stars mode (#2192): every eligible unsaturated bright pool star is drawn as its master shows it
        /// (<see cref="TianWen.Lib.Imaging.StarRemoval.InjectionPopulation.MeasureBright"/>): measured against the field profile on its
        /// own core, drawn round with its own halo table, in place of the catalogued amplitude. Recorded per star as <c>Measured</c> in
        /// <c>injections.jsonl</c>. A session where fewer than <c>MinBrightMeasured</c> stars measure draws as without it, which its log
        /// line says. Off by default, so an export without it is unchanged. Draws no random number.</param>
        /// <param name="SaturatedByLevel">Stars mode (#1241): a star the plate builder flagged saturated counts as one only where its core
        /// comes near the master's own burnt-out level (<see cref="TianWen.Lib.Imaging.StarRemoval.BurntOutLevel"/>); the others, ordinary
        /// bright stars flagged by their shape, are drawn as unsaturated ones at the amplitude their core shows. It is decided once, before
        /// the pools, the own share, the halo over the plate, the spikes and the giants' relation are read. With <paramref name="SaturatedMeasured"/>
        /// a measured star's halo also never takes a ring of it down to the sky, only falls outward and fades out at its end
        /// (coloured dots in the disc, and hard-edged rings round it, without). Off by default, so an export
        /// without it is unchanged. Draws no random number itself, but the pools it changes draw other stars.</param>
        /// <param name="StarBetaFromPhotos">With <paramref name="StarBetaDraw"/> (#1241): a held cell's red, green and blue betas are
        /// one real photo's together (<see cref="TianWen.Lib.Imaging.StarRemoval.StarBetaDraw.Photos"/>), from the colour masters of the
        /// plates store the bake does not hold out (<c>test-sessions.txt</c>). Not with a channel spread. Off by default.</param>
        /// <param name="ColoursFromBright">Stars mode (#1241): a catalogued star too faint for its colour to be measured, or found only beside a brighter one, takes the channel
        /// balance of a well measured star of the same master (<see cref="TianWen.Lib.Imaging.StarRemoval.StarColours"/>), at its own light,
        /// in place of three fits' noise drawn as a colour. Not with <paramref name="StarLobes"/>, whose lobes are such rows. Off by default.</param>
        /// <param name="GrainFromSensor">Stars mode (#1241): a demosaiced colour master's noise is drawn the way its stack made it
        /// (<see cref="SensorNoise"/>): white on the sensor's mosaic at the session's own noise per colour, demosaiced, shifted and
        /// averaged, in place of one smoothing for all three colours (<paramref name="WarpResampleSigma"/>). A Bayer drizzle and a
        /// mono master, which no demosaic touched, keep theirs, and so does a master the bake's ledger does not put before recipe
        /// <see cref="DatasetSessionLedger.VngFloorOnFrameScaleRecipe"/>: its demosaic is another one and nothing says which. Needs the warped shape; not with
        /// <paramref name="ChannelNoiseCorrelation"/> or <paramref name="ChannelNoiseStructure"/>. Off by default.</param>
        /// <param name="NoiseAsRecorded">Stars mode (#1786): draw at each master's recorded noise level as it is, as every export
        /// before 2026-11-19 did. Without it (the default) the level is the recorded one held to what the session's starless plate
        /// reads (<see cref="StretchedNoise.BoundedByPlate"/>), per channel: the record is read off the master with its stars in,
        /// and in a crowded field that overstates the noise between the stars (1.11 to 1.17 times on the Lobster master). The
        /// bounded level is the one the noise is drawn at and everything read in noise units against it: the injection floor, a
        /// star's significance and the conditioning plane. A synthetic background's knots and kept cores and the faint stars' cap
        /// keep the recorded level, which their ranges were set against. The session's log line and each row's
        /// <c>PlateNoiseRatio</c> carry the ratio. A plate with no block to read its noise from keeps the recorded level, and the log
        /// warns. With a <paramref name="NoiseScale"/> the level is not bounded: that export carries the plate's own cell,
        /// whose noise is what it is, and the noise added to it stays sized against the record so that it compares with the
        /// #1947 noise-check arms; on a crowded master such a cell therefore still carries the overstated level
        /// (docs/known-limitations.md). Draws no random number.</param>
        /// <param name="HaloOverPlate">Stars mode, with <paramref name="SaturatedMeasured"/> and without <paramref name="OuterHaloPath"/>:
        /// the halo the starless plate keeps round a saturated star is drawn too
        /// (<c>InjectionPopulation.HaloOverPlate</c>): a measured star's table gains the session's
        /// median of it per amplitude, to 45 px, and every other star draws the session's whole halo, coming in from 8 to 14 px. A session with fewer
        /// than eight measured stars whose 60 px stamp lies in the frame and holds no absent pixel draws as without it, which the
        /// session's log line says. Draws no random number.</param>
        /// <param name="BlackPointSigma">Stars mode (#2309): set each channel's black point this many sky-noise sigma under its
        /// median (<c>Image.MtfStretchParametersFromSkyNoise</c>) and not at its minimum, which is one pixel and lay 8 to 228
        /// sky sigma under the sky across the store's masters. Null (the default) is the minimum, as every export before
        /// 2026-11-21 wrote. The runner stretches a frame the same way for a model whose contract states the depth
        /// (<c>ModelContract.StretchBlackPointSigma</c>), so the depth an export is written at has to reach that contract.
        /// A session whose master has no sky noise to read fails, as one that does not read as linear does. Draws no random
        /// number.</param>
        /// <param name="StretchWellCovered">Every mode (the owner's rule of 2026-12-07, <c>WellCoveredStretch</c>): read the
        /// unit range's peak and the stretch's statistics (the black point, the median and, under <see cref="BlackPointSigma"/>,
        /// the sky noise its depth is counted in; in stars mode the plate's and the master's alike) over each master's
        /// well-covered area alone (its coverage sidecar's crop, else the autocrop estimate) and take only cells whose tile lies
        /// inside it. Off (the default) is every export
        /// before it, to the bit. It composes with <see cref="BlackPointSigma"/>: that one sets where the black point lies, this
        /// one which pixels every statistic is read on. A model trained on it states it in its contract
        /// (<c>ModelContract.StretchWellCovered</c>). Draws no random number.</param>
        /// <param name="BlackPointQuantile">Stars mode (R11, #2309): set each channel's black point at this quantile of its
        /// pixels (<c>Image.MtfStretchParametersFromQuantile</c>, 1e-5 in R11): the minimum's rule with the frame's few darkest
        /// pixels left out, so one pit in a star no longer decides a channel's stretch, and a frame with no such pixel is
        /// stretched almost as before. With <see cref="BlackPointSigma"/> it bounds the depth (#2870): each channel's black point
        /// is the depth's unless this quantile less three sky sigma lies lower (<c>ChunkedNafnetRunner.InputStretchParameters</c>). A model trained on it states it in its contract
        /// (<c>ModelContract.StretchBlackPointQuantile</c>). Draws no random number.</param>
        /// <param name="OuterHaloPath">Stars mode (#1870): a <c>halo-profiles.json</c> (training/star-removal/domain/halo_profile.py); every
        /// injected star is drawn with a second, wide, faint Moffat under its profile
        /// (<see cref="TianWen.Lib.Imaging.StarRemoval.OuterHalo"/>), fitted in C# per rig (the master's camera) to that file's LINEAR
        /// clipped-star profiles (<see cref="TianWen.Lib.Imaging.StarRemoval.OuterHaloFit"/>) and scaled with the star's amplitude. A rig
        /// the file lacks draws none, said once. Recorded per star in injections.jsonl (<c>OuterHalo</c>), absent when off. Draws no random
        /// number. Null, every export is what it was.</param>
        /// <param name="ChromaticWidthRatio">Stars mode: every injected star's channels other than red drawn at this many times red's
        /// width (<see cref="TianWen.Lib.Imaging.StarRemoval.ChromaticWidth"/>), the SMC's causal check. Draws no random number, so
        /// the stars keep their places, brightness and colour and only those widths move; each star's widths are in its
        /// injections.jsonl row (<c>FwhmPx</c>). Null draws every channel at its master's own width. Not with
        /// <paramref name="ChannelRelationSessions"/>, <paramref name="ChannelWingCut"/> or <paramref name="ClampWingRelations"/>.</param>
        /// <param name="StarBeta">Stars mode: every injected star's channels drawn at this Moffat beta, their FWHM kept
        /// (<see cref="TianWen.Lib.Imaging.StarRemoval.StarBeta"/>, #1947), the SMC's wing check. Draws no random number, so the stars
        /// keep their places, brightness and colour and only their wings move; each star's beta is in its injections.jsonl row
        /// (<c>Beta</c>). Null draws every channel at its master's own beta. Not with <paramref name="ChannelRelationSessions"/> or
        /// <paramref name="ChannelWingCut"/>.</param>
        /// <param name="StarBetaDraw">Stars mode: a share of the cells drawn with every star at one beta uniform in a range, on any
        /// plate (<see cref="TianWen.Lib.Imaging.StarRemoval.StarBetaDraw"/>, #1947, R3i), from each draw's own stream, so the stars
        /// keep their places, brightness and colour. Null, every export is what it was. Not with <paramref name="StarBeta"/>,
        /// <paramref name="ChannelRelationSessions"/> or <paramref name="ChannelWingCut"/>.</param>
        /// <param name="NoiseScale">Stars mode: the plate's cell carried at this many times the master's noise, as if stacked from
        /// 1/scale^2 of its frames, in (1, 16] (#1947, the SMC's noise check): the master's own noise at each pixel's level, sqrt(scale^2 - 1)
        /// times over, from the cell's own stream, so the clean tile and every draw of the cell carry the same added noise and the
        /// stars' own noise and the conditioning planes are at the shallower depth. The stars are placed, brightened, coloured and
        /// rendered as without it, and the stretch is the one without it. Recorded per row (<c>NoiseScale</c>). Null, every export is
        /// what it was. Not with <paramref name="SyntheticBackground"/>, which has no plate to carry it.</param>
        /// <param name="KeptCores">With <paramref name="SyntheticBackground"/>: a share of the cells holds a bright galaxy-like
        /// core in its background, in the input and the target alike, so a remover learns to keep it
        /// (<see cref="TianWen.Lib.Imaging.StarRemoval.KeptCores"/>, #1658), from a stream of its own, so every other draw is
        /// the one it was without it.</param>
        /// <param name="ChannelNoiseCorrelation">Stars mode: the noise drawn (the stars' own, and the synthetic background's)
        /// carries the correlation between channels its master's noise was measured to have on the plate
        /// (<see cref="TianWen.Lib.Imaging.StarRemoval.ChannelNoiseCorrelation"/>, Synthetics S4), each channel's field mixed
        /// with the others' and its spatial correlation kept; the mix draws no random number, so every other draw is what it
        /// was. Off, each channel's noise is drawn on its own.</param>
        /// <param name="ChannelNoiseStructure">Stars mode (Synthetics S4b, #1781): as <paramref name="ChannelNoiseCorrelation"/>, but the
        /// shared part is drawn with the master's spatial cross-structure, each pair's correlation at every offset up to two
        /// pixels measured on its starless plate and fitted by kernels over one shared field
        /// (<see cref="TianWen.Lib.Imaging.StarRemoval.ChannelNoiseStructure"/>), each channel keeping unit variance and its
        /// own POOLED (horizontal plus vertical) lag-1, not per axis, and not beyond the beta range. The shared field has a random stream of its own, so every other draw is what it was. Not with
        /// <paramref name="ChannelNoiseCorrelation"/>.</param>
        /// <param name="FaintStarFloor">Stars mode on the synthetic background: each master's luminosity function is fitted
        /// to its own catalogue and every draw adds the stars the catalogue lacks under its detection limit, down to this
        /// significance (<see cref="TianWen.Lib.Imaging.StarRemoval.LuminosityFunction"/>, S2), each a point source of its
        /// own, from a stream of its own, so the draw's other stars are the ones it makes without them. Null adds none.</param>
        /// <param name="FaintStarCap">With <paramref name="FaintStarFloor"/>, the most light the stars under the detection
        /// limit may add up to in one tile, the catalogue's own included, in the sky's noise sigma at the master's depth: the
        /// faint draw stops in its drawn order where it is reached
        /// (<see cref="TianWen.Lib.Imaging.StarRemoval.LuminosityFunction.KeptUnderCap"/>).</param>
        /// <param name="StretchFromMaster">Stars mode: stretch both halves of every pair with the MASTER's own parameters,
        /// the ones inference stretches that master with, rather than the plate's (H6), whose minimum sits in the plate's
        /// deepest subtraction holes and so stretches the sky up to 3.8 times more gently (#1776). The default since R2w's
        /// read (2026-10-24); false stretches with the plate's, as every export before synth11 did. Either way the
        /// session's log line gives the slope ratio between the two.</param>
        /// <param name="RealPairs">Stars mode: real pairs (docs/plans/star-remover-training.md, "Real pairs"). The one draw of a
        /// cell is the MASTER's own cell, its real stars in, and the clean tile the plate's, both stretched with one set of
        /// parameters; no star, background or noise is drawn. Beside the draw goes its loss mask
        /// (<see cref="StarRemovalMasks.KeepPathFor"/>, by <see cref="TianWen.Lib.Imaging.StarRemoval.RealPairMask"/>), since
        /// the plate is a truth only where its builder subtracted a star: a trainer reads the export as a second cache with
        /// its masks (<c>--extra-cache</c>, <c>--extra-loss-mask</c>). A cell with no counted pixel inside the rim is not
        /// exported. <see cref="Draws"/> is 1 and every option that shapes a drawn star, a background or the noise is refused
        /// (<see cref="RealPairsRefusal"/>).</param>
        /// <param name="BigStarPlates">Real pairs (#2738): a classical plate store (laid out as <see cref="PlatesRoot"/> is). With it
        /// each big clipped top of a master gets a right target where a plate takes its core: the export's own plate (the
        /// teacher) where it does, the classical plate's pixels where only it does, out to where the chosen plate starts keeping
        /// halo (<see cref="TianWen.Lib.Imaging.StarRemoval.BigStarTarget"/>). Per cell holding such a disc a
        /// <see cref="StarRemovalMasks.BigStarPathFor"/> plane is written, and per top a row in
        /// <see cref="BigStarTargetsFileName"/>. Null (the default) reads and writes nothing of the kind: every output byte is
        /// as without the option.</param>
        /// <param name="BigStarCoreShare">With <see cref="BigStarPlates"/>: <see cref="TianWen.Lib.Imaging.StarRemoval.BigStarRule.CoreShare"/>; null is its default.</param>
        /// <param name="BigStarHaloShare">With <see cref="BigStarPlates"/>: <see cref="TianWen.Lib.Imaging.StarRemoval.BigStarRule.HaloShare"/>; null is its default.</param>
        /// <param name="KeepNucleiPath">Stars mode with a synthetic background or real pairs (#1658): a
        /// <see cref="GalaxyNucleusList"/> (<c>tianwen dataset galaxy-nuclei</c>). About each listed nucleus of a session the
        /// light its truth lacks against the master is put back (<see cref="GalaxyNuclei"/>), so the nucleus stands in the
        /// target as in the input: into every synthetic cell's noise-free level before its noise and stars (measured against
        /// the background's coarse part, which the cell holds under its texture), or into a real pair's plate (measured against
        /// that plate), whose loss mask then adds the nucleus's disc (less the zones of other kept or saturated sources and the absent pixels). A session the list does not name is exported as without
        /// it, byte for byte. Draws no random number. Null, every export is what it was.</param>
        /// <param name="GiantStars">Stars mode (#2292): a share of the draws gains one giant saturated star, its flat top 6 to 24 px
        /// in radius by default, with a shoulder and a far wing rendered unbroken to the tile's farthest pixel, in the colour of one of the master's
        /// saturated stars and clipped at the master's own saturation (<see cref="TianWen.Lib.Imaging.StarRemoval.GiantStarDraw"/>):
        /// no training cache held a star as large as the Pleiads the remover leaves whole. Drawn on the cell's background, so
        /// the clean tile is that background whole; from a stream of its own, so every other star, the background and the noise
        /// are what they are without it. Its row in injections.jsonl says <c>Giant</c>. Null, every export is what it was.</param>
        /// <param name="BurntCores">With <paramref name="SyntheticBackground"/> (#2642): this share of the cells, in (0, 1], has its
        /// own smoothed nebula raised past a channel's clip about its brightest pixel and the whole cell clipped per channel as
        /// a stack clips it, the
        /// target keeping the clipped core and every draw's stars clipped with it
        /// (<see cref="TianWen.Lib.Imaging.StarRemoval.BurntCores"/>), from a stream of its own, so every other cell and draw is
        /// the one it was without it. Each core is in its draws' injections.jsonl rows (<c>Burnt</c>). Null, every export is
        /// what it was.</param>
        /// <param name="ReflectionNebulae">With <paramref name="SyntheticBackground"/> and <paramref name="GiantStars"/> (M45,
        /// 2026-12-09): this share of the cells, in (0, 1], has a nebula lit by a star added round a centre to its noise-free
        /// level, so the target keeps it, and every draw of the cell a giant at that centre
        /// (<see cref="TianWen.Lib.Imaging.StarRemoval.ReflectionNebulae"/>), from a stream of its own, so every other cell and
        /// draw is the one it was without it. Each nebula is in its draws' injections.jsonl rows (<c>Reflection</c>). Null, every
        /// export is what it was.</param>
        /// <param name="CellsAtOnce">Stars mode: how many of a session's cells are made at once. Every cell draws from seeds of its
        /// own and writes files of its own, and the rows are gathered in the cells' order, so the export is the same, byte for
        /// byte, at any value (#2688); only the time changes. 1, one at a time; with <paramref name="MeasureInjection"/>
        /// always one at a time.</param>
        /// <param name="SyntheticGalaxies">With <paramref name="SyntheticBackground"/> (R14): this share of the cells, in (0, 1],
        /// holds a galaxy with structure (a nucleus, a bulge, a disc with spiral arms and dust lanes, an optional bar and knots
        /// along the arms) added to its noise-free level, so the target keeps it whole
        /// (<see cref="TianWen.Lib.Imaging.StarRemoval.SyntheticGalaxies"/>), from a stream of its own, so every other cell and
        /// draw is the one it was without it. A cell that holds a kept core or a listed nucleus draws none, and a cell that holds
        /// a galaxy draws no burnt core and no reflection nebula. Each galaxy is in its draws' injections.jsonl rows
        /// (<c>Galaxy</c>). Null, every export is what it was.</param>
        /// <param name="GalaxyPeakMax">With <paramref name="SyntheticGalaxies"/> (#2207): the brightest galaxy centre, in noise
        /// sigma, over <see cref="TianWen.Lib.Imaging.StarRemoval.SyntheticGalaxies.MinPeakSigma"/>
        /// (<see cref="TianWen.Lib.Imaging.StarRemoval.SyntheticGalaxies.PeakSigmaTop"/>), so a core as bright as M31's nucleus
        /// is drawn inside a galaxy's body rather than alone as a kept core. Null, every galaxy is drawn as before, up to
        /// <see cref="TianWen.Lib.Imaging.StarRemoval.SyntheticGalaxies.MaxPeakSigma"/>.</param>
        /// <param name="StarSpikes">R14: each session's diffraction spikes, at the angle its own bright stars show
        /// (<see cref="TianWen.Lib.Imaging.StarRemoval.StarSpikeDraw.Measure"/>), drawn on its saturated stars and giants and
        /// taken in the truth, from streams of their own; a session whose stars show none draws none. Each star's spikes are in
        /// its injections.jsonl row (<c>Spikes</c>). False, every export is what it was.</param>
        /// <param name="ReflectionOffset">R14, with <paramref name="ReflectionNebulae"/>: the nebula lit from a place this many of its
        /// scales from its star, (min, max) uniform (<see cref="TianWen.Lib.Imaging.StarRemoval.ReflectionNebulae.OffsetScales"/>);
        /// recorded per nebula (<c>LightX</c>, <c>LightY</c>). Null, lit from the star, as R12 drew it.</param>
        /// <param name="ReflectionWideColour">R14, with <paramref name="ReflectionNebulae"/>: the nebula's colour drawn from blue
        /// through neutral to brown (<see cref="TianWen.Lib.Imaging.StarRemoval.ReflectionNebulae.WideColour"/>) instead of the
        /// Pleiades' blue alone.</param>
        /// <param name="ReflectionThroughPsf">With <paramref name="ReflectionNebulae"/>: the nebula blurred by the width of the
        /// session's own stars, as the photo is (<see cref="TianWen.Lib.Imaging.StarRemoval.ReflectionNebulae.PsfFwhmPx"/>). False,
        /// its detail goes down to single pixels, as every export before drew it.</param>
        /// <param name="StarWidthSpread">Stars mode (#2824): each plain and faint drawn star at a width of its own, its light kept
        /// (<see cref="TianWen.Lib.Imaging.StarRemoval.StarWidthSpread"/>), from a stream of its own, so the stars keep their places,
        /// brightness and colours; each star's widths are in injections.jsonl (FwhmPx). Null, every star at its field's width, as
        /// every export before.</param>
        /// <param name="MaxFieldSwelling">Stars mode (#2824): each night's field profile drawn alone is read against its own faint
        /// stars on the master, one fitter for both (<see cref="TianWen.Lib.Imaging.StarRemoval.FaintStarWidth"/>), logged, and a
        /// night whose ratio is over this refused, named: its profile was fitted on swollen bright stars and every drawn star
        /// would be as wide. Null, nothing is measured, as every export before.</param>
        /// <param name="StarSpikeAngleDeg">R14, with <paramref name="StarSpikes"/>: every session's spikes at this angle, degrees from
        /// +x, in place of the one its stars show; for a rig whose spider is known, or whose stars are too few or too small to
        /// read. Null, measured per session.</param>
        /// <param name="SpikesByOptics">#2739, <c>--mode stars</c>: each session's spikes follow its optics
        /// (<see cref="TianWen.Lib.Imaging.StarRemoval.SpikesByOptics"/>). The kind is its master's TELESCOP through
        /// <see cref="TianWen.Lib.Imaging.Dataset.OpticalSystems.Classify"/> (a Newtonian a reflector with four-vane spikes, a camera
        /// lens iris rays, a refractor or an unclassified telescope none) or <paramref name="SpikeOpticsOverrides"/>; every draw of
        /// a session has the one angle (its bright stars' reading where they show spikes, else the override's, else one drawn once
        /// a session), and a share of its saturated stars with a top of <see cref="TianWen.Lib.Imaging.StarRemoval.StarSpikeDraw.MinTopPx"/>
        /// or more and of its giants carries them (<paramref name="SpikeShare"/>, drawn once a session). Not with
        /// <paramref name="StarSpikes"/> or <paramref name="StarSpikeAngleDeg"/>. False, every export is what it was.</param>
        /// <param name="SpikeOpticsOverrides">With <paramref name="SpikesByOptics"/>: <c>--optics session=kind[@deg]</c>, the first
        /// whose filter is a substring of the session id wins.</param>
        /// <param name="SpikeShare">With <paramref name="SpikesByOptics"/>: each session's share of stars that carry spikes, drawn once
        /// uniform in (min, max). Null, <see cref="TianWen.Lib.Imaging.StarRemoval.SpikesByOptics.DefaultShare"/> (10 to 20 %).</param>
        /// <param name="SpikesAsMeasured">With <paramref name="SpikesByOptics"/> (#1241): every saturated star and giant with a top of
        /// <see cref="TianWen.Lib.Imaging.StarRemoval.StarSpikeDraw.MinTopPx"/> or more carries its optics' rays, as every such star of the
        /// archive does, shaped as measured (<see cref="TianWen.Lib.Imaging.StarRemoval.SpikesByOptics.AsMeasured"/>: a lens's rays are fans), and
        /// a lens draws its blades' rays (the override's count, else its focal length's) without asking its stars, and a master that names
        /// no telescope is a lens only up to 135 mm (<see cref="TianWen.Lib.Imaging.StarRemoval.SpikesByOptics.Measured"/>). Not with
        /// <paramref name="SpikeShare"/>. False, every export is what it was.</param>
        /// <param name="GiantsListedBySize">#2739, <c>--mode stars</c> with <paramref name="Catalogue"/> and <paramref name="GiantStars"/>: a
        /// drawn giant is listed in its draw's catalogue at the V a real star of its clipped top size has on its session
        /// (<see cref="TianWen.Lib.Imaging.StarRemoval.ClippedTopMagnitude"/>, a per-session fit of top size against V on the master's
        /// own catalogued saturated stars), not at the V of its unclipped light, which is far brighter than any real star with that
        /// top. Rows then carry <c>TopPx</c> and <c>ListedV</c> for saturated stars and giants. False, every export is what it was.</param>
        /// <param name="BurntCoreStar">#2739, with <paramref name="BurntCores"/>, <paramref name="GiantStars"/>,
        /// <paramref name="SpikesByOptics"/>, <paramref name="Catalogue"/> and <paramref name="GiantsListedBySize"/>: every draw of a
        /// cell with a burnt core also holds one big clipped star drawn from the giants' shape ranges and streams of its own, placed
        /// off the core (and every other thing the truth keeps) on ground under half its clip, spiked by the session's optics always
        /// (unspiked where they give none), and always listed at the V a real star of its top has. Its row says <c>BesideBurnt</c>.
        /// Cells without a core, every other star and every other catalogue entry are as without it. False, every export is what it was.</param>
        /// <param name="ContextPx">With <paramref name="SyntheticBackground"/> and <paramref name="ContextDown"/> (R15, #2702): every
        /// cell is drawn over the window of this many pixels round its tile (and <paramref name="ContextMarginPx"/> more on every
        /// side) at full resolution, and the tile cut from the window's middle, so tile and context share one draw. What a cell draws
        /// once (a kept core, a galaxy, a burnt core, a reflection nebula and the place its light falls from, a giant on any ground
        /// with its chromatic aureole, pedestal and spikes, the extra saturated star) and the tile's own stars with their spikes
        /// are placed in the tile by the rule and the numbers of the export without the option
        /// (<see cref="TianWen.Lib.Imaging.StarRemoval.TileInDraw"/>), their light laid into the window; the background, its texture
        /// and knots, the noise and the stars round the tile (from streams of their own) fill the window by density. Beside each draw
        /// go its context (<see cref="ContextTileExtension"/>) and context plane (<see cref="ContextSigmaTileExtension"/>) by
        /// <see cref="TianWen.Lib.Imaging.StarRemoval.ContextWindow"/>'s rule, and its tile manifest row says the window and the
        /// downsampling; the clean tile gets none. The injection rows are the tile's own, in its coordinates, with the window's knots
        /// near the tile. Null, every export is what it was.</param>
        /// <param name="ContextDown">With <paramref name="ContextPx"/>: how many times down the window is taken by block mean.</param>
        /// <param name="ContextMarginPx">With <paramref name="ContextPx"/>: how much wider than the window a cell is drawn on every
        /// side (<see cref="DefaultContextMarginPx"/>).</param>
        /// <param name="Catalogue">R16 (#2713), Stars mode: beside each draw tile its catalogue planes
        /// (<see cref="CatalogueTileExtension"/>, <see cref="TianWen.Lib.Imaging.StarRemoval.CataloguePlanes"/>), a real pair's from
        /// its master's plate solution and a synthetic draw's as a catalogue would list what it holds
        /// (<see cref="TianWen.Lib.Imaging.StarRemoval.CatalogueEntries"/>); its tile manifest row says the planes' version and
        /// whether they come from a solution. The clean tile gets none. False, every export is what it was, byte for byte.</param>
        /// <param name="MeasureZeroPoint">With <paramref name="Catalogue"/> in Stars mode: read-only (#2740). For each selected
        /// session, read what the export reads (the master, the plate's absent ring, the field FWHM, the unit divisor, the scene)
        /// and say its zero point and the tally of what each of its tests removed in one line through
        /// <see cref="Say"/>; no tile and no manifest is written.</param>
        /// <param name="CatalogueDb">With <paramref name="Catalogue"/>: the embedded catalogue the scenes are read from.</param>
        /// <param name="CatalogueAugment">With <paramref name="Catalogue"/>: a real pair's entries are dropped and jittered as a
        /// synthetic draw's are (<see cref="TianWen.Lib.Imaging.StarRemoval.CatalogueEntries.ForRealPair"/>). False draws a real
        /// pair's planes exactly as the runner draws them for the same window, which the pinning test reads.</param>
        public sealed record Options(
            string BakeRoot,
            string OutDir,
            DegradationMode Mode = DegradationMode.Noise,
            NoiseShape Shape = NoiseShape.White,
            int Draws = 8,
            int CellsPerSession = 300,
            int MaxSessions = 0,
            int Seed = 1,
            double WarpResampleSigma = 0.0,
            double MinDepthScale = 0.1,
            double MasterDepthFraction = 0.5,
            double MaxDepthScale = 1.5,
            double MinExtraFwhmPx = 0.5,
            double MaxExtraFwhmPx = 4.0,
            double MaxBlurRatio = 2.0,
            bool PerChannelKernels = false,
            bool Force = false,
            double MinBlurRatio = 1.05,
            bool EstimateKernels = false,
            int EstimateWindowPx = 1024,
            ImmutableArray<string> SessionFilters = default,
            double WarpResampleSigmaMax = 0.0,
            double WhiteFraction = 0.0,
            NoiseAnchorKind NoiseAnchor = NoiseAnchorKind.SubMad,
            string? ExtraCellsPath = null,
            bool ListedCellsOnly = false,
            double? DrizzleWarpResampleSigma = null,
            string? PlatesRoot = null,
            InjectionPlacement Placement = InjectionPlacement.Random,
            StarProfileFamily Profile = StarProfileFamily.Field,
            double SaturatedFraction = DefaultSaturatedFraction,
            string? PsfStorePath = null,
            bool MeasureInjection = false,
            double? MonoWarpResampleSigma = null,
            bool SyntheticBackground = false,
            bool BrightKnotsWide = false,
            bool NebulaKnots = false,
            TianWen.Lib.Imaging.StarRemoval.SyntheticBackground.Steering? Steering = null,
            bool RepairedPlate = false,
            double? RepairedMaxFill = null,
            double? GiantTopFromSession = null,
            bool PhotoTiles = false,
            bool StarLobes = false,
            bool StarSubs = false,
            IReadOnlyList<string>? ChannelRelationSessions = null,
            string? StarShapesPath = null,
            double? ChannelWingCut = null,
            bool KeptCores = false,
            bool ChannelNoiseCorrelation = false,
            double? FaintStarFloor = null,
            double FaintStarCap = TianWen.Lib.Imaging.StarRemoval.LuminosityFunction.DefaultCapSigma,
            bool StretchFromMaster = true,
            bool ChannelNoiseStructure = false,
            bool ClampWingRelations = false,
            string? OuterHaloPath = null,
            double? ChromaticWidthRatio = null,
            bool SaturatedAtOwnShare = false,
            bool SaturatedMeasured = false,
            double? NoiseScale = null,
            double? StarBeta = null,
            TianWen.Lib.Imaging.StarRemoval.StarBetaDraw? StarBetaDraw = null,
            bool HaloOverPlate = false,
            Action<string>? Say = null,
            bool BrightMeasured = false,
            bool NoiseAsRecorded = false,
            double? BlackPointSigma = null,
            bool RealPairs = false,
            string? KeepNucleiPath = null,
            TianWen.Lib.Imaging.StarRemoval.GiantStarDraw? GiantStars = null,
            double? BurntCores = null,
            bool StretchWellCovered = false,
            double? BlackPointQuantile = null,
            double? ReflectionNebulae = null,
            int CellsAtOnce = 1,
            double? SyntheticGalaxies = null,
            bool StarSpikes = false,
            (double Min, double Max)? ReflectionOffset = null,
            bool ReflectionWideColour = false,
            double? StarSpikeAngleDeg = null,
            int? ContextPx = null,
            int? ContextDown = null,
            int ContextMarginPx = DefaultContextMarginPx,
            bool Catalogue = false,
            TianWen.Lib.Astrometry.Catalogs.ICelestialObjectDB? CatalogueDb = null,
            bool CatalogueAugment = true,
            bool SpikesByOptics = false,
            ImmutableArray<TianWen.Lib.Imaging.StarRemoval.SpikeOpticsOverride> SpikeOpticsOverrides = default,
            (double Min, double Max)? SpikeShare = null,
            bool SpikesAsMeasured = false,
            bool GiantsListedBySize = false,
            bool BurntCoreStar = false,
            string? BigStarPlates = null,
            double? BigStarCoreShare = null,
            double? BigStarHaloShare = null,
            bool MeasureZeroPoint = false,
            bool SaturatedByLevel = false,
            bool StarBetaFromPhotos = false,
            bool ColoursFromBright = false,
            bool ReflectionThroughPsf = false,
            double? MaxFieldSwelling = null,
            TianWen.Lib.Imaging.StarRemoval.StarWidthSpread? StarWidthSpread = null,
            double? GalaxyPeakMax = null,
            bool GrainFromSensor = false);

        /// <summary>
        /// The options one session's draws are made with: the warped shape's smoothing chosen by what made the master's noise.
        /// A Bayer drizzle (its <c>STRATEGY</c> card) takes <see cref="Options.DrizzleWarpResampleSigma"/>, a mono master
        /// <see cref="Options.MonoWarpResampleSigma"/>, and a demosaiced colour master keeps
        /// <see cref="Options.WarpResampleSigma"/>; an unset one falls back to it. ONE rule for every mode.
        /// <para><see cref="Options.GrainFromSensor"/> stays on only for a colour master demosaiced under a
        /// <paramref name="bakeRecipe"/> whose demosaic <see cref="SensorNoise"/> draws; null is a session whose night the bake's ledger does not hold.</para>
        /// </summary>
        internal static Options SessionOptions(Options options, string strategy, int channelCount, int? bakeRecipe = null)
        {
            if (options.GrainFromSensor && (strategy == DrizzleStrategy || channelCount != 3
                || bakeRecipe is not < DatasetSessionLedger.VngFloorOnFrameScaleRecipe))
            {
                // No demosaic made this master's noise, or not the one the drawn grain copies.
                options = options with { GrainFromSensor = false };
            }
            if (options.DrizzleWarpResampleSigma is { } drizzle && strategy == DrizzleStrategy)
            {
                return options with { WarpResampleSigma = drizzle };
            }
            if (options.MonoWarpResampleSigma is { } mono && channelCount == 1)
            {
                return options with { WarpResampleSigma = mono };
            }
            return options;
        }

        /// <summary>What one session's export produced. <paramref name="Estimator"/> is the estimator step's
        /// own cost, null unless <see cref="Options.EstimateKernels"/>.</summary>
        public sealed record SessionResult(string SessionId, int Cells, int CleanTiles, int DegradedTiles, double ParityMaxAbsDiff, long ElapsedMs, EstimatorCost? Estimator = null);

        /// <summary>
        /// Where the estimator step's time went over one session, so its cost per draw is a measurement and
        /// not an estimate: <paramref name="Detections"/> star detections (one per cell on the clean window
        /// plus one per draw on the observed window, see <see cref="Options.EstimateKernels"/>) over
        /// <paramref name="Draws"/> draws, with the observed window's build (cut, convolve, noise), the
        /// detections and the profile fits timed apart.
        /// </summary>
        public sealed record EstimatorCost(int Draws, int Detections, long WindowMs, long DetectMs, long FitMs)
        {
            /// <summary>The estimator's whole cost divided over its draws, the per-cell detection included.</summary>
            public double MsPerDraw => Draws == 0 ? 0.0 : (double)(WindowMs + DetectMs + FitMs) / Draws;
        }

        /// <summary>The per-session accumulator behind <see cref="EstimatorCost"/>. The cell and draw loops
        /// are sequential, so plain properties suffice.</summary>
        private sealed class EstimatorClock
        {
            public int Draws { get; set; }
            public int Detections { get; set; }
            public long WindowTicks { get; set; }
            public long DetectTicks { get; set; }
            public long FitTicks { get; set; }

            public EstimatorCost ToCost() => new EstimatorCost(Draws, Detections, ToMs(WindowTicks), ToMs(DetectTicks), ToMs(FitTicks));

            private static long ToMs(long ticks) => ticks * 1000 / Stopwatch.Frequency;
        }

        /// <summary>What a whole run produced.</summary>
        public sealed record RunResult(
            ImmutableArray<SessionResult> Sessions,
            int Skipped,
            int Failed,
            string TileManifestPath,
            string DegradationManifestPath,
            double WorstParity);

        /// <summary>
        /// The band1/band0 of one labelled population of noise, measured scene-free by differencing two
        /// frames of the SAME scene. Real sub pairs and real half-master pairs are measured with the
        /// identical code as the injected draws, because 0.60 and 0.32 came out of another
        /// implementation on another domain and a number is only a target if it is measured the same way.
        /// </summary>
        public sealed record ShapeMeasurement(string Label, int Pairs, double Band0, double Band1, double Band2, double Ratio);

        /// <summary>
        /// Exports one bake. Sessions are processed in canonical order; a session already in the
        /// degradation store is skipped unless <see cref="Options.Force"/>, and a session that throws is
        /// logged and skipped so one bad master cannot lose the run.
        /// </summary>
        public static async Task<RunResult> RunAsync(Options options, ILogger? logger = null, CancellationToken cancellationToken = default)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.Draws);
            if (BigStarRefusal(options) is { } bigStarRefusal)
            {
                throw new ArgumentException(bigStarRefusal, nameof(options));
            }
            if (RealPairsRefusal(options) is { } realPairsRefusal)
            {
                throw new ArgumentException(realPairsRefusal, nameof(options));
            }
            if (KeepNucleiRefusal(options) is { } nucleiRefusal)
            {
                throw new ArgumentException(nucleiRefusal, nameof(options));
            }
            if (ContextRefusal(options) is { } contextRefusal)
            {
                throw new ArgumentException(contextRefusal, nameof(options));
            }
            if (CatalogueRefusal(options) is { } catalogueRefusal)
            {
                throw new ArgumentException(catalogueRefusal, nameof(options));
            }
            SessionFilter.Require(options.SessionFilters);
            if (Path.GetFullPath(options.BakeRoot).Equals(Path.GetFullPath(options.OutDir), StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException("the degraded cache must not be written into the bake it reads: both use " + DatasetTileExporter.ManifestFileName, nameof(options));
            }

            var bakeManifest = Path.Combine(options.BakeRoot, DatasetTileExporter.ManifestFileName);
            if (!File.Exists(bakeManifest))
            {
                throw new FileNotFoundException("no P0 tile manifest in the bake; the degradation exporter takes its cells from it", bakeManifest);
            }

            // Only the bake's manifest is read here, so a refusal below writes nothing.
            var cellsBySession = await ReadCellsAsync(bakeManifest, cancellationToken);
            // R15: the window is checked against the cells' own tile size before the first session loads, not as each cell is drawn.
            // A manifest row carries its own TileSize, so the largest tile binds the rule that the window holds the tile.
            // The tiles of every session in the manifest count, not only the sessions this run selects; a bake exporter writes one
            // TileSize per bake, so the sessions differ only in a hand-made manifest.
            if (options.ContextPx is { } windowPx && options.ContextDown is { } windowDown && cellsBySession.Values.SelectMany(static cells => cells).Select(static c => c.TileSize).DefaultIfEmpty(0).Max() is var largestTile and > 0
                && ContextWindow.Refusal(largestTile, windowPx, windowDown) is { } tileRefusal)
            {
                throw new ContextWindowRefusedException($"the bake's largest tile is {largestTile} px: {tileRefusal}", nameof(options));
            }

            if (!options.MeasureZeroPoint)
            {
                Directory.CreateDirectory(options.OutDir);
            }
            var outTileManifest = Path.Combine(options.OutDir, DatasetTileExporter.ManifestFileName);
            var outDegManifest = Path.Combine(options.OutDir, DegradationManifestFileName);

            // Read whether or not --force re-exports the sessions: the rows already there say which black point the folder
            // was written with, and a stars export by another rule is refused before any work.
            var exportedBlackPoints = new HashSet<double?>();
            var exportedQuantiles = new HashSet<double?>();
            var exported = await ReadExportedSessionsAsync(outDegManifest, exportedBlackPoints, exportedQuantiles, cancellationToken);
            if (options.Mode == DegradationMode.Stars
                && (AnotherBlackPointRefusal(exportedBlackPoints, options.BlackPointSigma)
                    ?? AnotherBlackPointQuantileRefusal(exportedQuantiles, options.BlackPointQuantile)) is { } refusal)
            {
                throw new InvalidOperationException($"{options.OutDir}: {refusal}");
            }
            // Every mode writes the same deg000 tile names and manifests, so a noise or blur export is held out of a
            // real-pairs folder too (its --force would overwrite tiles whose plate-masks stay).
            if (RealPairsFolderRefusal(options.OutDir, options.RealPairs, exported.Count > 0) is { } kindRefusal)
            {
                throw new InvalidOperationException($"{options.OutDir}: {kindRefusal}");
            }
            // R15: one folder holds one context rule too, with --force as without it.
            if (AnotherContextRefusal(await ReadExportedContextsAsync(outTileManifest, cancellationToken), options.ContextPx, options.ContextDown) is { } contextFolderRefusal)
            {
                throw new InvalidOperationException($"{options.OutDir}: {contextFolderRefusal}");
            }
            // R16: and one catalogue rule.
            if (AnotherCatalogueRefusal(await ReadExportedCataloguesAsync(outTileManifest, cancellationToken), options.Catalogue ? CataloguePlanes.Version : null) is { } catalogueFolderRefusal)
            {
                throw new InvalidOperationException($"{options.OutDir}: {catalogueFolderRefusal}");
            }
            var extraCells = options.ExtraCellsPath is { } extraPath
                ? DatasetCellList.Read(extraPath)
                : new Dictionary<string, HashSet<(int X, int Y)>>(StringComparer.Ordinal);
            var keptNuclei = options.KeepNucleiPath is { } nucleiPath
                ? GalaxyNucleusList.Read(nucleiPath)
                : new Dictionary<string, ImmutableArray<GalaxyNuclei.Nucleus>>(StringComparer.Ordinal);

            var sessions = SessionFilter.Select([.. cellsBySession.Keys.OrderBy(static s => s, StringComparer.Ordinal)], options.SessionFilters);
            var matched = sessions.Count;
            if (options.MaxSessions > 0 && sessions.Count > options.MaxSessions)
            {
                sessions = sessions.Take(options.MaxSessions).ToList();
            }

            // Said after the cap, so the count is what runs; and before any work: a StarsContext reads the plates and the PSF store.
            SessionFilter.Announce("degrade", sessions, cellsBySession.Count, options.SessionFilters, logger, options.Say, matched, options.MaxSessions);
            var stars = options.Mode == DegradationMode.Stars ? await StarsContext.OpenAsync(options, logger, cancellationToken) : null;
            // A session's rows at cells the bake no longer has were cut from an earlier bake of it, on another tile grid
            // (#2980). A forced export appends and removes none, so it is refused before any work: the folder would list
            // the old cells beside the new.
            bool CutFromAnEarlierBake(string id)
                => exported.TryGetValue(id, out var there) && !there.IsSubsetOf(cellsBySession[id].Select(static c => (c.X, c.Y)));

            (LogLevel Level, string Why)? Unexportable(string id)
                => !RetainedMasterStore.Exists(options.BakeRoot, id) ? (LogLevel.Warning, "no retained master, skipped")
                    : stars is not null && !stars.HasPlate(id) ? (LogLevel.Warning, "no starless plate, skipped")
                    : options.ListedCellsOnly && extraCells.GetValueOrDefault(id) is not { Count: > 0 } ? (LogLevel.Information, "no listed cell, skipped (listed cells only)")
                    : null;

            if (options.Force && !options.MeasureZeroPoint
                && sessions.Where(id => Unexportable(id) is null && CutFromAnEarlierBake(id)).ToList() is { Count: > 0 } earlier)
            {
                throw new InvalidOperationException(
                    $"{options.OutDir}: the folder holds rows of {string.Join(", ", earlier)} at cells the bake no longer has, cut from an earlier bake; "
                    + "an export appends rows and removes none, so export into an empty folder");
            }

            if (options.RealPairs)
            {
                // The masks are the export's own (RealPairMask): the record keeps plate-masks from writing another rule's
                // beside them, and any other export out of the folder (RealPairsFolderRefusal). Written once the context
                // has opened, so a run that cannot start leaves none.
                await File.WriteAllTextAsync(Path.Combine(options.OutDir, StarRemovalMasks.RuleFileName), nameof(StarRemovalMasks.Rule.RealStars), cancellationToken);
            }

            var results = ImmutableArray.CreateBuilder<SessionResult>();
            var skipped = 0;
            var failed = 0;
            var worstParity = 0.0;
            var index = 0;
            foreach (var sessionId in sessions)
            {
                cancellationToken.ThrowIfCancellationRequested();
                index++;
                if (!options.Force && exported.ContainsKey(sessionId))
                {
                    if (CutFromAnEarlierBake(sessionId))
                    {
                        logger?.LogWarning("[degrade] {Index}/{Total} {Session}: already exported, skipped, but its tiles were cut from an earlier bake of it; export it into an empty folder", index, sessions.Count, sessionId);
                    }
                    else if (options.PhotoTiles)
                    {
                        logger?.LogInformation("[degrade] {Index}/{Total} {Session}: already exported, skipped; --photo-tiles writes no photo for it (use --force to re-export)", index, sessions.Count, sessionId);
                    }
                    skipped++;
                    continue;
                }
                if (Unexportable(sessionId) is { } unexportable)
                {
                    logger?.Log(unexportable.Level, "[degrade] {Index}/{Total} {Session}: {Why}", index, sessions.Count, sessionId, unexportable.Why);
                    skipped++;
                    continue;
                }

                try
                {
                    if (options.MeasureZeroPoint && stars is not null)
                    {
                        await MeasureZeroPointSessionAsync(options, stars, sessionId, cellsBySession[sessionId], extraCells.GetValueOrDefault(sessionId), logger, cancellationToken);
                        continue;
                    }
                    var result = stars is not null && options.RealPairs
                        ? await ExportRealPairsSessionAsync(options, stars, sessionId, cellsBySession[sessionId], extraCells.GetValueOrDefault(sessionId), outTileManifest, outDegManifest,
                            keptNuclei.GetValueOrDefault(sessionId), logger, cancellationToken)
                        : stars is not null
                        ? await ExportStarsSessionAsync(options, stars, sessionId, cellsBySession[sessionId], extraCells.GetValueOrDefault(sessionId), outTileManifest, outDegManifest,
                            keptNuclei.GetValueOrDefault(sessionId), logger, cancellationToken)
                        : await ExportSessionAsync(options, sessionId, cellsBySession[sessionId], extraCells.GetValueOrDefault(sessionId), outTileManifest, outDegManifest, logger, cancellationToken);
                    results.Add(result);
                    worstParity = Math.Max(worstParity, result.ParityMaxAbsDiff);
                    logger?.LogInformation(
                        "[degrade] {Index}/{Total} {Session}: {Cells} cells, {Degraded} degraded tiles, parity {Parity:E1}, {Ms} ms",
                        index, sessions.Count, sessionId, result.Cells, result.DegradedTiles, result.ParityMaxAbsDiff, result.ElapsedMs);
                    if (result.Estimator is { } estimator)
                    {
                        logger?.LogInformation(
                            "[degrade]   estimator: {Draws} draws, {Detections} detections, window {WindowMs} ms, detect {DetectMs} ms, fit {FitMs} ms, {PerDraw:F0} ms a draw",
                            estimator.Draws, estimator.Detections, estimator.WindowMs, estimator.DetectMs, estimator.FitMs, estimator.MsPerDraw);
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    failed++;
                    logger?.LogError(ex, "[degrade] {Index}/{Total} {Session}: failed", index, sessions.Count, sessionId);
                }
            }

            return new RunResult(results.ToImmutable(), skipped, failed, outTileManifest, outDegManifest, worstParity);
        }

        private static async Task<SessionResult> ExportSessionAsync(
            Options options,
            string sessionId,
            IReadOnlyList<CellSpec> cells,
            HashSet<(int X, int Y)>? extraCells,
            string outTileManifest,
            string outDegManifest,
            ILogger? logger,
            CancellationToken cancellationToken)
        {
            var sw = Stopwatch.StartNew();
            var estimatorClock = options.Mode == DegradationMode.Blur && options.EstimateKernels ? new EstimatorClock() : null;
            if (!RetainedMasterStore.TryRead(options.BakeRoot, sessionId, out var master, logger))
            {
                throw new IOException($"retained master for {sessionId} could not be read");
            }

            var (coverage, wellCovered, wellCells, wellExtra) = WellCoveredCells(options, sessionId, master, cells, extraCells, logger);
            var selected = SelectCells(options, sessionId, wellCells, wellExtra, static c => (c.X, c.Y));

            var slug = DatasetTileExporter.Sanitize(sessionId);
            var tilesDir = Path.Combine(options.OutDir, "tiles", slug);
            Directory.CreateDirectory(tilesDir);

            var stackedFrames = ReadStackCount(RetainedMasterStore.PathFor(options.BakeRoot, sessionId));
            // The injected noise takes the shape of THIS master's integration: a drizzle's, a demosaic's and a mono's differ.
            var strategy = DatasetGradientReport.ReadMasterCards(RetainedMasterStore.PathFor(options.BakeRoot, sessionId)).Strategy;
            var sessionOptions = SessionOptions(options, strategy, master.ChannelCount);
            if (options.Shape == NoiseShape.Warped)
            {
                logger?.LogInformation("[degrade] {Session}: {Strategy} master, warp sigma {Sigma}",
                    sessionId, strategy.Length > 0 ? strategy : "unlabelled", sessionOptions.WarpResampleSigma.ToString("G3", CultureInfo.InvariantCulture));
            }
            // Nullable rather than asserted-non-null: they ARE null until the try assigns them, which
            // is exactly what the `?.Release()` in the finally below was already written for.
            Image? unitMaster = null;
            Image? cleanStretched = null;
            try
            {
                // The clean side, once: the unit divisor and the MTF parameters measured here are the
                // domain BOTH sides of every pair live in.
                // Under the well-covered stretch the unit range's peak and the stretch's statistics are both the area's
                // (Image.ModelInputDivisorWithin); otherwise the whole frame's, Image.ModelInputDivisor, as at inference.
                unitMaster = wellCovered is { } area
                    ? DatasetTileExporter.ToUnitRange(master, master.ModelInputDivisorWithin(area))
                    : DatasetTileExporter.ToUnitRange(master);
                var (stretched, applied, origMin, balances) = ChunkedNafnetRunner.ApplyInputStretch(unitMaster, unitMaster.AbsentPixels(),
                    blackPointSigma: null, options.StretchWellCovered, coverage);
                cleanStretched = stretched;
                if (!applied || origMin is null || balances is null)
                {
                    // A linear master must take the stretch branch. If it did not, the source is already
                    // stretched (or empty), and every pair built from it would carry a domain error that
                    // no parity check can see.
                    throw new InvalidOperationException(
                        $"{sessionId}: the retained master did not read as linear (the stretch auto-detect skipped the stretch), so it is not a valid degradation source");
                }

                // The half-pair anchor is the SESSION's, measured once over every cell the bake has, not only the
                // ones exported: its quiet pixels are the sky of the whole frame.
                LinearDegradation.NoiseCalibration[]? sessionCalibrations = null;
                if (options.NoiseAnchor == NoiseAnchorKind.HalfPairs)
                {
                    var accumulator = MeasureHalfPairs(options.BakeRoot, cells, unitMaster, cleanStretched);
                    if (!accumulator.TryCalibrate(unitMaster.Pedestal, stackedFrames, out sessionCalibrations))
                    {
                        throw new InvalidOperationException(
                            $"{sessionId}: {accumulator.QuietPixels} quiet half-pair pixels, under the {HalfPairNoise.MinQuietPixels} a calibration needs; the half-pair anchor cannot serve this session");
                    }
                    logger?.LogInformation(
                        "[degrade] {Session}: half-pair anchor from {Pixels} quiet pixels; one-sub sigma {Sigma}, background {Background}",
                        sessionId, accumulator.QuietPixels,
                        string.Join(" / ", sessionCalibrations.Select(static k => k.OneSubSigmaAdu.ToString("G4", CultureInfo.InvariantCulture))),
                        string.Join(" / ", sessionCalibrations.Select(static k => k.BackgroundAdu.ToString("G4", CultureInfo.InvariantCulture))));
                }

                var tileRows = ImmutableArray.CreateBuilder<DatasetTileExporter.TileManifestRow>();
                var degRows = ImmutableArray.CreateBuilder<DegradationRow>();
                var channels = master.ChannelCount;
                var cleanTiles = 0;
                var degradedTiles = 0;
                var parity = 0.0;

                var halfDiagonal = Math.Sqrt(((double)master.Width * master.Width) + ((double)master.Height * master.Height)) / 2.0;
                var centreX = master.Width / 2.0;
                var centreY = master.Height / 2.0;

                foreach (var cell in selected)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var origin = new PixelPoint(cell.X, cell.Y);

                    var cleanFile = $"x{cell.X}_y{cell.Y}_{FrameClean}{DatasetTileExporter.TileExtension}";
                    var cleanMad = DatasetTileExporter.WriteTile(cleanStretched, origin, cell.TileSize, Path.Combine(tilesDir, cleanFile), sessionId);
                    tileRows.Add(new DatasetTileExporter.TileManifestRow(
                        Tile: $"tiles/{slug}/{cleanFile}", SessionId: sessionId, Camera: cell.Camera, Frame: FrameClean,
                        SourceFile: "", CellX: cell.X, CellY: cell.Y, TileSize: cell.TileSize, Channels: channels,
                        Gain: cell.Gain, ExposureSeconds: cell.ExposureSeconds, NoiseMad: cleanMad));
                    cleanTiles++;

                    if (cleanTiles == 1)
                    {
                        parity = ParityAgainstP0(options.BakeRoot, cell, cleanStretched, origin, sessionId);
                    }

                    var fieldRadius = halfDiagonal > 0
                        ? Math.Sqrt(Math.Pow(cell.X + (cell.TileSize / 2.0) - centreX, 2) + Math.Pow(cell.Y + (cell.TileSize / 2.0) - centreY, 2)) / halfDiagonal
                        : 0.0;

                    // ONCE per cell, not per draw: the clean width does not depend on which blur was
                    // drawn, and it is the term the kernel-side label composes the drawn width into.
                    // Blur mode only, because nothing else has a use for it and a star detection per
                    // cell is not free.
                    var cleanFwhmPx = options.Mode == DegradationMode.Blur
                        ? await MeasureCleanFwhmAsync(unitMaster, origin, cell.TileSize, cancellationToken)
                        : null;
                    // The estimator's clean-side fit, also once per cell (E3.0 ground-work): the clean
                    // core does not change with the draw either.
                    var (windowOrigin, windowSize) = EstimationWindow(origin, cell.TileSize, options.EstimateWindowPx);
                    var cleanFit = estimatorClock is { } cellClock
                        ? await FitCleanCellAsync(unitMaster, windowOrigin, windowSize, cellClock, cancellationToken)
                        : (Fit: null, Refusal: null);

                    // The calibrations this cell's noise is injected with, one per channel: the session's own under the
                    // half-pair anchor, the cell's subs' under the sub anchor, none under the sub-MAD one.
                    var cellCalibrations = options.NoiseAnchor switch
                    {
                        NoiseAnchorKind.HalfPairs => sessionCalibrations,
                        NoiseAnchorKind.SubCalibrations => CellSubCalibration(cell, channels, stackedFrames)
                            ?? throw new InvalidOperationException($"{sessionId}: cell x{cell.X} y{cell.Y} has no sub with a recorded calibration; the sub anchor cannot serve it"),
                        NoiseAnchorKind.MasterCalibration => CellMasterCalibration(cell, channels, stackedFrames)
                            ?? throw new InvalidOperationException($"{sessionId}: cell x{cell.X} y{cell.Y} has no master row with a recorded calibration; the master anchor cannot serve it"),
                        _ => null,
                    };
                    for (var draw = 0; draw < options.Draws; draw++)
                    {
                        var seed = DrawSeed(options.Seed, sessionId, cell.X, cell.Y, draw);
                        var row = await DegradeCellAsync(sessionOptions, unitMaster, cell, origin, draw, seed, stackedFrames, fieldRadius, origMin, balances, cellCalibrations, tilesDir, slug, sessionId, cleanFwhmPx, cleanFit, estimatorClock, cancellationToken);
                        degRows.Add(row);
                        tileRows.Add(new DatasetTileExporter.TileManifestRow(
                            Tile: row.Tile, SessionId: sessionId, Camera: cell.Camera, Frame: row.Frame,
                            SourceFile: "", CellX: cell.X, CellY: cell.Y, TileSize: cell.TileSize, Channels: channels,
                            Gain: cell.Gain, ExposureSeconds: cell.ExposureSeconds, NoiseMad: row.OneSubSigma * row.DepthScale));
                        degradedTiles++;
                    }
                }

                await DatasetTileExporter.AppendManifestAsync(outTileManifest, tileRows.ToImmutable(), cancellationToken);
                await DatasetDegradationStore.AppendAsync(outDegManifest, degRows.ToImmutable(), cancellationToken);

                return new SessionResult(sessionId, selected.Count, cleanTiles, degradedTiles, parity, sw.ElapsedMilliseconds, estimatorClock?.ToCost());
            }
            finally
            {
                if (!ReferenceEquals(cleanStretched, unitMaster))
                {
                    cleanStretched?.Release();
                }
                if (!ReferenceEquals(unitMaster, master))
                {
                    unitMaster?.Release();
                }
                master.Release();
                coverage?.Release();
            }
        }

        /// <summary>
        /// A draw's noise shape and warp width, one per DRAW and shared by its channels, from a stream of its own: the draw's
        /// own sequence (position, level, the noise itself) is untouched, so with both options off the export is byte for
        /// byte what it was, and with them on it differs from a fixed-shape export of the same seed in the shape and nothing
        /// else. One rule for every mode.
        /// </summary>
        private static (NoiseShape Shape, double WarpSigma) DrawNoiseShape(Options options, int seed)
        {
            var drawShape = options.Shape;
            var drawSigma = options.WarpResampleSigma;
            if (options.Shape == NoiseShape.Warped
                && (options.WhiteFraction > 0 || options.WarpResampleSigmaMax > options.WarpResampleSigma))
            {
                var shapeRng = new Random(seed ^ 0x2c1b3c6d);
                if (shapeRng.NextDouble() < options.WhiteFraction)
                {
                    drawShape = NoiseShape.White;
                }
                else if (options.WarpResampleSigmaMax > options.WarpResampleSigma)
                {
                    drawSigma = options.WarpResampleSigma
                        + (shapeRng.NextDouble() * (options.WarpResampleSigmaMax - options.WarpResampleSigma));
                }
            }
            return (drawShape, drawSigma);
        }

        /// <summary>A square noise field of the draw's shape: white, or warped as an integration of the session's frames.</summary>
        private static float[] NoiseFieldFor(NoiseShape shape, double warpSigma, int size, int stackedFrames, Random rng)
            => shape == NoiseShape.White
                ? NoiseField.White(size, size, rng)
                : NoiseField.Warped(size, size, RealisationsFor(stackedFrames), rng, warpSigma);

        /// <summary>The frames a drawn stack's noise is averaged over: the session's own, to sixteen, where its shape has settled.</summary>
        private static int RealisationsFor(int stackedFrames) => Math.Max(2, Math.Min(stackedFrames, 16));

        /// <summary>The noise a photosite of each colour carries, for <see cref="Options.GrainFromSensor"/>; null without it.</summary>
        private static double[]? SensorSigmasFor(Options options, LinearDegradation.NoiseCalibration[] calibrations)
            => options.GrainFromSensor ? [.. calibrations.Select(static k => k.OneSubSigmaAdu)] : null;

        /// <summary>
        /// One field of the draw's shape per channel, drawn in channel order from <paramref name="rng"/> as a field at a time
        /// always was, then, with a <paramref name="correlation"/>, mixed to carry it (Synthetics S4). The mix takes nothing
        /// from any stream, so without it the fields are the ones drawn, and with it every other draw is unchanged.
        /// <para>
        /// With a <paramref name="structure"/> (Synthetics S4b, #1781) the fields are drawn the same, then carry the shared
        /// part with real's cross-structure (<see cref="TianWen.Lib.Imaging.StarRemoval.ChannelNoiseStructure.Mix"/>), whose one
        /// shared field comes from <paramref name="sharedRng"/>, a stream of its own: the fields drawn from
        /// <paramref name="rng"/> are the ones drawn without it. Not with a <paramref name="correlation"/> as well.
        /// </para>
        /// <para>With <paramref name="sensorSigmas"/> (#1241) a warped draw's fields are a demosaiced stack's instead
        /// (<see cref="SensorNoise.Fields"/>), all three from <paramref name="rng"/>. Not with either of the others.</para>
        /// </summary>
        internal static float[][] NoiseFieldsFor(NoiseShape shape, double warpSigma, int size, int stackedFrames, Random rng, int channels,
            TianWen.Lib.Imaging.StarRemoval.ChannelNoiseCorrelation? correlation,
            TianWen.Lib.Imaging.StarRemoval.ChannelNoiseStructure? structure = null, Random? sharedRng = null, double[]? sensorSigmas = null)
        {
            if (sensorSigmas is not null && shape == NoiseShape.Warped)
            {
                if (structure is not null || correlation is not null)
                {
                    throw new ArgumentException("a demosaic's noise already carries what its colours share; give it or a measured correlation", nameof(sensorSigmas));
                }
                return SensorNoise.Fields(size, RealisationsFor(stackedFrames), rng, sensorSigmas);
            }
            if (structure is not null && correlation is not null)
            {
                throw new ArgumentException("the noise's cross-structure and its zero-lag correlation are two arms; give one", nameof(structure));
            }
            var fields = new float[channels][];
            for (var c = 0; c < channels; c++)
            {
                fields[c] = NoiseFieldFor(shape, warpSigma, size, stackedFrames, rng);
            }
            if (structure is { Channels: > 1 } && structure.Channels == channels)
            {
                return structure.Mix(fields, size, sharedRng ?? throw new ArgumentNullException(nameof(sharedRng), "a cross-structure draws its shared field from a stream of its own"));
            }
            return correlation is { Channels: > 1 } && correlation.Channels == channels ? correlation.Mix(fields) : fields;
        }

        /// <summary>Whether the whole tile at (<paramref name="x"/>, <paramref name="y"/>) lies inside <paramref name="area"/>:
        /// a tile straddling its edge is not exported under the well-covered stretch.</summary>
        internal static bool TileInside(int x, int y, int tileSize, PixelRect area)
            => x >= area.X && y >= area.Y && x + tileSize <= area.Right && y + tileSize <= area.Bottom;

        /// <summary>
        /// The well-covered stretch's part of a session (<see cref="Options.StretchWellCovered"/>), for every mode: the master's
        /// coverage plane where the store kept one, its well-covered area (<see cref="WellCoveredStretch.Area"/>: the plane's
        /// crop, else the autocrop estimate), and the cells and listed cells whose tile lies inside it, said in the log. Off,
        /// no plane, no area, and the cells as given. The caller releases the plane.
        /// </summary>
        private static (Image? Coverage, PixelRect? Area, IReadOnlyList<CellSpec> Cells, HashSet<(int X, int Y)>? Extra) WellCoveredCells(
            Options options, string sessionId, Image master, IReadOnlyList<CellSpec> cells, HashSet<(int X, int Y)>? extraCells, ILogger? logger)
        {
            // Before the area's filter, which would drop a cell the bake never had without a word (#2980).
            RequireBakeCells(sessionId, cells, extraCells, static c => (c.X, c.Y));
            if (!options.StretchWellCovered)
            {
                return (null, null, cells, extraCells);
            }
            var coverage = IntegrationFitsWriter.TryReadCoverageMap(RetainedMasterStore.PathFor(options.BakeRoot, sessionId), out var plane) ? plane : null;
            var area = WellCoveredStretch.Area(master, coverage);
            var (inside, keptListed) = CellsInside(area, cells, static c => (c.X, c.Y, c.TileSize), extraCells);
            logger?.LogInformation("[degrade] {Session}: well-covered stretch over {Area} ({From}); {Kept} of {Cells} cells inside it{Listed}",
                sessionId, area, coverage is null ? "the autocrop estimate" : "the coverage plane", inside.Count, cells.Count,
                extraCells is { Count: > 0 } ? $", {keptListed?.Count ?? 0} of {extraCells.Count} listed" : "");
            return (coverage, area, inside, keptListed);
        }

        /// <summary>
        /// <see cref="WellCoveredCells"/>' rule on any cell type: the cells whose whole tile lies inside <paramref name="area"/>
        /// (<see cref="TileInside"/>), in their order, and the listed cells among them. A listed cell whose tile straddles the
        /// area's edge, or lies outside it, is dropped with its tile; null stays null.
        /// </summary>
        internal static (List<T> Inside, HashSet<(int X, int Y)>? Listed) CellsInside<T>(
            PixelRect area, IReadOnlyList<T> cells, Func<T, (int X, int Y, int TileSize)> at, HashSet<(int X, int Y)>? listed)
        {
            var inside = cells.Where(c => at(c) is var (x, y, tile) && TileInside(x, y, tile, area)).ToList();
            var kept = listed?.Where(p => inside.Any(c => at(c) is var (x, y, _) && x == p.X && y == p.Y)).ToHashSet();
            return (inside, kept);
        }

        /// <summary>
        /// Refuses a listed cell that is not one of <paramref name="cells"/>, the session's cells of the bake: a cell list
        /// belongs to the bake it was made from, and one written for another tile grid names cells that are not there (#2980).
        /// Every export mode and the noise check ask it before they filter or sample.
        /// </summary>
        private static void RequireBakeCells<T>(string sessionId, IReadOnlyList<T> cells, HashSet<(int X, int Y)>? listed, Func<T, (int X, int Y)> position)
        {
            if (listed is not { Count: > 0 })
            {
                return;
            }
            var have = cells.Select(position).ToHashSet();
            foreach (var cell in listed)
            {
                if (!have.Contains(cell))
                {
                    throw new InvalidOperationException($"{sessionId}: listed cell x{cell.X} y{cell.Y} is not a cell of the bake");
                }
            }
        }

        /// <summary>
        /// The cells a session exports: its seeded sample and then its listed cells, in canonical row-major order. One rule
        /// for every mode. The sample is drawn from <paramref name="sampleFrom"/> where given (the cells a rule left pickable,
        /// such as <see cref="Options.RepairedMaxFill"/>'s), and a listed cell is any of <paramref name="cells"/>, so a rule
        /// that narrows the sample never refuses a cell someone listed.
        /// </summary>
        internal static List<T> SelectCells<T>(Options options, string sessionId, IReadOnlyList<T> cells, HashSet<(int X, int Y)>? extraCells,
            Func<T, (int X, int Y)> position, IReadOnlyList<T>? sampleFrom = null)
        {
            // Subsetting is a seeded SAMPLE, not a prefix. The P0 cells arrive sorted row-major, so
            // taking the first N would take the top of the canvas: a training set drawn only from the
            // top of every frame, with the field-radius covariate the deconvolver's H7 needs collapsed
            // onto one edge. Seeded on the session id so a re-run picks the same cells, and re-sorted
            // afterwards so the manifest order stays canonical.
            var selected = options.ListedCellsOnly ? [] : SampleCells(sampleFrom ?? cells, options.CellsPerSession, options.Seed, sessionId, position);

            // Listed cells join AFTER the sample is drawn, so the sample, and every draw's seed (a function of the
            // cell alone), is the one an export without the list makes.
            if (extraCells is { Count: > 0 })
            {
                RequireBakeCells(sessionId, cells, extraCells, position);
                var byPosition = cells.ToDictionary(position);
                var have = selected.Select(position).ToHashSet();
                foreach (var listed in extraCells)
                {
                    if (have.Add(listed))
                    {
                        selected.Add(byPosition[listed]);
                    }
                }
                selected.Sort((a, b) =>
                {
                    var (ax, ay) = position(a);
                    var (bx, by) = position(b);
                    return ay != by ? ay.CompareTo(by) : ax.CompareTo(bx);
                });
            }
            return selected;
        }

        /// <summary>
        /// A session's seeded sample of <paramref name="cellsPerSession"/> cells (all of them at 0 or when there are
        /// no more), in canonical row-major order. The ONE sampler: the export draws its cells through it, and the
        /// bright-cell list leaves out exactly the cells an export of that size and seed holds.
        /// </summary>
        internal static List<T> SampleCells<T>(IReadOnlyList<T> cells, int cellsPerSession, int seed, string sessionId, Func<T, (int X, int Y)> position)
        {
            var selected = cells.ToList();
            if (cellsPerSession > 0 && selected.Count > cellsPerSession)
            {
                var rng = new Random(DrawSeed(seed, sessionId, -1, -1, -1));
                for (var i = selected.Count - 1; i > 0; i--)
                {
                    var j = rng.Next(i + 1);
                    (selected[i], selected[j]) = (selected[j], selected[i]);
                }
                selected = selected.Take(cellsPerSession).ToList();
                selected.Sort((a, b) =>
                {
                    var (pa, pb) = (position(a), position(b));
                    return pa.Y != pb.Y ? pa.Y.CompareTo(pb.Y) : pa.X.CompareTo(pb.X);
                });
            }
            return selected;
        }

        /// <summary>One session's count behind a bright-cell list: its cells, the ones the rule calls bright (the
        /// export's sample left out), and the ones listed.</summary>
        public sealed record BrightCellCount(string SessionId, int Cells, int Bright, int Listed);

        /// <summary>
        /// Lists bright cells of a bake (<see cref="DatasetBrightCells.IsBright"/>), up to <paramref name="perSession"/>
        /// per session (0 for all), seeded and uniform among those that qualify, in canonical order.
        /// </summary>
        /// <param name="bakeRoot">The bake whose P0 cells are read.</param>
        /// <param name="sessionFilters">Case-insensitive substrings of the session id, as the export takes them; empty
        /// for every session of the bake, which is how a count over the whole store is taken.</param>
        /// <param name="perSession">Cells listed per session, or 0 for every bright one.</param>
        /// <param name="seed">The list's own seed.</param>
        /// <param name="frame">Which stored tile the level is read from: the master, whose stretch a degraded draw
        /// carries (training), or half B, whose level the scorer bins by (eval).</param>
        /// <param name="excludeSampleOf">The cells-per-session of the export the list will join: its sample is left
        /// out, so a listed cell is never one the export already has. 0 leaves nothing out.</param>
        /// <param name="exportSeed">That export's seed.</param>
        public static async Task<(ImmutableArray<(string SessionId, int X, int Y)> Listed, ImmutableArray<BrightCellCount> Counts)> ListBrightCellsAsync(
            string bakeRoot,
            ImmutableArray<string> sessionFilters,
            int perSession,
            int seed,
            string frame = DatasetTileExporter.FrameMaster,
            int excludeSampleOf = 0,
            int exportSeed = 1,
            ILogger? logger = null,
            CancellationToken cancellationToken = default,
            Action<string>? say = null)
        {
            SessionFilter.Require(sessionFilters);
            if (frame is not (DatasetTileExporter.FrameMaster or DatasetTileExporter.FrameHalfMasterB))
            {
                throw new ArgumentException($"a level is read from the {DatasetTileExporter.FrameMaster} or the {DatasetTileExporter.FrameHalfMasterB} tile, not {frame}", nameof(frame));
            }
            var cellsBySession = await ReadCellsAsync(Path.Combine(bakeRoot, DatasetTileExporter.ManifestFileName), cancellationToken);
            var sessions = SessionFilter.SelectAndAnnounce("bright-cells",
                [.. cellsBySession.Keys.OrderBy(static s => s, StringComparer.Ordinal)], sessionFilters, logger, say);

            var listed = ImmutableArray.CreateBuilder<(string SessionId, int X, int Y)>();
            var counts = ImmutableArray.CreateBuilder<BrightCellCount>();
            foreach (var sessionId in sessions)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var cells = cellsBySession[sessionId];
                var excluded = excludeSampleOf > 0
                    ? SampleCells(cells, excludeSampleOf, exportSeed, sessionId, static c => (c.X, c.Y)).Select(static c => (c.X, c.Y)).ToHashSet()
                    : [];
                var bright = new List<CellSpec>();
                foreach (var cell in cells)
                {
                    if (excluded.Contains((cell.X, cell.Y)))
                    {
                        continue;
                    }
                    var tile = frame == DatasetTileExporter.FrameMaster ? cell.MasterTileRelative : cell.HalfBTile;
                    if (tile is not { Length: > 0 } || ReadTile(bakeRoot, tile, TileChannels(bakeRoot, tile, cell.TileSize), cell.TileSize) is not { } pixels)
                    {
                        continue;
                    }
                    if (DatasetBrightCells.IsBright(pixels, pixels.Length / (cell.TileSize * cell.TileSize), cell.TileSize))
                    {
                        bright.Add(cell);
                    }
                }

                var chosen = bright;
                if (perSession > 0 && bright.Count > perSession)
                {
                    var rng = new Random(DrawSeed(seed, sessionId, -2, -2, -2));
                    chosen = [.. bright];
                    for (var i = chosen.Count - 1; i > 0; i--)
                    {
                        var j = rng.Next(i + 1);
                        (chosen[i], chosen[j]) = (chosen[j], chosen[i]);
                    }
                    chosen = chosen.Take(perSession).ToList();
                }
                foreach (var cell in chosen.OrderBy(static c => c.Y).ThenBy(static c => c.X))
                {
                    listed.Add((sessionId, cell.X, cell.Y));
                }
                counts.Add(new BrightCellCount(sessionId, cells.Count, bright.Count, chosen.Count));
            }
            return (listed.ToImmutable(), counts.ToImmutable());
        }

        /// <summary>
        /// One cell's reading in <see cref="CheckInjectionAsync"/>, per channel: the half pair's measured noise over
        /// the noise each anchor predicts for a half, as the robust spread of <c>(A - B) / sqrt 2</c> divided pixel by
        /// pixel by the predicted sigma. 1 is a match; below 1 the anchor predicts more noise than the pair holds.
        /// </summary>
        /// <param name="EstimatedBlocks">E16c's parity control: <see cref="StretchedNoise.NoiseEstimator.Blocks"/> run now on
        /// the whole retained master, which the recorded <paramref name="MasterCalibration"/> should equal.</param>
        /// <param name="FineScaleRaw">E16c's candidate, <see cref="StretchedNoise.NoiseEstimator.FineScale"/>, on the same
        /// master with a ratio of 1: its reading for a ratio k is this times k.</param>
        /// <param name="PairFineScaleRatio">The finest scale's ratio of THIS cell's own noise: the robust spread of the
        /// finest starlet scale of the half pairs' normalised difference over that difference's own, which is the k the
        /// candidate needs and a calibration per integration takes from a tuning split.</param>
        /// <param name="Integration">How the session's master was integrated: mono, demosaiced or drizzled.</param>
        /// <param name="StandardError">E16c step 2: the master's MEASURED standard error (its <c>.stderr</c> sidecar) as the
        /// prediction, a half pair's difference over root 2 expected at it times root of N (1/N_A + 1/N_B) / 2; NaN per
        /// channel where the master carries no sidecar.</param>
        public sealed record InjectionCheckRow(
            string SessionId, int X, int Y, bool Bright, double[] HalfPairs, double[] SubMad, double[] SubCalibrations, double[] MasterCalibration,
            double[] EstimatedBlocks, double[] FineScaleRaw, double[] PairFineScaleRatio, string Integration, double[] StandardError);

        /// <summary>The largest bright share a QUIET cell of <see cref="CheckInjectionAsync"/> may have: star cores
        /// reach the bright level after the low-pass, so none at all would leave almost no real cell quiet.</summary>
        public const double QuietCellMaxBrightFraction = 0.01;

        /// <summary>
        /// Check D2 of E16b: the injection's noise model against the half pairs, on the cells an export of
        /// <paramref name="cellsPerSession"/> and <paramref name="seed"/> (plus <paramref name="extraCellsPath"/>) would
        /// write. For each cell and channel the prediction is <see cref="LinearDegradation.NoiseCalibration.SigmaAt"/> at
        /// the master's own linear level and a half's depth (sqrt(2/N) of one sub), under the half-pair anchor and under
        /// the sub-MAD one (channel 0's calibration carried to every channel, as it was injected). Quiet cells (under
        /// <see cref="QuietCellMaxBrightFraction"/> of their level at or above <see cref="DatasetBrightCells.Level"/>,
        /// which star cores alone reach) and bright ones (<see cref="DatasetBrightCells.IsBright"/>) are returned; a cell
        /// between the two is left out.
        /// </summary>
        public static async Task<ImmutableArray<InjectionCheckRow>> CheckInjectionAsync(
            string bakeRoot,
            ImmutableArray<string> sessionFilters,
            int cellsPerSession,
            int seed,
            string? extraCellsPath,
            ILogger? logger = null,
            CancellationToken cancellationToken = default,
            Action<string>? say = null)
        {
            SessionFilter.Require(sessionFilters);
            var cellsBySession = await ReadCellsAsync(Path.Combine(bakeRoot, DatasetTileExporter.ManifestFileName), cancellationToken);
            var extra = extraCellsPath is { } p ? DatasetCellList.Read(p) : new Dictionary<string, HashSet<(int X, int Y)>>(StringComparer.Ordinal);
            var rows = ImmutableArray.CreateBuilder<InjectionCheckRow>();
            var sessions = SessionFilter.SelectAndAnnounce("noise-check",
                [.. cellsBySession.Keys.OrderBy(static s => s, StringComparer.Ordinal)], sessionFilters, logger, say);
            foreach (var sessionId in sessions)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!RetainedMasterStore.TryRead(bakeRoot, sessionId, out var master, logger))
                {
                    continue;
                }
                var cells = cellsBySession[sessionId];
                var chosen = SampleCells(cells, cellsPerSession, seed, sessionId, static c => (c.X, c.Y));
                RequireBakeCells(sessionId, cells, extra.GetValueOrDefault(sessionId), static c => (c.X, c.Y));
                if (extra.TryGetValue(sessionId, out var listed))
                {
                    var have = chosen.Select(static c => (c.X, c.Y)).ToHashSet();
                    chosen.AddRange(cells.Where(c => listed.Contains((c.X, c.Y)) && have.Add((c.X, c.Y))));
                }

                var stackedFrames = ReadStackCount(RetainedMasterStore.PathFor(bakeRoot, sessionId));
                Image? unitMaster = null;
                Image? stretched = null;
                try
                {
                    unitMaster = DatasetTileExporter.ToUnitRange(master);
                    var (s, applied, origMin, balances) = ChunkedNafnetRunner.ApplyInputStretch(unitMaster);
                    stretched = s;
                    if (!applied || origMin is null || balances is null)
                    {
                        continue;
                    }
                    var accumulator = MeasureHalfPairs(bakeRoot, cells, unitMaster, stretched);
                    if (!accumulator.TryCalibrate(unitMaster.Pedestal, stackedFrames, out var halfPairs))
                    {
                        logger?.LogWarning("[noise-check] {Session}: too few quiet half-pair pixels ({Pixels})", sessionId, accumulator.QuietPixels);
                        continue;
                    }
                    var channels = unitMaster.ChannelCount;
                    var halfDepth = Math.Sqrt(2.0 / stackedFrames);
                    // E16c: both estimators on the whole master, through the stretch above (measured with the canvas ring
                    // out, as the bake's tile export measured it), each in the master anchor's one-sub form.
                    var (estimatedBlocks, fineScaleRaw) = EstimateBoth(unitMaster, origMin, balances, stackedFrames);
                    // E16c step 2: the master's measured standard error, on the unit scale the master was put on here.
                    // The halves split the subs interleaved, A taking the odd one, so a pair's difference over root 2
                    // has the master's error times root of N (1/N_A + 1/N_B) / 2.
                    Image? measured = IntegrationFitsWriter.TryReadStandardErrorMap(RetainedMasterStore.PathFor(bakeRoot, sessionId), out var read)
                        && read.ChannelCount == channels && read.Width == unitMaster.Width && read.Height == unitMaster.Height
                            ? read
                            : null;
                    var framesA = (stackedFrames + 1) / 2;
                    var framesB = stackedFrames / 2;
                    var pairFactor = framesB > 0 ? Math.Sqrt(stackedFrames * ((1.0 / framesA) + (1.0 / framesB)) / 2.0) : double.NaN;
                    var measuredScale = pairFactor / master.ModelInputDivisor;
                    var integration = channels == 1 ? "mono"
                        : DatasetGradientReport.ReadMasterCards(RetainedMasterStore.PathFor(bakeRoot, sessionId)).Strategy == DrizzleStrategy ? "drizzled"
                        : "demosaiced";
                    foreach (var cell in chosen)
                    {
                        if (cell.HalfATile is not { } aTile || cell.HalfBTile is not { } bTile
                            || cell.HalfAStretch is not { } aStretch || cell.HalfBStretch is not { } bStretch)
                        {
                            continue;
                        }
                        var size = cell.TileSize;
                        if (ReadTile(bakeRoot, aTile, channels, size) is not { } halfA || ReadTile(bakeRoot, bTile, channels, size) is not { } halfB)
                        {
                            continue;
                        }
                        var n = size * size;
                        var masterStretched = new float[channels * n];
                        var masterLinear = new float[channels * n];
                        for (var c = 0; c < channels; c++)
                        {
                            CutClamped(stretched, c, cell.X, cell.Y, size, size).CopyTo(masterStretched, c * n);
                            CutClamped(unitMaster, c, cell.X, cell.Y, size, size).CopyTo(masterLinear, c * n);
                        }
                        var fraction = DatasetBrightCells.BrightFraction(masterStretched, channels, size);
                        var bright = fraction >= DatasetBrightCells.MinFraction;
                        if (!bright && fraction >= QuietCellMaxBrightFraction)
                        {
                            continue;
                        }
                        var inner = masterLinear.AsSpan(0, n);
                        var subMad = cell.SubNoiseMads.Count > 0
                            ? LinearDegradation.NoiseCalibration.FromStretchedSubNoise(
                                inner, unitMaster.Pedestal, MedianOf(cell.SubNoiseMads), balances[0], origMin[0], stackedFrames)
                            : LinearDegradation.NoiseCalibration.Measure(inner, unitMaster.Pedestal, stackedFrames);
                        var subCalibrations = CellSubCalibration(cell, channels, stackedFrames);
                        var masterCalibrations = CellMasterCalibration(cell, channels, stackedFrames);
                        var level = HalfPairNoise.Level(masterStretched, channels, size);
                        var ratioPairs = new double[channels];
                        var ratioSubMad = new double[channels];
                        var ratioSubCal = new double[channels];
                        var ratioMasterCal = new double[channels];
                        var ratioBlocks = new double[channels];
                        var ratioFine = new double[channels];
                        var pairFineRatio = new double[channels];
                        var ratioMeasured = new double[channels];
                        for (var c = 0; c < channels; c++)
                        {
                            var zPairs = new List<float>(n);
                            var zSubMad = new List<float>(n);
                            var zSubCal = new List<float>(n);
                            var zMasterCal = new List<float>(n);
                            var zBlocks = new List<float>(n);
                            var zFine = new List<float>(n);
                            // The pair's normalised difference over the whole tile, for the finest scale's ratio.
                            var zTile = new float[n];
                            for (var i = 0; i < n; i++)
                            {
                                var j = (c * n) + i;
                                var d = (HalfPairNoise.Unstretch(halfA[j], aStretch[c]) - HalfPairNoise.Unstretch(halfB[j], bStretch[c])) / Math.Sqrt(2.0);
                                var predicted = halfPairs[c].SigmaAt(masterLinear[j], halfDepth);
                                zTile[i] = predicted > 0 && double.IsFinite(d) ? (float)(d / predicted) : 0f;
                            }
                            var zTileFine = ATrousWaveletTransform.Decompose(zTile, size, size, 1).Detail(0).ToArray();
                            var fineOfPair = new List<float>(n);
                            var ofPair = new List<float>(n);
                            // Smoothed as the tile's plane is, so the check reads the error a model is shown.
                            var measuredTile = measured is null ? null
                                : StretchedNoise.SmoothedLikeThePlane(CutClamped(measured, c, cell.X, cell.Y, size, size), size, size);
                            var zMeasured = new List<float>(n);
                            for (var y = HalfPairNoise.RimPx; y < size - HalfPairNoise.RimPx; y++)
                            {
                                for (var x = HalfPairNoise.RimPx; x < size - HalfPairNoise.RimPx; x++)
                                {
                                    var i = (y * size) + x;
                                    if (level[i] >= (float)DatasetBrightCells.Ceiling)
                                    {
                                        continue;
                                    }
                                    var j = (c * n) + i;
                                    var d = (HalfPairNoise.Unstretch(halfA[j], aStretch[c]) - HalfPairNoise.Unstretch(halfB[j], bStretch[c])) / Math.Sqrt(2.0);
                                    var predictedPairs = halfPairs[c].SigmaAt(masterLinear[j], halfDepth);
                                    var predictedSubMad = subMad.SigmaAt(masterLinear[j], halfDepth);
                                    if (predictedPairs > 0 && predictedSubMad > 0)
                                    {
                                        zPairs.Add((float)(d / predictedPairs));
                                        zSubMad.Add((float)(d / predictedSubMad));
                                    }
                                    if (subCalibrations is { } sc && sc[c].SigmaAt(masterLinear[j], halfDepth) is var predictedSubCal and > 0)
                                    {
                                        zSubCal.Add((float)(d / predictedSubCal));
                                    }
                                    if (masterCalibrations is { } mc && mc[c].SigmaAt(masterLinear[j], halfDepth) is var predictedMasterCal and > 0)
                                    {
                                        zMasterCal.Add((float)(d / predictedMasterCal));
                                    }
                                    if (estimatedBlocks is { } eb && eb[c].SigmaAt(masterLinear[j], halfDepth) is var predictedBlocks and > 0)
                                    {
                                        zBlocks.Add((float)(d / predictedBlocks));
                                    }
                                    if (fineScaleRaw is { } fr && fr[c].SigmaAt(masterLinear[j], halfDepth) is var predictedFine and > 0)
                                    {
                                        zFine.Add((float)(d / predictedFine));
                                    }
                                    fineOfPair.Add(zTileFine[i]);
                                    ofPair.Add(zTile[i]);
                                    if (measuredTile is not null && measuredTile[i] * measuredScale is var predictedMeasured and > 0)
                                    {
                                        zMeasured.Add((float)(d / predictedMeasured));
                                    }
                                }
                            }
                            ratioMeasured[c] = zMeasured.Count > 0 ? RobustSpread(zMeasured) : double.NaN;
                            ratioPairs[c] = RobustSpread(zPairs);
                            ratioSubMad[c] = RobustSpread(zSubMad);
                            ratioSubCal[c] = RobustSpread(zSubCal);
                            ratioMasterCal[c] = RobustSpread(zMasterCal);
                            ratioBlocks[c] = RobustSpread(zBlocks);
                            ratioFine[c] = RobustSpread(zFine);
                            pairFineRatio[c] = RobustSpread(fineOfPair) / RobustSpread(ofPair);
                        }
                        rows.Add(new InjectionCheckRow(sessionId, cell.X, cell.Y, bright, ratioPairs, ratioSubMad, ratioSubCal, ratioMasterCal,
                            ratioBlocks, ratioFine, pairFineRatio, integration, ratioMeasured));
                    }
                }
                finally
                {
                    if (!ReferenceEquals(stretched, unitMaster))
                    {
                        stretched?.Release();
                    }
                    if (!ReferenceEquals(unitMaster, master))
                    {
                        unitMaster?.Release();
                    }
                    master.Release();
                }
            }
            return rows.ToImmutable();

            static double RobustSpread(List<float> z)
                => z.Count == 0 ? double.NaN : 1.4826 * StatisticsHelper.MedianAndMad(z.ToArray().AsSpan()).Mad;
        }

        /// <summary>A stored tile's channel count, from its size: a tile is CHW fp16 with no header.</summary>
        private static int TileChannels(string root, string relative, int tileSize)
        {
            var path = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
            return File.Exists(path) ? (int)(new FileInfo(path).Length / (2L * tileSize * tileSize)) : 0;
        }

        /// <summary>
        /// Degrades ONE cell and writes its tile. The margin is what makes a per-cell blur exact: the
        /// region is cut <see cref="PsfKernel.Radius"/> pixels wider on every side, convolved, and then
        /// cropped back, so the kernel never reaches for a pixel that is not there.
        /// </summary>
        private static async Task<DegradationRow> DegradeCellAsync(
            Options options,
            Image unitMaster,
            CellSpec cell,
            PixelPoint origin,
            int draw,
            int seed,
            int stackedFrames,
            double fieldRadius,
            float[] origMin,
            double[] balances,
            LinearDegradation.NoiseCalibration[]? channelCalibrations,
            string tilesDir,
            string slug,
            string sessionId,
            double? cleanFwhmPx,
            (PsfProfileFit.Result? Fit, string? Refusal) cleanFit,
            EstimatorClock? estimatorClock,
            CancellationToken cancellationToken)
        {
            var rng = new Random(seed);
            var size = cell.TileSize;
            var channels = unitMaster.ChannelCount;

            PsfKernel? kernel = null;
            PsfKernel[]? perChannelKernels = null;
            var extraFwhm = 0.0;
            var beta = 0.0;
            var elongation = 1.0;
            var positionAngle = 0.0;
            double? blurRatioDrawn = null;
            double? composedFwhmPx = null;
            if (options.Mode == DegradationMode.Blur)
            {
                // The top of the range is a RATIO to the frame's own width, not a pixel count, because
                // what a deconvolver can do is bounded by how much of a width is excess rather than by
                // how many pixels wide it is. E1's oracle, handed the exact kernel, recovers a blur
                // fully to about 1.3x and stays inside 10 percent to 2x; past that it leaves the star
                // 1.6x too wide, so drawing there fills the training set with a problem nothing solves.
                // A fixed 4 px cap is roughly 2x on a 2.3 px master and far past it on a 1.5 px one,
                // which is why the pixel cap alone was the wrong bound. Both still apply: the pixel one
                // is the outer limit and this is the per-frame one.
                var maxFromRatio = cleanFwhmPx is > 0 && options.MaxBlurRatio > 1.0
                    ? cleanFwhmPx.Value * Math.Sqrt((options.MaxBlurRatio * options.MaxBlurRatio) - 1.0)
                    : double.PositiveInfinity;
                var maxExtra = Math.Max(options.MinExtraFwhmPx, Math.Min(options.MaxExtraFwhmPx, maxFromRatio));

                // The draw itself is the blur RATIO wherever the cell's own width is known, and the
                // nominal kernel width is solved afterwards so the kernel AS SAMPLED realises it. A
                // pixel draw was the first form, and E1d found what it delivers: PsfKernel samples the
                // profile at pixel centres, so a nominal 1 px kernel blurs like 0.6 to 0.8 px and a 0.5 px
                // one is a near-delta, which left the light end of the training set lighter than its rows
                // said. The pixel draw stays as the fallback for a cell with no measured width and as the
                // clamp on the solved width. One random draw either way, so a seed's sequence is unchanged.
                var drawRatio = cleanFwhmPx is > 0 && options.MinBlurRatio > 1.0 && options.MaxBlurRatio > options.MinBlurRatio;
                if (drawRatio)
                {
                    blurRatioDrawn = LogUniform(rng, options.MinBlurRatio, options.MaxBlurRatio);
                }
                else
                {
                    extraFwhm = LogUniform(rng, options.MinExtraFwhmPx, maxExtra);
                }

                elongation = 1.0 + (rng.NextDouble() * 0.25);
                positionAngle = rng.NextDouble() * 180.0;

                if (options.PerChannelKernels)
                {
                    if (blurRatioDrawn is { } ratioForChannels)
                    {
                        // The per-channel exponents are drawn inside PerChannelKernel, after the width,
                        // so the solve takes the archive's typical exponent; the width green actually
                        // reaches under its own kernel is recorded on the row (ComposedFwhmPx) rather
                        // than assumed equal.
                        extraFwhm = SolveNominalFwhmForRatio(cleanFwhmPx!.Value, ratioForChannels, MoffatComposition.DefaultCoreBeta,
                            elongation, positionAngle, options.MinExtraFwhmPx, maxExtra);
                    }

                    // H3's arm: one kernel per channel, width scaled by the measured channel ratio and
                    // beta from that channel's own fitted relation. The elongation and angle stay
                    // SHARED, because they are a property of the tracking and the optics rather than of
                    // the wavelength, and varying them per channel would put a second difference in an
                    // arm that exists to isolate one.
                    perChannelKernels = new PsfKernel[channels];
                    for (var c = 0; c < channels; c++)
                    {
                        perChannelKernels[c] = PerChannelKernel(rng, c, extraFwhm, elongation, positionAngle);
                    }

                    // The row carries GREEN's numbers, green being the reference the ratios are
                    // relative to; the other two derive from it and from ChannelWidthRatio.
                    var green = Math.Min(1, channels - 1);
                    extraFwhm = perChannelKernels[green].Fwhm;
                    beta = perChannelKernels[green].Beta;
                    kernel = perChannelKernels[green];
                }
                else
                {
                    // The archive's measured betas run roughly 1.5 to 8 with the heavy-winged end the common
                    // one; a jittered draw over that span keeps the pairs inside what the estimator has seen.
                    beta = LogUniform(rng, 1.5, 8.0);
                    if (blurRatioDrawn is { } ratio)
                    {
                        extraFwhm = SolveNominalFwhmForRatio(cleanFwhmPx!.Value, ratio, beta, elongation, positionAngle, options.MinExtraFwhmPx, maxExtra);
                    }

                    kernel = PsfKernel.Moffat(extraFwhm, beta, elongation, positionAngle);
                }
            }

            // The MAXIMUM radius over whatever kernels this cell uses: a channel whose kernel is
            // narrower than the margin is still exact, because its footprint is covered by construction.
            var margin = perChannelKernels is null
                ? kernel?.Radius ?? 0
                : perChannelKernels.Max(static k => k.Radius);
            var cut = size + (2 * margin);
            var planes = new float[channels][,];
            var levelPlanes = new float[channels][,];
            var calibration = default(LinearDegradation.NoiseCalibration);
            var adjacent = double.NaN;
            var anchor = "";
            // The bottom of the range must sit BELOW the depth the model is deployed at, or the
            // conditioning plane at inference reads a level the model never saw in training, which is
            // the H0 domain skew wearing different clothes. Deployment depth is the master's own,
            // 1/sqrt(StackedFrames), and it varies by a factor of four across one bake (0.26 for a
            // 15-frame session, 0.062 for a 257-frame one), so no fixed bottom serves both ends: the
            // plan's 0.1 was reasoned on a 43-frame master and sits ABOVE the master depth of 34 of
            // this pool's 51 sessions. Deriving it per session removes the constant.
            var masterDepth = 1.0 / Math.Sqrt(Math.Max(1, stackedFrames));
            var minDepth = Math.Min(options.MinDepthScale, options.MasterDepthFraction * masterDepth);
            var depthScale = LogUniform(rng, minDepth, options.MaxDepthScale);

            var (drawShape, drawSigma) = DrawNoiseShape(options, seed);

            for (var c = 0; c < channels; c++)
            {
                var region = CutClamped(unitMaster, c, origin.X - margin, origin.Y - margin, cut, cut);

                if (c == 0)
                {
                    var inner = CutClamped(unitMaster, 0, origin.X, origin.Y, size, size);
                    if (channelCalibrations is { } perChannelAnchor)
                    {
                        // The anchor's own calibration, one per channel (below).
                        anchor = options.NoiseAnchor switch
                        {
                            NoiseAnchorKind.SubCalibrations => "sub-calibrations",
                            NoiseAnchorKind.MasterCalibration => "master-calibration",
                            _ => "half-pairs",
                        };
                        calibration = perChannelAnchor[0];
                    }
                    else
                    {
                        // Calibrate ONCE, on the KEPT part of channel 0 (so a margin hanging over the canvas
                        // edge cannot drag the background down), and use it for every channel: the anchor is
                        // a sub's measured noise at a background level, and SigmaAt then follows each
                        // channel's own signal from there, which is what shot noise does when the channels
                        // share a gain.
                        anchor = cell.SubNoiseMads.Count > 0 ? "sub-noisemad" : "master-mad";
                        calibration = cell.SubNoiseMads.Count > 0
                            ? LinearDegradation.NoiseCalibration.FromStretchedSubNoise(
                                inner, unitMaster.Pedestal, MedianOf(cell.SubNoiseMads), balances[0], origMin[0], stackedFrames)
                            : LinearDegradation.NoiseCalibration.Measure(inner, unitMaster.Pedestal, stackedFrames);
                    }
                    adjacent = LinearDegradation.NoiseCalibration.AdjacentDifferenceSigma(inner, size, size);
                }

                var shape = NoiseFieldFor(drawShape, drawSigma, cut, stackedFrames, rng);

                var channelKernel = perChannelKernels is null ? kernel : perChannelKernels[c];
                var degraded = channelKernel is null
                    ? region
                    : channelKernel.Convolve(region, cut, cut);

                // The noise-free level of the cell (blurred, if this draw blurs), kept for the conditioning
                // plane before the noise goes in: see WriteSigmaTile's call below for why the plane reads it.
                var cleanPlane = new float[size, size];
                for (var y = 0; y < size; y++)
                {
                    for (var x = 0; x < size; x++)
                    {
                        cleanPlane[y, x] = degraded[((y + margin) * cut) + x + margin];
                    }
                }
                levelPlanes[c] = cleanPlane;

                LinearDegradation.AddNoiseInPlace(degraded, shape, channelCalibrations?[c] ?? calibration, depthScale);

                // Crop the margin off and lay the cell out as a plane.
                var plane = new float[size, size];
                for (var y = 0; y < size; y++)
                {
                    for (var x = 0; x < size; x++)
                    {
                        plane[y, x] = degraded[((y + margin) * cut) + x + margin];
                    }
                }
                planes[c] = plane;
            }

            var cellImage = new Image(planes, BitDepth.Float32, 1f, 0f, unitMaster.Pedestal, unitMaster.ImageMeta);

            // Every plane of this cell is written from the calibrations its noise was injected with, one per channel:
            // the anchor's own per channel, else channel 0's carried to each (which the plane's scalar form did, so an
            // export under the sub-MAD anchor is byte for byte what it was).
            var calibrations = channelCalibrations ?? Enumerable.Repeat(calibration, channels).ToArray();

            if (draw == 0)
            {
                // The clean master's own plane, once per cell: slot 0 is also what the gate denoises (the
                // deployment case), and its noise is the master's own depth. Named by the one rule every
                // tile's plane follows (SigmaPathFor), so no manifest field is needed to find it.
                WriteMasterSigmaTile(unitMaster, origin, size, origMin, balances, calibrations, masterDepth,
                    Path.Combine(tilesDir, SigmaPathFor($"x{cell.X}_y{cell.Y}_{FrameClean}{DatasetTileExporter.TileExtension}")));
            }

            // H2's label, measured HERE and not from the kernel, on the LINEAR cell and not the
            // stretched one. Both halves matter. Inference has no kernel, only what the estimator reads
            // (OnnxNonStellarDeconvolver calls EstimateAsync on its input before the runner stretches),
            // so a label taken from the drawn parameters is a quantity the deployed path cannot obtain
            // -- the tile-border lesson in another costume. Measuring after the stretch would be a
            // different number again, because a tone curve moves a star's half-maximum crossing.
            double? psf01Estimated = null;
            double? psf01FromKernel = null;
            var psf01Stars = 0;
            if (options.Mode == DegradationMode.Blur)
            {
                var measured = await PsfMeasurement.MeasureRadiusPxAsync(cellImage, cancellationToken);
                psf01Stars = measured.Stars;
                if (measured.Stars > 0)
                {
                    psf01Estimated = HfdPsfEstimator.EncodeRadiusToPsf01(
                        measured.RadiusPx, HfdPsfEstimator.TianWenMinRadiusPx, HfdPsfEstimator.TianWenMaxRadiusPx);
                }

                if (cleanFwhmPx is > 0 && kernel is { } appliedKernel)
                {
                    // The training-only twin: the clean cell's own width composed with the kernel that
                    // was APPLIED, on the same scale as the measured one, so an arm comparing them varies
                    // the label's SOURCE and nothing else. Two things this is not, both measured 2026-09-07
                    // (deconvolver-training.md, E1d): not a quadrature, which under-states a Moffat's
                    // widening by up to a quarter; and not the drawn width, which the pixel-centre
                    // sampling under-delivers below about 1.5 px (a nominal 1 px kernel blurs like 0.6 to
                    // 0.8 px). The core's beta is not measured here, so the archive's typical one stands
                    // in; it moves the total by under two percent.
                    var total = MoffatComposition.ComposedFwhm(cleanFwhmPx.Value, MoffatComposition.DefaultCoreBeta, appliedKernel);
                    if (double.IsFinite(total))
                    {
                        composedFwhmPx = total;
                        psf01FromKernel = HfdPsfEstimator.EncodeRadiusToPsf01(
                            (float)(total / 2.0), HfdPsfEstimator.TianWenMinRadiusPx, HfdPsfEstimator.TianWenMaxRadiusPx);
                    }
                }
            }

            // The estimator step's kernel, the one the unrolled operator trains on (E3.0 ground-work):
            // the profile fit on the degraded LINEAR cell against the clean cell's, width by composition,
            // shape from the degraded fit. Inference has exactly these two readings and no drawn kernel,
            // so a row that carried only the draw would be the H0 domain skew in a new place. The drawn
            // kernel's EFFECTIVE width is written beside it as the truth the estimate is read against, and
            // stands in for it, marked, where a fit refuses (the pre-registration's whole-frame fallback,
            // which would cost a full-master convolution per draw).
            double? effectiveKernelFwhmPx = null;
            string? kernelSource = null;
            double? observedFitFwhm = null, observedFitBeta = null, estimatedKernelFwhm = null, estimatedKernelBeta = null;
            string? kernelRefusal = null;
            if (options.Mode == DegradationMode.Blur && kernel is { } drawnKernel)
            {
                if (cleanFwhmPx is > 0)
                {
                    var effective = MoffatComposition.EffectiveKernelFwhm(drawnKernel, cleanFwhmPx.Value);
                    effectiveKernelFwhmPx = double.IsFinite(effective) ? effective : null;
                }

                if (options.EstimateKernels && estimatorClock is { } clock)
                {
                    // The observed side over the estimation window, not the tile: the window's green plane
                    // convolved with green's kernel and noised at this draw's level from its own random
                    // stream, so the tile's own draw sequence is untouched. Its OWN detections, as inference
                    // has them: see Options.EstimateKernels for the reuse that was measured and refused.
                    clock.Draws++;
                    var windowStarted = Stopwatch.GetTimestamp();
                    var (windowOrigin, windowSize) = EstimationWindow(origin, size, options.EstimateWindowPx);
                    var green = Math.Min(1, channels - 1);
                    var greenKernel = perChannelKernels is null ? drawnKernel : perChannelKernels[green];
                    var windowMargin = greenKernel.Radius;
                    var windowCut = windowSize + (2 * windowMargin);
                    var windowRegion = CutClamped(unitMaster, green, windowOrigin.X - windowMargin, windowOrigin.Y - windowMargin, windowCut, windowCut);
                    var windowBlurred = greenKernel.Convolve(windowRegion, windowCut, windowCut);
                    var windowRng = new Random(seed ^ 0x5bd1e995);
                    var windowShape = NoiseFieldFor(drawShape, drawSigma, windowCut, stackedFrames, windowRng);
                    LinearDegradation.AddNoiseInPlace(windowBlurred, windowShape, calibrations[green], depthScale);
                    var windowPlane = new float[windowSize, windowSize];
                    for (var y = 0; y < windowSize; y++)
                    {
                        for (var x = 0; x < windowSize; x++)
                        {
                            windowPlane[y, x] = windowBlurred[((y + windowMargin) * windowCut) + x + windowMargin];
                        }
                    }

                    var observedWindow = new Image([windowPlane], BitDepth.Float32, 1f, 0f, unitMaster.Pedestal, unitMaster.ImageMeta);
                    clock.WindowTicks += Stopwatch.GetTimestamp() - windowStarted;
                    (PsfProfileFit.Result? observedFit, string? observedRefusal) = (null, null);
                    try
                    {
                        (observedFit, observedRefusal) = await FitProfileOnAsync(observedWindow, clock, cancellationToken);
                    }
                    finally
                    {
                        observedWindow.Release();
                    }

                    observedFitFwhm = observedFit?.Fwhm;
                    observedFitBeta = observedFit?.MoffatBeta;
                    if (cleanFit.Fit is { } cf && observedFit is { } of)
                    {
                        var difference = MoffatComposition.DifferenceFwhm(cf.Fwhm, cf.MoffatBeta, of.Fwhm, of.MoffatBeta);
                        estimatedKernelFwhm = double.IsNaN(difference) ? 0.0 : difference;
                        estimatedKernelBeta = of.MoffatBeta;
                        kernelSource = "estimated";
                    }
                    else
                    {
                        estimatedKernelFwhm = effectiveKernelFwhmPx ?? drawnKernel.Fwhm;
                        estimatedKernelBeta = drawnKernel.Beta;
                        kernelSource = "drawn";
                        kernelRefusal = cleanFit.Fit is null
                            ? $"clean {cleanFit.Refusal ?? "unmeasured"}"
                            : $"observed {observedRefusal ?? "unmeasured"}";
                    }
                }
            }

            Image? stretchedCell = null;
            Image? levelCell = null;
            Image? levelStretched = null;
            try
            {
                stretchedCell = cellImage.MtfStretchWith(origMin, balances);
                var frame = FrameForDraw(draw);
                var file = $"x{cell.X}_y{cell.Y}_{frame}{DatasetTileExporter.TileExtension}";
                DatasetTileExporter.WriteTile(stretchedCell, PixelPoint.Empty, size, Path.Combine(tilesDir, file), sessionId);

                // The draw's conditioning plane (E16): the noise the INPUT carries per pixel, which is the
                // master's own (its depth, 1/sqrt(N) of a sub) and the injected draw's, in quadrature, both on
                // this cell's calibration, through the one function the runner calls on its input. The LEVEL
                // is the cell before its noise: the stretch's slope is convex near black, so a level read off a
                // draw noisier than a master biases the plane up (18 percent at 1.26 subs of warped noise, the
                // exporter test), while the runner's input is a master, whose own low-passed level is close to
                // noise-free already. Train and inference then differ in the calibration alone.
                var sigmaFile = SigmaPathFor(file);
                levelCell = new Image(levelPlanes, BitDepth.Float32, 1f, 0f, unitMaster.Pedestal, unitMaster.ImageMeta);
                levelStretched = levelCell.MtfStretchWith(origMin, balances);
                WriteSigmaTile(levelStretched, origMin, balances, calibrations,
                    Math.Sqrt((depthScale * depthScale) + (masterDepth * masterDepth)), Path.Combine(tilesDir, sigmaFile));

                return new DegradationRow(
                    Tile: $"tiles/{slug}/{file}",
                    SessionId: sessionId,
                    Frame: frame,
                    CellX: cell.X,
                    CellY: cell.Y,
                    Draw: draw,
                    Mode: options.Mode.ToString(),
                    Shape: drawShape.ToString(),
                    StackedFrames: stackedFrames,
                    DepthScale: depthScale,
                    OneSubSigma: calibration.OneSubSigmaAdu,
                    BackgroundLevel: calibration.BackgroundAdu,
                    AdjacentDiffSigma: adjacent,
                    ExtraFwhmPx: extraFwhm,
                    MoffatBeta: beta,
                    Elongation: elongation,
                    PositionAngleDeg: positionAngle,
                    FieldRadius: fieldRadius,
                    NoiseAnchor: anchor,
                    MasterDepth: masterDepth,
                    Seed: seed,
                    Psf01Estimated: psf01Estimated,
                    Psf01FromKernel: psf01FromKernel,
                    BlurRatioDrawn: blurRatioDrawn,
                    ComposedFwhmPx: composedFwhmPx,
                    EffectiveKernelFwhmPx: effectiveKernelFwhmPx,
                    KernelSource: kernelSource,
                    CleanFitFwhmPx: options.EstimateKernels ? cleanFit.Fit?.Fwhm : null,
                    CleanFitBeta: options.EstimateKernels ? cleanFit.Fit?.MoffatBeta : null,
                    ObservedFitFwhmPx: observedFitFwhm,
                    ObservedFitBeta: observedFitBeta,
                    EstimatedKernelFwhmPx: estimatedKernelFwhm,
                    EstimatedKernelBeta: estimatedKernelBeta,
                    KernelEstimateRefusal: kernelRefusal,
                    Psf01Stars: psf01Stars,
                    CleanFwhmPx: cleanFwhmPx,
                    WarpSigma: drawShape == NoiseShape.Warped ? drawSigma : null,
                    SigmaTile: $"tiles/{slug}/{sigmaFile}",
                    OneSubSigmaPerChannel: channelCalibrations is { } perChannel ? [.. perChannel.Select(static k => k.OneSubSigmaAdu)] : null,
                    BackgroundPerChannel: channelCalibrations is { } perChannelBg ? [.. perChannelBg.Select(static k => k.BackgroundAdu)] : null,
                    StretchWellCovered: options.StretchWellCovered ? true : null);
            }
            finally
            {
                levelStretched?.Release();
                levelCell?.Release();
                stretchedCell?.Release();
                cellImage.Release();
            }
        }

        /// <summary>
        /// The clean master cell's conditioning plane: its own noise at the master's depth, the level read off the
        /// cell itself.
        /// </summary>
        private static void WriteMasterSigmaTile(
            Image unitMaster,
            PixelPoint origin,
            int size,
            float[] origMin,
            double[] balances,
            IReadOnlyList<LinearDegradation.NoiseCalibration> calibrations,
            double masterDepth,
            string path)
        {
            var channels = unitMaster.ChannelCount;
            var planes = new float[channels][,];
            for (var c = 0; c < channels; c++)
            {
                var cut = CutClamped(unitMaster, c, origin.X, origin.Y, size, size);
                var plane = new float[size, size];
                Buffer.BlockCopy(cut, 0, plane, 0, cut.Length * sizeof(float));
                planes[c] = plane;
            }
            var linear = new Image(planes, BitDepth.Float32, 1f, 0f, unitMaster.Pedestal, unitMaster.ImageMeta);
            Image? stretched = null;
            try
            {
                stretched = linear.MtfStretchWith(origMin, balances);
                WriteSigmaTile(stretched, origMin, balances, calibrations, masterDepth, path);
            }
            finally
            {
                stretched?.Release();
                linear.Release();
            }
        }

        /// <summary>
        /// Writes a stretched cell's per-pixel conditioning plane (<see cref="StretchedNoise.Plane"/>) as one channel
        /// of raw little-endian fp16, the tiles' own format.
        /// </summary>
        internal static void WriteSigmaTile(
            Image stretchedCell,
            ReadOnlySpan<float> origMin,
            ReadOnlySpan<double> balances,
            IReadOnlyList<LinearDegradation.NoiseCalibration> calibrations,
            double depthScale,
            string path)
        {
            var (channels, width, height) = stretchedCell.Shape;
            var planes = new float[channels][];
            var stretches = new StretchedNoise.ChannelStretch[channels];
            for (var c = 0; c < channels; c++)
            {
                planes[c] = stretchedCell.GetChannelSpan(c).ToArray();
                stretches[c] = new StretchedNoise.ChannelStretch(balances[c], origMin[c]);
            }
            WritePlaneFile(StretchedNoise.Plane(planes, width, height, stretches, calibrations, depthScale), path);
        }

        /// <summary>
        /// Compares the clean tile this exporter would write against the P0 tile of the same cell in the
        /// bake. A zero here says the retained master reproduces the frame P0 exported from, so a
        /// degraded draw really is the same pixels plus a degradation; anything else says the two paths
        /// have drifted and every pair in the run is suspect.
        /// </summary>
        private static double ParityAgainstP0(string bakeRoot, CellSpec cell, Image cleanStretched, PixelPoint origin, string sessionId)
        {
            var p0 = Path.Combine(bakeRoot, cell.MasterTileRelative.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(p0))
            {
                return double.NaN;
            }
            var stored = File.ReadAllBytes(p0);
            var mine = DatasetTileExporter.ExtractTileHalfs(cleanStretched, origin, cell.TileSize, out _);
            var mineBytes = System.Runtime.InteropServices.MemoryMarshal.AsBytes<Half>(mine);
            if (stored.Length != mineBytes.Length)
            {
                return double.PositiveInfinity;
            }
            var worst = 0.0;
            for (var i = 0; i + 1 < stored.Length; i += 2)
            {
                var a = (float)BitConverter.ToHalf(stored, i);
                var b = (float)mine[i / 2];
                if (float.IsNaN(a) && float.IsNaN(b))
                {
                    continue;
                }
                worst = Math.Max(worst, Math.Abs(a - b));
            }
            return worst;
        }

        /// <summary>
        /// Measures band1/band0 for the injected draws and, with the identical code, for the real sub and half-master pairs of
        /// the SAME sessions in the bake, per session and pooled. Scene-free by differencing two frames of one scene, which is
        /// the only way to see noise shape without the nebulosity in the bands. The references are the exported sessions' own:
        /// taken from the first cells of the whole bake, they set one set of sessions' injected noise against another's masters
        /// (R1's check read 0.387 against 0.257 so).
        /// </summary>
        /// <param name="degradedRoot">An exported degraded cache.</param>
        /// <param name="bakeRoot">The bake it came from, for the real-pair references. Null to skip them.</param>
        /// <param name="maxCells">Cells to sample per session and population.</param>
        public static async Task<ImmutableArray<ShapeMeasurement>> MeasureShapeAsync(
            string degradedRoot,
            string? bakeRoot,
            int maxCells = 64,
            CancellationToken cancellationToken = default)
        {
            var degraded = await ReadCellsAsync(Path.Combine(degradedRoot, DatasetTileExporter.ManifestFileName), cancellationToken);
            var real = bakeRoot is not null && File.Exists(Path.Combine(bakeRoot, DatasetTileExporter.ManifestFileName))
                ? await ReadCellsAsync(Path.Combine(bakeRoot, DatasetTileExporter.ManifestFileName), cancellationToken)
                : null;

            var pooled = (Injected: new List<double[]>(), Sub: new List<double[]>(), Half: new List<double[]>());
            var perSession = ImmutableArray.CreateBuilder<ShapeMeasurement>();
            foreach (var sessionId in degraded.Keys.Order(StringComparer.Ordinal))
            {
                var injected = new List<double[]>();
                foreach (var cell in degraded[sessionId])
                {
                    if (injected.Count >= maxCells)
                    {
                        break;
                    }
                    if (cell.OtherTiles.Count >= 2 && DifferenceBands(degradedRoot, cell.OtherTiles[0], cell.OtherTiles[1], cell.TileSize) is { } bands)
                    {
                        injected.Add(bands);
                    }
                }
                var subBands = new List<double[]>();
                var halfBands = new List<double[]>();
                if (bakeRoot is not null && real is not null && real.TryGetValue(sessionId, out var realCells))
                {
                    foreach (var cell in realCells)
                    {
                        if (subBands.Count < maxCells && cell.OtherTiles.Count >= 2
                            && DifferenceBands(bakeRoot, cell.OtherTiles[0], cell.OtherTiles[1], cell.TileSize) is { } sub)
                        {
                            subBands.Add(sub);
                        }
                        if (halfBands.Count < maxCells && cell.HalfATile is { } ha && cell.HalfBTile is { } hb
                            && DifferenceBands(bakeRoot, ha, hb, cell.TileSize) is { } half)
                        {
                            halfBands.Add(half);
                        }
                        if (subBands.Count >= maxCells && halfBands.Count >= maxCells)
                        {
                            break;
                        }
                    }
                }
                var name = sessionId.Split('|')[0];
                perSession.Add(Summarise($"{name} injected", injected));
                perSession.Add(Summarise($"{name} half-master", halfBands));
                pooled.Injected.AddRange(injected);
                pooled.Sub.AddRange(subBands);
                pooled.Half.AddRange(halfBands);
            }

            var measurements = ImmutableArray.CreateBuilder<ShapeMeasurement>();
            measurements.Add(Summarise("injected draws", pooled.Injected));
            if (real is not null)
            {
                measurements.Add(Summarise("real sub pairs", pooled.Sub));
                measurements.Add(Summarise("real half-master pairs", pooled.Half));
            }
            measurements.AddRange(perSession);
            return measurements.ToImmutable();
        }

        private static ShapeMeasurement Summarise(string label, List<double[]> bands)
        {
            if (bands.Count == 0)
            {
                return new ShapeMeasurement(label, 0, double.NaN, double.NaN, double.NaN, double.NaN);
            }
            var b0 = bands.Select(static b => b[0]).ToArray();
            var b1 = bands.Select(static b => b[1]).ToArray();
            var b2 = bands.Select(static b => b[2]).ToArray();
            var m0 = StatisticsHelper.NthSmallest(b0, b0.Length / 2);
            var m1 = StatisticsHelper.NthSmallest(b1, b1.Length / 2);
            var m2 = StatisticsHelper.NthSmallest(b2, b2.Length / 2);
            return new ShapeMeasurement(label, bands.Count, m0, m1, m2, m0 > 0 ? m1 / m0 : double.NaN);
        }

        /// <summary>Band sigmas of the difference of two stored tiles' channel 0, or null if either is missing.</summary>
        private static double[]? DifferenceBands(string root, string relativeA, string relativeB, int tileSize)
        {
            var a = ReadTileChannel0(root, relativeA, tileSize);
            var b = ReadTileChannel0(root, relativeB, tileSize);
            if (a is null || b is null)
            {
                return null;
            }
            for (var i = 0; i < a.Length; i++)
            {
                a[i] -= b[i];
            }
            return NoiseField.BandSigmasOf(a, tileSize, tileSize);
        }

        /// <summary>
        /// Every cell's half pair of one session into a <see cref="HalfPairNoise.Accumulator"/>: the master's
        /// stretched and linear cut for the level and the background, each half from its stored tile through its own
        /// recorded stretch. A cell without both halves, or without their stretches (a store baked before rows
        /// carried them), adds nothing.
        /// </summary>
        private static HalfPairNoise.Accumulator MeasureHalfPairs(string bakeRoot, IReadOnlyList<CellSpec> cells, Image unitMaster, Image cleanStretched)
        {
            var channels = unitMaster.ChannelCount;
            var accumulator = new HalfPairNoise.Accumulator(channels);
            foreach (var cell in cells)
            {
                if (cell.HalfATile is not { } aTile || cell.HalfBTile is not { } bTile
                    || cell.HalfAStretch is not { } aStretch || cell.HalfBStretch is not { } bStretch
                    || aStretch.Length != channels || bStretch.Length != channels)
                {
                    continue;
                }
                var size = cell.TileSize;
                if (ReadTile(bakeRoot, aTile, channels, size) is not { } halfA || ReadTile(bakeRoot, bTile, channels, size) is not { } halfB)
                {
                    continue;
                }
                var n = size * size;
                var masterStretched = new float[channels * n];
                var masterLinear = new float[channels * n];
                for (var c = 0; c < channels; c++)
                {
                    CutClamped(cleanStretched, c, cell.X, cell.Y, size, size).CopyTo(masterStretched, c * n);
                    CutClamped(unitMaster, c, cell.X, cell.Y, size, size).CopyTo(masterLinear, c * n);
                }
                accumulator.Add(masterStretched, masterLinear, halfA, aStretch, halfB, bStretch, size);
            }
            return accumulator;
        }

        /// <summary>A stored tile's every channel, CHW floats, or null when it is missing or short.</summary>
        private static float[]? ReadTile(string root, string relative, int channels, int tileSize)
        {
            var path = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(path))
            {
                return null;
            }
            var bytes = File.ReadAllBytes(path);
            var count = channels * tileSize * tileSize;
            if (bytes.Length < count * 2)
            {
                return null;
            }
            var halfs = MemoryMarshal.Cast<byte, Half>(bytes.AsSpan(0, count * 2));
            var tile = new float[count];
            for (var i = 0; i < count; i++)
            {
                tile[i] = (float)halfs[i];
            }
            return tile;
        }

        private static float[]? ReadTileChannel0(string root, string relative, int tileSize)
        {
            var path = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(path))
            {
                return null;
            }
            var bytes = File.ReadAllBytes(path);
            var need = tileSize * tileSize * 2;
            if (bytes.Length < need)
            {
                return null;
            }
            var plane = new float[tileSize * tileSize];
            for (var i = 0; i < plane.Length; i++)
            {
                plane[i] = (float)BitConverter.ToHalf(bytes, i * 2);
            }
            return plane;
        }

        /// <summary>One cell as the P0 manifest describes it, plus the tiles it carries.</summary>
        /// <param name="SubNoiseMads">The <c>NoiseMad</c> of every sub tile of this cell, stretched-domain
        /// and unscaled, which is what the injected level is anchored on.</param>
        /// <param name="HalfAStretch">Half A's own stretch per channel, from its row; null in a store baked before
        /// rows carried one.</param>
        /// <param name="HalfBStretch">Half B's, likewise.</param>
        private sealed record CellSpec(
            int X,
            int Y,
            int TileSize,
            string Camera,
            int Gain,
            double ExposureSeconds,
            string MasterTileRelative,
            List<string> OtherTiles,
            List<double> SubNoiseMads,
            string? HalfATile,
            string? HalfBTile,
            StretchedNoise.ChannelStretch[]? HalfAStretch = null,
            StretchedNoise.ChannelStretch[]? HalfBStretch = null,
            List<RecordedCalibration>? SubCalibrations = null,
            RecordedCalibration? MasterCalibration = null);

        /// <summary>One frame's own recorded calibration, per channel, as its manifest row carries it: the frame's
        /// noise at its own depth, on its own unit scale.</summary>
        private sealed record RecordedCalibration(double Pedestal, double[] Background, double[] Sigma);

        /// <summary>A row's recorded calibration, or null when it records none.</summary>
        private static RecordedCalibration? RecordedOf(DatasetTileExporter.TileManifestRow row)
            => row.NoiseBackground is { } background && row.NoiseSigma is { } sigma && row.NoisePedestal is { } pedestal
                ? new RecordedCalibration(pedestal, background, sigma)
                : null;

        /// <summary>
        /// A cell's calibration per channel under <see cref="NoiseAnchorKind.MasterCalibration"/>: its master row's
        /// recorded calibration, which is the master's own noise, so one sub is that sigma times sqrt(N); null when the
        /// row records none.
        /// </summary>
        private static LinearDegradation.NoiseCalibration[]? CellMasterCalibration(CellSpec cell, int channels, int stackedFrames)
        {
            if (cell.MasterCalibration is not { } m || m.Background.Length != channels || m.Sigma.Length != channels)
            {
                return null;
            }
            var calibrations = new LinearDegradation.NoiseCalibration[channels];
            var oneSub = Math.Sqrt(Math.Max(1, stackedFrames));
            for (var c = 0; c < channels; c++)
            {
                calibrations[c] = new LinearDegradation.NoiseCalibration(m.Pedestal, m.Background[c], m.Sigma[c] * oneSub, stackedFrames);
            }
            return calibrations;
        }

        /// <summary>
        /// E16c: the master's own noise by both estimators (<see cref="StretchedNoise.NoiseEstimator"/>), each in
        /// <see cref="CellMasterCalibration"/>'s form (one sub is the master's sigma times sqrt(N)); null for an estimator
        /// with no block to read. The fine-scale one is read with a ratio of 1 in every channel, so its reading for a
        /// calibrated ratio k is the raw one divided by k.
        /// </summary>
        private static (LinearDegradation.NoiseCalibration[]? Blocks, LinearDegradation.NoiseCalibration[]? FineScaleRaw)
            EstimateBoth(Image unitMaster, float[] origMin, double[] balances, int stackedFrames)
        {
            var stretches = new StretchedNoise.ChannelStretch[origMin.Length];
            for (var c = 0; c < stretches.Length; c++)
            {
                stretches[c] = new StretchedNoise.ChannelStretch(balances[c], origMin[c]);
            }
            var absent = unitMaster.AbsentPixels();
            var blocks = StretchedNoise.TryEstimateCalibration(unitMaster, stretches, absent, StretchedNoise.NoiseEstimator.Blocks, null, out var b)
                ? OneSub(b, stackedFrames)
                : null;
            var unitRatios = Enumerable.Repeat(1.0, stretches.Length).ToArray();
            var fine = StretchedNoise.TryEstimateCalibration(unitMaster, stretches, absent, StretchedNoise.NoiseEstimator.FineScale, unitRatios, out var f)
                ? OneSub(f, stackedFrames)
                : null;
            return (blocks, fine);

            static LinearDegradation.NoiseCalibration[] OneSub(LinearDegradation.NoiseCalibration[] own, int stackedFrames)
            {
                var oneSub = Math.Sqrt(Math.Max(1, stackedFrames));
                var calibrations = new LinearDegradation.NoiseCalibration[own.Length];
                for (var c = 0; c < own.Length; c++)
                {
                    calibrations[c] = new LinearDegradation.NoiseCalibration(own[c].PedestalAdu, own[c].BackgroundAdu, own[c].OneSubSigmaAdu * oneSub, stackedFrames);
                }
                return calibrations;
            }
        }

        /// <summary>
        /// A cell's calibration per channel under <see cref="NoiseAnchorKind.SubCalibrations"/>: the median over its subs
        /// of each channel's background and one-sub sigma, the pedestal likewise; null when no sub records one.
        /// </summary>
        private static LinearDegradation.NoiseCalibration[]? CellSubCalibration(CellSpec cell, int channels, int stackedFrames)
        {
            var subs = cell.SubCalibrations?.Where(s => s.Background.Length == channels && s.Sigma.Length == channels).ToList();
            if (subs is not { Count: > 0 })
            {
                return null;
            }
            var pedestal = MedianOf(subs.Select(static s => s.Pedestal).ToList());
            var calibrations = new LinearDegradation.NoiseCalibration[channels];
            for (var c = 0; c < channels; c++)
            {
                calibrations[c] = new LinearDegradation.NoiseCalibration(
                    pedestal, MedianOf(subs.Select(s => s.Background[c]).ToList()), MedianOf(subs.Select(s => s.Sigma[c]).ToList()), stackedFrames);
            }
            return calibrations;
        }

        /// <summary>A row's own stretch per channel, or null when it records none.</summary>
        private static StretchedNoise.ChannelStretch[]? StretchOf(DatasetTileExporter.TileManifestRow row)
            => row.StretchOrigMin is { } origMin && row.StretchBalance is { } balance && origMin.Length == balance.Length
                ? [.. origMin.Zip(balance, static (m, b) => new StretchedNoise.ChannelStretch(b, m))]
                : null;

        private static double MedianOf(List<double> values)
        {
            // MedianFast averages the two middle values on an even count, which is exactly the
            // convention written out here.
            return StatisticsHelper.MedianFast(values.ToArray());
        }

        private static async Task<Dictionary<string, List<CellSpec>>> ReadCellsAsync(string manifestPath, CancellationToken cancellationToken)
        {
            var bySession = new Dictionary<string, Dictionary<(int X, int Y), CellSpec>>(StringComparer.Ordinal);
            using var reader = new StreamReader(manifestPath);
            string? line;
            while ((line = await reader.ReadLineAsync(cancellationToken)) is not null)
            {
                if (line.Length == 0)
                {
                    continue;
                }
                var row = JsonSerializer.Deserialize(line, DatasetDegradationJsonContext.Default.TileManifestRow);
                if (row is null)
                {
                    continue;
                }
                if (!bySession.TryGetValue(row.SessionId, out var cells))
                {
                    bySession[row.SessionId] = cells = [];
                }
                var key = (row.CellX, row.CellY);
                if (!cells.TryGetValue(key, out var spec))
                {
                    cells[key] = spec = new CellSpec(row.CellX, row.CellY, row.TileSize, row.Camera, row.Gain, row.ExposureSeconds, "", [], [], null, null);
                }
                cells[key] = row.Frame switch
                {
                    DatasetTileExporter.FrameMaster => spec with { MasterTileRelative = row.Tile, MasterCalibration = RecordedOf(row) },
                    DatasetTileExporter.FrameHalfMasterA => spec with { HalfATile = row.Tile, HalfAStretch = StretchOf(row) },
                    DatasetTileExporter.FrameHalfMasterB => spec with { HalfBTile = row.Tile, HalfBStretch = StretchOf(row) },
                    _ => Add(spec, row),
                };
            }

            static CellSpec Add(CellSpec spec, DatasetTileExporter.TileManifestRow row)
            {
                spec.OtherTiles.Add(row.Tile);
                // Only a REAL sub's noise anchors an injected level. A degraded cache read back through
                // this same method (the shape measurement does exactly that) must not feed its own
                // injected levels back in as if they were measurements.
                if (row.Frame != DatasetTileExporter.FrameSub)
                {
                    return spec;
                }
                spec.SubNoiseMads.Add(row.NoiseMad);
                if (RecordedOf(row) is { } recorded)
                {
                    var subs = spec.SubCalibrations ?? [];
                    subs.Add(recorded);
                    return spec with { SubCalibrations = subs };
                }
                return spec;
            }

            return bySession.ToDictionary(
                static kv => kv.Key,
                static kv => kv.Value.Values
                    .OrderBy(static c => c.Y).ThenBy(static c => c.X)
                    .ToList(),
                StringComparer.Ordinal);
        }

        /// <summary>
        /// Why a stars export whose black point is set by <paramref name="asked"/> cannot go into a folder whose rows were
        /// written by another rule, or null when it can. One folder is one training set and holds one rule: the trainer's
        /// --prepare refuses a mix too (<c>load_black_point_sigma</c> in n2n_smoke.py), but only after the hours of export.
        /// </summary>
        internal static string? AnotherBlackPointRefusal(IEnumerable<double?> exported, double? asked)
        {
            static string Describe(double? depth)
                => depth is { } sigma ? $"{sigma} sky-noise sigma under each channel's median" : "at each channel's minimum";
            foreach (var there in exported)
            {
                if (there != asked)
                {
                    return $"the folder already holds rows whose black point lies {Describe(there)} and this export sets it {Describe(asked)}; "
                        + "one folder holds one rule, so export into an empty folder";
                }
            }
            return null;
        }

        /// <summary>
        /// <see cref="AnotherBlackPointRefusal"/> for the quantile rule (R11): rows written at another quantile, or with none,
        /// do not take an export at <paramref name="asked"/>, nor rows at a quantile an export without one.
        /// </summary>
        internal static string? AnotherBlackPointQuantileRefusal(IEnumerable<double?> exported, double? asked)
        {
            static string Describe(double? quantile)
                => quantile is { } q ? $"at the {q.ToString(CultureInfo.InvariantCulture)} quantile of each channel's pixels" : "with no quantile";
            foreach (var there in exported)
            {
                if (there != asked)
                {
                    return $"the folder already holds rows whose black point lies {Describe(there)} and this export sets it {Describe(asked)}; "
                        + "one folder holds one rule, so export into an empty folder";
                }
            }
            return null;
        }

        /// <summary>The sessions the folder holds rows of, with the cells each was cut at.</summary>
        private static async Task<Dictionary<string, HashSet<(int X, int Y)>>> ReadExportedSessionsAsync(
            string degradationManifest, HashSet<double?> blackPoints, HashSet<double?> quantiles, CancellationToken cancellationToken)
        {
            var done = new Dictionary<string, HashSet<(int X, int Y)>>(StringComparer.Ordinal);
            if (!File.Exists(degradationManifest))
            {
                return done;
            }
            using var reader = new StreamReader(degradationManifest);
            string? line;
            while ((line = await reader.ReadLineAsync(cancellationToken)) is not null)
            {
                if (line.Length == 0)
                {
                    continue;
                }
                var row = JsonSerializer.Deserialize(line, DatasetDegradationJsonContext.Default.DegradationRow);
                if (row is not null)
                {
                    if (!done.TryGetValue(row.SessionId, out var cells))
                    {
                        done[row.SessionId] = cells = [];
                    }
                    cells.Add((row.CellX, row.CellY));
                    blackPoints.Add(row.StretchBlackPointSigma);
                    quantiles.Add(row.StretchBlackPointQuantile);
                }
            }
            return done;
        }

        /// <summary>Reads STACK_N off a retained master; the integration depth one sub's noise is derived from.</summary>
        private static int ReadStackCount(string masterPath)
        {
            if (Image.TryReadFitsHeader(masterPath, out var info) && info.StackedFrameCount > 0)
            {
                return info.StackedFrameCount;
            }
            // A master without the card cannot say how deep it is, and guessing sets every injected level
            // in the session. One is the honest floor: it makes the injected sigma the MASTER's own noise
            // rather than a sub's, which is visible in the row (StackedFrames = 1) rather than silent.
            return 1;
        }

        private static float[] CutClamped(Image img, int channel, int x0, int y0, int width, int height)
        {
            var src = img.GetChannelSpan(channel);
            var w = img.Width;
            var h = img.Height;
            var cut = new float[width * height];
            for (var y = 0; y < height; y++)
            {
                var sy = Math.Clamp(y0 + y, 0, h - 1);
                for (var x = 0; x < width; x++)
                {
                    var sx = Math.Clamp(x0 + x, 0, w - 1);
                    cut[(y * width) + x] = src[(sy * w) + sx];
                }
            }
            return cut;
        }

        private static double LogUniform(Random rng, double lo, double hi)
            => Math.Exp(Math.Log(lo) + (rng.NextDouble() * (Math.Log(hi) - Math.Log(lo))));

        /// <summary>
        /// One estimator instance for every psf01 measurement this exporter takes, on TianWen's own
        /// contract rather than SAS's, so a label and the range it is encoded over cannot drift apart.
        /// </summary>
        private static readonly HfdPsfEstimator PsfMeasurement =
            new(logger: null, HfdPsfEstimator.TianWenMinRadiusPx, HfdPsfEstimator.TianWenMaxRadiusPx);

        /// <summary>
        /// The clean cell's own median star FWHM in pixels, or NaN when the estimator found no stars.
        /// Measured on the LINEAR master through the same estimator inference uses, so it is on the
        /// same footing as the degraded measurement it will be composed with.
        /// </summary>
        private static async Task<double?> MeasureCleanFwhmAsync(Image unitMaster, PixelPoint origin, int size, CancellationToken cancellationToken)
        {
            var cell = CutCell(unitMaster, origin, size);
            try
            {
                var measured = await PsfMeasurement.MeasureRadiusPxAsync(cell, cancellationToken);
                return measured.Stars > 0 ? measured.RadiusPx * 2.0 : null;
            }
            finally
            {
                cell.Release();
            }
        }

        /// <summary>The clean LINEAR cell as its own image, every channel, clamped at the master's edge.</summary>
        private static Image CutCell(Image unitMaster, PixelPoint origin, int size)
        {
            var channels = unitMaster.ChannelCount;
            var planes = new float[channels][,];
            for (var c = 0; c < channels; c++)
            {
                var region = CutClamped(unitMaster, c, origin.X, origin.Y, size, size);
                var plane = new float[size, size];
                for (var y = 0; y < size; y++)
                {
                    for (var x = 0; x < size; x++)
                    {
                        plane[y, x] = region[(y * size) + x];
                    }
                }

                planes[c] = plane;
            }

            return new Image(planes, BitDepth.Float32, 1f, 0f, unitMaster.Pedestal, unitMaster.ImageMeta);
        }

        /// <summary>The estimator's window: <paramref name="windowPx"/> square centred on the cell, never
        /// smaller than the cell; the cut clamps at the master's edge, so a corner cell reads a window that
        /// repeats its edge rows rather than one shifted inward.</summary>
        internal static (PixelPoint Origin, int Size) EstimationWindow(PixelPoint origin, int size, int windowPx)
        {
            var windowSize = Math.Max(size, windowPx);
            var shift = (windowSize - size) / 2;
            return (new PixelPoint(origin.X - shift, origin.Y - shift), windowSize);
        }

        /// <summary>The estimator step's fit on the clean linear cell, once per cell (see <see cref="FitProfileOnAsync"/>).</summary>
        private static async Task<(PsfProfileFit.Result? Fit, string? Refusal)> FitCleanCellAsync(Image unitMaster, PixelPoint origin, int size, EstimatorClock clock, CancellationToken cancellationToken)
        {
            var cell = CutCell(unitMaster, origin, size);
            try
            {
                return await FitProfileOnAsync(cell, clock, cancellationToken);
            }
            finally
            {
                cell.Release();
            }
        }

        /// <summary>The detector's floor and cap for the estimator step's own detection, the oracle probe's
        /// values (E1b): low enough to reach the signal floor's stars on a sparse cell, capped where a
        /// rich one would cost more than it adds.</summary>
        private const float EstimatorSnrMin = 5f;
        private const int EstimatorMaxStars = 3000;

        /// <summary>
        /// The estimator step as the deployed path has it: the cell's OWN detections on the green plane, the
        /// profile fit stacking by the signal floor (E1e), the core fitted (E1g-2). Null with the refusing
        /// check's name when the cell cannot support a fit. The detection and the fit are timed apart on
        /// <paramref name="clock"/>.
        /// </summary>
        private static async Task<(PsfProfileFit.Result? Fit, string? Refusal)> FitProfileOnAsync(Image cell, EstimatorClock clock, CancellationToken cancellationToken)
        {
            var green = Math.Min(1, cell.ChannelCount - 1);
            var detectStarted = Stopwatch.GetTimestamp();
            var stars = await cell.FindStarsAsync(green, snrMin: EstimatorSnrMin, maxStars: EstimatorMaxStars, cancellationToken: cancellationToken);
            clock.DetectTicks += Stopwatch.GetTimestamp() - detectStarted;
            clock.Detections++;
            var fitStarted = Stopwatch.GetTimestamp();
            var fit = PsfProfileFit.Measure(cell, green, stars, out var diagnostics, selection: PsfProfileFit.StarSelection.SignalFloor);
            clock.FitTicks += Stopwatch.GetTimestamp() - fitStarted;
            return (fit, fit is null
                ? $"{diagnostics.Refusal} (stars {diagnostics.StarsOffered}, over floor {diagnostics.InBrightnessBand}, stacked {diagnostics.Stacked}, bins {diagnostics.FitBins}, {cell.Width} px)"
                : null);
        }

        /// <summary>
        /// Per-channel added-width multipliers, relative to green, for
        /// <see cref="Options.PerChannelKernels"/>. Channel order is the store's: blue, green, red.
        /// </summary>
        /// <remarks>
        /// <para><b>Measured, and the arm exists because a SHARED kernel cannot reproduce them.</b> Over
        /// the 23 sessions of the `2026-09-full` bake with all three channels fitted and none railed at
        /// the beta grid edge, blue runs 1.32x green (quartiles 1.13 to 1.44) and red 1.00x (0.98 to
        /// 1.04), roughly flat with overall width. A master already carries that structure, so adding
        /// ONE kernel to all three channels drives the ratio down toward 1 as the blur grows, which is
        /// channel structure this archive does not show; scaling the added width per channel holds it.
        /// That is H3's claim, and this is the arm that tests it.</para>
        /// <para><b>Twenty-three sessions is thin and the number is pooled across trains</b>, where the
        /// direction is known to be train-dependent. Treat these as the archive's central tendency, not
        /// as a per-rig truth, and do not read the red 1.00 as contradicting the narrowband red-defocus
        /// finding, which is a CENTRE-width measurement from the radial bins on a different subset.</para>
        /// </remarks>
        private static readonly double[] ChannelWidthRatio = [1.32, 1.00, 1.00];

        /// <summary>
        /// Per-channel coefficients of <c>log(beta) = a + b * FWHM</c>, blue, green, red, from E0's
        /// all-trains fit over the current store (`docs/plans/deconvolver-training.md`, E0's results).
        /// </summary>
        /// <remarks>
        /// The residual sd is the third element and it is most of the distribution: only blue's slope
        /// explains anything (r2 0.24), while green's and red's are a line through a cloud, which is
        /// the finding that "sample (FWHM, beta) jointly, never independently" was an all-channels
        /// POOLED statistic. Drawing from the fit rather than special-casing green is deliberate: a
        /// slope near zero makes the draw independent on its own.
        /// </remarks>
        private static readonly (double A, double B, double Sd)[] BetaFit =
        [
            (0.138, 0.657, 0.487),
            (2.245, -0.355, 0.295),
            (1.592, -0.121, 0.344),
        ];

        /// <summary>The archive's median per-channel master FWHM (blue, green, red), the "own" term the
        /// beta fit is evaluated at once the drawn blur is composed in quadrature. A constant rather
        /// than the frame's own measurement, which would cost a star detection per session per channel;
        /// stated here because it is an approximation and a candidate refinement.</summary>
        private static readonly double[] MedianOwnFwhmPx = [2.47, 1.80, 1.91];

        /// <summary>
        /// The blur kernel for one channel under <see cref="Options.PerChannelKernels"/>: the drawn
        /// width scaled by that channel's measured ratio, and beta drawn from the channel's own fitted
        /// relation at the resulting total width, log-normal about the fit with its measured residual.
        /// </summary>
        internal static PsfKernel PerChannelKernel(Random rng, int channel, double extraFwhm, double elongation, double positionAngle)
        {
            var c = Math.Clamp(channel, 0, BetaFit.Length - 1);
            var width = extraFwhm * ChannelWidthRatio[c];
            var total = Math.Sqrt((MedianOwnFwhmPx[c] * MedianOwnFwhmPx[c]) + (width * width));
            var (a, b, sd) = BetaFit[c];
            // Box-Muller for the residual: the fit is in log space, so the scatter is log-normal.
            var u1 = 1.0 - rng.NextDouble();
            var u2 = rng.NextDouble();
            var g = Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2.0 * Math.PI * u2);
            // Clamped to the family the kernel builder and the archive both stay inside: below 1.5 the
            // wings run wider than any measured master, and at 20 the profile is a Gaussian, which is
            // the one shape the plan says never to sample.
            var beta = Math.Clamp(Math.Exp(a + (b * total) + (g * sd)), 1.5, 20.0);
            return PsfKernel.Moffat(width, beta, elongation, positionAngle);
        }

        /// <summary>
        /// The nominal Moffat width in [<paramref name="lo"/>, <paramref name="hi"/>] whose kernel, AS
        /// SAMPLED on the pixel grid, widens a core of <paramref name="cleanFwhm"/> (at the archive's
        /// typical exponent) by <paramref name="targetRatio"/>; the bound itself when the target lies
        /// outside what the bounds can realise, so the pixel clamps still hold.
        /// </summary>
        /// <remarks>
        /// Bisection in log width against <see cref="MoffatComposition.ComposedFwhm(double, double, PsfKernel)"/>,
        /// which is monotone in the nominal width up to what the grid resolves; fourteen halvings of a
        /// three-decade bracket place the width within a thousandth of a pixel. Composition is used
        /// rather than the continuous Moffat inverse because the sampling is the whole point: below about
        /// 1.5 px the two differ by up to a factor of two in what the kernel is worth (E1d).
        /// </remarks>
        internal static double SolveNominalFwhmForRatio(double cleanFwhm, double targetRatio, double beta, double elongation, double positionAngle, double lo, double hi)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(cleanFwhm);
            ArgumentOutOfRangeException.ThrowIfLessThan(targetRatio, 1.0);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(lo);
            if (hi <= lo)
            {
                return lo;
            }

            var target = cleanFwhm * targetRatio;
            double Realised(double nominal)
                => MoffatComposition.ComposedFwhm(cleanFwhm, MoffatComposition.DefaultCoreBeta, PsfKernel.Moffat(nominal, beta, elongation, positionAngle));

            if (!(Realised(lo) < target))
            {
                return lo;
            }

            if (!(Realised(hi) > target))
            {
                return hi;
            }

            var a = lo;
            var b = hi;
            for (var i = 0; i < 14; i++)
            {
                var mid = Math.Sqrt(a * b);
                var realised = Realised(mid);
                // A NaN (no half crossing inside the integral's reach) only happens for a kernel wider
                // than the reach allows, which is the upper side.
                if (realised < target)
                {
                    a = mid;
                }
                else
                {
                    b = mid;
                }
            }

            return Math.Sqrt(a * b);
        }

        /// <summary>
        /// A per-draw seed that depends on everything identifying the draw, so a tile can be re-derived
        /// from its row alone and two cells never share a noise field.
        /// </summary>
        private static int DrawSeed(int baseSeed, string sessionId, int cellX, int cellY, int draw)
        {
            unchecked
            {
                var h = (uint)baseSeed * 2166136261u;
                foreach (var ch in sessionId)
                {
                    h = (h ^ ch) * 16777619u;
                }
                h = (h ^ (uint)cellX) * 16777619u;
                h = (h ^ (uint)cellY) * 16777619u;
                h = (h ^ (uint)draw) * 16777619u;
                return (int)(h & 0x7FFFFFFF);
            }
        }
    }

    /// <summary>Append-only store of <see cref="DatasetDegradationExporter.DegradationRow"/>.</summary>
    internal static class DatasetDegradationStore
    {
        public static async Task AppendAsync(string path, ImmutableArray<DatasetDegradationExporter.DegradationRow> rows, CancellationToken cancellationToken)
        {
            if (rows.IsDefaultOrEmpty)
            {
                return;
            }
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }
            var sb = new System.Text.StringBuilder();
            foreach (var row in rows)
            {
                sb.AppendLine(JsonSerializer.Serialize(row, DatasetDegradationJsonContext.Default.DegradationRow));
            }
            await File.AppendAllTextAsync(path, sb.ToString(), cancellationToken);
        }
    }

    [JsonSourceGenerationOptions(WriteIndented = false, NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals)]
    [JsonSerializable(typeof(DatasetDegradationExporter.DegradationRow))]
    [JsonSerializable(typeof(DatasetDegradationExporter.InjectionRow))]
    [JsonSerializable(typeof(DatasetDegradationExporter.InjectionMeasureRow))]
    [JsonSerializable(typeof(DatasetDegradationExporter.BigStarTargetRow))]
    [JsonSerializable(typeof(DatasetTileExporter.TileManifestRow))]
    internal sealed partial class DatasetDegradationJsonContext : JsonSerializerContext
    {
    }
}
