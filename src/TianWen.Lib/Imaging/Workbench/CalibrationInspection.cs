using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Imaging.Calibration;
using TianWen.Lib.Imaging.Dataset;
using TianWen.Lib.Imaging.Stacking;

namespace TianWen.Lib.Imaging.Workbench;

/// <summary>What a light group takes a calibration master for (#1644).</summary>
public enum CalibrationRole
{
    /// <summary>The dark that removes the sensor's thermal signal and offset.</summary>
    Dark,

    /// <summary>The flat that removes vignetting and dust.</summary>
    Flat,

    /// <summary>The bias or dark flat the flat's own offset is taken from before it is normalised.</summary>
    FlatPedestal,

    /// <summary>The bias that takes the lights' offset out when no dark fits them, before the flat divides.</summary>
    Bias,
}

/// <summary>Where a calibration master stands for a light group.</summary>
public enum CalibrationState
{
    /// <summary>A master is chosen and a built one of this very set of frames is already in the masters folder, so the stack serves it from there.</summary>
    Cached,

    /// <summary>A master is chosen and the stack builds it from its frames.</summary>
    ToBuild,

    /// <summary>The lights say their own software already applied this correction (CALSTAT), so none is taken.</summary>
    PreCalibrated,

    /// <summary>No frames in the capture can serve: the group is stacked without it.</summary>
    Missing,

    /// <summary>The correction is not wanted here (no flat to take an offset out of; a dark already carries the offset).</summary>
    NotNeeded,
}

/// <summary>
/// One calibration master a light group takes, or the reason it takes none.
/// </summary>
/// <param name="Role">What it is for.</param>
/// <param name="State">Where it stands.</param>
/// <param name="Name">The master's set in words (<c>60 s · −10 °C · gain 121</c>); empty where none is chosen.</param>
/// <param name="Frames">How many frames it is built from; for another program's finished master, how many its header says are in it (1 where it does not say).</param>
/// <param name="Paths">The frames' full paths: what a calibration group's file list is matched against.</param>
/// <param name="Reasons">Why this one, each a clause of words: <c>−10 °C as the lights</c>, <c>gain 121 as the lights</c>.</param>
/// <param name="Summary">The row in one line: what it takes, or what is missing.</param>
/// <param name="Fix">What fixes a missing one, or a chosen one that is not right for the lights (a flat of another telescope); empty otherwise.</param>
/// <param name="MasterSlug">The chosen master's key as the stack's log names it (<c>dark master: ...</c>); empty where none is chosen.</param>
public sealed record CalibrationPick(
    CalibrationRole Role,
    CalibrationState State,
    string Name,
    int Frames,
    ImmutableArray<string> Paths,
    ImmutableArray<string> Reasons,
    string Summary,
    string Fix = "",
    string MasterSlug = "")
{
    /// <summary>The pick is a master that goes onto the lights.</summary>
    public bool IsChosen => State is CalibrationState.Cached or CalibrationState.ToBuild;

    /// <summary>A person should know of this: a correction the group goes without.</summary>
    public bool IsMissing => State == CalibrationState.Missing;

    /// <summary>A person should act on this: a correction gone without, or one taken that does not suit the lights; <see cref="Fix"/> says what to do.</summary>
    public bool NeedsAttention => IsMissing || Fix.Length > 0;

    /// <summary>The role's name as the panels write it.</summary>
    public string RoleName => Role switch
    {
        CalibrationRole.Dark => "Dark",
        CalibrationRole.Flat => "Flat",
        CalibrationRole.FlatPedestal => "Flat offset",
        _ => "Bias",
    };

    /// <summary>The state in words.</summary>
    public string StateName => State switch
    {
        CalibrationState.Cached => "built, in the masters folder",
        CalibrationState.ToBuild => "built when the stack runs",
        CalibrationState.PreCalibrated => "already applied (CALSTAT)",
        CalibrationState.Missing => "missing",
        _ => "not needed",
    };
}

