using SdlVulkan.Renderer;
using SharpAstro.Raster;
using TianWen.Lib.Imaging;
using TianWen.UI.Abstractions;
using Vortice.Vulkan;
using static Vortice.Vulkan.Vulkan;

namespace TianWen.UI.Shared;

/// <summary>
/// Vulkan side-car pipeline for the FITS image viewer.
/// Owns its own descriptor set layouts, descriptor pool, pipeline layout, and pipelines
/// for image rendering (stretch + WCS grid) and histogram rendering.
/// </summary>
public sealed unsafe class VkFitsImagePipeline : IDisposable
{
    private const int ChannelCount = 3;
    private const int HistogramBins = 512;

    // ------------------------------------------------------------------ UBO sizes

    /// <summary>
    /// std140 StretchUBO: see field layout in struct definition below.
    /// Total: 528 bytes (192 base + 16 wb + 16 bgNeut + 144 curveData + 16 lumaWeights
    /// + 16 lumaStretch + 16 stretchBlend + 16 gridColor + 16 finishParams + 48 lines + 16 oxygen + 16 dust).
    /// </summary>
    private const int StretchUboSize = 528;

    /// <summary>
    /// How many independent StretchUBO slots the stretch buffer holds.
    /// <para><b>Two, and this is load-bearing for the before/after split.</b> The split records TWO
    /// image draws into ONE command buffer, and the GPU reads a UBO at EXECUTE time, not at record
    /// time. With a single region the sequence write-A / draw / write-B / draw would hand BOTH draws
    /// whatever was written last, so the "before" half would render with the after's settings and the
    /// comparison would show no difference at all -- a silent wrong answer, not a crash.</para>
    /// </summary>
    private const int StretchUboSlots = 3;

    /// <summary>Slot 0 of the stretch UBO: the live rendition (the only slot a non-split draw uses).</summary>
    public const int UboSlotPrimary = 0;

    /// <summary>Slot 1 of the stretch UBO: the comparison ("before") rendition.</summary>
    public const int UboSlotComparison = 1;

    /// <summary>
    /// Slot 2 of the stretch UBO: the PANE-WIDE grid pass, which draws the same WCS grid the image
    /// quad draws but across the whole pane and nothing else. It needs its own slot for exactly the
    /// reason the comparison slot does -- the GPU reads a UBO at execute time, so a second draw that
    /// rewrote slot 0's grid mode would change the image draw already recorded against it.
    /// </summary>
    public const int UboSlotPaneGrid = 2;

    /// <summary>
    /// std140 HistogramUBO: 4 x int/float fields = 16 bytes, then a vec4 for each of the three curves.
    /// </summary>
    private const int HistogramUboSize = 64;

    // ------------------------------------------------------------------ Shader sources




    // ------------------------------------------------------------------ Vulkan objects

    private readonly VulkanContext _ctx;

    // Descriptor set layouts (shared by both pipelines)
    private VkDescriptorSetLayout _uboSetLayout;       // set 0: UBO
    private VkDescriptorSetLayout _samplerSetLayout;   // set 1: 3x samplers

    // Descriptor pool
    private VkDescriptorPool _descriptorPool;

    // Descriptor sets: image UBO (slot 0) + image UBO (slot 1, the comparison rendition) + histogram
    // UBO + image samplers + before-image samplers (both PER FRAME IN FLIGHT) + histogram samplers.
    private VkDescriptorSet _imageUboSet;
    private VkDescriptorSet _imageUboSetComparison;
    private VkDescriptorSet _imageUboSetPaneGrid;
    private VkDescriptorSet _histogramUboSet;
    private VkDescriptorSet _histogramSamplerSet;

    // The sampler sets exist once per frame in flight, and a frame binds the set of ITS slot. A frame's
    // command buffer references the set it bound until that frame retires, and vkUpdateDescriptorSets on
    // a set a pending frame holds is illegal; the drain that used to make it legal is gone with deferred
    // destruction (SdlVulkan.Renderer 7.28, docs/deferred-destroy-adoption.md). So the views are stamped
    // whenever one changes, each slot remembers the stamp it was last written at, and RecordImageDraw
    // rewrites a slot's set first when it is behind: the slot's previous frame retired at the BeginFrame
    // that handed out this command buffer, so the write is legal and the bind sees the current views.
    private readonly VkDescriptorSet[] _imageSamplerSets = new VkDescriptorSet[VulkanContext.MaxFramesInFlight];
    private readonly VkDescriptorSet[] _beforeSamplerSets = new VkDescriptorSet[VulkanContext.MaxFramesInFlight];
    private readonly int[] _imageSamplerSetStamp = new int[VulkanContext.MaxFramesInFlight];
    private readonly int[] _beforeSamplerSetStamp = new int[VulkanContext.MaxFramesInFlight];
    // Set 2: the star split's linear stars plate (UploadStarTexture), per frame in flight like set 1, bound to the
    // placeholder on a frame with no split.
    private readonly VkDescriptorSet[] _starSamplerSets = new VkDescriptorSet[VulkanContext.MaxFramesInFlight];
    private readonly int[] _starSamplerSetStamp = new int[VulkanContext.MaxFramesInFlight];
    // Set 3: where the picture's dark structures lie (KeepDust), for each of the two halves and per frame in flight like set 1. The first of its three samplers alone is read.
    private readonly VkDescriptorSet[][] _dustSamplerSets = PerHalf<VkDescriptorSet>();
    private readonly int[][] _dustSamplerSetStamps = PerHalf<int>();
    // Starts above the slots' zero so every set is written before its first bind.
    private int _samplerViewsStamp = 1;

    private static T[][] PerHalf<T>()
    {
        var sets = new T[Halves][];
        for (var half = 0; half < Halves; half++)
        {
            sets[half] = new T[VulkanContext.MaxFramesInFlight];
        }
        return sets;
    }

    // Shared pipeline layout
    private VkPipelineLayout _pipelineLayout;

    // Pipelines
    private VkPipeline _imagePipeline;
    private VkPipeline _histogramPipeline;

    // Shared sampler
    private VkSampler _linearSampler;
    private VkFormatFeatureFlags _r32SfloatOptimalTilingFeatures;
    private bool _r32SfloatLinearFilterSupported;

    /// <summary>
    /// The format feature flags advertised by the physical device for
    /// <see cref="VkFormat.R32Sfloat"/>'s optimal tiling, captured at sampler creation.
    /// Exposed for diagnostics: lavapipe historically returns 0 samples when linear
    /// filtering is requested without `SampledImageFilterLinear` support.
    /// </summary>
    public VkFormatFeatureFlags R32SfloatOptimalTilingFeatures => _r32SfloatOptimalTilingFeatures;
    public bool R32SfloatLinearFilterSupported => _r32SfloatLinearFilterSupported;

    // The star split's stretched stars plate (3x R32_SFLOAT 2D), screened over the starless picture by the shader.
    private readonly VkImage[] _starImages = new VkImage[ChannelCount];
    private readonly VkDeviceMemory[] _starMemories = new VkDeviceMemory[ChannelCount];
    private readonly VkImageView[] _starViews = new VkImageView[ChannelCount];
    private readonly int[] _starWidth = new int[ChannelCount];
    private readonly int[] _starHeight = new int[ChannelCount];

    // Where the dark structures of a picture lie, one texel of two numbers for four by four of its pixels (DustMap, R32G32_SFLOAT): of the picture on show and of the one it is compared with. A draw finds its
    // texture by the map it is to go by and not by its half, for a half can be pinned to what the other shows in the very frame that is being drawn.
    private const int Halves = 2;
    private readonly DustMap?[] _dustMaps = new DustMap?[Halves];
    private readonly VkImage[] _dustImages = new VkImage[Halves];
    private readonly VkDeviceMemory[] _dustMemories = new VkDeviceMemory[Halves];
    private readonly VkImageView[] _dustViews = new VkImageView[Halves];
    private readonly (int Columns, int Rows)[] _dustSizes = new (int Columns, int Rows)[Halves];

    // Channel textures (3x R32_SFLOAT 2D)
    private readonly VkImage[] _channelImages = new VkImage[ChannelCount];
    private readonly VkDeviceMemory[] _channelMemories = new VkDeviceMemory[ChannelCount];
    private readonly VkImageView[] _channelViews = new VkImageView[ChannelCount];
    private readonly int[] _channelWidth = new int[ChannelCount];
    /// <summary>
    /// Texel format of each channel texture. A document whose SOURCE was 8-bit uploads its
    /// original bytes as <see cref="VkFormat.R8Unorm"/> instead of re-quantised floats, which is
    /// a quarter of the device memory for the same picture -- and lossless with respect to the
    /// file, since the float plane was itself derived from those bytes.
    /// </summary>
    /// <remarks>
    /// <para>The shader needs no branch: <c>texture()</c> on a UNORM format returns a float
    /// already normalised to [0,1], which is exactly the range the float path uploads (a document
    /// is normalised on adopt). That equivalence is the reason this is a format change and not a
    /// pipeline change.</para>
    /// <para>Tracked per channel rather than per pipeline because the before/after split can hold
    /// a retained set in one format while the live set is in the other.</para>
    /// </remarks>
    private readonly int[] _channelHeight = new int[ChannelCount];
    private readonly VkFormat[] _channelFormats = CreateFormats();
    private readonly long[] _channelBytes = new long[ChannelCount];

    private static VkFormat[] CreateFormats()
    {
        var formats = new VkFormat[ChannelCount];
        Array.Fill(formats, VkFormat.R32Sfloat);
        return formats;
    }

    // Retained pre-enhance channel textures (the "before" half of the split). Populated ONLY by
    // TryRetainChannelsAsBefore, which MOVES the live handles here rather than copying any pixels --
    // see that method for why that is free.
    private readonly VkImage[] _beforeImages = new VkImage[ChannelCount];
    private readonly VkDeviceMemory[] _beforeMemories = new VkDeviceMemory[ChannelCount];
    private readonly VkImageView[] _beforeViews = new VkImageView[ChannelCount];

    // What a sampler set binds for a channel that has no texture at the moment: a 1x1 zero, owned for
    // the pipeline's life and never replaced. A channel is without one between a destroy and a create
    // that THREW (out of device memory, or a one-shot that gave up on a stuck GPU), and a set that
    // skipped such a channel kept the view it held before, which that destroy had just freed: binding
    // it is invalid, and on a strict driver a device fault.
    private VkImage _fallbackImage;
    private VkDeviceMemory _fallbackMemory;
    private VkImageView _fallbackView;
    private readonly int[] _beforeWidth = new int[ChannelCount];
    private readonly int[] _beforeHeight = new int[ChannelCount];
    private long _beforeChannelBytes;

    // True while the before slots hold textures UPLOADED here (an unsharpened master), as TryUploadBeforeChannel makes them: always
    // R32Sfloat, unlike a retained live set, whose format is whatever the live upload chose.
    private bool _beforeUploaded;

    // Histogram textures (3x R32F stored as 512×1 2D)
    private readonly VkImage[] _histImages = new VkImage[ChannelCount];
    private readonly VkDeviceMemory[] _histMemories = new VkDeviceMemory[ChannelCount];
    private readonly VkImageView[] _histViews = new VkImageView[ChannelCount];

    // Stretch UBO buffer (persistently mapped). Holds StretchUboSlots slots, each aligned up to the
    // device's minUniformBufferOffsetAlignment so a descriptor can address a slot by offset.
    private VkBuffer _stretchUboBuffer;
    private VkDeviceMemory _stretchUboMemory;
    private byte* _stretchUboMapped;
    private int _stretchUboSlotStride;

    // Shadow of the bytes last written to each stretch UBO slot, and whether the most recent write
    // changed them. See StretchUboChanged for why this exists rather than a hand-written cache key.
    private readonly byte[][] _stretchUboShadow = new byte[StretchUboSlots][];
    private readonly bool[] _stretchUboEverWritten = new bool[StretchUboSlots];
    private readonly bool[] _stretchUboChanged = new bool[StretchUboSlots];

    // Histogram UBO buffer (persistently mapped)
    private VkBuffer _histogramUboBuffer;
    private VkDeviceMemory _histogramUboMemory;
    private byte* _histogramUboMapped;

    // Staging buffer for texture uploads
    private VkBuffer _stagingBuffer;
    private VkDeviceMemory _stagingMemory;
    private ulong _stagingSize;

    private bool _disposed;

    // ------------------------------------------------------------------ Constructor

    public VkFitsImagePipeline(VulkanContext ctx)
    {
        _ctx = ctx;

        CreateDescriptorSetLayouts();
        CreateDescriptorPool();
        AllocateDescriptorSets();
        CreatePipelineLayout();
        CreateSampler();
        CreateUboBuffers();
        CreatePlaceholderTextures();
        CreatePipelines();
    }

    // ------------------------------------------------------------------ Public API

