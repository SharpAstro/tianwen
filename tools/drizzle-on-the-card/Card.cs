using System.Runtime.InteropServices;
using Vortice.Vulkan;
using static Vortice.Vulkan.Vulkan;

/// <summary>What one frame tells the card, as common.glsl's push constants have it.</summary>
[StructLayout(LayoutKind.Sequential)]
struct FrameWords
{
    public float XX, XY, X0, YX, YY, Y0, IXX, IXY, IX0, IYX, IYY, IY0;
    public System.Numerics.Vector4 Subtract, Multiply;
    public int Width, Height, CanvasW, CanvasH, Columns, Rows;
    public float PerPixelX, PerPixelY, HalfP, Reach, LowSigma, HighSigma;
    public uint Colours;
    public int FirstRow, Nothing;
}

/// <summary>A graphics card with no window: buffers, two compute programs, and frames sent one after the other with a few under way.</summary>
sealed unsafe class Card : IDisposable
{
    private readonly VkInstanceApi _instance;
    private readonly VkDeviceApi _api;
    private readonly VkPhysicalDevice _physical;
    private readonly VkQueue _queue;
    private readonly VkCommandPool _pool;
    private readonly VkDescriptorPool _sets;
    private readonly VkDescriptorSetLayout _setLayout;
    private readonly VkPipelineLayout _layout;
    private readonly VkQueryPool _times;
    private readonly float _nsPerTick;
    public string Name { get; }
    public bool RoundsToNearest { get; }
    public uint PushBytes { get; }
    public ulong LargestBuffer { get; }

    public readonly record struct Buffer(VkBuffer Handle, VkDeviceMemory Memory, ulong Bytes, nint Mapped);

    public Card()
    {
        vkInitialize().CheckResult();
        VkApplicationInfo app = new() { apiVersion = VkVersion.Version_1_2 };
        VkInstanceCreateInfo instanceCI = new() { pApplicationInfo = &app };
        vkCreateInstance(&instanceCI, null, out var instance).CheckResult();
        _instance = GetApi(instance);
        uint count = 0;
        _instance.vkEnumeratePhysicalDevices(&count, null);
        var devices = new VkPhysicalDevice[count];
        fixed (VkPhysicalDevice* p = devices) { _instance.vkEnumeratePhysicalDevices(&count, p); }
        _physical = devices.OrderByDescending(d => { _instance.vkGetPhysicalDeviceProperties(d, out var q); return q.deviceType == VkPhysicalDeviceType.DiscreteGpu ? 2 : q.deviceType == VkPhysicalDeviceType.IntegratedGpu ? 1 : 0; }).First();
        VkPhysicalDeviceFloatControlsProperties controls = new();
        VkPhysicalDeviceProperties2 props = new() { pNext = &controls };
        _instance.vkGetPhysicalDeviceProperties2(_physical, &props);
        Name = new string((sbyte*)props.properties.deviceName);
        RoundsToNearest = controls.shaderRoundingModeRTEFloat32;
        (PushBytes, LargestBuffer, _nsPerTick) = (props.properties.limits.maxPushConstantsSize, props.properties.limits.maxStorageBufferRange, props.properties.limits.timestampPeriod);

        uint families = 0;
        _instance.vkGetPhysicalDeviceQueueFamilyProperties(_physical, &families, null);
        var family = new VkQueueFamilyProperties[families];
        fixed (VkQueueFamilyProperties* p = family) { _instance.vkGetPhysicalDeviceQueueFamilyProperties(_physical, &families, p); }
        var index = (uint)Array.FindIndex(family, f => (f.queueFlags & VkQueueFlags.Compute) != 0);
        var priority = 1f;
        VkDeviceQueueCreateInfo queueCI = new() { queueFamilyIndex = index, queueCount = 1, pQueuePriorities = &priority };
        VkDeviceCreateInfo deviceCI = new() { queueCreateInfoCount = 1, pQueueCreateInfos = &queueCI };
        _instance.vkCreateDevice(_physical, &deviceCI, null, out var device).CheckResult();
        _api = GetApi(instance, device);
        _api.vkGetDeviceQueue(index, 0, out _queue);
        VkCommandPoolCreateInfo poolCI = new() { flags = VkCommandPoolCreateFlags.ResetCommandBuffer, queueFamilyIndex = index };
        _api.vkCreateCommandPool(&poolCI, null, out _pool).CheckResult();
        VkQueryPoolCreateInfo timesCI = new() { queryType = VkQueryType.Timestamp, queryCount = 64 };
        _api.vkCreateQueryPool(&timesCI, null, out _times).CheckResult();

        const uint Bindings = 7;
        var bindings = stackalloc VkDescriptorSetLayoutBinding[(int)Bindings];
        for (uint i = 0; i < Bindings; i++) { bindings[i] = new() { binding = i, descriptorType = VkDescriptorType.StorageBuffer, descriptorCount = 1, stageFlags = VkShaderStageFlags.Compute }; }
        VkDescriptorSetLayoutCreateInfo setCI = new() { bindingCount = Bindings, pBindings = bindings };
        _api.vkCreateDescriptorSetLayout(&setCI, null, out _setLayout).CheckResult();
        VkPushConstantRange range = new() { stageFlags = VkShaderStageFlags.Compute, size = (uint)sizeof(FrameWords) };
        var setLayout = _setLayout;
        VkPipelineLayoutCreateInfo layoutCI = new() { setLayoutCount = 1, pSetLayouts = &setLayout, pushConstantRangeCount = 1, pPushConstantRanges = &range };
        _api.vkCreatePipelineLayout(&layoutCI, null, out _layout).CheckResult();
        VkDescriptorPoolSize size = new() { type = VkDescriptorType.StorageBuffer, descriptorCount = 16 * Bindings };
        VkDescriptorPoolCreateInfo setsCI = new() { maxSets = 16, poolSizeCount = 1, pPoolSizes = &size };
        _api.vkCreateDescriptorPool(&setsCI, null, out _sets).CheckResult();
    }

