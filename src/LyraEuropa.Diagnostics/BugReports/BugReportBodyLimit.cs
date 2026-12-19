// SPDX-License-Identifier: EUPL-1.2
namespace LyraEuropa.Diagnostics.BugReports;

/// <summary>
/// A request body read through a byte budget: reading past <c>limit</c> bytes throws
/// <see cref="BugReportBodyTooLargeException"/>, so a body sent without a <c>Content-Length</c> (chunked) is refused
/// with 413 like one that announces its size, instead of failing as a malformed form.
/// </summary>
/// <param name="inner">The request's body.</param>
/// <param name="limit">The most bytes the body may hold.</param>
internal sealed class BugReportBodyLimit(Stream inner, long limit) : Stream
{
    private long _read;

    /// <inheritdoc />
    public override bool CanRead => true;

    /// <inheritdoc />
    public override bool CanSeek => false;

    /// <inheritdoc />
    public override bool CanWrite => false;

    /// <inheritdoc />
    public override long Length => throw new NotSupportedException();

    /// <inheritdoc />
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    /// <inheritdoc />
    public override int Read(byte[] buffer, int offset, int count) => Count(inner.Read(buffer, offset, count));

    /// <inheritdoc />
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    /// <inheritdoc />
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
        Count(await inner.ReadAsync(buffer, cancellationToken));

    private int Count(int read)
    {
        _read += read;
        if (_read > limit)
            throw new BugReportBodyTooLargeException(limit);
        return read;
    }

    /// <inheritdoc />
    public override void Flush() => inner.Flush();

    /// <inheritdoc />
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    /// <inheritdoc />
    public override void SetLength(long value) => throw new NotSupportedException();

    /// <inheritdoc />
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

/// <summary>The request body went past its byte budget.</summary>
/// <param name="limit">The budget, in bytes.</param>
internal sealed class BugReportBodyTooLargeException(long limit)
    : IOException($"The request body is larger than {limit} bytes.");