    /// <summary>
    /// Reads back the first <paramref name="count"/> floats of channel slot
    /// <paramref name="channel"/> into <paramref name="destination"/>. Diagnostic helper used
    /// by tests to confirm whether texture upload actually placed data on the GPU. Blocks
    /// on a one-shot command buffer + queue idle (slow -- not for production hot paths).
    /// </summary>
    public unsafe void ReadbackChannelFirstFloats(int channel, Span<float> destination)
    {
        if ((uint)channel >= ChannelCount)
            throw new ArgumentOutOfRangeException(nameof(channel));
        if (_channelWidth[channel] == 0 || _channelHeight[channel] == 0)
            throw new InvalidOperationException("Channel texture has no data uploaded.");

        var api = _ctx.DeviceApi;
        var count = destination.Length;
        // Follow the texel format: an 8-bit channel reads back one byte per texel, and sizing the
        // scratch for floats would ask the driver for four times the data that exists.
        var isByteFormat = _channelFormats[channel] == VkFormat.R8Unorm;
        var byteSize = (ulong)(count * (isByteFormat ? sizeof(byte) : sizeof(float)));

        // Host-visible scratch buffer (separate from _stagingBuffer to avoid trampling it).
        VkBufferCreateInfo bufCI = new()
        {
            size = byteSize,
            usage = VkBufferUsageFlags.TransferDst,
            sharingMode = VkSharingMode.Exclusive
        };
        api.vkCreateBuffer(&bufCI, null, out var scratch).CheckResult();
        try
        {
            api.vkGetBufferMemoryRequirements(scratch, out var memReqs);
            VkMemoryAllocateInfo allocInfo = new()
            {
                allocationSize = memReqs.size,
                memoryTypeIndex = _ctx.FindMemoryType(memReqs.memoryTypeBits,
                    VkMemoryPropertyFlags.HostVisible | VkMemoryPropertyFlags.HostCoherent)
            };
            api.vkAllocateMemory(&allocInfo, null, out var scratchMem).CheckResult();
            try
            {
                api.vkBindBufferMemory(scratch, scratchMem, 0);

                // Clamp copy extent so the GPU writes exactly `count` texels into the
                // scratch buffer -- a full row (`_channelWidth` texels) would overflow our
                // tiny scratch buffer. Hardware drivers tolerate the overflow silently;
                // lavapipe segfaults the process and tanks the rest of the test suite.
                var width = (uint)Math.Min(count, _channelWidth[channel]);
                var rowsNeeded = (int)Math.Ceiling((double)count / Math.Max(width, 1));
                var height = (uint)Math.Min(_channelHeight[channel], Math.Max(rowsNeeded, 1));

                _ctx.ExecuteOneShot(cmd =>
                {
                    TransitionImageLayout(cmd, _channelImages[channel],
                        VkImageLayout.ShaderReadOnlyOptimal, VkImageLayout.TransferSrcOptimal);

                    VkBufferImageCopy region = new()
                    {
                        bufferOffset = 0,
                        bufferRowLength = 0,
                        bufferImageHeight = 0,
                        imageSubresource = new VkImageSubresourceLayers(VkImageAspectFlags.Color, 0, 0, 1),
                        imageOffset = new VkOffset3D(0, 0, 0),
                        imageExtent = new VkExtent3D(width, height, 1)
                    };
                    api.vkCmdCopyImageToBuffer(cmd, _channelImages[channel],
                        VkImageLayout.TransferSrcOptimal, scratch, 1, &region);

                    TransitionImageLayout(cmd, _channelImages[channel],
                        VkImageLayout.TransferSrcOptimal, VkImageLayout.ShaderReadOnlyOptimal);
                });

                void* mapped;
                api.vkMapMemory(scratchMem, 0, byteSize, 0, &mapped);
                if (isByteFormat)
                {
                    // Undo the UNORM encoding so callers see the same [0,1] floats they would get
                    // from a float channel. This mirrors what the SAMPLER does, which is the whole
                    // reason the shader needs no branch -- so the diagnostic must not either.
                    var raw = new ReadOnlySpan<byte>(mapped, count);
                    for (var i = 0; i < count; i++)
                    {
                        destination[i] = raw[i] / 255f;
                    }
                }
                else
                {
                    new ReadOnlySpan<float>(mapped, count).CopyTo(destination);
                }
                api.vkUnmapMemory(scratchMem);
            }
            finally
            {
                api.vkFreeMemory(scratchMem);
            }
        }
        finally
        {
            api.vkDestroyBuffer(scratch);
        }
    }

    /// <summary>
    /// Uploads a R32_SFLOAT 2D image into channel slot <paramref name="channel"/> (0-based).
    /// Creates or recreates the texture if the dimensions OR the format changed.
    /// </summary>
    /// <remarks>
    /// For a document whose source was 8-bit, prefer the <see cref="ReadOnlySpan{T}"/>-of-byte
    /// overload: same picture, a quarter of the device memory, and no re-quantise step.
    /// </remarks>
    public void UploadChannelTexture(ReadOnlySpan<float> data, int channel, int width, int height)
    {
        if ((uint)channel >= ChannelCount)
            throw new ArgumentOutOfRangeException(nameof(channel));

        var byteSize = (ulong)(data.Length * sizeof(float));
        EnsureStagingBuffer(byteSize);
        CopyToStaging(data, byteSize);
        UploadStagedChannel(channel, width, height, byteSize, VkFormat.R32Sfloat);
    }

    /// <summary>
    /// Uploads an 8-bit single-component 2D image into channel slot <paramref name="channel"/> as
    /// <see cref="VkFormat.R8Unorm"/>. One quarter of the device memory of the float overload for the
    /// same picture, and for a document whose source was 8-bit it is also lossless: the float plane
    /// the other overload would upload was derived from these very bytes.
    /// </summary>
    /// <remarks>
    /// The sampler returns [0,1] for a UNORM format, matching what the float path uploads, so the
    /// fragment shader is unchanged and unaware. Do NOT use this for data whose range is not already
    /// [0,1] at 8-bit precision -- a live camera frame stays on the float overload.
    /// </remarks>
    public void UploadChannelTexture(ReadOnlySpan<byte> data, int channel, int width, int height)
    {
        if ((uint)channel >= ChannelCount)
            throw new ArgumentOutOfRangeException(nameof(channel));

        var byteSize = (ulong)data.Length;
        EnsureStagingBuffer(byteSize);
        CopyToStaging(data, byteSize);
        UploadStagedChannel(channel, width, height, byteSize, VkFormat.R8Unorm);
    }

    /// <summary>
    /// Shared tail of both upload overloads: recreate the texture when its geometry OR its format
    /// changed, rebind, then copy from the staging buffer already filled by the caller.
    /// </summary>
    /// <remarks>
    /// <b>The format is part of the recreate condition, not just the size.</b> A texture cannot
    /// change texel format in place, so opening an 8-bit file after a float one (or the reverse) at
    /// identical dimensions must still allocate: without the format term the copy would reinterpret
    /// the new bytes through the old format and draw garbage at the right size, which is the failure
    /// mode most likely to look like a stretch bug.
    /// </remarks>
    private void UploadStagedChannel(int channel, int width, int height, ulong byteSize, VkFormat format)
    {
        if (_channelWidth[channel] != width || _channelHeight[channel] != height
            || _channelFormats[channel] != format)
        {
            DestroyChannelTexture(channel);
            CreateChannelTextureOrFreeBefore(channel, width, height, format);
            // The sets are rewritten per slot at draw time (see the sampler-set fields); nothing is
            // written here, where a frame in flight may still hold the set that points at the old view.
            SamplerViewsChanged();
        }

        UploadToImage(_channelImages[channel], (uint)width, (uint)height, byteSize, format);
        _channelWidth[channel] = width;
        _channelHeight[channel] = height;
    }

    /// <summary>
    /// Uploads one channel of the star split's LINEAR stars plate, which the shader stretches by the stars' own colour asinh
    /// (<c>finishParams.zw</c>, <see cref="TianWen.Lib.Imaging.ScreenedStars"/>) and screens over the stretched starless
    /// picture. No display lever edits it, so the plate is uploaded once and its strength is a uniform.
    /// </summary>
    public void UploadStarTexture(ReadOnlySpan<float> data, int channel, int width, int height)
    {
        if ((uint)channel >= ChannelCount)
            throw new ArgumentOutOfRangeException(nameof(channel));

        var byteSize = (ulong)(data.Length * sizeof(float));
        EnsureStagingBuffer(byteSize);
        CopyToStaging(data, byteSize);
        if (_starWidth[channel] != width || _starHeight[channel] != height)
        {
            DestroyStarTexture(channel);
            CreateSampledTexture(width, height, VkFormat.R32Sfloat, out _starImages[channel], out _starMemories[channel],
                out _starViews[channel], out _);
            SamplerViewsChanged();
        }
        UploadToImage(_starImages[channel], (uint)width, (uint)height, byteSize, VkFormat.R32Sfloat);
        _starWidth[channel] = width;
        _starHeight[channel] = height;
    }

    /// <summary>Frees the star split's textures (a frame with no split binds the placeholder in their place).</summary>
    public void ReleaseStarTextures()
    {
        for (var i = 0; i < ChannelCount; i++)
        {
            DestroyStarTexture(i);
        }
    }

    /// <summary>True while a star split's stars plate is uploaded.</summary>
    public bool HasStarTextures => _starViews[0] != VkImageView.Null;

    private void DestroyStarTexture(int channel)
    {
        if (_starViews[channel] == VkImageView.Null)
        {
            return;
        }
        SamplerViewsChanged();
        _ctx.DeferDestroy(view: _starViews[channel], image: _starImages[channel], memory: _starMemories[channel]);
        _starViews[channel] = VkImageView.Null;
        _starImages[channel] = VkImage.Null;
        _starMemories[channel] = VkDeviceMemory.Null;
        _starWidth[channel] = 0;
        _starHeight[channel] = 0;
    }

    /// <summary>
    /// Holds the maps that the frame about to be drawn makes dust lanes darker by, and no others: of the picture on show and of the one it is compared with, null where there is none. Render thread, outside
    /// recording; a map that is held already costs nothing.
    /// </summary>
    public void KeepDust(DustMap? shown, DustMap? compared)
    {
        KeepDustOf(0, shown);
        KeepDustOf(1, ReferenceEquals(compared, shown) ? null : compared);
    }

    /// <summary>Whether a draw can make dust lanes darker by this map: there is one, and it is held (<see cref="KeepDust"/>).</summary>
    public bool HoldsDust(DustMap? map) => map is not null && Array.IndexOf(_dustMaps, map) >= 0;

    private void KeepDustOf(int half, DustMap? map)
    {
        if (ReferenceEquals(_dustMaps[half], map))
        {
            return;
        }

        _dustMaps[half] = null;
        if (map is null)
        {
            DestroyDustTexture(half);
            return;
        }

        var byteSize = (ulong)(map.Cells.Length * sizeof(float));
        EnsureStagingBuffer(byteSize);
        CopyToStaging(map.Cells, byteSize);
        if (_dustSizes[half] != (map.Columns, map.Rows))
        {
            DestroyDustTexture(half);
            CreateSampledTexture(map.Columns, map.Rows, VkFormat.R32G32Sfloat, out _dustImages[half], out _dustMemories[half], out _dustViews[half], out _);
            _dustSizes[half] = (map.Columns, map.Rows);
            SamplerViewsChanged();
        }
        UploadToImage(_dustImages[half], (uint)map.Columns, (uint)map.Rows, byteSize, VkFormat.R32G32Sfloat);
        _dustMaps[half] = map;
    }

    private void DestroyDustTexture(int half)
    {
        if (_dustViews[half] == VkImageView.Null)
        {
            return;
        }
        SamplerViewsChanged();
        _ctx.DeferDestroy(view: _dustViews[half], image: _dustImages[half], memory: _dustMemories[half]);
        _dustViews[half] = VkImageView.Null;
        _dustImages[half] = VkImage.Null;
        _dustMemories[half] = VkDeviceMemory.Null;
        _dustSizes[half] = default;
    }

    /// <summary>
    /// Frees the channel textures at or above <paramref name="liveChannelCount"/>, leaving each as a
    /// 1x1 placeholder. Call after an upload pass that populated fewer slots than the last one did.
    /// </summary>
    /// <remarks>
    /// <para><b>Nothing else shrinks them.</b> A channel texture is destroyed only when it is
    /// re-uploaded at a different geometry or format, so a view that stops sampling a channel leaves it
    /// allocated at the previous document's full size. Two ordinary sequences strand it: pressing C on a
    /// 3-plane master drops to one sampled slot and holds two full-size textures, and stepping from a
    /// master to a mono sub in the same folder does the same across documents. Neither is visible to the
    /// GC or to working set, which is why it went unnoticed.</para>
    /// <para>A 1x1 placeholder rather than a null view, because Vulkan forbids binding a descriptor set
    /// that references a destroyed view even when the shader never samples it -- the same reason
    /// <see cref="CreatePlaceholderTextures"/> exists at all.</para>
    /// <para>The in-flight hazard is handled once, in <see cref="DestroyChannelTexture"/>. This method
    /// originally argued it needed no wait because the recreate branch of
    /// <see cref="UploadStagedChannel"/> does the same thing and relies on the renderer having waited
    /// its frame fence -- true about the precedent, wrong about the fence, and so wrong about both.
    /// See that method for what the fence actually retires.</para>
    /// <para>The BEFORE slots are deliberately untouched. They hold the split's left half, which is a
    /// deliberate retention with its own release path (<see cref="ReleaseBeforeChannels"/>); freeing
    /// them here would empty the comparison the user is looking at.</para>
    /// </remarks>
    public void ReleaseChannelTexturesFrom(int liveChannelCount)
    {
        if (liveChannelCount >= ChannelCount)
        {
            return;
        }

        var placeholder = new float[] { 0f };
        var byteSize = (ulong)sizeof(float);
        var staged = false;

        for (var i = Math.Max(0, liveChannelCount); i < ChannelCount; i++)
        {
            // Already a placeholder, or vacated into the before slot (width 0): nothing to reclaim,
            // and a vacated slot's handles now belong to the before arrays.
            if (_channelWidth[i] <= 1 && _channelHeight[i] <= 1)
            {
                continue;
            }

            DestroyChannelTexture(i);

            // Staged once and uploaded per slot: UploadToImage is synchronous, so the reuse is safe.
            if (!staged)
            {
                EnsureStagingBuffer(byteSize);
                CopyToStaging(placeholder.AsSpan(), byteSize);
                staged = true;
            }

            CreateChannelTexture(i, 1, 1, VkFormat.R32Sfloat);
            SamplerViewsChanged();

            UploadToImage(_channelImages[i], 1, 1, byteSize, VkFormat.R32Sfloat);
            _channelWidth[i] = 1;
            _channelHeight[i] = 1;
        }
    }

