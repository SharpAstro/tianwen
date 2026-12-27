using System;
using System.Threading;
using System.Threading.Tasks;

namespace TianWen.Lib.Imaging;

public partial class Image
{
    /// <summary>
    /// This image flipped and turned by quarter turns: the same samples in other places, so nothing is lost and turning it back gives
    /// the image it was.
    /// </summary>
    /// <remarks>
    /// The metadata follows the pixels (<see cref="MetaFor"/>). The plate solution is the caller's:
    /// <see cref="Astrometry.WCS.ReorientedBy"/> with the same map.
    /// </remarks>
    /// <param name="map">An exact map made for this image's size (<see cref="PixelGridMap.For"/>).</param>
    /// <exception cref="InvalidOperationException">A raw colour mosaic: its Bayer pattern would turn with it, and the header's would not.</exception>
    /// <exception cref="ArgumentException">The map is not exact, or was made for an image of another size than this one (the message names both).</exception>
    public Image Reoriented(in PixelGridMap map)
    {
        ThrowIfMosaicIsTurned();
        ThrowIfMapIsForAnotherSize(map);
        if (!map.IsExact)
        {
            throw new ArgumentException("Only a flip or a quarter turn puts every pixel on a pixel; another turn resamples (RotatedAsync).", nameof(map));
        }

        var (channels, width, height) = Shape;
        var planes = CreateChannelData(channels, map.Height, map.Width);
        var (startX, startY) = ((int)Math.Round(map.Dx), (int)Math.Round(map.Dy));
        var (acrossX, acrossY, downX, downY) = ((int)map.M11, (int)map.M21, (int)map.M12, (int)map.M22);
        for (var c = 0; c < channels; c++)
        {
            var (source, target) = (Planes[c].Data, planes[c]);
            Parallel.For(0, height, y =>
            {
                var (toX, toY) = (startX + (downX * y), startY + (downY * y));
                for (var x = 0; x < width; x++)
                {
                    target[toY, toX] = source[y, x];
                    toX += acrossX;
                    toY += acrossY;
                }
            });
        }

        return new Image(planes, BitDepth, MaxValue, MinValue, Pedestal, MetaFor(map), SamplesAreUnitReferred);
    }

    /// <summary>
    /// This image flipped and turned by any angle, on an image large enough to hold all of it. A quarter turn is exact
    /// (<see cref="Reoriented"/>); another angle is resampled with the stacker's own kernel
    /// (<see cref="WarpInterpolation.Lanczos3Clamped"/>), which keeps a star's width, and the corners no pixel reaches are NaN.
    /// </summary>
    /// <remarks>
    /// An exact zero is a value to the resampler, so a stacked master's uncovered ring is cropped off first (<c>image autocrop</c>), or
    /// its inner edge comes out as a line of half-lit pixels, as <see cref="Resize"/> says of it.
    /// </remarks>
    /// <exception cref="InvalidOperationException">A raw colour mosaic.</exception>
    /// <exception cref="ArgumentException">The map was made for an image of another size than this one (the message names both).</exception>
    public async Task<Image> RotatedAsync(PixelGridMap map, CancellationToken cancellationToken = default)
    {
        ThrowIfMosaicIsTurned();
        ThrowIfMapIsForAnotherSize(map);
        if (map.IsExact)
        {
            return Reoriented(map);
        }

        var turned = await WarpToReferenceGridAsync(map.ToMatrix3x2(), map.Width, map.Height, WarpInterpolation.Lanczos3Clamped, cancellationToken);
        return new Image(turned.ResidentPlanes(), BitDepth.Float32, MaxValue, MinValue, Pedestal, MetaFor(map), SamplesAreUnitReferred);
    }

    /// <summary>
    /// A map made for another size would write outside the new image inside a parallel loop (an <see cref="IndexOutOfRangeException"/>
    /// in an <see cref="AggregateException"/>) or place pixels wrongly, so it is refused by name here.
    /// </summary>
    private void ThrowIfMapIsForAnotherSize(in PixelGridMap map)
    {
        if (map.SourceWidth != Width || map.SourceHeight != Height)
        {
            throw new ArgumentException(
                $"The map was made for an image {map.SourceWidth} x {map.SourceHeight}, but this image is {Width} x {Height}. Make it with PixelGridMap.For(image.Width, image.Height, ...).",
                nameof(map));
        }
    }

    private void ThrowIfMosaicIsTurned()
    {
        if (IsCfaMosaic)
        {
            throw new InvalidOperationException("A raw colour mosaic cannot be turned or flipped: its Bayer pattern would no longer be the one its header states. Debayer it first.");
        }
    }

    /// <summary>
    /// This image's metadata for a flip or a turn: the lit and the shielded section and the two sides of a pixel follow the grid, and so
    /// does the drift. The canvas origin is an offset along axes this image no longer has, so it is dropped, as
    /// <see cref="MetaForGrid"/> drops it. A limb's edge was read off samples a resampling changes, so only an exact map keeps it.
    /// </summary>
    internal ImageMeta MetaFor(in PixelGridMap map)
    {
        if (map.IsIdentity)
        {
            return imageMeta;
        }

        var swap = map.SwapsAxes;
        return imageMeta with
        {
            PixelSizeX = swap ? imageMeta.PixelSizeY : imageMeta.PixelSizeX,
            PixelSizeY = swap ? imageMeta.PixelSizeX : imageMeta.PixelSizeY,
            BinX = swap ? imageMeta.BinY : imageMeta.BinX,
            BinY = swap ? imageMeta.BinX : imageMeta.BinY,
            DataSection = map.Apply(imageMeta.DataSection),
            BiasSection = map.Apply(imageMeta.BiasSection),
            Alignment = imageMeta.Alignment?.ForReorientation(map),
            StackSection = map.Apply(imageMeta.StackSection),
            LimbEdge = map.IsExact ? imageMeta.LimbEdge : null,
        };
    }
}
