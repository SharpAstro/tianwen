using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Astrometry.Catalogs;
using TianWen.Lib.Astrometry.PlateSolve;
using TianWen.Lib.Imaging.Stacking;
using TianWen.Lib.Imaging.StarRemoval;

namespace TianWen.Lib.Imaging.Workbench;

/// <summary>
/// An SPCC white balance multiplied into a colour master's linear pixels (<see cref="Image.WithWhiteBalanceApplied"/>):
/// the step the enhance runs first (<see cref="Enhancement.WhiteBalanceStep"/>), alone, so a chain of single steps does what the
/// enhance does. A balance that is stated is applied by the enhance's own rule
/// (<see cref="EnhanceOperation.WhiteBalanceToApplyAsync"/>): the settings' triple, else the one the master's WB cards state. Where
/// none is stated the step measures one, as a stack that enhances its master does: the master's stars against the star catalogue
/// (<see cref="MasterPreviewRenderer.SolveWhiteBalanceAsync"/>), after a plate solve of its own where the master has no solution
/// (#2284). <c>image white-balance</c> calls this.
/// </summary>
/// <remarks>
/// <para>The result says its colour is balanced in its pixels (<c>WBAPPLD</c>), which is what SCNR on its stars needs
/// (<see cref="Image.ScnrRefusal"/>), and it carries the plate solution the step found.</para>
/// <para>An image with no balance to apply is refused in words, with what stands in the way, so it is never passed through
/// unbalanced unasked. <see cref="WhiteBalanceSettings.Optional"/> asks for it: the colours then stay as they are and the log says
/// why. A workflow asks, since what stands in the way (a field that cannot be solved, too few stars the catalogue knows) is
/// the night's and the steps after this one work without it.</para>
/// <para>A filter that passes emission lines only is no bar: the stars shine through its windows too, and the balance says how strongly the
/// camera sees each of them (<c>docs/plans/narrowband-colour.md</c>, ADR-14).</para>
/// <para>Which plate solver answered is not part of the key, as it is not of <see cref="SolveOperation"/>'s.</para>
/// </remarks>
/// <param name="plateSolver">Solves a master that has no plate solution; null on a host that has no solver.</param>
/// <param name="catalogue">The star catalogue a balance is measured against; null on a host that has none.</param>
/// <param name="logger">Takes what the measurement logs, or null.</param>
public sealed class WhiteBalanceOperation(IPlateSolver? plateSolver = null, ICelestialObjectDB? catalogue = null, ILogger? logger = null)
    : Operation<WhiteBalanceSettings>
{
    /// <summary>The operation's id.</summary>
    public const string Id = "white-balance";

    /// <summary>What a panel calls <see cref="WhiteBalanceSettings.Optional"/>, and a refusal names.</summary>
    public const string OptionalLabel = "Go on without one";

    private readonly SolveOperation _solve = new(plateSolver);

    /// <inheritdoc/>
    /// <remarks>Version 2 (2026-12-22, #2284): a master that states no balance has one measured, where the step refused it; a triple
    /// given for a master whose balance is in its pixels already is no longer multiplied on top; the input's coverage and saturation
    /// go with the result. Version 3 (2026-12-31): a star is matched with the catalogue by its true distance
    /// (<see cref="ColorCalibration.Tycho2ColorCalibration.MatchStars"/>), which moves a measured balance by up to 0.001. Version 4 (2026-12-31,
    /// #3062): a master taken through a filter that passes emission lines only is balanced too, where it was refused, and there against a star
    /// like the Sun; and a red star is measured against a red giant's spectrum (<see cref="FilterCurveDatabase.TryGetSedByBv"/>), so a balance
    /// comes out a little redder. Version 5 (2027-01-02, #2573): the copy of the input a balance is measured on has a hole inside the picture
    /// filled as in the enhance's version 14, so a balance of a master with such a hole can differ.</remarks>
    public override OperationDescription Description { get; } = new(
        Id,
        Version: 5,
        Title: "White balance (SPCC)",
        Verb: "image white-balance",
        OperationOutputKind.Stored,
        ExtraInputs: [],
        Settings:
        [
            new OperationSetting("whiteBalance", "An SPCC white balance as three numbers (red, green, blue). Left out: the balance the master's "
                + "own WB cards state, else one measured from its stars' known colours."),
            new OperationSetting("white", "What is taken to be white: the light of an average spiral galaxy, or a star like the Sun. Left out, it is "
                + "the galaxy, and the Sun behind a filter that passes only emission lines. A balance the master states already is brought to it.")
                { Label = "White is", Everyday = true, LeftOut = "By the filter", ValueNames = ColourWhite.Names },
            new OperationSetting("optional", "Where there is no balance to be had (an image that cannot be plate solved, too few stars the "
                + "catalogue knows), leave the colours as they are and go on. Off, the step says why and stops.") { Label = OptionalLabel, Everyday = true },
        ])
    {
        Summary = "Puts a white balance into the pixels of a colour master, measured from its stars' known colours, so red, green "
            + "and blue agree about what is neutral.",
    };

    /// <inheritdoc/>
    protected override JsonTypeInfo<WhiteBalanceSettings> SettingsInfo => OperationSettingsJsonContext.Default.WhiteBalanceSettings;

    /// <inheritdoc/>
    public override string? Refusal(WhiteBalanceSettings settings) => EnhanceOperation.WhiteBalanceRefusal(settings.WhiteBalance);

    /// <summary>
    /// What a balance is measured with on this computer; empty for a stated triple, which nothing here is asked about. A computer that
    /// lacks the catalogue or a solver gives another result for the same settings (none, or the image as it was), so the key says so.
    /// </summary>
    public override string ServedBy(WhiteBalanceSettings settings)
        => !settings.WhiteBalance.IsDefaultOrEmpty ? string.Empty
            : catalogue is null ? "no star catalogue"
            : plateSolver is null ? "embedded star catalogue, no plate solver"
            : "embedded star catalogue";

    /// <inheritdoc/>
    public override ImmutableArray<string> CommandLine(WhiteBalanceSettings settings, IReadOnlyList<string> inputs, string output)
    {
        ImmutableArray<string> line = [StepCommandLine.Program, "image", "white-balance", inputs[0], "-o", output];
        if (!settings.WhiteBalance.IsDefaultOrEmpty)
        {
            line = line.AddRange("--white-balance", string.Join(',', settings.WhiteBalance.Select(StepCommandLine.Number)));
        }

        if (settings.White is { } white)
        {
            line = line.AddRange("--white", white.Option);
        }

        return settings.Optional ? line.Add("--optional") : line;
    }

    /// <inheritdoc/>
    public override async ValueTask<OperationOutcome> RunAsync(WhiteBalanceSettings settings, IReadOnlyList<OperationInput> inputs, string outputPath,
        Action<string>? say, CancellationToken cancellationToken)
    {
        var input = inputs[0];
        if (!input.TryRead(out var source, out var wcs, out var refusal))
        {
            return OperationOutcome.BadInput(refusal);
        }

        if (source.ChannelCount < 3)
        {
            return OperationOutcome.BadInput($"{input.Name} is not colour, and a white balance is a colour frame's");
        }

        var found = await BalanceOfAsync(settings, input, source, wcs, say, cancellationToken);
        if (found.Balance is { } balance)
        {
            var balanced = source.WithWhiteBalanceApplied(balance);
            OperationOutput.WriteWithCounts(balanced, outputPath, found.Solution, input);
            balanced.Release();
        }
        else if (settings.Optional)
        {
            say?.Invoke($"{input.Name} goes on with its colours as they are: {found.Why}");
            OperationOutput.WriteWithCounts(source, outputPath, found.Solution, input);
        }
        else
        {
            return new OperationOutcome(found.Failure, $"{input.Name} has no white balance to put into its pixels: {found.Why}. "
                + $"To go on with its colours as they are, switch \"{OptionalLabel}\" on (--optional)");
        }

        source.Release();
        say?.Invoke(string.Create(CultureInfo.InvariantCulture, $"wrote {outputPath}"));
        return OperationOutcome.Done;
    }

    // What an image's balance came to: the triple, or why there is none and whether this computer or the image is the reason; and the
    // plate solution the result is written with, the image's own or the one found on the way.
    private readonly record struct Found(ColourCalibration? Balance, WCS? Solution, OperationFailure Failure, string Why)
    {
        public static Found None(WCS? solution, string why, OperationFailure failure = OperationFailure.Input) => new(null, solution, failure, why);
    }

    private async ValueTask<Found> BalanceOfAsync(WhiteBalanceSettings settings, OperationInput input, Image source, WCS? wcs, Action<string>? say,
        CancellationToken cancellationToken)
    {
        var meta = source.ImageMeta;
        if (meta.ColourCalibration is { Applied: true })
        {
            return Found.None(wcs, "its white balance is in its pixels already");
        }

        if (await EnhanceOperation.WhiteBalanceToApplyAsync(meta, settings.WhiteBalance, settings.White, say, cancellationToken) is { } stated)
        {
            return new Found(stated, wcs, OperationFailure.None, string.Empty);
        }

        // What rules a balance out whatever it came from, known from the header alone and so before anything is solved.
        if (await MasterPreviewRenderer.ColourResponseAsync(meta, source.ChannelCount, cancellationToken) is ColourResponse.Unknown)
        {
            // Not a colour camera nobody knows, which is measured through a typical colour sensor's curves.
            return Found.None(wcs, "nothing is known of how its camera and its filter see colour");
        }

        if (catalogue is null)
        {
            return Found.None(wcs, "there is no star catalogue here to measure one against", OperationFailure.NotServed);
        }

        if (wcs is not { } held || !CatalogFrameStars.IsSolved(held))
        {
            if (plateSolver is null)
            {
                return Found.None(wcs, "it has no plate solution, and nothing here can solve it", OperationFailure.NotServed);
            }

            say?.Invoke("it states no white balance and has no plate solution, so it is solved first");
            // A file goes to the solver by its path, which reads the header's own hints. An image with no file has only the place its
            // header names, which is said here.
            var where = input.Path is null && wcs is { } named
                ? new SolveSettings { SearchRa = named.CenterRA, SearchDec = named.CenterDec }
                : new SolveSettings();
            var (result, failure) = await _solve.SolveAsync(where, source, input.Path, say, cancellationToken);
            if (failure is not null)
            {
                say?.Invoke(failure);
            }

            if (result.Solution is not { } solved)
            {
                return Found.None(wcs, "it could not be plate solved, so its stars could not be matched with the catalogue");
            }

            // As a header holds it, so the file this writes is the one a solve and then a balance write.
            held = PlateSolutionFile.AsHeld(solved);
        }

        // The stars that were clipped in the frames, which a master's own values no longer show.
        var saturated = input.ReadMap(MasterMap.Saturation, source.Width, source.Height);
        WhiteBalanceSolve measured;
        try
        {
            measured = await new MasterPreviewRenderer(catalogue, logger ?? NullLogger.Instance) { White = settings.White }
                .SolveWhiteBalanceAsync(source, held, meta, cancellationToken, saturated);
        }
        finally
        {
            saturated?.Release();
        }

        // A cancelled star search answers with the stars it had, which must not become a balance.
        cancellationToken.ThrowIfCancellationRequested();
        if (measured.ToApply is not { } balance)
        {
            return Found.None(held, "too few of its stars could be matched with the star catalogue");
        }

        say?.Invoke(string.Create(CultureInfo.InvariantCulture,
            $"SPCC white balance ({balance.R:F3}, {balance.G:F3}, {balance.B:F3}), white is {balance.White.Words}, measured from {measured.Spcc?.FinalMatches ?? 0} stars of known colour"));
        return new Found(balance, held, OperationFailure.None, string.Empty);
    }
}
