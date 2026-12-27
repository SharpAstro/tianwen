using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using TianWen.Lib.Imaging.Calibration;
using TianWen.Lib.Imaging.Dataset;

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
    /// null for another kind, and for a flat no bias or dark flat fits.</summary>
    public MasterSet? Pedestal { get; init; }

    /// <summary>
    /// The date the built master carries (<see cref="MasterFrameBuilder"/> seeds its meta from the first frame it reads),
    /// which <see cref="StackCalibration.Match{T}"/> prices against the lights.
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
internal sealed record LightSubGroup(LightGroupKey Key, string Slug, List<FrameInfo> Frames);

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
/// What one lights group takes (<see cref="StackCalibration.ChooseFor{T}"/>): the index of the dark, flat and bias in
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
/// as it is), lets a bias stand in for the pedestal only when no dark matched, and prices a flat of another filter
/// (+1000) rather than refusing it. The gates and penalties it adds up are the resolver's own.</para>
/// </remarks>
internal static class StackCalibration
{
    /// <summary>A lights group below this many frames is left out of the stack: a ghost of header drift, not a group.</summary>
    public const int MinSubGroupFrames = 4;

    /// <summary>
    /// The sets the stack builds a master of from <paramref name="frames"/> (one kind of calibration frame): one per camera,
    /// epoch and temperature run (<see cref="CalibrationEpochs.SplitSets"/>), flat runs joined by folder, and only sets of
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
        var sets = new List<(bool Scope, MasterGroupKey Key, CalibrationEpochs.CalibrationSet Set)>();
        foreach (var group in frames.GroupBy(CalibrationEpochs.SetGroupKey))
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
                sets.Add((false, group.Key with { TemperatureC = set.TemperatureC }, set));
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
        // the other: then, and only then, each is named by its camera too.
        for (var i = 0; i < planned.Count; i++)
        {
            var (key, set, _) = planned[i];
            if (planned.Any(other => other.Key.Camera != key.Camera && other.Key.Slug() == key.Slug() && other.Set.EpochSuffix == set.EpochSuffix))
            {
                planned[i] = planned[i] with { FileName = $"master_{key.Slug()}{key.CameraSuffix}{pathSuffix}{set.EpochSuffix}.fits" };
            }
        }

