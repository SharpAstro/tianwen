/*

MIT License

Copyright (c) 2018 Andy Galasso

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.

*/

using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Astrometry.PlateSolve;
using TianWen.Lib.Imaging;

namespace TianWen.Lib.Devices.Guider;

public interface IGuider : IDeviceDriver
{
    /// <summary>
    /// Clear the current calibration data, forcing a full recalibration on the next
    /// <see cref="GuideAsync(double, double, double, CancellationToken)"/> call.
    /// Maps to PHD2's <c>clear_calibration</c> RPC command.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    ValueTask ClearCalibrationAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Reverses the DEC component of the current calibration data after a meridian flip.
    /// For PHD2 this calls the <c>flip_calibration</c> JSON RPC method.
    /// For the built-in guider this is a no-op (flip detection is automatic via HA sign change).
    /// </summary>
    ValueTask FlipCalibrationAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Start guiding with the given settling parameters. PHD2 takes care of looping exposures,
    /// guide star selection, and settling. Call <see cref="GetSettleProgressAsync(CancellationToken)"/> periodically to see when settling
    /// is complete.
    /// </summary>
    /// <param name="settlePixels">Settle threshold in pixels.</param>
    /// <param name="settleTime">Settle time in seconds.</param>
    /// <param name="settleTimeout">Settle timeout in seconds.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    ValueTask GuideAsync(double settlePixels, double settleTime, double settleTimeout, CancellationToken cancellationToken);

    /// <summary>
    /// <see cref="GuideAsync(double, double, double, CancellationToken)"/> from outside a session, on the star the user chose
    /// while looping and at the exposure the loop ran at (#1915). A guider that picks its own star (PHD2) refuses a chosen one
    /// in words rather than guiding on another: a lock that silently differs from the one on screen is the bug this avoids.
    /// </summary>
    /// <exception cref="GuiderException">The guider cannot guide on a chosen star.</exception>
    ValueTask GuideAsync(double settlePixels, double settleTime, double settleTimeout, GuideStartOptions start, CancellationToken cancellationToken)
        => start.Star is null
            ? GuideAsync(settlePixels, settleTime, settleTimeout, cancellationToken)
            : throw new GuiderException($"{Name} chooses its own guide star and cannot guide on the one chosen here: choose it in {Name}");

    /// <summary>
    /// Calibrates without then guiding, and answers the result as a value (#1915). It returns once the calibration has
    /// finished, on the star <paramref name="start"/> names; the guider is then idle, and a following
    /// <see cref="GuideAsync(double, double, double, GuideStartOptions, CancellationToken)"/> reuses the calibration.
    /// A guider that calibrates only as it starts guiding (PHD2's <c>guide</c> call) refuses in words, never fakes one.
    /// </summary>
    /// <returns>What the calibration measured, or null when it failed (no usable star, or a measurement the quality gates reject).</returns>
    /// <exception cref="GuiderException">The guider cannot calibrate on its own.</exception>
    ValueTask<GuiderCalibrationSummary?> CalibrateAsync(GuideStartOptions start, CancellationToken cancellationToken)
        => throw new GuiderException($"{Name} calibrates as it starts guiding: use Guide");

    /// <summary>
    /// The calibration the guider holds (its own last, or one it loaded and validated); null before one, and for a guider
    /// that does not expose it.
    /// </summary>
    GuiderCalibrationSummary? LastCalibration => null;

    /// <summary>
    /// Why the last calibration attempt failed, in a short plain form (the cause, the star it started on); null before a
    /// failure, after a success, and for a guider that does not say. A client appends it to the error it reports (#2050).
    /// </summary>
    string? LastCalibrationFailure => null;

    /// <summary>
    /// Dither guiding with the given dither amount and settling parameters. Call <see cref="GetSettleProgressAsync(CancellationToken)"/> or <see cref="IsSettlingAsync(CancellationToken)"/>
    /// periodically to see when settling is complete.
    /// </summary>
    /// <param name="ditherPixels">Dither amount in pixels.</param>
    /// <param name="settlePixels">Settle threshold in pixels.</param>
    /// <param name="settleTime">Settle time in seconds.</param>
    /// <param name="settleTimeout">Settle timeout in seconds.</param>
    /// <param name="raOnly">If true, dither only in RA direction.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    ValueTask DitherAsync(double ditherPixels, double settlePixels, double settleTime, double settleTimeout, bool raOnly = false, CancellationToken cancellationToken = default);

