using System.Net;
using System.Threading.Tasks;
using DIR.Lib;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TianWen.Hosting;
using TianWen.Hosting.Dto;
using TianWen.UI.Abstractions;
using Xunit;

namespace TianWen.Lib.Tests.Functional;

/// <summary>
/// A request for control of this computer's rig is put to whoever is at it (P6b of docs/plans/hardware-in-the-server.md,
/// #1021): the node pushes that its access changed, the handler's per-frame poll reads it, and the question is drawn over
/// this computer's Live Session view, brought to the front; an answer there is the node's, and a question put away stays
/// away while the same request waits. The GUI's own handler over this computer's node.
/// </summary>
[Collection("NodeProcesses")]
public class ControlRequestOnThisComputerTests(ITestOutputHelper output)
{
    [Fact(Timeout = 60_000)]
    public async Task ARequestIsPutToWhoeverIsAtThisComputerAndTheirCodeIsTheNodes()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var h = await GuiNodeHarness.StartAsync(output, ct);
        h.AppState.ActiveTab = GuiTab.Planner;
        var access = h.Node.App.Services.GetRequiredService<NodeAccess>();
        var view = h.Contexts.Local.LiveSession;

        using var laptop = await AskingWindow.AskAsync(access, "laptop", IPAddress.Parse("192.168.1.20"), ct);
        await h.UntilAsync("the control request to reach the Live Session view", () =>
        {
            h.Handler.PollPreviewTelemetry();
            return view.ControlRequest is not null;
        }, ct);

        view.ControlRequest.ShouldNotBeNull().Label.ShouldBe("laptop");
        h.AppState.ActiveTab.ShouldBe(GuiTab.LiveSession, "the question is brought to the front");
        h.Contexts.Active.ShouldBeSameAs(h.Contexts.Local);

        // Typed into the card's field and sent with its Enter, as a person does: the field's own keys, no tab.
        var code = view.ControlCode;
        code.Send = typed => h.Post(new TypeControlCodeSignal(view.ControlRequest.ShouldNotBeNull().Id, typed));
        TextInputInteraction.HandleText(code.Input, TianWen.Hosting.Api.PairingCode.Spaced(laptop.Code));
        code.Input.OnKeyOverride.ShouldNotBeNull()(TextInputKey.Enter).ShouldBeTrue();
        await h.UntilSettledAsync(ct);
        h.Handler.PollPreviewTelemetry();

        view.ControlRequest.ShouldNotBeNull("the second code is shown where the question stood");
        view.ControlReply.ShouldNotBeNull().SecondCode.ShouldBe(TianWen.Hosting.Api.PairingCode.Spaced(laptop.SecondCode));
        access.Poll(laptop.Ticket.Id, laptop.Ticket.Secret).State.ShouldBe(ControlRequestState.Granted);
        h.Local.Reply.ShouldNotBeNull().SecondCode.ShouldBe(TianWen.Hosting.Api.PairingCode.Spaced(laptop.SecondCode), "shown here, to be typed on the asking window");

        h.Post(new CloseSecondCodeSignal());
        h.Handler.PollPreviewTelemetry();
        view.ControlRequest.ShouldBeNull("closed, it is put away");
        h.Local.Reply.ShouldBeNull("and the Home card shows it no more");
    }

    [Fact(Timeout = 60_000)]
    public async Task AQuestionPutAwayStaysAwayWhileTheSameRequestWaits()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var h = await GuiNodeHarness.StartAsync(output, ct);
        var access = h.Node.App.Services.GetRequiredService<NodeAccess>();
        var view = h.Contexts.Local.LiveSession;
        using var laptop = await AskingWindow.AskAsync(access, "laptop", IPAddress.Parse("192.168.1.20"), ct);
        await h.UntilAsync("the waiting control request to reach the Live Session view", () =>
        {
            h.Handler.PollPreviewTelemetry();
            return view.ControlRequest is not null;
        }, ct);

        h.Post(new DismissControlRequestSignal());
        await h.Local.RefreshAccessNowAsync(ct);
        h.Handler.PollPreviewTelemetry();

        view.ControlRequest.ShouldBeNull("put away, it waits in the Sharing panel");
        h.Local.Access.ShouldNotBeNull().Pending.ShouldNotBeNull("the request still waits, for the Sharing panel to answer");
    }
}
