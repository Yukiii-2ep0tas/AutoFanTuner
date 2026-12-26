using AutoFanTuner.Core.Audio;
using Xunit;

namespace AutoFanTuner.Core.Tests;

public class AudioDspTests
{
    [Fact]
    public void AWeighting_AttenuatesLowFrequencyComparedTo1kHz()
    {
        const int sr = 48000;
        const int len = 4800;

        var dspLow = new AudioDsp(sr);
        var lowSine = GenerateSine(63.0, sr, len, 0.25f);
        var lowSample = dspLow.AnalyzeFrame(lowSine, "test");

        var dspMid = new AudioDsp(sr);
        var midSine = GenerateSine(1000.0, sr, len, 0.25f);
        var midSample = dspMid.AnalyzeFrame(midSine, "test");

        // IEC 61672 A-weighting at 63 Hz is roughly -26 dB relative to 1 kHz
        double diff = midSample.DbfsA - lowSample.DbfsA;
        Assert.InRange(diff, 16.0, 34.0);
    }

    [Fact]
    public void FftTonalityDetector_CatchesNarrowbandFanWhine()
    {
        const int sr = 48000;
        const int len = 4096;
        var rng = new Random(123);
        var buf = new float[len];

        // Broadband airflow noise + prominent 1200 Hz bearing whine
        for (int i = 0; i < len; i++)
        {
            float noise = (float)((rng.NextDouble() * 2.0 - 1.0) * 0.015);
            float whine = 0.08f * MathF.Sin(2f * MathF.PI * 1200f * i / sr);
            buf[i] = noise + whine;
        }

        var dsp = new AudioDsp(sr);
        var sample = dsp.AnalyzeFrame(buf, "test");

        Assert.InRange(sample.PeakFrequencyHz, 1140.0, 1260.0);
        Assert.True(sample.TonalityProminenceDb >= 10.0,
            $"Expected prominent tonal whine >= 10 dB, got {sample.TonalityProminenceDb:F2} dB");
    }

    private static float[] GenerateSine(double hz, int sr, int len, float amp)
    {
        var arr = new float[len];
        for (int i = 0; i < len; i++)
            arr[i] = amp * (float)Math.Sin(2.0 * Math.PI * hz * i / sr);
        return arr;
    }
}
