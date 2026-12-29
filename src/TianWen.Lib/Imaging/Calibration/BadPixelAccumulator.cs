using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using TianWen.Lib.Stat;

namespace TianWen.Lib.Imaging.Calibration
{
    /// <summary>
    /// Session-derived bad-pixel map: accumulates per-pixel outlier PERSISTENCE across a group's
    /// own calibrated lights, in SENSOR space, and flags the pixels that are outliers in nearly
    /// every frame. The registration transforms are consulted only to prove the session moved.
    ///
    /// <para><b>Why the dark is not enough.</b> A dark-derived mask
    /// (<see cref="BadPixelDetection.BuildMaskFromDark"/>) can only flag pixels hot IN THAT DARK,
    /// and the measured A/B said that is not the population that matters: at sigma 8 with the
    /// converged iterative loop, residual hot-pixel clusters in a drizzled master went 52 to 35 and
    /// six survived byte-identically, meaning those pixels were never flagged at all. The dark was
    /// 120s/-10C against 60s/-5C lights, and many defects are non-linear or telegraph-unstable, so
    /// no dark at any settings describes them. The lights themselves do.</para>
    ///
    /// <para><b>The separation mechanism, which registration hands over for free:</b> a STAR is
    /// fixed in sky space, so under dither (or drift) it lands on other sensor pixels from frame to
    /// frame; a DEFECT is fixed in sensor space, so it is an outlier at the SAME sensor pixel in
    /// nearly all of them. Count per-frame local outliers per sensor pixel and threshold on the
    /// fraction of frames. A night need not move much for that: a map is built with up to
    /// <see cref="MostInOnePlace"/> of the frames showing the sky in one place, so a star can sit on
    /// one photosite in most of them. What keeps it out then is that the strong vote's bar
    /// (<see cref="MinOutlierFraction"/>) is above that share, and that the weak vote, whose bar
    /// (<see cref="MinWeakOutlierFraction"/>) can be below it, is cast only for a pixel that stands
    /// alone in its frame (<see cref="Beside"/>).</para>
    ///
    /// <para><b>The per-frame outlier test</b> compares each pixel against the median of its 8
    /// same-CFA-subplane neighbours (offset <c>step</c> = 2 on an RGGB mosaic, 1 on mono -- a
    /// cross-plane neighbourhood would make every pixel of a colour-separated scene an "outlier"),
    /// at a threshold of sigma * 1.4826 * the subplane's own strided MAD. The scene's structure
    /// inflates that MAD relative to pure pixel noise, which errs in the safe direction: the
    /// per-frame test only needs to be strong enough that random noise cannot repeat at the same
    /// pixel in 80% of frames, because PERSISTENCE is what carries the specificity here.</para>
    ///
    /// <para><b>Degenerate case:</b> a session that shows the sky in one place through too many of its frames (no dither, no
    /// drift) cannot separate the two populations by this method, so <see cref="BuildMask"/> refuses (returns null) above
    /// <see cref="MostInOnePlace"/> of them and the caller falls back to the dark-derived mask. The precondition is
    /// self-consistent: dither is also what makes a defect visible as a drizzled cluster in the first place.</para>
    /// </summary>
    public sealed class BadPixelAccumulator(float outlierSigma = BadPixelAccumulator.DefaultOutlierSigma)
    {
        /// <summary>Per-frame outlier threshold in Gaussian sigmas of the subplane MAD, matching
        /// the dark detector's <c>sigmaThreshold</c> unit so both producers share the caller's one
        /// <c>HotPixelSigma</c> knob.</summary>
        public const float DefaultOutlierSigma = 8f;

        /// <summary>
        /// Fraction of accumulated frames a pixel must be an outlier in to be flagged. 0.8 leaves
        /// slack for the frames where a dithered star happens to sit on the pixel, a cloud flattens
        /// the scene, or clipping hides the defect. A star stands on one sensor pixel in no more frames
        /// than show the sky in one place, which <see cref="BuildMask"/> holds to <see cref="MostInOnePlace"/>,
        /// below this bar but not far below it. The weak vote's bar is lower (<see cref="MinWeakOutlierFraction"/>).
        /// </summary>
        public const float MinOutlierFraction = 0.8f;

        /// <summary>Below this many accumulated frames a persistence fraction is too coarse to
        /// mean anything (at 8 frames the 0.8 bar is 7 of 8, one noise hit from either verdict), so
        /// <see cref="BuildMask"/> refuses and the caller falls back to the dark-derived mask.</summary>
        public const int MinFramesForMask = 10;

        /// <summary>
        /// The most of the frames that may show the sky in one place (within <see cref="OnePlacePx"/>, <see cref="InOnePlace"/>) for stars to be told from defects: a star
        /// stands on one photosite in as many of them. What keeps the others apart is that a defect stands alone (<see cref="Beside"/>); a star too faint for that needs the night to move.
        /// </summary>
        /// <remarks>
        /// It used to be asked how far the frames spread, root mean square, at least 3 px, and a few frames far off answer that for all the others, as does a night in two clumps:
        /// the ASI533 night of Orion of 2022-12-03 has 17 of its 35 frames in one place and the rest 41 px off, a spread of 104 px.
        /// </remarks>
        public const float MostInOnePlace = 0.7f;

