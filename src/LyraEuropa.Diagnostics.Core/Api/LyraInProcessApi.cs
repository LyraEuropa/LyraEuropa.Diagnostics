// SPDX-License-Identifier: EUPL-1.2
using Microsoft.Extensions.DependencyInjection;

namespace LyraEuropa.Diagnostics.Api;

/// <summary>
/// The JSON APIs of the logs and of the performance figures inside the process: for a Blazor Server or .NET MAUI
/// application whose pages read them through an <see cref="HttpClient"/>, as a WebAssembly front does over the network.
/// </summary>
public static class LyraInProcessApi
{
    /// <summary>The address of the client: the routes are under <c>logs/</c> and <c>performance</c>.</summary>
    public static readonly Uri BaseAddress = new("http://in-process.invalid/api/");

    /// <summary>
    /// A client the services of the process answer, with the addresses and the shapes of <c>MapLyraLogsApi</c> and
    /// <c>MapLyraPerformanceApi</c> (<c>docs/json-api.md</c>). Nothing is sent over a network, no route is mapped and no
    /// antiforgery token is needed: the token route answers none. The client <b>checks no right</b>: the page that uses
    /// it does. The logs need <c>AddLyraLogs()</c> or <c>AddLyraLogJournal()</c>, the figures <c>AddLyraPerformance()</c>
    /// or <c>AddLyraPerformanceCollector()</c>; an address whose services are missing answers 404. The client holds no
    /// connection and may be kept as long as <paramref name="services"/>.
    /// </summary>
    /// <param name="services">The services of the application, or of a scope of it.</param>
    /// <param name="configure">Optional: what the logs offer (rules, purge, download), the largest page and period, and the
    /// retention a purge starts from; applied after the <c>LyraLogs:Api</c> section, so it has the last word.</param>
    /// <returns>The client, whose base address is <see cref="BaseAddress"/>.</returns>
    /// <exception cref="InvalidOperationException">Neither the logs nor the figures are registered.</exception>
    /// <exception cref="ArgumentOutOfRangeException">A limit of <see cref="LyraLogsApiOptions"/> is out of range.</exception>
    public static HttpClient CreateClient(IServiceProvider services, Action<LyraLogsApiOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        var apis = new Dictionary<string, IReadOnlyList<ApiRoute>>();
        if (services.GetService<LogJournalServices>() is not null)
            apis.Add(BaseAddress.AbsolutePath + "logs/", LogsApi.Routes(services, configure));
        if (services.GetService<RequestPerformanceRecorder>() is not null)
            apis.Add(BaseAddress.AbsolutePath + "performance", PerformanceApi.Routes);
        if (apis.Count == 0)
            throw new InvalidOperationException("The in-process API needs AddLyraLogJournal() or AddLyraPerformanceCollector() in the host's services.");
        return new HttpClient(new InProcessApiHandler(services.GetRequiredService<IServiceScopeFactory>(), apis))
        {
            BaseAddress = BaseAddress,
            // Nothing travels: only the caller decides how long it waits.
            Timeout = Timeout.InfiniteTimeSpan,
        };
    }
}
