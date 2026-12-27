using Meziantou.Extensions.Logging.Xunit.v3;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Shouldly;
using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Hosting;
using TianWen.Hosting.Extensions;
using TianWen.Lib.Devices;
using TianWen.Lib.Devices.Fake;
using TianWen.Lib.Extensions;
using TianWen.Lib.Sequencing;
using TianWen.RemoteClient;
using Xunit;

namespace TianWen.Lib.Tests.Functional;

/// <summary>
/// A real host over real HTTP whose session factory makes sessions that end only when the test says so:
/// the harness the node's lifecycle, configuration and event-stream tests share (P0b of
/// docs/plans/hardware-in-the-server.md, #752).
/// </summary>
internal sealed class NodeHarness : IAsyncDisposable
{
    public static readonly Guid ProfileId = new Guid("5a1ec7ed-0b0e-4e5d-9a5e-000000000001");

    private NodeHarness(WebApplication app, NodeTransport transport, ControlledSessionFactory factory, IExternal external, NodeLock? held, TempFolders folders)
    {
        App = app;
        Transport = transport;
        Client = NodeTestClients.Create(transport);
        Factory = factory;
        External = external;
        _held = held;
        _folders = folders;
    }

    private readonly NodeLock? _held;

    /// <summary>The node's data folder, and its socket's when it made one: deleted once it has stopped (#1197).</summary>
    private readonly TempFolders _folders;

    public WebApplication App { get; }

    /// <summary>How a client reaches this node: its own socket when started on one, else loopback TCP.</summary>
    public NodeTransport Transport { get; }

    /// <summary>The socket this node listens on, or null over loopback TCP.</summary>
    public string? SocketPath => _held?.SocketPath;

    public HttpClient Client { get; }

    /// <summary>
    /// The loopback TCP address of a node that listens on its socket AND on TCP, as a rig's node does
    /// (<c>lanAsWell</c>): where another computer's window reaches it. Null for a node on one of the two only.
    /// </summary>
    public Uri? LanAddress { get; private set; }

    public IExternal External { get; }

    public ControlledSessionFactory Factory { get; }

    public IHostedSession Node => App.Services.GetRequiredService<IHostedSession>();

    /// <param name="configure">Registers services last, over the node's own (a discovery a test controls).</param>
    /// <param name="socketPath">Listens on this socket, and on nothing else, as the machine's node does: taking its
    /// lock first, as every node must. Null listens on loopback TCP, unless <paramref name="onItsSocket"/>.</param>
    /// <param name="onItsSocket">Listens on a socket in a folder of its own, which the harness deletes when it is
    /// disposed: what a test passes when it needs a socket but not a particular one.</param>
    /// <param name="lanAsWell">On its socket, listens on loopback TCP as well (<see cref="LanAddress"/>), as a rig's node
    /// does: its own window by the socket, another computer's over TCP.</param>
    public static async Task<NodeHarness> StartAsync(ITestOutputHelper outputHelper, CancellationToken cancellationToken,
        Action<IServiceCollection>? configure = null, string? socketPath = null, bool onItsSocket = false, bool lanAsWell = false)
    {
        var folders = new TempFolders();
        try
        {
            if (onItsSocket)
            {
                socketPath ??= Path.Combine(folders.Create("tws").FullName, "node.sock");
            }

            return await StartAsync(outputHelper, configure, socketPath, lanAsWell, folders, cancellationToken);
        }
        catch
        {
            folders.Dispose();
            throw;
        }
    }

