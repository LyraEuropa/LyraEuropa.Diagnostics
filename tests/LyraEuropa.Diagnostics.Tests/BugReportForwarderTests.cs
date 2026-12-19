// SPDX-License-Identifier: EUPL-1.2
using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using LyraEuropa.Diagnostics.BugReports;

namespace LyraEuropa.Diagnostics.Tests;

/// <summary>
/// The outbox against a real collector on a local Kestrel port, following the collector contract: multipart with a
/// JSON <c>report</c> part and a PNG <c>screenshot</c> part, the key header, 201/200 sent, 401/413 refused for good,
/// anything else retried later with the same report id.
/// </summary>
public sealed class BugReportForwarderTests : IAsyncDisposable
{
    private const string Key = "test-key-123";
    private const int NotJson = -1;
    private const int Slow = -2;
    private const int Redirect = -3;
    private const int LongAnswer = -4;
    private const int Trickle = -5;
    private const int TrickleSeconds = 8;
    private readonly TempLogFolder _folder = new();
    private readonly ManualClock _clock = new(BugReportSamples.Noon);
    private readonly ConcurrentQueue<Received> _received = new();
    private readonly ConcurrentQueue<int> _answers = new();
    private readonly HashSet<Guid> _known = [];
    private readonly ConcurrentQueue<string> _elsewhere = new();
    private WebApplication? _collector;

    private async Task<string> StartCollectorAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseKestrel().UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        _collector = builder.Build();
        _collector.MapPost("/base/api/bug-reports", async (HttpContext context) =>
        {
            // The sections are read raw, so the test sees each part's name, file name and content type as sent.
            var boundary = Microsoft.Net.Http.Headers.HeaderUtilities.RemoveQuotes(
                Microsoft.Net.Http.Headers.MediaTypeHeaderValue.Parse(context.Request.ContentType).Boundary).Value!;
            var reader = new Microsoft.AspNetCore.WebUtilities.MultipartReader(boundary, context.Request.Body);
            string? json = null, reportType = null, screenshotType = null;
            long screenshotLength = 0;
            while (await reader.ReadNextSectionAsync() is { } section)
            {
                var name = Microsoft.Net.Http.Headers.ContentDispositionHeaderValue.Parse(section.ContentDisposition).Name.Value?.Trim('"');
                using var body = new MemoryStream();
                await section.Body.CopyToAsync(body);
                if (name == "report")
                {
                    json = System.Text.Encoding.UTF8.GetString(body.ToArray());
                    reportType = section.ContentType;
                }
                else if (name == "screenshot")
                {
                    screenshotType = section.ContentType;
                    screenshotLength = body.Length;
                }
            }
            var id = JsonDocument.Parse(json!).RootElement.GetProperty("reportId").GetGuid();
            _received.Enqueue(new Received(context.Request.Headers["X-Bug-Report-Key"].ToString(), reportType, json!, screenshotType, screenshotLength, id));
            if (_answers.TryDequeue(out var status) && status != 0)
            {
                if (status == NotJson)
                    return Results.Text("stored", statusCode: 201);
                if (status == Redirect)
                    return Results.Redirect("/elsewhere", permanent: false, preserveMethod: true);
                if (status == LongAnswer)
                    return Results.Text("{\"pad\":\"" + new string('a', BugReportForwarder.MaxAnswerBytes) + "\",\"id\":\"c-long\"}", "application/json", statusCode: 201);
                if (status == Slow)
                {
                    await Task.Delay(TimeSpan.FromSeconds(3));
                    return Results.StatusCode(201);
                }
                if (status == Trickle)
                {
                    // The headers at once, then the body one byte a second, for longer than the outbox may wait.
                    context.Response.StatusCode = StatusCodes.Status201Created;
                    context.Response.ContentType = "application/json";
                    await context.Response.StartAsync();
                    try
                    {
                        for (var second = 0; second < TrickleSeconds; second++)
                        {
                            await context.Response.WriteAsync(" ", context.RequestAborted);
                            await context.Response.Body.FlushAsync(context.RequestAborted);
                            await Task.Delay(TimeSpan.FromSeconds(1), context.RequestAborted);
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        // The outbox gave up on the answer: the connection is gone.
                        return Results.Empty;
                    }
                    return Results.Empty;
                }
                return Results.StatusCode(status);
            }
            if (context.Request.Headers["X-Bug-Report-Key"] != Key)
                return Results.StatusCode(StatusCodes.Status401Unauthorized);
            lock (_known)
            {
                return _known.Add(id) ? Results.Json(new { id = "c-" + id.ToString("N")[..8] }, statusCode: 201) : Results.Json(new { id = "c-" + id.ToString("N")[..8] });
            }
        });
        // Where a redirect points: the key must never arrive here.
        _collector.MapPost("/elsewhere", (HttpContext context) =>
        {
            _elsewhere.Enqueue(context.Request.Headers["X-Bug-Report-Key"].ToString());
            return Results.Json(new { id = "stolen" }, statusCode: 201);
        });
        await _collector.StartAsync(TestContext.Current.CancellationToken);
        var address = _collector.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        return address + "/base";
    }

