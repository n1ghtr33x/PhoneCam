// Перенесено из vanish-cam (https://github.com/serg2bil/vanish-cam, функции watchHands и listenForSnap в vanish.js),
// Copyright Serhii Bilan, лицензия GPL-3.0, см. LICENSE-GPL3.txt рядом.
namespace PhoneCam.Core.Vanish;

public enum GestureMode { Meme, Seals, SealsOneHand, SnapTwoHands, Snap, Custom, Off }

/// <summary>Выбирает распознаватель по режиму. Вызывается из потока анализа кадров и потока звука.</summary>
public sealed class GestureController
{
    private readonly object _lock = new();
    private readonly HoldTracker _meme;
    private readonly SealTracker _seals, _sealsOneHand;
    /// <summary>Насколько движение пальцев может опередить звук: часы микрофона и камеры сходятся не идеально.</summary>
    private const double MotionLeadMs = 150;
    private readonly SnapMotion _motion = new();
    private readonly SnapListener _listener = new();

    private GestureMode _mode;
    private GestureTuning _tuning = new();
    private IReadOnlyList<RecordedGesture> _gestures = [];
    private List<(RecordedGesture Gesture, Func<IReadOnlyList<Hand>, FaceBox?, double, bool> Update)> _custom = [];
    private int _oneHits, _twoHits;
    private double _oneAt = -1e9, _twoAt = -1e9, _movedAt = -1e9, _firedAt = -1e9, _noteUntil;
    private double? _soundAt;
    private string _note = "", _progress = "", _pose = "";

    public GestureController()
    {
        _meme = new HoldTracker((h, _, face) => Poses.IsMeme(h, face, _tuning), () =>
            new HoldOptions(_tuning.MemeHoldMs, 250, new Arrival(500, _tuning.MemeArrive), _tuning.MemeCooldownMs));
        _seals = new SealTracker(2, () => _tuning);
        _sealsOneHand = new SealTracker(1, () => _tuning);
    }

    public static bool NeedsMicrophone(GestureMode mode) => mode is GestureMode.Snap or GestureMode.SnapTwoHands;

    /// <summary>Лицо нужно для «груди» и для жестов с движением.</summary>
    public bool NeedsFace
    {
        get { lock (_lock) return _mode == GestureMode.Meme || _mode == GestureMode.Custom && _gestures.Any(g => g.Move is not null); }
    }

    public void Configure(GestureMode mode, GestureTuning tuning, IReadOnlyList<RecordedGesture> gestures)
    {
        lock (_lock)
        {
            _tuning = tuning;
            if (mode != _mode)
            {
                _mode = mode;
                _meme.Reset();
                _seals.Reset();
                _sealsOneHand.Reset();
                _motion.Reset();
                _soundAt = null;
                (_note, _progress) = ("", "");
            }
            if (gestures.SequenceEqual(_gestures)) return;
            _gestures = gestures.ToList();
            _custom = gestures.Select(g =>
            {
                if (g.Move is not null)
                {
                    var move = new MoveTracker(g);
                    return (g, (Func<IReadOnlyList<Hand>, FaceBox?, double, bool>)move.Update);
                }
                var hold = new HoldTracker((h, all, _) => g.Score(g.Hands == 2 ? all : [h]) >= 0.5, () => new HoldOptions(g.HoldMs, CooldownMs: 1500));
                return (g, hold.Update);
            }).ToList();
        }
    }

    /// <summary>Кадр с руками. true — жест выполнен. now — время съёмки, мс, в тех же часах, что и звук.</summary>
    public bool Update(IReadOnlyList<Hand> hands, FaceBox? face, double now, bool hidden)
    {
        lock (_lock)
        {
            _pose = hands.Count == 0 ? "руки не видно" : string.Join(" + ", hands.Select(Describe));
            switch (_mode)
            {
                case GestureMode.Meme:
                    bool meme = _meme.Update(hands, face, now);
                    _progress = _meme.Holding ? "держите…" : "";
                    return meme;
                case GestureMode.Seals: return UpdateSeals(_seals, hands, now);
                case GestureMode.SealsOneHand: return UpdateSeals(_sealsOneHand, hands, now);
                case GestureMode.Custom: return UpdateCustom(hands, face, now, hidden);
                case GestureMode.Snap or GestureMode.SnapTwoHands: return UpdateSnap(hands, now);
                default: return false;
            }
        }
    }

