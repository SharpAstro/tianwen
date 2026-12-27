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
    /// How much of a scan the support checks may take, so that one that never answers leaves the sources that did time to be searched.
    /// </summary>
    internal static readonly TimeSpan SupportBudget = TimeSpan.FromSeconds(15);

    /// <summary>What <see cref="WentWithout"/> calls the pass over the serial ports when the scan's time ran out in it.</summary>
    internal const string SerialProbePass = "the serial probe pass";

    private ImmutableArray<string> _wentWithout = [];

    public ImmutableArray<string> WentWithout => _wentWithout;

    private readonly IReadOnlyList<IDeviceSource<DeviceBase>> _allSources = [.. deviceSources];
    private readonly SemaphoreSlim _initSem = new SemaphoreSlim(1, 1);
    private volatile bool _initialized;
    private List<IDeviceSource<DeviceBase>> _supportedSources = [];

    public ValueTask<bool> CheckSupportAsync(CancellationToken cancellationToken)
        => CheckSupportAsync(cancellationToken, cancellationToken);

    /// <param name="supportToken">Ends the checks, a scan's <see cref="SupportBudget"/> among it.</param>
    /// <param name="cancellationToken">The scan's: only where it is cancelled is the answer asked for again.</param>
    private async ValueTask<bool> CheckSupportAsync(CancellationToken supportToken, CancellationToken cancellationToken)
    {
        if (_initialized)
        {
            return _supportedSources.Count > 0;
        }

        using var @lock = await _initSem.AcquireLockAsync(cancellationToken);
        if (_initialized)
        {
            return _supportedSources.Count > 0;
        }

        _supportedSources = await ProbeSupportAsync(_allSources, supportToken);
        _initialized = !cancellationToken.IsCancellationRequested;
        return _supportedSources.Count > 0;
    }

    /// <summary>
    /// Re-probes the sources that previously reported "unsupported" so a transient
    /// startup failure (e.g. network briefly offline when the HTTP-based Open-Meteo
    /// source first checked reachability) doesn't lock a device family out of the
    /// picker for the rest of the session. Sources that passed the last check are
    /// kept as-is. Called from <see cref="DiscoverAsync"/> so a user-initiated discovery
    /// always sees the freshest view of what's available; <see cref="DiscoverOnlyDeviceType"/>
    /// re-asks only its own type's sources (<see cref="EnsureSupportCheckedAsync"/>).
    /// </summary>
    private async ValueTask RefreshUnsupportedAsync(CancellationToken cancellationToken)
    {
        // Past the support budget there is no time to ask a source that did not answer a second time.
        if (!_initialized || cancellationToken.IsCancellationRequested) return;

        var supportedSet = new HashSet<IDeviceSource<DeviceBase>>(_supportedSources);
        var unsupported = _allSources.Where(s => !supportedSet.Contains(s)).ToList();
        if (unsupported.Count == 0) return;

        using var @lock = await _initSem.AcquireLockAsync(cancellationToken);
        var newlySupported = await ProbeSupportAsync(unsupported, cancellationToken);
        if (newlySupported.Count == 0) return;

        foreach (var s in newlySupported)
        {
            supportedSet.Add(s);
        }
        _supportedSources = [.. supportedSet];
        foreach (var s in newlySupported)
        {
            logger.LogInformation("Device source {Source} now supports this platform (previously unsupported).", s.GetType().Name);
        }
    }

    /// <summary>
    /// Asks the <paramref name="candidates"/> not yet known to be supported whether they are (so an unsupported one is
    /// asked again, as <see cref="RefreshUnsupportedAsync"/> does for every source), and adds those that are.
    /// </summary>
    private async ValueTask EnsureSupportCheckedAsync(IReadOnlyList<IDeviceSource<DeviceBase>> candidates, CancellationToken cancellationToken)
    {
        if (candidates.All(_supportedSources.Contains))
        {
            return;
        }

        using var @lock = await _initSem.AcquireLockAsync(cancellationToken);
        var supportedSet = new HashSet<IDeviceSource<DeviceBase>>(_supportedSources);
        var toAsk = candidates.Where(s => !supportedSet.Contains(s)).ToList();
        if (toAsk.Count == 0)
        {
            return;
        }

        foreach (var source in await ProbeSupportAsync(toAsk, cancellationToken))
        {
            supportedSet.Add(source);
        }

        _supportedSources = [.. supportedSet];
    }

    private async Task<List<IDeviceSource<DeviceBase>>> ProbeSupportAsync(
        IReadOnlyList<IDeviceSource<DeviceBase>> candidates, CancellationToken cancellationToken)
    {
        var supported = new ConcurrentBag<IDeviceSource<DeviceBase>>();
        await RunEachAsync(
            candidates,
            async (deviceSource, ct) =>
            {
                try
                {
                    if (await deviceSource.CheckSupportAsync(ct))
                    {
                        supported.Add(deviceSource);
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                }
                catch (Exception e)
                {
                    logger.LogError(e, "Error while checking support for {DeviceSource}", deviceSource.GetType().Name);
                }
            },
            cancellationToken);
        return [.. supported];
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
    /// <see cref="IDeviceDiscovery.ScanBudget"/> does not end it, and it never publishes part of a listing.
    /// </summary>
    private static bool ListsProfiles(IDeviceSource<DeviceBase> source) => source.RegisteredDeviceTypes.Contains(DeviceType.Profile);

    private async ValueTask ScanOneTypeAsync(DeviceType type, CancellationToken cancellationToken)
    {
        var candidates = _allSources.Where(s => s.RegisteredDeviceTypes.Contains(type)).ToList();
        using (var supportDeadline = timeProvider.CancelAfter(SupportBudget))
        using (var support = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, supportDeadline.Token))
        {
            await EnsureSupportCheckedAsync(candidates, support.Token);
        }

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
    private async ValueTask ScanAllAsync(CancellationToken cancellationToken, CancellationToken callersToken)
    {
        using (var supportDeadline = timeProvider.CancelAfter(SupportBudget))
        using (var support = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, supportDeadline.Token))
        {
            await CheckSupportAsync(support.Token, cancellationToken);
            // Even if the initial support check found nothing, allow a refresh; a host that started offline will often be back
            // online by the time the user clicks Discover.
            await RefreshUnsupportedAsync(support.Token);
        }
        if (_supportedSources.Count == 0)
        {
            return;
        }

        // Start serial probing CONCURRENTLY with the per-source discovery rather than strictly before it.
        // Sources that consume the probe results (ConsumesSerialProbe: OnStep/Meade/iOptron/Skywatcher/Gemini/
        // QHYCCD) await it before their DiscoverAsync; the independent network/USB sources (Alpaca/Canon/PHD2/
        // weather/ZWO) run alongside the multi-second serial pass instead of serialising after it. Per-source
        // discovery is independent (each populates its own list) and mostly I/O-bound, so run them in parallel
        // with a per-source try/catch so one failure never sinks the rest (mirrors ProbeSupportAsync).
        // RunSerialProbesAsync swallows its own non-cancellation exceptions, and AsTask() lets the consuming
        // sources all await the one probe pass.
        var serialProbeTask = RunSerialProbesAsync(cancellationToken);

        var profiles = Task.WhenAll(_supportedSources.Where(ListsProfiles).Select(source => source.DiscoverAsync(callersToken).AsTask()));

        await RunEachAsync(
            [.. _supportedSources.Where(static s => !ListsProfiles(s))],
            async (source, ct) =>
            {
                try
                {
                    if (source.ConsumesSerialProbe)
                    {
                        await serialProbeTask.WaitAsync(ct);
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

        try
        {
            await profiles;
        }
        catch (Exception e) when (!callersToken.IsCancellationRequested)
        {
            logger.LogError(e, "Error while listing the profiles");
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
