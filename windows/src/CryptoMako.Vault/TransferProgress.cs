namespace CryptoMako.Vault;

/// <summary>
/// Progress signal for long transfers. A backup put runs under a <see cref="StallWatch"/>; the
/// streams that read the cleartext, write the temp ciphertext and send it to the store report
/// every chunk here, so the put is only cancelled when nothing has moved for the stall window.
/// The watch flows with the async call chain (AsyncLocal), so no store API changes are needed.
/// </summary>
public static class TransferProgress
{
    private static readonly AsyncLocal<StallWatch?> Current = new();

    /// <summary>Reports that <paramref name="bytes"/> were moved on the current transfer, if any.</summary>
    public static void Report(long bytes)
    {
        if (bytes > 0)
            Current.Value?.Touch();
    }

    /// <summary>Makes <paramref name="watch"/> the current watch until the returned scope is disposed.</summary>
    internal static IDisposable Begin(StallWatch watch)
    {
        var scope = new Scope(Current.Value);
        Current.Value = watch;
        return scope;
    }

    /// <summary>Wraps <paramref name="inner"/> so reads and writes report progress.</summary>
    public static Stream Track(Stream inner) => new ProgressStream(inner);

    private sealed class Scope : IDisposable
    {
        private readonly StallWatch? _previous;
        private bool _disposed;
        public Scope(StallWatch? previous) => _previous = previous;
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Current.Value = _previous;
        }
    }

    private sealed class ProgressStream : Stream
    {
        private readonly Stream _inner;
        public ProgressStream(Stream inner) => _inner = inner;

        public override bool CanRead => _inner.CanRead;
        public override bool CanSeek => _inner.CanSeek;
        public override bool CanWrite => _inner.CanWrite;
        public override long Length => _inner.Length;
        public override long Position { get => _inner.Position; set => _inner.Position = value; }
        public override void Flush() => _inner.Flush();
        public override Task FlushAsync(CancellationToken ct) => _inner.FlushAsync(ct);
        public override long Seek(long offset, SeekOrigin origin) => _inner.Seek(offset, origin);
        public override void SetLength(long value) => _inner.SetLength(value);

        public override int Read(byte[] buffer, int offset, int count)
        {
            var n = _inner.Read(buffer, offset, count);
            Report(n);
            return n;
        }

        public override int Read(Span<byte> buffer)
        {
            var n = _inner.Read(buffer);
            Report(n);
            return n;
        }

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct)
        {
            var n = await _inner.ReadAsync(buffer.AsMemory(offset, count), ct).ConfigureAwait(false);
            Report(n);
            return n;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            var n = await _inner.ReadAsync(buffer, ct).ConfigureAwait(false);
            Report(n);
            return n;
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            _inner.Write(buffer, offset, count);
            Report(count);
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            _inner.Write(buffer);
            Report(buffer.Length);
        }

        public override async Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct)
        {
            await _inner.WriteAsync(buffer.AsMemory(offset, count), ct).ConfigureAwait(false);
            Report(count);
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
        {
            await _inner.WriteAsync(buffer, ct).ConfigureAwait(false);
            Report(buffer.Length);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _inner.Dispose();
            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            await _inner.DisposeAsync().ConfigureAwait(false);
            GC.SuppressFinalize(this);
        }
    }
}

/// <summary>
/// Cancels <see cref="Token"/> when <see cref="Touch"/> has not been called for the stall window.
/// Unlike a fixed wall-clock timeout, a transfer that keeps moving bytes is never cancelled,
/// however long it takes; a transfer that stops moving bytes is cancelled after the window.
/// </summary>
internal sealed class StallWatch : IDisposable
{
    private readonly CancellationTokenSource _cts;
    private readonly long _stallMs;
    private readonly Timer _timer;
    private long _lastTicks;
    private int _stalled;

    public StallWatch(CancellationToken outer, TimeSpan stall)
    {
        if (stall <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(stall), "stall window must be positive");
        Stall = stall;
        _stallMs = Math.Max(1, (long)stall.TotalMilliseconds);
        _cts = CancellationTokenSource.CreateLinkedTokenSource(outer);
        Touch();
        var period = TimeSpan.FromMilliseconds(Math.Clamp(_stallMs / 4.0, 20, 5000));
        _timer = new Timer(_ => Check(), null, period, period);
    }

    public TimeSpan Stall { get; }
    public CancellationToken Token => _cts.Token;
    public bool Stalled => Volatile.Read(ref _stalled) != 0;

    public void Touch() => Interlocked.Exchange(ref _lastTicks, Environment.TickCount64);

    private void Check()
    {
        if (Environment.TickCount64 - Interlocked.Read(ref _lastTicks) < _stallMs)
            return;
        if (Interlocked.Exchange(ref _stalled, 1) != 0)
            return;
        try { _cts.Cancel(); } catch (ObjectDisposedException) { /* finished meanwhile */ }
    }

    public void Dispose()
    {
        _timer.Dispose();
        _cts.Dispose();
    }
}
