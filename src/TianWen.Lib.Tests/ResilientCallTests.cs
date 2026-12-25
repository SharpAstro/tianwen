using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Devices;
using TianWen.Lib.Devices.Alpaca;
using TianWen.Lib.Sequencing;
using Xunit;

namespace TianWen.Lib.Tests;

public class ResilientCallTests
{
    private sealed class FakeFlakyDriver : IDeviceDriver
    {
        private readonly Queue<Exception> _failures = new();
        private bool _connected;

        public FakeFlakyDriver(FakeTimeProviderWrapper timeProvider, bool connectedInitially = true, params Exception[] failures)
        {
            TimeProvider = timeProvider;
            _connected = connectedInitially;
            foreach (var f in failures)
            {
                _failures.Enqueue(f);
            }
        }

        public int OpCalls { get; private set; }

        public int ConnectCalls { get; private set; }

        public bool ConnectSucceeds { get; set; } = true;

        public Exception? ConnectException { get; set; }

        public void EnqueueFailure(Exception ex) => _failures.Enqueue(ex);

        public ValueTask<int> OpAsync(CancellationToken ct)
        {
            OpCalls++;
            if (_failures.TryDequeue(out var ex))
            {
                throw ex;
            }
            return ValueTask.FromResult(OpCalls);
        }

        public string Name => "FakeFlaky";
        public string? Description => null;
        public string? DriverInfo => null;
        public string? DriverVersion => "1.0";
        public DeviceType DriverType => DeviceType.Focuser;
        public IExternal External => throw new NotImplementedException();
        public ILogger Logger { get; } = NullLogger.Instance;
        public ITimeProvider TimeProvider { get; }
        public bool Connected => _connected;

        /// <summary>The connection is gone, until a connect opens it again.</summary>
        public bool ConnectionLost { get; set; }

        public ValueTask ConnectAsync(CancellationToken cancellationToken = default)
        {
            ConnectCalls++;
            if (ConnectException is { } ex)
            {
                throw ex;
            }
            _connected = ConnectSucceeds;
            ConnectionLost = false;
            return ValueTask.CompletedTask;
        }

        public ValueTask DisconnectAsync(CancellationToken cancellationToken = default)
        {
            _connected = false;
            return ValueTask.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public void Dispose() { }
    }

    private static readonly IOException Transient = new("simulated cable bump");

    [Fact]
    public async Task GivenNoFailuresWhenIdempotentReadThenSucceedsInOneAttempt()
    {
        var time = new FakeTimeProviderWrapper();
        var driver = new FakeFlakyDriver(time);

        var result = await ResilientCall.InvokeAsync(
            driver, driver.OpAsync, ResilientCallOptions.IdempotentRead, TestContext.Current.CancellationToken);

        result.ShouldBe(1);
        driver.OpCalls.ShouldBe(1);
        driver.ConnectCalls.ShouldBe(0);
    }

    [Fact]
    public async Task GivenTwoTransientFailuresWhenIdempotentReadThenRetriesAndSucceeds()
    {
        var time = new FakeTimeProviderWrapper();
        var driver = new FakeFlakyDriver(time, connectedInitially: true, Transient, Transient);

        var result = await ResilientCall.InvokeAsync(
            driver, driver.OpAsync, ResilientCallOptions.IdempotentRead, TestContext.Current.CancellationToken);

        result.ShouldBe(3);
        driver.OpCalls.ShouldBe(3);
        // Driver stayed connected, so no reconnect between attempts.
        driver.ConnectCalls.ShouldBe(0);
    }

    [Fact]
    public async Task GivenThreeTransientFailuresWhenIdempotentReadThenRethrows()
    {
        var time = new FakeTimeProviderWrapper();
        var driver = new FakeFlakyDriver(time, connectedInitially: true, Transient, Transient, Transient);

        var ex = await Should.ThrowAsync<IOException>(async () =>
            await ResilientCall.InvokeAsync(
                driver, driver.OpAsync, ResilientCallOptions.IdempotentRead, TestContext.Current.CancellationToken));

        ex.Message.ShouldBe("simulated cable bump");
        driver.OpCalls.ShouldBe(3);
    }

    [Fact]
    public async Task GivenTransientFailureWhenNonIdempotentActionThenRethrowsImmediately()
    {
        var time = new FakeTimeProviderWrapper();
        var driver = new FakeFlakyDriver(time, connectedInitially: true, Transient);

        await Should.ThrowAsync<IOException>(async () =>
            await ResilientCall.InvokeAsync(
                driver, driver.OpAsync, ResilientCallOptions.NonIdempotentAction, TestContext.Current.CancellationToken));

        driver.OpCalls.ShouldBe(1);
    }

