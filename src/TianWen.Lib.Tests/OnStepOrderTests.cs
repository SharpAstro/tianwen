using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TianWen.DAL;
using TianWen.Lib.Connections;
using TianWen.Lib.Devices;
using TianWen.Lib.Devices.Fake;
using TianWen.Lib.Devices.Meade;
using TianWen.Lib.Devices.OnStep;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// Two callers at once on an OnStep mount, whose moves, gotos and aborts are those of every LX200. What sets the mount going comes last of several exchanges, and a stop that was
/// given before it found nothing to stop, so the mount set off behind the stop. The newer order is given before each exchange of the older one in turn, on a mount of its own each
/// time, and where it waits, the older one goes on, so no thread's luck decides anything.
/// </summary>
public sealed class OnStepOrderTests(ITestOutputHelper output) : IDisposable
{
    private readonly TempFolders _temp = new();
    private DirectoryInfo? _folder;

    public void Dispose() => _temp.Dispose();

    private delegate ValueTask Order(IMountDriver mount, CancellationToken cancellationToken);

    private static Order Move(TelescopeAxis axis, double sidereal) => (mount, ct) => mount.MoveAxisAsync(axis, sidereal * MountJog.RateDegPerSec(1), ct);

    private static ValueTask AbortAsync(IMountDriver mount, CancellationToken cancellationToken) => mount.AbortSlewAsync(cancellationToken);

    // An hour, two and three west of the meridian, at the time and the place of the tests.
    private static ValueTask GotoAsync(IMountDriver mount, CancellationToken cancellationToken) => mount.BeginSlewRaDecAsync(22.8, 30, cancellationToken);

    private static ValueTask GotoElsewhereAsync(IMountDriver mount, CancellationToken cancellationToken) => mount.BeginSlewRaDecAsync(21.8, 10, cancellationToken);

    private static Order Track(bool isOn) => (mount, ct) => mount.SetTrackingAsync(isOn, ct);

    private static ValueTask SyncAsync(IMountDriver mount, CancellationToken cancellationToken) => mount.SyncRaDecAsync(20.8, 20, cancellationToken);

    private static ValueTask GoHomeAsync(IMountDriver mount, CancellationToken cancellationToken) => mount.FindHomeAsync(cancellationToken);

    private static ValueTask ParkAsync(IMountDriver mount, CancellationToken cancellationToken) => mount.ParkAsync(cancellationToken);

    /// <summary>Two orders, the command of the older one that must not go out once the newer one is given, if there is one, and what the mount does then.</summary>
    private static readonly Dictionary<string, (Order Older, Order Newer, string Unwanted, string Outcome)> Pairs = new()
    {
        ["a move west, let go of"] = (Move(TelescopeAxis.Primary, 8), Move(TelescopeAxis.Primary, 0), ":Mw#", ""),
        ["a move north, let go of"] = (Move(TelescopeAxis.Seconary, 8), Move(TelescopeAxis.Seconary, 0), ":Mn#", ""),
        ["a move west, then one east"] = (Move(TelescopeAxis.Primary, 8), Move(TelescopeAxis.Primary, -8), ":Mw#", "e"),
        ["a move west, and one north"] = (Move(TelescopeAxis.Primary, 8), Move(TelescopeAxis.Seconary, 8), "", "nw"),
        ["a move west, aborted"] = (Move(TelescopeAxis.Primary, 8), AbortAsync, ":Mw#", ""),
        ["a goto, aborted"] = (GotoAsync, AbortAsync, ":MS#", ""),
        ["a goto, and a park"] = (GotoAsync, ParkAsync, ":MS#", "parked"),
        ["going home, aborted"] = (GoHomeAsync, AbortAsync, ":hC#", ""),
        ["tracking on, then off"] = (Track(true), Track(false), "", ""),
        ["tracking off, then on"] = (Track(false), Track(true), "", "tracks"),
    };

    public static TheoryData<string> PairNames => [.. Pairs.Keys];

