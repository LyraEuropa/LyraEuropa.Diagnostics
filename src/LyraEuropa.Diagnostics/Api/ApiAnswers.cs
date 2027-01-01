// SPDX-License-Identifier: EUPL-1.2
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using LyraEuropa.Diagnostics.Logs;

namespace LyraEuropa.Diagnostics.Api;

/// <summary>
/// The answers of the JSON APIs, written over HTTP. A refusal is a problem document (<c>application/problem+json</c>)
/// whose <c>code</c> a screen can switch on.
/// </summary>
internal static class ApiAnswers
{
    /// <summary>The options of the answers (<see cref="ApiJson.Answers"/>).</summary>
    public static readonly JsonSerializerOptions Json = ApiJson.Answers;

    /// <summary><paramref name="answer"/> as the result of an endpoint.</summary>
    public static IResult Result(ApiAnswer answer, CancellationToken aborted)
    {
        var status = (int)answer.Status;
        if (answer.File is { } file)
            return Send(file, aborted);
        if (answer.Value is { } value)
            return TypedResults.Json(value, Json, statusCode: status);
        return answer.Code is { } code
            ? TypedResults.Problem(answer.Detail, statusCode: status, extensions: [KeyValuePair.Create("code", (object?)code)])
            : TypedResults.StatusCode(status);
    }

    /// <summary>A log file as an attachment.</summary>
    public static IResult Send(ApiFile file, CancellationToken cancellationToken) =>
        // Sent as it was when opened, without a length announced up front: the sink may append to it meanwhile.
        TypedResults.Stream(async body =>
        {
            await using (file.Content)
                await LogFileReader.CopySnapshotAsync(file.Content, body, cancellationToken);
        }, "application/octet-stream", file.Name);
}
