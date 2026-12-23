using System;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Shouldly;
using TianWen.Lib.Devices.Ascom.ComInterop;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// A mount's clock over COM. It is a date there, a type of its own, and was read as the number a date is kept as, which .NET refuses: every ASCOM mount had "no
/// clock", and since a run converts its targets by the mount's clock, it skipped them all. A scripted stand-in cannot show that, so this one is a COM object.
/// </summary>
[SupportedOSPlatform("windows")]
public class AscomDispatchDateTests
{
    [Fact]
    public void AMountsClockIsReadAndSet()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "COM is there on Windows alone");

        var mount = new MountWithAClock { UTCDate = new DateTime(2026, 12, 24, 1, 2, 3) };
        var driver = Marshal.GetIDispatchForObject(mount);
        try
        {
            using var dispatch = new DispatchObject(driver);
            dispatch.GetDateTime(nameof(MountWithAClock.UTCDate)).ShouldBe(new DateTime(2026, 12, 24, 1, 2, 3));

            dispatch.Set(nameof(MountWithAClock.UTCDate), new DateTime(2026, 12, 25, 4, 5, 6));
            mount.UTCDate.ShouldBe(new DateTime(2026, 12, 25, 4, 5, 6));
        }
        finally
        {
            Marshal.Release(driver);
        }
    }
}

/// <summary>What an ASCOM telescope driver written in .NET is to its caller, for its clock.</summary>
[ComVisible(true)]
[ClassInterface(ClassInterfaceType.AutoDispatch)]
public class MountWithAClock
{
    public DateTime UTCDate { get; set; }
}
