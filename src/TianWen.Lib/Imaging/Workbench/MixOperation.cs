using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using System.Threading.Tasks;

namespace TianWen.Lib.Imaging.Workbench;

/// <summary>How two images are put together, pixel by pixel.</summary>
public enum MixForm
{
    /// <summary>The second image itself, so an amount of a half is the mean of the two.</summary>
    Average,

    /// <summary>Their sum.</summary>
    Add,

    /// <summary>The first less the second, and 0 where that is below 0.</summary>
    Subtract,

    /// <summary>Their product, each from 0 to 1.</summary>
    Multiply,

    /// <summary>Light on light: what each lacks to white, multiplied, and taken from white. Never past white.</summary>
    Screen,

    /// <summary>What was screened over the second to give the first.</summary>
    Unscreen,
}

/// <summary>
/// Two images put together by a named form (#2283): average, add, subtract, multiply, screen, unscreen, each the <see cref="Image"/>
/// routine of its name. <c>image mix</c> calls this.
/// </summary>
/// <remarks>
/// <para><b>The two are on one scale or the step refuses</b>: one on 0 to 1 and one in ADU do not compare. Two in ADU are put on 0 to 1 by
/// ONE divisor, as a screen and a product take 0 to 1, and the result is written back in ADU.</para>
/// <para>Both are read as they are written: a zero is a value (a stars plate is zero between its stars), never the ring a master marks
/// absent.</para>
/// </remarks>
public sealed class MixOperation : Operation<MixSettings>
{
    /// <summary>The operation's id.</summary>
    public const string Id = "mix";

    // Two plate solutions of one frame agree far better than this; a frame of another pointing is nowhere near it.
    private const double ApartPx = 2;

    /// <inheritdoc/>
    public override OperationDescription Description { get; } = new(
        Id,
        Version: 1,
        Title: "Mix two images",
        Verb: "image mix",
        OperationOutputKind.Stored,
        ExtraInputs: [new OperationInputRole("with", "The second image, on the first one's grid.")],
        Settings:
        [
            new OperationSetting("form", "How they are put together: average, add, subtract (the second from the first), multiply, screen (light on light, never past white) "
                + "or unscreen (takes a screened image out again).") { Everyday = true },
            new OperationSetting("amount", "How much of it, from above 0 to 1. Left out, all of it, or half and half for an average.") { Everyday = true },
        ])
    {
        Summary = "Puts two images together pixel by pixel, by averaging, adding, subtracting, multiplying or screening.",
    };

    /// <inheritdoc/>
    protected override JsonTypeInfo<MixSettings> SettingsInfo => OperationSettingsJsonContext.Default.MixSettings;

    /// <inheritdoc/>
    public override string? Refusal(MixSettings settings)
        => !Enum.IsDefined(settings.Form) ? "the form is average, add, subtract, multiply, screen or unscreen"
            : settings.Amount is { } amount && !(amount is > 0f and <= 1f) ? "the amount is above 0 and at most 1"
            : null;

    /// <inheritdoc/>
    public override ImmutableArray<string> CommandLine(MixSettings settings, IReadOnlyList<string> inputs, string output)
    {
        ImmutableArray<string> line = [StepCommandLine.Program, "image", "mix", inputs[0], inputs[1], "-o", output, "--form", settings.Form.ToString().ToLowerInvariant()];
        return settings.Amount is { } amount ? line.AddRange("--amount", StepCommandLine.Number(amount)) : line;
    }

