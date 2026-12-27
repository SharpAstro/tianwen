using Console.Lib;
using DIR.Lib;
using SharpAstro.Raster;
using SharpAstro.Png;
using Shouldly;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Numerics;
using TianWen.Lib.Sequencing;
using TianWen.UI.Abstractions;
using Xunit;

namespace TianWen.Lib.Tests
{
    /// <summary>
    /// Geometry tests for the Home tab, rendered offline through <see cref="RgbaImageRenderer"/> -- no GPU and
    /// no window (the <see cref="PlannerTabLayoutTests"/> pattern).
    /// <para>
    /// These exist because the board's geometry is exactly the kind that looks fine in a build and wrong on
    /// screen. The first working version used a fixed-size <c>WrapH</c> flow, and a single fluent call
    /// (<c>RowH</c>, which sets <c>Width = Star</c>) silently discarded the card's fixed width and collapsed
    /// every card to its text. Only an arranged rect shows that.
    /// </para>
    /// </summary>
    public class HomeTabLayoutTests
    {
        /// <summary>
        /// Fixed clock, so a flip countdown is assertable without waiting for one.
        /// </summary>
        /// <summary>
        /// #2981: why a rig is not talked to is a sentence, longer than a card, so the whole of it is the status line's
        /// hover. At the narrowest card and a wide one; TIANWEN_KEEP_TEST_OUTPUT=1 keeps the renders, to be looked at.
        /// </summary>
        [Theory]
        [InlineData(244, 1f)]
        [InlineData(366, 1.5f)]
        [InlineData(1600, 1f)]
        public void ARefusedRigsCardCarriesTheWholeReasonOnItsHover(int width, float dpiScale)
        {
            using var renderer = new RgbaImageRenderer((uint)width, (uint)(900 * dpiScale));
            var reason = RemoteRigActions.DescribeContact(
                new NodeContact(NodeContactState.NotAnswering, null, NodeContactRefusal.AnotherKey), binding: null, Now)
                .ShouldNotBeNull();
            var tab = new HomeTab<RgbaImage>(renderer) { DpiScale = dpiScale, FontPath = AppFace.Text };
            var cards = ImmutableArray.Create(
                Card("Backyard observatory, the big refractor") with { Status = reason, IsOnline = false },
                Card("Roof"));

            tab.Render(new GuiAppState { HomeCards = cards, HomeBoardView = HomeBoardView.Cards },
                new RectF32(0, 0, renderer.Width, renderer.Height), Now);

            if (Environment.GetEnvironmentVariable("TIANWEN_KEEP_TEST_OUTPUT") == "1")
            {
                System.IO.File.WriteAllBytes(
                    System.IO.Path.Combine(AppContext.BaseDirectory, $"hometab-refused-{width}-{dpiScale:0.0}.png"),
                    PngWriter.Encode(renderer.Surface.Pixels, renderer.Surface.Width, renderer.Surface.Height));
            }

            tab.GetRegisteredRegions().Where(r => r.Tooltip == reason).ShouldHaveSingleItem();
        }

        private static readonly DateTimeOffset Now = new DateTimeOffset(2026, 7, 29, 22, 0, 0, TimeSpan.Zero);

        /// <summary>The measure of the terminal context the tests arrange with, as <c>TuiHomeTab</c> hands it to the builder.</summary>
        internal static readonly Func<Layout.Node, float, float> TerminalMeasure =
            DesignHeight.Of(CellMeasureContext.PixelAuthored, 1f / 8f, 1f / 16f);

        internal static RigCard Card(
            string title, bool running = false, RigCardPrompt? prompt = null, RigDeviceLink? devices = null,
            RigCardProgress? progress = null, RigCardCooling? cooling = null, double? hfd = null,
            DateTimeOffset? flipUtc = null, RigCardNote? note = null) =>
            new RigCard(
                Title: title,
                Subtitle: "Test",
                IsLocal: title == "This computer",
                IsOnline: true,
                Phase: running ? SessionPhase.Observing : SessionPhase.NotStarted,
                Status: running ? "Imaging" : "Idle",
                Target: running ? "M31" : null,
                FramesWritten: running ? 12 : 0,
                GuideRmsArcsec: running ? 0.62 : null,
                Prompt: prompt,
                Devices: devices,
                IsViewed: false,
                Progress: progress,
                Cooling: cooling,
                MedianHfd: hfd,
                MeridianFlipUtc: flipUtc,
                LastNote: note);

        private static HomeTab<RgbaImage> RenderTab(
            RgbaImageRenderer renderer, ImmutableArray<RigCard> cards, float dpiScale = 1f, int frames = 1)
        {
            var tab = new HomeTab<RgbaImage>(renderer)
            {
                DpiScale = dpiScale,
                FontPath = AppFace.Text,
            };
            var appState = new GuiAppState { HomeCards = cards };
            for (var i = 0; i < frames; i++)
            {
                tab.Render(appState, new RectF32(0, 0, renderer.Width, renderer.Height), Now);
            }
            return tab;
        }

        private static ClickableRegion[] Cards(HomeTab<RgbaImage> tab) =>
            [.. tab.GetRegisteredRegions()
                .Where(r => r.Result is HitResult.ButtonHit { Action: var a } && a.StartsWith("HomeRig:"))
                .OrderBy(r => r.Y).ThenBy(r => r.X)];

        /// <summary>
        /// Renders the board with a bus attached, then routes a press and its release onto the named card the
        /// way a real click arrives, and returns the tab each select signal asked to open (null for none).
        /// </summary>
        private static GuiTab?[] ClickCard(ImmutableArray<RigCard> cards, string title, int clickCount)
        {
            using var renderer = new RgbaImageRenderer(1600, 1000);
            var bus = new SignalBus();
            var opened = new System.Collections.Generic.List<GuiTab?>();
            bus.Subscribe<SelectLocalContextSignal>(s => opened.Add(s.OpenTab));
            bus.Subscribe<SelectRemoteRigSignal>(s => opened.Add(s.OpenTab));
            var tab = new HomeTab<RgbaImage>(renderer) { FontPath = AppFace.Text, Bus = bus };
            tab.Render(new GuiAppState { HomeCards = cards }, new RectF32(0, 0, renderer.Width, renderer.Height), Now);

            var card = Cards(tab).Single(r => r.Result is HitResult.ButtonHit { Action: var a } && a == $"HomeRig:{title}");
            var (x, y) = (card.X + card.Width / 2f, card.Y + card.Height / 2f);
            var router = new InputRouter(tab.Ui, new BackgroundTaskTracker(), () => { }) { Widgets = () => [tab] };
            router.Handle(new InputEvent.MouseDown(x, y, ClickCount: clickCount));
            router.Handle(new InputEvent.MouseUp(x, y));
            bus.ProcessPending();
            return [.. opened];
        }

        // A click selects the rig to LOOK at and opens nothing, however many cards there are: one gesture,
        // one meaning. A lone card once opened on a single click, which made the same click mean two things
        // depending on how many rigs were bound.
        [Theory]
        [InlineData(1)]
        [InlineData(2)]
        public void AClickSelectsTheRigWithoutOpeningIt(int rigs)
        {
            ImmutableArray<RigCard> board = rigs == 1 ? [Card("This computer")] : [Card("This computer"), Card("Rig B")];

            ClickCard(board, "This computer", clickCount: 1).ShouldBe(new GuiTab?[] { null });
        }

