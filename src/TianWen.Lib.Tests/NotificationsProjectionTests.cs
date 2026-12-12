using System;
using System.Linq;
using Console.Lib;
using DIR.Lib;
using Shouldly;
using TianWen.Hosting.Dto;
using TianWen.Lib.Sequencing;
using TianWen.UI.Abstractions;
using Xunit;
using DirNotificationsLayout = DIR.Lib.Notifications.NotificationsLayout;
using DirSeverity = DIR.Lib.Notifications.NotificationSeverity;
using static TianWen.Lib.Tests.RemoteSessionMirrorDriveTests;

namespace TianWen.Lib.Tests;

/// <summary>
/// #2230: one adapter keeps DIR.Lib's notification feed in step with the notes of the view on show, and its rows are this
/// repo's own (a severity mark as well as a colour, the time as HH:mm:ss in the site zone).
/// </summary>
public class NotificationsProjectionTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 12, 21, 15, 4, TimeSpan.Zero);

    private static GuiAppState App() => new() { SiteTimeZone = TimeSpan.FromHours(10) };

    private static NotificationDto Node(int minute, string message, string severity = "Info")
        => new() { Severity = severity, Message = message, TimestampUtc = Now.AddMinutes(minute) };

    private static Layout.ArrangedNode<int>[] Arranged(NotificationSeverity severity)
    {
        var row = NotificationsProjection.BuildRow(new NotificationEntry(Now, severity, "Something happened"), TimeSpan.FromHours(10));
        return Layout.Engine.Arrange(row, new Rect<int>(0, 0, 800, 32), CellMeasureContext.PixelAuthored).ToArray();
    }

    private static int MarkCount(Layout.ArrangedNode<int>[] arranged)
        => arranged.Count(a => a.Node is Layout.Node.Leaf { Content: Layout.Content.Icon });

    private static int TimeX(Layout.ArrangedNode<int>[] arranged)
        => arranged.Single(a => a.Node is Layout.Node.Leaf { Content: Layout.Content.Text { Value: "07:15:04" } }).Bounds.X;

    [Fact]
    public void TheHistoryIsNewestFirstAndEveryEntryIsInIt()
    {
        var app = App();
        app.RecordNotification(Now, NotificationSeverity.Info, "first");
        app.RecordNotification(Now.AddMinutes(1), NotificationSeverity.Warning, "second");
        app.RecordNotification(Now.AddMinutes(2), NotificationSeverity.Error, "third");
        var projection = new NotificationsProjection();

        projection.Sync(new ViewContexts().Local, app);

        projection.Feed.History.Select(n => n.Title).ShouldBe(["third", "second", "first"]);
        projection.Feed.Toasts.ShouldBeEmpty();
        projection.Feed.NeedsYou.ShouldBeEmpty();
        projection.Feed.BellCount.ShouldBe(0);
    }

    [Fact]
    public void TheSeverityMapsAcross()
    {
        var app = App();
        app.RecordNotification(Now, NotificationSeverity.Info, "i");
        app.RecordNotification(Now.AddMinutes(1), NotificationSeverity.Warning, "w");
        app.RecordNotification(Now.AddMinutes(2), NotificationSeverity.Error, "e");
        var projection = new NotificationsProjection();

        projection.Sync(new ViewContexts().Local, app);

        projection.Feed.History.Select(n => n.Severity).ShouldBe([DirSeverity.Error, DirSeverity.Warn, DirSeverity.Info]);
    }

    [Fact]
    public void ATimeReadsInTheSiteZoneAndNeverTheMachines()
    {
        var app = App();
        app.RecordNotification(Now, NotificationSeverity.Info, "x");
        var projection = new NotificationsProjection();
        projection.Sync(new ViewContexts().Local, app);

        var note = projection.Feed.History.ShouldHaveSingleItem();

        note.Posted.Offset.ShouldBe(TimeSpan.FromHours(10));
        TimeX(Layout.Engine.Arrange(note.Row!(), new Rect<int>(0, 0, 800, 32), CellMeasureContext.PixelAuthored).ToArray())
            .ShouldBeGreaterThan(0, "the row carries 07:15:04, the 21:15:04Z instant in the +10:00 site zone");
    }

    [Theory]
    [InlineData(NotificationSeverity.Warning)]
    [InlineData(NotificationSeverity.Error)]
    public void AWarningAndAnErrorRowCarryAMark(NotificationSeverity severity)
        => MarkCount(Arranged(severity)).ShouldBe(1);

    [Fact]
    public void AnInfoRowCarriesNoMarkAndTheTimeColumnDoesNotMove()
    {
        MarkCount(Arranged(NotificationSeverity.Info)).ShouldBe(0);

        var info = TimeX(Arranged(NotificationSeverity.Info));
        TimeX(Arranged(NotificationSeverity.Warning)).ShouldBe(info);
        TimeX(Arranged(NotificationSeverity.Error)).ShouldBe(info);
    }

    [Fact]
    public void AClearOnThisComputersViewEmptiesItsOwnNotesAndHidesTheNodes()
    {
        var app = App();
        app.RecordNotification(Now, NotificationSeverity.Info, "own");
        var views = new ViewContexts();
        var (mirror, _) = BuildMirror(_ => new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.ServiceUnavailable));
        views.Local.Mirror = mirror;
        mirror.MergeNotes([Node(1, "node one"), Node(2, "node two")]);
        var projection = new NotificationsProjection();
        projection.Sync(views.Local, app);
        projection.Feed.History.Count.ShouldBe(3);

        projection.Feed.Clear();

        app.Notifications.ShouldBeEmpty();
        app.UnreadNotificationCount.ShouldBe(0);
        projection.Sync(views.Local, app);
        projection.Feed.History.ShouldBeEmpty();
        mirror.Notes.Length.ShouldBe(2, "the node keeps its notes");

        mirror.MergeNotes([Node(3, "node later")]);
        projection.Sync(views.Local, app);
        projection.Feed.History.ShouldHaveSingleItem().Title.ShouldBe("node later");
    }

    [Fact]
    public void AClearOnARigsViewHidesTheRigsNotesOnlyHereAndALaterNoteShows()
    {
        var app = App();
        app.RecordNotification(Now, NotificationSeverity.Info, "own");
        var views = new ViewContexts();
        var rig = views.GetOrAddRemote("node-a", "Observatory Pi");
        var (mirror, _) = BuildMirror(_ => new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.ServiceUnavailable));
        rig.Mirror = mirror;
        mirror.MergeNotes([Node(1, "rig one"), Node(2, "rig two")]);
        var projection = new NotificationsProjection();
        projection.Sync(rig, app);
        projection.Feed.History.Select(n => n.Title).ShouldBe(["rig two", "rig one"]);

        projection.Feed.Clear();
        projection.Sync(rig, app);

        projection.Feed.History.ShouldBeEmpty();
        app.Notifications.ShouldHaveSingleItem("a rig's Clear leaves this computer's own notes alone");
        mirror.Notes.Length.ShouldBe(2, "the node's notes are untouched");

        mirror.MergeNotes([Node(3, "rig later")]);
        projection.Sync(rig, app);
        projection.Feed.History.ShouldHaveSingleItem().Title.ShouldBe("rig later");
    }

    [Fact]
    public void TwoSyncsWithNothingNewLeaveTheVersionWhereItWas()
    {
        var app = App();
        app.RecordNotification(Now, NotificationSeverity.Warning, "x");
        var views = new ViewContexts();
        var projection = new NotificationsProjection();

        projection.Sync(views.Local, app);
        var version = projection.Feed.Version;
        projection.Sync(views.Local, app);

        projection.Feed.Version.ShouldBe(version);

        app.RecordNotification(Now.AddMinutes(1), NotificationSeverity.Info, "y");
        projection.Sync(views.Local, app);
        projection.Feed.Version.ShouldBeGreaterThan(version);
    }

    [Fact]
    public void TheListArrangesInAPixelAndInACellMeasureContext()
    {
        var app = App();
        app.RecordNotification(Now, NotificationSeverity.Info, "a rather long message that has to be cut with an ellipsis on a narrow list, whole on hover");
        app.RecordNotification(Now.AddMinutes(1), NotificationSeverity.Error, "boom");
        var projection = new NotificationsProjection();
        projection.Sync(new ViewContexts().Local, app);

        var tree = DirNotificationsLayout.BuildList(projection.Feed, projection.State, NotificationsProjection.Colors, NotificationsProjection.Style);

        Layout.Engine.Arrange(tree, new Rect<int>(0, 0, 800, 400), CellMeasureContext.PixelAuthored).ShouldNotBeEmpty();
        Layout.Engine.Arrange(tree, new Rect<int>(0, 0, 60, 20), CellMeasureContext.CellAuthored).ShouldNotBeEmpty();
    }
}
