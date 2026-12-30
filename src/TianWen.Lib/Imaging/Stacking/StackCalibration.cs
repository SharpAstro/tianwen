using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using TianWen.Lib.Imaging.Calibration;
using TianWen.Lib.Imaging.Dataset;
using TianWen.Lib.Imaging.Grading;

namespace TianWen.Lib.Imaging.Stacking;

/// <summary>
/// One calibration set the stack builds a master of (<see cref="StackCalibration.PlanMasters"/>): the frames of one
/// epoch and temperature run, the key the master is filed and matched under, and the file it is cached in.
/// </summary>
/// <param name="Key">The key the master is matched under.</param>
/// <param name="Set">The set's frames, in the order the master is built from them.</param>
/// <param name="FileName">The master's file in the masters folder: <c>master_&lt;slug&gt;&lt;suffix&gt;&lt;epoch&gt;.fits</c>.</param>
internal sealed record MasterSet(MasterGroupKey Key, CalibrationEpochs.CalibrationSet Set, string FileName)
{
    /// <summary>The set's frames.</summary>
    public List<FrameInfo> Frames => Set.Frames;

    /// <summary>For a flat: the set whose master is taken out of each flat before it is normalised (<see cref="StackCalibration.PlanFlats"/>);
    /// null for another kind, for a flat no bias or dark flat fits, and for a finished one (<see cref="IsFinished"/>), whose program took it out.</summary>
    public MasterSet? Pedestal { get; init; }

    /// <summary>The set is one finished master of another program (<see cref="StackCalibration.PlanFinished"/>, #682): its one frame IS the
    /// master, brought to the raw frames' scale (<see cref="FinishedMaster"/>) and never combined with another.</summary>
    public bool IsFinished { get; init; }

    /// <summary>For a finished master: the full scale of the raw frames it goes onto, which one stored from 0 to 1 is brought back to. Null
    /// where they have none (they are stored as fractions themselves), or none is of its camera and size.</summary>
    public float? RawFullScale { get; init; }

    /// <summary>What the frames were taken through: the whole optical train for a flat, the camera alone for another kind.</summary>
    public CalibrationResolver.CalTrain Train => CalibrationResolver.CalTrain.ForFrame(Frames[0]);

    /// <summary>How many raw frames are in the master: the set's own, or what a finished master's header counts (1 where it does not say).</summary>
    public int RawFrames => IsFinished ? Math.Max(Frames[0].StackedFrameCount, 1) : Frames.Count;

    /// <summary>
    /// The date the built master carries (<see cref="MasterFrameBuilder"/> seeds its meta from the first frame it reads),
    /// which <see cref="StackCalibration.Match"/> prices against the lights.
    /// </summary>
    public DateTimeOffset Date => Frames[0].Meta.ExposureStartTime;

    /// <summary>A master of this very set of frames, and a flat's on this very pedestal, is already built in <paramref name="mastersDir"/>: the
    /// stack serves it from there.</summary>
    public bool IsBuiltIn(string mastersDir) => MasterFrameBuilder.IsBuiltFrom(Path.Combine(mastersDir, FileName), Frames, Pedestal?.Frames);

    /// <summary>The cards a master of this set states it by, which <see cref="IsBuiltIn"/> reads back.</summary>
    public void AddInputSetCards(Dictionary<string, (object Value, string Comment)> headers)
        => MasterFrameBuilder.AddInputSetCards(headers, MasterFrameBuilder.InputSetFingerprint(Frames, Pedestal?.Frames), Frames.Count,
            MasterFrameBuilder.InputContentDigest(Frames, Pedestal?.Frames));
}

/// <summary>One lights group the stack stacks: its key, the name its files are written under, and its frames.</summary>
internal sealed record LightSubGroup(LightGroupKey Key, string Slug, List<FrameInfo> Frames)
{
    /// <summary>
    /// The group's lights by what they are calibrated by: all of them under the group's key, for a group takes one dark and one flat; of a mosaic those of each night and camera setting by themselves.
    /// </summary>
    public IReadOnlyList<CalibrationBatch> Batches { get; init; } = [new CalibrationBatch(Key.CalibrationKey, Frames)];
}

/// <summary>Lights that take the same masters, and the key that those are matched under.</summary>
internal sealed record CalibrationBatch(MasterGroupKey Key, List<FrameInfo> Frames);

/// <summary>
/// The lights groups of a run (<see cref="StackCalibration.PlanLightGroups"/>), with what the run's log says of them.
/// </summary>
/// <param name="EverySlug">Every group's name before the filters: whose old masters a run may replace.</param>
/// <param name="SelectedSlugs">The names of the groups the filters kept.</param>
/// <param name="Groups">How many groups the lights fall into.</param>
/// <param name="AfterExclude">How many are left after <see cref="StackingOptions.GroupExclude"/>.</param>
/// <param name="AfterFilter">How many are left after <see cref="StackingOptions.GroupFilter"/> too.</param>
/// <param name="Split">How many sub-groups the pier-side split made, before the small ones are dropped.</param>
/// <param name="Renamed">Groups that shared a name and were given another (old name, new name).</param>
/// <param name="SubGroups">The groups the run stacks.</param>
/// <param name="Ghosts">The groups too small to stack (below <see cref="StackCalibration.MinSubGroupFrames"/>), left out.</param>
internal sealed record LightGroupPlan(
    IReadOnlyList<string> EverySlug,
    IReadOnlySet<string> SelectedSlugs,
    int Groups,
    int AfterExclude,
    int AfterFilter,
    int Split,
    IReadOnlyList<(string Slug, string Unique)> Renamed,
    IReadOnlyList<LightSubGroup> SubGroups,
    IReadOnlyList<LightSubGroup> Ghosts);

