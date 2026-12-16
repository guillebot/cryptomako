namespace CryptoMako.Vault;

/// <summary>
/// Upload speed over a sliding time window (default 8 s), smoothed with an EMA.
/// Only bytes actually handed to the network for S3 are fed in, so skipped files and local
/// encryption never inflate the speed. Sampling uses a monotonic clock.
/// </summary>
internal sealed class SlidingByteRateMeter
{
    private readonly Queue<(long Ms, long Bytes)> _samples = new();
    private readonly long _windowMs;
    private double _ema;

    public SlidingByteRateMeter(TimeSpan window) => _windowMs = Math.Max(1000, (long)window.TotalMilliseconds);

    public double BytesPerSecond => _ema;

    /// <summary>Records the cumulative network byte count at <paramref name="nowMs"/> and returns the smoothed rate.</summary>
    public double Sample(long nowMs, long cumulativeBytes)
    {
        _samples.Enqueue((nowMs, cumulativeBytes));
        // Keep the newest sample that is at least one window old as the window start.
        while (_samples.Count > 2 && nowMs - _samples.ElementAt(1).Ms >= _windowMs)
            _samples.Dequeue();
        var (startMs, startBytes) = _samples.Peek();
        var dt = (nowMs - startMs) / 1000.0;
        if (dt >= 1.0)
        {
            var instant = Math.Max(0, cumulativeBytes - startBytes) / dt;
            _ema = _ema <= 0 ? instant : _ema * 0.6 + instant * 0.4;
        }
        return _ema;
    }
}
