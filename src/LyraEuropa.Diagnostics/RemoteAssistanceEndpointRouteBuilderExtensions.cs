// SPDX-License-Identifier: EUPL-1.2
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using LyraEuropa.Diagnostics;
using LyraEuropa.Diagnostics.RemoteAssistance;

namespace Microsoft.AspNetCore.Builder;

/// <summary>Maps the endpoints of remote assistance.</summary>
public static class RemoteAssistanceEndpointRouteBuilderExtensions
{
    /// <summary>
    /// Maps remote assistance under <paramref name="pattern"/>, as one route group whose authorization is set here,
    /// not by the host:
    /// <list type="bullet">
    /// <item>for everyone: <c>GET {pattern}/client.js</c>, the user's script, and <c>GET {pattern}/viewer.js</c>;</item>
    /// <item>for an authenticated user: <c>POST {pattern}/codes</c> (a new code),
    /// <c>GET {pattern}/sessions/{id}/user-events</c> (the session's state, server-sent events),
    /// <c>POST {pattern}/sessions/{id}/snapshot</c> (the page while it is watched),
    /// <c>POST {pattern}/sessions/{id}/withheld</c> (the page is kept back while it hides the banner),
    /// <c>POST {pattern}/sessions/{id}/present</c> (the user is still there, the answer to a <c>ping</c>) and
    /// <c>POST {pattern}/sessions/{id}/stop</c> (the user or the assistant stops);</item>
    /// <item>for <see cref="RemoteAssistanceDefaults.ViewerPolicy"/>: <c>GET {pattern}/view</c> (the assistant's page),
    /// <c>POST {pattern}/redeem</c> (enter a code), <c>GET {pattern}/sessions/{id}/viewer-events</c> (the state, and that
    /// the page changed, server-sent events) and <c>GET {pattern}/sessions/{id}/viewer-page</c> (the page, part by part).</item>
    /// </list>
    /// Every <c>POST</c> must carry the <see cref="RemoteAssistanceDefaults.RequestHeader"/> header, which no other site
    /// can send. The answers are never cached (the scripts are revalidated) and left out of the request metrics.
    /// The host needs <c>UseAuthentication()</c> and <c>UseAuthorization()</c> in its pipeline.
    /// Requires <see cref="Microsoft.Extensions.DependencyInjection.RemoteAssistanceServiceCollectionExtensions.AddLyraRemoteAssistance"/>.
    /// </summary>
    /// <param name="endpoints">The host's endpoints.</param>
    /// <param name="pattern">The address, <see cref="RemoteAssistanceDefaults.Pattern"/> by default.</param>
    /// <returns>The route group, for the host's other conventions.</returns>
    /// <exception cref="InvalidOperationException">The host did not call <c>AddLyraRemoteAssistance()</c>.</exception>
    public static RouteGroupBuilder MapLyraRemoteAssistance(this IEndpointRouteBuilder endpoints, string pattern = RemoteAssistanceDefaults.Pattern)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        ArgumentException.ThrowIfNullOrWhiteSpace(pattern);
        if (endpoints.ServiceProvider.GetService(typeof(RemoteAssistanceService)) is null)
            throw new InvalidOperationException("Remote assistance needs AddLyraRemoteAssistance() in the host's services.");

        var handlers = new RemoteAssistanceHandlers(pattern);
        var scripts = new RemoteAssistanceScripts();
        var group = endpoints.MapGroup(pattern);
        group.DisableHttpMetrics();

        var files = group.MapGroup(string.Empty).AllowAnonymous();
        files.MapGet("/client.js", (Func<HttpContext, IResult>)scripts.Client);
        files.MapGet("/viewer.js", (Func<HttpContext, IResult>)scripts.Viewer);

        var user = group.MapGroup(string.Empty).RequireAuthorization().AddEndpointFilter(NoStore.Apply);
        user.MapPost("/codes", (Func<HttpContext, IResult>)handlers.IssueCode).AddEndpointFilter(RequireHeader);
        user.MapGet("/sessions/{id}/user-events", (Func<HttpContext, string, IResult>)handlers.UserEvents);
        user.MapPost("/sessions/{id}/snapshot", (Func<HttpContext, string, Task<IResult>>)handlers.Snapshot).AddEndpointFilter(RequireHeader);
        user.MapPost("/sessions/{id}/withheld", (Func<HttpContext, string, IResult>)handlers.Withheld).AddEndpointFilter(RequireHeader);
        user.MapPost("/sessions/{id}/present", (Func<HttpContext, string, IResult>)handlers.Present).AddEndpointFilter(RequireHeader);
        user.MapPost("/sessions/{id}/stop", (Func<HttpContext, string, IResult>)handlers.Stop).AddEndpointFilter(RequireHeader);

        var viewer = group.MapGroup(string.Empty).RequireAuthorization(RemoteAssistanceDefaults.ViewerPolicy).AddEndpointFilter(NoStore.Apply);
        viewer.MapGet("/view", (Func<HttpContext, IResult>)handlers.ViewerPage);
        viewer.MapPost("/redeem", (Func<HttpContext, Task<IResult>>)handlers.Redeem).AddEndpointFilter(RequireHeader);
        viewer.MapGet("/sessions/{id}/viewer-events", (Func<HttpContext, string, IResult>)handlers.ViewerEvents);
        viewer.MapGet("/sessions/{id}/viewer-page", (Func<HttpContext, string, long, int, int, IResult>)handlers.ViewerPart);
        return group;
    }

    /// <summary>Refuses a <c>POST</c> without <see cref="RemoteAssistanceDefaults.RequestHeader"/>: a form or an image
    /// of another site cannot set it, and a script of another site needs the host's CORS consent to.</summary>
    private static ValueTask<object?> RequireHeader(EndpointFilterInvocationContext context, EndpointFilterDelegate next) =>
        context.HttpContext.Request.Headers.ContainsKey(RemoteAssistanceDefaults.RequestHeader)
            ? next(context)
            : ValueTask.FromResult<object?>(Results.BadRequest());
}
