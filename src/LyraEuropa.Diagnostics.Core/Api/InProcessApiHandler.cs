// SPDX-License-Identifier: EUPL-1.2
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Web;
using Microsoft.Extensions.DependencyInjection;
using LyraEuropa.Diagnostics.Logs;

namespace LyraEuropa.Diagnostics.Api;

/// <summary>
/// Answers the requests of an <see cref="HttpClient"/> from the services of the process, with the routes ASP.NET Core maps:
/// nothing is sent anywhere. Each request has a scope of its own, as over HTTP, so requests may overlap.
/// </summary>
internal sealed class InProcessApiHandler(IServiceScopeFactory scopes, IReadOnlyDictionary<string, IReadOnlyList<ApiRoute>> apis) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        // Away from the caller's thread: reading and filtering the files must not hold the one that draws the page.
        Task.Run(() => AnswerAsync(request, cancellationToken), cancellationToken);

    private async Task<HttpResponseMessage> AnswerAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var address = request.RequestUri!;
        if (Find(request.Method.Method, address.AbsolutePath) is not var (route, id))
            return Write(new ApiAnswer(HttpStatusCode.NotFound), request);
        var values = HttpUtility.ParseQueryString(address.Query);
        var query = new ApiQuery(values.AllKeys.Select(name => KeyValuePair.Create(name ?? "", values.GetValues(name) ?? [])));
        if (query.Refusal(route.Query) is { } refusal)
            return Write(refusal, request);

        await using var scope = scopes.CreateAsyncScope();
        var body = request.Content is null ? Stream.Null : await request.Content.ReadAsStreamAsync(cancellationToken);
        return Write(await route.Answer(new ApiRequest(scope.ServiceProvider, query, id, body, cancellationToken)), request);
    }

    private (ApiRoute Route, int Id)? Find(string method, string path)
    {
        foreach (var (address, routes) in apis)
        {
            if (!path.StartsWith(address, StringComparison.OrdinalIgnoreCase))
                continue;
            var segments = Segments(path[address.Length..]);
            foreach (var route in routes.Where(route => route.Method == method))
            {
                if (Match(Segments(route.Path), segments) is { } id)
                    return (route, id);
            }
        }
        return null;
    }

    private static string[] Segments(string path) => path.Split('/', StringSplitOptions.RemoveEmptyEntries);

    /// <summary>The id of the address, 0 for a route without one, or null when the address is not the one of the route.</summary>
    private static int? Match(string[] route, string[] address)
    {
        if (route.Length != address.Length)
            return null;
        var id = 0;
        for (var index = 0; index < route.Length; index++)
        {
            var same = route[index] == ApiRoute.IdSegment
                ? int.TryParse(address[index], System.Globalization.CultureInfo.InvariantCulture, out id)
                : route[index].Equals(address[index], StringComparison.OrdinalIgnoreCase);
            if (!same)
                return null;
        }
        return id;
    }

    private static HttpResponseMessage Write(ApiAnswer answer, HttpRequestMessage request)
    {
        var response = new HttpResponseMessage(answer.Status) { RequestMessage = request };
        if (answer.File is { } file)
        {
            response.Content = new StreamContent(new SnapshotStream(file.Content));
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        }
        else if (answer.Value is { } value)
        {
            response.Content = Json(value, "application/json");
        }
        else if (answer.Code is { } code)
        {
            response.Content = Json(new ApiProblem(response.ReasonPhrase, (int)answer.Status, answer.Detail, code), "application/problem+json");
        }
        return response;
    }

    private static ByteArrayContent Json(object value, string type)
    {
        var content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(value, value.GetType(), ApiJson.Answers));
        content.Headers.ContentType = new MediaTypeHeaderValue(type, "utf-8");
        return content;
    }

    private sealed record ApiProblem(string? Title, int Status, string? Detail, string Code);
}
