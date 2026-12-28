using Microsoft.Extensions.Logging;
using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using static TianWen.Lib.Stat.StatisticsHelper;

using TianWen.Lib.Geometry;
namespace TianWen.Lib.Imaging;

public partial class Image
{
    /// <summary>
    /// Interpolates the Bayer mosaic into a self-owned three-channel image, optionally normalising the
    /// samples to <c>[0, 1]</c> on the way.
    /// </summary>
    /// <remarks>
    /// <para><b>Frame ownership: this never consumes its input, and the caller must not release the
    /// RESULT.</b> Release the frame you own -- the input -- and let the result be garbage if it is a
    /// new one. For a monochrome or full-colour sensor there is nothing to interpolate and the result
    /// may BE the input; for a mosaic it is always a fresh self-owned image. Either way no ownership
    /// changes hands. See the frame-ownership notes on <see cref="Image"/>.</para>
    /// <para><b>It used to consume, and only sometimes, which is why the rule is written down.</b>
    /// The mono / full-colour branch called <see cref="ScaleFloatValuesToUnitInPlace"/>, so with
    /// <paramref name="normalizeToUnit"/> set this mutated the caller's pixels and handed back a view
    /// of them -- but only for those sensor types, and only when the samples were not already unit
    /// scaled. Ownership therefore depended on two runtime facts rather than on the signature, which
    /// is convention 5 on the INPUT side and exactly what P1 of
    /// <c>docs/plans/frame-lifecycle.md</c> retired for return values. P4 removed it: the branch
    /// scales into a fresh image instead. Nothing in the tree ever reached the consuming path -- no
    /// production caller passes <paramref name="normalizeToUnit"/> at all and all three test callers
    /// that do are RGGB -- so the copy it now costs is paid by nobody today.</para>
    /// </remarks>
    public Task<Image> DebayerAsync(DebayerAlgorithm debayerAlgorithm, bool normalizeToUnit = false, CancellationToken cancellationToken = default)
        => DebayerAsync(debayerAlgorithm, normalizeToUnit, logger: null, cancellationToken);

    /// <inheritdoc cref="DebayerAsync(DebayerAlgorithm, bool, CancellationToken)"/>
    /// <param name="debayerAlgorithm">The algorithm.</param>
    /// <param name="normalizeToUnit">Whether to normalise the samples to <c>[0, 1]</c>.</param>
    /// <param name="logger">AHD says at Debug when a colour's CFA gain is left at unity (#1991, see
    /// <see cref="GetCfaGains"/>), so a frame that skipped the equalisation can be told from one that had it. Null says nothing.</param>
    /// <param name="cancellationToken">Cancels the interpolation.</param>
    public Task<Image> DebayerAsync(DebayerAlgorithm debayerAlgorithm, bool normalizeToUnit, ILogger? logger, CancellationToken cancellationToken = default)
    {
        // NO-OP for monochrome or full colour images
        if (imageMeta.SensorType is SensorType.Monochrome or SensorType.Color)
        {
            return Task.FromResult(normalizeToUnit ? ScaleFloatValuesToUnit() : this);
        }

        // Canonical divisor (sensor full-scale when known, else observed peak) -- keeps the Bayer
        // normalisation consistent with ScaleFloatValuesToUnit(InPlace), which the mono path above
        // already delegates to.
        var scale = normalizeToUnit && !IsUnitReferred ? 1.0f / UnitScaleDivisor : 1.0f;

        return debayerAlgorithm switch
        {
            DebayerAlgorithm.BilinearMono => DebayerBilinearMonoAsync(scale, cancellationToken),
            DebayerAlgorithm.VNG => DebayerVNGAsync(scale, cancellationToken),
            DebayerAlgorithm.AHD => DebayerAHDAsync(scale, cancellationToken, logger: logger),
            DebayerAlgorithm.MHC => DebayerMHCAsync(scale, cancellationToken),
            DebayerAlgorithm.MHCHeld => DebayerMHCAsync(scale, cancellationToken, held: true),
            DebayerAlgorithm.None => throw new ArgumentException("Must specify an algorithm", nameof(debayerAlgorithm)),
            _ => throw new NotSupportedException($"Debayer algorithm {debayerAlgorithm} is not supported"),
        };
    }

    /// <summary>
    /// Debayers into pre-allocated destination channels. Zero allocation on the output path; 
    /// the caller owns the <paramref name="destination"/> arrays and can reuse them across frames.
    /// Returns an <see cref="Image"/> wrapping the destination arrays (no new arrays allocated).
    /// </summary>
    /// <param name="destination">Pre-allocated channel arrays: 1 for BilinearMono, 3 for AHD/VNG.
    /// Must match this image's (Height, Width). Allocated by caller on first frame, reused thereafter.</param>
    /// <summary>
    /// Debayers into pre-allocated destination <see cref="Channel"/> arrays. Zero allocation on the output path; 
    /// the caller owns the channels and can reuse them across frames.
    /// Returns an <see cref="Image"/> wrapping the channel data (no new arrays allocated).
    /// For mono/color: copies + normalizes into destination channels instead of modifying in place.
    /// </summary>
    /// <summary>
    /// Debayers a sub-region of the source into pre-allocated full-canvas
    /// destination channels. Only the pixels inside <paramref name="sourceRect"/>
    /// (plus the algorithm's halo neighbours) are touched; the rest of the
    /// destination keeps whatever the caller put there (typically pool garbage,
    /// harmless because downstream consumers sample inside the rect).
    /// </summary>
    /// <param name="destination">Pre-allocated full-canvas channels (3 for
    /// AHD/VNG, 1 for BilinearMono). Caller owns and reuses across calls.</param>
    /// <param name="debayerAlgorithm">Currently <see cref="DebayerAlgorithm.AHD"/>
    /// is the only sub-region-aware impl; other algorithms throw.</param>
    /// <param name="sourceRect">Pixel rect in source-frame coordinates. Caller
    /// must add halo for the algorithm (AHD needs radius+homogeneityRadius=4
    /// pixels; warp consumers typically add 1 more for bilinear sampling) so
    /// the pixels they care about have valid neighbours inside the rect.</param>
    public Task<Image> DebayerRegionIntoAsync(Channel[] destination, DebayerAlgorithm debayerAlgorithm, PixelRect sourceRect, CancellationToken cancellationToken = default)
        => DebayerRegionIntoAsync(destination, debayerAlgorithm, sourceRect, logger: null, cancellationToken);

    /// <inheritdoc cref="DebayerRegionIntoAsync(Channel[], DebayerAlgorithm, PixelRect, CancellationToken)"/>
    /// <param name="destination">Pre-allocated full-canvas channels.</param>
    /// <param name="debayerAlgorithm">Only AHD is sub-region aware.</param>
    /// <param name="sourceRect">Pixel rect in source-frame coordinates, halo included.</param>
    /// <param name="logger">As for <see cref="DebayerAsync(DebayerAlgorithm, bool, ILogger, CancellationToken)"/>. The gains
    /// are cached per frame, so a frame's strips say it once, from the first one.</param>
    /// <param name="cancellationToken">Cancels the interpolation.</param>
    public Task<Image> DebayerRegionIntoAsync(Channel[] destination, DebayerAlgorithm debayerAlgorithm, PixelRect sourceRect, ILogger? logger, CancellationToken cancellationToken = default)
    {
        var destArrays = new float[destination.Length][,];
        for (var c = 0; c < destination.Length; c++) destArrays[c] = destination[c].Data;

        // Non-Bayer sources: no debayer to do, just copy the rect rows of
        // each input channel into the corresponding destination channel.
        // Mirrors DebayerIntoAsync's mono/color short-circuit so callers
        // can stay sensor-agnostic.
        if (imageMeta.SensorType is SensorType.Monochrome or SensorType.Color)
        {
            CopyRectIntoDestination(destArrays, sourceRect);
            return Task.FromResult(new Image(destArrays, BitDepth.Float32, MaxValue, MinValue, pedestal, imageMeta));
        }

        return debayerAlgorithm switch
        {
            DebayerAlgorithm.AHD => DebayerAHDAsync(scale: 1.0f, cancellationToken, destArrays, sourceRect, logger),
            _ => throw new NotSupportedException(
                $"DebayerRegionIntoAsync currently only supports AHD on Bayer sources; {debayerAlgorithm} would need a sub-region overload of its inner loop."),
        };
    }

    private void CopyRectIntoDestination(float[][,] destArrays, PixelRect sourceRect)
    {
        var y0 = Math.Max(0, sourceRect.Y);
        var y1 = Math.Min(Height, sourceRect.Y + sourceRect.Height);
        var x0 = Math.Max(0, sourceRect.X);
        var x1 = Math.Min(Width, sourceRect.X + sourceRect.Width);
        if (y0 >= y1 || x0 >= x1) return;
        var rowLen = x1 - x0;
        var copyChannels = Math.Min(ChannelCount, destArrays.Length);
        for (var c = 0; c < copyChannels; c++)
        {
            var src = Planes[c].Data;
            var dst = destArrays[c];
            for (var y = y0; y < y1; y++)
            {
                var srcRow = MemoryMarshal.CreateReadOnlySpan(ref src[y, x0], rowLen);
                var dstRow = MemoryMarshal.CreateSpan(ref dst[y, x0], rowLen);
                srcRow.CopyTo(dstRow);
            }
        }
    }

