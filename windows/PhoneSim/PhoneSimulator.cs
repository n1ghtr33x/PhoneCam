using System.IO;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using PhoneCam.Core.Net;
using PhoneCam.Core.Protocol;

namespace PhoneCam.PhoneSim;

/// <summary>Ведёт себя как iOS-приложение: handshake, видео, звук, heartbeat и управление.</summary>
public sealed class PhoneSimulator : IAsyncDisposable
{
    /// <summary>Часы телефона идут со сдвигом, чтобы проверять их сопоставление.</summary>
    private const ulong ClockShift = 5_000_000_000;

    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentDictionary<TcpClient, bool> _clients = new();
    private readonly Task _accept;
    private CameraSettings _settings;

    public PhoneSimulator(IPAddress address, int port, CameraSettings? settings = null)
    {
        _settings = settings ?? new CameraSettings { Resolution = "720p" };
        _listener = new TcpListener(address, port);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _accept = Task.Run(AcceptAsync);
    }

    /// <summary>Ролик вместо тестовой картинки: свои кадры и звук.</summary>
    public Clip? Clip { get; set; }

    public int Port { get; }
    public CameraSettings Settings => _settings;
    public ConcurrentQueue<ControlMessage> Received { get; } = new();
    public int Connections;
    /// <summary>Если задано, сначала отправляется pending и ждётся результат (true — разрешить).</summary>
    public Func<Task<bool>>? Approve { get; set; }

    private static ulong PhoneNow => ClockEstimator.Now + ClockShift;

    /// <summary>Обрывает соединения без прощания, как при потере Wi-Fi.</summary>
    public void DropConnections()
    {
        foreach (var client in _clients.Keys) client.Client.Close(0);
    }

    private async Task AcceptAsync()
    {
        try
        {
            while (true)
            {
                var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                client.NoDelay = true;
                _clients[client] = true;
                _ = Task.Run(() => ServeAsync(client));
            }
        }
        // InvalidOperationException — слушатель остановили раньше, чем начался приём.
        catch (Exception e) when (e is OperationCanceledException or SocketException or InvalidOperationException) { }
    }

