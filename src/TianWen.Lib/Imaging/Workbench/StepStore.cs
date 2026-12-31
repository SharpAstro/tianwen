using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Imaging.Stacking;
using TianWen.Lib.IO;

namespace TianWen.Lib.Imaging.Workbench;

/// <summary>
/// Where a project keeps the results of its stored steps: one FITS file a step, named by the step's key
/// (docs/plans/stacking-workbench.md, "The edit list"). A step whose key is here is not run again.
/// </summary>
/// <remarks>
/// <para><b>It is a cache.</b> Everything in it can be made again from the originals and the edit lists, so losing a
/// file costs a run and nothing else.</para>
/// <para><b>It knows what it wrote.</b> <c>index.json</c> lists every result with its key. A file that is in the
/// folder and not in the index is not the store's: it is never read as a result and never removed. Limits and
/// eviction (W11) work from the index for the same reason.</para>
/// <para><b>A result appears whole or not at all.</b> A step writes into a staging folder inside the store and the
/// file is renamed into place when the step has succeeded; the index gains its entry after that. A run that ends in
/// between leaves a file the index does not name, which the next run writes over.</para>
/// <para>One runner uses an instance at a time. Two programs on one store are safe: the index is updated under its
/// folder's lock (<see cref="SharedFile.UpdateJsonAsync"/>), and two runs of one step write the same file.</para>
/// </remarks>
public sealed class StepStore
{
    /// <summary>The store's folder inside a project's folder.</summary>
    public const string FolderName = "store";

    private const string IndexFileName = "index.json";
    private const string StagingFolderName = ".staging";

    private readonly Dictionary<string, StepStoreEntry> _entries;

    // 1 once this instance has taken away what earlier runs left in the staging folder.
    private int _swept;

    private StepStore(string folder, Dictionary<string, StepStoreEntry> entries)
    {
        Folder = folder;
        _entries = entries;
    }

    /// <summary>The store's folder. It is created by the first step that writes into it.</summary>
    public string Folder { get; }

    /// <summary>The name of the file a step of this key is stored as.</summary>
    public static string FileNameOf(string key) => FileNameOf(key, ".fits");

    /// <summary>The name of the file a step of this key is stored as, where it is no image: a list of results.</summary>
    public static string FileNameOf(string key, string ending) => DigestOf(key) + ending;

    // A key without the name of its algorithm: what a file of the store is named by.
    private static string DigestOf(string key) => key[(key.IndexOf(':') + 1)..];

    /// <summary>Opens the store in <paramref name="folder"/>, reading its index. Nothing is created: a folder that is
    /// not there is a store holding nothing.</summary>
    public static async Task<StepStore> OpenAsync(string folder, CancellationToken cancellationToken = default)
    {
        var full = Path.GetFullPath(folder);
        var entries = new Dictionary<string, StepStoreEntry>(StringComparer.Ordinal);
        await using var stream = await SharedFile.TryOpenReadAsync(Path.Combine(full, IndexFileName), cancellationToken);
        if (stream is not null)
        {
            try
            {
                var index = await JsonSerializer.DeserializeAsync(stream, WorkbenchJsonContext.Default.StepStoreIndex, cancellationToken);
                foreach (var entry in EntriesOf(index))
                {
                    entries[entry.Key] = entry;
                }
            }
            catch (JsonException)
            {
                // An index that cannot be read names nothing, so the store holds nothing: every step runs again and
                // the next result written replaces the index. Costly, never wrong.
                entries.Clear();
            }
        }

        return new StepStore(full, entries);
    }

    /// <summary>The path a step of this key is stored at, whether or not it is there yet.</summary>
    public string PathOf(string key) => Path.Combine(Folder, FileNameOf(key));

    /// <summary>The folder inside the store where the project keeps the calibration masters its steps build (#2567,
    /// <see cref="OperationInput.MastersFolder"/>). Not an entry of the index: a master is checked against its own frames when taken.</summary>
    public const string MastersFolderName = "masters";

    /// <summary>Where the project in <paramref name="projectFolder"/> keeps the calibration masters its steps share.</summary>
    public static string MastersIn(string projectFolder) => Path.Combine(projectFolder, FolderName, MastersFolderName);

    /// <summary>Where the log of the run that made the step with this key is kept: what the step said while it ran, so a later look at
    /// the step reads it though the step is then only taken from the store. Not part of the result: a step without one is whole.</summary>
    public string LogPathOf(string key) => LogPathIn(Folder, key);