/// <summary>What one lights group takes for calibration, and why.</summary>
/// <param name="Slug">The group's name as the stack writes its files (<see cref="LightGroupKey.Slug"/>, with the stack's suffixes).</param>
/// <param name="Heading">The group in one line: <c>M 33 · 60 s · IDAS LPS-D3 · gain 121</c>. The nights and camera settings of a mosaic that take masters of their own share the name of the group's files, and
/// this says which of them it is: <c>Vela SNR, a mosaic · Optolong L-Ultimate · 2025-12-17, 60 s, gain 252</c>.</param>
/// <param name="Lights">How many lights.</param>
/// <param name="Picks">The four roles, in the order of <see cref="CalibrationRole"/>.</param>
/// <param name="PreCalibrated">The CALSTAT letters the lights carry (<c>BDF</c>); empty where they carry none.</param>
/// <param name="Mixed">The lights disagree on their CALSTAT, so every correction any carries is skipped for all.</param>
public sealed record LightGroupCalibration(string Slug, string Heading, int Lights, ImmutableArray<CalibrationPick> Picks, string PreCalibrated, bool Mixed)
{
    /// <summary>The pick of <paramref name="role"/>.</summary>
    public CalibrationPick Of(CalibrationRole role) => Picks.First(pick => pick.Role == role);

    /// <summary>What the group goes without, each with its fix: the corrections a person might shoot.</summary>
    public ImmutableArray<CalibrationPick> Missing => [.. Picks.Where(static pick => pick.IsMissing)];

    /// <summary>What a person should act on: <see cref="Missing"/> and a pick taken that does not suit the lights.</summary>
    public ImmutableArray<CalibrationPick> NeedsAttention => [.. Picks.Where(static pick => pick.NeedsAttention)];

    /// <summary>The group in one line: <c>takes dark, flat; no flat</c>.</summary>
    public string Summary
    {
        get
        {
            var takes = Picks.Where(static pick => pick.IsChosen)
                .Select(static pick => pick.RoleName.ToLowerInvariant() + (pick.Fix.Length > 0 ? " (not the lights' own)" : string.Empty)).ToList();
            var lacks = Picks.Where(static pick => pick.IsMissing).Select(static pick => "no " + pick.RoleName.ToLowerInvariant()).ToList();
            var parts = new List<string>();
            if (takes.Count > 0)
            {
                parts.Add("takes " + string.Join(", ", takes));
            }

            parts.AddRange(lacks);
            if (PreCalibrated.Length > 0)
            {
                parts.Add("lights already calibrated (" + PreCalibrated + ")");
            }

            return parts.Count == 0 ? "takes no calibration" : string.Join("; ", parts);
        }
    }
}

/// <summary>The calibration inspection of a capture (<see cref="CalibrationInspector"/>).</summary>
/// <param name="Groups">Each lights group the stack stacks and what it takes.</param>
/// <param name="LeftOut">The lights groups the stack leaves out as too small to stack, each in one line.</param>
public sealed record CalibrationInspection(ImmutableArray<LightGroupCalibration> Groups, ImmutableArray<string> LeftOut)
{
    /// <summary>The lights groups that take the calibration frame at <paramref name="fullPath"/> (a dark, a flat, a bias, a flat dark), with the role it plays for each.</summary>
    public IReadOnlyList<(LightGroupCalibration Group, CalibrationPick Pick)> TakenBy(string fullPath)
        => [.. Groups.SelectMany(group => group.Picks.Where(pick => pick.IsChosen).Select(pick => (group, pick)))
            .Where(each => each.pick.Paths.Contains(fullPath, StringComparer.OrdinalIgnoreCase))];

    /// <summary>Every calibration file some lights group takes, by its full path: <see cref="TakenBy"/> asked at once for a whole list of files.</summary>
    public HashSet<string> Taken()
        => Groups.SelectMany(static group => group.Picks).Where(static pick => pick.IsChosen).SelectMany(static pick => pick.Paths)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>Every group in words, one line for a group and one for each of its picks: the form the verb prints.</summary>
    public IEnumerable<string> Describe()
    {
        foreach (var group in Groups)
        {
            yield return $"{group.Heading} ({group.Lights}): {group.Summary}";
            foreach (var pick in group.Picks.Where(static pick => pick.State != CalibrationState.NotNeeded))
            {
                yield return $"  {pick.RoleName}: {pick.Summary}";
                foreach (var reason in pick.Reasons)
                {
                    yield return "    because " + reason;
                }

                if (pick.Fix.Length > 0)
                {
                    yield return "    fix: " + pick.Fix;
                }
            }
        }

        foreach (var line in LeftOut)
        {
            yield return line;
        }
    }
}

/// <summary>The inspection of a project's capture, or why none was made.</summary>
/// <param name="Inspection">The inspection; null when it was not made.</param>
/// <param name="Refusal">Why not, in words; null when it was made.</param>
public readonly record struct CalibrationInspectResult(CalibrationInspection? Inspection, string? Refusal);

