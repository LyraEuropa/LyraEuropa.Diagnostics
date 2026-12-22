// SPDX-License-Identifier: EUPL-1.2
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace LyraEuropa.Diagnostics.Tests;

/// <summary>
/// What the logs JSON API may change and who may call it, over real HTTP: authorization, the rules, the purge (only
/// ever on a temporary <c>zz-</c> folder), the change signal, what the host turns off and the mapping guards.
/// </summary>
public sealed class LogsApiChangeTests : IDisposable
{
    private readonly TempLogFolder _folder = new("zz-api-");

    public void Dispose() => _folder.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly (string Method, string Url)[] Routes =
    [
        ("GET", "/api/logs/capabilities"), ("GET", "/api/logs/version"), ("GET", "/api/logs/files"), ("GET", "/api/logs/entries"),
        ("GET", "/api/logs/download?file=app-old.json"), ("GET", "/api/logs/rules"), ("GET", "/api/logs/purge?days=1"),
        ("GET", "/api/logs/antiforgery"), ("POST", "/api/logs/rules"), ("PUT", "/api/logs/rules/1"), ("PUT", "/api/logs/rules/1/enabled"),
        ("DELETE", "/api/logs/rules/1"),
        ("POST", "/api/logs/purge"), ("GET", "/api/performance"), ("GET", "/api/performance/capabilities"),
        ("GET", "/api/performance/version"),
    ];

    private void WriteFiles()
    {
        _folder.Write("app-old.json", [Clef.Line(Clef.Noon, "Old noise", "Information", "Shop.Jobs")], DateTime.UtcNow.AddDays(-10));
        _folder.Write("app-new.json", [
            Clef.Line(Clef.Noon.AddDays(1), "Recent noise", "Information", "Shop.Web"),
            Clef.Line(Clef.Noon.AddDays(1).AddSeconds(1), "Recent order", "Information", "Shop.Orders"),
        ]);
    }

    private async Task<ApiHost> StartAsync(Action<LyraLogsApiOptions>? api = null, Action<WebApplicationBuilder>? configure = null)
    {
        var host = await ApiHost.StartAsync(_folder.Path, api, configure);
        await host.SignInAsync();
        return host;
    }

    private List<string> FolderFiles() => Directory.EnumerateFiles(_folder.Path).Select(Path.GetFileName).Order().ToList()!;