    private (FileSystemBugReportStore Store, BugReportForwarder Forwarder) Outbox(string? baseUrl, string key = Key, TimeSpan? timeout = null) =>
        Outbox(baseUrl, store => store, NullLogger<BugReportForwarder>.Instance, key, timeout);

    private (FileSystemBugReportStore Store, BugReportForwarder Forwarder) Outbox(
        string? baseUrl, Func<IBugReportStore, IBugReportStore> wrap, ILogger<BugReportForwarder> logger, string key = Key, TimeSpan? timeout = null)
    {
        var options = Options.Create(new BugReportOptions
        {
            Directory = _folder.Path,
            Collector = new BugReportCollectorOptions { BaseUrl = baseUrl, Key = key, InitialRetryDelay = TimeSpan.FromSeconds(30), RequestTimeout = timeout ?? TimeSpan.FromSeconds(60) },
        });
        var store = new FileSystemBugReportStore(options, NullLogger<FileSystemBugReportStore>.Instance);
        return (store, new BugReportForwarder(wrap(store), options, _clock, logger));
    }

    private static Task AddPendingAsync(IBugReportStore store, BugReport report, byte[]? png) =>
        store.AddAsync(report, png, new BugReportForwarding { State = BugReportForwardState.Pending }, TestContext.Current.CancellationToken);

    [Fact]
    public async Task APendingReport_IsPostedAsTheContractSays_AndMarkedSent()
    {
        var ct = TestContext.Current.CancellationToken;
        var (store, forwarder) = Outbox(await StartCollectorAsync());
        using var owned = forwarder;
        var report = BugReportSamples.Report();
        await AddPendingAsync(store, report, BugReportSamples.Png());

        Assert.Equal(1, await forwarder.ForwardDueAsync(ct));

        var received = Assert.Single(_received);
        Assert.Equal(Key, received.Key);
        Assert.Equal("application/json", received.ReportType);
        Assert.Equal("image/png", received.ScreenshotType);
        Assert.Equal(BugReportSamples.Png().Length, received.ScreenshotLength);
        var json = JsonDocument.Parse(received.Json).RootElement;
        foreach (var name in new[] { "reportId", "createdAt", "appName", "appVersion", "environment", "user", "page", "description", "jsState", "dotnetState" })
            Assert.True(json.TryGetProperty(name, out _), name);
        Assert.Equal("Ada", json.GetProperty("user").GetProperty("name").GetString());
        Assert.Equal("2026-12-18T12:00:00+00:00", json.GetProperty("createdAt").GetString());
        var stored = await store.GetAsync(report.ReportId, ct);
        Assert.Equal(BugReportForwardState.Sent, stored!.Forwarding.State);
        Assert.Equal("c-" + report.ReportId.ToString("N")[..8], stored.Forwarding.RemoteId);
        Assert.Equal(0, await forwarder.ForwardDueAsync(ct));
    }

