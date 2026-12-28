using System;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Hosting.Api;
using TianWen.Hosting.Dto;

namespace TianWen.Hosting;

/// <summary>
/// How a node that starts comes to its socket's lock, and what one that is refused it says about the one holding it: "a node is already running (pid N)", asked
/// over the socket (Node.Lib's <c>NodeLock.DescribeHolderAsync</c>, which falls back to the lock refusal when nothing answers).
/// </summary>
public static class NodeHolder
{
    /// <summary>
    /// How long a node that starts waits for one that holds the lock and does not listen on the socket. Shorter than the 30 s that a client waits for the node it
    /// started, so that the client still hears why there is none.
    /// </summary>
    public static readonly TimeSpan LettingGoBudget = TimeSpan.FromSeconds(20);

    private static readonly TimeSpan AskAgain = TimeSpan.FromMilliseconds(100);

    /// <summary>The lock on <paramref name="socketPath"/>, or null and who has it.</summary>
    /// <remarks>
    /// A node that was told to stop closes its socket first and lets the lock go last, once it has answered what it was asked and its services have stopped. A client
    /// that replaces it sees nobody listen any more and starts the next node, which ended at once for a lock that was free a moment later, and the client had none
    /// (#3024). So a node waits for a holder that does not listen. One that listens is a running node, and there is nothing to wait for.
    /// </remarks>
    public static async Task<(NodeLock? Held, string Holder)> TakeLockAsync(string socketPath, TimeProvider clock, CancellationToken cancellationToken)
    {
        var began = clock.GetTimestamp();
        while (true)
        {
            if (NodeLock.TryAcquire(socketPath, out var held, out var refusal))
            {
                return (held, "");
            }
            if (clock.GetElapsedTime(began) >= LettingGoBudget || await NodeSocket.IsListeningAsync(socketPath, cancellationToken).ConfigureAwait(false))
            {
                return (null, await DescribeAsync(socketPath, refusal, cancellationToken).ConfigureAwait(false));
            }
            await Task.Delay(AskAgain, clock, cancellationToken).ConfigureAwait(false);
        }
    }

    public static Task<string> DescribeAsync(string socketPath, IOException refusal, CancellationToken cancellationToken) =>
        NodeLock.DescribeHolderAsync(socketPath, refusal, async (socket, budget) =>
        {
            using var handler = NodeSocket.CreateHandler(socket);
            using var http = new HttpClient(handler, disposeHandler: false) { BaseAddress = NodeSocket.BaseAddress };
            await using var body = await http.GetStreamAsync("api/v1/node", budget).ConfigureAwait(false);
            return await JsonSerializer.DeserializeAsync(body, HostingJsonContext.Default.ResponseEnvelopeNodeInfoDto, budget).ConfigureAwait(false)
                is { Response: { } node }
                ? $"A TianWen node is already running (pid {node.ProcessId}, node {node.NodeId}) on {socket}"
                : throw new IOException("the node did not say what it is");
        }, cancellationToken);
}
