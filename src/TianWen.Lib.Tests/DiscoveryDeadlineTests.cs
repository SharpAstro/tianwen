using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Hosting;
using TianWen.Lib.Connections;
using TianWen.Lib.Devices;
using TianWen.Lib.Devices.Alpaca;
using TianWen.Lib.Devices.Discovery;
using TianWen.Lib.Devices.OnStep;
using TianWen.Lib.Devices.Skywatcher;
using TianWen.Lib.Sequencing;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// A discovery probe of a host that never answers ends at its own deadline on the injected clock. Each deadline is set
/// to an hour, and the fake clock is advanced by that hour ONCE, as soon as the probe is waiting on the host (for OnStep,
/// once the host has its first request, so the TCP connect's own timer is gone): the probe's deadline fires, and the
/// timers the probe makes after the advance never do. On the wall clock the probe would hold for the hour.
/// <para>
/// And a whole scan (#2995): it looks into a bounded number of answers, each with a time and a size, skips one it cannot read, and
/// ends within <see cref="IDeviceDiscovery.ScanBudget"/>, which is also the longest a run's start waits for the first one.
/// </para>
/// </summary>
public class DiscoveryDeadlineTests
{
    private static readonly TimeSpan Long = TimeSpan.FromHours(1);
    private const int Limit = 30_000;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private readonly FakeTimeProviderWrapper _clock = new FakeTimeProviderWrapper();

    [Fact(Timeout = 30_000)]
    public async Task AnOnStepWifiHostThatNeverAnswersEndsItsProbeAtTheDeadline()
    {
        var ct = TestContext.Current.CancellationToken;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var clock = new FakeTimeProviderWrapper();
        var source = new OnStepDeviceSource(NullLogger<OnStepDeviceSource>.Instance, new NoSerialMatches(), LocalOnlyMode.Off, clock)
        {
            TcpProbeTimeout = Long
        };
        var devices = new Dictionary<DeviceType, List<OnStepDevice>>();

        var accepted = listener.AcceptTcpClientAsync(ct);
        var probe = source.QueryWifiHostAsync(devices, "silent", "127.0.0.1", port, ct);
        using var host = await accepted;
        var request = new byte[5];
        await host.GetStream().ReadExactlyAsync(request, ct);
        clock.Advance(Long);
        await probe;

        devices.ShouldBeEmpty("nothing answered");
    }

    [Fact(Timeout = 30_000)]
    public async Task ASkywatcherWifiBroadcastNobodyAnswersEndsAtItsWindow()
    {
        var ct = TestContext.Current.CancellationToken;
        using var silent = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var target = (IPEndPoint)silent.Client.LocalEndPoint!;
        var clock = new FakeTimeProviderWrapper();
        var source = new SkywatcherDeviceSource(new NoSerialMatches(), NullLogger<SkywatcherDeviceSource>.Instance, LocalOnlyMode.Off, clock)
        {
            WifiAnswerWindow = Long
        };

        var found = CollectAsync(source.DiscoverWiFiAsync(target, ct));
        clock.Advance(Long);

        (await found).ShouldBeEmpty("nothing answered");
    }

    [Fact(Timeout = Limit)]
    public async Task AThousandAnswersWithOneThatNeverEndsAndOneThatIsNoJsonStillGiveTheGoodDevice()
    {
        var servers = new Servers();
        var log = new Lines<AlpacaDeviceSource>();
        var source = new AlpacaDeviceSource(new AlpacaClient(new HttpClient(servers), _clock), log, LocalOnlyMode.On, _clock)
        {
            AskForServersAsync = (_, _, _) => Task.FromResult(Enumerable.Range(0, 1000).Select(i => ($"10.1.{i / 250}.{i % 250 + 1}", 11111 + i)).ToList()),
        };
        var discovery = new DeviceDiscovery(NullLogger<DeviceDiscovery>.Instance, [source], Substitute.For<ISerialProbeService>(), _clock);

        var scan = discovery.DiscoverAsync(Token).AsTask();
        await servers.NeverEndingAsked.WaitAsync(Token);
        // Every answer has the same time, so the clock moves only once the others have been read: an open one would run out of it too.
        await servers.OthersRead.WaitAsync(Token);
        scan.IsCompleted.ShouldBeFalse("one server is still answering");
        _clock.Advance(AlpacaClient.ConfiguredDevicesTimeout);
        await scan;

        source.RegisteredDevices(DeviceType.Camera).ShouldHaveSingleItem().DisplayName.ShouldBe("The good one");
        servers.Asked.ShouldBe(64, "at most that many answers are looked into");
        log.Messages.Count(m => m.Contains("Skipped", StringComparison.Ordinal)).ShouldBe(3, "one line for each server that could not be read");
        discovery.WentWithout.ShouldBeEmpty();
    }

