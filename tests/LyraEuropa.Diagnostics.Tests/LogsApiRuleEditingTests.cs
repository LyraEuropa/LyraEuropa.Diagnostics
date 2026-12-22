// SPDX-License-Identifier: EUPL-1.2
using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using LyraEuropa.Diagnostics.Logs;

namespace LyraEuropa.Diagnostics.Tests;

/// <summary>
/// What a journal screen needs of the rules and of the source, over real HTTP: the created rule with its id, a rule
/// created disabled, its text and category edited, "contained in" category matching chosen per rule, a store of the
/// host that cannot edit, and no path of the server in what the browser receives.
/// </summary>
public sealed class LogsApiRuleEditingTests : IDisposable
{
    private const string Rules = "/api/logs/rules";
    private readonly TempLogFolder _folder = new("zz-api-");

    public void Dispose() => _folder.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<ApiHost> StartAsync(Action<WebApplicationBuilder>? configure = null)
    {
        _folder.Write("app.json", [
            Clef.Line(Clef.Noon, "Order noise", "Information", "Shop.Orders"),
            Clef.Line(Clef.Noon.AddMinutes(1), "Archive noise", "Information", "Shop.OrdersArchive"),
            Clef.Line(Clef.Noon.AddMinutes(2), "Web noise", "Information", "Shop.Web"),
        ]);
        var host = await ApiHost.StartAsync(_folder.Path, configure: configure);
        await host.SignInAsync();
        return host;
    }

    private static async Task<JsonElement> BodyAsync(HttpResponseMessage response, HttpStatusCode status)
    {
        var body = await response.Content.ReadAsStringAsync(Ct);
        Assert.True(response.StatusCode == status, $"{(int)response.StatusCode} {body}");
        return JsonDocument.Parse(body).RootElement;
    }

    private static async Task<int> ExcludedAsync(ApiHost host) =>
        (await host.GetAsync("/api/logs/entries")).GetProperty("excludedCount").GetInt32();

    [Fact]
    public async Task ACreatedRule_IsAnsweredWithItsId()
    {
        await using var host = await StartAsync();

        var first = await BodyAsync(await host.SendAsync(HttpMethod.Post, Rules, new { pattern = " noise ", category = " " }), HttpStatusCode.Created);
        var second = await BodyAsync(await host.SendAsync(HttpMethod.Post, Rules, new { pattern = "Web", category = "Shop.Web" }), HttpStatusCode.Created);

        Assert.Equal("""{"id":1,"pattern":"noise","category":null,"categoryMatch":"exact","enabled":true}""", first.GetRawText());
        Assert.Equal("""{"id":2,"pattern":"Web","category":"Shop.Web","categoryMatch":"exact","enabled":true}""", second.GetRawText());
    }

    [Fact]
    public async Task ARule_IsCreatedDisabled_AndExcludesNothingUntilEnabled()
    {
        await using var host = await StartAsync();

        var created = await BodyAsync(await host.SendAsync(HttpMethod.Post, Rules, new { pattern = "noise", enabled = false }), HttpStatusCode.Created);

        Assert.False(created.GetProperty("enabled").GetBoolean());
        Assert.Equal(0, await ExcludedAsync(host));
        var enabled = await host.SendAsync(HttpMethod.Put, Rules + "/1/enabled", new { enabled = true });
        Assert.Equal(HttpStatusCode.NoContent, enabled.StatusCode);
        Assert.Equal(3, await ExcludedAsync(host));
    }