    public async Task<Image> DebayerIntoAsync(Channel[] destination, DebayerAlgorithm debayerAlgorithm, bool normalizeToUnit = false, CancellationToken cancellationToken = default)
    {
        // Extract float[][,] from Channel[] for the internal debayer methods
        var destArrays = new float[destination.Length][,];
        for (var c = 0; c < destination.Length; c++) destArrays[c] = destination[c].Data;

        if (imageMeta.SensorType is SensorType.Monochrome or SensorType.Color)
        {
            // Copy (+ normalize) into destination channels
            var scale = normalizeToUnit && !IsUnitReferred ? 1.0f / UnitScaleDivisor : 1.0f;
            for (var c = 0; c < Math.Min(ChannelCount, destination.Length); c++)
            {
                var src = GetChannelSpan(c);
                var dst = destination[c].AsMutableSpan();
                if (scale == 1.0f)
                {
                    src.CopyTo(dst);
                }
                else
                {
                    MultiplyScalar(src, scale, dst);
                }
            }

            return new Image(destArrays, BitDepth.Float32,
                MaxValue * scale,
                MinValue * scale,
                pedestal * scale,
                RescaleMeta(scale));
        }

        var s = normalizeToUnit && !IsUnitReferred ? 1.0f / UnitScaleDivisor : 1.0f;

        return debayerAlgorithm switch
        {
            DebayerAlgorithm.BilinearMono => await DebayerBilinearMonoAsync(s, cancellationToken, destArrays),
            DebayerAlgorithm.AHD => await DebayerAHDAsync(s, cancellationToken, destArrays),
            DebayerAlgorithm.MHC => await DebayerMHCAsync(s, cancellationToken, destArrays),
            DebayerAlgorithm.MHCHeld => await DebayerMHCAsync(s, cancellationToken, destArrays, held: true),
            _ => throw new NotSupportedException($"DebayerIntoAsync does not support {debayerAlgorithm}"),
        };
    }

    /// <summary>
    /// Uses a simple 2x2 sliding window to calculate the average of 4 pixels, assumes simple 2x2 Bayer matrix.
    /// Is a no-op for monochrome fames.
    /// </summary>
    /// <returns>Debayered monochrome image</returns>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private async Task<Image> DebayerBilinearMonoAsync(float scale, CancellationToken cancellationToken = default, float[][,]? destination = null)
    {
        var width = Width;
        var height = Height;
        var debayered = destination ?? CreateChannelData(1, height, width);
        var dstChannel = debayered[0];
        var srcChannel = Planes[0].Data;
        var w1 = width - 1;
        var h1 = height - 1;
        var s = (double)scale;

        // Parallel.For runs the body directly on worker threads, no per-row
        // Task.Run wrapper / async lambda / state machine. Default MaxDoP
        // (= ProcessorCount) -- 4x oversubscription was a holdover from the
        // per-row async pattern; for memory-bandwidth-bound debayer work it
        // causes cache-line contention.
        var parallelOptions = new ParallelOptions
        {
            CancellationToken = cancellationToken,
        };

        // Process all rows except the last one in parallel. Two source rows and one destination row
        // as spans, taken once per row: a [y, x] read on a float[,] is a multiply and two bounds
        // checks the compiler cannot lift, where a row slice is bounded once (see PlaneAccessBenchmarks
        // for the measurement that put the spelling, not the storage, at the root of the cost).
        Parallel.For(0, h1, parallelOptions, y =>
        {
            var r0 = MemoryMarshal.CreateReadOnlySpan(ref srcChannel[y, 0], width);
            var r1 = MemoryMarshal.CreateReadOnlySpan(ref srcChannel[y + 1, 0], width);
            var d = MemoryMarshal.CreateSpan(ref dstChannel[y, 0], width);
            for (int x = 0; x < w1; x++)
            {
                d[x] = (float)(0.25d * s * ((double)r0[x] + r1[x + 1] + r0[x + 1] + r1[x]));
            }

            // last column
            d[w1] = (float)(0.25d * s * ((double)r0[w1] + r1[w1 - 1] + r0[w1 - 1] + r1[w1]));
        });

        // last row (processed sequentially as it's a single row)
        {
            var rh = MemoryMarshal.CreateReadOnlySpan(ref srcChannel[h1, 0], width);
            var rh1 = MemoryMarshal.CreateReadOnlySpan(ref srcChannel[h1 - 1, 0], width);
            var d = MemoryMarshal.CreateSpan(ref dstChannel[h1, 0], width);
            for (int x = 0; x < w1; x++)
            {
                d[x] = (float)(0.25d * s * ((double)rh[x] + rh1[x + 1] + rh[x + 1] + rh1[x]));
            }

            // last pixel
            d[w1] = (float)(0.25d * s * ((double)rh[w1] + rh1[w1 - 1] + rh[w1 - 1] + rh1[w1]));
        }

        return new Image(debayered, BitDepth.Float32,
            MaxValue * scale,
            MinValue * scale,
            pedestal * scale,
            RescaleMeta(scale) with
            {
                SensorType = SensorType.Monochrome,
                BayerOffsetX = 0,
                BayerOffsetY = 0,
                Filter = Filter.Luminance
            });
    }

