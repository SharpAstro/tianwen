using Microsoft.Extensions.Logging;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Connections;

namespace TianWen.Lib.Devices.Discovery;

/// <summary>
/// Two-stage serial-port discovery:
/// <list type="number">
///   <item><b>Verify</b>, for each <see cref="PinnedSerialPort"/> pair from
///         <see cref="IPinnedSerialPortsProvider"/>, open just that port and run only the
///         probes whose <see cref="ISerialProbe.MatchesDeviceHosts"/> contain the pinned
///         URI's host. If a match's identity (scheme + host + path) lines up with the
///         pinned URI, the port is confirmed still-in-place; published and excluded
///         from Stage 2. If verification fails (no matching probe, timeout, or identity
///         mismatch), the port stays in the Stage 2 pool so a cable-swap can be
///         auto-recovered by the general probe pass.</item>
///   <item><b>General probe</b>: every registered probe runs against every
///         non-verified port, grouped by baud (port opened once per baud) and
///         parallelised across ports.</item>
/// </list>
/// Implementation notes:
/// <list type="bullet">
///   <item>Within a baud group, probes run sequentially on a shared open handle; the
///         key cost saving vs the legacy "each source opens its own port" model.</item>
///   <item>Per-attempt timeout is implemented via a linked <see cref="CancellationTokenSource"/>;
///         <see cref="OperationCanceledException"/> is caught only when the *inner* token
///         fired (probe timed out): outer cancellation always rethrows.</item>
///   <item>Results are published atomically per probe name; <see cref="ResultsFor(string)"/>
///         returns a snapshot.</item>
/// </list>
/// </summary>
internal sealed class SerialProbeService : ISerialProbeService
{
    // Default ladder of per-pass budget multipliers applied to each ISerialProbe.Budget.
    // Rationale: "everyone gets a chance first"; pass 1 runs every probe on every
    // port at the declared budget, then only the ports that produced no match get a
    // pass 2 at the extended budget. Cold ESP32 devices (OnStep WiFi controllers,
    // ~1-2s boot) are caught without making every warm probe wait the long timeout.
    //
    // Dead ports pay the extra pass cost, but dead serial ports are cheap; a port
    // that never produced a match in pass 1 is very likely still empty in pass 2,
    // and we bail as fast as each probe's timeout lets us.
    internal static readonly double[] DefaultPassBudgetMultipliers = [1.0, 2.0];

    private readonly ITimeProvider _timeProvider;
    private readonly IExternal _external;
    private readonly ILogger<SerialProbeService> _logger;
    private readonly IPinnedSerialPortsProvider? _pinnedPortsProvider;
    private readonly ISerialProbe[] _probes;
    private readonly double[] _probePassMultipliers;
    // Per probe name, the matches published so far. Lock-free: a publish replaces the whole array through
    // AddOrUpdate's retry (the update factory is pure, so a lost race only re-runs it), and a reader gets a
    // snapshot without a copy, since the array it read can never change under it.
    private readonly ConcurrentDictionary<string, ImmutableArray<SerialProbeMatch>> _results = new(StringComparer.Ordinal);

    // Bound by number of physical USB-serial bridges a hobbyist typically has; higher
    // parallelism has diminishing returns and risks thread-pool starvation when
    // probes hold the lock for up to Budget each.
    private const int MaxPortParallelism = 4;

    // How long past its budget an attempt may run before the pass gives it up. The budget cancels a token,
    // which every cooperative read honours; an I/O that ignores the token (a Bluetooth virtual COM port with
    // nobody on the far end never completes its overlapped write, and SerialStream does not observe
    // cancellation) would otherwise hold the whole pass -- and, when the pass is awaited at start-up, the
    // host -- for good.
    private static readonly TimeSpan AbandonGrace = TimeSpan.FromSeconds(1);

    // Ports whose I/O ignored its budget this pass: every later pass skips them (each would only hang again).
    private readonly ConcurrentDictionary<string, byte> _unresponsivePorts = new(StringComparer.OrdinalIgnoreCase);

    // Ports whose far end sent anything during this discovery, on any handle (ISerialConnection.HasAnswered). Such a
    // port is a device, so an I/O it then fails to complete makes it busy for this pass, never unresponsive.
    private readonly ConcurrentDictionary<string, byte> _answeredPorts = new(StringComparer.OrdinalIgnoreCase);


