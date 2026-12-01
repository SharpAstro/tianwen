using System;
using System.Linq;
using DIR.Lib;
using SharpAstro.Png;
using Shouldly;
using TianWen.Lib.Devices;
using TianWen.UI.Abstractions;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// #2611: the Equipment tab's OTA header holds Remove and Edit/Save as the engine's buttons, so they are alike in height at
/// rest, while editing and with a device connected, and lie whole inside the panel. Rendered on the CPU renderer, in memory.
/// </summary>
// In the ThemeCollection because the captures call GuiTheme.Apply (process-wide); the theme goes back to Dark in a finally.
[Collection(ThemeCollection.Name)]
public class OtaHeaderButtonsTests
{
    private const uint Width = 1000;
    private const uint Height = 900;

    private enum Rest { AtRest, Editing, Connected }

    private static readonly Uri Camera = new("Camera://FakeDevice/FakeCamera1#ZWO ASI2600MM Pro");

    private static (EquipmentTab<RgbaImage> Tab, GuiAppState App) Rig(RgbaImageRenderer renderer, float dpiScale, Rest state)
    {
        var tab = new EquipmentTab<RgbaImage>(renderer) { DpiScale = dpiScale, FontPath = FontResolver.ResolveSystemFont() };
        var ota = new OTAData("Main imaging train", 530, Camera: Camera, Cover: null,
            Focuser: null, FilterWheel: null, PreferOutwardFocus: null, OutwardIsPositive: null);
        var connected = state == Rest.Connected;
        tab.ReachabilityOverride = uri => connected && DeviceBase.SameDevice(uri, Camera)
            ? EquipmentActions.DeviceReachability.Connected
            : EquipmentActions.DeviceReachability.Disconnected;
        if (state == Rest.Editing)
        {
            tab.State.BeginEditingOta(0, ota);
        }
        var app = new GuiAppState
        {
            LocalProfileKnown = true,
            ActiveProfile = new Profile(Guid.NewGuid(), "Observatory east pier",
                new ProfileData(Mount: NoneDevice.Instance.DeviceUri, Guider: NoneDevice.Instance.DeviceUri, OTAs: [ota])),
        };
        return (tab, app);
    }

    private static ClickableRegion Region(EquipmentTab<RgbaImage> tab, string action)
        => tab.GetRegisteredRegions().Single(r => r.Result is HitResult.ButtonHit { Action: var a } && a == action);

    [Theory]
    [InlineData(Rest.AtRest, 1f)]
    [InlineData(Rest.AtRest, 1.5f)]
    [InlineData(Rest.Editing, 1f)]
    [InlineData(Rest.Editing, 1.5f)]
    [InlineData(Rest.Connected, 1f)]
    [InlineData(Rest.Connected, 1.5f)]
    public void RemoveAndEditAreAlikeAndWholeInThePanel(Rest state, float dpiScale)
    {
        using var renderer = new RgbaImageRenderer(Width, Height);
        var (tab, app) = Rig(renderer, dpiScale, state);

        tab.Render(app, new RectF32(0, 0, renderer.Width, renderer.Height));

        var remove = Region(tab, "RemoveOta0");
        var edit = Region(tab, "EditOta0");

        remove.Height.ShouldBe(edit.Height, 0.5f);
        remove.Y.ShouldBe(edit.Y, 0.5f);
        remove.Height.ShouldBeGreaterThanOrEqualTo(GuiTheme.Metrics.ButtonHeight * dpiScale - 0.5f);
        foreach (var r in new[] { remove, edit })
        {
            r.Width.ShouldBeGreaterThan(0f);
            r.X.ShouldBeGreaterThanOrEqualTo(0f);
            r.Y.ShouldBeGreaterThanOrEqualTo(0f);
            (r.X + r.Width).ShouldBeLessThanOrEqualTo(renderer.Width + 0.5f);
            (r.Y + r.Height).ShouldBeLessThanOrEqualTo(renderer.Height + 0.5f);
        }
        // Edit sits right of Remove, on the one row, and the two do not overlap.
        edit.X.ShouldBeGreaterThanOrEqualTo(remove.X + remove.Width - 0.5f);
    }

    // Kept output only (TIANWEN_KEEP_TEST_OUTPUT=1): the tab in each state and palette, in the test's own dated output folder
    // under the original temp, to be looked at.
    [Theory]
    [InlineData(UiThemeState.Dark)]
    [InlineData(UiThemeState.Light)]
    [InlineData(UiThemeState.Night)]
    public void TheTabRendersInEveryStateAndPalette(UiThemeState palette)
    {
        try
        {
            GuiTheme.Apply(palette, desktopIsDark: palette != UiThemeState.Light);
            foreach (var state in Enum.GetValues<Rest>())
            {
                using var renderer = new RgbaImageRenderer(Width, Height);
                var (tab, app) = Rig(renderer, 1f, state);
                tab.Render(app, new RectF32(0, 0, renderer.Width, renderer.Height));
                Region(tab, "EditOta0");
                if (TestOutput.KeepRequested)
                {
                    var dir = SharedTestData.CreateTempTestOutputDir("OtaHeaderButtons");
                    System.IO.File.WriteAllBytes(
                        System.IO.Path.Combine(dir, $"equipment-{state}-{palette}.png"),
                        PngWriter.Encode(renderer.Surface.Pixels, renderer.Surface.Width, renderer.Surface.Height));
                }
            }
        }
        finally
        {
            GuiTheme.Apply(UiThemeState.Dark, desktopIsDark: true);
        }
    }
}