    [Theory(Timeout = 30_000)]
    [MemberData(nameof(PairNames))]
    public async Task NothingGoesOutBehindWhatEndedIt(string name)
    {
        var (older, newer, unwanted, outcome) = Pairs[name];
        var ct = TestContext.Current.CancellationToken;
        await AtEachPlaceAsync(older, newer, async (mount, board, sentByThen, failure) =>
        {
            unwanted.ShouldNotBeOneOf([.. board.Commands.Skip(sentByThen)]);
            $"{string.Concat(board.Moving.Order())}{(await mount.IsSlewingAsync(ct) ? "slews" : "")}{(await mount.IsTrackingAsync(ct) ? "tracks" : "")}{(await mount.AtParkAsync(ct) ? "parked" : "")}"
                .ShouldBe(outcome);
            (failure is null or InvalidOperationException).ShouldBeTrue($"{failure}"); // as a goto, a park and going home say to whoever waits for them
        }, ct);
    }

    /// <summary>As an OnStep's, but it is one command without an answer. Everything else is the same driver.</summary>
    [Fact(Timeout = 30_000)]
    public Task NoGotoGoesOutBehindTheParkOfAnLX200()
        => AtEachPlaceAsync(ConnectLX200Async, GotoAsync, ParkAsync, static (_, board, _, _) =>
        {
            board.Commands.ShouldContain(":hP#", "premise");
            board.Commands.ShouldNotContain(":MS#");
            return Task.CompletedTask;
        }, TestContext.Current.CancellationToken);

    [Fact(Timeout = 30_000)]
    public Task NoParkOfAnLX200GoesOutBehindAnAbort()
        => AtEachPlaceAsync(ConnectLX200Async, ParkAsync, AbortAsync, static (_, board, _, failure) =>
        {
            board.Commands[^1].ShouldBe(":Q#");
            board.Commands.ShouldNotContain(":hP#");
            failure.ShouldBeOfType<InvalidOperationException>().Message.ShouldEndWith("the park was aborted");
            return Task.CompletedTask;
        }, TestContext.Current.CancellationToken);

