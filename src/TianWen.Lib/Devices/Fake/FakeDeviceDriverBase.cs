using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Concurrent;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace TianWen.Lib.Devices.Fake;

internal abstract class FakeDeviceDriverBase(FakeDevice fakeDevice, IServiceProvider serviceProvider) : IDeviceDriver
{
    protected readonly FakeDevice _fakeDevice = fakeDevice;
    private bool _connected;

    protected bool disposedValue;

    public string Name => _fakeDevice.DisplayName;

    public string? Description => $"Fake device that implements a fake {DriverType}";

    public string? DriverInfo => Description;

    public string? DriverVersion => typeof(IDeviceDriver).Assembly.GetName().Version?.ToString() ?? "1.0";

    public bool Connected => Volatile.Read(ref _connected);

    public DeviceType DriverType => _fakeDevice.DeviceType;

    /// <summary>
    /// The DI container the driver was instantiated from (the singleton root, via
    /// <see cref="DeviceHub"/>). Retained so a fake driver can LAZILY self-resolve
    /// other singletons it needs (e.g. <see cref="IDeviceHub"/> to find the connected
    /// mount) without the session / shared layer having to wire that dependency in --
    /// the same self-resolve principle <see cref="FakeCameraDriver"/> uses for the
    /// celestial-object DB. Resolve lazily (not in a ctor) to avoid construction cycles.
    /// </summary>
    protected IServiceProvider ServiceProvider { get; } = serviceProvider;

    public IExternal External { get; } = serviceProvider.GetRequiredService<IExternal>();

    public ILogger Logger { get; } = serviceProvider.GetRequiredService<ILoggerFactory>().CreateLogger(fakeDevice.GetType().Name);

    public ITimeProvider TimeProvider { get; } = serviceProvider.GetRequiredService<ITimeProvider>();

    /// <summary>
    /// Test seam: the status reads the connected device does not answer, by the name of the method that asks, and how many more times it does not. Such a
    /// read faults, as every real driver's does (<c>docs/architecture/driver-resilience.md</c>).
    /// </summary>
    internal ConcurrentDictionary<string, int> UnansweredReads { get; } = new();

    /// <summary>Test seam: told of a status read as it is asked, by the name of its method, for what happens between two of them.</summary>
    internal Action<string>? ReadAsked { get; set; }

    /// <summary>
    /// Test seam: the device answers no status read at all, as one that lost its cable or its power, while its driver goes on saying it is connected, as an
    /// ASCOM or an Alpaca one does. What the driver knows without asking it goes on being answered.
    /// </summary>
    internal bool AnswersNothing { get; set; }

    /// <summary>
    /// Test seam: the device is gone and its driver knows it, as PHD2's does once PHD2 was closed or hangs: it is not connected, and no connect succeeds until
    /// this is false again. It is not connected then either, before somebody connects it.
    /// </summary>
    internal bool IsGone
    {
        get => Volatile.Read(ref _isGone);
        set
        {
            Volatile.Write(ref _isGone, value);
            if (value)
            {
                Volatile.Write(ref _connected, false);
                OnGone();
            }
        }
    }

    /// <summary>Called when the device is gone (<see cref="IsGone"/>). Override to end what it was doing.</summary>
    protected virtual void OnGone() { }

    /// <summary>What a connect fails with while the device is gone (<see cref="IsGone"/>).</summary>
    protected virtual Exception NotThere() => new IOException($"{Name} is not there (test seam)");

    private bool _isGone;

    // Unplugged, and not opened again since.
    private bool _isUnplugged;
    private bool _connectionLost;

    /// <inheritdoc/>
    public bool ConnectionLost => Connected && Volatile.Read(ref _connectionLost);

    /// <summary>
    /// Test seam: the device is unplugged under its driver, as by a slew that pulls at the cable. The driver stays connected, fails what it is asked and says that
    /// the connection is gone, and no connect opens the device until it is plugged in again (<see cref="PlugIn"/>).
    /// </summary>
    internal void Unplug()
    {
        Volatile.Write(ref _isUnplugged, true);
        Volatile.Write(ref _connectionLost, true);
    }

