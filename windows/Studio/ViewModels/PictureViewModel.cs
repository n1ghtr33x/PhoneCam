using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PhoneCam.Core.Video;

namespace PhoneCam.Studio.ViewModels;

/// <summary>Обработка картинки на ПК.</summary>
public sealed partial class PictureViewModel : ObservableObject
{
    private bool _loading;

    [ObservableProperty] private bool _output1080 = true;
    [ObservableProperty] private bool _fit;
    [ObservableProperty] private double _zoom = 1;
    [ObservableProperty] private double _panX;
    [ObservableProperty] private double _panY;
    [ObservableProperty] private double _cropLeft;
    [ObservableProperty] private double _cropTop;
    [ObservableProperty] private double _cropRight;
    [ObservableProperty] private double _cropBottom;
    [ObservableProperty] private bool _flipHorizontal;
    [ObservableProperty] private bool _flipVertical;
    [ObservableProperty] private double _brightness;
    [ObservableProperty] private double _contrast = 1;
    [ObservableProperty] private double _saturation = 1;

    public PictureViewModel(PictureOptions options) => Load(options);

    public event Action<PictureOptions>? Changed;

    public PictureOptions Options => new()
    {
        OutputWidth = Output1080 ? 1920 : 1280, OutputHeight = Output1080 ? 1080 : 720,
        Fit = Fit, Zoom = Zoom, PanX = PanX, PanY = PanY,
        CropLeft = CropLeft, CropTop = CropTop, CropRight = CropRight, CropBottom = CropBottom,
        FlipHorizontal = FlipHorizontal, FlipVertical = FlipVertical,
        Brightness = Brightness, Contrast = Contrast, Saturation = Saturation,
    };

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (!_loading) Changed?.Invoke(Options);
    }

    [RelayCommand]
    private void ResetGeometry() =>
        Load(Options with { Zoom = 1, PanX = 0, PanY = 0, CropLeft = 0, CropTop = 0, CropRight = 0, CropBottom = 0 });

    [RelayCommand]
    private void ResetColor() => Load(Options with { Brightness = 0, Contrast = 1, Saturation = 1 });

    private void Load(PictureOptions o)
    {
        _loading = true;
        Output1080 = o.OutputHeight != 720;
        Fit = o.Fit;
        (Zoom, PanX, PanY) = (o.Zoom, o.PanX, o.PanY);
        (CropLeft, CropTop, CropRight, CropBottom) = (o.CropLeft, o.CropTop, o.CropRight, o.CropBottom);
        (FlipHorizontal, FlipVertical) = (o.FlipHorizontal, o.FlipVertical);
        (Brightness, Contrast, Saturation) = (o.Brightness, o.Contrast, o.Saturation);
        _loading = false;
        Changed?.Invoke(Options);
    }
}
