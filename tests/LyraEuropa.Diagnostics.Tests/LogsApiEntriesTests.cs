// SPDX-License-Identifier: EUPL-1.2
using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace LyraEuropa.Diagnostics.Tests;

/// <summary>
/// The reading side of the logs JSON API over real HTTP and real files: the shapes, the filters, the sorting, the
/// paging, the stable key, the refusals and the download.
/// </summary>
public sealed class LogsApiEntriesTests : IDisposable
{
    private const string Entries = "/api/logs/entries";
    private static readonly char Separator = (char)0x1F;
    private readonly TempLogFolder _folder = new("zz-api-");

    public void Dispose() => _folder.Dispose();

    private void WriteJournal()
    {
        _folder.Write("app-20261107.json", [
            Clef.Line(Clef.Noon.AddDays(-1), "Yesterday {Thing}", "Debug", "Shop.Jobs", properties: [("Thing", "started")]),
        ], Clef.Noon.AddDays(-1).UtcDateTime);
        _folder.Write("app-20261108.json", [
            Clef.Line(Clef.Noon, "Slow request", "Warning", "Shop.Web"),
            Clef.Line(Clef.Noon.AddMinutes(1), "Order {OrderId} failed", "Error", "Shop.Orders", "System.InvalidOperationException: boom",
                properties: [("OrderId", 7), ("RequestId", "0HN8K:4"), ("RequestPath", "/api/orders"), ("RequestMethod", "POST")]),
            "this line is not JSON",
            Clef.Line(Clef.Noon.AddMinutes(2), "Apple clicked"),
        ], Clef.Noon.UtcDateTime);
    }

    private async Task<ApiHost> StartAsync(Action<LyraLogsApiOptions>? api = null, Action<LogsOptions>? logs = null)
    {
        var host = await ApiHost.StartAsync(_folder.Path, api, logs: logs);
        await host.SignInAsync();
        return host;
    }

    private static List<string> Messages(JsonElement page) =>
        page.GetProperty("entries").EnumerateArray().Select(entry => entry.GetProperty("message").GetString()!).ToList();

    private static string Query(params (string Name, string Value)[] pairs) =>
        Entries + "?" + string.Join('&', pairs.Select(pair => $"{pair.Name}={Uri.EscapeDataString(pair.Value)}"));

    private static List<string> Names(JsonElement element) => element.EnumerateObject().Select(property => property.Name).ToList();

    [Fact]
    public async Task APage_HasTheDocumentedShape_InCamelCase_WithLevelsAsNames()
    {
        WriteJournal();
        await using var host = await StartAsync();

        var page = await host.GetAsync(Entries);

        Assert.Equal(
            ["tab", "entries", "journalCount", "excludedCount", "totalCount", "page", "pageSize", "pageCount", "files", "ruleCount",
                "truncated", "rulesError", "issues", "from", "to", "followSeconds", "version", "readAt"],
            Names(page));
        Assert.Equal("journal", page.GetProperty("tab").GetString());
        Assert.Equal(["Apple clicked", "Order 7 failed", "Slow request", "Yesterday started"], Messages(page));
        Assert.Equal(4, page.GetProperty("journalCount").GetInt32());
        Assert.Equal(0, page.GetProperty("excludedCount").GetInt32());
        Assert.Equal(4, page.GetProperty("totalCount").GetInt32());
        Assert.Equal(50, page.GetProperty("pageSize").GetInt32());
        Assert.Equal(1, page.GetProperty("pageCount").GetInt32());
        Assert.Equal(["app-20261108.json", "app-20261107.json"], page.GetProperty("files").EnumerateArray().Select(file => file.GetString()!));
        Assert.False(page.GetProperty("truncated").GetBoolean());
        var issue = Assert.Single(page.GetProperty("issues").EnumerateArray());
        Assert.Equal("""{"file":"app-20261108.json","failed":false,"unreadableCount":1,"lines":[3]}""", issue.GetRawText());

        var failed = page.GetProperty("entries")[1];
        Assert.Equal(
            ["timestamp", "level", "message", "template", "category", "exception", "correlationId", "request", "properties", "file",
                "line", "sequence", "excludedBy"],
            Names(failed));
        Assert.Equal("Error", failed.GetProperty("level").GetString());
        Assert.Equal(Clef.Noon.AddMinutes(1), failed.GetProperty("timestamp").GetDateTimeOffset());
        Assert.Equal("Order {OrderId} failed", failed.GetProperty("template").GetString());
        Assert.Equal("Shop.Orders", failed.GetProperty("category").GetString());
        Assert.Equal("System.InvalidOperationException: boom", failed.GetProperty("exception").GetString());
        Assert.Equal("0HN8K:4", failed.GetProperty("correlationId").GetString());
        Assert.Equal("POST /api/orders", failed.GetProperty("request").GetString());
        Assert.Contains("""{"name":"OrderId","value":"7"}""", failed.GetProperty("properties").GetRawText(), StringComparison.Ordinal);
        Assert.Equal("app-20261108.json", failed.GetProperty("file").GetString());
        Assert.Equal(2, failed.GetProperty("line").GetInt32());
        Assert.Equal(JsonValueKind.Null, failed.GetProperty("excludedBy").ValueKind);
        Assert.Empty(host.Warnings.Events);
    }