    /// <summary>
    /// Malvar-He-Cutler (2004) gradient-corrected linear demosaic to RGB. The exact CPU mirror of the
    /// GPU <c>debayerMhc</c> branch in <c>VkFitsImagePipeline</c> and of <c>SharpAstro.Ser.SerImaging.DebayerMhc</c>:
    /// each missing channel is a 5x5 linear filter on the raw mosaic and every kernel sums to 8
    /// (x0.125 = unity gain, no brightness shift). Bilinear-class cost, far fewer edge zipper / false-colour
    /// artifacts, and (unlike AHD) it never manufactures detail on a single noisy planetary frame.
    /// Output values are linear (not clamped to [0, 1]) -- clamping is a display-domain concern handled by
    /// the GPU shader / stretch pipeline, exactly as <see cref="DebayerAHDAsync"/> and <see cref="DebayerVNGAsync"/> do.
    /// <para>With <paramref name="held"/> (<see cref="DebayerAlgorithm.MHCHeld"/>, the shader's mode 5) each filled-in value is
    /// then kept between its same-colour neighbours (<see cref="HeldBetween"/>).</para>
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private async Task<Image> DebayerMHCAsync(float scale, CancellationToken cancellationToken, float[][,]? destination = null, bool held = false)
    {
        var width = Width;
        var height = Height;
        var debayered = destination ?? CreateChannelData(3, height, width); // RGB output
        var src = Planes[0].Data;
        var dstR = debayered[0];
        var dstG = debayered[1];
        var dstB = debayered[2];

        // Red-site parity from the Bayer offset (RGGB => (0, 0) => red at even/even), matching the
        // SensorType offsets, the GPU shader's bx/by, and SerImaging's redOffset convention.
        var rx = imageMeta.BayerOffsetX & 1;
        var ry = imageMeta.BayerOffsetY & 1;

        var parallelOptions = new ParallelOptions { CancellationToken = cancellationToken };
        Parallel.For(0, height, parallelOptions, y =>
        {
            var yRed = (y & 1) == ry;
            var dR = MemoryMarshal.CreateSpan(ref dstR[y, 0], width);
            var dG = MemoryMarshal.CreateSpan(ref dstG[y, 0], width);
            var dB = MemoryMarshal.CreateSpan(ref dstB[y, 0], width);

            // The INTERIOR takes the same 5x5 kernels over five row spans with no clamp: for a row
            // two or more from either edge and a column two or more from either side, every tap is
            // inside the plane by construction. The mirrored path is kept for the two-pixel border only.
            // Same coefficients in the same order, so the interior is bit-identical to the mirrored
            // kernels where both are defined; it is the read that changed, from a bounds-checked
            // float[,] index behind four branches per tap to a slice bounded once per row.
            var xEnd = 0;
            if (y >= 2 && y < height - 2 && width >= 5)
            {
                var m2 = MemoryMarshal.CreateReadOnlySpan(ref src[y - 2, 0], width);
                var m1 = MemoryMarshal.CreateReadOnlySpan(ref src[y - 1, 0], width);
                var m0 = MemoryMarshal.CreateReadOnlySpan(ref src[y, 0], width);
                var p1 = MemoryMarshal.CreateReadOnlySpan(ref src[y + 1, 0], width);
                var p2 = MemoryMarshal.CreateReadOnlySpan(ref src[y + 2, 0], width);
                xEnd = width - 2;
                for (var x = 2; x < xEnd; x++)
                {
                    var c = m0[x];
                    var xRed = (x & 1) == rx;

                    float r, g, b;
                    if (xRed && yRed) // red site
                    {
                        r = c;
                        g = MhcGreenInterior(m2, m1, m0, p1, p2, x);
                        b = MhcDiagonalInterior(m2, m1, m0, p1, p2, x);
                    }
                    else if (!xRed && !yRed) // blue site
                    {
                        b = c;
                        g = MhcGreenInterior(m2, m1, m0, p1, p2, x);
                        r = MhcDiagonalInterior(m2, m1, m0, p1, p2, x);
                    }
                    else // green site
                    {
                        g = c;
                        if (yRed) // red row: red neighbours horizontal, blue vertical
                        {
                            r = MhcHorizontalInterior(m2, m1, m0, p1, p2, x);
                            b = MhcVerticalInterior(m2, m1, m0, p1, p2, x);
                        }
                        else // blue row: red neighbours vertical, blue horizontal
                        {
                            r = MhcVerticalInterior(m2, m1, m0, p1, p2, x);
                            b = MhcHorizontalInterior(m2, m1, m0, p1, p2, x);
                        }
                    }

                    if (held)
                    {
                        if (xRed == yRed) // red or blue site: green beside it, the other colour diagonally
                        {
                            g = HeldBetween(g, m1[x], p1[x], m0[x - 1], m0[x + 1]);
                            var across = HeldBetween(xRed ? b : r, m1[x - 1], m1[x + 1], p1[x - 1], p1[x + 1]);
                            (r, b) = xRed ? (r, across) : (across, b);
                        }
                        else
                        {
                            var row = HeldBetween(yRed ? r : b, m0[x - 1], m0[x + 1]);
                            var column = HeldBetween(yRed ? b : r, m1[x], p1[x]);
                            (r, b) = yRed ? (row, column) : (column, row);
                        }
                    }

                    dR[x] = r * scale;
                    dG[x] = g * scale;
                    dB[x] = b * scale;
                }
            }

            // The border (or the whole row, near the top and bottom), mirrored at the plane's edge.
            for (var x = 0; x < width; x++)
            {
                if (x == 2 && xEnd > 2)
                {
                    x = xEnd; // skip the interior the loop above has written
                }

                var c = src[y, x];
                var xRed = (x & 1) == rx;

                float r, g, b;
                if (xRed && yRed) // red site
                {
                    r = c;
                    g = MhcGreen(src, width, height, x, y);
                    b = MhcDiagonal(src, width, height, x, y);
                }
                else if (!xRed && !yRed) // blue site
                {
                    b = c;
                    g = MhcGreen(src, width, height, x, y);
                    r = MhcDiagonal(src, width, height, x, y);
                }
                else // green site
                {
                    g = c;
                    if (yRed) // red row: red neighbours horizontal, blue vertical
                    {
                        r = MhcHorizontal(src, width, height, x, y);
                        b = MhcVertical(src, width, height, x, y);
                    }
                    else // blue row: red neighbours vertical, blue horizontal
                    {
                        r = MhcVertical(src, width, height, x, y);
                        b = MhcHorizontal(src, width, height, x, y);
                    }
                }

                if (held)
                {
                    if (xRed == yRed)
                    {
                        g = HeldBetween(g, AtMirrored(src, width, height, x, y - 1), AtMirrored(src, width, height, x, y + 1),
                            AtMirrored(src, width, height, x - 1, y), AtMirrored(src, width, height, x + 1, y));
                        var across = HeldBetween(xRed ? b : r, AtMirrored(src, width, height, x - 1, y - 1), AtMirrored(src, width, height, x + 1, y - 1),
                            AtMirrored(src, width, height, x - 1, y + 1), AtMirrored(src, width, height, x + 1, y + 1));
                        (r, b) = xRed ? (r, across) : (across, b);
                    }
                    else
                    {
                        var row = HeldBetween(yRed ? r : b, AtMirrored(src, width, height, x - 1, y), AtMirrored(src, width, height, x + 1, y));
                        var column = HeldBetween(yRed ? b : r, AtMirrored(src, width, height, x, y - 1), AtMirrored(src, width, height, x, y + 1));
                        (r, b) = yRed ? (row, column) : (column, row);
                    }
                }

                dR[x] = r * scale;
                dG[x] = g * scale;
                dB[x] = b * scale;
            }
        });

        return new Image(debayered, BitDepth.Float32,
            MaxValue * scale,
            MinValue * scale,
            pedestal * scale,
            RescaleMeta(scale) with
            {
                SensorType = SensorType.Color,
                BayerOffsetX = 0,
                BayerOffsetY = 0
            });
    }

    /// <summary>How far past the highest of its neighbours a held value may go, as a part of their range (#2787): a small star's peak
    /// falls between photosites and stands above them all. <c>image.frag</c> has the same number.</summary>
    private const float MhcHoldMargin = 0.15f;

    /// <summary>A filled-in value kept between the photosites of its colour beside it, two in a row or column.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float HeldBetween(float value, float a, float b)
    {
        var (low, high) = (MathF.Min(a, b), MathF.Max(a, b));
        return MathF.Min(MathF.Max(value, low), high + (MhcHoldMargin * (high - low)));
    }

    /// <summary><inheritdoc cref="HeldBetween(float, float, float)" path="/summary/node()"/> Here four.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float HeldBetween(float value, float a, float b, float c, float d)
        => HeldBetween(value, MathF.Min(MathF.Min(a, b), MathF.Min(c, d)), MathF.Max(MathF.Max(a, b), MathF.Max(c, d)));

    // MHC 5x5 kernels (coefficients identical to SerImaging.DebayerMhc / the GPU shader).
    // Green at a red/blue site (gain alpha = 1/2).
    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    private static float MhcGreen(float[,] s, int w, int h, int x, int y)
        => ((4f * AtMirrored(s, w, h, x, y))
            + (2f * (AtMirrored(s, w, h, x, y - 1) + AtMirrored(s, w, h, x, y + 1) + AtMirrored(s, w, h, x - 1, y) + AtMirrored(s, w, h, x + 1, y)))
            - (AtMirrored(s, w, h, x, y - 2) + AtMirrored(s, w, h, x, y + 2) + AtMirrored(s, w, h, x - 2, y) + AtMirrored(s, w, h, x + 2, y)))
           * 0.125f;

    // Red at a blue site / blue at a red site (gain gamma = 3/4): same-colour neighbours are the 4 diagonals.
    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    private static float MhcDiagonal(float[,] s, int w, int h, int x, int y)
        => ((6f * AtMirrored(s, w, h, x, y))
            + (2f * (AtMirrored(s, w, h, x - 1, y - 1) + AtMirrored(s, w, h, x + 1, y - 1) + AtMirrored(s, w, h, x - 1, y + 1) + AtMirrored(s, w, h, x + 1, y + 1)))
            - (1.5f * (AtMirrored(s, w, h, x, y - 2) + AtMirrored(s, w, h, x, y + 2) + AtMirrored(s, w, h, x - 2, y) + AtMirrored(s, w, h, x + 2, y))))
           * 0.125f;

    // Red/blue at a green site whose same-colour neighbours lie in the same ROW (gain beta = 5/8).
    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    private static float MhcHorizontal(float[,] s, int w, int h, int x, int y)
        => ((5f * AtMirrored(s, w, h, x, y))
            + (4f * (AtMirrored(s, w, h, x - 1, y) + AtMirrored(s, w, h, x + 1, y)))
            - (AtMirrored(s, w, h, x - 1, y - 1) + AtMirrored(s, w, h, x + 1, y - 1) + AtMirrored(s, w, h, x - 1, y + 1) + AtMirrored(s, w, h, x + 1, y + 1))
            + (0.5f * (AtMirrored(s, w, h, x, y - 2) + AtMirrored(s, w, h, x, y + 2)))
            - (AtMirrored(s, w, h, x - 2, y) + AtMirrored(s, w, h, x + 2, y)))
           * 0.125f;

    // Red/blue at a green site whose same-colour neighbours lie in the same COLUMN (transpose of the row case).
    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    private static float MhcVertical(float[,] s, int w, int h, int x, int y)
        => ((5f * AtMirrored(s, w, h, x, y))
            + (4f * (AtMirrored(s, w, h, x, y - 1) + AtMirrored(s, w, h, x, y + 1)))
            - (AtMirrored(s, w, h, x - 1, y - 1) + AtMirrored(s, w, h, x + 1, y - 1) + AtMirrored(s, w, h, x - 1, y + 1) + AtMirrored(s, w, h, x + 1, y + 1))
            + (0.5f * (AtMirrored(s, w, h, x - 2, y) + AtMirrored(s, w, h, x + 2, y)))
            - (AtMirrored(s, w, h, x, y - 2) + AtMirrored(s, w, h, x, y + 2)))
           * 0.125f;