        /// <summary>How near two frames show the sky to be in one place, in photosites: as far from a bright star's middle as it still stands out of its neighbours.</summary>
        public const float OnePlacePx = 2f;

        /// <summary>
        /// The WEAK vote's per-frame threshold, in sigmas of the frame's own LOCAL residual (a pixel against the
        /// median of its 8 same-subplane neighbours), with <see cref="MinWeakOutlierFraction"/> its persistence.
        ///
        /// <para><b>What the strong vote cannot see.</b> A photosite 2 to 3 sigma warm in every sub is never an
        /// outlier at the caller's sigma (4 to 8) in any one of them, so it never votes, while across 90 subs the
        /// same pixel stands about 20 sigma out. Under small dithers it then lands on the same few output cells
        /// for frames at a time and wins rejection there: on the SV605CC nights of 2026-09-12 and 2026-10-17
        /// (dithers of 3 to 5 px every third sub, the whole night within 13 x 17 px) the masters carried coloured
        /// blotches the shape of the dither path, after both masks had run.</para>
        ///
        /// <para><b>Why a second vote and not a mean.</b> A star crossing a pixel in a third of the frames moves
        /// a mean by a third of its core, so a mean flags stars; a vote counts it as a third of the frames
        /// whatever its brightness. At 1.5 sigma pure noise votes in about 7 % of frames and a pixel 2 sigma warm
        /// in about 69 %; <see cref="MinWeakOutlierFraction"/> sits between them with room on both sides. It does
        /// not keep every star out: a map is built with up to <see cref="MostInOnePlace"/> of the frames in one
        /// place, and between the two fractions only the guard that a defect stands alone (<see cref="Beside"/>)
        /// keeps a star out of the map.</para>
        ///
        /// <para><b>Why the LOCAL residual's spread.</b> The strong vote scales by the MAD of the frame's values,
        /// which a nebula or a gradient inflates several-fold (deliberately: it errs safe). A weak vote on that
        /// scale would miss exactly the faint warm pixels it is for, so it reads the spread of the residuals
        /// themselves, which is the pixel noise.</para>
        /// </summary>
        public const float WeakOutlierSigma = 1.5f;

        /// <summary>Fraction of accumulated frames a pixel must be a WEAK outlier in (<see cref="WeakOutlierSigma"/>),
        /// raised for a short session by <see cref="WeakRequiredCount"/>.</summary>
        public const double MinWeakOutlierFraction = 0.6;   // double: 0.6f * 90 rounds up to 55

        /// <summary>How often pure noise casts a weak vote: a residual past <see cref="WeakOutlierSigma"/> either way,
        /// 2 * (1 - Phi(1.5)) for Gaussian noise.</summary>
        internal const double NoiseWeakVoteRate = 0.1336;

        /// <summary>The chance a pure-noise pixel may have of reaching the weak vote's count: under one false flag on
        /// a ten-megapixel sensor.</summary>
        internal const double WeakVoteFalseFlagRate = 1e-8;

        /// <summary>
        /// The weak vote's required count: <see cref="MinWeakOutlierFraction"/> of the frames, or more where that many
        /// is within noise's reach. On 90 frames 60 % is 54 and noise reaches about 35 at the
        /// <see cref="WeakVoteFalseFlagRate"/>; on 12 frames 60 % is 8 and noise reaches 8 often enough to flag a pixel of
        /// a few thousand, so it takes 11.
        /// </summary>
        internal static int WeakRequiredCount(int frames)
        {
            var byFraction = (int)Math.Ceiling(MinWeakOutlierFraction * frames);
            // P(Binomial(frames, NoiseWeakVoteRate) >= k), summed from k = frames down, in log space for the binomial.
            var logP = Math.Log(NoiseWeakVoteRate);
            var logQ = Math.Log(1 - NoiseWeakVoteRate);
            var logChoose = 0.0;   // log C(frames, frames)
            var tail = 0.0;
            for (var k = frames; k >= 0; k--)
            {
                tail += Math.Exp(logChoose + (k * logP) + ((frames - k) * logQ));
                if (tail >= WeakVoteFalseFlagRate)
                {
                    return Math.Max(byFraction, k + 1);
                }
                logChoose += Math.Log((double)k / (frames - k + 1));   // C(n, k-1) = C(n, k) * k / (n - k + 1)
            }
            return byFraction;
        }

        /// <summary>
        /// The side, in photosites, of the blocks whose own grain is read, and how far over what their light explains it has to be before it counts: a block's reading errs
        /// by some 7 %, and the greatest of nine is taken.
        /// </summary>
        /// <remarks>
        /// <para>Both votes used to measure a photosite in the frame's own grain, which is the dark sky's. A bright nebula's is many times that, so a photosite there that has nothing
        /// wrong with it stood out in most frames: the maps of three nights of Orion held 64 to 130 of a thousand photosites on its core and 0 to 3 on dark sky, and the drizzle
        /// of the Large Magellanic Cloud of 2021-12-29 had nothing left to put on the core of the Tarantula in places (2026-12-27). So both bars grow with the grain, in two steps.</para>
        /// <para>With the light, as a photon count's grain does (<see cref="SubplaneGrain"/>), and then with what is left of the grain round the photosite, which is the nebula's own
        /// structure on a night that moves little. Of what that Magellanic Cloud's map held on the brightest 500th of the frame 1 % was known to the dark, against 91 % on the dark half of
        /// it: 41 of a thousand photosites there with one bar for all, 13 with the light's, 0.9 with both, and on the dark half 0.48 and 0.44.</para>
        /// </remarks>
        private const int GrainBlock = 32;

