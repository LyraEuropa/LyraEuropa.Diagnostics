// SPDX-License-Identifier: EUPL-1.2
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace LyraEuropa.Diagnostics.BugReports;

/// <summary>
/// The outbox: sends the stored reports whose <see cref="BugReportForwarding.State"/> is
/// <see cref="BugReportForwardState.Pending"/> to the central collector, <c>POST {BaseUrl}/api/bug-reports</c> with the
/// <c>X-Bug-Report-Key</c> header and a <c>multipart/form-data</c> body (<c>report</c> as JSON, <c>screenshot</c> as PNG).
/// The same report id is sent at every attempt, so the collector answers 200 to a report it already has.
/// <list type="bullet">
/// <item>201 or 200: <see cref="BugReportForwardState.Sent"/>, with the collector's id.</item>
/// <item>400, 401, 403, 413, 415, 422, or a report above 10 MB: <see cref="BugReportForwardState.Failed"/>, never
/// retried (a wrong key or an invalid report does not heal by waiting); the error stays on the report.</item>
/// <item>A redirect (3xx): <see cref="BugReportForwardState.Failed"/>; it is never followed, so the key only goes to the
/// configured address.</item>
/// <item>Anything else (network error, timeout, 404 while the collector is not deployed, 408, 429, 5xx, a report the
/// store cannot read): retried after <see cref="BugReportCollectorOptions.InitialRetryDelay"/>, doubled at each failure
/// up to <see cref="BugReportCollectorOptions.MaxRetryDelay"/>.</item>
/// </list>
/// The key is never logged nor stored with the report, and is sent only over https (plain http to the local machine
/// only, see <see cref="BugReportCollectorOptions.BaseUrl"/>). A pass that fails (the store unreadable) is logged and
/// the outbox tries again later: it never stops the host.
/// </summary>
public sealed class BugReportForwarder : BackgroundService
{
    /// <summary>The path appended to the collector's base address.</summary>
    public const string CollectorPath = BugReportCollectorOptions.EndpointPath;

    /// <summary>The header carrying the application's key.</summary>
    public const string KeyHeader = "X-Bug-Report-Key";

    /// <summary>The largest request the collector accepts, in bytes (10 MB).</summary>
    public const long MaxRequestBytes = 10_000_000;

    /// <summary>The most of the collector's answer read for its id, in bytes (64 KiB): past it the report counts as sent,
    /// without the collector's id.</summary>
    internal const int MaxAnswerBytes = 64 * 1024;

    private static readonly HttpStatusCode[] Permanent =
    [
        HttpStatusCode.BadRequest, HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden, HttpStatusCode.RequestEntityTooLarge,
        HttpStatusCode.UnsupportedMediaType, HttpStatusCode.UnprocessableEntity,
    ];

    private readonly IBugReportStore _store;
    private readonly BugReportCollectorOptions _collector;
    private readonly Uri? _endpoint;
    private readonly TimeProvider _time;
    private readonly ILogger<BugReportForwarder> _logger;
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly SemaphoreSlim _wake = new(0, int.MaxValue);
    private readonly SemaphoreSlim _pass = new(1, 1);

