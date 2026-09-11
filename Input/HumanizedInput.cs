using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using ExileCore2.Shared;
using CoreInput = ExileCore2.Input;

namespace MyBigCrafter.Input;

/// <summary>The input surface the crafter drives - the subset of InputHumanizer's controller it ever used.</summary>
public interface IInputController : IDisposable
{
    SyncTask<bool> KeyDown(Keys key, CancellationToken ct = default);
    SyncTask<bool> KeyUp(Keys key, bool releaseImmediately = false, CancellationToken ct = default);
    SyncTask<bool> Click(MouseButtons button, Vector2? coordinate, CancellationToken ct = default);
}

/// <summary>
/// Humanized keyboard/mouse driver, ported from the InputHumanizer plugin so the crafter has no external
/// plugin dependency: Gaussian-distributed delays around every press and click, human key-hold durations,
/// and WindMouse cursor paths (credit: https://ben.land/post/2021/04/25/windmouse-human-mouse-movement/).
/// All timing constants are the calibrated InputHumanizer-equivalent baseline; the only user controls are
/// three intent-level settings read live through the ctor funcs - input speed (delays around clicks/keys
/// and key holds), mouse speed (cursor travel time, separate so a slowed-down craft doesn't crawl the
/// cursor across the screen), and wobble (the path's wind meander). Everything bottoms out in ExileCore2's
/// Input primitives.
/// </summary>
public sealed class HumanizedInput : IInputController
{
    // Gaussian delay around key presses and clicks (ms), at 100% speed.
    private const int DelayMean = 90;
    private const int DelayStdDev = 55;
    private const int DelayMin = 87;
    private const int DelayMax = 155;
    private const int DelayFloorMs = 30; // no speed setting may push a delay below this

    // WindMouse path shape at 100% wobble/speed.
    private const double WindStrength = 4.0;      // scaled by the wobble setting
    private const double GravityStrength = 15.0;
    private const double StepSize = 30.0;         // px per step; scaled by sqrt(speed) so travel keeps up
    private const double TargetArea = 30.0;       // px radius where the path stops meandering and settles
    private const int PointDelayMinMs = 3;        // per-path-point delay range; scaled by speed
    private const int PointDelayMaxMs = 9;

    private static readonly SemaphoreSlim Lock = new(1, 1);
    private static readonly Random Rng = new();
    private static readonly double Sqrt3 = Math.Sqrt(3);
    private static readonly double Sqrt5 = Math.Sqrt(5);

    private readonly Func<int> _speedPercent;
    private readonly Func<int> _mouseSpeedPercent;
    private readonly Func<int> _wobblePercent;
    private readonly Dictionary<Keys, DateTime> _releaseNotBefore = new();
    private bool _disposed;

    /// <summary>Try-acquire semantics like InputHumanizer's bridge: null when another controller is live.</summary>
    public static HumanizedInput TryAcquire(Func<int> speedPercent, Func<int> mouseSpeedPercent, Func<int> wobblePercent)
    {
        if (!Lock.Wait(TimeSpan.Zero)) return null;
        return new HumanizedInput(speedPercent, mouseSpeedPercent, wobblePercent);
    }

    private HumanizedInput(Func<int> speedPercent, Func<int> mouseSpeedPercent, Func<int> wobblePercent)
    {
        _speedPercent = speedPercent;
        _mouseSpeedPercent = mouseSpeedPercent;
        _wobblePercent = wobblePercent;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        // Safety net under the executor's own recovery: physically lift anything still tracked as down,
        // so a throw between KeyDown and KeyUp can't leave a key held once the controller is gone.
        foreach (var key in _releaseNotBefore.Keys.ToList())
        {
            try { CoreInput.KeyUp(key); } catch { /* best-effort */ }
        }
        _releaseNotBefore.Clear();

        Lock.Release();
    }

    private double Speed() => Math.Clamp(_speedPercent(), 50, 200) / 100.0;
    private double MouseSpeed() => Math.Clamp(_mouseSpeedPercent(), 50, 200) / 100.0;
    private double Wobble() => Math.Clamp(_wobblePercent(), 0, 200) / 100.0;

    /// <summary>Gaussian delay compressed/stretched by the speed setting - the shape (relative spread) is
    /// preserved, so hold-vs-gap ratios stay human at any speed. Floored so no setting yields click trains.</summary>
    private int GenerateDelay()
    {
        var s = Speed();
        var u1 = 1.0 - Rng.NextDouble();
        var u2 = 1.0 - Rng.NextDouble();
        var gaussian = DelayMean / s + DelayStdDev / s * (Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Sin(2.0 * Math.PI * u2));
        return (int)Math.Max(Math.Max(DelayMin / s, DelayFloorMs), Math.Min(DelayMax / s, gaussian));
    }

