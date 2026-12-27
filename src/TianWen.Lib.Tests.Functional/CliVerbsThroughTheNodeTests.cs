using System;
using System.CommandLine;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Console.Lib;
using Meziantou.Extensions.Logging.Xunit.v3;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using TianWen.Cli;
using TianWen.Hosting;
using TianWen.Hosting.Dto;
using TianWen.Lib.Devices;
using TianWen.Lib.Devices.Fake;
using TianWen.Lib.Sequencing;
using TianWen.RemoteClient;
using TianWen.UI.Abstractions;
using Xunit;

namespace TianWen.Lib.Tests.Functional;

/// <summary>
/// The CLI's rig verbs are this computer's node's clients (P6 of docs/plans/hardware-in-the-server.md, #936): a profile is
/// read from and written through the node's one profile writer, the devices are the node's listing, and a dark library and
/// a flat run are the node's runs, followed from here and stopped there. The real verbs and the real <see cref="ConsoleHost"/>
/// over a real node on its socket.
/// </summary>
[Collection("NodeProcesses")]
public class CliVerbsThroughTheNodeTests(ITestOutputHelper output)
{
    /// <summary>What a verb writes, to be read while the verb still runs, on a thread of its own. A StringWriter is for one thread only.</summary>
    private sealed class SharedWriter : TextWriter
    {
        private readonly StringBuilder _text = new StringBuilder();
        private readonly Lock _gate = new Lock();

        public override Encoding Encoding => Encoding.Unicode;

        public override void Write(char value)
        {
            lock (_gate)
            {
                _text.Append(value);
            }
        }

        public override void Write(char[] buffer, int index, int count)
        {
            lock (_gate)
            {
                _text.Append(buffer, index, count);
            }
        }

        public override void Write(string? value)
        {
            lock (_gate)
            {
                _text.Append(value);
            }
        }

        public override string ToString()
        {
            lock (_gate)
            {
                return _text.ToString();
            }
        }
    }

    private sealed class Cli : IAsyncDisposable
    {
        private readonly ILoggerFactory _logs;

        private Cli(NodeHarness node, ConsoleHost host, SharedWriter written, SharedWriter errors, ILoggerFactory logs)
        {
            _logs = logs;
            Node = node;
            Host = host;
            Written = written;
            Errors = errors;
            Client = NodeTestClients.ClientOf(node.Client);
        }

        public NodeHarness Node { get; }
        public ConsoleHost Host { get; }
        public SharedWriter Written { get; }
        public SharedWriter Errors { get; }

        /// <summary>Another client of the same node, for what the verbs do not say.</summary>
        public TianWenNodeClient Client { get; }

        public IDeviceHub Hub => Node.App.Services.GetRequiredService<IDeviceHub>();

        public static async Task<Cli> StartAsync(ITestOutputHelper output, CancellationToken ct, Action<IServiceCollection>? configure = null)
        {
            var node = await NodeHarness.StartAsync(output, ct, configure, onItsSocket: true);
            var socket = node.SocketPath ?? throw new InvalidOperationException("A node started on its own socket has one.");
            node.Factory.OnCreated = static controlled => RemoteSessionMirrorTests.Observing(controlled.Session);
            node.Factory.Initialised.TrySetResult();
            var written = new SharedWriter();
            var errors = new SharedWriter();
            // The CLI's own log goes to the test's output beside the node's: how its launcher found the node (or why it did
            // not) is what a hung verb leaves nowhere else (#2000: a flat run silent for 60 s with nothing logged on either side).
            var logs = LoggerFactory.Create(b => b.SetMinimumLevel(LogLevel.Debug).AddProvider(new XUnitLoggerProvider(output, false)));
            var host = new ConsoleHost(node.External, Substitute.For<IHostApplicationLifetime>(), Substitute.For<IVirtualTerminal>(),
                SystemTimeProvider.Instance, logs.CreateLogger<ConsoleHost>(),
                new LocalNodeOptions { NamedSocket = socket, AnotherAccountProbe = null, LocalOnly = LocalOnlyMode.Off }, written, errors);
            return new Cli(node, host, written, errors, logs);
        }

