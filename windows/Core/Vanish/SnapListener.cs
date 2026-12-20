// Алгоритм перенесён из vanish-cam (https://github.com/serg2bil/vanish-cam, функция listenForSnap в vanish.js),
// Copyright Serhii Bilan, лицензия GPL-3.0, см. LICENSE-GPL3.txt рядом.
namespace PhoneCam.Core.Vanish;

/// <summary>
/// Ищет в звуке резкий щелчок: фильтр верхних частот 2,5 кГц, затем пик окна в 1024 сэмпла каждые 20 мс.
/// Щелчок должен быть громче порога и в 6 раз громче среднего уровня. Звук нигде не сохраняется.
/// </summary>
public sealed class SnapListener
{
    private const int Window = 1024;
    private const double CutoffHz = 2500, QualityDb = 1, StepMs = 20;

    private readonly float[] _ring = new float[Window];
    private int _rate, _position, _untilCheck;
    private double _b0, _b1, _b2, _a1, _a2, _x1, _x2, _y1, _y2;
    private double _noise = 0.01, _lastClick = -1e9;

    /// <summary>Порог громкости: чувствительность 0…100 → 0,40…0,03.</summary>
    public static double Threshold(double sensitivity) => 0.4 - sensitivity / 100 * 0.37;

    /// <param name="samples">Моно, −1…1.</param>
    /// <param name="endTime">Момент последнего сэмпла, мс.</param>
    /// <param name="click">Время и громкость. Возвращает true, если щелчок принят: тогда следующие 800 мс пропускаются.</param>
    public void Process(ReadOnlySpan<float> samples, int rate, double endTime, double sensitivity, Func<double, double, bool> click)
    {
        if (rate != _rate) Configure(rate);
        double threshold = Threshold(sensitivity);
        for (int i = 0; i < samples.Length; i++)
        {
            double x = samples[i], y = _b0 * x + _b1 * _x1 + _b2 * _x2 - _a1 * _y1 - _a2 * _y2;
            (_x2, _x1, _y2, _y1) = (_x1, x, _y1, y);
            _ring[_position] = (float)y;
            _position = (_position + 1) % Window;
            if (--_untilCheck > 0) continue;
            _untilCheck = (int)(rate * StepMs / 1000);

            double peak = 0;
            foreach (float value in _ring) peak = Math.Max(peak, Math.Abs(value));
            double now = endTime - (samples.Length - 1 - i) * 1000.0 / rate;
            if (peak > threshold && peak > _noise * 6 && now - _lastClick > 800 && click(now, peak)) _lastClick = now;
            _noise = _noise * 0.95 + peak * 0.05;
        }
    }

    /// <summary>Биквадратный фильтр верхних частот, как BiquadFilterNode с настройками по умолчанию.</summary>
    private void Configure(int rate)
    {
        _rate = rate;
        Array.Clear(_ring);
        (_x1, _x2, _y1, _y2) = (0, 0, 0, 0);
        _untilCheck = (int)(rate * StepMs / 1000);
        double w = 2 * Math.PI * Math.Min(CutoffHz, rate * 0.45) / rate;
        double alpha = Math.Sin(w) / (2 * Math.Pow(10, QualityDb / 20)), cos = Math.Cos(w), a0 = 1 + alpha;
        _b0 = (1 + cos) / 2 / a0;
        _b1 = -(1 + cos) / a0;
        _b2 = _b0;
        _a1 = -2 * cos / a0;
        _a2 = (1 - alpha) / a0;
    }
}
