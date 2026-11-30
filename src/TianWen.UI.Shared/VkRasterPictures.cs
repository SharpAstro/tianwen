using System;
using System.Collections.Generic;
using DIR.Lib;
using SdlVulkan.Renderer;
using TianWen.Lib.Astrometry.Catalogs;
using TianWen.Lib.Imaging;
using TianWen.UI.Abstractions;
using Vortice.Vulkan;

namespace TianWen.UI.Shared;

/// <summary>
/// Small RGBA pictures a screen already holds in memory (a Home card's last result) as Vulkan textures: one texture per key, made
/// when the pixels first arrive and replaced when the same key brings other pixels. The upload is queued and recorded at the start
/// of the next frame (<see cref="VulkanContext.QueueTextureUpload"/>), so the frame that asks never waits for the GPU; the picture is
/// drawn from the frame after the upload lands.
/// </summary>
/// <remarks>
/// The keys a screen asks with are bounded by what it lists (at most the recent-projects cap), so the dictionary is never pruned
/// while the screen is up; <see cref="Dispose"/> frees what is left. A texture dropped here is safe even in the frame that drew it,
/// because <see cref="VkTexture.Dispose"/> defers destruction until every frame that could reference it has retired.
/// </remarks>
public sealed class VkRasterPictures(VulkanContext context, Action requestRedraw) : IDisposable
{
    private sealed record Slot(VkTexture Texture, byte[] Pixels);

    private readonly Dictionary<string, Slot> _slots = new(StringComparer.Ordinal);

    /// <summary>Draws the picture of <paramref name="key"/> fitted inside <paramref name="rect"/>, once its texture is uploaded.</summary>
    public void Draw(VkRenderer renderer, string key, in ThumbnailRaster raster, RectF32 rect)
    {
        if (rect.Width < 1f || rect.Height < 1f || raster.Width < 1 || raster.Height < 1)
        {
            return;
        }

        if (!_slots.TryGetValue(key, out var slot) || !ReferenceEquals(slot.Pixels, raster.Rgba))
        {
            slot?.Texture.Dispose();
            // The thumbnail's bytes are RGBA, so the texture is too: no per-pixel swap into BGRA.
            var texture = VkTexture.CreateDeferred(context, raster.Rgba, raster.Width, raster.Height, VkFormat.R8G8B8A8Unorm);
            context.QueueTextureUpload(texture);
            _slots[key] = slot = new Slot(texture, raster.Rgba);
        }

        // Not drawable until its upload is recorded, at the start of a frame: drawing it sooner samples an image never written.
        if (!slot.Texture.IsUploaded)
        {
            requestRedraw();
            return;
        }

        var fitted = ObjectPictureCache<ObjectPicture, VkTexture>.Fit(rect, slot.Texture.Width, slot.Texture.Height);
        renderer.DrawTexture(slot.Texture.DescriptorSet, fitted.X, fitted.Y, fitted.Width, fitted.Height);
    }

    public void Dispose()
    {
        foreach (var slot in _slots.Values)
        {
            slot.Texture.Dispose();
        }

        _slots.Clear();
    }
}
