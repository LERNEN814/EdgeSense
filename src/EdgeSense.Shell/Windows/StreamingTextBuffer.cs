using System.Windows.Threading;
using EdgeSense.Core.Ai;

namespace EdgeSense.Shell.Windows;

/// <summary>
/// Coalesces streamed AI response chunks and flushes incremental text deltas to WPF UI controls
/// at ~30 Hz (33 ms), eliminating per-token O(N^2) <c>TextBox.Text</c> rebuilds.
/// </summary>
internal sealed class StreamingTextBuffer : IDisposable
{
    public static readonly TimeSpan DefaultFlushInterval = TimeSpan.FromMilliseconds(33);

    private readonly StreamingDeltaCoalescer _coalescer = new();
    private readonly Action<string> _onFlushDelta;
    private readonly DispatcherTimer _timer;
    private bool _disposed;

    public StreamingTextBuffer(
        Dispatcher dispatcher,
        Action<string> onFlushDelta,
        TimeSpan? flushInterval = null)
    {
        ArgumentNullException.ThrowIfNull(dispatcher);
        ArgumentNullException.ThrowIfNull(onFlushDelta);

        _onFlushDelta = onFlushDelta;
        _timer = new DispatcherTimer(DispatcherPriority.Render, dispatcher)
        {
            Interval = flushInterval ?? DefaultFlushInterval
        };
        _timer.Tick += OnFlushTick;
    }

    public void Enqueue(string? chunk)
    {
        if (_disposed || string.IsNullOrEmpty(chunk))
        {
            return;
        }

        _coalescer.Append(chunk);
        if (!_timer.IsEnabled)
        {
            _timer.Start();
        }
    }

    public void FlushNow()
    {
        if (_disposed)
        {
            return;
        }

        _timer.Stop();
        var delta = _coalescer.Drain();
        if (delta.Length > 0)
        {
            _onFlushDelta(delta);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _timer.Stop();
        _timer.Tick -= OnFlushTick;
        _coalescer.Clear();
    }

    private void OnFlushTick(object? sender, EventArgs e)
    {
        if (_disposed)
        {
            _timer.Stop();
            return;
        }

        var delta = _coalescer.Drain();
        if (delta.Length > 0)
        {
            _onFlushDelta(delta);
        }

        if (!_coalescer.HasPending)
        {
            _timer.Stop();
        }
    }
}
