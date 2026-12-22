// SPDX-License-Identifier: EUPL-1.2
using System.Net;
using System.Text;
using System.Text.Json;

namespace LyraEuropa.Diagnostics.Tests;

/// <summary>
/// The JSON APIs refuse what they do not understand (a query name, a repeated parameter, a column filter part nobody
/// reads, a body member, a charset), and behave as their documentation says for paging, keys, cookies and caching.
/// Over real HTTP and real files, only ever in a temporary <c>zz-</c> folder.
/// </summary>
public sealed class LogsApiStrictnessTests : IDisposable
{
    private readonly TempLogFolder _folder = new("zz-api-");

    public void Dispose() => _folder.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private void WriteFile() => _folder.Write("app.json", [
        Clef.Line(Clef.Noon, "First entry", "Information", "Shop.Web"),
        Clef.Line(Clef.Noon.AddMinutes(1), "Second entry", "Warning", "Shop.Orders"),
    ]);

    private async Task<ApiHost> StartAsync()
    {
        WriteFile();
        var host = await ApiHost.StartAsync(_folder.Path);
        await host.SignInAsync();
        return host;
    }

    private static StringContent Json(string text) => new(text, Encoding.UTF8, "application/json");

    [Theory]
    [InlineData("filters[0].field=message&filters[0].operator=contains&filters[0].value=entry&filters[0].logic=or")]
    [InlineData("filters[0].field=message&filters[0].operator=contains&filters[0].value=entry&filters[0].secondValue=First")]
    [InlineData("filters[0].field=message&filters[0].operator=contains&filters[0].value=entry&filters[0].secondOperator=&filters[0].secondValue=x")]
    [InlineData("filters[0].field=message&filters[0].operator=isNotNull&filters[0].value=entry")]
    [InlineData("filters[0].field=message&filters[0].operator=contains&filters[0].value=a&filters[0].secondOperator=isEmpty&filters[0].secondValue=x")]
    [InlineData("filters[0].field=message&filters[0].operator=in&filters[0].value=%1F%1F")]
    [InlineData("filters[00].field=message&filters[00].operator=contains&filters[00].value=zzz")]
    [InlineData("filters[0].field=message&filters[0].operator=contains&filters[0].value=a&filters[01].value=b")]
    [InlineData("txt=First")]
    [InlineData("search=First")]
    [InlineData("filters=x")]
    [InlineData("text=First&text=Second")]
    [InlineData("text=First&TEXT=Second")]
    [InlineData("page=1&page=2")]
    [InlineData("filters[0].field=message&filters[0].operator=contains&filters[0].value=a&filters[0].value=b")]
    public async Task AnEntriesQueryNobodyReads_IsRefused(string query)
    {
        await using var host = await StartAsync();

        await host.AssertRefusedAsync(HttpStatusCode.BadRequest, "parameter", "/api/logs/entries?" + query);
    }

    [Theory]
    [InlineData("/api/logs/capabilities?x=1")]
    [InlineData("/api/logs/version?x=1")]
    [InlineData("/api/logs/files?x=1")]
    [InlineData("/api/logs/antiforgery?x=1")]
    [InlineData("/api/logs/rules?patern=entry")]
    [InlineData("/api/logs/rules?pattern=a&pattern=b")]
    [InlineData("/api/logs/rules?category=Shop.Web")]
    [InlineData("/api/logs/purge?days=1&dayz=2")]
    [InlineData("/api/logs/purge?days=1&days=2")]
    [InlineData("/api/logs/download?file=app.json&x=1")]
    [InlineData("/api/logs/download?file=app.json&file=app.json")]
    [InlineData("/api/performance?x=1")]
    [InlineData("/api/performance/capabilities?x=1")]
    [InlineData("/api/performance/version?x=1")]
    public async Task AParameterARouteDoesNotTake_IsRefused(string url)
    {
        await using var host = await StartAsync();

        await host.AssertRefusedAsync(HttpStatusCode.BadRequest, "parameter", url);
    }

    [Fact]
    public async Task AWrite_WithAQueryOrAnUnknownMember_IsRefused_AndChangesNothing()
    {
        await using var host = await StartAsync();

        async Task Refused(HttpMethod method, string url, string body, string code) =>
            await host.AssertRefusalAsync(await host.SendAsync(method, url, content: Json(body)), HttpStatusCode.BadRequest, code, $"{method} {url} {body}");

        await Refused(HttpMethod.Post, "/api/logs/rules?x=1", """{"pattern":"entry"}""", "parameter");
        await Refused(HttpMethod.Post, "/api/logs/purge?days=1", """{"days":36500,"confirmed":true}""", "parameter");
        await Refused(HttpMethod.Post, "/api/logs/rules", """{"pattern":"entry","categorie":"Shop.Web"}""", "body");
        await Refused(HttpMethod.Post, "/api/logs/rules", """{"pattern":"entry","pattern":"other"}""", "body");
        await Refused(HttpMethod.Post, "/api/logs/rules", """{"pattern":"entry","Pattern":"other"}""", "body");
        await Refused(HttpMethod.Post, "/api/logs/purge", """{"days":36500,"confirmed":true,"dryRun":true}""", "body");

        Assert.Empty((await host.GetAsync("/api/logs/rules")).GetProperty("rules").EnumerateArray());
        Assert.True(File.Exists(_folder.File("app.json")));
    }