    /// <summary>Creates the outbox.</summary>
    /// <param name="store">Where the reports and their outbox state are kept.</param>
    /// <param name="options">The bug report options; the collector part is read.</param>
    /// <param name="time">The clock the attempts are scheduled with.</param>
    /// <param name="logger">Where failed attempts are reported (without the key).</param>
    /// <param name="http">The client the reports are posted with; when null, one with its own pooled handler that never
    /// follows a redirect. A client given here must not follow redirects either: the key would go along.</param>
    public BugReportForwarder(IBugReportStore store, IOptions<BugReportOptions> options, TimeProvider time, ILogger<BugReportForwarder> logger, HttpClient? http = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _collector = options.Value.Collector;
        _endpoint = _collector.Endpoint();
        _time = time ?? TimeProvider.System;
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _ownsHttp = http is null;
        _http = http ?? new HttpClient(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5), AllowAutoRedirect = false });
        _http.Timeout = _collector.RequestTimeout;
    }

    /// <summary>Whether a collector is configured with a usable address and a key: without both the outbox does
    /// nothing.</summary>
    public bool IsConfigured => _collector.IsConfigured && _endpoint is not null;

    /// <summary>Wakes the outbox now (a new report was stored) instead of at its next scheduled check.</summary>
    public void Notify() => _wake.Release();

    /// <summary>One pass: sends every pending report whose next attempt is due, one after the other.</summary>
    /// <param name="cancellationToken">Stops the pass before the next report.</param>
    /// <returns>How many reports were attempted.</returns>
    public async Task<int> ForwardDueAsync(CancellationToken cancellationToken = default)
    {
        if (!IsConfigured)
            return 0;
        await _pass.WaitAsync(cancellationToken);
        try
        {
            var now = _time.GetUtcNow();
            var due = (await _store.ListAsync(cancellationToken))
                .Where(stored => stored.Forwarding.State == BugReportForwardState.Pending && (stored.Forwarding.NextAttemptAt ?? now) <= now)
                .OrderBy(stored => stored.Report.CreatedAt)
                .ToList();
            foreach (var stored in due)
            {
                cancellationToken.ThrowIfCancellationRequested();
                BugReportForwarding outcome;
                try
                {
                    outcome = await SendAsync(stored, cancellationToken);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    // A report the store cannot read (a damaged screenshot file) waits for its next attempt; the reports
                    // after it still go.
                    outcome = Retry(stored.Forwarding.Attempts + 1, exception.Message);
                }
                await _store.SetForwardingAsync(stored.Report.ReportId, outcome, cancellationToken);
            }
            return due.Count;
        }
        finally
        {
            _pass.Release();
        }
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (_collector.IsConfigured && _endpoint is null)
            _logger.LogError("The bug report outbox is off: {Section}:Collector:BaseUrl is not an absolute https address (nor an http address of the local machine)", BugReportOptions.ConfigurationSection);
        if (!IsConfigured)
            return;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await ForwardDueAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                // Whatever the store throws, the outbox goes on: a background service that fails stops the host.
                _logger.LogError(exception, "A pass of the bug report outbox failed; it tries again later");
            }
            try
            {
                await _wake.WaitAsync(TimeSpan.FromSeconds(30), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
        }
    }

    private async Task<BugReportForwarding> SendAsync(StoredBugReport stored, CancellationToken cancellationToken)
    {
        var attempts = stored.Forwarding.Attempts + 1;
        var screenshot = stored.HasScreenshot ? await _store.ReadScreenshotAsync(stored.Report.ReportId, cancellationToken) : null;
        var json = JsonSerializer.SerializeToUtf8Bytes(stored.Report, FileSystemBugReportStore.Json);
        if (json.LongLength + (screenshot?.LongLength ?? 0) > MaxRequestBytes)
            return Fail(attempts, $"The report is larger than {MaxRequestBytes} bytes.");

        using var content = new MultipartFormDataContent();
        var report = new ByteArrayContent(json);
        report.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        content.Add(report, "report");
        if (screenshot is not null)
        {
            var image = new ByteArrayContent(screenshot);
            image.Headers.ContentType = new MediaTypeHeaderValue("image/png");
            content.Add(image, "screenshot", "screenshot.png");
        }
        using var request = new HttpRequestMessage(HttpMethod.Post, _endpoint) { Content = content };
        request.Headers.Add(KeyHeader, _collector.Key);
        // One deadline for the whole attempt, the answer's body included: the client's own timeout stops at the headers
        // (ResponseHeadersRead), and a collector that trickles its body would otherwise hold the outbox for good.
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        attempt.CancelAfter(_collector.RequestTimeout);
        try
        {
            // The headers only: the answer's body is read, bounded, for a stored report's id alone.
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, attempt.Token);
            if (response.StatusCode is HttpStatusCode.Created or HttpStatusCode.OK)
                return new BugReportForwarding { State = BugReportForwardState.Sent, Attempts = attempts, RemoteId = await RemoteIdAsync(response, attempt.Token) };
            var error = $"The collector answered {(int)response.StatusCode} {response.ReasonPhrase}.";
            if ((int)response.StatusCode is >= 300 and < 400)
                return Fail(attempts, error + " A redirect is not followed: set the collector's final address in BaseUrl.");
            return Permanent.Contains(response.StatusCode) ? Fail(attempts, error) : Retry(attempts, error);
        }
        catch (HttpRequestException exception)
        {
            return Retry(attempts, exception.Message);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Retry(attempts, "The collector did not answer in time.");
        }
    }

    private BugReportForwarding Fail(int attempts, string error)
    {
        _logger.LogWarning("A bug report was refused by the collector for good: {Error}", error);
        return new BugReportForwarding { State = BugReportForwardState.Failed, Attempts = attempts, LastError = error };
    }

    private BugReportForwarding Retry(int attempts, string error)
    {
        var delay = RetryDelay(attempts, _collector.InitialRetryDelay, _collector.MaxRetryDelay);
        _logger.LogWarning("A bug report could not be sent to the collector (attempt {Attempt}), next attempt in {Delay}: {Error}", attempts, delay, error);
        return new BugReportForwarding
        {
            State = BugReportForwardState.Pending, Attempts = attempts, LastError = error, NextAttemptAt = _time.GetUtcNow() + delay,
        };
    }

    /// <summary>The wait after the <paramref name="attempts"/>-th failure: <paramref name="initial"/> doubled at each
    /// further failure, never above <paramref name="max"/>.</summary>
    internal static TimeSpan RetryDelay(int attempts, TimeSpan initial, TimeSpan max)
    {
        var factor = Math.Pow(2, Math.Clamp(attempts - 1, 0, 30));
        var ticks = Math.Min(initial.Ticks * factor, max.Ticks);
        return TimeSpan.FromTicks((long)ticks);
    }

    private async Task<string?> RemoteIdAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var body = await ReadBoundedAsync(response.Content, cancellationToken);
        if (body is null)
        {
            _logger.LogInformation("The collector acknowledged a bug report with an answer above {Limit} bytes; its id is not read", MaxAnswerBytes);
            return null;
        }
        try
        {
            using var document = JsonDocument.Parse(body);
            return document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty("id", out var id)
                ? id.ToString()
                : null;
        }
        catch (JsonException exception)
        {
            // The contract answers with the id in JSON; a body that is not JSON still means the collector has the report.
            _logger.LogInformation("The collector acknowledged a bug report without a JSON id: {Error}", exception.Message);
            return null;
        }
    }

    /// <summary>The body, or null when it is longer than <see cref="MaxAnswerBytes"/>: never more than that is
    /// read.</summary>
    private static async Task<byte[]?> ReadBoundedAsync(HttpContent content, CancellationToken cancellationToken)
    {
        await using var stream = await content.ReadAsStreamAsync(cancellationToken);
        var buffer = new byte[MaxAnswerBytes + 1];
        var length = 0;
        int read;
        while (length < buffer.Length && (read = await stream.ReadAsync(buffer.AsMemory(length), cancellationToken)) > 0)
            length += read;
        return length > MaxAnswerBytes ? null : buffer[..length];
    }

    /// <inheritdoc />
    public override void Dispose()
    {
        _wake.Dispose();
        _pass.Dispose();
        if (_ownsHttp)
            _http.Dispose();
        base.Dispose();
    }
}
