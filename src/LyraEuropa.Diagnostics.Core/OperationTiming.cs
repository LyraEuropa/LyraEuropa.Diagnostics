// SPDX-License-Identifier: EUPL-1.2
namespace LyraEuropa.Diagnostics;

/// <summary>
/// One operation being timed, from <see cref="RequestPerformanceRecorder.StartOperation"/> to <see cref="Dispose"/>,
/// on the recorder's clock. Disposing records it once; a second dispose records nothing.
/// </summary>
public sealed class OperationTiming : IDisposable
{
    private readonly Action<string, long, bool> _record;
    private readonly long _startedAt;
    private int _ended;
    private volatile bool _failed;

    /// <summary>Starts the scope; <paramref name="record"/> records the operation when the scope is disposed.</summary>
    /// <param name="record">Records the operation: its name, its start timestamp and whether it succeeded.</param>
    /// <param name="name">The operation's name.</param>
    /// <param name="startedAt">The timestamp, on the recorder's clock, at which the operation started.</param>
    internal OperationTiming(Action<string, long, bool> record, string name, long startedAt)
    {
        _record = record;
        Name = name;
        _startedAt = startedAt;
    }

    /// <summary>The operation's name, as given to <see cref="RequestPerformanceRecorder.StartOperation"/>.</summary>
    public string Name { get; }

    /// <summary>Marks the operation failed: it is recorded so when the scope is disposed.</summary>
    public void Fail() => _failed = true;

    /// <summary>Records the operation, with the time elapsed since it started; only the first call records.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _ended, 1) != 0) return;
        _record(Name, _startedAt, !_failed);
    }
}
