using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using PhoneCam.Core.Protocol;

namespace PhoneCam.Core.Discovery;

public sealed record WifiDevice(string Id, string Name, string Model, IPAddress Address, int Port);

/// <summary>
/// Поиск `_phonecam._tcp` через mDNS. Запрос уходит с обычного порта, поэтому телефон отвечает
/// напрямую на него (RFC 6762, 6.7): порт 5353 занимать не нужно, а брандмауэр Windows
/// пропускает одноадресный ответ на исходящий multicast.
/// Многие роутеры не передают multicast из кабеля в Wi-Fi, поэтому тот же запрос уходит и широковещательно на порт PhoneCam.
/// Иногда до телефона не доходит и он (например, Wi-Fi телефона экономит заряд): тогда помогает прямой запрос на известный адрес.
/// </summary>
public static class MdnsBrowser
{
    private static readonly IPEndPoint Multicast = new(IPAddress.Parse("224.0.0.251"), 5353);

    public static async Task<IReadOnlyList<WifiDevice>> QueryAsync(string service, TimeSpan timeout, CancellationToken ct,
        int broadcastPort = ProtocolInfo.Port, IReadOnlyList<IPAddress>? known = null)
    {
        var found = new Dictionary<string, WifiDevice>();
        var query = DnsMessage.EncodeQuery(service);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeout);
        await Task.WhenAll(LocalAddresses().Select(a => QueryInterfaceAsync(a, query, service, broadcastPort, known ?? [], found, deadline.Token)))
            .ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        lock (found) return found.Values.ToList();
    }

    private static async Task QueryInterfaceAsync(UnicastIPAddressInformation address, byte[] query, string service, int broadcastPort,
        IReadOnlyList<IPAddress> known, Dictionary<string, WifiDevice> found, CancellationToken ct)
    {
        var local = address.Address;
        try
        {
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { EnableBroadcast = true };
            socket.Bind(new IPEndPoint(local, 0));
            socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, local.GetAddressBytes());
            await TrySendAsync(socket, query, Multicast, ct).ConfigureAwait(false);
            if (address.PrefixLength < 31)
                await TrySendAsync(socket, query, new IPEndPoint(Broadcast(local, address.PrefixLength), broadcastPort), ct).ConfigureAwait(false);
            foreach (var phone in known.Where(k => Broadcast(k, address.PrefixLength).Equals(Broadcast(local, address.PrefixLength))))
                await TrySendAsync(socket, query, new IPEndPoint(phone, broadcastPort), ct).ConfigureAwait(false);
            var buffer = new byte[9000];
            while (true)
            {
                var received = await socket.ReceiveFromAsync(buffer, new IPEndPoint(IPAddress.Any, 0), ct).ConfigureAwait(false);
                var sender = ((IPEndPoint)received.RemoteEndPoint).Address;
                foreach (var device in Parse(buffer.AsSpan(0, received.ReceivedBytes), service, sender))
                    lock (found) found[device.Id] = device;
            }
        }
        catch (OperationCanceledException) { }
        catch (SocketException) { } // интерфейс пропал
    }

    /// <summary>Интерфейс может не уметь один из способов: второй всё равно нужно попробовать.</summary>
    private static async Task TrySendAsync(Socket socket, byte[] query, IPEndPoint target, CancellationToken ct)
    {
        try { await socket.SendToAsync(query, target, ct).ConfigureAwait(false); }
        catch (SocketException) { }
    }

    public static IPAddress Broadcast(IPAddress address, int prefixLength)
    {
        uint host = prefixLength == 0 ? uint.MaxValue : (1u << (32 - prefixLength)) - 1;
        var bytes = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, BinaryPrimitives.ReadUInt32BigEndian(address.GetAddressBytes()) | host);
        return new IPAddress(bytes);
    }

    public static IReadOnlyList<WifiDevice> Parse(ReadOnlySpan<byte> data, string service, IPAddress sender)
    {
        List<DnsRecord> records;
        try { records = DnsMessage.DecodeRecords(data); }
        catch (InvalidDataException) { return []; }

        var devices = new List<WifiDevice>();
        foreach (var pointer in records.Where(r => r.Type == DnsMessage.Ptr && Same(r.Name, service)))
        {
            var srv = records.FirstOrDefault(r => r.Type == DnsMessage.Srv && Same(r.Name, pointer.Target));
            if (srv is null) continue;
            var txt = records.FirstOrDefault(r => r.Type == DnsMessage.Txt && Same(r.Name, pointer.Target))?.Text
                      ?? new Dictionary<string, string>();
            var addresses = records.Where(r => r.Type == DnsMessage.A && Same(r.Name, srv.Target)).Select(r => r.Address!).ToList();
            // Телефон отвечает сам за себя, поэтому адрес отправителя заведомо достижим.
            var address = addresses.Count == 0 || addresses.Contains(sender) ? sender : addresses[0];
            var name = pointer.Target.EndsWith("." + service, StringComparison.OrdinalIgnoreCase)
                ? pointer.Target[..^(service.Length + 1)]
                : pointer.Target;
            devices.Add(new WifiDevice(txt.GetValueOrDefault("id", pointer.Target), name,
                txt.GetValueOrDefault("model", ""), address, srv.Port));
        }
        return devices;
    }

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static IEnumerable<UnicastIPAddressInformation> LocalAddresses() => NetworkInterface.GetAllNetworkInterfaces()
        .Where(i => i.OperationalStatus == OperationalStatus.Up && i.SupportsMulticast)
        .SelectMany(i => i.GetIPProperties().UnicastAddresses)
        .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork);
}

