using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;

namespace TianWen.Lib.Imaging.Stacking
{
    /// <summary>
    /// The shared per-frame register loop body: min-stars floor, quad-form, tolerance-ladder match,
    /// rigid refine -- plus the bookkeeping every caller was duplicating around it (the skip
    /// counters and the <see cref="RegistrationCensus"/> input lists, in call order, which is what
    /// lets the census report a TREND).
    ///
    /// <para><b>What deliberately stays at the call site:</b> logging (the two consumers log at
    /// different levels with different identities: the dataset registrar per session at Debug, the
    /// stacking pipeline per file at Information) and result collection (a
    /// <c>RegisteredSub</c>-to-be vs a matched tuple feeding a quality filter). This class answers
    /// "did this frame register, and what happened"; what that means is the caller's business.</para>
    ///
    /// <para><b>Works entirely from star lists.</b> No overload takes an <see cref="Image"/>: by
    /// the time a frame reaches the register loop its stars are already detected (the measure pass
    /// needs them for the reference score), so registering is centroid work and reading pixels here
    /// would be the double-detect this extraction removed from the stacking pipeline.</para>
    ///
    /// <para>Every frame the loop attempts contributes stars/HFD/ellipticity to the census,
    /// including the reference (via <see cref="AddReference"/>: it is one of the frames whose focus
    /// the census describes, and excluding it would silently drop the sharpest sample from the
    /// spread). Quad counts are contributed only by frames that got as far as quad-forming, which
    /// is what <see cref="RegistrationCensus.Spread.QuadFrames"/> counts.</para>
    /// </summary>
    public sealed class RegisterLoop : IDisposable
    {
        /// <summary>Why a frame did not register. <see cref="None"/> means it matched.</summary>
        public enum SkipCause
        {
            None,
            TooFewStars,
            NoQuadFit,

            /// <summary>A further try with more stars found where the frame lies, and it shares less than <see cref="FrameRegistration.LeastInCommon"/> of its picture with the
            /// reference (<see cref="Attempt.FarOff"/>).</summary>
            TooLittleInCommon,

            /// <summary>It found no place, for it shows every star twice: the telescope moved while it was exposed (<see cref="Attempt.TwiceBy"/>).</summary>
            StarsTwice,
        }

        /// <summary>
        /// One frame's trip through the loop. <paramref name="Transform"/> is the REFINED
        /// reference-space transform (rigid refinement applied), null when skipped. The match and
        /// refine diagnostics carry NaN / zero on the paths that never reached them.
        /// </summary>
        public readonly record struct Attempt(
            Matrix3x2? Transform,
            SkipCause Skip,
            int LightQuads,
            float QuadTolerance,
            float MatchRmsPx,
            float RefineScale,
            float RefineRotationDeg,
            float RefineTx,
            float RefineTy,
            float RefineRmsPx,
            int RefineMatchedPairs,
            int RefineUnmovedDropped)
        {
            /// <summary>How many of the brightest stars formed the shapes that placed the frame.</summary>
            public int QuadStars { get; init; }

            /// <summary>The share of its picture that the frame has in common with the reference; NaN where no place was found.</summary>
            public float InCommon { get; init; } = float.NaN;

            /// <summary>Where a frame lies that is left out for <see cref="SkipCause.TooLittleInCommon"/>; null for every other one.</summary>
            public Matrix3x2? FarOff { get; init; }

            /// <summary>How far apart a frame shows the two images of each star (<see cref="FrameRegistration.TwiceBy"/>); null where it shows them once. One with a place keeps it: the second image is the
            /// fainter one by far, or it would have found none.</summary>
            public Vector2? TwiceBy { get; init; }
        }

        private readonly SortedStarList _referenceSorted;
        private readonly int _quadStars;
        private readonly int _width;
        private readonly int _height;
        private readonly List<int> _censusStars = [];
        private readonly List<int> _censusQuads = [];
        private readonly List<float> _censusHfd = [];
        private readonly List<float> _censusEcc = [];

        private RegisterLoop(SortedStarList referenceSorted, int referenceQuadCount, int quadStars, int width, int height)
        {
            _referenceSorted = referenceSorted;
            ReferenceQuadCount = referenceQuadCount;
            _quadStars = quadStars;
            _width = width;
            _height = height;
        }

