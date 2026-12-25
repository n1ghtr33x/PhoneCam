using System.Net;
using System.Net.Sockets;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PhoneCam.Core;
using PhoneCam.Core.Audio;
using PhoneCam.Core.Net;
using PhoneCam.Core.Protocol;
using PhoneCam.Core.Usb;
using PhoneCam.Core.Vanish;
using PhoneCam.Core.Video;

namespace PhoneCam.Studio.ViewModels;

public sealed partial class MainViewModel : ObservableObject, IDisposable
{
    private readonly Dispatcher _dispatcher;
    private readonly DeviceDiscovery _discovery = new(new UsbmuxClient(), new AdbClient());
    private readonly ConnectionManager _connection;
    private readonly VideoPipeline _pipeline;
    private readonly SharedFrameWriter? _writer;
    private readonly AudioPlayer _audio = new();
    private readonly DispatcherTimer _saveTimer;
    private AppSettings _settings;
    private bool _updatingTargets;
    private (int Width, int Height) _source;

    public MainViewModel(Dispatcher dispatcher)
    {
        _dispatcher = dispatcher;
        _settings = AppSettings.Load();
        try
        {
            _writer = AppSettings.IsIsolated
                ? new SharedFrameWriter(System.IO.Path.Combine(AppSettings.Directory, "frames.bin"), @"Local\PhoneCamDebug")
                : new SharedFrameWriter();
        }
        catch (Exception e) when (e is System.IO.IOException or UnauthorizedAccessException)
        {
            Problem = "Виртуальная камера не получит видео: " + e.Message;
        }
        _pipeline = new VideoPipeline(_writer) { DecoderKind = _settings.Decoder, Options = _settings.Picture };
        _connection = new ConnectionManager(_discovery, _settings.ClientId, Environment.MachineName);

        Picture = new PictureViewModel(_settings.Picture);
        Camera = new CameraViewModel(_connection.Send, dispatcher);
        Vanish = new VanishViewModel(_settings.Vanish, dispatcher, () => _audio.DeviceId);
        _pipeline.Vanish = Vanish.Engine;
        _manualAddress = _settings.ManualAddress;
        _decoder = _settings.Decoder;
        _minimizeToTray = _settings.MinimizeToTray;
        _closeToTray = _settings.CloseToTray;
        _saveTimer = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, _) =>
        {
            _saveTimer!.Stop();
            _settings.Save();
        }, dispatcher) { IsEnabled = false };

        Preview = new WriteableBitmap(1280, 720, 96, 96, PixelFormats.Bgr32, null);
        Connect();
        RefreshTargets();
        RefreshAudioOutputs();
    }

    public PictureViewModel Picture { get; }
    public CameraViewModel Camera { get; }
    public VanishViewModel Vanish { get; }
    public WriteableBitmap Preview { get; }

    public static IReadOnlyList<Choice<DecoderKind>> Decoders { get; } =
    [
        new(DecoderKind.Auto, "Авто"), new(DecoderKind.Hardware, "Видеокарта"),
        new(DecoderKind.Software, "Процессор (Media Foundation)"), new(DecoderKind.FFmpeg, "Процессор (FFmpeg)"),
    ];

    [ObservableProperty] private IReadOnlyList<Choice<ConnectionTarget>> _targets = [];
    [ObservableProperty] private ConnectionTarget? _selectedTarget;
    [ObservableProperty] private string _manualAddress;
    [ObservableProperty] private bool _isActive;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(StatusColor))] private bool _isConnected;
    [ObservableProperty] private bool _hasVideo;
    [ObservableProperty] private string _statusText = "Отключено";
    [ObservableProperty] private string _statsText = "";
    [ObservableProperty] private string _statsDetails = "";
    [ObservableProperty] private string _latencyText = "";
    [ObservableProperty] private Brush _latencyColor = Brushes.Gray;
    [ObservableProperty] private string _phoneText = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasProblem))] private string _problem = "";
    [ObservableProperty] private string _cameraText = "Проверка…";
    [ObservableProperty] private bool _cameraReady;
    [ObservableProperty] private bool _usbServiceMissing;
    [ObservableProperty] private DecoderKind _decoder;
    [ObservableProperty] private IReadOnlyList<Choice<string>> _audioOutputs = [];
    [ObservableProperty] private string _audioOutput = "";
    [ObservableProperty] private bool _minimizeToTray;
    [ObservableProperty] private bool _closeToTray;

    /// <summary>Сообщение можно закрыть крестиком.</summary>
    public bool HasProblem { get => Problem.Length > 0; set { if (!value) Problem = ""; } }

    public Brush StatusColor => IsConnected ? Brushes.LimeGreen : Brushes.Orange;
    public bool IsManual => SelectedTarget?.Kind == TargetKind.Manual;

    /// <summary>Превью не рисуется, пока окно свёрнуто.</summary>
    public bool PreviewEnabled { set => _pipeline.PreviewEnabled = value; }

    public void Start()
    {
        RememberAddresses();
        _discovery.Start();
        _ = InstallCameraAsync();
        ConnectSelected();
    }

    // ------------------------------------------------------------ события ядра

    private void Connect()
    {
        Picture.Changed += options =>
        {
            _pipeline.Options = options;
            Save(_settings with { Picture = options });
        };
        Vanish.Changed += options =>
        {
            Save(_settings with { Vanish = options });
            RequestPhoneAudio();
        };
        Vanish.Error += message => OnUi(() => Problem = message);
        Vanish.HandsTracked += (hands, paths) => OnUi(() => ShowHands(hands, paths));
        _discovery.Changed += () => OnUi(RefreshTargets);
        _connection.StatusChanged += status =>
        {
            if (status.State != LinkState.Connected)
            {
                _pipeline.SignalLost();
                _audio.Stop();
            }
            OnUi(() => ShowStatus(status));
        };
        _connection.Welcomed += m => OnUi(() =>
        {
            Camera.Welcome(m.Capabilities ?? new Capabilities(), m.ReadSettings() ?? new CameraSettings());
            ShowPhone(m.Status);
            RequestPhoneAudio();
        });
        _connection.StateChanged += m => OnUi(() =>
        {
            if (m.ReadSettings() is { } settings) Camera.StateReceived(settings);
            ShowPhone(m.Status);
        });
        _connection.MediaReceived += packet =>
        {
            if (packet.Type is PacketType.AudioConfig or PacketType.AudioFrame)
            {
                _audio.Handle(packet);
                Vanish.HandlePhoneAudio(packet);
            }
            else _pipeline.Enqueue(packet);
        };
        _pipeline.AgeProvider = Vanish.Engine.AgeProvider = timestamp => _connection.Clock?.AgeMs(timestamp);
        _pipeline.KeyframeNeeded += () => _connection.Send(new ControlMessage { Type = "keyframe" });
        _pipeline.Error += message => OnUi(() => Problem = message);
        _pipeline.StatsUpdated += stats => OnUi(() => ShowStats(stats));
        _pipeline.PreviewReady += image => _dispatcher.BeginInvoke(DispatcherPriority.Render, () =>
        {
            using (image)
            {
                if (!IsConnected) return;
                Preview.WritePixels(new Int32Rect(0, 0, image.Width, image.Height), image.Pixels, image.Stride, 0);
                HasVideo = true;
            }
        });
        _audio.Error += message => OnUi(() => Problem = message);
    }

    /// <summary>Щелчок слушает микрофон телефона — включаем передачу звука.</summary>
    private void RequestPhoneAudio()
    {
        if (IsConnected && Vanish.NeedsPhoneAudio && !Camera.Audio) Camera.Audio = true;
    }

    private void OnUi(Action action) => _dispatcher.BeginInvoke(action);

    private void ShowStatus(LinkStatus status)
    {
        IsConnected = status.State == LinkState.Connected;
        IsActive = status.State != LinkState.Disconnected;
        StatusText = IsConnected ? $"{status.Message} · {(status.IsUsb ? "USB" : "Wi-Fi")}" : status.Message;
        if (IsConnected)
        {
            Problem = "";
            return;
        }
        HasVideo = false;
        StatsText = LatencyText = PhoneText = "";
    }

    private void ShowStats(PipelineStats stats)
    {
        if (!IsConnected) return;
        _source = (stats.SourceWidth, stats.SourceHeight);
        StatsText = $"{stats.SourceWidth}×{stats.SourceHeight} · {stats.Fps:F0} к/с";
        StatsDetails = $"{stats.Mbps:F1} Мбит/с · {stats.Decoder}";
        LatencyText = stats.LatencyMs is { } ms ? $"Задержка {ms:F0} мс" : "";
        LatencyColor = stats.LatencyMs switch { < 100 => Brushes.LimeGreen, < 200 => Brushes.Gold, _ => Brushes.OrangeRed };
    }

    private void ShowPhone(PhoneStatus? status)
    {
        if (status is null) return;
        var parts = new List<string>();
        if (status.Battery >= 0) parts.Add($"Заряд {status.Battery:P0}{(status.Charging ? ", заряжается" : "")}");
        if (status.Thermal is "serious" or "critical") parts.Add("телефон перегревается");
        if (status.Camera == "interrupted") parts.Add("камеру занял другой процесс");
        PhoneText = string.Join(" · ", parts);
    }

    // ------------------------------------------------------------- подключение

    private void RememberAddresses() => _discovery.KnownAddresses = new[] { _settings.LastAddress, _settings.ManualAddress.Split(':')[0] }
        .Select(a => IPAddress.TryParse(a, out var ip) && ip.AddressFamily == AddressFamily.InterNetwork ? ip : null).OfType<IPAddress>().Distinct().ToList();

    private void RefreshTargets()
    {
        var known = _discovery.Snapshot;
        if (known.Wifi is [var phone] && phone.Address.ToString() != _settings.LastAddress)
        {
            Save(_settings with { LastAddress = phone.Address.ToString() });
            RememberAddresses();
        }
        UsbServiceMissing = !known.UsbServiceAvailable;
        var list = new List<Choice<ConnectionTarget>> { new(ConnectionTarget.Auto, "Автоматически: USB, затем Wi-Fi") };
        list.AddRange(known.Usb.Select(d => new Choice<ConnectionTarget>(new(TargetKind.Usb, d.Udid), $"USB · iPhone …{d.Udid[^Math.Min(6, d.Udid.Length)..]}")));
        list.AddRange(known.Android.Select(s => new Choice<ConnectionTarget>(new(TargetKind.Android, s), $"USB · Android {s}")));
        list.AddRange(known.Wifi.Select(d => new Choice<ConnectionTarget>(new(TargetKind.Wifi, d.Id), $"Wi-Fi · {d.Name} ({d.Address})")));
        list.Add(new(new(TargetKind.Manual), "По IP-адресу…"));

        // Выбранный телефон остаётся в списке, даже если сейчас его не видно.
        var selected = SelectedTarget ?? _settings.Target;
        if (selected.Kind == TargetKind.Manual) selected = new(TargetKind.Manual);
        if (list.All(c => c.Value != selected))
            list.Insert(1, new(selected, selected.Kind is TargetKind.Usb or TargetKind.Android ? "USB · телефон не подключён" : "Wi-Fi · телефон не найден"));
        _updatingTargets = true;
        Targets = list;
        SelectedTarget = selected;
        _updatingTargets = false;
    }

    partial void OnSelectedTargetChanged(ConnectionTarget? value)
    {
        OnPropertyChanged(nameof(IsManual));
        if (_updatingTargets || value is null) return;
        Save(_settings with { Target = value });
        if (value.Kind == TargetKind.Manual) _connection.Disconnect(); // ждём ввода адреса
        else ConnectSelected();
    }

    [RelayCommand]
    private void ToggleConnection()
    {
        if (IsActive) _connection.Disconnect();
        else ConnectSelected();
    }

    [RelayCommand]
    private void ConnectSelected()
    {
        var target = SelectedTarget ?? ConnectionTarget.Auto;
        if (target.Kind == TargetKind.Manual)
        {
            var parts = ManualAddress.Trim().Split(':');
            int port = ProtocolInfo.Port;
            if (parts.Length > 2 || Uri.CheckHostName(parts[0]) == UriHostNameType.Unknown ||
                (parts.Length == 2 && (!int.TryParse(parts[1], out port) || port is < 1 or > 65535)))
            {
                StatusText = "Введите IP-адрес с экрана телефона";
                return;
            }
            Save(_settings with { ManualAddress = ManualAddress.Trim() });
            RememberAddresses();
            target = new(TargetKind.Manual, parts[0], port);
        }
        IsActive = true;
        _connection.Connect(target);
    }

    /// <summary>В долях превью: кисти (узнана ли поза) и пути своих жестов (записанный или след руки).</summary>
    public event Action<IReadOnlyList<(Point[] Points, bool Known)>, IReadOnlyList<(Point[] Points, bool Recorded)>>? HandsMoved;

    private void ShowHands(IReadOnlyList<Hand> hands, IReadOnlyList<GesturePath> paths)
    {
        if (_source.Width == 0) (hands, paths) = ([], []);
        var options = Picture.Options;
        var tuning = Vanish.Tuning.Tuning;
        Point[] Map(IEnumerable<System.Numerics.Vector2> points) => points.Select(p =>
        {
            var (x, y) = FrameLayout.ToOutput(p.X, p.Y, _source.Width, _source.Height, options);
            return new Point(x, y);
        }).ToArray();
        HandsMoved?.Invoke(hands.Select(h => (Map(h.Points), Poses.IsSnap(h, tuning) || Poses.Classify(h, tuning) != HandPose.None)).ToList(),
            paths.Select(p => (Map(p.Points), p.Recorded)).ToList());
    }

    /// <summary>Фокус по клику в превью; координаты 0…1.</summary>
    public void FocusAt(double x, double y)
    {
        if (!IsConnected || _source.Width == 0) return;
        if (FrameLayout.ToSource(x, y, _source.Width, _source.Height, Picture.Options) is { } point)
            _connection.Send(new ControlMessage { Type = "focus", X = point.X, Y = point.Y });
    }

    // ------------------------------------------------------- камера, звук, прочее

    [RelayCommand]
    private async Task InstallCameraAsync()
    {
        var status = AppSettings.IsIsolated
            ? new VirtualCameraStatus(VirtualCameraState.Ready, "Отладочный запуск: виртуальная камера не используется")
            : await Task.Run(VirtualCamera.Install);
        CameraReady = status.State == VirtualCameraState.Ready;
        CameraText = status.Message;
    }

    partial void OnDecoderChanged(DecoderKind value)
    {
        _pipeline.DecoderKind = value;
        Save(_settings with { Decoder = value });
    }

    partial void OnMinimizeToTrayChanged(bool value) => Save(_settings with { MinimizeToTray = value });

    partial void OnCloseToTrayChanged(bool value) => Save(_settings with { CloseToTray = value });

    [RelayCommand]
    private void RefreshAudioOutputs()
    {
        var list = new List<Choice<string>> { new("", "Не воспроизводить") };
        try { list.AddRange(Core.Audio.AudioPlayer.Outputs().Select(o => new Choice<string>(o.Id, o.Name))); }
        catch (System.Runtime.InteropServices.COMException e) { Problem = "Звуковые устройства недоступны: " + e.Message; }
        var wanted = _settings.AudioDeviceId ?? "";
        AudioOutputs = list;
        AudioOutput = list.Any(c => c.Value == wanted) ? wanted : "";
        _audio.DeviceId = AudioOutput.Length == 0 ? null : AudioOutput;
    }

    partial void OnAudioOutputChanged(string value)
    {
        if (value is null || AudioOutputs.Count == 0) return;
        _audio.DeviceId = value.Length == 0 ? null : value;
        Save(_settings with { AudioDeviceId = _audio.DeviceId });
    }

    private void Save(AppSettings settings)
    {
        _settings = settings;
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    public void Dispose()
    {
        _saveTimer.Stop();
        _settings.Save();
        _discovery.Dispose();
        // Продолжения ядра не возвращаются в UI-поток, поэтому ожидание здесь безопасно.
        _connection.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(2));
        _pipeline.Dispose();
        Vanish.Dispose(); // после конвейера: он вызывает движок из своего потока
        _audio.Dispose();
        _writer?.Dispose();
    }
}
