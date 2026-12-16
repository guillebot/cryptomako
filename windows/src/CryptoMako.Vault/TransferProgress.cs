namespace CryptoMako.Vault;

/// <summary>Which part of a backup put a tracked stream belongs to.</summary>
public enum TransferPhase
{
    /// <summary>Only counts as stall-watchdog activity (default).</summary>
    Activity,
    /// <summary>Cleartext read from the source file while encrypting into the temp file.</summary>
    EncryptRead,
    /// <summary>Ciphertext written to the temp file while encrypting.</summary>
    EncryptWrite,
    /// <summary>Ciphertext read from the temp file while streaming it to the store.</summary>
    UploadRead,
}

/// <summary>
/// Byte counters for one in-flight backup put. The displayed share of the file moves through two
/// halves: 0-50% while the cleartext is encrypted into the temp file, 50-100% while the ciphertext
/// is streamed to the store, so a multi-GB file shows movement in both phases.
/// </summary>
internal sealed class FileByteProgress
{
    private readonly long _size;
    private long _clearRead;
    private long _cipherWritten;
    private long _cipherRead;

    public FileByteProgress(long size) => _size = Math.Max(0, size);

    public long Size => _size;

    public void Add(TransferPhase phase, long bytes)
    {
        switch (phase)
        {
            case TransferPhase.EncryptRead: Interlocked.Add(ref _clearRead, bytes); break;
            case TransferPhase.EncryptWrite: Interlocked.Add(ref _cipherWritten, bytes); break;
            case TransferPhase.UploadRead: Interlocked.Add(ref _cipherRead, bytes); break;
        }
    }

    /// <summary>Cleartext bytes read so far while encrypting.</summary>
    public long ClearRead => Interlocked.Read(ref _clearRead);
    /// <summary>Ciphertext bytes streamed to the store so far.</summary>
    public long CipherRead => Interlocked.Read(ref _cipherRead);

    /// <summary>The upload is being retried from byte 0: forget the bytes counted for the failed attempt.</summary>
    public void ResetUpload() => Interlocked.Exchange(ref _cipherRead, 0);

    /// <summary>True while the cleartext is still being encrypted into the temp file.</summary>
    public bool Encrypting => ClearRead < _size || (_size == 0 && Interlocked.Read(ref _cipherWritten) == 0 && CipherRead == 0);

    /// <summary>True once the store has started reading the ciphertext for upload.</summary>
    public bool UploadStarted => CipherRead > 0;

    /// <summary>Share of this file's size to count as done while it is in flight (0..size).</summary>
    public long DisplayBytes
    {
        get
        {
            if (_size <= 0) return 0;
            var half = _size / 2.0;
            double encFrac;
            double upFrac;
            encFrac = Math.Clamp(ClearRead / (double)_size, 0, 1);
            var cipherLen = Interlocked.Read(ref _cipherWritten);
            upFrac = cipherLen > 0 ? Math.Clamp(CipherRead / (double)cipherLen, 0, 1) : 0;
            var v = (long)(half * encFrac + (_size - half) * upFrac);
            return Math.Clamp(v, 0, _size);
        }
    }
}

/// <summary>Limits progress reports to about two per second. Thread-safe.</summary>
internal sealed class ProgressThrottle
{
    private readonly long _intervalMs;
    private long _lastMs = long.MinValue / 2;

    public ProgressThrottle(TimeSpan interval) => _intervalMs = Math.Max(0, (long)interval.TotalMilliseconds);

    /// <summary>True at most once per interval. <paramref name="nowMs"/> is a monotonic millisecond clock.</summary>
    public bool ShouldEmit(long nowMs)
    {
        var last = Interlocked.Read(ref _lastMs);
        if (nowMs - last < _intervalMs)
            return false;
        return Interlocked.CompareExchange(ref _lastMs, nowMs, last) == last;
    }
}

/// <summary>Per-put context that flows with the async call chain.</summary>
internal sealed class TransferScope
{
    public StallWatch? Watch { get; init; }
    public FileByteProgress? File { get; init; }
}

/// <summary>
/// Progress signal for long transfers. A backup put runs under a <see cref="StallWatch"/>; the
/// streams that read the cleartext, write the temp ciphertext and send it to the store report
/// every chunk here, so the put is only cancelled when nothing has moved for the stall window.
/// The same chunks feed <see cref="FileByteProgress"/> for byte-level UI progress.
/// The scope flows with the async call chain (AsyncLocal), so no store API changes are needed.
/// </summary>
public static class TransferProgress
{
    private static readonly AsyncLocal<TransferScope?> Current = new();

    /// <summary>Reports that <paramref name="bytes"/> were moved on the current transfer, if any.</summary>
    public static void Report(long bytes) => Report(bytes, TransferPhase.Activity);

    internal static void Report(long bytes, TransferPhase phase)
    {
        var scope = Current.Value;
        if (scope is null) return;
        if (bytes <= 0)
            return; // EOF; the end of the upload body is detected from the stream position instead,
                    // because HttpClient may stop reading once Content-Length bytes were read.
        scope.Watch?.Touch();
        // Any bytes moving (body upload, even through a store that does not tag its phase) end the wait.
        scope.Watch?.EndServerWait(); // body bytes are flowing (again, e.g. a retried put)
        if (phase != TransferPhase.Activity)
            scope.File?.Add(phase, bytes);
    }

