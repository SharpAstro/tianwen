using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using TianWen.Lib.Astrometry;

namespace TianWen.Lib.Imaging.Grading;

public static partial class LightGrading
{
    /// <summary>
    /// From this multiple of the sky the Moon makes expected (<see cref="LightGradeVerdict.OverMoonlight"/>), a frame past
    /// <see cref="NightSkyCloudFrom"/> is cloud; under it the Moon explains the frame.
    /// </summary>
    /// <remarks>
    /// A night's darkest tenth is taken with the Moon down where it is down for part of the night, so a clear moonlit frame stands far over
    /// it: under a dark sky the 1.8 alone called clear frames cloud on 23 of 60 simulated nights of a lunation. The Moon's share is read off
    /// the night's own frames (<see cref="NightOfRig"/>), never off an absolute sky model: what a nanolambert adds in counts is the rig's.
    /// Measured (2026-12-22, docs/measurements/moonlit-sky-2026-12.md): no clear frame is called on 60 lunation nights at sites of 18.5 to
    /// 22 magnitudes judged as the frames land. Of the cloud the 1.8 called, 90 to 95 % of a passing bank is still called and 81 to 91 % of
    /// cloud that stays, nearly all of either once a clear night of the rig is on file, and 64 of the 73 frames of the 2026-07-06 LMC run, the
    /// owner's cloud under a 60 % Moon.
    /// </remarks>
    public const float MoonlitSkyCloudFrom = 1.5f;

    /// <summary>
    /// How many times what the darkest sky on Earth allows a night's own frames may put a nanolambert at. At that sky a count is worth the most
    /// light it can be (<see cref="Moonlight.DarkestSkyNl"/>), so no moonlight adds more; the margin is for the model.
    /// </summary>
    private const double MoonResponseMargin = 1.5;

    /// <summary>The share of a frame's own moonlight a frame must hold to say how much that light adds: one lit far less says nothing of it.</summary>
    private const double AlikeMoonlightShare = 0.5;

    /// <summary>Two nights whose darkest frames held about the same moonlight, in nanolamberts, are compared as they are.</summary>
    private const double SameMoonlightNl = 20;

    /// <summary>The least share of a reference's sky that is left where its own moonlight is taken out of it: a town's glow and the camera's offset.</summary>
    private const double LeastSkyWithoutMoon = 0.3;

    /// <summary>Whether a sky level reads as cloud: past the bar over its night's darkest, and past what the Moon explains where the Moon was up.</summary>
    internal static bool SkyReadsBright(float nightSky, float overMoonlight)
        => nightSky >= NightSkyCloudFrom && !(overMoonlight < MoonlitSkyCloudFrom);

    /// <summary>
    /// The scattered moonlight on a frame's sky (<see cref="Moonlight.SkyNl"/>), in a clean night's air and in a hazy one's: 0 with the Moon down, or
    /// where the frame does not say where it pointed.
    /// </summary>
    private readonly record struct FrameMoon(double Clean, double Hazy)
    {
        public static FrameMoon Of(in LightGrade grade)
        {
            var at = grade.Covariates;
            return at.MoonAltitudeDeg > 0
                ? new FrameMoon(
                    Moonlight.SkyNl(at.MoonAltitudeDeg, at.MoonIllumination, at.MoonSeparationDeg, at.AltitudeDeg),
                    Moonlight.SkyNl(at.MoonAltitudeDeg, at.MoonIllumination, at.MoonSeparationDeg, at.AltitudeDeg, Moonlight.HazyAir))
                : default;
        }
    }

    /// <summary>
    /// One night of one rig, filter and exposure as its own frames show it: the darkest tenth of its sky, and what each nanolambert of
    /// moonlight added to that in counts. Built once per snapshot with the other baselines; a night with the Moon down costs its one sort.
    /// </summary>
    private sealed class NightOfRig
    {
        private readonly MoonResponse? _clean;
        private readonly MoonResponse? _hazy;
        private readonly double _hazyAtDarkest;

