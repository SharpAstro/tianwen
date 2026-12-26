using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using System.Threading.Tasks;
using TianWen.DAL;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Devices;
using TianWen.Lib.Devices.Fake;
using TianWen.Lib.Devices.Skywatcher;
using TianWen.Lib.Sequencing;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// Everything a Skywatcher mount is asked for, with the link failing at each exchange in turn: the command lost, its reply lost, or the
/// board's power cut just before it. The other Skywatcher tests aim a fault at one command somebody thought of; these find the commands by
/// watching a run without faults, so a command added to a sequence is tested from that day on.
/// </summary>
/// <remarks>
/// <para><b>What must hold when an exchange is lost:</b> the call did what it was asked all the same, or it threw and does it when asked again. What
/// it must never do is return as if all were well over a mount that does something else: whoever retries (<c>ResilientCall</c>)
/// retries on an exception.</para>
/// <para><b><see cref="KnownGaps"/></b> names each command for which that does not hold today. A test fails on one that is not named, and on a named one that
/// holds: whoever closes a gap deletes its entry.</para>
/// </remarks>
public sealed class SkywatcherLinkFaultTests(ITestOutputHelper output) : IDisposable
{
    private const double SiderealDegPerSec = 360.0 / 86164.0905;
    private const double JogDegPerSec = 2.0;

    /// <summary>What the simulated board, an EQ6, answers to :a.</summary>
    private const double StepsPerTurn = 9_024_000;

    /// <summary>By operation and fault, the commands whose loss nobody hears of though the mount does not do what it was asked.</summary>
    private static readonly Dictionary<(string Operation, LinkFault Fault), string[]> KnownGaps = new()
    {
        // An axis runs on, and the caller takes it for stopped.
        [("abort of a goto", LinkFault.CommandLost)] = [":L1", ":L2"],
        [("tracking off", LinkFault.CommandLost)] = [":K1"],
        [("end of a jog in RA", LinkFault.CommandLost)] = [":K1"],
        [("end of a jog in Dec", LinkFault.CommandLost)] = [":K2"],

        // It connects without the steps of a turn, or without the timer's frequency, and then does not track (skywatcher-protocol.md, "Known issues").
        [("connect", LinkFault.CommandLost)] = [":a1", ":b1"],
        [("connect", LinkFault.ReplyLost)] = [":a1", ":b1"],

        // The model stays where it was on one axis, and the driver takes the sync for done.
        [("sync", LinkFault.CommandLost)] = [":E1", ":E2"],

        // An axis does not start, or starts at the speed of its last move.
        [("tracking on", LinkFault.CommandLost)] = [":I1", ":J1"],
        [("jog in Dec", LinkFault.CommandLost)] = [":G2", ":I2", ":J2"],

        // Best effort by design, for a board that resumes tracking by itself. One that does not stands still; a run looks before it exposes (EnsureMountTracksAsync).
        [("tracking after a goto", LinkFault.CommandLost)] = [":f1", ":f2", ":I1", ":J1"],
        [("tracking after a goto", LinkFault.ReplyLost)] = [":f1", ":f2"],

        // The RA half of a flip does not start: the mount says it has flipped, half a turn from its target in RA.
        [("meridian flip", LinkFault.CommandLost)] = [":G1", ":J1"],
        [("jog in RA", LinkFault.CommandLost)] = [":G1", ":I1", ":J1"],
        [("jog in RA over tracking", LinkFault.CommandLost)] = [":I1"],

        // The pulse does not move the mount, or not as far as asked, and returns as if it had.
        [("guide pulse in RA", LinkFault.CommandLost)] = [":I1"],
        [("guide pulse in Dec", LinkFault.CommandLost)] = [":J2"],
        [("guide pulse in RA, not tracking", LinkFault.CommandLost)] = [":I1", ":J1"],
        // With :H2 lost the micro-GOTO goes where the last one was told to, far past the pulse.
        [("guide pulse in Dec as a goto", LinkFault.CommandLost)] = [":G2", ":H2", ":J2"],

        // The shutter stays shut, or its line stays on.
        [("camera snap", LinkFault.CommandLost)] = [":O1"],

        // The board keeps the guide speed it had on that axis.
        [("guide rate", LinkFault.CommandLost)] = [":P1", ":P2"],
    };