    private static async Task<NodeHarness> StartAsync(ITestOutputHelper outputHelper, Action<IServiceCollection>? configure,
        string? socketPath, bool lanAsWell, TempFolders folders, CancellationToken cancellationToken)
    {
        var startClock = System.Diagnostics.Stopwatch.StartNew();
        var builder = WebApplication.CreateBuilder();
        NodeLock? held = null;
        if (socketPath is null)
        {
            builder.WebHost.ListenOnLoopbackAsANode();
        }
        else if (NodeLock.TryAcquire(socketPath, out held, out var refusal))
        {
            builder.WebHost.ConfigureKestrel(kestrel => kestrel.ListenOnNodeSocket(held));
            if (lanAsWell)
            {
                builder.WebHost.ListenOnLoopbackAsANode();
            }
            builder.Services.AddSingleton(new NodeListening(socketPath, LanPort: null));
            builder.Services.AddNodeSharedMemory(held);
        }
        else
        {
            throw new InvalidOperationException($"The test node could not take the lock on {socketPath}", refusal);
        }
        // The node's own log goes to the test's output, which a TRX keeps for a failure: a node test that fails with
        // nothing but its assertion cannot say what the node was doing (#940). Timestamped, since what goes wrong
        // here is usually WHEN.
        builder.Logging.ClearProviders();
        builder.Logging.AddXunit(outputHelper, new XUnitLoggerOptions { IncludeCategory = true, IncludeLogLevel = true, TimestampFormat = "HH:mm:ss.fff" });
        builder.Logging.SetMinimumLevel(LogLevel.Debug);
        builder.Logging.AddFilter("Microsoft", LogLevel.Warning);

        var external = new FakeExternal(outputHelper, folders.Create("tw_"));
        var factory = new ControlledSessionFactory();
        builder.Services.AddSingleton<IExternal>(external);
        // A REAL clock: the node's background loops (the broadcaster's 1 s poll, the limit watcher) must wait
        // as they do in production. The fake clock's auto-advancing SleepAsync made them spin, which hid the
        // second a run's broadcaster used to miss (P0b item 13): attaching from a spinning poll is instant.
        builder.Services.AddSingleton<ITimeProvider>(SystemTimeProvider.Instance);
        builder.Services.AddAstrometry();
        builder.Services.AddFake();
        builder.Services.AddDevices();
        builder.Services.AddProfiles();
        builder.Services.AddSessionFactory();
        builder.Services.AddSingleton<LAN.Lib.IHostNameResolver>(NodeAccessForTests.NoHostNames.Instance);
        builder.Services.AddHostedSession();
        // Registered last, so it is the factory every endpoint resolves.
        builder.Services.AddSingleton<ISessionFactory>(factory);
        configure?.Invoke(builder.Services);

        var app = builder.Build();
        app.UseWebSockets();
        app.MapHostingApi();
        if (held is not null)
        {
            app.RestrictNodeSocketToItsOwner(held);
        }
        try
        {
            await app.StartAsync(cancellationToken);
        }
        catch
        {
            held?.Dispose();
            throw;
        }

        // Over TCP a node refuses a command without a grant (P6b, #1021): the test's client holds one.
        var transport = held is not null
            ? NodeTransport.OverSocket(held.SocketPath)
            : await NodeAccessForTests.TrustTheTestAsync(app, cancellationToken);
        var harness = new NodeHarness(app, transport, factory, external, held, folders)
        {
            LanAddress = held is not null && lanAsWell
                ? new Uri(app.Urls.Single(static url => url.StartsWith("http://127.0.0.1:", StringComparison.Ordinal)))
                : null,
        };
        // How long the node took to come up and answer its first request, so a slow CI start shows in the output.
        var hostedMs = startClock.ElapsedMilliseconds;
        try
        {
            using var first = await harness.Client.GetAsync("api/v1/node", cancellationToken);
            outputHelper.WriteLine($"{DateTime.Now:HH:mm:ss.fff} node started in {hostedMs} ms, first request answered {(int)first.StatusCode} after {startClock.ElapsedMilliseconds} ms in all");
        }
        catch
        {
            await harness.DisposeAsync();
            throw;
        }
        return harness;
    }

    /// <summary>
    /// An active profile whose one OTA has <paramref name="camera"/>, with <paramref name="mount"/> (none when null) at a
    /// site, and its filter wheel and focuser where given, all connected to the node's hub.
    /// </summary>
    public async Task ActivateRigAsync(FakeDevice camera, FakeDevice? mount, CancellationToken ct, FakeDevice? filterWheel = null, FakeDevice? focuser = null,
        FakeDevice? guideCamera = null, Uri? guider = null)
    {
        var ota = new OTAData("Test OTA", 400, camera.DeviceUri, null, focuser?.DeviceUri, filterWheel?.DeviceUri, null, null);
        var profile = new Profile(Guid.NewGuid(), "Test rig",
            new ProfileData(mount?.DeviceUri ?? NoneDevice.Instance.DeviceUri, guider ?? NoneDevice.Instance.DeviceUri, [ota],
                GuiderCamera: guideCamera?.DeviceUri, SiteLatitude: 48.2, SiteLongitude: 16.3));
        await profile.SaveAsync(External, ct);
        await Node.SetActiveProfileAsync(profile.ProfileId, ct);
        var hub = App.Services.GetRequiredService<IDeviceHub>();
        await hub.ConnectAsync(camera, ct);
        if (mount is not null)
        {
            await hub.ConnectAsync(mount, ct);
        }
        if (filterWheel is not null)
        {
            await hub.ConnectAsync(filterWheel, ct);
        }
        if (focuser is not null)
        {
            await hub.ConnectAsync(focuser, ct);
        }
        if (guideCamera is not null)
        {
            await hub.ConnectAsync(guideCamera, ct);
        }
    }

    /// <summary>Starts a session over HTTP and waits until its run has begun.</summary>
    public async Task<ControlledSession> StartSessionAsync(CancellationToken ct)
    {
        (await EnvelopeStatusAsync(Client.PostAsync($"/api/v1/session/start?profileId={ProfileId}", null, ct), ct)).ShouldBe(200);
        var session = Factory.Created.Last();
        await session.Started.Task.WaitAsync(ct);
        return session;
    }

    /// <summary>The envelope's status code, whatever the HTTP status says.</summary>
    public static async Task<int> EnvelopeStatusAsync(Task<HttpResponseMessage> request, CancellationToken ct)
    {
        using var response = await request;
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        return body.RootElement.GetProperty("statusCode").GetInt32();
    }

