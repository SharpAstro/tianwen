using Microsoft.Extensions.Logging;
using System;
using System.Collections.Concurrent;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Astrometry.SOFA;
using TianWen.Lib.Devices;

namespace TianWen.Lib.Sequencing;

/// <summary>
/// A run opens a device again whose connection is gone (<see cref="IDeviceDriver.ConnectionLost"/>), or that is not connected any more, in one place,
/// <see cref="OpenAgainAsync"/>: every resilient call and every poll goes through it (<c>docs/architecture/driver-resilience.md</c>, "A connection that is gone").
/// A device that is back is not always as the run left it. What could move the wrong way is looked at there, before anything is asked of it: where the mount
/// points, and what the focuser counts. The rest is put right where the run needs it: a camera's gain, offset and cooling as its next exposure starts
/// (<see cref="StartRunExposureAsync"/>), and a wheel's slot before that.
/// </summary>
internal partial record Session
{
    /// <summary>
    /// How long a device that did not open is left alone. A try can take half a minute, and the loops ask a camera for its picture every 100 ms.
    /// </summary>
    internal static readonly TimeSpan OpenAgainInterval = TimeSpan.FromSeconds(10);

    // The devices whose connection is gone: since when, when a try to open them last ended (null where the next one is due at once), and whether they
    // opened and did not say how they stand.
    private readonly ConcurrentDictionary<IDeviceDriver, (long Since, long? LastTry, bool IsMute)> _gone = new();

    private static bool IsThere(IDeviceDriver driver) => driver is { Connected: true, ConnectionLost: false };

    /// <summary>
    /// Opens the device again whose connection is gone, or that is not connected; done at once where nothing is wrong. One that does not open is logged and
    /// tried again <see cref="OpenAgainInterval"/> later, by whoever asks for it then, and fails what it is asked meanwhile.
    /// </summary>
    /// <exception cref="SessionFailedException">The mount is back and points somewhere else than it did: it was stopped, and the run ends.</exception>
    /// <exception cref="IOException">The device is back and has not said yet what it is asked before it is used.</exception>
    internal ValueTask OpenAgainAsync(IDeviceDriver driver, CancellationToken cancellationToken)
        => IsThere(driver) && !_gone.ContainsKey(driver) ? ValueTask.CompletedTask : OpenGoneAsync(driver, cancellationToken);

    /// <summary><see cref="OpenAgainAsync"/>, for a caller that can do without the device: false where it is still gone.</summary>
    private async ValueTask<bool> IsThereAsync(IDeviceDriver driver, CancellationToken cancellationToken)
    {
        await OpenAgainAsync(driver, cancellationToken).ConfigureAwait(false);
        return IsThere(driver);
    }

    /// <summary>False for a device that is still gone, or is back and has not said yet what it is looked at for (<see cref="LookAtWhatIsBackAsync"/>).</summary>
    private bool IsLookedAt(IDeviceDriver driver) => !_gone.ContainsKey(driver);

    /// <summary>Has whoever asks for the device next try to open it, however short ago the last try was: for the run's last word to it.</summary>
    private void TryAtOnce(IDeviceDriver driver)
    {
        if (_gone.TryGetValue(driver, out var gone))
        {
            _gone[driver] = gone with { LastTry = null };
        }
    }

    private async ValueTask OpenGoneAsync(IDeviceDriver driver, CancellationToken cancellationToken)
    {
        var isKnown = _gone.TryGetValue(driver, out var gone);
        if (!isKnown)
        {
            // One fault for the loss, however many tries it takes to get over it: they add up to the end of the night (TryFindEscalatedDriver).
            OnDriverReconnect(driver);
            gone.Since = _timeProvider.GetTimestamp();
        }
        // One that somebody else opened meanwhile is looked at now.
        else if (gone.LastTry is { } lastTry && _timeProvider.GetElapsedTime(lastTry) < OpenAgainInterval && (gone.IsMute || !IsThere(driver)))
        {
            if (IsThere(driver))
            {
                throw new IOException($"{driver.Name} is back, and has not said yet how it stands");
            }
            return;
        }

        var isBack = false;
        SessionFailedException? endsTheRun = null;
        try
        {
            if (IsThere(driver) || await ConnectAgainAsync(driver, isFirstTry: !isKnown, cancellationToken).ConfigureAwait(false))
            {
                endsTheRun = await LookAtWhatIsBackAsync(driver, cancellationToken).ConfigureAwait(false);
                isBack = true;
            }
        }
        finally
        {
            if (isBack)
            {
                _gone.TryRemove(driver, out _);
            }
            else
            {
                // From the end of the try, which can take longer than the interval.
                _gone[driver] = (gone.Since, _timeProvider.GetTimestamp(), IsMute: IsThere(driver));
            }
        }

        if (isBack)
        {
            _logger.LogInformation("{Device} is connected again, after {Elapsed}.", driver.Name, _timeProvider.GetElapsedTime(gone.Since));
            if (endsTheRun is not null)
            {
                _logger.LogError("{Reason}", endsTheRun.Message);
                throw endsTheRun;
            }
        }
    }