    [Fact]
    public async Task ARulesTextAndCategory_AreEdited_AndItKeepsItsId()
    {
        await using var host = await StartAsync();
        await host.SendAsync(HttpMethod.Post, Rules, new { pattern = "noise" });
        var version = (await host.GetAsync("/api/logs/version")).GetProperty("version").GetString();

        var edited = await BodyAsync(
            await host.SendAsync(HttpMethod.Put, Rules + "/1", new { pattern = " web ", category = "Shop.Web", enabled = true }), HttpStatusCode.OK);

        Assert.Equal("""{"id":1,"pattern":"web","category":"Shop.Web","categoryMatch":"exact","enabled":true}""", edited.GetRawText());
        Assert.Equal(1, await ExcludedAsync(host));
        Assert.NotEqual(version, (await host.GetAsync("/api/logs/version")).GetProperty("version").GetString());
        var listed = (await host.GetAsync(Rules)).GetProperty("rules").GetRawText();
        Assert.Equal("""[{"id":1,"pattern":"web","category":"Shop.Web","categoryMatch":"exact","enabled":true,"matchCount":1}]""", listed);
    }

    [Theory]
    [InlineData("""{"enabled":true}""", "pattern")]
    [InlineData("""{"pattern":"  ","enabled":true}""", "pattern")]
    [InlineData("""{"pattern":"x"}""", "enabled")]
    [InlineData("""{"pattern":"x","enabled":true,"categoryMatch":"prefix"}""", "categoryMatch")]
    [InlineData("""{"pattern":"x","enabled":true,"categoryMatch":"1"}""", "categoryMatch")]
    public async Task AnUnusableEdit_IsRefused_AndChangesNothing(string body, string code)
    {
        await using var host = await StartAsync();
        await host.SendAsync(HttpMethod.Post, Rules, new { pattern = "noise" });

        var response = await host.SendAsync(HttpMethod.Put, Rules + "/1",
            content: new StringContent(body, System.Text.Encoding.UTF8, "application/json"));

        await host.AssertRefusalAsync(response, HttpStatusCode.BadRequest, code, body);
        Assert.Equal("noise", (await host.GetAsync(Rules)).GetProperty("rules")[0].GetProperty("pattern").GetString());
    }

    [Fact]
    public async Task EditingAnUnknownRule_Is404()
    {
        await using var host = await StartAsync();

        var response = await host.SendAsync(HttpMethod.Put, Rules + "/9", new { pattern = "noise", enabled = true });

        await host.AssertRefusalAsync(response, HttpStatusCode.NotFound, "rule", "unknown rule");
    }

    [Fact]
    public async Task ACategoryIsMatchedExactly_UnlessTheRuleAsksForContainedIn()
    {
        await using var host = await StartAsync();
        async Task<int> Preview(string query) => (await host.GetAsync(Rules + "?pattern=noise&" + query)).GetProperty("previewCount").GetInt32();

        Assert.Equal(1, await Preview("category=shop.orders"));
        Assert.Equal(2, await Preview("category=shop.orders&categoryMatch=contains"));
        Assert.Equal(0, await Preview("category=Orders&categoryMatch=exact"));

        var exact = await BodyAsync(await host.SendAsync(HttpMethod.Post, Rules, new { pattern = "noise", category = "Orders" }), HttpStatusCode.Created);
        Assert.Equal("exact", exact.GetProperty("categoryMatch").GetString());
        Assert.Equal(0, await ExcludedAsync(host));
        await BodyAsync(
            await host.SendAsync(HttpMethod.Put, Rules + "/1", new { pattern = "noise", category = "Orders", categoryMatch = "contains", enabled = true }),
            HttpStatusCode.OK);
        Assert.Equal(2, await ExcludedAsync(host));
        var excluded = await host.GetAsync("/api/logs/entries?tab=excluded");
        Assert.Equal("""{"id":1,"pattern":"noise","category":"Orders","categoryMatch":"contains"}""",
            excluded.GetProperty("entries")[0].GetProperty("excludedBy").GetRawText());
    }

