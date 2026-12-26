using AutoFanTuner.Core.Models;

namespace AutoFanTuner.Core.Audio;

public interface IAudioSource : IDisposable
{
    string SourceName { get; }
    bool IsConnected { get; }
    AudioSample LatestSample { get; }
    event Action<AudioSample>? SampleReceived;

    Task StartAsync(CancellationToken ct = default);
    Task StopAsync();
}
