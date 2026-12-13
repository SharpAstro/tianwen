using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TianWen.Lib.Imaging.StarRemoval.Scoring;

/// <summary>
/// The planted-star test's inputs (#2742), every one by an explicit path: a JSON file naming the master, the remover's plate of
/// the master and, per seed, the planted master, its plant list and the remover's plate of it. A relative path resolves against
/// the JSON file's folder, never against a folder convention.
/// </summary>
public sealed class PlantSet
{
    /// <summary>The label printed in the block's header and its last line.</summary>
    public string Label { get; init; } = string.Empty;

    /// <summary>The master the plants were planted into (full path).</summary>
    public string Master { get; init; } = string.Empty;

    /// <summary>The remover's plate of <see cref="Master"/> (full path).</summary>
    public string MasterPlate { get; init; } = string.Empty;

    /// <summary>One entry per seed, in the file's order.</summary>
    public IReadOnlyList<PlantSetSeed> Seeds { get; init; } = [];

    /// <summary>
    /// Reads the set file and checks it: a label, a master and its plate, at least one seed, no seed twice, and EVERY listed path
    /// present, all missing ones named in one message, before any FITS is opened.
    /// </summary>
    /// <exception cref="InvalidDataException">The file is unreadable, incomplete or names a path that does not exist.</exception>
    public static PlantSet Load(string setPath)
    {
        PlantSetFile? file;
        try
        {
            file = JsonSerializer.Deserialize(File.ReadAllText(setPath), PlantSetJsonContext.Default.PlantSetFile);
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
        {
            throw new InvalidDataException($"Cannot read the plant set {setPath}: {e.Message}", e);
        }
        if (file is null)
        {
            throw new InvalidDataException($"The plant set {setPath} is empty.");
        }
        var problems = new List<string>();
        if (string.IsNullOrWhiteSpace(file.Label))
        {
            problems.Add("no label");
        }
        if (string.IsNullOrWhiteSpace(file.Master))
        {
            problems.Add("no master");
        }
        if (string.IsNullOrWhiteSpace(file.MasterPlate))
        {
            problems.Add("no masterPlate");
        }
        if (file.Seeds is not { Count: > 0 })
        {
            problems.Add("no seeds");
        }
        else
        {
            var repeated = file.Seeds.OfType<PlantSetSeedFile>().GroupBy(static s => s.Seed).Where(static g => g.Count() > 1).Select(static g => g.Key).ToArray();
            if (repeated.Length > 0)
            {
                problems.Add("seed listed twice: " + string.Join(", ", repeated.Select(static s => s.ToString(CultureInfo.InvariantCulture))));
            }
            foreach (var seed in file.Seeds)
            {
                if (seed is null)
                {
                    problems.Add("a seed entry is null");
                    continue;
                }
                if (string.IsNullOrWhiteSpace(seed.Planted) || string.IsNullOrWhiteSpace(seed.Plants) || string.IsNullOrWhiteSpace(seed.Plate))
                {
                    problems.Add($"seed {seed.Seed.ToString(CultureInfo.InvariantCulture)} needs planted, plants and plate");
                }
            }
        }
        if (problems.Count > 0)
        {
            throw new InvalidDataException($"The plant set {setPath} is not usable: {string.Join("; ", problems)}.");
        }

        var folder = Path.GetDirectoryName(Path.GetFullPath(setPath)) ?? ".";
        string Resolve(string path) => Path.GetFullPath(path, folder);
        var seeds = file.Seeds!.Select(s => new PlantSetSeed(s.Seed, Resolve(s.Planted), Resolve(s.Plants), Resolve(s.Plate))).ToArray();
        var set = new PlantSet { Label = file.Label, Master = Resolve(file.Master), MasterPlate = Resolve(file.MasterPlate), Seeds = seeds };
        var missing = set.AllPaths().Where(static p => !File.Exists(p)).ToArray();
        if (missing.Length > 0)
        {
            throw new InvalidDataException($"The plant set {setPath} names {missing.Length} file(s) that do not exist: {string.Join("; ", missing)}.");
        }
        return set;
    }

    private IEnumerable<string> AllPaths()
    {
        yield return Master;
        yield return MasterPlate;
        foreach (var seed in Seeds)
        {
            yield return seed.Planted;
            yield return seed.Plants;
            yield return seed.Plate;
        }
    }
}

/// <summary>One seed of a <see cref="PlantSet"/>, its paths resolved.</summary>
public sealed record PlantSetSeed(int Seed, string Planted, string Plants, string Plate);

/// <summary>The set file as written.</summary>
internal sealed class PlantSetFile
{
    public string Label { get; set; } = string.Empty;

    public string Master { get; set; } = string.Empty;

    public string MasterPlate { get; set; } = string.Empty;

    public List<PlantSetSeedFile> Seeds { get; set; } = [];
}

/// <summary>A seed of the set file as written.</summary>
internal sealed class PlantSetSeedFile
{
    public int Seed { get; set; }

    public string Planted { get; set; } = string.Empty;

    public string Plants { get; set; } = string.Empty;

    public string Plate { get; set; } = string.Empty;
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(PlantSetFile))]
internal partial class PlantSetJsonContext : JsonSerializerContext
{
}

/// <summary>One planted star: the row of a plant list.</summary>
internal readonly record struct Plant(string Kind, double Light, double LocalNoise, double Level, int X, int Y)
{
    /// <summary>
    /// Reads a plant list (a TSV with a header): the columns kind, x, y, light, level and local_noise by NAME, others ignored,
    /// numbers read invariantly.
    /// </summary>
    /// <exception cref="InvalidDataException">A required column is missing, or a value does not parse.</exception>
    public static Plant[] ReadList(string path)
    {
        var lines = File.ReadAllLines(path).Where(static l => l.Length > 0).ToArray();
        if (lines.Length == 0)
        {
            throw new InvalidDataException($"The plant list {path} is empty.");
        }
        var header = lines[0].TrimEnd('\r').Split('\t');
        int Column(string name)
        {
            var i = Array.IndexOf(header, name);
            return i >= 0 ? i : throw new InvalidDataException($"The plant list {path} has no column '{name}'.");
        }
        int kind = Column("kind"), x = Column("x"), y = Column("y"), light = Column("light"), level = Column("level"), local = Column("local_noise");
        var width = new[] { kind, x, y, light, level, local }.Max() + 1;
        var plants = new Plant[lines.Length - 1];
        for (var i = 1; i < lines.Length; i++)
        {
            var cells = lines[i].TrimEnd('\r').Split('\t');
            if (cells.Length < width)
            {
                throw new InvalidDataException($"The plant list {path}, line {i + 1}: {cells.Length} columns, {width} needed.");
            }
            double D(int c) => double.TryParse(cells[c], NumberStyles.Float, CultureInfo.InvariantCulture, out var v)
                ? v : throw new InvalidDataException($"The plant list {path}, line {i + 1}: '{cells[c]}' ({header[c]}) is not a number.");
            int I(int c) => int.TryParse(cells[c], NumberStyles.Integer, CultureInfo.InvariantCulture, out var v)
                ? v : throw new InvalidDataException($"The plant list {path}, line {i + 1}: '{cells[c]}' ({header[c]}) is not a whole number.");
            plants[i - 1] = new Plant(cells[kind], D(light), D(local), D(level), I(x), I(y));
        }
        return plants;
    }
}
