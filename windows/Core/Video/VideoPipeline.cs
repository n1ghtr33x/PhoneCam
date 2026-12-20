using System.Diagnostics;
using System.Runtime.InteropServices;
using PhoneCam.Core.Protocol;
using PhoneCam.Core.Vanish;

namespace PhoneCam.Core.Video;

public sealed record PipelineStats(double Fps, double? LatencyMs, double DecodeMs, double Mbps, string Decoder, int SourceWidth, int SourceHeight);

/// <summary>Кадр превью. После показа нужно вызвать Dispose, иначе следующий не придёт.</summary>
public sealed class PreviewImage(byte[] pixels, int width, int height, Action release) : IDisposable
{
    public byte[] Pixels { get; } = pixels;
    public int Width { get; } = width;
    public int Height { get; } = height;
    public int Stride => Width * 4;
    public void Dispose() => release();
}

/// <summary>Декодирует видео, применяет обработку и отдаёт кадры виртуальной камере и превью.</summary>
public sealed unsafe class VideoPipeline : IDisposable
{
    private const int MaxQueue = 30;
    private const int PreviewWidth = 1280, PreviewHeight = 720;

    private readonly SharedFrameWriter? _writer;
    private readonly LinkedList<Packet> _queue = new();
    private readonly object _queueLock = new();
    private readonly AutoResetEvent _wake = new(false);
    private readonly Thread _thread;
    private readonly byte[] _preview = new byte[PreviewWidth * PreviewHeight * 4];
    private readonly Action<nint> _render;
    private int _previewBusy;
    private volatile bool _stop;
    private volatile bool _reset;
    private volatile PictureOptions _options = new();
    private DecoderKind _decoderKind;

    private IVideoDecoder? _decoder;
    private IReadOnlyList<Func<IVideoDecoder>> _candidates = DecoderFactory.Candidates(DecoderKind.Auto);
    private int _candidate;
    private int _fedWithoutOutput;
    private VideoConfig? _config;
    private bool _waitKeyframe = true;
    private byte[] _keyframe = [];
    private NativeFrame _source;
    private (int Width, int Height) _sourceSize;
    private PictureOptions _frameOptions = new();

    private long _statsStart = Stopwatch.GetTimestamp();
    private int _statsFrames;
    private long _statsBytes;
    private double _statsDecode;
    private double _statsLatency;
    private int _statsLatencyCount;

    public VideoPipeline(SharedFrameWriter? writer)
    {
        _writer = writer;
        _render = RenderTo;
        _thread = new Thread(Run) { IsBackground = true, Name = "PhoneCam video", Priority = ThreadPriority.AboveNormal };
        _thread.Start();
    }

    // События приходят на потоке обработки.
    public event Action<PreviewImage>? PreviewReady;
    public event Action<PipelineStats>? StatsUpdated;
    /// <summary>Нужен ключевой кадр: очередь переполнилась или декодер перезапущен.</summary>
    public event Action? KeyframeNeeded;
    public event Action<string>? Error;

    /// <summary>Возраст кадра по его метке времени, мс.</summary>
    public Func<ulong, double?>? AgeProvider { get; set; }

    /// <summary>Исчезновение человека; меняет кадр до кропа и цвета.</summary>
    public VanishEngine? Vanish { get; set; }

    /// <summary>Превью не нужно, когда окно свёрнуто.</summary>
    public bool PreviewEnabled { get; set; } = true;

    public PictureOptions Options
    {
        get => _options;
        set => _options = value;
    }

    public DecoderKind DecoderKind
    {
        get => _decoderKind;
        set
        {
            if (_decoderKind == value) return;
            _decoderKind = value;
            _reset = true;
            _wake.Set();
        }
    }

    public void Enqueue(Packet packet)
    {
        bool overflow = false;
        lock (_queueLock)
        {
            if (_queue.Count >= MaxQueue)
            {
                // ПК не успевает: задержка важнее полноты, начинаем со следующего ключевого кадра.
                var config = _queue.LastOrDefault(p => p.Type == PacketType.VideoConfig);
                _queue.Clear();
                if (config is not null) _queue.AddLast(config);
                overflow = true;
            }
            _queue.AddLast(packet);
        }
        if (overflow)
        {
            _reset = true;
            KeyframeNeeded?.Invoke();
        }
        _wake.Set();
    }

    /// <summary>Телефон отключился.</summary>
    public void SignalLost()
    {
        lock (_queueLock) _queue.Clear();
        _reset = true;
        _writer?.SignalLost();
        _wake.Set();
    }

    private void Run()
    {
        while (!_stop)
        {
            _wake.WaitOne();
            while (!_stop && TryDequeue(out var packet, out bool latest))
            {
                try
                {
                    Process(packet, latest);
                }
                catch (Exception e)
                {
                    // Сбой одного декодера не должен останавливать видео: пробуем следующий.
                    Error?.Invoke(e.Message);
                    NextDecoder();
                }
            }
        }
        _decoder?.Dispose();
    }

    private bool TryDequeue(out Packet packet, out bool latest)
    {
        if (_reset)
        {
            _reset = false;
            _candidates = DecoderFactory.Candidates(_decoderKind);
            _candidate = 0;
            ResetDecoder();
            if (_config is not null) KeyframeNeeded?.Invoke();
        }
        lock (_queueLock)
        {
            if (_queue.First is not { } node)
            {
                (packet, latest) = (null!, false);
                return false;
            }
            packet = node.Value;
            _queue.RemoveFirst();
            latest = _queue.Count == 0;
            return true;
        }
    }

