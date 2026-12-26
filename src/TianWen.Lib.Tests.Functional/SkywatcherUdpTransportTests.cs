using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using System;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Devices.Skywatcher;
using Xunit;

namespace TianWen.Lib.Tests.Functional;

/// <summary>The link to a SkyWatcher mount on the network, <see cref="SkywatcherUdpConnection"/>, over real sockets of this computer.</summary>
public class SkywatcherUdpTransportTests
{
    /// <summary>
    /// An answer that comes after its read has given up waits in the socket. The next read took it for its own, and every one after that had the answer to the
    /// question before.
    /// </summary>
    [Fact(Timeout = 30_000)]
    public async Task AnAnswerThatCameTooLateIsNotTakenForTheNext()
    {
        var ct = TestContext.Current.CancellationToken;
        using var board = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var port = board.Client.LocalEndPoint.ShouldBeOfType<IPEndPoint>().Port;
        await using var link = new SkywatcherUdpConnection("127.0.0.1", port, Encoding.ASCII, new FakeTimeProviderWrapper(), NullLogger.Instance);
        await AskAsync(link, ":j1\r", ct);
        // Twice, as after two reads that gave up.
        await AnswerAsync(board, "=000080\r", ct);
        await AskAsync(link, ":j1\r", ct);
        await AnswerAsync(board, "=010080\r", ct);
        while (link.Available < 2 * "=000080\r".Length)
        {
            await Task.Delay(1, ct);
        }

        link.DiscardInBuffer();

        link.Available.ShouldBe(0);
        await AskAsync(link, ":f1\r", ct);
        await AnswerAsync(board, "=101\r", ct);
        (await link.TryReadTerminatedAsync("\r"u8.ToArray(), ct)).ShouldBe("=101");
    }

    [Fact(Timeout = 30_000)]
    public async Task ALinkThatIsClosedHasNothingToThrowAway()
    {
        var link = new SkywatcherUdpConnection("127.0.0.1", SkywatcherProtocol.WIFI_PORT, Encoding.ASCII, new FakeTimeProviderWrapper(), NullLogger.Instance);
        await link.TryCloseAsync();

        Should.NotThrow(link.DiscardInBuffer);
    }

    private static async Task AskAsync(SkywatcherUdpConnection link, string command, CancellationToken cancellationToken)
        => (await link.TryWriteAsync(Encoding.ASCII.GetBytes(command), cancellationToken)).ShouldBeTrue();

    /// <summary>Answers the next question that comes, whoever asks it.</summary>
    private static async Task AnswerAsync(UdpClient board, string reply, CancellationToken cancellationToken)
    {
        var asked = await board.ReceiveAsync(cancellationToken);
        await board.SendAsync(Encoding.ASCII.GetBytes(reply), asked.RemoteEndPoint, cancellationToken);
    }
}
