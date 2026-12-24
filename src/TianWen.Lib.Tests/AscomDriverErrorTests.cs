using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading.Tasks;
using Shouldly;
using TianWen.Lib.Devices;
using TianWen.Lib.Devices.Ascom;
using TianWen.Lib.Devices.Ascom.ComInterop;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// The code and the words of an error an ASCOM driver raises get through (#1900). IDispatch says only that there was one, DISP_E_EXCEPTION for each, and hands
/// the driver's own over beside it; that was not taken, so "not implemented" and "the mount did not answer" were the same failure, in nobody's words.
/// </summary>
[SupportedOSPlatform("windows")]
public class AscomDriverErrorTests(ITestOutputHelper output)
{
    /// <summary>They are what a job of the node and the GUI show of a connect that failed. They were in the log alone.</summary>
    [Fact(Timeout = 30_000)]
    public async Task AConnectThatFailsSaysWhyInTheDriversOwnWords()
    {
        var com = new ScriptedAscomObject(new Dictionary<string, object> { ["Connected"] = false });
        com.Fail("Connected", unchecked((int)0x80040501), "COM7 is in use by another program.");
        await using var focuser = new AscomFocuserDriver(new AscomDevice(DeviceType.Focuser, "ASCOM.Scripted.Focuser", "Scripted focuser"), com.ServicesFor(new RecordingLogger(), output));

        var failure = await Should.ThrowAsync<InvalidOperationException>(async () => await focuser.ConnectAsync(TestContext.Current.CancellationToken));

        failure.Message.ShouldBe("Could not connect to device ASCOM.Scripted.Focuser (Scripted focuser): COM7 is in use by another program.");
        focuser.Connected.ShouldBeFalse();
    }

    [Theory]
    [InlineData(nameof(DriverThatRaisesErrors.NotImplemented), unchecked((int)0x80040400), "Property read NotImplemented is not implemented in this driver.")]
    [InlineData(nameof(DriverThatRaisesErrors.Lost), unchecked((int)0x80040500), "The mount did not answer.")]
    public void ADriversOwnErrorCodeAndWordsGetThrough(string member, int code, string words)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "COM is there on Windows alone");

        var driver = Marshal.GetIDispatchForObject(new DriverThatRaisesErrors());
        try
        {
            using var dispatch = new DispatchObject(driver);
            dispatch.GetBool(nameof(DriverThatRaisesErrors.Connected)).ShouldBeTrue("premise: the driver can be read at all");

            var raised = Should.Throw<COMException>(() => dispatch.GetBool(member));

            raised.HResult.ShouldBe(code, $"0x{raised.HResult:X8}");
            raised.Message.ShouldBe(words);
            Should.Throw<COMException>(() => dispatch.InvokeMethod(nameof(DriverThatRaisesErrors.Park))).Message.ShouldBe("The mount is on fire.", "a method's error too");
        }
        finally
        {
            Marshal.Release(driver);
        }
    }
}

/// <summary>What an ASCOM driver written in .NET is to its caller: an object that is asked by name and raises its errors as exceptions.</summary>
[ComVisible(true)]
[ClassInterface(ClassInterfaceType.AutoDispatch)]
public class DriverThatRaisesErrors
{
    public bool Connected => true;

    public bool NotImplemented => throw new COMException("Property read NotImplemented is not implemented in this driver.", unchecked((int)0x80040400));

    public bool Lost => throw new COMException("The mount did not answer.", unchecked((int)0x80040500));

    public void Park() => throw new COMException("The mount is on fire.", unchecked((int)0x80040501));
}
