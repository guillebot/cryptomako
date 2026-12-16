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

    /// <summary>
    /// Text of only the newest <paramref name="maxLines"/> lines. The log view renders this instead
    /// of the whole buffer: laying out 2000 wrapped lines in the TextBox on every refresh stalled
    /// the UI thread for 50-190 ms while a backup was writing log lines.
    /// </summary>
    public string Tail(int maxLines)
    {
        lock (_gate)
        {
            if (maxLines >= _lines.Count) return Text;
            var skip = _lines.Count - Math.Max(0, maxLines);
            var sb = new StringBuilder();
            var i = 0;
            var first = true;
            foreach (var l in _lines)
            {
                if (i++ < skip) continue;
                if (!first) sb.Append('\n');
                sb.Append(l);
                first = false;
            }
            return sb.ToString();
        }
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
