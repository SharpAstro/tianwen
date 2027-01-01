using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using TianWen.Lib.Imaging.Grading;
using TianWen.Lib.Imaging.Stacking;

namespace TianWen.Lib.Imaging.Workbench;

// Every settings property is settable and carries its default (see OperationSettings.cs).

/// <summary>
/// The settings of <see cref="GradeOperation"/>: the stack's settings that say which lights there are, how they are calibrated and measured,
/// and how they are judged (#2649). Each has the stack's own default and name, so a grading and the stack after it read the lights alike.
/// </summary>
public sealed record GradeSettings
{
    private static readonly StackSettings Stack = new();

    /// <summary>Grade only the groups whose name holds this; left out, every group.</summary>
    public string? GroupFilter { get; set; }

    /// <summary>Leave out the groups whose name holds this; left out, none.</summary>
    public string? GroupExclude { get; set; }

    /// <summary>How far apart in sensor temperature, in degrees, two lights of one target may be and still be one group.</summary>
    public double GroupTemperatureTolerance { get; set; } = Stack.GroupTemperatureTolerance;

    /// <summary>Each side of the meridian is a group of its own.</summary>
    public bool SplitByPierSide { get; set; } = Stack.SplitByPierSide;

    /// <summary>The lights show the panels of a mosaic: they are one group, and each is judged against those that show its panel.</summary>
    public bool Mosaic { get; set; } = Stack.Mosaic;

    /// <summary>Take the lights a capture session named as maybe cloud too.</summary>
    public bool IncludeMaybeCloud { get; set; } = Stack.IncludeMaybeCloud;

    /// <summary>Take the masters of an earlier stack as lights: a mosaic's second stage.</summary>
    public bool IncludeIntegrations { get; set; } = Stack.IncludeIntegrations;

    /// <summary>How far past the group's typical light a light may be before it is left out, in sigma; 0 leaves none out for quality.</summary>
    public float QualityRejectSigma { get; set; } = Stack.QualityRejectSigma;

    /// <summary>Leave out the lights taken through cloud or in twilight.</summary>
    public bool RejectCloud { get; set; } = Stack.RejectCloud;

    /// <summary>Refuse a dark whose gain is known and is not the lights'.</summary>
    public bool RequireGainMatch { get; set; } = Stack.RequireGainMatch;

    /// <summary>Changes nothing, as the stack's (<see cref="StackSettings.CentroidDebayer"/>).</summary>
    public DebayerAlgorithm CentroidDebayer { get; set; } = Stack.CentroidDebayer;

    /// <summary>The faintest star counted, as signal over noise.</summary>
    public float SnrMin { get; set; } = Stack.SnrMin;

    /// <summary>Under this many stars the search runs again, fainter.</summary>
    public int MinStars { get; set; } = Stack.MinStars;

    /// <summary>The kinds the person set for files of the folder, taken before any group is made.</summary>
    public ImmutableArray<FrameReassignment> Reassign { get; set; } = [];

    /// <summary>These settings as the stack's, every setting this does not have at the stack's default.</summary>
    public StackSettings AsStack() => new()
    {
        GroupFilter = GroupFilter,
        GroupExclude = GroupExclude,
        GroupTemperatureTolerance = GroupTemperatureTolerance,
        SplitByPierSide = SplitByPierSide,
        Mosaic = Mosaic,
        IncludeMaybeCloud = IncludeMaybeCloud,
        IncludeIntegrations = IncludeIntegrations,
        QualityRejectSigma = QualityRejectSigma,
        RejectCloud = RejectCloud,
        RequireGainMatch = RequireGainMatch,
        CentroidDebayer = CentroidDebayer,
        SnrMin = SnrMin,
        MinStars = MinStars,
        Reassign = Reassign,
    };
}

/// <summary>One group of a grading: its lights and the lines the quality gate drew over them.</summary>
public sealed class GradeFindingGroup
{
    /// <summary>The group's name, as the stack names its master.</summary>
    public string Slug { get; set; } = string.Empty;

    /// <summary>The lines the quality gate drew; null where no gate ran (too few lights, or the gate off).</summary>
    public ManifestGateLimits? Limits { get; set; }

    /// <summary>Every light of the group, what it measured and the verdict.</summary>
    public List<MeasuredLight> Lights { get; set; } = [];
}