    // The same four kernels over five row spans (y - 2 .. y + 2) for a pixel whose whole 5x5 window
    // is inside the plane. Term order matches the mirrored versions above exactly, so the two agree to
    // the bit where both apply; keep them in step if a coefficient ever moves.
    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    private static float MhcGreenInterior(ReadOnlySpan<float> m2, ReadOnlySpan<float> m1, ReadOnlySpan<float> m0, ReadOnlySpan<float> p1, ReadOnlySpan<float> p2, int x)
        => ((4f * m0[x])
            + (2f * (m1[x] + p1[x] + m0[x - 1] + m0[x + 1]))
            - (m2[x] + p2[x] + m0[x - 2] + m0[x + 2]))
           * 0.125f;

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    private static float MhcDiagonalInterior(ReadOnlySpan<float> m2, ReadOnlySpan<float> m1, ReadOnlySpan<float> m0, ReadOnlySpan<float> p1, ReadOnlySpan<float> p2, int x)
        => ((6f * m0[x])
            + (2f * (m1[x - 1] + m1[x + 1] + p1[x - 1] + p1[x + 1]))
            - (1.5f * (m2[x] + p2[x] + m0[x - 2] + m0[x + 2])))
           * 0.125f;

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    private static float MhcHorizontalInterior(ReadOnlySpan<float> m2, ReadOnlySpan<float> m1, ReadOnlySpan<float> m0, ReadOnlySpan<float> p1, ReadOnlySpan<float> p2, int x)
        => ((5f * m0[x])
            + (4f * (m0[x - 1] + m0[x + 1]))
            - (m1[x - 1] + m1[x + 1] + p1[x - 1] + p1[x + 1])
            + (0.5f * (m2[x] + p2[x]))
            - (m0[x - 2] + m0[x + 2]))
           * 0.125f;

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    private static float MhcVerticalInterior(ReadOnlySpan<float> m2, ReadOnlySpan<float> m1, ReadOnlySpan<float> m0, ReadOnlySpan<float> p1, ReadOnlySpan<float> p2, int x)
        => ((5f * m0[x])
            + (4f * (m1[x] + p1[x]))
            - (m1[x - 1] + m1[x + 1] + p1[x - 1] + p1[x + 1])
            + (0.5f * (m0[x - 2] + m0[x + 2]))
            - (m2[x] + p2[x]))
           * 0.125f;

    // A tap outside the plane reads the plane mirrored about its edge sample, which keeps the tap's colour: a mosaic's colour
    // alternates every sample, and a mirror about the edge maps x to -x or 2(n-1)-x, both of x's parity. Repeating the edge
    // sample instead read the NEIGHBOURING colour, so the outer two rows and columns mixed colours wherever the colours' levels
    // differ: a planetary master whose sky keeps a pedestal had blue's edge row 13 % below its sky (#1258).
    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    private static float AtMirrored(float[,] s, int w, int h, int x, int y)
        => s[MirroredIndex(y, h), MirroredIndex(x, w)];

    // Index i of n reflected about the ends (0 and n-1, each read once), for any i: the reflection repeats every 2(n-1).
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int MirroredIndex(int i, int n)
    {
        if ((uint)i < (uint)n)
        {
            return i;
        }
        if (n == 1)
        {
            return 0;
        }
        var period = 2 * (n - 1);
        i %= period;
        if (i < 0)
        {
            i += period;
        }
        return i < n ? i : period - i;
    }

    /// <summary>
    /// What a red or blue direction's gradient may be, beyond 1.5 times the smallest, and still be averaged in, as a part of
    /// full scale: below it a difference is the sky's noise and no edge, so every direction is taken. <c>image.frag</c>'s VNG
    /// branch has the same number on its [0, 1] texture. It is a part of full scale and not a level: left as 0.01 on a frame in ADU it
    /// was nothing, the noise picked the directions, and a stack's red and blue came out 19 percent noisier a pixel and 6
    /// percent over 8 by 8 (#2785).
    /// </summary>
    private const float VngNoiseFloor = 0.01f;

    private async Task<Image> DebayerVNGAsync(float scale, CancellationToken cancellationToken)
        // The thresholds' floor on this frame's own scale, so a frame in ADU picks the directions the same frame on [0, 1] does.
        => DebayerVNG(scale, IsUnitReferred ? VngNoiseFloor : VngNoiseFloor * UnitScaleDivisor, cancellationToken);

    /// <summary>The VNG demosaic itself, which waits on nothing, with its thresholds' floor stated in this frame's own units: for
    /// <see cref="Degradation.SensorNoise"/>, which draws the grain of a stack made while that floor was nothing (#2785).</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal Image DebayerVNG(float scale, float noiseFloor, CancellationToken cancellationToken = default)
    {
        var width = Width;
        var height = Height;
        var debayered = CreateChannelData(3, height, width); // RGB output

        var bayerOffsetX = imageMeta.BayerOffsetX;
        var bayerOffsetY = imageMeta.BayerOffsetY;

        var bayerPattern = imageMeta.SensorType.GetBayerPatternMatrix(bayerOffsetX, bayerOffsetY);

        // Pre-compute pattern for rows (avoids modulo in inner loop)
        var pattern00 = bayerPattern[0, 0];
        var pattern01 = bayerPattern[0, 1];
        var pattern10 = bayerPattern[1, 0];
        var pattern11 = bayerPattern[1, 1];

        const int R = 0, G = 1, B = 2;
        const int radius = 2;

        var srcChannel = Planes[0].Data;
        var dstR = debayered[R];
        var dstG = debayered[G];
        var dstB = debayered[B];

        // Process interior pixels in parallel (where full VNG can be applied).
        // Same pinned-ref + Unsafe.Add pattern as AHD Phase 1+2 and Phase 3:
        // src + dst channels read/written through ref-to-(0, 0) + idx so the
        // per-pixel hot path has no bounds checks. Helpers take ref + idx
        // and stay [AggressiveInlining] so the call vanishes after JIT.
        var strideVng = width;
        Parallel.For(radius,
            height - radius,
            new ParallelOptions { CancellationToken = cancellationToken },
            y =>
            {
                ref var src0 = ref srcChannel[0, 0];
                ref var dstR0 = ref dstR[0, 0];
                ref var dstG0 = ref dstG[0, 0];
                ref var dstB0 = ref dstB[0, 0];

                // Pre-select pattern row based on y % 2
                int patternEven = (y & 1) == 0 ? pattern00 : pattern10;
                int patternOdd = (y & 1) == 0 ? pattern01 : pattern11;

                for (int x = radius; x < width - radius; x++)
                {
                    int knownColor = (x & 1) == 0 ? patternEven : patternOdd;
                    int idx = y * strideVng + x;

                    // Copy known value to its channel
                    float rawValue = Unsafe.Add(ref src0, idx) * scale;
                    if (knownColor == R) Unsafe.Add(ref dstR0, idx) = rawValue;
                    else if (knownColor == G) Unsafe.Add(ref dstG0, idx) = rawValue;
                    else Unsafe.Add(ref dstB0, idx) = rawValue;

                    // Interpolate missing colors based on which color we have
                    if (knownColor == G)
                    {
                        // At green pixel: interpolate R and B
                        // Check if R is on horizontal or vertical neighbors
                        int neighborColor = (x & 1) == 0 ? patternOdd : patternEven;
                        bool rOnHorizontal = neighborColor == R;

                        Unsafe.Add(ref dstR0, idx) = scale * (rOnHorizontal
                            ? InterpolateHorizontalVNG(ref src0, idx, noiseFloor)
                            : InterpolateVerticalVNG(ref src0, idx, strideVng, noiseFloor));
                        Unsafe.Add(ref dstB0, idx) = scale * (rOnHorizontal
                            ? InterpolateVerticalVNG(ref src0, idx, strideVng, noiseFloor)
                            : InterpolateHorizontalVNG(ref src0, idx, noiseFloor));
                    }
                    else
                    {
                        // At R or B pixel: interpolate G and the opposite color
                        Unsafe.Add(ref dstG0, idx) = scale * InterpolateGreenAtRBVNG(ref src0, idx, strideVng);
                        float diagonal = scale * InterpolateDiagonalVNG(ref src0, idx, strideVng, noiseFloor);
                        if (knownColor == R) Unsafe.Add(ref dstB0, idx) = diagonal;
                        else Unsafe.Add(ref dstR0, idx) = diagonal;
                    }
                }
            }
        );

        // Process edge pixels with simpler bilinear interpolation (not parallelized - small portion)
        ProcessEdgePixels(debayered, width, height, radius, bayerPattern, scale);

        return new Image(debayered, BitDepth.Float32,
            MaxValue * scale,
            MinValue * scale,
            pedestal * scale,
            RescaleMeta(scale) with
            {
                SensorType = SensorType.Color,
                BayerOffsetX = 0,
                BayerOffsetY = 0
            });
    }