/// <summary>
/// What one lights group takes (<see cref="StackCalibration.ChooseFor"/>): the index of the dark, flat and bias in
/// their pools, or -1 for none, and what the lights' CALSTAT already say.
/// </summary>
/// <param name="PreCalibrated">The corrections the lights' own software already applied, none of which is applied again.</param>
/// <param name="MixedCalStat">The lights disagree on their CALSTAT, so every correction any carries is skipped for all.</param>
/// <param name="Dark">The dark's index, or -1.</param>
/// <param name="Flat">The flat's index, or -1.</param>
/// <param name="Bias">The bias's index, or -1: taken only with no dark, to carry the pedestal.</param>
/// <param name="DefectDark">With no dark: the index of the one that says which photosites are hot, or -1. It is never subtracted (#453).</param>
/// <param name="DefectDarkAcross">The index of the one taken after the night (<see cref="CalibrationResolver.IsAskedAcross"/>), or -1. It is never subtracted either.</param>
internal readonly record struct GroupCalibrationChoice(CalibrationApplied PreCalibrated, bool MixedCalStat, int Dark, int Flat, int Bias, int DefectDark = -1, int DefectDarkAcross = -1)
{
    /// <summary>The lights arrive with their bias or dark already out, so no bias stands in for the pedestal.</summary>
    public bool PedestalAlreadyOut => (PreCalibrated & (CalibrationApplied.Bias | CalibrationApplied.Dark)) != CalibrationApplied.None;
}

/// <summary>
/// The stack's calibration choice, in one place (#1644): which sets it builds masters of, which lights groups it stacks,
/// and which dark, flat, bias and flat pedestal each takes. <see cref="StackingPipeline"/> runs on it, and Calibrate's
/// inspection (<c>CalibrationInspector</c>) reads it, so the inspection says what the stack does and never what a
/// second matcher would.
/// </summary>
/// <remarks>
/// <para>This is the stack's rule, not the dataset bake's (<see cref="CalibrationResolver.Choose"/>): the stack never
/// scales a dark (a dark of another exposure inside <see cref="CalibrationResolver.ExposureCompatible"/>'s band goes on
/// as it is), lets a bias stand in for the pedestal only when no dark matched, and ranks a flat of another telescope
/// last rather than refusing it. The gates, the penalties and the order of the flats
/// (<see cref="CalibrationResolver.FlatRank"/>) are the resolver's own.</para>
/// </remarks>
internal static class StackCalibration
{
    /// <summary>A lights group below this many frames is left out of the stack: a ghost of header drift, not a group.</summary>
    public const int MinSubGroupFrames = 4;

    /// <summary>What a lights group below <see cref="MinSubGroupFrames"/> lacks, in words.</summary>
    public static readonly string GroupTooSmallWords = $"a group needs {MinSubGroupFrames} or more lights";

    /// <summary>
    /// Every set of a capture there can be a master of, by kind: what <see cref="StackingPipeline"/> and Calibrate's inspection both choose
    /// from, so the two cannot differ.
    /// </summary>
    /// <param name="Biases">The bias sets.</param>
    /// <param name="Darks">The dark sets.</param>
    /// <param name="DarkFlats">The dark-flat sets.</param>
    /// <param name="Flats">The flat sets, each with its pedestal.</param>
    public sealed record Sets(List<MasterSet> Biases, List<MasterSet> Darks, List<MasterSet> DarkFlats, List<MasterSet> Flats)
    {
        /// <summary>The sets of every kind, in the order their masters are built.</summary>
        public IEnumerable<MasterSet> All => Biases.Concat(Darks).Concat(DarkFlats).Concat(Flats);
    }

    /// <summary>The <see cref="Sets"/> of a capture: its raw calibration frames combined, and beside them each finished master.</summary>
    /// <param name="byType">The capture's raw frames by kind, the lights among them.</param>
    /// <param name="finished">The finished masters of another program the scan found (<see cref="StackingPipeline.FrameScan.Masters"/>).</param>
    public static Sets PlanSets(IReadOnlyDictionary<FrameType, List<FrameInfo>> byType, IReadOnlyList<FrameInfo> finished)
    {
        // What a finished master goes onto, first: the flats for a dark flat, the lights for any other; then whatever else the camera took.
        List<MasterSet> Finished(FrameType kind)
        {
            var onto = kind is FrameType.DarkFlat ? FrameType.Flat : FrameType.Light;
            return PlanFinished(finished, kind, [.. byType.OrderBy(each => each.Key != onto).SelectMany(static each => each.Value)]);
        }

        // The raw sets first: where two tie, the first stands.
        List<MasterSet> Of(FrameType kind) => [.. PlanMasters(byType.GetValueOrDefault(kind)), .. Finished(kind)];
        var (biases, darks, darkFlats) = (Of(FrameType.Bias), Of(FrameType.Dark), Of(FrameType.DarkFlat));
        return new Sets(biases, darks, darkFlats, [.. PlanFlats(byType.GetValueOrDefault(FrameType.Flat), biases, darks, darkFlats), .. Finished(FrameType.Flat)]);
    }

    /// <summary>
    /// <paramref name="sets"/> without the finished masters that no group of <paramref name="lights"/> and no flat takes. Most lie beside the raw
    /// frames they were made of and lose to them, and one that nothing takes is not worth its reading. What the groups take stays the same.
    /// </summary>
    public static Sets OnlyTaken(Sets sets, IReadOnlyList<FrameInfo>? lights, StackingOptions options)
    {
        var taken = new HashSet<MasterSet>(sets.Flats.Select(static flat => flat.Pedestal).OfType<MasterSet>(), ReferenceEqualityComparer.Instance);
        foreach (var (_, choice) in lights is { Count: > 0 }
            ? PlanLightGroups(lights, options).SubGroups.SelectMany(group => ChoicesFor(group, sets.Darks, sets.Flats, sets.Biases, options.RequireGainMatch)) : [])
        {
            foreach (var (pool, at) in new[] { (sets.Darks, choice.Dark), (sets.Flats, choice.Flat), (sets.Biases, choice.Bias), (sets.Darks, choice.DefectDark), (sets.Darks, choice.DefectDarkAcross) })
            {
                if (at >= 0)
                {
                    taken.Add(pool[at]);
                }
            }
        }

        List<MasterSet> Of(List<MasterSet> pool) => [.. pool.Where(set => !set.IsFinished || taken.Contains(set))];
        return new Sets(Of(sets.Biases), Of(sets.Darks), Of(sets.DarkFlats), Of(sets.Flats));
    }