        // A double-click opens whichever rig it lands on, on the tab OpenTabFor picks. The second press runs
        // the declared open IN PLACE of the click (DIR.Lib's DoubleClickable); the first press already selected.
        [Fact]
        public void ADoubleClickOpensTheRigItLandsOn()
        {
            ImmutableArray<RigCard> board = [Card("This computer", running: true), Card("Rig B")];

            ClickCard(board, "This computer", clickCount: 2).ShouldContain(GuiTab.LiveSession);
            ClickCard(board, "Rig B", clickCount: 2).ShouldContain(GuiTab.Planner);
        }

        // Where a rig opens depends on what it needs next, not on which kind of rig it is.
        [Fact]
        public void ARigOpensOnTheTabItsStateCallsFor()
        {
            // A run in progress, or a prompt waiting on someone: the session, where both are dealt with.
            HomeTab<RgbaImage>.OpenTabFor(Card("This computer", running: true)).ShouldBe(GuiTab.LiveSession);
            HomeTab<RgbaImage>.OpenTabFor(Card("Rig B", running: true)).ShouldBe(GuiTab.LiveSession);
            HomeTab<RgbaImage>.OpenTabFor(Card("Rig B", prompt: new RigCardPrompt("Open the cover", null, false))).ShouldBe(GuiTab.LiveSession);

            // This computer with nothing configured: there is nothing else to do with it yet.
            HomeTab<RgbaImage>.OpenTabFor(Card("This computer") with { Subtitle = null }).ShouldBe(GuiTab.Equipment);
            HomeTab<RgbaImage>.OpenTabFor(Card("This computer", devices: new RigDeviceLink(0, 0))).ShouldBe(GuiTab.Equipment);

            // Configured and idle, local or remote: plan the night. A remote rig's device count is never
            // known, so it is never judged unconfigured.
            HomeTab<RgbaImage>.OpenTabFor(Card("This computer", devices: new RigDeviceLink(0, 3))).ShouldBe(GuiTab.Planner);
            HomeTab<RgbaImage>.OpenTabFor(Card("Rig B")).ShouldBe(GuiTab.Planner);
        }

        [Fact]
        public void CardsFillTheirColumnAtTheDesignedHeight()
        {
            using var renderer = new RgbaImageRenderer(1600, 1000);
            var tab = RenderTab(renderer, [Card("This computer")]);

            var card = Cards(tab).ShouldHaveSingleItem();

            // Height is Fixed because it sizes the grid row; width is Star so the card fills its column. The
            // regression this pins: a fluent call that quietly re-set Width collapsed the card to its text.
            card.Height.ShouldBe(HomeBoardLayout.CardHeight, 0.5f);
            card.Width.ShouldBeGreaterThan(HomeBoardLayout.MinCardWidth);
        }

        [Fact]
        public void ColumnsAreDroppedAsTheWindowNarrowsRatherThanCardsBeingCrushed()
        {
            var wide = HomeBoardLayout.MinCardWidth * 3 + HomeBoardLayout.CardGap * 2;
            HomeBoardLayout.ColumnsFor(wide, cardCount: 8).ShouldBe(3);
            HomeBoardLayout.ColumnsFor(HomeBoardLayout.MinCardWidth, cardCount: 8).ShouldBe(1);

            // Never zero, however little room there is -- a zero-column grid would drop every card silently.
            HomeBoardLayout.ColumnsFor(0f, cardCount: 8).ShouldBe(1);
            HomeBoardLayout.ColumnsFor(-50f, cardCount: 8).ShouldBe(1);
            HomeBoardLayout.ColumnsFor(wide, cardCount: 0).ShouldBe(1);
        }

        [Fact]
        public void AWideWindowDoesNotSplitAFewRigsIntoMoreColumnsThanThereAreRigs()
        {
            // A 200-column terminal has room for six columns. Laying four rigs out in six leaves two empty,
            // and -- worse -- squeezes the four real cards under the width at which they show full detail, so
            // the cards get NARROWER the wider the window is.
            var wideBoard = 200 * 8f - HomeBoardLayout.BodyPadding * 2f;
            HomeBoardLayout.ColumnsFor(wideBoard, cardCount: 8).ShouldBeGreaterThan(4);

            var columns = HomeBoardLayout.ColumnsFor(wideBoard, cardCount: 4);
            columns.ShouldBe(4);
            HomeBoardLayout.DetailFor(HomeBoardLayout.ColumnWidth(wideBoard, columns)).ShouldBe(RigCardDetail.Full);
        }

        [Fact]
        public void CardsLineUpInColumnsAndRows()
        {
            using var renderer = new RgbaImageRenderer(1200, 1000);
            var tab = RenderTab(renderer, [Card("A"), Card("B"), Card("C"), Card("D")]);

            var cards = Cards(tab);
            cards.Length.ShouldBe(4);

            // A grid means cards share row tops and column lefts, which is what a ragged flow does not give:
            // card i and card i+columns line up on X and are the same width.
            var columns = cards.Count(c => Math.Abs(c.Y - cards[0].Y) < 0.5f);
            columns.ShouldBeGreaterThan(1);
            for (var i = 0; i < cards.Length; i++)
            {
                cards[i].X.ShouldBe(cards[i % columns].X, 0.5f);
                cards[i].Width.ShouldBe(cards[0].Width, 0.5f);
            }
        }

        [Fact]
        public void AnExtraCardAddsARowInsteadOfShrinkingTheExistingOnes()
        {
            using var renderer = new RgbaImageRenderer(1200, 1000);

            // The whole point of content-sized rows: the board grows downward, it does not squeeze.
            var twoCards = Cards(RenderTab(renderer, [Card("A"), Card("B")]));
            var manyCards = Cards(RenderTab(renderer,
                [Card("A"), Card("B"), Card("C"), Card("D"), Card("E"), Card("F"), Card("G")]));

            manyCards.Length.ShouldBe(7);
            foreach (var card in manyCards)
            {
                card.Height.ShouldBe(twoCards[0].Height, 0.5f);
            }
            manyCards[^1].Y.ShouldBeGreaterThan(twoCards[0].Y);
        }

        [Fact]
        public void CardsScaleWithDpiRatherThanStayingAtDesignUnits()
        {
            using var renderer = new RgbaImageRenderer(1600, 1000);
            var tab = RenderTab(renderer, [Card("This computer")], dpiScale: 2f);

            Cards(tab).ShouldHaveSingleItem().Height.ShouldBe(HomeBoardLayout.CardHeight * 2f, 1f);
        }

        [Fact]
        public void ARunningRigAndAWaitingRigKeepTheSameCardBox()
        {
            using var renderer = new RgbaImageRenderer(1600, 1000);

            // Extra rows (counters, target, badge) live inside a fixed box, so one busy or blocked rig must
            // not reflow the whole board.
            var idle = Cards(RenderTab(renderer, [Card("A")])).ShouldHaveSingleItem();
            var busy = Cards(RenderTab(renderer,
                [Card("A", running: true, prompt: new RigCardPrompt("Manual flat panel", TimeSpan.FromMinutes(40), true))]))
                .ShouldHaveSingleItem();

            busy.Width.ShouldBe(idle.Width, 0.5f);
            busy.Height.ShouldBe(idle.Height, 0.5f);
        }

