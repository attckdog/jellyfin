using System;
using System.Threading;

namespace Emby.Server.Implementations.Federation;

/// <summary>
/// How busy and how fast the connection to a peer is, measured with the videos that are streamed anyway.
/// </summary>
internal sealed class PeerLoad
{
    private static readonly TimeSpan _speedLifetime = TimeSpan.FromMinutes(30);
    private readonly Lock _lock = new();
    private int _activeStreams;
    private double _bytesPerSecond;
    private DateTime _measuredUtc;
    private long _lastDataTicks = long.MinValue / 2;

    public int ActiveStreams => Volatile.Read(ref _activeStreams);

    /// <summary>
    /// Gets the speed of a single stream, or <c>null</c> if it was not measured lately. A slow connection is
    /// forgotten after a while, because it would otherwise never be tried again.
    /// </summary>
    public double? BytesPerSecond
    {
        get
        {
            lock (_lock)
            {
                return DateTime.UtcNow - _measuredUtc < _speedLifetime ? _bytesPerSecond : null;
            }
        }
    }

    /// <summary>
    /// Gets a value indicating whether the peer sent data a moment ago, so that there is no need to ask whether it is online.
    /// </summary>
    public bool IsDelivering => ActiveStreams > 0 && Environment.TickCount64 - Volatile.Read(ref _lastDataTicks) < 10_000;

    public void ReportData() => Volatile.Write(ref _lastDataTicks, Environment.TickCount64);

    public void Start() => Interlocked.Increment(ref _activeStreams);

    public void Stop() => Interlocked.Decrement(ref _activeStreams);

    public void AddMeasurement(long bytes, TimeSpan duration)
    {
        var speed = bytes / Math.Max(duration.TotalSeconds, 0.001);
        lock (_lock)
        {
            _bytesPerSecond = DateTime.UtcNow - _measuredUtc < _speedLifetime ? (_bytesPerSecond * 0.7) + (speed * 0.3) : speed;
            _measuredUtc = DateTime.UtcNow;
        }
    }
}
