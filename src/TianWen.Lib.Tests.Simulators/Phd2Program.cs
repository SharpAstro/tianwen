using Shouldly;
using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Connections;
using TianWen.Lib.Devices;
using TianWen.Lib.IO;
using Xunit;

namespace TianWen.Lib.Tests.Simulators;

/// <summary>
/// The real PHD2 with its simulated camera and mount, started by a test and gone with it. It can be closed, killed, frozen and started again, which the PHD2
/// somebody guides with cannot be asked for.
/// </summary>
/// <remarks>
/// It runs under an instance number of its own, and so with settings and a port of its own: the PHD2 of whoever runs these tests is neither asked nor changed.
/// It opens its window, so a computer without a screen needs a stand-in for one (<c>xvfb-run</c>).
/// </remarks>
internal sealed class Phd2Program : IAsyncDisposable
{
    public const uint Instance = 9;
    private const int Port = 4400 + (int)Instance - 1;

    /// <summary>The profile it stands at when it starts, which is not the one the tests choose.</summary>
    public const string OtherProfile = "Other Rig";

    /// <summary>The profile the tests choose, with a name that an address cannot take as it is.</summary>
    public const string ChosenProfile = "Rig #2 at 50%";

    /// <summary>A profile whose mount does not move, so its calibration fails, and in which neither a focal length nor a pixel size was entered.</summary>
    public const string StuckProfile = "Stuck Rig";

    private static readonly TimeSpan MaxStart = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan MaxExit = TimeSpan.FromSeconds(30);

    private readonly string _program;
    private readonly ITestOutputHelper _output;
    private readonly ConcurrentQueue<string> _said = new ConcurrentQueue<string>();
    private Process _process;

    private Phd2Program(string program, ITestOutputHelper output)
    {
        _program = program;
        _output = output;
        _process = Start();
    }

    /// <summary>Starts PHD2 with its profiles, or skips the test where none was named (<see cref="SimulatorGate.Phd2Var"/>).</summary>
    public static async Task<Phd2Program> StartAsync(ITestOutputHelper output, CancellationToken cancellationToken)
    {
        var program = SimulatorGate.Phd2;
        Assert.SkipUnless(program is not null, $"Set {SimulatorGate.Phd2Var} to the PHD2 program (phd2, or its path) to run these against it");

        using (var folders = new TempFolders())
        {
            var settings = Path.Combine(folders.Create("phd2-").FullName, "settings.txt");
            await File.WriteAllTextAsync(settings, Settings(), cancellationToken);
            using var load = Process.Start(StartInfo(program, "-l", settings)).ShouldNotBeNull();
            (await BoundedProcess.WaitForExitOrKillAsync(load, MaxStart, SystemTimeProvider.Instance, cancellationToken))
                .ShouldBeTrue("PHD2 did not come to an end after taking its settings");
            load.ExitCode.ShouldBe(0, "PHD2 did not take its settings");
        }

        var phd2 = new Phd2Program(program, output);
        try
        {
            await phd2.ListensAsync(cancellationToken);
            return phd2;
        }
        catch
        {
            await phd2.DisposeAsync();
            throw;
        }
    }

    /// <summary>
    /// The form in which PHD2 itself writes its settings to a file (its option <c>-s</c>): a path, the kind of value (1 text, 2 yes or no, 3 a whole number, 4 a
    /// decimal one) and the value.
    /// </summary>
    private static string Settings()
    {
        // 1.53 arcseconds a pixel, of which a pulse moves the star by 7: a calibration takes half a minute.
        string[] guides = ["frame/focalLength\t3\t700", "camera/pixelsize\t4\t5.2", "scope/CalibrationDuration\t3\t750", "ExposureDurationMs\t3\t500"];
        // PHD2 gives up after sixty pulses, so they are short.
        string[] stands = ["SimCam/guide_rate\t4\t0", "scope/CalibrationDuration\t3\t50", "ExposureDurationMs\t3\t200"];

        return string.Join('\n', [
            "PHD Config 1",
            "/ConfigVersion\t3\t2001",
            "/currentProfile\t3\t1",
            "/ServerMode\t2\t1",
            .. Profile(1, OtherProfile, guides),
            .. Profile(2, ChosenProfile, guides),
            .. Profile(3, StuckProfile, stands),
            ""]);

        // As it comes, the simulated camera has hot pixels, noise ten times as strong as here, and a star barely wider than the narrowest PHD2 takes for one:
        // it was lost in every second exposure, and in every twenty-fifth with the noise alone.
        static string[] Profile(int id, string name, string[] mount) =>
        [
            $"/profile/{id}/name\t1\t{name}",
            $"/profile/{id}/camera/LastMenuChoice\t1\tSimulator",
            $"/profile/{id}/scope/LastMenuChoice\t1\tOn-camera",
            $"/profile/{id}/SimCam/nr_hot_pixels\t3\t0",
            $"/profile/{id}/SimCam/noise\t4\t0.2",
            $"/profile/{id}/guider/StarMinHFD\t4\t0.5",
            .. mount.Select(setting => $"/profile/{id}/{setting}"),
        ];
    }

