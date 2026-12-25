using System;
using System.Runtime.Versioning;
using System.Threading;

namespace TianWen.Lib.Devices.Ascom.ComInterop;

/// <summary>
/// An <see cref="IDispatchTransport"/> whose COM object can be made anew (<see cref="Renew"/>), under everybody who holds this. A driver that is a program
/// of its own can end, and no call on an object it had made is ever answered again; a new object starts the program again.
/// </summary>
/// <param name="create">Makes the COM object, as the first one was made.</param>
[SupportedOSPlatform("windows")]
internal sealed class RenewableDispatchTransport(Func<IDispatchTransport> create) : IDispatchTransport
{
    private IDispatchTransport _current = create();

    private IDispatchTransport Current => Volatile.Read(ref _current);

    /// <summary>Whether the object lives in a helper process of ours, which is reached through a pipe.</summary>
    public bool IsHosted => Current is RemoteDispatchTransport;

    /// <summary>
    /// Makes the object anew. The one before is only let go of, and never released: another thread may be inside a call on it, which a release would take the
    /// object away from, and its program is gone in any case. A helper process of ours is ended, which its own lock makes safe.
    /// </summary>
    public void Renew()
    {
        var next = create();
        if (Interlocked.Exchange(ref _current, next) is RemoteDispatchTransport gone)
        {
            gone.Dispose();
        }
    }

    public bool GetBool(string name) => Current.GetBool(name);
    public int GetInt(string name) => Current.GetInt(name);
    public short GetShort(string name) => Current.GetShort(name);
    public double GetDouble(string name) => Current.GetDouble(name);
    public string GetString(string name) => Current.GetString(name);
    public DateTime GetDateTime(string name) => Current.GetDateTime(name);
    public string[] GetStringArray(string name) => Current.GetStringArray(name);
    public int[] GetIntArray(string name) => Current.GetIntArray(name);
    public int[,] GetInt2DArray(string name) => Current.GetInt2DArray(name);
    public object? GetObject(string name) => Current.GetObject(name);
    public Imaging.Channel GetImageChannel(string name, float[,]? recycled) => Current.GetImageChannel(name, recycled);

    public void Set(string name, bool value) => Current.Set(name, value);
    public void Set(string name, int value) => Current.Set(name, value);
    public void Set(string name, short value) => Current.Set(name, value);
    public void Set(string name, double value) => Current.Set(name, value);
    public void Set(string name, string value) => Current.Set(name, value);
    public void Set(string name, DateTime value) => Current.Set(name, value);

    public void InvokeMethod(string name) => Current.InvokeMethod(name);
    public void InvokeMethod(string name, params object[] args) => Current.InvokeMethod(name, args);
    public bool InvokeMethodBool(string name, params object[] args) => Current.InvokeMethodBool(name, args);
    public int InvokeMethodInt(string name, params object[] args) => Current.InvokeMethodInt(name, args);
    public double InvokeMethodDouble(string name, params object[] args) => Current.InvokeMethodDouble(name, args);
    public object? InvokeMethodObject(string name, params object[] args) => Current.InvokeMethodObject(name, args);
    public IDispatchTransport InvokeMethodDispatch(string name, params object[] args) => Current.InvokeMethodDispatch(name, args);
    public IDispatchTransport GetPropertyDispatch(string name, params object[] args) => Current.GetPropertyDispatch(name, args);

    public void Dispose() => Current.Dispose();
}