    /// <summary><see cref="LogPathOf"/> for the store in <paramref name="storeFolder"/>, without opening it.</summary>
    public static string LogPathIn(string storeFolder, string key) => Path.Combine(storeFolder, FileNameOf(key, ".log"));

    /// <summary>The stored result of the step with this key, or null when the store does not hold it: the index must
    /// name it, and the file and every file that belongs beside it must be there, each as long as the index says. A project copied
    /// or synced and cut off part way leaves a short file, which is no result.</summary>
    public string? Find(string key)
    {
        if (!_entries.TryGetValue(key, out var entry))
        {
            return null;
        }

        var path = Path.Combine(Folder, entry.File);
        if (!IsWhole(path, entry.Bytes))
        {
            return null;
        }

        var companions = CompanionsOf(entry);
        for (var i = 0; i < companions.Length; i++)
        {
            // An entry written before the companions' sizes were kept names none of them.
            if (!IsWhole(Path.Combine(Folder, companions[i]), entry.CompanionBytes.IsDefault || i >= entry.CompanionBytes.Length ? 0 : entry.CompanionBytes[i]))
            {
                return null;
            }
        }

        return path;
    }

    /// <summary>
    /// Copies the stored result of the step with this key to <paramref name="path"/>, with the files that belong beside it (a master's maps,
    /// its manifest), each named after the copy as it is named after the result here (<see cref="IntegrationFitsWriter.SidecarBaseOf"/>): what
    /// finds a map beside a master finds it beside the copy. What an earlier file left beside that path goes first, since it describes that file:
    /// its maps, and its manifest, which a comet stack following the copy would have followed. A copy named <c>.gz</c> is gzipped, as every
    /// reader takes a file of that name to be.
    /// </summary>
    /// <returns>False, with nothing written, when the store does not hold the result.</returns>
    /// <exception cref="IOException">The copy cannot be written, or what an earlier file left beside its path cannot be removed.</exception>
    public bool TryCopy(string key, string path)
    {
        if (Find(key) is not { } stored || !_entries.TryGetValue(key, out var entry))
        {
            return false;
        }

        if (IntegrationFitsWriter.RemoveCanvasMapSidecars(path) is [var held, ..])
        {
            throw new IOException($"{held} describes the file that was there before, and it cannot be removed");
        }

        var badPixels = IntegrationFitsWriter.BadPixelPathFor(path);
        foreach (var stale in (ReadOnlySpan<string>)[IntegrationFitsWriter.CompressedPathFor(badPixels), badPixels, StackManifest.PathFor(path)])
        {
            File.Delete(stale);
        }

        if (Image.IsGzipped(path))
        {
            using var source = new FileStream(stored, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);
            using var target = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read, 1 << 16);
            using var gzip = new GzipInPieces(target, CompressionLevel.Optimal);
            source.CopyTo(gzip);
        }
        else
        {
            File.Copy(stored, path, overwrite: true);
        }

        var stem = IntegrationFitsWriter.SidecarBaseOf(entry.File);
        var copied = IntegrationFitsWriter.SidecarBaseOf(path);
        foreach (var companion in CompanionsOf(entry))
        {
            if (companion.StartsWith(stem, StringComparison.Ordinal))
            {
                File.Copy(Path.Combine(Folder, companion), copied + companion[stem.Length..], overwrite: true);
            }
        }