/// <summary>
/// Calibrate's inspection, headless (#1644): per lights group the stack stacks, which dark, flat, flat offset and bias it takes and why, whether
/// each is built or already in the masters folder, what the group goes without, and what its lights' CALSTAT already say. <b>The choice is the
/// stack's own (<see cref="StackCalibration"/>, which <see cref="StackingPipeline"/> runs on), never a second matcher</b>: the same master sets,
/// the same lights groups, the same gates and penalties. This adds only the words, read back from those penalties.
/// </summary>
/// <remarks>
/// The stack is not the dataset bake (<see cref="CalibrationResolver.Choose"/>): it never scales a dark, so a dark of another exposure inside the
/// band goes on as it is and there is no bias for scaling; a bias stands in only when no dark fits; and a flat of another telescope is ranked
/// last, not refused, so a group with no flat of its own is divided by that one, which the inspection says with what fixes it. A flat of another
/// known filter neither takes.
/// </remarks>
public static class CalibrationInspector
{
    // The pools of master sets the stack builds, by kind, keyed as the stack keys them, and which of them are built already: asked once a set,
    // since the answer opens the set's frames and one dark serves many groups.
    private sealed record Library(List<MasterSet> Darks, List<MasterSet> Flats, List<MasterSet> Biases, int DarkFrames, int FlatFrames)
    {
        private readonly Dictionary<MasterSet, bool> _built = new(ReferenceEqualityComparer.Instance);

        public bool IsBuilt(MasterSet set, string? mastersFolder)
        {
            if (mastersFolder is null)
            {
                return false;
            }

            if (!_built.TryGetValue(set, out var built))
            {
                _built[set] = built = set.IsBuiltIn(mastersFolder);
            }

            return built;
        }
    }

    /// <summary>
    /// Inspects <paramref name="frames"/> (every frame of a capture as the stack's scan reads it; lights and calibration alike).
    /// </summary>
    /// <param name="frames">The frames.</param>
    /// <param name="options">The stack's options: its grouping (temperature tolerance, pier side, filters) and <see cref="StackingOptions.RequireGainMatch"/>; null for the defaults.</param>
    /// <param name="mastersFolder">The folder the stack builds its masters into and serves them from; null where there is none to keep them, so every master is built when the stack runs.</param>
    /// <param name="finished">Another program's finished masters the scan found beside the frames (<see cref="StackingPipeline.FrameScan.Masters"/>); null for none.</param>
    public static CalibrationInspection Inspect(IReadOnlyList<FrameInfo> frames, StackingOptions? options = null, string? mastersFolder = null, IReadOnlyList<FrameInfo>? finished = null)
    {
        ArgumentNullException.ThrowIfNull(frames);
        options ??= new StackingOptions(string.Empty, string.Empty);
        var byType = frames.GroupBy(static frame => frame.FrameType).ToDictionary(static g => g.Key, static g => g.ToList());
        var library = LibraryOf(byType, finished ?? []);
        if (!byType.TryGetValue(FrameType.Light, out var lights) || lights.Count == 0)
        {
            return new CalibrationInspection([], []);
        }

        var plan = StackCalibration.PlanLightGroups(lights, options);
        var headings = plan.SubGroups.Select(sub => HeadingOf(sub.Frames, sub.Frames, options.Mosaic)).ToList();
        var groups = ImmutableArray.CreateBuilder<LightGroupCalibration>(plan.SubGroups.Count);
        for (var i = 0; i < plan.SubGroups.Count; i++)
        {
            var sub = plan.SubGroups[i];
            // Two groups of one heading (a temperature split, a pier side) are told apart by what parts them: the stack's name.
            var alike = headings.Count(each => each == headings[i]) > 1;
            // Each night and camera setting of a mosaic takes masters of its own, so each is told by itself.
            foreach (var (batch, choice) in StackCalibration.ChoicesFor(sub, library.Darks, library.Flats, library.Biases, options.RequireGainMatch))
            {
                var heading = HeadingOf(sub.Frames, batch.Frames, options.Mosaic);
                groups.Add(GroupOf(sub.Slug, batch, choice, alike ? $"{heading} ({sub.Slug})" : heading, library, mastersFolder));
            }
        }

        var leftOut = plan.Ghosts.Select(ghost =>
            $"{HeadingOf(ghost.Frames, ghost.Frames, options.Mosaic)} ({ghost.Slug}): {ghost.Frames.Count} light(s), left out of the stack: {InspectedLight.GroupTooSmallWords}");
        // The groups the stack's group include or exclude filter drops: in neither the stacked groups nor the too-small ones.
        var planned = new HashSet<string>(plan.SubGroups.Concat(plan.Ghosts).SelectMany(static sub => sub.Frames).Select(static frame => frame.Path), StringComparer.OrdinalIgnoreCase);
        // Keyed over all the lights at once, as the stack's plan does, so a temperature tolerance clusters them as the stack would.
        var groupKeys = LightGroupKey.Assign(lights, options.LightGroupTemperatureToleranceC, options.Mosaic);
        var filtered = lights.Where(frame => !planned.Contains(frame.Path)).GroupBy(frame => groupKeys[frame].Slug())
            .Select(group => $"{HeadingOf([.. group], [.. group], options.Mosaic)} ({group.Key}): {group.Count()} light(s), left out of the stack: {InspectedLight.GroupFilteredOutWords}");
        return new CalibrationInspection(groups.ToImmutable(), [.. leftOut, .. filtered]);
    }