        [Fact]
        public void TheDeviceLinkRowStaysInsideTheFixedCardBox()
        {
            using var renderer = new RgbaImageRenderer(1600, 1000);

            // Connect All has no visible effect on this screen without the plug row, but the row must not
            // change the card's size either -- a rig connecting would otherwise reflow the whole board.
            var bare = Cards(RenderTab(renderer, [Card("A")])).ShouldHaveSingleItem();
            var linked = Cards(RenderTab(renderer, [Card("A", devices: new RigDeviceLink(4, 6))]))
                .ShouldHaveSingleItem();

            linked.Height.ShouldBe(bare.Height, 0.5f);
            linked.Width.ShouldBe(bare.Width, 0.5f);
        }

        [Fact]
        public void APartlyConnectedRigReadsDifferentlyFromAFullyConnectedOne()
        {
            // The count is what distinguishes them; a bare "connected" would look identical either way.
            new RigDeviceLink(6, 6).AllConnected.ShouldBeTrue();
            new RigDeviceLink(4, 6).AllConnected.ShouldBeFalse();
            new RigDeviceLink(0, 0).AllConnected.ShouldBeFalse("nothing assigned is not the same as all up");

            // Reads as a sentence, and the cases stay distinguishable at a glance.
            new RigDeviceLink(6, 6).Describe().ShouldEndWith("All 6 devices connected");
            new RigDeviceLink(4, 6).Describe().ShouldEndWith("4 of 6 devices connected");
            new RigDeviceLink(0, 6).Describe().ShouldEndWith("No devices connected");
            // A lone device must not read as "All 1 devices".
            new RigDeviceLink(1, 1).Describe().ShouldEndWith("1 device connected");

            // The socket leads the label, in the same run as the text -- which only renders because the
            // painter resolves emoji runs to the emoji font per run.
            new RigDeviceLink(4, 6).Describe().ShouldStartWith("🔌");
        }

        /// <summary>The longest sentence a limit says: latched, on a mount nothing here can stop (#1483).</summary>
        private static readonly MountLimitVerdict LatchedOnAMountThatCannotBeStopped =
            new MountLimitVerdict(MountLimitKind.Meridian, MountLimitResponse.Warn, 3.0, Latched: true) { MountCannotBeStopped = true };

        /// <summary>
        /// #2333: a card shows ONE line of the limit's sentence and the engine cuts the rest with an ellipsis, so the whole
        /// of it is the line's hover, and a press on the line is still a press on its card. At the narrowest card and a
        /// wide one, at two scales; TIANWEN_KEEP_TEST_OUTPUT=1 keeps the renders, to be looked at.
        /// </summary>
        [Theory]
        [InlineData(244, 1f)]
        [InlineData(366, 1.5f)]
        [InlineData(1600, 1f)]
        public void ACardsLimitLineCarriesTheWholeSentenceOnItsHoverAndStillSelectsTheCard(int width, float dpiScale)
        {
            using var renderer = new RgbaImageRenderer((uint)width, (uint)(900 * dpiScale));
            var bus = new SignalBus();
            var selected = 0;
            bus.Subscribe<SelectLocalContextSignal>(_ => selected++);
            var tab = new HomeTab<RgbaImage>(renderer) { DpiScale = dpiScale, FontPath = AppFace.Text, Bus = bus };
            var cards = ImmutableArray.Create(
                FullCard("This computer") with { MountLimit = LatchedOnAMountThatCannotBeStopped },
                Card("Backyard", running: true),
                Card("Roof"));
            // Cards, said outright: Auto would swap a window this narrow for the table.
            tab.Render(new GuiAppState { HomeCards = cards, HomeBoardView = HomeBoardView.Cards },
                new RectF32(0, 0, renderer.Width, renderer.Height), Now);

            // Kept output only (TIANWEN_KEEP_TEST_OUTPUT=1): the render beside the test binary, to be looked at.
            if (Environment.GetEnvironmentVariable("TIANWEN_KEEP_TEST_OUTPUT") == "1")
            {
                System.IO.File.WriteAllBytes(
                    System.IO.Path.Combine(AppContext.BaseDirectory, $"hometab-limit-{width}-{dpiScale:0.0}.png"),
                    PngWriter.Encode(renderer.Surface.Pixels, renderer.Surface.Width, renderer.Surface.Height));
            }

            var sentence = LatchedOnAMountThatCannotBeStopped.Describe();
            sentence.ShouldStartWith("Stop the mount by hand.", customMessage: "premise: what the one line shows is what to do");
            var line = tab.GetRegisteredRegions().Where(r => r.Tooltip == sentence).ShouldHaveSingleItem();
            var card = Cards(tab).Single(r => r.Result is HitResult.ButtonHit { Action: "HomeRig:This computer" });
            line.X.ShouldBeGreaterThanOrEqualTo(card.X);
            (line.X + line.Width).ShouldBeLessThanOrEqualTo(card.X + card.Width, "the line ends inside its card");

            var router = new InputRouter(tab.Ui, new BackgroundTaskTracker(), () => { }) { Widgets = () => [tab] };
            var (x, y) = (line.X + line.Width / 2f, line.Y + line.Height / 2f);
            router.Handle(new InputEvent.MouseDown(x, y, ClickCount: 1));
            router.Handle(new InputEvent.MouseUp(x, y));
            bus.ProcessPending();
            selected.ShouldBe(1, "a press on the limit's line selects the rig, as a press anywhere on the card does");
        }

        /// <summary>#2333: the table's cell holds one word ("LIMIT"), so what happened and what to do is its hover.</summary>
        [Fact]
        public void TheTablesLimitCellCarriesTheWholeSentenceOnItsHover()
        {
            // No prompt waiting on this rig: a waiting rig's badge takes the place of the row's last two cells, this one among them.
            var cards = ImmutableArray.Create(Card("This computer", running: true) with { MountLimit = LatchedOnAMountThatCannotBeStopped });
            var tree = HomeBoardLayout.Build(cards, HomeBoardStyle.Default, width: 150 * 8f, Now, TerminalMeasure, view: HomeBoardView.Table);

            var arranged = Layout.Engine.Arrange(tree, new Rect<int>(0, 0, 150, 30), CellMeasureContext.PixelAuthored);

            var cell = arranged.Where(a => a.Node.Tooltip == LatchedOnAMountThatCannotBeStopped.Describe()).ShouldHaveSingleItem();
            cell.Node.ShouldBeOfType<Layout.Node.Leaf>().Content.ShouldBeOfType<Layout.Content.Text>().Value.ShouldBe("LIMIT");
        }

