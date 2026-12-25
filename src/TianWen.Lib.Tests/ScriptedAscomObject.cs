using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shouldly;
using TianWen.Lib.Devices;
using TianWen.Lib.Devices.Ascom.ComInterop;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// The COM object of an ASCOM driver that has the members and the methods it is given. Any other name is unknown to it, said as IDispatch says it, and it has
/// no Connect: a driver of Platform 6. Nothing of ASCOM has to be installed.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class ScriptedAscomObject(Dictionary<string, object> members, params string[] methods) : IDispatchTransport
{
    /// <summary>ASCOM.ErrorCodes.NotImplemented: the driver has no such member.</summary>
    internal const int NotImplemented = unchecked((int)0x80040400);

    /// <summary>ASCOM.ErrorCodes.ValueNotSet: the driver has the member, and nobody has given it a value yet. A set does.</summary>
    internal const int ValueNotSet = unchecked((int)0x80040402);

    /// <summary>RPC_S_SERVER_UNAVAILABLE: the driver's process is gone, or never answered.</summary>
    internal const int ServerUnavailable = unchecked((int)0x800706BA);

    private const int DISP_E_UNKNOWNNAME = unchecked((int)0x80020006);

    private readonly ConcurrentDictionary<string, object> _members = new(members);
    private readonly ConcurrentDictionary<string, COMException> _failing = new();
    private readonly ConcurrentDictionary<string, int> _repliesToLose = new();
    private readonly ConcurrentQueue<string> _refused = new();
    private readonly ConcurrentQueue<string> _asked = new();
    private readonly ConcurrentQueue<string> _called = new();

    /// <summary>The program that made this object has ended: every call on it fails from here on, whatever it is.</summary>
    public bool ProgramEnded { get; set; }

    /// <summary>Every name it was asked for and has not, in order.</summary>
    public string[] Refused => [.. _refused];

    /// <summary>Every member that was read, in order, answered or not.</summary>
    public string[] Asked => [.. _asked];

    /// <summary>Every method that was called, in order, whether it failed or not.</summary>
    public string[] Called => [.. _called];

    public object this[string name]
    {
        get
        {
            _asked.Enqueue(name);
            if (_repliesToLose.TryGetValue(name, out var left) && left > 0)
            {
                _repliesToLose[name] = left - 1;
                throw new COMException("The RPC server is unavailable.", ServerUnavailable);
            }
            ThrowIfFailing(name);
            return _members.TryGetValue(name, out var value) ? value : throw Refuse(name);
        }
        set => _members[name] = value;
    }

    /// <summary>What a driver over this object is made from, with one log for all it says.</summary>
    public IServiceProvider ServicesFor(RecordingLogger log, ITestOutputHelper output)
    {
        var external = new FakeExternal(output);
        return new ServiceCollection()
            .AddSingleton<IExternal>(external)
            .AddSingleton<ITimeProvider>(external.TimeProvider)
            .AddSingleton<DispatchTransportStandIn>(_ => this)
            .AddLogging(builder => builder.SetMinimumLevel(LogLevel.Trace).AddProvider(new OneLog(log)))
            .BuildServiceProvider();
    }

    private sealed class OneLog(ILogger log) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => log;

        public void Dispose()
        {
        }
    }

    public void Forget(string name) => _members.TryRemove(name, out _).ShouldBeTrue();

    /// <summary>From here on the member, or the method, raises this error, as a COM driver does.</summary>
    public void Fail(string name, int code, string words) => _failing[name] = new COMException(words, code);

    /// <summary>The next reads of the member go unanswered, this many of them.</summary>
    public void LoseReplies(string name, int count) => _repliesToLose[name] = count;

    public void Recover(string name) => _failing.TryRemove(name, out _).ShouldBeTrue();

    private void ThrowIfFailing(string name)
    {
        ThrowIfProgramEnded();
        if (_failing.TryGetValue(name, out var failure))
        {
            throw failure;
        }
    }

    private void ThrowIfProgramEnded()
    {
        if (ProgramEnded)
        {
            throw new COMException("The RPC server is unavailable.", ServerUnavailable);
        }
    }

    private COMException Refuse(string name)
    {
        ThrowIfProgramEnded();
        _refused.Enqueue(name);
        return new COMException($"Unknown name {name}", DISP_E_UNKNOWNNAME);
    }

    private void Change(string name, object value)
    {
        if (!_members.ContainsKey(name))
        {
            throw Refuse(name);
        }
        if (_failing.TryGetValue(name, out var failure) && failure.HResult is ValueNotSet)
        {
            Recover(name);
        }
        ThrowIfFailing(name);
        _members[name] = value;
    }

    public bool GetBool(string name) => (bool)this[name];
    public int GetInt(string name) => Convert.ToInt32(this[name], CultureInfo.InvariantCulture);
    public short GetShort(string name) => Convert.ToInt16(this[name], CultureInfo.InvariantCulture);
    public double GetDouble(string name) => Convert.ToDouble(this[name], CultureInfo.InvariantCulture);
    public string GetString(string name) => (string)this[name];
    // Over COM a date does not say what time zone it is of.
    public DateTime GetDateTime(string name) => DateTime.SpecifyKind((DateTime)this[name], DateTimeKind.Unspecified);
    public string[] GetStringArray(string name) => (string[])this[name];
    public int[] GetIntArray(string name) => (int[])this[name];
    public int[,] GetInt2DArray(string name) => (int[,])this[name];
    public object? GetObject(string name) => this[name];

    public void Set(string name, bool value) => Change(name, value);
    public void Set(string name, int value) => Change(name, value);
    public void Set(string name, short value) => Change(name, value);
    public void Set(string name, double value) => Change(name, value);
    public void Set(string name, string value) => Change(name, value);
    public void Set(string name, DateTime value) => Change(name, value);

    public void InvokeMethod(string name) => InvokeMethod(name, []);

    public void InvokeMethod(string name, params object[] args)
    {
        if (!methods.AsSpan().Contains(name))
        {
            throw Refuse(name);
        }
        _called.Enqueue(name);
        ThrowIfFailing(name);
    }

    public bool InvokeMethodBool(string name, params object[] args) => throw Refuse(name);

    /// <summary>A method that answers a number answers the member of its name: the side of pier a target would be on.</summary>
    public int InvokeMethodInt(string name, params object[] args) => GetInt(name);
    public double InvokeMethodDouble(string name, params object[] args) => throw Refuse(name);
    public object? InvokeMethodObject(string name, params object[] args) => throw Refuse(name);
    public IDispatchTransport InvokeMethodDispatch(string name, params object[] args) => throw Refuse(name);
    public IDispatchTransport GetPropertyDispatch(string name, params object[] args) => throw Refuse(name);

    public void Dispose()
    {
    }
}
