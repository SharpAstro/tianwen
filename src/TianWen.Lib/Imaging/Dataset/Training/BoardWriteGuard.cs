using System;
using System.Net;

namespace TianWen.Lib.Imaging.Dataset.Training;

/// <summary>
/// Whether a request that WRITES (a verdict on a truth) to the training board may be believed. The board is read from other
/// machines under <c>--lan</c> and written only by a page of itself on its own machine, so a page of another site cannot
/// mark a tile (the JSON body a form cannot send is the other half). <see cref="BoardHostGuard"/> is the read side.
/// </summary>
public static class BoardWriteGuard
{
    /// <summary>
    /// True when the request comes from a loopback address (an IPv4-mapped one counts), the browser's <c>Sec-Fetch-Site</c>
    /// (when it sends one) says <c>same-origin</c> or <c>none</c>, and its <c>Origin</c> (when it sends one) has the very
    /// authority (host and port) of the <c>Host</c> header it was sent to.
    /// </summary>
    public static bool Allows(IPAddress? remote, string? secFetchSite, string? origin, string? host)
    {
        if (remote is null)
        {
            return false;
        }
        if (remote.IsIPv4MappedToIPv6)
        {
            remote = remote.MapToIPv4();
        }
        if (!IPAddress.IsLoopback(remote))
        {
            return false;
        }
        if (!string.IsNullOrEmpty(secFetchSite) && secFetchSite is not ("same-origin" or "none"))
        {
            return false;
        }
        return string.IsNullOrEmpty(origin)
            || (!string.IsNullOrEmpty(host) && Uri.TryCreate(origin, UriKind.Absolute, out var page)
                && string.Equals(page.Authority, host, StringComparison.OrdinalIgnoreCase));
    }
}
