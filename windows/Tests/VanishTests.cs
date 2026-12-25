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
        NativeFrame result = default;
        for (int i = 0; i < 30; i++) result = _engine.Process(Draw(900));
        Assert.Equal(5, result.Timestamp);
        for (int y = 10; y < Height; y += 53)
            for (int x = 10; x < Width; x += 37)
            {
                Assert.InRange(result.Y[y * Width + x], Background(x, y) - 3, Background(x, y) + 3);
                Assert.InRange(result.Uv[y / 2 * Width + (x & ~1)], 126, 130);
            }

        _engine.Toggle();
        RunUntil(() => _engine.Process(Draw(900)).Y == _pixels, 900, "возвращение");
    }

    [Fact]
    public void RemembersEmptyRoomOnRequest()
    {
        _engine.Options = new VanishOptions { Enabled = true, Mode = GestureMode.Off };
        RunUntil(() => _status is { Ready: true, Coverage: > 0.5 }, 500, "запуск");
        Assert.True(_status!.Coverage < 0.99);
        _engine.RememberBackground();
        RunUntil(() => _status is { Countdown: > 0 }, 500, "отсчёт");
        RunUntil(() => _status is { Countdown: null, Coverage: 1 }, -400, "фон без человека");
        // Человек вернулся и исчез: на его месте сразу настоящий фон.
        _engine.Toggle();
        var hidden = DateTime.UtcNow;
        RunUntil(() => DateTime.UtcNow - hidden > TimeSpan.FromMilliseconds(1600), 500, "исчезновение");
        var result = _engine.Process(Draw(500));
        Assert.InRange(result.Y[500 * Width + 600], Background(600, 500) - 3, Background(600, 500) + 3);
    }

    [Theory]
    [InlineData(VanishEffect.Dissolve), InlineData(VanishEffect.Cut), InlineData(VanishEffect.Teleport), InlineData(VanishEffect.Glitch)]
    [InlineData(VanishEffect.Smoke), InlineData(VanishEffect.Dust), InlineData(VanishEffect.Shatter), InlineData(VanishEffect.Zoom)]
    public void EffectStartsWithPersonAndEndsWithBackground(VanishEffect effect)
    {
        nint vanish = NativeMethods.PcVanishCreate();
        try
        {
            var buffer = new byte[Width * Height * 3 / 2];
            float[] options = [.. EffectOptions.For(effect).Select(p => (float)p.Default), 0, 0];
            byte Luma(float progress, int personX, int x, int y)
            {
                var frame = Draw(personX);
                var matte = _matting.Run(frame);
                fixed (float* alpha = matte.Alpha)
                fixed (float* values = options)
                fixed (byte* output = buffer)
                    Assert.Equal(0, NativeMethods.PcVanishRender(vanish, frame, alpha, matte.Width, matte.Height, null, 0, (int)effect, values, progress, 3, output));
                return buffer[y * Width + x];
            }
            Assert.Equal(0, NativeMethods.PcVanishCapture(vanish, Draw(-400)));
            Assert.InRange(Luma(0, 600, 700, 500), 215, 235);
            // Середина перехода не должна падать ни на краях настроек, ни у края кадра, и настройка должна что-то менять.
            var parameters = EffectOptions.For(effect);
            var middle = new List<byte[]>();
            foreach (var pick in new Func<EffectParameter, double>[] { p => p.Minimum, p => p.Maximum })
            {
                options = [.. parameters.Select(p => (float)pick(p)), 0, 0];
                for (float t = 0.1f; t < 1; t += 0.1f) Luma(t, 1150, 0, 0);
                Luma(0.45f, 600, 0, 0);
                middle.Add([.. buffer]);
            }
            Assert.NotEqual(middle[0], middle[1]);
            Assert.InRange(Luma(1, 600, 700, 500), Background(700, 500) - 3, Background(700, 500) + 3);
        }
        finally { NativeMethods.PcVanishDestroy(vanish); }
    }

    /// <summary>Видна только узкая полоса у края: остальной фон должен получить её цвет, а не остаться серым.</summary>
    [Theory]
    [InlineData(0, 0, 80, Height), InlineData(Width - 80, 0, 80, Height), InlineData(0, 0, Width, 60), InlineData(0, Height - 60, Width, 60)]
    public void FillsWholeBackgroundFromNarrowStrip(int left, int top, int width, int height)
    {
        const int mw = Width / 2, mh = Height / 2;
        var matte = new float[mw * mh];
        for (int y = 0; y < mh; y++)
            for (int x = 0; x < mw; x++)
                matte[y * mw + x] = x * 2 >= left && x * 2 < left + width && y * 2 >= top && y * 2 < top + height ? 0 : 1;
        new Span<byte>(_pixels, Width * Height).Fill(200);
        new Span<byte>(_pixels + Width * Height, Width * Height / 2).Fill(90);
        var frame = new NativeFrame { Y = _pixels, Uv = _pixels + Width * Height, StrideY = Width, StrideUv = Width, Width = Width, Height = Height };
        var result = new byte[Width * Height * 3 / 2];
        nint vanish = NativeMethods.PcVanishCreate();
        try
        {
            fixed (float* alpha = matte, options = new float[2])
            fixed (byte* output = result)
            {
                for (int i = 0; i < 10; i++) Assert.InRange(NativeMethods.PcVanishLearn(vanish, frame, alpha, mw, mh, null, 0), 0, 0.2f);
                Assert.Equal(0, NativeMethods.PcVanishRender(vanish, frame, alpha, mw, mh, null, 0, 0, options, 1, 3, output));
            }
        }
        finally { NativeMethods.PcVanishDestroy(vanish); }
        Assert.All(result.Take(Width * Height).Where((_, i) => i % 997 == 0), v => Assert.InRange(v, 196, 204));
        Assert.All(result.Skip(Width * Height).Where((_, i) => i % 997 == 0), v => Assert.InRange(v, 86, 94));
    }

    /// <summary>У появления своя длительность, а пробный показ всегда оставляет человека видимым и не выдаёт скрытого.</summary>
    [Fact]
    public void DemoPlaysOneTransitionAndRestores()
    {
        _engine.Options = new VanishOptions
        {
            Enabled = true, Mode = GestureMode.Off, Effect = VanishEffect.Cut, DurationMs = 100, AppearEffect = VanishEffect.Smoke, AppearDurationMs = 600,
        };
        RunUntil(() => _status is { Ready: true }, 500, "запуск");
        var played = new List<bool>();
        _engine.Switching = hiding =>
        {
            played.Add(hiding);
            return 0;
        };
        foreach (bool hiding in new[] { true, false })
        {
            bool changed = false;
            var demo = _engine.DemoAsync(hiding);
            _engine.Toggle(); // во время показа не действует
            RunUntil(() => (changed |= _engine.Process(Draw(500)).Y != _pixels) && demo.IsCompleted, 500, "показ");
            Assert.False(_engine.Hidden);
            Assert.True(_engine.Process(Draw(500)).Y == _pixels);
        }
        Assert.Equal([true, false], played);

        _engine.Toggle();
        RunUntil(() => _engine.Hidden, 500, "исчезновение");
        Assert.True(_engine.DemoAsync(false).IsCompleted);
        Assert.True(_engine.Hidden);
        // Появление идёт со своей длительностью: через 300 мс оно ещё не закончено.
        Thread.Sleep(150);
        _engine.Process(Draw(500));
        _engine.Toggle();
        var start = DateTime.UtcNow;
        RunUntil(() => _engine.Process(Draw(500)).Y == _pixels, 500, "появление");
        Assert.True(DateTime.UtcNow - start > TimeSpan.FromMilliseconds(450));
    }

    [Fact]
    public void WaitsForSoundBeforeSwitching()
    {
        _engine.Options = new VanishOptions { Enabled = true, Mode = GestureMode.Off };
        RunUntil(() => _status is { Ready: true }, 500, "запуск");
        var asked = new List<bool>();
        _engine.Switching = hiding =>
        {
            asked.Add(hiding);
            return 300;
        };
        _engine.Toggle();
        _engine.Toggle(); // повторное нажатие во время ожидания
        Assert.False(_engine.Hidden);
        RunUntil(() => _engine.Hidden, 500, "исчезновение после звука");
        _engine.Switching = _ => throw new InvalidOperationException("звук сломан");
        _engine.Toggle();
        Assert.False(_engine.Hidden);
        Assert.Equal([true], asked);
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
    public async Task BuiltInSoundsAreAudibleAndShort()
    {
        foreach (var (id, _) in SoundBoard.BuiltIn)
        {
            var shape = await new SoundBoard().ShapeAsync(id, false);
            Assert.True(shape.Peaks.Max() is > 0.3f and <= 1.05f, id);
            Assert.True(shape is { LengthMs: > 200 and < 3000, HitMs: < 700 }, $"{id}: {shape.LengthMs}, {shape.HitMs}");
        }
    }

    [Fact]
    public void FindsHitAndPlansAroundIt()
    {
        // Стерео, 1 кГц: тишина, удар на 500–520 мс, тишина.
        var samples = new float[2000];
        for (int i = 1000; i < 1040; i++) samples[i] = 0.8f;
        Assert.Equal((510, 540), SoundTiming.Find(samples, 2, 1000));
        Assert.Equal((0, 0), SoundTiming.Find([], 1, 44100));

        // Удар и нужный момент эффекта совпадают при любых настройках.
        foreach (bool hiding in new[] { true, false })
            foreach (double offset in new[] { -500.0, 0, 1500 })
                foreach (double hit in new[] { 10.0, 510 })
                {
                    var plan = SoundTiming.Plan(hit, hiding, offset, 1400);
                    Assert.True(plan is { Skip: >= 0, SoundDelay: >= 0, EffectDelay: >= 0 } && plan.Skip <= hit);
                    double hitAt = plan.SoundDelay + hit - plan.Skip, moment = plan.EffectDelay + (hiding ? 0 : 1400);
                    Assert.Equal(offset, moment - hitAt, 6);
                }
        Assert.Equal(new SoundPlan(450, 0, 60), SoundTiming.Plan(510, true, 0, 1400));
        // Звук целиком: анимация ждёт своей метки.
        Assert.Equal(new SoundPlan(0, 0, 510), SoundTiming.Plan(510, true, 0, 1400, full: true));
        Assert.Equal(new SoundPlan(0, 890, 0), SoundTiming.Plan(510, false, 0, 1400, full: true));
    }

    [Fact]
    public void ReversedSoundHitsNearItsEnd()
    {
        var board = new SoundBoard();
        Assert.True(board.Hit("shatter", false) < 200);
        Assert.True(board.Hit("shatter", true) > 500);
        Assert.Null(board.Hit("", false));
        Assert.Null(board.Hit(@"C:\нет такого файла.mp3", false));
    }

    [Fact]
    public void EffectValuesSurviveBadSettings()
    {
        Assert.Equal([1, 250], EffectOptions.Values(VanishEffect.Teleport, null));
        Assert.Equal([2, 250], EffectOptions.Values(VanishEffect.Teleport, new Dictionary<VanishEffect, double[]> { [VanishEffect.Teleport] = [99] }));
        Assert.Equal([0.3, 6], EffectOptions.Values(VanishEffect.Dust, new Dictionary<VanishEffect, double[]> { [VanishEffect.Dust] = [-5, 7, 8] }));
    }
}