    /// <summary>
    /// True while pre-enhance channel textures are retained for the before/after split's left half.
    /// </summary>
    public bool HasBeforeChannels { get; private set; }

    /// <summary>Width of the retained "before" channel textures, or 0 when there are none.</summary>
    /// <remarks>
    /// Not always the live frame's width: an enhance run on a cropped view bakes the crop in, so the
    /// retained textures are the UNCROPPED original and the split has to place them accordingly.
    /// </remarks>
    public int BeforeChannelWidth => HasBeforeChannels ? _beforeWidth[0] : 0;

    /// <summary>Height of the retained "before" channel textures, or 0 when there are none.</summary>
    public int BeforeChannelHeight => HasBeforeChannels ? _beforeHeight[0] : 0;

    /// <summary>
    /// Device memory currently held by the retained before textures, in bytes. Reported so the host
    /// can declare it to the GC (<c>GC.AddMemoryPressure</c>): a <c>VkImage</c> is invisible to
    /// <c>GC.GetGCMemoryInfo().MemoryLoadBytes</c>, so without this the runtime under-estimates how
    /// tight memory is by exactly the amount this cache is costing.
    /// </summary>
    public long BeforeChannelBytes => _beforeChannelBytes;

    /// <summary>
    /// Device memory currently held by the LIVE channel textures, in bytes, as the driver reported
    /// it (<c>VkMemoryRequirements.size</c>, so it includes any alignment padding).
    /// </summary>
    /// <remarks>
    /// Exists so a texture-format change can be measured instead of argued: a <c>VkImage</c> is
    /// invisible to the GC, so neither <c>GC.GetTotalAllocatedBytes</c> nor working set can see the
    /// device half of what the viewer holds. Same reasoning as
    /// <see cref="StagingBufferSize"/> and <see cref="BeforeChannelBytes"/>.
    /// </remarks>
    public long ChannelDeviceBytes
    {
        get
        {
            var total = 0L;
            for (var i = 0; i < ChannelCount; i++) { total += _channelBytes[i]; }
            return total;
        }
    }

    /// <summary>
    /// Moves the CURRENT channel textures into the before slot, so the next upload allocates fresh
    /// ones and the pre-upload pixels stay available for the split's left half.
    /// </summary>
    /// <remarks>
    /// <para><b>This copies nothing.</b> <see cref="UploadChannelTexture"/> reuses a same-size
    /// texture and writes over it, so at the moment an enhanced frame is applied the pre-enhance
    /// pixels are ALREADY resident on the GPU. Retaining them is therefore not a capture but a
    /// decision not to overwrite: three handles move aside and the replacement allocates. No
    /// readback, no host copy, no second upload, no added latency on the apply -- the only cost is
    /// the deferred free.</para>
    /// <para>Call on the render thread, OUTSIDE command-buffer recording (the same position in the
    /// frame as a texture upload). Returns false when there is nothing worth retaining.</para>
    /// </remarks>
    public bool TryRetainChannelsAsBefore()
    {
        // A 1x1 placeholder is not a "before" -- retaining it would light up the split affordance
        // for a comparison that shows one interpolated pixel.
        var haveRealTexture = false;
        for (var i = 0; i < ChannelCount; i++)
        {
            if (_channelImages[i] != VkImage.Null && _channelWidth[i] > 1 && _channelHeight[i] > 1)
            {
                haveRealTexture = true;
                break;
            }
        }
        if (!haveRealTexture)
        {
            return false;
        }

        ReleaseBeforeChannels();

        long bytes = 0;
        for (var i = 0; i < ChannelCount; i++)
        {
            _beforeImages[i] = _channelImages[i];
            _beforeMemories[i] = _channelMemories[i];
            _beforeViews[i] = _channelViews[i];
            _beforeWidth[i] = _channelWidth[i];
            _beforeHeight[i] = _channelHeight[i];
            bytes += (long)_channelWidth[i] * _channelHeight[i] * sizeof(float);

            // Vacate the live slot WITHOUT destroying anything: zeroing the dimensions is what
            // makes the next UploadChannelTexture take its create-fresh branch instead of writing
            // over the pixels just retained.
            _channelImages[i] = VkImage.Null;
            _channelMemories[i] = VkDeviceMemory.Null;
            _channelViews[i] = VkImageView.Null;
            _channelWidth[i] = 0;
            _channelHeight[i] = 0;
            _channelFormats[i] = VkFormat.R32Sfloat;
            _channelBytes[i] = 0;
        }
        SamplerViewsChanged();

        _beforeChannelBytes = bytes;
        HasBeforeChannels = true;

        // Declare it: a VkImage is invisible to the GC, so without this the runtime believes it has
        // ~100 MB more headroom than it does -- and the weak-reference DocumentCache goes on keeping
        // stale documents alive at exactly the moment this cache made memory scarce.
        GC.AddMemoryPressure(bytes);
        return true;
    }

    /// <summary>
    /// Uploads one plane into before slot <paramref name="channel"/>, for a before that is not the live set's own outgoing pixels (an
    /// unsharpened master, #1883). The first upload after anything else held the slots releases that set; the next of the same
    /// size overwrites in place, as a live upload does. A slot of a different size gets a new texture and the old one goes through
    /// <c>VulkanContext.DeferDestroy</c>, never destroyed while a frame in flight may sample it. Render thread, outside recording.
    /// </summary>
    /// <returns>False when the device is out of memory: the before slots are then empty.</returns>
    public bool TryUploadBeforeChannel(ReadOnlySpan<float> data, int channel, int width, int height)
    {
        if ((uint)channel >= ChannelCount)
            throw new ArgumentOutOfRangeException(nameof(channel));

        if (!_beforeUploaded)
        {
            ReleaseBeforeChannels();
        }

        var byteSize = (ulong)(data.Length * sizeof(float));
        EnsureStagingBuffer(byteSize);
        CopyToStaging(data, byteSize);

        if (_beforeViews[channel] == VkImageView.Null || _beforeWidth[channel] != width || _beforeHeight[channel] != height)
        {
            if (_beforeViews[channel] != VkImageView.Null)
            {
                _ctx.DeferDestroy(view: _beforeViews[channel], image: _beforeImages[channel], memory: _beforeMemories[channel]);
                _beforeViews[channel] = VkImageView.Null;
                _beforeImages[channel] = VkImage.Null;
                _beforeMemories[channel] = VkDeviceMemory.Null;
                _beforeWidth[channel] = 0;
                _beforeHeight[channel] = 0;
            }

            try
            {
                CreateSampledTexture(width, height, VkFormat.R32Sfloat, out _beforeImages[channel], out _beforeMemories[channel],
                    out _beforeViews[channel], out _);
            }
            catch (VkException)
            {
                // A cache, like every before set: the live image keeps the memory.
                ReleaseBeforeChannels();
                return false;
            }

            _beforeWidth[channel] = width;
            _beforeHeight[channel] = height;
            SamplerViewsChanged();
        }

        UploadToImage(_beforeImages[channel], (uint)width, (uint)height, byteSize, VkFormat.R32Sfloat);

        // The pressure declared is what the slots hold now: swap the old figure for the new.
        long bytes = 0;
        for (var i = 0; i < ChannelCount; i++)
        {
            bytes += (long)_beforeWidth[i] * _beforeHeight[i] * sizeof(float);
        }
        if (_beforeChannelBytes > 0)
        {
            GC.RemoveMemoryPressure(_beforeChannelBytes);
        }
        GC.AddMemoryPressure(bytes);
        _beforeChannelBytes = bytes;
        _beforeUploaded = true;
        HasBeforeChannels = true;
        return true;
    }

    /// <summary>
    /// Frees the retained before textures. Safe to call when nothing is retained. Call on the render
    /// thread, outside command-buffer recording.
    /// </summary>
    public void ReleaseBeforeChannels()
    {
        if (!HasBeforeChannels)
        {
            return;
        }

        for (var i = 0; i < ChannelCount; i++)
        {
            // Deferred: a frame in flight, or the one being recorded, may hold the set that samples
            // these. The context destroys them once every such frame has retired.
            _ctx.DeferDestroy(view: _beforeViews[i], image: _beforeImages[i], memory: _beforeMemories[i]);
            _beforeViews[i] = VkImageView.Null;
            _beforeImages[i] = VkImage.Null;
            _beforeMemories[i] = VkDeviceMemory.Null;
            _beforeWidth[i] = 0;
            _beforeHeight[i] = 0;
        }

        if (_beforeChannelBytes > 0)
        {
            GC.RemoveMemoryPressure(_beforeChannelBytes);
        }
        _beforeChannelBytes = 0;
        HasBeforeChannels = false;
        _beforeUploaded = false;

        // The before sets are rewritten per slot at draw time from whatever is retained then (the live
        // views when nothing is), so nothing is written here. That also removes the teardown trap this
        // used to guard against: Dispose frees the pool before it releases the before channels, and a
        // write into a freed set with a destroyed sampler was an access violation on window close.
        SamplerViewsChanged();
    }

    // Creates a live channel texture, and if the device is out of memory, frees the retained before
    // set and tries once more. The before textures are a CACHE: the live image is what the user is
    // looking at, so it always wins the memory. Without this the enhance apply would surface an
    // allocation failure as a broken viewer rather than as a quietly-dropped comparison.
    private void CreateChannelTextureOrFreeBefore(int channel, int width, int height, VkFormat format)
    {
        try
        {
            CreateChannelTexture(channel, width, height, format);
        }
        catch (VkException) when (HasBeforeChannels)
        {
            ReleaseBeforeChannels();
            CreateChannelTexture(channel, width, height, format);
        }
    }

    /// <summary>
    /// Uploads 512 R32F histogram bins into histogram slot <paramref name="channel"/> (0-based).
    /// The data is stored as a 512×1 2D texture.
    /// </summary>
    public void UploadHistogramTexture(ReadOnlySpan<float> data, int channel)
    {
        if ((uint)channel >= ChannelCount)
            throw new ArgumentOutOfRangeException(nameof(channel));

        var byteSize = (ulong)(data.Length * sizeof(float));
        EnsureStagingBuffer(byteSize);
        CopyToStaging(data, byteSize);
        UploadToImage(_histImages[channel], HistogramBins, 1, byteSize, VkFormat.R32Sfloat);
    }

    /// <summary>
    /// Writes all stretch parameters into the persistently-mapped stretch UBO.
    /// The <paramref name="cmd"/> parameter is unused (coherent memory, no flush needed) but
    /// kept for API symmetry with future non-coherent implementations.
    /// </summary>
    /// <summary>Image source mode for the fragment shader.</summary>
    public enum ImageSource
    {
        /// <summary>Pre-debayered channels (existing path: 1-3 separate R32F textures).</summary>
        ProcessedChannels = 0,
        /// <summary>Raw mono: single R32F texture, no debayer needed.</summary>
        RawMono = 1,
        /// <summary>Raw Bayer mosaic: single R32F texture, demosaiced in the shader
        /// (which branch: the <c>debayerMode</c> argument of <see cref="UpdateStretchUBO"/>).</summary>
        RawBayer = 2,
    }

    /// <summary>
    /// Diagnostic: copies the entire stretch UBO contents into <paramref name="destination"/>.
    /// The UBO is host-visible host-coherent, so this is just a host-to-host memcpy --
    /// it reflects exactly what the GPU will read at draw time.
    /// </summary>
    public unsafe void ReadStretchUboBytes(Span<byte> destination)
    {
        new ReadOnlySpan<byte>(_stretchUboMapped, Math.Min(destination.Length, StretchUboSize)).CopyTo(destination);
    }

