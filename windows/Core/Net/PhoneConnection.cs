using System.Buffers.Binary;
using System.Diagnostics;
using PhoneCam.Core.Protocol;

namespace PhoneCam.Core.Net;

public sealed class RejectedException(string reason, string message) : Exception(message)
{
    public string Reason { get; } = reason;
}

/// <summary>Одно соединение с телефоном: handshake, чтение пакетов, heartbeat и оценка часов.</summary>
public sealed class PhoneConnection(Stream stream, string clientId, string clientName) : IAsyncDisposable
{
    private static readonly TimeSpan PingInterval = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly ClockEstimator _clock = new();
    private ulong _lastVideo;
    private long _lastReceived = Stopwatch.GetTimestamp();

    /// <summary>Телефон ждёт подтверждения пользователя.</summary>
    public event Action? ApprovalRequired;
    public event Action<ControlMessage>? Welcomed;
    public event Action<ControlMessage>? StateChanged;
    /// <summary>Видео- и аудиопакеты. Вызывается на потоке чтения.</summary>
    public event Action<Packet>? MediaReceived;

    public ClockEstimator Clock => _clock;

    /// <summary>Работает до разрыва. Возвращает причину закрытия от телефона или null.</summary>
    public async Task<string?> RunAsync(CancellationToken ct)
    {
        await SendAsync(new ControlMessage
        {
            Type = "hello",
            Protocol = ProtocolInfo.Version,
            MinProtocol = ProtocolInfo.MinVersion,
            ClientId = clientId,
            Name = clientName,
            App = "PhoneCam Studio",
        }, ct).ConfigureAwait(false);

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var pings = PingLoopAsync(linked);
        try
        {
            return await ReadLoopAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("Телефон не отвечает");
        }
        finally
        {
            linked.Cancel();
            await pings.ConfigureAwait(false);
        }
    }

    private async Task<string?> ReadLoopAsync(CancellationToken ct)
    {
        var header = new byte[ProtocolInfo.HeaderSize];
        while (await Packet.ReadAsync(stream, header, ct).ConfigureAwait(false) is { } packet)
        {
            Interlocked.Exchange(ref _lastReceived, Stopwatch.GetTimestamp());
            switch (packet.Type)
            {
                case PacketType.VideoFrame:
                    Interlocked.Exchange(ref _lastVideo, packet.Timestamp);
                    MediaReceived?.Invoke(packet);
                    break;
                case PacketType.VideoConfig or PacketType.AudioConfig or PacketType.AudioFrame:
                    MediaReceived?.Invoke(packet);
                    break;
                case PacketType.Heartbeat when (packet.Flags & Packet.FlagPong) != 0 && packet.Payload.Length >= 8:
                    _clock.Add(BinaryPrimitives.ReadUInt64BigEndian(packet.Payload), ClockEstimator.Now, packet.Timestamp);
                    break;
                case PacketType.Control when ControlMessage.Parse(packet.Payload) is { } message:
                    switch (message.Type)
                    {
                        case "pending": ApprovalRequired?.Invoke(); break;
                        case "welcome": Welcomed?.Invoke(message); break;
                        case "state": StateChanged?.Invoke(message); break;
                        case "bye": return message.Reason;
                        case "reject":
                            throw new RejectedException(message.Reason ?? "", message.Message ?? "Телефон отклонил подключение");
                    }
                    break;
            }
        }
        return null;
    }

    private async Task PingLoopAsync(CancellationTokenSource connection)
    {
        try
        {
            using var timer = new PeriodicTimer(PingInterval);
            do
            {
                if (Stopwatch.GetElapsedTime(Interlocked.Read(ref _lastReceived)) > Timeout)
                {
                    connection.Cancel();
                    return;
                }
                var payload = new byte[16];
                BinaryPrimitives.WriteUInt64BigEndian(payload, ClockEstimator.Now);
                BinaryPrimitives.WriteUInt64BigEndian(payload.AsSpan(8), Interlocked.Read(ref _lastVideo));
                await SendAsync(new Packet(PacketType.Heartbeat, 0, ClockEstimator.Now, payload), connection.Token).ConfigureAwait(false);
            } while (await timer.WaitForNextTickAsync(connection.Token).ConfigureAwait(false));
        }
        catch (Exception e) when (e is OperationCanceledException or IOException or ObjectDisposedException)
        {
            // Разрыв обнаружит и сообщит цикл чтения.
        }
    }

    public Task SendAsync(ControlMessage message, CancellationToken ct = default) =>
        SendAsync(new Packet(PacketType.Control, 0, ClockEstimator.Now, message.Encode()), ct);

    private async Task SendAsync(Packet packet, CancellationToken ct)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try { await stream.WriteAsync(packet.Encode(), ct).ConfigureAwait(false); }
        finally { _writeLock.Release(); }
    }

    /// <summary>Прощается и ждёт, пока телефон закроет соединение. Вызывать после завершения RunAsync.</summary>
    public async Task SayGoodbyeAsync()
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
            await SendAsync(new ControlMessage { Type = "bye" }, timeout.Token).ConfigureAwait(false);
            // Если закрыть сокет с непрочитанным видео, Windows отправит RST и телефон потеряет bye.
            var buffer = new byte[65536];
            while (await stream.ReadAsync(buffer, timeout.Token).ConfigureAwait(false) > 0) { }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException) { }
    }

    public ValueTask DisposeAsync() => stream.DisposeAsync();
}

/// <summary>Сопоставляет часы телефона и ПК. Самые точные замеры — с минимальным RTT.</summary>
public sealed class ClockEstimator
{
    private const int Window = 20;
    private readonly Queue<(long Rtt, long Offset)> _samples = new();
    private readonly object _lock = new();

    public static ulong Now => (ulong)(Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency * 1_000_000);

    public void Add(ulong sent, ulong received, ulong phoneTime)
    {
        if (received < sent) return;
        long rtt = (long)(received - sent);
        long offset = (long)phoneTime - (long)(sent + (ulong)rtt / 2);
        lock (_lock)
        {
            _samples.Enqueue((rtt, offset));
            if (_samples.Count > Window) _samples.Dequeue();
        }
    }

    public double? RttMs
    {
        get { lock (_lock) return _samples.Count == 0 ? null : _samples.Min(s => s.Rtt) / 1000.0; }
    }

    /// <summary>Сколько миллисекунд прошло с момента съёмки.</summary>
    public double? AgeMs(ulong phoneTimestamp)
    {
        lock (_lock)
        {
            if (_samples.Count == 0) return null;
            long offset = _samples.MinBy(s => s.Rtt).Offset;
            return Math.Max(0, ((long)Now + offset - (long)phoneTimestamp) / 1000.0);
        }
    }
}
