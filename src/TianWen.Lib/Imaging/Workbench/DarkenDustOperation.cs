using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization.Metadata;

namespace TianWen.Lib.Imaging.Workbench;

/// <summary>
/// The dark structures of a picture made darker, dust before a nebula and dark clouds before a field of stars, and the sky beside something bright left alone (<see cref="Image.DarkenDust"/>, #527).
/// <c>image darken-dust</c> calls this.
/// </summary>
/// <remarks>
/// It works on a picture with its stars as well. Only the gap between two very large stars then counts as a dark structure, so the best place for the step is between taking the stars off and putting them back.
/// </remarks>
public sealed class DarkenDustOperation : ToneOperation<DarkenDustSettings>
{
    /// <summary>The operation's id.</summary>
    public const string Id = "darken-dust";

    /// <summary>The most that can be asked for: past this what is a little darker than its surroundings is black.</summary>
    public const float MaxAmount = 5f;

    /// <inheritdoc/>
    public override OperationDescription Description { get; } = new(
        Id,
        Version: 1,
        Title: "Darken dust lanes",
        Verb: "image darken-dust",
        OperationOutputKind.Stored,
        ExtraInputs: [],
        Settings:
        [
            new OperationSetting("amount", "How much deeper the dark structures get: 1 makes a dust lane about twice as deep, 0.5 half as much.") { Everyday = true },
            new OperationSetting("widest", "The widest dark structure that is made darker, in pixels; one a quarter as wide or less counts in full. Left out, a sixth of the image's shorter side."),
        ])
    {
        Summary = "Makes dust lanes and dark clouds darker in a stretched image, and leaves the sky beside bright things alone.",
    };

    /// <inheritdoc/>
    protected override JsonTypeInfo<DarkenDustSettings> SettingsInfo => OperationSettingsJsonContext.Default.DarkenDustSettings;

    /// <inheritdoc/>
    public override string? Refusal(DarkenDustSettings settings)
        => !(settings.Amount is > 0f and <= MaxAmount) ? FormattableString.Invariant($"the amount is above 0 and at most {MaxAmount}")
            : settings.Widest < DustLanes.LeastWidth ? FormattableString.Invariant($"the widest structure is {DustLanes.LeastWidth} pixels or more")
            : null;

    /// <inheritdoc/>
    public override ImmutableArray<string> CommandLine(DarkenDustSettings settings, IReadOnlyList<string> inputs, string output)
    {
        ImmutableArray<string> line = [StepCommandLine.Program, "image", "darken-dust", inputs[0], "-o", output, "--amount", StepCommandLine.Number(settings.Amount)];
        return settings.Widest is { } widest ? line.AddRange("--widest", StepCommandLine.Number(widest)) : line;
    }

    /// <inheritdoc/>
    protected override bool TryApply(DarkenDustSettings settings, Image unit, [NotNullWhen(true)] out Image? result, out string words)
    {
        var widest = Math.Min(settings.Widest ?? DustLanes.WidestOf(unit.Width, unit.Height), DustLanes.MostWidthOf(unit.Width, unit.Height));
        result = unit.DarkenDust(settings.Amount, widest, out var done);
        var share = done.Share < 0.001f ? "under 0.1" : FormattableString.Invariant($"{100 * done.Share:0.#}");
        words = done.Share == 0
            ? FormattableString.Invariant($"looked for dark structures up to {widest} pixels wide: nothing of the picture loses more than a twentieth of its light")
            : FormattableString.Invariant($"dark structures up to {widest} pixels wide made darker: {share} % of the picture by more than a twentieth, the darkest places to {100 * done.Least:0} % of their light");
        return true;
    }
}
