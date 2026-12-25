using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using PhoneCam.Core.Video;

namespace PhoneCam.Core.Vanish;

/// <summary>Порядок совпадает с enum Effect в windows/Native/Vanish.cpp.</summary>
public enum VanishEffect { Dissolve, Cut, Teleport, Glitch, Smoke, Dust, Shatter, Zoom }

public sealed record VanishOptions
{
    public const string PhoneMicrophone = "phone";

    public bool Enabled { get; init; }
    public GestureMode Mode { get; init; } = GestureMode.Snap;
    public GestureTuning Tuning { get; init; } = new();
    public IReadOnlyList<RecordedGesture> Gestures { get; init; } = [];
    /// <summary>Микрофон для щелчка: пустая строка — по умолчанию в Windows, PhoneMicrophone — телефон, иначе устройство.</summary>
    public string Microphone { get; init; } = "";
    public VanishEffect Effect { get; init; } = VanishEffect.Dust;
    public int DurationMs { get; init; } = 1400;
    /// <summary>Изменённые настройки эффектов, см. EffectOptions.</summary>
    public IReadOnlyDictionary<VanishEffect, double[]> EffectValues { get; init; } = new Dictionary<VanishEffect, double[]>();
    /// <summary>Сколько ждать после «Запомнить фон».</summary>
    public int RememberDelayMs { get; init; } = 5000;
    /// <summary>Имя встроенного звука, путь к файлу или пустая строка.</summary>
    public string VanishSound { get; init; } = "dust";
    public string AppearSound { get; init; } = "flash";
    /// <summary>Анимация появления; null — такая же, как при исчезновении.</summary>
    public VanishEffect? AppearEffect { get; init; }
    public int? AppearDurationMs { get; init; }
    public IReadOnlyDictionary<VanishEffect, double[]>? AppearEffectValues { get; init; }
    /// <summary>Играть звук с самого начала, а анимация ждёт своего места в нём. Иначе начало звука пропускается, чтобы ответить на жест сразу.</summary>
    public bool VanishFullSound { get; init; }
    public bool AppearFullSound { get; init; }
    /// <summary>Проигрывать задом наперёд.</summary>
    public bool VanishReversed { get; init; }
    public bool AppearReversed { get; init; }
    /// <summary>Сдвиг эффекта относительно самого громкого места звука.</summary>
    public int VanishOffsetMs { get; init; }
    public int AppearOffsetMs { get; init; }
    /// <summary>Рисовать найденные кисти поверх превью в студии.</summary>
    public bool ShowHands { get; init; } = true;
    /// <summary>Громкость для вас.</summary>
    public double Volume { get; init; } = 0.7;
    /// <summary>Громкость для собеседников; null — как для вас.</summary>
    public double? CallVolume { get; init; }

    private static readonly Dictionary<string, string> OldSounds = new()
    {
        ["whoosh"] = "dust", ["pop"] = "flash", ["poof"] = "smoke", ["sparkle"] = "dissolve", ["zap"] = "glitch", ["boom"] = "zoom",
        ["glass"] = "shatter", ["bubble"] = "smoke",
    };

    public Transition For(bool hiding) => hiding
        ? new(Effect, DurationMs, EffectValues, VanishSound, VanishReversed, VanishOffsetMs, VanishFullSound)
        : new(AppearEffect ?? Effect, AppearDurationMs ?? DurationMs, AppearEffectValues ?? EffectValues, AppearSound, AppearReversed,
            AppearOffsetMs, AppearFullSound);

    /// <summary>Настройки прежних версий: печатей больше нет, вместо них щелчок.</summary>
    public static void Upgrade(JsonNode? saved)
    {
        if (saved is not JsonObject vanish) return;
        if (vanish["Mode"]?.ToString() is "Seals" or "SealsOneHand") vanish["Mode"] = nameof(GestureMode.Snap);
        // SealGapMs есть только в старых файлах; 75 — прежнее значение по умолчанию.
        if (vanish["Tuning"] is JsonObject tuning && tuning.Remove("SealGapMs") && tuning["SnapSensitivity"]?.ToString() == "75")
            tuning["SnapSensitivity"] = new GestureTuning().SnapSensitivity;
        // Синтезированные звуки заменены записанными.
        foreach (var key in new[] { nameof(VanishSound), nameof(AppearSound) })
            if (OldSounds.TryGetValue(vanish[key]?.ToString() ?? "", out var sound)) vanish[key] = sound;
    }
}

/// <summary>Анимация и звук в одну сторону.</summary>
/// <param name="Offset">На сколько мс сдвинут от самого громкого места звука: при исчезновении — начало анимации, при появлении — её конец.</param>
public sealed record Transition(VanishEffect Effect, int DurationMs, IReadOnlyDictionary<VanishEffect, double[]> Values, string Sound,
    bool Reversed, int Offset, bool FullSound);