        private const float GrainCounts = 1.3f;

        /// <summary>Stride (in subplane units) of the sample the per-subplane MAD is estimated
        /// from, mirroring <see cref="BadPixelDetection"/>'s strided estimation.</summary>
        private const int StatStride = 8;

        /// <summary>Conventional MAD-to-Gaussian-sigma factor (see <see cref="BadPixelDetection"/>).</summary>
        private const float GaussianFactor = 1.4826f;

        private readonly float _outlierSigma = outlierSigma;
        private ushort[]? _counts;
        private ushort[]? _weakCounts;
        private int _width;
        private int _height;
        private int _skippedFrames;

        /// <summary>Frames whose outliers were accumulated. The denominator of the persistence
        /// fraction.</summary>
        public int FramesAccumulated { get; private set; }

        /// <summary>
        /// Accumulates one calibrated frame's local outliers, in sensor space. Call once per light,
        /// with the SAME calibration the integration will use, before any debayer or warp. Frames
        /// that cannot participate (multi-channel, mismatched geometry, or a degenerate noise
        /// estimate) are skipped and counted; they neither accumulate nor inflate the denominator.
        /// </summary>
        public void Accumulate(Image calibrated) => Add(VotesOf(calibrated, _outlierSigma));

        /// <summary>
        /// Counts one frame's votes (<see cref="VotesOf"/>). Quick, and not to be called for two frames at once: a pass that reads several frames at the same time
        /// reads their votes there and adds them here one after another. The counts are sums, so their order changes nothing.
        /// </summary>
        /// <param name="votes">The frame's votes, or null for a frame that has no single plane to vote on.</param>
        internal void Add(BadPixelVotes? votes)
        {
            if (votes is null)
            {
                _skippedFrames++;
                return;
            }
            if (_counts is null)
            {
                (_width, _height) = (votes.Width, votes.Height);
                _counts = new ushort[_width * _height];
                _weakCounts = new ushort[_width * _height];
            }
            else if (votes.Width != _width || votes.Height != _height)
            {
                _skippedFrames++;
                return;
            }
            if (votes.Outliers is not { } outliers)
            {
                _skippedFrames++;
                return;
            }
            Count(outliers.Strong, _counts, _width);
            Count(outliers.Weak, _weakCounts ?? throw new InvalidOperationException("the weak counts are allocated with the strong ones"), _width);
            FramesAccumulated++;
        }

        // Rows partition the counts, so one frame's rows are counted in parallel and never race.
        private static void Count(BitMatrix votes, ushort[] counts, int width)
            => Parallel.For(0, votes.Rows, y =>
            {
                var rowBase = y * width;
                for (var x = votes.NextSetBit(y, 0); x >= 0; x = votes.NextSetBit(y, x + 1))
                {
                    counts[rowBase + x]++;
                }
            });

