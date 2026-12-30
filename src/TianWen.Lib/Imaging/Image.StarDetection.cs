using System;
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using static TianWen.Lib.Stat.StatisticsHelper;

namespace TianWen.Lib.Imaging;

public partial class Image
{
    internal const int BoxRadius = 14;
    internal const float HfdFactor = 1.5f;
    internal const int MaxScaledRadius = (int)(HfdFactor * BoxRadius * 2) + 1;
    internal static readonly ImmutableArray<BitMatrix> StarMasks;

    static Image()
    {
        var starMasksBuilder = ImmutableArray.CreateBuilder<BitMatrix>(MaxScaledRadius);
        for (var radius = 1; radius < MaxScaledRadius; radius++)
        {
            MakeStarMask(radius, out var mask);
            starMasksBuilder.Add(mask);
        }

        StarMasks = starMasksBuilder.ToImmutable();
    }

    static void MakeStarMask(int radius, out BitMatrix starMask)
    {
        var diameter = radius << 1;
        var radius_squared = radius * radius;
        starMask = new BitMatrix(diameter + 1, diameter + 1);

        for (int y = -radius; y <= radius; y++)
        {
            for (int x = -radius; x <= radius; x++)
            {
                if (x * x + y * y <= radius_squared)
                {
                    int pixelX = radius + x;
                    int pixelY = radius + y;
                    if (pixelX >= 0 && pixelX <= diameter && pixelY >= 0 && pixelY <= diameter)
                    {
                        starMask[pixelY, pixelX] = true;
                    }
                }
            }
        }
    }

    /// <summary>
    /// Find background, noise level, number of stars and their HFD, FWHM, SNR, flux and centroid.
    /// </summary>
    /// <param name="channel">Channel</param>
    /// <param name="snrMin">S/N ratio threshold for star detection</param>
    /// <param name="maxStars"><b>Caps nothing.</b> Its ONLY effect is to supply the default for
    /// <paramref name="minStars"/>, i.e. the retry loop target, so passing it alone reads as "cap the
    /// list here" and means "keep rescanning until you find this many". The returned
    /// <see cref="StarList"/> is never truncated to it. Prefer stating
    /// <paramref name="minStars"/> explicitly; this parameter is retained only because ~50 call sites
    /// pass it.
    /// <para><b>The cost of overshooting it is one extra pass, not a multiple.</b>
    /// <paramref name="maxRetries"/> is decremented BEFORE the loop condition is re-tested, so the
    /// default 2 yields at most TWO passes, and the <c>detection_level &lt;= 7 * noise</c> guard
    /// usually stops it at one. Measured (Debug, per-pass log): on the 3008x3008 RGGB fixture pass 1
    /// costs 29-82 ms and pass 2 costs 57 ms, against 166-175 ms for the <c>Background</c> call that
    /// precedes both -- so the retry chain is the CHEAPEST part of a detection, and lowering this
    /// number to save it trades 63% of the star list (3,014 -> 1,127 on that frame) for ~40 ms.
    /// An earlier version of this doc claimed a pass rescan "triples wall time"; it does not.</para></param>
    /// <param name="minStars">Early-termination threshold: stop retrying as
    /// soon as <c>starList.Count &gt;= minStars</c>. Callers that only need
    /// a handful of well-detected stars (plate solving needs ~6, focus
    /// monitoring needs ~30) should set this far below
    /// <paramref name="maxStars"/>. Default is <c>-1</c> which keeps the
    /// historical behaviour (terminate only when <paramref name="maxStars"/>
    /// is reached or retries run out).</param>
    /// <param name="maxRetries"></param>
    /// <returns></returns>
    // Last-call StarList cache. Plate-solve / save-snapshot / re-solve all hit
    // FindStarsAsync on the same Image with the same params; on a 61 MP polar
    // frame each call costs ~30 s. Cache key includes detection params so a
    // call with different SNR / maxStars / retries doesn't return stale data.
    // Single-slot cache (not a dictionary) -- the typical pattern is "called
    // twice with identical args"; multiple keys aren't a real workload.
    private readonly SemaphoreSlim _starListCacheLock = new(1, 1);
    private (int Channel, float SnrMin, int MaxStars, int MinStars, int MaxRetries, float MaxFirstPassNoiseSigma) _starListCacheKey;
    private StarList? _starListCacheValue;

    /// <summary>
    /// Discards any cached <see cref="StarList"/>. Useful if a caller mutates
    /// the underlying pixel data after a previous detection (rare; pixel data
    /// is treated as immutable in practice, but explicit invalidation is
    /// cheaper than reasoning about it).
    /// </summary>
    public void InvalidateStarListCache()
    {
        // Lock-free invalidation: a reference write is atomic, and the fast-path read in FindStarsAsync is
        // already lock-free and tolerant of a torn read (it re-checks under the semaphore on the slow path).
        // So nulling the slot without taking _starListCacheLock is safe -- and avoids a synchronous
        // SemaphoreSlim.Wait() that would block whatever thread calls this (never block a thread on a wait).
        Volatile.Write(ref _starListCacheValue, null);
    }

    /// <summary>
    /// Mosaic offset of the <see cref="DebayerAlgorithm.BilinearMono"/> grid, in pixels on both axes.
    /// </summary>
    /// <remarks>
    /// <para>That debayer stores, at output index <c>(y, x)</c>, the mean of the 2x2 quad whose
    /// TOP-LEFT is <c>(y, x)</c>. The quad's centre is mosaic <c>(y + 0.5, x + 0.5)</c>, so the mono
    /// image samples the mosaic half a pixel down-right of where it indexes it -- and a centroid
    /// measured on it therefore reads half a pixel SMALL in mosaic coordinates.</para>
    /// <para>Measured, not reasoned: a synthetic mosaic with stars planted at known sub-pixel
    /// positions returns dx = dy = -0.5000 on every star, while the same field as mono returns
    /// 0.0000 (<c>BayerCentroidGroundTruthTests</c>). It showed up as star-detection rings sitting
    /// up-left of their blobs in the viewer, and only visibly so when zoomed in -- at 1:1 half a
    /// pixel is nothing, at 4x it is a clear two.</para>
    /// <para>Corrected here rather than by re-centring the debayer: this moves no pixel values, so
    /// star counts, HFDs and every byte-pinned detector expectation are untouched. Re-centring would
    /// average a different set of neighbours and change all of them.</para>
    /// </remarks>
    public const float BilinearMonoGridOffset = 0.5f;

    /// <summary>
    /// Share of a mosaic detection's background-subtracted 3 by 3 flux carried by its brightest photosite
    /// above which it is a single warm photosite and not a star.
    /// </summary>
    /// <remarks>
    /// <para>The mono fold turns one hot photosite into a 2 by 2 blob of a quarter of its excess, which has
    /// an HFD near 1 px and passes the size floor below, so on a frame whose dark left its warm pixels in
    /// (a -5 C dark under 12 C lights on the Orion 2025-10-15 night) half of every list was warm pixels.
    /// Every median over such a list (the quality gate's, the PSF store's, the estimator's) read their
    /// width, 1.70 px, for every sub; the registration refiner paired each with its own copy in the
    /// reference and halved every frame's shift; the green profile fit refused all 60 subs.</para>
    /// <para>Measured on that night's frames, on the calibrated mosaic (a star's flux is spread over its
    /// photosites, a warm pixel's is not): the detections that did not move between frames carry 0.92 /
    /// 0.97 / 0.99 of their 3 by 3 flux in the peak photosite at p10 / p50 / p90, the stars 0.15 to 0.18 /
    /// 0.28 to 0.31 / 0.37 to 0.41, with no overlap on any of five frames. A star cannot reach this
    /// threshold unless it is undersampled to well under a pixel AND centred on a photosite (0.65 to 0.75
    /// at a 0.9 px FWHM), and a spike falls under it only when it is faint enough for its eight
    /// neighbours' noise to carry a third of the sum (about 0.6 at an SNR of 5). The size floor could not
    /// do this job: on that night the two populations sat at 1.70 and 2.6 px, on a finer-sampled night
    /// they overlap. Design and numbers: docs/plans/deconvolver-training.md, E2.10a, "the third finding
    /// placed"; docs/known-limitations.md, "A single warm photosite passes the star detector".</para>
    /// </remarks>
    internal const float SinglePhotositeFractionMax = 0.85f;

