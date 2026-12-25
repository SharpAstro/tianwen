using System;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Connections;

namespace TianWen.Lib.Devices.QHYCCD;

/// <summary>
/// A QHY QFOC (Q-Focuser, standard and high precision) at the far end of a serial port: JSON objects both ways over USB CDC-ACM at 9600 baud,
/// 8N1, with nothing between them. The commands, what each is answered with, and where every fact here comes from:
/// <c>docs/architecture/qhy-serial-protocols.md</c>.
/// </summary>
/// <remarks>
/// <para><b>Every command carries a number (<c>cmd_id</c>) and is answered at once by a reply that carries the same one (<c>idx</c>).</b> A reply
/// with another number answers something else, and a move is acknowledged when it is taken, not when it arrives.</para>
/// <para><b>A reply can come one command late.</b> A controller with firmware 20231207 was seen to hand a reply over only with the next thing it
/// is sent, so what is read first may be the reply to the command before. Each command is therefore followed by a newline, which the
/// controller's parser skips, and replies are read until the command's own number comes. Where two commands in a row have the same number,
/// the number cannot tell their replies apart: <see cref="_lags"/> does.</para>
/// </remarks>
internal sealed class QfocConnection(ISerialConnection serial)
{
    internal const int Baud = 9600;

    private const int Identify = 1;
    private const int Halt = 3;
    private const int AskTelemetry = 4;
    private const int AskPosition = 5;
    private const int MoveTo = 6;
    private const int SetSpeed = 13;

    /// <summary>How long one read waits before the controller is nudged for its reply, which otherwise comes within milliseconds.</summary>
    private static readonly TimeSpan ReplyWait = TimeSpan.FromMilliseconds(200);

    /// <summary>Reads for a command's reply: 3 s in all, as long as QHY's own driver waits.</summary>
    private const int ReadsForReply = 15;

    /// <summary>Reads for the handshake, 0.6 s: a port just opened may lose what is written first, so it is rather asked again.</summary>
    private const int ReadsForIdentity = 3;

    /// <summary>
    /// Reads for the telemetry, 1 s: as long as the controller is quiet after the telemetry before (0.4 to 0.6 s), and no longer, since it leaves
    /// this one unanswered for seconds after a move and nobody else gets the port meanwhile.
    /// </summary>
    private const int ReadsForTelemetry = 5;

    /// <summary>Reads for a better reply than the one held (<see cref="ExchangeAsync"/>), which comes with the next nudge if it comes at all.</summary>
    private const int ReadsOnceHeld = 2;

    /// <summary>The probe's reading at and below which none is plugged in: an empty socket floats between -87 and -111 °C (measured on two focusers).</summary>
    private const int NoProbeMilliC = -50_000;

    private static readonly byte[] ReplyEnd = [(byte)'}'];
    private static readonly byte[] Nudge = [(byte)'\n'];

    /// <summary>
    /// Whether this controller hands a reply over only with the next thing it is sent. Seen, not assumed: the reply to another command, ahead of
    /// the command's own, says that it does. Only touched by an exchange, which holds the port's lock.
    /// </summary>
    private bool _lags;

    public ValueTask<bool> TryCloseAsync() => serial.TryCloseAsync();

    /// <summary>As <see cref="ISerialConnection.CanExchange"/>, of the port underneath.</summary>
    public bool CanExchange => serial.CanExchange;

    /// <summary>
    /// Asks who is there, up to <paramref name="asks"/> times: the firmware's date (yyyyMMdd) and the board (1xx is the standard focuser, 2xx the
    /// high precision one), as the controller words them. Null where nobody answers like a QFOC.
    /// </summary>
    public async ValueTask<(string Firmware, string Board)?> IdentifyAsync(int asks, CancellationToken cancellationToken)
    {
        for (var ask = 0; ask < asks; ask++)
        {
            if (await ExchangeAsync(new QfocCommand(Identify), ReadsForIdentity, cancellationToken) is { } reply
                && reply.Firmware.ToString() is { Length: > 0 } firmware)
            {
                return (firmware, reply.Board.ToString() is { Length: > 0 } board ? board : "???");
            }
        }

        return null;
    }

