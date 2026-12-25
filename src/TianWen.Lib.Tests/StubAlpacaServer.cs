using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Devices;
using TianWen.Lib.Devices.Alpaca;

namespace TianWen.Lib.Tests;

/// <summary>Answers the members it is given, as JSON, and refuses every other one as a device without it does. Nothing goes over a network.</summary>
internal sealed class StubAlpacaServer : HttpMessageHandler
{
    private const int NotImplemented = 0x400;

    // What a mount, a focuser or a camera cannot be connected without.
    private readonly ConcurrentDictionary<string, string> _values = new()
    {
        ["connected"] = "true",
        ["equatorialsystem"] = "2",
        ["absolute"] = "true",
        ["maxincrement"] = "1000",
        ["maxstep"] = "60000",
        ["tempcompavailable"] = "false",
        ["interfaceversion"] = "2",
        ["pixelsizex"] = "3.76",
        ["pixelsizey"] = "3.76",
        ["maxbinx"] = "4",
        ["maxbiny"] = "4",
        ["cameraxsize"] = "640",
        ["cameraysize"] = "480",
        ["maxadu"] = "65535",
        ["exposureresolution"] = "0.001",
        ["sensortype"] = "0",
        ["binx"] = "1",
        ["biny"] = "1",
        ["startx"] = "0",
        ["starty"] = "0",
        ["numx"] = "640",
        ["numy"] = "480",
    };
    private readonly ConcurrentDictionary<string, (int Number, string Words)> _refusals = new();
    private readonly ConcurrentDictionary<string, HttpStatusCode> _bareAnswers = new();
    private readonly ConcurrentDictionary<string, bool> _lost = new();
    private readonly ConcurrentQueue<string> _asked = new();
    private readonly ConcurrentQueue<(string Member, string Form)> _sent = new();
    private volatile bool _unreachable;

    /// <summary>What a request for a lost member, or for any of a server that is <see cref="Unreachable"/>, ends with.</summary>
    public const string NoAnswer = "No connection could be made";

    /// <summary>Called with the member of each request before it is answered.</summary>
    public Action<string>? Asking { get; set; }

    /// <summary>Whether the server is gone from the network.</summary>
    public bool Unreachable { get => _unreachable; set => _unreachable = value; }

    public string this[string member] { set => _values[member] = value; }

    public void Refuse(string member, int number, string words) => _refusals[member] = (number, words);

    /// <summary>Answers <paramref name="member"/> again, which it refused.</summary>
    public void Accept(string member) => _refusals.TryRemove(member, out _);

    /// <summary>Answers <paramref name="member"/> with an HTTP status and nothing more, as a server does that has no such route.</summary>
    public void AnswerBarely(string member, HttpStatusCode status) => _bareAnswers[member] = status;

    /// <summary>From here on a request for <paramref name="member"/> gets no answer, and every other one does.</summary>
    public void Lose(string member) => _lost[member] = true;

    /// <summary>Every request gets its answer again.</summary>
    public void LoseNothing() => _lost.Clear();

    public int TimesAsked(string member) => _asked.Count(asked => asked == member);

    /// <summary>What was sent to <paramref name="member"/>, as the forms it came in.</summary>
    public string[] SentTo(string member) => [.. _sent.Where(sent => sent.Member == member).Select(static sent => sent.Form)];

    /// <summary>A device of <paramref name="type"/> on this server, for a driver to connect to.</summary>
    public AlpacaDevice DeviceOf(DeviceType type)
        => new(type, "stub-device", "device.invalid", 11111, 0, "Stub Device") { Client = new AlpacaClient(new HttpClient(this), SystemTimeProvider.Instance) };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var member = (request.RequestUri ?? throw new InvalidOperationException("request has no URI")).Segments[^1].ToLowerInvariant();
        Asking?.Invoke(member);
        cancellationToken.ThrowIfCancellationRequested();
        if (Unreachable || _lost.ContainsKey(member))
        {
            throw new HttpRequestException(NoAnswer);
        }
        if (request.Method == HttpMethod.Put)
        {
            var form = request.Content is { } content ? await content.ReadAsStringAsync(cancellationToken) : "";
            _sent.Enqueue((member, form));
            if (member is "connected")
            {
                _values[member] = form.EndsWith("Connected=false", StringComparison.Ordinal) ? "false" : "true";
            }
            return Json("""{"ClientTransactionID":0,"ServerTransactionID":0,"ErrorNumber":0,"ErrorMessage":""}""");
        }

        _asked.Enqueue(member);
        if (_bareAnswers.TryGetValue(member, out var status))
        {
            return new HttpResponseMessage(status) { RequestMessage = request };
        }
        if (!_refusals.TryGetValue(member, out var refusal) && _values.TryGetValue(member, out var value))
        {
            return Json($$"""{"Value":{{value}},"ClientTransactionID":0,"ServerTransactionID":0,"ErrorNumber":0,"ErrorMessage":""}""");
        }
        var (number, words) = refusal is { Number: > 0 } ? refusal : (NotImplemented, $"{member} is not implemented");
        return Json($$"""{"ClientTransactionID":0,"ServerTransactionID":0,"ErrorNumber":{{number}},"ErrorMessage":"{{words}}"}""");

        HttpResponseMessage Json(string body) => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
            RequestMessage = request,
        };
    }
}
