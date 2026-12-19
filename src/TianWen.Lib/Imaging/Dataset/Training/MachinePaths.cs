using System;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.IO;

namespace TianWen.Lib.Imaging.Dataset.Training;

/// <summary>
/// Where this machine keeps things (#2777): the fourth reader of <c>machine-paths.json</c>, beside
/// <c>training/denoise/machine_paths.py</c>, <c>machine-paths.ps1</c> and <c>machine-paths.sh</c>, and by the Python
/// reader's rules, which are the authority:
/// <list type="number">
/// <item>the environment variable <c>TIANWEN_</c> plus the key upper-cased (<c>fast_scratch</c> is
/// <c>TIANWEN_FAST_SCRATCH</c>), when it is set and not empty;</item>
/// <item>else the key in the settings file: the file <see cref="FileVariable"/> names, else <see cref="FileName"/> in
/// TianWen's data folder (<see cref="TianWenDataRoot"/>), its value exactly as written (no slash is changed);</item>
/// <item>else nothing: a key neither states is absent, never guessed. A wrong default once cost a scored table for
/// the wrong tiles.</item>
/// </list>
/// Keys are matched by case, and a key starting with an underscore is a comment, never an answer. The file is read once,
/// when this is made; the environment is asked at each <see cref="TryGet"/>.
/// </summary>
public sealed class MachinePaths
{
    /// <summary>Names the settings file to read instead of the one in TianWen's data folder.</summary>
    public const string FileVariable = "TIANWEN_MACHINE_PATHS";

    /// <summary>The settings file's name in TianWen's data folder.</summary>
    public const string FileName = "machine-paths.json";

    private readonly Func<string, string?> _environment;
    private readonly ImmutableDictionary<string, string> _settings;

    private MachinePaths(Func<string, string?> environment, string settingsFile, ImmutableDictionary<string, string> settings, string? fileProblem)
    {
        _environment = environment;
        _settings = settings;
        SettingsFile = settingsFile;
        FileProblem = fileProblem;
    }

    /// <summary>The settings file this reader read, or tried to.</summary>
    public string SettingsFile { get; }

    /// <summary>Why the settings file gave nothing (it does not exist, or cannot be read), or null when it was read.</summary>
    public string? FileProblem { get; }

    /// <summary>The environment variable for a key: <c>TIANWEN_</c> plus the key upper-cased.</summary>
    public static string VariableName(string key) => "TIANWEN_" + key.ToUpperInvariant();

    /// <summary>The settings file a process with this environment and data folder reads.</summary>
    public static string SettingsFileFor(Func<string, string?> environment, string dataRoot)
        => environment(FileVariable) is { Length: > 0 } named ? named : Path.Combine(dataRoot, FileName);

    /// <summary>This process's paths: its environment and TianWen's data folder.</summary>
    public static Task<MachinePaths> OfThisProcessAsync(CancellationToken cancellationToken = default)
        => ReadAsync(Environment.GetEnvironmentVariable, TianWenDataRoot.Directory.FullName, cancellationToken);

    /// <summary>Reads the settings file for <paramref name="environment"/> and <paramref name="dataRoot"/>; never throws for a
    /// file that is missing or unreadable, which <see cref="FileProblem"/> then states.</summary>
    public static async Task<MachinePaths> ReadAsync(Func<string, string?> environment, string dataRoot, CancellationToken cancellationToken = default)
    {
        var file = SettingsFileFor(environment, dataRoot);
        FileStream? opened;
        try
        {
            opened = await SharedFile.TryOpenReadAsync(file, cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new MachinePaths(environment, file, ImmutableDictionary<string, string>.Empty, $"the settings file cannot be read ({ex.Message})");
        }
        await using var stream = opened;
        if (stream is null)
        {
            return new MachinePaths(environment, file, ImmutableDictionary<string, string>.Empty, "the settings file does not exist");
        }
        try
        {
            // Python reads it as utf-8-sig; JsonDocument skips a leading byte order mark the same way.
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return new MachinePaths(environment, file, ImmutableDictionary<string, string>.Empty, "the settings file does not hold it");
            }
            var settings = ImmutableDictionary.CreateBuilder<string, string>(StringComparer.Ordinal);
            foreach (var property in doc.RootElement.EnumerateObject())
            {
                // A repeated key answers with its last value, as json.load does; a value that is no string is no folder.
                if (property.Value.ValueKind == JsonValueKind.String && property.Value.GetString() is { Length: > 0 } value)
                {
                    settings[property.Name] = value;
                }
                else
                {
                    settings.Remove(property.Name);
                }
            }
            return new MachinePaths(environment, file, settings.ToImmutable(), null);
        }
        catch (JsonException ex)
        {
            return new MachinePaths(environment, file, ImmutableDictionary<string, string>.Empty, $"the settings file cannot be read ({ex.Message})");
        }
    }

    /// <summary>The folder this machine keeps for <paramref name="key"/>, or false when neither the environment nor the file
    /// states one.</summary>
    public bool TryGet(string key, [NotNullWhen(true)] out string? value)
    {
        // The variable first, even for an underscore key, as machine_path() asks it before anything else.
        if (_environment(VariableName(key)) is { Length: > 0 } fromVariable)
        {
            value = fromVariable;
            return true;
        }
        if (!key.StartsWith('_') && _settings.TryGetValue(key, out var fromFile))
        {
            value = fromFile;
            return true;
        }
        value = null;
        return false;
    }

    /// <summary>Why <paramref name="key"/> has no value, worded as <c>machine_paths.py</c> words it: the key, the file and the
    /// variable.</summary>
    public string WhyAbsent(string key)
    {
        var why = key.StartsWith('_') ? "a key starting with an underscore is a comment" : FileProblem ?? "the settings file does not hold it";
        return $"machine_paths: no value for '{key}': {why}. Set the variable {VariableName(key)}, or put \"{key}\" in the settings file {SettingsFile} "
            + $"(the file is named by {FileVariable}, else it is {FileName} in TianWen's data folder; see machine-paths.example.json).";
    }
}
