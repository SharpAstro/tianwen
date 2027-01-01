using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using TianWen.Lib.Astrometry.Catalogs;
using TianWen.Lib.Imaging.Stacking;

namespace TianWen.Lib.Imaging.Workbench;

// Every settings property is settable and carries its default (see OperationSettings.cs).

/// <summary>
/// The settings of <see cref="StackOperation"/>: which frames and groups of a set are stacked, how they are registered
/// and how they are integrated. Each is an option of <c>tianwen stack</c>, and its default is the option's, read off
/// <see cref="StackingOptions"/> where the option reads it.
/// </summary>
/// <remarks>
/// What <c>tianwen stack</c> does besides is no setting here. A plate solve is a step of its own
/// (<see cref="SolveOperation"/>), an enhance is one too, and a picture of a master is how a result is shown. A comet
/// run is an operation of its own (<see cref="CometStackOperation"/>, #2489), whose settings are these and its own.
/// </remarks>
public record StackSettings
{
    // The record the verb's options default to, so a default is said once.
    private static readonly StackingOptions Defaults = new(string.Empty, string.Empty);

    private static readonly DrizzleOptions DrizzleDefaults = new();

    /// <summary>Stack only the groups whose name holds this (<c>--group-filter</c>); left out, every group.</summary>
    public string? GroupFilter { get; set; }

    /// <summary>Leave out the groups whose name holds this (<c>--group-exclude</c>); left out, none.</summary>
    public string? GroupExclude { get; set; }

    /// <summary>How far apart in sensor temperature, in degrees, two lights of one target may be and still go into one
    /// master (<c>--group-temp-tolerance</c>). 0 groups by the temperature rounded to the degree.</summary>
    public double GroupTemperatureTolerance { get; set; } = Defaults.LightGroupTemperatureToleranceC;

    /// <summary>Stack the frames of each side of the meridian apart (<c>--split-by-pierside</c>).</summary>
    public bool SplitByPierSide { get; set; } = Defaults.SplitByPierSide;

    /// <summary>The lights show the panels of a mosaic, and all of them go into one picture (<c>--mosaic</c>).</summary>
    public bool Mosaic { get; set; } = Defaults.Mosaic;

    /// <summary>Take the frames a session named as suspected cloud too (<c>--include-maybe-cloud</c>).</summary>
    public bool IncludeMaybeCloud { get; set; } = Defaults.IncludeSuspectedCloud;

    /// <summary>Take masters of an earlier stack as frames (<c>--include-integrations</c>): a mosaic's second stage.</summary>
    public bool IncludeIntegrations { get; set; } = Defaults.IncludeIntegrations;

    /// <summary>The sigma of the frame quality gate (<c>--quality-reject-sigma</c>); 0 runs no relative gate.</summary>
    public float QualityRejectSigma { get; set; } = Defaults.QualityRejectSigma ?? 0f;

    /// <summary>Leave out the lights the grade calls cloud or twilight (<c>--reject-cloud</c>).</summary>
    public bool RejectCloud { get; set; } = Defaults.RejectCloud;

    /// <summary>Refuse a dark whose gain is known and is not the lights' (<c>--require-gain-match</c>).</summary>
    public bool RequireGainMatch { get; set; } = Defaults.RequireGainMatch;

    /// <summary>Changes nothing (<c>--centroid-debayer</c>): stars are found on the mosaic itself. It stays a setting because every stored step's key holds it; taking it
    /// out would make each stack and grade again.</summary>
    public DebayerAlgorithm CentroidDebayer { get; set; } = Defaults.CentroidDebayerAlg;

    /// <summary>The least signal to noise a star is detected at (<c>--snr-min</c>).</summary>
    public float SnrMin { get; set; } = Defaults.SnrMin;

    /// <summary>Under this many stars the detection runs again at a lower level (<c>--min-stars</c>).</summary>
    public int MinStars { get; set; } = Defaults.MinStars;

    /// <summary>How many of the brightest stars the registration's quads are made of (<c>--quad-stars</c>).</summary>
    public int QuadStars { get; set; } = Defaults.QuadStars;

    /// <summary>Register on the first frame whose path holds this (<c>--reference-frame</c>); left out, the stack
    /// chooses its reference.</summary>
    public string? ReferenceFrame { get; set; }

    /// <summary>The kernel that places each frame on the reference's grid (<c>--warp-interpolation</c>).</summary>
    public WarpInterpolation WarpInterpolation { get; set; } = Defaults.WarpInterpolation;

    /// <summary>Place red and blue on green per frame (off: <c>--no-colour-align</c>).</summary>
    public bool ColourAlign { get; set; } = Defaults.AlignColours;

    /// <summary>The integration strategy (<c>--strategy</c>); left out, the stack chooses one by the frames alone, against a fixed nominal computer, and refuses where this computer cannot fit it.</summary>
    public IntegrationStrategyKind? Strategy { get; set; }

    /// <summary>The debayer the integration runs on (<c>--stack-debayer</c>).</summary>
    public DebayerAlgorithm StackDebayer { get; set; } = Defaults.StackDebayerAlg;

    /// <summary>The pixel rejector's low threshold (<c>--reject-low-sigma</c>); left out, its own for the frame count.</summary>
    public float? RejectLowSigma { get; set; }

    /// <summary>The pixel rejector's high threshold (<c>--reject-high-sigma</c>); left out, its own for the frame count.</summary>
    public float? RejectHighSigma { get; set; }

    /// <summary>The sigma of the bad pixel mask (<c>--hot-pixel-sigma</c>); 0 masks no pixel.</summary>
    public float HotPixelSigma { get; set; } = Defaults.HotPixelSigma;

    /// <summary>A drizzle drop's size, 0 to 1 (<c>--drizzle-pixfrac</c>).</summary>
    public float DrizzlePixfrac { get; set; } = DrizzleDefaults.Pixfrac;

    /// <summary>The least matched frames a drizzle runs on (<c>--drizzle-min-frames</c>).</summary>
    public int DrizzleMinFrames { get; set; } = DrizzleDefaults.MinFrameCount;

    /// <summary>Let the stack choose a drizzle where the frames allow one (off: <c>--no-bayer-drizzle</c>).</summary>
    public bool BayerDrizzle { get; set; } = !Defaults.DisableBayerDrizzle;