    [Theory]
    [InlineData("foo")]
    [InlineData("utf-7")]
    [InlineData("utf-16")]
    [InlineData("\"foo\"")]
    public async Task AWrite_InAnotherCharsetThanUtf8_IsRefusedWith415(string charset)
    {
        await using var host = await StartAsync();
        var content = new ByteArrayContent("""{"pattern":"entry"}"""u8.ToArray());
        Assert.True(content.Headers.TryAddWithoutValidation("Content-Type", "application/json; charset=" + charset));

        var response = await host.SendAsync(HttpMethod.Post, "/api/logs/rules", content: content);

        await host.AssertRefusalAsync(response, HttpStatusCode.UnsupportedMediaType, "body", charset);
        Assert.Empty((await host.GetAsync("/api/logs/rules")).GetProperty("rules").EnumerateArray());
        Assert.DoesNotContain(host.Warnings.Events, entry => entry.Contains("Exception", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("application/json")]
    [InlineData("application/json; charset=utf-8")]
    [InlineData("application/json; charset=UTF-8")]
    [InlineData("application/json; charset=\"utf-8\"")]
    [InlineData("application/vnd.shop+json")]
    public async Task AWrite_DeclaredAsUtf8Json_IsAccepted(string contentType)
    {
        await using var host = await StartAsync();
        var content = new ByteArrayContent("""{"pattern":"entry"}"""u8.ToArray());
        Assert.True(content.Headers.TryAddWithoutValidation("Content-Type", contentType));

        var response = await host.SendAsync(HttpMethod.Post, "/api/logs/rules", content: content);

        Assert.True(response.IsSuccessStatusCode, $"{contentType}: {(int)response.StatusCode} {await response.Content.ReadAsStringAsync(Ct)}");
        Assert.Single((await host.GetAsync("/api/logs/rules")).GetProperty("rules").EnumerateArray());
    }

    // What the documentation says of paging, keys, the cookie and the caching.

    [Fact]
    public async Task SendingTheReadAtOfTheFirstPageAsTo_KeepsThePagesInPlace()
    {
        await using var host = await StartAsync();
        var first = await host.GetAsync("/api/logs/entries?pageSize=1");
        var to = Uri.EscapeDataString(first.GetProperty("readAt").GetString()!);
        await File.AppendAllTextAsync(_folder.File("app.json"), Clef.Line(DateTimeOffset.UtcNow.AddSeconds(1), "Later entry") + "\n", Ct);

        var second = await host.GetAsync($"/api/logs/entries?pageSize=1&page=2&to={to}");
        var unpinned = await host.GetAsync("/api/logs/entries?pageSize=1&page=2");

        Assert.Equal("First entry", second.GetProperty("entries")[0].GetProperty("message").GetString());
        Assert.Equal("Second entry", unpinned.GetProperty("entries")[0].GetProperty("message").GetString());
    }

    [Fact]
    public async Task ARenamedLogFile_GivesItsEntriesANewKey()
    {
        await using var host = await StartAsync();
        static (string?, long) Key(JsonElement page) =>
            (page.GetProperty("entries")[0].GetProperty("file").GetString(), page.GetProperty("entries")[0].GetProperty("sequence").GetInt64());
        var before = Key(await host.GetAsync("/api/logs/entries"));

        File.Move(_folder.File("app.json"), _folder.File("app.1.json"));

        var after = Key(await host.GetAsync("/api/logs/entries"));
        Assert.Equal(("app.json", "app.1.json"), (before.Item1, after.Item1));
        Assert.Equal(before.Item2, after.Item2);
    }

    [Fact]
    public async Task TheAntiforgeryCookie_IsSameSiteStrict_AsTheDocumentationSays()
    {
        await using var host = await StartAsync();

        var response = await host.Client.GetAsync("/api/logs/antiforgery", Ct);

        var cookie = Assert.Single(response.Headers.GetValues("Set-Cookie"));
        Assert.Contains("samesite=strict", cookie, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ARefusalOfTheHostsAuthorization_CarriesNoCacheControlOfTheApi()
    {
        WriteFile();
        await using var host = await ApiHost.StartAsync(_folder.Path);

        var response = await host.Client.GetAsync("/api/logs/entries", Ct);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Null(response.Headers.CacheControl);
    }
}