    [Fact]
    public async Task AFailure_IsRetriedAfterTheBackoff_WithTheSameId_AndTheCollectorsAlreadyReceivedCountsAsSent()
    {
        var ct = TestContext.Current.CancellationToken;
        var (store, forwarder) = Outbox(await StartCollectorAsync());
        using var owned = forwarder;
        var report = BugReportSamples.Report();
        await AddPendingAsync(store, report, null);
        // The collector stores the report but its answer is lost (a 503 from a proxy): the next attempt gets 200.
        lock (_known) _known.Add(report.ReportId);
        _answers.Enqueue(503);

        await forwarder.ForwardDueAsync(ct);
        var pending = (await store.GetAsync(report.ReportId, ct))!.Forwarding;
        Assert.Equal(BugReportForwardState.Pending, pending.State);
        Assert.Equal(1, pending.Attempts);
        Assert.Equal(BugReportSamples.Noon.AddSeconds(30), pending.NextAttemptAt);
        Assert.Contains("503", pending.LastError);

        _clock.Advance(TimeSpan.FromSeconds(29));
        Assert.Equal(0, await forwarder.ForwardDueAsync(ct));
        _clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(1, await forwarder.ForwardDueAsync(ct));

        var sent = (await store.GetAsync(report.ReportId, ct))!.Forwarding;
        Assert.Equal(BugReportForwardState.Sent, sent.State);
        Assert.Equal(2, sent.Attempts);
        Assert.All(_received, received => Assert.Equal(report.ReportId, received.Id));
        Assert.Equal(2, _received.Count);
    }

    [Fact]
    public async Task AnUnreachableCollector_IsRetried()
    {
        var ct = TestContext.Current.CancellationToken;
        var (store, forwarder) = Outbox("http://127.0.0.1:9");
        using var owned = forwarder;
        var report = BugReportSamples.Report();
        await AddPendingAsync(store, report, null);

        await forwarder.ForwardDueAsync(ct);

        var forwarding = (await store.GetAsync(report.ReportId, ct))!.Forwarding;
        Assert.Equal(BugReportForwardState.Pending, forwarding.State);
        Assert.NotNull(forwarding.LastError);
    }

    [Theory]
    [InlineData(401)]
    [InlineData(413)]
    public async Task ARefusal_IsFinal(int status)
    {
        var ct = TestContext.Current.CancellationToken;
        var (store, forwarder) = Outbox(await StartCollectorAsync());
        using var owned = forwarder;
        var report = BugReportSamples.Report();
        await AddPendingAsync(store, report, null);
        _answers.Enqueue(status);

        await forwarder.ForwardDueAsync(ct);
        _clock.Advance(TimeSpan.FromDays(1));
        Assert.Equal(0, await forwarder.ForwardDueAsync(ct));

        var forwarding = (await store.GetAsync(report.ReportId, ct))!.Forwarding;
        Assert.Equal(BugReportForwardState.Failed, forwarding.State);
        Assert.Contains(status.ToString(System.Globalization.CultureInfo.InvariantCulture), forwarding.LastError);
        Assert.Single(_received);
    }

    [Fact]
    public async Task AWrongKey_IsRefusedByTheCollector_AndNeverRetried()
    {
        var ct = TestContext.Current.CancellationToken;
        var (store, forwarder) = Outbox(await StartCollectorAsync(), key: "wrong");
        using var owned = forwarder;
        var report = BugReportSamples.Report();
        await AddPendingAsync(store, report, null);

        await forwarder.ForwardDueAsync(ct);

        Assert.Equal(BugReportForwardState.Failed, (await store.GetAsync(report.ReportId, ct))!.Forwarding.State);
    }

    [Fact]
    public async Task AReportAboveTenMegabytes_IsRefusedWithoutBeingSent()
    {
        var ct = TestContext.Current.CancellationToken;
        var (store, forwarder) = Outbox(await StartCollectorAsync());
        using var owned = forwarder;
        var report = BugReportSamples.Report();
        await AddPendingAsync(store, report, BugReportSamples.Png((int)BugReportForwarder.MaxRequestBytes));

        await forwarder.ForwardDueAsync(ct);

        Assert.Equal(BugReportForwardState.Failed, (await store.GetAsync(report.ReportId, ct))!.Forwarding.State);
        Assert.Empty(_received);
    }

