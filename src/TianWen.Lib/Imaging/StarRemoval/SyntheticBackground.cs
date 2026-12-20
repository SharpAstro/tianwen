using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Numerics;
using TianWen.Lib.Imaging.Degradation;
using TianWen.Lib.Stat;

namespace TianWen.Lib.Imaging.StarRemoval;

/// <summary>
/// R2d's D2 and D3 (docs/plans/star-remover-training.md): a starless background a star remover is taught on, starless at
/// every scale a star lives at. The plate builder's plates keep the faint stars it could not find (about 29 a 256 px tile),
/// so a target made from a plate asks the net to remove an injected faint star and keep one exactly like it.
/// </summary>
/// <remarks>
/// <para><b>What it keeps of the plate.</b> Its starlet scales from <see cref="KeepFromFwhm"/> PSF widths up and its
/// residual: the nebula's and the sky's large-scale shape, where no star survives.</para>
/// <para><b>What it draws anew under them</b> (D1's read, "the real sky is noise where it is smooth, and turbulent where it is
/// not"). Per replaced scale and channel, the plate's own local signal above its noise (<see cref="Amplitude"/>, read with
/// the plate's sources masked out) sets the texture's strength there: none on a smooth sky, where the scales are the
/// master's noise and nothing else, and as much as the plate had on a nebula. The texture's shape is one log-normal field of
/// power-law index <see cref="TextureIndex"/> a cell, shared by the channels as a nebula's shape is: emission and dust are
/// turbulent, and a log-normal brightness is what turbulence gives them. The noise is not drawn here: the exporter adds the
/// master's own, in its shape, as it does to an injected star.</para>
/// <para><b>The knots it adds (D3).</b> Compact structure that is not the PSF: round ones 1.6 to 4 times its width, elongated
/// ones 2.5 to 5 to one. Every star in a frame shares its PSF, and a knot does not, which is the cue a remover must learn and a
/// label no real plate can give: the knots are in the target, so the net is taught to keep them. With
/// <see cref="BrightKnotsWide"/> a knot under <see cref="BrightKnotMinWidths"/> PSF widths across peaks under
/// <see cref="BrightKnotSigma"/>, so nothing bright and compact is kept that a bright star could be taken for (R2d's knots
/// test: arm B, taught to keep knots up to 200 sigma at 1.6 widths, left bright stars' cores in).</para>
/// </remarks>
public sealed class SyntheticBackground
{
    /// <summary>The plate's starlet scales are kept from this many PSF widths up.</summary>
    public const double KeepFromFwhm = 4.0;

    /// <summary>The starlet scales the plate is read in: 1 to 32 px.</summary>
    public const int ScaleCount = 6;

    /// <summary>The texture's power-law index: D1 read 3.04 on the textured sky and 3.34 on the strongly textured.</summary>
    public const double TextureIndex = 3.1;

    /// <summary>The log-normal's width: a Gaussian field <c>g</c> becomes <c>exp(s g)</c>, emission's long bright tail.</summary>
    public const double LogNormalSigma = 0.8;

    /// <summary>
    /// The grid every texture is drawn on, at least, and the coarsest wavelength its Gaussian field keeps, in pixels (#1400,
    /// F1). The field's power falls as <c>k^-TextureIndex</c>, so its whole spread is set by its coarsest modes, and a
    /// width taken against that spread on a larger grid left the fine scales weaker (as <c>n^-0.55</c>): the same
    /// <see cref="LogNormalSigma"/> was a smoother texture in S3's 384 px cells (a 1,024 px grid) and a far rougher one
    /// in S4's small fills (64 px) than in the export's 256 px cells. Those always drew on 512 px and are kept exactly;
    /// every other size now draws on at least 512 px, and a larger grid's modes coarser than 512 px are taken out before
    /// the field is normalised, so a width means the export's texture at every size.
    /// </summary>
    public const int TextureGridPx = 512;

    /// <summary>The knots a cell holds, on average (Poisson).</summary>
    public const double KnotsPerCell = 3.0;

    /// <summary>The cell <see cref="KnotsPerCell"/> is a mean over, its side in pixels: the exporter's. A cut of another size
    /// asked for knots by area (<see cref="Cell"/>'s <c>knotsByArea</c>) holds <see cref="KnotsPerCell"/> per such cell.</summary>
    public const int KnotCellPx = 256;

    /// <summary>The faintest and brightest knot's peak, in the cell's noise sigma.</summary>
    public const double KnotMinSigma = 5.0, KnotMaxSigma = 200.0;

    /// <summary>With <see cref="BrightKnotsWide"/>, a knot whose narrowest width is under <see cref="BrightKnotMinWidths"/>
    /// PSF widths peaks under this many noise sigma.</summary>
    public const double BrightKnotSigma = 20.0, BrightKnotMinWidths = 2.5;

    /// <summary>The oriented fields a <see cref="Steering"/> texture is blended from, their directions spread over 180 degrees.</summary>
    public const int SteerDirections = 8;

    /// <summary>
    /// R2e's S2 (docs/plans/star-remover-training.md, "S2: generate it"): the texture drawn along the plate's own coarse
    /// orientation, where S1 found the real sky's fine structure running along its coarse contours. Each oriented field passes
    /// the frequencies within <c>cos^(2 Exponent)</c> of its direction; <see cref="Strength"/> is the share of the texture's
    /// variance that follows the orientation where the coarse structure is fully coherent, scaled by the local coherence
    /// everywhere else. <see cref="Wander"/> (radians) turns the orientation drawn along away from the coarse one by a smooth
    /// random angle of that spread, correlated over the coarse window: S3 found the real sky's fine structure more one-way
    /// than a weak steer makes it and less tied to the coarse contours than a strong one. <see cref="Fine"/> (S2b) steers by
    /// the plate's OWN replaced scales where they hold signal: their orientation, and a steered share of <see cref="Fine"/>
    /// times their coherence, blended toward the coarse steer by how much of their energy is signal (S3 on M45: a
    /// reflection nebula's striations are far more one-way than an emission nebula's clumps, which one global steer cannot
    /// serve both).
    /// </summary>
    public readonly record struct Steering(double Strength, double Exponent, double Wander = 0, double Fine = 0);

    /// <summary>
    /// A background whose plate is kept only from <see cref="KeepFromScale"/> (2^j px) up, where a star's fill does not
    /// reach, with the texture drawn only at the replaced scales from <see cref="TextureFromScale"/> up. The texture's
    /// strength at each of those scales is the plate's own over one REGION (the place a scene is drawn from): the RMS of
    /// that starlet band over the region's pixels away from the plate's sources, with the master's noise in that band
    /// (<see cref="NoiseBandRms"/>, per channel and scale) taken out in quadrature; over the region it follows the first kept
    /// scale's local RMS, normalised to one there. The plate kept below <see cref="KeepFromScale"/>, or a texture drawn to its
    /// LOCAL amplitude, carried the plate builder's fills as cells (the synthetic LMC clusters, 2026-10-20). The texture's
    /// log-normal width is <see cref="LogNormalWidth"/> (0 a Gaussian field: the owner read 0.8's clumps as oversharpened). A
    /// <see cref="Steering"/> is read off the kept scales only (its <see cref="Steering.Fine"/> is not used).
    /// </summary>
    public readonly record struct LargeScale(int KeepFromScale, int TextureFromScale, int RegionX0, int RegionY0, int RegionSize,
        double[][] NoiseBandRms, double LogNormalWidth = 0.0);

    // The plate's coarse orientation (the structure tensor of its kept scales' luminance, SkyTexture's own), per frame pixel,
    // and with Steering.Fine its replaced scales' own.
    private sealed record Orientation(float[] Cos2, float[] Sin2, float[] Coherence, FineOrientation? Fine);

    // The replaced scales' structure where they hold signal: its orientation, its coherence with the noise's isotropic share
    // taken out, and the share of its energy that is signal (zero on a noise-only sky).
    private sealed record FineOrientation(float[] Cos2, float[] Sin2, float[] Coherence, float[] Weight);

    /// <summary>The threshold the plate's sources are masked from in the amplitude maps: under the 4 sigma the eval finds the
    /// kept sources at, so a faint star the finder only just misses raises no texture where it was.</summary>
    public const float AmplitudeMaskSigma = 3f;

    /// <summary>The smallest window the local signal is read over, in pixels (a Gaussian's sigma): a faint star's energy
    /// spread thin over it, a nebula's not.</summary>
    public const float AmplitudeWindowPx = 16f;

    /// <summary>The noise's variance is taken out of the local variance times this: a margin, so a sky that is noise and
    /// unresolved faint stars alone reads no texture.</summary>
    public const double NoiseMargin = 1.2;

    private readonly float[][] _coarse;      // [channel][y * width + x]
    private readonly float[][][] _amplitude; // [channel][scale < FirstKept][y * width + x]

    private readonly Orientation? _orientation;

    // With tails from the plate, the log-normal's width per frame pixel (TailsFromPlate); else LogNormalSigma everywhere.
    private readonly float[]? _logNormalWidth;

    /// <summary>The widest log-normal the plate's tails can ask for (its kurtosis grows steeply past it).</summary>
    public const double MaxLogNormalSigma = 1.6;

    private SyntheticBackground(int width, int height, int firstKept, double fwhm, bool brightKnotsWide, bool nebulaKnots, Steering? steering,
        Orientation? orientation, float[]? logNormalWidth, float[][] coarse, float[][][] amplitude)
    {
        BrightKnotsWide = brightKnotsWide;
        NebulaKnots = nebulaKnots;
        Steered = steering;
        _orientation = orientation;
        _logNormalWidth = logNormalWidth;
        Width = width;
        Height = height;
        FirstKept = firstKept;
        Fwhm = fwhm;
        _coarse = coarse;
        _amplitude = amplitude;
    }

