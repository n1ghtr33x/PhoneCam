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

/// <summary>Пороги из vanish-cam; SnapMove добавлен здесь.</summary>
public sealed record GestureTuning
{
    public double MemeHoldMs { get; init; } = 150;
    /// <summary>Насколько резко рука должна «прилететь» к груди, доля высоты кадра. 0 — достаточно держать.</summary>
    public double MemeArrive { get; init; } = 0.15;
    public double MemeCooldownMs { get; init; } = 1500;
    /// <summary>Насколько ниже лица начинается грудь, в высотах лица.</summary>
    public double ChestLine { get; init; } = 1.25;
    /// <summary>Чувствительность к звуку щелчка, 0…100. Тихий щелчок слышен с 90, а при 95 срабатывает и опущенная от лица рука.</summary>
    public double SnapSensitivity { get; init; } = 90;
    public double SnapTouch { get; init; } = 0.45;
    public double SnapLift { get; init; } = 0.6;
    /// <summary>Рывок среднего пальца в длинах ладони: при удержании дрожание до 0,32, при щелчке — от 0,66.</summary>
    public double SnapMove { get; init; } = 0.45;
    public double SnapWindowMs { get; init; } = 800;
    public double SnapReleaseMs { get; init; } = 300;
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

/// <summary>Один повтор жеста при записи.</summary>
public sealed record GestureTake(HandShape[] Shapes, GestureMove? Move);

/// <summary>Свой жест: форма одной или двух рук и, если рука двигалась, её путь.</summary>
public sealed record RecordedGesture
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public string Name { get; init; } = "Мой жест";
    public HandShape[] Shapes { get; init; } = [];
    public GestureMove? Move { get; init; }
    /// <summary>Повторы: жест сравнивается с каждым. Пусто у старых записей, у них скорость не учитывается.</summary>
    public GestureTake[] Takes { get; init; } = [];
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
    public const double AnyZone = 3;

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
        double Best(HandShape[] wanted)
        {
            if (wanted.Length == 1) return shapes.Select(s => One(s, wanted[0])).DefaultIfEmpty(0).Max();
            if (wanted.Length != 2 || shapes.Length < 2) return 0;
            return Math.Max(Math.Min(One(shapes[0], wanted[0]), One(shapes[1], wanted[1])),
                Math.Min(One(shapes[0], wanted[1]), One(shapes[1], wanted[0])));
        }
        return Takes.Length == 0 ? Best(Shapes) : Takes.Max(t => Best(t.Shapes));
    }

    /// <summary>Добавляет повторы. Допуски берутся из разброса первых повторов, дальше ими управляет пользователь.</summary>
    public RecordedGesture WithTakes(IReadOnlyList<GestureTake> added)
    {
        GestureTake[] old = Takes.Length > 0 || Shapes.Length == 0 ? Takes : [new(Shapes, Move)];
        var result = this with
        {
            Takes = old.Concat(added).TakeLast(MaxTakes).ToArray(),
            Shapes = Shapes.Length > 0 ? Shapes : added[0].Shapes, Move = Move ?? added[0].Move,
        };
        if (Takes.Length > 0) return result;
        // Насколько самый непохожий повтор далёк от ближайшего к нему.
        double Spread(Func<GestureTake, GestureTake, double> distance) => added.Count < 2 ? 0
            : added.Max(a => added.Where(b => b != a).Min(b => distance(a, b)));
        return result with
        {
            Tolerance = Math.Clamp(2 * Spread(GestureSession.PoseDistance), 0.3, 0.55),
            MoveTolerance = Math.Clamp(1.5 * Spread(GestureSession.MoveDistance), 0.25, 0.33),
        };
    }

    // ponytail: старые повторы вытесняются по кругу; выбирать самые непохожие, если 20 окажется мало.
    private const int MaxTakes = 20;
}

public readonly record struct GestureFrame(IReadOnlyList<Hand> Hands, double Time, FaceBox? Face = null);

