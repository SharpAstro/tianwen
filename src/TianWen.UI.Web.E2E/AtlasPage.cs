using System.Text.RegularExpressions;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace TianWen.UI.Web.E2E;

/// <summary>
/// Opens the sky atlas for a test that presses, drags or zooms it, and returns once it takes input.
/// <para>While the star tiles load, the page drops every press, drag and wheel on the canvas on purpose
/// (<c>CanvasInputBlocked</c> in <c>Planner.razor</c>) and says so in <c>[data-atlas-loading]</c>. A test that presses before
/// that notice has gone loses its press and then waits for something that never comes. It is easy to miss: a dev server has
/// no star tiles, so the notice hardly shows there, and a published page shows it for seconds (#3076, where a test failed
/// three runs of six).</para>
/// </summary>
internal static partial class AtlasPage
{
    [GeneratedRegex(@"\bactive\b")]
    private static partial Regex ActiveClass { get; }

    /// <summary>Opens <paramref name="address"/>, a link to the sky, and waits until the atlas takes input.</summary>
    public static async Task OpenAsync(IPage page, string address, float timeout)
    {
        await page.GotoAsync(address, new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded });
        await TakesInputAsync(page, timeout);
    }

    /// <summary>Turns a page that is already open to the atlas, by its chip, and waits until the atlas takes input.</summary>
    public static async Task TurnToAsync(IPage page, float timeout)
    {
        await page.Locator("[data-view=sky]").ClickAsync();
        await TakesInputAsync(page, timeout);
    }

    private static async Task TakesInputAsync(IPage page, float timeout)
    {
        await Expect(page.Locator("[data-view=sky]")).ToHaveClassAsync(ActiveClass, new() { Timeout = timeout });
        // The catalogue, the sky's first picture, tonight's best: this hint stands until all three are there.
        await Expect(page.Locator(".catalog-loading")).ToHaveCountAsync(0, new() { Timeout = timeout });
        // The atlas's first picture is what asks for the star tiles and puts the notice up. Behind a chip's click it may be
        // one animation frame away, and a notice that is not up yet would read as one that has gone.
        await page.EvaluateAsync("() => new Promise(r => requestAnimationFrame(() => requestAnimationFrame(() => r())))");
        await Expect(page.Locator("[data-atlas-loading]")).ToHaveCountAsync(0, new() { Timeout = timeout });
    }
}
