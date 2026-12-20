// Логика жестов перенесена из vanish-cam (https://github.com/serg2bil/vanish-cam, файл gestures.js),
// Copyright Serhii Bilan, лицензия GPL-3.0. Этот файл распространяется на тех же условиях:
// см. LICENSE-GPL3.txt рядом. Изменения: C#, произвольные пропорции кадра, типы вместо объектов JS.
using System.Numerics;

namespace PhoneCam.Core.Vanish;

/// <summary>21 точка кисти: Points — 0…1 в кадре, World — трёхмерные точки в метрах.</summary>
public sealed record Hand(Vector2[] Points, Vector3[] World, float Aspect = 16f / 9, float Confidence = 1);

/// <summary>Лицо в долях кадра, X и Y — левый верхний угол.</summary>
public sealed record FaceBox(float X, float Y, float Width, float Height);

public enum HandPose { None, Victory, Fist, Open }

/// <summary>Пороги из vanish-cam.</summary>
public sealed record GestureTuning
{
    public double MemeHoldMs { get; init; } = 150;
    /// <summary>Насколько резко рука должна «прилететь» к груди, доля высоты кадра. 0 — достаточно держать.</summary>
    public double MemeArrive { get; init; } = 0.15;
    public double MemeCooldownMs { get; init; } = 1500;
    /// <summary>Насколько ниже лица начинается грудь, в высотах лица.</summary>
    public double ChestLine { get; init; } = 1.25;
    /// <summary>Чувствительность к звуку щелчка, 0…100.</summary>
    public double SnapSensitivity { get; init; } = 75;
    public double SnapTouch { get; init; } = 0.45;
    public double SnapLift { get; init; } = 0.6;
    public double SnapWindowMs { get; init; } = 800;
    public double SnapReleaseMs { get; init; } = 300;
    public double SealGapMs { get; init; } = 3000;
}

public static class Poses
{
    private const float ReferenceAspect = 16f / 9;
    private const float MemeChestY = 0.62f;

    /// <summary>Точка с учётом пропорций: единица — высота кадра.</summary>
    private static Vector2 Corrected(Hand hand, int index) => new(hand.Points[index].X * hand.Aspect, hand.Points[index].Y);

    /// <summary>
    /// Указательный, средний, безымянный, мизинец: палец выпрямлен, если кончик заметно дальше от запястья,
    /// чем средний сустав. Работает при любом повороте кисти.
    /// </summary>
    public static bool[] FingersOut(Hand hand)
    {
        // Порог подобран на кадрах 16:9 без поправки на пропорции, поэтому остальные приводятся к ним.
        float stretch = hand.Aspect / ReferenceAspect;
        float Distance(int index)
        {
            var d = hand.Points[index] - hand.Points[0];
            return new Vector2(d.X * stretch, d.Y).Length();
        }
        return [Distance(8) > 1.1f * Distance(6), Distance(12) > 1.1f * Distance(10), Distance(16) > 1.1f * Distance(14), Distance(20) > 1.1f * Distance(18)];
    }

    /// <summary>Расстояние от большого пальца до среднего или указательного, в длинах ладони.</summary>
    public static float ThumbPinch(Hand hand)
    {
        var thumb = Corrected(hand, 4);
        float palm = Vector2.Distance(Corrected(hand, 0), Corrected(hand, 9));
        return new[] { 12, 11, 8 }.Min(i => Vector2.Distance(thumb, Corrected(hand, i))) / palm;
    }

    public static HandPose Classify(Hand hand, GestureTuning tuning) => FingersOut(hand) switch
    {
        [true, true, true, true] => HandPose.Open,
        // У настоящего ✌️ большой палец лежит на безымянном; на указательном или среднем — это щелчок.
        [true, true, false, false] => ThumbPinch(hand) > tuning.SnapTouch ? HandPose.Victory : HandPose.None,
        [false, false, false, false] => HandPose.Fist,
        _ => HandPose.None,
    };

