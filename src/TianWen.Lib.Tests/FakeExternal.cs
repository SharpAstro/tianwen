using Meziantou.Extensions.Logging.Xunit.v3;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Astrometry.Catalogs;
using TianWen.Lib.Connections;
using TianWen.Lib.Devices;
using TianWen.Lib.Devices.Usb;
using TianWen.Lib.Imaging;
using Xunit;

namespace TianWen.Lib.Tests;

public class FakeExternal : IExternal
{
    private readonly FakeTimeProviderWrapper _timeProvider;

    public FakeExternal(ITestOutputHelper testOutputHelper, FakeTimeProviderWrapper timeProvider, DirectoryInfo? root = null, [CallerMemberName] string? callerName = null)
    {
        _timeProvider = timeProvider;

        if (string.IsNullOrWhiteSpace(callerName))
        {
            throw new ArgumentNullException(nameof(callerName));
        }

        var testRoot = root ?? new DirectoryInfo(SharedTestData.CreateTempTestOutputDir(callerName));
        ProfileFolder = testRoot.CreateSubdirectory("profiles");
        AppDataFolder = testRoot.CreateSubdirectory("output");
        ImageOutputFolder = testRoot.CreateSubdirectory("images");

        AppLogger = CreateLogger(testOutputHelper);
    }

    /// <summary>
    /// Convenience constructor that creates a <see cref="FakeTimeProviderWrapper"/> internally.
    /// Use the 2-arg constructor when you need direct access to the wrapper (e.g. for <c>Advance</c>).
    /// </summary>
    public FakeExternal(ITestOutputHelper testOutputHelper, DirectoryInfo? root = null, DateTimeOffset? now = null, TimeSpan? autoAdvanceAmount = null, [CallerMemberName] string? callerName = null)
        : this(testOutputHelper, new FakeTimeProviderWrapper(now, autoAdvanceAmount), root, callerName)
    {
    }

    public static ILogger CreateLogger(ITestOutputHelper testOutputHelper) => new XUnitLoggerProvider(testOutputHelper, false).CreateLogger("Test");

    public DirectoryInfo ProfileFolder { get; private set; }

    public DirectoryInfo AppDataFolder { get; private set; }

    public DirectoryInfo ImageOutputFolder { get; private set; }

    /// <summary>False makes this the storage of a browser tab, which is gone at the next load.</summary>
    public bool AppDataIsKept { get; set; } = true;

    public ILogger AppLogger { get; }

    /// <summary>
    /// Optional catalog DB for tests. Set explicitly when catalog-based star rendering is needed. The provider
    /// <see cref="BuildServiceProvider(ILoggerProvider?, LogLevel)"/> builds registers <see cref="ICelestialObjectDB"/> with a
    /// factory that reads this when first resolved, and THROWS while it is unset (a failed catalogue, to the callers).
    /// </summary>
    public ICelestialObjectDB? CelestialObjectDB { get; set; }

    /// <summary>What USB did, for a run that asks (#1745). Unset, the provider has none, as on a host that does not watch USB.</summary>
    public IUsbHistory? UsbHistory { get; set; }

    /// <summary>The clock of the devices the provider's hub makes (<see cref="SessionTestContext.RunClock"/>). Unset, they have <see cref="TimeProvider"/>.</summary>
    internal DeviceClock? RunClock { get; set; }

    internal FakeTimeProviderWrapper TimeProvider => _timeProvider;

    public virtual Task<IUtf8TextBasedConnection> ConnectGuiderAsync(EndPoint address, CommunicationProtocol protocol = CommunicationProtocol.JsonRPC, CancellationToken cancellationToken = default)
        => throw new ArgumentException($"No guider connection defined for address={address}", nameof(address));

    public virtual ValueTask<ISerialConnection> OpenSerialDeviceAsync(string address, int baud, Encoding encoding, bool assertControlLines = false, CancellationToken cancellationToken = default)
        => throw new ArgumentException($"Failed to instantiate serial device at address={address}", nameof(address));

    /// <summary>Maximum number of FITS files to write to disk. Default 1 to reduce test I/O.</summary>
    public int MaxFitsWrites { get; set; } = 1;

    private int _fitsWriteCount;

