// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;
using System.Net;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Net.Http.Headers;

namespace LyraEuropa.Diagnostics.Api;

/// <summary>
/// Maps the routes of the JSON APIs. Before a route answers, its query is checked, then, for a write, what proves that
/// the caller means it: the antiforgery token, unless a bearer token alone authenticated the request
/// (<see cref="BearerCaller"/>), then that the body is declared as JSON.
/// </summary>
internal static class ApiEndpoints
{
    public static void Map(RouteGroupBuilder group, IEnumerable<ApiRoute> routes)
    {
        foreach (var route in routes)
            group.MapMethods(route.Path, [route.Method], (Func<HttpContext, Task<IResult>>)(context => AnswerAsync(context, route)));
    }

    private static async Task<IResult> AnswerAsync(HttpContext context, ApiRoute route)
    {
        var query = new ApiQuery(context.Request.Query.Select(parameter =>
            KeyValuePair.Create(parameter.Key, parameter.Value.Select(value => value ?? "").ToArray())));
        var answer = query.Refusal(route.Query)
            ?? await WriteRefusalAsync(context, route.Change)
            ?? (route.IsToken ? Token(context) : await route.Answer(Request(context, query)));
        return ApiAnswers.Result(answer, context.RequestAborted);
    }

    // The route constraint already made the id a number.
    private static ApiRequest Request(HttpContext context, ApiQuery query) => new(
        context.RequestServices, query,
        context.Request.RouteValues["id"] is string id ? int.Parse(id, CultureInfo.InvariantCulture) : 0,
        context.Request.Body, context.RequestAborted);

    /// <summary>The token the writes send, with the cookie it goes with.</summary>
    private static ApiAnswer Token(HttpContext context)
    {
        var tokens = context.RequestServices.GetRequiredService<IAntiforgery>().GetAndStoreTokens(context);
        return ApiAnswer.Ok(new LogsApiToken(tokens.HeaderName, tokens.RequestToken));
    }

    private static async Task<ApiAnswer?> WriteRefusalAsync(HttpContext context, ApiChange change)
    {
        if (change == ApiChange.None)
            return null;
        if (!await BearerCaller.IsAsync(context)
            && !await context.RequestServices.GetRequiredService<IAntiforgery>().IsRequestValidAsync(context))
            return ApiAnswer.Refused("antiforgery", "The antiforgery token is missing or not valid.");
        return change == ApiChange.Body && !DeclaresJson(context.Request)
            ? ApiAnswer.Refused("body", "The body is JSON in UTF-8 (Content-Type: application/json).", HttpStatusCode.UnsupportedMediaType)
            : null;
    }

    // JSON travels in UTF-8 (RFC 8259): another charset, known or not, is refused before the body is read.
    private static bool DeclaresJson(HttpRequest request) =>
        request.HasJsonContentType()
        && MediaTypeHeaderValue.TryParse(request.ContentType, out var media)
        && (!media.Charset.HasValue
            || HeaderUtilities.RemoveQuotes(media.Charset).Equals("utf-8", StringComparison.OrdinalIgnoreCase));
}