    /// <summary>
    /// Готовность к щелчку: большой палец прижат к среднему, а средний поднят над ладонью. В кулаке большой тоже
    /// рядом со средним, но кончик среднего утоплен в ладонь — это видно по трёхмерным точкам.
    /// </summary>
    public static bool IsSnap(Hand hand, GestureTuning tuning)
    {
        float lift = Vector3.Distance(hand.World[12], hand.World[9]) / Vector3.Distance(hand.World[0], hand.World[9]);
        return hand.Points[0].Y < 0.85f && ThumbPinch(hand) < tuning.SnapTouch && lift > tuning.SnapLift;
    }

    /// <summary>✌️ на уровне груди. Без лица грудь — нижняя середина кадра.</summary>
    public static bool IsMeme(Hand hand, FaceBox? face, GestureTuning tuning)
    {
        if (Classify(hand, tuning) != HandPose.Victory) return false;
        var palm = hand.Points[9];
        if (face is null) return palm.Y > MemeChestY && Math.Abs(palm.X - 0.5f) < 0.3f;
        return palm.Y > face.Y + face.Height * tuning.ChestLine &&
               Math.Abs(palm.X - (face.X + face.Width / 2)) < face.Width * 2;
    }
}

public sealed record Arrival(double WindowMs, double MinMove);

public sealed record HoldOptions(double HoldMs = 300, double GraceMs = 250, Arrival? Arrive = null, double CooldownMs = 0);

/// <summary>
/// Срабатывает один раз, когда позу удержали. Короткие пропуски прощаются. Arrive требует, чтобы рука перед этим
/// прилетела издалека или вошла в кадр: просто держать позу недостаточно.
/// </summary>
public sealed class HoldTracker(Func<Hand, IReadOnlyList<Hand>, FaceBox?, bool> test, Func<HoldOptions> options)
{
    private readonly List<(double Time, Vector2[] Palms)> _history = [];
    private double? _since;
    private double _lastOn = -1e9, _until = -1e9;
    private bool _fired;

    public bool Holding { get; private set; }

    public void Reset()
    {
        (_since, _fired, Holding) = (null, false, false);
    }

    public bool Update(IReadOnlyList<Hand> hands, FaceBox? face, double now)
    {
        var o = options();
        var on = hands.Where(h => test(h, hands, face)).ToList();
        _history.Add((now, hands.Select(Palm).ToArray()));
        _history.RemoveAll(h => h.Time < now - 2000);
        if (on.Count > 0) _lastOn = now;
        else if (now - _lastOn > o.GraceMs)
        {
            Reset();
            return false;
        }
        _since ??= now;
        Holding = !_fired;
        // Решение только на кадре, где поза видна.
        if (_fired || on.Count == 0 || now - _since < o.HoldMs) return false;
        _fired = true; // сработало или нет, это удержание израсходовано
        Holding = false;
        if (now < _until) return false;
        if (o.Arrive is { } arrive && ArrivedFrom(Palm(on[0]), _since.Value, arrive.WindowMs) < arrive.MinMove) return false;
        _until = now + o.CooldownMs;
        return true;
    }

    private double ArrivedFrom(Vector2 palm, double start, double window) => _history
        .Where(h => h.Time >= start - window && h.Time <= start)
        .Select(h => h.Palms.Length == 0 ? double.PositiveInfinity : h.Palms.Min(p => Vector2.Distance(p, palm)))
        .DefaultIfEmpty(0).Max();

    private static Vector2 Palm(Hand h) => new(h.Points[9].X * h.Aspect, h.Points[9].Y);
}

/// <summary>«Печати»: ✌️, кулак, ладонь по очереди — обеими руками или одной.</summary>
public sealed class SealTracker(int hands, Func<GestureTuning> tuning)
{
    private const int Hold = 2;
    public static readonly HandPose[] Sequence = [HandPose.Victory, HandPose.Fist, HandPose.Open];
    private int _hits;
    private double _lastAt;

    /// <summary>Сколько печатей уже показано.</summary>
    public int Step { get; private set; }

    public void Reset() => Step = _hits = 0;