/// <param name="Coverage">Какая доля фона известна, 0…1.</param>
/// <param name="Pose">Что сейчас показывают руки.</param>
/// <param name="Progress">Как продвигается жест: щелчок, удержание, совпадение.</param>
/// <param name="Countdown">Секунды до запоминания фона или null.</param>
/// <param name="Record">Что сейчас делать при записи жеста или null.</param>
/// <param name="Matches">Сходство своих жестов, см. GestureController.Matches.</param>
public sealed record VanishStatus(bool Ready, bool Hidden, double Coverage, string Pose, string Progress, int? Countdown,
    string? Record, string Device, double MatteMs, IReadOnlyDictionary<string, double> Matches);

/// <summary>
/// Стоит между декодером и обработкой картинки. Пока человек виден, кадры проходят нетронутыми, а фоновый
/// поток ищет жест и запоминает фон. После жеста человек вырезается синхронно с кадром.
/// </summary>
public sealed unsafe class VanishEngine : IDisposable
{
    private const int MaxSide = 1920;
    private const double RecordDelayMs = 3000, RecordPauseMs = 1700, FaceIntervalMs = 100;
    /// <summary>Фон учится непрерывно, но видеокарту не стоит занимать на каждом кадре.</summary>
    private static readonly TimeSpan LearnInterval = TimeSpan.FromMilliseconds(60);
    /// <summary>Первые маски пропускаются: сеть и экспозиция камеры ещё устанавливаются.</summary>
    private const int WarmUpMasks = 30;

    private readonly Func<IMatting> _createMatting;
    private readonly Func<IHandTracker> _createHands;
    private readonly Func<IFaceFinder?> _createFace;
    private readonly nint _native = NativeMethods.PcVanishCreate();
    private readonly object _mattingLock = new();
    private readonly AutoResetEvent _wake = new(false);
    private readonly Thread _worker;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly GestureController _gestures = new();
    private readonly FrameBuffer _work = new(), _background = new(), _output = new();

    private IMatting? _matting;
    private IHandTracker? _hands;
    private IFaceFinder? _faceFinder;
    private FaceBox? _face;
    private double _backgroundTime, _lastFace = -1e9;
    private readonly object _recordLock = new();
    private GestureSession? _record;
    private double _recordStart;
    private string _recordNote = "";
    private List<GestureFrame> _recorded = [];
    /// <summary>Повторы немного разные, чтобы жест узнавался не только в одном темпе.</summary>
    private static readonly string[] TakeHints = ["", "ещё раз так же", "чуть быстрее", "чуть медленнее", "как в жизни"];
    private volatile VanishOptions _options = new();
    private volatile bool _stop, _ready, _hidden, _workerBusy, _failed;
    private float _progress;
    private TimeSpan _last, _lastLearn, _lastStatus;
    private long _rememberAt;
    private int _switching, _jump;
    /// <summary>Анимация какого перехода идёт. Меняется только в крайних положениях, чтобы картинка не прыгала на полпути.</summary>
    private bool _hiding;
    private volatile float _coverage;
    private double _matteMs;
    private uint _seed = 1;
    private int _frames, _masks;
    /// <summary>Кисти последнего кадра: их закрашивают в масках, сеть силуэта поднятую руку часто теряет.</summary>
    private volatile float[] _handPoints = [];
    private bool _hasOutput;

    public VanishEngine() : this(() => new MattingModel(allowGpu: true), () => new HandTracker(), CreateFaceFinder) { }

    public VanishEngine(Func<IMatting> createMatting, Func<IHandTracker> createHands, Func<IFaceFinder?> createFace)
    {
        _createMatting = createMatting;
        _createHands = createHands;
        _createFace = createFace;
        _worker = new Thread(Work) { IsBackground = true, Name = "PhoneCam vanish", Priority = ThreadPriority.BelowNormal };
        _worker.Start();
    }

    // События приходят на фоновых потоках.
    public event Action<VanishStatus>? StatusChanged;
    public event Action<string>? Error;
    /// <summary>Запись жеста закончена: повторы или null и причина, почему не вышло.</summary>
    public event Action<IReadOnlyList<GestureTake>?, string>? Recorded;
    /// <summary>Кисти в очередном кадре (пустой список — рук нет) и пути своих жестов.</summary>
    public event Action<IReadOnlyList<Hand>, IReadOnlyList<GesturePath>>? HandsTracked;

    /// <summary>Вызывается перед переходом: true — исчезает. Возвращает, сколько миллисекунд подождать, чтобы попасть в звук.</summary>
    public Func<bool, double>? Switching { get; set; }

    public bool Hidden => _hidden;

    /// <summary>Возраст кадра по метке телефона, мс: звук и руки сравниваются по времени съёмки.</summary>
    public Func<ulong, double?>? AgeProvider { get; set; }

