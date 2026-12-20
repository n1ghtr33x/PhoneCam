// Медиаисточник виртуальной камеры. Windows загружает его в службу Camera Frame Server.
#pragma once

#include <windows.h>
#include <objbase.h>
#include <ks.h>
#include <ksmedia.h>
#include <ksproxy.h>
#include <mfapi.h>
#include <mferror.h>
#include <mfidl.h>
#include <wrl/client.h>

#include "../Common/ComUtil.h"
#include "../Common/SharedFrames.h"

namespace phonecam {

using Microsoft::WRL::ComPtr;

// {6E0B7C53-5E2F-4B0C-9B2D-7A1C4D3F8E21}
inline constexpr CLSID CLSID_PhoneCamSource = {
    0x6e0b7c53, 0x5e2f, 0x4b0c, {0x9b, 0x2d, 0x7a, 0x1c, 0x4d, 0x3f, 0x8e, 0x21}};

HRESULT CreateActivator(REFIID iid, void** out);

// Единственный видеопоток камеры.
class MediaStream final : public IMFMediaStream2 {
public:
    MediaStream() = default;
    HRESULT Initialize(IMFMediaSource* source);

    STDMETHODIMP QueryInterface(REFIID iid, void** out) override;
    STDMETHODIMP_(ULONG) AddRef() override { return ++refs_; }
    STDMETHODIMP_(ULONG) Release() override;

    STDMETHODIMP GetEvent(DWORD flags, IMFMediaEvent** event) override;
    STDMETHODIMP BeginGetEvent(IMFAsyncCallback* callback, IUnknown* state) override;
    STDMETHODIMP EndGetEvent(IMFAsyncResult* result, IMFMediaEvent** event) override;
    STDMETHODIMP QueueEvent(MediaEventType type, REFGUID extended, HRESULT status, const PROPVARIANT* value) override;

    STDMETHODIMP GetMediaSource(IMFMediaSource** source) override;
    STDMETHODIMP GetStreamDescriptor(IMFStreamDescriptor** descriptor) override;
    STDMETHODIMP RequestSample(IUnknown* token) override;

    STDMETHODIMP SetStreamState(MF_STREAM_STATE state) override;
    STDMETHODIMP GetStreamState(MF_STREAM_STATE* state) override;

    HRESULT Start(IMFMediaType* type);
    HRESULT Stop();
    void Shutdown();
    HRESULT SetAllocator(IUnknown* allocator);
    HRESULT SetD3DManager(IUnknown* manager);
    IMFAttributes* attributes() const { return attributes_.Get(); }

private:
    ~MediaStream();
    static DWORD WINAPI ThreadEntry(void* self);
    void Run();
    void StopThread();
    HRESULT Deliver(FrameReader& reader, IUnknown* token);
    HRESULT CreateSample(IMFSample** sample);
    HRESULT PrepareAllocator();

    std::atomic<ULONG> refs_{1};
    ModuleRef module_;
    SRWLOCK lock_ = SRWLOCK_INIT;
    IMFMediaSource* source_ = nullptr;  // слабая ссылка: источник владеет потоком
    ComPtr<IMFMediaEventQueue> queue_;
    ComPtr<IMFStreamDescriptor> descriptor_;
    ComPtr<IMFAttributes> attributes_;
    ComPtr<IMFVideoSampleAllocator> allocator_;
    bool externalAllocator_ = false;
    ComPtr<IUnknown> d3dManager_;
    ComPtr<IMFMediaType> type_;
    GUID subtype_ = {};
    UINT32 width_ = 0;
    UINT32 height_ = 0;
    MF_STREAM_STATE state_ = MF_STREAM_STATE_STOPPED;
    std::vector<ComPtr<IUnknown>> tokens_;
    HANDLE stopEvent_ = nullptr;
    HANDLE requestEvent_ = nullptr;
    HANDLE thread_ = nullptr;
    bool shutdown_ = false;
};

class MediaSource final : public IMFMediaSourceEx,
                          public IMFGetService,
                          public IKsControl,
                          public IMFSampleAllocatorControl {
public:
    MediaSource() = default;
    HRESULT Initialize(IMFAttributes* activatorAttributes);

    STDMETHODIMP QueryInterface(REFIID iid, void** out) override;
    STDMETHODIMP_(ULONG) AddRef() override { return ++refs_; }
    STDMETHODIMP_(ULONG) Release() override;

    STDMETHODIMP GetEvent(DWORD flags, IMFMediaEvent** event) override;
    STDMETHODIMP BeginGetEvent(IMFAsyncCallback* callback, IUnknown* state) override;
    STDMETHODIMP EndGetEvent(IMFAsyncResult* result, IMFMediaEvent** event) override;
    STDMETHODIMP QueueEvent(MediaEventType type, REFGUID extended, HRESULT status, const PROPVARIANT* value) override;

    STDMETHODIMP GetCharacteristics(DWORD* characteristics) override;
    STDMETHODIMP CreatePresentationDescriptor(IMFPresentationDescriptor** descriptor) override;
    STDMETHODIMP Start(IMFPresentationDescriptor* descriptor, const GUID* format, const PROPVARIANT* position) override;
    STDMETHODIMP Stop() override;
    STDMETHODIMP Pause() override;
    STDMETHODIMP Shutdown() override;

    STDMETHODIMP GetSourceAttributes(IMFAttributes** attributes) override;
    STDMETHODIMP GetStreamAttributes(DWORD stream, IMFAttributes** attributes) override;
    STDMETHODIMP SetD3DManager(IUnknown* manager) override;

    STDMETHODIMP GetService(REFGUID service, REFIID iid, void** object) override;

    STDMETHODIMP KsProperty(PKSPROPERTY property, ULONG length, void* data, ULONG dataLength, ULONG* returned) override;
    STDMETHODIMP KsMethod(PKSMETHOD method, ULONG length, void* data, ULONG dataLength, ULONG* returned) override;
    STDMETHODIMP KsEvent(PKSEVENT event, ULONG length, void* data, ULONG dataLength, ULONG* returned) override;

    STDMETHODIMP SetDefaultAllocator(DWORD stream, IUnknown* allocator) override;
    STDMETHODIMP GetAllocatorUsage(DWORD stream, DWORD* inputStream, MFSampleAllocatorUsage* usage) override;

private:
    ~MediaSource() = default;

    std::atomic<ULONG> refs_{1};
    ModuleRef module_;
    SRWLOCK lock_ = SRWLOCK_INIT;
    ComPtr<IMFMediaEventQueue> queue_;
    ComPtr<IMFAttributes> attributes_;
    ComPtr<IMFPresentationDescriptor> presentation_;
    ComPtr<MediaStream> stream_;
    bool streamAnnounced_ = false;
    bool shutdown_ = false;
};

}  // namespace phonecam
