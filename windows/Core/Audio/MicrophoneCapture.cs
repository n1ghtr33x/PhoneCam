using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace PhoneCam.Core.Audio;

/// <summary>Слушает микрофон компьютера. Звук только передаётся подписчику и нигде не сохраняется.</summary>
public sealed class MicrophoneCapture : IDisposable
{
    private const int Rate = 48000;
    private readonly MMDevice _device;
    private readonly WasapiCapture _capture;
    private float[] _samples = [];

    /// <param name="deviceId">Пустая строка — микрофон Windows по умолчанию.</param>
    /// <param name="received">Моно, −1…1, и частота. Вызывается на потоке захвата.</param>
    public MicrophoneCapture(string deviceId, Action<ReadOnlyMemory<float>, int> received, Action<Exception> failed)
    {
        using var enumerator = new MMDeviceEnumerator();
        _device = deviceId.Length == 0
            ? enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Communications)
            : enumerator.GetDevice(deviceId);
        _capture = new WasapiCapture(_device, true, 20) { WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(Rate, 1) };
        _capture.DataAvailable += (_, e) =>
        {
            int count = e.BytesRecorded / sizeof(float);
            if (count == 0) return;
            if (_samples.Length < count) _samples = new float[count];
            MemoryMarshal.Cast<byte, float>(e.Buffer.AsSpan(0, e.BytesRecorded)).CopyTo(_samples);
            received(_samples.AsMemory(0, count), Rate);
        };
        _capture.RecordingStopped += (_, e) =>
        {
            if (e.Exception is not null) failed(e.Exception);
        };
        _capture.StartRecording();
    }

    public static IReadOnlyList<AudioOutput> Devices()
    {
        using var enumerator = new MMDeviceEnumerator();
        var result = new List<AudioOutput>();
        foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
            using (device) result.Add(new AudioOutput(device.ID, device.FriendlyName));
        return result;
    }

    public void Dispose()
    {
        _capture.Dispose();
        _device.Dispose();
    }
}
