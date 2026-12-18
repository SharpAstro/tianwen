using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Console.Lib;
using DIR.Lib;
using SharpAstro.Raster;
using TianWen.Cli.Tui;
using TianWen.Lib.Devices;
using TianWen.Lib.Sequencing.PolarAlignment;
using TianWen.UI.Abstractions;
using Shouldly;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// The TUI live-session tab painted into a <see cref="CellBuffer"/> (in memory, on the fake clock) in its preview
/// capture state and its polar-alignment mode, at 80x24 and 160x48, in Sgr16 and TrueColor. The capture is kept as
/// <c>Data/TuiLiveSession.capture.md</c>: the screen text of each state and size, then per colour mode the colour
/// pairs of the bar and gauge cells and of the text beside them with their WCAG contrast ratio and the threshold
/// the cell meter of tianwen#2710 holds. This golden is the AFTER of that issue (Console.Lib's CellMeter and CellGauge
/// in place of the hand-rolled block bar and [---|---#---] gauge, whose capture is in the history of this file).
/// Every ratio is asserted against its threshold.
/// </summary>
[Collection("UI")]
public class TuiLiveSessionCaptureTests(ITestOutputHelper output)
{
    private const string GoldenName = "TianWen.Lib.Tests.Data.TuiLiveSession.capture.md";

    private static readonly DateTimeOffset Now = new(2026, 12, 12, 21, 0, 0, TimeSpan.Zero);

    private const double RadPerArcmin = Math.PI / (180.0 * 60.0);

    /// <summary>A terminal whose cells land in a <see cref="CellBuffer"/>, so the screen reads back as text and colours.</summary>
    private sealed class BufferTerminal : IVirtualTerminal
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

    private enum Kind { Preview, Polar }

    private sealed record Case(string Name, Kind Kind, double Value);

    private static readonly Case[] Cases =
    [
        new("Preview capture 0 of 10 s", Kind.Preview, 0),
        new("Preview capture 5 of 10 s", Kind.Preview, 5),
        new("Preview capture 10 of 10 s", Kind.Preview, 10),
        new("Polar error 0 / 0 arcmin", Kind.Polar, 0),
        new("Polar error +15 / -15 arcmin", Kind.Polar, 15),
        new("Polar error +30 / -30 arcmin", Kind.Polar, 30),
        new("Polar error +45 / -45 arcmin", Kind.Polar, 45),
    ];

    private static readonly (int Width, int Height)[] Sizes = [(80, 24), (160, 48)];

    private static readonly ColorMode[] Modes = [ColorMode.Sgr16, ColorMode.TrueColor];

    private sealed record Measure(string What, RGBAColor32 Ink, RGBAColor32 Background, double Threshold)
    {
        public double Ratio => RGBAColor32.ContrastRatio(Ink, Background);
    }

    private sealed record Shot(IReadOnlyList<string> Rows, IReadOnlyList<Measure> Measures);

    private static Shot Paint(Case c, int width, int height, ColorMode mode)
    {
        var clock = new FakeTimeProviderWrapper(Now);
        var contexts = new ViewContexts();
        var none = NoneDevice.Instance.DeviceUri;
        var data = new ProfileData(Mount: none, Guider: none,
            OTAs: [new OTAData("Esprit", 1000, Camera: none, Cover: null, Focuser: null, FilterWheel: null, PreferOutwardFocus: null, OutwardIsPositive: null)]);
        var app = new GuiAppState { ActiveProfile = new Profile(Guid.Parse("00000000-0000-0000-0000-000000002710"), "Capture", data) };
        var live = contexts.Local.LiveSession;

        if (c.Kind == Kind.Preview)
        {
            live.ResizePreviewArrays(1);
            live.PreviewCapturing[0] = true;
            live.PreviewExposureDuration[0] = TimeSpan.FromSeconds(10);
            live.PreviewCaptureStart[0] = Now - TimeSpan.FromSeconds(c.Value);
        }
        else
        {
            live.Mode = LiveSessionMode.PolarAlign;
            live.PolarPhase = PolarAlignmentPhase.Refining;
            live.LastPolarSolve = new LiveSolveResult(
                StarsMatched: 42, ExposureUsed: TimeSpan.FromMilliseconds(800), FitsPath: null,
                AzErrorRad: c.Value * RadPerArcmin, AltErrorRad: -c.Value * RadPerArcmin,
                SmoothedAzErrorRad: c.Value * RadPerArcmin, SmoothedAltErrorRad: -c.Value * RadPerArcmin,
                IsSettled: false, IsAligned: false, ConsecutiveFailedSolves: 0,
                AxisJ2000: default, Overlay: null);
        }

        var terminal = new BufferTerminal(width, height, mode);
        var tab = new TuiLiveSessionTab(app, contexts, terminal, clock, new SignalBus());
        tab.Attach(terminal);
        tab.Render();

        var buffer = terminal.Buffer;
        var rows = Enumerable.Range(0, height)
            .Select(y => string.Concat(Enumerable.Range(0, width).Select(x => buffer.BackAt(x, y).Glyph)).TrimEnd())
            .ToList();
        while (rows.Count > 0 && rows[^1].Length == 0)
        {
            rows.RemoveAt(rows.Count - 1);
        }

        return new Shot(rows, c.Kind == Kind.Preview ? PreviewMeasures(buffer, rows) : PolarMeasures(buffer, rows));
    }

