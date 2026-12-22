// SPDX-License-Identifier: EUPL-1.2
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using LyraEuropa.Diagnostics;
using LyraEuropa.Diagnostics.Api;

namespace Microsoft.AspNetCore.Builder;

/// <summary>Maps the JSON API of the performance figures of LyraEuropa.Diagnostics.</summary>
public static class PerformanceApiEndpointRouteBuilderExtensions
{
    /// <summary>The address the API answers on when the host names none.</summary>
    public const string DefaultPattern = "/api/performance";

    /// <summary>
    /// Maps, under <paramref name="pattern"/>, what the performance page shows as JSON, for a host that shows it in its
    /// own screens: <c>GET {pattern}</c> (the slowest calls and every route's percentiles),
    /// <c>GET {pattern}/capabilities</c> and <c>GET {pattern}/version</c> (a value that changes with every call
    /// recorded). Every route asks for <paramref name="authorizationPolicy"/>, answers are never cached and the
    /// requests are left out of the figures; a signed-out caller gets 401 rather than a redirect to a sign-in page.
    /// Shapes: <c>docs/json-api.md</c>. Requires
    /// <see cref="Microsoft.Extensions.DependencyInjection.PerformanceCollectorServiceCollectionExtensions.AddLyraPerformanceCollector"/>
    /// (or <c>AddLyraPerformance</c>) and the host's authorization.
    /// </summary>
    /// <param name="endpoints">The host's endpoints.</param>
    /// <param name="authorizationPolicy">The policy of the callers ("Admin", say). Required: the figures describe the
    /// site.</param>
    /// <param name="pattern">The API's address, <see cref="DefaultPattern"/> by default.</param>
    /// <returns>The route group, for the host's other conventions.</returns>
    /// <exception cref="InvalidOperationException">The host did not register the recorder.</exception>
    public static RouteGroupBuilder MapLyraPerformanceApi(
        this IEndpointRouteBuilder endpoints, string authorizationPolicy, string pattern = DefaultPattern)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        ArgumentException.ThrowIfNullOrWhiteSpace(authorizationPolicy);
        ArgumentException.ThrowIfNullOrWhiteSpace(pattern);
        if (endpoints.ServiceProvider.GetService(typeof(RequestPerformanceRecorder)) is null)
            throw new InvalidOperationException("The performance API needs AddLyraPerformance() in the host's services.");

        var group = endpoints.MapGroup(pattern);
        group.MapGet("/", (Func<HttpContext, Task<IResult>>)PerformanceApiHandlers.Summary).TakesQuery();
        group.MapGet("/capabilities", (Func<HttpContext, Task<IResult>>)PerformanceApiHandlers.Capabilities).TakesQuery();
        group.MapGet("/version", (Func<HttpContext, Task<IResult>>)PerformanceApiHandlers.Version).TakesQuery();
        group.RequireAuthorization(authorizationPolicy);
        group.DisableCookieRedirect();
        group.DisableHttpMetrics();
        group.AddEndpointFilter(NoStore.Apply);
        return group;
    }
}