        return true;
    }

    // Whether the file is there and as long as it was when it was written; 0 where that was not kept.
    private static bool IsWhole(string path, long bytes) => new FileInfo(path) is { Exists: true } file && (bytes <= 0 || file.Length == bytes);

    /// <summary>True when the step with this key is in the index and says it left out its result of this name: a step
    /// that may leave one out, and did. False for a result it gave, and for a step the index does not name.</summary>
    public bool LeftOut(string key, string result)
        => _entries.TryGetValue(key, out var entry) && !entry.LeftOut.IsDefault && entry.LeftOut.Contains(result, StringComparer.Ordinal);

    private static ImmutableArray<string> CompanionsOf(StepStoreEntry entry) => entry.Companions.IsDefault ? [] : entry.Companions;

    /// <summary>A place inside the store for the step with this key to write its result, taken into the store by
    /// <see cref="CommitAsync"/> and removed when disposed.</summary>
    public StepStaging Stage(string key) => Stage(key, ".fits");

    /// <summary>As <see cref="Stage(string)"/>, for a result that is no image: its file ends as
    /// <paramref name="ending"/> says.</summary>
    public StepStaging Stage(string key, string ending)
    {
        var folder = NewStagingFolder();
        return new StepStaging(key, folder, Path.Combine(folder.Path, FileNameOf(key, ending)));
    }

    /// <summary>A folder inside the store for a run to write into whatever its verb writes, removed when disposed.
    /// What the run names of it is taken into the store by <see cref="AdoptAsync"/>.</summary>
    public StepWork Work() => new(NewStagingFolder());

    // A folder for one step to write into. The first one of an instance also takes away what earlier runs left: a run that was ended (a crash, a
    // power cut, the program closed) could not tidy up after itself, and what a stack had in its folder by then is gigabytes.
    private StagingFolder NewStagingFolder()
    {
        var staging = Path.Combine(Folder, StagingFolderName);
        var folder = StagingFolder.Create(staging);
        if (Interlocked.Exchange(ref _swept, 1) == 0)
        {
            StagingFolder.TakeAwayAbandoned(staging, Directory.GetLastWriteTimeUtc(folder.Path));
        }

        return folder;
    }

    /// <summary>
    /// Takes a file a run wrote into the store under <paramref name="key"/>, with the files that belong beside it,
    /// and names them all in the index. Each companion keeps its ending and takes the result's name in the store, so
    /// what finds a sidecar beside a master finds it beside the stored one.
    /// </summary>
    /// <returns>The stored file.</returns>
    /// <exception cref="ArgumentException">A companion is not named as the file is without its ending
    /// (<c>master_x.coverage.fits</c> beside <c>master_x.fits</c>), which is how a master's sidecars are named.</exception>
    public async Task<string> AdoptAsync(string key, string file, IReadOnlyList<string> companions, string operationId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(companions);
        // The file's name without its ending, as a master's sidecars are named after it: a group whose name holds a
        // dot (an exposure of 0.5 s) keeps what belongs beside it.
        var name = Path.GetFileName(file);
        var stem = Path.GetFileNameWithoutExtension(name);
        var digest = DigestOf(key);
        Directory.CreateDirectory(Folder);
        var beside = ImmutableArray.CreateBuilder<string>(companions.Count);
        var bytes = ImmutableArray.CreateBuilder<long>(companions.Count);
        foreach (var companion in companions)
        {
            var companionName = Path.GetFileName(companion);
            if (!companionName.StartsWith(stem + ".", StringComparison.Ordinal))
            {
                throw new ArgumentException($"'{companionName}' is not named as '{name}' is, so it cannot be found beside it", nameof(companions));
            }

            var stored = digest + companionName[stem.Length..];
            File.Move(companion, Path.Combine(Folder, stored), overwrite: true);
            beside.Add(stored);
            bytes.Add(new FileInfo(Path.Combine(Folder, stored)).Length);
        }

        // The result itself last: until it is there, nothing reads what is beside it.
        var storedName = digest + name[stem.Length..];
        var storedFile = Path.Combine(Folder, storedName);
        File.Move(file, storedFile, overwrite: true);
        var entry = new StepStoreEntry
        {
            Key = key, Operation = operationId, File = storedName, Bytes = new FileInfo(storedFile).Length,
            Companions = beside.ToImmutable(), CompanionBytes = bytes.ToImmutable(),
        };
        await SharedFile.UpdateJsonAsync(
            Path.Combine(Folder, IndexFileName),
            WorkbenchJsonContext.Default.StepStoreIndex,
            current => With(current, entry),
            logger: null,
            cancellationToken);
        _entries[entry.Key] = entry;
        return storedFile;
    }

    /// <summary>Takes a staged result into the store, with the maps the step wrote beside it
    /// (<see cref="OperationOutput.WriteWithCounts"/>, a crop's own), and names it in the index.</summary>
    /// <returns>The stored file.</returns>
    public Task<string> CommitAsync(StepStaging staging, string operationId, CancellationToken cancellationToken = default)
        => CommitAsync(staging, operationId, [], cancellationToken);

    /// <summary>Takes a step's staged main result into the store and names it in the index, with the results the step
    /// may leave out and did (<see cref="StepStoreEntry.LeftOut"/>).</summary>
    /// <returns>The stored file.</returns>
    public async Task<string> CommitAsync(StepStaging staging, string operationId, ImmutableArray<string> leftOut, CancellationToken cancellationToken = default)
    {
        // Named as it was staged: an image, or a result that is none (a list of a step's results).
        var file = Path.GetFileName(staging.Path);
        var stored = Path.Combine(Folder, file);
        var beside = ImmutableArray.CreateBuilder<string>();
        var bytes = ImmutableArray.CreateBuilder<long>();
        foreach (var map in IntegrationFitsWriter.ExistingSidecarsOf(staging.Path))
        {
            var companion = Path.GetFileName(map);
            File.Move(map, Path.Combine(Folder, companion), overwrite: true);
            beside.Add(companion);
            bytes.Add(new FileInfo(Path.Combine(Folder, companion)).Length);
        }

        // The result itself last: until it is there, nothing reads what is beside it.
        File.Move(staging.Path, stored, overwrite: true);

        var entry = new StepStoreEntry
        {
            Key = staging.Key, Operation = operationId, File = file, Bytes = new FileInfo(stored).Length, LeftOut = leftOut.IsDefault ? [] : leftOut,
            Companions = beside.ToImmutable(), CompanionBytes = bytes.ToImmutable(),
        };
        await SharedFile.UpdateJsonAsync(
            Path.Combine(Folder, IndexFileName),
            WorkbenchJsonContext.Default.StepStoreIndex,
            current => With(current, entry),
            logger: null,
            cancellationToken);
        _entries[entry.Key] = entry;
        return stored;
    }

    // An index's entries; none for no index, and for one whose list was written as null.
    private static ImmutableArray<StepStoreEntry> EntriesOf(StepStoreIndex? index)
        => index is null || index.Entries.IsDefault ? [] : index.Entries;

    // The index with this entry in it, in place of an earlier one of the same key.
    private static StepStoreIndex With(StepStoreIndex? current, StepStoreEntry entry)
    {
        var entries = ImmutableArray.CreateBuilder<StepStoreEntry>();
        foreach (var existing in EntriesOf(current))
        {
            if (!string.Equals(existing.Key, entry.Key, StringComparison.Ordinal))
            {
                entries.Add(existing);
            }
        }

        entries.Add(entry);
        return new StepStoreIndex { Entries = entries.ToImmutable() };
    }
}

