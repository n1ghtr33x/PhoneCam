// Набор параметров и пределы перенесены из vanish-cam (https://github.com/serg2bil/vanish-cam, файл effects.js),
// Copyright Serhii Bilan, лицензия GPL-3.0. Этот файл распространяется на тех же условиях:
// см. LICENSE-GPL3.txt рядом.
namespace PhoneCam.Core.Vanish;

public sealed record EffectParameter(string Label, double Minimum, double Maximum, double Step, double Default = 1, string Format = "{0:P0}");

/// <summary>Настройки эффектов: до двух чисел на эффект, порядок совпадает с options[] в windows/Native/Vanish.cpp.</summary>
public static class EffectOptions
{
    private const int NativeCount = 2;

    public static IReadOnlyList<EffectParameter> For(VanishEffect effect) => effect switch
    {
        VanishEffect.Dissolve => [new("Размытие", 0, 3, 0.1)],
        VanishEffect.Cut => [new("Яркость вспышки", 0, 1.3, 0.05)],
        VanishEffect.Teleport => [new("Свечение", 0, 2, 0.05), new("Цвет свечения", 0, 360, 5, 250, "{0:F0}°")],
        VanishEffect.Glitch => [new("Сила помех", 0.2, 2.5, 0.05), new("Тряска камеры", 0, 3, 0.1)],
        VanishEffect.Smoke => [new("Густота дыма", 0.2, 2, 0.05), new("Размер облака", 0.5, 2, 0.05)],
        VanishEffect.Dust => [new("Разлёт", 0.3, 2.5, 0.05), new("Размер пылинок", 1, 6, 1, 1, "{0:F0}")],
        VanishEffect.Shatter => [new("Количество осколков", 0.5, 2, 0.25), new("Разлёт", 0.3, 2.5, 0.05)],
        VanishEffect.Zoom => [new("Сила наезда", 0.2, 2.5, 0.05)],
        _ => [],
    };

    /// <summary>Сохранённые значения в допустимых пределах; чего нет — по умолчанию.</summary>
    public static double[] Values(VanishEffect effect, IReadOnlyDictionary<VanishEffect, double[]>? saved)
    {
        var values = saved?.GetValueOrDefault(effect) ?? [];
        return For(effect).Select((p, i) => i < values.Length ? Math.Clamp(values[i], p.Minimum, p.Maximum) : p.Default).ToArray();
    }

    internal static float[] ForNative(VanishOptions options)
    {
        var result = new float[NativeCount];
        var values = Values(options.Effect, options.EffectValues);
        for (int i = 0; i < values.Length; i++) result[i] = (float)values[i];
        return result;
    }
}
