// SPDX-License-Identifier: EUPL-1.2
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using LyraEuropa.Diagnostics.BugReports;

namespace LyraEuropa.Diagnostics.Tests;

/// <summary>The file store keeps one folder per report, refuses a second report with the same id, and keeps the status
/// and the outbox state beside it.</summary>
public sealed class BugReportStoreTests : IDisposable
{
    private readonly TempLogFolder _folder = new();

    private FileSystemBugReportStore Store() =>
        new(Options.Create(new BugReportOptions { Directory = _folder.Path }), NullLogger<FileSystemBugReportStore>.Instance);

    [Fact]
    public async Task Add_StoresTheReportTheScreenshotAndAnOpenStatus()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = Store();
        var report = BugReportSamples.Report();
        var png = BugReportSamples.Png();

        Assert.True(await store.AddAsync(report, png, new BugReportForwarding { State = BugReportForwardState.Pending }, ct));

        var stored = await store.GetAsync(report.ReportId, ct);
        Assert.NotNull(stored);
        Assert.Equal(report.Description, stored.Report.Description);
        Assert.Equal("Sample", stored.Report.DotnetState["application"]!["name"]!.GetValue<string>());
        Assert.Equal(BugReportStatus.Open, stored.Status);
        Assert.True(stored.HasScreenshot);
        Assert.Equal(BugReportForwardState.Pending, stored.Forwarding.State);
        Assert.Equal(png, await store.ReadScreenshotAsync(report.ReportId, ct));
        Assert.True(File.Exists(Path.Combine(_folder.Path, report.ReportId.ToString("N"), "report.json")));
    }

    [Fact]
    public async Task AnEmptyScreenshot_IsNotStored()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = Store();
        var report = BugReportSamples.Report();

        Assert.True(await store.AddAsync(report, ReadOnlyMemory<byte>.Empty, new BugReportForwarding(), ct));

        var stored = await store.GetAsync(report.ReportId, ct);
        Assert.NotNull(stored);
        Assert.False(stored.HasScreenshot);
        Assert.False(File.Exists(Path.Combine(_folder.Path, report.ReportId.ToString("N"), "screenshot.png")));
    }

    [Fact]
    public async Task Add_RefusesASecondReportWithTheSameId_AndKeepsTheFirst()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = Store();
        var report = BugReportSamples.Report();
        await store.AddAsync(report, null, new BugReportForwarding(), ct);

        Assert.False(await store.AddAsync(report with { Description = "other" }, null, new BugReportForwarding(), ct));

        Assert.Equal(report.Description, (await store.GetAsync(report.ReportId, ct))!.Report.Description);
        Assert.Null(await store.ReadScreenshotAsync(report.ReportId, ct));
    }

    [Fact]
    public async Task List_IsNewestFirst_AndSkipsUnfinishedOrForeignFolders()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = Store();
        var older = BugReportSamples.Report(at: BugReportSamples.Noon);
        var newer = BugReportSamples.Report(at: BugReportSamples.Noon.AddHours(1));
        await store.AddAsync(older, null, new BugReportForwarding(), ct);
        await store.AddAsync(newer, null, new BugReportForwarding(), ct);
        Directory.CreateDirectory(Path.Combine(_folder.Path, Guid.NewGuid().ToString("N")));
        Directory.CreateDirectory(Path.Combine(_folder.Path, "not-a-report"));

        var list = await store.ListAsync(ct);

        Assert.Equal([newer.ReportId, older.ReportId], list.Select(stored => stored.Report.ReportId));
    }

    [Fact]
    public async Task StatusAndForwarding_AreUpdated_AndAnUnknownIdIsReported()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = Store();
        var report = BugReportSamples.Report();
        await store.AddAsync(report, null, new BugReportForwarding(), ct);

        Assert.True(await store.SetStatusAsync(report.ReportId, BugReportStatus.Closed, ct));
        Assert.True(await store.SetForwardingAsync(report.ReportId, new BugReportForwarding { State = BugReportForwardState.Sent, RemoteId = "r1" }, ct));
        Assert.False(await store.SetStatusAsync(Guid.NewGuid(), BugReportStatus.Closed, ct));

        var stored = await store.GetAsync(report.ReportId, ct);
        Assert.Equal(BugReportStatus.Closed, stored!.Status);
        Assert.Equal("r1", stored.Forwarding.RemoteId);
    }

    [Fact]
    public async Task AnUnreadableReport_IsSkipped()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = Store();
        var report = BugReportSamples.Report();
        await store.AddAsync(report, null, new BugReportForwarding(), ct);
        await File.WriteAllTextAsync(Path.Combine(_folder.Path, report.ReportId.ToString("N"), "report.json"), "{ not json", ct);

        Assert.Null(await store.GetAsync(report.ReportId, ct));
        Assert.Empty(await store.ListAsync(ct));
    }

    [Fact]
    public void TheDefaultFolder_FollowsTheLoggerRule()
    {
        var development = new FileSystemBugReportStore(Options.Create(new BugReportOptions()), NullLogger<FileSystemBugReportStore>.Instance,
            new TestEnvironment(Environments.Development, "Sample", _folder.Path));

        Assert.Equal(Path.Combine(_folder.Path, FileSystemBugReportStore.DefaultFolderName), development.Root);
        Assert.Throws<InvalidOperationException>(() => new FileSystemBugReportStore(Options.Create(new BugReportOptions()), NullLogger<FileSystemBugReportStore>.Instance));
    }

    public void Dispose() => _folder.Dispose();

    private sealed class TestEnvironment(string environment, string application, string root) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = environment;
        public string ApplicationName { get; set; } = application;
        public string ContentRootPath { get; set; } = root;
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = null!;
    }
}

/// <summary>The in-memory ring keeps the last warnings and errors, redacted, with the trace id in progress.</summary>
public sealed class BugReportLogRingTests
{
    [Fact]
    public void Ring_KeepsWarningsAndAbove_TheLastOnes_Redacted()
    {
        var clock = new ManualClock(BugReportSamples.Noon);
        using var ring = new BugReportLogRing(Options.Create(new BugReportOptions { RecentLogCapacity = 2 }), clock);
        var logger = ring.CreateLogger("Cat");

        logger.LogInformation("ignored");
        logger.LogWarning("first");
        clock.Advance(TimeSpan.FromMinutes(1));
        logger.LogError(new InvalidOperationException("boom"), "second with Bearer abcdefghijk");
        clock.Advance(TimeSpan.FromMinutes(1));
        using (var activity = new System.Diagnostics.Activity("op").Start())
        {
            logger.LogCritical("third");
        }

        var entries = ring.Since(BugReportSamples.Noon);
        Assert.Equal(["second with Bearer [redacted]", "third"], entries.Select(entry => entry.Message));
        Assert.Contains("boom", entries[0].Exception);
        Assert.NotNull(entries[1].TraceId);
        Assert.Single(ring.Since(BugReportSamples.Noon.AddMinutes(2)));
        Assert.False(logger.IsEnabled(LogLevel.Information));
        Assert.Null(logger.BeginScope("scope"));
    }
}
