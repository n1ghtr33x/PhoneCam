using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace PhoneCam.Core.Usb;

public sealed record UsbDevice(int DeviceId, string Udid);

public sealed class UsbmuxException(string message, int code = -1) : IOException(message)
{
    public int Code { get; } = code;
}

/// <summary>
/// Клиент usbmuxd. На Windows его роль играет Apple Mobile Device Service (127.0.0.1:27015).
/// Сообщение: длина, версия, тип, тег (u32 LE) и XML plist. После успешного Connect сокет
/// становится прозрачным туннелем к TCP-порту телефона.
/// </summary>
public sealed class UsbmuxClient(IPEndPoint? endpoint = null)
{
    public static readonly IPEndPoint DefaultEndpoint = new(IPAddress.Loopback, 27015);
    private const int HeaderSize = 16;
    private const int MaxMessage = 4 * 1024 * 1024;
    private readonly IPEndPoint _endpoint = endpoint ?? DefaultEndpoint;

    /// <summary>Телефоны, подключённые кабелем. Бросает SocketException, если служба Apple не запущена.</summary>
    public async Task<IReadOnlyList<UsbDevice>> ListDevicesAsync(CancellationToken ct)
    {
        using var socket = await OpenAsync(ct).ConfigureAwait(false);
        await using var stream = new NetworkStream(socket);
        var reply = await ExchangeAsync(stream, Request("ListDevices"), ct).ConfigureAwait(false);
        var devices = new List<UsbDevice>();
        if (reply.GetValueOrDefault("DeviceList") is not List<object> list) return devices;
        foreach (var item in list.OfType<Dictionary<string, object>>())
        {
            if (item.GetValueOrDefault("Properties") is not Dictionary<string, object> properties) continue;
            // Та же служба показывает и телефоны с синхронизацией по Wi-Fi.
            if (properties.GetValueOrDefault("ConnectionType") as string == "Network") continue;
            if (properties.GetValueOrDefault("SerialNumber") is string udid &&
                properties.GetValueOrDefault("DeviceID") is long id)
                devices.Add(new UsbDevice((int)id, udid));
        }
        return devices;
    }

    public async Task<Stream> ConnectAsync(int deviceId, int port, CancellationToken ct)
    {
        var socket = await OpenAsync(ct).ConfigureAwait(false);
        var stream = new NetworkStream(socket, ownsSocket: true);
        try
        {
            var request = Request("Connect");
            request["DeviceID"] = (long)deviceId;
            // Порт передаётся в сетевом порядке байт внутри обычного числа.
            request["PortNumber"] = (long)BinaryPrimitives.ReverseEndianness((ushort)port);
            var reply = await ExchangeAsync(stream, request, ct).ConfigureAwait(false);
            int code = reply.GetValueOrDefault("Number") is long number ? (int)number : -1;
            if (code != 0)
                throw new UsbmuxException(code switch
                {
                    2 => "Телефон отключён от USB",
                    3 => "Откройте приложение PhoneCam на телефоне",
                    _ => $"usbmuxd вернул ошибку {code}",
                }, code);
            return stream;
        }
        catch
        {
            await stream.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async Task<Socket> OpenAsync(CancellationToken ct)
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(_endpoint, ct).ConfigureAwait(false);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static Dictionary<string, object> Request(string type) => new()
    {
        ["MessageType"] = type,
        ["ClientVersionString"] = "PhoneCam",
        ["ProgName"] = "PhoneCam",
        ["kLibUSBMuxVersion"] = 3L,
    };

    private static async Task<Dictionary<string, object>> ExchangeAsync(Stream stream, Dictionary<string, object> request,
        CancellationToken ct)
    {
        await stream.WriteAsync(EncodeMessage(request, 1), ct).ConfigureAwait(false);
        return await ReadMessageAsync(stream, ct).ConfigureAwait(false);
    }

    public static byte[] EncodeMessage(Dictionary<string, object> plist, uint tag)
    {
        var body = Plist.Encode(plist);
        var message = new byte[HeaderSize + body.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(message, (uint)message.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(message.AsSpan(4), 1); // версия: plist
        BinaryPrimitives.WriteUInt32LittleEndian(message.AsSpan(8), 8); // тип: plist
        BinaryPrimitives.WriteUInt32LittleEndian(message.AsSpan(12), tag);
        body.CopyTo(message, HeaderSize);
        return message;
    }

    public static async Task<Dictionary<string, object>> ReadMessageAsync(Stream stream, CancellationToken ct)
    {
        var header = new byte[HeaderSize];
        await stream.ReadExactlyAsync(header, ct).ConfigureAwait(false);
        uint length = BinaryPrimitives.ReadUInt32LittleEndian(header);
        if (length is < HeaderSize or > MaxMessage) throw new UsbmuxException("Неверный ответ usbmuxd");
        var body = new byte[length - HeaderSize];
        await stream.ReadExactlyAsync(body, ct).ConfigureAwait(false);
        return Plist.Decode(body) as Dictionary<string, object> ?? throw new UsbmuxException("Неверный ответ usbmuxd");
    }
}

/// <summary>XML plist: ровно те типы, которые использует usbmuxd.</summary>
public static class Plist
{
    public static byte[] Encode(Dictionary<string, object> root)
    {
        var document = new XElement("plist", new XAttribute("version", "1.0"), ToXml(root));
        return Encoding.UTF8.GetBytes(
            "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n" +
            "<!DOCTYPE plist PUBLIC \"-//Apple//DTD PLIST 1.0//EN\" \"http://www.apple.com/DTDs/PropertyList-1.0.dtd\">\n" +
            document);
    }

    public static object? Decode(byte[] data)
    {
        // DTD не загружаем: внешние сущности в ответах службы не нужны.
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null };
        using var reader = XmlReader.Create(new MemoryStream(data), settings);
        var root = XDocument.Load(reader).Root?.Elements().FirstOrDefault();
        return root is null ? null : FromXml(root);
    }

    private static XElement ToXml(object value) => value switch
    {
        string text => new XElement("string", text),
        bool flag => new XElement(flag ? "true" : "false"),
        long number => new XElement("integer", number.ToString(CultureInfo.InvariantCulture)),
        byte[] bytes => new XElement("data", Convert.ToBase64String(bytes)),
        Dictionary<string, object> dict =>
            new XElement("dict", dict.SelectMany(p => new[] { new XElement("key", p.Key), ToXml(p.Value) })),
        IEnumerable<object> list => new XElement("array", list.Select(ToXml)),
        _ => throw new ArgumentException($"Тип {value.GetType()} не поддерживается в plist"),
    };

    private static object FromXml(XElement element)
    {
        switch (element.Name.LocalName)
        {
            case "dict":
                var result = new Dictionary<string, object>();
                var children = element.Elements().ToList();
                for (int i = 0; i + 1 < children.Count; i += 2)
                    result[children[i].Value] = FromXml(children[i + 1]);
                return result;
            case "array": return element.Elements().Select(FromXml).ToList();
            case "integer":
                return long.TryParse(element.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number)
                    ? number
                    : element.Value; // беззнаковые 64-битные идентификаторы нам не нужны
            case "true": return true;
            case "false": return false;
            case "data": return Convert.FromBase64String(element.Value);
            default: return element.Value;
        }
    }
}
