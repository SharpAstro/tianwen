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
/// What the tone steps share (#2282): the image is read on its unit scale, as their curves take [0, 1], the step's curve runs, and
/// the result is written on the scale the image came in, its plate solution with it.
/// </summary>
/// <remarks>
/// They are made for a stretched image: each measures itself against the sky and white. A linear image's sky is a thousandth of white, so
/// there is little for them to act on, and the step says so; it does not refuse, since whether an image is stretched is read off its pixels
/// and can be read wrong.
/// </remarks>
public abstract class ToneOperation<TSettings> : Operation<TSettings> where TSettings : class, new()
{
    /// <summary>The step's curve over <paramref name="unit"/>, an image on a unit scale, with what it did in words; or false with why it cannot.</summary>
    protected abstract bool TryApply(TSettings settings, Image unit, [NotNullWhen(true)] out Image? result, out string words);

    /// <summary>What <see cref="TryApply"/> needs loaded before it can run; nothing for most.</summary>
    protected virtual ValueTask ReadyAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;

    /// <summary>What a person should know of <paramref name="image"/> beside this step's result, as a whole line; null where there is nothing to say.</summary>
    protected virtual ValueTask<string?> RemarkAsync(Image image, CancellationToken cancellationToken) => ValueTask.FromResult<string?>(null);

    /// <inheritdoc/>
    public override async ValueTask<OperationOutcome> RunAsync(TSettings settings, IReadOnlyList<OperationInput> inputs, string outputPath, Action<string>? say,
        CancellationToken cancellationToken)
    {
        var input = inputs[0];
        if (!input.TryRead(out var image, out var wcs, out var refusal))
        {
            return OperationOutcome.BadInput(refusal);
        }

        if (image.IsCfaMosaic)
        {
            return OperationOutcome.BadInput($"{input.Name} is a raw colour mosaic: debayer it first (image debayer)");
        }

        var unit = image.ScaleFloatValuesToUnit();
        await ReadyAsync(cancellationToken);
        if (!TryApply(settings, unit, out var result, out var words))
        {
            return OperationOutcome.BadInput($"{input.Name}: {words}");
        }

        OperationOutput.Write(result.WithObservedRange().BackOnTheScaleOf(image), outputPath, wcs);
        say?.Invoke($"{input.Name}: {words}");
        if (!Image.DetectPreStretched(unit))
        {
            say?.Invoke("the image looks linear, and this step is made for a stretched one (image stretch)");
        }
        if (await RemarkAsync(image, cancellationToken) is { } remark)
        {
            say?.Invoke(remark);
        }
        say?.Invoke($"wrote {outputPath}");
        return OperationOutcome.Done;
    }
}

/// <summary>
/// A colour image's colours made stronger or weaker about each pixel's own brightness (<see cref="Image.SaturateSignal"/>, or
/// <see cref="Image.Saturate"/> everywhere). <c>image saturate</c> calls this.
/// </summary>
/// <remarks>
/// By default the sky and the star cores are left alone, through the mask the viewer's Tone popover and <c>image render --saturation</c>
/// use (<see cref="Image.FinishMask"/>): a sky's colour is mostly noise, and stronger colour there is stronger noise.
/// </remarks>
public sealed class SaturateOperation : ToneOperation<SaturateSettings>
{
    /// <summary>The operation's id.</summary>
    public const string Id = "saturate";

    /// <summary>The strongest colour asked for: past this every colour is at the edge of what an image holds.</summary>
    public const float MaxAmount = 10f;

    /// <inheritdoc/>
    public override OperationDescription Description { get; } = new(
        Id,
        Version: 2,
        Title: "Saturation",
        Verb: "image saturate",
        OperationOutputKind.Stored,
        ExtraInputs: [],
        Settings:
        [
            new OperationSetting("amount", "How strong the colours are made: 1 leaves them, 2 doubles them, 0 makes the image grey.") { Everyday = true },
            new OperationSetting("everywhere", "Change the sky and the star cores too. Off, they keep their colour, so the sky's colour noise stays as it is."),
        ])
    {
        Summary = "Makes the colours of a stretched image stronger or weaker, leaving the sky and the star cores alone.",
    };

    /// <inheritdoc/>
    protected override JsonTypeInfo<SaturateSettings> SettingsInfo => OperationSettingsJsonContext.Default.SaturateSettings;

    /// <inheritdoc/>
    public override string? Refusal(SaturateSettings settings)
        => !(float.IsFinite(settings.Amount) && settings.Amount is >= 0f and <= MaxAmount) ? FormattableString.Invariant($"the amount is from 0 to {MaxAmount}")
            : settings.Amount == 1f ? "an amount of 1 leaves the colours as they are"
            : null;

