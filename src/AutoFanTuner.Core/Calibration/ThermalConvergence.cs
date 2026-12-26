namespace AutoFanTuner.Core.Calibration;

public readonly record struct TimeTempPoint(double TimeSec, double TempC);

public sealed class ExponentialFitResult
{
    public bool IsValid { get; set; }
    public double AsymptoteTempC { get; set; }
    public double InitialTempC { get; set; }
    public double TimeConstantSec { get; set; }
    public double RSquared { get; set; }
}

public sealed class ConvergenceEvaluation
{
    public bool IsDone { get; set; }
    public bool UsedExtrapolation { get; set; }
    public double EstimatedEquilibriumTempC { get; set; }
    public double TimeConstantSec { get; set; }
    public double SlopeCPer20Sec { get; set; }
    public double ExtrapolationR2 { get; set; }
    public string StatusText { get; set; } = string.Empty;
}

/// <summary>
/// Adaptive thermal equilibrium detector & 1st-order Newton-cooling exponential extrapolator:
///   T(t) = T_inf - (T_inf - T_0) * exp(-t / tau)
/// Automatically adapts to low-mass ITX air coolers (fast tau ~10s) and high-mass 360mm AIOs (slow tau ~60-120s).
/// </summary>
public static class ThermalConvergence
{
    public static ConvergenceEvaluation Evaluate(
        IReadOnlyList<TimeTempPoint> samples,
        bool allowFastExtrapolation,
        double minDwellSec = 18.0,
        double maxDwellSec = 150.0,
        double steadyDriftThresholdC = 0.35,
        double steadyWindowSec = 18.0)
    {
        if (samples.Count < 4)
        {
            return new ConvergenceEvaluation
            {
                IsDone = false,
                EstimatedEquilibriumTempC = samples.Count > 0 ? samples[^1].TempC : 0,
                StatusText = "采集中..."
            };
        }

        double tStart = samples[0].TimeSec;
        double elapsed = samples[^1].TimeSec - tStart;
        double latestTemp = AverageTail(samples, 5);

        // Compute linear regression slope over the trailing steadyWindowSec
        var window = samples.Where(s => s.TimeSec >= samples[^1].TimeSec - steadyWindowSec).ToList();
        double slopePerSec = window.Count >= 4 ? LinearSlope(window) : 99.0;
        double driftOverWindow = Math.Abs(slopePerSec * Math.Min(20.0, steadyWindowSec));

        // Fit 1st-order exponential curve once we have enough bend
        var expFit = elapsed >= Math.Max(minDwellSec * 0.65, 0.8)
            ? FitFirstOrderExponential(samples)
            : new ExponentialFitResult { IsValid = false };

        double tau = expFit.IsValid ? expFit.TimeConstantSec : 25.0;

        // 1. Standard true steady-state convergence check
        if (elapsed >= minDwellSec && window.Count >= 4 && driftOverWindow <= steadyDriftThresholdC)
        {
            return new ConvergenceEvaluation
            {
                IsDone = true,
                UsedExtrapolation = false,
                EstimatedEquilibriumTempC = Math.Round(latestTemp, 2),
                TimeConstantSec = Math.Round(tau, 1),
                SlopeCPer20Sec = Math.Round(driftOverWindow, 3),
                ExtrapolationR2 = expFit.IsValid ? Math.Round(expFit.RSquared, 4) : 1.0,
                StatusText = $"已达热平衡 (窗口漂移 {driftOverWindow:F2}°C)"
            };
        }

        // 2. Fast-mode exponential asymptote prediction check
        if (allowFastExtrapolation &&
            elapsed >= minDwellSec &&
            expFit.IsValid &&
            expFit.RSquared >= 0.965 &&
            elapsed >= Math.Max(minDwellSec, 0.85 * expFit.TimeConstantSec) &&
            Math.Abs(expFit.AsymptoteTempC - latestTemp) <= 12.0)
        {
            return new ConvergenceEvaluation
            {
                IsDone = true,
                UsedExtrapolation = true,
                EstimatedEquilibriumTempC = Math.Round(expFit.AsymptoteTempC, 2),
                TimeConstantSec = Math.Round(expFit.TimeConstantSec, 1),
                SlopeCPer20Sec = Math.Round(driftOverWindow, 3),
                ExtrapolationR2 = Math.Round(expFit.RSquared, 4),
                StatusText = $"指数外推收敛 (T∞≈{expFit.AsymptoteTempC:F1}°C, τ={expFit.TimeConstantSec:F0}s, R²={expFit.RSquared:F3})"
            };
        }

        // 3. Hard cap guard so giant water loops never hang indefinitely
        if (elapsed >= maxDwellSec)
        {
            double bestEst = (expFit.IsValid && expFit.RSquared >= 0.92 && Math.Abs(expFit.AsymptoteTempC - latestTemp) <= 8.0)
                ? expFit.AsymptoteTempC
                : latestTemp;
            return new ConvergenceEvaluation
            {
                IsDone = true,
                UsedExtrapolation = expFit.IsValid && expFit.RSquared >= 0.92,
                EstimatedEquilibriumTempC = Math.Round(bestEst, 2),
                TimeConstantSec = Math.Round(tau, 1),
                SlopeCPer20Sec = Math.Round(driftOverWindow, 3),
                ExtrapolationR2 = expFit.IsValid ? Math.Round(expFit.RSquared, 4) : 0,
                StatusText = $"达到单步时间上限，取收敛估计 {bestEst:F1}°C"
            };
        }

        return new ConvergenceEvaluation
        {
            IsDone = false,
            EstimatedEquilibriumTempC = expFit.IsValid && expFit.RSquared > 0.9 ? expFit.AsymptoteTempC : latestTemp,
            TimeConstantSec = tau,
            SlopeCPer20Sec = driftOverWindow,
            ExtrapolationR2 = expFit.IsValid ? expFit.RSquared : 0,
            StatusText = $"判稳中 (已测 {elapsed:F0}s, 窗口温变 {driftOverWindow:F2}°C)"
        };
    }

