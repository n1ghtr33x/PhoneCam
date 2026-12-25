using System.Net;
using System.Net.Sockets;
using PhoneCam.Core.Discovery;
using PhoneCam.Core.Protocol;
using PhoneCam.Core.Usb;

namespace PhoneCam.Core.Net;

/// <param name="Usb">iPhone по кабелю.</param>
/// <param name="Android">Серийные номера Android-телефонов с отладкой по USB.</param>
public sealed record DiscoverySnapshot(IReadOnlyList<UsbDevice> Usb, IReadOnlyList<string> Android, IReadOnlyList<WifiDevice> Wifi,
    bool UsbServiceAvailable);

/// <summary>Постоянно обновляет список телефонов по USB и Wi-Fi.</summary>
public sealed class DeviceDiscovery(UsbmuxClient usbmux, AdbClient adb) : IDisposable
{
    private static readonly TimeSpan WifiLifetime = TimeSpan.FromSeconds(15);
    private readonly CancellationTokenSource _stop = new();
    private readonly object _lock = new();
    private readonly Dictionary<string, (WifiDevice Device, DateTime Seen)> _wifi = [];
    private IReadOnlyList<UsbDevice> _usb = [];
    private IReadOnlyList<string> _android = [];
    private bool _usbAvailable;

    /// <summary>Список изменился. Вызывается на фоновом потоке.</summary>
    public event Action? Changed;

    /// <summary>Адреса, на которых телефон уже видели: их студия спрашивает и напрямую.</summary>
    public IReadOnlyList<IPAddress> KnownAddresses { get; set; } = [];

    public UsbmuxClient Usbmux => usbmux;
    public AdbClient Adb => adb;

    public DiscoverySnapshot Snapshot
    {
        get { lock (_lock) return new(_usb, _android, _wifi.Values.Select(v => v.Device).OrderBy(d => d.Name).ToList(), _usbAvailable); }
    }

    public void Start()
    {
        _ = Task.Run(() => LoopAsync(UpdateUsbAsync, TimeSpan.FromSeconds(1.5)));
        _ = Task.Run(() => LoopAsync(UpdateAndroidAsync, TimeSpan.FromSeconds(1.5)));
        _ = Task.Run(() => LoopAsync(UpdateWifiAsync, TimeSpan.FromSeconds(2)));
    }

    private async Task LoopAsync(Func<CancellationToken, Task<bool>> update, TimeSpan interval)
    {
        try
        {
            while (true)
            {
                if (await update(_stop.Token).ConfigureAwait(false)) Changed?.Invoke();
                await Task.Delay(interval, _stop.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task<bool> UpdateUsbAsync(CancellationToken ct)
    {
        IReadOnlyList<UsbDevice> devices = [];
        bool available = false;
        try
        {
            devices = await usbmux.ListDevicesAsync(ct).ConfigureAwait(false);
            available = true;
        }
        catch (Exception e) when (e is SocketException or IOException) { } // служба Apple не установлена
        lock (_lock)
        {
            bool changed = available != _usbAvailable || !devices.SequenceEqual(_usb);
            (_usb, _usbAvailable) = (devices, available);
            return changed;
        }
    }

    private async Task<bool> UpdateAndroidAsync(CancellationToken ct)
    {
        var devices = await adb.ListDevicesAsync(ct).ConfigureAwait(false);
        lock (_lock)
        {
            bool changed = !devices.SequenceEqual(_android);
            _android = devices;
            return changed;
        }
    }

    private async Task<bool> UpdateWifiAsync(CancellationToken ct)
    {
        var devices = await MdnsBrowser.QueryAsync(ProtocolInfo.ServiceType, TimeSpan.FromSeconds(1.5), ct, known: KnownAddresses).ConfigureAwait(false);
        lock (_lock)
        {
            bool changed = false;
            var now = DateTime.UtcNow;
            foreach (var device in devices)
            {
                changed |= !_wifi.TryGetValue(device.Id, out var known) || known.Device != device;
                _wifi[device.Id] = (device, now);
            }
            foreach (var id in _wifi.Where(p => now - p.Value.Seen > WifiLifetime).Select(p => p.Key).ToList())
                changed |= _wifi.Remove(id);
            return changed;
        }
    }

    public void Dispose() => _stop.Cancel();
}
