// SPDX-License-Identifier: EUPL-1.2
using System.Text;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;

namespace LyraEuropa.Diagnostics.FileLogging;

/// <summary>A formatted line and the instant of its entry, which picks the day's file.</summary>
internal readonly record struct QueuedLine(DateTimeOffset Timestamp, string Json);

/// <summary>
/// The file side of the logger: a bounded queue drained by one background task into the day's file, rolled to the
/// next numbered file above the size cap, plus the hourly deletion of the old files. Enqueuing never blocks and a
/// write failure never reaches the caller: what could not be queued or written is counted, then reported by one
/// warning line once a write succeeds again.
/// <para>The count after a failed flush or close is an upper bound: the stream may already have written part of the
/// buffered lines it counts. Lines still queued when <see cref="Dispose"/> stops waiting (five seconds) are neither
/// written nor counted.</para>
/// </summary>
internal sealed class LogFileWriter : IDisposable
{
    /// <summary>The <c>SourceContext</c> of the warning that reports dropped entries: the full name of the provider, named
    /// here by text so the writer does not depend on the provider that owns it.</summary>
    internal const string SourceContext = "LyraEuropa.Diagnostics.FileLogging.FileLoggerProvider";

    /// <summary>The most lines written in one pass, so the report, the flush and the retention run under sustained load.</summary>
    internal const int MaxBatch = 1024;

