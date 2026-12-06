using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Imaging.Stacking;

namespace TianWen.Lib.Imaging.Workbench;

/// <summary>
/// The comet put back onto the stars (#2568): the last step of the comet workflow, joining the stack on the stars (its star layer, finished)
/// and the stack on the comet (its master, starless). Both come out of one comet stack, so they share its reference frame, and each plate
/// says where it sits on it (<see cref="ImageMeta.Alignment"/>, the <c>CANVASX0</c>/<c>CANVASY0</c> cards every step carries and a crop
/// moves): a comet pixel (x, y) lands on the stars at (x, y) plus the comet's origin less the stars'. Never aligned on stars, which a
/// starless comet has none of.
/// </summary>
/// <remarks>
/// Both plates are on the comet stack's scale (it brings each layer's sky to the same level) and no step of either branch rescales the
/// flux, so the comet goes on at a gain of 1 above its own sky (the median of its plate): the sky is the stars plate's, and the comet adds
/// what it holds above its own. <see cref="BlendSettings.Gain"/> changes how bright it goes on. <c>image blend</c> calls this.
/// </remarks>
public sealed class BlendOperation : Operation<BlendSettings>
{
    /// <summary>The operation's id.</summary>
    public const string Id = "blend";

    /// <inheritdoc/>
    public override OperationDescription Description { get; } = new(
        Id,
        Version: 1,
        Title: "Blend comet onto the stars",
        Verb: "image blend",
        OperationOutputKind.Stored,
        ExtraInputs: [new OperationInputRole("comet", "The starless comet, from the stack on the comet.")],
        Settings:
        [
            new OperationSetting("gain", "How bright the comet goes on: 1 adds it as the stack measured it, above its own sky.") { Label = "Comet brightness" },
        ])
    {
        Summary = "Puts the starless comet back onto the stars, where the two stacks say it sits.",
    };

    /// <inheritdoc/>
    protected override JsonTypeInfo<BlendSettings> SettingsInfo => OperationSettingsJsonContext.Default.BlendSettings;

    /// <inheritdoc/>
    public override string? Refusal(BlendSettings settings)
        => float.IsFinite(settings.Gain) && settings.Gain >= 0f ? null : "the comet brightness is a number of 0 or more";

    /// <inheritdoc/>
    public override ImmutableArray<string> CommandLine(BlendSettings settings, IReadOnlyList<string> inputs, string output)
        => [StepCommandLine.Program, "image", "blend", "--stars", inputs[0], "--comet", inputs[1], "-o", output, "--gain", StepCommandLine.Number(settings.Gain)];

    /// <inheritdoc/>
    public override ValueTask<OperationOutcome> RunAsync(BlendSettings settings, IReadOnlyList<OperationInput> inputs, string outputPath, Action<string>? say,
        CancellationToken cancellationToken)
    {
        if (inputs.Count != 2)
        {
            return ValueTask.FromResult(OperationOutcome.BadInput($"blend takes the stars and the starless comet, and was handed {inputs.Count} image(s)"));
        }

        if (!inputs[0].TryRead(out var stars, out var wcs, out var refusal) || !inputs[1].TryRead(out var comet, out _, out refusal))
        {
            return ValueTask.FromResult(OperationOutcome.BadInput(refusal));
        }

        if (Blend(stars, comet, settings.Gain, out var placed) is not { } blended)
        {
            return ValueTask.FromResult(OperationOutcome.BadInput(placed));
        }

        OperationOutput.Write(blended, outputPath, wcs);
        say?.Invoke($"{inputs[1].Name} put onto {inputs[0].Name}: {placed}");
        say?.Invoke($"wrote {outputPath}");
        return ValueTask.FromResult(OperationOutcome.Done);
    }