    [Fact]
    public async Task TheKeyOfAnEntry_IsKept_WhenTheFileGrows_AndWhenItIsReadFromItsEnd()
    {
        var lines = Enumerable.Range(0, 150).Select(index => Clef.Line(Clef.Noon.AddSeconds(index), $"Event {index:000}")).ToList();
        _folder.Write("app.json", lines);
        _folder.Write("plain.log", ["2026-11-08 12:00:00 Warning Disk: first", "  detail", "2026-11-08 12:00:01 second"]);

        static Dictionary<string, (string, long)> Keys(JsonElement page) => page.GetProperty("entries").EnumerateArray().ToDictionary(
            entry => entry.GetProperty("message").GetString()!,
            entry => (entry.GetProperty("file").GetString()!, entry.GetProperty("sequence").GetInt64()));

        await using var host = await StartAsync(logs: options => options.FilePattern = "*.json;*.log");
        var before = Keys(await host.GetAsync(Entries + "?pageSize=200&sortBy=timestamp&descending=false"));
        Assert.Equal(("app.json", 0L), before["Event 000"]);
        Assert.Equal(("app.json", (long)lines[0].Length + 1), before["Event 001"]);
        Assert.Equal(("plain.log", 0L), before["first\n  detail"]);
        Assert.Equal(before.Count, before.Values.Distinct().Count());

        File.AppendAllText(_folder.File("app.json"), Clef.Line(Clef.Noon.AddHours(1), "Event new") + "\n");
        var after = Keys(await host.GetAsync(Entries + "?pageSize=200"));
        Assert.Equal(before["Event 149"], after["Event 149"]);

        await using var capped = await StartAsync(logs: options => options.MaxBytesRead = LogsOptions.MinMaxBytesRead);
        var page = await capped.GetAsync(Entries + "?file=app.json&pageSize=200");
        Assert.True(page.GetProperty("truncated").GetBoolean());
        Assert.Equal(before["Event 149"], Keys(page)["Event 149"]);
        Assert.Equal(JsonValueKind.Null, page.GetProperty("entries")[0].GetProperty("line").ValueKind);
    }

    [Fact]
    public async Task TheFilters_NarrowTheEntries_AndTheCounts()
    {
        WriteJournal();
        await using var host = await StartAsync();

        async Task<List<string>> Found(params (string, string)[] pairs)
        {
            var page = await host.GetAsync(Query(pairs));
            Assert.Equal(page.GetProperty("totalCount").GetInt32(), page.GetProperty("journalCount").GetInt32());
            return Messages(page);
        }

        Assert.Equal(["Slow request"], await Found(("level", "warning")));
        Assert.Equal(["Apple clicked", "Order 7 failed", "Slow request"], await Found(("minLevel", "Information")));
        Assert.Empty(await Found(("level", "Warning"), ("minLevel", "Error")));
        Assert.Equal(["Yesterday started"], await Found(("file", "app-20261107.json")));
        Assert.Equal(["Order 7 failed", "Slow request"], await Found(("from", "2026-11-08T12:00:00Z"), ("to", "2026-11-08T12:01:00+00:00")));
        Assert.Equal(["Yesterday started"], await Found(("to", "2026-11-08")));
        Assert.Equal(["Order 7 failed"], await Found(("text", "BOOM")));
        Assert.Equal(["Order 7 failed"], await Found(("category", "orders")));
        Assert.Equal(["Order 7 failed"], await Found(("correlationId", "0hn8k:4")));
        Assert.Empty(await Found(("correlationId", "0HN8K")));
    }

