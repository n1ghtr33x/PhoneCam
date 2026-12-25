using System.Collections.Concurrent;
using System.Diagnostics;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using PhoneCam.Core.Vanish;

namespace PhoneCam.Core.Audio;

/// <param name="Peaks">Громкость по отрезкам равной длины, 0…1.</param>
/// <param name="HitMs">Самое громкое место.</param>
public sealed record SoundShape(float[] Peaks, double LengthMs, double HitMs);

/// <summary>Короткие звуки эффектов: встроенные лежат рядом с программой в папке sounds, остальные — файлы пользователя.</summary>
public sealed class SoundBoard
{
    private const double MaxSeconds = 10;

    public static IReadOnlyList<(string Id, string Title)> BuiltIn { get; } =
    [
        ("dust", "Пыль"), ("teleport", "Телепорт"), ("glitch", "Глитч"), ("smoke", "Дым"),
        ("shatter", "Осколки"), ("dissolve", "Растворение"), ("flash", "Вспышка"), ("zoom", "Наезд камеры"),
    ];

    private const int PeakCount = 200;

    private sealed record Sound(float[] Samples, WaveFormat Format, double Hit);

    private readonly ConcurrentDictionary<(string Id, bool Reversed), Task<Sound>> _loaded = new();

    public event Action<string>? Error;

    /// <summary>Готовит звук заранее, чтобы эффект не ждал чтения файла.</summary>
    public void Preload(string sound, bool reversed)
    {
        if (!string.IsNullOrEmpty(sound)) _ = Get(sound, reversed);
    }

    /// <summary>Самое громкое место звука, мс. null — звука нет или он ещё не прочитан.</summary>
    public double? Hit(string sound, bool reversed)
    {
        if (string.IsNullOrEmpty(sound)) return null;
        var loading = Get(sound, reversed);
        // О нечитаемом файле сообщит Play.
        return Task.WaitAny([loading], 200) == 0 && loading.IsCompletedSuccessfully ? loading.Result.Hit : null;
    }

    /// <summary>Форма звука для показа. Нечитаемый файл — исключение.</summary>
    public async Task<SoundShape> ShapeAsync(string sound, bool reversed)
    {
        var (samples, format, hit) = await Get(sound, reversed);
        var peaks = new float[PeakCount];
        for (int i = 0; i < samples.Length; i++)
        {
            int peak = (int)((long)i * PeakCount / samples.Length);
            peaks[peak] = Math.Max(peaks[peak], Math.Abs(samples[i]));
        }
        return new SoundShape(peaks, samples.Length * 1000.0 / format.Channels / format.SampleRate, hit);
    }

    /// <summary>Файл удалён: под тем же именем может появиться другой.</summary>
    public void Forget(string sound)
    {
        _loaded.TryRemove((sound, false), out _);
        _loaded.TryRemove((sound, true), out _);
    }

    /// <summary>Играет в каждом из устройств со своей громкостью; null означает устройство по умолчанию.</summary>
    /// <param name="skip">Сколько миллисекунд пропустить от начала.</param>
    /// <param name="delay">Через сколько миллисекунд начать.</param>
    public void Play(string sound, bool reversed, IEnumerable<(string? Device, double Volume)> outputs, double skip = 0, double delay = 0)
    {
        var targets = outputs.Where(o => o.Volume > 0).ToList();
        if (string.IsNullOrEmpty(sound) || targets.Count == 0) return;
        var clock = Stopwatch.StartNew();
        _ = Task.Run(async () =>
        {
            var ready = new List<WasapiOut>();
            try
            {
                var (samples, format, _) = await Get(sound, reversed);
                using var enumerator = new MMDeviceEnumerator();
                var opened = new HashSet<string>();
                foreach (var (id, volume) in targets)
                {
                    try
                    {
                        var device = id is null ? enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia) : enumerator.GetDevice(id);
                        if (opened.Add(device.ID)) ready.Add(Open(device, Prepare(samples, format, volume, skip), format));
                    }
                    catch (Exception e) { Report(e); }
                }
                // Устройства уже открыты, поэтому отложенный звук начинается точно.
                double left = delay - clock.Elapsed.TotalMilliseconds;
                if (left >= 1) await Task.Delay((int)left);
            }
            catch (Exception e) { Report(e); }
            foreach (var output in ready) output.Play();
        });
    }

    private void Report(Exception e) => Error?.Invoke("Не удалось воспроизвести звук: " + e.Message);

    private static byte[] Prepare(float[] samples, WaveFormat format, double volume, double skip)
    {
        int first = Math.Min((int)(skip / 1000 * format.SampleRate) * format.Channels, samples.Length);
        // Короткое нарастание убирает щелчок, если звук начат с середины.
        double fade = first == 0 ? 1 : format.SampleRate * format.Channels * 0.003;
        var scaled = new float[samples.Length - first];
        for (int i = 0; i < scaled.Length; i++)
            scaled[i] = (float)Math.Clamp(samples[first + i] * volume * Math.Min(1, (i + 1) / fade), -1, 1);
        var bytes = new byte[scaled.Length * 4];
        Buffer.BlockCopy(scaled, 0, bytes, 0, bytes.Length);
        return bytes;
    }

    private static WasapiOut Open(MMDevice device, byte[] data, WaveFormat format)
    {
        var output = new WasapiOut(device, AudioClientShareMode.Shared, true, 50);
        output.PlaybackStopped += (_, _) => output.Dispose();
        try { output.Init(new RawSourceWaveStream(new MemoryStream(data), format)); }
        catch
        {
            output.Dispose();
            throw;
        }
        return output;
    }

    private Task<Sound> Get(string sound, bool reversed)
    {
        var key = (sound, reversed);
        // Файл мог появиться или освободиться: неудачное чтение повторяется.
        if (_loaded.TryGetValue(key, out var previous) && previous.IsFaulted) _loaded.TryRemove(key, out _);
        return _loaded.GetOrAdd(key, k => Task.Run(() =>
        {
            var (samples, format) = Load(k.Id);
            var (hit, end) = SoundTiming.Find(samples, format.Channels, format.SampleRate);
            return k.Reversed ? new Sound(Reverse(samples, format, end), format, end - hit) : new Sound(samples, format, hit);
        }));
    }

    /// <summary>Тихий хвост отбрасывается, иначе перевёрнутый звук начинался бы с тишины.</summary>
    private static float[] Reverse(float[] samples, WaveFormat format, double end)
    {
        int channels = format.Channels, frames = Math.Min(samples.Length / channels, (int)Math.Round(end / 1000 * format.SampleRate));
        var result = new float[frames * channels];
        for (int i = 0; i < frames; i++)
            Array.Copy(samples, (frames - 1 - i) * channels, result, i * channels, channels);
        return result;
    }

    private static (float[] Samples, WaveFormat Format) Load(string sound)
    {
        if (BuiltIn.Any(b => b.Id == sound)) sound = Path.Combine(AppContext.BaseDirectory, "sounds", sound + ".mp3");
        using var reader = new MediaFoundationReader(sound);
        var provider = reader.ToSampleProvider();
        var samples = new List<float>();
        var buffer = new float[provider.WaveFormat.AverageBytesPerSecond / 4];
        int limit = (int)(provider.WaveFormat.SampleRate * provider.WaveFormat.Channels * MaxSeconds);
        for (int read; samples.Count < limit && (read = provider.Read(buffer, 0, buffer.Length)) > 0;)
            samples.AddRange(buffer.AsSpan(0, Math.Min(read, limit - samples.Count)));
        return (samples.ToArray(), provider.WaveFormat);
    }
}
