using System;
using System.Collections.Concurrent;
using System.Threading;

namespace TianWen.Hosting.Api.Alpaca;

/// <summary>
/// The exposures Alpaca clients took themselves (their <c>startexposure</c>), and the picture each gave. ASCOM lets a client read
/// its picture again until the next exposure, and the camera's driver gives a frame away once, so it is kept here (#2995).
/// </summary>
internal sealed class AlpacaExposures
{
    /// <summary>One exposure a client started.</summary>
    internal sealed class Exposure(DateTimeOffset startedAt)
    {
        /// <summary>When the camera started it, which is how it is told from a later one by whoever else.</summary>
        public DateTimeOffset StartedAt { get; } = startedAt;

        /// <summary>Held while the picture is taken from the driver, so two reads take it once. Never disposed: it has no handle.</summary>
        public SemaphoreSlim Gate { get; } = new SemaphoreSlim(1, 1);

        /// <summary>The picture as it goes on the wire, once it has been read.</summary>
        public byte[]? Picture { get; set; }
    }

    private readonly ConcurrentDictionary<Uri, Exposure> _exposures = new ConcurrentDictionary<Uri, Exposure>();

    /// <summary>A client's exposure has started on <paramref name="camera"/>; the picture kept of an earlier one goes.</summary>
    public void Started(Uri camera, DateTimeOffset? at)
    {
        if (at is { } started)
        {
            _exposures[camera] = new Exposure(started);
        }
        else
        {
            _exposures.TryRemove(camera, out _);
        }
    }

    /// <summary>The client's exposure that <paramref name="camera"/> last took, or null when its last one was somebody else's.</summary>
    public Exposure? Of(Uri camera, DateTimeOffset? lastStart)
        => _exposures.TryGetValue(camera, out var exposure) && exposure.StartedAt == lastStart ? exposure : null;
}
