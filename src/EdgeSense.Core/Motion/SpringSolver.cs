namespace EdgeSense.Core.Motion;

/// <summary>
/// Tuning parameters and convergence thresholds for a damped spring channel.
/// </summary>
public readonly record struct SpringPreset(
    double Stiffness,
    double Damping,
    double PositionEpsilon,
    double VelocityEpsilon);

/// <summary>
/// Curated spring presets calibrated for crisp, responsive desktop UI motion.
/// </summary>
public static class SpringPresets
{
    public static readonly SpringPreset SnappyOpen = new(Stiffness: 380.0, Damping: 30.0, PositionEpsilon: 0.08, VelocityEpsilon: 0.8);
    public static readonly SpringPreset CrispClose = new(Stiffness: 460.0, Damping: 42.0, PositionEpsilon: 0.08, VelocityEpsilon: 0.8);
    public static readonly SpringPreset MicroFeedback = new(Stiffness: 420.0, Damping: 34.0, PositionEpsilon: 0.002, VelocityEpsilon: 0.02);
    public static readonly SpringPreset NormalizedOpacity = new(Stiffness: 360.0, Damping: 36.0, PositionEpsilon: 0.002, VelocityEpsilon: 0.02);
}

/// <summary>
/// Second-order damped spring integrator using sub-stepped semi-implicit Euler integration
/// for frame-rate-independent UI motion.
/// </summary>
public sealed class SpringSolver
{
    private const double MaxSubStepSeconds = 0.008;
    private const double MaxFrameStepSeconds = 0.1;
    private const double DefaultSettlePositionEpsilon = 0.05;
    private const double DefaultSettleVelocityEpsilon = 0.5;

    private double _stiffness;
    private double _damping;
    private double _positionEpsilon;
    private double _velocityEpsilon;

    public SpringSolver(
        double stiffness = 280.0,
        double damping = 24.0,
        double positionEpsilon = DefaultSettlePositionEpsilon,
        double velocityEpsilon = DefaultSettleVelocityEpsilon)
    {
        Configure(stiffness, damping, positionEpsilon, velocityEpsilon);
    }

    public SpringSolver(SpringPreset preset)
        : this(preset.Stiffness, preset.Damping, preset.PositionEpsilon, preset.VelocityEpsilon)
    {
    }

    public double Position { get; private set; }
    public double Velocity { get; private set; }
    public double Target { get; private set; }

    public bool IsSettled =>
        Math.Abs(Position - Target) < _positionEpsilon &&
        Math.Abs(Velocity) < _velocityEpsilon;

    public void Configure(SpringPreset preset) =>
        Configure(preset.Stiffness, preset.Damping, preset.PositionEpsilon, preset.VelocityEpsilon);

    public void Configure(
        double stiffness,
        double damping,
        double positionEpsilon = DefaultSettlePositionEpsilon,
        double velocityEpsilon = DefaultSettleVelocityEpsilon)
    {
        _stiffness = double.IsFinite(stiffness) && stiffness > 0 ? stiffness : 280.0;
        _damping = double.IsFinite(damping) && damping >= 0 ? damping : 24.0;
        _positionEpsilon = double.IsFinite(positionEpsilon) && positionEpsilon > 0 ? positionEpsilon : DefaultSettlePositionEpsilon;
        _velocityEpsilon = double.IsFinite(velocityEpsilon) && velocityEpsilon > 0 ? velocityEpsilon : DefaultSettleVelocityEpsilon;
    }

    public void SnapTo(double value)
    {
        if (!double.IsFinite(value))
        {
            return;
        }

        Position = value;
        Target = value;
        Velocity = 0.0;
    }

    public void Retarget(double newTarget)
    {
        if (!double.IsFinite(newTarget))
        {
            return;
        }

        Target = newTarget;
    }

    public double Step(double dtSeconds, bool reducedMotion)
    {
        if (reducedMotion)
        {
            SnapTo(Target);
            return Position;
        }

        if (!double.IsFinite(dtSeconds) || dtSeconds <= 0.0)
        {
            return Position;
        }

        if (IsSettled)
        {
            Position = Target;
            Velocity = 0.0;
            return Position;
        }

        double remaining = Math.Min(dtSeconds, MaxFrameStepSeconds);
        while (remaining > 0.0)
        {
            double dt = Math.Min(remaining, MaxSubStepSeconds);
            double acceleration = _stiffness * (Target - Position) - _damping * Velocity;
            Velocity += acceleration * dt;
            Position += Velocity * dt;
            remaining -= dt;
        }

        if (IsSettled)
        {
            Position = Target;
            Velocity = 0.0;
        }

        return Position;
    }
}
