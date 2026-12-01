using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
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

    /// <summary>The bias that splits the dark's offset from its thermal signal, so a dark of another exposure can be scaled.</summary>
    DarkBias,
}

/// <summary>Where a calibration master stands for a light group.</summary>
public enum CalibrationState
{
    /// <summary>A master is chosen and a built one of this very set of frames is already in the masters folder.</summary>
    Cached,

    /// <summary>A master is chosen and the stack builds it from its frames.</summary>
    ToBuild,

    /// <summary>A master is chosen and it is a master file made by another tool, taken as it is.</summary>
    ForeignMaster,

    /// <summary>The lights say their own software already applied this correction (CALSTAT), so none is taken.</summary>
    PreCalibrated,

    /// <summary>No frames in the capture can serve: the group is stacked without it.</summary>
    Missing,

    /// <summary>The correction is not wanted here (the flat is a master that is already calibrated, the dark is the lights' own exposure).</summary>
    NotNeeded,
}

/// <summary>
/// One calibration master a light group takes, or the reason it takes none.
/// </summary>
/// <param name="Role">What it is for.</param>
/// <param name="State">Where it stands.</param>
/// <param name="Name">The master's set in words (<c>60 s · −10 °C · gain 121</c>); empty where none is chosen.</param>
/// <param name="Frames">How many frames it is built from.</param>
/// <param name="Paths">The frames' full paths: what a calibration group's file list is matched against.</param>
/// <param name="Reasons">Why this one, each a clause of words: <c>temperature −10 °C, 0.4 °C from the lights</c>, <c>gain 121 as the lights</c>.</param>
/// <param name="Summary">The row in one line: what it takes, or what is missing.</param>
/// <param name="Fix">What fixes a missing one; empty otherwise.</param>
public sealed record CalibrationPick(
    CalibrationRole Role,
    CalibrationState State,
    string Name,
    int Frames,
    ImmutableArray<string> Paths,
    ImmutableArray<string> Reasons,
    string Summary,
    string Fix = "")
{
    /// <summary>The pick is a master that goes onto the lights.</summary>
    public bool IsChosen => State is CalibrationState.Cached or CalibrationState.ToBuild or CalibrationState.ForeignMaster;

    /// <summary>A person should know of this: a correction the group goes without.</summary>
    public bool IsMissing => State == CalibrationState.Missing;

    /// <summary>The role's name as the panels write it.</summary>
    public string RoleName => Role switch
    {
        CalibrationRole.Dark => "Dark",
        CalibrationRole.Flat => "Flat",
        CalibrationRole.FlatPedestal => "Flat offset",
        _ => "Dark bias",
    };

    /// <summary>The state in words.</summary>
    public string StateName => State switch
    {
        CalibrationState.Cached => "built, in the masters folder",
        CalibrationState.ToBuild => "built when the stack runs",
        CalibrationState.ForeignMaster => "a master file, taken as it is",
        CalibrationState.PreCalibrated => "already applied (CALSTAT)",
        CalibrationState.Missing => "missing",
        _ => "not needed",
    };
}