    /// <summary>
    /// The operations after which a power cut is seen late: not at the next poll but as the position is next written down, or at the next move, whichever is
    /// first. The pulse goes on after the cut and turns the axis a few steps, and the poll asks the board of its power only where both encoders read home exactly.
    /// </summary>
    private static readonly string[] SeenLate = ["guide pulse in RA", "guide pulse in RA, not tracking", "guide pulse in Dec", "guide pulse in Dec as a goto"];

    private readonly TempFolders _temp = new();
    private DirectoryInfo? _folder;

    public void Dispose() => _temp.Dispose();

    /// <summary>
    /// Keeps in memory what a mount writes down of its position, several times per operation. On disk that was nearly all the time these tests took: they
    /// build a mount for each exchange, some 640 in all.
    /// </summary>
    private sealed class ExternalInMemory(ITestOutputHelper output, FakeTimeProviderWrapper clock, DirectoryInfo folder) : FakeExternal(output, clock, folder), IExternal
    {
        private readonly ConcurrentDictionary<string, byte[]> _files = new();

        async Task IExternal.AtomicWriteAsync(string filePath, Func<Stream, CancellationToken, Task> writeAction, CancellationToken ct)
        {
            using var content = new MemoryStream();
            await writeAction(content, ct);
            _files[filePath] = content.ToArray();
        }

        Task<T?> IExternal.TryReadJsonAsync<T>(string filePath, JsonTypeInfo<T> jsonTypeInfo, ILogger? logger, CancellationToken ct) where T : class
            => Task.FromResult(_files.TryGetValue(filePath, out var content) ? JsonSerializer.Deserialize(content, jsonTypeInfo) : null);
    }

    private sealed record Rig(IMountDriver Mount, LossySkywatcherLink Link, FakeTimeProviderWrapper Clock)
    {
        /// <summary>Where the operation under test wants the mount to be.</summary>
        public (double Ra, double Dec) Target { get; set; }

        /// <summary>The side of the pier a flip under test is to reach.</summary>
        public PointingState? FlipTo { get; set; }

        /// <summary>What the last guide pulse moved otherwise than asked, or null.</summary>
        public string? PulseMissed { get; set; }
    }

    /// <param name="Before">Brings a connected mount to where the operation starts, over a link that loses nothing.</param>
    /// <param name="Ask">The operation, waited for as its callers do.</param>
    /// <param name="Wrong">What is not as it was asked, or null. It looks at the board, or at what the driver says of it.</param>
    /// <param name="Connects">The operation is the connect itself.</param>
    /// <param name="Query">More of the mount's URI.</param>
    private sealed record Operation(
        Func<Rig, CancellationToken, Task> Before,
        Func<Rig, CancellationToken, Task> Ask,
        Func<Rig, CancellationToken, Task<string?>> Wrong,
        bool Connects = false,
        string Query = "");

