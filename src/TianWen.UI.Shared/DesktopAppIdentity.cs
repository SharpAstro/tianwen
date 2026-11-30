using SdlVulkan.Renderer;

namespace TianWen.UI.Shared;

/// <summary>
/// Who each desktop app is to the operating system, written once for every place that says it.
///
/// <para>One <see cref="Id"/> per app, reverse-DNS, serves three readers: Windows, where it is the app id
/// (AppUserModelID) that SharpAstro.AppShell's <c>AppIdentity.Claim</c> gives the process and its Start menu
/// shortcut, so the taskbar groups the windows and the shell can name the app; SDL, which hands it to Wayland
/// (<c>app_id</c>), X11 (<c>WM_CLASS</c>) and macOS, and on Windows registers its own desktop notifications under it
/// (in the SDL releases that have them); and the macOS bundle's <c>CFBundleIdentifier</c> (<c>packaging/macos</c>).
/// One string for all of them keeps such a notification in the same group as the app's windows; inside the Store package
/// SDL is told no identifier (<see cref="SdlMetadataFor"/>), because the package's manifest names the app there. <see cref="DisplayName"/> is the shortcut's name and the bundle's
/// <c>CFBundleName</c>; the viewer's is also its Store package's display name.
/// <c>DesktopAppIdentityTests</c> holds these to the packaging files.</para>
///
/// <para>Inside the Store package the package's manifest names the app, and <c>Claim</c> leaves it alone (AppShell
/// 1.5).</para>
/// </summary>
/// <param name="Id">Reverse-DNS, lower case, no spaces: the same on every launch and every platform.</param>
/// <param name="DisplayName">The name the shell shows.</param>
public sealed record DesktopAppIdentity(string Id, string DisplayName)
{
    /// <summary><c>tianwen-gui</c>.</summary>
    public static DesktopAppIdentity Gui { get; } = new("com.sharpastro.tianwen.gui", "TianWen");

    /// <summary><c>tianwen-fits</c>, published in the Store as Astro Photo Viewer.</summary>
    public static DesktopAppIdentity Viewer { get; } = new("com.sharpastro.tianwen.fits", "Astro Photo Viewer");

    /// <summary><c>tianwen-edit</c>, the processing application.</summary>
    /// <remarks>The owner named it Workbench on 2026-11-29 (#1648): no product prefix on its screens. The id and the exe name
    /// (<c>tianwen-edit</c>) stay as they were. <see cref="WorkbenchName"/> is the one place the name is written.</remarks>
    public static DesktopAppIdentity Workbench { get; } = new("com.sharpastro.tianwen.edit", WorkbenchName);

    /// <summary>The processing application's display name, read by its identity, its window title and its command's description.</summary>
    public const string WorkbenchName = "Workbench";

    /// <summary>The Workbench window's title: its name, then the project's name once a project is open ("Workbench - 10P Tempel").</summary>
    public static string WorkbenchWindowTitle(string? project) => project is { Length: > 0 } ? $"{WorkbenchName} - {project}" : WorkbenchName;

    /// <summary>The URL scheme of the GUI's toast clicks (<c>LaunchScheme.Register</c>): lower case, and none the shell owns.</summary>
    public const string GuiLaunchScheme = "tianwen-gui";

    /// <summary>The same identity for SDL, which applies it before <c>SDL_Init</c>; the version stays the entry
    /// assembly's. Inside an app package (<paramref name="packaged"/>) the identifier is left to SDL, because the
    /// package's manifest names the app there and an id of ours would split an SDL toast from the package's windows.</summary>
    public SdlAppMetadata SdlMetadataFor(bool packaged) => new(Name: DisplayName, Identifier: packaged ? null : Id,
        Creator: "SharpAstro", Url: "https://github.com/SharpAstro/tianwen");
}