    private static Library LibraryOf(Dictionary<FrameType, List<FrameInfo>> byType, IReadOnlyList<FrameInfo> finished)
    {
        // The pools as StackingPipeline.RunAsync builds them, through the same routine.
        var sets = StackCalibration.PlanSets(byType, finished);
        return new Library(sets.Darks, sets.Flats, sets.Biases,
            byType.GetValueOrDefault(FrameType.Dark)?.Count ?? 0, byType.GetValueOrDefault(FrameType.Flat)?.Count ?? 0);
    }

    // The lights of a group, or those of them that take the same masters.
    private static string HeadingOf(List<FrameInfo> group, List<FrameInfo> lights, bool mosaic)
    {
        if (mosaic)
        {
            // What all of it has in common is its name and its filter. Exposure, gain and night each part of it says for itself.
            return CaptureDetection.MosaicDetail(LightGroupKey.InCommon(group.Select(static light => light.Meta.ObjectName)), lights[0].Meta, StackCalibration.NameOf(lights));
        }
        var nights = lights.Select(static frame => CaptureDetection.NightOf(frame.Meta)).Where(static night => night is not null).Distinct().Count();
        return CaptureDetection.LightsDetail(lights[0].Meta, nights);
    }

    // The one choice: the stack's own, CALSTAT guard and all.
    private static LightGroupCalibration GroupOf(string slug, CalibrationBatch lights, GroupCalibrationChoice choice, string heading, Library library, string? mastersFolder)
    {
        var lightKey = lights.Key;
        var lightFrame = lights.Frames[0];
        var start = lightFrame.Meta.ExposureStartTime;
        var applied = choice.PreCalibrated;

        var dark = applied.HasFlag(CalibrationApplied.Dark)
            ? Applied(CalibrationRole.Dark, "CALSTAT says the dark is already subtracted", applied)
            : choice.Dark >= 0
                ? Chosen(CalibrationRole.Dark, library, library.Darks[choice.Dark], DarkReasons(library.Darks[choice.Dark], lightKey, start), mastersFolder)
                : Missing(CalibrationRole.Dark, DarkMissing(library, lightKey, choice.DefectDark >= 0 ? library.Darks[choice.DefectDark] : null));

        CalibrationPick flat;
        if (applied.HasFlag(CalibrationApplied.Flat))
        {
            flat = Applied(CalibrationRole.Flat, "CALSTAT says the flat is already divided out", applied);
        }
        else if (choice.Flat >= 0)
        {
            var set = library.Flats[choice.Flat];
            flat = Chosen(CalibrationRole.Flat, library, set, FlatReasons(set, lights.Frames, lightKey, lightFrame), mastersFolder) with { Fix = FlatFix(set, library.Flats, lights.Frames, lightKey) };
        }
        else
        {
            flat = Missing(CalibrationRole.Flat, FlatMissing(library, lightKey, lightFrame));
        }

        CalibrationPick pedestal;
        if (choice.Flat < 0)
        {
            pedestal = NotNeeded(CalibrationRole.FlatPedestal, "there is no flat to take an offset out of");
        }
        else
        {
            // As the stack builds the flat: on the pedestal its plan gave it.
            var chosenFlat = library.Flats[choice.Flat];
            pedestal = chosenFlat.IsFinished
                ? NotNeeded(CalibrationRole.FlatPedestal, "the flat is finished: the program that made it took its offset out")
                : chosenFlat.Pedestal is { } under
                ? Chosen(CalibrationRole.FlatPedestal, library, under, PedestalReasons(under, chosenFlat), mastersFolder)
                : Missing(CalibrationRole.FlatPedestal, ("the flat keeps its own offset: no bias or dark flat of this camera was shot",
                    "Shoot a bias, or darks at the flat's " + CaptureWords.Seconds(chosenFlat.Key.Exposure.TotalSeconds) + ", and add them to the capture."));
        }

        CalibrationPick bias;
        if (choice.Dark >= 0)
        {
            bias = NotNeeded(CalibrationRole.Bias, "the dark carries the offset, so no bias is taken");
        }
        else if (choice.PedestalAlreadyOut)
        {
            bias = Applied(CalibrationRole.Bias, "CALSTAT says the offset is already out", applied);
        }
        else if (choice.Bias >= 0)
        {
            bias = Chosen(CalibrationRole.Bias, library, library.Biases[choice.Bias], BiasReasons(library.Biases[choice.Bias], lightKey, start), mastersFolder);
        }
        else
        {
            var gradient = choice.Flat >= 0 ? ", so the flat divides it in and draws its own shape on the sky as a gradient" : string.Empty;
            bias = Missing(CalibrationRole.Bias, ($"no dark and no bias: nothing takes the offset out{gradient}",
                "Shoot darks at the lights' exposure, or a bias at their gain, and add them to the capture."));
        }

        return new LightGroupCalibration(
            slug, heading, lights.Frames.Count,
            [dark, flat, pedestal, bias], applied == CalibrationApplied.None ? string.Empty : PreCalibration.Letters(applied), choice.MixedCalStat);
    }

