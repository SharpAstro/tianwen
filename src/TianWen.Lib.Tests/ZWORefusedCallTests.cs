using Shouldly;
using System;
using System.IO;
using System.Linq;
using TianWen.Lib.Devices.ZWO;
using TianWen.Lib.Sequencing;
using Xunit;
using static ZWOptical.SDK.EAFFocuser;
using static ZWOptical.SDK.EFWFilter;

namespace TianWen.Lib.Tests;

/// <summary>
/// What a ZWO focuser's or filter wheel's SDK refuses is a fault that a resilient call tries again, but for a value out of range and a call the device
/// does not know, which no second try mends. The drivers threw a type of their own that no resilient call knew, so one lost reply ended what asked.
/// </summary>
public class ZWORefusedCallTests
{
    [Fact]
    public void AFocusersFaultIsTriedAgainAndARefusalIsNot()
    {
        var notTried = Enum.GetValues<EAF_ERROR_CODE>()
            .Where(code => code is not EAF_ERROR_CODE.EAF_SUCCESS && !ResilientCall.IsTransient(ZWODriverException.ForRefused(code, "Failed to get the position")));

        notTried.ShouldBe([EAF_ERROR_CODE.EAF_ERROR_INVALID_VALUE, EAF_ERROR_CODE.EAF_ERROR_NOT_SUPPORTED]);
    }

    [Fact]
    public void AFilterWheelsFaultIsTriedAgainAndARefusalIsNot()
    {
        var notTried = Enum.GetValues<EFW_ERROR_CODE>()
            .Where(code => code is not EFW_ERROR_CODE.EFW_SUCCESS && !ResilientCall.IsTransient(ZWODriverException.ForRefused(code, "Failed to get the position")));

        notTried.ShouldBe([EFW_ERROR_CODE.EFW_ERROR_INVALID_VALUE, EFW_ERROR_CODE.EFW_ERROR_NOT_SUPPORTED]);
    }

    /// <summary>
    /// The codes after which no call reaches the device any more, until it is opened again: it was unplugged, or is back from that and not the one this program
    /// has open. A device that moves, or is in error, is still there.
    /// </summary>
    [Fact]
    public void ADeviceIsGoneWhereItsSdkSaysThatItWasRemovedOrIsNotOpen()
    {
        Enum.GetValues<EAF_ERROR_CODE>().Where(ZWODriverException.SaysGone)
            .ShouldBe([EAF_ERROR_CODE.EAF_ERROR_INVALID_ID, EAF_ERROR_CODE.EAF_ERROR_REMOVED, EAF_ERROR_CODE.EAF_ERROR_CLOSED], ignoreOrder: true);
        Enum.GetValues<EFW_ERROR_CODE>().Where(ZWODriverException.SaysGone)
            .ShouldBe([EFW_ERROR_CODE.EFW_ERROR_INVALID_ID, EFW_ERROR_CODE.EFW_ERROR_REMOVED, EFW_ERROR_CODE.EFW_ERROR_CLOSED], ignoreOrder: true);
    }

    [Fact]
    public void AFaultKeepsTheSdksOwnCodeAndWords()
    {
        var fault = ZWODriverException.ForRefused(EAF_ERROR_CODE.EAF_ERROR_REMOVED, "Failed to get the position of EAF").ShouldBeOfType<IOException>();

        fault.Message.ShouldBe("EAF Error EAF_ERROR_REMOVED: Failed to get the position of EAF");
        fault.InnerException.ShouldBeOfType<ZWODriverException>().Data["Error Code"].ShouldBe(EAF_ERROR_CODE.EAF_ERROR_REMOVED);
    }
}