    /// <summary>
    /// The share of a detection's background-subtracted 3 by 3 flux carried by its brightest photosite, on
    /// the raw mosaic, or NaN where the 9 by 9 window leaves the frame or holds no signal above the
    /// background. The background is the median of the 9 by 9 ring outside the 5 by 5; the peak is the
    /// brightest photosite of the 3 by 3 about the rounded centroid (a centroid can sit between photosites)
    /// and the 3 by 3 is taken about IT.
    /// </summary>
    internal static float PeakPhotositeFraction(float[,] mosaic, float xCentroid, float yCentroid)
        => PeakPhotositeStatistics(mosaic, xCentroid, yCentroid).Share;

    /// <summary>A share over this is tested against the neighbours' significance under
    /// <see cref="SpikeGuard.NeighbourSignificance"/>: a star of 1.3 px FWHM or wider carries under
    /// half its 3 by 3 flux in its peak photosite (a 1.5 px Gaussian about 0.4), so a share over 0.5
    /// is a profile narrower than the green plane resolves, or a spike with noisy neighbours.</summary>
    internal const float NeighbourSignificanceShareMin = 0.5f;

    /// <summary>Under <see cref="SpikeGuard.NeighbourSignificance"/>, the neighbours' background-
    /// subtracted sum has to exceed this many sigmas of its own noise (the ring's sigma times the
    /// square root of eight) for a share over <see cref="NeighbourSignificanceShareMin"/> to count as
    /// a star. Three: a warm photosite's eight neighbours sum to noise, which lands past three sigma
    /// once in 740; a star bright enough to carry a share over 0.5 at all puts many times that on
    /// them.</summary>
    internal const float NeighbourSignificanceSigmas = 3f;

    /// <summary>
    /// What a detection looks like on the raw mosaic: <c>Share</c> is the peak photosite's share of the
    /// background-subtracted 3 by 3 flux (<see cref="PeakPhotositeFraction"/>), <c>NeighbourSum</c> the
    /// eight neighbours' background-subtracted sum, signed (noise has to be allowed to be negative for
    /// a significance test), and <c>RingSigma</c> the noise of one photosite from the 9 by 9 ring's
    /// MAD. Every field is NaN where the window leaves the frame or the ring is empty.
    /// </summary>
    internal readonly record struct PhotositeStatistics(float Share, float NeighbourSum, float RingSigma);

    internal static PhotositeStatistics PeakPhotositeStatistics(float[,] mosaic, float xCentroid, float yCentroid)
    {
        var height = mosaic.GetLength(0);
        var width = mosaic.GetLength(1);
        var cx = (int)MathF.Round(xCentroid);
        var cy = (int)MathF.Round(yCentroid);
        if (cx < 5 || cy < 5 || cx >= width - 5 || cy >= height - 5)
        {
            return new PhotositeStatistics(float.NaN, float.NaN, float.NaN);
        }

        Span<float> ring = stackalloc float[56];
        var ringCount = 0;
        for (var dy = -4; dy <= 4; dy++)
        {
            for (var dx = -4; dx <= 4; dx++)
            {
                if (Math.Abs(dx) > 2 || Math.Abs(dy) > 2)
                {
                    var v = mosaic[cy + dy, cx + dx];
                    if (!float.IsNaN(v))
                    {
                        ring[ringCount++] = v;
                    }
                }
            }
        }

        if (ringCount == 0)
        {
            return new PhotositeStatistics(float.NaN, float.NaN, float.NaN);
        }

        ring = ring[..ringCount];
        ring.Sort();
        var background = ring[ringCount / 2];
        // The ring's noise: the median absolute deviation about that background, scaled to a
        // Gaussian sigma. In place over the sorted ring, which is not needed sorted again.
        for (var i = 0; i < ringCount; i++)
        {
            ring[i] = MathF.Abs(ring[i] - background);
        }
        ring.Sort();
        var ringSigma = 1.4826f * ring[ringCount / 2];

        var px = cx;
        var py = cy;
        var peak = float.MinValue;
        for (var dy = -1; dy <= 1; dy++)
        {
            for (var dx = -1; dx <= 1; dx++)
            {
                var v = mosaic[cy + dy, cx + dx];
                if (v > peak)
                {
                    peak = v;
                    px = cx + dx;
                    py = cy + dy;
                }
            }
        }

        var sum = 0f;
        var neighbourSum = 0f;
        for (var dy = -1; dy <= 1; dy++)
        {
            for (var dx = -1; dx <= 1; dx++)
            {
                var v = mosaic[py + dy, px + dx] - background;
                if (v > 0f)
                {
                    sum += v;
                }
                if (dx != 0 || dy != 0)
                {
                    neighbourSum += v;
                }
            }
        }

        return new PhotositeStatistics(sum > 0f ? (peak - background) / sum : float.NaN, neighbourSum, ringSigma);
    }

    /// <summary>Whether <paramref name="stats"/> describe a spike under <paramref name="guard"/>.</summary>
    internal static bool IsSinglePhotositeSpike(in PhotositeStatistics stats, SpikeGuard guard)
    {
        if (stats.Share > SinglePhotositeFractionMax)
        {
            return true;
        }
        if (guard is SpikeGuard.NeighbourSignificance && stats.Share > NeighbourSignificanceShareMin)
        {
            var floor = NeighbourSignificanceSigmas * MathF.Sqrt(8f) * stats.RingSigma;
            return !(stats.NeighbourSum >= floor);
        }
        return false;
    }

    /// <summary>
    /// <paramref name="stars"/> without the detections that are a single warm photosite on
    /// <paramref name="mosaic"/> (<see cref="SinglePhotositeFractionMax"/>). The star mask is kept as it
    /// is: it indexes the pixels the measurement ran on, and a spike's stamp excluded from the background
    /// estimate is right.
    /// </summary>
    private static StarList WithoutSinglePhotositeSpikes(StarList stars, float[,] mosaic, SpikeGuard guard, ILogger? logger)
    {
        var kept = new ConcurrentBag<ImagedStar>();
        var dropped = 0;
        foreach (var star in stars)
        {
            if (IsSinglePhotositeSpike(PeakPhotositeStatistics(mosaic, star.XCentroid, star.YCentroid), guard))
            {
                dropped++;
            }
            else
            {
                kept.Add(star);
            }
        }

        if (dropped == 0)
        {
            return stars;
        }

        logger?.LogDebug(
            "Image.FindStarsAsync: dropped {Dropped} of {Total} mosaic detections as single warm photosites ({Guard}: peak photosite share over {Max:F2})",
            dropped, stars.Count, guard, SinglePhotositeFractionMax);
        return new StarList(kept, stars.StarMask);
    }

    /// <summary>
    /// Ceiling on the FIRST detection pass, in multiples of the frame's noise level.
    /// </summary>
    /// <remarks>
    /// <para><b>Why a ceiling at all.</b> The first pass starts at
    /// <c>max(3.5 * noise, star_level)</c>, and <c>star_level</c> is HISTOGRAM-derived: it is where the
    /// bright tail of the histogram begins. That is a good estimate on a star field, and an arbitrarily
    /// bad one on a frame carrying extended bright signal, because a nebula fills those same high bins.
    /// Measured on a 60 s M42 Ha sub (iTelescope 31, 3055x3056): <c>bg=199.7, noise=74,
    /// star_level=7177</c> -- a first pass at <b>94 sigma</b>, which accepted <b>8</b> stars out of
    /// 1449 analysed candidates while ASTAP found <b>40</b> in the same frame. The plate solve then
    /// failed by one hit (9 against a pair-lock threshold of 10) with the catalogue offering 63 anchors,
    /// so the catalogue was never the constraint.</para>
    /// <para><b>Why 30, and why it is not a new constant.</b> It is the top rung of the retry ladder in
    /// the loop below (<c>min(30 * noise, ...)</c>, stepping 30 -> 7 -> stop). Capping here therefore
    /// starts pass 1 where the first RETRY would have started, and adds no pass to any frame: the
    /// ladder's own judgement about how high a useful detection level can be, applied at the top
    /// instead of one pass later.</para>
    /// <para><b>Why not simply allow the retries instead.</b> <c>CatalogPlateSolver</c> pins
    /// <c>maxRetries: 0</c> deliberately (commit 88bde225): on an under-exposed polar-align rung two
    /// extra passes over an un-binned IMX455 frame burn 2 x 1-2 s and blow the 5.5 s rung budget, and
    /// they cannot conjure stars that are not there. So on the caller that matters here the ladder
    /// cannot run.</para>
    /// <para><b>It is OPT-IN per call, and the default is uncapped.</b> Capping every detection was
    /// measured and rejected: it is the right trade for a solver, which wants the most stars it can get
    /// and cares only about their positions in aggregate, and the wrong one for everything else. On the
    /// full suite it moved four other expectations -- centroid ground truth to 0.183 px (mono) and
    /// 0.251 px (mosaic) against a 0.15 px bound, the dataset star-count gate from 8 subs to 7, and a
    /// registrar noise figure by 0.45% -- because the stars it adds are the faint ones, and faint stars
    /// carry worse centroids. That is the caveat the retry ladder states about itself
    /// (<i>"faint stars have less positional accuracy"</i>), arriving through the front door. So the
    /// plate solver asks for the cap and no one else does.</para>
    /// </remarks>
    internal const float MaxFirstPassNoiseSigma = 30f;

