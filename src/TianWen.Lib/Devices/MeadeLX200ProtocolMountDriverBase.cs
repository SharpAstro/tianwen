using Microsoft.Extensions.Logging;
using System;
using System.Buffers.Text;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TianWen.DAL;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Connections;
using static TianWen.Lib.Astrometry.Constants;
using static TianWen.Lib.Astrometry.CoordinateUtils;

namespace TianWen.Lib.Devices;

internal record struct MountDeviceInfo(ISerialConnection SerialDevice);

/// <summary>
/// Abstract mount based on the Meade LX200 protocol.
/// Developed against LX85 Mount.
/// </summary>
/// <param name="device"></param>
/// <param name="external"></param>
internal abstract class MeadeLX200ProtocolMountDriverBase<TDevice>(TDevice device, IServiceProvider serviceProvider)
    : DeviceDriverBase<TDevice, MountDeviceInfo>(device, serviceProvider), IMountDriver
    where TDevice : DeviceBase
{
    private static readonly Encoding _encoding = Encoding.Latin1;

    const double DEFAULT_GUIDE_RATE = SIDEREAL_RATE * 2d / 3d / 3600d;

    private bool? _isSouthernHemisphere;
    private long _pulseGuideEndTicks;
    private string _telescopeName = "Unknown";
    private string _telescopeFW = "Unknown";

    public bool CanSetTracking => true;

    public bool CanSetSideOfPier => false;

    /// <summary>
    /// TODO: Determine based on firmware/patchlevel
    /// </summary>
    public bool CanPulseGuide => true;

    /// <summary>
    /// True: <c>:Mgd####</c> hands the duration to the mount and returns, so a second axis can be
    /// commanded immediately. This driver was already written for it -- the local pulse-end tick is
    /// CAS-updated to the LATEST end time, commented "overlapping pulses", which is the correct
    /// reading of a single <see cref="IsPulseGuidingAsync"/> covering both axes.
    /// </summary>
    public bool CanPulseGuideSimultaneously => true;

    public bool CanSetRightAscensionRate => false;

    public bool CanSetDeclinationRate => false;

    public bool CanSetGuideRates => false;

    public bool CanPark => true;

    public virtual bool CanSetPark => false;

    public virtual bool CanUnpark => false;

    // Declared here, not only as the interface's defaults, so that a subclass's override is the one IMountDriver calls.
    public virtual bool CanFindHome => false;

    public virtual ValueTask FindHomeAsync(CancellationToken cancellationToken)
        => throw new InvalidOperationException($"{_device.DisplayName} cannot go home by itself");

    public virtual ValueTask SetParkAsync(CancellationToken cancellationToken)
        => throw new InvalidOperationException($"{_device.DisplayName} cannot set its park position");

    public bool CanSlew => false;

    public bool CanSlewAsync => true;

    public bool CanSync => true;

    // Not offered on the plain LX200 family yet: the LX85 cannot answer which side of the pier it is on. A subclass that
    // moves its axes overrides CanMoveAxis, AxisRates and MoveRateCommandFor; the moving itself is the protocol's own.
    public virtual bool CanMoveAxis(TelescopeAxis axis) => false;

    public virtual IReadOnlyList<AxisRate> AxisRates(TelescopeAxis axis) => [];

    /// <summary>The command that sets <paramref name="axis"/>'s move rate to <paramref name="rateDegPerSec"/>, never faster.</summary>
    protected virtual ReadOnlyMemory<byte> MoveRateCommandFor(TelescopeAxis axis, double rateDegPerSec)
        => throw new InvalidOperationException("Moving axis directly is not supported");

    protected static readonly ReadOnlyMemory<byte> MeCommand = "Me"u8.ToArray();
    protected static readonly ReadOnlyMemory<byte> MwCommand = "Mw"u8.ToArray();
    protected static readonly ReadOnlyMemory<byte> MnCommand = "Mn"u8.ToArray();
    protected static readonly ReadOnlyMemory<byte> MsCommand = "Ms"u8.ToArray();
    protected static readonly ReadOnlyMemory<byte> QeCommand = "Qe"u8.ToArray();
    protected static readonly ReadOnlyMemory<byte> QwCommand = "Qw"u8.ToArray();
    protected static readonly ReadOnlyMemory<byte> QnCommand = "Qn"u8.ToArray();
    protected static readonly ReadOnlyMemory<byte> QsCommand = "Qs"u8.ToArray();

    // What sets the mount going comes last of several exchanges, and a stop or a park can be given between any two of them. It found nothing to stop then, and the mount set off behind
    // it. So orders are numbered as they are given, and what sets the mount going looks with the port in its hand whether a newer one has the mount, or the axis, by then.
    private readonly Lock _orders = new();
    private int _ordersGiven;
    private int _newestAbort;
    private int _newestSlew; // a goto, a park, going home, or an abort
    private int _newestRaMove; // or the end of one
    private int _newestDecMove;

    private readonly SemaphoreSlim _turn = new SemaphoreSlim(1, 1);

    /// <summary>
    /// A goto, a sync, the way home and tracking on or off are several exchanges each, and go out one after the other, in the order in which they were given. :Sr and :Sd set the one
    /// target of the mount, for a goto and a sync alike, so one went by the other's. A goto that was still being sent did not slew yet for whoever looked, and tracking was switched
    /// off, and on again by what had been asked for before. Whatever ends a slew or a move waits for nobody.
    /// </summary>
    protected ValueTask<ResourceLock> TakeTurnAsync(CancellationToken cancellationToken) => _turn.AcquireLockAsync(cancellationToken);

    /// <summary>The number of an order, higher than that of each before it. Taken before its first exchange.</summary>
    protected int NextOrder() => Interlocked.Increment(ref _ordersGiven);

    /// <summary>
    /// The mount is this slew's, whose command goes out now, or a park's or an abort's, which end what is older at once and so take it before they ask for the port. False where
    /// something newer has it.
    /// </summary>
    protected bool TryTakeMount(int order)
    {
        lock (_orders)
        {
            _newestSlew = Math.Max(_newestSlew, order);
            return _newestSlew == order;
        }
    }

    /// <summary>Whether the mount was told to abort since.</summary>
    private bool WasAborted(int order) => Volatile.Read(ref _newestAbort) > order;

    /// <summary>
    /// Throws where the mount was told to abort since: for a park before its command goes out, as the abort is out by then and ends nothing that comes behind it, and for whoever
    /// waits for a slew.
    /// </summary>
    protected void ThrowIfAborted(int order, string what)
    {
        if (WasAborted(order))
        {
            throw Aborted(what);
        }
    }

    /// <summary>What whoever waits for a slew is told once that is over.</summary>
    private InvalidOperationException Aborted(string what) => new($"{_device.DisplayName}: {what} was aborted");

    /// <summary>The axis is this move's, or that of its end, which goes out in any case. False where something newer has it, or the mount.</summary>
    private bool TryTakeAxis(TelescopeAxis axis, int order)
    {
        lock (_orders)
        {
            ref var newest = ref axis is TelescopeAxis.Primary ? ref _newestRaMove : ref _newestDecMove;
            if (Math.Max(newest, _newestSlew) > order)
            {
                return false;
            }
            newest = order;
            return true;
        }
    }

    /// <summary>
    /// Moves the axis by the LX200 sky-direction commands, or stops it at 0. The sign is <see cref="MountJog"/>'s: on
    /// the primary axis positive runs along the hemisphere's tracking, which is West (<c>:Mw#</c>), on the secondary
    /// positive is North (<c>:Mn#</c>). The rate is set before every move rather than remembered, since the handset can
    /// change it in between. A stop sends both of the axis's stops, whichever way it was moving. A start sends NO stop
    /// first, as the ASCOM OnStep driver does not: on the TeeSeek's OnStep 4.24 a <c>:Qw#</c> just before <c>:Me#</c>
    /// left the axis standing, the move apparently dropped while the stop decelerated.
    /// A move is not sent any more once something newer has the axis: its end, the next move, a slew or an abort. A stop is sent in any case, also where its caller has given up on
    /// it.
    /// </summary>
    public virtual async ValueTask MoveAxisAsync(TelescopeAxis axis, double rate, CancellationToken cancellationToken)
    {
        if (!CanMoveAxis(axis))
        {
            throw new InvalidOperationException($"{_device.DisplayName} cannot move its {axis} axis");
        }

        var order = NextOrder();
        if (rate == 0)
        {
            TryTakeAxis(axis, order);
            var (stopA, stopB) = axis is TelescopeAxis.Primary ? (QeCommand, QwCommand) : (QnCommand, QsCommand);
            await SendTogetherAsync(stopA, stopB, isWanted: static () => true, CancellationToken.None);
            return;
        }

        var start = axis is TelescopeAxis.Primary
            ? (rate > 0) != await IsSouthernHemisphereAsync(cancellationToken) ? MwCommand : MeCommand
            : rate > 0 ? MnCommand : MsCommand;

        await SendTogetherAsync(MoveRateCommandFor(axis, Math.Abs(rate)), start, isWanted: () => TryTakeAxis(axis, order), cancellationToken);
    }

    /// <summary>Sends two commands with nothing between them, where they are still wanted by the time it has the port.</summary>
    private async ValueTask SendTogetherAsync(ReadOnlyMemory<byte> first, ReadOnlyMemory<byte> second, Func<bool> isWanted, CancellationToken cancellationToken)
    {
        var port = OpenPort;
        using var @lock = await port.WaitAsync(cancellationToken);
        if (isWanted())
        {
            await SendAsync(port, first, cancellationToken);
            await SendAsync(port, second, cancellationToken);
        }
    }

    private static readonly ReadOnlyMemory<byte> GTCommand = "GT"u8.ToArray();
    public async ValueTask<TrackingSpeed> GetTrackingSpeedAsync(CancellationToken cancellationToken)
    {
        var response = await SendAndReceiveAsync(GTCommand, cancellationToken);
        if (double.TryParse(response, CultureInfo.InvariantCulture, out var trackingHz))
        {
            return trackingHz switch
            {
                >= 59.9 and <= 60.1 => TrackingSpeed.Sidereal,
                >= 57.3 and <= 58.9 => TrackingSpeed.Lunar,
                _ => TrackingSpeed.None
            };
        }
        else
        {
            throw new InvalidOperationException($"Failed to convert GT response {response} to a tracking frequency");
        }
    }

    private readonly ReadOnlyMemory<byte> TQCommand = "TQ"u8.ToArray();
    private readonly ReadOnlyMemory<byte> TLCommand = "TL"u8.ToArray();
    public virtual ValueTask SetTrackingSpeedAsync(TrackingSpeed value, CancellationToken cancellationToken)
    {
        var speed = value switch
        {
            TrackingSpeed.Sidereal or TrackingSpeed.Solar => TQCommand,
            TrackingSpeed.Lunar => TLCommand,
            _ => throw new ArgumentException($"Tracking speed {value} is not yet supported!", nameof(value))
        };

        return SendWithoutResponseAsync(speed, cancellationToken);
    }

    public virtual IReadOnlyList<TrackingSpeed> TrackingSpeeds => [TrackingSpeed.Sidereal, TrackingSpeed.Lunar];

    public EquatorialCoordinateType EquatorialSystem => EquatorialCoordinateType.Topocentric;

    public virtual async ValueTask<bool> IsTrackingAsync(CancellationToken cancellationToken)
    {
        var (_, tracking, _) = await AlignmentDetailsAsync(cancellationToken);
        return tracking;
    }

    private readonly ReadOnlyMemory<byte> APCommand = "AP"u8.ToArray();
    private readonly ReadOnlyMemory<byte> ALCommand = "AL"u8.ToArray();
    public async ValueTask SetTrackingAsync(bool tracking, CancellationToken cancellationToken)
    {
        using var turn = await TakeTurnAsync(cancellationToken);
        if (await IsPulseGuidingAsync(cancellationToken))
        {
            throw new InvalidOperationException($"Cannot set tracking={tracking} while pulse guiding");
        }

        if (await IsSlewingAsync(cancellationToken))
        {
            throw new InvalidOperationException($"Cannot set tracking={tracking} while slewing");
        }

        await SendTrackingAsync(tracking, cancellationToken);
    }

    /// <summary>Has the mount track or stand, once nothing is against it.</summary>
    protected virtual ValueTask SendTrackingAsync(bool tracking, CancellationToken cancellationToken) => SendWithoutResponseAsync(tracking ? APCommand : ALCommand, cancellationToken);

    public async ValueTask<AlignmentMode> GetAlignmentAsync(CancellationToken cancellationToken)
    {
        var (mode, _, _) = await AlignmentDetailsAsync(cancellationToken);
        return mode;
    }

    /// <summary>
    /// Whether <c>:GW#</c>'s three characters end in <c>#</c>. A classic Meade sends them bare, so the base reads exactly
    /// three bytes; OnStep (and the LX800's fixed firmware) terminates them, and a <c>#</c> left in the stream makes every
    /// later reply the previous command's: on the bench TeeSeek the poller read the status as slewing and blanked Dec
    /// and HA in turn.
    /// </summary>
    protected virtual bool AlignmentReplyIsTerminated => false;

    private static readonly ReadOnlyMemory<byte> GWCommand = "GW"u8.ToArray();
    private async ValueTask<(AlignmentMode Mode, bool Tracking, int AlignmentStars)> AlignmentDetailsAsync(CancellationToken cancellationToken)
    {
        var response = AlignmentReplyIsTerminated
            ? await SendAndReceiveAsync(GWCommand, cancellationToken)
            : await SendAndReceiveExactlyAsync(GWCommand, 3, cancellationToken);
        if (response is { Length: 3 })
        {
            var mode = response[0] switch
            {
                'A' => AlignmentMode.AltAz,
                'P' => AlignmentMode.Polar,
                'G' => AlignmentMode.GermanPolar,
                var invalid => throw new InvalidOperationException($"Invalid alginment mode {invalid} returned")
            };

            var tracking = response[1] == 'T';

            var alignmentStars = response[2] switch
            {
                '1' => 1,
                '2' => 2,
                _ => 0
            };

            return (mode, tracking, alignmentStars);
        }
        else
        {
            throw new InvalidOperationException($"Failed to parse :GW# response {response}");
        }
    }

    public virtual ValueTask<bool> AtHomeAsync(CancellationToken cancellationToken) => ValueTask.FromResult(false);

    public virtual ValueTask<bool> AtParkAsync(CancellationToken cancellationToken) => ValueTask.FromResult(false);

    /// <inheritdoc/>
    public virtual bool CanSayItIsParked => false;

    public ValueTask<bool> IsPulseGuidingAsync(CancellationToken cancellationToken)
    {
        var endTicks = Volatile.Read(ref _pulseGuideEndTicks);
        return ValueTask.FromResult(endTicks > 0 && TimeProvider.GetTimestamp() < endTicks);
    }

    private static readonly ReadOnlyMemory<byte> DCommand = "D"u8.ToArray();
    /// <summary>
    /// Uses :D# to check if mount is slewing (use this to update slewing state)
    /// </summary>
    public virtual async ValueTask<bool> IsSlewingAsync(CancellationToken cancellationToken)
    {
        using var response = ArrayPoolHelper.Rent<byte>(10);

        var bytesRead = await SendAndReceiveRawAsync(DCommand, response, cancellationToken);
        if (bytesRead < 0 && Connected)
        {
            // A lost reply is no end of a slew: a wait for one ended with the mount still on its way (#810).
            throw new IOException($"{_device.DisplayName} did not say whether it slews (:D#)");
        }
        var isSlewing = bytesRead is >= 1 && response[0] is (byte)'|' or 0x7f;

        return isSlewing;
    }

    public async ValueTask<DateTime?> TryGetUTCDateFromMountAsync(CancellationToken cancellationToken)
    {
        if (!Connected)
        {
            return null;
        }

        var localDate = await GetLocalDateAsync(cancellationToken);
        var localTime = await GetLocalTimeAsync(cancellationToken);
        var utcOffset = await GetUtcCorrectionAsync(cancellationToken);
        return DateTime.SpecifyKind(localDate.Add(localTime).Add(utcOffset), DateTimeKind.Utc);
    }

    // OnStep overrides this with the spec's acks and its own :SG; the Meade path stays as it is until the LX85 is
    // retested on the bench (#1907): it reads :SL/:SC's '1' as failure, which the Meade document calls valid.
    public virtual async ValueTask SetUTCDateAsync(DateTime value, CancellationToken cancellationToken)
    {
        var utcOffset = await GetUtcCorrectionAsync(cancellationToken);
        if (!(value is { Kind: DateTimeKind.Utc } utcDate) || _deviceInfo.SerialDevice is not { IsOpen: true } port)
        {
            return;
        }

        // acquire lock in this method directly as we might potentially send out two read commands
        using var buffer = ArrayPoolHelper.Rent<byte>(2 + 8);
        using var @lock = await port.WaitAsync(cancellationToken);
        var adjustedDateTime = utcDate - utcOffset;

        "SL"u8.CopyTo(buffer);

        if (!adjustedDateTime.TryFormat(buffer.AsSpan(2), out _, "HH:mm:ss", CultureInfo.InvariantCulture))
        {
            throw new InvalidOperationException($"Failed to convert {value} to HH:mm:ss");
        }

        await SendAsync(port, buffer, cancellationToken);

        var slResponse = await port.TryReadTerminatedAsync(Terminators, cancellationToken);
        if (slResponse is "1")
        {
            throw new ArgumentException($"Failed to set date to {value}, command was {_encoding.GetString(buffer)} with response {slResponse}", nameof(value));
        }

        "SC"u8.CopyTo(buffer);

        if (!adjustedDateTime.TryFormat(buffer.AsSpan(2), out _, "MM/dd/yy", CultureInfo.InvariantCulture))
        {
            throw new InvalidOperationException($"Failed to convert {value} to MM/dd/yy");
        }

        await SendAsync(port, buffer, cancellationToken);

        var scResponse = await port.TryReadTerminatedAsync(Terminators, cancellationToken);
        if (scResponse is "1")
        {
            throw new ArgumentException($"Failed to set date to {value}, command was {_encoding.GetString(buffer)} with response {scResponse}", nameof(value));
        }

        //throwing away these two strings which represent
        //Updating Planetary Data#
        //                       #
        TimeIsSetByUs = await port.TryReadTerminatedAsync(Terminators, cancellationToken) is not null
            && await port.TryReadTerminatedAsync(Terminators, cancellationToken) is not null;
    }

    private static readonly ReadOnlyMemory<byte> GCCommand = "GC"u8.ToArray();
    private async ValueTask<DateTime> GetLocalDateAsync(CancellationToken cancellationToken)
    {
        var response = await SendAndReceiveAsync(GCCommand, cancellationToken);

        if (DateTime.TryParseExact(response, "MM/dd/yy", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime date))
        {
            return date;
        }

        throw new InvalidOperationException($"Could not parse response {response} of GC (get local date)");
    }

    private static readonly ReadOnlyMemory<byte> GLCommand = "GL"u8.ToArray();
    private async ValueTask<TimeSpan> GetLocalTimeAsync(CancellationToken cancellationToken)
    {
        using var response = ArrayPoolHelper.Rent<byte>(10);

        var bytesRead = await SendAndReceiveRawAsync(GLCommand, response, cancellationToken);

        if (bytesRead > 0 && Utf8Parser.TryParse(response.AsSpan(0, bytesRead), out TimeSpan time, out _))
        {
            return time.Modulo24h();
        }

        throw new InvalidOperationException($"Could not parse response {_encoding.GetString(response)} of GL (get local time)");
    }

    private static readonly ReadOnlyMemory<byte> GGCommand = "GG"u8.ToArray();
    protected async ValueTask<TimeSpan> GetUtcCorrectionAsync(CancellationToken cancellationToken)
    {
        // :GG# Get UTC offset time
        // Returns: sHH# or sHH.H#
        // The number of decimal hours to add to local time to convert it to UTC. If the number is a whole number the
        // sHH# form is returned, otherwise the longer form is returned.
        var response = await SendAndReceiveAsync(GGCommand, cancellationToken);
        if (TryParseUtcOffset(response, out var offset))
        {
            return offset;
        }

        throw new InvalidOperationException($"Could not parse response {response} of GG (get UTC offset)");
    }

    /// <summary>Parses a <c>:GG#</c> reply, <c>sHH</c> or <c>sHH.H</c> decimal hours, in the invariant culture.</summary>
    internal static bool TryParseUtcOffset(string? response, out TimeSpan offset)
    {
        if (double.TryParse(response, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var offsetHours))
        {
            offset = TimeSpan.FromHours(offsetHours);
            return true;
        }

        offset = default;
        return false;
    }

    public bool TimeIsSetByUs { get; protected set; }

    /// <summary>
    /// Calculates side of per (as we do not have this information from the mount itself),
    /// based on the last slew and the moving RA axis (when slewing).
    /// 
    /// TODO: This only works for GEM mounts
    /// <list type="table">
    /// <listheader>
    ///   <term>Property</term>
    ///   <description>Description</description>
    /// </listheader>
    /// <item>
    ///   <term>PointingState</term>
    ///   <description>is the calculated side of pier from the mount position (if slewing),
    /// or the last known value after slewing (as the mount auto-flips)</description>
    /// </item>
    /// </list>
    /// </summary>
    /// <param name="ra">current RA</param>
    /// <returns>Side of pier calculation result</returns>
    private async ValueTask<(PointingState PointingState, double LST)> CheckPointingStateAsync(double ra, CancellationToken cancellationToken)
    {
        if (!Connected)
        {
            return (PointingState.Unknown, double.NaN);
        }

        var (raSideOfPier, lst) = await CalculateSideOfPierAsync(ra, cancellationToken);

        return (raSideOfPier, lst);
    }

    /// <summary>
    /// The LX200 protocol has no pier-side query, so the base driver DERIVES the state from the hour angle
    /// (<see cref="CalculateSideOfPierAsync"/>) -- the state the mount would be in if its firmware flipped
    /// at the meridian, which is the assumption this protocol runs on. A dialect that can ask the mount
    /// (OnStep's <c>:Gm#</c>) overrides both this and <see cref="GetSideOfPierAsync"/>.
    /// </summary>
    public virtual PointingStateSource PointingStateSource => PointingStateSource.Computed;

    public virtual async ValueTask<PointingState> GetSideOfPierAsync(CancellationToken cancellationToken)
    {
        var (pointingState, _) = await CheckPointingStateAsync(await GetRightAscensionAsync(cancellationToken), cancellationToken);

        return pointingState;
    }

    public ValueTask SetSideOfPierAsync(PointingState pointingState, CancellationToken cancellationToken)
        => throw new InvalidOperationException("Setting side of pier is not supported");

    private static readonly ReadOnlyMemory<byte> GSCommand = "GS"u8.ToArray();
    public async ValueTask<double> GetSiderealTimeAsync(CancellationToken cancellationToken)
    {
        using var response = ArrayPoolHelper.Rent<byte>(10);

        var bytesRead = await SendAndReceiveRawAsync(GSCommand, response, cancellationToken);

        if (bytesRead > 0 && Utf8Parser.TryParse(response.AsSpan(0, bytesRead), out TimeSpan time, out _))
        {
            return time.Modulo24h().TotalHours;
        }

        throw new InvalidOperationException($"Could not parse response {_encoding.GetString(response)} of GS (get sidereal time)");
    }

    public async ValueTask<double> GetRightAscensionAsync(CancellationToken cancellationToken)
    {
        var (ra, _) = await GetRightAscensionWithPrecisionAsync(target: false, cancellationToken);
        return ra;
    }

    public async ValueTask<double> GetDeclinationAsync(CancellationToken cancellationToken)
    {
        var (dec, _) = await GetDeclinationWithPrecisionAsync(target: false, cancellationToken);
        return dec;
    }

    public async ValueTask<double> GetTargetRightAscensionAsync(CancellationToken cancellationToken)
    {
        var (ra, _) = await GetRightAscensionWithPrecisionAsync(target: true, cancellationToken);
        return ra;
    }

    private async ValueTask SetTargetRightAscensionAsync(double value, CancellationToken cancellationToken)
    {
        if (double.IsNaN(value))
        {
            throw new ArgumentException("Target right ascension must be a number", nameof(value));
        }

        if (value >= 24)
        {
            throw new ArgumentException("Target right ascension cannot greater or equal 24h", nameof(value));
        }

        if (value < 0)
        {
            throw new ArgumentException("Target right ascension cannot be less than 0h", nameof(value));
        }

        // :SrHH:MM.T#   for low precision  (24h)
        // :SrHH:MM:SS#  for high precision (24h)
        var (ra, highPrecision) = await GetRightAscensionWithPrecisionAsync(target: false, cancellationToken);

        // HH:MM.T is the classic LX200 RA notation, T a tenth of a minute. Both forms fold into 24 h, so a value
        // that rounds up to 24:00:00 goes out as 00:00:00.
        var command = "Sr" + (highPrecision
            ? HoursToHMS(value, precision: SexagesimalPrecision.Second, modulo24: true)
            : HoursToHMT(value));

        var response = await SendAndReceiveExactlyAsync(_encoding.GetBytes(command), 1, cancellationToken);

        if (response != "1")
        {
            throw new InvalidOperationException($"Failed to set target right ascension to {HoursToHMS(value)}, using command {command}, response={response}");
        }
#if TRACE
        Logger.LogTrace("Set target right ascension to {TargetRightAscension}, current right ascension is {RightAscension}, high precision={HighPrecision}",
            HoursToHMS(value), HoursToHMS(ra), highPrecision);
#endif
    }

    public async ValueTask<double> GetTargetDeclinationAsync(CancellationToken cancellationToken)
    {
        var (dec, _) = await GetDeclinationWithPrecisionAsync(target: true, cancellationToken);
        return dec;
    }

    private async ValueTask SetTargetDeclinationAsync(double targetDec, CancellationToken cancellationToken)
    {
        if (double.IsNaN(targetDec))
        {
            throw new ArgumentException("Target declination must be a number", nameof(targetDec));
        }

        if (targetDec > 90)
        {
            throw new ArgumentException("Target declination cannot be greater than 90 degrees.", nameof(targetDec));
        }

        if (targetDec < -90)
        {
            throw new ArgumentException("Target declination cannot be lower than -90 degrees.", nameof(targetDec));
        }

        // :SdsDD*MM#    for low precision
        // :SdsDD*MM:SS# for high precision
        var (dec, highPrecision) = await GetDeclinationWithPrecisionAsync(target: false, cancellationToken);

        // always signed: OnStepX refuses an unsigned value with 0 (signPresent = true), and Meade's field is sDD
        var command = "Sd" + DegreesToDMS(targetDec, withPlus: true, degreeSign: '*',
            precision: highPrecision ? SexagesimalPrecision.Second : SexagesimalPrecision.Minute);

        var response = await SendAndReceiveExactlyAsync(_encoding.GetBytes(command), 1, cancellationToken);

        if (response is not "1")
        {
            throw new InvalidOperationException($"Failed to set target declination to {DegreesToDMS(targetDec)}, using command {command}, response={response}");
        }

#if TRACE
        Logger.LogTrace("Set target declination to {TargetDeclination}, current declination is {Declination}, high precision={HighPrecision}",
            DegreesToDMS(targetDec), DegreesToDMS(dec), highPrecision);
#endif
    }

    private readonly ReadOnlyMemory<byte> GrCommand = "Gr"u8.ToArray();
    private readonly ReadOnlyMemory<byte> GRCommand = "GR"u8.ToArray();
    private async ValueTask<(double RightAscension, bool HighPrecision)> GetRightAscensionWithPrecisionAsync(bool target, CancellationToken cancellationToken)
    {
        var response = await SendAndReceiveAsync(target ? GrCommand : GRCommand, cancellationToken);

        if (response is not { })
        {
            throw new InvalidOperationException($"No response received for right ascension query target={target}");
        }
        var ra = HmsOrHmTToHours(response, out var highPrecision);

        return (ra, highPrecision);
    }

    private readonly ReadOnlyMemory<byte> GdCommand = "Gd"u8.ToArray();
    private readonly ReadOnlyMemory<byte> GDCommand = "GD"u8.ToArray();
    private async ValueTask<(double Declination, bool HighPrecision)> GetDeclinationWithPrecisionAsync(bool target, CancellationToken cancellationToken)
    {
        var response = await SendAndReceiveAsync(target ? GdCommand : GDCommand, cancellationToken);

        if (response is not { })
        {
            throw new InvalidOperationException($"No response received for declination query target={target}");
        }
        var dec = ParseDeclination(response);

        return (dec, response.Length >= 7);
    }

    /// <summary>
    /// Parses a <c>:GD#</c> / <c>:Gd#</c> reply, <c>sDD*MM</c> or <c>sDD*MM:SS</c>, into degrees, NaN when it is not one.
    /// The degree mark is Meade's <c>\xdf</c> or OnStep's <c>*</c> (also <c>\xb0</c>), the seconds mark <c>:</c> or
    /// Meade's <c>'</c> (#1898: OnStep's <c>*</c> was read as NaN).
    /// </summary>
    internal static double ParseDeclination(string reply)
        => DMSToDegree(reply.Replace('\xdf', ':').Replace('*', ':').Replace('\xb0', ':').Replace('\'', ':'));


    /// <summary>
    /// convert a HH:MM.T (classic LX200 RA Notation) string to a double hours. T is the decimal part of minutes which is converted into seconds
    /// </summary>
    private static double HmsOrHmTToHours(string hm, out bool highPrecision)
    {
        var token = hm.Split('.');

        // is high precision
        highPrecision = token.Length != 2;
        if (highPrecision)
        {
            return HMSToHours(hm);
        }

        var seconds = short.Parse(token[1]) * 6;
        var hms = $"{token[0]}:{seconds}";
        return HMSToHours(hms);
    }

    public ValueTask<double> GetRightAscensionRateAsync(CancellationToken cancellationToken)
        => ValueTask.FromResult(0.0d);

    public ValueTask SetRightAscensionRateAsync(double value, CancellationToken cancellationToken)
        => throw new InvalidOperationException("Setting right ascension rate is not supported");

    public ValueTask<double> GetDeclinationRateAsync(CancellationToken cancellationToken)
        => ValueTask.FromResult(0.0d);

    public ValueTask SetDeclinationRateAsync(double value, CancellationToken cancellationToken)
        => throw new InvalidOperationException("Setting declination rate is not supported");

    /// <summary>
    /// Defaults to 0.67% of sidereal rate.
    /// TODO: Support :RgSS.S# to set guide rate on AutoStar II
    /// </summary>
    public ValueTask<double> GetGuideRateRightAscensionAsync(CancellationToken cancellationToken)
        => ValueTask.FromResult(DEFAULT_GUIDE_RATE);

    public ValueTask SetGuideRateRightAscensionAsync(double value, CancellationToken cancellationToken)
        => throw new InvalidOperationException("Setting right ascension guide rate is not supported");

    /// <summary>
    /// Defaults to 0.67% of sidereal rate.
    /// TODO: Support :RgSS.S# to set guide rate on AutoStar II
    /// </summary>
    public ValueTask<double> GetGuideRateDeclinationAsync(CancellationToken cancellationToken)
        => ValueTask.FromResult(DEFAULT_GUIDE_RATE);

    public ValueTask SetGuideRateDeclinationAsync(double value, CancellationToken cancellationToken)
        => throw new InvalidOperationException("Setting declination guide rate is not supported");

    public ValueTask<double> GetSiteElevationAsync(CancellationToken cancellationToken) => ValueTask.FromResult(double.NaN);

    public ValueTask SetSiteElevationAsync(double elevation, CancellationToken cancellationToken)
    {
        // todo: store this somewhere

        return ValueTask.CompletedTask;
    }

    private readonly ReadOnlyMemory<byte> GtCommand = "Gt"u8.ToArray();
    public ValueTask<double> GetSiteLatitudeAsync(CancellationToken cancellationToken)
    {
        return GetLatOrLongAsync(GtCommand, cancellationToken);
    }

    public async ValueTask SetSiteLatitudeAsync(double latitude, CancellationToken cancellationToken)
    {
        if (latitude > 90)
        {
            throw new ArgumentException("Site latitude cannot be greater than 90 degrees.", nameof(latitude));
        }

        if (latitude < -90)
        {
            throw new ArgumentException("Site latitude cannot be lower than -90 degrees.", nameof(latitude));
        }

        if (double.IsNaN(latitude))
        {
            throw new ArgumentException("Site latitude must be a number.", nameof(latitude));
        }

        // :StsDD*MM#, always signed, as :Sd (OnStepX refuses an unsigned latitude with 0)
        var command = "St" + DegreesToDMS(latitude, withPlus: true, degreeSign: '*', precision: SexagesimalPrecision.Minute);

        var response = await SendAndReceiveExactlyAsync(_encoding.GetBytes(command), 1, cancellationToken);

        if (response is "1")
        {
            // The hemisphere is read off this latitude, so a cached answer from before the push is stale.
            _isSouthernHemisphere = null;
            Logger.LogInformation("Updated site latitude to {Degrees}", latitude);
        }
        else
        {
            throw new InvalidOperationException($"Cannot update site latitude to {latitude} using command {command} due to connectivity issue/command invalid: {response}");
        }
    }

    private static readonly ReadOnlyMemory<byte> GgCommand = "Gg"u8.ToArray();
    public async ValueTask<double> GetSiteLongitudeAsync(CancellationToken cancellationToken)
    {
        return EastLongitudeFromWest(await GetLatOrLongAsync(GgCommand, cancellationToken));
    }

    public async ValueTask SetSiteLongitudeAsync(double value, CancellationToken cancellationToken)
    {
        if (value > 180)
        {
            throw new ArgumentException("Site longitude cannot be greater than 180 degrees.", nameof(value));
        }

        if (value < -180)
        {
            throw new ArgumentException("Site longitude cannot be lower than -180 degrees.", nameof(value));
        }

        if (double.IsNaN(value))
        {
            throw new ArgumentException("Site longitude must be a number.", nameof(value));
        }

        // :SgDDD*MM#, degrees WEST of Greenwich in [0, 360): 16 deg 18' east is 343 deg 42' west. Rounded to the
        // minute BEFORE folding, so a longitude a hair east of Greenwich goes out as 000*00, never 360*00.
        const double MinutesPerTurn = 360 * 60;
        var westMinutes = Math.Round(-value * 60, MidpointRounding.AwayFromZero);
        westMinutes -= Math.Floor(westMinutes / MinutesPerTurn) * MinutesPerTurn;

        var command = "Sg" + DegreesToDMS(westMinutes / 60, withPlus: false, degreeSign: '*', precision: SexagesimalPrecision.Minute, degreeDigits: 3);

        var response = await SendAndReceiveExactlyAsync(_encoding.GetBytes(command), 1, cancellationToken);

        if (response is "1")
        {
            Logger.LogInformation("Updated site longitude to {Degrees}", value);
        }
        else
        {
            throw new InvalidOperationException($"Cannot update site longitude to {value} using command {command} due to connectivity issue/command invalid: {response}");
        }
    }

    private async ValueTask<double> GetLatOrLongAsync(ReadOnlyMemory<byte> command, CancellationToken cancellationToken)
    {
        using var response = ArrayPoolHelper.Rent<byte>(10);
        var bytesRead = await SendAndReceiveRawAsync(command, response, cancellationToken);
        if (bytesRead >= 5 && TryParseLatOrLong(response.AsSpan(0, bytesRead), out var latOrLong))
        {
            return latOrLong;
        }

        throw new InvalidOperationException($"Failed to parse response of {_encoding.GetString(command.Span)}");
    }

    /// <summary>
    /// Parses a <c>:Gt#</c> / <c>:Gg#</c> reply, <c>sDD*MM</c> / <c>sDDD*MM</c>: degrees, exactly one separator
    /// byte of any value, minutes.
    /// </summary>
    internal static bool TryParseLatOrLong(ReadOnlySpan<byte> data, out double latOrLong)
    {
        var isNegative = data.Length > 0 && data[0] is (byte)'-';
        var offset = isNegative || data.Length > 0 && data[0] is (byte)'+' ? 1 : 0;

        if (Utf8Parser.TryParse(data[offset..], out int degrees, out var consumed)
            && offset + consumed + 1 < data.Length
            && Utf8Parser.TryParse(data[(offset + consumed + 1)..], out int minutes, out _)
        )
        {
            latOrLong = (isNegative ? -1 : 1) * (degrees + minutes / 60d);
            return true;
        }

        latOrLong = double.NaN;
        return false;
    }

    /// <summary>
    /// Turns a parsed <c>:Gg#</c> reply, degrees WEST positive in either the signed form or 0 to 360, into an
    /// east-positive longitude in (-180, 180]: 214 west is 146 east. The wrap comes AFTER the negation, or a
    /// 0 to 360 reply reads back as -214.
    /// </summary>
    internal static double EastLongitudeFromWest(double west)
    {
        var east = -west;
        return east - 360 * Math.Ceiling((east - 180) / 360);
    }

    public override string? DriverInfo => $"{_telescopeName} ({_telescopeFW})";

    public override string? Description => $"{_telescopeName} driver based on the LX200 serial protocol v2010.10, firmware: {_telescopeFW}";

    public virtual async ValueTask<PointingState> DestinationSideOfPierAsync(double ra, double dec, CancellationToken cancellationToken)
    {
        var (sideOfPier, _) = await CalculateSideOfPierAsync(ra, cancellationToken);
        return sideOfPier;
    }

    protected async ValueTask<bool> IsSouthernHemisphereAsync(CancellationToken cancellationToken)
        => _isSouthernHemisphere ??= await GetSiteLatitudeAsync(cancellationToken) < 0;

    public virtual async ValueTask<double> GetHourAngleAsync(CancellationToken cancellationToken)
    {
        var lst = await GetSiderealTimeAsync(cancellationToken);
        var ra = await GetRightAscensionAsync(cancellationToken);
        return ConditionHA(lst - ra);
    }

    private async ValueTask<(PointingState PointingState, double SiderealTime)> CalculateSideOfPierAsync(double ra, CancellationToken cancellationToken)
    {
        var lst = await GetSiderealTimeAsync(cancellationToken);
        var pointingState = ConditionHA(lst - ra) switch
        {
            >= 0 => PointingState.Normal,
            < 0 => PointingState.ThroughThePole,
            _ => PointingState.Unknown
        };

        return (pointingState, lst);
    }

    private readonly ReadOnlyMemory<byte> ParkCommand = "hP"u8.ToArray();
    public virtual async ValueTask ParkAsync(CancellationToken cancellationToken = default)
    {
        var order = NextOrder();
        TryTakeMount(order); // a goto that is still being sent does not go out behind it
        var port = OpenPort;
        using var @lock = await port.WaitAsync(cancellationToken);
        ThrowIfAborted(order, "the park");
        await SendAsync(port, ParkCommand, cancellationToken);
    }

    public async ValueTask StartPulseGuideAsync(GuideDirection direction, TimeSpan duration, CancellationToken cancellationToken = default)
    {
        var order = NextOrder();
        if (duration <= TimeSpan.Zero)
        {
            throw new ArgumentException("Timespan must be greater than 0", nameof(duration));
        }

        using var buffer = ArrayPoolHelper.Rent<byte>(2 + 1 + 4);

        "Mg"u8.CopyTo(buffer);
        buffer[2] = direction switch
        {
            GuideDirection.North => (byte)'n',
            GuideDirection.South => (byte)'s',
            GuideDirection.West => (byte)'w',
            GuideDirection.East => (byte)'e',
            _ => throw new ArgumentException($"Invalid guide direction {direction}", nameof(direction))
        };
        var ms = (int)Math.Round(duration.TotalMilliseconds);

        if (!await IsTrackingAsync(cancellationToken))
        {
            throw new InvalidOperationException("Cannot pulse guide when tracking is off");
        }

        if (ms.TryFormat(buffer.AsSpan(3), out _, "0000", CultureInfo.InvariantCulture))
        {
            // Track pulse end time for IsPulseGuidingAsync (LX200 has no wire-level query)
            var endTicks = TimeProvider.GetTimestamp()
                + (long)(duration.TotalSeconds * TimeProvider.TimestampFrequency);
            // Keep the latest end time (overlapping pulses)
            long current;
            do
            {
                current = Volatile.Read(ref _pulseGuideEndTicks);
            } while (endTicks > current && Interlocked.CompareExchange(ref _pulseGuideEndTicks, endTicks, current) != current);

            var port = OpenPort;
            using var @lock = await port.WaitAsync(cancellationToken);
            if (!WasAborted(order)) // and says nothing: a guider counts a pulse that failed
            {
                await SendAsync(port, buffer, cancellationToken);
            }
        }
        else
        {
            throw new ArgumentException($"Failed to create request for given duration={duration} message={_encoding.GetString(buffer)}", nameof(duration));
        }
    }

    private static readonly ReadOnlyMemory<byte> SlewCommand = "MS"u8.ToArray();
    /// <summary>
    /// Sets target coordinates to (<paramref name="ra"/>,<paramref name="dec"/>), using <see cref="EquatorialSystem"/>.
    /// </summary>
    /// <param name="ra"></param>
    /// <param name="dec"></param>
    /// <exception cref="InvalidOperationException"></exception>
    public async ValueTask BeginSlewRaDecAsync(double ra, double dec, CancellationToken cancellationToken)
    {
        var order = NextOrder();
        using var turn = await TakeTurnAsync(cancellationToken);
        if (await IsPulseGuidingAsync(cancellationToken))
        {
            throw new InvalidOperationException("Cannot slew while pulse-guiding");
        }

        if (await IsSlewingAsync(cancellationToken))
        {
            throw new InvalidOperationException("Cannot slew while a slew is still ongoing");
        }

        if (await AtParkAsync(cancellationToken))
        {
            throw new InvalidOperationException("Mount is parked");
        }

        await SetTargetRightAscensionAsync(ra, cancellationToken);
        await SetTargetDeclinationAsync(dec, cancellationToken);

        // acquire lock in this method directly as we might potentially send out two read commands
        if (_deviceInfo.SerialDevice is { IsOpen: true } port)
        {
            using var @lock = await port.WaitAsync(cancellationToken);
            if (!TryTakeMount(order))
            {
                throw Aborted("the goto");
            }
            await SendAsync(port, SlewCommand, cancellationToken);

            // Bounded as every reply is: this read holds the port's lock, so a reply that never comes used to leave every
            // other command queued behind it for good.
            using var timeout = TimeProvider.CancelAfter(ReplyTimeout);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
            var response = await port.TryReadExactlyAsync(1, linked.Token);

            if (response is "0")
            {
#if TRACE
                Logger.LogTrace("Slewing to {RA},{Dec}", HoursToHMS(ra), DegreesToDMS(dec));
#endif
            }
            else if (response is { Length: 1 } && byte.TryParse(response, out var reasonCode))
            {
                var reasonMessage = await ReadSlewRefusalMessageAsync(port, linked.Token);
                throw new InvalidOperationException($"{_device.DisplayName} refused the goto to {HoursToHMS(ra)},{DegreesToDMS(dec)}: {DescribeSlewRefusal(reasonCode, reasonMessage)}");
            }
            else
            {
                if (response is null && !cancellationToken.IsCancellationRequested)
                {
                    await RecoverFromLostReplyAsync(port, SlewCommand, cancellationToken);
                }
                throw new InvalidOperationException($"Failed to slew to {HoursToHMS(ra)},{DegreesToDMS(dec)} due to an unrecognized response: {response ?? "nothing"}");
            }
        }
        else
        {
            throw new InvalidOperationException("Serial port is not connected");
        }
    }

    /// <summary>
    /// What follows the digit of a refused <c>:MS#</c>. Meade sends a message ending in <c>#</c>
    /// (<c>1Object Below Horizon#</c>); OnStep sends the digit alone and overrides this.
    /// </summary>
    protected virtual ValueTask<string?> ReadSlewRefusalMessageAsync(ISerialConnection port, CancellationToken cancellationToken)
        => port.TryReadTerminatedAsync(Terminators, cancellationToken);

    /// <summary>A refused <c>:MS#</c>'s digit, and the message after it if any, in words.</summary>
    protected virtual string DescribeSlewRefusal(byte reasonCode, string? reasonMessage)
    {
        var reason = reasonCode switch
        {
            1 => "below horizon limit",
            2 => "above high limit",
            _ => $"unknown reason {reasonCode}"
        };
        return reasonMessage is { Length: > 0 } ? $"{reason} ({reasonMessage})" : reason;
    }

    private readonly ReadOnlyMemory<byte> QCommand = "Q"u8.ToArray();
    /// <summary>
    /// Halts the mount: a goto, a move of an axis, and on an OnStep also a pulse, but not the tracking. It does not ask first whether the mount slews. A goto that is still being
    /// sent does not yet, nor does a move ever, and an answer that is lost or garbled would have the halt not sent. It is sent though its caller has given up on it.
    /// </summary>
    public async ValueTask AbortSlewAsync(CancellationToken cancellationToken)
    {
        var order = NextOrder();
        TryTakeMount(order);
        lock (_orders)
        {
            _newestAbort = Math.Max(_newestAbort, order);
        }
        await SendWithoutResponseAsync(QCommand, CancellationToken.None);
    }

    private static readonly ReadOnlyMemory<byte> CMCommand = "CM"u8.ToArray();
    /// <summary>
    /// Does not allow sync across the meridian
    /// </summary>
    /// <param name="ra"></param>
    /// <param name="dec"></param>
    /// <returns></returns>
    public async ValueTask SyncRaDecAsync(double ra, double dec, CancellationToken cancellationToken)
    {
        using var turn = await TakeTurnAsync(cancellationToken);
        var pointingState = await GetSideOfPierAsync(cancellationToken);
        if (pointingState is PointingState.Unknown)
        {
            throw new InvalidOperationException($"Cannot sync with unknown pointing state given {HoursToHMS(ra)},{DegreesToDMS(dec)}");
        }

        // Set target coordinates before syncing: :CM# uses the last :Sr/:Sd values
        await SetTargetRightAscensionAsync(ra, cancellationToken);
        await SetTargetDeclinationAsync(dec, cancellationToken);

        var response = await SendAndReceiveAsync(CMCommand, cancellationToken);

        if (response is not { Length: > 0 })
        {
            throw new InvalidOperationException($"Failed to sync {HoursToHMS(ra)},{DegreesToDMS(dec)}");
        }
    }

    public virtual ValueTask UnparkAsync(CancellationToken cancellationToken) => throw new InvalidOperationException("Unparking is not supported");

    protected override async Task<(bool Success, int ConnectionId, MountDeviceInfo DeviceInfo)> DoConnectDeviceAsync(CancellationToken cancellationToken)
    {
        ISerialConnection? serialDevice;
        try
        {
            if (await _device.ConnectSerialDeviceAsync(External, Logger, TimeProvider, encoding: _encoding, cancellationToken: cancellationToken) is { IsOpen: true } openedConnection)
            {
                // The connection's own bound is shorter than this protocol's slowest answer (an Autostar's :SC#), so it is
                // raised to ReplyTimeout: the driver's bound decides when a reply is lost, not the transport's default.
                openedConnection.ReplyTimeout = ReplyTimeout;
                serialDevice = openedConnection;
            }
            else
            {
                serialDevice = null;
            }
        }
        catch (Exception ex) when (ex is not Discovery.SerialPortTakenException)
        {
            serialDevice = null;
            Logger.LogError(ex, "Error when connecting to serial port {DeviceUri}", _device.DeviceUri);
        }

        if (serialDevice is not null)
        {
            return (true, CONNECTION_ID_EXCLUSIVE, new MountDeviceInfo(serialDevice));
        }
        else
        {
            return (false, CONNECTION_ID_UNKNOWN, default(MountDeviceInfo));
        }
    }

    protected override async Task<bool> DoDisconnectDeviceAsync(int connectionId, CancellationToken cancellationToken)
        => connectionId == CONNECTION_ID_EXCLUSIVE && _deviceInfo.SerialDevice is { } port && await port.CloseAfterExchangeAsync(cancellationToken);

    /// <inheritdoc/>
    protected override bool TransportIsLost => _deviceInfo.SerialDevice is not { CanExchange: true };

    private static readonly ReadOnlyMemory<byte> GVPCommand = "GVP"u8.ToArray();
    private static readonly ReadOnlyMemory<byte> GVNCommand = "GVN"u8.ToArray();
    protected override async ValueTask<bool> InitDeviceAsync(CancellationToken cancellationToken)
    {
        try
        {
            // Start from an empty command buffer whatever was sent before us, so the first :GVP# is read as itself.
            if (_deviceInfo.SerialDevice is { IsOpen: true } port)
            {
                using var @lock = await port.WaitAsync(cancellationToken);
                await ClearCommandBufferAsync(port, cancellationToken);
            }

            var name = await SendAndReceiveAsync(GVPCommand, cancellationToken);

            var fw = await SendAndReceiveAsync(GVNCommand, cancellationToken);

            if (name is not { } || fw is not { })
            {
                Logger.LogError("{Device} did not identify itself (:GVP# answered {Name}, :GVN# answered {Firmware}); giving the connect up",
                    _device.DisplayName, name ?? "nothing", fw ?? "nothing");
                return false;
            }

            _telescopeName = name;
            _telescopeFW = fw;

            if (!await TrySetHighPrecisionAsync(cancellationToken))
            {
                Logger.LogWarning("Failed to set high precision via :U#");
            }

            return true;
        }
        catch (Exception e)
        {
            Logger.LogError(e, "Failed to initialize mount");

            return false;
        }
    }

    private static readonly ReadOnlyMemory<byte> UCommand = "U"u8.ToArray();
    private async ValueTask<bool> TrySetHighPrecisionAsync(CancellationToken cancellationToken)
    {
        bool highPrecision;
        int tries = 0;
        do
        {
            (_, highPrecision) = await GetRightAscensionWithPrecisionAsync(target: false, cancellationToken);

            if (highPrecision)
            {
                return true;
            }
            else
            {
               await SendWithoutResponseAsync(UCommand, cancellationToken);
            }
        } while (!highPrecision && ++tries < 3);

        return false;
    }

    #region Serial I/O
    private static readonly ReadOnlyMemory<byte> Terminators = "#\0"u8.ToArray();

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    protected async ValueTask<string?> SendAndReceiveAsync(ReadOnlyMemory<byte> command, CancellationToken cancellationToken, TimeSpan? replyTimeout = null)
    {
        if (_deviceInfo.SerialDevice is { IsOpen: true } port)
        {
            using var @lock = await port.WaitAsync(cancellationToken);

            await SendAsync(port, command, cancellationToken);

            using var timeout = TimeProvider.CancelAfter(replyTimeout ?? ReplyTimeout);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
            var reply = await port.TryReadTerminatedAsync(Terminators, linked.Token);
            if (reply is null && !cancellationToken.IsCancellationRequested)
            {
                await RecoverFromLostReplyAsync(port, command, cancellationToken);
            }
            return reply;
        }

        ThrowIfConnectionLost();
        return null;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    protected async ValueTask<int> SendAndReceiveRawAsync(ReadOnlyMemory<byte> command, Memory<byte> response, CancellationToken cancellationToken)
    {
        if (_deviceInfo.SerialDevice is { IsOpen: true } port)
        {
            using var @lock = await port.WaitAsync(cancellationToken);

            await SendAsync(port, command, cancellationToken);

            using var timeout = TimeProvider.CancelAfter(ReplyTimeout);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
            var bytesRead = await port.TryReadTerminatedRawAsync(response, Terminators, linked.Token);
            if (bytesRead < 0 && !cancellationToken.IsCancellationRequested)
            {
                await RecoverFromLostReplyAsync(port, command, cancellationToken);
            }
            return bytesRead;
        }

        ThrowIfConnectionLost();
        return -1;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    protected async ValueTask<string?> SendAndReceiveExactlyAsync(ReadOnlyMemory<byte> command, int count, CancellationToken cancellationToken, Action? throwIfUnwanted = null)
    {
        if (_deviceInfo.SerialDevice is { IsOpen: true } port)
        {
            using var @lock = await port.WaitAsync(cancellationToken);

            throwIfUnwanted?.Invoke(); // with the port in its hand, so that nothing comes in between

            await SendAsync(port, command, cancellationToken);

            using var timeout = TimeProvider.CancelAfter(ReplyTimeout);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
            var reply = await port.TryReadExactlyAsync(count, linked.Token);
            if (reply is null && !cancellationToken.IsCancellationRequested)
            {
                await RecoverFromLostReplyAsync(port, command, cancellationToken);
            }
            return reply;
        }

        ThrowIfConnectionLost();
        return null;
    }

    /// <summary>
    /// How long any reply is waited for. A lost reply used to wait for ever on the caller's token, holding the port's
    /// lock, so one swallowed command hung a connect for good (#1898). Generous, but never for ever: an OnStep can be slow to boot, 4.24 was seen taking 2.5 s over a
    /// <c>:GP#</c>, and an Autostar's <c>:SC#</c> answers its "Updating planetary data" lines slowly. It runs on the
    /// driver's injected clock, as every timer does: a test of a lost reply advances its fake clock past it.
    /// </summary>
    internal static readonly TimeSpan ReplyTimeout = TimeSpan.FromSeconds(25);

    /// <summary>How long a bare <c>#</c> is given to produce whatever the controller answers to it.</summary>
    private static readonly TimeSpan ClearCommandBufferSettle = TimeSpan.FromMilliseconds(100);

    private static readonly ReadOnlyMemory<byte> BareTerminator = "#"u8.ToArray();

    /// <summary>
    /// Ends whatever partial command the controller is holding and drops what it answers. Bytes another program, or a
    /// discovery probe of another family, left behind (a Skywatcher <c>:e1\r</c>, bytes at a foreign baud) sit in an
    /// LX200 controller's command buffer until a <c>#</c>, so the next real command is read as part of them and
    /// answered with OnStep's unterminated <c>0</c>, or nothing. Assumes the port's lock is held.
    /// </summary>
    private async ValueTask ClearCommandBufferAsync(ISerialConnection port, CancellationToken cancellationToken)
    {
        port.DiscardInBuffer();
        await port.TryWriteAsync(BareTerminator, cancellationToken);
        await TimeProvider.SleepAsync(ClearCommandBufferSettle, cancellationToken);
        port.DiscardInBuffer();
    }

    private async ValueTask RecoverFromLostReplyAsync(ISerialConnection port, ReadOnlyMemory<byte> command, CancellationToken cancellationToken)
    {
        // The silence of a port that is gone is not the mount's, and there is no buffer to clear behind it.
        ThrowIfConnectionLost();
        Logger.LogWarning("No reply to :{Command}# from {Device} within {Timeout}; clearing the mount's command buffer",
            _encoding.GetString(command.Span), _device.DisplayName, ReplyTimeout);
        await ClearCommandBufferAsync(port, cancellationToken);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    protected async ValueTask SendWithoutResponseAsync(ReadOnlyMemory<byte> command, CancellationToken cancellationToken)
    {
        var port = OpenPort;
        using var @lock = await port.WaitAsync(cancellationToken);

        await SendAsync(port, command, cancellationToken);
    }

    /// <summary>Sends what sets the mount going and answers nothing, unless something newer has the mount.</summary>
    protected async ValueTask SendSlewAsync(ReadOnlyMemory<byte> command, int order, string what, CancellationToken cancellationToken)
    {
        var port = OpenPort;
        using var @lock = await port.WaitAsync(cancellationToken);
        if (!TryTakeMount(order))
        {
            throw Aborted(what);
        }
        await SendAsync(port, command, cancellationToken);
    }

    /// <summary>The port a command goes out on. Throws where there is none: a mount that is not connected takes no command.</summary>
    private ISerialConnection OpenPort
    {
        get
        {
            if (_deviceInfo.SerialDevice is { IsOpen: true } port)
            {
                return port;
            }
            ThrowIfConnectionLost();
            throw new InvalidOperationException("Mount is not connected");
        }
    }

    /// <summary>
    /// Assumes that port is checked for open state, and a lock is acquired.
    /// </summary>
    /// <param name="port"></param>
    /// <param name="command"></param>
    /// <param name="cancellationToken"></param>
    /// <returns></returns>
    /// <exception cref="InvalidOperationException"></exception>
    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    private async ValueTask SendAsync(ISerialConnection port, ReadOnlyMemory<byte> command, CancellationToken cancellationToken)
    {
        if (!Connected)
        {
            throw new InvalidOperationException("Mount is not connected");
        }

        if (!CanUnpark && !CanSetPark && await AtParkAsync(cancellationToken))
        {
            throw new InvalidOperationException("Mount is parked, but it is not possible to unpark it");
        }

        using var raw = ArrayPoolHelper.Rent<byte>(command.Length + 2);

        raw[0] = (byte)':';
        command.Span.CopyTo(raw.AsSpan(1));
        raw[^1] = (byte)'#';

        if (!await port.TryWriteAsync(raw, cancellationToken))
        {
            ThrowIfConnectionLost();
            throw new InvalidOperationException($"Failed to send raw message {_encoding.GetString(raw)}");
        }
    }
    #endregion
}