    [Fact]
    public async Task EveryRoute_RefusesAnAnonymousCallerWith401_AndAnotherRoleWith403_AndChangesNothing()
    {
        WriteFiles();
        await using var host = await ApiHost.StartAsync(_folder.Path);

        async Task AllAnswer(HttpStatusCode expected)
        {
            foreach (var (method, url) in Routes)
            {
                using var request = new HttpRequestMessage(new HttpMethod(method), url)
                {
                    Content = method is "POST" or "PUT"
                        ? new StringContent("""{"pattern":"x","enabled":false,"days":1,"confirmed":true}""", Encoding.UTF8, "application/json")
                        : null,
                };
                var response = await host.Client.SendAsync(request, Ct);
                Assert.True(response.StatusCode == expected, $"{method} {url}: {(int)response.StatusCode}");
                Assert.DoesNotContain("noise", await response.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
            }
        }

        await AllAnswer(HttpStatusCode.Unauthorized);
        await host.SignInAsync("User");
        await AllAnswer(HttpStatusCode.Forbidden);

        Assert.Equal(["app-new.json", "app-old.json"], FolderFiles());
    }

    [Fact]
    public async Task TheCapabilities_SayWhatIsOffered_AndTheConfiguredRetention()
    {
        WriteFiles();
        await using var host = await StartAsync(configure: builder => builder.Logging.AddLyraFileLogging(options =>
        {
            options.Directory = _folder.Path;
            options.MinLevel = LogLevel.None;
            options.RetentionDays = 7;
        }));

        var capabilities = await host.GetAsync("/api/logs/capabilities");
        var preview = await host.GetAsync("/api/logs/purge");

        foreach (var offered in new[] { "rules", "purge", "download", "changes" })
            Assert.True(capabilities.GetProperty(offered).GetBoolean(), offered);
        Assert.Equal("""["journal","excluded"]""", capabilities.GetProperty("tabs").GetRawText());
        Assert.Equal("""["Verbose","Debug","Information","Warning","Error","Fatal"]""", capabilities.GetProperty("levels").GetRawText());
        Assert.Equal("""["timestamp","level","category","message","correlationId"]""", capabilities.GetProperty("sortFields").GetRawText());
        var filters = capabilities.GetProperty("filters").EnumerateArray().ToDictionary(
            filter => filter.GetProperty("field").GetString()!, filter => filter.GetProperty("operators").GetRawText());
        Assert.Equal(["timestamp", "level", "category", "message", "correlationId", "exception"], filters.Keys);
        Assert.Equal("""["equals","notEquals","greaterThan","greaterThanOrEqual","lessThan","lessThanOrEqual"]""", filters["timestamp"]);
        Assert.Equal("""["contains","doesNotContain","equals","notEquals","startsWith","endsWith","isNull","isNotNull","isEmpty","isNotEmpty","in","notIn"]""", filters["message"]);
        Assert.Equal(50, capabilities.GetProperty("pageSize").GetInt32());
        Assert.Equal(200, capabilities.GetProperty("maxPageSize").GetInt32());
        Assert.Equal(200, capabilities.GetProperty("maxTextLength").GetInt32());
        Assert.Equal(1000, capabilities.GetProperty("maxRuleLength").GetInt32());
        Assert.Equal(7, capabilities.GetProperty("retentionDays").GetInt32());
        Assert.Equal(5, capabilities.GetProperty("followSeconds").GetInt32());
        Assert.EndsWith("/*.json", capabilities.GetProperty("source").GetString(), StringComparison.Ordinal);
        Assert.Equal(7, preview.GetProperty("days").GetInt32());
        Assert.Equal(1, preview.GetProperty("fileCount").GetInt32());
        Assert.Equal(new FileInfo(_folder.File("app-old.json")).Length, preview.GetProperty("bytes").GetInt64());
        Assert.Empty(host.Warnings.Events);
    }

    [Fact]
    public async Task ARule_IsPreviewedAddedDisabledAndDeleted_AndTheExcludedTabFollows()
    {
        WriteFiles();
        await using var host = await StartAsync();
        var start = (await host.GetAsync("/api/logs/version")).GetProperty("version").GetString();

        var preview = await host.GetAsync("/api/logs/rules?pattern=NOISE");
        Assert.Equal("""{"rules":[],"error":null,"truncated":false,"previewCount":2}""", preview.GetRawText());
        Assert.Equal(1, (await host.GetAsync("/api/logs/rules?pattern=noise&category=Shop.Web")).GetProperty("previewCount").GetInt32());

        var added = await host.SendAsync(HttpMethod.Post, "/api/logs/rules", new { pattern = " noise ", category = "" });
        Assert.Equal(HttpStatusCode.Created, added.StatusCode);
        var rules = await host.GetAsync("/api/logs/rules");
        Assert.Equal("""[{"id":1,"pattern":"noise","category":null,"categoryMatch":"exact","enabled":true,"matchCount":2}]""",
            rules.GetProperty("rules").GetRawText());
        Assert.Equal(JsonValueKind.Null, rules.GetProperty("previewCount").ValueKind);
        Assert.NotEqual(start, (await host.GetAsync("/api/logs/version")).GetProperty("version").GetString());

        var excluded = await host.GetAsync("/api/logs/entries?tab=excluded");
        Assert.Equal("excluded", excluded.GetProperty("tab").GetString());
        Assert.Equal(1, excluded.GetProperty("journalCount").GetInt32());
        Assert.Equal(2, excluded.GetProperty("excludedCount").GetInt32());
        Assert.Equal(2, excluded.GetProperty("totalCount").GetInt32());
        Assert.Equal("""{"id":1,"pattern":"noise","category":null,"categoryMatch":"exact"}""", excluded.GetProperty("entries")[0].GetProperty("excludedBy").GetRawText());

        var disabled = await host.SendAsync(HttpMethod.Put, "/api/logs/rules/1/enabled", new { enabled = false });
        Assert.Equal(HttpStatusCode.NoContent, disabled.StatusCode);
        var after = await host.GetAsync("/api/logs/entries");
        Assert.Equal(3, after.GetProperty("journalCount").GetInt32());
        Assert.Equal(1, after.GetProperty("ruleCount").GetInt32());

        Assert.Equal(HttpStatusCode.NoContent, (await host.SendAsync(HttpMethod.Delete, "/api/logs/rules/1")).StatusCode);
        Assert.Empty((await host.GetAsync("/api/logs/rules")).GetProperty("rules").EnumerateArray());
        await host.AssertRefusalAsync(await host.SendAsync(HttpMethod.Delete, "/api/logs/rules/1"), HttpStatusCode.NotFound, "rule", "delete twice");
        await host.AssertRefusalAsync(await host.SendAsync(HttpMethod.Put, "/api/logs/rules/9/enabled", new { enabled = true }),
            HttpStatusCode.NotFound, "rule", "unknown rule");
    }

    [Fact]
    public async Task AWrite_WithoutTheAntiforgeryToken_ChangesNothing()
    {
        WriteFiles();
        await using var host = await StartAsync();
        // The cookie alone, as a forged cross-site post would carry it.
        await host.GetAsync("/api/logs/antiforgery");

        foreach (var (method, url) in Routes.Where(route => route.Method != "GET"))
        {
            using var request = new HttpRequestMessage(new HttpMethod(method), url)
            {
                Content = new StringContent("""{"pattern":"x","enabled":false,"days":1,"confirmed":true}""", Encoding.UTF8, "application/json"),
            };
            await host.AssertRefusalAsync(await host.Client.SendAsync(request, Ct), HttpStatusCode.BadRequest, "antiforgery", $"{method} {url}");
        }

        Assert.Equal(["app-new.json", "app-old.json"], FolderFiles());
    }

    [Fact]
    public async Task AWrongBody_IsRefused()
    {
        WriteFiles();
        await using var host = await StartAsync();
        async Task Refused(HttpMethod method, string url, HttpContent? content, string code, HttpStatusCode status = HttpStatusCode.BadRequest) =>
            await host.AssertRefusalAsync(await host.SendAsync(method, url, content: content), status, code, $"{method} {url}");
        static StringContent Json(string text) => new(text, Encoding.UTF8, "application/json");

        await Refused(HttpMethod.Post, "/api/logs/rules", new StringContent("pattern=x"), "body", HttpStatusCode.UnsupportedMediaType);
        await Refused(HttpMethod.Post, "/api/logs/rules", Json("{"), "body");
        await Refused(HttpMethod.Post, "/api/logs/rules", Json("null"), "body");
        await Refused(HttpMethod.Post, "/api/logs/rules", Json("""{"pattern":"  "}"""), "pattern");
        await Refused(HttpMethod.Post, "/api/logs/rules", Json($$"""{"pattern":"{{new string('a', 1001)}}"}"""), "pattern");
        await Refused(HttpMethod.Post, "/api/logs/rules", Json($$"""{"pattern":"a","category":"{{new string('a', 1001)}}"}"""), "pattern");
        await Refused(HttpMethod.Put, "/api/logs/rules/1/enabled", Json("{}"), "enabled");
        await host.AssertRefusedAsync(HttpStatusCode.BadRequest, "parameter", "/api/logs/rules?pattern=" + new string('a', 1001));

        Assert.Equal(["app-new.json", "app-old.json"], FolderFiles());
    }

    [Fact]
    public async Task AnUnreadableRulesFile_IsReported_AndNeverOverwritten()
    {
        WriteFiles();
        _folder.Write("lyra-log-rules.json", ["not json"]);
        await using var host = await StartAsync();

        var rules = await host.GetAsync("/api/logs/rules");
        var page = await host.GetAsync("/api/logs/entries");
        var added = await host.SendAsync(HttpMethod.Post, "/api/logs/rules", new { pattern = "noise" });

        Assert.NotNull(rules.GetProperty("error").GetString());
        Assert.NotNull(page.GetProperty("rulesError").GetString());
        await host.AssertRefusalAsync(added, HttpStatusCode.Conflict, "rules", "add");
        Assert.Equal("not json\n", await File.ReadAllTextAsync(_folder.File("lyra-log-rules.json"), Ct));
    }

    [Fact]
    public async Task APurge_IsPreviewed_ThenConfirmed_WithTheConfiguredRetention()
    {
        WriteFiles();
        _folder.Write("lyra-log-rules.json", ["""{"nextId":1,"rules":[]}"""], DateTime.UtcNow.AddDays(-30));
        await using var host = await StartAsync(api => api.RetentionDays = 5);
        var start = (await host.GetAsync("/api/logs/version")).GetProperty("version").GetString();

        Assert.Equal(0, (await host.GetAsync("/api/logs/purge?days=30")).GetProperty("fileCount").GetInt32());
        foreach (var (body, code) in new (object, string)[]
        {
            (new { days = 5 }, "confirm"), (new { confirmed = false }, "confirm"), (new { days = 0, confirmed = true }, "days"),
            (new { days = 36501, confirmed = true }, "days"),
        })
            await host.AssertRefusalAsync(await host.SendAsync(HttpMethod.Post, "/api/logs/purge", body), HttpStatusCode.BadRequest, code, code);
        await host.AssertRefusedAsync(HttpStatusCode.BadRequest, "parameter", "/api/logs/purge?days=0");
        Assert.Equal(["app-new.json", "app-old.json", "lyra-log-rules.json"], FolderFiles());

        var purged = await host.SendAsync(HttpMethod.Post, "/api/logs/purge", new { confirmed = true });

        Assert.Equal(HttpStatusCode.OK, purged.StatusCode);
        Assert.Equal("""{"days":5,"deleted":1,"failed":0}""", await purged.Content.ReadAsStringAsync(Ct));
        Assert.Equal(["app-new.json", "lyra-log-rules.json"], FolderFiles());
        Assert.NotEqual(start, (await host.GetAsync("/api/logs/version")).GetProperty("version").GetString());
    }

    [Fact]
    public async Task WithoutAConfiguredRetention_TheDaysMustBeNamed()
    {
        WriteFiles();
        await using var host = await StartAsync();

        await host.AssertRefusedAsync(HttpStatusCode.BadRequest, "days", "/api/logs/purge");
        await host.AssertRefusalAsync(await host.SendAsync(HttpMethod.Post, "/api/logs/purge", new { confirmed = true }),
            HttpStatusCode.BadRequest, "days", "purge");
        Assert.Equal(JsonValueKind.Null, (await host.GetAsync("/api/logs/capabilities")).GetProperty("retentionDays").ValueKind);
        Assert.Equal(["app-new.json", "app-old.json"], FolderFiles());
    }

    [Fact]
    public async Task TheVersion_StaysUntilALogFileChanges()
    {
        WriteFiles();
        await using var host = await StartAsync();
        async Task<string> Version() => (await host.GetAsync("/api/logs/version")).GetProperty("version").GetString()!;
        var first = (await host.GetAsync("/api/logs/entries")).GetProperty("version").GetString()!;

        Assert.Equal(first, await Version());
        await File.AppendAllTextAsync(_folder.File("app-new.json"), Clef.Line(Clef.Noon.AddDays(2), "More") + "\n", Ct);

        var current = first;
        for (var attempt = 0; current == first && attempt < 150; attempt++)
        {
            await Task.Delay(100, Ct);
            current = await Version();
        }
        Assert.NotEqual(first, current);
    }

    [Fact]
    public async Task WhatTheHostTurnsOff_HasNoRoute_AndTheCapabilitiesSaySo()
    {
        WriteFiles();
        await using var host = await StartAsync(
            api => api.Download = false,
            builder => builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["LyraLogs:Api:Rules"] = "false",
                ["LyraLogs:Api:Purge"] = "false",
                // Code has the last word over the configuration.
                ["LyraLogs:Api:Download"] = "true",
            }));

