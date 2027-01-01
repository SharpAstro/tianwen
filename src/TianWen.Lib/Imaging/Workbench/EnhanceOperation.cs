using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using TianWen.Lib.Imaging.Enhancement;
using TianWen.Lib.Imaging.Stacking;

namespace TianWen.Lib.Imaging.Workbench;

// Every settings property is settable and carries its default (see OperationSettings.cs).

/// <summary>
/// The settings of <see cref="EnhanceOperation"/>: which steps of the canonical enhance run, and at what strength.
/// A step is switched on here and still runs only where an enhancer serves it.
/// </summary>
public sealed record EnhanceSettings
{
    /// <summary>The enhancer backend for the roles RC-Astro can serve (<c>--ai-backend</c>).</summary>
    public EnhanceBackend Backend { get; set; } = EnhanceBackend.Auto;

    /// <summary>The gradient correction that heads the program (off: <c>--no-gradient</c>).</summary>
    public bool Gradient { get; set; } = true;

    /// <summary>Take the discs round the bright stars off the plate and off the stars (<c>--remove-halos</c>, <see cref="RemoveStarsSettings.RemoveHalos"/>). Left out of the settings' text while off, as there.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool RemoveHalos { get; set; }

    /// <summary>The extractor the gradient step runs (<c>--gradient</c>).</summary>
    public GradientBackend GradientBackend { get; set; } = GradientBackend.Auto;

    /// <summary>The split and recombine math (<c>--mode</c>).</summary>
    public RecombineMode Mode { get; set; } = RecombineMode.Additive;

    /// <summary>A stellar-sharpening pass on the extracted stars (<c>--stellar-sharpen</c>).</summary>
    public bool StellarSharpen { get; set; }

    /// <summary>Its strength, 0 to 1 (<c>--stellar-blend</c>).</summary>
    public float StellarBlend { get; set; } = 1f;

    /// <summary>The deconvolution of the starless plate (off: <c>--no-deconv</c>).</summary>
    public bool Deconvolve { get; set; } = true;

    /// <summary>Its strength, 0 to 1 (<c>--deconv-blend</c>). Left out it is 1, and the step is dropped where a
    /// deblurrer serves; stated, the step is kept even then.</summary>
    public float? DeconvolveBlend { get; set; }

    /// <summary>The noise reduction (off: <c>--no-denoise</c>).</summary>
    public bool Denoise { get; set; } = true;

    /// <summary>Its strength, 0 to 1 (<c>--denoise-blend</c>).</summary>
    public float DenoiseBlend { get; set; } = 1f;

    /// <summary>Its weight bundle (<c>--denoise-variant</c>).</summary>
    public DenoiseVariant DenoiseVariant { get; set; } = DenoiseVariant.Default;

    /// <summary>Chromatic noise reduction on the stars plate (<c>--scnr</c>). Left out, it follows the program: on where
    /// a deblurrer serves, off otherwise.</summary>
    public ScnrMode? Scnr { get; set; }

    /// <summary>Its strength, 0 to 1 (<c>--scnr-amount</c>).</summary>
    public float ScnrAmount { get; set; } = 1f;

    /// <summary>The deblurrer's own sharpening, 0 to 1 (<c>--deblur-sharpen</c>); left out, the enhancer's default.</summary>
    public float? DeblurSharpen { get; set; }

    /// <summary>The denoiser's own strength, 0 to 1 (<c>--denoise-strength</c>); left out, the enhancer's default.</summary>
    public float? DenoiseStrength { get; set; }

    /// <summary>Denoise passes, run ungated (<c>--denoise-iterations</c>); left out, gated.</summary>
    public int? DenoiseIterations { get; set; }

    /// <summary>The blur TianWen's own deconvolver removes (<c>--deconv-kernel</c>), as that option takes it.</summary>
    public string? DeconvKernel { get; set; }

    /// <summary>The Moffat beta of <see cref="DeconvKernel"/> (<c>--deconv-beta</c>).</summary>
    public double? DeconvBeta { get; set; }

    /// <summary>The scale the frame is deconvolved at (<c>--deconv-resample</c>).</summary>
    public double? DeconvResample { get; set; }

    /// <summary>An SPCC white balance for the input as red, green, blue (<c>--white-balance</c>), winning over one the
    /// input states; empty for the input's own.</summary>
    public ImmutableArray<float> WhiteBalance { get; set; } = [];

    /// <summary>What that balance holds to be white (<c>--white</c>), which the input's own is brought to; null takes the input's as it is.</summary>
    public ColourWhite? White { get; set; }
}

/// <summary>What an enhance starts from, before its program is chosen.</summary>
/// <param name="Normalised">The input on the unit scale, as every enhancer wants it.</param>
/// <param name="Options">The backend, the tuning and the gradient extractor.</param>
/// <param name="Capabilities">Which roles serve THIS image under these options.</param>
public sealed record EnhanceStart(Image Normalised, EnhanceOptions Options, EnhanceCapabilities Capabilities);

