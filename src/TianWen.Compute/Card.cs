using System;
using System.IO;
using System.Runtime.InteropServices;
using Vortice.Vulkan;
using static Vortice.Vulkan.Vulkan;

namespace TianWen.Compute;

/// <summary>
/// One graphics card, opened to compute and nothing else: no window and no picture. Memory of its own, programs, and work sent to it piece by piece, each after the one before.
/// </summary>
/// <remarks>
/// A program finds its memory by <b>address</b> (Vulkan 1.2, <c>bufferDeviceAddress</c>), which it is handed with every piece of work. The other way, a set of bound buffers, has a limit on the
/// size of each, and it is 134 MB on the Adreno of a Surface laptop, where one plane of a 9 megapixel stack's sums has 111.
/// </remarks>
internal sealed unsafe class Card : IDisposable
{
    /// <summary>What every card has room for beside a piece of work (Vulkan's least <c>maxPushConstantsSize</c>).</summary>
    private const uint MostWords = 128;

    private readonly VkInstanceApi _instance;
    private readonly VkDeviceApi _api;
    private readonly VkPhysicalDevice _physical;
    private readonly VkQueue _queue;
    private readonly VkCommandPool _pool;
    private readonly VkPipelineLayout _layout;
    private readonly ulong _largestAllocation;

    public Card(VkInstanceApi instance, CardInfo info)
    {
        (_instance, Info, _physical) = (instance, info, info.Device);

        VkPhysicalDeviceVulkan11Properties limits = new();
        VkPhysicalDeviceProperties2 properties = new() { pNext = &limits };
        _instance.vkGetPhysicalDeviceProperties2(_physical, &properties);
        _largestAllocation = limits.maxMemoryAllocationSize;

        // Of its own for computing where the card has one: a stack then does not stand in the way of the desktop's pictures.
        uint count = 0;
        _instance.vkGetPhysicalDeviceQueueFamilyProperties(_physical, &count, null);
        var families = new VkQueueFamilyProperties[count];
        fixed (VkQueueFamilyProperties* p = families)
        {
            _instance.vkGetPhysicalDeviceQueueFamilyProperties(_physical, &count, p);
        }
        var family = Array.FindIndex(families, static f => (f.queueFlags & (VkQueueFlags.Compute | VkQueueFlags.Graphics)) == VkQueueFlags.Compute);
        if (family < 0)
        {
            family = Array.FindIndex(families, static f => (f.queueFlags & VkQueueFlags.Compute) != 0);
        }

        var priority = 0.5f;
        VkDeviceQueueCreateInfo queue = new() { queueFamilyIndex = (uint)family, queueCount = 1, pQueuePriorities = &priority };
        VkPhysicalDeviceVulkan12Features features = new() { bufferDeviceAddress = true };
        VkDeviceCreateInfo device = new() { pNext = &features, queueCreateInfoCount = 1, pQueueCreateInfos = &queue };
        _instance.vkCreateDevice(_physical, &device, null, out var handle).CheckResult();
        _api = GetApi(_instance.Instance, handle);
        _api.vkGetDeviceQueue((uint)family, 0, out _queue);

        VkCommandPoolCreateInfo pool = new() { flags = VkCommandPoolCreateFlags.ResetCommandBuffer, queueFamilyIndex = (uint)family };
        _api.vkCreateCommandPool(&pool, null, out _pool).CheckResult();
        VkPushConstantRange words = new() { stageFlags = VkShaderStageFlags.Compute, size = MostWords };
        VkPipelineLayoutCreateInfo layout = new() { pushConstantRangeCount = 1, pPushConstantRanges = &words };
        _api.vkCreatePipelineLayout(&layout, null, out _layout).CheckResult();
    }

    public CardInfo Info { get; }

    /// <summary>Whether the card has <paramref name="bytes"/> left, in pieces of at most <paramref name="largest"/>, with something to spare for whoever else draws on it.</summary>
    public bool HasRoomFor(ulong bytes, ulong largest) => largest <= _largestAllocation && bytes <= FreeBytes() / 10 * 9;