    private bool UpdateSeals(SealTracker seals, IReadOnlyList<Hand> hands, double now)
    {
        bool done = seals.Update(hands, now);
        string[] names = ["✌", "✊", "✋"];
        _progress = seals.Step == 0 ? "" : string.Join(" → ", names.Select((n, i) => i < seals.Step ? "✓" : n));
        return done;
    }

    private bool UpdateCustom(IReadOnlyList<Hand> hands, FaceBox? face, double now, bool hidden)
    {
        bool result = false;
        double best = 0;
        string name = "";
        foreach (var (gesture, update) in _custom)
        {
            bool fired = update(hands, face, now);
            double score = gesture.Score(hands);
            if (score > best) (best, name) = (score, gesture.Name);
            result |= fired && (gesture.Action == GestureAction.Both || gesture.Action == GestureAction.Vanish == !hidden);
        }
        _progress = best >= 0.5 ? $"{name}: {best:P0}" : "";
        return result;
    }

    /// <summary>
    /// Щелчок — это поза, короткий звук и рывок среднего пальца рядом с ним. Звук может прийти и раньше, и позже
    /// кадра с движением, поэтому оба события ждут друг друга.
    /// </summary>
    private bool UpdateSnap(IReadOnlyList<Hand> hands, double now)
    {
        // Две проверки подряд: позу на одном кадре не засчитываем.
        int count = hands.Count(h => Poses.IsSnap(h, _tuning));
        _oneHits = count >= 1 ? _oneHits + 1 : 0;
        _twoHits = count >= 2 ? _twoHits + 1 : 0;
        if (_oneHits >= 2) _oneAt = now;
        if (_twoHits >= 2) _twoAt = now;
        if (_motion.Update(hands, now, _tuning)) _movedAt = now;

        bool fired = false;
        if (_soundAt is { } sound)
        {
            if (_movedAt >= sound - MotionLeadMs && _movedAt <= sound + _tuning.SnapReleaseMs)
            {
                _soundAt = null;
                // Щелчок длится несколько кадров: второй раз он не считается.
                fired = now - _firedAt > 800;
                if (fired)
                {
                    _firedAt = now;
                    Note("щелчок засчитан", now);
                }
            }
            else if (now > sound + _tuning.SnapReleaseMs)
            {
                _soundAt = null;
                Note("звук есть, но пальцы не щёлкнули", now);
            }
        }
        _progress = now < _noteUntil ? _note : "";
        return fired;
    }

    /// <summary>Звук с микрофона: моно, −1…1.</summary>
    public void Listen(ReadOnlySpan<float> samples, int rate, double endTime)
    {
        lock (_lock)
        {
            if (!NeedsMicrophone(_mode)) return;
            _listener.Process(samples, rate, endTime, _tuning.SnapSensitivity, (now, peak) =>
            {
                bool two = _mode == GestureMode.SnapTwoHands;
                bool handSeen = now - (two ? _twoAt : _oneAt) < _tuning.SnapWindowMs;
                Note($"звук {peak:F2}, " + (handSeen ? "рука в позе ✓" : two ? "нужны обе руки в позе щелчка" : "рука не в позе щелчка"), now);
                if (handSeen) _soundAt = now; // окончательно решает движение пальцев
            });
        }
    }

    private void Note(string text, double now) => (_note, _noteUntil, _progress) = (text, now + 2500, text);

    private string Describe(Hand hand) => Poses.IsSnap(hand, _tuning) ? "поза щелчка" : Poses.Classify(hand, _tuning) switch
    {
        HandPose.Victory => "✌", HandPose.Fist => "✊", HandPose.Open => "✋", _ => "другая поза",
    };

    /// <summary>Что видит камера и как продвигается жест.</summary>
    public (string Pose, string Progress) Describe()
    {
        lock (_lock) return (_pose, _progress);
    }
}
