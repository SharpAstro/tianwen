using System;
using TianWen.Lib.Stat;

namespace TianWen.Lib.Imaging.Grading;

/// <summary>
/// The light of a frame's stars, brightest first and per second of exposure: what two frames of one field are compared by, however long each
/// was exposed, to say how much of the starlight gets through the sky now.
/// </summary>
/// <remarks>
/// <para><b>Why the light, and not the number of stars.</b> The number says little about the sky. The detector starts at the level that the
/// brightest thousandth of a frame lies above, so on a starry field a short frame shows many stars or few whatever the sky is like: 5 s of nine
/// real skies showed between 3 and 97 % of the stars of the light they were compared with while it was clear, and between 1 and 100 % under a
/// magnitude of cloud, which lets 0.40 of the light through. The light of the brightest stars said what the sky was like on all nine: 0.92 to 1.13
/// of the light's when clear, 0.33 to 0.46 under that magnitude (<c>docs/measurements/cloud-recovery-2026-12.md</c>).</para>
/// <para><b>How.</b> The stars of each frame are ranked by their light, and rank is compared with rank, so no star has to be found again by its
/// place: a field that drifted, or that a meridian flip turned round, reads the same. The ranks start past the stars that are saturated in either
/// frame, whose light is cut off, and a rank the later frame shows no star for counts as no light. The answer is the median of the first
/// <see cref="Ranks"/> of them.</para>
/// </remarks>
public sealed class Starlight
{
    /// <summary>How many stars past the saturated ones are compared.</summary>
    public const int Ranks = 30;

    /// <summary>
    /// What the last of the stars compared is to stand above the noise in a frame the sky is tested with: twice what the star detection asks of a
    /// star (<see cref="DetectionSnr"/>), so that it is still found when half of its light gets through.
    /// </summary>
    private const float TestFrameSnr = 2f * DetectionSnr;

    /// <summary>The signal to noise the session's star detection asks of a star.</summary>
    internal const float DetectionSnr = 10f;

    private const double ShortestTestFrameSeconds = 5;
    private const double LongestTestFrameSeconds = 60;

    private readonly float[] _perSecond; // brightest first
    private readonly int _saturated;

    private Starlight(float[] perSecond, int saturated, TimeSpan testExposure)
    {
        _perSecond = perSecond;
        _saturated = saturated;
        TestExposure = testExposure;
    }

    /// <summary>How many stars the frame shows.</summary>
    public int StarCount => _perSecond.Length;

    /// <summary>
    /// How long a frame of this field has to be for <see cref="ShareOf"/> to be asked of it: the time in which the last of the stars compared would
    /// stand <see cref="TestFrameSnr"/> above the noise if the noise did not fall with the exposure at all, as in a frame that the camera's read
    /// noise rules. In whole seconds, from 5 s to a minute, and never longer than this frame.
    /// </summary>
    public TimeSpan TestExposure { get; }

    /// <summary>The light of <paramref name="stars"/>, as found on <paramref name="image"/>, which was exposed for <paramref name="exposure"/>.</summary>
    public static Starlight Of(Image image, StarList stars, TimeSpan exposure)
    {
        ArgumentNullException.ThrowIfNull(image);
        ArgumentNullException.ThrowIfNull(stars);

        var ranked = new (float Flux, float Snr)[stars.Count];
        var saturated = 0;
        var count = 0;
        foreach (var star in stars)
        {
            ranked[count++] = (star.Flux, star.SNR);
            if (image.IsSaturatedAt(image.ReferenceStarChannel, star.XCentroid, star.YCentroid))
            {
                saturated++;
            }
        }
        ranked.AsSpan().Sort(static (a, b) => b.Flux.CompareTo(a.Flux));

        // At least a millisecond, so a frame that states no exposure divides by something.
        var seconds = (float)Math.Max(exposure.TotalSeconds, 0.001);
        var perSecond = new float[count];
        for (var i = 0; i < count; i++)
        {
            perSecond[i] = ranked[i].Flux / seconds;
        }

        var last = Math.Min(saturated + Ranks, count) - 1;
        var asked = last >= 0 && ranked[last].Snr > 0f ? exposure.TotalSeconds * TestFrameSnr / ranked[last].Snr : exposure.TotalSeconds;
        // In whole seconds, which is what a camera's bulb takes.
        var test = TimeSpan.FromSeconds(Math.Ceiling(Math.Clamp(asked, ShortestTestFrameSeconds, LongestTestFrameSeconds)));
        return new Starlight(perSecond, saturated, test < exposure ? test : exposure);
    }

    /// <summary>
    /// The share of the starlight of <paramref name="clear"/> that this frame of the same field shows: about 1 through the same sky, less through
    /// cloud, fog or dew, more where <paramref name="clear"/> was itself taken through some. Null when that frame has no star to compare with: none,
    /// or none that is not saturated.
    /// </summary>
    public float? ShareOf(Starlight clear)
    {
        ArgumentNullException.ThrowIfNull(clear);

        var first = Math.Max(_saturated, clear._saturated);
        var wanted = Math.Min(Ranks, clear._perSecond.Length - first);
        if (wanted <= 0)
        {
            return null;
        }

        Span<float> shares = stackalloc float[Ranks];
        for (var i = 0; i < wanted; i++)
        {
            shares[i] = first + i < _perSecond.Length ? _perSecond[first + i] / clear._perSecond[first + i] : 0f;
        }
        return StatisticsHelper.MedianFast(shares[..wanted]);
    }
}
