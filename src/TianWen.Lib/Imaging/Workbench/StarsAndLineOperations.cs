using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Astrometry.Catalogs;
using TianWen.Lib.Imaging.StarRemoval;

namespace TianWen.Lib.Imaging.Workbench;

/// <summary>
/// Puts the stars back: the starless plate plus the stars <c>image remove-stars</c> took out
/// (<see cref="NarrowbandCombination.WithStars"/>, PixelMath's starless + stars). <c>image add-stars</c> calls this.
/// </summary>
/// <remarks>
/// The stars are read as written: a stars image is exactly zero wherever the remover left a pixel alone, which is a
/// value there, not the absent ring a master marks with zero. The plate is read as a master.
/// </remarks>
public sealed class AddStarsOperation : Operation<NoSettings>
{
    /// <summary>The operation's id.</summary>
    public const string Id = "add-stars";

    /// <inheritdoc/>
    public override OperationDescription Description { get; } = new(
        Id,
        Version: 1,
        Title: "Add stars",
        Verb: "image add-stars",
        OperationOutputKind.Stored,
        ExtraInputs: [new OperationInputRole("stars", "The stars image remove-stars wrote beside the starless plate.")],
        Settings: []) { Summary = "Puts the star layer back onto the starless plate." };

    /// <inheritdoc/>
    protected override JsonTypeInfo<NoSettings> SettingsInfo => OperationSettingsJsonContext.Default.NoSettings;

    /// <inheritdoc/>
    public override ImmutableArray<string> CommandLine(NoSettings settings, IReadOnlyList<string> inputs, string output)
        => [StepCommandLine.Program, "image", "add-stars", "--starless", inputs[0], "--stars", inputs[1], "-o", output];

    /// <inheritdoc/>
    public override ValueTask<OperationOutcome> RunAsync(NoSettings settings, IReadOnlyList<OperationInput> inputs, string outputPath, Action<string>? say,
        CancellationToken cancellationToken)
    {
        if (inputs.Count != 2)
        {
            return ValueTask.FromResult(OperationOutcome.BadInput($"add-stars takes a starless plate and its stars, and was handed {inputs.Count} image(s)"));
        }

        if (!inputs[0].TryReadMaster(out var starless, out var wcs, out var refusal)
            || !inputs[1].TryRead(out var stars, out _, out refusal))
        {
            return ValueTask.FromResult(OperationOutcome.BadInput(refusal));
        }

        if (!OperationInputs.OnOneGrid(starless, stars))
        {
            return ValueTask.FromResult(OperationOutcome.BadInput(OperationInputs.NotOnOneGrid));
        }

        OperationOutput.Write(NarrowbandCombination.WithStars(starless, stars), outputPath, wcs);
        say?.Invoke($"wrote {outputPath}");
        return ValueTask.FromResult(OperationOutcome.Done);
    }
}

/// <summary>
/// A narrowband line's emission into a broadband channel, the HaRGB step
/// (<see cref="NarrowbandCombination.AddLineFrom"/>): the line's continuum taken out against the broadband at the scale
/// given, the rest added. <c>image add-line</c> calls this.
/// </summary>
/// <remarks>
/// Run it on starless plates, so no star is left a pit or a ring. The scale is the one number of a colour composition
/// carried by hand: it is measured on the masters WITH their stars (<c>image continuum --dry-run</c>), since on starless
/// plates the only structure the two share is the line.
/// </remarks>
public sealed class AddLineOperation : Operation<AddLineSettings>
{
    /// <summary>The operation's id.</summary>
    public const string Id = "add-line";

    /// <inheritdoc/>
    public override OperationDescription Description { get; } = new(
        Id,
        Version: 1,
        Title: "Add line",
        Verb: "image add-line",
        OperationOutputKind.Stored,
        ExtraInputs: [new OperationInputRole("line", "The narrowband master (H-alpha) whose emission goes into the image.")],
        Settings:
        [
            new OperationSetting("scale", "The continuum scale between the line and the image, as image continuum --dry-run says it on the masters "
                + "with their stars. Needed: there is no default."),
            new OperationSetting("weight", "How much of the pure line goes in, in the image's own units: 1 adds it once more at the line master's "
                + "signal to noise."),
        ]) { Summary = "Adds a narrowband line image to a colour channel as emission." };

    /// <inheritdoc/>
    protected override JsonTypeInfo<AddLineSettings> SettingsInfo => OperationSettingsJsonContext.Default.AddLineSettings;

    /// <inheritdoc/>
    public override string? Refusal(AddLineSettings settings)
    {
        if (settings.Scale is not { } scale || !double.IsFinite(scale))
        {
            return "scale is needed: the continuum scale between the two masters, as image continuum --dry-run says it";
        }

        return double.IsFinite(settings.Weight) ? null : "weight is a number";
    }