    /// <summary>
    /// Checks if PHD2 is currently looping exposures.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>True if looping, otherwise false.</returns>
    ValueTask<bool> IsLoopingAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Check if guider is currently in the process of settling after a Guide or Dither.
    /// A simplified version of <see cref="GetSettleProgressAsync(CancellationToken)"/>.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>True if settling is in progress.</returns>
    /// <exception cref="GuiderException">Throws if not connected or command failed.</exception>
    ValueTask<bool> IsSettlingAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns true if settling is in progress and additional information in <paramref name="settleProgress"/>.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Settle progress information.</returns>
    /// <exception cref="GuiderException">Throws if not connected or command failed.</exception>
    ValueTask<SettleProgress?> GetSettleProgressAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Get the guider statistics since guiding started. Frames captured while settling is in progress
    /// are excluded from the stats.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Guide statistics.</returns>
    /// <exception cref="GuiderException">Throws if not connected.</exception>
    ValueTask<GuideStats?> GetStatsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Stop looping and guiding.
    /// </summary>
    /// <remarks>
    /// <b>An in-process guider legitimately ignores both parameters, and that is not drift.</b> They
    /// exist for a guider that must ask ANOTHER PROCESS to stop and then wait for it to say it did:
    /// <c>OpenPHD2GuiderDriver</c> passes the token to the RPC and to each poll, and spends
    /// <paramref name="timeout"/> waiting for PHD2 to report <c>Stopped</c>. <c>BuiltInGuiderDriver</c>
    /// and <c>FakeGuider</c> stop by cancelling the loop's own token source AND awaiting the loop task:
    /// cancelling is synchronous, but the loop's exit is not -- it unwinds at its next await, one guide
    /// frame at most, or once the mount has carried out the pulse it is in (<c>PulseGuideTargetExtensions</c>),
    /// so it needs no timeout of its own. This remark used to say there was "nothing to
    /// wait for", and returning before the exit was wrong in a way that mattered: every target start is
    /// "stop guiding, slew, start guiding", so the next loop began on the guide camera while the previous
    /// one was still mid-frame -- two consumers of one camera, a guide frame released twice, the new
    /// loop's state clobbered by the old one's finally. Abandoning a stop half-way would be worse than
    /// not offering it: the caller would believe guiding had stopped while the loop kept running.
    /// </remarks>
    /// <param name="timeout">
    /// How long to wait for the guider to confirm it stopped. Ignored by implementations that stop
    /// synchronously; see the remarks.
    /// </param>
    /// <param name="cancellationToken">Cancellation token. Also ignored by a synchronous stop.</param>
    /// <exception cref="GuiderException">Throws if not connected or command could not be issued (see timeout).</exception>
    ValueTask StopCaptureAsync(TimeSpan timeout, CancellationToken cancellationToken = default);

    /// <summary>
    /// Start looping exposures.
    /// </summary>
    /// <param name="timeout">Timeout after which looping attempt is cancelled.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>True if looping.</returns>
    /// <exception cref="GuiderException">Throws if not connected or command could not be issued.</exception>
    ValueTask<bool> LoopAsync(TimeSpan timeout, CancellationToken cancellationToken = default);

    /// <summary>
    /// Get the guider pixel scale in arc-seconds per pixel.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Pixel scale of the guiding camera in arc-seconds per pixel; <see cref="double.NaN"/> where the guider does not know it.</returns>
    /// <exception cref="GuiderException">Throws if not connected or command could not be issued.</exception>
    ValueTask<double> PixelScaleAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns camera size in width and height (pixels).
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Camera dimensions in pixels.</returns>
    /// <exception cref="GuiderException">Throws if not connected or command could not be issued.</exception>
    ValueTask<(int Width, int Height)?> CameraFrameSizeAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// On completion returns the image dimensions of the guiding exposure (if available),
    /// <see cref="PixelScaleAsync(CancellationToken)"/> and <see cref="CameraFrameSizeAsync(CancellationToken)"/>.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Image dimensions if available.</returns>
    /// <exception cref="GuiderException">Throws if not connected or command could not be issued.</exception>
    public async ValueTask<ImageDim?> GetImageDimAsync(CancellationToken cancellationToken)
    {
        if (await CameraFrameSizeAsync(cancellationToken) is var (width, height)
            && await PixelScaleAsync(cancellationToken) is var pixelScale and > 0)
        {
            return new ImageDim(pixelScale, width, height);
        }

        return default;
    }