    public bool Update(IReadOnlyList<Hand> seen, double now)
    {
        var t = tuning();
        if (Step > 0 && now - _lastAt > t.SealGapMs) Step = 0;
        var pose = Sequence[Step];
        bool ok = hands == 2
            ? seen.Count == 2 && seen.All(h => Poses.Classify(h, t) == pose)
            : seen.Any(h => Poses.Classify(h, t) == pose);
        _hits = ok ? _hits + 1 : 0;
        if (_hits < Hold) return false;
        (_hits, _lastAt) = (0, now);
        if (++Step < Sequence.Length) return false;
        Step = 0;
        return true;
    }
}

/// <summary>
/// Звук щелчка засчитывается, только если пальцы сдвинулись: сразу после него поза должна пропасть.
/// Рука, просто застывшая в этой позе во время разговора, не срабатывает.
/// </summary>
public sealed class SnapGate
{
    private double? _at;

    public bool Waiting => _at is not null;
    public void Sound(double now) => _at = now;
    public void Cancel() => _at = null;

    /// <returns>true — щелчок, false — рука не двигалась, null — ещё ждём.</returns>
    public bool? Update(int inPose, int need, double now, double releaseMs)
    {
        if (_at is not { } at || now < at) return null;
        if (now > at + releaseMs)
        {
            _at = null;
            return false;
        }
        if (inPose >= need) return null;
        _at = null;
        return true;
    }
}

public enum GestureAction { Both, Vanish, Appear }

/// <summary>
/// Форма кисти: 20 точек относительно запястья в длинах ладони, повёрнутые пальцами вверх. Одинакова в любом месте
/// кадра и на любом расстоянии. Наклон хранится отдельно, чтобы 👍 и 👎 различались.
/// </summary>
public sealed record HandShape(float[] Points, float Angle)
{
    public static HandShape From(Hand hand)
    {
        var p = hand.Points;
        float aspect = hand.Aspect, x0 = p[0].X * aspect, y0 = p[0].Y;
        float dx = p[9].X * aspect - x0, dy = p[9].Y - y0;
        float size = Math.Max(MathF.Sqrt(dx * dx + dy * dy), 1e-6f), c = -dy / size, n = dx / size;
        var points = new float[40];
        for (int i = 1; i < 21; i++)
        {
            float x = (p[i].X * aspect - x0) / size, y = (p[i].Y - y0) / size;
            points[(i - 1) * 2] = c * x - n * y;
            points[(i - 1) * 2 + 1] = n * x + c * y;
        }
        return new HandShape(points, MathF.Atan2(dx, -dy) * 180 / MathF.PI);
    }

    /// <summary>Половина среднего отклонения точек плюс половина худшего; зеркальная рука тоже подходит.</summary>
    public float DistanceTo(HandShape other)
    {
        float One(int sign)
        {
            float sum = 0, worst = 0;
            for (int i = 0; i < Points.Length; i += 2)
            {
                float dx = sign * Points[i] - other.Points[i], dy = Points[i + 1] - other.Points[i + 1];
                float d = MathF.Sqrt(dx * dx + dy * dy);
                sum += d;
                worst = Math.Max(worst, d);
            }
            return sum / Points.Length + worst / 2;
        }
        return Math.Min(One(1), One(-1));
    }
}

/// <summary>Путь ладони записанного жеста. Unit — высота лица при записи; From и To — начало и конец относительно лица.</summary>
public sealed record GestureMove(float[][] Path, float Extent, double DurationMs, float? Unit, float[]? From, float[]? To);

