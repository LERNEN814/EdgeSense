using System.Text;

namespace EdgeSense.Core.Ai;

/// <summary>
/// Thread-safe delta accumulator that coalesces high-frequency streamed AI tokens
/// so UI layers flush incremental appends at a bounded cadence instead of O(N^2) text rewrites.
/// </summary>
public sealed class StreamingDeltaCoalescer
{
    private readonly object _sync = new();
    private readonly StringBuilder _pending = new();

    public bool HasPending
    {
        get
        {
            lock (_sync)
            {
                return _pending.Length > 0;
            }
        }
    }

    public void Append(string? chunk)
    {
        if (string.IsNullOrEmpty(chunk))
        {
            return;
        }

        lock (_sync)
        {
            _pending.Append(chunk);
        }
    }

    public string Drain()
    {
        lock (_sync)
        {
            if (_pending.Length == 0)
            {
                return string.Empty;
            }

            string delta = _pending.ToString();
            _pending.Clear();
            return delta;
        }
    }

    public void Clear()
    {
        lock (_sync)
        {
            _pending.Clear();
        }
    }
}