public sealed record DnsRecord(string Name, int Type, string Target = "", int Port = 0, IPAddress? Address = null,
    IReadOnlyDictionary<string, string>? Text = null);

/// <summary>Минимальный разбор DNS: PTR, SRV, TXT и A.</summary>
public static class DnsMessage
{
    public const int A = 1, Ptr = 12, Txt = 16, Srv = 33;

    public static byte[] EncodeQuery(string name)
    {
        var message = new List<byte> { 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0 };
        WriteName(message, name);
        message.AddRange([0, Ptr, 0x80, 1]); // старший бит класса: просим одноадресный ответ
        return message.ToArray();
    }

    public static void WriteName(List<byte> output, string name)
    {
        foreach (var label in name.Split('.'))
        {
            var bytes = Encoding.UTF8.GetBytes(label);
            output.Add((byte)bytes.Length);
            output.AddRange(bytes);
        }
        output.Add(0);
    }

    public static List<DnsRecord> DecodeRecords(ReadOnlySpan<byte> data)
    {
        if (data.Length < 12 || (data[2] & 0x80) == 0) throw new InvalidDataException("Это не ответ DNS");
        int questions = U16(data, 4);
        int count = U16(data, 6) + U16(data, 8) + U16(data, 10);
        int offset = 12;
        for (int i = 0; i < questions; i++)
        {
            ReadName(data, ref offset);
            offset += 4;
        }
        var records = new List<DnsRecord>();
        for (int i = 0; i < count; i++)
        {
            var name = ReadName(data, ref offset);
            int type = U16(data, offset);
            int length = U16(data, offset + 8);
            offset += 10;
            if (offset + length > data.Length) throw new InvalidDataException("Обрезанная запись DNS");
            int body = offset;
            offset += length;
            switch (type)
            {
                case Ptr:
                    records.Add(new DnsRecord(name, type, ReadName(data, ref body)));
                    break;
                case Srv:
                    int port = U16(data, body + 4);
                    body += 6;
                    records.Add(new DnsRecord(name, type, ReadName(data, ref body), port));
                    break;
                case A when length == 4:
                    records.Add(new DnsRecord(name, type, Address: new IPAddress(data.Slice(body, 4))));
                    break;
                case Txt:
                    var text = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    while (body < offset)
                    {
                        int size = data[body++];
                        if (body + size > offset) throw new InvalidDataException("Неверная запись TXT");
                        var pair = Encoding.UTF8.GetString(data.Slice(body, size)).Split('=', 2);
                        if (pair.Length == 2) text[pair[0]] = pair[1];
                        body += size;
                    }
                    records.Add(new DnsRecord(name, type, Text: text));
                    break;
            }
        }
        return records;
    }

    private static int U16(ReadOnlySpan<byte> data, int offset) =>
        offset + 2 <= data.Length
            ? BinaryPrimitives.ReadUInt16BigEndian(data[offset..])
            : throw new InvalidDataException("Обрезанное сообщение DNS");

    private static string ReadName(ReadOnlySpan<byte> data, ref int offset)
    {
        var labels = new List<string>();
        int position = offset, end = -1;
        for (int guard = 0; guard < 128; guard++)
        {
            if (position >= data.Length) throw new InvalidDataException("Обрезанное имя DNS");
            int length = data[position];
            if (length == 0)
            {
                offset = end >= 0 ? end : position + 1;
                return string.Join('.', labels);
            }
            if ((length & 0xC0) == 0xC0)
            {
                int target = U16(data, position) & 0x3FFF;
                if (end < 0) end = position + 2;
                position = target;
                continue;
            }
            if (position + 1 + length > data.Length) throw new InvalidDataException("Обрезанное имя DNS");
            labels.Add(Encoding.UTF8.GetString(data.Slice(position + 1, length)));
            position += length + 1;
        }
        throw new InvalidDataException("Зацикленное имя DNS");
    }
}
