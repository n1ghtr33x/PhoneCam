using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using PhoneCam.Studio.ViewModels;

namespace PhoneCam.Studio;

public partial class MainWindow
{
    private const int HotkeyId = 1, WmHotkey = 0x0312;
    private const uint ModAlt = 1, ModShift = 4, ModNoRepeat = 0x4000;
    private readonly MainViewModel _model;
    private Point _dragStart;
    private (double X, double Y) _panStart;
    private bool _dragging;

    public MainWindow(MainViewModel model)
    {
        _model = model;
        DataContext = model;
        InitializeComponent();
        model.HandsMoved += Hands.Show;
        StateChanged += (_, _) =>
        {
            _model.PreviewEnabled = WindowState != WindowState.Minimized;
            // Если спрятать окно прямо здесь, WPF закончит сворачивание и покажет его снова.
            if (WindowState == WindowState.Minimized && _model.MinimizeToTray)
                Dispatcher.BeginInvoke(() =>
                {
                    if (WindowState == WindowState.Minimized) HideToTray();
                });
        };
    }

    /// <summary>Окно спрятано в трей.</summary>
    public event Action? HiddenToTray;

    /// <summary>Настоящий выход: закрытие больше не прячет окно.</summary>
    public bool Exiting { get; set; }

    public void Restore()
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        _model.PreviewEnabled = true;
        Activate();
    }

    private void HideToTray()
    {
        _model.PreviewEnabled = false;
        Hide();
        HiddenToTray?.Invoke();
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if (!Exiting && _model.CloseToTray)
        {
            e.Cancel = true;
            HideToTray();
        }
        base.OnClosing(e);
    }

    /// <summary>Настройку анимации сразу видно: переход проигрывается, когда отпускают ползунок или метку.</summary>
    private void ReplayAfterSlider(object sender, MouseButtonEventArgs e)
    {
        for (var source = e.OriginalSource as DependencyObject; source is Visual && source != sender; source = VisualTreeHelper.GetParent(source))
            if (source is Slider or WaveView)
            {
                // Сначала ползунок запишет новое значение.
                Dispatcher.BeginInvoke(() => ((TransitionViewModel)((FrameworkElement)sender).DataContext).Replay());
                return;
            }
    }

    /// <summary>Alt+Shift+H работает и тогда, когда открыто окно звонка.</summary>
    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var handle = new WindowInteropHelper(this).Handle;
        HwndSource.FromHwnd(handle)!.AddHook(OnMessage);
        if (!RegisterHotKey(handle, HotkeyId, ModAlt | ModShift | ModNoRepeat, (uint)KeyInterop.VirtualKeyFromKey(Key.H)))
            HotkeyText.Text = "Клавиши Alt+Shift+H заняты другой программой.";
        Closed += (_, _) => UnregisterHotKey(handle, HotkeyId);
    }

    private nint OnMessage(nint window, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (message != WmHotkey || wParam != HotkeyId) return 0;
        _model.Vanish.ToggleCommand.Execute(null);
        handled = true;
        return 0;
    }

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool RegisterHotKey(nint window, int id, uint modifiers, uint key);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool UnregisterHotKey(nint window, int id);

    private void Output1080Click(object sender, RoutedEventArgs e) => _model.Picture.Output1080 = true;

    private void Output720Click(object sender, RoutedEventArgs e) => _model.Picture.Output1080 = false;

    private void OnPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        _dragStart = e.GetPosition(PreviewImage);
        _panStart = (_model.Picture.PanX, _model.Picture.PanY);
        _dragging = false;
        PreviewImage.CaptureMouse();
    }

    private void OnPreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (!PreviewImage.IsMouseCaptured) return;
        var delta = e.GetPosition(PreviewImage) - _dragStart;
        if (!_dragging && delta.Length < 6) return;
        _dragging = true;
        var picture = _model.Picture;
        if (picture.Zoom <= 1.001) return;
        // Картинка следует за курсором; при отражении направление меняется.
        double scale = 2 / (picture.Zoom - 1);
        double x = delta.X / PreviewImage.ActualWidth * scale * (picture.FlipHorizontal ? -1 : 1);
        double y = delta.Y / PreviewImage.ActualHeight * scale * (picture.FlipVertical ? -1 : 1);
        picture.PanX = Math.Clamp(_panStart.X - x, -1, 1);
        picture.PanY = Math.Clamp(_panStart.Y - y, -1, 1);
    }

    private void OnPreviewMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!PreviewImage.IsMouseCaptured) return;
        PreviewImage.ReleaseMouseCapture();
        if (_dragging) return;
        var point = e.GetPosition(PreviewImage);
        _model.FocusAt(point.X / PreviewImage.ActualWidth, point.Y / PreviewImage.ActualHeight);
    }

    private void OnPreviewWheel(object sender, MouseWheelEventArgs e) =>
        _model.Picture.Zoom = Math.Clamp(Math.Round(_model.Picture.Zoom * Math.Pow(1.1, e.Delta / 120.0), 2), 1, 5);
}

public sealed class InverseBoolConverter : IValueConverter
{
    public static readonly InverseBoolConverter Instance = new();
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value is not true;
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => value is not true;
}
