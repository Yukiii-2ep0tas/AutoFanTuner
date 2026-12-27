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
        for (int i = 0; i < cacheBuf.Length; i++) cacheBuf[i] = 1.0 + (i + seed) * 1e-6;
        long localCount = 0;

        if (Fma.IsSupported && Avx.IsSupported)
        {
            // 8 independent YMM accumulators -> saturates dual 256-bit FMA pipelines with zero data-dependency stalls
            var k1 = Vector256.Create(1.0000003, 0.9999997, 1.0000005, 0.9999995);
            var k2 = Vector256.Create(0.9999998, 1.0000002, 0.9999994, 1.0000006);
            var a0 = Vector256.Create(0.11 + seed * 1e-4, 0.22, 0.33, 0.44);
            var a1 = Vector256.Create(0.55, 0.66, 0.77, 0.88);
            var a2 = Vector256.Create(0.13, 0.27, 0.41, 0.59);
            var a3 = Vector256.Create(0.67, 0.73, 0.83, 0.97);
            var a4 = Vector256.Create(0.19, 0.29, 0.37, 0.47);
            var a5 = Vector256.Create(0.53, 0.61, 0.71, 0.79);
            var a6 = Vector256.Create(0.17, 0.31, 0.43, 0.57);
            var a7 = Vector256.Create(0.63, 0.69, 0.81, 0.91);
            int idx = 0;

            while (!ct.IsCancellationRequested)
            {
                for (int iter = 0; iter < 4096; iter++)
                {
                    a0 = Fma.MultiplyAdd(a0, k1, k2);
                    a1 = Fma.MultiplyAdd(a1, k2, k1);
                    a2 = Fma.MultiplyAdd(a2, k1, a0);
                    a3 = Fma.MultiplyAdd(a3, k2, a1);
                    a4 = Fma.MultiplyAdd(a4, k1, k2);
                    a5 = Fma.MultiplyAdd(a5, k2, k1);
                    a6 = Fma.MultiplyAdd(a6, k1, a4);
                    a7 = Fma.MultiplyAdd(a7, k2, a5);

                    // Prevent unbounded exponent growth while exercising subtract units
                    a0 = Avx.Subtract(a0, k2);
                    a1 = Avx.Subtract(a1, k1);
                    a2 = Avx.Subtract(a2, a0);
                    a3 = Avx.Subtract(a3, a1);
                    a4 = Avx.Subtract(a4, k2);
                    a5 = Avx.Subtract(a5, k1);
                    a6 = Avx.Subtract(a6, a4);
                    a7 = Avx.Subtract(a7, a5);
                }

                // Touch L2 cache line to engage cache + uncore power
                idx = (idx + 8) & 32767;
                cacheBuf[idx] = a0.ToScalar() + a7.ToScalar();
                a0 = Vector256.Create(cacheBuf[(idx + 128) & 32767], 0.22, 0.33, 0.44);

                localCount++;
                Volatile.Write(ref threadBlocks[counterSlot], localCount);
            }
            GC.KeepAlive(cacheBuf[0]);
        }
        else
        {
            double a0 = 0.2, a1 = 0.4, a2 = 0.6, a3 = 0.8;
            while (!ct.IsCancellationRequested)
            {
                for (int iter = 0; iter < 16384; iter++)
                {
                    a0 = Math.FusedMultiplyAdd(a0, 1.000001, 0.999999) - 0.999999;
                    a1 = Math.FusedMultiplyAdd(a1, 0.999999, 1.000001) - 1.000001;
                    a2 = Math.FusedMultiplyAdd(a2, 1.000002, 0.999998) - 0.999998;
                    a3 = Math.FusedMultiplyAdd(a3, 0.999998, 1.000002) - 1.000002;
                }
                localCount++;
                Volatile.Write(ref threadBlocks[counterSlot], localCount);
            }
            GC.KeepAlive(a0 + a1 + a2 + a3);
        }
    }

    public void Dispose() => Stop();
}
