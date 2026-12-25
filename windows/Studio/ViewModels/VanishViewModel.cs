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
    private Task? _demo;

    [ObservableProperty] private bool _enabled;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ModeTitle), nameof(ModeHint), nameof(IsMeme), nameof(IsSnap), nameof(IsCustom), nameof(HasTuning))]
    private GestureMode _mode;
    [ObservableProperty] private string _microphone;
    [ObservableProperty] private double _volume;
    [ObservableProperty] private double _callVolume;
    [ObservableProperty] private double _rememberSeconds;
    [ObservableProperty] private bool _showHands;

    // Только для показа: в настройки не входят.
    [ObservableProperty] private IReadOnlyList<Choice<string>> _microphones = [];
    [ObservableProperty] private bool _isReady;
    [ObservableProperty] private bool _isHidden;
    [ObservableProperty] private bool _isRecording;
    /// <summary>Жест, который дозаписывают или записывают заново; null — записывается новый.</summary>
    private GestureItemViewModel? _recordingItem;
    private bool _recordingAgain;
    [ObservableProperty] private string _stateText = "Выключено";
    [ObservableProperty] private string _stateDetails = "";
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
        _volume = options.Volume;
        _callVolume = options.CallVolume ?? options.Volume;
        _rememberSeconds = options.RememberDelayMs / 1000.0;
        _showHands = options.ShowHands;
        Tuning = new TuningViewModel(options.Tuning);
        Tuning.Changed += Apply;
        foreach (var gesture in options.Gestures) Gestures.Add(CreateItem(gesture));
        Vanishing = new TransitionViewModel(this, true, options.For(true));
        Appearing = new TransitionViewModel(this, false, options.For(false));
        foreach (var transition in new[] { Vanishing, Appearing })
        {
            transition.Changed += Apply;
            AddSound(transition.Sound);
        }
        RefreshMicrophones();

        _engine.StatusChanged += s => _dispatcher.BeginInvoke(() => Show(s));
        _engine.Switching = StartSound;
        _engine.HandsTracked += (hands, paths) =>
        {
            bool show = _engine.Options is { Enabled: true, ShowHands: true };
            HandsTracked?.Invoke(show ? hands : [], show ? paths : []);
        };
        _engine.Recorded += (takes, problem) => _dispatcher.BeginInvoke(() => GestureRecorded(takes, problem));
        _engine.Error += message => Error?.Invoke(message);
        _sounds.Error += message => Error?.Invoke(message);
        _engine.Options = Options;
        Vanishing.LoadShape();
        Appearing.LoadShape();
        UpdateMicrophone();
    }

    public event Action<VanishOptions>? Changed;
    public event Action<string>? Error;
    /// <summary>Кисти и пути жестов, которые нужно нарисовать поверх превью. Приходит на фоновом потоке.</summary>
    public event Action<IReadOnlyList<Hand>, IReadOnlyList<GesturePath>>? HandsTracked;

    public VanishEngine Engine => _engine;
    public TuningViewModel Tuning { get; }
    public TransitionViewModel Vanishing { get; }
    public TransitionViewModel Appearing { get; }
    public ObservableCollection<Choice<string>> SoundChoices { get; } = ListSounds();
    public ObservableCollection<GestureItemViewModel> Gestures { get; } = [];

    /// <summary>Щелчок слушает телефон: он должен передавать звук.</summary>
    public bool NeedsPhoneAudio => Enabled && GestureController.NeedsMicrophone(Mode) && Microphone == VanishOptions.PhoneMicrophone;

    public bool IsMeme => Mode == GestureMode.Meme;
    public bool IsSnap => GestureController.NeedsMicrophone(Mode);
    public bool IsCustom => Mode == GestureMode.Custom;
    public bool HasTuning => IsMeme || IsSnap;

    public string ModeTitle => Modes.First(m => m.Value == Mode).Title;

    public string ModeHint => Mode switch
    {
        GestureMode.Snap => "Щёлкните пальцами, подняв руку над столом. Нужны и движение пальцев, и звук: держать руку в этой позе и говорить можно.",
        GestureMode.SnapTwoHands => "Щёлкните пальцами обеих рук одновременно, подняв их над столом. Без звука не засчитывается.",
        GestureMode.Meme => "Поднимите руку и резко опустите ✌ к груди. Просто держать жест недостаточно.",
        GestureMode.Custom => "Запишите позу или движение: взмах, круг, «пока».",
        _ => "Работают только кнопка и Alt+Shift+H.",
    };

    public VanishOptions Options => MakeOptions(Vanishing.Transition, Appearing.Transition);

    private VanishOptions MakeOptions(Transition vanish, Transition appear) => new()
    {
        Enabled = Enabled, Mode = Mode, Tuning = Tuning.Tuning, Gestures = Gestures.Select(g => g.Gesture).ToList(),
        Microphone = Microphone ?? "",
        Effect = vanish.Effect, DurationMs = vanish.DurationMs, EffectValues = vanish.Values,
        VanishSound = vanish.Sound, VanishReversed = vanish.Reversed, VanishOffsetMs = vanish.Offset, VanishFullSound = vanish.FullSound,
        AppearEffect = appear.Effect, AppearDurationMs = appear.DurationMs, AppearEffectValues = appear.Values,
        AppearSound = appear.Sound, AppearReversed = appear.Reversed, AppearOffsetMs = appear.Offset, AppearFullSound = appear.FullSound,
        Volume = Volume, CallVolume = CallVolume, RememberDelayMs = (int)Math.Round(RememberSeconds * 1000), ShowHands = ShowHands,
    };

    public static IReadOnlyList<Choice<GestureMode>> Modes { get; } =
    [
        new(GestureMode.Snap, "Щелчок одной рукой"), new(GestureMode.SnapTwoHands, "Щелчок двумя руками"),
        new(GestureMode.Meme, "✌ у груди"), new(GestureMode.Custom, "Мои жесты"), new(GestureMode.Off, "Только кнопка и клавиши"),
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
                    _engine.CancelRecording();
                    (IsReady, IsHidden, IsRecording) = (false, false, false);
                    (StateText, BackgroundText, PoseText, RecordText) = ("Выключено", "", "", "");
                    HandsTracked?.Invoke([], []);
                }
                UpdateMicrophone();
                Apply();
                break;
            case nameof(Mode) or nameof(Microphone):
                UpdateMicrophone();
                Apply();
                break;
            case nameof(ShowHands):
                HandsTracked?.Invoke([], []);
                Apply();
                break;
            case nameof(Volume) or nameof(CallVolume) or nameof(RememberSeconds):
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

    /// <summary>Начинает запись нового жеста, а во время записи останавливает её.</summary>
    [RelayCommand]
    private void RecordGesture()
    {
        if (IsRecording)
        {
            _engine.CancelRecording();
            (IsRecording, RecordText) = (false, "Запись остановлена, ничего не сохранено.");
        }
        else Record(null, false);
    }

    private void Record(GestureItemViewModel? item, bool again)
    {
        if (IsRecording || !IsReady) return;
        (_recordingItem, _recordingAgain) = (item, again);
        IsRecording = true;
        _engine.RecordGesture(again ? null : item?.Gesture);
    }

    private void GestureRecorded(IReadOnlyList<GestureTake>? takes, string problem)
    {
        if (!IsRecording) return; // остановили в последний момент
        IsRecording = false;
        if (takes is null)
        {
            RecordText = $"Не получилось: {char.ToLower(problem[0])}{problem[1..]} Начните запись заново.";
            return;
        }
        if (_recordingItem is { } item)
        {
            int index = Gestures.IndexOf(item);
            RecordText = "";
            if (index < 0) return; // жест удалили во время записи
            RecordText = _recordingAgain ? $"Жест «{item.Name}» записан заново." : $"Повторы добавлены к жесту «{item.Name}».";
            // Название, действие и настройки остаются; старые повторы уходят, только если жест записан заново.
            var gesture = _recordingAgain ? item.Gesture with { Takes = [], Shapes = [], Move = null } : item.Gesture;
            Gestures[index] = CreateItem(gesture.WithTakes(takes));
        }
        else
        {
            RecordText = takes[0].Move is null ? "Поза записана." : "Движение записано.";
            Gestures.Add(CreateItem(new RecordedGesture { Name = $"Жест {Gestures.Count + 1}" }.WithTakes(takes)));
        }
        Apply();
    }

    private GestureItemViewModel CreateItem(RecordedGesture gesture)
    {
        var item = new GestureItemViewModel(gesture, Record, i =>
        {
            Gestures.Remove(i);
            Apply();
        });
        item.Changed += Apply;
        return item;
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

    /// <summary>Микрофон ПК открыт, только пока включено исчезновение и выбран щелчок.</summary>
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

    /// <summary>Свои звуки копируются сюда, чтобы не пропасть вместе с исходным файлом.</summary>
    private static string SoundFolder => Path.Combine(AppSettings.Directory, "sounds");

    public static bool IsOwnSound(string? sound) => !string.IsNullOrEmpty(sound) && Path.GetDirectoryName(sound) == SoundFolder;

    private static ObservableCollection<Choice<string>> ListSounds()
    {
        var own = Directory.Exists(SoundFolder) ? Directory.GetFiles(SoundFolder).Order() : Enumerable.Empty<string>();
        return new(SoundBoard.BuiltIn.Select(s => new Choice<string>(s.Id, s.Title)).Prepend(new("", "Без звука"))
            .Concat(own.Select(f => new Choice<string>(f, Path.GetFileNameWithoutExtension(f)))));
    }

    /// <summary>Звук должен появиться в списке раньше, чем его выберут, иначе ComboBox сбросит значение.</summary>
    private void AddSound(string? sound)
    {
        if (!string.IsNullOrEmpty(sound) && SoundChoices.All(c => c.Value != sound)) SoundChoices.Add(new(sound, Path.GetFileNameWithoutExtension(sound)));
    }

    public async Task<SoundShape?> ReadSound(string sound, bool reversed)
    {
        try { return await _sounds.ShapeAsync(sound, reversed); }
        catch (Exception e)
        {
            Error?.Invoke($"Не удалось прочитать звук «{Path.GetFileName(sound)}»: {e.Message}");
            return null;
        }
    }

    public async Task BrowseSound(TransitionViewModel target)
    {
        var dialog = new OpenFileDialog { Title = "Выберите звук, до 10 секунд", Filter = "Звук|*.mp3;*.wav;*.m4a;*.wma;*.flac" };
        if (dialog.ShowDialog() != true || await ReadSound(dialog.FileName, false) is null) return;
        try
        {
            var sound = ImportSound(dialog.FileName);
            AddSound(sound);
            target.Sound = sound;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Error?.Invoke("Не удалось сохранить звук: " + e.Message); }
    }

    private static string ImportSound(string path)
    {
        Directory.CreateDirectory(SoundFolder);
        var content = File.ReadAllBytes(path);
        var (name, extension) = (Path.GetFileNameWithoutExtension(path), Path.GetExtension(path));
        var target = Path.Combine(SoundFolder, name + extension);
        for (int i = 2; File.Exists(target); i++)
        {
            if (File.ReadAllBytes(target).AsSpan().SequenceEqual(content)) return target;
            target = Path.Combine(SoundFolder, $"{name} ({i}){extension}");
        }
        File.WriteAllBytes(target, content);
        return target;
    }

    /// <summary>Убирает свой звук в корзину.</summary>
    public void DeleteSound(string sound)
    {
        try
        {
            Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(sound, Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
                Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
        }
        catch (FileNotFoundException) { }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            Error?.Invoke("Не удалось удалить звук: " + e.Message);
            return;
        }
        foreach (var transition in new[] { Vanishing, Appearing })
            if (transition.Sound == sound) transition.Sound = "";
        SoundChoices.Remove(SoundChoices.First(c => c.Value == sound));
        _sounds.Forget(sound);
    }

    /// <summary>Проигрывает один переход на видео. false — сейчас это невозможно.</summary>
    public bool Demo(bool hiding)
    {
        if (_demo is { IsCompleted: false }) return true;
        if (!Enabled || !IsReady || _engine.Hidden) return false;
        _demo = _engine.DemoAsync(hiding);
        return true;
    }

    /// <summary>Запускает звук перехода и возвращает, через сколько миллисекунд начать эффект. Вызывается на любом потоке.</summary>
    private double StartSound(bool hiding)
    {
        var t = _engine.Options.For(hiding);
        if (_sounds.Hit(t.Sound, t.Reversed) is not { } hit)
        {
            PlaySound(t);
            return 0;
        }
        var plan = SoundTiming.Plan(hit, hiding, t.Offset, t.DurationMs, t.FullSound);
        PlaySound(t, plan.Skip, plan.SoundDelay);
        return plan.EffectDelay;
    }

    public void PlaySound(Transition t, double skip = 0, double delay = 0)
    {
        var o = _engine.Options;
        var outputs = new List<(string?, double)> { (null, o.Volume) };
        if (_microphoneOutput() is { } device) outputs.Add((device, o.CallVolume ?? o.Volume));
        _sounds.Play(t.Sound, t.Reversed, outputs, skip, delay);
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
        StateText = s.Hidden ? "Вы невидимы" : "Вы видны";
        StateDetails = $"Считает {s.Device}" + (s.MatteMs > 0 ? $", {s.MatteMs:F0} мс на кадр" : "");
        BackgroundText = s.Countdown is { } seconds ? $"Выйдите из кадра: {seconds}"
            : s.Coverage > 0.995 ? "Фон запомнен полностью"
            : $"Фон запомнен на {s.Coverage:P0}. Отойдите в сторону или нажмите «Запомнить фон»";
        PoseText = s.Pose.Length == 0 ? "" : "В кадре: " + s.Pose + (s.Progress.Length > 0 ? " · " + s.Progress : "");
        if (IsRecording && s.Record is { } text) RecordText = text;
        foreach (var gesture in Gestures) gesture.Match = IsRecording ? 0 : s.Matches.GetValueOrDefault(gesture.Id);
    }

    public void Dispose()
    {
        _capture?.Dispose();
        _engine.Dispose();
    }
}
