namespace TianWen.UI.Abstractions;

/// <summary>A text in a column of so many letters: whole where it fits, else cut with an ellipsis, so that a cut is seen as one.</summary>
internal static class ColumnText
{
    public static string Of(string text, int letters) => text.Length <= letters ? text : text[..(letters - 1)].TrimEnd() + "\u2026";
}
