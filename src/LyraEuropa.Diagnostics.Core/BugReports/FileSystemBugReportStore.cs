// SPDX-License-Identifier: EUPL-1.2
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using LyraEuropa.Diagnostics.FileLogging;

namespace LyraEuropa.Diagnostics.BugReports;

/// <summary>
/// Keeps the reports on disk, one folder per report named after its id: <c>report.json</c> (the report as the collector
/// contract words it), <c>screenshot.png</c> when there is one (never an empty one), and <c>meta.json</c> (status and outbox state), written
/// last so a folder without it is an unfinished write and is skipped. Every file is written to a temporary name, then
/// moved into place. Nothing is ever deleted by the store: retention is the host's decision.
/// </summary>
public sealed class FileSystemBugReportStore : IBugReportStore
{
    /// <summary>The folder name used when <see cref="BugReportOptions.Directory"/> is null.</summary>
    public const string DefaultFolderName = "bug-reports";

    internal const string ReportFile = "report.json";
    internal const string ScreenshotFile = "screenshot.png";
    internal const string MetaFile = "meta.json";

    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ILogger<FileSystemBugReportStore> _logger;

    /// <summary>Creates the store over the folder of <paramref name="options"/>.</summary>
    /// <param name="options">The bug report options.</param>
    /// <param name="logger">Where unreadable report folders are reported.</param>
    /// <param name="environment">The host environment the default folder is derived from, when there is one.</param>
    /// <exception cref="InvalidOperationException">No folder is configured and the host gives none to derive.</exception>
    public FileSystemBugReportStore(IOptions<BugReportOptions> options, ILogger<FileSystemBugReportStore> logger, IHostEnvironment? environment = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        var directory = options.Value.Directory
            ?? FileLoggingDirectoryDefault.DefaultFor(environment, DefaultFolderName, null)
            ?? throw new InvalidOperationException("The bug reports need a folder: set LyraBugReports:Directory.");
        Root = Path.GetFullPath(directory, HostContentRoot.Of(environment));
    }

    /// <summary>The absolute folder the reports are kept in.</summary>
    public string Root { get; }

    /// <inheritdoc />
    public async Task<bool> AddAsync(BugReport report, ReadOnlyMemory<byte>? screenshot, BugReportForwarding forwarding, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(report);
        ArgumentNullException.ThrowIfNull(forwarding);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var folder = Folder(report.ReportId);
            if (File.Exists(Path.Combine(folder, MetaFile)))
                return false;
            Directory.CreateDirectory(folder);
            if (screenshot is { Length: > 0 } image)
                await WriteAsync(Path.Combine(folder, ScreenshotFile), image, cancellationToken);
            await WriteAsync(Path.Combine(folder, ReportFile), JsonSerializer.SerializeToUtf8Bytes(report, Json), cancellationToken);
            await WriteMetaAsync(folder, new Meta(BugReportStatus.Open, forwarding), cancellationToken);
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public Task<StoredBugReport?> GetAsync(Guid id, CancellationToken cancellationToken = default) => ReadAsync(Folder(id), cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyList<StoredBugReport>> ListAsync(CancellationToken cancellationToken = default)
    {
        if (!Directory.Exists(Root))
            return [];
        var reports = new List<StoredBugReport>();
        foreach (var folder in Directory.EnumerateDirectories(Root))
        {
            if (Guid.TryParseExact(Path.GetFileName(folder), "N", out _) && await ReadAsync(folder, cancellationToken) is { } stored)
                reports.Add(stored);
        }
        return reports.OrderByDescending(stored => stored.Report.CreatedAt).ToList();
    }

    /// <inheritdoc />
    public async Task<byte[]?> ReadScreenshotAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var path = Path.Combine(Folder(id), ScreenshotFile);
        return File.Exists(path) ? await File.ReadAllBytesAsync(path, cancellationToken) : null;
    }

    /// <inheritdoc />
    public Task<bool> SetStatusAsync(Guid id, BugReportStatus status, CancellationToken cancellationToken = default) =>
        UpdateMetaAsync(id, meta => meta with { Status = status }, cancellationToken);

    /// <inheritdoc />
    public Task<bool> SetForwardingAsync(Guid id, BugReportForwarding forwarding, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(forwarding);
        return UpdateMetaAsync(id, meta => meta with { Forwarding = forwarding }, cancellationToken);
    }

    private string Folder(Guid id) => Path.Combine(Root, id.ToString("N"));

    private async Task<bool> UpdateMetaAsync(Guid id, Func<Meta, Meta> change, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var folder = Folder(id);
            if (await ReadMetaAsync(folder, cancellationToken) is not { } meta)
                return false;
            await WriteMetaAsync(folder, change(meta), cancellationToken);
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<StoredBugReport?> ReadAsync(string folder, CancellationToken cancellationToken)
    {
        var reportPath = Path.Combine(folder, ReportFile);
        if (!File.Exists(reportPath) || await ReadMetaAsync(folder, cancellationToken) is not { } meta)
            return null;
        try
        {
            await using var stream = File.OpenRead(reportPath);
            var report = await JsonSerializer.DeserializeAsync<BugReport>(stream, Json, cancellationToken);
            return report is null ? null : new StoredBugReport(report, meta.Status, File.Exists(Path.Combine(folder, ScreenshotFile)), meta.Forwarding);
        }
        catch (JsonException exception)
        {
            _logger.LogWarning(exception, "Unreadable bug report {Folder} skipped", Path.GetFileName(folder));
            return null;
        }
    }

    private async Task<Meta?> ReadMetaAsync(string folder, CancellationToken cancellationToken)
    {
        var path = Path.Combine(folder, MetaFile);
        if (!File.Exists(path))
            return null;
        try
        {
            await using var stream = File.OpenRead(path);
            return await JsonSerializer.DeserializeAsync<Meta>(stream, Json, cancellationToken);
        }
        catch (JsonException exception)
        {
            _logger.LogWarning(exception, "Unreadable bug report state {Folder} skipped", Path.GetFileName(folder));
            return null;
        }
    }

    private static Task WriteMetaAsync(string folder, Meta meta, CancellationToken cancellationToken) =>
        WriteAsync(Path.Combine(folder, MetaFile), JsonSerializer.SerializeToUtf8Bytes(meta, Json), cancellationToken);

    private static async Task WriteAsync(string path, ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken)
    {
        var temporary = path + ".tmp";
        await File.WriteAllBytesAsync(temporary, bytes, cancellationToken);
        File.Move(temporary, path, overwrite: true);
    }

    private sealed record Meta(BugReportStatus Status, BugReportForwarding Forwarding);
}
