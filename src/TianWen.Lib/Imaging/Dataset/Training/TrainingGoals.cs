using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using TianWen.Lib.Stat;

namespace TianWen.Lib.Imaging.Dataset.Training;

/// <summary>What a cache, an export, a run or an arm trains or judges.</summary>
public enum TrainingGoal
{
    /// <summary>Its own files do not settle it.</summary>
    Unknown,

    /// <summary>A star remover: draws are the plate plus injected stars.</summary>
    StarRemoval,

    /// <summary>A denoiser: draws are the truth plus noise, or real subs against their master.</summary>
    Denoise,

    /// <summary>A deconvolver: draws are the truth blurred by a drawn PSF, then noised.</summary>
    Deconvolution,
}

/// <summary>A goal and, in words for the page, what decided it.</summary>
public readonly record struct TrainingGoalFinding(TrainingGoal Goal, string Why)
{
    /// <summary>Nothing settles it, for the reason given.</summary>
    public static TrainingGoalFinding Unknown(string why) => new(TrainingGoal.Unknown, why);
}

/// <summary>How many pixels of draw minus truth lie far above and far below its median, out of how many.</summary>
public readonly record struct DifferenceTails(long Above, long Below, long Count)
{
    /// <summary>The share of pixels far above.</summary>
    public double AboveShare => Count == 0 ? 0 : (double)Above / Count;

    /// <summary>The share of pixels far below.</summary>
    public double BelowShare => Count == 0 ? 0 : (double)Below / Count;

    /// <summary>Both measurements together.</summary>
    public static DifferenceTails operator +(DifferenceTails a, DifferenceTails b) => new(a.Above + b.Above, a.Below + b.Below, a.Count + b.Count);
}

/// <summary>
/// Decides what an item trains or judges from its own files, never from a folder or file name (docs/plans/model-training-roadmap.md,
/// "The training board (#2853)"). A cache by its <c>meta.json</c> where that settles it, else by its draws against its truth
/// (<see cref="MeasureTails"/>); an export by its <c>degradations.jsonl</c>'s mode; a run by the caches and exports its log
/// names (<see cref="ForRun"/>); an arm by score_whole.py's scorecard, its eval sets or its run. What none of them settles is
/// <see cref="TrainingGoal.Unknown"/>.
/// </summary>
public static class TrainingGoals
{
    /// <summary>
    /// A pixel of draw minus truth is far from its median past this many robust sigmas (1.4826 times the MAD). With a zero MAD
    /// the mean absolute deviation, which includes the stars themselves, is the scale: on a noise-free star cache the reach
    /// then grows with star coverage, so the faint wings drop out of the above share while the cores stay in it.
    /// </summary>
    public const double TailSigmas = 5;

    /// <summary>
    /// Injected stars put at least this share of draw minus truth far ABOVE its median, and <see cref="StarAboveOverBelow"/>
    /// times the share far below. On DE1's 30 star caches the share above ran from 1.7 % to 33 % and was 12 to 280,000 times
    /// the share below.
    /// </summary>
    public const double StarAboveShare = 5e-3;

    /// <summary>How many times the share far below the share far above must be for stars.</summary>
    public const double StarAboveOverBelow = 4;

    /// <summary>Noise alone leaves under this share far from the median on either side: DE1's five injected denoiser caches
    /// had at most 0.0009 % above and 0.017 % below.</summary>
    public const double QuietShare = 1e-3;

    /// <summary>The goal in the page's words.</summary>
    public static string Words(TrainingGoal goal) => goal switch
    {
        TrainingGoal.StarRemoval => "star removal",
        TrainingGoal.Denoise => "denoise",
        TrainingGoal.Deconvolution => "deconvolution",
        _ => "unknown",
    };

    /// <summary>
    /// A prepared cache's goal by its <c>meta.json</c>: catalogue planes are a star remover's input, blur labels only a blur
    /// export carries, and a cache of real subs (<c>injected</c> false) is the noise-to-noise denoiser's. Null when the meta
    /// says none of these and the draws decide.
    /// </summary>
    public static TrainingGoalFinding? FromCacheMeta(JsonElement meta)
    {
        if (meta.ValueKind != JsonValueKind.Object)
        {
            return null;
        }
        if (meta.TryGetProperty("catalogue_version", out var catalogue) && catalogue.ValueKind == JsonValueKind.Number)
        {
            return new TrainingGoalFinding(TrainingGoal.StarRemoval, "meta.json: its draws carry catalogue planes (catalogue_version), a star remover's input");
        }
        if (Count(meta, "psf01_labels") > 0 || Count(meta, "kernel_labels") > 0)
        {
            return new TrainingGoalFinding(TrainingGoal.Deconvolution, "meta.json: its draws carry blur labels (psf01_labels, kernel_labels), which only a blur export has");
        }
        if (meta.TryGetProperty("injected", out var injected) && injected.ValueKind == JsonValueKind.False)
        {
            return new TrainingGoalFinding(TrainingGoal.Denoise, "meta.json: its sub slots hold real subs against their master (injected false), the noise-to-noise regime");
        }
        return null;
    }