        /// <summary>
        /// What one frame says by itself: the photosites that stand out in it, strongly (<paramref name="outlierSigma"/>) and weakly (<see cref="WeakOutlierSigma"/>). It reads the
        /// frame and nothing else, so the votes of several frames are read at the same time. Null for a frame of more than one plane, or of more photosites than an array holds.
        /// </summary>
        internal static BadPixelVotes? VotesOf(Image calibrated, float outlierSigma)
        {
            if (calibrated.ChannelCount != 1)
            {
                return null;
            }
            var data = calibrated.GetChannelArray(0);
            var h = data.GetLength(0);
            var w = data.GetLength(1);
            if ((long)w * h > int.MaxValue)
            {
                return null;
            }

            // Same-subplane neighbours sit 2 px apart on an RGGB mosaic; anything else is a
            // single plane. (SensorType.Color frames are 3-channel and never reach here.)
            var step = calibrated.ImageMeta.SensorType == SensorType.RGGB ? 2 : 1;
            // Per-subplane outlier threshold DELTA (sigma * 1.4826 * strided MAD) for this frame.
            // Per subplane because the CFA planes sit at different levels (QE, filter bandpass, WB
            // of the scene) and share nothing but the sensor.
            var deltas = new float[step * step];
            var grains = new SubplaneGrain[step * step];
            for (var sy = 0; sy < step; sy++)
            {
                for (var sx = 0; sx < step; sx++)
                {
                    var mad = SubplaneStridedMad(data, sx, sy, step, w, h);
                    var grain = SubplaneStridedGrain(data, sx, sy, step, w, h);
                    if (!(mad > 0f) || !(grain.Bar > 0f))
                    {
                        // No usable noise scale on some subplane (uniform synthetic input); a
                        // frame we cannot judge must not vote.
                        return new BadPixelVotes(w, h, Outliers: null);
                    }
                    deltas[sy * step + sx] = outlierSigma * GaussianFactor * mad;
                    grains[sy * step + sx] = grain;
                }
            }

            var strong = new BitMatrix(h, w);
            var weak = new BitMatrix(h, w);
            // Each pixel's residual from its same-subplane neighbours' median, in units of its subplane's weak bar at that
            // light (so past 1 is a weak outlier), kept for the second pass, which reads a pixel's IMMEDIATE neighbours.
            using var residuals = ScratchMemory.Rent<float>(w * h);
            residuals.AsSpan().Fill(float.NaN);
            // Each row of the votes has words of its own, so the per-row writes never race. The border of
            // `step` px has no full neighbourhood and never votes (and so is never flagged).
            Parallel.For(step, h - step, y =>
            {
                var z = residuals.AsSpan();
                var rowBase = y * w;
                var rowSub = (y % step) * step;
                Span<float> n = stackalloc float[8];
                for (var x = step; x < w - step; x++)
                {
                    var v = data[y, x];
                    n[0] = data[y - step, x - step];
                    n[1] = data[y - step, x];
                    n[2] = data[y - step, x + step];
                    n[3] = data[y, x - step];
                    n[4] = data[y, x + step];
                    n[5] = data[y + step, x - step];
                    n[6] = data[y + step, x];
                    n[7] = data[y + step, x + step];
                    for (var i = 1; i < 8; i++)
                    {
                        var key = n[i];
                        var j = i - 1;
                        while (j >= 0 && n[j] > key)
                        {
                            n[j + 1] = n[j];
                            j--;
                        }
                        n[j + 1] = key;
                    }
                    var median = 0.5f * (n[3] + n[4]);
                    // A non-finite pixel is unusable by definition and counts as an outlier; a
                    // non-finite NEIGHBOUR makes the median NaN and every comparison false, so
                    // pixels bordering a NaN region simply never accumulate.
                    if (!float.IsFinite(v))
                    {
                        strong[y, x] = true;
                        weak[y, x] = true;
                    }
                    else
                    {
                        z[rowBase + x] = (v - median) / grains[rowSub + x % step].BarAt(median);
                    }
                }
            });
            // Second pass, with each bar raised by the grain round the photosite (GrainBlock): an outlier votes where it stands ALONE in this
            // frame (see Beside), a strong one for both.
            var raised = GrainOverTheFrames(residuals, w, h);
            var across = (w + GrainBlock - 1) / GrainBlock;
            Parallel.For(step, h - step, y =>
            {
                ReadOnlySpan<float> z = residuals.AsSpan();
                var rowBase = y * w;
                var rowSub = (y % step) * step;
                var rowBlock = y / GrainBlock * across;
                Span<float> n = stackalloc float[8];
                for (var x = step; x < w - step; x++)
                {
                    var off = MathF.Abs(z[rowBase + x]);
                    var bar = raised[rowBlock + (x / GrainBlock)];
                    if (!(off > bar))
                    {
                        continue;
                    }
                    var beside = Beside(z, rowBase + x, w, n);
                    if (beside.Off > MathF.Max(bar, LitShare * off))
                    {
                        continue;
                    }
                    var lattice = rowSub + (x % step);
                    if (off * grains[lattice].Bar > deltas[lattice] * bar)
                    {
                        strong[y, x] = true;
                    }
                    if (beside.Middle <= BlobShare * bar)
                    {
                        weak[y, x] = true;
                    }
                }
            });
            return new BadPixelVotes(w, h, (strong, weak));
        }

        // By block of the frame, how many times the frame's own the grain is, of the block and of those round it the greatest; 1 where it is about the frame's. The
        // residuals are in weak bars, so dark sky's middle one stands at 1 / (1.4826 * WeakOutlierSigma), on every lattice of a mosaic alike.
        private static float[] GrainOverTheFrames(ScratchMemory<float> residuals, int w, int h)
        {
            var (across, down) = ((w + GrainBlock - 1) / GrainBlock, (h + GrainBlock - 1) / GrainBlock);
            var own = new float[across * down];
            Parallel.For(0, down, by =>
            {
                ReadOnlySpan<float> z = residuals.AsSpan();
                Span<float> some = stackalloc float[GrainBlock * GrainBlock];
                for (var bx = 0; bx < across; bx++)
                {
                    var count = 0;
                    for (var y = by * GrainBlock; y < Math.Min(h, (by + 1) * GrainBlock); y++)
                    {
                        for (var x = bx * GrainBlock; x < Math.Min(w, (bx + 1) * GrainBlock); x++)
                        {
                            var v = z[(y * w) + x];
                            if (float.IsFinite(v))
                            {
                                some[count++] = MathF.Abs(v);
                            }
                        }
                    }
                    own[(by * across) + bx] = count == 0 ? 1f : StatisticsHelper.MedianFast(some[..count]) * GaussianFactor * WeakOutlierSigma;
                }
            });
            var raised = new float[own.Length];
            for (var by = 0; by < down; by++)
            {
                for (var bx = 0; bx < across; bx++)
                {
                    var most = 0f;
                    for (var y = Math.Max(0, by - 1); y <= Math.Min(down - 1, by + 1); y++)
                    {
                        for (var x = Math.Max(0, bx - 1); x <= Math.Min(across - 1, bx + 1); x++)
                        {
                            most = MathF.Max(most, own[(y * across) + x]);
                        }
                    }
                    raised[(by * across) + bx] = most > GrainCounts ? most : 1f;
                }
            }
            return raised;
        }

