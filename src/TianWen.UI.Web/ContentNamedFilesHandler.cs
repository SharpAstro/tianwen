using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Components.WebAssembly.Http;

namespace TianWen.UI.Web;

/// <summary>
/// Tells the browser which kept copy of a data file it may use: one named by its content's hash, whatever its age, and of anything
/// else (the index that names them) only the one the server still has.
/// </summary>
/// <remarks>
/// GitHub Pages says ten minutes of every file and sends no header of ours. Past them the browser asked about each file again, and
/// was sent about half of them anew although none had changed: the host keeps a deploy on two sets of servers, and the ETag of an
/// unchanged file differs between them (docs/plans/web-showcase.md, "What a returning visitor waits for").
/// </remarks>
internal sealed partial class ContentNamedFilesHandler() : DelegatingHandler(new HttpClientHandler())
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.RequestUri is not { } uri || !ContentName.IsMatch(uri.AbsolutePath))
        {
            request.SetBrowserRequestCache(BrowserRequestCache.NoCache);
            return await base.SendAsync(request, cancellationToken);
        }

        request.SetBrowserRequestCache(BrowserRequestCache.ForceCache);
        var response = await base.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            // A refusal is kept like any answer (a 404 while a deploy was on its way), and would otherwise be taken for good:
            // asked again past the cache, as index.html asks for a boot file.
            response.Dispose();
            request.SetBrowserRequestCache(BrowserRequestCache.Reload);
            response = await base.SendAsync(request, cancellationToken);
        }

        return response;
    }

    // As StageSkyDataFiles names them (TianWen.UI.Web.csproj): NGC.gs.3f9ac2d1ab.gz.
    [GeneratedRegex(@"\.[0-9a-f]{10}\.[a-z]+$")]
    private static partial Regex ContentName { get; }
}