        /// <summary>The night's darkest tenth of sky, in counts.</summary>
        public float Darkest { get; }

        /// <summary>The moonlight that sky held already (nL, clean air): 0 where those frames were taken with the Moon down.</summary>
        public double MoonAtDarkest { get; }

        /// <summary>Reads a night from its frames, of which there is at least one; their order is not kept.</summary>
        public NightOfRig(List<(float Level, FrameMoon Moon)> frames)
        {
            frames.Sort(static (a, b) => a.Level.CompareTo(b.Level));
            Darkest = frames[frames.Count / 10].Level;
            var moonUp = false;
            foreach (var (_, moon) in frames)
            {
                moonUp |= moon.Clean > 0;
            }
            if (moonUp)
            {
                MoonAtDarkest = AtDarkest(frames, Darkest, static moon => moon.Clean);
                _hazyAtDarkest = AtDarkest(frames, Darkest, static moon => moon.Hazy);
                _clean = MoonResponse.Read(frames, Darkest, MoonAtDarkest, static moon => moon.Clean);
                _hazy = MoonResponse.Read(frames, Darkest, _hazyAtDarkest, static moon => moon.Hazy);
            }
        }

        /// <summary>
        /// The most counts so much <paramref name="more"/> moonlight can have added to this rig's sky, in the air that allows the more: what a
        /// nanolambert adds is not read off the night here, so its bound stands in for it (<see cref="MoonResponseMargin"/>).
        /// </summary>
        public double MostAdded(in FrameMoon more)
            => Math.Max(0, Math.Max(MostPerNl(Darkest, MoonAtDarkest) * more.Clean, MostPerNl(Darkest, _hazyAtDarkest) * more.Hazy));

        /// <summary>
        /// <paramref name="level"/> over the clear sky this night makes expected under <paramref name="moon"/>: its darkest, and for the light the
        /// Moon adds to that the more of two airs, since a frame is cloud only where neither explains it. NaN where the Moon put no more light
        /// on the frame than on the night's darkest, was down, or the frame does not say where it pointed: such a frame is read against
        /// the night's darkest alone, as with no Moon.
        /// </summary>
        /// <param name="level">The frame's sky level in counts.</param>
        /// <param name="moon">The frame's own moonlight.</param>
        /// <param name="perNanolambertOnFile">What the rig's clear nights on file say a nanolambert adds, NaN for none. It holds the night's own
        /// reading between once and <see cref="MoonResponseMargin"/> times that: a run cloudy since the Moon rose has only cloud to read it from.</param>
        public float OverMoonlight(float level, in FrameMoon moon, float perNanolambertOnFile = float.NaN)
        {
            var clean = _clean?.AddedAt(moon.Clean);
            var hazy = _hazy?.AddedAt(moon.Hazy);
            if (clean is null && hazy is null)
            {
                return float.NaN;
            }
            var added = Math.Max(clean ?? 0, hazy ?? 0);
            var over = moon.Clean - MoonAtDarkest;
            if (float.IsFinite(perNanolambertOnFile) && over > 0)
            {
                added = Math.Clamp(added, perNanolambertOnFile * over, MoonResponseMargin * perNanolambertOnFile * over);
            }
            return (float)(level / (Darkest + added));
        }

        private static double MostPerNl(float darkest, double moonAtDarkest) => MoonResponseMargin * darkest / (Moonlight.DarkestSkyNl + moonAtDarkest);

        /// <summary>The median moonlight of the frames no brighter than the night's darkest tenth. <paramref name="frames"/> are in order of level.</summary>
        private static double AtDarkest(List<(float Level, FrameMoon Moon)> frames, float darkest, Func<FrameMoon, double> light)
        {
            List<double> held = [];
            foreach (var (level, moon) in frames)
            {
                if (level > darkest)
                {
                    break;
                }
                held.Add(light(moon));
            }
            held.Sort();
            return held[held.Count / 2];
        }

