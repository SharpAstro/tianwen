using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Geometry;
using TianWen.Lib.Imaging.Stacking;

namespace TianWen.Lib.Imaging.Workbench;

/// <summary>
/// Crop, to a rectangle a person gave or to the one the coverage scan finds
/// (docs/plans/stacking-workbench.md, "Crop and auto-crop"). One operation: auto-crop is a setting, not a second one.
/// </summary>
/// <remarks>
/// <para>It is the two verbs' routine: <c>image crop</c> and <c>image autocrop</c> build its settings from their
/// options and call <see cref="TryResolve"/> (the rectangle: the four numbers, or <see cref="MasterAutoCrop.Scan"/>)
/// and <see cref="Write"/> (<see cref="MasterCrop"/>), and the workbench runs the same two. The verb reads the scan
/// result off <see cref="CropResolution"/> for its declined and margin lines, and its <c>--dry-run</c> stops between
/// the two.</para>
/// <para><b>Derived.</b> The edit holds the rectangle or the rule; the pixels are cut out of the input when the step
/// after it asks, and no file is written. Written as a file (an export, or the verb), a crop of a FILE carries what
/// the file holds beyond its pixels: the alignment and stack cards and the map sidecars
/// (<see cref="MasterCrop.CropLoaded"/>). A crop handed on in memory is the pixels, the moved plate solution and the maps,
/// each cut with the same rectangle when a step asks for it (<see cref="OperationInput.WithMaps"/>).</para>
/// <para>Version 2 (2026-12-23): an automatic crop of an input made in memory (a crop of a crop) reads the coverage that input hands on.
/// It walked the edges in place of it, which can take <see cref="CropSettings.TrimDeclined"/> off an edge every frame reaches.</para>
/// <para>Version 3 (2026-12-28): a crop of a raw mosaic at an odd row or column moves the Bayer offsets with the corner
/// (<see cref="Image.Crop"/>). Before, what a step after the crop made of it had its colours exchanged.</para>
/// </remarks>
public sealed class CropOperation(ILogger? logger = null) : DerivedOperation<CropSettings>
{
    /// <summary>The operation's id.</summary>
    public const string Id = "crop";

    /// <summary>What a refused edge loses by default with <see cref="CropSettings.Auto"/>: the edge walk's own cap,
    /// and <c>image autocrop</c>'s default.</summary>
    public const double DefaultTrimDeclined = 0.05;

    // MasterAutoCropRule.ForModel holds the declined fraction to this.
    private const double MaxTrimDeclined = 0.25;

    /// <inheritdoc/>
    public override OperationDescription Description { get; } = new(
        Id,
        Version: 3,
        Title: "Crop",
        Verb: "image crop, image autocrop",
        OperationOutputKind.Derived,
        ExtraInputs: [],
        Settings:
        [
            new OperationSetting("auto", "Find the rectangle by the coverage scan in place of x, y, width and height."),
            new OperationSetting("x", "Left edge of the rectangle, in pixels from the left."),
            new OperationSetting("y", "Top edge of the rectangle, in pixels from the top."),
            new OperationSetting("width", "Width of the rectangle in pixels."),
            new OperationSetting("height", "Height of the rectangle in pixels."),
            new OperationSetting("trimDeclined", "With auto: the fraction of the axis an edge the scan refused loses; 0 keeps a refused edge.",
                "The edge walk's own cap. A refused edge kept its partial-coverage ramp, which a background model then fits "
                + "(the QHY294C SMC master, docs/plans/stacking-workbench.md)."),
            new OperationSetting("margin", "With auto: the fraction of each axis taken off every edge after the scan."),
        ])
    {
        Summary = "Cuts off the stacking edges, where too few frames overlap, or cuts to a rectangle stated by hand.",
        NewStepSettings = """{"auto":true}""",
    };

    /// <inheritdoc/>
    protected override JsonTypeInfo<CropSettings> SettingsInfo => OperationSettingsJsonContext.Default.CropSettings;

