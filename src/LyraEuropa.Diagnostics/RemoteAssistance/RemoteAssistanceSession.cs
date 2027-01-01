// SPDX-License-Identifier: EUPL-1.2
using System.Text.Json;

namespace LyraEuropa.Diagnostics.RemoteAssistance;

/// <summary>Where a session stands.</summary>
internal enum RemoteAssistanceState
{
    /// <summary>The user generated the code; nobody entered it yet.</summary>
    Pending,

    /// <summary>An assistant entered the code and sees the page.</summary>
    Active,

    /// <summary>Over: stopped, expired, replaced. Never comes back.</summary>
    Ended,
}

/// <summary>The page as the assistant sees it: the sanitized document and where the user stands in it.</summary>
/// <param name="Html">The complete, sanitized HTML document (sensitive values masked, no script).</param>
/// <param name="Url">The address of the user's page.</param>
/// <param name="Title">The title of the user's page.</param>
/// <param name="Width">The width of the user's window, in CSS pixels.</param>
/// <param name="Height">The height of the user's window, in CSS pixels.</param>
/// <param name="ScrollX">How far the user scrolled to the right, in CSS pixels.</param>
/// <param name="ScrollY">How far the user scrolled down, in CSS pixels.</param>
internal sealed record RemotePageView(string Html, string Url, string Title, int Width, int Height, int ScrollX, int ScrollY);

/// <summary>A page the user's browser sent, as it travels to the assistant's: in parts, each one asked for.</summary>
/// <param name="number">Its number within the session, from 1.</param>
/// <param name="view">The page.</param>
internal sealed class RemotePage(long number, RemotePageView view)
{
    private readonly Lazy<byte[]> _content = new(() => JsonSerializer.SerializeToUtf8Bytes(view, JsonSerializerOptions.Web));

    /// <summary>Its number within the session, from 1.</summary>
    public long Number { get; } = number;

    /// <summary>The page.</summary>
    public RemotePageView View { get; } = view;

    /// <summary>The page as JSON, written once and only when the assistant's browser asks for it.</summary>
    public byte[] Content => _content.Value;
}

/// <summary>What one side of a session is told about it.</summary>
/// <param name="State"><c>pending</c>, <c>active</c> or <c>ended</c>.</param>
/// <param name="UserName">The assisted user's name.</param>
/// <param name="ViewerName">The assistant's name, once the code was entered.</param>
/// <param name="ExpiresAt">When the code (pending) or the session (active) expires.</param>
/// <param name="PageRefused"><see langword="true"/> while the latest page of the user could not be shown (too
/// large, malformed) or was kept back by their browser: the assistant sees an older one, or none. Left out otherwise.</param>
/// <param name="Reason">Why it ended, one of the <c>Reason*</c> constants of <see cref="RemoteAssistanceJournalEntry"/>.</param>
internal sealed record RemoteAssistanceStatus(string State, string UserName, string? ViewerName, DateTimeOffset? ExpiresAt, string? Reason, bool? PageRefused = null);

/// <summary>
/// One remote assistance session, from the code to its end. Its state changes only under the lock of
/// <see cref="RemoteAssistanceService"/>; the waits of the two streams read it under its own lock.
/// </summary>
internal sealed class RemoteAssistanceSession(string id, RemoteAssistanceParticipant user, byte[] code, DateTimeOffset codeExpiresAt)
{
    private static readonly TimeSpan SnapshotWindow = TimeSpan.FromMinutes(1);

    private readonly Lock _signal = new();
    private readonly Queue<DateTimeOffset> _snapshots = new();
    private TaskCompletionSource _changed = NewSignal();
    private long _version;
    private long _pages;
    private RemotePage? _newest;
    private RemotePage? _sending;

    /// <summary>The session's identifier: 128 random bits, unguessable, never a code.</summary>
    public string Id { get; } = id;

    /// <summary>The assisted user, who generated the code.</summary>
    public RemoteAssistanceParticipant User { get; } = user;

    /// <summary>The code's ASCII digits, compared in constant time; cleared once it was entered or withdrawn.</summary>
    public byte[] Code { get; private set; } = code;

    /// <summary>When the code expires.</summary>
    public DateTimeOffset CodeExpiresAt { get; } = codeExpiresAt;

    /// <summary>The assistant, once the code was entered.</summary>
    public RemoteAssistanceParticipant? Viewer { get; private set; }

    /// <summary>When the session ends at the latest, once the code was entered.</summary>
    public DateTimeOffset? EndsAt { get; private set; }

    /// <summary>When the user's browser last gave a sign of life in the running session, or when the session started.</summary>
    public DateTimeOffset UserSeenAt { get; private set; }

