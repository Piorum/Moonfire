using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace Moonfire.Shared;

public static class PrecisionTimer
{
    // Calibration lives here. The cctor runs once; the factory reads these
    // (paying the guard once per factory call, which is cold).
    private static double s_nanosecondsPerPause;

    [ModuleInitializer]
    internal static void Init() => s_nanosecondsPerPause = CalibratePauseNanoseconds();

    private static double CalibratePauseNanoseconds()
    {
        // Calculate average pause per SpinWait over 5 runs of 2000 cycles each.
        const int runIters = 5;
        const int medianRunIndex = runIters/2;
        const int cycleIters = 2000;

        double[] runs = new double[runIters];
        Stopwatch sw = new();
        for(int i = 0; i < runIters; i++)
        {
            sw.Restart();
            Thread.SpinWait(cycleIters);
            sw.Stop();

            runs[i] = sw.Elapsed.TotalNanoseconds;
        }
        runs.Sort();

        // Take median run to calculate pause per cycle
        var per = runs[medianRunIndex] / cycleIters;

        // Conservative fallback
        return per > 0 
            ? per 
            : 50;
    }

    // Factory: does all calibration-dependent math up front so the wait loop never touches static state.
    public static WaitConfiguration CreateConfiguration(TimeSpan wait, TimeSpan overshoot)
    {
        static int Clamp(int v, int lo, int hi) => v < lo ? lo : v > hi ? hi : v;

        if (wait <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(wait));
        if (overshoot <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(overshoot));

        var perPause = s_nanosecondsPerPause;          // static read, cold
        var freq = Stopwatch.Frequency;                // static read, cold
        var waitTicks = (long)(wait.TotalSeconds * freq);
        var overshootTicks = (long)(overshoot.TotalSeconds * freq);

        // Spin window: the fine phase spins for roughly the overshoot
        // budget (so granularity ≤ overshoot), but never more than a
        // fraction of the wait. This is where overshoot drives the window.
        var spinWindowTicks = Math.Min(overshootTicks, waitTicks / 4);

        // Fine iterations: one SpinWait(n) ≈ overshoot / 2, so we
        // check the clock at least twice per overshoot window.
        var fineTargetNs = overshoot.TotalNanoseconds / 2;
        var fineIters = Clamp((int)Math.Round(fineTargetNs / perPause), 1, 1000);

        // Coarse iterations: throttle Yield to ~overshoot per iteration
        // and keep it well under the spin window (≤ window/4) so the
        // coarse phase doesn't blow past the fine phase.
        var coarseTargetNs = Math.Min(overshoot.TotalNanoseconds, spinWindowTicks * 1e9 / freq / 4);
        var coarseIters = Clamp((int)Math.Round(coarseTargetNs / perPause), 1, 1000);

        return new WaitConfiguration(
            frequency: freq,
            waitTicks: waitTicks,
            spinWindowTicks: spinWindowTicks,
            fineSpinIterations: fineIters,
            coarseSpinIterations: coarseIters);
    }

    // Hot path: only config instance fields — no static access.
    public static void SpinWait(in WaitConfiguration config, CancellationToken token = default)
    {
        if (token.IsCancellationRequested)
            return;

        var start = Stopwatch.GetTimestamp();
        var target = start + config.WaitTicks;

        // Coarse phase.
        while (true)
        {
            if(token.IsCancellationRequested)
                return;

            var remaining = target - Stopwatch.GetTimestamp();
            if (remaining <= config.SpinWindowTicks)
                break;

            Thread.Yield();
            Thread.SpinWait(config.CoarseSpinIterations);
        }

        // Fine phase.
        while (Stopwatch.GetTimestamp() < target)
        {
            if(token.IsCancellationRequested)
                return;

            Thread.SpinWait(config.FineSpinIterations);
        }
    }
    public readonly struct WaitConfiguration
    {
        internal WaitConfiguration(long frequency, long waitTicks,
            long spinWindowTicks, int fineSpinIterations, int coarseSpinIterations)
        {
            Frequency = frequency;
            WaitTicks = waitTicks;
            SpinWindowTicks = spinWindowTicks;
            FineSpinIterations = fineSpinIterations;
            CoarseSpinIterations = coarseSpinIterations;
        }

        public long Frequency { get; }
        public long WaitTicks { get; }
        public long SpinWindowTicks { get; }
        public int FineSpinIterations { get; }
        public int CoarseSpinIterations { get; }
    }
}

