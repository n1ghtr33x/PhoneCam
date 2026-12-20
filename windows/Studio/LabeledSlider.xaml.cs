using System.Globalization;
using System.Windows;

namespace PhoneCam.Studio;

/// <summary>Ползунок с подписью и текущим значением.</summary>
public partial class LabeledSlider
{
    public static readonly DependencyProperty LabelProperty = Register(nameof(Label), "");
    public static readonly DependencyProperty FormatProperty = Register(nameof(Format), "{0:F1}", (s, _) => s.UpdateText());
    public static readonly DependencyProperty MinimumProperty = Register(nameof(Minimum), 0.0);
    public static readonly DependencyProperty MaximumProperty = Register(nameof(Maximum), 1.0);
    public static readonly DependencyProperty StepProperty = Register(nameof(Step), 0.1);
    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(nameof(Value), typeof(double),
        typeof(LabeledSlider), new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault,
            (d, _) => ((LabeledSlider)d).UpdateText()));

    public LabeledSlider()
    {
        InitializeComponent();
        UpdateText();
    }

    public string Label { get => (string)GetValue(LabelProperty); set => SetValue(LabelProperty, value); }
    public string Format { get => (string)GetValue(FormatProperty); set => SetValue(FormatProperty, value); }
    public double Minimum { get => (double)GetValue(MinimumProperty); set => SetValue(MinimumProperty, value); }
    public double Maximum { get => (double)GetValue(MaximumProperty); set => SetValue(MaximumProperty, value); }
    public double Step { get => (double)GetValue(StepProperty); set => SetValue(StepProperty, value); }
    public double Value { get => (double)GetValue(ValueProperty); set => SetValue(ValueProperty, value); }

    private void UpdateText() => ValueText.Text = string.Format(CultureInfo.GetCultureInfo("ru-RU"), Format, Value);

    private static DependencyProperty Register<T>(string name, T value, Action<LabeledSlider, T>? changed = null) =>
        DependencyProperty.Register(name, typeof(T), typeof(LabeledSlider),
            new PropertyMetadata(value, (d, e) => changed?.Invoke((LabeledSlider)d, (T)e.NewValue)));
}