    /// <summary>
    /// Get the exposure time of each looping exposure.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Exposure time.</returns>
    /// <exception cref="GuiderException">Throws if not connected or command could not be issued.</exception>
    ValueTask<TimeSpan> ExposureTimeAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Get a list of the equipment profile names.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>List of profile names.</returns>
    /// <exception cref="GuiderException">Throws if not connected or command could not be issued.</exception>
    ValueTask<IReadOnlyList<string>> GetEquipmentProfilesAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Tries to obtain the active profile, useful for quick self-discovery.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Active profile name (if any).</returns>
    ValueTask<string?> GetActiveProfileNameAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Connect to the specified profile as constructed.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <exception cref="GuiderException">Throws if not connected or command could not be issued.</exception>
    ValueTask ConnectEquipmentAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Disconnect equipment.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <exception cref="GuiderException">Throws if not connected or command could not be issued.</exception>
    ValueTask DisconnectEquipmentAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Get the AppState and current guide error.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>AppState and average distance.</returns>
    /// <exception cref="GuiderException">Throws if not connected or command could not be issued.</exception>
    ValueTask<(string? AppState, double AvgDist)> GetStatusAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Check if currently guiding.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>True if guiding, otherwise false.</returns>
    /// <exception cref="GuiderException">Throws if not connected.</exception>
    ValueTask<bool> IsGuidingAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Pause guiding (looping exposures continues).
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <exception cref="GuiderException">Throws if not connected or command could not be issued.</exception>
    ValueTask PauseAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Un-pause guiding.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <exception cref="GuiderException">Throws if not connected or command could not be issued.</exception>
    ValueTask UnpauseAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Save the current guide camera frame (FITS format), returning the name of the file.
    /// The caller will need to remove the file when done.
    /// It is advisable to use a subfolder of <see cref="System.IO.Path.GetTempPath"/>.
    /// The implementation will copy the output file to <paramref name="outputFolder"/> and delete the temporary file created by the guider.
    /// A guider on another computer gives no picture this way (PHD2 hands it over as a file of its own computer): null.
    /// </summary>
    /// <param name="outputFolder">Output folder path.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The full path of the output file if successfully captured.</returns>
    /// <exception cref="GuiderException">Throws if not connected or command could not be issued.</exception>
    ValueTask<string?> SaveImageAsync(string outputFolder, CancellationToken cancellationToken = default);

    const int SETTLE_TIMEOUT_FACTOR = 5;