    /// <summary>Files the person says are another kind of frame than the scan took them for (<c>--reassign path=kind</c>,
    /// #2553): the scan sets each one's kind before any group is made, so a dark taken for a light is stacked as the dark it
    /// is. The step's key holds them, so a reassignment makes the stack run again.</summary>
    public ImmutableArray<FrameReassignment> Reassign { get; set; } = [];

    /// <summary>Lights the person left out by hand (<c>--reject place</c>, #1644), each as its place inside the folder, as
    /// <see cref="Reassign"/> names a file. The stack leaves each out with its own fate (<see cref="FrameFate.SkippedHandReject"/>) before
    /// the quality gate draws its lines. The step's key holds them, so a reject makes the stack run again.</summary>
    public ImmutableArray<string> Reject { get; set; } = [];

    /// <summary>Lights the person kept by hand (<c>--keep place</c>), each as its place inside the folder: a light on this list is never
    /// left out by the quality gate or the cloud judge, which is how a light the gate dropped is put back. A light also on
    /// <see cref="Reject"/> is left out.</summary>
    public ImmutableArray<string> Keep { get; set; } = [];
}

/// <summary>
/// The stack of a set of frames (<c>tianwen stack</c>, <see cref="StackingPipeline"/>): a night's lights with its
/// calibration frames, scanned, grouped, calibrated, registered and integrated. Its image is the folder; its results
/// are the masters, one for each group the scan finds, each under its group's name with its map sidecars and its
/// manifest beside it.
/// </summary>
/// <remarks>
/// <para>It builds the pipeline's options from its settings (<see cref="OptionsOf"/>, which the verb builds its own
/// from) and runs the pipeline, and nothing between.</para>
/// <para><b>A step never asks what this computer remembers.</b> The verb judges cloud against the clear nights the
/// viewer recorded on this computer (<c>LightGradeReferenceStore</c>); a step judges on the group's own baselines
/// (<see cref="StackingOptions.ClearNightReferences"/> off), so its result follows from its frames and its settings.
/// The verb's <c>--no-clear-night-references</c> is the same, and a step's command line says it.</para>
/// <para><b>No plate solve, and no picture.</b> A solve is a step of its own, so a master here has no plate solution,
/// and nothing is rendered: the line says <c>--no-plate-solve --output-format none</c>.</para>
/// <para><b>A reference named by <c>referenceFrame</c> is found in a frame's whole path</b>, as the verb finds it, and
/// the set's key holds each frame's place inside the folder only: name the frame by its file name, which the key
/// holds, and never by a folder above the set.</para>
/// <para>The calibration masters are taken from and built into the project's masters folder (<see cref="OperationInput.MastersFolder"/>, #2567), each
/// checked against its own frames; a step outside a project builds them in the folder it writes into, which the store does not keep.</para>
/// </remarks>
/// <param name="logger">Takes the pipeline's own lines, or null.</param>
/// <param name="graphicsCards">Adds a drizzle up on this computer's best card, to the same bytes, or null.</param>
/// <param name="catalogDb">Says where on the sky a mosaic lies. Null lays its panels side by side as if the sky were flat.</param>
public sealed class StackOperation(ILogger<StackingPipeline>? logger = null, IGraphicsCards? graphicsCards = null, ICelestialObjectDB? catalogDb = null) : RunNamedOperation<StackSettings>
{
    /// <summary>
    /// RAM, in bytes, the runner states for the stacker to plan to (<see cref="MemoryBudget"/>); null plans to this computer.
    /// Not a setting: the masters are the same bytes with or without it, so it never enters a <see cref="StepKey"/>.
    /// </summary>
    public long? MemoryBudgetBytes { get; init; }

    /// <summary>The operation's id.</summary>
    public const string Id = "stack";

    private static readonly StackSettings Defaults = new();