    [Fact]
    public async Task TheColumnFilters_HoldTogether()
    {
        WriteJournal();
        await using var host = await StartAsync();

        async Task<List<string>> Found(string field, string op, string? value = null, params (string, string)[] more)
        {
            var pairs = new List<(string, string)> { ("filters[0].field", field), ("Filters[0].Operator", op) };
            if (value is not null)
                pairs.Add(("filters[0].value", value));
            pairs.AddRange(more);
            return Messages(await host.GetAsync(Query([.. pairs])));
        }

        Assert.Equal(["Apple clicked", "Slow request"], await Found("level", "in", $"Warning{Separator}information"));
        Assert.Equal(["Order 7 failed", "Yesterday started"], await Found("level", "notIn", $"Warning{Separator}Information"));
        Assert.Equal(["Order 7 failed"], await Found("level", "greaterThan", "Warning"));
        Assert.Equal(["Slow request", "Yesterday started"], await Found("level", "lessThanOrEqual", "Warning",
            ("filters[1].field", "level"), ("filters[1].operator", "notEquals"), ("filters[1].value", "Information")));
        Assert.Equal(["Order 7 failed"], await Found("level", "equals", "error"));
        Assert.Equal(["Apple clicked"], await Found("level", "greaterThanOrEqual", "Information",
            ("filters[0].secondOperator", "lessThan"), ("filters[0].secondValue", "Warning")));
        Assert.Equal(["Order 7 failed", "Slow request"], await Found("message", "contains", "FAILED",
            ("filters[0].secondOperator", "startsWith"), ("filters[0].secondValue", "slow"), ("filters[0].logic", "or")));
        Assert.Equal(["Order 7 failed"], await Found("message", "endsWith", "failed"));
        Assert.Equal(["Apple clicked", "Slow request", "Yesterday started"], await Found("message", "doesNotContain", "order"));
        Assert.Equal(["Apple clicked"], await Found("category", "isNull"));
        Assert.Equal(["Apple clicked"], await Found("category", "isEmpty"));
        Assert.Equal(["Order 7 failed", "Slow request", "Yesterday started"], await Found("category", "isNotEmpty"));
        Assert.Equal(["Order 7 failed"], await Found("correlationId", "isNotNull"));
        Assert.Equal(["Order 7 failed"], await Found("exception", "contains", "boom"));
        Assert.Equal(["Order 7 failed"], await Found("timestamp", "equals", "2026-11-08T12:01:00Z"));
        Assert.Equal(["Apple clicked", "Order 7 failed"], await Found("timestamp", "greaterThan", "2026-11-08T12:00:00Z"));
        Assert.Equal(["Slow request", "Yesterday started"], await Found("timestamp", "lessThan", "2026-11-08T12:01:00Z"));
        Assert.Equal(3, (await Found("timestamp", "notEquals", "2026-11-08T12:00:00Z")).Count);
    }

    [Fact]
    public async Task TheSortingAndThePaging_CoverTheWholeResult()
    {
        WriteJournal();
        await using var host = await StartAsync();

        async Task<List<string>> Sorted(string by, bool descending) =>
            Messages(await host.GetAsync($"{Entries}?sortBy={by}&descending={descending}"));

        Assert.Equal(["Order 7 failed", "Slow request", "Apple clicked", "Yesterday started"], await Sorted("level", true));
        Assert.Equal(["Apple clicked", "Yesterday started", "Order 7 failed", "Slow request"], await Sorted("category", false));
        Assert.Equal(["Apple clicked", "Order 7 failed", "Slow request", "Yesterday started"], await Sorted("message", false));
        Assert.Equal(["Yesterday started", "Slow request", "Order 7 failed", "Apple clicked"], await Sorted("message", true));
        Assert.Equal("Order 7 failed", (await Sorted("correlationId", true))[0]);
        Assert.Equal(["Yesterday started", "Slow request", "Order 7 failed", "Apple clicked"], await Sorted("timestamp", false));

        var second = await host.GetAsync(Entries + "?pageSize=3&page=2");
        Assert.Equal(["Yesterday started"], Messages(second));
        Assert.Equal(2, second.GetProperty("pageCount").GetInt32());
        Assert.Equal(4, second.GetProperty("totalCount").GetInt32());
        var past = await host.GetAsync(Entries + "?page=2147483647&pageSize=200");
        Assert.Empty(Messages(past));
        Assert.Equal(2147483647, past.GetProperty("page").GetInt32());
    }

