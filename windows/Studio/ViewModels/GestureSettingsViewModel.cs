using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PhoneCam.Core.Vanish;

namespace PhoneCam.Studio.ViewModels;

/// <summary>Пороги распознавания. Значения по умолчанию — в GestureTuning.</summary>
public sealed partial class TuningViewModel : ObservableObject
{
    private bool _loading;

    [ObservableProperty] private double _memeHold;
    [ObservableProperty] private double _memeArrive;
    [ObservableProperty] private double _memeCooldown;
    [ObservableProperty] private double _chestLine;
    [ObservableProperty] private double _snapSensitivity;
    [ObservableProperty] private double _snapTouch;
    [ObservableProperty] private double _snapLift;
    [ObservableProperty] private double _snapMove;
    [ObservableProperty] private double _snapWindow;
    [ObservableProperty] private double _snapRelease;

    public TuningViewModel(GestureTuning tuning) => Load(tuning);

    public event Action? Changed;

    public GestureTuning Tuning => new()
    {
        MemeHoldMs = MemeHold, MemeArrive = MemeArrive, MemeCooldownMs = MemeCooldown, ChestLine = ChestLine,
        SnapSensitivity = SnapSensitivity, SnapTouch = SnapTouch, SnapLift = SnapLift, SnapMove = SnapMove, SnapWindowMs = SnapWindow,
        SnapReleaseMs = SnapRelease,
    };

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (!_loading) Changed?.Invoke();
    }

    [RelayCommand]
    private void Reset()
    {
        Load(new GestureTuning());
        Changed?.Invoke();
    }

    private void Load(GestureTuning t)
    {
        _loading = true;
        (MemeHold, MemeArrive, MemeCooldown, ChestLine) = (t.MemeHoldMs, t.MemeArrive, t.MemeCooldownMs, t.ChestLine);
        (SnapSensitivity, SnapTouch, SnapLift, SnapMove) = (t.SnapSensitivity, t.SnapTouch, t.SnapLift, t.SnapMove);
        (SnapWindow, SnapRelease) = (t.SnapWindowMs, t.SnapReleaseMs);
        _loading = false;
    }
}

/// <summary>Один записанный жест в списке.</summary>
public sealed partial class GestureItemViewModel : ObservableObject
{
    private readonly RecordedGesture _source;

    [ObservableProperty] private string _name;
    [ObservableProperty] private GestureAction _action;
    [ObservableProperty] private double _strictness;
    [ObservableProperty] private double _motionAccuracy;
    [ObservableProperty] private double _hold;
    /// <summary>Допустимый наклон кисти в каждую сторону, градусы.</summary>
    [ObservableProperty] private double _tilt;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ZoneFormat))] private double _zone;

    /// <summary>Сходство с тем, что сейчас в кадре. Только для показа.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsMatched))] private double _match;

    public GestureItemViewModel(RecordedGesture source, Action<GestureItemViewModel, bool> record, Action<GestureItemViewModel> remove)
    {
        _source = source;
        _name = source.Name;
        _action = source.Action;
        _strictness = (0.7 - source.Tolerance) / 0.5;
        _motionAccuracy = (0.6 - source.MoveTolerance) / 0.5;
        _hold = source.HoldMs;
        (_tilt, _zone) = (source.Turn / 2, Math.Min(source.Zone, RecordedGesture.AnyZone));
        RecordMoreCommand = new RelayCommand(() => record(this, false));
        RecordAgainCommand = new RelayCommand(() => record(this, true));
        RemoveCommand = new RelayCommand(() => remove(this));
    }

    public event Action? Changed;

    public IRelayCommand RecordMoreCommand { get; }
    public IRelayCommand RecordAgainCommand { get; }
    public IRelayCommand RemoveCommand { get; }

    public static IReadOnlyList<Choice<GestureAction>> Actions { get; } =
    [
        new(GestureAction.Both, "Исчезнуть и появиться"), new(GestureAction.Vanish, "Только исчезнуть"),
        new(GestureAction.Appear, "Только появиться"),
    ];

    public string Id => _source.Id;
    public bool IsMatched => Match >= 0.5;
    public bool HasMotion => _source.Move is not null;
    /// <summary>Место у лица известно, только если при записи лицо было в кадре.</summary>
    public bool HasZone => _source.Move?.From is not null || _source.Takes.Any(t => t.Move?.From is not null);
    public string ZoneFormat => Zone >= RecordedGesture.AnyZone ? "где угодно" : "до {0:F1} лица";
    public string Kind => (_source.Hands == 2 ? "Две руки" : "Одна рука") + (HasMotion ? ", движение" : ", поза")
        + $", повторов: {Math.Max(1, _source.Takes.Length)}" + (HasMotion && _source.Takes.Length == 0 ? ". Скорость не учитывается, пока не дозапишете жест" : "");

    public RecordedGesture Gesture => _source with
    {
        Name = Name, Action = Action, Tolerance = 0.7 - Strictness * 0.5, MoveTolerance = 0.6 - MotionAccuracy * 0.5, HoldMs = Hold,
        Turn = Tilt * 2, Zone = Zone,
    };

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.PropertyName is not (nameof(Match) or nameof(IsMatched) or nameof(ZoneFormat))) Changed?.Invoke();
    }
}
