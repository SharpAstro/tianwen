using System;
using System.Collections.Immutable;
using System.Globalization;
using DIR.Lib;
using SharpAstro.Raster;
using TianWen.Lib.Sequencing;
using DirColors = DIR.Lib.Notifications.NotificationsColors;
using DirFeed = DIR.Lib.Notifications.NotificationFeed;
using DirKind = DIR.Lib.Notifications.NotificationKind;
using DirNotification = DIR.Lib.Notifications.Notification;
using DirSeverity = DIR.Lib.Notifications.NotificationSeverity;
using DirState = DIR.Lib.Notifications.NotificationsState;
using DirStyle = DIR.Lib.Notifications.NotificationsStyle;

namespace TianWen.UI.Abstractions;

/// <summary>
/// Keeps a DIR.Lib notification feed and its state in step with the notes of the view on show
/// (<see cref="NotificationFeed.Of"/>), so the GUI's tab and the TUI's both draw DIR.Lib's
/// <c>NotificationsLayout.BuildList</c> from one adapter and neither holds a hand-drawn list (#2230).
/// </summary>
/// <remarks>
/// <para>Every note is a Fading notification closed straight after it is posted, as pilot's feed does, so each sits in the
/// feed's History, newest first, and never in its Toasts or NeedsYou: the tab is a list, not a bar.</para>
/// <para>Each note carries a <see cref="DirNotification.Row"/> of this repo's own. DIR.Lib's default row marks a severity by
/// its border colour alone and shows HH:mm; the design language says a severity carries a mark as well as a colour
/// (#2025) and the tab has always read HH:mm:ss, so the row is declared here, from Layout nodes only, and draws alike in
/// pixels and in cells.</para>
/// <para>Not thread-safe, as DIR.Lib's feed is not: call <see cref="Sync"/> and <see cref="ClearShown"/> on the thread that
/// renders.</para>
/// </remarks>
public sealed class NotificationsProjection
{
    private const float BaseFontSize = 13f;

    /// <summary>The width of the severity slot, design units. Reserved empty for Info so the time column never moves.</summary>
    internal const float MarkWidth = BaseFontSize;

    /// <summary>The width of the time column, design units.</summary>
    internal const float TimeWidth = 62f;

    /// <summary>
    /// Whether the mark and the time of a wrapped message stand beside its first line rather than its middle. For a list with
    /// no gap between its rows (the terminal's), where the first line would else read as the end of the message above.
    /// </summary>
    public bool MarksOnFirstLine { get; init; }

    /// <summary>One line of the message, in design units: what a mark beside the first line is centred in.</summary>
    private const float FirstLineHeight = 16f;

    private readonly DirFeed _feed = new() { KeepFor = TimeSpan.FromDays(36500) };
    private ViewContext? _view;
    private GuiAppState? _app;
    private ImmutableArray<NotificationEntry> _entries;
    private TimeSpan _zone;
    private long _shownNodeNewestTicks;
    private bool _synced;
    private bool _syncing;

    /// <summary>DIR.Lib's feed, as last synced. Hand it to <c>NotificationsLayout.BuildList</c>.</summary>
    public DirFeed Feed => _feed;

    /// <summary>The open state and the list's scroll. One per projection, so one per window.</summary>
    public DirState State { get; } = new();

    /// <summary>The style the list is drawn in: DIR.Lib's defaults, one source for both hosts.</summary>
    public static DirStyle Style { get; } = new();

    /// <summary>The colours the list is drawn in, from the current theme (read per call so a theme switch shows).</summary>
    /// <remarks>Cached on <see cref="GuiTheme.PaletteGeneration"/>: every row asks for it every frame.</remarks>
    public static DirColors Colors
    {
        get
        {
            var generation = GuiTheme.PaletteGeneration;
            var cached = _colors;
            if (cached is not null && cached.Generation == generation)
            {
                return cached.Colors;
            }

            var made = new CachedColors(generation, DirColors.From(GuiTheme.Theme));
            _colors = made;
            return made.Colors;
        }
    }

    private sealed record CachedColors(int Generation, DirColors Colors);

    private static CachedColors? _colors;

    public NotificationsProjection() => _feed.Changed += OnFeedChanged;

    /// <summary>
    /// Brings the feed in step with the view on show. Rebuilds only when the entries, the site zone or the view changed (a
    /// Clear changes the entries), so a frame with nothing new leaves <c>Feed.Version</c> where it was.
    /// </summary>
    public void Sync(ViewContext view, GuiAppState appState)
    {
        var feed = NotificationFeed.Of(view, appState);
        var zone = appState.SiteTimeZone;
        _app = appState;

        if (_synced && ReferenceEquals(_view, view) && _zone == zone && _entries == feed.Entries)
        {
            return;
        }

        _view = view;
        _zone = zone;
        _entries = feed.Entries;
        _synced = true;
        _shownNodeNewestTicks = view.NodeNotes is [var newest, ..] ? newest.When.UtcTicks : 0;

        _syncing = true;
        try
        {
            _feed.Clear();
            // Oldest first, so the feed's newest-first history reads as the entries do.
            for (var i = feed.Entries.Length - 1; i >= 0; i--)
            {
                var entry = feed.Entries[i];
                var posted = _feed.Post(new DirNotification
                {
                    Title = entry.Message,
                    Severity = ToDir(entry.Severity),
                    Kind = DirKind.Fading,
                    Row = () => BuildRow(entry, zone, MarksOnFirstLine),
                }, entry.When.ToOffset(zone));
                _feed.Dismiss(posted.Id);
            }
        }
        finally
        {
            _syncing = false;
        }
    }