        /// <summary>
        /// Builds the loop around the reference's star list: sorts it and forms its quads up front,
        /// so the counts are reportable before the first frame and the per-frame matcher reuses the
        /// memoised quad build.
        /// </summary>
        /// <param name="referenceStars">The reference's stars.</param>
        /// <param name="quadStars">How many of the brightest form the shapes of the first try.</param>
        /// <param name="width">The frames' width, the reference's and every other one's.</param>
        /// <param name="height">Their height.</param>
        /// <param name="cancellationToken">Cancellation.</param>
        public static async Task<RegisterLoop> CreateAsync(StarList referenceStars, int quadStars, int width, int height, CancellationToken cancellationToken = default)
        {
            var referenceSorted = new SortedStarList(referenceStars);
            var referenceQuads = await referenceSorted.FindQuadsAsync(maxStars: quadStars, cancellationToken: cancellationToken);
            return new RegisterLoop(referenceSorted, referenceQuads.Count, quadStars, width, height);
        }

        /// <summary>Stars in the reference's sorted list (the "reference stars=" both consumers log).</summary>
        public int ReferenceStarCount => _referenceSorted.Count;

        /// <summary>Quads formed from the reference's top-K stars.</summary>
        public int ReferenceQuadCount { get; }

        /// <summary>Frames skipped under <see cref="FrameRegistration.MinStarsForMatch"/>.</summary>
        public int SkippedTooFewStars { get; private set; }

        /// <summary>Frames whose quads matched at no rung of the tolerance ladder.</summary>
        public int SkippedNoQuadFit { get; private set; }

        /// <summary>Frames that a further try placed, with too little in common with the reference (<see cref="SkipCause.TooLittleInCommon"/>).</summary>
        public int SkippedTooLittleInCommon { get; private set; }

        /// <summary>Frames that found no place because they show their stars twice (<see cref="SkipCause.StarsTwice"/>).</summary>
        public int SkippedStarsTwice { get; private set; }

        /// <summary>All frames that were left out.</summary>
        public int Skipped => SkippedTooFewStars + SkippedNoQuadFit + SkippedTooLittleInCommon + SkippedStarsTwice;

        /// <summary>How many were left out for what, in the words of a log line.</summary>
        public string SkippedFor => $"{SkippedTooFewStars} too-few-stars, {SkippedNoQuadFit} no-quad-fit, {SkippedTooLittleInCommon} too-little-in-common, {SkippedStarsTwice} stars-twice";

        /// <summary>
        /// Contributes the reference frame to the census without registering it (its transform is
        /// identity by definition, so it never goes through <see cref="RegisterAsync"/>).
        /// </summary>
        public void AddReference(in FrameMetrics referenceMetrics)
        {
            _censusStars.Add(referenceMetrics.StarCount);
            _censusHfd.Add(referenceMetrics.MedianHfd);
            _censusEcc.Add(referenceMetrics.MedianEllipticity);
        }

        /// <summary>Registers one frame's detected stars against the reference (<see cref="PlaceAsync"/>) and counts it (<see cref="Count"/>), for a caller that takes one frame after the other.</summary>
        public async Task<Attempt> RegisterAsync(StarList stars, FrameMetrics metrics, CancellationToken cancellationToken = default)
            => Count(await PlaceAsync(stars, cancellationToken), stars.Count, metrics);

        /// <summary>Takes a frame into the census and into the tally of what is left out. The census tells a trend, so the frames come here in their own order, whichever of them was placed first.</summary>
        internal Attempt Count(Attempt attempt, int stars, FrameMetrics metrics)
        {
            _censusStars.Add(stars);
            _censusHfd.Add(metrics.MedianHfd);
            _censusEcc.Add(metrics.MedianEllipticity);
            if (attempt.Skip is not SkipCause.TooFewStars)
            {
                _censusQuads.Add(attempt.LightQuads);
            }
            switch (attempt.Skip)
            {
                case SkipCause.TooFewStars:
                    SkippedTooFewStars++;
                    break;
                case SkipCause.NoQuadFit:
                    SkippedNoQuadFit++;
                    break;
                case SkipCause.TooLittleInCommon:
                    SkippedTooLittleInCommon++;
                    break;
                case SkipCause.StarsTwice:
                    SkippedStarsTwice++;
                    break;
            }
            return attempt;
        }

