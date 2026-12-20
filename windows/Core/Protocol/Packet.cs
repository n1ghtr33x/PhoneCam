using System.Buffers.Binary;

namespace PhoneCam.Core.Protocol;

/// <summary>Константы из /protocol/PROTOCOL.md.</summary>
public static class ProtocolInfo
{
    public const int Version = 1;
    public const int MinVersion = 1;
    public const int Port = 47800;
    public const string ServiceType = "_phonecam._tcp.local";
    public const int HeaderSize = 18;
    public const int MaxPayload = 16 * 1024 * 1024;
    public static ReadOnlySpan<byte> Magic => "PCAM"u8;
}

public enum PacketType : byte
{
    VideoConfig = 1,
    VideoFrame = 2,
    AudioConfig = 3,
    AudioFrame = 4,
    Control = 5,
    Heartbeat = 6,
}

public sealed record Packet(PacketType Type, byte Flags, ulong Timestamp, byte[] Payload)
{
    public const byte FlagKeyframe = 1;
    public const byte FlagPong = 1;

    public byte[] Encode()
    {
        var data = new byte[ProtocolInfo.HeaderSize + Payload.Length];
        ProtocolInfo.Magic.CopyTo(data);
        data[4] = (byte)Type;
        data[5] = Flags;
        BinaryPrimitives.WriteUInt64BigEndian(data.AsSpan(6), Timestamp);
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(14), (uint)Payload.Length);
        Payload.CopyTo(data, ProtocolInfo.HeaderSize);
        return data;
    }

    /// <summary>Читает один пакет; null — поток закрыт на границе пакета.</summary>
    public static async Task<Packet?> ReadAsync(Stream stream, byte[] header, CancellationToken ct)
    {
        int first = await stream.ReadAsync(header.AsMemory(0, ProtocolInfo.HeaderSize), ct).ConfigureAwait(false);
        if (first == 0) return null;
        if (first < ProtocolInfo.HeaderSize)
            await stream.ReadExactlyAsync(header.AsMemory(first, ProtocolInfo.HeaderSize - first), ct).ConfigureAwait(false);
        if (!header.AsSpan(0, 4).SequenceEqual(ProtocolInfo.Magic))
            throw new InvalidDataException("Неверная сигнатура пакета");
        uint length = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(14));
        if (length > ProtocolInfo.MaxPayload)
            throw new InvalidDataException($"Слишком большой пакет: {length} байт");
        var payload = length == 0 ? [] : GC.AllocateUninitializedArray<byte>((int)length);
        await stream.ReadExactlyAsync(payload, ct).ConfigureAwait(false);
        return new Packet((PacketType)header[4], header[5], BinaryPrimitives.ReadUInt64BigEndian(header.AsSpan(6)), payload);
    }
}

public sealed record VideoConfig(int Width, int Height, int Fps, byte[] ParameterSets)
{
    public static VideoConfig Parse(ReadOnlySpan<byte> data)
    {
        if (data.Length < 7 || data[0] != 1) throw new InvalidDataException("Неизвестный видеокодек");
        return new VideoConfig(BinaryPrimitives.ReadUInt16BigEndian(data[1..]),
            BinaryPrimitives.ReadUInt16BigEndian(data[3..]), data[5], data[6..].ToArray());
    }

    public byte[] Encode()
    {
        var data = new byte[6 + ParameterSets.Length];
        data[0] = 1;
        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(1), (ushort)Width);
        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(3), (ushort)Height);
        data[5] = (byte)Fps;
        ParameterSets.CopyTo(data, 6);
        return data;
    }
}

public sealed record AudioConfig(int Channels, int SampleRate)
{
    public static AudioConfig Parse(ReadOnlySpan<byte> data)
    {
        if (data.Length < 6 || data[0] != 1) throw new InvalidDataException("Неизвестный аудиокодек");
        var config = new AudioConfig(data[1], (int)BinaryPrimitives.ReadUInt32BigEndian(data[2..]));
        if (config.Channels is < 1 or > 8 || config.SampleRate is < 8000 or > 192000)
            throw new InvalidDataException("Неверный формат звука");
        return config;
    }

    public byte[] Encode()
    {
        var data = new byte[6];
        data[0] = 1;
        data[1] = (byte)Channels;
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(2), (uint)SampleRate);
        return data;
    }
}