    private static CalibrationPick Chosen(CalibrationRole role, Library library, MasterSet set, ImmutableArray<string> reasons, string? mastersFolder)
    {
        var state = library.IsBuilt(set, mastersFolder) ? CalibrationState.Cached : CalibrationState.ToBuild;
        var name = NameOf(set.Key);
        var what = set.IsFinished ? "a finished master of another program" : $"{set.Frames.Count} frames";
        var when = state == CalibrationState.Cached ? "already built" : set.IsFinished ? "taken as it is when the stack runs" : "built when the stack runs";
        return new CalibrationPick(role, state, name, set.RawFrames, [.. set.Frames.Select(static frame => frame.Path)], reasons, $"{name}, {what}, {when}", MasterSlug: set.Key.Slug());
    }

    private static CalibrationPick Missing(CalibrationRole role, (string What, string Fix) missing)
        => new(role, CalibrationState.Missing, string.Empty, 0, [], [], missing.What, missing.Fix);

    private static CalibrationPick Applied(CalibrationRole role, string what, CalibrationApplied applied)
        => new(role, CalibrationState.PreCalibrated, string.Empty, 0, [], [], what + " (" + PreCalibration.Letters(applied) + "), so none is taken");

    private static CalibrationPick NotNeeded(CalibrationRole role, string why)
        => new(role, CalibrationState.NotNeeded, string.Empty, 0, [], [], why);

    private static string NameOf(MasterGroupKey key)
    {
        var parts = new List<string>();
        if (key.Type != FrameType.Bias)
        {
            parts.Add(CaptureWords.Seconds(key.Exposure.TotalSeconds));
        }

        if (key.TemperatureC is { } t)
        {
            parts.Add(CaptureWords.Temperature(t));
        }

        if (key.Type is FrameType.Flat or FrameType.DarkFlat && key.FilterIdentity.Length > 0)
        {
            parts.Add(key.FilterIdentity);
        }

        if (key.Gain >= 0)
        {
            parts.Add("gain " + key.Gain.ToString(CultureInfo.InvariantCulture));
        }

        return parts.Count == 0 ? key.Type.ToString().ToLowerInvariant() : string.Join(" · ", parts);
    }

    // A set the lights could not take, named with its camera where that is what parts them.
    private static string NameAgainst(MasterGroupKey key, MasterGroupKey light)
        => CalibrationResolver.CameraCompatible(key, light) ? NameOf(key) : $"{NameOf(key)}, of the {key.Camera}";

    private static string Days(double days) => days < 0.5 ? "with the lights" : days < 1.5 ? "a day from the lights" : $"{days:0} days from the lights";

    private static string Shot(DateTimeOffset master, DateTimeOffset lights)
        => Shot(master.Year < 1990 || lights.Year < 1990 ? null : Math.Abs((lights - master).TotalDays));

    private static string Shot(double? days) => days is { } known ? "shot " + Days(known) : "shot on a date the cards do not state";

    // Over lights of several nights one flat serves them all: how near and how far.
    private static string Shot(StackCalibration.FlatDays? days)
        => days is not { } known || known.Farthest - known.Nearest < 1.5 ? Shot(days?.Nearest)
            : known.Nearest < 0.5 ? $"shot with the lights of one night; others are up to {known.Farthest:0} days away"
            : $"shot {known.Nearest:0} to {known.Farthest:0} days from the lights, which are of several nights";

