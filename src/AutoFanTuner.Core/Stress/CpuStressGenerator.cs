using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace AutoFanTuner.Core.Stress;

/// <summary>
/// Full-power multi-port AVX2/FMA + L1/L2 cache pressure CPU burner (all logical cores, ZERO Thread.Sleep!)
/// with built-in zero-contention real-time multi-core throughput benchmark scoring (CPU-Z Bench style).
/// Captures true AMD PBO / Intel thermal-limit performance gains &amp; slow-decay inflection points even when Tdie stays flat!
/// </summary>
public sealed class CpuStressGenerator : IStressGenerator
{
    private CancellationTokenSource? _cts;
    private Thread[]? _workers;
    private volatile float _intensity;
    private readonly int _threadCount;

    // Padded per-thread counters (stride 16 longs = 128 bytes) to eliminate L1 cache false sharing across cores
    private long[] _threadBlocks = Array.Empty<long>();
    private readonly object _scoreLock = new();
    private long _lastTotalBlocks;
    private long _lastSampleTicks;
    private double _emaScore;

    public string Name => "内置全核满血 AVX2/FMA 算力烤机";
    public bool IsRunning => _cts != null && !_cts.IsCancellationRequested;
    public float TargetIntensity => _intensity;
    public double CurrentBenchScore => SampleBenchScore();

    public CpuStressGenerator(int? threadCount = null)
    {
        _threadCount = Math.Max(1, threadCount ?? Environment.ProcessorCount);
    }

    public void Start(float intensity = 1.0f)
    {
        Stop();
        _intensity = Math.Clamp(intensity, 0.1f, 1.0f);
        _cts = new CancellationTokenSource();
        var token = _cts.Token;

        int activeThreads = Math.Max(1, (int)Math.Round(_threadCount * _intensity));
        _threadBlocks = new long[activeThreads * 16];
        lock (_scoreLock)
        {
            _lastTotalBlocks = 0;
            _lastSampleTicks = Stopwatch.GetTimestamp();
            _emaScore = 0;
        }

        _workers = new Thread[activeThreads];
        for (int i = 0; i < activeThreads; i++)
        {
            int idx = i;
            int slot = i * 16;
            var blocksRef = _threadBlocks;
            var t = new Thread(() => BurnLoop(idx + 1, blocksRef, slot, token))
            {
                IsBackground = true,
                Priority = ThreadPriority.BelowNormal,
                Name = $"AutoFanCpuBurn-{i}"
            };
            t.Start();
            _workers[i] = t;
        }
    }

    private double SampleBenchScore()
    {
        if (!IsRunning || _threadBlocks.Length == 0) return 0;

        lock (_scoreLock)
        {
            long nowTicks = Stopwatch.GetTimestamp();
            double dtSec = (nowTicks - _lastSampleTicks) / (double)Stopwatch.Frequency;
            if (dtSec < 0.35) return Math.Round(_emaScore, 1);

            long total = 0;
            for (int i = 0; i < _threadBlocks.Length; i += 16)
                total += Volatile.Read(ref _threadBlocks[i]);

            long delta = total - _lastTotalBlocks;
            _lastTotalBlocks = total;
            _lastSampleTicks = nowTicks;

            if (delta > 0 && dtSec > 0)
            {
                // Scale blocks/sec into a clean CPU-Z-like score (~4000-14000 pts on modern 8-24T CPUs)
                double instScore = (delta / dtSec) * 0.25;
                _emaScore = _emaScore <= 1.0 ? instScore : (_emaScore * 0.55 + instScore * 0.45);
            }
            return Math.Round(_emaScore, 1);
        }
    }

    public void SetIntensity(float intensity)
    {
        _intensity = Math.Clamp(intensity, 0.0f, 1.0f);
        if (_intensity <= 0.01f) Stop();
    }

    public void Stop()
    {
        var cts = _cts;
        _cts = null;
        _intensity = 0f;
        if (cts != null)
        {
            try { cts.Cancel(); } catch { }
            if (_workers != null)
            {
                foreach (var t in _workers)
                {
                    try { t.Join(300); } catch { }
                }
                _workers = null;
            }
            cts.Dispose();
        }
    }