    /// <summary>
    /// Where the first detection pass starts, above background: the histogram's <paramref name="starLevel"/>,
    /// floored at 3.5 sigma and capped at <see cref="MaxFirstPassNoiseSigma"/> sigma.
    /// </summary>
    /// <remarks>
    /// Its own method so the arithmetic is testable without a frame: the inputs that matter are two
    /// scalars, and the case that broke -- a histogram level 97x the noise -- is a pair of numbers read
    /// off a real 18 MB sub that no test fixture can carry. Pinned by <c>FirstPassDetectionLevelTests</c>.
    /// </remarks>
    internal static float FirstPassDetectionLevel(float noiseLevel, float starLevel, float maxNoiseSigma)
        => MathF.Max(3.5f * noiseLevel, MathF.Min(starLevel, maxNoiseSigma * noiseLevel));

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public virtual async Task<StarList> FindStarsAsync(int channel, float snrMin = 20f, int maxStars = 500, int minStars = -1, int maxRetries = 2, float maxFirstPassNoiseSigma = float.PositiveInfinity, ILogger? logger = null, SpikeGuard spikeGuard = SpikeGuard.PeakShare, CancellationToken cancellationToken = default)
    {
        // Default minStars to maxStars preserves the historical behaviour
        // (retries until maxStars is reached). New callers should set minStars
        // to whatever they actually need -- plate-solver wants ~30, focus
        // wants ~30, an overlay browser wants 200.
        if (minStars < 0)
        {
            minStars = maxStars;
        }

        // Cached-result fast path: lock-free first check. The fields are
        // assigned together under the lock below, so a torn read just falls
        // through to the slow path -- no correctness hazard.
        var key = (channel, snrMin, maxStars, minStars, maxRetries, maxFirstPassNoiseSigma);
        if (_starListCacheValue is { } fastCached && _starListCacheKey.Equals(key))
        {
            return fastCached;
        }

        await _starListCacheLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_starListCacheValue is { } cached && _starListCacheKey.Equals(key))
            {
                return cached;
            }