        /// <summary>
        /// What stands beside an outlier: of its 8 IMMEDIATE neighbours' residuals (each from its own subplane's neighbours, in its
        /// own subplane's weak bar, so the colours' levels cancel) the middle one, and the middle one of how far they lie off
        /// either way. A defect is one photosite and its neighbours read noise; a star lights the photosites beside its core, which on
        /// a mosaic are the other colours one pixel away, each the brightest of its own lattice there. An outlier votes where it stands ALONE:
        /// what lies beside it is off by no more than noise is, or than a tenth of what it is itself (<see cref="LitShare"/>), and for the weak vote the neighbours do
        /// not rise together (<see cref="BlobShare"/>). A neighbour with no residual (the border, a non-finite pixel) has no say in the first, and keeps the weak vote from being cast.
        /// </summary>
        /// <remarks>
        /// <para>Measured on the SV605CC Tarantula of 2026-10-17 (dithers of 3 px, the night within 13 x 17 px, a field of
        /// 5,000 stars), before the weak vote had its guard: of the photosites it added, 42 to 56 % per colour sat on a blob
        /// in the subs' median and 1 % were lone pixels, against 1.6 % on a blob for the masks before it. A faint star
        /// that barely moves all night is at the same photosite in most frames, and a vote alone cannot tell it from a
        /// defect. Its SAME-colour neighbours cannot either: they are 2 px away on a mosaic, where a 2.4 px star leaves
        /// a twelfth of its peak, so the test reads the photosites beside it. With the guard, the photosites added on
        /// a blob fell to 1 to 3 % (the old masks' own 1.6 %), the Tarantula master's pixels under half coverage from
        /// 5,572 to 127 (651 before the weak vote), its stars' median SNR back to 73.9; on the October Sculptor the
        /// weak vote then cuts the blotches' single-channel outliers by 35 to 39 % rather than 60 to 79 % unguarded,
        /// the rest being photosites that read as a blob in their own frames, which is what a faint star does.
        /// Counting a frame's blob verdict apart and disqualifying only a mostly-blob pixel was worse on both: 27 to
        /// 44 % of the added on a blob, the same Sculptor cut.</para>
        /// <para>The strong vote had none until 2026-12-27, and the edges of burnt-out stars passed it wherever the night moved by less than such a star is wide: on the Large
        /// Magellanic Cloud of 2021-12-29 it added 1,027 photosites that the dark does not know, 99.6 % of them on stars, where 3 % would be by chance. They stand between
        /// neighbours that lie far off both ways, so their middle one says nothing, and passed the weak vote's guard too. The two maps of that night and of Orion's in two clumps (2022-12-03) held 8,424 and
        /// 4,506 photosites, 4,942 and 768 of them known to the night's own dark; with bars that grow with the grain and this guard they hold 4,290 and 762, and the dark knows 4,236 and 744 of them.</para>
        /// </remarks>
        private static (float Middle, float Off) Beside(ReadOnlySpan<float> z, int index, int w, Span<float> n)
        {
            n[0] = z[index - w - 1];
            n[1] = z[index - w];
            n[2] = z[index - w + 1];
            n[3] = z[index - 1];
            n[4] = z[index + 1];
            n[5] = z[index + w - 1];
            n[6] = z[index + w];
            n[7] = z[index + w + 1];
            var middle = 0f;
            foreach (ref var v in n)
            {
                if (!float.IsFinite(v))
                {
                    (v, middle) = (0f, float.NaN);
                }
            }
            n.Sort();
            middle += 0.5f * (n[3] + n[4]);
            foreach (ref var v in n)
            {
                v = MathF.Abs(v);
            }
            n.Sort();
            return (middle, 0.5f * (n[3] + n[4]));
        }

        /// <summary>How far off the photosites beside an outlier may lie, of what it is off itself, for it to be a defect. A very hot photosite spills some
        /// hundredths of its charge to its neighbours; a star leaves a fifth of its peak there however sharp it is.</summary>
        internal const float LitShare = 0.1f;

        /// <summary>The median of a weak outlier's immediate neighbours' residuals, in their weak bars, above which it
        /// sits in a blob (a star) rather than alone (a defect). A star's neighbours read about half its core; noise's
        /// median of 8 rarely passes half a weak bar.</summary>
        internal const float BlobShare = 0.5f;

        /// <summary>A gap between two subs longer than this starts another night (<see cref="Nights{T}"/>).</summary>
        public static readonly TimeSpan NightGap = TimeSpan.FromHours(6);

