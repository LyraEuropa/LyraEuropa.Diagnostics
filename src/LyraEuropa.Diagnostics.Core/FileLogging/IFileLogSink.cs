// SPDX-License-Identifier: EUPL-1.2
using Microsoft.Extensions.Logging;

namespace LyraEuropa.Diagnostics.FileLogging;

/// <summary>What a <see cref="FileLogger"/> needs from the provider that created it: the level gate, the external
/// scopes and the write. The loggers depend on this, never on the provider, so the two do not form a cycle.</summary>
internal interface IFileLogSink
{
    /// <summary>The scopes the host shares with its loggers, once it has given them.</summary>
    IExternalScopeProvider? Scopes { get; }

    /// <summary>Whether an entry at <paramref name="level"/> is written.</summary>
    bool IsEnabled(LogLevel level);

    /// <summary>Formats an entry on the caller's thread and queues its line.</summary>
    void Write<TState>(
        string category, LogLevel level, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter);
}