/// <summary>
/// What a Grade step found (#2649), kept in the step store as one small file: every light of every group with its numbers and its verdict.
/// Inspect draws from it and the stack after it takes its verdicts, so an open never grades again.
/// </summary>
public sealed class GradeFinding
{
    /// <summary>The file's form; a later form is read by a later reader.</summary>
    public int Version { get; set; } = 1;

    /// <summary>The groups, in the order the stack makes them.</summary>
    public List<GradeFindingGroup> Groups { get; set; } = [];

    /// <summary>The quality cut the grading drew its lines with, in spreads; 0 cut none. A stack after it that judges a group itself
    /// (<see cref="GradeVerdicts"/>) cuts with this.</summary>
    public float QualityRejectSigma { get; set; } = new GradeSettings().QualityRejectSigma;

    /// <summary>Whether the grading left out the lights taken through cloud or in twilight; a stack after it that judges a group itself does the same.</summary>
    public bool RejectCloud { get; set; } = new GradeSettings().RejectCloud;

    /// <summary>Every light, by its place inside the frames folder. Not written: the groups hold them, and the file holds each once.</summary>
    [JsonIgnore]
    public IEnumerable<MeasuredLight> Lights => Groups.SelectMany(static group => group.Lights);

    /// <summary>The grade of every light that gave one, by place: what Inspect shows before a stack.</summary>
    public ImmutableDictionary<string, LightGrade> GradesByPlace()
        => Lights.Where(static light => light.Grade is not null)
            .ToImmutableDictionary(static light => light.Place, static light => light.Grade ?? default, StringComparer.OrdinalIgnoreCase);

    /// <summary>What each light's grade reads as among the graded lights of its group, by place: the word the frames panel shows
    /// (<see cref="CaptureDetection.VerdictsByGroup"/>, the one judge).</summary>
    public IReadOnlyDictionary<string, DetectedGrade> Verdicts()
        => CaptureDetection.VerdictsByGroup(Lights.Where(static light => light.Grade is not null)
            .Select(static light => (light.Group, light.Place, light.Grade ?? default)));

    /// <summary>What the stack after it takes (<see cref="StackingOptions.Graded"/>): every light's gate reasons and why it was left out, by place, and each group's lines.</summary>
    public GradeVerdicts ToVerdicts()
        => new(
            Lights.ToImmutableDictionary(static light => FrameReassignment.Normalise(light.Place), static light => new GradedLight(light.Group, light.Gate, light.LeftOut), StringComparer.OrdinalIgnoreCase),
            Groups.Where(static group => group.Limits is not null)
                .ToImmutableDictionary(static group => group.Slug, static group => group.Limits ?? throw new InvalidOperationException(), StringComparer.Ordinal),
            QualityRejectSigma,
            RejectCloud);

    /// <summary>Writes the finding to <paramref name="path"/>, whole or not at all.</summary>
    public void Write(string path)
    {
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(this, GradeFindingJsonContext.Default.GradeFinding));
        File.Move(temp, path, overwrite: true);
    }

    /// <summary>The finding in <paramref name="path"/>, or null when the file is not there or holds none.</summary>
    public static GradeFinding? Read(string path)
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize(File.ReadAllText(path), GradeFindingJsonContext.Default.GradeFinding) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>The finding's JSON, NaN by name where a light gave no number.</summary>
[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    UseStringEnumConverter = true,
    NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals)]
[JsonSerializable(typeof(GradeFinding))]
public sealed partial class GradeFindingJsonContext : JsonSerializerContext
{
}

/// <summary>
/// Grade (#2649): every light of a folder of frames calibrated and measured by the stack's own measure pass, and judged by the stack's own
/// judges (the quality gate, the cloud judge), with nothing registered or integrated. It writes no pixels: its finding (<see cref="GradeFinding"/>)
/// is kept in the store, and what it hands on is the folder with the finding, which the stack after it takes in place of judging again.
/// </summary>
/// <remarks>
/// The verb is <c>tianwen stack --grade-only</c>, whose output is the finding's file. The person's hand rejects and keeps are the stack's
/// settings and are no part of this step's key: a reject never grades again, and the stack applies them over the finding.
/// </remarks>
public sealed class GradeOperation(ILogger<StackingPipeline>? logger = null) : FindingOperation<GradeSettings>
{
    /// <summary>The operation's id.</summary>
    public const string Id = "grade";

