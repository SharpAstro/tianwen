using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;

namespace TianWen.Lib.Imaging.Stacking;

/// <summary>What kind of device a <see cref="ComputeDevice"/> names.</summary>
public enum ComputeDeviceKind
{
    /// <summary>The best graphics card where there is one that will do, else the processor.</summary>
    Auto,

    /// <summary>The processor, whatever cards there are.</summary>
    Processor,

    /// <summary>A graphics card, and nothing without it.</summary>
    Card,
}

/// <summary>
/// What a stack's heaviest sums are worked out on, in the words RC-Astro uses for the same: <c>auto</c>, <c>cpu</c>, <c>gpu</c> (the best card), <c>gpu0</c>, <c>gpu1</c>; and a part of a card's
/// name, for nobody remembers the numbers. <b>It decides how long a stack takes and nothing else</b>: every device gives the same picture to the bit, so it is no part of a step's key.
/// </summary>
/// <param name="Kind">What kind.</param>
/// <param name="Number">Which card; null for any.</param>
/// <param name="Name">A part of the card's name; null for any.</param>
public readonly record struct ComputeDevice(ComputeDeviceKind Kind, int? Number = null, string? Name = null)
{
    /// <summary>The best card where one will do, else the processor.</summary>
    public static ComputeDevice Auto => default;

    /// <summary>The processor.</summary>
    public static ComputeDevice Processor => new(ComputeDeviceKind.Processor);

    /// <summary>What <paramref name="text"/> names.</summary>
    public static ComputeDevice Parse(string text)
    {
        var word = text.Trim();
        return word.ToLowerInvariant() switch
        {
            "auto" or "" => Auto,
            "cpu" => Processor,
            "gpu" => new ComputeDevice(ComputeDeviceKind.Card),
            ['g', 'p', 'u', .. var number] when int.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out var which) => new ComputeDevice(ComputeDeviceKind.Card, Number: which),
            _ => new ComputeDevice(ComputeDeviceKind.Card, Name: word),
        };
    }

    /// <summary>The word that <see cref="Parse"/> reads.</summary>
    public override string ToString() => Kind switch
    {
        ComputeDeviceKind.Auto => "auto",
        ComputeDeviceKind.Processor => "cpu",
        _ => Name ?? string.Create(CultureInfo.InvariantCulture, $"gpu{Number}"),
    };
}

/// <summary>
/// This computer's graphics cards, as far as the stacker computes on them. TianWen.Lib talks to none itself: a host that wants them registers <c>TianWen.Compute</c>, and one that does not stacks on
/// the processor.
/// </summary>
public interface IGraphicsCards
{
    /// <summary>The cards, one line for each, and what <c>auto</c> would take.</summary>
    ImmutableArray<string> Describe();

    /// <summary>
    /// The card that <paramref name="device"/> names, once it has shown on a few small frames that it adds up as the processor does; null, and why in <paramref name="whyNot"/>, where there is none
    /// such.
    /// </summary>
    bool TryChoose(ComputeDevice device, [NotNullWhen(true)] out IGraphicsCard? card, [NotNullWhen(false)] out string? whyNot);
}

/// <summary>A graphics card that computes for the stacker.</summary>
public interface IGraphicsCard
{
    /// <summary>What a person knows it by.</summary>
    string Name { get; }

    /// <summary>Has it add the frames of a drizzle up; null, and why in <paramref name="whyNot"/>, where it has too little memory for that.</summary>
    internal IDrizzleAdder? TryDrizzle(int canvasWidth, int canvasHeight, float halfDrop, IReadOnlyList<DrizzleClip?> clips, out string? whyNot);
}

/// <summary>A device that was adding a drizzle up gave up: a driver that was reset, memory that was taken away. The frames are still there, and another device can start over.</summary>
internal sealed class DrizzleAdderException(string message, Exception inner) : Exception(message, inner);