    /// <summary>The node's run task completes a moment after the session's own run returns.</summary>
    public async Task UntilTheNodeIsIdleAsync(CancellationToken ct)
    {
        // Bounded by the test's own timeout, as every wait here is (NodeWait).
        await NodeWait.UntilAsync("the node's run task to complete", _ => ValueTask.FromResult((!Node.IsRunning, Node.IsRunning ? "still running" : "idle")), ct);
    }

    public async ValueTask DisposeAsync()
    {
        // Whatever a test left running ends, so the host can stop.
        foreach (var session in Factory.Created)
        {
            session.EndsOnItsOwn.TrySetResult();
            session.Finalise.TrySetResult();
        }
        Factory.Initialised.TrySetResult();

        Client.Dispose();
        await App.StopAsync();
        // The rig's devices come down while the provider still answers: DI marks a provider disposed BEFORE it disposes its
        // singletons, and in that window a driver's timer on a clock a test keeps pumping (a fake camera's exposure timer
        // resolving its coupled mount) threw ObjectDisposedException on IServiceProvider out of the test (#2000, #1945). The hub's
        // own disposal, run again by the provider, finds nothing left to do.
        await App.Services.GetRequiredService<IDeviceHub>().DisposeAsync();
        await App.DisposeAsync();
        _held?.Dispose();
        _folders.Dispose();
    }
}

internal sealed class ControlledSessionFactory : ISessionFactory
{
    public TaskCompletionSource Initialised { get; } = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

    public int InitializeCalls => Volatile.Read(ref _initializeCalls);

    public ConcurrentQueue<ControlledSession> Created { get; } = new ConcurrentQueue<ControlledSession>();

    /// <summary>Applied to each session as it is created, before the node runs it.</summary>
    public Action<ControlledSession>? OnCreated { get; set; }

    private int _initializeCalls;

    public ValueTask InitializeAsync(CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _initializeCalls);
        return new ValueTask(Initialised.Task.WaitAsync(cancellationToken));
    }

    public ISession Create(Guid profileId, in SessionConfiguration configuration, ReadOnlySpan<ScheduledObservation> observations)
    {
        var session = new ControlledSession(configuration, [.. observations]);
        OnCreated?.Invoke(session);
        Created.Enqueue(session);
        return session.Session;
    }
}

/// <summary>A session that runs until cancelled or told it ended, then "finalises" until told it is done.</summary>
internal sealed class ControlledSession
{
    private int _running;
    private int _disposals;
    private int _disposedWhileRunning;

    public ControlledSession(SessionConfiguration configuration, ScheduledObservation[]? observations = null)
    {
        Configuration = configuration;
        Observations = observations ?? [];
        Session = Substitute.For<ISession>();
        Session.RunAsync(Arg.Any<CancellationToken>()).Returns(call => RunAsync(call.Arg<CancellationToken>()));
        Session.RunFlatsOnlyAsync(Arg.Any<TwilightPeriod>(), Arg.Any<CancellationToken>())
            .Returns(call => RunAsync(call.ArgAt<CancellationToken>(1)));
        Session.DisposeAsync().Returns(_ =>
        {
            Interlocked.Increment(ref _disposals);
            if (Volatile.Read(ref _running) == 1)
            {
                Interlocked.Increment(ref _disposedWhileRunning);
            }
            return ValueTask.CompletedTask;
        });
    }

    public ISession Session { get; }
    public SessionConfiguration Configuration { get; }

    /// <summary>The schedule the session was made with: what a client pushed, or the node's target queue.</summary>
    public ScheduledObservation[] Observations { get; }

    public CancellationToken RunToken { get; private set; }
    public TaskCompletionSource Started { get; } = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Cancelled { get; } = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource EndsOnItsOwn { get; } = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Finalise { get; } = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Ended { get; } = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    public int Disposals => Volatile.Read(ref _disposals);
    public int DisposedWhileRunning => Volatile.Read(ref _disposedWhileRunning);

    /// <summary>Run as the node releases the run's body, before anything else it does: a run's first act.</summary>
    public Action? AtRunStart { get; set; }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        AtRunStart?.Invoke();
        RunToken = cancellationToken;
        Volatile.Write(ref _running, 1);
        using var registration = cancellationToken.Register(() => Cancelled.TrySetResult());
        Started.TrySetResult();
        try
        {
            await EndsOnItsOwn.Task.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            // Aborted: the real session goes on to its Finalise, and so does this one.
        }
        await Finalise.Task;
        Volatile.Write(ref _running, 0);
        Ended.TrySetResult();
    }
}

/// <summary>A request body that never arrives, so the request stays in flight until the client abandons it.</summary>
internal sealed class NeverEndingStream : Stream
{
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        await Task.Delay(Timeout.Infinite, cancellationToken);
        return 0;
    }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
