// SPDX-License-Identifier: EUPL-1.2
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using LyraEuropa.Diagnostics.Logs;

namespace LyraEuropa.Diagnostics.Tests;

/// <summary>The caller's exclusions, plain-text files, several file patterns and the asynchronous reading, over a real
/// folder and the journal a host resolves.</summary>
public sealed class LogSearchAdditionsTests : LogJournalTestBase
{
    private static readonly DateTime Day = new(2026, 11, 8, 0, 0, 0, DateTimeKind.Utc);

    private ILogJournal Journal(string pattern = LogsOptions.DefaultFilePattern) =>
        Journal(options => options.FilePattern = pattern);

    private void WriteJsonFile()
    {
        Folder.Write("app.json", [
            Clef.Line(Clef.Noon, "Hub call failed", "Error", "Microsoft.AspNetCore.SignalR.HubConnectionHandler"),
            Clef.Line(Clef.Noon.AddMinutes(1), "Health check ok", "Debug", "App.Health"),
            Clef.Line(Clef.Noon.AddMinutes(2), "Order failed", "Error", "Shop.Orders"),
            Clef.Line(Clef.Noon.AddMinutes(3), "Tenant 42 synced", "Information", "Shop.Sync"),
        ], Day);
        Folder.Write("lyra-log-rules.json", ["""{"nextId":2,"rules":[{"id":1,"pattern":"health check","enabled":true}]}"""]);
    }

    [Fact]
    public async Task TheCallersExclusions_LeaveEntriesOutOfBothTabsAndBothCounts()
    {
        WriteJsonFile();
        var journal = Journal();

        var result = await journal.SearchAsync(new LogSearch
        {
            Exclusions = [new LogExclusion(Category: "signalr"), new LogExclusion(Message: "TENANT 42"), new LogExclusion()],
        }, Ct);

        Assert.Equal(["Order failed"], result.Entries.Select(row => row.Entry.Message));
        Assert.Equal((1, 1), (result.JournalCount, result.ExcludedCount));
        var both = await journal.SearchAsync(new LogSearch { AllTabs = true, Exclusions = [new LogExclusion(Category: "signalr")] }, Ct);
        Assert.Equal(["Tenant 42 synced", "Order failed", "Health check ok"], both.Entries.Select(row => row.Entry.Message));
    }

    [Theory]
    [InlineData("Shop", "failed", true)]
    [InlineData("Shop", "synced", false)]
    [InlineData("Other", "failed", false)]
    [InlineData(null, "ORDER", true)]
    [InlineData("shop.orders", null, true)]
    [InlineData(null, null, false)]
    [InlineData("", "", false)]
    public void AnExclusion_MatchesWhenEveryPartItSetsIsContained_CaseIgnored(string? category, string? message, bool matches)
    {
        var entry = new LogEntry(Clef.Noon, LogSeverity.Error, "Order failed", null, "Shop.Orders", null, null, null, []);

        Assert.Equal(matches, new LogExclusion(category, message).Matches(entry));
        Assert.False(new LogExclusion(Category: "Shop").Matches(entry with { Category = null }));
        Assert.Throws<ArgumentNullException>(() => new LogExclusion("x").Matches(null!));
    }

    [Fact]
    public async Task APlainTextFile_IsListedAndSearched_ATimestampedLineOpensAnEntry_ThatTheNextLinesContinue()
    {
        WriteJsonFile();
        Folder.Write("legacy.log", [
            "2026-11-08 11:00:00.000 +01:00 [ERR] Legacy import failed",
            "System.Exception: boom",
            "   at Legacy.Import()",
            "",
            "2026-11-08T13:30:00Z [INF] Legacy import done",
        ], Day.AddDays(-1));
        Folder.Write("other.txt", ["not listed"]);
        var journal = Journal("*.json; *.log");

        var files = await journal.ListFilesAsync(Ct);
        var result = await journal.SearchAsync(new LogSearch { File = "legacy.log" }, Ct);

        Assert.Equal(["app.json", "legacy.log"], files.Select(file => file.Name));
        Assert.Equal(
            ["Legacy import done", "Legacy import failed\nSystem.Exception: boom\n   at Legacy.Import()"],
            result.Entries.Select(row => row.Entry.Message));
        Assert.Equal([LogSeverity.Information, LogSeverity.Error], result.Entries.Select(row => row.Entry.Level));
        Assert.Equal(new DateTimeOffset(2026, 11, 8, 10, 0, 0, TimeSpan.Zero), result.Entries[^1].Entry.Timestamp);
        Assert.Equal([5, 1], result.Entries.Select(row => row.Entry.Line ?? 0));
        Assert.Empty(result.Issues);
    }

