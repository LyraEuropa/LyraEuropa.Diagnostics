// SPDX-License-Identifier: EUPL-1.2
namespace LyraEuropa.Diagnostics.Api;

/// <summary>A request as a route reads it, whether it came over HTTP or from the process.</summary>
/// <param name="Services">The services of the request.</param>
/// <param name="Query">Its query, already checked against the names the route takes.</param>
/// <param name="Id">The <c>{id}</c> of the address, 0 for a route without one.</param>
/// <param name="Body">Its body, declared as JSON.</param>
/// <param name="Aborted">Cancelled when the caller is gone.</param>
internal sealed record ApiRequest(IServiceProvider Services, ApiQuery Query, int Id, Stream Body, CancellationToken Aborted)
{
    /// <summary>The time, on the host's clock.</summary>
    public DateTimeOffset Now => ((TimeProvider?)Services.GetService(typeof(TimeProvider)) ?? TimeProvider.System).GetUtcNow();
}

/// <summary>What a request changes, so what is checked before it is read.</summary>
internal enum ApiChange
{
    /// <summary>Nothing: a read.</summary>
    None,

    /// <summary>Something, said by the address alone.</summary>
    Address,

    /// <summary>Something, said by a JSON body.</summary>
    Body,
}

/// <summary>
/// A route of a JSON API, the only description of it: ASP.NET Core maps it and <see cref="InProcessApiHandler"/> answers it,
/// so both serve the same addresses and the same shapes.
/// </summary>
/// <param name="Method">The HTTP method.</param>
/// <param name="Path">The address under the one of the API; its one parameter is <c>{id:int}</c>.</param>
/// <param name="Answer">What answers it.</param>
internal sealed record ApiRoute(string Method, string Path, Func<ApiRequest, Task<ApiAnswer>> Answer)
{
    /// <summary>The segment that holds the id.</summary>
    public const string IdSegment = "{id:int}";

    /// <summary>The query parameters taken, none by default (see <see cref="ApiQuery.Refusal"/>).</summary>
    public IReadOnlyList<string> Query { get; init; } = [];

    /// <summary>What the route changes.</summary>
    public ApiChange Change { get; init; }

    /// <summary>True for the token of the writes, which only means something over HTTP.</summary>
    public bool IsToken { get; init; }
}
