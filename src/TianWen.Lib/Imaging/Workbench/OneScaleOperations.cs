using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Astrometry.Catalogs;
using TianWen.Lib.Imaging.Enhancement;
using TianWen.Lib.Imaging.Stacking;
using TianWen.Lib.Imaging.StarRemoval;

namespace TianWen.Lib.Imaging.Workbench;

/// <summary>What the operations several images go through in one run share.</summary>
internal static class JointCommandLine
{
    /// <summary>The start of such a command: the verb, every image, and <c>-o</c> once for each image's main result, in
    /// the images' order.</summary>
    public static ImmutableArray<string>.Builder Start(string verb, IReadOnlyList<string> members, IReadOnlyList<StepOutputs> outputs)
    {
        var line = ImmutableArray.CreateBuilder<string>();
        line.Add(StepCommandLine.Program);
        line.Add("image");
        line.Add(verb);
        line.AddRange(members);
        foreach (var output in outputs)
        {
            line.Add("-o");
            line.Add(output.Path);
        }

        return line;
    }

    /// <summary>Says why the images and the places for their results do not pair up, or null when they do.</summary>
    public static string? Mismatch(string id, IReadOnlyList<OperationInput> members, IReadOnlyList<StepOutputs> outputs)
        => members.Count == 0 ? $"'{id}' was handed no image"
            : members.Count != outputs.Count ? $"'{id}' was handed {members.Count} image(s) and {outputs.Count} place(s) for their results"
            : null;
}

/// <summary>
/// Blurs every sharper master to the widest one's star width (<see cref="PsfMatch.ToWidestAsync"/>), the fallback
/// where no deblurrer serves. <c>image match-psf</c> calls this.
/// </summary>
/// <remarks>Use the results for the colour and the measurements, never for a luminance.</remarks>
public sealed class MatchPsfOperation : JointOperation<NoSettings>
{
    /// <summary>The operation's id.</summary>
    public const string Id = "match-psf";

    /// <inheritdoc/>
    public override OperationDescription Description { get; } = new(
        Id, Version: 1, Title: "Match PSF", Verb: "image match-psf", OperationOutputKind.Stored, ExtraInputs: [], Settings: [])
    { Summary = "Blurs each image to the star size of the softest one, so the images share one star shape.",
        Joint = true,
    };

    /// <inheritdoc/>
    protected override JsonTypeInfo<NoSettings> SettingsInfo => OperationSettingsJsonContext.Default.NoSettings;

    /// <inheritdoc/>
    public override ImmutableArray<string> CommandLine(NoSettings settings, IReadOnlyList<string> members, IReadOnlyList<StepOutputs> outputs)
        => JointCommandLine.Start("match-psf", members, outputs).ToImmutable();

    /// <inheritdoc/>
    public override async ValueTask<OperationOutcome> RunJointAsync(NoSettings settings, IReadOnlyList<OperationInput> members, IReadOnlyList<StepOutputs> outputs,
        Action<string>? say, CancellationToken cancellationToken)
    {
        if (JointCommandLine.Mismatch(Id, members, outputs) is { } mismatch)
        {
            return OperationOutcome.BadInput(mismatch);
        }

        if (!OperationInputs.TryReadMasters(members, out var masters, out var wcs, out var refusal))
        {
            return OperationOutcome.BadInput(refusal);
        }

        var (matched, report, target) = await PsfMatch.ToWidestAsync(masters, cancellationToken);
        for (var i = 0; i < matched.Length; i++)
        {
            say?.Invoke(string.Create(CultureInfo.InvariantCulture,
                $"{members[i].Name}: FWHM {report[i].FwhmBefore:F2} px, blurred by sigma {report[i].Sigma:F2} to {report[i].FwhmAfter:F2} (target {target:F2})"));
            OperationOutput.Write(matched[i], outputs[i].Path, wcs);
            say?.Invoke($"wrote {outputs[i].Path}");
        }

        return OperationOutcome.Done;
    }
}

/// <summary>
/// Whole-frame deconvolution (RC-Astro BlurXTerminator) and nothing else, run before the stars come out
/// (<see cref="NarrowbandCombination.DeblurAsync"/>): linear in, linear out, each result on its input's scale, several
/// masters on one scale with the headroom below the deblurrer's ceiling. <c>image deblur</c> calls this.
/// </summary>
public sealed class DeblurOperation(IImageDeblurrer? deblurrer = null) : JointOperation<DeblurSettings>
{
    /// <summary>The operation's id.</summary>
    public const string Id = "deblur";

    /// <inheritdoc/>
    /// <remarks>Version 2 (2026-11-26, #2504): the result says it is on a unit scale (<c>UNITREF</c>,
    /// <see cref="ImageMeta.UnitReferred"/>), so a star the deblur lifted past 2.0 no longer makes every reader take the
    /// file for ADU. A version 1 result, which every step after it divided by its lifted star, runs again. Version 3 (2026-12-17,
    /// #2820): a photo marked <c>BOTTOM-UP</c> no longer comes back from an RC-Astro tool upside down; the same settings give
    /// other pixels on such a photo. Version 4 (2026-12-22): its input's coverage and saturation go with the result, for the steps
    /// after it; its own pixels are as they were. Version 5 (2027-01-02, #2573): a hole inside the picture is filled for TianWen's own
    /// deblur as in the enhance's version 14.</remarks>
    public override OperationDescription Description { get; } = new(
        Id, Version: 5, Title: "Deblur", Verb: "image deblur", OperationOutputKind.Stored, ExtraInputs: [],
        Settings:
        [
            new OperationSetting("headroom", "The brightest input pixel goes to the deblurrer at 1/headroom of its ceiling, so no sharpened star clips.",
                "BlurX lifted LDN 1622's brightest star to 3.4 times its input peak; at 4 no pixel came back clipped, and the result agreed "
                + "with 8's to 0.7 percent on star pixels (NarrowbandCombination.DefaultDeblurHeadroom)."),
        ])
    { Summary = "Sharpens stars and detail, keeping their brightness: it takes out the blur of the telescope and the seeing.",
        Needs = "RC-Astro's BlurXTerminator, installed and licensed,",
        Joint = true,
    };

