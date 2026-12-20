// Основа перенесена из vanish-cam (https://github.com/serg2bil/vanish-cam, функция listenForSnap в vanish.js),
// Copyright Serhii Bilan, лицензия GPL-3.0, см. LICENSE-GPL3.txt рядом.
// Изменение: проверяется длительность звука, иначе согласные «т», «ч», «щ» принимаются за щелчок.
namespace PhoneCam.Core.Vanish;

/// <summary>
/// Ищет в звуке щелчок пальцами: фильтр верхних частот 2,5 кГц, громкость выше порога и в 6 раз выше среднего
/// уровня, и всё это не дольше 20 мс. Щелчок длится около 7 мс, хлопок — 11, а самые короткие согласные — от 39.
/// Звук нигде не сохраняется.
/// </summary>
public sealed class SnapListener
{
    /// <summary>Столько миллисекунд по обе стороны от пика нужно, чтобы измерить его длительность.</summary>
    private const int Reach = 45;
    private const int MaxWidthMs = 20;
    private const double CutoffHz = 2500, QualityDb = 1;

    /// <summary>Максимумы громкости по миллисекундам, по кругу.</summary>
    private readonly double[] _envelope = new double[2 * Reach + 1];
    private int _rate, _bins, _left;
    private double _bin, _b0, _b1, _b2, _a1, _a2, _x1, _x2, _y1, _y2;
    private double _noise = 0.01, _lastClick = -1e9;

    /// <summary>Порог громкости: чувствительность 0…100 → 0,40…0,03.</summary>
    public static double Threshold(double sensitivity) => 0.4 - sensitivity / 100 * 0.37;

    /// <param name="samples">Моно, −1…1.</param>
    /// <param name="endTime">Момент последнего сэмпла, мс.</param>
    /// <param name="click">Время щелчка и громкость.</param>
    public void Process(ReadOnlySpan<float> samples, int rate, double endTime, double sensitivity, Action<double, double> click)
    {
        if (rate != _rate) Configure(rate);
        double threshold = Threshold(sensitivity);
        for (int i = 0; i < samples.Length; i++)
        {
            double x = samples[i], y = _b0 * x + _b1 * _x1 + _b2 * _x2 - _a1 * _y1 - _a2 * _y2;
            (_x2, _x1, _y2, _y1) = (_x1, x, _y1, y);
            _bin = Math.Max(_bin, Math.Abs(y));
            if (--_left > 0) continue;
            _left = rate / 1000;
            _envelope[_bins++ % _envelope.Length] = _bin;
            _bin = 0;
            if (_bins < _envelope.Length) continue;

            // Проверяется миллисекунда в середине окна: после неё уже есть данные о затухании.
            double peak = _envelope[(_bins - 1 - Reach) % _envelope.Length];
            double now = endTime - (samples.Length - 1 - i) * 1000.0 / rate - Reach;
            if (peak > threshold && peak > _noise * 6 && now - _lastClick > 200 && IsSharp(peak))
            {
                _lastClick = now;
                click(now, peak);
            }
            _noise = _noise * 0.9975 + peak * 0.0025;
        }
    }

    private bool IsSharp(double peak)
    {
        int wide = 0;
        foreach (double value in _envelope)
        {
            if (value > peak) return false; // громче рядом — это не вершина
            if (value > peak * 0.25) wide++; // −12 дБ
        }
        return wide <= MaxWidthMs;
    }

    /// <summary>Биквадратный фильтр верхних частот, как BiquadFilterNode с настройками по умолчанию.</summary>
    private void Configure(int rate)
    {
        _rate = rate;
        Array.Clear(_envelope);
        (_x1, _x2, _y1, _y2, _bin) = (0, 0, 0, 0, 0);
        _bins = 0;
        _left = rate / 1000;
        double w = 2 * Math.PI * Math.Min(CutoffHz, rate * 0.45) / rate;
        double alpha = Math.Sin(w) / (2 * Math.Pow(10, QualityDb / 20)), cos = Math.Cos(w), a0 = 1 + alpha;
        _b0 = (1 + cos) / 2 / a0;
        _b1 = -(1 + cos) / a0;
        _b2 = _b0;
        _a1 = -2 * cos / a0;
        _a2 = (1 - alpha) / a0;
    }
}