        /// <summary>The verbs as <c>tianwen</c> composes them, run on <paramref name="args"/>.</summary>
        public Task<int> RunAsync(CancellationToken ct, params string[] args)
        {
            var active = new Option<string?>("--active", "-a") { Recursive = true };
            var selector = new ProfileSelector(Host, active);
            var root = new RootCommand
            {
                Options = { active },
                Subcommands =
                {
                    new ProfileSubCommand(Host, active, selector).Build(),
                    new DeviceSubCommand(Host).Build(),
                    new NodeSubCommand(Host).Build(),
                    new DarksSubCommand(Host).Build(),
                    new FlatsSubCommand(Host, selector).Build(),
                },
            };
            return root.Parse(args).InvokeAsync(cancellationToken: ct);
        }

        public async Task<Profile> ProfileNamedAsync(string name, CancellationToken ct)
        {
            var listed = (await Client.GetProfilesAsync(ct)).Value.ShouldNotBeNull();
            var id = listed.ShouldHaveSingleItem().ProfileId;
            var detail = (await Client.GetProfileAsync(id, ct)).Value.ShouldNotBeNull();
            detail.Name.ShouldBe(name);
            return new Profile(detail.ProfileId, detail.Name, detail.Data.ShouldNotBeNull());
        }

        public async ValueTask DisposeAsync()
        {
            Host.Dispose();
            await Node.DisposeAsync();
            _logs.Dispose();
        }
    }

    [Fact(Timeout = 60_000)]
    public async Task ACliOnANodeOfTheOtherModeSaysSoOnItsErrors()
    {
        // The CLI has no notification feed: what the GUI and the TUI post as a warning, it writes where its errors go.
        var ct = TestContext.Current.CancellationToken;
        await using var node = await NodeHarness.StartAsync(output, ct,
            services => services.AddSingleton(new NodeListening(SocketPath: null, LanPort: null, LocalOnly: true)), onItsSocket: true);
        var socket = node.SocketPath ?? throw new InvalidOperationException("A node started on its own socket has one.");
        var errors = new StringWriter();
        using var host = new ConsoleHost(node.External, Substitute.For<IHostApplicationLifetime>(), Substitute.For<IVirtualTerminal>(),
            SystemTimeProvider.Instance, NullLogger<ConsoleHost>.Instance,
            new LocalNodeOptions { NamedSocket = socket, AnotherAccountProbe = null, LocalOnly = LocalOnlyMode.Off }, new StringWriter(), errors);

        (await host.NodeAsync(ct)).ShouldNotBeNull();

        errors.ToString().ShouldContain("is local-only");
    }

    [Fact(Timeout = 60_000)]
    public async Task ANodeOfAnotherAccountIsReadButCommandedOnlyUnderThatAccount()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var node = await NodeHarness.StartAsync(output, ct, onItsSocket: true, lanAsWell: true);
        var stored = new Profile(Guid.NewGuid(), "Their rig", ProfileData.Empty);
        await stored.SaveAsync(node.External, ct);
        var folder = Path.GetDirectoryName(node.SocketPath) ?? throw new InvalidOperationException("A node on its socket has a folder.");
        var errors = new SharedWriter();
        // No socket where this account looks, and a node answering on the port: one under another account.
        using var host = new ConsoleHost(node.External, Substitute.For<IHostApplicationLifetime>(), Substitute.For<IVirtualTerminal>(),
            SystemTimeProvider.Instance, NullLogger<ConsoleHost>.Instance,
            new LocalNodeOptions
            {
                SocketPath = Path.Combine(folder, "none.sock"), ServerDirectory = folder,
                AnotherAccountProbe = node.LanAddress, LocalOnly = LocalOnlyMode.Off,
            }, new SharedWriter(), errors);
        var active = new Option<string?>("--active", "-a") { Recursive = true };
        var selector = new ProfileSelector(host, active);
        var root = new RootCommand
        {
            Options = { active },
            Subcommands =
            {
                new DeviceSubCommand(host).Build(),
                new DarksSubCommand(host).Build(),
                new FlatsSubCommand(host, selector).Build(),
            },
        };