    /// <inheritdoc/>
    public override string? Refusal(CropSettings settings)
    {
        if (settings.Auto)
        {
            if (settings.X != 0 || settings.Y != 0 || settings.Width != 0 || settings.Height != 0)
            {
                return "auto finds the rectangle itself: leave x, y, width and height out, or leave auto out";
            }

            if (settings.TrimDeclined is not (>= 0 and <= MaxTrimDeclined))
            {
                return FormattableString.Invariant($"trimDeclined is a fraction of the axis, 0 to {MaxTrimDeclined}");
            }

            return settings.Margin is not (>= 0 and <= MasterAutoCropRule.MaxMargin)
                ? FormattableString.Invariant($"margin is a fraction of the axis, 0 to {MasterAutoCropRule.MaxMargin}")
                : null;
        }

        if (settings.Width <= 0 || settings.Height <= 0)
        {
            return "a rectangle needs a width and a height of at least 1, or set auto";
        }

        if (settings.X < 0 || settings.Y < 0)
        {
            return "x and y are 0 or more";
        }

        return settings.TrimDeclined != DefaultTrimDeclined || settings.Margin != 0
            ? "trimDeclined and margin belong to auto"
            : null;
    }

    /// <inheritdoc/>
    public override ImmutableArray<string> CommandLine(CropSettings settings, IReadOnlyList<string> inputs, string output)
        => settings.Auto
            ?
            [
                StepCommandLine.Program, "image", "autocrop", inputs[0], "-o", output,
                "--trim-declined", StepCommandLine.Number(settings.TrimDeclined),
                "--margin", StepCommandLine.Number(settings.Margin),
            ]
            :
            [
                StepCommandLine.Program, "image", "crop", inputs[0], "-o", output,
                "--x", StepCommandLine.Number(settings.X),
                "--y", StepCommandLine.Number(settings.Y),
                "--width", StepCommandLine.Number(settings.Width),
                "--height", StepCommandLine.Number(settings.Height),
            ];

    /// <inheritdoc/>
    public override OperationInput Derive(CropSettings settings, IReadOnlyList<OperationInput> inputs)
    {
        var input = inputs[0];
        // The rectangle the image's read found and the size of what it is a rectangle of, so a map is cut where the image was without a second
        // scan; resolved afresh where a map is asked for first.
        (PixelRect Rectangle, int Width, int Height)? cut = null;
        return OperationInput.FromDerivation($"crop of {input.Name}", (out Image? image, out WCS? wcs, out string? refusal) =>
        {
            image = null;
            wcs = null;
            if (!input.TryRead(out var source, out var sourceWcs, out refusal)
                || !TryResolve(settings, source, input, say: null, out var resolution, out refusal))
            {
                return false;
            }

            var rectangle = resolution.Rectangle;
            cut = (rectangle, source.Width, source.Height);
            image = source.Crop(rectangle);
            wcs = sourceWcs?.CroppedTo(rectangle.X, rectangle.Y);
            return true;
        }).WithMaps(map =>
        {
            // #2652: the source's own map cut by the same rectangle, so what the step after reads of the crop (its coverage, its
            // saturated stars, its measured noise) is the crop's own.
            if (cut is not { } known)
            {
                if (!input.TryRead(out var source, out _, out _))
                {
                    return null;
                }
                var resolved = TryResolve(settings, source, input, say: null, out var resolution, out _);
                known = (resolution.Rectangle, source.Width, source.Height);
                source.Release();
                if (!resolved)
                {
                    return null;
                }
                cut = known;
            }
            // Held to the source's own grid BEFORE it is cut: the rectangle fits inside a larger map of other pixels too, and what is cut out of
            // that has the crop's size and passes for the crop's own.
            if (input.ReadMap(map, known.Width, known.Height) is not { } plane)
            {
                return null;
            }
            var cropped = plane.Crop(known.Rectangle);
            plane.Release();
            return cropped;
        });
    }

    /// <inheritdoc/>
    public override ValueTask<OperationOutcome> RunAsync(CropSettings settings, IReadOnlyList<OperationInput> inputs, string outputPath, Action<string>? say,
        CancellationToken cancellationToken)
    {
        var input = inputs[0];
        if (!input.TryRead(out var image, out var wcs, out var refusal)
            || !TryResolve(settings, image, input, say, out var resolution, out refusal))
        {
            return ValueTask.FromResult(OperationOutcome.BadInput(refusal));
        }

        var rectangle = resolution.Rectangle;
        var result = Write(input.Path, image, wcs, rectangle, outputPath);
        if (!result.Succeeded)
        {
            return ValueTask.FromResult(OperationOutcome.BadInput(result.Message));
        }

        if (input.Path is null)
        {
            result = result with { Sidecars = OperationOutput.WriteMapsOf(input, outputPath, image.Width, image.Height, rectangle) };
        }

        say?.Invoke($"{result.SourceWidth}x{result.SourceHeight} -> {result.Width}x{result.Height} at ({rectangle.X},{rectangle.Y}) -> {outputPath}");
        if (result.Sidecars.Count > 0)
        {
            say?.Invoke($"its maps were cropped with it: {string.Join(", ", result.Sidecars)}");
        }

        foreach (var left in result.SidecarsLeftOut)
        {
            say?.Invoke($"not carried: {left}");
        }

        return ValueTask.FromResult(OperationOutcome.Done);
    }

