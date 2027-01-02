using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using TianWen.Lib.Astrometry.Comets;
using TianWen.Lib.Imaging.Stacking;

namespace TianWen.Lib.Imaging.Workbench;

/// <summary>What a detected capture says that decides which workflow fits (#2553, "Choose a workflow").</summary>
/// <param name="FramesFolder">The capture folder.</param>
/// <param name="LightCount">How many light frames the capture holds.</param>
/// <param name="Colour">The camera is colour; false for mono; null where the files do not say.</param>
/// <param name="Filters">The distinct filters of the lights, as the files name them; none where they name none.</param>
/// <param name="CometTrack">The comet track file's full path where the folder holds one; null otherwise.</param>
/// <param name="LightSlug">The name the stack gives the results of the main light group: what an image that starts from one of them names.</param>
/// <param name="TargetName">The target of the main light group, as the files name it; empty where they name none.</param>
/// <param name="Cfa">The Bayer pattern of the lights (<c>RGGB</c>); empty where the sensor is not a Bayer one or the files say none.</param>
/// <param name="Comet">The main light group's OBJECT card is a comet designation (<see cref="DetectedGroup.IsComet"/>), whether or not the folder holds a track.</param>
public sealed record WorkflowFacts(
    string FramesFolder,
    int LightCount,
    bool? Colour,
    ImmutableArray<string> Filters,
    string? CometTrack,
    string LightSlug,
    string TargetName = "",
    string Cfa = "",
    bool Comet = false)
{
    /// <summary>
    /// How many lights the largest group the stack makes of them holds, whose master the later steps go on from (<see cref="LightSlug"/>); 0 where
    /// every group is too small to stack (<see cref="StackCalibration.MinSubGroupFrames"/>). Null where the lights were not grouped: they are then
    /// taken for one group.
    /// </summary>
    public int? StackedLights { get; init; }

    /// <summary>
    /// The main light group is of a colour camera behind a filter that passes one red line and oxygen and no other light, by the filter's curve
    /// (<see cref="LineLeak.PassesTwoLines"/>): an L-Ultimate, an L-eXtreme. Null where no curve is known of its filter.
    /// </summary>
    public bool? TwoLines { get; init; }

    /// <summary>
    /// The facts of <paramref name="capture"/>: the lights are those taken for lights after any reassignment, and the main group is the one the
    /// stack makes the most lights of (<see cref="StackCalibration.PlanLightGroups"/>, the stack's own plan at the settings a workflow writes).
    /// The stack parts a target's lights by temperature too, which the detected groups do not, so a night that cooled down has more than one
    /// master, and the later steps must name the largest.
    /// </summary>
    public static WorkflowFacts From(DetectedCapture capture)
    {
        ArgumentNullException.ThrowIfNull(capture);
        var lightGroups = capture.Groups.Where(static group => group.Kind == DetectedGroupKind.Lights).ToList();
        var lights = lightGroups.SelectMany(static group => group.Files).Where(static file => file.Kind == FrameType.Light).ToList();
        var known = lights.Select(static file => file.Colour).Where(static colour => colour.HasValue).Select(static colour => colour!.Value).ToList();
        bool? colour = known.Count == 0 ? null : known.All(static each => each);
        var stacked = capture.LightFrames.IsDefaultOrEmpty ? null
            : StackCalibration.PlanLightGroups(capture.LightFrames, StackOperation.OptionsOf(new StackSettings(), capture.Folder, string.Empty))
                .SubGroups.MaxBy(static group => group.Frames.Count);
        // The detected group the largest master's lights are of, for its target; where nothing stacks, the one with most files.
        var main = (stacked is null ? null : lightGroups.FirstOrDefault(group => group.Files.Any(file => file.FullPath == stacked.Frames[0].Path)))
            ?? lightGroups.OrderByDescending(static group => group.Files.Length).FirstOrDefault();
        var track = capture.Groups.Where(static group => group.Kind == DetectedGroupKind.CometTrack).SelectMany(static group => group.Files).FirstOrDefault();
        return new WorkflowFacts(
            capture.Folder,
            lights.Count,
            colour,
            [.. lights.Select(static file => file.Filter).Where(static filter => filter.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase)],
            track?.FullPath,
            stacked?.Slug ?? main?.Slug ?? string.Empty,
            main is null ? string.Empty : main.ObjectName.Length > 0 ? main.ObjectName : ObjectOf(main),
            lights.Select(static file => file.Cfa).FirstOrDefault(static pattern => pattern.Length > 0) ?? string.Empty,
            main?.IsComet ?? false)
        {
            StackedLights = capture.LightFrames.IsDefaultOrEmpty ? null : stacked?.Frames.Count ?? 0,
            TwoLines = stacked is null ? null
                : LineLeak.PassesTwoLines(stacked.Frames[0].Meta) ? true
                : FilterCurveDatabase.TryMatchFilter(stacked.Frames[0].Meta.Filter.FilterNameForFits, out _) ? false : null,
        };
    }

    /// <summary>The folder is of a comet: the lights' OBJECT is a comet designation, or the folder or the project holds a comet track.</summary>
    public bool IsCometFolder => Comet || CometTrack is not null;

    // The target is the first word group of the heading: "Lights · 10P/Tempel 2 · 60 s ...".
    private static string ObjectOf(DetectedGroup group)
        => group.Detail.Split(" · ", 2)[0] is { } first && !first.EndsWith(" s", StringComparison.Ordinal) ? first : string.Empty;
}

/// <summary>Whether a workflow fits a capture, and one line saying why or why not.</summary>
/// <param name="Fits">The workflow fits.</param>
/// <param name="Why">One line: what makes it fit (colour camera, one filter, a comet track) or the first thing that rules it out.</param>
public readonly record struct WorkflowFit(bool Fits, string Why);

/// <summary>
/// A built-in workflow: a fixed edit list with a rule for when it fits (#2553). No gates: a gate is W9's
/// (docs/plans/stacking-workbench.md, "Workflows: operations in order, with gates").
/// </summary>
public sealed record WorkflowTemplate
{
    /// <summary>The id a verb names it by.</summary>
    public required string Id { get; init; }

    /// <summary>The name shown: <c>Comet, colour camera</c>.</summary>
    public required string Title { get; init; }

    /// <summary>What it does, in one line.</summary>
    public required string Summary { get; init; }

    /// <summary>Whether it fits the facts, and why.</summary>
    public required Func<WorkflowFacts, WorkflowFit> Fit { get; init; }

    /// <summary>The images and edits of the workflow for these facts, whatever this computer has. What a person is shown and what a project is
    /// written with is <see cref="StepsFor"/>.</summary>
    public required Func<WorkflowFacts, ImmutableArray<ProjectImage>> Build { get; init; }

    /// <summary>
    /// The operations this workflow goes on without where nothing on this computer serves them: each takes one image to another of the same
    /// kind, so the steps after it work on what the step before it made, and a picture that was not deblurred is still a finished one.
    /// </summary>
    public ImmutableArray<string> DoesWithout { get; init; } = [];

    /// <summary>
    /// The images and edits for these facts as this computer can run them: <see cref="Build"/>'s, less each step of <see cref="DoesWithout"/>
    /// that nothing in <paramref name="catalog"/> serves. Left in, such a step is refused at every run and stops every step after it.
    /// The preview, a new project, a switch of workflow and the verb all take this one answer.
    /// </summary>
    /// <remarks>Asking what serves a step can cost a licence probe: call it off the render thread.</remarks>
    public WorkflowSteps StepsFor(WorkflowFacts facts, OperationCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(facts);
        ArgumentNullException.ThrowIfNull(catalog);
        var images = Build(facts);
        var missing = DoesWithout.Where(id => !IsServed(id, images, catalog)).ToHashSet(StringComparer.Ordinal);
        return missing.Count == 0
            ? new WorkflowSteps(images, [])
            : new WorkflowSteps(
                [.. images.Select(image => image with { Edits = [.. image.Edits.Where(edit => !missing.Contains(edit.Operation))] })],
                [.. DoesWithout.Where(missing.Contains).Where(id => images.Any(image => image.Edits.Any(edit => edit.Operation == id)))
                    .Select(id => catalog.TryGet(id, out var operation)
                        ? $"Without {operation.Description.Title}: it needs {(operation.Description.Needs.Length > 0 ? operation.Description.Needs : "a model")} on this computer."
                        : $"Without {id}: this program does not have it.")]);
    }