    /// <summary>Where the session stands.</summary>
    public RemoteAssistanceState State { get; private set; } = RemoteAssistanceState.Pending;

    /// <summary>Why it ended.</summary>
    public string? EndReason { get; private set; }

    /// <summary>The latest page the user's browser sent, <see langword="null"/> before the first one.</summary>
    public RemotePageView? Page => _newest?.View;

    /// <summary>Whether the latest page of the user was refused, or kept back by their browser: <see cref="Page"/> is an older one, or none.</summary>
    public bool PageRefused { get; private set; }

    /// <summary>Grows at every change; a stream sends again when it moved.</summary>
    public long Version
    {
        get
        {
            lock (_signal)
                return _version;
        }
    }

    /// <summary>The code was entered at <paramref name="now"/>: the assistant sees the page until <paramref name="endsAt"/>.</summary>
    public void Start(RemoteAssistanceParticipant viewer, DateTimeOffset now, DateTimeOffset endsAt)
    {
        Viewer = viewer;
        UserSeenAt = now;
        EndsAt = endsAt;
        State = RemoteAssistanceState.Active;
        ClearCode();
        Changed();
    }

    /// <summary>The user's browser gave a sign of life. Nobody is told: nothing changed for them.</summary>
    public void SeeUser(DateTimeOffset now) => UserSeenAt = now;

    /// <summary>The session is over, for <paramref name="reason"/>.</summary>
    public void End(string reason)
    {
        State = RemoteAssistanceState.Ended;
        EndReason = reason;
        _newest = null;
        _sending = null;
        ClearCode();
        Changed();
    }

    /// <summary>
    /// Counts a page the user's browser is about to send, unless <paramref name="perMinute"/> pages were already counted
    /// within the minute before <paramref name="now"/>: <see langword="false"/> then, and nothing is counted. Called
    /// under the lock of <see cref="RemoteAssistanceService"/>.
    /// </summary>
    public bool TryCountSnapshot(DateTimeOffset now, int perMinute)
    {
        while (_snapshots.Count > 0 && now - _snapshots.Peek() >= SnapshotWindow)
            _snapshots.Dequeue();
        if (_snapshots.Count >= perMinute)
            return false;
        _snapshots.Enqueue(now);
        return true;
    }

    /// <summary>The user's browser sent a new page.</summary>
    public void Show(RemotePageView page)
    {
        _newest = new RemotePage(++_pages, page);
        PageRefused = false;
        Changed();
    }

    /// <summary>
    /// What the assistant's browser, which has the first <paramref name="received"/> bytes of the page <paramref name="number"/>,
    /// is to receive next: that same page until it has it whole, though newer ones came, so that a page always arrives over a slow
    /// link; then the newest one, those in between are never sent. <see langword="null"/> when it has the newest one. Called under
    /// the lock of <see cref="RemoteAssistanceService"/>.
    /// </summary>
    public RemotePage? NextPage(long number, int received)
    {
        if (_sending is { } sending && sending.Number == number && received < sending.Content.Length)
            return sending;
        if (_newest?.Number == number)
            return null;
        _sending = _newest;
        return _sending;
    }

    /// <summary>The user's latest page could not be shown, or was not sent: <see langword="false"/> when the previous one could
    /// not either, and nothing changes then.</summary>
    public bool RefusePage()
    {
        if (PageRefused)
            return false;
        PageRefused = true;
        Changed();
        return true;
    }

    /// <summary>What a side of the session is told.</summary>
    public RemoteAssistanceStatus Status() => new(
        State.ToString().ToLowerInvariant(),
        User.DisplayName,
        Viewer?.DisplayName,
        State switch
        {
            RemoteAssistanceState.Pending => CodeExpiresAt,
            RemoteAssistanceState.Active => EndsAt,
            _ => null,
        },
        EndReason,
        State == RemoteAssistanceState.Active && PageRefused ? true : null);

    /// <summary>
    /// Completes when the session changed after <paramref name="seenVersion"/>, or after <paramref name="timeout"/>
    /// (so a stream can send a keep-alive), whichever comes first.
    /// </summary>
    public Task WaitForChangeAsync(long seenVersion, TimeSpan timeout, TimeProvider clock, CancellationToken cancellationToken)
    {
        Task changed;
        lock (_signal)
        {
            if (_version != seenVersion)
                return Task.CompletedTask;
            changed = _changed.Task;
        }

        return Task.WhenAny(changed, Task.Delay(timeout, clock, cancellationToken));
    }

    private void ClearCode()
    {
        Array.Clear(Code);
        Code = [];
    }

    private void Changed()
    {
        TaskCompletionSource previous;
        lock (_signal)
        {
            _version++;
            previous = _changed;
            _changed = NewSignal();
        }

        previous.TrySetResult();
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
