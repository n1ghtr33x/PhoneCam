using System.Runtime.CompilerServices;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using PhoneCam.Core.Protocol;

namespace PhoneCam.Studio.ViewModels;

public sealed record Choice<T>(T Value, string Title);

/// <summary>
/// Настройки камеры телефона. Правка сразу уходит на телефон, а он присылает действующие значения.
/// Пока пользователь двигает ползунок, устаревшие ответы для этого поля не применяются.
/// </summary>
public sealed class CameraViewModel : ObservableObject
{
    private static readonly TimeSpan Quiet = TimeSpan.FromMilliseconds(600);

    private readonly Action<ControlMessage> _send;
    private readonly DispatcherTimer _settle;
    private readonly Dictionary<string, DateTime> _edited = [];
    private Capabilities _capabilities = new();
    private CameraSettings _local = new();
    private CameraSettings? _remote;

    public CameraViewModel(Action<ControlMessage> send, Dispatcher dispatcher)
    {
        _send = send;
        _settle = new DispatcherTimer(Quiet + TimeSpan.FromMilliseconds(100), DispatcherPriority.Background, (_, _) =>
        {
            _settle!.Stop();
            ApplyRemote();
        }, dispatcher) { IsEnabled = false };
    }

    public static IReadOnlyList<Choice<string>> Orientations { get; } =
    [
        new("auto", "Авто, как держат телефон"), new("landscape", "Горизонтально"),
        new("landscapeFlipped", "Горизонтально, 180°"), new("portrait", "Вертикально"),
    ];

    public IReadOnlyList<Choice<string>> Lenses { get; private set; } = [];
    public IReadOnlyList<Choice<string>> Resolutions { get; private set; } = [];
    public IReadOnlyList<Choice<int>> FrameRates { get; private set; } = [];
    public IReadOnlyList<Choice<string>> Stabilizations { get; private set; } = [];

    private LensCapability? Current => _capabilities.Lenses.FirstOrDefault(l => l.Id == _local.Lens);
    public double MaxZoom => Math.Max(Current?.MaxZoom ?? 1, 1.1);
    public double MinExposure => Current?.MinExposureBias ?? -2;
    public double MaxExposure => Current?.MaxExposureBias ?? 2;
    public bool HasTorch => Current?.HasTorch ?? false;

    public string? Lens { get => _local.Lens; set => Change(value, _local.Lens, v => _local with { Lens = v, Zoom = 1 }); }
    public string? Resolution { get => _local.Resolution; set => Change(value, _local.Resolution, v => _local with { Resolution = v }); }
    public int Fps { get => _local.Fps; set { if (value > 0) Change(value, _local.Fps, v => _local with { Fps = v }); } }
    public double BitrateMbps
    {
        get => _local.BitrateKbps / 1000.0;
        set => Change((int)Math.Round(value) * 1000, _local.BitrateKbps, v => _local with { BitrateKbps = v }, field: "bitrateKbps");
    }
    public double Zoom { get => _local.Zoom; set => Change(Math.Round(value, 2), _local.Zoom, v => _local with { Zoom = v }); }
    public double ExposureBias { get => _local.ExposureBias; set => Change(Math.Round(value, 1), _local.ExposureBias, v => _local with { ExposureBias = v }); }
    public bool AeLock { get => _local.AeLock; set => Change(value, _local.AeLock, v => _local with { AeLock = v }); }
    public bool AfLock { get => _local.AfLock; set => Change(value, _local.AfLock, v => _local with { AfLock = v }); }
    public bool WbLock { get => _local.WbLock; set => Change(value, _local.WbLock, v => _local with { WbLock = v }); }
    public double Torch { get => _local.Torch; set => Change(Math.Round(value, 1), _local.Torch, v => _local with { Torch = v }); }
    public string? Stabilization { get => _local.Stabilization; set => Change(value, _local.Stabilization, v => _local with { Stabilization = v }); }
    public bool Mirror { get => _local.Mirror; set => Change(value, _local.Mirror, v => _local with { Mirror = v }); }
    public string? Orientation { get => _local.Orientation; set => Change(value, _local.Orientation, v => _local with { Orientation = v }); }
    public bool Audio { get => _local.Audio; set => Change(value, _local.Audio, v => _local with { Audio = v }); }
    public bool DimScreen { get => _local.DimScreen; set => Change(value, _local.DimScreen, v => _local with { DimScreen = v }); }

