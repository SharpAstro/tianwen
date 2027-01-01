using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using Microsoft.Extensions.Logging;
using TianWen.Lib.Imaging.Stacking;
using TianWen.Lib.Stat;

namespace TianWen.Lib.Imaging.Calibration;

/// <summary>A patch of one calibrated light that is darker than the sky round it, and than the darkest sky there is on the light.</summary>
/// <param name="X">Its middle on the sensor, photosites.</param>
/// <param name="Y">Its middle on the sensor, photosites.</param>
/// <param name="Across">Its longer side, photosites.</param>
/// <param name="Level">What its darkest photosites have left of the light that is there without it.</param>
/// <param name="OfTheSky">What they have of the darkest sky there is on the light.</param>
public readonly record struct DarkPatch(double X, double Y, double Across, double Level, double OfTheSky = 1.0);

/// <summary>The dark patches of one calibrated light.</summary>
/// <param name="Patches">Each of them.</param>
/// <param name="Small">What is dark in single quads only: the smallest droplets, and pieces of a larger one's rim where it is no patch any more.</param>
/// <param name="Sky">The light's middle level, in its own counts: a brighter sky hides more.</param>
public readonly record struct DarkPatches(ImmutableArray<DarkPatch> Patches, ImmutableArray<DarkPatch> Small, float Sky)
{
    /// <summary>A light that was not asked, or could not tell.</summary>
    public static DarkPatches None { get; } = new([], [], 0f);
}

/// <summary>A place of the sensor that something lay on for a part of the night, or all of it.</summary>
/// <param name="X">Its middle, photosites.</param>
/// <param name="Y">Its middle, photosites.</param>
/// <param name="Radius">How far about that it takes the sky's light, photosites.</param>
public readonly record struct SensorPlace(double X, double Y, double Radius)
{
    /// <summary>
    /// Whether the lights that show the sky it hides give every cell of a drizzle each colour there (<see cref="DrizzleCoverage.ReachesEveryCell"/>). Where they do not, a drizzle that leaves the place out has holes.
    /// </summary>
    public bool IsReachedByADrizzle { get; init; }

    /// <summary>
    /// Whether the sky that lies at the place on any of the lights, those that show nothing there too, is shown by many others with photosites that nothing lies on. Then a light on which nobody can tell whether the place still
    /// takes light has no data there either (<see cref="SensorDroplets.Without"/>).
    /// </summary>
    public bool IsGivenUpInDoubt { get; init; }

    /// <summary>
    /// Whether it takes half of the sky's light or more on one of the lights, as the ring of a droplet does. What its photosites say is then worth nothing, and the lights that show it have no data there whether another light
    /// shows that sky or not. Where none does a stack has a hole, and whoever shows the stack fills it from what lies round it (<see cref="Image.FillInteriorHolesInPlace"/>).
    /// </summary>
    public bool TakesMostOfTheLight { get; init; }

    internal double From(double x, double y) => Math.Sqrt(((x - X) * (x - X)) + ((y - Y) * (y - Y)));
}

/// <summary>
/// Droplets of dew on the sensor, found on the lights themselves (#2573): the photosites under one have no data in the lights that show it.
/// </summary>
/// <remarks>
/// <para><b>What one looks like.</b> A small lens: a black ring that takes nearly all of the sky's light, about a middle two and a half times as bright as the sky. The M42 of 2022-12-03 had thirty-seven, 6 to 26
/// photosites across. They stayed at their place on the sensor while the sky moved on under them by 41 photosites and then 34 more, shrank from the middle of the run on, and the last two of its 31 lights had none. The first
/// sixteen held them over the same sky, so no clip between the lights could tell, and the stack had seventeen black rings.</para>
/// <para><b>How one is told from the sky.</b> A dark cloud takes the light of what lies behind it. The glow of our own air is before it, so on two lights and more nothing in the sky has a third of the light's darkest sky,
/// and the ring of a droplet has a twentieth of it. A cloud goes with the sky, and is there for as long as the sky is. So what stays on the sensor while the sky moves is on the sensor; and so is what comes or goes while the
/// sky stands still, on lights whose sky is not so bright that it would hide a cloud. Nothing is, however dark, that the lights that look elsewhere show at its place on the sky too. What none of this holds for stays:
/// nobody can tell.</para>
/// <para><b>One other light is enough.</b> The sky there has the grain of one light. As long as two were asked for, thirteen of the thirty-seven stayed as black rings in the stack that is made of that night by
/// itself: of the seventeen lights it takes, one alone looks elsewhere (2027-01-01).</para>
/// <para><b>A hole is better than a black ring</b> (<see cref="SensorPlace.TakesMostOfTheLight"/>). Of a sky that a droplet hides nothing is to be seen, and its bright middle is light from elsewhere. One of that night lies on a
/// sky that the light that looks elsewhere has under the half of another droplet, and for another that light still has a tenth of a shadow that hardly shows on it. Until 2 January 2027 a place stayed as it was unless another
/// light showed all of its sky: the first was a black ring in the stack. Now the other half of the sky is there, and what no light shows is a hole, filled from what lies round it.</para>
/// <para><b>A pale shadow stays</b> where no other light shows its sky, for that can still be seen through it: a grain of dust in a run without a flat. Where the lights are also integrated in parts (the halves and sides of a
/// dataset's session, the panels of a mosaic), each part that holds it has to show that sky by itself. What counts is what most of them hide: a light outside that majority whose own sky under it nobody else reaches loses it all
/// the same.</para>
/// <para><b>What is done.</b> Each light is asked for itself, for a droplet fades: where the place is still darker than what lies round it, its photosites get no data (<see cref="Without"/>), before anything is demosaiced. The clean
/// lights keep theirs, so the sky under a droplet comes from them.</para>
/// <para><b>Where nobody can tell, the place goes too</b>, if many other lights show that sky (<see cref="SensorPlace.IsGivenUpInDoubt"/>). When the telescope had moved on, one droplet of that night lay before the brightest flank
/// of the nebula. Its ring still took 15 to 39 % of the light on seven lights there, and was brighter than the dark bay next to it, so it was not seen: in the stack stood a small star with a ring of coloured dots that is not in
/// the sky. A light that is asked in vain loses a few photosites that others have (2027-01-01).</para>
/// </remarks>
internal static class SensorDroplets
{
    // A light is read on quads of two by two photosites, each over its own colour's level, and each quad with the eight round it.
    private const int Quad = 2;

