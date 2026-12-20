using System.Diagnostics;
using System.Runtime.InteropServices;
using PhoneCam.Core.Video;

namespace PhoneCam.Core.Vanish;

/// <summary>Порядок совпадает с enum Effect в windows/Native/Vanish.cpp.</summary>
public enum VanishEffect { Dissolve, Cut, Teleport, Glitch, Smoke, Dust, Shatter }

public sealed record VanishOptions
{
    public bool Enabled { get; init; }
    public Gesture Gesture { get; init; } = Gesture.Victory;
    public VanishEffect Effect { get; init; } = VanishEffect.Dust;
    public int DurationMs { get; init; } = 1400;
    /// <summary>Имя встроенного звука, путь к файлу или пустая строка.</summary>
    public string VanishSound { get; init; } = "whoosh";
    public string AppearSound { get; init; } = "pop";
    public double Volume { get; init; } = 0.7;
}

/// <param name="Coverage">Какая доля фона известна, 0…1.</param>
/// <param name="Countdown">Секунды до запоминания фона или null.</param>
public sealed record VanishStatus(bool Ready, bool Hidden, double Coverage, Gesture Pose, int? Countdown, string Device, double MatteMs);

/// <summary>
/// Стоит между декодером и обработкой картинки. Пока человек виден, кадры проходят нетронутыми, а фоновый
/// поток ищет жест и запоминает фон. После жеста человек вырезается синхронно с кадром.
/// </summary>
public sealed unsafe class VanishEngine : IDisposable
{
    private const int MaxSide = 1920;
    private static readonly TimeSpan RememberDelay = TimeSpan.FromSeconds(5);

    private readonly Func<IMatting> _createMatting;
    private readonly Func<IHandTracker> _createHands;
    private readonly nint _native = NativeMethods.PcVanishCreate();
    private readonly object _mattingLock = new();
    private readonly AutoResetEvent _wake = new(false);
    private readonly Thread _worker;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly GestureRecognizer _recognizer = new();
    private readonly FrameBuffer _work = new(), _background = new(), _output = new();

    private IMatting? _matting;
    private IHandTracker? _hands;
    private volatile VanishOptions _options = new();
    private volatile bool _stop, _ready, _hidden, _workerBusy, _failed;
    private float _progress;
    private TimeSpan _last, _lastLearn, _lastStatus;
    private long _rememberAt;
    private volatile float _coverage;
    private double _matteMs;
    private uint _seed = 1;
    private int _frames;
    private bool _hasOutput;

    public VanishEngine() : this(() => new MattingModel(allowGpu: true), () => new HandTracker()) { }

    public VanishEngine(Func<IMatting> createMatting, Func<IHandTracker> createHands)
    {
        _createMatting = createMatting;
        _createHands = createHands;
        _worker = new Thread(Work) { IsBackground = true, Name = "PhoneCam vanish", Priority = ThreadPriority.BelowNormal };
        _worker.Start();
    }

    // События приходят на фоновых потоках.
    public event Action<VanishStatus>? StatusChanged;
    /// <summary>Переход начался: true — исчезает, false — появляется.</summary>
    public event Action<bool>? Switched;
    public event Action<string>? Error;

    public bool Hidden => _hidden;

    public VanishOptions Options
    {
        get => _options;
        set
        {
            bool wasEnabled = _options.Enabled;
            _options = value;
            if (value.Enabled && !wasEnabled) _failed = false;
            if (!value.Enabled && _hidden) _hidden = false;
            _wake.Set();
        }
    }

    /// <summary>Исчезнуть или появиться.</summary>
    public void Toggle()
    {
        if (!_options.Enabled || !_ready) return;
        _seed = (uint)Random.Shared.Next();
        _hidden = !_hidden;
        Switched?.Invoke(_hidden);
        ReportStatus(force: true);
    }

    /// <summary>Через 5 секунд запоминает кадр целиком: человек за это время должен выйти.</summary>
    public void RememberBackground()
    {
        if (_options.Enabled && _ready) Interlocked.Exchange(ref _rememberAt, (_clock.Elapsed + RememberDelay).Ticks);
    }

    /// <summary>Вызывается на потоке видео. Результат действует до следующего вызова.</summary>
    public NativeFrame Process(in NativeFrame frame)
    {
        var options = _options;
        var now = _clock.Elapsed;
        float step = (float)((now - _last).TotalMilliseconds / Math.Clamp(options.DurationMs, 100, 5000));
        _last = now;
        if (!options.Enabled || !_ready)
        {
            _progress = 0;
            return frame;
        }
        _progress = Math.Clamp(_progress + (_hidden ? step : -step), 0, 1);
        bool idle = !_workerBusy;
        if (_progress <= 0 && !idle) return frame;

        var source = Shrink(frame);
        if (idle)
        {
            _background.CopyFrom(source);
            _workerBusy = true;
            _wake.Set();
        }
        if (_progress <= 0) return frame;

        try
        {
            _output.Resize(source.Width, source.Height);
            lock (_mattingLock)
            {
                var matte = RunMatting(source);
                fixed (float* alpha = matte.Alpha)
                {
                    // Человек двигается и открывает новые части фона.
                    if (_frames++ % 6 == 0) _coverage = NativeMethods.PcVanishLearn(_native, source, alpha, matte.Width, matte.Height, 0);
                    Marshal.ThrowExceptionForHR(NativeMethods.PcVanishRender(_native, source, alpha, matte.Width, matte.Height,
                        (int)options.Effect, _progress, _seed, _output.Pointer));
                }
            }
            _hasOutput = true;
        }
        catch (Exception e)
        {
            // Скрытого человека нельзя показать из-за сбоя: держим последний кадр без него.
            Fail(e);
            if (!_hasOutput) return frame;
        }
        return _output.Frame(frame.Timestamp);
    }