    // The first edit's settings speak for the operation: a workflow writes an operation it can do without with the same settings throughout.
    private static bool IsServed(string id, ImmutableArray<ProjectImage> images, OperationCatalog catalog)
        => images.SelectMany(static image => image.Edits).FirstOrDefault(edit => edit.Operation == id) is not { } edit
            || (catalog.TryGet(id, out var operation)
                && operation.TryReadSettings(edit.Settings?.ToJsonString(), out var settings, out _)
                && operation.ServedBy(settings).Length > 0);
}

/// <summary>A workflow's steps as one computer can run them (<see cref="WorkflowTemplate.StepsFor"/>).</summary>
/// <param name="Images">The images and their edits.</param>
/// <param name="LeftOut">One sentence for each step left out: which, and what it needs. Empty where none was.</param>
public readonly record struct WorkflowSteps(ImmutableArray<ProjectImage> Images, ImmutableArray<string> LeftOut)
{
    /// <summary>The sentences of <see cref="LeftOut"/> as one text; null where no step was left out.</summary>
    public string? LeftOutWords => LeftOut.IsDefaultOrEmpty ? null : string.Join(" ", LeftOut);
}

/// <summary>A workflow with its answer for one capture.</summary>
public readonly record struct WorkflowAnswer(WorkflowTemplate Template, WorkflowFit Fit, bool Best);

/// <summary>The built-in workflows, and which fits.</summary>
public static class BuiltInWorkflows
{
    /// <summary>Comet, colour camera.</summary>
    public const string CometColour = "comet-colour";

    /// <summary>Narrowband, colour camera.</summary>
    public const string NarrowbandColour = "narrowband-colour";

    /// <summary>Deep sky, colour camera.</summary>
    public const string DeepSkyColour = "deep-sky-colour";

    /// <summary>Quick look.</summary>
    public const string QuickLook = "quick-look";

    /// <summary>Mono camera, L R G B filters.</summary>
    public const string MonoLrgb = "mono-lrgb";

    /// <summary>Mono camera, narrowband filters.</summary>
    public const string Narrowband = "narrowband";

    /// <summary>The empty workflow.</summary>
    public const string Empty = "empty";

    /// <summary>The workflows, in the order the best fit is chosen: the first that fits is the best. The empty one fits every capture, so it is the last resort.</summary>
    public static ImmutableArray<WorkflowTemplate> All { get; } =
    [
        new WorkflowTemplate
        {
            Id = CometColour,
            Title = "Comet, colour camera",
            Summary = "Stacks the night on the comet; the same run gives the stars, trailed. Crops and finishes the stars and the comet each, then blends the comet onto the stars.",
            Fit = CometFit,
            Build = BuildComet,
            DoesWithout = [DeblurOperation.Id, DenoiseOperation.Id],
        },
        new WorkflowTemplate
        {
            Id = NarrowbandColour,
            Title = "Narrowband, colour camera",
            Summary = "For a colour camera behind a filter for hydrogen and oxygen. Like Deep sky, with the two lines taken apart; then stretches it, makes the lines equally bright "
                + "and colours it with a palette, Foraxx at first.",
            Fit = NarrowbandColourFit,
            Build = BuildNarrowbandColour,
            DoesWithout = [DeblurOperation.Id, DenoiseOperation.Id],
        },
        new WorkflowTemplate
        {
            Id = DeepSkyColour,
            Title = "Deep sky, colour camera",
            Summary = "Stacks, crops, takes the gradient out, balances the colour, deblurs, separates the stars, denoises the plate and puts the stars back.",
            Fit = DeepSkyFit,
            Build = BuildDeepSky,
            DoesWithout = [DeblurOperation.Id, DenoiseOperation.Id],
        },
        new WorkflowTemplate
        {
            Id = MonoLrgb,
            Title = "Mono LRGB",
            Summary = "Stacks each filter of a mono camera; the filters are then combined in the workbench.",
            Fit = static facts => MonoRefusal(facts, "Mono LRGB", "L, R, G, B", IsLrgb) ?? new(true, $"Fits: a mono camera, {FilterText(facts)}."),
            Build = BuildStackOnly,
        },
        new WorkflowTemplate
        {
            Id = Narrowband,
            Title = "Narrowband SHO",
            Summary = "Stacks each narrowband filter of a mono camera; the filters are then combined in the workbench.",
            Fit = static facts => MonoRefusal(facts, "Narrowband SHO", "Ha, OIII, SII", IsNarrowband) ?? new(true, $"Fits: a mono camera, {FilterText(facts)}."),
            Build = BuildStackOnly,
        },
        new WorkflowTemplate
        {
            Id = QuickLook,
            Title = "Quick look",
            Summary = "Stacks, crops and brightens it to look at, nothing more: to see what the night gave.",
            Fit = static facts => TooFewLights(facts) ?? new(true, $"Fits anything: stack, crop and brighten {facts.LightCount} lights into a preview. No AI steps."
                + (facts.IsCometFolder ? SmearsText : string.Empty)),
            Build = BuildQuickLook,
        },
        new WorkflowTemplate
        {
            Id = Empty,
            Title = "Empty",
            Summary = "No steps: the capture only, to add them one by one.",
            Fit = static _ => new(true, "Fits any folder: no steps, to add them one by one."),
            Build = BuildEmpty,
        },
    ];

    /// <summary>The workflow of this id (case does not matter), or null.</summary>
    public static WorkflowTemplate? Find(string id) => All.FirstOrDefault(each => string.Equals(each.Id, id, StringComparison.OrdinalIgnoreCase));

    /// <summary>Every workflow with its answer for <paramref name="facts"/>, in the order of <see cref="All"/>; the first that fits is marked best.</summary>
    public static ImmutableArray<WorkflowAnswer> Answer(WorkflowFacts facts)
    {
        ArgumentNullException.ThrowIfNull(facts);
        var fits = All.Select(each => (Template: each, Fit: each.Fit(facts))).ToList();
        var best = fits.FindIndex(static each => each.Fit.Fits);
        return [.. fits.Select((each, index) => new WorkflowAnswer(each.Template, each.Fit, index == best))];
    }

    // Every workflow with steps begins with a stack, and the stack makes no master of a group of fewer lights than its rejection can work on:
    // a workflow offered for three lights stopped at its first step. Null where a group is large enough.
    private static WorkflowFit? TooFewLights(WorkflowFacts facts)
        => facts.LightCount == 0 ? new WorkflowFit(false, "the folder holds no light frames")
            : facts.LightCount < StackCalibration.MinSubGroupFrames
                ? new WorkflowFit(false, $"Needs {StackCalibration.MinSubGroupFrames} or more lights to stack; the folder holds {facts.LightCount}.")
            : (facts.StackedLights ?? facts.LightCount) < StackCalibration.MinSubGroupFrames
                ? new WorkflowFit(false, $"Needs {StackCalibration.MinSubGroupFrames} or more lights that stack together (one target, exposure, filter, gain and temperature); "
                    + $"no group of these {facts.LightCount} lights has that many.")
            : null;

    private static string FilterText(WorkflowFacts facts)
        => facts.Filters.Length switch
        {
            0 => "no filter named",
            1 => $"one filter ({facts.Filters[0]})",
            _ => $"{facts.Filters.Length} filters ({string.Join(", ", facts.Filters)})",
        };

    // The colour camera and filter conditions shared by the two colour workflows; null when they hold.
    private static WorkflowFit? ColourRefusal(WorkflowFacts facts)
        => TooFewLights(facts) is { } few ? few
            : facts.Colour == false ? new WorkflowFit(false, "the camera is mono: this workflow is for a colour camera's frames")
            : facts.Colour is null ? new WorkflowFit(false, "the files do not say whether the camera is colour")
            : facts.Filters.Length > 1 ? new WorkflowFit(false, $"{facts.Filters.Length} filters ({string.Join(", ", facts.Filters)}): this workflow stacks one filter")
            : null;

