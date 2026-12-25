using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;

namespace HaGemiSerial.App.Views.Interactions;

/// <summary>
/// Interruptible, VSync-driven damped harmonic spring animator modeled after Apple SwiftUI / macOS
/// and Argus motion physics. Runs strictly on demand via <see cref="TopLevel.RequestAnimationFrame"/>
/// with zero idle CPU usage, preserves velocity across mid-flight retargets, and settles immediately
/// during deterministic visual verification or detached/headless passes without an active render clock.
/// </summary>
internal sealed class SpringMotion2D
{
    private readonly Visual _host;
    private readonly Action<double, double, double> _apply;
    private readonly Action? _onSettled;
    private readonly Action<TimeSpan> _frameCallback;

    private double _omega;
    private double _zeta;
    private double _curX, _curY, _curScale = 1.0;
    private double _velX, _velY, _velScale;
    private double _targetX, _targetY, _targetScale = 1.0;
    private bool _running;
    private bool _rafScheduled;
    private long _lastTimestamp;

    public SpringMotion2D(
        Visual host,
        Action<double, double, double> apply,
        Action? onSettled = null,
        double omega = 22.0,
        double zeta = 0.86)
    {
        _host = host;
        _apply = apply;
        _onSettled = onSettled;
        _omega = omega;
        _zeta = zeta;
        _frameCallback = OnFrame;
    }

    public bool IsRunning => _running;
    public double CurrentX => _curX;
    public double CurrentY => _curY;
    public double CurrentScale => _curScale;

    public void Configure(double omega, double zeta)
    {
        _omega = Math.Clamp(omega, 6.0, 60.0);
        _zeta = Math.Clamp(zeta, 0.45, 1.4);
    }

    /// <summary>
    /// Starts or smoothly retargets a FLIP/spring animation from (<paramref name="startX"/>, <paramref name="startY"/>,
    /// <paramref name="startScale"/>) toward (<paramref name="targetX"/>, <paramref name="targetY"/>, <paramref name="targetScale"/>).
    /// When <paramref name="preserveVelocity"/> is true, any ongoing motion carries its momentum into the new trajectory.
    /// </summary>
    public void AnimateFrom(
        double startX,
        double startY,
        double startScale,
        double targetX,
        double targetY,
        double targetScale,
        bool preserveVelocity = true)
    {
        _targetX = targetX;
        _targetY = targetY;
        _targetScale = targetScale;

        if (App.VisualVerification is not null || TopLevel.GetTopLevel(_host) is not { } topLevel)
        {
            SnapTo(targetX, targetY, targetScale);
            return;
        }

        _curX = startX;
        _curY = startY;
        _curScale = startScale;
        if (!preserveVelocity)
        {
            _velX = 0;
            _velY = 0;
            _velScale = 0;
        }

        _apply(_curX, _curY, _curScale);
        StartLoop(topLevel);
    }

    /// <summary>
    /// Retargets the spring from its current state toward the new destination, preserving velocity.
    /// </summary>
    public void AnimateTo(double targetX, double targetY, double targetScale = 1.0)
    {
        _targetX = targetX;
        _targetY = targetY;
        _targetScale = targetScale;

        if (App.VisualVerification is not null || TopLevel.GetTopLevel(_host) is not { } topLevel)
        {
            SnapTo(targetX, targetY, targetScale);
            return;
        }

        StartLoop(topLevel);
    }

    public void SnapTo(double x, double y, double scale = 1.0)
    {
        _running = false;
        _curX = _targetX = x;
        _curY = _targetY = y;
        _curScale = _targetScale = scale;
        _velX = _velY = _velScale = 0;
        _apply(x, y, scale);
        _onSettled?.Invoke();
    }

    public void Stop()
    {
        _running = false;
        _velX = _velY = _velScale = 0;
    }

    private void StartLoop(TopLevel topLevel)
    {
        if (!_running)
        {
            _running = true;
            _lastTimestamp = Stopwatch.GetTimestamp();
        }

        if (!_rafScheduled)
        {
            _rafScheduled = true;
            topLevel.RequestAnimationFrame(_frameCallback);
        }
    }

