using Microsoft.Win32.SafeHandles;

namespace Semaphore.Core.Pty;

/// <summary>
/// Flux sur un descripteur non seekable (maître de pty, tube ConPTY), sans tampon. Une lecture sur un terminal fermé (EIO sous Unix,
/// tube brisé sous Windows) rend 0 plutôt qu'une exception. Fermer le flux pendant une lecture en cours est sans danger :
/// la poignée n'est libérée qu'à la fin de la lecture.
/// </summary>
internal sealed class HandleStream : Stream
{
    private readonly FileStream _inner;

    internal HandleStream(SafeFileHandle handle, bool canRead, bool canWrite) =>
        _inner = new FileStream(handle, canRead && canWrite ? FileAccess.ReadWrite : canRead ? FileAccess.Read : FileAccess.Write, bufferSize: 0, isAsync: false);

    public override bool CanRead => _inner.CanRead;
    public override bool CanWrite => _inner.CanWrite;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        try
        {
            return _inner.Read(buffer);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            return 0;
        }
    }

    public override void Write(byte[] buffer, int offset, int count) => _inner.Write(buffer, offset, count);

    public override void Write(ReadOnlySpan<byte> buffer) => _inner.Write(buffer);

    public override void Flush() => _inner.Flush();

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing) _inner.Dispose();
        base.Dispose(disposing);
    }
}
