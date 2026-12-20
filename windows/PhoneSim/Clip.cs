using FFmpeg.AutoGen;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace PhoneCam.PhoneSim;

/// <summary>
/// Короткий ролик вместо тестовой картинки: кадры YUV 4:2:0 и звук 48 кГц. Проигрывается по кругу,
/// между повторами несколько секунд держится последний кадр.
/// </summary>
public sealed unsafe class Clip
{
    private const double PauseMs = 2500;
    private readonly List<(double Time, byte[] Pixels)> _frames = [];
    private readonly float[] _audio;

    public Clip(string path)
    {
        ffmpeg.RootPath = AppContext.BaseDirectory;
        ReadFrames(path);
        _audio = ReadAudio(path);
        DurationMs = Math.Max(_frames[^1].Time + 33, _audio.Length / 48.0);
    }

    public int Width { get; private set; }
    public int Height { get; private set; }
    public double DurationMs { get; }
    private double LoopMs => DurationMs + PauseMs;

    public byte[] FrameAt(double ms)
    {
        double t = ms % LoopMs;
        int index = _frames.FindLastIndex(f => f.Time <= t);
        return _frames[Math.Max(index, 0)].Pixels;
    }

    /// <summary>PCM s16le моно за промежуток; вне ролика — тишина.</summary>
    public byte[] AudioBetween(double fromMs, double toMs)
    {
        long from = (long)(fromMs * 48), to = (long)(toMs * 48), loop = (long)(LoopMs * 48);
        var data = new byte[(to - from) * 2];
        for (long i = from; i < to; i++)
        {
            long at = i % loop;
            float value = i >= 0 && at < _audio.Length ? _audio[at] : 0;
            BitConverter.TryWriteBytes(data.AsSpan((int)(i - from) * 2), (short)(Math.Clamp(value, -1, 1) * 32767));
        }
        return data;
    }

    private static float[] ReadAudio(string path)
    {
        using var reader = new MediaFoundationReader(path);
        ISampleProvider source = reader.ToSampleProvider();
        if (source.WaveFormat.Channels == 2) source = new StereoToMonoSampleProvider(source);
        if (source.WaveFormat.SampleRate != 48000) source = new WdlResamplingSampleProvider(source, 48000);
        var samples = new List<float>();
        var buffer = new float[48000];
        for (int read; (read = source.Read(buffer, 0, buffer.Length)) > 0;) samples.AddRange(buffer.AsSpan(0, read));
        return samples.ToArray();
    }

    private void ReadFrames(string path)
    {
        AVFormatContext* format = null;
        if (ffmpeg.avformat_open_input(&format, path, null, null) < 0) throw new ArgumentException($"Не удалось открыть {path}");
        ffmpeg.avformat_find_stream_info(format, null);
        AVCodec* codec = null;
        int index = ffmpeg.av_find_best_stream(format, AVMediaType.AVMEDIA_TYPE_VIDEO, -1, -1, &codec, 0);
        if (index < 0) throw new ArgumentException("В файле нет видео");
        var timeBase = format->streams[index]->time_base;
        var context = ffmpeg.avcodec_alloc_context3(codec);
        ffmpeg.avcodec_parameters_to_context(context, format->streams[index]->codecpar);
        ffmpeg.avcodec_open2(context, codec, null);
        var packet = ffmpeg.av_packet_alloc();
        var frame = ffmpeg.av_frame_alloc();
        bool more = true;
        while (more)
        {
            more = ffmpeg.av_read_frame(format, packet) >= 0;
            if (more && packet->stream_index != index)
            {
                ffmpeg.av_packet_unref(packet);
                continue;
            }
            ffmpeg.avcodec_send_packet(context, more ? packet : null);
            ffmpeg.av_packet_unref(packet);
            while (ffmpeg.avcodec_receive_frame(context, frame) >= 0)
            {
                if ((AVPixelFormat)frame->format is not (AVPixelFormat.AV_PIX_FMT_YUV420P or AVPixelFormat.AV_PIX_FMT_YUVJ420P))
                    throw new ArgumentException("Нужен ролик H.264 с YUV 4:2:0");
                (Width, Height) = (frame->width & ~1, frame->height & ~1);
                var pixels = new byte[Width * Height * 3 / 2];
                int at = 0;
                for (uint plane = 0; plane < 3; plane++)
                {
                    int w = plane == 0 ? Width : Width / 2, h = plane == 0 ? Height : Height / 2;
                    for (int y = 0; y < h; y++, at += w)
                        new Span<byte>(frame->data[plane] + y * frame->linesize[plane], w).CopyTo(pixels.AsSpan(at));
                }
                _frames.Add((frame->best_effort_timestamp * 1000.0 * timeBase.num / timeBase.den, pixels));
            }
        }
        ffmpeg.av_frame_free(&frame);
        ffmpeg.av_packet_free(&packet);
        ffmpeg.avcodec_free_context(&context);
        ffmpeg.avformat_close_input(&format);
        if (_frames.Count == 0) throw new ArgumentException("В файле нет кадров");
    }
}