    [Fact]
    public async Task ABracketedMultilineTextLog_GivesOneEntryPerIncident_WithItsInstantLevelAndCategory()
    {
        const string separator = "--------------------------------------------------------------------------------";
        Folder.Write("crash.log", [
            separator,
            "[2026-11-12 11:09:34.613 +01:00] Warning My.Usage.PlanService: Usage endpoint returned {Status}",
            "ExceptionType=none; HResult=0x00000000; FailureSite=none; Fingerprint=A5F56C9E6D15F49A",
            separator,
            "[2026-11-12 11:10:00.000 +01:00] Critical My.App: Unhandled exception",
            "System.InvalidOperationException: boom",
            "==========",
            "orphan line after a separator",
        ], Day);

        var result = await Journal("*.log").SearchAsync(new LogSearch(), Ct);

        Assert.Equal(3, result.Entries.Count);
        var warning = result.Entries.Single(row => row.Entry.Level == LogSeverity.Warning).Entry;
        Assert.Equal(new DateTimeOffset(2026, 11, 12, 10, 9, 34, 613, TimeSpan.Zero), warning.Timestamp);
        Assert.Equal("My.Usage.PlanService", warning.Category);
        Assert.Equal("Usage endpoint returned {Status}\nExceptionType=none; HResult=0x00000000; FailureSite=none; Fingerprint=A5F56C9E6D15F49A", warning.Message);
        Assert.Equal(2, warning.Line);
        var fatal = result.Entries.Single(row => row.Entry.Level == LogSeverity.Fatal).Entry;
        Assert.Equal("Unhandled exception\nSystem.InvalidOperationException: boom", fatal.Message);
        // A separator closes the entry: a line after it without a timestamp stands alone, dated as the entry before.
        var orphan = result.Entries.Single(row => row.Entry.Message == "orphan line after a separator").Entry;
        Assert.Equal(LogSeverity.Information, orphan.Level);
        Assert.Equal(fatal.Timestamp, orphan.Timestamp);
        Assert.Equal(new DateTimeOffset(2026, 11, 12, 10, 10, 0, TimeSpan.Zero), fatal.Timestamp);
    }

    [Theory]
    [InlineData("[2026-11-12 11:09:34.613 +01:00] Warning Svc: text", "Warning", "Svc", "text")]
    [InlineData("2026-11-12 11:09:34 [WRN] text", "Warning", null, "text")]
    [InlineData("2026-11-12T10:00:00Z DBG Svc.Name: a: b", "Debug", "Svc.Name", "a: b")]
    [InlineData("2026-11-12T10:00:00Z Trace done", "Verbose", null, "done")]
    [InlineData("2026-11-12T10:00:00Z Note: not a level", "Information", null, "Note: not a level")]
    [InlineData("2026-11-12T10:00:00Z Error a:b: c", "Error", null, "a:b: c")]
    [InlineData("[2026-11-12 10:00:00Z]", "Information", null, "[2026-11-12 10:00:00Z]")]
    public void ATimestampedLine_ReadsItsLevelCategoryAndMessage(string line, string level, string? category, string message)
    {
        var entry = LogTextLine.ParseHeader(line);

        Assert.NotNull(entry);
        Assert.Equal(Enum.Parse<LogSeverity>(level), entry.Level);
        Assert.Equal(category, entry.Category);
        Assert.Equal(message, entry.Message);
    }

    [Theory]
    [InlineData("[not a date] text")]
    [InlineData("[2026-11-12 11:09:34 no closing bracket")]
    [InlineData("[2026-13-40 10:00:00] bad date")]
    [InlineData("   at Some.Method()")]
    public void ALineWithoutALeadingTimestamp_OpensNoEntry(string line) => Assert.Null(LogTextLine.ParseHeader(line));

    [Theory]
    [InlineData("---", true)]
    [InlineData("  ==========  ", true)]
    [InlineData("--", false)]
    [InlineData("-=-=-", false)]
    [InlineData("--- text", false)]
    public void ASeparatorLine_IsOnlyDashesOrOnlyEqualSigns(string line, bool expected) => Assert.Equal(expected, LogTextLine.IsSeparator(line));

    [Fact]
    public async Task AVeryLongTrace_IsOneEntry_WithEveryLineInOrder()
    {
        const int traceLines = 20_000;
        Folder.Write("long.log", [
            "2026-11-08 11:00:00.000 +01:00 [ERR] Long failure",
            .. Enumerable.Range(1, traceLines).Select(i => "   at Frame" + i + "()"),
            "2026-11-08 11:00:01.000 +01:00 [INF] After",
        ], Day);

        var result = await Journal("*.log").SearchAsync(new LogSearch(), Ct);

        Assert.Equal(["After", "Long failure\n" + string.Join('\n', Enumerable.Range(1, traceLines).Select(i => "   at Frame" + i + "()"))],
            result.Entries.Select(row => row.Entry.Message));
    }