        [Fact]
        public void TheSameTreeArrangesOnACellSurface()
        {
            // The point of the axis-aware unit mapping: this is HomeBoardLayout.Build -- the very tree the GPU
            // tab renders -- arranged for a terminal. No TUI-specific card, rows, or metrics.
            var cards = ImmutableArray.Create(Card("This computer"), Card("Backyard"), Card("Roof"));
            // An 80-column terminal in design units (8 per cell), which resolves to the two columns this asserts.
            var tree = HomeBoardLayout.Build(cards, HomeBoardStyle.Default, width: 80 * 8f, Now, TerminalMeasure);

            // An 80x24 terminal.
            var arranged = Layout.Engine.Arrange(
                tree, new Rect<int>(0, 0, 80, 24), CellMeasureContext.PixelAuthored);

            var cardRects = arranged
                .Where(a => a.Node.Hit is HitResult.ButtonHit { Action: var action } && action.StartsWith("HomeRig:"))
                .Select(a => a.Bounds)
                .OrderBy(r => r.Y).ThenBy(r => r.X)
                .ToArray();

            cardRects.Length.ShouldBe(3);

            // A card is a sane number of CELLS, not the raw design-unit count: 132 units tall is ~8 rows at
            // 16 units per row, not 132 rows. Before the axis split this arranged into nonsense.
            foreach (var rect in cardRects)
            {
                rect.Height.ShouldBeInRange(6, 10);
                rect.Width.ShouldBeInRange(20, 40);
            }

            // Two per row, third wraps -- the grid behaves the same way it does on pixels.
            cardRects[0].Y.ShouldBe(cardRects[1].Y);
            cardRects[2].Y.ShouldBeGreaterThan(cardRects[0].Y);

            // And it fits the terminal rather than overflowing it.
            foreach (var rect in cardRects)
            {
                (rect.X + rect.Width).ShouldBeLessThanOrEqualTo(80);
            }
        }

        [Fact]
        public void ACellAuthoredContextWouldArrangeTheSharedTreeIntoNonsense()
        {
            // Why the convention has to be told to the context rather than assumed. The default cell context
            // reads one design unit as one cell, so the same tree claims a 132-ROW card -- which is what made
            // sharing a tree across surface kinds type-correct and geometrically meaningless.
            var tree = HomeBoardLayout.Build(
                ImmutableArray.Create(Card("This computer")), HomeBoardStyle.Default, width: 80 * 8f, Now, TerminalMeasure);

            var arranged = Layout.Engine.Arrange(
                tree, new Rect<int>(0, 0, 80, 24), CellMeasureContext.CellAuthored);

            var card = arranged
                .Where(a => a.Node.Hit is HitResult.ButtonHit { Action: var action } && action.StartsWith("HomeRig:"))
                .Select(a => a.Bounds)
                .ShouldHaveSingleItem();

            card.Height.ShouldBeGreaterThan(24, "one unit per cell reads CardHeight as rows, not pixels");
        }

        [Fact]
        public void RepaintingDoesNotAccumulateClickableRegions()
        {
            using var renderer = new RgbaImageRenderer(1600, 1000);
            var tab = RenderTab(renderer, [Card("This computer"), Card("Backyard")], frames: 30);

            Cards(tab).Length.ShouldBe(2);
        }
    

        /// <summary>A card with every optional row populated -- the worst case for the card's height.</summary>
        private static RigCard FullCard(string title) =>
            Card(title,
                running: true,
                devices: new RigDeviceLink(6, 6),
                progress: new RigCardProgress(2, 3, 23, 100),
                cooling: new RigCardCooling(-9.9, -10.0, 38.0, 1, 1, IsRamping: false),
                hfd: 3.14,
                flipUtc: Now + TimeSpan.FromMinutes(35),
                note: new RigCardNote(NotificationSeverity.Warning, "Guide star lost", TimeSpan.FromMinutes(4)),
                prompt: new RigCardPrompt("Manual flat panel", TimeSpan.FromMinutes(40), true));

        [Fact]
        public void AFullyLoadedCardGrowsRatherThanClippingItsLastRow()
        {
            using var renderer = new RgbaImageRenderer(1600, 1000);

            // Every row populated exceeds the old fixed 132-unit box. When the height was a constant, the
            // rows past it were simply not drawn -- which is invisible in a build and looks like a missing
            // feature on screen.
            var loaded = Cards(RenderTab(renderer, [FullCard("A")])).ShouldHaveSingleItem();

            loaded.Height.ShouldBeGreaterThan(HomeBoardLayout.CardHeight);
        }

        [Fact]
        public void EveryCardSharesOneBoxSizedToTheBusiestRig()
        {
            using var renderer = new RgbaImageRenderer(1600, 1000);

            // A board is scanned, so cards must line up: one busy rig sizes the box and the quiet ones match
            // it, rather than each card taking its own height and leaving the rows ragged.
            var cards = Cards(RenderTab(renderer, [Card("A"), FullCard("B"), Card("C")]));

            cards.Length.ShouldBe(3);
            foreach (var card in cards)
            {
                card.Height.ShouldBe(cards[0].Height, 0.5f);
                card.Height.ShouldBeGreaterThan(HomeBoardLayout.CardHeight);
            }
        }

        /// <summary>The one card of an 80 column terminal, and where the last of its rows ends.</summary>
        private static (Rect<int> Card, int LastRowBottom) TerminalCard(RigCard rig)
        {
            var tree = HomeBoardLayout.Build(ImmutableArray.Create(rig), HomeBoardStyle.Default, width: 80 * 8f, Now, TerminalMeasure);

            return CardAndLastRow(Layout.Engine.Arrange(tree, new Rect<int>(0, 0, 80, 60), CellMeasureContext.PixelAuthored),
                $"HomeRig:{rig.Title}");
        }

        /// <summary>A card as arranged, and where the last of its rows (its children) ends.</summary>
        private static (Rect<T> Card, T LastRowBottom) CardAndLastRow<T>(IReadOnlyList<Layout.ArrangedNode<T>> nodes, string hit)
            where T : INumber<T>
        {
            var at = Enumerable.Range(0, nodes.Count).Single(i => nodes[i].Node.Hit is HitResult.ButtonHit { Action: var a } && a == hit);
            var card = nodes[at];
            var bottom = nodes.Skip(at + 1).TakeWhile(n => n.Depth > card.Depth).Where(n => n.Depth == card.Depth + 1)
                .Select(n => n.Bounds.Y + n.Bounds.Height).Max();
            return (card.Bounds, bottom ?? T.Zero);
        }

        [Fact]
        public void AFullCardCostsAKnownNumberOfTerminalRows()
        {
            // A cell row is indivisible, so each of the card's eleven lines costs a whole one, and a terminal rounds the
            // gaps and paddings between them to nothing: eleven rows, which the engine measures. Pinned because it is the
            // number that decides how many rigs fit an 80x24 window, and it is not obvious from the design units.
            var (card, lastRow) = TerminalCard(FullCard("This computer"));

            card.Height.ShouldBe(11);
            (card.Y + card.Height).ShouldBe(lastRow, "the card ends where its last row does");
        }

        [Fact]
        public void AQuietCardKeepsTheFloorOnATerminal()
        {
            // CardHeight, 132 units, is 8 rows: three lines alone would leave a quiet rig looking like a label.
            var (card, _) = TerminalCard(Card("This computer"));

            card.Height.ShouldBe(8);
        }

        // #2997: an asking card sizes itself, with no floor under it, so one alone in its grid row is no taller than its
        // rows. It has no code yet, which is where it is shortest: well under CardHeight.
        private static ImmutableArray<RigCard> TwoQuietAndAnAsking() =>
        [
            Card("This computer"),
            Card("Backyard"),
            Card("Observatory") with
            {
                Sharing = new RigSharing(false, new ControlAsk(ControlAskState.Asking, null), null),
            },
        ];