/// <summary>
/// The canonical enhance (<see cref="SharpenPipeline"/>, <see cref="LinearEnhanceProgram"/>): with a star remover,
/// deblur, gradient, remove stars, denoise (and deconvolve) the starless plate, recombine; without one, whole-frame
/// deblur, gradient correction and denoise. Linear in, linear out, on the input's scale: the models work on [0, 1] (RC-Astro
/// clips there), and the result is multiplied back (#2804). <c>image sharpen</c> calls <see cref="Start"/> and
/// <see cref="ProgramAsync"/>, and adds only its own stretches after them.
/// </summary>
/// <remarks>
/// <para><b>The step order is not written here.</b> <see cref="LinearEnhanceProgram.For"/> is the one place it lives;
/// the settings only say which steps are kept and at what strength, and none of them can switch on a step no role
/// serves.</para>
/// <para>What serves it is in the step's key: the enhancer registered for each role
/// (<see cref="SharpenPipeline.DescribeRoles"/>).</para>
/// <para>The per-plate stretches of <c>image sharpen</c> (<c>--dual-stretch</c>, <c>--stretch-mode</c>) and its
/// <c>--no-recombine</c> are not this operation: a stretch is an operation of its own.</para>
/// </remarks>
public sealed class EnhanceOperation(SharpenPipeline pipeline, ILogger<EnhanceOperation>? logger = null) : Operation<EnhanceSettings>
{
    /// <summary>The operation's id.</summary>
    public const string Id = "enhance";

    /// <inheritdoc/>
    /// <remarks>Version 2 (2026-11-26, the enhance retrofit): one routine per step, the single steps' own, as the owner chose:
    /// the deblur keeps a lifted star's light with headroom (its result says it is on a unit scale, #2504), the star removal
    /// is the guarded split (cores protected, the plate held at or under its input) and the denoise the gated passes it
    /// already ran, now on the plate's own scale. The same settings give other pixels. Version 3 (2026-12-03): its star
    /// removal runs StarXTerminator at its largest tile overlap, 0.5 (<c>RcAstroStarRemover.TileOverlap</c>), and TianWen's
    /// own remover at two views where it ran eight; the same settings give other pixels again. Version 4 (2026-12-07,
    /// #2652): the input's coverage plane (a file's sidecar, or a crop derived in memory cutting its source's) goes to the
    /// denoise, whose bound then reads each pixel's noise from it, so a thin-covered border comes out otherwise. Version 5
    /// (2026-12-12, #2701 R1.7): the star removal's hold is floored at the sky where the input is itself a hole
    /// (<see cref="NarrowbandCombination.AtOrUnderPlane"/>), so a clipped core's own hole is no longer copied into the plate.
    /// Version 6 (2026-12-17, #2804): the result is on its input's scale, where an input in ADU came back on [0, 1]. Version 7 (2026-12-17,
    /// #2820): a photo marked <c>BOTTOM-UP</c> no longer comes back from an RC-Astro tool upside down; the same settings give
    /// other pixels on such a photo. Version 8 (2026-12-22): a crop's cut of the coverage reaches the denoise in the app's worker process
    /// too, where it was handed none and one key had two results; and a stated white balance is not multiplied into an input whose
    /// balance is in its pixels already. Version 9 (2026-12-23): a giant star is taken out by measurement before TianWen's own star
    /// remover sees the photo (<see cref="StarRemoval.GiantStarRemoval"/>); the same settings give other pixels on a photo with one.
    /// Version 10 (2026-12-23, #2897): so is a giant with a nebula of its own, and the nebula stays. Version 11 (2026-12-24, #2913): beside a
    /// bright neighbour of a giant no hard edge stays and no small star loses a part of itself. Version 12 (2026-12-25, #2919): what a telescope
    /// draws at the same place beside all giants of a photo goes with them. Version 13 (2026-12-31, #3062): a balance measured from the stars
    /// through a filter that passes emission lines only goes into the pixels too, where it was left a display multiplier; and a measured
    /// balance gives a red star a red giant's spectrum (<see cref="FilterCurveDatabase.TryGetSedByBv"/>), so it comes out a little redder.
    /// Version 14 (2027-01-02, #2573): in a hole inside the picture every pixel is the mean of those round it
    /// (<see cref="Image.FillInteriorHolesInPlace"/>), where the grain of its rim ran into it; a hole of one pixel is as it was.
    /// Version 15 (2027-01-02): the empty canvas round a picture is no longer counted as sky where the noise is measured (<see cref="Image.EstimateNoiseProfile"/>), so a mosaic gets a little less of
    /// NoiseXTerminator, whose strength goes by it.</remarks>
    public override OperationDescription Description { get; } = new(
        Id,
        Version: 15,
        Title: "Enhance",
        Verb: "image sharpen",
        OperationOutputKind.Stored,
        ExtraInputs: [],
        Settings:
        [
            new OperationSetting("backend", "The enhancer backend for the roles RC-Astro can serve: auto, forceRcAstro or tianWen."),
            new OperationSetting("gradient", "The gradient correction that heads the program."),
            new OperationSetting("gradientBackend", "The extractor the gradient step runs: auto, classical or graxpert."),
            new OperationSetting("removeHalos", "Take the discs round the bright stars off, once the stars are out: flat, round light with an edge, as a filter throws "
                + "it. The stars go back without it.") { Label = "Take halos off" },
            new OperationSetting("mode", "The split and recombine math: additive (linear-light correct) or screen."),
            new OperationSetting("stellarSharpen", "A stellar-sharpening pass on the extracted stars, where a stellar sharpener serves and no deblurrer does."),
            new OperationSetting("stellarBlend", "Its strength, 0 to 1."),
            new OperationSetting("deconvolve", "The deconvolution of the starless plate."),
            new OperationSetting("deconvolveBlend", "Its strength, 0 to 1. Stated, the step is kept even where a deblurrer serves."),
            new OperationSetting("denoise", "The noise reduction: on the starless plate, or on the whole frame when no star remover serves."),
            new OperationSetting("denoiseBlend", "Its strength, 0 to 1."),
            new OperationSetting("denoiseVariant", "Its weight bundle. Only the default one is served today."),
            new OperationSetting("scnr", "Chromatic noise reduction on the stars plate: none, average or maximum. Left out, it follows the program.",
                "On where a deblurrer serves: BlurX tightens every star to near the sampling limit, and the faint ones then carry a green "
                + "fringe (docs/plans/ai-enhancement.md)."),
            new OperationSetting("scnrAmount", "Its strength, 0 to 1."),
            new OperationSetting("deblurSharpen", "The deblurrer's own sharpening, 0 to 1. Left out: the enhancer's default."),
            new OperationSetting("denoiseStrength", "The denoiser's own strength, 0 to 1. Left out: the enhancer's default."),
            new OperationSetting("denoiseIterations", "Denoise passes, 1 or more, run ungated. Left out: gated, up to three."),
            new OperationSetting("deconvKernel", "The blur TianWen's own deconvolver removes, as a Moffat FWHM in pixels: one value or three."),
            new OperationSetting("deconvBeta", "The Moffat beta of the kernel."),
            new OperationSetting("deconvResample", "The scale the frame is deconvolved at."),
            new OperationSetting("whiteBalance", "An SPCC white balance for the input as red, green, blue; it wins over one the input states."),
            new OperationSetting("white", "What the balance holds to be white: the light of an average spiral galaxy, or a star like the Sun. The "
                + "input's own balance is brought to it. Left out, that one is taken as it is.")
                { Label = "White is", LeftOut = "As measured", ValueNames = ColourWhite.Names },
        ])
    {
        Summary = "Runs the sharpening program on the image, one step after another: it takes out the background gradient, "
            + "deblurs the stars, splits the stars from the rest with their cores protected, denoises each part and puts them "
            + "back together, each step only as far as the models on this computer serve it.",
    };

