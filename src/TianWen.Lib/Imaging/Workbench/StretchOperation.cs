using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Imaging.Enhancement;

namespace TianWen.Lib.Imaging.Workbench;

/// <summary>
/// Stretch (#2285): a linear image made into one to look at, and written as a FITS. Each channel's floor is taken off and its median is
/// brought up to the background asked for by the midtones transfer function (<see cref="Image.MtfStretchParameters"/>,
/// <see cref="Image.MtfStretchWith"/>), each channel on its own, so a colour cast of the sky goes with it. What the stretch did is written
/// in the header, per channel, so <see cref="Image.MtfUnstretch"/> can undo it (<see cref="ReadUndo"/>). <c>image stretch</c> calls this.
/// </summary>
/// <remarks>
/// The image is read on its unit scale first (<see cref="Image.ScaleFloatValuesToUnit"/>), as the transfer function takes values in
/// [0, 1]; the canvas ring a master marks absent is kept out of the measurement and written back as it was.
/// </remarks>
public sealed class StretchOperation : Operation<StretchSettings>
{
    /// <summary>The operation's id.</summary>
    public const string Id = "stretch";

    /// <summary>The card saying how the image was stretched.</summary>
    public const string MethodCard = "STRETCH";

    /// <summary>The card of the background asked for.</summary>
    public const string BackgroundCard = "STRBKG";

    /// <summary>The prefix of each channel's floor card: <c>STRMIN1</c>, <c>STRMIN2</c>, ...</summary>
    public const string FloorCard = "STRMIN";

    /// <summary>The prefix of each channel's midtones balance card: <c>STRBAL1</c>, ...</summary>
    public const string BalanceCard = "STRBAL";

    /// <inheritdoc/>
    public override OperationDescription Description { get; } = new(
        Id,
        Version: 1,
        Title: "Stretch and save",
        Verb: "image stretch",
        OperationOutputKind.Stored,
        ExtraInputs: [],
        Settings:
        [
            new OperationSetting("background", "How bright the sky is made, from above 0 to below 1: 0.25 is a quarter of white.") { Label = "Sky brightness" },
        ])
    {
        Summary = "Brightens a linear image to look at, bringing each colour's sky up to the same level, and saves it; the header says how, so it can be undone.",
    };

    /// <inheritdoc/>
    protected override JsonTypeInfo<StretchSettings> SettingsInfo => OperationSettingsJsonContext.Default.StretchSettings;

    /// <inheritdoc/>
    public override string? Refusal(StretchSettings settings)
        => float.IsFinite(settings.Background) && settings.Background is > 0f and < 1f ? null : "the sky brightness is above 0 and below 1";

    /// <inheritdoc/>
    public override ImmutableArray<string> CommandLine(StretchSettings settings, IReadOnlyList<string> inputs, string output)
        => [StepCommandLine.Program, "image", "stretch", inputs[0], "-o", output, "--background", StepCommandLine.Number(settings.Background)];

    /// <inheritdoc/>
    public override ValueTask<OperationOutcome> RunAsync(StretchSettings settings, IReadOnlyList<OperationInput> inputs, string outputPath, Action<string>? say,
        CancellationToken cancellationToken)
    {
        if (!inputs[0].TryRead(out var image, out var wcs, out var refusal))
        {
            return ValueTask.FromResult(OperationOutcome.BadInput(refusal));
        }

        var (stretched, floors, balances) = Stretch(image, settings.Background);
        var headers = SharpenPipeline.SwModifyHeader();
        foreach (var (card, value) in UndoCards(settings.Background, floors, balances))
        {
            headers[card] = value;
        }

        stretched.WriteToFitsFile(outputPath, wcs, headers);
        say?.Invoke($"{inputs[0].Name}: stretched, the sky at {StepCommandLine.Number(settings.Background)}");
        say?.Invoke($"wrote {outputPath}");
        return ValueTask.FromResult(OperationOutcome.Done);
    }

    /// <summary>
    /// The stretch itself: <paramref name="image"/> on its unit scale, each channel's floor and midtones balance measured outside the
    /// canvas ring, applied, and the ring written back. The floors and balances are what <see cref="Image.MtfUnstretch"/> takes to undo it.
    /// </summary>
    public static (Image Stretched, float[] Floors, double[] Balances) Stretch(Image image, float background)
    {
        ArgumentNullException.ThrowIfNull(image);
        var unit = image.ScaleFloatValuesToUnit();
        var ring = unit.AbsentPixels();
        var (floors, balances) = unit.MtfStretchParameters(background, ring);
        var stretched = unit.MtfStretchWith(floors, balances);
        return (ring is { } absent ? stretched.WithRingFrom(unit, absent) : stretched, floors, balances);
    }

    /// <summary>The header cards that say what the stretch did, so it can be undone.</summary>
    public static IEnumerable<(string Card, (object Value, string Comment) Value)> UndoCards(float background, float[] floors, double[] balances)
    {
        yield return (MethodCard, ("MTF", "midtones transfer function, each channel on its own"));
        yield return (BackgroundCard, ((double)background, "the sky brightness asked for"));
        for (var c = 0; c < floors.Length; c++)
        {
            yield return (FloorCard + (c + 1).ToString(CultureInfo.InvariantCulture), ((double)floors[c], $"channel {c + 1}'s floor taken off"));
            yield return (BalanceCard + (c + 1).ToString(CultureInfo.InvariantCulture), (balances[c], $"channel {c + 1}'s midtones balance"));
        }
    }

    /// <summary>
    /// What a stretched file's header says <see cref="Image.MtfUnstretch"/> needs to undo it, read back through <paramref name="card"/>
    /// (a card's value by name, NaN where the file has none); null where the file says no MTF stretch of every channel.
    /// </summary>
    public static (float[] Floors, double[] Balances)? ReadUndo(Func<string, double> card, int channels)
    {
        ArgumentNullException.ThrowIfNull(card);
        var floors = new float[channels];
        var balances = new double[channels];
        for (var c = 0; c < channels; c++)
        {
            var floor = card(FloorCard + (c + 1).ToString(CultureInfo.InvariantCulture));
            var balance = card(BalanceCard + (c + 1).ToString(CultureInfo.InvariantCulture));
            if (!double.IsFinite(floor) || !double.IsFinite(balance))
            {
                return null;
            }

            (floors[c], balances[c]) = ((float)floor, balance);
        }

        return (floors, balances);
    }
}
