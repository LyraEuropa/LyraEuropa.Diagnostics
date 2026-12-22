// SPDX-License-Identifier: EUPL-1.2
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http;

namespace LyraEuropa.Diagnostics.Api;

/// <summary>
/// The answers of the JSON APIs. They are written with the API's own serializer options, never the host's, so the
/// shape is the same in every host: camelCase. A refusal is a problem document (<c>application/problem+json</c>)
/// whose <c>code</c> a screen can switch on.
/// </summary>
internal static class ApiAnswers
{
    /// <summary>camelCase, names matched without case on the way in.</summary>
    public static readonly JsonSerializerOptions Json = ReadOnly(new JsonSerializerOptions(JsonSerializerDefaults.Web));

    /// <summary>How the body of a write is read: a member the API does not know, or one given twice, is refused
    /// rather than ignored.</summary>
    public static readonly JsonSerializerOptions Body = new(Json)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
    };

    /// <summary>
    /// Makes options several requests share read-only, before the first of them. A JSON result given options that can
    /// still be changed sets their resolver itself, and fails (500) when another request has just started to serialize
    /// with them, which makes them read-only: one of the first two requests of the process could fail so.
    /// </summary>
    public static JsonSerializerOptions ReadOnly(JsonSerializerOptions options)
    {
        options.MakeReadOnly(populateMissingResolver: true);
        return options;
    }

    /// <summary><paramref name="value"/> as JSON.</summary>
    public static IResult Ok<T>(T value) => TypedResults.Json(value, Json);

    /// <summary>A refusal of <paramref name="status"/>, saying why.</summary>
    public static IResult Refused(string code, string detail, int status = StatusCodes.Status400BadRequest) =>
        TypedResults.Problem(detail, statusCode: status, extensions: [KeyValuePair.Create("code", (object?)code)]);
}
