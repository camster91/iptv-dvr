namespace Dvr.Host;

// Wrap the already decompressed HTTP content stream. The caller owns the input.
internal sealed class BoundedMetadataStream : Stream
{
    private readonly Stream input;
    private readonly long maximum;
    private readonly CancellationToken cancellation;
    private readonly TimeSpan idle;
    private ReadOnlyMemory<byte> prefix;
    private readonly long between;
    private long consumed, renewed, blank;

    internal BoundedMetadataStream(Stream input, long maximum, CancellationToken cancellation, TimeSpan? idle = null, ReadOnlyMemory<byte> prefix = default, long between = long.MaxValue)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maximum);
        this.input = input;
        this.maximum = maximum;
        this.cancellation = cancellation;
        this.idle = idle ?? TimeSpan.FromSeconds(20);
        this.prefix = prefix;
        this.between = between;
    }

    // The reader has let go of what it read so far. With "between" set, only what comes after counts,
    // so a file may be very long while no single part of it can fill the memory.
    internal void Renew() { renewed = consumed; blank = 0; }

    public override bool CanRead => input.CanRead;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => consumed; set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override int Read(byte[] buffer, int offset, int count) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellation).AsTask().GetAwaiter().GetResult();

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation, cancellationToken);
        linked.Token.ThrowIfCancellationRequested();
        if (buffer.Length == 0) return 0;
        // Probe one byte at the exact boundary to distinguish EOF from overflow.
        var count = (int)Math.Min(buffer.Length, Math.Min(int.MaxValue, maximum - consumed + 1));
        linked.CancelAfter(idle);
        int read;
        try
        {
            if (prefix.IsEmpty) read = await input.ReadAsync(buffer[..count], linked.Token).AsTask().WaitAsync(linked.Token).ConfigureAwait(false);
            else
            {
                read = Math.Min(count, prefix.Length);
                prefix[..read].CopyTo(buffer);
                prefix = prefix[read..];
            }
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new InvalidOperationException("metadata-body-timeout");
        }
        cancellation.ThrowIfCancellationRequested();
        cancellationToken.ThrowIfCancellationRequested();
        if (read > maximum - consumed) throw new InvalidOperationException("metadata-too-large");
        consumed += read;
        // Some guides are padded with long blank stretches. The reader skips those, so they get four times as much room.
        if (between != long.MaxValue && buffer.Span[..read].IndexOfAnyExcept(" \t\r\n"u8) < 0) blank += read;
        if (consumed - renewed - blank > between || between != long.MaxValue && blank / 4 > between) throw new InvalidOperationException("metadata-too-large");
        return read;
    }
}