    /// <summary>
    /// The finished masters among <paramref name="finished"/> of kind <paramref name="kind"/>, each a set of its own (<see cref="MasterSet.IsFinished"/>).
    /// </summary>
    /// <remarks>
    /// Two things a finished master's own header does not say reliably are taken from a raw frame of its camera and size, which it lies on photosite
    /// by photosite: the scale of a dark stored from 0 to 1, and the colour pattern (<see cref="FinishedMaster.On"/>).
    /// </remarks>
    /// <param name="finished">Finished masters of any kind.</param>
    /// <param name="kind">The kind asked for.</param>
    /// <param name="raw">The capture's raw frames, those the master goes onto first.</param>
    public static List<MasterSet> PlanFinished(IReadOnlyList<FrameInfo> finished, FrameType kind, IReadOnlyList<FrameInfo> raw)
    {
        var planned = new List<MasterSet>();
        foreach (var file in finished.Where(file => file.FrameType == kind).OrderBy(static file => file.Path, StringComparer.Ordinal))
        {
            var key = MasterGroupKey.FromFrame(file);
            var onto = raw.FirstOrDefault(frame => MasterGroupKey.FromFrame(frame) is var of && CalibrationResolver.DimensionCompatible(key, of) && CalibrationResolver.CameraCompatible(key, of));
            var frame = onto is null ? file : FinishedMaster.On(file, onto);
            var date = file.Meta.ExposureStartTime;
            planned.Add(new MasterSet(key, new CalibrationEpochs.CalibrationSet(date, date, key.TemperatureC, [frame], ""), $"master_{key.Slug()}_finished.fits")
            {
                IsFinished = true,
                RawFullScale = onto?.BitDepth.UnsignedFullScale is { } full ? (float)full : null,
            });
        }

        return EachUnderItsOwnName(planned);
    }

    // Two sets under one file name would write their masters one over the other, on a disk that does not tell capitals apart as on one that does.
    private static List<MasterSet> EachUnderItsOwnName(List<MasterSet> planned)
    {
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < planned.Count; i++)
        {
            var name = Path.GetFileNameWithoutExtension(planned[i].FileName);
            for (var n = 2; !taken.Add(planned[i].FileName); n++)
            {
                planned[i] = planned[i] with { FileName = $"{name}-{n}.fits" };
            }
        }

