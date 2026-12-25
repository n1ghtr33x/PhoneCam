// Проверки перенесены из vanish-cam (https://github.com/serg2bil/vanish-cam, test/gestures.test.mjs),
// Copyright Serhii Bilan, лицензия GPL-3.0, и дополнены проверками звука.
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using PhoneCam.Core.Vanish;
using Xunit;

namespace PhoneCam.Tests;

public class GestureTests
{
    private static readonly GestureTuning Tuning = new();
    private static readonly bool[] Open = [true, true, true, true], V = [true, true, false, false], Fist = [false, false, false, false];
    private static readonly IReadOnlyList<Hand> None = [];

    /// <summary>Кисть пальцами вверх, запястье в (x, y); согнутые пальцы загнуты вниз.</summary>
    internal static Hand MakeHand(float x, bool[] fingers, bool thumbOnMiddle = false, float y = 0.8f)
    {
        var p = new Vector2[21];
        Array.Fill(p, new Vector2(x, y));
        for (int t = 1; t <= 4; t++) p[t] = new(x - 0.04f * t, y - 0.04f * t);
        for (int f = 0; f < 4; f++)
        {
            int knuckle = 5 + f * 4;
            float fx = x - 0.06f + f * 0.04f, dy = y - 0.8f;
            p[knuckle] = new(fx, 0.6f + dy);
            p[knuckle + 1] = new(fx, 0.5f + dy);
            p[knuckle + 2] = new(fx, (fingers[f] ? 0.45f : 0.55f) + dy);
            p[knuckle + 3] = new(fx, (fingers[f] ? 0.4f : 0.62f) + dy);
        }
        if (thumbOnMiddle) p[4] = p[12];
        return new Hand(p, p.Select(q => new Vector3(q, 0)).ToArray());
    }

    private static Hand[] Two(bool[] fingers) => [MakeHand(0.3f, fingers), MakeHand(0.7f, fingers)];

    [Fact]
    public void ClassifiesPoses()
    {
        Assert.Equal(HandPose.Open, Poses.Classify(MakeHand(0.5f, Open), Tuning));
        Assert.Equal(HandPose.Victory, Poses.Classify(MakeHand(0.5f, V), Tuning));
        Assert.Equal(HandPose.Fist, Poses.Classify(MakeHand(0.5f, Fist), Tuning));
        Assert.Equal(HandPose.None, Poses.Classify(MakeHand(0.5f, [true, false, false, false]), Tuning));
        Assert.Equal(HandPose.None, Poses.Classify(MakeHand(0.5f, V, thumbOnMiddle: true), Tuning));
    }

    [Fact]
    public void RecognizesSnapPose()
    {
        Assert.True(Poses.IsSnap(MakeHand(0.5f, V, thumbOnMiddle: true), Tuning));
        Assert.False(Poses.IsSnap(MakeHand(0.5f, Open), Tuning));
        Assert.False(Poses.IsSnap(MakeHand(0.5f, V, thumbOnMiddle: true, y: 0.95f), Tuning)); // рука на столе
        Assert.False(Poses.IsSnap(MakeHand(0.5f, Fist, thumbOnMiddle: true), Tuning));
    }

    [Fact]
    public void ChestIsRelativeToFace()
    {
        bool Meme(Hand hand, FaceBox? face = null) => Poses.IsMeme(hand, face, Tuning);
        Assert.True(Meme(MakeHand(0.5f, V, y: 0.9f)));
        Assert.False(Meme(MakeHand(0.5f, V, y: 0.45f)));
        Assert.False(Meme(MakeHand(0.5f, Open, y: 0.9f)));
        FaceBox high = new(0.4f, 0.05f, 0.2f, 0.25f), low = new(0.4f, 0.45f, 0.2f, 0.25f);
        Assert.True(Meme(MakeHand(0.5f, V), high));
        Assert.False(Meme(MakeHand(0.5f, V, y: 0.5f), high));
        Assert.False(Meme(MakeHand(0.5f, V, y: 0.9f), low));
        Assert.False(Meme(MakeHand(0.05f, V), high));
    }