    private static readonly Dictionary<string, Operation> Operations = new()
    {
        ["connect"] = new(
            (_, _) => Task.CompletedTask,
            (rig, ct) => rig.Mount.ConnectAsync(ct).AsTask(),
            async (rig, ct) =>
            {
                if (!rig.Mount.Connected)
                {
                    return null; // it says so
                }
                await rig.Mount.SetTrackingAsync(true, ct);
                return NotTracking(rig) is { } wrong ? $"it is connected, and told to track {wrong}" : null;
            },
            Connects: true),
        ["tracking on"] = new(
            AwayFromHomeAsync,
            (rig, ct) => rig.Mount.SetTrackingAsync(true, ct).AsTask(),
            (rig, _) => Task.FromResult(NotTracking(rig))),
        ["tracking off"] = new(
            TrackingAsync,
            (rig, ct) => rig.Mount.SetTrackingAsync(false, ct).AsTask(),
            (rig, ct) => StillRunningAsync(rig, "1", ct)),
        ["goto"] = new(AwayFromHomeAsync, GotoAsync, NotAtTargetAsync),
        ["tracking after a goto"] = new(AwayFromHomeAsync, GotoAsync, (rig, _) => Task.FromResult(NotTracking(rig))),
        ["abort of a goto"] = new(
            async (rig, ct) =>
            {
                await AwayFromHomeAsync(rig, ct);
                await BeginGotoAsync(rig, degreesAway: 20, ct);
                rig.Clock.Advance(TimeSpan.FromSeconds(1));
                (await rig.Mount.IsSlewingAsync(ct)).ShouldBeTrue("premise: the goto is under way");
            },
            (rig, ct) => rig.Mount.AbortSlewAsync(ct).AsTask(),
            (rig, ct) => StillRunningAsync(rig, "12", ct)),
        ["sync"] = new(
            AwayFromHomeAsync,
            async (rig, ct) =>
            {
                rig.Target = (CoordinateUtils.ConditionRA(await RaAtHourAngleAsync(rig, StartHourAngle, ct) + 0.1), StartDec + 1);
                await rig.Mount.SyncRaDecAsync(rig.Target.Ra, rig.Target.Dec, ct);
            },
            NotAtTargetAsync),
        ["jog in Dec"] = new(
            AwayFromHomeAsync,
            (rig, ct) => rig.Mount.MoveAxisAsync(TelescopeAxis.Seconary, JogDegPerSec, ct).AsTask(),
            (rig, ct) => NotMovingAtAsync(rig, '2', JogDegPerSec, ct)),
        ["jog in RA"] = new(
            AwayFromHomeAsync,
            (rig, ct) => rig.Mount.MoveAxisAsync(TelescopeAxis.Primary, 8 * SiderealDegPerSec, ct).AsTask(),
            (rig, ct) => NotMovingAtAsync(rig, '1', 8 * SiderealDegPerSec, ct)),
        ["jog in RA over tracking"] = new(
            TrackingAsync,
            (rig, ct) => rig.Mount.MoveAxisAsync(TelescopeAxis.Primary, 8 * SiderealDegPerSec, ct).AsTask(),
            // The jog's rate is added to tracking.
            (rig, ct) => NotMovingAtAsync(rig, '1', 9 * SiderealDegPerSec, ct)),
        ["end of a jog in Dec"] = new(
            async (rig, ct) =>
            {
                await AwayFromHomeAsync(rig, ct);
                await rig.Mount.MoveAxisAsync(TelescopeAxis.Seconary, JogDegPerSec, ct);
            },
            (rig, ct) => rig.Mount.MoveAxisAsync(TelescopeAxis.Seconary, 0, ct).AsTask(),
            (rig, ct) => StillRunningAsync(rig, "2", ct)),
        ["end of a jog in RA"] = new(
            async (rig, ct) =>
            {
                await AwayFromHomeAsync(rig, ct);
                await rig.Mount.MoveAxisAsync(TelescopeAxis.Primary, JogDegPerSec, ct);
            },
            (rig, ct) => rig.Mount.MoveAxisAsync(TelescopeAxis.Primary, 0, ct).AsTask(),
            (rig, ct) => StillRunningAsync(rig, "1", ct)),
        ["end of a jog in RA over tracking"] = new(
            async (rig, ct) =>
            {
                await TrackingAsync(rig, ct);
                await rig.Mount.MoveAxisAsync(TelescopeAxis.Primary, 8 * SiderealDegPerSec, ct);
            },
            (rig, ct) => rig.Mount.MoveAxisAsync(TelescopeAxis.Primary, 0, ct).AsTask(),
            (rig, _) => Task.FromResult(NotTracking(rig))),
        ["guide pulse in RA"] = new(
            TrackingAsync,
            (rig, ct) => PulseAsync(rig, GuideDirection.West, ct),
            (rig, _) => Task.FromResult(rig.PulseMissed ?? NotTracking(rig))),
        ["guide pulse in Dec"] = new(
            TrackingAsync,
            (rig, ct) => PulseAsync(rig, GuideDirection.North, ct),
            async (rig, ct) => rig.PulseMissed ?? await StillRunningAsync(rig, "2", ct) ?? NotTracking(rig)),
        ["guide pulse in RA, not tracking"] = new(
            AwayFromHomeAsync,
            (rig, ct) => PulseAsync(rig, GuideDirection.West, ct),
            async (rig, ct) => rig.PulseMissed ?? await StillRunningAsync(rig, "1", ct)),
        ["guide pulse in Dec as a goto"] = new(
            TrackingAsync,
            (rig, ct) => PulseAsync(rig, GuideDirection.North, ct),
            async (rig, ct) => rig.PulseMissed ?? await StillRunningAsync(rig, "2", ct) ?? NotTracking(rig),
            Query: "&decPulseGoto=true"),
        ["meridian flip"] = new(
            TrackingAsync,
            async (rig, ct) =>
            {
                var flipped = await rig.Mount.GetSideOfPierAsync(ct) is PointingState.Normal ? PointingState.ThroughThePole : PointingState.Normal;
                rig.FlipTo ??= flipped; // asked again, it is the same side that is wanted
                await rig.Mount.SetSideOfPierAsync(rig.FlipTo.Value, ct);
                (await rig.Mount.WaitForSlewCompleteAsync(ct)).ShouldBeTrue("the flip ends");
            },
            async (rig, ct) => await rig.Mount.GetSideOfPierAsync(ct) != rig.FlipTo ? "it has not flipped" : await NotAtTargetAsync(rig, ct)),
        ["camera snap"] = new(
            AwayFromHomeAsync,
            (rig, ct) => rig.Mount.CameraSnapAsync(new CameraSnapSettings(TimeSpan.FromSeconds(1), TimeSpan.Zero, 1), ct).AsTask(),
            (rig, _) => Task.FromResult(rig.Link.Board.SnapActive ? "the shutter line is still on"
                : rig.Link.Board.SnapsTaken == 0 ? "the shutter line never went on"
                : null)),
        ["guide rate"] = new(
            AwayFromHomeAsync,
            (rig, ct) => rig.Mount.SetGuideRateDeclinationAsync(SiderealDegPerSec, ct).AsTask(),
            // Index 0 is 1x; a board starts at another, and connect leaves the driver's own.
            (rig, _) => Task.FromResult(rig.Link.Board.GuideSpeedIndices is (0, 0) ? null : $"the board's guide speeds are indices {rig.Link.Board.GuideSpeedIndices} and not 1x")),
        ["park"] = new(
            AwayFromHomeAsync,
            async (rig, ct) =>
            {
                await rig.Mount.ParkAsync(ct);
                await rig.Mount.WaitForSlewCompleteAsync(ct);
            },
            async (rig, ct) => await rig.Mount.AtParkAsync(ct) ? NotAtHome(rig) : "it does not say that it is parked"),
        ["home"] = new(
            AwayFromHomeAsync,
            (rig, ct) => rig.Mount.FindHomeAsync(ct).AsTask(),
            (rig, _) => Task.FromResult(NotAtHome(rig))),
        ["sync of a mount that lost its position"] = new(
            PositionLostAsync,
            (rig, ct) => rig.Mount.SyncRaDecAsync(rig.Target.Ra, rig.Target.Dec, ct).AsTask(),
            async (rig, ct) => rig.Mount.PositionLoss is null ? await NotAtTargetAsync(rig, ct) : "it still says that it lost its position"),
        ["restore of a lost position"] = new(
            PositionLostAsync,
            (rig, ct) => rig.Mount.RestorePositionAsync(MountPositionRestore.LastKnown, ct).AsTask(),
            async (rig, ct) => rig.Mount.PositionLoss is null ? await NotAtTargetAsync(rig, ct) : "it still says that it lost its position"),
    };

