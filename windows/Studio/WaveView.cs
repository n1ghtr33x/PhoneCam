using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Input;
using System.Windows.Media;
using PhoneCam.Core.Audio;

namespace PhoneCam.Studio;

/// <summary>Волна звука с меткой начала анимации. Метку двигают мышкой или стрелками. Время в миллисекундах от начала звука.</summary>
public sealed class WaveView : FrameworkElement
{
    private const double KeyStep = 10, BarWidth = 3;
    private static readonly Brush Sound = Fill("#8B6DFF"), Skipped = Fill("#66808080"), Area = Fill("#30FFD166"), Marker = Fill("#FFD166"),
        Back = Fill("#18808080");
    private static readonly Pen MarkerPen = Freeze(new Pen(Marker, 2));

    public static readonly DependencyProperty ShapeProperty = Register<SoundShape?>(nameof(Shape), null);
    public static readonly DependencyProperty DurationProperty = Register(nameof(Duration), 1000.0);
    public static readonly DependencyProperty SkippedMsProperty = Register(nameof(SkippedMs), 0.0);
    public static readonly DependencyProperty StartProperty = DependencyProperty.Register(nameof(Start), typeof(double), typeof(WaveView),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender | FrameworkPropertyMetadataOptions.BindsTwoWayByDefault));

    /// <summary>Видимый отрезок времени. Пока метку тянут, он не меняется, иначе она убегала бы из-под мыши.</summary>
    private double _from, _to = 1;

    public WaveView()
    {
        Focusable = true;
        Cursor = Cursors.SizeWE;
    }

    public SoundShape? Shape { get => (SoundShape?)GetValue(ShapeProperty); set => SetValue(ShapeProperty, value); }
    /// <summary>Длина анимации.</summary>
    public double Duration { get => (double)GetValue(DurationProperty); set => SetValue(DurationProperty, value); }
    /// <summary>Начало звука, которое не будет сыграно.</summary>
    public double SkippedMs { get => (double)GetValue(SkippedMsProperty); set => SetValue(SkippedMsProperty, value); }
    public double Start { get => (double)GetValue(StartProperty); set => SetValue(StartProperty, value); }

    private double Minimum => -Duration;
    private double Maximum => Shape?.LengthMs ?? 0;

    private void MoveTo(double start) => SetCurrentValue(StartProperty, Math.Round(Math.Clamp(start, Minimum, Maximum) / KeyStep) * KeyStep);

    protected override void OnRender(DrawingContext context)
    {
        double width = ActualWidth, height = ActualHeight;
        context.DrawRoundedRectangle(Back, null, new Rect(0, 0, width, height), 4, 4);
        if (Shape is not { } shape || width < 1) return;
        if (!IsMouseCaptured)
        {
            (_from, _to) = (Math.Min(0, Start), Math.Max(shape.LengthMs, Start + Duration));
            double margin = (_to - _from) * 0.04;
            (_from, _to) = (_from - margin, _to + margin);
        }
        double X(double ms) => Math.Clamp((ms - _from) / (_to - _from) * width, 0, width);

        context.DrawRectangle(Area, null, new Rect(new Point(X(Start), 0), new Point(X(Start + Duration), height)));
        float loudest = Math.Max(shape.Peaks.Max(), 0.001f);
        for (double x = X(0); x < X(shape.LengthMs); x += BarWidth)
        {
            double ms = _from + x / width * (_to - _from);
            int index = Math.Clamp((int)(ms / shape.LengthMs * shape.Peaks.Length), 0, shape.Peaks.Length - 1);
            double bar = Math.Max(1, shape.Peaks[index] / loudest * (height - 12));
            context.DrawRectangle(ms < SkippedMs ? Skipped : Sound, null, new Rect(x, (height - bar) / 2, BarWidth - 1, bar));
        }
        double at = X(Start);
        context.DrawLine(MarkerPen, new Point(at, 0), new Point(at, height));
        context.DrawEllipse(Marker, null, new Point(at, 5), 5, 5);
        if (IsKeyboardFocused) context.DrawRoundedRectangle(null, MarkerPen, new Rect(1, 1, width - 2, height - 2), 4, 4);
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        Focus();
        CaptureMouse();
        Follow(e);
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (IsMouseCaptured) Follow(e);
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e) => ReleaseMouseCapture();

    protected override void OnLostMouseCapture(MouseEventArgs e) => InvalidateVisual();

    private void Follow(MouseEventArgs e)
    {
        if (ActualWidth > 0) MoveTo(_from + e.GetPosition(this).X / ActualWidth * (_to - _from));
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key is not (Key.Left or Key.Right)) return;
        MoveTo(Start + (e.Key == Key.Left ? -KeyStep : KeyStep));
        e.Handled = true;
    }

    protected override void OnIsKeyboardFocusedChanged(DependencyPropertyChangedEventArgs e) => InvalidateVisual();

    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

    /// <summary>Для экранного диктора это ползунок.</summary>
    private sealed class Peer(WaveView view) : FrameworkElementAutomationPeer(view), IRangeValueProvider
    {
        public bool IsReadOnly => false;
        public double Minimum => view.Minimum;
        public double Maximum => view.Maximum;
        public double SmallChange => KeyStep;
        public double LargeChange => KeyStep * 10;
        public double Value => view.Start;
        public void SetValue(double value) => view.MoveTo(value);
        public override object? GetPattern(PatternInterface pattern) => pattern == PatternInterface.RangeValue ? this : base.GetPattern(pattern);
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Slider;
    }

    private static DependencyProperty Register<T>(string name, T value) => DependencyProperty.Register(name, typeof(T), typeof(WaveView),
        new FrameworkPropertyMetadata(value, FrameworkPropertyMetadataOptions.AffectsRender));

    private static Brush Fill(string color) => Freeze(new SolidColorBrush((Color)ColorConverter.ConvertFromString(color)));

    private static T Freeze<T>(T value) where T : Freezable
    {
        value.Freeze();
        return value;
    }
}