    /// <summary>One try. That it failed is said once, and then in detail: the tries go on for as long as the run waits for the device.</summary>
    private async ValueTask<bool> ConnectAgainAsync(IDeviceDriver driver, bool isFirstTry, CancellationToken cancellationToken)
    {
        Exception? failure = null;
        try
        {
            await driver.ConnectAsync(cancellationToken).ConfigureAwait(false);
            if (IsThere(driver))
            {
                return true;
            }
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            failure = ex;
        }

        _logger.Log(isFirstTry ? LogLevel.Warning : LogLevel.Debug, failure, "{Device} does not open again, and is tried every {Interval}: {Reason}",
            driver.Name, OpenAgainInterval, failure?.Message ?? "it says that it is not connected");
        return false;
    }

    /// <summary>
    /// What a device that is back is looked at for, before anything else is asked of it. Null where the run can go on with it, else why it ends. A device that does
    /// not answer here throws, and is looked at again before it is used.
    /// </summary>
    private async ValueTask<SessionFailedException?> LookAtWhatIsBackAsync(IDeviceDriver driver, CancellationToken cancellationToken)
    {
        if (ReferenceEquals(driver, Setup.Mount.Driver))
        {
            return await LookWhereTheMountPointsAsync(Setup.Mount.Driver, cancellationToken).ConfigureAwait(false);
        }
        if (driver is IFocuserDriver focuser)
        {
            await LookWhatTheFocuserCountsAsync(focuser, cancellationToken).ConfigureAwait(false);
            return null;
        }
        foreach (var telescope in Setup.Telescopes)
        {
            if (ReferenceEquals(driver, telescope.Camera.Driver))
            {
                await SetReadoutModeOfProfileAsync(telescope.Camera, cancellationToken).ConfigureAwait(false);
            }
        }
        return null;
    }

    #region Where the mount points

    /// <summary>
    /// Where the mount stood when it last said so, or where it was sent: right ascension in hours and declination in degrees, both in its own epoch.
    /// </summary>
    internal sealed record MountPlace(double Ra, double Dec, long At)
    {
        private const double ToleranceDeg = 1.0;

        /// <summary>
        /// Whether a mount that was here, <paramref name="ago"/>, and was sent nowhere since can say that it points at <paramref name="ra"/> and
        /// <paramref name="dec"/>. Tracking it keeps its right ascension, and standing still it gains as much as the time that has gone by. Near a pole little on the
        /// sky is much in right ascension.
        /// </summary>
        public bool CanBe(double ra, double dec, TimeSpan ago)
        {
            var toleranceHours = Math.Min(15.0, ToleranceDeg / Math.Max(Math.Cos(double.DegreesToRadians(dec)), 0.01)) * Constants.DEG2HOURS;
            var gained = CoordinateUtils.ConditionHA(ra - Ra);
            return Math.Abs(dec - Dec) <= ToleranceDeg
                && gained >= -toleranceHours
                && gained <= ago.TotalHours * Constants.SIDEREAL_HOURS_PER_SOLAR_HOUR + toleranceHours;
        }
    }

    // As the poll last read it (PollDeviceStatesAsync), and as the run last sent it off.
    private MountPlace? _mountStood;
    private MountPlace? _mountSentTo;

    // How often the mount was opened again: a goto that finds another number at its end asks whether it got there.
    private int _mountOpenings;

    /// <summary>The mount stands at a place, or slews past it: what a look after a lost connection compares with.</summary>
    private void NoteMountStood(double ra, double dec)
    {
        if (double.IsFinite(ra) && double.IsFinite(dec))
        {
            _mountStood = new MountPlace(ra, dec, _timeProvider.GetTimestamp());
        }
    }