/// <summary>
/// One folder of the store's staging, and the lock that says a run still works in it: an empty file beside it, held open for as long as this lives. A
/// program that ends, however it ends, lets go of the file, so a later run can tell what a dead run left from what a live one is writing.
/// </summary>
internal sealed class StagingFolder : IDisposable
{
    private const string LockEnding = ".lock";

    // How long a folder with no lock beside it is left alone. A program from before the locks may still be working in one, and no step
    // goes this long without writing a file.
    private static readonly TimeSpan UnlockedKeptFor = TimeSpan.FromDays(2);

    private readonly FileStream _lock;

    private StagingFolder(string path, FileStream held)
    {
        Path = path;
        _lock = held;
    }

    /// <summary>The folder.</summary>
    public string Path { get; }

    /// <summary>A new folder in <paramref name="staging"/>, which is made where it is not there.</summary>
    public static StagingFolder Create(string staging)
    {
        Directory.CreateDirectory(staging);
        var path = System.IO.Path.Combine(staging, Guid.NewGuid().ToString("N"));
        // The lock first: a folder is never there without it, so no other run takes a new one for a dead run's.
        var held = new FileStream(path + LockEnding, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            Directory.CreateDirectory(path);
        }
        catch
        {
            Release(held);
            throw;
        }

        return new StagingFolder(path, held);
    }

    /// <summary>
    /// Takes away every folder of <paramref name="staging"/> no run works in: one whose lock nobody holds, and one with no lock that has not been
    /// written to for days. Never a reason for a step to fail: what cannot be taken away now is looked at again by a later run.
    /// </summary>
    /// <param name="staging">The store's staging folder.</param>
    /// <param name="now">The time as the file system there has it: that of a folder just made in it.</param>
    public static void TakeAwayAbandoned(string staging, DateTime now)
    {
        List<FileEntry> listing;
        try
        {
            listing = [.. FileEnumeration.EnumerateEntries(staging)];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return;
        }

        TakeAwayAbandoned(listing, now);
    }

    /// <summary>
    /// <see cref="TakeAwayAbandoned(string, DateTime)"/> over a listing of the staging folder, in whatever order the file system gave it: NTFS
    /// names a folder before its lock, ext4 may name the lock first, and the folder is then gone with it by the time its own turn comes.
    /// </summary>
    internal static void TakeAwayAbandoned(IReadOnlyList<FileEntry> listing, DateTime now)
    {
        foreach (var entry in listing)
        {
            try
            {
                TakeAwayIfAbandoned(entry, now);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Another run is tidying up too, or a file is held by another program. The next entry is looked at all the same.
            }
        }
    }