    /// <summary>
    /// A level that is a repaired plate itself (#2288, <see cref="PlateSpotRepair"/>), every scale kept: <see cref="Cell"/>
    /// cuts it and draws no texture and no knots, and <see cref="CarriesGrain"/> tells the exporter the level holds the
    /// master's own grain already, so a cell adds noise only for the light drawn onto it.
    /// </summary>
    /// <param name="level">The repaired plate on the exporter's unit scale.</param>
    /// <param name="fwhm">The frame's PSF width in pixels.</param>
    public static SyntheticBackground FromPlate(Image level, double fwhm)
    {
        ArgumentNullException.ThrowIfNull(level);
        var planes = new float[level.ChannelCount][];
        for (var c = 0; c < planes.Length; c++)
        {
            planes[c] = level.GetChannelSpan(c).ToArray();
        }
        return new SyntheticBackground(level.Width, level.Height, firstKept: 0, fwhm, brightKnotsWide: false, nebulaKnots: false,
            steering: null, orientation: null, logNormalWidth: null, planes, amplitude: [])
        {
            CarriesGrain = true,
        };
    }

    /// <summary>Whether the level is a plate with its own grain (<see cref="FromPlate"/>): nothing is redrawn, and a cell's
    /// noise is only what the light drawn onto it adds.</summary>
    public bool CarriesGrain { get; private init; }

    /// <summary>Whether a knot under <see cref="BrightKnotMinWidths"/> PSF widths across peaks under
    /// <see cref="BrightKnotSigma"/> (only the wide knots reach <see cref="KnotMaxSigma"/>).</summary>
    public bool BrightKnotsWide { get; }

    /// <summary>
    /// R2e's knots drawn as a nebula's (S3: D3's knots, three a cell at 5 to 200 noise sigma wherever the cell lay, added
    /// more tail than the real sky holds, and on M45 read as pink trails). A knot falls where the plate's own fine scales
    /// hold signal, in proportion to it (none on a noise-only sky); it peaks <see cref="NebulaKnotMin"/> to
    /// <see cref="NebulaKnotMax"/> times that signal's RMS, channel by channel, so it takes the nebula's colour there; and
    /// an elongated one lies along the local contour where the generator holds an orientation (a steer).
    /// </summary>
    public bool NebulaKnots { get; }

    /// <summary>A nebula knot's peak, as a multiple of the local fine-scale signal's RMS: a log-uniform draw between these.</summary>
    public const double NebulaKnotMin = 2.0, NebulaKnotMax = 8.0;

    /// <summary>The texture's steering, or null for the isotropic texture R2d's arm B was taught on.</summary>
    public Steering? Steered { get; }

    /// <summary>
    /// Whether the texture's tails follow the plate's own (S3's read of the tails): the log-normal's width set per pixel from
    /// the kurtosis the plate's replaced scales hold above their noise, and each drawn scale held to unit LOCAL RMS so the
    /// amplitude maps still set its strength where the width varies. Without it the width is <see cref="LogNormalSigma"/>
    /// everywhere and the scales are held to unit RMS over the cell, as R2d's arm B was drawn.
    /// </summary>
    public bool TailsFromPlate => _logNormalWidth is not null;

    /// <summary>The log-normal's width at a frame pixel.</summary>
    public double LogNormalWidthAt(int x, int y) => _logNormalWidth is { } w ? w[(y * Width) + x] : LogNormalSigma;

    /// <summary>The frame's width.</summary>
    public int Width { get; }

    /// <summary>The frame's height.</summary>
    public int Height { get; }

    /// <summary>The first starlet scale kept from the plate (2^FirstKept px); the finer ones are drawn anew.</summary>
    public int FirstKept { get; }

    /// <summary>The PSF width the scales were set from, in pixels.</summary>
    public double Fwhm { get; }

    /// <summary>The channels.</summary>
    public int Channels => _coarse.Length;

    /// <summary>The plate's kept part in <paramref name="channel"/>, the whole frame row-major: what every cell holds under its
    /// texture, so a nucleus's light the cell lacks is the master less this (<see cref="GalaxyNuclei"/>, #1658).</summary>
    public ReadOnlyMemory<float> CoarsePlane(int channel) => _coarse[channel];

    /// <summary>The first starlet scale index kept for a PSF of <paramref name="fwhm"/> pixels: the smallest whose
    /// 2^j px reaches <see cref="KeepFromFwhm"/> widths.</summary>
    public static int FirstKeptScale(double fwhm) => Math.Clamp((int)Math.Ceiling(Math.Log2(KeepFromFwhm * Math.Max(0.5, fwhm))), 1, ScaleCount);

    /// <summary>S2b's read of the plate's own replaced scales at a pixel (zeros without a fine steer): the share of their
    /// energy that is signal, the signal's coherence, and its doubled-angle cosine.</summary>
    internal (float Weight, float Coherence, float Cos2) FineAt(int x, int y)
        => _orientation?.Fine is { } fine ? (fine.Weight[(y * Width) + x], fine.Coherence[(y * Width) + x], fine.Cos2[(y * Width) + x]) : default;

    /// <summary>The plate's local signal above its noise at replaced scale <paramref name="scale"/>, channel
    /// <paramref name="channel"/>, at a pixel.</summary>
    public float Amplitude(int channel, int scale, int x, int y) => _amplitude[channel][scale][(y * Width) + x];

    /// <summary>
    /// Reads <paramref name="unitPlate"/> (a plate on its master's unit scale) once per session: its coarse part, and per
    /// replaced scale and channel the local signal above the noise, with the plate's own sources (found as the builder finds
    /// them, <see cref="PlateSources.DefaultThresholdSigma"/>) and the canvas ring <paramref name="absent"/> left out.
    /// <paramref name="brightKnotsWide"/> keeps a compact knot faint (<see cref="BrightKnotsWide"/>); a
    /// <paramref name="steering"/> draws the texture along the plate's coarse orientation (<see cref="Steering"/>);
    /// <paramref name="tailsFromPlate"/> sets its tails from the plate's own (<see cref="TailsFromPlate"/>);
    /// <paramref name="nebulaKnots"/> draws the knots as a nebula's (<see cref="NebulaKnots"/>); a
    /// <paramref name="largeScale"/> drives it from the plate's large scales alone (<see cref="LargeScale"/>);
    /// <paramref name="elongatedKnots"/> draws the knots mostly elongated (<see cref="ElongatedKnots"/>).
    /// </summary>
    public static SyntheticBackground Build(Image unitPlate, BitMatrix? absent, double fwhm, bool brightKnotsWide = false, Steering? steering = null,
        bool tailsFromPlate = false, bool nebulaKnots = false, LargeScale? largeScale = null, bool elongatedKnots = false)
    {
        var (channels, width, height) = unitPlate.Shape;
        var n = width * height;
        var firstKept = largeScale is { } large ? Math.Clamp(large.KeepFromScale, 1, ScaleCount) : FirstKeptScale(fwhm);
        if (largeScale is not null && steering is { } steer)
        {
            steering = steer with { Fine = 0 };
        }

        var luminance = new float[n];
        for (var c = 0; c < channels; c++)
        {
            var plane = unitPlate.GetChannelSpan(c);
            for (var i = 0; i < n; i++)
            {
                luminance[i] += plane[i] / channels;
            }
        }
        var (sources, _) = PointSourceFinder.Find(luminance, width, height, absent, fwhm, AmplitudeMaskSigma);
        float[] Clean(float minSignificance)
        {
            var mask = new float[n];
            for (var i = 0; i < n; i++)
            {
                mask[i] = absent is { } a && a[i / width, i % width] ? 0f : 1f;
            }
            var reach = 2.0 * fwhm;
            var r = (int)Math.Ceiling(reach);
            foreach (var s in sources)
            {
                if (s.Significance < minSignificance)
                {
                    continue;
                }
                var cx = (int)Math.Round(s.X);
                var cy = (int)Math.Round(s.Y);
                for (var y = Math.Max(0, cy - r); y <= Math.Min(height - 1, cy + r); y++)
                {
                    for (var x = Math.Max(0, cx - r); x <= Math.Min(width - 1, cx + r); x++)
                    {
                        if (((x - s.X) * (x - s.X)) + ((y - s.Y) * (y - s.Y)) <= reach * reach)
                        {
                            mask[(y * width) + x] = 0f;
                        }
                    }
                }
            }
            return mask;
        }
        var clean = Clean(float.NegativeInfinity);

        var coarse = new float[channels][];
        var amplitude = new float[channels][][];
        var regionRms = new double[channels][];
        for (var c = 0; c < channels; c++)
        {
            var plane = unitPlate.GetChannelSpan(c).ToArray();
            var finite = plane.Where(float.IsFinite).ToArray();
            var fill = finite.Length > 0 ? StatisticsHelper.NthSmallest(finite.AsSpan(), finite.Length / 2) : 0f;
            for (var i = 0; i < n; i++)
            {
                if (!float.IsFinite(plane[i]))
                {
                    plane[i] = fill;
                }
            }
            // Driven by the large scales, the plate is read one scale past the first kept one.
            var scales = largeScale is null ? ScaleCount : Math.Max(ScaleCount, firstKept + 1);
            var decomposition = ATrousWaveletTransform.Decompose(plane, width, height, scales);
            var keep = decomposition.Residual.ToArray();
            for (var j = firstKept; j < scales; j++)
            {
                var detail = decomposition.Detail(j);
                for (var i = 0; i < n; i++)
                {
                    keep[i] += detail[i];
                }
            }
            coarse[c] = keep;

            amplitude[c] = new float[firstKept][];
            if (largeScale is { } driven)
            {
                // Per replaced scale from the texture's floor up, the region's own local RMS (noise out in quadrature) sets HOW
                // MUCH texture there is, as a distribution over the region's pixels away from the plate's sources; the first
                // kept scale's local RMS sets WHERE: each pixel takes the quantile of the first that its rank in the second
                // is. The plate's fine scales give only a distribution, never a map, so its fills cannot print a pattern, and
                // the texture spreads over the region as evenly as the plate's own does (followed directly, the 64 px
                // structure's local RMS was far more uneven: on the Tarantula plate 0.17 / 0.27 / 0.98 noise at its 10th, 50th
                // and 90th percentile against 0.22 / 0.34 / 0.69 at 16 px).
                var (x0, y0) = (Math.Clamp(driven.RegionX0, 0, width - 1), Math.Clamp(driven.RegionY0, 0, height - 1));
                var (x1, y1) = (Math.Min(width, x0 + driven.RegionSize), Math.Min(height, y0 + driven.RegionSize));
                bool InRegion(int i) => i % width >= x0 && i % width < x1 && i / width >= y0 && i / width < y1 && clean[i] > 0f;
                var kept = SignalAmplitude(decomposition.Detail(firstKept), clean, width, height, firstKept, subtractNoise: false);
                var keptSorted = RegionSorted(kept, InRegion, n);
                regionRms[c] = new double[firstKept];
                for (var j = 0; j < firstKept; j++)
                {
                    var a = new float[n];
                    if (j >= driven.TextureFromScale && keptSorted.Length > 0)
                    {
                        var noise = c < driven.NoiseBandRms.Length && j < driven.NoiseBandRms[c].Length ? driven.NoiseBandRms[c][j] : 0.0;
                        var local = SignalAmplitude(decomposition.Detail(j), clean, width, height, j, subtractNoise: false);
                        for (var i = 0; i < n; i++)
                        {
                            local[i] = (float)Math.Sqrt(Math.Max(0.0, ((double)local[i] * local[i]) - (noise * noise)));
                        }
                        var wanted = RegionSorted(local, InRegion, n);
                        var square = 0.0;
                        foreach (var v in wanted)
                        {
                            square += (double)v * v;
                        }
                        regionRms[c][j] = Math.Sqrt(square / wanted.Length);
                        for (var i = 0; i < n; i++)
                        {
                            a[i] = QuantileAt(wanted, RankIn(keptSorted, kept[i]));
                        }
                    }
                    amplitude[c][j] = a;
                }
                continue;
            }
            var noiseRamp = NoiseVarianceRamp(keep, clean, unitPlate.Pedestal);
            for (var j = 0; j < firstKept; j++)
            {
                amplitude[c][j] = SignalAmplitude(decomposition.Detail(j), clean, width, height, j, noiseRamp: noiseRamp);
            }
        }
        Orientation? orientation = null;
        if (steering is not null)
        {
            // Read as S1 reads the coarse structure: the kept scales and the residual, over a window twice the first kept scale.
            var luminanceCoarse = new float[n];
            for (var c = 0; c < channels; c++)
            {
                for (var i = 0; i < n; i++)
                {
                    luminanceCoarse[i] += coarse[c][i] / channels;
                }
            }
            var (coherence, cos2, sin2, _) = SkyTexture.StructureTensor(luminanceCoarse, width, height,
                (float)(SkyTexture.TensorWindowScales * (1 << firstKept)));
            orientation = new Orientation(cos2, sin2, coherence,
                steering.Value.Fine > 0 ? FineStructure(luminance, clean, width, height, firstKept) : null);
        }
        // The tails are read clear of the sources S1's measure masks (4 sigma), not the amplitude maps' 3: S3 judges the
        // texture through that measure, and masked from 3 sigma the read lost the clumps' cores and drew the texture too
        // smooth (eta Carinae's textured sky read kurtosis 1.5 to 2.5 against the plate's 3.1 to 3.8).
        var logNormalWidth = tailsFromPlate
            ? LogNormalWidthFromTails(luminance, Clean(PlateSources.DefaultThresholdSigma), width, height, firstKept)
            : null;
        return new SyntheticBackground(width, height, firstKept, fwhm, brightKnotsWide, nebulaKnots, steering, orientation, logNormalWidth, coarse, amplitude)
        {
            LargeScaleRegionRms = largeScale is null ? [] : [.. regionRms.Select(static r => r.ToImmutableArray())],
            TextureWidth = largeScale is { } texture ? texture.LogNormalWidth : LogNormalSigma,
            ElongatedKnots = elongatedKnots,
        };
    }