/// <summary>Линия для превью в долях кадра: записанный путь жеста или след руки.</summary>
public sealed record GesturePath(Vector2[] Points, bool Recorded)
{
    /// <summary>След руки во время записи.</summary>
    public static GesturePath Trail(IReadOnlyList<GestureFrame> frames) => new(GestureRecorder.Kept(frames).Select(f =>
    {
        var p = Motion.At(f.Hands, f.Time, null);
        return new Vector2(p.X / f.Hands[0].Aspect, p.Y);
    }).ToArray(), false);
}

/// <summary>Точка пути ладони: единица — высота кадра.</summary>
internal readonly record struct PathPoint(float X, float Y, double Time, FaceBox? Face, bool PoseOk = false);

internal static class Motion
{
    private const int Samples = 24;
    /// <summary>Рука должна пройти столько (в высотах кадра), чтобы запись считалась движением.</summary>
    private const float MinExtent = 0.15f;
    private const double MinMoveMs = 300;
    /// <summary>Короче — это разворот руки при взмахе туда и обратно, а не конец жеста.</summary>
    private const double PauseMs = 450;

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

    /// <summary>
    /// Насколько движение отличается от повтора: место, направление и скорость в каждой точке, в долях размера жеста.
    /// Вдвое медленнее — примерно 0,5, в обратную сторону — около 2.
    /// </summary>
    public static double Distance(float[][] points, double durationMs, GestureMove take)
    {
        var wanted = Velocities(take.Path, take.DurationMs);
        float scale = take.Extent / Math.Max(1e-6f, MathF.Sqrt(wanted.Average(v => v.LengthSquared())));
        return Dtw(points, take.Path, Scale(Velocities(points, durationMs), scale), Scale(wanted, scale)) / take.Extent;
    }

    /// <summary>Сравнение для старых записей: место и направление без скорости.</summary>
    public static double DistanceAnySpeed(float[][] points, GestureMove move) => Dtw(points, move.Path,
        Scale(Headings(points), move.Extent * 0.25f), Scale(Headings(move.Path), move.Extent * 0.25f)) / move.Extent;

    private static Vector2[] Scale(Vector2[] v, float k) => v.Select(x => x * k).ToArray();

    /// <summary>Скорость в единицах пути за секунду; по соседям через одного, чтобы дрожание точек не мешало.</summary>
    private static Vector2[] Velocities(float[][] p, double durationMs) => p.Select((_, i) =>
    {
        int a = Math.Max(0, i - 2), b = Math.Min(p.Length - 1, i + 2);
        float seconds = (float)(durationMs / 1000 * (b - a) / (p.Length - 1));
        return new Vector2(p[b][0] - p[a][0], p[b][1] - p[a][1]) / seconds;
    }).ToArray();

    private static Vector2[] Headings(float[][] p) => p.Select((_, i) =>
    {
        var a = p[Math.Max(0, i - 1)];
        var b = p[Math.Min(p.Length - 1, i + 1)];
        var d = new Vector2(b[0] - a[0], b[1] - a[1]);
        return d.Length() > 1e-6f ? Vector2.Normalize(d) : Vector2.Zero;
    }).ToArray();

