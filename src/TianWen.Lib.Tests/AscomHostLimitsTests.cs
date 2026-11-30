using Shouldly;
using System.Runtime.Versioning;
using TianWen.Lib.Devices.Ascom.ComInterop;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>What a tianwen-ascomhost helper is contained by: it dies with us and is never throttled (#2580). Starts no process.</summary>
[SupportedOSPlatform("windows")]
public class AscomHostLimitsTests
{
    [Fact]
    public void GivenTheHelperLimitsThenOnlyDiesWithParentIsAsked()
    {
        var limits = AscomHostProcess.HelperLimits;

        limits.DiesWithParent.ShouldBeTrue();
        limits.CpuCapPercent.ShouldBeNull();
        limits.CpuWeight.ShouldBeNull();
        limits.MemoryMaxBytes.ShouldBeNull();
        limits.Background.ShouldBeFalse();
        limits.EfficiencyCores.ShouldBeFalse();
    }

    [Fact]
    public void GivenTheHelperLimitsWhenValidatingThenItDoesNotThrow()
    {
        Should.NotThrow(() => AscomHostProcess.HelperLimits.Validate());
    }
}
