using System;
using System.Collections.Immutable;
using Vortice.Vulkan;
using static Vortice.Vulkan.Vulkan;

namespace TianWen.Compute;

/// <summary>A graphics card of this computer.</summary>
/// <param name="Number">Which one it is, as <c>--device gpu1</c> names it.</param>
/// <param name="Name">What its maker calls it.</param>
/// <param name="Kind">Whether it has memory of its own, shares the computer's, or is the processor playing a card.</param>
/// <param name="Bytes">Its memory.</param>
/// <param name="WhyNot">Why nothing can be computed on it; null where it can.</param>
internal sealed record CardInfo(int Number, string Name, VkPhysicalDeviceType Kind, ulong Bytes, bool TellsItsBudget, string? WhyNot, VkPhysicalDevice Device);

/// <summary>The graphics cards of this computer, as its Vulkan drivers tell of them.</summary>
internal sealed unsafe class VulkanCards : IDisposable
{
    private readonly VkInstanceApi _api;

    private VulkanCards(VkInstanceApi api, ImmutableArray<CardInfo> cards) => (_api, Cards) = (api, cards);

    /// <summary>In the driver's order.</summary>
    public ImmutableArray<CardInfo> Cards { get; }

    /// <summary>The cards, or null and why there are none to ask about.</summary>
    public static VulkanCards? Find(out string? whyNot)
    {
        whyNot = null;
        if (vkInitialize() != VkResult.Success)
        {
            whyNot = "no Vulkan on this computer";
            return null;
        }
        VkApplicationInfo application = new() { apiVersion = VkVersion.Version_1_2 };
        VkInstanceCreateInfo info = new() { pApplicationInfo = &application };
        var result = vkCreateInstance(&info, null, out var instance);
        if (result != VkResult.Success)
        {
            whyNot = $"Vulkan does not start ({result})";
            return null;
        }

        var api = GetApi(instance);
        uint count = 0;
        api.vkEnumeratePhysicalDevices(&count, null);
        var devices = new VkPhysicalDevice[count];
        fixed (VkPhysicalDevice* p = devices)
        {
            api.vkEnumeratePhysicalDevices(&count, p);
        }
        var cards = ImmutableArray.CreateBuilder<CardInfo>((int)count);
        for (var i = 0; i < (int)count; i++)
        {
            cards.Add(Describe(api, i, devices[i]));
        }
        return new VulkanCards(api, cards.MoveToImmutable());
    }

    private static CardInfo Describe(VkInstanceApi api, int number, VkPhysicalDevice device)
    {
        api.vkGetPhysicalDeviceProperties(device, out var properties);
        var name = new string((sbyte*)properties.deviceName);
        ulong bytes = 0;
        api.vkGetPhysicalDeviceMemoryProperties(device, out var memory);
        for (var i = 0; i < (int)memory.memoryHeapCount; i++)
        {
            if ((memory.memoryHeaps[i].flags & VkMemoryHeapFlags.DeviceLocal) != 0)
            {
                bytes = Math.Max(bytes, memory.memoryHeaps[i].size);
            }
        }

        if (properties.apiVersion < VkVersion.Version_1_2)
        {
            return new CardInfo(number, name, properties.deviceType, bytes, false, "its driver is older than Vulkan 1.2", device);
        }
        VkPhysicalDeviceVulkan12Features features = new();
        VkPhysicalDeviceFeatures2 asked = new() { pNext = &features };
        api.vkGetPhysicalDeviceFeatures2(device, &asked);
        return new CardInfo(number, name, properties.deviceType, bytes, Tells(api, device), features.bufferDeviceAddress ? null : "its driver gives programs no addresses", device);
    }

    private static bool Tells(VkInstanceApi api, VkPhysicalDevice device)
    {
        uint count = 0;
        api.vkEnumerateDeviceExtensionProperties(device, null, &count, null);
        var extensions = new VkExtensionProperties[count];
        fixed (VkExtensionProperties* p = extensions)
        {
            api.vkEnumerateDeviceExtensionProperties(device, null, &count, p);
            for (var i = 0; i < (int)count; i++)
            {
                if (new ReadOnlySpan<byte>(p[i].extensionName, 256).StartsWith("VK_EXT_memory_budget\0"u8))
                {
                    return true;
                }
            }
        }
        return false;
    }

    /// <summary>Opens <paramref name="card"/>, which has to be let go of before these are.</summary>
    public Card Open(CardInfo card) => new(_api, card);

    public void Dispose() => _api.vkDestroyInstance();
}
