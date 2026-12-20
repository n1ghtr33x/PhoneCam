using System.Runtime.InteropServices;
using PhoneCam.Core.Video;

namespace PhoneCam.Core.Vanish;

public interface IFaceFinder : IDisposable
{
    FaceBox? Find(in NativeFrame frame);
}

/// <summary>Распознаватель лиц, встроенный в Windows. Без него «грудь» определяется по середине кадра.</summary>
public sealed unsafe class FaceFinder : IFaceFinder
{
    private nint _handle;

    public FaceFinder() => Marshal.ThrowExceptionForHR(NativeMethods.PcFaceCreate(out _handle));

    public FaceBox? Find(in NativeFrame frame)
    {
        ObjectDisposedException.ThrowIf(_handle == 0, this);
        float* box = stackalloc float[4];
        int hr = NativeMethods.PcFaceDetect(_handle, frame, box);
        Marshal.ThrowExceptionForHR(hr);
        return hr == 0 ? new FaceBox(box[0], box[1], box[2], box[3]) : null;
    }

    public void Dispose()
    {
        if (_handle != 0) NativeMethods.PcFaceDestroy(_handle);
        _handle = 0;
    }
}
