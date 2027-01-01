using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Connections;
using TianWen.Lib.Imaging;
using TianWen.Lib.IO;

namespace TianWen.Lib.Devices;

public interface IExternal
{
    /// <summary>
    /// Folder root where app data (logs, planner state, session config) is stored.
    /// Typically <c>%LOCALAPPDATA%/TianWen</c>.
    /// </summary>
    DirectoryInfo AppDataFolder { get; }

    /// <summary>
    /// Default folder where captured FITS images are stored.
    /// Defaults to <c>Pictures/TianWen</c>, or <c>Images</c> under the data root when <c>TIANWEN_DATA_ROOT</c> overrides it
    /// (a test's or a scratch node's, which touches none of the user's data). Can be overridden per session.
    /// </summary>
    DirectoryInfo ImageOutputFolder { get; }

    /// <summary>
    /// Folder where profiles are stored
    /// </summary>
    DirectoryInfo ProfileFolder { get; }

    /// <summary>
    /// Whether what is written under <see cref="AppDataFolder"/> is still there for the next run. False in a browser
    /// tab, whose file system is memory and gone at the next load: a cache that only a later run would read is then
    /// neither written nor looked for.
    /// </summary>
    bool AppDataIsKept => true;

    /// <summary>
    /// Atomically writes to a file by writing to a temporary file first, then renaming.
    /// Prevents data loss if the process is interrupted (e.g. Ctrl+C) during write, and holds when another
    /// process writes or reads the same file (<see cref="SharedFile"/>).
    /// </summary>
    public Task AtomicWriteAsync(string filePath, Func<Stream, CancellationToken, Task> writeAction, CancellationToken ct = default)
        => SharedFile.WriteAsync(filePath, writeAction, ct);

    /// <summary>
    /// Atomically writes a JSON-serializable value to a file using source-generated serialization.
    /// </summary>
    public Task AtomicWriteJsonAsync<T>(string filePath, T value, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> jsonTypeInfo, CancellationToken ct = default)
        => AtomicWriteAsync(filePath, (stream, token) =>
            System.Text.Json.JsonSerializer.SerializeAsync(stream, value, jsonTypeInfo, token), ct);