    // A filter is of a kind by its whole name, as the stacker reads it (Filter.FromName: "L", "Lum", "Red", "Ha", "H-alpha", "OIII"
    // and so on), never by a letter inside it: "H-alpha" holds an l and "L-eXtreme" starts with one, and neither is a luminance filter.
    private static bool IsLrgb(Filter filter) => filter == Filter.Luminance || filter == Filter.Red || filter == Filter.Green || filter == Filter.Blue;

    private static bool IsNarrowband(Filter filter)
        => !filter.IsUnknown && filter.Bandpass != Bandpass.None && filter.Bandpass != Bandpass.Luminance && !IsLrgb(filter);

    // The conditions of the two mono workflows: a mono camera, and at least two filters of the kind the workflow combines; null when they hold.
    private static WorkflowFit? MonoRefusal(WorkflowFacts facts, string title, string wanted, Func<Filter, bool> ofKind)
    {
        if (TooFewLights(facts) is { } few)
        {
            return few;
        }

        if (facts.Colour == true)
        {
            return new WorkflowFit(false, $"Needs a mono camera and {wanted} filters; these frames are colour.");
        }

        if (facts.Filters.Length < 2)
        {
            return new WorkflowFit(false, facts.Filters.Length == 0
                ? $"Needs {wanted} frames; no filter is named in these frames."
                : $"Needs {wanted} frames; these are through one filter ({facts.Filters[0]}).");
        }

        var kinds = facts.Filters.Select(Filter.FromName).Where(ofKind).Select(static filter => filter.Name).Distinct(StringComparer.Ordinal).Count();
        return kinds >= 2
            ? null
            : new WorkflowFit(false, $"Needs {wanted} frames; these are through {string.Join(", ", facts.Filters)}.");
    }

    private static ImmutableArray<ProjectImage> BuildStackOnly(WorkflowFacts facts)
        => [new ProjectImage { Name = BaseName(facts), Path = facts.FramesFolder, Edits = [Edit(CalibrateOperation.Id), Edit(GradeOperation.Id), Edit(StackOperation.Id)] }];

    // "a one-shot colour camera (RGGB)", the pattern only where the files give one.
    private static string CameraText(WorkflowFacts facts)
        => facts.Cfa.Length > 0 ? $"a one-shot colour camera ({facts.Cfa})" : "a one-shot colour camera";

    private const string SmearsText = " Treats the comet as any object, so it smears.";

    // A comet is a comet by the OBJECT card (the designation rule the track request reads) or by a track the folder or the project holds.
    // With no track the workflow still fits: the project's making fetches it (WorkbenchWorkflows.ApplyAsync).
    private static WorkflowFit CometFit(WorkflowFacts facts)
    {
        if (ColourRefusal(facts) is { } refusal)
        {
            return refusal;
        }

        if (!facts.IsCometFolder)
        {
            return new WorkflowFit(false, "Needs a comet: the lights name none"
                + (facts.TargetName.Length > 0 ? $" (OBJECT = {facts.TargetName})" : string.Empty)
                + " and the folder holds no comet track; tianwen comet track writes one.");
        }

        var named = facts.TargetName.Length > 0 ? $" named in the headers (OBJECT = {facts.TargetName})" : string.Empty;
        var tail = " Stacks on the comet; the stars come from the same run, trailed, and are finished on their own.";
        return facts.CometTrack is null
            ? new WorkflowFit(true, $"Fits: {CameraText(facts)}, {FilterText(facts)}, and a comet{named}. The one to choose for this folder. "
                + "No track in the folder: it will be fetched from JPL Horizons when the project is created." + tail)
            : new WorkflowFit(true, $"Fits: {CameraText(facts)}, {FilterText(facts)}, and a comet{named} with its track ({Path.GetFileName(facts.CometTrack)})."
                + (facts.Comet ? " The one to choose for this folder." : string.Empty) + tail);
    }

    private static WorkflowFit DeepSkyFit(WorkflowFacts facts)
        => ColourRefusal(facts) ?? new WorkflowFit(true, $"Fits: {CameraText(facts)}, {FilterText(facts)}."
            + (facts.IsCometFolder ? SmearsText : string.Empty));

    // Before Deep sky in the list, for it fits fewer nights and those better.
    private static WorkflowFit NarrowbandColourFit(WorkflowFacts facts)
        => ColourRefusal(facts) ?? (facts.TwoLines == true
            ? new WorkflowFit(true, $"Fits: {CameraText(facts)}, {FilterText(facts)}, which passes hydrogen (or sulphur) and oxygen and no other light. Hydrogen comes out red to gold, oxygen blue."
                + (facts.IsCometFolder ? SmearsText : string.Empty))
            : new WorkflowFit(false, "Needs a filter that passes hydrogen (or sulphur) and oxygen and no other light; "
                + (facts.Filters.Length == 0 ? "no filter is named in these frames."
                    : facts.TwoLines == false ? $"{facts.Filters[0]} is not one."
                    : $"what {facts.Filters[0]} passes is not known here.")));