    /// <inheritdoc/>
    protected override JsonTypeInfo<DeblurSettings> SettingsInfo => OperationSettingsJsonContext.Default.DeblurSettings;

    /// <inheritdoc/>
    public override string? Refusal(DeblurSettings settings)
        => float.IsFinite(settings.Headroom) && settings.Headroom >= 1f ? null : "headroom is 1 or more";

    /// <summary>The deblurrer registered here; empty where there is none.</summary>
    public override string ServedBy(DeblurSettings settings) => Served(settings).By;

    /// <inheritdoc/>
    public override string ServedTag(DeblurSettings settings) => Served(settings).Tag;

    /// <summary>The name and the origin word from one resolution of the role (<see cref="IEnhancerAvailability.ServedOf"/>).</summary>
    public override (string By, string Tag) Served(DeblurSettings settings)
    {
        var (name, tag) = IEnhancerAvailability.ServedOf(deblurrer, EnhanceOptions.Default);
        return (name, tag);
    }

    /// <inheritdoc/>
    public override ImmutableArray<string> CommandLine(DeblurSettings settings, IReadOnlyList<string> members, IReadOnlyList<StepOutputs> outputs)
    {
        var line = JointCommandLine.Start("deblur", members, outputs);
        line.Add("--headroom");
        line.Add(StepCommandLine.Number(settings.Headroom));
        return line.ToImmutable();
    }

    /// <inheritdoc/>
    public override async ValueTask<OperationOutcome> RunJointAsync(DeblurSettings settings, IReadOnlyList<OperationInput> members, IReadOnlyList<StepOutputs> outputs,
        Action<string>? say, CancellationToken cancellationToken)
    {
        if (JointCommandLine.Mismatch(Id, members, outputs) is { } mismatch)
        {
            return OperationOutcome.BadInput(mismatch);
        }

        if (!IEnhancerAvailability.Serves(deblurrer, 1, EnhanceOptions.Default))
        {
            return OperationOutcome.NotServed(
                "no deblurrer serves here. It comes from RC-Astro: install the rc-astro CLI and license BlurXTerminator, or set RC_ASTRO_CLI.");
        }

        if (!OperationInputs.TryReadMasters(members, out var masters, out var wcs, out var refusal))
        {
            return OperationOutcome.BadInput(refusal);
        }

        var (deblurred, atCeiling) = await NarrowbandCombination.DeblurAsync(masters, deblurrer, settings.Headroom, cancellationToken);
        for (var i = 0; i < deblurred.Length; i++)
        {
            var before = MasterAlignment.MedianFwhm(await MasterAlignment.FindStarsAsync(masters[i], cancellationToken));
            var after = MasterAlignment.MedianFwhm(await MasterAlignment.FindStarsAsync(deblurred[i], cancellationToken));
            say?.Invoke(string.Create(CultureInfo.InvariantCulture, $"{members[i].Name}: FWHM {before:F2} px -> {after:F2} ({deblurrer.Name})"));
            OperationOutput.WriteWithCounts(deblurred[i], outputs[i].Path, wcs, members[i]);
            say?.Invoke($"wrote {outputs[i].Path}");
        }

        if (atCeiling > 0)
        {
            say?.Invoke($"{atCeiling} pixels reached the deblurrer's ceiling and are clipped: raise the headroom.");
        }

        return OperationOutcome.Done;
    }
}

/// <summary>
/// Noise reduction and nothing else (<see cref="NarrowbandCombination.DenoiseAsync"/>: RC-Astro NoiseXTerminator
/// where licensed, else the in-house denoiser, which takes colour only), each result on its input's scale.
/// <c>image denoise</c> calls this.
/// </summary>
/// <remarks>
/// Hand it STARLESS planes: the stars are never denoised. The verb's <c>--colour</c> (three mono planes denoised as
/// one colour image) is not this operation: there the order of the planes is their colour, and a run here must not
/// depend on the order its images are handed in.
/// </remarks>
public sealed class DenoiseOperation(IDenoiseEnhancer? denoiser = null) : JointOperation<DenoiseSettings>
{
    /// <summary>The operation's id.</summary>
    public const string Id = "denoise";