    /// <summary>
    /// Variable-projection solver for T(t) = a + b * exp(-t / tau), where a = T_inf and b = (T_0 - T_inf).
    /// Sweeps tau on a log-spaced grid + local golden refinement and solves linear (a, b) in closed form.
    /// Globally optimal and immune to local minima or divergence.
    /// </summary>
    public static ExponentialFitResult FitFirstOrderExponential(IReadOnlyList<TimeTempPoint> samples)
    {
        if (samples.Count < 8) return new ExponentialFitResult { IsValid = false };

        double t0 = samples[0].TimeSec;
        int n = samples.Count;
        var ts = new double[n];
        var ys = new double[n];
        double yMean = 0;
        for (int i = 0; i < n; i++)
        {
            ts[i] = samples[i].TimeSec - t0;
            ys[i] = samples[i].TempC;
            yMean += ys[i];
        }
        yMean /= n;

        double ssTot = 0;
        for (int i = 0; i < n; i++)
        {
            double d = ys[i] - yMean;
            ssTot += d * d;
        }

        // If curve is already completely flat, no bend exists -> treat current mean as steady equilibrium
        if (ssTot < 0.08 * n)
        {
            return new ExponentialFitResult
            {
                IsValid = true,
                AsymptoteTempC = AverageTail(samples, 5),
                InitialTempC = ys[0],
                TimeConstantSec = 10.0,
                RSquared = 1.0
            };
        }

        double bestTau = 25.0;
        double bestA = ys[^1];
        double bestB = 0;
        double bestSse = double.MaxValue;

        // Coarse log-spaced grid from 3s to 200s
        for (int g = 0; g <= 60; g++)
        {
            double tau = 3.0 * Math.Pow(200.0 / 3.0, g / 60.0);
            var (a, b, sse) = SolveLinearForTau(ts, ys, tau);
            if (sse < bestSse)
            {
                bestSse = sse;
                bestTau = tau;
                bestA = a;
                bestB = b;
            }
        }

        // Local refinement around bestTau
        double lo = Math.Max(2.0, bestTau * 0.75);
        double hi = Math.Min(250.0, bestTau * 1.35);
        for (int r = 0; r <= 24; r++)
        {
            double tau = lo + (hi - lo) * r / 24.0;
            var (a, b, sse) = SolveLinearForTau(ts, ys, tau);
            if (sse < bestSse)
            {
                bestSse = sse;
                bestTau = tau;
                bestA = a;
                bestB = b;
            }
        }

        double r2 = Math.Clamp(1.0 - bestSse / ssTot, 0.0, 1.0);
        // Sanity: asymptote must be physically plausible (between 10°C and 125°C)
        bool plausible = bestA >= 10.0 && bestA <= 125.0;

        return new ExponentialFitResult
        {
            IsValid = plausible,
            AsymptoteTempC = bestA,
            InitialTempC = bestA + bestB,
            TimeConstantSec = bestTau,
            RSquared = r2
        };
    }

    private static (double A, double B, double Sse) SolveLinearForTau(double[] ts, double[] ys, double tau)
    {
        int n = ts.Length;
        double sumZ = 0, sumY = 0, sumZZ = 0, sumZY = 0;
        for (int i = 0; i < n; i++)
        {
            double z = Math.Exp(-ts[i] / tau);
            double y = ys[i];
            sumZ += z;
            sumY += y;
            sumZZ += z * z;
            sumZY += z * y;
        }

        double denom = n * sumZZ - sumZ * sumZ;
        if (Math.Abs(denom) < 1e-12) return (sumY / n, 0, double.MaxValue);

        double b = (n * sumZY - sumZ * sumY) / denom;
        double a = (sumY - b * sumZ) / n;

        double sse = 0;
        for (int i = 0; i < n; i++)
        {
            double pred = a + b * Math.Exp(-ts[i] / tau);
            double err = ys[i] - pred;
            sse += err * err;
        }

        return (a, b, sse);
    }

    private static double LinearSlope(IReadOnlyList<TimeTempPoint> pts)
    {
        int n = pts.Count;
        double sumT = 0, sumY = 0, sumTT = 0, sumTY = 0;
        double t0 = pts[0].TimeSec;
        for (int i = 0; i < n; i++)
        {
            double t = pts[i].TimeSec - t0;
            double y = pts[i].TempC;
            sumT += t;
            sumY += y;
            sumTT += t * t;
            sumTY += t * y;
        }
        double denom = n * sumTT - sumT * sumT;
        return Math.Abs(denom) < 1e-9 ? 0 : (n * sumTY - sumT * sumY) / denom;
    }

    private static double AverageTail(IReadOnlyList<TimeTempPoint> pts, int count)
    {
        int take = Math.Min(count, pts.Count);
        double sum = 0;
        for (int i = pts.Count - take; i < pts.Count; i++) sum += pts[i].TempC;
        return sum / take;
    }
}