    public void UpdateStretchUBO(
        VkCommandBuffer cmd,
        int channelCount, int stretchMode, float normFactor,
        float curvesBoost, float curvesMidpoint, float hdrAmount, float hdrKnee,
        (float R, float G, float B) pedestal,
        (float R, float G, float B) shadows,
        (float R, float G, float B) midtones,
        (float R, float G, float B) highlights,
        (float R, float G, float B) rescale,
        int gridMode, float gridSpacingRA, float gridSpacingDec, float gridLineWidth,
        float imageW, float imageH, float crPix1, float crPix2,
        float crValRA, float crValDec,
        ReadOnlySpan<float> cdMatrix,
        (float R, float G, float B) whiteBalance = default,
        (float R, float G, float B) bgNeutralization = default,
        int curvesMode = 0,
        ReadOnlySpan<float> curveData = default,
        ImageSource imageSource = ImageSource.ProcessedChannels,
        int bayerOffsetX = 0, int bayerOffsetY = 0,
        (float R, float G, float B) lumaWeights = default,
        (float Shadow, float Midtones, float Rescale) lumaStretch = default,
        float lumaBlend = 1f,
        float normalizeScale = 1f,
        int debayerMode = 1,
        float texelsPerPixel = 1f,
        float finishContrast = 0f,
        float finishSaturation = 1f,
        float starBeta = 0f,
        StarStretchMethod starMethod = StarStretchMethod.Arcsinh,
        float backgroundSky = 1f,
        LinePalette? palette = null,
        float starSaturation = 1f,
        LinesTakenApart lines = default,
        OxygenCurve oxygen = default,
        float dustStrength = 0f,
        int slot = UboSlotPrimary)
    {
        if ((uint)slot >= StretchUboSlots)
            throw new ArgumentOutOfRangeException(nameof(slot));

        var p = _stretchUboMapped + slot * _stretchUboSlotStride;

        WriteInt(p, 0, channelCount);
        WriteInt(p, 4, stretchMode);
        WriteFloat(p, 8, normFactor);
        WriteFloat(p, 12, curvesBoost);
        WriteFloat(p, 16, curvesMidpoint);
        WriteFloat(p, 20, hdrAmount);
        WriteFloat(p, 24, hdrKnee);
        WriteInt(p, 28, curvesMode);

        // pedestal (vec4 at offset 32)
        WriteFloat(p, 32, pedestal.R);
        WriteFloat(p, 36, pedestal.G);
        WriteFloat(p, 40, pedestal.B);
        WriteFloat(p, 44, 0f);

        // shadows (vec4 at offset 48)
        WriteFloat(p, 48, shadows.R);
        WriteFloat(p, 52, shadows.G);
        WriteFloat(p, 56, shadows.B);
        WriteFloat(p, 60, 0f);

        // midtones (vec4 at offset 64)
        WriteFloat(p, 64, midtones.R);
        WriteFloat(p, 68, midtones.G);
        WriteFloat(p, 72, midtones.B);
        WriteFloat(p, 76, 0f);

        // highlights (vec4 at offset 80)
        WriteFloat(p, 80, highlights.R);
        WriteFloat(p, 84, highlights.G);
        WriteFloat(p, 88, highlights.B);
        WriteFloat(p, 92, 0f);

        // rescale (vec4 at offset 96)
        WriteFloat(p, 96, rescale.R);
        WriteFloat(p, 100, rescale.G);
        WriteFloat(p, 104, rescale.B);
        WriteFloat(p, 108, 0f);

        WriteInt(p, 112, gridMode);
        WriteFloat(p, 116, gridSpacingRA);
        WriteFloat(p, 120, gridSpacingDec);
        WriteFloat(p, 124, gridLineWidth);

        // imageSize (vec2 at offset 128)
        WriteFloat(p, 128, imageW);
        WriteFloat(p, 132, imageH);

        // crPix (vec2 at offset 136)
        WriteFloat(p, 136, crPix1);
        WriteFloat(p, 140, crPix2);

        // crVal (vec2 at offset 144)
        WriteFloat(p, 144, crValRA);
        WriteFloat(p, 148, crValDec);

        WriteInt(p, 152, (int)imageSource);
        WriteInt(p, 156, bayerOffsetX + bayerOffsetY * 65536);

        // cdMatrix stored col-major as 2 vec4s:
        // cdCol0 at offset 160: (cd[0,0], cd[1,0], 0, 0)
        // cdCol1 at offset 176: (cd[0,1], cd[1,1], 0, 0)
        var cd00 = cdMatrix.Length > 0 ? cdMatrix[0] : 0f;
        var cd10 = cdMatrix.Length > 1 ? cdMatrix[1] : 0f;
        var cd01 = cdMatrix.Length > 2 ? cdMatrix[2] : 0f;
        var cd11 = cdMatrix.Length > 3 ? cdMatrix[3] : 0f;

        WriteFloat(p, 160, cd00);
        WriteFloat(p, 164, cd10);
        WriteFloat(p, 168, 0f);
        WriteFloat(p, 172, 0f);

        WriteFloat(p, 176, cd01);
        WriteFloat(p, 180, cd11);
        WriteFloat(p, 184, 0f);
        WriteFloat(p, 188, 0f);

        // whiteBalance (vec4 at offset 192)
        WriteFloat(p, 192, whiteBalance.R);
        WriteFloat(p, 196, whiteBalance.G);
        WriteFloat(p, 200, whiteBalance.B);
        // w: the background reduce's sky level (StretchUniforms.BackgroundSky), 1 = off.
        WriteFloat(p, 204, backgroundSky);

        // bgNeutralization (vec4 at offset 208)
        WriteFloat(p, 208, bgNeutralization.R);
        WriteFloat(p, 212, bgNeutralization.G);
        WriteFloat(p, 216, bgNeutralization.B);
        // w: whether a palette for two lines is laid on (StretchUniforms.Palette); its numbers stand with the lines below.
        WriteFloat(p, 220, palette is null ? 0f : 1f);

        // curveData[9] = 33 knots packed into 9 std140 vec4 slots. Trailing 3 floats stay
        // zero (UBO is zero-initialized in CreateMappedBuffer) and are never read by the shader.
        for (var i = 0; i < 33 && i < curveData.Length; i++)
        {
            WriteFloat(p, 224 + i * 4, curveData[i]);
        }

        // lumaWeights (vec4 at offset 368). Caller passes the (R,G,B) triple from
        // StretchUniforms.LumaWeights; default = (0,0,0) flags the shader to use
        // a tuple shipped by callers that haven't migrated yet -- treat as Rec.709.
        var (lwR, lwG, lwB) = (lumaWeights.R != 0f || lumaWeights.G != 0f || lumaWeights.B != 0f)
            ? lumaWeights
            : LumaWeighting.Rec709.Weights;
        WriteFloat(p, 368, lwR);
        WriteFloat(p, 372, lwG);
        WriteFloat(p, 376, lwB);
        // lumaWeights.w: the star split's method (StarStretchMethod: 0 the arcsinh, 1 SETI's Star Stretch).
        WriteFloat(p, 380, (float)starMethod);

        // lumaStretch (vec4 at offset 384) -- scalar Luma MTF params (shadow, midtones, rescale).
        // Producer leaves at zero when Mode is not Luma; the shader only reads these in the
        // Luma branch so the zeros are inert outside it.
        WriteFloat(p, 384, lumaStretch.Shadow);
        WriteFloat(p, 388, lumaStretch.Midtones);
        WriteFloat(p, 392, lumaStretch.Rescale);
        // w: the star split's star saturation (ScreenedStars), beside its beta in finishParams.zw.
        WriteFloat(p, 396, starSaturation);

        // stretchBlend (vec4 at offset 400) -- (lumaBlend, normalizeScale, debayerMode, texelsPerPixel).
        // debayerMode (z) selects the in-shader Bayer demosaic for the RawBayer path: 1 = MHC, 2 = raw
        // mosaic, 3 = mono, 4 = VNG, 5 = MHC held, else bilinear. Written by ImageRendererBase.GpuDebayerMode.
        // texelsPerPixel (w) is how many mosaic texels one screen pixel covers; above 1 the shader
        // demosaics at the screen's resolution rather than sampling one demosaic per pixel, which
        // below 100% aliases the CFA-period noise texture into a lattice (image.frag debayerForZoom).
        WriteFloat(p, 400, lumaBlend);
        WriteFloat(p, 404, normalizeScale);
        WriteFloat(p, 408, debayerMode);
        WriteFloat(p, 412, texelsPerPixel);

        // gridColor (vec4 at offset 416) -- the RA/Dec grid's line colour and its alpha.
        // <b>Not a parameter, deliberately.</b> An EQ grid is the same grid whether this shader draws
        // it per-pixel from the frame's own WCS or the sky map draws it spherically behind the frame,
        // and the two used to be separate literals that looked nothing alike at the handover. Writing
        // SkyMapColors.GridLine here unconditionally means there is ONE definition and no
        // caller can forget to pass it. It moves with the theme, and so does the comparison below that a
        // cached picture is kept by.
        var gridLine = SkyMapColors.Current.GridLine;
        WriteFloat(p, 416, gridLine.RedF);
        WriteFloat(p, 420, gridLine.GreenF);
        WriteFloat(p, 424, gridLine.BlueF);
        WriteFloat(p, 428, gridLine.AlphaF);

        // finishParams (vec4 at offset 432) -- the masked finish's contrast and saturation (StretchUniforms.FinishContrast /
        // FinishSaturation), applied after the soft clip; its mask's background is curvesMidpoint at offset 16.
        WriteFloat(p, 432, finishContrast);
        WriteFloat(p, 436, finishSaturation);
        // The star split's curve parameter (0 = no split): the asinh's beta, with one over asinh(beta) so the shader takes no
        // asinh of a constant per pixel (ScreenedStars, Image.AsinhLumaScale), or the Star Stretch's 3^amount.
        WriteFloat(p, 440, starBeta);
        WriteFloat(p, 444, starBeta > 0f && starMethod is StarStretchMethod.Arcsinh ? 1f / MathF.Asinh(starBeta) : 0f);

        // A palette's look (vec4s at offsets 448 to 496): what takes the lines apart, with the oxygen curve's midtones in the first's w and how much of
        // the hydrogen the palette puts into green and blue in the next two's, and the oxygen's skies and gentle starts (StretchUniforms.Lines,
        // StretchUniforms.Oxygen, LinePalette.Mix).
        var mix = palette?.Mix ?? default;
        WriteColours(p, 448, lines.Own, oxygen.Midtones);
        WriteColours(p, 464, lines.Other, mix.Green);
        WriteColours(p, 480, lines.Rest, mix.Blue);
        WriteColours(p, 496, (oxygen.Sky.G, oxygen.Sky.B, oxygen.Gently.G), oxygen.Gently.B);

        // dust (vec4 at offset 512): what the depth of a dark structure is multiplied by (StretchUniforms.DustStrength), 0 where none is made darker.
        WriteColours(p, 512, (dustStrength, 0f, 0f), 0f);

        // Every 4-byte slot from 0 to StretchUboSize is written on every call, so comparing the whole
        // range against the previous contents is exact: there is no padding hole left holding stale or
        // uninitialised bytes. The read comes back from mapped host-visible memory, which is slower
        // than normal RAM, but it is 528 bytes -- nine cache lines -- once per draw. Staging the
        // writes through a CPU-side array and copying in would avoid the read entirely; it would also
        // mean rewriting every WriteFloat above, for a cost nothing can measure.
        var written = new ReadOnlySpan<byte>(p, StretchUboSize);
        var shadow = _stretchUboShadow[slot] ??= new byte[StretchUboSize];
        _stretchUboChanged[slot] = !_stretchUboEverWritten[slot] || !written.SequenceEqual(shadow);
        if (_stretchUboChanged[slot])
        {
            written.CopyTo(shadow);
            _stretchUboEverWritten[slot] = true;
        }
    }

    private static unsafe void WriteColours(byte* p, int offset, (float R, float G, float B) colours, float w)
    {
        WriteFloat(p, offset, colours.R);
        WriteFloat(p, offset + 4, colours.G);
        WriteFloat(p, offset + 8, colours.B);
        WriteFloat(p, offset + 12, w);
    }

    /// <summary>
    /// Whether the most recent <see cref="UpdateStretchUBO"/> for <paramref name="slot"/> wrote
    /// different bytes than the call before it.
    /// </summary>
    /// <remarks>
    /// <para>The UBO is the shader's COMPLETE input, so this answers "would that draw produce the same
    /// pixels as last time?" exactly, and by construction rather than by a maintained list of the state
    /// that happens to matter. That distinction is the whole reason it exists: a cached image layer is
    /// only safe to reuse on the strength of an answer that cannot be wrong, and a hand-enumerated key
    /// goes stale the moment a uniform is added -- with the failure mode being a stale picture on screen
    /// and nothing in the diff to point at.</para>
    /// <para>The first write to a slot always reports changed, so an all-zero UBO can never be mistaken
    /// for an untouched shadow. An out-of-range slot reports changed too: the fail-safe answer is always
    /// "do not reuse".</para>
    /// <para>It says nothing about the TEXTURES, which are the shader's other input. A caller reusing a
    /// rendition owes its own check that no channel was re-uploaded since.</para>
    /// </remarks>
    public bool StretchUboChanged(int slot = UboSlotPrimary)
        => (uint)slot >= StretchUboSlots || _stretchUboChanged[slot];

    /// <summary>
    /// Writes histogram parameters into the persistently-mapped histogram UBO. A picture of one channel has the colour of its curve in the first of
    /// <paramref name="curves"/>.
    /// </summary>
    public void UpdateHistogramUBO(
        VkCommandBuffer cmd,
        int channelCount, float logPeak, float linearPeak, bool logScale, in ViewerTheme.ChannelColors curves)
    {
        var p = _histogramUboMapped;
        WriteInt(p, 0, channelCount);
        WriteFloat(p, 4, logPeak);
        WriteFloat(p, 8, linearPeak);
        WriteInt(p, 12, logScale ? 1 : 0);
        WriteCurve(p, 16, curves.Red);
        WriteCurve(p, 32, curves.Green);
        WriteCurve(p, 48, curves.Blue);

        void WriteCurve(byte* at, int offset, RGBAColor32 color)
        {
            WriteFloat(at, offset, color.RedF);
            WriteFloat(at, offset + 4, color.GreenF);
            WriteFloat(at, offset + 8, color.BlueF);
            WriteFloat(at, offset + 12, 1f);
        }
    }