    [Fact(Timeout = Limit)]
    public async Task ASourceThatHeedsNothingIsLeftBehindAfterAMinuteAndNamed()
    {
        var stuck = new StuckSource();
        var discovery = new DeviceDiscovery(NullLogger<DeviceDiscovery>.Instance, [stuck], Substitute.For<ISerialProbeService>(), _clock);

        var scan = discovery.DiscoverAsync(Token).AsTask();
        await stuck.Asked.WaitAsync(Token);
        _clock.Advance(IDeviceDiscovery.ScanBudget - DeviceDiscovery.PublishGrace);
        await _clock.WaitForTimerDueWithinAsync(TimeSpan.FromSeconds(1), DeviceDiscovery.PublishGrace, Token);
        scan.IsCompleted.ShouldBeFalse("it has what is left of the minute to publish what it found");
        _clock.Advance(DeviceDiscovery.PublishGrace);
        await scan;

        discovery.WentWithout.ShouldBe([nameof(StuckSource)]);
    }

    [Fact(Timeout = Limit)]
    public async Task ASourceThatFailsWhenItIsToldToStopSinksNeitherTheScanNorTheOthers()
    {
        var failing = new FailsWhenStopped();
        var good = new GoodSource();
        var log = new Lines<DeviceDiscovery>();
        var discovery = new DeviceDiscovery(log, [failing, good], Substitute.For<ISerialProbeService>(), _clock);

        var scan = discovery.DiscoverAsync(Token).AsTask();
        await failing.Asked.WaitAsync(Token);
        await good.WhenSearched.WaitAsync(Token);
        _clock.Advance(IDeviceDiscovery.ScanBudget - DeviceDiscovery.PublishGrace);
        await scan;

        good.ToldToStop.ShouldBeFalse();
        log.Messages.ShouldContain(m => m.Contains(nameof(FailsWhenStopped), StringComparison.Ordinal) && m.StartsWith("Error", StringComparison.Ordinal));
        discovery.WentWithout.ShouldContain(nameof(FailsWhenStopped));
    }

    [Fact(Timeout = Limit)]
    public async Task ASupportCheckThatNeverAnswersLeavesTheOthersToBeSearchedAndTheScanWithinItsMinute()
    {
        var hung = new HungSupport();
        var good = new GoodSource();
        var stuck = new StuckSource();
        var log = new Lines<DeviceDiscovery>();
        var discovery = new DeviceDiscovery(log, [hung, good, stuck], Substitute.For<ISerialProbeService>(), _clock);
        var started = _clock.GetUtcNow();

        var scan = discovery.DiscoverAsync(Token).AsTask();
        await hung.Asked.WaitAsync(Token);
        await log.SaidAsync($"{nameof(GoodSource)} is supported", Token);
        await log.SaidAsync($"{nameof(StuckSource)} is supported", Token);
        _clock.Advance(DeviceDiscovery.SupportBudget);
        await stuck.Asked.WaitAsync(Token);
        await good.WhenSearched.WaitAsync(Token);
        good.ToldToStop.ShouldBeFalse("with time left");
        _clock.Advance(IDeviceDiscovery.ScanBudget - DeviceDiscovery.PublishGrace - (_clock.GetUtcNow() - started));
        await _clock.WaitForTimerDueWithinAsync(TimeSpan.FromSeconds(1), DeviceDiscovery.PublishGrace, Token);
        _clock.Advance(DeviceDiscovery.PublishGrace);
        await scan;

        (_clock.GetUtcNow() - started).ShouldBe(IDeviceDiscovery.ScanBudget);
        discovery.WentWithout.ShouldContain(nameof(HungSupport));
        discovery.WentWithout.ShouldContain(nameof(StuckSource));
    }