    /// <inheritdoc/>
    /// <remarks>Version 2 (2026-11-26, the enhance retrofit): the one denoise, the enhance's gated passes
    /// (<see cref="NarrowbandCombination.DenoisePassesAsync"/>, up to three, each kept while it takes enough off the coarse sky
    /// noise) where it ran one pass, so the same settings give other pixels. Version 3 (2026-12-07, #2652): each member's coverage
    /// plane reaches the denoise, as it does the sharpen's, so a master's thin border is held to its own noise. Version 4 (2026-12-17,
    /// #2820): a photo marked <c>BOTTOM-UP</c> no longer comes back from an RC-Astro tool upside down; the same settings give
    /// other pixels on such a photo. Version 5 (2026-12-22): a crop's cut of the coverage reaches the denoise in the app's worker
    /// process too, where it was handed none and one key had two results; and the counts beside an image go on with its
    /// result (<see cref="OperationOutput.WriteWithCounts"/>). Version 6 (2027-01-02): the empty canvas round a picture is no longer counted as
    /// sky where the noise is measured (<see cref="Image.EstimateNoiseProfile"/>), which sets NoiseXTerminator's strength.</remarks>
    public override OperationDescription Description { get; } = new(
        Id, Version: 6, Title: "Denoise", Verb: "image denoise", OperationOutputKind.Stored, ExtraInputs: [],
        Settings:
        [
            new OperationSetting("strength", "Strength in 0 to 1. Left out: the denoiser's own (NoiseXTerminator's is set from each plate's noise).") { Label = "Strength", Everyday = true },
        ])
    { Summary = "Smooths the noise in the image while it keeps the detail.",
        Needs = "TianWen's own denoiser or RC-Astro's NoiseXTerminator, installed and licensed,",
        Joint = true,
    };

    /// <inheritdoc/>
    protected override JsonTypeInfo<DenoiseSettings> SettingsInfo => OperationSettingsJsonContext.Default.DenoiseSettings;

    /// <inheritdoc/>
    public override string? Refusal(DenoiseSettings settings)
        => settings.Strength is null or (>= 0f and <= 1f) ? null : "strength is 0 to 1, or left out for the denoiser's own";

    /// <summary>The denoiser registered here; empty where there is none.</summary>
    public override string ServedBy(DenoiseSettings settings) => Served(settings).By;

    /// <inheritdoc/>
    public override string ServedTag(DenoiseSettings settings) => Served(settings).Tag;

    /// <summary>The name and the origin word from one resolution of the role (<see cref="IEnhancerAvailability.ServedOf"/>).</summary>
    public override (string By, string Tag) Served(DenoiseSettings settings)
    {
        var (name, tag) = IEnhancerAvailability.ServedOf(denoiser, EnhanceOptions.Default);
        return (name, tag);
    }

    /// <inheritdoc/>
    public override ImmutableArray<string> CommandLine(DenoiseSettings settings, IReadOnlyList<string> members, IReadOnlyList<StepOutputs> outputs)
    {
        var line = JointCommandLine.Start("denoise", members, outputs);
        if (settings.Strength is { } strength)
        {
            line.Add("--strength");
            line.Add(StepCommandLine.Number(strength));
        }

        return line.ToImmutable();
    }

    /// <summary>The denoiser's options for these settings.</summary>
    public static EnhanceOptions OptionsOf(DenoiseSettings settings)
        => settings.Strength is { } strength
            ? new EnhanceOptions(Tuning: new EnhanceTuning(DenoiseStrength: Math.Clamp(strength, 0f, 1f)))
            : EnhanceOptions.Default;

    /// <inheritdoc/>
    public override async ValueTask<OperationOutcome> RunJointAsync(DenoiseSettings settings, IReadOnlyList<OperationInput> members, IReadOnlyList<StepOutputs> outputs,
        Action<string>? say, CancellationToken cancellationToken)
    {
        if (JointCommandLine.Mismatch(Id, members, outputs) is { } mismatch)
        {
            return OperationOutcome.BadInput(mismatch);
        }

        if (!OperationInputs.TryReadMasters(members, out var masters, out var wcs, out var refusal))
        {
            return OperationOutcome.BadInput(refusal);
        }

        var options = OptionsOf(settings);
        if (!IEnhancerAvailability.Serves(denoiser, masters[0].ChannelCount, options))
        {
            return OperationOutcome.NotServed(
                "no denoiser serves this input here. Register one with AddRcAstroAi() (NoiseXTerminator, else TianWen's own N2N model on colour data).");
        }

        // Each member's own coverage plane (its sidecar, or what a crop cut from its source's), so the thin border is held to the
        // coverage-scaled noise as image sharpen holds it (#2652). A plane on another grid than its member gets none.
        // All the masters still go through ONE run on one scale, as the doc says; the coverage planes ride beside them.
        var coverages = new Image?[masters.Length];
        Image[] denoised;
        try
        {
            for (var i = 0; i < masters.Length; i++)
            {
                coverages[i] = members[i].ReadMap(MasterMap.Coverage, masters[i].Width, masters[i].Height);
            }

            denoised = await NarrowbandCombination.DenoisePassesAsync(masters, denoiser, DenoiseVariant.Default, options,
                progress: null, logger: null, coverages, cancellationToken);
        }
        finally
        {
            foreach (var coverage in coverages)
            {
                coverage?.Release();
            }
        }

        for (var i = 0; i < denoised.Length; i++)
        {
            say?.Invoke(string.Create(CultureInfo.InvariantCulture,
                $"{members[i].Name}: noise {SyntheticLuminance.BlockNoise(masters[i]):G4} -> {SyntheticLuminance.BlockNoise(denoised[i]):G4} over {SyntheticLuminance.NoiseBlockPx} px blocks ({denoiser.Name}, strength {ColourComposition.DescribeStrength(options)})"));
            OperationOutput.WriteWithCounts(denoised[i], outputs[i].Path, wcs, members[i]);
            say?.Invoke($"wrote {outputs[i].Path}");
        }

        return OperationOutcome.Done;
    }
}

