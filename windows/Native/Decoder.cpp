#include "PhoneCamNative.h"

#include <windows.h>
#include <codecapi.h>
#include <d3d11_4.h>
#include <mfapi.h>
#include <mferror.h>
#include <mfidl.h>
#include <mftransform.h>
#include <strmif.h>
#include <wmcodecdsp.h>
#include <wrl/client.h>

#include <algorithm>
#include <new>
#include <vector>

using Microsoft::WRL::ComPtr;

#define RETURN_IF_FAILED(expression)      \
    do {                                  \
        const HRESULT hr_ = (expression); \
        if (FAILED(hr_)) return hr_;      \
    } while (false)

namespace {

class Decoder {
public:
    ~Decoder() {
        transform_.Reset();
        manager_.Reset();
        if (started_) MFShutdown();
        if (com_) CoUninitialize();
    }

    HRESULT Initialize(bool hardware) {
        com_ = SUCCEEDED(CoInitializeEx(nullptr, COINIT_MULTITHREADED));
        RETURN_IF_FAILED(MFStartup(MF_VERSION, MFSTARTUP_LITE));
        started_ = true;
        RETURN_IF_FAILED(
            CoCreateInstance(CLSID_CMSH264DecoderMFT, nullptr, CLSCTX_INPROC_SERVER, IID_PPV_ARGS(&transform_)));

        ComPtr<IMFAttributes> attributes;
        if (SUCCEEDED(transform_->GetAttributes(&attributes))) {
            attributes->SetUINT32(MF_LOW_LATENCY, TRUE);
            if (hardware) RETURN_IF_FAILED(EnableD3D(attributes.Get()));
        } else if (hardware) {
            return E_NOTIMPL;
        }
        // Без этого декодер копит кадры на случай перестановки B-кадров.
        ComPtr<ICodecAPI> codec;
        if (SUCCEEDED(transform_.As(&codec))) {
            VARIANT value;
            VariantInit(&value);
            value.vt = VT_BOOL;
            value.boolVal = VARIANT_TRUE;
            if (FAILED(codec->SetValue(&CODECAPI_AVLowLatencyMode, &value))) {
                value.vt = VT_UI4;
                value.ulVal = 1;
                codec->SetValue(&CODECAPI_AVLowLatencyMode, &value);
            }
        }

        ComPtr<IMFMediaType> input;
        RETURN_IF_FAILED(MFCreateMediaType(&input));
        RETURN_IF_FAILED(input->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video));
        RETURN_IF_FAILED(input->SetGUID(MF_MT_SUBTYPE, MFVideoFormat_H264));
        RETURN_IF_FAILED(input->SetUINT32(MF_MT_INTERLACE_MODE, MFVideoInterlace_Progressive));
        RETURN_IF_FAILED(transform_->SetInputType(0, input.Get(), 0));
        RETURN_IF_FAILED(SelectOutput());
        RETURN_IF_FAILED(transform_->ProcessMessage(MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, 0));
        return transform_->ProcessMessage(MFT_MESSAGE_NOTIFY_START_OF_STREAM, 0);
    }

    HRESULT Feed(const uint8_t* data, DWORD length, int64_t timestamp) {
        ComPtr<IMFMediaBuffer> buffer;
        RETURN_IF_FAILED(MFCreateMemoryBuffer(length, &buffer));
        BYTE* target = nullptr;
        RETURN_IF_FAILED(buffer->Lock(&target, nullptr, nullptr));
        memcpy(target, data, length);
        buffer->Unlock();
        RETURN_IF_FAILED(buffer->SetCurrentLength(length));
        ComPtr<IMFSample> sample;
        RETURN_IF_FAILED(MFCreateSample(&sample));
        RETURN_IF_FAILED(sample->AddBuffer(buffer.Get()));
        RETURN_IF_FAILED(sample->SetSampleTime(timestamp));
        return transform_->ProcessInput(0, sample.Get(), 0);
    }