    public VkPipeline Program(uint[] words)
    {
        VkShaderModule module;
        fixed (uint* code = words)
        {
            VkShaderModuleCreateInfo ci = new() { codeSize = (nuint)words.Length * 4, pCode = code };
            _api.vkCreateShaderModule(&ci, null, &module).CheckResult();
        }
        VkUtf8ReadOnlyString main = "main"u8;
        VkComputePipelineCreateInfo pipelineCI = new() { stage = new VkPipelineShaderStageCreateInfo { stage = VkShaderStageFlags.Compute, module = module, pName = main }, layout = _layout };
        VkPipeline pipeline;
        _api.vkCreateComputePipelines(VkPipelineCache.Null, 1, &pipelineCI, null, &pipeline).CheckResult();
        _api.vkDestroyShaderModule(module);
        return pipeline;
    }

    public Buffer OnTheCard(ulong bytes) => Make(bytes, VkBufferUsageFlags.StorageBuffer | VkBufferUsageFlags.TransferDst | VkBufferUsageFlags.TransferSrc, VkMemoryPropertyFlags.DeviceLocal, false);
    public Buffer ToSend(ulong bytes) => Make(bytes, VkBufferUsageFlags.TransferSrc, VkMemoryPropertyFlags.HostVisible | VkMemoryPropertyFlags.HostCoherent, true);
    public Buffer ToFetch(ulong bytes) => Make(bytes, VkBufferUsageFlags.TransferDst, VkMemoryPropertyFlags.HostVisible | VkMemoryPropertyFlags.HostCoherent | VkMemoryPropertyFlags.HostCached, true);