/// <summary>
/// Three mono planes denoised together as ONE colour image, so the denoiser sees their colour
/// (<see cref="NarrowbandCombination.DenoiseColourAsync"/>), and handed back as three, each on its own scale.
/// <c>image denoise --colour</c> calls this.
/// </summary>
/// <remarks>
/// <para>Its own image is red, and it takes green and blue: which plane is which colour is its place among the
/// inputs. That is why this is not <see cref="DenoiseOperation"/>, whose images go through in any order.</para>
/// <para>Red's plane is the step's own result; green's and blue's are its extra results, each an image of the project
/// that starts from the step (<see cref="ProjectImage.Result"/>).</para>
/// <para>Hand it STARLESS planes: the stars are never denoised.</para>
/// </remarks>
public sealed class DenoiseColourOperation(IDenoiseEnhancer? denoiser = null) : MultiResultOperation<DenoiseSettings>
{
    /// <summary>The operation's id.</summary>
    public const string Id = "denoise-colour";

    /// <summary>The name of the extra result that is the green plane.</summary>
    public const string Green = "green";

    /// <summary>The name of the extra result that is the blue plane.</summary>
    public const string Blue = "blue";

    /// <inheritdoc/>
    /// <remarks>Version 2 (2026-11-26, the enhance retrofit): the gated passes, as the single denoise. Version 3 (2026-12-17,
    /// #2820): a photo marked <c>BOTTOM-UP</c> no longer comes back from an RC-Astro tool upside down; the same settings give
    /// other pixels on such a photo. Version 4 (2026-12-22): the counts beside each plane go on with its result
    /// (<see cref="OperationOutput.WriteWithCounts"/>). Version 5 (2027-01-02): the noise is measured without the empty canvas, as the single
    /// denoise does since its version 6.</remarks>
    public override OperationDescription Description { get; } = new(
        Id, Version: 5, Title: "Denoise as colour", Verb: "image denoise --colour", OperationOutputKind.Stored,
        ExtraInputs:
        [
            new OperationInputRole("green", "The green plane."),
            new OperationInputRole("blue", "The blue plane."),
        ],
        Settings:
        [
            new OperationSetting("strength", "Strength in 0 to 1. Left out: the denoiser's own (NoiseXTerminator's is set from each plate's noise)."),
        ])
    { Summary = "Lowers the noise of three planes together as one colour image, and hands each plane back.",
        ExtraResults =
        [
            new OperationResultRole(Green, "The green plane, denoised."),
            new OperationResultRole(Blue, "The blue plane, denoised."),
        ],
    };

    /// <inheritdoc/>
    protected override JsonTypeInfo<DenoiseSettings> SettingsInfo => OperationSettingsJsonContext.Default.DenoiseSettings;

    /// <inheritdoc/>
    public override string? Refusal(DenoiseSettings settings)
        => settings.Strength is null or (>= 0f and <= 1f) ? null : "strength is 0 to 1, or left out for the denoiser's own";

    /// <summary>The denoiser registered here; empty where there is none.</summary>
    public override string ServedBy(DenoiseSettings settings) => Served(settings).By;

    /// <inheritdoc/>
    public override string ServedTag(DenoiseSettings settings) => Served(settings).Tag;

    /// <summary>The name and the origin word from one resolution of the role (<see cref="IEnhancerAvailability.ServedOf"/>).</summary>
    public override (string By, string Tag) Served(DenoiseSettings settings)
    {
        var (name, tag) = IEnhancerAvailability.ServedOf(denoiser, EnhanceOptions.Default);
        return (name, tag);
    }

    /// <summary>Where the three planes go: red's as the main result, green's and blue's as the extra ones.</summary>
    public static StepOutputs Outputs(string red, string green, string blue)
        => new(red) { Extra = ImmutableDictionary<string, string>.Empty.Add(Green, green).Add(Blue, blue) };

    /// <inheritdoc/>
    public override ImmutableArray<string> CommandLine(DenoiseSettings settings, IReadOnlyList<string> inputs, StepOutputs outputs)
    {
        var line = ImmutableArray.CreateBuilder<string>();
        line.Add(StepCommandLine.Program);
        line.Add("image");
        line.Add("denoise");
        line.AddRange(inputs);
        line.Add("--colour");
        // -o once for each plane in the planes' order, as the verb takes it. A plane with no place is not named.
        foreach (var place in Places(outputs))
        {
            if (place is not null)
            {
                line.Add("-o");
                line.Add(place);
            }
        }

        if (settings.Strength is { } strength)
        {
            line.Add("--strength");
            line.Add(StepCommandLine.Number(strength));
        }

        return line.ToImmutable();
    }

    /// <inheritdoc/>
    public override async ValueTask<OperationOutcome> RunAsync(DenoiseSettings settings, IReadOnlyList<OperationInput> inputs, StepOutputs outputs,
        Action<string>? say, CancellationToken cancellationToken)
    {
        if (inputs.Count != 3)
        {
            return OperationOutcome.BadInput($"'{Id}' takes three mono planes, red, green and blue, and was handed {inputs.Count}");
        }

        if (!OperationInputs.TryReadMasters(inputs, out var masters, out var wcs, out var refusal))
        {
            return OperationOutcome.BadInput(refusal);
        }

        var options = DenoiseOperation.OptionsOf(settings);
        if (!IEnhancerAvailability.Serves(denoiser, 3, options))
        {
            return OperationOutcome.NotServed(
                "no denoiser serves this input here. Register one with AddRcAstroAi() (NoiseXTerminator, else TianWen's own N2N model on colour data).");
        }

        var denoised = await NarrowbandCombination.DenoiseColourAsync(masters[0], masters[1], masters[2], denoiser, options, cancellationToken);
        var places = Places(outputs);
        for (var i = 0; i < denoised.Length; i++)
        {
            say?.Invoke(string.Create(CultureInfo.InvariantCulture,
                $"{inputs[i].Name}: noise {SyntheticLuminance.BlockNoise(masters[i]):G4} -> {SyntheticLuminance.BlockNoise(denoised[i]):G4} over {SyntheticLuminance.NoiseBlockPx} px blocks ({denoiser.Name}, strength {ColourComposition.DescribeStrength(options)})"));
            if (places[i] is { } place)
            {
                OperationOutput.WriteWithCounts(denoised[i], place, wcs, inputs[i]);
                say?.Invoke($"wrote {place}");
            }
        }

        return OperationOutcome.Done;
    }