    /// <summary>A goto and a sync set the same target before they go by it. One that came between the two sent the mount to where the sync said that it was.</summary>
    [Theory(Timeout = 30_000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AGotoAndASyncKeepTheirTargets(bool isGotoFirst)
    {
        var ct = TestContext.Current.CancellationToken;
        var (goTo, sync) = (await TargetAndCommandAsync(GotoAsync), await TargetAndCommandAsync(SyncAsync));
        goTo.ShouldNotBe(sync, "premise");

        await AtEachPlaceAsync(isGotoFirst ? GotoAsync : SyncAsync, isGotoFirst ? SyncAsync : GotoAsync, (_, board, _, failure) =>
        {
            failure.ShouldBeNull();
            TargetsAndCommands(board).ShouldBeOneOf($"{goTo} {sync}", $"{sync} {goTo}");
            return Task.CompletedTask;
        }, ct);

        async Task<string> TargetAndCommandAsync(Order order)
        {
            var (mount, board, _) = await ConnectAsync(ct);
            await order(mount, ct);
            return TargetsAndCommands(board);
        }

        static string TargetsAndCommands(FakeOnStepSerialDevice board)
            => string.Join(' ', board.Commands.Where(static sent => sent is ":MS#" or ":CM#" || sent.StartsWith(":Sr", StringComparison.Ordinal) || sent.StartsWith(":Sd", StringComparison.Ordinal)));
    }

    /// <summary>
    /// The second slew looked whether the mount slews before the goto had set it going. The mount got both then: an OnStep halts at a goto in the middle of another and refuses it, so
    /// it went nowhere, and says nothing of the way home that it does not take, which was waited for until the timeout, four minutes.
    /// </summary>
    [Theory(Timeout = 30_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASecondSlewIsRefusedAlsoWhileAGotoIsBeingSent(bool isTheWayHome)
    {
        Order second = isTheWayHome ? GoHomeAsync : GotoElsewhereAsync;
        Exception? refusal = null;
        await AtEachPlaceAsync(GotoAsync, async (mount, ct) => refusal = await Record.ExceptionAsync(async () => await second(mount, ct)), (_, board, _, failure) =>
        {
            failure.ShouldBeNull();
            refusal.ShouldBeOfType<InvalidOperationException>().Message.ShouldContain("while a slew is still ongoing");
            board.Commands.Where(static command => command is ":MS#" or ":hC#").ShouldBe([":MS#"]);
            return Task.CompletedTask;
        }, TestContext.Current.CancellationToken);
    }

    /// <summary>An abort asked whether the mount slews, which a held move is not, and sent nothing where the answer was no, or was lost.</summary>
    [Fact(Timeout = 30_000)]
    public async Task AnAbortEndsAHeldMoveAndAsksNothing()
    {
        var ct = TestContext.Current.CancellationToken;
        var (mount, board, _) = await ConnectAsync(ct);
        await mount.SetTrackingAsync(true, ct);
        await Move(TelescopeAxis.Primary, 8)(mount, ct);
        board.Moving.ShouldBe(['w'], "premise");
        var before = board.Commands.Length;

        await mount.AbortSlewAsync(ct);

        board.Commands.Skip(before).ShouldBe([":Q#"]);
        board.Moving.ShouldBeEmpty();
        (await mount.IsTrackingAsync(ct)).ShouldBeTrue("a halt leaves the tracking alone");
    }

    /// <summary>A client that is gone by then has asked for it all the same.</summary>
    [Fact(Timeout = 30_000)]
    public async Task AStopIsSentThoughItsCallerHasGivenUp()
    {
        var (mount, board, _) = await ConnectAsync(TestContext.Current.CancellationToken);
        var before = board.Commands.Length;
        var gone = new CancellationToken(canceled: true);

        await mount.MoveAxisAsync(TelescopeAxis.Primary, 0, gone);
        await mount.MoveAxisAsync(TelescopeAxis.Seconary, 0, gone);
        await mount.AbortSlewAsync(gone);

        board.Commands.Skip(before).ShouldBe([":Qe#", ":Qw#", ":Qn#", ":Qs#", ":Q#"]);
    }

    /// <summary>The end of a move goes out also where something newer has the axis by then, since the mount may refuse that: it takes no park while a direction is held.</summary>
    [Fact(Timeout = 30_000)]
    public async Task TheEndOfAMoveIsSentThoughAParkIsNewer()
    {
        var ct = TestContext.Current.CancellationToken;
        var (mount, board, connection) = await ConnectAsync(ct);
        await Move(TelescopeAxis.Primary, 8)(mount, ct);
        Exception? refusal = null;
        connection.DoBeforeExchange(0, async () => refusal = await Record.ExceptionAsync(async () => await ParkAsync(mount, ct)));

        await Move(TelescopeAxis.Primary, 0)(mount, ct);

        refusal.ShouldBeOfType<InvalidOperationException>("premise");
        board.Moving.ShouldBeEmpty();
    }

    /// <summary>
    /// An OnStep whose park was aborted is not parked, and says no more than that. It was waited for until the timeout, four minutes. And one that was aborted before its command was
    /// out parked all the same, though whoever waited for it was told that it was aborted.
    /// </summary>
    [Theory(Timeout = 30_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AParkThatIsAbortedSaysSoAtOnce(bool isOnItsWay)
    {
        var ct = TestContext.Current.CancellationToken;
        var (mount, board, connection) = await ConnectAsync(ct);
        connection.DoBeforeExchange(isOnItsWay ? 1 : 0, () => mount.AbortSlewAsync(ct).AsTask());
        var clock = connection.Clock;
        var since = clock.GetUtcNow();

        (await Should.ThrowAsync<InvalidOperationException>(async () => await ParkAsync(mount, ct))).Message.ShouldEndWith("the park was aborted");

        board.Commands.Contains(":hP#").ShouldBe(isOnItsWay);
        (clock.GetUtcNow() - since).ShouldBeLessThan(TimeSpan.FromSeconds(1));
        clock.Advance(TimeSpan.FromMinutes(5));
        (await mount.AtParkAsync(ct)).ShouldBeFalse();
    }

    /// <summary>A pulse asks first whether the mount tracks. One that is aborted before that or behind it says nothing, since a guider counts a pulse that failed.</summary>
    [Theory(Timeout = 30_000)]
    [InlineData(0)]
    [InlineData(1)]
    public async Task NoPulseGoesOutBehindAnAbort(int exchangesBefore)
    {
        var ct = TestContext.Current.CancellationToken;
        var (mount, board, connection) = await ConnectAsync(ct);
        await mount.SetTrackingAsync(true, ct);
        var before = board.Commands.Length;
        connection.DoBeforeExchange(exchangesBefore, () => mount.AbortSlewAsync(ct).AsTask());

        await mount.StartPulseGuideAsync(GuideDirection.West, TimeSpan.FromMilliseconds(500), ct);

        board.Commands.Skip(before).Order(StringComparer.Ordinal).ShouldBe([":GU#", ":Q#"]);
    }

    private Task<(IMountDriver Mount, FakeOnStepSerialDevice Board, InterruptedConnection Connection)> ConnectAsync(CancellationToken cancellationToken) => ConnectAsync(
        static clock => new FakeOnStepSerialDevice(NullLogger.Instance, Encoding.Latin1, clock, siteLatitude: 48.2, siteLongitude: 16.3, isOpen: true),
        static (connection, services) => new OnStepMountDriver<InterruptedOnStep>(
            new InterruptedOnStep(new Uri("Mount://OnStepDevice/interrupted?port=test&latitude=48.2&longitude=16.3#Interrupted"), connection), services),
        cancellationToken);

    private Task<(IMountDriver Mount, FakeMeadeLX200SerialDevice Board, InterruptedConnection Connection)> ConnectLX200Async(CancellationToken cancellationToken) => ConnectAsync(
        static clock => new FakeMeadeLX200SerialDevice(NullLogger.Instance, Encoding.Latin1, clock, siteLatitude: 48.2, siteLongitude: 16.3, isOpen: true),
        static (connection, services) => new MeadeLX200ProtocolMountDriver(
            new InterruptedLX200(new Uri("Mount://MeadeDevice/interrupted?port=test&latitude=48.2&longitude=16.3#Interrupted"), connection), services),
        cancellationToken);

    private async Task<(IMountDriver Mount, TBoard Board, InterruptedConnection Connection)> ConnectAsync<TBoard>(
        Func<FakeTimeProviderWrapper, TBoard> plugIn, Func<InterruptedConnection, IServiceProvider, IMountDriver> drive, CancellationToken cancellationToken) where TBoard : FakeMeadeLX200SerialDevice
    {
        var clock = new FakeTimeProviderWrapper(new DateTimeOffset(2026, 11, 1, 20, 0, 0, TimeSpan.Zero));
        var board = plugIn(clock);
        var connection = new InterruptedConnection(board, clock);
        var mount = drive(connection, new FakeExternal(output, clock, _folder ??= _temp.Create("onstep-order")).BuildServiceProvider());
        await mount.ConnectAsync(cancellationToken);
        return (mount, board, connection);
    }

    private Task AtEachPlaceAsync(Order older, Order newer, Func<IMountDriver, FakeOnStepSerialDevice, int, Exception?, Task> look, CancellationToken cancellationToken)
        => AtEachPlaceAsync(ConnectAsync, older, newer, look, cancellationToken);

    /// <summary>Gives <paramref name="newer"/> before each exchange of <paramref name="older"/> in turn, and looks at the mount once both are over.</summary>
    /// <param name="look">Gets the mount, its board, how many commands that had been sent as the newer order was out, or had to wait, and what the older one threw.</param>
    private static async Task AtEachPlaceAsync<TBoard>(
        Func<CancellationToken, Task<(IMountDriver Mount, TBoard Board, InterruptedConnection Connection)>> connect,
        Order older, Order newer, Func<IMountDriver, TBoard, int, Exception?, Task> look, CancellationToken cancellationToken) where TBoard : FakeMeadeLX200SerialDevice
    {
        var wrongs = new List<string>();
        var place = 0;
        for (; ; place++)
        {
            var (mount, board, connection) = await connect(cancellationToken);
            Task? given = null;
            var sentByThen = 0;
            connection.DoBeforeExchange(place, () =>
            {
                given = newer(mount, cancellationToken).AsTask();
                sentByThen = board.Commands.Length;
                return Task.CompletedTask;
            });

            var failure = await Record.ExceptionAsync(async () => await older(mount, cancellationToken));
            if (given is null)
            {
                failure.ShouldBeNull();
                break; // it was all out before that place
            }
            await given;
            if (await Record.ExceptionAsync(() => look(mount, board, sentByThen, failure)) is { } wrong)
            {
                wrongs.Add($"place {place}: {wrong.Message}, behind {string.Join(' ', board.Commands.TakeLast(12))}");
            }
        }

        place.ShouldBeGreaterThan(0, "premise");
        wrongs.ShouldBeEmpty();
    }

    /// <summary>The connection to a simulated board, which has something else done, exchanges of its own included, before an exchange that a test chooses.</summary>
    private sealed class InterruptedConnection(FakeMeadeLX200SerialDevice board, FakeTimeProviderWrapper clock) : ISerialConnection
    {
        public FakeTimeProviderWrapper Clock => clock;

        private Func<Task>? _other;
        private int _exchangesBefore;

        /// <param name="exchangesBefore">How many exchanges from here on come before it.</param>
        public void DoBeforeExchange(int exchangesBefore, Func<Task> other) => (_exchangesBefore, _other) = (exchangesBefore, other);

        public async ValueTask<ResourceLock> WaitAsync(CancellationToken cancellationToken)
        {
            if (_other is { } other && _exchangesBefore-- == 0)
            {
                _other = null;
                await other();
            }
            return await board.WaitAsync(cancellationToken);
        }

        public bool IsOpen => board.IsOpen;

        public bool IsLost => board.IsLost;

        public TimeSpan ReplyTimeout { get => board.ReplyTimeout; set => board.ReplyTimeout = value; }

        public Encoding Encoding => board.Encoding;

        public ValueTask<bool> TryCloseAsync() => board.TryCloseAsync();

        public ValueTask DisposeAsync() => board.DisposeAsync();

        public void DiscardInBuffer() => ((ISerialConnection)board).DiscardInBuffer();

        public ValueTask<bool> TryWriteAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken) => board.TryWriteAsync(data, cancellationToken);

        public ValueTask<string?> TryReadTerminatedAsync(ReadOnlyMemory<byte> terminators, CancellationToken cancellationToken) => board.TryReadTerminatedAsync(terminators, cancellationToken);

        public ValueTask<string?> TryReadExactlyAsync(int count, CancellationToken cancellationToken) => board.TryReadExactlyAsync(count, cancellationToken);

        public ValueTask<int> TryReadTerminatedRawAsync(Memory<byte> message, ReadOnlyMemory<byte> terminators, CancellationToken cancellationToken)
            => board.TryReadTerminatedRawAsync(message, terminators, cancellationToken);

        public ValueTask<bool> TryReadExactlyRawAsync(Memory<byte> message, CancellationToken cancellationToken) => board.TryReadExactlyRawAsync(message, cancellationToken);
    }

    private sealed record InterruptedOnStep(Uri DeviceUri, InterruptedConnection Connection) : OnStepDevice(DeviceUri)
    {
        public override ValueTask<ISerialConnection?> ConnectSerialDeviceAsync(
            IExternal external, ILogger logger, ITimeProvider timeProvider, int baud = 9600, Encoding? encoding = null, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<ISerialConnection?>(Connection);
    }

    private sealed record InterruptedLX200(Uri DeviceUri, InterruptedConnection Connection) : MeadeDevice(DeviceUri)
    {
        public override ValueTask<ISerialConnection?> ConnectSerialDeviceAsync(
            IExternal external, ILogger logger, ITimeProvider timeProvider, int baud = 9600, Encoding? encoding = null, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<ISerialConnection?>(Connection);
    }
}
