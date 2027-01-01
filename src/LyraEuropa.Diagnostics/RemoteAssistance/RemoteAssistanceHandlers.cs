// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;
using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Connections;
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

    /// <summary>How long the assistant's stream lasts: it only goes through their rights when it opens, so it ends, and their
    /// browser opens it again. It never carries the page, which goes through their rights part by part (<see cref="ViewerPart"/>).</summary>
    internal static readonly TimeSpan ViewerStreamLifetime = TimeSpan.FromSeconds(60);

    /// <summary>How many times the user's browser is asked for a sign of life within <see cref="RemoteAssistanceOptions.UserAbsenceTimeout"/>.</summary>
    private const int PingsPerAbsence = 4;

    /// <summary>The query of <c>viewer-events</c> that asks for the assistant's rights alone, without a stream.</summary>
    private const string Check = "check";

    /// <summary>The query of <c>viewer-events</c> of a page that asks for the user's page itself (<see cref="ViewerPart"/>). An
    /// older one waits for it in the stream, where it no longer comes.</summary>
    private const string Paged = "paged";

    /// <summary>The header of a part: the number of its page and the size of that page in bytes, separated by a space.</summary>
    internal const string PageHeader = "X-Lyra-Remote-Assistance-Page";

    /// <summary>The largest part of a page sent at once, in bytes, whatever is asked for.</summary>
    internal const int LargestPart = 256 * 1024;

    private static readonly JsonSerializerOptions Json = ApiJson.ReadOnly(new JsonSerializerOptions(JsonSerializerDefaults.Web)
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
            IssueOutcome.Issued => Results.Json(new
            {
                sessionId = session!.Id,
                code,
                expiresAt = session.CodeExpiresAt,
                userAbsenceSeconds = service.Options.UserAbsenceTimeout.TotalSeconds,
            }, Json),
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
        return TypedResults.ServerSentEvents(Stream(session, service.Clock, tellsPages: true, UserPing(service.Options), Timeout.InfiniteTimeSpan, context.RequestAborted));
    }

    /// <summary><c>POST {pattern}/sessions/{id}/snapshot</c>: the user's browser sends the page while it is watched.</summary>
    public async Task<IResult> Snapshot(HttpContext context, string id)
    {
        var service = Service(context);
        if (Participant(context, service) is not { } user)
            return Results.NotFound();
        // Nothing is read, parsed or rendered for a caller without a running session of theirs, nor beyond the rate.
        if (Refusal(service.AdmitSnapshot(id, user)) is { } refusal)
            return refusal;

        RemotePageView? page;
        int failure;
        try
        {
            (page, failure) = await ReadPageAsync(context, service.Options);
        }
        catch (Exception exception) when (ClientFault(context, exception) is { } status)
        {
            // Nothing failed here. A browser that is gone has its reasons (it left the page, gave up a page that took too long,
            // or keeps it back); one that is too slow sends the page again, and the assistant is told meanwhile.
            if (status == StatusCodes.Status413PayloadTooLarge)
                service.RefusePage(id, user, status);
            else if (status == StatusCodes.Status408RequestTimeout)
                service.WithholdPage(id, user);
            return Results.StatusCode(status);
        }
        catch (Exception)
        {
            service.RefusePage(id, user, StatusCodes.Status500InternalServerError);
            throw;
        }

        // Given up by the user's browser while it was rendered, for one because it now keeps the page back: not shown.
        if (context.RequestAborted.IsCancellationRequested)
            return Results.StatusCode(StatusCodes.Status499ClientClosedRequest);

        if (page is null)
        {
            service.RefusePage(id, user, failure);
            return Results.StatusCode(failure);
        }

        return service.Publish(id, user, page) switch
        {
            PublishOutcome.Shown => Results.NoContent(),
            PublishOutcome.NotActive => Results.Conflict(),
            _ => Results.NotFound(),
        };
    }

    /// <summary><c>POST {pattern}/sessions/{id}/withheld</c>: the user's browser keeps the page back, because the page
    /// hides the banner or its button. The assistant is told that what they see is out of date.</summary>
    public IResult Withheld(HttpContext context, string id)
    {
        var service = Service(context);
        return Participant(context, service) is { } user && service.WithholdPage(id, user)
            ? Results.NoContent()
            : Results.NotFound();
    }

    /// <summary><c>POST {pattern}/sessions/{id}/present</c>: the user's browser answers a <c>ping</c> of its stream. The user is
    /// still there and still signed in, which their open stream does not prove.</summary>
    public IResult Present(HttpContext context, string id)
    {
        var service = Service(context);
        return Participant(context, service) is { } user && service.FindForUser(id, user) is not null
            ? Results.NoContent()
            : Results.NotFound();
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
        return Results.Content(RemoteAssistanceViewerPage.Render(Address(context), RemoteAssistanceTexts.For(context)), "text/html; charset=utf-8");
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

    /// <summary><c>GET {pattern}/sessions/{id}/viewer-events</c>: the assistant hears the state, and that the page changed. The
    /// stream ends after <see cref="ViewerStreamLifetime"/> and is opened again, through the policy. With the query <c>check</c>,
    /// it only answers whether the session runs and they may watch (204).</summary>
    public IResult ViewerEvents(HttpContext context, string id)
    {
        var service = Service(context);
        if (Participant(context, service) is not { } viewer || service.FindForViewer(id, viewer) is not { } session)
            return Results.NotFound();
        var query = context.Request.Query;
        if (query.ContainsKey(Check))
            return Results.NoContent();
        return TypedResults.ServerSentEvents(Stream(session, service.Clock, query.ContainsKey(Paged), KeepAlive, ViewerStreamLifetime, context.RequestAborted));
    }

    /// <summary>
    /// <c>GET {pattern}/sessions/{id}/viewer-page</c>: the assistant's browser has the first <paramref name="from"/> bytes of the
    /// page <paramref name="number"/> (0 and 0 at the start) and asks for what follows, at most <paramref name="size"/> bytes: the
    /// rest of that page, then the newest one (200, with <see cref="PageHeader"/>), or nothing newer (204). It asks again once it
    /// has the answer. However slow the link and whatever keeps bytes on the way (HTTP/2, a proxy), no more than one part is thus
    /// ever ahead of what the assistant's browser received, and every part goes through their rights and the state of the session.
    /// </summary>
    public IResult ViewerPart(HttpContext context, string id, long number, int from, int size)
    {
        if (from < 0 || size < 1)
            return Results.BadRequest();
        var service = Service(context);
        if (Participant(context, service) is not { } viewer || !service.TryNextPage(id, viewer, number, from, out var page))
            return Results.NotFound();
        if (page is null)
            return Results.NoContent();
        var rest = page.Content.AsMemory(page.Number == number ? from : 0);
        context.Response.Headers[PageHeader] = string.Create(CultureInfo.InvariantCulture, $"{page.Number} {page.Content.Length}");
        return Results.Bytes(rest[..Math.Min(rest.Length, Math.Min(size, LargestPart))], "application/octet-stream");
    }

    /// <summary>How often the user's stream sends a <c>ping</c> when nothing changes, which their browser answers.</summary>
    internal static TimeSpan UserPing(RemoteAssistanceOptions options)
    {
        var ping = options.UserAbsenceTimeout / PingsPerAbsence;
        return ping < KeepAlive ? ping : KeepAlive;
    }

    /// <summary>
    /// The events of a session: <c>status</c> at every change, a new page included (the last one says <c>ended</c>), and
    /// <c>ping</c> when nothing changed for <paramref name="quiet"/>. The page itself never goes with them: nothing would tell how
    /// much of it is still on its way. After <paramref name="lifetime"/> the stream says <c>renew</c> and ends; the state was told
    /// at least once by then, however slow the link. Without <paramref name="tellsPages"/>, the stream is that of a page which
    /// waits for the user's page there: it is told that it does not show the latest one.
    /// </summary>
    internal static async IAsyncEnumerable<SseItem<string>> Stream(RemoteAssistanceSession session, TimeProvider clock, bool tellsPages, TimeSpan quiet, TimeSpan lifetime,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var seen = -1L;
        var opened = clock.GetUtcNow();
        while (!cancellationToken.IsCancellationRequested)
        {
            // A session that is over is still told: nothing of the page goes with it.
            if (seen >= 0 && Left() <= TimeSpan.Zero && session.State != RemoteAssistanceState.Ended)
            {
                yield return new SseItem<string>("{}", "renew");
                yield break;
            }

            var version = session.Version;
            if (version == seen)
            {
                yield return new SseItem<string>("{}", "ping");
                await session.WaitForChangeAsync(seen, Wait(), clock, cancellationToken);
                continue;
            }

            seen = version;
            var status = session.Status();
            if (!tellsPages && session.Page is not null)
                status = status with { PageRefused = true };
            yield return new SseItem<string>(JsonSerializer.Serialize(status, Json), "status");
            if (session.State == RemoteAssistanceState.Ended)
                yield break;
            await session.WaitForChangeAsync(seen, Wait(), clock, cancellationToken);
        }

        TimeSpan Left() => lifetime == Timeout.InfiniteTimeSpan ? quiet : opened + lifetime - clock.GetUtcNow();
        TimeSpan Wait() => TimeSpan.FromTicks(Math.Clamp(Left().Ticks, 0, quiet.Ticks));
    }

    /// <summary>What answers a page that may not be read, <see langword="null"/> when it may.</summary>
    private static IResult? Refusal(SnapshotAdmission admission) => admission switch
    {
        SnapshotAdmission.Admitted => null,
        SnapshotAdmission.NotActive => Results.Conflict(),
        SnapshotAdmission.Throttled => Results.StatusCode(StatusCodes.Status429TooManyRequests),
        _ => Results.NotFound(),
    };

    /// <summary>The status that answers a body its client did not send as it should: it went away (499), was too slow (408), or
    /// what the server says of it. <see langword="null"/> for a failure that is not the client's.</summary>
    private static int? ClientFault(HttpContext context, Exception exception) => exception switch
    {
        BadHttpRequestException refused => refused.StatusCode,
        ConnectionResetException or ConnectionAbortedException => StatusCodes.Status499ClientClosedRequest,
        IOException or OperationCanceledException when context.RequestAborted.IsCancellationRequested => StatusCodes.Status499ClientClosedRequest,
        _ => null,
    };

    /// <summary>Reads and renders the page, or tells the status that refuses it.</summary>
    private static async Task<(RemotePageView? Page, int Failure)> ReadPageAsync(HttpContext context, RemoteAssistanceOptions options)
    {
        var (snapshot, failure) = await ReadSnapshotAsync(context, options.MaxSnapshotBytes);
        return snapshot is null
            ? (null, failure)
            : (PageSnapshotRenderer.Render(snapshot, options.MaxSnapshotNodes), StatusCodes.Status400BadRequest);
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

    /// <summary>The address of the endpoints for the browser: the application's base path (<c>UsePathBase</c>, a virtual
    /// application), then the pattern.</summary>
    private string Address(HttpContext context) =>
        context.Request.PathBase.Add(new PathString("/" + pattern.Trim('/'))).ToUriComponent();

    private static RemoteAssistanceService Service(HttpContext context) =>
        context.RequestServices.GetRequiredService<RemoteAssistanceService>();

    private static RemoteAssistanceParticipant? Participant(HttpContext context, RemoteAssistanceService service) =>
        RemoteAssistanceParticipant.From(context.User, service.Options);

    /// <summary>The body of <c>POST {pattern}/redeem</c>.</summary>
    private sealed record RedeemRequest(string? Code);
}