    /// <inheritdoc/>
    public override ImmutableArray<string> CommandLine(AddLineSettings settings, IReadOnlyList<string> inputs, string output)
        =>
        [
            StepCommandLine.Program, "image", "add-line", "--broadband", inputs[0], "--line", inputs[1], "-o", output,
            "--scale", StepCommandLine.Number(settings.Scale ?? double.NaN),
            "--weight", StepCommandLine.Number(settings.Weight),
        ];

    /// <inheritdoc/>
    public override ValueTask<OperationOutcome> RunAsync(AddLineSettings settings, IReadOnlyList<OperationInput> inputs, string outputPath, Action<string>? say,
        CancellationToken cancellationToken)
    {
        if (inputs.Count != 2 || settings.Scale is not { } scale)
        {
            return ValueTask.FromResult(OperationOutcome.BadInput("add-line takes a broadband master, the line master and the continuum scale between them"));
        }

        if (!OperationInputs.TryReadMasters(inputs, out var masters, out var wcs, out var refusal))
        {
            return ValueTask.FromResult(OperationOutcome.BadInput(refusal));
        }

        // A mono line on a colour broadband is read against one of its colours, and AddLineFrom would throw where none is named.
        if (masters[1].ChannelCount == 1 && ContinuumSubtractor.ContinuumChannel(masters[1], 0, masters[0]) < 0)
        {
            return ValueTask.FromResult(OperationOutcome.BadInput(ContinuumSubtractor.UnknownColourRefusal(masters[1])));
        }

        var (withLine, weight) = NarrowbandCombination.AddLineFrom(masters[0], masters[1], scale, settings.Weight);
        say?.Invoke(string.Create(CultureInfo.InvariantCulture, $"continuum scale {scale:G5}; the line added at {weight:G4}"));
        OperationOutput.Write(withLine, outputPath, wcs);
        say?.Invoke($"wrote {outputPath}");
        return ValueTask.FromResult(OperationOutcome.Done);
    }
}

/// <summary>
/// The giant stars alone, the step <c>image remove-stars</c> runs before TianWen's own models
/// (<see cref="GiantStarRemoval"/>): a star as bright as Antares is measured on the photo itself, its halo, rays, spikes and
/// reflection, and taken out, with the small stars near it left where they are. <c>image remove-giants</c> calls this.
/// </summary>
/// <remarks>No model runs. A photo with no giant star comes out as it went in, and the step says so. On a plate-solved photo a
/// giant must be a star of the embedded catalogue, as it must in <c>image remove-stars</c> with a model that reads catalogue
/// planes (the shipped one does; with one that reads none that verb hands no catalogue on, and the shape alone decides).</remarks>
public sealed class RemoveGiantsOperation(ICelestialObjectDB? objectDb = null) : Operation<NoSettings>
{
    /// <summary>The operation's id.</summary>
    public const string Id = "remove-giants";

    /// <inheritdoc/>
    /// <remarks>Version 2 (2026-12-23, #2897): a giant with a nebula of its own is taken out too, and the nebula stays; the same settings
    /// give other pixels on a photo with one. Version 3 (2026-12-24, #2913): beside a bright neighbour of a giant no hard edge stays and no
    /// small star loses a part of itself; the same settings give other pixels on a photo with a giant. Version 4 (2026-12-25, #2919): what a
    /// telescope draws at the same place beside all giants of a photo goes with them; the same settings give other pixels on a photo with several.</remarks>
    public override OperationDescription Description { get; } = new(
        Id,
        Version: 4,
        Title: "Remove giant stars",
        Verb: "image remove-giants",
        OperationOutputKind.Stored,
        ExtraInputs: [],
        Settings: []) { Summary = "Takes the few giant stars out by measuring them, and leaves every other star." };

    /// <inheritdoc/>
    protected override JsonTypeInfo<NoSettings> SettingsInfo => OperationSettingsJsonContext.Default.NoSettings;

    /// <summary>The catalogue a giant must be in on a plate-solved photo, where one is at hand here.</summary>
    public override string ServedBy(NoSettings settings) => objectDb is null ? string.Empty : $"giants of the {CatalogueScene.Source} catalogue";

    /// <inheritdoc/>
    public override ImmutableArray<string> CommandLine(NoSettings settings, IReadOnlyList<string> inputs, string output)
        => [StepCommandLine.Program, "image", "remove-giants", inputs[0], "-o", output];

