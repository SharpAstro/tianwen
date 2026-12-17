using System;
using TianWen.Lib.Imaging;

namespace TianWen.AI.Imaging.RcAstro;

/// <summary>
/// Which way up an RC-Astro answer is, read off the photo's own grain: the share of neighbouring pixel pairs in which photo and
/// answer step the same way, with the answer as it stands and with its rows turned over. 0.5 is what two unrelated pictures give.
/// </summary>
/// <remarks>
/// <para>The grain and not the picture, because a sky can be nearly the same upside down: the Helix Nebula's coarse blocks agree
/// with their photo at 0.9997 as written and at 0.977 turned over, and a crowded Lagoon crop's at 0.56 and 0.35. No grain repeats
/// itself from the top of a frame to its bottom. Read on 14 real photos with StarXTerminator's answers and on three photos through
/// BlurXTerminator and NoiseXTerminator at two strengths each, the right way up gives 0.66 to 0.99 and the wrong way up 0.50,
/// every time (#2820). Reading a 26 Mpx colour photo takes about 30 ms.</para>
/// <para>It refuses only on evidence. A flat frame and a blank margin have no steps, a frame that is the same upside down reads the
/// same both ways, and a small one has too few pairs (<see cref="FewestPairs"/>): none of them is ever called upside down.</para>
/// </remarks>
/// <param name="AsWritten">The share of pairs that step the same way with the answer as it stands.</param>
/// <param name="Flipped">The same with the answer's rows turned over.</param>
/// <param name="Pairs">How many pairs the smaller of the two shares was read from.</param>
internal readonly record struct RcAstroRowAgreement(double AsWritten, double Flipped, long Pairs)
{
    /// <summary>By how much the turned-over reading has to win. Right answers read at least 0.16 the OTHER way on every photo measured.</summary>
    internal const double FlipMargin = 0.10;

    /// <summary>Under this many pairs chance alone could come near <see cref="FlipMargin"/>; at it, the margin is over four of its deviations.</summary>
    internal const int FewestPairs = 1024;

    /// <summary>Rows read per channel at most, spread over the frame's height: over a million pairs on a full-size photo.</summary>
    private const int MostRows = 512;

    /// <summary>True when the answer clearly follows the photo better with its rows turned over.</summary>
    public bool IsUpsideDown => Pairs >= FewestPairs && Flipped - AsWritten >= FlipMargin;

    /// <summary>Reads <paramref name="answer"/> against <paramref name="photo"/>; no pairs when their shapes differ.</summary>
    internal static RcAstroRowAgreement Read(Image photo, Image answer)
    {
        if (photo.Shape != answer.Shape)
        {
            return default;
        }

        var (channels, width, height) = photo.Shape;
        var rowStep = Math.Max(1, height / MostRows);
        long same = 0, against = 0, sameFlipped = 0, againstFlipped = 0;
        for (var c = 0; c < channels; c++)
        {
            var photoPlane = photo.GetChannelSpan(c);
            var answerPlane = answer.GetChannelSpan(c);
            for (var y = 0; y < height; y += rowStep)
            {
                var row = photoPlane.Slice(y * width, width);
                Count(row, answerPlane.Slice(y * width, width), ref same, ref against);
                Count(row, answerPlane.Slice((height - 1 - y) * width, width), ref sameFlipped, ref againstFlipped);
            }
        }

        var pairs = same + against;
        var pairsFlipped = sameFlipped + againstFlipped;
        return pairs == 0 || pairsFlipped == 0
            ? default
            : new RcAstroRowAgreement((double)same / pairs, (double)sameFlipped / pairsFlipped, Math.Min(pairs, pairsFlipped));
    }

    /// <summary>
    /// Counts the neighbours stepping the same way and against each other. A step of nothing on either side, and one to or from a pixel
    /// that is not a number, says nothing and counts for neither.
    /// </summary>
    private static void Count(ReadOnlySpan<float> photo, ReadOnlySpan<float> answer, ref long same, ref long against)
    {
        var up = 0;
        var down = 0;
        for (var x = 1; x < photo.Length && x < answer.Length; x++)
        {
            var product = (photo[x] - photo[x - 1]) * (answer[x] - answer[x - 1]);
            up += product > 0f ? 1 : 0;
            down += product < 0f ? 1 : 0;
        }
        same += up;
        against += down;
    }
}