    [Fact]
    public async Task ATextFileWithoutAnyTimestamp_IsDatedByItsLastWrite()
    {
        Folder.Write("third-party.log", ["started", "stopped"], Day);

        var result = await Journal("*.log").SearchAsync(new LogSearch(), Ct);

        Assert.Equal(["stopped", "started"], result.Entries.Select(row => row.Entry.Message));
        Assert.All(result.Entries, row => Assert.Equal(new DateTimeOffset(Day), row.Entry.Timestamp));
    }

    [Theory]
    [InlineData("2026-11-08 12:00:00 +02:00 msg", "2026-11-08T10:00:00+00:00")]
    [InlineData("2026-11-08 12:00:00 msg", "2026-11-08T12:00:00+00:00")]
    [InlineData("2026-11-08 msg", "2026-11-08T00:00:00+00:00")]
    [InlineData("2026-11-08T12:00:00.5Z", "2026-11-08T12:00:00.5+00:00")]
    [InlineData("2026-13-40 bad date", null)]
    [InlineData("12:00:00 no date", null)]
    [InlineData("2026/11/08 not iso", null)]
    [InlineData("2026-11-0", null)]
    [InlineData("[2026-11-08 12:00:00.250 +01:00] msg", "2026-11-08T11:00:00.25+00:00")]
    public void ALeadingTimestamp_IsReadOnlyFromAnIsoDate(string line, string? expected) =>
        Assert.Equal(expected is null ? null : DateTimeOffset.Parse(expected, System.Globalization.CultureInfo.InvariantCulture), LogTextLine.LeadingTimestamp(line));

    [Fact]
    public async Task TheRulesAreLoadedAsynchronously_AndACancelledSearchIsCancelled()
    {
        WriteJsonFile();
        var journal = Journal();
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => journal.SearchAsync(new LogSearch(), cancelled.Token));
        var result = await journal.SearchAsync(new LogSearch(), Ct);
        Assert.Equal([1], result.Rules.Select(rule => rule.Id));
        Assert.Null(result.RulesError);
    }

    [Fact]
    public async Task AnUnreadableRulesFile_IsReported_ByTheAsynchronousLoad()
    {
        WriteJsonFile();
        Folder.Write("lyra-log-rules.json", ["{ not json"]);

        var result = await Journal().SearchAsync(new LogSearch(), Ct);

        Assert.NotNull(result.RulesError);
        Assert.Empty(result.Rules);
    }

    [Fact]
    public async Task AnOpenedFile_IsReadAsynchronously()
    {
        WriteJsonFile();

        await using var stream = await Journal().OpenFileAsync("app.json", Ct);

        var file = Assert.IsType<FileStream>(stream);
        // Since .NET 11, IsAsync on Unix reports O_NONBLOCK, which a regular file never has: the property only
        // reflects FileOptions.Asynchronous where file I/O can be asynchronous, on Windows and before .NET 11.
        if (OperatingSystem.IsWindows() || Environment.Version.Major < 11)
        {
            Assert.True(file.IsAsync);
        }

        var buffer = new byte[16];
        Assert.True(await file.ReadAsync(buffer, Ct) > 0);
    }

    [Fact]
    public void TheSharedOpening_AsksForAsynchronousReadsOnlyWhenRequested()
    {
        // Checked on the options themselves: IsAsync no longer reports them on Unix since .NET 11.
        Assert.Equal(FileOptions.Asynchronous, LogFileReader.SharedOptions(asynchronous: true).Options);
        Assert.Equal(FileOptions.None, LogFileReader.SharedOptions(asynchronous: false).Options);
        Assert.Equal(FileShare.ReadWrite | FileShare.Delete, LogFileReader.SharedOptions(asynchronous: true).Share);
    }

    [Fact]
    public void SeveralPatterns_AreValidated_EachAsAFileName()
    {
        var validator = new LogsOptionsValidator();

        Assert.True(validator.Validate(null, new LogsOptions { Directory = "logs", FilePattern = "*.json;*.log" }).Succeeded);
        Assert.False(validator.Validate(null, new LogsOptions { Directory = "logs", FilePattern = "*.json;../*.log" }).Succeeded);
        Assert.False(validator.Validate(null, new LogsOptions { Directory = "logs", FilePattern = " ; " }).Succeeded);
    }

    [Fact]
    public void TheChangeSignal_WatchesEveryPattern()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddLyraLogs(options =>
        {
            options.Directory = Folder.Path;
            options.FilePattern = "*.json;*.log";
        });
        var provider = builder.Services.BuildServiceProvider();
        Track(provider);
        var changes = (LogChangeWatcher)provider.GetRequiredService<ILogChanges>();
        var raised = 0;
        changes.Changed += (_, _) => raised++;

        changes.OnFileEvent("notes.txt");
        Assert.Equal(0, raised);
        changes.OnFileEvent("legacy.log");
        Assert.Equal(1, raised);
    }
}