    [Fact]
    public async Task ARuleWrittenBefore_StillMatchesItsCategoryExactly_AndTheFileKeepsItsShape()
    {
        const string Stored = """{"nextId":2,"rules":[{"id":1,"pattern":"noise","category":"Shop.Orders","enabled":true}]}""";
        await using var host = await StartAsync();
        _folder.Write("lyra-log-rules.json", [Stored]);

        Assert.Equal(1, await ExcludedAsync(host));
        await host.SendAsync(HttpMethod.Put, Rules + "/1/enabled", new { enabled = true });
        Assert.DoesNotContain("categoryMatch", await File.ReadAllTextAsync(_folder.File("lyra-log-rules.json"), Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task WithTheDefaultStore_TheCapabilitiesOfferEditing()
    {
        await using var host = await StartAsync();

        var capabilities = await host.GetAsync("/api/logs/capabilities");

        Assert.True(capabilities.GetProperty("ruleEditing").GetBoolean());
        Assert.Equal("""["exact","contains"]""", capabilities.GetProperty("categoryMatches").GetRawText());
    }

    [Fact]
    public async Task AStoreOfTheHostThatCannotEdit_StillAddsAndSwitches_AndRefusesTheRest()
    {
        var store = new AddOnlyRuleStore();
        await using var host = await StartAsync(builder => builder.Services.AddSingleton<ILogRuleStore>(store));

        var capabilities = await host.GetAsync("/api/logs/capabilities");
        var added = await host.SendAsync(HttpMethod.Post, Rules, new { pattern = "noise", enabled = true, categoryMatch = "exact" });

        Assert.False(capabilities.GetProperty("ruleEditing").GetBoolean());
        Assert.Equal("""["exact"]""", capabilities.GetProperty("categoryMatches").GetRawText());
        Assert.Equal(HttpStatusCode.NoContent, added.StatusCode);
        foreach (var (method, url, body) in new (HttpMethod, string, object)[]
        {
            (HttpMethod.Post, Rules, new { pattern = "noise", enabled = false }),
            (HttpMethod.Post, Rules, new { pattern = "noise", category = "Shop", categoryMatch = "contains" }),
            (HttpMethod.Put, Rules + "/1", new { pattern = "other", enabled = true }),
        })
            await host.AssertRefusalAsync(await host.SendAsync(method, url, body), HttpStatusCode.BadRequest, "unsupported", $"{method} {url}");
        Assert.Equal("noise", Assert.Single(store.Rules).Pattern);
    }

    [Fact]
    public async Task TheSource_NamesTheFolderAndThePattern_NeverThePathToIt()
    {
        await using var host = await StartAsync();

        var capabilities = await host.GetAsync("/api/logs/capabilities");

        Assert.Equal(Path.GetFileName(_folder.Path) + "/*.json", capabilities.GetProperty("source").GetString());
    }

    [Fact]
    public async Task ARulesFileThatCannotBeOpened_IsReportedWithoutThePathToIt()
    {
        await using var host = await StartAsync();
        var path = _folder.Write("lyra-log-rules.json", ["""{"nextId":1,"rules":[]}"""]);
        await using var held = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var parent = Path.GetDirectoryName(_folder.Path)!;

        var rules = (await host.GetAsync(Rules)).GetProperty("error").GetString()!;
        var entries = (await host.GetAsync("/api/logs/entries")).GetProperty("rulesError").GetString()!;

        foreach (var error in new[] { rules, entries })
        {
            Assert.Contains("lyra-log-rules.json", error, StringComparison.Ordinal);
            Assert.DoesNotContain(parent, error, StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>A store of the host as written before rules could be edited.</summary>
    private sealed class AddOnlyRuleStore : ILogRuleStore
    {
        public List<LogRule> Rules { get; } = [];

        public Task<LogRuleSet> LoadAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new LogRuleSet([.. Rules], null));

        public Task<LogRuleUpdate> AddAsync(string pattern, string? category, CancellationToken cancellationToken = default)
        {
            Rules.Add(new LogRule(Rules.Count + 1, pattern, category, Enabled: true));
            return Task.FromResult(LogRuleUpdate.Saved);
        }

        public Task<LogRuleUpdate> SetEnabledAsync(int id, bool enabled, CancellationToken cancellationToken = default) =>
            Task.FromResult(LogRuleUpdate.Saved);

        public Task<LogRuleUpdate> DeleteAsync(int id, CancellationToken cancellationToken = default) =>
            Task.FromResult(LogRuleUpdate.Saved);
    }
}
