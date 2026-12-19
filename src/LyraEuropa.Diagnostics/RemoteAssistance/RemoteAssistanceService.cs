// SPDX-License-Identifier: EUPL-1.2
using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace LyraEuropa.Diagnostics.RemoteAssistance;

/// <summary>What became of a code generation.</summary>
internal enum IssueOutcome
{
    /// <summary>The code was generated.</summary>
    Issued,

    /// <summary>The user generated too many codes within the window.</summary>
    TooManyCodes,

    /// <summary>Too many codes are waiting, all users together.</summary>
    TooManyPending,
}

/// <summary>What became of a code an assistant entered.</summary>
internal enum RedeemOutcome
{
    /// <summary>The code was right: the session started.</summary>
    Started,

    /// <summary>The code is wrong, expired, already used or of another tenant (the assistant is not told which).</summary>
    Rejected,

    /// <summary>Too many wrong codes: the attempt was refused without being checked.</summary>
    Refused,
}

/// <summary>Whether a page the user's browser is sending may be read at all.</summary>
internal enum SnapshotAdmission
{
    /// <summary>The session runs and has not sent too many pages: the page may be read.</summary>
    Admitted,

    /// <summary>No session of this user has this identifier.</summary>
    NotFound,

    /// <summary>The session waits for its code or is over: nobody may see the page.</summary>
    NotActive,

    /// <summary>The session sent <see cref="RemoteAssistanceOptions.MaxSnapshotsPerMinute"/> pages within the last
    /// minute.</summary>
    Throttled,
}

/// <summary>What became of a page the user's browser sent.</summary>
internal enum PublishOutcome
{
    /// <summary>The assistant sees it.</summary>
    Shown,

    /// <summary>No session of this user has this identifier.</summary>
    NotFound,

    /// <summary>The session waits for its code or is over: nobody may see the page.</summary>
    NotActive,
}

/// <summary>
/// The remote assistance sessions of this application instance, in memory: code generation, entry, the limits on
/// wrong codes, the stop by either side, the expiry, and the journal of each step. Thread-safe.
/// <para>
/// The codes are six digits drawn from a cryptographic generator, compared in constant time against every waiting
/// code, used once, valid <see cref="RemoteAssistanceOptions.CodeLifetime"/>, accepted only from an assistant of the
/// user's tenant. The sessions live in this process: an application served by several instances must route a session's
/// requests to one of them (sticky sessions).
/// </para>
/// </summary>
internal sealed partial class RemoteAssistanceService : IDisposable
{
    private const string AllViewers = "\0all";
    private const int CodeLength = 6;
    private static readonly TimeSpan SweepPeriod = TimeSpan.FromSeconds(15);

    private readonly Lock _gate = new();
    private readonly Dictionary<string, RemoteAssistanceSession> _sessions = new(StringComparer.Ordinal);
    private readonly RemoteAssistanceOptions _options;
    private readonly IRemoteAssistanceJournal _journal;
    private readonly TimeProvider _clock;
    private readonly SlidingWindowCounter _failures;
    private readonly SlidingWindowCounter _issued;
    private readonly ITimer _sweeper;
    private readonly ILogger _logger;

    public RemoteAssistanceService(IOptions<RemoteAssistanceOptions> options, IRemoteAssistanceJournal journal, TimeProvider clock,
        ILogger<RemoteAssistanceService>? logger = null)
    {
        _options = options.Value;
        _journal = journal;
        _clock = clock;
        _logger = logger ?? NullLogger<RemoteAssistanceService>.Instance;
        _failures = new SlidingWindowCounter(_options.AttemptWindow);
        _issued = new SlidingWindowCounter(_options.AttemptWindow);
        // Expired codes and sessions are also ended at every call; the timer journals those nobody touches anymore.
        _sweeper = clock.CreateTimer(static state => ((RemoteAssistanceService)state!).Sweep(), this, SweepPeriod, SweepPeriod);
    }

    /// <summary>The settings in force.</summary>
    public RemoteAssistanceOptions Options => _options;

    /// <summary>The clock of the sessions.</summary>
    public TimeProvider Clock => _clock;

