using System.Collections.Immutable;
using TianWen.Lib.Imaging.Dataset.Training;

namespace TrainingBoard;

/// <summary>A data root the board reads: its <c>machine-paths.json</c> key, its folder, or why it has none.</summary>
internal sealed record BoardRoot(string Key, string? Path, string? WhyAbsent)
{
    /// <summary>Whether the folder is stated and exists.</summary>
    public bool Present => Path is not null && Directory.Exists(Path);
}

/// <summary>
/// The roots the board indexes, each from <see cref="MachinePaths"/> (the variable first, then the file, never a guessed
/// default), and the one check every served file passes: it resolves inside one of them.
/// </summary>
internal static class BoardRoots
{
    /// <summary>The keys, in the order the page lists them: run logs, the rounds' bulk data, caches and checkpoints, bakes,
    /// the fast disk's teacher plates and held-out reads.</summary>
    public static ImmutableArray<string> Keys { get; } = ["experiments", "rounds", "scratch", "datasets", "fast_scratch"];

    public static ImmutableArray<BoardRoot> From(MachinePaths paths)
        => [.. Keys.Select(key => paths.TryGet(key, out var path)
            ? new BoardRoot(key, System.IO.Path.GetFullPath(path), null)
            : new BoardRoot(key, null, paths.WhyAbsent(key)))];

    /// <summary>
    /// <paramref name="path"/> made full, when it lies inside one of <paramref name="roots"/>; null for anything else, a
    /// <c>..</c> that climbs out included. Every file the board serves passes this.
    /// </summary>
    public static string? Inside(ImmutableArray<BoardRoot> roots, string path)
    {
        string full;
        try
        {
            full = System.IO.Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
        foreach (var root in roots)
        {
            if (root.Path is { } folder && IsUnder(folder, full))
            {
                return full;
            }
        }
        return null;
    }

    /// <summary>Whether <paramref name="full"/> is <paramref name="folder"/> or below it (both full paths; Windows paths ignore
    /// case).</summary>
    public static bool IsUnder(string folder, string full)
    {
        var trimmed = System.IO.Path.TrimEndingDirectorySeparator(folder);
        return full.StartsWith(trimmed, StringComparison.OrdinalIgnoreCase)
            && (full.Length == trimmed.Length || full[trimmed.Length] is '\\' or '/');
    }
}
