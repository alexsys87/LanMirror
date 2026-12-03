using System.Diagnostics;

namespace LanMirror.Core.Services;

public enum LogLevel
{
    Info,
    Warning,
    Error,
}

public sealed record LogEntry(DateTime Time, string Source, LogLevel Level, string? Client, string Message);

/// <summary>Thread-safe counters shared by all servers.</summary>
public sealed class ServerStats
{
    private long _bytesSent;
    private long _requests;
    private int _httpConnections;
    private int _ftpConnections;
    private int _sftpConnections;
    private int _activeTransfers;

    public long BytesSent => Interlocked.Read(ref _bytesSent);
    public long Requests => Interlocked.Read(ref _requests);
    public int HttpConnections => Volatile.Read(ref _httpConnections);
    public int FtpConnections => Volatile.Read(ref _ftpConnections);
    public int SftpConnections => Volatile.Read(ref _sftpConnections);
    public int ActiveTransfers => Volatile.Read(ref _activeTransfers);

    public void AddBytes(long n) => Interlocked.Add(ref _bytesSent, n);
    public void AddRequest() => Interlocked.Increment(ref _requests);
    public void HttpConnected() => Interlocked.Increment(ref _httpConnections);
    public void HttpDisconnected() => Interlocked.Decrement(ref _httpConnections);
    public void FtpConnected() => Interlocked.Increment(ref _ftpConnections);
    public void FtpDisconnected() => Interlocked.Decrement(ref _ftpConnections);
    public void SftpConnected() => Interlocked.Increment(ref _sftpConnections);
    public void SftpDisconnected() => Interlocked.Decrement(ref _sftpConnections);
    public void TransferStarted() => Interlocked.Increment(ref _activeTransfers);
    public void TransferFinished() => Interlocked.Decrement(ref _activeTransfers);

    public void Reset()
    {
        Interlocked.Exchange(ref _bytesSent, 0);
        Interlocked.Exchange(ref _requests, 0);
    }
}

/// <summary>
/// Token-bucket bandwidth limiter. Thread-safe; rate can be changed on the fly.
/// A rate of 0 disables limiting.
/// </summary>
public sealed class BandwidthLimiter
{
    private readonly object _lock = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private double _tokens;
    private double _lastSeconds;
    private long _bytesPerSecond;

    public BandwidthLimiter(long bytesPerSecond = 0) => BytesPerSecond = bytesPerSecond;

    public long BytesPerSecond
    {
        get => Interlocked.Read(ref _bytesPerSecond);
        set
        {
            lock (_lock)
            {
                _bytesPerSecond = Math.Max(0, value);
                _tokens = Math.Min(_tokens, _bytesPerSecond);
            }
        }
    }

    public static BandwidthLimiter FromKBps(int kbps) => new(Math.Max(0, kbps) * 1024L);

    /// <summary>Accounts for <paramref name="bytes"/> and returns how long the caller must wait.</summary>
    public TimeSpan Consume(int bytes)
    {
        lock (_lock)
        {
            long rate = _bytesPerSecond;
            if (rate <= 0) return TimeSpan.Zero;

            double now = _clock.Elapsed.TotalSeconds;
            _tokens = Math.Min(rate, _tokens + (now - _lastSeconds) * rate);
            _lastSeconds = now;
            _tokens -= bytes;
            if (_tokens >= 0) return TimeSpan.Zero;
            return TimeSpan.FromSeconds(-_tokens / rate);
        }
    }

    public async ValueTask WaitAsync(int bytes, CancellationToken ct)
    {
        var delay = Consume(bytes);
        if (delay > TimeSpan.Zero) await Task.Delay(delay, ct).ConfigureAwait(false);
    }
}

/// <summary>Copies a file range to a stream, honouring speed limits and updating statistics.</summary>
public static class Transfer
{
    public const int BufferSize = 128 * 1024;

    public static FileStream OpenRead(string path) =>
        new(path, new FileStreamOptions
        {
            Mode = FileMode.Open,
            Access = FileAccess.Read,
            Share = FileShare.ReadWrite | FileShare.Delete,
            Options = FileOptions.Asynchronous | FileOptions.SequentialScan,
            BufferSize = 0,
        });

    public static async Task<long> CopyAsync(
        Stream source,
        Stream destination,
        long count,
        ServerStats stats,
        BandwidthLimiter perConnection,
        BandwidthLimiter global,
        CancellationToken ct)
    {
        byte[] buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(BufferSize);
        long total = 0;
        try
        {
            // Smaller chunks when throttled give smoother rates.
            int chunk = perConnection.BytesPerSecond > 0 || global.BytesPerSecond > 0 ? 32 * 1024 : BufferSize;
            while (count < 0 || total < count)
            {
                int want = count < 0 ? chunk : (int)Math.Min(chunk, count - total);
                int read = await source.ReadAsync(buffer.AsMemory(0, want), ct).ConfigureAwait(false);
                if (read == 0) break;

                var d1 = perConnection.Consume(read);
                var d2 = global.Consume(read);
                var delay = d1 > d2 ? d1 : d2;
                if (delay > TimeSpan.Zero) await Task.Delay(delay, ct).ConfigureAwait(false);

                await destination.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                total += read;
                stats.AddBytes(read);
            }
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
        }
        return total;
    }
}
