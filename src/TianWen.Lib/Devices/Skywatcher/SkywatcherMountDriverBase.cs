using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TianWen.DAL;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Astrometry.SOFA;
using TianWen.Lib.Connections;
using TianWen.Lib.Devices.Discovery;
using TianWen.Lib.Devices.Guider;
using static TianWen.Lib.Astrometry.Constants;

namespace TianWen.Lib.Devices.Skywatcher;

internal record struct SkywatcherDeviceInfo(ISerialConnection SerialDevice);

/// <summary>
/// Abstract base driver for Skywatcher motor controller mounts (EQ6, HEQ5, AzEQ6, EQ6-R, AzGTi, etc.).
/// Two-axis GEM using Skywatcher motor controller protocol over serial (9600/115200 baud) or WiFi (UDP 11880).
/// </summary>
internal abstract class SkywatcherMountDriverBase<TDevice>(TDevice device, IServiceProvider serviceProvider)
    : DeviceDriverBase<TDevice, SkywatcherDeviceInfo>(device, serviceProvider), IMountDriver
    where TDevice : DeviceBase
{
    private static readonly Encoding _encoding = Encoding.ASCII;
    private static readonly ReadOnlyMemory<byte> CrTerminator = "\r"u8.ToArray();

    // Mount hardware parameters (populated during InitDeviceAsync)
    private uint _cprRa;
    private uint _cprDec;
    private uint _tmrFreq;
    private uint _highSpeedRatio = 16;
    private uint _wormPeriodRa; // steps per worm revolution (from :s command), 0 if unknown
    private uint _wormPeriodDec;
    private SkywatcherFirmwareInfo _firmwareInfo;
    private SkywatcherCapabilities _capabilities;
    private bool _supportsAdvancedCommands;

    // Axis state
    private int _posRa; // encoder steps relative to home (0x800000)
    private int _posDec;
    private volatile bool _isSlewingRa;
    private volatile bool _isSlewingDec;

    /// <summary>
    /// How far a park got. Its two gotos take up to a minute, and the protocol has no word for their end: a poll finds it (<see cref="IsSlewingAsync"/>). Until then the
    /// mount slews and is not parked, as ASCOM has it. Any other move ends a park; an abort, a lost position and a new connection end one that is on its way.
    /// </summary>
    private enum ParkProgress { NotParked, OnItsWay, Parked }

    private volatile ParkProgress _park;
    private int _slewsToPark; // how many times the park under way has slewed, its first time included; see MaxSlewsHome

    private void EndParkOnItsWay() => Interlocked.CompareExchange(ref _park, ParkProgress.NotParked, ParkProgress.OnItsWay);

    private long _goingHome; // the number of the order that has the mount go home (FindHomeAsync), from its first command until it is over, or 0

    private bool IsGoingHome => Volatile.Read(ref _goingHome) is not 0;

    /// <summary>Whether a goto, a park or a going home is on its way. It is, too, where the axes stand and nobody has looked yet whether that is the end of it.</summary>
    private bool IsUnderWay => !double.IsNaN(_gotoTargetRa) || _park is ParkProgress.OnItsWay || IsGoingHome;

    /// <summary>Nothing goes on with a goto, a park or a going home from here on. Under <see cref="_orders"/>.</summary>
    private void EndWhatIsUnderWay()
    {
        _gotoTargetRa = double.NaN;
        EndParkOnItsWay();
        Volatile.Write(ref _goingHome, 0);
    }

    /// <summary>
    /// An order that takes several commands, and whether a newer one has ended it before they were all out: its stop, an abort, or what takes its axis. Whatever ends one writes
    /// that down before its own first command, or together with it (<see cref="BeginsWith"/>), and a command needs the port. So an order looks with the port in its hand, before
    /// each of its commands (<see cref="SendCommandRawAsync"/>): none of them goes out behind its end, and what ends it waits for nobody. The rest of a jog went out behind the
    /// release of its button, a start whose first try was lost included, and the axis ran on with nobody holding it.
    /// </summary>
    private readonly struct Order
    {
        private readonly string? _ended;
        private readonly Func<long>? _newestEnd;

        /// <param name="number">Higher than that of every order before it.</param>
        /// <param name="ended">What its caller is told where it is ended.</param>
        /// <param name="newestEnd">The number of the newest order that ends those of this kind which are older.</param>
        public Order(long number, string ended, Func<long> newestEnd, CancellationToken cancellationToken)
        {
            Number = number;
            _ended = ended;
            _newestEnd = newestEnd;
            CancellationToken = cancellationToken;
        }

        public long Number { get; }

        /// <summary>That of its caller, or nobody's once one has begun that <see cref="BeginsWith"/> is seen through.</summary>
        public CancellationToken CancellationToken
        {
            get => Beginning is { IsSeenThrough: true, IsYetToCome: false } ? CancellationToken.None : field;
            init;
        }

        public bool IsEnded => _newestEnd is { } newestEnd && newestEnd() > Number;

        /// <summary>The same order, for what has to be done though its caller has given up on it.</summary>
        public Order Uncancellable => this with { CancellationToken = CancellationToken.None };

        private Beginning? Beginning { get; init; }

        /// <summary>
        /// The same order, which writes this down as its first command goes out, and not before: what it ends, and what it leaves for later. Until then the board may not answer
        /// what it is asked first, or the caller give up on it, and what was ended would have nothing in its place.
        /// </summary>
        /// <param name="isSeenThrough">Whether nobody gives up on it from then on.</param>
        public Order BeginsWith(Action note, bool isSeenThrough = false) => this with { Beginning = new Beginning(note) { IsSeenThrough = isSeenThrough } };

        /// <summary>Whether a command of it has gone out. True for one that has nothing to write down.</summary>
        public bool HasBegun => Beginning is not { IsYetToCome: true };

        private Func<bool>? StillHolds { get; init; }

        /// <summary>
        /// The same order, which goes by a look at its axis. Where that does not hold any more as the first command behind it is due, that is not sent, and the order throws
        /// (<see cref="StartByLookAsync"/>, <see cref="StopWhatItStartedAsync"/>).
        /// </summary>
        public Order GoingBy(Func<bool> stillHolds) => this with { StillHolds = stillHolds, Beginning = HasBegun ? new Beginning(static () => { }) : Beginning };

        /// <summary>Whether it only changes the rate of an axis for a while, which stays with whoever has it: a guide pulse in RA on a mount that tracks.</summary>
        public bool IsForTheRateOnly { get; init; }

        /// <summary>For whoever has the port in its hand, and <see cref="_orders"/>.</summary>
        public void Begin()
        {
            ThrowIfEnded();
            if (!HasBegun && StillHolds is { } stillHolds && !stillHolds())
            {
                throw new OutdatedLookException();
            }
            Beginning?.Come();
        }

        public void ThrowIfEnded()
        {
            if (IsEnded)
            {
                throw new OrderEndedException(_ended);
            }
        }

        /// <summary>What nothing ends but the token of its caller.</summary>
        public static implicit operator Order(CancellationToken cancellationToken) => new() { CancellationToken = cancellationToken };
    }

    private sealed class OrderEndedException(string? message) : InvalidOperationException(message);

    private sealed class OutdatedLookException : Exception;

    /// <summary>What an order writes down with its first command (<see cref="Order.BeginsWith"/>).</summary>
    private sealed class Beginning(Action note)
    {
        public bool IsYetToCome { get; private set; } = true;

        public bool IsSeenThrough { get; init; }

        public void Come()
        {
            if (IsYetToCome)
            {
                IsYetToCome = false;
                note();
            }
        }
    }

    // The numbers of the newest orders that end others. Written under this lock, together with what an order leaves for later: what RA goes back to after a move (_raMove), the
    // target of a goto (_gotoTargetRa), a park on its way (_park) and a going home (_goingHome). An order looks whether it was ended under the same lock before it writes one of
    // them down (NoteDown).
    // What stops an axis writes its number before its first command, and what starts one together with that (Order.BeginsWith).
    private readonly Lock _orders = new();
    private long _ordersGiven;
    private long _newestAbort;
    private long _newestTrackingOff;
    private long _newestTakeover; // a goto, flip, park or going home, which takes both axes, or what ended one of them (EndSlewAsync)
    private long _newestRaMove; // or the stop of one, or tracking turned on
    private long _newestDecMove;
    private long _raMoveTakenAt; // when a start took over what RA goes back to after a move (TakeRaMove), which is up to nobody else from there on

    // How many commands each axis has been sent, RA first: what a look at it has to be as recent as (StartByLookAsync). Under _orders.
    private readonly long[] _sentTo = new long[2];

    // Whose command each axis goes by, RA first: the number of the order that the board last took one from which sets how the axis turns, or 0 for one without a number. Under
    // _orders. What ended an order may have failed before it came to that axis, and nobody else stops what the older one started there (StopWhatItStartedAsync).
    private readonly long[] _goesBy = new long[2];

    // Whose rate RA has, which it may be set off with by somebody else (:J): a guide pulse may set its own between the rate of tracking that is being turned on and the start of it.
    // Under _orders.
    private long _raRateOf;

    // The newest press of a button for each axis, RA first. The axis turns for it for as long as it goes by it, whatever has ended the move since (GoesByAButton). That of RA is 0 once
    // its move is over for good: the button was let go of, or its move did not come about, the power went, or a connect found RA standing. Under _orders.
    private readonly long[] _presses = new long[2];

    // The starts that are being sent, and those that wait for them, oldest first: moves, tracking turned on, gotos, parks, goings home, the polls that send one of these on, and
    // syncs, which need both axes to stand. Two at once refuse each other's commands, or an axis starts at the rate of the other. Under _orders.
    private readonly List<StartTurn> _starts = [];

    // The stops that are being sent: aborts, tracking turned off, buttons let go of. Under _orders.
    private int _stopsInFlight;

    /// <summary>The turn of one start (<see cref="_starts"/>), which is over once this is disposed of.</summary>
    /// <param name="number">
    /// That of the start's own order as well. So this is newer than what is before it in the queue, which it ends, and older than what comes behind it, however long it waits.
    /// </param>
    /// <param name="axis">The one that it moves, where it is a move.</param>
    private sealed class StartTurn(SkywatcherMountDriverBase<TDevice> mount, long number, TelescopeAxis? axis) : IDisposable
    {
        public long Number => number;

        public TelescopeAxis? Axis => axis;

        /// <summary>It has its turn, and what is behind it waits until it is out. Under <see cref="_orders"/>.</summary>
        public bool HasCome { get; set; }

        public void Dispose()
        {
            lock (mount._orders)
            {
                mount._starts.Remove(this);
            }
        }
    }

    /// <summary>Puts a start behind those before it. Before its first question to the board, so that the next one comes behind this.</summary>
    private StartTurn QueueStart(TelescopeAxis? axis = null)
    {
        lock (_orders)
        {
            var turn = new StartTurn(this, NextNumber(), axis);
            _starts.Add(turn);
            return turn;
        }
    }

    /// <summary>The turn of a poll that would send something on, or null while anything else is being sent: it waits for nobody, since the next poll looks again.</summary>
    private StartTurn? TryStartNow()
    {
        lock (_orders)
        {
            if (_starts.Count > 0 || _stopsInFlight > 0)
            {
                return null;
            }
            var turn = QueueStart();
            turn.HasCome = true;
            return turn;
        }
    }

    /// <summary>
    /// Waits until the starts before this one are out, and the stops: one that has to be sent again would end this start as well. That takes a few seconds at most. After ten it
    /// goes out beside them.
    /// </summary>
    /// <param name="turn">Null for one that nobody else has to wait for.</param>
    private async ValueTask WaitForTurnAsync(StartTurn? turn, CancellationToken cancellationToken)
    {
        for (var waited = TimeSpan.Zero; waited < LongestStart && !IsNext(); waited += LookAgainAfter)
        {
            await TimeProvider.SleepAsync(LookAgainAfter, cancellationToken);
        }

        bool IsNext()
        {
            lock (_orders)
            {
                // A move whose turn has not come lets a newer one of its axis go first, and is ended by it. A button whose rate changes quickly would have the axis go through all of
                // them.
                var next = _starts.Find(start => start.HasCome || start.Axis is null || _starts.FindLast(newer => newer.Axis == start.Axis) == start);
                if (_stopsInFlight > 0 || next != turn)
                {
                    return false;
                }
                if (turn is not null)
                {
                    turn.HasCome = true;
                }
                return true;
            }
        }
    }

    /// <summary>Whether somebody waits for the turn of the start that has it.</summary>
    private bool IsWaitedFor()
    {
        lock (_orders)
        {
            return _starts.Count > 1;
        }
    }

    /// <summary>For how long an order waits for one that has its turn, before it goes on beside it.</summary>
    private static readonly TimeSpan LongestStart = TimeSpan.FromSeconds(10);

    private static readonly TimeSpan LookAgainAfter = TimeSpan.FromMilliseconds(25);

    /// <summary>
    /// Sends what ends a motion. It waits for nobody; what starts one after it waits for it (<see cref="WaitForTurnAsync"/>). Nor does it take the token of its caller, who may
    /// give up on it, as a client does that is gone: half an abort leaves Dec slewing, and half of the end of a move the axis turning, or RA standing on a mount that tracked.
    /// Only the release of a button whose move something newer has ended waits to see whether that comes through (<see cref="StopWhatItStartedAsync"/>).
    /// </summary>
    private async ValueTask StopAsync(Func<ValueTask> stop)
    {
        lock (_orders)
        {
            _stopsInFlight++;
        }
        try
        {
            await stop();
        }
        finally
        {
            lock (_orders)
            {
                _stopsInFlight--;
            }
        }
    }

    private long NewestGotoEnd => Math.Max(Volatile.Read(ref _newestAbort), Volatile.Read(ref _newestTakeover));

    private long NewestTrackingEnd => Math.Max(NewestGotoEnd, Volatile.Read(ref _newestTrackingOff));

    private long NewestRaMoveEnd => Math.Max(NewestTrackingEnd, Volatile.Read(ref _newestRaMove));

    private long NextNumber() => Interlocked.Increment(ref _ordersGiven);

    /// <summary>
    /// A goto, flip, park or going home, which an abort ends, the next of them, or a button (<see cref="EndSlewAsync"/>). It throws then, since its caller would otherwise wait for
    /// it and take the mount to be there.
    /// </summary>
    /// <param name="number">That of its turn (<see cref="StartTurn"/>), or a new one for what waits for none.</param>
    private Order GotoOrder(string what, long number, CancellationToken cancellationToken)
        => new(number, $"{Name}: {what} was aborted", () => NewestGotoEnd, cancellationToken);

    /// <summary>RA being set to track, which ends with an abort, tracking turned off, or a goto or park that takes the axis.</summary>
    /// <param name="number">
    /// That of its turn, or of the order which this is a part of. It ends nothing that came after that, such as a button that is pressed as a goto ends.
    /// </param>
    private Order TrackingOrder(long number, CancellationToken cancellationToken)
        => new(number, $"{Name}: tracking was ended before it had started", () => NewestTrackingEnd, cancellationToken);

    /// <summary>
    /// A move of one axis (a held button), its stop, or a guide pulse. It is ended by the next move of that axis or its stop (<see cref="TakeAxis"/>), by an abort, by a goto or
    /// park that takes the axis, and in RA by tracking turned on or off. A pulse ends none of them, and leaves the axis to whatever has it by the time that the pulse is over.
    /// </summary>
    /// <param name="number">That of its turn, or a new one for a stop or a pulse, which wait for none.</param>
    private Order MoveOrder(TelescopeAxis axis, long number, CancellationToken cancellationToken) => axis is TelescopeAxis.Primary
        ? new(number, $"{Name}: a move in RA was ended", () => NewestRaMoveEnd, cancellationToken)
        : new(number, $"{Name}: a move in Dec was ended", () => Math.Max(NewestGotoEnd, Volatile.Read(ref _newestDecMove)), cancellationToken);

    /// <summary>
    /// Stops an axis that this order has turn, where nobody else will see to that: at the end of a guide pulse, once a button is let go of, or where nobody can say whether a start
    /// was taken. The stop goes out though something newer has ended the order, unless the axis goes by somebody else's command by then. A sync, a park or a goto ends a pulse in
    /// Dec with its first command, which is for RA. Where it failed behind that, or was given up on, Dec turned on at the rate of the pulse.
    /// </summary>
    /// <remarks>
    /// While the newer one is still at it, nobody can say whose the axis will be. Its command may have got there, and the answer be on its way or lost, so this waits until it has
    /// come through or is over. Tracking that is turned on may only set the rate of an axis that turns, and a stop behind that had RA stand.
    /// </remarks>
    /// <returns>False where the axis goes by somebody else's command.</returns>
    private async ValueTask<bool> StopWhatItStartedAsync(char axis, Order order)
    {
        var moves = axis is '1' ? TelescopeAxis.Primary : TelescopeAxis.Seconary;
        var stop = new Order(order.Number, $"{Name}: the axis is somebody else's by now", () => _goesBy[axis - '1'] == order.Number ? 0 : long.MaxValue, CancellationToken.None);
        for (var waited = TimeSpan.Zero; ; waited += LookAgainAfter)
        {
            var isLate = waited >= LongestStart;
            try
            {
                await SendStopAsync('K', axis, stop.GoingBy(() => isLate || !order.IsEnded || !_starts.Exists(IsTakingTheAxis)));
                return true;
            }
            catch (OrderEndedException)
            {
                return false;
            }
            catch (OutdatedLookException)
            {
                await TimeProvider.SleepAsync(LookAgainAfter, CancellationToken.None);
            }
        }

        bool IsTakingTheAxis(StartTurn start) => start.HasCome && start.Number > order.Number && (start.Axis is null || start.Axis == moves);
    }

    /// <summary>
    /// The end of a guide pulse in RA on a mount that tracks, which has that axis turn at another rate for as long as it lasts. It takes that back though something newer has ended
    /// it, unless RA has the rate of somebody else by then.
    /// </summary>
    private Order EndOfItsRate(Order pulse)
        => new(pulse.Number, $"{Name}: RA has the rate of somebody else by now", () => _raRateOf == pulse.Number ? 0 : long.MaxValue, CancellationToken.None) { IsForTheRateOnly = true };

    /// <summary>Whether an axis still turns for a button. What ended that move may have failed before the board heard of it.</summary>
    private bool GoesByAButton(char axis)
    {
        lock (_orders)
        {
            return _presses[axis - '1'] is var press and not 0 && _goesBy[axis - '1'] == press;
        }
    }

    /// <summary>
    /// The release of a button in RA. It waits for nobody, so it may come while a start that has its turn still asks the board something, and it acts by what it finds then. Once
    /// that start has begun, what is left of the release is not sent, though it is the newer of the two: RA is the start's from there on (<see cref="TakeRaMove"/>).
    /// </summary>
    private Order RaReleaseOrder()
    {
        var release = MoveOrder(TelescopeAxis.Primary, NextNumber(), CancellationToken.None);
        return new(release.Number, $"{Name}: the release of a button in RA was ended", () => release.IsEnded ? long.MaxValue : Volatile.Read(ref _raMoveTakenAt), CancellationToken.None);
    }

    /// <summary>What RA goes back to after a move is up to a start from here on. For <see cref="Order.BeginsWith"/> or <see cref="NoteDown"/>.</summary>
    private void TakeRaMove()
    {
        _raMove = RaMove.None;
        _raMoveTakenAt = NextNumber();
    }

    /// <summary>The axis is this move's, or that of its stop. For <see cref="Order.BeginsWith"/> or <see cref="NoteDown"/>.</summary>
    private void TakeAxis(TelescopeAxis axis, Order order)
    {
        if (axis is TelescopeAxis.Primary)
        {
            _newestRaMove = order.Number;
        }
        else
        {
            _newestDecMove = order.Number;
        }
    }

    /// <summary>Ends what an abort ends, or tracking turned off, before the first command of it. RA has no move to go back from after either.</summary>
    private void EndOrders(ref long newest)
    {
        lock (_orders)
        {
            newest = NextNumber();
            _raMove = RaMove.None;
        }
    }

    /// <summary>
    /// Takes both axes for a goto, a flip, a park or a going home, or to end one of them. Whatever moves them ends: a slew ends any move riding on tracking, and a button that is
    /// still held (a safety limit parks the mount all the same) is let go of later, and would return the mount to the tracking that a park ends. A goto that is still to be corrected
    /// would be, once the axes stand at the end of this one. For <see cref="Order.BeginsWith"/>.
    /// </summary>
    private void TakeBothAxes(Order order)
    {
        _newestTakeover = order.Number;
        TakeRaMove();
        EndWhatIsUnderWay();
    }

    /// <summary>Writes down what an order leaves for later, or clears it. One that was ended throws.</summary>
    private void NoteDown(Order order, Action note)
    {
        lock (_orders)
        {
            order.ThrowIfEnded();
            note();
        }
    }

    /// <summary>
    /// The mount leaves its park for a move, a goto or tracking. In their turn, since a poll that is going on with that park has its turn before: its next stop would undo the start,
    /// or its next slew go on beside it. For <see cref="Order.BeginsWith"/>.
    /// </summary>
    private void LeavePark() => _park = ParkProgress.NotParked;

    // Number of guide pulses currently executing (Interlocked inc/dec around StartPulseGuideAsync).
    // A pulse runs the axis "running, not tracking" -- the same wire signature as a slew -- so
    // IsSlewingAsync masks axis motion while this is > 0 and IsPulseGuidingAsync reports it
    // instead. This mirrors the ASCOM contract: Slewing is False during a PulseGuide; the
    // separate IsPulseGuiding property carries pulse-guide motion.
    private int _pulseGuideInFlight;

    /// <summary>How many guide pulses are in flight, from before the first write until after the stop. For tests that drive the clock (#2330).</summary>
    internal int PulsesInFlight => Volatile.Read(ref _pulseGuideInFlight);
    // RA pulses issued while the mount was NOT tracking run the axis in constant-speed mode for the pulse's
    // duration -- the same status signature as sidereal tracking. IsTrackingAsync masks those, or a
    // stopped mount reads as tracking for as long as a guider keeps correcting it (a session that has just
    // been stopped by a limit still has its guider running until Finalise). Their numbers, each from
    // before its first write until after its stop. Under _orders.
    private readonly List<long> _raPulsesOnStoppedAxis = [];
    // What sees to RA itself (SeesToRa), from before its first question to the board: a guide pulse on a mount that tracks, until the rate is restored, tracking being turned on,
    // a sync, and the poll that ends a goto. RA turns at another rate meanwhile, or stands, which a stop with no move to end must not take for a move (see RaOnlyTracksAsync).
    private int _raIsSeenTo;

    /// <summary>Sees to RA (<see cref="_raIsSeenTo"/>) until it is disposed of.</summary>
    private sealed class SeesToRa : IDisposable
    {
        private SkywatcherMountDriverBase<TDevice>? _mount;

        public SeesToRa(SkywatcherMountDriverBase<TDevice> mount)
        {
            Interlocked.Increment(ref mount._raIsSeenTo);
            _mount = mount;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _mount, null) is { } mount)
            {
                Interlocked.Decrement(ref mount._raIsSeenTo);
            }
        }
    }

    // Since when RA has been told to stop, or 0 where it has been seen standing after that.
    private long _raToldToStopAt;

    /// <summary>The longest that an axis is waited for to stand, as in GSServer.</summary>
    private static readonly TimeSpan LongestStop = TimeSpan.FromSeconds(3.5);

    /// <summary>
    /// Whether RA may still be coming to a stop. A <c>:K</c> only starts its deceleration, and until it stands the board says of it what it said before: that it tracks, where
    /// it did. A new step period does not keep such an axis going. One that turns after that was started by somebody else, at the handset say.
    /// </summary>
    private bool RaIsStopping => Volatile.Read(ref _raToldToStopAt) is var at and not 0 && TimeProvider.GetElapsedTime(at) < LongestStop;

    /// <summary>
    /// What an RA move-axis (a held button) runs on top of. The board says the same of an axis moved at a constant speed as of one that tracks, so the driver has to remember it.
    /// Set before the move's first write, cleared by its stop, by tracking turned on or off, by an abort, and by what takes its place: a goto, a flip, a park and going home.
    /// </summary>
    private enum RaMove
    {
        /// <summary>No button is held, as far as this driver knows.</summary>
        None,
        /// <summary>The mount tracks, so the move's stop resumes that rather than stopping the axis: ASCOM's MoveAxis(0) returns the mount to the tracking it had.</summary>
        OverTracking,
        /// <summary>The mount did not track as the move began, so nothing starts it on the move's account.</summary>
        WithoutTracking,
    }

    private volatile RaMove _raMove; // written under _orders

    /// <summary>
    /// Most recent RA encoder reading (steps from home), refreshed by
    /// <see cref="GetRightAscensionAsync"/> via the protocol's <c>j 1</c>
    /// query. Subclasses (notably <c>FakeSkywatcherMountDriver</c> for
    /// polar-misalignment simulation) read this to recover the pure
    /// encoder angle without the LST-drift contamination that
    /// <c>StepsToRa</c> introduces.
    /// </summary>
    protected int PosRa => _posRa;

    /// <summary>RA-axis counts per revolution (steps for 360deg). Zero
    /// before <c>InitDeviceAsync</c> queries the controller.</summary>
    protected uint CprRa => _cprRa;

    /// <summary>Test seam: the live serial connection, so wire-level tests can
    /// reach the fake's command transcript. Null before connect.</summary>
    internal ISerialConnection? SerialConnection => _deviceInfo.SerialDevice;

    // Guide state
    private SkywatcherGuideRate _guideRate = SkywatcherGuideRate.Sidereal0_5;

    /// <summary>
    /// Opt-in (<c>?decPulseGoto=true</c> on the mount URI, advanced setting): Dec pulses
    /// run as relative low-speed micro-GOTOs instead of rate-for-duration. The step count
    /// is exact and the axis settles as fast as the goto ramp allows, instead of holding
    /// f x sidereal for the full pulse duration (GSServer's DecPulseGoTo mode).
    /// </summary>
    private readonly bool _decPulseGoTo =
        bool.TryParse(device.Query.QueryValue(DeviceQueryKey.DecPulseGoTo), out var decPulseGoTo) && decPulseGoTo;

    /// <summary>
    /// Mount alignment mode (<c>?alignment=GermanPolar|Polar|AltAz</c>; default German equatorial).
    /// This is a USER setting, mirroring GSServer: the same AZ/EQ hardware (e.g. a SkyWatcher AZ-GTi
    /// on a wedge vs flat) reports the identical motor-controller model code, so the protocol cannot
    /// tell which way it is mounted: the SynScan app asks at connect; we make it configurable.
    /// <para>
    /// German/Polar drive the equatorial HA/Dec encoder-step transforms in this class. <b>Alt-az is
    /// REPORTED</b> (so the session skips meridian-flip + pier-side logic) but coordinate slews,
    /// sidereal tracking, and RA/Dec sync are <b>REFUSED</b>: the step transforms here are equatorial,
    /// so honouring an alt-az target would silently point the mount wrong. Full alt-az support is
    /// scoped in <c>docs/plans/altaz-mount-support.md</c>.
    /// </para>
    /// </summary>
    private readonly AlignmentMode _alignmentMode =
        Enum.TryParse<AlignmentMode>(device.Query.QueryValue(DeviceQueryKey.Alignment), ignoreCase: true, out var alignment)
            ? alignment
            : AlignmentMode.GermanPolar;

    /// <summary>
    /// Fails loudly for a coordinate operation we cannot yet perform in a non-equatorial alignment.
    /// The SkyWatcher transforms in this driver are equatorial (HA/Dec -&gt; encoder steps); an RA/Dec
    /// slew, sidereal tracking, or sync issued in alt-az mode would point the mount wrong, so we throw
    /// rather than execute it silently. See <c>docs/plans/altaz-mount-support.md</c>.
    /// </summary>
    private void EnsureEquatorialAlignment(string operation)
    {
        if (_alignmentMode == AlignmentMode.AltAz)
        {
            throw new NotSupportedException(
                $"{operation} is not supported in alt-azimuth alignment mode. The TianWen SkyWatcher driver " +
                "drives equatorial mounts only; put the mount on an equatorial wedge and set alignment=GermanPolar. " +
                "Full alt-az support is tracked in docs/plans/altaz-mount-support.md.");
        }
    }

    // POSITION LOST (#1954): set at connect when the board came back from a power loss away from where it last knew it stood,
    // cleared by RestorePositionAsync or a sync. While set, a move is refused and the axis angle is not given out.
    private MountPositionLoss? _positionLoss;

    // A connect has looked for a loss and has not finished since. The next one may find the axes initialised by it, which is what showed the loss, so what it
    // found stands.
    private bool _isLossFromUnfinishedConnect;

    // The last known position as last written to disk (MountPositionMemory), and when, to pace the writes.
    private MountLastKnownPosition? _remembered;
    private long _rememberedAtTicks;

    /// <summary>How often a still or tracking mount's position is written down; a change between moving and still writes at once.</summary>
    internal static readonly TimeSpan RememberStillInterval = TimeSpan.FromMinutes(1);

    /// <summary>How often a slewing or moving mount's position is written down.</summary>
    internal static readonly TimeSpan RememberMovingInterval = TimeSpan.FromSeconds(5);

    /// <inheritdoc/>
    public MountPositionLoss? PositionLoss => Volatile.Read(ref _positionLoss);

    /// <inheritdoc/>
    public bool NoticesPositionLoss => true;

    /// <summary>
    /// Refuses a move while the position is lost (<see cref="PositionLoss"/>), naming what to do instead. Asks the board first
    /// (two <c>:f</c>): one that lost power while connected answers with its axes not initialised, and a move from the home it
    /// then reads would go wherever that home is not.
    /// </summary>
    private async ValueTask EnsurePositionKnownAsync(string operation, CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _positionLoss) is null && !await AxesInitialisedAsync(cancellationToken))
        {
            await LostPowerWhileConnectedAsync(cancellationToken);
        }
        if (Volatile.Read(ref _positionLoss) is { } loss)
        {
            throw new InvalidOperationException(loss.Refuse(Name, operation));
        }
    }

    /// <summary>
    /// Declares a power loss that a status reply shows (<see cref="LostPowerWhileConnectedAsync"/>). Every <c>:f</c> says whether the axis is still initialised, so the next
    /// look at the mount finds it, whatever the encoders read by then: a guide pulse that goes on behind the cut can turn an axis a few steps off the home it reads.
    /// Not while a first connect is still asking for the steps per turn: it looks for itself, before it initialises the axes.
    /// The axes are asked once more, since a restore may have ended since that reply.
    /// </summary>
    private async ValueTask NoticePowerLossAsync(bool isInitialised, CancellationToken cancellationToken)
    {
        if (!isInitialised && _cprRa != 0 && _cprDec != 0 && Volatile.Read(ref _positionLoss) is null && !await AxesInitialisedAsync(cancellationToken))
        {
            await LostPowerWhileConnectedAsync(cancellationToken);
        }
    }

    private async ValueTask<bool> AxesInitialisedAsync(CancellationToken cancellationToken)
        => (await QueryAxisStatusAsync('1', cancellationToken)).IsInitDone
            && (await QueryAxisStatusAsync('2', cancellationToken)).IsInitDone;

    /// <summary>
    /// The board answered with an axis not initialised while connected: it lost power. Its position is lost from the last one
    /// written down; with none written down there is nothing to restore, and the board's home is all there is.
    /// </summary>
    private async ValueTask LostPowerWhileConnectedAsync(CancellationToken cancellationToken)
    {
        if (!Connected && _deviceInfo.SerialDevice is not { IsOpen: true })
        {
            return; // nobody has asked it: a mount that is not connected says nothing of its axes
        }

        // A goto under way was counted from a place the board does not know any more: no refinement pass sends it again, and no park goes on. Nor does RA go back to the tracking
        // that a move rode on, once that is let go of or after a sync: it stands, as it does where nobody held a button.
        lock (_orders)
        {
            EndWhatIsUnderWay();
            EndRaMove();
        }

        if ((_remembered ?? await RecallLastKnownPositionAsync(cancellationToken)) is { } lastKnown
            && DetectPositionLoss(lastKnown, axesInitialised: false, _posRa, _posDec, _cprRa, _cprDec) is { } loss)
        {
            if (Interlocked.CompareExchange(ref _positionLoss, loss, null) is null)
            {
                _park = ParkProgress.NotParked;
                Logger.LogError("{Mount}: {Loss} Its axes are no longer initialised: it lost power while connected.", Name, loss.Describe(Name));
            }
            return;
        }

        // Nothing written down away from home: the board's home is all there is, as at a connect. Initialise the axes as a
        // connect does, so no move is commanded on an axis the board has not initialised (PR #1963 review).
        Logger.LogWarning("{Mount}: its axes are no longer initialised (it lost power while connected), and no position away from home was written down; initialising them at the home they read.", Name);
        await InitialiseAxisAsync('1', cancellationToken);
        await InitialiseAxisAsync('2', cancellationToken);
    }

    // Site
    private double _siteLatitude = double.NaN;
    private double _siteLongitude = double.NaN;
    private double _siteElevation = double.NaN;
    private bool _warnedHemisphereUnknown;

    /// <summary>
    /// Southern-hemisphere flag, driven by site latitude. Sets dir bit 1 on every
    /// :G motion-mode command AND mirrors the steps↔sky conversions: below the
    /// equator the RA worm physically turns the opposite way for sidereal tracking
    /// (GSServer: <c>SetTracking</c> passes the negated rate for EqS and
    /// <c>Axes.AxesAppToMount</c> mirrors the axis, <c>a[0] = 180 - a[0]</c>), so
    /// the wire direction and the conversion must flip together. NaN latitude
    /// (site not pushed yet) is treated as northern with a one-shot warning.
    /// </summary>
    private bool IsSouthernHemisphere
    {
        get
        {
            if (double.IsNaN(_siteLatitude))
            {
                if (!_warnedHemisphereUnknown)
                {
                    _warnedHemisphereUnknown = true;
                    Logger.LogWarning("Site latitude not set; assuming northern hemisphere for Skywatcher motion-mode direction");
                }
                return false;
            }
            return _siteLatitude < 0;
        }
    }

    // Snap port
    private volatile bool _snapActive;
    internal bool IsSnapActive => _snapActive;

    // EQMOD-style iterative-goto refinement state (see IsSlewingAsync). The RA target
    // steps of a goto encode the hour angle at COMMAND time, so a long slew lands late
    // by the slew duration of sidereal motion (~9' for a multi-hour swing). EQMOD closes
    // this by re-issuing short refinement gotos until the residual is inside tolerance;
    // we mirror that so a slew genuinely ARRIVES at the commanded sky position and a
    // J2000 slew -> J2000 readback round-trips. NaN RA = no goto pending.
    private double _gotoTargetRa = double.NaN;
    private double _gotoTargetDec;
    // The axis solution the goto was commanded with (see SkyToSteps). Decided ONCE in
    // BeginSlewRaDecAsync and reused by every refinement pass: a target just east of the meridian
    // has crossed it by the time the axes stop, and re-deciding per pass would flip the mount in the
    // middle of its own goto.
    private PointingState _gotoPointingState = PointingState.Normal;
    // GSS audit finding 2, for slews: when the goto was commanded (TimeProvider timestamp; 0 = none), stamped
    // BEFORE the first :J so a poll racing the start already sees it. IsSlewingAsync reports "slewing" for a
    // commanded goto the status has not yet shown running, for up to SlewStartGrace, instead of letting the
    // refinement branch read "arrived" and restart the slew. Cleared the first time the axes are seen running.
    private long _slewCommandedAtTicks;
    private static readonly TimeSpan SlewStartGrace = TimeSpan.FromSeconds(2);
    private int _gotoRefineAttempts;

    /// <summary>Residual pointing error above which a completed goto is refined with another pass.</summary>
    private const double GotoRefineToleranceArcsec = 30.0;

    /// <summary>Refinement pass cap; each pass shrinks the residual by the ratio of pass-to-initial slew duration.</summary>
    private const int MaxGotoRefineAttempts = 2;

    #region Capabilities

    public bool CanSetTracking => true;
    public bool CanSetSideOfPier => false;
    public bool CanPulseGuide => true;

    /// <summary>
    /// True: RA and Dec are separate motors addressed as separate axes, and the driver already
    /// counts pulses rather than flagging them (<c>_pulseGuideInFlight</c> is an
    /// <see cref="Interlocked"/> counter precisely so an overlapping pair clears only when BOTH
    /// finish). An RA pulse touches axis 1 and a Dec pulse axis 2; individual commands serialise on
    /// the port lock, which orders them without serialising the two HOLDS.
    /// </summary>
    public bool CanPulseGuideSimultaneously => true;
    public bool CanSetRightAscensionRate => false;
    public bool CanSetDeclinationRate => false;
    public bool CanSetGuideRates => true;
    public bool CanPark => true;
    public bool CanSetPark => false;
    public bool CanUnpark => true;
    public bool CanSlew => true;
    public bool CanSlewAsync => true;
    public bool CanSync => true;
    public bool CanCameraSnap => true;

    public bool CanMoveAxis(TelescopeAxis axis) => axis is TelescopeAxis.Primary or TelescopeAxis.Seconary;

    // The held-button speeds come from MountJog, ONE list, so the node's rate check and the driver cannot disagree on a double.
    private static readonly AxisRate[] _axisRates =
    [
        new AxisRate(SIDEREAL_RATE / 3600.0 * 0.125),   // 0.125x sidereal (guide)
        new AxisRate(MountJog.RateDegPerSec(0.5)),      // 0.5x
        new AxisRate(MountJog.RateDegPerSec(1)),        // 1x sidereal
        new AxisRate(MountJog.RateDegPerSec(2)),        // 2x
        new AxisRate(MountJog.RateDegPerSec(8)),        // 8x
        new AxisRate(SIDEREAL_RATE / 3600.0 * 16),      // 16x
        new AxisRate(MountJog.RateDegPerSec(32)),       // 32x (slew)
        new AxisRate(MountJog.RateDegPerSec(64)),       // 64x
        new AxisRate(MountJog.RateDegPerSec(128)),      // 128x
        new AxisRate(3.0),                               // ~720x (fast slew)
    ];

    public IReadOnlyList<AxisRate> AxisRates(TelescopeAxis axis) => axis is TelescopeAxis.Primary or TelescopeAxis.Seconary
        ? _axisRates
        : [];

    #endregion

    #region Tracking

    public IReadOnlyList<TrackingSpeed> TrackingSpeeds => [TrackingSpeed.Sidereal, TrackingSpeed.Lunar, TrackingSpeed.Solar];

    public EquatorialCoordinateType EquatorialSystem => EquatorialCoordinateType.Topocentric;

    public ValueTask<AlignmentMode> GetAlignmentAsync(CancellationToken cancellationToken)
        => ValueTask.FromResult(_alignmentMode);

    public ValueTask<TrackingSpeed> GetTrackingSpeedAsync(CancellationToken cancellationToken)
        => ValueTask.FromResult(TrackingSpeed.Sidereal); // Skywatcher only supports sidereal tracking natively

    public async ValueTask SetTrackingSpeedAsync(TrackingSpeed value, CancellationToken cancellationToken)
    {
        if (value != TrackingSpeed.Sidereal)
        {
            throw new ArgumentException($"Tracking speed {value} is not natively supported; only Sidereal is available", nameof(value));
        }
        await SetTrackingAsync(true, cancellationToken);
    }

    public async ValueTask<bool> IsTrackingAsync(CancellationToken cancellationToken)
    {
        // Query RA axis status. A pulse on a stopped mount runs the axis in the same constant-speed mode as
        // tracking; it is not tracking, and reporting it as such made a limit-stopped mount read as
        // tracking again the moment the guider corrected it (see _raPulsesOnStoppedAxis).
        var status = await QueryAxisStatusAsync('1', cancellationToken);
        await NoticePowerLossAsync(status.IsInitDone, cancellationToken);
        return status.IsRunning && status.IsTracking && !IsTurnedByAPulse();

        // Only as long as nothing newer has RA. Tracking turned on meanwhile was denied until the time of the pulse was up, and a sync, or a button that was let go of, had RA stand.
        bool IsTurnedByAPulse()
        {
            lock (_orders)
            {
                return _raPulsesOnStoppedAxis.Exists(number => number >= NewestRaMoveEnd);
            }
        }
    }

    public async ValueTask SetTrackingAsync(bool tracking, CancellationToken cancellationToken)
    {
        if (!tracking)
        {
            await StopAsync(() =>
            {
                EndOrders(ref _newestTrackingOff);
                return SendStopAsync('K', '1', CancellationToken.None); // decelerate stop RA
            });
            return;
        }

        using var turn = QueueStart();
        using var seesToRa = new SeesToRa(this);
        var order = TrackingOrder(turn.Number, cancellationToken);
        try
        {
            await EnsureCanTrackAsync(cancellationToken);
            await WaitForTurnAsync(turn, cancellationToken);
            if (IsUnderWay && double.IsNaN(_gotoTargetRa)) // a goto has the mount track at its end anyway
            {
                await EndSlewAsync(order);
            }
            await TrackAtSiderealAsync(order.BeginsWith(() =>
            {
                LeavePark();
                TakeRaToTrack(order);
            }));
        }
        catch (OrderEndedException)
        {
            // Turned off again, or aborted, while this waited or was being sent, or a goto or park has the axis.
        }
    }

    /// <summary>
    /// RA tracks from here on. A move that a button began in it is over, and letting go of that leaves the tracking alone, as does the end of a guide pulse. For
    /// <see cref="Order.BeginsWith"/> or <see cref="NoteDown"/>.
    /// </summary>
    private void TakeRaToTrack(Order tracking)
    {
        TakeRaMove();
        _newestRaMove = Math.Max(_newestRaMove, tracking.Number);
    }

    private async ValueTask EnsureCanTrackAsync(CancellationToken cancellationToken)
    {
        // Sidereal single-axis tracking is equatorial-only; alt-az needs a dual-axis predictor.
        EnsureEquatorialAlignment("Tracking");
        // Tracking turns the RA axis away from the position a restore writes back; off stays allowed.
        await EnsurePositionKnownAsync("Tracking", cancellationToken);
    }

    /// <summary>
    /// Whether RA turns at low speed and goes on doing so, which leaves only its step period to be set. One that was told to stop says that it turns until it stands.
    /// </summary>
    private bool KeepsTurning(AxisStatus ra, bool forward) => ra is { IsRunning: true, IsTracking: true, IsHighSpeed: false } && ra.IsForward == forward && !RaIsStopping;

    /// <summary>Sets the RA axis tracking, for whoever has its turn already.</summary>
    private async ValueTask TrackAtSiderealAsync(Order order)
    {
        if (_cprRa == 0 || _tmrFreq == 0)
        {
            return;
        }

        // Tracking runs the RA axis as a low-speed slew in the hemisphere's sidereal
        // direction: forward in the north, reverse in the south (GSS feeds EqS the
        // negated rate).
        var south = IsSouthernHemisphere;
        var siderealDegPerSec = SIDEREAL_RATE / 3600.0;
        var t1 = SkywatcherProtocol.ComputeT1Preset(_tmrFreq, _cprRa, siderealDegPerSec, false, _highSpeedRatio);

        await StartByLookAsync('1', order, async (status, start) =>
        {
            if (KeepsTurning(status, forward: !south))
            {
                // Already running at a constant-speed rate in the tracking direction
                // (e.g. firmware auto-resumed tracking after a GOTO): change only the
                // step period: GSS AxisSlew's rateChangeOnly path. Re-sending :G here
                // would be rejected by real firmware (!2 motor not stopped). Only in the
                // LOW-speed func: a high-speed run reads the same :I at the high-speed
                // ratio, so a sidereal period there tracks 16x too fast while every status
                // says tracking (found holding a button at the fast slew, 2026-10-20).
                await SendCommandVerifiedAsync('I', '1', SkywatcherProtocol.EncodeUInt24(t1), start);
            }
            else
            {
                if (status.IsRunning)
                {
                    await StopAxisAndWaitAsync('1', start);
                }
                await StartAtRateAsync('1', SkywatcherMotionFunc.LowSpeedSlew, forward: !south, t1, start);
            }
        });
    }

    /// <summary>
    /// Has a start go by how its axis turns. That holds only as long as nothing else is sent to the axis, and what does not wait for the turn of a start may be: the release of a
    /// button, or a guide pulse as it begins or ends. Where something was, the start looks again before its first command, which ends all of them.
    /// </summary>
    private async ValueTask StartByLookAsync(char axis, Order order, Func<AxisStatus, Order, ValueTask> start)
    {
        while (true)
        {
            var status = await QueryAxisStatusAsync(axis, order.CancellationToken);
            try
            {
                await start(status, order.GoingBy(() => _sentTo[axis - '1'] == status.AsOf));
                return;
            }
            catch (OutdatedLookException)
            {
                Logger.LogDebug("Skywatcher axis {Axis} was sent something else behind the look at it, so it is looked at again", axis);
            }
        }
    }

    #endregion

    #region Position

    public virtual async ValueTask<double> GetRightAscensionAsync(CancellationToken cancellationToken)
    {
        _posRa = await ReadStepsAsync('1', cancellationToken) ?? _posRa;
        await RememberPositionAsync(_isSlewingRa || _isSlewingDec, force: false, cancellationToken);
        return StepsToRa(_posRa, _posDec);
    }

    public virtual async ValueTask<double> GetDeclinationAsync(CancellationToken cancellationToken)
    {
        _posDec = await ReadStepsAsync('2', cancellationToken) ?? _posDec;
        await RememberPositionAsync(_isSlewingRa || _isSlewingDec, force: false, cancellationToken);
        return StepsToDec(_posDec);
    }

    public ValueTask<double> GetTargetRightAscensionAsync(CancellationToken cancellationToken)
        => GetRightAscensionAsync(cancellationToken);

    public ValueTask<double> GetTargetDeclinationAsync(CancellationToken cancellationToken)
        => GetDeclinationAsync(cancellationToken);

    public ValueTask<double> GetSiderealTimeAsync(CancellationToken cancellationToken)
    {
        var transform = new Transform(TimeProvider);
        transform.RefreshDateTimeFromTimeProvider();
        transform.SiteLongitude = double.IsNaN(_siteLongitude) ? 0.0 : _siteLongitude;
        return ValueTask.FromResult(transform.LocalSiderealTime);
    }

    public async ValueTask<double> GetHourAngleAsync(CancellationToken cancellationToken)
    {
        var lst = await GetSiderealTimeAsync(cancellationToken);
        var ra = await GetRightAscensionAsync(cancellationToken);
        return CoordinateUtils.ConditionHA(lst - ra);
    }

    public ValueTask<uint> GetWormPeriodStepsAsync(TelescopeAxis axis, CancellationToken cancellationToken)
        => ValueTask.FromResult(axis == TelescopeAxis.Primary ? _wormPeriodRa : _wormPeriodDec);

    /// <summary>
    /// Returns raw encoder position as long for the given axis.
    /// </summary>
    public async ValueTask<long?> GetAxisPositionAsync(TelescopeAxis axis, CancellationToken cancellationToken)
        => await ReadStepsAsync(axis == TelescopeAxis.Primary ? '1' : '2', cancellationToken);

    /// <summary>The step period that an axis is told to turn at (<c>:i</c>), or null where the board does not say.</summary>
    private async ValueTask<uint?> ReadStepPeriodAsync(char axis, CancellationToken cancellationToken)
        => SkywatcherProtocol.TryParseResponse(await SendAndReceiveAsync('i', axis, null, cancellationToken), out var data) && data.Length >= 6
            ? SkywatcherProtocol.DecodeUInt24(data.AsSpan(0, 6))
            : null;

    /// <summary>
    /// Where an axis stands, in steps from home; null where the mount is not connected. A connected board that does not say it is a transient fault and
    /// never a value (#810): the steps it was last seen at are those of a while ago, and a goto counted from them ends somewhere else.
    /// </summary>
    private async ValueTask<int?> ReadStepsAsync(char axis, CancellationToken cancellationToken)
    {
        var response = await SendAndReceiveAsync('j', axis, null, cancellationToken);
        if (SkywatcherProtocol.TryParseResponse(response, out var data) && data.Length >= 6)
        {
            return SkywatcherProtocol.DecodePosition(data.AsSpan(0, 6));
        }

        return Connected ? throw new IOException($"Skywatcher axis {axis} position :j{axis} got no valid reply ({response ?? "none"})") : null;
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One fresh <c>:j</c> round trip, the same read <see cref="GetAxisPositionAsync"/> makes, converted
    /// with the conventions <see cref="SkyToSteps"/> and <see cref="StepsToRa"/> already own: the RA
    /// angle is negated in the south (the motor runs the other way, <c>axisHours = -6 - HA</c>) so that
    /// positive is the tracking direction from home in both hemispheres; the Dec angle is the encoder's own,
    /// positive in the straight half and negative through the pole in both.
    /// Refreshes the cached position as a side effect, like every other read. Alt-az has no such axes.
    /// </remarks>
    public async ValueTask<double?> GetAxisAngleAsync(TelescopeAxis axis, CancellationToken cancellationToken)
    {
        // A mount that lost its position reads home where it is not: no mechanical angle until it is restored, so the safety
        // limits fall back to the hour angle rather than trust the encoders (#1954).
        if (_alignmentMode == AlignmentMode.AltAz || axis is not (TelescopeAxis.Primary or TelescopeAxis.Seconary)
            || Volatile.Read(ref _positionLoss) is not null)
        {
            return null;
        }
        var cpr = axis == TelescopeAxis.Primary ? _cprRa : _cprDec;
        if (cpr == 0 || await GetAxisPositionAsync(axis, cancellationToken) is not { } pos)
        {
            return null;
        }
        var steps = (int)pos;
        if (axis == TelescopeAxis.Primary)
        {
            _posRa = steps;
            var folded = FoldDegrees((double)steps / cpr * 360.0);
            return IsSouthernHemisphere ? -folded : folded;
        }
        _posDec = steps;
        return FoldedDecAxisDegrees(steps);
    }

    #endregion

    #region Slew

    public async ValueTask<bool> IsSlewingAsync(CancellationToken cancellationToken)
    {
        // A guide pulse runs the axis "running, not tracking" -- the same axis-status signature
        // as a slew. Per the ASCOM contract, Slewing must be False during a PulseGuide (the
        // separate IsPulseGuiding property reports that motion), so mask axis motion while a
        // pulse is in flight. Without this, calibration/guide pulses read as a perpetual slew.
        // But for a goto, park or going home that was given meanwhile, which has ended the pulse: a goto was taken to have arrived while it slewed.
        var pulseInFlight = Volatile.Read(ref _pulseGuideInFlight) > 0;
        var statusRa = await QueryAxisStatusAsync('1', cancellationToken);
        var statusDec = await QueryAxisStatusAsync('2', cancellationToken);
        var isInitialised = statusRa.IsInitDone && statusDec.IsInitDone;
        await NoticePowerLossAsync(isInitialised, cancellationToken);
        var isMoveOfAPulse = pulseInFlight && !IsUnderWay;
        _isSlewingRa = statusRa.IsRunning && !statusRa.IsTracking && !isMoveOfAPulse;
        _isSlewingDec = statusDec.IsRunning && !statusDec.IsTracking && !isMoveOfAPulse;
        var result = _isSlewingRa || _isSlewingDec;
        if (result)
        {
            // Seen running: the start grace below has done its job and must not outlive the slew.
            Volatile.Write(ref _slewCommandedAtTicks, 0);
            Logger.LogDebug("IsSlewingAsync=true: RA(running={RaRun},tracking={RaTrk}) Dec(running={DecRun},tracking={DecTrk})",
                statusRa.IsRunning, statusRa.IsTracking, statusDec.IsRunning, statusDec.IsTracking);
            return true;
        }

        // A board that lost power with a goto pending answers with its axes not initialised. The refinement below would send that
        // goto again, counted from the home the board reads now, which a park would take for its end. A mount that is not connected
        // says nothing of its axes, and goes on with nothing either.
        if (!isInitialised)
        {
            return false;
        }

        // Before the look at what is under way: an abort from here on ends what this poll sends, and one before it has left nothing to go on with. Nor is anything sent beside a
        // goto or a park that waited for this poll in vain (WaitForTurnAsync).
        var order = GotoOrder("A slew", NextNumber(), cancellationToken);
        using var turn = TryStartNow();
        var isUnderWay = IsUnderWay;
        if (turn is null || !isUnderWay || IsGoingHome)
        {
            // Another poller is already evaluating/issuing what comes next, or the goto or park is not out yet. Or there is nothing to go on with, or whoever has the mount go home
            // does so.
            return isUnderWay;
        }

        // GSS audit finding 2, for slews: the progress flag must be observable when the starter returns.
        // The status query IS the flag here, and a real controller can answer "not running" for a moment
        // after :J. In that moment the refinement branch below would read "arrived", find the residual
        // huge, STOP the axes and re-issue the goto -- so a poller faster than the controller starts would
        // restart the slew on every poll, or burn the attempt cap and report the goto complete before the
        // mount had moved. A goto commanded within the grace and not yet seen running is slewing, by
        // declaration; an abort clears _gotoTargetRa, and the park's state, and so ends the grace at once.
        if (Volatile.Read(ref _slewCommandedAtTicks) is var commandedAt and not 0
            && TimeProvider.GetElapsedTime(commandedAt) < SlewStartGrace)
        {
            return true;
        }

        try
        {
            if (_park is not ParkProgress.OnItsWay)
            {
                return await IsStillGoingToTargetAsync(order);
            }
            await GoOnToParkAsync(isSetOut: false, order);
        }
        catch (OrderEndedException)
        {
            // Aborted as it was sent on, or a goto or park has the axes now.
        }
        return IsUnderWay;
    }

    /// <summary>Corrects a goto whose axes have come to a stop, or finds that it has arrived, and has the mount track.</summary>
    private async ValueTask<bool> IsStillGoingToTargetAsync(Order order)
    {
        var cancellationToken = order.CancellationToken;
        // RA stands, and tracks after this or is sent on. A button that is let go of meanwhile must not stop it.
        using var seesToRa = new SeesToRa(this);

        // EQMOD-style iterative goto: the axes have stopped, but if a goto is pending
        // its RA target steps went stale by the slew duration of sidereal motion (see
        // _gotoTargetRa). Re-issue short refinement gotos from this completion-detection
        // point (the poll-based protocol has no arrival callback) until the residual is
        // inside tolerance or the attempt cap is reached. While a refinement is in
        // flight the mount keeps reporting "slewing", so callers' wait-for-completion
        // loops remain correct without changes.
        // Read once: an abort disarms the goto, and the mount would be sent on to no target at all.
        var goingTo = _gotoTargetRa;
        if (_gotoRefineAttempts < MaxGotoRefineAttempts)
        {
            var raNow = await GetRightAscensionAsync(cancellationToken);
            var decNow = await GetDeclinationAsync(cancellationToken);
            var dRaHours = goingTo - raNow;
            if (dRaHours > 12.0) dRaHours -= 24.0;
            else if (dRaHours < -12.0) dRaHours += 24.0;
            var cosDec = Math.Cos(_gotoTargetDec * Math.PI / 180.0);
            var raErrArcsec = dRaHours * 15.0 * 3600.0 * cosDec;
            var decErrArcsec = (_gotoTargetDec - decNow) * 3600.0;
            var errArcsec = Math.Sqrt(raErrArcsec * raErrArcsec + decErrArcsec * decErrArcsec);
            if (errArcsec > GotoRefineToleranceArcsec)
            {
                _gotoRefineAttempts++;
                Logger.LogInformation(
                    "Iterative goto refinement {Attempt}/{Max}: residual {Err:F1}\" -> re-slewing to RA={Ra:F4}h Dec={Dec:F4}",
                    _gotoRefineAttempts, MaxGotoRefineAttempts, errArcsec, goingTo, _gotoTargetDec);
                await SlewToRaDecCoreAsync(goingTo, _gotoTargetDec, _gotoPointingState, mustBeTaken: false, order);
                return true;
            }
        }
        // Read before the goto is written off: where the board does not answer, the next poll comes back here, or the tracking below would never be
        // resumed. Nor is it where the goto was aborted since this poll began. What comes behind that is done though the caller of this poll gives up on it, since no other poll
        // would do it: an app that was gone by then left the mount standing at its target.
        var tracking = TrackingOrder(order.Number, CancellationToken.None);
        await ReadPositionsAsync(cancellationToken);
        NoteDown(order, () =>
        {
            _gotoTargetRa = double.NaN; // arrived (or attempts exhausted) -- goto complete
            TakeRaToTrack(tracking);
        });
        await RememberPositionAsync(moving: false, force: true, CancellationToken.None);

        // A completed GoTo resumes sidereal tracking on a real SkyWatcher rig -- this mirrors
        // GSServer's SkyServer.GoToAsync, which ends with `Tracking = tracking || Tracking`.
        // This is our only post-goto hook (BeginSlew is fire-and-forget; completion is
        // poll-detected here), and it runs exactly once per goto, in this poll's turn,
        // which is why it does not go through SetTrackingAsync (that waits for its own). It is idempotent when the axis already auto-resumed (it only
        // re-times the step period via :I). Best-effort: a tracking-resume hiccup must not
        // break slew-completion detection.
        try
        {
            await EnsureCanTrackAsync(CancellationToken.None);
            await TrackAtSiderealAsync(tracking);
        }
        catch (OrderEndedException)
        {
            // Aborted, or tracking was turned off, as it was being resumed.
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Post-goto tracking resume failed; relying on firmware auto-resume.");
        }
        return false;
    }

    public virtual async ValueTask BeginSlewRaDecAsync(double ra, double dec, CancellationToken cancellationToken)
    {
        EnsureEquatorialAlignment("Slewing to RA/Dec");
        using var turn = QueueStart();
        var order = GotoOrder("A goto", turn.Number, cancellationToken);
        await EnsurePositionKnownAsync("A goto", cancellationToken);
        if (_cprRa == 0 || _cprDec == 0)
        {
            throw new InvalidOperationException("Mount not initialized");
        }

        await WaitForTurnAsync(turn, cancellationToken);

        // Which of the two axis solutions reaches this target counterweight-down is decided by the
        // target's hour angle (GSS Axes.RaDecToAxesXy: east of the meridian -> through the pole), the
        // same rule DestinationSideOfPierAsync already answers for the session's flip logic. The
        // flip IS this choice landing on the other solution on a re-slew; GSS never flips while
        // tracking, and neither does this driver.
        var destination = await DestinationSideOfPierAsync(ra, dec, cancellationToken);
        await FirstGotoPassAsync(ra, dec, destination is PointingState.ThroughThePole ? destination : PointingState.Normal, order);
    }

    /// <summary>
    /// The first pass of a goto, which it arms with the first command, in the turn of its caller, which lasts until its <c>:J</c>
    /// is out. Between arming and the progress flag, the pass stop-waits both axes and reads both encoders, which over a real
    /// serial link takes a few hundred milliseconds; a poller in that window found the goto armed and the axes idle, took it for
    /// a goto that had ended short, and started a refinement pass beside this one: an AZ-GTi answered the second <c>:G1</c>
    /// <c>!2</c> and the goto stalled 20 s on unanswered commands (2026-11-02). As long as it is not that poller's turn, it answers "slewing".
    /// </summary>
    private async ValueTask FirstGotoPassAsync(double ra, double dec, PointingState pointingState, Order asked)
    {
        var order = asked.BeginsWith(() =>
        {
            LeavePark();
            // A move riding on tracking ends with it: the goto resumes tracking itself.
            TakeBothAxes(asked);
            // Armed as the first pass begins, so a poll racing the slew start still sees the pending target.
            _gotoPointingState = pointingState;
            _gotoTargetRa = ra;
            _gotoTargetDec = dec;
            _gotoRefineAttempts = 0;
        });
        try
        {
            await SlewToRaDecCoreAsync(ra, dec, pointingState, mustBeTaken: true, order);
        }
        catch when (order.HasBegun)
        {
            // Whoever asked is told that it failed, and may send it again or something else, so nothing of it goes on. Left armed, the next poll would send it after
            // all; and one axis at its target with the other where it was is a place nobody asked for.
            await StopFailedSlewAsync(order);
            throw;
        }
    }

    /// <summary>
    /// Stops a slew that failed, or whose end did, and writes it off. For one that has its turn, so that nothing sets out beside it. What came before that has the mount now: an abort,
    /// another slew, or what ended this one.
    /// </summary>
    private async ValueTask StopFailedSlewAsync(Order order)
    {
        bool isStillOurs;
        lock (_orders)
        {
            isStillOurs = !order.IsEnded;
            if (isStillOurs)
            {
                EndWhatIsUnderWay();
            }
        }
        if (isStillOurs)
        {
            await StopAxisAsync('1');
            await StopAxisAsync('2');
        }

        async ValueTask StopAxisAsync(char axis)
        {
            try
            {
                await SendStopAsync('K', axis, CancellationToken.None);
            }
            catch (Exception ex)
            {
                // The slew's own failure is what is thrown. An axis that had set off ends at its target.
                Logger.LogWarning(ex, "{Mount}: a slew failed, and its axis {Axis} may still be on its way", Name, axis);
            }
        }
    }

    /// <summary>
    /// One goto pass: stop both axes, refresh encoders, issue the :G/:H/:M/:J sequence
    /// for the delta to (<paramref name="ra"/>, <paramref name="dec"/>). Shared by
    /// <see cref="BeginSlewRaDecAsync"/> (which arms the refinement state) and the
    /// refinement passes in <see cref="IsSlewingAsync"/> (which must not re-arm it).
    /// </summary>
    private async ValueTask SlewToRaDecCoreAsync(double ra, double dec, PointingState pointingState, bool mustBeTaken, Order order)
    {
        // Stop both axes and wait for FullStop: :K only STARTS a deceleration, and
        // real firmware rejects the goto's :G with !2 until the motor has stopped.
        // No tracking command is issued here. Tracking is resumed at the goto-completion point in
        // IsSlewingAsync (mirroring GSServer's post-GoTo `Tracking = ...`), and StartPulseGuideAsync reads
        // the LIVE tracking status (a fresh axis-status query, not a cached flag) to pick the RA
        // pulse branch -- so the RA pulse decision can never desync from the actual axis state.
        await StopAxisAndWaitAsync('1', order);
        await StopAxisAndWaitAsync('2', order);

        // Refresh cached encoder positions from the mount before computing the delta.
        // Without this, _posRa / _posDec may be stale (only updated on Get*Async reads),
        // and a stale value that happens to match the target produces delta=0 in
        // SlewAxisToAsync, which silently no-ops the slew; exactly the "sometimes
        // doesn't react" symptom.
        await ReadPositionsAsync(order.CancellationToken);

        var (targetRaSteps, targetDecSteps) = SkyToSteps(ra, dec, pointingState);

        Logger.LogInformation(
            "BeginSlewRaDec: target RA={RaH:F4}h Dec={Dec:F4} ({State}) | RA steps {CurRa}->{TgtRa} (delta {DRa}) | Dec steps {CurDec}->{TgtDec} (delta {DDec})",
            ra, dec, pointingState, _posRa, targetRaSteps, targetRaSteps - _posRa,
            _posDec, targetDecSteps, targetDecSteps - _posDec);

        // The progress flag goes up BEFORE the first write (finding 2): a poller that runs between the
        // two axis commands, or before the controller reports running, must already read "slewing".
        Volatile.Write(ref _slewCommandedAtTicks, TimeProvider.GetTimestamp());

        // Slew RA axis
        await SlewAxisToAsync('1', _posRa, targetRaSteps, mustBeTaken, order);
        // Slew Dec axis
        await SlewAxisToAsync('2', _posDec, targetDecSteps, mustBeTaken, order);
    }

    /// <param name="mustBeTaken">Throws where the board does not take the goto. Whoever sent the mount home, or waits for a goto that is under way, needs no word for it: what
    /// finds the mount short of its target sends it again. The first pass of a goto throws, since the polls gave up on it after three and reported a mount that had never moved as
    /// arrived; a run waits for one that does not answer, and sends the goto again. A park is sent by some who do not look again (a safety limit).</param>
    private async ValueTask SlewAxisToAsync(char axis, int currentSteps, int targetSteps, bool mustBeTaken, Order order)
    {
        var delta = targetSteps - currentSteps;
        if (delta == 0)
        {
            Logger.LogInformation("SlewAxis {Axis}: delta=0, skipping (current already matches target)", axis);
            return;
        }

        var forward = delta > 0;
        var absDelta = Math.Abs(delta);

        // GSS picks the GOTO speed tier by distance: below the low-speed margin
        // (5 s of slewing at 128x sidereal = 640 sidereal-seconds of steps) it uses
        // the low-speed GOTO func, else high-speed. Break-point steps (:M) follow
        // GSS's defaults: 3500 for high-speed, 0 for low-speed.
        var cpr = axis == '1' ? _cprRa : _cprDec;
        var lowSpeedMarginSteps = (long)(640.0 * SIDEREAL_RATE / 3600.0 * cpr / 360.0);
        var func = absDelta > lowSpeedMarginSteps ? SkywatcherMotionFunc.HighSpeedGoto : SkywatcherMotionFunc.LowSpeedGoto;
        var breakSteps = func == SkywatcherMotionFunc.HighSpeedGoto ? 3500u : 0u;

        try
        {
            await StartGotoAsync(axis, func, forward, (uint)absDelta, breakSteps, currentSteps, order);
        }
        catch (SkywatcherDriverException ex) when (!mustBeTaken)
        {
            Logger.LogWarning(ex, "SlewAxis {Axis}: the board did not take the goto", axis);
        }
    }

    public ValueTask AbortSlewAsync(CancellationToken cancellationToken) => StopAsync(async () =>
    {
        // Disarm any pending iterative-goto refinement FIRST -- an abort must not be
        // followed by a refinement pass chasing the cancelled target, nor by the rest of a park, nor by a move still waiting to be sent.
        // Nor by the rest of one that is being sent now, of which nothing goes out from here on (see Order).
        lock (_orders)
        {
            EndWhatIsUnderWay();
            EndOrders(ref _newestAbort);
        }
        // The second axis is told whatever became of the first.
        try
        {
            await SendStopAsync('L', '1', CancellationToken.None);
        }
        finally
        {
            await SendStopAsync('L', '2', CancellationToken.None);
        }
        _isSlewingRa = false;
        _isSlewingDec = false;
    });

    public virtual async ValueTask SyncRaDecAsync(double ra, double dec, CancellationToken cancellationToken)
    {
        EnsureEquatorialAlignment("Sync to RA/Dec");

        using var turn = QueueStart(); // the encoders are written while both axes stand
        using var seesToRa = new SeesToRa(this);
        var tracking = TrackingOrder(turn.Number, CancellationToken.None);
        var wasTracking = false;
        try
        {
            await WaitForTurnAsync(turn, cancellationToken);
            // Moves end with it, as they do with a goto, and RA goes back to what it did under one. That is settled by this look and what is known of RA right behind it: later a
            // button may be let go of, or a poll see RA stand that was told to stop before. The look comes first, and before anything is worked out, since it is what finds that the
            // mount has lost its power. That ends a move as well, and the encoders read home then, whichever half it is in.
            var isSaidToTrack = await IsTrackingAsync(cancellationToken);
            var move = _raMove; // and then whether RA is stopping: a release has sent its stop by the time that it writes down that the move is over
            var isToTrack = move is RaMove.OverTracking || (move is RaMove.None && isSaidToTrack && !RaIsStopping);
            await SyncStandingAsync(ra, dec, ((Order)cancellationToken).BeginsWith(() =>
            {
                wasTracking = isToTrack;
                TakeRaMove();
                // And guide pulses: one that was only setting out started its axis between the stop and the new position.
                _newestRaMove = Math.Max(_newestRaMove, tracking.Number);
                _newestDecMove = Math.Max(_newestDecMove, tracking.Number);
            }));
        }
        finally
        {
            // Whatever became of the sync, a mount that tracked goes on tracking, unless it was told to stop meanwhile. One that never got to stop the axes has nothing to resume.
            try
            {
                if (wasTracking)
                {
                    await TrackAtSiderealAsync(tracking);
                }
            }
            catch (OrderEndedException)
            {
                // It was.
            }
        }
        await RememberPositionAsync(moving: false, force: true, cancellationToken);
    }

    /// <summary>Stops both axes and writes where they point.</summary>
    private async ValueTask SyncStandingAsync(double ra, double dec, Order order)
    {
        var cancellationToken = order.CancellationToken;
        await ReadPositionsAsync(cancellationToken);

        // A sync says where the mount already IS, so it stays in the half the Dec encoder is in: the
        // straight solution for a mount that has flipped (or sits at home), the through-the-pole one
        // for a mount that has not. Choosing by the target's hour angle here would teleport the model
        // across the pier on every plate-solve sync of an unflipped rig.
        // At home the Dec encoder sits on the boundary (or a step either side of it), so neither half is where the
        // mount is: take the counterweight-down one a goto would, which in the south is no longer the half the
        // boundary reads as.
        // A mount that lost its position reads home on the Dec encoder wherever it stands, so the half it is in is the half it
        // last knew, never the counterweight-down guess: a sync to a plate solve of a tube through the pole would otherwise put
        // the model on the wrong side of the pier (#1954).
        var decHalfSteps = Volatile.Read(ref _positionLoss) is { } loss ? loss.LastKnown.DecSteps : _posDec;
        var pointingState = IsNearZero(decHalfSteps, _cprDec)
            ? await DestinationSideOfPierAsync(ra, dec, cancellationToken)
            : IsThroughThePole(decHalfSteps) ? PointingState.ThroughThePole : PointingState.Normal;

        var (raSteps, decSteps) = SkyToSteps(ra, dec, pointingState);
        var (raRead, decRead) = (_posRa, _posDec);
        // A sync says where the mount is, which is what a lost position wanted. A board that lost power takes it only as a restore
        // does, with its axes initialised and the encoders read back: left uninitialised, the next look would find it lost again.
        if (Volatile.Read(ref _positionLoss) is not null)
        {
            await WriteLostPositionAsync(raSteps, decSteps, order);
            Interlocked.Exchange(ref _positionLoss, null);
            Logger.LogWarning("{Mount}: position restored by a sync to RA {Ra:F4}h Dec {Dec:F3}", Name, ra, dec);
        }
        else
        {
            // Set encoder positions. "Motor must be full stopped", says Sky-Watcher's command set of :E: a board refuses that of a tracking mount (!2), and
            // only the log would say that the sync was lost. GSServer's SyncToTargetRaDec stops both axes for it too.
            await StopAxisAndWaitAsync('1', order);
            await StopAxisAndWaitAsync('2', order);
            // An axis that ran went on until it stood, and where it points went with it. However long that took, it is as many steps further.
            await ReadPositionsAsync(cancellationToken);
            raSteps += _posRa - raRead;
            decSteps += _posDec - decRead;
            // Both, though the caller gives up on it by now: RA of the new place with Dec of the old one is where nobody said that the mount is.
            await SendCommandVerifiedAsync('E', '1', SkywatcherProtocol.EncodePosition(raSteps), CancellationToken.None);
            await SendCommandVerifiedAsync('E', '2', SkywatcherProtocol.EncodePosition(decSteps), CancellationToken.None);
        }
        _posRa = raSteps;
        _posDec = decSteps;
    }

    #endregion

    #region Move Axis

    public async ValueTask MoveAxisAsync(TelescopeAxis axis, double rate, CancellationToken cancellationToken)
    {
        if (axis is not (TelescopeAxis.Primary or TelescopeAxis.Seconary))
        {
            throw new InvalidOperationException($"Axis {axis} is not supported");
        }

        try
        {
            if (rate == 0.0)
            {
                await StopAsync(() => StopMoveAsync(axis));
            }
            else
            {
                await StartMoveAsync(axis, rate, cancellationToken);
            }
        }
        catch (OrderEndedException)
        {
            // Stopped, given another rate, or aborted, while this waited or was being sent: sent on, the axis would run on. What ended it has the axis now.
        }
    }

    /// <summary>The end of a move (rate 0).</summary>
    private async ValueTask StopMoveAsync(TelescopeAxis axis)
    {
        Order order;
        lock (_orders) // in one go: a start that begins as this is given may end it, but not before this has ended the move
        {
            order = axis is TelescopeAxis.Primary ? RaReleaseOrder() : MoveOrder(axis, NextNumber(), CancellationToken.None);
            TakeAxis(axis, order);
        }
        if (axis is not TelescopeAxis.Primary)
        {
            await SendStopAsync('K', '2', CancellationToken.None);
            return;
        }

        var press = Volatile.Read(ref _presses[0]);
        try
        {
            switch (_raMove)
            {
                case RaMove.OverTracking:
                    await ReturnRaToTrackingAsync(order);
                    break;
                case RaMove.None when await StopForTheButtonAsync():
                    break; // what had ended the move never came through to the board
                case RaMove.None when await RaOnlyTracksAsync():
                    return; // the second of two releases, or that of a button whose move a goto took the place of: a stop would end the tracking
                default:
                    await SendStopAsync('K', '1', order);
                    break;
            }
            NoteDown(order, EndRaMove);
        }
        catch (OrderEndedException) when (Volatile.Read(ref _raMoveTakenAt) > order.Number)
        {
            // A start has RA from here on. But where that comes to nothing, RA would turn on for the button. Another release does all of this itself.
            await StopForTheButtonAsync();
        }

        async ValueTask<bool> StopForTheButtonAsync()
        {
            if (press is 0 || !await StopWhatItStartedAsync('1', new Order(press, $"{Name}: a button in RA was let go of", () => order.Number, CancellationToken.None)))
            {
                return false;
            }
            lock (_orders)
            {
                _presses[0] = _presses[0] == press ? 0 : _presses[0];
            }
            return true;
        }
    }

    /// <summary>A move in RA is over, and nothing turns the axis for a button any more. For <see cref="Order.BeginsWith"/> or <see cref="NoteDown"/>.</summary>
    private void EndRaMove()
    {
        _raMove = RaMove.None;
        _presses[0] = 0;
    }

    private async ValueTask StartMoveAsync(TelescopeAxis axis, double rate, CancellationToken cancellationToken)
    {
        using var turn = QueueStart(axis);
        var order = MoveOrder(axis, turn.Number, cancellationToken);
        var axisChar = axis == TelescopeAxis.Primary ? '1' : '2';

        await EnsurePositionKnownAsync("Moving the mount", cancellationToken);
        await WaitForTurnAsync(turn, cancellationToken);
        if (IsUnderWay)
        {
            await EndSlewAsync(order);
        }

        // One that is still coming to a stop says that it tracks, though its tracking was turned off.
        if (axis is TelescopeAxis.Primary
            && (_raMove is RaMove.OverTracking || (_raMove is RaMove.None && await IsTrackingAsync(cancellationToken) && !RaIsStopping)))
        {
            await MoveRaOverTrackingAsync(rate, order);
            return;
        }

        var move = order.BeginsWith(() =>
        {
            LeavePark();
            TakeAxis(axis, order);
            _presses[axisChar - '1'] = order.Number;
            if (axis is TelescopeAxis.Primary)
            {
                _raMove = RaMove.WithoutTracking;
            }
        });

        var forward = rate > 0;
        var absRate = Math.Abs(rate);

        // Determine if high speed
        var siderealDegPerSec = SIDEREAL_RATE / 3600.0;
        var highSpeed = absRate > siderealDegPerSec * 2; // high speed above 2x sidereal

        // High-speed slew func must pair with the highSpeed T1 preset below (the
        // firmware interprets the :I period at 1/highSpeedRatio scale in that mode).
        var func = highSpeed ? SkywatcherMotionFunc.HighSpeedSlew : SkywatcherMotionFunc.LowSpeedSlew;
        var cpr = axisChar == '1' ? _cprRa : _cprDec;
        var t1 = SkywatcherProtocol.ComputeT1Preset(_tmrFreq, cpr, absRate, highSpeed, _highSpeedRatio);
        await StartByLookAsync(axisChar, move, async (status, start) =>
        {
            // The axis may be running (tracking, or a previous MoveAxis at a different
            // rate): real firmware rejects :G mid-motion (!2), so stop and wait first.
            if (status.IsRunning)
            {
                await StopAxisAndWaitAsync(axisChar, start);
            }
            await StartAtRateAsync(axisChar, func, forward, t1, start);
        });
    }

    /// <summary>
    /// Ends a slew for a button that is pressed meanwhile: both axes stop. After a goto the mount tracks from where it is, as it does at the end of any, and GSServer's MoveAxis does the
    /// same. On its way to a park or home it stands, and tracking that is turned on ends these two as well, and unparking a park. Whoever sees to the slew would send it on otherwise,
    /// and take the axis back from under the finger; and the axis that has no button would go on to where it was sent.
    /// </summary>
    /// <param name="by">What ends it, and has its turn. This has the number of that, which it must not end.</param>
    /// <remarks>
    /// Once it has begun it is done to the end, whoever gives up on what ends it, and it is done where the button was let go of by then: the mount would be left without the goto and
    /// without the tracking that comes after it.
    /// </remarks>
    private async ValueTask EndSlewAsync(Order by)
    {
        var isGoto = !double.IsNaN(_gotoTargetRa);
        using var seesToRa = isGoto ? new SeesToRa(this) : null;
        var stop = new Order(by.Number, $"{Name}: a slew was ended by something else", () => NewestGotoEnd, by.CancellationToken)
            .BeginsWith(() => TakeBothAxes(by), isSeenThrough: true);
        try
        {
            await SendCommandOnceAsync('K', '1', null, stop); // neither goes on at full speed while the other is waited for
            await StopAxisAndWaitAsync('2', stop);
            await StopAxisAndWaitAsync('1', stop);
        }
        catch when (stop.HasBegun)
        {
            await StopFailedSlewAsync(stop); // the axis that was not told yet as well, or it goes on to its target
            throw;
        }
        if (!isGoto)
        {
            return;
        }
        try
        {
            await TrackAtSiderealAsync(TrackingOrder(by.Number, CancellationToken.None));
        }
        catch (OrderEndedException)
        {
            // Turned off meanwhile, which a move in Dec outlasts. One in RA was ended as well.
        }
    }

    /// <summary>
    /// Whether RA turns just as tracking turns it, going by the rate too: a board says of any constant speed that it tracks, so of a move that a driver before this one began as
    /// well. RA that something else sees to (<see cref="_raIsSeenTo"/>) is no move either: nothing is asked then, since a guide pulse is timed. False where the board does not
    /// say, so that whoever asks for a stop has it sent.
    /// </summary>
    private async ValueTask<bool> RaOnlyTracksAsync()
    {
        if (Volatile.Read(ref _raIsSeenTo) > 0)
        {
            return true;
        }
        try
        {
            var status = await QueryAxisStatusAsync('1', CancellationToken.None);
            return status.IsRunning && status.IsTracking && !status.IsHighSpeed && status.IsForward == !IsSouthernHemisphere
                && await ReadStepPeriodAsync('1', CancellationToken.None) == SkywatcherProtocol.ComputeT1Preset(_tmrFreq, _cprRa, SIDEREAL_RATE / 3600.0, false, _highSpeedRatio);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "{Mount}: RA does not say how it turns, so it is stopped", Name);
            return false;
        }
    }

    /// <summary>
    /// The fastest an RA move riding on tracking runs in the low-speed slew func, in multiples of sidereal: GSServer's
    /// <c>LowSpeedMargin</c> (<c>128 * SiderealRate</c>, GS.SkyWatcher/SkyWatcher.cs). Below it the move keeps the func tracking runs
    /// in, so a held button changes only the step period, as a pulse does.
    /// </summary>
    internal const double OverTrackingLowSpeedMarginSidereal = 128;

    /// <summary>
    /// An RA move on a tracking mount, the rate ADDED to tracking (the owner, 2026-10-20: the handset's slow speeds behave like guide
    /// pulses and tracking never stops). A combined rate that keeps the axis turning the tracking way at low speed changes only the
    /// step period, live, as an RA pulse does: no stop, no :G, which real firmware refuses mid-motion. One that reverses the axis (East
    /// faster than sidereal) or needs high speed stops it and starts it again, the way GSServer's unbounded pulse had to. Rate 0
    /// returns the axis to sidereal tracking (<see cref="ReturnRaToTrackingAsync"/>).
    /// </summary>
    private async ValueTask MoveRaOverTrackingAsync(double rate, Order asked)
    {
        var south = IsSouthernHemisphere;
        var trackingForward = !south;
        var siderealDegPerSec = SIDEREAL_RATE / 3600.0;

        var order = asked.BeginsWith(() =>
        {
            LeavePark();
            TakeAxis(TelescopeAxis.Primary, asked);
            _raMove = RaMove.OverTracking;
            _presses[0] = asked.Number;
        });
        // Along the tracking direction: a positive rate is the motor's forward, which is the tracking way in the north only.
        var along = siderealDegPerSec + (south ? -rate : rate);
        var forward = along >= 0 ? trackingForward : !trackingForward;
        var speed = Math.Abs(along);
        var highSpeed = speed > siderealDegPerSec * OverTrackingLowSpeedMarginSidereal;

        try
        {
            var now = await QueryAxisStatusAsync('1', order.CancellationToken);
            if (!highSpeed && KeepsTurning(now, forward))
            {
                // East at exactly sidereal cancels tracking; the boards cannot encode a zero step period, so the axis creeps at a
                // thousandth of sidereal and looks stopped with no stop/start transient, as an East pulse at 1x does.
                var t1Live = SkywatcherProtocol.ComputeT1Preset(_tmrFreq, _cprRa, Math.Max(speed, siderealDegPerSec * 1e-3), false, _highSpeedRatio);
                await SendCommandVerifiedAsync('I', '1', SkywatcherProtocol.EncodeUInt24(t1Live), order);
                return;
            }

            if (now.IsRunning)
            {
                await StopAxisAndWaitAsync('1', order);
            }
            var func = highSpeed ? SkywatcherMotionFunc.HighSpeedSlew : SkywatcherMotionFunc.LowSpeedSlew;
            var t1 = SkywatcherProtocol.ComputeT1Preset(_tmrFreq, _cprRa, Math.Max(speed, siderealDegPerSec * 1e-3), highSpeed, _highSpeedRatio);
            await StartAtRateAsync('1', func, forward, t1, order);
        }
        catch when (order.HasBegun)
        {
            // The move did not come about, and RA stands for it, or runs at a rate nobody knows: a mount that tracked goes back to that. Unless something newer has RA, which
            // ends this order for good.
            await ReturnRaToTrackingAsync(order.Uncancellable);
            NoteDown(order, EndRaMove);
            throw;
        }
    }

    /// <summary>
    /// Returns RA from a move to the tracking that it rode on. VERIFIED as a pulse's restore is, since a lost one tracks at the move's rate all night. An axis that keeps
    /// turning has its rate set at once; one that a move had to stop, or was stopping as it ended, is started again. That one is stopped before the mount is asked whether it may
    /// track: where it may not, since its power went, or does not say, RA ran on at the rate of the move.
    /// </summary>
    private async ValueTask ReturnRaToTrackingAsync(Order order)
    {
        var ra = await QueryAxisStatusAsync('1', order.CancellationToken);
        if (KeepsTurning(ra, forward: !IsSouthernHemisphere))
        {
            var t1Sidereal = SkywatcherProtocol.ComputeT1Preset(_tmrFreq, _cprRa, SIDEREAL_RATE / 3600.0, false, _highSpeedRatio);
            await SendCommandVerifiedAsync('I', '1', SkywatcherProtocol.EncodeUInt24(t1Sidereal), order);
            return;
        }

        if (ra.IsRunning)
        {
            await SendStopAsync('K', '1', order);
        }
        await EnsureCanTrackAsync(order.CancellationToken);
        await TrackAtSiderealAsync(order);
    }

    #endregion

    #region Pulse Guide

    /// <summary>
    /// Minimum pulse duration. Below the serial round-trip latency a pulse is noise;
    /// matches GSServer's MinPulseDurationRa/Dec default of 20 ms.
    /// </summary>
    private static readonly TimeSpan MinPulseDuration = TimeSpan.FromMilliseconds(20);

    /// <summary>
    /// A background hold that failed after its caller had already been released, kept until someone
    /// asks. First one wins and it is cleared on read.
    /// </summary>
    /// <remarks>
    /// Start-and-return means the restore no longer has a caller to throw to, which is the one
    /// thing the blocking shape did get right. Rather than invent a channel for it, the fault is
    /// parked here and re-thrown from the next <see cref="StartPulseGuideAsync"/> or
    /// <see cref="IsPulseGuidingAsync"/> -- and the second of those is the one that matters,
    /// because it is what the guider polls WHILE waiting for this very pulse, so a failed restore
    /// still surfaces inside the same guide frame that caused it.
    /// </remarks>
    private Exception? _pendingPulseFault;

    private void ThrowPendingPulseFault()
    {
        if (Interlocked.Exchange(ref _pendingPulseFault, null) is { } fault)
        {
            throw fault;
        }
    }

    /// <summary>
    /// Starts a guide pulse and returns once the motor board has been COMMANDED, honouring the
    /// contract on <see cref="IMountDriver.StartPulseGuideAsync"/>.
    /// </summary>
    /// <remarks>
    /// <para>Synta boards have no "pulse for N ms" primitive -- an RA pulse changes the live step
    /// period and the driver must send the <c>:I</c> restore itself, a Dec pulse starts the axis and
    /// the driver must send the <c>:K</c> -- so SOMETHING has to hold the duration. It used to be
    /// the caller's await, which is why RA and Dec guide corrections serialised on this mount family
    /// and no other. It is now a background task, and the split is exactly at "commanded": the START
    /// commands go out on the caller's own path, so a mount that will not accept the pulse is still
    /// the caller's problem, while the wait and the restore are not.</para>
    ///
    /// <para><b>The in-flight count is raised BEFORE the first write and lowered only when the hold
    /// ends</b> (GSS #109 / finding 2): a caller must never be able to observe "no pulse running"
    /// for a pulse that has been issued. It stays a counter rather than a flag so an overlapping
    /// RA+Dec pair clears only when BOTH finish.</para>
    ///
    /// <para>The caller's token is deliberately passed into the hold. Cancelling a run should cut a
    /// pulse short, and the restore already runs under <see cref="CancellationToken.None"/> in a
    /// <c>finally</c> so it happens anyway -- an abandoned pulse must not leave the axis at
    /// <c>(1 +/- f) x sidereal</c>.</para>
    /// </remarks>
    public async ValueTask StartPulseGuideAsync(GuideDirection direction, TimeSpan duration, CancellationToken cancellationToken)
    {
        ThrowPendingPulseFault();

        if (duration < MinPulseDuration)
        {
            Logger.LogDebug("Ignoring {Direction} pulse of {DurationMs:F1} ms (below the {MinMs} ms floor)",
                direction, duration.TotalMilliseconds, MinPulseDuration.TotalMilliseconds);
            return;
        }

        // Signalled by the core the moment the board has been commanded; the caller waits on this
        // and nothing more. RunContinuationsAsynchronously so completing it cannot drag the hold's
        // remaining work onto the caller's thread, which would re-serialise the very thing this
        // change exists to stop.
        var commanded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = RunPulseAsync(direction, duration, commanded, cancellationToken);
        await commanded.Task;
    }

    /// <summary>
    /// Runs the whole pulse -- start commands, the hold, the restore -- releasing the caller at the
    /// "commanded" point via <paramref name="commanded"/>.
    /// </summary>
    private async Task RunPulseAsync(
        GuideDirection direction, TimeSpan duration, TaskCompletionSource commanded, CancellationToken cancellationToken)
    {
        // Both before the wait: whatever is given to RA from here on is newer, and a button that is let go of has nothing to stop.
        var isInRa = direction is GuideDirection.East or GuideDirection.West;
        var order = MoveOrder(isInRa ? TelescopeAxis.Primary : TelescopeAxis.Seconary, NextNumber(), cancellationToken);
        using var seesToRa = isInRa ? new SeesToRa(this) : null;
        var isInFlight = false;
        try
        {
            // A sync has RA stand for a moment, and tracking that is being turned on does not turn it yet. A pulse that looks at the mount then takes it for one that does not
            // track, and stops RA for good at its end.
            await WaitForTurnAsync(turn: null, cancellationToken);

            // As ASCOM has it. One in Dec stopped the axis on its way, and after a few of them the goto was taken to have arrived, far from its target. The poll that this takes
            // finds that a goto has arrived where nobody else has asked.
            if (IsUnderWay && await IsSlewingAsync(cancellationToken))
            {
                throw new InvalidOperationException($"{Name} is slewing, and takes no guide pulse until it has arrived");
            }

            // Mark a pulse in flight so IsSlewingAsync does not report this motion as a slew and
            // IsPulseGuidingAsync reports it instead (ASCOM semantics). Counter, not a flag, so an
            // overlapping RA+Dec pulse pair clears only when BOTH complete.
            Interlocked.Increment(ref _pulseGuideInFlight);
            isInFlight = true;
            await PulseGuideCoreAsync(direction, duration, order, seesToRa, commanded, cancellationToken);
        }
        catch (OrderEndedException)
        {
            // Something newer has the axis, which the stop at the end of this pulse would end. Or a button is held there.
        }
        catch (OperationCanceledException ex) when (cancellationToken.IsCancellationRequested)
        {
            // A cancelled pulse is NOT a fault and must not be parked: parking it would re-throw an
            // OperationCanceledException from some unrelated later IsPulseGuiding, long after the
            // run that cancelled it had gone. The restore/stop still ran -- every branch does it in
            // a finally under CancellationToken.None precisely so an abandoned pulse cannot leave
            // the axis at (1 +/- f) x sidereal. Logged rather than swallowed silently.
            Logger.LogDebug(ex, "{Direction} pulse cancelled after {DurationMs:F0} ms; the axis was still restored",
                direction, duration.TotalMilliseconds);
            commanded.TrySetException(ex);
        }
        catch (Exception ex)
        {
            // Before "commanded" the caller is still waiting, so the fault is theirs to catch.
            // After it, nobody is: park it for the next Start or IsPulseGuiding to re-throw.
            if (!commanded.TrySetException(ex))
            {
                Interlocked.CompareExchange(ref _pendingPulseFault, ex, null);
            }
        }
        finally
        {
            // Belt and braces: a path that somehow returned without signalling must not wedge the
            // caller on a task that will never complete.
            commanded.TrySetResult();
            seesToRa?.Dispose();
            if (isInFlight)
            {
                Interlocked.Decrement(ref _pulseGuideInFlight);
            }
        }
    }

    /// <param name="order">Not for a pulse in RA on a mount that tracks, which only changes the rate of that and back.</param>
    /// <param name="seesToRa">For a pulse in RA.</param>
    private async ValueTask PulseGuideCoreAsync(
        GuideDirection direction, TimeSpan duration, Order order, SeesToRa? seesToRa, TaskCompletionSource commanded, CancellationToken cancellationToken)
    {
        var guideRate = _guideRate;
        var siderealDegPerSec = SIDEREAL_RATE / 3600.0;

        if (direction is GuideDirection.East or GuideDirection.West)
        {
            // RA pulse guiding OFFSETS the sidereal tracking rate rather than replacing it:
            // West = (1+f) x sidereal, East = (1-f) x sidereal, both in the tracking
            // direction (forward north / reverse south). Commanding f x sidereal with a
            // direction flag (the old behaviour) made BOTH pulses drift the star east
            // relative to the sky: a West pulse ran the axis slower than sidereal (-f
            // relative) and an East pulse reversed it (-(1+f) relative), with a (1+f)/f
            // gain asymmetry between the two directions.
            // Never negative for East: SkywatcherGuideRate bounds Fraction at 1.0, so the axis
            // never has to reverse and a live :I (which sets magnitude only, direction living in :G)
            // is the correct command. That bound is the type's whole purpose -- see its remarks, and
            // GSServer's #89, which had to stop/re-:G/restart precisely because its rate is unbounded.
            var rateFactor = direction is GuideDirection.West
                ? guideRate.WestRateFactor
                : guideRate.EastRateFactor;
            // At 1.0x an East pulse cancels tracking exactly, and the boards cannot encode a zero step
            // period -- command sidereal/1000 so the axis looks stopped without a stop/start transient
            // (GSS does the same). Named on the type rather than a Math.Max clamp here: a clamp reads
            // as defence against negatives and would keep silently "working" if the bound were lifted.
            var guideSpeed = siderealDegPerSec *
                (direction is GuideDirection.East && guideRate.EastPulseHaltsTheAxis ? 1e-3 : rateFactor);
            var t1Pulse = SkywatcherProtocol.ComputeT1Preset(_tmrFreq, _cprRa, guideSpeed, false, _highSpeedRatio);
            var t1Sidereal = SkywatcherProtocol.ComputeT1Preset(_tmrFreq, _cprRa, siderealDegPerSec, false, _highSpeedRatio);

            // Decide the RA branch from the LIVE tracking status (a fresh axis-status query), not a
            // cached flag. A real SkyWatcher (and the fake) resumes sidereal tracking when a goto
            // completes; a cached "desired tracking" flag was NOT synced on that path, so the first
            // post-slew RA pulse took the stop/start branch and :K-stopped the just-resumed tracking,
            // de-tracking the mount through guider calibration (the garbage-data root cause). One
            // status round-trip per pulse always reflects reality and cannot desync.
            if (await IsTrackingAsync(cancellationToken))
            {
                // The axis is already running at sidereal in the tracking direction and the
                // combined rate never changes sign (f <= 1): change ONLY the step period
                // (:I) live, then restore it. No stop/start; a K+G+I+J round trip adds
                // decel/accel transients comparable to a short pulse's length, and real
                // firmware rejects :G while the motor is running (error !2).
                // Neither goes out to a goto or park that has RA by then: a board does not support a new step period while it slews at high speed (the command set, on :I), and
                // INDI's EQMod sends none during a goto. Nor to a button that is held in RA, whose rate counts, and whose release has the mount track again.
                // RA has its rate from the first try on, also where nobody can say whether that was taken.
                var rate = new Order(
                    order.Number, $"{Name}: a guide pulse in RA was ended", () => _raMove is RaMove.None && !GoesByAButton('1') ? NewestTrackingEnd : long.MaxValue, cancellationToken)
                { IsForTheRateOnly = true }.BeginsWith(() => _raRateOf = order.Number);
                try
                {
                    // In the try, since one that is given up on may have been taken all the same.
                    var since = await SendUntilTakenAsync('I', '1', SkywatcherProtocol.EncodeUInt24(t1Pulse), RunsAtThePulsesRateAsync, rate);
                    // The timer first, the caller second (PulseHold, #2330).
                    await PulseHold.RunAsync(TimeProvider, LeftOf(duration, since), commanded, cancellationToken);
                }
                finally
                {
                    // Restore the sidereal step period even when the pulse is cancelled;
                    // a stuck guide rate would drift the mount at (1±f) x sidereal forever.
                    // VERIFIED, not merely sent: this is the one command in a pulse whose failure
                    // is both invisible and permanent, so an unacknowledged restore is a fault the
                    // session must see rather than a log line nobody reads until the morning.
                    if (rate.HasBegun) // else RA was told nothing, and the caller hears why
                    {
                        await SendCommandVerifiedAsync('I', '1', SkywatcherProtocol.EncodeUInt24(t1Sidereal), EndOfItsRate(order));
                    }
                }
            }
            else
            {
                // Not tracking: there is no baseline to offset. Run the axis at the
                // combined rate for the duration, then stop it again.
                var south = IsSouthernHemisphere;
                seesToRa?.Dispose(); // whatever ends this pulse from here on stops RA itself
                lock (_orders)
                {
                    _raPulsesOnStoppedAxis.Add(order.Number); // before the first write: IsTrackingAsync must never see this motion as tracking
                }
                try
                {
                    var since = await StartAtRateAsync('1', SkywatcherMotionFunc.LowSpeedSlew, forward: !south, t1Pulse, order);
                    try
                    {
                        await PulseHold.RunAsync(TimeProvider, LeftOf(duration, since), commanded, cancellationToken);
                    }
                    finally
                    {
                        // Same reasoning as the :I1 restore above: this :K1 is the only thing that ends
                        // the motion the pulse started, and the axis is NOT tracking, so a lost stop is
                        // an axis running at the combined rate with nothing scheduled to halt it.
                        await StopWhatItStartedAsync('1', order);
                    }
                }
                finally
                {
                    lock (_orders)
                    {
                        _raPulsesOnStoppedAxis.Remove(order.Number);
                    }
                }
            }

            // A board that does not say is taken to do so: a correction that was not made is made after the next frame, and one that goes on too long costs that frame.
            async ValueTask<bool> RunsAtThePulsesRateAsync(CancellationToken ct)
                => await ReadStepPeriodAsync('1', ct) is not { } t1 || Math.Abs((long)t1 - t1Pulse) < Math.Abs((long)t1 - t1Sidereal);
        }
        else
        {
            // Dec has no tracking baseline: move the axis at f x sidereal in the pulse direction.
            var forward = direction switch
            {
                GuideDirection.North => true,  // Dec forward
                GuideDirection.South => false, // Dec reverse
                _ => throw new ArgumentException($"Unknown guide direction {direction}", nameof(direction))
            };
            var guideSpeed = siderealDegPerSec * guideRate.Fraction;

            if (_decPulseGoTo)
            {
                await DecPulseAsMicroGotoAsync(forward, guideSpeed, duration, commanded, order);
                return;
            }

            await HaveDecStandForAPulseAsync(order);
            var t1 = SkywatcherProtocol.ComputeT1Preset(_tmrFreq, _cprDec, guideSpeed, false, _highSpeedRatio);
            var since = await StartAtRateAsync('2', SkywatcherMotionFunc.LowSpeedSlew, forward, t1, order);
            try
            {
                await PulseHold.RunAsync(TimeProvider, LeftOf(duration, since), commanded, cancellationToken);
            }
            finally
            {
                // Verified for the same reason as the RA paths. Note :K only STARTS a deceleration,
                // so a '=' here proves the board accepted the stop, not that the axis has halted --
                // strictly weaker than the FullStop poll the goto paths use, and strictly stronger
                // than not looking at the answer at all, which is what this used to do.
                await StopWhatItStartedAsync('2', order);
            }
        }
    }

    /// <summary>
    /// Real firmware rejects :G while the axis is still decelerating from the previous pulse's :K2 (error !2). Mirror the slew paths: ensure a full stop before :G2. Cheap when
    /// already stopped (one status round-trip). But a button that is held there is not ended by a pulse.
    /// </summary>
    private async ValueTask HaveDecStandForAPulseAsync(Order pulse)
    {
        if ((await QueryAxisStatusAsync('2', pulse.CancellationToken)).IsRunning)
        {
            if (GoesByAButton('2'))
            {
                throw new OrderEndedException($"{Name}: a button is held in Dec");
            }
            await StopAxisAndWaitAsync('2', pulse);
        }
    }

    /// <summary>What is left of a pulse whose axis moves since <paramref name="since"/>: one whose start was taken and not acknowledged has run for as long as nobody knew.</summary>
    private TimeSpan LeftOf(TimeSpan duration, long since)
    {
        var left = duration - TimeProvider.GetElapsedTime(since);
        return left > TimeSpan.Zero ? left : TimeSpan.Zero;
    }

    /// <summary>
    /// Dec pulse as a relative low-speed micro-GOTO (GSServer's DecPulseGoTo mode): the
    /// duration converts to an exact step count (duration x rate in arcsec x steps/arcsec),
    /// the goto runs it, and we poll until FullStop (3.5 s cap, GSS's wait). Faster settling
    /// than holding the rate for the full duration, and the displacement is exact.
    /// </summary>
    private async ValueTask DecPulseAsMicroGotoAsync(
        bool forward, double guideSpeedDegPerSec, TimeSpan duration, TaskCompletionSource commanded, Order order)
    {
        var cancellationToken = order.CancellationToken;
        var arcsec = guideSpeedDegPerSec * 3600.0 * duration.TotalSeconds;
        var steps = (int)Math.Round(arcsec * _cprDec / (360.0 * 3600.0));
        if (steps == 0)
        {
            Logger.LogDebug("Dec micro-GOTO pulse of {DurationMs:F1} ms rounds to zero steps; skipping", duration.TotalMilliseconds);
            return;
        }

        await HaveDecStandForAPulseAsync(order);

        steps = _firmwareInfo.MountModel.AdjustGotoSteps(steps);
        // Where it stands now, by which a start whose reply is lost shows whether it was taken: a pulse this short is over by then.
        var from = await ReadStepsAsync('2', cancellationToken) ?? throw new InvalidOperationException($"{Name} is not connected");
        await StartGotoAsync('2', SkywatcherMotionFunc.LowSpeedGoto, forward, (uint)steps, breakSteps: 0, from, order);
        commanded.TrySetResult();

        var pollInterval = TimeSpan.FromMilliseconds(25);
        var timeout = TimeSpan.FromSeconds(3.5);
        var waited = TimeSpan.Zero;
        while (waited < timeout)
        {
            if (order.IsEnded || !(await QueryAxisStatusAsync('2', cancellationToken)).IsRunning)
            {
                return;
            }
            await TimeProvider.SleepAsync(pollInterval, cancellationToken);
            waited += pollInterval;
        }
        Logger.LogWarning("Dec micro-GOTO pulse ({Steps} steps) did not reach full stop within {TimeoutSeconds:F1}s", steps, timeout.TotalSeconds);
    }

    /// <summary>
    /// Whether any pulse is still running -- and the place a failed background hold is reported.
    /// </summary>
    /// <remarks>
    /// Throwing from what looks like a read is deliberate. The guider polls this WHILE waiting for
    /// a pulse it just started, so it is the only place a restore that would not take can be
    /// reported inside the guide frame that caused it; report it from the next
    /// <see cref="StartPulseGuideAsync"/> alone and a run that stops guiding right afterwards never
    /// hears about a mount left at <c>(1 +/- f) x sidereal</c>. ASCOM allows any property to throw a
    /// driver exception, and this is exactly the situation the allowance is for.
    /// </remarks>
    public ValueTask<bool> IsPulseGuidingAsync(CancellationToken cancellationToken)
    {
        ThrowPendingPulseFault();
        return ValueTask.FromResult(Volatile.Read(ref _pulseGuideInFlight) > 0);
    }

    #endregion

    #region Guide Rates

    public ValueTask<double> GetGuideRateRightAscensionAsync(CancellationToken cancellationToken)
    {
        // Reports what the mount is ACTUALLY set to, derived from the snapped rate rather than from
        // whatever was last requested -- ASCOM's contract is that a getter reflects the hardware.
        return ValueTask.FromResult(_guideRate.Fraction * SIDEREAL_RATE / 3600.0);
    }

    public async ValueTask SetGuideRateRightAscensionAsync(double value, CancellationToken cancellationToken)
    {
        // The firmware offers five rates and nothing between them, so an ASCOM client's arbitrary
        // double must snap. SAY SO when it moves materially: guiding at a rate nobody asked for looks
        // like poor seeing or a mis-tuned aggressiveness, and silence there costs a night to diagnose.
        var siderealDegPerSec = SIDEREAL_RATE / 3600.0;
        var fraction = value / siderealDegPerSec;
        _guideRate = SkywatcherGuideRate.Nearest(fraction);
        if (SkywatcherGuideRate.WasSnapped(fraction, _guideRate))
        {
            Logger.LogInformation(
                "{MountName}: guide rate {Requested:F3}x sidereal is not encodable; using {Applied:F3}x.",
                Name, fraction, _guideRate.Fraction);
        }
        await SetAutoguidePortSpeedAsync('1', cancellationToken);
    }

    /// <summary>
    /// Sends <c>:P</c>, the speed of the mount's ST-4 autoguide port. No pulse of this driver goes by it, so a board that does not know the command does without.
    /// </summary>
    private async ValueTask SetAutoguidePortSpeedAsync(char axis, CancellationToken cancellationToken)
    {
        try
        {
            await SendCommandVerifiedAsync('P', axis, _guideRate.WireIndex, cancellationToken);
        }
        catch (SkywatcherDriverException ex) when (ex.IsRefusal)
        {
            Logger.LogWarning(ex, "{MountName}: the ST-4 port of axis {Axis} keeps its speed", Name, axis);
        }
    }

    public ValueTask<double> GetGuideRateDeclinationAsync(CancellationToken cancellationToken)
        => GetGuideRateRightAscensionAsync(cancellationToken); // same guide speed for both axes

    public async ValueTask SetGuideRateDeclinationAsync(double value, CancellationToken cancellationToken)
    {
        await SetGuideRateRightAscensionAsync(value, cancellationToken);
        // RA setter already snapped the rate and sent :P to axis 1;
        // also send to axis 2 for the Dec ST-4 port
        await SetAutoguidePortSpeedAsync('2', cancellationToken);
    }

    #endregion

    #region Rates (not supported)

    public ValueTask<double> GetRightAscensionRateAsync(CancellationToken cancellationToken)
        => ValueTask.FromResult(0.0);

    public ValueTask SetRightAscensionRateAsync(double value, CancellationToken cancellationToken)
        => throw new InvalidOperationException("Skywatcher does not support setting RA rate offset");

    public ValueTask<double> GetDeclinationRateAsync(CancellationToken cancellationToken)
        => ValueTask.FromResult(0.0);

    public ValueTask SetDeclinationRateAsync(double value, CancellationToken cancellationToken)
        => throw new InvalidOperationException("Skywatcher does not support setting Dec rate offset");

    #endregion

    #region Pier Side

    /// <summary>Read off the Dec encoder half -- the mechanical state -- except in alt-az, which has none.</summary>
    public PointingStateSource PointingStateSource
        => _alignmentMode == AlignmentMode.AltAz ? PointingStateSource.None : PointingStateSource.Measured;

    public async ValueTask<PointingState> GetSideOfPierAsync(CancellationToken cancellationToken)
    {
        // Alt-az mounts have no pier side. Reporting Unknown also makes the session's GEM-only flip
        // gate skip meridian-flip handling for this mount.
        if (_alignmentMode == AlignmentMode.AltAz)
        {
            return PointingState.Unknown;
        }

        // A mount that lost its position reads home on the Dec encoder wherever it stands; it has not moved since it lost
        // power, so it is in the half it last knew (#1954).
        if (Volatile.Read(ref _positionLoss) is { } loss)
        {
            return IsThroughThePole(loss.LastKnown.DecSteps) ? PointingState.ThroughThePole : PointingState.Normal;
        }

        // Pier side is determined from the Dec encoder position (the physical orientation of
        // the telescope), not from HA (which only tells you where the target is in the sky).
        // Following GSServer GermanPolar convention (SkyServer.SideOfPier):
        //   Raw mount Dec axis = pos / CPR * 360 + 90  (home encoder 0x800000 = 90°)
        //   App-space = 180 - raw
        //   Normal (counterweight down while looking WEST) when |app-space| < 90.0000000001,
        //   i.e. 0 <= raw < 180, which is 0 <= pos < CPR/2 -- the home boundary is INCLUSIVE, so a
        //   mount that has never moved is Normal and the connect-time pole sync round-trips to HA 0.
        // This is the REPORTING half of GSS's model; SkyToSteps is the CHOOSING half, and the two
        // must agree or a goto lands in a state it then mis-reports.
        if (_cprDec == 0 || await ReadStepsAsync('2', cancellationToken) is not { } steps)
        {
            return PointingState.Normal;
        }
        _posDec = steps;
        return IsThroughThePole(steps) ? PointingState.ThroughThePole : PointingState.Normal;
    }

    /// <summary>
    /// GSS's forced flip: reach the CURRENT sky position through the other axis solution. A no-op when
    /// the mount is already in the requested state. Refuses <see cref="PointingState.Unknown"/> and
    /// alt-az. GSS additionally refuses a forced flip outside its flip limits; this driver knows no such
    /// bound of its own -- the mount safety limit is the one that applies, and it acts on the result.
    /// </summary>
    public async ValueTask SetSideOfPierAsync(PointingState pointingState, CancellationToken cancellationToken)
    {
        EnsureEquatorialAlignment("Set side of pier");
        using var turn = QueueStart();
        var order = GotoOrder("A meridian flip", turn.Number, cancellationToken);
        await EnsurePositionKnownAsync("A meridian flip", cancellationToken);
        if (pointingState is not (PointingState.Normal or PointingState.ThroughThePole))
        {
            throw new ArgumentOutOfRangeException(nameof(pointingState), pointingState, "A pointing state to flip to must be Normal or ThroughThePole");
        }
        if (_cprRa == 0 || _cprDec == 0)
        {
            throw new InvalidOperationException("Mount not initialized");
        }
        // In its turn: what is being sent before this may well put the mount on the other side.
        await WaitForTurnAsync(turn, cancellationToken);
        if (await GetSideOfPierAsync(cancellationToken) == pointingState)
        {
            return;
        }

        // The same target, the other solution: exactly what a goto does when the destination's pier side
        // differs from the current one, so it shares the goto's refinement state and its command-time
        // choice of solution (see _gotoPointingState).
        var ra = await GetRightAscensionAsync(cancellationToken);
        var dec = await GetDeclinationAsync(cancellationToken);
        await FirstGotoPassAsync(ra, dec, pointingState, order);
    }

    public ValueTask<PointingState> DestinationSideOfPierAsync(double ra, double dec, CancellationToken cancellationToken)
    {
        // Alt-az has no pier side; returning Unknown also makes BeginSlewToTargetAsync refuse the
        // (equatorial) slew for an alt-az mount instead of pointing it wrong.
        if (_alignmentMode == AlignmentMode.AltAz)
        {
            return ValueTask.FromResult(PointingState.Unknown);
        }

        // Determine pier side based on hour angle
        var transform = new Transform(TimeProvider);
        transform.RefreshDateTimeFromTimeProvider();
        transform.SiteLongitude = double.IsNaN(_siteLongitude) ? 0.0 : _siteLongitude;
        var ha = CoordinateUtils.ConditionHA(transform.LocalSiderealTime - ra);
        // The counterweight-down solution: west of the meridian is the straight one in the north, and the through-the-pole
        // one in the south, where the RA axis reads the other way round (GSS AxesMountToApp, see StepsToRa).
        var west = ha >= 0;
        return ValueTask.FromResult(west != IsSouthernHemisphere ? PointingState.Normal : PointingState.ThroughThePole);
    }

    #endregion

    #region Site

    public ValueTask<double> GetSiteLatitudeAsync(CancellationToken cancellationToken)
        => ValueTask.FromResult(_siteLatitude);

    public ValueTask SetSiteLatitudeAsync(double latitude, CancellationToken cancellationToken)
    {
        _siteLatitude = latitude;
        return ValueTask.CompletedTask;
    }

    public ValueTask<double> GetSiteLongitudeAsync(CancellationToken cancellationToken)
        => ValueTask.FromResult(_siteLongitude);

    public ValueTask SetSiteLongitudeAsync(double longitude, CancellationToken cancellationToken)
    {
        _siteLongitude = longitude;
        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// At home: the encoders at their power-on zero, which IS home (counterweight down, the scope at the pole). Nothing syncs
    /// it to a sky position: <see cref="StepsToRa"/> and <see cref="StepsToDec"/> already read zero as HA 6 h and the pole
    /// of the site's hemisphere. A "parked at the pole" sync to (LST, +-90) used to run on connect and on every site set,
    /// and it declared HA 0 h where the axis stands at HA 6 h: it wrote the RA encoder a quarter turn off, so every goto
    /// after it turned 90 degrees too far (2026-10-31: an AZ-GTi in Melbourne, sent 1.1 h east of the meridian, turned 164
    /// degrees of RA for 74 and finished counterweight-up). With nothing written, a site that changes hemisphere needs no
    /// re-home either: zero reads as the new hemisphere's pole. "At zero" is within <see cref="HomeToleranceArcsec"/>, never
    /// exactly zero: a board's goto can stop a step short and will not make a one-step goto, so an AZ-GTi sent home stood
    /// one Dec step (0.6") off it, failed all three of <see cref="FindHomeAsync"/>'s passes, and read as away from home.
    /// </summary>
    private bool IsAtHome => IsNearZero(_posRa, _cprRa) && IsNearZero(_posDec, _cprDec);

    /// <summary>How far from encoder zero an axis may stand and still be at home: far below anything an eye or a frame sees.</summary>
    internal const double HomeToleranceArcsec = 10.0;

    private static bool IsNearZero(int steps, uint cpr)
        => cpr > 0 ? Math.Abs((double)steps / cpr * 1_296_000.0) <= HomeToleranceArcsec : steps == 0;

    public ValueTask<double> GetSiteElevationAsync(CancellationToken cancellationToken)
        => ValueTask.FromResult(double.IsNaN(_siteElevation) ? 0.0 : _siteElevation);

    public ValueTask SetSiteElevationAsync(double elevation, CancellationToken cancellationToken)
    {
        _siteElevation = elevation;
        return ValueTask.CompletedTask;
    }

    #endregion

    #region Time

    public bool TimeIsSetByUs => true;

    public ValueTask<DateTime?> TryGetUTCDateFromMountAsync(CancellationToken cancellationToken)
        => ValueTask.FromResult<DateTime?>(TimeProvider.GetUtcNow().UtcDateTime);

    public ValueTask SetUTCDateAsync(DateTime dateTime, CancellationToken cancellationToken)
        => ValueTask.CompletedTask;

    #endregion

    #region Park

    public ValueTask<bool> AtHomeAsync(CancellationToken cancellationToken)
        => ValueTask.FromResult(IsAtHome && Volatile.Read(ref _positionLoss) is null);

    /// <inheritdoc/>
    /// <remarks>
    /// Of a mount on its way to its park this looks whether it is there, since whoever waits for a park may ask nothing else. A parked one has its encoders read, since its
    /// handset, say, can have moved it from there, and whoever asks this may ask nothing else either.
    /// </remarks>
    public async ValueTask<bool> AtParkAsync(CancellationToken cancellationToken)
    {
        if (_park is ParkProgress.OnItsWay)
        {
            await IsSlewingAsync(cancellationToken);
        }
        if (_park is not ParkProgress.Parked)
        {
            return false;
        }
        if (Connected)
        {
            await ReadPositionsAsync(cancellationToken);
        }
        return IsAtHome;
    }

    public async ValueTask ParkAsync(CancellationToken cancellationToken)
    {
        using var turn = QueueStart(); // until both gotos are out: a poll before that would take the axes for having arrived
        var order = GotoOrder("A park", turn.Number, cancellationToken);
        await EnsurePositionKnownAsync("Parking", cancellationToken);
        await WaitForTurnAsync(turn, cancellationToken);
        var park = order.BeginsWith(() =>
        {
            // Parking targets a fixed ENCODER position, not a sky position -- it disarms any
            // pending iterative-goto refinement or it would chase the old sky target after
            // the park slew stops.
            TakeBothAxes(order);
            // One that fails does not leave an earlier park's answer standing.
            _slewsToPark = 0;
            _park = ParkProgress.OnItsWay;
        });
        try
        {
            await GoOnToParkAsync(isSetOut: true, park);
        }
        catch when (park.HasBegun)
        {
            // As a goto that failed. At a safety limit the mount is said to have been stopped then, and one axis would go home alone, over a way that nobody has looked at.
            await StopFailedSlewAsync(park);
            throw;
        }
    }

    /// <summary>
    /// Slews what is left of the way to the park. Only a mount that stands there is parked, so both axes are stopped first: a board may track on from the end of a goto (#638).
    /// By the next poll it would have left again, so a short way is waited for here. One that is longer, since something stopped an axis half way, is left to later polls.
    /// </summary>
    /// <param name="isSetOut">The park has just been asked for: a command that the board does not take throws, and nothing is waited for.</param>
    private async ValueTask GoOnToParkAsync(bool isSetOut, Order order)
    {
        while (true)
        {
            // Before the stop: what aborted this park or took its place has the mount now. One that has just been asked for is on its way with its first command.
            if (!isSetOut && _park is not ParkProgress.OnItsWay)
            {
                return;
            }
            if (await StandsAtHomeAsync(order))
            {
                Interlocked.CompareExchange(ref _park, ParkProgress.Parked, ParkProgress.OnItsWay);
                return;
            }
            if (_park is not ParkProgress.OnItsWay || (!isSetOut && IsWaitedFor()))
            {
                return; // aborted, or replaced by another move, meanwhile. Or whoever waits has the mount first, and the next poll goes on where that leaves it on its way
            }
            if (_slewsToPark == MaxSlewsHome)
            {
                EndParkOnItsWay();
                Logger.LogWarning("{Mount} did not get to its park position: its encoders read {Ra} and {Dec} steps from it after {Slews} slews", Name, _posRa, _posDec, MaxSlewsHome);
                return;
            }
            _slewsToPark++;
            await SlewHomeAsync(mustBeTaken: isSetOut, order);
            if (isSetOut || !await SlewHomeEndsWithinAsync(SlewStartGrace, order.CancellationToken))
            {
                return;
            }
        }
    }

    /// <summary>The mount is not parked any more, which it is told nothing of. One that is on its way to its park stops: it would slew on with nobody who knows of it.</summary>
    public async ValueTask UnparkAsync(CancellationToken cancellationToken)
    {
        using var turn = QueueStart();
        await WaitForTurnAsync(turn, cancellationToken);
        if (_park is not ParkProgress.OnItsWay)
        {
            NoteDown(cancellationToken, LeavePark);
            return;
        }
        try
        {
            await EndSlewAsync(GotoOrder("Unparking", turn.Number, cancellationToken));
        }
        catch (OrderEndedException)
        {
            // An abort has stopped it, or something newer has the mount.
        }
    }

    /// <summary>
    /// Home is the power-on position, encoder zero (counterweight down, at the pole): a Synta board has no home sensor, so it
    /// is where the mount stood when it was switched on, and the slew there is the park's own. Equatorial only, where home is
    /// that position; alt-az has none to go to.
    /// </summary>
    public bool CanFindHome => _alignmentMode != AlignmentMode.AltAz;

    /// <summary>The longest <see cref="FindHomeAsync"/> waits for one slew home: half a turn at the slowest board's goto rate.</summary>
    private static readonly TimeSpan HomeSlewTimeout = TimeSpan.FromMinutes(5);

    /// <summary>
    /// How often a mount is slewed home, or to its park, before it is said not to get there. A board that resumes tracking after a goto (#638) has moved RA off zero
    /// by the time it answers, so a second, short slew is the rule there.
    /// </summary>
    private const int MaxSlewsHome = 3;

    /// <summary>
    /// Slews both axes to encoder zero and returns once the encoders read it, with both axes stopped. A board that resumes
    /// tracking after a goto (#638) has moved RA off zero by the time it answers, so each pass stops the axes and reads them
    /// again, and slews what is left; three passes, and a mount still not home is said to be.
    /// </summary>
    public async ValueTask FindHomeAsync(CancellationToken cancellationToken)
    {
        EnsureEquatorialAlignment("Going home");
        var turn = QueueStart();
        var order = GotoOrder("Going home", turn.Number, cancellationToken);
        try
        {
            await EnsurePositionKnownAsync("Going home", cancellationToken);
            for (var slews = 0; ; slews++)
            {
                await WaitForTurnAsync(turn, cancellationToken);
                var pass = order.BeginsWith(() =>
                {
                    // Home is an ENCODER position, not a sky one: it disarms any pending iterative-goto refinement, as the park does. It ends a park on its way, and not one that is
                    // done, which is at the same place.
                    TakeBothAxes(order);
                    Volatile.Write(ref _goingHome, order.Number);
                });
                if (await StandsAtHomeAsync(pass))
                {
                    await EnsurePositionKnownAsync("Going home", cancellationToken); // it reads home, too, where its power went on the way
                    return;
                }
                if (slews == MaxSlewsHome)
                {
                    throw new InvalidOperationException(
                        $"{Name} did not reach home: its encoders read {_posRa} and {_posDec} steps from it after {MaxSlewsHome} slews");
                }
                await SlewHomeAsync(mustBeTaken: false, pass);
                // It is out, and may be on its way for minutes. What is left after that waits for its turn again, and so does the end of one that fails.
                turn.Dispose();
                try
                {
                    if (!await SlewHomeEndsWithinAsync(HomeSlewTimeout, cancellationToken))
                    {
                        throw new TimeoutException($"{Name} was still slewing home after {HomeSlewTimeout.TotalMinutes:0} minutes");
                    }
                }
                finally
                {
                    turn = QueueStart();
                }
            }
        }
        catch when (Volatile.Read(ref _goingHome) == order.Number)
        {
            // It has begun, and failed, or its caller has given up on it: nobody would know any more of a mount that slews. Something newer that is setting out goes first, and ends it as
            // well. A stop beside that could come late, and be for an axis which is that one's by then.
            await WaitForTurnAsync(turn, CancellationToken.None);
            await StopFailedSlewAsync(order);
            throw;
        }
        finally
        {
            Interlocked.CompareExchange(ref _goingHome, 0, order.Number); // unless something newer goes home
            turn.Dispose();
        }
    }

    /// <summary>Stops both axes and reads whether they stand at home, which is written down then.</summary>
    private async ValueTask<bool> StandsAtHomeAsync(Order order)
    {
        var cancellationToken = order.CancellationToken;
        // Stop both axes (tracking may be running) before the home goto; the goto's
        // :G is rejected with !2 on a moving motor.
        await StopAxisAndWaitAsync('1', order);
        await StopAxisAndWaitAsync('2', order);
        // The goto is relative, so counted from where the axes stand now: a park that is given again after one that got half way
        // would otherwise go past home by as far as the first one moved.
        await ReadPositionsAsync(cancellationToken);
        if (!IsAtHome)
        {
            return false;
        }
        // Both axes were just stop-waited: still, whatever a poller last raised.
        _isSlewingRa = false;
        _isSlewingDec = false;
        await RememberPositionAsync(moving: false, force: true, cancellationToken);
        return true;
    }

    /// <summary>Sends both axes to home (0x800000 = step 0) from where <see cref="StandsAtHomeAsync"/> has just read them.</summary>
    private async ValueTask SlewHomeAsync(bool mustBeTaken, Order order)
    {
        // The progress flag goes up before the first write, as a goto's does.
        Volatile.Write(ref _slewCommandedAtTicks, TimeProvider.GetTimestamp());
        await SlewAxisToAsync('1', _posRa, 0, mustBeTaken, order);
        await SlewAxisToAsync('2', _posDec, 0, mustBeTaken, order);
    }

    /// <summary>
    /// Waits up to <paramref name="limit"/> until neither axis is slewing (running and not tracking). A board that does not say at once that it runs has not arrived for that
    /// (<see cref="SlewStartGrace"/>), but where the encoders read home.
    /// </summary>
    private async ValueTask<bool> SlewHomeEndsWithinAsync(TimeSpan limit, CancellationToken cancellationToken)
    {
        var poll = TimeSpan.FromMilliseconds(250);
        var hasRun = false;
        for (var waited = poll; waited <= limit; waited += poll)
        {
            await TimeProvider.SleepAsync(poll, cancellationToken);
            var ra = await QueryAxisStatusAsync('1', cancellationToken);
            var dec = await QueryAxisStatusAsync('2', cancellationToken);
            if ((ra.IsRunning && !ra.IsTracking) || (dec.IsRunning && !dec.IsTracking))
            {
                hasRun = true;
                continue;
            }
            // The flags a poller's IsSlewingAsync raised during this slew: left up, the next position read would write the
            // mount down as moving where it stands still (#1954).
            _isSlewingRa = false;
            _isSlewingDec = false;
            if (!hasRun)
            {
                await ReadPositionsAsync(cancellationToken);
            }
            if (hasRun || IsAtHome || waited >= SlewStartGrace)
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>Reads both encoders into the cached positions, which stay as they were where the mount is not connected (<see cref="ReadStepsAsync"/>).</summary>
    private async ValueTask ReadPositionsAsync(CancellationToken cancellationToken)
    {
        _posRa = await ReadStepsAsync('1', cancellationToken) ?? _posRa;
        _posDec = await ReadStepsAsync('2', cancellationToken) ?? _posDec;
    }

    #endregion

    #region Position lost (#1954)

    /// <summary>
    /// Writes the cached encoder positions down as this mount's last known position (<see cref="MountPositionMemory"/>), paced:
    /// at once when <paramref name="force"/>d or when the mount went from moving to still or back, else no more often than
    /// <see cref="RememberMovingInterval"/> while moving and <see cref="RememberStillInterval"/> while still or tracking. Never
    /// while the position is lost, which would overwrite the one position worth restoring with the home the encoders read.
    /// Best effort: a write that fails is logged and the move goes on.
    /// </summary>
    private async ValueTask RememberPositionAsync(bool moving, bool force, CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _positionLoss) is not null || _cprRa == 0 || _cprDec == 0)
        {
            return;
        }
        var last = _remembered;
        // Both encoders at exactly home where the mount last knew itself away from it is how a power loss while connected
        // looks: ask the board at once, never after the pacing below.
        force |= last is not null && _posRa == 0 && _posDec == 0 && !(IsNearZero(last.RaSteps, _cprRa) && IsNearZero(last.DecSteps, _cprDec));
        if (!force && last is not null)
        {
            if (last.RaSteps == _posRa && last.DecSteps == _posDec && last.Moving == moving)
            {
                return;
            }
            var interval = moving ? RememberMovingInterval : RememberStillInterval;
            if (last.Moving == moving && TimeProvider.GetElapsedTime(_rememberedAtTicks) < interval)
            {
                return;
            }
        }

        try
        {
            // A board that lost power while connected answers again reading home with its axes not initialised: writing that
            // down would replace the one position worth restoring. It lost its position, from the last one written down.
            if (!await AxesInitialisedAsync(cancellationToken))
            {
                await LostPowerWhileConnectedAsync(cancellationToken);
                return;
            }

            var position = new MountLastKnownPosition(_posRa, _posDec, _cprRa, _cprDec, moving, TimeProvider.GetUtcNow());
            _remembered = position;
            _rememberedAtTicks = TimeProvider.GetTimestamp();
            await MountPositionMemory.RememberAsync(External, _device.DeviceId, position, cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            Logger.LogWarning(ex, "{Mount}: could not write down its last known position", Name);
        }
    }

    /// <summary>The position this mount last knew, from before this connect; a fake board overrides it (see there).</summary>
    protected virtual Task<MountLastKnownPosition?> RecallLastKnownPositionAsync(CancellationToken cancellationToken)
        => MountPositionMemory.TryRecallAsync(External, _device.DeviceId, Logger, cancellationToken);

    /// <summary>
    /// Whether a board just connected to lost its position: it reads home (an axis not initialised, which only a power-on
    /// leaves, or both encoders at exactly 0) while the mount last knew itself away from home. A first connect with nothing
    /// remembered, a mount remembered at home, or one remembered in another gear (counts per revolution) is the normal case.
    /// </summary>
    internal static MountPositionLoss? DetectPositionLoss(MountLastKnownPosition? lastKnown, bool axesInitialised, int raSteps, int decSteps, uint cprRa, uint cprDec)
    {
        if (lastKnown is null || lastKnown.CprRa != cprRa || lastKnown.CprDec != cprDec
            || IsNearZero(lastKnown.RaSteps, cprRa) && IsNearZero(lastKnown.DecSteps, cprDec))
        {
            return null;
        }
        var readsHome = !axesInitialised || raSteps == 0 && decSteps == 0;
        return readsHome ? new MountPositionLoss(lastKnown) : null;
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Both axes are stopped first: a board refuses <c>:E</c> on a running axis, and tracking would have turned RA away from
    /// the steps being written. <see cref="MountPositionRestore.LastKnown"/> writes the last known steps back with <c>:E1</c> /
    /// <c>:E2</c> and reads them again; <see cref="MountPositionRestore.AtHome"/> keeps the encoders' home. Either way the
    /// encoders must then read what was asked, or the position stays lost and this throws.
    /// </remarks>
    public async ValueTask RestorePositionAsync(MountPositionRestore how, CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _positionLoss) is not { } loss)
        {
            throw new InvalidOperationException($"{Name} has not lost its position");
        }

        var (raSteps, decSteps) = how switch
        {
            MountPositionRestore.LastKnown => (loss.LastKnown.RaSteps, loss.LastKnown.DecSteps),
            MountPositionRestore.AtHome => (0, 0),
            _ => throw new ArgumentOutOfRangeException(nameof(how), how, null),
        };
        await WriteLostPositionAsync(raSteps, decSteps, cancellationToken);

        Interlocked.Exchange(ref _positionLoss, null);
        Logger.LogWarning("{Mount}: position restored ({How}): {Ra} and {Dec} steps from home", Name, how, raSteps, decSteps);
        await RememberPositionAsync(moving: false, force: true, cancellationToken);
    }

    /// <summary>
    /// Writes a position into a board that lost its own: both axes stopped and initialised, the steps written and read back.
    /// Throws where the board did not take them or is still not initialised, so the position stays lost and the caller hears it.
    /// </summary>
    private async ValueTask WriteLostPositionAsync(int raSteps, int decSteps, Order order)
    {
        var cancellationToken = order.CancellationToken;
        await StopAxisAndWaitAsync('1', order);
        await StopAxisAndWaitAsync('2', order);
        // A board that lost power while connected was never initialised again (only a connect does that): as a connect does.
        if (!await InitialiseAxisAsync('1', cancellationToken) || !await InitialiseAxisAsync('2', cancellationToken))
        {
            throw new InvalidOperationException($"{Name} did not initialise its axes, so it cannot take a position");
        }
        await SendCommandVerifiedAsync('E', '1', SkywatcherProtocol.EncodePosition(raSteps), cancellationToken);
        await SendCommandVerifiedAsync('E', '2', SkywatcherProtocol.EncodePosition(decSteps), cancellationToken);
        await ReadPositionsAsync(cancellationToken);
        if (_posRa != raSteps || _posDec != decSteps)
        {
            throw new InvalidOperationException(
                $"{Name} did not take the position: its encoders read {_posRa} and {_posDec} steps where {raSteps} and {decSteps} were written");
        }
    }

    #endregion

    #region Camera Snap

    public async ValueTask CameraSnapAsync(CameraSnapSettings settings, CancellationToken cancellationToken)
    {
        try
        {
            // Aux port on
            await SendCommandVerifiedAsync('O', '1', "1", cancellationToken);
            _snapActive = true;

            // Wait for shutter duration
            await TimeProvider.SleepAsync(settings.ShutterTime, cancellationToken);
        }
        finally
        {
            // Aux port off, whatever ended the exposure, a cancel included: nothing else closes the shutter.
            await SendCommandVerifiedAsync('O', '1', "0", CancellationToken.None);
            _snapActive = false;
        }
    }

    public ValueTask<CameraSnapSettings?> GetCameraSnapSettingsAsync(CancellationToken cancellationToken)
        => ValueTask.FromResult<CameraSnapSettings?>(null); // Snap port has no settings readback

    #endregion

    #region Driver Info

    public override string? DriverInfo => _firmwareInfo.VersionString is { Length: > 0 }
        ? $"Skywatcher {_firmwareInfo.MountModel.DisplayName} (FW {_firmwareInfo.VersionString})"
        : "Skywatcher Mount";

    public override string? Description => "Skywatcher Motor Controller mount";

    #endregion

    #region Connection

    protected override async Task<(bool Success, int ConnectionId, SkywatcherDeviceInfo DeviceInfo)> DoConnectDeviceAsync(CancellationToken cancellationToken)
    {
        ISerialConnection? serialDevice;
        try
        {
            if (await _device.ConnectSerialDeviceAsync(External, Logger, TimeProvider, encoding: _encoding, cancellationToken: cancellationToken) is { IsOpen: true } openedConnection)
            {
                serialDevice = openedConnection;
            }
            else
            {
                serialDevice = null;
            }
        }
        catch (Exception ex) when (ex is not SerialPortTakenException)
        {
            serialDevice = null;
            Logger.LogError(ex, "Error when connecting to serial port {DeviceUri}", _device.DeviceUri);
        }

        if (serialDevice is not null)
        {
            _repliesOwed = 0;
            return (true, CONNECTION_ID_EXCLUSIVE, new SkywatcherDeviceInfo(serialDevice));
        }
        else
        {
            return (false, CONNECTION_ID_UNKNOWN, default(SkywatcherDeviceInfo));
        }
    }

    /// <summary>
    /// What the board says of itself, as the hex digits of its reply, or null where it answers that it does not know the question. No valid answer is an
    /// <see cref="IOException"/>, never a default (docs/architecture/driver-resilience.md).
    /// </summary>
    private async ValueTask<string?> AskAtConnectAsync(char cmd, char axis, int digits, CancellationToken cancellationToken)
    {
        var reply = await SendAndReceiveAsync(cmd, axis, null, cancellationToken);
        if (SkywatcherProtocol.TryParseResponse(reply, out var data) && data.Length >= digits)
        {
            return data;
        }
        return reply is ['!', ..] ? null : throw new IOException($"Skywatcher :{cmd}{axis} got no valid reply ({reply ?? "none"})");
    }

    /// <summary>A number without which the mount cannot be driven.</summary>
    private async ValueTask<uint> AskForNumberAsync(char cmd, char axis, string what, CancellationToken cancellationToken)
        => await AskAtConnectAsync(cmd, axis, digits: 6, cancellationToken) is { } data && SkywatcherProtocol.DecodeUInt24(data.AsSpan(0, 6)) is var number and not 0
            ? number
            : throw new InvalidOperationException($"{Name} does not say its {what} (:{cmd}{axis})");

    /// <summary>The steps of a worm turn, for periodic error correction, or 0 where the board does not say them: the mount is driven without, so that fails no connect.</summary>
    private async ValueTask<uint> AskForWormPeriodAsync(char axis, CancellationToken cancellationToken)
    {
        try
        {
            return await AskAtConnectAsync('s', axis, digits: 6, cancellationToken) is { } data ? SkywatcherProtocol.DecodeUInt24(data.AsSpan(0, 6)) : 0;
        }
        catch (IOException ex) when (!TransportIsLost)
        {
            Logger.LogWarning(ex, "{Mount} does not say how many steps its worm turns take on axis {Axis}, so its periodic error cannot be learned", Name, axis);
            return 0;
        }
    }

    /// <remarks>
    /// A connect is all or nothing (#806). It asks the board some twenty questions, and a lost <c>:a1</c> or <c>:b1</c> used to leave a mount connected that would neither
    /// slew nor track.
    /// </remarks>
    protected override async ValueTask<bool> InitDeviceAsync(CancellationToken cancellationToken)
    {
        try
        {
            // Query firmware from RA axis
            if (await AskAtConnectAsync('e', '1', digits: 6, cancellationToken) is not { } fwData || !SkywatcherProtocol.TryParseFirmwareResponse(fwData, out _firmwareInfo))
            {
                throw new InvalidOperationException($"{Name} does not say its firmware (:e1)");
            }

            _supportsAdvancedCommands = SkywatcherProtocol.SupportsAdvancedCommands(
                _firmwareInfo.IntVersion, _firmwareInfo.MountModel);

            // Query capabilities. Only logged, so nothing hangs on the answer.
            var capResponse = await SendAndReceiveAsync('q', '1', "010000", cancellationToken);
            if (SkywatcherProtocol.TryParseResponse(capResponse, out var capData) && capData.Length >= 6)
            {
                _capabilities = SkywatcherProtocol.ParseCapabilities(capData);
            }

            Logger.LogInformation("Skywatcher {Model} firmware {Version}, advanced command set {Advanced}, capabilities {Capabilities} ({Raw})",
                _firmwareInfo.MountModel, _firmwareInfo.VersionString, _supportsAdvancedCommands, _capabilities, capResponse ?? "<none>");

            // Query counts per revolution
            _cprRa = SkywatcherProtocol.OverrideGearRatio(await AskForNumberAsync('a', '1', "steps per turn in RA", cancellationToken), _firmwareInfo.MountModel);
            _cprDec = await AskForNumberAsync('a', '2', "steps per turn in Dec", cancellationToken);

            // Query timer frequency
            _tmrFreq = await AskForNumberAsync('b', '1', "timer frequency", cancellationToken);

            // Query steps per worm revolution (PE period) via :s command
            _wormPeriodRa = await AskForWormPeriodAsync('1', cancellationToken);
            _wormPeriodDec = await AskForWormPeriodAsync('2', cancellationToken);

            // Query high-speed ratio. 16, 32 or 64: taken for 16 where it is not, a fast move runs at two or four times its rate.
            if (await AskAtConnectAsync('g', '1', digits: 2, cancellationToken) is { } ratioData
                && byte.TryParse(ratioData.AsSpan(0, 2), System.Globalization.NumberStyles.HexNumber,
                    System.Globalization.CultureInfo.InvariantCulture, out var ratio))
            {
                _highSpeedRatio = ratio;
            }

            // A connect moves no mount: the goto that was under way when the connection went is not gone on with, and whoever sent it
            // sends it again. This can be the next evening, with the target somewhere else, and after a power loss it would be counted
            // from a false home. Before the axes are stopped, or a poll takes that for a goto that ended short of its target. The same
            // goes for a park.
            lock (_orders)
            {
                EndWhatIsUnderWay();
            }

            // A reconnect can find a goto still running: stop it before the positions are read, so they are not read off a
            // moving mount and the next :G is not refused with !2. Only a GOTO: a tracking or constant-speed axis keeps
            // running, so a reconnect mid-run keeps tracking (#1955, the owner's choice; GSServer's AxesStopValidate stops both).
            await StopGotoOnConnectAsync('1', cancellationToken);
            await StopGotoOnConnectAsync('2', cancellationToken);

            // Query current positions
            await ReadPositionsAsync(cancellationToken);

            // POSITION LOST (#1954): read the init bits BEFORE initialising, since :F sets them. A board that comes back from a
            // power loss reads home wherever the mount stands; it still connects, but refuses every move until the operator
            // restores the position (RestorePositionAsync, or a sync to a plate solve). GSServer's MountLostPower, as an alert.
            var ra = await QueryAxisStatusAsync('1', cancellationToken);
            var axesInitialised = ra.IsInitDone && (await QueryAxisStatusAsync('2', cancellationToken)).IsInitDone;
            if (!ra.IsRunning)
            {
                // A move that was under way as the connection went is over, with the power for one. One that goes on is still to be let go of.
                lock (_orders)
                {
                    EndRaMove();
                }
            }
            var lastKnown = await RecallLastKnownPositionAsync(cancellationToken);
            _remembered = null;
            Volatile.Write(ref _positionLoss, DetectPositionLoss(lastKnown, axesInitialised, _posRa, _posDec, _cprRa, _cprDec)
                ?? (_isLossFromUnfinishedConnect ? Volatile.Read(ref _positionLoss) : null));
            _isLossFromUnfinishedConnect = true;
            if (_positionLoss is { } loss)
            {
                _park = ParkProgress.NotParked;
                Logger.LogError("{Mount}: {Loss} The encoders read {Ra} and {Dec} steps (axes initialised: {Initialised}); it last knew {LastRa} and {LastDec}.",
                    Name, loss.Describe(Name), _posRa, _posDec, axesInitialised, loss.LastKnown.RaSteps, loss.LastKnown.DecSteps);
            }

            // Initialise each axis whose init bit is clear, one axis at a time, as GSServer's InitializeAxes does: a real
            // AZ-GTi (firmware 3.40) answers :F3 with !0, so addressing both axes left them uninitialised (#1953).
            await InitialiseAxisAsync('1', cancellationToken);
            await InitialiseAxisAsync('2', cancellationToken);

            // Set ST-4 autoguide port speed to match our guide rate
            await SetAutoguidePortSpeedAsync('1', cancellationToken);
            await SetAutoguidePortSpeedAsync('2', cancellationToken);

            // Read site coordinates from URI
            await GetSiteLatitudeAsync(cancellationToken);
            await GetSiteLongitudeAsync(cancellationToken);

            await RememberPositionAsync(moving: false, force: true, cancellationToken);
            _isLossFromUnfinishedConnect = false;
            return true;
        }
        catch (Exception ex)
        {
            // Thrown on, so that whoever connects is told why.
            Logger.LogError(ex, "Failed to initialize Skywatcher mount");
            throw;
        }
    }

    protected override async Task<bool> DoDisconnectDeviceAsync(int connectionId, CancellationToken cancellationToken)
    {
        if (connectionId != CONNECTION_ID_EXCLUSIVE || _deviceInfo.SerialDevice is not { } port)
        {
            return false;
        }

        if (port.CanExchange)
        {
            // Where it stands as the link goes: the last thing a crash or a power loss after this would need.
            try
            {
                await ReadPositionsAsync(cancellationToken);
                await RememberPositionAsync(_isSlewingRa || _isSlewingDec, force: true, cancellationToken);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                Logger.LogWarning(ex, "{Mount}: could not read its position as it disconnected", Name);
            }
        }
        return await port.CloseAfterExchangeAsync(cancellationToken);
    }

    /// <inheritdoc/>
    protected override bool TransportIsLost => _deviceInfo.SerialDevice is not { CanExchange: true };

    #endregion

    #region Serial Protocol Helpers

    private async ValueTask<string?> SendAndReceiveAsync(char cmd, char axis, string? data, CancellationToken cancellationToken)
    {
        for (var attempt = 1; _deviceInfo.SerialDevice is { IsOpen: true } port; attempt++)
        {
            using (await port.WaitAsync(cancellationToken))
            {
                var (_, reply) = await ExchangeAsync(port, cmd, axis, data, attempt, cancellationToken);
                if (reply is "=")
                {
                    _repliesOwed++; // what a command before it was answered: a question is answered with data, and that is still to come
                }
                else if (reply is not null)
                {
                    return reply;
                }
            }

            ThrowIfConnectionLost();
            if (attempt == ExchangeAttempts)
            {
                return null;
            }
            Logger.LogWarning("Skywatcher question :{Cmd}{Axis} was not answered on attempt {Attempt} of {Attempts}", cmd, axis, attempt, ExchangeAttempts);
        }

        ThrowIfConnectionLost();
        return null;
    }

    /// <summary>
    /// One command round-trip, classified. A board that took the command answers <c>=</c>; one that
    /// refused answers <c>!X</c> (e.g. <c>!2</c> = motor not stopped, <c>!0</c> = unknown command);
    /// a board that says nothing at all leaves <see cref="Response"/> null, which is a read TIMEOUT
    /// and a different fact from a refusal -- the line may simply be desynced.
    /// </summary>
    private readonly record struct SkywatcherAck(string? Response)
    {
        public bool Accepted => Response is { Length: > 0 } && Response[0] == '=';
    }

    /// <summary>
    /// Attempts an exchange gets before the driver gives up on it, a question that is not answered as well as a
    /// command that is not taken. Three, with no
    /// artificial delay between them: the two failure modes are a firmware refusal (instant, and a
    /// re-send is the whole remedy) and a read timeout (which has already spent the port's timeout
    /// waiting). This runs inside a pulse's <c>finally</c>, on the guide hot path, so the budget is
    /// deliberately small -- but any of it beats leaving an axis running.
    /// </summary>
    private const int ExchangeAttempts = 3;

    /// <summary>
    /// How long the board has for its reply to the first try. It answers as soon as it has processed a command, some 20 ms over a cable and more over WiFi or through a
    /// forwarder. Short, since an axis runs on until a lost stop is noticed: 1.7 degrees at the fastest, and a guide pulse 4 arcsec at half of sidereal. INDI waits 200 ms,
    /// ten times, and GSServer 1 s, eleven times.
    /// </summary>
    internal static readonly TimeSpan FirstTryReplyTimeout = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// How long it has at each try after the first: a line that is slow and not lossy, or a forwarder that waits a second for the mount, needs more. All three tries take no
    /// longer than one did under <see cref="ISerialConnection.DefaultReplyTimeout"/>, so a stop on a dead line is given up on no later than before.
    /// </summary>
    internal static readonly TimeSpan BoardReplyTimeout = TimeSpan.FromSeconds(2);

    // The command that went out last, and how many replies may still come: to one that was given up on, or whose wait was cancelled. Read and written under the port's lock.
    private (char Cmd, char Axis, string? Data) _lastSent;
    private int _repliesOwed;

    /// <summary>
    /// One exchange, under the port's lock: writes a command, and reads its reply, or null where none comes in its time.
    /// </summary>
    /// <remarks>
    /// Where the reply to another command is still owed, that is sorted out first (<see cref="GetInStepAsync"/>). The same command once more waits for nothing: an axis may
    /// run until it is taken, and the reply to the try before is as good as its own.
    /// </remarks>
    /// <returns>Whether it could be written, and the reply.</returns>
    private async ValueTask<(bool IsWritten, string? Reply)> ExchangeAsync(
        ISerialConnection port, char cmd, char axis, string? data, int attempt, CancellationToken cancellationToken)
    {
        var command = (cmd, axis, data);
        if (_repliesOwed > 0 && command != _lastSent)
        {
            var owedTo = _lastSent.Cmd;
            if (cmd is 'K' or 'L')
            {
                // No axis runs on for the sake of the replies: a stop goes out at once. Whether what comes then is the answer to it nobody can tell, so it goes out again below.
                await WriteAndReadAsync(port, command, FirstTryReplyTimeout, cancellationToken);
            }
            await GetInStepAsync(port, owedTo);
        }
        return await WriteAndReadAsync(port, command, attempt == 1 ? FirstTryReplyTimeout : BoardReplyTimeout, cancellationToken);
    }

    /// <summary>
    /// Has the next reply answer the next command again. Nothing in a reply names the command it answers, so a late one was taken for the answer to the next, and every reply
    /// after it was one behind: where RA stands was read as where Dec does. The board is asked for its high-speed ratio, the one thing it answers with two digits, and what
    /// comes before that is thrown away. No time has to be guessed for it, as for GSServer's wait until nothing has come for 100 ms.
    /// </summary>
    /// <remarks>Not cancelled half way, or the next one would take the answer to this one for its own. It takes no longer than an answer does, or <see cref="BoardReplyTimeout"/>.</remarks>
    /// <param name="owedTo">What the replies that are owed answer. Those to the ratio itself, which a connect asks for, are told from the three digits of an axis' status.</param>
    private async ValueTask GetInStepAsync(ISerialConnection port, char owedTo)
    {
        var (question, length) = owedTo is 'g' ? ('f', "=000".Length) : ('g', "=00".Length);
        var (_, reply) = await WriteAndReadAsync(port, (question, '1', null), BoardReplyTimeout, CancellationToken.None);
        while (reply is not null && !(reply.StartsWith('=') && reply.Length == length) && _repliesOwed > 0)
        {
            reply = await ReadReplyAsync(port, CancellationToken.None);
        }
        _repliesOwed = 0;
    }

    private async ValueTask<(bool IsWritten, string? Reply)> WriteAndReadAsync(
        ISerialConnection port, (char Cmd, char Axis, string? Data) command, TimeSpan patience, CancellationToken cancellationToken)
    {
        port.DiscardInBuffer();
        port.ReplyTimeout = patience;
        _lastSent = command;
        _repliesOwed++;
        if (command is { Axis: '1', Cmd: 'K' or 'L' })
        {
            Volatile.Write(ref _raToldToStopAt, TimeProvider.GetTimestamp());
        }
        return await port.TryWriteAsync(SkywatcherProtocol.BuildCommand(command.Cmd, command.Axis, command.Data), cancellationToken)
            ? (true, await ReadReplyAsync(port, cancellationToken))
            : (false, null);
    }

    /// <summary>The most that one read passes over, so that a line that never falls quiet does not hold it.</summary>
    private const int MaxNoise = 8;

    /// <summary>
    /// The next reply, or null where none comes in its time. One begins with <c>=</c> or <c>!</c>. Anything else is noise, or the rest of one that was cut short, and is passed over.
    /// </summary>
    private async ValueTask<string?> ReadReplyAsync(ISerialConnection port, CancellationToken cancellationToken)
    {
        for (var passedOver = 0; passedOver < MaxNoise; passedOver++)
        {
            var reply = await port.TryReadTerminatedAsync(CrTerminator, cancellationToken);
            if (reply is ['=' or '!', ..])
            {
                _repliesOwed--;
                return reply;
            }
            if (reply is null)
            {
                if (port.ReplyTimeout >= BoardReplyTimeout && !cancellationToken.IsCancellationRequested)
                {
                    _repliesOwed = 0; // what has not come by now does not come
                }
                return null;
            }
        }
        return null;
    }

    private async ValueTask<SkywatcherAck> SendCommandRawAsync(char cmd, char axis, string? data, int attempt, Order order)
    {
        if (_deviceInfo.SerialDevice is not { IsOpen: true } port)
        {
            ThrowIfConnectionLost();
            throw new InvalidOperationException("Serial port is not connected");
        }

        using var @lock = await port.WaitAsync(order.CancellationToken);
        lock (_orders)
        {
            order.Begin(); // now, since what ended it needs the port as well, and has not had it or has had it already
            _sentTo[axis - '1']++;
        }
        var (isWritten, reply) = await ExchangeAsync(port, cmd, axis, data, attempt, order.CancellationToken);
        if (!isWritten)
        {
            ThrowIfConnectionLost();
            throw new InvalidOperationException($"Failed to write command :{cmd}{axis}");
        }
        var ack = new SkywatcherAck(reply);
        if (ack.Accepted && cmd is 'G' or 'I' or 'J' or 'K' or 'L')
        {
            lock (_orders)
            {
                if (!order.IsForTheRateOnly)
                {
                    _goesBy[axis - '1'] = order.Number;
                }
                if (axis is '1' && cmd is not 'J')
                {
                    _raRateOf = order.Number;
                }
            }
        }
        return ack;
    }

    /// <summary>
    /// Sends a command once, and only logs one that the board did not take. For the one place that looks for itself whether it did, and sends it again
    /// (<see cref="StopAxisAndWaitAsync"/>). Everything else is <see cref="SendCommandVerifiedAsync"/>.
    /// </summary>
    private async ValueTask SendCommandOnceAsync(char cmd, char axis, string? data, Order order)
    {
        // A response beginning with '!' is a firmware error. These were once discarded silently,
        // which hid dropped commands: a rejected :G no-ops the whole G/H/M/J goto/pulse sequence
        // with no exception. Surface them so the gap is diagnosable.
        var ack = await SendCommandRawAsync(cmd, axis, data, attempt: 1, order);
        if (!ack.Accepted)
        {
            Logger.LogWarning("Skywatcher command :{Cmd}{Axis} was not acknowledged, response {Ack}",
                cmd, axis, ack.Response ?? "<none>");
        }
    }

    /// <summary>
    /// Send a command and VERIFY the board took it, retrying up to
    /// <see cref="ExchangeAttempts"/> times and throwing
    /// <see cref="SkywatcherDriverException"/> when it never does.
    /// </summary>
    /// <remarks>
    /// <para>Sending a command is not the same as it having taken effect, and the difference is
    /// invisible: an unrestored <c>:I1</c> tracks at up to 2x sidereal all night and shows up only as
    /// trailed subframes, a lost <c>:K1</c> leaves a mount turning that its safety limit takes for
    /// stopped, and a lost <c>:G1</c> has a jog run at a sixteenth of its rate. So every command goes
    /// out this way, as in GSServer and INDI; the few that do not say why
    /// (<see cref="SkywatcherDriverException"/>).</para>
    ///
    /// <para>Sending one twice is harmless, its reply lost or not: each sets something, or stops an
    /// axis. The start of a GOTO is the exception, see <see cref="StartGotoAsync"/>.</para>
    /// </remarks>
    private async ValueTask SendCommandVerifiedAsync(char cmd, char axis, string? data, Order order)
    {
        var ack = default(SkywatcherAck);
        for (var attempt = 1; attempt <= ExchangeAttempts; attempt++)
        {
            ack = await SendCommandRawAsync(cmd, axis, data, attempt, order);
            if (ack.Accepted)
            {
                if (attempt > 1)
                {
                    Logger.LogWarning("Skywatcher command :{Cmd}{Axis} took effect on attempt {Attempt} of {Attempts}",
                        cmd, axis, attempt, ExchangeAttempts);
                }
                return;
            }

            Logger.LogWarning("Skywatcher command :{Cmd}{Axis} was not acknowledged (response {Ack}) on attempt {Attempt} of {Attempts}",
                cmd, axis, ack.Response ?? "<none>", attempt, ExchangeAttempts);
        }

        throw new SkywatcherDriverException(cmd, axis, ack.Response, ExchangeAttempts);
    }

    /// <summary>
    /// Stops an axis (<c>:K</c> or <c>:L</c>), and throws where it may go on. One that the board refuses to stop is looked at: it may refuse that of an axis it has
    /// not initialised, after a power cut, and such an axis stands.
    /// </summary>
    private async ValueTask SendStopAsync(char cmd, char axis, Order order)
    {
        try
        {
            await SendCommandVerifiedAsync(cmd, axis, null, order);
        }
        catch (SkywatcherDriverException ex) when (ex.IsRefusal)
        {
            if ((await QueryAxisStatusAsync(axis, order.CancellationToken)).IsRunning)
            {
                throw;
            }
            Logger.LogInformation("Skywatcher axis {Axis} refused :{Cmd} and stands", axis, cmd);
        }
    }

    /// <summary>
    /// Sends a command that has an axis move. Where the board does not say that it took it, <paramref name="isTaken"/> looks whether it did, and only one that it did not take
    /// is sent again: whoever times the motion has to know since when it runs, and the start of a goto must not be repeated blindly (<see cref="StartGotoAsync"/>).
    /// </summary>
    /// <returns>Since when the axis moves so (<see cref="ITimeProvider.GetTimestamp"/>).</returns>
    private async ValueTask<long> SendUntilTakenAsync(
        char cmd, char axis, string? data, Func<CancellationToken, ValueTask<bool>> isTaken, Order order)
    {
        for (var attempt = 1; ; attempt++)
        {
            var sent = TimeProvider.GetTimestamp();
            var ack = await SendCommandRawAsync(cmd, axis, data, attempt, order);
            if (ack.Accepted)
            {
                return TimeProvider.GetTimestamp();
            }

            // A refusal says itself that it was not.
            var isUnderWay = ack.Response is null && await isTaken(order.CancellationToken);
            Logger.LogWarning("Skywatcher command :{Cmd}{Axis} was not acknowledged (response {Ack}) on attempt {Attempt} of {Attempts}, and was {Outcome}",
                cmd, axis, ack.Response ?? "<none>", attempt, ExchangeAttempts, isUnderWay ? "taken all the same" : "not taken");
            if (isUnderWay)
            {
                return sent;
            }
            if (attempt == ExchangeAttempts)
            {
                throw new SkywatcherDriverException(cmd, axis, ack.Response, attempt);
            }
        }
    }

    /// <summary>
    /// Starts an axis that stands, at a constant rate. Its mode and its step period are acknowledged before it starts, so it never runs at those of its last
    /// move. Where nobody can say whether it started, the axis is stopped before this throws: whoever asked takes it for standing.
    /// </summary>
    /// <returns>Since when it runs (<see cref="ITimeProvider.GetTimestamp"/>).</returns>
    private async ValueTask<long> StartAtRateAsync(char axis, SkywatcherMotionFunc func, bool forward, uint t1, Order order)
    {
        await SendCommandVerifiedAsync('G', axis, SkywatcherProtocol.EncodeMotionMode(func, forward, IsSouthernHemisphere), order);
        await SendCommandVerifiedAsync('I', axis, SkywatcherProtocol.EncodeUInt24(t1), order);
        try
        {
            return await SendUntilTakenAsync('J', axis, null, async ct => (await QueryAxisStatusAsync(axis, ct)).IsRunning, order);
        }
        catch (Exception ex) when (ex is not OrderEndedException) // which says that it was not sent, or was looked at and stands
        {
            if (!await StopWhatItStartedAsync(axis, order))
            {
                order.ThrowIfEnded();
            }
            throw;
        }
    }

    /// <summary>
    /// Sends an axis that stands at <paramref name="from"/> on by <paramref name="steps"/>. Its mode and its distance are acknowledged before it starts, so it never
    /// goes the distance of its last goto.
    /// </summary>
    /// <remarks>
    /// The start is sent again only where the axis stands where it stood. "The motor controller returns to 'Speed Mode' when the motor stops automatically", says
    /// Sky-Watcher's command set, so a second <c>:J</c> behind one whose reply was lost could find a short goto done, and would run the axis on with nothing to stop it.
    /// </remarks>
    private async ValueTask StartGotoAsync(char axis, SkywatcherMotionFunc func, bool forward, uint steps, uint breakSteps, int from, Order order)
    {
        await SendCommandVerifiedAsync('G', axis, SkywatcherProtocol.EncodeMotionMode(func, forward, IsSouthernHemisphere), order);
        await SendCommandVerifiedAsync('H', axis, SkywatcherProtocol.EncodeUInt24(steps), order); // step count
        await SendCommandVerifiedAsync('M', axis, SkywatcherProtocol.EncodeUInt24(breakSteps), order); // break-point increment
        await SendUntilTakenAsync('J', axis, null,
            async ct => (await QueryAxisStatusAsync(axis, ct)).IsRunning || await ReadStepsAsync(axis, ct) != from, order);
    }

    private record struct AxisStatus(bool IsRunning, bool IsTracking, bool IsForward, bool IsInitDone, bool IsHighSpeed = false)
    {
        /// <summary>How many commands the axis had been sent before it was asked (<see cref="_sentTo"/>).</summary>
        public long AsOf { get; init; }
    }

    /// <summary>
    /// Decelerate-stop an axis and wait until it reports FullStop. :K only STARTS a
    /// deceleration; real firmware rejects a subsequent :G with !2 (motor not stopped)
    /// until the motor has actually halted. Mirrors GSServer's wait: 25 ms status
    /// polls, the stop re-issued every 5 polls, capped at 3.5 s.
    /// </summary>
    private async ValueTask StopAxisAndWaitAsync(char axisChar, Order order)
    {
        await SendCommandOnceAsync('K', axisChar, null, order);

        var pollInterval = TimeSpan.FromMilliseconds(25);
        var waited = TimeSpan.Zero;
        var polls = 0;
        while (waited < LongestStop)
        {
            var status = await QueryAxisStatusAsync(axisChar, order.CancellationToken);
            if (!status.IsRunning)
            {
                return;
            }
            if (++polls % 5 == 0)
            {
                await SendCommandOnceAsync('K', axisChar, null, order);
            }
            await TimeProvider.SleepAsync(pollInterval, order.CancellationToken);
            waited += pollInterval;
        }
        Logger.LogWarning("Skywatcher axis {Axis} did not reach full stop within {TimeoutSeconds:F1}s", axisChar, LongestStop.TotalSeconds);
    }

    /// <summary>Stops one axis and waits for it when <c>:f</c> says it is running a GOTO; a constant-speed axis is left running.</summary>
    private async ValueTask StopGotoOnConnectAsync(char axis, CancellationToken cancellationToken)
    {
        var status = await QueryAxisStatusAsync(axis, cancellationToken);
        if (status.IsRunning && !status.IsTracking)
        {
            Logger.LogWarning("Skywatcher axis {Axis} was running a goto when connected; stopping it before reading its position", axis);
            // Nor does it stand where it was parked, if it was.
            _park = ParkProgress.NotParked;
            await StopAxisAndWaitAsync(axis, cancellationToken);
        }
    }

    /// <summary>
    /// Sends <c>:F</c> to one axis when its <c>:f</c> init bit is clear, and says what it found and did. An axis that is
    /// already initialised (the handset, the app or an earlier connect did it) is left alone.
    /// </summary>
    /// <returns>Whether the axis is initialised now, by its own word.</returns>
    private async ValueTask<bool> InitialiseAxisAsync(char axis, CancellationToken cancellationToken)
    {
        if ((await QueryAxisStatusAsync(axis, cancellationToken)).IsInitDone)
        {
            Logger.LogInformation("Skywatcher axis {Axis} is already initialised", axis);
            return true;
        }

        try
        {
            await SendCommandVerifiedAsync('F', axis, null, cancellationToken);
        }
        catch (SkywatcherDriverException ex) when (ex.IsRefusal)
        {
            Logger.LogWarning(ex, "Skywatcher axis {Axis} refused to be initialised", axis);
        }
        var initialised = (await QueryAxisStatusAsync(axis, cancellationToken)).IsInitDone;
        if (initialised)
        {
            Logger.LogInformation("Skywatcher axis {Axis} initialised", axis);
        }
        else
        {
            Logger.LogWarning("Skywatcher axis {Axis} still reports not initialised after :F{Axis}", axis, axis);
        }
        return initialised;
    }

    private async ValueTask<AxisStatus> QueryAxisStatusAsync(char axis, CancellationToken cancellationToken)
    {
        long asOf;
        lock (_orders)
        {
            asOf = _sentTo[axis - '1'];
        }
        var response = await SendAndReceiveAsync('f', axis, null, cancellationToken);
        if (SkywatcherProtocol.TryParseResponse(response, out var data) && data.Length >= 3)
        {
            // Real firmware replies 3 status nibbles (reference: GSServer GetAxisStatus):
            // nibble 0: bit0 = constant-speed mode (slew/tracking) vs GOTO, bit1 = reverse, bit2 = high speed
            // nibble 1: bit0 = running (0 = full stop)
            // nibble 2: bit0 = init done
            var n0 = SkywatcherProtocol.ParseHexNibble(data[0]);
            var n1 = SkywatcherProtocol.ParseHexNibble(data[1]);
            var n2 = SkywatcherProtocol.ParseHexNibble(data[2]);
            var isRunning = (n1 & 0x01) != 0;
            var isConstantSpeed = (n0 & 0x01) != 0; // tracking/MoveAxis rate, not a GOTO
            var isForward = (n0 & 0x02) == 0;
            var isInitDone = (n2 & 0x01) != 0;
            var isHighSpeed = (n0 & 0x04) != 0;
            if (axis is '1' && !isRunning)
            {
                Volatile.Write(ref _raToldToStopAt, 0);
            }
            return new AxisStatus(isRunning, isRunning && isConstantSpeed, isForward, isInitDone, isHighSpeed) { AsOf = asOf };
        }

        // A connected board that gives no valid status is a transient FAULT, never "stopped" (#810, #1956): the made-up
        // "stopped" ended a slew-wait mid-slew and read a tracking mount as stopped. GSServer faults the slew the same way
        // (SlewFault). The session's resilience layer retries or reconnects on the throw. Not connected keeps the neutral value.
        if (Connected || _deviceInfo.SerialDevice is { IsOpen: true })
        {
            throw new IOException($"Skywatcher axis {axis} status :f{axis} got no valid reply ({response ?? "none"})");
        }
        return new AxisStatus(false, false, true, false) { AsOf = asOf };
    }

    #endregion

    #region Coordinate Conversion

    // A GEM reaches every sky position two ways: the straight solution, and the one with the RA axis
    // half a turn round and the Dec axis mirrored through home ("through the pole"). Which is
    // counterweight-DOWN depends on which side of the meridian the target is, and the encoders
    // record which one the mount is actually in: the Dec axis sits in the positive half-turn from
    // home for the straight solution and the negative one for the other. GSS keeps the two halves of
    // this apart -- Axes.RaDecToAxesXy CHOOSES (east of the meridian -> through the pole),
    // SkyServer.SideOfPier REPORTS (from the Dec axis) -- and so does this driver: SkyToSteps takes
    // the state as a parameter, StepsToRa/StepsToDec read it back off the Dec encoder. The first
    // cut ported only the reporting half, so every target took the straight solution: an eastern
    // goto landed counterweight-up, and a meridian "flip" re-slewed to identical steps.

    /// <summary>
    /// True when <paramref name="decSteps"/> is in the through-the-pole half: the Dec axis has been
    /// turned the negative way from home (GSS <c>SideOfPier</c>: app-space <c>|Y| &lt; 90.0000000001</c>
    /// is Normal, so home itself is Normal). Taken on the angle folded into one turn, so a Dec axis
    /// wound more than half a turn the positive way is read as the mirror it physically is.
    /// </summary>
    private bool IsThroughThePole(int decSteps) => _cprDec > 0 && FoldedDecAxisDegrees(decSteps) < 0.0;

    /// <summary>The Dec axis angle from home in (-180, 180], positive = the straight half.</summary>
    private double FoldedDecAxisDegrees(int decSteps) => FoldDegrees((double)decSteps / _cprDec * 360.0);

    /// <summary>Folds an angle into (-180, 180].</summary>
    private static double FoldDegrees(double degrees)
    {
        degrees = ((degrees + 180.0) % 360.0 + 360.0) % 360.0 - 180.0;
        return degrees == -180.0 ? 180.0 : degrees;
    }

    /// <summary>
    /// Convert encoder steps to RA hours.
    /// Home position (steps=0) is counterweight-down with the scope at the pole, GSServer's HomeAxisX=90°.
    /// North: HA = 6 + steps / CPR * 24; south: HA = -6 - steps / CPR * 24, GSS AxesMountToApp's
    /// <c>a[0] = -a[0]</c> for a SkyWatcher (home reads HA 6 h north, -6 h south; HA rises as the RA
    /// encoder falls in the south, the reversed tracking direction). Through the pole the same RA axis
    /// angle is looking 12 h away, so the Dec encoder decides which (GSS Axes.AxesXyToRaDec:
    /// <c>if (Y &gt; 90) RA += 180</c>). Then RA = LST - HA.
    /// </summary>
    private double StepsToRa(int raSteps, int decSteps)
    {
        if (_cprRa == 0) return 0.0;
        var transform = new Transform(TimeProvider);
        transform.RefreshDateTimeFromTimeProvider();
        transform.SiteLongitude = double.IsNaN(_siteLongitude) ? 0.0 : _siteLongitude;
        var lst = transform.LocalSiderealTime;
        var axisHours = (double)raSteps / _cprRa * 24.0;
        // GSS AxesMountToApp for a SkyWatcher GEM: the app RA axis is 90 deg + the turn in the north and -(90 deg + the
        // turn) in the south. This read 6 h - turn in the south, 12 h off GSS: on 2026-10-31 an AZ-GTi in Melbourne sent
        // to the zenith turned its axes by the right amounts and pointed 14 degrees below the southern horizon.
        var ha = IsSouthernHemisphere ? -6.0 - axisHours : 6.0 + axisHours;
        if (IsThroughThePole(decSteps))
        {
            ha -= 12.0;
        }
        var ra = CoordinateUtils.ConditionRA(lst - ha);
        return ra;
    }

    /// <summary>
    /// Convert encoder steps to declination degrees.
    /// Home position (steps=0) corresponds to the site's celestial pole
    /// (counterweight-down), matching the GSServer GermanPolar convention where
    /// HomeAxisY=90°. North: Dec = 90 - steps / CPR * 360; south the mapping
    /// mirrors from the -90 pole: Dec = -90 + steps / CPR * 360. The mirror keeps
    /// the straight solution in positive step space in both hemispheres, so the pier-side rule in
    /// <see cref="GetSideOfPierAsync"/> needs no hemisphere branch; the through-the-pole solution
    /// is the same angle the negative way, so the magnitude is what carries the declination.
    /// </summary>
    private double StepsToDec(int steps)
    {
        if (_cprDec == 0) return 0.0;
        var axisDegrees = Math.Abs(FoldedDecAxisDegrees(steps));
        return IsSouthernHemisphere ? -90.0 + axisDegrees : 90.0 - axisDegrees;
    }

    /// <summary>
    /// Convert a sky position to encoder steps in the given axis solution. Inverse of
    /// <see cref="StepsToRa"/> / <see cref="StepsToDec"/>: the straight solution is
    /// steps = (HA - 6) / 24 * CPR and (90 - dec) / 360 * CPR north ((-6 - HA) and (dec + 90) south);
    /// through the pole the RA axis is 12 h further round and the Dec axis is the same angle the
    /// negative way from home (GSS Axes.RaDecToAxesXy: <c>X += 180; Y = 180 - Y</c>).
    /// <paramref name="pointingState"/> is a CHOICE and is made by the caller -- a goto from the
    /// target's hour angle, a sync from the half the mount is already in -- because the two callers
    /// want different answers and nothing here can tell them apart.
    /// </summary>
    private (int RaSteps, int DecSteps) SkyToSteps(double ra, double dec, PointingState pointingState)
    {
        if (_cprRa == 0 || _cprDec == 0) return (0, 0);
        var throughThePole = pointingState is PointingState.ThroughThePole;

        var transform = new Transform(TimeProvider);
        transform.RefreshDateTimeFromTimeProvider();
        transform.SiteLongitude = double.IsNaN(_siteLongitude) ? 0.0 : _siteLongitude;
        var lst = transform.LocalSiderealTime;
        var ha = CoordinateUtils.ConditionHA(lst - ra);
        if (throughThePole)
        {
            ha += 12.0;
        }
        // The inverse of StepsToRa, folded into one turn either way: the through-the-pole HA is 12 h on, and the pier choice
        // (DestinationSideOfPierAsync) keeps the counterweight-down turn within +-6 h of home.
        var axisHours = CoordinateUtils.ConditionHA(IsSouthernHemisphere ? -6.0 - ha : ha - 6.0);
        var raSteps = (int)Math.Round(axisHours / 24.0 * _cprRa);

        var axisDegrees = IsSouthernHemisphere ? dec + 90.0 : 90.0 - dec;
        if (throughThePole)
        {
            axisDegrees = -axisDegrees;
        }
        var decSteps = (int)Math.Round(axisDegrees / 360.0 * _cprDec);

        return (raSteps, decSteps);
    }

    #endregion
}
