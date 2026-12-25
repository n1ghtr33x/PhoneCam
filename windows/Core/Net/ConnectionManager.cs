using System.Net.Sockets;
using PhoneCam.Core.Protocol;

namespace PhoneCam.Core.Net;

public enum TargetKind { Auto, Usb, Wifi, Manual, Android }

/// <summary>Что выбрал пользователь. Адрес уточняется при каждой попытке: IP и номер USB меняются.</summary>
public sealed record ConnectionTarget(TargetKind Kind, string Key = "", int Port = ProtocolInfo.Port)
{
    public static readonly ConnectionTarget Auto = new(TargetKind.Auto);
}

public enum LinkState { Disconnected, Connecting, WaitingApproval, Connected }

public sealed record LinkStatus(LinkState State, string Message, bool IsUsb = false);

/// <summary>Держит соединение с выбранным телефоном и переподключается после разрыва.</summary>
public sealed class ConnectionManager(DeviceDiscovery discovery, string clientId, string clientName) : IAsyncDisposable
{
    private readonly object _lock = new();
    private CancellationTokenSource? _session;
    private Task _loop = Task.CompletedTask;
    private volatile PhoneConnection? _current;

    // События приходят на фоновых потоках.
    public event Action<LinkStatus>? StatusChanged;
    public event Action<ControlMessage>? Welcomed;
    public event Action<ControlMessage>? StateChanged;
    public event Action<Packet>? MediaReceived;

    /// <summary>Паузы между попытками; последняя повторяется.</summary>
    public IReadOnlyList<TimeSpan> RetryDelays { get; init; } =
        [TimeSpan.FromSeconds(0.3), TimeSpan.FromSeconds(0.7), TimeSpan.FromSeconds(1.5), TimeSpan.FromSeconds(3)];

    public ClockEstimator? Clock => _current?.Clock;

    public void Connect(ConnectionTarget target)
    {
        lock (_lock)
        {
            _session?.Cancel();
            var session = _session = new CancellationTokenSource();
            var previous = _loop;
            _loop = Task.Run(async () =>
            {
                await previous.ConfigureAwait(false);
                await LoopAsync(target, session.Token).ConfigureAwait(false);
            });
        }
    }

    public void Disconnect()
    {
        lock (_lock) _session?.Cancel();
    }

    public void Send(ControlMessage message)
    {
        if (_current is not { } connection) return;
        _ = Task.Run(async () =>
        {
            try { await connection.SendAsync(message).ConfigureAwait(false); }
            catch (Exception e) when (e is IOException or ObjectDisposedException) { } // соединение уже рвётся
        });
    }

