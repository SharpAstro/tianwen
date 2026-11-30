using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Shouldly;
using TianWen.DAL;
using TianWen.Lib.Devices;
using TianWen.Lib.Devices.ToupTek;
using TianWen.Lib.Imaging;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// What a real camera does where the fake camera went wrong (#2525). A consumer stops at some point of an exposure and
/// aborts as it goes, and the one that takes the camera over starts its own exposure at once. A picture that is ready
/// before the new exposure can have ended is the old exposure's, read as the new one's: what the fake handed a restarted
/// live view, which then met its own exposure still under way. Through TianWen's own driver, in this process, on the
/// attached ToupTek, at the Saturn window.
/// </summary>
/// <remarks>
/// <para>Measured on a G3M678M, 2026-11-30 (ToupTek.SDK 1.5.201, TianWen.DAL 4.2.481). No hand-back of 142 got an early
/// picture, so the late picture was the fake's alone. The camera had a fault of its own, though: an abort that landed on
/// an exposure that had ended with its picture unread made the driver, which still remembered Exposing, send the camera
/// a cancel with nothing under way, and after about six of those the camera stopped answering its trigger until it was
/// reconnected (81 of 142 pictures lost in the sweep, every one from the seventh hand-back on in that arm, none in the
/// other three; one such abort alone cost nothing in the 173 exposures after it). The driver now asks the camera before
/// it stops an exposure (<c>DALCameraDriver.StopExposureInternal</c>), and with that the sweep and all four arms lost
/// nothing, which is what both are held to here.</para>
/// <para>Set <c>TIANWEN_TOUPTEK_RATE_PROBE=1</c> (<see cref="ToupTekFrameRateProbe.GateVar"/>) with the camera attached and
/// no other program holding it. Real clock: when a picture arrives is wall-clock time by nature. It sets what
/// <see cref="ToupTekFrameRateProbe.ConnectAsync"/> sets and takes single exposures only; a run of hand-backs stops at
/// three lost pictures in a row, and a trial that loses its picture says so in its row.</para>
/// </remarks>
[Collection("Devices")]
public class ToupTekHandBackProbe(ITestOutputHelper output)
{
    private static readonly TimeSpan Exposure = TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// How long a trial waits between reads of the camera (a picture poll, a state read), on <see cref="PreciseWait"/>, never a
    /// spin: every read enters the SDK. A coarser poll can only make "ready after" later, so it cannot invent an early picture;
    /// on <see cref="Task.Delay(TimeSpan, CancellationToken)"/> the same 1 ms was a 15.6 ms tick, and the median ready-after
    /// rose from 172 to 186 ms (2026-11-30).
    /// </summary>
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(1);

    /// <summary>The longest a <see cref="Task.Delay(TimeSpan, CancellationToken)"/> on Windows may overrun: one tick of the system timer.</summary>
    private static readonly TimeSpan TimerTick = TimeSpan.FromMilliseconds(16);

    /// <summary>How long a trial waits for its picture before it calls it lost.</summary>
    private static readonly TimeSpan GiveUp = TimeSpan.FromSeconds(3);

    /// <summary>What the stopwatch and the camera's own clock may differ by: a picture this much short of its exposure is not early.</summary>
    private static readonly TimeSpan Grain = TimeSpan.FromMilliseconds(2);

    /// <summary>Losses in a row after which a run of hand-backs stops: the camera delivers nothing more by then, and each loss costs seconds.</summary>
    private const int LossesThatEndARun = 3;

    /// <summary>
    /// One hand-back: when the first exposure was aborted (null: no first exposure, a plain one), and what the exposure
    /// started right after it did.
    /// </summary>
    private sealed record Trial(TimeSpan? AbortedAfter, CameraState AfterAbort, TimeSpan StartTook, string? Refused, TimeSpan? ReadyAfter, bool Picture)
    {
        public bool Early => ReadyAfter is { } ready && ready < Exposure - Grain;

        public bool Lost => Refused is null && ReadyAfter is null;
    }