    /// <summary>
    /// Writes FITS to disk (up to <see cref="MaxFitsWrites"/>), then skips disk I/O for subsequent frames.
    /// Always advances fake time to simulate write duration.
    /// </summary>
    public async ValueTask WriteFitsFileAsync(Image image, string fileName)
    {
        if (Interlocked.Increment(ref _fitsWriteCount) <= MaxFitsWrites)
        {
            var sw = Stopwatch.StartNew();
            await Task.Run(() => image.WriteToFitsFile(fileName)).ConfigureAwait(false);
            sw.Stop();
            _timeProvider.Advance(sw.Elapsed);
        }
        else
        {
            // Skip disk I/O but still advance time (~50ms simulated write)
            _timeProvider.Advance(TimeSpan.FromMilliseconds(50));
        }
    }

    public virtual IReadOnlyList<string> EnumerateAvailableSerialPorts(ResourceLock resourceLock) => [];

    public virtual string? ReasonNotToProbeSerialPort(string port) => null;

    public virtual Devices.Discovery.SerialPortIdentity? SerialPortIdentityOf(string port) => null;

    public virtual IReadOnlyList<Devices.Discovery.ListedSerialPort> ListSerialPorts() => [];

    public virtual bool IsSerialPortInUse(string port) => false;

    public ValueTask<ResourceLock> WaitForSerialPortEnumerationAsync(CancellationToken cancellationToken) => ValueTask.FromResult(ResourceLock.AlwaysUnlocked);

    /// <summary>
    /// Builds a minimal <see cref="IServiceProvider"/> that resolves <see cref="IExternal"/>,
    /// <see cref="ITimeProvider"/> and <see cref="IDeviceHub"/>.
    /// Use when constructing <see cref="Sequencing.ControllableDeviceBase{TDriver}"/> subclasses in tests.
    /// <para>
    /// The hub starts empty, so <c>TryGetConnectedDriver</c> misses and every device still instantiates
    /// its own driver exactly as before -- nothing about driver creation changes. What it adds is a real
    /// <b>ownership</b> surface, so a session under test genuinely claims and releases its rig
    /// (<c>DeviceOwnershipTests</c>). Without it every session test would silently take the
    /// no-hub path and a leaked lease would go unnoticed until it stranded a real user's rig.
    /// </para>
    /// </summary>
    public IServiceProvider BuildServiceProvider() => BuildServiceProvider(logTo: null);

    /// <summary>
    /// <see cref="BuildServiceProvider()"/>, with every logger it hands out writing to <paramref name="logTo"/> at
    /// Information and above when one is given: a <see cref="Sequencing.Session"/> takes its logger from the provider, so
    /// this is what puts a session's own account of a run (an AutoFocus rung's star count, a fit that did not converge)
    /// beside a failed assertion. Without one the provider's loggers write nowhere.
    /// </summary>
    public IServiceProvider BuildServiceProvider(ITestOutputHelper? logTo) =>
        BuildServiceProvider(logTo is null ? null : new XUnitLoggerProvider(logTo, false), LogLevel.Information);

    /// <summary><see cref="BuildServiceProvider()"/>, with every logger it hands out writing to <paramref name="logTo"/> from <paramref name="minimumLevel"/> up.</summary>
    public IServiceProvider BuildServiceProvider(ILoggerProvider? logTo, LogLevel minimumLevel)
    {
        var services = new ServiceCollection()
            .AddSingleton<IExternal>(this)
            .AddSingleton<ITimeProvider>(_timeProvider)
            .AddSingleton<IDeviceHub, DeviceHub>()
            // MS DI caches a singleton only once its factory has returned, so a test that sets CelestialObjectDB after
            // building the provider still gets it on the first resolve after that.
            .AddSingleton<ICelestialObjectDB>(_ => CelestialObjectDB ?? throw new InvalidOperationException("CelestialObjectDB not configured in FakeExternal"))
            .AddLogging(builder =>
            {
                if (logTo is not null)
                {
                    builder.SetMinimumLevel(minimumLevel).AddProvider(logTo);
                }
            });
        if (UsbHistory is { } usb)
        {
            services.AddSingleton(usb);
        }
        if (RunClock is { } runClock)
        {
            services.AddSingleton<IDeviceHub>(provider => ClockPerDevice.Hub(provider, runClock));
        }
        return services.BuildServiceProvider();
    }
}