    private static Cell At(CellBuffer buffer, int x, int y) => buffer.BackAt(x, y);

    private static (int X, int Y) Find(IReadOnlyList<string> rows, string text, int fromColumn = 0)
    {
        for (var y = 0; y < rows.Count; y++)
        {
            var x = rows[y].IndexOf(text, fromColumn, StringComparison.Ordinal);
            if (x >= 0)
            {
                return (x, y);
            }
        }

        throw new InvalidOperationException($"'{text}' is not on the screen");
    }

    /// <summary>The worst pair over the cells of <paramref name="length"/> glyphs at (x, y): what a reader finds hardest to read.</summary>
    private static Measure Worst(CellBuffer buffer, string what, int x, int y, int length, double threshold)
    {
        Measure? worst = null;
        for (var i = 0; i < length; i++)
        {
            var cell = At(buffer, x + i, y);
            if (cell.Glyph == ' ')
            {
                continue;
            }

            var m = new Measure(what, cell.Style.Foreground, cell.Style.Background, threshold);
            if (worst is null || m.Ratio < worst.Ratio)
            {
                worst = m;
            }
        }

        return worst ?? throw new InvalidOperationException($"{what}: no inked cell");
    }

    private static Measure? Glyph(CellBuffer buffer, string what, IReadOnlyList<string> rows, int y, int x0, char glyph, double threshold)
    {
        var x = rows[y].IndexOf(glyph, x0);
        if (x < 0)
        {
            return null;
        }

        var cell = At(buffer, x, y);
        return new Measure(what, cell.Style.Foreground, cell.Style.Background, threshold);
    }

    /// <summary>The length of the run of non-blank glyphs starting at <paramref name="x"/>, so a number is judged and the panel beside it is not.</summary>
    private static int TokenLength(string row, int x)
    {
        var end = row.IndexOf(' ', x);
        return (end < 0 ? row.Length : end) - x;
    }

    private static List<Measure> PreviewMeasures(CellBuffer buffer, IReadOnlyList<string> rows)
    {
        var (labelX, y) = Find(rows, "Capturing:");
        var barX = labelX + "Capturing: ".Length;
        var list = new List<Measure>();

        // The meter paints the fill as full blocks (ink = foreground) and the track as the cells' background.
        var fill = Glyph(buffer, "bar fill (full block)", rows, y, barX, '█', 3.0);
        var last = At(buffer, barX + 15, y);
        if (fill is not null && last.Glyph != '█')
        {
            list.Add(new Measure("bar fill ink against track", fill.Ink, last.Style.Background, 3.0));
        }

        // The empty part of the bar must show against the row it sits in (a control edge: 3:1).
        if (last.Glyph != '█')
        {
            list.Add(new Measure("bar track against row", last.Style.Background, At(buffer, labelX, y).Style.Background, 3.0));
        }

        list.Add(Worst(buffer, "label \"Capturing:\"", labelX, y, "Capturing:".Length, 4.5));
        var numberX = rows[y].IndexOf(' ', barX + 16) + 1;
        list.Add(Worst(buffer, "number (elapsed/total s)", numberX, y, TokenLength(rows[y], numberX), 4.5));
        return list;
    }