        return planned;
    }

    /// <summary>
    /// The flat sets the stack builds a master of, each with the set whose master is its pedestal (<see cref="MasterSet.Pedestal"/>), matched
    /// against the FLAT's own key and date and never a light's: the offset being removed is the one this flat was recorded with. One pool of
    /// biases, dark flats and exposure-gated darks, because <see cref="Match{T}"/>'s exposure term is the physics of the choice: the error a
    /// candidate leaves is the thermal signal over |t_cand - t_flat|, so an exposure-matched dark flat (gap ~0) beats a bias (gap = t_flat),
    /// while a lone mismatched dark flat loses to a good bias instead of injecting thermal signal and glow the flat never gathered. Over a
    /// pool of biases alone that term is a constant, so temperature decides.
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
            var pedestal = Match(pool, static set => set.Key, static set => set.Date, flat.Key, StackingPipeline.MasterMatchKind.FlatPedestal, flat.Date);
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

    /// <summary>
    /// The best of <paramref name="candidates"/> for <paramref name="lightKey"/>, by the index it has there; -1 for none.
    /// The gates and penalties are the dataset resolver's own (<see cref="CalibrationResolver"/>), so the two paths'
    /// arithmetic cannot drift: until 2026-08-17 the stack never consulted gain, offset, filter or capture date at all,
    /// so a g252 dark silently calibrated g121 lights whenever it won on temperature and exposure, and a mislabeled 6.7 s
    /// dark flat could calibrate 60 s lights when it was the only candidate. Ties break by ordinal slug, never by order.
    /// </summary>
    /// <param name="candidates">The masters, or the sets they are built of.</param>
    /// <param name="keyOf">A candidate's key.</param>
    /// <param name="dateOf">The date a candidate's master carries.</param>
    /// <param name="lightKey">What is calibrated (a lights group's key, or a flat's for its pedestal).</param>
    /// <param name="kind">What the master is matched for.</param>
    /// <param name="targetDate">The date of what is calibrated.</param>
    /// <param name="requireGainMatch">A dark or bias of another gain is refused (the stack's setting).</param>
    public static int Match<T>(
        IReadOnlyList<T> candidates, Func<T, MasterGroupKey> keyOf, Func<T, DateTimeOffset> dateOf,
        MasterGroupKey lightKey, StackingPipeline.MasterMatchKind kind, DateTimeOffset targetDate, bool requireGainMatch = true)
    {
        var best = -1;
        MasterGroupKey? bestKey = null;
        var bestScore = double.PositiveInfinity;
        for (var i = 0; i < candidates.Count; i++)
        {
            var key = keyOf(candidates[i]);
            if (Score(key, dateOf(candidates[i]), lightKey, kind, targetDate, requireGainMatch) is not { } score)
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
    private static int DefectDarkOf<T>(IReadOnlyList<T> darks, Func<T, MasterGroupKey> keyOf, Func<T, DateTimeOffset> dateOf, MasterGroupKey lightKey, DateTimeOffset lightDate, int known = -1)
    {
        var (best, least) = (-1, double.PositiveInfinity);
        for (var i = 0; i < darks.Count; i++)
        {
            if ((known < 0 || CalibrationResolver.IsAskedAcross(keyOf(darks[i]), dateOf(darks[i]), dateOf(darks[known]), lightKey, lightDate))
                && CalibrationResolver.DefectDarkPenalty(keyOf(darks[i]), dateOf(darks[i]), lightKey, lightDate) is { } penalty
                && (penalty < least || (penalty == least && string.CompareOrdinal(keyOf(darks[i]).Slug(), keyOf(darks[best]).Slug()) < 0)))
            {
                (best, least) = (i, penalty);
            }
        }
        return best;
    }

    /// <summary>
    /// What <see cref="Match{T}"/> prices a candidate at (lower is better), or null when a gate refuses it: the dimensions and
    /// the camera always; for a dark the exposure band and the gain; for a bias the gain.
    /// </summary>
    public static double? Score(MasterGroupKey key, DateTimeOffset date, MasterGroupKey lightKey, StackingPipeline.MasterMatchKind kind, DateTimeOffset targetDate, bool requireGainMatch = true)
    {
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

        return CalibrationResolver.TempPenalty(key, lightKey) * 10.0
            + CalibrationResolver.GainPenalty(key, lightKey)
            + CalibrationResolver.TimePenalty(date, targetDate)
            + kind switch
            {
                // A flat's exposure says nothing about its dust; its filter says everything.
                StackingPipeline.MasterMatchKind.Flat => key.SameFilterAs(lightKey) ? 0.0 : OtherFilterPenalty,
                // Charging a bias for its exposure difference would price in the one thing a
                // bias is defined by. Offset still counts -- it is what a bias measures.
                StackingPipeline.MasterMatchKind.Bias => CalibrationResolver.OffsetPenalty(key, lightKey),
                _ => Math.Abs((key.Exposure - lightKey.Exposure).TotalSeconds)
                    + (kind is StackingPipeline.MasterMatchKind.Dark ? CalibrationResolver.OffsetPenalty(key, lightKey) : 0.0),
            };
    }

    /// <summary>What a flat of another filter costs: a price, not a refusal, so a group with no flat of its filter is divided by another's.</summary>
    public const double OtherFilterPenalty = 1000.0;

    /// <summary>
    /// The dark, flat and bias one lights group takes from the pools, as the stack takes them. The CALSTAT read guard
    /// (#466) first: a correction the lights' own software already applied is never applied again. WITH a dark, no bias:
    /// the master dark was built with no bias taken out, so it carries the pedestal. WITHOUT a dark the bias stands in,
    /// because otherwise nothing removes the pedestal before the flat divides.
    /// </summary>
    /// <param name="lights">The group's lights; the first one's date is the group's.</param>
    /// <param name="calKey">The group's calibration key.</param>
    /// <param name="darks">The dark masters (or sets).</param>
    /// <param name="flats">The flat masters (or sets).</param>
    /// <param name="biases">The bias masters (or sets).</param>
    /// <param name="keyOf">A candidate's key.</param>
    /// <param name="dateOf">The date a candidate's master carries.</param>
    /// <param name="requireGainMatch">The stack's setting.</param>
    public static GroupCalibrationChoice ChooseFor<T>(
        IReadOnlyList<FrameInfo> lights, MasterGroupKey calKey,
        IReadOnlyList<T> darks, IReadOnlyList<T> flats, IReadOnlyList<T> biases,
        Func<T, MasterGroupKey> keyOf, Func<T, DateTimeOffset> dateOf, bool requireGainMatch)
    {
        var groupDate = lights[0].Meta.ExposureStartTime;
        var preCalibrated = PreCalibration.Across(lights, out var mixed);
        var dark = preCalibrated.HasFlag(CalibrationApplied.Dark)
            ? -1
            : Match(darks, keyOf, dateOf, calKey, StackingPipeline.MasterMatchKind.Dark, groupDate, requireGainMatch);
        var flat = preCalibrated.HasFlag(CalibrationApplied.Flat)
            ? -1
            : Match(flats, keyOf, dateOf, calKey, StackingPipeline.MasterMatchKind.Flat, groupDate);
        var defects = dark < 0 ? DefectDarkOf(darks, keyOf, dateOf, calKey, groupDate) : -1;
        var known = dark < 0 ? defects : dark;
        var choice = new GroupCalibrationChoice(preCalibrated, mixed, dark, flat, -1, defects, known < 0 ? -1 : DefectDarkOf(darks, keyOf, dateOf, calKey, groupDate, known));
        return dark < 0 && !choice.PedestalAlreadyOut
            ? choice with { Bias = Match(biases, keyOf, dateOf, calKey, StackingPipeline.MasterMatchKind.Bias, groupDate, requireGainMatch) }
            : choice;
    }

    /// <summary>
    /// The lights groups the stack stacks from <paramref name="lights"/>: by <see cref="LightGroupKey"/> (calibration
    /// signature and <c>OBJECT</c>, so one night's two targets stack apart, and two cameras' lights of one, since a group takes one dark and
    /// one flat; with a temperature tolerance a drift across a degree stays one group), the include and exclude filters, the pier-side split,
    /// a name of its own for each, and the groups too small to stack left out.
    /// </summary>
    public static LightGroupPlan PlanLightGroups(IReadOnlyList<FrameInfo> lights, StackingOptions options)
    {
        var groupKeys = LightGroupKey.Assign(lights, options.LightGroupTemperatureToleranceC);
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