    private sealed class Feeder(HoldTracker tracker)
    {
        private double _time;
        public int Fires { get; private set; }
        public void Feed(IReadOnlyList<Hand> hands, double ms)
        {
            for (double e = 0; e < ms; e += 66)
                if (tracker.Update(hands, null, _time += 66)) Fires++;
        }
    }

    private static readonly Hand[] Meme = [MakeHand(0.5f, V, y: 0.9f)], Raised = [MakeHand(0.5f, Open, y: 0.45f)];
    private static HoldTracker MemeTracker(HoldOptions o) => new((h, _, f) => Poses.IsMeme(h, f, Tuning), () => o);

    [Fact]
    public void HoldFiresOnceAndForgivesDropouts()
    {
        var f = new Feeder(MemeTracker(new HoldOptions()));
        f.Feed(Meme, 200);
        Assert.Equal(0, f.Fires);
        f.Feed(None, 130);
        f.Feed(Meme, 200);
        Assert.Equal(1, f.Fires);
        f.Feed(Meme, 1000);
        Assert.Equal(1, f.Fires);
        f.Feed(None, 400);
        f.Feed(Meme, 400);
        Assert.Equal(2, f.Fires);
        f.Feed(None, 400);
        f.Feed(Meme, 100);
        f.Feed(None, 400);
        f.Feed(Meme, 100);
        Assert.Equal(2, f.Fires);
    }

    [Fact]
    public void MemeMustFlyIn()
    {
        var options = new HoldOptions(150, 250, new Arrival(500, 0.15), 1500);
        var a = new Feeder(MemeTracker(options));
        a.Feed(Meme, 1500);
        Assert.Equal(0, a.Fires); // рука уже была у груди
        a.Feed(Raised, 300);
        a.Feed(Meme, 300);
        Assert.Equal(1, a.Fires);

        var b = new Feeder(MemeTracker(options));
        b.Feed(None, 600);
        b.Feed(Meme, 300);
        Assert.Equal(1, b.Fires); // вошла в кадр
        b.Feed(Raised, 300);
        b.Feed(Meme, 300);
        Assert.Equal(1, b.Fires); // пауза после срабатывания
        b.Feed(Meme, 2000);
        Assert.Equal(1, b.Fires);
        b.Feed(Raised, 300);
        b.Feed(Meme, 300);
        Assert.Equal(2, b.Fires);

        var c = new Feeder(MemeTracker(options));
        for (int i = 0; i < 10; i++)
        {
            c.Feed([MakeHand(0.5f, Open, y: 0.9f)], 130);
            c.Feed([MakeHand(0.52f, V, y: 0.9f)], 200);
        }
        Assert.Equal(0, c.Fires); // мелкие движения у груди
    }

    [Fact]
    public void RecordedPoseMatchesAnywhere()
    {
        static Hand Map(Hand h, Func<Vector2, Vector2> f) => h with { Points = h.Points.Select(f).ToArray() };
        var g = GestureRecorder.Build([new([MakeHand(0.5f, V)], 0), new([MakeHand(0.5f, V)], 50), new([MakeHand(0.5f, V)], 100), new(None, 150)])!;
        Assert.Equal(1, g.Hands);
        Assert.True(g.Score([MakeHand(0.5f, V)]) > 0.95);
        Assert.True(g.Score([Map(MakeHand(0.5f, V), p => new(0.7f + (p.X - 0.5f) * 0.6f, 0.8f + (p.Y - 0.8f) * 0.6f))]) > 0.9);
        Assert.True(g.Score([Map(MakeHand(0.5f, V), p => new(1 - p.X, p.Y))]) > 0.9);
        Assert.True(g.Score([MakeHand(0.5f, Open)]) < 0.5);
        Assert.True(g.Score([MakeHand(0.5f, Fist)]) < 0.5);
        Assert.Equal(0, g.Score(None));
        var both = GestureRecorder.Build([new(Two(Open), 0), new(Two(Open), 50), new([MakeHand(0.5f, Open)], 100)])!;
        Assert.Equal(2, both.Hands);
        Assert.True(both.Score(Two(Open)) > 0.95);
        Assert.Equal(0, both.Score([MakeHand(0.5f, Open)]));
        Assert.Null(GestureRecorder.Build([new(None, 0)]));
    }

