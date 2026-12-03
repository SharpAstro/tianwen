using System;
using System.IO;
using System.Threading.Tasks;
using DIR.Lib;
using SharpAstro.Png;
using Shouldly;
using TianWen.Lib.Imaging.Enhancement;
using TianWen.UI.Abstractions;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// Captures of the viewer's popovers whose controls are DIR.Lib's DSN-1 family (the Enhance popover's busy button and segmented
/// backend choice, the tone popover's star stretch, the background popover's neutralisation), in every state of the busy button
/// and in Dark, Light and Night, at the checklist's narrow window (1280). Written to the test's own output folder for a person
/// to look at, and run only with <c>TIANWEN_KEEP_TEST_OUTPUT=1</c>, which keeps them: the test asks nothing of the pictures
/// beyond each popover staying open, which the popover tests already pin, so on every other run it is a skip rather than three
/// frames opened, eighteen captures and eighteen PNG encodes in a collection that runs alone.
/// </summary>
[Collection(ThemeCollection.Name)]
public class ViewerPopoverCaptureTests
{
    private const uint Width = 1280;
    private const uint Height = 800;

    [Theory]
    [InlineData(UiThemeState.Dark)]
    [InlineData(UiThemeState.Light)]
    [InlineData(UiThemeState.Night)]
    public async Task EveryStateOfTheChangedPopoversIsCaptured(UiThemeState theme)
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("TIANWEN_KEEP_TEST_OUTPUT") == "1",
            "Captures for a person to look at: set TIANWEN_KEEP_TEST_OUTPUT=1 to write and keep them.");
        var ct = TestContext.Current.CancellationToken;
        try
        {
            GuiTheme.Apply(theme, desktopIsDark: theme != UiThemeState.Light);
            await using var e2e = ViewerE2E.Start(1f, Width, Height);
            await e2e.OpenAsync(e2e.WriteColourFits("frame.fits"), ct);
            await e2e.PumpUntilAsync(() => e2e.Controller.Document?.Findings.Stars is not null, "the opened frame's star detection", ct);
            e2e.State.EnhanceChoices =
            [
                new EnhanceChoice(EnhanceBackend.Auto, EnhanceChoices.AutoLabel, ["deblur", "gradient-correction", "remove-stars", "denoise-starless", "scnr-stars", "recombine"]),
                new EnhanceChoice(EnhanceBackend.TianWen, EnhanceChoices.BuiltInLabel, ["gradient-correction", "denoise-frame"]),
            ];
            var dir = SharedTestData.CreateTempTestOutputDir(nameof(ViewerPopoverCaptureTests));

            void Shot(string name, PopoverState popover, Action<ViewerState> arrange)
            {
                e2e.State.IsEnhancing = false;
                e2e.State.IsEnhanced = false;
                e2e.State.IsCancellingEnhance = false;
                arrange(e2e.State);
                popover.Open();
                e2e.Frame();
                e2e.Frame();
                popover.IsOpen.ShouldBeTrue($"{name}: the popover stayed open to be captured");
                File.WriteAllBytes(Path.Combine(dir, $"{name}-{theme}.png".ToLowerInvariant()),
                    PngWriter.Encode([.. e2e.Renderer.Surface.Pixels], (int)Width, (int)Height));
                popover.Close();
                e2e.Frame();
            }

            // A run's own steps, three of them finished: the ticks, the spinner on the fourth and the rings ahead.
            var runSteps = e2e.State.EnhanceChoices[0].Steps;
            Shot("enhance-rest", e2e.State.EnhancePopover, _ => { });
            Shot("enhance-running", e2e.State.EnhancePopover, s => { s.IsEnhancing = true; s.EnhanceProgressPct = 58f; s.EnhanceRunSteps = runSteps; s.EnhanceStepsDone = 3; });
            Shot("enhance-cancelling", e2e.State.EnhancePopover, s =>
            {
                s.IsEnhancing = true;
                s.IsCancellingEnhance = true;
                s.EnhanceProgressPct = 58f;
                s.EnhanceRunSteps = runSteps;
                s.EnhanceStepsDone = 3;
            });
            Shot("enhance-enhanced", e2e.State.EnhancePopover, s => { s.IsEnhanced = true; s.EnhanceRunSteps = runSteps; });
            Shot("tone", e2e.State.TonePopover, _ => { });
            Shot("background", e2e.State.BackgroundPopover, _ => { });
            TestContext.Current.TestOutputHelper?.WriteLine($"captures in {dir}");
        }
        finally
        {
            GuiTheme.Apply(UiThemeState.Dark, desktopIsDark: true);
        }
    }
}