    public static TheoryData<string, LinkFault> EveryOperationAndLoss
    {
        get
        {
            var data = new TheoryData<string, LinkFault>();
            foreach (var name in Operations.Keys)
            {
                data.Add(name, LinkFault.CommandLost);
                data.Add(name, LinkFault.ReplyLost);
            }
            return data;
        }
    }

    /// <summary>The operations of a mount that knows where it is, away from home: the ones a power cut takes something from.</summary>
    public static TheoryData<string> EveryOperationWithAPositionToLose
        => [.. Operations.Where(operation => operation.Value is { Connects: false } && operation.Value.Before != PositionLostAsync)
            .DistinctBy(operation => operation.Value.Ask) // the goto is asked in two ways whether it did what it should
            .Select(operation => operation.Key)];

    [Theory(Timeout = 30_000)]
    [MemberData(nameof(EveryOperationAndLoss))]
    public async Task ALostExchangeIsMadeGoodOrHeardOf(string name, LinkFault fault)
    {
        var ct = TestContext.Current.CancellationToken;
        var operation = Operations[name];
        var commands = await CommandsOfAsync(operation, ct);

        var silent = new List<string>();
        for (var at = 0; at < commands.Length; at++)
        {
            var rig = await ReadyAsync(operation, ct);
            var lost = at;
            rig.Link.Watch(exchange => exchange == lost ? fault : LinkFault.None);
            Exception? heard = null;
            try
            {
                await operation.Ask(rig, ct);
            }
            // An assertion of the test's own (a goto that does not end) is a failure, not the driver saying so.
            catch (Exception ex) when (ex is not (OperationCanceledException or ShouldAssertException))
            {
                heard = ex;
            }

            rig.Link.Watch();
            if (heard is not null)
            {
                await operation.Ask(rig, ct); // the link is whole again: what was refused is done now
            }
            if (await operation.Wrong(rig, ct) is { } wrong)
            {
                heard.ShouldBeNull($"{name}: exchange {at}, {commands[at]}, was lost and heard of, and asked again {wrong}");
                output.WriteLine($"exchange {at}, {commands[at]}: {wrong}");
                silent.Add(commands[at][..3]);
            }
        }

        string[] expected = KnownGaps.TryGetValue((name, fault), out var known) ? known : [];
        silent.Distinct().ShouldBe(expected, ignoreOrder: true, customMessage:
            $"{name}, {fault}: the commands whose loss nobody hears of. One too many is a new gap; one too few is closed, so delete it from {nameof(KnownGaps)}");
    }