    private double NowMs => _clock.Elapsed.TotalMilliseconds;

    private static FaceFinder? CreateFaceFinder()
    {
        try { return new FaceFinder(); }
        catch (Exception e) when (e is COMException or NotImplementedException or TypeLoadException) { return null; }
    }

    public VanishOptions Options
    {
        get => _options;
        set
        {
            bool wasEnabled = _options.Enabled;
            _options = value;
            _gestures.Configure(value.Mode, value.Tuning, value.Gestures);
            if (value.Enabled && !wasEnabled) _failed = false;
            if (!value.Enabled && _hidden) _hidden = false;
            _wake.Set();
        }
    }

    /// <summary>Исчезнуть или появиться.</summary>
    public void Toggle()
    {
        if (!_options.Enabled || !_ready) return;
        // Пока переход ждёт звука, повторные нажатия не считаются.
        if (Interlocked.Exchange(ref _switching, 1) != 0) return;
        double delay = StartSound(!_hidden);
        if (delay < 1) Switch();
        else Task.Delay((int)delay).ContinueWith(_ => Switch(), TaskScheduler.Default);
    }

    private double StartSound(bool hiding)
    {
        try { return Switching?.Invoke(hiding) ?? 0; }
        catch (Exception e)
        {
            Error?.Invoke("Звук эффекта: " + e.Message);
            return 0;
        }
    }

    /// <summary>Проигрывает один переход, чтобы его настроить, и оставляет человека видимым. Скрытого не показывает.</summary>
    public Task DemoAsync(bool hiding)
    {
        if (!_options.Enabled || !_ready || _hidden || _progress > 0 || Interlocked.Exchange(ref _switching, 1) != 0) return Task.CompletedTask;
        return Task.Run(() => Demo(hiding));
    }

    private void Demo(bool hiding)
    {
        try
        {
            if (!hiding)
            {
                Jump(hidden: true);
                Thread.Sleep(400);
            }
            Thread.Sleep((int)StartSound(hiding));
            if (!_options.Enabled) return;
            _seed = (uint)Random.Shared.Next();
            _hidden = hiding;
            ReportStatus(force: true);
            Thread.Sleep(_options.For(hiding).DurationMs + 500);
        }
        finally
        {
            if (_hidden) Jump(hidden: false);
            Volatile.Write(ref _switching, 0);
        }
    }

    /// <summary>Скрывает или показывает сразу, без анимации.</summary>
    private void Jump(bool hidden)
    {
        _hidden = hidden && _options.Enabled;
        Volatile.Write(ref _jump, 1);
        ReportStatus(force: true);
    }

    private void Switch()
    {
        // За время ожидания эффект могли выключить.
        if (_options.Enabled)
        {
            _seed = (uint)Random.Shared.Next();
            _hidden = !_hidden;
        }
        Volatile.Write(ref _switching, 0);
        ReportStatus(force: true);
    }

    /// <summary>Через заданное время запоминает кадр целиком: человек за это время должен выйти.</summary>
    public void RememberBackground()
    {
        var options = _options;
        if (options.Enabled && _ready)
            Interlocked.Exchange(ref _rememberAt, (_clock.Elapsed + TimeSpan.FromMilliseconds(Math.Clamp(options.RememberDelayMs, 1000, 15000))).Ticks);
    }

    /// <summary>Звук для распознавания щелчка: моно, −1…1; ageMs — сколько миллисекунд назад записан последний сэмпл.</summary>
    public void Listen(ReadOnlySpan<float> samples, int rate, double ageMs)
    {
        if (_options.Enabled && _ready) _gestures.Listen(samples, rate, NowMs - ageMs);
    }

    /// <summary>Через 3 секунды начинает записывать повторы жеста; existing — жест, который дозаписывают.</summary>
    public void RecordGesture(RecordedGesture? existing = null)
    {
        if (!_options.Enabled || !_ready) return;
        lock (_recordLock)
        {
            if (_record is not null) return;
            _record = new GestureSession(existing);
            _recordStart = NowMs + RecordDelayMs;
            _recordNote = "Приготовьтесь";
            _recorded = [];
        }
    }

    public void CancelRecording()
    {
        lock (_recordLock) _record = null;
    }