    /// <summary>
    /// Records the image quad draw into <paramref name="cmd"/>.
    /// Binds the image pipeline, descriptor sets, push constants, quad vertices, and calls vkCmdDraw.
    /// </summary>
    /// <param name="uboSlot">Which stretch-UBO slot supplies the display parameters:
    /// <see cref="UboSlotPrimary"/> for the live rendition, <see cref="UboSlotComparison"/> for the
    /// before/after split's comparison rendition.</param>
    /// <param name="sampleBeforeChannels">Sample the retained pre-enhance textures instead of the live
    /// ones. Ignored (falls back to the live textures) when nothing is retained, so a caller can never
    /// bind a set whose views were freed underneath it.</param>
    /// <param name="dust">The map that the picture's dust lanes are made darker by, where they are (<see cref="HoldsDust"/>).</param>
    /// <remarks>
    /// This method does NOT touch the scissor. The split's two halves are clipped by the caller through
    /// DIR.Lib's clip stack, which owns the intersect-with-parent rule and the restore -- a scissor set
    /// here would REPLACE the enclosing clip rather than narrow it, and nothing would put it back.
    /// </remarks>
    public void RecordImageDraw(
        VkCommandBuffer cmd,
        VulkanContext ctx,
        float left, float top, float right, float bottom,
        float projW, float projH,
        int uboSlot = UboSlotPrimary,
        bool sampleBeforeChannels = false,
        DustMap? dust = null)
    {
        if ((uint)uboSlot >= StretchUboSlots)
            throw new ArgumentOutOfRangeException(nameof(uboSlot));

        var api = ctx.DeviceApi;

        // Names this draw in the renderer's slow-GPU-frame log; see VkSkyMapPipeline.Draw.
        ctx.BeginGpuSection("fits.image");
        api.vkCmdBindPipeline(cmd, VkPipelineBindPoint.Graphics, _imagePipeline);

        // Bind set 0 (UBO) and set 1 (samplers). The sampler set is THIS frame's slot's copy, brought
        // up to date first if a view changed since that slot last drew; see the sampler-set fields.
        var uboSet = uboSlot switch
        {
            UboSlotComparison => _imageUboSetComparison,
            UboSlotPaneGrid => _imageUboSetPaneGrid,
            _ => _imageUboSet,
        };
        var frameSlot = ctx.CurrentFrame;
        var samplerSet = sampleBeforeChannels && HasBeforeChannels
            ? EnsureSamplerSet(frameSlot, _beforeSamplerSets, _beforeSamplerSetStamp, _beforeViews)
            : EnsureSamplerSet(frameSlot, _imageSamplerSets, _imageSamplerSetStamp, _channelViews);
        api.vkCmdBindDescriptorSets(cmd, VkPipelineBindPoint.Graphics, _pipelineLayout,
            0, 1, &uboSet, 0, null);
        api.vkCmdBindDescriptorSets(cmd, VkPipelineBindPoint.Graphics, _pipelineLayout,
            1, 1, &samplerSet, 0, null);
        var starSet = EnsureStarSamplerSet(frameSlot);
        api.vkCmdBindDescriptorSets(cmd, VkPipelineBindPoint.Graphics, _pipelineLayout,
            2, 1, &starSet, 0, null);
        var dustSet = EnsureDustSamplerSet(frameSlot, dust);
        api.vkCmdBindDescriptorSets(cmd, VkPipelineBindPoint.Graphics, _pipelineLayout,
            3, 1, &dustSet, 0, null);

        PushProjectionAndDraw(cmd, ctx, left, top, right, bottom, projW, projH);
        ctx.EndGpuSection();
    }

    /// <summary>
    /// Records the histogram quad draw into <paramref name="cmd"/>.
    /// </summary>
    public void RecordHistogramDraw(
        VkCommandBuffer cmd,
        VulkanContext ctx,
        float left, float top, float right, float bottom,
        float projW, float projH)
    {
        var api = ctx.DeviceApi;

        ctx.BeginGpuSection("fits.histogram");
        api.vkCmdBindPipeline(cmd, VkPipelineBindPoint.Graphics, _histogramPipeline);

        var uboSet = _histogramUboSet;
        var samplerSet = _histogramSamplerSet;
        api.vkCmdBindDescriptorSets(cmd, VkPipelineBindPoint.Graphics, _pipelineLayout,
            0, 1, &uboSet, 0, null);
        api.vkCmdBindDescriptorSets(cmd, VkPipelineBindPoint.Graphics, _pipelineLayout,
            1, 1, &samplerSet, 0, null);

        PushProjectionAndDraw(cmd, ctx, left, top, right, bottom, projW, projH);
        ctx.EndGpuSection();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        var api = _ctx.DeviceApi;

        // Bounded, and skipped when the GPU is known wedged or a recovery was abandoned. An unbounded
        // vkDeviceWaitIdle could hang Dispose, and the stuck flag alone did not cover the abandoned case:
        // recovery clears it before the rebuild in which the driver is observed to block, so a leaked
        // recovery thread may still be inside the driver when this runs, which also breaks the queue's
        // external synchronization. The frame fences are all that can be pending: uploads are one-shots
        // that wait for themselves.
        if (!_ctx.IsAbandoned)
        {
            _ctx.TryWaitAllFramesIdle("FITS pipeline dispose");
        }

        // Pipelines
        if (_imagePipeline != VkPipeline.Null)
            api.vkDestroyPipeline(_imagePipeline);
        if (_histogramPipeline != VkPipeline.Null)
            api.vkDestroyPipeline(_histogramPipeline);

        // Pipeline layout
        if (_pipelineLayout != VkPipelineLayout.Null)
            api.vkDestroyPipelineLayout(_pipelineLayout);

        // Descriptor set layouts
        if (_uboSetLayout != VkDescriptorSetLayout.Null)
            api.vkDestroyDescriptorSetLayout(_uboSetLayout);
        if (_samplerSetLayout != VkDescriptorSetLayout.Null)
            api.vkDestroyDescriptorSetLayout(_samplerSetLayout);

        // Descriptor pool
        if (_descriptorPool != VkDescriptorPool.Null)
            api.vkDestroyDescriptorPool(_descriptorPool);

        // Sampler
        if (_linearSampler != VkSampler.Null)
            api.vkDestroySampler(_linearSampler);

        // Channel textures (incl. any retained before set)
        ReleaseBeforeChannels();
        for (var i = 0; i < ChannelCount; i++)
        {
            DestroyChannelTexture(i);
            DestroyHistogramTexture(i);
            DestroyStarTexture(i);
        }
        KeepDust(shown: null, compared: null);
        _ctx.DeferDestroy(view: _fallbackView, image: _fallbackImage, memory: _fallbackMemory);

        // UBO buffers
        if (_stretchUboBuffer != VkBuffer.Null)
        {
            api.vkUnmapMemory(_stretchUboMemory);
            api.vkDestroyBuffer(_stretchUboBuffer);
            api.vkFreeMemory(_stretchUboMemory);
        }
        if (_histogramUboBuffer != VkBuffer.Null)
        {
            api.vkUnmapMemory(_histogramUboMemory);
            api.vkDestroyBuffer(_histogramUboBuffer);
            api.vkFreeMemory(_histogramUboMemory);
        }

        // Staging buffer
        if (_stagingBuffer != VkBuffer.Null)
        {
            api.vkDestroyBuffer(_stagingBuffer);
            api.vkFreeMemory(_stagingMemory);
        }
    }

    // ------------------------------------------------------------------ Private helpers

    private void CreateDescriptorSetLayouts()
    {
        var api = _ctx.DeviceApi;

        // Set 0: single UBO binding (vertex + fragment)
        VkDescriptorSetLayoutBinding uboBinding = new()
        {
            binding = 0,
            descriptorType = VkDescriptorType.UniformBuffer,
            descriptorCount = 1,
            stageFlags = VkShaderStageFlags.Vertex | VkShaderStageFlags.Fragment
        };
        VkDescriptorSetLayoutCreateInfo uboLayoutCI = new()
        {
            bindingCount = 1,
            pBindings = &uboBinding
        };
        api.vkCreateDescriptorSetLayout(&uboLayoutCI, null, out _uboSetLayout).CheckResult();

        // Set 1: 3x combined image sampler bindings (fragment only)
        var samplerBindings = stackalloc VkDescriptorSetLayoutBinding[ChannelCount];
        for (uint i = 0; i < ChannelCount; i++)
        {
            samplerBindings[i] = new VkDescriptorSetLayoutBinding
            {
                binding = i,
                descriptorType = VkDescriptorType.CombinedImageSampler,
                descriptorCount = 1,
                stageFlags = VkShaderStageFlags.Fragment
            };
        }
        VkDescriptorSetLayoutCreateInfo samplerLayoutCI = new()
        {
            bindingCount = ChannelCount,
            pBindings = samplerBindings
        };
        api.vkCreateDescriptorSetLayout(&samplerLayoutCI, null, out _samplerSetLayout).CheckResult();
    }

    private void CreateDescriptorPool()
    {
        var api = _ctx.DeviceApi;

        // 3 UBO descriptors (image slot 0 + image slot 1 + histogram) + sampler descriptors for the
        // image, before-image, star and dust sets (the last for each half), one of each PER FRAME IN FLIGHT, plus the histogram set.
        const int SamplerSets = ((3 + Halves) * VulkanContext.MaxFramesInFlight) + 1;
        var poolSizes = stackalloc VkDescriptorPoolSize[2];
        poolSizes[0] = new VkDescriptorPoolSize
        {
            type = VkDescriptorType.UniformBuffer,
            descriptorCount = 4
        };
        poolSizes[1] = new VkDescriptorPoolSize
        {
            type = VkDescriptorType.CombinedImageSampler,
            descriptorCount = SamplerSets * ChannelCount
        };

        VkDescriptorPoolCreateInfo dpCI = new()
        {
            maxSets = 4 + SamplerSets,
            poolSizeCount = 2,
            pPoolSizes = poolSizes
        };
        api.vkCreateDescriptorPool(&dpCI, null, out _descriptorPool).CheckResult();
    }

    private void AllocateDescriptorSets()
    {
        var api = _ctx.DeviceApi;

        // Allocate every set at once: the four UBO sets, the histogram sampler set, then one image
        // sampler set and one before-image sampler set per frame in flight.
        const int Frames = VulkanContext.MaxFramesInFlight;
        const int SetCount = 5 + ((3 + Halves) * Frames);
        var layouts = stackalloc VkDescriptorSetLayout[SetCount];
        layouts[0] = _uboSetLayout;       // image UBO, slot 0 (live)
        layouts[1] = _uboSetLayout;       // image UBO, slot 1 (comparison)
        layouts[2] = _uboSetLayout;       // image UBO, slot 2 (pane-wide grid)
        layouts[3] = _uboSetLayout;       // histogram UBO
        layouts[4] = _samplerSetLayout;   // histogram samplers
        for (var i = 5; i < SetCount; i++)
        {
            layouts[i] = _samplerSetLayout;   // image samplers x Frames, before-image samplers x Frames, star samplers x Frames, dust samplers x Halves x Frames
        }

        var sets = stackalloc VkDescriptorSet[SetCount];
        VkDescriptorSetAllocateInfo dsAI = new()
        {
            descriptorPool = _descriptorPool,
            descriptorSetCount = SetCount,
            pSetLayouts = layouts
        };
        api.vkAllocateDescriptorSets(&dsAI, sets).CheckResult();

        _imageUboSet = sets[0];
        _imageUboSetComparison = sets[1];
        _imageUboSetPaneGrid = sets[2];
        _histogramUboSet = sets[3];
        _histogramSamplerSet = sets[4];
        for (var f = 0; f < Frames; f++)
        {
            _imageSamplerSets[f] = sets[5 + f];
            _beforeSamplerSets[f] = sets[5 + Frames + f];
            _starSamplerSets[f] = sets[5 + (2 * Frames) + f];
            for (var half = 0; half < Halves; half++)
            {
                _dustSamplerSets[half][f] = sets[5 + ((3 + half) * Frames) + f];
            }
        }
    }

    private void CreatePipelineLayout()
    {
        var api = _ctx.DeviceApi;

        // Push constant: mat4 (64 bytes), vertex stage only
        VkPushConstantRange pushRange = new()
        {
            stageFlags = VkShaderStageFlags.Vertex,
            offset = 0,
            size = 64
        };

        // Set 2 is the star split's stars plate and set 3 the map of the dark structures, in the same three-sampler layout as set 1. Four sets are what
        // every Vulkan device can bind (maxBoundDescriptorSets), and none more.
        var setLayouts = stackalloc VkDescriptorSetLayout[4];
        setLayouts[0] = _uboSetLayout;
        setLayouts[1] = _samplerSetLayout;
        setLayouts[2] = _samplerSetLayout;
        setLayouts[3] = _samplerSetLayout;

        VkPipelineLayoutCreateInfo plCI = new()
        {
            setLayoutCount = 4,
            pSetLayouts = setLayouts,
            pushConstantRangeCount = 1,
            pPushConstantRanges = &pushRange
        };
        api.vkCreatePipelineLayout(&plCI, null, out _pipelineLayout).CheckResult();
    }

    private void CreateSampler()
    {
        // R32_SFLOAT is NOT mandatorily filterable per the Vulkan spec -- the
        // `SAMPLED_IMAGE_FILTER_LINEAR_BIT` feature flag is optional for 32-bit float
        // formats. Hardware desktop GPUs (NVIDIA/AMD/Intel) advertise it; Mesa lavapipe
        // (software rasterizer, used in CI without a GPU) does not. Sampling with a
        // linear filter on a format that doesn't support it is undefined behavior, and on
        // lavapipe the sampler silently returns 0 -- which surfaces as a fully-black
        // viewer instead of a stretched FITS image. Query and adapt at sampler creation
        // time.
        _ctx.InstanceApi.vkGetPhysicalDeviceFormatProperties(
            _ctx.PhysicalDevice, VkFormat.R32Sfloat, out var floatProps);
        var linearSupported = (floatProps.optimalTilingFeatures
            & VkFormatFeatureFlags.SampledImageFilterLinear) != 0;
        // Exposed via the public property below so tests can verify which branch was taken.
        _r32SfloatOptimalTilingFeatures = floatProps.optimalTilingFeatures;
        _r32SfloatLinearFilterSupported = linearSupported;
        var minFilter = linearSupported ? VkFilter.Linear : VkFilter.Nearest;
        var mipmapMode = linearSupported ? VkSamplerMipmapMode.Linear : VkSamplerMipmapMode.Nearest;

        VkSamplerCreateInfo samplerCI = new()
        {
            magFilter = VkFilter.Nearest,
            minFilter = minFilter,
            addressModeU = VkSamplerAddressMode.ClampToEdge,
            addressModeV = VkSamplerAddressMode.ClampToEdge,
            addressModeW = VkSamplerAddressMode.ClampToEdge,
            mipmapMode = mipmapMode,
            maxLod = 1.0f
        };
        _ctx.DeviceApi.vkCreateSampler(&samplerCI, null, out _linearSampler).CheckResult();
    }