    // What a set is made of: its frames, or the file another program finished them into (that it is finished the row's own line says).
    private static string Made(MasterSet set, string frames)
        => !set.IsFinished
            ? frames
            : $"{(set.Frames[0].StackedFrameCount > 0 ? $"{set.RawFrames} frames in" : "the file")} {Path.GetFileName(set.Frames[0].Path)}";

    private static string Gain(MasterGroupKey group, MasterGroupKey light, string of)
        => group.Gain >= 0 && light.Gain >= 0
            ? group.Gain == light.Gain
                ? $"gain {light.Gain} as {of}"
                : $"gain {group.Gain}, not the {light.Gain} of {of}: the nearest the capture has"
            : "gain not stated on one side, so it is taken to match";

    private static string Offset(MasterGroupKey group, MasterGroupKey light)
        => group.Offset >= 0 && light.Offset >= 0 && group.Offset != light.Offset
            ? $"offset {group.Offset}, not the lights' {light.Offset}"
            : string.Empty;

    private static string Temperature(MasterGroupKey group, MasterGroupKey light, string of, string possessive)
    {
        if (group.TemperatureC is not { } g || light.TemperatureC is not { } l)
        {
            return "temperature not stated on one side, so it is taken to match";
        }

        var delta = Math.Abs(g - l);
        return delta == 0
            ? $"{CaptureWords.Temperature(g)} as {of}"
            : $"{CaptureWords.Temperature(g)}, {delta:0} °C from {possessive} {CaptureWords.Temperature(l)}";
    }

    private static ImmutableArray<string> Compact(params string[] reasons) => [.. reasons.Where(static reason => !string.IsNullOrEmpty(reason))];

    private static ImmutableArray<string> DarkReasons(MasterSet dark, MasterGroupKey light, DateTimeOffset start)
    {
        var darkSeconds = dark.Key.Exposure.TotalSeconds;
        var lightSeconds = light.Exposure.TotalSeconds;
        // The stack never scales a dark: one of another exposure inside the band goes on as it is.
        var exposure = Math.Abs(darkSeconds - lightSeconds) <= 0.01
            ? $"exposure {CaptureWords.Seconds(darkSeconds)} as the lights"
            : $"exposure {CaptureWords.Seconds(darkSeconds)} against the lights' {CaptureWords.Seconds(lightSeconds)}, inside the {CalibrationResolver.ExposureCompatibleLow:0.#} to {CalibrationResolver.ExposureCompatibleHigh:0.#} times the stack takes; it is not scaled, so its dark current is about {Math.Abs(lightSeconds - darkSeconds) / lightSeconds * 100.0:0} % off the lights'";
        return Compact(
            Temperature(dark.Key, light, "the lights", "the lights'"),
            exposure,
            Gain(dark.Key, light, "the lights"),
            Offset(dark.Key, light),
            Made(dark, $"{dark.Frames.Count} frames"),
            Shot(dark.Date, start));
    }

    // The order they are chosen in (CalibrationResolver.FlatRank): the filter, the telescope, the days. The temperature is no reason to take one
    // or leave one: its offset and its heat are out of a flat before it divides anything (the flat offset's own row says by what).
    private static ImmutableArray<string> FlatReasons(MasterSet flat, List<FrameInfo> lights, MasterGroupKey light, FrameInfo lightFrame)
    {
        var filter = flat.Key.SameFilterAs(light)
            ? light.FilterIdentity.Length > 0 ? $"filter {FilterWords(lightFrame)} as the lights" : "no filter stated on the lights"
            : light.FilterIdentity.Length > 0 ? $"filter not stated on the flat, so it is taken to be the lights' {FilterWords(lightFrame)}" : $"filter {FilterWords(flat.Frames[0])}; the lights state none";
        var through = CalibrationResolver.CalTrain.OpticalTrain(lightFrame);
        var telescope = !flat.Train.TrainCompatibleWith(through)
            ? $"through {OpticsWords(flat.Frames[0])}, not the lights' {OpticsWords(lightFrame)}: no flat of their telescope fits, so the stack divides by this one"
            : flat.Train.ProvesOpticsOf(through) ? $"through {OpticsWords(lightFrame)} as the lights" : "telescope not stated on one side, so it is taken to match";
        var focalRatio = FocalRatioReason(FocalRatio.Of(flat.Frames[0]), FocalRatio.AmongThem(lights));
        return Compact(
            filter,
            telescope,
            focalRatio,
            Shot(StackCalibration.DaysFrom(flat, lights)),
            Gain(flat.Key, light, "the lights"),
            Made(flat, $"{flat.Frames.Count} frames in {RunsOf(flat)}"));
    }