    /// <summary>What is free of the card's own memory, as far as the driver says so; else what it has.</summary>
    private ulong FreeBytes()
    {
        VkPhysicalDeviceMemoryBudgetPropertiesEXT budget = new();
        VkPhysicalDeviceMemoryProperties2 memory = new() { pNext = Info.TellsItsBudget ? &budget : null };
        _instance.vkGetPhysicalDeviceMemoryProperties2(_physical, &memory);
        ulong most = 0;
        for (var i = 0; i < (int)memory.memoryProperties.memoryHeapCount; i++)
        {
            var heap = memory.memoryProperties.memoryHeaps[i];
            if ((heap.flags & VkMemoryHeapFlags.DeviceLocal) != 0)
            {
                most = Math.Max(most, !Info.TellsItsBudget ? heap.size : budget.heapBudget[i] > budget.heapUsage[i] ? budget.heapBudget[i] - budget.heapUsage[i] : 0);
            }
        }
        return most;
    }

    /// <summary>A piece of memory: the card's own, or one that both reach.</summary>
    /// <param name="Address">Where a program finds it.</param>
    /// <param name="Here">Where this process finds it; 0 for the card's own.</param>
    public readonly record struct Memory(VkBuffer Buffer, VkDeviceMemory Held, ulong Bytes, ulong Address, nint Here)
    {
        /// <summary><paramref name="count"/> numbers of it from byte <paramref name="from"/> on, for memory that this process reaches.</summary>
        public Span<T> Span<T>(ulong from, int count) where T : unmanaged => new((byte*)Here + from, count);
    }

    /// <summary>Memory of the card's own.</summary>
    public Memory OnTheCard(ulong bytes)
        => Make(bytes, VkBufferUsageFlags.StorageBuffer | VkBufferUsageFlags.ShaderDeviceAddress | VkBufferUsageFlags.TransferDst | VkBufferUsageFlags.TransferSrc, VkMemoryPropertyFlags.DeviceLocal, 0);

    /// <summary>Memory to send from.</summary>
    public Memory ToSend(ulong bytes) => Make(bytes, VkBufferUsageFlags.TransferSrc, VkMemoryPropertyFlags.HostVisible | VkMemoryPropertyFlags.HostCoherent, 0);

    /// <summary>Memory to fetch into, which this process reads fast.</summary>
    public Memory ToFetch(ulong bytes)
        => Make(bytes, VkBufferUsageFlags.TransferDst, VkMemoryPropertyFlags.HostVisible | VkMemoryPropertyFlags.HostCoherent, VkMemoryPropertyFlags.HostCached);

    private Memory Make(ulong bytes, VkBufferUsageFlags usage, VkMemoryPropertyFlags needed, VkMemoryPropertyFlags wanted)
    {
        VkBufferCreateInfo info = new() { size = bytes, usage = usage, sharingMode = VkSharingMode.Exclusive };
        _api.vkCreateBuffer(&info, null, out var buffer).CheckResult();
        _api.vkGetBufferMemoryRequirements(buffer, out var needs);
        VkMemoryAllocateFlagsInfo flags = new() { flags = VkMemoryAllocateFlags.DeviceAddress };
        var byAddress = (usage & VkBufferUsageFlags.ShaderDeviceAddress) != 0;
        VkMemoryAllocateInfo allocate = new() { pNext = byAddress ? &flags : null, allocationSize = needs.size, memoryTypeIndex = MemoryType(needs.memoryTypeBits, needed, wanted) };
        var result = _api.vkAllocateMemory(&allocate, null, out var held);
        if (result != VkResult.Success)
        {
            _api.vkDestroyBuffer(buffer);
            result.CheckResult();
        }
        _api.vkBindBufferMemory(buffer, held, 0).CheckResult();
        void* here = null;
        if ((needed & VkMemoryPropertyFlags.HostVisible) != 0)
        {
            _api.vkMapMemory(held, 0, bytes, 0, &here).CheckResult();
        }
        VkBufferDeviceAddressInfo where = new() { buffer = buffer };
        return new Memory(buffer, held, bytes, byAddress ? _api.vkGetBufferDeviceAddress(&where) : 0, (nint)here);
    }

