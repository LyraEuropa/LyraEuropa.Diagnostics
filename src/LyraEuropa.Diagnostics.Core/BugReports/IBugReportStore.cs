// SPDX-License-Identifier: EUPL-1.2
namespace LyraEuropa.Diagnostics.BugReports;

/// <summary>
/// Where the application keeps its bug reports, their status and their outbox state. The default implementation,
/// <see cref="FileSystemBugReportStore"/>, writes one folder per report; a host may register its own (a database)
/// before <c>AddLyraBugReports()</c>.
/// </summary>
public interface IBugReportStore
{
    /// <summary>Stores a new report. False, and nothing written, when a report with the same id is already stored.</summary>
    /// <param name="report">The report, already redacted.</param>
    /// <param name="screenshot">The PNG screenshot, or null.</param>
    /// <param name="forwarding">Its initial outbox state.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    Task<bool> AddAsync(BugReport report, ReadOnlyMemory<byte>? screenshot, BugReportForwarding forwarding, CancellationToken cancellationToken = default);

    /// <summary>The report <paramref name="id"/>, or null.</summary>
    /// <param name="id">The report's id.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    Task<StoredBugReport?> GetAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>Every stored report, the newest first.</summary>
    /// <param name="cancellationToken">Cancels the listing.</param>
    Task<IReadOnlyList<StoredBugReport>> ListAsync(CancellationToken cancellationToken = default);

    /// <summary>The screenshot of report <paramref name="id"/>, or null when it has none.</summary>
    /// <param name="id">The report's id.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    Task<byte[]?> ReadScreenshotAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>Sets the status of report <paramref name="id"/>; false when there is no such report.</summary>
    /// <param name="id">The report's id.</param>
    /// <param name="status">The new status.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    Task<bool> SetStatusAsync(Guid id, BugReportStatus status, CancellationToken cancellationToken = default);

    /// <summary>Records the outbox state of report <paramref name="id"/>; false when there is no such report.</summary>
    /// <param name="id">The report's id.</param>
    /// <param name="forwarding">The new outbox state.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    Task<bool> SetForwardingAsync(Guid id, BugReportForwarding forwarding, CancellationToken cancellationToken = default);
}