    private void CreateUboBuffers()
    {
        // A descriptor addresses a slot by byte offset, and Vulkan requires that offset to be a
        // multiple of minUniformBufferOffsetAlignment (256 on plenty of real hardware), so the slot
        // stride is the UBO size rounded UP to that -- never StretchUboSize itself.
        _ctx.InstanceApi.vkGetPhysicalDeviceProperties(_ctx.PhysicalDevice, out var deviceProps);
        var alignment = (int)Math.Max(1UL, deviceProps.limits.minUniformBufferOffsetAlignment);
        _stretchUboSlotStride = (StretchUboSize + alignment - 1) / alignment * alignment;

        CreateMappedBuffer(_stretchUboSlotStride * StretchUboSlots,
            out _stretchUboBuffer, out _stretchUboMemory, out _stretchUboMapped);
        CreateMappedBuffer(HistogramUboSize, out _histogramUboBuffer, out _histogramUboMemory, out _histogramUboMapped);

        // Write initial UBO descriptors. The two image sets differ ONLY in which slot of the same
        // buffer they address; `range` stays StretchUboSize because that is what the shader declares.
        BindUboDescriptor(_imageUboSet, _stretchUboBuffer, StretchUboSize,
            offset: UboSlotPrimary * _stretchUboSlotStride);
        BindUboDescriptor(_imageUboSetComparison, _stretchUboBuffer, StretchUboSize,
            offset: UboSlotComparison * _stretchUboSlotStride);
        BindUboDescriptor(_imageUboSetPaneGrid, _stretchUboBuffer, StretchUboSize,
            offset: UboSlotPaneGrid * _stretchUboSlotStride);
        BindUboDescriptor(_histogramUboSet, _histogramUboBuffer, HistogramUboSize);
    }

    private void CreateMappedBuffer(int size, out VkBuffer buffer, out VkDeviceMemory memory, out byte* mapped)
    {
        var api = _ctx.DeviceApi;
        var usize = (ulong)size;

        VkBufferCreateInfo bufCI = new()
        {
            size = usize,
            usage = VkBufferUsageFlags.UniformBuffer,
            sharingMode = VkSharingMode.Exclusive
        };
        api.vkCreateBuffer(&bufCI, null, out buffer).CheckResult();

        api.vkGetBufferMemoryRequirements(buffer, out var memReqs);
        VkMemoryAllocateInfo allocInfo = new()
        {
            allocationSize = memReqs.size,
            memoryTypeIndex = _ctx.FindMemoryType(memReqs.memoryTypeBits,
                VkMemoryPropertyFlags.HostVisible | VkMemoryPropertyFlags.HostCoherent)
        };
        api.vkAllocateMemory(&allocInfo, null, out memory).CheckResult();
        api.vkBindBufferMemory(buffer, memory, 0);

        void* ptr;
        api.vkMapMemory(memory, 0, usize, 0, &ptr);
        mapped = (byte*)ptr;

        // Zero-initialise
        new Span<byte>(ptr, size).Clear();
    }

    private void BindUboDescriptor(VkDescriptorSet set, VkBuffer buffer, int size, int offset = 0)
    {
        var api = _ctx.DeviceApi;
        VkDescriptorBufferInfo bufInfo = new()
        {
            buffer = buffer,
            offset = (ulong)offset,
            range = (ulong)size
        };
        VkWriteDescriptorSet write = new()
        {
            dstSet = set,
            dstBinding = 0,
            dstArrayElement = 0,
            descriptorType = VkDescriptorType.UniformBuffer,
            descriptorCount = 1,
            pBufferInfo = &bufInfo
        };
        api.vkUpdateDescriptorSets(1, &write, 0, null);
    }

    private void CreatePlaceholderTextures()
    {
        // Create 1×1 placeholder images so descriptor sets are always valid
        var placeholder = new float[] { 0f };
        var byteSize = (ulong)(placeholder.Length * sizeof(float));
        EnsureStagingBuffer(byteSize);
        CopyToStaging(placeholder.AsSpan(), byteSize);

        // The fallback first, built through slot 0 and then moved out of it, so it is made exactly as a
        // channel placeholder is. Slot 0 then gets its own placeholder below.
        CreateChannelTexture(0, 1, 1, VkFormat.R32Sfloat);
        UploadToImage(_channelImages[0], 1, 1, byteSize, VkFormat.R32Sfloat);
        (_fallbackImage, _fallbackMemory, _fallbackView) = (_channelImages[0], _channelMemories[0], _channelViews[0]);
        _channelImages[0] = VkImage.Null;
        _channelMemories[0] = VkDeviceMemory.Null;
        _channelViews[0] = VkImageView.Null;

        for (var i = 0; i < ChannelCount; i++)
        {
            CreateChannelTexture(i, 1, 1, VkFormat.R32Sfloat);
            UploadToImage(_channelImages[i], 1, 1, byteSize, VkFormat.R32Sfloat);
            _channelWidth[i] = 1;
            _channelHeight[i] = 1;
        }
        // Every sampler set is written from the current views at its first bind (the slots start behind
        // the stamp), so a set can never be bound holding a destroyed or absent view.
        SamplerViewsChanged();

        // The histogram placeholders are FULL-WIDTH (HistogramBins x 1), unlike the 1x1 channel
        // placeholders above, so they need their own staging of HistogramBins zero floats -- staged
        // once, uploaded three times (UploadToImage is synchronous, so the reuse is safe). Reusing
        // the 1-float staging recorded a 2048-byte copy against a 4-byte buffer on every startup: a
        // GPU read 2044 bytes past the end of the allocation, once per channel
        // (VUID-vkCmdCopyBufferToImage-pRegions-00171), which a desktop driver absorbs silently and
        // a mobile part is entitled to fault on.
        var histPlaceholder = new float[HistogramBins];
        var histByteSize = (ulong)(histPlaceholder.Length * sizeof(float));
        EnsureStagingBuffer(histByteSize);
        CopyToStaging(histPlaceholder.AsSpan(), histByteSize);

        for (var i = 0; i < ChannelCount; i++)
        {
            CreateHistogramTexture(i);
            UploadToImage(_histImages[i], HistogramBins, 1, histByteSize, VkFormat.R32Sfloat);
            BindChannelSampler(i, _histViews[i], _histogramSamplerSet);
        }
    }

    private void CreateChannelTexture(int channel, int width, int height, VkFormat format)
    {
        CreateSampledTexture(width, height, format, out _channelImages[channel], out _channelMemories[channel],
            out _channelViews[channel], out _channelBytes[channel]);
        _channelFormats[channel] = format;
    }

    /// <summary>
    /// One 2D texture the fragment shader samples, in <see cref="VkImageLayout.ShaderReadOnlyOptimal"/>: ONE definition for
    /// the channel textures and the star-split textures (<see cref="UploadStarTexture"/>).
    /// </summary>
    private void CreateSampledTexture(int width, int height, VkFormat format,
        out VkImage image, out VkDeviceMemory memory, out VkImageView view, out long bytes)
    {
        var api = _ctx.DeviceApi;

        VkImageCreateInfo imageCI = new()
        {
            imageType = VkImageType.Image2D,
            format = format,
            extent = new VkExtent3D((uint)width, (uint)height, 1),
            mipLevels = 1,
            arrayLayers = 1,
            samples = VkSampleCountFlags.Count1,
            tiling = VkImageTiling.Optimal,
            // TransferDst -- needed for vkCmdCopyBufferToImage uploads.
            // Sampled     -- needed for the fragment shader to read the channel.
            // TransferSrc -- needed for ReadbackChannelFirstFloats (test diagnostic) AND for
            //                lavapipe to honour the ShaderReadOnlyOptimal -> TransferSrcOptimal
            //                barrier without leaving the image contents undefined. Without
            //                it, validation flags VUID-VkImageMemoryBarrier-oldLayout-01212
            //                and lavapipe returns 0 from subsequent shader samples.
            usage = VkImageUsageFlags.TransferDst | VkImageUsageFlags.TransferSrc | VkImageUsageFlags.Sampled,
            sharingMode = VkSharingMode.Exclusive,
            initialLayout = VkImageLayout.Undefined
        };
        api.vkCreateImage(&imageCI, null, out image).CheckResult();

        api.vkGetImageMemoryRequirements(image, out var memReqs);
        bytes = (long)memReqs.size;
        VkMemoryAllocateInfo allocInfo = new()
        {
            allocationSize = memReqs.size,
            memoryTypeIndex = _ctx.FindMemoryType(memReqs.memoryTypeBits, VkMemoryPropertyFlags.DeviceLocal)
        };
        api.vkAllocateMemory(&allocInfo, null, out memory).CheckResult();
        api.vkBindImageMemory(image, memory, 0);

        var created = image;
        _ctx.ExecuteOneShot(cmd =>
            TransitionImageLayout(cmd, created,
                VkImageLayout.Undefined, VkImageLayout.ShaderReadOnlyOptimal));

        var viewCI = new VkImageViewCreateInfo(
            image, VkImageViewType.Image2D, format,
            VkComponentMapping.Rgba,
            new VkImageSubresourceRange(VkImageAspectFlags.Color, 0, 1, 0, 1));
        api.vkCreateImageView(&viewCI, null, out view).CheckResult();
    }

    private void CreateHistogramTexture(int channel)
    {
        var api = _ctx.DeviceApi;

        VkImageCreateInfo imageCI = new()
        {
            imageType = VkImageType.Image2D,
            format = VkFormat.R32Sfloat,
            extent = new VkExtent3D(HistogramBins, 1, 1),
            mipLevels = 1,
            arrayLayers = 1,
            samples = VkSampleCountFlags.Count1,
            tiling = VkImageTiling.Optimal,
            usage = VkImageUsageFlags.TransferDst | VkImageUsageFlags.Sampled,
            sharingMode = VkSharingMode.Exclusive,
            initialLayout = VkImageLayout.Undefined
        };
        api.vkCreateImage(&imageCI, null, out _histImages[channel]).CheckResult();

        api.vkGetImageMemoryRequirements(_histImages[channel], out var memReqs);
        VkMemoryAllocateInfo allocInfo = new()
        {
            allocationSize = memReqs.size,
            memoryTypeIndex = _ctx.FindMemoryType(memReqs.memoryTypeBits, VkMemoryPropertyFlags.DeviceLocal)
        };
        api.vkAllocateMemory(&allocInfo, null, out _histMemories[channel]).CheckResult();
        api.vkBindImageMemory(_histImages[channel], _histMemories[channel], 0);

        _ctx.ExecuteOneShot(cmd =>
            TransitionImageLayout(cmd, _histImages[channel],
                VkImageLayout.Undefined, VkImageLayout.ShaderReadOnlyOptimal));

        var viewCI = new VkImageViewCreateInfo(
            _histImages[channel], VkImageViewType.Image2D, VkFormat.R32Sfloat,
            VkComponentMapping.Rgba,
            new VkImageSubresourceRange(VkImageAspectFlags.Color, 0, 1, 0, 1));
        api.vkCreateImageView(&viewCI, null, out _histViews[channel]).CheckResult();
    }