    private static GestureFrame[] Sweep(float from, float to, bool[] pose, int count = 20, FaceBox? face = null) =>
        Enumerable.Range(0, count).Select(i => new GestureFrame([MakeHand(from + (to - from) * i / (count - 1), pose)], i * 50, face)).ToArray();

    private static int Run(RecordedGesture g, IEnumerable<GestureFrame> frames)
    {
        var tracker = new MoveTracker(g);
        return frames.Count(f => tracker.Update(f.Hands, f.Face, f.Time));
    }

    [Fact]
    public void MotionFollowsRecordedPath()
    {
        Assert.Null(GestureRecorder.Build(Sweep(0.5f, 0.5f, V))!.Move);
        var g = GestureRecorder.Build(Sweep(0.3f, 0.7f, V))!;
        Assert.Equal(24, g.Move!.Path.Length);
        Assert.Equal(1, Run(g, Sweep(0.3f, 0.7f, V)));
        Assert.Equal(1, Run(g, Sweep(0.25f, 0.75f, V, 14)));
        Assert.Equal(0, Run(g, Sweep(0.7f, 0.3f, V)));
        Assert.Equal(0, Run(g, Sweep(0.5f, 0.5f, V)));
        Assert.Equal(0, Run(g, Sweep(0.3f, 0.7f, Open)));
        Assert.Equal(2, Run(g, Sweep(0.3f, 0.7f, V).Concat(Sweep(0.3f, 0.7f, V).Select(f => f with { Time = f.Time + 3000 }))));

        static GestureFrame[] Wave(int count) => Enumerable.Range(0, count)
            .Select(i => new GestureFrame([MakeHand(0.5f + 0.2f * MathF.Sin(i / (count - 1f) * MathF.PI * 2), Open)], i * 50)).ToArray();
        var wave = GestureRecorder.Build(Wave(30))!;
        Assert.Equal(1, Run(wave, Wave(30)));
        Assert.Equal(1, Run(wave, Wave(22)));
        Assert.Equal(0, Run(wave, Sweep(0.3f, 0.7f, Open)));
        Assert.Equal(0, Run(wave, Sweep(0.5f, 0.5f, Open, 30)));
    }

    [Fact]
    public void MotionIsRelativeToFace()
    {
        FaceBox face = new(0.45f, 0.1f, 0.1f, 0.2f), elsewhere = face with { X = 0.05f };
        var g = GestureRecorder.Build(Sweep(0.3f, 0.7f, V, face: face))!;
        Assert.Equal(0.2f, g.Move!.Unit);
        Assert.Equal(1, Run(g, Sweep(0.3f, 0.7f, V, face: face)));
        Assert.Equal(0, Run(g, Sweep(0.3f, 0.7f, V, face: elsewhere)));
        Assert.Equal(1, Run(g, Sweep(0.3f, 0.7f, V)));
        Assert.Equal(1, Run(g with { Zone = 3 }, Sweep(0.3f, 0.7f, V, face: elsewhere)));
        // Вдвое дальше от камеры.
        Vector2 Half(Vector2 p) => new(0.5f + (p.X - 0.5f) / 2, 0.8f + (p.Y - 0.8f) / 2);
        var corner = Half(new(face.X, face.Y));
        var far = Sweep(0.3f, 0.7f, V, face: new FaceBox(corner.X, corner.Y, face.Width / 2, face.Height / 2))
            .Select(f => f with { Hands = f.Hands.Select(h => h with { Points = h.Points.Select(Half).ToArray() }).ToArray() });
        Assert.Equal(1, Run(g, far));
        // Настройки хранятся в JSON: жест обязан пережить сохранение.
        var restored = JsonSerializer.Deserialize<RecordedGesture>(JsonSerializer.Serialize(g))!;
        Assert.Equal(1, Run(restored, Sweep(0.3f, 0.7f, V, face: face)));
    }

    // ------------------------------------------------------------------ звук

    /// <summary>Секунда тихого шума со щелчком: 5 мс затухающего высокочастотного треска на 500-й миллисекунде.</summary>
    private static float[] Sound(int rate, double clickLevel, double clickHz = 4500)
    {
        var random = new Random(3);
        var s = new float[rate];
        for (int i = 0; i < s.Length; i++)
        {
            s[i] = (float)((random.NextDouble() - 0.5) * 0.01);
            double t = (i - rate / 2) / (double)rate;
            if (t is >= 0 and < 0.005) s[i] += (float)(clickLevel * Math.Sin(2 * Math.PI * clickHz * t) * Math.Exp(-t * 400));
        }
        return s;
    }

