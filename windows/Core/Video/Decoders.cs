using System.Runtime.InteropServices;
using FFmpeg.AutoGen;

namespace PhoneCam.Core.Video;

public enum DecoderKind { Auto, Hardware, Software, FFmpeg }

/// <summary>Декодер H.264. Используется с одного потока.</summary>
public interface IVideoDecoder : IDisposable
{
    string Name { get; }

    /// <summary>Принимает один кадр в Annex B.</summary>
    void Feed(ReadOnlySpan<byte> data, ulong timestamp);

    /// <summary>Отдаёт готовый кадр NV12. Указатели действуют до следующего вызова.</summary>
    bool TryReceive(out NativeFrame frame);
}

public static class DecoderFactory
{
    /// <summary>Варианты в порядке предпочтения: следующий берётся, если предыдущий не справился.</summary>
    public static IReadOnlyList<Func<IVideoDecoder>> Candidates(DecoderKind kind) => kind switch
    {
        DecoderKind.Hardware => [() => new MediaFoundationDecoder(true)],
        DecoderKind.Software => [() => new MediaFoundationDecoder(false)],
        DecoderKind.FFmpeg => [() => new FFmpegDecoder()],
        _ => [() => new MediaFoundationDecoder(true), () => new FFmpegDecoder(), () => new MediaFoundationDecoder(false)],
    };
}

public sealed unsafe class MediaFoundationDecoder : IVideoDecoder
{
    private nint _handle;

    public MediaFoundationDecoder(bool hardware)
    {
        Name = hardware ? "Media Foundation (GPU)" : "Media Foundation (CPU)";
        Marshal.ThrowExceptionForHR(NativeMethods.PcDecoderCreate(hardware ? 1 : 0, out _handle));
    }

    public string Name { get; }

    public void Feed(ReadOnlySpan<byte> data, ulong timestamp)
    {
        ObjectDisposedException.ThrowIf(_handle == 0, this);
        fixed (byte* pointer = data)
            Marshal.ThrowExceptionForHR(NativeMethods.PcDecoderFeed(_handle, pointer, data.Length, (long)timestamp));
    }

    public bool TryReceive(out NativeFrame frame)
    {
        ObjectDisposedException.ThrowIf(_handle == 0, this);
        int hr = NativeMethods.PcDecoderReceive(_handle, out frame);
        Marshal.ThrowExceptionForHR(hr);
        return hr == 0;
    }

    public void Dispose()
    {
        if (_handle != 0) NativeMethods.PcDecoderDestroy(_handle);
        _handle = 0;
    }
}

/// <summary>Программный декодер для систем без Media Foundation (Windows N) и проблемных драйверов.</summary>
public sealed unsafe class FFmpegDecoder : IVideoDecoder
{
    private AVCodecContext* _context;
    private AVFrame* _frame;
    private AVPacket* _packet;
    private byte[] _uv = [];
    private GCHandle _uvPin;

    static FFmpegDecoder()
    {
        ffmpeg.RootPath = AppContext.BaseDirectory;
        ffmpeg.av_log_set_level(ffmpeg.AV_LOG_ERROR);
    }

    public FFmpegDecoder()
    {
        var codec = ffmpeg.avcodec_find_decoder(AVCodecID.AV_CODEC_ID_H264);
        if (codec == null) throw new NotSupportedException("В FFmpeg нет декодера H.264");
        _context = ffmpeg.avcodec_alloc_context3(codec);
        _context->flags |= ffmpeg.AV_CODEC_FLAG_LOW_DELAY;
        // Покадровая многопоточность задерживает вывод, а по слайсам — нет.
        _context->thread_type = ffmpeg.FF_THREAD_SLICE;
        _context->thread_count = Math.Min(Environment.ProcessorCount, 8);
        _frame = ffmpeg.av_frame_alloc();
        _packet = ffmpeg.av_packet_alloc();
        try { Check(ffmpeg.avcodec_open2(_context, codec, null)); }
        catch
        {
            Dispose();
            throw;
        }
    }

    public string Name => "FFmpeg (CPU)";

    public void Feed(ReadOnlySpan<byte> data, ulong timestamp)
    {
        ObjectDisposedException.ThrowIf(_context == null, this);
        Check(ffmpeg.av_new_packet(_packet, data.Length));
        data.CopyTo(new Span<byte>(_packet->data, data.Length));
        _packet->pts = (long)timestamp;
        int result = ffmpeg.avcodec_send_packet(_context, _packet);
        ffmpeg.av_packet_unref(_packet);
        Check(result);
    }

    public bool TryReceive(out NativeFrame frame)
    {
        ObjectDisposedException.ThrowIf(_context == null, this);
        frame = default;
        int result = ffmpeg.avcodec_receive_frame(_context, _frame);
        if (result == ffmpeg.AVERROR(ffmpeg.EAGAIN) || result == ffmpeg.AVERROR_EOF) return false;
        Check(result);
        if ((AVPixelFormat)_frame->format is not (AVPixelFormat.AV_PIX_FMT_YUV420P or AVPixelFormat.AV_PIX_FMT_YUVJ420P))
            throw new NotSupportedException("Неожиданный формат пикселей");

        int width = _frame->width & ~1, height = _frame->height & ~1;
        InterleaveChroma(width, height);
        frame = new NativeFrame
        {
            Y = _frame->data[0],
            StrideY = _frame->linesize[0],
            Uv = (byte*)_uvPin.AddrOfPinnedObject(),
            StrideUv = width,
            Width = width,
            Height = height,
            Timestamp = _frame->pts,
        };
        return true;
    }

    private void InterleaveChroma(int width, int height)
    {
        int size = width * height / 2;
        if (_uv.Length != size)
        {
            if (_uvPin.IsAllocated) _uvPin.Free();
            _uv = new byte[size];
            _uvPin = GCHandle.Alloc(_uv, GCHandleType.Pinned);
        }
        byte* target = (byte*)_uvPin.AddrOfPinnedObject();
        for (int row = 0; row < height / 2; row++)
        {
            byte* u = _frame->data[1] + row * _frame->linesize[1];
            byte* v = _frame->data[2] + row * _frame->linesize[2];
            for (int x = 0; x < width / 2; x++)
            {
                *target++ = u[x];
                *target++ = v[x];
            }
        }
    }

    private static void Check(int result)
    {
        if (result >= 0) return;
        var buffer = stackalloc byte[256];
        ffmpeg.av_strerror(result, buffer, 256);
        throw new InvalidOperationException("FFmpeg: " + Marshal.PtrToStringUTF8((nint)buffer));
    }

    public void Dispose()
    {
        fixed (AVCodecContext** context = &_context) ffmpeg.avcodec_free_context(context);
        fixed (AVFrame** frame = &_frame) ffmpeg.av_frame_free(frame);
        fixed (AVPacket** packet = &_packet) ffmpeg.av_packet_free(packet);
        if (_uvPin.IsAllocated) _uvPin.Free();
        _uv = [];
    }
}