    [Fact]
    public async Task WithoutACollector_NothingIsSent()
    {
        var ct = TestContext.Current.CancellationToken;
        var (store, forwarder) = Outbox(null);
        using var owned = forwarder;
        await AddPendingAsync(store, BugReportSamples.Report(), null);

        Assert.False(forwarder.IsConfigured);
        Assert.Equal(0, await forwarder.ForwardDueAsync(ct));
    }

    [Fact]
    public async Task ACollectorAnsweringWithoutJson_StillHasTheReport()
    {
        var ct = TestContext.Current.CancellationToken;
        var (store, forwarder) = Outbox(await StartCollectorAsync());
        using var owned = forwarder;
        var report = BugReportSamples.Report();
        await AddPendingAsync(store, report, null);
        _answers.Enqueue(NotJson);

        await forwarder.ForwardDueAsync(ct);

        var forwarding = (await store.GetAsync(report.ReportId, ct))!.Forwarding;
        Assert.Equal(BugReportForwardState.Sent, forwarding.State);
        Assert.Null(forwarding.RemoteId);
    }

    [Fact]
    public async Task ACollectorThatDoesNotAnswerInTime_IsRetried()
    {
        var ct = TestContext.Current.CancellationToken;
        var (store, forwarder) = Outbox(await StartCollectorAsync(), timeout: TimeSpan.FromMilliseconds(300));
        using var owned = forwarder;
        var report = BugReportSamples.Report();
        await AddPendingAsync(store, report, null);
        _answers.Enqueue(Slow);

        await forwarder.ForwardDueAsync(ct);

        var forwarding = (await store.GetAsync(report.ReportId, ct))!.Forwarding;
        Assert.Equal(BugReportForwardState.Pending, forwarding.State);
        Assert.Equal("The collector did not answer in time.", forwarding.LastError);
    }