    /// <summary>
    /// The blend itself: <paramref name="comet"/>'s light above its own sky, times <paramref name="gain"/>, added onto <paramref name="stars"/>
    /// where the two plates' origins on their reference frame put it. Null, with the reason in <paramref name="said"/>, where a plate does not
    /// say where it sits, the two are of different reference frames or channel counts, or no comet pixel lands on the stars; otherwise
    /// <paramref name="said"/> says where the comet went. The result keeps the stars' metadata, origin included.
    /// </summary>
    public static Image? Blend(Image stars, Image comet, float gain, out string said)
    {
        ArgumentNullException.ThrowIfNull(stars);
        ArgumentNullException.ThrowIfNull(comet);
        if (stars.ImageMeta.Alignment is not { CanvasOriginX: { } starsX, CanvasOriginY: { } starsY } starsAt)
        {
            said = "the stars plate does not say where it sits on its stack's reference frame (no CANVASX0/CANVASY0): blend takes a plate a comet stack made";
            return null;
        }

        if (comet.ImageMeta.Alignment is not { CanvasOriginX: { } cometX, CanvasOriginY: { } cometY } cometAt)
        {
            said = "the comet plate does not say where it sits on its stack's reference frame (no CANVASX0/CANVASY0): blend takes a plate a comet stack made";
            return null;
        }

        if (starsAt.ReferenceFrame is { Length: > 0 } starsReference && cometAt.ReferenceFrame is { Length: > 0 } cometReference
            && !string.Equals(starsReference, cometReference, StringComparison.Ordinal))
        {
            said = $"the two plates are of different stacks: the stars are on {starsReference}'s frame and the comet on {cometReference}'s";
            return null;
        }

        if (stars.ChannelCount != comet.ChannelCount)
        {
            said = $"the stars have {stars.ChannelCount} channel(s) and the comet {comet.ChannelCount}";
            return null;
        }

        var (dx, dy) = (cometX - starsX, cometY - starsY);
        var planes = new float[stars.ChannelCount][,];
        var landed = 0L;
        for (var c = 0; c < planes.Length; c++)
        {
            var plane = stars.GetChannelArray(c).Copy();
            var sky = StackingPipeline.SkyMedian(comet, c);
            for (var y = 0; y < comet.Height; y++)
            {
                var ty = y + dy;
                if (ty < 0 || ty >= stars.Height)
                {
                    continue;
                }

                for (var x = 0; x < comet.Width; x++)
                {
                    var tx = x + dx;
                    var light = comet[c, y, x] - sky;
                    // Only what stands above the comet's own sky goes on; an absent pixel of either plate stays as the stars have it.
                    if (tx < 0 || tx >= stars.Width || !(light > 0f) || !float.IsFinite(plane[ty, tx]))
                    {
                        continue;
                    }

                    plane[ty, tx] += gain * light;
                    landed += c == 0 ? 1 : 0;
                }
            }

            planes[c] = plane;
        }

        if (landed == 0)
        {
            said = $"no pixel of the comet lands on the stars: the comet plate is {dx.ToString(CultureInfo.InvariantCulture)}, "
                + $"{dy.ToString(CultureInfo.InvariantCulture)} px from them, off their {stars.Width}x{stars.Height}";
            return null;
        }

        said = $"the comet at ({dx.ToString(CultureInfo.InvariantCulture)}, {dy.ToString(CultureInfo.InvariantCulture)}) on the stars, "
            + $"{landed.ToString(CultureInfo.InvariantCulture)} pixels above its sky, gain {gain.ToString("0.###", CultureInfo.InvariantCulture)}";
        // Labelled with the range the result holds, never the stars': the comet's core stands above the plate's peak.
        var (min, max) = Image.ObservedRange(planes);
        return float.IsNaN(max)
            ? new Image(planes, BitDepth.Float32, stars.MaxValue, stars.MinValue, stars.Pedestal, stars.ImageMeta)
            : new Image(planes, BitDepth.Float32, max, min, stars.Pedestal, stars.ImageMeta);
    }
}
