namespace EdgeSense.Core.Motion;

/// <summary>
/// Second-order damped spring integrator using sub-stepped semi-implicit Euler integration
/// for frame-rate-independent UI motion.
/// </summary>
public sealed class SpringSolver(double stiffness = 280.0, double damping = 24.0)
{
    private const double MaxSubStepSeconds = 0.008;
    private const double MaxFrameStepSeconds = 0.1;
    private const double SettlePositionEpsilon = 0.05;
    private const double SettleVelocityEpsilon = 0.5;

    private readonly double _stiffness = double.IsFinite(stiffness) && stiffness > 0 ? stiffness : 280.0;
    private readonly double _damping = double.IsFinite(damping) && damping >= 0 ? damping : 24.0;

    public double Position { get; private set; }
    public double Velocity { get; private set; }
    public double Target { get; private set; }

    public bool IsSettled =>
        Math.Abs(Position - Target) < SettlePositionEpsilon &&
        Math.Abs(Velocity) < SettleVelocityEpsilon;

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