        /// <summary>
        /// Numbers the nights of a frame set, 0 upward in time: runs of subs no gap longer than <see cref="NightGap"/>
        /// separates. A stack of several nights builds one map per night and takes their union.
        /// </summary>
        /// <remarks>
        /// Persistence is a fraction of the frames voting, so over two nights a photosite warm on only one of them
        /// stands out in that night's share of the frames and falls under both votes: the SV605CC Sculptor of
        /// 2026-09-12 and 2026-10-17 stacked together left 96 photosites unmasked that one night's own map had caught
        /// (65 of October's, 31 of September's), and each drew a trail of dots, its night's dither path.
        /// </remarks>
        public static Dictionary<T, int> Nights<T>(IEnumerable<T> frames, Func<T, DateTimeOffset> start) where T : notnull
        {
            var nights = new Dictionary<T, int>();
            var night = -1;
            DateTimeOffset? last = null;
            foreach (var frame in frames.OrderBy(start))
            {
                var at = start(frame);
                if (last is not { } previous || at - previous > NightGap)
                {
                    night++;
                }
                nights[frame] = night;
                last = at;
            }
            return nights;
        }

        /// <summary>
        /// The greatest share of the frames that show the sky within <see cref="OnePlacePx"/> of where one of them does: 1 for a night that never moved, a part of one for a night
        /// that did. Asked at the frame's middle, its corners and the middles of its sides, for a turning field stands still about one point alone.
        /// </summary>
        public static float InOnePlace(IReadOnlyList<Matrix3x2> transforms, int width, int height)
        {
            if (transforms.Count == 0)
            {
                return 1f;
            }
            var at = new Vector2[transforms.Count];
            var most = 0;
            for (var point = 0; point < 9; point++)
            {
                var photosite = new Vector2(point % 3 * 0.5f * width, point / 3 * 0.5f * height);
                for (var i = 0; i < at.Length; i++)
                {
                    at[i] = Vector2.Transform(photosite, transforms[i]);
                }
                foreach (var one in at)
                {
                    var near = 0;
                    foreach (var other in at)
                    {
                        near += Vector2.DistanceSquared(one, other) <= OnePlacePx * OnePlacePx ? 1 : 0;
                    }
                    most = Math.Max(most, near);
                }
            }
            return (float)most / transforms.Count;
        }

        /// <summary>
        /// Builds the sensor-space mask from the accumulated counts, or refuses with a logged
        /// reason (returns null) when the result would not be trustworthy: too few frames, a
        /// session that shows the sky in one place through more of its frames than
        /// <see cref="MostInOnePlace"/>, or a flagged fraction past
        /// <see cref="BadPixelDetection.DefaultMaxMaskedFraction"/> (no plausible defect population
        /// is that large, so something else -- pattern noise, an ultra-dense star field on a barely
        /// moved session -- is being flagged). On refusal the caller falls back to the dark mask.
        /// </summary>
        /// <param name="transforms">The registered sensor-to-reference transforms of the matched
        /// frames; only how many of them show the sky in one place is read (<see cref="InOnePlace"/>).</param>
        /// <param name="logger">Receives one line stating the verdict either way.</param>
        /// <param name="context">Optional log prefix (the dataset path tags its session id).</param>
        /// <returns>A single-element array (the mask is sensor-space, matching the one-channel raw
        /// CFA the drizzle kernel consumes) or null.</returns>
        public BitMatrix[]? BuildMask(IReadOnlyList<Matrix3x2> transforms, ILogger? logger = null, string? context = null)
        {
            var tag = context is null ? "" : $"[{context}] ";
            if (_counts is null || FramesAccumulated < MinFramesForMask)
            {
                logger?.LogInformation(
                    "  {Tag}registration bad-pixel map: only {Frames} usable frame(s) (< {Min}); falling back to the dark-derived mask",
                    tag, FramesAccumulated, MinFramesForMask);
                return null;
            }
            var inOnePlace = InOnePlace(transforms, _width, _height);
            if (inOnePlace > MostInOnePlace)
            {
                logger?.LogInformation(
                    "  {Tag}registration bad-pixel map: {Share:P0} of the frames show the sky in one place (> {Most:P0}), where stars cannot be told from defects by persistence; falling back to the dark-derived mask",
                    tag, inOnePlace, MostInOnePlace);
                return null;
            }

            var required = (int)MathF.Ceiling(MinOutlierFraction * FramesAccumulated);
            var weakRequired = WeakRequiredCount(FramesAccumulated);
            var counts = _counts;
            var weakCounts = _weakCounts ?? throw new InvalidOperationException("the weak counts are allocated with the strong ones");
            var mask = new BitMatrix(_height, _width);
            var flagged = 0L;
            var weakOnly = 0L;
            for (var y = 0; y < _height; y++)
            {
                var rowBase = y * _width;
                for (var x = 0; x < _width; x++)
                {
                    var strong = counts[rowBase + x] >= required;
                    if (strong || weakCounts[rowBase + x] >= weakRequired)
                    {
                        mask[y, x] = true;
                        flagged++;
                        weakOnly += strong ? 0 : 1;
                    }
                }
            }

            var totalPx = (long)_width * _height;
            if (flagged > totalPx * BadPixelDetection.DefaultMaxMaskedFraction)
            {
                logger?.LogWarning(
                    "  {Tag}registration bad-pixel map: {Count} px ({Pct:F2}%) persist as outliers, far past any plausible defect population; refusing the map and falling back to the dark-derived mask",
                    tag, flagged, flagged * 100.0 / totalPx);
                return null;
            }

            logger?.LogInformation(
                "  {Tag}registration bad-pixel map: {Count} px ({Pct:F4}% of frame): outliers in >= {Required}/{Frames} frames at sigma={Sigma:F1}, plus {Weak} only in >= {WeakRequired}/{Frames} at the weak {WeakSigma:F1} sigma of their local noise ({Share:P0} of the frames in one place{Skipped})",
                tag, flagged, flagged * 100.0 / totalPx, required, FramesAccumulated, _outlierSigma, weakOnly, weakRequired,
                FramesAccumulated, WeakOutlierSigma, inOnePlace, _skippedFrames > 0 ? $", {_skippedFrames} frame(s) skipped" : "");
            return [mask];
        }

