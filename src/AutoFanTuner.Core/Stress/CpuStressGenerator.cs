using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace AutoFanTuner.Core.Stress;

/// <summary>
/// Lightweight native C# multi-thread AVX2/FMA CPU thermal load generator.
/// Supports smooth duty-cycle intensity control (0.1..1.0) and instant stop with zero external tools.
/// </summary>
public sealed class CpuStressGenerator : IStressGenerator
{
    private CancellationTokenSource? _cts;
    private Task[]? _workers;
    private volatile float _intensity;
    private readonly int _threadCount;

    public string Name => "内置轻量 CPU 发热源 (AVX2/FMA)";
    public bool IsRunning => _cts != null && !_cts.IsCancellationRequested;
    public float TargetIntensity => _intensity;

    public CpuStressGenerator(int? threadCount = null)
    {
        // Leave 1 logical core free so telemetry sampling and safety watchdog stay ultra-responsive
        _threadCount = Math.Max(1, threadCount ?? Math.Max(1, Environment.ProcessorCount - 1));
    }

    public void Start(float intensity = 1.0f)
    {
        Stop();
        _intensity = Math.Clamp(intensity, 0.05f, 1.0f);
        _cts = new CancellationTokenSource();
        var token = _cts.Token;

        _workers = new Task[_threadCount];
        for (int i = 0; i < _threadCount; i++)
        {
            int seed = i + 1;
            _workers[i] = Task.Factory.StartNew(
                () => BurnLoop(seed, token),
                token,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default);
        }
    }

    public void SetIntensity(float intensity)
    {
        _intensity = Math.Clamp(intensity, 0.0f, 1.0f);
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
                try { Task.WaitAll(_workers, 500); } catch { }
                _workers = null;
            }
            cts.Dispose();
        }
    }

    [MethodImpl(MethodImplOptions.NoOptimization)]
    private void BurnLoop(int seed, CancellationToken ct)
    {
        // Keep data strictly in registers / L1 cache so execution units generate steady heat
        var sw = Stopwatch.StartNew();
        const double windowMs = 40.0;

        if (Fma.IsSupported && Avx.IsSupported)
        {
            var a = Vector256.Create(1.000001 + seed * 0.0001, 1.000002, 1.000003, 1.000004);
            var b = Vector256.Create(0.999999, 0.999998, 0.999997, 0.999996);
            var c = Vector256.Create(0.5, 0.25, 0.75, 0.125);
            var d = Vector256.Create(0.3, 0.6, 0.9, 0.4);

            while (!ct.IsCancellationRequested)
            {
                float duty = _intensity;
                if (duty <= 0.01f)
                {
                    Thread.Sleep(15);
                    continue;
                }

                sw.Restart();
                double activeMs = windowMs * duty;
                while (sw.Elapsed.TotalMilliseconds < activeMs && !ct.IsCancellationRequested)
                {
                    for (int k = 0; k < 4096; k++)
                    {
                        c = Fma.MultiplyAdd(a, b, c);
                        d = Fma.MultiplyAdd(b, a, d);
                        c = Avx.Subtract(c, b);
                        d = Avx.Subtract(d, a);
                    }
                }

                int sleepMs = (int)(windowMs - sw.Elapsed.TotalMilliseconds);
                if (sleepMs > 1 && duty < 0.98f)
                    Thread.Sleep(sleepMs);
            }
            GC.KeepAlive(c.ToScalar() + d.ToScalar());
        }
        else
        {
            double x = 1.00001 + seed * 0.001;
            double y = 0.99999;
            double acc = 0.5;
            while (!ct.IsCancellationRequested)
            {
                float duty = _intensity;
                if (duty <= 0.01f)
                {
                    Thread.Sleep(15);
                    continue;
                }

                sw.Restart();
                double activeMs = windowMs * duty;
                while (sw.Elapsed.TotalMilliseconds < activeMs && !ct.IsCancellationRequested)
                {
                    for (int k = 0; k < 8192; k++)
                    {
                        acc = Math.FusedMultiplyAdd(x, y, acc) - 0.99999;
                    }
                }

                int sleepMs = (int)(windowMs - sw.Elapsed.TotalMilliseconds);
                if (sleepMs > 1 && duty < 0.98f)
                    Thread.Sleep(sleepMs);
            }
            GC.KeepAlive(acc);
        }
    }

    public void Dispose() => Stop();
}