    /// <summary>
    /// <paramref name="first"/> and <paramref name="second"/> put together by <paramref name="form"/>, then <paramref name="amount"/> of the
    /// way from the first to that. Both have one shape and are both on a unit scale or both in ADU.
    /// </summary>
    public static Image Mix(Image first, Image second, MixForm form, float amount)
    {
        ArgumentNullException.ThrowIfNull(first);
        ArgumentNullException.ThrowIfNull(second);
        var divisor = first.IsUnitReferred ? 1f : MathF.Max(first.UnitScaleDivisor, second.UnitScaleDivisor);
        var (a, b) = divisor == 1f ? (first, second) : (OnUnit(first), OnUnit(second));
        var whole = form switch
        {
            MixForm.Add => a.Add(b),
            MixForm.Subtract => a.Subtract(b),
            MixForm.Multiply => a.Multiply(b),
            MixForm.Screen => a.Screen(b),
            MixForm.Unscreen => a.Unscreen(b),
            _ => b,
        };

        // Always through the first image at less than all of it, and for an average: the result keeps the first one's metadata.
        var mixed = (amount < 1f || form is MixForm.Average ? a.Lerp(whole, amount) : whole).WithObservedRange();
        return divisor != 1f ? mixed.MultipliedBy(divisor, mixed.ImageMeta.Rescale(divisor) with { UnitReferred = false }, unitReferred: false)
            // A sum of two images on 0 to 1 can stand above 1 and is on their scale all the same; only this step knows (ImageMeta.UnitReferred).
            : mixed.MaxValue > 1f && !mixed.ImageMeta.UnitReferred ? mixed.MultipliedBy(1f, mixed.ImageMeta with { UnitReferred = true }, unitReferred: true)
            : mixed;

        Image OnUnit(Image image) => image.MultipliedBy(1f / divisor, image.ImageMeta.Rescale(1f / divisor), unitReferred: true);
    }

    /// <inheritdoc/>
    public override ValueTask<OperationOutcome> RunAsync(MixSettings settings, IReadOnlyList<OperationInput> inputs, string outputPath, Action<string>? say,
        CancellationToken cancellationToken)
    {
        if (inputs.Count != 2)
        {
            return ValueTask.FromResult(OperationOutcome.BadInput($"mix takes two images, and was handed {inputs.Count}"));
        }

        if (!inputs[0].TryRead(out var first, out var wcs, out var refusal) || !inputs[1].TryRead(out var second, out var secondWcs, out refusal))
        {
            return ValueTask.FromResult(OperationOutcome.BadInput(refusal));
        }

        if (!OperationInputs.OnOneGrid(first, second))
        {
            return ValueTask.FromResult(OperationOutcome.BadInput(
                $"{inputs[0].Name} is {first.Width}x{first.Height} and {inputs[1].Name} is {second.Width}x{second.Height}: put them on one grid first (image align)"));
        }

        if (first.ChannelCount != second.ChannelCount)
        {
            return ValueTask.FromResult(OperationOutcome.BadInput(
                $"{inputs[0].Name} has {first.ChannelCount} channel(s) and {inputs[1].Name} has {second.ChannelCount}: both are mono or both are colour"));
        }

        if (first.IsUnitReferred != second.IsUnitReferred)
        {
            var (unit, adu) = first.IsUnitReferred ? (inputs[0].Name, inputs[1].Name) : (inputs[1].Name, inputs[0].Name);
            return ValueTask.FromResult(OperationOutcome.BadInput($"{unit} is on a scale of 0 to 1 and {adu} is in ADU, so their values do not compare"));
        }

        var amount = settings.Amount ?? (settings.Form is MixForm.Average ? 0.5f : 1f);
        OperationOutput.Write(Mix(first, second, settings.Form, amount), outputPath, wcs ?? secondWcs);
        say?.Invoke($"{inputs[0].Name} {Words(settings.Form)} {inputs[1].Name}{(amount < 1f ? FormattableString.Invariant($", {amount:0.###} of the way") : "")}");
        if (Apart(wcs, secondWcs, first.Width, first.Height) is { } apart && apart > ApartPx)
        {
            say?.Invoke(FormattableString.Invariant($"their plate solutions put the same sky {apart:0.#} pixels apart: align them first (image align) if they are to show one sky"));
        }
        say?.Invoke($"wrote {outputPath}");
        return ValueTask.FromResult(OperationOutcome.Done);
    }

    private static string Words(MixForm form) => form switch
    {
        MixForm.Add => "plus",
        MixForm.Subtract => "less",
        MixForm.Multiply => "times",
        MixForm.Screen => "screened with",
        MixForm.Unscreen => "unscreened by",
        _ => "averaged with",
    };

    // How far from the first image's middle the second one has the sky that is there; null where either has no solution, or it is off the sky.
    private static double? Apart(Astrometry.WCS? first, Astrometry.WCS? second, int width, int height)
    {
        var (x, y) = ((width - 1) / 2.0, (height - 1) / 2.0);
        return first is { HasCDMatrix: true } a && second is { HasCDMatrix: true } b && a.PixelToSky(x, y) is { } sky && b.SkyToPixel(sky.RA, sky.Dec) is { } there
            ? Math.Sqrt(((there.X - x) * (there.X - x)) + ((there.Y - y) * (there.Y - y)))
            : null;
    }
}