    // Under this part of what is there without it a patch is listed, or as many noises of such a mean under it as this; a light whose noise allows no such answer over this part of it is not asked at all.
    private const float Under = 0.88f, LeastUnder = 0.5f, Noises = 8f;

    // What is there without a patch: the darkest sky of the light (what this part of it lies under, once each quad is a mean over nine by nine or so), or where that is more what a tenth of its surroundings, of so many quads, lies under.
    internal const double DarkestPart = 0.01, DarkestTenth = 0.1;
    internal const int CalmReach = 3, Every = 3, RoundQuads = 32;
    private const float FromBlockToBlock = 0.5f;

    // How dark a patch is, its darkest quads say, so many of them: the ring of a small droplet is one quad wide, and lost in a mean of nine.
    private const int DarkestQuads = 4;
    // And those of some fifty lie by chance two of a quad's noises, three of a mean's each, under what they stand for.
    private const float DarkestQuadsUnder = 2f * 3f;

    // One dead photosite is nine such means. The largest droplet that was seen was 47 photosites across; and a light with so many patches has none, but something else.
    private const int LeastQuads = 12, MostQuadsAcross = 48, MostPatches = 1000;

    // The smallest are ten photosites across: a ring one quad wide about a middle of two quads or three, two and a half times as bright, and no mean of nine is dark there. Their quads are asked for themselves: under this part
    // of what is there without, or as many noises of a quad under it, so many of them that touch, no farther across than this. First at a patch's own limit: where a small one dries, paler quads lie between its dark ones, and the
    // smallest of that night was listed on one light of the four that show it while the lower limit stood alone (2027-01-02). Then at the lower one, for beside a steep slope of a nebula the paler quads run on into the slope.
    private const float UnderOfAQuad = 0.7f, LeastUnderOfAQuad = 0.3f;
    private const int LeastOfASmallOne = 6, MostAcrossASmallOne = 9;

    // The same place on the sensor, and on the sky, in photosites; the sky has moved, by at least so much and twice what the patch has.
    private const double SamePlace = 4.0, SkyMoved = 6.0;
    private const int LeastLights = 2, LeastWithout = 2;

    // As dark as this on one light at the least, where the sky moved and where it stood still. A light tells that something is gone if its sky would let half of it be seen.
    // The seeing makes a narrow cloud paler too, but not from this to one that is no longer listed.
    private const double DarkOnTheSensor = 0.8, DarkWhereItGoes = 0.6, HalfOfIt = 0.5;

    // What lets no more of the light through than this at its darkest hides the sky.
    private const double MostOfTheLight = 0.5;

    // And under this part of the darkest sky, on two lights, no cloud is, not even one before a nebula that fills the whole field.
    private const double UnderAnySky = 0.35;

    // So many photosites about the patch go with it. And a light still shows it where the darkest of its means lies more noises than this under what a tenth of its surroundings lie under; or, for a small one, whose ring is
    // lost in the means, where its darkest quads lie half as many of a quad's noises under that and what chance gives. A light that is taken for one by mistake loses a few photosites that others have. But of sixteen lights
    // that hold a rest of a tenth each, which can hardly be seen on one, a stack has a dot of eighteen noises.
    private const double Margin = 2.0, RoundIt = 10.0;
    private const float NoisesUnder = 5f, QuadNoisesUnder = 1.5f * 3f;

    // Nobody can tell where a place that lets this part of the light through would not be seen: round it the sky is too uneven, or too noisy. It is given up there if one in so many lights of each integration shows that sky with
    // photosites that nothing lies on, so that the stack has no more than twice its grain at the place.
    private const float ARest = 0.9f;
    private const int OneInSoMany = 4;

    // All places together take no more than this part of the sensor, or they are not dew.
    private const double MostOfTheSensor = 0.03;

    /// <summary>The dark patches of a calibrated light; none for a light of several planes, and where its noise lets nobody tell.</summary>
    public static DarkPatches PatchesOn(Image light)
    {
        var (columns, rows) = (light.Width / Quad, light.Height / Quad);
        if (light.ChannelCount != 1 || columns < 3 * MostQuadsAcross || rows < 3 * MostQuadsAcross)
        {
            return DarkPatches.None;
        }
        using var quads = ScratchMemory.Rent<float>(columns * rows);
        using var means = ScratchMemory.Rent<float>(columns * rows);
        var levels = LevelsOf(light);
        for (var row = 0; row < rows; row++)
        {
            QuadsOf(light, levels, row, quads.AsSpan().Slice(row * columns, columns));
        }
        MeansOf(quads.AsSpan(), means.AsSpan(), columns, rows);
        if (DarkestSky(quads.AsSpan(), columns, rows) is not (> 0f and var darkest))
        {
            return DarkPatches.None;
        }
        var noise = NoiseOf(means.AsSpan(), columns, rows, Every);
        var under = Math.Min(Under, 1f - (Noises * noise / darkest));
        if (under < LeastUnder)
        {
            return DarkPatches.None;
        }
        var round = DarkestRoundAbout(means.AsSpan(), columns, rows, noise);
        var patches = PatchesUnder(quads.AsSpan(), means.AsSpan(), columns, rows, under, LeastQuads, MostQuadsAcross, round, darkest, noise);
        var ofAQuad = 1f - (Noises * NoiseOf(quads.AsSpan(), columns, rows, Every) / darkest);
        var small = SmallOnes(Math.Min(Under, ofAQuad));
        if (ofAQuad > UnderOfAQuad)
        {
            // A piece of a small one is that one.
            var pale = small;
            small = [.. pale, .. SmallOnes(UnderOfAQuad).Where(its => !pale.Any(one => Math.Max(Math.Abs(one.X - its.X), Math.Abs(one.Y - its.Y)) <= 0.5 * one.Across))];
        }
        return new DarkPatches(patches, small, levels.Average());

        ImmutableArray<DarkPatch> SmallOnes(float underOfAQuad) => underOfAQuad < LeastUnderOfAQuad ? []
            : PatchesUnder(quads.AsSpan(), quads.AsSpan(), columns, rows, underOfAQuad, LeastOfASmallOne, MostAcrossASmallOne, round, darkest, noise);
    }