    /// <inheritdoc/>
    /// <remarks>Version 3 (2026-12-22): a frame that states no <c>IMAGETYP</c> is what its folder's name says
    /// (<see cref="FolderFrameKind"/>), two cameras' frames never share a master or a group (<see cref="MasterGroupKey.Camera"/>), and a flat is
    /// made again when its bias or dark flats are other frames (<see cref="MasterSet.Pedestal"/>), so a light is judged in another group or on
    /// other masters. Version 4 (2026-12-29, #590, #682): the flat is chosen by its night and another program's finished masters are candidates, as
    /// in <see cref="StackOperation"/>'s version 11, so a light is judged on other masters again. Version 5 (2026-12-29): no flat of another known filter, as in its
    /// version 12. Version 6 (2026-12-30): the flat by its f-number too, as in its version 15. Version 7 (2027-01-02): the gate's lines lie at least a tenth off the usual width and length
    /// (<see cref="FrameQualityFilter.LeastSpread"/>), as in its version 26.</remarks>
    public override OperationDescription Description { get; } = new(
        Id,
        Version: 7,
        Title: "Grade",
        Verb: "stack",
        OperationOutputKind.Finding,
        ExtraInputs: [],
        Settings:
        [
            new OperationSetting("groupFilter", "Grade only the groups whose name holds this; left out, every group.") { Label = "Only groups named" },
            new OperationSetting("groupExclude", "Leave out the groups whose name holds this; left out, none.") { Label = "Leave out groups named" },
            new OperationSetting("groupTemperatureTolerance", "How far apart in sensor temperature, in degrees, two lights of one target may be and still be one group.") { Label = "Temperature tolerance (°C)" },
            new OperationSetting("splitByPierSide", "Each side of the meridian is a group of its own.") { Label = "Each side of the meridian apart" },
            new OperationSetting("mosaic", "The lights show the panels of a mosaic: they are one group, whatever object each of them names, and each is judged against those that show its panel.") { Label = "One picture of a mosaic" },
            new OperationSetting("includeMaybeCloud", "Take the lights a capture session named as maybe cloud too.") { Label = "Take maybe-cloud lights" },
            new OperationSetting("includeIntegrations", "Take the masters of an earlier stack as lights: a mosaic's second stage.") { Label = "Take earlier masters as lights" },
            new OperationSetting("qualityRejectSigma", "How far, in sigma, a light may be worse than its group's typical light before it is left out; 0 leaves none out for quality.") { Label = "Quality cut (sigma)" },
            new OperationSetting("rejectCloud", "Leave out the lights taken through cloud or in twilight.") { Label = "Leave out cloud and twilight" },
            new OperationSetting("requireGainMatch", "Refuse a dark whose gain is known and is not the lights'.") { Label = "Darks must match the gain" },
            new OperationSetting("centroidDebayer", "Changes nothing: a light's stars are found on the photo as the camera took it, before any colour is made of it. Kept for projects and command lines that state it.") { Label = "Debayer algorithm for stars" },
            new OperationSetting("snrMin", "The faintest star counted, as signal to noise.") { Label = "Faintest star (signal to noise)" },
            new OperationSetting("minStars", "Under this many stars the search runs again, fainter.") { Label = "Fewest stars before a deeper search" },
            new OperationSetting("reassign", "The kinds set by hand for files of the folder.") { Label = "Kinds set by hand" },
        ])
    {
        Summary = "Calibrates each light, measures its stars and sky, and judges it against the others of its group: soft, trailed or too few stars, cloud, twilight.",
        TakesFrameSet = true,
        FileEnding = ".json",
    };

    /// <inheritdoc/>
    protected override JsonTypeInfo<GradeSettings> SettingsInfo => OperationSettingsJsonContext.Default.GradeSettings;

    /// <inheritdoc/>
    public override string? Refusal(GradeSettings settings)
        => new StackOperation().Refusal(settings.AsStack());

    /// <inheritdoc/>
    public override ImmutableArray<string> CommandLine(GradeSettings settings, IReadOnlyList<string> inputs, string output)
    {
        var line = StackOperation.LineOf(settings.AsStack(), inputs[0], output);
        line.Add("--grade-only");
        return line.ToImmutable();
    }

