using System.Linq;

namespace TianWen.Hosting.Api;

/// <summary>
/// What one side of a pairing shows of what the other one calls itself, before both codes were right (#2981): its
/// computer's name, in the form one has, and nothing else. The form leaves no room for a sentence or a code, so whoever
/// sits at a screen reads only what that screen says for itself.
/// </summary>
public static class MachineNames
{
    /// <summary>What an asker that gives no computer name is called; its address stands beside it.</summary>
    public const string Unnamed = "a window";

    private const int LongestName = 63;

    private const int CodeDigits = 6;

    /// <summary>
    /// <paramref name="name"/> when it has the form of a computer's name: letters, digits, '-', '_' and '.', 63 at most,
    /// with fewer than six digits. Otherwise null.
    /// </summary>
    public static string? Shown(string? name) =>
        name is { Length: > 0 and <= LongestName }
        && name.All(static c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')
        && name.Count(char.IsAsciiDigit) < CodeDigits
            ? name
            : null;

    /// <summary>A code of six digits as both screens show it, <c>123 456</c>.</summary>
    public static string Spaced(string code) => code.Length == CodeDigits ? $"{code[..3]} {code[3..]}" : code;
}