    [Theory]
    [InlineData("pageSize=201")]
    [InlineData("pageSize=0")]
    [InlineData("page=0")]
    [InlineData("page=two")]
    [InlineData("tab=other")]
    [InlineData("level=3")]
    [InlineData("minLevel=warn")]
    [InlineData("sortBy=file")]
    [InlineData("descending=1")]
    [InlineData("from=yesterday")]
    [InlineData("to=08/11/2026")]
    [InlineData("from=2026-11-09&to=2026-11-08")]
    [InlineData("filters[0].field=file&filters[0].operator=equals&filters[0].value=a")]
    [InlineData("filters[0].field=message&filters[0].value=a")]
    [InlineData("filters[0].field=message&filters[0].operator=2&filters[0].value=a")]
    [InlineData("filters[0].field=message&filters[0].operator=greaterThan&filters[0].value=a")]
    [InlineData("filters[0].field=message&filters[0].operator=contains")]
    [InlineData("filters[0].field=message&filters[0].operator=contains&filters[0].value=a&filters[0].secondOperator=equals")]
    [InlineData("filters[0].field=level&filters[0].operator=equals&filters[0].value=Loud")]
    [InlineData("filters[0].field=level&filters[0].operator=in&filters[0].value=%1F")]
    [InlineData("filters[0].field=level&filters[0].operator=equals&filters[0].value=Error%1FFatal")]
    [InlineData("filters[0].field=timestamp&filters[0].operator=equals&filters[0].value=now")]
    [InlineData("filters[20].field=message&filters[20].operator=isNull")]
    [InlineData("filters[0].other=1")]
    [InlineData("filters[x].field=message")]
    public async Task AWrongParameter_IsRefused_NeverIgnored(string query)
    {
        WriteJournal();
        await using var host = await StartAsync();

        await host.AssertRefusedAsync(HttpStatusCode.BadRequest, "parameter", $"{Entries}?{query}");
    }

    [Fact]
    public async Task TextsAndLists_AreBounded()
    {
        WriteJournal();
        await using var host = await StartAsync();
        var long201 = new string('a', 201);
        var many = string.Join(Separator, Enumerable.Repeat("a", 51));

        foreach (var name in new[] { "text", "category", "correlationId" })
            await host.AssertRefusedAsync(HttpStatusCode.BadRequest, "parameter", Query((name, long201)));
        await host.AssertRefusedAsync(HttpStatusCode.BadRequest, "parameter",
            Query(("filters[0].field", "message"), ("filters[0].operator", "contains"), ("filters[0].value", long201)));
        await host.AssertRefusedAsync(HttpStatusCode.BadRequest, "parameter",
            Query(("filters[0].field", "message"), ("filters[0].operator", "in"), ("filters[0].value", many)));
        Assert.Empty(Messages(await host.GetAsync(Query(("text", new string('a', 200))))));
    }

    [Fact]
    public async Task ThePeriod_IsBounded_AndAnswered()
    {
        WriteJournal();
        await using var host = await StartAsync(api =>
        {
            api.MaxPeriodDays = 2;
            api.MaxPageSize = 10;
        });

        var page = await host.GetAsync(Entries + "?to=2026-11-09T12:00:00Z");
        Assert.Equal(Clef.Noon.AddDays(-1), page.GetProperty("from").GetDateTimeOffset());
        Assert.Equal(4, page.GetProperty("totalCount").GetInt32());
        Assert.Equal(10, page.GetProperty("pageSize").GetInt32());
        await host.AssertRefusedAsync(HttpStatusCode.BadRequest, "parameter", Entries + "?from=2026-11-01&to=2026-11-09");
        await host.AssertRefusedAsync(HttpStatusCode.BadRequest, "parameter", Entries + "?pageSize=11");
    }