    // A map's values over a region, sorted.
    private static float[] RegionSorted(float[] map, Func<int, bool> inRegion, int n)
    {
        var values = new List<float>();
        for (var i = 0; i < n; i++)
        {
            if (inRegion(i))
            {
                values.Add(map[i]);
            }
        }
        var sorted = values.ToArray();
        Array.Sort(sorted);
        return sorted;
    }

    // A value's rank among sorted values, 0 to 1 (the share below it).
    private static double RankIn(float[] sorted, float value)
    {
        var at = Array.BinarySearch(sorted, value);
        var index = at >= 0 ? at : ~at;
        return sorted.Length > 1 ? Math.Clamp((double)index / (sorted.Length - 1), 0.0, 1.0) : 0.5;
    }

    // The quantile of sorted values at a rank 0 to 1, linear between neighbours.
    private static float QuantileAt(float[] sorted, double rank)
    {
        var at = rank * (sorted.Length - 1);
        var lo = (int)Math.Floor(at);
        var hi = Math.Min(sorted.Length - 1, lo + 1);
        return (float)(sorted[lo] + ((sorted[hi] - sorted[lo]) * (at - lo)));
    }

    /// <summary>With a <see cref="LargeScale"/>, per channel and replaced scale the texture's RMS over its region (the plate's,
    /// noise out in quadrature; 0 below the texture's floor). Empty otherwise.</summary>
    public ImmutableArray<ImmutableArray<double>> LargeScaleRegionRms { get; private init; } = [];

    /// <summary>The log-normal width the texture is drawn at where it does not follow the plate's tails: 0 for a Gaussian
    /// field.</summary>
    public double TextureWidth { get; private init; } = LogNormalSigma;

    /// <summary>
    /// Whether the knots are mostly elongated (the synthetic clusters' rule, the owner, 2026-10-21): a knot is elongated,
    /// 2.5 to 5 to one, but for a <see cref="RoundKnotShare"/> drawn round, and a round one is at least
    /// <see cref="RoundKnotMinWidths"/> PSF widths across and peaks under <see cref="BrightKnotSigma"/>. Half of D3's knots
    /// were round from 1.6 PSF widths, which a remover cannot tell from a star by shape, and in a crowded cluster's starless
    /// truth 13 of 15 read star-like by the gate's width test.
    /// </summary>
    public bool ElongatedKnots { get; private init; }

    /// <summary>With <see cref="ElongatedKnots"/>, the share of the knots drawn round.</summary>
    public const double RoundKnotShare = 0.2;

    /// <summary>With <see cref="ElongatedKnots"/>, a round knot's least width, in PSF widths (it is drawn 4 to 6 across).</summary>
    public const double RoundKnotMinWidths = 4.0;

    // S2b: the structure tensor of the luminance's replaced scales from 2 px up (1 px is the master's noise on every class,
    // S1), each scale's gradients over the clean pixels only (sources and the ring out, as the amplitude maps read them),
    // smoothed over AmplitudeWindowPx or the first kept scale, whichever is wider, and divided by that scale's own noise level
    // (the clean pixels' 20th percentile of its smoothed trace: smoothed, a noise-only sky's trace barely spreads, and a low
    // quantile holds while a fifth of the frame is that sky, where a median falls on a nebula filling half of it), so every
    // scale counts in noise units. Noise adds the
    // same to both eigenvalues and nothing to their difference, so the signal's coherence is the spread over the trace less
    // the scales' count. The weight the plate's own structure takes is its signal against the noise: the trace less
    // NoiseMargin times the count, over the count, so it is one where the signal's energy matches the noise of the scales
    // read and zero on a noise-only sky. A share of the total was not: a gradient lifts the noise, and stripes clear to the
    // eye (1.5 sigma a pixel) took 0.39 of it, which left the coarse orientation steering them.
    //
    // A pixel that is not a number INSIDE the frame (an island: the ring is absent and already out of clean) is filled with
    // the luminance's median and taken out of clean here, as the channels' own planes are filled before they are read. Read
    // raw, it made every scale's detail NaN across that scale's kernel and the smoothed tensor NaN across the window, so the
    // weight was NaN for tens of pixels round it and an elongated nebula knot laid along that orientation was drawn as a
    // square of NaN (#2276).
    private static FineOrientation FineStructure(float[] luminance, float[] clean, int width, int height, int firstKept)
    {
        var n = width * height;
        if (Array.Exists(luminance, static v => !float.IsFinite(v)))
        {
            var finite = luminance.Where(float.IsFinite).ToArray();
            var fill = finite.Length > 0 ? StatisticsHelper.NthSmallest(finite.AsSpan(), finite.Length / 2) : 0f;
            var filled = new float[n];
            var cleanHere = new float[n];
            for (var i = 0; i < n; i++)
            {
                var known = float.IsFinite(luminance[i]);
                filled[i] = known ? luminance[i] : fill;
                cleanHere[i] = known ? clean[i] : 0f;
            }
            (luminance, clean) = (filled, cleanHere);
        }
        var sigma = Math.Max(AmplitudeWindowPx, 1 << firstKept);
        var weight = Image.SeparableGaussianBlur(clean, width, height, sigma);
        var decomposition = ATrousWaveletTransform.Decompose(luminance, width, height, firstKept);
        var sxx = new float[n];
        var syy = new float[n];
        var sxy = new float[n];
        var scales = 0;
        var trace = new float[n];
        var sample = new float[n];
        for (var j = 1; j < firstKept; j++)
        {
            var detail = decomposition.Detail(j);
            var jxx = new float[n];
            var jyy = new float[n];
            var jxy = new float[n];
            for (var y = 0; y < height; y++)
            {
                var up = Math.Max(0, y - 1);
                var down = Math.Min(height - 1, y + 1);
                for (var x = 0; x < width; x++)
                {
                    var i = (y * width) + x;
                    var left = Math.Max(0, x - 1);
                    var right = Math.Min(width - 1, x + 1);
                    // A gradient is clean only where its every tap is.
                    var w = clean[i] * clean[(y * width) + left] * clean[(y * width) + right] * clean[(up * width) + x] * clean[(down * width) + x];
                    var gx = (detail[(y * width) + right] - detail[(y * width) + left]) / (right - left);
                    var gy = (detail[(down * width) + x] - detail[(up * width) + x]) / (down - up);
                    jxx[i] = w * gx * gx;
                    jyy[i] = w * gy * gy;
                    jxy[i] = w * gx * gy;
                }
            }
            jxx = Image.SeparableGaussianBlur(jxx, width, height, sigma);
            jyy = Image.SeparableGaussianBlur(jyy, width, height, sigma);
            jxy = Image.SeparableGaussianBlur(jxy, width, height, sigma);
            var count = 0;
            for (var i = 0; i < n; i++)
            {
                var norm = weight[i] > 0.05f ? 1f / weight[i] : 0f;
                jxx[i] *= norm;
                jyy[i] *= norm;
                jxy[i] *= norm;
                trace[i] = jxx[i] + jyy[i];
                if (clean[i] > 0f && norm > 0f)
                {
                    sample[count++] = trace[i];
                }
            }
            var noise = count > 0 ? StatisticsHelper.NthSmallest(sample.AsSpan(0, count), count / 5) : 0f;
            if (noise <= 0f)
            {
                continue;
            }
            for (var i = 0; i < n; i++)
            {
                sxx[i] += jxx[i] / noise;
                syy[i] += jyy[i] / noise;
                sxy[i] += jxy[i] / noise;
            }
            scales++;
        }

        var cos2 = new float[n];
        var sin2 = new float[n];
        var coherence = new float[n];
        var share = new float[n];
        for (var i = 0; i < n; i++)
        {
            var t = sxx[i] + syy[i];
            var d = sxx[i] - syy[i];
            var spread = MathF.Sqrt((d * d) + (4f * sxy[i] * sxy[i]));
            var signal = t - scales;
            cos2[i] = spread > 0f ? d / spread : 0f;
            sin2[i] = spread > 0f ? 2f * sxy[i] / spread : 0f;
            coherence[i] = signal > 0f ? Math.Clamp(spread / signal, 0f, 1f) : 0f;
            share[i] = scales > 0 ? Math.Clamp((t - ((float)NoiseMargin * scales)) / scales, 0f, 1f) : 0f;
        }
        return new FineOrientation(cos2, sin2, coherence, share);
    }

