using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LAN.Lib;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Shouldly;
using TianWen.Hosting;
using TianWen.Lib.Devices;
using TianWen.Lib.Imaging;
using TianWen.Lib.Sequencing;
using TianWen.UI.Abstractions;
using Xunit;

namespace TianWen.Lib.Tests.Functional;

/// <summary>
/// The whole way of #2981 as two people go it: a window on one computer asks a rig on another for control, each person
/// types the code the other one's screen shows, and the window then runs the rig. Both computers have a window of their
/// own, each with its own data folder, so no code is read out of the node, and every step is a signal a window's controls
/// post. The rig's host notes for each request over TCP whether its connection was encrypted: after the pairing none of
/// this window's came over a plain one, and no command ever did but the pairing's own.
/// </summary>
[Collection("NodeProcesses")]
public sealed class PairedRigWholeWayTests(ITestOutputHelper output)
{
    /// <summary>M 81: circumpolar at the rigs' site (48.2 N), so it is schedulable whatever night the test runs on.</summary>
    private static readonly Target M81 = new Target(9.926, 69.07, "M 81", null);

    /// <summary>One request over the rig's TCP port; <see cref="Peer"/> is null where the connection was plain.</summary>
    private sealed record Seen(string Method, string Path, LanPeerKey? Peer);