    /// <summary>Вызывается на потоке видео. Результат действует до следующего вызова.</summary>
    public NativeFrame Process(in NativeFrame frame)
    {
        var options = _options;
        var now = _clock.Elapsed;
        if (Interlocked.Exchange(ref _jump, 0) != 0) _progress = _hidden ? 1 : 0;
        if (_progress is <= 0 or >= 1) _hiding = _hidden;
        var transition = options.For(_hiding);
        float step = (float)((now - _last).TotalMilliseconds / Math.Clamp(transition.DurationMs, 100, 5000));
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
            _backgroundTime = now.TotalMilliseconds - (AgeProvider?.Invoke((ulong)frame.Timestamp) ?? 0);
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
                    if (_frames++ % 3 == 0) Learn(source, matte);
                    var hands = _handPoints;
                    fixed (float* points = hands, values = EffectOptions.ForNative(transition))
                    Marshal.ThrowExceptionForHR(NativeMethods.PcVanishRender(_native, source, alpha, matte.Width, matte.Height,
                        points, hands.Length / 42, (int)transition.Effect, values, _progress, _seed, _output.Pointer));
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

    /// <summary>Вызывать под _mattingLock: маска живёт до следующего запуска сети.</summary>
    private void Learn(in NativeFrame frame, Matte matte)
    {
        if (_masks < WarmUpMasks) _masks++;
        if (_masks < WarmUpMasks || Interlocked.Read(ref _rememberAt) != 0) return;
        var hands = _handPoints;
        fixed (float* alpha = matte.Alpha)
        fixed (float* points = hands)
            _coverage = NativeMethods.PcVanishLearn(_native, frame, alpha, matte.Width, matte.Height, points, hands.Length / 42);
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
        _faceFinder ??= _createFace();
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

        WatchHands(frame, options);

        long remember = Interlocked.Read(ref _rememberAt);
        if (remember != 0)
        {
            // До снимка фон не учится. Снимок берёт кадр целиком: к этому моменту в нём никого быть не должно.
            if (now.Ticks >= remember)
            {
                Interlocked.Exchange(ref _rememberAt, 0);
                Marshal.ThrowExceptionForHR(NativeMethods.PcVanishCapture(_native, frame));
                _coverage = 1;
            }
        }
        else if (!_hidden && now - _lastLearn >= LearnInterval)
        {
            _lastLearn = now;
            lock (_mattingLock) Learn(frame, RunMatting(frame));
        }
        ReportStatus(force: false);
    }

    private void WatchHands(in NativeFrame frame, VanishOptions options)
    {
        GestureSession? record;
        lock (_recordLock) record = _record;
        double time = _backgroundTime;
        var hands = _hands!.Track(frame);
        _handPoints = hands.SelectMany(h => h.Points).SelectMany(p => new[] { p.X, p.Y }).ToArray();
        if (_faceFinder is { } finder && (record is not null || _gestures.NeedsFace) && time - _lastFace >= FaceIntervalMs)
        {
            _lastFace = time;
            _face = finder.Find(frame);
        }
        if (record is null)
        {
            bool fired = _gestures.Update(hands, _face, time, _hidden);
            HandsTracked?.Invoke(hands, _gestures.Paths);
            if (fired) Toggle();
            return;
        }
        // Во время записи жесты не срабатывают.
        HandsTracked?.Invoke(hands, [GesturePath.Trail(_recorded)]);
        lock (_recordLock)
        {
            if (_record != record || time < _recordStart) return;
            _recorded.Add(new GestureFrame(hands, time, _face));
            // Первый кадр повтора: «показывайте» должно появиться сразу.
            if (_recorded.Count == 1) _lastStatus = default;
            if (!record.Finished(_recorded)) return;
            string? problem = record.Add(_recorded);
            _recorded = [];
            if (record.Done || record.Failed)
            {
                _record = null;
                Recorded?.Invoke(record.Done ? record.Takes : null, problem ?? "");
            }
            else
            {
                _recordStart = time + RecordPauseMs;
                _recordNote = problem is null ? $"Повтор {record.Takes.Count} записан. Верните руку, дальше {TakeHints[record.Takes.Count]}" : problem + " Повторим";
            }
        }
        ReportStatus(force: true);
    }

    private void ReportStatus(bool force)
    {
        var now = _clock.Elapsed;
        if (!force && now - _lastStatus < TimeSpan.FromMilliseconds(200)) return;
        _lastStatus = now;
        long remember = Interlocked.Read(ref _rememberAt);
        int? countdown = remember == 0 ? null : Math.Max(0, (int)Math.Ceiling((TimeSpan.FromTicks(remember) - now).TotalSeconds));
        string? record = null;
        lock (_recordLock)
        {
            if (_record is { } session)
            {
                int wait = (int)Math.Ceiling((_recordStart - now.TotalMilliseconds) / 1000);
                record = wait > 0 ? $"{_recordNote}: {wait}" : $"Повтор {session.Takes.Count + 1} из {GestureSession.Total}: показывайте!";
            }
        }
        var (pose, progress) = _options.Mode == GestureMode.Off ? ("", "") : _gestures.Describe();
        StatusChanged?.Invoke(new VanishStatus(_ready, _hidden, Math.Max(0, _coverage), pose, progress, countdown, record,
            _matting?.Device ?? "", _matteMs, _gestures.Matches));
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
        _faceFinder?.Dispose();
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