    /// <summary>
    /// The first exposure is aborted from its start to well past its end, in steps of 2 ms, twice over: the steps around the
    /// end are where its frame is on its way from the camera, which is where a late picture would come from.
    /// </summary>
    [Fact(Timeout = 900_000)]
    public async Task AnExposureStartedRightAfterAnAbortNeverGetsTheAbortedOnesPicture()
    {
        var (camera, _, sp) = await ToupTekFrameRateProbe.ConnectAsync(output, LogLevel.Warning);
        await using var services = sp;
        var ct = TestContext.Current.CancellationToken;
        try
        {
            var trials = new List<Trial>();
            for (var pass = 0; pass < 2 && !EndsInLosses(trials); pass++)
            {
                for (var abortAfterMs = 0; abortAfterMs <= 140 && !EndsInLosses(trials); abortAfterMs += 2)
                {
                    trials.Add(await HandBackAsync(camera, TimeSpan.FromMilliseconds(abortAfterMs), readFirst: false, ct));
                }
            }

            output.WriteLine($"{camera.Name}: {ToupTekFrameRateProbe.RoiWidth}x{ToupTekFrameRateProbe.RoiHeight}, exposures of {Exposure.TotalMilliseconds:F0} ms, "
                + $"{trials.Count} hand-backs{(EndsInLosses(trials) ? $", stopped at {LossesThatEndARun} losses in a row" : "")}");
            output.WriteLine($"{"aborted at",10} {"after abort",11} {"start took",10} {"ready after",11}  note");
            foreach (var trial in trials)
            {
                var note = trial switch
                {
                    { Refused: { } why } => $"REFUSED: {why}",
                    { Lost: true } => "LOST: no picture",
                    { Early: true } => "EARLY: ready before the exposure could have ended",
                    { Picture: false } => "ready, and no picture to read",
                    _ => "",
                };
                output.WriteLine($"{trial.AbortedAfter.GetValueOrDefault().TotalMilliseconds,8:F0}ms {trial.AfterAbort,11} {trial.StartTook.TotalMilliseconds,8:F1}ms "
                    + $"{(trial.ReadyAfter is { } ready ? $"{ready.TotalMilliseconds,9:F1}ms" : $"{"-",11}")}  {note}");
            }

            var arrived = trials.Where(static t => t.ReadyAfter is not null).Select(static t => t.ReadyAfter.GetValueOrDefault().TotalMilliseconds).ToList();
            output.WriteLine("");
            output.WriteLine($"early {trials.Count(static t => t.Early)}, refused {trials.Count(static t => t.Refused is not null)}, lost {trials.Count(static t => t.Lost)}, "
                + $"of {trials.Count}; ready after {(arrived.Count > 0 ? $"{arrived.Min():F1} to {arrived.Max():F1} ms (median {Median(arrived):F1})" : "nothing")}");

            trials.Count(static t => t.Early).ShouldBe(0, "a picture was ready before the exposure it was read as could have ended");
            trials.Count(static t => t.Lost).ShouldBe(0, "an exposure started right after an abort never delivered its picture");
        }
        finally
        {
            await camera.DisconnectAsync(ct);
        }
    }

    /// <summary>
    /// Where a run of hand-backs first loses a picture, one arm to a connection: plain exposures with nothing aborted, an
    /// abort early in the first exposure, an abort after the first exposure has ended with its picture unread, and the same
    /// abort once that picture has been read. The sweep above loses its pictures from one hand-back on, and its abort times
    /// only rise, so it cannot tell an abort that lands on a finished exposure from something that fills up over sixty
    /// aborts: these arms can, and it was the first (the class remarks have the numbers). No arm may lose a picture.
    /// </summary>
    [Fact(Timeout = 1_800_000)]
    public async Task WhereARunOfHandBacksFirstLosesItsPicture()
    {
        var ct = TestContext.Current.CancellationToken;
        (string Name, TimeSpan? AbortAfter, bool ReadFirst)[] arms =
        [
            ("plain exposures, nothing aborted", null, false),
            ("abort 20 ms into the first exposure", TimeSpan.FromMilliseconds(20), false),
            ("abort 130 ms in, the first exposure ended and unread", TimeSpan.FromMilliseconds(130), false),
            ("abort 130 ms in, the first exposure read before it", TimeSpan.FromMilliseconds(130), true),
        ];

        var lines = new List<string>();
        var lost = 0;
        foreach (var (name, abortAfter, readFirst) in arms)
        {
            var (camera, _, sp) = await ToupTekFrameRateProbe.ConnectAsync(output, LogLevel.Warning);
            await using var services = sp;
            try
            {
                var trials = new List<Trial>();
                while (trials.Count < 150 && !EndsInLosses(trials))
                {
                    trials.Add(await HandBackAsync(camera, abortAfter, readFirst, ct));
                }

                var firstLost = trials.FindIndex(static t => t.Lost) + 1;
                var arrived = trials.Where(static t => t.ReadyAfter is not null).Select(static t => t.ReadyAfter.GetValueOrDefault().TotalMilliseconds).ToList();
                lines.Add($"{name,-52} {trials.Count,6} {(firstLost > 0 ? firstLost.ToString(System.Globalization.CultureInfo.InvariantCulture) : "none"),10} "
                    + $"{trials.Count(static t => t.Lost),5} {trials.Count(static t => t.Early),5} {trials.Count(static t => t.Refused is not null),7}  "
                    + $"{(arrived.Count > 0 ? $"{Median(arrived):F1} ms" : "-")}");
                lost += trials.Count(static t => t.Lost);
            }
            finally
            {
                await camera.DisconnectAsync(ct);
            }
        }

        output.WriteLine($"exposures of {Exposure.TotalMilliseconds:F0} ms; a run ends at 150 hand-backs or {LossesThatEndARun} losses in a row");
        output.WriteLine($"{"arm",-52} {"trials",6} {"first lost",10} {"lost",5} {"early",5} {"refused",7}  median ready after");
        foreach (var line in lines)
        {
            output.WriteLine(line);
        }

        lost.ShouldBe(0, "an arm lost a picture: its row says which, and from which hand-back on");
    }