    /// <inheritdoc/>
    protected override JsonTypeInfo<EnhanceSettings> SettingsInfo => OperationSettingsJsonContext.Default.EnhanceSettings;

    /// <inheritdoc/>
    public override string? Refusal(EnhanceSettings settings)
    {
        if (!TryOptions(settings, out _, out var why))
        {
            return why;
        }

        if (!settings.Gradient && settings.GradientBackend is not GradientBackend.Auto)
        {
            return "gradientBackend chooses the extractor of a gradient step that gradient leaves out: give one or the other";
        }

        if (WhiteBalanceRefusal(settings.WhiteBalance) is { } whiteBalance)
        {
            return whiteBalance;
        }

        // The verb reads a value below these ranges as "not stated" (its options' own sentinels), so a step that kept one
        // would not be the file its printed command line makes: zero passes here is one ungated pass, and
        // --denoise-iterations 0 there is the gated three.
        if (settings.DeblurSharpen is { } deblurSharpen && !IsFraction(deblurSharpen))
        {
            return "deblurSharpen is 0 to 1, or left out for the deblurrer's own";
        }

        if (settings.DenoiseStrength is { } denoiseStrength && !IsFraction(denoiseStrength))
        {
            return "denoiseStrength is 0 to 1, or left out for the denoiser's own";
        }

        if (settings.DenoiseIterations is < 1)
        {
            return "denoiseIterations is 1 or more, or left out for the gated passes";
        }

        return IsFraction(settings.StellarBlend) && IsFraction(settings.DeconvolveBlend ?? 1f) && IsFraction(settings.DenoiseBlend) && IsFraction(settings.ScnrAmount)
            ? null
            : "a blend and the scnr amount are 0 to 1";
    }

    private static bool IsFraction(float value) => value is >= 0f and <= 1f;