        /// <summary>
        /// ORs <paramref name="other"/> into <paramref name="target"/> in place. The two mask
        /// producers flag nearly DISJOINT real populations -- measured on the ASI533 against 15
        /// distinct archived APP maps, only 3 of the session map's 138 px sat in the 18,393-px
        /// unanimous defect core that the dark map covers at 72% -- so the shipped mask is their
        /// UNION: the dark map carries the stable dark-current defects (whose variance survives
        /// mean-correcting dark subtraction), the session map carries the pixels actively
        /// misbehaving in these lights at their own exposure/gain/temperature. Preferring either
        /// alone discards a measured good.
        /// </summary>
        public static void UnionInto(BitMatrix target, BitMatrix other, int width, int height)
        {
            for (var y = 0; y < height; y++)
            {
                for (var x = 0; x < width; x++)
                {
                    if (other[y, x])
                    {
                        target[y, x] = true;
                    }
                }
            }
        }

        /// <summary>
        /// Overlap between two same-geometry masks, for the side-by-side log line when both a
        /// registration-derived and a dark-derived mask exist: strong agreement is evidence for
        /// both, and each side's exclusive count localises what the other method misses.
        /// </summary>
        public static (long Shared, long OnlyA, long OnlyB) Overlap(BitMatrix a, BitMatrix b, int width, int height)
        {
            long shared = 0, onlyA = 0, onlyB = 0;
            for (var y = 0; y < height; y++)
            {
                for (var x = 0; x < width; x++)
                {
                    var inA = a[y, x];
                    var inB = b[y, x];
                    if (inA && inB)
                    {
                        shared++;
                    }
                    else if (inA)
                    {
                        onlyA++;
                    }
                    else if (inB)
                    {
                        onlyB++;
                    }
                }
            }
            return (shared, onlyA, onlyB);
        }

        /// <summary>
        /// Median absolute deviation of a strided, finite sample of one CFA subplane, with the
        /// dark detector's non-zero-tail fallback for quantized data. Returns 0 when no scale is
        /// recoverable (the caller skips the frame).
        /// </summary>
        private static float SubplaneStridedMad(float[,] data, int sx, int sy, int step, int w, int h)
        {
            var strideY = step * StatStride;
            var strideX = step * StatStride;
            var capacity = ((h - sy + strideY - 1) / strideY) * ((w - sx + strideX - 1) / strideX);
            var sample = new float[capacity];
            var n = 0;
            for (var y = sy; y < h; y += strideY)
            {
                for (var x = sx; x < w; x += strideX)
                {
                    var v = data[y, x];
                    if (float.IsFinite(v))
                    {
                        sample[n++] = v;
                    }
                }
            }
            if (n == 0)
            {
                return 0f;
            }
            Array.Sort(sample, 0, n);
            var median = sample[n / 2];
            for (var i = 0; i < n; i++)
            {
                sample[i] = MathF.Abs(sample[i] - median);
            }
            Array.Sort(sample, 0, n);
            var mad = sample[n / 2];
            if (mad > 0f)
            {
                return mad;
            }
            // Quantized data can collapse the MAD to exactly 0 (see BadPixelDetection's identical
            // fallback); anchor to the median of the non-zero deviation tail instead.
            var firstNonZero = 0;
            while (firstNonZero < n && sample[firstNonZero] <= 0f)
            {
                firstNonZero++;
            }
            return firstNonZero >= n ? 0f : sample[firstNonZero + (n - firstNonZero) / 2];
        }