    /// <inheritdoc/>
    public override ImmutableArray<string> CommandLine(SaturateSettings settings, IReadOnlyList<string> inputs, string output)
    {
        ImmutableArray<string> line = [StepCommandLine.Program, "image", "saturate", inputs[0], "-o", output, "--amount", StepCommandLine.Number(settings.Amount)];
        return settings.Everywhere ? line.Add("--everywhere") : line;
    }

    /// <inheritdoc/>
    protected override bool TryApply(SaturateSettings settings, Image unit, [NotNullWhen(true)] out Image? result, out string words)
    {
        if (unit.ChannelCount < 3)
        {
            (result, words) = (null, "it is not colour, so it has no saturation to change");
            return false;
        }

        result = settings.Everywhere ? unit.Saturate(settings.Amount) : unit.SaturateSignal(settings.Amount, unit.EstimateBackgroundPeak());
        words = FormattableString.Invariant($"colours {settings.Amount:0.##} times as strong{(settings.Everywhere ? " everywhere" : ", the sky and the star cores left alone")}");
        return true;
    }
}

/// <summary>
/// The brightest parts brought down softly, so detail near white shows again (<see cref="Image.CompressHighlights"/>, the enhance's
/// <see cref="Enhancement.CompressHighlightsStep"/>). <c>image compress-highlights</c> calls this.
/// </summary>
public sealed class CompressHighlightsOperation : ToneOperation<CompressHighlightsSettings>
{
    /// <summary>The operation's id.</summary>
    public const string Id = "compress-highlights";

    /// <inheritdoc/>
    public override OperationDescription Description { get; } = new(
        Id,
        Version: 1,
        Title: "Compress highlights",
        Verb: "image compress-highlights",
        OperationOutputKind.Stored,
        ExtraInputs: [],
        Settings:
        [
            new OperationSetting("amount", "How far the brightest parts come down: at 1, white ends halfway between the knee and white.") { Everyday = true },
            new OperationSetting("knee", "Where it starts, from above 0 to below 1: everything darker stays as it is."),
        ])
    {
        Summary = "Brings the brightest parts of a stretched image down softly, so a bright core shows its detail.",
    };

    /// <inheritdoc/>
    protected override JsonTypeInfo<CompressHighlightsSettings> SettingsInfo => OperationSettingsJsonContext.Default.CompressHighlightsSettings;

    /// <inheritdoc/>
    public override string? Refusal(CompressHighlightsSettings settings)
        => !(double.IsFinite(settings.Amount) && settings.Amount > 0) ? "the amount is above 0"
            : !(settings.Knee is > 0 and < 1) ? "the knee is above 0 and below 1"
            : null;

    /// <inheritdoc/>
    public override ImmutableArray<string> CommandLine(CompressHighlightsSettings settings, IReadOnlyList<string> inputs, string output)
        => [StepCommandLine.Program, "image", "compress-highlights", inputs[0], "-o", output,
            "--amount", StepCommandLine.Number(settings.Amount), "--knee", StepCommandLine.Number(settings.Knee)];

    /// <inheritdoc/>
    protected override bool TryApply(CompressHighlightsSettings settings, Image unit, [NotNullWhen(true)] out Image? result, out string words)
    {
        result = unit.CompressHighlights(settings.Knee, settings.Amount);
        words = FormattableString.Invariant($"highlights above {settings.Knee:0.###} compressed, white now at {Image.ApplyHdr(1f, (float)settings.Amount, (float)settings.Knee):0.###}");
        return true;
    }
}

/// <summary>
/// The sky made darker, the rest of the picture left about where it is (<see cref="Image.ReduceBackground"/>, the enhance's
/// <see cref="Enhancement.BackgroundReduceStep"/>). <c>image reduce-background</c> calls this.
/// </summary>
public sealed class ReduceBackgroundOperation : ToneOperation<ReduceBackgroundSettings>
{
    /// <summary>The operation's id.</summary>
    public const string Id = "reduce-background";

    /// <inheritdoc/>
    public override OperationDescription Description { get; } = new(
        Id,
        Version: 1,
        Title: "Darken the sky",
        Verb: "image reduce-background",
        OperationOutputKind.Stored,
        ExtraInputs: [],
        Settings:
        [
            new OperationSetting("keep", "The share of its brightness the sky keeps, from above 0 to below 1: 0.36 brings a sky at 0.25 down to 0.09.") { Everyday = true },
            new OperationSetting("sky", "How bright the sky is now, above 0 and below 0.5. Left out, the brightness most pixels have."),
        ])
    {
        Summary = "Makes the sky of a stretched image darker and leaves what is brighter than the middle about where it is.",
    };

    /// <inheritdoc/>
    protected override JsonTypeInfo<ReduceBackgroundSettings> SettingsInfo => OperationSettingsJsonContext.Default.ReduceBackgroundSettings;

