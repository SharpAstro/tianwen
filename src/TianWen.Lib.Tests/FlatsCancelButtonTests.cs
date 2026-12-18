using System.Linq;
using DIR.Lib;
using SharpAstro.Raster;
using NSubstitute;
using Shouldly;
using TianWen.Lib.Devices;
using TianWen.Lib.Sequencing;
using TianWen.UI.Abstractions;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// #2611: the running flats panel's Cancel is the engine's button at the panel's scale, so it is the theme's height at DPI 1.5
/// as at DPI 1 (it was once drawn at device-pixel scale and came out the DPI-1 button).
/// </summary>
[Collection("UI")]
public class FlatsCancelButtonTests
{
    [Theory]
    [InlineData(1f)]
    [InlineData(1.5f)]
    public void CancelIsAButtonTallAtTheDpiScale(float dpiScale)
    {
        using var renderer = new RgbaImageRenderer(1400, 900);
        var tab = new LiveSessionTab<RgbaImage>(renderer) { DpiScale = dpiScale, FontPath = AppFace.Text };
        var session = Substitute.For<ISessionTelemetry>();
        session.Run.Returns(ReportedRun.Flats);
        var state = new LiveSessionState { Mode = LiveSessionMode.Flats, ActiveSession = session };

        tab.Render(state, new RectF32(0f, 0f, 1400f, 900f), SystemTimeProvider.Instance);

        var cancel = tab.GetRegisteredRegions().Single(r => r.Result is HitResult.ButtonHit { Action: "FlatsCancel" });
        cancel.Height.ShouldBe(GuiTheme.Metrics.ButtonHeight * dpiScale, 0.5f);
    }
}