    // VNG helpers below take a pinned `ref float src0` (the (0, 0) element of
    // the source channel) + a flat idx + the row stride, so the body uses
    // Unsafe.Add instead of bounds-checked float[,] indexing. Caller pins
    // the ref once per row in the Parallel.For body and passes idx/stride
    // forward; helpers stay [AggressiveInlining] so the call vanishes.

    /// <summary>
    /// Green at a red or blue site, choosing among the four cardinal directions.
    /// </summary>
    /// <remarks>
    /// <para><b>Every gradient term compares two samples of the SAME colour, and that is the whole
    /// point of them.</b> A gradient has to be zero on a flat field whatever the colours are doing, or
    /// it is not measuring structure -- it is measuring the colour of the sky, and the threshold then
    /// selects on colour. These used to be <c>|2g - v - c|</c>, which is <c>2*(green - centre)</c> on a
    /// flat field: a colour difference wearing a gradient's name, and it was ALSO an affine function of
    /// the value it selects (<c>val = c + signed_grad / 2</c>), so "keep the smallest gradient" meant
    /// literally "keep the value nearest the centre pixel's own level".</para>
    /// <para><b>Measured on a real OSC sub</b> (SV605CC, GRBG, L-Quad; R 1472, G 2680, B 2888 ADU):
    /// green interpolated at a BLUE site read 2779 against a true 2680, while at a red site it was
    /// right. Blue sits near green, so the four gradients came out small and comparable and the 1.5x
    /// threshold really did select; red sits far below, so every direction cleared the threshold and
    /// the average came out unbiased. Blue sites occupy alternate rows AND alternate columns, so the
    /// bias landed as a two-pixel alternation on both axes -- 6.4 display levels against a 12-level
    /// pixel noise, i.e. the fine stripes seen at 1:1, thirty times what MHC and AHD show on the same
    /// frame.</para>
    /// <para>So: the centre-colour sample two away gives each direction its own term (<c>|v - c|</c>,
    /// both the centre's colour), and the green pair across the axis gives the shared term
    /// (<c>|gN - gS|</c>, both green) that tells a vertical edge from a horizontal one. Both are zero
    /// on a flat field, so the selection can no longer see the sky's colour -- and because the value's
    /// correction term is <c>(c - v) / 2</c>, whose mean is zero, selecting on <c>|v - c|</c> pulls it
    /// toward the raw green sample rather than toward the centre's level.</para>
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    private static float InterpolateGreenAtRBVNG(ref float src0, int idx, int stride)
    {
        // Interpolate green at R or B position using 4 cardinal directions
        float center = Unsafe.Add(ref src0, idx);

        float gN = Unsafe.Add(ref src0, idx - stride);
        float gS = Unsafe.Add(ref src0, idx + stride);
        float gW = Unsafe.Add(ref src0, idx - 1);
        float gE = Unsafe.Add(ref src0, idx + 1);

        // Green variation ACROSS each axis: shared by the two directions along it, which is what lets
        // an edge running one way rule out the pair running the other way. Green-to-green, so zero on
        // a flat field.
        float gVert = MathF.Abs(gN - gS);
        float gHoriz = MathF.Abs(gW - gE);

        // North: green at y-1, the centre's own colour at y-2.
        float vN = Unsafe.Add(ref src0, idx - 2 * stride);
        float gradN = MathF.Abs(vN - center) + gVert;
        float valN = gN + (center - vN) * 0.5f;

        // South
        float vS = Unsafe.Add(ref src0, idx + 2 * stride);
        float gradS = MathF.Abs(vS - center) + gVert;
        float valS = MathF.FusedMultiplyAdd(center - vS, 0.5f, gS);

        // West
        float vW = Unsafe.Add(ref src0, idx - 2);
        float gradW = MathF.Abs(vW - center) + gHoriz;
        float valW = MathF.FusedMultiplyAdd(center - vW, 0.5f, gW);

        // East
        float vE = Unsafe.Add(ref src0, idx + 2);
        float gradE = MathF.Abs(vE - center) + gHoriz;
        float valE = MathF.FusedMultiplyAdd(center - vE, 0.5f, gE);

        // Find minimum gradient and threshold
        float minGrad = MathF.Min(MathF.Min(gradN, gradS), MathF.Min(gradW, gradE));
        float threshold = minGrad * 1.5f;

        // Average values within threshold
        float sum = 0;
        int count = 0;

        if (gradN <= threshold) { sum += valN; count++; }
        if (gradS <= threshold) { sum += valS; count++; }
        if (gradW <= threshold) { sum += valW; count++; }
        if (gradE <= threshold) { sum += valE; count++; }

        return count > 0 ? sum / count : valN;
    }

    /// <summary>
    /// Red or blue at a green site whose same-colour neighbours lie in the same ROW.
    /// </summary>
    /// <remarks>
    /// The two candidates are the centre's horizontal neighbours, which are NOT the centre's colour,
    /// so <c>|neighbour - centre|</c> was a colour difference and the threshold selected on it: the
    /// estimate was pulled toward the green level whenever the interpolated channel sat near green.
    /// The green two away is the same colour as the centre, so <c>|g2 - centre|</c> asks the question
    /// actually wanted -- is this side across an edge -- and is zero on a flat field. See
    /// <see cref="InterpolateGreenAtRBVNG"/> for the measurement that found the class.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    private static float InterpolateHorizontalVNG(ref float src0, int idx, float noiseFloor)
    {
        // Interpolate R or B at green position from horizontal neighbors
        float center = Unsafe.Add(ref src0, idx);
        float left = Unsafe.Add(ref src0, idx - 1);
        float right = Unsafe.Add(ref src0, idx + 1);

        float gradL = MathF.Abs(Unsafe.Add(ref src0, idx - 2) - center);
        float gradR = MathF.Abs(Unsafe.Add(ref src0, idx + 2) - center);

        float minGrad = MathF.Min(gradL, gradR);
        float threshold = MathF.FusedMultiplyAdd(minGrad, 1.5f, noiseFloor);

        float sum = 0;
        int count = 0;

        if (gradL <= threshold) { sum += left; count++; }
        if (gradR <= threshold) { sum += right; count++; }

        return count > 0 ? sum / count : (left + right) * 0.5f;
    }