        /// <summary>
        /// Finds where one frame lies on the reference, by both their stars. A frame that the brightest stars do not place is tried again with more of them
        /// (<see cref="FrameRegistration.MoreQuadStars"/>): it may share so little sky with the reference that its brightest stars are others. A frame whose first match its stars bear
        /// out (<see cref="FrameRegistration.IsBorneOut"/>) keeps exactly the transform it had before there were further tries.
        /// </summary>
        /// <remarks>It looks at no other frame and writes nothing that is asked of this loop, so several are placed at once. Whoever does so counts them afterwards (<see cref="Count"/>).</remarks>
        internal async Task<Attempt> PlaceAsync(StarList stars, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (stars.Count < FrameRegistration.MinStarsForMatch)
            {
                return new Attempt(null, SkipCause.TooFewStars, 0, float.NaN, float.NaN, float.NaN, float.NaN, float.NaN, float.NaN, float.NaN, 0, 0);
            }
            using var lightSorted = new SortedStarList(stars);
            var lightQuads = await lightSorted.FindQuadsAsync(maxStars: _quadStars, cancellationToken: cancellationToken);
            var quadStars = _quadStars;
            var (solution, quadTolerance, matchRmsPx) = await FrameRegistration.TryMatchAsync(lightSorted, _referenceSorted, quadStars);
            if (solution is { } first && !FrameRegistration.IsBorneOut(lightSorted, _referenceSorted, first, _width, _height))
            {
                solution = FrameRegistration.KeepsItsSize(first) ? FrameRegistration.Confirm(lightSorted, _referenceSorted, first, _width, _height) : null;
            }
            foreach (var more in FrameRegistration.MoreQuadStars)
            {
                // Where neither list has more stars than the last try took, a further one would form the same shapes.
                if (solution is not null || quadStars >= Math.Max(lightSorted.Count, _referenceSorted.Count))
                {
                    break;
                }
                if (more <= quadStars)
                {
                    continue;
                }
                cancellationToken.ThrowIfCancellationRequested();
                quadStars = more;
                (var match, quadTolerance, matchRmsPx) = await FrameRegistration.TryMatchAsync(lightSorted, _referenceSorted, quadStars);
                solution = match is { } found ? FrameRegistration.Confirm(lightSorted, _referenceSorted, found, _width, _height) : null;
            }
            var twiceBy = FrameRegistration.TwiceBy(stars);
            if (solution is null)
            {
                return new Attempt(null, twiceBy is not null ? SkipCause.StarsTwice : SkipCause.NoQuadFit, lightQuads.Count, quadTolerance, matchRmsPx, float.NaN, float.NaN, float.NaN, float.NaN, float.NaN, 0, 0)
                {
                    TwiceBy = twiceBy,
                };
            }
            // Rigid (rotation + isotropic scale + translation) refinement on top of the bulk quad
            // fit -- closes the sub-pixel residual the fingerprint match averages away, which
            // drizzle would otherwise preserve as a "dumbbell" stretch on every star. Essentially
            // free (~1 ms per frame, brute-force NN over ~100 stars), so always applied. Detections
            // fixed to the sensor (residual warm pixels) are dropped from the pairing rather than
            // averaged in; the count is carried for the log, because a large one says the frame's
            // calibration left the defects in (RegistrationRefiner's remarks have the numbers).
            var (refined, scale, rotationDeg, tx, ty, refineRmsPx, matchedPairs, unmovedDropped) =
                RegistrationRefiner.RefineRigid(lightSorted, _referenceSorted, solution.Value);
            var inCommon = CanvasGeometry.ShareInCommon(refined, _width, _height);
            // The area every frame reaches is what a stack is cropped to, so a frame far off would cost it more than it brings. The first try's are taken as ever.
            var farOff = quadStars > _quadStars && inCommon < FrameRegistration.LeastInCommon;
            return new Attempt(farOff ? null : refined, farOff ? SkipCause.TooLittleInCommon : SkipCause.None, lightQuads.Count, quadTolerance, matchRmsPx, scale, rotationDeg, tx, ty,
                refineRmsPx, matchedPairs, unmovedDropped)
            {
                QuadStars = quadStars,
                InCommon = inCommon,
                FarOff = farOff ? refined : null,
                TwiceBy = twiceBy,
            };
        }

        /// <summary>The census over every frame this loop saw, in the order it saw them.</summary>
        public RegistrationCensus.Spread? MeasureCensus()
            => RegistrationCensus.Measure(_censusStars, _censusQuads, _censusHfd, _censusEcc);

        public void Dispose() => _referenceSorted.Dispose();
    }
}
