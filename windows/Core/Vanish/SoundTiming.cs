// Поиск удара в звуке и привязка эффекта к нему перенесены из vanish-cam (https://github.com/serg2bil/vanish-cam,
// файлы gestures.js и vanish.js), Copyright Serhii Bilan, лицензия GPL-3.0. Этот файл распространяется на тех же
// условиях: см. LICENSE-GPL3.txt рядом. Изменения: C#; если эффект длиннее разбега звука, звук ждёт.
namespace PhoneCam.Core.Vanish;

/// <summary>Когда запускать звук и эффект, мс от нажатия или жеста.</summary>
/// <param name="Skip">Сколько пропустить от начала звука.</param>
/// <param name="SoundDelay">Через сколько запустить звук.</param>
/// <param name="EffectDelay">Через сколько запустить эффект.</param>
public readonly record struct SoundPlan(double Skip, double SoundDelay, double EffectDelay);

public static class SoundTiming
{
    /// <summary>Насколько эффект может отстать от жеста ради звука, если задержку не попросили настройкой.</summary>
    private const double LeadMs = 60;

    /// <summary>Самое громкое место звука и конец слышимой части, мс.</summary>
    public static (double Hit, double End) Find(ReadOnlySpan<float> samples, int channels, int rate)
    {
        int frames = samples.Length / channels, window = Math.Max(1, rate / 50);
        var levels = new List<double>();
        for (int start = 0; start < frames; start += window)
        {
            int end = Math.Min(frames, start + window);
            double sum = 0;
            for (int i = start; i < end; i++) sum += samples[i * channels] * samples[i * channels];
            levels.Add(Math.Sqrt(sum / (end - start)));
        }
        if (levels.Count == 0) return (0, 0);
        int peak = levels.IndexOf(levels.Max());
        int cut = levels.FindIndex(peak, l => l < levels[peak] / 31.6); // −30 дБ
        return ((peak + 0.5) * window * 1000 / rate, Math.Min(frames, cut < 0 ? frames : (cut + 1) * window) * 1000.0 / rate);
    }

    /// <summary>
    /// Начало эффекта относительно начала звука. При исчезновении удар звука приходится на начало эффекта, при появлении —
    /// на его конец; offset сдвигает эффект.
    /// </summary>
    public static double Start(double hit, bool hiding, double offset, double duration) => hit + offset - (hiding ? 0 : duration);

    /// <param name="full">Играть звук с начала, даже если эффекту придётся ждать.</param>
    public static SoundPlan Plan(double hit, bool hiding, double offset, double duration, bool full = false)
    {
        double at = Start(hit, hiding, offset, duration);
        double skip = full ? 0 : Math.Clamp(at - LeadMs, 0, hit);
        return new SoundPlan(skip, Math.Max(0, -at), Math.Max(0, at - skip));
    }
}
