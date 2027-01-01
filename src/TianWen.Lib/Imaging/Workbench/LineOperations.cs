using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Imaging.Stacking;

namespace TianWen.Lib.Imaging.Workbench;

/// <summary>
/// The two lines of a colour camera's picture taken apart, for one taken through a filter that passes both (#535): green and blue see some of the
/// hydrogen (or sulphur) and red a little of the oxygen, and that comes out (<see cref="LineLeak"/>, <see cref="Image.WithLinesApart"/>).
/// <c>image separate-lines</c> calls this.
/// </summary>
/// <remarks>
/// It works on the linear picture, where one colour's light adds to another's, so it stands before the stretch. It needs the camera, a filter whose curve is
/// known and the white balance measured on the stars, and says which of them is missing.
/// </remarks>
public sealed class SeparateLinesOperation : Operation<SeparateLinesSettings>
{
    /// <summary>The operation's id.</summary>
    public const string Id = "separate-lines";

    /// <summary>What a panel calls <see cref="SeparateLinesSettings.Optional"/>, and a refusal names.</summary>
    public const string OptionalLabel = "Go on with them mixed";

    /// <inheritdoc/>
    public override OperationDescription Description { get; } = new(
        Id,
        Version: 1,
        Title: "Lines apart",
        Verb: "image separate-lines",
        OperationOutputKind.Stored,
        ExtraInputs: [],
        Settings:
        [
            new OperationSetting("optional", "Where it is not known what its colours see of each other's line (a camera or a filter with no known curve, no white balance "
                + "measured from its stars), leave the picture as it is and go on. Off, the step says what is missing and stops.") { Label = OptionalLabel, Everyday = true },
        ])
    {
        Summary = "Takes out of each colour what the camera saw of the other line, for a linear picture taken through a filter that passes hydrogen (or sulphur) and oxygen.",
    };

    /// <inheritdoc/>
    protected override JsonTypeInfo<SeparateLinesSettings> SettingsInfo => OperationSettingsJsonContext.Default.SeparateLinesSettings;

    /// <inheritdoc/>
    public override ImmutableArray<string> CommandLine(SeparateLinesSettings settings, IReadOnlyList<string> inputs, string output)
    {
        ImmutableArray<string> line = [StepCommandLine.Program, "image", "separate-lines", inputs[0], "-o", output];
        return settings.Optional ? line.Add("--optional") : line;
    }

    /// <inheritdoc/>
    public override async ValueTask<OperationOutcome> RunAsync(SeparateLinesSettings settings, IReadOnlyList<OperationInput> inputs, string outputPath, Action<string>? say,
        CancellationToken cancellationToken)
    {
        var input = inputs[0];
        // As a master, so that the border no frame reached has no data: a share of the skies would come out of its zeros, and a later step would take it for sky.
        if (!input.TryReadMaster(out var picture, out var wcs, out var refusal))
        {
            return OperationOutcome.BadInput(refusal);
        }

        if (picture.IsCfaMosaic)
        {
            return OperationOutcome.BadInput($"{input.Name} is a raw colour mosaic: debayer it first (image debayer)");
        }

        var (read, why) = await LineLeak.OfAsync(picture.ImageMeta, picture.ChannelCount, cancellationToken);
        if (read is not { } curves)
        {
            if (settings.Optional)
            {
                OperationOutput.WriteWithCounts(picture, outputPath, wcs, input);
                say?.Invoke($"{input.Name} goes on with its lines mixed: {why}");
                say?.Invoke($"wrote {outputPath}");
            }

            picture.Release();
            return settings.Optional
                ? OperationOutcome.Done
                : OperationOutcome.BadInput($"{input.Name}: {why}. To go on with the picture as it is, switch \"{OptionalLabel}\" on (--optional)");
        }

        var leak = curves.NoMoreThanIn(picture);
        var apart = picture.WithLinesApart(leak);
        OperationOutput.WriteWithCounts(apart, outputPath, wcs, input);
        say?.Invoke($"{input.Name}: {leak.Words}");
        if (leak.Words != curves.Words)
        {
            say?.Invoke($"by the curves of its camera it would be more ({curves.Words}), but somewhere the picture shows less, so its white balance is not quite right");
        }

        if (Image.DetectPreStretched(picture.ScaleFloatValuesToUnit()))
        {
            say?.Invoke("the image looks stretched, and this step is made for a linear one: run it before the stretch");
        }

        apart.Release();
        picture.Release();
        say?.Invoke($"wrote {outputPath}");
        return OperationOutcome.Done;
    }
}

/// <summary>
/// The lines of a stretched picture made equally bright, so that a palette shows them all: the way of Bill Blanshan's and Mike Cranfield's
/// NarrowbandNormalization (<see cref="Image.WithLinesEquallyBright"/>). <c>image normalize-lines</c> calls this.
/// </summary>
/// <remarks>It stands between the stretch and the palette. For three mono masters it is what brings a made-up SHO out of its green.</remarks>
public sealed class NormalizeLinesOperation : ToneOperation<NormalizeLinesSettings>
{
    /// <summary>The operation's id.</summary>
    public const string Id = "normalize-lines";