    private static string BaseName(WorkflowFacts facts)
    {
        var name = Path.GetFileName(facts.FramesFolder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        return name.Length > 0 ? name : "capture";
    }

    private static ProjectEdit Edit(string operation, JsonObject? settings = null, params string[] inputs)
        => new() { Operation = operation, Settings = settings, Inputs = [.. inputs] };

    // A template's crop cuts off the stacking edges by the coverage scan: a crop with no settings is a rectangle of no size, refused.
    private static ProjectEdit AutoCrop() => Edit(CropOperation.Id, new JsonObject { ["auto"] = true });

    private static ImmutableArray<ProjectImage> BuildEmpty(WorkflowFacts facts)
        => [new ProjectImage { Name = BaseName(facts), Path = facts.FramesFolder }];

    // The mockup's Quick look: Calibrate, Grade, Stack, Crop, Stretch and save (#2285).
    // A stack's masters are named by its run, so nothing can follow it in its own image: the crop is an image of its own that starts
    // from the light master by name, as Deep sky's chain does (one image Stack then Crop was refused at its first run).
    private static ImmutableArray<ProjectImage> BuildQuickLook(WorkflowFacts facts)
    {
        var name = BaseName(facts);
        return
        [
            new ProjectImage { Name = name + "-stack", Path = facts.FramesFolder, Edits = [Edit(CalibrateOperation.Id), Edit(GradeOperation.Id), Edit(StackOperation.Id)] },
            new ProjectImage { Name = name, From = name + "-stack", Result = facts.LightSlug, Edits = [AutoCrop(), Edit(StretchOperation.Id)] },
        ];
    }

    private static ImmutableArray<ProjectImage> BuildDeepSky(WorkflowFacts facts) => BuildColourPlate(facts, [], []);

    // The lines are taken apart where one colour's light adds to another's, in the linear picture, and by its balance; the palette goes onto a stretched one
    // (docs/plans/narrowband-colour.md, ADR-16 and ADR-17).
    private static ImmutableArray<ProjectImage> BuildNarrowbandColour(WorkflowFacts facts)
        => BuildColourPlate(facts,
            // A picture with no balance measured from its stars, as the step before leaves one that cannot be solved, cannot have them told apart, and goes on.
            [Edit(SeparateLinesOperation.Id, new JsonObject { ["optional"] = true })],
            [Edit(StretchOperation.Id), Edit(NormalizeLinesOperation.Id), Edit(PaletteOperation.Id)]);

    // The mockup's order for a colour plate: Stack, Crop, Gradient, White balance, Deblur, Remove stars (splits), Denoise (starless), Add stars (joins).
    // The stars the split gives need no step of their own, so their image has none.
    private static ImmutableArray<ProjectImage> BuildColourPlate(WorkflowFacts facts, ImmutableArray<ProjectEdit> balanced, ImmutableArray<ProjectEdit> finished)
    {
        var name = BaseName(facts);
        var starless = EnhanceChain.StarlessOf(name);
        var stars = EnhanceChain.StarsOf(name);
        return
        [
            new ProjectImage { Name = name + "-stack", Path = facts.FramesFolder, Edits = [Edit(CalibrateOperation.Id), Edit(GradeOperation.Id), Edit(StackOperation.Id)] },
            new ProjectImage
            {
                Name = starless, From = name + "-stack", Result = facts.LightSlug,
                Edits =
                [
                    AutoCrop(),
                    Edit(GradientOperation.Id),
                    // A night through a line-selective filter, or one that cannot be solved, has no balance to take and is still a picture.
                    Edit(WhiteBalanceOperation.Id, new JsonObject { ["optional"] = true }),
                    .. balanced,
                    Edit(DeblurOperation.Id),
                    Edit(RemoveStarsOperation.Id, new JsonObject { ["catalogue"] = "none" }),
                    Edit(DenoiseOperation.Id),
                ],
            },
            new ProjectImage { Name = stars, From = starless, Result = RemoveStarsOperation.Stars },
            new ProjectImage { Name = name, From = starless, Edits = [Edit(AddStarsOperation.Id, null, stars), .. finished] },
        ];
    }

    // One comet run gives the comet master (the slug) and the star layer (slug + "_stars"). The star plate is finished like a deep-sky
    // one (Crop, Gradient, Deblur, Remove stars, Denoise, Add stars); the comet is cropped and its stars removed; Blend puts the
    // starless comet onto the finished stars as the last image (#2568). The second stack, on the stars proper, is still to come.
    private static ImmutableArray<ProjectImage> BuildComet(WorkflowFacts facts)
    {
        var name = BaseName(facts);
        var track = facts.CometTrack ?? string.Empty;
        var starPlate = name + "-stars";
        var starLayer = EnhanceChain.StarsOf(starPlate);
        return
        [
            new ProjectImage { Name = "comet-track", Path = track },
            new ProjectImage { Name = name + "-comet-stack", Path = facts.FramesFolder, Edits = [Edit(CalibrateOperation.Id), Edit(GradeOperation.Id), Edit(CometStackOperation.Id, null, "comet-track")] },
            new ProjectImage
            {
                Name = starPlate, From = name + "-comet-stack", Result = facts.LightSlug + CometStackOperation.StarsEnding,
                Edits =
                [
                    AutoCrop(),
                    Edit(GradientOperation.Id),
                    Edit(DeblurOperation.Id),
                    Edit(RemoveStarsOperation.Id, new JsonObject { ["catalogue"] = "none" }),
                    Edit(DenoiseOperation.Id),
                ],
            },
            new ProjectImage { Name = starLayer, From = starPlate, Result = RemoveStarsOperation.Stars },
            new ProjectImage
            {
                Name = name + "-comet", From = name + "-comet-stack", Result = facts.LightSlug,
                Edits = [AutoCrop(), Edit(RemoveStarsOperation.Id, new JsonObject { ["catalogue"] = "none" })],
            },
            // The stars back on the starless plate, then the starless comet onto the stars, where the two plates' origins on the comet
            // stack's reference frame say it sits (#2568, the mockup's "Blend comet onto the stars").
            // Two joins, each an image of its own, so the tree draws them as the mockup does: Add stars closes the stars branch, Blend
            // closes the workflow after the comet branch.
            new ProjectImage { Name = name + "-stars-back", From = starPlate, Edits = [Edit(AddStarsOperation.Id, null, starLayer)] },
            new ProjectImage { Name = name, From = name + "-stars-back", Edits = [Edit(BlendOperation.Id, null, name + "-comet")] },
        ];
    }
}

/// <summary>A workflow applied to a project, or why it was not.</summary>
/// <param name="Project">The project written, null when refused.</param>
/// <param name="Replaced">How many hand changes to the previous workflow's steps were replaced (<see cref="WorkbenchWorkflows.HandChangesAsync"/>).</param>
/// <param name="Refusal">Why not, in words; null when applied.</param>
/// <param name="Unfetched">The comet's track that could not be fetched, which does not stop the workflow: the project is made with the comet stack refused until a track is at <see cref="ApplyWorkflowResult.TrackFile"/>. Null otherwise.</param>
/// <param name="TrackFile">The comet track the project's comet stack reads, where the workflow is the comet's; null otherwise.</param>
/// <param name="LeftOut">The steps the workflow was written without because nothing on this computer serves them, in words (<see cref="WorkflowSteps.LeftOutWords"/>); null where none was.</param>
public readonly record struct ApplyWorkflowResult(WorkbenchProject? Project, int Replaced, string? Refusal, UnfetchedTrack? Unfetched = null, string? TrackFile = null, string? LeftOut = null);

/// <summary>A comet's track that was not fetched, so the comet stack that reads it is refused until a track is there.</summary>
/// <param name="Why">What happened, with no full stop at its end.</param>
/// <param name="Target">Where the project reads the track.</param>
/// <param name="Command">The command line that writes it there.</param>
public sealed record UnfetchedTrack(string Why, string Target, string Command)
{
    /// <summary>What happened, in one sentence, for a screen with a press of its own that asks again.</summary>
    public string Words => $"The comet's track was not fetched: {Why}.";

    /// <summary>The same for a terminal: what waits for the track, where it belongs and what to type.</summary>
    public string InFull => $"{Words} The project is created, and the comet stack is refused until a track is at {Target}: apply the workflow again to retry, or run {Command}.";
}

/// <summary>What a comet workflow's making may ask the outside (#2576): where the track comes from, and where it says what it is doing.</summary>
public sealed record WorkflowApplyOptions
{
    /// <summary>Asks for the track of a request; null asks JPL Horizons (<see cref="CometTrackFetch.FetchAsync(CometTrackRequest, ILogger, CancellationToken)"/>). A test hands a fake.</summary>
    public Func<CometTrackRequest, CancellationToken, Task<(CometTrack? Track, string? Refusal)>>? FetchTrack { get; init; }

    /// <summary>Takes a line of progress as the making goes (<c>Asking JPL Horizons for the track of 10P ...</c>).</summary>
    public IProgress<string>? Progress { get; init; }

    /// <summary>Takes the lines of the fetch when no <see cref="FetchTrack"/> is given.</summary>
    public ILogger? Logger { get; init; }

    /// <summary>
    /// The project whose steps the workflow is to replace, as the person was shown it. Where the project's steps are others by the time the
    /// workflow is written (a setting or a step changed while a comet's track was asked for), nothing is written and the refusal says so: a
    /// change made by hand is never replaced unseen. Null replaces whatever is there.
    /// </summary>
    public WorkbenchProject? Shown { get; init; }
}

/// <summary>A step added or removed, or why not.</summary>
/// <param name="Project">The project written, null when refused.</param>
/// <param name="Refusal">Why not, in words; null when done.</param>
public readonly record struct StepChangeResult(WorkbenchProject? Project, string? Refusal);

/// <summary>What a row of the project's tree is.</summary>
public enum WorkflowRowKind
{
    /// <summary>A file the steps take and that has no steps of its own (the comet track).</summary>
    Source,

    /// <summary>An image that has no step yet.</summary>
    Image,

    /// <summary>A step.</summary>
    Step,

    /// <summary>A step that gives more than one result which an image goes on from (remove stars): its branches follow, indented.</summary>
    Split,

    /// <summary>A step that takes another image of the project (add stars): the branches come back out into it.</summary>
    Join,