    /// <inheritdoc/>
    public override string? Refusal(ReduceBackgroundSettings settings)
        => !(settings.Keep is > 0 and < 1) ? "the share of its brightness the sky keeps is above 0 and below 1"
            : settings.Sky is { } sky && !(sky is > 0 and < 0.5) ? "the sky's brightness is above 0 and below 0.5"
            : null;

    /// <inheritdoc/>
    public override ImmutableArray<string> CommandLine(ReduceBackgroundSettings settings, IReadOnlyList<string> inputs, string output)
    {
        ImmutableArray<string> line = [StepCommandLine.Program, "image", "reduce-background", inputs[0], "-o", output, "--keep", StepCommandLine.Number(settings.Keep)];
        return settings.Sky is { } sky ? line.AddRange("--sky", StepCommandLine.Number(sky)) : line;
    }

    /// <inheritdoc/>
    protected override bool TryApply(ReduceBackgroundSettings settings, Image unit, [NotNullWhen(true)] out Image? result, out string words)
    {
        var sky = settings.Sky ?? unit.EstimateBackgroundPeak();
        if (sky >= 0.5)
        {
            (result, words) = (null, FormattableString.Invariant($"most of it is at {sky:0.###} of white, which is no sky to darken; say how bright the sky is (--sky)"));
            return false;
        }

        result = unit.ReduceBackground(sky, settings.Keep);
        words = FormattableString.Invariant($"the sky from {sky:0.###} down to {sky * settings.Keep:0.###}");
        return true;
    }
}

/// <summary>
/// A picture taken through a filter for hydrogen and oxygen lines, coloured by a palette of those two (<see cref="Image.WithPalette"/>): the last of the
/// four steps that <c>tianwen stack --colours foraxx</c> and the viewer's stretch menu draw at once (<see cref="PaletteLook"/>, #3062).
/// <c>image palette</c> calls this.
/// </summary>
/// <remarks>
/// It is a look and no measurement: every colour but red is mixed from the two lines. A palette compares the lines pixel by pixel, so it wants a picture
/// whose colours were each stretched by itself and whose skies agree, which is what <see cref="StretchOperation"/> writes. Where Foraxx's formula is from
/// stands at <see cref="Image.LayPalette"/>.
/// </remarks>
public sealed class PaletteOperation : ToneOperation<PaletteSettings>
{
    /// <summary>The operation's id.</summary>
    public const string Id = "palette";

    /// <inheritdoc/>
    public override OperationDescription Description { get; } = new(
        Id,
        Version: 1,
        Title: "Narrowband palette",
        Verb: "image palette",
        OperationOutputKind.Stored,
        ExtraInputs: [],
        Settings:
        [
            new OperationSetting("palette", "The colours of the two lines: " + string.Join("; ", LinePalette.All.Select(static palette => $"{palette.Name}: {palette.Words}")) + ".")
                { Label = "Colours", Everyday = true, ValueNames = LinePalette.All.ToImmutableDictionary(static palette => palette.ToString(), static palette => palette.Name) },
        ])
    {
        Summary = "Colours a stretched picture taken through a hydrogen and oxygen filter by a palette of those two lines. A look, not a measurement.",
    };

    /// <inheritdoc/>
    protected override JsonTypeInfo<PaletteSettings> SettingsInfo => OperationSettingsJsonContext.Default.PaletteSettings;

    /// <inheritdoc/>
    public override string? Refusal(PaletteSettings settings) => Enum.IsDefined(settings.Palette) ? null : $"there is no palette {settings.Palette}";

    /// <inheritdoc/>
    public override ImmutableArray<string> CommandLine(PaletteSettings settings, IReadOnlyList<string> inputs, string output)
        => [StepCommandLine.Program, "image", "palette", inputs[0], "-o", output, "--palette", settings.Palette.ToString().ToLowerInvariant()];

    /// <inheritdoc/>
    protected override bool TryApply(PaletteSettings settings, Image unit, [NotNullWhen(true)] out Image? result, out string words)
    {
        if (unit.ChannelCount < 3)
        {
            (result, words) = (null, "it is not colour, and a palette needs hydrogen in its red and oxygen in its green and blue");
            return false;
        }

        (result, words) = (unit.WithPalette(settings.Palette), $"coloured by the palette {settings.Palette.Name}: {settings.Palette.Words}");
        return true;
    }

    /// <inheritdoc/>
    protected override async ValueTask<string?> RemarkAsync(Image image, CancellationToken cancellationToken)
        => await MasterPreviewRenderer.NamesABroadbandFilterAsync(image.ImageMeta, image.ChannelCount, cancellationToken)
            ? "its filter lets more through than the lines of hydrogen and oxygen, which a palette is made for"
            : null;
}
