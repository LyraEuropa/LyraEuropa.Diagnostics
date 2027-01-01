// SPDX-License-Identifier: EUPL-1.2
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace LyraEuropa.Diagnostics.Api;

/// <summary><c>GET {pattern}/capabilities</c> of the performance API. The percentile thresholds are the calls below
/// which the figure is the longest duration itself.</summary>
internal sealed record PerformanceApiCapabilities(
    bool Changes, double WindowSeconds, int SlowestCount, int P95DistinctFromMaxCalls, int P99DistinctFromMaxCalls);

/// <summary>One of the slowest calls. An operation has no method and no status code.</summary>
internal sealed record PerformanceApiCall(
    DateTime At, string Method, string Route, bool IsOperation, int? StatusCode, bool Succeeded, double DurationMs)
{
    public static PerformanceApiCall Of(RequestTimingSample sample) => new(
        sample.At, sample.Method, sample.Route, sample.IsOperation, sample.IsOperation ? null : sample.StatusCode,
        sample.Succeeded, sample.DurationMs);
}

/// <summary>The percentiles of a route or an operation.</summary>
internal sealed record PerformanceApiRoute(
    string Method, string Route, bool IsOperation, int Count, double P50Ms, double P95Ms, double P99Ms, double MaxMs)
{
    public static PerformanceApiRoute Of(RouteTimingSummary route) => new(
        route.Method, route.Route, route.IsOperation, route.Count, route.P50Ms, route.P95Ms, route.P99Ms, route.MaxMs);
}

/// <summary><c>GET {pattern}</c> of the performance API: what the page shows.</summary>
internal sealed record PerformanceApiSummary(
    DateTime WindowStart, IReadOnlyList<PerformanceApiCall> Slowest, DateTime? Since, int SampleCount, bool Truncated,
    IReadOnlyList<PerformanceApiRoute> Routes, string Version, DateTimeOffset ReadAt);

/// <summary><c>GET {pattern}/version</c> of the performance API.</summary>
internal sealed record PerformanceApiRevision(string Version);

/// <summary>The requests of the performance API, over <see cref="RequestPerformanceRecorder"/>.</summary>
internal static class PerformanceApi
{
    /// <summary>The routes of the performance API.</summary>
    public static readonly IReadOnlyList<ApiRoute> Routes =
    [
        new("GET", "/", Summary),
        new("GET", "/capabilities", Capabilities),
        new("GET", "/version", Version),
    ];

    public static Task<ApiAnswer> Summary(ApiRequest request)
    {
        var recorder = Recorder(request);
        // Read before the figures: a call recorded while they are read gives a new value at the next poll.
        var version = recorder.Revision;
        var summary = recorder.Summarize();
        return Task.FromResult(ApiAnswer.Ok(new PerformanceApiSummary(
            summary.WindowStart,
            summary.Slowest.Select(PerformanceApiCall.Of).ToList(),
            summary.Since,
            summary.SampleCount,
            summary.Truncated,
            summary.Routes.Select(PerformanceApiRoute.Of).ToList(),
            version,
            request.Now)));
    }

    public static Task<ApiAnswer> Capabilities(ApiRequest request)
    {
        var options = request.Services.GetRequiredService<IOptions<PerformanceOptions>>().Value;
        return Task.FromResult(ApiAnswer.Ok(new PerformanceApiCapabilities(
            Changes: true, options.Window.TotalSeconds, options.SlowestCount,
            RequestPerformanceReport.P95DistinctFromMaxCalls, RequestPerformanceReport.P99DistinctFromMaxCalls)));
    }

    public static Task<ApiAnswer> Version(ApiRequest request) =>
        Task.FromResult(ApiAnswer.Ok(new PerformanceApiRevision(Recorder(request).Revision)));

    private static RequestPerformanceRecorder Recorder(ApiRequest request) =>
        request.Services.GetRequiredService<RequestPerformanceRecorder>();
}
