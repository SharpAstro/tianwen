using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using DIR.Lib;
using TianWen.Hosting.Api;
using TianWen.Hosting.Dto;
using TianWen.Lib.Devices;
using TianWen.Lib.Extensions;
using TianWen.Lib.Sequencing;
using TianWen.RemoteClient;

namespace TianWen.UI.Abstractions
{
    // AppSignalHandler.Access.cs -- who may command a node (P6b of docs/plans/hardware-in-the-server.md, decision 13, #1021):
    // asking a rig for control, and managing who may command this computer's rig, or a rig this client was granted.
    public partial class AppSignalHandler
    {
        /// <summary>
        /// What a request for control from this computer is labelled on the rig's machine: the computer's name, which is who
        /// a person answering it knows. The rig takes it only in the form a computer's name has.
        /// </summary>
        internal static string ControlRequestLabel => Environment.MachineName;

        /// <summary>Wires asking for control and managing who may command a node.</summary>
        private void SubscribeAccess(SignalBus bus)
        {
            bus.Subscribe<AskForControlSignal>(sig =>
            {
                if (NodeOrSay(sig.BindingId) is not { } node) return;
                if (node.MayCommand && node.Mirror.Contact.Refusal != NodeContactRefusal.AnotherKey)
                {
                    Notify(NotificationSeverity.Info, $"This computer already controls {node.PairingName}");
                    return;
                }
                if (node.Ask.IsOpen)
                {
                    return;
                }
                node.SecondCode.Clear();
                // While it is asked, a rig is seen as its asking card and nothing else (#2981), so its view is left.
                (ViewContext View, GuiTab Tab)? left = null;
                if (node is RemoteRigConnection asked && ReferenceEquals(_contexts.Active, asked.Context))
                {
                    left = (asked.Context, _appState.ActiveTab);
                    _contexts.Activate(_contexts.Local);
                    _appState.ActiveTab = GuiTab.Home;
                }
                // The codes are never put into a note: the view of the rig shows them, and a note may be written to the log.
                Notify(NotificationSeverity.Info, $"Asking {node.PairingName} for control: type the code this computer shows on the rig");
                RunTracked("AskForControl", "Asking for control failed", async ct =>
                {
                    var paired = await node.AskForControlAsync(ControlRequestLabel, ct).ConfigureAwait(false);
                    // The pairing has ended: the rig's view comes back by itself, unless somebody has gone elsewhere since.
                    if (left is var (view, tab) && ReferenceEquals(_contexts.Active, _contexts.Local) && _appState.ActiveTab is GuiTab.Home)
                    {
                        _contexts.Activate(view);
                        _appState.ActiveTab = tab;
                    }
                    if (paired)
                    {
                        Notify(NotificationSeverity.Info, $"This computer is paired with {node.PairingName}");
                        await ConnectAnewAsync(node, ct).ConfigureAwait(false);
                        return;
                    }
                    var (severity, said) = node.Ask switch
                    {
                        { State: ControlAskState.Declined } => (NotificationSeverity.Warning, $"{node.PairingName} declined control"),
                        { State: ControlAskState.Failed, Message: var why } => (NotificationSeverity.Warning, $"{node.PairingName} did not grant control: {why}"),
                        _ => (NotificationSeverity.Info, $"Stopped asking {node.PairingName} for control"),
                    };
                    Notify(severity, said);
                }, onFinally: () => _appState.NeedsRedraw = true);
            });

            bus.Subscribe<TypeSecondCodeSignal>(sig =>
            {
                if (NodeOrSay(sig.BindingId) is not { } node) return;
                if (!node.TypeSecondCode(sig.Code))
                {
                    Notify(NotificationSeverity.Warning, $"{node.PairingName} has not shown a code to type here yet");
                }
                _appState.NeedsRedraw = true;
            });

            bus.Subscribe<CancelControlAskSignal>(sig => ConnectionOf(sig.BindingId)?.CancelAsk());

            bus.Subscribe<TypeControlCodeSignal>(sig => AnswerControl(sig.BindingId, sig.RequestId, sig.Code));

            bus.Subscribe<DeclineControlRequestSignal>(sig => AnswerControl(sig.BindingId, sig.RequestId, code: null));

            // Answered later, from the Sharing panel: the question goes, and does not come back for this request.
            bus.Subscribe<DismissControlRequestSignal>(_ => LocalLiveSession.ControlRequest = null);

            bus.Subscribe<CloseSecondCodeSignal>(sig =>
            {
                if (ConnectionOf(sig.BindingId) is { } node)
                {
                    node.Reply = null;
                }
                if (sig.BindingId is null)
                {
                    LocalLiveSession.ControlRequest = null;
                    LocalLiveSession.ControlReply = null;
                }
                _appState.NeedsRedraw = true;
            });

            // A revoke's note is the node's own words, which name everything that ended with it.
            bus.Subscribe<RevokeGrantSignal>(sig => Manage(sig.BindingId, "RevokeGrant", done: null,
                (client, ct) => client.RevokeGrantAsync(sig.GrantId, ct)));

            bus.Subscribe<AllowAppSignal>(sig => Manage(sig.BindingId, "AllowApp", sig.Always
                    ? $"Applications at {sig.Address} may command the rig, and their host name from now on"
                    : $"Applications at {sig.Address} may command the rig until its node restarts",
                (client, ct) => client.AllowAppAsync(sig.Address, sig.Always, ct)));

            bus.Subscribe<RevokeAppSignal>(sig => Manage(sig.BindingId, "RevokeApp", done: null,
                (client, ct) => client.RevokeAppAsync(sig.Address, ct)));

            bus.Subscribe<RevokeHostSignal>(sig => Manage(sig.BindingId, "RevokeHost", done: null,
                (client, ct) => client.RevokeHostAsync(sig.Host, ct)));

            bus.Subscribe<IgnoreRefusedAppSignal>(sig => Manage(sig.BindingId, "IgnoreRefusedApp", $"The refusal of {sig.Address} is forgotten",
                (client, ct) => client.IgnoreRefusedAppAsync(sig.Address, ct)));

            bus.Subscribe<SetLanShareSignal>(sig =>
            {
                if (ManagedNodeOrSay(sig.BindingId) is not { } node) return;
                RunTracked("SetLanShare", "Changing the LAN share failed", async ct =>
                {
                    var set = await node.Client.SetShareAsync(sig.Shared, ct).ConfigureAwait(false);
                    Notify(set.IsSuccess ? NotificationSeverity.Info : NotificationSeverity.Warning,
                        set.Value?.Message ?? set.Error ?? "Sharing was not changed");
                    await node.RefreshAccessNowAsync(ct).ConfigureAwait(false);
                }, onFinally: () => _appState.NeedsRedraw = true);
            });
        }