    /// <summary>
    /// The enhance options the settings mean: the backend, the tuning (none where nothing overrides an enhancer's own
    /// default) and the gradient extractor. False with the reason when the kernel's text is refused.
    /// </summary>
    public static bool TryOptions(EnhanceSettings settings, out EnhanceOptions options, [NotNullWhen(false)] out string? refusal)
    {
        if (!DeconvolutionKernel.TryParse(settings.DeconvKernel, settings.DeconvBeta, settings.DeconvResample, out var kernel, out refusal))
        {
            options = EnhanceOptions.Default;
            return false;
        }

        // No override at all is "each enhancer's own default", which is no tuning (EnhanceOptions.TryParse's rule).
        var tuning = settings.DeblurSharpen.HasValue || settings.DenoiseStrength.HasValue || settings.DenoiseIterations.HasValue || kernel is not null
            ? new EnhanceTuning(settings.DeblurSharpen, settings.DenoiseStrength, settings.DenoiseIterations, kernel)
            : null;
        options = new EnhanceOptions(settings.Backend, tuning, settings.GradientBackend) { RemoveHalos = settings.RemoveHalos };
        return true;
    }

    /// <summary>The enhancer that would serve each role under these settings' backend: a result made with one set is
    /// not a result made with another.</summary>
    /// <remarks>
    /// <para>It is asked with the options the settings make (<see cref="TryOptions"/>), so a step that says the
    /// in-house backend names the in-house model where RC-Astro is licensed too, and a retrained model is another key
    /// there as well.</para>
    /// <para>A role the settings leave out is not named (<see cref="Widest"/>): a step that says <c>gradient</c> off
    /// runs no corrector, so its key does not move when GraXpert is installed or removed, and the same for a denoise,
    /// a deconvolution and the stellar sharpening left out.</para>
    /// <para>Naming a role can cost a licence probe: an RC-Astro role names the backend that would serve, which under
    /// the Auto backend asks whether its product is licensed. The runner therefore asks this once for an operation and
    /// its settings in a plan, and a caller with many steps should do the same.</para>
    /// </remarks>
    public override string ServedBy(EnhanceSettings settings) => Served(settings).By;

    /// <summary>
    /// What serves these settings, as <see cref="ServedBy"/> words it, and the one word for whose models those are
    /// (<see cref="ServedTag"/>), from ONE resolution of the roles: each RC-Astro role costs a licence probe to name,
    /// and a refusal can flip between two asks, so the text and the word never come from two.
    /// </summary>
    public override (string By, string Tag) Served(EnhanceSettings settings)
    {
        var options = TryOptions(settings, out var made, out _) ? made : EnhanceOptions.Default;
        var roles = pipeline.Roles(options, Widest(settings, pipeline.DeblurServesEveryInput(options)));
        return (SharpenPipeline.Describe(roles), EnhancerOrigin.TagOf(roles.Where(static role => role.Asked).Select(static role => role.Origin)));
    }

    /// <summary>
    /// Every step these settings could keep, on any image and whatever serves. Which of them runs is the image's and
    /// the enhancers' to say (<see cref="ProgramAsync"/> ANDs each with what serves); which can run at all is the
    /// settings', since a step they switch off is never run. The deblur and the star removal have no switch.
    /// </summary>
    /// <param name="settings">The settings.</param>
    /// <param name="deblurOnEveryInput">True where a deblurrer serves every image
    /// (<see cref="SharpenPipeline.DeblurServesEveryInput"/>). Its whole-frame deblur then runs whatever the image, so
    /// the two steps a live deblurrer leaves out (<see cref="ProgramAsync"/>: the stellar sharpening always, the
    /// starless deconvolution unless its blend is stated) can run on no image and are not named: a status says what a
    /// run says, and installing or removing a deconvolver that never runs moves no key.</param>
    private static LinearEnhanceProgram Widest(EnhanceSettings settings, bool deblurOnEveryInput) => new()
    {
        Deblur = true,
        SplitStars = true,
        GradientCorrection = settings.Gradient,
        StellarSharpen = settings.StellarSharpen && !deblurOnEveryInput,
        DeconvolveStarless = settings.Deconvolve && (!deblurOnEveryInput || settings.DeconvolveBlend is not null),
        Denoise = settings.Denoise,
    };

