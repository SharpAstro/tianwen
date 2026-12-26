using System;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using TianWen.Lib.Geometry;

namespace TianWen.Lib.Imaging;

public partial class Image
{
    /// <summary>
    /// Returns a bilinearly-resampled copy of this image at the requested
    /// dimensions. NaN pixels are propagated -- if any of the 4 neighbours
    /// is NaN, the output pixel is NaN.
    /// </summary>
    /// <remarks>
    /// <para>Matches OpenCV's <c>cv2.resize(..., interpolation=cv2.INTER_LINEAR)</c>
    /// pixel-centre convention: the source sampling coordinate for output
    /// pixel <c>(y_t, x_t)</c> is <c>((y_t + 0.5) * srcH / newH - 0.5, ...)</c>.
    /// Used by ML preprocessing that needs a fixed-size input plate (e.g.
    /// GraXpert BGE's 240x240 model input).</para>
    ///
    /// <para>WCS / ImageMeta are passed through verbatim. Callers that need
    /// scale-aware WCS (CD matrix scaling) should adjust externally -- this
    /// primitive does not pretend to know about projection geometry.</para>
    /// </remarks>
    public Image BilinearResize(int newWidth, int newHeight)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(newWidth);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(newHeight);

        var (channels, srcW, srcH) = Shape;
        if (newWidth == srcW && newHeight == srcH)
        {
            // No-op: identity resize. Build a shallow copy of channel data
            // so the result remains an independent Image (callers may .Release
            // intermediates without affecting `this`).
            var same = CreateChannelData(channels, srcH, srcW);
            for (var c = 0; c < channels; c++)
            {
                GetChannelSpan(c).CopyTo(MemoryMarshal.CreateSpan(ref same[c][0, 0], srcW * srcH));
            }
            return new Image(same, BitDepth, MaxValue, MinValue, Pedestal, imageMeta);
        }

        var sx = (double)srcW / newWidth;
        var sy = (double)srcH / newHeight;
        var newData = CreateChannelData(channels, newHeight, newWidth);
        var actualMax = float.NegativeInfinity;
        var actualMin = float.PositiveInfinity;

        for (var c = 0; c < channels; c++)
        {
            var src = GetChannelSpan(c);
            var dst = MemoryMarshal.CreateSpan(ref newData[c][0, 0], newWidth * newHeight);
            for (var y = 0; y < newHeight; y++)
            {
                // Clamp the *sample location* before extracting integer + fractional
                // parts -- matches BORDER_REPLICATE semantics. Clamping y0 after
                // computing dy preserves a stale fractional weight at the edge,
                // which produces a non-monotonic dip on linear inputs at x=0.
                var fy = (y + 0.5) * sy - 0.5;
                if (fy < 0) fy = 0;
                else if (fy > srcH - 1) fy = srcH - 1;
                var y0 = (int)Math.Floor(fy);
                var dy = (float)(fy - y0);
                var y1 = y0 + 1; if (y1 > srcH - 1) y1 = srcH - 1;
                for (var x = 0; x < newWidth; x++)
                {
                    var fx = (x + 0.5) * sx - 0.5;
                    if (fx < 0) fx = 0;
                    else if (fx > srcW - 1) fx = srcW - 1;
                    var x0 = (int)Math.Floor(fx);
                    var dx = (float)(fx - x0);
                    var x1 = x0 + 1; if (x1 > srcW - 1) x1 = srcW - 1;

                    var v00 = src[y0 * srcW + x0];
                    var v01 = src[y0 * srcW + x1];
                    var v10 = src[y1 * srcW + x0];
                    var v11 = src[y1 * srcW + x1];

                    float v;
                    if (float.IsNaN(v00) || float.IsNaN(v01) || float.IsNaN(v10) || float.IsNaN(v11))
                    {
                        v = float.NaN;
                    }
                    else
                    {
                        var top = v00 * (1f - dx) + v01 * dx;
                        var bot = v10 * (1f - dx) + v11 * dx;
                        v = top * (1f - dy) + bot * dy;
                        if (v < actualMin) actualMin = v;
                        if (v > actualMax) actualMax = v;
                    }
                    dst[y * newWidth + x] = v;
                }
            }
        }