    private async Task ServeAsync(TcpClient client)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        var write = new SemaphoreSlim(1, 1);
        var keyframe = new StrongFlag();
        Task? streaming = null;
        try
        {
            await using var stream = client.GetStream();

            async Task Send(PacketType type, byte flags, ulong timestamp, byte[] payload)
            {
                await write.WaitAsync(stop.Token);
                try { await stream.WriteAsync(new Packet(type, flags, timestamp, payload).Encode(), stop.Token); }
                finally { write.Release(); }
            }
            Task SendJson(object value) => Send(PacketType.Control, 0, PhoneNow, JsonSerializer.SerializeToUtf8Bytes(value, ControlMessage.Json));

            var header = new byte[ProtocolInfo.HeaderSize];
            while (await Packet.ReadAsync(stream, header, stop.Token) is { } packet)
            {
                if (packet.Type == PacketType.Heartbeat)
                {
                    await Send(PacketType.Heartbeat, Packet.FlagPong, PhoneNow, packet.Payload);
                    continue;
                }
                if (packet.Type != PacketType.Control || ControlMessage.Parse(packet.Payload) is not { } message) continue;
                Received.Enqueue(message);
                switch (message.Type)
                {
                    case "hello":
                        if (Approve is { } approve)
                        {
                            await SendJson(new { type = "pending" });
                            if (!await approve())
                            {
                                await SendJson(new { type = "reject", reason = "denied", message = "Доступ отклонён на телефоне" });
                                return;
                            }
                        }
                        Interlocked.Increment(ref Connections);
                        await SendJson(new
                        {
                            type = "welcome", protocol = 1,
                            device = new PhoneDevice("sim", "Симулятор iPhone", "iPhone0,0", "iOS 17"),
                            capabilities = DemoCapabilities, settings = _settings, status = DemoStatus,
                        });
                        streaming = Task.Run(() => StreamAsync(Send, keyframe, stop.Token));
                        break;
                    case "set" when message.Settings is { } patch:
                        var merged = JsonSerializer.SerializeToNode(_settings, ControlMessage.Json)!.AsObject();
                        foreach (var field in patch.EnumerateObject())
                            merged[field.Name] = JsonNode.Parse(field.Value.GetRawText());
                        _settings = merged.Deserialize<CameraSettings>(ControlMessage.Json)!;
                        await SendJson(new { type = "state", settings = _settings, status = DemoStatus });
                        break;
                    case "keyframe": keyframe.Value = true; break;
                    case "bye": return;
                }
            }
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException or SocketException) { }
        finally
        {
            stop.Cancel();
            if (streaming is not null) await streaming;
            _clients.TryRemove(client, out _);
            client.Dispose();
        }
    }

    private async Task StreamAsync(Func<PacketType, byte, ulong, byte[], Task> send, StrongFlag keyframe, CancellationToken ct)
    {
        TestEncoder? encoder = null;
        CameraSettings? active = null;
        byte[] sentSets = [];
        double phase = 0;
        bool audioConfigured = false;
        long next = Stopwatch.GetTimestamp(), started = next;
        double audioSent = 0;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var settings = _settings;
                if (encoder is null || settings.Resolution != active!.Resolution || settings.Fps != active.Fps || settings.Orientation != active.Orientation)
                {
                    encoder?.Dispose();
                    var (w, h) = settings.Resolution switch { "4k" => (3840, 2160), "1080p" => (1920, 1080), _ => (1280, 720) };
                    if (settings.Orientation == "portrait") (w, h) = (h, w);
                    if (Clip is not null) (w, h) = (Clip.Width, Clip.Height);
                    encoder = new TestEncoder(w, h, settings.Fps, settings.Fps * 2);
                    sentSets = [];
                    active = settings;
                }
                if (keyframe.Value)
                {
                    keyframe.Value = false;
                    encoder.RequestKeyframe();
                    sentSets = [];
                }
                ulong captured = PhoneNow;
                double position = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                encoder.NextFrame = Clip?.FrameAt(position);
                var (data, isKey) = encoder.Encode();
                if (!encoder.ParameterSets.AsSpan().SequenceEqual(sentSets))
                {
                    sentSets = encoder.ParameterSets;
                    await send(PacketType.VideoConfig, 0, captured, encoder.Config.Encode());
                }
                await send(PacketType.VideoFrame, isKey ? Packet.FlagKeyframe : (byte)0, captured, data);

                if (settings.Audio)
                {
                    if (!audioConfigured) await send(PacketType.AudioConfig, 0, captured, new AudioConfig(1, 48000).Encode());
                    audioConfigured = true;
                    // Метка — время первого сэмпла; звук ролика отправляется до момента кадра.
                    if (Clip is null) await send(PacketType.AudioFrame, 0, captured, Tone(48000 / settings.Fps, ref phase));
                    else if (position > audioSent)
                        await send(PacketType.AudioFrame, 0, captured - (ulong)((position - audioSent) * 1000), Clip.AudioBetween(audioSent, position));
                }

                audioSent = position;
                next += Stopwatch.Frequency / settings.Fps;
                var wait = Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp(), next);
                if (wait > TimeSpan.Zero) await Task.Delay(wait, ct);
                else if (wait < TimeSpan.FromSeconds(-1)) next = Stopwatch.GetTimestamp();
            }
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException) { }
        finally { encoder?.Dispose(); }
    }

    private static byte[] Tone(int samples, ref double phase)
    {
        var data = new byte[samples * 2];
        for (int i = 0; i < samples; i++)
        {
            BitConverter.TryWriteBytes(data.AsSpan(i * 2), (short)(Math.Sin(phase) * 4000));
            phase += 2 * Math.PI * 440 / 48000;
        }
        return data;
    }

    private static PhoneStatus DemoStatus => new() { Battery = 0.8, Charging = true, Camera = "running", ActualBitrateKbps = 8000 };

    private static Capabilities DemoCapabilities => new()
    {
        Lenses =
        [
            Lens("ultrawide", "Сверхширокий", 60), Lens("wide", "Широкий", 60), Lens("front", "Фронтальный", 30),
        ],
    };

    private static LensCapability Lens(string id, string name, int fps4K) => new()
    {
        Id = id, Name = name, MaxZoom = 10, HasTorch = id != "front", MinExposureBias = -4, MaxExposureBias = 4,
        Formats = [new("720p", 60), new("1080p", 60), new("4k", fps4K)], Stabilization = ["off", "standard", "cinematic"],
    };

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        _listener.Stop();
        DropConnections();
        await _accept;
    }

    private sealed class StrongFlag { public volatile bool Value; }
}
