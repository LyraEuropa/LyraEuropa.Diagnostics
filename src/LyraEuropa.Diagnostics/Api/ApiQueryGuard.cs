// SPDX-License-Identifier: EUPL-1.2
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace LyraEuropa.Diagnostics.Api;

/// <summary>
/// Refuses a query a route does not read as sent: a name it does not take, or a name given more than once (names
/// compare without case). Every route of the JSON APIs says which names are its own.
/// </summary>
internal static class ApiQueryGuard
{
    /// <summary>The route takes <paramref name="names"/> and no other query parameter. A name ending with
    /// <c>[</c> stands for every name starting with it, which the handler then checks itself.</summary>
    public static RouteHandlerBuilder TakesQuery(this RouteHandlerBuilder route, params string[] names) =>
        route.AddEndpointFilter((context, next) =>
            Refusal(context.HttpContext.Request.Query, names) is { } refusal
                ? ValueTask.FromResult<object?>(ApiAnswers.Refused("parameter", refusal))
                : next(context));

    private static string? Refusal(IQueryCollection query, string[] names)
    {
        foreach (var (name, values) in query)
        {
            if (!names.Any(taken => Takes(taken, name)))
                return $"Unknown query parameter '{name}'.";
            if (values.Count > 1)
                return $"'{name}' is given more than once.";
        }
        return null;
    }

    private static bool Takes(string taken, string name) => taken.EndsWith('[')
        ? name.StartsWith(taken, StringComparison.OrdinalIgnoreCase)
        : name.Equals(taken, StringComparison.OrdinalIgnoreCase);
}
