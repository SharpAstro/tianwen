using System;
using System.Collections.Generic;
using System.Numerics;
using TianWen.Lib.Stat;

namespace TianWen.Lib.Imaging;

/// <summary>
/// By what share a lens draws one colour larger than another (#2916). A lens has a focal length of its own for every colour, so a wide one puts
/// red further out than green the further a star stands from the middle: 0.12 % for a 24 mm lens behind a dual-band filter, which is 2.7 px in
/// the corner of a 3,859 px wide photo. A shift of the whole colour takes nothing of that away.
/// </summary>
internal static class ColourMagnification
{
    /// <summary>Fewer stars than this say where a colour lies and not how large it is.</summary>
    public const int MinStars = 12;

    // What a run's magnification has to move in the corner to be taken out at all, px, and by how many times it has to stand over its own error.
    private const double LeastAtCornerPx = 0.05, LeastOverError = 3;

    // The error of a median, over that of a mean; of the middle slope, over that of a straight line's.
    private const double MedianError = 1.2533, SlopeError = 1.1;

    /// <summary>
    /// The share off the stars of one frame: each star's place, and how far the colour lies from the reference there. The middle slope over all
    /// pairs of stars, along both axes, each pair counting by how far apart the two stand, so neither a wrong star nor where the middle
    /// is matters. 0 for fewer than <see cref="MinStars"/>.
    /// </summary>
    public static float Fit(ReadOnlySpan<float> x, ReadOnlySpan<float> y, ReadOnlySpan<float> dx, ReadOnlySpan<float> dy)
    {
        var count = x.Length;
        if (count < MinStars)
        {
            return 0f;
        }
        using var slopes = ArrayPoolHelper.Rent<float>(count * (count - 1));
        using var weights = ArrayPoolHelper.Rent<float>(count * (count - 1));
        var slope = slopes.AsSpan();
        var weight = weights.AsSpan();
        var pairs = 0;
        for (var i = 1; i < count; i++)
        {
            for (var j = 0; j < i; j++)
            {
                var (alongX, alongY) = (x[i] - x[j], y[i] - y[j]);
                if (alongX != 0f)
                {
                    (slope[pairs], weight[pairs]) = ((dx[i] - dx[j]) / alongX, MathF.Abs(alongX));
                    pairs++;
                }
                if (alongY != 0f)
                {
                    (slope[pairs], weight[pairs]) = ((dy[i] - dy[j]) / alongY, MathF.Abs(alongY));
                    pairs++;
                }
            }
        }
        var share = StatisticsHelper.WeightedMedian(slope[..pairs], weight[..pairs]);
        return float.IsFinite(share) ? share : 0f;
    }

    /// <summary>What <see cref="Fit"/>'s share is off by: the stars' own scatter about it (<paramref name="spreadX"/>, <paramref name="spreadY"/>, px)
    /// over how far they lie from their middle <paramref name="at"/>. NaN for too few.</summary>
    public static double ErrorOf(ReadOnlySpan<float> x, ReadOnlySpan<float> y, Vector2 at, double spreadX, double spreadY)
    {
        if (x.Length < MinStars)
        {
            return double.NaN;
        }
        var lever = 0.0;
        for (var i = 0; i < x.Length; i++)
        {
            var (fromX, fromY) = ((double)x[i] - at.X, (double)y[i] - at.Y);
            lever += (fromX * fromX) + (fromY * fromY);
        }
        return lever > 0 ? SlopeError * Math.Sqrt(((spreadX * spreadX) + (spreadY * spreadY)) / 2 / lever) : double.NaN;
    }

    /// <summary>
    /// The shares of red, green and blue for a whole run. They belong to the lens and the filter, so the frames' middle one is every frame's, and a
    /// frame with too few stars for one of its own has it too. 0 for a colour whose share is not surely one, or moves nothing: its frames are then
    /// placed by their shifts alone.
    /// </summary>
    public static Vector3 OfRun(IReadOnlyCollection<ChannelOffsetsResult> readings)
    {
        return new Vector3(Of(CfaChannel.Red), Of(CfaChannel.Green), Of(CfaChannel.Blue));

        float Of(CfaChannel channel)
        {
            var shares = new List<float>(readings.Count);
            var (certainty, corner) = (0.0, 0.0);
            foreach (var reading in readings)
            {
                var offset = reading[channel];
                if (reading.IsMeasured && channel != reading.Reference && double.IsFinite(offset.LargerError))
                {
                    shares.Add((float)offset.Larger);
                    certainty += 1 / (offset.LargerError * offset.LargerError);
                    corner = reading.Middle.Length();
                }
            }
            if (shares.Count == 0)
            {
                return 0f;
            }
            var count = shares.Count;
            var (share, mad) = StatisticsHelper.MedianAndMad(shares.ToArray().AsSpan());
            // By the stars of each frame, and by how the frames differ: the larger of the two.
            var error = MedianError * Math.Max(1 / Math.Sqrt(certainty), StatisticsHelper.MAD_TO_SD * mad / Math.Sqrt(count));
            return Math.Abs(share) * corner >= LeastAtCornerPx && Math.Abs(share) >= LeastOverError * error ? share : 0f;
        }
    }
}
