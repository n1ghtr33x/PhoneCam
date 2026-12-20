using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using FFmpeg.AutoGen;
using PhoneCam.Core.Protocol;

namespace PhoneCam.PhoneSim;

/// <summary>
/// Кодирует тестовую картинку так же, как iPhone: H.264 без B-кадров, SPS/PPS отдельно.
/// Четверти кадра имеют известную яркость, по нижнему краю бежит белый квадрат.
/// </summary>
public sealed unsafe class TestEncoder : IDisposable
{
    public const byte TopLeft = 50, TopRight = 100, BottomLeft = 150, BottomRight = 200;
    public const byte ChromaU = 100, ChromaV = 150;

    private AVCodecContext* _context;
    private AVFrame* _frame;
    private AVPacket* _packet;
    private long _index;
    private bool _forceKeyframe = true;

    static TestEncoder()
    {
        ffmpeg.RootPath = AppContext.BaseDirectory;
        ffmpeg.av_log_set_level(ffmpeg.AV_LOG_ERROR);
    }

    public TestEncoder(int width, int height, int fps, int keyframeInterval = 60)
    {
        (Width, Height, Fps) = (width, height, fps);
        var codec = ffmpeg.avcodec_find_encoder_by_name("libx264");
        if (codec == null) throw new NotSupportedException("В сборке FFmpeg нет libx264");
        _context = ffmpeg.avcodec_alloc_context3(codec);
        _context->width = width;
        _context->height = height;
        _context->pix_fmt = AVPixelFormat.AV_PIX_FMT_YUV420P;
        _context->time_base = new AVRational { num = 1, den = fps };
        _context->framerate = new AVRational { num = fps, den = 1 };
        _context->gop_size = keyframeInterval;
        _context->max_b_frames = 0;
        _context->bit_rate = 8_000_000;
        AVDictionary* options = null;
        ffmpeg.av_dict_set(&options, "preset", "ultrafast", 0);
        ffmpeg.av_dict_set(&options, "tune", "zerolatency", 0);
        ffmpeg.av_dict_set(&options, "x264-params", "slices=1:sliced-threads=0:threads=1", 0);
        int result = ffmpeg.avcodec_open2(_context, codec, &options);
        ffmpeg.av_dict_free(&options);
        if (result < 0) throw new InvalidOperationException($"avcodec_open2: {result}");
        _packet = ffmpeg.av_packet_alloc();
        _frame = ffmpeg.av_frame_alloc();
        _frame->format = (int)AVPixelFormat.AV_PIX_FMT_YUV420P;
        _frame->width = width;
        _frame->height = height;
        ffmpeg.av_frame_get_buffer(_frame, 0);
    }

    /// <summary>Картинка вместо тестовых четвертей, растягивается на весь кадр.</summary>
    public static string? ImagePath { get; set; }

    private byte[]? _image;

    /// <summary>Готовый кадр YUV 4:2:0 размером с кодер; важнее картинки и четвертей.</summary>
    public byte[]? NextFrame { get; set; }

    public int Width { get; }
    public int Height { get; }
    public int Fps { get; }
    /// <summary>SPS и PPS в Annex B, известны после первого кадра.</summary>
    public byte[] ParameterSets { get; private set; } = [];

    public VideoConfig Config => new(Width, Height, Fps, ParameterSets);

    public void RequestKeyframe() => _forceKeyframe = true;

    public (byte[] Data, bool Keyframe) Encode()
    {
        ffmpeg.av_frame_make_writable(_frame);
        Draw();
        _frame->pts = _index++;
        _frame->pict_type = _forceKeyframe ? AVPictureType.AV_PICTURE_TYPE_I : AVPictureType.AV_PICTURE_TYPE_NONE;
        _forceKeyframe = false;
        if (ffmpeg.avcodec_send_frame(_context, _frame) < 0) throw new InvalidOperationException("avcodec_send_frame");
        if (ffmpeg.avcodec_receive_packet(_context, _packet) < 0) throw new InvalidOperationException("Кодер задержал кадр");
        var data = new Span<byte>(_packet->data, _packet->size).ToArray();
        bool keyframe = (_packet->flags & ffmpeg.AV_PKT_FLAG_KEY) != 0;
        ffmpeg.av_packet_unref(_packet);

        var frame = new List<byte>(data.Length);
        var sets = new List<byte>();
        foreach (var range in SplitNals(data))
        {
            int type = data[range.Start.Value] & 0x1F;
            var target = type is 7 or 8 ? sets : type is 1 or 5 ? frame : null;
            target?.AddRange([0, 0, 0, 1]);
            target?.AddRange(data[range]);
        }
        if (sets.Count > 0) ParameterSets = sets.ToArray();
        return (frame.ToArray(), keyframe);
    }