    private uint MemoryType(uint allowed, VkMemoryPropertyFlags needed, VkMemoryPropertyFlags wanted)
    {
        _instance.vkGetPhysicalDeviceMemoryProperties(_physical, out var memory);
        foreach (var flags in (ReadOnlySpan<VkMemoryPropertyFlags>)[needed | wanted, needed])
        {
            for (var i = 0; i < (int)memory.memoryTypeCount; i++)
            {
                if ((allowed & (1u << i)) != 0 && (memory.memoryTypes[i].propertyFlags & flags) == flags)
                {
                    return (uint)i;
                }
            }
        }
        throw new VkException(VkResult.ErrorOutOfDeviceMemory, $"{Info.Name} has no memory that is {needed}");
    }

    public void Free(in Memory memory)
    {
        _api.vkDestroyBuffer(memory.Buffer);
        _api.vkFreeMemory(memory.Held);
    }

    /// <summary>The program <paramref name="name"/>, as tools/BakeShaders made it of <c>Shaders/name.comp</c>.</summary>
    public VkPipeline Program(string name)
    {
        using var stream = typeof(Card).Assembly.GetManifestResourceStream($"TianWen.Compute.{name}.comp.spv") ?? throw new FileNotFoundException($"the program {name}.comp.spv is not in this build");
        var code = new byte[stream.Length];
        stream.ReadExactly(code);
        VkShaderModule module;
        fixed (byte* p = code)
        {
            VkShaderModuleCreateInfo info = new() { codeSize = (nuint)code.Length, pCode = (uint*)p };
            _api.vkCreateShaderModule(&info, null, &module).CheckResult();
        }
        try
        {
            VkUtf8ReadOnlyString main = "main"u8;
            VkComputePipelineCreateInfo info = new() { stage = new VkPipelineShaderStageCreateInfo { stage = VkShaderStageFlags.Compute, module = module, pName = main }, layout = _layout };
            VkPipeline pipeline;
            _api.vkCreateComputePipelines(VkPipelineCache.Null, 1, &info, null, &pipeline).CheckResult();
            return pipeline;
        }
        finally
        {
            _api.vkDestroyShaderModule(module);
        }
    }

    public void Free(VkPipeline program) => _api.vkDestroyPipeline(program);

    /// <summary>One of the pieces of work that may be under way at a time.</summary>
    public sealed class Work
    {
        internal VkCommandBuffer Commands;
        internal VkFence Done;

        /// <summary>Whether it was sent and nobody has waited for it yet.</summary>
        public bool IsUnderWay { get; internal set; }
    }

    public Work NewWork()
    {
        VkCommandBufferAllocateInfo info = new() { commandPool = _pool, level = VkCommandBufferLevel.Primary, commandBufferCount = 1 };
        VkCommandBuffer commands;
        _api.vkAllocateCommandBuffers(&info, &commands).CheckResult();
        VkFenceCreateInfo fence = new();
        _api.vkCreateFence(&fence, null, out var done).CheckResult();
        return new Work { Commands = commands, Done = done };
    }

    public void Free(Work work)
    {
        Wait(work);
        _api.vkDestroyFence(work.Done);
    }

    public void Begin(Work work)
    {
        VkCommandBufferBeginInfo info = new() { flags = VkCommandBufferUsageFlags.OneTimeSubmit };
        _api.vkBeginCommandBuffer(work.Commands, &info).CheckResult();
    }

    public void Send(Work work)
    {
        _api.vkEndCommandBuffer(work.Commands).CheckResult();
        var commands = work.Commands;
        VkSubmitInfo info = new() { commandBufferCount = 1, pCommandBuffers = &commands };
        _api.vkQueueSubmit(_queue, 1, &info, work.Done).CheckResult();
        work.IsUnderWay = true;
    }

