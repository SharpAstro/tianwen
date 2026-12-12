using System;
using System.Linq;
using Console.Lib;
using DIR.Lib;
using Shouldly;
using TianWen.Lib.Sequencing;
using TianWen.UI.Abstractions;
using Xunit;

namespace TianWen.Lib.Tests
{
    /// <summary>
    /// #2025: a warning or an error is told from an accented control by FORM as well as colour. The Notifications row
    /// carries a severity mark (the adapter's icon, <see cref="NotificationsProjection.BuildRow"/>) beside
    /// its time for a Warning and an Error, none for Info, and the slot is reserved either way so the timestamp column
    /// never moves with a row's severity.
    /// </summary>
    public class NotificationSeverityMarkTests
    {
        private static readonly DateTimeOffset Now = new(2026, 11, 6, 21, 0, 0, TimeSpan.Zero);

        private static Layout.ArrangedNode<int>[] Arranged(NotificationSeverity severity)
        {
            var row = NotificationsProjection.BuildRow(new NotificationEntry(Now, severity, "Something happened"), TimeSpan.Zero);
            return Layout.Engine.Arrange(row, new Rect<int>(0, 0, 800, 32), CellMeasureContext.PixelAuthored).ToArray();
        }

        private static Layout.IconKind[] MarkKinds(Layout.ArrangedNode<int>[] arranged) => arranged
            .Select(a => a.Node is Layout.Node.Leaf { Content: Layout.Content.Icon icon } ? icon.Kind : (Layout.IconKind?)null)
            .OfType<Layout.IconKind>()
            .ToArray();

        [Theory]
        [InlineData(NotificationSeverity.Warning, Layout.IconKind.Warning)]
        [InlineData(NotificationSeverity.Error, Layout.IconKind.Error)]
        public void AWarningAndAnErrorRowCarryASeverityMark(NotificationSeverity severity, Layout.IconKind expected)
        {
            MarkKinds(Arranged(severity)).ShouldHaveSingleItem().ShouldBe(expected);
        }

        [Fact]
        public void AnInfoRowCarriesNoSeverityMark()
        {
            MarkKinds(Arranged(NotificationSeverity.Info)).ShouldBeEmpty();
        }

        [Fact]
        public void TheTimestampColumnDoesNotMoveWithTheSeverity()
        {
            // The slot is reserved for Info rows (an empty spacer), so every row's timestamp starts at the same x.
            static int TimestampX(Layout.ArrangedNode<int>[] arranged) => arranged
                .Single(a => a.Node is Layout.Node.Leaf { Content: Layout.Content.Text { Value: "21:00:00" } }).Bounds.X;

            var info = TimestampX(Arranged(NotificationSeverity.Info));
            TimestampX(Arranged(NotificationSeverity.Warning)).ShouldBe(info);
            TimestampX(Arranged(NotificationSeverity.Error)).ShouldBe(info);
        }
    }
}
