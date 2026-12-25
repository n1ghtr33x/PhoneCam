using System.Buffers.Binary;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using PhoneCam.Core.Audio;
using PhoneCam.Core.Protocol;
using PhoneCam.Core.Vanish;

namespace PhoneCam.Studio.ViewModels;

/// <summary>Исчезновение по жесту.</summary>
public sealed partial class VanishViewModel : ObservableObject, IDisposable
{
    private readonly Dispatcher _dispatcher;
    private readonly VanishEngine _engine = new();
    private readonly SoundBoard _sounds = new();
    private readonly Func<string?> _microphoneOutput;
    private MicrophoneCapture? _capture;
    private string? _captureId;
    private volatile bool _listenPhone;
    private AudioConfig? _phoneAudio;

    [ObservableProperty] private bool _enabled;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ModeHint), nameof(IsMeme), nameof(IsSnap), nameof(IsSeals), nameof(IsCustom), nameof(HasTuning))]
    private GestureMode _mode;
    [ObservableProperty] private string _microphone;
    [ObservableProperty] private VanishEffect _effect;
    [ObservableProperty] private double _seconds;
    [ObservableProperty] private string _vanishSound;
    [ObservableProperty] private string _appearSound;
    [ObservableProperty] private bool _vanishReversed;
    [ObservableProperty] private bool _appearReversed;
    [ObservableProperty] private double _vanishOffset;
    [ObservableProperty] private double _appearOffset;
    [ObservableProperty] private double _volume;
    [ObservableProperty] private double _callVolume;
    [ObservableProperty] private double _rememberSeconds;
    [ObservableProperty] private bool _showHands;
    private Dictionary<VanishEffect, double[]> _effectValues;

    // Только для показа: в настройки не входят.
    [ObservableProperty] private IReadOnlyList<Choice<string>> _microphones = [];
    [ObservableProperty] private IReadOnlyList<Choice<string>> _soundChoices = [];
    [ObservableProperty] private IReadOnlyList<EffectParameterViewModel> _effectParameters = [];
    [ObservableProperty] private bool _isReady;
    [ObservableProperty] private bool _isHidden;
    [ObservableProperty] private bool _isRecording;
    [ObservableProperty] private string _stateText = "Выключено";
    [ObservableProperty] private string _backgroundText = "";
    [ObservableProperty] private string _poseText = "";
    [ObservableProperty] private string _recordText = "";

    /// <param name="microphoneOutput">Устройство, куда идёт микрофон телефона: туда же уходят звуки.</param>
    public VanishViewModel(VanishOptions options, Dispatcher dispatcher, Func<string?> microphoneOutput)
    {
        _dispatcher = dispatcher;
        _microphoneOutput = microphoneOutput;
        _enabled = options.Enabled;
        _mode = options.Mode;
        _microphone = options.Microphone;
        _effect = options.Effect;
        _seconds = options.DurationMs / 1000.0;
        _vanishSound = options.VanishSound;
        _appearSound = options.AppearSound;
        (_vanishReversed, _appearReversed) = (options.VanishReversed, options.AppearReversed);
        (_vanishOffset, _appearOffset) = (options.VanishOffsetMs, options.AppearOffsetMs);
        _volume = options.Volume;
        _callVolume = options.CallVolume ?? options.Volume;
        _rememberSeconds = options.RememberDelayMs / 1000.0;
        _showHands = options.ShowHands;
        _effectValues = new(options.EffectValues ?? new Dictionary<VanishEffect, double[]>());
        LoadEffectParameters();
        Tuning = new TuningViewModel(options.Tuning);
        Tuning.Changed += Apply;
        foreach (var gesture in options.Gestures) AddItem(gesture);
        RefreshSounds();
        RefreshMicrophones();

        _engine.StatusChanged += s => _dispatcher.BeginInvoke(() => Show(s));
        _engine.Switching = StartSound;
        _engine.HandsTracked += hands => HandsTracked?.Invoke(_engine.Options is { Enabled: true, ShowHands: true } ? hands : []);
        _engine.Recorded += gesture => _dispatcher.BeginInvoke(() => GestureRecorded(gesture));
        _engine.Error += message => Error?.Invoke(message);
        _sounds.Error += message => Error?.Invoke(message);
        _engine.Options = Options;
        PreloadSounds();
        UpdateMicrophone();
    }

    public event Action<VanishOptions>? Changed;
    public event Action<string>? Error;
    /// <summary>Кисти, которые нужно нарисовать поверх превью. Приходит на фоновом потоке.</summary>
    public event Action<IReadOnlyList<Hand>>? HandsTracked;

    public VanishEngine Engine => _engine;
    public TuningViewModel Tuning { get; }
    public ObservableCollection<GestureItemViewModel> Gestures { get; } = [];

    /// <summary>Щелчок слушает телефон: он должен передавать звук.</summary>
    public bool NeedsPhoneAudio => Enabled && GestureController.NeedsMicrophone(Mode) && Microphone == VanishOptions.PhoneMicrophone;

    public bool IsMeme => Mode == GestureMode.Meme;
    public bool IsSnap => GestureController.NeedsMicrophone(Mode);
    public bool IsSeals => Mode is GestureMode.Seals or GestureMode.SealsOneHand;
    public bool IsCustom => Mode == GestureMode.Custom;
    public bool HasTuning => IsMeme || IsSnap || IsSeals;

    public string ModeHint => Mode switch
    {
        GestureMode.Meme => "Поднимите руку и резко опустите ✌ к груди. Просто держать жест недостаточно.",
        GestureMode.Seals => "Обеими руками покажите по очереди ✌, ✊ и ✋.",
        GestureMode.SealsOneHand => "Одной рукой покажите по очереди ✌, ✊ и ✋.",
        GestureMode.Snap => "Щёлкните пальцами, подняв руку над столом. Нужны и движение пальцев, и звук: держать руку в этой позе и говорить можно.",
        GestureMode.SnapTwoHands => "Щёлкните пальцами обеих рук одновременно, подняв их над столом. Без звука не засчитывается.",
        GestureMode.Custom => "Запишите позу или движение: взмах, круг, «пока».",
        _ => "Работают только кнопка и Alt+Shift+H.",
    };

    public VanishOptions Options => new()
    {
        Enabled = Enabled, Mode = Mode, Tuning = Tuning.Tuning, Gestures = Gestures.Select(g => g.Gesture).ToList(),
        Microphone = Microphone ?? "", Effect = Effect, DurationMs = (int)Math.Round(Seconds * 1000),
        VanishSound = VanishSound ?? "", AppearSound = AppearSound ?? "",
        VanishReversed = VanishReversed, AppearReversed = AppearReversed,
        VanishOffsetMs = (int)Math.Round(VanishOffset), AppearOffsetMs = (int)Math.Round(AppearOffset),
        Volume = Volume, CallVolume = CallVolume, RememberDelayMs = (int)Math.Round(RememberSeconds * 1000), ShowHands = ShowHands,
        // Копия: движок читает настройки на другом потоке.
        EffectValues = new Dictionary<VanishEffect, double[]>(_effectValues),
    };

    public static IReadOnlyList<Choice<GestureMode>> Modes { get; } =
    [
        new(GestureMode.Meme, "✌ у груди"), new(GestureMode.Snap, "Щелчок одной рукой"), new(GestureMode.SnapTwoHands, "Щелчок двумя руками"),
        new(GestureMode.SealsOneHand, "Печати одной рукой"), new(GestureMode.Seals, "Печати двумя руками"),
        new(GestureMode.Custom, "Мои жесты"), new(GestureMode.Off, "Только кнопка и клавиши"),
    ];

    public static IReadOnlyList<Choice<VanishEffect>> Effects { get; } =
    [
        new(VanishEffect.Dust, "Рассыпание в пыль"), new(VanishEffect.Teleport, "Телепорт"), new(VanishEffect.Glitch, "Глитч"),
        new(VanishEffect.Smoke, "Дым"), new(VanishEffect.Shatter, "Осколки"), new(VanishEffect.Dissolve, "Плавное растворение"),
        new(VanishEffect.Cut, "Вспышка"), new(VanishEffect.Zoom, "Наезд камеры"),
    ];

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        switch (e.PropertyName)
        {
            case nameof(Enabled):
                if (Enabled) StateText = "Загрузка нейросетей…";
                else
                {
                    (IsReady, IsHidden, IsRecording) = (false, false, false);
                    (StateText, BackgroundText, PoseText, RecordText) = ("Выключено", "", "", "");
                    HandsTracked?.Invoke([]);
                }
                UpdateMicrophone();
                Apply();
                break;
            case nameof(Mode) or nameof(Microphone):
                UpdateMicrophone();
                Apply();
                break;
            case nameof(Effect):
                LoadEffectParameters();
                Apply();
                break;
            case nameof(VanishSound) or nameof(AppearSound) or nameof(VanishReversed) or nameof(AppearReversed):
                PreloadSounds();
                Apply();
                break;
            case nameof(ShowHands):
                HandsTracked?.Invoke([]);
                Apply();
                break;
            case nameof(Seconds) or nameof(Volume) or nameof(CallVolume) or nameof(VanishOffset) or nameof(AppearOffset) or nameof(RememberSeconds):
                Apply();
                break;
        }
    }

    private void Apply()
    {
        _engine.Options = Options;
        Changed?.Invoke(_engine.Options);
    }

    private void LoadEffectParameters()
    {
        var effect = Effect;
        var values = EffectOptions.Values(effect, _effectValues);
        EffectParameters = EffectOptions.For(effect).Select((p, i) => new EffectParameterViewModel(p, values[i], () =>
        {
            _effectValues[effect] = EffectParameters.Select(e => e.Value).ToArray();
            Apply();
        })).ToList();
    }

    [RelayCommand]
    private void ResetEffect()
    {
        _effectValues.Remove(Effect);
        LoadEffectParameters();
        Apply();
    }

    [RelayCommand]
    private void Toggle() => _engine.Toggle();

    [RelayCommand]
    private void RememberBackground() => _engine.RememberBackground();

    // ------------------------------------------------------------- свои жесты

    [RelayCommand]
    private void RecordGesture()
    {
        IsRecording = true;
        _engine.RecordGesture();
    }

    private void GestureRecorded(RecordedGesture? gesture)
    {
        IsRecording = false;
        if (gesture is null)
        {
            RecordText = "Руку не видно. Отойдите, чтобы кисть была в кадре целиком, и попробуйте ещё раз.";
            return;
        }
        RecordText = gesture.Move is null ? "Поза записана." : "Движение записано.";
        AddItem(gesture with { Name = $"Жест {Gestures.Count + 1}" });
        Apply();
    }

    private void AddItem(RecordedGesture gesture)
    {
        var item = new GestureItemViewModel(gesture, i =>
        {
            Gestures.Remove(i);
            Apply();
        });
        item.Changed += Apply;
        Gestures.Add(item);
    }

    // --------------------------------------------------------------- микрофон

    [RelayCommand]
    private void RefreshMicrophones()
    {
        var list = new List<Choice<string>> { new("", "Микрофон Windows по умолчанию"), new(VanishOptions.PhoneMicrophone, "Микрофон телефона") };
        try { list.AddRange(MicrophoneCapture.Devices().Select(d => new Choice<string>(d.Id, d.Name))); }
        catch (System.Runtime.InteropServices.COMException e) { Error?.Invoke("Микрофоны недоступны: " + e.Message); }
        var selected = Microphone ?? "";
        if (list.All(c => c.Value != selected)) list.Add(new(selected, "Микрофон не подключён"));
        Microphones = list;
        Microphone = selected;
    }

    /// <summary>Микрофон ПК открыт, только пока выбран щелчок и включено исчезновение.</summary>
    private void UpdateMicrophone()
    {
        bool needed = Enabled && IsSnap;
        _listenPhone = needed && Microphone == VanishOptions.PhoneMicrophone;
        string? wanted = needed && !_listenPhone ? Microphone ?? "" : null;
        if (wanted == _captureId) return;
        _capture?.Dispose();
        (_capture, _captureId) = (null, wanted);
        if (wanted is null) return;
        try
        {
            _capture = new MicrophoneCapture(wanted, (samples, rate) => _engine.Listen(samples.Span, rate, 0),
                e => _dispatcher.BeginInvoke(() => MicrophoneFailed(e)));
        }
        catch (Exception e) { MicrophoneFailed(e); }
    }

    private void MicrophoneFailed(Exception e)
    {
        _captureId = null;
        Error?.Invoke("Микрофон недоступен, щелчок не сработает: " + e.Message);
    }

    /// <summary>Звук телефона. Вызывается на потоке сети.</summary>
    public void HandlePhoneAudio(Packet packet)
    {
        if (packet.Type == PacketType.AudioConfig)
        {
            _phoneAudio = AudioConfig.Parse(packet.Payload);
            return;
        }
        if (!_listenPhone || _phoneAudio is not { } format) return;
        int frames = packet.Payload.Length / 2 / format.Channels;
        if (frames == 0) return;
        var mono = new float[frames];
        for (int i = 0; i < frames; i++)
            for (int c = 0; c < format.Channels; c++)
                mono[i] += BinaryPrimitives.ReadInt16LittleEndian(packet.Payload.AsSpan((i * format.Channels + c) * 2)) / 32768f / format.Channels;
        // Метка пакета — время первого сэмпла, движку нужен возраст последнего.
        double age = _engine.AgeProvider?.Invoke(packet.Timestamp) ?? 0;
        _engine.Listen(mono, format.SampleRate, Math.Max(0, age - frames * 1000.0 / format.SampleRate));
    }

    // ------------------------------------------------------------------ звуки

    [RelayCommand]
    private void PreviewVanishSound() => PlaySound(VanishSound, VanishReversed);

    [RelayCommand]
    private void PreviewAppearSound() => PlaySound(AppearSound, AppearReversed);

    [RelayCommand]
    private void BrowseVanishSound() => Browse(path => VanishSound = path);

    [RelayCommand]
    private void BrowseAppearSound() => Browse(path => AppearSound = path);

    private void Browse(Action<string> apply)
    {
        var dialog = new OpenFileDialog { Title = "Выберите звук", Filter = "Звук|*.mp3;*.wav;*.m4a;*.wma;*.flac" };
        if (dialog.ShowDialog() != true) return;
        // Файл должен появиться в списке раньше, чем его выберут, иначе ComboBox сбросит значение.
        RefreshSounds(dialog.FileName);
        apply(dialog.FileName);
    }

    private void RefreshSounds(string? added = null)
    {
        var list = new List<Choice<string>> { new("", "Без звука") };
        list.AddRange(SoundBoard.BuiltIn.Select(s => new Choice<string>(s.Id, s.Title)));
        var files = new[] { VanishSound, AppearSound, added }.Concat(SoundChoices.Select(c => c.Value));
        list.AddRange(files.Where(f => !string.IsNullOrEmpty(f) && list.All(c => c.Value != f)).Distinct()
            .Select(f => new Choice<string>(f!, Path.GetFileName(f!))));
        SoundChoices = list;
    }

    private void PreloadSounds()
    {
        _sounds.Preload(VanishSound, VanishReversed);
        _sounds.Preload(AppearSound, AppearReversed);
    }

    /// <summary>Запускает звук перехода и возвращает, через сколько миллисекунд начать эффект. Вызывается на любом потоке.</summary>
    private double StartSound(bool hiding)
    {
        var o = _engine.Options;
        var (sound, reversed, offset) = hiding ? (o.VanishSound, o.VanishReversed, o.VanishOffsetMs) : (o.AppearSound, o.AppearReversed, o.AppearOffsetMs);
        if (_sounds.Hit(sound, reversed) is not { } hit)
        {
            PlaySound(sound, reversed);
            return 0;
        }
        var plan = SoundTiming.Plan(hit, hiding, offset, o.DurationMs);
        PlaySound(sound, reversed, plan.Skip, plan.SoundDelay);
        return plan.EffectDelay;
    }

    private void PlaySound(string sound, bool reversed, double skip = 0, double delay = 0)
    {
        var o = _engine.Options;
        var outputs = new List<(string?, double)> { (null, o.Volume) };
        if (_microphoneOutput() is { } device) outputs.Add((device, o.CallVolume ?? o.Volume));
        _sounds.Play(sound, reversed, outputs, skip, delay);
    }

    private void Show(VanishStatus s)
    {
        if (!Enabled) return;
        IsReady = s.Ready;
        IsHidden = s.Hidden;
        if (!s.Ready)
        {
            StateText = "Загрузка нейросетей…";
            return;
        }
        StateText = (s.Hidden ? "Вы невидимы" : "Вы видны") + $" · {s.Device}" + (s.MatteMs > 0 ? $", {s.MatteMs:F0} мс" : "");
        BackgroundText = s.Countdown is { } seconds ? $"Выйдите из кадра: {seconds}"
            : s.Coverage > 0.995 ? "Фон запомнен полностью"
            : $"Фон запомнен на {s.Coverage:P0}. Отойдите в сторону или нажмите «Запомнить фон»";
        PoseText = s.Pose.Length == 0 ? "" : "В кадре: " + s.Pose + (s.Progress.Length > 0 ? " · " + s.Progress : "");
        if (s.RecordIn is { } wait) RecordText = wait > 0 ? $"Приготовьтесь: {wait}" : "Держите позу или двигайте рукой!";
    }

    public void Dispose()
    {
        _capture?.Dispose();
        _engine.Dispose();
    }
}
