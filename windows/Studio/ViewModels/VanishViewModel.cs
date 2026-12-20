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
    [ObservableProperty] private double _volume;

    // Только для показа: в настройки не входят.
    [ObservableProperty] private IReadOnlyList<Choice<string>> _microphones = [];
    [ObservableProperty] private IReadOnlyList<Choice<string>> _soundChoices = [];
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
        _volume = options.Volume;
        Tuning = new TuningViewModel(options.Tuning);
        Tuning.Changed += Apply;
        foreach (var gesture in options.Gestures) AddItem(gesture);
        RefreshSounds();
        RefreshMicrophones();

        _engine.StatusChanged += s => _dispatcher.BeginInvoke(() => Show(s));
        _engine.Switched += hidden => PlaySound(hidden ? _engine.Options.VanishSound : _engine.Options.AppearSound);
        _engine.Recorded += gesture => _dispatcher.BeginInvoke(() => GestureRecorded(gesture));
        _engine.Error += message => Error?.Invoke(message);
        _sounds.Error += message => Error?.Invoke(message);
        _engine.Options = Options;
        UpdateMicrophone();
    }

    public event Action<VanishOptions>? Changed;
    public event Action<string>? Error;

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
        VanishSound = VanishSound ?? "", AppearSound = AppearSound ?? "", Volume = Volume,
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
        new(VanishEffect.Cut, "Вспышка"),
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
                }
                UpdateMicrophone();
                Apply();
                break;
            case nameof(Mode) or nameof(Microphone):
                UpdateMicrophone();
                Apply();
                break;
            case nameof(Effect) or nameof(Seconds) or nameof(VanishSound) or nameof(AppearSound) or nameof(Volume):
                Apply();
                break;
        }
    }

    private void Apply()
    {
        _engine.Options = Options;
        Changed?.Invoke(_engine.Options);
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
    private void PreviewVanishSound() => PlaySound(VanishSound);

    [RelayCommand]
    private void PreviewAppearSound() => PlaySound(AppearSound);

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

    private void PlaySound(string sound)
    {
        var devices = new List<string?> { null };
        if (_microphoneOutput() is { } device) devices.Add(device);
        _sounds.Play(sound, _engine.Options.Volume, devices);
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