    [Fact]
    public async Task GivenNonTransientFailureWhenIdempotentReadThenRethrowsImmediately()
    {
        var time = new FakeTimeProviderWrapper();
        var driver = new FakeFlakyDriver(time, connectedInitially: true,
            new InvalidOperationException("caller bug"));

        await Should.ThrowAsync<InvalidOperationException>(async () =>
            await ResilientCall.InvokeAsync(
                driver, driver.OpAsync, ResilientCallOptions.IdempotentRead, TestContext.Current.CancellationToken));

        driver.OpCalls.ShouldBe(1);
    }

    /// <summary>What a run hands in: it opens the device again where that is needed, as <c>Session.OpenAgainAsync</c> does.</summary>
    private static ValueTask OpenAgainAsync(IDeviceDriver driver, CancellationToken ct)
        => driver is { Connected: true, ConnectionLost: false } ? ValueTask.CompletedTask : driver.ConnectAsync(ct);

    [Fact]
    public async Task ADeviceThatIsGoneIsOpenedBeforeAnActionThatIsToldOnce()
    {
        var time = new FakeTimeProviderWrapper();
        var driver = new FakeFlakyDriver(time, connectedInitially: false);

        var result = await ResilientCall.InvokeAsync(
            driver, driver.OpAsync, ResilientCallOptions.NonIdempotentAction, TestContext.Current.CancellationToken, OpenAgainAsync);

        result.ShouldBe(1);
        driver.ConnectCalls.ShouldBe(1);
        driver.OpCalls.ShouldBe(1);
    }

    /// <summary>Whatever a driver throws while its connection is gone is said of that, a refusal no less than a fault.</summary>
    [Fact]
    public async Task ACallThatFailsWithItsConnectionIsMadeAgainOnceThatIsOpen()
    {
        var driver = new FakeFlakyDriver(new FakeTimeProviderWrapper(), connectedInitially: true, new InvalidOperationException("Mount is not connected"));

        ValueTask<int> LosesItsConnectionAsync(CancellationToken ct)
        {
            driver.ConnectionLost |= driver.OpCalls == 0;
            return driver.OpAsync(ct);
        }

        (await ResilientCall.InvokeAsync(
            driver, LosesItsConnectionAsync, ResilientCallOptions.IdempotentRead, TestContext.Current.CancellationToken, OpenAgainAsync)).ShouldBe(2);
        driver.ConnectCalls.ShouldBe(1);
    }

    /// <summary>Nobody but a run opens a connection again, and on one that is gone no further try is worth its wait.</summary>
    [Fact]
    public async Task WithNobodyToOpenItACallOnAGoneConnectionIsMadeOnce()
    {
        var time = new FakeTimeProviderWrapper();
        var driver = new FakeFlakyDriver(time, connectedInitially: true, Transient) { ConnectionLost = true };
        var start = time.GetUtcNow();

        await Should.ThrowAsync<IOException>(async () => await driver.ReadStatusAsync(driver.OpAsync, TestContext.Current.CancellationToken));

        (driver.OpCalls, driver.ConnectCalls).ShouldBe((1, 0));
        time.GetUtcNow().ShouldBe(start);
    }

    /// <summary>A device that is back and must not be used as if nothing had happened: the call is not made, however often it may be.</summary>
    [Fact]
    public async Task WhatOpeningItThrowsIsTheCallers()
    {
        var driver = new FakeFlakyDriver(new FakeTimeProviderWrapper(), connectedInitially: true);

        (await Should.ThrowAsync<IOException>(async () => await ResilientCall.InvokeAsync(
            driver, driver.OpAsync, ResilientCallOptions.IdempotentRead, TestContext.Current.CancellationToken, (_, _) => throw new IOException("counts differently"))))
            .Message.ShouldBe("counts differently");
        driver.OpCalls.ShouldBe(0);
    }

    [Fact]
    public async Task GivenTransientFailureAfterWhichDisconnectedWhenIdempotentReadThenReconnectsBetweenAttempts()
    {
        var time = new FakeTimeProviderWrapper();
        var driver = new FakeFlakyDriver(time, connectedInitially: true, Transient);
        // Simulate: the op() call disconnects the driver on failure.
        // We approximate by flipping Connected to false before the retry.

        async ValueTask<int> DisconnectThenOpAsync(CancellationToken ct)
        {
            // After the first throw, mark disconnected so the retry reconnects.
            if (driver.OpCalls == 0)
            {
                await driver.DisconnectAsync(ct);
            }
            return await driver.OpAsync(ct);
        }

        var result = await ResilientCall.InvokeAsync(
            driver, DisconnectThenOpAsync,
            ResilientCallOptions.IdempotentRead, TestContext.Current.CancellationToken, OpenAgainAsync);

        result.ShouldBe(2);
        driver.ConnectCalls.ShouldBe(1);
    }

