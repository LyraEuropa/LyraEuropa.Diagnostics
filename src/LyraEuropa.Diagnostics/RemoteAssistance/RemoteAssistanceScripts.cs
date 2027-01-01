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
    // One script for the page, in a block so the texts and the factories are not globals of the host's page.
    private readonly Script _client = Script.Of([.. "{\n"u8, .. Load("texts.js"), .. Load("banner.js"), .. Load("memory.js"), .. Load("patience.js"), .. Load("client.js"), .. "}\n"u8]);
    private readonly Script _viewer = Script.Of(Load("viewer.js"));

    /// <summary>The user's script, <c>GET {pattern}/client.js</c>: the texts, the banner, what the tab keeps, how long a page may take, then the session.</summary>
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

    private static byte[] Load(string name)
    {
        var assembly = typeof(RemoteAssistanceScripts).Assembly;
        using var stream = assembly.GetManifestResourceStream($"LyraEuropa.Diagnostics.RemoteAssistance.{name}")
            ?? throw new InvalidOperationException($"The remote assistance script {name} is missing from the assembly.");
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    }

    private sealed record Script(byte[] Bytes, string ETag)
    {
        public static Script Of(byte[] bytes) => new(bytes, $"\"{Convert.ToHexStringLower(SHA256.HashData(bytes))[..32]}\"");
    }
}