    /// <summary>Returns once the card is done with it.</summary>
    public void Wait(Work work)
    {
        if (!work.IsUnderWay)
        {
            return;
        }
        var fence = work.Done;
        work.IsUnderWay = false;
        // A driver that gives no answer in this time has lost the card: Windows takes it back from a program after two seconds.
        Answered(_api.vkWaitForFences(1, &fence, true, 60_000_000_000), Info.Name);
        _api.vkResetFences(1, &fence).CheckResult();
    }

    /// <summary>
    /// Takes nothing but <see cref="VkResult.Success"/> from a wait for the card. A wait that timed out is <see cref="VkResult.Timeout"/>, a result above zero, which <c>CheckResult</c> lets pass:
    /// the card would still be at work on sums that are then taken for done.
    /// </summary>
    internal static void Answered(VkResult waited, string card)
    {
        if (waited != VkResult.Success)
        {
            throw new VkException(waited, $"{card} did not finish its work ({waited})");
        }
    }

    /// <summary>Returns once the card has nothing left to do, or is lost. Whatever it may still be using is let go of only after this.</summary>
    public void WaitIdle()
    {
        // Not checked: a card that was lost says so here too, and is let go of all the same.
        _ = _api.vkDeviceWaitIdle();
    }

    /// <summary>Copies <paramref name="bytes"/> from one memory to another, once all that was sent before it is done; what comes after it finds them there.</summary>
    public void Copy(Work work, in Memory from, ulong fromByte, in Memory to, ulong toByte, ulong bytes)
    {
        Barrier(work);
        VkBufferCopy copy = new() { srcOffset = fromByte, dstOffset = toByte, size = bytes };
        _api.vkCmdCopyBuffer(work.Commands, from.Buffer, to.Buffer, 1, &copy);
        Barrier(work);
    }

    public void Clear(Work work, in Memory memory, ulong fromByte, ulong bytes)
    {
        Barrier(work);
        _api.vkCmdFillBuffer(work.Commands, memory.Buffer, fromByte, bytes, 0);
        Barrier(work);
    }

    /// <summary>Whoever reads or writes after this finds what was written before it.</summary>
    public void Barrier(Work work)
    {
        const VkPipelineStageFlags Stages = VkPipelineStageFlags.ComputeShader | VkPipelineStageFlags.Transfer | VkPipelineStageFlags.Host;
        const VkAccessFlags Written = VkAccessFlags.ShaderWrite | VkAccessFlags.TransferWrite;
        VkMemoryBarrier barrier = new() { srcAccessMask = Written, dstAccessMask = Written | VkAccessFlags.ShaderRead | VkAccessFlags.TransferRead | VkAccessFlags.HostRead };
        _api.vkCmdPipelineBarrier(work.Commands, VkPipelineStageFlags.ComputeShader | VkPipelineStageFlags.Transfer, Stages, 0, 1, &barrier, 0, null, 0, null);
    }

    /// <summary>Runs <paramref name="program"/> for <paramref name="across"/> by <paramref name="down"/> of its groups, beside whatever runs already.</summary>
    public void Run<TWords>(Work work, VkPipeline program, in TWords words, uint across, uint down) where TWords : unmanaged
    {
        if (sizeof(TWords) > MostWords)
        {
            throw new ArgumentException($"{sizeof(TWords)} bytes are more than a piece of work is handed", nameof(words));
        }
        _api.vkCmdBindPipeline(work.Commands, VkPipelineBindPoint.Compute, program);
        fixed (TWords* p = &words)
        {
            _api.vkCmdPushConstants(work.Commands, _layout, VkShaderStageFlags.Compute, 0, (uint)sizeof(TWords), p);
        }
        _api.vkCmdDispatch(work.Commands, across, down, 1);
    }

    /// <summary>How often it was let go of. Once is right; a second time does nothing, for what the first destroyed is gone.</summary>
    internal int Disposals { get; private set; }

    public void Dispose()
    {
        if (Disposals++ > 0)
        {
            return;
        }
        WaitIdle();
        _api.vkDestroyPipelineLayout(_layout);
        _api.vkDestroyCommandPool(_pool);
        _api.vkDestroyDevice();
    }
}