    /// <summary>
    /// Releases a channel's view, image and memory through the context's deferred destruction, because
    /// every caller destroys an image a frame in flight, or the frame being recorded, may be sampling.
    /// </summary>
    /// <remarks>
    /// <para><b>Waiting the frame fence is not enough, and assuming it was is how this was missed.</b>
    /// The renderer waits the fence for frame index <c>N % MaxFramesInFlight</c> at BeginFrame, which
    /// retires frame N-2, NOT frame N-1. With two frames in flight there is therefore always one
    /// submitted frame whose descriptor set still references this view when a destroy runs mid-record.
    /// SdlVulkan.Renderer's <c>VkFontAtlas.Grow</c> names the cost on the hardware we ship on -- "the
    /// Adreno X1-85 punishes that by failing the next vkQueueSubmit" -- and a run of rejected submits
    /// is the observed shape of the viewer wedge, so this is not a theoretical hazard.</para>
    /// <para>Every call site qualifies and none is per-frame: the geometry/format recreate in
    /// <see cref="UploadStagedChannel"/> (a new document, a channel toggle, stepping to a frame of a
    /// different size), <see cref="ReleaseChannelTexturesFrom"/>, and teardown. So the drain never
    /// lands on the steady-state path, and once the first destroy of a batch has idled the queue the
    /// rest cost nothing until something new is submitted.</para>
    /// <para>Skipped when there is nothing allocated, so a placeholder slot pays no wait.</para>
    /// <para>The drain is <see cref="VulkanContext.TryWaitAllFramesIdle"/>: capped, and it skips a GPU the
    /// renderer already knows is stuck, so a destroy coinciding with a wedged device cannot hard-freeze
    /// the render thread the way the unbounded <c>vkDeviceWaitIdle</c> it replaced could -- and it logs,
    /// under the label passed here, which of the two it did. Every call site is reached from
    /// <c>OnRender</c>, i.e. MID-RECORD (the event loop is BeginFrame, OnRender, EndFrame), and the
    /// renderer resets the current index's fence only inside EndFrame's submit, so at this point that
    /// fence is still signalled from the frame BeginFrame retired and the all-frames form waits exactly
    /// what <see cref="VulkanContext.TryWaitPriorFramesIdle"/> would. It is preferred anyway because it
    /// is the form that stays correct if a caller ever moves BETWEEN frames, where the current index can
    /// still hold a submit from <c>MaxFramesInFlight</c> frames ago and the prior-frames form skips
    /// exactly the fence that matters (SharpAstro/tianwen#197).</para>
    /// <para><b>A timed-out drain still destroys, and that is a decision, not an inherited default.</b>
    /// <c>false</c> means nothing was waited for. The renderer's own callers proceed because they destroy
    /// AND recreate their target, so a timeout degrades to the rebuild they were doing anyway. This
    /// destroy has no rebuild behind it, so proceeding frees an image the GPU may still be reading -- a
    /// low-probability fault on a device that could not signal its fences inside the cap, set against a
    /// guaranteed hang of the render thread. The fault was chosen.</para>
    /// <para><b>Superseded by deferred destruction (SdlVulkan.Renderer 7.28).</b> Everything above
    /// argued about frames already SUBMITTED, and it was right about those. It could not be right
    /// about the frame being RECORDED: a drain retires previous frames, and nothing can retire a
    /// command buffer that has not been submitted, so a destroy mid-record was correct only if nothing
    /// earlier in the same frame had bound the view. The cached-layer pre-pass had, the frame went to
    /// the GPU with a dangling view, and the watchdog took the process (2026-08-27, twice). The context
    /// now takes the handles and destroys them once every frame that could reference them has retired,
    /// with no wait at all, so the stall this method used to cost per document swap is gone too. The
    /// descriptor sets that pointed at the view are per frame in flight and rewritten at draw time,
    /// which is the other half of making the wait unnecessary (see the sampler-set fields).</para>
    /// </remarks>
    private void DestroyChannelTexture(int channel)
    {
        // Here, not at the create that follows: that create can throw, and a set still holding this view
        // after it is freed is a bind of a destroyed view (see _fallbackView).
        SamplerViewsChanged();
        _ctx.DeferDestroy(view: _channelViews[channel], image: _channelImages[channel], memory: _channelMemories[channel]);
        _channelViews[channel] = VkImageView.Null;
        _channelImages[channel] = VkImage.Null;
        _channelMemories[channel] = VkDeviceMemory.Null;
        _channelWidth[channel] = 0;
        _channelHeight[channel] = 0;
        _channelBytes[channel] = 0;
    }

    private void DestroyHistogramTexture(int channel)
    {
        // Only reached from Dispose, after its device wait, but deferred like every other texture so
        // there is one rule for a texture a frame may have sampled.
        _ctx.DeferDestroy(view: _histViews[channel], image: _histImages[channel], memory: _histMemories[channel]);
        _histViews[channel] = VkImageView.Null;
        _histImages[channel] = VkImage.Null;
        _histMemories[channel] = VkDeviceMemory.Null;
    }

    /// <summary>Records that a channel or before view was replaced, so every per-frame sampler set is
    /// rewritten before its next bind. Never writes a set itself: a frame in flight may hold one.</summary>
    private void SamplerViewsChanged() => _samplerViewsStamp++;

    /// <summary>
    /// The sampler set for <paramref name="slot"/>, rewritten from <paramref name="views"/> first if a
    /// view changed since that slot last drew. Legal because the slot's previous frame retired at the
    /// BeginFrame that produced the command buffer being recorded, so no pending frame holds this set.
    /// A view a channel does not have (a vacated before slot) falls back to the live view, and a channel
    /// with no live view either (a create that threw) to <see cref="_fallbackView"/>, so every binding is
    /// rewritten and a set can never hold a null or destroyed one.
    /// </summary>
    private VkDescriptorSet EnsureSamplerSet(int slot, VkDescriptorSet[] sets, int[] stamps, VkImageView[] views)
    {
        var set = sets[slot];
        if (stamps[slot] != _samplerViewsStamp)
        {
            for (var i = 0; i < ChannelCount; i++)
            {
                var view = views[i] != VkImageView.Null ? views[i] : _channelViews[i];
                BindChannelSampler(i, view != VkImageView.Null ? view : _fallbackView, set);
            }
            stamps[slot] = _samplerViewsStamp;
        }
        return set;
    }

    /// <summary>This frame slot's star-split set, rewritten when a view changed: the stars plate, or the placeholder.</summary>
    private VkDescriptorSet EnsureStarSamplerSet(int slot)
    {
        var set = _starSamplerSets[slot];
        if (_starSamplerSetStamp[slot] != _samplerViewsStamp)
        {
            for (var i = 0; i < ChannelCount; i++)
            {
                BindChannelSampler(i, _starViews[i] != VkImageView.Null ? _starViews[i] : _fallbackView, set);
            }
            _starSamplerSetStamp[slot] = _samplerViewsStamp;
        }
        return set;
    }

    /// <summary>This frame slot's set for a draw that goes by <paramref name="map"/>, rewritten when a view changed: that map's texture, or the placeholder for the half that holds none.</summary>
    private VkDescriptorSet EnsureDustSamplerSet(int slot, DustMap? map)
    {
        var half = map is null ? 0 : Math.Max(0, Array.IndexOf(_dustMaps, map));
        var set = _dustSamplerSets[half][slot];
        if (_dustSamplerSetStamps[half][slot] != _samplerViewsStamp)
        {
            for (var i = 0; i < ChannelCount; i++)
            {
                BindChannelSampler(i, i == 0 && _dustViews[half] != VkImageView.Null ? _dustViews[half] : _fallbackView, set);
            }
            _dustSamplerSetStamps[half][slot] = _samplerViewsStamp;
        }
        return set;
    }

    private void BindChannelSampler(int channel, VkImageView view, VkDescriptorSet set)
    {
        var api = _ctx.DeviceApi;
        VkDescriptorImageInfo imageInfo = new()
        {
            imageLayout = VkImageLayout.ShaderReadOnlyOptimal,
            imageView = view,
            sampler = _linearSampler
        };
        VkWriteDescriptorSet write = new()
        {
            dstSet = set,
            dstBinding = (uint)channel,
            dstArrayElement = 0,
            descriptorType = VkDescriptorType.CombinedImageSampler,
            descriptorCount = 1,
            pImageInfo = &imageInfo
        };
        api.vkUpdateDescriptorSets(1, &write, 0, null);
    }

    /// <summary>
    /// The host-visible staging buffer's current size in bytes, 0 when none is allocated. Exposed so a
    /// headless test can assert the trim happened -- a <c>VkBuffer</c> is invisible to the GC, so there
    /// is nothing else to observe it by, which is also why this cost went unnoticed for so long.
    ///
    /// <para>Public rather than internal because this assembly grants no <c>InternalsVisibleTo</c>, and
    /// the neighbouring test-facing members (<see cref="R32SfloatOptimalTilingFeatures"/>,
    /// <see cref="ReadbackChannelFirstFloats"/>) are public for the same reason.</para>
    /// </summary>
    public ulong StagingBufferSize => _stagingSize;

    /// <summary>
    /// Releases the staging buffer, so the high-water mark of one large upload stops following the
    /// process around.
    /// </summary>
    /// <remarks>
    /// <para><see cref="EnsureStagingBuffer"/> is grow-only and was freed ONLY on dispose, so one channel
    /// of a big document pinned that much host-visible memory for the process lifetime: a 13228x9354
    /// document measures 472 MiB, and every small FITS opened afterwards still carried it. Nothing
    /// reported it either -- a Vulkan buffer is not managed memory, so it does not even show as GC
    /// pressure.</para>
    ///
    /// <para><b>This is deliberately NOT done inside <see cref="UploadChannelTexture"/>.</b> That is the
    /// obvious shape and it is wrong: the live preview path uploads a channel PER FRAME, and a colour
    /// sensor's mosaic is one large channel (an ASI2600 frame is ~104 MB), so freeing after every upload
    /// would turn a stable allocation into an alloc/free per frame on the imaging hot path. Only the
    /// caller knows a burst of uploads has ended, which is why this is an explicit trim.</para>
    ///
    /// <para>A size cap ("release anything over 32 MiB") was considered and rejected for the same reason:
    /// it cannot tell a document load from a large live frame, so it would churn exactly the path that
    /// needs the buffer retained.</para>
    ///
    /// <para>Needs no fence: <see cref="UploadToImage"/> is synchronous, so by the time a caller can ask
    /// for this the copy has already completed.</para>
    /// </remarks>
    public void TrimStagingBuffer()
    {
        if (_stagingBuffer == VkBuffer.Null)
        {
            return;
        }

        var api = _ctx.DeviceApi;
        api.vkDestroyBuffer(_stagingBuffer);
        api.vkFreeMemory(_stagingMemory);
        _stagingBuffer = VkBuffer.Null;
        _stagingMemory = VkDeviceMemory.Null;
        _stagingSize = 0;
    }

    private void EnsureStagingBuffer(ulong size)
    {
        if (_stagingBuffer != VkBuffer.Null && _stagingSize >= size)
            return;

        var api = _ctx.DeviceApi;

        if (_stagingBuffer != VkBuffer.Null)
        {
            api.vkDestroyBuffer(_stagingBuffer);
            api.vkFreeMemory(_stagingMemory);
        }

        VkBufferCreateInfo bufCI = new()
        {
            size = size,
            usage = VkBufferUsageFlags.TransferSrc,
            sharingMode = VkSharingMode.Exclusive
        };
        api.vkCreateBuffer(&bufCI, null, out _stagingBuffer).CheckResult();

        api.vkGetBufferMemoryRequirements(_stagingBuffer, out var memReqs);
        VkMemoryAllocateInfo allocInfo = new()
        {
            allocationSize = memReqs.size,
            memoryTypeIndex = _ctx.FindMemoryType(memReqs.memoryTypeBits,
                VkMemoryPropertyFlags.HostVisible | VkMemoryPropertyFlags.HostCoherent)
        };
        api.vkAllocateMemory(&allocInfo, null, out _stagingMemory).CheckResult();
        api.vkBindBufferMemory(_stagingBuffer, _stagingMemory, 0);
        _stagingSize = size;
    }

    private void CopyToStaging(ReadOnlySpan<float> data, ulong byteSize)
    {
        var api = _ctx.DeviceApi;
        void* mapped;
        api.vkMapMemory(_stagingMemory, 0, byteSize, 0, &mapped);
        fixed (float* pSrc = data)
            Buffer.MemoryCopy(pSrc, mapped, (long)byteSize, (long)byteSize);
        api.vkUnmapMemory(_stagingMemory);
    }

    private void CopyToStaging(ReadOnlySpan<byte> data, ulong byteSize)
    {
        var api = _ctx.DeviceApi;
        void* mapped;
        api.vkMapMemory(_stagingMemory, 0, byteSize, 0, &mapped);
        fixed (byte* pSrc = data)
            Buffer.MemoryCopy(pSrc, mapped, (long)byteSize, (long)byteSize);
        api.vkUnmapMemory(_stagingMemory);
    }

    private void UploadToImage(VkImage image, uint width, uint height, ulong byteSize, VkFormat format)
    {
        _ctx.ExecuteOneShot(cmd =>
        {
            TransitionImageLayout(cmd, image,
                VkImageLayout.ShaderReadOnlyOptimal, VkImageLayout.TransferDstOptimal);

            VkBufferImageCopy region = new()
            {
                bufferOffset = 0,
                bufferRowLength = 0,
                bufferImageHeight = 0,
                imageSubresource = new VkImageSubresourceLayers(VkImageAspectFlags.Color, 0, 0, 1),
                imageOffset = new VkOffset3D(0, 0, 0),
                imageExtent = new VkExtent3D(width, height, 1)
            };
            _ctx.DeviceApi.vkCmdCopyBufferToImage(cmd, _stagingBuffer, image,
                VkImageLayout.TransferDstOptimal, 1, &region);

            TransitionImageLayout(cmd, image,
                VkImageLayout.TransferDstOptimal, VkImageLayout.ShaderReadOnlyOptimal);
        });
    }

