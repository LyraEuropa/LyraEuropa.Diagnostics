// SPDX-License-Identifier: EUPL-1.2
using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using LyraEuropa.Diagnostics.Api;

namespace LyraEuropa.Diagnostics.RemoteAssistance;

/// <summary>
/// The endpoints of remote assistance. The user's side (generate a code, stream the page, stop) needs an
/// authenticated user; the assistant's side (enter a code, watch, stop) needs <see cref="RemoteAssistanceDefaults.ViewerPolicy"/>,
/// both enforced by the route group. Each handler then checks the caller is the session's user or assistant: a
/// session identifier alone opens nothing.
/// </summary>
internal sealed class RemoteAssistanceHandlers(string pattern)
{
    /// <summary>How often a stream sends a keep-alive event when nothing changes, so proxies keep it open.</summary>
    internal static readonly TimeSpan KeepAlive = TimeSpan.FromSeconds(25);

    private static readonly JsonSerializerOptions Json = ApiAnswers.ReadOnly(new JsonSerializerOptions(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    });

    /// <summary><c>POST {pattern}/codes</c>: the user generates a code, their consent to be assisted.</summary>
    public IResult IssueCode(HttpContext context)
    {
        var service = Service(context);
        if (Participant(context, service) is not { } user)
            return Results.Forbid();
        var (outcome, session, code) = service.Issue(user);
        return outcome switch
        {
            IssueOutcome.Issued => Results.Json(new { sessionId = session!.Id, code, expiresAt = session.CodeExpiresAt }, Json),
            IssueOutcome.TooManyCodes => Results.StatusCode(StatusCodes.Status429TooManyRequests),
            _ => Results.StatusCode(StatusCodes.Status503ServiceUnavailable),
        };
    }

    /// <summary><c>GET {pattern}/sessions/{id}/user-events</c>: the user's browser hears the session's state.</summary>
    public IResult UserEvents(HttpContext context, string id)
    {
        var service = Service(context);
        if (Participant(context, service) is not { } user || service.FindForUser(id, user) is not { } session)
            return Results.NotFound();
        return TypedResults.ServerSentEvents(Stream(session, service.Clock, withPage: false, context.RequestAborted));
    }

    /// <summary><c>POST {pattern}/sessions/{id}/snapshot</c>: the user's browser sends the page while it is watched.</summary>
    public async Task<IResult> Snapshot(HttpContext context, string id)
    {
        var service = Service(context);
        if (Participant(context, service) is not { } user)
            return Results.NotFound();
        // Nothing is read, parsed or rendered for a caller without a running session of theirs, nor beyond the rate.
        IResult? refusal = service.AdmitSnapshot(id, user) switch
        {
            SnapshotAdmission.Admitted => null,
            SnapshotAdmission.NotActive => Results.Conflict(),
            SnapshotAdmission.Throttled => Results.StatusCode(StatusCodes.Status429TooManyRequests),
            _ => Results.NotFound(),
        };
        if (refusal is not null)
            return refusal;

        var (snapshot, failure) = await ReadSnapshotAsync(context, service.Options.MaxSnapshotBytes);
        if (snapshot is null)
            return Results.StatusCode(failure);
        if (PageSnapshotRenderer.Render(snapshot, service.Options.MaxSnapshotNodes) is not { } page)
            return Results.BadRequest();
        return service.Publish(id, user, page) switch
        {
            PublishOutcome.Shown => Results.NoContent(),
            PublishOutcome.NotActive => Results.Conflict(),
            _ => Results.NotFound(),
        };
    }

    /// <summary><c>POST {pattern}/sessions/{id}/stop</c>: the user or the assistant stops the session.</summary>
    public IResult Stop(HttpContext context, string id)
    {
        var service = Service(context);
        return Participant(context, service) is { } participant && service.Stop(id, participant)
            ? Results.NoContent()
            : Results.NotFound();
    }

    /// <summary><c>GET {pattern}/view</c>: the assistant's page, where they enter the code and watch.</summary>
    public IResult ViewerPage(HttpContext context)
    {
        context.Response.Headers.ContentSecurityPolicy = RemoteAssistanceViewerPage.ContentSecurityPolicy;
        context.Response.Headers.XContentTypeOptions = "nosniff";
        context.Response.Headers["Referrer-Policy"] = "no-referrer";
        return Results.Content(RemoteAssistanceViewerPage.Render(pattern, RemoteAssistanceTexts.For(context)), "text/html; charset=utf-8");
    }

