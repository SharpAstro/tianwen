using System;
using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace TianWen.Lib.IO;

/// <summary>
/// Data files a host serves from a folder on the web, beside the app (#2161): what a build switched off in the
/// assembly (<c>TianWen.Lib.EmbeddedData.&lt;group&gt;</c>) and published as plain files instead, so a new build
/// of the code does not make a visitor download the catalogues again.
/// </summary>
/// <remarks>
/// <para>The folder says what it carries: <see cref="IndexFileName"/> lists one file name a line, and a file not
/// on it is answered null at once, without a request (a reader asks for files only some builds have). A folder
/// with no index carries nothing, which is a dev server or a build that embeds everything, and not a fault.
/// A second name on the line, after a space, is the one the file is published under: a name with the content's
/// hash in it stands for one content for good, so a host's client may keep it without ever asking again.</para>
/// <para>Everything on the index is fetched as soon as the index is read, all at once, and kept: the catalogue
/// database asks for most of it in turn, some of it twice, and one request after another would cost a round
/// trip each. A file that fails to arrive fails the reader that asks for it with an <see cref="IOException"/>
/// naming the file, a request that timed out as much as one that was refused, and the next reader asks again.</para>
/// </remarks>
public sealed class HttpDataFiles : IDataFileSource
{
    /// <summary>The list of the files a folder carries, one a line: its name, and the name it is published under where that is another.</summary>
    public const string IndexFileName = "index.txt";

    // Slash, backslash, colon, question mark, hash: what would turn a name into a path or an address of its own.
    private static readonly char[] NotInAName = [(char)47, (char)92, (char)58, (char)63, (char)35];

    private readonly HttpClient _http;
    private readonly Uri _folder;
    private readonly ConcurrentDictionary<string, Task<byte[]>> _fetches = new(StringComparer.Ordinal);
    // From a file's name to the one it is published under.
    private Task<FrozenDictionary<string, string>> _index;

    /// <param name="http">The client the files are fetched with; its lifetime is the caller's.</param>
    /// <param name="folder">The folder's address. It is taken as a folder whether or not it ends in a slash.</param>
    public HttpDataFiles(HttpClient http, Uri folder)
    {
        _http = http;
        _folder = folder.AbsoluteUri.EndsWith('/') ? folder : new Uri(folder.AbsoluteUri + "/");
        // Started here and never under a caller's token: the fetches are this source's, shared by every reader.
        _index = ReadIndexAsync();
    }

    public async ValueTask<Stream?> OpenAsync(string fileName, CancellationToken cancellationToken = default)
    {
        // A fetch that failed is not kept: the reader that asked was told, and the next one asks the web again,
        // so a dropped request does not leave a catalogue gone until the page is loaded anew.
        var index = Volatile.Read(ref _index);
        // Cancelled counts as failed: nothing here runs under a token, so a cancelled task is a request the client gave
        // up on, and a test of IsFaulted alone would keep it for good.
        if (index.IsFaulted || index.IsCanceled)
        {
            var again = ReadIndexAsync();
            index = Interlocked.CompareExchange(ref _index, again, index) == index ? again : Volatile.Read(ref _index);
        }

        if (!(await index.WaitAsync(cancellationToken)).TryGetValue(fileName, out var published))
        {
            return null;
        }

        var fetch = _fetches.GetOrAdd(fileName, FetchAsync, published);
        if (fetch.IsFaulted || fetch.IsCanceled)
        {
            var again = FetchAsync(fileName, published);
            fetch = _fetches.TryUpdate(fileName, again, fetch) ? again : _fetches.GetOrAdd(fileName, again);
        }

        return new MemoryStream(await fetch.WaitAsync(cancellationToken), writable: false);
    }

    /// <summary>
    /// Completes once the index and every file on it have been fetched, whether each arrived or failed (a failure is
    /// left for the reader that asks for the file). Lets a caller time work that reads the files without the download
    /// in the span.
    /// </summary>
    public async Task WhenFetchedAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var index = await Volatile.Read(ref _index).WaitAsync(cancellationToken);
            foreach (var name in index.Keys)
            {
                if (_fetches.TryGetValue(name, out var fetch))
                {
                    try { await fetch.WaitAsync(cancellationToken); }
                    catch (IOException) { /* the reader that asks for this file is told */ }
                }
            }
        }
        catch (IOException)
        {
            // The index did not arrive: the reader's OpenAsync asks again and says so.
        }
    }

    public Stream? OpenIfAtHand(string fileName)
        => _fetches.TryGetValue(fileName, out var fetch) && fetch is { IsCompletedSuccessfully: true, Result: var bytes }
            ? new MemoryStream(bytes, writable: false)
            : null;

    private async Task<FrozenDictionary<string, string>> ReadIndexAsync()
    {
        string text;
        try
        {
            using var response = await _http.GetAsync(new Uri(_folder, IndexFileName), HttpCompletionOption.ResponseContentRead);
            if (response.StatusCode is HttpStatusCode.NotFound)
            {
                return FrozenDictionary<string, string>.Empty;
            }

            response.EnsureSuccessStatusCode();
            text = await response.Content.ReadAsStringAsync();
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        {
            throw new IOException($"The data folder's index {new Uri(_folder, IndexFileName)} could not be read: {ex.Message}", ex);
        }

        var index = text
            .Split((char)10, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            // Names, never paths: the index is data, and a line with a separator in it would leave the folder.
            .Where(line => line.IndexOfAny(NotInAName) < 0)
            .Select(line => line.Split((char)32, 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .DistinctBy(names => names[0], StringComparer.Ordinal)
            .ToFrozenDictionary(names => names[0], names => names[^1], StringComparer.Ordinal);

        // All of it at once, while the first reader is still on its way here.
        foreach (var (name, published) in index)
        {
            _fetches.GetOrAdd(name, FetchAsync, published);
        }

        return index;
    }

    private async Task<byte[]> FetchAsync(string fileName, string published)
    {
        try
        {
            return await _http.GetByteArrayAsync(new Uri(_folder, published));
        }
        // A request timeout is not a cancellation. The client reports its timeout as a TaskCanceledException, and no
        // token of a reader's reaches this fetch, so it is the same fact as a refused request: the file was not
        // fetched. Left as it was, it would end the task cancelled, and a reader would take it for its own cancel.
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        {
            throw new IOException($"The data file {fileName} is listed in {new Uri(_folder, IndexFileName)} but could not be fetched: {ex.Message}", ex);
        }
    }
}
