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
    private readonly ConcurrentQueue<string> _asked = new();
    private readonly ConcurrentQueue<(string Member, string Form)> _sent = new();
    private volatile bool _unreachable;

    /// <summary>Whether the server is gone from the network.</summary>
    public bool Unreachable { get => _unreachable; set => _unreachable = value; }

    public string this[string member] { set => _values[member] = value; }

    public void Refuse(string member, int number, string words) => _refusals[member] = (number, words);

    public int TimesAsked(string member) => _asked.Count(asked => asked == member);

    /// <summary>What was sent to <paramref name="member"/>, as the forms it came in.</summary>
    public string[] SentTo(string member) => [.. _sent.Where(sent => sent.Member == member).Select(static sent => sent.Form)];

    /// <summary>A device of <paramref name="type"/> on this server, for a driver to connect to.</summary>
    public AlpacaDevice DeviceOf(DeviceType type)
        => new(type, "stub-device", "device.invalid", 11111, 0, "Stub Device") { Client = new AlpacaClient(new HttpClient(this), SystemTimeProvider.Instance) };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (Unreachable)
        {
            throw new HttpRequestException("No connection could be made");
        }

        var member = (request.RequestUri ?? throw new InvalidOperationException("request has no URI")).Segments[^1].ToLowerInvariant();
        if (request.Method == HttpMethod.Put)
        {
            _sent.Enqueue((member, request.Content is { } form ? await form.ReadAsStringAsync(cancellationToken) : ""));
            return Json("""{"ClientTransactionID":0,"ServerTransactionID":0,"ErrorNumber":0,"ErrorMessage":""}""");
        }

        _asked.Enqueue(member);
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