    /// <summary>
    /// Generates a code for <paramref name="user"/>, their consent to be assisted. Any session of theirs still waiting
    /// or running is ended first (replaced): the user keeps one at a time.
    /// </summary>
    public (IssueOutcome Outcome, RemoteAssistanceSession? Session, string? Code) Issue(RemoteAssistanceParticipant user)
    {
        ArgumentNullException.ThrowIfNull(user);
        var entries = new List<RemoteAssistanceJournalEntry>();
        (IssueOutcome, RemoteAssistanceSession?, string?) result;
        lock (_gate)
        {
            var now = _clock.GetUtcNow();
            ExpireLocked(now, entries);
            var userKey = Key(user);
            if (_issued.Count(userKey, now) >= _options.MaxCodesPerUser)
                result = (IssueOutcome.TooManyCodes, null, null);
            else
            {
                foreach (var previous in _sessions.Values.Where(session => session.User.IsSamePerson(user)).ToList())
                    EndLocked(previous, JournalReason.Replaced, now, entries);
                if (_sessions.Values.Count(session => session.State == RemoteAssistanceState.Pending) >= _options.MaxPendingCodes)
                    result = (IssueOutcome.TooManyPending, null, null);
                else
                {
                    var code = NewCodeLocked();
                    var session = new RemoteAssistanceSession(NewSessionId(), user, Encoding.ASCII.GetBytes(code), now + _options.CodeLifetime);
                    _sessions.Add(session.Id, session);
                    _issued.Add(userKey, now);
                    entries.Add(Entry(RemoteAssistanceEvent.CodeIssued, now, session, null));
                    result = (IssueOutcome.Issued, session, code);
                }
            }
        }

        Record(entries);
        return result;
    }

    /// <summary>
    /// An assistant enters <paramref name="code"/>. The right code of a user of the same tenant starts the session and
    /// can never be entered again; anything else counts as a wrong code, and too many wrong codes within the window
    /// (for this assistant, or for all) refuse every attempt without checking it.
    /// </summary>
    public (RedeemOutcome Outcome, RemoteAssistanceSession? Session) Redeem(RemoteAssistanceParticipant viewer, string? code)
    {
        ArgumentNullException.ThrowIfNull(viewer);
        var entries = new List<RemoteAssistanceJournalEntry>();
        (RedeemOutcome, RemoteAssistanceSession?) result;
        lock (_gate)
        {
            var now = _clock.GetUtcNow();
            ExpireLocked(now, entries);
            var viewerKey = Key(viewer);
            string? refusal = _failures.Count(viewerKey, now) >= _options.MaxFailedAttemptsPerViewer
                ? RemoteAssistanceJournalEntry.ReasonViewerLockedOut
                : _failures.Count(AllViewers, now) >= _options.MaxFailedAttemptsTotal
                    ? RemoteAssistanceJournalEntry.ReasonTooManyAttempts
                    : null;
            if (refusal is not null)
            {
                entries.Add(new RemoteAssistanceJournalEntry(RemoteAssistanceEvent.AttemptRefused, now, null, null, viewer.Id, refusal));
                result = (RedeemOutcome.Refused, null);
            }
            else
            {
                var match = FindPendingLocked(code);
                if (match is not null && string.Equals(match.User.Tenant, viewer.Tenant, StringComparison.Ordinal))
                {
                    match.Start(viewer, now + _options.SessionLifetime);
                    entries.Add(Entry(RemoteAssistanceEvent.SessionStarted, now, match, null));
                    result = (RedeemOutcome.Started, match);
                }
                else
                {
                    _failures.Add(viewerKey, now);
                    _failures.Add(AllViewers, now);
                    entries.Add(match is null
                        ? new RemoteAssistanceJournalEntry(RemoteAssistanceEvent.CodeRejected, now, null, null, viewer.Id, RemoteAssistanceJournalEntry.ReasonUnknownCode)
                        : new RemoteAssistanceJournalEntry(RemoteAssistanceEvent.CodeRejected, now, match.Id, match.User.Id, viewer.Id, RemoteAssistanceJournalEntry.ReasonOtherTenant));
                    result = (RedeemOutcome.Rejected, null);
                }
            }
        }

        Record(entries);
        return result;
    }

