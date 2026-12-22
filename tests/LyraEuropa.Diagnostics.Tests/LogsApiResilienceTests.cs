// SPDX-License-Identifier: EUPL-1.2
using System.Net;
using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using LyraEuropa.Diagnostics.Api;
using LyraEuropa.Diagnostics.Logs;

namespace LyraEuropa.Diagnostics.Tests;

/// <summary>
/// The reads of the JSON APIs while something is wrong: the first requests of the process at the same moment, a log
/// file held, deleted, cut or replaced, text no string can hold. Each is made to happen, never waited for.
/// </summary>
public sealed class LogsApiResilienceTests : IDisposable
{
    private readonly TempLogFolder _folder = new("zz-resilience-");

    public void Dispose() => _folder.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<ApiHost> StartAsync()
    {
        var host = await ApiHost.StartAsync(_folder.Path);
        await host.SignInAsync();
        return host;
    }

    private LogDirectory Directory(string rulesFile = LogsOptions.DefaultRulesFile) =>
        new(Options.Create(new LogsOptions { Directory = _folder.Path, RulesFile = rulesFile }), environment: null);

    private static List<string> Messages(JsonElement page) =>
        page.GetProperty("entries").EnumerateArray().Select(entry => entry.GetProperty("message").GetString()!).ToList();