    // The tails (TailsFromPlate): per replaced scale from 2 px up, the luminance's local second and fourth moments over the
    // clean pixels, smoothed as the amplitude maps are, with the noise's share taken out (Gaussian noise of variance N under a
    // signal of variance S adds 6 S N + 3 N^2 to the fourth moment), give the signal's own excess kurtosis wherever the
    // signal is at least the noise. Weighted by the signal over the scales and smoothed, it becomes the log-normal width whose
    // texture reads that kurtosis on those scales (TailTable); LogNormalSigma where no scale holds signal enough to read.
    private static float[] LogNormalWidthFromTails(float[] luminance, float[] clean, int width, int height, int firstKept)
    {
        var (kurtosis, scales) = SignalKurtosis(luminance, clean, width, height, firstKept);
        var table = TailTable.Value;
        var widths = new float[kurtosis.Length];
        for (var i = 0; i < widths.Length; i++)
        {
            widths[i] = (float)(float.IsNaN(kurtosis[i]) ? LogNormalSigma : WidthForKurtosis(kurtosis[i], scales, table));
        }
        return Image.SeparableGaussianBlur(widths, width, height, 2 * AmplitudeWindowPx);
    }

    // The signal's excess kurtosis per pixel over the replaced scales from 2 px up, weighted by the signal (NaN where no scale
    // holds signal enough to read), and the scales read.
    internal static (float[] Kurtosis, int[] Scales) SignalKurtosis(float[] luminance, float[] clean, int width, int height, int firstKept)
    {
        var n = width * height;
        var decomposition = ATrousWaveletTransform.Decompose(luminance, width, height, firstKept);
        var sumK = new float[n];
        var sumS = new float[n];
        var sample = new float[n];
        var scales = Enumerable.Range(1, Math.Max(0, firstKept - 1)).ToArray();
        foreach (var j in scales)
        {
            var detail = decomposition.Detail(j);
            var count = 0;
            for (var i = 0; i < n; i++)
            {
                if (clean[i] > 0f)
                {
                    sample[count++] = detail[i];
                }
            }
            if (count == 0)
            {
                continue;
            }
            var span = sample.AsSpan(0, count);
            var median = StatisticsHelper.NthSmallest(span, count / 2);
            for (var i = 0; i < count; i++)
            {
                span[i] = Math.Abs(span[i] - median);
            }
            var robust = 1.4826 * StatisticsHelper.NthSmallest(span, count / 2);
            var noise = robust * robust;

            var sigma = Math.Max(AmplitudeWindowPx, 2f * (1 << j));
            var d2 = new float[n];
            var d4 = new float[n];
            for (var i = 0; i < n; i++)
            {
                var v = clean[i] * detail[i] * detail[i];
                d2[i] = v;
                d4[i] = v * detail[i] * detail[i];
            }
            var weight = Image.SeparableGaussianBlur(clean, width, height, sigma);
            d2 = Image.SeparableGaussianBlur(d2, width, height, sigma);
            d4 = Image.SeparableGaussianBlur(d4, width, height, sigma);
            for (var i = 0; i < n; i++)
            {
                if (weight[i] <= 0.05f)
                {
                    continue;
                }
                var m2 = (double)d2[i] / weight[i];
                var m4 = (double)d4[i] / weight[i];
                var s = m2 - noise;
                if (s < noise)
                {
                    continue;
                }
                var kurtosis = ((m4 - (6 * s * noise) - (3 * noise * noise)) / (s * s)) - 3;
                sumK[i] += (float)(s * kurtosis);
                sumS[i] += (float)s;
            }
        }

        var kurtosisMap = new float[n];
        for (var i = 0; i < n; i++)
        {
            kurtosisMap[i] = sumS[i] > 0f ? sumK[i] / sumS[i] : float.NaN;
        }
        return (kurtosisMap, scales);
    }

    /// <summary>The texture's excess kurtosis per starlet scale at each tabled log-normal width (0 to
    /// <see cref="MaxLogNormalSigma"/> in steps of 0.1).</summary>
    internal static double[][] TailTableForTests => TailTable.Value;

    // The log-normal widths TailTable is read at: 0 to MaxLogNormalSigma in steps of TailTableStep.
    private const double TailTableStep = 0.1;

    // Per starlet scale, the texture's LOCAL excess kurtosis at each width, read as SignalKurtosis reads a plate's: the
    // coefficients' second and fourth moments smoothed over the same window, a kurtosis per pixel, averaged with the local
    // variance as its weight. One field of TextureIndex (a fixed seed), exp(width g), read inside a margin; width zero is
    // the Gaussian limit. A whole-field kurtosis was the first form, and it was not this: the log-normal's envelope swings
    // through its whole range over a field (17 at width 0.8, 72 at 1.2) and barely over a window, where a plate is read,
    // so every plate mapped to a width near zero. The amplitude maps draw the envelope.
    private static readonly Lazy<double[][]> TailTable = new(static () =>
    {
        // On the grid every texture is drawn on, whose whole spread is the band TextureScales normalises over.
        const int size = TextureGridPx;
        const int margin = 48;
        var field = PowerLawField(size, TextureIndex, new Random(1));
        var mean = field.Average();
        var sd = Math.Sqrt(field.Sum(v => (v - mean) * (v - mean)) / field.Length);
        var steps = (int)Math.Round(MaxLogNormalSigma / TailTableStep) + 1;
        var table = new double[ScaleCount][];
        for (var j = 0; j < ScaleCount; j++)
        {
            table[j] = new double[steps];
        }
        for (var k = 1; k < steps; k++)
        {
            var w = k * TailTableStep;
            var logNormal = new float[field.Length];
            for (var i = 0; i < field.Length; i++)
            {
                logNormal[i] = (float)Math.Exp(w * (field[i] - mean) / sd);
            }
            var decomposition = ATrousWaveletTransform.Decompose(logNormal, size, size, ScaleCount);
            for (var j = 0; j < ScaleCount; j++)
            {
                var detail = decomposition.Detail(j);
                var d2 = new float[detail.Length];
                var d4 = new float[detail.Length];
                for (var i = 0; i < detail.Length; i++)
                {
                    d2[i] = detail[i] * detail[i];
                    d4[i] = d2[i] * d2[i];
                }
                var sigma = Math.Max(AmplitudeWindowPx, 2f * (1 << j));
                d2 = Image.SeparableGaussianBlur(d2, size, size, sigma);
                d4 = Image.SeparableGaussianBlur(d4, size, size, sigma);
                double sumK = 0, sumW = 0;
                for (var y = margin; y < size - margin; y++)
                {
                    for (var x = margin; x < size - margin; x++)
                    {
                        var i = (y * size) + x;
                        if (d2[i] > 0f)
                        {
                            sumK += d2[i] * ((d4[i] / ((double)d2[i] * d2[i])) - 3);
                            sumW += d2[i];
                        }
                    }
                }
                table[j][k] = sumW > 0 ? sumK / sumW : 0;
            }
        }
        return table;
    });

    // The width whose texture's kurtosis, averaged over the scales read, is the one asked for: linear between the table's
    // widths, clamped to its range.
    private static double WidthForKurtosis(double kurtosis, int[] scales, double[][] table)
    {
        double Mean(int k) => scales.Length == 0 ? 0 : scales.Average(j => table[j][k]);
        var steps = table[0].Length;
        if (kurtosis <= Mean(0))
        {
            return 0;
        }
        for (var k = 1; k < steps; k++)
        {
            var (lo, hi) = (Mean(k - 1), Mean(k));
            if (kurtosis <= hi)
            {
                return TailTableStep * ((k - 1) + (hi > lo ? (kurtosis - lo) / (hi - lo) : 0));
            }
        }
        return MaxLogNormalSigma;
    }

