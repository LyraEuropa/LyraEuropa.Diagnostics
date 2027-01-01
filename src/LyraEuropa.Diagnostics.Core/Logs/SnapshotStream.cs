// SPDX-License-Identifier: EUPL-1.2
namespace LyraEuropa.Diagnostics.Logs;

/// <summary>
/// The bytes <paramref name="source"/> holds now, and no more, read without copying them first: the host's sink keeps
/// appending to a log file while it is read (<see cref="LogFileReader.CopySnapshotAsync"/> does the same for a copy).
/// Disposing it disposes the source.
/// </summary>
internal sealed class SnapshotStream(Stream source) : Stream
{
    private long _remaining = source.Length - source.Position;

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count) => Counted(source.Read(buffer, offset, Bounded(count)));

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
        Counted(await source.ReadAsync(buffer[..Bounded(buffer.Length)], cancellationToken));

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            source.Dispose();
        base.Dispose(disposing);
    }

    private int Bounded(int count) => (int)Math.Min(count, _remaining);

    private int Counted(int read)
    {
        _remaining -= read;
        return read;
    }
}