    private static List<double> Clicks(float[] sound, int rate, double? sensitivity = null)
    {
        var found = new List<double>();
        var listener = new SnapListener();
        int chunk = rate / 100; // как у микрофона: порции по 10 мс
        for (int i = 0; i + chunk <= sound.Length; i += chunk)
            listener.Process(sound.AsSpan(i, chunk), rate, (i + chunk) * 1000.0 / rate, sensitivity ?? Tuning.SnapSensitivity, (t, _) => found.Add(t));
        return found;
    }

    [Theory, InlineData(48000), InlineData(44100), InlineData(16000)]
    public void HearsSharpClick(int rate)
    {
        Assert.InRange(Assert.Single(Clicks(Sound(rate, 0.8), rate)), 498, 506);
        Assert.Empty(Clicks(Sound(rate, 0), rate));
    }

    /// <summary>Согласная: 60 мс громкого шипения.</summary>
    private static float[] Consonant()
    {
        var random = new Random(5);
        return Enumerable.Range(0, 48000).Select(i => i is >= 24000 and < 26880
            ? (float)((random.NextDouble() - 0.5) * 1.8 * Math.Sin(Math.PI * (i - 24000) / 2880)) : 0).ToArray();
    }

    [Fact]
    public void IgnoresLowThudsAndSteadyNoise()
    {
        Assert.Empty(Clicks(Consonant(), 48000, sensitivity: 100));
        Assert.Empty(Clicks(Sound(48000, 0.5, clickHz: 120), 48000)); // удар по столу
        var random = new Random(1);
        var hiss = Enumerable.Range(0, 48000).Select(i => (float)((random.NextDouble() - 0.5) * Math.Min(1, i / 24000.0) * 0.6)).ToArray();
        Assert.Empty(Clicks(hiss, 48000)); // нарастающий ровный шум
        Assert.Empty(Clicks(Sound(48000, 0.2), 48000, sensitivity: 0));
    }

    private static bool RunSnap(GestureMode mode, Func<int, Hand[]> handsAt, float[] audio)
    {
        var controller = new GestureController();
        controller.Configure(mode, true, Tuning, []);
        bool fired = false;
        for (int ms = 0; ms < 1000; ms += 10)
        {
            // Кадры отстают на 60 мс: видео с телефона приходит позже звука с микрофона ПК.
            if (ms % 30 == 0 && ms >= 60) fired |= controller.Update(handsAt(ms - 60), null, ms - 60, false);
            controller.Listen(audio.AsSpan(ms * 48, 480), 48000, ms + 10);
        }
        return fired;
    }

    [Fact]
    public void SnapNeedsFingerFlickAndSharpSound()
    {
        Hand pose = MakeHand(0.4f, V, thumbOnMiddle: true), other = MakeHand(0.7f, V, thumbOnMiddle: true);
        Hand snapped = MakeHand(0.4f, [true, false, false, false]); // средний палец ударил в ладонь
        Hand thumbLost = MakeHand(0.4f, V); // поза мигнула: большой палец распознан в стороне
        float[] click = Sound(48000, 0.8), silence = Sound(48000, 0), speech = Consonant();
        Func<int, Hand[]> snap = ms => ms < 510 ? [pose] : [snapped];

        Assert.True(RunSnap(GestureMode.Snap, snap, click));
        Assert.False(RunSnap(GestureMode.Snap, snap, silence)); // щелчок без звука
        Assert.False(RunSnap(GestureMode.Snap, snap, speech)); // движение под согласную
        // Рука застыла в позе: ни речь, ни настоящий резкий звук её не включают.
        Assert.False(RunSnap(GestureMode.Snap, _ => [pose], click));
        Assert.False(RunSnap(GestureMode.Snap, _ => [pose], speech));
        Assert.False(RunSnap(GestureMode.Snap, ms => ms / 30 % 4 == 0 ? [thumbLost] : [pose], click));
        Assert.False(RunSnap(GestureMode.Snap, ms => ms < 510 ? [pose] : [], click)); // руку потеряли из виду
        // Вся рука уехала в сторону, пальцы не двигались.
        Assert.False(RunSnap(GestureMode.Snap, ms => [MakeHand(ms < 510 ? 0.4f : 0.55f, V, thumbOnMiddle: true)], click));
        Assert.False(RunSnap(GestureMode.SnapTwoHands, snap, click));
        Assert.True(RunSnap(GestureMode.SnapTwoHands, ms => ms < 510 ? [pose, other] : [snapped, other], click));
    }