    // The local RMS of a detail plane over the clean pixels, smoothed at twice the scale or AmplitudeWindowPx, less its noise
    // (the clean pixels' robust variance, which a smooth sky dominates, with NoiseMargin), floored at zero: the signal the
    // plate has at that scale there. Without subtractNoise the local RMS itself.
    // With a noiseRamp (#1786, NoiseVarianceRamp) the noise is the master's: its variance is the sky's times the ramp at the
    // pixel, so the sky's is read as detail over the ramp's root and the local variance is taken out against the ramp's own
    // smoothed value, not one number for the whole plate.
    private static float[] SignalAmplitude(ReadOnlySpan<float> detail, float[] clean, int width, int height, int scale, bool subtractNoise = true,
        float[]? noiseRamp = null)
    {
        var n = detail.Length;
        var energy = new float[n];
        var sample = new float[n];
        var count = 0;
        for (var i = 0; i < n; i++)
        {
            energy[i] = clean[i] * detail[i] * detail[i];
            if (subtractNoise && clean[i] > 0f)
            {
                sample[count++] = noiseRamp is null ? detail[i] : detail[i] / MathF.Sqrt(noiseRamp[i]);
            }
        }
        var noiseVariance = 0.0;
        if (count > 0)
        {
            var span = sample.AsSpan(0, count);
            var median = StatisticsHelper.NthSmallest(span, count / 2);
            for (var i = 0; i < count; i++)
            {
                span[i] = Math.Abs(span[i] - median);
            }
            var robust = 1.4826 * StatisticsHelper.NthSmallest(span, count / 2);
            noiseVariance = robust * robust;
        }
        var sigma = Math.Max(AmplitudeWindowPx, 2f * (1 << scale));
        var local = Image.SeparableGaussianBlur(energy, width, height, sigma);
        var weight = Image.SeparableGaussianBlur(clean, width, height, sigma);
        float[]? rampEnergy = null;
        if (noiseRamp is not null)
        {
            var weighted = new float[n];
            for (var i = 0; i < n; i++)
            {
                weighted[i] = clean[i] * noiseRamp[i];
            }
            rampEnergy = Image.SeparableGaussianBlur(weighted, width, height, sigma);
        }
        var amplitude = new float[n];
        for (var i = 0; i < n; i++)
        {
            var variance = weight[i] > 0.05f ? local[i] / weight[i] : 0f;
            var noise = rampEnergy is null ? noiseVariance : (weight[i] > 0.05f ? noiseVariance * rampEnergy[i] / weight[i] : 0.0);
            amplitude[i] = (float)Math.Sqrt(Math.Max(0.0, variance - (NoiseMargin * noise)));
        }
        return amplitude;
    }

    /// <summary>
    /// How much noisier than the sky a plate is at each pixel, as a VARIANCE multiple (#1786): the master's shot-noise ramp,
    /// whose variance is linear in the level above the pedestal (<see cref="LinearDegradation.NoiseCalibration.SigmaAt"/>, the
    /// model the exporter draws its noise by), read off the plate's coarse part. The sky is the lower sixth of the clean
    /// pixels' levels above the pedestal. Null for a plate with no level above its pedestal to take it from.
    /// </summary>
    internal static float[]? NoiseVarianceRamp(float[] coarse, float[] clean, double pedestal)
    {
        var above = new List<float>(coarse.Length);
        for (var i = 0; i < coarse.Length; i++)
        {
            if (clean[i] > 0f && float.IsFinite(coarse[i]) && coarse[i] - pedestal > 0)
            {
                above.Add((float)(coarse[i] - pedestal));
            }
        }
        if (above.Count == 0)
        {
            return null;
        }
        var sky = StatisticsHelper.NthSmallest(above.ToArray().AsSpan(), above.Count / 6);
        var ramp = new float[coarse.Length];
        for (var i = 0; i < ramp.Length; i++)
        {
            ramp[i] = (float)Math.Clamp((coarse[i] - pedestal) / sky, LinearDegradation.NoiseCalibration.MinVarianceFraction,
                LinearDegradation.NoiseCalibration.MaxVarianceFactor);
            if (!float.IsFinite(ramp[i]))
            {
                ramp[i] = 1f;
            }
        }
        return ramp;
    }

    /// <summary>
    /// A plate's own pixel noise per channel, from the pixels' differences (<see cref="PointSourceFinder.DifferenceNoise"/>,
    /// the canvas ring <paramref name="absent"/> left out): the sigma a preview's knots are scaled by and its noise drawn at,
    /// where the exporter has the master's calibrated noise instead. NaN for a channel the differences do not fit.
    /// </summary>
    public static double[] PlateNoise(Image unitPlate, BitMatrix? absent)
    {
        var (channels, width, height) = unitPlate.Shape;
        var sigma = new double[channels];
        for (var c = 0; c < channels; c++)
        {
            sigma[c] = PointSourceFinder.DifferenceNoise(unitPlate.GetChannelSpan(c), width, height, absent).PixelSigma;
        }
        return sigma;
    }

    /// <summary>
    /// A preview of what the exporter draws, to set beside the plate it was drawn from: the <paramref name="size"/> px cell
    /// CENTRED on (<paramref name="centreX"/>, <paramref name="centreY"/>), and, when <paramref name="noisy"/>, white noise at
    /// <paramref name="noiseSigma"/> per channel on it. The exporter's noise is the master's own, in its shape; a preview's is
    /// white, so its grain is finer than a demosaiced master's. Without <paramref name="withKnots"/> the texture alone (S3's
    /// read of its tails, which the knots' own would confound; the exporter always draws them). With an
    /// <paramref name="energyInset"/> the texture's energy is matched over the cell less that border only (see
    /// <see cref="Cell"/>).
    /// </summary>
    public float[][] Preview(int centreX, int centreY, int size, ReadOnlySpan<double> noiseSigma, bool noisy, Random random, bool withKnots = true,
        int energyInset = 0)
    {
        var planes = Cell(centreX - (size / 2), centreY - (size / 2), size, noiseSigma, random, out _, withKnots, energyInset);
        if (noisy && !CarriesGrain)
        {
            for (var c = 0; c < planes.Length; c++)
            {
                var sigma = c < noiseSigma.Length ? noiseSigma[c] : noiseSigma[^1];
                for (var i = 0; i < planes[c].Length; i++)
                {
                    planes[c][i] += (float)(sigma * Gaussian(random));
                }
            }
        }
        return planes;
    }

    /// <summary>
    /// The drawn texture alone over the <paramref name="size"/> px cell at (<paramref name="x0"/>, <paramref name="y0"/>),
    /// per channel: the replaced scales' amplitude times the texture, with no coarse part and no knots. What R2e's S4 fill
    /// draws its structure from (<see cref="TexturedHoleFill"/>).
    /// </summary>
    internal float[][] TextureOnly(int x0, int y0, int size, Random random)
    {
        if (CarriesGrain)
        {
            return [.. Enumerable.Range(0, Channels).Select(_ => new float[size * size])];
        }
        var texture = TextureScales(x0, y0, size, random);
        var planes = new float[Channels][];
        for (var c = 0; c < Channels; c++)
        {
            planes[c] = DrawnTexture(c, x0, y0, size, texture);
        }
        return planes;
    }

    /// <summary>One knot a cell holds, in the cell's coordinates, its peak per channel in the plate's units.</summary>
    public readonly record struct Knot(double X, double Y, double SigmaMajorPx, double SigmaMinorPx, double AngleRad, double[] Peak);

    /// <summary>
    /// The noise-free background of the <paramref name="size"/> px cell at (<paramref name="x0"/>, <paramref name="y0"/>):
    /// the plate's coarse part, the texture at the replaced scales, and the knots, each channel's knots peaking at a draw
    /// between <see cref="KnotMinSigma"/> and <see cref="KnotMaxSigma"/> times <paramref name="noiseSigma"/> (the cell's noise
    /// per channel, the plate's units). Pixels outside the frame take the nearest one's. Without <paramref name="withKnots"/>
    /// none are drawn. With an <paramref name="energyInset"/> the texture's energy is matched to the amplitude maps over the
    /// cell less a border that wide only: the part of a wider cut a caller shows (a synthetic cluster scene's tile, drawn
    /// wider for its rotation and matched over the whole cut, put 0.64 of the energy asked into the scene's own 16 px band).
    /// With <paramref name="knotsByArea"/> the knot count is <see cref="KnotsPerCell"/> per <see cref="KnotCellPx"/> px cell of
    /// the cut's area, not per cut: a 1,453 px tile asked per cut held three knots where the exporter's cells put about a
    /// hundred.
    /// </summary>
    public float[][] Cell(int x0, int y0, int size, ReadOnlySpan<double> noiseSigma, Random random, out ImmutableArray<Knot> knots,
        bool withKnots = true, int energyInset = 0, bool knotsByArea = false)
    {
        if (CarriesGrain)
        {
            knots = [];
            return Cut(x0, y0, size);
        }
        var texture = TextureScales(x0, y0, size, random);
        var planes = new float[Channels][];
        for (var c = 0; c < Channels; c++)
        {
            var plane = DrawnTexture(c, x0, y0, size, texture, energyInset);
            for (var y = 0; y < size; y++)
            {
                var fy = Math.Clamp(y0 + y, 0, Height - 1);
                for (var x = 0; x < size; x++)
                {
                    plane[(y * size) + x] += _coarse[c][(fy * Width) + Math.Clamp(x0 + x, 0, Width - 1)];
                }
            }
            planes[c] = plane;
        }
        knots = withKnots ? DrawKnots(planes, x0, y0, size, noiseSigma, random, knotsByArea) : [];
        return planes;
    }

