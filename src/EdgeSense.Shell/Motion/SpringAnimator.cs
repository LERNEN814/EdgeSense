using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using EdgeSense.Core.Motion;

namespace EdgeSense.Shell.Motion;

/// <summary>
/// Frame-driven damped spring animator backed by <see cref="SpringSolver"/>.
/// Deduplicates WPF <see cref="CompositionTarget.Rendering"/> ticks via <see cref="RenderingEventArgs.RenderingTime"/>,
/// runs zero-allocation frame ticks, respects reduced-motion settings, and enforces a 1.5s wall-clock cap.
/// </summary>
public sealed class SpringAnimator : IDisposable
{
    public static readonly TimeSpan MaxAnimationDuration = TimeSpan.FromSeconds(1.5);

    private readonly Dispatcher _dispatcher;
    private readonly Dictionary<string, SpringChannel> _channels = new(StringComparer.Ordinal);
    private readonly List<KeyValuePair<string, SpringChannel>> _activeSnapshot = new(8);
    private readonly List<(string Key, Action? OnSettled)> _completedScratch = new(8);
    private readonly List<Action> _callbackScratch = new(8);
    private readonly DispatcherTimer _watchdogTimer;

    private bool _isAttached;
    private TimeSpan _lastRenderingTime = TimeSpan.MinValue;
    private long _lastWallTimestamp;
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
        double damping = 24.0) =>
        AnimateTo(
            key,
            fromValue,
            targetValue,
            onStep,
            new SpringPreset(stiffness, damping, PositionEpsilon: 0.05, VelocityEpsilon: 0.5),
            onSettled);

    public void AnimateTo(
        string key,
        double fromValue,
        double targetValue,
        Action<double> onStep,
        SpringPreset preset,
        Action? onSettled = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(onStep);
        ObjectDisposedException.ThrowIf(_disposed, this);

        bool reducedMotion = !SystemParameters.ClientAreaAnimation;
        double snapThreshold = Math.Max(1e-6, preset.PositionEpsilon * 0.5);
        if (reducedMotion || (Math.Abs(fromValue - targetValue) < snapThreshold && !_channels.ContainsKey(key)))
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
            existing.Solver.Configure(preset);
            existing.Solver.Retarget(targetValue);
            existing.OnStep = onStep;
            existing.OnSettled = onSettled;
            existing.StartedTimestamp = now;
        }
        else
        {
            var solver = new SpringSolver(preset);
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
        _activeSnapshot.Clear();
        _completedScratch.Clear();
        _callbackScratch.Clear();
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

        double dtSeconds;
        long now = Stopwatch.GetTimestamp();

        if (e is RenderingEventArgs renderingArgs)
        {
            if (renderingArgs.RenderingTime == _lastRenderingTime)
            {
                // WPF can raise CompositionTarget.Rendering multiple times in a single VSync tick.
                return;
            }

            dtSeconds = _lastRenderingTime == TimeSpan.MinValue
                ? 1.0 / 60.0
                : (renderingArgs.RenderingTime - _lastRenderingTime).TotalSeconds;
            _lastRenderingTime = renderingArgs.RenderingTime;
            _lastWallTimestamp = now;

            if (!double.IsFinite(dtSeconds) || dtSeconds <= 0.0)
            {
                dtSeconds = 1.0 / 60.0;
            }
        }
        else
        {
            dtSeconds = _lastWallTimestamp == 0
                ? 1.0 / 60.0
                : (double)(now - _lastWallTimestamp) / Stopwatch.Frequency;
            _lastWallTimestamp = now;
        }

        bool reducedMotion = !SystemParameters.ClientAreaAnimation;
        SnapshotActiveChannels();
        _completedScratch.Clear();

        for (int i = 0; i < _activeSnapshot.Count; i++)
        {
            var (key, channel) = _activeSnapshot[i];
            if (Stopwatch.GetElapsedTime(channel.StartedTimestamp, now) >= MaxAnimationDuration)
            {
                channel.Solver.SnapTo(channel.Solver.Target);
                channel.OnStep(channel.Solver.Position);
                _completedScratch.Add((key, channel.OnSettled));
                continue;
            }

            double position = channel.Solver.Step(dtSeconds, reducedMotion);
            channel.OnStep(position);

            if (channel.Solver.IsSettled)
            {
                _completedScratch.Add((key, channel.OnSettled));
            }
        }

        CompleteScratchChannels();
    }

    private void OnWatchdogTick(object? sender, EventArgs e)
    {
        if (_disposed || _channels.Count == 0)
        {
            UpdateAttachmentState();
            return;
        }

        long now = Stopwatch.GetTimestamp();
        SnapshotActiveChannels();
        _completedScratch.Clear();

        for (int i = 0; i < _activeSnapshot.Count; i++)
        {
            var (key, channel) = _activeSnapshot[i];
            if (Stopwatch.GetElapsedTime(channel.StartedTimestamp, now) >= MaxAnimationDuration)
            {
                channel.Solver.SnapTo(channel.Solver.Target);
                channel.OnStep(channel.Solver.Position);
                _completedScratch.Add((key, channel.OnSettled));
            }
        }

        CompleteScratchChannels();
    }

    private void SnapshotActiveChannels()
    {
        _activeSnapshot.Clear();
        foreach (var pair in _channels)
        {
            _activeSnapshot.Add(pair);
        }
    }

    private void CompleteScratchChannels()
    {
        if (_completedScratch.Count == 0)
        {
            return;
        }

        _callbackScratch.Clear();
        for (int i = 0; i < _completedScratch.Count; i++)
        {
            var (key, onSettled) = _completedScratch[i];
            _channels.Remove(key);
            if (onSettled is not null)
            {
                _callbackScratch.Add(onSettled);
            }
        }

        _completedScratch.Clear();
        UpdateAttachmentState();

        // Invoke settled callbacks after detaching/updating state; copy count locally for safety.
        if (_callbackScratch.Count == 1)
        {
            var cb = _callbackScratch[0];
            _callbackScratch.Clear();
            cb();
        }
        else if (_callbackScratch.Count > 1)
        {
            var pending = _callbackScratch.ToArray();
            _callbackScratch.Clear();
            for (int i = 0; i < pending.Length; i++)
            {
                pending[i]();
            }
        }
    }

    private void UpdateAttachmentState()
    {
        if (_channels.Count > 0 && !_disposed)
        {
            if (!_isAttached)
            {
                _lastRenderingTime = TimeSpan.MinValue;
                _lastWallTimestamp = Stopwatch.GetTimestamp();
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
            _lastRenderingTime = TimeSpan.MinValue;
            _lastWallTimestamp = 0;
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
