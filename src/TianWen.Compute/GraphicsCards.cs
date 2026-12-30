using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq;
using Microsoft.Extensions.Logging;
using TianWen.Lib.Imaging.Stacking;
using Vortice.Vulkan;

namespace TianWen.Compute;

/// <summary>This computer's graphics cards for the stacker. Nothing is asked of a driver before the first question.</summary>
internal sealed class GraphicsCards(ILogger<GraphicsCards>? logger = null) : IGraphicsCards, IDisposable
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

        if (Choose(found.Cards, device, info => Unfit(found, info), logger, out whyNot) is not { } chosen)
        {
            return false;
        }
        card = new GraphicsCard(found, chosen);
        return true;
    }

    /// <summary>
    /// The first of <paramref name="cards"/> that <paramref name="device"/> names and <paramref name="unfit"/> has nothing against; null, and why in <paramref name="whyNot"/>, where there is none.
    /// A card that was passed over for another is said in the log, for the caller hears only which one was taken.
    /// </summary>
    internal static CardInfo? Choose(ImmutableArray<CardInfo> cards, ComputeDevice device, Func<CardInfo, string?> unfit, ILogger? logger, out string? whyNot)
    {
        var reasons = new List<string>();
        // The strongest first: a card with memory of its own before the part of a processor, whatever number either has, and the one with more memory of two alike.
        foreach (var info in cards.Where(info => IsNamedBy(info, device)).OrderBy(static info => info.Kind switch
        {
            VkPhysicalDeviceType.DiscreteGpu => 0,
            VkPhysicalDeviceType.IntegratedGpu => 1,
            VkPhysicalDeviceType.Cpu => 3,
            _ => 2,
        }).ThenByDescending(static info => info.Bytes).ThenBy(static info => info.Number))
        {
            // The processor playing a card is slower than the processor: only somebody who names it wants it.
            var why = info.Kind == VkPhysicalDeviceType.Cpu && device is { Number: null, Name: null } ? "it is played by the processor" : unfit(info);
            if (why is null)
            {
                if (reasons.Count > 0)
                {
                    logger?.LogWarning("gpu{Number}, {Name}, is taken; passed over: {Reasons}", info.Number, info.Name, string.Join("; ", reasons));
                }
                whyNot = null;
                return info;
            }
            reasons.Add($"gpu{info.Number}, {info.Name}: {why}");
        }

        whyNot = reasons.Count > 0 ? string.Join("; ", reasons)
            : cards.IsEmpty ? "there is no graphics card"
            : $"no graphics card is {device}, there {(cards.Length == 1 ? "is" : "are")} {string.Join(" and ", cards.Select(static info => $"gpu{info.Number}, {info.Name}"))}";
        return null;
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
internal sealed class GraphicsCard(VulkanCards cards, CardInfo info, Func<Card, int, int, float, IReadOnlyList<DrizzleClip?>, IDrizzleAdder>? make = null) : IGraphicsCard
{
    // What makes the adder of an opened card. The card is its own from the call on, and it lets go of it where it throws; a test hands one that does.
    private readonly Func<Card, int, int, float, IReadOnlyList<DrizzleClip?>, IDrizzleAdder> _make =
        make ?? (static (card, width, height, halfDrop, clips) => new CardDrizzle(card, width, height, halfDrop, clips));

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
                // Handed over before the call, not after it: where it throws it has let go of the card already, and the finally below must not do so again.
                var handed = card;
                card = null;
                return _make(handed, canvasWidth, canvasHeight, halfDrop, clips);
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
