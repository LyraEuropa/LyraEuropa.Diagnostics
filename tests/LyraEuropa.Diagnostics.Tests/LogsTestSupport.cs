// SPDX-License-Identifier: EUPL-1.2
using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace LyraEuropa.Diagnostics.Tests;

/// <summary>A real log folder under the temporary directory, deleted with the test.</summary>
public sealed class TempLogFolder : IDisposable
{
    public TempLogFolder(string prefix = "")
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "lyra-logs-tests", prefix + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
    }

    public string Path { get; }

    public string File(string name) => System.IO.Path.Combine(Path, name);

    /// <summary>Writes <paramref name="lines"/>, each ended by a new line, and dates the file.</summary>
    public string Write(string name, IEnumerable<string> lines, DateTime? lastWriteUtc = null)
    {
        var path = File(name);
        System.IO.File.WriteAllText(path, string.Concat(lines.Select(line => line + "\n")), new UTF8Encoding(false));
        if (lastWriteUtc is { } date)
            System.IO.File.SetLastWriteTimeUtc(path, date);
        return path;
    }

    public void Dispose()
    {
        foreach (var file in Directory.EnumerateFiles(Path))
            System.IO.File.SetAttributes(file, FileAttributes.Normal);
        Directory.Delete(Path, recursive: true);
    }
}

/// <summary>Builds lines in Serilog's compact JSON format (CLEF).</summary>
internal static class Clef
{
    public static readonly DateTimeOffset Noon = new(2026, 11, 8, 12, 0, 0, TimeSpan.Zero);

    /// <summary>One event: <paramref name="template"/> goes to <c>@mt</c>, the properties to the top level.</summary>
    public static string Line(
        DateTimeOffset at, string template, string? level = null, string? category = null, string? exception = null,
        string? rendered = null, params (string Name, object Value)[] properties)
    {
        var json = new Dictionary<string, object?> { ["@t"] = at.ToString("O", CultureInfo.InvariantCulture), ["@mt"] = template };
        if (rendered is not null)
            json["@m"] = rendered;
        if (level is not null)
            json["@l"] = level;
        if (exception is not null)
            json["@x"] = exception;
        if (category is not null)
            json["SourceContext"] = category;
        foreach (var (name, value) in properties)
            json[name] = value;
        return JsonSerializer.Serialize(json);
    }
}

/// <summary>A real ASP.NET Core host serving the logs pages on the test server, in French.</summary>
internal sealed class LogsHost : IAsyncDisposable
{
    private LogsHost(WebApplication app)
    {
        App = app;
        Client = app.GetTestClient();
    }

    public WebApplication App { get; }

    public HttpClient Client { get; }

    public static async Task<LogsHost> StartAsync(
        string directory, Action<LogsOptions>? configure = null, string pattern = "/logs", TimeProvider? time = null,
        string? contentRoot = null, Action<IServiceCollection>? before = null, Action<IServiceCollection>? after = null,
        Action<WebApplication>? beforeMap = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = contentRoot });
        builder.WebHost.UseTestServer();
        // The failures these tests provoke (a broken provider, a missing antiforgery token, an invalid option) are logged
        // on purpose; the tests read them through their own capture, the console of the test run stays clean.
        builder.Logging.ClearProviders();
        builder.Services.AddTestKeyRing();
        before?.Invoke(builder.Services);
        builder.Services.AddLyraLogs(options =>
        {
            options.Directory = directory;
            configure?.Invoke(options);
        });
        after?.Invoke(builder.Services);
        if (time is not null)
            builder.Services.AddSingleton(time);
        var app = builder.Build();
        // The test server does not carry the test's culture to the request: the pages are read in French.
        app.Use((context, next) =>
        {
            CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("fr-FR");
            return next(context);
        });
        beforeMap?.Invoke(app);
        app.MapLyraLogs(pattern);
        await app.StartAsync(TestContext.Current.CancellationToken);
        return new LogsHost(app);
    }

    public async Task<string> GetHtmlAsync(string url)
    {
        var response = await Client.GetAsync(url, TestContext.Current.CancellationToken);
        Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
        // Decoded: the renderer may encode accented letters and apostrophes, the assertions read the text.
        return System.Net.WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    /// <summary>Reads the rules page and posts <paramref name="fields"/> with its antiforgery cookie and token.</summary>
    public async Task<HttpResponseMessage> PostWithTokenAsync(string url, params (string Name, string Value)[] fields)
    {
        var ct = TestContext.Current.CancellationToken;
        var page = await Client.GetAsync("/logs/rules", ct);
        var html = await page.Content.ReadAsStringAsync(ct);
        var cookie = page.Headers.GetValues("Set-Cookie").First().Split(';')[0];
        var token = Regex.Match(html, "name=\"__RequestVerificationToken\" value=\"([^\"]+)\"").Groups[1].Value;
        Assert.NotEmpty(token);
        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new FormUrlEncodedContent(fields.Select(field => KeyValuePair.Create(field.Name, field.Value))
                .Append(KeyValuePair.Create("__RequestVerificationToken", token))),
        };
        request.Headers.Add("Cookie", cookie);
        return await Client.SendAsync(request, ct);
    }

    public async Task<HttpResponseMessage> PostWithoutTokenAsync(string url, params (string Name, string Value)[] fields) =>
        await Client.PostAsync(url, new FormUrlEncodedContent(fields.Select(field => KeyValuePair.Create(field.Name, field.Value))),
            TestContext.Current.CancellationToken);

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await App.DisposeAsync();
    }
}

/// <summary>A clock the test sets.</summary>
internal sealed class FixedTime(DateTimeOffset now) : TimeProvider
{
    public override DateTimeOffset GetUtcNow() => now;
}

/// <summary>Keeps every log event the host writes at warning level or above: to prove a request logs none, or that an
/// expected refusal was logged without reaching the console.</summary>
internal sealed class WarningCapture : ILoggerProvider
{
    private readonly ConcurrentQueue<string> _events = new();
    private readonly ConcurrentQueue<Exception> _causes = new();

    public IReadOnlyCollection<string> Events => _events;

    /// <summary>The exceptions carried by those events.</summary>
    public IReadOnlyCollection<Exception> Causes => _causes;

    /// <summary>The events, then the exceptions they carried with their stack traces; empty when there is none.</summary>
    public string Describe() => _events.IsEmpty
        ? ""
        : string.Join(Environment.NewLine, _events.Prepend("\nThe host logged:").Concat(_causes.Select(cause => cause.ToString())));

    public ILogger CreateLogger(string categoryName) => new Logger(categoryName, _events, _causes);

    public void Dispose()
    {
    }

    private sealed class Logger(string category, ConcurrentQueue<string> events, ConcurrentQueue<Exception> causes) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel))
                return;
            events.Enqueue($"{logLevel} {category}[{eventId.Id}] {formatter(state, exception)}");
            if (exception is not null)
                causes.Enqueue(exception);
        }
    }
}