    /// <inheritdoc/>
    public override ImmutableArray<string> CommandLine(EnhanceSettings settings, IReadOnlyList<string> inputs, string output)
    {
        var line = ImmutableArray.CreateBuilder<string>();
        line.AddRange(StepCommandLine.Program, "image", "sharpen", inputs[0], "-o", output);
        line.AddRange("--ai-backend", settings.Backend switch
        {
            EnhanceBackend.ForceRcAstro => "rc",
            EnhanceBackend.TianWen => "tianwen",
            _ => "auto",
        });
        if (!settings.Gradient)
        {
            line.Add("--no-gradient");
        }
        else
        {
            line.AddRange("--gradient", settings.GradientBackend.ToString().ToLowerInvariant());
        }

        if (settings.RemoveHalos)
        {
            line.Add("--remove-halos");
        }

        line.AddRange("--mode", settings.Mode.ToString().ToLowerInvariant());
        if (settings.StellarSharpen)
        {
            line.AddRange("--stellar-sharpen", "--stellar-blend", StepCommandLine.Number(settings.StellarBlend));
        }

        if (!settings.Deconvolve)
        {
            line.Add("--no-deconv");
        }
        else if (settings.DeconvolveBlend is { } deconvolveBlend)
        {
            line.AddRange("--deconv-blend", StepCommandLine.Number(deconvolveBlend));
        }

        if (!settings.Denoise)
        {
            line.Add("--no-denoise");
        }
        else
        {
            line.AddRange("--denoise-blend", StepCommandLine.Number(settings.DenoiseBlend), "--denoise-variant", settings.DenoiseVariant.ToString().ToLowerInvariant());
        }

        if (settings.Scnr is { } scnr)
        {
            line.AddRange("--scnr", scnr.ToString().ToLowerInvariant());
        }

        // The strength is the program's whenever it runs SCNR, whether the mode was stated or left to the program
        // (ProgramAsync), so the line carries it wherever it is not the verb's own 1: a mode left out with a strength
        // of a half ran at a half, and a line without it would replay at 1 and write another file.
        if (settings.Scnr is not null || settings.ScnrAmount != 1f)
        {
            line.AddRange("--scnr-amount", StepCommandLine.Number(settings.ScnrAmount));
        }

        Add(line, "--deblur-sharpen", settings.DeblurSharpen is { } deblurSharpen ? StepCommandLine.Number(deblurSharpen) : null);
        Add(line, "--denoise-strength", settings.DenoiseStrength is { } denoiseStrength ? StepCommandLine.Number(denoiseStrength) : null);
        Add(line, "--denoise-iterations", settings.DenoiseIterations is { } iterations ? StepCommandLine.Number(iterations) : null);
        Add(line, "--deconv-kernel", settings.DeconvKernel);
        Add(line, "--deconv-beta", settings.DeconvBeta is { } beta ? StepCommandLine.Number(beta) : null);
        Add(line, "--deconv-resample", settings.DeconvResample is { } resample ? StepCommandLine.Number(resample) : null);
        Add(line, "--white-balance", settings.WhiteBalance.IsDefaultOrEmpty ? null : string.Join(',', settings.WhiteBalance.Select(StepCommandLine.Number)));
        Add(line, "--white", settings.White?.Option);
        return line.ToImmutable();
    }

    private static void Add(ImmutableArray<string>.Builder line, string option, string? value)
    {
        if (value is not null)
        {
            line.Add(option);
            line.Add(value);
        }
    }

