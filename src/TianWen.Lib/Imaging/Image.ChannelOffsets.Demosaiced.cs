using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace TianWen.Lib.Imaging;

/// <summary>
/// What a picture holds that was made only round its stars: asked before a star is read, so that nothing is read where nothing was made. It says
/// afterwards what was missing.
/// </summary>
/// <param name="stars">How many of the stars, the brightest first, have their ground.</param>
/// <param name="reach">How far off its star a colour's light may lie, px, for all that is read of it to lie on that ground.</param>
internal sealed class StarGround(int stars, double reach)
{
    /// <summary>How many stars more the reading wanted, at the first one it came to that has no ground. 0 where every one had it.</summary>
    public int Missing { get; private set; }

    /// <summary>Whether a colour was looked for further off its stars than their ground reaches.</summary>
    public bool IsLeft { get; private set; }

    /// <summary>Whether this star of the order has its ground. If not, <paramref name="wanted"/> stars are <see cref="Missing"/>.</summary>
    public bool HasStar(int star, int wanted)
    {
        if (star < stars)
        {
            return true;
        }
        Missing = wanted;
        return false;
    }

    /// <summary>Whether a colour that lies this far off its star, px, is still on the star's ground.</summary>
    public bool Reaches(double offX, double offY)
    {
        if (Math.Abs(offX) <= reach && Math.Abs(offY) <= reach)
        {
            return true;
        }
        IsLeft = true;
        return false;
    }
}

public partial class Image
{
    // A star's ground is demosaiced as a square part of the mosaic, so wide. Along a cut that is no edge of the frame it comes out another than in the whole
    // frame, so deep: AHD, which looks furthest, fills four pixels in from an edge another way, and its median reads one further.
    private const int StarPart = 64, StarPartCut = 6;

    // So far off its star a colour may lie: the sums take their ground round that place (ColourSums.Ground), and a star's own place, its centroid in green, stands
    // up to two pixels from the detector's, rounded, which the part is laid round.
    private const double StarPartReach = (StarPart / 2) - 1 - StarPartCut - ColourSums.Ground - (ChannelOffsetMaxReferenceMove + 0.5);

    // The fewest stars worth another round, where some of the brightest were no use.
    private const int LeastMoreStars = 32;

    /// <summary>
    /// What a demosaic of this mosaic leaves of its colours' offsets: <see cref="ChannelOffsets"/> of what
    /// <see cref="DebayerAsync(DebayerAlgorithm, bool, CancellationToken)"/> answers, to the bit, without demosaicing the whole frame.
    /// </summary>
    /// <param name="debayerAlgorithm">The demosaic asked about.</param>
    /// <param name="stars">The frame's stars, as <see cref="FindStarsAsync"/> finds them on the mosaic.</param>
    /// <param name="options">The gates; <see cref="ChannelOffsetOptions.Default"/> when null.</param>
    /// <param name="cancellationToken">Cancels the demosaic.</param>
    /// <remarks>
    /// <para>The reading looks at the ground of <see cref="ChannelOffsetOptions.MaxStars"/> stars at the most, and a demosaic at a photosite and a few pixels
    /// round it. So each star's ground is cut out of the mosaic and demosaiced by itself. A stack's measuring demosaiced every light whole for this, and
    /// threw the picture away.</para>
    /// <para>The whole frame is demosaiced where the parts would be no less work (many stars on a small sensor), and where a colour lies further off
    /// than a part reaches. An image that is no mosaic has nothing to demosaic and is read as it is.</para>
    /// </remarks>
    public async Task<ChannelOffsetsResult> DemosaicedChannelOffsetsAsync(
        DebayerAlgorithm debayerAlgorithm, StarList stars, ChannelOffsetOptions? options = null, CancellationToken cancellationToken = default)
        => (await ReadDemosaicedAsync(debayerAlgorithm, stars, options, cancellationToken)).Offsets;

    /// <summary><see cref="DemosaicedChannelOffsetsAsync"/>, with how many stars' ground was demosaiced for it: 0 where it was the whole frame.</summary>
    internal async Task<(ChannelOffsetsResult Offsets, int Parts)> ReadDemosaicedAsync(
        DebayerAlgorithm debayerAlgorithm, StarList stars, ChannelOffsetOptions? options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stars);
        if (!IsCfaMosaic)
        {
            return (ChannelOffsets(stars, options: options), 0);
        }

