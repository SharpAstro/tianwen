using System;
using System.Collections.Immutable;
using TianWen.Lib.Imaging.Optics;

namespace TianWen.Lib.Imaging.Planetary;

/// <summary>
/// The diffraction curves worked out last, the newest first, so one that is asked for again is handed back (#2895).
/// </summary>
/// <remarks>
/// A sharpening asks for its pupil's curve once a channel every time it runs, and the viewer runs one for every stop of its dials and for
/// every new master of a live stack. The curve depends on the telescope, the wavelength, the plate scale and the window alone, so those are
/// mostly the same few: of 25 asked for while the viewer's best view was read at each stop, 4 differed, and of 30 for a colour master's
/// stops, 3. One takes 14 ms on a grid 512 wide, a quarter of a second on one 2048 wide, and a second or more on the 4096 a capture as coarse
/// as 0.9 arcsec a pixel needs, in 256 MB. Kept, it is its rings' values, 16 KB for the widest of these.
/// </remarks>
internal sealed class DiffractionCurves(int kept, Func<DiffractionCurves.Asked, RadialTransfer> workOut)
{
    /// <summary>What a curve depends on: the arguments of <see cref="PlanetaryInverse.Diffraction"/>.</summary>
    internal readonly record struct Asked(Pupil Pupil, double WavelengthM, double ArcsecPerPixel, int? ReachPx);

    private ImmutableArray<(Asked Asked, RadialTransfer Curve)> _curves = [];

    /// <summary>The curve <paramref name="asked"/> for, worked out unless it is one of those kept.</summary>
    public RadialTransfer Of(in Asked asked)
    {
        foreach (var (known, curve) in _curves)
        {
            if (known == asked)
            {
                return curve;
            }
        }

        // Worked out before the list is touched: two threads that ask for a new one at once both work it out, to the same answer.
        var made = workOut(asked);
        ImmutableInterlocked.Update(ref _curves,
            static (curves, add) => [add.Newest, .. curves.AsSpan(0, Math.Min(curves.Length, add.Kept - 1))], (Newest: (asked, made), Kept: kept));
        return made;
    }
}