    /// <summary>The kept part over the cut at (<paramref name="x0"/>, <paramref name="y0"/>), clamped at the frame's edge as
    /// <see cref="Cell"/> clamps it.</summary>
    private float[][] Cut(int x0, int y0, int size)
    {
        var planes = new float[Channels][];
        for (var c = 0; c < Channels; c++)
        {
            var plane = new float[size * size];
            for (var y = 0; y < size; y++)
            {
                var fy = Math.Clamp(y0 + y, 0, Height - 1);
                for (var x = 0; x < size; x++)
                {
                    plane[(y * size) + x] = _coarse[c][(fy * Width) + Math.Clamp(x0 + x, 0, Width - 1)];
                }
            }
            planes[c] = plane;
        }
        return planes;
    }

    /// <summary>
    /// The knots <see cref="Cell"/> draws into its <paramref name="planes"/> (each <paramref name="size"/> squared, the cut at
    /// (<paramref name="x0"/>, <paramref name="y0"/>)), added onto what the planes hold: how many, where and how bright, as
    /// <see cref="Cell"/> asks with the same arguments. Its own seam so a test of the count reads it from planes of zeros, where
    /// a whole cell's texture took 99 % of the draw and a mean over 360 draws took 33 to 46 s on a CI runner (#2054).
    /// </summary>
    internal ImmutableArray<Knot> DrawKnots(float[][] planes, int x0, int y0, int size, ReadOnlySpan<double> noiseSigma, Random random,
        bool knotsByArea = false)
    {
        var knotCells = knotsByArea ? (double)size * size / (KnotCellPx * KnotCellPx) : 1.0;
        return NebulaKnots ? AddNebulaKnots(planes, x0, y0, size, noiseSigma, random, knotCells)
            : AddKnots(planes, size, noiseSigma, random, knotCells);
    }

    /// <summary>How many times <see cref="DrawnTexture"/> re-reads the drawn texture and corrects its gains.</summary>
    internal const int EnergyMatchPasses = 3;

    /// <summary>With an energy inset, how many times <see cref="DrawnTexture"/> then corrects each scale's gain locally, over a
    /// window four times the scale.</summary>
    internal const int LocalEnergyPasses = 3;

    /// <summary>The narrowest interior, in pixels, a scale's energy is read over in <see cref="DrawnTexture"/>; a cut with
    /// less inside its kernel's reach leaves that scale's gain alone.</summary>
    internal const int MinEnergyReadPx = 16;

    /// <summary>
    /// Channel <paramref name="c"/>'s drawn texture over the cut: each replaced scale's band times the plate's amplitude
    /// there, with a gain per scale so that the texture READ BACK at that scale holds the plate's energy (#1400). A starlet
    /// band re-decomposed spreads into its neighbours, so bands each at their amplitude, summed, re-read under it, and the
    /// more so the coarser: 0.4 to 0.9 of the plate's on the S3 plates once F2 took out the robust scaling's overshoot,
    /// which had hidden it. Each pass reads the drawn plane's energy per scale against the amplitude's mean square, over the
    /// cut's interior that scale's kernel reaches no edge from, and corrects that scale's gain by their ratio; the last
    /// pass's plane is the draw.
    /// </summary>
    private float[] DrawnTexture(int c, int x0, int y0, int size, float[][] texture, int energyInset = 0)
    {
        var n = size * size;
        var amplitude = new float[FirstKept][];
        for (var j = 0; j < FirstKept; j++)
        {
            var a = new float[n];
            for (var y = 0; y < size; y++)
            {
                var row = Math.Clamp(y0 + y, 0, Height - 1) * Width;
                for (var x = 0; x < size; x++)
                {
                    a[(y * size) + x] = _amplitude[c][j][row + Math.Clamp(x0 + x, 0, Width - 1)];
                }
            }
            amplitude[j] = a;
        }
        var gains = new double[FirstKept];
        Array.Fill(gains, 1.0);
        // With an inset (a caller that shows part of the cut and reads the texture there), the scale's gain is then corrected
        // locally too: a band's read-back takes its neighbours' leakage where THEY are strong, so one gain per scale left the
        // 16 px band at 0.75 of the plate's through the moderate part of a synthetic cluster scene and above it beside the
        // bright nebula.
        var local = energyInset > 0 ? new float[FirstKept][] : null;
        var passes = EnergyMatchPasses + (local is null ? 0 : LocalEnergyPasses);
        var plane = new float[n];
        for (var pass = 0; ; pass++)
        {
            for (var i = 0; i < n; i++)
            {
                var v = 0.0;
                for (var j = 0; j < FirstKept; j++)
                {
                    v += gains[j] * amplitude[j][i] * (local?[j]?[i] ?? 1f) * texture[j][i];
                }
                plane[i] = (float)v;
            }
            if (pass == passes)
            {
                return plane;
            }
            var decomposition = ATrousWaveletTransform.Decompose(plane, size, size, FirstKept);
            if (local is not null && pass >= EnergyMatchPasses)
            {
                for (var j = 0; j < FirstKept; j++)
                {
                    var detail = decomposition.Detail(j);
                    var wanted = new float[n];
                    var measured = new float[n];
                    var any = false;
                    for (var i = 0; i < n; i++)
                    {
                        wanted[i] = amplitude[j][i] * amplitude[j][i];
                        measured[i] = detail[i] * detail[i];
                        any |= wanted[i] > 0f;
                    }
                    if (!any)
                    {
                        continue;
                    }
                    var window = (float)(4 << j);
                    wanted = Image.SeparableGaussianBlur(wanted, size, size, window);
                    measured = Image.SeparableGaussianBlur(measured, size, size, window);
                    var factor = local[j] ??= Enumerable.Repeat(1f, n).ToArray();
                    for (var i = 0; i < n; i++)
                    {
                        factor[i] *= measured[i] > 0f ? (float)Math.Clamp(Math.Sqrt(wanted[i] / measured[i]), 0.5, 2.0) : 1f;
                    }
                }
                continue;
            }
            for (var j = 0; j < FirstKept; j++)
            {
                // Read only where the scale's kernel stays inside the cut: at the cut's mirrored edge a band reads weak, and
                // a small cut (a hole's fill) is mostly edge, so its gains were pumped up and the hole overshot (S4 at
                // 24 px, 1.62 of the original's energy). A scale with no such interior keeps its gain.
                var margin = Math.Max(4 << j, Math.Clamp(energyInset, 0, size / 2));
                if (size - (2 * margin) < MinEnergyReadPx)
                {
                    continue;
                }
                var detail = decomposition.Detail(j);
                double measured = 0, wanted = 0;
                for (var y = margin; y < size - margin; y++)
                {
                    for (var x = margin; x < size - margin; x++)
                    {
                        var i = (y * size) + x;
                        measured += (double)detail[i] * detail[i];
                        wanted += (double)amplitude[j][i] * amplitude[j][i];
                    }
                }
                if (measured > 0 && wanted > 0)
                {
                    gains[j] = Math.Clamp(gains[j] * Math.Sqrt(wanted / measured), 0.1, 10.0);
                }
            }
        }
    }

    // One log-normal field of index TextureIndex at twice the cell's size (so no scale meets a periodic edge), decomposed into
    // the replaced starlet scales, each cut to the cell and scaled to unit plain RMS (DrawnTexture then matches its energy). Steered, the Gaussian field under the
    // log-normal follows the plate's coarse orientation over the whole grid, the cell at its middle.
    internal float[][] TextureScales(int x0, int y0, int size, Random random)
    {
        var n = TextureGridFor(size);
        var offset = (n - size) / 2;
        var field = TextureField(n, x0 - offset, y0 - offset, random);
        var logNormal = new float[field.Length];
        if (_logNormalWidth is { } widths)
        {
            // The plate's own tails: each grid pixel's width read at its frame pixel, the cell at the grid's middle.
            for (var v = 0; v < n; v++)
            {
                var fy = Math.Clamp(y0 - offset + v, 0, Height - 1);
                for (var u = 0; u < n; u++)
                {
                    var i = (v * n) + u;
                    var w = widths[(fy * Width) + Math.Clamp(x0 - offset + u, 0, Width - 1)];
                    logNormal[i] = (float)Math.Exp(w * field[i]);
                }
            }
        }
        else
        {
            // At a width of 0 the Gaussian field itself (each band is scaled to unit RMS below, so only the shape matters).
            var width = TextureWidth;
            for (var i = 0; i < field.Length; i++)
            {
                logNormal[i] = (float)(width > 0 ? Math.Exp(width * field[i]) : field[i]);
            }
        }
        var decomposition = ATrousWaveletTransform.Decompose(logNormal, n, n, ScaleCount);
        var scales = new float[FirstKept][];
        for (var j = 0; j < FirstKept; j++)
        {
            var detail = decomposition.Detail(j);
            var cut = new float[size * size];
            for (var y = 0; y < size; y++)
            {
                for (var x = 0; x < size; x++)
                {
                    cut[(y * size) + x] = detail[((y + offset) * n) + x + offset];
                }
            }
            if (TailsFromPlate)
            {
                // Unit LOCAL RMS, over the amplitude maps' own window: where the width varies, so does the log-normal's
                // spread, and a cell-wide scale would leave it in the texture's strength, which the amplitude maps set.
                var energy = new float[cut.Length];
                for (var i = 0; i < cut.Length; i++)
                {
                    energy[i] = cut[i] * cut[i];
                }
                energy = Image.SeparableGaussianBlur(energy, size, size, Math.Max(AmplitudeWindowPx, 2f * (1 << j)));
                for (var i = 0; i < cut.Length; i++)
                {
                    cut[i] = energy[i] > 0f ? cut[i] / MathF.Sqrt(energy[i]) : 0f;
                }
            }
            else
            {
                // Unit PLAIN RMS, as the amplitude maps are a plain RMS (#1400, F2): a log-normal's bands are heavy-tailed,
                // and scaled by a robust spread (1.4826 MAD) they drew more energy than the plate's wherever they had tails.
                var energy = 0.0;
                foreach (var v in cut)
                {
                    energy += (double)v * v;
                }
                var scale = energy > 0 ? 1.0 / Math.Sqrt(energy / cut.Length) : 0.0;
                for (var i = 0; i < cut.Length; i++)
                {
                    cut[i] = (float)(cut[i] * scale);
                }
            }
            scales[j] = cut;
        }
        return scales;
    }