    /// <summary>A collector that sends its headers at once and then its body a byte at a time is given up on after
    /// <see cref="BugReportCollectorOptions.RequestTimeout"/>, body included: the report waits for its next attempt and
    /// the outbox moves on instead of hanging on the answer.</summary>
    [Fact]
    public async Task ACollectorThatSendsItsHeadersThenTricklesTheBody_IsGivenUpOnAfterTheTimeout_AndRetried()
    {
        var ct = TestContext.Current.CancellationToken;
        var (store, forwarder) = Outbox(await StartCollectorAsync(), timeout: TimeSpan.FromMilliseconds(500));
        using var owned = forwarder;
        var report = BugReportSamples.Report();
        await AddPendingAsync(store, report, null);
        _answers.Enqueue(Trickle);

        var clock = System.Diagnostics.Stopwatch.StartNew();
        await forwarder.ForwardDueAsync(ct);
        clock.Stop();

        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(TrickleSeconds / 2), $"The pass took {clock.Elapsed.TotalSeconds:F1} s with a 0.5 s timeout.");
        var forwarding = (await store.GetAsync(report.ReportId, ct))!.Forwarding;
        Assert.Equal(BugReportForwardState.Pending, forwarding.State);
        Assert.Equal("The collector did not answer in time.", forwarding.LastError);
    }

    [Fact]
    public void TheBackoff_DoublesUpToItsCeiling()
    {
        var initial = TimeSpan.FromSeconds(30);
        var max = TimeSpan.FromHours(1);

        Assert.Equal(TimeSpan.FromSeconds(30), BugReportForwarder.RetryDelay(1, initial, max));
        Assert.Equal(TimeSpan.FromSeconds(60), BugReportForwarder.RetryDelay(2, initial, max));
        Assert.Equal(TimeSpan.FromSeconds(240), BugReportForwarder.RetryDelay(4, initial, max));
        Assert.Equal(max, BugReportForwarder.RetryDelay(20, initial, max));
        Assert.Equal(max, BugReportForwarder.RetryDelay(500, initial, max));
    }

    [Fact]
    public async Task TheHostedLoop_SendsANotifiedReport()
    {
        var ct = TestContext.Current.CancellationToken;
        var (store, forwarder) = Outbox(await StartCollectorAsync());
        using var owned = forwarder;
        await forwarder.StartAsync(ct);
        var report = BugReportSamples.Report();
        await AddPendingAsync(store, report, null);
        forwarder.Notify();

        var deadline = DateTime.UtcNow.AddSeconds(10);
        while ((await store.GetAsync(report.ReportId, ct))!.Forwarding.State != BugReportForwardState.Sent && DateTime.UtcNow < deadline)
            await Task.Delay(50, ct);
        await forwarder.StopAsync(ct);

        Assert.Equal(BugReportForwardState.Sent, (await store.GetAsync(report.ReportId, ct))!.Forwarding.State);
    }

    [Theory]
    [InlineData("not an address")]
    [InlineData("ftp://collector.example.org")]
    [InlineData("/relative/path")]
    public async Task AWrongCollectorAddress_TurnsTheOutboxOff_WithAnErrorAndWithoutCrashing(string baseUrl)
    {
        var ct = TestContext.Current.CancellationToken;
        var logger = new ListLogger();
        var options = Options.Create(new BugReportOptions { Directory = _folder.Path, Collector = new BugReportCollectorOptions { BaseUrl = baseUrl, Key = Key } });
        var store = new FileSystemBugReportStore(options, NullLogger<FileSystemBugReportStore>.Instance);
        using var forwarder = new BugReportForwarder(store, options, _clock, logger);
        await AddPendingAsync(store, BugReportSamples.Report(), null);

        await forwarder.StartAsync(ct);
        await forwarder.ExecuteTask!;
        await forwarder.StopAsync(ct);

        Assert.True(forwarder.ExecuteTask.IsCompletedSuccessfully);
        Assert.False(forwarder.IsConfigured);
        Assert.Equal(0, await forwarder.ForwardDueAsync(ct));
        var error = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Error, error.Level);
        Assert.Contains("LyraBugReports:Collector:BaseUrl", error.Message);
        Assert.DoesNotContain(Key, error.Message);
    }

    [Theory]
    [InlineData("https://collector.example.org", "https://collector.example.org/api/bug-reports")]
    [InlineData(" https://collector.example.org/base/ ", "https://collector.example.org/base/api/bug-reports")]
    [InlineData("http://localhost:5080", "http://localhost:5080/api/bug-reports")]
    [InlineData("http://127.0.0.1:5080/base", "http://127.0.0.1:5080/base/api/bug-reports")]
    [InlineData("http://[::1]:5080", "http://[::1]:5080/api/bug-reports")]
    public void TheCollectorEndpoint_IsUnderTheBaseAddress(string baseUrl, string expected) =>
        Assert.Equal(expected, new BugReportCollectorOptions { BaseUrl = baseUrl }.Endpoint()!.ToString());

    /// <summary>The key never travels in clear to another machine: a plain http collector address is refused unless
    /// it is the local machine's.</summary>
    [Theory]
    [InlineData("http://collector.example.org")]
    [InlineData("http://10.0.0.5:5080")]
    [InlineData("http://localhost.example.org")]
    public void APlainHttpCollector_OnAnotherMachine_IsRefused(string baseUrl)
    {
        Assert.Null(new BugReportCollectorOptions { BaseUrl = baseUrl }.Endpoint());
        var result = new BugReportOptionsValidator().Validate(null, new BugReportOptions { Collector = { BaseUrl = baseUrl } });
        Assert.Contains("LyraBugReports:Collector:BaseUrl must be an absolute https address", result.FailureMessage);
    }

    /// <summary>A collector that redirects never gets the key a second time, at the address it points to: the redirect
    /// is not followed and the report fails for good, with the reason.</summary>
    [Fact]
    public async Task ARedirect_IsNotFollowed_SoTheKeyGoesNowhereElse()
    {
        var ct = TestContext.Current.CancellationToken;
        var (store, forwarder) = Outbox(await StartCollectorAsync());
        using var owned = forwarder;
        var report = BugReportSamples.Report();
        await AddPendingAsync(store, report, null);
        _answers.Enqueue(Redirect);

        await forwarder.ForwardDueAsync(ct);

        Assert.Empty(_elsewhere);
        var forwarding = (await store.GetAsync(report.ReportId, ct))!.Forwarding;
        Assert.Equal(BugReportForwardState.Failed, forwarding.State);
        Assert.Contains("307", forwarding.LastError);
        Assert.Contains("A redirect is not followed", forwarding.LastError);
    }

    /// <summary>The collector's answer is read up to a bound for its id: past it the report counts as sent, without
    /// the id.</summary>
    [Fact]
    public async Task ALongAnswer_IsReadOnlyUpToItsBound()
    {
        var ct = TestContext.Current.CancellationToken;
        var (store, forwarder) = Outbox(await StartCollectorAsync());
        using var owned = forwarder;
        var report = BugReportSamples.Report();
        await AddPendingAsync(store, report, null);
        _answers.Enqueue(LongAnswer);

        await forwarder.ForwardDueAsync(ct);

        var forwarding = (await store.GetAsync(report.ReportId, ct))!.Forwarding;
        Assert.Equal(BugReportForwardState.Sent, forwarding.State);
        Assert.Null(forwarding.RemoteId);
    }

    /// <summary>A report the store cannot read (its screenshot file damaged) waits for its next attempt, and the
    /// reports after it still go.</summary>
    [Fact]
    public async Task AReportTheStoreCannotRead_WaitsForItsNextAttempt_AndTheOthersGo()
    {
        var ct = TestContext.Current.CancellationToken;
        var broken = BugReportSamples.Report(at: BugReportSamples.Noon);
        var (store, forwarder) = Outbox(await StartCollectorAsync(), inner => new FailingStore(inner) { BrokenScreenshot = broken.ReportId }, NullLogger<BugReportForwarder>.Instance);
        using var owned = forwarder;
        var later = BugReportSamples.Report(at: BugReportSamples.Noon.AddMinutes(1));
        await AddPendingAsync(store, broken, BugReportSamples.Png());
        await AddPendingAsync(store, later, null);

        Assert.Equal(2, await forwarder.ForwardDueAsync(ct));

        var waiting = (await store.GetAsync(broken.ReportId, ct))!.Forwarding;
        Assert.Equal(BugReportForwardState.Pending, waiting.State);
        Assert.Equal(1, waiting.Attempts);
        Assert.Equal(BugReportSamples.Noon.AddSeconds(30), waiting.NextAttemptAt);
        Assert.Contains("damaged", waiting.LastError);
        Assert.Equal(BugReportForwardState.Sent, (await store.GetAsync(later.ReportId, ct))!.Forwarding.State);
    }

    /// <summary>A store that throws (any exception, not only an I/O one) never stops the hosted loop, nor the host: the
    /// pass is logged and the next one sends the report.</summary>
    [Fact]
    public async Task TheHostedLoop_SurvivesAStoreThatThrows()
    {
        var ct = TestContext.Current.CancellationToken;
        var logger = new ListLogger();
        FailingStore? failing = null;
        var (store, forwarder) = Outbox(await StartCollectorAsync(), inner => failing = new FailingStore(inner) { FailingLists = 1 }, logger);
        using var owned = forwarder;
        var report = BugReportSamples.Report();
        await AddPendingAsync(store, report, null);

        await forwarder.StartAsync(ct);
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!logger.Entries.Any(entry => entry.Level == LogLevel.Error) && DateTime.UtcNow < deadline)
            await Task.Delay(20, ct);
        forwarder.Notify();
        while ((await store.GetAsync(report.ReportId, ct))!.Forwarding.State != BugReportForwardState.Sent && DateTime.UtcNow < deadline)
            await Task.Delay(50, ct);

        Assert.False(forwarder.ExecuteTask!.IsCompleted);
        Assert.Equal(BugReportForwardState.Sent, (await store.GetAsync(report.ReportId, ct))!.Forwarding.State);
        var error = Assert.Single(logger.Entries, entry => entry.Level == LogLevel.Error);
        Assert.Contains("tries again later", error.Message);
        Assert.Equal(0, failing!.FailingLists);
        await forwarder.StopAsync(ct);
        Assert.True(forwarder.ExecuteTask.IsCompletedSuccessfully);
    }

    [Fact]
    public void TheOptionsValidator_NamesEveryWrongSetting()
    {
        var validator = new BugReportOptionsValidator();

        Assert.True(validator.Validate(null, new BugReportOptions()).Succeeded);
        Assert.True(validator.Validate(null, new BugReportOptions { Collector = { BaseUrl = "https://collector.example.org", RequestTimeout = Timeout.InfiniteTimeSpan } }).Succeeded);
        var result = validator.Validate(null, new BugReportOptions
        {
            Collector = { BaseUrl = "collector", RequestTimeout = TimeSpan.Zero, InitialRetryDelay = TimeSpan.FromMinutes(5), MaxRetryDelay = TimeSpan.FromMinutes(1) },
        });

        Assert.True(result.Failed);
        Assert.Equal(3, result.Failures!.Count());
        Assert.Contains("LyraBugReports:Collector:BaseUrl", result.FailureMessage);
        Assert.Contains("LyraBugReports:Collector:RequestTimeout", result.FailureMessage);
        Assert.Contains("LyraBugReports:Collector:InitialRetryDelay", result.FailureMessage);
    }

    [Fact]
    public async Task AHostWithAWrongCollectorAddress_RefusesToStart_NamingTheSetting()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddLyraBugReports(options =>
        {
            options.Directory = _folder.Path;
            options.Collector.BaseUrl = "collector.example.org";
            options.Collector.Key = Key;
        });
        // The options are read as the host is built (the recent-log ring is a logger provider), at the latest when it
        // starts (ValidateOnStart): either way the host never runs with the outbox broken.
        var refused = await Assert.ThrowsAsync<OptionsValidationException>(async () =>
        {
            await using var app = builder.Build();
            await app.StartAsync(TestContext.Current.CancellationToken);
        });

        Assert.Contains("LyraBugReports:Collector:BaseUrl must be an absolute https address", refused.Message);
    }

    public async ValueTask DisposeAsync()
    {
        if (_collector is not null)
            await _collector.DisposeAsync();
        _folder.Dispose();
    }

    /// <summary>A store that fails as a damaged disk or file does: its first lists throw, and one report's screenshot
    /// cannot be read.</summary>
    private sealed class FailingStore(IBugReportStore inner) : IBugReportStore
    {
        public int FailingLists { get; set; }

        public Guid? BrokenScreenshot { get; init; }

        public Task<bool> AddAsync(BugReport report, ReadOnlyMemory<byte>? screenshot, BugReportForwarding forwarding, CancellationToken cancellationToken = default) =>
            inner.AddAsync(report, screenshot, forwarding, cancellationToken);

        public Task<StoredBugReport?> GetAsync(Guid id, CancellationToken cancellationToken = default) => inner.GetAsync(id, cancellationToken);

        public Task<IReadOnlyList<StoredBugReport>> ListAsync(CancellationToken cancellationToken = default)
        {
            if (FailingLists <= 0)
                return inner.ListAsync(cancellationToken);
            FailingLists--;
            throw new InvalidOperationException("The store is unavailable.");
        }

        public Task<byte[]?> ReadScreenshotAsync(Guid id, CancellationToken cancellationToken = default) =>
            id == BrokenScreenshot ? throw new InvalidDataException("The screenshot file is damaged.") : inner.ReadScreenshotAsync(id, cancellationToken);

        public Task<bool> SetStatusAsync(Guid id, BugReportStatus status, CancellationToken cancellationToken = default) => inner.SetStatusAsync(id, status, cancellationToken);

        public Task<bool> SetForwardingAsync(Guid id, BugReportForwarding forwarding, CancellationToken cancellationToken = default) =>
            inner.SetForwardingAsync(id, forwarding, cancellationToken);
    }

    private sealed record Received(string Key, string? ReportType, string Json, string? ScreenshotType, long ScreenshotLength, Guid Id);

    /// <summary>Keeps what the outbox logs.</summary>
    private sealed class ListLogger : ILogger<BugReportForwarder>
    {
        public ConcurrentQueue<(LogLevel Level, string Message)> Entries { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Enqueue((logLevel, formatter(state, exception)));
    }
}