    /// <inheritdoc/>
    public override async ValueTask<OperationOutcome> RunAsync(EnhanceSettings settings, IReadOnlyList<OperationInput> inputs, string outputPath, Action<string>? say,
        CancellationToken cancellationToken)
    {
        if (!inputs[0].TryRead(out var source, out var wcs, out var refusal))
        {
            return OperationOutcome.BadInput(refusal);
        }

        if (!TryOptions(settings, out var options, out refusal))
        {
            return OperationOutcome.BadInput(refusal);
        }

        var start = Start(source, options);
        var program = await ProgramAsync(start, settings, stretchedInPipeline: false, recombine: true, say, cancellationToken);
        SharpenResult result;
        try
        {
            // Composite only: every intermediate plate is released as soon as the chain has consumed it.
            // The input's coverage plane, on its grid: an input file's sidecar (a crop step writes its cropped sidecars beside
            // its output), or a crop derived in memory cutting its source's (OperationInput.ReadMap). The denoise's bound
            // reads each pixel's noise from it (#2652).
            var coverage = inputs[0].ReadMap(MasterMap.Coverage, start.Normalised.Width, start.Normalised.Height);
            try
            {
                // The input's plate solution, on its grid as the coverage is: a remover that reads catalogue planes is given
                // the frame's scene from it (#2722).
                result = await pipeline.ProcessAsync(new SharpenRequest(start.Normalised, program.ToSteps(), SharpenIntermediates.None, coverage, wcs),
                    options, null, cancellationToken);
            }
            finally
            {
                coverage?.Release();
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // An enhancer is a model that can fail on a frame, or turn out not to be licensed at its first use; the step
            // says so and a run goes on to the next image. A cancellation is not a failure and is not caught.
            logger?.LogError(ex, "The enhance failed for {Input}", inputs[0].Name);
            return OperationOutcome.Failed(ex.Message);
        }

        if (result.Final is not { } final)
        {
            return OperationOutcome.Failed("the enhance gave no image");
        }

        var written = final.BackOnTheScaleOfAnEnhanceOf(source, result.ModelRangeDivisor);
        written.WriteToFitsFile(outputPath, wcs, HeaderOf(options, program));
        if (!ReferenceEquals(written, final))
        {
            written.Release();
        }
        final.Release();
        say?.Invoke($"wrote {outputPath}");
        return OperationOutcome.Done;
    }

    /// <summary>
    /// The cards an enhance result carries beside its pixels: <c>SWMODIFY</c>
    /// (<see cref="SharpenPipeline.SwModifyHeader"/>), and what served each step of the program that made it, so the
    /// file says it wherever it is copied. One card for each role a step asked (<c>ENHDEBLR</c>, <c>ENHGRAD</c>,
    /// <c>ENHSTARS</c>, <c>ENHSTELL</c>, <c>ENHDECON</c>, <c>ENHDENOI</c>): the enhancer's name as the step's key holds
    /// it, cut at the <see cref="MaxCardText"/> characters a FITS string card takes. <c>ENHBY</c> is the one word for
    /// them all (<see cref="EnhancerOrigin.TagOf"/>: rc, tw or mix), and <c>ENHTOOL</c> the tool that ran RC-Astro's
    /// models with its version, which is no part of a key. <c>image sharpen</c> and a step write the same cards.
    /// </summary>
    public Dictionary<string, (object Value, string Comment)> HeaderOf(EnhanceOptions options, LinearEnhanceProgram program)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(program);
        var roles = pipeline.Roles(options, program);
        var header = SharpenPipeline.SwModifyHeader();
        foreach (var role in roles)
        {
            if (role.Asked)
            {
                var served = role.Served.Length > MaxCardText ? role.Served[..MaxCardText] : role.Served;
                header[CardOf(role.Role)] = (served, $"served the {role.Role}");
            }
        }

        var asked = roles.Where(static role => role.Asked).Select(static role => role.Origin).ToArray();
        if (EnhancerOrigin.TagOf(asked) is { Length: > 0 } tag)
        {
            // A comment shares the card's 80 characters with the value: this one fits beside a three-letter word.
            header["ENHBY"] = (tag, "rc (RC-Astro), tw (TianWen) or mix");
        }

        if (asked.FirstOrDefault(static origin => origin is { Family: EnhancerOrigin.RcAstro, ToolVersion.Length: > 0 }) is { } rcAstro)
        {
            header["ENHTOOL"] = ($"rc-astro {rcAstro.ToolVersion}", "the tool that ran RC-Astro's models");
        }

        return header;
    }

    /// <summary>The longest text a FITS string card holds here. FITS.Lib accepts a raw value of 70 characters, but a
    /// card is cut to 80 columns (keyword, "= ", the quoted value and the comment), so a 69 or 70 character value
    /// loses its closing quote; 68 always survives the round trip.</summary>
    internal const int MaxCardText = 68;

    // The card of each role of SharpenPipeline.Roles; eight characters at most.
    private static string CardOf(string role) => role switch
    {
        "deblur" => "ENHDEBLR",
        "gradient" => "ENHGRAD",
        "stars" => "ENHSTARS",
        "stellar" => "ENHSTELL",
        "deconvolve" => "ENHDECON",
        "denoise" => "ENHDENOI",
        _ => throw new ArgumentOutOfRangeException(nameof(role), role, "no card is named for this role"),
    };

    /// <summary>
    /// The one word for whose models serve these settings (<see cref="EnhancerOrigin.TagOf"/>: rc, tw or mix; empty
    /// where no role says), over every step the settings could keep, as <see cref="ServedBy"/> names them.
    /// </summary>
    public override string ServedTag(EnhanceSettings settings) => Served(settings).Tag;

    /// <summary>The input on the unit scale, and which roles serve it under these options. The RC-Astro licence probe
    /// runs here, at the first enhance, never when the services are built.</summary>
    public EnhanceStart Start(Image source, EnhanceOptions options)
    {
        // The enhancers need [0, 1]. A no-op for an image that is there already; the source is unchanged. (A deblurred
        // master that says it is on a unit scale with a star above 1.0 stays so here; SharpenPipeline.ProcessAsync divides
        // it into its models' range, for every route, #2504.)
        var normalised = source.ScaleFloatValuesToUnit();
        return new EnhanceStart(normalised, options, pipeline.CapabilitiesFor(normalised, options));
    }

