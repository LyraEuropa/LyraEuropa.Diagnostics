// SPDX-License-Identifier: EUPL-1.2
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using LyraEuropa.Diagnostics.Api;
using LyraEuropa.Diagnostics.Logs;

namespace LyraEuropa.Diagnostics.Tests;

/// <summary>
/// The JSON format of the logs and of the figures, held by <c>log-format.json</c>: calls and the answers they get. The
/// readers of the format test themselves on the same file, so neither side can change it alone. Each call is made again
/// here over real HTTP and in the process, and must get the answer of the file.
/// </summary>
public sealed class LogFormatTests : IDisposable
{
    /// <summary>The SHA-256 of the file, the same on the side of the readers (the UI library that shows it). A new value here means
    /// that the format changed: the other side then takes the same file.</summary>
    private const string FormatHash = "e0c764bc44d4d3bd86271fdd9107cfcee14afbfaa876551d3f3cdbec40f5fd66";

    private static readonly string[] Volatile = ["version", "readAt", "lastModified", "windowStart", "since", "at", "token"];

    private readonly TempLogFolder _folder = new("zz-format-");

    public void Dispose() => _folder.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string FormatFile => Path.Combine(AppContext.BaseDirectory, "log-format.json");

    /// <summary>A call and its answer: the method, the address under the API and the body on one line.</summary>
    private sealed record Exchange(string Request, bool Antiforgery, int Status, string? ContentType, string Body);