    /// <summary>The places of the sensor that something lay on, told by all lights of a run together.</summary>
    /// <param name="lights">The patches of each registered light (<see cref="PatchesOn"/>), and where it puts its photosites on the reference.</param>
    /// <param name="width">The sensor's width, photosites.</param>
    /// <param name="height">The sensor's height, photosites.</param>
    /// <param name="logger">Told what was found.</param>
    /// <param name="context">The run's name in that line.</param>
    /// <param name="drizzle">How the lights are drizzled, if they are; the defaults where nobody says.</param>
    /// <param name="integrations">The lights of each integration that is made of the run, by their index in <paramref name="lights"/>; one of all of them where nobody says. A pale shadow is taken out only where every
    /// one of these that holds it shows the sky under it, for a half without the one light that does would have a hole there.</param>
    public static ImmutableArray<SensorPlace> OnTheSensor(IReadOnlyList<(DarkPatches Dark, Matrix3x2 ToReference)> lights, int width, int height, ILogger? logger = null, string? context = null,
        DrizzleOptions? drizzle = null, IReadOnlyList<ImmutableArray<int>>? integrations = null)
    {
        var (run, places, alone, pale) = (new Run(lights, width, height), ImmutableArray.CreateBuilder<SensorPlace>(), 0, 0);
        var found = new List<(SensorPlace Place, HashSet<int> ShownBy)>();
        foreach (var track in run.Tracks())
        {
            if (run.IsOnTheSky(track) || (track.Count(static t => t.Patch.OfTheSky <= UnderAnySky) < LeastLights && !run.StaysWhileTheSkyMoves(track) && !run.ComesOrGoes(track)))
            {
                continue;
            }
            var place = new SensorPlace(Middle(track.Select(static t => t.Patch.X)), Middle(track.Select(static t => t.Patch.Y)), (0.5 * track.Max(static t => t.Patch.Across)) + Margin)
            {
                TakesMostOfTheLight = track.Min(static t => t.Patch.Level) <= MostOfTheLight,
            };
            found.Add((place, [.. track.Select(static t => t.Light)]));
        }
        IReadOnlyList<ImmutableArray<int>> parts = integrations ?? [[.. Enumerable.Range(0, lights.Count)]];
        var pixfrac = (drizzle ?? new DrizzleOptions()).Pixfrac;
        foreach (var (place, shownBy) in found)
        {
            if (run.EveryPartShowsTheSkyUnder(place, shownBy, found, parts, pixfrac) is { } isReached)
            {
                places.Add(place with { IsReachedByADrizzle = isReached, IsGivenUpInDoubt = isReached && run.ManyOthersShowTheSkyUnder(place, found, parts, pixfrac) });
            }
            else if (place.TakesMostOfTheLight)
            {
                places.Add(place);
                alone++;
            }
            else
            {
                pale++;
            }
        }
        if (places.Count + pale == 0)
        {
            return [];
        }
        var name = context is null ? "" : $"[{context}] ";
        if (places.Sum(static p => Math.PI * p.Radius * p.Radius) > MostOfTheSensor * width * height)
        {
            logger?.LogWarning("  {Context}{Count} places seem to have something on the sensor, more than dew would take: the lights keep them", name, places.Count);
            return [];
        }
        logger?.LogInformation("  {Context}something lay on the sensor at {Count} places (dew): the lights that show it have no data there. No other light shows all of the sky under {Alone} of them, nor under {Pale} more that are pale and stay",
            name, places.Count, alone, pale);
        return places.ToImmutable();
    }

    /// <summary>
    /// Those of <paramref name="places"/> that a drizzle leaves out: every droplet, for single cells without a colour are filled from the others, and a paler shadow where no cell is without one
    /// (<see cref="SensorPlace.IsReachedByADrizzle"/>). At the others its lights keep their shadow.
    /// </summary>
    public static ImmutableArray<SensorPlace> ForADrizzle(ImmutableArray<SensorPlace> places, ILogger? logger = null, string? context = null)
    {
        ImmutableArray<SensorPlace> reached = [.. places.Where(static place => place.IsReachedByADrizzle || place.TakesMostOfTheLight)];
        if (reached.Length < places.Length)
        {
            logger?.LogInformation("  {Context}{Count} of those places keep their shadow in a drizzle: the lights that show the sky there do not give every pixel each colour",
                context is null ? "" : $"[{context}] ", places.Length - reached.Length);
        }
        return reached;
    }