    /// <inheritdoc/>
    public override async ValueTask<OperationOutcome> RunAsync(NoSettings settings, IReadOnlyList<OperationInput> inputs, string outputPath, Action<string>? say,
        CancellationToken cancellationToken)
    {
        if (inputs.Count != 1)
        {
            return OperationOutcome.BadInput($"remove-giants takes one image, and was handed {inputs.Count}");
        }

        if (!inputs[0].TryReadMaster(out var master, out var wcs, out var refusal))
        {
            return OperationOutcome.BadInput(refusal);
        }

        var catalogue = objectDb is null ? null : await CatalogueScene.FromSolutionAsync(wcs, master.Width, master.Height, objectDb, cancellationToken);
        var (plate, giants) = await Task.Run(() => GiantStarRemoval.Apply(master, catalogue, progress: null, cancellationToken), cancellationToken);
        foreach (var giant in giants)
        {
            say?.Invoke($"{inputs[0].Name}: giant star taken out by measurement {giant.Describe()}");
        }

        if (giants.IsEmpty)
        {
            say?.Invoke($"{inputs[0].Name}: no giant star, so nothing was taken out");
        }

        OperationOutput.WriteWithCounts(plate, outputPath, wcs, inputs[0]);
        say?.Invoke($"wrote {outputPath}");
        return OperationOutcome.Done;
    }
}

/// <summary>
/// The dig fill alone, the step <c>image remove-stars</c> runs after TianWen's own models
/// (<see cref="NarrowbandCombination.FillDigsAlone"/>, #2204): where a star was taken, a hole dug under it is filled to
/// the sky around it, and the plate is then held at or under the input. <c>image fill-digs</c> calls this.
/// </summary>
/// <remarks>
/// The plate is read as written: remove-stars wrote its absent pixels as NaN, and an exact zero in it is a value the
/// model gave. The master the stars were removed from is read as a master. No model runs.
/// </remarks>
public sealed class FillDigsOperation : Operation<FillDigsSettings>
{
    /// <summary>The operation's id.</summary>
    public const string Id = "fill-digs";

    /// <inheritdoc/>
    /// <remarks>Version 2 (2026-12-12, #2701 R1.7): the hold is floored at the sky where the input is itself a hole
    /// (<see cref="NarrowbandCombination.AtOrUnderPlane"/>), so a master's own hole at a clipped core is no longer copied into
    /// the plate; the same settings give other pixels on such a master.</remarks>
    public override OperationDescription Description { get; } = new(
        Id,
        Version: 2,
        Title: "Fill digs",
        Verb: "image fill-digs",
        OperationOutputKind.Stored,
        ExtraInputs: [new OperationInputRole("input", "The master the stars were removed from.")],
        Settings:
        [
            new OperationSetting("keepOvershoot", "Leave the filled plate where it stands over the input. By default it is held at or under "
                + "the input (at or under the sky where the input is itself a hole, #2701), as remove-stars holds it."),
        ]) { Summary = "Fills the dark rings a star remover leaves around bright stars from the pixels around them." };

    /// <inheritdoc/>
    protected override JsonTypeInfo<FillDigsSettings> SettingsInfo => OperationSettingsJsonContext.Default.FillDigsSettings;

    /// <inheritdoc/>
    public override ImmutableArray<string> CommandLine(FillDigsSettings settings, IReadOnlyList<string> inputs, string output)
    {
        ImmutableArray<string> line = [StepCommandLine.Program, "image", "fill-digs", "--input", inputs[1], "--starless", inputs[0], "-o", output];
        return settings.KeepOvershoot ? line.Add("--keep-overshoot") : line;
    }

    /// <inheritdoc/>
    public override ValueTask<OperationOutcome> RunAsync(FillDigsSettings settings, IReadOnlyList<OperationInput> inputs, string outputPath, Action<string>? say,
        CancellationToken cancellationToken)
    {
        if (inputs.Count != 2)
        {
            return ValueTask.FromResult(OperationOutcome.BadInput($"fill-digs takes a starless plate and the master it came from, and was handed {inputs.Count} image(s)"));
        }

        // The master's plate solution, as the verb has always written it.
        if (!inputs[1].TryReadMaster(out var input, out var wcs, out var refusal)
            || !inputs[0].TryRead(out var starless, out _, out refusal))
        {
            return ValueTask.FromResult(OperationOutcome.BadInput(refusal));
        }

        if (!OperationInputs.OnOneGrid(input, starless))
        {
            return ValueTask.FromResult(OperationOutcome.BadInput(OperationInputs.NotOnOneGrid));
        }

        var (plate, share) = NarrowbandCombination.FillDigsAlone(input, starless, holdAtOrUnderPlane: !settings.KeepOvershoot);
        say?.Invoke(string.Create(CultureInfo.InvariantCulture, $"{inputs[0].Name}: dig-fill step covered {share:P1} of the pixels"));
        OperationOutput.Write(plate, outputPath, wcs);
        say?.Invoke($"wrote {outputPath}");
        return ValueTask.FromResult(OperationOutcome.Done);
    }
}
