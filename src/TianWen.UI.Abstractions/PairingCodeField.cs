using System;
using DIR.Lib;
using TianWen.Hosting.Api;

namespace TianWen.UI.Abstractions;

/// <summary>
/// The field a code of a pairing is typed into (#2981), on every screen that takes one: digits and the space between their
/// halves go in, six digits at most, and Enter sends a whole code and leaves the field empty. An Enter on anything less
/// does nothing, and neither does one while nothing takes the code (<see cref="Send"/>), which stays typed. Escape is the field's cancel, and what that means is the screen's.
/// </summary>
public sealed class PairingCodeField
{
    public PairingCodeField()
    {
        Input.OnTextChanged = _ => KeepTheCode();
        Input.OnKeyOverride = key => key == TextInputKey.Enter && SendWhole();
        Input.OnCancel = () => Cancel?.Invoke();
    }

    /// <summary>The field itself, which a layout declares and the focus is given to.</summary>
    public TextInputState Input { get; } = new TextInputState { Placeholder = PairingCode.Spaced("123456") };

    /// <summary>Takes a whole code, without its space; set by the screen that draws the field.</summary>
    public Action<string>? Send { get; set; }

    /// <summary>What Escape in the field does; set by the screen that draws it.</summary>
    public Action? Cancel { get; set; }

    /// <summary>Empties the field.</summary>
    public void Clear() => Input.Clear();

    /// <summary>One typed character, for a terminal, whose keys bring their characters and no field has the keyboard.</summary>
    public void Type(char c) => TextInputInteraction.HandleText(Input, c.ToString());

    /// <summary>Takes back what was typed last.</summary>
    public void Backspace()
    {
        Input.HandleKey(TextInputKey.Backspace);
        Input.OnTextChanged?.Invoke(Input.Text);
    }

    /// <summary>Sends a whole code, as Enter in the field does.</summary>
    public void Enter() => SendWhole();

    // Consumed whether or not it sends: an Enter on half a code must reach nothing else either.
    private bool SendWhole()
    {
        if (PairingCode.IsWhole(Input.Text) && Send is { } send)
        {
            var code = PairingCode.Bare(Input.Text);
            Input.Clear();
            send(code);
        }
        return true;
    }

    // Typed or pasted, only what a code is written with stays: six digits at most, and one space.
    private void KeepTheCode()
    {
        var text = Input.Text;
        var kept = new System.Text.StringBuilder(text.Length);
        var (digits, space, before) = (0, false, 0);
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            var keep = char.IsAsciiDigit(c) ? digits < PairingCode.Digits : c is ' ' && !space && digits > 0 && digits < PairingCode.Digits;
            if (!keep)
            {
                continue;
            }
            digits += c is ' ' ? 0 : 1;
            space |= c is ' ';
            kept.Append(c);
            before += i < Input.CursorPos ? 1 : 0;
        }
        if (kept.Length != text.Length)
        {
            Input.Text = kept.ToString();
            Input.CursorPos = before;
        }
    }
}
