using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Numerics;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using TianWen.Lib.Astrometry.Catalogs;
using TianWen.Lib.Astrometry.Comets;
using TianWen.Lib.Imaging.Enhancement;
using TianWen.Lib.Imaging.Stacking;

namespace TianWen.Lib.Imaging.Workbench;

// Every settings property is settable and carries its default (see OperationSettings.cs).

/// <summary>
/// The settings of <see cref="CometStackOperation"/>: the stack's own (<see cref="StackSettings"/>), and the comet run's
/// options of <c>tianwen stack</c>, each with the option's default.
/// </summary>
public sealed record CometStackSettings : StackSettings
{
    // The record the verb's options default to, so a default is said once.
    private static readonly StackingOptions CometDefaults = new(string.Empty, string.Empty);

    /// <summary>The comet's motion across the reference frame's pixel grid, in pixels an hour along x (with
    /// <see cref="RateY"/>, <c>--comet-rate dx,dy</c>). Left out, the comet's track (an image the step takes) places
    /// it. A rate carries no position, so a step with one makes no star layer and no composite.</summary>
    public float? RateX { get; set; }

    /// <summary>The rate along y, given with <see cref="RateX"/> or not at all.</summary>
    public float? RateY { get; set; }

    /// <summary>Write the star layer beside the comet master: the same frames registered on the stars, the body taken
    /// out of each (off: <c>--no-star-layer</c>).</summary>
    public bool StarLayer { get; set; } = CometDefaults.CometStarLayer;

    /// <summary>Write the composite: the star layer with the body added back once, where the body was subtracted
    /// (off: <c>--no-composite</c>).</summary>
    public bool Composite { get; set; } = CometDefaults.CometComposite;

    /// <summary>The radius taken out of the star layer around the body, in arcseconds, where no star remover serves to
    /// subtract it (<c>--comet-mask-arcsec</c>).</summary>
    public float MaskArcsec { get; set; } = CometDefaults.CometMaskArcsec;

    /// <summary>Remove the stars from every frame after registration and before integration, so the comet master is the
    /// comet layer with no star trails in it (<c>--remove-stars</c>). Needs a star remover that serves.</summary>
    public bool RemoveStars { get; set; } = CometDefaults.RemoveStarsPerFrame;

    /// <summary>How a Bayer frame is shaped for the star remover where <see cref="RemoveStars"/> is on
    /// (<c>--star-removal-mode</c>): whole as a mosaic, which keeps the coma, or split into its photosite planes.</summary>
    public StarRemovalMode StarRemovalMode { get; set; } = CometDefaults.StarRemovalMode;

    /// <summary>Take the white balance of the master the run follows (<c>--inherit-wb</c>), so two layers meant to be
    /// put together share one; a starless layer has no stars to solve its own on. Only a followed master that states a
    /// balance gives one: an original the stack verb wrote with a picture or with an inherited balance
    /// (<c>--inherit-wb</c>), or the master of a run that itself inherited one. A master a workbench step wrote states
    /// no balance of its own, and a run asked to take one from a master that states none is refused.</summary>
    public bool InheritWhiteBalance { get; set; }
}