        /// <summary>
        /// The asking card, which takes no press, so it is found as the box two levels above its Cancel button.
        /// </summary>
        private static (Rect<T> Card, T LastRowBottom) AskingCardAndLastRow<T>(IReadOnlyList<Layout.ArrangedNode<T>> nodes)
            where T : INumber<T>
        {
            var button = Enumerable.Range(0, nodes.Count)
                .First(i => nodes[i].Node.Hit is HitResult.ButtonHit { Action: "HomeAsk:Observatory" });
            var at = Enumerable.Range(0, button).Last(i => nodes[i].Depth == nodes[button].Depth - 2);
            var card = nodes[at];
            var bottom = nodes.Skip(at + 1).TakeWhile(n => n.Depth > card.Depth).Where(n => n.Depth == card.Depth + 1)
                .Select(n => n.Bounds.Y + n.Bounds.Height).Max();
            return (card.Bounds, bottom ?? T.Zero);
        }

        [Theory]
        [InlineData(1f)]
        [InlineData(1.5f)]
        public void AnAskingCardAloneInItsRowEndsOnePaddingUnderItsLastRowOnAWindow(float scale)
        {
            using var renderer = new RgbaImageRenderer((uint)(620 * scale), (uint)(900 * scale));
            var tab = new HomeTab<RgbaImage>(renderer) { DpiScale = scale, FontPath = AppFace.Text, Bus = new SignalBus() };
            tab.Render(new GuiAppState { HomeCards = TwoQuietAndAnAsking(), HomeBoardView = HomeBoardView.Cards },
                new RectF32(0, 0, renderer.Width, renderer.Height), Now);
            HomeSharingTests.Keep(renderer, $"home-cards-asking-alone-620-{scale:0.0}");

            var nodes = new List<Layout.ArrangedNode<float>>();
            tab.CollectPaintedNodes(nodes);
            var (card, lastRow) = AskingCardAndLastRow(nodes);
            var (quiet, _) = CardAndLastRow(nodes, "HomeRig:This computer");

            card.Y.ShouldBeGreaterThan(quiet.Y, "the asking card is alone in the second row");
            (card.Y + card.Height - lastRow).ShouldBe(10f * scale, 0.5f);
        }

        [Fact]
        public void AnAskingCardAloneInItsRowEndsWithItsLastRowOnATerminal()
        {
            var tree = HomeBoardLayout.Build(TwoQuietAndAnAsking(), HomeBoardStyle.Default, width: 60 * 8f, Now,
                TerminalMeasure, bus: new SignalBus());
            var nodes = Layout.Engine.Arrange(tree, new Rect<int>(0, 0, 60, 60), CellMeasureContext.PixelAuthored);

            var (card, lastRow) = AskingCardAndLastRow(nodes);
            var (quiet, _) = CardAndLastRow(nodes, "HomeRig:This computer");

            card.Y.ShouldBeGreaterThan(quiet.Y, "the asking card is alone in the second row");
            (card.Y + card.Height).ShouldBe(lastRow);
        }

        // #2997: the tallest card is as tall as the engine measures it, so it ends one padding under its last row, and
        // every card that is not asking shares its box. The capture is kept to PILOT_TEST_CAPTURE when set, to be looked at.
        [Theory]
        [InlineData(800, 1f, false)]
        [InlineData(800, 1.5f, false)]
        [InlineData(1600, 1f, false)]
        [InlineData(1600, 1.5f, false)]
        [InlineData(800, 1f, true)]
        [InlineData(800, 1.5f, true)]
        [InlineData(1600, 1f, true)]
        public void TheTallestCardEndsOnePaddingUnderItsLastRowOnAWindow(int width, float scale, bool asking)
        {
            using var renderer = new RgbaImageRenderer((uint)width, (uint)(900 * scale));
            ImmutableArray<RigCard> cards = [FullCard("This computer"), Card("Backyard"), Card("Roof")];
            if (asking)
            {
                cards = cards.Add(Card("Observatory") with
                {
                    Sharing = new RigSharing(false, new ControlAsk(ControlAskState.AwaitingSecondCode, null, "482 915", 3, "OBSERVATORY-PC"),
                        null, SecondCode: new PairingCodeField()),
                });
            }
            var tab = new HomeTab<RgbaImage>(renderer) { DpiScale = scale, FontPath = AppFace.Text, Bus = new SignalBus() };
            tab.Render(new GuiAppState { HomeCards = cards, HomeBoardView = HomeBoardView.Cards },
                new RectF32(0, 0, renderer.Width, renderer.Height), Now);
            HomeSharingTests.Keep(renderer, $"home-cards-{(asking ? "asking-" : "")}{width}-{scale:0.0}");

            var nodes = new List<Layout.ArrangedNode<float>>();
            tab.CollectPaintedNodes(nodes);
            var (card, lastRow) = CardAndLastRow(nodes, "HomeRig:This computer");

            // The padding is the card's own, 10 design units; rows and gaps add up to a hair off at 1.5.
            (card.Y + card.Height - lastRow).ShouldBe(10f * scale, 0.5f);
            var (quiet, _) = CardAndLastRow(nodes, "HomeRig:Backyard");
            quiet.Height.ShouldBe(card.Height, 0.5f);
        }

        [Fact]
        public void ANarrowColumnDropsTheTwoCollapsibleRowsRatherThanTheEssentialOnes()
        {
            // Width decides, and it is the COLUMN's width, not the window's: six rigs on a wide monitor give
            // narrow columns and want the compact card.
            HomeBoardLayout.DetailFor(HomeBoardLayout.FullDetailCardWidth).ShouldBe(RigCardDetail.Full);
            HomeBoardLayout.DetailFor(HomeBoardLayout.MinCardWidth).ShouldBe(RigCardDetail.Compact);

            var style = HomeBoardStyle.Default;
            var full = Layout.Engine.Arrange(
                HomeBoardLayout.Card(FullCard("A"), style, Now, RigCardDetail.Full),
                new Rect<int>(0, 0, 60, 40), CellMeasureContext.PixelAuthored);
            var compact = Layout.Engine.Arrange(
                HomeBoardLayout.Card(FullCard("A"), style, Now, RigCardDetail.Compact),
                new Rect<int>(0, 0, 60, 40), CellMeasureContext.PixelAuthored);

            // The note line comes off, and HFD comes off the stats line -- the RMS stays, because a rig
            // guiding badly is something you act on.
            Texts(full).ShouldContain(t => t.Contains("Guide star lost"));
            Texts(compact).ShouldNotContain(t => t.Contains("Guide star lost"));
            Texts(full).ShouldContain(t => t.Contains("HFD"));
            Texts(compact).ShouldNotContain(t => t.Contains("HFD"));
            Texts(compact).ShouldContain(t => t.Contains("RMS"));

            // And nothing essential went with them.
            Texts(compact).ShouldContain(t => t.Contains("target 2/3"));
            Texts(compact).ShouldContain(t => t.Contains("flip in"));
            Texts(compact).ShouldContain(t => t.Contains("WAITING"));
            Texts(compact).ShouldContain(t => t.Contains("-10.0"));
        }