    /// <summary>The transpose of <see cref="InterpolateHorizontalVNG"/>: same-colour neighbours in the
    /// same COLUMN, and the same same-colour gradient rule.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    private static float InterpolateVerticalVNG(ref float src0, int idx, int stride, float noiseFloor)
    {
        // Interpolate R or B at green position from vertical neighbors
        float center = Unsafe.Add(ref src0, idx);
        float top = Unsafe.Add(ref src0, idx - stride);
        float bottom = Unsafe.Add(ref src0, idx + stride);

        float gradT = MathF.Abs(Unsafe.Add(ref src0, idx - 2 * stride) - center);
        float gradB = MathF.Abs(Unsafe.Add(ref src0, idx + 2 * stride) - center);

        float minGrad = MathF.Min(gradT, gradB);
        float threshold = MathF.FusedMultiplyAdd(minGrad, 1.5f, noiseFloor);

        float sum = 0;
        int count = 0;

        if (gradT <= threshold) { sum += top; count++; }
        if (gradB <= threshold) { sum += bottom; count++; }

        return count > 0 ? sum / count : (top + bottom) * 0.5f;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    private static float InterpolateDiagonalVNG(ref float src0, int idx, int stride, float noiseFloor)
    {
        // Interpolate R at B or B at R from 4 diagonal neighbors
        float center = Unsafe.Add(ref src0, idx);

        float nw = Unsafe.Add(ref src0, idx - stride - 1);
        float ne = Unsafe.Add(ref src0, idx - stride + 1);
        float sw = Unsafe.Add(ref src0, idx + stride - 1);
        float se = Unsafe.Add(ref src0, idx + stride + 1);

        // Green values at cardinal neighbors
        float gN = Unsafe.Add(ref src0, idx - stride);
        float gS = Unsafe.Add(ref src0, idx + stride);
        float gW = Unsafe.Add(ref src0, idx - 1);
        float gE = Unsafe.Add(ref src0, idx + 1);

        // Same-colour gradients, as everywhere else here: the diagonal TWO away carries the centre's
        // own colour (the candidates one away do not), and the green pair flanking each diagonal is
        // green-to-green already. Both zero on a flat field. |candidate - centre| was red-minus-blue,
        // which on this frame's levels is 1416 ADU of pure colour -- so large that the 1.5x threshold
        // admitted all four directions and the selection never ran at all.
        float gradNW = MathF.Abs(Unsafe.Add(ref src0, idx - 2 * stride - 2) - center) + MathF.Abs(gN - gW);
        float gradNE = MathF.Abs(Unsafe.Add(ref src0, idx - 2 * stride + 2) - center) + MathF.Abs(gN - gE);
        float gradSW = MathF.Abs(Unsafe.Add(ref src0, idx + 2 * stride - 2) - center) + MathF.Abs(gS - gW);
        float gradSE = MathF.Abs(Unsafe.Add(ref src0, idx + 2 * stride + 2) - center) + MathF.Abs(gS - gE);

        float minGrad = MathF.Min(MathF.Min(gradNW, gradNE), MathF.Min(gradSW, gradSE));
        float threshold = MathF.FusedMultiplyAdd(minGrad, 1.5f, noiseFloor);

        float sum = 0;
        int count = 0;

        if (gradNW <= threshold) { sum += nw; count++; }
        if (gradNE <= threshold) { sum += ne; count++; }
        if (gradSW <= threshold) { sum += sw; count++; }
        if (gradSE <= threshold) { sum += se; count++; }

        return count > 0 ? sum / count : (nw + ne + sw + se) * 0.25f;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    private void ProcessEdgePixels(float[][,] debayered, int width, int height, int radius, int[,] bayerPattern, float scale = 1.0f, PixelRect? activeRect = null, float[,]? source = null)
    {
        // If the caller is debayering a sub-region, restrict edge-pixel
        // filling to the canvas-edge zone INSIDE that rect; pixels outside
        // the rect aren't touched (caller doesn't care about them and the
        // scratch arrays may hold pool-garbage there). Interior rects are
        // typically a no-op (fast intersection check below).
        var rect = activeRect ?? new PixelRect(0, 0, width, height);
        var rx0 = Math.Max(0, rect.X);
        var ry0 = Math.Max(0, rect.Y);
        var rx1 = Math.Min(width, rect.X + rect.Width);
        var ry1 = Math.Min(height, rect.Y + rect.Height);

        // Top and bottom edges within rect
        for (int y = ry0; y < ry1; y++)
        {
            if (y >= radius && y < height - radius) continue; // Skip interior rows

            for (int x = rx0; x < rx1; x++)
            {
                ProcessEdgePixel(debayered, x, y, width, height, bayerPattern, scale, source);
            }
        }

        // Left and right edges within rect (excluding corners already processed)
        var sideY0 = Math.Max(ry0, radius);
        var sideY1 = Math.Min(ry1, height - radius);
        for (int y = sideY0; y < sideY1; y++)
        {
            for (int x = rx0; x < Math.Min(rx1, radius); x++)
            {
                ProcessEdgePixel(debayered, x, y, width, height, bayerPattern, scale, source);
            }
            for (int x = Math.Max(rx0, width - radius); x < rx1; x++)
            {
                ProcessEdgePixel(debayered, x, y, width, height, bayerPattern, scale, source);
            }
        }
    }


    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    private void ProcessEdgePixel(float[][,] debayered, int x, int y, int width, int height, int[,] bayerPattern, float scale, float[,]? source)
    {
        var src = source ?? Planes[0].Data;
        int knownColor = bayerPattern[y & 1, x & 1];
        debayered[knownColor][y, x] = src[y, x] * scale;

        for (int c = 0; c < 3; c++)
        {
            if (c != knownColor)
            {
                debayered[c][y, x] = BilinearInterpolateColorFast(x, y, c, width, height, bayerPattern, src) * scale;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    private float BilinearInterpolateColorFast(int x, int y, int targetColor, int width, int height, int[,] bayerPattern, float[,]? source = null)
    {
        float sum = 0;
        int count = 0;
        var srcChannel = source ?? Planes[0].Data;

        int yMin = Math.Max(0, y - 2);
        int yMax = Math.Min(height - 1, y + 2);
        int xMin = Math.Max(0, x - 2);
        int xMax = Math.Min(width - 1, x + 2);

        for (int ny = yMin; ny <= yMax; ny++)
        {
            int patternY = ny & 1;
            for (int nx = xMin; nx <= xMax; nx++)
            {
                if (bayerPattern[patternY, nx & 1] == targetColor)
                {
                    sum += srcChannel[ny, nx];
                    count++;
                }
            }
        }

        return count > 0 ? sum / count : 0;
    }

    private float[]? _cfaGains;

    /// <summary>
    /// The red and blue gains relative to green (#1991), from each colour's OWN photosites (never a
    /// statistic across the mixed mosaic): the median of a row-strided sample of that colour. One pair per
    /// frame, whole-frame, so every strip of <see cref="DebayerRegionIntoAsync"/> uses the same one.
    /// Unity for a non-positive, non-finite or out-of-[0.25, 4] level, and that fallback is said at Debug
    /// (once per frame, the result being cached) naming the colour and the levels: a frame that skips the equalisation
    /// reads like any other afterwards. Cached on the first debayer, so an in-place
    /// mutator (<c>Calibrator.Apply</c>) must run BEFORE a frame is debayered; no caller debayers first.
    /// </summary>
    private (float R, float B) GetCfaGains(int[,] bayerPattern, ILogger? logger)
    {
        if (_cfaGains is { } cached) return (cached[0], cached[1]);

        var data = Planes[0].Data;
        var h = Height;
        var w = Width;
        const int rowStep = 7; // odd, so the sample walks both row parities
        var counts = new int[3];
        var buffers = new float[3][];
        var capacity = (h / rowStep + 1) * w / 2 + w;
        buffers[0] = new float[capacity];
        buffers[1] = new float[capacity * 2];
        buffers[2] = new float[capacity];
        for (var y = 0; y < h; y += rowStep)
        {
            for (var x = 0; x < w; x++)
            {
                var k = bayerPattern[y & 1, x & 1];
                var v = data[y, x];
                if (float.IsFinite(v)) buffers[k][counts[k]++] = v;
            }
        }

        // The upper middle one, as sorting them and taking the one at n / 2 gives it, to the bit.
        static float Median(float[] buf, int n) => n == 0 ? 0f : NthSmallest(buf.AsSpan(0, n), n / 2);

        var mR = Median(buffers[0], counts[0]);
        var mG = Median(buffers[1], counts[1]);
        var mB = Median(buffers[2], counts[2]);
        // Bounded like dcraw's pre_mul: a near-zero sky or a line-selective filter must not multiply that colour's
        // noise by hundreds into the green interpolation, so a ratio outside [0.25, 4] falls back to unity.
        float Bounded(string colour, float m, float g)
        {
            var r = m / g;
            if (m > 0f && g > 0f && float.IsFinite(r) && r is >= 0.25f and <= 4f)
            {
                return r;
            }

            logger?.LogDebug(
                "  [debayer] {Colour} CFA gain left at unity: median {Median:G4} against green {Green:G4} (ratio {Ratio:G4}) is not a positive ratio in [0.25, 4], so that colour is not equalised before AHD in this frame",
                colour, m, g, r);
            return 1f;
        }

        var gR = Bounded("red", mR, mG);
        var gB = Bounded("blue", mB, mG);
        _cfaGains = [gR, gB];
        return (gR, gB);
    }

    private async Task<Image> DebayerAHDAsync(float scale, CancellationToken cancellationToken, float[][,]? destination = null, PixelRect? sourceRect = null, ILogger? logger = null)
    {
        var width = Width;
        var height = Height;
        // Scratch arrays for AHD phases: pooled to avoid 6 × H×W allocations per frame
        using var debR = Array2DPool<float>.RentScoped(height, width);
        using var debG = Array2DPool<float>.RentScoped(height, width);
        using var debB = Array2DPool<float>.RentScoped(height, width);
        var debayered = new float[][,] { debR.Array, debG.Array, debB.Array };

        var bayerOffsetX = imageMeta.BayerOffsetX;
        var bayerOffsetY = imageMeta.BayerOffsetY;

        var bayerPattern = imageMeta.SensorType.GetBayerPatternMatrix(bayerOffsetX, bayerOffsetY);

        var pattern00 = bayerPattern[0, 0];
        var pattern01 = bayerPattern[0, 1];
        var pattern10 = bayerPattern[1, 0];
        var pattern11 = bayerPattern[1, 1];

        const int R = 0, G = 1, B = 2;
        const int radius = 2;
        const int homogeneityRadius = 2; // neighborhood radius for homogeneity comparison
        const int totalRadius = radius + homogeneityRadius;

        // Sub-region iteration bounds. sourceRect=null -> full frame (today's
        // behaviour, byte-equivalent). sourceRect=R -> iterate only over R.
        // Each phase consumes the previous phase's output in a halo window,
        // so the inner phases process a slab WIDER than the rect to make sure
        // the rect's edge pixels in the next phase have valid neighbours.
        // Walking the dependency chain backwards from the final Phase 4
        // outputs (which sit at rect rows):
        //  Phase 4 reads dst at y/x ± 1 (3x3 median filter)
        //    -> Phase 3 must cover rect grown by 1.
        //  Phase 3 reads rgbH/V at y/x ± homogeneityRadius
        //    -> Phase 1 must cover rect grown by (1 + homogeneityRadius).
        //  ProcessEdgePixels must fill canvas-edge pixels INSIDE rect-grown-
        //  by-1 so Phase 4's halo reads land on valid edge fill.
        // Pixels inside the rect that fall in the canvas-edge zone get the
        // standard ProcessEdgePixels treatment below.
        var rect = sourceRect ?? new PixelRect(0, 0, width, height);
        var rectRight = rect.X + rect.Width;
        var rectBottom = rect.Y + rect.Height;
        const int phase4Halo = 1;
        var phase1Grow = phase4Halo + homogeneityRadius;
        // Phase 1 (interior, radius=2 halo around source reads)
        var p1Y0 = Math.Max(radius, rect.Y - phase1Grow);
        var p1Y1 = Math.Min(height - radius, rectBottom + phase1Grow);
        var p1X0 = Math.Max(radius, rect.X - phase1Grow);
        var p1X1 = Math.Min(width - radius, rectRight + phase1Grow);
        // Phase 3 (interior, totalRadius=4 halo: phase 1 result + homogeneity
        // neighbours; grown by 1 so Phase 4's median filter reads land in
        // valid rows)
        var p3Y0 = Math.Max(totalRadius, rect.Y - phase4Halo);
        var p3Y1 = Math.Min(height - totalRadius, rectBottom + phase4Halo);
        var p3X0 = Math.Max(totalRadius, rect.X - phase4Halo);
        var p3X1 = Math.Min(width - totalRadius, rectRight + phase4Halo);
        // Phase 4 (whole rect; 3x3 median filter handles edges via copy-as-is)
        var p4Y0 = Math.Max(0, rect.Y);
        var p4Y1 = Math.Min(height, rectBottom);
        var p4X0 = Math.Max(0, rect.X);
        var p4X1 = Math.Min(width, rectRight);
        // ProcessEdgePixels target: rect grown by Phase 4's halo so dst at
        // (rect.Y - 1, *) etc. is filled with canvas-edge values where it
        // lies in the radius zone.
        var edgeFillRect = sourceRect is null
            ? (PixelRect?)null
            : new PixelRect(rect.X - phase4Halo, rect.Y - phase4Halo, rect.Width + 2 * phase4Halo, rect.Height + 2 * phase4Halo);

        // Phase 1 & 2: Build horizontal and vertical full-color interpolations in parallel
        var rgbH = destination ?? CreateChannelData(3, height, width);
        using var vR = Array2DPool<float>.RentScoped(height, width);
        using var vG = Array2DPool<float>.RentScoped(height, width);
        using var vB = Array2DPool<float>.RentScoped(height, width);
        var rgbV = new float[][,] { vR.Array, vG.Array, vB.Array };

        // Equalise the CFA gains (#1991): a scratch mosaic with R and B divided by their gain to
        // green, over every photosite phase 1 and the edge fill can read. Undone on write in phase 4.
        var (gainR, gainB) = GetCfaGains(bayerPattern, logger);
        using var eqMosaic = Array2DPool<float>.RentScoped(height, width);
        var srcChannel = eqMosaic.Array;
        {
            const int readHalo = 2;
            var fy0 = Math.Max(0, rect.Y - phase1Grow - readHalo);
            var fy1 = Math.Min(height, rectBottom + phase1Grow + readHalo);
            var fx0 = Math.Max(0, rect.X - phase1Grow - readHalo);
            var fx1 = Math.Min(width, rectRight + phase1Grow + readHalo);
            var raw = Planes[0].Data;
            var invR = 1f / gainR;
            var invB = 1f / gainB;
            for (var y = fy0; y < fy1; y++)
            {
                for (var x = fx0; x < fx1; x++)
                {
                    var k = bayerPattern[y & 1, x & 1];
                    srcChannel[y, x] = k == R ? raw[y, x] * invR : k == B ? raw[y, x] * invB : raw[y, x];
                }
            }
        }
        var rgbH_R = rgbH[R]; var rgbH_G = rgbH[G]; var rgbH_B = rgbH[B];
        var rgbV_R = rgbV[R]; var rgbV_G = rgbV[G]; var rgbV_B = rgbV[B];

        // Parallel.For runs sync bodies directly on worker threads -- no
        // per-row async lambda / Task.Run / ValueTask.CompletedTask overhead.
        // Default MaxDoP = ProcessorCount; the 4x oversubscription was a
        // holdover from per-row task scheduling and causes cache-line
        // contention on the 9 full-image scratch arrays AHD allocates.
        var parallelOptions = new ParallelOptions
        {
            CancellationToken = cancellationToken,
        };

        // Interpolate green channel using horizontal and vertical directions,
        // then R/B guided by green. Same Unsafe.Add-via-pinned-ref trick as
        // Phase 3 -- per-pixel reads/writes drop their bounds checks.
        var stridePhase1 = width;
        Parallel.For(p1Y0, p1Y1, parallelOptions, y =>
        {
            ref var src0 = ref srcChannel[0, 0];
            ref var rgbH_R0 = ref rgbH_R[0, 0];
            ref var rgbH_G0 = ref rgbH_G[0, 0];
            ref var rgbH_B0 = ref rgbH_B[0, 0];
            ref var rgbV_R0 = ref rgbV_R[0, 0];
            ref var rgbV_G0 = ref rgbV_G[0, 0];
            ref var rgbV_B0 = ref rgbV_B[0, 0];

            int patternEven = (y & 1) == 0 ? pattern00 : pattern10;
            int patternOdd = (y & 1) == 0 ? pattern01 : pattern11;

            for (int x = p1X0; x < p1X1; x++)
            {
                int knownColor = (x & 1) == 0 ? patternEven : patternOdd;
                int idx = y * stridePhase1 + x;
                float rawValue = Unsafe.Add(ref src0, idx);

                if (knownColor == G)
                {
                    // At green pixel: green is known for both directions
                    Unsafe.Add(ref rgbH_G0, idx) = rawValue;
                    Unsafe.Add(ref rgbV_G0, idx) = rawValue;

                    // Determine which color is on horizontal vs vertical neighbors
                    int neighborColor = (x & 1) == 0 ? patternOdd : patternEven;
                    bool rOnHorizontal = neighborColor == R;

                    // Simple bilinear average (AHD defers direction choice to homogeneity)
                    float hAvg = (Unsafe.Add(ref src0, idx - 1) + Unsafe.Add(ref src0, idx + 1)) * 0.5f;
                    float vAvg = (Unsafe.Add(ref src0, idx - stridePhase1) + Unsafe.Add(ref src0, idx + stridePhase1)) * 0.5f;

                    float rVal = rOnHorizontal ? hAvg : vAvg;
                    float bVal = rOnHorizontal ? vAvg : hAvg;
                    Unsafe.Add(ref rgbH_R0, idx) = rVal;
                    Unsafe.Add(ref rgbH_B0, idx) = bVal;
                    Unsafe.Add(ref rgbV_R0, idx) = rVal;
                    Unsafe.Add(ref rgbV_B0, idx) = bVal;
                }
                else
                {
                    // At R or B pixel: interpolate green directionally
                    float center = rawValue;

                    // Horizontal green interpolation (Laplacian-corrected)
                    float gW = Unsafe.Add(ref src0, idx - 1);
                    float gE = Unsafe.Add(ref src0, idx + 1);
                    float greenH = (gW + gE) * 0.5f + (2 * center - Unsafe.Add(ref src0, idx - 2) - Unsafe.Add(ref src0, idx + 2)) * 0.25f;

                    // Vertical green interpolation (Laplacian-corrected)
                    float gN = Unsafe.Add(ref src0, idx - stridePhase1);
                    float gS = Unsafe.Add(ref src0, idx + stridePhase1);
                    float greenV = (gN + gS) * 0.5f + (2 * center - Unsafe.Add(ref src0, idx - 2 * stridePhase1) - Unsafe.Add(ref src0, idx + 2 * stridePhase1)) * 0.25f;

                    Unsafe.Add(ref rgbH_G0, idx) = greenH;
                    Unsafe.Add(ref rgbV_G0, idx) = greenV;

                    // Diagonal neighbors hold the opposite color
                    float dNW = Unsafe.Add(ref src0, idx - stridePhase1 - 1);
                    float dNE = Unsafe.Add(ref src0, idx - stridePhase1 + 1);
                    float dSW = Unsafe.Add(ref src0, idx + stridePhase1 - 1);
                    float dSE = Unsafe.Add(ref src0, idx + stridePhase1 + 1);

                    // Per-pixel color-difference: each diagonal pixel's green is estimated
                    // from its 2 nearest cardinal green neighbors
                    float cdNW = dNW - (gN + gW) * 0.5f;
                    float cdNE = dNE - (gN + gE) * 0.5f;
                    float cdSW = dSW - (gS + gW) * 0.5f;
                    float cdSE = dSE - (gS + gE) * 0.5f;
                    float cdAvg = (cdNW + cdNE + cdSW + cdSE) * 0.25f;

                    // Reconstruct: opposite = green_interpolated + color_difference.
                    // Branch on knownColor so we can use named refs instead of
                    // rgbH[oppositeColor] (which would defeat the unchecked-access
                    // win by going through the ref array indexer).
                    float oppositeH = greenH + cdAvg;
                    float oppositeV = greenV + cdAvg;
                    if (knownColor == R)
                    {
                        Unsafe.Add(ref rgbH_R0, idx) = rawValue;
                        Unsafe.Add(ref rgbV_R0, idx) = rawValue;
                        Unsafe.Add(ref rgbH_B0, idx) = oppositeH;
                        Unsafe.Add(ref rgbV_B0, idx) = oppositeV;
                    }
                    else // knownColor == B
                    {
                        Unsafe.Add(ref rgbH_B0, idx) = rawValue;
                        Unsafe.Add(ref rgbV_B0, idx) = rawValue;
                        Unsafe.Add(ref rgbH_R0, idx) = oppositeH;
                        Unsafe.Add(ref rgbV_R0, idx) = oppositeV;
                    }
                }
            }
        });

        // Phase 3: Compute homogeneity and select best direction.
        // Hot path: ~150 reads per output pixel x 9M pixels = 1.3 G reads.
        // float[,] indexing pays 2 bounds checks per access; we pin refs to
        // each scratch array's (0,0) and use Unsafe.Add for raw offset reads.
        // Per-row cost is 9 bounds-checked ref grabs paid once; per-pixel
        // cost is 0 bounds checks. Algorithm + arithmetic order unchanged,
        // so DebayerRegressionTests guarantees byte-identical output.
        var dstR = debayered[R]; var dstG = debayered[G]; var dstB = debayered[B];
        var stride = width;

        Parallel.For(p3Y0, p3Y1, parallelOptions, y =>
        {
            ref var rgbH_R0 = ref rgbH_R[0, 0];
            ref var rgbH_G0 = ref rgbH_G[0, 0];
            ref var rgbH_B0 = ref rgbH_B[0, 0];
            ref var rgbV_R0 = ref rgbV_R[0, 0];
            ref var rgbV_G0 = ref rgbV_G[0, 0];
            ref var rgbV_B0 = ref rgbV_B[0, 0];
            ref var dstR0 = ref dstR[0, 0];
            ref var dstG0 = ref dstG[0, 0];
            ref var dstB0 = ref dstB[0, 0];

            for (int x = p3X0; x < p3X1; x++)
            {
                int homH = 0, homV = 0;
                var centerIdx = y * stride + x;

                // Cache center RGB once; reused in the tie-break tail below.
                float cHR = Unsafe.Add(ref rgbH_R0, centerIdx);
                float cHG = Unsafe.Add(ref rgbH_G0, centerIdx);
                float cHB = Unsafe.Add(ref rgbH_B0, centerIdx);
                float lH = RgbToLuma(cHR, cHG, cHB);
                float aH = cHR - cHG;
                float bH = cHB - cHG;

                float cVR = Unsafe.Add(ref rgbV_R0, centerIdx);
                float cVG = Unsafe.Add(ref rgbV_G0, centerIdx);
                float cVB = Unsafe.Add(ref rgbV_B0, centerIdx);
                float lV = RgbToLuma(cVR, cVG, cVB);
                float aV = cVR - cVG;
                float bV = cVB - cVG;

                for (int dy = -homogeneityRadius; dy <= homogeneityRadius; dy++)
                {
                    for (int dx = -homogeneityRadius; dx <= homogeneityRadius; dx++)
                    {
                        if (dx == 0 && dy == 0) continue;

                        int neighborIdx = centerIdx + dy * stride + dx;

                        // Horizontal neighbor differences
                        float nHR = Unsafe.Add(ref rgbH_R0, neighborIdx);
                        float nHG = Unsafe.Add(ref rgbH_G0, neighborIdx);
                        float nHB = Unsafe.Add(ref rgbH_B0, neighborIdx);
                        float nlH = RgbToLuma(nHR, nHG, nHB);
                        float naH = nHR - nHG;
                        float nbH = nHB - nHG;
                        float diffH = MathF.Abs(lH - nlH) + MathF.Abs(aH - naH) + MathF.Abs(bH - nbH);

                        // Vertical neighbor differences
                        float nVR = Unsafe.Add(ref rgbV_R0, neighborIdx);
                        float nVG = Unsafe.Add(ref rgbV_G0, neighborIdx);
                        float nVB = Unsafe.Add(ref rgbV_B0, neighborIdx);
                        float nlV = RgbToLuma(nVR, nVG, nVB);
                        float naV = nVR - nVG;
                        float nbV = nVB - nVG;
                        float diffV = MathF.Abs(lV - nlV) + MathF.Abs(aV - naV) + MathF.Abs(bV - nbV);

                        // Lower difference = more homogeneous
                        if (diffH < diffV) homH++;
                        else if (diffV < diffH) homV++;
                    }
                }

                // Select the direction with higher homogeneity, or average if tied.
                // Reuse cached center values instead of re-reading rgbH/V.
                if (homH > homV)
                {
                    Unsafe.Add(ref dstR0, centerIdx) = cHR;
                    Unsafe.Add(ref dstG0, centerIdx) = cHG;
                    Unsafe.Add(ref dstB0, centerIdx) = cHB;
                }
                else if (homV > homH)
                {
                    Unsafe.Add(ref dstR0, centerIdx) = cVR;
                    Unsafe.Add(ref dstG0, centerIdx) = cVG;
                    Unsafe.Add(ref dstB0, centerIdx) = cVB;
                }
                else
                {
                    Unsafe.Add(ref dstR0, centerIdx) = (cHR + cVR) * 0.5f;
                    Unsafe.Add(ref dstG0, centerIdx) = (cHG + cVG) * 0.5f;
                    Unsafe.Add(ref dstB0, centerIdx) = (cHB + cVB) * 0.5f;
                }
            }
        });

        // Fill edge pixels with bilinear interpolation before artifact reduction.
        // For sub-region calls, only process canvas-edge pixels intersecting
        // the rect-grown-by-Phase4-halo (typically zero work for interior strips).
        ProcessEdgePixels(debayered, width, height, totalRadius, bayerPattern, scale: 1.0f, edgeFillRect, srcChannel);

        // Phase 4: Artifact reduction - 3×3 median filter on color differences (R-G) and (B-G)
        // This smooths the abrupt H/V direction switching that causes per-pixel colour noise
        // Reuse rgbH: it is dead after Phase 3 (saves one full 3-channel allocation)
        var filtered = rgbH;
        var filtR = filtered[R]; var filtG = filtered[G]; var filtB = filtered[B];

        Parallel.For(p4Y0, p4Y1, parallelOptions, y =>
        {
            Span<float> medianBuf = stackalloc float[9];

            for (int x = p4X0; x < p4X1; x++)
            {
                // Green channel is kept as-is
                filtG[y, x] = dstG[y, x] * scale;

                if (y >= 1 && y < height - 1 && x >= 1 && x < width - 1)
                {
                    // Apply median filter on color differences for R and B
                    float gCenter = dstG[y, x];

                    for (int c = 0; c < 3; c += 2) // R (0) and B (2) only
                    {
                        var dstC = debayered[c];
                        int idx = 0;
                        for (int dy = -1; dy <= 1; dy++)
                        {
                            for (int dx = -1; dx <= 1; dx++)
                            {
                                medianBuf[idx++] = dstC[y + dy, x + dx] - dstG[y + dy, x + dx];
                            }
                        }

                        filtered[c][y, x] = (gCenter + MedianFast(medianBuf)) * (scale * (c == R ? gainR : gainB));
                    }
                }
                else
                {
                    // Edge pixels: copy as-is
                    filtR[y, x] = dstR[y, x] * (scale * gainR);
                    filtB[y, x] = dstB[y, x] * (scale * gainB);
                }
            }
        });

        return new Image(filtered, BitDepth.Float32,
            MaxValue * scale,
            MinValue * scale,
            pedestal * scale,
            RescaleMeta(scale) with
            {
                SensorType = SensorType.Color,
                BayerOffsetX = 0,
                BayerOffsetY = 0
            });

        [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
        static float RgbToLuma(float r, float g, float b)
        {
            // Hot-loop FMA form retained explicitly. Weights pulled from
            // LumaWeighting.Rec709 (single source of truth) but written as
            // a literal capture so the JIT folds them as constants.
            var (wR, wG, wB) = LumaWeighting.Rec709.Weights;
            return MathF.FusedMultiplyAdd(wR, r, MathF.FusedMultiplyAdd(wG, g, wB * b));
        }
    }
}