        /// <summary>
        /// Connects to <paramref name="node"/> anew, over an encrypted connection to the key just kept (#2981): the old
        /// connection is disposed first, the new one takes the same view.
        /// </summary>
        private async Task ConnectAnewAsync(NodeConnection node, CancellationToken cancellationToken)
        {
            if (node is RemoteRigConnection rig)
            {
                // That the computer is paired with the rig is kept with its binding (#2981).
                var bound = rig.BindingAsReached();
                _rigs.Upsert(bound);
                if (!await _logger.CatchAsync(ct => RemoteRigPersistence.SaveAsync(bound, _external, ct), cancellationToken).ConfigureAwait(false)
                    && !cancellationToken.IsCancellationRequested)
                {
                    Notify(NotificationSeverity.Warning, $"Could not save the binding for {bound.Alias}: see the log");
                }
                await RemoteRigActions.ReconnectAsync(rig, _rigs, _contexts, _appState, _timeProvider, _logger, cancellationToken).ConfigureAwait(false);
                return;
            }
            if (node is LocalNodeConnection local && ReferenceEquals(_appState.LocalNode, local))
            {
                var paired = await local.ReconnectPairedAsync(_contexts, cancellationToken).ConfigureAwait(false);
                await paired.RefreshAccessNowAsync(cancellationToken).ConfigureAwait(false);
                _appState.LocalNode = paired;
                _appState.NeedsRedraw = true;
                // The first discovery, which a node that was only watched was not asked for.
                if (paired.MayCommand)
                {
                    _bus.Post(new DiscoverDevicesSignal(IncludeFake: _localNodeIncludeFake || _appState.ActiveProfile?.Data is { ReferencesAnyFakeDevice: true }));
                }
            }
        }