    /// <summary>
    /// Start guiding loop with a maximum number of tries.
    /// </summary>
    /// <param name="maxTries">Maximum number of tries.</param>
    /// <param name="goOn">
    /// Asked every ten seconds while this waits, which can be for many minutes: false ends the start. Over a mount that tracks, it is where the caller keeps the
    /// mount's limits.
    /// </param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>True if guiding started successfully, otherwise false.</returns>
    public async ValueTask<bool> StartGuidingLoopAsync(int maxTries, Func<CancellationToken, ValueTask<bool>>? goOn = null, CancellationToken cancellationToken = default)
    {
        bool guidingSuccess = false;
        int startGuidingTries = 0;

        var activeProfile = Name;
        while (!guidingSuccess && ++startGuidingTries <= maxTries && !cancellationToken.IsCancellationRequested)
        {
            try
            {
                // Within the try, since only the log wants it: a guider that is gone was the end of the run here, and it is a start that failed.
                activeProfile = await GetActiveProfileNameAsync(cancellationToken).ConfigureAwait(false) ?? Name;

                // Check if already guiding (e.g. from a previous attempt whose settle completed during the wait)
                if (await IsGuidingAsync(cancellationToken).ConfigureAwait(false))
                {
                    guidingSuccess = true;
                    break;
                }

                if (startGuidingTries > 1)
                {
                    // PHD2 goes on looping after a calibration that failed, and refuses every start until it was stopped.
                    await StopCaptureAsync(TimeSpan.FromSeconds(15), cancellationToken).ConfigureAwait(false);
                }

                var settlePix = 0.3 + (startGuidingTries * 0.2);
                var settleTime = 15 + (startGuidingTries * 5);
                var settleTimeout = settleTime * SETTLE_TIMEOUT_FACTOR;

                Logger.LogInformation("Start guiding using \"{ProfileName}\", settle pixels: {SettlePix}, settle time: {SettleTime}s, timeout: {SettleTimeout}s.",
                    activeProfile,
                    settlePix,
                    settleTime,
                    settleTimeout
                );
                await GuideAsync(settlePix, settleTime, settleTimeout, cancellationToken).ConfigureAwait(false);

                var failsafeCounter = 0;
                while (await IsSettlingAsync(cancellationToken).ConfigureAwait(false) && failsafeCounter++ < MAX_FAILSAFE && !cancellationToken.IsCancellationRequested)
                {
                    if (!await WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false))
                    {
                        return false;
                    }
                }

                guidingSuccess = failsafeCounter < MAX_FAILSAFE && await IsGuidingAsync(cancellationToken).ConfigureAwait(false);
                if (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
                else if (!guidingSuccess && startGuidingTries < maxTries && !await WaitAsync(TimeSpan.FromMinutes(startGuidingTries)).ConfigureAwait(false))
                {
                    return false;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw; // user-initiated abort; propagate to RunAsync
            }
            catch (Exception e)
            {
                Logger.LogError(e, "Exception while on try #{StartGuidingTries} checking if \"{ProfileName}\" is guiding.", startGuidingTries, activeProfile);
                guidingSuccess = false;
                if (!Connected)
                {
                    break; // nothing in here connects it again
                }
                // A guider that refuses is busy with something, and asked again at once it was all tries at the same moment.
                else if (startGuidingTries < maxTries && !await WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false))
                {
                    return false;
                }
            }
        }

        return guidingSuccess;

        async ValueTask<bool> WaitAsync(TimeSpan duration)
        {
            var step = TimeSpan.FromSeconds(10);
            for (var left = duration; left > TimeSpan.Zero; left -= step)
            {
                await TimeProvider.SleepAsync(left < step ? left : step, cancellationToken).ConfigureAwait(false);
                if (goOn is not null && !await goOn(cancellationToken).ConfigureAwait(false))
                {
                    return false;
                }
            }
            return true;
        }
    }

    /// <summary>
    /// Dither and wait for settling to complete.
    /// </summary>
    /// <param name="ditherPixel">Dither amount in pixels.</param>
    /// <param name="settlePixel">Settle threshold in pixels.</param>
    /// <param name="settleTime">Settle time.</param>
    /// <param name="processQueuedWork">Function to process queued work while waiting for settle.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>True if dithering and settling completed successfully, otherwise false.</returns>
    public async ValueTask<bool> DitherWaitAsync(double ditherPixel, double settlePixel, TimeSpan settleTime, Func<ValueTask> processQueuedWork, CancellationToken cancellationToken = default)
    {
        var settleTimeout = settleTime * SETTLE_TIMEOUT_FACTOR;

        Logger.LogInformation("Start dithering pixel={DitherPixel} settlePixel={SettlePixel} settleTime={SettleTime}, timeout={SettleTimeout}",
            ditherPixel, settlePixel, settleTime, settleTimeout);

        await DitherAsync(ditherPixel, settlePixel, settleTime.TotalSeconds, settleTimeout.TotalSeconds, cancellationToken: cancellationToken);

        await processQueuedWork().ConfigureAwait(false);

        using var ticker = new PeriodicTimer(settleTime, TimeProvider.System);

        for (var i = 0; i < SETTLE_TIMEOUT_FACTOR; i++)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                Logger.LogWarning("Cancellation requested, all images in queue written to disk, abort image acquisition and quit imaging loop");
                return false;
            }

            await ticker.WaitForNextTickAsync(cancellationToken);