/// <summary>
/// A comet's night stacked on the comet (<c>tianwen stack --comet-track</c>, #2489): the frames registered on the body
/// so it integrates sharp and the stars trail, and, beside it, the same frames registered on the stars with the body
/// taken out, and the two put together. Its image is the folder of frames; the comet's track is an image it takes, the
/// file <c>tianwen comet track</c> wrote. Its results, for each group the scan finds: the comet master under the group's
/// name, the star layer under the name with <see cref="StarsEnding"/>, and the composite with
/// <see cref="CompositeEnding"/>.
/// </summary>
/// <remarks>
/// <para><b>The track is a file, never a question asked while the step runs</b> (the owner's call of 2026-11-25). A
/// step's key is fixed before it runs and its result is reused under it, and Horizons' answer is not fixed. The file is
/// an original like any other, read by its bytes, so the key holds the ephemeris the comet was placed by
/// (<see cref="CometTrack"/>).</para>
/// <para><b>The reference frame is plate-solved, and nothing else is.</b> The track is projected onto the reference
/// frame's pixels through its plate solution, which needs the star catalogue; the masters are not solved
/// (<see cref="StackingOptions.SolveMaster"/> off), as no step's master is: a solve is a step of its own.</para>
/// <para><b>What serves it is in its key:</b> where a star remover serves, the star layer SUBTRACTS the body it took
/// out of the comet master, and the composite adds it back; where none does, the star layer EXCLUDES a disc around the
/// body and there is no composite. Different pixels, so the key says which.</para>
/// <para><b>A run that follows another</b> (#2489's second leg, the owner's call of 2026-11-25): its second extra
/// image, after the track, is an earlier stack's master. Its manifest, which the store keeps beside it, drives the run
/// (<c>--manifest</c>: the frames, the reference and each frame's star transform), so a starless comet layer
/// (<see cref="CometStackSettings.RemoveStars"/>, <c>--remove-stars</c>) shares the comet stack's canvas; with
/// <see cref="CometStackSettings.InheritWhiteBalance"/> it takes that master's white balance too (<c>--inherit-wb</c>).
/// One image for both, so the master that is followed must also state a balance where one is taken: an original the
/// stack verb wrote with a picture or with an inherited balance (<c>--inherit-wb</c>) does, and so does the master of a
/// run that itself inherited one. A master a workbench step wrote states no balance of its own (no step renders or
/// solves its master), so a step-made master that inherited none is refused in words. A run that follows names its
/// track first, so a bare rate cannot follow.</para>
/// </remarks>
/// <param name="logger">Takes the pipeline's own lines, or null.</param>
/// <param name="catalogDb">The star catalogue the reference frame is plate-solved against; with none, a step with a
/// track is not served.</param>
/// <param name="starRemover">The remover the star layer subtracts the body with and, with
/// <see cref="CometStackSettings.RemoveStars"/>, each frame's stars are removed by; or null.</param>
/// <param name="graphicsCards">Adds a drizzle up on this computer's best card, to the same bytes, or null.</param>
public sealed class CometStackOperation(ILogger<StackingPipeline>? logger = null, ICelestialObjectDB? catalogDb = null, IStarRemover? starRemover = null, IGraphicsCards? graphicsCards = null)
    : RunNamedOperation<CometStackSettings>
{
    /// <summary>The operation's id.</summary>
    public const string Id = "comet-stack";

    /// <summary>What a group's star layer is named by: the group's name with this after it.</summary>
    public const string StarsEnding = "_stars";

    /// <summary>What a group's composite is named by: the group's name with this after it.</summary>
    public const string CompositeEnding = "_composite";

    private static readonly CometStackSettings Defaults = new();

    /// <inheritdoc/>
    /// <remarks>Version 2 (2026-11-25): a comet layer stacked from per-frame starless plates is never drizzled, and a
    /// star layer the model is subtracted from never takes a strategy that bypasses the subtraction
    /// (<see cref="StackingPipeline.CometLayerExclusions"/>), so the same settings give other pixels. Version 3
    /// (2026-12-03): its per-frame star removal runs StarXTerminator at its largest tile overlap, 0.5
    /// (<c>RcAstroStarRemover.TileOverlap</c>), and TianWen's own remover at two views where it ran eight; the same
    /// settings give other pixels again. Version 5 (2026-12-17,
    /// #2820): a light marked <c>BOTTOM-UP</c> no longer comes back from an RC-Astro tool upside down; the same settings give
    /// other pixels on such lights. Version 6 (2026-12-22): a frame that states no <c>IMAGETYP</c> is what its folder's name says
    /// (<see cref="FolderFrameKind"/>), two cameras' frames never share a master or a group (<see cref="MasterGroupKey.Camera"/>), and a flat is
    /// made again when its bias or dark flats are other frames (<see cref="MasterSet.Pedestal"/>). Version 7 (2026-12-24, #2815): each frame's sky is
    /// levelled place by place before it is drizzled or clipped, as in <see cref="StackOperation"/>'s version 4. Version 8 (2026-12-24, #2916): a colour that
    /// the lens draws larger than green is made as small as green, and red and blue are read off all stars together, as in its version 5. Version 9
    /// (2026-12-24, #2922): a camera's two greens are brought to one level, as in its version 6. Version 10 (2026-12-27, #453): the sensor's known defects are
    /// repaired before the demosaic, as in its version 7. Version 11 (2026-12-27): so are those that went bad between the dark and the lights, as in its version 8. Version 12
    /// (2026-12-28): the sky that goes back, dew on the sensor and places without data, as in its version 9. Version 13 (2026-12-28, #455): as much of the dark as a light
    /// has, as in its version 10. Version 14 (2026-12-29, #590, #682): the flat by its night, and another program's finished masters, as in its version 11. Version 15
    /// (2026-12-29): no flat of another known filter, as in its version 12. Version 16 (2026-12-30): with a drizzle stated, the colours of a layer that cannot be drizzled lie on
    /// each other too, where they were left as the lights had them; and a layer that follows another image stacks every frame of that one, where the gate and the cloud
    /// judge cut its frames a second time. Version 17 (2026-12-30): a drizzled layer's arithmetic, as in its version 13.
    /// Version 18 (2026-12-30): lights that a further try places, as in its version 14. Version 19 (2026-12-30): the flat by its f-number too, as in its version 15.
    /// Version 20 (2026-12-31): a frame's own sky in two steps a block, as in its version 16. Version 21 (2026-12-31): the clip that fits the raw comet core to the
    /// model drops the cells that are off, where it dropped cells by where a selection had moved their residuals to
    /// (<see cref="CometModel.SpliceCore"/>).
    /// Version 22 (2026-12-31): lights that do not say where they point have a plate solution too, as in its version 17.
    /// Version 23 (2026-12-31): the sky past the place where some lights end, as in its version 18.
    /// Version 24 (2026-12-31): the colour of a pixel beside a place without data, as in its version 19. Version 25 (2026-12-31): the mean of a layer that is not drizzled, as in its version 20.
    /// Version 26 (2026-12-31): every frame of a layer staged in half precision is rounded, as in its version 21.
    /// Version 27 (2027-01-01, #2787): a layer of few lights is drizzled where it can be, every light of a drizzled layer goes in at the contrast of its stars, and one that is not drizzled is
    /// demosaiced by held MHC, as in its version 22. Version 28 (2027-01-01, #2573): the sky under a droplet from one light, as in its version 23.
    /// Version 29 (2027-01-02, #2787): a drizzled layer's cells at their middles, as in its version 24.
    /// Version 30 (2027-01-02, #2573): no ring of a droplet, as in its version 25.
    /// Version 31 (2027-01-02): lights that are hardly worse than the others stay, as in its version 26.</remarks>
    public override OperationDescription Description { get; } = new(
        Id, Version: 31, Title: "Comet stack", Verb: "stack", OperationOutputKind.Stored,
        ExtraInputs:
        [
            new OperationInputRole("track", "The comet's track for these frames: the file tianwen comet track wrote. Left out, rateX and rateY place the comet.", Optional: true),
            new OperationInputRole("follows", "An earlier stack's master this run follows: its manifest gives the frames, the reference and each frame's star transform, "
                + "and with inheritWhiteBalance its white balance is taken, which only a master that states one can give (an original the stack verb wrote with a picture or with an inherited balance, "
                + "or the master of a run that itself inherited one; a workbench step's master has none of its own). Named after the track.", Optional: true),
        ],
        Settings:
        [
            .. StackOperation.SettingsListed,
            new OperationSetting("rateX", "The comet's motion across the reference frame's pixels, in pixels an hour along x; left out, the track places it.",
                "A rate carries no position, so it makes no star layer and no composite: the track is the way to both."),
            new OperationSetting("rateY", "The comet's motion in pixels an hour along y, given with rateX or not at all."),
            new OperationSetting("starLayer", "Write the star layer beside the comet master: the same frames registered on the stars, the body taken out of each.",
                "Built in the same run as the comet master, the only way the two share a reference, a canvas, a debayer and a frame set."),
            new OperationSetting("composite", "Write the composite: the star layer with the body added back once, where it was subtracted."),
            new OperationSetting("maskArcsec", "The radius taken out of the star layer around the body, in arcseconds, where no star remover serves to subtract it.",
                "240\": where C/2025 R2's coma reached the background (StackingOptions.CometMaskArcsec)."),
            new OperationSetting("removeStars", "Remove the stars from every frame before integration, so the comet master has no star trails: the comet layer. Needs a star remover.",
                "Per frame, after registration: rejection afterwards cannot take a trail out (docs/plans/comet-integration.md)."),
            new OperationSetting("starRemovalMode", "How a Bayer frame is shaped for the star remover: mosaic (whole) or splitCfa (its photosite planes).",
                "Mosaic: splitting took 10P's comet from 85.7% of its flux to 22.4% (StarRemovalMode)."),
            new OperationSetting("inheritWhiteBalance", "Take the white balance of the master the run follows, so the two layers share one. Only a master that states one gives it: an original the stack verb wrote with a picture or with an inherited balance (--inherit-wb), or the master of a run that itself inherited one. A workbench step's master has none of its own, and a master that states none is refused."),
        ])
    { Summary = "Registers the lights on the nucleus along the comet's track, so the comet is sharp and the stars are trailed.",
        NamedByRun = true,
        TakesFrameSet = true,
    };

    /// <inheritdoc/>
    protected override JsonTypeInfo<CometStackSettings> SettingsInfo => OperationSettingsJsonContext.Default.CometStackSettings;

    /// <summary>The rate the settings give, or null where they give none.</summary>
    public static Vector2? RateOf(CometStackSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return settings is { RateX: { } x, RateY: { } y } ? new Vector2(x, y) : null;
    }

    /// <inheritdoc/>
    public override string? Refusal(CometStackSettings settings)
    {
        if (StackOperation.RefusalOf(settings) is { } stack)
        {
            return stack;
        }

        if (settings.Mosaic)
        {
            return "a mosaic is laid on the stars, and a comet moves among them: stack one or the other";
        }

        if (settings.RateX.HasValue != settings.RateY.HasValue)
        {
            return "rateX and rateY are one rate: give both or neither";
        }

        if (RateOf(settings) is { } rate && !(float.IsFinite(rate.X) && float.IsFinite(rate.Y)))
        {
            return "rateX and rateY are pixels an hour, each a number";
        }

        if (!(settings.MaskArcsec > 0 && float.IsFinite(settings.MaskArcsec)))
        {
            return "maskArcsec is arcseconds, more than 0";
        }

        // A setting that would change a step's key and none of its pixels is refused: the star layer's own settings
        // where no star layer is made, with it switched off or with a rate, which carries no position to make one by.
        var layerSettingsMoved = settings.Composite != Defaults.Composite || settings.MaskArcsec != Defaults.MaskArcsec;
        if (!settings.StarLayer && layerSettingsMoved)
        {
            return "composite and maskArcsec are the star layer's, and starLayer is off: there is nothing they change";
        }

        if (RateOf(settings) is not null && (layerSettingsMoved || !settings.StarLayer))
        {
            return "a rate carries no position, so a step with one makes no star layer: starLayer, composite and maskArcsec change nothing. Give the track instead";
        }

        return !settings.RemoveStars && settings.StarRemovalMode != Defaults.StarRemovalMode
            ? "starRemovalMode is how a frame is handed to the star remover, and removeStars is off: there is nothing it changes"
            : null;
    }

    /// <summary>What serves the step, as the key holds it: the star remover each frame's stars are removed by, where
    /// <see cref="CometStackSettings.RemoveStars"/> is on, and the one the star layer subtracts the body with, or that the
    /// body is excluded because none serves. Nothing where neither is asked for.</summary>
    public override (string By, string Tag) Served(CometStackSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var removeStars = settings.RemoveStars;
        var starLayer = settings.StarLayer && RateOf(settings) is null;
        if (!removeStars && !starLayer)
        {
            return (string.Empty, string.Empty);
        }

        // Asked per channel count, as the pipeline asks it of each master (StackingPipeline: Serves on the master's own
        // channels): the frames are not read here, so the key says what happens to a mono master and to a colour one.
        var mono = IEnhancerAvailability.Serves(starRemover, 1, EnhanceOptions.Default);
        var colour = IEnhancerAvailability.Serves(starRemover, 3, EnhanceOptions.Default);
        var (name, tag) = mono || colour ? IEnhancerAvailability.ServedOf(starRemover, EnhanceOptions.Default) : (string.Empty, string.Empty);
        var parts = new List<string>(2);
        if (removeStars)
        {
            // The per-frame path asks whether the remover serves either kind (StackingPipeline, RemoveStarsPerFrame).
            parts.Add(mono || colour
                ? $"each frame's stars removed by {name} ({StackOperation.Word(settings.StarRemovalMode)})"
                : "each frame's stars removed, and no star remover serves");
        }

        if (starLayer)
        {
            var subtracted = $"the body subtracted by {name}";
            parts.Add("star layer: " + (!mono && !colour ? "the body excluded, no star remover serves"
                : mono == colour ? subtracted
                : mono ? $"{subtracted} on a mono master, excluded on a colour one"
                : $"{subtracted} on a colour master, excluded on a mono one"));
        }

        return (string.Join("; ", parts), tag);
    }

    /// <inheritdoc/>
    public override string ServedBy(CometStackSettings settings) => Served(settings).By;

    /// <inheritdoc/>
    public override string ServedTag(CometStackSettings settings) => Served(settings).Tag;

    /// <summary>
    /// The pipeline's options for <paramref name="settings"/> and the comet's <paramref name="track"/> (null where the
    /// settings give a rate): the stack's (<see cref="StackOperation.OptionsOf"/>) and the comet run's. A run that follows
    /// another is given that master's manifest (<paramref name="manifestPath"/>) and, where it inherits it, its white
    /// balance (<paramref name="inheritedWhiteBalance"/>).
    /// </summary>
    public static StackingOptions OptionsOf(CometStackSettings settings, string dataRoot, string outputDir, CometTrack? track,
        string? manifestPath = null, ColourCalibration? inheritedWhiteBalance = null)
        => StackOperation.OptionsOf(settings, dataRoot, outputDir) with
        {
            CometTrack = track,
            CometRatePxPerHour = RateOf(settings),
            CometStarLayer = settings.StarLayer,
            CometComposite = settings.Composite,
            CometMaskArcsec = settings.MaskArcsec,
            RemoveStarsPerFrame = settings.RemoveStars,
            StarRemovalMode = settings.StarRemovalMode,
            ManifestPath = manifestPath,
            InheritedWhiteBalance = inheritedWhiteBalance,
            // The reference frame is solved to place the track; a master never is here (a solve is a step of its own).
            SolveMaster = false,
        };

    /// <inheritdoc/>
    public override ImmutableArray<string> CommandLine(CometStackSettings settings, IReadOnlyList<string> inputs, string output)
    {
        // The stack's line, then the comet run's options: where its track is, or its rate, and what the star layer is.
        var line = StackOperation.LineOf(settings, inputs[0], output);
        if (inputs.Count > 1)
        {
            line.AddRange("--comet-track", inputs[1]);
        }

        if (RateOf(settings) is { } rate)
        {
            line.AddRange("--comet-rate", $"{StepCommandLine.Number(rate.X)},{StepCommandLine.Number(rate.Y)}");
        }

        if (!settings.StarLayer)
        {
            line.Add("--no-star-layer");
        }

        if (!settings.Composite)
        {
            line.Add("--no-composite");
        }

        if (settings.MaskArcsec != Defaults.MaskArcsec)
        {
            line.AddRange("--comet-mask-arcsec", StepCommandLine.Number(settings.MaskArcsec));
        }

        if (settings.RemoveStars)
        {
            line.Add("--remove-stars");
        }

        if (settings.StarRemovalMode != Defaults.StarRemovalMode)
        {
            line.AddRange("--star-removal-mode", StackOperation.Word(settings.StarRemovalMode));
        }

        // The master the run follows: its manifest beside it, and its white balance where it is inherited.
        if (inputs.Count > 2)
        {
            line.AddRange("--manifest", StackManifest.PathFor(inputs[2]));
            if (settings.InheritWhiteBalance)
            {
                line.AddRange("--inherit-wb", inputs[2]);
            }
        }

        return line.ToImmutable();
    }

    /// <inheritdoc/>
    public override ValueTask<NamedResults> RunIntoAsync(CometStackSettings settings, IReadOnlyList<OperationInput> inputs, string folder, Action<string>? say,
        CancellationToken cancellationToken)
        => RunIntoAsync(settings, inputs, folder, say, progress: null, cancellationToken);

    /// <summary>The verb's routine, with the pipeline's progress turned into one fraction in [0, 1], as the stack's is (<see cref="StackOperation.FractionReports"/>).</summary>
    public override async ValueTask<NamedResults> RunIntoAsync(CometStackSettings settings, IReadOnlyList<OperationInput> inputs, string folder, Action<string>? say,
        IProgress<double>? progress, CancellationToken cancellationToken)
    {
        if (inputs[0].Path is not { } frames || !Directory.Exists(frames))
        {
            return NamedResults.Refused(OperationOutcome.BadInput($"'{Id}' takes a folder of frames, and {inputs[0].Name} is none"));
        }

        CometTrack? track = null;
        if (inputs.Count > 1)
        {
            if (inputs[1].Path is not { } trackFile)
            {
                return NamedResults.Refused(OperationOutcome.BadInput($"'{Id}' takes the comet's track as a file, and {inputs[1].Name} is none"));
            }

            // The inputs are by place: a master named first, where the track goes, is told so in words and never read
            // as a track that will not parse.
            if (Image.IsFitsPath(trackFile))
            {
                return NamedResults.Refused(OperationOutcome.BadInput(
                    $"'{Id}' takes the comet's track first and the master it follows after it, and {inputs[1].Name} is a FITS image: "
                    + "name the track before it (a run that follows another is placed by its track)"));
            }

            if (!CometTrack.TryRead(trackFile, out var read, out var unread))
            {
                return NamedResults.Refused(OperationOutcome.BadInput(unread));
            }

            track = read;
        }

        var rate = RateOf(settings);
        if ((track is null) == (rate is null))
        {
            return NamedResults.Refused(OperationOutcome.BadInput(track is null
                ? $"'{Id}' places the comet by its track (an image that is the file tianwen comet track wrote) or by rateX and rateY: give one"
                : $"'{Id}' is given the comet's track and rateX and rateY: say one"));
        }

        // The master the run follows: its manifest has to be beside it, and its white balance in it where it is taken.
        string? manifestPath = null;
        ColourCalibration? inherited = null;
        if (inputs.Count > 2)
        {
            if (inputs[2].Path is not { } followed || !Image.IsFitsPath(followed))
            {
                return NamedResults.Refused(OperationOutcome.BadInput($"'{Id}' follows an earlier stack's master, and {inputs[2].Name} is no FITS image"));
            }

            manifestPath = StackManifest.PathFor(followed);
            if (!File.Exists(manifestPath))
            {
                return NamedResults.Refused(OperationOutcome.BadInput(
                    $"{inputs[2].Name} has no manifest beside it ({Path.GetFileName(manifestPath)}): a run follows a master a stack wrote, which keeps its manifest beside it"));
            }

            if (settings.InheritWhiteBalance)
            {
                if (!Image.TryReadFitsHeader(followed, out var donor) || donor.Meta.ColourCalibration is not { } balance)
                {
                    return NamedResults.Refused(OperationOutcome.BadInput(
                        $"{inputs[2].Name} states no white balance (WBRED, WBGREEN, WBBLUE): only an original the stack verb wrote with a picture or with an inherited balance (--inherit-wb), "
                        + "or the master of a run that itself inherited one, carries one to follow; a master a workbench step wrote has none of its own, nor does a mono one"));
                }

                inherited = balance;
            }
        }
        else if (settings.InheritWhiteBalance)
        {
            return NamedResults.Refused(OperationOutcome.BadInput(
                $"inheritWhiteBalance takes the white balance of the master the run follows, and '{Id}' is named none after its track"));
        }

        if (track is not null && catalogDb is null)
        {
            return NamedResults.Refused(OperationOutcome.NotServed(
                $"'{Id}' plate-solves the reference frame to place the track of {track.Designation}, and there is no star catalogue here"));
        }

        // Asked as the per-frame path asks it, before any frame is read (the verb's own check).
        if (settings.RemoveStars && !IEnhancerAvailability.ServesAny(starRemover, EnhanceOptions.Default))
        {
            return NamedResults.Refused(OperationOutcome.NotServed(
                $"'{Id}' removes the stars from every frame, and no star remover serves here: TianWen's own with its weights installed is one, RC-Astro StarXTerminator installed and licensed another"));
        }

        // A Grade step went over the folder (#2649): its verdicts are taken in place of the stack judging the lights again.
        GradeVerdicts? graded = null;
        if (inputs[0].GradesPath is { } gradesPath)
        {
            if (GradeFinding.Read(gradesPath) is not { } finding)
            {
                return NamedResults.Refused(OperationOutcome.BadInput($"the grading of {inputs[0].Name} cannot be read: {gradesPath}"));
            }

            graded = finding.ToVerdicts();
        }

        ILogger pipelineLogger = logger is null ? NullLogger.Instance : logger;
        var reports = say is null && progress is null ? null
            : new StackOperation.FractionReports(say is null ? null : new StackOperation.ScanReports(say), progress, progress as IStepReports);
        var pipeline = new StackingPipeline(
            OptionsOf(settings, frames, folder, track, manifestPath, inherited) with { Graded = graded, MastersFolder = inputs[0].MastersFolder },
            pipelineLogger,
            // The catalogue only where the track has to be placed, as the verb hands it only then.
            catalogDb: track is null ? null : catalogDb,
            progress: reports,
            // The star layer subtracts the body with the remover where one serves (asked by the pipeline itself), and
            // each frame's stars are removed by it where that is asked: the verb hands it for either.
            starRemover: settings.StarLayer || settings.RemoveStars ? starRemover : null,
            // No data folder: a step never reads the clear nights this computer keeps.
            external: null,
            graphicsCards: graphicsCards);

        var results = ImmutableArray.CreateBuilder<NamedResult>();
        var skipped = new List<string>();
        try
        {
            await foreach (var group in pipeline.RunAsync(cancellationToken))
            {
                reports?.Complete();
                say?.Invoke(StackOperation.GroupLine(group));
                if (group.MasterFitsPath is not { } master || !string.IsNullOrEmpty(group.SkipReason))
                {
                    skipped.Add($"{group.GroupSlug} ({group.SkipReason})");
                    continue;
                }

                results.Add(new NamedResult(group.GroupSlug, master, StackOperation.BesideOf(master)));
                if (group.StarLayerFitsPath is { } stars && File.Exists(stars))
                {
                    say?.Invoke($"{group.GroupSlug}: star layer {Path.GetFileName(stars)}");
                    results.Add(new NamedResult(group.GroupSlug + StarsEnding, stars, StackOperation.BesideOf(stars)));
                }

                if (group.CompositeFitsPath is { } composite && File.Exists(composite))
                {
                    say?.Invoke($"{group.GroupSlug}: composite {Path.GetFileName(composite)}");
                    results.Add(new NamedResult(group.GroupSlug + CompositeEnding, composite, StackOperation.BesideOf(composite)));
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A set that cannot be stacked is this step's refusal and not the end of the run, as for a stack.
            pipelineLogger.LogError(ex, "The comet stack of {Frames} failed", frames);
            return NamedResults.Refused(OperationOutcome.Failed($"the comet stack of {inputs[0].Name} failed: {ex.Message}"));
        }

        if (results.Count == 0)
        {
            return NamedResults.Refused(OperationOutcome.BadInput(skipped.Count == 0
                ? $"{inputs[0].Name} holds no group of lights to stack"
                : $"no group of {inputs[0].Name} gave a master: {string.Join("; ", skipped)}"));
        }

        return new NamedResults(OperationOutcome.Done, results.ToImmutable());
    }
}