    /// <summary>
    /// <paramref name="light"/> without data at those of <paramref name="places"/> that still show something, or might (<see cref="SensorPlace.IsGivenUpInDoubt"/>), in a new plane; the same instance where none does. The caller keeps
    /// <paramref name="light"/>.
    /// </summary>
    /// <param name="light">The light.</param>
    /// <param name="places">What lay on the sensor.</param>
    /// <param name="inPlace">Whether the light's plane loses the data itself, for one that nobody else reads: then the same instance either way.</param>
    public static Image Without(Image light, ImmutableArray<SensorPlace> places, bool inPlace = false)
    {
        if (light.ChannelCount != 1 || places.IsDefaultOrEmpty)
        {
            return light;
        }
        var levels = LevelsOf(light);
        SensorPlace[] shown = [.. places.Where(p => IsShown(light, levels, p, places) ?? p.IsGivenUpInDoubt)];
        if (shown.Length == 0)
        {
            return light;
        }
        var plane = inPlace ? light.GetChannelArray(0) : light.GetChannelArray(0).Copy();
        foreach (var place in shown)
        {
            for (var y = Math.Max(0, (int)Math.Ceiling(place.Y - place.Radius)); y <= Math.Min(light.Height - 1, (int)Math.Floor(place.Y + place.Radius)); y++)
            {
                for (var x = Math.Max(0, (int)Math.Ceiling(place.X - place.Radius)); x <= Math.Min(light.Width - 1, (int)Math.Floor(place.X + place.Radius)); x++)
                {
                    if (place.From(x, y) <= place.Radius)
                    {
                        plane[y, x] = float.NaN;
                    }
                }
            }
        }
        return inPlace ? light : new Image([plane], light.BitDepth, light.MaxValue, light.MinValue, light.Pedestal, light.ImageMeta);
    }

    /// <summary>The registered lights of a run and what each has that is dark.</summary>
    private sealed class Run(IReadOnlyList<(DarkPatches Dark, Matrix3x2 ToReference)> lights, int width, int height)
    {
        private readonly ImmutableArray<DarkPatch>[] _patches = WithTheSmall([.. lights.Select(static l => l.Dark)]);

        // The patches of each light, and its small ones: one that lies within a patch of any light is a piece of that one's rim, or what is left of it, and is taken for it.
        private static ImmutableArray<DarkPatch>[] WithTheSmall(DarkPatches[] lights)
        {
            const double cell = Quad * MostQuadsAcross;
            var large = lights.SelectMany(static l => Those(l.Patches)).ToLookup(static p => ((int)(p.X / cell), (int)(p.Y / cell)));
            return [.. lights.Select(light =>
            {
                var patches = ImmutableArray.CreateBuilder<DarkPatch>();
                patches.AddRange(Those(light.Patches));
                foreach (var small in Those(light.Small))
                {
                    var (column, row) = ((int)(small.X / cell), (int)(small.Y / cell));
                    var (nearest, far) = (small, double.PositiveInfinity);
                    for (var k = 0; k < 9; k++)
                    {
                        foreach (var patch in large[(column + (k % 3) - 1, row + (k / 3) - 1)])
                        {
                            if (Far(patch, small.X, small.Y) is var its && its < far && its <= (0.5 * patch.Across) + SamePlace)
                            {
                                (nearest, far) = (small with { X = patch.X, Y = patch.Y }, its);
                            }
                        }
                    }
                    var same = 0;
                    while (same < patches.Count && Far(patches[same], nearest.X, nearest.Y) > SamePlace)
                    {
                        same++;
                    }
                    if (same == patches.Count)
                    {
                        patches.Add(nearest);
                    }
                    else
                    {
                        // How dark a narrow ring is its own quads say, not those that its means are darkest at.
                        patches[same] = patches[same] with { Level = Math.Min(patches[same].Level, nearest.Level), OfTheSky = Math.Min(patches[same].OfTheSky, nearest.OfTheSky) };
                    }
                }
                return patches.ToImmutable();
            })];

            static ImmutableArray<DarkPatch> Those(ImmutableArray<DarkPatch> of) => of.IsDefault ? [] : of;
        }

        /// <summary>What lies at one place of the sensor, on at least two lights.</summary>
        public IEnumerable<List<(int Light, DarkPatch Patch)>> Tracks()
        {
            var tracks = new List<List<(int Light, DarkPatch Patch)>>();
            for (var i = 0; i < lights.Count; i++)
            {
                foreach (var patch in PatchesOf(i))
                {
                    var nearest = tracks.Where(t => t[^1].Light != i && Far(t[^1].Patch, patch.X, patch.Y) <= SamePlace).MinBy(t => Far(t[^1].Patch, patch.X, patch.Y));
                    if (nearest is null)
                    {
                        tracks.Add([(i, patch)]);
                    }
                    else
                    {
                        nearest.Add((i, patch));
                    }
                }
            }
            return tracks.Where(static t => t.Count >= LeastLights);
        }

        /// <summary>The lights that look elsewhere have it at its place on the sky.</summary>
        public bool IsOnTheSky(List<(int Light, DarkPatch Patch)> track)
        {
            var darkest = track.MinBy(static t => t.Patch.Level);
            var (elsewhere, thereToo, at) = (0, 0, OnTheSky(darkest.Light, darkest.Patch.X, darkest.Patch.Y));
            for (var i = 0; i < lights.Count; i++)
            {
                if (OnTheSensorOf(i, at) is { } here && Far(darkest.Patch, here.X, here.Y) >= SkyMoved)
                {
                    elsewhere++;
                    thereToo += PatchesOf(i).Any(p => Far(p, here.X, here.Y) <= SamePlace) ? 1 : 0;
                }
            }
            return elsewhere > 0 && 2 * thereToo >= elsewhere;
        }

        /// <summary>The sky went on and it did not.</summary>
        public bool StaysWhileTheSkyMoves(List<(int Light, DarkPatch Patch)> track)
        {
            Vector2[] sky = [.. track.Select(t => OnTheSky(t.Light, t.Patch.X, t.Patch.Y))];
            var (moved, skyMoved) = (0.0, 0.0);
            for (var i = 1; i < track.Count; i++)
            {
                for (var k = 0; k < i; k++)
                {
                    (moved, skyMoved) = (Math.Max(moved, Far(track[i].Patch, track[k].Patch.X, track[k].Patch.Y)), Math.Max(skyMoved, Vector2.Distance(sky[i], sky[k])));
                }
            }
            return skyMoved >= SkyMoved && moved <= 0.5 * skyMoved && track.Min(static t => t.Patch.Level) <= DarkOnTheSensor;
        }