    private static readonly TimeSpan RetentionPeriod = TimeSpan.FromHours(1);
    private static readonly TimeSpan DisposeTimeout = TimeSpan.FromSeconds(5);
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);

    private readonly Channel<QueuedLine> _queue;
    private readonly string _directory;
    private readonly LogFileNames _names;
    private readonly long _maxFileBytes;
    private readonly int _retentionDays;
    private readonly TimeProvider _time;
    private readonly Task _drain;
    private readonly Func<string, FileStream> _openFile;
    private readonly Action<string> _deleteFile;
    private readonly Func<string, string, IEnumerable<string>> _listFiles;
    private long _dropped;
    private int _disposed;
    private FileStream? _stream;
    private int _unflushed;
    private DateOnly _day;
    private int _index;
    private DateTimeOffset? _lastRetention;

    // openFile, deleteFile and listFiles are the tests' seams: they open the file to append to, delete an old file and
    // list the folder, so a test can hand over a stream that fails on flush or dispose, or a deletion or a listing that
    // fails on any platform.
    public LogFileWriter(
        string directory, LogFileNames names, FileLoggingOptions options, TimeProvider time, Task drainGate,
        Func<string, FileStream>? openFile = null, Action<string>? deleteFile = null,
        Func<string, string, IEnumerable<string>>? listFiles = null)
    {
        _openFile = openFile ?? OpenAppend;
        _deleteFile = deleteFile ?? File.Delete;
        _listFiles = listFiles ?? Directory.EnumerateFiles;
        _directory = directory;
        _names = names;
        _maxFileBytes = options.MaxFileBytes;
        _retentionDays = options.RetentionDays;
        _time = time;
        _queue = Channel.CreateBounded<QueuedLine>(new BoundedChannelOptions(options.QueueCapacity)
        {
            SingleReader = true,
            FullMode = BoundedChannelFullMode.Wait,
        });
        _drain = Task.Run(() => DrainAsync(drainGate));
    }

    /// <summary>Queues <paramref name="json"/> without waiting; a full or closed queue counts it as dropped.</summary>
    public void Enqueue(DateTimeOffset timestamp, string json)
    {
        if (!_queue.Writer.TryWrite(new QueuedLine(timestamp, json)))
            CountDropped();
    }

    /// <summary>Counts an entry that will never be written.</summary>
    public void CountDropped() => Interlocked.Increment(ref _dropped);

    /// <summary>
    /// Closes the queue and waits, at most five seconds, for the queued lines to be written; what is still queued
    /// after that is neither written nor counted.
    /// </summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
            return;
        _queue.Writer.TryComplete();
        _drain.Wait(DisposeTimeout);
    }

    private async Task DrainAsync(Task gate)
    {
        await gate.ConfigureAwait(false);
        var reader = _queue.Reader;
        try
        {
            while (await reader.WaitToReadAsync().ConfigureAwait(false))
            {
                // A bounded batch, so a queue that never empties still gets its report, flush and retention.
                for (var written = 0; written < MaxBatch && reader.TryRead(out var line); written++)
                {
                    if (!TryWrite(line))
                        CountDropped();
                }
                ReportDropped();
                TryFlush();
                ApplyRetention();
            }
        }
        finally
        {
            CloseFile();
            // A count still pending (a warning that could not be written, a drop after the queue closed)
            // is reported now, or never: no drain pass follows.
            if (Volatile.Read(ref _dropped) > 0)
            {
                ReportDropped();
                CloseFile();
            }
        }
    }

    private void ReportDropped()
    {
        var dropped = Interlocked.Exchange(ref _dropped, 0);
        if (dropped == 0)
            return;
        const string Reason = " log entries were dropped: the write queue was full or the log file could not be written.";
        var now = _time.GetUtcNow();
        var state = new KeyValuePair<string, object?>[] { new("DroppedCount", dropped), new("{OriginalFormat}", "{DroppedCount}" + Reason) };
        var message = dropped.ToString(System.Globalization.CultureInfo.InvariantCulture) + Reason;
        var json = ClefFormatter.Format(new ClefEvent(now, LogLevel.Warning, SourceContext, default, message, null), state, null, null);
        // Still unwritable: the count waits for the next write that succeeds.
        if (!TryWrite(new QueuedLine(now, json)))
            Interlocked.Add(ref _dropped, dropped);
    }

    private bool TryWrite(QueuedLine line)
    {
        try
        {
            var bytes = Utf8.GetBytes(line.Json + "\n");
            StreamFor(DateOnly.FromDateTime(line.Timestamp.UtcDateTime), bytes.Length).Write(bytes);
            _unflushed++;
            return true;
        }
        catch (Exception)
        {
            // A full disk, a missing permission, a folder turned into a file: the logger never fails the
            // application; the file is reopened on the next line.
            CloseFile();
            return false;
        }
    }

    private FileStream StreamFor(DateOnly day, int length)
    {
        if (_stream is null || day != _day)
        {
            CloseFile();
            _day = day;
            _index = 0;
            Directory.CreateDirectory(_directory);
            _stream = Open();
        }
        // A line never splits: a file that cannot take it whole is continued in the next one, unless it is empty.
        while (_stream.Length > 0 && _stream.Length + length > _maxFileBytes)
        {
            CloseFile();
            _index++;
            _stream = Open();
        }
        return _stream;
    }

    private FileStream Open() => _openFile(Path.Combine(_directory, _names.For(_day, _index)));

    // Shared for reading and writing, so the logs page reads the file while it is written.
    private static FileStream OpenAppend(string path) => new(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);

    private void TryFlush()
    {
        try
        {
            _stream?.Flush();
            _unflushed = 0;
        }
        catch (Exception)
        {
            // The buffered lines are lost with the file handle, and counted; the next line reopens the file.
            CountUnflushedAsDropped();
            CloseFile();
        }
    }

    private void CloseFile()
    {
        try
        {
            _stream?.Dispose();
            _unflushed = 0;
        }
        catch (Exception)
        {
            // Disposing flushes: a disk that refuses it loses those lines, counted, never the application.
            CountUnflushedAsDropped();
        }
        _stream = null;
    }

    private void CountUnflushedAsDropped()
    {
        Interlocked.Add(ref _dropped, _unflushed);
        _unflushed = 0;
    }

    private void ApplyRetention()
    {
        var now = _time.GetUtcNow();
        if (_retentionDays == 0 || now - _lastRetention < RetentionPeriod)
            return;
        _lastRetention = now;
        var oldest = DateOnly.FromDateTime(now.UtcDateTime).AddDays(-_retentionDays);
        try
        {
            foreach (var path in _listFiles(_directory, _names.Prefix + "*.json"))
            {
                if (_names.TryGetDay(Path.GetFileName(path), out var day) && day < oldest)
                    TryDelete(path);
            }
        }
        catch (Exception exception)
        {
            // The folder is missing or unreadable: reported, and the next pass, an hour later, tries again.
            var error = Describe(exception, _directory, Path.GetFileName(Path.TrimEndingDirectorySeparator(_directory)));
            ReportRetentionFailure(
                "The log folder could not be listed to delete the old log files: " + error,
                [new("Error", error), new("{OriginalFormat}", "The log folder could not be listed to delete the old log files: {Error}")]);
        }
    }

    private void TryDelete(string path)
    {
        try
        {
            _deleteFile(path);
        }
        catch (Exception exception)
        {
            // Opened by a reader or read-only: reported, and kept until the next pass.
            var name = Path.GetFileName(path);
            var error = Describe(exception, path, name);
            ReportRetentionFailure(
                "The old log file " + name + " could not be deleted: " + error,
                [new("FileName", name), new("Error", error), new("{OriginalFormat}", "The old log file {FileName} could not be deleted: {Error}")]);
        }
    }

    /// <summary>
    /// Writes one warning line about a retention failure into the current file, with its rendered
    /// <paramref name="message"/> and its <paramref name="state"/> (the properties and their template). A warning
    /// that cannot be written is lost: reporting it would fail the same way.
    /// </summary>
    private void ReportRetentionFailure(string message, KeyValuePair<string, object?>[] state)
    {
        var now = _time.GetUtcNow();
        var json = ClefFormatter.Format(new ClefEvent(now, LogLevel.Warning, SourceContext, default, message, null), state, null, null);
        if (TryWrite(new QueuedLine(now, json)))
            TryFlush();
    }

    /// <summary>The exception's type and message, the full <paramref name="path"/> it may quote replaced by <paramref name="shown"/>.</summary>
    private static string Describe(Exception exception, string path, string shown) =>
        exception.GetType().Name + ": " + exception.Message.Replace(path, shown, StringComparison.OrdinalIgnoreCase);
}
