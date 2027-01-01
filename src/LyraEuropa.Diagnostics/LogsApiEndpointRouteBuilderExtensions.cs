// SPDX-License-Identifier: EUPL-1.2
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using LyraEuropa.Diagnostics;
using LyraEuropa.Diagnostics.Api;
using LyraEuropa.Diagnostics.Logs;

namespace Microsoft.AspNetCore.Builder;

/// <summary>Maps the JSON API of the logs of LyraEuropa.Diagnostics.</summary>
public static class LogsApiEndpointRouteBuilderExtensions
{
    /// <summary>The address the API answers on when the host names none.</summary>
    public const string DefaultPattern = "/api/logs";

    /// <summary>The configuration section <see cref="LyraLogsApiOptions"/> is read from: <c>LyraLogs:Api:Purge</c>, say.</summary>
    public const string ConfigurationSection = LogsApi.ConfigurationSection;

    /// <summary>
    /// Maps, under <paramref name="pattern"/>, what the logs pages offer as JSON, for a host that shows the logs in
    /// its own screens: <c>GET capabilities</c>, <c>version</c>, <c>files</c>, <c>entries</c>,
    /// <c>download?file=</c>, <c>rules</c>, <c>purge</c> and <c>antiforgery</c>; <c>POST rules</c> and <c>purge</c>,
    /// <c>PUT</c> and <c>DELETE rules/{id}</c>, <c>PUT rules/{id}/enabled</c>. A query parameter a route does not take,
    /// or one given twice, is refused. Every route asks for <paramref name="authorizationPolicy"/>, answers
    /// are never cached and the requests are left out of the request metrics; a signed-out caller gets 401 rather
    /// than a redirect to a sign-in page. The writes check the antiforgery token of <c>GET antiforgery</c>, sent in
    /// the header it names with its cookie, unless the bearer token of the <c>Authorization</c> header, and it alone,
    /// authenticated the caller. Routes and shapes: <c>docs/json-api.md</c>.
    /// Requires <see cref="Microsoft.Extensions.DependencyInjection.LogsServiceCollectionExtensions.AddLyraLogs"/> and
    /// the host's authorization.
    /// </summary>
    /// <param name="endpoints">The host's endpoints.</param>
    /// <param name="authorizationPolicy">The policy of the callers ("Admin", say). Required: the API shows the host's
    /// logs and deletes files.</param>
    /// <param name="pattern">The API's address, <see cref="DefaultPattern"/> by default.</param>
    /// <param name="configure">Optional: what is offered (rules, purge, download), the largest page and period, and
    /// the retention a purge starts from; applied after the <see cref="ConfigurationSection"/> section, so it has the
    /// last word.</param>
    /// <returns>The route group, for the host's other conventions.</returns>
    /// <exception cref="InvalidOperationException">The host did not call <c>AddLyraLogs()</c>.</exception>
    /// <exception cref="ArgumentOutOfRangeException">A limit of <see cref="LyraLogsApiOptions"/> is out of range.</exception>
    public static RouteGroupBuilder MapLyraLogsApi(
        this IEndpointRouteBuilder endpoints, string authorizationPolicy, string pattern = DefaultPattern,
        Action<LyraLogsApiOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        ArgumentException.ThrowIfNullOrWhiteSpace(authorizationPolicy);
        ArgumentException.ThrowIfNullOrWhiteSpace(pattern);
        if (endpoints.ServiceProvider.GetService(typeof(LogsPageServices)) is null)
            throw new InvalidOperationException("The logs API needs AddLyraLogs() in the host's services.");
        var group = endpoints.MapGroup(pattern);
        ApiEndpoints.Map(group, LogsApi.Routes(endpoints.ServiceProvider, configure));
        group.RequireAuthorization(authorizationPolicy);
        // A program calls these: it needs 401 and 403, not a sign-in page answered with 200.
        group.DisableCookieRedirect();
        group.DisableHttpMetrics();
        group.AddEndpointFilter(NoStore.Apply);
        return group;
    }
}