    /// <summary>Нейросетям и фону хватает 1080p, а 4K втрое дороже.</summary>
    private NativeFrame Shrink(in NativeFrame frame)
    {
        int side = Math.Max(frame.Width, frame.Height);
        if (side <= MaxSide) return frame;
        int width = frame.Width * MaxSide / side & ~1, height = frame.Height * MaxSide / side & ~1;
        _work.Resize(width, height);
        var layout = new ProcessOptions
        {
            SrcWidth = frame.Width, SrcHeight = frame.Height, DstWidth = width, DstHeight = height, Contrast = 1, Saturation = 1,
        };
        Marshal.ThrowExceptionForHR(NativeMethods.PcProcessFrame(frame, layout, _work.Pointer, width, height));
        return _work.Frame(frame.Timestamp);
    }

    private Matte RunMatting(in NativeFrame frame)
    {
        long start = Stopwatch.GetTimestamp();
        var matte = _matting!.Run(frame);
        double ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        _matteMs = _matteMs == 0 ? ms : _matteMs * 0.9 + ms * 0.1;
        return matte;
    }

    private void Work()
    {
        while (!_stop)
        {
            _wake.WaitOne();
            if (_stop) break;
            try
            {
                if (_options.Enabled && !_ready && !_failed) Load();
                if (_workerBusy) Analyze();
            }
            catch (Exception e) { Fail(e); }
            finally { _workerBusy = false; }
        }
    }

    private void Load()
    {
        ReportStatus(force: true);
        _hands ??= _createHands();
        _matting ??= _createMatting();
        _ready = true;
        ReportStatus(force: true);
    }

    private void Analyze()
    {
        var options = _options;
        if (!options.Enabled || !_ready) return;
        var frame = _background.Frame(0);
        var now = _clock.Elapsed;

        if (options.Gesture != Gesture.None)
        {
            if (_recognizer.Update(_hands!.Track(frame), options.Gesture, now)) Toggle();
        }
        else _recognizer.Reset();

        long remember = Interlocked.Read(ref _rememberAt);
        bool rememberNow = remember != 0 && now.Ticks >= remember;
        // Пока человек виден, маска нужна только для фона, хватает нескольких раз в секунду.
        if (rememberNow || (!_hidden && now - _lastLearn > TimeSpan.FromMilliseconds(120)))
        {
            _lastLearn = now;
            lock (_mattingLock)
            {
                var matte = RunMatting(frame);
                if (rememberNow)
                {
                    Interlocked.Exchange(ref _rememberAt, 0);
                    if (matte.Alpha.Count(a => a > 0.5f) > matte.Alpha.Length / 200)
                    {
                        rememberNow = false;
                        Error?.Invoke("Фон не запомнен: в кадре ещё кто-то есть");
                    }
                    else NativeMethods.PcVanishReset(_native);
                }
                fixed (float* alpha = matte.Alpha)
                    _coverage = NativeMethods.PcVanishLearn(_native, frame, alpha, matte.Width, matte.Height, rememberNow ? 1 : 0);
            }
        }
        ReportStatus(force: false);
    }

    private void ReportStatus(bool force)
    {
        var now = _clock.Elapsed;
        if (!force && now - _lastStatus < TimeSpan.FromMilliseconds(200)) return;
        _lastStatus = now;
        long remember = Interlocked.Read(ref _rememberAt);
        int? countdown = remember == 0 ? null : Math.Max(0, (int)Math.Ceiling((TimeSpan.FromTicks(remember) - now).TotalSeconds));
        StatusChanged?.Invoke(new VanishStatus(_ready, _hidden, Math.Max(0, _coverage), _recognizer.Pose, countdown, _matting?.Device ?? "", _matteMs));
    }

    private void Fail(Exception e)
    {
        if (_failed) return;
        _failed = true;
        Error?.Invoke("Исчезновение: " + e.Message);
    }

    public void Dispose()
    {
        _stop = true;
        _wake.Set();
        _worker.Join();
        _hands?.Dispose();
        _matting?.Dispose();
        NativeMethods.PcVanishDestroy(_native);
        _work.Dispose();
        _background.Dispose();
        _output.Dispose();
        _wake.Dispose();
    }

    /// <summary>Плотный NV12 в неуправляемой памяти.</summary>
    private sealed class FrameBuffer : IDisposable
    {
        private int _width, _height;
        public byte* Pointer { get; private set; }

        public void Resize(int width, int height)
        {
            if (_width == width && _height == height) return;
            NativeMemory.Free(Pointer);
            Pointer = (byte*)NativeMemory.Alloc((nuint)(width * height * 3 / 2));
            (_width, _height) = (width, height);
        }

        public void CopyFrom(in NativeFrame frame)
        {
            Resize(frame.Width, frame.Height);
            byte* target = Pointer;
            for (int y = 0; y < _height; y++, target += _width)
                Buffer.MemoryCopy(frame.Y + (long)y * frame.StrideY, target, _width, _width);
            for (int y = 0; y < _height / 2; y++, target += _width)
                Buffer.MemoryCopy(frame.Uv + (long)y * frame.StrideUv, target, _width, _width);
        }

        public NativeFrame Frame(long timestamp) => new()
        {
            Y = Pointer, Uv = Pointer + (long)_width * _height, StrideY = _width, StrideUv = _width,
            Width = _width, Height = _height, Timestamp = timestamp,
        };

        public void Dispose() => NativeMemory.Free(Pointer);
    }
}