    [Fact]
    public void CustomGestureRespectsAction()
    {
        var fist = GestureRecorder.Build([new([MakeHand(0.5f, Fist)], 0)])! with { Action = GestureAction.Vanish };
        bool Fires(bool hidden)
        {
            var controller = new GestureController();
            controller.Configure(GestureMode.Snap, false, Tuning, [fist]);
            return Enumerable.Range(0, 20).Any(i => controller.Update([MakeHand(0.5f, Fist)], null, i * 33, hidden));
        }
        Assert.True(Fires(hidden: false));
        Assert.False(Fires(hidden: true));
    }

    private static List<int> Fires(GestureMode mode, bool meme, IReadOnlyList<RecordedGesture> gestures, Func<int, Hand[]> handsAt)
    {
        var controller = new GestureController();
        controller.Configure(mode, meme, Tuning, gestures);
        return Enumerable.Range(0, 120).Select(i => i * 33).Where(ms => controller.Update(handsAt(ms), null, ms, false)).ToList();
    }

    [Fact]
    public void ExtraGesturesWorkNextToSnap()
    {
        var fist = GestureRecorder.Build([new([MakeHand(0.5f, Fist)], 0)])!;
        Func<int, Hand[]> chest = ms => ms < 600 ? Raised : Meme, fists = _ => [MakeHand(0.5f, Fist)];
        Assert.Single(Fires(GestureMode.Snap, true, [fist], chest));
        Assert.Single(Fires(GestureMode.Snap, true, [fist], fists));
        Assert.Empty(Fires(GestureMode.Snap, false, [fist], chest));
        Assert.Empty(Fires(GestureMode.Off, true, [fist], chest));
        Assert.Empty(Fires(GestureMode.Off, true, [fist], fists));
    }

    /// <summary>Записана та же ✌, но держать её дольше: без паузы человек исчез бы и сразу вернулся.</summary>
    [Fact]
    public void OneMovementFiresOnlyOneGesture()
    {
        var same = GestureRecorder.Build([new(Meme, 0)])! with { HoldMs = 600 };
        Assert.Single(Fires(GestureMode.Snap, true, [same], ms => ms < 600 ? Raised : Meme));
    }

    [Theory, InlineData("Meme"), InlineData("Seals"), InlineData("SealsOneHand"), InlineData("Custom")]
    public void OldSettingsSwitchToSnap(string mode)
    {
        static VanishOptions Load(string text)
        {
            var node = JsonNode.Parse(text)!;
            VanishOptions.Upgrade(node);
            return node.Deserialize<VanishOptions>(new JsonSerializerOptions { Converters = { new JsonStringEnumConverter() } })!;
        }
        var old = Load($$$"""{"Mode":"{{{mode}}}","Volume":0.3,"Tuning":{"SnapSensitivity":75,"SnapMove":0.5,"SealGapMs":3000}}""");
        Assert.Equal((GestureMode.Snap, true, 0.3, 90.0, 0.5), (old.Mode, old.Meme, old.Volume, old.Tuning.SnapSensitivity, old.Tuning.SnapMove));
        // Выбранное самим пользователем остаётся.
        Assert.Equal(60, Load("""{"Mode":"Snap","Tuning":{"SnapSensitivity":60,"SealGapMs":3000}}""").Tuning.SnapSensitivity);
        Assert.Equal(75, Load("""{"Tuning":{"SnapSensitivity":75}}""").Tuning.SnapSensitivity);
        Assert.Equal(GestureMode.SnapTwoHands, Load("""{"Mode":"SnapTwoHands"}""").Mode);
        Assert.Equal(GestureMode.Off, Load("""{"Mode":"Off"}""").Mode);
    }
}