    /// <summary>
    /// <paramref name="participant"/> stops the session: the user (a waiting code is withdrawn, a running session ends)
    /// or the assistant. <see langword="false"/> when the session is unknown, over, or not theirs.
    /// </summary>
    public bool Stop(string sessionId, RemoteAssistanceParticipant participant)
    {
        ArgumentNullException.ThrowIfNull(participant);
        var entries = new List<RemoteAssistanceJournalEntry>();
        bool stopped;
        lock (_gate)
        {
            var now = _clock.GetUtcNow();
            ExpireLocked(now, entries);
            var session = FindLocked(sessionId);
            var reason = session is null ? null
                : session.User.IsSamePerson(participant) ? JournalReason.ByUser
                : session.Viewer?.IsSamePerson(participant) == true ? JournalReason.ByViewer
                : null;
            stopped = reason is not null;
            if (stopped)
                EndLocked(session!, reason!, now, entries);
        }

        Record(entries);
        return stopped;
    }

    /// <summary>
    /// Decides, before the body of a page is read, whether <paramref name="user"/> may send one to the session
    /// <paramref name="sessionId"/>: it must be theirs and running, and have sent fewer than
    /// <see cref="RemoteAssistanceOptions.MaxSnapshotsPerMinute"/> pages within the last minute. An admitted page counts.
    /// </summary>
    public SnapshotAdmission AdmitSnapshot(string sessionId, RemoteAssistanceParticipant user)
    {
        ArgumentNullException.ThrowIfNull(user);
        var entries = new List<RemoteAssistanceJournalEntry>();
        SnapshotAdmission admission;
        lock (_gate)
        {
            var now = _clock.GetUtcNow();
            ExpireLocked(now, entries);
            var session = FindLocked(sessionId);
            admission = session is null || !session.User.IsSamePerson(user) ? SnapshotAdmission.NotFound
                : session.State != RemoteAssistanceState.Active ? SnapshotAdmission.NotActive
                : session.TryCountSnapshot(now, _options.MaxSnapshotsPerMinute) ? SnapshotAdmission.Admitted
                : SnapshotAdmission.Throttled;
        }

        Record(entries);
        return admission;
    }

    /// <summary>The user's browser sends the page: kept for the assistant only while the session runs.</summary>
    public PublishOutcome Publish(string sessionId, RemoteAssistanceParticipant user, RemotePageView page)
    {
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(page);
        var entries = new List<RemoteAssistanceJournalEntry>();
        PublishOutcome outcome;
        lock (_gate)
        {
            ExpireLocked(_clock.GetUtcNow(), entries);
            var session = FindLocked(sessionId);
            if (session is null || !session.User.IsSamePerson(user))
                outcome = PublishOutcome.NotFound;
            else if (session.State != RemoteAssistanceState.Active)
                outcome = PublishOutcome.NotActive;
            else
            {
                session.Show(page);
                outcome = PublishOutcome.Shown;
            }
        }

        Record(entries);
        return outcome;
    }

    /// <summary>The session <paramref name="sessionId"/> when <paramref name="user"/> is its user, else <see langword="null"/>.</summary>
    public RemoteAssistanceSession? FindForUser(string sessionId, RemoteAssistanceParticipant user) =>
        Find(sessionId, session => session.User.IsSamePerson(user));

    /// <summary>The running session <paramref name="sessionId"/> when <paramref name="viewer"/> is its assistant, else
    /// <see langword="null"/>.</summary>
    public RemoteAssistanceSession? FindForViewer(string sessionId, RemoteAssistanceParticipant viewer) =>
        Find(sessionId, session => session.Viewer?.IsSamePerson(viewer) == true);

    /// <summary>Ends the codes and sessions past their lifetime, and journals them. Runs on a timer, outside any
    /// request: a journal that throws is logged, never thrown, so it cannot bring the process down.</summary>
    public void Sweep()
    {
        var entries = new List<RemoteAssistanceJournalEntry>();
        lock (_gate)
        {
            var now = _clock.GetUtcNow();
            ExpireLocked(now, entries);
            _failures.Prune(now);
            _issued.Prune(now);
        }

        RecordOutsideRequest(entries);
    }

    /// <summary>The application stops: every session still waiting or running ends, journaled (a journal that throws is
    /// logged, never thrown, so the shutdown goes on).</summary>
    public void Dispose()
    {
        _sweeper.Dispose();
        var entries = new List<RemoteAssistanceJournalEntry>();
        lock (_gate)
        {
            var now = _clock.GetUtcNow();
            foreach (var session in _sessions.Values.ToList())
                EndLocked(session, RemoteAssistanceJournalEntry.ReasonShutdown, now, entries);
        }

        RecordOutsideRequest(entries);
    }

