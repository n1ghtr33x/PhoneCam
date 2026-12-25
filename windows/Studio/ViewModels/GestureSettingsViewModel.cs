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

    public GestureItemViewModel(RecordedGesture source, Action<GestureItemViewModel> record, Action<GestureItemViewModel> remove)
    {
        _source = source;
        _name = source.Name;
        _action = source.Action;
        _strictness = (0.7 - source.Tolerance) / 0.5;
        _motionAccuracy = (0.6 - source.MoveTolerance) / 0.5;
        _hold = source.HoldMs;
        RecordMoreCommand = new RelayCommand(() => record(this));
        RemoveCommand = new RelayCommand(() => remove(this));
    }

    public event Action? Changed;

    public IRelayCommand RecordMoreCommand { get; }
    public IRelayCommand RemoveCommand { get; }

    public static IReadOnlyList<Choice<GestureAction>> Actions { get; } =
    [
        new(GestureAction.Both, "Исчезнуть и появиться"), new(GestureAction.Vanish, "Только исчезнуть"),
        new(GestureAction.Appear, "Только появиться"),
    ];

    public bool HasMotion => _source.Move is not null;
    public string Kind => (_source.Hands == 2 ? "Две руки" : "Одна рука") + (HasMotion ? ", движение" : ", поза")
        + $", повторов: {Math.Max(1, _source.Takes.Length)}" + (HasMotion && _source.Takes.Length == 0 ? ". Скорость не учитывается, пока не дозапишете жест" : "");

    public RecordedGesture Gesture => _source with
    {
        Name = Name, Action = Action, Tolerance = 0.7 - Strictness * 0.5, MoveTolerance = 0.6 - MotionAccuracy * 0.5, HoldMs = Hold,
    };

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        Changed?.Invoke();
    }
}