        /// <summary>It is missing on lights that look at the same sky with the same photosites, and whose sky would let it be seen.</summary>
        public bool ComesOrGoes(List<(int Light, DarkPatch Patch)> track)
        {
            var darkest = track.MinBy(static t => t.Patch.Level);
            if (darkest.Patch.Level > DarkWhereItGoes)
            {
                return false;
            }
            var (with, without, at) = (track.Select(static t => t.Light).ToHashSet(), 0, OnTheSky(darkest.Light, darkest.Patch.X, darkest.Patch.Y));
            // A cloud takes the same light from a bright sky as from a dark one, and is then a smaller part of it.
            var brightest = HalfOfIt * (1.0 - darkest.Patch.Level) / (1.0 - Under) * lights[darkest.Light].Dark.Sky;
            for (var i = 0; i < lights.Count; i++)
            {
                without += !with.Contains(i) && lights[i].Dark.Sky is > 0f and var its && its <= brightest && OnTheSensorOf(i, at) is { } here && Far(darkest.Patch, here.X, here.Y) <= SamePlace ? 1 : 0;
            }
            return without >= LeastWithout;
        }

        /// <summary><see cref="OthersShowTheSkyUnder"/> for each of <paramref name="parts"/> that holds the place: null if one of them does not show the sky, else whether all of them reach every cell.</summary>
        public bool? EveryPartShowsTheSkyUnder(SensorPlace place, HashSet<int> shownBy, List<(SensorPlace Place, HashSet<int> ShownBy)> all, IReadOnlyList<ImmutableArray<int>> parts, float pixfrac)
        {
            var isReached = true;
            foreach (var part in parts)
            {
                int[] theirs = [.. part.Where(shownBy.Contains)];
                if (theirs.Length == 0)
                {
                    continue;
                }
                if (OthersShowTheSkyUnder(place, theirs, part, all, pixfrac) is not { } its)
                {
                    return null;
                }
                isReached &= its;
            }
            return isReached;
        }

        /// <summary>
        /// Whether other lights show the sky that <paramref name="place"/> hides, and if so whether they reach every cell of a drizzle there; null if not. That of most lights that show the place counts: near an edge of the
        /// sensor the last light to look elsewhere hides a sky that only it reaches, and shows what all the others hide.
        /// </summary>
        /// <param name="place">The place.</param>
        /// <param name="shownBy">The lights that it shows on.</param>
        /// <param name="among">The lights that may show that sky: those of one integration.</param>
        /// <param name="all">Every such place: the sky under one may lie under another on the light that looks elsewhere.</param>
        /// <param name="pixfrac">How wide a drop of a drizzle is, in photosites.</param>
        private bool? OthersShowTheSkyUnder(SensorPlace place, int[] shownBy, ImmutableArray<int> among, List<(SensorPlace Place, HashSet<int> ShownBy)> all, float pixfrac)
        {
            var (shown, hidden, isReached) = (0, 0, true);
            foreach (var alike in SkiesUnder(place, shownBy))
            {
                var sky = alike.First();
                Matrix3x2[] others = [.. among.Where(i => Shows(i, sky, place.Radius, all)).Select(i => lights[i].ToReference)];
                if (others.Length == 0)
                {
                    hidden += alike.Count();
                    continue;
                }
                shown += alike.Count();
                isReached = isReached && Array.TrueForAll(sky, at => DrizzleCoverage.ReachesEveryCell(at, others, pixfrac));
            }
            return shown > hidden ? isReached : null;
        }

        /// <summary>
        /// Whether on every light of each of <paramref name="parts"/>, whatever it shows at <paramref name="place"/>, the sky there is also shown by one in <see cref="OneInSoMany"/> of that part's lights, and every cell of a drizzle
        /// reached by those. None of <paramref name="all"/> may lie there on one of them, seen on that light or not: it may turn out that nobody can tell.
        /// </summary>
        public bool ManyOthersShowTheSkyUnder(SensorPlace place, List<(SensorPlace Place, HashSet<int> ShownBy)> all, IReadOnlyList<ImmutableArray<int>> parts, float pixfrac)
            => parts.All(part => SkiesUnder(place, part).All(alike =>
            {
                var sky = alike.First();
                Matrix3x2[] others = [.. part.Where(i => Shows(i, sky, place.Radius, all, seenOrNot: true)).Select(i => lights[i].ToReference)];
                return OneInSoMany * others.Length >= part.Length && Array.TrueForAll(sky, at => DrizzleCoverage.ReachesEveryCell(at, others, pixfrac));
            }));

        // Lights that look at one sky, to a pixel, have the same under a place, and are asked about once.
        private IEnumerable<IGrouping<(float X, float Y), Vector2[]>> SkiesUnder(SensorPlace place, IEnumerable<int> of)
            => of.Select(light => SkyUnder(place, light)).GroupBy(static sky => (MathF.Round(sky[0].X), MathF.Round(sky[0].Y)));

        // The sky under a place on a light: its middle, and four points about it. Beyond the edge of the sensor it hides none, and its own margin is no shadow.
        private Vector2[] SkyUnder(SensorPlace place, int light)
        {
            var reach = place.Radius - Margin;
            return [At(0.0, 0.0), At(-reach, 0.0), At(reach, 0.0), At(0.0, -reach), At(0.0, reach)];

            Vector2 At(double x, double y) => OnTheSky(light, Math.Clamp(place.X + x, Margin, width - 1 - Margin), Math.Clamp(place.Y + y, Margin, height - 1 - Margin));
        }

        // All of that sky lies on the sensor of the light, and nothing on it there that was seen on this light, or on any.
        private bool Shows(int light, Vector2[] sky, double radius, List<(SensorPlace Place, HashSet<int> ShownBy)> all, bool seenOrNot = false)
            => Array.TrueForAll(sky, at => OnTheSensorOf(light, at) is not null) && OnTheSensorOf(light, sky[0]) is { } here
                && !all.Exists(other => other.Place.From(here.X, here.Y) <= other.Place.Radius + radius && (seenOrNot || other.ShownBy.Contains(light)));

        private ImmutableArray<DarkPatch> PatchesOf(int light) => _patches[light];