        /// <summary>
        /// What moonlight added to a night's sky in one air, read off its frames. For a frame it is the lowest tenth of what a
        /// nanolambert added on every frame lit at least half as much (<see cref="AlikeMoonlightShare"/>): cloud only adds light, so the lowest are the
        /// clear ones, and a passing bank does not raise them.
        /// </summary>
        private sealed class MoonResponse
        {
            private readonly double _atDarkest;
            private readonly double[] _over;
            private readonly double[] _perNl;

            private MoonResponse(double atDarkest, double[] over, double[] perNl)
            {
                _atDarkest = atDarkest;
                _over = over;
                _perNl = perNl;
            }

            /// <summary>Null where no frame of the night held more moonlight than its darkest.</summary>
            public static MoonResponse? Read(List<(float Level, FrameMoon Moon)> frames, float darkest, double atDarkest, Func<FrameMoon, double> light)
            {
                List<(double Over, double PerNl)> lit = [];
                foreach (var (level, moon) in frames)
                {
                    var over = light(moon) - atDarkest;
                    if (over > 0)
                    {
                        lit.Add((over, (level - darkest) / over));
                    }
                }
                if (lit.Count == 0)
                {
                    return null;
                }
                // The most lit first: the frames alike a frame are then the first so many, whose lowest tenth is kept for every count.
                lit.Sort(static (a, b) => b.Over.CompareTo(a.Over));
                var most = MostPerNl(darkest, atDarkest);
                var overs = new double[lit.Count];
                var lowest = new double[lit.Count];
                List<double> sorted = new(lit.Count);
                for (var i = 0; i < lit.Count; i++)
                {
                    var (over, perNl) = lit[i];
                    overs[i] = over;
                    var at = sorted.BinarySearch(perNl);
                    sorted.Insert(at < 0 ? ~at : at, perNl);
                    lowest[i] = Math.Clamp(sorted[sorted.Count / 10], 0, most);
                }
                return new MoonResponse(atDarkest, overs, lowest);
            }

            /// <summary>The counts <paramref name="light"/> added to the night's darkest sky, null where it is no more than that sky held.</summary>
            public double? AddedAt(double light)
            {
                var over = light - _atDarkest;
                if (!(over > 0))
                {
                    return null;
                }
                // How many frames held at least half as much more (they are in falling order).
                var bar = over * AlikeMoonlightShare;
                int lo = 0, hi = _over.Length;
                while (lo < hi)
                {
                    var mid = lo + (hi - lo) / 2;
                    if (_over[mid] >= bar)
                    {
                        lo = mid + 1;
                    }
                    else
                    {
                        hi = mid;
                    }
                }
                return lo > 0 ? _perNl[lo - 1] * over : null;
            }
        }
    }

    /// <summary>The fewest lit frames of a clear night that say what a nanolambert of moonlight adds to the rig's sky.</summary>
    private const int MinLitFramesPerResponse = 10;

    /// <summary>
    /// What a nanolambert of moonlight added to a clear night's sky, in counts, for the rig's reference
    /// (<see cref="LightGradeReference.MoonResponse"/>): the lowest tenth over the frames lit at least half as much as the most lit one, so
    /// the figure is the bright Moon's and not a crescent's noise. NaN with fewer than <see cref="MinLitFramesPerResponse"/> such frames, or none lit by
    /// <see cref="SameMoonlightNl"/> more than the darkest.
    /// </summary>
    private static float MoonResponseOf(List<(float Level, FrameMoon Moon)> frames, float darkest, double moonAtDarkest)
    {
        var most = 0.0;
        foreach (var (_, moon) in frames)
        {
            most = Math.Max(most, moon.Clean - moonAtDarkest);
        }
        var bar = Math.Max(SameMoonlightNl, most * AlikeMoonlightShare);
        List<double> perNl = [];
        foreach (var (level, moon) in frames)
        {
            var over = moon.Clean - moonAtDarkest;
            if (over >= bar)
            {
                perNl.Add((level - darkest) / over);
            }
        }
        if (perNl.Count < MinLitFramesPerResponse)
        {
            return float.NaN;
        }
        perNl.Sort();
        return (float)Math.Max(0, perNl[perNl.Count / 10]);
    }