    /// <summary>
    /// The rectangle the settings mean for this image: the four numbers, or what the scan finds. False with the reason
    /// when it is not a crop of the image; <paramref name="resolution"/> still holds the scan's answer then, so a verb
    /// can say what the scan did before it refuses.
    /// </summary>
    /// <param name="settings">The edit's settings.</param>
    /// <param name="image">The image the rectangle is for.</param>
    /// <param name="input">What the image was read from, which the scan asks for its coverage (<see cref="OperationInput.ReadMap"/>).</param>
    /// <param name="say">Told what the scan kept; null for a caller that words it itself.</param>
    /// <param name="resolution">The rectangle, and the scan when <see cref="CropSettings.Auto"/>.</param>
    /// <param name="refusal">Why not, in words.</param>
    public bool TryResolve(CropSettings settings, Image image, OperationInput input, Action<string>? say, out CropResolution resolution,
        [NotNullWhen(false)] out string? refusal)
    {
        PixelRect rectangle;
        if (settings.Auto)
        {
            var rule = MasterAutoCropRule.ForModel(settings.TrimDeclined, settings.Margin);
            var scan = MasterAutoCrop.Scan(image, rule, () => input.ReadMap(MasterMap.Coverage, image.Width, image.Height), logger);
            rectangle = scan.Rect;
            resolution = new CropResolution(rectangle, scan, rule);
            say?.Invoke($"the scan keeps {rectangle.Width}x{rectangle.Height} at ({rectangle.X},{rectangle.Y}) of {image.Width}x{image.Height}, "
                + $"by the {(scan.FromCoverage ? "coverage plane" : "edge walk")}");
            if (rectangle.Width <= 0 || rectangle.Height <= 0)
            {
                refusal = "the scan left nothing to keep, so no empty crop is written";
                return false;
            }
        }
        else
        {
            rectangle = new PixelRect(settings.X, settings.Y, settings.Width, settings.Height);
            resolution = new CropResolution(rectangle, null, null);
        }

        refusal = MasterCrop.Validate(rectangle, image.Width, image.Height);
        return refusal is null;
    }

    /// <summary>
    /// Writes <paramref name="rectangle"/> of an image as a FITS file, as both verbs do. The crop of a FILE carries what
    /// the file holds beyond its pixels, which is all the two verbs do; a derived image (no <paramref name="inputPath"/>)
    /// has no file behind it and so no cards to carry, and the maps it hands on are the operation's to write
    /// (<see cref="OperationOutput.WriteMapsOf"/>). A refusal writes nothing.
    /// </summary>
    public static MasterCropResult Write(string? inputPath, Image image, WCS? wcs, PixelRect rectangle, string outputPath)
    {
        if (inputPath is { } path)
        {
            return MasterCrop.CropLoaded(path, image, wcs, rectangle, outputPath);
        }

        var result = MasterCrop.Crop(image, wcs, provenance: null, rectangle, outputPath);
        if (result.Succeeded)
        {
            // A map an earlier file left at this path describes that file's pixels, and every reader would take it for this one's.
            _ = IntegrationFitsWriter.RemoveCanvasMapSidecars(outputPath);
        }

        return result;
    }
}

/// <summary>What <see cref="CropOperation.TryResolve"/> found.</summary>
/// <param name="Rectangle">The rectangle to cut.</param>
/// <param name="Scan">The scan that found it; null when the settings gave the four numbers.</param>
/// <param name="Rule">The rule the scan ran under, so a verb prints its applied margin as it stands; null with <paramref name="Scan"/>.</param>
public readonly record struct CropResolution(PixelRect Rectangle, MasterAutoCropResult? Scan, MasterAutoCropRule? Rule);
