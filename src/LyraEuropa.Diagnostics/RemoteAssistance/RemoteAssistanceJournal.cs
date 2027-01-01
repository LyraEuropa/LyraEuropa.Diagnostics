// SPDX-License-Identifier: EUPL-1.2
using Microsoft.Extensions.Logging;

namespace LyraEuropa.Diagnostics.RemoteAssistance;

/// <summary>What happened in remote assistance.</summary>
public enum RemoteAssistanceEvent
{
    /// <summary>A user generated a code: their consent to be assisted.</summary>
    CodeIssued,

    /// <summary>A code nobody entered expired, or the user generated another one or cancelled it.</summary>
    CodeWithdrawn,

    /// <summary>An assistant entered a wrong, expired or foreign code.</summary>
    CodeRejected,

    /// <summary>An attempt was refused without being checked: too many wrong codes, for this assistant or for all.</summary>
    AttemptRefused,

    /// <summary>An assistant entered the right code: they now see the user's page.</summary>
    SessionStarted,

    /// <summary>A session ended (<see cref="RemoteAssistanceJournalEntry.Reason"/> says why).</summary>
    SessionEnded,
}

/// <summary>One line of the remote assistance journal: who, whom, when, and how it ended.</summary>
/// <param name="Event">What happened.</param>
/// <param name="At">When it happened.</param>
/// <param name="SessionId">The session, <see langword="null"/> for an attempt that matched none.</param>
/// <param name="UserId">The assisted user, <see langword="null"/> for an attempt that matched none.</param>
/// <param name="ViewerId">The assistant, <see langword="null"/> before a code was entered.</param>
/// <param name="Reason">Why a code or a session ended, or why an attempt was refused; <see langword="null"/>
/// otherwise. One of the <c>Reason*</c> constants of <see cref="RemoteAssistanceJournalEntry"/>.</param>
public sealed record RemoteAssistanceJournalEntry(
    RemoteAssistanceEvent Event,
    DateTimeOffset At,
    string? SessionId,
    string? UserId,
    string? ViewerId,
    string? Reason)
{
    /// <summary>The user stopped the session, or cancelled their code.</summary>
    public const string ReasonStoppedByUser = "stopped-by-user";

    /// <summary>The assistant stopped the session.</summary>
    public const string ReasonStoppedByViewer = "stopped-by-viewer";

    /// <summary>The code or the session reached the end of its lifetime.</summary>
    public const string ReasonExpired = "expired";

    /// <summary>The user's browser gave no sign of life for <see cref="RemoteAssistanceOptions.UserAbsenceTimeout"/>: the tab
    /// was closed, the user signed out, or the network was cut.</summary>
    public const string ReasonUserLeft = "user-left";

    /// <summary>The user generated a new code, which replaces the previous one.</summary>
    public const string ReasonReplaced = "replaced";

    /// <summary>The code matches none waiting.</summary>
    public const string ReasonUnknownCode = "unknown-code";

    /// <summary>The code belongs to another tenant than the assistant's.</summary>
    public const string ReasonOtherTenant = "other-tenant";

    /// <summary>The assistant entered too many wrong codes within the window.</summary>
    public const string ReasonViewerLockedOut = "viewer-locked-out";

    /// <summary>All assistants together entered too many wrong codes within the window.</summary>
    public const string ReasonTooManyAttempts = "too-many-attempts";

    /// <summary>The application stopped while the session ran.</summary>
    public const string ReasonShutdown = "shutdown";
}

/// <summary>
/// Where the remote assistance journal goes. The default writes each entry as a structured log event in the
/// <c>LyraEuropa.Diagnostics.RemoteAssistance</c> category (the file logger of this library keeps it with the other
/// logs); a host that keeps an audit table registers its own implementation before or after
/// <c>AddLyraRemoteAssistance()</c>.
/// </summary>
public interface IRemoteAssistanceJournal
{
    /// <summary>Records one entry. Called outside the lock of the sessions, after the change it describes. An exception
    /// thrown for an entry a request caused reaches that request (the change itself is already made); one thrown for an
    /// entry of the periodic expiry or of the shutdown is logged as an error with the entry it lost, and the following
    /// entries are still offered.</summary>
    /// <param name="entry">The entry.</param>
    void Record(RemoteAssistanceJournalEntry entry);
}

/// <summary>The default journal: one structured log event per entry.</summary>
internal sealed class LoggerRemoteAssistanceJournal(ILoggerFactory loggers) : IRemoteAssistanceJournal
{
    private static readonly Action<ILogger, RemoteAssistanceEvent, string?, string?, string?, string?, DateTimeOffset, Exception?> Step = At(LogLevel.Information);

    private static readonly Action<ILogger, RemoteAssistanceEvent, string?, string?, string?, string?, DateTimeOffset, Exception?> Refusal = At(LogLevel.Warning);

    private readonly ILogger _logger = loggers.CreateLogger("LyraEuropa.Diagnostics.RemoteAssistance");

    /// <inheritdoc />
    public void Record(RemoteAssistanceJournalEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        // A refused attempt is the only entry that signals an attack in progress: a warning, so it stands out.
        var log = entry.Event == RemoteAssistanceEvent.AttemptRefused ? Refusal : Step;
        log(_logger, entry.Event, entry.SessionId, entry.UserId, entry.ViewerId, entry.Reason, entry.At, null);
    }

    private static Action<ILogger, RemoteAssistanceEvent, string?, string?, string?, string?, DateTimeOffset, Exception?> At(LogLevel level) =>
        LoggerMessage.Define<RemoteAssistanceEvent, string?, string?, string?, string?, DateTimeOffset>(level, new EventId(1, "Log"),
            "Remote assistance {Event}: session {SessionId}, user {UserId}, viewer {ViewerId}, reason {Reason}, at {At:O}");
}
