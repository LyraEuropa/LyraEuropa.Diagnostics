// SPDX-License-Identifier: EUPL-1.2
namespace LyraEuropa.Diagnostics.Logs;

/// <summary>The limits of the purge of old log files, shared by the pages and the view.</summary>
internal static class LogPurge
{
    /// <summary>The days the purge starts from.</summary>
    public const int DefaultDays = 30;

    /// <summary>The most days a purge accepts: a hundred years.</summary>
    public const int MaxDays = 36500;

    /// <summary>What a purge of <paramref name="days"/> days would delete among <paramref name="files"/>.</summary>
    public static (int Count, long Bytes) Preview(IReadOnlyList<LogFileInfo> files, int days, DateTimeOffset now)
    {
        var old = files.Where(file => LogDirectory.IsOlderThan(file.LastWriteUtc.UtcDateTime, days, now)).ToList();
        return (old.Count, old.Sum(file => file.Length));
    }
}