/// <summary>Свой жест: форма одной или двух рук и, если рука двигалась, её путь.</summary>
public sealed record RecordedGesture
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public string Name { get; init; } = "Мой жест";
    public HandShape[] Shapes { get; init; } = [];
    public GestureMove? Move { get; init; }
    public GestureAction Action { get; init; }
    /// <summary>Допуск формы в длинах ладони: меньше — строже.</summary>
    public double Tolerance { get; init; } = 0.4;
    /// <summary>Допустимый наклон, градусы в обе стороны вместе.</summary>
    public double Turn { get; init; } = 60;
    public double HoldMs { get; init; } = 150;
    /// <summary>Допуск пути, доля его размера.</summary>
    public double MoveTolerance { get; init; } = 0.3;
    /// <summary>Насколько далеко от записанного места относительно лица можно начать и закончить; 3 и больше — где угодно.</summary>
    public double Zone { get; init; } = 1.2;

    public int Hands => Shapes.Length;

    /// <summary>0 — не похоже, 1 — точное совпадение; срабатывает от 0,5.</summary>
    public double Score(IReadOnlyList<Hand> hands)
    {
        var shapes = hands.Select(HandShape.From).ToArray();
        double One(HandShape s, HandShape t)
        {
            double tilt = Math.Abs(((s.Angle - t.Angle) % 360 + 540) % 360 - 180);
            double d = s.DistanceTo(t) / Tolerance + Math.Max(0, tilt - Turn / 2) / Turn;
            return Math.Max(0, 1 - d / 2);
        }
        if (Shapes.Length == 1) return shapes.Select(s => One(s, Shapes[0])).DefaultIfEmpty(0).Max();
        if (Shapes.Length != 2 || shapes.Length < 2) return 0;
        return Math.Max(Math.Min(One(shapes[0], Shapes[0]), One(shapes[1], Shapes[1])),
            Math.Min(One(shapes[0], Shapes[1]), One(shapes[1], Shapes[0])));
    }
}

public readonly record struct GestureFrame(IReadOnlyList<Hand> Hands, double Time, FaceBox? Face = null);

/// <summary>Точка пути ладони: единица — высота кадра.</summary>
internal readonly record struct PathPoint(float X, float Y, double Time, FaceBox? Face, bool PoseOk = false);

internal static class Motion
{
    private const int Samples = 24;
    /// <summary>Рука должна пройти столько (в высотах кадра), чтобы запись считалась движением.</summary>
    private const float MinExtent = 0.15f;

    public static PathPoint At(IReadOnlyList<Hand> hands, double time, FaceBox? face, bool ok = false) => new(
        hands.Average(h => (h.Points[0].X + h.Points[9].X) / 2 * h.Aspect),
        hands.Average(h => (h.Points[0].Y + h.Points[9].Y) / 2), time, face, ok);

    public static float[] ByFace(PathPoint p, FaceBox f, float aspect) =>
        [(p.X - (f.X + f.Width / 2) * aspect) / f.Height, (p.Y - (f.Y + f.Height / 2)) / f.Height];

    /// <summary>Путь в равноотстоящие моменты времени.</summary>
    public static float[][] Resample(IReadOnlyList<PathPoint> path)
    {
        double start = path[0].Time, end = path[^1].Time;
        var result = new float[Samples][];
        for (int i = 0, j = 0; i < Samples; i++)
        {
            double t = start + (end - start) * i / (Samples - 1);
            while (j < path.Count - 2 && path[j + 1].Time < t) j++;
            var a = path[j];
            var b = j + 1 < path.Count ? path[j + 1] : a;
            float k = b.Time > a.Time ? (float)Math.Clamp((t - a.Time) / (b.Time - a.Time), 0, 1) : 0;
            result[i] = [a.X + (b.X - a.X) * k, a.Y + (b.Y - a.Y) * k];
        }
        return result;
    }

    public static float[][] Centred(float[][] points, float unit)
    {
        float cx = points.Average(p => p[0]), cy = points.Average(p => p[1]);
        return points.Select(p => new[] { (p[0] - cx) / unit, (p[1] - cy) / unit }).ToArray();
    }

    public static float Extent(float[][] p) =>
        Math.Max(p.Max(v => v[0]) - p.Min(v => v[0]), p.Max(v => v[1]) - p.Min(v => v[1]));

    private static Vector2[] Headings(float[][] p) => p.Select((_, i) =>
    {
        var a = p[Math.Max(0, i - 1)];
        var b = p[Math.Min(p.Length - 1, i + 1)];
        var d = new Vector2(b[0] - a[0], b[1] - a[1]);
        return d.Length() > 1e-6f ? Vector2.Normalize(d) : Vector2.Zero;
    }).ToArray();

