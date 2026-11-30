using System.IO;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Devices;
using TianWen.Lib.Imaging.Workbench;

namespace TianWen.UI.Abstractions;

/// <summary>
/// The log level the person last chose in the Workbench (Normal or Detailed): one small file, <c>Workbench/log-level.json</c>, written
/// atomically as every AppData file is. A missing or unreadable file reads as Normal.
/// </summary>
public static class WorkbenchLogLevelSettings
{
    /// <summary>What a person with no saved choice sees: one line a stage.</summary>
    public const StepLogLevel Default = StepLogLevel.Normal;

    public static string PathFor(IExternal external) => Path.Combine(external.AppDataFolder.FullName, "Workbench", "log-level.json");

    public static async Task<StepLogLevel> LoadAsync(IExternal external, CancellationToken cancellationToken, Microsoft.Extensions.Logging.ILogger? logger = null)
        => await external.TryReadJsonAsync(PathFor(external), WorkbenchLogLevelJsonContext.Default.WorkbenchLogLevelDto, logger, cancellationToken) is { } saved
            && System.Enum.IsDefined(saved.Level)
            ? saved.Level
            : Default;

    public static Task SaveAsync(IExternal external, StepLogLevel level, CancellationToken cancellationToken)
        => external.AtomicWriteJsonAsync(PathFor(external), new WorkbenchLogLevelDto(level), WorkbenchLogLevelJsonContext.Default.WorkbenchLogLevelDto, cancellationToken);
}

/// <summary>The saved file.</summary>
public sealed record WorkbenchLogLevelDto(StepLogLevel Level);

[JsonSerializable(typeof(WorkbenchLogLevelDto))]
internal partial class WorkbenchLogLevelJsonContext : JsonSerializerContext;