        /// <summary>The person here typed the code that the asking window shows (<paramref name="code"/>), or declined (null).</summary>
        private void AnswerControl(Guid? bindingId, string requestId, string? code)
        {
            if (ManagedNodeOrSay(bindingId) is not { } node) return;
            var asker = node.Access?.Pending is { } pending && pending.Id == requestId ? pending.Label : MachineNames.Unnamed;
            if (code is null && bindingId is null)
            {
                // Declined here, so the question drawn over this computer's view is done with.
                LocalLiveSession.ControlRequest = null;
            }
            RunTracked("AnswerControlRequest", "Answering the request for control failed", async ct =>
            {
                var answered = await node.Client.AnswerControlRequestAsync(requestId, code, ct).ConfigureAwait(false);
                if (answered is not { IsSuccess: true, Value: { } reply })
                {
                    Notify(NotificationSeverity.Warning, answered.Error ?? "The request was not answered");
                }
                else
                {
                    // A second code is taken only as six digits, and only from over the socket or an encrypted connection.
                    var second = reply.SecondCode is { } given && PairingCode.IsWhole(given)
                        && (node.Transport.SocketPath is not null || node.Transport.IsEncrypted) ? PairingCode.Bare(given) : null;
                    node.Reply = new ControlReply(requestId, asker, second is null ? null : PairingCode.Spaced(second),
                        reply.GrantId, reply.TriesLeft);
                    Notify(NotificationSeverity.Info, code is null ? "Declined"
                        : second is not null ? $"That code is right: now type the code this rig shows on {asker}"
                        : reply.TriesLeft > 0 ? $"That is not the code {asker} shows: {reply.TriesLeft} {(reply.TriesLeft == 1 ? "try" : "tries")} left"
                        : "That was the third wrong code, so the request is over");
                }
                await node.RefreshAccessNowAsync(ct).ConfigureAwait(false);
            }, onFinally: () => _appState.NeedsRedraw = true);
        }

        /// <summary>
        /// One act of managing who may command a node, answered by the node, then read again. <paramref name="done"/> is the
        /// note of its success, or null to say what the node said.
        /// </summary>
        private void Manage(Guid? bindingId, string name, string? done, Func<TianWenNodeClient, CancellationToken, Task<NodeResult<string>>> act)
        {
            if (ManagedNodeOrSay(bindingId) is not { } node) return;
            RunTracked(name, "Changing who may command the rig failed", async ct =>
            {
                var result = await act(node.Client, ct).ConfigureAwait(false);
                Notify(result.IsSuccess ? NotificationSeverity.Info : NotificationSeverity.Warning,
                    result.IsSuccess ? done ?? result.Value ?? "Done" : result.Error ?? "The rig did not do it");
                await node.RefreshAccessNowAsync(ct).ConfigureAwait(false);
            }, onFinally: () => _appState.NeedsRedraw = true);
        }

        /// <summary>This computer's node (<paramref name="bindingId"/> null) or a connected rig's, without a word when there is none.</summary>
        private NodeConnection? ConnectionOf(Guid? bindingId) =>
            bindingId is { } id ? _rigs.Find(id) : _appState.LocalNode;

        /// <summary>This computer's node or a connected rig's, or null with a note saying why there is none.</summary>
        private NodeConnection? NodeOrSay(Guid? bindingId)
        {
            if (bindingId is null)
            {
                // Watched or not: asking for control is how a node this window may not command yet becomes one it may. With
                // none at all, the same note as for a command says why.
                return _appState.LocalNode ?? LocalNodeOrSay();
            }
            if (ConnectionOf(bindingId) is { } rig)
            {
                return rig;
            }
            Notify(NotificationSeverity.Warning, "That rig is not connected");
            return null;
        }