    /// <summary>
    /// What the list's Clear and the TUI's C key both end in. On this computer's view it empties this computer's own notes
    /// (and the unread count) and hides the local node's notes shown at the press; on a rig's view it hides that rig's notes
    /// shown at the press, on this computer only (the node keeps them). A note the node records later still shows: the mark is
    /// the newest node timestamp shown, on the node's own clock.
    /// </summary>
    public void ClearShown()
    {
        if (_view is not { } view || _app is not { } app)
        {
            return;
        }

        if (view.IsLocal)
        {
            app.ClearNotifications();
        }
        if (_shownNodeNewestTicks > 0)
        {
            view.HideNodeNotesThrough(_shownNodeNewestTicks);
        }
        app.NeedsRedraw = true;
    }

    // DIR.Lib's Clear on this feed (the list's button) raises Changed outside a sync: that is the press.
    private void OnFeedChanged()
    {
        if (!_syncing && _feed.History.Count == 0 && !_entries.IsDefaultOrEmpty)
        {
            ClearShown();
        }
    }

    internal static DirSeverity ToDir(NotificationSeverity severity) => severity switch
    {
        NotificationSeverity.Error => DirSeverity.Error,
        NotificationSeverity.Warning => DirSeverity.Warn,
        _ => DirSeverity.Info,
    };

    /// <summary>HH:mm:ss in the site zone, never the machine's.</summary>
    internal static string TimeText(NotificationEntry entry, TimeSpan zone)
        => entry.When.ToOffset(zone).ToString("HH:mm:ss", CultureInfo.InvariantCulture);

    /// <summary>
    /// One row: [mark | time | message]. The mark is DIR.Lib's icon for a Warning and an Error, and an empty slot of the same
    /// width for Info; the message is <see cref="Message"/>, with the whole of it on hover.
    /// </summary>
    internal static Layout.Node BuildRow(NotificationEntry entry, TimeSpan zone, bool marksOnFirstLine = false)
    {
        var colors = Colors;
        var severity = ToDir(entry.Severity);
        // The list's mark is a Layout icon, so it draws alike in pixels and cells; SeverityMarks' baked bitmaps stay for the window
        // chrome's status line, which paints a keyed Fill and has no cell host. SeverityMarks.HasMark is the one rule for which
        // severities carry a mark.
        var mark = SeverityMarks.HasMark(entry.Severity)
            ? Layout.Builder.Icon(entry.Severity == NotificationSeverity.Error ? Layout.IconKind.Error : Layout.IconKind.Warning, MarkWidth, colors.Of(severity))
                .WFixed(MarkWidth).HStar()
            : Layout.Builder.Spacer().WFixed(MarkWidth).HStar();
        var time = Layout.Builder.Text(TimeText(entry, zone), BaseFontSize * 0.9f, colors.DimOn(colors.Card)).WFixed(TimeWidth).HStar();
        // Only a wrapped message is taller than a line.
        if (marksOnFirstLine && UnspacedText.In(entry.Message))
        {
            mark = OnFirstLine(mark, MarkWidth);
            time = OnFirstLine(time, TimeWidth);
        }

        return Layout.Builder.HStack(
                Layout.Builder.Spacer().WFixed(6f).HStar(),
                mark,
                Layout.Builder.Spacer().WFixed(6f).HStar(),
                time,
                Layout.Builder.Spacer().WFixed(8f).HStar(),
                Message(entry.Message, colors.BodyOn(colors.Card)),
                Layout.Builder.Spacer().WFixed(6f).HStar())
            .Pad(0f, 4f).CrossCenter().Bg(colors.Card).WStar();
    }

    private static Layout.Node OnFirstLine(Layout.Node node, float width)
        => Layout.Builder.VStack(node.RowH(FirstLineHeight), Layout.Builder.Spacer().Stretch()).WFixed(width).HStar();

    /// <summary>The longest run of another script one leaf of a wrapped message holds; a longer one (a path) is cut.</summary>
    private const int LongestRun = 16;

    /// <summary>
    /// The message: one line with an ellipsis, except that one holding Chinese or Japanese is on as many lines as its column
    /// needs. Such a sentence has no spaces, so it is cut where a line may break (<see cref="UnspacedText"/>). A space stays
    /// on its word rather than being a gap, which in a terminal's cells would round to none.
    /// </summary>
    private static Layout.Node Message(string text, RGBAColor32 ink)
    {
        if (!UnspacedText.In(text))
        {
            return Run(text, ink).WithTooltip(text).WStar().HStar();
        }

        var words = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var leaves = ImmutableArray.CreateBuilder<Layout.Node>(words.Length);
        for (var i = 0; i < words.Length; i++)
        {
            var spaced = i < words.Length - 1 ? words[i] + " " : words[i];
            foreach (var piece in UnspacedText.Pieces(spaced))
            {
                // A leaf wider than the line would be laid over what is beside it.
                var start = 0;
                while (piece.Length - start > LongestRun)
                {
                    var cut = piece.LastIndexOfAny(['\\', '/', '_', '-'], start + LongestRun - 1, LongestRun / 2) is >= 0 and var at
                        ? at + 1
                        : start + LongestRun;
                    if (char.IsHighSurrogate(piece[cut - 1]))
                    {
                        cut--;
                    }
                    leaves.Add(Run(piece[start..cut], ink).WAuto());
                    start = cut;
                }
                leaves.Add(Run(piece[start..], ink).WAuto());
            }
        }

        return Layout.Builder.WrapH([.. leaves]).WStar().WithTooltip(text);
    }

    private static Layout.Node Run(string text, RGBAColor32 ink)
        => Layout.Builder.Text(text, BaseFontSize, ink, TextAlign.Near, TextAlign.Center, TextTrim.End);
}
