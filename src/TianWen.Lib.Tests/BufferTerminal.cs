using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Console.Lib;

namespace TianWen.Lib.Tests;

/// <summary>A terminal whose cells land in a <see cref="CellBuffer"/>, so the screen reads back as text and colours.</summary>
internal sealed class BufferTerminal : IVirtualTerminal
{
    private readonly int _width, _height;

    public BufferTerminal(int width, int height, ColorMode mode)
    {
        _width = width;
        _height = height;
        ColorMode = mode;
        Buffer = new CellBuffer { ColorMode = mode };
        Buffer.Resize(width, height);
    }

    public CellBuffer Buffer { get; }

    /// <summary>The screen as it was painted, one text for each row, without the blanks at its end.</summary>
    public string[] Rows() =>
        [.. Enumerable.Range(0, _height).Select(y => string.Concat(Enumerable.Range(0, _width).Select(x => Buffer.BackAt(x, y).Glyph)).TrimEnd())];

    public (int Column, int Row) Offset => (0, 0);
    public (int Width, int Height) Size => (_width, _height);
    public void SetCursorPosition(int left, int top) => Buffer.MoveTo(left, top);
    public void Write(string text) => Buffer.Write(text);
    public void WriteLine(string? text = null) { }
    public void Flush() { }
    public Stream OutputStream => Stream.Null;
    public TermCell CellSize => new(10, 20);
    public ColorMode ColorMode { get; }
    public Task InitAsync() => Task.CompletedTask;
    public ImageDisplayCapability ImageDisplayCapability => ImageDisplayCapability.NoColor;
    public bool HasSixelSupport => false;
    public bool HasColorSupport => true;
    public bool IsInputRedirected => false;
    public bool IsOutputRedirected => false;
    public void EnterAlternateScreen() => IsAlternateScreen = true;
    public bool IsAlternateScreen { get; private set; }
    public void Clear() { }
    public bool HasInput() => false;
    public ConsoleInputEvent TryReadInput() => throw new InvalidOperationException("no input in a capture");
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