    /// <summary>Notes each request the rig's node gets over TCP, in front of every route it has.</summary>
    private sealed class NoteEachRequest(ConcurrentQueue<Seen> seen) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((context, then) =>
            {
                // The socket is this computer's own and needs no encryption; a connection to it has no address.
                if (context.Connection.LocalIpAddress is not null)
                {
                    seen.Enqueue(new Seen(context.Request.Method, context.Request.Path.Value ?? "",
                        context.Features.Get<EncryptedPeer>()?.Key));
                }
                return then(context);
            });
            next(app);
        };
    }

    [Fact(Timeout = 90_000)]
    public async Task AWindowPairsWithARigByTheTwoTypedCodesAndThenRunsItEncryptedAllTheWay()
    {
        var ct = TestContext.Current.CancellationToken;
        var seen = new ConcurrentQueue<Seen>();
        await using var h = await GuiNodeHarness.StartAsync(output, ct);
        var (node, rig, profile) = await h.ConnectRigAsync(output, ct, paired: false, withItsOwnSocket: true,
            configure: services => services.AddSingleton<IStartupFilter>(new NoteEachRequest(seen)));
        var bindingId = rig.Binding.BindingId;
        var rigWindow = await h.ConnectRigWindowAsync(output, node, ct);

        var plane = new float[48, 64];
        for (var y = 0; y < 48; y++)
        {
            for (var x = 0; x < 64; x++)
            {
                plane[y, x] = 1000 + (x * 7 + y * 13) % 64;
            }
        }
        var frame = new Image([plane], BitDepth.Int16, maxValue: 65535, minValue: 0, pedestal: 0, default);
        node.Factory.OnCreated = controlled =>
        {
            RemoteSessionMirrorTests.Observing(controlled.Session);
            controlled.Session.LastCapturedImages.Returns([frame]);
            controlled.Session.LastCapturedImageNumber(0).Returns(1);
        };
        node.Factory.Initialised.TrySetResult();

        // The two people. The one at the window asks, and the rig's window shows the question.
        h.Post(new AskForControlSignal(bindingId));
        var shown = await NodeWait.UntilAsync("the window to show the code to type on the rig", _ =>
        {
            h.Tracker.ProcessCompletions(Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
            return ValueTask.FromResult((rig.Ask.Code, $"{rig.Ask.State} {rig.Ask.Message}"));
        }, ct);
        var question = await NodeWait.UntilAsync("the rig's window to show the question", _ =>
        {
            Frame(rigWindow);
            return ValueTask.FromResult((rigWindow.Contexts.Local.LiveSession.ControlRequest, "no question yet"));
        }, ct);

        // The one at the rig types what the window shows, and the rig's window shows the second code.
        Type(rigWindow, new TypeControlCodeSignal(question.Id, TianWen.Hosting.Api.PairingCode.Bare(shown)));
        var second = await NodeWait.UntilAsync("the rig's window to show the second code", _ =>
        {
            Frame(rigWindow);
            return ValueTask.FromResult((rigWindow.Contexts.Local.LiveSession.ControlReply?.SecondCode, "no second code yet"));
        }, ct);

        // The one at the window types that, and the connection is made anew.
        await h.UntilAsync("the window to ask for the rig's code", () =>
        {
            Frame(h);
            return rig.Ask.State == ControlAskState.AwaitingSecondCode;
        }, ct);
        h.Post(new TypeSecondCodeSignal(TianWen.Hosting.Api.PairingCode.Bare(second), bindingId));
        var paired = await NodeWait.UntilAsync("the window's connection to the rig to be made anew, and to command", _ =>
        {
            h.Handler.BeatNodes();
            Frame(h);
            var found = h.Handler.Rigs.Find(bindingId);
            return ValueTask.FromResult((found is { MayCommand: true } && !ReferenceEquals(found, rig) ? found : null,
                $"{found?.MayCommand}, {(ReferenceEquals(found, rig) ? "the old connection" : "anew")}"));
        }, ct);
        paired.Transport.IsEncrypted.ShouldBeTrue();
        h.Contexts.Active.ShouldBeSameAs(rig.Context, "the rig's view comes back by itself");
        var afterPairing = seen.Count;
        var window = (await h.AppState.RigKeys.ShouldNotBeNull().OwnForPairingAsync(ct)).Public;

        // A run, started from this window's own plan for that rig.
        await h.UntilAsync("the rig's view to have its profile, and to be planned with it", () =>
        {
            Frame(h);
            h.Handler.CheckRecompute();
            return paired.Context.RigProfile is not null && !h.Planner.NeedsRecompute;
        }, ct);
        await h.UntilSettledAsync(ct);
        h.Planner.AstroDark.ShouldNotBe(default, "premise: the planner has tonight's night");
        h.Planner.Proposals = [new ProposedObservation(M81)];
        h.Session.InitializeFromProfile(paired.Context.RigProfile.ShouldNotBeNull(), h.AppState.CameraCapabilitiesOf);
        h.Post(new StartSessionSignal());
        await h.UntilAsync("the rig's node to make the session", () =>
        {
            Frame(h);
            return !node.Factory.Created.IsEmpty;
        }, ct);
        var run = node.Factory.Created.Last();
        await run.Started.Task.WaitAsync(ct);
        run.Observations.ShouldHaveSingleItem().Target.Name.ShouldBe("M 81");
        run.Configuration.SiteLatitude.ShouldBe(profile.Data.ShouldNotBeNull().SiteLatitude.ShouldNotBeNull(), 1e-9);

        // A prompt the run raises is held for this window, which shows it and answers it.
        var view = paired.Context.LiveSession;
        await h.UntilAsync("the view to learn of the run", () =>
        {
            Frame(h);
            return view.IsRunning;
        }, ct);
        var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        run.Session.PromptRequested += Raise.EventWith(run.Session, new SessionPromptEventArgs(
            "Manual flat panel", "Switch on the flat panel for OTA 1, then Continue.",
            "Continue", "Cancel", answer, requiresPhysicalPresence: true, defaultIfUnanswerable: false));
        await h.UntilAsync("the window to show the run's prompt", () =>
        {
            Frame(h);
            return view.PendingPrompt is not null;
        }, ct);
        h.Post(new RespondSessionPromptSignal(Proceed: true));
        (await answer.Task.WaitAsync(ct)).ShouldBeTrue("the answer went to the rig's run");

        // The frames come to the pane.
        h.AppState.ActiveTab = GuiTab.LiveSession;
        Image? got = null;
        await h.UntilAsync("the rig's frame in the live pane", () =>
        {
            Frame(h);
            got = view.LastCapturedImages is [{ } image, ..] ? image : null;
            return got is not null;
        }, ct);
        got.ShouldNotBeNull().GetChannelSpan(0).SequenceEqual(frame.GetChannelSpan(0)).ShouldBeTrue("the node's frame, bit for bit");

        // And the run is aborted.
        h.Post(new ConfirmAbortSessionSignal());
        await run.Cancelled.Task.WaitAsync(ct);
        run.Finalise.TrySetResult();
        await node.UntilTheNodeIsIdleAsync(ct);

        // What the rig's host saw. Every request after the pairing is this window's, encrypted to the key that paired.
        var requests = seen.ToArray();
        var after = requests[afterPairing..];
        foreach (var request in after)
        {
            output.WriteLine($"{request.Method} {request.Path} {(request.Peer is null ? "plain" : "encrypted")}");
        }
        after.ShouldAllBe(request => request.Peer == window, "no request of the paired window came over a plain connection");
        after.ShouldContain(request => request.Method == "POST" && request.Path.EndsWith("/session/start", StringComparison.Ordinal));
        after.ShouldContain(request => request.Method == "POST" && request.Path.EndsWith("/session/prompt/respond", StringComparison.Ordinal));
        after.ShouldContain(request => request.Method == "POST" && request.Path.EndsWith("/session/abort", StringComparison.Ordinal));
        after.ShouldContain(request => request.Method == "GET" && request.Path.StartsWith("/api/v1/frames/", StringComparison.Ordinal),
            "the frame on show came over it too");
        // The pairing itself was asked over a plain one, which is what says the host tells the two apart. And before the
        // window was paired, the only commands over a plain connection were the pairing's own.
        requests.ShouldContain(request => request.Path == "/api/v1/node/control/requests" && request.Peer == null);
        requests.Where(static request => request.Method != "GET" && request.Peer is null)
            .ShouldAllBe(static request => request.Path.StartsWith("/api/v1/node/control/requests", StringComparison.Ordinal));
    }

    /// <summary>One pass of a window's host loop: its signals run, its finished work taken in, its views polled.</summary>
    private static void Frame(GuiNodeHarness h)
    {
        h.Bus.ProcessPending(h.Tracker);
        h.Tracker.ProcessCompletions(Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
        h.Handler.PollPreviewTelemetry();
        h.Contexts.PollAll();
    }

    private static void Frame(GuiNodeHarness.GuiClient window)
    {
        window.Bus.ProcessPending(window.Tracker);
        window.Tracker.ProcessCompletions(Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
        window.Handler.BeatNodes();
        window.Handler.PollPreviewTelemetry();
        window.Contexts.PollAll();
    }

    private static void Type<T>(GuiNodeHarness.GuiClient window, T signal) where T : notnull
    {
        window.Bus.Post(signal);
        window.Bus.ProcessPending(window.Tracker);
    }
}