    public void Welcome(Capabilities capabilities, CameraSettings settings)
    {
        _capabilities = capabilities;
        _edited.Clear();
        _local = _remote = settings;
        Refresh();
    }

    public void StateReceived(CameraSettings settings)
    {
        _remote = settings;
        ApplyRemote();
    }

    private void Change<T>(T? value, T current, Func<T, CameraSettings> apply, string? field = null,
        [CallerMemberName] string property = "")
    {
        // null приходит от ComboBox, когда меняется список вариантов.
        if (value is null || EqualityComparer<T>.Default.Equals(value, current)) return;
        field ??= char.ToLowerInvariant(property[0]) + property[1..];
        _local = apply(value);
        _edited[field] = DateTime.UtcNow;
        _send(ControlMessage.Set(field, value));
        _settle.Stop();
        _settle.Start();
        if (property == nameof(Lens)) Refresh();
        else if (property == nameof(Resolution)) RefreshFrameRates();
        OnPropertyChanged(property);
    }

    private void ApplyRemote()
    {
        if (_remote is not { } r) return;
        bool Free(string field) => !_edited.TryGetValue(field, out var time) || DateTime.UtcNow - time > Quiet;
        var l = _local;
        var merged = new CameraSettings
        {
            Lens = Free("lens") ? r.Lens : l.Lens,
            Resolution = Free("resolution") ? r.Resolution : l.Resolution,
            Fps = Free("fps") ? r.Fps : l.Fps,
            BitrateKbps = Free("bitrateKbps") ? r.BitrateKbps : l.BitrateKbps,
            KeyframeInterval = r.KeyframeInterval,
            Zoom = Free("zoom") ? r.Zoom : l.Zoom,
            ExposureBias = Free("exposureBias") ? r.ExposureBias : l.ExposureBias,
            AeLock = Free("aeLock") ? r.AeLock : l.AeLock,
            AfLock = Free("afLock") ? r.AfLock : l.AfLock,
            WbLock = Free("wbLock") ? r.WbLock : l.WbLock,
            Torch = Free("torch") ? r.Torch : l.Torch,
            Stabilization = Free("stabilization") ? r.Stabilization : l.Stabilization,
            Mirror = Free("mirror") ? r.Mirror : l.Mirror,
            Orientation = Free("orientation") ? r.Orientation : l.Orientation,
            Audio = Free("audio") ? r.Audio : l.Audio,
            DimScreen = Free("dimScreen") ? r.DimScreen : l.DimScreen,
        };
        if (merged == _local) return;
        _local = merged;
        Refresh();
    }

    private void Refresh()
    {
        var lens = Current;
        Lenses = _capabilities.Lenses.Select(l => new Choice<string>(l.Id, l.Name)).ToList();
        Resolutions = (lens?.Formats ?? []).Select(f => new Choice<string>(f.Resolution, f.Resolution == "4k" ? "4K" : f.Resolution)).ToList();
        Stabilizations = (lens?.Stabilization ?? ["off"]).Select(s => new Choice<string>(s, s switch
        {
            "standard" => "Обычная", "cinematic" => "Кинематографичная", _ => "Выключена",
        })).ToList();
        RefreshFrameRates();
        OnPropertyChanged(string.Empty); // обновить все привязки
    }

    private void RefreshFrameRates()
    {
        int max = Current?.Formats.FirstOrDefault(f => f.Resolution == _local.Resolution)?.MaxFps ?? 30;
        FrameRates = max >= 60 ? [new(30, "30"), new(60, "60")] : [new(30, "30")];
        OnPropertyChanged(nameof(FrameRates));
        OnPropertyChanged(nameof(Fps));
    }
}
