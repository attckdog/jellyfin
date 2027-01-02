using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Emby.Server.Implementations.Federation;

/// <summary>
/// Measures how long the other server takes to deliver. Time in which the player does not want more data does not count.
/// </summary>
internal sealed class MeasuredStream : Stream
{
    private const long BytesPerMeasurement = 4 * 1024 * 1024;
    private readonly Stream _inner;
    private readonly PeerLoad _load;
    private readonly Stopwatch _waiting = new();
    private long _bytes;
    private int _isDisposed;

    public MeasuredStream(Stream inner, PeerLoad load)
    {
        _inner = inner;
        _load = load;
        _load.Start();
    }

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        _waiting.Start();
        var read = _inner.Read(buffer, offset, count);
        Count(read);
        return read;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        _waiting.Start();
        var read = await _inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        Count(read);
        return read;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing && Interlocked.Exchange(ref _isDisposed, 1) == 0)
        {
            _load.Stop();
            _inner.Dispose();
        }

        base.Dispose(disposing);
    }

    private void Count(int read)
    {
        _waiting.Stop();
        _bytes += read;
        if (read > 0)
        {
            _load.ReportData();
        }

        if (_bytes >= BytesPerMeasurement)
        {
            _load.AddMeasurement(_bytes, _waiting.Elapsed);
            _bytes = 0;
            _waiting.Reset();
        }
    }
}