    /// <inheritdoc/>
    /// <remarks>Version 3 (2026-12-22): a frame that states no <c>IMAGETYP</c> is what its folder's name says
    /// (<see cref="FolderFrameKind"/>), two cameras' frames never share a master or a group (<see cref="MasterGroupKey.Camera"/>), and a flat is
    /// made again when its bias or dark flats are other frames (<see cref="MasterSet.Pedestal"/>), so the same settings give other masters of such
    /// a folder. Version 4 (2026-12-24, #2815): each frame's sky is levelled place by place before a drizzle's deposit
    /// (<see cref="LocalSky"/>) and before a clip (<see cref="FrameDrift"/>), which moves the pixels of every master but one nothing is clipped from. Version 5 (2026-12-24, #2916):
    /// a colour that the lens draws larger than green is made as small as green (<see cref="ChannelShifts.Larger"/>), and where a frame has its red and blue
    /// is read off all its stars together (<see cref="Image.ChannelOffsets"/>). Version 6 (2026-12-24, #2922): a camera whose two greens stand at two
    /// levels has them brought to one before the demosaic (<see cref="Calibration.GreenBalance"/>), which gives other pixels on its lights. Version 7
    /// (2026-12-27, #453): the sensor's known defects are repaired in each frame before the demosaic, where only a drizzle left them out, and a warm dark masks
    /// its hottest photosites instead of none (<see cref="Calibration.BadPixelDetection"/>). Version 8 (2026-12-27): the map takes the camera's dark from after
    /// the night too, for the photosites that went bad in between (<see cref="Dataset.CalibrationResolver.IsAskedAcross"/>). Version 9 (2026-12-28): the sky that goes back into
    /// a master counts each frame by one weight for the whole picture (#3012), the photosites that a droplet of dew lay over have no data in the lights that show it
    /// (<see cref="Calibration.SensorDroplets"/>, #2573), and a place without data stays one under the warp. Version 10
    /// (2026-12-28, #455): a light loses as much of its dark's unevenness as it has (<see cref="Calibration.DarkWarmth"/>), where it lost all of it. Version 11
    /// (2026-12-29, #590, #682): the flat is chosen by its filter, its telescope and its days from the lights, never by its temperature, and a flat's own offset by the heat
    /// each candidate would leave in it (<see cref="Dataset.CalibrationResolver.FlatRank"/>), so other masters may go onto the same lights; and another program's finished
    /// masters are candidates (<see cref="Calibration.FinishedMaster"/>), where they were left out. Version 12 (2026-12-29): lights with flats of another known filter
    /// alone are divided by none, where they were divided by those (<see cref="Dataset.CalibrationResolver.StatesAnotherFilter"/>). Version 13 (2026-12-30): a drizzle is worked out in
    /// arithmetic that a graphics card repeats to the bit (<see cref="DrizzleMath"/>), so last digits are others, and a contribution that lies on the very line between left out and kept, one in a
    /// hundred million, can fall to its other side. Version 14 (2026-12-30): a light that its brightest stars did not place is tried again with more of them, and stacked where it shares a third
    /// of its picture with the reference (<see cref="FrameRegistration.MoreQuadStars"/>). Version 15 (2026-12-30): a flat that was shot at another f-number than the lights counts as months further
    /// away (<see cref="Calibration.FocalRatio"/>), so another one may go onto them. Version 16 (2026-12-31): a frame's own sky is fitted in two steps a block (<see cref="RobustPlane"/>), which
    /// moves it by about two thousandths of the frame's noise, and last digits with it.
    /// Version 17 (2026-12-31): lights that do not say where they point, or say it wrong, are placed on the sky by their
    /// stars alone (<see cref="Astrometry.PlateSolve.StarPatternFinder"/>), so their master has a plate solution, and a mosaic of them is laid on the sky and not flat.
    /// Version 18 (2026-12-31): past the place where some of the lights end the sky goes on as all of them together
    /// would have it (<see cref="SharedSky"/>), where it stepped to that of those which are left.
    /// Version 19 (2026-12-31): a pixel beside a place without data takes its colour from those of its
    /// neighbours that have some (<see cref="AhdTiles"/>), where it could lose it. A sum in the demosaic is rounded differently too, so anywhere a near tie
    /// between its two directions can fall the other way.
    /// Version 20 (2026-12-31): where a stack is not drizzled, a pixel's mean is
    /// summed in double (<see cref="MeanCombiner"/>), so last digits are others; which values are left out is as it was.
    /// Not so for <see cref="Stacking.ChunkedTwoPassStrategy"/>, which holds no column and adds in float, as before.
    /// Version 21 (2026-12-31): a stack staged in half precision has every frame rounded to it (<see cref="StagedStrategy"/>), where one that the memory still held was not, by how much was free.
    /// Version 22 (2027-01-01, #2787): a colour stack is drizzled from 5 lights on (<see cref="DrizzleStrategy.AutoSelectMinFrameCount"/>), where it took 60, if they were moved enough to feed
    /// every cell (<see cref="DrizzleStrategy.FeedReason"/>), and of fewer than 30 lights a drizzle judges a cell together with its neighbours (<see cref="DrizzleClip.WithNeighbours"/>).
    /// Every light goes into a drizzle at the contrast its stars show (<see cref="SharedContrast"/>), where its sky's brightness said it. And colour lights that are not drizzled are demosaiced by
    /// held MHC (<see cref="StackingOptions.DefaultDebayer"/>), where it was AHD.
    /// Version 23 (2027-01-01, #2573): one light that shows the sky a droplet lay over is enough to take it from, where the shadow stayed unless two did, and near an edge of the sensor unless two
    /// showed what each light hides (<see cref="Calibration.SensorDroplets"/>).
    /// Version 24 (2027-01-02, #2787): a drizzle's cell shows how bright it is at its middle, where it was how bright it is where its light came from (<see cref="DrizzlePlaces"/>).
    /// Version 25 (2027-01-02, #2573): a droplet goes whether another light shows all of its sky or not, and the smallest are found as they dry (<see cref="Calibration.SensorDroplets"/>). Where that leaves a pixel without data
    /// a stack that is not drizzled says NaN too, where it said 0.
    /// Version 26 (2027-01-02): a light is not left out for stars that are less than a tenth wider than its group's usual ones, or longer (<see cref="FrameQualityFilter.LeastSpread"/>), so a steady
    /// night's stack has more lights in it, and a mosaic's panel is judged by its own night (<see cref="FrameQualityFilter.AllPanelsCountFor"/>).</remarks>
    public override OperationDescription Description { get; } = new(
        Id, Version: 26, Title: "Stack", Verb: "stack", OperationOutputKind.Stored, ExtraInputs: [], Settings: SettingsListed)
    {
        Summary = "Registers the lights on their stars and integrates them, with their calibration frames, into one master for each group.",
        NamedByRun = true,
        TakesFrameSet = true,
    };

