using Microsoft.Extensions.Logging;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Devices.Discovery;

namespace TianWen.Lib.Devices;

internal class DeviceDiscovery(
    ILogger<DeviceDiscovery> logger,
    IEnumerable<IDeviceSource<DeviceBase>> deviceSources,
    ISerialProbeService serialProbeService,
    ITimeProvider timeProvider) : IDeviceDiscovery
{
    /// <summary>
    /// How much of <see cref="IDeviceDiscovery.ScanBudget"/> is kept for the sources to publish what they found once they have been told
    /// to stop. A source that has not ended by the budget's end is left behind.
    /// </summary>
    internal static readonly TimeSpan PublishGrace = TimeSpan.FromSeconds(2);

    /// <summary>
    /// How long a source may take to say whether it is supported. After it the source counts as unsupported until it is asked again,
    /// so that one that never answers leaves the others to be searched.
    /// </summary>
    internal static readonly TimeSpan SupportBudget = TimeSpan.FromSeconds(15);

    /// <summary>What <see cref="WentWithout"/> calls the pass over the serial ports when the scan's time ran out in it.</summary>
    internal const string SerialProbePass = "the serial probe pass";

    private ImmutableArray<string> _wentWithout = [];

    public ImmutableArray<string> WentWithout => _wentWithout;

    private readonly IReadOnlyList<IDeviceSource<DeviceBase>> _allSources = [.. deviceSources];
    private readonly ConcurrentDictionary<IDeviceSource<DeviceBase>, Lazy<Task<bool?>>> _asking = [];
    private volatile bool _initialized;
    private ImmutableArray<IDeviceSource<DeviceBase>> _supportedSources = [];

    public async ValueTask<bool> CheckSupportAsync(CancellationToken cancellationToken)
    {
        if (!_initialized)
        {
            await AskSupportAsync(_allSources, cancellationToken);
            _initialized = true;
        }
        return _supportedSources.Length > 0;
    }

    /// <summary>
    /// Asks those of <paramref name="candidates"/> that are not known to be supported whether they are, all at once. One that said
    /// it was unsupported is asked again by every scan that wants it, so a passing failure at start-up (a weather service with the
    /// network not up yet) does not keep it away for the whole run. A search ends within <see cref="SupportBudget"/>, and names in
    /// <see cref="WentWithout"/> those that had not answered by then.
    /// </summary>
    /// <remarks>
    /// No lock is held while a source is asked: a scan that waits for one source keeps no other scan, and no listing of profiles,
    /// from its own sources.
    /// </remarks>
    private async ValueTask AskSupportAsync(IReadOnlyList<IDeviceSource<DeviceBase>> candidates, CancellationToken cancellationToken)
    {
        var supported = _supportedSources;
        IDeviceSource<DeviceBase>[] toAsk = [.. candidates.Where(s => !supported.Contains(s))];
        var answers = await Task.WhenAll(toAsk.Select(AskOnceAsync)).WaitAsync(cancellationToken);
        GoWithout([.. toAsk.Where((_, i) => answers[i] is null).Select(static s => s.GetType().Name)]);
    }

    /// <summary>
    /// The answer of <paramref name="source"/>, null where it gave none in time. Scans that ask at the same time share one question,
    /// which therefore runs under its own <see cref="SupportBudget"/> and not under the token of the scan that came first. A source
    /// that <see cref="ListsProfiles"/> has no budget: each caller waits for it under its own token alone.
    /// </summary>
    private Task<bool?> AskOnceAsync(IDeviceSource<DeviceBase> source)
        => _asking.GetOrAdd(source, static (s, self) => new Lazy<Task<bool?>>(() => self.AskAsync(s)), this).Value;

    private async Task<bool?> AskAsync(IDeviceSource<DeviceBase> source)
    {
        try
        {
            using var deadline = ListsProfiles(source) ? null : timeProvider.CancelAfter(SupportBudget);
            var token = deadline?.Token ?? CancellationToken.None;
            // Catches what the source throws itself, for nobody looks at a check that was left behind.
            var check = Task.Run(async () =>
            {
                try
                {
                    return await source.CheckSupportAsync(token);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                }
                catch (Exception e)
                {
                    logger.LogError(e, "Error while checking support for {DeviceSource}", source.GetType().Name);
                }
                return false;
            }, CancellationToken.None);

            bool supported;
            try
            {
                supported = await check.WaitAsync(token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return null;
            }

            if (supported)
            {
                ImmutableInterlocked.Update(ref _supportedSources, static (known, s) => known.Contains(s) ? known : known.Add(s), source);
                logger.LogDebug("Device source {Source} is supported on this platform", source.GetType().Name);
                return true;
            }
            return token.IsCancellationRequested ? null : false;
        }
        finally
        {
            _asking.TryRemove(source, out _);
        }
    }

    /// <summary>
    /// Runs <paramref name="work"/> on each source at once, and ends when all have, or <see cref="PublishGrace"/> after
    /// <paramref name="cancellationToken"/> is cancelled. A source that the cancellation ended, or that was left behind, is named in
    /// <see cref="WentWithout"/>. <paramref name="work"/> catches what a source throws, so that one source never ends the others.
    /// </summary>
    private async Task RunEachAsync(
        IReadOnlyList<IDeviceSource<DeviceBase>> sources,
        Func<IDeviceSource<DeviceBase>, CancellationToken, Task> work,
        CancellationToken cancellationToken)
    {
        var running = sources.Select(source => (Source: source, Task: Task.Run(async () =>
        {
            await work(source, cancellationToken);
            return cancellationToken.IsCancellationRequested;
        }, CancellationToken.None))).ToList();
        var all = Task.WhenAll(running.Select(static r => r.Task));
        try
        {
            await all.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            using var grace = timeProvider.CancelAfter(PublishGrace);
            try
            {
                await all.WaitAsync(grace.Token);
            }
            catch (OperationCanceledException)
            {
                // Left behind: what a source publishes later still counts, and nobody waits for it.
            }
        }

        GoWithout([.. running.Where(static r => !r.Task.IsCompleted || r.Task is { IsCompletedSuccessfully: true, Result: true })
            .Select(static r => r.Source.GetType().Name)]);
    }

    private void GoWithout(ImmutableArray<string> names)
    {
        if (names.IsEmpty)
        {
            return;
        }
        ImmutableInterlocked.Update(ref _wentWithout, static (before, added) => [.. before.Union(added)], names);
        logger.LogWarning("The search for devices went on without {DeviceSources}, which had not ended in time", string.Join(", ", names));
    }

    /// <summary>
    /// Runs one scan under <see cref="IDeviceDiscovery.ScanBudget"/>: <paramref name="scan"/> is told to stop before it ends, and
    /// what it has found by then counts. Only the caller's own cancellation is thrown.
    /// </summary>
    private async ValueTask WithinTheBudgetAsync(Func<CancellationToken, ValueTask> scan, CancellationToken cancellationToken)
    {
        ImmutableInterlocked.InterlockedExchange(ref _wentWithout, []);
        using var deadline = timeProvider.CancelAfter(IDeviceDiscovery.ScanBudget - PublishGrace);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        try
        {
            await scan(linked.Token);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("The search for devices ran out its {Budget} and counts what it has found", IDeviceDiscovery.ScanBudget);
        }
        cancellationToken.ThrowIfCancellationRequested();
    }

    public IEnumerable<DeviceType> RegisteredDeviceTypes => _supportedSources.SelectMany(s => s.RegisteredDeviceTypes).ToHashSet();

    public IEnumerable<DeviceBase> RegisteredDevices(DeviceType type)
        => NativeDriverBlacklist.FilterSuperseded(_supportedSources.SelectMany(s => s.RegisteredDevices(type)), logger);

    /// <remarks>
    /// <b>Only the sources of <paramref name="type"/> are asked whether they are supported</b>, never every source. A
    /// PROFILE scan (after every profile write on the node, on every <c>MountLimitWatcher</c> tick) used to begin with the
    /// whole support check and then re-ask every unsupported source, and OpenWeatherMap's answer is an HTTP HEAD with a
    /// 5 s timeout: with no internet (a laptop at a dark site, a test's node) a profile write waited 10 s for two of them
    /// and a client's 10 s budget ran out under load (#1741). A full <see cref="DiscoverAsync"/> still asks every source.
    /// </remarks>
    public ValueTask DiscoverOnlyDeviceType(DeviceType type, CancellationToken cancellationToken)
        => type is DeviceType.Profile
            ? ListProfilesAsync(cancellationToken)
            : WithinTheBudgetAsync(ct => ScanOneTypeAsync(type, ct), cancellationToken);

    private async ValueTask ListProfilesAsync(CancellationToken cancellationToken)
    {
        await ScanOneTypeAsync(DeviceType.Profile, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
    }

    /// <summary>
    /// Whether a source lists this computer's own profile files. That is no search for devices: it asks nobody for an answer, so
    /// neither <see cref="SupportBudget"/> nor <see cref="IDeviceDiscovery.ScanBudget"/> ends it, and it never publishes part of a
    /// listing.
    /// </summary>
    private static bool ListsProfiles(IDeviceSource<DeviceBase> source) => source.RegisteredDeviceTypes.Contains(DeviceType.Profile);

    private async ValueTask ScanOneTypeAsync(DeviceType type, CancellationToken cancellationToken)
    {
        var candidates = _allSources.Where(s => s.RegisteredDeviceTypes.Contains(type)).ToList();
        await AskSupportAsync(candidates, cancellationToken);

        var supported = _supportedSources;
        var sources = candidates.Where(supported.Contains).ToList();
        if (sources.Count == 0)
        {
            return;
        }

        // Centralised serial probing runs before per-source discovery so sources can
        // consume probe matches from ISerialProbeService instead of opening ports
        // themselves. Safe no-op when no ISerialProbe is registered (Phase 1 default).
        // Only when a source for THIS type consumes it: a Profile scan is a handful of JSON
        // files, yet it used to open every COM port and run all nine protocol probes -- at
        // GUI start-up on the main thread, where a Bluetooth port with no peer parked the
        // process for good (see SerialConnection.WriteTimeoutMs), and from MountLimitWatcher
        // on every 5 s tick. Pinned by DeviceDiscoveryTests.
        if (sources.Exists(static s => s.ConsumesSerialProbe) && await ProbeWithinAsync(RunSerialProbesAsync(cancellationToken), cancellationToken))
        {
            // The scan's time went into the serial ports: none of this type's sources has been asked.
            GoWithout([SerialProbePass, .. sources.Select(static s => s.GetType().Name)]);
            return;
        }

        await RunEachAsync(
            sources,
            async (source, ct) =>
            {
                try
                {
                    await source.DiscoverAsync(ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                }
                catch (Exception e)
                {
                    logger.LogError(e, "Error while discovering devices of type {DeviceType} from {DeviceSource}", type, source.GetType().Name);
                }
            },
            cancellationToken);
    }

    public ValueTask DiscoverAsync(CancellationToken cancellationToken)
        => WithinTheBudgetAsync(ct => ScanAllAsync(ct, cancellationToken), cancellationToken);

    /// <param name="cancellationToken">Ends the search for devices: the caller's, or the budget's end.</param>
    /// <param name="callersToken">The caller's own, which the listing of profiles runs under.</param>
    /// <remarks>The listing runs beside the search, and neither waits for the other's sources to say whether they are supported.</remarks>
    private async ValueTask ScanAllAsync(CancellationToken cancellationToken, CancellationToken callersToken)
    {
        var profiles = ListProfilesAsync(callersToken).AsTask();
        try
        {
            await SearchAllAsync(cancellationToken);
        }
        finally
        {
            await profiles;
        }
        _initialized = true;
    }

    private async ValueTask SearchAllAsync(CancellationToken cancellationToken)
    {
        var candidates = _allSources.Where(static s => !ListsProfiles(s)).ToList();
        await AskSupportAsync(candidates, cancellationToken);
        var known = _supportedSources;
        var supported = candidates.Where(known.Contains).ToList();
        if (supported.Count == 0)
        {
            return;
        }

        // Start serial probing CONCURRENTLY with the per-source discovery rather than strictly before it.
        // Sources that consume the probe results (ConsumesSerialProbe: OnStep/Meade/iOptron/Skywatcher/Gemini/
        // QHYCCD) await it before their DiscoverAsync; the independent network/USB sources (Alpaca/Canon/PHD2/
        // weather/ZWO) run alongside the multi-second serial pass instead of serialising after it. Per-source
        // discovery is independent (each populates its own list) and mostly I/O-bound, so run them in parallel
        // with a per-source try/catch so one failure never sinks the rest (mirrors AskAsync).
        // RunSerialProbesAsync swallows its own non-cancellation exceptions, and AsTask() lets the consuming
        // sources all await the one probe pass.
        var serialProbeTask = RunSerialProbesAsync(cancellationToken);

        await RunEachAsync(
            supported,
            async (source, ct) =>
            {
                try
                {
                    if (source.ConsumesSerialProbe)
                    {
                        await serialProbeTask.WaitAsync(ct);
                        // The pass ends when the scan does, too: its matches are then not all there.
                        ct.ThrowIfCancellationRequested();
                    }
                    await source.DiscoverAsync(ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                }
                catch (Exception e)
                {
                    logger.LogError(e, "Error while discovering devices from {DeviceSource}", source.GetType().Name);
                }
            },
            cancellationToken);

        // Observe the probe pass even if no consuming source awaited it (e.g. none supported), so it has completed before
        // DiscoverAsync returns. One that does not heed the token is not waited for.
        if (await ProbeWithinAsync(serialProbeTask, cancellationToken))
        {
            GoWithout([SerialProbePass]);
        }
    }

    /// <summary>Whether the scan's time ran out in the serial probe pass <paramref name="probes"/>.</summary>
    private static async Task<bool> ProbeWithinAsync(Task<bool> probes, CancellationToken cancellationToken)
    {
        try
        {
            return await probes.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return true;
        }
    }

    /// <returns>Whether the scan was told to stop before the pass ended.</returns>
    private async Task<bool> RunSerialProbesAsync(CancellationToken cancellationToken)
    {
        try
        {
            await serialProbeService.ProbeAllAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception e)
        {
            logger.LogError(e, "Serial probe pass failed, continuing with per-source discovery.");
        }
        return cancellationToken.IsCancellationRequested;
    }
}