    // The place of each plane's result, in the planes' order; null for one that has none.
    private static string?[] Places(StepOutputs outputs)
        => [outputs.Path, outputs.Extra.TryGetValue(Green, out var green) ? green : null, outputs.Extra.TryGetValue(Blue, out var blue) ? blue : null];
}

/// <summary>
/// Star removal (<see cref="NarrowbandCombination"/>'s split, with its core protection and dig fill): the starless
/// plate, and as an extra result the stars it took out, each on its input's scale, so
/// <see cref="AddStarsOperation"/> puts them back exactly. <c>image remove-stars</c> calls <see cref="SplitAsync"/>.
/// </summary>
/// <remarks>
/// <para>Several masters go through on one scale, so a scale measured between two of them still holds between their
/// plates.</para>
/// <para>What serves it is in the step's key: the remover's name and, with core protection on, the star catalogue
/// that would answer for the stars inside a core.</para>
/// </remarks>
public sealed class RemoveStarsOperation(IStarRemover? starRemover = null, ICelestialObjectDB? objectDb = null, ILogger<RemoveStarsOperation>? logger = null)
    : JointOperation<RemoveStarsSettings>
{
    /// <summary>The operation's id.</summary>
    public const string Id = "remove-stars";

    /// <summary>The name of its extra result: the stars it took out.</summary>
    public const string Stars = "stars";

    /// <inheritdoc/>
    /// <remarks>Version 2 (2026-11-26, the enhance retrofit): masters that fit <c>[0, 1]</c> go to the remover as they are,
    /// as the enhance has always handed its remover a plate, where they were divided up to a peak of 1; one divisor for
    /// every master still, and one that does not fit (a deblurred master, above 1) is still divided by its peak. The same
    /// settings give other pixels. Version 3 (2026-12-03): StarXTerminator runs at its largest tile overlap, 0.5
    /// (<c>RcAstroStarRemover.TileOverlap</c>), and TianWen's own remover at two views where it ran eight; the same
    /// settings give other pixels again. Version 4 (2026-12-12, #2701 R1.7): the hold is floored at the sky where the input is
    /// itself a hole (<see cref="NarrowbandCombination.AtOrUnderPlane"/>), so a master's own hole at a clipped core is no
    /// longer copied into the plate; the same settings give other pixels on such a master. Version 5 (2026-12-17,
    /// #2820): a photo marked <c>BOTTOM-UP</c> no longer comes back from an RC-Astro tool upside down; the same settings give
    /// other pixels on such a photo. Version 6 (2026-12-18, #2831, the owner's word): TianWen's own model reads its noise plane
    /// from the standard error the stack measured beside each master by default (<see cref="RemoveStarsSettings.MeasuredNoise"/>);
    /// the same settings give other pixels on a master with that sidecar. Version 7 (2026-12-22): that standard error is read after a
    /// crop and after a plate solve too, in this process as in the app's worker (one key had two results after a solve), and the
    /// plate keeps its input's coverage and saturation for the steps after it. Version 8 (2026-12-23): a giant star is taken out by
    /// measurement before TianWen's own model sees the photo (<see cref="RemoveStarsSettings.RemoveGiants"/>); the same settings
    /// give other pixels on a photo with one. Version 9 (2026-12-23, #2897): so is a giant with a nebula of its own, and the nebula
    /// stays; the same settings give other pixels on a photo with one. Version 10 (2026-12-24, #2913): beside a bright neighbour of a giant
    /// no hard edge stays and no small star loses a part of itself; the same settings give other pixels on a photo with a giant. Version 11
    /// (2026-12-25, #2919): what a telescope draws at the same place beside all giants of a photo goes with them; the same settings give other pixels
    /// on a photo with several.</remarks>
    public override OperationDescription Description { get; } = new(
        Id, Version: 11, Title: "Remove stars", Verb: "image remove-stars", OperationOutputKind.Stored, ExtraInputs: [],
        Settings:
        [
            new OperationSetting("protectCores", "Keep the brightest part of each galaxy or nebula out of the stars, whichever remover runs: a nucleus "
                + "or a bright knot a remover takes as a star stays in the starless plate (#1658).") { Label = "Protect bright cores", Everyday = true },
            new OperationSetting("catalogue", "The star catalogue asked for the stars inside a protected core, which then stay removed (a plate-solved "
                + "master only): auto, embedded or none."),
            new OperationSetting("removeGiants", "Take the giant stars out by measurement first: a star as bright as Antares is far larger than anything TianWen's "
                + "own model knows, and it leaves a stump of it. StarXTerminator is handed the photo as it is.") { Label = "Giant stars first", Everyday = true },
            new OperationSetting("fillDigs", "Fill the holes TianWen's own models dig under the stars they take (#2204). RC-Astro's plate is never touched.") { Label = "Fill digs", Everyday = true },
            new OperationSetting("keepOvershoot", "Leave the plate as the remover wrote it. By default it is held at or under its input, so the stars are "
                + "never negative and plate plus stars is the input (#2433); where the input is itself a hole under the sky about a removed "
                + "star (a clipped core's), at or under that sky instead, so the hole is not copied (#2701).") { Label = "Keep overshoot", Everyday = true },
            new OperationSetting("removeHalos", "Take the discs round the bright stars off the finished plate and off the stars, whichever of the two the remover left "
                + "them in: flat, round light with an edge, as a filter throws it (#1659). A nebula round a star has no such edge and stays, and so does a soft glow. Put back "
                + "together the two are the input without its halos.") { Label = "Take halos off", Everyday = true },
            new OperationSetting("measuredNoise", "Hand TianWen's own remover the noise the stack measured in each part of the image, where the master has it "
                + "beside it, so it can tell a faint star from the grain around it. Off, the noise is estimated from the picture. Another remover is handed none.")
                { Label = "Use the measured noise" },
        ])
    { Summary = "Splits the image into a starless plate and a star layer.",
        Joint = true,
        ExtraResults = [new OperationResultRole(Stars, "The stars it took out: the input less its starless plate.")],
    };

    /// <inheritdoc/>
    protected override JsonTypeInfo<RemoveStarsSettings> SettingsInfo => OperationSettingsJsonContext.Default.RemoveStarsSettings;

    /// <summary>The remover registered here and, with core protection on, the catalogue that would answer.</summary>
    public override string ServedBy(RemoveStarsSettings settings) => Served(settings).By;

    /// <summary>The name (with the core catalogue) and the origin word from one resolution of the remover (<see cref="IEnhancerAvailability.ServedOf"/>).</summary>
    public override (string By, string Tag) Served(RemoveStarsSettings settings)
    {
        var (name, tag) = IEnhancerAvailability.ServedOf(starRemover, EnhanceOptions.Default);
        // A remover that reads catalogue planes (R16) is served by the catalogue too, and its rule's version.
        var catalogue = starRemover is { TakesCatalogue: true } ? "; " + CatalogueScene.StepKeyWords : string.Empty;
        return (name + catalogue + (settings.ProtectCores ? "; cores by " + CoreCatalogue.Source(settings.Catalogue) : string.Empty), tag);
    }

    /// <inheritdoc/>
    public override string ServedTag(RemoveStarsSettings settings) => Served(settings).Tag;

    /// <inheritdoc/>
    public override ImmutableArray<string> CommandLine(RemoveStarsSettings settings, IReadOnlyList<string> members, IReadOnlyList<StepOutputs> outputs)
    {
        var line = JointCommandLine.Start("remove-stars", members, outputs);
        if (outputs.All(static output => output.Extra.ContainsKey(Stars)))
        {
            foreach (var output in outputs)
            {
                line.Add("--stars-output");
                line.Add(output.Extra[Stars]);
            }
        }
        else
        {
            line.Add("--no-stars");
        }

        if (!settings.ProtectCores)
        {
            line.Add("--no-protect-cores");
        }
        else
        {
            line.Add("--core-catalogue");
            line.Add(CoreCatalogue.Word(settings.Catalogue));
        }

        if (!settings.RemoveGiants)
        {
            line.Add("--no-giant-step");
        }

        if (!settings.FillDigs)
        {
            line.Add("--no-fill-digs");
        }

        if (settings.KeepOvershoot)
        {
            line.Add("--keep-overshoot");
        }

        if (settings.RemoveHalos)
        {
            line.Add("--remove-halos");
        }

        if (!settings.MeasuredNoise)
        {
            line.Add("--no-measured-noise");
        }

        return line.ToImmutable();
    }

    /// <inheritdoc/>
    public override async ValueTask<OperationOutcome> RunJointAsync(RemoveStarsSettings settings, IReadOnlyList<OperationInput> members, IReadOnlyList<StepOutputs> outputs,
        Action<string>? say, CancellationToken cancellationToken)
    {
        if (starRemover is null)
        {
            return OperationOutcome.NotServed("no star remover serves here (RC-Astro StarXTerminator where licensed, else TianWen's own where its weights are installed).");
        }

        try
        {
            return await SplitAsync(starRemover, settings, members, outputs, say, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A remover is a model that can fail on a frame, or turn out not to be licensed at its first use; the step
            // says so and a run goes on to the next image. A cancellation is not a failure and is not caught.
            logger?.LogError(ex, "Star removal failed for {Input}", members[0].Name);
            return OperationOutcome.Failed(ex.Message);
        }
    }

    /// <summary>
    /// The split through <paramref name="remover"/>: what <c>image remove-stars</c> calls, with the registered remover
    /// or with one of its own (weights named on its command line). A remover's own failure is thrown.
    /// </summary>
    public ValueTask<OperationOutcome> SplitAsync(IStarRemover remover, RemoveStarsSettings settings, IReadOnlyList<OperationInput> members,
        IReadOnlyList<StepOutputs> outputs, Action<string>? say, CancellationToken cancellationToken)
        => SplitAsync(remover, settings, members, outputs, RemoveStarsCatalogueRead.Plain, say, cancellationToken);

    /// <summary>
    /// The split, with how a remover that reads catalogue planes (R16) is given them: the frame's scene from its plate
    /// solution, its planted stars entered as a catalogue would list them (<paramref name="catalogue"/>'s plants, a scoring
    /// read's <c>--catalogue-extra</c>), or blank planes on any frame (<c>--no-catalogue</c>). A remover that reads none is
    /// run as without it.
    /// </summary>
    public async ValueTask<OperationOutcome> SplitAsync(IStarRemover remover, RemoveStarsSettings settings, IReadOnlyList<OperationInput> members,
        IReadOnlyList<StepOutputs> outputs, RemoveStarsCatalogueRead catalogue, Action<string>? say, CancellationToken cancellationToken)
    {
        if (JointCommandLine.Mismatch(Id, members, outputs) is { } mismatch)
        {
            return OperationOutcome.BadInput(mismatch);
        }

        if (!OperationInputs.TryReadMasters(members, out var masters, out var wcs, out var refusal))
        {
            return OperationOutcome.BadInput(refusal);
        }

        say?.Invoke($"{members.Count} master(s) through {remover.Name}");
        // One choice of backend for the run (IStarRemover.ChooseFor), so the catalogue goes to the remover that runs.
        var chosen = remover.ChooseFor(EnhanceOptions.Default);
        var options = EnhanceOptions.Default;
        if (chosen.TakesCatalogue)
        {
            options = options with { Catalogue = await CatalogueSceneAsync(masters[0], wcs, catalogue, say, cancellationToken) };
        }
        else if (catalogue.Blank || catalogue.Plants.Length > 0)
        {
            say?.Invoke("this remover reads no catalogue planes, so leaving them out or entering planted stars changes nothing");
        }
        var coreOptions = settings.ProtectCores ? ExtendedCoreMask.Options.Default : null;
        var catalogStars = coreOptions is null
            ? null
            : await CoreCatalogue.ReadAsync(settings.Catalogue, wcs, masters[0].Width, masters[0].Height, objectDb, say, cancellationToken);
        // Only TianWen's own model reads it (IStarRemover.TakesMeasuredNoise); another remover is handed none, and since the setting
        // is on by default nothing is said about it.
        var measured = settings.MeasuredNoise && chosen.TakesMeasuredNoise ? MeasuredNoiseOf(members, masters, say) : null;
        Image[] starless, stars;
        ExtendedCoreMask[]? cores;
        double[]? filled;
        ImmutableArray<RemovedGiant>[]? giants;
        try
        {
            (starless, stars, cores, filled, giants) = await NarrowbandCombination.SplitStarsAsync(
                masters, chosen, settings.RemoveGiants, coreOptions, fillDigs: settings.FillDigs, catalogStars, holdAtOrUnderPlane: !settings.KeepOvershoot, options, measured,
                progress: null, cancellationToken);
        }
        finally
        {
            foreach (var map in measured ?? [])
            {
                map?.Release();
            }
        }
        for (var i = 0; i < starless.Length; i++)
        {
            foreach (var giant in giants?[i] ?? [])
            {
                say?.Invoke($"{members[i].Name}: giant star taken out by measurement {giant.Describe()}");
            }

            if (filled is not null)
            {
                say?.Invoke(string.Create(CultureInfo.InvariantCulture, $"{members[i].Name}: dig-fill step covered {filled[i]:P1} of the pixels"));
            }

            if (cores?[i] is { } mask)
            {
                CoreCatalogue.Describe(members[i].Name, mask, say);
            }

            if (settings.RemoveHalos)
            {
                // The last step, on the finished pair; seconds of work, so never on the caller's own thread.
                var (withHalos, itsStars) = (starless[i], stars[i]);
                (starless[i], stars[i], var halos) = await Task.Run(() => HaloRemoval.Apply(withHalos, itsStars, cancellationToken), cancellationToken);
                if (!ReferenceEquals(starless[i], withHalos))
                {
                    withHalos.Release();
                    itsStars.Release();
                }

                say?.Invoke($"{members[i].Name}: {HaloRemoval.Describe(halos)}");
            }

            // The plate keeps its input's counts, for a denoise after it; the stars are never denoised, so they take none.
            OperationOutput.WriteWithCounts(starless[i], outputs[i].Path, wcs, members[i]);
            say?.Invoke($"wrote {outputs[i].Path}");
            if (outputs[i].Extra.TryGetValue(Stars, out var starsPath))
            {
                OperationOutput.Write(stars[i], starsPath, wcs);
                say?.Invoke($"wrote {starsPath}");
            }
        }

        return OperationOutcome.Done;
    }

    /// <summary>
    /// Each member's MEASURED noise for <see cref="RemoveStarsSettings.MeasuredNoise"/> (E16c step 2's S5): the stack's
    /// standard error beside its file, or the cut a crop made of it (<see cref="OperationInput.ReadMap"/>), in its
    /// master's units, where it has its master's size and channels; null otherwise (none beside it, which is so after every step that
    /// changed the values, or one of another size), so that member's plane is estimated. Each case said in one line.
    /// </summary>
    internal static Image?[] MeasuredNoiseOf(IReadOnlyList<OperationInput> members, IReadOnlyList<Image> masters, Action<string>? say)
    {
        var errors = new Image?[members.Count];
        for (var i = 0; i < members.Count; i++)
        {
            var member = members[i];
            var master = masters[i];
            if (member.ReadMap(MasterMap.StandardError, master.Width, master.Height) is not { } map)
            {
                say?.Invoke($"{member.Name}: no standard error of its size ({master.Width}x{master.Height}) beside it; its plane is estimated");
                continue;
            }
            if (map.ChannelCount != master.ChannelCount)
            {
                say?.Invoke($"{member.Name}: its standard error has {map.ChannelCount} channel(s) and its master {master.ChannelCount}; its plane is estimated");
                map.Release();
                continue;
            }
            say?.Invoke($"{member.Name}: its plane is read from its measured noise (the standard error beside it)");
            errors[i] = map;
        }
        return errors;
    }

    /// <summary>
    /// The scene a catalogue-reading remover is given for <paramref name="master"/> (R16): blank where the read asks for none
    /// or the frame has no plate solution, otherwise the frame's own, with its planted stars entered by the zero point read
    /// on the master as it is (its FWHM from its own catalogued stars) and the synthetic draws' entry rule
    /// (<see cref="CatalogueEntries.ForPlants"/>). Each case said in one line.
    /// </summary>
    private async ValueTask<CatalogueScene> CatalogueSceneAsync(Image master, WCS? wcs, RemoveStarsCatalogueRead read, Action<string>? say,
        CancellationToken cancellationToken)
    {
        if (read.Blank)
        {
            say?.Invoke("catalogue planes left out (--no-catalogue): blank planes, as for a frame with no plate solution");
            return CatalogueScene.Unsolved;
        }
        var scene = await CatalogueScene.ForRemoverAsync(wcs, master.Width, master.Height, objectDb, say, cancellationToken);
        if (!scene.Solved || read.Plants.Length == 0)
        {
            return scene;
        }
        var absent = master.AbsentPixels();
        var fwhm = CatalogueZeroPoint.FieldFwhm(master, scene.Stars, absent);
        var (zeroPoint, tally) = fwhm is { } width
            ? CatalogueZeroPoint.MeasureWithTally(master, 1.0, scene.Stars, width, absent)
            : (null, CatalogueZeroPoint.Tally.Empty(scene.Stars.Length));
        var entered = CatalogueEntries.ForPlants(zeroPoint, read.Plants);
        say?.Invoke(zeroPoint is { } zp
            ? string.Create(CultureInfo.InvariantCulture,
                $"{entered.Length} of {read.Plants.Length} planted stars entered the catalogue (zero point {zp.ZeroPoint:F2} over {zp.Stars} stars at a FWHM of {fwhm:F2} px)")
            : $"too few catalogued stars on the frame to read a zero point (under {CatalogueZeroPoint.MinStars}), so none of its {read.Plants.Length} planted stars entered the catalogue"
                + (fwhm is null ? $"; no field FWHM could be read either ({tally})" : $" ({tally})"));
        return scene.WithExtraStars(entered);
    }
}

/// <summary>
/// How <c>image remove-stars</c> gives a remover that reads catalogue planes (R16, #2713) its scene, beside the frame's own
/// plate solution: a scoring read's planted stars (<c>--catalogue-extra</c>: each one's frame position and its light in the
/// master's stored units, entered as a catalogue would list it) or blank planes on any frame (<c>--no-catalogue</c>).
/// </summary>
/// <param name="Plants">The planted stars, empty for none.</param>
/// <param name="Blank">Feed blank planes, as for a frame with no plate solution.</param>
public sealed record RemoveStarsCatalogueRead(ImmutableArray<(double X, double Y, double Flux)> Plants, bool Blank)
{
    /// <summary>The frame's own scene, nothing added.</summary>
    public static readonly RemoveStarsCatalogueRead Plain = new([], false);

    /// <summary>
    /// The planted stars of a <c>--catalogue-extra</c> file: a header line <c>x&lt;TAB&gt;y&lt;TAB&gt;flux</c>, then one plant a
    /// row (its centre in 0-based frame pixels, its whole stamp summed in the master's stored units; the zero point reads the
    /// 2.5 FWHM aperture, a few percent under that, well inside the entry rule's 0.15 mag jitter). Null with the reason
    /// for a file that is not that.
    /// </summary>
    public static ImmutableArray<(double X, double Y, double Flux)>? ReadPlants(string path, out string? refusal)
    {
        refusal = null;
        string[] lines;
        try
        {
            lines = File.ReadAllLines(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            refusal = $"{path} cannot be read: {e.Message}";
            return null;
        }
        // Blank lines are skipped, but a line keeps its own number in the file, so a refusal names the line to look at.
        var rows = lines.Select(static (l, i) => (Line: i + 1, Text: l)).Where(static l => l.Text.Length > 0).ToArray();
        if (rows.Length == 0 || !string.Equals(rows[0].Text.Trim(), "x\ty\tflux", StringComparison.Ordinal))
        {
            refusal = $"{path} does not start with the header 'x<TAB>y<TAB>flux'";
            return null;
        }
        var plants = ImmutableArray.CreateBuilder<(double X, double Y, double Flux)>(rows.Length - 1);
        for (var r = 1; r < rows.Length; r++)
        {
            var cells = rows[r].Text.Split('\t');
            if (cells.Length != 3
                || !double.TryParse(cells[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var x)
                || !double.TryParse(cells[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var y)
                || !double.TryParse(cells[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var flux)
                || !double.IsFinite(x) || !double.IsFinite(y) || !double.IsFinite(flux))
            {
                refusal = $"{path} line {rows[r].Line} is not three numbers x, y and flux: '{rows[r].Text}'";
                return null;
            }
            plants.Add((x, y, flux));
        }
        return plants.ToImmutable();
    }
}