    [Fact(Timeout = Limit)]
    public async Task ASupportCheckThatNeverAnswersKeepsNoOtherScanAndNoListingOfProfilesFromItsSources()
    {
        var hung = new HungSupport();
        var good = new GoodSource();
        var profiles = Substitute.For<IDeviceSource<DeviceBase>>();
        profiles.RegisteredDeviceTypes.Returns([DeviceType.Profile]);
        profiles.CheckSupportAsync(Arg.Any<CancellationToken>()).Returns(_ => ValueTask.FromResult(true));
        var log = new Lines<DeviceDiscovery>();
        var discovery = new DeviceDiscovery(log, [hung, good, profiles], Substitute.For<ISerialProbeService>(), _clock);

        var first = discovery.DiscoverAsync(Token).AsTask();
        await hung.Asked.WaitAsync(Token);
        var second = discovery.DiscoverAsync(Token).AsTask();
        await discovery.DiscoverOnlyDeviceType(DeviceType.Profile, Token);
        first.IsCompleted.ShouldBeFalse("the check still has time, and the listing did not wait for it");
        second.IsCompleted.ShouldBeFalse();

        await log.SaidAsync($"{nameof(GoodSource)} is supported", Token);
        _clock.Advance(DeviceDiscovery.SupportBudget);
        await first;
        await second;

        good.Searches.ShouldBe(2, "each scan searches it");
        await profiles.Received(3).DiscoverAsync(Arg.Any<CancellationToken>());
        hung.TimesAsked.ShouldBe(1, "scans at the same time share one question");
        discovery.WentWithout.ShouldContain(nameof(HungSupport));
    }

    [Fact(Timeout = Limit)]
    public async Task ASerialProbePassThatRunsOutTheScanIsNamedWithTheSourceThatWaitedForIt()
    {
        var probes = Substitute.For<ISerialProbeService>();
        var probing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        probes.ProbeAllAsync(Arg.Any<CancellationToken>()).Returns(call =>
        {
            probing.TrySetResult();
            return new ValueTask(Task.Delay(Timeout.InfiniteTimeSpan, call.Arg<CancellationToken>()));
        });
        var serial = new GoodSource { ConsumesSerialProbe = true };
        var discovery = new DeviceDiscovery(NullLogger<DeviceDiscovery>.Instance, [serial], probes, _clock);

        var scan = discovery.DiscoverAsync(Token).AsTask();
        await probing.Task.WaitAsync(Token);
        _clock.Advance(IDeviceDiscovery.ScanBudget - DeviceDiscovery.PublishGrace);
        await scan;

        serial.Searches.ShouldBe(0);
        discovery.WentWithout.ShouldBe([DeviceDiscovery.SerialProbePass, nameof(GoodSource)], ignoreOrder: true);
    }

    [Fact(Timeout = Limit)]
    public async Task ARunsStartWaitsNoLongerThanAScanForTheFirstOne()
    {
        var factory = Substitute.For<ISessionFactory>();
        factory.InitializeAsync(Arg.Any<CancellationToken>()).Returns(_ => new ValueTask(new TaskCompletionSource().Task));
        var host = new HostedSession(factory, Substitute.For<IDeviceHub>(), _clock,
            new NodeSettingsStore(Substitute.For<IExternal>(), NodeSettings.Default), NullLogger<HostedSession>.Instance);
        await host.StartAsync(Token);

        var waited = host.WhenInitialisedAsync(Token);
        await _clock.WaitForTimerDueWithinAsync(TimeSpan.FromSeconds(30), IDeviceDiscovery.ScanBudget, Token);
        waited.IsCompleted.ShouldBeFalse();
        _clock.Advance(IDeviceDiscovery.ScanBudget);
        await waited;

        host.Notifications.ShouldContain(n => n.Kind == nameof(NoteKind.DeviceSearchCut));
    }