    HRESULT Receive(PcFrame* frame) {
        for (int attempt = 0; attempt < 4; ++attempt) {
            MFT_OUTPUT_STREAM_INFO info = {};
            RETURN_IF_FAILED(transform_->GetOutputStreamInfo(0, &info));
            MFT_OUTPUT_DATA_BUFFER output = {};
            ComPtr<IMFSample> own;
            if (!(info.dwFlags & (MFT_OUTPUT_STREAM_PROVIDES_SAMPLES | MFT_OUTPUT_STREAM_CAN_PROVIDE_SAMPLES))) {
                ComPtr<IMFMediaBuffer> buffer;
                RETURN_IF_FAILED(MFCreateSample(&own));
                RETURN_IF_FAILED(MFCreateAlignedMemoryBuffer(info.cbSize, MF_16_BYTE_ALIGNMENT, &buffer));
                RETURN_IF_FAILED(own->AddBuffer(buffer.Get()));
                output.pSample = own.Get();
            }
            DWORD status = 0;
            const HRESULT hr = transform_->ProcessOutput(0, 1, &output, &status);
            ComPtr<IMFCollection> events;
            events.Attach(output.pEvents);
            ComPtr<IMFSample> sample;
            if (own) {
                sample = own;
            } else {
                sample.Attach(output.pSample);
            }
            if (hr == MF_E_TRANSFORM_NEED_MORE_INPUT) return S_FALSE;
            if (hr == MF_E_TRANSFORM_STREAM_CHANGE) {
                RETURN_IF_FAILED(SelectOutput());
                continue;
            }
            RETURN_IF_FAILED(hr);
            if (!sample) return S_FALSE;
            return CopyOut(sample.Get(), frame);
        }
        return E_FAIL;
    }

private:
    HRESULT EnableD3D(IMFAttributes* attributes) {
        UINT32 aware = FALSE;
        if (FAILED(attributes->GetUINT32(MF_SA_D3D11_AWARE, &aware)) || !aware) return E_NOTIMPL;
        const D3D_FEATURE_LEVEL levels[] = {D3D_FEATURE_LEVEL_11_1, D3D_FEATURE_LEVEL_11_0, D3D_FEATURE_LEVEL_10_1,
                                            D3D_FEATURE_LEVEL_10_0};
        RETURN_IF_FAILED(D3D11CreateDevice(nullptr, D3D_DRIVER_TYPE_HARDWARE, nullptr,
                                           D3D11_CREATE_DEVICE_VIDEO_SUPPORT | D3D11_CREATE_DEVICE_BGRA_SUPPORT, levels,
                                           ARRAYSIZE(levels), D3D11_SDK_VERSION, &device_, nullptr, &context_));
        ComPtr<ID3D11Multithread> multithread;
        RETURN_IF_FAILED(context_.As(&multithread));
        multithread->SetMultithreadProtected(TRUE);
        UINT token = 0;
        RETURN_IF_FAILED(MFCreateDXGIDeviceManager(&token, &manager_));
        RETURN_IF_FAILED(manager_->ResetDevice(device_.Get(), token));
        return transform_->ProcessMessage(MFT_MESSAGE_SET_D3D_MANAGER, reinterpret_cast<ULONG_PTR>(manager_.Get()));
    }

    HRESULT SelectOutput() {
        for (DWORD i = 0;; ++i) {
            ComPtr<IMFMediaType> type;
            RETURN_IF_FAILED(transform_->GetOutputAvailableType(0, i, &type));
            GUID subtype;
            RETURN_IF_FAILED(type->GetGUID(MF_MT_SUBTYPE, &subtype));
            if (subtype != MFVideoFormat_NV12) continue;
            RETURN_IF_FAILED(transform_->SetOutputType(0, type.Get(), 0));
            // До первого SPS размер ещё неизвестен.
            MFGetAttributeSize(type.Get(), MF_MT_FRAME_SIZE, &codedWidth_, &codedHeight_);
            UINT32 stride = 0;
            stride_ = SUCCEEDED(type->GetUINT32(MF_MT_DEFAULT_STRIDE, &stride)) ? LONG(stride) : LONG(codedWidth_);
            MFVideoArea area = {};
            if (SUCCEEDED(type->GetBlob(MF_MT_MINIMUM_DISPLAY_APERTURE, reinterpret_cast<UINT8*>(&area), sizeof(area),
                                        nullptr))) {
                offsetX_ = UINT32(area.OffsetX.value) & ~1u;
                offsetY_ = UINT32(area.OffsetY.value) & ~1u;
                width_ = UINT32(area.Area.cx);
                height_ = UINT32(area.Area.cy);
            } else {
                offsetX_ = offsetY_ = 0;
                width_ = codedWidth_;
                height_ = codedHeight_;
            }
            return S_OK;
        }
    }

    HRESULT CopyOut(IMFSample* sample, PcFrame* frame) {
        if (!width_ || !height_) return MF_E_INVALIDMEDIATYPE;
        sample->GetSampleTime(&frame->timestamp);
        ComPtr<IMFMediaBuffer> buffer;
        RETURN_IF_FAILED(sample->GetBufferByIndex(0, &buffer));
        ComPtr<IMFDXGIBuffer> dxgi;
        if (SUCCEEDED(buffer.As(&dxgi))) return CopyTexture(dxgi.Get(), frame);

        BYTE* data = nullptr;
        DWORD length = 0;
        RETURN_IF_FAILED(buffer->Lock(&data, nullptr, &length));
        const LONG stride = std::max<LONG>(stride_, LONG(codedWidth_));
        const bool fits = size_t(stride) * codedHeight_ * 3 / 2 <= length;
        if (fits) Copy(data, stride, codedHeight_, frame);
        buffer->Unlock();
        return fits ? S_OK : E_BOUNDS;
    }