    private Buffer Make(ulong bytes, VkBufferUsageFlags usage, VkMemoryPropertyFlags wanted, bool map)
    {
        VkBufferCreateInfo ci = new() { size = bytes, usage = usage, sharingMode = VkSharingMode.Exclusive };
        _api.vkCreateBuffer(&ci, null, out var handle).CheckResult();
        _api.vkGetBufferMemoryRequirements(handle, out var needs);
        _instance.vkGetPhysicalDeviceMemoryProperties(_physical, out var memory);
        var type = Enumerable.Range(0, (int)memory.memoryTypeCount).First(i => (needs.memoryTypeBits & (1u << i)) != 0 && (memory.memoryTypes[i].propertyFlags & wanted) == wanted);
        VkMemoryAllocateInfo allocate = new() { allocationSize = needs.size, memoryTypeIndex = (uint)type };
        _api.vkAllocateMemory(&allocate, null, out var held).CheckResult();
        _api.vkBindBufferMemory(handle, held, 0).CheckResult();
        void* mapped = null;
        if (map) { _api.vkMapMemory(held, 0, bytes, 0, &mapped).CheckResult(); }
        return new Buffer(handle, held, bytes, (nint)mapped);
    }

    public VkDescriptorSet Set(params Buffer[] buffers)
    {
        var layout = _setLayout;
        VkDescriptorSetAllocateInfo ai = new() { descriptorPool = _sets, descriptorSetCount = 1, pSetLayouts = &layout };
        VkDescriptorSet set;
        _api.vkAllocateDescriptorSets(&ai, &set).CheckResult();
        var infos = stackalloc VkDescriptorBufferInfo[buffers.Length];
        var writes = stackalloc VkWriteDescriptorSet[buffers.Length];
        for (var i = 0; i < buffers.Length; i++)
        {
            infos[i] = new() { buffer = buffers[i].Handle, offset = 0, range = VK_WHOLE_SIZE };
            writes[i] = new() { dstSet = set, dstBinding = (uint)i, descriptorCount = 1, descriptorType = VkDescriptorType.StorageBuffer, pBufferInfo = &infos[i] };
        }
        _api.vkUpdateDescriptorSets((uint)buffers.Length, writes, 0, null);
        return set;
    }

    public sealed class Slot { public VkCommandBuffer Commands; public VkFence Done; public bool UnderWay; public uint Times; }

    public Slot NewSlot(uint number)
    {
        VkCommandBufferAllocateInfo ai = new() { commandPool = _pool, level = VkCommandBufferLevel.Primary, commandBufferCount = 1 };
        VkCommandBuffer commands;
        _api.vkAllocateCommandBuffers(&ai, &commands).CheckResult();
        VkFenceCreateInfo ci = new();
        _api.vkCreateFence(&ci, null, out var fence).CheckResult();
        return new Slot { Commands = commands, Done = fence, Times = number * 2 };
    }

    /// <summary>Waits until the slot's last work is done; its milliseconds on the card.</summary>
    public double Wait(Slot slot)
    {
        if (!slot.UnderWay) { return 0; }
        var fence = slot.Done;
        _api.vkWaitForFences(1, &fence, true, ulong.MaxValue).CheckResult();
        _api.vkResetFences(1, &fence).CheckResult();
        slot.UnderWay = false;
        var ticks = stackalloc ulong[2];
        _api.vkGetQueryPoolResults(_times, slot.Times, 2, 16, ticks, 8, VkQueryResultFlags.Bit64).CheckResult();
        return (ticks[1] - ticks[0]) * _nsPerTick / 1e6;
    }

    public void Send(Slot slot, Action<VkCommandBuffer> record)
    {
        VkCommandBufferBeginInfo begin = new() { flags = VkCommandBufferUsageFlags.OneTimeSubmit };
        _api.vkBeginCommandBuffer(slot.Commands, &begin).CheckResult();
        _api.vkCmdResetQueryPool(slot.Commands, _times, slot.Times, 2);
        record(slot.Commands);
        _api.vkEndCommandBuffer(slot.Commands).CheckResult();
        var commands = slot.Commands;
        VkSubmitInfo submit = new() { commandBufferCount = 1, pCommandBuffers = &commands };
        _api.vkQueueSubmit(_queue, 1, &submit, slot.Done).CheckResult();
        slot.UnderWay = true;
    }