    /// <summary>The grid a <paramref name="size"/> px cut is drawn on: at least <see cref="TextureGridPx"/>, and twice the cut so
    /// no scale meets the periodic edge.</summary>
    internal static int TextureGridFor(int size)
    {
        var n = TextureGridPx;
        while (n < 2 * size)
        {
            n <<= 1;
        }
        return n;
    }

    /// <summary>
    /// The Gaussian field under the log-normal on an <paramref name="n"/> px grid whose corner sits at the frame pixel
    /// (<paramref name="fx0"/>, <paramref name="fy0"/>): steered or isotropic, every mode coarser than
    /// <see cref="TextureGridPx"/> taken out, at zero mean and unit spread.
    /// </summary>
    internal double[] TextureField(int n, int fx0, int fy0, Random random)
        => UnitSpread(Steered is { } steering && _orientation is { } orientation
            ? SteeredField(n, fx0, fy0, steering, orientation, random)
            : PowerLawField(n, TextureIndex, random, TextureGridPx));

    /// <summary><paramref name="field"/> at zero mean and unit spread, in place, and returned.</summary>
    internal static double[] UnitSpread(double[] field)
    {
        var mean = 0.0;
        foreach (var v in field)
        {
            mean += v;
        }
        mean /= field.Length;
        var sd = Math.Sqrt(field.Sum(v => (v - mean) * (v - mean)) / field.Length);
        if (sd <= 0)
        {
            sd = 1.0;
        }
        for (var i = 0; i < field.Length; i++)
        {
            field[i] = (field[i] - mean) / sd;
        }
        return field;
    }

    /// <summary>A Gaussian random field on an <paramref name="n"/> x <paramref name="n"/> grid (a power of two) whose power falls
    /// as <c>k^-beta</c>, zero mean; with <paramref name="coarsestWavelengthPx"/>, every mode of a longer wavelength is left
    /// out (its draw still taken, so the finer modes are the unfiltered field's).</summary>
    internal static double[] PowerLawField(int n, double beta, Random random, int? coarsestWavelengthPx = null)
    {
        var kMin = coarsestWavelengthPx is { } longest ? n / (double)longest : 0.0;
        var c = new Complex[n * n];
        for (var ky = 0; ky < n; ky++)
        {
            var fy = ky < n / 2 ? ky : ky - n;
            for (var kx = 0; kx < n; kx++)
            {
                var fx = kx < n / 2 ? kx : kx - n;
                var k = Math.Sqrt((fx * fx) + (fy * fy));
                c[(ky * n) + kx] = k == 0
                    ? Complex.Zero
                    : new Complex(Gaussian(random), Gaussian(random)) * (k < kMin ? 0.0 : Math.Pow(k, -beta / 2.0));
            }
        }
        Fft2D.Inverse(c, n, n);
        return [.. c.Select(static z => z.Real)];
    }

    // R2e's S2: PowerLawField's spectrum (the same draws) through the isotropic window and SteerDirections angular ones, each
    // passing cos^(2 Exponent) of the angle between a frequency and its direction (a frequency along a direction is a gradient
    // along it, which is what the structure tensor reads). Per grid pixel the two directions either side of the coarse
    // orientation at the frame pixel (fx0 + u, fy0 + v) are blended by angle, and that is mixed with the isotropic field by
    // Strength times the coarse coherence. The fields share one noise, so the mix's variance is read off the fields'
    // covariances and divided out: the texture's variance does not follow the orientation.
    private double[] SteeredField(int n, int fx0, int fy0, Steering steering, Orientation orientation, Random random)
    {
        var kMin = n / (double)TextureGridPx;
        var spectrum = new Complex[n * n];
        var psi = new double[n * n];
        for (var ky = 0; ky < n; ky++)
        {
            var fy = ky < n / 2 ? ky : ky - n;
            for (var kx = 0; kx < n; kx++)
            {
                var fx = kx < n / 2 ? kx : kx - n;
                var k = Math.Sqrt((fx * fx) + (fy * fy));
                spectrum[(ky * n) + kx] = k == 0
                    ? Complex.Zero
                    : new Complex(Gaussian(random), Gaussian(random)) * (k < kMin ? 0.0 : Math.Pow(k, -TextureIndex / 2.0));
                psi[(ky * n) + kx] = Math.Atan2(fy, fx);
            }
        }

        // The wander: white noise smoothed over the coarse orientation's own window, at unit spread, times Wander. Drawn after
        // the spectrum and only when asked, so a steer without it draws what it drew before.
        float[]? wander = null;
        if (steering.Wander > 0)
        {
            var white = new float[n * n];
            for (var i = 0; i < white.Length; i++)
            {
                white[i] = (float)Gaussian(random);
            }
            wander = Image.SeparableGaussianBlur(white, n, n, (float)(SkyTexture.TensorWindowScales * (1 << FirstKept)));
            var spread = Math.Sqrt(wander.Sum(static w => (double)w * w) / wander.Length);
            for (var i = 0; i < wander.Length; i++)
            {
                wander[i] = (float)(steering.Wander * wander[i] / spread);
            }
        }

        // The window's mean over angle is one, so every field keeps the isotropic one's radial law.
        var norm = 1.0 / MeanCosPower(steering.Exponent);
        var fields = new double[SteerDirections + 1][];
        for (var d = 0; d <= SteerDirections; d++)
        {
            var filtered = new Complex[n * n];
            var direction = d * Math.PI / SteerDirections;
            for (var i = 0; i < filtered.Length; i++)
            {
                filtered[i] = d == SteerDirections
                    ? spectrum[i]
                    : spectrum[i] * Math.Sqrt(norm * Math.Pow(Math.Abs(Math.Cos(psi[i] - direction)), 2 * steering.Exponent));
            }
            Fft2D.Inverse(filtered, n, n);
            fields[d] = [.. filtered.Select(static z => z.Real)];
        }
        var iso = fields[SteerDirections];

        // Covariances over the grid (every field is zero-mean: no power at k = 0).
        double Cov(double[] a, double[] b)
        {
            var s = 0.0;
            for (var i = 0; i < a.Length; i++)
            {
                s += a[i] * b[i];
            }
            return s / a.Length;
        }
        var varIso = Cov(iso, iso);
        var varDir = new double[SteerDirections];
        var covIso = new double[SteerDirections];
        var covNext = new double[SteerDirections];
        for (var d = 0; d < SteerDirections; d++)
        {
            varDir[d] = Cov(fields[d], fields[d]);
            covIso[d] = Cov(iso, fields[d]);
            covNext[d] = Cov(fields[d], fields[(d + 1) % SteerDirections]);
        }

        var field = new double[n * n];
        for (var v = 0; v < n; v++)
        {
            var fy = Math.Clamp(fy0 + v, 0, Height - 1);
            for (var u = 0; u < n; u++)
            {
                var f = (fy * Width) + Math.Clamp(fx0 + u, 0, Width - 1);
                var coarseStrength = Math.Clamp(steering.Strength * orientation.Coherence[f], 0.0, 1.0);
                var (cos2, sin2, s, wandering) = orientation.Fine is { } fine
                    ? SteerAt(orientation.Cos2[f], orientation.Sin2[f], coarseStrength,
                        fine.Cos2[f], fine.Sin2[f], Math.Clamp(steering.Fine * fine.Coherence[f], 0.0, 1.0), fine.Weight[f])
                    : (orientation.Cos2[f], orientation.Sin2[f], coarseStrength, 1.0);
                var theta = (0.5 * Math.Atan2(sin2, cos2)) + (wandering * (wander?[(v * n) + u] ?? 0.0));
                theta -= Math.PI * Math.Floor(theta / Math.PI);
                var t = theta / (Math.PI / SteerDirections);
                var d1 = (int)Math.Floor(t) % SteerDirections;
                var d2 = (d1 + 1) % SteerDirections;
                var (w2, w1) = Math.SinCos((t - Math.Floor(t)) * Math.PI / 2);
                var a = Math.Sqrt(1 - s);
                var b = Math.Sqrt(s);
                var variance = (a * a * varIso)
                    + (b * b * ((w1 * w1 * varDir[d1]) + (w2 * w2 * varDir[d2]) + (2 * w1 * w2 * covNext[d1])))
                    + (2 * a * b * ((w1 * covIso[d1]) + (w2 * covIso[d2])));
                var i = (v * n) + u;
                var mix = (a * iso[i]) + (b * ((w1 * fields[d1][i]) + (w2 * fields[d2][i])));
                field[i] = variance > 0 ? mix * Math.Sqrt(varIso / variance) : iso[i];
            }
        }
        return field;
    }

    /// <summary>
    /// One pixel's steer where the plate's own replaced scales hold signal: the coarse orientation and strength blended with
    /// the fine ones by <paramref name="signal"/>, the share of the fine scales' energy that is signal, as doubled-angle
    /// vectors; the wander's share is what the fine scales leave.
    /// </summary>
    /// <remarks>Both orientations are unit doubled-angle vectors, so the blend's length is how far they agree, and the
    /// strength is scaled by it: where the fine structure runs across the coarse at half and half the blend is nothing and the
    /// angle swings through 90 degrees, so the steer fades there rather than drawing a seam (#1400, F7).</remarks>
    internal static (double Cos2, double Sin2, double Strength, double Wandering) SteerAt(
        double coarseCos2, double coarseSin2, double coarseStrength, double fineCos2, double fineSin2, double fineStrength, double signal)
    {
        var cos2 = (signal * fineCos2) + ((1 - signal) * coarseCos2);
        var sin2 = (signal * fineSin2) + ((1 - signal) * coarseSin2);
        var strength = ((signal * fineStrength) + ((1 - signal) * coarseStrength)) * Math.Sqrt((cos2 * cos2) + (sin2 * sin2));
        return (cos2, sin2, strength, 1 - signal);
    }

