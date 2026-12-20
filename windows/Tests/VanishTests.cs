using System.Runtime.InteropServices;
using PhoneCam.Core.Audio;
using PhoneCam.Core.Vanish;
using PhoneCam.Core.Video;
using Xunit;

namespace PhoneCam.Tests;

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
        _engine = new VanishEngine(() => _matting, () => _hands, () => null);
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
        _engine.Options = new VanishOptions { Enabled = true, Mode = GestureMode.Meme, DurationMs = 100, Effect = VanishEffect.Dissolve };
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
        _engine.Options = new VanishOptions { Enabled = true, Mode = GestureMode.Off };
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
        _engine.Options = new VanishOptions { Enabled = true, Mode = GestureMode.Off, DurationMs = 100 };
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

        public IReadOnlyList<Hand> Track(in NativeFrame frame) =>
            Victory ? [GestureTests.MakeHand(0.5f, [true, true, false, false], y: 0.9f)] : [];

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
            // В Windows Server без Media Foundation распознавателя лиц может не быть.
            FaceFinder? face = null;
            try { face = new FaceFinder(); } catch (Exception e) when (e is System.Runtime.InteropServices.COMException or NotImplementedException or TypeLoadException) { }
            using (face) Assert.Null(face?.Find(frame));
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