    [Theory(Timeout = Limit)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AListingOfProfilesIsNotEndedByTheScanBudget(bool inAWholeScan)
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var asked = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var profiles = Substitute.For<IDeviceSource<DeviceBase>>();
        profiles.RegisteredDeviceTypes.Returns([DeviceType.Profile]);
        profiles.CheckSupportAsync(Arg.Any<CancellationToken>()).Returns(ValueTask.FromResult(true));
        profiles.DiscoverAsync(Arg.Any<CancellationToken>()).Returns(call =>
        {
            asked.TrySetResult(call.Arg<CancellationToken>());
            return new ValueTask(release.Task);
        });
        var discovery = new DeviceDiscovery(NullLogger<DeviceDiscovery>.Instance, [profiles], Substitute.For<ISerialProbeService>(), _clock);

        var listing = (inAWholeScan ? discovery.DiscoverAsync(Token) : discovery.DiscoverOnlyDeviceType(DeviceType.Profile, Token)).AsTask();
        var runsUnder = await asked.Task.WaitAsync(Token);
        _clock.Advance(IDeviceDiscovery.ScanBudget);

        listing.IsCompleted.ShouldBeFalse("it ends when the files are read");
        runsUnder.IsCancellationRequested.ShouldBeFalse();
        release.SetResult();
        await listing;
    }

    [Theory(Timeout = Limit)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASourceOfProfilesThatTakesLongerThanTheSupportBudgetToAnswerIsListedAllTheSame(bool inAWholeScan)
    {
        var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var profiles = Substitute.For<IDeviceSource<DeviceBase>>();
        profiles.RegisteredDeviceTypes.Returns([DeviceType.Profile]);
        profiles.CheckSupportAsync(Arg.Any<CancellationToken>()).Returns(_ =>
        {
            asked.TrySetResult();
            return new ValueTask<bool>(answer.Task);
        });
        var good = new GoodSource();
        var discovery = new DeviceDiscovery(NullLogger<DeviceDiscovery>.Instance, [profiles, good], Substitute.For<ISerialProbeService>(), _clock);

        var listing = (inAWholeScan ? discovery.DiscoverAsync(Token) : discovery.DiscoverOnlyDeviceType(DeviceType.Profile, Token)).AsTask();
        await asked.Task.WaitAsync(Token);
        if (inAWholeScan)
        {
            await good.WhenSearched.WaitAsync(Token);
        }
        _clock.Advance(DeviceDiscovery.SupportBudget);
        answer.SetResult(true);
        await listing;

        await profiles.Received(1).DiscoverAsync(Arg.Any<CancellationToken>());
        discovery.WentWithout.ShouldNotContain(profiles.GetType().Name);
    }

    private static async Task<List<SkywatcherDevice>> CollectAsync(IAsyncEnumerable<SkywatcherDevice> devices)
    {
        var list = new List<SkywatcherDevice>();
        await foreach (var device in devices)
        {
            list.Add(device);
        }
        return list;
    }

    private sealed class NoSerialMatches : ISerialProbeService
    {
        public ValueTask ProbeAllAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;

        public IReadOnlyList<SerialProbeMatch> ResultsFor(string probeName) => [];
    }

    /// <summary>A thousand servers' worth of answers: the first is good, the second never ends, the third is no JSON, the fourth too long.</summary>
    private sealed class Servers : HttpMessageHandler
    {
        private const int NeverEnding = 1;

        private readonly TaskCompletionSource _neverEndingAsked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _othersRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _asked;
        private int _read;

        public Task NeverEndingAsked => _neverEndingAsked.Task;

        /// <summary>Ends once the scan is done with the answer of every server it looks into but the one that never ends.</summary>
        public Task OthersRead => _othersRead.Task;

        public int Asked => Volatile.Read(ref _asked);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _asked);
            var server = request.RequestUri!.Port - 11111;
            HttpContent content = server switch
            {
                NeverEnding => new StreamContent(new NeverEndingStream(_neverEndingAsked)),
                2 => new StringContent("<html>this is no JSON</html>"),
                3 => new ByteArrayContent(new byte[AlpacaClient.ConfiguredDevicesLimit + 1]),
                0 => new StringContent("""{"Value":[{"DeviceName":"The good one","DeviceType":"Camera","DeviceNumber":0,"UniqueID":"good-1"}],"ErrorNumber":0,"ErrorMessage":""}"""),
                _ => new StringContent("""{"Value":[],"ErrorNumber":0,"ErrorMessage":""}"""),
            };
            Action letGo = server is NeverEnding ? static () => { } : OtherRead;
            return Task.FromResult<HttpResponseMessage>(new Answer(letGo) { Content = content, RequestMessage = request });
        }

