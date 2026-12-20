using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace PhoneCam.Core.Usb;

/// <summary>
/// Клиент сервера adb (127.0.0.1:5037): список Android-телефонов и прямой туннель к TCP-порту на телефоне.
/// Нужны отладка по USB на телефоне и adb.exe на ПК; если сервер не запущен, студия запускает найденный adb сама.
/// </summary>
public sealed class AdbClient(IPEndPoint? endpoint = null, Func<string?>? findAdb = null)
{
    public static readonly IPEndPoint DefaultEndpoint = new(IPAddress.Loopback, 5037);
    private readonly IPEndPoint _endpoint = endpoint ?? DefaultEndpoint;
    private readonly Func<string?> _findAdb = findAdb ?? FindAdb;
    private DateTime _nextStart = DateTime.MinValue;

    /// <summary>Серийные номера готовых к работе телефонов на кабеле. Пустой список, если adb нет.</summary>
    public async Task<IReadOnlyList<string>> ListDevicesAsync(CancellationToken ct)
    {
        try
        {
            using var stream = await OpenAsync(ct).ConfigureAwait(false);
            await SendAsync(stream, "host:devices-l", ct).ConfigureAwait(false);
            var length = int.Parse(await ReadTextAsync(stream, 4, ct).ConfigureAwait(false), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            var text = await ReadTextAsync(stream, length, ct).ConfigureAwait(false);
            return text.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(line => line.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                // «unauthorized» и «offline» пропускаем, беспроводная отладка имеет вид ip:порт.
                .Where(p => p.Length >= 2 && p[1] == "device" && !p[0].Contains(':') && !p[0].StartsWith("adb-", StringComparison.Ordinal))
                .Select(p => p[0]).ToList();
        }
        catch (Exception e) when (e is SocketException or IOException or FormatException)
        {
            if (e is SocketException) StartServer();
            return [];
        }
    }

    public async Task<Stream> ConnectAsync(string serial, int port, CancellationToken ct)
    {
        var stream = await OpenAsync(ct).ConfigureAwait(false);
        try
        {
            await SendAsync(stream, $"host:transport:{serial}", ct).ConfigureAwait(false);
            try { await SendAsync(stream, $"tcp:{port}", ct).ConfigureAwait(false); }
            catch (IOException) { throw new IOException("Откройте приложение PhoneCam на телефоне"); }
            return stream; // дальше это прозрачный туннель
        }
        catch
        {
            await stream.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async Task<NetworkStream> OpenAsync(CancellationToken ct)
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(_endpoint, ct).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>Запрос: длина четырьмя шестнадцатеричными цифрами и текст. Ответ: OKAY или FAIL с пояснением.</summary>
    private static async Task SendAsync(Stream stream, string command, CancellationToken ct)
    {
        await stream.WriteAsync(Encoding.ASCII.GetBytes($"{command.Length:x4}{command}"), ct).ConfigureAwait(false);
        var status = await ReadTextAsync(stream, 4, ct).ConfigureAwait(false);
        if (status == "OKAY") return;
        var length = int.Parse(await ReadTextAsync(stream, 4, ct).ConfigureAwait(false), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        throw new IOException("adb: " + await ReadTextAsync(stream, length, ct).ConfigureAwait(false));
    }

    private static async Task<string> ReadTextAsync(Stream stream, int length, CancellationToken ct)
    {
        var buffer = new byte[length];
        await stream.ReadExactlyAsync(buffer, ct).ConfigureAwait(false);
        return Encoding.UTF8.GetString(buffer);
    }

    private void StartServer()
    {
        if (DateTime.UtcNow < _nextStart) return;
        _nextStart = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        if (_findAdb() is not { } adb) return;
        try
        {
            using var process = Process.Start(new ProcessStartInfo(adb, "start-server") { UseShellExecute = false, CreateNoWindow = true });
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { } // USB для Android просто недоступен
    }

    /// <summary>adb.exe рядом со студией, в Android SDK или в PATH.</summary>
    private static string? FindAdb()
    {
        var folders = new List<string?>
        {
            AppContext.BaseDirectory,
            Path.Combine(AppContext.BaseDirectory, "platform-tools"),
            Combine(Environment.GetEnvironmentVariable("ANDROID_HOME"), "platform-tools"),
            Combine(Environment.GetEnvironmentVariable("ANDROID_SDK_ROOT"), "platform-tools"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Android", "Sdk", "platform-tools"),
        };
        folders.AddRange((Environment.GetEnvironmentVariable("PATH") ?? "").Split(';'));
        return folders.Where(f => !string.IsNullOrWhiteSpace(f) && Path.IsPathFullyQualified(f))
            .Select(f => Path.Combine(f!, "adb.exe")).FirstOrDefault(File.Exists);

        static string? Combine(string? root, string name) => string.IsNullOrEmpty(root) ? null : Path.Combine(root, name);
    }
}