    public SerialProbeService(
        ITimeProvider timeProvider,
        IExternal external,
        ILogger<SerialProbeService> logger,
        IEnumerable<ISerialProbe> probes,
        IPinnedSerialPortsProvider? pinnedPortsProvider = null,
        IReadOnlyList<double>? passBudgetMultipliers = null)
    {
        _timeProvider = timeProvider;
        _external = external;
        _logger = logger;
        _pinnedPortsProvider = pinnedPortsProvider;
        _probes = [.. probes];
        _probePassMultipliers = passBudgetMultipliers is { Count: > 0 }
            ? [.. passBudgetMultipliers]
            : DefaultPassBudgetMultipliers;
    }

    public IReadOnlyList<SerialProbeMatch> ResultsFor(string probeName)
        => _results.TryGetValue(probeName, out var list) ? list : [];

    public async ValueTask ProbeAllAsync(CancellationToken cancellationToken)
    {
        // Every port, the ones in use too: a device is looked for on the port that has its key now, not on the name it had (#784).
        var listed = _external.ListSerialPorts();

        // Only what is not connected is found afresh. A connected driver's port is never probed (the enumeration leaves it
        // out), so clearing its match dropped a connected mount from the device list on every Discover.
        foreach (var (probeName, matches) in _results)
        {
            var kept = matches.Select(m => OnItsPortNow(m, listed)).OfType<SerialProbeMatch>().Where(m => _external.IsSerialPortInUse(m.Port)).ToImmutableArray();
            if (kept.IsEmpty)
            {
                _results.TryRemove(probeName, out _);
            }
            else
            {
                _results[probeName] = kept;
            }
        }
        _unresponsivePorts.Clear();
        _answeredPorts.Clear();

        if (_probes.Length == 0)
        {
            _logger.LogDebug("No serial probes registered, skipping.");
            return;
        }

        IReadOnlyList<string> ports;
        using (var portLock = await _external.WaitForSerialPortEnumerationAsync(cancellationToken))
        {
            ports = _external.EnumerateAvailableSerialPorts(portLock);
        }

        var pinned = _pinnedPortsProvider is { } provider ? OnTheirPortsNow(await provider.GetPinnedPortsAsync(cancellationToken), listed) : [];

        _logger.LogDebug("Enumerated {PortCount} serial port(s); {ProbeCount} probe(s) registered; {PinnedCount} pinned.",
            ports.Count, _probes.Length, pinned.Count);

        if (ports.Count == 0)
        {
            return;
        }

        // Stage 1: verify pinned ports still hold their expected device.
        var verifiedPorts = await VerifyPinnedPortsAsync(ports, pinned, cancellationToken);

        // Stage 2: general probing on every port not verified in Stage 1, with a
        // ladder pass, each pass runs all probes on all still-unmatched ports at
        // a fraction (or multiple) of each probe's declared Budget. Cold devices
        // that miss the first pass get a retry at a longer budget without any
        // warm probe paying the cost.
        var unverified = verifiedPorts.Count == 0
            ? ports
            : ports.Where(p => !verifiedPorts.Contains(p)).ToArray();

        // A port whose far end can never be an instrument is not probed at all: a paired headset's serial channel takes
        // every write and answers none, which cost every probe and then the retry at twice the budget, about 31 s of each
        // discovery (SerialProbeExclusion). A pinned port was verified above whatever it is.
        var initialPorts = new List<string>(unverified.Count);
        foreach (var port in unverified)
        {
            if (_external.ReasonNotToProbeSerialPort(port) is { } reason)
            {
                _logger.LogInformation("{Port} is not probed: {Reason}.", port, reason);
            }
            else
            {
                initialPorts.Add(port);
            }
        }

        if (initialPorts.Count == 0)
        {
            return;
        }

        IReadOnlyList<string> remainingPorts = [.. initialPorts];
        for (var passIdx = 0; passIdx < _probePassMultipliers.Length; passIdx++)
        {
            if (remainingPorts.Count == 0 || cancellationToken.IsCancellationRequested)
            {
                break;
            }

            var mult = _probePassMultipliers[passIdx];
            var passNum = passIdx + 1;
            if (passNum == 1)
            {
                _logger.LogInformation("Probe pass 1: {Count} port(s), {Probes} probe(s) at declared budget.",
                    remainingPorts.Count, _probes.Length);
            }
            else
            {
                _logger.LogInformation("Probe pass {Pass}: retrying {Count} unmatched port(s) at {Mult}x budget.",
                    passNum, remainingPorts.Count, mult);
            }

            var parallelism = Math.Min(MaxPortParallelism, remainingPorts.Count);
            var passMult = mult;
            // Pass 1 uses the fast shared-connection path (one open per baud
            // group, probes run in sequence on the same handle); optimal when
            // the device responds cleanly. Pass 2 escalates to close+reopen per
            // probe so stale bytes left by a rejected pass-1 command on probe N
            // can't concatenate into probe N+1's exchange on pass 2.
            var isolatePerProbe = passIdx > 0;
            await Parallel.ForEachAsync(
                remainingPorts,
                new ParallelOptions { CancellationToken = cancellationToken, MaxDegreeOfParallelism = parallelism },
                async (port, ct) => await ProbePortAsync(port, _probes, ct,
                    budgetMultiplier: passMult, isolatePerProbe: isolatePerProbe));

            // Drop ports that produced any match -- and ports that stopped answering -- from subsequent passes.
            var matched = GetPortsWithAnyMatch();
            remainingPorts = [.. remainingPorts.Where(p => !matched.Contains(p) && !_unresponsivePorts.ContainsKey(p))];
        }
    }