    HRESULT CopyTexture(IMFDXGIBuffer* buffer, PcFrame* frame) {
        ComPtr<ID3D11Texture2D> texture;
        UINT slice = 0;
        RETURN_IF_FAILED(buffer->GetResource(IID_PPV_ARGS(&texture)));
        RETURN_IF_FAILED(buffer->GetSubresourceIndex(&slice));
        D3D11_TEXTURE2D_DESC desc;
        texture->GetDesc(&desc);
        if (!staging_ || stagingDesc_.Width != desc.Width || stagingDesc_.Height != desc.Height) {
            desc.ArraySize = 1;
            desc.MipLevels = 1;
            desc.Usage = D3D11_USAGE_STAGING;
            desc.BindFlags = 0;
            desc.MiscFlags = 0;
            desc.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
            staging_.Reset();
            RETURN_IF_FAILED(device_->CreateTexture2D(&desc, nullptr, &staging_));
            stagingDesc_ = desc;
        }
        context_->CopySubresourceRegion(staging_.Get(), 0, 0, 0, 0, texture.Get(), slice, nullptr);
        D3D11_MAPPED_SUBRESOURCE mapped;
        RETURN_IF_FAILED(context_->Map(staging_.Get(), 0, D3D11_MAP_READ, 0, &mapped));
        Copy(static_cast<const uint8_t*>(mapped.pData), LONG(mapped.RowPitch), stagingDesc_.Height, frame);
        context_->Unmap(staging_.Get(), 0);
        return S_OK;
    }

    // Вырезает видимую область: H.264 кодирует 1080 строк как 1088.
    void Copy(const uint8_t* data, LONG stride, UINT32 rows, PcFrame* frame) {
        const UINT32 width = width_ & ~1u, height = std::min(height_, rows) & ~1u;
        pixels_.resize(size_t(width) * height * 3 / 2);
        uint8_t* out = pixels_.data();
        const uint8_t* y = data + size_t(offsetY_) * stride + offsetX_;
        const uint8_t* uv = data + size_t(stride) * rows + size_t(offsetY_ / 2) * stride + offsetX_;
        for (UINT32 row = 0; row < height; ++row, out += width) memcpy(out, y + size_t(row) * stride, width);
        for (UINT32 row = 0; row < height / 2; ++row, out += width) memcpy(out, uv + size_t(row) * stride, width);
        frame->y = pixels_.data();
        frame->uv = pixels_.data() + size_t(width) * height;
        frame->strideY = frame->strideUV = int32_t(width);
        frame->width = int32_t(width);
        frame->height = int32_t(height);
    }

    bool com_ = false;
    bool started_ = false;
    ComPtr<IMFTransform> transform_;
    ComPtr<IMFDXGIDeviceManager> manager_;
    ComPtr<ID3D11Device> device_;
    ComPtr<ID3D11DeviceContext> context_;
    ComPtr<ID3D11Texture2D> staging_;
    D3D11_TEXTURE2D_DESC stagingDesc_ = {};
    UINT32 codedWidth_ = 0, codedHeight_ = 0, width_ = 0, height_ = 0, offsetX_ = 0, offsetY_ = 0;
    LONG stride_ = 0;
    std::vector<uint8_t> pixels_;
};

}  // namespace

PC_API int32_t PcDecoderCreate(int32_t useHardware, void** decoder) {
    if (!decoder) return E_POINTER;
    *decoder = nullptr;
    auto* created = new (std::nothrow) Decoder();
    if (!created) return E_OUTOFMEMORY;
    const HRESULT hr = created->Initialize(useHardware != 0);
    if (FAILED(hr)) {
        delete created;
        return hr;
    }
    *decoder = created;
    return S_OK;
}

PC_API void PcDecoderDestroy(void* decoder) { delete static_cast<Decoder*>(decoder); }

PC_API int32_t PcDecoderFeed(void* decoder, const uint8_t* data, int32_t length, int64_t timestamp) {
    if (!decoder || !data || length <= 0) return E_INVALIDARG;
    return static_cast<Decoder*>(decoder)->Feed(data, DWORD(length), timestamp);
}

PC_API int32_t PcDecoderReceive(void* decoder, PcFrame* frame) {
    if (!decoder || !frame) return E_INVALIDARG;
    return static_cast<Decoder*>(decoder)->Receive(frame);
}
