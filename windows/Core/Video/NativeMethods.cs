using System.Runtime.InteropServices;

namespace PhoneCam.Core.Video;

[StructLayout(LayoutKind.Sequential)]
public unsafe struct NativeFrame
{
    public byte* Y;
    public byte* Uv;
    public int StrideY;
    public int StrideUv;
    public int Width;
    public int Height;
    public long Timestamp;
}

[StructLayout(LayoutKind.Sequential)]
public struct ProcessOptions
{
    public double SrcX, SrcY, SrcWidth, SrcHeight;
    public int DstX, DstY, DstWidth, DstHeight;
    public int FlipHorizontal;
    public int FlipVertical;
    public double Brightness;
    public double Contrast;
    public double Saturation;
}

/// <summary>PhoneCamNative.dll, см. windows/Native/PhoneCamNative.h.</summary>
internal static unsafe partial class NativeMethods
{
    private const string Library = "PhoneCamNative.dll";

    [LibraryImport(Library)]
    public static partial int PcDecoderCreate(int useHardware, out nint decoder);

    [LibraryImport(Library)]
    public static partial void PcDecoderDestroy(nint decoder);

    [LibraryImport(Library)]
    public static partial int PcDecoderFeed(nint decoder, byte* data, int length, long timestamp);

    [LibraryImport(Library)]
    public static partial int PcDecoderReceive(nint decoder, out NativeFrame frame);

    [LibraryImport(Library)]
    public static partial int PcProcessFrame(in NativeFrame source, in ProcessOptions options, byte* output, int width, int height);

    [LibraryImport(Library)]
    public static partial int PcConvertToBgra(byte* nv12, int width, int height, byte* bgra, int bgraWidth, int bgraHeight, int bgraStride);

    [LibraryImport(Library)]
    public static partial nint PcVanishCreate();

    [LibraryImport(Library)]
    public static partial void PcVanishDestroy(nint vanish);

    [LibraryImport(Library)]
    public static partial int PcVanishCapture(nint vanish, in NativeFrame frame);

    [LibraryImport(Library)]
    public static partial float PcVanishLearn(nint vanish, in NativeFrame frame, float* matte, int width, int height,
        float* hands, int handCount);

    [LibraryImport(Library)]
    public static partial int PcVanishRender(nint vanish, in NativeFrame frame, float* matte, int width, int height,
        float* hands, int handCount, int effect, float* options, float progress, uint seed, byte* output);

    [LibraryImport(Library)]
    public static partial int PcFaceCreate(out nint face);

    [LibraryImport(Library)]
    public static partial void PcFaceDestroy(nint face);

    [LibraryImport(Library)]
    public static partial int PcFaceDetect(nint face, in NativeFrame frame, float* box);

    [LibraryImport(Library)]
    public static partial int PcSampleRgb(in NativeFrame frame, float* matrix, float* output, int width, int height, int planar);
}