    /// <summary>The heading of one branch of a step that gives the run's results to several images (the comet, the stars): not a step, it has no edit.</summary>
    Branch,
}

/// <summary>One row of the project's tree.</summary>
/// <param name="Kind">What the row is.</param>
/// <param name="Depth">How far in it is drawn: 0 is the trunk, a split's branches are one deeper, a join is back out.</param>
/// <param name="Image">The image it belongs to.</param>
/// <param name="EditIndex">The edit's index in that image; -1 for a source or an image with no step.</param>
/// <param name="Label">The row's words: the step's title, or the image's name.</param>
/// <param name="Detail">Anything beside it: what a join takes, the result a branch starts from; empty otherwise.</param>
/// <param name="Note">What the step makes, as the workflow preview words it: <c>master "night"</c>, <c>comet master</c>, <c>splits</c>, <c>starless</c>, <c>starless comet</c>, <c>joins</c>; empty for a step that only changes what it is given.</param>
public sealed record WorkflowRow(WorkflowRowKind Kind, int Depth, string Image, int EditIndex, string Label, string Detail, string Note = "");

/// <summary>
/// The steps of a project as a workflow: applying a built-in one, adding and removing a step, counting hand changes, and the
/// tree the screen draws (#2553). Every host (the processing app and the <c>workbench workflows|apply</c> verbs) calls these
/// and shows what they answer.
/// </summary>
public static class WorkbenchWorkflows
{
    /// <summary>
    /// The edits of the images as a list of lines, one per edit, naming the image, the operation, its settings (leaving the
    /// reassignments out, which are the capture's and not the steps'), its switch and its inputs; never what a run stamped on it.
    /// </summary>
    internal static ImmutableArray<string> SignatureOf(ImmutableArray<ProjectImage> images)
        => [.. images.SelectMany(image => image.Edits.Select((edit, index) =>
        {
            var settings = edit.Settings is null ? new JsonObject() : (JsonObject)edit.Settings.DeepClone();
            settings.Remove("reassign");
            return string.Create(CultureInfo.InvariantCulture,
                $"{image.Name}|{image.Path}|{image.From}|{image.Result}|{index}|{edit.Operation}|{settings.ToJsonString()}|{edit.Enabled}|{string.Join(",", edit.Inputs)}");
        })).Order(StringComparer.Ordinal)];

    /// <summary>A line of <see cref="SignatureOf"/> with the image's path as <paramref name="placed"/> gives it.</summary>
    internal static string WithPath(string line, Func<string, string> placed)
    {
        var parts = line.Split('|', 7);
        if (parts.Length < 7)
        {
            return line;
        }

        parts[1] = placed(parts[1]);
        return string.Join('|', parts);
    }

    /// <summary>
    /// How many steps of <paramref name="project"/> differ from the workflow it was made from: a step added, removed or changed counts
    /// one, wherever in its image it is (the steps after it moving up or down are not changes of their own). In a project that records no
    /// workflow every step is the person's, so each one counts.
    /// </summary>
    public static int HandChanges(WorkbenchProject project)
    {
        ArgumentNullException.ThrowIfNull(project);
        var now = StepsByImage(SignatureOf(project.Images));
        if (project.Workflow is null)
        {
            return now.Values.Sum(static steps => steps.Count);
        }

        var made = StepsByImage(project.WorkflowOrigin);
        var changes = 0;
        foreach (var image in now.Keys.Union(made.Keys))
        {
            changes += Distance(made.GetValueOrDefault(image) ?? [], now.GetValueOrDefault(image) ?? []);
        }

        return changes;
    }

    // One step of a signature line without its index: Operation is the operation's id, Whole the rest of the line that says the step.
    private readonly record struct SignedStep(string Operation, string Whole);

    // The signature lines (SignatureOf) grouped by image, each image's steps in their order. The image's four fields lead and the
    // index and operation follow them; the settings (JSON, which may hold a '|') sit between the operation and the last two fields.
    private static Dictionary<string, List<SignedStep>> StepsByImage(ImmutableArray<string> lines)
    {
        var parsed = new List<(string Image, int Index, SignedStep Step)>();
        foreach (var line in lines.IsDefault ? [] : lines)
        {
            var head = line.Split('|', 7);
            if (head.Length < 7 || !int.TryParse(head[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out var index))
            {
                continue;
            }

            var image = string.Join('|', head[0], head[1], head[2], head[3]);
            parsed.Add((image, index, new SignedStep(head[5], head[5] + "|" + head[6])));
        }

        return parsed.GroupBy(static each => each.Image, StringComparer.Ordinal)
            .ToDictionary(static group => group.Key, static group => group.OrderBy(static each => each.Index).Select(static each => each.Step).ToList(), StringComparer.Ordinal);
    }

    // The fewest steps added, removed or changed that turn one image's steps into the other's: a step of the same operation with other
    // settings is one change, a step of another operation in its place is one removed and one added.
    private static int Distance(List<SignedStep> made, List<SignedStep> now)
    {
        var row = new int[now.Count + 1];
        for (var j = 0; j <= now.Count; j++)
        {
            row[j] = j;
        }

        for (var i = 1; i <= made.Count; i++)
        {
            var diagonal = row[0];
            row[0] = i;
            for (var j = 1; j <= now.Count; j++)
            {
                var above = row[j];
                var replace = made[i - 1].Whole == now[j - 1].Whole ? 0 : made[i - 1].Operation == now[j - 1].Operation ? 1 : 2;
                row[j] = Math.Min(Math.Min(above + 1, row[j - 1] + 1), diagonal + replace);
                diagonal = above;
            }
        }

        return row[now.Count];
    }

    /// <summary>The hand changes of the project in the capture's workdir (<see cref="HandChanges"/>); 0 where there is no project.</summary>
    /// <remarks>A project of no workflow with steps counts each of them, so a switch asks before replacing them.</remarks>
    public static async Task<int> HandChangesAsync(string framesFolder, CancellationToken cancellationToken = default)
    {
        var (project, _) = await WorkbenchProjectFile.ReadAsync(WorkbenchProjects.WorkdirOf(framesFolder), cancellationToken);
        return project is null ? 0 : HandChanges(project);
    }

    /// <summary>
    /// Writes the workflow <paramref name="workflowId"/> for <paramref name="facts"/> into the project in the capture's workdir (made
    /// when there is none): its images and edits replace the project's, its name and what it wrote are recorded so a later switch can tell
    /// whether the steps were changed by hand, and the person's reassignments of frames are kept. The step store is not touched: a step whose
    /// settings and inputs are the same finds its result by its key. A workflow that does not fit is applied all the same: the screen shows
    /// the reason and the person chooses. A step the workflow can do without, and nothing in <paramref name="catalog"/> serves, is left out
    /// (<see cref="WorkflowTemplate.StepsFor"/>), and <see cref="ApplyWorkflowResult.LeftOut"/> says so.
    /// </summary>
    public static Task<ApplyWorkflowResult> ApplyAsync(string framesFolder, string workflowId, WorkflowFacts facts, OperationCatalog catalog,
        CancellationToken cancellationToken = default)
        => ApplyAsync(framesFolder, workflowId, facts, catalog, options: null, cancellationToken);

    /// <summary>
    /// As <see cref="ApplyAsync(string, string, WorkflowFacts, OperationCatalog, CancellationToken)"/>, and where the workflow is the comet's with no track in the
    /// folder or the project, the track is fetched first (<see cref="CometTrackFetch"/>, the routine of <c>tianwen comet track</c>) and written
    /// into the project's folder, never the capture's: the frames are read, never written. The track is then an original of the stack step, read by
    /// its bytes, so the step itself never asks the network (#2489). A track that cannot be fetched (offline, Horizons refuses, a site the frames
    /// do not give) does not stop the project: it is made with the comet stack's track at the place the file will be, which refuses in place until a
    /// track is there, and <see cref="ApplyWorkflowResult.Unfetched"/> says what happened and what to do.
    /// </summary>
    public static async Task<ApplyWorkflowResult> ApplyAsync(string framesFolder, string workflowId, WorkflowFacts facts, OperationCatalog catalog,
        WorkflowApplyOptions? options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(facts);
        ArgumentNullException.ThrowIfNull(catalog);
        var frames = Path.GetFullPath(framesFolder);
        if (BuiltInWorkflows.Find(workflowId) is not { } template)
        {
            return new(null, 0, $"there is no workflow '{workflowId}': say one of {string.Join(", ", BuiltInWorkflows.All.Select(static each => each.Id))}");
        }

        if (!Directory.Exists(frames))
        {
            return new(null, 0, $"the capture folder {frames} does not exist");
        }

        var workdir = WorkbenchProjects.WorkdirOf(frames);
        var reassigned = await WorkbenchProjects.ReassignmentsAsync(frames, cancellationToken);
        UnfetchedTrack? unfetched = null;
        string? trackFile = null;
        facts = facts with { FramesFolder = frames };
        if (template.Id == BuiltInWorkflows.CometColour)
        {
            (facts, unfetched) = await EnsureCometTrackAsync(frames, workdir, facts, options, cancellationToken);
            trackFile = facts.CometTrack;
        }

        var steps = template.StepsFor(facts, catalog);
        // The capture and its track are named from the workdir, so the folder can be moved, renamed or copied with its project.
        ImmutableArray<ProjectImage> images = [.. steps.Images.Select(image => image with { Path = WorkbenchProjects.PathFor(workdir, image.Path) })];
        if (!reassigned.IsDefaultOrEmpty)
        {
            images = [.. images.Select(image => image with
            {
                Edits = [.. image.Edits.Select(edit =>
                {
                    if (!WorkbenchProjects.IsStackEditOf(image, edit, frames))
                    {
                        return edit;
                    }

                    var settings = edit.Settings is null ? new JsonObject() : (JsonObject)edit.Settings.DeepClone();
                    settings["reassign"] = JsonSerializer.SerializeToNode(reassigned, OperationSettingsJsonContext.Default.ImmutableArrayFrameReassignment);
                    return edit with { Settings = settings };
                })],
            })];
        }

        var origin = SignatureOf(images);
        var replaced = 0;
        WorkbenchProject? written = null;
        Directory.CreateDirectory(workdir);
        var path = WorkbenchProjectFile.PathIn(workdir);
        if (File.Exists(path))
        {
            string? outdated = null;
            var ok = await WorkbenchProjectFile.UpdateAsync(workdir, current =>
            {
                if (current is null)
                {
                    return null;
                }

                if (options?.Shown is { } shown && !SignatureOf(current.Images).SequenceEqual(SignatureOf(shown.Images), StringComparer.Ordinal))
                {
                    outdated = "the steps have changed since they were shown here, so nothing was done. Look at them again and repeat it";
                    return null;
                }

                replaced = HandChanges(current);
                written = current with { Images = images, Workflow = template.Id, WorkflowOrigin = origin };
                return written;
            }, cancellationToken);
            return ok && written is not null ? new(written, replaced, null, unfetched, trackFile, steps.LeftOutWords) : new(null, 0, outdated ?? $"{path} cannot be read");
        }

        written = new WorkbenchProject { Images = images, Workflow = template.Id, WorkflowOrigin = origin };
        await WorkbenchProjectFile.WriteAsync(workdir, written, cancellationToken);
        return new(written, 0, null, unfetched, trackFile, steps.LeftOutWords);
    }

    /// <summary>The comet track's file name in the project's folder: <c>10P_Tempel_2.track.json</c>.</summary>
    internal static string TrackFileNameFor(string objectName)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var name = new string([.. objectName.Trim().Select(c => invalid.Contains(c) || char.IsWhiteSpace(c) || c == '/' ? '_' : c)]).Trim('_');
        return (name.Length > 0 ? name : "comet") + ".track.json";
    }