        private Vector2 OnTheSky(int light, double x, double y) => Vector2.Transform(new Vector2((float)x, (float)y), lights[light].ToReference);

        private Vector2? OnTheSensorOf(int light, Vector2 sky)
            => Matrix3x2.Invert(lights[light].ToReference, out var toSensor) && Vector2.Transform(sky, toSensor) is { X: >= 0f, Y: >= 0f } here && here.X <= width - 1 && here.Y <= height - 1 ? here : null;

        private static double Far(in DarkPatch patch, double x, double y) => Math.Sqrt(((patch.X - x) * (patch.X - x)) + ((patch.Y - y) * (patch.Y - y)));
    }

    // Whether a place is darker on a light than what lies round it, or null where nobody can tell. A slope of the sky has as dark a place beside it, and as bright a one on the other side.
    private static bool? IsShown(Image light, ReadOnlySpan<float> levels, SensorPlace place, ImmutableArray<SensorPlace> all)
    {
        var reach = place.Radius + Margin + RoundIt;
        var (left, top) = (Math.Max(0, (int)((place.X - reach) / Quad)), Math.Max(0, (int)((place.Y - reach) / Quad)));
        var (right, bottom) = (Math.Min((light.Width / Quad) - 1, (int)((place.X + reach) / Quad)), Math.Min((light.Height / Quad) - 1, (int)((place.Y + reach) / Quad)));
        var (columns, rows) = (right - left + 1, bottom - top + 1);
        if (columns < 3 || rows < 3)
        {
            return null;
        }
        var quads = new float[columns * rows];
        for (var i = 0; i < quads.Length; i++)
        {
            quads[i] = QuadAt(light, levels, left + (i % columns), top + (i / columns));
        }
        var means = new float[quads.Length];
        MeansOf(quads, means, columns, rows);
        var (round, darkest, inside) = (new List<float>(), float.PositiveInfinity, new List<float>());
        // Each quad together with the one across the place: a slope's dark side and its bright one.
        var (pairs, darkestPair) = (new List<float>(), float.PositiveInfinity);
        var (acrossX, acrossY) = (Across(place.X) - (2 * left), Across(place.Y) - (2 * top));
        for (var i = 0; i < quads.Length; i++)
        {
            var (x, y) = (MiddleOfQuad(left + (i % columns)), MiddleOfQuad(top + (i / columns)));
            var (column, row) = (acrossX - (i % columns), acrossY - (i / columns));
            var pair = column >= 0 && column < columns && row >= 0 && row < rows ? 0.5f * (means[i] + means[(row * columns) + column]) : float.NaN;
            if (place.From(x, y) <= place.Radius)
            {
                darkest = Math.Min(darkest, means[i]);
                darkestPair = float.MinNumber(darkestPair, pair);
                inside.Add(quads[i]);
            }
            else if (all.All(p => p.From(x, y) >= p.Radius + Margin))
            {
                round.Add(means[i]);
                if (float.IsFinite(pair))
                {
                    pairs.Add(pair);
                }
            }
        }
        if (round.Count < 2 * LeastQuads || inside.Count < LeastQuads)
        {
            return null;
        }
        var usual = StatisticsHelper.PercentileFast(round.ToArray(), DarkestTenth);
        var noise = NoiseOf(means, columns, rows, 1);
        inside.Sort();
        if (darkest < usual - (NoisesUnder * noise) || inside.Take(DarkestQuads).Average() + ((DarkestQuadsUnder + QuadNoisesUnder) * noise) < usual)
        {
            return true;
        }
        if (pairs.Count < LeastQuads)
        {
            return null;
        }
        var its = pairs.ToArray();
        var least = StatisticsHelper.PercentileFast(its, DarkestTenth) - (NoisesUnder * noise);
        return darkestPair >= least && ARest * StatisticsHelper.MedianFast(its) < least ? false : null;
    }

    // The level of each of the four photosites of a quad, over the whole light. A photo of one colour has four alike.
    private static float[] LevelsOf(Image light)
    {
        const int every = 8;
        var plane = light.GetChannelArray(0);
        using var scratch = ScratchMemory.Rent<float>(((light.Width / every) + 1) * ((light.Height / every) + 1));
        var some = scratch.AsSpan();
        var levels = new float[Quad * Quad];
        for (var k = 0; k < levels.Length; k++)
        {
            var count = 0;
            for (var y = k / Quad; y < light.Height; y += every)
            {
                for (var x = k % Quad; x < light.Width; x += every)
                {
                    if (float.IsFinite(plane[y, x]))
                    {
                        some[count++] = plane[y, x];
                    }
                }
            }
            levels[k] = count > 0 ? StatisticsHelper.MedianFast(some[..count]) : 0f;
        }
        return levels;
    }

    // The mean of a quad's photosites, each over its level; the level itself where none has data.
    internal static float QuadAt(Image light, ReadOnlySpan<float> levels, int column, int row)
    {
        var plane = light.GetChannelArray(0);
        var (sum, n) = (0f, 0);
        for (var k = 0; k < Quad * Quad; k++)
        {
            var value = plane[(Quad * row) + (k / Quad), (Quad * column) + (k % Quad)];
            if (float.IsFinite(value) && levels[k] > 0f)
            {
                (sum, n) = (sum + (value / levels[k]), n + 1);
            }
        }
        return n > 0 ? sum / n : 1f;
    }