    // The mean over angle of |cos|^(2m) (Gamma(m + 1/2) / (sqrt(pi) Gamma(m + 1))), summed over the half turn so any m serves.
    private static double MeanCosPower(double m)
    {
        var sum = 0.0;
        const int steps = 4096;
        for (var i = 0; i < steps; i++)
        {
            sum += Math.Pow(Math.Abs(Math.Cos((i + 0.5) * Math.PI / steps)), 2 * m);
        }
        return sum / steps;
    }

    // The knots: a Poisson count, each round and wider than the PSF or elongated, inside the cell's 16 px rim, its peak per
    // channel a log-uniform draw in noise sigma: up to KnotMaxSigma, or with BrightKnotsWide up to BrightKnotSigma where the
    // knot is narrower than BrightKnotMinWidths PSF widths (the same draws either way, so the option moves no other knot).
    private ImmutableArray<Knot> AddKnots(float[][] planes, int size, ReadOnlySpan<double> noiseSigma, Random random, double knotCells = 1.0)
    {
        var psfSigma = Fwhm / 2.3548;
        var count = Poisson(KnotsPerCell * knotCells, random);
        var knots = ImmutableArray.CreateBuilder<Knot>(count);
        for (var k = 0; k < count; k++)
        {
            double major, minor;
            if (random.NextDouble() < 0.5)
            {
                major = minor = psfSigma * (1.6 + (2.4 * random.NextDouble()));
            }
            else
            {
                minor = psfSigma * (1.0 + (0.5 * random.NextDouble()));
                major = minor * (2.5 + (2.5 * random.NextDouble()));
            }
            var angle = random.NextDouble() * Math.PI;
            var cx = 16 + (random.NextDouble() * (size - 32));
            var cy = 16 + (random.NextDouble() * (size - 32));
            var ceiling = BrightKnotsWide && minor < BrightKnotMinWidths * psfSigma ? BrightKnotSigma : KnotMaxSigma;
            var level = KnotMinSigma * Math.Pow(ceiling / KnotMinSigma, random.NextDouble());
            var peak = new double[planes.Length];
            for (var c = 0; c < planes.Length; c++)
            {
                peak[c] = level * (c < noiseSigma.Length ? noiseSigma[c] : noiseSigma[^1]);
            }
            DrawKnot(planes, size, cx, cy, major, minor, angle, peak);
            knots.Add(new Knot(cx, cy, major, minor, angle, peak));
        }
        return knots.MoveToImmutable();
    }

    // One knot: an elliptical Gaussian of sigmas major along angle and minor across it, at peak per channel.
    private static void DrawKnot(float[][] planes, int size, double cx, double cy, double major, double minor, double angle, double[] peak)
    {
        var (sin, cos) = Math.SinCos(angle);
        var reach = (int)Math.Ceiling(4 * major);
        for (var y = Math.Max(0, (int)cy - reach); y <= Math.Min(size - 1, (int)cy + reach); y++)
        {
            for (var x = Math.Max(0, (int)cx - reach); x <= Math.Min(size - 1, (int)cx + reach); x++)
            {
                var dx = x - cx;
                var dy = y - cy;
                var u = ((dx * cos) + (dy * sin)) / major;
                var v = ((-dx * sin) + (dy * cos)) / minor;
                var g = Math.Exp(-0.5 * ((u * u) + (v * v)));
                for (var c = 0; c < planes.Length; c++)
                {
                    planes[c][(y * size) + x] += (float)(peak[c] * g);
                }
            }
        }
    }

    // R2e's nebula knots (NebulaKnots). T_c is the plate's fine-scale signal RMS in channel c at a pixel (its amplitude
    // maps over the replaced scales), and rho, the channels' mean of T_c over their noise, capped at one, how much of that
    // pixel is nebula. The count is a Poisson draw of KnotsPerCell times rho's mean over the cell, each knot placed by
    // rejection on rho (none where it is zero); its peak a log-uniform NebulaKnotMin to NebulaKnotMax times T_c, channel
    // by channel, so its colour is the nebula's there; its shapes D3's, an elongated one laid along the local contour where
    // a steer gives an orientation, at a random angle otherwise. BrightKnotsWide still caps a compact one.
    private ImmutableArray<Knot> AddNebulaKnots(float[][] planes, int x0, int y0, int size, ReadOnlySpan<double> noiseSigma, Random random,
        double knotCells = 1.0)
    {
        var psfSigma = Fwhm / 2.3548;
        var channels = planes.Length;
        var noise = new double[channels];
        for (var c = 0; c < channels; c++)
        {
            noise[c] = c < noiseSigma.Length ? noiseSigma[c] : noiseSigma[^1];
        }
        int FrameIndex(double x, double y)
            => (Math.Clamp(y0 + (int)y, 0, Height - 1) * Width) + Math.Clamp(x0 + (int)x, 0, Width - 1);
        double SignalRms(int c, int f)
        {
            var sum = 0.0;
            for (var j = 0; j < FirstKept; j++)
            {
                var a = (double)_amplitude[c][j][f];
                sum += a * a;
            }
            return Math.Sqrt(sum);
        }
        double Rho(int f)
        {
            var sum = 0.0;
            for (var c = 0; c < channels; c++)
            {
                sum += noise[c] > 0 ? SignalRms(c, f) / noise[c] : 0;
            }
            return Math.Min(1.0, sum / channels);
        }

        var (rhoSum, samples) = (0.0, 0);
        for (var y = 0; y < size; y += 8)
        {
            for (var x = 0; x < size; x += 8)
            {
                rhoSum += Rho(FrameIndex(x, y));
                samples++;
            }
        }
        var count = Poisson(KnotsPerCell * knotCells * (samples > 0 ? rhoSum / samples : 0), random);
        var knots = ImmutableArray.CreateBuilder<Knot>(count);
        for (var k = 0; k < count; k++)
        {
            double cx = 0, cy = 0;
            var placed = false;
            for (var attempt = 0; attempt < 64 && !placed; attempt++)
            {
                cx = 16 + (random.NextDouble() * (size - 32));
                cy = 16 + (random.NextDouble() * (size - 32));
                placed = random.NextDouble() < Rho(FrameIndex(cx, cy));
            }
            if (!placed)
            {
                continue;
            }
            var (major, minor, round) = KnotShape(psfSigma, random);
            var f = FrameIndex(cx, cy);
            var randomAngle = random.NextDouble() * Math.PI;
            // The major axis along the contour: a quarter turn from the gradient the orientation reads.
            var angle = !round && GradientAngle(f) is { } gradient ? gradient + (Math.PI / 2) : randomAngle;
            var level = NebulaKnotMin * Math.Pow(NebulaKnotMax / NebulaKnotMin, random.NextDouble());
            var peak = new double[channels];
            for (var c = 0; c < channels; c++)
            {
                peak[c] = level * SignalRms(c, f);
                if ((BrightKnotsWide && minor < BrightKnotMinWidths * psfSigma) || (ElongatedKnots && round))
                {
                    peak[c] = Math.Min(peak[c], BrightKnotSigma * noise[c]);
                }
            }
            DrawKnot(planes, size, cx, cy, major, minor, angle, peak);
            knots.Add(new Knot(cx, cy, major, minor, angle, peak));
        }
        return knots.ToImmutable();
    }

    // A nebula knot's sigmas: D3's shapes (half round, 1.6 to 4 PSF widths across; half elongated, 2.5 to 5 to one, the minor
    // 1 to 1.5 widths), or with ElongatedKnots a RoundKnotShare drawn round at RoundKnotMinWidths to 6 widths and the rest
    // elongated as D3's are.
    private (double Major, double Minor, bool Round) KnotShape(double psfSigma, Random random)
    {
        var round = random.NextDouble() < (ElongatedKnots ? RoundKnotShare : 0.5);
        if (round)
        {
            var across = ElongatedKnots ? RoundKnotMinWidths + (2.0 * random.NextDouble()) : 1.6 + (2.4 * random.NextDouble());
            return (psfSigma * across, psfSigma * across, true);
        }
        var minor = psfSigma * (1.0 + (0.5 * random.NextDouble()));
        return (minor * (2.5 + (2.5 * random.NextDouble())), minor, false);
    }

    // The gradient's angle the texture is steered by at a frame pixel (the coarse orientation, blended toward the plate's own
    // fine one where it holds signal, as SteeredField blends them), or null without a steer.
    private double? GradientAngle(int f)
    {
        if (_orientation is not { } o)
        {
            return null;
        }
        double cos2 = o.Cos2[f], sin2 = o.Sin2[f];
        if (o.Fine is { } fine)
        {
            var w = (double)fine.Weight[f];
            cos2 = (w * fine.Cos2[f]) + ((1 - w) * cos2);
            sin2 = (w * fine.Sin2[f]) + ((1 - w) * sin2);
        }
        // An orientation that is not a number is no orientation: the caller then takes the knot's random angle, as it does
        // without a steer. A knot drawn at a NaN angle is a square of NaN in the cell (#2276).
        var angle = 0.5 * Math.Atan2(sin2, cos2);
        return double.IsFinite(angle) ? angle : null;
    }

    private static int Poisson(double mean, Random random)
    {
        var limit = Math.Exp(-mean);
        var product = random.NextDouble();
        var count = 0;
        while (product > limit)
        {
            count++;
            product *= random.NextDouble();
        }
        return count;
    }

    private static double Gaussian(Random random)
        => Math.Sqrt(-2.0 * Math.Log(1.0 - random.NextDouble())) * Math.Cos(2.0 * Math.PI * random.NextDouble());
}