        if (float.IsNegativeInfinity(actualMax)) actualMax = MaxValue;
        if (float.IsPositiveInfinity(actualMin)) actualMin = MinValue;
        return new Image(newData, BitDepth, actualMax, actualMin, Pedestal, imageMeta);
    }

    /// <summary>
    /// This image at <paramref name="newWidth"/> by <paramref name="newHeight"/> as a picture a person keeps: an axis that
    /// shrinks is averaged over the source pixels each new pixel covers, and one that grows is interpolated linearly.
    /// </summary>
    /// <remarks>
    /// <para><b>Why not <see cref="BilinearResize"/>.</b> That one samples four neighbours whatever the factor, which is what a
    /// model's input plate is defined by; at a quarter of the size it reads a quarter of the pixels, so a star between two
    /// samples is gone and the noise stays what it was. Here every source pixel counts, each by the share of it a new pixel
    /// covers, so the mean level holds and the noise falls as it does for a bin.</para>
    /// <para><b>The level is the source's</b>: an average, not a sum. A NaN is a sample that is not there and is left out; a new
    /// pixel is NaN only where every sample under it is, as <see cref="Downsample"/> does it. An exact zero is a VALUE, since a
    /// stars plate is zero between its stars; so a stacked master's uncovered ring is cropped off first, or its inner edge comes
    /// out as a line of half-lit pixels.</para>
    /// <para><b>What the metadata says of the pixel grid follows it</b>: the pixel size and a declared scale, the lit and the
    /// shielded section. An origin on a stack's frame and a limb's edge are in pixels this image no longer has, so they are
    /// dropped. The plate solution is the caller's: <see cref="Astrometry.WCS.ResizedBy"/>.</para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">A raw colour mosaic: its neighbours are different colours.</exception>
    public Image Resize(int newWidth, int newHeight)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(newWidth);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(newHeight);
        if (IsCfaMosaic)
        {
            throw new InvalidOperationException("A raw colour mosaic cannot be resized: averaging its neighbours mixes red, green and blue. Debayer it first.");
        }

        var (channels, sourceWidth, sourceHeight) = Shape;
        var (across, down) = (ResizeTaps.For(sourceWidth, newWidth), ResizeTaps.For(sourceHeight, newHeight));
        var planes = CreateChannelData(channels, newHeight, newWidth);
        var (max, min) = (float.NegativeInfinity, float.PositiveInfinity);
        for (var c = 0; c < channels; c++)
        {
            var source = Planes[c].Data;
            var target = planes[c];
            Parallel.For(0, newHeight, y =>
            {
                var rowWeights = down.WeightsOf(y);
                var firstRow = down.FirstOf(y);
                var row = MemoryMarshal.CreateSpan(ref target[y, 0], newWidth);
                for (var x = 0; x < newWidth; x++)
                {
                    var columnWeights = across.WeightsOf(x);
                    var firstColumn = across.FirstOf(x);
                    var (sum, weight) = (0.0, 0.0);
                    for (var j = 0; j < rowWeights.Length; j++)
                    {
                        var samples = MemoryMarshal.CreateReadOnlySpan(ref source[firstRow + j, firstColumn], columnWeights.Length);
                        for (var i = 0; i < samples.Length; i++)
                        {
                            if (!float.IsNaN(samples[i]))
                            {
                                var w = (double)rowWeights[j] * columnWeights[i];
                                sum += w * samples[i];
                                weight += w;
                            }
                        }
                    }

                    row[x] = weight > 0 ? (float)(sum / weight) : float.NaN;
                }
            });

            foreach (var v in MemoryMarshal.CreateReadOnlySpan(ref target[0, 0], newWidth * newHeight))
            {
                // Both comparisons are false for a NaN.
                if (v > max)
                {
                    max = v;
                }
                if (v < min)
                {
                    min = v;
                }
            }
        }

        var meta = MetaForGrid((double)sourceWidth / newWidth, (double)sourceHeight / newHeight);
        // Averages of integer samples are not integers, so the result is float whatever the source was.
        return new Image(planes, BitDepth.Float32, float.IsFinite(max) ? max : MaxValue, float.IsFinite(min) ? min : MinValue, Pedestal, meta, SamplesAreUnitReferred);
    }

    /// <summary>
    /// This image's metadata for a grid whose pixels are <paramref name="factorX"/> by <paramref name="factorY"/> times the
    /// size of its own: the ONE routine <see cref="Resize"/> and <see cref="Downsample"/> and <see cref="Bin"/> share. The pixel
    /// size and a declared scale, the lit, the shielded and the stack's section, and the drift follow the grid; the canvas origin and a
    /// limb's edge are in pixels this image no longer has, so they are dropped. What is not in pixels stays (ALIGNMNT, the
    /// target body, the rate source, REFFRAME).
    /// </summary>
    internal ImageMeta MetaForGrid(double factorX, double factorY)
    {
        return imageMeta with
        {
            // The pixel itself is larger or smaller; BinX stays what the camera did.
            PixelSizeX = (float)(imageMeta.PixelSizeX * factorX),
            PixelSizeY = (float)(imageMeta.PixelSizeY * factorY),
            DeclaredPixelScale = (float)(imageMeta.DeclaredPixelScale * factorX),
            DataSection = Resized(imageMeta.DataSection),
            BiasSection = Resized(imageMeta.BiasSection),
            Alignment = imageMeta.Alignment?.ForScale(factorX, factorY),
            StackSection = Resized(imageMeta.StackSection),
            LimbEdge = null,
        };

        // Inward, so a section never claims a pixel that is only partly inside it; none when nothing whole is left.
        PixelRect? Resized(PixelRect? section)
        {
            if (section is not { } rect)
            {
                return null;
            }

            var (left, top) = ((int)Math.Ceiling(rect.X / factorX), (int)Math.Ceiling(rect.Y / factorY));
            var resized = new PixelRect(left, top, (int)Math.Floor(rect.Right / factorX) - left, (int)Math.Floor(rect.Bottom / factorY) - top);
            return resized.IsEmpty ? null : resized;
        }
    }

    /// <summary>
    /// <see cref="Downsample"/> as a picture a person keeps: the same block mean, but a FLOAT image, because the mean of integer
    /// samples is not an integer (a 16-bit file written back would truncate 100.75 to 100). Metadata follows
    /// <see cref="MetaForGrid"/>, as <see cref="Resize"/>'s does.
    /// </summary>
    public Image Bin(int factor)
    {
        var binned = Downsample(factor);
        if (factor == 1)
        {
            return binned;
        }

        var (channels, _, _) = binned.Shape;
        var planes = new float[channels][,];
        for (var c = 0; c < channels; c++)
        {
            planes[c] = binned.Planes[c].Data;
        }

        // The peak of the mean, as Resize measures it, not the source's.
        var (max, min) = (float.NegativeInfinity, float.PositiveInfinity);
        foreach (var plane in planes)
        {
            foreach (var v in plane)
            {
                // Both comparisons are false for a NaN.
                if (v > max)
                {
                    max = v;
                }
                if (v < min)
                {
                    min = v;
                }
            }
        }

        return new Image(planes, BitDepth.Float32, float.IsFinite(max) ? max : binned.MaxValue, float.IsFinite(min) ? min : binned.MinValue, Pedestal, binned.ImageMeta, SamplesAreUnitReferred);
    }

    // For one axis of a resize: which source samples each new pixel reads, and how much of each. Every new pixel has the same number of
    // taps, the unused ones at weight 0, so a row is one slice of one array.
    private sealed class ResizeTaps
    {
        private readonly int[] _first;
        private readonly float[] _weights;
        private readonly int _taps;

        private ResizeTaps(int[] first, float[] weights, int taps) => (_first, _weights, _taps) = (first, weights, taps);

        public int FirstOf(int index) => _first[index];

        public ReadOnlySpan<float> WeightsOf(int index) => _weights.AsSpan(index * _taps, _taps);

        public static ResizeTaps For(int source, int target)
        {
            var scale = (double)source / target;
            // Shrinking covers scale source pixels, which start and end anywhere in one: up to that many and one more.
            var taps = Math.Min(source, scale > 1 ? (int)Math.Ceiling(scale) + 1 : 2);
            var first = new int[target];
            var weights = new float[target * taps];
            for (var i = 0; i < target; i++)
            {
                if (scale > 1)
                {
                    var (from, to) = (i * scale, Math.Min((i + 1) * scale, source));
                    first[i] = Math.Min((int)Math.Floor(from), source - taps);
                    for (var t = 0; t < taps; t++)
                    {
                        var pixel = first[i] + t;
                        weights[(i * taps) + t] = (float)Math.Max(0, Math.Min(to, pixel + 1) - Math.Max(from, pixel));
                    }
                }
                else
                {
                    // Pixel centre to pixel centre, the sample place held inside the frame (BilinearResize's convention).
                    var at = Math.Clamp(((i + 0.5) * scale) - 0.5, 0, source - 1);
                    first[i] = Math.Min((int)Math.Floor(at), source - taps);
                    var fraction = (float)(at - first[i]);
                    weights[i * taps] = 1f - fraction;
                    if (taps > 1)
                    {
                        weights[(i * taps) + 1] = fraction;
                    }
                }
            }

            return new ResizeTaps(first, weights, taps);
        }
    }
}