    /// <summary>
    /// The program for these settings on this image: <see cref="LinearEnhanceProgram.For"/> with the settings' deviations
    /// from it, each ANDed with what serves.
    /// </summary>
    /// <param name="start">Where the enhance starts (<see cref="Start"/>).</param>
    /// <param name="settings">The settings.</param>
    /// <param name="stretchedInPipeline">True when the caller stretches the plates inside the pipeline
    /// (<c>--dual-stretch</c>): the composite is then a screen of stretched plates, and green stars, a stretched-space
    /// artefact, are taken out unless the settings say otherwise.</param>
    /// <param name="recombine">False when the caller writes each plate by itself (<c>--no-recombine</c>).</param>
    /// <param name="say">Takes each line that says a setting was ignored and why, and the white balance applied.</param>
    /// <param name="cancellationToken">Ends the work.</param>
    public async Task<LinearEnhanceProgram> ProgramAsync(EnhanceStart start, EnhanceSettings settings, bool stretchedInPipeline, bool recombine, Action<string>? say,
        CancellationToken cancellationToken)
    {
        var capabilities = start.Capabilities;
        var deblurLive = capabilities.Deblur;

        // Stellar-sharpen is opt-in (default OFF), and only where a stellar sharpener serves: none ships today (the SETI
        // Astro one went with the SAS tier on 2026-09-26, and it hardened bright cores into square white blocks, ~89k
        // clipped px measured on a dense field). Hard override: when a BlurX deblurrer is live it is skipped even if
        // opted in -- the BlurX-first (PixInsight OSC) flow deblurs whole-frame before star extraction, so
        // re-sharpening the split stars double-dips.
        var stellar = settings.StellarSharpen && !deblurLive && capabilities.StellarSharpen && capabilities.StarRemoval;
        if (settings.StellarSharpen && deblurLive)
        {
            say?.Invoke("stellar sharpening ignored: a deblurrer is live (deblur is whole-frame upstream; re-sharpening extracted stars over-sharpens).");
        }
        else if (settings.StellarSharpen && !stellar)
        {
            say?.Invoke("stellar sharpening ignored: no stellar sharpener is available (none ships today; RC-Astro BlurXTerminator's deblur tightens stars).");
        }

        if (settings.RemoveHalos && !capabilities.StarRemoval)
        {
            say?.Invoke("removeHalos ignored: a halo is taken off the starless plate, and with no star remover the program is whole-frame.");
        }

        // SCNR on the stars plate follows whichever canonical program applies, and only a stated mode overrides it.
        // SharpenRequest.DeblurFirst carries ScnrStarsStep (Average) and SharpenRequest.Canonical does not, which is
        // the split honoured here: BlurX tightens every star to near the sampling limit, and the faint ones then carry
        // a green fringe where the G channel outpaces R and B, so the BlurX-first flow neutralises it and the split
        // program without a deblurrer has nothing to neutralise. A program that stretches in the pipeline
        // (--dual-stretch) keeps its own reason on top: green stars are a stretched-space artefact, so it wants SCNR
        // whichever deblurrer is live.
        var scnr = settings.Scnr ?? (deblurLive || stretchedInPipeline ? ScnrMode.Average : ScnrMode.None);
        if (settings.Scnr is not (null or ScnrMode.None) && !capabilities.StarRemoval)
        {
            say?.Invoke("scnr ignored: it works on the stars plate, and with no star remover the program is whole-frame.");
        }

        // An SPCC balance the input states, or the one the settings give, goes into the linear data first, as
        // stack --enhance and the viewer apply theirs.
        var whiteBalance = await WhiteBalanceToApplyAsync(start.Normalised.ImageMeta, settings.WhiteBalance, settings.White, say, cancellationToken);

        // THE STEP ORDER IS NOT WRITTEN HERE. LinearEnhanceProgram.For is the one place it lives, and the viewer's
        // Enhance button, the hosted endpoint and MasterPostProcessor all read it from there too; this only says which
        // steps the settings keep and at what blend. `tianwen image sharpen` used to carry a hand-assembled list that
        // began at RemoveStarsStep, so it ran neither the whole-frame deblur nor the gradient correction the other
        // callers have always run: the same master enhanced in the viewer and on the command line came out visibly
        // different, an uncorrected background with its colour cast intact, and nothing said so.
        //
        // Deviations from the canonical defaults, each with its own reason (and none of them can switch on a step no
        // role serves: every step flag is ANDed with its capability):
        //  - StellarSharpen is opt-in here, where a sharpener serves at all (see above).
        //  - DeconvolveStarless survives a live deblurrer only if asked for outright.
        //  - Scnr follows whichever canonical program applies unless a mode is stated, and a program that stretches in
        //    the pipeline wants it either way (green stars are a stretched-space artefact).
        //  - Recombine is cleared by a caller that writes each plate separately (--no-recombine).
        //  - WhiteBalance multiplies an SPCC balance the input states (a stacked master's WB cards), or the
        //    one the settings give for an input that states none, into the linear data first, as `stack --enhance`
        //    and the viewer apply theirs.
        var program = LinearEnhanceProgram.For(capabilities) with
        {
            WhiteBalance = whiteBalance,
            // The deblur's blend is left at the step default, as the canonical program has it; deblurSharpen tunes the
            // deblurrer's own sharpening through the options and is a different dial.
            GradientCorrection = settings.Gradient && capabilities.GradientCorrection,
            SplitMode = settings.Mode,
            StellarSharpen = stellar,
            StellarBlend = settings.StellarBlend,
            // The starless deconvolution survives a live deblurrer only if its blend was stated outright.
            DeconvolveStarless = settings.Deconvolve && capabilities.StarRemoval && capabilities.Deconvolve && (!deblurLive || settings.DeconvolveBlend is not null),
            DeconvolveBlend = settings.DeconvolveBlend ?? 1f,
            Denoise = settings.Denoise && capabilities.Denoise,
            DenoiseBlend = settings.DenoiseBlend,
            DenoiseVariant = settings.DenoiseVariant,
            Scnr = scnr,
            ScnrAmount = settings.ScnrAmount,
            Recombine = recombine,
            // Dual-stretch produces plates already in [0, 1] stretched space. Additive sum saturates at 1.0; screen is
            // the natural bounded composite: Final = 1 - (1-bg)(1-fg). Split stays in linear (mode controls that).
            RecombineMode = stretchedInPipeline ? RecombineMode.Screen : settings.Mode,
        };

        // What the automatic backends resolved to for THIS image: the enhancer of each role the program asks, "none"
        // where a role has none and "left out" where no step asks it. The verb and a step both say it, so a result
        // is never read without knowing whether RC-Astro, GraXpert or an in-house model made it.
        say?.Invoke($"served by: {pipeline.DescribeRoles(start.Options, program)}; scnr {(program.SplitStars ? program.Scnr.ToString().ToLowerInvariant() : "left out")}");
        return program;
    }

