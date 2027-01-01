// SPDX-License-Identifier: EUPL-1.2
using System.Diagnostics.Metrics;
using System.Net.WebSockets;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace LyraEuropa.Diagnostics.Tests;

/// <summary>
/// A connection kept open (WebSocket, server-sent events, SignalR) lasts as long as the reader stays: its duration is no
/// answer time and is left out. An ordinary request is never left out for being slow. The hosts listen on a real port:
/// a test server upgrades no connection the way Kestrel does.
/// </summary>
public sealed class LongLivedConnectionTests
{
    [Theory]
    [InlineData("GET", 101, 0)] // WebSocket over HTTP/1.1
    [InlineData("CONNECT", 200, 0)] // WebSocket over HTTP/2
    [InlineData("CONNECT", 403, 1)] // refused: an ordinary, short answer
    [InlineData("GET", 200, 1)]
    [InlineData("GET", 500, 1)]
    [InlineData("POST", 200, 1)]
    public void TheStatusAndTheMethod_TellAConnectionFromARequest_WhateverTheDuration(string method, int status, int measured)
    {
        using var provider = new ServiceCollection().AddMetrics().BuildServiceProvider();
        var factory = provider.GetRequiredService<IMeterFactory>();
        using var recorder = new RequestPerformanceRecorder(Options.Create(new PerformanceOptions()), TimeProvider.System, factory);
        recorder.Start();
        var duration = factory.Create(new MeterOptions(RequestPerformanceRecorder.MeterName))
            .CreateHistogram<double>(RequestPerformanceRecorder.InstrumentName);

        duration.Record(3351.9,
        [
            new("http.route", "/hubs/board"), new("http.request.method", method), new("http.response.status_code", status),
        ]);

        Assert.Equal(measured, recorder.Summarize().SampleCount);
    }

    [Fact]
    public async Task AWebSocket_IsNotMeasured_EvenByTheCollectorAlone()
    {
        await using var app = await StartAsync(services => services.AddLyraPerformanceCollector());
        var ct = TestContext.Current.CancellationToken;
        using (var socket = new ClientWebSocket())
        {
            await socket.ConnectAsync(new Uri(Address(app).Replace("http:", "ws:", StringComparison.Ordinal) + "/socket"), ct);
            await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, ct);
        }

        Assert.Equal(["GET /plain"], await MeasuredAsync(app));
    }

    [Fact]
    public async Task AnEventStream_IsNotMeasured_ButASlowAnswerAndAStreamedPostAre()
    {
        await using var app = await StartAsync(services => services.AddLyraPerformance());
        var ct = TestContext.Current.CancellationToken;
        using var client = new HttpClient { BaseAddress = new Uri(Address(app)) };

        Assert.Equal("data: 1\n\n", await client.GetStringAsync("/events", ct));
        await client.GetStringAsync("/slow", ct);
        using var streamed = await client.PostAsync("/events", null, ct);

        Assert.Equal(["GET /plain", "GET /slow", "POST /events"], await MeasuredAsync(app));
    }

    [Fact]
    public async Task AHub_LongPollingIncluded_OnlyLeavesOutItsWaits()
    {
        await using var app = await StartAsync(services => services.AddLyraPerformance());
        var ct = TestContext.Current.CancellationToken;
        using var client = new HttpClient { BaseAddress = new Uri(Address(app)) };
        using var negotiation = await client.PostAsync("/hub/negotiate?negotiateVersion=1", null, ct);
        using var answer = System.Text.Json.JsonDocument.Parse(await negotiation.Content.ReadAsStringAsync(ct));
        var connection = answer.RootElement.GetProperty("connectionToken").GetString();

        using var poll = await client.GetAsync($"/hub?id={connection}", ct);
        using var unknown = await client.GetAsync("/hub?id=none", ct);

        Assert.True(poll.IsSuccessStatusCode);
        Assert.False(unknown.IsSuccessStatusCode);
        Assert.Equal(["GET /hub", "GET /plain", "POST /hub/negotiate"], await MeasuredAsync(app));
        Assert.Equal((int)unknown.StatusCode, Recorder(app).Summarize().Slowest.Single(call => call.Route == "/hub").StatusCode);
    }

    private static async Task<WebApplication> StartAsync(Action<IServiceCollection> register)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSignalR();
        register(builder.Services);
        var app = builder.Build();
        app.UseWebSockets();
        app.MapGet("/plain", () => "ok");
        app.MapGet("/slow", async () =>
        {
            await Task.Delay(50);
            return "late";
        });
        app.MapMethods("/events", ["GET", "POST"], async (HttpContext context) =>
        {
            context.Response.ContentType = "text/event-stream; charset=utf-8";
            await context.Response.WriteAsync("data: 1\n\n");
        });
        app.MapGet("/socket", async (HttpContext context) =>
        {
            using var socket = await context.WebSockets.AcceptWebSocketAsync();
            await socket.ReceiveAsync(new byte[16], context.RequestAborted);
            await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, context.RequestAborted);
        });
        app.MapHub<EmptyHub>("/hub");
        await app.StartAsync(TestContext.Current.CancellationToken);
        return app;
    }

    private static string Address(WebApplication app) => app.Urls.Single();

    private static RequestPerformanceRecorder Recorder(WebApplication app) => app.Services.GetRequiredService<RequestPerformanceRecorder>();

    /// <summary>What was measured once one more plain request was: those before it have been recorded or left out.</summary>
    private static async Task<IEnumerable<string>> MeasuredAsync(WebApplication app)
    {
        var ct = TestContext.Current.CancellationToken;
        using (var client = new HttpClient { BaseAddress = new Uri(Address(app)) })
            await client.GetStringAsync("/plain", ct);
        // The duration is recorded a moment after the client has read the answer.
        for (var turn = 0; turn < 500 && !Recorder(app).Summarize().Routes.Any(route => route.Route == "/plain"); turn++)
            await Task.Delay(20, ct);
        return Recorder(app).Summarize().Routes.Select(route => $"{route.Method} {route.Route}").Order(StringComparer.Ordinal);
    }

    private sealed class EmptyHub : Hub;
}