            var result = await DetectStarsAsync(channel, snrMin, maxStars, minStars, maxRetries, maxFirstPassNoiseSigma, logger, spikeGuard, cancellationToken).ConfigureAwait(false);
            _starListCacheValue = result;
            _starListCacheKey = key;
            return result;
        }
        finally
        {
            _starListCacheLock.Release();
        }
    }

    // Per-pass counters for FindStarsAsync diagnostics. Heap-allocated only
    // when a logger is supplied so the hot path stays branch-free for
    // production (no-logger) callers. Atomically accumulated once per chunk.
    private sealed class FindStarsPassCounters
    {
        public long ThresholdHits;
        public long AnalyseStarCalls;
        public long Accepted;
    }

    /// <summary>
    /// The next pixel of a row, from this one on, that stands more than <paramref name="least"/> over <paramref name="sky"/> or has no value; the row's length where none does. It may
    /// name one that does neither, never pass over one that does: nearly all of a frame is sky, and that is told of many pixels at once.
    /// </summary>
    internal static int NextOverTheSky(ReadOnlySpan<float> row, ReadOnlySpan<float> sky, ReadOnlySpan<float> least, int from)
    {
        if (!Vector.IsHardwareAccelerated)
        {
            return from;
        }
        for (; from + Vector<float>.Count <= row.Length; from += Vector<float>.Count)
        {
            var under = Vector.LessThanOrEqual(new Vector<float>(row[from..]) - new Vector<float>(sky[from..]), new Vector<float>(least[from..]));
            if (!Vector.EqualsAll(under, Vector<int>.AllBitsSet))
            {
                var first = 0;
                while (under[first] != 0)
                {
                    first++;
                }
                return from + first;
            }
        }
        return from;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal async Task<StarList> DetectStarsAsync(int channel, float snrMin, int maxStars, int minStars, int maxRetries, float maxFirstPassNoiseSigma, ILogger? logger, SpikeGuard spikeGuard, CancellationToken cancellationToken, bool skyTrigger = true)
    {
        // ChunkSize = row band height each parallel task processes, matching the max star radius
        // (HfdFactor * BoxRadius) so no star can span two non-adjacent chunks. Decoupled from
        // StarMasks.MaxScaledRadius (full HFD diameter): ChunkSize is a half-diameter guard band,
        // not the pixel mask stamp size, keeping parallelization stable if HfdFactor changes.
        const int ChunkSize = 2 * ((int)(HfdFactor * BoxRadius) + 1);
        const float HalfChunkSizeInv = 1.0f / (2.0f * ChunkSize);
        var (channelCount, width, height) = Shape;

        if (channel >= channelCount)
        {
            throw new ArgumentOutOfRangeException(nameof(channel), channel, $"Channel index {channel} is out of range for image with {ChannelCount} channels");
        }
        if (imageMeta.SensorType is SensorType.RGGB && ChannelCount is 1)
        {
            // Detection cannot run on a CFA mosaic, so measure on a mono debayer -- but return
            // centroids in MOSAIC coordinates, because that is the space every caller consumes them
            // in (the viewer's star overlay draws them straight onto the displayed mosaic, and a
            // solver-built WCS is expressed in them).
            //
            // The mono plane is scratch that lives exactly as long as this detection, so it is rented:
            // a new full-size float[,] per call was 104 MB of garbage per sub on a 26 MP colour camera.
            // The debayer writes every element, so the pool's uncleared array is safe, and the Image it
            // returns only wraps the array (self-owned), so the lease is its one owner.
            using var monoPlane = Array2DPool<float>.RentScoped(Height, Width);
            var monoImage = await DebayerIntoAsync([new Channel(monoPlane.Array, default, 0f, 0f, 0)], DebayerAlgorithm.BilinearMono, cancellationToken: cancellationToken);
            var monoStars = await monoImage.FindStarsAsync(channel, snrMin, maxStars, minStars, maxRetries, maxFirstPassNoiseSigma, logger, spikeGuard, cancellationToken);
            return WithoutSinglePhotositeSpikes(monoStars.ShiftedBy(BilinearMonoGridOffset, BilinearMonoGridOffset), Planes[channel].Data, spikeGuard, logger);
        }

        var bgStart = logger is not null ? Stopwatch.GetTimestamp() : 0L;
        var (background, star_level, noise_level, hist_threshold) = Background(channel);
        if (logger is not null)
        {
            var bgElapsed = Stopwatch.GetElapsedTime(bgStart);
            logger.LogDebug(
                "Image.FindStarsAsync: Background channel={Channel} bg={Bg:F3} starLevel={StarLevel:F3} noise={Noise:F3} histThreshold={HistThreshold:F3} in {Ms:F1}ms",
                channel, background, star_level, noise_level, hist_threshold, bgElapsed.TotalMilliseconds);
        }

        /* Level above background. Start high, but never above the retry ladder's own top rung: see
           MaxFirstPassNoiseSigma for the frame that made this necessary and why 30 is the ladder's
           number rather than a new one. */
        var detection_level = FirstPassDetectionLevel(noise_level, star_level, maxFirstPassNoiseSigma);
        var retries = maxRetries;

        if (background >= hist_threshold || background <= 0)  /* abnormal file */
        {
            logger?.LogDebug(
                "Image.FindStarsAsync: abnormal frame -- bg={Bg:F3} histThreshold={HistThreshold:F3}, returning empty StarList",
                background, hist_threshold);
            return new StarList([]);
        }

        // THE TRIGGER FOLLOWS THE SKY. A pixel starts a candidate where it stands above the LOCAL sky by the
        // ladder's level in units of the LOCAL noise (Sources.BackgroundMap, photutils' Background2D shape),
        // never above one histogram background by one level for the whole frame. Measured on M42 in H-alpha
        // (iTelescope 31, 2262 mm): the frame-wide level put about 40 of a frame's 67 detections inside the
        // nebula's core, texture and not stars, and those filled the early-terminating ladder before it
        // reached the field's faint stars, and registration built its quads from the texture. Baked before and
        // after on eleven sessions, the 300 s night of that field went from 13 to 20 of 21 subs and the nine
        // sessions that train from 416 to 427 (docs/known-limitations.md). The measurement after a trigger
        // (AnalyseStar: its annulus, its SNR gate) was already local. A map with no noise to read (a synthetic
        // plane without noise) keeps the frame-wide trigger.
        var estimatedSky = skyTrigger && noise_level > 0f ? Sources.BackgroundMap.Estimate(this, channel) : null;
        var skyMap = estimatedSky is { GlobalRms: > 0f } && float.IsFinite(estimatedSky.GlobalRms) ? estimatedSky : null;
        // A cell whose clipped spread reads zero (a saturated block, a constant fill) must not make every
        // positive pixel a candidate: its noise is floored at a quarter of the frame's.
        var rmsFloor = 0.25f * noise_level;

        var starList = new ConcurrentBag<ImagedStar>();
        var img_star_area = new BitMatrix(height, width);
        var channelData = Planes[channel].Data;

        // Interleaved chunk processing: two passes (i=0 even chunks, i=1 odd chunks) ensures no two
        // adjacent chunks run simultaneously, so a star near a chunk boundary won't be written into
        // the BitMatrix star mask by one task while a neighbour reads it concurrently; no locking needed.
        //
        // Parallel.For (not ForAsync): the chunk body is purely CPU-bound, no awaits.
        // ForAsync wraps each iteration in async machinery (ValueTask, state machine,
        // per-iteration Task) which is dead weight for sync work. Wrapping the whole
        // pass in Task.Run keeps the outer FindStarsAsync awaitable while the inner
        // Parallel.For uses range partitioning + work-stealing across cores directly.
        //
        // MaxDegreeOfParallelism: ProcessorCount*4. Over-provisioning absorbs chunk
        // imbalance: galactic-plane frames have hot spots where one chunk does 5-10x
        // the AnalyseStar work of a sparse chunk. With MDOP=ProcessorCount alone, a
        // single slow chunk stalls the pass; with MDOP=4x, queued chunks fan out as
        // cores free up. BDN measured ProcessorCount alone was ~8% slower on the
        // runner config.
        var halfChunkCount = (int)Math.Ceiling(height * HalfChunkSizeInv);
        var parallelOptions = new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount * 4, CancellationToken = cancellationToken };

        var passNumber = 0;
        do
        {
            passNumber++;
            var passCounters = logger is not null ? new FindStarsPassCounters() : null;
            var passStart = logger is not null ? Stopwatch.GetTimestamp() : 0L;
            var passDetectionLevel = detection_level;
            // The ladder's level in units of the frame's noise, which the local trigger multiplies by the
            // local noise: the same rung, read against the sky where the pixel is.
            var passSigmaLevel = detection_level / noise_level;

            // Capture loop variable into a local readable by the sync Parallel.For
            // body. The sync body avoids async state machine overhead on every chunk.
            var passEvenOdd = 0;
            await Task.Run(() =>
            {
                for (passEvenOdd = 0; passEvenOdd <= 1; passEvenOdd++)
                {
                    var phase = passEvenOdd;
                    Parallel.For(0, halfChunkCount, parallelOptions, halfChunk =>
                    {
                        // Per-chunk thread-local counters: bumped only via plain ++,
                        // so the hot path stays scalar-register cheap. Atomically
                        // folded into the shared PassCounters once at chunk end.
                        long localHits = 0, localCalls = 0, localAccepted = 0;
                        // Hoisted out of the pixel scan deliberately: a stackalloc inside a loop is
                        // not reclaimed until the method returns, so one per candidate would grow the
                        // stack by the whole chunk.
                        Span<ImagedStar> components = stackalloc ImagedStar[MaxDeblendComponents];
                        // What the pixels of a row have to stand over, and by how much: the sky's own there, or the frame's everywhere.
                        using var skyRow = ArrayPoolHelper.Rent<float>(width);
                        using var leastRow = ArrayPoolHelper.Rent<float>(width);
                        if (skyMap is null)
                        {
                            skyRow.AsSpan().Fill(background);
                            leastRow.AsSpan().Fill(detection_level);
                        }
                        var chunk = 2 * halfChunk + phase;
                        var chunkEnd = Math.Min(height, (chunk + 1) * ChunkSize);
                        for (var fitsY = chunk * ChunkSize; fitsY < chunkEnd; fitsY++)
                        {
                            if (skyMap is not null)
                            {
                                skyMap.FillRow(fitsY, skyRow, leastRow);
                                foreach (ref var its in leastRow.AsSpan())
                                {
                                    its = passSigmaLevel * MathF.Max(its, rmsFloor);
                                }
                            }
                            var row = MemoryMarshal.CreateReadOnlySpan(ref channelData[fitsY, 0], width);
                            for (var fitsX = 0; (fitsX = NextOverTheSky(row, skyRow, leastRow, fitsX)) < width; fitsX++)
                            {
                                // new star. For analyse used sigma is 5, so not too low.
                                var value = channelData[fitsY, fitsX];
                                if (float.IsNaN(value))
                                {
                                    img_star_area[fitsY, fitsX] = true; /* ignore NaN values */
                                }
                                else if (value - skyRow[fitsX] > leastRow[fitsX])
                                {
                                    localHits++;
                                    if (!img_star_area[fitsY, fitsX])
                                    {
                                        localCalls++;
                                        if (AnalyseStar(channel, fitsX, fitsY, BoxRadius, out var star, out var context, skyRow[fitsX], leastRow[fitsX] / passSigmaLevel)
                                            && star.HFD is > 0.8f and <= BoxRadius * 2 /* at least 2 pixels in size */)
                                        {
                                            /* One measurement can cover more than one star. Offer it to the
                                               deblender first, and fall back to reporting it as it stands. */
                                            var componentCount = LooksBlended(star)
                                                ? TryDeblend(channelData, width, height, star, context, components)
                                                : 0;

                                            if (componentCount == 0)
                                            {
                                                components[0] = star;
                                                /* the box's peak belongs to a NEIGHBOUR: see HalfMaxDiameter */
                                                componentCount = star.StarFWHM > 0f ? 1 : 0;
                                            }

                                            /* Decide every component against the mask as it stands, and only
                                               then stamp -- otherwise the first component of a pair claims the
                                               second, which is the merge this exists to undo. */
                                            var accepted = 0;
                                            for (var c = 0; c < componentCount; c++)
                                            {
                                                var component = components[c];
                                                if (component.SNR >= snrMin
                                                    && !CentroidAlreadyClaimed(img_star_area, component, width, height))
                                                {
                                                    components[accepted++] = component;
                                                }
                                            }

                                            /* Splitting a blend divides its flux, and SNR with it, so a pair
                                               that was one acceptable star can become two unacceptable ones.
                                               Report what could be measured rather than nothing: a deblend that
                                               cannot name the components must not COST the detection. Measured:
                                               without this the 28-star fixture went 89 -> 88 stars, and it has
                                               no pair closer than 11.8 px to deblend. */
                                            if (accepted == 0
                                                && star.StarFWHM > 0f
                                                && star.SNR >= snrMin
                                                && !CentroidAlreadyClaimed(img_star_area, star, width, height))
                                            {
                                                components[accepted++] = star;
                                            }

                                            localAccepted += accepted;
                                            for (var c = 0; c < accepted; c++)
                                            {
                                                var component = components[c];
                                                starList.Add(component);
                                                var scaledHfd = HfdFactor * component.HFD;
                                                var r = (int)MathF.Round(scaledHfd); /* radius for marking star area, factor 1.5 is chosen emperiacally. */
                                                var xc_offset = (int)MathF.Round(component.XCentroid - scaledHfd); /* star center as integer */
                                                var yc_offset = (int)MathF.Round(component.YCentroid - scaledHfd);

                                                var mask = StarMasks[Math.Clamp(r - 1, 0, StarMasks.Length - 1)];

                                                img_star_area.SetRegionClipped(yc_offset, xc_offset, mask);
                                            }
                                        }
                                    }
                                }
                            }
                        }
                        if (passCounters is not null)
                        {
                            Interlocked.Add(ref passCounters.ThresholdHits, localHits);
                            Interlocked.Add(ref passCounters.AnalyseStarCalls, localCalls);
                            Interlocked.Add(ref passCounters.Accepted, localAccepted);
                        }
                    });
                }
            }, cancellationToken);

            // The counters exist only when a logger does (see their construction), so asking for
            // the logger here is the same question -- asked in the form the compiler can read.
            if (passCounters is not null && logger is not null)
            {
                var passElapsed = Stopwatch.GetElapsedTime(passStart);
                logger.LogDebug(
                    "Image.FindStarsAsync: pass={Pass} detectionLevel={DL:F3} thresholdHits={Hits} analyseStarCalls={Calls} accepted={Accepted} cumulative={Cum} retriesRemaining={Retries} in {Ms:F0}ms",
                    passNumber, passDetectionLevel, passCounters.ThresholdHits, passCounters.AnalyseStarCalls,
                    passCounters.Accepted, starList.Count, retries, passElapsed.TotalMilliseconds);
            }

            /* In principle not required. Try again with lower detection level */
            if (detection_level <= 7 * noise_level)
            {
                retries = -1; /* stop */
            }
            else
            {
                retries--;
                detection_level = MathF.Max(6.999f * noise_level, MathF.Min(30 * noise_level, detection_level * 6.999f / 30)); /* very high -> 30 -> 7 -> stop.  Or  60 -> 14 -> 7.0. Or for very short exposures 3.5 -> stop */
            }
        } while (starList.Count < minStars && retries > 0);/* reduce detection level till enough stars are found. Note that faint stars have less positional accuracy */

        return new StarList(starList, img_star_area);
    }

    /// <summary>
    /// True when this candidate's CENTROID already lies inside the accepted-star area, i.e. it is a
    /// re-detection of a star that has already been recorded.
    ///
    /// <para><b>Why the trigger pixel is not enough.</b> The loop skips pixels already inside
    /// <c>img_star_area</c>, but that area is only <c>HfdFactor * HFD</c> in radius, and HFD
    /// systematically UNDERSTATES a saturated star's footprint: a flat-topped core has a small
    /// half-flux diameter while its halo stays above the detection threshold far outside the mask. So
    /// a halo pixel passes the trigger check, <see cref="AnalyseStar"/> runs, and its centre of
    /// gravity lands back on the same core, which is then recorded again; each copy re-marks the same
    /// small region, so the halo is never covered and the whole ring of it re-detects. Measured on one
    /// SV605CC frame: a single mag-bright star produced the entire top 100 by flux, all at
    /// (1473.93, 2984.91), 1 distinct position out of 100.
    /// </para>
    ///
    /// <para>Testing the resulting centroid instead closes it without widening the mask (which would
    /// swallow genuine close pairs) and without a second dedup pass over the star list. The cost is
    /// one bit read per accepted candidate.</para>
    ///
    /// <para>Consequences of NOT doing this, all of which were live: star count inflated (3,569 vs
    /// 3,349 distinct on that frame) so the dataset quality gate mis-ranks frames; median HFD pulled
    /// toward whichever star duplicated most; the PSF field-radius profile weights one star hundreds
    /// of times; and brightest-K quad selection degenerates, because <see cref="StarQuadList"/>
    /// discards quads whose centroids sit within 1 px of each other, so a duplicated top-K collapses
    /// to a single quad and registration fails outright.</para>
    ///
    /// <para>Races are benign and pre-existing: the interleaved two-phase chunk scheme already means
    /// a neighbouring chunk may be marking the mask concurrently. A missed read costs one duplicate,
    /// never a wrong star.</para>
    /// </summary>
    private static bool CentroidAlreadyClaimed(BitMatrix starArea, in ImagedStar star, int width, int height)
    {
        var cx = (int)MathF.Round(star.XCentroid);
        var cy = (int)MathF.Round(star.YCentroid);
        return cx >= 0 && cx < width && cy >= 0 && cy < height && starArea[cy, cx];
    }

    /// <summary>
    /// Measures one star candidate: HFD, FWHM, SNR, flux and the flux-weighted centroid
    /// (<c>xc</c>, <c>yc</c>). All coordinates are zero-based array positions.
    /// </summary>
    /// <remarks>
    /// <para><b>Attribution.</b> The measurement approach followed here (a median-plus-MAD
    /// background from an annulus outside the aperture, a 3-sigma signal gate, a flux-weighted
    /// centroid with the aperture shrunk until the star is boxed, a radial signal histogram to
    /// size the aperture, and the flux-weighted HFD approximation) is the method Han Kleijn
    /// documented for ASTAP (<see href="https://www.hnsky.org/astap.htm"/>), which in turn
    /// credits Kazuhisa Miyashita for the HFD approximation
    /// (<see href="https://astro-limovie.info/occultation_observation/halffluxdiameter/halffluxdiameter_en.html"/>).
    /// Credit for the method belongs there; see the repository <c>NOTICE</c> file, and
    /// <c>astap-readme.txt</c> at the repository root for ASTAP's own copyright and LGPL-3.0-or-later
    /// notice. ASTAP as a plate *solver* is a separate optional external program here
    /// (<c>AstapPlateSolver</c>), invoked as a process and never linked.</para>
    /// <para><b>FWHM departs from that method deliberately</b> and is measured from an
    /// interpolated radial half-maximum crossing rather than a count of pixels above half
    /// maximum; see <see cref="HalfMaxDiameter"/> for why.</para>
    /// </remarks>
    /// <param name="x1">x</param>
    /// <param name="y1">y</param>
    /// <param name="boxRadius">box radius</param>
    /// <returns>true if a star was detected</returns>
    public bool AnalyseStar(int channel, int x1, int y1, int boxRadius, out ImagedStar star)
        => AnalyseStar(channel, x1, y1, boxRadius, out star, out _);

    /// <summary>
    /// As <see cref="AnalyseStar(int, int, int, int, out ImagedStar)"/>, additionally reporting the
    /// local sky and the aperture the measurement was summed over.
    /// </summary>
    /// <remarks>
    /// Those three numbers cost an annulus median and two selections to derive, and the deblender
    /// needs all three; handing them back is what keeps a deblend attempt from re-deriving a
    /// background the measurement has already established. <paramref name="context"/> is meaningful
    /// only when this returns true.
    /// <para>
    /// A stack asks this of some thousands of pixels a light, so each step does only what the next one needs: the annulus' median is looked for about <paramref name="nearSky"/>, the box is a
    /// row of bits a row, of which a smaller box is a part, and the samples round the centroid are taken once for the two walks through them. Every sum is added in the order it always was, so
    /// every number is the one that walking through the box pixel by pixel gives (<c>AnalyseStarTests</c>), in a fifth of the time (2026-12-31).
    /// </para>
    /// <para>
    /// <see cref="SkipLocalsInitAttribute"/>: the detection pass calls this for EVERY pixel over the
    /// detection level that no star has claimed, millions a pass on a noisy full frame, and most return
    /// after the annulus. With its locals zeroed, each call cleared the whole 328-float annulus buffer
    /// (1.3 KB, of which a 14 px box's annulus fills about 91): 35 % of the CPU of a synthetic plate
    /// solve went to that clearing (dotnet-trace, PlateSolverTests, #2054). Every stackalloc below is
    /// therefore either written before it is read or cleared where it is declared.
    /// </para>
    /// </remarks>
    /// <param name="channel">The plane.</param>
    /// <param name="x1">x</param>
    /// <param name="y1">y</param>
    /// <param name="boxRadius">box radius, 50 at the most</param>
    /// <param name="star">What was measured.</param>
    /// <param name="context">The sky, its noise and the aperture that it was measured by.</param>
    /// <param name="nearSky">About what the sky is there; NaN where nobody knows. It says how soon the annulus' own is found, and never what it is.</param>
    /// <param name="nearNoise">About what its noise is.</param>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    [SkipLocalsInit]
    internal bool AnalyseStar(int channel, int x1, int y1, int boxRadius, out ImagedStar star, out StarMeasurementContext context, float nearSky = float.NaN, float nearNoise = float.NaN)
    {
        const int maxAnnulusBg = 328; // depends on boxSize <= 50
        context = default;
        Debug.Assert(boxRadius <= 50, nameof(boxRadius) + " should be <= 50 to prevent runtime errors");

        var (channelCount, width, height) = Shape;

        if (channel >= channelCount)
        {
            throw new ArgumentOutOfRangeException(nameof(channel), channel, $"Channel index {channel} is out of range for image with {ChannelCount} channels");
        }

        var r2 = boxRadius + 1; /*annulus width plus 1*/

        float xc = float.NaN, yc = float.NaN;
        int r_aperture = -1;
        star = default;

        if (x1 - r2 <= 0 || x1 + r2 >= width - 1 || y1 - r2 <= 0 || y1 + r2 >= height - 1)
        {
            return false;
        }

        var channelData = Planes[channel].Data;
        var plane = MemoryMarshal.CreateReadOnlySpan(ref channelData[0, 0], channelData.Length);
        var centre = (y1 * width) + x1;

        // Not cleared: only the first backgroundIndex entries are read, each written first.
        Span<float> backgroundScratch = stackalloc float[maxAnnulusBg];
        Span<float> medianScratch = stackalloc float[2 * maxAnnulusBg];
        int backgroundIndex = 0;

        /*calculate the mean outside the the detection area*/
        foreach (var (i, j) in boxRadius == BoxRadius ? Annulus : AnnulusOf(boxRadius))
        {
            var value = plane[centre + (i * width) + j];
            if (!float.IsNaN(value))
            {
                backgroundScratch[backgroundIndex++] = value;
            }
        }

        // The median, and the median absolute deviation (MAD) from it.
        var (bg, mad_bg) = MedianAndMadNear(backgroundScratch[..backgroundIndex], nearSky, nearNoise / MAD_TO_SD, AnnulusReach, medianScratch);
        var sd_bg = mad_bg * MAD_TO_SD;

        // Guard against zero-noise backgrounds (e.g. JPGs from nova.astrometry.net, or uniform synthetic data).
        // Without a minimum noise floor, every background pixel would be classified as signal.
        // The pedestal (if set) provides a scale-aware minimum that survives normalization.
        if (sd_bg == 0)
        {
            sd_bg = pedestal > 0 ? pedestal : 1f;
        }

        // Which pixels of the box are signal, a bit each, in as many words as a row has need of.
        var box = boxRadius;
        var side = box + box + 1;
        var words = (side + 63) / 64;
        Span<ulong> signalBits = stackalloc ulong[side * words];
        signalBits.Clear();
        for (var i = 0; i < side; i++)
        {
            var row = plane.Slice(centre + ((i - box) * width) - box, side);
            for (var j = 0; j < side; j += 4)
            {
                signalBits[(i * words) + (j / 64)] |= (ulong)FourOver(row[j..], bg, 3.0f * sd_bg) << (j % 64);
            }
        }

        // A smaller box has no more light than a larger one, so where the last one has enough of it they all had; and
        // farther from the frame's edge than two boxes no centroid of any of them comes too near to it.
        var isNearEdge = x1 <= 2 * box || y1 <= 2 * box || x1 >= width - 1 - (2 * box) || y1 >= height - 1 - (2 * box);

        // reduce square annulus radius until it is symmetric to remove stars
        bool boxed;
        do
        {
            // How many pixels of the box are illuminated. The enclosing loop shrinks the box until the star is
            // "boxed" (fill test below), which is what keeps a neighbour out of the aperture.
            var signal_counter = 0; /* how many pixels are illuminated */
            for (var i = box - boxRadius; i <= box + boxRadius; i++)
            {
                for (var word = 0; word < words; word++)
                {
                    signal_counter += BitOperations.PopCount(signalBits[(i * words) + word] & BitsBetween(box - boxRadius, box + boxRadius, word));
                }
            }

            var rs2_1 = boxRadius + boxRadius + 1;
            /* Fill test: at least 2/9 of the box illuminated. A fill fraction separates one
               boxed star from a crowded box more reliably than an ovality measure does. */
            boxed = signal_counter >= 2.0f / 9 * (rs2_1 * rs2_1);
            var nextRadius = boxed ? boxRadius
                : boxRadius > 4 ? boxRadius - 2
                : boxRadius - 1; /*try a smaller window to exclude nearby stars*/

            if (isNearEdge || boxed || nextRadius <= 1)
            {
                // Flux-weighted centroid over the signal pixels in the box.
                var sumVal = 0.0f;
                var sumValX = 0.0f;
                var sumValY = 0.0f;
                for (var i = box - boxRadius; i <= box + boxRadius; i++)
                {
                    var row = plane.Slice(centre + ((i - box) * width) - box, side);
                    for (var word = 0; word < words; word++)
                    {
                        for (var hits = signalBits[(i * words) + word] & BitsBetween(box - boxRadius, box + boxRadius, word); hits != 0; hits &= hits - 1)
                        {
                            var j = (64 * word) + BitOperations.TrailingZeroCount(hits);
                            var bg_sub_value = row[j] - bg;
                            sumVal += bg_sub_value;
                            sumValX += bg_sub_value * (j - box);
                            sumValY += bg_sub_value * (i - box);
                        }
                    }
                }

                if (sumVal <= 12 * sd_bg)
                {
                    return false; /*no star found, too noisy */
                }

                var xg = sumValX / sumVal;
                var yg = sumValY / sumVal;

                xc = x1 + xg;
                yc = y1 + yg;
                /* center of gravity found */

                if (xc - boxRadius < 0 || xc + boxRadius > width - 1 || yc - boxRadius < 0 || yc + boxRadius > height - 1)
                {
                    return false; /* prevent runtime errors near sides of images */
                }
            }

            /* check on hot pixels */
            if (signal_counter <= 1)
            {
                return false; /*one hot pixel*/
            }
            boxRadius = nextRadius;
        } while (!boxed && boxRadius > 1); /*loop and reduce aperture radius until star is boxed*/

        boxRadius += 2; /* add some space */

        // The centroid is a sub-pixel position, so every sample is a sub-pixel interpolation
        // rather than a pixel lookup. The aperture lies within this square, whose rows run along x.
        side = boxRadius + boxRadius + 1;
        Span<float> samples = stackalloc float[side * side];
        SampleSquare(plane, width, height, xc, yc, boxRadius, samples);

        // Build signal histogram from center of gravity
        Span<int> distance_histogram = stackalloc int[boxRadius + 1]; // this has a fixed upper bound
        distance_histogram.Clear(); // counted into, and [SkipLocalsInit] leaves the stack as it was

        var valMax = 0.0f;
        /* 3 * sd should be signal; the largest float that is no more than that as a double, for what is over the one is over the other */
        var signal = (float)(3.0 * sd_bg);
        signal = signal > 3.0 * sd_bg ? MathF.BitDecrement(signal) : signal;
        for (var j = -boxRadius; j <= boxRadius; j++)
        {
            ReadOnlySpan<float> row = samples.Slice((j + boxRadius) * side, side);
            for (var i = 0; i < side; i += 4)
            {
                for (var hits = FourOver(row[i..], bg, signal); hits != 0; hits &= hits - 1)
                {
                    var column = i + BitOperations.TrailingZeroCount(hits);
                    var distance = (int)MathF.Round(MathF.Sqrt((column - boxRadius) * (column - boxRadius) + j * j)); /* distance from gravity center */
                    if (distance <= boxRadius) /* build histogram for circle with radius boxRadius */
                    {
                        distance_histogram[distance]++; /* build distance histogram up to circle with diameter rs */
                        valMax = MathF.Max(valMax, row[column] - bg); /* record the peak value of the star */
                    }
                }
            }
        }

        var distance_top_value = 0;
        var histStart = false;
        var illuminated_pixels = 0;
        do
        {
            r_aperture++;
            illuminated_pixels += distance_histogram[r_aperture];
            if (distance_histogram[r_aperture] > 0)
            {
                /* Only start hunting for the outer edge once some signal has been seen: a
                   defocused star imaged through a central obstruction is dark in the middle,
                   so an empty innermost bin is not the edge. */
                histStart = true;
            }

            if (distance_top_value < distance_histogram[r_aperture])
            {
                /* Peak annulus population, which approaches 2*pi*r for an evenly illuminated
                   defocused disk; the loop exit compares later annuli against it. */
                distance_top_value = distance_histogram[r_aperture];
            }
            /* find a distance where there is no pixel illuminated, so the border of the star image of interest */
        } while (r_aperture < boxRadius && (!histStart || distance_histogram[r_aperture] > 0.1f * distance_top_value));

        if (r_aperture >= boxRadius)
        {
            return false; /* star is equal or larger then box, abort */
        }

        if (r_aperture > 2)
        {
            /* if more than 35% surface is illuminated */
            var r_aperture2_2 = 2 * r_aperture - 2;
            if (illuminated_pixels < 0.35f * (r_aperture2_2 * r_aperture2_2))
            {
                return false; /* not a star disk but stars, abort */
            }
        }

        // Get HFD, the radial profile (for FWHM) and second-order moments (for ellipticity).
        var totalFlux = 0.0f;
        var sumValR = 0.0f;
        // Second moments accumulate only positive-flux pixels around
        // the centroid. Doubles because i*i*val products on a bright
        // star can overflow float precision before normalisation.
        double sumPosFlux = 0, sumMxx = 0, sumMyy = 0, sumMxy = 0;

        // Azimuthally averaged radial profile, as flux and weight per integer radius. Bins
        // 0..r_aperture are complete annuli (a circle of radius <= r_aperture fits inside the
        // square being walked); the one extra bin catches the fractional spill from the outermost
        // samples and is corner-only, so it is used to interpolate against but never as a result.
        Span<float> profileFlux = stackalloc float[r_aperture + 2];
        Span<float> profileWeight = stackalloc float[r_aperture + 2];
        // Required: both spans are accumulated into, never fully written, and this method is
        // [SkipLocalsInit], so without it every star would start from whatever the stack held.
        profileFlux.Clear();
        profileWeight.Clear();

        // Column by column, for the sums are floats and depend on the order.
        for (var i = -r_aperture; i <= r_aperture; i++)
        {
            for (var j = -r_aperture; j <= r_aperture; j++)
            {
                var val = samples[((j + boxRadius) * side) + i + boxRadius] - bg;
                var r = MathF.Sqrt(i * i + j * j); /* distance from the centroid */
                totalFlux += val;   /* total star flux */
                sumValR += val * r; /* flux-weighted radius; the HFD approximation below inverts it */

                // Split each sample between the two bracketing integer radii in proportion to its
                // fractional radius. That makes the profile piecewise-linear in r instead of a
                // histogram, which is what lets the half-maximum crossing be interpolated: an
                // integer bin count is exactly what used to quantise FWHM.
                var rFloor = (int)r;
                if (rFloor <= r_aperture)
                {
                    var frac = r - rFloor;
                    profileFlux[rFloor] += val * (1f - frac);
                    profileWeight[rFloor] += 1f - frac;
                    profileFlux[rFloor + 1] += val * frac;
                    profileWeight[rFloor + 1] += frac;
                }

                if (val > 0f)
                {
                    // i = dx, j = dy.
                    sumPosFlux += val;
                    sumMxx += (double)val * i * i;
                    sumMyy += (double)val * j * j;
                    sumMxy += (double)val * i * j;
                }
            }
        }

        var flux = MathF.Max(totalFlux, 0.00001f); /* prevent dividing by zero or negative values */
        var hfd = MathF.Max(0.7f, 2 * sumValR / flux);
        var star_fwhm = HalfMaxDiameter(profileFlux, profileWeight, valMax * 0.5f, r_aperture);

        // Moment-based ellipticity from the 2x2 flux-weighted second-
        // moment matrix [[Mxx, Mxy], [Mxy, Myy]] (each normalised by
        // total positive flux). Eigenvalues a², b² are the variances
        // along major/minor axes; ellipticity e = sqrt(1 - b²/a²) gives
        // 0 for a round star, ~0.866 for 2:1 elongation, → 1 for a line.
        // Clamped to [0, 1] to absorb rounding artefacts on near-circular
        // fits where b² can land slightly negative.
        var ellipticity = 0f;
        if (sumPosFlux > 0)
        {
            var mxx = sumMxx / sumPosFlux;
            var myy = sumMyy / sumPosFlux;
            var mxy = sumMxy / sumPosFlux;
            var halfTrace = (mxx + myy) * 0.5;
            var halfDiff = (mxx - myy) * 0.5;
            var disc = Math.Sqrt(halfDiff * halfDiff + mxy * mxy);
            var a2 = halfTrace + disc;
            var b2 = halfTrace - disc;
            if (a2 > 1e-10)
            {
                var ratio = Math.Max(0.0, b2 / a2);
                ellipticity = (float)Math.Sqrt(Math.Max(0.0, 1.0 - ratio));
            }
        }

        // SNR for the shot-noise-limited and sky-limited cases together:
        //   snr = flux / sqrt(flux + r^2 * pi * sd^2)
        // where flux is the signal above 3*sd and the second term is the background variance over
        // the measurement aperture. Assumes Poisson statistics on ADU counts at unity gain
        // (ADU/e- = 1); see https://en.wikipedia.org/wiki/Signal-to-noise_ratio_(imaging) .
        // For [0,1]-normalised images, flux and sd are scaled back to the ADU range first, or the
        // shot-noise term would be meaningless.
        // Scale-invariant SNR: unit-referred samples are lifted to ADU so the thresholds below mean
        // the same thing on a [0,1] master as on a raw ADU frame. Asks Image for the verdict -- this
        // was a THIRD spelling of it, and being the one inside AnalyseStar it is the one that decides
        // whether a star survives, so a frame could pass the histogram gate and still detect nothing.
        var aduScale = IsUnitReferred ? ushort.MaxValue : 1.0f;
        var aduFlux = flux * aduScale;
        var aduSdBg = sd_bg * aduScale;
        var snr = aduFlux / MathF.Sqrt(aduFlux + r_aperture * r_aperture * MathF.PI * aduSdBg * aduSdBg);

        star = new ImagedStar(hfd, star_fwhm, snr, flux, xc, yc, ellipticity, bg);
        context = new StarMeasurementContext(bg, sd_bg, r_aperture);
        return true;
    }

    // How far from what the caller knows of the sky the annulus' own is looked for, in its noise: a median of ninety pixels lies within a seventh of one, and the sky round a candidate has more in it than noise.
    private const float AnnulusReach = 0.6f;

    /// <summary>The annulus about the detection's own box.</summary>
    private static readonly ImmutableArray<(int Y, int X)> Annulus = AnnulusOf(BoxRadius);

    // The pixels just outside of a circle, a circular area typically one pixel wide, by how far they lie from its middle, row by row.
    private static ImmutableArray<(int Y, int X)> AnnulusOf(int boxRadius)
    {
        var annulus = ImmutableArray.CreateBuilder<(int Y, int X)>();
        for (var i = -boxRadius - 1; i <= boxRadius + 1; i++)
        {
            for (var j = -boxRadius - 1; j <= boxRadius + 1; j++)
            {
                var distance = i * i + j * j; /*working with sqr(distance) is faster then applying sqrt*/
                if (distance > boxRadius * boxRadius && distance <= (boxRadius + 1) * (boxRadius + 1))
                {
                    annulus.Add((i, j));
                }
            }
        }
        return annulus.ToImmutable();
    }

    /// <summary>Of the first four values, or as many as there are, those that stand more than <paramref name="least"/> over <paramref name="sky"/>, a bit each. What is no number does not.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint FourOver(ReadOnlySpan<float> values, float sky, float least)
    {
        if (Vector128.IsHardwareAccelerated && values.Length >= Vector128<float>.Count)
        {
            return Vector128.GreaterThan(Vector128.Create(values) - Vector128.Create(sky), Vector128.Create(least)).ExtractMostSignificantBits();
        }
        var bits = 0u;
        for (var i = 0; i < Math.Min(4, values.Length); i++)
        {
            bits |= values[i] - sky > least ? 1u << i : 0u;
        }
        return bits;
    }

    // Of a row of bits the ones from a first to a last, as far as they lie in the word that is asked for.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong BitsBetween(int first, int last, int word)
    {
        var (from, to) = (Math.Max(first - (64 * word), 0), Math.Min(last - (64 * word), 63));
        return from > to ? 0UL : ulong.MaxValue >> (63 - to + from) << from;
    }

    /// <summary>
    /// The samples (<see cref="SubpixelValue(ReadOnlySpan{float}, int, int, float, float)"/>) of a square about a place between the pixels, at whole steps from it, its rows along x. Where each of them has four pixels with
    /// numbers round it, which is nearly everywhere, four are taken at once by the same arithmetic.
    /// </summary>
    /// <param name="plane">The plane, row by row.</param>
    /// <param name="width">How many pixels a row has.</param>
    /// <param name="height">How many rows there are.</param>
    /// <param name="xc">The middle of the square.</param>
    /// <param name="yc">The same down the plane.</param>
    /// <param name="radius">How many steps it reaches to every side.</param>
    /// <param name="samples">Takes them, row by row.</param>
    internal static void SampleSquare(ReadOnlySpan<float> plane, int width, int height, float xc, float yc, int radius, Span<float> samples)
    {
        var side = (2 * radius) + 1;
        if (TrySampleSquare(plane, width, height, xc, yc, radius, samples))
        {
            return;
        }
        for (var j = 0; j < side; j++)
        {
            for (var i = 0; i < side; i++)
            {
                samples[(j * side) + i] = SubpixelValue(plane, width, height, xc + (i - radius), yc + (j - radius));
            }
        }
    }

    [SkipLocalsInit]
    private static bool TrySampleSquare(ReadOnlySpan<float> plane, int width, int height, float xc, float yc, int radius, Span<float> samples)
    {
        var side = (2 * radius) + 1;
        if (!Vector128.IsHardwareAccelerated || !(xc - radius >= 0f && yc - radius >= 0f && xc + radius + 1f < width && yc + radius + 1f < height))
        {
            return false;
        }
        Span<float> x_frac = stackalloc float[side];
        var first = (int)(xc - radius);
        for (var i = 0; i < side; i++)
        {
            var x = xc + (i - radius);
            if ((int)x != first + i)
            {
                // Rounded on to the next pixel, for a float has fewer places after the point past a power of two.
                return false;
            }
            x_frac[i] = x - (int)x;
        }
        // 0 as long as every sample is a finite number, which it is only of four of them.
        var isNone = Vector128<float>.Zero;
        for (var j = 0; j < side; j++)
        {
            var y = yc + (j - radius);
            var y_frac = y - (int)y;
            var top = plane.Slice(((int)y * width) + first, side + 1);
            var bottom = plane.Slice((((int)y + 1) * width) + first, side + 1);
            var row = samples.Slice(j * side, side);
            var i = 0;
            for (; i + Vector128<float>.Count <= side; i += Vector128<float>.Count)
            {
                var x = Vector128.Create<float>(x_frac[i..]);
                var rest = Vector128<float>.One - x;
                var sample = Vector128.Create(top[i..]) * rest * (1 - y_frac)
                    + Vector128.Create(top[(i + 1)..]) * x * (1 - y_frac)
                    + Vector128.Create(bottom[i..]) * rest * y_frac
                    + Vector128.Create(bottom[(i + 1)..]) * x * y_frac;
                isNone |= sample - sample;
                sample.CopyTo(row[i..]);
            }
            for (; i < side; i++)
            {
                row[i] = top[i] * (1 - x_frac[i]) * (1 - y_frac)
                    + top[i + 1] * x_frac[i] * (1 - y_frac)
                    + bottom[i] * (1 - x_frac[i]) * y_frac
                    + bottom[i + 1] * x_frac[i] * y_frac;
                isNone |= Vector128.CreateScalar(row[i] - row[i]);
            }
        }
        return isNone == Vector128<float>.Zero;
    }

    /// <summary>
    /// Full width at half maximum, as twice the radius at which the azimuthally averaged radial
    /// profile falls through <paramref name="halfMax"/>, linearly interpolated between the two
    /// bracketing integer radii. Returns 0 when no radius is above half maximum (nothing
    /// measurable), and the aperture diameter when the profile never descends through it.
    /// </summary>
    /// <remarks>
    /// <para><b>Why not the area of the above-half-maximum pixels.</b> Counting samples above half
    /// maximum and inverting the disc area (<c>2*sqrt(count/pi)</c>, the classical recipe, and what
    /// this measured until 2026-08-11) makes FWHM a function of an INTEGER, so it can only ever
    /// take the values <c>2*sqrt(n/pi)</c>: 2.257, 2.523, 2.764, 2.985, 3.192, ... A step of about
    /// 0.2 px at the sizes a typical rig delivers is coarser than the seeing variation being
    /// measured, and the effect is not subtle. Measured over 5,984 registered subs of the 2025-2026
    /// archive, the per-sub median FWHM was the SAME NUMBER (2.523 px, i.e. n = 5) at the 5th, 25th,
    /// 50th and 75th percentile, and the field-radius profile it feeds could not resolve
    /// centre-to-corner PSF growth on four of five optical trains. HFD, being flux-weighted, was
    /// continuous over the same population (2.313 to 3.735 px).</para>
    /// <para>Interpolating a crossing instead costs one extra pair of accumulators, reuses the
    /// radius the HFD sum already computes, and yields a continuous estimate.</para>
    /// <para><b>Scanning outward for the OUTERMOST radius above half maximum is load-bearing.</b> A
    /// heavily defocused star imaged through a central obstruction has an annular profile that dips
    /// in the middle, so the first descending crossing would report the central hole rather than the
    /// star. Taking the last bin above half maximum measures the outer width, which is what FWHM
    /// means for such a profile.</para>
    /// </remarks>
    internal static float HalfMaxDiameter(ReadOnlySpan<float> profileFlux, ReadOnlySpan<float> profileWeight, float halfMax, int rAperture)
    {
        var last = -1;
        for (var k = 0; k <= rAperture; k++)
        {
            if (profileWeight[k] > 0f && profileFlux[k] / profileWeight[k] > halfMax)
            {
                last = k;
            }
        }

        if (last < 0)
        {
            // Nothing above half maximum inside the aperture, which is not a thin star -- it is a
            // CONTAMINATED measurement. valMax is the peak over the larger box, so a zero here says
            // the brightest pixel in the box is at least twice this star's own central value, i.e. a
            // much brighter neighbour is sitting inside the aperture and dragging the centroid with
            // it. Measured on the RGGB fixture: 30 of 3,013 accepted stars, and one of them
            // (1564.30, 1195.87) sat at the exact midpoint of two real stars 11.9 px apart, carrying
            // HFD 12.26 against a frame median of 2.40 and an ellipticity of 0.94 -- a line, not a
            // star. DetectStarsAsync therefore refuses FWHM == 0 rather than recording it; the two
            // real stars are then both measured on their own.
            return 0f;
        }

        var inner = profileFlux[last] / profileWeight[last];
        if (profileWeight[last + 1] <= 0f)
        {
            return 2f * rAperture;
        }

        var outer = profileFlux[last + 1] / profileWeight[last + 1];
        var drop = inner - outer;
        if (drop <= 0f)
        {
            // Profile still at or above half maximum at the aperture edge: the star fills the
            // aperture, so the aperture diameter is the best available lower bound.
            return 2f * rAperture;
        }

        return 2f * (last + (inner - halfMax) / drop);
    }
}