/// <summary>What one lights group takes for calibration, and why.</summary>
/// <param name="Slug">The group's name (<see cref="LightGroupKey.Slug"/>).</param>
/// <param name="Heading">The group in one line: <c>M 33 · 60 s · IDAS LPS-D3 · gain 121</c>.</param>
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

    /// <summary>The group in one line: <c>takes dark, flat; no flat</c>.</summary>
    public string Summary
    {
        get
        {
            var takes = Picks.Where(static pick => pick.IsChosen).Select(static pick => pick.RoleName.ToLowerInvariant()).ToList();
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
/// <param name="Groups">Each lights group and what it takes.</param>
public sealed record CalibrationInspection(ImmutableArray<LightGroupCalibration> Groups)
{
    /// <summary>The lights groups that take the calibration frame at <paramref name="fullPath"/> (a dark, a flat, a bias, a flat dark), with the role it plays for each.</summary>
    public IReadOnlyList<(LightGroupCalibration Group, CalibrationPick Pick)> TakenBy(string fullPath)
        => [.. Groups.SelectMany(group => group.Picks.Where(pick => pick.IsChosen).Select(pick => (group, pick)))
            .Where(each => each.pick.Paths.Contains(fullPath, StringComparer.OrdinalIgnoreCase))];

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
    }
}

/// <summary>The inspection of a project's capture, or why none was made.</summary>
/// <param name="Inspection">The inspection; null when it was not made.</param>
/// <param name="Refusal">Why not, in words; null when it was made.</param>
public readonly record struct CalibrationInspectResult(CalibrationInspection? Inspection, string? Refusal);

/// <summary>
/// Calibrate's inspection, headless (#1644): per lights group, which dark, flat, flat offset and dark bias it takes and why, whether each is
/// built or already in the masters folder, what the group goes without, and what its lights' CALSTAT already say. <b>The choice is
/// <see cref="CalibrationResolver.Choose"/>'s, never a second matcher</b>: this adds only the words (<see cref="CalibrationResolver.GainPenalty"/>'s
/// and the gates' own arithmetic, read back as clauses) and the masters folder's answer.
/// </summary>
public static class CalibrationInspector
{
    /// <summary>The cache's file name of a master: what the stack writes (<c>master_&lt;slug&gt;&lt;suffix&gt;&lt;epoch&gt;.fits</c>).</summary>
    internal static string MasterFileName(CalibrationResolver.CalGroup group, string pathSuffix)
        => $"master_{group.Key.Slug()}{pathSuffix}{group.EpochSuffix}.fits";

    /// <summary>
    /// Inspects <paramref name="frames"/> (every frame of a capture with the kind it is taken for; lights and calibration alike).
    /// </summary>
    /// <param name="frames">The frames.</param>
    /// <param name="mastersFolder">The folder the stack builds its masters into; null where there is none yet, so every master is built when the stack runs.</param>
    /// <param name="requireGainMatch">The stack's setting of the same name.</param>
    public static CalibrationInspection Inspect(IReadOnlyList<FrameInfo> frames, string? mastersFolder = null, bool requireGainMatch = true)
    {
        ArgumentNullException.ThrowIfNull(frames);
        var library = CalibrationResolver.GroupCalibration(frames);
        var groups = ImmutableArray.CreateBuilder<LightGroupCalibration>();
        foreach (var set in frames.Where(static frame => frame.FrameType == FrameType.Light)
            .GroupBy(CaptureDetection.LightGroupKeyOf, StringComparer.Ordinal)
            .OrderBy(static set => set.Key, StringComparer.Ordinal))
        {
            var lights = set.OrderBy(static frame => frame.Path, StringComparer.OrdinalIgnoreCase).ToImmutableArray();
            var first = lights[0];
            var nights = lights.Select(static frame => CaptureDetection.NightOf(frame.Meta)).Where(static night => night is not null).Distinct().Count();
            var session = new ImagingSession(string.Empty, string.Empty, first.Meta.Instrument ?? string.Empty, first.Meta.ObjectName.Trim(), string.Empty, lights);
            groups.Add(GroupOf(session, CaptureDetection.LightsDetail(first.Meta, nights), library, mastersFolder, requireGainMatch));
        }

        return new CalibrationInspection(groups.ToImmutable());
    }

    private static LightGroupCalibration GroupOf(
        ImagingSession session, string detail, IReadOnlyDictionary<FrameType, List<CalibrationResolver.CalGroup>> library, string? mastersFolder, bool requireGainMatch)
    {
        var lightKey = CalibrationResolver.SessionKey(session.Lights);
        var applied = PreCalibration.Across(session.Lights, out var mixed);
        // The one choice: the stack's dataset-bake resolver's own, CALSTAT guard and all.
        var choice = CalibrationResolver.Choose(session, library, requireGainMatch);
        var start = session.Lights[0].Meta.ExposureStartTime;
        var flatSuffix = FlatSuffix(library);

        var dark = applied.HasFlag(CalibrationApplied.Dark)
            ? Applied(CalibrationRole.Dark, "CALSTAT says the dark is already subtracted", applied)
            : choice.Dark is { } d
                ? Chosen(CalibrationRole.Dark, d, DarkReasons(d, lightKey, start), mastersFolder, string.Empty)
                : Missing(CalibrationRole.Dark, DarkMissing(library.GetValueOrDefault(FrameType.Dark), lightKey));
        var flat = applied.HasFlag(CalibrationApplied.Flat)
            ? Applied(CalibrationRole.Flat, "CALSTAT says the flat is already divided out", applied)
            : choice.Flat is { } f
                ? Chosen(CalibrationRole.Flat, f, FlatReasons(f, lightKey, session.Lights[0], start), mastersFolder, flatSuffix)
                : Missing(CalibrationRole.Flat, FlatMissing(library.GetValueOrDefault(FrameType.Flat), lightKey, session.Lights[0], start));

        CalibrationPick pedestal;
        if (choice.Flat is not { } chosenFlat)
        {
            pedestal = NotNeeded(CalibrationRole.FlatPedestal, "there is no flat to take an offset out of");
        }
        else if (chosenFlat.IsMaster)
        {
            pedestal = NotNeeded(CalibrationRole.FlatPedestal, "the flat is a master file already calibrated by its own tool");
        }
        else if (choice.FlatPedestal is { } p)
        {
            pedestal = Chosen(CalibrationRole.FlatPedestal, p, PedestalReasons(p, chosenFlat), mastersFolder, string.Empty);
        }
        else
        {
            pedestal = Missing(CalibrationRole.FlatPedestal, ("the flat keeps its own offset: no bias or dark flat of this camera was shot",
                "Shoot a bias, or darks at the flat's " + CaptureWords.Seconds(chosenFlat.Key.Exposure.TotalSeconds) + ", and add them to the capture."));
        }

        CalibrationPick darkBias;
        if (choice.Dark is not { } chosenDark)
        {
            darkBias = NotNeeded(CalibrationRole.DarkBias, "there is no dark to scale");
        }
        else if (!DarkIsScaled(chosenDark, lightKey))
        {
            darkBias = NotNeeded(CalibrationRole.DarkBias, "the dark is the lights' own exposure, so it is not scaled");
        }
        else if (choice.DarkBias is { } b)
        {
            darkBias = Chosen(CalibrationRole.DarkBias, b, DarkBiasReasons(b, chosenDark, lightKey), mastersFolder, string.Empty);
        }
        else
        {
            var scale = Math.Abs(lightKey.Exposure.TotalSeconds - chosenDark.Key.Exposure.TotalSeconds) / chosenDark.Key.Exposure.TotalSeconds * 100.0;
            darkBias = Missing(CalibrationRole.DarkBias, (
                $"the dark is {CaptureWords.Seconds(chosenDark.Key.Exposure.TotalSeconds)} and the lights {CaptureWords.Seconds(lightKey.Exposure.TotalSeconds)}, with no bias to scale it by: it goes on unscaled, its dark current about {scale:0} % off",
                "Shoot darks at " + CaptureWords.Seconds(lightKey.Exposure.TotalSeconds) + ", or a bias at the dark's gain."));
        }

        var first = session.Lights[0];
        return new LightGroupCalibration(
            Calibration.LightGroupKey.FromFrame(first).Slug(), detail, session.Lights.Length,
            [dark, flat, pedestal, darkBias], applied == CalibrationApplied.None ? string.Empty : PreCalibration.Letters(applied), mixed);
    }

    // The suffix the stack puts on a flat master's name, from which pedestal kinds the capture holds (StackingPipeline.RunAsync).
    private static string FlatSuffix(IReadOnlyDictionary<FrameType, List<CalibrationResolver.CalGroup>> library)
    {
        var bias = library.GetValueOrDefault(FrameType.Bias)?.Count > 0;
        var flatExposures = (library.GetValueOrDefault(FrameType.Flat) ?? []).Select(static group => group.Key.Exposure).Distinct().ToList();
        var darkFlat = library.GetValueOrDefault(FrameType.DarkFlat)?.Count > 0
            || (library.GetValueOrDefault(FrameType.Dark) ?? []).Any(dark => flatExposures.Any(exposure => CalibrationResolver.FlatPedestalExposureCompatible(dark.Key.Exposure, exposure)));
        return (bias, darkFlat) switch { (true, true) => "_ps", (true, false) => "_bs", (false, true) => "_dfs", _ => string.Empty };
    }

    private static bool DarkIsScaled(CalibrationResolver.CalGroup dark, MasterGroupKey lightKey)
    {
        var darkSeconds = dark.Key.Exposure.TotalSeconds;
        var lightSeconds = lightKey.Exposure.TotalSeconds;
        return darkSeconds > 0.0 && lightSeconds > 0.0 && Math.Abs(lightSeconds - darkSeconds) > 0.01;
    }

    private static CalibrationPick Chosen(CalibrationRole role, CalibrationResolver.CalGroup group, ImmutableArray<string> reasons, string? mastersFolder, string flatSuffix)
    {
        var suffix = role == CalibrationRole.Flat ? flatSuffix : string.Empty;
        var cached = !group.IsMaster && mastersFolder is not null && IsCached(Path.Combine(mastersFolder, MasterFileName(group, suffix)), group);
        var state = group.IsMaster ? CalibrationState.ForeignMaster : cached ? CalibrationState.Cached : CalibrationState.ToBuild;
        var name = NameOf(group);
        var summary = state switch
        {
            CalibrationState.Cached => $"{name}, {group.Frames.Length} frames, already built",
            CalibrationState.ForeignMaster => $"{name}, a master file taken as it is",
            _ => $"{name}, {group.Frames.Length} frames, built when the stack runs",
        };
        return new CalibrationPick(role, state, name, group.Frames.Length, [.. group.Frames.Select(static frame => frame.Path)], reasons, summary);
    }

    // A master is cached when its file declares this very set of frames, as the stack's own cache check asks.
    private static bool IsCached(string path, CalibrationResolver.CalGroup group)
        => File.Exists(path) && MasterFrameBuilder.ReadInputSet(path) == (MasterFrameBuilder.InputSetFingerprint(group.Frames), group.Frames.Length);

    private static CalibrationPick Missing(CalibrationRole role, (string What, string Fix) missing)
        => new(role, CalibrationState.Missing, string.Empty, 0, [], [], missing.What, missing.Fix);

    private static CalibrationPick Applied(CalibrationRole role, string what, CalibrationApplied applied)
        => new(role, CalibrationState.PreCalibrated, string.Empty, 0, [], [], what + " (" + PreCalibration.Letters(applied) + "), so none is taken");

    private static CalibrationPick NotNeeded(CalibrationRole role, string why)
        => new(role, CalibrationState.NotNeeded, string.Empty, 0, [], [], why);

    private static string NameOf(CalibrationResolver.CalGroup group)
    {
        var key = group.Key;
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

    private static string Days(double days) => days < 0.5 ? "with the lights" : days < 1.5 ? "a day from the lights" : $"{days:0} days from the lights";

    private static string Gain(MasterGroupKey group, MasterGroupKey light)
        => group.Gain >= 0 && light.Gain >= 0
            ? group.Gain == light.Gain
                ? $"gain {light.Gain} as the lights"
                : $"gain {group.Gain}, not the lights' {light.Gain}: the nearest the capture has, so it mis-scales the fixed pattern"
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

    private static ImmutableArray<string> DarkReasons(CalibrationResolver.CalGroup dark, MasterGroupKey light, DateTimeOffset start)
    {
        var darkSeconds = dark.Key.Exposure.TotalSeconds;
        var lightSeconds = light.Exposure.TotalSeconds;
        var exposure = Math.Abs(darkSeconds - lightSeconds) <= 0.01
            ? $"exposure {CaptureWords.Seconds(darkSeconds)} as the lights"
            : $"exposure {CaptureWords.Seconds(darkSeconds)} against the lights' {CaptureWords.Seconds(lightSeconds)}, within {CalibrationResolver.ExposureCompatibleLow:0.#} to {CalibrationResolver.ExposureCompatibleHigh:0.#} times of it, so scaled by {lightSeconds / darkSeconds:0.##}";
        return Compact(
            Temperature(dark.Key, light, "the lights", "the lights'"),
            exposure,
            Gain(dark.Key, light),
            Offset(dark.Key, light),
            dark.IsMaster ? "a master file" : $"{dark.Frames.Length} frames",
            CalibrationResolver.DaysFromEpoch(dark, start) is { } days ? "shot " + Days(days) : "shot on a date the cards do not state");
    }

    private static ImmutableArray<string> FlatReasons(CalibrationResolver.CalGroup flat, MasterGroupKey light, FrameInfo lightFrame, DateTimeOffset start)
    {
        var lightTrain = CalibrationResolver.CalTrain.OpticalTrain(lightFrame);
        var days = CalibrationResolver.DaysFromEpoch(flat, start);
        var filter = flat.Key.SameFilterAs(light)
            ? light.FilterIdentity.Length > 0 ? $"filter {FilterWords(lightFrame)} as the lights" : "no filter on either side"
            : flat.Key.FilterIdentity.Length > 0 && light.FilterIdentity.Length == 0
                ? $"filter {flat.Key.FilterIdentity}: the lights state none, and the flat was shot in their campaign"
                : "the lights' filter is not stated on one side, so it is taken to match";
        var train = flat.Train.ProvesOpticsOf(lightTrain)
            ? "the cards show the same optics" + (flat.Train.Telescope.Length > 0 ? " (" + flat.Train.Describe() + ")" : string.Empty)
            : $"the cards state no optics, so it is taken for the lights' because it was shot within {CalibrationResolver.UnprovenFlatMaxDays:0} days of them";
        return Compact(
            filter,
            train,
            days is { } d ? "shot " + Days(d) : "shot on a date the cards do not state",
            flat.IsMaster ? "a master file" : $"{flat.Frames.Length} frames in {RunsOf(flat)}");
    }

    // The filter as the file names it, as the file list shows it, never the identity key.
    private static string FilterWords(FrameInfo frame) => frame.Meta.Filter.RawName ?? frame.Meta.Filter.DisplayName;

    private static string RunsOf(CalibrationResolver.CalGroup flat)
    {
        var runs = flat.Frames.Select(static frame => Path.GetDirectoryName(frame.Path) ?? string.Empty).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        return runs == 1 ? "one run" : $"{runs} runs";
    }

    private static ImmutableArray<string> PedestalReasons(CalibrationResolver.CalGroup pedestal, CalibrationResolver.CalGroup flat)
    {
        var kind = pedestal.Key.Type switch { FrameType.Bias => "a bias", FrameType.DarkFlat => "a dark flat", _ => "a dark of the flat's exposure" };
        return Compact(
            kind + ", the offset the flat was recorded with",
            Temperature(pedestal.Key, flat.Key, "the flat", "the flat's"),
            Gain(pedestal.Key, flat.Key),
            pedestal.Key.Type == FrameType.Bias ? string.Empty : $"exposure {CaptureWords.Seconds(pedestal.Key.Exposure.TotalSeconds)} against the flat's {CaptureWords.Seconds(flat.Key.Exposure.TotalSeconds)}");
    }

    private static ImmutableArray<string> DarkBiasReasons(CalibrationResolver.CalGroup bias, CalibrationResolver.CalGroup dark, MasterGroupKey light)
        => Compact(
            $"the dark is {CaptureWords.Seconds(dark.Key.Exposure.TotalSeconds)} and the lights {CaptureWords.Seconds(light.Exposure.TotalSeconds)}: the bias separates its offset from its thermal signal so that part can be scaled",
            Gain(bias.Key, dark.Key),
            Temperature(bias.Key, dark.Key, "the dark", "the dark's"));

    private static (string What, string Fix) DarkMissing(List<CalibrationResolver.CalGroup>? darks, MasterGroupKey light)
    {
        var seconds = CaptureWords.Seconds(light.Exposure.TotalSeconds);
        var want = $"{seconds}{(light.Gain >= 0 ? $", gain {light.Gain}" : string.Empty)}{(light.TemperatureC is { } t ? ", near " + CaptureWords.Temperature(t) : string.Empty)}";
        var present = darks is { Count: > 0 }
            ? "none of the " + darks.Count + " dark set(s) fits (" + string.Join("; ", darks.Take(3).Select(NameOf)) + (darks.Count > 3 ? "; …" : string.Empty) + ")"
            : "no darks were shot";
        return ($"no dark: {present}, and the lights are {want}", $"Shoot darks at {want} and add them to the capture.");
    }

    private static (string What, string Fix) FlatMissing(List<CalibrationResolver.CalGroup>? flats, MasterGroupKey light, FrameInfo lightFrame, DateTimeOffset start)
    {
        var filter = light.FilterIdentity.Length > 0 ? " for " + FilterWords(lightFrame) : string.Empty;
        var present = flats is { Count: > 0 }
            ? "none of the " + flats.Count + " flat set(s) fits this optical train" + filter + " (" + string.Join("; ", flats.Take(3).Select(NameOf)) + (flats.Count > 3 ? "; …" : string.Empty) + ")"
            : "no flats were shot";
        return ($"no flat{filter}: {present}", $"Shoot flats{filter} on this optical train and add them to the capture, ideally the night of the lights.");
    }

    /// <summary>
    /// Inspects the capture the project in <paramref name="projectFolder"/> stacks, with the kinds the stack takes the files for (the detection's, the
    /// person's reassignments laid over). The masters folder is the project's own, where a stack run keeps what it builds (<c>workdir/masters</c>), when it is there.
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

        var image = project.Images.FirstOrDefault(each => each.From is null && each.Path.Length > 0
            && each.Edits.Any(static edit => edit is { Operation: StackOperation.Id or CometStackOperation.Id, Enabled: true }));
        if (image is null)
        {
            return new(null, $"{projectFolder} has no image that stacks a capture");
        }

        var frames = Path.GetFullPath(image.Path, Path.GetFullPath(projectFolder));
        if (!Directory.Exists(frames))
        {
            return new(null, $"the capture folder {frames} does not exist");
        }

        var edit = image.Edits.First(static edit => edit is { Operation: StackOperation.Id or CometStackOperation.Id, Enabled: true });
        var settings = edit.Settings is null
            ? new StackSettings()
            : JsonSerializer.Deserialize(edit.Settings.ToJsonString(), OperationSettingsJsonContext.Default.StackSettings) ?? new StackSettings();
        var capture = await CaptureDetection.DetectAsync(frames, new CaptureDetectionOptions { Reassigned = settings.Reassign }, cancellationToken);
        var scan = await StackingPipeline.ScanFramesAsync(frames, outputDir: null, includeIntegrations: false, includeSuspectedCloud: false, settings.Reassign, cancellationToken);
        var kinds = capture.Files.ToDictionary(static file => file.FullPath, static file => file.Kind, StringComparer.OrdinalIgnoreCase);
        var typed = scan.Frames.Select(frame => kinds.TryGetValue(frame.Path, out var kind) ? frame with { Meta = frame.Meta with { FrameType = kind } } : frame).ToList();
        var mastersFolder = Path.Combine(Path.GetFullPath(projectFolder), StackingPipeline.WorkdirName, "masters");
        var inspection = Inspect(typed, Directory.Exists(mastersFolder) ? mastersFolder : null, settings.RequireGainMatch);
        if (!string.IsNullOrEmpty(group))
        {
            inspection = new CalibrationInspection([.. inspection.Groups.Where(each => each.Heading.Contains(group, StringComparison.OrdinalIgnoreCase) || each.Slug.Contains(group, StringComparison.OrdinalIgnoreCase))]);
        }

        return inspection.Groups.Length == 0
            ? new(null, string.IsNullOrEmpty(group) ? $"{frames} holds no lights" : $"{frames} holds no group of lights called {group}")
            : new(inspection, null);
    }
}