    private static ProcessStartInfo StartInfo(string program, params string[] arguments)
        => new ProcessStartInfo(program, ["-i", $"{Instance}", .. arguments]) { UseShellExecute = false };

    private Process Start()
    {
        var info = StartInfo(_program);
        info.RedirectStandardOutput = info.RedirectStandardError = true;
        var process = Process.Start(info).ShouldNotBeNull();
        process.OutputDataReceived += Note;
        process.ErrorDataReceived += Note;
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        return process;

        void Note(object sender, DataReceivedEventArgs e)
        {
            if (e.Data is { Length: > 0 } line)
            {
                _said.Enqueue(line);
            }
        }
    }

    private async Task ListensAsync(CancellationToken cancellationToken)
    {
        var listens = await SimulatorTestHelpers.WaitAsync(SystemTimeProvider.Instance, async () =>
        {
            _process.HasExited.ShouldBeFalse("PHD2 ended before it took a connection");
            using var probe = new TcpClient();
            try
            {
                await probe.ConnectAsync(IPAddress.Loopback, Port, cancellationToken);
                return true;
            }
            catch (SocketException)
            {
                return false;
            }
        }, MaxStart, cancellationToken);
        listens.ShouldBeTrue($"PHD2 took no connection on port {Port} within {MaxStart.TotalSeconds:0} s");
    }

    /// <summary>Asks PHD2 over a connection of its own, so what it says does not go through the driver that is tested.</summary>
    public async Task<JsonElement> AskAsync(string method, CancellationToken cancellationToken)
    {
        using var connection = new JsonRpcOverTcpConnection();
        await connection.ConnectAsync(new IPEndPoint(IPAddress.Loopback, Port), cancellationToken);
        using var client = new JsonRpcClient(connection);
        using var over = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var reading = client.ReceiveLoopAsync(over.Token);
        try
        {
            using var answer = await client.CallAsync(method, writeParams: null, cancellationToken);
            return answer.RootElement.GetProperty("result").Clone();
        }
        finally
        {
            await over.CancelAsync();
            await Task.WhenAny(reading); // it ends on the cancellation, with or without a fault
        }
    }

    /// <summary>Closes PHD2 in good order, as its user does.</summary>
    public async Task CloseAsync(CancellationToken cancellationToken)
    {
        await AskAsync("shutdown", cancellationToken);
        (await BoundedProcess.WaitForExitOrKillAsync(_process, MaxExit, SystemTimeProvider.Instance, cancellationToken)).ShouldBeTrue("PHD2 did not close");
    }

    /// <summary>Ends PHD2 without a word, as a crash does.</summary>
    public async Task KillAsync(CancellationToken cancellationToken)
    {
        _process.Kill();
        await _process.WaitForExitAsync(cancellationToken);
    }

    /// <summary>Starts PHD2 once it is gone, with the settings it had.</summary>
    public async Task StartAgainAsync(CancellationToken cancellationToken)
    {
        _process.HasExited.ShouldBeTrue();
        _process.Dispose();
        _process = Start();
        await ListensAsync(cancellationToken);
    }

    /// <summary>PHD2 hangs from here on: its window stands, its port takes connections, and nothing is answered.</summary>
    [UnsupportedOSPlatform("windows")]
    public void Freeze() => Signal(OperatingSystem.IsMacOS() ? 17 : 19);

    /// <summary>PHD2 goes on where it was frozen.</summary>
    [UnsupportedOSPlatform("windows")]
    public void Thaw() => Signal(OperatingSystem.IsMacOS() ? 19 : 18);

    [UnsupportedOSPlatform("windows")]
    private void Signal(int signal) => Kill(_process.Id, signal).ShouldBe(0, $"signal {signal} did not reach PHD2");

    [DllImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static extern int Kill(int process, int signal);

    public async ValueTask DisposeAsync()
    {
        BoundedProcess.KillTree(_process); // a frozen one too: nothing holds this signal back
        await _process.WaitForExitAsync(CancellationToken.None);
        _process.Dispose();

        foreach (var line in _said)
        {
            _output.WriteLine($"PHD2 wrote: {line}");
        }
    }
}