    /// <summary>
    /// Динамическая трансформация времени: среднее расстояние между путями, даже если местами рука шла быстрее.
    /// Направление или скорость в каждой точке тоже учитываются, поэтому «туда и обратно» не равно «туда».
    /// </summary>
    private static double Dtw(float[][] a, float[][] b, Vector2[] ha, Vector2[] hb)
    {
        int n = a.Length, m = b.Length;
        var cost = new double[n, m];
        var length = new int[n, m];
        for (int i = 0; i < n; i++)
            for (int j = 0; j < m; j++)
            {
                var turn = ha[i] - hb[j];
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

    /// <summary>Медиана трёх соседних: дрожание точек не считается движением.</summary>
    private static PathPoint[] Smooth(IReadOnlyList<GestureFrame> kept)
    {
        var raw = kept.Select(f => At(f.Hands, f.Time, f.Face)).ToArray();
        float Median(int i, Func<PathPoint, float> get)
        {
            float a = get(raw[Math.Max(0, i - 1)]), b = get(raw[i]), c = get(raw[Math.Min(raw.Length - 1, i + 1)]);
            return Math.Max(Math.Min(a, b), Math.Min(Math.Max(a, b), c));
        }
        return raw.Select((p, i) => p with { X = Median(i, q => q.X), Y = Median(i, q => q.Y) }).ToArray();
    }

    private static float Extent(IReadOnlyList<PathPoint> path) =>
        path.Count == 0 ? 0 : Extent(path.Select(p => new[] { p.X, p.Y }).ToArray());

    public static bool Moved(IReadOnlyList<GestureFrame> kept) => Extent(Smooth(kept)) >= MinExtent;

    /// <summary>Рука прошла путь и замерла или ушла из кадра.</summary>
    public static bool Stopped(IReadOnlyList<GestureFrame> kept, double now)
    {
        var path = Smooth(kept);
        float extent = Extent(path);
        if (Extent(path.Where(p => p.Time <= now - PauseMs).ToArray()) < Math.Max(MinExtent, extent * 0.9f)) return false;
        return Extent(path.Where(p => p.Time >= now - PauseMs).ToArray()) < extent * 0.1f;
    }

    public static GestureMove? Record(IReadOnlyList<GestureFrame> kept)
    {
        if (kept.Count < 4) return null;
        float aspect = kept[0].Hands[0].Aspect;
        var path = Smooth(kept);
        float extent = Extent(path);
        if (extent < MinExtent) return null; // рука стояла: это поза
        // Сравниваем с местом, где рука стояла, а не с соседним кадром: иначе дрожание сходит за движение.
        bool Still(PathPoint p, PathPoint q) => Vector2.Distance(new(p.X, p.Y), new(q.X, q.Y)) < extent * 0.1f;
        int first = 0, last = path.Length - 1;
        // Короче MinMoveMs не обрезаем: иначе у быстрого взмаха останется слишком мало кадров.
        bool Long(int from, int to) => to - from >= 3 && path[to].Time - path[from].Time >= MinMoveMs;
        while (Long(first + 1, last) && Still(path[0], path[first + 1])) first++;
        // Рука замерла после движения — жест закончен, обратный путь в него не входит.
        for (int i = first + 1; i < last; i++)
        {
            int still = i;
            while (still < last && Still(path[i], path[still + 1])) still++;
            if (path[still].Time - path[i].Time < PauseMs || !Long(first, i)) continue;
            if (Extent(path[first..(i + 1)]) < extent * 0.5f) continue;
            last = i;
            break;
        }
        var end = path[last];
        while (Long(first, last - 1) && Still(end, path[last - 1])) last--;
        path = path[first..(last + 1)];

        var faces = path.Where(p => p.Face is not null).Select(p => p.Face!.Height).Order().ToArray();
        float? unit = faces.Length > path.Length / 2 ? faces[faces.Length / 2] : null;
        var points = Centred(Resample(path), unit ?? 1);
        var startFace = path.FirstOrDefault(p => p.Face is not null).Face;
        var endFace = path.LastOrDefault(p => p.Face is not null).Face;
        bool placed = unit is not null && startFace is not null && endFace is not null;
        return new GestureMove(points, Extent(points), Math.Max(1, path[^1].Time - path[0].Time), unit,
            placed ? ByFace(path[0], startFace!, aspect) : null, placed ? ByFace(path[^1], endFace!, aspect) : null);
    }
}

public static class GestureRecorder
{
    /// <summary>Кадры с самым частым числом рук.</summary>
    internal static List<GestureFrame> Kept(IReadOnlyList<GestureFrame> frames)
    {
        var seen = frames.Where(f => f.Hands.Count > 0).ToList();
        int hands = seen.Count(f => f.Hands.Count == 2) > seen.Count / 2.0 ? 2 : 1;
        return seen.Where(f => f.Hands.Count == hands).ToList();
    }

    /// <summary>
    /// Строит повтор по кадрам записи: берутся кадры с самым частым числом рук и медиана каждой точки, поэтому
    /// неудачный кадр не портит шаблон. null — руки не было видно.
    /// </summary>
    public static GestureTake? Take(IReadOnlyList<GestureFrame> frames)
    {
        var kept = Kept(frames);
        if (kept.Count == 0) return null;
        int hands = kept[0].Hands.Count;
        var shapes = kept.Select(f => f.Hands.OrderBy(h => h.Points[0].X).Select(HandShape.From).ToArray()).ToList();
        float Median(IEnumerable<float> values)
        {
            var sorted = values.Order().ToArray();
            return sorted[sorted.Length / 2];
        }
        return new GestureTake(Enumerable.Range(0, hands).Select(k => new HandShape(
            Enumerable.Range(0, 40).Select(i => Median(shapes.Select(s => s[k].Points[i]))).ToArray(),
            Median(shapes.Select(s => s[k].Angle)))).ToArray(), Motion.Record(kept));
    }
}

/// <summary>Запись жеста из нескольких повторов.</summary>
/// <param name="existing">Жест, который дозаписывают: руки и вид движения должны совпасть.</param>
public sealed class GestureSession(RecordedGesture? existing = null)
{
    public const int Total = 5;
    /// <summary>Столько неудачных повторов подряд прекращают запись: обычно это значит, что неудачным был первый.</summary>
    private const int MaxFailures = 3;
    /// <summary>В скольких кадрах повтора должна быть видна рука.</summary>
    private const int MinFrames = 5;
    /// <summary>Трёх секунд хватает на круг и на «пока»; поза записывается быстрее.</summary>
    private const double MaxTakeMs = 3000, PoseTakeMs = 1800;
    /// <summary>Повтор, который отличается сильнее, — это уже другой жест.</summary>
    private const double MaxDistance = 0.8;
    private readonly List<GestureTake> _takes = [];
    private int _failures;

    public IReadOnlyList<GestureTake> Takes => _takes;
    public bool Done => _takes.Count == Total;
    public bool Failed => _failures == MaxFailures;

    /// <summary>Повтор закончен: рука прошла путь и замерла, неподвижная поза показана или вышло время.</summary>
    public bool Finished(IReadOnlyList<GestureFrame> frames)
    {
        if (frames.Count == 0) return false;
        double now = frames[^1].Time, length = now - frames[0].Time;
        if (length >= MaxTakeMs) return true;
        var kept = GestureRecorder.Kept(frames);
        if (kept.Count < MinFrames) return false;
        // Движения ждём до конца: человек мог начать не сразу.
        bool pose = existing is not null ? existing.Move is null : _takes.Count == 0 || _takes[0].Move is null;
        return Motion.Stopped(kept, now) || pose && length >= PoseTakeMs && !Motion.Moved(kept);
    }

    /// <summary>Добавляет повтор; возвращает, что не так, или null.</summary>
    public string? Add(IReadOnlyList<GestureFrame> frames)
    {
        var take = frames.Count(f => f.Hands.Count > 0) < MinFrames ? null : GestureRecorder.Take(frames);
        string? problem = Problem(take);
        _failures = problem is null ? 0 : _failures + 1;
        if (problem is null) _takes.Add(take!);
        return problem;
    }

    private string? Problem(GestureTake? take)
    {
        if (take is null) return "Руку не видно. Кисть должна быть в кадре целиком.";
        var (shapes, move) = existing is not null ? (existing.Shapes, existing.Move)
            : _takes.Count > 0 ? (_takes[0].Shapes, _takes[0].Move) : (take.Shapes, take.Move);
        if (shapes.Length != take.Shapes.Length) return shapes.Length == 2 ? "Нужны обе руки." : "Нужна одна рука, вторую уберите из кадра.";
        if (move is not null && take.Move is null) return "Рука почти не двигалась.";
        if (move is null && take.Move is not null) return "Рука двигалась, а в этом жесте её нужно держать на месте.";
        if (_takes.Count > 0 && _takes.Min(t => Math.Max(PoseDistance(take, t), MoveDistance(take, t))) > MaxDistance)
            return "Этот повтор не похож на прошлые.";
        return null;
    }

    internal static double PoseDistance(GestureTake a, GestureTake b) => a.Shapes.Zip(b.Shapes, (x, y) => (double)x.DistanceTo(y)).Max();

    internal static double MoveDistance(GestureTake a, GestureTake b) =>
        a.Move is { } x && b.Move is { } y ? Motion.Distance(x.Path, x.DurationMs, y) : 0;
}

/// <summary>
/// Жест с движением: последняя часть пути ладони сравнивается с каждым повтором через DTW в масштабе лица:
/// место, направление и скорость. У старых записей без повторов скорость не учитывается. Поза должна ясно показаться хотя бы раз, начало и конец — быть у прежнего места относительно лица.
/// </summary>
public sealed class MoveTracker(RecordedGesture gesture, double cooldownMs = 1500)
{
    private static readonly double[] Spans = [0.6, 0.75, 0.9, 1.1, 1.3, 1.6];
    private readonly GestureMove[] _moves = gesture.Takes.Length > 0 ? gesture.Takes.Select(t => t.Move).OfType<GestureMove>().ToArray()
        : [gesture.Move ?? throw new ArgumentException("Жест записан без движения")];
    private readonly List<PathPoint> _path = [];
    private double _until = -1e9, _matchUntil = -1e9;

    /// <summary>Лучшее сходство движения за последние секунды: 0 — не похоже, срабатывает от 0,5.</summary>
    public double Match { get; private set; }

    public void Reset() => _path.Clear();

    /// <summary>
    /// Что нарисовать в превью: записанный путь от его места у лица, а без лица — от начала движения руки, и след руки.
    /// </summary>
    public IEnumerable<GesturePath> Paths(FaceBox? face, float aspect)
    {
        if (_path.Count == 0) yield break;
        var move = _moves[^1];
        float unit = move.Unit is { } recorded ? face?.Height ?? recorded : 1;
        var start = face is not null && move.From is { } from
            ? new Vector2((face.X + face.Width / 2) * aspect + from[0] * face.Height, face.Y + face.Height / 2 + from[1] * face.Height)
            : new Vector2(_path[0].X, _path[0].Y);
        var first = move.Path[0];
        yield return new GesturePath(move.Path.Select(p =>
            new Vector2((start.X + (p[0] - first[0]) * unit) / aspect, start.Y + (p[1] - first[1]) * unit)).ToArray(), true);
        yield return new GesturePath(_path.Select(p => new Vector2(p.X / aspect, p.Y)).ToArray(), false);
    }

    public bool Update(IReadOnlyList<Hand> hands, FaceBox? face, double now)
    {
        if (now > _matchUntil) Match = 0;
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
        _path.RemoveAll(p => p.Time < now - 2 * _moves.Max(m => m.DurationMs));

        bool speed = gesture.Takes.Length > 0;
        double best = double.PositiveInfinity;
        List<PathPoint>? hit = null;
        var nearest = _moves[0];
        foreach (var move in _moves)
        foreach (double span in Spans)
        {
            double start = now - span * move.DurationMs;
            if (_path[0].Time > start + 80) continue; // пути ещё не хватает
            var window = _path.Where(p => p.Time >= start).ToList();
            // В движении рука поворачивается и смазывается, поэтому решает путь, а не поза на каждом кадре.
            if (window.Count < 5 || !window.Any(p => p.PoseOk)) continue;
            var points = Motion.Centred(Motion.Resample(window), move.Unit is { } recorded ? face?.Height ?? recorded : 1);
            if (Motion.Extent(points) < move.Extent * 0.5f) continue;
            double distance = speed ? Motion.Distance(points, window[^1].Time - window[0].Time, move) : Motion.DistanceAnySpeed(points, move);
            if (distance < best) (best, hit, nearest) = (distance, window, move);
        }
        double match = Math.Max(0, 1 - best / gesture.MoveTolerance / 2);
        if (match > Match) (Match, _matchUntil) = (match, now + 2000);
        if (hit is null || best > gesture.MoveTolerance) return false;
        if (nearest.From is { } from && nearest.To is { } to && gesture.Zone < RecordedGesture.AnyZone)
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