        [Fact]
        public void TheFlipCountdownIsDrawnFromTheClockPassedInNotStoredOnTheCard()
        {
            var card = Card("A", running: true, flipUtc: Now + TimeSpan.FromHours(2));
            var style = HomeBoardStyle.Default;

            // Same card, two clocks: the row has to move, which is what the instant-on-the-wire design buys.
            var early = Layout.Engine.Arrange(
                HomeBoardLayout.Card(card, style, Now),
                new Rect<int>(0, 0, 60, 40), CellMeasureContext.PixelAuthored);
            var later = Layout.Engine.Arrange(
                HomeBoardLayout.Card(card, style, Now + TimeSpan.FromMinutes(115)),
                new Rect<int>(0, 0, 60, 40), CellMeasureContext.PixelAuthored);

            Texts(early).ShouldContain(t => t.StartsWith("flip in 2"));
            Texts(later).ShouldContain(t => t.StartsWith("flip in 5"));

            // Past due drops the row rather than counting backwards.
            var due = Layout.Engine.Arrange(
                HomeBoardLayout.Card(card, style, Now + TimeSpan.FromHours(3)),
                new Rect<int>(0, 0, 60, 40), CellMeasureContext.PixelAuthored);
            Texts(due).ShouldNotContain(t => t.StartsWith("flip in"));
        }

        /// <summary>Every text run the tree emitted, for asserting WHICH rows a card built.</summary>
        // -----------------------------------------------------------------------------------------
        // The two shapes, and the selector that chooses between them
        // -----------------------------------------------------------------------------------------

        /// <summary>Arranges a board into a terminal of the given size and returns its text runs + card hits.</summary>
        private static (string[] Texts, int RigRows) Board(
            ImmutableArray<RigCard> cards, int cols, int rows, HomeBoardView view = HomeBoardView.Auto)
        {
            var tree = HomeBoardLayout.Build(
                cards, HomeBoardStyle.Default, cols * 8f, Now, TerminalMeasure, rows * 16f, view,
                onSelect: _ => _ => { },
                onSelectView: _ => _ => { });

            var arranged = Layout.Engine.Arrange(
                tree, new Rect<int>(0, 0, cols, rows), CellMeasureContext.PixelAuthored);

            var rigHits = arranged.Count(a =>
                a.Node.Hit is HitResult.ButtonHit { Action: var action } && action.StartsWith("HomeRig:"));

            return (Texts(arranged), rigHits);
        }

        [Fact]
        public void AShrunkWindowSwapsTheCardsForATableRatherThanRunningOffTheBottom()
        {
            var rigs = ImmutableArray.Create(FullCard("A"), FullCard("B"), FullCard("C"), FullCard("D"));

            // Roomy: cards, one row of four.
            var roomy = Board(rigs, cols: 200, rows: 56);
            roomy.Texts.ShouldContain(t => t.Contains("Guide star lost"), "a wide board shows the full card");
            roomy.Texts.ShouldNotContain("Rig", "the table's column headings are not drawn in card mode");

            // Cramped: four 11-row cards in three columns need two rows of them, 24 with the header, and there are 20. The table is the
            // answer, and every rig keeps a row -- nothing is hidden behind anything.
            var cramped = Board(rigs, cols: 100, rows: 20);
            cramped.Texts.ShouldContain("Rig");
            cramped.RigRows.ShouldBe(4);
        }

        [Fact]
        public void AutoKeepsTheCardsInTheSmallestTerminalThatHoldsThem()
        {
            var rigs = ImmutableArray.Create(FullCard("A"), FullCard("B"), FullCard("C"), FullCard("D"));

            // What the cards take, read off the board arranged with room to spare.
            var roomy = Layout.Engine.Arrange(
                HomeBoardLayout.Build(rigs, HomeBoardStyle.Default, 100 * 8f, Now, TerminalMeasure, view: HomeBoardView.Cards),
                new Rect<int>(0, 0, 100, 60), CellMeasureContext.PixelAuthored);
            var rows = roomy.Where(a => a.Node.Hit is HitResult.ButtonHit { Action: var action } && action.StartsWith("HomeRig:"))
                .Max(a => a.Bounds.Y + a.Bounds.Height);

            var fits = Board(rigs, cols: 100, rows: rows);
            fits.Texts.ShouldNotContain("Rig", $"the cards fit {rows} rows");
            fits.RigRows.ShouldBe(4);

            var short1 = Board(rigs, cols: 100, rows: rows - 1);
            short1.Texts.ShouldContain("Rig", $"one row fewer than {rows} does not hold them");
            short1.RigRows.ShouldBe(4);
        }

        [Fact]
        public void TheHeaderSaysWhyTheShapeChangedRatherThanJustChanging()
        {
            // A board that silently turns into a different thing reads as a glitch; naming it makes the same
            // event the nudge that the window wants enlarging.
            var cramped = Board(ImmutableArray.Create(FullCard("A"), FullCard("B"), FullCard("C"), FullCard("D")),
                cols: 100, rows: 20);

            cramped.Texts.ShouldContain(t => t.Contains("window too small for cards"));
        }

        [Fact]
        public void AnExplicitChoiceIsNotSecondGuessedByTheWindowSize()
        {
            var rigs = ImmutableArray.Create(FullCard("A"), FullCard("B"), FullCard("C"), FullCard("D"));

            // Cards in a window too small for them: the user asked for cards and gets cards. Overriding a
            // choice somebody just made is worse than an overflowing board.
            var forcedCards = Board(rigs, cols: 100, rows: 20, view: HomeBoardView.Cards);
            forcedCards.Texts.ShouldNotContain("Rig");
            forcedCards.Texts.ShouldNotContain(t => t.Contains("window too small"));

            // And the table in a window with room to spare.
            var forcedTable = Board(rigs, cols: 200, rows: 56, view: HomeBoardView.Table);
            forcedTable.Texts.ShouldContain("Rig");
        }

        [Fact]
        public void TheSelectorOffersEveryShapeAndMarksTheCurrentOne()
        {
            var tree = HomeBoardLayout.Build(
                ImmutableArray.Create(Card("A")), HomeBoardStyle.Default, 200 * 8f, Now, TerminalMeasure,
                view: HomeBoardView.Table, onSelectView: _ => _ => { });

            var arranged = Layout.Engine.Arrange(
                tree, new Rect<int>(0, 0, 200, 56), CellMeasureContext.PixelAuthored);

            var options = arranged
                .Select(a => a.Node.Hit is HitResult.ListItemHit { ListId: HomeBoardLayout.ViewListId, Index: var index }
                    ? HomeBoardLayout.ViewOptions[index].ToString()
                    : null)
                .Where(a => a is not null)
                .ToArray();

            options.ShouldBe(["Auto", "Cards", "Table"]);
        }

        /// <summary>
        /// The segments are <see cref="Layout.Content.Icon"/> leaves, not text runs, which is what lets the
        /// same tree paint rectangles on the GPU board and a block-element glyph in the terminal. Asserting
        /// the CONTENT rather than a pixel keeps this a statement about the tree both surfaces read.
        /// </summary>
        [Fact]
        public void EachSegmentCarriesItsShapesIcon()
        {
            var tree = HomeBoardLayout.Build(
                ImmutableArray.Create(Card("A")), HomeBoardStyle.Default, 200 * 8f, Now, TerminalMeasure,
                view: HomeBoardView.Table, onSelectView: _ => _ => { });

            var arranged = Layout.Engine.Arrange(
                tree, new Rect<int>(0, 0, 200, 56), CellMeasureContext.PixelAuthored);

            // A segment is its icon beside its word, inside the node that carries the hit, so the marks are read in
            // paint order among the selector's leaves.
            var icons = arranged
                .Select(a => a.Node is Layout.Node.Leaf { Content: Layout.Content.Icon icon } ? icon.Kind : (Layout.IconKind?)null)
                .Where(k => k is Layout.IconKind.Auto or Layout.IconKind.Grid or Layout.IconKind.List)
                .ToArray();

            icons.ShouldBe([Layout.IconKind.Auto, Layout.IconKind.Grid, Layout.IconKind.List]);
        }