    /// <summary>
    /// Reads and deserializes a JSON file using source-generated serialization.
    /// Returns <c>null</c> if the file does not exist or deserialization fails.
    /// </summary>
    public async Task<T?> TryReadJsonAsync<T>(string filePath, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> jsonTypeInfo, ILogger? logger = null, CancellationToken ct = default) where T : class
    {
        try
        {
            await using var stream = await SharedFile.TryOpenReadAsync(filePath, ct);
            return stream is null ? null : await System.Text.Json.JsonSerializer.DeserializeAsync(stream, jsonTypeInfo, ct);
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "Failed to read JSON from {FilePath}", filePath);
            return null;
        }
    }

    /// <summary>
    /// Reads a JSON file, lets <paramref name="update"/> derive the next version from it (null when there is
    /// none, or it cannot be read), and writes that, holding the file's lock across all three so no other
    /// process writes in between. For a file every writer ADDS to; a document one writer owns whole is an
    /// <see cref="AtomicWriteJsonAsync"/>.
    /// </summary>
    public Task UpdateJsonAsync<T>(string filePath, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> jsonTypeInfo, Func<T?, T> update, ILogger? logger = null, CancellationToken ct = default) where T : class
        => SharedFile.UpdateJsonAsync(filePath, jsonTypeInfo, update, logger, ct);

    /// <summary>
    /// Creates or returns a sub folder under the <see cref="AppDataFolder"/>.
    /// </summary>
    /// <returns></returns>
    public DirectoryInfo CreateSubDirectoryInAppDataFolder(params string[] subFolders)
    {
        if (subFolders.Length is 0)
        {
            throw new ArgumentException("At least one subfolder should be specified", nameof(subFolders));
        }

        if (subFolders.Any(string.IsNullOrWhiteSpace))
        {
            throw new ArgumentException("No subfolder path segment should be empty", nameof(subFolders));
        }

        var subFolderPath = Path.Combine([.. subFolders.Select(GetSafeFileName)]);

        return Directory.CreateDirectory(Path.Combine(AppDataFolder.FullName, subFolderPath));
    }

    public string GetSafeFileName(string name)
    {
        const char ReplacementChar = '_';

        if (name.Trim() == "..")
        {
            return new string(ReplacementChar, 2);
        }

        char[] invalids = Path.GetInvalidFileNameChars();
        return new string([.. name.Select(c => invalids.Contains(c) ? ReplacementChar : c)]);
    }

    /// <summary>
    /// Lead margin for adaptive camera image-ready polling (see
    /// <see cref="CameraDriverExtensions.WaitForImageReadyAsync"/>): how far before the
    /// predicted exposure end to switch from one long sleep through the dead time to
    /// active polling (which then tightens to a 10ms then 1ms cadence). Default is 50ms.
    /// Override for testing or low-latency hardware.
    /// </summary>
    TimeSpan ImageReadyPollInterval => TimeSpan.FromMilliseconds(50);

    /// <summary>
    /// Writes <paramref name="image"/> to <paramref name="fileName"/> as FITS without holding the caller: the whole write,
    /// which is as much converting samples as it is disk, runs on a thread pool thread. FITS.Lib itself writes
    /// synchronously, and an asynchronous stream under it would free that thread only while the disk is busy (#548).
    /// </summary>
    /// <param name="image">The frame to write. The caller keeps it until the returned task has ended.</param>
    /// <param name="fileName">The file's full path.</param>
    ValueTask WriteFitsFileAsync(Image image, string fileName);

    /// <summary>
    /// Acquires a lock for serial port enumeration.
    /// </summary>
    /// <param name="cancellationToken"></param>
    /// <returns></returns>
    ValueTask<ResourceLock> WaitForSerialPortEnumerationAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Returns all available serial ports on the system, prefixed with serial: <see cref="ISerialConnection.SerialProto"/>.
    /// Assumes that <see cref="WaitForSerialPortEnumerationAsync(CancellationToken)"/> has been called.
    /// </summary>
    /// <param name="resourceLock">the resource lock obtained from <see cref="WaitForSerialPortEnumerationAsync(CancellationToken)"/></param>
    /// <returns>list of available serial devices, or empty.</returns>
    IReadOnlyList<string> EnumerateAvailableSerialPorts(ResourceLock resourceLock);

    /// <summary>
    /// Why a discovery should not probe <paramref name="port"/> (one <see cref="EnumerateAvailableSerialPorts"/> listed), or
    /// null when it should: a port whose far end can never be an instrument (<see cref="Discovery.SerialProbeExclusion"/>).
    /// </summary>
    string? ReasonNotToProbeSerialPort(string port) => null;

    /// <summary>
    /// <paramref name="port"/>'s own identity (one <see cref="EnumerateAvailableSerialPorts"/> listed) as that enumeration
    /// found it, or null where the host has no serial ports or the port was not listed (#1090).
    /// </summary>
    Discovery.SerialPortIdentity? SerialPortIdentityOf(string port) => null;

    /// <summary>
    /// Every serial port there is now, the ones in use included, each with its own identity, read afresh from the OS. It opens no
    /// port and needs no enumeration lock, so a connect can ask where its device is while a discovery runs (#784). Empty where the
    /// host has no serial ports.
    /// </summary>
    IReadOnlyList<Discovery.ListedSerialPort> ListSerialPorts() => [];

    /// <summary>
    /// Whether a connection this process opened holds <paramref name="port"/>: a connected driver's port, which
    /// <see cref="EnumerateAvailableSerialPorts"/> leaves out so no discovery disturbs it. Unlike a port that is gone.
    /// </summary>
    bool IsSerialPortInUse(string port) => false;

    /// <summary>
    /// Opens a serial-style connection (RS-232 / USB-to-serial) asynchronously. The
    /// underlying BCL <c>SerialPort.Open</c> is synchronous and does not yield, so
    /// implementations typically offload the open onto the thread pool via
    /// <see cref="Task.Run(Func{ISerialConnection})"/>. Callers should always await
    /// so that cancellation is respected and no driver thread is blocked during the
    /// ~10–100 ms port open.
    /// </summary>
    ValueTask<ISerialConnection> OpenSerialDeviceAsync(string address, int baud, Encoding encoding, bool assertControlLines = false, CancellationToken cancellationToken = default);

    IPEndPoint DefaultGuiderAddress => new IPEndPoint(IPAddress.Loopback, 4400);

    /// <summary>
    /// Connect to an external dedicated guider software at <paramref name="address"/>, using <paramref name="protocol"/> asynchronously.
    /// </summary>
    /// <param name="address"></param>
    /// <param name="protocol"></param>
    /// <returns></returns>
    Task<IUtf8TextBasedConnection> ConnectGuiderAsync(EndPoint address, CommunicationProtocol protocol = CommunicationProtocol.JsonRPC, CancellationToken cancellationToken = default);

    /// <summary>
    /// Software creator string for FITS SWCREATE header. Includes app name and version.
    /// Override in host applications (CLI, UI) to include the host app name.
    /// </summary>
    string SWCreator
    {
        get
        {
            var asm = typeof(IExternal).Assembly;
            var version = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                ?? asm.GetName().Version?.ToString(3)
                ?? "unknown";
            return $"{SharedStaticData.AppName} {version}";
        }
    }
}