    [Fact]
    public void TheFormat_IsTheOneItsReadersKnow()
    {
        var text = File.ReadAllText(FormatFile).ReplaceLineEndings("\n");

        Assert.Equal(FormatHash, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text))));
    }

    [Theory]
    [InlineData("everything", true)]
    [InlineData("ownRules", true)]
    [InlineData("anonymous", false)]
    [InlineData("performance", true)]
    public async Task OverHttp_EachCallGetsTheAnswerOfTheFormat(string scenario, bool signedIn)
    {
        await using var host = await StartAsync(ownRules: scenario == "ownRules");
        if (signedIn)
            await host.SignInAsync();

        string? token = null;
        await ReplayAsync(scenario, host.Client, "/api/", async (exchange, request) =>
        {
            if (exchange.Antiforgery)
                request.Headers.Add("RequestVerificationToken", token);
            var response = await host.Client.SendAsync(request, Ct);
            if (exchange.Request == "GET antiforgery" && response.IsSuccessStatusCode)
                token = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct)).RootElement.GetProperty("token").GetString();
            return response;
        });
    }

    [Theory]
    [InlineData("everything")]
    [InlineData("ownRules")]
    [InlineData("inProcess")]
    [InlineData("performance")]
    public async Task InTheProcess_EachCallGetsTheAnswerOfTheFormat(string scenario)
    {
        await using var host = await StartAsync(ownRules: scenario == "ownRules");
        using var client = LyraInProcessApi.CreateClient(host.Services, options => Offer(options, scenario == "ownRules"));

        await ReplayAsync(scenario, client, "", async (exchange, request) =>
            // The process has no token to give, whatever the scenario of the network says; "inProcess" holds that answer.
            exchange.Request == "GET antiforgery" && scenario != "inProcess"
                ? null
                : await client.SendAsync(request, Ct));
    }

    private static void Offer(LyraLogsApiOptions options, bool ownRules)
    {
        options.Purge = options.Download = !ownRules;
        options.RetentionDays = ownRules ? null : 21;
    }

    private async Task<ApiHost> StartAsync(bool ownRules)
    {
        var logs = Directory.CreateDirectory(_folder.File("logs")).FullName;
        // The log file is the one the format has downloaded.
        await File.WriteAllTextAsync(Path.Combine(logs, "shop-20260131.clef"),
            Exchanges("everything").Single(exchange => exchange is { Status: 200 } && exchange.Request.StartsWith("GET download", StringComparison.Ordinal)).Body, Ct);
        var old = Path.Combine(logs, "shop-20250101.clef");
        await File.WriteAllTextAsync(old, """{"@t":"2025-01-01T09:00:00Z","@l":"Debug","@mt":"Old line","SourceContext":"Shop.Host"}""" + "\n", Ct);
        File.SetLastWriteTimeUtc(old, new DateTime(2025, 1, 1, 9, 0, 0, DateTimeKind.Utc));
        var host = await ApiHost.StartAsync(logs,
            api: options => Offer(options, ownRules),
            configure: builder =>
            {
                if (ownRules)
                    builder.Services.AddSingleton<ILogRuleStore>(new MemoryRuleStore());
                // The calls of the test itself are not measured.
                builder.Services.Configure<PerformanceOptions>(options => options.RouteFilter = route => route.StartsWith("/orders", StringComparison.Ordinal));
            },
            logs: options => options.FilePattern = "*.clef");
        var recorder = host.Services.GetRequiredService<RequestPerformanceRecorder>();
        recorder.Record("orders/{id}", "GET", 200, 12.5);
        recorder.Record("orders/{id}", "GET", 500, 480);
        recorder.RecordOperation("Import file", TimeSpan.FromMilliseconds(1250), succeeded: false);
        return host;
    }

    private static Exchange[] Exchanges(string scenario) =>
        JsonDocument.Parse(File.ReadAllText(FormatFile)).RootElement.GetProperty(scenario).Deserialize<Exchange[]>(JsonSerializerOptions.Web)!;

    private static async Task ReplayAsync(
        string scenario, HttpClient client, string root, Func<Exchange, HttpRequestMessage, Task<HttpResponseMessage?>> send)
    {
        Assert.NotNull(client.BaseAddress);
        foreach (var exchange in Exchanges(scenario))
        {
            var parts = exchange.Request.Split(' ', 3);
            var address = root + (scenario == "performance" ? "" : "logs/") + parts[1];
            using var request = new HttpRequestMessage(new HttpMethod(parts[0]), address);
            if (parts.Length == 3)
                request.Content = new StringContent(parts[2], Encoding.UTF8, "application/json");

            using var response = await send(exchange, request);
            if (response is null)
                continue;
            var body = await response.Content.ReadAsStringAsync(Ct);
            Assert.True((HttpStatusCode)exchange.Status == response.StatusCode, $"{exchange.Request}: {(int)response.StatusCode} {body}");
            var type = exchange.ContentType is "application/octet-stream" ? response.Content.Headers.ContentType?.MediaType : response.Content.Headers.ContentType?.ToString();
            Assert.Equal((exchange.Request, exchange.ContentType?.Split(';')[0]), (exchange.Request, type?.Split(';')[0]));
            Assert.True(Comparable(exchange.Body) == Comparable(body), $"{exchange.Request}: {body}");
        }
    }

    /// <summary>The answer without what changes at each run: the revision, the instants of the reading and the token. The
    /// address of a problem's definition, which only the network answer names, is not part of the format.</summary>
    private static string Comparable(string body)
    {
        if (body.Length == 0 || body[0] is not ('{' or '[') || body.StartsWith("{\"@t\"", StringComparison.Ordinal))
            return body;
        var json = JsonNode.Parse(body)!;
        Settle(json);
        return json.ToJsonString();
    }

    private static void Settle(JsonNode? node)
    {
        if (node is JsonArray list)
        {
            foreach (var item in list)
                Settle(item);
        }
        else if (node is JsonObject json)
        {
            json.Remove("type");
            foreach (var (name, value) in json.ToList())
            {
                if (Volatile.Contains(name) && value is not null)
                    json[name] = "*";
                else
                    Settle(value);
            }
        }
    }

    /// <summary>A store of the host's own, which only adds, switches and deletes.</summary>
    private sealed class MemoryRuleStore : ILogRuleStore
    {
        private readonly List<LogRule> _rules = [];

        public Task<LogRuleSet> LoadAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new LogRuleSet([.. _rules], null));

        public Task<LogRuleUpdate> AddAsync(string pattern, string? category, CancellationToken cancellationToken = default)
        {
            _rules.Add(new LogRule(_rules.Count + 1, pattern, category, Enabled: true));
            return Task.FromResult(LogRuleUpdate.Saved);
        }

        // The format has no call that needs these two: they say so rather than pretend.
        public Task<LogRuleUpdate> SetEnabledAsync(int id, bool enabled, CancellationToken cancellationToken = default) =>
            Task.FromResult(LogRuleUpdate.NotFound);

        public Task<LogRuleUpdate> DeleteAsync(int id, CancellationToken cancellationToken = default) =>
            Task.FromResult(LogRuleUpdate.NotFound);
    }
}
