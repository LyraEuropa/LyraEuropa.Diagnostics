// SPDX-License-Identifier: EUPL-1.2
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.SignalR;

namespace LyraEuropa.Diagnostics;

/// <summary>
/// The long-lived <c>GET</c> requests that end like any other: a stream of server-sent events, and the wait of a SignalR
/// hub by long polling. Only a <c>GET</c> that succeeded: a streamed answer to a <c>POST</c>, the negotiation of a hub, the
/// messages sent to it and every failure stay measured.
/// </summary>
/// <param name="accessor">Still holds the request while its duration is recorded.</param>
internal sealed class LongLivedRequests(IHttpContextAccessor accessor) : ILongLivedRequests
{
    private const string EventStream = "text/event-stream";

    /// <inheritdoc />
    public bool IsCurrent() =>
        accessor.HttpContext is { } context
        && HttpMethods.IsGet(context.Request.Method)
        && context.Response.StatusCode is >= 200 and < 300
        && (IsEventStream(context.Response.ContentType) || context.GetEndpoint()?.Metadata.GetMetadata<HubMetadata>() is not null);

    private static bool IsEventStream(string? contentType) =>
        contentType?.StartsWith(EventStream, StringComparison.OrdinalIgnoreCase) == true
        && (contentType.Length == EventStream.Length || contentType[EventStream.Length] is ';' or ' ');
}