    /// <summary>
    /// What a rig's clear nights on file say to one of its other nights: the night it is compared with, whether that one can say the run is
    /// clear (<see cref="Decides"/>), and what a nanolambert of moonlight adds to the rig's sky (NaN where no night on file says).
    /// </summary>
    /// <remarks>
    /// The newest night whose darkest frames held about this one's moonlight is asked; else the newest that knows what moonlight adds, so
    /// its sky can be carried to this night's Moon; else the newest. That last one can still find a run brighter than any Moon makes a
    /// sky, but it cannot call one clear, and a verdict it does not condemn says the night was judged alone.
    /// </remarks>
    private readonly record struct RigReferences(LightGradeReference? Night, bool Decides, float MoonResponse)
    {
        public static RigReferences For(ImmutableArray<LightGradeReference> references, in NightGroup group, double siteLatitude, double siteLongitude, double moonAtDarkest)
        {
            LightGradeReference? newest = null, alike = null, carried = null;
            Span<float> responses = stackalloc float[MaxReferenceNightsPerRig];
            var known = 0;
            foreach (var reference in references.IsDefault ? [] : references)
            {
                if (reference.Key with { ObjectKey = string.Empty } != group.Key || reference.Rig != group.Rig || reference.Night == group.Night
                    || !(reference.NightDarkestSky > 0f) || !SameSite(reference.SiteLatitude, siteLatitude) || !SameSite(reference.SiteLongitude, siteLongitude))
                {
                    continue;
                }
                newest = Newer(newest, reference);
                if (Math.Abs(MoonOf(reference) - moonAtDarkest) <= SameMoonlightNl)
                {
                    alike = Newer(alike, reference);
                }
                if (float.IsFinite(reference.MoonResponse))
                {
                    carried = Newer(carried, reference);
                    if (reference.MoonResponse > 0f && known < responses.Length)
                    {
                        responses[known++] = reference.MoonResponse;
                    }
                }
            }
            responses[..known].Sort();
            return new RigReferences(alike ?? carried ?? newest, alike is not null || carried is not null, known > 0 ? responses[known / 2] : float.NaN);
        }

        private static LightGradeReference Newer(LightGradeReference? kept, in LightGradeReference reference)
            => kept is { } other && other.Night >= reference.Night ? other : reference;
    }

    /// <summary>The moonlight a reference's sky held. A night written before 2026-12-22 does not say, and is read as moonless: that explains the most of a brighter night by the Moon.</summary>
    private static double MoonOf(in LightGradeReference reference) => float.IsFinite(reference.Moonlight) ? reference.Moonlight : 0;

    /// <summary>
    /// A sky of <paramref name="level"/> counts under <paramref name="moonlight"/> against a clear night of the rig: over that night's darkest, and over what
    /// that night makes expected at this much moonlight (NaN where this sky holds no more of it than the reference did, whose light is then
    /// taken out of the sky it is read against). One rule for a whole night and for each of its frames.
    /// </summary>
    private static (float NightSky, float OverMoonlight) Against(in LightGradeReference reference, float level, double moonlight)
    {
        var over = moonlight - MoonOf(reference);
        var darkest = (double)reference.NightDarkestSky;
        var expected = float.IsFinite(reference.MoonResponse)
            ? Math.Max(darkest * LeastSkyWithoutMoon, darkest + reference.MoonResponse * over)
            : darkest * (1 + Math.Max(0, over) / (Moonlight.DarkestSkyNl + MoonOf(reference)));
        return ((float)(level / Math.Min(darkest, expected)), over > 0 ? (float)(level / expected) : float.NaN);
    }
}
