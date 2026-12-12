using System;
using System.Collections.Generic;
using System.IO;
using Console.Lib;
using DIR.Lib;
using Shouldly;
using TianWen.Cli.Tui;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// The live-session tab's progress row and polar gauge rows (tianwen#2710), painted by a <see cref="ScrollableList{T}"/>
/// into a <see cref="CellBuffer"/> in memory and read back as cells: the meter and gauge are Fill leaves the row
/// paints through Console.Lib's hook, the text beside them is unchanged, and nothing lands in the scrollbar column.
/// </summary>
public class TuiLiveSessionMeterTests
{
    private const int Width = 60;
    private static readonly int BarX = "Capturing: ".Length;
    private const int GaugeX = 7;
    private const int GaugeWidth = 21;

    private sealed class ListViewport(CellBuffer buffer, int width, int height, ColorMode mode) : ITerminalViewport
    {
        public (int Column, int Row) Offset => (0, 0);
        public (int Width, int Height) Size => (width, height);
        public TermCell CellSize => new(10, 20);
        public ColorMode ColorMode => mode;
        public void SetCursorPosition(int left, int top) => buffer.MoveTo(left, top);
        public void Write(string text) => buffer.Write(text);
        public void WriteLine(string? text = null) { }
        public void Flush() { }
        public Stream OutputStream => Stream.Null;
        public void SetCaret(int column, int row, CaretStyle style) { }
    }

    private static CellBuffer Paint(IReadOnlyList<InfoRowItem> rows, int height, ColorMode mode, int width = Width)
    {
        var buffer = new CellBuffer { ColorMode = mode };
        buffer.Resize(width, height);
        new ScrollableList<InfoRowItem>(new ListViewport(buffer, width, height, mode)).Items(rows).Render();
        return buffer;
    }

    private static string Text(CellBuffer buffer, int y, int x0, int length)
    {
        var chars = new char[length];
        for (var i = 0; i < length; i++)
        {
            chars[i] = buffer.BackAt(x0 + i, y).Glyph;
        }

        return new string(chars);
    }

    public static TheoryData<ColorMode> Modes => new() { ColorMode.Sgr16, ColorMode.TrueColor };

    [Theory]
    [MemberData(nameof(Modes))]
    public void TheMeterIsEmptyAtZeroAndFullAtTheEnd(ColorMode mode)
    {
        var buffer = Paint([new ProgressRow("Capturing", 0, 10), new ProgressRow("Capturing", 10, 10)], 3, mode);

        Text(buffer, 0, BarX, 16).ShouldNotContain('█');
        Text(buffer, 1, BarX, 16).ShouldBe(new string('█', 16));
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void TheMeterFillsHalfAtMidAndChoosesAnEighthBlockBetweenCells(ColorMode mode)
    {
        var buffer = Paint([new ProgressRow("Capturing", 5, 10), new ProgressRow("Capturing", 3, 10)], 3, mode);

        Text(buffer, 0, BarX, 8).ShouldBe(new string('█', 8));
        Text(buffer, 0, BarX + 8, 8).ShouldNotContain('█');

        // 3 of 10 s is 4.8 of 16 cells: four full cells, then a partial block, then the track.
        Text(buffer, 1, BarX, 4).ShouldBe("████");
        "▏▎▍▌▋▊▉".ShouldContain(buffer.BackAt(BarX + 4, 1).Glyph);
        Text(buffer, 1, BarX + 5, 11).ShouldNotContain('█');
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void TheLabelAndTheNumbersBesideTheMeterAreUnchanged(ColorMode mode)
    {
        var buffer = Paint([new ProgressRow("Capturing", 5, 10)], 2, mode);

        Text(buffer, 0, 0, BarX).ShouldBe("Capturing: ");
        Text(buffer, 0, BarX + 16, 7).ShouldBe(" 5/10s ");
        buffer.BackAt(0, 0).Style.Foreground.ShouldBe(TuiRowPalette.Good.Foreground);
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void TheGaugeNeedleSitsAtTheCentrePlusTheScaledValue(ColorMode mode)
    {
        double[] arcmin = [0, 15, -15, 30, 45];
        var rows = new List<InfoRowItem>();
        foreach (var a in arcmin)
        {
            rows.Add(new ErrorGaugeRow("Az", a));
        }

        var buffer = Paint(rows, rows.Count, mode);
        for (var y = 0; y < arcmin.Length; y++)
        {
            var expected = 10 + (int)Math.Round(Math.Clamp(arcmin[y] / 30.0, -1, 1) * 10);
            for (var i = 0; i < GaugeWidth; i++)
            {
                var glyph = buffer.BackAt(GaugeX + i, y).Glyph;
                if (i == expected)
                {
                    glyph.ShouldBe('█', $"{arcmin[y]} arcmin: needle at cell {expected}");
                }
                else if (i == 10)
                {
                    glyph.ShouldBe('┼', $"{arcmin[y]} arcmin: centre tick");
                }
                else
                {
                    glyph.ShouldBe('─', $"{arcmin[y]} arcmin: track at cell {i}");
                }
            }
        }
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void TheGaugeKeepsItsBracketsLabelAndSeverityColour(ColorMode mode)
    {
        var buffer = Paint([new ErrorGaugeRow("Az", 0.5), new ErrorGaugeRow("Alt", -3), new ErrorGaugeRow("Alt", 15)], 4, mode);

        Text(buffer, 0, 0, GaugeX).ShouldBe("  Az  [");
        Text(buffer, 1, 0, GaugeX).ShouldBe("  Alt [");
        Text(buffer, 0, GaugeX + GaugeWidth, 11).ShouldBe("] +0.5\u2032    ");
        Text(buffer, 1, GaugeX + GaugeWidth, 6).ShouldBe("] -3.0");

        buffer.BackAt(0, 0).Style.Foreground.ShouldBe(TuiRowPalette.Good.Foreground);
        buffer.BackAt(0, 1).Style.Foreground.ShouldBe(TuiRowPalette.Warn.Foreground);
        buffer.BackAt(0, 2).Style.Foreground.ShouldBe(TuiRowPalette.Error.Foreground);
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void NothingIsWrittenToTheScrollbarColumn(ColorMode mode)
    {
        InfoRowItem[] meters = [new ProgressRow("Capturing", 10, 10), new ErrorGaugeRow("Az", 45), new ErrorGaugeRow("Alt", -45), new ProgressRow("Capturing", 5, 10), new ErrorGaugeRow("Az", 0)];
        InfoRowItem[] plain = [.. Array.ConvertAll(meters, _ => (InfoRowItem)new BlankRow())];

        // Three visible rows of five: the list shows a scrollbar, which a row of blanks leaves exactly as the meters do.
        // The list is as narrow as the widest meter row (the gauge's 28 cells), so a meter that painted past its own
        // rect would land in the scrollbar column; at the wide Width it never reaches it and the test could not fail.
        const int narrow = GaugeX + GaugeWidth;
        var withMeters = Paint(meters, 3, mode, narrow);
        var withBlanks = Paint(plain, 3, mode, narrow);
        for (var y = 0; y < 3; y++)
        {
            withBlanks.BackAt(narrow - 1, y).Glyph.ShouldNotBe(' ', $"row {y}: the scrollbar is drawn in its column");
            withMeters.BackAt(narrow - 1, y).ShouldBe(withBlanks.BackAt(narrow - 1, y), $"row {y}");
        }
    }
}