    private static void TakeAwayIfAbandoned(FileEntry entry, DateTime now)
    {
        var isLock = entry.Name.EndsWith(LockEnding, StringComparison.Ordinal);
        if (isLock == entry.IsDirectory)
        {
            // Nothing this store wrote.
            return;
        }

        var folder = isLock ? entry.Path[..^LockEnding.Length] : entry.Path;
        var held = folder + LockEnding;
        var abandoned = isLock
            ? IsLetGo(held)
            : !File.Exists(held) && Directory.Exists(folder) && now - LastWritten(folder) > UnlockedKeptFor;
        if (!abandoned)
        {
            return;
        }

        TryDelete(folder);
        // The lock last, and only with its folder gone: a folder that could not be removed keeps the sign that nobody works in it.
        if (isLock && !Directory.Exists(folder))
        {
            File.Delete(held);
        }
    }

    // True when the lock is there and nobody holds it.
    private static bool IsLetGo(string path)
    {
        try
        {
            using var opened = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    // The newest write in the folder or to it.
    private static DateTime LastWritten(string folder)
    {
        var newest = Directory.GetLastWriteTimeUtc(folder);
        foreach (var file in FileEnumeration.EnumerateFileStamps(folder, [string.Empty], recursive: true))
        {
            newest = file.LastWriteTimeUtc > newest ? file.LastWriteTimeUtc : newest;
        }

        return newest;
    }

    private static void TryDelete(string folder)
    {
        try
        {
            Directory.Delete(folder, recursive: true);
        }
        catch (DirectoryNotFoundException)
        {
            // Gone already.
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Another program holds something in it. What is left is a folder the store's index does not name, so
            // it is never read as a result; a run that failed for another reason must not fail again on tidying up.
        }
    }

    // Lets go of a lock and removes its file.
    private static void Release(FileStream held)
    {
        var path = held.Name;
        held.Dispose();
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // An empty file nobody holds: a later run removes it.
        }
    }

    /// <summary>Removes the folder and its lock. Where the folder cannot be removed now, its lock stays, let go, and a later run removes both.</summary>
    public void Dispose()
    {
        TryDelete(Path);
        if (Directory.Exists(Path))
        {
            _lock.Dispose();
        }
        else
        {
            Release(_lock);
        }
    }
}

/// <summary>A folder a run writes into on its way into the store (<see cref="StepStore.Work"/>).</summary>
public sealed class StepWork : IDisposable
{
    private readonly StagingFolder _staging;

    internal StepWork(StagingFolder staging) => _staging = staging;

    /// <summary>The folder the operation writes into.</summary>
    public string Folder => _staging.Path;

    /// <summary>Removes the folder, with whatever the run wrote that the store did not take.</summary>
    public void Dispose() => _staging.Dispose();
}

/// <summary>
/// The list a step whose results are named by its run keeps under its own key: the names, in the order the run gave
/// them. With it a status knows what such a step gave without running it, and whether all of it is still there.
/// </summary>
public static class StepResultsList
{
    /// <summary>How the list's file ends in the store.</summary>
    public const string Ending = ".results.json";

    /// <summary>Writes the list to <paramref name="path"/>.</summary>
    public static async Task WriteAsync(string path, ImmutableArray<string> names, CancellationToken cancellationToken = default)
    {
        await using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        await JsonSerializer.SerializeAsync(stream, new StepResultsFile { Results = names }, WorkbenchJsonContext.Default.StepResultsFile, cancellationToken);
    }

    /// <summary>The names in the list at <paramref name="path"/>; false when it is not there or cannot be read, which
    /// is a step that has to run again.</summary>
    public static bool TryRead(string path, out ImmutableArray<string> names)
    {
        names = [];
        try
        {
            if (JsonSerializer.Deserialize(File.ReadAllBytes(path), WorkbenchJsonContext.Default.StepResultsFile) is not { } read)
            {
                return false;
            }

            names = read.Results.IsDefault ? [] : read.Results;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
    }
}

/// <summary>A step's result on its way into the store (<see cref="StepStore.Stage"/>).</summary>
public sealed class StepStaging : IDisposable
{
    private readonly StagingFolder _staging;

    internal StepStaging(string key, StagingFolder staging, string path)
    {
        Key = key;
        _staging = staging;
        Path = path;
    }

    /// <summary>The step's key.</summary>
    public string Key { get; }

    /// <summary>The file the operation writes.</summary>
    public string Path { get; }

    /// <summary>Removes the staging folder, with a result that was not taken into the store.</summary>
    public void Dispose() => _staging.Dispose();
}