        /// <summary>
        /// How much a photosite of one CFA subplane differs by chance from the middle one of its 8 same-subplane neighbours: the frame's own weak bar
        /// (<see cref="WeakOutlierSigma"/> times the spread of a strided sample of such residuals, which a nebula or a gradient does not inflate), and how it grows with the
        /// light. A photon count's variance is a line over the light, so it grows from the dark half of the sample by one slope, fitted over the brighter half in ten parts. The same
        /// non-zero-tail fallback as <see cref="SubplaneStridedMad"/> for quantized data; a bar of 0 when no scale is recoverable.
        /// </summary>
        private static SubplaneGrain SubplaneStridedGrain(float[,] data, int sx, int sy, int step, int w, int h)
        {
            var strideY = step * StatStride;
            var strideX = step * StatStride;
            var y0 = sy + step;
            var x0 = sx + step;
            if (y0 >= h - step || x0 >= w - step)
            {
                return default;
            }
            var capacity = ((h - step - y0 + strideY - 1) / strideY) * ((w - step - x0 + strideX - 1) / strideX);
            var off = new float[capacity];
            var light = new float[capacity];
            var count = 0;
            Span<float> n = stackalloc float[8];
            for (var y = y0; y < h - step; y += strideY)
            {
                for (var x = x0; x < w - step; x += strideX)
                {
                    n[0] = data[y - step, x - step];
                    n[1] = data[y - step, x];
                    n[2] = data[y - step, x + step];
                    n[3] = data[y, x - step];
                    n[4] = data[y, x + step];
                    n[5] = data[y + step, x - step];
                    n[6] = data[y + step, x];
                    n[7] = data[y + step, x + step];
                    n.Sort();
                    var level = 0.5f * (n[3] + n[4]);
                    if (float.IsFinite(data[y, x] - level))
                    {
                        (off[count], light[count++]) = (data[y, x] - level, level);
                    }
                }
            }
            if (count == 0)
            {
                return default;
            }
            var residuals = off.AsSpan(0, count);
            light.AsSpan(0, count).Sort(residuals);   // by the light, each residual with its own
            var (darkLevel, perLevel) = GrowthWithLight(residuals, light.AsSpan(0, count));
            return new SubplaneGrain(WeakOutlierSigma * GaussianFactor * SpreadOf(residuals), darkLevel, perLevel);
        }

        // Where the grain starts to grow and by how much of its dark sky's variance per unit of light, the residuals in the order of their light: the brighter half in parts of
        // a tenth of the frame down to a 500th, each part's variance and light against the dark half's, a least-squares line through that point; each part counts by its photosites
        // over its own variance squared, which is how well it knows its variance. No growth where the sample is too small to say.
        private static (float DarkLevel, float PerLevel) GrowthWithLight(ReadOnlySpan<float> off, ReadOnlySpan<float> light)
        {
            const int LeastInAPart = 30;
            ReadOnlySpan<double> parts = [0.5, 0.6, 0.7, 0.8, 0.9, 0.95, 0.98, 0.99, 0.995, 0.998, 1.0];
            var half = off.Length / 2;
            if (half < LeastInAPart)
            {
                return (0f, 0f);
            }
            var darkLevel = light[half / 2];
            var dark = SpreadOf(off[..half]);
            if (!(dark > 0f))
            {
                return (darkLevel, 0f);
            }
            var (along, square) = (0.0, 0.0);
            for (var i = 0; i + 1 < parts.Length; i++)
            {
                var (from, to) = ((int)(parts[i] * off.Length), (int)(parts[i + 1] * off.Length));
                if (to - from < LeastInAPart)
                {
                    continue;
                }
                var spread = SpreadOf(off[from..to]) / dark;
                var variance = Math.Max(spread * spread, 1e-6);
                var above = (double)light[(from + to) / 2] - darkLevel;
                var weight = (to - from) / (variance * variance);
                along += weight * above * (variance - 1.0);
                square += weight * above * above;
            }
            return (darkLevel, square > 0 ? (float)Math.Max(0.0, along / square) : 0f);
        }

        // The median absolute deviation of residuals, from the smallest non-zero ones' middle where quantized data puts it at 0 (see SubplaneStridedMad). Works on a copy.
        private static float SpreadOf(ReadOnlySpan<float> residuals)
        {
            var sample = residuals.ToArray();
            var median = StatisticsHelper.NthSmallest(sample, sample.Length / 2);
            for (var i = 0; i < sample.Length; i++)
            {
                sample[i] = MathF.Abs(sample[i] - median);
            }
            if (StatisticsHelper.NthSmallest(sample, sample.Length / 2) is > 0f and var mad)
            {
                return mad;
            }
            var above = Array.FindAll(sample, static v => v > 0f);
            return above.Length == 0 ? 0f : StatisticsHelper.NthSmallest(above, above.Length / 2);
        }

        /// <summary>A subplane's weak bar on dark sky, and how it grows with the light round a photosite (<see cref="SubplaneStridedGrain"/>).</summary>
        /// <param name="Bar">The frame's own weak bar.</param>
        /// <param name="DarkLevel">The light it is read at, the middle one of the frame's darker half.</param>
        /// <param name="PerLevel">By how much of its square on dark sky the bar's square grows per unit of light above that.</param>
        private readonly record struct SubplaneGrain(float Bar, float DarkLevel, float PerLevel)
        {
            public float BarAt(float light) => light > DarkLevel ? Bar * MathF.Sqrt(1f + (PerLevel * (light - DarkLevel))) : Bar;
        }
    }

    /// <summary>
    /// The photosites that stand out in one frame (<see cref="BadPixelAccumulator.VotesOf"/>), to be counted over a run (<see cref="BadPixelAccumulator.Add"/>).
    /// </summary>
    /// <param name="Width">The frame's width.</param>
    /// <param name="Height">The frame's height.</param>
    /// <param name="Outliers">One bit a photosite: the strong vote and the weak one. Null for a frame whose noise could not be read, which must not vote.</param>
    internal sealed record BadPixelVotes(int Width, int Height, (BitMatrix Strong, BitMatrix Weak)? Outliers);
}