    /// <summary>
    /// A place in J2000 as the mount has it in its own epoch, for a mount that is about to be sent there or was synced there. Best effort: null where it cannot be
    /// said, and what is not known is not compared with.
    /// </summary>
    private async ValueTask<MountPlace?> MountPlaceOfAsync(double raJ2000, double decJ2000, CancellationToken cancellationToken)
    {
        MountPlace? place = null;
        await CatchAsync(async ValueTask (CancellationToken ct) =>
        {
            if (await TryGetTransformAsync(ct).ConfigureAwait(false) is { } transform
                && await Setup.Mount.Driver.TryTransformJ2000ToMountNativeAsync(transform, raJ2000, decJ2000, updateTime: false, ct).ConfigureAwait(false) is { } native)
            {
                place = new MountPlace(native.RaMount, native.DecMount, _timeProvider.GetTimestamp());
            }
        }, cancellationToken).ConfigureAwait(false);
        return place;
    }

    /// <summary>The run is about to send the mount to an hour angle and a declination.</summary>
    private void NoteMountSentTo(double hourAngle, double dec)
        => _mountSentTo = Site is { } site
            ? new MountPlace(CoordinateUtils.ConditionRA(SiteContext.ComputeLST(_timeProvider.GetUtcNow(), site.Longitude) - hourAngle), dec, _timeProvider.GetTimestamp())
            : null;

    /// <summary>
    /// Whether the mount points where the run last sent it, for a goto on whose way it was opened again: a driver can stop a goto it finds under way, and a mount
    /// that stands still is no sign that it arrived.
    /// </summary>
    private async ValueTask<bool> StandsWhereItWasSentAsync(CancellationToken cancellationToken)
    {
        var mount = Setup.Mount.Driver;
        return _mountSentTo is not { } sent
            || sent.CanBe(
                await mount.ReadStatusAsync(mount.GetRightAscensionAsync, cancellationToken).ConfigureAwait(false),
                await mount.ReadStatusAsync(mount.GetDeclinationAsync, cancellationToken).ConfigureAwait(false),
                _timeProvider.GetElapsedTime(sent.At));
    }

    /// <summary>
    /// A controller that was started again takes the place it stands at for its home, or for where it was parked, and a goto from there takes the telescope
    /// anywhere, the pier included. So one that is back has to point where it stood, or where it was sent, or still be on its way: only a controller that ran on
    /// knows either. Where it does not, its tracking is stopped and the run ends, and nothing moves it any more (<see cref="MountEndsTheRun"/>), a park least of all.
    /// </summary>
    private async ValueTask<SessionFailedException?> LookWhereTheMountPointsAsync(IMountDriver mount, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _mountOpenings);

