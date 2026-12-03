using System.Collections.Immutable;
using System.Linq;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Enhancement;

namespace TianWen.UI.Abstractions;

/// <summary>One backend the Enhance popover offers, and the program it would run on the frame on show.</summary>
/// <param name="Backend">The backend a run with this choice is started with.</param>
/// <param name="Label">What the choice reads as.</param>
/// <param name="Steps">The canonical program's steps, in order, by their display names.</param>
public sealed record EnhanceChoice(EnhanceBackend Backend, string Label, ImmutableArray<string> Steps);

/// <summary>
/// Which backends serve a frame, asked of the pipeline as an enhance asks it (<see cref="SharpenPipeline.CapabilitiesFor"/>,
/// <see cref="IEnhancerAvailability.Serves"/>), never by whether a role is registered.
/// </summary>
public static class EnhanceChoices
{
    /// <summary>What the choice that lets the pipeline pick reads as, in the popover and on the toolbar button.</summary>
    public const string AutoLabel = "Auto";

    /// <summary>What the choice that forces RC-Astro reads as in the popover (the toolbar button says "RC").</summary>
    public const string RcAstroLabel = "RC-Astro";

    /// <summary>
    /// What the choice of TianWen's own models reads as, in the popover and on the toolbar button: the models that ship
    /// with the app, said as what they are to someone choosing, not by the project's name (the owner, 2026-12-03).
    /// </summary>
    public const string BuiltInLabel = "Built-in";

    /// <summary>
    /// Auto always (it is what an enhance with no choice runs). RC-Astro only where forcing it changes what serves, that is
    /// where the binary is present but its licence check says no: licensed, Auto already is RC-Astro. Built-in, TianWen's own
    /// models, where one of the roles it owns (the denoise, the whole-frame deblur and, since 2026-12-03, the star removal)
    /// serves under it.
    /// </summary>
    /// <remarks>Asks the roles, which may probe a licence (a process), so it runs off the render thread.</remarks>
    public static ImmutableArray<EnhanceChoice> For(SharpenPipeline pipeline, Image input)
    {
        var auto = pipeline.CapabilitiesFor(input, new EnhanceOptions(EnhanceBackend.Auto));
        var rc = pipeline.CapabilitiesFor(input, new EnhanceOptions(EnhanceBackend.ForceRcAstro));
        var tianwen = pipeline.CapabilitiesFor(input, new EnhanceOptions(EnhanceBackend.TianWen));

        var choices = ImmutableArray.CreateBuilder<EnhanceChoice>(3);
        choices.Add(Choice(EnhanceBackend.Auto, AutoLabel, auto));
        if (rc != auto)
        {
            choices.Add(Choice(EnhanceBackend.ForceRcAstro, RcAstroLabel, rc));
        }
        if (tianwen.Denoise || tianwen.Deblur || tianwen.StarRemoval)
        {
            choices.Add(Choice(EnhanceBackend.TianWen, BuiltInLabel, tianwen));
        }
        return choices.ToImmutable();
    }

    private static EnhanceChoice Choice(EnhanceBackend backend, string label, EnhanceCapabilities capabilities)
        => new(backend, label, Rows(LinearEnhanceProgram.For(capabilities).ToSteps()));

    /// <summary>
    /// The rows the Enhance popover lists for a program, in order, by display name: every step but the white balance. That one
    /// is the colour a run starts from (a multiply, the first thing a run does when the frame has a photometric balance), not an
    /// enhancement, and a choice's program does not hold it, so a run's rows are its choice's rows.
    /// </summary>
    public static ImmutableArray<string> Rows(ImmutableArray<SharpenStep> steps)
        => [.. steps.Where(IsListed).Select(SharpenPipeline.StepDisplayName)];

    /// <summary>
    /// How many of <see cref="Rows"/> come before the run's step at <paramref name="stepIndex"/> (an index into
    /// <paramref name="steps"/>, as <see cref="EnhanceProgress.StepIndex"/> counts them): the rows a run at that step has finished.
    /// </summary>
    public static int RowsBefore(ImmutableArray<SharpenStep> steps, int stepIndex)
    {
        var rows = 0;
        for (var i = 0; i < stepIndex && i < steps.Length; i++)
        {
            if (IsListed(steps[i]))
            {
                rows++;
            }
        }
        return rows;
    }

    private static bool IsListed(SharpenStep step) => step is not WhiteBalanceStep;
}