    // That the f-numbers differ and no more: the flat may have lost by its telescope or its filter cards as well as by its days.
    private static string FocalRatioReason(double? ofFlat, List<double> ofLights)
    {
        if (ofLights.Count > 1)
        {
            var own = ofFlat is { } number ? $"at {FocalRatio.Words(number)}; " : string.Empty;
            return $"{own}the lights are at {FocalRatio.Words(ofLights)}, and one flat serves them all";
        }

        return ofFlat is { } flat && ofLights is [var lights]
            ? FocalRatio.Differ(flat, lights) ? $"at {FocalRatio.Words(flat)}, the lights at {FocalRatio.Words(lights)}" : $"at {FocalRatio.Words(lights)} as the lights"
            : string.Empty;
    }

    private static string FlatFix(MasterSet flat, List<MasterSet> flats, List<FrameInfo> lights, MasterGroupKey light)
    {
        var lightFrame = lights[0];
        var through = CalibrationResolver.CalTrain.OpticalTrain(lightFrame);
        var filter = light.FilterIdentity.Length > 0 ? " for " + FilterWords(lightFrame) : string.Empty;
        if (!flat.Train.TrainCompatibleWith(through))
        {
            return $"Shoot flats{filter} through {OpticsWords(lightFrame)} and add them to the capture: another telescope's dust and vignetting are not the lights'.";
        }

        // Only for an f-number the capture has no flat of: one that is here already is not asked for again.
        var ofFlat = FocalRatio.Of(flat.Frames[0]);
        var wanted = FocalRatio.AmongThem(lights)
            .Where(number => FocalRatio.Differ(ofFlat, number) && !StackCalibration.HasFlatAt(flats, light, through, number))
            .ToList();
        return wanted.Count > 0
            ? $"Shoot flats{filter} at {FocalRatio.Words(wanted)} and add them to the capture: at another f-number the lens shades its corners differently."
            : string.Empty;
    }

    // The telescope as the file names it, with its focal length where it states one.
    private static string OpticsWords(FrameInfo frame)
        => string.Join(" at ", new[] { frame.Meta.Telescope?.Trim() ?? string.Empty, frame.Meta.FocalLength > 0 ? $"{frame.Meta.FocalLength} mm" : string.Empty }.Where(static word => word.Length > 0));

    // The filter as the file names it, as the file list shows it, never the identity key.
    private static string FilterWords(FrameInfo frame) => frame.Meta.Filter.RawName ?? frame.Meta.Filter.DisplayName;

    private static string RunsOf(MasterSet flat)
    {
        var runs = flat.Frames.Select(static frame => Path.GetDirectoryName(frame.Path) ?? string.Empty).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        return runs == 1 ? "one run" : $"{runs} runs";
    }

    private static ImmutableArray<string> PedestalReasons(MasterSet pedestal, MasterSet flat)
    {
        var kind = pedestal.Key.Type switch { FrameType.Bias => "a bias", FrameType.DarkFlat => "a dark flat", _ => "a dark of the flat's exposure" };
        return Compact(
            kind + ", the offset the flat was recorded with",
            Temperature(pedestal.Key, flat.Key, "the flat", "the flat's"),
            Gain(pedestal.Key, flat.Key, "the flat"),
            pedestal.Key.Type == FrameType.Bias ? string.Empty : $"exposure {CaptureWords.Seconds(pedestal.Key.Exposure.TotalSeconds)} against the flat's {CaptureWords.Seconds(flat.Key.Exposure.TotalSeconds)}",
            pedestal.IsFinished ? Made(pedestal, string.Empty) : string.Empty);
    }

    private static ImmutableArray<string> BiasReasons(MasterSet bias, MasterGroupKey light, DateTimeOffset start)
        => Compact(
            "no dark fits the lights, so the bias takes their offset out before the flat divides",
            Gain(bias.Key, light, "the lights"),
            Offset(bias.Key, light),
            Temperature(bias.Key, light, "the lights", "the lights'"),
            Made(bias, $"{bias.Frames.Count} frames"),
            Shot(bias.Date, start));