    public async SyncTask<bool> KeyDown(Keys key, CancellationToken ct = default)
    {
        await Task.Delay(GenerateDelay(), ct);
        CoreInput.KeyDown(key);
        // Keys are held a humanized duration: KeyUp won't fire before this moment.
        _releaseNotBefore[key] = DateTime.Now.AddMilliseconds(GenerateDelay());
        return true;
    }

    public async SyncTask<bool> KeyUp(Keys key, bool releaseImmediately = false, CancellationToken ct = default)
    {
        if (!releaseImmediately && _releaseNotBefore.TryGetValue(key, out var releaseTime))
        {
            var now = DateTime.Now;
            if (now < releaseTime) await Task.Delay(releaseTime - now, ct);
        }

        CoreInput.KeyUp(key);
        _releaseNotBefore.Remove(key);
        return true;
    }

    public async SyncTask<bool> Click(MouseButtons button, Vector2? coordinate, CancellationToken ct = default)
    {
        if (coordinate != null && !await MoveMouse(coordinate.Value, ct))
            return false;

        // Delay on both sides of the click itself, same as InputHumanizer.
        await Task.Delay(GenerateDelay(), ct);
        CoreInput.Click(button);
        await Task.Delay(GenerateDelay(), ct);
        return true;
    }

    /// <summary>WindMouse path in screen coordinates, from wherever the cursor is now to <paramref name="target"/>.
    /// Travel time scales with the mouse-speed setting alone - a slowed-down craft (input speed) keeps its
    /// normal cursor travel.</summary>
    private async SyncTask<bool> MoveMouse(Vector2 target, CancellationToken ct)
    {
        var s = MouseSpeed();
        var wind = WindStrength * Wobble();
        var gravity = GravityStrength;
        // Bigger steps at higher speed (fewer points), so travel time actually shrinks instead of the
        // path just burning through hundreds of points whose delays have been clamped to 1ms.
        var maxStep = StepSize * Math.Sqrt(s);

        var start = CoreInput.ForceMousePosition;
        double curX = start.X, curY = start.Y;
        double targetX = target.X, targetY = target.Y;
        double veloX = 0, veloY = 0, windX = 0, windY = 0;

        var points = new List<(int X, int Y, int DelayMs)>();

        double dist;
        while ((dist = Hypot(curX - targetX, curY - targetY)) >= 1)
        {
            wind = Math.Min(wind, dist);

            if (dist >= TargetArea)
            {
                windX = windX / Sqrt3 + (2 * Rng.NextDouble() - 1) * wind / Sqrt5;
                windY = windY / Sqrt3 + (2 * Rng.NextDouble() - 1) * wind / Sqrt5;
            }
            else
            {
                windX /= Sqrt3;
                windY /= Sqrt3;

                if (maxStep < 3)
                    maxStep = Rng.NextDouble() * 3 + 3;
                else
                    maxStep /= Sqrt5;
            }

            veloX += windX + gravity * (targetX - curX) / dist;
            veloY += windY + gravity * (targetY - curY) / dist;

            var veloMag = Hypot(veloX, veloY);
            if (veloMag > maxStep)
            {
                var clipped = maxStep / 2 + Rng.NextDouble() * maxStep / 2;
                veloX = veloX / veloMag * clipped;
                veloY = veloY / veloMag * clipped;
            }

            curX += veloX;
            curY += veloY;

            var delay = (int)Math.Max(1, Math.Round(Rng.Next(PointDelayMinMs, PointDelayMaxMs) / s));
            points.Add(((int)Math.Round(curX), (int)Math.Round(curY), delay));
        }

        // Dispatch: skip points we're already late for (the HUD thread may stall between frames), but
        // always send the final one so the cursor lands on the target.
        var stopwatch = Stopwatch.StartNew();
        var totalDelay = TimeSpan.Zero;

        for (var i = 0; i < points.Count; i++)
        {
            var p = points[i];
            var isLastPoint = i == points.Count - 1;

            totalDelay += TimeSpan.FromMilliseconds(p.DelayMs);
            if (stopwatch.Elapsed > totalDelay && !isLastPoint)
                continue;

            CoreInput.SetCursorPos(new Vector2(p.X, p.Y));

            // Sleep only if ahead of schedule. Snapshot the remainder once - re-reading the stopwatch
            // after the check can go negative if the thread stalls, and a negative Task.Delay throws.
            var remaining = totalDelay - stopwatch.Elapsed;
            if (remaining > TimeSpan.Zero)
                await Task.Delay(remaining, ct);
        }

        return true;
    }

    private static double Hypot(double dx, double dy) => Math.Sqrt(dx * dx + dy * dy);
}
