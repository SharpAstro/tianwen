using System;
using System.Collections;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Shouldly;
using TianWen.Lib.Devices.Ascom.ComInterop;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// A list of names over COM. A filter wheel's is an array; the gains, offsets and readout modes of a camera are declared as an <c>ArrayList</c>, which is an object
/// there, and read as an array it was an empty one: a DSLR whose gains are ISO names took none. A scripted stand-in cannot show that, so this one is a COM object.
/// </summary>
[SupportedOSPlatform("windows")]
public class AscomListOfNamesTests
{
    [Fact]
    public void AListOfNamesIsReadAsAnArrayAndAsAnObject()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "COM is there on Windows alone");

        var driver = Marshal.GetIDispatchForObject(new DriverThatNamesThings());
        try
        {
            using var dispatch = new DispatchObject(driver);

            dispatch.GetStringArray(nameof(DriverThatNamesThings.Names)).ShouldBe(["Red", "Green"]);
            dispatch.GetStringArray(nameof(DriverThatNamesThings.Gains)).ShouldBe(["ISO 100", "ISO 200", "ISO 400"]);
            dispatch.GetStringArray(nameof(DriverThatNamesThings.Offsets)).ShouldBeEmpty();
            // A list nobody can read is said to be one, and does not pass for an empty one.
            Should.Throw<InvalidOperationException>(() => dispatch.GetStringArray(nameof(DriverThatNamesThings.ReadoutModes))).Message.ShouldContain("ReadoutModes");
        }
        finally
        {
            Marshal.Release(driver);
        }
    }
}

/// <summary>What a driver written in .NET is to its caller, for the names it gives.</summary>
[ComVisible(true)]
[ClassInterface(ClassInterfaceType.AutoDispatch)]
public class DriverThatNamesThings
{
    public string[] Names => ["Red", "Green"];

    public object Gains => new ListOverCom("ISO 100", "ISO 200", "ISO 400");

    public object Offsets => new ListOverCom();

    /// <summary>.NET's own list cannot be asked by name over COM, as the .NET Framework's can.</summary>
    public object ReadoutModes => new ArrayList { "Normal" };
}

/// <summary>What an <c>ArrayList</c> of the .NET Framework, which nearly every ASCOM driver is written for, is over COM.</summary>
[ComVisible(true)]
[ClassInterface(ClassInterfaceType.AutoDispatch)]
public class ListOverCom(params string[] items)
{
    public int Count => items.Length;

    public object this[int index] => items[index];
}