        return planned;
    }

    /// <summary>
    /// The sets the stack builds a master of from <paramref name="frames"/> (one kind of raw calibration frame): one per camera (and, for
    /// flats, telescope), epoch and temperature run (<see cref="CalibrationEpochs.SplitSets"/>), flat runs joined by folder, and only sets of
    /// two frames or more. Flats go through <see cref="PlanFlats"/>, which gives each its pedestal.
    /// </summary>
    /// <param name="frames">The frames of one kind; null or empty for none.</param>
    /// <param name="pathSuffix">What the master's file name carries after its slug (the flat's pedestal kinds, <see cref="FlatSuffix"/>).</param>
    public static List<MasterSet> PlanMasters(IReadOnlyList<FrameInfo>? frames, string pathSuffix = "")
    {
        var planned = new List<MasterSet>();
        if (frames is null || frames.Count == 0)
        {
            return planned;
        }

        // Temperature is left out of the grouping key and decided per set, by run rather than by
        // degree (CalibrationEpochs.SplitSets, the rule the dataset resolver groups by too).
        // What a flat was taken through is part of what it is: two telescopes behind one camera share every
        // other field of the key and neither vignetting nor dust.
        // And so is how far that was stopped down, for a lens shades its corners by it.
        var sets = new List<((CalibrationResolver.CalTrain Train, double? FocalRatio) Scope, MasterGroupKey Key, CalibrationEpochs.CalibrationSet Set)>();
        foreach (var group in frames.GroupBy(static frame => (Key: CalibrationEpochs.SetGroupKey(frame), Scope: (CalibrationResolver.CalTrain.ForFrame(frame), FocalRatio.GroupOf(frame)))))
        {
            // One master per EPOCH (task #25): a config whose library was re-shot years later must
            // not blend both shoots into one master -- epoch merging attenuates recently-emerged
            // defects by frames-from-epoch/total and hides them from the hot-pixel detector, and the
            // blend was invisible (one representative DATE-OBS). The suffix is minted only when the
            // config actually split, so a single-epoch root keeps its legacy cache filename. And one
            // per temperature RUN within the epoch (#307 #96), so a drifting uncooled run is one
            // master rather than one per degree it crossed.
            foreach (var set in CalibrationEpochs.SplitSets(group.ToList()))
            {
                sets.Add((group.Key.Scope, group.Key.Key with { TemperatureC = set.TemperatureC }, set));
            }
        }

        // And one per flat capture RUN whatever its exposures (sky flats), joined by folder.
        foreach (var (_, key, set) in CalibrationEpochs.JoinFlatRuns(sets))
        {
            if (set.Frames.Count < 2)
            {
                continue;
            }

            planned.Add(new MasterSet(key, set, $"master_{key.Slug()}{pathSuffix}{set.EpochSuffix}.fits"));
        }

        // The name says the configuration and not the camera, so two cameras' sets of one configuration would write one file, each over
        // the other: then, and only then, each is named by its camera too. And two telescopes' flats of one camera by the whole train.
        for (var i = 0; i < planned.Count; i++)
        {
            var (key, set, _) = planned[i];
            var train = planned[i].Train;
            var alike = planned.Where(other => other.Key.Slug() == key.Slug() && other.Set.EpochSuffix == set.EpochSuffix && other.Train != train).ToList();
            if (alike.Count > 0)
            {
                var of = alike.Exists(other => other.Key.Camera == key.Camera) ? train.SlugSuffix() : key.CameraSuffix;
                planned[i] = planned[i] with { FileName = $"master_{key.Slug()}{of}{pathSuffix}{set.EpochSuffix}.fits" };
            }
        }

        return EachUnderItsOwnName(planned);
    }

    /// <summary>
    /// The flat sets the stack builds a master of, each with the set whose master is its pedestal (<see cref="MasterSet.Pedestal"/>), matched
    /// against the FLAT's own key and date and never a light's: the offset being removed is the one this flat was recorded with. One pool of
    /// biases, dark flats and exposure-gated darks, ranked by the error each would leave
    /// (<see cref="CalibrationResolver.FlatPedestalScore"/>, the dataset bake's own): an exposure-matched dark flat beats a bias, a few
    /// degrees apart or not, while a lone mismatched one loses to a good bias instead of injecting thermal signal and glow the flat never
    /// gathered. Until 2026-12-29 the stack charged ten a degree here, so for flats shot with the cooler off a bias one degree nearer went
    /// before the dark flats shot beside them.
    /// </summary>
    /// <param name="flats">The flat frames; null or empty for none.</param>
    /// <param name="biases">The bias sets.</param>
    /// <param name="darks">The dark sets, of which those at a flat-like exposure join the pool (<see cref="PedestalDarks{T}"/>).</param>
    /// <param name="darkFlats">The dark-flat sets.</param>
    public static List<MasterSet> PlanFlats(IReadOnlyList<FrameInfo>? flats, IReadOnlyList<MasterSet> biases, IReadOnlyList<MasterSet> darks, IReadOnlyList<MasterSet> darkFlats)
    {
        // Against the DISTINCT flat exposures, so the suffix can treat such darks as the dark-flat kind.
        var exposures = (flats ?? []).Select(static flat => MasterGroupKey.FromFrame(flat).Exposure).Distinct().ToList();
        var pedestalDarks = PedestalDarks(darks, static set => set.Key, exposures);
        return [.. PlanMasters(flats, FlatSuffix(biases.Count > 0, darkFlats.Count > 0 || pedestalDarks.Count > 0)).Select(flat =>
        {
            var pool = PedestalPool(flat.Key, biases, darkFlats, pedestalDarks, static set => set.Key);
            var pedestal = Match(pool, flat.Key, StackingPipeline.MasterMatchKind.FlatPedestal, flat.Date);
            return pedestal < 0 ? flat : flat with { Pedestal = pool[pedestal] };
        })];
    }

    /// <summary>
    /// The suffix on a flat master's name, from the pedestal kinds the run has masters of: <c>_bs</c> bias only, <c>_dfs</c>
    /// dark flats only, <c>_ps</c> both. It kept a flat built on another kind of pedestal out of service while a master stated only its own
    /// frames; since 2026-12-22 a flat states its pedestal's too (<see cref="MasterFrameBuilder.InputSetFingerprint"/>), and the suffix keeps
    /// the names what they were.
    /// </summary>
    public static string FlatSuffix(bool biasMasters, bool darkFlatMasters) => (biasMasters, darkFlatMasters) switch
    {
        (true, true) => "_ps",
        (true, false) => "_bs",
        (false, true) => "_dfs",
        _ => "",
    };

    /// <summary>
    /// The darks of <paramref name="darks"/> at a flat-like exposure of any of <paramref name="flatExposures"/>: dark flats
    /// whatever their label (N.I.N.A. writes flat-matched sets as <c>IMAGETYP=DARK</c>), which join the pedestal pool behind
    /// the resolver's hard ratio gate; a real light dark never passes it.
    /// </summary>
    public static List<T> PedestalDarks<T>(IReadOnlyList<T> darks, Func<T, MasterGroupKey> keyOf, IReadOnlyCollection<TimeSpan> flatExposures)
        => [.. darks.Where(dark => flatExposures.Any(exposure => CalibrationResolver.FlatPedestalExposureCompatible(keyOf(dark).Exposure, exposure)))];

    /// <summary>
    /// The pedestal candidates of the flat of key <paramref name="flatKey"/>: every bias, every dark flat, and the darks
    /// re-gated against THIS flat's exposure (the pool's gate used any flat's).
    /// </summary>
    public static List<T> PedestalPool<T>(MasterGroupKey flatKey, IReadOnlyList<T> biases, IReadOnlyList<T> darkFlats, IReadOnlyList<T> pedestalDarks, Func<T, MasterGroupKey> keyOf)
    {
        var candidates = new List<T>(biases.Count + darkFlats.Count + pedestalDarks.Count);
        candidates.AddRange(biases);
        candidates.AddRange(darkFlats);
        candidates.AddRange(pedestalDarks.Where(dark => CalibrationResolver.FlatPedestalExposureCompatible(keyOf(dark).Exposure, flatKey.Exposure)));
        return candidates;
    }

    /// <summary>How far a flat lies from the lights of a group, in days.</summary>
    /// <param name="Nearest">From the light nearest to it; 0 for one within the span the flats were shot in.</param>
    /// <param name="Farthest">From the light farthest from it.</param>
    /// <param name="Ranked">What the flats are ranked by (<see cref="DaysFrom"/>).</param>
    public readonly record struct FlatDays(double Nearest, double Farthest, double Ranked);

    /// <summary>
    /// Days between the flat of <paramref name="flat"/> and each of <paramref name="lights"/>; null where the flat or every light is undated. A
    /// group of several nights takes one flat, and it should be the one of the night most of its lights are of. So the flats are ranked by the
    /// square of the mean square root of the days: for one night that is the days themselves, and over several the flat of one of them goes
    /// before a flat that lies between two and is neither's, which a plain mean puts level with it.
    /// </summary>
    public static FlatDays? DaysFrom(MasterSet flat, IReadOnlyList<FrameInfo> lights) => DaysFrom(flat.Set.Start, flat.Set.End, lights);

    private static FlatDays? DaysFrom(DateTimeOffset start, DateTimeOffset end, IReadOnlyList<FrameInfo> lights)
    {
        var (nearest, farthest, roots, dated) = (double.PositiveInfinity, 0.0, 0.0, 0);
        foreach (var light in lights)
        {
            if (CalibrationResolver.DaysFromSpan(start, end, light.Meta.ExposureStartTime) is { } days)
            {
                (nearest, farthest, roots, dated) = (Math.Min(nearest, days), Math.Max(farthest, days), roots + Math.Sqrt(days), dated + 1);
            }
        }

        return dated > 0 ? new FlatDays(nearest, farthest, roots / dated * (roots / dated)) : null;
    }

    /// <summary>
    /// The flat of <paramref name="flats"/> the lights take, by its index; -1 for none: the first in <see cref="CalibrationResolver.FlatRank"/>'s
    /// order, the dataset bake's own. Another camera's, another frame size's and another known filter's are refused
    /// (<see cref="CalibrationResolver.StatesAnotherFilter"/>). Ties break by ordinal slug, then by place, and the raw sets stand before the
    /// finished ones.
    /// </summary>
    /// <remarks>Until 2026-12-29 (#590) the stack charged a flat ten a degree away from the lights and one a YEAR, so a cold flat of last
    /// season went before the night's own, shot with the cooler off: worked out over the owner's archive, on 23 of the 51 nights that have
    /// more than one flat of their camera and filter, where it left 0.27 % rms on the middle one of them and 1.7 % on the worst.</remarks>
    public static int BestFlat(IReadOnlyList<MasterSet> flats, IReadOnlyList<FrameInfo> lights, MasterGroupKey lightKey)
    {
        var lightTrain = CalibrationResolver.CalTrain.OpticalTrain(lights[0]);
        // Of all of them, as the days are: a group can hold two f-numbers, and its flat does not depend on which light the list starts with.
        var lightRatios = lights.Select(static light => FocalRatio.Of(light)).ToArray();

        var best = -1;
        var bestRank = default(CalibrationResolver.FlatRank);
        for (var i = 0; i < flats.Count; i++)
        {
            var flat = flats[i];
            if (!LiesOn(flat, lightKey) || CalibrationResolver.StatesAnotherFilter(flat.Key, lightKey))
            {
                continue;
            }

            var days = DaysFrom(flat, lights)?.Ranked;
            var share = ShareAtAnother(FocalRatio.Of(flat.Frames[0]), lightRatios);
            var rank = CalibrationResolver.RankFlat(flat.Key, flat.Train, days, lightKey, lightTrain, flat.IsFinished, share);
            var order = best < 0 ? -1 : rank.CompareTo(bestRank);
            if (order < 0 || (order == 0 && string.CompareOrdinal(flat.Key.Slug(), flats[best].Key.Slug()) < 0))
            {
                (best, bestRank) = (i, rank);
            }
        }

        return best;
    }

    /// <summary>
    /// The f-numbers of <paramref name="lights"/> that flats shot anew, with one of their nights, would be taken at instead of <paramref name="taken"/>:
    /// what Calibrate asks for. New flats carry the cards of the capture's flats at that f-number that lie no further from the lights than
    /// <paramref name="taken"/> does, to a day, else those of <paramref name="taken"/>: an older set says nothing of what the flat program writes now. They rank as
    /// any flat does (<see cref="CalibrationResolver.RankFlat"/>). Only the f-numbers where new ones would rank best are answered, so none where the
    /// best would be at the f-number of <paramref name="taken"/>.
    /// </summary>
    internal static List<double> FNumbersToShoot(IReadOnlyList<MasterSet> flats, MasterSet taken, IReadOnlyList<FrameInfo> lights, MasterGroupKey lightKey)
    {
        var lightTrain = CalibrationResolver.CalTrain.OpticalTrain(lights[0]);
        var lightRatios = lights.Select(static light => FocalRatio.Of(light)).ToArray();
        var ofTaken = FocalRatio.Of(taken.Frames[0]);
        var takenDays = DaysFrom(taken, lights)?.Ranked;
        var takenRank = CalibrationResolver.RankFlat(taken.Key, taken.Train, takenDays, lightKey, lightTrain, taken.IsFinished, ShareAtAnother(ofTaken, lightRatios));

        // What the flat program writes now: a set further from the lights than the one taken is of an earlier day of it.
        var asRecent = flats.Where(flat => takenDays is not { } days || DaysFrom(flat, lights)?.Ranked <= days + 1).ToList();

        // Shot with a night of the lights, whichever lies nearest to all of them.
        double? fresh = null;
        foreach (var night in lights.Select(static light => light.Meta.ExposureStartTime).DistinctBy(static start => start.UtcDateTime.Date))
        {
            if (DaysFrom(night, night, lights)?.Ranked is { } days && (fresh is null || days < fresh))
            {
                fresh = days;
            }
        }

        var anew = FocalRatio.AmongThem(lights).Select(number =>
        {
            var share = ShareAtAnother(number, lightRatios);
            var rank = asRecent
                .Where(flat => LiesOn(flat, lightKey) && !CalibrationResolver.StatesAnotherFilter(flat.Key, lightKey) && flat.Train.TrainCompatibleWith(lightTrain)
                    && FocalRatio.Of(flat.Frames[0]) is { } own && !FocalRatio.Differ(own, number))
                .DefaultIfEmpty(taken)
                .Min(flat => CalibrationResolver.RankFlat(flat.Key, flat.Train, fresh, lightKey, lightTrain, finished: false, share));
            return (Number: number, Rank: rank);
        }).ToList();

        return [.. anew
            .Where(one => FocalRatio.Differ(ofTaken, one.Number) && one.Rank.CompareTo(takenRank) < 0 && one.Rank.CompareTo(anew.Min(static other => other.Rank)) <= 0)
            .Select(static one => one.Number)];
    }

    // The share of the lights, 0 to 1, taken at another f-number than a flat at this one.
    private static double ShareAtAnother(double? ofFlat, double?[] lightRatios)
        => (double)lightRatios.Count(ratio => FocalRatio.Differ(ofFlat, ratio)) / lightRatios.Length;

    // A flat of the lights' camera and frame size: it can be divided into them photosite by photosite.
    private static bool LiesOn(MasterSet flat, MasterGroupKey lightKey)
        => CalibrationResolver.DimensionCompatible(flat.Key, lightKey) && CalibrationResolver.CameraCompatible(flat.Key, lightKey);

    /// <summary>
    /// The sets of <paramref name="flats"/> that the lights could take but for their filter, one of each filter: what the log and Calibrate's
    /// inspection name where the lights go without a flat (<see cref="BestFlat"/>).
    /// </summary>
    public static List<MasterSet> FlatsOfOtherFilters(IReadOnlyList<MasterSet> flats, MasterGroupKey lightKey)
    {
        var others = new List<MasterSet>();
        foreach (var flat in flats)
        {
            // One of each filter by the rule's own word for it (SameFilterAs): two spellings are one.
            if (LiesOn(flat, lightKey) && CalibrationResolver.StatesAnotherFilter(flat.Key, lightKey) && !others.Exists(kept => kept.Key.SameFilterAs(flat.Key)))
            {
                others.Add(flat);
            }
        }

        return others;
    }

    /// <summary>
    /// The best of <paramref name="candidates"/> for <paramref name="lightKey"/>, by the index it has there; -1 for none. A flat for lights is
    /// <see cref="BestFlat"/>'s choice, not this one's. The gates and penalties are the dataset resolver's own (<see cref="CalibrationResolver"/>), so the two paths'
    /// arithmetic cannot drift: until 2026-08-17 the stack never consulted gain, offset, filter or capture date at all,
    /// so a g252 dark silently calibrated g121 lights whenever it won on temperature and exposure, and a mislabeled 6.7 s
    /// dark flat could calibrate 60 s lights when it was the only candidate. Ties break by ordinal slug, never by order.
    /// </summary>
    /// <param name="candidates">The sets the masters are built of.</param>
    /// <param name="lightKey">What is calibrated (a lights group's key, or a flat's for its pedestal).</param>
    /// <param name="kind">What the master is matched for.</param>
    /// <param name="targetDate">The date of what is calibrated.</param>
    /// <param name="requireGainMatch">A dark or bias of another gain is refused (the stack's setting).</param>
    public static int Match(
        IReadOnlyList<MasterSet> candidates, MasterGroupKey lightKey, StackingPipeline.MasterMatchKind kind, DateTimeOffset targetDate, bool requireGainMatch = true)
    {
        var best = -1;
        MasterGroupKey? bestKey = null;
        var bestScore = double.PositiveInfinity;
        for (var i = 0; i < candidates.Count; i++)
        {
            var key = candidates[i].Key;
            if (Score(candidates[i], lightKey, kind, targetDate, requireGainMatch) is not { } score)
            {
                continue;
            }

            if (score < bestScore
                || (score == bestScore && bestKey is not null && string.CompareOrdinal(key.Slug(), bestKey.Slug()) < 0))
            {
                bestScore = score;
                best = i;
                bestKey = key;
            }
        }

        return best;
    }

    // The dark that says which photosites are hot where none can be subtracted, by the dataset's own rule (CalibrationResolver.DefectDarkPenalty); with one known, only of those asked beside it
    // (CalibrationResolver.IsAskedAcross). -1 for none.
    private static int DefectDarkOf(IReadOnlyList<MasterSet> darks, MasterGroupKey lightKey, DateTimeOffset lightDate, int known = -1)
    {
        var (best, least) = (-1, double.PositiveInfinity);
        for (var i = 0; i < darks.Count; i++)
        {
            if ((known < 0 || CalibrationResolver.IsAskedAcross(darks[i].Key, darks[i].Date, darks[known].Date, lightKey, lightDate))
                && CalibrationResolver.DefectDarkPenalty(darks[i].Key, darks[i].Date, lightKey, lightDate) is { } penalty
                && (penalty < least || (penalty == least && string.CompareOrdinal(darks[i].Key.Slug(), darks[best].Key.Slug()) < 0)))
            {
                (best, least) = (i, penalty);
            }
        }
        return best;
    }

    /// <summary>
    /// What <see cref="Match"/> prices a candidate at (lower is better), or null when a gate refuses it: the dimensions and
    /// the camera always; for a dark the exposure band and the gain; for a bias the gain.
    /// </summary>
    public static double? Score(MasterSet candidate, MasterGroupKey lightKey, StackingPipeline.MasterMatchKind kind, DateTimeOffset targetDate, bool requireGainMatch = true)
    {
        var (key, date) = (candidate.Key, candidate.Date);
        // Another body's amp glow, hot pixels and dust are not this one's, whatever sensor they share: until 2026-12-22 the stack took such
        // a dark while the import page, which asks the resolver, said there was none.
        if (!CalibrationResolver.DimensionCompatible(key, lightKey) || !CalibrationResolver.CameraCompatible(key, lightKey))
        {
            return null;
        }

        if (kind is StackingPipeline.MasterMatchKind.Dark
            && (!CalibrationResolver.ExposureCompatible(key.Exposure, lightKey.Exposure)
                || !CalibrationResolver.GainCompatible(key, lightKey, requireGainMatch)))
        {
            return null;
        }

        // A bias is the ZERO-exposure frame, so there is no exposure to be compatible with --
        // but it is a readout offset, and read offset is a property of gain and offset, so
        // those gates still apply.
        if (kind is StackingPipeline.MasterMatchKind.Bias
            && !CalibrationResolver.GainCompatible(key, lightKey, requireGainMatch))
        {
            return null;
        }

        if (kind is StackingPipeline.MasterMatchKind.FlatPedestal)
        {
            return CalibrationResolver.FlatPedestalScore(key, date, lightKey, targetDate, candidate.IsFinished);
        }

        return CalibrationResolver.TempPenalty(key, lightKey) * 10.0
            + CalibrationResolver.GainPenalty(key, lightKey)
            + CalibrationResolver.TimePenalty(date, targetDate)
            + CalibrationResolver.OffsetPenalty(key, lightKey)
            + CalibrationResolver.FinishedMasterPenalty(candidate.IsFinished)
            // Charging a bias for its exposure difference would price in the one thing a
            // bias is defined by. Offset still counts -- it is what a bias measures.
            + (kind is StackingPipeline.MasterMatchKind.Dark ? Math.Abs((key.Exposure - lightKey.Exposure).TotalSeconds) : 0.0);
    }

    /// <summary>
    /// The dark, flat and bias one lights group takes from the pools, as the stack takes them. The CALSTAT read guard
    /// (#466) first: a correction the lights' own software already applied is never applied again. WITH a dark, no bias:
    /// the master dark was built with no bias taken out, so it carries the pedestal. WITHOUT a dark the bias stands in,
    /// because otherwise nothing removes the pedestal before the flat divides.
    /// </summary>
    /// <param name="lights">The group's lights; the first one's date is the group's, but for the flat (<see cref="DaysFrom"/>).</param>
    /// <param name="calKey">The group's calibration key.</param>
    /// <param name="darks">The dark sets.</param>
    /// <param name="flats">The flat sets.</param>
    /// <param name="biases">The bias sets.</param>
    /// <param name="requireGainMatch">The stack's setting.</param>
    public static GroupCalibrationChoice ChooseFor(
        IReadOnlyList<FrameInfo> lights, MasterGroupKey calKey,
        IReadOnlyList<MasterSet> darks, IReadOnlyList<MasterSet> flats, IReadOnlyList<MasterSet> biases, bool requireGainMatch)
    {
        var groupDate = lights[0].Meta.ExposureStartTime;
        var preCalibrated = PreCalibration.Across(lights, out var mixed);
        var dark = preCalibrated.HasFlag(CalibrationApplied.Dark)
            ? -1
            : Match(darks, calKey, StackingPipeline.MasterMatchKind.Dark, groupDate, requireGainMatch);
        var flat = preCalibrated.HasFlag(CalibrationApplied.Flat)
            ? -1
            : BestFlat(flats, lights, calKey);
        var defects = dark < 0 ? DefectDarkOf(darks, calKey, groupDate) : -1;
        var known = dark < 0 ? defects : dark;
        var choice = new GroupCalibrationChoice(preCalibrated, mixed, dark, flat, -1, defects, known < 0 ? -1 : DefectDarkOf(darks, calKey, groupDate, known));
        return dark < 0 && !choice.PedestalAlreadyOut
            ? choice with { Bias = Match(biases, calKey, StackingPipeline.MasterMatchKind.Bias, groupDate, requireGainMatch) }
            : choice;
    }

    /// <summary>
    /// What each light of <paramref name="group"/> takes from the pools: one choice for a group, and for a mosaic one for each night and camera setting (<see cref="LightSubGroup.Batches"/>), those
    /// that come out alike put together. So a panel has the dark of its own gain and exposure and the flat of its own night, by the same rules (<see cref="ChooseFor"/>).
    /// </summary>
    public static List<(CalibrationBatch Batch, GroupCalibrationChoice Choice)> ChoicesFor(
        LightSubGroup group, IReadOnlyList<MasterSet> darks, IReadOnlyList<MasterSet> flats, IReadOnlyList<MasterSet> biases, bool requireGainMatch)
        => [.. group.Batches
            .Select(batch => (Batch: batch, Choice: ChooseFor(batch.Frames, batch.Key, darks, flats, biases, requireGainMatch)))
            .GroupBy(static each => each.Choice, static each => each.Batch)
            .Select(static alike => (alike.Count() == 1 ? alike.First() : new CalibrationBatch(alike.OrderByDescending(static batch => batch.Frames.Count).First().Key, [.. alike.SelectMany(static batch => batch.Frames)]), alike.Key))];

    /// <summary>Which lights these are, in words: <c>2025-12-17, 60 s, gain 252</c>, or <c>2 nights from 2026-01-05 to 2026-01-06, 120 s, gain 121</c>.</summary>
    public static string NameOf(IReadOnlyList<FrameInfo> lights)
    {
        DateOnly[] nights = [.. lights.Select(static light => LightGrading.NightOf(light.Meta)).Where(static night => night != default).Distinct().Order()];
        TimeSpan[] exposures = [.. lights.Select(static light => light.Meta.ExposureDuration).Distinct().Order()];
        short[] gains = [.. lights.Select(static light => light.Meta.Gain).Distinct().Order()];
        return string.Create(CultureInfo.InvariantCulture, $"{When()}, {(exposures.Length > 1 ? $"{exposures[0].TotalSeconds:0.##} to " : "")}{exposures[^1].TotalSeconds:0.##} s{Gain()}");

        string When() => nights.Length switch
        {
            0 => "no date",
            1 => nights[0].ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            _ => string.Create(CultureInfo.InvariantCulture, $"{nights.Length} nights from {nights[0]:yyyy-MM-dd} to {nights[^1]:yyyy-MM-dd}"),
        };

        string Gain() => gains.Length > 1 ? $", gain {string.Join(" and ", gains)}" : gains[0] >= 0 ? $", gain {gains[0]}" : "";
    }

    /// <summary>
    /// The lights groups the stack stacks from <paramref name="lights"/>: by <see cref="LightGroupKey"/> (calibration
    /// signature and <c>OBJECT</c>, so one night's two targets stack apart, and two cameras' lights of one, since a group takes one dark and
    /// one flat; with a temperature tolerance a drift across a degree stays one group), the include and exclude filters, the pier-side split,
    /// a name of its own for each, and the groups too small to stack left out.
    /// </summary>
    public static LightGroupPlan PlanLightGroups(IReadOnlyList<FrameInfo> lights, StackingOptions options)
    {
        var groupKeys = LightGroupKey.Assign(lights, options.LightGroupTemperatureToleranceC, options.Mosaic);
        var lightGroups = lights.GroupBy(f => groupKeys[f]).ToList();
        var groups = lightGroups.Count;
        var everySlug = lightGroups.Select(g => g.Key.Slug()).ToList();
        if (options.GroupExclude.Length > 0)
        {
            lightGroups = lightGroups.Where(g => !g.Key.Slug().Contains(options.GroupExclude, StringComparison.OrdinalIgnoreCase)).ToList();
        }

        var afterExclude = lightGroups.Count;
        if (options.GroupFilter.Length > 0)
        {
            lightGroups = lightGroups.Where(g => g.Key.Slug().Contains(options.GroupFilter, StringComparison.OrdinalIgnoreCase)).ToList();
        }

        // Expand each LightGroupKey-keyed group into one or more (key, slug, frames) sub-groups. With
        // SplitByPierSide each explodes into up to three (East / West / Unknown), each with its own slug
        // suffix. Frames with PointingState.Unknown go into their own bucket rather than silently merging
        // with East: a flipped capture without PIERSIDE in the header would otherwise pollute the East master.
        var subGroups = new List<LightSubGroup>();
        foreach (var lightGroup in lightGroups)
        {
            var baseSlug = lightGroup.Key.Slug();
            if (options.Mosaic)
            {
                var all = lightGroup.ToList();
                var own = LightGroupKey.CalibrationKeys(all, options.LightGroupTemperatureToleranceC);
                subGroups.Add(new LightSubGroup(lightGroup.Key, baseSlug, all)
                {
                    Batches = [.. all.GroupBy(light => (Key: own[light], Night: LightGrading.NightOf(light.Meta))).Select(static batch => new CalibrationBatch(batch.Key.Key, [.. batch]))],
                });
                continue;
            }
            if (!options.SplitByPierSide)
            {
                subGroups.Add(new LightSubGroup(lightGroup.Key, baseSlug, lightGroup.ToList()));
                continue;
            }

            foreach (var pierGroup in lightGroup.GroupBy(f => f.Meta.PierSide))
            {
                var pierTag = pierGroup.Key switch
                {
                    Devices.PointingState.Normal => "pierE",
                    Devices.PointingState.ThroughThePole => "pierW",
                    _ => "pierUnknown",
                };
                subGroups.Add(new LightSubGroup(lightGroup.Key, $"{baseSlug}_{pierTag}", pierGroup.ToList()));
            }
        }

        // A slug names the group's files, so two groups under one slug write one master each over the other, and the
        // run reports both as written. The slug carries what usually tells groups apart, not every field of the key.
        var renamed = new List<(string, string)>();
        // Two cameras on one target are told apart by their names, before a number has to do.
        var ofTwoCameras = subGroups.GroupBy(static g => g.Slug)
            .Where(static same => same.Select(static g => g.Key.CalibrationKey.Camera).Distinct().Count() > 1)
            .Select(static same => same.Key).ToHashSet(StringComparer.Ordinal);
        for (var i = 0; i < subGroups.Count; i++)
        {
            var slug = ofTwoCameras.Contains(subGroups[i].Slug) ? subGroups[i].Slug + subGroups[i].Key.CalibrationKey.CameraSuffix : subGroups[i].Slug;
            var unique = StackingPipeline.UniqueSlug(slug, subGroups.Take(i).Select(g => g.Slug));
            if (unique != subGroups[i].Slug)
            {
                renamed.Add((subGroups[i].Slug, unique));
                subGroups[i] = subGroups[i] with { Slug = unique };
            }
        }

        // Tiny sub-groups are almost always ghosts of MasterGroupKey drift (one frame's temperature rounding
        // to -4 C instead of -5 C, an offset that drifted mid-session); below four frames kappa-sigma rejection has
        // nothing to clip against, so they are left out at once rather than warned about one by one.
        return new LightGroupPlan(
            everySlug,
            lightGroups.Select(g => g.Key.Slug()).ToHashSet(StringComparer.Ordinal),
            groups,
            afterExclude,
            lightGroups.Count,
            subGroups.Count,
            renamed,
            [.. subGroups.Where(g => g.Frames.Count >= MinSubGroupFrames)],
            [.. subGroups.Where(g => g.Frames.Count < MinSubGroupFrames)]);
    }
}