    /// <summary>
    /// A listing opens every camera to read its serial and closes it again (<see cref="ToupTekDeviceSource.RegisteredDevices"/>),
    /// and a profile scan may make one while a camera exposes: the exposure under way still ends with its own picture, on time.
    /// </summary>
    [Fact(Timeout = 900_000)]
    public async Task AListingMadeDuringAnExposureLeavesItsPictureToArriveOnTime()
    {
        var (camera, _, sp) = await ToupTekFrameRateProbe.ConnectAsync(output, LogLevel.Warning);
        await using var services = sp;
        var ct = TestContext.Current.CancellationToken;
        var exposure = TimeSpan.FromMilliseconds(400);
        var listAt = TimeSpan.FromMilliseconds(150);
        try
        {
            output.WriteLine($"{camera.Name}: exposures of {exposure.TotalMilliseconds:F0} ms, a listing started {listAt.TotalMilliseconds:F0} ms into each");
            output.WriteLine($"{"trial",5} {"listing took",12} {"cameras",7} {"ready after",11}  note");
            var early = 0;
            var lost = 0;
            for (var trial = 1; trial <= 20; trial++)
            {
                await camera.StartExposureAsync(exposure, FrameType.Light, ct);
                var since = Stopwatch.StartNew();
                await WaitUntilAsync(since, listAt, ct);

                var listing = Stopwatch.StartNew();
                var found = new ToupTekDeviceSource().RegisteredDevices(DeviceType.Camera).Count();
                listing.Stop();

                var ready = await WaitForThePictureAsync(camera, since, ct);
                var picture = ready is not null && await ReadAndReleaseAsync(camera, ct);
                var isEarly = ready is { } at && at < exposure - Grain;
                early += isEarly ? 1 : 0;
                lost += ready is null || !picture ? 1 : 0;
                var note = ready is null ? "LOST: no picture" : isEarly ? "EARLY" : picture ? "" : "ready, and no picture to read";
                output.WriteLine($"{trial,5} {listing.Elapsed.TotalMilliseconds,10:F1}ms {found,7} "
                    + $"{(ready is { } r ? $"{r.TotalMilliseconds,9:F1}ms" : $"{"-",11}")}  {note}");
                await UntilIdleAsync(camera, ct);
            }

            early.ShouldBe(0, "a listing ended an exposure before its time");
            lost.ShouldBe(0, "a listing cost an exposure its picture");
        }
        finally
        {
            await camera.DisconnectAsync(ct);
        }
    }

    /// <summary>The run's last <see cref="LossesThatEndARun"/> hand-backs all lost their picture.</summary>
    private static bool EndsInLosses(List<Trial> trials) =>
        trials.Count >= LossesThatEndARun && trials.Skip(trials.Count - LossesThatEndARun).All(static t => t.Lost);