    private async Task LoopAsync(ConnectionTarget target, CancellationToken ct)
    {
        int failures = 0;
        while (!ct.IsCancellationRequested)
        {
            string message;
            try
            {
                Report(LinkState.Connecting, failures == 0 ? "Подключение…" : "Переподключение…");
                bool welcomed = false;
                var reason = await RunOnceAsync(target, () => welcomed = true, ct).ConfigureAwait(false);
                if (welcomed) failures = 0;
                message = reason switch
                {
                    "background" => "Приложение на телефоне свёрнуто. Откройте его снова",
                    "replaced" => "Телефон подключился к другому окну студии",
                    _ => "Соединение прервано",
                };
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (RejectedException e) when (e.Reason is "denied" or "version")
            {
                Report(LinkState.Disconnected, e.Message);
                return; // повтор без действий пользователя не поможет
            }
            catch (Exception e) when (e is IOException or SocketException or TimeoutException or RejectedException
                                          or InvalidDataException or OperationCanceledException)
            {
                message = e switch
                {
                    // Отказ приходит от самого телефона: сеть в порядке, но порт никто не слушает.
                    SocketException { SocketErrorCode: SocketError.ConnectionRefused } => "Телефон в сети, но PhoneCam на нём не открыт",
                    SocketException or IOException { InnerException: SocketException } => "Телефон недоступен. Проверьте, что приложение открыто",
                    _ => e.Message,
                };
            }
            var delay = RetryDelays[Math.Min(failures++, RetryDelays.Count - 1)];
            Report(LinkState.Connecting, message);
            try { await Task.Delay(delay, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
        }
        Report(LinkState.Disconnected, "Отключено");
    }

    private async Task<string?> RunOnceAsync(ConnectionTarget target, Action welcomed, CancellationToken ct)
    {
        var (stream, isUsb) = await OpenAsync(target, ct).ConfigureAwait(false);
        await using var connection = new PhoneConnection(stream, clientId, clientName);
        connection.ApprovalRequired += () => Report(LinkState.WaitingApproval, "Разрешите подключение на телефоне", isUsb);
        connection.Welcomed += m =>
        {
            welcomed();
            Report(LinkState.Connected, m.Device?.Name ?? "iPhone", isUsb);
            Welcomed?.Invoke(m);
        };
        connection.StateChanged += m => StateChanged?.Invoke(m);
        connection.MediaReceived += p => MediaReceived?.Invoke(p);
        _current = connection;
        try
        {
            return await connection.RunAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _current = null;
            if (ct.IsCancellationRequested) await connection.SayGoodbyeAsync().ConfigureAwait(false);
        }
    }

    private async Task<(Stream Stream, bool IsUsb)> OpenAsync(ConnectionTarget target, CancellationToken ct)
    {
        var known = discovery.Snapshot;
        switch (target.Kind)
        {
            case TargetKind.Usb:
                var device = known.Usb.FirstOrDefault(d => d.Udid == target.Key)
                             ?? throw new IOException("Подключите телефон кабелем и разблокируйте его");
                return (await OpenUsbAsync(device.DeviceId, ct).ConfigureAwait(false), true);
            case TargetKind.Android:
                if (!known.Android.Contains(target.Key)) throw new IOException("Подключите телефон кабелем и включите отладку по USB");
                return (await OpenAdbAsync(target.Key, ct).ConfigureAwait(false), true);
            case TargetKind.Wifi:
                var phone = known.Wifi.FirstOrDefault(d => d.Id == target.Key)
                            ?? throw new IOException("Телефон не найден в сети. Откройте приложение PhoneCam");
                return (await OpenTcpAsync(phone.Address.ToString(), phone.Port, ct).ConfigureAwait(false), false);
            case TargetKind.Manual:
                return (await OpenTcpAsync(target.Key, target.Port, ct).ConfigureAwait(false), false);
            default:
                Exception? usbError = null;
                foreach (var candidate in known.Usb)
                {
                    try { return (await OpenUsbAsync(candidate.DeviceId, ct).ConfigureAwait(false), true); }
                    catch (Exception e) when (e is IOException or SocketException) { usbError = e; }
                }
                foreach (var serial in known.Android)
                {
                    try { return (await OpenAdbAsync(serial, ct).ConfigureAwait(false), true); }
                    catch (Exception e) when (e is IOException or SocketException) { usbError = e; }
                }
                // Незнакомых телефонов в сети может быть несколько, сами выбираем только единственный.
                if (known.Wifi.Count == 1)
                    return (await OpenTcpAsync(known.Wifi[0].Address.ToString(), known.Wifi[0].Port, ct).ConfigureAwait(false), false);
                if (known.Wifi.Count > 1) throw new IOException("Найдено несколько телефонов. Выберите нужный в списке");
                throw usbError ?? new IOException("Поиск телефона. Откройте на нём PhoneCam");
        }
    }

    private async Task<Stream> OpenUsbAsync(int deviceId, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        try { return await discovery.Usbmux.ConnectAsync(deviceId, ProtocolInfo.Port, timeout.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new IOException("Служба Apple Mobile Device не отвечает");
        }
    }

    private async Task<Stream> OpenAdbAsync(string serial, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        try { return await discovery.Adb.ConnectAsync(serial, ProtocolInfo.Port, timeout.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new IOException("Служба adb не отвечает"); }
    }

    private static async Task<Stream> OpenTcpAsync(string host, int port, CancellationToken ct)
    {
        var client = new TcpClient { NoDelay = true, ReceiveBufferSize = 1 << 20 };
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(4));
        try
        {
            await client.ConnectAsync(host, port, timeout.Token).ConfigureAwait(false);
            return client.GetStream();
        }
        catch (Exception e)
        {
            client.Dispose();
            if (e is OperationCanceledException && !ct.IsCancellationRequested)
                throw new IOException("Телефон недоступен. Проверьте, что он в той же сети");
            throw;
        }
    }

    private void Report(LinkState state, string message, bool isUsb = false) =>
        StatusChanged?.Invoke(new LinkStatus(state, message, isUsb));

    public async ValueTask DisposeAsync()
    {
        Disconnect();
        await _loop.ConfigureAwait(false);
    }
}
