using System.Numerics;

namespace PhoneCam.Core.Vanish;

public enum Gesture { None, Victory, Palm, Fist, Snap }

/// <summary>Узнаёт позу кисти и решает, когда жест сработал.</summary>
public sealed class GestureRecognizer
{
    private static readonly TimeSpan Hold = TimeSpan.FromMilliseconds(350);
    /// <summary>Кратковременная потеря кисти не сбрасывает удержание.</summary>
    private static readonly TimeSpan Gap = TimeSpan.FromMilliseconds(150);
    /// <summary>Руку убрали: распознавание может мигать, поэтому пауза заметно длиннее, чем Gap.</summary>
    private static readonly TimeSpan Release = TimeSpan.FromMilliseconds(700);
    private static readonly TimeSpan Cooldown = TimeSpan.FromMilliseconds(1200);
    private static readonly TimeSpan SnapWindow = TimeSpan.FromMilliseconds(300);

    private TimeSpan? _since, _seen, _fired, _contact;
    private bool _released = true;

    /// <summary>Поза на последнем кадре, для подсказки в интерфейсе.</summary>
    public Gesture Pose { get; private set; }

    public void Reset()
    {
        (_since, _seen, _fired, _contact) = (null, null, null, null);
        _released = true;
        Pose = Gesture.None;
    }

    /// <summary>true — выбранный жест выполнен. Повтор возможен после того, как руку уберут.</summary>
    public bool Update(IReadOnlyList<Hand> hands, Gesture wanted, TimeSpan now)
    {
        Pose = hands.Select(Classify).FirstOrDefault(p => p != Gesture.None);
        bool fired = wanted switch
        {
            Gesture.None => false,
            Gesture.Snap => UpdateSnap(hands, now),
            _ => UpdateHold(hands.Any(h => Classify(h) == wanted), now),
        };
        if (!fired || now - _fired < Cooldown) return false;
        _fired = now;
        if (wanted == Gesture.Snap) Pose = Gesture.Snap;
        return true;
    }

    private bool UpdateHold(bool visible, TimeSpan now)
    {
        if (visible)
        {
            _since ??= now;
            _seen = now;
        }
        else
        {
            if (_seen is null || now - _seen > Gap) _since = null;
            if (_seen is null || now - _seen > Release) _released = true;
        }
        if (!visible || !_released || _since is null || now - _since < Hold) return false;
        _released = false;
        return true;
    }

    private bool UpdateSnap(IReadOnlyList<Hand> hands, TimeSpan now)
    {
        bool snapped = false;
        foreach (var hand in hands)
        {
            var p = hand.Points;
            float palm = Vector2.Distance(p[0], p[9]);
            if (palm < 1) continue;
            float gap = Vector2.Distance(p[4], p[12]) / palm;
            if (gap < 0.32f && !Extended(p, 16) && !Extended(p, 20)) _contact = now;
            // Средний палец соскользнул с большого и ударил в ладонь.
            else if (_contact is { } contact && now - contact < SnapWindow && gap > 0.55f &&
                     Vector2.Distance(p[12], p[0]) < palm * 1.05f)
                snapped = true;
        }
        if (snapped) _contact = null;
        return snapped;
    }

    public static Gesture Classify(Hand hand)
    {
        var p = hand.Points;
        float palm = Vector2.Distance(p[0], p[9]);
        if (palm < 8) return Gesture.None;
        bool index = Extended(p, 8), middle = Extended(p, 12), ring = Extended(p, 16), pinky = Extended(p, 20);
        bool thumb = Vector2.Distance(p[4], p[17]) > Vector2.Distance(p[2], p[17]) * 1.15f &&
                     Vector2.Distance(p[4], p[5]) > palm * 0.45f;
        if (index && middle && !ring && !pinky)
        {
            var a = Vector2.Normalize(p[8] - p[5]);
            var b = Vector2.Normalize(p[12] - p[9]);
            return Vector2.Dot(a, b) < 0.985f ? Gesture.Victory : Gesture.None; // пальцы разведены хотя бы на 10°
        }
        if (index && middle && ring && pinky && thumb) return Gesture.Palm;
        bool folded = new[] { 8, 12, 16, 20 }.All(tip => Vector2.Distance(p[tip], p[0]) < palm * 1.15f);
        return !index && !middle && !ring && !pinky && !thumb && folded ? Gesture.Fist : Gesture.None;
    }

    /// <summary>
    /// Палец выпрямлен: кончик заметно дальше от запястья, чем основание. У согнутых пальцев отношение меньше 1.
    /// Проверка прямизны мягкая: на коротких пальцах соседние суставы почти совпадают и шумят.
    /// </summary>
    private static bool Extended(Vector2[] p, int tip)
    {
        var knuckle = p[tip - 3];
        float path = Vector2.Distance(knuckle, p[tip - 2]) + Vector2.Distance(p[tip - 2], p[tip - 1]) + Vector2.Distance(p[tip - 1], p[tip]);
        return path > 1 && Vector2.Distance(knuckle, p[tip]) > path * 0.45f &&
               Vector2.Distance(p[tip], p[0]) > Vector2.Distance(knuckle, p[0]) * 1.25f;
    }
}