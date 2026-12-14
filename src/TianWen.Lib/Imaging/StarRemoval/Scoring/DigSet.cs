using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TianWen.Lib.Imaging.StarRemoval.Scoring;

/// <summary>
/// The bright-star dig read's inputs (<see cref="BrightStarDig"/>), every one by an explicit path: the input masters by name, each
/// arm's plate of each master it was run on, and the stars to report one by one. A relative path resolves against the JSON
/// file's folder, never against a folder convention.
/// </summary>
public sealed class DigSet
{
    /// <summary>The input masters, in the order their stars are read and their rows written.</summary>
    public IReadOnlyList<DigSetMaster> Masters { get; init; } = [];

    /// <summary>The arms, in the order their lines are printed.</summary>
    public IReadOnlyList<DigSetArm> Arms { get; init; } = [];

    /// <summary>Stars reported per arm by name, at a position of their master.</summary>
    public IReadOnlyList<DigSetWatch> Watch { get; init; } = [];

    /// <summary>
    /// Reads the set file and checks it: at least one master and one arm, no name or label twice, every plate under a listed
    /// master, every watched star on a listed master, and EVERY listed path present, all problems named in one message,
    /// before any FITS is opened.
    /// </summary>
    /// <exception cref="InvalidDataException">The file is unreadable, incomplete or names a path that does not exist.</exception>
    public static DigSet Load(string setPath)
    {
        DigSetFile? file;
        try
        {
            file = JsonSerializer.Deserialize(File.ReadAllText(setPath), DigSetJsonContext.Default.DigSetFile);
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
        {
            throw new InvalidDataException($"Cannot read the dig set {setPath}: {e.Message}", e);
        }
        if (file is null)
        {
            throw new InvalidDataException($"The dig set {setPath} is empty.");
        }
        var problems = new List<string>();
        var masters = file.Masters.OfType<DigSetMasterFile>().ToArray();
        var arms = file.Arms.OfType<DigSetArmFile>().ToArray();
        var watch = file.Watch.OfType<DigSetWatchFile>().ToArray();
        if (masters.Length == 0)
        {
            problems.Add("no masters");
        }
        if (arms.Length == 0)
        {
            problems.Add("no arms");
        }
        if (masters.Length != file.Masters.Count || arms.Length != file.Arms.Count || watch.Length != file.Watch.Count)
        {
            problems.Add("a null entry");
        }
        if (masters.Any(static m => string.IsNullOrWhiteSpace(m.Name) || string.IsNullOrWhiteSpace(m.Path)))
        {
            problems.Add("a master needs a name and a path");
        }
        if (arms.Any(static a => string.IsNullOrWhiteSpace(a.Label) || a.Plates is not { Count: > 0 }))
        {
            problems.Add("an arm needs a label and at least one plate");
        }
        foreach (var name in Repeated(masters.Select(static m => m.Name)))
        {
            problems.Add($"master '{name}' listed twice");
        }
        foreach (var label in Repeated(arms.Select(static a => a.Label)))
        {
            problems.Add($"arm '{label}' listed twice");
        }
        foreach (var name in Repeated(watch.Select(static w => w.Name)))
        {
            problems.Add($"watched star '{name}' listed twice");
        }
        var names = masters.Select(static m => m.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var arm in arms)
        {
            foreach (var master in (arm.Plates ?? []).Keys.Where(k => !names.Contains(k)))
            {
                problems.Add($"arm '{arm.Label}' has a plate of '{master}', which is not a listed master");
            }
        }
        foreach (var star in watch)
        {
            if (string.IsNullOrWhiteSpace(star.Name) || !names.Contains(star.Master))
            {
                problems.Add($"watched star '{star.Name}' needs a name and a listed master");
            }
        }
        if (problems.Count > 0)
        {
            throw new InvalidDataException($"The dig set {setPath} is not usable: {string.Join("; ", problems)}.");
        }

        var folder = Path.GetDirectoryName(Path.GetFullPath(setPath)) ?? ".";
        string Resolve(string path) => Path.GetFullPath(path, folder);
        var set = new DigSet
        {
            Masters = masters.Select(m => new DigSetMaster(m.Name, Resolve(m.Path))).ToArray(),
            Arms = arms.Select(a => new DigSetArm(a.Label,
                (a.Plates ?? []).ToDictionary(static p => p.Key, p => Resolve(p.Value), StringComparer.Ordinal))).ToArray(),
            Watch = watch.Select(static w => new DigSetWatch(w.Name, w.Master, w.X, w.Y)).ToArray(),
        };
        var missing = set.Masters.Select(static m => m.Path).Concat(set.Arms.SelectMany(static a => a.Plates.Values))
            .Where(static p => !File.Exists(p)).ToArray();
        if (missing.Length > 0)
        {
            throw new InvalidDataException($"The dig set {setPath} names {missing.Length} file(s) that do not exist: {string.Join("; ", missing)}.");
        }
        return set;
    }

    private static IEnumerable<string> Repeated(IEnumerable<string> values)
        => values.GroupBy(static v => v, StringComparer.Ordinal).Where(static g => g.Count() > 1).Select(static g => g.Key);
}

/// <summary>An input master of a <see cref="DigSet"/>, its path resolved.</summary>
public sealed record DigSetMaster(string Name, string Path);

/// <summary>An arm of a <see cref="DigSet"/>: its label and its plate of each master it was run on (by master name), paths resolved.</summary>
public sealed record DigSetArm(string Label, IReadOnlyDictionary<string, string> Plates);

/// <summary>A star reported by name: its master and its position there (0-based, as the master's rows read).</summary>
public sealed record DigSetWatch(string Name, string Master, int X, int Y);

/// <summary>The set file as written.</summary>
internal sealed class DigSetFile
{
    public List<DigSetMasterFile?> Masters { get; set; } = [];

    public List<DigSetArmFile?> Arms { get; set; } = [];

    public List<DigSetWatchFile?> Watch { get; set; } = [];
}

/// <summary>A master of the set file as written.</summary>
internal sealed class DigSetMasterFile
{
    public string Name { get; set; } = string.Empty;

    public string Path { get; set; } = string.Empty;
}

/// <summary>An arm of the set file as written.</summary>
internal sealed class DigSetArmFile
{
    public string Label { get; set; } = string.Empty;

    public Dictionary<string, string>? Plates { get; set; }
}

/// <summary>A watched star of the set file as written.</summary>
internal sealed class DigSetWatchFile
{
    public string Name { get; set; } = string.Empty;

    public string Master { get; set; } = string.Empty;

    public int X { get; set; }

    public int Y { get; set; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(DigSetFile))]
internal partial class DigSetJsonContext : JsonSerializerContext
{
}
