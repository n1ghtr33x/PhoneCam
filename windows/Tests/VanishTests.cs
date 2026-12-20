using System.Numerics;
using System.Runtime.InteropServices;
using PhoneCam.Core.Audio;
using PhoneCam.Core.Vanish;
using PhoneCam.Core.Video;
using Xunit;

namespace PhoneCam.Tests;

public class GestureTests
{
    /// <summary>Кисть пальцами вверх; extended — какие пальцы выпрямлены, начиная с большого.</summary>
    private static Hand MakeHand(params bool[] extended)
    {
        var p = new Vector2[21];
        p[0] = new(0, 0);
        float[] x = [-60, -30, -10, 12, 34];
        for (int finger = 1; finger < 5; finger++)
        {
            var knuckle = new Vector2(x[finger], -100);
            float spread = (finger - 2.5f) * 12;
            int start = 1 + finger * 4;
            p[start] = knuckle;
            for (int joint = 1; joint < 4; joint++)
                p[start + joint] = extended[finger]
                    ? knuckle + new Vector2(spread, -35) * joint
                    : knuckle + (joint == 1 ? new Vector2(0, -25) : new Vector2(4, 12 * joint));
        }
        for (int joint = 0; joint < 4; joint++)
            p[1 + joint] = extended[0] ? new(-30 - 25 * joint, -25 - 18 * joint) : new(-30 + 10 * joint, -25 - 15 * joint);
        return new Hand(p.Select(v => v + new Vector2(500, 500)).ToArray(), 1);
    }

    [Fact]
    public void ClassifiesPoses()
    {
        Assert.Equal(Gesture.Victory, GestureRecognizer.Classify(MakeHand(false, true, true, false, false)));
        Assert.Equal(Gesture.Palm, GestureRecognizer.Classify(MakeHand(true, true, true, true, true)));
        Assert.Equal(Gesture.Fist, GestureRecognizer.Classify(MakeHand(false, false, false, false, false)));
        Assert.Equal(Gesture.None, GestureRecognizer.Classify(MakeHand(false, true, false, false, false)));
    }

    [Fact]
    public void FiresOncePerHold()
    {
        var recognizer = new GestureRecognizer();
        Hand[] victory = [MakeHand(false, true, true, false, false)], none = [];
        int Count(Hand[] hands, int from, int to) => Enumerable.Range(0, (to - from) / 33)
            .Count(i => recognizer.Update(hands, Gesture.Victory, TimeSpan.FromMilliseconds(from + i * 33)));
        Assert.Equal(0, Count(victory, 0, 300)); // случайный взмах
        Assert.Equal(0, Count(none, 300, 800));
        Assert.Equal(1, Count(victory, 800, 4000)); // держим долго — срабатывает один раз
        Assert.Equal(0, Count(none, 4000, 4400)); // поза мигнула, руку не убирали
        Assert.Equal(0, Count(victory, 4400, 6000));
        Assert.Equal(0, Count(none, 6000, 7000));
        Assert.Equal(1, Count(victory, 7000, 8000));
    }

    [Fact]
    public void DetectsSnap()
    {
        var recognizer = new GestureRecognizer();
        var contact = MakeHand(false, true, false, false, false);
        contact.Points[4] = contact.Points[12] = new(495, 340);
        var after = MakeHand(false, true, false, false, false);
        after.Points[4] = new(440, 400);
        after.Points[12] = new(505, 430);
        Assert.False(recognizer.Update([contact], Gesture.Snap, TimeSpan.FromMilliseconds(0)));
        Assert.True(recognizer.Update([after], Gesture.Snap, TimeSpan.FromMilliseconds(66)));
        Assert.False(recognizer.Update([after], Gesture.Snap, TimeSpan.FromMilliseconds(99)));
        // Медленное разжатие — не щелчок.
        Assert.False(recognizer.Update([contact], Gesture.Snap, TimeSpan.FromMilliseconds(3000)));
        Assert.False(recognizer.Update([after], Gesture.Snap, TimeSpan.FromMilliseconds(3800)));
    }
}

public sealed unsafe class VanishEngineTests : IDisposable
{
    private const int Width = 1280, Height = 720;
    private readonly byte* _pixels = (byte*)NativeMemory.Alloc(Width * Height * 3 / 2);
    private readonly RectangleMatting _matting = new();
    private readonly FakeHands _hands = new();
    private readonly VanishEngine _engine;
    private volatile VanishStatus? _status;

    public VanishEngineTests()
    {
        _engine = new VanishEngine(() => _matting, () => _hands);
        _engine.StatusChanged += s => _status = s;
    }