    /// <summary>
    /// Wherever in an operation the power goes, the next look at the mount says that its position is lost: it is not parked, not at its target, and it refuses to move
    /// until the position is restored (#1954). A mount that stood at home as its power went has lost nothing.
    /// </summary>
    /// <remarks>
    /// Whether an axis runs afterwards is not asked. The simulated board takes the rest of a goto though its axes are not initialised, and what a
    /// real one answers there has not been looked at.
    /// </remarks>
    [Theory(Timeout = 30_000)]
    [MemberData(nameof(EveryOperationWithAPositionToLose))]
    public async Task APowerCutInTheMiddleIsSeenAtTheNextPoll(string name)
    {
        var ct = TestContext.Current.CancellationToken;
        var operation = Operations[name];
        var commands = await CommandsOfAsync(operation, ct);

        var cutsAwayFromHome = 0;
        var seenLate = false;
        for (var at = 0; at < commands.Length; at++)
        {
            var rig = await ReadyAsync(operation, ct);
            var cut = at;
            rig.Link.Watch(exchange => exchange == cut ? LinkFault.PowerCut : LinkFault.None);
            try
            {
                await operation.Ask(rig, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                output.WriteLine($"cut before exchange {at}, {commands[at]}: {ex.Message}");
            }
            var stoodAt = rig.Link.CutAt ?? throw new InvalidOperationException($"{name}: exchange {at} was never reached, so nothing was cut");
            rig.Link.Watch();

            await PollAsync(rig, ct);
            if (stoodAt is (0, 0))
            {
                continue;
            }
            cutsAwayFromHome++;
            var where = $"{name}: power cut before exchange {at}, {commands[at]}, at {stoodAt}";
            if (rig.Mount.PositionLoss is null)
            {
                SeenLate.ShouldContain(name, $"{where}: the next poll says nothing of it");
                seenLate = true;
                rig.Clock.Advance(SkywatcherMountDriverBase<LossySkywatcherDevice>.RememberStillInterval);
                await PollAsync(rig, ct);
            }
            rig.Mount.PositionLoss.ShouldNotBeNull(where);
            (await rig.Mount.AtParkAsync(ct)).ShouldBeFalse(where);
            await Should.ThrowAsync<InvalidOperationException>(async () => await rig.Mount.BeginSlewRaDecAsync(rig.Target.Ra, rig.Target.Dec, ct), where);
        }
        seenLate.ShouldBe(SeenLate.Contains(name), $"{name}: one that is seen at once now is deleted from {nameof(SeenLate)}");
        cutsAwayFromHome.ShouldBeGreaterThan(0, "premise: there was a position to lose");
    }

    /// <summary>The commands the operation sends over a link that loses nothing; that it does what it is asked there is the premise of every fault.</summary>
    private async Task<string[]> CommandsOfAsync(Operation operation, CancellationToken cancellationToken)
    {
        var rig = await ReadyAsync(operation, cancellationToken);
        rig.Link.Watch();
        await operation.Ask(rig, cancellationToken);
        string[] commands = [.. rig.Link.Sent];
        (await operation.Wrong(rig, cancellationToken)).ShouldBeNull("premise: over a link that loses nothing it does what it is asked");
        output.WriteLine($"{commands.Length} exchanges: {string.Join(' ', commands)}");
        commands.ShouldNotBeEmpty();
        return commands;
    }

    private async Task<Rig> ReadyAsync(Operation operation, CancellationToken cancellationToken)
    {
        var clock = new FakeTimeProviderWrapper(new DateTimeOffset(2026, 11, 1, 20, 0, 0, TimeSpan.Zero));
        var sp = new ExternalInMemory(output, clock, _folder ??= _temp.Create("link-fault")).BuildServiceProvider();
        var link = new LossySkywatcherLink(new FakeSkywatcherSerialDevice(NullLogger.Instance, Encoding.ASCII, clock, isOpen: true)
        {
            // Else the board itself resumes tracking after a goto, and hides that nobody told it to.
            StopsAtTheEndOfAGoto = true
        });
        var device = new LossySkywatcherDevice(new Uri($"Mount://SkywatcherDevice/link-fault?port=test&latitude=48.2&longitude=16.3{operation.Query}#Link fault"), link);
        var rig = new Rig(new Mount(device, sp).Driver, link, clock);
        if (!operation.Connects)
        {
            await rig.Mount.ConnectAsync(cancellationToken);
            rig.Mount.Connected.ShouldBeTrue("premise: a link that loses nothing connects");
        }
        await operation.Before(rig, cancellationToken);
        return rig;
    }

    // A few degrees from home on both axes, so that a park and a homing are short and every exchange of theirs can be tried.
    private const double StartHourAngle = 5.8;
    private const double StartDec = 86;

    private static async Task<double> RaAtHourAngleAsync(Rig rig, double hourAngle, CancellationToken cancellationToken)
        => CoordinateUtils.ConditionRA(await rig.Mount.GetSiderealTimeAsync(cancellationToken) - hourAngle);

    private static async Task AwayFromHomeAsync(Rig rig, CancellationToken cancellationToken)
    {
        rig.Target = (await RaAtHourAngleAsync(rig, StartHourAngle, cancellationToken), StartDec);
        await rig.Mount.SyncRaDecAsync(rig.Target.Ra, rig.Target.Dec, cancellationToken);
        var (ra, dec) = rig.Link.Board.Steps;
        (ra != 0 && dec != 0).ShouldBeTrue($"premise: both axes stand away from home, not at {ra} and {dec}");
    }

    private static async Task TrackingAsync(Rig rig, CancellationToken cancellationToken)
    {
        await AwayFromHomeAsync(rig, cancellationToken);
        await rig.Mount.SetTrackingAsync(true, cancellationToken);
        NotTracking(rig).ShouldBeNull("premise: it tracks");
    }

    private static async Task PositionLostAsync(Rig rig, CancellationToken cancellationToken)
    {
        await AwayFromHomeAsync(rig, cancellationToken);
        rig.Link.Board.PowerCycle();
        await rig.Mount.GetRightAscensionAsync(cancellationToken);
        await rig.Mount.GetDeclinationAsync(cancellationToken);
        rig.Mount.PositionLoss.ShouldNotBeNull("premise: the position is lost");
    }

    private static async Task BeginGotoAsync(Rig rig, double degreesAway, CancellationToken cancellationToken)
    {
        rig.Target = (await RaAtHourAngleAsync(rig, StartHourAngle - degreesAway / 15, cancellationToken), StartDec - degreesAway);
        await rig.Mount.BeginSlewRaDecAsync(rig.Target.Ra, rig.Target.Dec, cancellationToken);
    }

    private static async Task GotoAsync(Rig rig, CancellationToken cancellationToken)
    {
        await BeginGotoAsync(rig, degreesAway: 2, cancellationToken);
        (await rig.Mount.WaitForSlewCompleteAsync(cancellationToken)).ShouldBeTrue("the goto ends");
    }

    /// <summary>What every status loop reads.</summary>
    private static async Task PollAsync(Rig rig, CancellationToken cancellationToken)
    {
        await rig.Mount.IsSlewingAsync(cancellationToken);
        await rig.Mount.GetRightAscensionAsync(cancellationToken);
        await rig.Mount.GetDeclinationAsync(cancellationToken);
    }

    private static readonly TimeSpan Pulse = TimeSpan.FromSeconds(2);

    /// <summary>Pulses, and notes in <see cref="Rig.PulseMissed"/> where the axis of the pulse travelled other than asked meanwhile.</summary>
    private static async Task PulseAsync(Rig rig, GuideDirection direction, CancellationToken cancellationToken)
    {
        var ra = direction is GuideDirection.West or GuideDirection.East;
        var guideRate = await rig.Mount.GetGuideRateRightAscensionAsync(cancellationToken);
        var tracking = rig.Link.Board.RaMotion.Running;
        if (!ra)
        {
            // Asked again, the first try's micro-GOTO may still be on its way: its steps are not this pulse's.
            for (var waited = 0; waited < 100 && await rig.Link.IsRunningAsync('2', cancellationToken); waited++)
            {
                rig.Clock.Advance(TimeSpan.FromMilliseconds(100));
            }
        }
        var from = rig.Link.Board.Steps;
        var started = rig.Clock.GetTimestamp();

        await rig.Mount.StartPulseGuideAsync(direction, Pulse, cancellationToken);
        while (await rig.Mount.IsPulseGuidingAsync(cancellationToken))
        {
            await Task.Delay(1, cancellationToken);
        }

        await rig.Link.IsRunningAsync('1', cancellationToken); // the board moves its axes up to now as it is asked
        var to = rig.Link.Board.Steps;
        var travelled = ra ? to.Ra - from.Ra : to.Dec - from.Dec;
        // Westward and northward run forward here. An RA pulse adds to sidereal: tracking goes on beside it, and on a mount that does not track
        // the driver runs the axis at the sum for the pulse's length.
        var expected = guideRate * Pulse.TotalSeconds;
        if (ra)
        {
            var sidereal = tracking ? ((ITimeProvider)rig.Clock).GetElapsedTime(started) : Pulse;
            expected = (direction is GuideDirection.West ? expected : -expected) + SiderealDegPerSec * sidereal.TotalSeconds;
        }
        else if (direction is GuideDirection.South)
        {
            expected = -expected;
        }
        var expectedSteps = expected * StepsPerTurn / 360.0;
        rig.PulseMissed = Math.Abs(travelled - expectedSteps) > 3
            ? $"the pulse moved {(ra ? "RA" : "Dec")} {travelled} steps and not {expectedSteps:F0}"
            : null;
    }

    private static async Task<string?> NotMovingAtAsync(Rig rig, char axis, double degPerSec, CancellationToken cancellationToken)
    {
        int Steps() => axis == '1' ? rig.Link.Board.Steps.Ra : rig.Link.Board.Steps.Dec;
        await rig.Link.IsRunningAsync(axis, cancellationToken); // the board moves its axes up to now as it is asked
        var from = Steps();
        rig.Clock.Advance(TimeSpan.FromSeconds(1));
        await rig.Link.IsRunningAsync(axis, cancellationToken);
        var moved = (Steps() - from) * 360.0 / StepsPerTurn;
        return Math.Abs(moved - degPerSec) > 0.05 * degPerSec ? $"axis {axis} moves at {moved:F4} deg/s and not at {degPerSec:F4}" : null;
    }

    private static string? NotTracking(Rig rig)
    {
        var (running, forward, highSpeed, degPerSec) = rig.Link.Board.RaMotion;
        return !running ? "RA does not run"
            : !forward || highSpeed || Math.Abs(degPerSec - SiderealDegPerSec) > 0.01 * SiderealDegPerSec
                ? $"RA runs {(forward ? "forward" : "backward")} at {degPerSec / SiderealDegPerSec:F2}x sidereal"
                : null;
    }

    private static async Task<string?> StillRunningAsync(Rig rig, string axes, CancellationToken cancellationToken)
    {
        foreach (var axis in axes)
        {
            if (await rig.Link.IsRunningAsync(axis, cancellationToken))
            {
                return $"axis {axis} still runs";
            }
        }
        return null;
    }

    private static async Task<string?> NotAtTargetAsync(Rig rig, CancellationToken cancellationToken)
    {
        var ra = await rig.Mount.GetRightAscensionAsync(cancellationToken);
        var dec = await rig.Mount.GetDeclinationAsync(cancellationToken);
        var raOff = Math.Abs(CoordinateUtils.ConditionHA(ra - rig.Target.Ra)) * 15 * Math.Cos(rig.Target.Dec * Math.PI / 180);
        return raOff > 0.02 || Math.Abs(dec - rig.Target.Dec) > 0.02
            ? $"the mount reads {ra:F3} h {dec:F2} and not {rig.Target.Ra:F3} h {rig.Target.Dec:F2}"
            : null;
    }

    private static string? NotAtHome(Rig rig) => rig.Link.Board.Steps is (0, 0) ? null : $"the encoders read {rig.Link.Board.Steps} and not home";
}