        /// <summary>
        /// A node this client may manage (its own, or one it was granted control of), or null with a note: who may command
        /// a rig is for the rig's machine and the clients it granted control.
        /// </summary>
        private NodeConnection? ManagedNodeOrSay(Guid? bindingId)
        {
            if (NodeOrSay(bindingId) is not { } node)
            {
                return null;
            }
            if (node.MayCommand)
            {
                return node;
            }
            Notify(NotificationSeverity.Warning, $"Who may command {NameOf(node)} is for its owner: ask it for control first");
            return null;
        }

        private static string NameOf(NodeConnection node) => node is RemoteRigConnection rig ? $"'{rig.Binding.Alias}'" : LocalNodeName;

        /// <summary>
        /// Keeps who may command each node current (P6b): this computer's, whose Sharing panel and request question read it,
        /// and each connected rig's, whose view commands or asks by it. Gated on the connection's own due-check, as the
        /// profile refresh is: a read every <see cref="NodeConnection.AccessRefreshInterval"/> at most, at once after an
        /// <c>ACCESS-CHANGED</c> push.
        /// </summary>
        private void RefreshNodeAccess()
        {
            if (_appState.LocalNode is { } local)
            {
                if (local.AccessRefreshDue)
                {
                    RefreshAccessOf(local, LocalNodeName);
                }
                ForgetTypedCodes(local);
                AskAboutControlRequest(local);
            }
            foreach (var (_, connection) in _rigs.Connections)
            {
                if (connection.AccessRefreshDue)
                {
                    RefreshAccessOf(connection, connection.Binding.Alias);
                }
                ForgetTypedCodes(connection);
            }
        }

        // Digits typed on a Home card for one request are no start of the next one's code.
        private readonly Dictionary<NodeConnection, string?> _requestCodeFor = new Dictionary<NodeConnection, string?>(ReferenceEqualityComparer.Instance);

        private void ForgetTypedCodes(NodeConnection node)
        {
            var pending = node.Access?.Pending?.Id;
            if (!_requestCodeFor.TryGetValue(node, out var typedFor) || typedFor != pending)
            {
                _requestCodeFor[node] = pending;
                node.RequestCode.Clear();
            }
        }

        private void RefreshAccessOf(NodeConnection connection, string name) =>
            RunTracked("RefreshNodeAccess", $"Could not read who may command {name}", async ct =>
            {
                if (await connection.MaybeRefreshAccessAsync(ct).ConfigureAwait(false))
                {
                    _appState.NeedsRedraw = true;
                }
            });

        // The request for control last put to whoever is at this computer. Per-frame poll only (RefreshNodeAccess, on the
        // UI thread), which is what keeps a question dismissed from coming back while the same request waits.
        private string? _askedAboutRequestId;

        /// <summary>
        /// Puts a request for control of this computer's rig to whoever is at it, over everything, as the quit question is
        /// (P6b): a NEW request brings this computer's Live Session view to the front with the question on it; one answered,
        /// lapsed or declined elsewhere takes the question away. Dismissed, it stays in the Sharing panel until it lapses.
        /// Answered with the right code, it stays with the second one (#2981) until that is closed, or the window that asked
        /// has connected.
        /// </summary>
        private void AskAboutControlRequest(LocalNodeConnection local)
        {
            var reply = local.Reply;
            var question = LocalLiveSession.ControlRequest;
            LocalLiveSession.ControlReply = reply?.RequestId == question?.Id ? reply : null;
            if (question is not null && LocalLiveSession.ControlReply is { SecondCode: not null } answered)
            {
                if (answered.HasConnected(local.Access))
                {
                    LocalLiveSession.ControlRequest = null;
                    LocalLiveSession.ControlReply = null;
                }
                return;
            }
            var pending = local.Access?.Pending;
            if (pending is null)
            {
                _askedAboutRequestId = null;
                if (LocalLiveSession.ControlRequest is not null)
                {
                    LocalLiveSession.ControlRequest = null;
                }
                return;
            }
            if (string.Equals(_askedAboutRequestId, pending.Id, StringComparison.Ordinal))
            {
                return;
            }
            _askedAboutRequestId = pending.Id;
            LocalLiveSession.ControlRequest = pending;
            _contexts.Activate(_contexts.Local);
            _appState.ActiveTab = GuiTab.LiveSession;
            LocalLiveSession.NeedsRedraw = true;
        }
    }
}
