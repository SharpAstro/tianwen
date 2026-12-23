using DotNext.Threading;
using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Connections;

namespace TianWen.Lib.Tests;

/// <summary>When a QFOC's reply reaches the host (<c>docs/architecture/qhy-serial-protocols.md</c>).</summary>
public enum QfocLink
{
    /// <summary>At once.</summary>
    Prompt,

    /// <summary>At once, and once more with each packet that follows.</summary>
    PromptAndAgain,

    /// <summary>With the next packet the controller is sent, so that a command first brings the reply to the one before.</summary>
    Lags,

    /// <summary>As <see cref="Lags"/>, on a host that puts a command and the newline after it into one packet.</summary>
    LagsAndJoinsWrites
}

/// <summary>
/// In-memory <see cref="ISerialConnection"/> that answers like a QHY QFOC: one JSON object to each command, under the command's number, with the
/// traits a real one was seen to have. Used by the probe and driver tests; no hardware. A read that finds nothing stands for one that timed out.
/// </summary>
internal sealed class FakeQfocSerialDevice(QfocLink link = QfocLink.Prompt) : ISerialConnection
{
    private readonly SemaphoreSlim _sem = new(1, 1);
    private readonly Queue<byte> _toHost = new();

    /// <summary>The last reply made, and whether it has been sent.</summary>
    private string? _reply;
    private bool _sent;

    /// <summary>How many reads still find nothing before the garbled second telemetry reply comes.</summary>
    private int _quietReads;

    /// <summary>What was written while it was quiet: read afterwards, too late to bring a reply by itself.</summary>
    private readonly List<string> _unheard = [];
    private bool _afterCommand;

    /// <summary>The handshake as firmware 20231207 sends it: the version and the board are numbers, and the chip's id is its raw bytes, escaped.</summary>
    public string Identity { get; init; } = """{"idx":1,"id":"@\u0019SC8HP\u0006TH2A","version":20231207,"bv":208}""";

    public int Position { get; set; } = -559;

    /// <summary>The external probe, in thousandths of a degree; about -100,000 with none plugged in.</summary>
    public int ProbeMilliC { get; set; } = 8_250;

    /// <summary>What the last move was sent to. The motor does not move by itself: a test sets <see cref="Position"/>.</summary>
    public int? Target { get; private set; }

    /// <summary>Leaves the telemetry unanswered, as a real one does for ten seconds after a move.</summary>
    public bool TelemetryMuted { get; set; }

    /// <summary>Is quiet for half a second after each telemetry reply, as a real one is, and then sends <see cref="Garbled"/>.</summary>
    public bool GarblesTelemetry { get; init; }

    /// <summary>The second telemetry reply as firmware 20231207 was seen to send it. What stands at its end should be <c>"sg"</c>.</summary>
    public string Garbled { get; init; } = GarbledTelemetry + "Q\u0002\u0001:0}";

    /// <summary>The same with its end whole, so that it can be read.</summary>
    public const string GarbledYetReadable = GarbledTelemetry + "\"sg\":0}";

    private const string GarbledTelemetry = """{"idx":4,"temp":2147483648,"c_t":-2147483648,"c_r":-2147483648,"o_t":-2147483648,""";

    /// <summary>Answers a stop with a position, as INDIGO's driver allows for.</summary>
    public bool AnswersAStopWithAPosition { get; init; }

    /// <summary>Takes every write and answers nothing.</summary>
    public bool Silent { get; set; }

    /// <summary>A port that takes no more writes: unplugged, or given up.</summary>
    public bool TakesNoWrites { get; set; }

    /// <summary>The next this many commands are carried out and their replies are lost. For a link that does not lag, where no older reply comes in their place.</summary>
    public int RepliesToLose { get; set; }

    /// <summary>Every command, as it was written.</summary>
    public List<string> Commands { get; } = [];

    /// <summary>Called as a write begins: for a test that cancels it there.</summary>
    public Action? Writing { get; set; }

    /// <summary>Called as a read begins, as <see cref="Writing"/>.</summary>
    public Action? Reading { get; set; }

    public TimeSpan ReplyTimeout { get; set; } = ISerialConnection.DefaultReplyTimeout;

    public bool IsOpen { get; private set; } = true;
    public Encoding Encoding => Encoding.ASCII;
    public ValueTask<bool> TryCloseAsync() { IsOpen = false; return ValueTask.FromResult(true); }
    public ValueTask DisposeAsync() { IsOpen = false; return ValueTask.CompletedTask; }

