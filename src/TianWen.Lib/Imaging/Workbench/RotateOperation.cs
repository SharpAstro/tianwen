using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Astrometry;

namespace TianWen.Lib.Imaging.Workbench;

/// <summary>
/// An image flipped, turned, or turned so north is up, its plate solution with it (#2280). <c>image rotate</c> calls this.
/// </summary>
/// <remarks>
/// <para><b>The flip comes first, then the turn</b>, clockwise as TianWen shows the image (row 0 at the top). Both are one
/// <see cref="PixelGridMap"/>, which moves the pixels, the plate solution and the metadata alike.</para>
/// <para><b>A flip and a quarter turn lose nothing</b>; another angle resamples once, whatever it is made of. North up needs the plate
/// solution, and takes the exact quarter turn where that puts every pixel within half a pixel of its place.</para>
/// </remarks>
public sealed class RotateOperation : Operation<RotateSettings>
{
    /// <summary>The operation's id.</summary>
    public const string Id = "rotate";

    /// <inheritdoc/>
    public override OperationDescription Description { get; } = new(
        Id,
        Version: 1,
        Title: "Rotate and flip",
        Verb: "image rotate",
        OperationOutputKind.Stored,
        ExtraInputs: [],
        Settings:
        [
            new OperationSetting("angle", "How far to turn, in degrees clockwise; a negative number turns the other way. Only multiples of 90 keep every pixel as it was.") { Everyday = true },
            new OperationSetting("flip", "Mirror the image before it is turned: horizontal swaps left and right, vertical swaps top and bottom.") { Everyday = true },
            new OperationSetting("northUp", "Turn the image so north is up, in place of an angle. It needs a plate solution.") { Everyday = true, Label = "North up" },
        ])
    {
        Summary = "Turns or mirrors the image, or turns it so north is up, and keeps its plate solution right.",
        NewStepSettings = """{"angle":90}""",
    };

    /// <inheritdoc/>
    protected override JsonTypeInfo<RotateSettings> SettingsInfo => OperationSettingsJsonContext.Default.RotateSettings;

    /// <inheritdoc/>
    public override string? Refusal(RotateSettings settings)
        => !double.IsFinite(settings.Angle) || Math.Abs(settings.Angle) > 360 ? "the angle is from -360 to 360 degrees"
            : settings.NorthUp && settings.Angle != 0 ? "say an angle or north up, not both"
            : !settings.NorthUp && settings.Flip is ImageFlip.None && Math.IEEERemainder(settings.Angle, 360) == 0 ? "say an angle, a flip or north up"
            : null;

    /// <inheritdoc/>
    public override ImmutableArray<string> CommandLine(RotateSettings settings, IReadOnlyList<string> inputs, string output)
    {
        var line = ImmutableArray.CreateBuilder<string>();
        line.AddRange(StepCommandLine.Program, "image", "rotate", inputs[0], "-o", output);
        if (settings.Flip is not ImageFlip.None)
        {
            line.AddRange("--flip", settings.Flip.ToString().ToLowerInvariant());
        }
        if (settings.NorthUp)
        {
            line.Add("--north-up");
        }
        else if (settings.Angle != 0)
        {
            line.AddRange("--angle", StepCommandLine.Number(settings.Angle));
        }

        return line.ToImmutable();
    }

    /// <summary>
    /// The clockwise turn, in degrees above -180 and at most 180, that puts north up on an image <paramref name="width"/> by
    /// <paramref name="height"/> after <paramref name="flip"/>, or why there is none.
    /// </summary>
    public static bool TryNorthUp(WCS? wcs, int width, int height, ImageFlip flip, out double angle, [NotNullWhen(false)] out string? refusal)
    {
        if (wcs is not { HasCDMatrix: true, IsApproximate: false } solved)
        {
            (angle, refusal) = (0, "it has no plate solution, so which way is north is not known: solve it first (tianwen solve)");
            return false;
        }

        // North's direction on the flipped image: 0 along a row, growing clockwise to the eye, so up is 270.
        var north = solved.ReorientedBy(PixelGridMap.For(width, height, flip, 0)).SkyPositionAngleToPixelAngleDeg(0);
        angle = CoordinateUtils.ConditionDegreesSigned(270 - north);

        // Near enough to a quarter turn that no pixel is half a pixel from its place: the turn that loses nothing.
        var quarter = Math.Round(angle / 90) * 90;
        if (double.DegreesToRadians(Math.Abs(angle - quarter)) * Math.Sqrt(((double)width * width) + ((double)height * height)) / 2 < 0.5)
        {
            angle = quarter == -180 ? 180 : quarter;
        }

        refusal = null;
        return true;
    }

    /// <inheritdoc/>
    public override async ValueTask<OperationOutcome> RunAsync(RotateSettings settings, IReadOnlyList<OperationInput> inputs, string outputPath, Action<string>? say,
        CancellationToken cancellationToken)
    {
        var input = inputs[0];
        if (!input.TryRead(out var image, out var wcs, out var refusal))
        {
            return OperationOutcome.BadInput(refusal);
        }

        if (image.IsCfaMosaic)
        {
            return OperationOutcome.BadInput(
                $"{input.Name} is a raw colour mosaic, and its colour pattern would not be the one its header states once turned: debayer it first (image debayer)");
        }

        var angle = settings.Angle;
        if (settings.NorthUp && !TryNorthUp(wcs, image.Width, image.Height, settings.Flip, out angle, out var noNorth))
        {
            return OperationOutcome.BadInput($"{input.Name}: {noNorth}");
        }

        var map = PixelGridMap.For(image.Width, image.Height, settings.Flip, angle);
        var turned = await image.RotatedAsync(map, cancellationToken);
        var sky = wcs?.ReorientedBy(map);
        OperationOutput.Write(turned, outputPath, sky);
        say?.Invoke($"{input.Name}: {What(settings, angle)}, {image.Width}x{image.Height} -> {turned.Width}x{turned.Height}"
            + (map.IsExact ? ", every pixel as it was" : ", resampled; the corners it does not reach are empty"));
        if (settings.NorthUp && sky is { HasCDMatrix: true } shown && (shown.CD1_1 * shown.CD2_2) - (shown.CD1_2 * shown.CD2_1) < 0)
        {
            say?.Invoke("north is up and east is to the right: the image is mirrored, and --flip horizontal puts east on the left as the sky has it");
        }
        say?.Invoke($"wrote {outputPath}");
        return OperationOutcome.Done;
    }

    private static string What(RotateSettings settings, double angle)
    {
        var flip = settings.Flip switch
        {
            ImageFlip.Horizontal => "left and right swapped",
            ImageFlip.Vertical => "top and bottom swapped",
            _ => null,
        };
        var turn = angle == 0
            ? settings.NorthUp ? "north is up already" : null
            : FormattableString.Invariant($"turned {Math.Abs(angle):0.###} degrees {(angle > 0 ? "clockwise" : "anticlockwise")}{(settings.NorthUp ? " to north up" : "")}");
        return (flip, turn) switch
        {
            ({ } f, { } t) => $"{f}, then {t}",
            ({ } f, null) => f,
            (null, { } t) => t,
            _ => "as it was",
        };
    }
}
