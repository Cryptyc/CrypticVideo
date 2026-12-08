namespace CrypticVideo.Services;

/// <summary>Write-only wrapper which refuses a byte before exceeding the
/// readable project limit. Ownership of the underlying stream stays with
/// the atomic-save caller.</summary>
internal sealed class BoundedProjectWriteStream(Stream destination, long maximumBytes, Action? firstWrite = null) : Stream
{
    private long _written;
    private Action? _firstWrite = firstWrite;
    private void Written() => Interlocked.Exchange(ref _firstWrite, null)?.Invoke();
    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => _written;
    public override long Position { get => _written; set => throw new NotSupportedException(); }
    private void Reserve(int count)
    {
        if (count < 0 || count > maximumBytes - _written)
            throw new InvalidDataException("Project exceeds the supported 32 MB limit; previous save retained. Reduce source annotations or split the project.");
        _written += count;
    }
    public override void Write(byte[] buffer, int offset, int count) =>
        Write(buffer.AsSpan(offset, count));
    public override void Write(ReadOnlySpan<byte> buffer)
    {
        Reserve(buffer.Length);
        destination.Write(buffer);
        Written();
    }
    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken token) =>
        WriteAsync(buffer.AsMemory(offset, count), token).AsTask();
    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        Reserve(buffer.Length);
        await destination.WriteAsync(buffer, token).ConfigureAwait(false);
        Written();
    }
    public override void Flush() => destination.Flush();
    public override Task FlushAsync(CancellationToken token) => destination.FlushAsync(token);
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}