        // A mount the run told to park, and that says it is parked, is where it was sent: the link can drop on the way there, and nothing moves it after that.
        if (_mountSentToPark && await mount.ReadStatusAsync(mount.AtParkAsync, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        // One without goto is sent nowhere. One whose driver notices it refuses every move itself, and is asked about (ResolveMountPositionLossAsync).
        if (!MountPointsWithoutGoto && !mount.NoticesPositionLoss && _mountStood is { } stood)
        {
            // Plain reads: a resilient one of the run's would come back here.
            if (await mount.ReadStatusAsync(mount.IsSlewingAsync, cancellationToken).ConfigureAwait(false))
            {
                return null;
            }

            var ra = await mount.ReadStatusAsync(mount.GetRightAscensionAsync, cancellationToken).ConfigureAwait(false);
            var dec = await mount.ReadStatusAsync(mount.GetDeclinationAsync, cancellationToken).ConfigureAwait(false);
            if (!double.IsFinite(ra) || !double.IsFinite(dec))
            {
                throw new IOException($"{mount.Name} does not say where it points");
            }

            if (!stood.CanBe(ra, dec, _timeProvider.GetElapsedTime(stood.At))
                && _mountSentTo?.CanBe(ra, dec, _timeProvider.GetElapsedTime(_mountSentTo.At)) is not true)
            {
                _mountStopCommanded = true; // ours, as in Finalise
                var stopped = mount.CanSetTracking && await CatchAsync(ct => mount.SetTrackingAsync(false, ct), cancellationToken).ConfigureAwait(false);
                var reason = $"{mount.Name} lost its connection and is back, but does not point where it did: it says {InWords(ra, dec)}, and stood at "
                    + $"{InWords(stood.Ra, stood.Dec)}. It was probably started again and does not know where it points. "
                    + $"{(stopped ? "Its tracking was stopped, and it was" : "Its tracking could not be stopped: stop it at the mount. It was")} not parked. "
                    + "Sync it to a plate solve, then start again.";
                _ = EndRunOnLostPosition(reason);
                return new SessionFailedException(reason);
            }
        }

        // It knows where it points and does not track any more, as after a new start of its driver's program. The target is pointed at again, as after a
        // position that was restored, and none of it is a limit of the mount's own.
        if (!MountPointsWithoutGoto && mount.PositionLoss is null && _mountState is { IsTracking: true, IsSlewing: false }
            && !await mount.ReadStatusAsync(mount.IsTrackingAsync, cancellationToken).ConfigureAwait(false))
        {
            _logger.LogWarning("{Mount} is back and does not track; the current target is pointed at again.", mount.Name);
            _mountStopCommanded = true;
            Interlocked.Exchange(ref _repointAfterPositionRestore, 1);
        }
        return null;

        static string InWords(double ra, double dec)
            => $"RA {CoordinateUtils.HoursToHMS(ra, precision: SexagesimalPrecision.Second)}, Dec {CoordinateUtils.DegreesToDMS(dec, precision: SexagesimalPrecision.Second)}";
    }

    #endregion

    #region What the focuser counts

    /// <summary>How far beside its reach a focuser may stand and still count as it did: a count can end a step or two beside the target.</summary>
    private const int FocuserSlackSteps = 10;

    // Where each focuser can stand since it was last seen standing still: from there to wherever it was sent.
    private readonly ConcurrentDictionary<IFocuserDriver, (int Low, int High)> _focuserReach = new();

    // The focusers that count from somewhere else since their connection was lost, and what there is to say of it.
    private readonly ConcurrentDictionary<IFocuserDriver, string> _countsDifferently = new();

    /// <summary>
    /// An autofocus or a filter change begins, and is about to ask the focuser where it stands: what it reckons from that is in the focuser's count of now.
    /// </summary>
    internal void ReckonFromWhereItSaysItStands(IFocuserDriver focuser) => _countsDifferently.TryRemove(focuser, out _);

    private void NoteFocuserStands(IFocuserDriver focuser, int position)
    {
        if (FocuserPositions.IsKnown(position))
        {
            _focuserReach[focuser] = (position, position);
        }
    }

    /// <summary>
    /// Sends a focuser of the run to a position, which is absolute: it is sent there again where the call fails, as long as it counts as it did. Else the move fails, and
    /// so does every other one that was reckoned before (<see cref="ReckonFromWhereItSaysItStands"/>), an autofocus' way back to where it began among them.
    /// </summary>
    /// <exception cref="InvalidOperationException">The focuser counts differently since its connection was lost, and is not sent there.</exception>
    internal ValueTask MoveFocuserAsync(IFocuserDriver focuser, int position, CancellationToken cancellationToken)
        => ResilientInvokeAsync(focuser, ct =>
        {
            if (_countsDifferently.TryGetValue(focuser, out var why))
            {
                throw new InvalidOperationException(why);
            }
            if (_focuserReach.TryGetValue(focuser, out var reach))
            {
                _focuserReach[focuser] = (Math.Min(reach.Low, position), Math.Max(reach.High, position));
            }
            return focuser.BeginMoveAsync(position, ct);
        }, ResilientCallOptions.AbsoluteMove, cancellationToken);

    /// <summary>
    /// A focuser that was started again can count from somewhere else, without having moved. A position that was reckoned before is as far off as the counts
    /// differ, and going there would end in its end stop at worst. A poll may be the one that finds it, in the middle of an autofocus, so it is kept.
    /// </summary>
    private async ValueTask LookWhatTheFocuserCountsAsync(IFocuserDriver focuser, CancellationToken cancellationToken)
    {
        if (!_focuserReach.TryGetValue(focuser, out var reach))
        {
            return;
        }

        var position = await focuser.ReadStatusAsync(focuser.GetPositionAsync, cancellationToken).ConfigureAwait(false);
        if (!FocuserPositions.IsKnown(position) || (position >= reach.Low - FocuserSlackSteps && position <= reach.High + FocuserSlackSteps))
        {
            return;
        }

        var why = $"{focuser.Name} is back and counts differently: it says it stands at {position}, and stood "
            + $"{(reach.Low == reach.High ? $"at {reach.Low}" : $"between {reach.Low} and {reach.High}")}. It is not sent anywhere that was reckoned before.";
        _logger.LogError("{Reason}", why);
        _focuserReach[focuser] = (position, position);
        _countsDifferently[focuser] = why;
    }

    #endregion
}
