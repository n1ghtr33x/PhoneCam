using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO.MemoryMappedFiles;
using System.Net;
using System.Net.Sockets;
using PhoneCam.Core.Net;
using PhoneCam.Core.Protocol;
using PhoneCam.Core.Usb;
using PhoneCam.Core.Video;
using PhoneCam.PhoneSim;
using Xunit;

namespace PhoneCam.Tests;

/// <summary>Симулятор телефона → TCP → декодер → обработка → общая память.</summary>
public sealed class EndToEndTests : IAsyncLifetime
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"phonecam-{Guid.NewGuid():N}", "frames.bin");
    private readonly PhoneSimulator _phone = new(IPAddress.Loopback, 0);
    private static readonly AdbClient NoAdb = new(new IPEndPoint(IPAddress.Loopback, 1), () => null);
    private readonly DeviceDiscovery _discovery = new(new UsbmuxClient(new IPEndPoint(IPAddress.Loopback, 1)), NoAdb);
    private readonly ConcurrentQueue<LinkStatus> _statuses = new();
    private readonly ConcurrentQueue<PipelineStats> _stats = new();
    private SharedFrameWriter _writer = null!;
    private VideoPipeline _pipeline = null!;
    private ConnectionManager _manager = null!;
    private volatile CameraSettings? _settings;

    public Task InitializeAsync()
    {
        _writer = new SharedFrameWriter(_path);
        _pipeline = new VideoPipeline(_writer);
        _manager = Create(_discovery);
        return Task.CompletedTask;
    }

    private ConnectionManager Create(DeviceDiscovery discovery)
    {
        var manager = new ConnectionManager(discovery, "test-client", "TEST") { RetryDelays = [TimeSpan.FromMilliseconds(100)] };
        _pipeline.AgeProvider = t => manager.Clock?.AgeMs(t);
        _pipeline.KeyframeNeeded += () => manager.Send(new ControlMessage { Type = "keyframe" });
        _pipeline.StatsUpdated += _stats.Enqueue;
        manager.MediaReceived += _pipeline.Enqueue;
        manager.StatusChanged += s =>
        {
            _statuses.Enqueue(s);
            if (s.State != LinkState.Connected) _pipeline.SignalLost();
        };
        manager.Welcomed += m => _settings = m.ReadSettings();
        manager.StateChanged += m => _settings = m.ReadSettings();
        return manager;
    }

    public async Task DisposeAsync()
    {
        await _manager.DisposeAsync();
        await _phone.DisposeAsync();
        _discovery.Dispose();
        _pipeline.Dispose();
        _writer.Dispose();
        Directory.Delete(Path.GetDirectoryName(_path)!, true);
    }

    [Fact]
    public async Task StreamsVideoIntoSharedMemory()
    {
        _manager.Connect(new ConnectionTarget(TargetKind.Manual, "127.0.0.1", _phone.Port));
        await Until(() => Read().Frame > 10, "кадры в общей памяти");

        var shared = Read();
        Assert.Equal((1u, 1920, 1080), (shared.State, shared.Width, shared.Height));
        AssertQuadrants(shared, TestEncoder.TopLeft, TestEncoder.TopRight, TestEncoder.BottomLeft, TestEncoder.BottomRight);

        _pipeline.Options = new PictureOptions { OutputWidth = 1280, OutputHeight = 720, FlipHorizontal = true, FlipVertical = true };
        await Until(() => Read() is { Width: 1280 } s && Luma(s, 0.1, 0.1) > 180, "новые настройки картинки");
        AssertQuadrants(Read(), TestEncoder.BottomRight, TestEncoder.BottomLeft, TestEncoder.TopRight, TestEncoder.TopLeft);

        await Until(() => _stats.LastOrDefault() is { LatencyMs: not null, Fps: > 25 }, "статистика");
        Assert.InRange(_stats.Last().LatencyMs!.Value, 0, 100);

        _manager.Disconnect();
        await Until(() => Read().State == 0, "сигнал снят");
        Assert.Contains(_phone.Received, m => m.Type == "hello" && m.Protocol == 1);
        await Until(() => _phone.Received.Any(m => m.Type == "bye"), "прощание с телефоном");
    }

    [Fact]
    public async Task ChangesCameraSettingsAndResolution()
    {
        _manager.Connect(new ConnectionTarget(TargetKind.Manual, "127.0.0.1", _phone.Port));
        await Until(() => Read().Frame > 5, "первые кадры");
        _manager.Send(ControlMessage.Set("zoom", 2.5));
        await Until(() => _settings?.Zoom == 2.5, "подтверждение зума");
        _manager.Send(ControlMessage.Set("orientation", "portrait"));
        // Вертикальный кадр вписывается с чёрными полями.
        _pipeline.Options = new PictureOptions { Fit = true };
        await Until(() => Read() is { State: 1 } s && Luma(s, 0.05, 0.5) == 16 && Luma(s, 0.45, 0.2) is > 40 and < 60, "вертикальный кадр");
    }

    [Fact]
    public async Task ReconnectsAfterDrop()
    {
        _manager.Connect(new ConnectionTarget(TargetKind.Manual, "127.0.0.1", _phone.Port));
        await Until(() => Read().Frame > 5, "первые кадры");
        _phone.DropConnections();
        await Until(() => Volatile.Read(ref _phone.Connections) >= 2, "повторное подключение");
        ulong frame = Read().Frame;
        await Until(() => Read() is { State: 1 } s && s.Frame > frame + 10, "видео после разрыва");
    }

    [Fact]
    public async Task WaitsForApprovalAndStopsWhenDenied()
    {
        var decision = new TaskCompletionSource<bool>();
        _phone.Approve = () => decision.Task;
        _manager.Connect(new ConnectionTarget(TargetKind.Manual, "127.0.0.1", _phone.Port));
        await Until(() => _statuses.Any(s => s.State == LinkState.WaitingApproval), "ожидание разрешения");
        decision.SetResult(false);
        await Until(() => _statuses.Last().State == LinkState.Disconnected, "отказ");
        Assert.Equal("Доступ отклонён на телефоне", _statuses.Last().Message);
        Assert.Equal(0, _phone.Connections);
    }

    [Fact]
    public async Task ConnectsThroughUsbmux()
    {
        await using var usbmuxd = new FakeUsbmuxd(_phone.Port);
        using var discovery = new DeviceDiscovery(new UsbmuxClient(usbmuxd.Endpoint), NoAdb);
        discovery.Start();
        await Until(() => discovery.Snapshot.Usb.Count == 1, "телефон в списке USB");
        Assert.Equal(new UsbDevice(7, "00008110-TEST"), discovery.Snapshot.Usb[0]);

        await using var manager = Create(discovery);
        manager.Connect(new ConnectionTarget(TargetKind.Usb, "00008110-TEST"));
        await Until(() => Read().Frame > 10, "кадры по USB");
        Assert.Contains(_statuses, s => s is { State: LinkState.Connected, IsUsb: true });
        Assert.Equal(ProtocolInfo.Port, usbmuxd.RequestedPort);
    }

    [Fact]
    public async Task ConnectsAndroidThroughAdb()
    {
        await using var server = new FakeAdb(_phone.Port);
        using var discovery = new DeviceDiscovery(new UsbmuxClient(new IPEndPoint(IPAddress.Loopback, 1)), new AdbClient(server.Endpoint, () => null));
        discovery.Start();
        await Until(() => discovery.Snapshot.Android.Count == 1, "телефон в списке adb");
        Assert.Equal("R58M123", discovery.Snapshot.Android[0]); // неразрешённый и беспроводной пропущены

        await using var manager = Create(discovery);
        manager.Connect(ConnectionTarget.Auto);
        await Until(() => Read().Frame > 10, "кадры через adb");
        Assert.Contains(_statuses, s => s is { State: LinkState.Connected, IsUsb: true });
        Assert.Contains("host:transport:R58M123", server.Commands);
        Assert.Contains($"tcp:{ProtocolInfo.Port}", server.Commands);
    }

    [Fact]
    public void WriterRecoversAfterCrash()
    {
        _writer.Write(1280, 720, _ => { });
        ulong before = Read().Frame;
        using var second = new SharedFrameWriter(_path); // студию перезапустили, файл остался
        Assert.Equal(0u, Read().State);
        second.Write(1280, 720, _ => { });
        Assert.Equal((1u, before + 1), (Read().State, Read().Frame));
    }

    // ------------------------------------------------------------------

    private sealed record Shared(uint State, ulong Frame, int Width, int Height, byte[] Data);

    private Shared Read()
    {
        using var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var map = MemoryMappedFile.CreateFromFile(stream, null, 0, MemoryMappedFileAccess.Read, HandleInheritability.None, true);
        using var view = map.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);
        while (true)
        {
            ulong frame = view.ReadUInt64(16);
            long slot = 4096 + (long)(frame % 4) * view.ReadUInt32(12);
            uint before = view.ReadUInt32(slot);
            int width = view.ReadInt32(slot + 4), height = view.ReadInt32(slot + 8);
            var data = new byte[width * height * 3 / 2];
            view.ReadArray(slot + 4096, data, 0, data.Length);
            if ((before & 1) == 0 && view.ReadUInt32(slot) == before)
                return new Shared(view.ReadUInt32(32), frame, width, height, data);
        }
    }

    private static int Luma(Shared s, double x, double y) => s.Data[(int)(y * s.Height) * s.Width + (int)(x * s.Width)];

    private static void AssertQuadrants(Shared s, int topLeft, int topRight, int bottomLeft, int bottomRight)
    {
        Assert.InRange(Luma(s, 0.2, 0.3), topLeft - 3, topLeft + 3);
        Assert.InRange(Luma(s, 0.8, 0.3), topRight - 3, topRight + 3);
        Assert.InRange(Luma(s, 0.2, 0.7), bottomLeft - 3, bottomLeft + 3);
        Assert.InRange(Luma(s, 0.8, 0.7), bottomRight - 3, bottomRight + 3);
        int uv = s.Width * s.Height + s.Height / 4 * s.Width + s.Width / 4 * 2 / 2 / 2 * 2;
        Assert.InRange(s.Data[uv], TestEncoder.ChromaU - 3, TestEncoder.ChromaU + 3);
        Assert.InRange(s.Data[uv + 1], TestEncoder.ChromaV - 3, TestEncoder.ChromaV + 3);
    }

    private static async Task Until(Func<bool> condition, string what)
    {
        for (var start = DateTime.UtcNow; DateTime.UtcNow - start < TimeSpan.FromSeconds(20); await Task.Delay(20))
            if (condition()) return;
        Assert.Fail($"Не дождались: {what}");
    }

    /// <summary>Сервер adb: список устройств и туннель к симулятору.</summary>
    private sealed class FakeAdb : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly int _target;
        private readonly Task _loop;

        public FakeAdb(int target)
        {
            _target = target;
            _listener.Start();
            _loop = Task.Run(async () =>
            {
                try { while (true) _ = ServeAsync(await _listener.AcceptTcpClientAsync()); }
                catch (Exception e) when (e is SocketException or InvalidOperationException) { }
            });
        }

        public IPEndPoint Endpoint => (IPEndPoint)_listener.LocalEndpoint;
        public ConcurrentQueue<string> Commands { get; } = new();

        private async Task ServeAsync(TcpClient client)
        {
            using var _ = client;
            var stream = client.GetStream();
            async Task<string> Text(int length)
            {
                var b = new byte[length];
                await stream.ReadExactlyAsync(b);
                return System.Text.Encoding.ASCII.GetString(b);
            }
            Task Write(string s) => stream.WriteAsync(System.Text.Encoding.ASCII.GetBytes(s)).AsTask();
            try
            {
                while (true)
                {
                    var command = await Text(Convert.ToInt32(await Text(4), 16));
                    Commands.Enqueue(command);
                    if (command == "host:devices-l")
                    {
                        const string list = "R58M123                device product:a model:Phone transport_id:1\nBAD                    unauthorized transport_id:2\n192.168.1.5:5555       device product:b\n";
                        await Write($"OKAY{list.Length:x4}{list}");
                        return;
                    }
                    if (!command.StartsWith("tcp:"))
                    {
                        await Write("OKAY");
                        continue;
                    }
                    using var phone = new TcpClient();
                    await phone.ConnectAsync(IPAddress.Loopback, _target);
                    await Write("OKAY");
                    await Task.WhenAny(stream.CopyToAsync(phone.GetStream()), phone.GetStream().CopyToAsync(stream));
                    return;
                }
            }
            catch (IOException) { }
        }

        public async ValueTask DisposeAsync()
        {
            _listener.Stop();
            await _loop;
        }
    }

    /// <summary>Служба Apple: ListDevices и Connect с туннелем к симулятору.</summary>
    private sealed class FakeUsbmuxd : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly int _target;
        private readonly Task _loop;

        public FakeUsbmuxd(int target)
        {
            _target = target;
            _listener.Start();
            _loop = Task.Run(async () =>
            {
                try { while (true) _ = ServeAsync(await _listener.AcceptTcpClientAsync()); }
                catch (Exception e) when (e is SocketException or ObjectDisposedException) { }
            });
        }

        public IPEndPoint Endpoint => (IPEndPoint)_listener.LocalEndpoint;
        public int RequestedPort { get; private set; }

        private async Task ServeAsync(TcpClient client)
        {
            using var _ = client;
            var stream = client.GetStream();
            var request = await UsbmuxClient.ReadMessageAsync(stream, default);
            if ((string)request["MessageType"] == "ListDevices")
            {
                Dictionary<string, object> Device(long id, string type) => new()
                {
                    ["DeviceID"] = id,
                    ["Properties"] = new Dictionary<string, object>
                        { ["DeviceID"] = id, ["SerialNumber"] = "00008110-TEST", ["ConnectionType"] = type },
                };
                await stream.WriteAsync(UsbmuxClient.EncodeMessage(new()
                    { ["DeviceList"] = new List<object> { Device(7, "USB"), Device(8, "Network") } }, 1));
                return;
            }
            RequestedPort = BinaryPrimitives.ReverseEndianness((ushort)(long)request["PortNumber"]);
            using var phone = new TcpClient();
            await phone.ConnectAsync(IPAddress.Loopback, _target);
            await stream.WriteAsync(UsbmuxClient.EncodeMessage(new() { ["MessageType"] = "Result", ["Number"] = 0L }, 1));
            try { await Task.WhenAny(stream.CopyToAsync(phone.GetStream()), phone.GetStream().CopyToAsync(stream)); }
            catch (IOException) { }
        }

        public async ValueTask DisposeAsync()
        {
            _listener.Stop();
            await _loop;
        }
    }
}
