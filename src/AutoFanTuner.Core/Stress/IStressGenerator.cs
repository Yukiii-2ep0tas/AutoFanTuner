namespace AutoFanTuner.Core.Stress;

public interface IStressGenerator : IDisposable
{
    string Name { get; }
    bool IsRunning { get; }
    float TargetIntensity { get; }
    double CurrentBenchScore => 0;

    void Start(float intensity = 1.0f);
    void SetIntensity(float intensity);
    void Stop();
}