    /// <param name="abortAfter">How far into the first exposure it is aborted; null for no first exposure at all.</param>
    /// <param name="readFirst">The first exposure's picture is waited for and read before the abort, which then finds nothing under way.</param>
    private static async Task<Trial> HandBackAsync(ToupTekCameraDriver camera, TimeSpan? abortAfter, bool readFirst, CancellationToken ct)
    {
        var afterAbort = CameraState.Idle;
        TimeSpan? abortedAt = null;
        if (abortAfter is { } after)
        {
            await camera.StartExposureAsync(Exposure, FrameType.Light, ct);
            var sinceFirst = Stopwatch.StartNew();
            if (readFirst && await WaitForThePictureAsync(camera, sinceFirst, ct) is not null)
            {
                await ReadAndReleaseAsync(camera, ct);
            }

            await WaitUntilAsync(sinceFirst, after, ct);

            // The consumer that had the camera aborts as it goes (PlanetaryCapture.RapidExposureFramesAsync), and the one
            // that takes it over starts its first exposure at once: an aborted DAL camera reads idle, so nothing makes it wait.
            abortedAt = sinceFirst.Elapsed;
            await camera.AbortExposureAsync(ct);
            afterAbort = await camera.GetCameraStateAsync(ct);
        }

        var sinceSecond = Stopwatch.StartNew();
        try
        {
            await camera.StartExposureAsync(Exposure, FrameType.Light, ct);
        }
        catch (InvalidOperationException ex)
        {
            await UntilIdleAsync(camera, ct);
            return new Trial(abortedAt, afterAbort, sinceSecond.Elapsed, ex.Message, null, false);
        }
        var startTook = sinceSecond.Elapsed;

        var ready = await WaitForThePictureAsync(camera, sinceSecond, ct);
        var picture = ready is not null && await ReadAndReleaseAsync(camera, ct);
        await UntilIdleAsync(camera, ct);
        return new Trial(abortedAt, afterAbort, startTook, null, ready, picture);
    }

    /// <summary>When the camera first says a picture is ready, on <paramref name="since"/>; null when none came within <see cref="GiveUp"/>.</summary>
    private static async Task<TimeSpan?> WaitForThePictureAsync(ToupTekCameraDriver camera, Stopwatch since, CancellationToken ct)
    {
        while (since.Elapsed < GiveUp)
        {
            ct.ThrowIfCancellationRequested();
            if (await camera.GetImageReadyAsync(ct))
            {
                return since.Elapsed;
            }

            PreciseWait.Sleep(PollInterval);
        }

        return null;
    }

    private static async Task<bool> ReadAndReleaseAsync(ToupTekCameraDriver camera, CancellationToken ct)
    {
        if (await ((ICameraDriver)camera).GetImageAsync(ct) is not { } image)
        {
            return false;
        }

        image.Release();
        return true;
    }

    /// <summary>Leaves the camera idle for the next trial: an exposure still under way (a lost picture's) is aborted.</summary>
    private static async Task UntilIdleAsync(ToupTekCameraDriver camera, CancellationToken ct)
    {
        var since = Stopwatch.StartNew();
        while (await camera.GetCameraStateAsync(ct) is CameraState.Exposing or CameraState.Download or CameraState.Reading or CameraState.Waiting)
        {
            if (since.Elapsed > GiveUp)
            {
                await camera.AbortExposureAsync(ct);
                return;
            }

            PreciseWait.Sleep(PollInterval);
        }
    }

    /// <summary>
    /// Waits until <paramref name="since"/> reads <paramref name="until"/>, and returns what it really read. A timer's wait
    /// on Windows ends on a tick of the system timer, 15.6 ms by default: on <see cref="Task.Delay(TimeSpan, CancellationToken)"/>
    /// alone the sweep's 2 ms steps fell on ten abort times, none between 95 and 107 ms, where the exposure ends (2026-11-30).
    /// So the bulk waits on <see cref="Task.Delay(TimeSpan, CancellationToken)"/> and the last tick on <see cref="PreciseWait"/>,
    /// a high-resolution waitable timer: the thread sleeps, it does not spin, and the wait ends within about a millisecond. The
    /// time a trial got is still the one reported, never the one requested.
    /// </summary>
    private static async Task<TimeSpan> WaitUntilAsync(Stopwatch since, TimeSpan until, CancellationToken ct)
    {
        if (until - since.Elapsed > TimerTick)
        {
            await Task.Delay(until - since.Elapsed - TimerTick, ct);
        }

        PreciseWait.Sleep(until - since.Elapsed);
        return since.Elapsed;
    }

    private static double Median(List<double> values)
    {
        var sorted = values.Order().ToList();
        return sorted.Count % 2 == 1 ? sorted[sorted.Count / 2] : (sorted[sorted.Count / 2 - 1] + sorted[sorted.Count / 2]) / 2;
    }
}