    /// <summary><c>POST {pattern}/redeem</c>: the assistant enters the code the user gave them.</summary>
    public async Task<IResult> Redeem(HttpContext context)
    {
        var service = Service(context);
        if (Participant(context, service) is not { } viewer)
            return Results.Forbid();
        if (!context.Request.HasJsonContentType())
            return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType);
        RedeemRequest? request;
        try
        {
            request = await context.Request.ReadFromJsonAsync<RedeemRequest>(Json, context.RequestAborted);
        }
        catch (JsonException)
        {
            return Results.BadRequest();
        }

        var (outcome, session) = service.Redeem(viewer, request?.Code?.Trim());
        return outcome switch
        {
            RedeemOutcome.Started => Results.Json(new { sessionId = session!.Id, userName = session.User.DisplayName, expiresAt = session.EndsAt }, Json),
            RedeemOutcome.Refused => Results.StatusCode(StatusCodes.Status429TooManyRequests),
            _ => Results.UnprocessableEntity(),
        };
    }

    /// <summary><c>GET {pattern}/sessions/{id}/viewer-events</c>: the assistant hears the state and the page.</summary>
    public IResult ViewerEvents(HttpContext context, string id)
    {
        var service = Service(context);
        if (Participant(context, service) is not { } viewer || service.FindForViewer(id, viewer) is not { } session)
            return Results.NotFound();
        return TypedResults.ServerSentEvents(Stream(session, service.Clock, withPage: true, context.RequestAborted));
    }

    /// <summary>
    /// The events of a session: <c>status</c> at every change (the last one says <c>ended</c>), <c>page</c> for the
    /// assistant when the user's page changed, <c>ping</c> when nothing changed for <see cref="KeepAlive"/>.
    /// </summary>
    internal static async IAsyncEnumerable<SseItem<string>> Stream(RemoteAssistanceSession session, TimeProvider clock, bool withPage,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var seen = -1L;
        RemotePageView? sent = null;
        while (!cancellationToken.IsCancellationRequested)
        {
            var version = session.Version;
            if (version == seen)
            {
                yield return new SseItem<string>("{}", "ping");
                await session.WaitForChangeAsync(seen, KeepAlive, clock, cancellationToken);
                continue;
            }

            seen = version;
            var page = session.Page;
            if (withPage && page is not null && !ReferenceEquals(page, sent))
            {
                sent = page;
                yield return new SseItem<string>(JsonSerializer.Serialize(page, Json), "page");
            }

            var status = session.Status();
            yield return new SseItem<string>(JsonSerializer.Serialize(status, Json), "status");
            if (session.State == RemoteAssistanceState.Ended)
                yield break;
            await session.WaitForChangeAsync(seen, KeepAlive, clock, cancellationToken);
        }
    }

    /// <summary>Reads the snapshot within <paramref name="maxBytes"/>: 413 beyond, 400 when it is not a snapshot.</summary>
    private static async Task<(PageSnapshot? Snapshot, int Failure)> ReadSnapshotAsync(HttpContext context, int maxBytes)
    {
        var request = context.Request;
        if (request.ContentLength > maxBytes)
            return (null, StatusCodes.Status413PayloadTooLarge);
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
            limit.MaxRequestBodySize = maxBytes;
        using var body = new MemoryStream();
        var buffer = new byte[81920];
        int read;
        while ((read = await request.Body.ReadAsync(buffer, context.RequestAborted)) > 0)
        {
            if (body.Length + read > maxBytes)
                return (null, StatusCodes.Status413PayloadTooLarge);
            body.Write(buffer, 0, read);
        }

        body.Position = 0;
        try
        {
            var snapshot = await JsonSerializer.DeserializeAsync<PageSnapshot>(body, Json, context.RequestAborted);
            return (snapshot, StatusCodes.Status400BadRequest);
        }
        catch (JsonException)
        {
            return (null, StatusCodes.Status400BadRequest);
        }
    }

    private static RemoteAssistanceService Service(HttpContext context) =>
        context.RequestServices.GetRequiredService<RemoteAssistanceService>();

    private static RemoteAssistanceParticipant? Participant(HttpContext context, RemoteAssistanceService service) =>
        RemoteAssistanceParticipant.From(context.User, service.Options);

    /// <summary>The body of <c>POST {pattern}/redeem</c>.</summary>
    private sealed record RedeemRequest(string? Code);
}