    /// <summary>
    /// Snapshot of ports that have at least one match published across all probe
    /// names. Used to decide which ports still need another pass.
    /// </summary>
    private HashSet<string> GetPortsWithAnyMatch()
    {
        var matched = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var list in _results.Values)
        {
            foreach (var m in list)
            {
                matched.Add(m.Port);
            }
        }
        return matched;
    }

    /// <summary>
    /// Stage 1 of the algorithm: for every pinned <c>(port, expected URI)</c> pair, run
    /// the subset of registered probes that can verify that URI's device family. Ports
    /// whose handshake comes back with the expected identity are excluded from the
    /// general probe pass (and their match is published). Everything else, including
    /// ports whose family has no registered probe yet; stays in the general pool.
    /// </summary>
    private async ValueTask<HashSet<string>> VerifyPinnedPortsAsync(
        IReadOnlyList<string> enumeratedPorts,
        IReadOnlyList<PinnedSerialPort> pinned,
        CancellationToken cancellationToken)
    {
        if (pinned.Count == 0 || _probes.Length == 0) return new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Only verify pinned ports that are actually present in this enumeration; 
        // a stale pin (cable unplugged, port number shifted) is nothing to verify.
        var enumeratedSet = new HashSet<string>(enumeratedPorts, StringComparer.OrdinalIgnoreCase);
        var candidates = pinned.Where(p => enumeratedSet.Contains(p.Port)).ToArray();
        if (candidates.Length == 0) return new HashSet<string>(StringComparer.OrdinalIgnoreCase);


        // Written concurrently by the per-port onMatch callbacks, read once after the pass has finished.
        var verified = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
        var parallelism = Math.Min(MaxPortParallelism, candidates.Length);

        await Parallel.ForEachAsync(
            candidates,
            new ParallelOptions { CancellationToken = cancellationToken, MaxDegreeOfParallelism = parallelism },
            async (entry, ct) =>
            {
                using var portScope = _logger.BeginScope(new Dictionary<string, object>
                {
                    ["Port"] = entry.Port,
                    ["Stage"] = "Verify",
                });

                var matchingProbes = _probes
                    .Where(p => p.MatchesDeviceHosts.Contains(entry.ExpectedUri.Host, StringComparer.OrdinalIgnoreCase))
                    .ToArray();

                if (matchingProbes.Length == 0)
                {
                    _logger.LogDebug("No registered probe can verify {ExpectedUri}, port falls through to general probing.",
                        entry.ExpectedUri);
                    return;
                }

                // Run family-scoped probes on the pinned port, grouped by baud.
                // If any publishes a match whose identity lines up with the pinned URI,
                // the port is verified and skipped from Stage 2.
                // A probe that needs control lines (DTR/RTS) is skipped on the shared handle, so the family
                // runs isolated whenever one of them does: the pinned port is expected to hold THIS device,
                // so asserting its control lines on its own handle is the right trade. Families that need
                // no control lines keep the shared handle.
                await ProbePortAsync(
                    entry.Port,
                    probesToRun: matchingProbes,
                    ct,

                    isolatePerProbe: Array.Exists(matchingProbes, static p => p.AssertControlLines),
                    onMatch: match =>
                    {
                        if (!IdentityMatches(match.DeviceUri, entry.ExpectedUri))
                        {
                            _logger.LogInformation("Port {Port} responded but identity changed: expected {Expected}, got {Actual}, will rediscover in Stage 2.",
                                entry.Port, entry.ExpectedUri, match.DeviceUri);
                            return false;
                        }

                        verified.TryAdd(entry.Port, 0);
                        _logger.LogInformation("Verified pinned device at {Port}: {Uri}", entry.Port, match.DeviceUri);
                        return true;
                    });
            });

        return new HashSet<string>(verified.Keys, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Two device URIs represent the same device when their scheme (device type), host
    /// (device source) and path (stable device id) align. Query (port, filter offsets,
    /// user-edited site) is deliberately ignored: cable movement and user edits drift
    /// the query, but the identity stays put.
    /// </summary>
    private static bool IdentityMatches(Uri a, Uri b)
        => string.Equals(a.Scheme, b.Scheme, StringComparison.OrdinalIgnoreCase)
           && string.Equals(a.Host, b.Host, StringComparison.OrdinalIgnoreCase)
           && string.Equals(a.AbsolutePath, b.AbsolutePath, StringComparison.OrdinalIgnoreCase);

    private async ValueTask ProbePortAsync(
        string port,
        IReadOnlyList<ISerialProbe> probesToRun,
        CancellationToken cancellationToken,
        Func<SerialProbeMatch, bool>? onMatch = null,
        double budgetMultiplier = 1.0,
        bool isolatePerProbe = false)
    {
        using var portScope = _logger.BeginScope(new Dictionary<string, object> { ["Port"] = port });

        // One user-visible line per port so the operator can tell what discovery is
        // actually doing: the Try* serial reads underneath are noisy on normal
        // probe timeouts (port close aborts the pending read) and have been moved
        // to Debug, so the Info-level story needs to live here instead.
        // Tag each probe in the log with its framing so the ordering is self-explanatory.
        _logger.LogInformation("Probing {Port}: {Probes}", port,
            string.Join(", ", probesToRun.Select(p => $"{p.Name}@{p.BaudRate}({p.Framing})")));

        // Group by baud rate so each distinct baud opens the port exactly once.
        // Order: most common bauds first (9600) so LX200-style protocols dominate the
        // critical path; rare bauds (28800 iOptron) run after.
        var baudGroups = probesToRun
            .GroupBy(p => p.BaudRate)
            .OrderBy(g => BaudSortOrder(g.Key))
            .ThenBy(g => g.Key);

        foreach (var baudGroup in baudGroups)
        {
            if (cancellationToken.IsCancellationRequested) return;
            switch (await ProbeBaudGroupAsync(port, baudGroup, onMatch, budgetMultiplier, isolatePerProbe, cancellationToken))
            {
                case ProbeOutcome.Abandoned:
                    _unresponsivePorts.TryAdd(port, 0);
                    _logger.LogWarning("{Port}: I/O ignored its budget; skipping its remaining probes and every later pass (a virtual port with nobody on the far end never completes).", port);
                    return;

                case ProbeOutcome.Busy:
                    // The handle holds an I/O the driver never completed, so nothing more goes over it this pass, but
                    // the port answered earlier and stays in the next pass, which reopens it at a longer budget.
                    _logger.LogWarning("{Port}: answered earlier, then did not complete an I/O; treating it as a busy device, not a dead port: it stays in every later pass.", port);
                    return;

                case ProbeOutcome.Matched:
                    // Nothing more is sent to a port once its device is known: another family's handshake (a Skywatcher
                    // ":e1\r", a QFOC JSON line, bytes at a foreign baud) is left in an LX200 controller's command buffer,
                    // which then swallows the next real command. OnStep did, and a connect right after discovery hung (#1898).
                    _logger.LogInformation("{Port}: matched, skipping its remaining probes.", port);
                    return;
            }
        }
    }

    private enum ProbeOutcome { NoMatch, Matched, Abandoned, Busy }

    /// <summary>
    /// What an I/O the driver never completed means: a port that never answered does not complete I/O at all (the
    /// Bluetooth listener port), one that answered is a device that was busy. OnStep 4.24 stalled a write for over two
    /// seconds right after answering <c>:GVN#</c>, and was written off for the whole discovery.
    /// </summary>
    private ProbeOutcome GivenUp(string port, ISerialConnection conn)
        => conn.HasAnswered || _answeredPorts.ContainsKey(port) ? ProbeOutcome.Busy : ProbeOutcome.Abandoned;

    /// <returns><see cref="ProbeOutcome.Abandoned"/> when the port's I/O ignored a budget and the port must be given up,
    /// <see cref="ProbeOutcome.Busy"/> when it did after answering, <see cref="ProbeOutcome.Matched"/> as soon as one
    /// probe's match is published.</returns>
    private async ValueTask<ProbeOutcome> ProbeBaudGroupAsync(
        string port,
        IGrouping<int, ISerialProbe> baudGroup,
        Func<SerialProbeMatch, bool>? onMatch,
        double budgetMultiplier = 1.0,
        bool isolatePerProbe = false,
        CancellationToken cancellationToken = default)
    {
        var baud = baudGroup.Key;
        using var baudScope = _logger.BeginScope(new Dictionary<string, object> { ["Baud"] = baud });

        // Secondary sort within a baud group: framed protocols first (exit cleanly on
        // their terminator), then brace-framed (QFOC JSON), then unframed last (QHYCFW3
        // "VRS" uses fixed-length reads). Rationale: a fixed-length read that over-reads
        // or times out can leave stale bytes in the device-side buffer that contaminate
        // the next probe's response on the shared handle. Keeping unframed probes at
        // the tail means only the last probe in the group has to tolerate stale bytes,
        // and every probe before it can trust its terminator. Stable sort so insertion
        // order is preserved between probes with equal framing (OrderBy is stable).
        var probesInGroup = baudGroup.OrderBy(p => p.Framing).ToArray();

        // If any probe in this baud group is ExclusiveBaud, it runs alone. First-registration wins.
        var exclusive = Array.Find(probesInGroup, p => p.Exclusivity == ProbeExclusivity.ExclusiveBaud);
        var probesToRun = exclusive is not null ? [exclusive] : probesInGroup;

        // All probes in one group share the baud; we pick the first probe's encoding.
        // Mixing encodings within a baud group is unusual, if it comes up, split probes.
        var encoding = probesToRun[0].Encoding;

        // Probe isolation: close+reopen between probes so a rejected command on
        // probe N cannot leave bytes in the device-side buffer that concatenate
        // into probe N+1's exchange. Only engaged on pass 2 (isolatePerProbe) and
        // only when >1 probe shares the baud group: pass 1 keeps the fast
        // shared-handle path for clean responders, and pass 2 escalates to
        // isolation for the ports that didn't match pass 1 anyway.
        // Isolate per probe on pass 2, and also whenever a probe needs control lines asserted (its DTR/RTS
        // open must be on its own handle, not shared), even if it's the only probe in its baud group.
        var isolateEachProbe = isolatePerProbe && (probesToRun.Length > 1 || Array.Exists(probesToRun, static p => p.AssertControlLines));

        ISerialConnection? conn = null;
        if (!isolateEachProbe)
        {
            // Shared handle for the whole group: never assert control lines here; toggling DTR on a handle
            // other probes reuse could reset a different DTR-triggered controller on this port.
            conn = await TryOpenAsync(assertControlLines: false);
            if (conn is null) return ProbeOutcome.NoMatch;
        }

        try
        {
            foreach (var probe in probesToRun)
            {
                if (cancellationToken.IsCancellationRequested) return ProbeOutcome.NoMatch;

                // On the shared handle DTR is never asserted, so a probe that REQUIRES it cannot answer here.
                // Skip it (it gets its own DTR-asserted open on the isolated pass) instead of burning its
                // Warmup + a doomed handshake on a connection where it can never match.
                if (!isolateEachProbe && probe.AssertControlLines)
                {
                    continue;
                }

                if (isolateEachProbe)
                {
                    // Own handle per probe on this pass, so it is safe to honour the probe's DTR/RTS request.
                    conn = await TryOpenAsync(probe.AssertControlLines);
                }

                if (conn is null) continue;

                try
                {
                    // Abandoned or busy: this handle holds an I/O the driver never completed, nothing further on it can answer.
                    if (await RunSingleProbeAsync(port, probe, conn, onMatch, budgetMultiplier, cancellationToken) is not ProbeOutcome.NoMatch and var outcome)
                    {
                        return outcome;
                    }
                }
                finally
                {
                    if (isolateEachProbe)
                    {
                        await TryCloseWithLogAsync(conn);
                        conn = null;
                    }
                }
            }

            return ProbeOutcome.NoMatch;
        }
        finally
        {
            // Single-probe groups only: close the shared connection on exit. Reopen
            // at the next baud because USB-serial bridges react badly to mid-stream
            // BaudRate mutation.
            if (conn is not null)
            {
                await TryCloseWithLogAsync(conn);
            }
        }

        async ValueTask<ISerialConnection?> TryOpenAsync(bool assertControlLines)
        {
            try
            {
                var c = await _external.OpenSerialDeviceAsync(port, baud, encoding, assertControlLines: assertControlLines, cancellationToken: cancellationToken);
                // Log the exact handshake at Info during probes; drivers opening the
                // same port for session use do not touch this flag.
                c.LogVerbose = true;
                // Open/close framing at Info so every exchange in the log is visibly
                // bracketed by the baud rate it ran at: otherwise the baud only
                // shows up inside a _logger scope, which most formatters drop.
                _logger.LogInformation("{Port} opened @ {Baud} baud", port, baud);
                return c;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed to open port at {Baud} baud, skipping.", baud);
                return null;
            }
        }

        async ValueTask TryCloseWithLogAsync(ISerialConnection c)
        {
            // Bounded by the transport: a port whose driver never completed a write is abandoned, not waited on.
            var closed = await c.TryCloseAsync();
            _logger.LogInformation("{Port} closed (was @ {Baud} baud){Abandoned}", port, baud, closed ? "" : "; the handle was abandoned");
        }
    }

    /// <returns><see cref="ProbeOutcome.Abandoned"/> or <see cref="ProbeOutcome.Busy"/> (see <see cref="GivenUp"/>)
    /// when the attempt's I/O ignored its budget and was abandoned, <see cref="ProbeOutcome.Matched"/> when its match
    /// was published.</returns>
    private async ValueTask<ProbeOutcome> RunSingleProbeAsync(
        string port,
        ISerialProbe probe,
        ISerialConnection conn,
        Func<SerialProbeMatch, bool>? onMatch,
        double budgetMultiplier = 1.0,
        CancellationToken cancellationToken = default)
    {

        var budget = TimeSpan.FromMilliseconds(probe.Budget.TotalMilliseconds * budgetMultiplier);

        using var probeScope = _logger.BeginScope(new Dictionary<string, object> { ["Probe"] = probe.Name, ["Budget"] = budget });

        // Tag the shared connection so the External _logger's "COM5 --> ..." / "<-- ..."
        // lines are attributed to this probe. Connection.VerboseTag is read on each
        // write/read; clearing it on exit leaves the handle in an untagged state for
        // the next probe (which sets its own tag on entry).
        var previousTag = conn.VerboseTag;
        conn.VerboseTag = probe.Name;

        // Drop stale bytes the previous probe may have left in the receive buffer.
        // Without this, e.g. leftover bytes from an unframed QHYCFW3 read can end
        // with a '#' that the next LX200 probe's TryReadTerminated matches instantly,
        // parsing garbage as a response and exiting in <1 ms instead of waiting for
        // the real reply. Matches the DiscardInBuffer() pattern in a from-scratch
        // PowerShell handshake: every exchange starts clean.
        conn.DiscardInBuffer();

        // Boot warm-up: some controllers reboot when the port opens (their USB bridge toggles DTR/RTS) and
        // ignore input until booted. Wait ISerialProbe.Warmup AFTER open, BEFORE the first handshake, not
        // counted against the per-attempt budget, then clear any boot-time chatter. Because the service
        // reopens the port per probe, the boot restarts each time, so this must run per probe. Default zero.
        if (probe.Warmup > TimeSpan.Zero)
        {
            await _timeProvider.SleepAsync(probe.Warmup, cancellationToken);
            conn.DiscardInBuffer();
        }

        var abandoned = false;
        try
        {
            for (var attempt = 1; attempt <= probe.MaxAttempts; attempt++)
            {
                using var cts = _timeProvider.CancelAfter(budget);
                using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, cts.Token);
 
                try
                {
                    // Two bounds. The budget cancels the linked token, which every cooperative read honours;
                    // the WaitAsync is for I/O that does not (see AbandonGrace) and gives the attempt up -- the
                    // task keeps running on a handle the caller is about to close, and TryClose is bounded too.
                    var attemptTask = probe.ProbeAsync(port, conn, linkedCts.Token).AsTask();
                    SerialProbeMatch? match;
                    try
                    {
                        match = await attemptTask.WaitAsync(budget + AbandonGrace, _timeProvider.System, cancellationToken);
                    }
                    catch (TimeoutException) when (!attemptTask.IsCompleted)
                    {
                        _logger.LogWarning("No answer to cancellation {Grace}ms after the {Budget}ms budget; abandoning this probe's I/O on {Port}.",
                            AbandonGrace.TotalMilliseconds, budget.TotalMilliseconds, port);
                        // Observe whatever the abandoned task eventually does (an I/O abort once the handle closes).
                        _ = attemptTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
                        abandoned = true;
                        return GivenUp(port, conn);
                    }

                    // The attempt came back, but only because a write inside it gave up on the driver: the
                    // port did not complete I/O, and "no match" is not what that means. Give the handle up.
                    if (conn.HasAbandonedIo)
                    {
                        _logger.LogWarning("{Port} did not complete an I/O the {Probe} probe had to abandon.", port, probe.Name);
                        abandoned = true;
                        return GivenUp(port, conn);
                    }

                    if (match is not null)
                    {
                        // onMatch is the verification gate: returns true to publish, false to
                        // discard (identity mismatch). In the general pass, onMatch is null,
                        // so all matches are published unconditionally.
                        // The port's identity first, so the verification gate compares the id the profile was saved
                        // with: where the USB bridge chip has a serial, the id ends in it, not in the port (#1090).
                        match = WithPortIdentity(match);
                        var publish = onMatch?.Invoke(match) ?? true;
                        if (publish)
                        {
                            PublishMatch(probe.Name, match);
                            _logger.LogInformation("Match -> {DeviceUri}", match.DeviceUri);
                            return ProbeOutcome.Matched;
                        }
                        return ProbeOutcome.NoMatch;
                    }

                    // Null = no match at the protocol level; no point retrying.
                    return ProbeOutcome.NoMatch;
                }
                catch (OperationCanceledException) when (cts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                {
                    _logger.LogDebug("Timeout after {Budget}ms (attempt {Attempt}/{Max}).",
                        budget.TotalMilliseconds, attempt, probe.MaxAttempts);
                    // Fall through to next attempt, if any.
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Probe threw - treating as no-match.");
                    return ProbeOutcome.NoMatch;
                }
            }

            return ProbeOutcome.NoMatch; // every attempt timed out: no match, but the port answered its cancellation
        }
        finally
        {
            // Post-probe drain: capture any bytes that arrived DURING or AFTER
            // this probe's cancellation (the OnStep ":GVP# → 0 without #" quirk
            // is the canonical case: the '0' shows up just after we time out
            // waiting for the '#'). Doing it here, before the VerboseTag reset,
            // attributes the drained-bytes log line to the probe that actually
            // triggered them rather than the next probe in line.
            if (!abandoned) // the abandoned attempt still owns the handle's I/O; do not touch it from here
            {
                try { conn.DiscardInBuffer(); }
                catch (Exception ex) { _logger.LogDebug(ex, "Post-probe drain failed on {Port} [{Probe}]", port, probe.Name); }
            }
            if (conn.HasAnswered)
            {
                _answeredPorts.TryAdd(port, 0);
            }
            conn.VerboseTag = previousTag;
        }
    }

    /// <summary>
    /// The match on the port its device is on now. A connect opens a device by its port's own key, so it can be open under another
    /// name than the one it was found with: by that old name a connected focuser would be dropped from the list, and the other
    /// one, which has the name now, kept twice. Null where a connect is refused: the device is not plugged in, and the one that has
    /// its old name open is another.
    /// </summary>
    private static SerialProbeMatch? OnItsPortNow(SerialProbeMatch match, IReadOnlyList<ListedSerialPort> listed)
        => StoredSerialPort.PortNow(match.DeviceUri, match.Port, listed) is not { } port ? null
            : StoredSerialPort.IsSamePort(port, match.Port) ? match
            : match with { Port = port, DeviceUri = StoredSerialPort.OnPort(match.DeviceUri, port) };

    /// <summary>
    /// The profile's devices, each to be verified on the port it is on now, so one whose port only changed its name is found at the
    /// first look. A device is left out where a connect to it is refused, and where no port has its key and the one with its old
    /// name has another's: two on one port would open it twice at once. The general probe finds whatever is on a port left out here.
    /// </summary>
    private static IReadOnlyList<PinnedSerialPort> OnTheirPortsNow(IReadOnlyList<PinnedSerialPort> pinned, IReadOnlyList<ListedSerialPort> listed)
    {
        var byKey = pinned.Select(p => StoredSerialPort.ByItsKey(p.ExpectedUri, listed)).ToArray();
        var now = new List<PinnedSerialPort>(pinned.Count);
        foreach (var (pin, itsPort) in pinned.Zip(byKey))
        {
            if (itsPort is not null)
            {
                now.Add(pin with { Port = itsPort });
            }
            else if (StoredSerialPort.PortNow(pin.ExpectedUri, pin.Port, listed) is not null && !byKey.Any(other => StoredSerialPort.IsSamePort(other, pin.Port)))
            {
                now.Add(pin);
            }
        }

        return now;
    }

    private void PublishMatch(string probeName, SerialProbeMatch match)
    {
        _results.AddOrUpdate(
            probeName,
            _ => [match],
            (_, existing) => existing.Add(match));
    }

    /// <summary>
    /// The match with its port's own identity on its URI (#1090), for every serial family at once, so no probe has to know
    /// about it; a port the enumeration did not describe comes back as it came.
    /// <list type="bullet">
    ///   <item>Noted: <see cref="DeviceQueryKey.PortIdentity"/>, how stable the port is, and <see cref="DeviceQueryKey.PortKey"/>,
    ///   the key that names it.</item>
    ///   <item>An id that ENDS IN ITS PORT (<see cref="DeviceUriExtensions.ModelKey"/>: <c>SkyGuider-Pro_COM14</c>) ends in
    ///   something steadier where the port has it (<see cref="SerialPortIdentity.IdSuffix"/>): on a <c>device</c> port the USB
    ///   bridge's serial (<c>SkyGuider-Pro_usb-0403-6001-A10MOSEFA</c>, the same in any socket; step 2), on a <c>socket</c> port
    ///   the socket (<c>SkyGuider-Pro_socket-1a2b3c4d</c>, the same whatever COM number Windows hands it; #2040). The port stays
    ///   in the query, where a re-discovery refreshes it. An id that names the hardware itself (a UUID, a serial) has no port in
    ///   it and is left alone, and so is a <c>name</c> port. <b>So is a serial that another listed port reports too</b>
    ///   (<see cref="SerialPortIdentity.SharedWithAnotherPort"/>: clone FT232 adapters ship one serial on every unit): the key
    ///   would name two units as one device, the hub's driver map is keyed on the id, and one of them would be lost; they keep
    ///   their COM ids, as before the key existed.</item>
    /// </list>
    /// </summary>
    private SerialProbeMatch WithPortIdentity(SerialProbeMatch match)
    {
        if (_external.SerialPortIdentityOf(match.Port) is not { } identity)
        {
            return match;
        }

        var uri = match.DeviceUri.WithQueryValues(
            (DeviceQueryKey.PortIdentity.Key, identity.KindName),
            (DeviceQueryKey.PortKey.Key, identity.Key));
        if (identity.IdSuffix is { } suffix && uri.ModelKey is { } model)
        {
            uri = new Uri($"{model}_{suffix}{uri.Query}{uri.Fragment}");
        }

        return match with { DeviceUri = uri };
    }

    /// <summary>
    /// Lower values probe first. 9600 is the LX200 workhorse and hosts the most probes
    /// (OnStep / Meade / QHYCFW3 / QFOC), so amortising the open cost across that
    /// group is the biggest win. Higher bauds run after.
    /// </summary>
    private static int BaudSortOrder(int baud) => baud switch
    {
        9600 => 0,
        115200 => 1,
        28800 => 2,
        _ => 3,
    };
}
