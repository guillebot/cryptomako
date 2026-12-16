using System.Text;

namespace CryptoMako.App;

/// <summary>
/// Bounded, thread-safe log. Appending is O(1) (the old code concatenated the whole
/// growing string per line), and only the newest <see cref="MaxLines"/> lines are kept,
/// so the log TextBox never has to render an unbounded backup log.
/// </summary>
public sealed class LogBuffer
{
    public const int MaxLines = 2000;

    private readonly object _gate = new();
    private readonly Queue<string> _lines = new();
    private string? _cached;
    private long _version;

    public int MaxLinesKept { get; }

    public LogBuffer(int maxLines = MaxLines) => MaxLinesKept = Math.Max(1, maxLines);

    /// <summary>Increments on every append; lets the UI skip rebuilding an unchanged log.</summary>
    public long Version
    {
        get { lock (_gate) return _version; }
    }

    public int Count
    {
        get { lock (_gate) return _lines.Count; }
    }

    public void Append(string stampedLine)
    {
        lock (_gate)
        {
            _lines.Enqueue(stampedLine);
            while (_lines.Count > MaxLinesKept)
                _lines.Dequeue();
            _version++;
            _cached = null;
        }
    }

    public string Text
    {
        get
        {
            lock (_gate)
            {
                if (_cached is null)
                {
                    var sb = new StringBuilder();
                    var first = true;
                    foreach (var l in _lines)
                    {
                        if (!first) sb.Append('\n');
                        sb.Append(l);
                        first = false;
                    }
                    _cached = sb.ToString();
                }
                return _cached;
            }
        }
    }
}
