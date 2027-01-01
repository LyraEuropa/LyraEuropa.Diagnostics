// SPDX-License-Identifier: EUPL-1.2
using System.Net;

namespace LyraEuropa.Diagnostics.Api;

/// <summary>A file an API hands over; whoever sends it disposes <paramref name="Content"/>.</summary>
internal sealed record ApiFile(string Name, Stream Content);

/// <summary>
/// The answer of a route, before it is written: by ASP.NET Core over HTTP, or by <see cref="InProcessApiHandler"/> in the
/// process. It carries a value (JSON), a file, a refusal (<see cref="Code"/> and <see cref="Detail"/>, a problem document)
/// or nothing but its status.
/// </summary>
internal sealed record ApiAnswer(HttpStatusCode Status)
{
    /// <summary>What is written as JSON, or null.</summary>
    public object? Value { get; private init; }

    /// <summary>The file sent, or null.</summary>
    public ApiFile? File { get; private init; }

    /// <summary>What a screen can switch on, or null when this is no explained refusal.</summary>
    public string? Code { get; private init; }

    /// <summary>Why the request is refused, or null.</summary>
    public string? Detail { get; private init; }

    /// <summary><paramref name="value"/> as JSON.</summary>
    public static ApiAnswer Ok(object value, HttpStatusCode status = HttpStatusCode.OK) => new(status) { Value = value };

    /// <summary>A file.</summary>
    public static ApiAnswer Of(ApiFile file) => new(HttpStatusCode.OK) { File = file };

    /// <summary>A refusal of <paramref name="status"/>, saying why.</summary>
    public static ApiAnswer Refused(string code, string detail, HttpStatusCode status = HttpStatusCode.BadRequest) =>
        new(status) { Code = code, Detail = detail };
}