    /// <summary>The settings of <see cref="StackSettings"/> as a listing shows them; the comet stack lists these first.</summary>
    internal static ImmutableArray<OperationSetting> SettingsListed { get; } =
        [
            new OperationSetting("groupFilter", "Stack only the groups whose name holds this; left out, every group.") { Label = "Only groups named" },
            new OperationSetting("groupExclude", "Leave out the groups whose name holds this; left out, none.") { Label = "Leave out groups named" },
            new OperationSetting("groupTemperatureTolerance",
                "How far apart in sensor temperature, in degrees, two lights of one target may be and still go into one master.",
                "0 groups by the temperature rounded to the degree; 2 covers a cooled camera's drift over a night (docs/plans/stacking.md).") { Label = "Temperature tolerance (°C)" },
            new OperationSetting("splitByPierSide", "Each side of the meridian is a group of its own.") { Label = "Each side of the meridian apart" },
            new OperationSetting("mosaic", "The lights show the panels of a mosaic: all of them go into one picture, which is not cropped, whatever object each of them names.") { Label = "One picture of a mosaic" },
            new OperationSetting("includeMaybeCloud", "Take the lights a capture session named as maybe cloud too.") { Label = "Take maybe-cloud lights" },
            new OperationSetting("includeIntegrations", "Take the masters of an earlier stack as lights: a mosaic's second stage.") { Label = "Take earlier masters as lights" },
            new OperationSetting("qualityRejectSigma", "How far, in sigma, a light may be worse than its group's typical light before it is left out; 0 leaves none out for quality.",
                "3, the value the dataset bake uses, so one session stacked either way is admitted by the same rule.") { Label = "Quality cut (sigma)" },
            new OperationSetting("rejectCloud", "Leave out the lights the grade calls cloud or twilight.",
                "On since two labelled nights read the same through the stacker as through the viewer (docs/plans/stacking.md, section O).") { Label = "Leave out cloud and twilight" },
            new OperationSetting("requireGainMatch", "Refuse a dark whose gain is known and is not the lights'.") { Label = "Darks must match the gain" },
            new OperationSetting("centroidDebayer", "Changes nothing: a light's stars are found on the photo as the camera took it, before any colour is made of it. Kept for projects and command lines that state it.") { Label = "Debayer algorithm for stars" },
            new OperationSetting("snrMin", "The faintest star counted, as signal to noise.") { Label = "Faintest star (signal to noise)" },
            new OperationSetting("minStars", "Under this many stars the search runs again, fainter.") { Label = "Fewest stars before a deeper search" },
            new OperationSetting("quadStars", "How many of the brightest stars are used to match each light to the reference (in groups of four, quads).",
                "100: a quad needs the same four stars in both frames, and detections reproduce at the bright end.") { Label = "Stars used to match lights" },
            new OperationSetting("referenceFrame", "Align on the first light whose path holds this; left out, the stack picks the reference.") { Label = "Light to align on" },
            new OperationSetting("warpInterpolation", "The interpolation that resamples each light onto the reference's pixel grid.",
                "Clamped Lanczos-3 keeps a 2 px star's width where bilinear adds about a pixel (docs/plans/deconvolver-training.md, R1).") { Label = "Resampling" },
            new OperationSetting("colourAlign", "Line red and blue up on green in each light, so stars have no coloured fringes.") { Label = "Align the colours" },
            new OperationSetting("strategy", "How the lights are integrated. Left out, the stack picks by the lights alone, so every computer picks the same, and refuses where this one has too little memory for it.") { Label = "Integration method" },
            new OperationSetting("stackDebayer", "The debayer algorithm for each light before the lights are added together.") { Label = "Debayer algorithm for the stack" },
            new OperationSetting("rejectLowSigma", "How far below the other lights, in sigma, a pixel may be before it is rejected; left out, chosen by the number of lights.") { Label = "Dark outlier cut" },
            new OperationSetting("rejectHighSigma", "How far above the other lights, in sigma, a pixel may be before it is rejected (a satellite, a plane); left out, chosen by the number of lights.") { Label = "Bright outlier cut" },
            new OperationSetting("hotPixelSigma", "How far above its neighbours, in sigma, a pixel may be before it is masked as hot; 0 masks none.") { Label = "Hot pixel cut" },
            new OperationSetting("drizzlePixfrac", "The drizzle pixfrac: each drop's size as a share of a pixel, 0 to 1.") { Label = "Drizzle pixfrac" },
            new OperationSetting("drizzleMinFrames", "Under this many aligned lights, no drizzle runs.") { Label = "Fewest lights for drizzle" },
            new OperationSetting("bayerDrizzle", "Let the stack choose a drizzle where the frames allow one.") { Label = "Bayer drizzle" },
            new OperationSetting("reassign", "Files the person says are another kind of frame than the scan took them for, each as a place inside the folder and a kind (light, dark, flat, bias, darkflat, or ignore to leave the file out).") { Label = "Kinds set by hand" },
            new OperationSetting("reject", "Lights left out by hand, each as its place inside the folder; the stack leaves them out before its quality gate draws its lines.") { Label = "Left out by hand" },
            new OperationSetting("keep", "Lights kept by hand, each as its place inside the folder: never left out by the quality gate or the cloud judge, which puts a light the gate dropped back.") { Label = "Kept by hand" },
        ];

    /// <inheritdoc/>
    protected override JsonTypeInfo<StackSettings> SettingsInfo => OperationSettingsJsonContext.Default.StackSettings;

    /// <inheritdoc/>
    public override string? Refusal(StackSettings settings) => RefusalOf(settings);

    /// <summary>Why <paramref name="settings"/> cannot be run, in words; null when they can. The comet stack refuses
    /// its share of its settings by this too.</summary>
    public static string? RefusalOf(StackSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (FrameReassignment.RefusalOf(settings.Reassign) is { } reassignment)
        {
            return reassignment;
        }

        if (HandListRefusalOf(settings) is { } hand)
        {
            return hand;
        }

        // Each thing is said one way: a filter that filters nothing is left out, not written empty.
        if (settings.GroupFilter is { Length: 0 })
        {
            return "groupFilter is part of a group's name: leave it out to stack every group";
        }

        if (settings.GroupExclude is { Length: 0 })
        {
            return "groupExclude is part of a group's name: leave it out to leave no group out";
        }

        if (settings.ReferenceFrame is { Length: 0 })
        {
            return "referenceFrame is part of a frame's name: leave it out to let the stack choose its reference";
        }

        if (!(settings.GroupTemperatureTolerance >= 0 && double.IsFinite(settings.GroupTemperatureTolerance)))
        {
            return "groupTemperatureTolerance is degrees, 0 or more";
        }

        if (!(settings.QualityRejectSigma >= 0 && float.IsFinite(settings.QualityRejectSigma)))
        {
            return "qualityRejectSigma is 0 or more; 0 runs no relative gate";
        }

        if (!(settings.SnrMin >= 0 && float.IsFinite(settings.SnrMin)))
        {
            return "snrMin is 0 or more";
        }

        if (settings.MinStars < 0)
        {
            return "minStars is 0 or more";
        }

        if (settings.QuadStars < 4)
        {
            return "quadStars is 4 or more: a quad is four stars";
        }

        if (settings.RejectLowSigma is { } low && !(low > 0 && float.IsFinite(low)))
        {
            return "rejectLowSigma is more than 0; leave it out for the rejector's own";
        }

        if (settings.RejectHighSigma is { } high && !(high > 0 && float.IsFinite(high)))
        {
            return "rejectHighSigma is more than 0; leave it out for the rejector's own";
        }

        if (!(settings.HotPixelSigma >= 0 && float.IsFinite(settings.HotPixelSigma)))
        {
            return "hotPixelSigma is 0 or more; 0 masks no pixel";
        }

        if (!(settings.DrizzlePixfrac >= 0 && settings.DrizzlePixfrac <= 1))
        {
            return "drizzlePixfrac is a drop's size, 0 to 1";
        }

        if (settings.DrizzleMinFrames < 1)
        {
            return "drizzleMinFrames is 1 or more";
        }

        // A setting that would change a step's key and none of its pixels is refused, where the verb warns and goes on:
        // a drizzle's settings where no drizzle can run, under a stated strategy that is none or with the choice of
        // one switched off.
        var noDrizzle = IgnoresDrizzle(settings) || settings is { Strategy: null, BayerDrizzle: false };
        if (noDrizzle && (settings.DrizzlePixfrac != Defaults.DrizzlePixfrac || settings.DrizzleMinFrames != Defaults.DrizzleMinFrames))
        {
            return "drizzlePixfrac and drizzleMinFrames are a drizzle's, and these settings run none: there is nothing they change";
        }

        if (settings is { BayerDrizzle: false, Strategy: IntegrationStrategyKind.BayerDrizzle or IntegrationStrategyKind.TilePipelinedDrizzle })
        {
            return $"bayerDrizzle off keeps the stack from choosing a drizzle, and strategy {settings.Strategy} is one: say one of the two";
        }

        // Of a mosaic the verb warns that these change nothing, and goes on.
        if (settings is { Mosaic: true, ReferenceFrame: not null })
        {
            return "a mosaic's canvas lies about its middle panel, whatever referenceFrame says: leave it out";
        }

        return settings is { Mosaic: true, Strategy: { } stated } && StackingPipeline.MosaicExclusions.TryGetValue(stated, out var whyNot)
            ? $"strategy {stated} cannot stack a mosaic: {whyNot}"
            : OptionsOf(settings, string.Empty, string.Empty).MosaicRefusal;
    }

