using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Net;
using System.Numerics;
using Console.Lib;
using DIR.Lib;
using LAN.Lib;
using SharpAstro.Raster;
using SharpAstro.Png;
using Shouldly;
using TianWen.Hosting.Dto;
using TianWen.Lib.Sequencing;
using TianWen.UI.Abstractions;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// Who may command a rig, on its Home card (P6b of docs/plans/hardware-in-the-server.md, decision 13, #1021): each card says
/// who may; a rig this client only watches offers to ask; and the rig on show, when this client may manage it, has its
/// Sharing panel under the board, every action of which posts its signal for that rig. Through the real Home tab.
/// </summary>
[Collection("UI")]
public class HomeSharingTests
{
    private static readonly DateTimeOffset Now = new DateTimeOffset(2026, 9, 28, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid Observatory = Guid.Parse("7b3ae2c4-19e0-4e0c-a9a5-3c1d1b6e2f10");

    private static readonly NodeAccessDto Busy = new NodeAccessDto
    {
        Shared = true,
        Listening = true,
        Pending = new PendingControlRequestDto { Id = "request-1", Label = "Tablet", Address = "192.168.1.21" },
        Grants = [new GrantDto { Id = "grant-1", Label = "Laptop, TianWen", GrantedAt = Now }],
        AppsAllowed = [new AllowedAppDto { Address = "192.168.1.30", Host = "nina.lan" }],
        HostsAlwaysAllowed = [new AllowedHostDto { Host = "sgp.lan" }],
        Refused = [new RefusedAppDto { Address = "192.168.1.40", Host = "touch.lan", UserAgent = "TouchNStars/2.1", Protocol = AppProtocol.NinaV2,
            What = "GET /v2/api/equipment/mount/park", FirstAt = Now, LastAt = Now, Attempts = 3 }],
    };

    /// <summary>A rig this client may manage, with the field its request's code is typed into, as a connection gives it.</summary>
    private static RigSharing Managed(ControlReply? reply = null) =>
        new RigSharing(true, ControlAsk.None, Busy, Reply: reply, RequestCode: new PairingCodeField());

    /// <summary>A rig this client is asking, its first code shown and, once typed there, waiting for the second.</summary>
    private static RigSharing Asking(PairingCodeField field, string rigName = "OBSERVATORY-PC (192.168.100.179)") =>
        new RigSharing(false, new ControlAsk(ControlAskState.AwaitingSecondCode, null, "482 915", 3, rigName), null,
            SecondCode: field);

    private static InputRouter Router(HomeTab<RgbaImage> tab) =>
        new InputRouter(tab.Ui, new BackgroundTaskTracker(), () => { }) { Widgets = () => [tab] };

    private static void TypeAndEnter(InputRouter router, SignalBus bus, string typed)
    {
        router.Handle(new InputEvent.TextInput(typed));
        router.Handle(new InputEvent.KeyDown(InputKey.Enter));
        bus.ProcessPending();
    }

    /// <summary>Clicks into the drawn field of <paramref name="field"/>, as a person does.</summary>
    private static void Click(HomeTab<RgbaImage> tab, InputRouter router, SignalBus bus, PairingCodeField field)
    {
        var region = tab.GetRegisteredRegions().Single(r => r.Result is HitResult.TextInputHit { Input: var input } && input == field.Input);
        var (x, y) = (region.X + region.Width / 2f, region.Y + region.Height / 2f);
        router.Handle(new InputEvent.MouseDown(x, y));
        router.Handle(new InputEvent.MouseUp(x, y));
        bus.ProcessPending();
    }

    private static RigCard Card(string title, bool local, bool viewed, RigSharing? sharing, Guid? binding = null) =>
        new RigCard(title, "Test", IsLocal: local, IsOnline: true, SessionPhase.NotStarted, "Idle", null, 0, null, null, null,
            IsViewed: viewed, BindingId: binding, Sharing: sharing);

    private static (HomeTab<RgbaImage> Tab, List<object> Posted, SignalBus Bus) Render(RgbaImageRenderer renderer, ImmutableArray<RigCard> cards)
    {
        var bus = new SignalBus();
        var posted = new List<object>();
        bus.Subscribe<AskForControlSignal>(s => posted.Add(s));
        bus.Subscribe<CancelControlAskSignal>(s => posted.Add(s));
        bus.Subscribe<DeclineControlRequestSignal>(s => posted.Add(s));
        bus.Subscribe<TypeControlCodeSignal>(s => posted.Add(s));
        bus.Subscribe<RevokeGrantSignal>(s => posted.Add(s));
        bus.Subscribe<AllowAppSignal>(s => posted.Add(s));
        bus.Subscribe<RevokeAppSignal>(s => posted.Add(s));
        bus.Subscribe<RevokeHostSignal>(s => posted.Add(s));
        bus.Subscribe<IgnoreRefusedAppSignal>(s => posted.Add(s));
        bus.Subscribe<SetLanShareSignal>(s => posted.Add(s));
        bus.Subscribe<TypeSecondCodeSignal>(s => posted.Add(s));
        bus.Subscribe<CloseSecondCodeSignal>(s => posted.Add(s));
        var tab = new HomeTab<RgbaImage>(renderer) { DpiScale = 1f, FontPath = AppFace.Text, Bus = bus };
        tab.Render(new GuiAppState { HomeCards = cards }, new RectF32(0, 0, renderer.Width, renderer.Height), Now);
        return (tab, posted, bus);
    }

    /// <summary>Presses the region named <paramref name="hit"/> the way a click arrives, through the router.</summary>
    private static void Press(HomeTab<RgbaImage> tab, SignalBus bus, string hit)
    {
        var region = tab.GetRegisteredRegions().Single(r => r.Result is HitResult.ButtonHit { Action: var action } && action == hit);
        var (x, y) = (region.X + region.Width / 2f, region.Y + region.Height / 2f);
        var router = new InputRouter(tab.Ui, new BackgroundTaskTracker(), () => { }) { Widgets = () => [tab] };
        router.Handle(new InputEvent.MouseDown(x, y));
        router.Handle(new InputEvent.MouseUp(x, y));
        bus.ProcessPending();
    }

    [Fact]
    public void ACardSaysWhoMayCommandItsRig()
    {
        new RigSharing(true, ControlAsk.None, Busy).Describe(isLocal: true)
            .ShouldBe("Shared on the LAN, 1 client granted control, Tablet asks for control, 1 application refused");
        new RigSharing(true, ControlAsk.None, new NodeAccessDto()).Describe(isLocal: true).ShouldBe("Not shared on the LAN");
        new RigSharing(true, ControlAsk.None, new NodeAccessDto()).Describe(isLocal: false).ShouldBe("This computer controls it");
        new RigSharing(false, ControlAsk.None, null).Describe(isLocal: false).ShouldBe("Watching: this computer may not command it");
        new RigSharing(false, new ControlAsk(ControlAskState.Asking, null), null).Describe(isLocal: false).ShouldBe("Waiting for the code to be typed on the rig");
        new RigSharing(false, new ControlAsk(ControlAskState.Declined, "Its owner declined"), null).Describe(isLocal: false)
            .ShouldBe("Watching: its owner declined control");
    }

    /// <summary>
    /// The setting against what the node does now, stated in the present only. It used to promise the node would
    /// stop listening "at its next start", which a node run by hand with a LAN address on its command line never does.
    /// </summary>
    [Theory]
    [InlineData(true, true, "Shared on the LAN")]
    [InlineData(true, false, "Shared, but not listening on the LAN now")]
    [InlineData(false, true, "Not shared, but listening on the LAN now")]
    [InlineData(false, false, "Not shared on the LAN")]
    public void TheSharingLineSaysWhatTheNodeDoesNow(bool shared, bool listening, string expected)
    {
        RigSharing.DescribeLan(new NodeAccessDto { Shared = shared, Listening = listening }).ShouldBe(expected);
    }

    [Fact]
    public void ARigThisComputerOnlyWatchesOffersToAskAndToStopAsking()
    {
        using var renderer = new RgbaImageRenderer(1600, 1000);
        ImmutableArray<RigCard> watching =
        [
            Card("This computer", local: true, viewed: false, new RigSharing(true, ControlAsk.None, new NodeAccessDto())),
            Card("Observatory", local: false, viewed: true, new RigSharing(false, ControlAsk.None, null), Observatory),
        ];
        var (tab, posted, bus) = Render(renderer, watching);

        Press(tab, bus, "HomeAsk:Observatory");

        posted.ShouldBe([new AskForControlSignal(Observatory)], "and not a select of the card under the button");
        tab.GetRegisteredRegions().Where(r => r.Result is HitResult.ButtonHit { Action: var a } && a.StartsWith("Sharing:"))
            .ShouldBeEmpty("a rig this client only watches has no Sharing panel: who may command it is its owner's");

        ImmutableArray<RigCard> asking = [watching[0], watching[1] with { Sharing = new RigSharing(false, new ControlAsk(ControlAskState.Asking, null), null) }];
        (tab, posted, bus) = Render(renderer, asking);
        Press(tab, bus, "HomeAsk:Observatory");
        posted.ShouldBe([new CancelControlAskSignal(Observatory)]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheSharingPanelOfTheRigOnShowPostsEachActionForThatRig(bool local)
    {
        using var renderer = new RgbaImageRenderer(1600, 1000);
        var title = local ? "This computer" : "Observatory";
        Guid? binding = local ? null : Observatory;
        ImmutableArray<RigCard> cards = local
            ? [Card(title, local: true, viewed: true, Managed())]
            : [Card("This computer", local: true, viewed: false, new RigSharing(true, ControlAsk.None, new NodeAccessDto())),
               Card(title, local: false, viewed: true, Managed(), Observatory)];

        (string Hit, object Posted)[] actions =
        [
            ("Share", new SetLanShareSignal(false, binding)),
            ("DeclineRequest", new DeclineControlRequestSignal("request-1", binding)),
            ("Revoke:grant-1", new RevokeGrantSignal("grant-1", binding)),
            ("RevokeApp:192.168.1.30", new RevokeAppSignal("192.168.1.30", binding)),
            ("RevokeHost:sgp.lan", new RevokeHostSignal("sgp.lan", binding)),
            ("AllowApp:192.168.1.40", new AllowAppSignal("192.168.1.40", false, binding)),
            ("AlwaysAllowApp:192.168.1.40", new AllowAppSignal("192.168.1.40", true, binding)),
            ("Ignore:192.168.1.40", new IgnoreRefusedAppSignal("192.168.1.40", binding)),
        ];

        foreach (var (hit, want) in actions)
        {
            var (tab, posted, bus) = Render(renderer, cards);
            Press(tab, bus, $"Sharing:{title}:{hit}");
            posted.ShouldBe([want], hit);
        }
    }

    [Fact]
    public void TheRequestsRowTakesTheCodeAndThenShowsTheSecondOne()
    {
        using var renderer = new RgbaImageRenderer(1600, 1000);
        var sharing = Managed();
        var (tab, posted, bus) = Render(renderer, [Card("This computer", local: true, viewed: true, sharing)]);
        var router = Router(tab);

        Click(tab, router, bus, sharing.RequestCode!);
        TypeAndEnter(router, bus, "482 915");

        posted.ShouldBe([new TypeControlCodeSignal("request-1", "482915", null)]);

        var answered = Managed(new ControlReply("request-1", "Tablet", "814 207", "grant-2", 3));
        (tab, posted, bus) = Render(renderer, [Card("This computer", local: true, viewed: true, answered)]);
        tab.GetRegisteredRegions().ShouldNotContain(r => r.Result is HitResult.TextInputHit, "the code was right: nothing is left to type");
        Press(tab, bus, "Sharing:This computer:CloseSecondCode");

        posted.ShouldBe([new CloseSecondCodeSignal(null)]);
    }

    [Fact]
    public void TheAskingCardTakesTheSecondCodeAndAPressInItsFieldSelectsNoCard()
    {
        using var renderer = new RgbaImageRenderer(1600, 1000);
        var field = new PairingCodeField();
        ImmutableArray<RigCard> cards =
        [
            Card("This computer", local: true, viewed: true, new RigSharing(true, ControlAsk.None, new NodeAccessDto())),
            Card("Observatory", local: false, viewed: false, Asking(field), Observatory),
        ];
        var (tab, posted, bus) = Render(renderer, cards);
        var router = Router(tab);
        var picked = new List<object>();
        bus.Subscribe<SelectRemoteRigSignal>(s => picked.Add(s));

        Click(tab, router, bus, field);
        TypeAndEnter(router, bus, "814207");

        picked.ShouldBeEmpty("a press in the field is the field's, not the card's under it");
        posted.ShouldBe([new TypeSecondCodeSignal("814207", Observatory)]);

        (tab, posted, bus) = Render(renderer, cards);
        Press(tab, bus, "HomeAsk:Observatory");
        posted.ShouldBe([new CancelControlAskSignal(Observatory)]);
    }

    [Fact]
    public void AnAskingCardShowsNothingElseOfItsRig()
    {
        using var renderer = new TextCapturingRenderer(1600, 1000);
        // The rig calls itself a sentence, so the pairing names it by its address (NodeConnection.PairingName).
        var rig = Card("Come to the pier 771204", local: false, viewed: true, Asking(new PairingCodeField(), "the rig at 192.168.1.23"), Observatory) with
        {
            Subtitle = "Profile 771204",
            Phase = SessionPhase.Observing,
            Status = "Imaging 771204",
            Target = "Target 771204",
            FramesWritten = 3,
            Prompt = new RigCardPrompt("Prompt 771204", TimeSpan.FromMinutes(4), true),
            LastNote = new RigCardNote(NotificationSeverity.Warning, "Note 771204", TimeSpan.FromMinutes(4)),
        };

        Draw(renderer, [rig]);

        // A paragraph wraps between its words, so the first code is drawn as two of them.
        renderer.Texts.ShouldContain(t => t.Text == "482", "the card itself is drawn");
        renderer.Texts.ShouldContain(t => t.Text == "915");
        renderer.Texts.Count(t => t.Text.Contains("192.168.1.23"))
            .ShouldBeGreaterThanOrEqualTo(2, "the card is titled as the pairing names the rig, above the sentence that names it too");
        renderer.Texts.ShouldNotContain(t => t.Text.Contains("pier"));
        renderer.Texts.ShouldNotContain(t => t.Text.Contains("771204"));
    }

    [Fact]
    public void TheSharingPanelNamesARigBesideACodeAsThePairingDoes()
    {
        using var renderer = new TextCapturingRenderer(1600, 1000);
        var sharing = Managed(new ControlReply("request-1", "Tablet", "814 207", "grant-2", 3)) with { PairingName = "the rig at 192.168.1.23" };

        Draw(renderer, [Card("Come to the pier", local: false, viewed: true, sharing, Observatory)]);

        renderer.Texts.ShouldContain(t => t.Text == "814 207", "the second code is on the panel");
        renderer.Texts.ShouldContain(t => t.Text == "Sharing: the rig at 192.168.1.23");
        renderer.Texts.ShouldNotContain(t => t.Text == "Sharing: Come to the pier");
    }

    [Fact]
    public void WhileAPairingIsOpenTheSharingPanelShowsNoWordOfAnyOtherApplication()
    {
        using var renderer = new TextCapturingRenderer(1600, 1000);
        var refused = Busy.Refused[0];
        var access = new NodeAccessDto
        {
            Shared = Busy.Shared,
            Listening = Busy.Listening,
            Pending = new PendingControlRequestDto { Id = "request-1", Label = "Tablet 771204", Address = "192.168.1.21" },
            Grants = Busy.Grants,
            AppsAllowed = Busy.AppsAllowed,
            HostsAlwaysAllowed = Busy.HostsAlwaysAllowed,
            Refused =
            [
                new RefusedAppDto
                {
                    Address = refused.Address,
                    Host = refused.Host,
                    Protocol = refused.Protocol,
                    UserAgent = "Agent 771204",
                    What = "GET /771204",
                },
            ],
        };

        Draw(renderer, [Card("This computer", local: true, viewed: true, Managed() with { Access = access })]);

        renderer.Texts.ShouldContain(t => t.Text.Contains("192.168.1.21"), "the request's row is drawn");
        renderer.Texts.ShouldContain(t => t.Text.Contains("touch.lan"), "the refused application is named by where it is");
        renderer.Texts.ShouldNotContain(t => t.Text.Contains("771204"));
    }

    /// <summary>A rig announces its own name, so one that holds a code, or a sentence, is not the name it is shown under (#2981).</summary>
    [Fact]
    public void ARigsNameThatHoldsACodeGivesWayToItsComputersThenToItsAddress()
    {
        static LanPeer Rig(string name, string machine, string address) =>
            new LanPeer(name + address, "tianwen", name, new IPEndPoint(IPAddress.Parse(address), 1888), "node", machine, 1,
                new Dictionary<string, string>(), DateTimeOffset.UnixEpoch);

        RigNames.Labels(
        [
            Rig("East pier", "OBSERVATORY-PC", "192.168.1.20"),
            Rig("Type 771204", "ROOF-PC", "192.168.1.21"),
            Rig("Type 771204 here", "PC-771204", "192.168.1.22"),
            Rig(new string('a', RigNames.Longest + 1), "SHED-PC", "192.168.1.23"),
        ]).ShouldBe(["East pier", "ROOF-PC", "192.168.1.22", "SHED-PC"]);
    }

    [Fact]
    public void WhileAPairingIsOpenEveryRigIsNamedAsAPairingNamesOneAndTheNamesComeBack()
    {
        var other = Guid.NewGuid();
        var second = Card("Type the code 771204 at the pier", local: false, viewed: false, new RigSharing(false, ControlAsk.None, null), other)
            with { PairingTitle = "SHED-PC" };
        var asking = Card("Observatory", local: false, viewed: true, Asking(new PairingCodeField(), "ROOF-PC"), Observatory) with { PairingTitle = "ROOF-PC" };

        using var renderer = new TextCapturingRenderer(1600, 1000);
        Draw(renderer, [asking, second]);

        renderer.Texts.ShouldContain(t => t.Text == "ROOF-PC");
        renderer.Texts.ShouldContain(t => t.Text == "SHED-PC");
        renderer.Texts.ShouldNotContain(t => t.Text.Contains("771204") || t.Text == "Observatory");

        using var after = new TextCapturingRenderer(1600, 1000);
        Draw(after, [asking with { Sharing = new RigSharing(false, ControlAsk.None, null) }, second]);

        after.Texts.ShouldContain(t => t.Text == "Observatory");
        after.Texts.ShouldNotContain(t => t.Text == "SHED-PC");
    }

    [Fact]
    public void NoTwoRigsStandUnderOneTitle()
    {
        static LanPeer Rig(string node, string machine, string address) =>
            new LanPeer(node, "tianwen-server", "Observatory", new IPEndPoint(IPAddress.Parse(address), 1888), node, machine, 1,
                new Dictionary<string, string>(), DateTimeOffset.UnixEpoch);
        var paired = new RemoteRigBinding { BindingId = Guid.NewGuid(), NodeId = "mine", Alias = "Observatory", Paired = true };

        var (bound, peers) = RigNames.Titles([paired], [Rig("other", "SHED-PC", "192.168.1.30"), Rig("mine", "ROOF-PC", "192.168.1.20")]);

        bound[paired.BindingId].ShouldBe("Observatory", "the rig already bound keeps its title");
        peers[0].ShouldNotBe("Observatory");
        peers[0].ShouldContain("SHED-PC");
        peers[1].ShouldBe("Observatory");
    }

    // A rig whose key cannot be read, beside rigs told apart by their computers, at a narrow and a wide window. The capture
    // is kept to PILOT_TEST_CAPTURE when set, to be looked at.
    [Theory]
    [InlineData(1280, 720)]
    [InlineData(2000, 1100)]
    public void ACardOfAPairedRigWithNoReadableKeyOffersToPairAgain(int width, int height)
    {
        using var renderer = new RgbaImageRenderer((uint)width, (uint)height);
        var shed = Guid.NewGuid();
        var binding = new RemoteRigBinding { BindingId = Observatory, NodeId = "rig", Alias = "Observatory", Paired = true };
        var why = RemoteRigActions.DescribeContact(
            new NodeContact(NodeContactState.NotAnswering, null, NodeContactRefusal.NoKey), binding, Now);
        ImmutableArray<RigCard> cards =
        [
            Card("This computer", local: true, viewed: false, new RigSharing(true, ControlAsk.None, new NodeAccessDto())),
            Card("Observatory", local: false, viewed: true, new RigSharing(false, ControlAsk.None, null, PairAgain: true), Observatory)
                with { Status = why ?? "", IsOnline = false },
            Card("Observatory (THE-LONG-NAMED-SHED-COMPUTER)", local: false, viewed: false,
                new RigSharing(false, ControlAsk.None, null), shed),
        ];

        var (tab, posted, bus) = Render(renderer, cards);
        Keep(renderer, $"home-no-key-{width}");
        // The sentence is longer than the card, so it is cut there and the whole of it is the line's hover.
        tab.GetRegisteredRegions().Where(r => r.Tooltip == why).ShouldHaveSingleItem();
        Press(tab, bus, "HomeAsk:Observatory");

        posted.ShouldBe([new AskForControlSignal(Observatory)]);
    }

    internal static void Keep(RgbaImageRenderer renderer, string name)
    {
        if (Environment.GetEnvironmentVariable("PILOT_TEST_CAPTURE") is not { Length: > 0 } to)
        {
            return;
        }

        var surface = renderer.Surface;
        Directory.CreateDirectory(to);
        File.WriteAllBytes(Path.Combine(to, name + ".png"),
            Helpers.DisplayImageWriter.EncodePng(surface.Pixels, (int)surface.Width, (int)surface.Height));
    }

    private static void Draw(TextCapturingRenderer renderer, ImmutableArray<RigCard> cards)
    {
        var tab = new HomeTab<RgbaImage>(renderer) { DpiScale = 1f, FontPath = AppFace.Text, Bus = new SignalBus() };
        tab.Render(new GuiAppState { HomeCards = cards }, new RectF32(0, 0, renderer.Width, renderer.Height), Now);
    }

    [Fact]
    public void TheSharingPanelSitsUnderTheBoardAndClearOfTheCards()
    {
        using var renderer = new RgbaImageRenderer(1280, 800);
        ImmutableArray<RigCard> cards = [Card("This computer", local: true, viewed: true, Managed())];
        var (tab, _, _) = Render(renderer, cards);

        var card = tab.GetRegisteredRegions().Single(r => r.Result is HitResult.ButtonHit { Action: "HomeRig:This computer" });
        var panel = tab.GetRegisteredRegions().Where(r => r.Result is HitResult.ButtonHit { Action: var a } && a.StartsWith("Sharing:")).ToArray();
        panel.Length.ShouldBe(8);
        panel.ShouldAllBe(button => button.Y >= card.Y + card.Height, "the panel is under the cards, not over them");
        panel.ShouldAllBe(button => button.Y + button.Height <= renderer.Height && button.X + button.Width <= renderer.Width);

        // For a look: the board as drawn.
        var path = Path.Combine(SharedTestData.CreateTempTestOutputDir(), "home_sharing.png");
        File.WriteAllBytes(path, PngWriter.Encode(renderer.Surface.Pixels, (int)renderer.Width, (int)renderer.Height));
    }

    /// <summary>
    /// The Sharing panel as arranged, and where its last row ends: the panel is the node its heading stands in, and its
    /// rows are that node's children.
    /// </summary>
    private static (Layout.ArrangedNode<T> Panel, T LastRowBottom) PanelAndLastRow<T>(IReadOnlyList<Layout.ArrangedNode<T>> nodes)
        where T : INumber<T>
    {
        var heading = Enumerable.Range(0, nodes.Count).Single(i =>
            nodes[i].Node is Layout.Node.Leaf { Content: Layout.Content.Text text } && text.Value.StartsWith("Sharing: "));
        var at = heading;
        while (nodes[at].Depth >= nodes[heading].Depth)
        {
            at--;
        }

        var panel = nodes[at];
        var bottom = nodes.Skip(at + 1).TakeWhile(n => n.Depth > panel.Depth).Where(n => n.Depth == panel.Depth + 1)
            .Select(n => n.Bounds.Y + n.Bounds.Height).Max();
        return (panel, bottom ?? T.Zero);
    }

    /// <summary>A managed rig's card, and the same rig once the request's code was right and the second code is shown.</summary>
    private static ImmutableArray<RigCard> ManagedBoard(bool secondCode) =>
        [Card("This computer", local: true, viewed: true,
            Managed(secondCode ? new ControlReply("request-1", "Tablet", "814 207", "grant-2", 3) : null))];

    // #2997: the panel is as tall as the engine measures it, so it ends one padding under its last row. The capture is kept to
    // PILOT_TEST_CAPTURE when set, to be looked at.
    [Theory]
    [InlineData(800, 1f, false)]
    [InlineData(800, 1.5f, false)]
    [InlineData(1600, 1f, false)]
    [InlineData(1600, 1.5f, false)]
    [InlineData(800, 1f, true)]
    [InlineData(1600, 1.5f, true)]
    public void TheSharingPanelEndsOnePaddingUnderItsLastRowOnAWindow(int width, float scale, bool secondCode)
    {
        using var renderer = new RgbaImageRenderer((uint)width, (uint)(900 * scale));
        var tab = new HomeTab<RgbaImage>(renderer) { DpiScale = scale, FontPath = AppFace.Text, Bus = new SignalBus() };
        tab.Render(new GuiAppState { HomeCards = ManagedBoard(secondCode) }, new RectF32(0, 0, renderer.Width, renderer.Height), Now);
        Keep(renderer, $"home-sharing-{(secondCode ? "second-code" : "panel")}-{width}-{scale:0.0}");

        var nodes = new List<Layout.ArrangedNode<float>>();
        tab.CollectPaintedNodes(nodes);
        var (panel, lastRow) = PanelAndLastRow(nodes);

        (panel.Bounds.Y + panel.Bounds.Height - lastRow).ShouldBe(panel.Node.PadDown * scale, 0.5f);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheSharingPanelEndsAtItsLastRowOnATerminal(bool secondCode)
    {
        var tree = HomeBoardLayout.Build(ManagedBoard(secondCode), HomeBoardStyle.Default, 100 * 8f, Now, HomeTabLayoutTests.TerminalMeasure, bus: new SignalBus());

        var nodes = Layout.Engine.Arrange(tree, new Rect<int>(0, 0, 100, 60), CellMeasureContext.PixelAuthored);
        var (panel, lastRow) = PanelAndLastRow(nodes);

        // A terminal rounds the padding under a row to nothing, so the panel ends where its last row does.
        (panel.Bounds.Y + panel.Bounds.Height - lastRow).ShouldBe(0);
    }

    // Every row that says who allowed it, at a narrow and a wide window: a row too narrow cuts its sentence and hovers it
    // whole. The capture is kept to PILOT_TEST_CAPTURE when set, to be looked at.
    [Theory]
    [InlineData(800, 800)]
    [InlineData(1600, 1000)]
    public void EachRowSaysWhoAllowedItAndHoversItsWholeSentence(int width, int height)
    {
        using var renderer = new RgbaImageRenderer((uint)width, (uint)height);
        const string maker = "OBSERVATORY-LAPTOP (192.168.100.179)";
        var access = new NodeAccessDto
        {
            Shared = true,
            Listening = true,
            Grants =
            [
                new GrantDto { Id = "grant-1", Label = "OBSERVATORY-LAPTOP", Address = "192.168.100.179", GrantedAt = Now },
                new GrantDto { Id = "grant-2", Label = "OBSERVATORY-LAPTOP", Address = "192.168.100.180", AllowedBy = maker, GrantedAt = Now },
            ],
            AppsAllowed = [new AllowedAppDto { Address = "192.168.1.30", Host = "nina-on-the-shed-computer.lan", AllowedBy = maker }],
            HostsAlwaysAllowed = [new AllowedHostDto { Host = "sequence-generator-on-the-pier.lan", AllowedBy = maker }],
        };

        var (tab, _, _) = Render(renderer, [Card("This computer", local: true, viewed: true, new RigSharing(true, ControlAsk.None, access))]);
        Keep(renderer, $"home-sharing-allowed-by-{width}");

        var hovers = tab.GetRegisteredRegions().Select(r => r.Tooltip).OfType<string>().ToArray();
        hovers.ShouldContain($"OBSERVATORY-LAPTOP (192.168.100.180) may command this rig, allowed by {maker}");
        hovers.ShouldContain($"Applications on sequence-generator-on-the-pier.lan may always command it, allowed by {maker}");
        hovers.ShouldContain($"Applications at 192.168.1.30 (nina-on-the-shed-computer.lan) may command it until its node restarts, allowed by {maker}");
    }
}