        options ??= ChannelOffsetOptions.Default;
        var candidates = OffsetCandidates(stars, options);
        var parts = Math.Min(candidates.Count, options.MaxStars);
        if (IsLessThanTheFrame(parts, debayerAlgorithm))
        {
            // Full planes, so that a star is read at its place in the frame. Only the parts are ever written, and only they are read.
            using var red = Array2DPool<float>.RentScoped(Height, Width);
            using var green = Array2DPool<float>.RentScoped(Height, Width);
            using var blue = Array2DPool<float>.RentScoped(Height, Width);
            float[][,] planes = [red.Array, green.Array, blue.Array];
            var demosaiced = new Image(planes, BitDepth.Float32, MaxValue, MinValue, pedestal, RescaleMeta(1f) with
            {
                SensorType = SensorType.Color,
                BayerOffsetX = 0,
                BayerOffsetY = 0
            });
            var made = 0;
            while (IsLessThanTheFrame(parts, debayerAlgorithm))
            {
                await DemosaicRoundAsync(debayerAlgorithm, candidates, made, parts, planes, cancellationToken);
                made = parts;
                var ground = new StarGround(made, StarPartReach);
                var offsets = demosaiced.ReadOffsets(stars.Count, candidates, CfaChannel.Green, options, ground);
                if (ground.IsLeft)
                {
                    break;
                }
                if (ground.Missing == 0)
                {
                    return (offsets, made);
                }
                parts = Math.Min(candidates.Count, made + Math.Max(ground.Missing, LeastMoreStars));
            }
        }

        return ((await DebayerAsync(debayerAlgorithm, cancellationToken: cancellationToken)).ChannelOffsets(stars, options: options), 0);
    }

    /// <summary>Whether so many parts are clearly less work than the frame, by a demosaic that has three planes to read.</summary>
    private bool IsLessThanTheFrame(int parts, DebayerAlgorithm debayerAlgorithm)
        => debayerAlgorithm is DebayerAlgorithm.AHD or DebayerAlgorithm.VNG or DebayerAlgorithm.MHC or DebayerAlgorithm.MHCHeld
            && Width >= StarPart && Height >= StarPart && 2L * parts * StarPart * StarPart <= (long)Width * Height;

    /// <summary>Demosaics the ground of <paramref name="stars"/> from <paramref name="from"/> up to <paramref name="to"/> onto the frame's planes.</summary>
    private Task DemosaicRoundAsync(
        DebayerAlgorithm debayerAlgorithm, List<ImagedStar> stars, int from, int to, float[][,] planes, CancellationToken cancellationToken)
    {
        if (debayerAlgorithm is DebayerAlgorithm.AHD)
        {
            // The frame's, which every part is handed: a part's own photosites would say others.
            _ = GetCfaGains(imageMeta.SensorType.GetBayerPatternMatrix(imageMeta.BayerOffsetX, imageMeta.BayerOffsetY), logger: null);
        }

        return ParallelFor.RunAsync(to - from, async (nth, token) =>
        {
            var star = from + nth;
            var x0 = Math.Clamp((int)MathF.Round(stars[star].XCentroid) - (StarPart / 2), 0, Width - StarPart);
            var y0 = Math.Clamp((int)MathF.Round(stars[star].YCentroid) - (StarPart / 2), 0, Height - StarPart);
            var part = await MosaicPart(x0, y0).DebayerAsync(debayerAlgorithm, cancellationToken: token);

            // Where two stars' parts overlap both write the same values, so it does not matter which is last.
            var (left, right) = (x0 == 0 ? 0 : StarPartCut, x0 + StarPart == Width ? StarPart : StarPart - StarPartCut);
            var (top, bottom) = (y0 == 0 ? 0 : StarPartCut, y0 + StarPart == Height ? StarPart : StarPart - StarPartCut);
            for (var colour = 0; colour < planes.Length; colour++)
            {
                var made = part.GetChannelArray(colour);
                for (var y = top; y < bottom; y++)
                {
                    MemoryMarshal.CreateReadOnlySpan(ref made[y, left], right - left)
                        .CopyTo(MemoryMarshal.CreateSpan(ref planes[colour][y0 + y, x0 + left], right - left));
                }
            }
        }, cancellationToken);
    }

    /// <summary>The part of this mosaic from (<paramref name="x0"/>, <paramref name="y0"/>) on, for a demosaic: each photosite keeps its colour, and the levels are the frame's.</summary>
    private Image MosaicPart(int x0, int y0)
    {
        var mosaic = Planes[0].Data;
        var part = new float[StarPart, StarPart];
        for (var y = 0; y < StarPart; y++)
        {
            MemoryMarshal.CreateReadOnlySpan(ref mosaic[y0 + y, x0], StarPart).CopyTo(MemoryMarshal.CreateSpan(ref part[y, 0], StarPart));
        }
        return new Image([part], BitDepth, MaxValue, MinValue, pedestal, imageMeta with
        {
            BayerOffsetX = (imageMeta.BayerOffsetX + x0) & 1,
            BayerOffsetY = (imageMeta.BayerOffsetY + y0) & 1
        }, SamplesAreUnitReferred)
        { _cfaGains = _cfaGains };
    }
}