        /// <summary>
        /// The segments are the fixed width they ask for, not a third of the header each.
        /// <para>
        /// This is the <c>RowH</c> trap in its second costume, and it is why this file exists: <c>RowH</c>
        /// means "a full-width row of fixed height", so it sets <c>Width = Star</c> and silently discards a
        /// <c>WFixed</c> before it. The selector had been built that way from the start, which compiled,
        /// rendered, and spread three buttons across the whole bar -- only an arranged rect says so.
        /// </para>
        /// </summary>
        [Fact]
        public void TheSegmentsKeepTheirFixedWidthInsteadOfSharingTheHeader()
        {
            var tree = HomeBoardLayout.Build(
                ImmutableArray.Create(Card("A")), HomeBoardStyle.Default, 200 * 8f, Now, TerminalMeasure,
                view: HomeBoardView.Auto, onSelectView: _ => _ => { },
                theme: UiThemeState.Dark, onCycleTheme: _ => { });

            var arranged = Layout.Engine.Arrange(
                tree, new Rect<int>(0, 0, 200, 56), CellMeasureContext.PixelAuthored);

            var widths = arranged
                .Where(a => a.Node.Hit is HitResult.ListItemHit { ListId: HomeBoardLayout.ViewListId })
                .Select(a => a.Bounds.Width)
                .ToArray();

            widths.Length.ShouldBe(3);
            foreach (var w in widths)
            {
                // A segment is as wide as its icon and word (about 9 cells at the 8px cell), not a third of the
                // header: a Star segment on this board came out at ~47 cells.
                w.ShouldBeLessThanOrEqualTo(12, "a segment is as wide as its content, not Star");
                w.ShouldBeGreaterThan(1);
            }
        }

        [Fact]
        public void ABoardWithNowhereToStoreTheChoiceDrawsNoSelector()
        {
            // The callback IS the permission to offer the control: a host that cannot persist a choice must
            // not present one that silently does nothing.
            var tree = HomeBoardLayout.Build(
                ImmutableArray.Create(Card("A")), HomeBoardStyle.Default, 200 * 8f, Now, TerminalMeasure);

            var arranged = Layout.Engine.Arrange(
                tree, new Rect<int>(0, 0, 200, 56), CellMeasureContext.PixelAuthored);

            // Counted rather than asserted with a predicate: Shouldly's predicate overload builds an
            // expression tree, which cannot contain an `is` pattern.
            arranged.Count(a =>
                    a.Node.Hit is HitResult.ListItemHit { ListId: HomeBoardLayout.ViewListId })
                .ShouldBe(0);
        }

        /// <summary>
        /// The theme control shows the state it is IN, not the one a click reaches. With four states no
        /// single mark can say "what happens next", and the reader's actual question is which scheme they
        /// are looking at.
        /// </summary>
        [Theory]
        [InlineData(UiThemeState.System, "System")]
        [InlineData(UiThemeState.Light, "Light")]
        [InlineData(UiThemeState.Dark, "Dark")]
        [InlineData(UiThemeState.Night, "Night")]
        public void TheThemeControlNamesTheStateItIsIn(UiThemeState state, string label)
        {
            var tree = HomeBoardLayout.Build(
                ImmutableArray.Create(Card("A")), HomeBoardStyle.Default, 200 * 8f, Now, TerminalMeasure,
                theme: state, onCycleTheme: _ => { });

            var arranged = Layout.Engine.Arrange(
                tree, new Rect<int>(0, 0, 200, 56), CellMeasureContext.PixelAuthored);

            Texts(arranged).ShouldContain(label);

            arranged.Count(a =>
                    a.Node.Hit is HitResult.ButtonHit { Action: var action }
                    && action == $"HomeTheme:{state}")
                .ShouldBe(1);
        }

        /// <summary>
        /// The three presentations, by the thing that separates them: whether the state's WORD is on screen,
        /// and whether the control carries an icon leaf. The default has both, which is what makes Dark and
        /// Night distinguishable while the marks still read as one family with the segments.
        /// </summary>
        [Theory]
        [InlineData(ThemeControlStyle.IconAndLabel, true, true)]
        [InlineData(ThemeControlStyle.IconOnly, false, true)]
        [InlineData(ThemeControlStyle.LabelOnly, true, false)]
        public void TheThemeControlPresentsItselfHowTheHostAsked(
            ThemeControlStyle presentation, bool expectWord, bool expectIcon)
        {
            var tree = HomeBoardLayout.Build(
                ImmutableArray.Create(Card("A")), HomeBoardStyle.Default, 200 * 8f, Now, TerminalMeasure,
                theme: UiThemeState.Night, onCycleTheme: _ => { }, themeControl: presentation);

            var arranged = Layout.Engine.Arrange(
                tree, new Rect<int>(0, 0, 200, 56), CellMeasureContext.PixelAuthored);

            Texts(arranged).Contains("Night").ShouldBe(expectWord);

            arranged.Any(a => a.Node is Layout.Node.Leaf { Content: Layout.Content.Icon icon }
                    && icon.Kind is Layout.IconKind.ThemeDark)
                .ShouldBe(expectIcon);
        }

        /// <summary>
        /// Three marks cover four states: Night IS a dark scheme, so it shares the crescent. Pinned because
        /// it is the reason the default keeps the label, and a future fourth mark would have to argue with
        /// this test rather than quietly change the meaning of the control.
        /// </summary>
        [Theory]
        [InlineData(UiThemeState.System, Layout.IconKind.ThemeSystem)]
        [InlineData(UiThemeState.Light, Layout.IconKind.ThemeLight)]
        [InlineData(UiThemeState.Dark, Layout.IconKind.ThemeDark)]
        [InlineData(UiThemeState.Night, Layout.IconKind.ThemeDark)]
        public void EachThemeStateShowsItsMark(UiThemeState state, Layout.IconKind expected)
        {
            var tree = HomeBoardLayout.Build(
                ImmutableArray.Create(Card("A")), HomeBoardStyle.Default, 200 * 8f, Now, TerminalMeasure,
                theme: state, onCycleTheme: _ => { });

            var arranged = Layout.Engine.Arrange(
                tree, new Rect<int>(0, 0, 200, 56), CellMeasureContext.PixelAuthored);

            var marks = arranged
                .Select(a => a.Node is Layout.Node.Leaf { Content: Layout.Content.Icon icon }
                    ? icon.Kind
                    : (Layout.IconKind?)null)
                .Where(k => k is Layout.IconKind.ThemeSystem or Layout.IconKind.ThemeLight
                    or Layout.IconKind.ThemeDark)
                .ToArray();

            marks.ShouldHaveSingleItem().ShouldBe(expected);
        }

