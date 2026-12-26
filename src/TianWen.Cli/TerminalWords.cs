namespace TianWen.Cli;

/// <summary>
/// What a verb prints is words. Among them are names from elsewhere, a rig's, another application's, a file's cards, so a
/// control character is printed as a blank and the terminal acts on nothing in them. Line ends and tabs stay.
/// </summary>
internal static class TerminalWords
{
    public static string Of(string text)
    {
        var words = text.AsSpan();
        return words.IndexOfAnyInRange('\u0000', '\u001f') < 0 && words.IndexOfAnyInRange('\u007f', '\u009f') < 0
            ? text
            : string.Create(text.Length, text, static (to, from) =>
            {
                for (var i = 0; i < to.Length; i++)
                {
                    to[i] = from[i] switch
                    {
                        '\n' or '\t' => from[i],
                        // Alone it takes the terminal back to the start of the line, over what is there.
                        '\r' when i + 1 < from.Length && from[i + 1] is '\n' => '\r',
                        var c => char.IsControl(c) ? ' ' : c,
                    };
                }
            });
    }
}