    private void OnFrame(TimeSpan _)
    {
        _rafScheduled = false;
        if (!_running)
        {
            return;
        }

        var now = Stopwatch.GetTimestamp();
        var dt = Math.Clamp(Stopwatch.GetElapsedTime(_lastTimestamp, now).TotalSeconds, 0.001, 0.035);
        _lastTimestamp = now;

        StepSpring(ref _curX, ref _velX, _targetX, _omega, _zeta, dt);
        StepSpring(ref _curY, ref _velY, _targetY, _omega, _zeta, dt);
        StepSpring(ref _curScale, ref _velScale, _targetScale, _omega * 1.1, Math.Min(1.0, _zeta + 0.04), dt);

        var settled =
            Math.Abs(_curX - _targetX) < 0.25 && Math.Abs(_velX) < 1.5 &&
            Math.Abs(_curY - _targetY) < 0.25 && Math.Abs(_velY) < 1.5 &&
            Math.Abs(_curScale - _targetScale) < 0.0015 && Math.Abs(_velScale) < 0.02;

        if (settled)
        {
            _running = false;
            _curX = _targetX;
            _curY = _targetY;
            _curScale = _targetScale;
            _velX = _velY = _velScale = 0;
            _apply(_curX, _curY, _curScale);
            _onSettled?.Invoke();
            return;
        }

        _apply(_curX, _curY, _curScale);

        if (TopLevel.GetTopLevel(_host) is { } topLevel)
        {
            _rafScheduled = true;
            topLevel.RequestAnimationFrame(_frameCallback);
        }
        else
        {
            _running = false;
        }
    }

    internal static void StepSpring(ref double value, ref double velocity, double target, double omega, double zeta, double dt)
    {
        // Semi-implicit Euler integration with sub-stepping for high-stiffness stability on slow frames
        const int subSteps = 2;
        var h = dt / subSteps;
        var k = omega * omega;
        var c = 2.0 * zeta * omega;
        for (var i = 0; i < subSteps; i++)
        {
            var accel = k * (target - value) - c * velocity;
            velocity += accel * h;
            value += velocity * h;
        }
    }
}

/// <summary>
/// 1D damped harmonic spring with instantaneous velocity exposure for Apple/Dynamic-Island style
/// elastic indicator gliding (e.g. ActivityBar active pill elongation during rapid travel).
/// </summary>
internal sealed class SpringMotion1D
{
    private readonly Visual _host;
    private readonly Action<double, double> _apply;
    private readonly Action<TimeSpan> _frameCallback;

    private double _omega;
    private double _zeta;
    private double _cur;
    private double _vel;
    private double _target;
    private bool _initialized;
    private bool _running;
    private bool _rafScheduled;
    private long _lastTimestamp;

    public SpringMotion1D(
        Visual host,
        Action<double, double> apply,
        double omega = 24.0,
        double zeta = 0.82)
    {
        _host = host;
        _apply = apply;
        _omega = omega;
        _zeta = zeta;
        _frameCallback = OnFrame;
    }

    public double Current => _cur;

    public void AnimateTo(double target, bool instant = false)
    {
        _target = target;
        if (!_initialized || instant || App.VisualVerification is not null || TopLevel.GetTopLevel(_host) is not { } topLevel)
        {
            _initialized = true;
            _running = false;
            _cur = target;
            _vel = 0;
            _apply(_cur, 0);
            return;
        }

        if (!_running)
        {
            _running = true;
            _lastTimestamp = Stopwatch.GetTimestamp();
        }

        if (!_rafScheduled)
        {
            _rafScheduled = true;
            topLevel.RequestAnimationFrame(_frameCallback);
        }
    }

    public void Stop()
    {
        _running = false;
        _vel = 0;
    }

    private void OnFrame(TimeSpan _)
    {
        _rafScheduled = false;
        if (!_running)
        {
            return;
        }

        var now = Stopwatch.GetTimestamp();
        var dt = Math.Clamp(Stopwatch.GetElapsedTime(_lastTimestamp, now).TotalSeconds, 0.001, 0.035);
        _lastTimestamp = now;

        SpringMotion2D.StepSpring(ref _cur, ref _vel, _target, _omega, _zeta, dt);

        if (Math.Abs(_cur - _target) < 0.2 && Math.Abs(_vel) < 1.2)
        {
            _running = false;
            _cur = _target;
            _vel = 0;
            _apply(_cur, 0);
            return;
        }

        _apply(_cur, _vel);

        if (TopLevel.GetTopLevel(_host) is { } topLevel)
        {
            _rafScheduled = true;
            topLevel.RequestAnimationFrame(_frameCallback);
        }
        else
        {
            _running = false;
        }
    }
}
