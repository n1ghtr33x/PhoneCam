using System.Net;
using System.Net.Sockets;
using System.Text;
using PhoneCam.Core.Discovery;

namespace PhoneCam.PhoneSim;

/// <summary>Отвечает на mDNS-запросы как телефон, чтобы студия нашла симулятор сама.</summary>
public sealed class MdnsResponder : IDisposable
{
    private readonly Socket _socket;
    private readonly byte[] _answer;
    private readonly string _service;

    public MdnsResponder(string service, string instance, int port, IReadOnlyDictionary<string, string> text,
        IPAddress? local = null)
    {
        _service = service;
        _answer = BuildAnswer(service, instance, port, text);
        _socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        _socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        _socket.Bind(new IPEndPoint(local ?? IPAddress.Any, 5353));
        _socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.AddMembership,
            new MulticastOption(IPAddress.Parse("224.0.0.251"), local ?? IPAddress.Any));
        _ = Task.Run(RunAsync);
    }

    private async Task RunAsync()
    {
        var buffer = new byte[9000];
        var question = DnsMessage.EncodeQuery(_service)[12..];
        try
        {
            while (true)
            {
                var received = await _socket.ReceiveFromAsync(buffer, new IPEndPoint(IPAddress.Any, 0));
                if (buffer.AsSpan(0, received.ReceivedBytes).IndexOf(question) >= 0)
                    await _socket.SendToAsync(_answer, received.RemoteEndPoint);
            }
        }
        catch (Exception e) when (e is ObjectDisposedException or SocketException) { }
    }

    /// <summary>PTR с дополнительными SRV и TXT — так отвечает iOS.</summary>
    public static byte[] BuildAnswer(string service, string instance, int port, IReadOnlyDictionary<string, string> text)
    {
        var message = new List<byte> { 0, 0, 0x84, 0, 0, 0, 0, 1, 0, 0, 0, 2 };
        int serviceOffset = message.Count;
        DnsMessage.WriteName(message, service);
        // Имя экземпляра — одна метка, за ней ссылка на имя службы (сжатие DNS).
        var label = Encoding.UTF8.GetBytes(instance);
        byte[] fullName = [(byte)label.Length, .. label, (byte)(0xC0 | serviceOffset >> 8), (byte)serviceOffset];
        AddRecord(message, DnsMessage.Ptr, fullName);

        message.AddRange(fullName);
        var srv = new List<byte> { 0, 0, 0, 0, (byte)(port >> 8), (byte)port };
        DnsMessage.WriteName(srv, "simulator.local");
        AddRecord(message, DnsMessage.Srv, srv);

        message.AddRange(fullName);
        var txt = new List<byte>();
        foreach (var (key, value) in text)
        {
            var pair = Encoding.UTF8.GetBytes($"{key}={value}");
            txt.Add((byte)pair.Length);
            txt.AddRange(pair);
        }
        AddRecord(message, DnsMessage.Txt, txt);
        return message.ToArray();
    }

    private static void AddRecord(List<byte> message, int type, IReadOnlyCollection<byte> body)
    {
        message.AddRange([0, (byte)type, 0, 1, 0, 0, 0, 10, (byte)(body.Count >> 8), (byte)body.Count]);
        message.AddRange(body);
    }

    public void Dispose() => _socket.Dispose();
}
