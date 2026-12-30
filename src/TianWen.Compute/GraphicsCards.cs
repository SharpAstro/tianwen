using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq;
using TianWen.Lib.Imaging.Stacking;
using Vortice.Vulkan;

namespace TianWen.Compute;

/// <summary>This computer's graphics cards for the stacker. Nothing is asked of a driver before the first question.</summary>
internal sealed class GraphicsCards : IGraphicsCards, IDisposable
{
    private readonly Lazy<(VulkanCards? Cards, string? WhyNone)> _found = new(static () => (VulkanCards.Find(out var whyNone), whyNone));

    // What a card's check found, null for one that adds up as the processor does: done once, for it takes a tenth of a second.
    private readonly ConcurrentDictionary<int, string?> _checked = new();

    /// <inheritdoc/>
    public ImmutableArray<string> Describe()
    {
        if (_found.Value is not ({ } found, _))
        {
            return [$"no graphics card: {_found.Value.WhyNone}"];
        }
        var auto = TryChoose(ComputeDevice.Auto, out var chosen, out _) ? (chosen as GraphicsCard)?.Number : null;
        return [.. found.Cards.Select(card => string.Create(CultureInfo.InvariantCulture,
            $"gpu{card.Number}  {card.Name}, {Kind(card)}, {card.Bytes / (double)(1 << 30):F1} GB{(Unfit(found, card) is { } why ? $" (not used: {why})" : "")}{(card.Number == auto ? "  <- auto" : "")}")),
            $"cpu   the processor{(auto is null ? "  <- auto" : "")}"];
    }

    private static string Kind(CardInfo card) => card.Kind switch
    {
        VkPhysicalDeviceType.DiscreteGpu => "with memory of its own",
        VkPhysicalDeviceType.IntegratedGpu => "part of the processor",
        VkPhysicalDeviceType.Cpu => "played by the processor",
        _ => "of another kind",
    };

    /// <inheritdoc/>
    public bool TryChoose(ComputeDevice device, [NotNullWhen(true)] out IGraphicsCard? card, [NotNullWhen(false)] out string? whyNot)
    {
        card = null;
        if (device.Kind == ComputeDeviceKind.Processor)
        {
            whyNot = "the processor was asked for";
            return false;
        }
        if (_found.Value is not ({ } found, _))
        {
            whyNot = _found.Value.WhyNone ?? "there is no graphics card";
            return false;
        }

        var reasons = new List<string>();
        // The strongest first: a card with memory of its own before the part of a processor, whatever number either has, and the one with more memory of two alike.
        foreach (var info in found.Cards.Where(info => IsNamedBy(info, device)).OrderBy(static info => info.Kind switch
        {
            VkPhysicalDeviceType.DiscreteGpu => 0,
            VkPhysicalDeviceType.IntegratedGpu => 1,
            VkPhysicalDeviceType.Cpu => 3,
            _ => 2,
        }).ThenByDescending(static info => info.Bytes).ThenBy(static info => info.Number))
        {
            // The processor playing a card is slower than the processor: only somebody who names it wants it.
            var why = info.Kind == VkPhysicalDeviceType.Cpu && device is { Number: null, Name: null } ? "it is played by the processor" : Unfit(found, info);
            if (why is null)
            {
                (card, whyNot) = (new GraphicsCard(found, info), null);
                return true;
            }
            reasons.Add($"gpu{info.Number}, {info.Name}: {why}");
        }

        whyNot = reasons.Count > 0 ? string.Join("; ", reasons)
            : found.Cards.IsEmpty ? "there is no graphics card"
            : $"no graphics card is {device}, there {(found.Cards.Length == 1 ? "is" : "are")} {string.Join(" and ", found.Cards.Select(static info => $"gpu{info.Number}, {info.Name}"))}";
        return false;
    }

    private static bool IsNamedBy(CardInfo card, ComputeDevice device)
        => (device.Number is not { } number || number == card.Number) && (device.Name is not { } name || card.Name.Contains(name, StringComparison.OrdinalIgnoreCase));

    /// <summary>Why nothing is computed on <paramref name="card"/>; null where it will do.</summary>
    private string? Unfit(VulkanCards cards, CardInfo card) => card.WhyNot ?? _checked.GetOrAdd(card.Number, _ => CardCheck.Fails(cards, card));

    /// <inheritdoc/>
    public void Dispose()
    {
        if (_found.IsValueCreated)
        {
            _found.Value.Cards?.Dispose();
        }
    }
}

/// <summary>One of them, chosen. Opened for each stack and let go of after it.</summary>
internal sealed class GraphicsCard(VulkanCards cards, CardInfo info) : IGraphicsCard
{
    /// <summary>Which one it is.</summary>
    public int Number => info.Number;

    /// <inheritdoc/>
    public string Name => $"gpu{info.Number}, {info.Name}";

    IDrizzleAdder? IGraphicsCard.TryDrizzle(int canvasWidth, int canvasHeight, float halfDrop, IReadOnlyList<DrizzleClip?> clips, out string? whyNot)
    {
        whyNot = null;
        Card? card = null;
        try
        {
            card = cards.Open(info);
            var (bytes, largest) = CardDrizzle.Needs(canvasWidth, canvasHeight, clips);
            if (card.HasRoomFor(bytes, largest))
            {
                var drizzle = new CardDrizzle(card, canvasWidth, canvasHeight, halfDrop, clips);
                card = null;
                return drizzle;
            }
            whyNot = string.Create(CultureInfo.InvariantCulture, $"too little free memory for the {bytes / 1e9:F1} GB this takes");
        }
        catch (VkException ex)
        {
            whyNot = ex.Message;
        }
        finally
        {
            card?.Dispose();
        }
        return null;
    }
}