    private RemoteAssistanceSession? Find(string sessionId, Func<RemoteAssistanceSession, bool> belongs)
    {
        var entries = new List<RemoteAssistanceJournalEntry>();
        RemoteAssistanceSession? found;
        lock (_gate)
        {
            ExpireLocked(_clock.GetUtcNow(), entries);
            found = FindLocked(sessionId) is { } session && belongs(session) ? session : null;
        }

        Record(entries);
        return found;
    }

    private RemoteAssistanceSession? FindLocked(string? sessionId) =>
        sessionId is not null && _sessions.TryGetValue(sessionId, out var session) ? session : null;

    /// <summary>
    /// The waiting session whose code is <paramref name="code"/>. Every waiting code is compared, in constant time,
    /// whatever matched before: the time taken never tells which codes exist.
    /// </summary>
    private RemoteAssistanceSession? FindPendingLocked(string? code)
    {
        var candidate = new byte[CodeLength];
        var wellFormed = code is { Length: CodeLength } && code.All(char.IsAsciiDigit);
        if (wellFormed)
            Encoding.ASCII.GetBytes(code!, candidate);
        RemoteAssistanceSession? match = null;
        foreach (var session in _sessions.Values)
        {
            if (session.State != RemoteAssistanceState.Pending)
                continue;
            if (CryptographicOperations.FixedTimeEquals(candidate, session.Code) && wellFormed)
                match = session;
        }

        return match;
    }

    private void ExpireLocked(DateTimeOffset now, List<RemoteAssistanceJournalEntry> entries)
    {
        foreach (var session in _sessions.Values.ToList())
        {
            var expired = session.State == RemoteAssistanceState.Pending ? now >= session.CodeExpiresAt : now >= session.EndsAt;
            if (expired)
                EndLocked(session, RemoteAssistanceJournalEntry.ReasonExpired, now, entries);
        }
    }

    private void EndLocked(RemoteAssistanceSession session, string reason, DateTimeOffset now, List<RemoteAssistanceJournalEntry> entries)
    {
        var started = session.State == RemoteAssistanceState.Active;
        session.End(reason);
        _sessions.Remove(session.Id);
        entries.Add(Entry(started ? RemoteAssistanceEvent.SessionEnded : RemoteAssistanceEvent.CodeWithdrawn, now, session, reason));
    }

    /// <summary>Six digits from the cryptographic generator, different from every code waiting.</summary>
    private string NewCodeLocked()
    {
        while (true)
        {
            var code = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6", System.Globalization.CultureInfo.InvariantCulture);
            var bytes = Encoding.ASCII.GetBytes(code);
            if (!_sessions.Values.Any(session => CryptographicOperations.FixedTimeEquals(bytes, session.Code)))
                return code;
        }
    }

    private static string NewSessionId() => Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(16));

    private static string Key(RemoteAssistanceParticipant participant) => $"{participant.Tenant}\0{participant.Id}";

    private static RemoteAssistanceJournalEntry Entry(RemoteAssistanceEvent kind, DateTimeOffset at, RemoteAssistanceSession session, string? reason) =>
        new(kind, at, session.Id, session.User.Id, session.Viewer?.Id, reason);

    private void Record(List<RemoteAssistanceJournalEntry> entries)
    {
        foreach (var entry in entries)
            _journal.Record(entry);
    }

    /// <summary>Journals entries no request waits for (the timer, the shutdown): each failure is logged with the entry
    /// it lost, and the next entries are still offered to the journal.</summary>
    private void RecordOutsideRequest(List<RemoteAssistanceJournalEntry> entries)
    {
        foreach (var entry in entries)
        {
            try
            {
                _journal.Record(entry);
            }
            catch (Exception exception)
            {
                JournalFailed(_logger, exception, entry.Event, entry.SessionId, entry.Reason);
            }
        }
    }

    [LoggerMessage(EventId = 2, Level = LogLevel.Error, Message = "The remote assistance journal failed to record {Event} of session {SessionId} (reason {Reason}); the entry is lost")]
    private static partial void JournalFailed(ILogger logger, Exception exception, RemoteAssistanceEvent @event, string? sessionId, string? reason);

    private static class JournalReason
    {
        public const string Replaced = RemoteAssistanceJournalEntry.ReasonReplaced;
        public const string ByUser = RemoteAssistanceJournalEntry.ReasonStoppedByUser;
        public const string ByViewer = RemoteAssistanceJournalEntry.ReasonStoppedByViewer;
    }
}
