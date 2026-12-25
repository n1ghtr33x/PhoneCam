using CommunityToolkit.Mvvm.ComponentModel;
using PhoneCam.Core.Vanish;

namespace PhoneCam.Studio.ViewModels;

/// <summary>Один ползунок в настройках выбранного эффекта.</summary>
public sealed partial class EffectParameterViewModel(EffectParameter parameter, double value, Action changed) : ObservableObject
{
    [ObservableProperty] private double _value = value;

    public EffectParameter Parameter => parameter;

    partial void OnValueChanged(double value) => changed();
}
