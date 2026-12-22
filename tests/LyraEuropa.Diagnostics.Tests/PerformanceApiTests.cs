// SPDX-License-Identifier: EUPL-1.2
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;

namespace LyraEuropa.Diagnostics.Tests;

/// <summary>The performance JSON API over real HTTP, fed by the host's real requests and operations.</summary>
public sealed class PerformanceApiTests : IDisposable
{
    private readonly TempLogFolder _folder = new("zz-api-");

    public void Dispose() => _folder.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static List<string> Names(JsonElement element) => element.EnumerateObject().Select(property => property.Name).ToList();

    [Fact]
    public async Task TheSummary_GivesWhatThePageShows_AndTheVersionFollowsTheMeasures()
    {
        await using var host = await ApiHost.StartAsync(_folder.Path);
        await host.SignInAsync();
        var recorder = host.Services.GetRequiredService<RequestPerformanceRecorder>();
        async Task<string> Version() => (await host.GetAsync("/api/performance/version")).GetProperty("version").GetString()!;

        Assert.Equal("7", await host.Client.GetStringAsync("/orders/7", Ct));
        recorder.RecordOperation("Import file", TimeSpan.FromSeconds(90), succeeded: false);
        var routes = await RoutesAsync(host, "/orders/{id}");
        var before = await Version();
        Assert.Equal(before, await Version());

        var summary = await host.GetAsync("/api/performance");

        Assert.Equal(["windowStart", "slowest", "since", "sampleCount", "truncated", "routes", "version", "readAt"], Names(summary));
        Assert.Equal(before, summary.GetProperty("version").GetString());
        Assert.False(summary.GetProperty("truncated").GetBoolean());
        var slowest = summary.GetProperty("slowest")[0];
        Assert.Equal(["at", "method", "route", "isOperation", "statusCode", "succeeded", "durationMs"], Names(slowest));
        Assert.Equal("Import file", slowest.GetProperty("route").GetString());
        Assert.True(slowest.GetProperty("isOperation").GetBoolean());
        Assert.False(slowest.GetProperty("succeeded").GetBoolean());
        Assert.Equal(JsonValueKind.Null, slowest.GetProperty("statusCode").ValueKind);
        Assert.Equal(90000, slowest.GetProperty("durationMs").GetDouble());
        var call = summary.GetProperty("slowest").EnumerateArray().First(sample => sample.GetProperty("route").GetString() == "/orders/{id}");
        Assert.Equal("GET", call.GetProperty("method").GetString());
        Assert.Equal(200, call.GetProperty("statusCode").GetInt32());
        Assert.True(call.GetProperty("succeeded").GetBoolean());

        var order = routes.First(route => route.GetProperty("route").GetString() == "/orders/{id}");
        Assert.Equal(["method", "route", "isOperation", "count", "p50Ms", "p95Ms", "p99Ms", "maxMs"], Names(order));
        Assert.Equal(1, order.GetProperty("count").GetInt32());
        // The API's own requests are not measured.
        Assert.DoesNotContain(routes, route => route.GetProperty("route").GetString()!.StartsWith("/api/", StringComparison.Ordinal));

        recorder.RecordOperation("Import file", TimeSpan.FromMilliseconds(5));
        Assert.NotEqual(before, await Version());
        Assert.Empty(host.Warnings.Events);
    }

    [Fact]
    public async Task TheCapabilities_SayTheWindow()
    {
        await using var host = await ApiHost.StartAsync(_folder.Path);
        await host.SignInAsync();

        var capabilities = await host.GetAsync("/api/performance/capabilities");

        Assert.Equal(
            """{"changes":true,"windowSeconds":604800,"slowestCount":20,"p95DistinctFromMaxCalls":20,"p99DistinctFromMaxCalls":100}""",
            capabilities.GetRawText());
    }

    // The hosting metric of a request is published just after its response is written.
    private static async Task<List<JsonElement>> RoutesAsync(ApiHost host, string route)
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            var routes = (await host.GetAsync("/api/performance")).GetProperty("routes").EnumerateArray().ToList();
            if (routes.Any(line => line.GetProperty("route").GetString() == route))
                return routes;
            await Task.Delay(50, Ct);
        }
        throw new TimeoutException($"{route} was never recorded.");
    }
}