    private static long Count(JsonElement meta, string name)
        => meta.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var count) ? count : 0;

    /// <summary>
    /// How many pixels of <paramref name="draw"/> minus <paramref name="truth"/> (every channel, the same layout) lie more than
    /// <see cref="TailSigmas"/> robust sigmas above and below the difference's median. A pixel that is not finite in either
    /// is left out.
    /// </summary>
    public static DifferenceTails MeasureTails(ReadOnlySpan<Half> draw, ReadOnlySpan<Half> truth)
    {
        var length = Math.Min(draw.Length, truth.Length);
        var difference = new float[length];
        var count = 0;
        for (var i = 0; i < length; i++)
        {
            var d = (float)draw[i] - (float)truth[i];
            if (float.IsFinite(d))
            {
                difference[count++] = d;
            }
        }
        if (count == 0)
        {
            return default;
        }
        var values = difference.AsSpan(0, count);
        // The rank count / 2 of each buffer, read without sorting it (the same value as sorted[count / 2]).
        var deviations = values.ToArray();
        var median = StatisticsHelper.NthSmallest(deviations, count / 2);
        for (var i = 0; i < count; i++)
        {
            deviations[i] = MathF.Abs(values[i] - median);
        }
        var mad = StatisticsHelper.NthSmallest(deviations, count / 2);
        if (mad == 0)
        {
            // More than half the pixels equal the median (a draw clipped at black over a black truth): the MAD is no scale, so
            // the mean absolute deviation stands in, and a difference that is exactly constant stays quiet.
            double total = 0;
            for (var i = 0; i < count; i++)
            {
                total += deviations[i];
            }
            mad = (float)(total / count);
        }
        var reach = (float)(TailSigmas * 1.4826 * mad);
        long above = 0, below = 0;
        foreach (var d in values)
        {
            if (d > median + reach)
            {
                above++;
            }
            else if (d < median - reach)
            {
                below++;
            }
        }
        return new DifferenceTails(above, below, count);
    }

    /// <summary>The goal draw minus truth shows: sparse light far above (stars added), or nothing far either way (noise
    /// alone). Anything else, a blur among it, is not called.</summary>
    public static TrainingGoalFinding FromTails(DifferenceTails tails)
    {
        if (tails.Count == 0)
        {
            return TrainingGoalFinding.Unknown("no draw to measure against its truth");
        }
        var shares = $"{Percent(tails.AboveShare)} of draw minus truth lies {TailSigmas:0} robust sigma above its median and {Percent(tails.BelowShare)} below";
        if (tails.AboveShare >= StarAboveShare && tails.AboveShare >= StarAboveOverBelow * tails.BelowShare)
        {
            return new TrainingGoalFinding(TrainingGoal.StarRemoval, $"its draws add sparse light to the truth: {shares}");
        }
        if (tails.AboveShare < QuietShare && tails.BelowShare < QuietShare)
        {
            return new TrainingGoalFinding(TrainingGoal.Denoise, $"its draws differ from the truth by noise alone: {shares}");
        }
        return TrainingGoalFinding.Unknown($"its draws are neither stars nor plain noise: {shares}");
    }

    private static string Percent(double share) => (share * 100).ToString("0.####", CultureInfo.InvariantCulture) + " %";

    /// <summary>The <c>Mode</c> a degradation row states (<c>Stars</c>, <c>Noise</c>, <c>Blur</c>), or null when the row has
    /// none or is cut short.</summary>
    public static string? ModeOfDegradationRow(ReadOnlySpan<byte> jsonLine)
    {
        var reader = new Utf8JsonReader(jsonLine, isFinalBlock: false, state: default);
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.PropertyName && reader.CurrentDepth == 1 && reader.ValueTextEquals("Mode"u8))
            {
                return reader.Read() && reader.TokenType == JsonTokenType.String ? reader.GetString() : null;
            }
        }
        return null;
    }

    /// <summary>An export's goal by the mode its first and last degradation rows state; rows that disagree, or none, settle
    /// nothing.</summary>
    public static TrainingGoalFinding FromDegradationModes(string? firstRowMode, string? lastRowMode)
    {
        if (firstRowMode is null)
        {
            return TrainingGoalFinding.Unknown("no degradation row states a mode");
        }
        if (!string.Equals(firstRowMode, lastRowMode, StringComparison.Ordinal))
        {
            return TrainingGoalFinding.Unknown($"degradations.jsonl: its first row's mode is {firstRowMode}, its last row's {lastRowMode ?? "missing"}");
        }
        var goal = firstRowMode switch
        {
            "Stars" => TrainingGoal.StarRemoval,
            "Noise" => TrainingGoal.Denoise,
            "Blur" => TrainingGoal.Deconvolution,
            _ => TrainingGoal.Unknown,
        };
        return goal == TrainingGoal.Unknown
            ? TrainingGoalFinding.Unknown($"degradations.jsonl: mode {firstRowMode}, which the board does not know")
            : new TrainingGoalFinding(goal, $"degradations.jsonl: mode {firstRowMode}");
    }

    /// <summary>
    /// Whether <paramref name="score"/> is score_whole.py's scorecard (training/star-removal/score_whole.py): the nucleus guard
    /// beside per-master rows of a removal's flat, dug and left stars.
    /// </summary>
    public static bool IsStarRemovalScorecard(JsonElement score)
    {
        if (score.ValueKind != JsonValueKind.Object || !score.TryGetProperty("nucleus", out _))
        {
            return false;
        }
        foreach (var master in score.EnumerateObject())
        {
            if (master.Value.ValueKind == JsonValueKind.Object
                && (master.Value.TryGetProperty("dark_dug", out _) || master.Value.TryGetProperty("dark_flat", out _)))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>The caches a launcher's command line (a <c>.command.json</c>'s array) gives <c>--cache</c>; never
    /// <c>--extra-cache</c>.</summary>
    public static ImmutableArray<string> CachesOfCommand(IReadOnlyList<string> args)
    {
        var caches = ImmutableArray.CreateBuilder<string>();
        for (var i = 0; i < args.Count; i++)
        {
            if (args[i] == "--cache" && i + 1 < args.Count)
            {
                caches.Add(args[i + 1]);
            }
            else if (args[i].StartsWith("--cache=", StringComparison.Ordinal))
            {
                caches.Add(args[i]["--cache=".Length..]);
            }
        }
        return caches.ToImmutable();
    }

    /// <summary>
    /// A run's goal from what its log says (<see cref="TrainerRunFacts"/>) and the caches its launcher's command file names:
    /// the caches it reads first, then the export it prepared from, then its own statement that its draws carry stars, then
    /// its extra cache. <paramref name="cacheGoal"/> and <paramref name="exportGoal"/> answer for a path the board knows, null
    /// for one it does not.
    /// </summary>
    public static TrainingGoalFinding ForRun(TrainerRunFacts facts, IReadOnlyList<string> commandCaches,
        Func<string, TrainingGoalFinding?> cacheGoal, Func<string, TrainingGoalFinding?> exportGoal)
    {
        // The trainer also logs "rows of <cache>:" for an extra cache, which lands in Caches too: the main cache decides, so an
        // extra cache is taken out of this tier and is only the last fallback.
        var mainCaches = facts.Caches.Except(facts.ExtraCaches, StringComparer.Ordinal).Concat(commandCaches);
        if (Known(mainCaches, cacheGoal) is { Count: > 0 } caches)
        {
            return Agreeing(caches, "the cache it reads");
        }
        if (Known(facts.Exports, exportGoal) is { Count: > 0 } exports)
        {
            return Agreeing(exports, "the export it prepared from");
        }
        if (facts.StarPlanes)
        {
            return new TrainingGoalFinding(TrainingGoal.StarRemoval, "its log says its draws carry stars (catalogue planes or a drawn star layer)");
        }
        if (Known(facts.ExtraCaches, cacheGoal) is { Count: > 0 } extras)
        {
            return Agreeing(extras, "the extra cache it reads");
        }
        return TrainingGoalFinding.Unknown("its log names no cache, export or star data the board knows");

        static List<TrainingGoalFinding> Known(IEnumerable<string> paths, Func<string, TrainingGoalFinding?> goalOf)
            => [.. paths.Select(goalOf).OfType<TrainingGoalFinding>().Where(f => f.Goal != TrainingGoal.Unknown)];
    }

    /// <summary>The goal every finding that knows one agrees on, said to come from <paramref name="what"/>; none, or two
    /// that differ, settle nothing.</summary>
    public static TrainingGoalFinding Agreeing(IEnumerable<TrainingGoalFinding> findings, string what)
    {
        var known = findings.Where(f => f.Goal != TrainingGoal.Unknown).ToList();
        if (known.Count == 0)
        {
            return TrainingGoalFinding.Unknown($"{what} settles nothing");
        }
        if (known.Any(f => f.Goal != known[0].Goal))
        {
            return TrainingGoalFinding.Unknown($"{what} disagree: " + string.Join(", ", known.Select(f => Words(f.Goal)).Distinct()));
        }
        return new TrainingGoalFinding(known[0].Goal, $"{what}: {known[0].Why}");
    }
}