            if (await GetSettleProgressAsync(cancellationToken).ConfigureAwait(false) is { } settleProgress)
            {
                if (settleProgress.Done)
                {
                    if (settleProgress?.Error is { Length: > 0 } error)
                    {
                        Logger.LogError("Settling after dithering failed with: {ErrorMessage} pixel={SettlePx} dist={SettleDistance}",
                            error, settleProgress.SettlePx, settleProgress.Distance);
                        return false;
                    }
                    else if (settleProgress is not null)
                    {
                        Logger.LogInformation("Settling finished: settle pixel={SettlePx} dist={SettleDistance}", settleProgress.SettlePx, settleProgress.Distance);
                        return true;
                    }
                    else
                    {
                        Logger.LogError("Settling failed with no specific error message, assume dithering failed.");
                        return false;
                    }
                }
                else if (settleProgress.Error is { Length: > 0 } error)
                {
                    Logger.LogError("Settling after dithering failed with: {ErrorMessage}", error);
                    return false;
                }
                else
                {
                    Logger.LogInformation("Settle still in progress: settle pixel={SettlePx} dist={SettleDistance}", settleProgress.SettlePx, settleProgress.Distance);
                }
            }
            else
            {
                Logger.LogError("Failed to retrieve settling progress");
            }
        }

        Logger.LogError("Settling timeout after {SettleTimeout:c}, aborting dithering.", settleTimeout);
        return false;
    }

    /// <summary>
    /// Plate solve the guider image.
    /// </summary>
    /// <param name="plateSolver">Plate solver instance.</param>
    /// <param name="raJ2000">RA in J2000.</param>
    /// <param name="decJ2000">DEC in J2000.</param>
    /// <param name="timeout">Timeout duration.</param>
    /// <param name="searchRadius">Search radius.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>World coordinate system (WCS) if successful.</returns>
    public async ValueTask<PlateSolveResult> PlateSolveGuiderImageAsync(
        IPlateSolver plateSolver,
        double raJ2000,
        double decJ2000,
        TimeSpan timeout,
        double? searchRadius,
        CancellationToken cancellationToken = default
    )
    {
        await LoopAsync(timeout, cancellationToken).ConfigureAwait(false);
        var outputFolder = External.CreateSubDirectoryInAppDataFolder("Guider").FullName;
        if (await SaveImageAsync(outputFolder, cancellationToken) is { Length: > 0 } file)
        {
            var dim = await GetImageDimAsync(cancellationToken).ConfigureAwait(false);

            return await plateSolver.SolveFileAsync(
                file,
                dim,
                searchOrigin: new WCS(raJ2000, decJ2000),
                searchRadius: searchRadius ?? 7,
                cancellationToken: cancellationToken
            );
        }
        else
        {
            throw new GuiderException("Could not obtain guider image");
        }
    }

    /// <summary>
    /// Event that is triggered when an exception occurs.
    /// </summary>
    event EventHandler<GuidingErrorEventArgs>? GuidingErrorEvent;

    /// <summary>
    /// Event that is triggered when the application state changes.
    /// </summary>
    event EventHandler<GuiderStateChangedEventArgs>? GuiderStateChangedEvent;

    /// <summary>
    /// Raised once per guide correction, on the guider's thread, with the error that guide frame measured
    /// and the frame's own time. This is the guide-sample source a session records from
    /// (<c>Session.GuideSamples</c> for the graph, and each open exposure's own tally for the light's
    /// <c>GUIDE*</c> cards); polling <see cref="GetStatsAsync"/>
    /// samples a guide frame twice or misses it (#821). Not a failure report: that is
    /// <see cref="GuidingErrorEvent"/>.
    /// </summary>
    event EventHandler<GuideCorrectionEventArgs>? GuideCorrectionEvent;

    /// <summary>
    /// Snapshot of the most recent guide frame as an <see cref="Image"/> (mono, [0,1] normalized).
    /// Null if no frame available or guider doesn't expose frames (e.g., PHD2).
    /// Zero-copy: wraps the internal float[,] buffer directly.
    /// </summary>
    Image? LastGuideFrame => null;

    /// <summary>
    /// Change token for <see cref="LastGuideFrame"/>, moving whenever a new frame is published.
    /// Compare for difference rather than order. Zero for guiders that expose no frames.
    /// <para>
    /// A remote consumer cannot poll frames without one: re-encoding a preview costs real work, and
    /// without a token every poll either refetches an unchanged picture or has to guess from the
    /// guide statistics, which stand still during a star loss while the camera keeps producing frames.
    /// </para>
    /// </summary>
    int LastGuideFrameNumber => 0;

    /// <summary>
    /// Current guide star position in frame coordinates (pixels), or null if not tracking.
    /// </summary>
    (double X, double Y)? GuideStarPosition => null;

    /// <summary>
    /// SNR of the primary guide star, or null if not available.
    /// </summary>
    double? GuideStarSNR => null;

    /// <summary>
    /// Star profile: horizontal and vertical intensity cross-sections through the primary star, or null.
    /// </summary>
    (float[] H, float[] V)? GuideStarProfile => null;

    /// <summary>
    /// Calibration overlay data (L-shaped per-step positions) for rendering on the guide camera image.
    /// Null if no calibration has been performed yet.
    /// </summary>
    CalibrationOverlayData? CalibrationOverlay => null;
}