using NAudio.CoreAudioApi;
using NAudio.Wave;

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
    ];

    public event Action<string>? Error;

    /// <summary>Играет в каждом из устройств; null означает устройство по умолчанию.</summary>
    public void Play(string sound, double volume, IEnumerable<string?> devices)
    {
        if (string.IsNullOrEmpty(sound) || volume <= 0) return;
        var targets = devices.ToList();
        _ = Task.Run(() =>
        {
            try
            {
                var (samples, format) = Load(sound);
                var scaled = samples.Select(s => (float)(s * volume)).ToArray();
                var bytes = new byte[scaled.Length * 4];
                Buffer.BlockCopy(scaled, 0, bytes, 0, bytes.Length);
                using var enumerator = new MMDeviceEnumerator();
                var opened = new HashSet<string>();
                foreach (var id in targets)
                {
                    var device = id is null ? enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia) : enumerator.GetDevice(id);
                    if (opened.Add(device.ID)) Start(device, bytes, format);
                }
            }
            catch (Exception e) { Error?.Invoke("Не удалось воспроизвести звук: " + e.Message); }
        });
    }

    private static void Start(MMDevice device, byte[] data, WaveFormat format)
    {
        var output = new WasapiOut(device, AudioClientShareMode.Shared, true, 50);
        output.PlaybackStopped += (_, _) => output.Dispose();
        output.Init(new RawSourceWaveStream(new MemoryStream(data), format));
        output.Play();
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
        double seconds = id switch { "pop" => 0.18, "poof" => 0.5, "zap" => 0.45, "whoosh" => 0.7, _ => 1.1 };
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
