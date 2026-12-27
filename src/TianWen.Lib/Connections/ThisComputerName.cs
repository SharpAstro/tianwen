using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Linq;
using System.Net.NetworkInformation;
using System.Threading;

namespace TianWen.Lib.Connections;

/// <summary>
/// The names this computer goes by: its own, alone or as the first label of a longer one whose rest is a DNS suffix of this
/// computer or of a home network. One rule for whoever asks whether a name is this machine's.
/// </summary>
public static class ThisComputerName
{
    // The suffixes a home network gives its computers, whatever the computer's own settings say.
    private static readonly string[] HomeSuffixes = ["local", "localdomain", "lan", "home", "home.arpa", "internal"];

    // A computer changes networks, so its suffixes are read when one is needed and kept this long.
    private static readonly TimeSpan SuffixesKept = TimeSpan.FromSeconds(10);
    private static SuffixReading? _suffixes;

    private sealed record SuffixReading(ImmutableArray<string> Suffixes, long At);

    /// <summary>
    /// Whether <paramref name="bare"/> (no brackets, no ending dot) is one of <paramref name="names"/>, alone or under one of
    /// <paramref name="suffixes"/> or a home network's.
    /// </summary>
    public static bool IsNamed(string bare, ReadOnlySpan<string> names, ImmutableArray<string> suffixes)
    {
        foreach (var computer in names)
        {
            if (computer.Length == 0)
            {
                continue;
            }
            if (bare.Equals(computer, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            if (bare.Length > computer.Length + 1 && bare[computer.Length] == '.'
                && bare.StartsWith(computer, StringComparison.OrdinalIgnoreCase)
                && WithHome(suffixes).Contains(bare[(computer.Length + 1)..], StringComparer.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>A home network's suffixes, and <paramref name="suffixes"/>.</summary>
    public static IEnumerable<string> WithHome(ImmutableArray<string> suffixes) =>
        suffixes.IsDefaultOrEmpty ? HomeSuffixes : [.. HomeSuffixes, .. suffixes];

    /// <summary>The DNS suffixes this computer has now, read at most once every few seconds.</summary>
    public static ImmutableArray<string> Suffixes()
    {
        var kept = Volatile.Read(ref _suffixes);
        if (kept is not null && Stopwatch.GetElapsedTime(kept.At) < SuffixesKept)
        {
            return kept.Suffixes;
        }
        var read = new SuffixReading(ReadSuffixes(), Stopwatch.GetTimestamp());
        Volatile.Write(ref _suffixes, read);
        return read.Suffixes;
    }

    private static ImmutableArray<string> ReadSuffixes()
    {
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            Add(IPGlobalProperties.GetIPGlobalProperties().DomainName);
            foreach (var network in NetworkInterface.GetAllNetworkInterfaces())
            {
                // On Linux this is resolv.conf's search line, which can list several.
                Add(network.GetIPProperties().DnsSuffix);
            }
        }
        catch (Exception ex) when (ex is NetworkInformationException or PlatformNotSupportedException)
        {
            // A system that does not say has the home networks' suffixes and what was read before it failed.
        }
        return [.. found];

        void Add(string? suffixes)
        {
            foreach (var suffix in (suffixes ?? "").Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries))
            {
                if (suffix.Trim('.') is { Length: > 0 } named)
                {
                    found.Add(named);
                }
            }
        }
    }
}
