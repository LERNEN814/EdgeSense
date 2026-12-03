using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using EdgeSense.Core.Motion;

namespace EdgeSense.Shell.Motion;

/// <summary>
/// Frame-driven damped spring animator backed by <see cref="SpringSolver"/>.
/// Attaches to <see cref="CompositionTarget.Rendering"/> only while springs are unsettled,
/// respects reduced-motion accessibility settings, and enforces a 1.5s wall-clock cap.
/// </summary>
public sealed class SpringAnimator : IDisposable
{
    public static readonly TimeSpan MaxAnimationDuration = TimeSpan.FromSeconds(1.5);

    private readonly Dispatcher _dispatcher;
    private readonly Dictionary<string, SpringChannel> _channels = new(StringComparer.Ordinal);
    private readonly DispatcherTimer _watchdogTimer;

    private bool _isAttached;
    private long _lastFrameTimestamp;
    private bool _disposed;

    public SpringAnimator(Dispatcher dispatcher)
    {
        ArgumentNullException.ThrowIfNull(dispatcher);
        _dispatcher = dispatcher;
        _watchdogTimer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(250)
        };
        _watchdogTimer.Tick += OnWatchdogTick;
    }

    public bool IsAnimating => _isAttached;

    public void AnimateTo(
        string key,
        double fromValue,
        double targetValue,
        Action<double> onStep,
        Action? onSettled = null,
        double stiffness = 280.0,
        double damping = 24.0)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(onStep);
        ObjectDisposedException.ThrowIf(_disposed, this);

        bool reducedMotion = !SystemParameters.ClientAreaAnimation;
        if (reducedMotion || Math.Abs(fromValue - targetValue) < 0.01 && !_channels.ContainsKey(key))
        {
            _channels.Remove(key);
            UpdateAttachmentState();
            onStep(targetValue);
            onSettled?.Invoke();
            return;
        }

        long now = Stopwatch.GetTimestamp();
        if (_channels.TryGetValue(key, out var existing))
        {
            existing.Solver.Retarget(targetValue);
            existing.OnStep = onStep;
            existing.OnSettled = onSettled;
            existing.StartedTimestamp = now;
        }
        else
        {
            var solver = new SpringSolver(stiffness, damping);
            solver.SnapTo(fromValue);
            solver.Retarget(targetValue);

            _channels[key] = new SpringChannel(solver, onStep, onSettled, now);
            onStep(fromValue);
        }

        UpdateAttachmentState();
    }

    public void Cancel(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return;
        }

        _channels.Remove(key);
        UpdateAttachmentState();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _channels.Clear();
        _watchdogTimer.Stop();
        _watchdogTimer.Tick -= OnWatchdogTick;
        DetachRendering();
    }

    private void OnRendering(object? sender, EventArgs e)
    {
        if (_disposed || _channels.Count == 0)
        {
            DetachRendering();
            return;
        }

        long now = Stopwatch.GetTimestamp();
        double dtSeconds = _lastFrameTimestamp == 0
            ? 1.0 / 60.0
            : (double)(now - _lastFrameTimestamp) / Stopwatch.Frequency;
        _lastFrameTimestamp = now;

        bool reducedMotion = !SystemParameters.ClientAreaAnimation;
        var completed = new List<(string Key, Action? OnSettled)>();

        foreach (var (key, channel) in _channels.ToArray())
        {
            if (Stopwatch.GetElapsedTime(channel.StartedTimestamp, now) >= MaxAnimationDuration)
            {
                channel.Solver.SnapTo(channel.Solver.Target);
                channel.OnStep(channel.Solver.Position);
                completed.Add((key, channel.OnSettled));
                continue;
            }

            double position = channel.Solver.Step(dtSeconds, reducedMotion);
            channel.OnStep(position);

            if (channel.Solver.IsSettled)
            {
                completed.Add((key, channel.OnSettled));
            }
        }

        CompleteChannels(completed);
    }

    private void OnWatchdogTick(object? sender, EventArgs e)
    {
        if (_disposed || _channels.Count == 0)
        {
            UpdateAttachmentState();
            return;
        }

        long now = Stopwatch.GetTimestamp();
        var expired = new List<(string Key, Action? OnSettled)>();

        foreach (var (key, channel) in _channels.ToArray())
        {
            if (Stopwatch.GetElapsedTime(channel.StartedTimestamp, now) >= MaxAnimationDuration)
            {
                channel.Solver.SnapTo(channel.Solver.Target);
                channel.OnStep(channel.Solver.Position);
                expired.Add((key, channel.OnSettled));
            }
        }

        CompleteChannels(expired);
    }

    private void CompleteChannels(List<(string Key, Action? OnSettled)> completed)
    {
        if (completed.Count == 0)
        {
            return;
        }

        foreach (var (key, _) in completed)
        {
            _channels.Remove(key);
        }

        UpdateAttachmentState();

        foreach (var (_, callback) in completed)
        {
            callback?.Invoke();
        }
    }

    private void UpdateAttachmentState()
    {
        if (_channels.Count > 0 && !_disposed)
        {
            if (!_isAttached)
            {
                _lastFrameTimestamp = Stopwatch.GetTimestamp();
                CompositionTarget.Rendering += OnRendering;
                _isAttached = true;
            }

            if (!_watchdogTimer.IsEnabled)
            {
                _watchdogTimer.Start();
            }
        }
        else
        {
            _watchdogTimer.Stop();
            DetachRendering();
        }
    }

    private void DetachRendering()
    {
        if (_isAttached)
        {
            CompositionTarget.Rendering -= OnRendering;
            _isAttached = false;
            _lastFrameTimestamp = 0;
        }
    }

    private sealed class SpringChannel(
        SpringSolver solver,
        Action<double> onStep,
        Action? onSettled,
        long startedTimestamp)
    {
        public SpringSolver Solver { get; } = solver;
        public Action<double> OnStep { get; set; } = onStep;
        public Action? OnSettled { get; set; } = onSettled;
        public long StartedTimestamp { get; set; } = startedTimestamp;
    }
}
