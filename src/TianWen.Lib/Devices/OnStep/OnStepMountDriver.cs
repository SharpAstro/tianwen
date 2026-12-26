using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Astrometry.SOFA;
using TianWen.Lib.Connections;

namespace TianWen.Lib.Devices.OnStep;

/// <summary>
/// OnStep / OnStepX mount driver. Extends the LX200 base with OnStep's richer
/// command set: <c>:GU#</c> bundled status, <c>:Gm#</c> hardware pier-side,
/// <c>:hR#</c> unpark, <c>:hQ#</c> set-park, <c>:Te#</c>/<c>:Td#</c> tracking
/// enable/disable with response, and the <c>:TK#</c>/<c>:TS#</c> King/Solar
/// tracking rates.
///
/// Generic over <typeparamref name="TDevice"/> to mirror the LX200 base class
/// pattern: lets <see cref="Fake.FakeOnStepMountDriver"/> subclass with
/// <c>FakeDevice</c> while production uses <see cref="OnStepDevice"/>.
/// </summary>
internal class OnStepMountDriver<TDevice>(TDevice device, IServiceProvider serviceProvider)
    // IMountDriver again so its default members this class defines (GetAxisAngleAsync) are the interface's: a public
    // method of the same name on a class that does not list the interface is never called through it.
    : MeadeLX200ProtocolMountDriverBase<TDevice>(device, serviceProvider), IMountDriver
    where TDevice : DeviceBase
{
    // OnStep advertises native park / unpark / set-park
    public override bool CanSetPark => true;
    public override bool CanUnpark => true;

    // OnStep supports Sidereal, Lunar, Solar (`:TS#`) and King (`:TK#`) tracking rates.
    public override IReadOnlyList<TrackingSpeed> TrackingSpeeds =>
        [TrackingSpeed.Sidereal, TrackingSpeed.Lunar, TrackingSpeed.Solar, TrackingSpeed.King];

    private static readonly ReadOnlyMemory<byte> TQCommand = "TQ"u8.ToArray();
    private static readonly ReadOnlyMemory<byte> TLCommand = "TL"u8.ToArray();
    private static readonly ReadOnlyMemory<byte> TSCommand = "TS"u8.ToArray();
    private static readonly ReadOnlyMemory<byte> TKCommand = "TK"u8.ToArray();
    public override ValueTask SetTrackingSpeedAsync(TrackingSpeed value, CancellationToken cancellationToken)
    {
        var speed = value switch
        {
            TrackingSpeed.Sidereal => TQCommand,
            TrackingSpeed.Lunar => TLCommand,
            TrackingSpeed.Solar => TSCommand,
            TrackingSpeed.King => TKCommand,
            _ => throw new ArgumentException($"Tracking speed {value} is not supported by OnStep", nameof(value))
        };

        return SendWithoutResponseAsync(speed, cancellationToken);
    }

    /// <summary>
    /// The move rates offered: from a quarter of sidereal, the slowest OnStep's own steps go, to the mount's own top speed,
    /// read on connect (<see cref="ReadFastestMoveAsync"/>), or 48x where it cannot be read. A move asks for its rate
    /// exactly (<see cref="MoveRateCommandFor"/>), so anything between is run as asked.
    /// </summary>
    internal const double SlowestMoveSidereal = 0.25, FallbackFastestMoveSidereal = 48;

    private double _fastestMoveDegPerSec = MountJog.RateDegPerSec(FallbackFastestMoveSidereal);

    public override bool CanMoveAxis(TelescopeAxis axis) => axis is TelescopeAxis.Primary or TelescopeAxis.Seconary;

    public override IReadOnlyList<AxisRate> AxisRates(TelescopeAxis axis) => CanMoveAxis(axis)
        ? [new AxisRate(MountJog.RateDegPerSec(SlowestMoveSidereal), Volatile.Read(ref _fastestMoveDegPerSec))]
        : [];

    private static readonly ReadOnlyMemory<byte> GXE6Command = "GXE6"u8.ToArray();
    private static readonly ReadOnlyMemory<byte> GX92Command = "GX92"u8.ToArray();

    /// <summary>How long the two optional configuration reads wait: a firmware that does not know them is not a lost reply.</summary>
    private static readonly TimeSpan ConfigurationReplyTimeout = TimeSpan.FromSeconds(2);

    /// <summary>
    /// The mount's top slew speed in degrees a second, as the ASCOM OnStep driver works it out on connect (3.18):
    /// <c>1000000 / :GX92# / :GXE6# / 240</c>, the configured top rate (microseconds a step) over the steps a second. It
    /// was 1.88 on the TeeSeek, N.I.N.A.'s jog speed. Null when either is not answered or makes no sense.
    /// </summary>
    internal static double? FastestMoveDegPerSec(string? gxe6, string? gx92)
        => double.TryParse(gxe6, NumberStyles.Float, CultureInfo.InvariantCulture, out var stepsPerSecond) && stepsPerSecond > 0
            && double.TryParse(gx92, NumberStyles.Float, CultureInfo.InvariantCulture, out var microsecondsPerStep) && microsecondsPerStep >= 1
            && 1_000_000.0 / (int)microsecondsPerStep / stepsPerSecond / 240.0 is var degPerSec && degPerSec > 0 && double.IsFinite(degPerSec)
                ? degPerSec
                : null;

    private async ValueTask ReadFastestMoveAsync(CancellationToken cancellationToken)
    {
        var gxe6 = await SendAndReceiveAsync(GXE6Command, cancellationToken, ConfigurationReplyTimeout);
        var gx92 = gxe6 is null ? null : await SendAndReceiveAsync(GX92Command, cancellationToken, ConfigurationReplyTimeout);
        if (FastestMoveDegPerSec(gxe6, gx92) is { } fastest)
        {
            Volatile.Write(ref _fastestMoveDegPerSec, fastest);
            Logger.LogInformation("{Device} moves an axis at up to {Rate:F2} degrees a second ({Sidereal:F0}x sidereal)",
                _device.DisplayName, fastest, fastest / MountJog.RateDegPerSec(1));
        }
        else
        {
            Logger.LogInformation("{Device} did not give its top speed (:GXE6# {Gxe6}, :GX92# {Gx92}); moves stay at or below {Sidereal}x sidereal",
                _device.DisplayName, gxe6 ?? "nothing", gx92 ?? "nothing", FallbackFastestMoveSidereal);
        }
    }

    /// <summary>
    /// <c>:RAd.dddddddd#</c> or <c>:REd.dddddddd#</c>, the axis's rate in degrees a second, as the ASCOM OnStep driver
    /// sets it (<c>MoveAxis</c>, 3.18). The step rates <c>:R0#</c> to <c>:R9#</c> did not move the TeeSeek's 4.24 at all.
    /// </summary>
    protected override ReadOnlyMemory<byte> MoveRateCommandFor(TelescopeAxis axis, double rateDegPerSec)
        => System.Text.Encoding.ASCII.GetBytes(string.Create(CultureInfo.InvariantCulture,
            $"{(axis is TelescopeAxis.Primary ? "RA" : "RE")}{rateDegPerSec:0.00000000}"));

    /// <summary>
    /// Connects as the LX200 base does, then sets the mount's clock from ours. OnStep has no clock of its own to trust:
    /// the TeeSeek's sat 11 hours off (the site's UTC offset), so a goto to Venus high in the west was refused as below
    /// the horizon. A clock that cannot be set is logged, not a failed connect: the mount can still be read and moved.
    /// </summary>
    protected override async ValueTask<bool> InitDeviceAsync(CancellationToken cancellationToken)
    {
        if (!await base.InitDeviceAsync(cancellationToken))
        {
            return false;
        }

        try
        {
            await SetUTCDateAsync(TimeProvider.GetUtcNow().UtcDateTime, cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            Logger.LogError(ex, "{Device}: could not set the mount's clock; its gotos and limits are wrong until it is", _device.DisplayName);
        }

        try
        {
            await ReadFastestMoveAsync(cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            Logger.LogWarning(ex, "{Device}: could not read its top speed; moves stay at or below {Sidereal}x sidereal", _device.DisplayName, FallbackFastestMoveSidereal);
        }
        return true;
    }

    private static readonly ReadOnlyMemory<byte> SCCommandPrefix = "SC"u8.ToArray();
    private static readonly ReadOnlyMemory<byte> SLCommandPrefix = "SL"u8.ToArray();

    /// <summary>
    /// Sets OnStep's date and time. The UTC offset comes first: the site's civil offset at <paramref name="value"/>,
    /// daylight saving included (<see cref="Transform.TryGetUtcOffset"/> from the mount's own site), sent as <c>:SG</c>
    /// when the mount's (<c>:GG#</c>, Meade's hours ADDED to local time to give UTC) differs, so the mount's local clock
    /// follows the season: the bench TeeSeek kept +10 h through Melbourne's summer, an hour behind the wall clock. A
    /// site whose zone cannot be resolved, or an offset OnStep cannot hold (it takes whole hours and :30 / :45 only),
    /// keeps the mount's. Then the local time that offset implies goes as <c>:SC</c> then <c>:SL</c>, each acknowledged
    /// by one byte, <c>1</c> valid and <c>0</c> invalid, as the Meade document has it. Only UTC matters to gotos and
    /// limits. Whatever follows <c>:SC</c>'s ack (Meade's "Updating Planetary Data" lines) is discarded. Then the clock
    /// is read back, and a mount more than a minute out is a warning.
    /// </summary>
    public override async ValueTask SetUTCDateAsync(DateTime value, CancellationToken cancellationToken)
    {
        if (value.Kind is not DateTimeKind.Utc)
        {
            throw new ArgumentException($"The mount's clock is set from a UTC time, not {value.Kind}", nameof(value));
        }

        var mountOffset = await GetUtcCorrectionAsync(cancellationToken);
        if (await SiteUtcCorrectionAsync(value, cancellationToken) is { } siteOffset && siteOffset != mountOffset)
        {
            await SetAndCheckAsync(SGCommandPrefix, FormatUtcCorrection(siteOffset), "UTC offset", cancellationToken);
            mountOffset = siteOffset;
        }
        var local = value - mountOffset;

        await SetAndCheckAsync(SCCommandPrefix, local.ToString("MM/dd/yy", CultureInfo.InvariantCulture), "date", cancellationToken);
        if (_deviceInfo.SerialDevice is { IsOpen: true } port)
        {
            using var @lock = await port.WaitAsync(cancellationToken);
            await TimeProvider.SleepAsync(TimeSpan.FromMilliseconds(100), cancellationToken);
            port.DiscardInBuffer();
        }
        await SetAndCheckAsync(SLCommandPrefix, local.ToString("HH:mm:ss", CultureInfo.InvariantCulture), "time", cancellationToken);
        TimeIsSetByUs = true;

        if (await TryGetUTCDateFromMountAsync(cancellationToken) is { } mountUtc
            && Math.Abs((mountUtc - value).TotalSeconds) > 60)
        {
            Logger.LogWarning("{Device}'s clock reads {MountUtc:u} UTC right after being set to {Utc:u}", _device.DisplayName, mountUtc, value);
        }
        else
        {
            Logger.LogInformation("{Device}'s clock set to {Utc:u} UTC (its local {Local:HH:mm:ss}, its UTC offset {Offset} h)", _device.DisplayName, value, local, mountOffset.TotalHours);
        }
    }

    private static readonly ReadOnlyMemory<byte> SGCommandPrefix = "SG"u8.ToArray();

    /// <summary>
    /// The site's civil offset at <paramref name="utc"/> in Meade's sense (hours ADDED to local time to give UTC, so
    /// Melbourne's summer +11 h is -11), from the mount's own coordinates; null when the zone cannot be resolved or
    /// OnStep's <c>:SG</c> cannot hold it (whole hours and :30 / :45 only, within 24 h).
    /// </summary>
    private async ValueTask<TimeSpan?> SiteUtcCorrectionAsync(DateTime utc, CancellationToken cancellationToken)
    {
        double latitude, longitude;
        try
        {
            latitude = await GetSiteLatitudeAsync(cancellationToken);
            longitude = await GetSiteLongitudeAsync(cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            // The offset is a nicety for the mount's own clock readout; a site it will not tell must not cost the clock.
            Logger.LogWarning(ex, "{Device}: could not read its site, so its UTC offset is left as it is", _device.DisplayName);
            return null;
        }
        if (!Transform.TryGetUtcOffset(latitude, longitude, utc, out var civil))
        {
            return null;
        }
        var correction = -civil;
        return Math.Abs(correction.TotalHours) <= 24 && correction.Minutes is 0 or 30 or -30 or 45 or -45 && correction.Seconds is 0
            ? correction
            : null;
    }

    /// <summary>OnStep's <c>:SGsHH[:MM]#</c> argument: always signed, minutes only when not whole (:30 or :45).</summary>
    internal static string FormatUtcCorrection(TimeSpan correction)
    {
        var sign = correction < TimeSpan.Zero ? '-' : '+';
        var magnitude = correction.Duration();
        var hours = ((int)magnitude.TotalHours).ToString("00", CultureInfo.InvariantCulture);
        return magnitude.Minutes is 0 ? $"{sign}{hours}" : $"{sign}{hours}:{magnitude.Minutes:00}";
    }

    private async ValueTask SetAndCheckAsync(ReadOnlyMemory<byte> prefix, string argument, string what, CancellationToken cancellationToken)
    {
        var command = new byte[prefix.Length + argument.Length];
        prefix.Span.CopyTo(command);
        System.Text.Encoding.ASCII.GetBytes(argument, command.AsSpan(prefix.Length));

        var ack = await SendAndReceiveExactlyAsync(command, 1, cancellationToken);
        if (ack is not "1")
        {
            throw new InvalidOperationException($"{_device.DisplayName} refused the {what} :{System.Text.Encoding.ASCII.GetString(command)}#, answering {ack ?? "nothing"}");
        }
    }

    /// <summary>
    /// OnStep answers a refused <c>:MS#</c> with the digit alone, no message: waiting for Meade's <c>#</c>-terminated
    /// message held the port's lock for good, and the mount read "busy" until the node restarted.
    /// </summary>
    protected override ValueTask<string?> ReadSlewRefusalMessageAsync(ISerialConnection port, CancellationToken cancellationToken)
        => ValueTask.FromResult<string?>(null);

    /// <summary>OnStep's <c>:MS#</c> codes, from its command reference.</summary>
    protected override string DescribeSlewRefusal(byte reasonCode, string? reasonMessage) => reasonCode switch
    {
        1 => "below the horizon limit",
        2 => "above the overhead limit",
        3 => "the controller is in standby",
        4 => "the mount is parked",
        5 => "a goto is already in progress",
        6 => "outside the limits (Dec, under-pole or meridian)",
        7 => "a hardware fault",
        8 => "the mount is already moving",
        _ => $"an unspecified error ({reasonCode})"
    };

    private static readonly ReadOnlyMemory<byte> TeCommand = "Te"u8.ToArray();
    private static readonly ReadOnlyMemory<byte> TdCommand = "Td"u8.ToArray();
    protected override async ValueTask SendTrackingAsync(bool tracking, CancellationToken cancellationToken)
    {
        // OnStep :Te# / :Td# return "0" or "1". 1 = success, 0 = failure.
        var response = await SendAndReceiveExactlyAsync(tracking ? TeCommand : TdCommand, 1, cancellationToken);
        if (response is not "1")
        {
            throw new InvalidOperationException($"OnStep refused tracking={tracking}, response={response ?? "<null>"}");
        }
    }

    public override async ValueTask<bool> IsTrackingAsync(CancellationToken cancellationToken)
    {
        var status = await GetStatusAsync(cancellationToken);
        return status.IsTracking;
    }

    public override async ValueTask<bool> IsSlewingAsync(CancellationToken cancellationToken)
    {
        var status = await GetStatusAsync(cancellationToken);
        return status.IsGotoInProgress;
    }

    /// <inheritdoc/>
    public override bool CanSayItIsParked => true;

    public override async ValueTask<bool> AtParkAsync(CancellationToken cancellationToken)
    {
        var status = await GetStatusAsync(cancellationToken);
        return status.IsParked;
    }

    /// <summary><c>:GU#</c>'s <c>H</c>, the flag <see cref="FindHomeAsync"/> waits for: the base's plain false read a mount
    /// standing at home as away from it.</summary>
    public override async ValueTask<bool> AtHomeAsync(CancellationToken cancellationToken)
    {
        var status = await GetStatusAsync(cancellationToken);
        return status.IsAtHome;
    }

    private static readonly ReadOnlyMemory<byte> GmCommand = "Gm"u8.ToArray();
    /// <summary><c>:Gm#</c> is the controller's own answer, not a derivation.</summary>
    public override PointingStateSource PointingStateSource => PointingStateSource.Measured;

    public override async ValueTask<PointingState> GetSideOfPierAsync(CancellationToken cancellationToken)
    {
        // OnStep :Gm# returns single char: 'N' (none/parked/unaligned), 'E' (pier east), 'W' (pier west).
        var response = await SendAndReceiveAsync(GmCommand, cancellationToken);

        return response switch
        {
            "E" => PointingState.Normal,           // counterweight east, OTA looking west of meridian
            "W" => PointingState.ThroughThePole,   // counterweight west, OTA looking east of meridian
            _ => PointingState.Unknown
        };
    }

    private static readonly ReadOnlyMemory<byte> ParkCommand = "hP"u8.ToArray();
    private static readonly ReadOnlyMemory<byte> UnparkCommand = "hR"u8.ToArray();
    private static readonly ReadOnlyMemory<byte> SetParkCommand = "hQ"u8.ToArray();

    /// <summary>
    /// Park polling cadence: picked to match the base IsSlewingAsync ~250 ms cadence
    /// so a Park then poll-loop does not flood the serial line.
    /// </summary>
    private static readonly TimeSpan ParkPollInterval = TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// Park-completion timeout. OnStep parks typically complete within 10-20 s for a
    /// nearby home position; allow generous headroom for far-from-home parks, as much as
    /// for the way home (<see cref="HomeTimeout"/>): a mount that slews at a degree a second
    /// needs more than a minute for a quarter turn, and its park read as failed.
    /// </summary>
    private static readonly TimeSpan ParkTimeout = TimeSpan.FromSeconds(240);

    /// <summary>The longest an unpark is waited for, which moves nothing.</summary>
    private static readonly TimeSpan UnparkTimeout = TimeSpan.FromSeconds(60);

    public override async ValueTask ParkAsync(CancellationToken cancellationToken = default)
    {
        var order = NextOrder();
        TryTakeMount(order); // a goto that is still being sent does not go out behind it
        // OnStep :hP# returns "1" = accepted, "0" = refused.
        var ack = await SendAndReceiveExactlyAsync(ParkCommand, 1, cancellationToken);
        if (ack is not "1")
        {
            throw new InvalidOperationException($"OnStep refused park request, response={ack ?? "<null>"}");
        }

        // The :hP# ack only means "park initiated" (the mount transitions to 'I' in :GU#).
        // Poll :GU# until the mount reports 'P' (parked) or 'F' (failed) or we time out.
        await WaitForParkStateAsync(parkedExpected: true, order, cancellationToken);
    }

    public override async ValueTask UnparkAsync(CancellationToken cancellationToken)
    {
        var ack = await SendAndReceiveExactlyAsync(UnparkCommand, 1, cancellationToken);
        if (ack is not "1")
        {
            throw new InvalidOperationException($"OnStep refused unpark request, response={ack ?? "<null>"}");
        }

        await WaitForParkStateAsync(parkedExpected: false, park: null, cancellationToken);
    }

    /// <summary>
    /// Sets the current position as the mount's park position via :hQ#.
    /// </summary>
    public override async ValueTask SetParkAsync(CancellationToken cancellationToken)
    {
        var ack = await SendAndReceiveExactlyAsync(SetParkCommand, 1, cancellationToken);
        if (ack is not "1")
        {
            throw new InvalidOperationException($"OnStep refused set-park request, response={ack ?? "<null>"}");
        }
    }

    /// <summary>
    /// Polls :GU# until the parked flag matches <paramref name="parkedExpected"/>.
    /// Throws on park-failed ('F') or timeout. Cooperates with FakeTimeProvider via
    /// <see cref="ITimeProvider.SleepAsync"/>.
    /// </summary>
    /// <param name="park">The number of a park, which an abort ends: the mount says "not parked" then and nothing of a failure (firmware 4.24, <c>MoveTo.ino</c>), and was waited for
    /// until the timeout.</param>
    private async ValueTask WaitForParkStateAsync(bool parkedExpected, int? park, CancellationToken cancellationToken)
    {
        var timeout = parkedExpected ? ParkTimeout : UnparkTimeout;
        var startTicks = TimeProvider.GetTimestamp();
        var timeoutTicks = startTicks + (long)(timeout.TotalSeconds * TimeProvider.TimestampFrequency);

        while (true)
        {
            var status = await GetStatusAsync(cancellationToken);

            if (status.IsParkFailed)
            {
                throw new InvalidOperationException("OnStep reported park failure (':GU#' contained 'F')");
            }

            if (status.IsParked == parkedExpected)
            {
                Logger.LogInformation("OnStep park transition complete: parked={Parked}", parkedExpected);
                return;
            }

            if (park is { } order && WasAborted(order))
            {
                throw Aborted("the park");
            }

            if (TimeProvider.GetTimestamp() > timeoutTicks)
            {
                throw new TimeoutException(
                    $"OnStep did not reach parked={parkedExpected} within {timeout.TotalSeconds:F0}s. Last status='{status.RawFlags}'");
            }

            await TimeProvider.SleepAsync(ParkPollInterval, cancellationToken);
        }
    }

    private static readonly ReadOnlyMemory<byte> HomeCommand = "hC"u8.ToArray();

    /// <summary>The longest a return home is waited for, the ASCOM OnStep driver's (<c>FindHome</c>, 3.18).</summary>
    private static readonly TimeSpan HomeTimeout = TimeSpan.FromSeconds(240);

    public override bool CanFindHome => true;

    /// <summary>
    /// <c>:hC#</c>, which answers nothing, then <c>:GU#</c> until it carries <c>H</c> (at home), as the ASCOM OnStep
    /// driver does it. A park failure (<c>F</c>), an abort or the timeout ends it with an error. A mount that slews refuses <c>:hC#</c> without a word (firmware 4.24, <c>Home.ino</c>),
    /// so it is not sent there.
    /// </summary>
    public override async ValueTask FindHomeAsync(CancellationToken cancellationToken)
    {
        var order = NextOrder();
        using (await TakeTurnAsync(cancellationToken))
        {
            var before = await GetStatusAsync(cancellationToken);
            if (before.IsParked)
            {
                throw new InvalidOperationException($"{_device.DisplayName} is parked; unpark it before sending it home");
            }
            if (before.IsGotoInProgress)
            {
                throw new InvalidOperationException($"{_device.DisplayName} cannot be sent home while a slew is still ongoing");
            }

            await SendSlewAsync(HomeCommand, order, "going home", cancellationToken);
        }

        var timeoutTicks = TimeProvider.GetTimestamp() + (long)(HomeTimeout.TotalSeconds * TimeProvider.TimestampFrequency);
        while (true)
        {
            await TimeProvider.SleepAsync(ParkPollInterval, cancellationToken);
            var status = await GetStatusAsync(cancellationToken);
            if (status.IsAtHome)
            {
                Logger.LogInformation("{Device} is at home", _device.DisplayName);
                return;
            }
            if (WasAborted(order))
            {
                throw Aborted("going home");
            }
            if (status.IsParkFailed)
            {
                throw new InvalidOperationException($"{_device.DisplayName} reported a failure going home (':GU#' {status.RawFlags})");
            }
            if (TimeProvider.GetTimestamp() > timeoutTicks)
            {
                throw new TimeoutException($"{_device.DisplayName} did not reach home within {HomeTimeout.TotalSeconds:F0} s; last status '{status.RawFlags}'");
            }
        }
    }

    private static readonly ReadOnlyMemory<byte> GX42Command = "GX42"u8.ToArray();
    private static readonly ReadOnlyMemory<byte> GX43Command = "GX43"u8.ToArray();

    /// <inheritdoc/>
    /// <remarks>
    /// <para>OnStep's <c>:GX42#</c> / <c>:GX43#</c> ("absolute Axis1/Axis2 angle in degrees", its <c>getEnc</c>): the axis's
    /// step count plus its index (what syncs and alignment shift), over steps per degree. Not an encoder despite the
    /// name: a count of what the motor was told to do. Its frame (<c>Coord.h</c>, <c>Globals.h</c>) puts a German
    /// mount's home at axis 1 = 90 and axis 2 = +90 north, -90 south; on its pier side East axis 1 is the instrument
    /// HA in degrees and axis 2 the Dec, on West axis 1 is HA + 180 and axis 2 is 180 - Dec (north) or -180 - Dec
    /// (south), which is how OnStep tells the sides apart (|axis 2| &gt; 90 is West).</para>
    ///
    /// <para>So the primary angle from home is axis 1 - 90 on either side, and grows with tracking in both hemispheres,
    /// since axis 1 is HA-like there and OnStep turns the motor the hemisphere's way itself. The secondary is axis 2's
    /// home less axis 2 (90 - axis 2 north, -90 - axis 2 south), the SkyWatcher driver's number for the same pose:
    /// positive on OnStep's East in the north, NEGATIVE on it in the south, where the SkyWatcher driver names that half
    /// through the pole while <see cref="GetSideOfPierAsync"/> reads OnStep's East as Normal. A mechanical angle has to
    /// be one number whichever driver reads it; the pier-side names are the drivers' own. Measured on the bench TeeSeek 11
    /// (OnStep 4.24s, Melbourne) on 2026-11-02: axis 1 rose 15.2 degrees an hour from 90.0 at a power-on at home, and
    /// axis 2 read -89.99986. The northern sign is derived from OnStep's source, not yet seen on a mount.</para>
    ///
    /// <para>This is what makes the meridian limit work at home: there the tube lies along the polar axis, so OnStep's
    /// RA and Dec hold still however far the head turns (it reported HA 11.975 h through 55 minutes of tracking), while
    /// axis 1 follows the head. Alt-az has no such axes.</para>
    /// </remarks>
    public async ValueTask<double?> GetAxisAngleAsync(TelescopeAxis axis, CancellationToken cancellationToken)
    {
        var command = axis switch
        {
            TelescopeAxis.Primary => GX42Command,
            TelescopeAxis.Seconary => GX43Command,
            _ => default
        };
        if (command.IsEmpty || await GetAlignmentAsync(cancellationToken) is AlignmentMode.AltAz)
        {
            return null;
        }

        if (await ReadAxisDegreesAsync(command, cancellationToken) is not { } degrees)
        {
            return null;
        }

        return axis is TelescopeAxis.Primary
            ? FoldDegrees(degrees - 90.0)
            : FoldDegrees((await IsSouthernHemisphereAsync(cancellationToken) ? -90.0 : 90.0) - degrees);
    }

    /// <summary>
    /// The hour angle, from the RA AXIS within <see cref="MountGoto.PoleToleranceDegrees"/> of a pole, as the SkyWatcher
    /// driver's always is: 6 h at home, rising with tracking. Elsewhere the base's sidereal time less OnStep's RA.
    /// </summary>
    /// <remarks>
    /// Near a pole OnStep's RA cannot say where the RA axis is: the tube lies along it, so its pointing holds still however
    /// far the head turns, and at home OnStep reports the unrefracted place, ~79 arcsec below the pole, which reads HA 12 h
    /// through hours of tracking (the bench TeeSeek, 2026-11-02). Every hour angle names the same pointing there, so the
    /// axis's is as true as any and the only one that moves. On OnStep's East axis 1 is the instrument HA in degrees, on
    /// West it is HA + 180 (<see cref="GetAxisAngleAsync"/>). Alt-az, or an axis that cannot be read, keeps the base's.
    /// </remarks>
    public override async ValueTask<double> GetHourAngleAsync(CancellationToken cancellationToken)
    {
        if (Math.Abs(await GetDeclinationAsync(cancellationToken)) >= 90.0 - MountGoto.PoleToleranceDegrees
            && await GetAlignmentAsync(cancellationToken) is not AlignmentMode.AltAz
            && await ReadAxisDegreesAsync(GX42Command, cancellationToken) is { } axis1
            && await ReadAxisDegreesAsync(GX43Command, cancellationToken) is { } axis2)
        {
            var throughThePole = Math.Abs(axis2) > 90.0;
            return CoordinateUtils.ConditionHA((throughThePole ? axis1 - 180.0 : axis1) / 15.0);
        }

        return await base.GetHourAngleAsync(cancellationToken);
    }

    /// <summary>OnStep answers <c>:GW#</c> as <c>[mount][tracking][alignment]#</c>, terminated (its <c>Command.ino</c>).</summary>
    protected override bool AlignmentReplyIsTerminated => true;

    private async ValueTask<double?> ReadAxisDegreesAsync(ReadOnlyMemory<byte> command, CancellationToken cancellationToken)
        => double.TryParse(await SendAndReceiveAsync(command, cancellationToken), NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var degrees)
            ? degrees
            : null;

    /// <summary>Folds an angle into (-180, 180].</summary>
    private static double FoldDegrees(double degrees)
    {
        degrees = ((degrees + 180.0) % 360.0 + 360.0) % 360.0 - 180.0;
        return degrees == -180.0 ? 180.0 : degrees;
    }

    private static readonly ReadOnlyMemory<byte> GUCommand = "GU"u8.ToArray();
    /// <summary>
    /// Reads the OnStep :GU# bundled status word. Cheap (one round trip) and the
    /// authoritative source for tracking / slewing / parking / pulse-guide state.
    /// </summary>
    private async ValueTask<OnStepStatus> GetStatusAsync(CancellationToken cancellationToken)
    {
        var response = await SendAndReceiveAsync(GUCommand, cancellationToken)
            ?? throw new InvalidOperationException("OnStep :GU# returned no response");
        return new OnStepStatus(response);
    }

    /// <summary>
    /// Decoded view over the OnStep :GU# status word. The response is a free-form
    /// concatenated string of single-character flags; we use case-sensitive
    /// substring tests because OnStep deliberately uses upper/lower case to
    /// distinguish opposite states (e.g. 'P' parked vs 'p' not parked,
    /// 'N' no goto vs 'n' not tracking).
    /// </summary>
    private readonly struct OnStepStatus(string flags)
    {
        public string RawFlags { get; } = flags;

        // OnStep emits 'n' when not tracking; otherwise the tracking-rate symbol
        // ('(' lunar, 'O' solar, 'k' king, none for sidereal) appears.
        public bool IsTracking => !RawFlags.Contains('n', StringComparison.Ordinal);

        // 'N' = no goto in progress; absence means a slew is happening.
        public bool IsGotoInProgress => !RawFlags.Contains('N', StringComparison.Ordinal);

        public bool IsParked => RawFlags.Contains('P', StringComparison.Ordinal);
        public bool IsAtHome => RawFlags.Contains('H', StringComparison.Ordinal);
        public bool IsParking => RawFlags.Contains('I', StringComparison.Ordinal);
        public bool IsParkFailed => RawFlags.Contains('F', StringComparison.Ordinal);
    }
}
