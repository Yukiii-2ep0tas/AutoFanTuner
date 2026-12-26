using AutoFanTuner.Core.Models;

namespace AutoFanTuner.Core.Audio;

/// <summary>
/// Receives real-time numeric audio telemetry pushed from either:
/// 1) WebView2 native WebRTC DataChannel (EdgeOne Pages / Tencent Cloud relay), or
/// 2) Built-in local LAN HTTPS/WSS server fallback, or
/// 3) Simulated backend.
/// Raw audio never leaves the phone; only compact dBFS(A) + FFT peak metrics are received.
/// </summary>
public sealed class MobileRelayAudioSource : IAudioSource
{
    private readonly object _lock = new();
    private AudioSample _latest = new();
    private DateTime _lastPushUtc = DateTime.MinValue;

    public string SourceName { get; private set; } = "手机网页麦克风 (WebRTC / 局域网)";
    public bool IsConnected => (DateTime.UtcNow - _lastPushUtc).TotalSeconds < 3.0;
    public AudioSample LatestSample { get { lock (_lock) return _latest; } }
    public event Action<AudioSample>? SampleReceived;
    public event Action? UserAnnoyanceMarked;

    public void PushSample(double dbfsA, double rawDbfs, double peakHz, double tonalityDb, string? label = null)
    {
        var sample = new AudioSample
        {
            TimestampUtc = DateTime.UtcNow,
            DbfsA = dbfsA,
            RawDbfs = rawDbfs,
            PeakFrequencyHz = peakHz,
            TonalityProminenceDb = tonalityDb,
            Source = label ?? SourceName
        };

        lock (_lock)
        {
            if (!string.IsNullOrWhiteSpace(label)) SourceName = label;
            _latest = sample;
            _lastPushUtc = sample.TimestampUtc;
        }

        SampleReceived?.Invoke(sample);
    }

    public void NotifyAnnoyanceButtonPressed() => UserAnnoyanceMarked?.Invoke();

    public Task StartAsync(CancellationToken ct = default) => Task.CompletedTask;

    public Task StopAsync()
    {
        lock (_lock) _lastPushUtc = DateTime.MinValue;
        return Task.CompletedTask;
    }

    public void Dispose() { }
}