    /// <summary>The places of a hand list written the one way: forward slashes, no leading <c>./</c>, ordered by place, none twice, so the
    /// same lights are one step key whatever order they were named in.</summary>
    public static ImmutableArray<string> SortedPlaces(IEnumerable<string> places)
    {
        var sorted = places.Select(FrameReassignment.Normalise).Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(static place => place, StringComparer.OrdinalIgnoreCase).ToImmutableArray();
        // The shared empty array, so a bare stack line equals the options' defaults (see FrameReassignment.Sorted).
        return sorted.IsEmpty ? ImmutableArray<string>.Empty : sorted;
    }

    // A place a hand list names must be a file inside the folder: never empty, never above it.
    private static string? HandListRefusalOf(StackSettings settings)
    {
        foreach (var (name, places) in new[] { ("reject", settings.Reject), ("keep", settings.Keep) })
        {
            if (places.IsDefaultOrEmpty)
            {
                continue;
            }

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var place in places)
            {
                var normal = FrameReassignment.Normalise(place ?? string.Empty);
                if (normal.Length == 0 || normal.StartsWith("../", StringComparison.Ordinal))
                {
                    return $"{name} names a file as its place inside the folder, never empty and never above it";
                }

                if (!seen.Add(normal))
                {
                    return $"{name} names {normal} twice: name a light once";
                }
            }
        }

