using System.Linq;
using DIR.Lib;
using SharpAstro.Raster;
using Shouldly;
using TianWen.Lib.Devices;
using TianWen.UI.Abstractions;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// The live session's polar setup panel as DSN-1 v4 draws its true/false rows: Save frames and Incremental are a label at the
/// left and a Regular switch at the right edge, each flipping its own configuration field, and only the switch does (never
/// its row or label). On done keeps its cycle button, which the design does not draw.
/// </summary>
[Collection("UI")]
public class PolarSetupSwitchTests
{
    private const int SurfaceW = 1280;
    private const int SurfaceH = 800;

    private static LiveSessionTab<RgbaImage> Render(RgbaImageRenderer renderer, LiveSessionState state)
    {
        var tab = new LiveSessionTab<RgbaImage>(renderer) { DpiScale = 1f, FontPath = AppFace.Text };
        tab.Render(state, new RectF32(0f, 0f, SurfaceW, SurfaceH), SystemTimeProvider.Instance);
        return tab;
    }

    private static LiveSessionState SetupState() => new() { Mode = LiveSessionMode.PolarAlign };

    private static (float X, float Y, float Width, float Height) Region(LiveSessionTab<RgbaImage> tab, string action)
    {
        var r = tab.GetRegisteredRegions().Where(r => r.Result is HitResult.ButtonHit h && h.Action == action).ToList();
        r.Count.ShouldBe(1, $"exactly one hit named {action}");
        return (r[0].X, r[0].Y, r[0].Width, r[0].Height);
    }

    [Fact]
    public void SaveFramesIsASwitchThatFlipsSaveFrames()
    {
        using var renderer = new RgbaImageRenderer(SurfaceW, SurfaceH);
        var state = SetupState();
        var before = state.PolarSetupConfig.SaveFrames;
        var incremental = state.PolarSetupConfig.UseIncrementalSolver;
        var tab = Render(renderer, state);

        var sw = Region(tab, "PolarSetupSaveFrames");
        sw.Width.ShouldBe(sw.Height * 40f / 22f, 6f, "a Regular switch track: 40 by 22 beside its ring");
        UiRouting.RoutePress(tab, sw.X + sw.Width / 2f, sw.Y + sw.Height / 2f);

        state.PolarSetupConfig.SaveFrames.ShouldBe(!before);
        state.PolarSetupConfig.UseIncrementalSolver.ShouldBe(incremental, "the other switch is untouched");
    }

    [Fact]
    public void IncrementalIsASwitchThatFlipsUseIncrementalSolver()
    {
        using var renderer = new RgbaImageRenderer(SurfaceW, SurfaceH);
        var state = SetupState();
        var before = state.PolarSetupConfig.UseIncrementalSolver;
        var tab = Render(renderer, state);

        var sw = Region(tab, "PolarSetupUseIncremental");
        UiRouting.RoutePress(tab, sw.X + sw.Width / 2f, sw.Y + sw.Height / 2f);

        state.PolarSetupConfig.UseIncrementalSolver.ShouldBe(!before);
    }

    [Theory]
    [InlineData("PolarSetupSaveFrames")]
    [InlineData("PolarSetupUseIncremental")]
    public void APressOnTheRowOrItsLabelFlipsNothing(string action)
    {
        using var renderer = new RgbaImageRenderer(SurfaceW, SurfaceH);
        var state = SetupState();
        var config = state.PolarSetupConfig;
        var tab = Render(renderer, state);

        var sw = Region(tab, action);
        // The label end of the row, well left of the switch, and the air just beside the switch.
        UiRouting.RoutePress(tab, sw.X - 120f, sw.Y + sw.Height / 2f);
        UiRouting.RoutePress(tab, sw.X + sw.Width + 3f, sw.Y + sw.Height / 2f);

        state.PolarSetupConfig.ShouldBe(config);
    }

    [Fact]
    public void OnDoneKeepsItsCycleButton()
    {
        using var renderer = new RgbaImageRenderer(SurfaceW, SurfaceH);
        var state = SetupState();
        var before = state.PolarSetupConfig.OnDone;
        var tab = Render(renderer, state);

        var cycle = Region(tab, "PolarSetupOnDone");
        UiRouting.RoutePress(tab, cycle.X + cycle.Width / 2f, cycle.Y + cycle.Height / 2f);

        state.PolarSetupConfig.OnDone.ShouldNotBe(before);
    }
}