    /// <summary>The store is retrying the upload from byte 0 after a connection failure.</summary>
    public static void ResetUploadBytes() => Current.Value?.File?.ResetUpload();

    /// <summary>
    /// Marks the start of a phase where no body bytes are expected to flow but the server may be
    /// busy: listing the folder and HEAD before the PUT, and waiting for the response after it.
    /// </summary>
    public static void BeginServerWait() => Current.Value?.Watch?.BeginServerWait();

    /// <summary>Makes <paramref name="watch"/> the current watch until the returned scope is disposed.</summary>
    internal static IDisposable Begin(StallWatch watch) => Begin(watch, null);

    internal static IDisposable Begin(StallWatch? watch, FileByteProgress? file)
    {
        var scope = new Scope(Current.Value);
        Current.Value = new TransferScope { Watch = watch, File = file };
        return scope;
    }

    /// <summary>Wraps <paramref name="inner"/> so reads and writes report progress.</summary>
    public static Stream Track(Stream inner) => new ProgressStream(inner, TransferPhase.Activity);

    /// <summary>Wraps <paramref name="inner"/> so reads and writes report progress for <paramref name="phase"/>.</summary>
    public static Stream Track(Stream inner, TransferPhase phase) => new ProgressStream(inner, phase);

    private sealed class Scope : IDisposable
    {
        private readonly TransferScope? _previous;
        private bool _disposed;
        public Scope(TransferScope? previous) => _previous = previous;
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
        private readonly TransferPhase _phase;
        public ProgressStream(Stream inner, TransferPhase phase)
        {
            _inner = inner;
            _phase = phase;
        }

        /// <summary>
        /// Upload body fully read (position at end of the temp ciphertext): every byte has been handed
        /// to the network stack. From here the put waits for the server's response, which on large
        /// objects can take minutes while the server finalizes or checksums the object.
        /// </summary>
        private long _uploadRead;
        private long _uploadLength = -1;

        /// <summary>
        /// Upload body fully read: every byte has been handed to the network stack. Counted from the
        /// bytes returned to the reader, not the stream position, because FileStream reads ahead into
        /// its buffer. From here the put waits for the server's response, which on large objects can
        /// take minutes while the server finalizes or checksums the object.
        /// </summary>
        private void CheckUploadComplete(int n)
        {
            if (_phase != TransferPhase.UploadRead || n <= 0) return;
            try
            {
                if (_uploadLength < 0)
                    _uploadLength = _inner.CanSeek ? _inner.Length : long.MaxValue;
                _uploadRead += n;
                if (_uploadRead >= _uploadLength)
                    TransferProgress.BeginServerWait();
            }
            catch (ObjectDisposedException) { }
            catch (NotSupportedException) { }
        }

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
            Report(n, _phase);
            CheckUploadComplete(n);
            return n;
        }

        public override int Read(Span<byte> buffer)
        {
            var n = _inner.Read(buffer);
            Report(n, _phase);
            CheckUploadComplete(n);
            return n;
        }

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct)
        {
            var n = await _inner.ReadAsync(buffer.AsMemory(offset, count), ct).ConfigureAwait(false);
            Report(n, _phase);
            CheckUploadComplete(n);
            return n;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            var n = await _inner.ReadAsync(buffer, ct).ConfigureAwait(false);
            Report(n, _phase);
            CheckUploadComplete(n);
            return n;
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            _inner.Write(buffer, offset, count);
            Report(count, _phase);
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            _inner.Write(buffer);
            Report(buffer.Length, _phase);
        }

        public override async Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct)
        {
            await _inner.WriteAsync(buffer.AsMemory(offset, count), ct).ConfigureAwait(false);
            Report(count, _phase);
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
        {
            await _inner.WriteAsync(buffer, ct).ConfigureAwait(false);
            Report(buffer.Length, _phase);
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

    private int _serverWait;
    private long _waitLimitMs = (long)ServerWaitMinimum.TotalMilliseconds;

    /// <summary>Minimum time allowed for a server response or metadata request with no body bytes flowing.</summary>
    public static TimeSpan ServerWaitMinimum { get; set; } = TimeSpan.FromMinutes(5);
    /// <summary>Assumed minimum server finalize rate used to scale the response wait with object size.</summary>
    public const double ServerWaitBytesPerSecond = 50.0 * 1024 * 1024;

    public bool InServerWait => Volatile.Read(ref _serverWait) != 0;

    /// <summary>Response/metadata wait allowed for this object: max(5 min, size / 50 MB/s).</summary>
    public TimeSpan ServerWaitLimit => TimeSpan.FromMilliseconds(Interlocked.Read(ref _waitLimitMs));

    public void SetObjectSize(long bytes)
    {
        var scaled = (long)(Math.Max(0, bytes) / ServerWaitBytesPerSecond * 1000);
        Interlocked.Exchange(ref _waitLimitMs, Math.Max((long)ServerWaitMinimum.TotalMilliseconds, scaled));
    }

    public void BeginServerWait()
    {
        Touch();
        Volatile.Write(ref _serverWait, 1);
    }

    public void EndServerWait()
    {
        if (Volatile.Read(ref _serverWait) != 0)
        {
            Volatile.Write(ref _serverWait, 0);
            Touch();
        }
    }

    private void Check()
    {
        var limit = Volatile.Read(ref _serverWait) != 0 ? Interlocked.Read(ref _waitLimitMs) : _stallMs;
        if (Environment.TickCount64 - Interlocked.Read(ref _lastTicks) < limit)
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
