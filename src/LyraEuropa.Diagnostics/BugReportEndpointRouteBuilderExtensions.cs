// SPDX-License-Identifier: EUPL-1.2
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using LyraEuropa.Diagnostics;
using LyraEuropa.Diagnostics.BugReports;

namespace Microsoft.AspNetCore.Builder;

/// <summary>Maps the bug report endpoints and pages of LyraEuropa.Diagnostics.</summary>
public static class BugReportEndpointRouteBuilderExtensions
{
    /// <summary>The address the pages answer on when the host names none.</summary>
    public const string DefaultPattern = "/bugs";

    /// <summary>
    /// Maps, under <paramref name="pattern"/>:
    /// <list type="bullet">
    /// <item><c>POST {pattern}/reports</c>, where the dialog sends a report: a signed-in user the host's policy accepts
    /// (<see cref="BugReportOptions.SubmitPolicy"/>, else a policy added to the returned group, else the fallback
    /// policy, else any signed-in user). The endpoint checks it itself, the authorization middleware letting it
    /// through: a signed-out user gets 401 through the host's authentication challenge (its <c>WWW-Authenticate</c>
    /// header kept, a redirect to a sign-in page dropped), a user the policy refuses 403.</item>
    /// <item><c>GET {pattern}</c> (the list), <c>GET {pattern}/{id}</c> (a report), <c>GET {pattern}/{id}/screenshot</c>
    /// and <c>POST {pattern}/{id}/status</c>: only the users <paramref name="adminPolicy"/> accepts.</item>
    /// </list>
    /// Complete unstyled HTML pages beside the performance and logs pages, never cached, left out of the request
    /// metrics. The host needs authentication (and the named policy) configured. Requires
    /// <see cref="Microsoft.Extensions.DependencyInjection.BugReportServiceCollectionExtensions.AddLyraBugReports"/>.
    /// </summary>
    /// <param name="endpoints">The host's endpoints.</param>
    /// <param name="adminPolicy">The authorization policy of the administrators' pages ("Admin", say). Required: the
    /// reports carry screenshots and user data.</param>
    /// <param name="pattern">The pages' address, <see cref="DefaultPattern"/> by default.</param>
    /// <returns>The route group, for the host's other conventions.</returns>
    /// <exception cref="InvalidOperationException">The host did not call <c>AddLyraBugReports()</c>.</exception>
    public static RouteGroupBuilder MapLyraBugReports(this IEndpointRouteBuilder endpoints, string adminPolicy, string pattern = DefaultPattern)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        ArgumentException.ThrowIfNullOrWhiteSpace(adminPolicy);
        ArgumentException.ThrowIfNullOrWhiteSpace(pattern);
        if (endpoints.ServiceProvider.GetService(typeof(BugReportSubmission)) is null)
            throw new InvalidOperationException("The bug reports need AddLyraBugReports() in the host's services.");

        var admin = new BugReportAdminHandlers(pattern);
        var group = endpoints.MapGroup(pattern);
        // The submit endpoint evaluates the host's policy itself (BugReportSubmitAuthorization) and answers 401 or 403:
        // the middleware's challenge would let a cookie scheme with a sign-in page (or an OpenID Connect one) redirect,
        // which the browser follows into a 200 page for a report never stored. AllowAnonymous keeps the middleware from
        // answering first; the group's or fallback policy still applies, read from this endpoint's metadata.
        group.MapPost("/reports", (HttpContext context, BugReportSubmission submission) => submission.HandleAsync(context))
            .AllowAnonymous();
        group.MapGet("/", admin.List).RequireAuthorization(adminPolicy);
        group.MapGet("/{id:guid}", admin.Detail).RequireAuthorization(adminPolicy);
        group.MapGet("/{id:guid}/screenshot", admin.Screenshot).RequireAuthorization(adminPolicy);
        group.MapPost("/{id:guid}/status", admin.SetStatus).RequireAuthorization(adminPolicy);
        group.DisableHttpMetrics();
        group.AddEndpointFilter(NoStore.Apply);
        return group;
    }
}
