using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using Console.Lib;
using DIR.Lib;
using NSubstitute;
using Shouldly;
using TianWen.Cli.Tui;
using TianWen.Hosting.Dto;
using TianWen.Lib.Sequencing;
using TianWen.UI.Abstractions;
using Xunit;
using static TianWen.Lib.Tests.RemoteSessionMirrorDriveTests;

namespace TianWen.Lib.Tests;

/// <summary>
/// #2230: the TUI's Notifications tab draws DIR.Lib's list frame in cells from the shared adapter, read back here as text
/// off a virtual terminal. Its keys and its Clear behave as the GUI's list does.
/// </summary>
public class TuiNotificationsTabTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 12, 21, 15, 4, TimeSpan.Zero);

    /// <summary>A terminal whose writes land in a cell buffer, so a frame reads back as rows of text.</summary>
    private sealed class Screen
    {
        public CellBuffer Buffer { get; } = new() { ColorMode = ColorMode.TrueColor };
        public IVirtualTerminal Terminal { get; }

        public Screen(int columns, int rows)
        {
            Buffer.Resize(columns, rows);
            Terminal = Substitute.For<IVirtualTerminal>();
            Terminal.Size.Returns((columns, rows));
            Terminal.CellSize.Returns(new TermCell(8, 16));
            Terminal.ColorMode.Returns(ColorMode.TrueColor);
            Terminal.When(t => t.SetCursorPosition(Arg.Any<int>(), Arg.Any<int>())).Do(c => Buffer.MoveTo(c.ArgAt<int>(0), c.ArgAt<int>(1)));
            Terminal.When(t => t.Write(Arg.Any<string>())).Do(c => Buffer.Write(c.ArgAt<string>(0)));
        }

        public string Row(int row)
        {
            var text = new StringBuilder();
            for (var column = 0; column < Buffer.Width; column++)
            {
                text.Append(Buffer.BackAt(column, row).Glyph);
            }

            return text.ToString();
        }

        public string[] Rows() => [.. Enumerable.Range(0, Buffer.Height).Select(Row)];

        public string All() => string.Join("\n", Rows());
    }

    private static TuiNotificationsTab Open(Screen screen, GuiAppState app, ViewContexts views)
    {
        var tab = new TuiNotificationsTab(app, views);
        tab.Attach(screen.Terminal);
        tab.Render();
        return tab;
    }

    private static void Press(TuiTabBase tab, InputKey key, int times = 1)
    {
        for (var i = 0; i < times; i++)
        {
            tab.HandleInput(new InputEvent.KeyDown(key, InputModifier.None));
        }
    }

    private static GuiAppState App() => new() { SiteTimeZone = TimeSpan.Zero };

    private static NotificationDto Node(int minute, string message)
        => new() { Severity = "Info", Message = message, TimestampUtc = Now.AddMinutes(minute) };

    private static string[] MessageRows(Screen screen, string prefix)
        => [.. screen.Rows().Where(r => r.Contains(prefix, StringComparison.Ordinal))];

    [Fact]
    public void RowsAreNewestFirstWithTheTimeAndAMarkOnWarningAndError()
    {
        var screen = new Screen(80, 14);
        var app = App();
        app.RecordNotification(Now, NotificationSeverity.Info, "plain one");
        app.RecordNotification(Now.AddMinutes(1), NotificationSeverity.Warning, "guide star lost");
        app.RecordNotification(Now.AddMinutes(2), NotificationSeverity.Error, "mount fault");

        Open(screen, app, new ViewContexts());

        var rows = screen.Rows();
        var error = rows.Single(r => r.Contains("mount fault", StringComparison.Ordinal));
        var warn = rows.Single(r => r.Contains("guide star lost", StringComparison.Ordinal));
        var info = rows.Single(r => r.Contains("plain one", StringComparison.Ordinal));
        Array.IndexOf(rows, error).ShouldBeLessThan(Array.IndexOf(rows, warn));
        Array.IndexOf(rows, warn).ShouldBeLessThan(Array.IndexOf(rows, info));
        error.ShouldContain("21:17:04");
        warn.ShouldContain("21:16:04");
        info.ShouldContain("21:15:04");

        // The mark sits left of the time: something on a Warning and an Error row, nothing on an Info row.
        static string BeforeTime(string row) => row[..(row.IndexOf(':') - 2)].Trim(' ', '\u2502');
        BeforeTime(error).ShouldNotBeEmpty();
        BeforeTime(warn).ShouldNotBeEmpty();
        BeforeTime(info).ShouldBeEmpty();
    }

    [Fact]
    public void TheListHasItsHeadingAndClear()
    {
        var screen = new Screen(80, 14);
        var app = App();
        app.RecordNotification(Now, NotificationSeverity.Info, "x");

        Open(screen, app, new ViewContexts());

        var all = screen.All();
        all.ShouldContain("Notifications");
        all.ShouldContain("Clear");
        all.ShouldContain("C:clear");
    }

    [Fact]
    public void CEmptiesThisComputersNotes()
    {
        var screen = new Screen(80, 14);
        var app = App();
        app.RecordNotification(Now, NotificationSeverity.Info, "first");
        app.RecordNotification(Now.AddMinutes(1), NotificationSeverity.Info, "second");
        var tab = Open(screen, app, new ViewContexts());
        MessageRows(screen, "first").ShouldNotBeEmpty();

        Press(tab, InputKey.C);
        tab.Render();

        app.Notifications.ShouldBeEmpty();
        screen.All().ShouldNotContain("first");
        screen.All().ShouldNotContain("second");
    }

    [Fact]
    public void AClickOnClearRunsTheSameClear()
    {
        var screen = new Screen(80, 14);
        var app = App();
        app.RecordNotification(Now, NotificationSeverity.Info, "first");
        var tab = Open(screen, app, new ViewContexts());
        var clearRow = Array.FindIndex(screen.Rows(), r => r.Contains("Clear", StringComparison.Ordinal));
        var clearColumn = screen.Row(clearRow).IndexOf("Clear", StringComparison.Ordinal);

        // A mouse position is in pixels; the terminal's cell is 8 x 16.
        tab.HandleInput(new InputEvent.MouseUp(clearColumn * 8 + 4, clearRow * 16 + 8, MouseButton.Left));
        tab.Render();

        app.Notifications.ShouldBeEmpty();
    }

    [Fact]
    public void OnARigsViewCHidesTheRigsNotesAndALaterNoteShows()
    {
        var screen = new Screen(80, 14);
        var app = App();
        app.RecordNotification(Now, NotificationSeverity.Info, "own note");
        var views = new ViewContexts();
        var rig = views.GetOrAddRemote("node-a", "Observatory Pi");
        var (mirror, _) = BuildMirror(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        rig.Mirror = mirror;
        mirror.MergeNotes([Node(1, "rig one"), Node(2, "rig two")]);
        views.Activate(rig);
        var tab = Open(screen, app, views);
        screen.All().ShouldContain("Observatory Pi");
        screen.All().ShouldContain("rig two");
        screen.All().ShouldContain("C:clear");

        Press(tab, InputKey.C);
        tab.Render();

        screen.All().ShouldNotContain("rig one");
        screen.All().ShouldNotContain("rig two");
        app.Notifications.ShouldHaveSingleItem("a rig's clear leaves this computer's own notes alone");

        mirror.MergeNotes([Node(3, "rig later")]);
        tab.Render();

        screen.All().ShouldContain("rig later");
        screen.All().ShouldNotContain("rig one");
    }

    [Fact]
    public void EndReachesTheOldestRowAndPageDownMovesAPage()
    {
        var screen = new Screen(80, 10);
        var app = App();
        for (var i = 0; i < 30; i++)
        {
            app.RecordNotification(Now.AddMinutes(i), NotificationSeverity.Info, $"note {i:00}");
        }

        var tab = Open(screen, app, new ViewContexts());
        screen.All().ShouldContain("note 29");
        screen.All().ShouldNotContain("note 00");

        Press(tab, InputKey.PageDown);
        tab.Render();
        var firstAfterPage = screen.Rows().First(r => r.Contains("note ", StringComparison.Ordinal));
        firstAfterPage.ShouldNotContain("note 29");
        tab.ListScrollOffset.ShouldBeGreaterThan(1);

        Press(tab, InputKey.End);
        tab.Render();
        screen.All().ShouldContain("note 00");
        screen.All().ShouldNotContain("note 29");

        Press(tab, InputKey.Home);
        tab.Render();
        screen.All().ShouldContain("note 29");
        tab.ListScrollOffset.ShouldBe(0);
    }

    [Fact]
    public void UpAndTheWheelUpMoveTowardTheNewestAndDownAndTheWheelDownTowardTheOldest()
    {
        var screen = new Screen(80, 10);
        var app = App();
        for (var i = 0; i < 30; i++)
        {
            app.RecordNotification(Now.AddMinutes(i), NotificationSeverity.Info, $"note {i:00}");
        }

        var tab = Open(screen, app, new ViewContexts());
        tab.ListScrollOffset.ShouldBe(0);

        Press(tab, InputKey.Down);
        Press(tab, InputKey.Down);
        tab.ListScrollOffset.ShouldBe(2, "Down moves toward the oldest");
        Press(tab, InputKey.Up);
        tab.ListScrollOffset.ShouldBe(1, "Up moves back toward the newest");

        tab.HandleInput(new InputEvent.Scroll(-1, 4f, 4f));
        var afterWheelDown = tab.ListScrollOffset;
        afterWheelDown.ShouldBeGreaterThan(1, "the wheel turned down moves toward the oldest");
        tab.HandleInput(new InputEvent.Scroll(1, 4f, 4f));
        tab.ListScrollOffset.ShouldBeLessThan(afterWheelDown, "the wheel turned up moves toward the newest");
    }

    [Fact]
    public void AtEightyColumnsALongMessageEndsInAnEllipsisInsideItsRow()
    {
        var screen = new Screen(80, 12);
        var app = App();
        app.RecordNotification(Now, NotificationSeverity.Info, "Meridian flip done: " + new string('x', 200) + " END");

        Open(screen, app, new ViewContexts());

        var row = MessageRows(screen, "Meridian flip done").ShouldHaveSingleItem();
        row.ShouldContain("…");
        row.ShouldNotContain("END");
        screen.Rows().Count(r => r.Contains("Meridian", StringComparison.Ordinal)).ShouldBe(1, "one line, never wrapped");
    }

    [Fact]
    public void ALongChineseMessageWrapsWithItsTimeAndMarkOnTheFirstLine()
    {
        const string message = "望远镜已经停在安全位置，导星相机失去连接，程序正在重新打开设备并等待它回应。请检查电缆和电源。";
        var screen = new Screen(40, 20);
        var app = App();
        app.RecordNotification(Now, NotificationSeverity.Warning, message);

        Open(screen, app, new ViewContexts());

        // A wide glyph takes two cells; what is read of a row is its Chinese and the marks that go with it.
        static string Chinese(string row) => new([.. row.Where(c => c >= 0x3000)]);
        var rows = screen.Rows();
        var lines = rows.Where(r => Chinese(r).Length > 0).ToArray();
        lines.Length.ShouldBeGreaterThan(1, "the message is wider than the row");
        string.Concat(lines.Select(Chinese)).ShouldBe(message);
        lines[0].ShouldContain("21:15:04");
        lines.Skip(1).ShouldAllBe(r => !r.Contains("21:15:04", StringComparison.Ordinal));
    }
}