    /// <summary>A row of quads, <see cref="QuadAt"/>'s to the bit: four of them side by side wherever all of their photosites have a value.</summary>
    internal static void QuadsOf(Image light, ReadOnlySpan<float> levels, int row, Span<float> quads)
    {
        var column = 0;
        if (Vector128.IsHardwareAccelerated && levels[0] > 0f && levels[1] > 0f && levels[2] > 0f && levels[3] > 0f)
        {
            var plane = light.GetChannelArray(0);
            var upper = MemoryMarshal.CreateReadOnlySpan(ref plane[Quad * row, 0], light.Width);
            var lower = MemoryMarshal.CreateReadOnlySpan(ref plane[(Quad * row) + 1, 0], light.Width);
            for (; column + Vector128<float>.Count <= quads.Length; column += Vector128<float>.Count)
            {
                var (first, second) = Apart(upper[(Quad * column)..]);
                var (third, fourth) = Apart(lower[(Quad * column)..]);
                var sum = (first / levels[0]) + (second / levels[1]) + (third / levels[2]) + (fourth / levels[3]);
                if (Vector128.EqualsAll(sum - sum, Vector128<float>.Zero))
                {
                    (sum / 4f).CopyTo(quads[column..]);
                    continue;
                }
                for (var i = column; i < column + Vector128<float>.Count; i++)
                {
                    quads[i] = QuadAt(light, levels, i, row);
                }
            }
        }
        for (; column < quads.Length; column++)
        {
            quads[column] = QuadAt(light, levels, column, row);
        }

        // Of eight photosites in a row, those in even columns and those in odd ones.
        static (Vector128<float> Even, Vector128<float> Odd) Apart(ReadOnlySpan<float> eight)
        {
            var (some, others) = (Vector128.Create(eight), Vector128.Create(eight[Vector128<float>.Count..]));
            return (EverySecond.Even(some, others), EverySecond.Odd(some, others));
        }
    }

    private static double MiddleOfQuad(double at) => (Quad * at) + (0.5 * (Quad - 1));

    // The quad as far beyond a place's middle as quad n lies before it is this less n.
    private static int Across(double middle) => (int)Math.Round(((2 * middle) - (Quad - 1)) / Quad);

    // Each quad and the eight round it.
    internal static void MeansOf(ReadOnlySpan<float> quads, Span<float> means, int columns, int rows)
    {
        for (var y = 0; y < rows; y++)
        {
            for (var x = 0; x < columns; x++)
            {
                if (Vector.IsHardwareAccelerated && y > 0 && y < rows - 1 && x > 0)
                {
                    // Away from the edges all nine are there, and are added in the same order.
                    for (var at = (y * columns) + x; x + Vector<float>.Count < columns; x += Vector<float>.Count, at += Vector<float>.Count)
                    {
                        var nine = Three(quads[(at - columns - 1)..]);
                        nine = nine + new Vector<float>(quads[(at - 1)..]) + new Vector<float>(quads[at..]) + new Vector<float>(quads[(at + 1)..]);
                        nine = nine + new Vector<float>(quads[(at + columns - 1)..]) + new Vector<float>(quads[(at + columns)..]) + new Vector<float>(quads[(at + columns + 1)..]);
                        (nine / 9f).CopyTo(means[at..]);
                    }
                }
                var (sum, n) = (0f, 0);
                for (var row = Math.Max(0, y - 1); row <= Math.Min(rows - 1, y + 1); row++)
                {
                    for (var column = Math.Max(0, x - 1); column <= Math.Min(columns - 1, x + 1); column++)
                    {
                        (sum, n) = (sum + quads[(row * columns) + column], n + 1);
                    }
                }
                means[(y * columns) + x] = sum / n;
            }
        }

        static Vector<float> Three(ReadOnlySpan<float> from) => new Vector<float>(from) + new Vector<float>(from[1..]) + new Vector<float>(from[2..]);
    }

    // What a hundredth of the light lies under, once it is calm: a droplet is far too small to be that, and a single dark photosite far too narrow.
    internal static float DarkestSky(ReadOnlySpan<float> quads, int columns, int rows)
    {
        using var some = ScratchMemory.Rent<float>(((columns / Every) + 1) * ((rows / Every) + 1));
        var count = 0;
        BoxBlur.Thrice(quads, columns, rows, CalmReach, (y, calm) =>
        {
            if (y < Every || y >= rows - Every || y % Every != 0)
            {
                return;
            }
            var values = some.AsSpan();
            for (var x = Every; x < columns - Every; x += Every)
            {
                values[count++] = calm[x];
            }
        });
        return count > 0 ? StatisticsHelper.PercentileFast(some.AsSpan()[..count], DarkestPart) : 0f;
    }

    // What a tenth of each block of the light lies under. A star's light is over it, and what is narrower than a third of a block leaves it as it is.
    internal static BlockSurface DarkestRoundAbout(ReadOnlySpan<float> means, int columns, int rows, float noise)
    {
        const int step = 2;
        var grid = BlockGrid.For(columns, rows, RoundQuads);
        int[] columnOf = [.. Enumerable.Range(0, columns).Select(x => grid.BlockOf(x, 0))];
        int[] rowOf = [.. Enumerable.Range(0, rows).Select(y => grid.BlockOf(0, y))];
        // As many as any block has, one block after the other.
        var most = MostOf(columnOf) * MostOf(rowOf);
        using var some = ScratchMemory.Rent<float>(grid.Blocks * most);
        var values = some.AsSpan();
        var counts = new int[grid.Blocks];
        // A row's go to its blocks one stretch after the other, for a block's columns lie side by side.
        (int From, int To)[] stretches = [.. Enumerable.Range(0, grid.Columns).Select(block => (Array.IndexOf(columnOf, block), Array.LastIndexOf(columnOf, block) + 1)).Select(static its => ((its.Item1 + step - 1) / step * step, its.Item2))];
        for (var y = 0; y < rows; y += step)
        {
            var row = means.Slice(y * columns, columns);
            for (var column = 0; column < stretches.Length; column++)
            {
                var (x, to) = stretches[column];
                var block = rowOf[y] + column;
                var at = (block * most) + counts[block];
                counts[block] += Math.Max(0, (to - x + step - 1) / step);
                for (; Vector128.IsHardwareAccelerated && x + (step * Vector256<float>.Count) - 1 <= to; x += step * Vector256<float>.Count, at += Vector256<float>.Count)
                {
                    EverySecond.Eight(ref MemoryMarshal.GetReference(row[x..])).CopyTo(values[at..]);
                }
                for (; x < to; x += step)
                {
                    values[at++] = row[x];
                }
            }
        }
        var darkest = new float[grid.Blocks];
        var last = float.NaN;
        Span<float> scratch = new float[most];
        for (var i = 0; i < darkest.Length; i++)
        {
            // Looked for where the block before it has its own, for the sky changes little from one to the next.
            last = StatisticsHelper.NthNear(values.Slice(i * most, counts[i]), (int)Math.Clamp(DarkestTenth * (counts[i] - 1), 0, counts[i] - 1), last, FromBlockToBlock * noise, scratch);
            darkest[i] = last;
        }
        return new BlockSurface([darkest], grid);

        static int MostOf(int[] blocks) => blocks.Where(static (_, at) => at % step == 0).CountBy(static block => block).Max(static each => each.Value);
    }

