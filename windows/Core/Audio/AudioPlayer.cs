using NAudio.CoreAudioApi;
using NAudio.Wave;
using PhoneCam.Core.Protocol;

namespace PhoneCam.Core.Audio;

public sealed record AudioOutput(string Id, string Name);

/// <summary>Проигрывает микрофон телефона в выбранное устройство, например VB-Cable.</summary>
public sealed class AudioPlayer : IDisposable
{
    private static readonly TimeSpan MaxBuffered = TimeSpan.FromMilliseconds(200);
    private readonly object _lock = new();
    private BufferedWaveProvider? _buffer;
    private WasapiOut? _output;
    private AudioConfig? _config;
    private string? _deviceId;

    public event Action<string>? Error;

    /// <summary>null — звук на ПК не воспроизводится.</summary>
    public string? DeviceId
    {
        get => _deviceId;
        set
        {
            lock (_lock)
            {
                if (_deviceId == value) return;
                _deviceId = value;
                Restart();
            }
        }
    }

    public static IReadOnlyList<AudioOutput> Outputs()
    {
        using var enumerator = new MMDeviceEnumerator();
        var result = new List<AudioOutput>();
        foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            using (device) result.Add(new AudioOutput(device.ID, device.FriendlyName));
        return result;
    }

    public void Handle(Packet packet)
    {
        lock (_lock)
        {
            if (packet.Type == PacketType.AudioConfig)
            {
                var config = AudioConfig.Parse(packet.Payload);
                if (config == _config) return;
                _config = config;
                Restart();
            }
            else if (packet.Type == PacketType.AudioFrame && _buffer is { } buffer)
            {
                // Часы телефона и звуковой карты расходятся, поэтому накопленное лишнее сбрасываем.
                if (buffer.BufferedDuration > MaxBuffered) buffer.ClearBuffer();
                buffer.AddSamples(packet.Payload, 0, packet.Payload.Length);
            }
        }
    }

    public void Stop()
    {
        lock (_lock)
        {
            _config = null;
            Close();
        }
    }

    private void Restart()
    {
        Close();
        if (_config is null || _deviceId is null) return;
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            _buffer = new BufferedWaveProvider(new WaveFormat(_config.SampleRate, 16, _config.Channels))
            {
                BufferDuration = TimeSpan.FromSeconds(1),
                DiscardOnBufferOverflow = true,
            };
            _output = new WasapiOut(enumerator.GetDevice(_deviceId), AudioClientShareMode.Shared, true, 40);
            _output.Init(_buffer);
            _output.Play();
        }
        catch (Exception e)
        {
            Close();
            Error?.Invoke("Не удалось открыть звуковое устройство: " + e.Message);
        }
    }

    private void Close()
    {
        _output?.Dispose();
        _output = null;
        _buffer = null;
    }

    public void Dispose() => Stop();
}