    /// <summary>
    /// Динамическая трансформация времени: среднее расстояние между путями, даже если местами рука шла быстрее.
    /// Направление движения тоже учитывается, поэтому «туда и обратно» не равно «туда».
    /// </summary>
    public static double Dtw(float[][] a, float[][] b, float headingWeight)
    {
        int n = a.Length, m = b.Length;
        var cost = new double[n, m];
        var length = new int[n, m];
        Vector2[] ha = Headings(a), hb = Headings(b);
        for (int i = 0; i < n; i++)
            for (int j = 0; j < m; j++)
            {
                var turn = (ha[i] - hb[j]) * headingWeight;
                double dx = a[i][0] - b[j][0], dy = a[i][1] - b[j][1];
                double d = Math.Sqrt(dx * dx + dy * dy + turn.LengthSquared());
                if (i == 0 && j == 0)
                {
                    (cost[0, 0], length[0, 0]) = (d, 1);
                    continue;
                }
                var (best, steps) = (double.PositiveInfinity, 0);
                void Try(int pi, int pj)
                {
                    if (pi >= 0 && pj >= 0 && cost[pi, pj] < best) (best, steps) = (cost[pi, pj], length[pi, pj]);
                }
                Try(i - 1, j - 1);
                Try(i - 1, j);
                Try(i, j - 1);
                (cost[i, j], length[i, j]) = (best + d, steps + 1);
            }
        return cost[n - 1, m - 1] / length[n - 1, m - 1];
    }

    public static GestureMove? Record(IReadOnlyList<GestureFrame> kept)
    {
        if (kept.Count < 4) return null;
        float aspect = kept[0].Hands[0].Aspect;
        var raw = kept.Select(f => At(f.Hands, f.Time, f.Face)).ToArray();
        // Медиана трёх соседних: дрожание точек не считается движением.
        float Median(int i, Func<PathPoint, float> get)
        {
            float a = get(raw[Math.Max(0, i - 1)]), b = get(raw[i]), c = get(raw[Math.Min(raw.Length - 1, i + 1)]);
            return Math.Max(Math.Min(a, b), Math.Min(Math.Max(a, b), c));
        }
        var path = raw.Select((p, i) => p with { X = Median(i, q => q.X), Y = Median(i, q => q.Y) }).ToArray();
        float extent = Extent(path.Select(p => new[] { p.X, p.Y }).ToArray());
        if (extent < MinExtent) return null; // рука стояла: это поза
        bool Still(PathPoint p, PathPoint q) => Vector2.Distance(new(p.X, p.Y), new(q.X, q.Y)) < extent * 0.03f;
        int first = 0, last = path.Length - 1;
        while (first < last - 3 && Still(path[first], path[first + 1])) first++;
        while (last > first + 3 && Still(path[last - 1], path[last])) last--;
        path = path[first..(last + 1)];

        var faces = path.Where(p => p.Face is not null).Select(p => p.Face!.Height).Order().ToArray();
        float? unit = faces.Length > path.Length / 2 ? faces[faces.Length / 2] : null;
        var points = Centred(Resample(path), unit ?? 1);
        var startFace = path.FirstOrDefault(p => p.Face is not null).Face;
        var endFace = path.LastOrDefault(p => p.Face is not null).Face;
        bool placed = unit is not null && startFace is not null && endFace is not null;
        return new GestureMove(points, Extent(points), Math.Max(300, path[^1].Time - path[0].Time), unit,
            placed ? ByFace(path[0], startFace!, aspect) : null, placed ? ByFace(path[^1], endFace!, aspect) : null);
    }
}