    private void Process(Packet packet, bool latest)
    {
        if (packet.Type == PacketType.VideoConfig)
        {
            var config = VideoConfig.Parse(packet.Payload);
            // Новый размер или поворот: чистый декодер надёжнее смены формата на ходу.
            if (_config is null || config.Width != _config.Width || config.Height != _config.Height) ResetDecoder();
            _config = config;
            _waitKeyframe = true;
            return;
        }
        if (packet.Type != PacketType.VideoFrame || _config is null) return;

        bool keyframe = (packet.Flags & Packet.FlagKeyframe) != 0;
        if (_waitKeyframe && !keyframe) return;
        _waitKeyframe = false;

        if (_decoder is null)
        {
            _decoder = CreateDecoder();
            ResetStats(); // запуск декодера не должен портить первые показания
        }
        ReadOnlySpan<byte> data = packet.Payload;
        if (keyframe)
        {
            int size = _config.ParameterSets.Length + packet.Payload.Length;
            if (_keyframe.Length < size) _keyframe = new byte[size * 3 / 2];
            _config.ParameterSets.CopyTo(_keyframe, 0);
            packet.Payload.CopyTo(_keyframe, _config.ParameterSets.Length);
            data = _keyframe.AsSpan(0, size);
        }

        long start = Stopwatch.GetTimestamp();
        _decoder.Feed(data, packet.Timestamp);
        _statsBytes += packet.Payload.Length;
        _fedWithoutOutput++;
        while (_decoder.TryReceive(out var frame))
        {
            _fedWithoutOutput = 0;
            _statsDecode += Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            _statsFrames++;
            // Если в очереди уже есть кадры новее, этот только декодируется.
            if (latest) Output(frame);
            start = Stopwatch.GetTimestamp();
        }
        if (_fedWithoutOutput > 30) throw new InvalidOperationException($"{_decoder.Name}: декодер не выдаёт кадры");
        UpdateStats();
    }

    private void Output(in NativeFrame frame)
    {
        _sourceSize = (frame.Width, frame.Height);
        _source = Vanish?.Process(frame) ?? frame;
        // Интерфейс может сменить настройки в любой момент, поэтому на весь кадр берём один снимок.
        var options = _frameOptions = _options;
        if (_writer is not null) _writer.Write(options.OutputWidth, options.OutputHeight, _render);
        else fixed (byte* scratch = new byte[options.OutputWidth * options.OutputHeight * 3 / 2]) RenderTo((nint)scratch);
        if (AgeProvider?.Invoke((ulong)frame.Timestamp) is { } age)
        {
            _statsLatency += age;
            _statsLatencyCount++;
        }
    }

    private void RenderTo(nint output)
    {
        var options = _frameOptions;
        var layout = FrameLayout.Compute(_source.Width, _source.Height, options);
        Marshal.ThrowExceptionForHR(NativeMethods.PcProcessFrame(_source, layout, (byte*)output, options.OutputWidth, options.OutputHeight));
        if (!PreviewEnabled || PreviewReady is not { } ready || Interlocked.CompareExchange(ref _previewBusy, 1, 0) != 0) return;
        fixed (byte* target = _preview)
            NativeMethods.PcConvertToBgra((byte*)output, options.OutputWidth, options.OutputHeight, target,
                PreviewWidth, PreviewHeight, PreviewWidth * 4);
        ready(new PreviewImage(_preview, PreviewWidth, PreviewHeight, () => Volatile.Write(ref _previewBusy, 0)));
    }

    private IVideoDecoder CreateDecoder()
    {
        Exception? last = null;
        for (; _candidate < _candidates.Count; _candidate++)
        {
            try { return _candidates[_candidate](); }
            catch (Exception e) { last = e; }
        }
        _candidate = 0;
        throw new InvalidOperationException("Не удалось запустить ни один декодер H.264", last);
    }

    private void NextDecoder()
    {
        ResetDecoder();
        _candidate = (_candidate + 1) % _candidates.Count;
        KeyframeNeeded?.Invoke();
    }

    private void ResetDecoder()
    {
        _decoder?.Dispose();
        _decoder = null;
        _waitKeyframe = true;
        _fedWithoutOutput = 0;
        ResetStats();
    }

    private void UpdateStats()
    {
        double seconds = Stopwatch.GetElapsedTime(_statsStart).TotalSeconds;
        if (seconds < 1) return;
        StatsUpdated?.Invoke(new PipelineStats(
            _statsFrames / seconds,
            _statsLatencyCount > 0 ? _statsLatency / _statsLatencyCount : null,
            _statsFrames > 0 ? _statsDecode / _statsFrames : 0,
            _statsBytes * 8 / seconds / 1_000_000,
            _decoder?.Name ?? "",
            _sourceSize.Width, _sourceSize.Height));
        ResetStats();
    }

    private void ResetStats()
    {
        _statsStart = Stopwatch.GetTimestamp();
        _statsFrames = 0;
        _statsBytes = 0;
        _statsDecode = _statsLatency = 0;
        _statsLatencyCount = 0;
    }

    public void Dispose()
    {
        _stop = true;
        _wake.Set();
        _thread.Join();
        _wake.Dispose();
    }
}