    [Fact]
    public async Task GivenCancellationWhenIdempotentReadThenThrowsOperationCanceled()
    {
        var time = new FakeTimeProviderWrapper();
        using var cts = new CancellationTokenSource();
        var driver = new FakeFlakyDriver(time);
        cts.Cancel();

        static ValueTask<int> AlwaysThrowCancel(CancellationToken ct) => throw new OperationCanceledException(ct);

        await Should.ThrowAsync<OperationCanceledException>(async () =>
            await ResilientCall.InvokeAsync(
                driver, AlwaysThrowCancel,
                ResilientCallOptions.IdempotentRead, cts.Token));

        // No reconnect, no retry: cancellation is immediate.
        driver.ConnectCalls.ShouldBe(0);
    }

    [Fact]
    public async Task GivenVoidOverloadWhenNoFailuresThenCallsOpOnce()
    {
        var time = new FakeTimeProviderWrapper();
        var driver = new FakeFlakyDriver(time);

        var calls = 0;
        await ResilientCall.InvokeAsync(
            driver, _ =>
            {
                calls++;
                return ValueTask.CompletedTask;
            }, ResilientCallOptions.NonIdempotentAction, TestContext.Current.CancellationToken);

        calls.ShouldBe(1);
    }

    [Fact]
    public async Task GivenBackoffBetweenAttemptsWhenIdempotentReadThenFakeTimeAdvances()
    {
        var time = new FakeTimeProviderWrapper();
        var driver = new FakeFlakyDriver(time, connectedInitially: true, Transient, Transient);
        var start = time.GetUtcNow();

        await ResilientCall.InvokeAsync(
            driver, driver.OpAsync, ResilientCallOptions.IdempotentRead, TestContext.Current.CancellationToken);

        // Defaults: 250ms before attempt 2, 750ms before attempt 3 = 1000ms total.
        var elapsed = time.GetUtcNow() - start;
        elapsed.ShouldBe(TimeSpan.FromMilliseconds(1000));
    }

    /// <summary>
    /// Outside a run a device may have been disconnected on purpose, so a status read never connects it. One that was not connected when it was asked says what
    /// such a device says.
    /// </summary>
    [Fact]
    public async Task AStatusReadIsAskedAgainAndNeverConnectsTheDevice()
    {
        var ct = TestContext.Current.CancellationToken;
        var connected = new FakeFlakyDriver(new FakeTimeProviderWrapper(), connectedInitially: true, Transient, Transient);
        (await connected.ReadStatusAsync(connected.OpAsync, ct)).ShouldBe(3, "the third ask is the one that was answered");
        connected.ConnectCalls.ShouldBe(0);

        var disconnected = new FakeFlakyDriver(new FakeTimeProviderWrapper(), connectedInitially: false);
        (await disconnected.ReadStatusAsync(disconnected.OpAsync, ct)).ShouldBe(1);
        disconnected.ConnectCalls.ShouldBe(0);
    }

    /// <summary>Asked again, a device that was disconnected meanwhile answers as one that is not connected: "not moving", "not parked".</summary>
    [Fact]
    public async Task AStatusReadOfADeviceGoneBetweenTwoAttemptsKeepsItsFailure()
    {
        var driver = new FakeFlakyDriver(new FakeTimeProviderWrapper(), connectedInitially: true, Transient);

        async ValueTask<int> GoneWithTheFirstAskAsync(CancellationToken ct)
        {
            await driver.DisconnectAsync(ct);
            return await driver.OpAsync(ct);
        }

        (await Should.ThrowAsync<IOException>(async () => await driver.ReadStatusAsync(GoneWithTheFirstAskAsync, TestContext.Current.CancellationToken)))
            .Message.ShouldBe("simulated cable bump");
        (driver.OpCalls, driver.ConnectCalls).ShouldBe((1, 0));
    }

    public static TheoryData<Exception, int> AlpacaFailures() => new()
    {
        { new HttpRequestException("connection refused"), 2 },
        { new AlpacaException(0x4FF, "unspecified error"), 2 },
        { new AlpacaException(0x500, "the mount did not answer"), 2 },
        // Refusals of the contract, which the device would give again: not implemented, invalid value, parked.
        { new AlpacaException(0x400, "not implemented"), 1 },
        { new AlpacaException(0x401, "invalid value"), 1 },
        { new AlpacaException(0x408, "the mount is parked"), 1 },
    };

    [Theory]
    [MemberData(nameof(AlpacaFailures), DisableDiscoveryEnumeration = true)]
    public async Task AnAlpacaDeviceThatFailedIsAskedAgainAndOneThatRefusedIsNot(Exception failure, int asked)
    {
        var driver = new FakeFlakyDriver(new FakeTimeProviderWrapper(), connectedInitially: true, failure);

        try
        {
            await ResilientCall.InvokeAsync(driver, driver.OpAsync, ResilientCallOptions.IdempotentRead, TestContext.Current.CancellationToken);
        }
        catch (AlpacaException ex) when (asked is 1)
        {
            ex.ShouldBeSameAs(failure);
        }

        driver.OpCalls.ShouldBe(asked);
    }
}