    private void TransitionImageLayout(VkCommandBuffer cmd, VkImage image,
        VkImageLayout oldLayout, VkImageLayout newLayout)
    {
        VkImageMemoryBarrier barrier = new()
        {
            oldLayout = oldLayout,
            newLayout = newLayout,
            srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
            dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
            image = image,
            subresourceRange = new VkImageSubresourceRange(VkImageAspectFlags.Color, 0, 1, 0, 1)
        };

        VkPipelineStageFlags srcStage, dstStage;

        if (oldLayout == VkImageLayout.Undefined && newLayout == VkImageLayout.TransferDstOptimal)
        {
            barrier.srcAccessMask = 0;
            barrier.dstAccessMask = VkAccessFlags.TransferWrite;
            srcStage = VkPipelineStageFlags.TopOfPipe;
            dstStage = VkPipelineStageFlags.Transfer;
        }
        else if (oldLayout == VkImageLayout.TransferDstOptimal && newLayout == VkImageLayout.ShaderReadOnlyOptimal)
        {
            barrier.srcAccessMask = VkAccessFlags.TransferWrite;
            barrier.dstAccessMask = VkAccessFlags.ShaderRead;
            srcStage = VkPipelineStageFlags.Transfer;
            dstStage = VkPipelineStageFlags.FragmentShader;
        }
        else if (oldLayout == VkImageLayout.ShaderReadOnlyOptimal && newLayout == VkImageLayout.TransferDstOptimal)
        {
            barrier.srcAccessMask = VkAccessFlags.ShaderRead;
            barrier.dstAccessMask = VkAccessFlags.TransferWrite;
            srcStage = VkPipelineStageFlags.FragmentShader;
            dstStage = VkPipelineStageFlags.Transfer;
        }
        else if (oldLayout == VkImageLayout.Undefined && newLayout == VkImageLayout.ShaderReadOnlyOptimal)
        {
            barrier.srcAccessMask = 0;
            barrier.dstAccessMask = VkAccessFlags.ShaderRead;
            srcStage = VkPipelineStageFlags.TopOfPipe;
            dstStage = VkPipelineStageFlags.FragmentShader;
        }
        else if (oldLayout == VkImageLayout.ShaderReadOnlyOptimal && newLayout == VkImageLayout.TransferSrcOptimal)
        {
            barrier.srcAccessMask = VkAccessFlags.ShaderRead;
            barrier.dstAccessMask = VkAccessFlags.TransferRead;
            srcStage = VkPipelineStageFlags.FragmentShader;
            dstStage = VkPipelineStageFlags.Transfer;
        }
        else if (oldLayout == VkImageLayout.TransferSrcOptimal && newLayout == VkImageLayout.ShaderReadOnlyOptimal)
        {
            barrier.srcAccessMask = VkAccessFlags.TransferRead;
            barrier.dstAccessMask = VkAccessFlags.ShaderRead;
            srcStage = VkPipelineStageFlags.Transfer;
            dstStage = VkPipelineStageFlags.FragmentShader;
        }
        else
        {
            throw new ArgumentException($"Unsupported layout transition: {oldLayout} -> {newLayout}");
        }

        _ctx.DeviceApi.vkCmdPipelineBarrier(cmd, srcStage, dstStage, 0,
            0, null, 0, null, 1, &barrier);
    }

    private void CreatePipelines()
    {

        var vertModule = LoadShaderModule("quad.vert");
        var imageFragModule = LoadShaderModule("image.frag");
        var histFragModule = LoadShaderModule("histogram.frag");

        try
        {
            VkVertexInputBindingDescription binding = new(4 * sizeof(float));
            var attrs = stackalloc VkVertexInputAttributeDescription[2];
            attrs[0] = new VkVertexInputAttributeDescription(0, VkFormat.R32G32Sfloat, 0);
            attrs[1] = new VkVertexInputAttributeDescription(1, VkFormat.R32G32Sfloat, 2 * sizeof(float));

            _imagePipeline = CreateGraphicsPipeline(
                vertModule, imageFragModule, &binding, 1, attrs, 2);
            _histogramPipeline = CreateGraphicsPipeline(
                vertModule, histFragModule, &binding, 1, attrs, 2);
        }
        finally
        {
            var api = _ctx.DeviceApi;
            api.vkDestroyShaderModule(vertModule);
            api.vkDestroyShaderModule(imageFragModule);
            api.vkDestroyShaderModule(histFragModule);
        }
    }

    private VkPipeline CreateGraphicsPipeline(
        VkShaderModule vertModule, VkShaderModule fragModule,
        VkVertexInputBindingDescription* bindings, uint bindingCount,
        VkVertexInputAttributeDescription* attributes, uint attributeCount)
    {
        var api = _ctx.DeviceApi;
        VkUtf8ReadOnlyString entryPoint = "main"u8;

        var stages = stackalloc VkPipelineShaderStageCreateInfo[2];
        stages[0] = new VkPipelineShaderStageCreateInfo
        {
            stage = VkShaderStageFlags.Vertex,
            module = vertModule,
            pName = entryPoint
        };
        stages[1] = new VkPipelineShaderStageCreateInfo
        {
            stage = VkShaderStageFlags.Fragment,
            module = fragModule,
            pName = entryPoint
        };

        VkPipelineVertexInputStateCreateInfo vertexInput = new()
        {
            vertexBindingDescriptionCount = bindingCount,
            pVertexBindingDescriptions = bindings,
            vertexAttributeDescriptionCount = attributeCount,
            pVertexAttributeDescriptions = attributes
        };

        VkPipelineInputAssemblyStateCreateInfo inputAssembly = new(VkPrimitiveTopology.TriangleList);
        VkPipelineViewportStateCreateInfo viewportState = new(1, 1);

        VkPipelineRasterizationStateCreateInfo rasterizer = new()
        {
            polygonMode = VkPolygonMode.Fill,
            lineWidth = 1.0f,
            cullMode = VkCullModeFlags.None,
            frontFace = VkFrontFace.Clockwise
        };

        VkPipelineMultisampleStateCreateInfo multisample = VkPipelineMultisampleStateCreateInfo.Default;

        // Use stackalloc with an explicit lifetime spanning vkCreateGraphicsPipeline. The
        // Vortice.Vulkan single-attachment ctor `new VkPipelineColorBlendStateCreateInfo(blendAttachment)`
        // stores pAttachments pointing at its own stack frame, which is reclaimed when the
        // ctor returns -- the subsequent vkCreateGraphicsPipeline then reads garbage blend
        // state. Same bug pattern as SdlVulkan.Renderer/VkPipelineSet.cs fixed in 3.4.471.
        var blendAttachments = stackalloc VkPipelineColorBlendAttachmentState[1];
        blendAttachments[0] = new VkPipelineColorBlendAttachmentState
        {
            colorWriteMask = VkColorComponentFlags.All,
            blendEnable = true,
            srcColorBlendFactor = VkBlendFactor.SrcAlpha,
            dstColorBlendFactor = VkBlendFactor.OneMinusSrcAlpha,
            colorBlendOp = VkBlendOp.Add,
            srcAlphaBlendFactor = VkBlendFactor.One,
            dstAlphaBlendFactor = VkBlendFactor.OneMinusSrcAlpha,
            alphaBlendOp = VkBlendOp.Add
        };

        VkPipelineColorBlendStateCreateInfo colorBlend = new()
        {
            attachmentCount = 1,
            pAttachments = blendAttachments
        };

        // Since SdlVulkan.Renderer 7.75 every target starts depth-less (_ctx.RenderPassNoDepth) and
        // TianWen draws no meshes (no BeginMeshRegion / DrawMesh / RequireMeshDepth in src/), so this
        // pipeline is built against RenderPassNoDepth. If a mesh is ever drawn, build it against
        // both pass shapes and bind by VkRenderer.CurrentPassHasDepth. The depth-stencil state stays
        // (it was required while the shared pass carried a depth attachment, 7.31 to 7.74): it tests
        // nothing and writes nothing, exactly as the toolkit's own 2D pipelines do, so painter's
        // order still decides among 2D draws.
        VkPipelineDepthStencilStateCreateInfo depthStencil = new()
        {
            depthTestEnable = false,
            depthWriteEnable = false,
            depthCompareOp = VkCompareOp.Always,
            depthBoundsTestEnable = false,
            stencilTestEnable = false
        };

        var dynamicStates = stackalloc VkDynamicState[2];
        dynamicStates[0] = VkDynamicState.Viewport;
        dynamicStates[1] = VkDynamicState.Scissor;
        VkPipelineDynamicStateCreateInfo dynamicState = new()
        {
            dynamicStateCount = 2,
            pDynamicStates = dynamicStates
        };

        VkGraphicsPipelineCreateInfo pipelineCI = new()
        {
            stageCount = 2,
            pStages = stages,
            pVertexInputState = &vertexInput,
            pInputAssemblyState = &inputAssembly,
            pViewportState = &viewportState,
            pRasterizationState = &rasterizer,
            pMultisampleState = &multisample,
            pDepthStencilState = &depthStencil,
            pColorBlendState = &colorBlend,
            pDynamicState = &dynamicState,
            layout = _pipelineLayout,
            renderPass = _ctx.RenderPassNoDepth,
            subpass = 0
        };

        api.vkCreateGraphicsPipeline(pipelineCI, out var pipeline).CheckResult();
        return pipeline;
    }

    // A pre-baked SPIR-V shader (VkShaderModules: no runtime shaderc).
    private VkShaderModule LoadShaderModule(string shaderName) => VkShaderModules.Load(_ctx, shaderName);

    private void PushProjectionAndDraw(
        VkCommandBuffer cmd,
        VulkanContext ctx,
        float left, float top, float right, float bottom,
        float projW, float projH,
        float u0 = 0f, float v0 = 0f, float u1 = 1f, float v1 = 1f)
    {
        var api = ctx.DeviceApi;

        // Build orthographic projection matrix (column-major, Y-down Vulkan convention)
        // proj[col][row] layout used by vkCmdPushConstants (row-major float[16])
        var proj = stackalloc float[16];
        proj[0]  = 2f / projW;
        proj[1]  = 0f;
        proj[2]  = 0f;
        proj[3]  = 0f;
        proj[4]  = 0f;
        proj[5]  = 2f / projH;
        proj[6]  = 0f;
        proj[7]  = 0f;
        proj[8]  = 0f;
        proj[9]  = 0f;
        proj[10] = -1f;
        proj[11] = 0f;
        proj[12] = -1f;
        proj[13] = -1f;
        proj[14] = 0f;
        proj[15] = 1f;

        api.vkCmdPushConstants(cmd, _pipelineLayout,
            VkShaderStageFlags.Vertex, 0, 64, proj);

        // Quad vertices: 2 triangles, 6 vertices, each with vec2 pos + vec2 uv. The texture
        // coordinates are a parameter because the pane-wide grid pass draws a quad LARGER than the
        // image and needs them to run outside [0, 1]: the shader turns them back into image pixels,
        // and a WCS extrapolates to pixels beyond the sensor exactly as it interpolates inside it.
        ReadOnlySpan<float> vertices =
        [
            left,  top,    u0, v0,
            right, top,    u1, v0,
            right, bottom, u1, v1,
            left,  top,    u0, v0,
            right, bottom, u1, v1,
            left,  bottom, u0, v1
        ];

        var offset = ctx.WriteVertices(vertices);
        var vb = ctx.VertexBuffer;
        var vkOffset = (ulong)offset;
        api.vkCmdBindVertexBuffers(cmd, 0, 1, &vb, &vkOffset);
        api.vkCmdDraw(cmd, 6, 1, 0, 0);
    }

    /// <summary>
    /// Draws the WCS grid ALONE, across a rect larger than the picture -- the whole image pane -- so
    /// one grid spans the sky behind a photograph and the photograph itself.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Same shader, same geometry, one different uniform: the fragment path returns the grid's ink
    /// with an alpha and nothing else (<c>gridEnabled == 2</c>), and the pipeline already blends, so
    /// no second pipeline and no new state. The quad's texture coordinates are the pane expressed in
    /// IMAGE pixels, which is what makes the grid continue past the sensor's edge.
    /// </para>
    /// <para>
    /// Its own UBO slot, for the reason the comparison rendition has one: the GPU reads a uniform
    /// buffer at execute time, so writing this pass's grid mode into the image draw's slot would
    /// change the image draw that was already recorded against it.
    /// </para>
    /// </remarks>
    public void RecordPaneGridDraw(
        VkCommandBuffer cmd,
        VulkanContext ctx,
        float paneLeft, float paneTop, float paneRight, float paneBottom,
        float imageLeft, float imageTop, float imageWidth, float imageHeight,
        float projW, float projH)
    {
        if (imageWidth <= 0f || imageHeight <= 0f)
        {
            return;
        }

        var api = ctx.DeviceApi;
        api.vkCmdBindPipeline(cmd, VkPipelineBindPoint.Graphics, _imagePipeline);

        var uboSet = _imageUboSetPaneGrid;
        var samplerSet = EnsureSamplerSet(ctx.CurrentFrame, _imageSamplerSets, _imageSamplerSetStamp, _channelViews);
        api.vkCmdBindDescriptorSets(cmd, VkPipelineBindPoint.Graphics, _pipelineLayout,
            0, 1, &uboSet, 0, null);
        api.vkCmdBindDescriptorSets(cmd, VkPipelineBindPoint.Graphics, _pipelineLayout,
            1, 1, &samplerSet, 0, null);
        var starSet = EnsureStarSamplerSet(ctx.CurrentFrame);
        api.vkCmdBindDescriptorSets(cmd, VkPipelineBindPoint.Graphics, _pipelineLayout,
            2, 1, &starSet, 0, null);
        var dustSet = EnsureDustSamplerSet(ctx.CurrentFrame, map: null);
        api.vkCmdBindDescriptorSets(cmd, VkPipelineBindPoint.Graphics, _pipelineLayout,
            3, 1, &dustSet, 0, null);

        // The pane, in the image's own texture coordinates. Outside [0, 1] wherever the pane reaches
        // past the picture, which is the point.
        var u0 = (paneLeft - imageLeft) / imageWidth;
        var u1 = (paneRight - imageLeft) / imageWidth;
        var v0 = (paneTop - imageTop) / imageHeight;
        var v1 = (paneBottom - imageTop) / imageHeight;

        PushProjectionAndDraw(cmd, ctx, paneLeft, paneTop, paneRight, paneBottom, projW, projH,
            u0, v0, u1, v1);
    }

    // ------------------------------------------------------------------ Byte-level UBO write helpers

    private static void WriteInt(byte* base_, int offset, int value)
    {
        *(int*)(base_ + offset) = value;
    }

    private static void WriteFloat(byte* base_, int offset, float value)
    {
        *(float*)(base_ + offset) = value;
    }
}