        (await host.ListDevicesAsync<Profile>(DeviceType.Profile, DeviceDiscoveryOption.None, ct))
            .ShouldHaveSingleItem().DisplayName.ShouldBe("Their rig", "what only reads is answered");
        await host.ListAllDevicesAsync(DeviceDiscoveryOption.Force, ct);
        errors.ToString().ShouldBeEmpty("a listing asks for no discovery, and so is refused nothing");

        foreach (var verb in new[] { new[] { "device", "discover" }, ["darks", "--exposure", "1"], ["flats", "--active", "Their rig"] })
        {
            (await root.Parse(verb).InvokeAsync(cancellationToken: ct)).ShouldBe(1, string.Join(' ', verb));
        }
        (await host.SaveProfileAsync(new Profile(Guid.NewGuid(), "Mine", ProfileData.Empty), ct)).ShouldBeNull();
        (await host.DeleteProfileAsync(stored, ct)).ShouldBeFalse();

        var said = errors.ToString();
        said.Split("run it under that account").Length.ShouldBe(6, $"each of the five says so: {said}");
        (await NodeTestClients.ClientOf(node.Client).GetProfilesAsync(ct)).Value.ShouldNotBeNull()
            .ShouldHaveSingleItem().Name.ShouldBe("Their rig");
    }

    [Fact(Timeout = 60_000)]
    public async Task AProfileIsCreatedAndEditedThroughTheNodesOneWriter()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var cli = await Cli.StartAsync(output, ct);

        (await cli.RunAsync(ct, "profile", "create", "CLI rig")).ShouldBe(0, cli.Errors.ToString());
        var created = await cli.ProfileNamedAsync("CLI rig", ct);
        cli.Written.ToString().ShouldContain($"Created new profile 'CLI rig' with ID {created.ProfileId}", Case.Sensitive,
            "the id is the one the node gave it");

        (await cli.RunAsync(ct, "profile", "set-mount", "--active", "CLI rig", "FakeMount1")).ShouldBe(0, cli.Errors.ToString());
        (await cli.RunAsync(ct, "profile", "set-mount-port", "--active", "CLI rig", "--port", "COM9", "--baud", "28800")).ShouldBe(0, cli.Errors.ToString());
        (await cli.RunAsync(ct, "profile", "set-site", "--active", "CLI rig", "--lat", "48.2", "--lon", "16.3")).ShouldBe(0, cli.Errors.ToString());

        cli.Errors.ToString().ShouldBeEmpty();
        var edited = (await cli.ProfileNamedAsync("CLI rig", ct)).Data.ShouldNotBeNull();
        DeviceBase.SameDevice(edited.Mount, new FakeDevice(DeviceType.Mount, 1).DeviceUri).ShouldBeTrue($"the mount: {edited.Mount}");
        (edited.Mount.QueryValue(DeviceQueryKey.Port), edited.Mount.QueryValue(DeviceQueryKey.Baud)).ShouldBe(("COM9", "28800"));
        (edited.SiteLatitude, edited.SiteLongitude).ShouldBe((48.2, 16.3));
    }

    [Fact(Timeout = 60_000)]
    public async Task AnEditMadeAgainstAProfileThatMovedOnKeepsBothChanges()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var cli = await Cli.StartAsync(output, ct);
        var stored = (await cli.Host.SaveProfileAsync(new Profile(Guid.NewGuid(), "Rig", ProfileData.Empty), ct)).ShouldNotBeNull();
        var read = (await cli.Host.ListDevicesAsync<Profile>(DeviceType.Profile, DeviceDiscoveryOption.None, ct)).ShouldHaveSingleItem();

        // Another client changes the site after this one read the profile.
        var theirs = (await cli.Client.GetProfileAsync(stored.ProfileId, ct)).Value.ShouldNotBeNull();
        (await cli.Client.UpdateProfileAsync(stored.ProfileId, EquipmentActions.SetSite(theirs.Data.ShouldNotBeNull(), 48.2, 16.3, null),
            theirs.Revision.ShouldNotBeNull(), name: null, ct)).IsSuccess.ShouldBeTrue();

        var camera = new FakeDevice(DeviceType.Camera, 1).DeviceUri;
        var saved = await cli.Host.SaveProfileAsync(read.WithData((read.Data ?? ProfileData.Empty) with
        {
            OTAs = [new OTAData("Scope", 500, camera, null, null, null, null, null)],
        }), ct);

        saved.ShouldNotBeNull(cli.Errors.ToString());
        var now = await cli.ProfileNamedAsync("Rig", ct);
        var data = now.Data.ShouldNotBeNull();
        data.OTAs.ShouldHaveSingleItem().Camera.ShouldBe(camera, "this client's change");
        data.SiteLatitude.ShouldBe(48.2, "the other client's, which the edit was made again onto");
    }

    [Fact(Timeout = 60_000)]
    public async Task ADeleteGoesToTheNodeWhichRefusesItsActiveProfile()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var cli = await Cli.StartAsync(output, ct);
        var active = (await cli.Host.SaveProfileAsync(new Profile(Guid.NewGuid(), "Active rig", ProfileData.Empty), ct)).ShouldNotBeNull();
        (await cli.Host.SaveProfileAsync(new Profile(Guid.NewGuid(), "Spare rig", ProfileData.Empty), ct)).ShouldNotBeNull();
        await cli.Node.Node.SetActiveProfileAsync(active.ProfileId, ct);

        await cli.RunAsync(ct, "profile", "delete", "Active rig");
        (await cli.RunAsync(ct, "profile", "delete", "Spare rig")).ShouldBe(0);

        cli.Errors.ToString().ShouldContain("The node did not delete the profile");
        var left = (await cli.Client.GetProfilesAsync(ct)).Value.ShouldNotBeNull();
        left.ShouldHaveSingleItem().Name.ShouldBe("Active rig");
        cli.Written.ToString().ShouldContain("Deleted profile 'Spare rig'");
    }

    private static bool IsFake(DeviceBase device) => string.Equals(device.DeviceClass, nameof(FakeDevice), StringComparison.OrdinalIgnoreCase);

    [Fact(Timeout = 60_000)]
    public async Task TheDevicesAreTheNodesListing()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var cli = await Cli.StartAsync(output, ct);

        var withFakes = await cli.Host.ListAllDevicesAsync(DeviceDiscoveryOption.IncludeFake, ct);
        var real = await cli.Host.ListAllDevicesAsync(DeviceDiscoveryOption.None, ct);

        withFakes.ShouldContain(static d => d.DeviceType == DeviceType.Camera && IsFake(d), "the node lists the fake rig");
        real.ShouldNotContain(static d => IsFake(d), "a fake is shown only when asked for");
        withFakes.ShouldNotContain(static d => d.DeviceType == DeviceType.Profile, "a profile is not a device to list");

        // Discovery is the node's job: run before the first listing, and again whenever the verb asks for one.
        async Task<int> DiscoveriesAsync() => (await cli.Client.GetJobsAsync(ct)).Value.ShouldNotBeNull()
            .Count(static j => j.Kind == "discover" && j.State == Hosting.Dto.JobState.Succeeded);
        var before = await DiscoveriesAsync();
        before.ShouldBeGreaterThan(0, "the first listing waited for the node to discover");
        (await cli.RunAsync(ct, "device", "discover")).ShouldBe(0, cli.Errors.ToString());
        (await DiscoveriesAsync()).ShouldBeGreaterThan(before, "`device discover` runs the node's discovery");
    }

    [Fact(Timeout = 90_000)]
    public async Task ADarkLibraryIsTheNodesRunAndTheCameraItConnectedIsGivenBack()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var cli = await Cli.StartAsync(output, ct);
        var camera = (await cli.Host.ListAllDevicesAsync(DeviceDiscoveryOption.IncludeFake, ct))
            .First(static d => d.DeviceType == DeviceType.Camera);
        cli.Hub.IsConnected(camera.DeviceUri).ShouldBeFalse("premise: the node has not connected it");

        var exit = await cli.RunAsync(ct, "darks", "--exposure", "0.05", "--count", "2", "--camera", camera.DisplayName);

        exit.ShouldBe(0, cli.Errors.ToString());
        cli.Written.ToString().ShouldContain("[dark] 2 frame(s), sensor");
        cli.Hub.IsConnected(camera.DeviceUri).ShouldBeFalse("what the verb connected, it disconnected");
        var library = (await cli.Client.GetDarkLibraryAsync(ct)).Value.ShouldNotBeNull();
        library.Frames.Length.ShouldBe(2, "the node's run took them");
    }

    // The cooling itself is the dark run's, pinned by DarkFrameRunCoolingTests; here the verb has to hand its knobs to the
    // node's run and give back what it connected. The node keeps its real clock (its loops spin on a fake one), but its dark
    // run ramps on the fake clock, as no test waits out a cooler ramp in real time. The fake sensor starts at 20 °C beside a
    // 20 °C heat sink.
    private async Task<(Cli Cli, DeviceBase Camera)> CliWithTheFakeCameraAsync(CancellationToken ct)
    {
        var cli = await Cli.StartAsync(output, ct, static services => services.AddSingleton(sp =>
            new DarkFrameRun(sp.GetRequiredService<IExternal>(), new FakeTimeProviderWrapper(), NullLogger<DarkFrameRun>.Instance)));
        var camera = (await cli.Host.ListAllDevicesAsync(DeviceDiscoveryOption.IncludeFake, ct))
            .First(static d => d.DeviceType == DeviceType.Camera && IsFake(d));
        return (cli, camera);
    }

    [Fact(Timeout = 60_000)]
    public async Task ASetpointGoesToTheNodesRunAndACameraTheVerbConnectedIsGivenBackThroughTheWarmUp()
    {
        var ct = TestContext.Current.CancellationToken;
        var (cli, camera) = await CliWithTheFakeCameraAsync(ct);
        await using var _ = cli;
        cli.Hub.IsConnected(camera.DeviceUri).ShouldBeFalse("premise: the verb connects it");

        // 19 °C: the cooler is ON when the verb gives the camera back, and within a degree of the heat sink, so the node's
        // warm-up (on its real clock) has no step to wait out before it switches the cooler off and disconnects.
        var exit = await cli.RunAsync(ct, "darks", "--exposure", "0.05", "--count", "1", "--setpoint", "19", "--camera", camera.DisplayName);

        exit.ShouldBe(0, $"{cli.Written}{cli.Errors}");
        var library = (await cli.Client.GetDarkLibraryAsync(ct)).Value.ShouldNotBeNull();
        library.SetpointC.ShouldBe(19, "the setpoint is the node's run's, not the verb's");
        library.Frames.ShouldHaveSingleItem().SensorTemperatureC.ShouldBe(19);
        // A plain disconnect is refused while the cooler is on: the verb used one, which left a camera it had cooled connected.
        cli.Hub.IsConnected(camera.DeviceUri).ShouldBeFalse($"given back: {cli.Written}");
        cli.Written.ToString().ShouldNotContain("was left connected");
    }

    [Fact(Timeout = 60_000)]
    public async Task ACameraAlreadyConnectedIsHeldColdUnlessTheVerbIsAskedToWarmIt()
    {
        var ct = TestContext.Current.CancellationToken;
        var (cli, camera) = await CliWithTheFakeCameraAsync(ct);
        await using var _ = cli;
        var connect = (await cli.Client.ConnectDeviceAsync(camera.DeviceUri, ct)).Value.ShouldNotBeNull();
        (await cli.Client.UntilEndedAsync(connect, cli.Host.TimeProvider, ct)).Value.ShouldNotBeNull().State.ShouldBe(JobState.Succeeded);
        cli.Hub.TryGetConnectedDriver<ICameraDriver>(camera.DeviceUri, out var driver).ShouldBeTrue();

        (await cli.RunAsync(ct, "darks", "--exposure", "0.05", "--count", "1", "--setpoint", "-5", "--camera", camera.DisplayName))
            .ShouldBe(0, $"{cli.Written}{cli.Errors}");
        cli.Hub.IsConnected(camera.DeviceUri).ShouldBeTrue("a camera the verb found connected stays connected");
        (await driver.GetCoolerOnAsync(ct)).ShouldBeTrue("and held at its setpoint");
        cli.Hub.TryGetCoolerIntent(camera.DeviceUri, out var held).ShouldBeTrue();
        held.ShouldBe(CoolerIntent.CoolTo(-5));

        (await cli.RunAsync(ct, "darks", "--exposure", "0.05", "--count", "1", "--warm-when-finished", "--camera", camera.DisplayName))
            .ShouldBe(0, $"{cli.Written}{cli.Errors}");
        cli.Hub.IsConnected(camera.DeviceUri).ShouldBeTrue("warming leaves it connected");
        (await driver.GetCoolerOnAsync(ct)).ShouldBeFalse("--warm-when-finished reached the node's run");
        cli.Hub.TryGetCoolerIntent(camera.DeviceUri, out var off).ShouldBeTrue();
        off.ShouldBe(CoolerIntent.Off);
    }

    [Fact(Timeout = 60_000)]
    public async Task ASetpointThatIsNoTemperatureIsRefusedBeforeTheCameraIsTouched()
    {
        var ct = TestContext.Current.CancellationToken;
        var (cli, camera) = await CliWithTheFakeCameraAsync(ct);
        await using var _ = cli;

        var exit = await cli.RunAsync(ct, "darks", "--exposure", "0.05", "--count", "2", "--setpoint", "NaN", "--camera", camera.DisplayName);

        exit.ShouldBe(1);
        cli.Written.ToString().ShouldContain("--setpoint must be a temperature");
        (await cli.Client.GetDarkLibraryAsync(ct)).Value.ShouldBeNull("no library was started");
        cli.Hub.IsConnected(camera.DeviceUri).ShouldBeFalse("nothing was connected");
    }

    /// <param name="missing">What the run says is missing of the flats it was asked for: a script that goes on with them has to know.</param>
    /// <param name="exitCode">What the verb answers then.</param>
    [Theory(Timeout = 60_000)]
    [InlineData(null, 0)]
    [InlineData("30 flats were taken. The sky was too dark already for Ha.", 2)]
    public async Task TheFlatsVerbFollowsTheNodesRunToItsOwnEndAndSaysHowItEnded(string? missing, int exitCode)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var cli = await Cli.StartAsync(output, ct);
        (await cli.Host.SaveProfileAsync(new Profile(Guid.NewGuid(), "Flat rig", ProfileData.Empty), ct)).ShouldNotBeNull();

        var verb = cli.RunAsync(ct, "flats", "--active", "Flat rig");
        while (cli.Node.Factory.Created.IsEmpty && !verb.IsCompleted)
        {
            await Task.Delay(20, ct);
        }
        var run = cli.Node.Factory.Created.ShouldHaveSingleItem($"the flat run never reached the node: {cli.Errors}");
        // Once the verb has read the run going on, the run ends: the verb must have kept following it to see how.
        bool SawAPhase() => cli.Written.ToString().Split('\n', StringSplitOptions.TrimEntries)
            .Any(static line => Enum.GetNames<SessionPhase>().Any(phase => line == $"[flats] {phase}"));
        while (!SawAPhase() && !verb.IsCompleted)
        {
            await Task.Delay(20, ct);
        }
        SawAPhase().ShouldBeTrue("premise: the verb read the run going on");
        run.Session.Phase.Returns(SessionPhase.Complete);
        run.Session.FailureReason.Returns(missing);
        run.EndsOnItsOwn.TrySetResult();
        run.Finalise.TrySetResult();

        (await verb).ShouldBe(exitCode, $"{cli.Written}{cli.Errors}");
        cli.Written.ToString().ShouldContain("[flats] complete:");
        cli.Errors.ToString().ShouldBe(missing is null ? "" : $"[flats] {missing}{Environment.NewLine}");
    }

    [Fact(Timeout = 60_000)]
    public async Task AFlatRunIsTheNodesRunWithTheCommandsKnobsAndACtrlCStopsItThere()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var cli = await Cli.StartAsync(output, ct);
        (await cli.Host.SaveProfileAsync(new Profile(Guid.NewGuid(), "Flat rig",
            EquipmentActions.SetSite(ProfileData.Empty, 48.2, 16.3, null)), ct)).ShouldNotBeNull();
        using var ctrlC = CancellationTokenSource.CreateLinkedTokenSource(ct);

        var verb = cli.RunAsync(ctrlC.Token, "flats", "--active", "Flat rig", "--count", "3", "--brightness", "40");
        while (cli.Node.Factory.Created.IsEmpty && !verb.IsCompleted)
        {
            await Task.Delay(20, ct);
        }
        cli.Node.Factory.Created.IsEmpty.ShouldBeFalse($"the flat run never reached the node: {cli.Errors}");
        var run = cli.Node.Factory.Created.Last();
        await run.Started.Task.WaitAsync(ct);

        run.Configuration.FlatsPerFilter.ShouldBe(3);
        run.Configuration.FlatCalibratorBrightnessPercent.ShouldBe(40);
        run.Configuration.UnattendedPromptResponse.ShouldBe(UnattendedPromptResponse.Proceed,
            "an operator typed the command, and there is nobody else to ask");
        run.Configuration.SiteLatitude.ShouldBe(48.2, 1e-9);

        await ctrlC.CancelAsync();
        await run.Cancelled.Task.WaitAsync(ct);
        run.Finalise.TrySetResult();
        try
        {
            await verb;
        }
        catch (OperationCanceledException)
        {
            // How a cancelled command ends is the command line's business; that the node's run was stopped is this test's.
        }
        cli.Written.ToString().ShouldContain("stopping the flat run on the node");
    }

    [Fact(Timeout = 60_000)]
    public async Task ACtrlCWhileTheFlatRunIsStartingStillStopsItOnTheNode()
    {
        // The window the test above hit by chance once a run in a few dozen (#2000): the node has begun the run, and the
        // Ctrl+C lands before its answer to the start reaches the command. The node's own creation of the run presses it here,
        // so the cancel is in flight with the start every time; the run must still be stopped on the node. One that the stop finds
        // before its first step never begins, so nothing here waits for it to have been cancelled: that hung the test for its 60 s.
        var ct = TestContext.Current.CancellationToken;
        await using var cli = await Cli.StartAsync(output, ct);
        (await cli.Host.SaveProfileAsync(new Profile(Guid.NewGuid(), "Flat rig",
            EquipmentActions.SetSite(ProfileData.Empty, 48.2, 16.3, null)), ct)).ShouldNotBeNull();
        using var ctrlC = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var observe = cli.Node.Factory.OnCreated;
        cli.Node.Factory.OnCreated = controlled =>
        {
            observe?.Invoke(controlled);
            ctrlC.Cancel();
        };

        var verb = cli.RunAsync(ctrlC.Token, "flats", "--active", "Flat rig");
        while (cli.Node.Factory.Created.IsEmpty && !verb.IsCompleted)
        {
            await Task.Delay(20, ct);
        }
        cli.Node.Factory.Created.IsEmpty.ShouldBeFalse($"the flat run never reached the node: {cli.Errors}");
        var run = cli.Node.Factory.Created.Last();

        run.Finalise.TrySetResult();
        try
        {
            await verb;
        }
        catch (OperationCanceledException)
        {
            // As above: how a cancelled command ends is the command line's business.
        }
        cli.Written.ToString().ShouldContain("stopping the flat run on the node");
        while (cli.Node.Node.IsRunning)
        {
            await Task.Delay(20, ct);
        }
        (!run.Started.Task.IsCompleted || run.RunToken.IsCancellationRequested).ShouldBeTrue("a run that began was not cancelled");
    }

    [Fact(Timeout = 60_000)]
    public async Task ALaptopsRequestForControlIsAnsweredAndRevokedFromATerminal()
    {
        // A headless rig's owner, over SSH: the request a laptop made (P6b, #1021), answered by the node verbs.
        var ct = TestContext.Current.CancellationToken;
        await using var cli = await Cli.StartAsync(output, ct);
        var access = cli.Node.App.Services.GetRequiredService<NodeAccess>();

        (await cli.RunAsync(ct, "node", "allow")).ShouldBe(1, "nothing is waiting");
        using var laptop = await AskingWindow.AskAsync(access, "laptop", IPAddress.Parse("192.168.1.20"), ct);
        (await cli.RunAsync(ct, "node", "requests")).ShouldBe(0, cli.Errors.ToString());
        cli.Written.ToString().ShouldContain("'laptop' (192.168.1.20) asks to control this rig");
        cli.Written.ToString().ShouldNotContain(laptop.Code, Case.Sensitive, "the code is the asking window's to show");

        (await cli.RunAsync(ct, "node", "allow")).ShouldBe(0, "with no code it says who waits");
        access.Poll(laptop.Ticket.Id, laptop.Ticket.Secret).State.ShouldBe(ControlRequestState.Pending, "nothing is allowed without the code");
        (await cli.RunAsync(ct, "node", "allow", laptop.WrongCode)).ShouldBe(1);
        cli.Errors.ToString().ShouldContain("2");
        cli.Written.ToString().ShouldNotContain(Spaced(laptop.SecondCode), Case.Sensitive, "no second code before the first was right");

        // As the screen shows it, so two arguments.
        (await cli.RunAsync(ct, "node", "allow", laptop.Code[..3], laptop.Code[3..])).ShouldBe(0, cli.Errors.ToString());
        cli.Written.ToString().ShouldContain($"Now type {Spaced(laptop.SecondCode)}");
        access.Poll(laptop.Ticket.Id, laptop.Ticket.Secret).State.ShouldBe(ControlRequestState.Granted);

        (await cli.RunAsync(ct, "node", "grants")).ShouldBe(0, cli.Errors.ToString());
        cli.Written.ToString().ShouldContain("laptop: granted control");
        (await cli.RunAsync(ct, "node", "revoke", "LAPTOP")).ShouldBe(0, cli.Errors.ToString());
        (await cli.Client.GetAccessAsync(ct)).Value.ShouldNotBeNull().Grants.ShouldBeEmpty("a grant is revoked by its label, as 'grants' shows it");

        using var second = await AskingWindow.AskAsync(access, "tablet", IPAddress.Parse("192.168.1.21"), ct);
        (await cli.RunAsync(ct, "node", "decline")).ShouldBe(0, cli.Errors.ToString());
        access.Poll(second.Ticket.Id, second.Ticket.Secret).State.ShouldBe(ControlRequestState.Declined);
    }

    private static string Spaced(string code) => TianWen.Hosting.Api.PairingCode.Spaced(code);

    [Fact(Timeout = 60_000)]
    public async Task AnApplicationTheRigRefusedIsAllowedAndRevokedFromATerminal()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var cli = await Cli.StartAsync(output, ct);
        var access = cli.Node.App.Services.GetRequiredService<NodeAccess>();
        var nina = IPAddress.Parse("192.168.1.30");
        access.RecordRefusal(nina, AppProtocol.Alpaca, "NINA/3.1", "42", "PUT /api/v1/camera/0/connected");

        (await cli.RunAsync(ct, "node", "requests")).ShouldBe(0, cli.Errors.ToString());
        cli.Written.ToString().ShouldContain("NINA/3.1 at 192.168.1.30, client 42: PUT /api/v1/camera/0/connected, once");

        (await cli.RunAsync(ct, "node", "allow", "192.168.1.30")).ShouldBe(0, cli.Errors.ToString());
        (await access.AppMayCommandAsync(nina, ct)).ShouldBeTrue();
        (await cli.RunAsync(ct, "node", "revoke", "192.168.1.30")).ShouldBe(0, cli.Errors.ToString());
        (await access.AppMayCommandAsync(nina, ct)).ShouldBeFalse();

        (await cli.RunAsync(ct, "node", "allow", "not-an-address")).ShouldBe(1);
        (await cli.RunAsync(ct, "node", "revoke", "nobody")).ShouldBe(1);
        cli.Errors.ToString().ShouldContain("Nothing called 'nobody' may command this rig");
    }
}