    public ValueTask<ResourceLock> WaitAsync(CancellationToken cancellationToken) => _sem.AcquireLockAsync(cancellationToken);

    public void DiscardInBuffer() => _toHost.Clear();

    public ValueTask<bool> TryWriteAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
    {
        Writing?.Invoke();
        if (TakesNoWrites || !IsOpen || cancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromResult(false);
        }

        var text = Encoding.GetString(data.Span);
        if (text != Newline)
        {
            Commands.Add(text);
        }

        if (_quietReads > 0)
        {
            _unheard.Add(text);
        }
        else
        {
            Hear(text, inTime: true);
        }

        return ValueTask.FromResult(true);
    }

    private const string Newline = "\n";

    /// <summary>Takes in one packet. One <paramref name="inTime"/> first brings the reply there is, where the link is one that needs it or the reply is still owed.</summary>
    private void Hear(string text, bool inTime)
    {
        var isCommand = text != Newline;
        var joined = link is QfocLink.LagsAndJoinsWrites && !isCommand && _afterCommand;
        _afterCommand = isCommand;
        if (inTime && !joined && (link is not QfocLink.Prompt || !_sent))
        {
            Send();
        }

        if (isCommand && Answer(text) is { } reply)
        {
            (_reply, _sent) = (reply, false);
            if (link is QfocLink.Prompt or QfocLink.PromptAndAgain)
            {
                Send();
            }
        }
    }

    private void Send()
    {
        if (Silent || _reply is null)
        {
            return;
        }

        Enqueue(_reply);
        _quietReads = GarblesTelemetry && !_sent && _reply.StartsWith("""{"idx":4,""", StringComparison.Ordinal) ? 3 : _quietReads;
        _sent = true;
    }

    private void Enqueue(string text)
    {
        foreach (var by in Encoding.GetBytes(text))
        {
            _toHost.Enqueue(by);
        }
    }

    /// <summary>Carries <paramref name="command"/> out; null where it is not answered.</summary>
    private string? Answer(string command)
    {
        using var json = JsonDocument.Parse(command);
        var number = json.RootElement.GetProperty("cmd_id").GetInt32();
        if (Silent)
        {
            return null;
        }

        if (number == 6)
        {
            Target = json.RootElement.GetProperty("tar").GetInt32();
        }

        if (RepliesToLose > 0)
        {
            RepliesToLose--;
            return null;
        }

        return number switch
        {
            1 => Identity,
            3 when AnswersAStopWithAPosition => $$"""{"idx":5,"pos":{{Position}}}""",
            4 when TelemetryMuted => null,
            4 => $$"""{"idx":4,"temp":2512,"c_t":19040,"c_r":121,"o_t":{{ProbeMilliC}}}""",
            5 => $$"""{"idx":5,"pos":{{Position}}}""",
            _ => $$"""{"idx":{{number}}}"""
        };
    }

    public ValueTask<string?> TryReadTerminatedAsync(ReadOnlyMemory<byte> terminators, CancellationToken cancellationToken)
    {
        Reading?.Invoke();
        if (cancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromResult<string?>(null);
        }

        if (_toHost.Count == 0)
        {
            if (_quietReads > 0 && --_quietReads == 0)
            {
                Enqueue(Garbled);
                foreach (var late in _unheard)
                {
                    Hear(late, inTime: false);
                }

                _unheard.Clear();
            }

            return ValueTask.FromResult<string?>(null);
        }

        var text = new StringBuilder();
        while (_toHost.TryDequeue(out var by))
        {
            if (terminators.Span.Contains(by))
            {
                return ValueTask.FromResult<string?>(text.ToString());
            }

            text.Append((char)by);
        }

        return ValueTask.FromResult<string?>(null);
    }

    public ValueTask<string?> TryReadExactlyAsync(int count, CancellationToken cancellationToken) => throw new NotSupportedException();
    public ValueTask<int> TryReadTerminatedRawAsync(Memory<byte> message, ReadOnlyMemory<byte> terminators, CancellationToken cancellationToken) => throw new NotSupportedException();
    public ValueTask<bool> TryReadExactlyRawAsync(Memory<byte> message, CancellationToken cancellationToken) => throw new NotSupportedException();
}
