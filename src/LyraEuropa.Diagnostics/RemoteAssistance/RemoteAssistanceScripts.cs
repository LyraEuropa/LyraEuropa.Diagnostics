// SPDX-License-Identifier: EUPL-1.2
using System.Security.Cryptography;
using Microsoft.AspNetCore.Http;
using Microsoft.Net.Http.Headers;

namespace LyraEuropa.Diagnostics.RemoteAssistance;

/// <summary>
/// The two browser scripts of remote assistance, embedded in the assembly and served by the endpoints themselves, so
/// the host needs no static file set-up. Their address carries no hash of their bytes: they answer with
/// <c>Cache-Control: no-cache</c> and an <c>ETag</c>, so a browser revalidates them (304 while unchanged) and never
/// runs an old script after an update.
/// </summary>
internal sealed class RemoteAssistanceScripts
{
    private readonly Script _client = Load("client.js");
    private readonly Script _viewer = Load("viewer.js");

    /// <summary>The user's script, <c>GET {pattern}/client.js</c>.</summary>
    public IResult Client(HttpContext context) => Serve(context, _client);

    /// <summary>The assistant's script, <c>GET {pattern}/viewer.js</c>.</summary>
    public IResult Viewer(HttpContext context) => Serve(context, _viewer);

    private static IResult Serve(HttpContext context, Script script)
    {
        var headers = context.Response.Headers;
        headers[HeaderNames.CacheControl] = "no-cache";
        headers[HeaderNames.ETag] = script.ETag;
        headers[HeaderNames.XContentTypeOptions] = "nosniff";
        var requested = context.Request.Headers[HeaderNames.IfNoneMatch];
        if (requested.Any(value => value is not null && value.Split(',').Any(tag => tag.Trim() == script.ETag)))
            return Results.StatusCode(StatusCodes.Status304NotModified);
        return Results.Bytes(script.Bytes, "text/javascript; charset=utf-8");
    }

    private static Script Load(string name)
    {
        var assembly = typeof(RemoteAssistanceScripts).Assembly;
        using var stream = assembly.GetManifestResourceStream($"LyraEuropa.Diagnostics.RemoteAssistance.{name}")
            ?? throw new InvalidOperationException($"The remote assistance script {name} is missing from the assembly.");
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        var bytes = copy.ToArray();
        return new Script(bytes, $"\"{Convert.ToHexStringLower(SHA256.HashData(bytes))[..32]}\"");
    }

    private sealed record Script(byte[] Bytes, string ETag);
}