        /// <summary>
        /// Every header control is the same square-or-taller box, sharing one top and one bottom, centred on
        /// the bar's own centre line.
        /// <para>
        /// None of that is automatic. A <c>Layout.Node.Stack</c> places children at the cross-axis START, so
        /// a Fixed-height button in a taller bar hugs the top and sits half the difference ABOVE centre --
        /// which is what it did, visibly, until the bar was padded and the children made Star-height. A test
        /// is the only thing that notices when someone reintroduces a Fixed height here.
        /// </para>
        /// </summary>
        [Fact]
        public void EveryHeaderControlSharesOneTopAndBottom_CentredInTheBar()
        {
            // Rendered through the real tab at DPI 1, so an arranged pixel IS a design unit and the bar's
            // 28 and its 4 of padding read as themselves.
            using var renderer = new RgbaImageRenderer(2000, 800);
            var tab = RenderTab(renderer, [Card("A")]);

            var controls = tab.GetRegisteredRegions()
                .Where(r => r.Result is HitResult.ListItemHit { ListId: HomeBoardLayout.ViewListId }
                    || r.Result is HitResult.ButtonHit { Action: var action } && action.StartsWith("HomeTheme:"))
                .ToArray();

            controls.Length.ShouldBe(4, "three shape segments plus the theme control");

            var segments = controls.Where(c => c.Result is HitResult.ListItemHit { ListId: HomeBoardLayout.ViewListId }).ToArray();
            foreach (var s in segments)
            {
                // The segments sit inside one track, so they share a top and a height.
                s.Y.ShouldBe(segments[0].Y, 0.5f, "the segments start at the same top");
                s.Height.ShouldBe(segments[0].Height, 0.5f, "and are the same height");
            }

            foreach (var c in controls)
            {

                // Centred: the gap above equals the gap below, within the bar.
                var above = c.Y;
                var below = HomeBoardLayout.HeaderHeight - (c.Y + c.Height);
                below.ShouldBe(above, 0.5f, "the control is centred in the bar, not hugging its top");
                above.ShouldBeGreaterThan(0f, "it stops short of the bar's edge, which is the separation");
            }
        }

        /// <summary>The three segments are icon and word, so wider than tall.</summary>
        [Fact]
        public void TheShapeSegmentsAreWiderThanTallAndShareOneTopAndHeight()
        {
            using var renderer = new RgbaImageRenderer(2000, 800);
            var tab = RenderTab(renderer, [Card("A")]);

            var segments = tab.GetRegisteredRegions()
                .Where(r => r.Result is HitResult.ListItemHit { ListId: HomeBoardLayout.ViewListId })
                .ToArray();

            segments.Length.ShouldBe(3);
            foreach (var seg in segments)
            {
                // Each carries its icon AND its word, so it is wider than tall (the narrow form drops the word).
                seg.Width.ShouldBeGreaterThan(seg.Height);
                // They sit inside one track, so they share a top and a height.
                seg.Y.ShouldBe(segments[0].Y, 0.5f);
                seg.Height.ShouldBe(segments[0].Height, 0.5f);
            }
        }

        /// <summary>Left and Right move the board's view choice, as a press on the next segment would.</summary>
        [Fact]
        public void LeftAndRightMoveTheViewChoice()
        {
            using var renderer = new RgbaImageRenderer(2000, 800);
            var bus = new SignalBus();
            var chosen = new System.Collections.Generic.List<HomeBoardView>();
            bus.Subscribe<SetHomeBoardViewSignal>(s => chosen.Add(s.View));
            var tab = new HomeTab<RgbaImage>(renderer) { FontPath = AppFace.Text, Bus = bus };
            var appState = new GuiAppState { HomeCards = [Card("A")], HomeBoardView = HomeBoardView.Auto };
            var area = new RectF32(0, 0, renderer.Width, renderer.Height);
            tab.Render(appState, area, Now);

            // A press on the first segment is not a change (it is chosen) but it hands the keyboard to the list.
            var first = tab.GetRegisteredRegions().Single(r => r.Result is HitResult.ListItemHit { ListId: HomeBoardLayout.ViewListId, Index: 0 });
            var router = new InputRouter(tab.Ui, new BackgroundTaskTracker(), () => { }) { Widgets = () => [tab] };
            router.Handle(new InputEvent.MouseDown(first.X + first.Width / 2f, first.Y + first.Height / 2f));
            router.Handle(new InputEvent.MouseUp(first.X + first.Width / 2f, first.Y + first.Height / 2f));
            tab.Render(appState, area, Now);

            router.Handle(new InputEvent.KeyDown(InputKey.Right, InputModifier.None)).ShouldBeTrue();
            bus.ProcessPending();

            chosen.ShouldBe([HomeBoardView.Cards]);
        }

        [Fact]
        public void ABoardWithNoThemeCallbackDrawsNoThemeControl()
        {
            // Same rule as the shape selector: the callback IS the permission to offer the control, so a
            // host with no theme to change does not get a button that silently does nothing.
            var tree = HomeBoardLayout.Build(
                ImmutableArray.Create(Card("A")), HomeBoardStyle.Default, 200 * 8f, Now, TerminalMeasure,
                onSelectView: _ => _ => { });

            var arranged = Layout.Engine.Arrange(
                tree, new Rect<int>(0, 0, 200, 56), CellMeasureContext.PixelAuthored);

            arranged.Count(a =>
                    a.Node.Hit is HitResult.ButtonHit { Action: var action }
                    && action.StartsWith("HomeTheme:"))
                .ShouldBe(0);
        }

        [Fact]
        public void ANarrowTableDropsWholeColumnsInsteadOfTruncatingEveryCell()
        {
            var rigs = ImmutableArray.Create(FullCard("A"), FullCard("B"));

            var wide = Board(rigs, cols: 200, rows: 40, view: HomeBoardView.Table);
            var narrow = Board(rigs, cols: 60, rows: 40, view: HomeBoardView.Table);

            // Wide enough for every column.
            wide.Texts.ShouldContain("Rig");
            wide.Texts.ShouldContain("Cooling");
            wide.Texts.ShouldContain("RMS");

            // Squeezed: the detail columns come off entirely rather than every cell being truncated into
            // ambiguity, and what remains is what a row means -- which rig, and what it is doing.
            narrow.Texts.ShouldContain("Rig");
            narrow.Texts.ShouldContain("Status");
            narrow.Texts.ShouldNotContain("RMS");
            narrow.Texts.ShouldNotContain("Cooling");
            narrow.RigRows.ShouldBe(2);
        }

        [Fact]
        public void AWaitingRigKeepsItsBadgeInTheTable()
        {
            // The reason the cramped case is a table and not a stack of overlapping cards: every rig stays
            // visible, so a badge can never be behind another rig.
            var waiting = Card("B", running: true,
                prompt: new RigCardPrompt("Manual flat panel", TimeSpan.FromMinutes(40), true));

            var board = Board(ImmutableArray.Create(Card("A"), waiting), cols: 120, rows: 20,
                view: HomeBoardView.Table);

            board.RigRows.ShouldBe(2);
            board.Texts.ShouldContain(t => t.StartsWith("WAITING"));
        }

        private static string[] Texts(ImmutableArray<Layout.ArrangedNode<int>> arranged) =>
            [.. arranged
                .Select(a => a.Node is Layout.Node.Leaf { Content: Layout.Content.Text text } ? text.Value : null)
                .Where(t => t is not null)
                .Select(t => t!)];
    }
}