    private void Draw()
    {
        if (NextFrame is { } planes)
        {
            int at = 0;
            for (uint plane = 0; plane < 3; plane++)
            {
                int w = plane == 0 ? Width : Width / 2, h = plane == 0 ? Height : Height / 2;
                for (int y = 0; y < h; y++, at += w)
                    planes.AsSpan(at, w).CopyTo(new Span<byte>(_frame->data[plane] + y * _frame->linesize[plane], w));
            }
            return;
        }
        if (ImagePath is not null)
        {
            DrawImage(_image ??= LoadImage(ImagePath));
            return;
        }
        for (int y = 0; y < Height; y++)
        {
            var row = new Span<byte>(_frame->data[0] + y * _frame->linesize[0], Width);
            bool top = y < Height / 2;
            row[..(Width / 2)].Fill(top ? TopLeft : BottomLeft);
            row[(Width / 2)..].Fill(top ? TopRight : BottomRight);
        }
        int size = Height / 16, x0 = (int)(_index * 8 % (Width - size));
        for (int y = Height - size; y < Height; y++)
            new Span<byte>(_frame->data[0] + y * _frame->linesize[0] + x0, size).Fill(235);
        for (int y = 0; y < Height / 2; y++)
        {
            new Span<byte>(_frame->data[1] + y * _frame->linesize[1], Width / 2).Fill(ChromaU);
            new Span<byte>(_frame->data[2] + y * _frame->linesize[2], Width / 2).Fill(ChromaV);
        }
    }

    private byte[] LoadImage(string path)
    {
        var image = new BitmapImage(new Uri(Path.GetFullPath(path)));
        var scaled = new TransformedBitmap(image, new ScaleTransform((double)Width / image.PixelWidth, (double)Height / image.PixelHeight));
        var pixels = new byte[Width * Height * 4];
        new FormatConvertedBitmap(scaled, PixelFormats.Bgr32, null, 0).CopyPixels(pixels, Width * 4, 0);
        return pixels;
    }

    /// <summary>BGRA → YUV 4:2:0, BT.709 limited.</summary>
    private void DrawImage(byte[] pixels)
    {
        for (int y = 0; y < Height; y++)
            for (int x = 0; x < Width; x++)
            {
                int i = (y * Width + x) * 4;
                double b = pixels[i] / 255.0, g = pixels[i + 1] / 255.0, r = pixels[i + 2] / 255.0;
                double luma = 0.2126 * r + 0.7152 * g + 0.0722 * b;
                _frame->data[0][y * _frame->linesize[0] + x] = (byte)(16.5 + 219 * luma);
                if ((x | y) % 2 != 0) continue;
                _frame->data[1][y / 2 * _frame->linesize[1] + x / 2] = (byte)(128.5 + 224 * (b - luma) / 1.8556);
                _frame->data[2][y / 2 * _frame->linesize[2] + x / 2] = (byte)(128.5 + 224 * (r - luma) / 1.5748);
            }
    }

    private static List<Range> SplitNals(byte[] data)
    {
        var starts = new List<(int Code, int Body)>();
        for (int i = 0; i + 2 < data.Length; i++)
        {
            if (data[i] != 0 || data[i + 1] != 0 || data[i + 2] != 1) continue;
            starts.Add((i > 0 && data[i - 1] == 0 ? i - 1 : i, i + 3));
            i += 2;
        }
        return starts.Select((s, i) => s.Body..(i + 1 < starts.Count ? starts[i + 1].Code : data.Length)).ToList();
    }

    public void Dispose()
    {
        fixed (AVCodecContext** context = &_context) ffmpeg.avcodec_free_context(context);
        fixed (AVFrame** frame = &_frame) ffmpeg.av_frame_free(frame);
        fixed (AVPacket** packet = &_packet) ffmpeg.av_packet_free(packet);
    }
}