    /// <inheritdoc/>
    public override ValueTask<OperationOutcome> FindAsync(GradeSettings settings, IReadOnlyList<OperationInput> inputs, string findingPath, Action<string>? say,
        CancellationToken cancellationToken)
        => FindAsync(settings, inputs, findingPath, say, progress: null, cancellationToken);

    /// <summary>The grading: the stack's measure pass over every group, judged, and the finding written to <paramref name="findingPath"/>.</summary>
    public override async ValueTask<OperationOutcome> FindAsync(GradeSettings settings, IReadOnlyList<OperationInput> inputs, string findingPath, Action<string>? say,
        IProgress<double>? progress, CancellationToken cancellationToken)
    {
        if (inputs[0].Path is not { } frames || !Directory.Exists(frames))
        {
            return OperationOutcome.BadInput($"'{Id}' takes a folder of frames, and {inputs[0].Name} is none");
        }

        // The run builds the calibration masters it needs into a folder of its own beside the finding, taken away after: Calibrate as a
        // step of its own (#2567) is what keeps them.
        var work = findingPath + ".work";
        ILogger pipelineLogger = logger is null ? NullLogger.Instance : logger;
        var reports = say is null && progress is null ? null
            : new StackOperation.FractionReports(say is null ? null : new StackOperation.ScanReports(say), progress, progress as IStepReports, StackOperation.FractionScope.Grade);
        var pipeline = new StackingPipeline(
            StackOperation.OptionsOf(settings.AsStack(), frames, work) with { MeasureOnly = true, MastersFolder = inputs[0].MastersFolder },
            pipelineLogger,
            catalogDb: null,
            progress: reports,
            external: null);
        var finding = new GradeFinding { QualityRejectSigma = settings.QualityRejectSigma, RejectCloud = settings.RejectCloud };
        var started = System.Diagnostics.Stopwatch.StartNew();
        say?.Invoke($"grading the lights of {inputs[0].Name}");
        try
        {
            await foreach (var group in pipeline.RunAsync(cancellationToken))
            {
                if (!string.IsNullOrEmpty(group.SkipReason))
                {
                    say?.Invoke($"{group.GroupSlug}: not graded ({group.SkipReason})");
                    continue;
                }

                finding.Groups.Add(new GradeFindingGroup { Slug = group.GroupSlug, Limits = group.GateLimits, Lights = [.. group.Measured] });
                say?.Invoke($"{group.GroupSlug}: {group.Measured.Count(static l => l.Kept)} of {group.Measured.Length} lights kept, graded in {group.Elapsed.TotalSeconds:F0} s");
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            pipelineLogger.LogError(ex, "The grading of {Frames} failed", frames);
            return OperationOutcome.Failed($"the grading of {inputs[0].Name} failed: {ex.Message}");
        }
        finally
        {
            try
            {
                if (Directory.Exists(work))
                {
                    Directory.Delete(work, recursive: true);
                }
            }
            catch (IOException ex)
            {
                pipelineLogger.LogWarning(ex, "The grading's work folder {Work} was not taken away", work);
            }
        }

        if (finding.Groups.Count == 0)
        {
            return OperationOutcome.BadInput($"{inputs[0].Name} holds no group of lights to grade");
        }

        try
        {
            finding.Write(findingPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return OperationOutcome.Failed($"the grading could not be written to {findingPath}: {ex.Message}");
        }

        say?.Invoke($"graded {finding.Lights.Count()} lights in {started.Elapsed.TotalSeconds:F0} s");
        return OperationOutcome.Done;
    }

    /// <inheritdoc/>
    public override OperationInput Apply(GradeSettings settings, IReadOnlyList<OperationInput> inputs, string findingPath)
        => inputs[0].WithGrades(findingPath);

    /// <inheritdoc/>
    public override OperationOutcome Write(GradeSettings settings, IReadOnlyList<OperationInput> inputs, string findingPath, string outputPath)
    {
        File.Copy(findingPath, outputPath, overwrite: true);
        return OperationOutcome.Done;
    }

    /// <summary>The verb's routine (<c>tianwen stack --grade-only</c>): the grading, its finding written to <paramref name="outputPath"/>.</summary>
    public override ValueTask<OperationOutcome> RunAsync(GradeSettings settings, IReadOnlyList<OperationInput> inputs, string outputPath, Action<string>? say,
        CancellationToken cancellationToken)
        => FindAsync(settings, inputs, outputPath, say, progress: null, cancellationToken);
}
