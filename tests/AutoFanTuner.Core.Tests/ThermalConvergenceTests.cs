using AutoFanTuner.Core.Calibration;
using Xunit;

namespace AutoFanTuner.Core.Tests;

public class ThermalConvergenceTests
{
    [Fact]
    public void FirstOrderExponentialFitter_PredictsSlowAioAsymptoteFromEarlyBend()
    {
        // Simulate a 360mm AIO: T0 = 48°C, true equilibrium T_inf = 82°C, slow tau = 45s
        // Observe ONLY the first 48 seconds (still ~11°C below equilibrium!)
        var samples = new List<TimeTempPoint>();
        for (int t = 0; t <= 48; t += 2)
        {
            double temp = 82.0 - 34.0 * Math.Exp(-t / 45.0);
            samples.Add(new TimeTempPoint(t, temp));
        }

        var fit = ThermalConvergence.FitFirstOrderExponential(samples);
        Assert.True(fit.IsValid);
        Assert.True(fit.RSquared > 0.995, $"Expected R² > 0.995, got {fit.RSquared}");
        Assert.InRange(fit.AsymptoteTempC, 80.5, 83.5);
        Assert.InRange(fit.TimeConstantSec, 41.0, 49.0);
    }

    [Fact]
    public void AdaptiveConvergence_StandardWaitsForFlat_FastExtrapolatesEarly()
    {
        var risingSamples = new List<TimeTempPoint>();
        for (int t = 0; t <= 42; t += 2)
        {
            double temp = 78.0 - 28.0 * Math.Exp(-t / 35.0);
            risingSamples.Add(new TimeTempPoint(t, temp));
        }

        // At t=42s, still rising ~4.5°C per 20s -> Standard mode keeps waiting, Fast mode finishes via extrapolation!
        var stdEval = ThermalConvergence.Evaluate(risingSamples, allowFastExtrapolation: false, minDwellSec: 20);
        var fastEval = ThermalConvergence.Evaluate(risingSamples, allowFastExtrapolation: true, minDwellSec: 20);

        Assert.False(stdEval.IsDone);
        Assert.True(fastEval.IsDone);
        Assert.True(fastEval.UsedExtrapolation);
        Assert.InRange(fastEval.EstimatedEquilibriumTempC, 76.5, 79.5);

        // Once flat at t=140..180s -> Standard mode converges cleanly without needing extrapolation
        var flatSamples = new List<TimeTempPoint>();
        for (int t = 0; t <= 160; t += 2)
        {
            double temp = 78.0 - 28.0 * Math.Exp(-t / 22.0);
            flatSamples.Add(new TimeTempPoint(t, temp));
        }
        var flatEval = ThermalConvergence.Evaluate(flatSamples, allowFastExtrapolation: false, minDwellSec: 20);
        Assert.True(flatEval.IsDone);
        Assert.False(flatEval.UsedExtrapolation);
        Assert.InRange(flatEval.EstimatedEquilibriumTempC, 77.5, 78.5);
    }
}