    // The noise of the means, by how far one lies from the middle of two others that share no quad with it: a slope of the sky is none.
    private static float NoiseOf(ReadOnlySpan<float> means, int columns, int rows, int every)
    {
        const int apart = 3;
        using var scratch = ScratchMemory.Rent<float>(((columns / every) + 1) * ((rows / every) + 1));
        var steps = scratch.AsSpan();
        var count = 0;
        for (var y = 1; y < rows - 1; y += every)
        {
            for (var x = apart + 1; x + apart < columns - 1; x += every)
            {
                var at = (y * columns) + x;
                steps[count++] = MathF.Abs(means[at + apart] - (2f * means[at]) + means[at - apart]);
            }
        }
        return count > 0 ? 1.4826f * StatisticsHelper.MedianFast(steps[..count]) / MathF.Sqrt(6f) : float.PositiveInfinity;
    }

    // What hangs together under a level, in the means or in the quads themselves. What reaches the light's edge is a strip that saw no sky or a shadow of the optics, and what is very wide is no droplet.
    private static ImmutableArray<DarkPatch> PatchesUnder(
        ReadOnlySpan<float> quads, ReadOnlySpan<float> asked, int columns, int rows, float under, int least, int mostAcross, BlockSurface round, float darkest, float noise)
    {
        Span<(float Part, float OfTheSky)> dark = stackalloc (float Part, float OfTheSky)[DarkestQuads];
        var (seen, open, found) = (new BitMatrix(rows, columns), new Stack<int>(), ImmutableArray.CreateBuilder<DarkPatch>());
        using var levels = ArrayPoolHelper.Rent<float>(columns);
        for (var (next, start) = (0, 0); (start = NextUnder(asked, next)) >= 0; next = start + 1)
        {
            if (seen[start / columns, start % columns])
            {
                continue;
            }
            var (count, sumX, sumY) = (0, 0.0, 0.0);
            dark.Fill((1f, 1f));
            var (left, right, top, bottom) = (columns, -1, rows, -1);
            seen[start / columns, start % columns] = true;
            open.Push(start);
            while (open.TryPop(out var at))
            {
                var (x, y) = (at % columns, at / columns);
                (count, sumX, sumY) = (count + 1, sumX + x, sumY + y);
                // The least of them in order, the greatest first.
                if ((quads[at] + (DarkestQuadsUnder * noise)) is var light && light / LevelAt(x, y) is var part && part < dark[0].Part)
                {
                    dark[0] = (part, light / darkest);
                    dark.Sort(static (one, other) => other.Part.CompareTo(one.Part));
                }
                (left, right, top, bottom) = (Math.Min(left, x), Math.Max(right, x), Math.Min(top, y), Math.Max(bottom, y));
                // A ring one quad wide touches at its corners.
                for (var k = 0; k < 9; k++)
                {
                    var (nextX, nextY) = (x + (k % 3) - 1, y + (k / 3) - 1);
                    if (nextX >= 0 && nextY >= 0 && nextX < columns && nextY < rows && !seen[nextY, nextX] && asked[(nextY * columns) + nextX] < under * LevelAt(nextX, nextY))
                    {
                        seen[nextY, nextX] = true;
                        open.Push((nextY * columns) + nextX);
                    }
                }
            }
            var across = Math.Max(right - left, bottom - top) + 1;
            if (count >= least && across <= mostAcross && left > 0 && top > 0 && right < columns - 1 && bottom < rows - 1)
            {
                var (level, ofTheSky) = (0f, 0f);
                foreach (var (part, its) in dark)
                {
                    (level, ofTheSky) = (level + (part / DarkestQuads), ofTheSky + (its / DarkestQuads));
                }
                found.Add(new DarkPatch(MiddleOfQuad(sumX / count), MiddleOfQuad(sumY / count), Quad * across, Math.Max(0f, level), Math.Max(0f, ofTheSky)));
                if (found.Count > MostPatches)
                {
                    return [];
                }
            }
        }
        return found.ToImmutable();

        // The level that is there without a patch.
        float LevelAt(int x, int y) => Math.Max(darkest, round.At(0, x, y));

        // The first place from this one on that lies under it; -1 where none does. A row's levels are worked out as the search comes to it, for hardly any place does.
        int NextUnder(ReadOnlySpan<float> asked, int from)
        {
            for (var at = from; at < asked.Length;)
            {
                var (x, y) = (at % columns, at / columns);
                if (x == 0)
                {
                    round.FillRow(0, y, levels.AsSpan());
                }
                var row = asked.Slice(y * columns, columns);
                for (; Vector.IsHardwareAccelerated && x + Vector<float>.Count <= columns; x += Vector<float>.Count)
                {
                    if (Vector.LessThanAny(new Vector<float>(row[x..]), under * Vector.Max(new Vector<float>(darkest), new Vector<float>(levels.AsSpan(x)))))
                    {
                        break;
                    }
                }
                for (; x < columns; x++)
                {
                    if (row[x] < under * LevelAt(x, y))
                    {
                        return (y * columns) + x;
                    }
                }
                at = (y + 1) * columns;
            }
            return -1;
        }
    }

    private static double Middle(IEnumerable<double> of) => StatisticsHelper.MedianFast([.. of.Select(static v => (float)v)]);
}
