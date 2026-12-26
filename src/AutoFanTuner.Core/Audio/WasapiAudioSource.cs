using NAudio.CoreAudioApi;
using NAudio.Wave;
using AutoFanTuner.Core.Models;

namespace AutoFanTuner.Core.Audio;

/// <summary>
/// Zero-setup native Windows WASAPI local microphone audio source.
/// Ideal when the user already has a desktop/headset/webcam microphone placed near ear position.
/// </summary>
public sealed class WasapiAudioSource : IAudioSource
{
    private readonly string? _deviceId;
    private WasapiCapture? _capture;
    private AudioDsp? _dsp;
    private readonly List<float> _ring = new(4096);
    private readonly object _lock = new();
    private AudioSample _latest = new();

    public string SourceName { get; private set; } = "本机麦克风 (WASAPI)";
    public bool IsConnected { get; private set; }
    public AudioSample LatestSample { get { lock (_lock) return _latest; } }
    public event Action<AudioSample>? SampleReceived;

    public WasapiAudioSource(string? deviceId = null)
    {
        _deviceId = deviceId;
    }

    public static List<AudioDeviceInfo> ListCaptureDevices()
    {
        var list = new List<AudioDeviceInfo>();
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            string? defaultId = null;
            try
            {
                defaultId = enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Multimedia)?.ID;
            }
            catch { }

            foreach (var dev in enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
            {
                list.Add(new AudioDeviceInfo
                {
                    Id = dev.ID,
                    Name = dev.FriendlyName,
                    IsDefault = dev.ID == defaultId
                });
            }
        }
        catch { }
        return list;
    }

    public Task StartAsync(CancellationToken ct = default)
    {
        using var enumerator = new MMDeviceEnumerator();
        MMDevice device = !string.IsNullOrWhiteSpace(_deviceId)
            ? enumerator.GetDevice(_deviceId)
            : enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Multimedia);

        SourceName = $"本机麦克风: {device.FriendlyName}";
        _capture = new WasapiCapture(device);
        var fmt = _capture.WaveFormat;
        _dsp = new AudioDsp(fmt.SampleRate);
        int windowSamples = Math.Max(2048, fmt.SampleRate / 10); // ~100ms analysis window

        _capture.DataAvailable += (_, e) =>
        {
            if (e.BytesRecorded <= 0 || _dsp == null) return;
            var mono = ExtractMonoFloats(e.Buffer, e.BytesRecorded, fmt);
            lock (_lock)
            {
                _ring.AddRange(mono);
                if (_ring.Count >= windowSamples)
                {
                    var span = _ring.ToArray();
                    _ring.Clear();
                    var sample = _dsp.AnalyzeFrame(span, SourceName);
                    _latest = sample;
                    SampleReceived?.Invoke(sample);
                }
            }
        };

        _capture.RecordingStopped += (_, _) => IsConnected = false;
        _capture.StartRecording();
        IsConnected = true;
        return Task.CompletedTask;
    }

    private static float[] ExtractMonoFloats(byte[] buffer, int bytesRecorded, WaveFormat fmt)
    {
        int channels = Math.Max(1, fmt.Channels);
        if (fmt.Encoding == WaveFormatEncoding.IeeeFloat || fmt.BitsPerSample == 32)
        {
            int frameCount = bytesRecorded / (4 * channels);
            var res = new float[frameCount];
            for (int i = 0; i < frameCount; i++)
            {
                float sum = 0;
                for (int ch = 0; ch < channels; ch++)
                    sum += BitConverter.ToSingle(buffer, (i * channels + ch) * 4);
                res[i] = sum / channels;
            }
            return res;
        }
        else
        {
            int frameCount = bytesRecorded / (2 * channels);
            var res = new float[frameCount];
            for (int i = 0; i < frameCount; i++)
            {
                float sum = 0;
                for (int ch = 0; ch < channels; ch++)
                    sum += BitConverter.ToInt16(buffer, (i * channels + ch) * 2) / 32768f;
                res[i] = sum / channels;
            }
            return res;
        }
    }

    public Task StopAsync()
    {
        IsConnected = false;
        if (_capture != null)
        {
            try { _capture.StopRecording(); } catch { }
            _capture.Dispose();
            _capture = null;
        }
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        StopAsync().GetAwaiter().GetResult();
    }
}
