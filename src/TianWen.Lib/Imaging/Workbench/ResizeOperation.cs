using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using System.Threading.Tasks;

namespace TianWen.Lib.Imaging.Workbench;

/// <summary>
/// An image made smaller or larger, its plate solution and pixel scale with it (#2281). <c>image resize</c> calls this.
/// </summary>
/// <remarks>
/// <para><b>One setting says the size</b>, and the picture's proportions are always kept: a share of the old size, a width, a
/// height, or a bin. A bin averages whole blocks and drops the columns and rows that do not fill one, as a camera does
/// (<see cref="Image.Bin"/>, a float image); the others put the whole frame on the new grid (<see cref="Image.Resize"/>).</para>
/// <para>The result is on the image's own scale: an average of the pixels, never their sum.</para>
/// </remarks>
public sealed class ResizeOperation : Operation<ResizeSettings>
{
    /// <summary>The operation's id.</summary>
    public const string Id = "resize";

    /// <summary>How many times larger an image may be made: past this there is only interpolation, at 16 times the memory.</summary>
    public const double MaxEnlargement = 4;

    /// <inheritdoc/>
    public override OperationDescription Description { get; } = new(
        Id,
        Version: 1,
        Title: "Resize",
        Verb: "image resize",
        OperationOutputKind.Stored,
        ExtraInputs: [],
        Settings:
        [
            new OperationSetting("scale", "The new size as a share of the old: 0.5 is half as wide and half as high. Up to 4."),
            new OperationSetting("width", "The new width in pixels, in place of scale; the height follows."),
            new OperationSetting("height", "The new height in pixels, in place of scale; the width follows."),
            new OperationSetting("bin", "Average every block of this many by this many pixels into one, in place of scale, as a camera bins."),
        ])
    {
        Summary = "Makes the image smaller, by averaging, or larger, and keeps its plate solution and pixel scale right.",
        NewStepSettings = """{"scale":0.5}""",
    };

    /// <inheritdoc/>
    protected override JsonTypeInfo<ResizeSettings> SettingsInfo => OperationSettingsJsonContext.Default.ResizeSettings;

    /// <inheritdoc/>
    public override string? Refusal(ResizeSettings settings)
    {
        var stated = (settings.Scale != 0 ? 1 : 0) + (settings.Width != 0 ? 1 : 0) + (settings.Height != 0 ? 1 : 0) + (settings.Bin != 0 ? 1 : 0);
        return stated != 1 ? "say the new size one way: a scale, a width, a height or a bin"
            : settings.Scale != 0 && !(double.IsFinite(settings.Scale) && settings.Scale is > 0 and <= MaxEnlargement)
                ? FormattableString.Invariant($"the scale is above 0 and at most {MaxEnlargement}")
            : settings.Width < 0 || settings.Height < 0 ? "a width or a height is at least 1"
            : settings.Bin is < 0 or 1 ? "a bin is at least 2"
            : null;
    }

    /// <inheritdoc/>
    public override ImmutableArray<string> CommandLine(ResizeSettings settings, IReadOnlyList<string> inputs, string output)
    {
        var (option, value) = settings switch
        {
            { Bin: not 0 } => ("--bin", StepCommandLine.Number(settings.Bin)),
            { Width: not 0 } => ("--width", StepCommandLine.Number(settings.Width)),
            { Height: not 0 } => ("--height", StepCommandLine.Number(settings.Height)),
            _ => ("--scale", StepCommandLine.Number(settings.Scale)),
        };
        return [StepCommandLine.Program, "image", "resize", inputs[0], "-o", output, option, value];
    }

    /// <summary>
    /// The size <paramref name="settings"/> mean for an image of <paramref name="width"/> by <paramref name="height"/>, or why
    /// they mean none.
    /// </summary>
    public static bool TryResolve(ResizeSettings settings, int width, int height, out int newWidth, out int newHeight, [NotNullWhen(false)] out string? refusal)
    {
        var (w, h) = settings switch
        {
            { Bin: > 0 } => ((double)(width / settings.Bin), (double)(height / settings.Bin)),
            { Width: > 0 } => (settings.Width, (double)settings.Width * height / width),
            { Height: > 0 } => ((double)settings.Height * width / height, settings.Height),
            _ => (width * settings.Scale, height * settings.Scale),
        };
        var enlarged = Math.Max(w / width, h / height);
        (newWidth, newHeight) = ((int)Math.Round(Math.Min(w, int.MaxValue)), (int)Math.Round(Math.Min(h, int.MaxValue)));
        refusal = newWidth < 1 || newHeight < 1 ? FormattableString.Invariant($"nothing is left of a {width}x{height} image at that size")
            : enlarged > MaxEnlargement ? FormattableString.Invariant($"that is {enlarged:0.#} times the image's {width}x{height}, and an image is made at most {MaxEnlargement} times larger")
            : newWidth == width && newHeight == height ? FormattableString.Invariant($"the image is {width}x{height} already")
            : null;
        return refusal is null;
    }

    /// <inheritdoc/>
    public override ValueTask<OperationOutcome> RunAsync(ResizeSettings settings, IReadOnlyList<OperationInput> inputs, string outputPath, Action<string>? say,
        CancellationToken cancellationToken)
    {
        var input = inputs[0];
        if (!input.TryRead(out var image, out var wcs, out var refusal))
        {
            return ValueTask.FromResult(OperationOutcome.BadInput(refusal));
        }

        if (image.IsCfaMosaic)
        {
            return ValueTask.FromResult(OperationOutcome.BadInput(
                $"{input.Name} is a raw colour mosaic, and averaging its pixels would mix its colours: debayer it first (image debayer)"));
        }

        if (!TryResolve(settings, image.Width, image.Height, out var width, out var height, out var noSize))
        {
            return ValueTask.FromResult(OperationOutcome.BadInput($"{input.Name}: {noSize}"));
        }

        // A bin's factor is exact: the pixels past its last whole block are dropped, so the frame's far edge moves and its scale does not.
        var (resized, factorX, factorY) = settings.Bin > 0
            ? (image.Bin(settings.Bin), settings.Bin, settings.Bin)
            : (image.Resize(width, height), (double)image.Width / width, (double)image.Height / height);
        OperationOutput.Write(resized, outputPath, wcs?.ResizedBy(factorX, factorY));
        say?.Invoke(FormattableString.Invariant($"{input.Name}: {image.Width}x{image.Height} -> {resized.Width}x{resized.Height}"));
        say?.Invoke($"wrote {outputPath}");
        return ValueTask.FromResult(OperationOutcome.Done);
    }
}