    public void Dispose()
    {
        _engine.Dispose();
        NativeMemory.Free(_pixels);
    }

    private static byte Background(int x, int y) => (byte)(60 + x * 100 / Width + y * 40 / Height);

    /// <summary>Фон-градиент и «человек» — яркий прямоугольник.</summary>
    private NativeFrame Draw(int personX, int brightness = 0)
    {
        _matting.X = personX;
        for (int y = 0; y < Height; y++)
            for (int x = 0; x < Width; x++)
                _pixels[y * Width + x] = InPerson(x, y, personX) ? (byte)225 : (byte)(Background(x, y) + brightness);
        for (int y = 0; y < Height / 2; y++)
            for (int x = 0; x < Width; x += 2)
            {
                bool person = InPerson(x, y * 2, personX);
                _pixels[(Height + y) * Width + x] = person ? (byte)90 : (byte)128;
                _pixels[(Height + y) * Width + x + 1] = person ? (byte)180 : (byte)128;
            }
        return new NativeFrame { Y = _pixels, Uv = _pixels + Width * Height, StrideY = Width, StrideUv = Width, Width = Width, Height = Height, Timestamp = 5 };
    }

    private static bool InPerson(int x, int y, int personX) => x >= personX && x < personX + 200 && y >= 200;

    private void RunUntil(Func<bool> condition, int personX, string what, int brightness = 0)
    {
        for (var start = DateTime.UtcNow; DateTime.UtcNow - start < TimeSpan.FromSeconds(15);)
        {
            _engine.Process(Draw(personX, brightness));
            if (condition()) return;
            Thread.Sleep(5);
        }
        Assert.Fail($"Не дождались: {what}; {_status}");
    }

    [Fact]
    public void RemovesPersonAndBringsBack()
    {
        _engine.Options = new VanishOptions { Enabled = true, Gesture = Gesture.Victory, DurationMs = 100, Effect = VanishEffect.Dissolve };
        RunUntil(() => _status is { Ready: true, Coverage: > 0.7 }, 500, "первый фон");
        // Видимый человек: кадр проходит без копирования.
        Assert.True(_engine.Process(Draw(500)).Y == _pixels);
        // Человек подвинулся, и фон стал известен весь.
        RunUntil(() => _status is { Coverage: > 0.999 }, 900, "полный фон");

        _hands.Victory = true;
        RunUntil(() => _engine.Hidden, 900, "жест");
        _hands.Victory = false;
        Thread.Sleep(150);
        // Экспозиция изменилась на 10: фон должен подстроиться, шва быть не должно.
        NativeFrame result = default;
        for (int i = 0; i < 30; i++) result = _engine.Process(Draw(900, brightness: 10));
        Assert.Equal(5, result.Timestamp);
        for (int y = 10; y < Height; y += 53)
            for (int x = 10; x < Width; x += 37)
            {
                Assert.InRange(result.Y[y * Width + x], Background(x, y) + 7, Background(x, y) + 13);
                Assert.InRange(result.Uv[y / 2 * Width + (x & ~1)], 126, 130);
            }

        _engine.Toggle();
        RunUntil(() => _engine.Process(Draw(900)).Y == _pixels, 900, "возвращение");
    }

    [Fact]
    public void RemembersEmptyRoomOnRequest()
    {
        _engine.Options = new VanishOptions { Enabled = true, Gesture = Gesture.None };
        var errors = new List<string>();
        _engine.Error += e => { lock (errors) errors.Add(e); };
        RunUntil(() => _status is { Ready: true, Coverage: > 0.5 }, 500, "запуск");
        _engine.RememberBackground();
        RunUntil(() => _status is { Countdown: > 0 }, 500, "отсчёт");
        RunUntil(() => { lock (errors) return errors.Count > 0; }, 500, "предупреждение о человеке в кадре");
        _engine.RememberBackground();
        RunUntil(() => _status is { Countdown: null, Coverage: 1 }, -400, "фон без человека");
    }