    private static List<Measure> PolarMeasures(CellBuffer buffer, IReadOnlyList<string> rows)
    {
        var list = new List<Measure>();
        foreach (var axis in new[] { "Az ", "Alt" })
        {
            var (x, y) = Find(rows, $"  {axis} [");
            var openX = x + $"  {axis} ".Length;
            // A glyph the needle covers (the centre at zero, the track at full scale) is simply absent from the screen.
            foreach (var (name, glyph) in new[] { ("needle", '█'), ("centre", '┼'), ("track", '─') })
            {
                if (Glyph(buffer, $"{axis.Trim()} {name}", rows, y, openX, glyph, 3.0) is { } m)
                {
                    list.Add(m);
                }
            }
            list.Add(Worst(buffer, $"{axis.Trim()} label", x + 2, y, axis.Trim().Length, 4.5));
            var closeX = rows[y].IndexOf(']', openX);
            list.Add(Worst(buffer, $"{axis.Trim()} number", closeX + 2, y, TokenLength(rows[y], closeX + 2), 4.5));
        }

        return list;
    }

    private static string Hex(RGBAColor32 c) => $"#{c.Red:x2}{c.Green:x2}{c.Blue:x2}";

    private static string Capture()
    {
        var sb = new StringBuilder();
        sb.Append("# TUI live session capture (the AFTER of tianwen#2710; the BEFORE, the hand-rolled block bar and gauge, is in this file's history)\n\n");
        sb.Append("The tab painted into a CellBuffer at a fixed instant. Text is the same in Sgr16 and TrueColor, so it is written once per state and size; ");
        sb.Append("each colour mode then lists the colour pairs the buffer recorded, with the WCAG contrast ratio and the threshold the cell meter holds. ");
        sb.Append("Every ratio is asserted against its threshold.\n");

        foreach (var c in Cases)
        {
            foreach (var (width, height) in Sizes)
            {
                var shots = Modes.ToDictionary(m => m, m => Paint(c, width, height, m));
                var text = shots[Modes[0]].Rows;
                foreach (var m in Modes.Skip(1))
                {
                    shots[m].Rows.SequenceEqual(text).ShouldBeTrue($"{c.Name} {width}x{height}: the text is the same in every colour mode");
                }

                sb.Append($"\n## {c.Name}, {width}x{height}\n\n```\n");
                foreach (var row in text)
                {
                    sb.Append(row).Append('\n');
                }

                sb.Append("```\n");
                foreach (var m in Modes)
                {
                    foreach (var measure in shots[m].Measures)
                    {
                        measure.Ratio.ShouldBeGreaterThanOrEqualTo(measure.Threshold, $"{c.Name} {width}x{height} {m}: {measure.What}");
                    }

                    sb.Append($"\n{m}\n\n| cell | ink | background | ratio | threshold |\n|---|---|---|---|---|\n");
                    foreach (var measure in shots[m].Measures)
                    {
                        sb.Append($"| {measure.What} | {Hex(measure.Ink)} | {Hex(measure.Background)} | {measure.Ratio:F2} | {measure.Threshold:F1} |\n");
                    }
                }
            }
        }

        return sb.ToString();
    }

    private static string Golden()
    {
        using var stream = typeof(TuiLiveSessionCaptureTests).Assembly.GetManifestResourceStream(GoldenName)
            ?? throw new InvalidOperationException($"the embedded golden {GoldenName} is missing");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd().Replace("\r\n", "\n");
    }

    [Fact]
    public void TheLiveSessionTabPaintsWhatTheGoldenKeeps()
    {
        var actual = Capture();
        output.WriteLine(actual);

        // Re-baselining: point this at the golden's path and run the test once, then read the diff.
        if (Environment.GetEnvironmentVariable("TIANWEN_WRITE_TUI_GOLDEN") is { Length: > 0 } target)
        {
            File.WriteAllText(target, actual, new UTF8Encoding(false));
        }

        var expected = Golden();
        if (expected == actual)
        {
            return;
        }

        var a = actual.Split('\n');
        var e = expected.Split('\n');
        var i = 0;
        while (i < a.Length && i < e.Length && a[i] == e[i])
        {
            i++;
        }

        Assert.Fail($"the capture differs from Data/TuiLiveSession.capture.md at line {i + 1}:\n  golden: {(i < e.Length ? e[i] : "<end>")}\n  actual: {(i < a.Length ? a[i] : "<end>")}\n"
            + "The whole actual capture is in the test output; re-baselining is a copy of it.");
    }
}
