using System.Linq;

namespace TianWen.Hosting.Api;

/// <summary>
/// How a code of a pairing is written and typed (#2981), in one place: six digits, shown as <c>123 456</c>, and counted
/// with or without the space.
/// </summary>
public static class PairingCode
{
    /// <summary>The digits of a code.</summary>
    public const int Digits = 6;

    /// <summary>A code of six digits as both screens show it, <c>123 456</c>.</summary>
    public static string Spaced(string code) => code.Length == Digits ? $"{code[..3]} {code[3..]}" : code;

    /// <summary>What was typed, without the spaces and hyphens a person puts between its digits.</summary>
    public static string Bare(string typed) => string.Concat(typed.Where(static c => c is not (' ' or '-')));

    /// <summary>Whether <paramref name="typed"/> is a whole code.</summary>
    public static bool IsWhole(string typed)
    {
        var bare = Bare(typed);
        return bare.Length == Digits && bare.All(char.IsAsciiDigit);
    }
}