    [Theory]
    [InlineData("..%2Fzz-secret.json", HttpStatusCode.BadRequest)]
    [InlineData("..%5Czz-secret.json", HttpStatusCode.BadRequest)]
    [InlineData("%2E%2E%2Fzz-secret.json", HttpStatusCode.BadRequest)]
    [InlineData("sub%2Fapp.json", HttpStatusCode.BadRequest)]
    [InlineData("C%3A%5CWindows%5Cwin.ini", HttpStatusCode.BadRequest)]
    [InlineData("%2Fetc%2Fpasswd", HttpStatusCode.BadRequest)]
    [InlineData("app.json%00.txt", HttpStatusCode.BadRequest)]
    [InlineData("lyra-log-rules.json", HttpStatusCode.NotFound)]
    [InlineData("missing.json", HttpStatusCode.NotFound)]
    public async Task AFileOutsideTheListing_IsNeverReadNorDownloaded(string file, HttpStatusCode status)
    {
        // The logs are one level down, so that "../zz-secret.json" names a real file of this test.
        var logs = Directory.CreateDirectory(_folder.File("zz-logs")).FullName;
        _folder.Write("zz-logs/app.json", [Clef.Line(Clef.Noon, "In the folder")]);
        _folder.Write("zz-logs/lyra-log-rules.json", ["""{"nextId":1,"rules":[]}"""]);
        _folder.Write("zz-secret.json", [Clef.Line(Clef.Noon, "TOP SECRET")]);
        await using var host = await ApiHost.StartAsync(logs);
        await host.SignInAsync();
        Assert.Equal(["In the folder"], Messages(await host.GetAsync(Entries)));

        await host.AssertRefusedAsync(status, "file", $"{Entries}?file={file}");
        var download = await host.Client.GetAsync($"/api/logs/download?file={file}", Ct);

        Assert.Equal(status, download.StatusCode);
        Assert.DoesNotContain("TOP SECRET", await download.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheFiles_AreListed_AndOneIsDownloadedAsItIs()
    {
        WriteJournal();
        await using var host = await StartAsync();

        var files = await host.GetAsync("/api/logs/files");
        var response = await host.Client.GetAsync("/api/logs/download?file=app-20261108.json", Ct);

        var first = files[0];
        Assert.Equal(["name", "sizeBytes", "lastModified"], Names(first));
        Assert.Equal("app-20261108.json", first.GetProperty("name").GetString());
        Assert.Equal(new FileInfo(_folder.File("app-20261108.json")).Length, first.GetProperty("sizeBytes").GetInt64());
        Assert.Equal(Clef.Noon, first.GetProperty("lastModified").GetDateTimeOffset());
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("app-20261108.json", response.Content.Headers.ContentDisposition?.FileName);
        Assert.Contains("no-store", response.Headers.CacheControl?.ToString(), StringComparison.Ordinal);
        Assert.Equal(await File.ReadAllBytesAsync(_folder.File("app-20261108.json"), Ct), await response.Content.ReadAsByteArrayAsync(Ct));
        Assert.Equal(HttpStatusCode.BadRequest, (await host.Client.GetAsync("/api/logs/download", Ct)).StatusCode);
    }

    [Fact]
    public async Task AConfidentialFile_GivesTheApiNoMoreThanThePages()
    {
        await using var host = await ApiHost.StartAsync(_folder.Path, configure: builder =>
        {
            // Only the test's own entry reaches the file.
            builder.Logging.AddFilter("Microsoft", LogLevel.None);
            builder.Logging.AddLyraFileLogging(options =>
            {
                options.Directory = _folder.Path;
                options.Confidential = true;
            });
        });
        await host.SignInAsync();
        var logger = (ILogger<LogsApiEntriesTests>)host.Services.GetService(typeof(ILogger<LogsApiEntriesTests>))!;
        var password = "hunter2-value";

        logger.LogWarning("Sign-in with {Password} refused", password);
        var page = await PollAsync(host, found => found.GetProperty("totalCount").GetInt32() > 0);

        Assert.Equal(["Sign-in with {Password} refused"], Messages(page));
        Assert.DoesNotContain(password, page.GetRawText(), StringComparison.Ordinal);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // The file logger writes in the background.
    private static async Task<JsonElement> PollAsync(ApiHost host, Func<JsonElement, bool> ready)
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            var page = await host.GetAsync(Entries);
            if (ready(page))
                return page;
            await Task.Delay(100, Ct);
        }
        throw new TimeoutException("The entry never reached the file.");
    }
}
