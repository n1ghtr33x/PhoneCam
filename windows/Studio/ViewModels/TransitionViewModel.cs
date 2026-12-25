using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PhoneCam.Core.Audio;
using PhoneCam.Core.Vanish;

namespace PhoneCam.Studio.ViewModels;

/// <summary>Анимация и звук в одну сторону: исчезновение или появление.</summary>
public sealed partial class TransitionViewModel : ObservableObject
{
    private readonly bool _hiding;
    private readonly Dictionary<VanishEffect, double[]> _values;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(Summary))] private VanishEffect _effect;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Start), nameof(DurationMs), nameof(SkippedMs), nameof(StartText))] private double _seconds;
    [ObservableProperty] private IReadOnlyList<EffectParameterViewModel> _parameters = [];
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsOwnSound), nameof(Summary))] private string? _sound;
    [ObservableProperty] private bool _reversed;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(SkippedMs), nameof(StartText))] private bool _fullSound;
    /// <summary>Сдвиг от самого громкого места звука, мс; см. Transition.Offset.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Start), nameof(SkippedMs), nameof(StartText))] private double _offset;
    /// <summary>null — звука нет или он ещё читается.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasShape), nameof(Start), nameof(SkippedMs), nameof(StartText))] private SoundShape? _shape;

    public TransitionViewModel(VanishViewModel owner, bool hiding, Transition saved)
    {
        Owner = owner;
        _hiding = hiding;
        (_effect, _seconds, _sound, _reversed) = (saved.Effect, saved.DurationMs / 1000.0, saved.Sound, saved.Reversed);
        (_offset, _fullSound) = (saved.Offset, saved.FullSound);
        _values = new(saved.Values);
        LoadParameters();
    }

    public event Action? Changed;

    public VanishViewModel Owner { get; }

    public Transition Transition => new(Effect, (int)Math.Round(DurationMs), new Dictionary<VanishEffect, double[]>(_values), Sound ?? "", Reversed,
        (int)Math.Round(Offset), FullSound);

    /// <summary>У исчезновения и появления свои звуки, поэтому звук виден и в свёрнутом разделе.</summary>
    public string Summary => VanishViewModel.Effects.First(e => e.Value == Effect).Title
        + (string.IsNullOrEmpty(Sound) ? ", без звука" : $", звук «{Owner.SoundChoices.FirstOrDefault(c => c.Value == Sound)?.Title}»");
    public double DurationMs => Seconds * 1000;
    public bool HasShape => Shape is not null;
    public bool IsOwnSound => VanishViewModel.IsOwnSound(Sound);

    /// <summary>Где в звуке начинается анимация, мс; меньше нуля — раньше звука.</summary>
    public double Start
    {
        get => SoundTiming.Start(Shape?.HitMs ?? 0, _hiding, Offset, DurationMs);
        set => Offset += value - Start;
    }

    private SoundPlan Plan => SoundTiming.Plan(Shape?.HitMs ?? 0, _hiding, Offset, DurationMs, FullSound);

    /// <summary>Сколько пропускается от начала звука.</summary>
    public double SkippedMs => Plan.Skip;

    public string StartText
    {
        get
        {
            var place = Start >= 0 ? $"Анимация начинается на {Start / 1000:F2} с звука" : $"Анимация начинается за {-Start / 1000:F2} с до звука";
            return $"{place}, через {Plan.EffectDelay / 1000:F2} с после жеста.";
        }
    }

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        switch (e.PropertyName)
        {
            case nameof(Effect):
                LoadParameters();
                Changed?.Invoke();
                Replay();
                break;
            case nameof(Sound) or nameof(Reversed):
                LoadShape();
                Changed?.Invoke();
                break;
            case nameof(Seconds) or nameof(Offset) or nameof(FullSound):
                Changed?.Invoke();
                break;
        }
    }

    private void LoadParameters()
    {
        var effect = Effect;
        var values = EffectOptions.Values(effect, _values);
        Parameters = EffectOptions.For(effect).Select((p, i) => new EffectParameterViewModel(p, values[i], () =>
        {
            _values[effect] = Parameters.Select(e => e.Value).ToArray();
            Changed?.Invoke();
        })).ToList();
    }

    /// <summary>Читает звук заранее: и для показа, и чтобы анимация его не ждала.</summary>
    public async void LoadShape()
    {
        var (sound, reversed) = (Sound, Reversed);
        var shape = string.IsNullOrEmpty(sound) ? null : await Owner.ReadSound(sound, reversed);
        if (sound == Sound && reversed == Reversed) Shape = shape;
    }

    [RelayCommand]
    private void ResetEffect()
    {
        _values.Remove(Effect);
        LoadParameters();
        Changed?.Invoke();
    }

    /// <summary>Ставит анимацию к самому громкому месту звука.</summary>
    [RelayCommand]
    private void ResetStart() => Offset = 0;

    /// <summary>Показывает переход на видео, а если показать нельзя — играет один звук.</summary>
    [RelayCommand]
    private void Play()
    {
        if (!Replay()) Owner.PlaySound(Transition);
    }

    /// <summary>Повтор после изменения настройки. false — исчезновение выключено или человек скрыт.</summary>
    public bool Replay() => Owner.Demo(_hiding);

    [RelayCommand]
    private Task BrowseSound() => Owner.BrowseSound(this);

    [RelayCommand]
    private void DeleteSound() => Owner.DeleteSound(Sound!);
}