public static class GestureRecorder
{
    /// <summary>
    /// Строит жест по кадрам записи: берутся кадры с самым частым числом рук и медиана каждой точки, поэтому
    /// неудачный кадр не портит шаблон. null — руки не было видно.
    /// </summary>
    public static RecordedGesture? Build(IReadOnlyList<GestureFrame> frames)
    {
        var seen = frames.Where(f => f.Hands.Count > 0).ToList();
        if (seen.Count == 0) return null;
        int hands = seen.Count(f => f.Hands.Count == 2) > seen.Count / 2.0 ? 2 : 1;
        var kept = seen.Where(f => f.Hands.Count == hands).ToList();
        if (kept.Count == 0) return null;
        var shapes = kept.Select(f => f.Hands.OrderBy(h => h.Points[0].X).Select(HandShape.From).ToArray()).ToList();
        float Median(IEnumerable<float> values)
        {
            var sorted = values.Order().ToArray();
            return sorted[sorted.Length / 2];
        }
        return new RecordedGesture
        {
            Shapes = Enumerable.Range(0, hands).Select(k => new HandShape(
                Enumerable.Range(0, 40).Select(i => Median(shapes.Select(s => s[k].Points[i]))).ToArray(),
                Median(shapes.Select(s => s[k].Angle)))).ToArray(),
            Move = Motion.Record(kept),
        };
    }
}

/// <summary>
/// Жест с движением: последние 0,6…1,6 записанного времени пути ладони сравниваются с записанным путём через DTW
/// в масштабе лица. Поза должна ясно показаться хотя бы раз, начало и конец — быть у прежнего места относительно лица.
/// </summary>
public sealed class MoveTracker(RecordedGesture gesture, double cooldownMs = 1500)
{
    private const double AnyZone = 3;
    private static readonly double[] Spans = [0.6, 0.75, 0.9, 1.1, 1.3, 1.6];
    private readonly GestureMove _move = gesture.Move ?? throw new ArgumentException("Жест записан без движения");
    private readonly List<PathPoint> _path = [];
    private double _until = -1e9;

    public void Reset() => _path.Clear();

    public bool Update(IReadOnlyList<Hand> hands, FaceBox? face, double now)
    {
        var used = hands;
        if (gesture.Hands == 1 && hands.Count > 1)
        {
            // Следим за той же рукой: ближайшей к пройденному пути, а в начале — самой похожей.
            used = _path.Count > 0
                ? [hands.MinBy(h => DistanceToLast(h))!]
                : [hands.MaxBy(h => gesture.Score([h]))!];
        }
        if (used.Count < gesture.Hands)
        {
            if (_path.Count > 0 && now - _path[^1].Time > 300) Reset();
            return false;
        }
        float aspect = used[0].Aspect;
        _path.Add(Motion.At(used, now, face, gesture.Score(used) >= 0.5));
        _path.RemoveAll(p => p.Time < now - 2 * _move.DurationMs);

        float unit = _move.Unit is { } recorded ? face?.Height ?? recorded : 1;
        double best = double.PositiveInfinity;
        List<PathPoint>? hit = null;
        foreach (double span in Spans)
        {
            double start = now - span * _move.DurationMs;
            if (_path[0].Time > start + 80) continue; // пути ещё не хватает
            var window = _path.Where(p => p.Time >= start).ToList();
            // В движении рука поворачивается и смазывается, поэтому решает путь, а не поза на каждом кадре.
            if (window.Count < 5 || !window.Any(p => p.PoseOk)) continue;
            var points = Motion.Centred(Motion.Resample(window), unit);
            if (Motion.Extent(points) < _move.Extent * 0.5f) continue;
            double distance = Motion.Dtw(points, _move.Path, _move.Extent * 0.25f) / _move.Extent;
            if (distance < best) (best, hit) = (distance, window);
        }
        if (hit is null || best > gesture.MoveTolerance) return false;
        if (_move.From is { } from && _move.To is { } to && gesture.Zone < AnyZone)
        {
            bool Far(PathPoint p, float[] wanted)
            {
                if (p.Face is null) return false;
                var at = Motion.ByFace(p, p.Face, aspect);
                return Vector2.Distance(new(at[0], at[1]), new(wanted[0], wanted[1])) > gesture.Zone;
            }
            if (Far(hit[0], from) || Far(hit[^1], to)) return false;
        }
        Reset();
        if (now < _until) return false;
        _until = now + cooldownMs;
        return true;
    }

    private float DistanceToLast(Hand hand)
    {
        var p = Motion.At([hand], 0, null);
        return Vector2.Distance(new(p.X, p.Y), new(_path[^1].X, _path[^1].Y));
    }
}