        var capabilities = await host.GetAsync("/api/logs/capabilities");

        foreach (var offered in new[] { "rules", "purge", "download" })
            Assert.False(capabilities.GetProperty(offered).GetBoolean(), offered);
        foreach (var url in new[] { "/api/logs/rules", "/api/logs/purge", "/api/logs/antiforgery", "/api/logs/download?file=app-new.json" })
            Assert.Equal(HttpStatusCode.NotFound, (await host.Client.GetAsync(url, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await host.Client.PostAsync("/api/logs/purge", content: null, Ct)).StatusCode);
        Assert.Equal(3, (await host.GetAsync("/api/logs/entries")).GetProperty("totalCount").GetInt32());
    }

    [Fact]
    public async Task Mapping_RequiresAPolicy_TheServices_AndUsableLimits()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        await using var bare = builder.Build();

        Assert.Throws<InvalidOperationException>(() => bare.MapLyraLogsApi("Admin"));
        Assert.Throws<InvalidOperationException>(() => bare.MapLyraPerformanceApi("Admin"));

        var other = WebApplication.CreateBuilder();
        other.Logging.ClearProviders();
        other.Services.AddLyraLogs(options => options.Directory = _folder.Path);
        other.Services.AddLyraPerformance();
        await using var app = other.Build();

        Assert.Throws<ArgumentException>(() => app.MapLyraLogsApi(" "));
        Assert.Throws<ArgumentException>(() => app.MapLyraPerformanceApi(""));
        foreach (var limit in new Action<LyraLogsApiOptions>[]
        {
            api => api.MaxPageSize = 0, api => api.MaxPageSize = 1001, api => api.MaxPeriodDays = 0,
            api => api.MaxPeriodDays = 36501, api => api.RetentionDays = 0, api => api.RetentionDays = 36501,
        })
            Assert.Throws<ArgumentOutOfRangeException>(() => app.MapLyraLogsApi("Admin", configure: limit));
        Assert.NotNull(app.Services.GetRequiredService<IOptions<LogsOptions>>().Value.Directory);
    }
}
