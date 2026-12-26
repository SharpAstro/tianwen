using System;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using TianWen.Hosting.Api;

namespace TianWen.Hosting;

/// <summary>
/// The names a request over TCP may ask for this computer by (#2981): its <c>Host</c> is an IP address,
/// <c>localhost</c>, or this computer's name, alone or as the first label of a longer one. A page of another site that
/// resolves its own name to this computer asks with that name, and is answered 421 before any route. The port is not
/// looked at. The node's socket is not asked.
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
        if (!IsOfThisComputer(host.Host, ComputerNames))
        {
            context.Response.StatusCode = StatusCodes.Status421MisdirectedRequest;
            return Task.CompletedTask;
        }
        return next(context);
    }

    /// <summary>Whether <paramref name="host"/>, a <c>Host</c> without its port, names a computer of <paramref name="names"/>.</summary>
    internal static bool IsOfThisComputer(string host, ReadOnlySpan<string> names)
    {
        var bare = host is ['[', .., ']'] ? host[1..^1] : host;
        // TryParse reads a bare number as an IPv4 address, which no client writes: a v4 address is four of them.
        if (IPAddress.TryParse(bare, out var address)
            && (address.AddressFamily is AddressFamily.InterNetworkV6 || bare.AsSpan().Count('.') == 3))
        {
            return true;
        }
        var name = bare.TrimEnd('.');
        if (name.Equals("localhost", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        var dot = name.IndexOf('.');
        var first = dot < 0 ? name : name[..dot];
        foreach (var computer in names)
        {
            if (computer.Length > 0 && (name.Equals(computer, StringComparison.OrdinalIgnoreCase)
                || first.Equals(computer, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }
        return false;
    }
}
