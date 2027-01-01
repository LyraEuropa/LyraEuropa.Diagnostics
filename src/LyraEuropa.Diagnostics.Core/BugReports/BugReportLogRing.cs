// SPDX-License-Identifier: EUPL-1.2
using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace LyraEuropa.Diagnostics.BugReports;

/// <summary>A warning or error the server logged, as a bug report carries it.</summary>
/// <param name="Timestamp">When it was logged, in UTC.</param>
/// <param name="Level">Its level.</param>
/// <param name="Category">The logger's category.</param>
/// <param name="Message">The formatted message (at most 2,000 characters).</param>
/// <param name="Exception">The exception's text (at most 8,000 characters), or null.</param>
/// <param name="TraceId">The trace id of the activity in progress when it was logged, or null.</param>
public sealed record RecentLogEntry(DateTimeOffset Timestamp, LogLevel Level, string Category, string Message, string? Exception, string? TraceId);

/// <summary>
/// A logger provider that keeps the last warnings and errors of the process in memory (a ring of
/// <see cref="BugReportOptions.RecentLogCapacity"/> entries), so a bug report carries them even when the host writes no
/// log file. It sees every category the host's logging lets through at Warning and above, unhandled exceptions included
/// (ASP.NET Core and Blazor log them as errors). Entries are process-wide: a log entry carries no user, so the report
/// marks those sharing a trace id with the user's failed calls rather than pretending to filter by user.
/// </summary>
public sealed class BugReportLogRing : ILoggerProvider
{
    private readonly Lock _gate = new();
    private readonly RecentLogEntry?[] _entries;
    private readonly TimeProvider _time;
    private int _next;
    private int _count;

    /// <summary>Creates the ring with the capacity of <paramref name="options"/>.</summary>
    /// <param name="options">The bug report options.</param>
    /// <param name="time">The clock the entries are dated with.</param>
    public BugReportLogRing(IOptions<BugReportOptions> options, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(options);
        _entries = new RecentLogEntry?[Math.Max(1, options.Value.RecentLogCapacity)];
        _time = time ?? TimeProvider.System;
    }

    /// <summary>Records one entry, dropping the oldest when the ring is full.</summary>
    /// <param name="entry">The entry.</param>
    public void Add(RecentLogEntry entry)
    {
        lock (_gate)
        {
            _entries[_next] = entry;
            _next = (_next + 1) % _entries.Length;
            _count = Math.Min(_count + 1, _entries.Length);
        }
    }

    /// <summary>The entries logged at or after <paramref name="since"/>, oldest first.</summary>
    /// <param name="since">The earliest instant kept.</param>
    public IReadOnlyList<RecentLogEntry> Since(DateTimeOffset since)
    {
        lock (_gate)
        {
            var result = new List<RecentLogEntry>(_count);
            var start = (_next - _count + _entries.Length) % _entries.Length;
            for (var i = 0; i < _count; i++)
            {
                if (_entries[(start + i) % _entries.Length] is { } entry && entry.Timestamp >= since)
                    result.Add(entry);
            }
            return result;
        }
    }

    /// <inheritdoc />
    public ILogger CreateLogger(string categoryName) => new RingLogger(Add, _time, categoryName);

    /// <inheritdoc />
    public void Dispose()
    {
        // Nothing to release: the ring is plain memory.
    }

    private sealed class RingLogger(Action<RecentLogEntry> add, TimeProvider time, string category) : ILogger
    {
        private const int MaxMessage = 2000;
        private const int MaxException = 8000;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning && logLevel != LogLevel.None;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel))
                return;
            ArgumentNullException.ThrowIfNull(formatter);
            var message = BugReportRedactor.RedactText(Cut(formatter(state, exception) ?? "", MaxMessage));
            var error = exception is null ? null : BugReportRedactor.RedactText(Cut(exception.ToString(), MaxException));
            var trace = Activity.Current is { } activity && activity.TraceId != default ? activity.TraceId.ToHexString() : null;
            add(new RecentLogEntry(time.GetUtcNow(), logLevel, category, message, error, trace));
        }

        private static string Cut(string text, int max) => text.Length <= max ? text : text[..max] + "…";
    }
}