    [Theory]
    [InlineData(VanishEffect.Dissolve), InlineData(VanishEffect.Cut), InlineData(VanishEffect.Teleport), InlineData(VanishEffect.Glitch)]
    [InlineData(VanishEffect.Smoke), InlineData(VanishEffect.Dust), InlineData(VanishEffect.Shatter)]
    public void EffectStartsWithPersonAndEndsWithBackground(VanishEffect effect)
    {
        nint vanish = NativeMethods.PcVanishCreate();
        try
        {
            var buffer = new byte[Width * Height * 3 / 2];
            byte Luma(float progress, int personX, int x, int y)
            {
                var frame = Draw(personX);
                var matte = _matting.Run(frame);
                fixed (float* alpha = matte.Alpha)
                fixed (byte* output = buffer)
                {
                    NativeMethods.PcVanishLearn(vanish, frame, alpha, matte.Width, matte.Height, 0);
                    Assert.Equal(0, NativeMethods.PcVanishRender(vanish, frame, alpha, matte.Width, matte.Height, (int)effect, progress, 3, output));
                }
                return buffer[y * Width + x];
            }
            Luma(0, 100, 0, 0); // фон за будущим местом человека
            Assert.InRange(Luma(0, 600, 700, 500), 215, 235);
            for (float t = 0.1f; t < 1; t += 0.1f) Luma(t, 600, 0, 0);
            Assert.InRange(Luma(1, 600, 700, 500), Background(700, 500) - 3, Background(700, 500) + 3);
        }
        finally { NativeMethods.PcVanishDestroy(vanish); }
    }

    [Fact]
    public void KeepsPersonHiddenWhenModelFails()
    {
        _engine.Options = new VanishOptions { Enabled = true, Gesture = Gesture.None, DurationMs = 100 };
        RunUntil(() => _status is { Ready: true, Coverage: > 0.7 }, 100, "фон");
        _engine.Toggle();
        var hidden = DateTime.UtcNow;
        RunUntil(() => DateTime.UtcNow - hidden > TimeSpan.FromMilliseconds(300), 600, "переход");
        _matting.Broken = true;
        var result = _engine.Process(Draw(600));
        Assert.True(result.Y != _pixels);
        Assert.InRange(result.Y[500 * Width + 700], Background(700, 500) - 12, Background(700, 500) + 12);
    }

    private sealed class RectangleMatting : IMatting
    {
        private readonly float[] _alpha = new float[Width / 2 * (Height / 2)];
        public volatile int X;
        public volatile bool Broken;
        public string Device => "тест";

        public Matte Run(in NativeFrame frame)
        {
            if (Broken) throw new InvalidOperationException("сломано");
            // Маска строится по самому кадру: фоновый поток мог получить более ранний.
            for (int y = 0; y < Height / 2; y++)
                for (int x = 0; x < Width / 2; x++)
                    _alpha[y * (Width / 2) + x] = frame.Y[(long)y * 2 * frame.StrideY + x * 2] > 215 ? 1 : 0;
            return new Matte(_alpha, Width / 2, Height / 2);
        }

        public void Dispose() { }
    }

    private sealed class FakeHands : IHandTracker
    {
        public volatile bool Victory;

        public IReadOnlyList<Hand> Track(in NativeFrame frame)
        {
            if (!Victory) return [];
            var p = new Vector2[21];
            p[0] = new(500, 500);
            for (int i = 1; i < 21; i++) p[i] = new(500, 420); // большой, безымянный и мизинец согнуты
            (p[5], p[6], p[7], p[8]) = (new(480, 400), new(470, 360), new(462, 330), new(455, 300));
            (p[9], p[10], p[11], p[12]) = (new(505, 400), new(515, 360), new(523, 330), new(530, 300));
            return [new Hand(p, 1)];
        }

        public void Dispose() { }
    }
}

public unsafe class ModelTests
{
    [Fact]
    public void ModelsFindNobodyInEmptyRoom()
    {
        const int width = 1280, height = 720;
        var pixels = new byte[width * height * 3 / 2];
        for (int i = 0; i < width * height; i++) pixels[i] = (byte)(70 + i % width / 12);
        pixels.AsSpan(width * height).Fill(128);
        fixed (byte* p = pixels)
        {
            var frame = new NativeFrame { Y = p, Uv = p + width * height, StrideY = width, StrideUv = width, Width = width, Height = height };
            using var matting = new MattingModel(allowGpu: false);
            for (int i = 0; i < 2; i++)
            {
                var matte = matting.Run(frame);
                Assert.Equal((960, 540), (matte.Width, matte.Height));
                Assert.True(matte.Alpha.Average() < 0.02);
            }
            using var hands = new HandTracker();
            Assert.Empty(hands.Track(frame));
        }
    }
}

public class SoundTests
{
    [Fact]
    public void BuiltInSoundsAreAudibleAndClean()
    {
        foreach (var (id, _) in SoundBoard.BuiltIn)
        {
            var samples = SoundBoard.Synthesize(id);
            Assert.True(samples.Max(Math.Abs) is > 0.15f and <= 1, id);
            Assert.True(Math.Abs(samples[0]) < 0.05 && Math.Abs(samples[^1]) < 0.05, $"{id}: щелчок на краю");
        }
    }
}