    // The comet workflow's track: the one the folder or the project holds, else one fetched into the project's folder. Where it is not fetched the
    // track path points at where the file will be, so the comet stack refuses in place.
    private static async Task<(WorkflowFacts Facts, UnfetchedTrack? Unfetched)> EnsureCometTrackAsync(string frames, string workdir, WorkflowFacts facts,
        WorkflowApplyOptions? options, CancellationToken cancellationToken)
    {
        if (facts.CometTrack is not null)
        {
            return (facts, null);
        }

        var target = Path.Combine(workdir, TrackFileNameFor(facts.TargetName));
        return (facts with { CometTrack = target }, await FetchTrackAsync(frames, target, facts, options, cancellationToken));
    }

    /// <summary>
    /// Asks for the track of the comet in <paramref name="framesFolder"/> and writes it to <paramref name="target"/>, where a project's comet
    /// stack reads it; asks nothing where a track is there already. The project is not touched: this is also how a track that could not be
    /// fetched when the workflow was applied is asked for again, with the steps as the person has changed them since. Never throws for what a
    /// fetch can meet (offline, refused, a site the frames do not give): the answer says it, and is null once the track is there.
    /// </summary>
    public static async Task<UnfetchedTrack?> FetchTrackAsync(string framesFolder, string target, WorkflowFacts facts, WorkflowApplyOptions? options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(facts);
        if (File.Exists(target) && CometTrack.TryRead(target, out _, out _))
        {
            return null;
        }

        var frames = Path.GetFullPath(framesFolder);
        var progress = options?.Progress;
        UnfetchedTrack Missing(string why) => new(why.TrimEnd('.', ' '), target, $"tianwen comet track \"{frames}\" --output \"{target}\"");
        try
        {
            progress?.Report("Reading the lights' times and site from their headers");
            var (request, _, refusal) = await CometTrackFetch.RequestForAsync(frames, facts.Comet ? facts.TargetName : null, cancellationToken);
            if (refusal is not null)
            {
                return Missing(refusal);
            }

            progress?.Report($"Asking JPL Horizons for the track of {request.Designation}");
            var (track, unanswered) = options?.FetchTrack is { } fetch
                ? await fetch(request, cancellationToken)
                : await CometTrackFetch.FetchAsync(request, options?.Logger ?? NullLogger.Instance, cancellationToken);
            if (track is null)
            {
                return Missing(unanswered ?? $"Horizons gave no track of {request.Designation}");
            }

            if (Path.GetDirectoryName(target) is { Length: > 0 } folder)
            {
                Directory.CreateDirectory(folder);
            }

            progress?.Report($"Writing the track of {request.Designation} ({track.Samples.Length} positions)");
            await track.WriteAsync(target, cancellationToken);
            return null;
        }
        catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or IOException or UnauthorizedAccessException or TimeoutException
            || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            // A request timeout is not a cancellation: only the caller's own token ends the making.
            return Missing(ex.Message);
        }
    }

    /// <summary>
    /// Adds a step of the operation <paramref name="operationId"/> at its defaults to the image <paramref name="shown"/> of the project in
    /// <paramref name="projectFolder"/>, after the edit at index <paramref name="afterIndex"/> (-1 puts it first). Refused in words: no project, no such image,
    /// an index the image does not have, an operation the catalogue does not have, and one that takes images the step does not name
    /// (<paramref name="inputs"/> names them, one for each of the operation's required extra inputs).
    /// </summary>
    /// <remarks>
    /// This and the changes below take the image as the caller read it, not its name alone: a step is asked for by its number, and a number
    /// means the step the person saw only while the image has the steps they saw. Where it has others now (a second press before the list was
    /// read again, another program), nothing is changed and the refusal says so (<see cref="ChangeAsync"/>).
    /// </remarks>
    public static async Task<StepChangeResult> AddStepAsync(string projectFolder, OperationCatalog catalog, ProjectImage shown, int afterIndex, string operationId,
        IReadOnlyList<string>? inputs = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        if (!catalog.TryGet(operationId, out var operation))
        {
            return new(null, $"there is no operation '{operationId}'");
        }

        var needed = operation.Description.ExtraInputs.Where(static role => !role.Optional).ToList();
        inputs ??= [];
        if (inputs.Count < needed.Count)
        {
            return new(null, $"'{operationId}' takes {needed.Count} other image(s): {string.Join(", ", needed.Select(static role => role.Name))}");
        }

        return await ChangeAsync(projectFolder, shown, (image, project) =>
        {
            if (afterIndex < -1 || afterIndex >= image.Edits.Length)
            {
                return ($"{image.Name} has {image.Edits.Length} step(s): there is no step {afterIndex} to add after", null);
            }

            if (inputs.FirstOrDefault(each => project.Images.All(other => other.Name != each)) is { } missing)
            {
                return ($"the project has no image named {missing}", null);
            }

            // A step starts as its operation says a new one does (a crop by the coverage scan), else at the defaults.
            var settings = operation.Description.NewStepSettings is { } json ? JsonNode.Parse(json) as JsonObject : null;
            var edit = new ProjectEdit { Operation = operationId, Settings = settings, Inputs = [.. inputs] };
            return (null, image with { Edits = [.. image.Edits.Take(afterIndex + 1), edit, .. image.Edits.Skip(afterIndex + 1)] });
        }, cancellationToken);
    }

