// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;
using LyraEuropa.Diagnostics.Logs;

namespace LyraEuropa.Diagnostics.Api;

/// <summary>
/// The value a screen polls to know when to read again, without listing the files: it changes when a log file of the
/// folder changes (<see cref="ILogChanges"/>, throttled there), when the API changes the rules or purges, when the
/// default rules file is written, and with the process. Built on the first request of the API, so a host that never
/// calls it watches nothing.
/// </summary>
internal sealed class LogsApiVersion : IDisposable
{
    private readonly ILogChanges _changes;
    private readonly LogDirectory _directory;
    private readonly string _instance = Guid.NewGuid().ToString("N")[..8];
    private long _count;

    public LogsApiVersion(ILogChanges changes, LogDirectory directory)
    {
        _changes = changes;
        _directory = directory;
        _changes.Changed += OnChanged;
    }

    /// <summary>The current value: two reads of it are equal as long as nothing changed.</summary>
    public string Current => string.Create(CultureInfo.InvariantCulture,
        $"{_instance}.{Interlocked.Read(ref _count)}.{RulesWritten()}");

    /// <summary>Records a change the folder watcher does not see (a rule kept by the host's own store, say).</summary>
    public void Bump() => Interlocked.Increment(ref _count);

    public void Dispose() => _changes.Changed -= OnChanged;

    private long RulesWritten()
    {
        try
        {
            return File.GetLastWriteTimeUtc(_directory.RulesPath).Ticks;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Its date cannot be read at this moment. The value changes when it can again, so a screen reads once more.
            return 0;
        }
    }

    private void OnChanged(object? sender, EventArgs e) => Bump();
}