    /// <summary>The position, signed; null where no valid reply came.</summary>
    public async ValueTask<int?> ReadPositionAsync(CancellationToken cancellationToken)
        => (await ExchangeAsync(new QfocCommand(AskPosition), ReadsForReply, cancellationToken))?.Position;

    /// <summary>The probe's temperature and the supply; null where no valid reply came, as for about ten seconds after a move.</summary>
    public async ValueTask<QfocTelemetry?> ReadTelemetryAsync(CancellationToken cancellationToken)
        => await ExchangeAsync(new QfocCommand(AskTelemetry), ReadsForTelemetry, cancellationToken) is { ProbeMilliC: { } milliC } reply
            ? new QfocTelemetry(milliC > NoProbeMilliC ? Math.Round(milliC / 1000.0, 1) : double.NaN, reply.SupplyDecivolts / 10.0)
            : null;

    /// <summary>Starts a move to <paramref name="target"/>; false where the controller did not acknowledge it.</summary>
    public async ValueTask<bool> MoveToAsync(int target, CancellationToken cancellationToken)
        => await ExchangeAsync(new QfocCommand(MoveTo) { Target = target }, ReadsForReply, cancellationToken) is not null;

    /// <summary>Stops the motor; false where the controller did not acknowledge it. INDIGO's driver takes a position for the acknowledgement too.</summary>
    public async ValueTask<bool> HaltAsync(CancellationToken cancellationToken)
        => await ExchangeAsync(new QfocCommand(Halt), ReadsForReply, cancellationToken, alsoAnsweredBy: AskPosition) is not null;

    /// <summary>Sets the motor's speed, 0 the normal one and a lower number a faster; false where the controller did not acknowledge it.</summary>
    public async ValueTask<bool> SetSpeedAsync(int speed, CancellationToken cancellationToken)
        => await ExchangeAsync(new QfocCommand(SetSpeed) { Speed = speed }, ReadsForReply, cancellationToken) is not null;

    /// <summary>
    /// Sends <paramref name="command"/> and reads until the reply with its number comes, at most <paramref name="reads"/> times; null where it does
    /// not. The port is held throughout, so that no two callers read each other's replies.
    /// </summary>
    private async ValueTask<QfocReply?> ExchangeAsync(QfocCommand command, int reads, CancellationToken cancellationToken, int? alsoAnsweredBy = null)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(command, QfocJsonContext.Default.QfocCommand);

        using var @lock = await serial.WaitAsync(cancellationToken);

        // Put back afterwards: a discovery probes other protocols over the same connection.
        var replyTimeout = serial.ReplyTimeout;
        serial.ReplyTimeout = ReplyWait;
        try
        {
            serial.DiscardInBuffer();
            if (!await WriteAsync(bytes, cancellationToken) || !await WriteAsync(Nudge, cancellationToken))
            {
                return null;
            }

            // On a controller that lags, a first reply with the command's own number may be the one to the same command before this one.
            var maybeEarlier = _lags;
            QfocReply? held = null;
            string? torn = null;
            for (var readsLeft = reads; readsLeft > 0; readsLeft--)
            {
                var text = await serial.TryReadTerminatedAsync(ReplyEnd, cancellationToken);

                // The chip's id in the handshake is raw bytes, so it can hold a brace of its own: what that cut in two is put together again.
                var reply = text is null ? null : QfocReply.Read(text) ?? QfocReply.Read(torn + text);
                if (reply is null)
                {
                    torn = text is null ? null : torn + text + "}";
                    // A read that was cancelled found nothing either, and ends in this.
                    if (!await WriteAsync(Nudge, cancellationToken))
                    {
                        return null;
                    }
                }
                else if (reply.Number == command.Number && !maybeEarlier)
                {
                    return reply;
                }
                else
                {
                    // Another command's reply ahead of this one's: the controller lags. What comes with this command's number from now on is its own.
                    _lags |= reply.Number != command.Number;
                    maybeEarlier = false;
                    torn = null;
                    if (held is null && (reply.Number == command.Number || reply.Number == alsoAnsweredBy))
                    {
                        held = reply;
                        readsLeft = ReadsOnceHeld + 1;
                    }
                }
            }

            if (held is not null && command.Number is not AskTelemetry)
            {
                // Nothing followed it, so it is the answer, and the controller does not lag. After its telemetry it is quiet anyway, which says nothing.
                _lags = false;
            }

            return held;
        }
        finally
        {
            serial.ReplyTimeout = replyTimeout;
        }
    }

    /// <summary>One write, false where the port did not take it. A cancelled one says so by its own exception, not as a port that failed.</summary>
    private async ValueTask<bool> WriteAsync(ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken)
    {
        var written = await serial.TryWriteAsync(bytes, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        return written;
    }
}