    /// <summary>One frame: its values copied over, then every cell of the canvas, after everything sent before it.</summary>
    public void Frame(VkCommandBuffer cmd, uint slotTimes, VkPipeline program, VkDescriptorSet set, Buffer from, Buffer raw, FrameWords words)
    {
        VkBufferCopy copy = new() { size = raw.Bytes };
        _api.vkCmdCopyBuffer(cmd, from.Handle, raw.Handle, 1, &copy);
        Barrier(cmd, VkPipelineStageFlags.Transfer | VkPipelineStageFlags.ComputeShader, VkAccessFlags.TransferWrite | VkAccessFlags.ShaderWrite, VkPipelineStageFlags.ComputeShader, VkAccessFlags.ShaderRead | VkAccessFlags.ShaderWrite);
        _api.vkCmdBindPipeline(cmd, VkPipelineBindPoint.Compute, program);
        _api.vkCmdBindDescriptorSets(cmd, VkPipelineBindPoint.Compute, _layout, 0, 1, &set, 0, null);
        _api.vkCmdPushConstants(cmd, _layout, VkShaderStageFlags.Compute, 0, (uint)sizeof(FrameWords), &words);
        _api.vkCmdWriteTimestamp(cmd, VkPipelineStageFlags.ComputeShader, _times, slotTimes);
        _api.vkCmdDispatch(cmd, (uint)(words.CanvasW + 63) / 64, (uint)words.CanvasH, 1);
        _api.vkCmdWriteTimestamp(cmd, VkPipelineStageFlags.ComputeShader, _times, slotTimes + 1);
        // The next one's copy waits until nobody reads this frame's values any more (they may share a buffer).
        Barrier(cmd, VkPipelineStageFlags.ComputeShader, VkAccessFlags.ShaderRead | VkAccessFlags.ShaderWrite, VkPipelineStageFlags.ComputeShader | VkPipelineStageFlags.Transfer, VkAccessFlags.ShaderRead | VkAccessFlags.ShaderWrite | VkAccessFlags.TransferRead | VkAccessFlags.TransferWrite);
    }

    public void Copy(VkCommandBuffer cmd, uint slotTimes, Buffer from, Buffer to)
    {
        Stamp(cmd, slotTimes);
        VkBufferCopy copy = new() { size = Math.Min(from.Bytes, to.Bytes) };
        _api.vkCmdCopyBuffer(cmd, from.Handle, to.Handle, 1, &copy);
        Barrier(cmd, VkPipelineStageFlags.Transfer, VkAccessFlags.TransferWrite, VkPipelineStageFlags.ComputeShader | VkPipelineStageFlags.Host, VkAccessFlags.ShaderRead | VkAccessFlags.HostRead);
        Stamp(cmd, slotTimes + 1);
    }

    public void Clear(VkCommandBuffer cmd, uint slotTimes, params Buffer[] buffers)
    {
        Stamp(cmd, slotTimes);
        foreach (var buffer in buffers) { _api.vkCmdFillBuffer(cmd, buffer.Handle, 0, VK_WHOLE_SIZE, 0); }
        Barrier(cmd, VkPipelineStageFlags.Transfer, VkAccessFlags.TransferWrite, VkPipelineStageFlags.ComputeShader, VkAccessFlags.ShaderRead | VkAccessFlags.ShaderWrite);
        Stamp(cmd, slotTimes + 1);
    }

    private void Stamp(VkCommandBuffer cmd, uint at) => _api.vkCmdWriteTimestamp(cmd, VkPipelineStageFlags.BottomOfPipe, _times, at);

    private void Barrier(VkCommandBuffer cmd, VkPipelineStageFlags from, VkAccessFlags written, VkPipelineStageFlags to, VkAccessFlags used)
    {
        VkMemoryBarrier barrier = new() { srcAccessMask = written, dstAccessMask = used };
        _api.vkCmdPipelineBarrier(cmd, from, to, 0, 1, &barrier, 0, null, 0, null);
    }

    public void Dispose()
    {
        _api.vkDeviceWaitIdle();
        _api.vkDestroyDevice();   // the process ends right after it, and everything of the device with it
        _instance.vkDestroyInstance();
    }
}