    // A JSON result completes the options it is given while they can still be changed: it reads that they can, then sets
    // their resolver. Between the two, another request that serializes makes them read-only, and the setter throws: 500
    // on one of the first two requests of the process. Options read-only from the start are never set. The package is
    // loaded a second time here, so its static fields are as they are before any request, whatever ran before this test.
    [Theory]
    [InlineData("LyraEuropa.Diagnostics.Api.ApiAnswers")]
    [InlineData("LyraEuropa.Diagnostics.RemoteAssistance.RemoteAssistanceHandlers")]
    public void TheJsonOptionsOfTheAnswers_AreReadOnly_BeforeTheFirstRequest(string type)
    {
        var fresh = new AssemblyLoadContext("zz-fresh");
        var package = fresh.LoadFromAssemblyPath(typeof(ApiAnswers).Assembly.Location);

        var field = package.GetType(type, throwOnError: true)!
            .GetField("Json", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!;
        var options = (JsonSerializerOptions)field.GetValue(null)!;

        Assert.NotSame(typeof(ApiAnswers).Assembly, package);
        Assert.True(options.IsReadOnly);
        Assert.NotNull(options.TypeInfoResolver);
    }

    [Fact]
    public async Task ALineWithTextNoStringCanHold_IsCountedUnreadable_AndThePageIsServed()
    {
        // Half an emoji, as a writer that cuts messages to a length leaves it, then a byte that is not UTF-8.
        var path = _folder.Write("app.json", [
            Clef.Line(Clef.Noon, "before"),
            """{"@t":"2026-11-08T12:00:01Z","@mt":"cut \ud83d"}""",
            """{"@t":"2026-11-08T12:00:02Z","@mt":"named","\ud83d":1}""",
        ]);
        await File.AppendAllTextAsync(path, """{"@t":"2026-11-08T12:00:03Z","@mt":"caf""", Ct);
        await using (var append = new FileStream(path, FileMode.Append))
            append.WriteByte(0xE9);
        await File.AppendAllTextAsync(path, "\"}\n" + Clef.Line(Clef.Noon.AddMinutes(1), "after") + "\n", Ct);
        await using var host = await StartAsync();

        var page = await host.GetAsync("/api/logs/entries");

        Assert.Equal(["after", "before"], Messages(page));
        Assert.Equal("""[{"file":"app.json","failed":false,"unreadableCount":3,"lines":[2,3,4]}]""", page.GetProperty("issues").GetRawText());
        Assert.Empty((await host.GetAsync("/api/logs/rules?pattern=before")).GetProperty("rules").EnumerateArray());
        Assert.Empty(host.Warnings.Events);
    }

    [Fact]
    public async Task ARulesFileWithTextNoStringCanHold_IsReportedUnreadable_AndThePageIsServed()
    {
        _folder.Write("app.json", [Clef.Line(Clef.Noon, "shown")]);
        _folder.Write(LogsOptions.DefaultRulesFile, ["""{"rules":[{"id":1,"pattern":"cut \ud83d","enabled":true}]}"""]);
        await using var host = await StartAsync();

        var page = await host.GetAsync("/api/logs/entries");

        Assert.Equal(["shown"], Messages(page));
        Assert.Equal(JsonValueKind.String, page.GetProperty("rulesError").ValueKind);
    }

    [Fact]
    public async Task AHeldFile_IsNamedByEveryRead_AndItsDownloadAnswers503()
    {
        _folder.Write("app.json", [Clef.Line(Clef.Noon, "shown")]);
        var held = _folder.Write("held.json", [Clef.Line(Clef.Noon, "hidden")]);
        await using var host = await StartAsync();
        await using var exclusive = new FileStream(held, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        var page = await host.GetAsync("/api/logs/entries");
        var files = await host.GetAsync("/api/logs/files");
        await host.GetAsync("/api/logs/rules?pattern=shown");
        await host.GetAsync("/api/logs/purge?days=1");
        var download = await host.Client.GetAsync("/api/logs/download?file=held.json", Ct);

        Assert.Equal(["shown"], Messages(page));
        Assert.Equal("""[{"file":"held.json","failed":true,"unreadableCount":0,"lines":[]}]""", page.GetProperty("issues").GetRawText());
        Assert.Equal(2, files.GetArrayLength());
        Assert.Equal(HttpStatusCode.ServiceUnavailable, download.StatusCode);
        Assert.Empty(await download.Content.ReadAsByteArrayAsync(Ct));
        Assert.Empty(host.Warnings.Events);
    }

    [Fact]
    public async Task FilesDeletedCutOrReplaced_BetweenTheListingAndTheReading_LeaveTheOthersRead()
    {
        _folder.Write("deleted.json", [Clef.Line(Clef.Noon, "deleted")]);
        _folder.Write("cut.json", [Clef.Line(Clef.Noon, "kept"), Clef.Line(Clef.Noon, "cut away")]);
        _folder.Write("replaced.json", [Clef.Line(Clef.Noon, "a longer line than the one that replaces it")]);
        var listed = Directory().List().OrderBy(file => file.Name, StringComparer.Ordinal).ToList();
        File.Delete(_folder.File("deleted.json"));
        _folder.Write("cut.json", [Clef.Line(Clef.Noon, "kept"), "{\"@t\":"]);
        File.Delete(_folder.File("replaced.json"));
        _folder.Write("replaced.json", [Clef.Line(Clef.Noon, "new")]);

        var read = await LogFileReader.ReadAsync(listed, LogsOptions.DefaultMaxBytesRead, Ct);

        Assert.Equal(["cut.json", "deleted.json", "replaced.json"], listed.Select(file => file.Name));
        Assert.All(listed, file => Assert.True(file.Length > 0 && file.LastWriteTimeUtc > DateTime.UnixEpoch, file.Name));
        Assert.Equal(["kept", "new"], read.Entries.Select(entry => entry.Message));
        Assert.Equal([("cut.json", false, 1), ("deleted.json", true, 0)],
            read.Issues.Select(issue => (issue.File, issue.Failed, issue.UnreadableCount)));
    }

    [Fact]
    public void AFolderDeletedAfterItWasFound_HasNoFile()
    {
        var folder = System.IO.Directory.CreateDirectory(_folder.File("zz-gone"));
        folder.Refresh();
        Assert.True(folder.Exists);
        System.IO.Directory.Delete(folder.FullName);

        Assert.Empty(Directory().List(folder));
    }

    // Longer than a file name can be: Linux answers an error rather than "no such file", as either system does for a
    // file it may not look at.
    [Fact]
    public void ARulesFileWhoseDateCannotBeRead_StillGivesAVersion()
    {
        var directory = Directory(rulesFile: new string('r', 300));
        using var watcher = new LogChangeWatcher(directory, Options.Create(new LogsOptions { Directory = _folder.Path }), TimeProvider.System);
        using var version = new LogsApiVersion(watcher, directory);

        var first = version.Current;

        Assert.Equal(first, version.Current);
        version.Bump();
        Assert.NotEqual(first, version.Current);
    }

    [Fact]
    public async Task AnUnexpectedAnswer_ShowsWhatTheHostLogged()
    {
        await using var host = await ApiHost.StartAsync(_folder.Path,
            configure: builder => builder.Services.AddScoped<ILogRuleStore, FailingRules>());
        await host.SignInAsync();

        var failure = await Assert.ThrowsAnyAsync<Exception>(() => host.GetAsync("/api/logs/entries"));

        Assert.Contains("GET /api/logs/entries: 500", failure.Message, StringComparison.Ordinal);
        Assert.Contains("NotSupportedException: zz-store", failure.Message, StringComparison.Ordinal);
        Assert.Contains(nameof(FailingRules), failure.Message, StringComparison.Ordinal);
    }

    private sealed class FailingRules : ILogRuleStore
    {
        public Task<LogRuleSet> LoadAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException("zz-store");

        public Task<LogRuleUpdate> AddAsync(string pattern, string? category, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<LogRuleUpdate> SetEnabledAsync(int id, bool enabled, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<LogRuleUpdate> DeleteAsync(int id, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