    /// <summary>Test seam: the device is there again, for the next connect to open.</summary>
    internal void PlugIn() => Volatile.Write(ref _isUnplugged, false);

    /// <summary>Test seam: what became of the device while it was away, done as it is opened again: it forgot a setting, or counts from somewhere else.</summary>
    internal Func<CancellationToken, ValueTask>? OpenedAgain { get; set; }

    /// <summary>Test seam: how often somebody tried to open the device again, and how often it did open.</summary>
    internal (int Tried, int Opened) Openings { get; private set; }

    /// <summary>Of a command, which an unplugged device does not take.</summary>
    protected void ThrowIfUnplugged()
    {
        if (ConnectionLost)
        {
            throw new IOException($"The connection to {Name} is gone (test seam)");
        }
    }

    /// <summary>What a status read answers, or the fault of one that goes unanswered.</summary>
    protected ValueTask<T> Answer<T>(T value, [CallerMemberName] string read = "")
        => GoesUnanswered(read) ? ValueTask.FromException<T>(Unanswered(read)) : ValueTask.FromResult(value);

    /// <summary>As <see cref="Answer{T}"/>, for a read that is itself asynchronous.</summary>
    protected void ThrowIfUnanswered([CallerMemberName] string read = "")
    {
        if (GoesUnanswered(read))
        {
            throw Unanswered(read);
        }
    }

    private bool GoesUnanswered(string read)
    {
        ReadAsked?.Invoke(read);
        if (AnswersNothing || ConnectionLost)
        {
            return true;
        }
        while (UnansweredReads.TryGetValue(read, out var left) && left > 0)
        {
            if (UnansweredReads.TryUpdate(read, left - 1, left))
            {
                return true;
            }
        }
        return false;
    }

    private IOException Unanswered(string read) => new($"{Name} did not answer {read} (test seam)");

    protected virtual void Dispose(bool disposing)
    {
        if (!disposedValue)
        {
            disposedValue = true;
        }
    }

    public void Dispose()
    {
        // Do not change this code. Put cleanup code in 'Dispose(bool disposing)' method
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }

    public async ValueTask ConnectAsync(CancellationToken cancellationToken = default)
    {
        if (IsGone)
        {
            throw NotThere();
        }

        if (ConnectionLost)
        {
            var isBack = !Volatile.Read(ref _isUnplugged);
            Openings = (Openings.Tried + 1, Openings.Opened + (isBack ? 1 : 0));
            if (!isBack)
            {
                throw new IOException($"{Name} is not plugged in (test seam)");
            }

            Volatile.Write(ref _connectionLost, false);
            OnOpenedAgain();
            if (OpenedAgain is { } forgets)
            {
                await forgets(cancellationToken).ConfigureAwait(false);
            }
            return;
        }

        SetConnect(true);
    }

    public ValueTask DisconnectAsync(CancellationToken cancellationToken = default)
    {
        SetConnect(false);

        return ValueTask.CompletedTask;
    }

    private void SetConnect(bool connected)
    {
        Volatile.Write(ref _connected, connected);

        if (connected)
        {
            OnConnected();
        }
    }

    /// <summary>Called after the device transitions to connected. Override to initialize state.</summary>
    protected virtual void OnConnected() { }

    /// <summary>Called as a device is opened again whose connection was lost. Override to end what it had under way.</summary>
    protected virtual void OnOpenedAgain() { }

    /// <summary>
    /// The asynchronous half of disposal, the twin of <see cref="DeviceDriverBase{TDevice, TDeviceInfo}"/>'s:
    /// disconnects, and an override also releases what has to be AWAITED, such as a timer whose callback may be
    /// running. It is the path the hub takes when it lets a driver go.
    /// </summary>
    protected virtual ValueTask DisposeAsyncCore() => DisconnectAsync();

    public async ValueTask DisposeAsync()
    {
        await DisposeAsyncCore();
        GC.SuppressFinalize(this);
    }
}
