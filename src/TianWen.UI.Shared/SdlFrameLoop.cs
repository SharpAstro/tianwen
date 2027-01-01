using System;
using DIR.Lib;
using SdlVulkan.Renderer;
using TianWen.UI.Abstractions;

namespace TianWen.UI.Shared;

/// <summary>SdlVulkan.Renderer's event loop and the renderer it draws with, as a host of the viewer speaks to them: tianwen-fits' window and tianwen-edit's.</summary>
public sealed class SdlFrameLoop(SdlEventLoop loop, VkRenderer renderer) : IFrameLoop
{
    /// <inheritdoc/>
    public void RequestRedraw(RectF32 changed) => loop.RequestRedraw(changed);

    /// <inheritdoc/>
    public void RepaintEverything() => renderer.MarkFullFrameDamage();

    /// <inheritdoc/>
    public bool LastFrameWasWhole => !renderer.LastFrameWasPartial;

    /// <inheritdoc/>
    public TimeSpan IdleCheckInterval
    {
        set => loop.IdleCheckInterval = value;
    }
}
