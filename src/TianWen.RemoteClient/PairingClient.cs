using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using System.Threading.Tasks;
using LAN.Lib;
using TianWen.Hosting.Api;
using TianWen.Hosting.Dto;
using TianWen.Lib.Devices;

namespace TianWen.RemoteClient;

/// <summary>Why a request of a pairing did not get an answer that can be used, by its kind and never in the other side's words.</summary>
public enum PairingFailure
{
    None,

    /// <summary>The node answered with a status that refuses (<see cref="PairingReply{T}.Status"/> says which).</summary>
    Refused,

    /// <summary>No connection, or it was cut.</summary>
    Unreachable,

    /// <summary>No answer within the time a request has.</summary>
    TimedOut,

    /// <summary>What answered is not what a node answers with: unreadable, or longer than <see cref="PairingClient.MostOfAnAnswer"/>.</summary>
    Unreadable,

    /// <summary>The encrypted connection was not for the rig's key.</summary>
    AnotherKey,

    /// <summary>What answers there does not talk encrypted.</summary>
    NotEncrypted,
}

/// <summary>One answer of a pairing request: its value, or the status that refused it, or the kind of failure. No text of the other side.</summary>
public readonly record struct PairingReply<T>(T? Value, int Status, PairingFailure Failure)
    where T : class;

/// <summary>
/// The requests a window pairs through (#2981): which node this is, and asking it for control. Kept apart from
/// <see cref="TianWenNodeClient"/> because until both codes were typed nothing the other side writes may be shown, or
/// cost this window more than it should: no redirect and no proxy (<see cref="NodeTransport.CreatePairingClient"/>),
/// <see cref="MostOfAnAnswer"/> read of an answer at most, and an end after <see cref="RequestLimit"/>.
/// </summary>
public sealed class PairingClient : IDisposable
{
    /// <summary>How much of one answer is read.</summary>
    public const int MostOfAnAnswer = 64 * 1024;

    /// <summary>How long one request of a pairing may take, its answer included.</summary>
    public static readonly TimeSpan RequestLimit = TimeSpan.FromSeconds(30);

    private readonly HttpClient _http;
    private readonly ITimeProvider _timeProvider;

    internal PairingClient(SocketsHttpHandler handler, Uri baseAddress, ITimeProvider timeProvider)
    {
        _timeProvider = timeProvider;
        _http = new HttpClient(handler)
        {
            BaseAddress = baseAddress,
            MaxResponseContentBufferSize = MostOfAnAnswer,
            Timeout = System.Threading.Timeout.InfiniteTimeSpan,
        };
    }

    public Task<PairingReply<NodeInfoDto>> GetNodeAsync(CancellationToken cancellationToken) =>
        SendAsync(HttpMethod.Get, "api/v1/node", content: null, HostingJsonContext.Default.ResponseEnvelopeNodeInfoDto, cancellationToken);

    public async Task<PairingReply<ControlRequestTicketDto>> RequestControlAsync(string label, CancellationToken cancellationToken)
    {
        using var content = JsonContent.Create(new ControlRequestDto { Label = label, WireVersion = NodeWire.Version }, HostingJsonContext.Default.ControlRequestDto);
        return await SendAsync(HttpMethod.Post, "api/v1/node/control/requests", content, HostingJsonContext.Default.ResponseEnvelopeControlRequestTicketDto, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PairingReply<ControlRevealDto>> ShowKeyAsync(ControlRequestTicketDto ticket, byte[] key, CancellationToken cancellationToken)
    {
        using var content = JsonContent.Create(new ControlKeyDto { Secret = ticket.Secret, Key = key }, HostingJsonContext.Default.ControlKeyDto);
        return await SendAsync(HttpMethod.Post, $"api/v1/node/control/requests/{Uri.EscapeDataString(ticket.Id)}/key", content,
            HostingJsonContext.Default.ResponseEnvelopeControlRevealDto, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PairingReply<ControlRequestOutcomeDto>> PollAsync(ControlRequestTicketDto ticket, CancellationToken cancellationToken)
    {
        using var content = JsonContent.Create(new ControlRequestPollDto { Secret = ticket.Secret }, HostingJsonContext.Default.ControlRequestPollDto);
        return await SendAsync(HttpMethod.Post, $"api/v1/node/control/requests/{Uri.EscapeDataString(ticket.Id)}/poll", content,
            HostingJsonContext.Default.ResponseEnvelopeControlRequestOutcomeDto, cancellationToken).ConfigureAwait(false);
    }

    private async Task<PairingReply<T>> SendAsync<T>(HttpMethod method, string path, HttpContent? content, JsonTypeInfo<ResponseEnvelope<T>> typeInfo,
        CancellationToken cancellationToken)
        where T : class
    {
        using var deadline = _timeProvider.CancelAfter(RequestLimit);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        try
        {
            using var request = new HttpRequestMessage(method, path) { Content = content };
            // Read whole, so MaxResponseContentBufferSize bounds it.
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseContentRead, linked.Token).ConfigureAwait(false);
            var status = (int)response.StatusCode;
            if (!response.IsSuccessStatusCode)
            {
                return new PairingReply<T>(null, status, PairingFailure.Refused);
            }
            var envelope = await response.Content.ReadFromJsonAsync(typeInfo, linked.Token).ConfigureAwait(false);
            return envelope is { Success: true, Response: { } value }
                ? new PairingReply<T>(value, status, PairingFailure.None)
                : new PairingReply<T>(null, status, PairingFailure.Unreadable);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return new PairingReply<T>(null, 0, PairingFailure.TimedOut);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or System.IO.IOException or NotSupportedException or InvalidOperationException)
        {
            var failure = LanConnectRefusedException.In(ex) is { Why: var why }
                ? why switch
                {
                    LanConnectRefusal.AnotherKey => PairingFailure.AnotherKey,
                    LanConnectRefusal.NoAnswer => PairingFailure.TimedOut,
                    _ => PairingFailure.NotEncrypted,
                }
                : ex is HttpRequestException { HttpRequestError: HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError } ? PairingFailure.Unreachable
                : PairingFailure.Unreadable;
            return new PairingReply<T>(null, 0, failure);
        }
    }

    public void Dispose() => _http.Dispose();
}