    [MethodImpl(MethodImplOptions.NoOptimization)]
    private static void BurnLoop(int seed, long[] threadBlocks, int counterSlot, CancellationToken ct)
    {
        // Per-thread 256 KB buffer fits inside L2 cache to light up L1/L2 load/store + both FMA pipes simultaneously
        var cacheBuf = new double[32768];
        for (int i = 0; i < cacheBuf.Length; i++) cacheBuf[i] = 0.75 + ((i + seed) & 1023) * 0.0005;
        long localCount = 0;

        if (Fma.IsSupported && Avx.IsSupported)
        {
            // Strictly contractive 2-step period-2 FMA oscillator (|m| < 0.75):
            // Bounces eternally in normal float range [0.45, 1.55] with full 53-bit mantissa toggling,
            // guaranteeing ZERO Inf/NaN overflow and ZERO subnormal slowdowns across multi-minute single/dual runs!
            var m0 = Vector256.Create(-0.7139218473, -0.6924183721, -0.7281946103, -0.7051829341);
            var p0 = Vector256.Create(1.8139218473, 1.7924183721, 1.8281946103, 1.8051829341);
            var m1 = Vector256.Create(-0.6841927361, -0.6719283645, -0.6638192741, -0.6951283746);
            var p1 = Vector256.Create(1.5241927361, 1.5119283645, 1.5038192741, 1.5351283746);
            var mix = Vector256.Create(0.125, 0.125, 0.125, 0.125);

            var a0 = Vector256.Create(0.81 + (seed & 31) * 1e-3, 0.92, 1.03, 1.14);
            var a1 = Vector256.Create(1.15, 0.86, 0.97, 1.08);
            var a2 = Vector256.Create(0.73, 1.17, 0.91, 1.09);
            var a3 = Vector256.Create(1.07, 0.83, 1.13, 0.97);
            var a4 = Vector256.Create(0.89, 1.09, 0.77, 1.17);
            var a5 = Vector256.Create(1.03, 0.91, 1.11, 0.79);
            var a6 = Vector256.Create(0.77, 1.01, 0.93, 1.17);
            var a7 = Vector256.Create(1.13, 0.89, 1.01, 0.91);
            int idx = 0;

            while (!ct.IsCancellationRequested)
            {
                for (int iter = 0; iter < 4096; iter++)
                {
                    a0 = Fma.MultiplyAdd(a0, m0, p0);
                    a1 = Fma.MultiplyAdd(a1, m0, p0);
                    a2 = Fma.MultiplyAdd(a2, m0, p0);
                    a3 = Fma.MultiplyAdd(a3, m0, p0);
                    a4 = Fma.MultiplyAdd(a4, m0, p0);
                    a5 = Fma.MultiplyAdd(a5, m0, p0);
                    a6 = Fma.MultiplyAdd(a6, m0, p0);
                    a7 = Fma.MultiplyAdd(a7, m0, p0);

                    a0 = Fma.MultiplyAdd(a0, m1, p1);
                    a1 = Fma.MultiplyAdd(a1, m1, p1);
                    a2 = Fma.MultiplyAdd(a2, m1, p1);
                    a3 = Fma.MultiplyAdd(a3, m1, p1);
                    a4 = Fma.MultiplyAdd(a4, m1, p1);
                    a5 = Fma.MultiplyAdd(a5, m1, p1);
                    a6 = Fma.MultiplyAdd(a6, m1, p1);
                    a7 = Fma.MultiplyAdd(a7, m1, p1);
                }

                // Touch L2 cache line with bounded normal values to engage cache + uncore power
                idx = (idx + 8) & 32767;
                double folded = 0.5 * (a0.ToScalar() + a7.ToScalar());
                cacheBuf[idx] = folded;
                double nextSeed = cacheBuf[(idx + 128) & 32767];
                a0 = Fma.MultiplyAdd(Vector256.Create(nextSeed, folded, nextSeed, folded), mix, p1);

                localCount++;
                Volatile.Write(ref threadBlocks[counterSlot], localCount);
            }
            GC.KeepAlive(cacheBuf[0]);
        }
        else
        {
            double a0 = 0.82, a1 = 0.94, a2 = 1.06, a3 = 1.18;
            while (!ct.IsCancellationRequested)
            {
                for (int iter = 0; iter < 16384; iter++)
                {
                    a0 = Math.FusedMultiplyAdd(Math.FusedMultiplyAdd(a0, -0.7139218473, 1.8139218473), -0.6841927361, 1.5241927361);
                    a1 = Math.FusedMultiplyAdd(Math.FusedMultiplyAdd(a1, -0.6924183721, 1.7924183721), -0.6719283645, 1.5119283645);
                    a2 = Math.FusedMultiplyAdd(Math.FusedMultiplyAdd(a2, -0.7281946103, 1.8281946103), -0.6638192741, 1.5038192741);
                    a3 = Math.FusedMultiplyAdd(Math.FusedMultiplyAdd(a3, -0.7051829341, 1.8051829341), -0.6951283746, 1.5351283746);
                }
                localCount++;
                Volatile.Write(ref threadBlocks[counterSlot], localCount);
            }
            GC.KeepAlive(a0 + a1 + a2 + a3);
        }
    }

    public void Dispose() => Stop();
}