/// <summary>What the controller last said of its surroundings.</summary>
/// <param name="ProbeCelsius">
/// The external probe's temperature, or NaN with none plugged in. Never the chip's (<c>c_t</c>), which read 4 °C under the room (#1761).
/// </param>
/// <param name="SupplyVolts">The supply; about 12 with the external one, near 0 on USB power alone.</param>
internal sealed record QfocTelemetry(double ProbeCelsius, double? SupplyVolts);

/// <summary>A command as it goes over the wire: its number, and the one argument that some have.</summary>
internal sealed record QfocCommand([property: JsonPropertyName("cmd_id")] int Number)
{
    [JsonPropertyName("tar")]
    public int? Target { get; init; }

    [JsonPropertyName("speed")]
    public int? Speed { get; init; }
}

/// <summary>
/// Any reply: the number of the command it answers, and what the replies to the commands used here carry. An acknowledgement carries its number alone.
/// </summary>
internal sealed class QfocReply
{
    /// <summary>The answered command's number; -1 is the controller saying that it started again.</summary>
    [JsonPropertyName("idx")]
    public int? Number { get; set; }

    /// <summary>The firmware's date. A number on the wire (<c>20231207</c>), read as whatever it is: taken for a text, it failed every handshake.</summary>
    [JsonPropertyName("version")]
    public JsonElement Firmware { get; set; }

    /// <summary>The board, a number as <see cref="Firmware"/> is: 108 on a standard focuser, 208 on a high precision one.</summary>
    [JsonPropertyName("bv")]
    public JsonElement Board { get; set; }

    [JsonPropertyName("pos")]
    public int? Position { get; set; }

    /// <summary>The external probe, in thousandths of a degree.</summary>
    [JsonPropertyName("o_t")]
    public int? ProbeMilliC { get; set; }

    /// <summary>The supply, in tenths of a volt.</summary>
    [JsonPropertyName("c_r")]
    public int? SupplyDecivolts { get; set; }

    /// <summary>
    /// The reply in what came before a closing brace, or null where that is none: cut short, or the garbled one the firmware sends half a second after
    /// each telemetry reply, which has <see cref="int.MinValue"/> for a temperature where it can be read at all.
    /// </summary>
    public static QfocReply? Read(string text)
    {
        var start = text.IndexOf('{');
        if (start < 0)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize(text[start..] + "}", QfocJsonContext.Default.QfocReply) is { Number: not null, ProbeMilliC: not int.MinValue } reply ? reply : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>
/// AOT-safe JSON source generator context for the QFOC serial protocol.
/// </summary>
[JsonSerializable(typeof(QfocCommand))]
[JsonSerializable(typeof(QfocReply))]
[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
internal partial class QfocJsonContext : JsonSerializerContext
{
}