    /// <summary>
    /// Removes the edit at <paramref name="editIndex"/> from the image <paramref name="shown"/> of the project in <paramref name="projectFolder"/>.
    /// Refused in words: no project, no such image or step, and a step another image's steps start from (a split's result the branches take).
    /// </summary>
    public static Task<StepChangeResult> RemoveStepAsync(string projectFolder, OperationCatalog catalog, ProjectImage shown, int editIndex, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        return ChangeAsync(projectFolder, shown, (image, project) =>
        {
            if (editIndex < 0 || editIndex >= image.Edits.Length)
            {
                return ($"{image.Name} has {image.Edits.Length} step(s): there is no step {editIndex}", null);
            }

            var edit = image.Edits[editIndex];
            var gives = catalog.TryGet(edit.Operation, out var operation) ? operation.Description : null;
            if (gives is not null && (gives.NamedByRun || !gives.ExtraResults.IsDefaultOrEmpty)
                && project.Images.FirstOrDefault(other => other.From == image.Name && other.Result is { Length: > 0 }) is { } branch)
            {
                return ($"the image {branch.Name} starts from a result of {edit.Operation}: remove {branch.Name} first", null);
            }

            return (null, image with { Edits = [.. image.Edits.Where((_, index) => index != editIndex)] });
        }, cancellationToken);
    }

    /// <summary>
    /// Writes one setting of the edit at <paramref name="editIndex"/> of the image <paramref name="shown"/> into the project in
    /// <paramref name="projectFolder"/>: the value joins the settings already there, and the result must read as the operation's settings
    /// (<see cref="IOperation.TryReadSettings"/>), or nothing is written and the refusal is said in words. A null <paramref name="value"/> leaves
    /// the setting out (its own value). The step's key changes with the settings, so the runner then answers it as not made.
    /// </summary>
    public static Task<StepChangeResult> SetStepSettingAsync(string projectFolder, OperationCatalog catalog, ProjectImage shown, int editIndex, string setting,
        JsonNode? value, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        return ChangeAsync(projectFolder, shown, (image, project) =>
        {
            if (editIndex < 0 || editIndex >= image.Edits.Length)
            {
                return ($"{image.Name} has {image.Edits.Length} step(s): there is no step {editIndex}", null);
            }

            var (refusal, changed) = WithSettings(catalog, image.Edits[editIndex], [(setting, value)]);
            return changed is null
                ? (refusal, null)
                : (null, image with { Edits = [.. image.Edits.Select((each, index) => index == editIndex ? changed : each)] });
        }, cancellationToken);
    }

    /// <summary>
    /// <paramref name="edit"/> with <paramref name="values"/> written into its settings, each joining the settings already there (a null value
    /// leaves its setting out), or the refusal in words: an operation not in the catalog, a setting it does not have, or settings that do not
    /// read as the operation's (<see cref="IOperation.TryReadSettings"/>). Nothing is written: the caller writes the project once.
    /// </summary>
    internal static (string? Refusal, ProjectEdit? Edit) WithSettings(OperationCatalog catalog, ProjectEdit edit, IReadOnlyList<(string Setting, JsonNode? Value)> values)
    {
        if (!catalog.TryGet(edit.Operation, out var operation))
        {
            return ($"there is no operation '{edit.Operation}'", null);
        }

        var settings = edit.Settings?.DeepClone() as JsonObject ?? [];
        foreach (var (setting, value) in values)
        {
            if (!OperationSettingsForm.Describe(operation).Any(field => string.Equals(field.Name, setting, StringComparison.Ordinal)))
            {
                return ($"'{edit.Operation}' has no setting '{setting}'", null);
            }

            // A null value leaves the setting out (its default), so the project file and HandChanges see one form of it.
            if (value is null)
            {
                settings.Remove(setting);
            }
            else
            {
                settings[setting] = value.DeepClone();
            }
        }

        return operation.TryReadSettings(settings.ToJsonString(), out _, out var refusal)
            ? (null, edit with { Settings = settings })
            : (refusal, null);
    }

    /// <summary>
    /// Changes the project in <paramref name="projectFolder"/> as one write: <paramref name="change"/> is handed the project as it is on disk
    /// and answers it changed, or a refusal in words, in which case nothing is written.
    /// </summary>
    internal static async Task<StepChangeResult> ChangeProjectAsync(string projectFolder,
        Func<WorkbenchProject, (string? Refusal, WorkbenchProject? Project)> change, CancellationToken cancellationToken)
    {
        var path = WorkbenchProjectFile.PathIn(projectFolder);
        if (!File.Exists(path))
        {
            return new(null, $"{projectFolder} holds no {WorkbenchProjectFile.FileName}");
        }

        string? refusal = null;
        WorkbenchProject? written = null;
        var ok = await WorkbenchProjectFile.UpdateAsync(projectFolder, current =>
        {
            if (current is null)
            {
                refusal = $"{path} cannot be read";
                return null;
            }

            (refusal, written) = change(current);
            return written;
        }, cancellationToken);
        return ok && written is not null ? new(written, null) : new(null, refusal ?? "the project was not written");
    }

    /// <summary>
    /// Switches the edit at <paramref name="editIndex"/> on or off. An edit that is off is passed over: the edit after it takes what the edit
    /// before it made, and switching it on again finds its earlier result in the store.
    /// </summary>
    public static Task<StepChangeResult> SetStepEnabledAsync(string projectFolder, ProjectImage shown, int editIndex, bool enabled,
        CancellationToken cancellationToken = default)
        => ChangeAsync(projectFolder, shown, (image, _) =>
        {
            if (editIndex < 0 || editIndex >= image.Edits.Length)
            {
                return ($"{image.Name} has {image.Edits.Length} step(s): there is no step {editIndex}", null);
            }

            return (null, image with { Edits = [.. image.Edits.Select((each, index) => index == editIndex ? each with { Enabled = enabled } : each)] });
        }, cancellationToken);

    /// <summary>The image has the steps <paramref name="shown"/> had: the same operations on the same images, in the same order. A setting or a
    /// switch changed since leaves each number meaning the step it meant, so two quick changes to one step both land.</summary>
    internal static bool HasTheStepsOf(ProjectImage image, ProjectImage shown)
        => image.Edits.Length == shown.Edits.Length
            && image.Edits.Zip(shown.Edits).All(static pair => string.Equals(pair.First.Operation, pair.Second.Operation, StringComparison.Ordinal)
                && pair.First.Inputs.SequenceEqual(pair.Second.Inputs, StringComparer.Ordinal));

    private static async Task<StepChangeResult> ChangeAsync(string projectFolder, ProjectImage shown,
        Func<ProjectImage, WorkbenchProject, (string? Refusal, ProjectImage? Image)> change, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(shown);
        var imageName = shown.Name;
        var path = WorkbenchProjectFile.PathIn(projectFolder);
        if (!File.Exists(path))
        {
            return new(null, $"{projectFolder} holds no {WorkbenchProjectFile.FileName}");
        }

        string? refusal = null;
        WorkbenchProject? written = null;
        var ok = await WorkbenchProjectFile.UpdateAsync(projectFolder, current =>
        {
            if (current is null)
            {
                refusal = $"{path} cannot be read";
                return null;
            }

            if (current.Images.FirstOrDefault(each => each.Name == imageName) is not { } image)
            {
                refusal = $"the project has no image named {imageName}";
                return null;
            }

            if (!HasTheStepsOf(image, shown))
            {
                refusal = $"the steps of {imageName} have changed since they were shown here, so nothing was done. Look at them again and repeat it";
                return null;
            }

            var (why, changed) = change(image, current);
            if (changed is null)
            {
                refusal = why;
                return null;
            }

            written = current with { Images = [.. current.Images.Select(each => each.Name == imageName ? changed : each)] };
            return written;
        }, cancellationToken);
        return ok && written is not null ? new(written, null) : new(null, refusal ?? "the project was not written");
    }