        return null;
    }

    /// <summary>True where the strategy is stated and is no drizzle, so the two drizzle settings change nothing.</summary>
    public static bool IgnoresDrizzle(StackSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return settings.Strategy is { } forced
            && forced is not (IntegrationStrategyKind.BayerDrizzle or IntegrationStrategyKind.TilePipelinedDrizzle);
    }

    /// <summary>
    /// The pipeline's options for <paramref name="settings"/>: what a step runs with, and what the verb starts from
    /// before it adds what only it does (a rendition, an enhance, a comet run, this computer's clear nights).
    /// </summary>
    /// <param name="settings">The settings.</param>
    /// <param name="dataRoot">The folder of frames.</param>
    /// <param name="outputDir">The folder the masters are written into.</param>
    public static StackingOptions OptionsOf(StackSettings settings, string dataRoot, string outputDir)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return new StackingOptions(
            DataRoot: dataRoot,
            OutputDir: outputDir,
            GroupFilter: settings.GroupFilter ?? string.Empty,
            GroupExclude: settings.GroupExclude ?? string.Empty,
            ForcedStrategy: settings.Strategy,
            CentroidDebayerAlg: settings.CentroidDebayer,
            StackDebayerAlg: settings.StackDebayer,
            SnrMin: settings.SnrMin,
            MinStars: settings.MinStars,
            QuadStars: settings.QuadStars,
            // The drizzle's options wherever a drizzle could be chosen: under a stated strategy that is none they are
            // left out, as the verb leaves them out.
            DrizzleOptions: IgnoresDrizzle(settings) ? null : new DrizzleOptions(Pixfrac: settings.DrizzlePixfrac, MinFrameCount: settings.DrizzleMinFrames),
            SplitByPierSide: settings.SplitByPierSide,
            RequireGainMatch: settings.RequireGainMatch,
            HotPixelSigma: settings.HotPixelSigma,
            QualityRejectSigma: settings.QualityRejectSigma,
            RejectLowSigma: settings.RejectLowSigma,
            RejectHighSigma: settings.RejectHighSigma,
            ReferenceFrameHint: settings.ReferenceFrame,
            DisableBayerDrizzle: !settings.BayerDrizzle,
            IncludeIntegrations: settings.IncludeIntegrations,
            // No picture of a master: a result is shown by what shows a result.
            RenderOutputs: MasterRenderOutputs.None,
            LightGroupTemperatureToleranceC: settings.GroupTemperatureTolerance,
            WarpInterpolation: settings.WarpInterpolation,
            IncludeSuspectedCloud: settings.IncludeMaybeCloud,
            RejectCloud: settings.RejectCloud,
            AlignColours: settings.ColourAlign)
        {
            // The kinds the person set, taken by the scan before any group is made.
            Reassigned = FrameReassignment.Sorted(settings.Reassign),
            // The lights the person left out and kept by hand, in the one order the step's key has them.
            RejectedByHand = SortedPlaces(settings.Reject),
            KeptByHand = SortedPlaces(settings.Keep),
            // Never the clear nights this computer keeps: a step follows from its frames and its settings.
            ClearNightReferences = false,
            // The strategy by the frames alone, never by this computer's free memory.
            NominalProbe = true,
            // No master is solved: a solve is a step of its own (the line's --no-plate-solve).
            SolveMaster = false,
            Mosaic = settings.Mosaic,
        };
    }

    /// <summary>What a scan found and left out, in the words the verb prints.</summary>
    public static string ScanLine(ScanSummary scan)
    {
        ArgumentNullException.ThrowIfNull(scan);
        // Always the scanned count; then what was dropped, so a product read again as a light is never invisible.
        var summary = $"scanned: {scan.FramesScanned} FITS";
        if (scan.FinishedMasters > 0)
        {
            summary += $" and {scan.FinishedMasters} finished master(s) of another program";
        }

        if (scan.ProductsSkipped > 0)
        {
            summary += $", ignored {scan.ProductsSkipped} TianWen product(s) (pass --include-integrations to keep)";
        }

        if (scan.RejectionMapsSkipped > 0)
        {
            summary += $", ignored {scan.RejectionMapsSkipped} map sidecar(s)";
        }

        if (scan.SuspectedCloudSkipped > 0)
        {
            summary += $", left out {scan.SuspectedCloudSkipped} suspected-cloud frame(s) named MAYBE_CLOUD_ (pass --include-maybe-cloud to keep)";
        }

        if (scan.ProductsKept > 0)
        {
            summary += $", kept {scan.ProductsKept} integration(s) as input";
        }

        if (scan.KindsFromFolders > 0)
        {
            summary += $", took {scan.KindsFromFolders} frame(s) with no IMAGETYP for what their folder's name says";
        }

        return summary;
    }

    /// <summary>What became of a group, in the words the verb prints.</summary>
    public static string GroupLine(GroupResult group)
    {
        ArgumentNullException.ThrowIfNull(group);
        // The strategy is named as --strategy takes it, with where it came from: an unstated one says what it resolved to.
        var strategy = group.Strategy is { } kind ? $"integrated as {kind} ({group.StrategyFrom}), " : string.Empty;
        return string.IsNullOrEmpty(group.SkipReason)
            ? $"{group.GroupSlug}: {group.FramesMatched}/{group.FramesAttempted} matched, {strategy}wrote {Path.GetFileName(group.MasterFitsPath)} in {group.Elapsed.TotalSeconds:F1}s"
            : $"{group.GroupSlug}: SKIPPED ({group.SkipReason})";
    }

    /// <inheritdoc/>
    public override ImmutableArray<string> CommandLine(StackSettings settings, IReadOnlyList<string> inputs, string output)
        => LineOf(settings, inputs[0], output).ToImmutable();

    /// <summary>
    /// The <c>tianwen stack</c> line that stacks <paramref name="frames"/> into <paramref name="output"/> as
    /// <paramref name="settings"/> say: the step's own, and the start of the comet stack's, which adds its options after.
    /// </summary>
    public static ImmutableArray<string>.Builder LineOf(StackSettings settings, string frames, string output)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var line = ImmutableArray.CreateBuilder<string>();
        // No plate solve (a solve is a step of its own), no picture, never this computer's clear nights and never
        // this computer's free memory in the choice of a strategy.
        line.AddRange(StepCommandLine.Program, "stack", frames, "--output", output, "--no-plate-solve", "--output-format", "none",
            "--no-clear-night-references", "--nominal-host");

        // A setting is on the line wherever it is not the verb's own default, so the line replays what the step ran.
        if (settings.GroupFilter is { } filter)
        {
            line.AddRange("--group-filter", filter);
        }

        if (settings.GroupExclude is { } exclude)
        {
            line.AddRange("--group-exclude", exclude);
        }

        if (settings.GroupTemperatureTolerance != Defaults.GroupTemperatureTolerance)
        {
            line.AddRange("--group-temp-tolerance", StepCommandLine.Number(settings.GroupTemperatureTolerance));
        }

        if (settings.SplitByPierSide)
        {
            line.Add("--split-by-pierside");
        }

        if (settings.Mosaic)
        {
            line.Add("--mosaic");
        }

        if (settings.IncludeMaybeCloud)
        {
            line.Add("--include-maybe-cloud");
        }

        if (settings.IncludeIntegrations)
        {
            line.Add("--include-integrations");
        }

        if (settings.QualityRejectSigma != Defaults.QualityRejectSigma)
        {
            line.AddRange("--quality-reject-sigma", StepCommandLine.Number(settings.QualityRejectSigma));
        }

        if (settings.RejectCloud != Defaults.RejectCloud)
        {
            line.AddRange("--reject-cloud", Word(settings.RejectCloud));
        }

        if (settings.RequireGainMatch != Defaults.RequireGainMatch)
        {
            line.AddRange("--require-gain-match", Word(settings.RequireGainMatch));
        }

        if (settings.CentroidDebayer != Defaults.CentroidDebayer)
        {
            line.AddRange("--centroid-debayer", Word(settings.CentroidDebayer));
        }

        if (settings.SnrMin != Defaults.SnrMin)
        {
            line.AddRange("--snr-min", StepCommandLine.Number(settings.SnrMin));
        }

        if (settings.MinStars != Defaults.MinStars)
        {
            line.AddRange("--min-stars", StepCommandLine.Number(settings.MinStars));
        }

        if (settings.QuadStars != Defaults.QuadStars)
        {
            line.AddRange("--quad-stars", StepCommandLine.Number(settings.QuadStars));
        }

        if (settings.ReferenceFrame is { } reference)
        {
            line.AddRange("--reference-frame", reference);
        }

        if (settings.WarpInterpolation != Defaults.WarpInterpolation)
        {
            line.AddRange("--warp-interpolation", Word(settings.WarpInterpolation));
        }

        if (!settings.ColourAlign)
        {
            line.Add("--no-colour-align");
        }

        if (settings.Strategy is { } strategy)
        {
            line.AddRange("--strategy", Word(strategy));
        }

        if (settings.StackDebayer != Defaults.StackDebayer)
        {
            line.AddRange("--stack-debayer", Word(settings.StackDebayer));
        }

        if (settings.RejectLowSigma is { } low)
        {
            line.AddRange("--reject-low-sigma", StepCommandLine.Number(low));
        }

        if (settings.RejectHighSigma is { } high)
        {
            line.AddRange("--reject-high-sigma", StepCommandLine.Number(high));
        }

        if (settings.HotPixelSigma != Defaults.HotPixelSigma)
        {
            line.AddRange("--hot-pixel-sigma", StepCommandLine.Number(settings.HotPixelSigma));
        }

        if (settings.DrizzlePixfrac != Defaults.DrizzlePixfrac)
        {
            line.AddRange("--drizzle-pixfrac", StepCommandLine.Number(settings.DrizzlePixfrac));
        }

        if (settings.DrizzleMinFrames != Defaults.DrizzleMinFrames)
        {
            line.AddRange("--drizzle-min-frames", StepCommandLine.Number(settings.DrizzleMinFrames));
        }

        // One option for each file, in the one order the step's key has them.
        foreach (var each in FrameReassignment.Sorted(settings.Reassign))
        {
            line.AddRange("--reassign", each.Format());
        }

        foreach (var place in SortedPlaces(settings.Reject))
        {
            line.AddRange("--reject", place);
        }

        foreach (var place in SortedPlaces(settings.Keep))
        {
            line.AddRange("--keep", place);
        }

        if (!settings.BayerDrizzle)
        {
            line.Add("--no-bayer-drizzle");
        }

        return line;
    }

    // An option's value as a word: an enum's name or a switch's state, in lower case as a person types it.
    internal static string Word<T>(T value)
        where T : struct
        => value.ToString()?.ToLowerInvariant() ?? string.Empty;

    /// <inheritdoc/>
    public override ValueTask<NamedResults> RunIntoAsync(StackSettings settings, IReadOnlyList<OperationInput> inputs, string folder, Action<string>? say,
        CancellationToken cancellationToken)
        => RunIntoAsync(settings, inputs, folder, say, progress: null, cancellationToken);

    /// <summary>The verb's routine, with the pipeline's progress turned into one fraction in [0, 1] (<see cref="FractionReports"/>).</summary>
    public override async ValueTask<NamedResults> RunIntoAsync(StackSettings settings, IReadOnlyList<OperationInput> inputs, string folder, Action<string>? say,
        IProgress<double>? progress, CancellationToken cancellationToken)
    {
        if (inputs[0].Path is not { } frames || !Directory.Exists(frames))
        {
            return NamedResults.Refused(OperationOutcome.BadInput($"'{Id}' takes a folder of frames, and {inputs[0].Name} is none"));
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
        var reports = say is null && progress is null ? null : new FractionReports(say is null ? null : new ScanReports(say), progress, progress as IStepReports);
        var pipeline = new StackingPipeline(
            OptionsOf(settings, frames, folder) with { MemoryBudgetBytes = MemoryBudgetBytes, Graded = graded, MastersFolder = inputs[0].MastersFolder },
            pipelineLogger,
            // No plate solve: a solve is a step of its own. Only a mosaic is laid on the sky by the plate solution of one of its lights, and its master keeps the canvas's.
            catalogDb: settings.Mosaic ? catalogDb : null,
            progress: reports,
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
                say?.Invoke(GroupLine(group));
                if (group.MasterFitsPath is not { } master || !string.IsNullOrEmpty(group.SkipReason))
                {
                    skipped.Add($"{group.GroupSlug} ({group.SkipReason})");
                    continue;
                }

                results.Add(new NamedResult(group.GroupSlug, master, BesideOf(master)));
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A set that cannot be stacked is this step's refusal and not the end of the run; what the stack said is
            // the reason, and its stack trace goes to the log.
            pipelineLogger.LogError(ex, "The stack of {Frames} failed", frames);
            return NamedResults.Refused(OperationOutcome.Failed($"the stack of {inputs[0].Name} failed: {ex.Message}"));
        }

        if (results.Count == 0)
        {
            return NamedResults.Refused(OperationOutcome.BadInput(skipped.Count == 0
                ? $"{inputs[0].Name} holds no group of lights to stack"
                : $"no group of {inputs[0].Name} gave a master: {string.Join("; ", skipped)}"));
        }

        return new NamedResults(OperationOutcome.Done, results.ToImmutable());
    }

    // What belongs beside a master and is found by its name: its map sidecars and its manifest, where the run wrote them.
    internal static ImmutableArray<string> BesideOf(string master)
    {
        var beside = ImmutableArray.CreateBuilder<string>();
        beside.AddRange(IntegrationFitsWriter.ExistingSidecarsOf(master));
        if (StackManifest.PathFor(master) is var manifest && File.Exists(manifest))
        {
            beside.Add(manifest);
        }

        return beside.ToImmutable();
    }

    /// <summary>Which run a <see cref="FractionReports"/> turns into one bar: what share of it each phase fills.</summary>
    internal enum FractionScope
    {
        /// <summary>A whole stack: masters, measure, register, integrate.</summary>
        Stack,

        /// <summary>A grading (#2649): the masters and the measure pass.</summary>
        Grade,

        /// <summary>A calibration (#2567): the masters alone.</summary>
        Calibrate,
    }

    /// <summary>
    /// The pipeline's phases as one fraction in [0, 1] that never goes down: each phase has a share, and an item-paced
    /// phase fills its share as its items finish. A night with several groups runs the phases again for each, so a
    /// later group's early phase is held at what was reported already. Also passes the scan line on, tells the step's
    /// stage and where it stands in words (<see cref="IStepReports"/>), and keeps the stage lines (Normal: a phase's start
    /// and end with counts and time) and the item lines (Detailed: what each frame or strip did). Ticks come from many
    /// threads: the fraction is kept with an interlocked maximum, and the stage bookkeeping, which moves once a phase,
    /// behind one short lock that no render thread ever reaches.
    /// </summary>
    internal sealed class FractionReports(IProgress<StackingProgress>? inner, IProgress<double>? fraction, IStepReports? steps = null,
        FractionScope scope = FractionScope.Stack) : IProgress<StackingProgress>
    {
        private long _best;
        private readonly Lock _stage = new();
        private (StackingPhase Phase, string Group)? _current;
        private long _currentStart;
        private int _lastDone;
        private int _lastTotal;
        // Each group's share of the run (StackingProgress.RunShareFrom), told on its first tick; the groups run one after another, but the
        // ticks of one come from many threads.
        private readonly ConcurrentDictionary<string, (double From, double Span)> _runShares = new(StringComparer.Ordinal);

        /// <summary>Closes the stage still open (the pipeline reports nothing after its last phase), so its end line is told.</summary>
        public void Complete()
        {
            lock (_stage)
            {
                CloseStage();
            }
        }

        private void Tell(StackingProgress value, IStepReports reports)
        {
            var phase = value.Phase;
            lock (_stage)
            {
                // Building the masters is one stage whatever set it is on; every other phase is one stage a group.
                var same = _current is { } open && open.Phase == phase && (phase is StackingPhase.BuildingMasters || open.Group == value.GroupSlug);
                if (!same)
                {
                    CloseStage();
                    _current = (phase, value.GroupSlug);
                    _currentStart = Stopwatch.GetTimestamp();
                    _lastDone = 0;
                    _lastTotal = 0;
                    reports.Line(StepLogLevel.Normal, StackProgressWords.StartLine(phase, value.GroupSlug, value.TotalItems));
                }

                if (value.TotalItems > 0)
                {
                    (_lastDone, _lastTotal) = (Math.Max(_lastDone, value.CompletedItems), value.TotalItems);
                }
            }

            if (StackProgressWords.Of(value) is { } words)
            {
                reports.Detail(words);
            }

            if (StackProgressWords.ItemLine(value) is { Length: > 0 } item)
            {
                reports.Line(StepLogLevel.Detailed, item);
            }
        }

        // Says how the open stage ended; held under the stage lock.
        private void CloseStage()
        {
            if (_current is { } open && steps is not null)
            {
                steps.Line(StepLogLevel.Normal, StackProgressWords.EndLine(open.Phase, open.Group, _lastDone, _lastTotal, Stopwatch.GetElapsedTime(_currentStart)));
            }

            _current = null;
        }

        public void Report(StackingProgress value)
        {
            inner?.Report(value);
            if (steps is not null)
            {
                Tell(value, steps);
            }

            if (fraction is null)
            {
                return;
            }

            // The integration's share is split by its own stages, so the bar moves through the combine as the words do
            // and does not stand at the end of the load while the frames are measured and the strips combined.
            // A grading run (#2649) ends after the measure pass, so the masters and the measure share the whole bar; a calibration run
            // (#2567) ends after the masters, which then have the whole bar to themselves.
            var (from, span) = scope switch
            {
                FractionScope.Calibrate => value.Phase switch
                {
                    StackingPhase.BuildingMasters => (0.0, 1.0),
                    _ => (0.0, 0.0),
                },
                FractionScope.Grade => value.Phase switch
                {
                    StackingPhase.Scanning => (0.0, 0.0),
                    StackingPhase.BuildingMasters => (0.0, 0.2),
                    StackingPhase.Measuring => (0.2, 0.8),
                    _ => (0.99, 0.0),
                },
                _ => value switch
            {
                { Phase: StackingPhase.Scanning } => (0.0, 0.0),
                { Phase: StackingPhase.BuildingMasters } => (0.0, 0.1),
                { Phase: StackingPhase.Measuring } => (0.1, 0.2),
                { Phase: StackingPhase.Registering } => (0.3, 0.2),
                { Phase: StackingPhase.Integrating, Integration.Phase: IntegrationPhase.LoadingFrames or IntegrationPhase.Warping } => (0.5, 0.2),
                { Phase: StackingPhase.Integrating, Integration.Phase: IntegrationPhase.Normalizing } => (0.7, 0.05),
                { Phase: StackingPhase.Integrating, Integration.Phase: IntegrationPhase.Integrating } => (0.75, 0.15),
                { Phase: StackingPhase.Integrating, Integration.Phase: IntegrationPhase.Finalizing } => (0.9, 0.0),
                { Phase: StackingPhase.Integrating } => (0.5, 0.4),
                _ => (0.95, 0.0),
                },
            };
            var within = value.TotalItems > 0 ? Math.Clamp(value.CompletedItems / (double)value.TotalItems, 0, 1) : 0.0;
            // Each master fills its own share of the masters' span, weighed by its frames, so the span is not filled by the first master
            // and then held (pilot's review of #2659).
            if (value.Phase == StackingPhase.BuildingMasters && value.RunShareSpan > 0)
            {
                within = value.RunShareFrom + value.RunShareSpan * within;
            }

            var next = Math.Clamp(from + span * within, 0, 1);
            // A group's phases fill the bar from where the masters end to the end, once per group; with more than one group each fills its
            // own share of that span, weighed by its lights, so the first group's end is not the bar's (pilot's review of #2659).
            if (value.RunShareSpan > 0 && value.Phase != StackingPhase.BuildingMasters)
            {
                _runShares[value.GroupSlug] = (value.RunShareFrom, value.RunShareSpan);
            }

            var groupsFrom = scope == FractionScope.Grade ? 0.2 : 0.1;
            if (value.Phase is not (StackingPhase.Scanning or StackingPhase.BuildingMasters) && _runShares.TryGetValue(value.GroupSlug, out var share) && next >= groupsFrom)
            {
                var inGroup = (next - groupsFrom) / (1 - groupsFrom);
                next = Math.Clamp(groupsFrom + (1 - groupsFrom) * (share.From + share.Span * inGroup), 0, 1);
            }
            // The fraction as an integer of millionths, so an interlocked maximum keeps it from going back.
            var scaled = (long)(next * 1_000_000);
            long seen;
            do
            {
                seen = Interlocked.Read(ref _best);
                if (scaled <= seen)
                {
                    return;
                }
            }
            while (Interlocked.CompareExchange(ref _best, scaled, seen) != seen);

            fraction.Report(scaled / 1_000_000.0);
        }
    }

    // The scan's summary alone, said where it is reported: the one report that comes once and from the run's own
    // flow. A frame's and a strip's ticks come from many threads, and a step's lines are no place for them.
    internal sealed class ScanReports(Action<string> say) : IProgress<StackingProgress>
    {
        public void Report(StackingProgress value)
        {
            if (value is { Phase: StackingPhase.Scanning, Scan: { } scan })
            {
                say(ScanLine(scan));
            }
        }
    }
}