    private static (string What, string Fix) DarkMissing(Library library, MasterGroupKey light, MasterSet? hotPixelsOf)
    {
        var seconds = CaptureWords.Seconds(light.Exposure.TotalSeconds);
        var ofCamera = library.Darks.Any(set => !CalibrationResolver.CameraCompatible(set.Key, light)) ? $", of the {light.Camera}" : string.Empty;
        var want = $"{seconds}{(light.Gain >= 0 ? $", gain {light.Gain}" : string.Empty)}{(light.TemperatureC is { } t ? ", near " + CaptureWords.Temperature(t) : string.Empty)}{ofCamera}";
        var present = library.Darks.Count > 0
            ? "none of the " + library.Darks.Count + " dark set(s) fits (" + string.Join("; ", library.Darks.Take(3).Select(set => NameAgainst(set.Key, light))) + (library.Darks.Count > 3 ? "; …" : string.Empty) + ")"
            : library.DarkFrames > 0 ? "the darks make no set of two frames or more" : "no darks were shot";
        var hot = hotPixelsOf is null ? string.Empty : $"; the hot pixels are taken out by the map of the {CaptureWords.Seconds(hotPixelsOf.Key.Exposure.TotalSeconds)} darks";
        return ($"no dark: {present}, and the lights are {want}{hot}", $"Shoot darks at {want} and add them to the capture.");
    }

    private static (string What, string Fix) FlatMissing(Library library, MasterGroupKey light, FrameInfo lightFrame)
    {
        var filter = light.FilterIdentity.Length > 0 ? " for " + FilterWords(lightFrame) : string.Empty;
        var shoot = $"Shoot flats{filter} on this optical train and add them to the capture, ideally the night of the lights.";
        // A flat is refused for another known filter, another frame size or another camera: any other difference is priced, not refused.
        if (StackCalibration.FlatsOfOtherFilters(library.Flats, light) is { Count: > 0 } others)
        {
            return ($"no flat{filter}: the flats here are for {string.Join(", ", others.Select(static flat => FilterWords(flat.Frames[0])))}, and another filter's dust and shading are not the lights'",
                shoot + " If that is the same filter under another name, write one name into the files of both (FILTER).");
        }

        var present = library.Flats.Count > 0
            ? "none of the " + library.Flats.Count + " flat set(s) is of the lights' camera and frame size (" + string.Join("; ", library.Flats.Take(3).Select(set => NameAgainst(set.Key, light))) + (library.Flats.Count > 3 ? "; …" : string.Empty) + ")"
            : library.FlatFrames > 0 ? "the flats make no set of two frames or more" : "no flats were shot";
        return ($"no flat{filter}: {present}", shoot);
    }

    /// <summary>
    /// Inspects the capture the project in <paramref name="projectFolder"/> stacks, as its stack step reads it: the stack's own scan with the
    /// person's reassignments, the step's grouping settings, and the project's masters folder (<see cref="StepStore.MastersIn"/>), where the
    /// Calibrate step built them and the Stack step takes them from: a master in it is said to be built.
    /// </summary>
    /// <param name="projectFolder">The project's folder.</param>
    /// <param name="group">Only the groups whose name holds this; null for every lights group.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    public static async Task<CalibrationInspectResult> InspectAsync(string projectFolder, string? group, CancellationToken cancellationToken = default)
    {
        var (project, unreadable) = await WorkbenchProjectFile.ReadAsync(projectFolder, cancellationToken);
        if (project is null)
        {
            return new(null, unreadable ?? $"{projectFolder} holds no project");
        }

        if (ProjectStackEdits.Of(project, projectFolder) is not { } stack)
        {
            return new(null, $"{projectFolder} has no image that stacks a capture");
        }

        var frames = stack.Frames;
        if (!Directory.Exists(frames))
        {
            return new(null, $"the capture folder {frames} does not exist");
        }

        var options = StackOperation.OptionsOf(stack.Settings, frames, string.Empty);
        var scan = await StackingPipeline.ScanFramesAsync(frames, outputDir: null, options.IncludeIntegrations, options.IncludeSuspectedCloud, options.Reassigned, cancellationToken);
        var inspection = Inspect(scan.Frames, options, StepStore.MastersIn(projectFolder), scan.Masters);
        if (!string.IsNullOrEmpty(group))
        {
            inspection = inspection with
            {
                Groups = [.. inspection.Groups.Where(each => each.Heading.Contains(group, StringComparison.OrdinalIgnoreCase) || each.Slug.Contains(group, StringComparison.OrdinalIgnoreCase))],
            };
        }

        // Lights only in groups too small to stack are an inspection that says so (LeftOut), not a refusal.
        return inspection.Groups.Length == 0 && (inspection.LeftOut.IsEmpty || !string.IsNullOrEmpty(group))
            ? new(null, string.IsNullOrEmpty(group) ? $"{frames} holds no lights" : $"{frames} holds no group of lights called {group}")
            : new(inspection, null);
    }
}
