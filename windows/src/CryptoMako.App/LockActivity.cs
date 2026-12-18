namespace CryptoMako.App;

/// <summary>
/// Visible "Locking…" state for Lock / Lock All / tray Lock. Lock used to give no feedback at all:
/// with "Remove from this PC when locked" it waited up to 45 s for uploads and then removed the local
/// tree, while the Lock button stayed enabled, so repeated clicks started more lock runs (each one
/// showing its own "hasn't finished uploading" prompt).
/// Each run gets a ticket; progress from a finished run is ignored.
/// </summary>
public sealed class LockActivity
{
    private readonly object _gate = new();
    private readonly HashSet<string> _keys = new(StringComparer.Ordinal);
    private long _ticket;
    private long _activeTicket;
    private string _text = "";

    /// <summary>Raised (on the caller's thread) whenever <see cref="IsLocking"/> or <see cref="Text"/> changes.</summary>
    public event Action? Changed;

    public bool IsLocking { get { lock (_gate) return _keys.Count > 0; } }

    /// <summary>Current progress line, e.g. "Locking… waiting for uploads (5 pending)". Empty when idle.</summary>
    public string Text { get { lock (_gate) return _keys.Count > 0 ? _text : ""; } }

    public bool IsLockingKey(string key) { lock (_gate) return _keys.Contains(key); }

    /// <summary>Starts a lock run for <paramref name="keys"/>. Returns 0 (and changes nothing) when any key is already locking.</summary>
    public long TryBegin(IEnumerable<string> keys, string vaultName)
    {
        long ticket;
        lock (_gate)
        {
            var list = keys.ToList();
            if (list.Count == 0) list.Add("");
            if (list.Any(_keys.Contains)) return 0;
            foreach (var k in list) _keys.Add(k);
            ticket = ++_ticket;
            _activeTicket = ticket;
            _text = $"Locking… \"{vaultName}\"";
        }
        Changed?.Invoke();
        return ticket;
    }

    public void Report(long ticket, string step)
    {
        lock (_gate)
        {
            if (_keys.Count == 0 || ticket != _activeTicket) return;
            _text = step.StartsWith("Locking", StringComparison.Ordinal) ? step : "Locking… " + step;
        }
        Changed?.Invoke();
    }

    public void End(long ticket)
    {
        lock (_gate)
        {
            if (ticket != _activeTicket) return;
            _keys.Clear();
            _text = "";
        }
        Changed?.Invoke();
    }
}

/// <summary>Ambient progress sink so the Desktop lock-removal handler can report steps without new interfaces.</summary>
public static class LockProgress
{
    private static readonly AsyncLocal<Action<string>?> _current = new();

    public static Action<string>? Current => _current.Value;

    public static IDisposable Push(Action<string>? report)
    {
        var previous = _current.Value;
        _current.Value = report;
        return new Pop(previous);
    }

    public static void Report(string step)
    {
        try { _current.Value?.Invoke(step); } catch { /* UI only */ }
    }

    private sealed class Pop(Action<string>? previous) : IDisposable
    {
        public void Dispose() => _current.Value = previous;
    }
}
