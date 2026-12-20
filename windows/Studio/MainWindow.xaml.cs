using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Input;
using PhoneCam.Studio.ViewModels;

namespace PhoneCam.Studio;

public partial class MainWindow
{
    private readonly MainViewModel _model;
    private Point _dragStart;
    private (double X, double Y) _panStart;
    private bool _dragging;

    public MainWindow(MainViewModel model)
    {
        _model = model;
        DataContext = model;
        InitializeComponent();
        StateChanged += (_, _) => _model.PreviewEnabled = WindowState != WindowState.Minimized;
    }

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