    /// <inheritdoc/>
    public override OperationDescription Description { get; } = new(
        Id,
        Version: 1,
        Title: "Lines equally bright",
        Verb: "image normalize-lines",
        OperationOutputKind.Stored,
        ExtraInputs: [],
        Settings:
        [
            new OperationSetting("strength", "How far the other lines are brought to hydrogen's brightness: 1 all the way, 0.5 halfway.") { Everyday = true },
            new OperationSetting("hydrogen", "The colour that holds hydrogen, the line the others are measured by: red behind a colour camera's filter, green in a made-up SHO.")
                { Label = "Hydrogen is" },
        ])
    {
        Summary = "Makes oxygen (and sulphur) as bright as hydrogen in a stretched picture by a curve for each line, a weaker one lifted and a stronger one brought down. A look, not a measurement.",
    };

    /// <inheritdoc/>
    protected override JsonTypeInfo<NormalizeLinesSettings> SettingsInfo => OperationSettingsJsonContext.Default.NormalizeLinesSettings;

    /// <inheritdoc/>
    public override string? Refusal(NormalizeLinesSettings settings)
        => !(double.IsFinite(settings.Strength) && settings.Strength is >= 0 and <= 1) ? "the strength is from 0 to 1"
            : settings.Strength == 0 ? "a strength of 0 leaves the lines as they are"
            : null;

    /// <inheritdoc/>
    public override ImmutableArray<string> CommandLine(NormalizeLinesSettings settings, IReadOnlyList<string> inputs, string output)
        => [StepCommandLine.Program, "image", "normalize-lines", inputs[0], "-o", output,
            "--strength", StepCommandLine.Number(settings.Strength), "--hydrogen", settings.Hydrogen.ToString().ToLowerInvariant()];

    /// <inheritdoc/>
    protected override ValueTask ReadyAsync(CancellationToken cancellationToken) => FilterCurveDatabase.LoadAsync(cancellationToken);

    /// <inheritdoc/>
    protected override bool TryApply(NormalizeLinesSettings settings, Image unit, [NotNullWhen(true)] out Image? result, out string words)
    {
        if (unit.ChannelCount < 3)
        {
            (result, words) = (null, "it is not colour, so it holds one line only");
            return false;
        }

        result = unit.WithLinesEquallyBright(settings.Hydrogen, settings.Strength, PassesTwoLines(unit.ImageMeta), out var lifts);
        words = string.Join(", ", lifts.Select(static lift => lift.Colour.ToString().ToLowerInvariant() + lift switch
        {
            { Lift: 1 } => " left as it is",
            // Brighter than hydrogen, as oxygen is in many planetary nebulae: the same curve darkens it.
            { Lift: < 1 } => FormattableString.Invariant($" brought down to {lift.Lift:F2} times at its sky (it was the brighter of the two)"),
            { Held: true } => FormattableString.Invariant($" lifted {lift.Lift:F1} times at its sky (no further, or its noise would be all there is to see)"),
            _ => FormattableString.Invariant($" lifted {lift.Lift:F1} times at its sky"),
        }));
        return true;
    }

    /// <inheritdoc/>
    protected override async ValueTask<string?> RemarkAsync(Image image, CancellationToken cancellationToken)
    {
        var meta = image.ImageMeta;
        // A product's name that no curve answers to: whether its green and blue hold one line cannot be told, so they were not taken for one. A picture that states
        // no filter reads back as "Unknown", which names no product.
        if (!PassesTwoLines(meta) && meta.Filter is { IsUnknown: true, RawName: { Length: > 0 } name } && name != meta.Filter.DisplayName && !FilterCurveDatabase.TryMatchFilter(name, out _))
        {
            return $"its filter ({name}) is not one whose curve is known here, so green and blue were not taken for one line; behind a filter for two lines they hold the same one";
        }

        return !meta.LinesApart && await MasterPreviewRenderer.IsLineSelectiveAsync(meta, image.ChannelCount, cancellationToken)
            ? "its green still holds what the camera saw of hydrogen: image separate-lines takes that out of the linear picture, before the stretch"
            : null;
    }

    // One colour picture of two lines: its green and its blue hold the same one. A filter named by its lines says so itself; a product's name says
    // nothing, and there the curves do.
    private static bool PassesTwoLines(in ImageMeta meta)
        => meta.LinesApart
            || ((meta.Filter.Bandpass & Bandpass.OIII) != 0 && (meta.Filter.Bandpass & (Bandpass.Ha | Bandpass.SII)) != 0)
            || LineLeak.PassesTwoLines(meta);
}
