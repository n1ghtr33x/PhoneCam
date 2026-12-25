using System.Collections.Concurrent;
using System.Diagnostics;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using PhoneCam.Core.Vanish;

namespace PhoneCam.Core.Audio;

/// <summary>Короткие звуки эффектов: встроенные синтезируются, остальные читаются из файлов.</summary>
public sealed class SoundBoard
{
    private const int Rate = 44100;
    private const double MaxSeconds = 10;

    public static IReadOnlyList<(string Id, string Title)> BuiltIn { get; } =
    [
        ("whoosh", "Свист"), ("pop", "Хлопок"), ("poof", "Пуф"), ("sparkle", "Искры"),
        ("teleport", "Телепорт"), ("zap", "Разряд"), ("boom", "Бум"), ("glass", "Стекло"),
        ("bubble", "Пузырь"),
    ];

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
        if (BuiltIn.Any(b => b.Id == sound)) return (Synthesize(sound), WaveFormat.CreateIeeeFloatWaveFormat(Rate, 1));
        using var reader = new MediaFoundationReader(sound);
        var provider = reader.ToSampleProvider();
        var samples = new List<float>();
        var buffer = new float[provider.WaveFormat.AverageBytesPerSecond / 4];
        int limit = (int)(provider.WaveFormat.SampleRate * provider.WaveFormat.Channels * MaxSeconds);
        for (int read; samples.Count < limit && (read = provider.Read(buffer, 0, buffer.Length)) > 0;)
            samples.AddRange(buffer.AsSpan(0, Math.Min(read, limit - samples.Count)));
        return (samples.ToArray(), provider.WaveFormat);
    }

    public static float[] Synthesize(string id)
    {
        double seconds = id switch { "pop" => 0.18, "bubble" => 0.3, "poof" => 0.5, "zap" => 0.45, "whoosh" => 0.7, _ => 1.1 };
        var random = new Random(7);
        var result = new float[(int)(seconds * Rate)];
        double phase = 0, low = 0, band = 0;
        // Набор частот для звонких звуков: задержка, частота, громкость.
        var chimes = Enumerable.Range(0, 14).Select(i => (At: random.NextDouble() * 0.5, Hz: 1800 + random.NextDouble() * 4200, Gain: 0.1 + random.NextDouble() * 0.15)).ToArray();

        for (int i = 0; i < result.Length; i++)
        {
            double t = (double)i / Rate, p = t / seconds, noise = random.NextDouble() * 2 - 1, value;
            double Tone(double hz)
            {
                phase += 2 * Math.PI * hz / Rate;
                return Math.Sin(phase);
            }
            double Filtered(double hz, double damping) // резонансный фильтр по шуму
            {
                double f = 2 * Math.Sin(Math.PI * Math.Min(hz, Rate / 6.0) / Rate);
                low += f * band;
                band += f * (noise - low - damping * band);
                return band;
            }
            double Chimes(double decay) => chimes.Sum(c => t < c.At ? 0 : Math.Sin(2 * Math.PI * c.Hz * (t - c.At)) * Math.Exp(-(t - c.At) * decay) * c.Gain);

            switch (id)
            {
                case "whoosh": value = Filtered(300 + 2600 * Math.Sin(p * Math.PI), 0.5) * Math.Pow(Math.Sin(p * Math.PI), 2) * 0.9; break;
                case "pop": value = Tone(900 * Math.Exp(-t * 25) + 120) * Math.Exp(-t * 28); break;
                case "poof": value = Filtered(900 * Math.Exp(-t * 6) + 150, 0.9) * Math.Exp(-t * 9) * 1.4; break;
                case "sparkle": value = Chimes(9); break;
                case "teleport": value = (Tone(200 + 1500 * p * p) * 0.4 + Chimes(7) * 0.5) * Math.Sin(p * Math.PI); break;
                case "zap": value = Math.Sign(Tone(1400 * Math.Exp(-t * 7) + 60 + 300 * noise)) * Math.Exp(-t * 9) * 0.35; break;
                case "boom": value = Tone(95 * Math.Exp(-t * 3) + 32) * Math.Exp(-t * 4) * 0.9 + Filtered(400, 0.9) * Math.Exp(-t * 14) * 0.6; break;
                case "bubble": value = Tone(300 * Math.Pow(1400 / 300.0, p)) * Math.Min(1, t / 0.03) * Math.Exp(-Math.Max(0, t - 0.03) * 25) * 0.8; break;
                case "glass": value = noise * Math.Exp(-t * 45) * 0.5 + Chimes(13) * 0.9; break;
                default: throw new ArgumentException($"Неизвестный звук {id}");
            }
            // Плавный край убирает щелчок в начале и конце.
            double edge = Math.Min(1, Math.Min(t / 0.003, (seconds - t) / 0.02));
            result[i] = (float)Math.Clamp(value * edge, -1, 1);
        }
        return result;
    }
}