        private void OtherRead()
        {
            if (Interlocked.Increment(ref _read) == MdnsPacket.MostFound - 1)
            {
                _othersRead.TrySetResult();
            }
        }
    }

    // Says when its reader lets go of it, which is after the last read of its body.
    private sealed class Answer(Action letGo) : HttpResponseMessage(HttpStatusCode.OK)
    {
        private Action? _letGo = letGo;

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            Interlocked.Exchange(ref _letGo, null)?.Invoke();
        }
    }

    // Sends nothing and never ends; says when it is first read.
    private sealed class NeverEndingStream(TaskCompletionSource read) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            read.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class StuckSource : IDeviceSource<DeviceBase>
    {
        private readonly TaskCompletionSource _asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Asked => _asked.Task;

        public IEnumerable<DeviceType> RegisteredDeviceTypes => [DeviceType.Camera];

        public ValueTask<bool> CheckSupportAsync(CancellationToken cancellationToken) => ValueTask.FromResult(true);

        public ValueTask DiscoverAsync(CancellationToken cancellationToken)
        {
            _asked.TrySetResult();
            return new ValueTask(new TaskCompletionSource().Task);
        }

        public IEnumerable<DeviceBase> RegisteredDevices(DeviceType deviceType) => [];
    }

    private sealed class GoodSource : IDeviceSource<DeviceBase>
    {
        private readonly TaskCompletionSource _searched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _searches;

        public Task WhenSearched => _searched.Task;

        public int Searches => Volatile.Read(ref _searches);

        public bool ToldToStop { get; private set; }

        public bool ConsumesSerialProbe { get; init; }

        public IEnumerable<DeviceType> RegisteredDeviceTypes => [DeviceType.Camera];

        public ValueTask<bool> CheckSupportAsync(CancellationToken cancellationToken) => ValueTask.FromResult(true);

        public ValueTask DiscoverAsync(CancellationToken cancellationToken)
        {
            ToldToStop = cancellationToken.IsCancellationRequested;
            Interlocked.Increment(ref _searches);
            _searched.TrySetResult();
            return ValueTask.CompletedTask;
        }

        public IEnumerable<DeviceBase> RegisteredDevices(DeviceType deviceType) => [];
    }

    private sealed class FailsWhenStopped : IDeviceSource<DeviceBase>
    {
        private readonly TaskCompletionSource _asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Asked => _asked.Task;

        public IEnumerable<DeviceType> RegisteredDeviceTypes => [DeviceType.Camera];

        public ValueTask<bool> CheckSupportAsync(CancellationToken cancellationToken) => ValueTask.FromResult(true);

        public ValueTask DiscoverAsync(CancellationToken cancellationToken)
        {
            var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            cancellationToken.Register(() => stopped.TrySetException(new IOException("the port went away")));
            _asked.TrySetResult();
            return new ValueTask(stopped.Task);
        }

        public IEnumerable<DeviceBase> RegisteredDevices(DeviceType deviceType) => [];
    }

    private sealed class HungSupport : IDeviceSource<DeviceBase>
    {
        private readonly TaskCompletionSource _asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        private int _timesAsked;

        public Task Asked => _asked.Task;

        public int TimesAsked => Volatile.Read(ref _timesAsked);

        public IEnumerable<DeviceType> RegisteredDeviceTypes => [DeviceType.Mount];

        public ValueTask<bool> CheckSupportAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _timesAsked);
            _asked.TrySetResult();
            return new ValueTask<bool>(new TaskCompletionSource<bool>().Task);
        }

        public ValueTask DiscoverAsync(CancellationToken cancellationToken) => throw new InvalidOperationException("It was never said to be supported");

        public IEnumerable<DeviceBase> RegisteredDevices(DeviceType deviceType) => [];
    }

    private sealed class Lines<T> : ILogger<T>
    {
        private TaskCompletionSource _next = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        public ConcurrentQueue<string> Messages { get; } = new ConcurrentQueue<string>();

        /// <summary>Ends once a line that contains <paramref name="part"/> has been written.</summary>
        public async Task SaidAsync(string part, CancellationToken cancellationToken)
        {
            while (true)
            {
                var next = Volatile.Read(ref _next).Task;
                if (Messages.Any(m => m.Contains(part, StringComparison.Ordinal)))
                {
                    return;
                }
                await next.WaitAsync(cancellationToken);
            }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            Messages.Enqueue(formatter(state, exception));
            var next = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Interlocked.Exchange(ref _next, next).TrySetResult();
        }
    }
}
