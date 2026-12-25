using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Connections;

namespace TianWen.Lib.Devices.QHYCCD;

/// <summary>
/// A standalone QHY filter wheel (QHYCFW3) at the far end of its own USB serial port: ASCII both ways at 9600 baud, 8N1, with no terminators.
/// The commands, what each is answered with, and where every fact here comes from: <c>docs/architecture/qhy-serial-protocols.md</c>.
/// </summary>
/// <remarks>
/// <b>A turn is answered when the wheel ARRIVES, and nothing is answered before.</b> So its arrival is awaited beside the callers
/// (<see cref="Turn"/>), and until it has come the wheel is not asked anything: it turns.
/// </remarks>
internal sealed class QhyCfw3Connection(ISerialConnection serial)
{
    internal const int Baud = 9600;

    /// <summary>What <see cref="ReadSlotAsync"/> answers while the wheel turns, as every filter wheel driver does.</summary>
    internal const int Turning = -1;

    /// <summary>The longest a question may take; the wheel answers one within milliseconds.</summary>
    private static readonly TimeSpan ReplyWait = TimeSpan.FromSeconds(2);

    /// <summary>The longest a turn may take to be answered: about a second for each slot, by the shorter way round. INDI's driver waits as long.</summary>
    private static readonly TimeSpan ArrivalWait = TimeSpan.FromSeconds(30);

    private Task _turn = Task.CompletedTask;

    /// <summary>The turn under way: completed once the wheel has said that it arrived, or has not said so within <see cref="ArrivalWait"/>.</summary>
    internal Task Turn => Volatile.Read(ref _turn);

    public ValueTask<bool> TryCloseAsync() => serial.TryCloseAsync();

    /// <summary>As <see cref="ISerialConnection.CanExchange"/>, of the port underneath.</summary>
    public bool CanExchange => serial.CanExchange;

    /// <summary>
    /// Asks for the firmware's date (yyyyMMdd), up to <paramref name="asks"/> times, 2 s apart where nothing comes. Null where nobody answers like a
    /// QHYCFW3 of September 2014 or later; an older one knows no questions.
    /// </summary>
    public async ValueTask<string?> ReadFirmwareAsync(int asks, CancellationToken cancellationToken)
    {
        using var @lock = await serial.WaitAsync(cancellationToken);
        for (var ask = 0; ask < asks; ask++)
        {
            if (await AskAsync("VRS", 8, cancellationToken) is { } date
                && int.TryParse(date.AsSpan(0, 4), NumberStyles.None, CultureInfo.InvariantCulture, out var year) && year is >= 2014 and <= 2099)
            {
                return date;
            }
        }

        return null;
    }

    /// <summary>How many slots the wheel has; null where no valid reply came.</summary>
    /// <remarks>
    /// The reply is the count, as INDI's and INDIGO's drivers read it and as it was measured on a wheel of 7 slots (firmware 20181114: it answers
    /// <c>7</c> and ignores a turn to <c>7</c>). QHY's own table calls it the highest position, one less. An <c>F</c> is 16 by both.
    /// </remarks>
    public async ValueTask<int?> ReadSlotCountAsync(CancellationToken cancellationToken)
    {
        using var @lock = await serial.WaitAsync(cancellationToken);
        return HexDigit(await AskAsync("MXP", 1, cancellationToken)) switch
        {
            15 => 16,
            0 => null,
            var count => count
        };
    }

    /// <summary>The slot the wheel stands at, from 0, or <see cref="Turning"/>; null where no valid reply came.</summary>
    public async ValueTask<int?> ReadSlotAsync(CancellationToken cancellationToken)
    {
        if (!Turn.IsCompleted)
        {
            return Turning;
        }

        using var @lock = await serial.WaitAsync(cancellationToken);
        // Asked again: a turn may have begun while this waited for the port.
        return Turn.IsCompleted ? HexDigit(await AskAsync("NOW", 1, cancellationToken)) : Turning;
    }

    /// <summary>
    /// Starts a turn to <paramref name="slot"/>, from 0, once the one before has arrived; false where the port did not take it.
    /// </summary>
    public async ValueTask<bool> TurnToAsync(int slot, CancellationToken cancellationToken)
    {
        using var @lock = await serial.WaitAsync(cancellationToken);
        await Turn.WaitAsync(cancellationToken);

        serial.DiscardInBuffer();
        var goTo = slot.ToString("X1", CultureInfo.InvariantCulture);
        if (!await serial.TryWriteAsync(goTo, cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            return false;
        }

        Volatile.Write(ref _turn, AwaitArrivalAsync(goTo));
        return true;
    }

    /// <summary>
    /// Reads until the wheel names the slot it was sent to. A name that does not come is no fault here: the wheel is asked where it stands next.
    /// Closing the port ends it as well.
    /// </summary>
    private async Task AwaitArrivalAsync(string goTo)
    {
        serial.ReplyTimeout = ArrivalWait;
        string? arrived;
        do
        {
            // An earlier turn's arrival can still come first.
            arrived = await serial.TryReadExactlyAsync(1, CancellationToken.None).ConfigureAwait(false);
        } while (arrived is not null && arrived != goTo);
    }

    /// <summary>Asks <paramref name="question"/> and reads its reply of <paramref name="length"/> characters; null where it does not come. The caller holds the port.</summary>
    private async ValueTask<string?> AskAsync(string question, int length, CancellationToken cancellationToken)
    {
        // Put back afterwards: a discovery probes other protocols over the same connection.
        var replyTimeout = serial.ReplyTimeout;
        serial.ReplyTimeout = ReplyWait;
        try
        {
            serial.DiscardInBuffer();
            var reply = await serial.TryWriteAsync(question, cancellationToken) ? await serial.TryReadExactlyAsync(length, cancellationToken) : null;
            cancellationToken.ThrowIfCancellationRequested();
            return reply;
        }
        finally
        {
            serial.ReplyTimeout = replyTimeout;
        }
    }

    private static int? HexDigit(string? reply)
        => int.TryParse(reply, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var value) ? value : null;
}
