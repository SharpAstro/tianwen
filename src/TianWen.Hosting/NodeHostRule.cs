using System;
using System.Collections.Immutable;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using TianWen.Hosting.Api;
using TianWen.Lib.Connections;

namespace TianWen.Hosting;

/// <summary>
/// The names a request over TCP may ask for this computer by, and whom a browser may name as asking (#2981). Its
/// <c>Host</c> is an IP address, <c>localhost</c>, or this computer's name, alone or as the first label of a longer one
/// whose rest is a DNS suffix of this computer or of a home network; any other is a 421. A request with an <c>Origin</c>
/// is let through only when that origin is of the network (<see cref="IsOfTheNetwork"/>); any other is a 403. Both are
/// answered before any route, the event sockets included. The ports are not looked at. The node's socket is not asked.
/// </summary>
internal static class NodeHostRule
{
    // The names of this computer. Read once: a rename is picked up at the node's next start.
    private static readonly string[] ComputerNames = [Environment.MachineName, Dns.GetHostName()];

    public static Task ApplyAsync(HttpContext context, RequestDelegate next)
    {
        if (NodeEndpoints.CameOverTheSocket(context))
        {
            return next(context);
        }
        var host = context.Request.Host;
        if (!host.HasValue)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return Task.CompletedTask;
        }
        if (!IsOfThisComputer(host.Host, ComputerNames, default) && !IsOfThisComputer(host.Host, ComputerNames, ThisComputerName.Suffixes()))
        {
            context.Response.StatusCode = StatusCodes.Status421MisdirectedRequest;
            return Task.CompletedTask;
        }
        if (context.Request.Headers.TryGetValue("Origin", out var origin) && !IsOfTheNetwork(context, origin.ToString()))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return Task.CompletedTask;
        }
        return next(context);
    }

    /// <summary>
    /// Whether a request is a browser's from a page not said to be of this computer's network: a <c>Referer</c> that is not
    /// of it, <c>Sec-Fetch-Site: cross-site</c>, or a browser's <c>User-Agent</c> (it begins with <c>Mozilla/</c>) with
    /// neither an <c>Origin</c> nor a <c>Referer</c> (#2995; an <c>Origin</c> outside the network is a 403 before this).
    /// Such a command is not an allowed application's (<see cref="NodeAccessGate"/>).
    /// </summary>
    internal static bool ComesFromAPageOutside(HttpContext context) =>
        string.Equals(context.Request.Headers["Sec-Fetch-Site"].ToString(), "cross-site", StringComparison.OrdinalIgnoreCase)
        || context.Request.Headers.TryGetValue("Referer", out var referer) && !IsOfTheNetwork(context, referer.ToString())
        || context.Request.Headers.UserAgent.ToString().StartsWith("Mozilla/", StringComparison.Ordinal)
            && !context.Request.Headers.ContainsKey("Origin") && !context.Request.Headers.ContainsKey("Referer");

    private static bool IsOfTheNetwork(HttpContext context, string url) =>
        IsOfTheNetwork(url, context.Request.Host.Host, default) || IsOfTheNetwork(url, context.Request.Host.Host, ThisComputerName.Suffixes());

    /// <summary>
    /// Whether the host of <paramref name="url"/>, an <c>Origin</c> or a <c>Referer</c>, is of the network: the request's
    /// own <paramref name="requestHost"/>, <c>localhost</c>, a loopback or private address, a name of one label, or a name
    /// under one of <paramref name="suffixes"/> or a home network's. <c>null</c>, or what is no URL, is not.
    /// </summary>
    internal static bool IsOfTheNetwork(string url, string requestHost, ImmutableArray<string> suffixes)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.DnsSafeHost.TrimEnd('.') is not { Length: > 0 } name)
        {
            return false;
        }
        if (name.Equals(Bare(requestHost), StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        if (IPAddress.TryParse(name, out var address))
        {
            return IsPrivate(address);
        }
        if (!name.Contains('.', StringComparison.Ordinal))
        {
            return true;
        }
        foreach (var suffix in ThisComputerName.WithHome(suffixes))
        {
            if (name.EndsWith($".{suffix}", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Whether <paramref name="host"/>, a <c>Host</c> without its port, names a computer of <paramref name="names"/>, its
    /// longer names being one of them under one of <paramref name="suffixes"/> or a home network's.
    /// </summary>
    internal static bool IsOfThisComputer(string host, ReadOnlySpan<string> names, ImmutableArray<string> suffixes)
    {
        var bare = Bare(host);
        // TryParse reads a bare number as an IPv4 address, which no client writes: a v4 address is four of them.
        if (IPAddress.TryParse(bare, out var address)
            && (address.AddressFamily is AddressFamily.InterNetworkV6 || bare.AsSpan().Count('.') == 3))
        {
            return true;
        }
        if (bare.Equals("localhost", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        return ThisComputerName.IsNamed(bare, names, suffixes);
    }

    /// <summary>A host without its brackets and without the dot that ends a full name.</summary>
    private static string Bare(string host) => (host is ['[', .., ']'] ? host[1..^1] : host).TrimEnd('.');

    private static bool IsPrivate(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }
        if (IPAddress.IsLoopback(address))
        {
            return true;
        }
        var bytes = address.GetAddressBytes();
        return address.AddressFamily is AddressFamily.InterNetworkV6
            ? (bytes[0] & 0xFE) == 0xFC || address.IsIPv6LinkLocal
            : bytes[0] == 10
                || bytes[0] == 172 && (bytes[1] & 0xF0) == 16
                || bytes[0] == 192 && bytes[1] == 168
                || bytes[0] == 169 && bytes[1] == 254
                || bytes[0] == 100 && (bytes[1] & 0xC0) == 64;
    }
}
