using System.Reflection;
using Microsoft.JSInterop;
using WebGl.Renderer;

namespace TianWen.UI.Web;

/// <summary>Asks for the drawing library's scripts as the program starts, all at once.</summary>
/// <remarks>
/// The library imports them one after the other as the page comes up, a round trip each for a visitor who has not just been here. A
/// module the browser has by then costs nothing. index.html cannot ask for them: the address carries the library's version, and a module
/// under another address is another module, fetched a second time (docs/plans/web-showcase.md, "What a returning visitor waits for").
/// </remarks>
internal static class WebGlScripts
{
    private static readonly string[] Files = ["webgl-canvas.js", "webgl-text-overlay.js", "webgl-renderer.js"];

    public static void AskFor(IJSRuntime js)
    {
        // As the library writes it (its StaticAssets.Versioned); DeployedAtlasSmokeTests sees to it that no script is fetched twice.
        var version = typeof(WebGlCanvas).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0";
        foreach (var file in Files)
        {
            _ = ImportAsync(js, $"./_content/SharpAstro.WebGl/{file}?v={Uri.EscapeDataString(version)}");
        }
    }

    private static async Task ImportAsync(IJSRuntime js, string address)
    {
        try
        {
            await js.InvokeVoidAsync("import", address);
        }
        catch (JSException)
        {
            // The library imports it too, and its failure is the one that says what is missing.
        }
    }
}
