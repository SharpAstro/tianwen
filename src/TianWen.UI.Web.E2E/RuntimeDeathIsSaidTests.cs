using Microsoft.Playwright;
using Xunit;
using static Microsoft.Playwright.Assertions;

namespace TianWen.UI.Web.E2E;

/// <summary>
/// When the WebAssembly runtime dies, the page says so: the loading overlay's text is replaced by what happened and
/// the error banner shows it. Nothing managed runs after a trap, so this is index.html's script, outside the runtime;
/// before it the Sky Atlas said "Loading star catalog..." for ever after one (#2598).
/// </summary>
/// <remarks>
/// The trap is not made for real: a <c>WebAssembly.RuntimeError</c> is raised as an uncaught error from a timer, which
/// is how the runtime's own trap reached the page's error listener, over an overlay put up for the test. An ordinary
/// script error, which leaves .NET running, must leave the page alone.
/// </remarks>
[Collection(TianWenWebCollection.Name)]
public sealed class RuntimeDeathIsSaidTests(TianWenWebFixture fixture)
{
    [Fact]
    public async Task ARuntimeTrapReplacesTheLoadingTextAndShowsTheBannerAsync()
    {
        var page = await fixture.NewPageAsync();
        try
        {
            await page.GotoAsync(fixture.BaseUrl + "?view=sky", new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded });

            await page.EvaluateAsync("""
                () => {
                  const el = document.createElement('div');
                  el.className = 'atlas-loading';
                  el.setAttribute('data-atlas-loading', '');
                  el.textContent = 'Loading star catalog...';
                  document.body.appendChild(el);
                  setTimeout(() => { throw new WebAssembly.RuntimeError('function signature mismatch'); }, 0);
                }
                """);

            var overlay = page.Locator("[data-atlas-loading][data-app-stopped]");
            await Expect(overlay).ToHaveCountAsync(1, new() { Timeout = 10_000 });
            await Expect(overlay).ToContainTextAsync("The app stopped: function signature mismatch");
            await Expect(page.Locator("#blazor-error-ui")).ToBeVisibleAsync();
            await Expect(page.Locator("#blazor-error-ui [data-error-detail]")).ToContainTextAsync("function signature mismatch");
        }
        finally
        {
            // Closed on every path: a page left booting would starve the next case.
            await page.Context.CloseAsync();
        }
    }

    [Fact]
    public async Task AnOrdinaryScriptErrorLeavesThePageAloneAsync()
    {
        var page = await fixture.NewPageAsync();
        try
        {
            await page.GotoAsync(fixture.BaseUrl + "?view=sky", new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded });

            await page.EvaluateAsync("""
                () => {
                  const el = document.createElement('div');
                  el.setAttribute('data-atlas-loading', '');
                  el.id = 'ordinary-error-overlay';
                  el.textContent = 'Loading star catalog...';
                  document.body.appendChild(el);
                  setTimeout(() => { throw new TypeError('something else'); }, 0);
                }
                """);

            // Give the listener the same chance it had above.
            await page.WaitForTimeoutAsync(500);
            await Expect(page.Locator("#ordinary-error-overlay")).ToHaveTextAsync("Loading star catalog...");
            await Expect(page.Locator("#ordinary-error-overlay[data-app-stopped]")).ToHaveCountAsync(0);
        }
        finally
        {
            await page.Context.CloseAsync();
        }
    }
}