    /// <summary>
    /// The project's steps as a tree for the screen to draw, worked out from the images' starts and the edits' inputs. An image that starts
    /// from another image's named result is a <b>branch</b>: drawn one deeper, right after the step that gave the result (a split). An image
    /// that goes on from another's end continues it. A step that takes another image is a <b>join</b>; where it takes a sibling branch it is
    /// drawn back out, one level up from the branch it continues. With <paramref name="branchHeadings"/> (the workflow preview) each branch of a
    /// step that gives the run's results to several images is named in a <see cref="WorkflowRowKind.Branch"/> row and its steps hang one deeper.
    /// </summary>
    public static ImmutableArray<WorkflowRow> Tree(WorkbenchProject project, OperationCatalog? catalog = null, bool branchHeadings = false)
    {
        ArgumentNullException.ThrowIfNull(project);
        var rows = new List<WorkflowRow>();
        var byName = project.Images.ToDictionary(static image => image.Name, StringComparer.Ordinal);
        var referenced = project.Images.SelectMany(static image => image.Edits.SelectMany(static edit => edit.Inputs)).ToHashSet(StringComparer.Ordinal);

        string Title(string id) => catalog is not null && catalog.TryGet(id, out var op) ? op.Description.Title : id;

        // A continuation that joins a sibling branch waits until the split those branches hang from has drawn all of them, so a join is
        // drawn after everything it takes, as the mockup draws Blend after the comet's branch (#2568): the split's image, the image and its depth.
        var heldJoins = new List<(string Split, ProjectImage Image, int Depth)>();

        // The branch an image hangs from (its parent image) and the depth it is drawn at.
        int Walk(ProjectImage image, int depth, string? branchParent)
        {
            if (image.Edits.IsEmpty)
            {
                rows.Add(new WorkflowRow(image.Path.Length > 0 && referenced.Contains(image.Name) ? WorkflowRowKind.Source : WorkflowRowKind.Image, depth, image.Name, -1, image.Name,
                    image.Result is { Length: > 0 } r ? "from " + r : string.Empty));
            }

            // The steps after a split go on with the plate it leaves (the starless one), so they are drawn one deeper, as the mockups draw
            // Denoise under Remove stars; a join that takes the split's other result comes back out to the split's own depth.
            var stepDepth = depth;
            for (var i = 0; i < image.Edits.Length; i++)
            {
                var edit = image.Edits[i];
                var branches = project.Images.Where(other => other.From == image.Name && other.Result is { Length: > 0 } && GivenBy(image, i, other.Result, catalog)).ToList();
                // A split: the step gives results that more than one image goes on from, or an extra result (the stars). A stack that
                // gives one group's result to the one image after it is not a split, only a step.
                var split = branches.Count >= 2 || (branches.Count == 1 && GivesExtra(edit, branches[0].Result, catalog));
                var kind = split ? WorkflowRowKind.Split : edit.Inputs.Length > 0 ? WorkflowRowKind.Join : WorkflowRowKind.Step;
                var joinsOut = edit.Inputs.Length > 0 && branchParent is not null
                    && edit.Inputs.Any(input => byName.TryGetValue(input, out var sibling) && sibling.From is not null && BranchParentOf(sibling, byName) == branchParent);
                var rowDepth = joinsOut ? Math.Max(0, stepDepth - 1) : stepDepth;
                rows.Add(new WorkflowRow(kind, rowDepth, image.Name, i, Title(edit.Operation), edit.Inputs.Length > 0 ? "takes " + string.Join(", ", edit.Inputs) : string.Empty,
                    NoteOf(image, i, kind)));
                // A split's branches hang one deeper. The one image that goes on from a step's named result (a stack's master) is that
                // master's steps, drawn one in under the step that made it, as the mockups draw Crop under Stack.
                // A step that gives the run's results to two or more images (a comet stack: the comet and the stars) names each branch in a
                // row of its own, so the steps under it have a parent in the preview, as the mockup's "Stack on the comet" is for its Crop.
                var named = branchHeadings && split && branches.Count >= 2;
                foreach (var branch in branches)
                {
                    if (named)
                    {
                        rows.Add(new WorkflowRow(WorkflowRowKind.Branch, rowDepth + 1, branch.Name, -1, BranchTitle(branch.Name), string.Empty));
                    }

                    Walk(branch, rowDepth + (named ? 2 : 1), split ? image.Name : branchParent);
                }

                // Every branch of this split is drawn: a join held for it comes now, after all of them.
                if (split && heldJoins.FindAll(held => held.Split == image.Name) is { Count: > 0 } ready)
                {
                    heldJoins.RemoveAll(held => held.Split == image.Name);
                    foreach (var (_, join, joinDepth) in ready)
                    {
                        Walk(join, joinDepth, null);
                    }
                }

                if (split)
                {
                    stepDepth = rowDepth + 1;
                }
            }

            foreach (var next in project.Images.Where(other => other.From == image.Name && other.Result is not { Length: > 0 }))
            {
                // A continuation of a branch that takes a sibling branch comes back out; otherwise it stays where its parent is.
                var comesOut = next.Edits.Any(edit => edit.Inputs.Any(input => byName.TryGetValue(input, out var sibling) && sibling.From is not null && branchParent is not null
                    && BranchParentOf(sibling, byName) == branchParent));
                if (comesOut && branchParent is { } owner)
                {
                    heldJoins.Add((owner, next, Math.Max(0, depth - 1)));
                    continue;
                }

                Walk(next, depth, branchParent);
            }

            return depth;
        }

        foreach (var root in project.Images.Where(static image => image.From is null))
        {
            Walk(root, 0, null);
        }

        return [.. rows];
    }

    // A branch's heading: the last word of its image's name ("night-comet" is "Comet"), the whole name where it has none.
    private static string BranchTitle(string imageName)
    {
        var word = imageName[(imageName.LastIndexOf('-') + 1)..];
        return word.Length == 0 ? imageName : char.ToUpperInvariant(word[0]) + word[1..];
    }

    // What a step makes, from the step and the names of its image: a stack's master, a comet stack's comet master, the starless plate a split leaves
    // (the step after it carries on with it), the starless comet of a remove stars no branch goes on from, and what a split and a join do.
    private static string NoteOf(ProjectImage image, int index, WorkflowRowKind kind)
    {
        var operation = image.Edits[index].Operation;
        return operation switch
        {
            StackOperation.Id => $"master \"{(image.Name.EndsWith("-stack", StringComparison.Ordinal) ? image.Name[..^"-stack".Length] : image.Name)}\"",
            CometStackOperation.Id => "comet master",
            _ when kind == WorkflowRowKind.Split => "splits",
            _ when kind == WorkflowRowKind.Join => "joins",
            RemoveStarsOperation.Id => image.Name.EndsWith("-comet", StringComparison.Ordinal) ? "starless comet" : "starless",
            _ when index > 0 && image.Edits[index - 1].Operation == RemoveStarsOperation.Id && !image.Name.EndsWith("-comet", StringComparison.Ordinal) => "starless",
            _ => string.Empty,
        };
    }

    // The image a branch image hangs from, following continuations back to the one that starts from a named result; null for a root.
    private static string? BranchParentOf(ProjectImage image, Dictionary<string, ProjectImage> byName)
    {
        for (var guard = 0; guard < 64 && image.From is { } from; guard++)
        {
            if (image.Result is { Length: > 0 })
            {
                return from;
            }

            if (!byName.TryGetValue(from, out var parent))
            {
                return null;
            }

            image = parent;
        }

        return null;
    }

    private static bool GivesExtra(ProjectEdit edit, string? result, OperationCatalog? catalog)
        => catalog is not null && catalog.TryGet(edit.Operation, out var op)
            && op.Description.ExtraResults.Any(role => string.Equals(role.Name, result, StringComparison.Ordinal));

    // Whether edit index of the image is the step that gives the named result: the named-by-run or multi-result step the branch starts from.
    // Without a catalogue, the last edit does.
    private static bool GivenBy(ProjectImage image, int index, string result, OperationCatalog? catalog)
    {
        if (catalog is null)
        {
            return index == image.Edits.Length - 1;
        }

        for (var i = image.Edits.Length - 1; i >= 0; i--)
        {
            if (catalog.TryGet(image.Edits[i].Operation, out var op)
                && (op.Description.NamedByRun || op.Description.ExtraResults.Any(role => string.Equals(role.Name, result, StringComparison.Ordinal))))
            {
                return i == index;
            }
        }

        return index == image.Edits.Length - 1;
    }
}
