using System.ComponentModel;
using System.IO;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using PhoneCam.Core.Audio;
using PhoneCam.Core.Vanish;

namespace PhoneCam.Studio.ViewModels;

/// <summary>Исчезновение по жесту.</summary>
public sealed partial class VanishViewModel : ObservableObject, IDisposable
{
    private readonly Dispatcher _dispatcher;
    private readonly VanishEngine _engine = new();
    private readonly SoundBoard _sounds = new();
    private readonly Func<string?> _microphoneOutput;

    [ObservableProperty] private bool _enabled;
    [ObservableProperty] private Gesture _gesture;
    [ObservableProperty] private VanishEffect _effect;
    [ObservableProperty] private double _seconds;
    [ObservableProperty] private string _vanishSound;
    [ObservableProperty] private string _appearSound;
    [ObservableProperty] private double _volume;

    // Только для показа: в настройки не входят.
    [ObservableProperty] private IReadOnlyList<Choice<string>> _soundChoices = [];
    [ObservableProperty] private bool _isReady;
    [ObservableProperty] private bool _isHidden;
    [ObservableProperty] private string _stateText = "Выключено";
    [ObservableProperty] private string _backgroundText = "";
    [ObservableProperty] private string _poseText = "";

    /// <param name="microphoneOutput">Устройство, куда идёт микрофон телефона: туда же уходят звуки.</param>
    public VanishViewModel(VanishOptions options, Dispatcher dispatcher, Func<string?> microphoneOutput)
    {
        _dispatcher = dispatcher;
        _microphoneOutput = microphoneOutput;
        _enabled = options.Enabled;
        _gesture = options.Gesture;
        _effect = options.Effect;
        _seconds = options.DurationMs / 1000.0;
        _vanishSound = options.VanishSound;
        _appearSound = options.AppearSound;
        _volume = options.Volume;
        RefreshSounds();

        _engine.StatusChanged += s => _dispatcher.BeginInvoke(() => Show(s));
        _engine.Switched += hidden => PlaySound(hidden ? Options.VanishSound : Options.AppearSound);
        _engine.Error += message => Error?.Invoke(message);
        _sounds.Error += message => Error?.Invoke(message);
        _engine.Options = Options;
    }

    public event Action<VanishOptions>? Changed;
    public event Action<string>? Error;

    public VanishEngine Engine => _engine;

    public VanishOptions Options => new()
    {
        Enabled = Enabled, Gesture = Gesture, Effect = Effect, DurationMs = (int)Math.Round(Seconds * 1000),
        VanishSound = VanishSound ?? "", AppearSound = AppearSound ?? "", Volume = Volume,
    };

    public static IReadOnlyList<Choice<Gesture>> Gestures { get; } =
    [
        new(Gesture.Victory, "✌ Два пальца"), new(Gesture.Palm, "✋ Раскрытая ладонь"), new(Gesture.Fist, "✊ Кулак"),
        new(Gesture.Snap, "Щелчок пальцами"), new(Gesture.None, "Только кнопка и клавиши"),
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
            case nameof(Enabled) or nameof(Gesture) or nameof(Effect) or nameof(Seconds) or nameof(VanishSound) or nameof(AppearSound) or nameof(Volume):
                _engine.Options = Options;
                if (!Enabled)
                {
                    (IsReady, IsHidden) = (false, false);
                    (StateText, BackgroundText, PoseText) = ("Выключено", "", "");
                }
                else if (e.PropertyName == nameof(Enabled)) StateText = "Загрузка нейросетей…";
                Changed?.Invoke(Options);
                break;
        }
    }

    [RelayCommand]
    private void Toggle() => _engine.Toggle();

    [RelayCommand]
    private void RememberBackground() => _engine.RememberBackground();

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
        _sounds.Play(sound, Options.Volume, devices);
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
        PoseText = "Жест в кадре: " + s.Pose switch
        {
            Gesture.Victory => "два пальца", Gesture.Palm => "ладонь", Gesture.Fist => "кулак", Gesture.Snap => "щелчок", _ => "нет",
        };
    }

    public void Dispose() => _engine.Dispose();
}
