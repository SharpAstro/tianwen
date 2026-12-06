namespace TianWen.UI.Abstractions;

/// <summary>How a window's taskbar button (the dock or launcher entry elsewhere) shows the work going on.</summary>
public enum WindowProgressKind
{
    /// <summary>No work going: the button is plain.</summary>
    None,

    /// <summary>Work going whose share done is not known: the button pulses.</summary>
    Indeterminate,

    /// <summary>Work going with a known share done: the button fills to <see cref="WindowProgress.Value"/>.</summary>
    Normal,
}

/// <summary>What a window's taskbar button shows: the kind, and the share done in [0, 1] for <see cref="WindowProgressKind.Normal"/>.</summary>
/// <param name="Kind">Plain, pulsing or filling.</param>
/// <param name="Value">The share done, in [0, 1]; 0 unless <paramref name="Kind"/> is <see cref="WindowProgressKind.Normal"/>.</param>
public readonly record struct WindowProgress(WindowProgressKind Kind, float Value)
{
    /// <summary>No work going.</summary>
    public static WindowProgress None { get; } = new(WindowProgressKind.None, 0f);
}
