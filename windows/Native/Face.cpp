// Поиск лица встроенным в Windows распознавателем (Windows.Media.FaceAnalysis).
#include "PhoneCamNative.h"

#include <windows.h>

#pragma warning(push, 3)
#include <winrt/Windows.Foundation.Collections.h>
#include <winrt/Windows.Foundation.h>
#include <winrt/Windows.Graphics.Imaging.h>
#include <winrt/Windows.Media.FaceAnalysis.h>
#include <winrt/Windows.Storage.Streams.h>
#pragma warning(pop)

#include <algorithm>
#include <memory>

using namespace winrt::Windows::Graphics::Imaging;
using namespace winrt::Windows::Media::FaceAnalysis;
using winrt::Windows::Storage::Streams::Buffer;

namespace {

struct Detector {
    FaceDetector detector{nullptr};
};

}  // namespace

PC_API int32_t PcFaceCreate(void** face) {
    if (!face) return E_POINTER;
    *face = nullptr;
    try {
        if (!FaceDetector::IsSupported()) return E_NOTIMPL;
        auto created = std::make_unique<Detector>();
        created->detector = FaceDetector::CreateAsync().get();
        *face = created.release();
        return S_OK;
    } catch (...) {
        return winrt::to_hresult();
    }
}

PC_API void PcFaceDestroy(void* face) { delete static_cast<Detector*>(face); }

PC_API int32_t PcFaceDetect(void* face, const PcFrame* frame, float* box) {
    if (!face || !frame || !frame->y || !box || frame->width < 64 || frame->height < 64) return E_INVALIDARG;
    try {
        const int step = std::max(1, std::max(frame->width, frame->height) / 640);
        const int width = frame->width / step, height = frame->height / step;
        Buffer pixels(uint32_t(width) * height);
        pixels.Length(pixels.Capacity());
        uint8_t* out = pixels.data();
        for (int y = 0; y < height; ++y) {
            const uint8_t* row = frame->y + size_t(y) * step * frame->strideY;
            for (int x = 0; x < width; ++x) *out++ = row[x * step];
        }
        const auto bitmap = SoftwareBitmap::CreateCopyFromBuffer(pixels, BitmapPixelFormat::Gray8, width, height);
        // Если людей несколько, хозяин камеры — самое крупное лицо.
        BitmapBounds best{};
        for (const DetectedFace& found : static_cast<Detector*>(face)->detector.DetectFacesAsync(bitmap).get())
            if (found.FaceBox().Width > best.Width) best = found.FaceBox();
        if (!best.Width) return S_FALSE;
        box[0] = float(best.X) / width;
        box[1] = float(best.Y) / height;
        box[2] = float(best.Width) / width;
        box[3] = float(best.Height) / height;
        return S_OK;
    } catch (...) {
        return winrt::to_hresult();
    }
}
