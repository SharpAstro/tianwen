using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using TianWen.Lib.Imaging.Grading;

namespace TianWen.Lib.Sequencing;

/// <summary>
/// The light of its target that one telescope took through the clearest sky, by filter and gain: what later frames are compared with to say whether
/// the sky lets the starlight through (<see cref="Starlight"/>).
/// </summary>
/// <remarks>The clearest and not the newest: fog or dew that thickens from light to light would take the newest along with it.</remarks>
internal sealed class ClearSky
{
    private readonly Dictionary<(int FilterPosition, short Gain), Starlight> _clearest = [];

    /// <summary>Takes a light that was not judged cloud: kept where it is the first of its filter and gain, or shows more starlight than the one kept.</summary>
    public void Add(in FrameMetrics metrics, Starlight light)
    {
        var setting = (metrics.FilterPosition, metrics.Gain);
        if (!_clearest.TryGetValue(setting, out var clearest) || light.ShareOf(clearest) is not <= 1f)
        {
            _clearest[setting] = light;
        }
    }

    /// <summary>The share of the starlight that a light shows of the clearest one through its filter at its gain, or null when there is none to compare it with.</summary>
    public float? ShareOf(in FrameMetrics metrics, Starlight light)
        => _clearest.TryGetValue((metrics.FilterPosition, metrics.Gain), out var clearest) ? light.ShareOf(clearest) : null;

    /// <summary>
    /// What to test the sky against with the camera at <paramref name="gain"/>: the clearest light through the filter in place, else through the filter that
    /// a test takes the shortest time with. False when this telescope took no clear light of the target at that gain.
    /// </summary>
    /// <param name="filterPosition">The wheel's slot in place.</param>
    /// <param name="testThrough">The slot the answer was taken through, which is where the wheel has to be for the test.</param>
    public bool TryGetForTest(int filterPosition, short gain, out int testThrough, [NotNullWhen(true)] out Starlight? clearest)
    {
        testThrough = filterPosition;
        if (_clearest.TryGetValue((filterPosition, gain), out clearest))
        {
            return true;
        }

        foreach (var (setting, light) in _clearest)
        {
            if (setting.Gain == gain && (clearest is null || light.TestExposure < clearest.TestExposure))
            {
                (testThrough, clearest) = (setting.FilterPosition, light);
            }
        }
        return clearest is not null;
    }
}