    /// <summary>Why a stated white balance is not one, or null: three positive numbers (red, green, blue), or left out. The
    /// enhance's <c>whiteBalance</c> and the white-balance step's are one setting.</summary>
    public static string? WhiteBalanceRefusal(ImmutableArray<float> stated)
        => stated.IsDefault || stated.Length is not (0 or 3) || stated.Any(static gain => !float.IsFinite(gain) || gain <= 0f)
            ? "whiteBalance is three positive numbers (red, green, blue), or left out"
            : null;

    /// <summary>
    /// The balance multiplied into the linear input before anything else, or null for none: the one rule for the enhance's
    /// <see cref="WhiteBalanceStep"/> and the white-balance step (<see cref="WhiteBalanceOperation"/>). A stated triple wins
    /// over the input's own WB cards (<see cref="ResolveWhiteBalance"/>), and only an SPCC balance is applied
    /// (<see cref="MasterPreviewRenderer.StatedToApplyAsync"/>): the sky-background fallback stays a display multiplier. Nothing is applied
    /// to an input whose balance is in its pixels already, a stated triple included: it would be the second one there.
    /// </summary>
    /// <remarks>The input's own balance is brought to <paramref name="white"/>. A stated triple is taken as it was given, and holds that white, or
    /// where none is asked for the one a measurement takes behind this filter, which is what <c>image render</c> prints.</remarks>
    public static async Task<ColourCalibration?> WhiteBalanceToApplyAsync(ImageMeta meta, ImmutableArray<float> stated, ColourWhite? white, Action<string>? say,
        CancellationToken cancellationToken)
    {
        if (meta.ColourCalibration is { Applied: true } own)
        {
            if (!stated.IsDefaultOrEmpty)
            {
                say?.Invoke($"the white balance given is left out: the input's own ({own.R:F3}, {own.G:F3}, {own.B:F3}) is in its pixels already");
            }

            return null;
        }

        var (chosen, note) = ResolveWhiteBalance(meta.ColourCalibration, stated);
        if (note is not null)
        {
            say?.Invoke(note);
        }

        if (!stated.IsDefaultOrEmpty && chosen is { } given)
        {
            chosen = given with { White = white ?? ColourWhite.For(await MasterPreviewRenderer.IsLineSelectiveAsync(meta, 3, cancellationToken)) };
        }

        var applying = await MasterPreviewRenderer.StatedToApplyAsync(chosen, meta, white, cancellationToken);
        if (applying is { } balance)
        {
            say?.Invoke($"{ColourCalibration.CardOf(balance.Source)} white balance ({balance.R:F3}, {balance.G:F3}, {balance.B:F3}), white is "
                + $"{balance.White.Words}, applied to the linear input");
        }

        return applying;
    }

    /// <summary>
    /// Which balance an enhance works from: a stated triple WINS over the input's own WB cards (it is the person's
    /// intent, and the cards used to win silently, so an override was lost without a word), and the note names both
    /// triples when it replaced the file's. Null note when nothing was replaced.
    /// </summary>
    public static (ColourCalibration? Chosen, string? Note) ResolveWhiteBalance(ColourCalibration? fromFile, ImmutableArray<float> stated)
    {
        if (stated.IsDefaultOrEmpty)
        {
            return (fromFile, null);
        }

        var (r, g, b) = (stated[0], stated[1], stated[2]);
        var chosen = new ColourCalibration(r, g, b, ColourCalibrationSource.Spcc);
        var note = fromFile is { } file
            ? $"the white balance given ({r:F3}, {g:F3}, {b:F3}) replaces the input's own {ColourCalibration.CardOf(file.Source)} white balance ({file.R:F3}, {file.G:F3}, {file.B:F3})"
            : null;
        return (chosen, note);
    }
}
