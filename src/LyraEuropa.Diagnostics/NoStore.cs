// SPDX-License-Identifier: EUPL-1.2
using Microsoft.AspNetCore.Http;
using Microsoft.Net.Http.Headers;

namespace LyraEuropa.Diagnostics;

/// <summary>The endpoint filter of the diagnostics pages: their answers are never cached.</summary>
internal static class NoStore
{
    /// <summary>
    /// Sets <c>Cache-Control: no-cache, no-store</c> and <c>Pragma: no-cache</c> before the endpoint answers: the
    /// headers the antiforgery token of the rules page requires, so it keeps them instead of rewriting them and
    /// logging a warning.
    /// </summary>
    public static ValueTask<object?> Apply(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var headers = context.HttpContext.Response.Headers;
        headers[HeaderNames.CacheControl] = "no-cache, no-store";
        headers[HeaderNames.Pragma] = "no-cache";
        return next(context);
    }
}
