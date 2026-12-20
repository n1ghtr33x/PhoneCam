// DirectShow source filter для Windows 10 и старых приложений.
#pragma once

#include <windows.h>
#include <dshow.h>
#include <ks.h>
#include <ksmedia.h>
#include <ksproxy.h>
#include <wrl/client.h>

#include "../Common/ComUtil.h"
#include "../Common/SharedFrames.h"

namespace phonecam {

using Microsoft::WRL::ComPtr;

// {A4C0F2D7-3B61-4E8A-8F15-2C9D6E7B1A43}
inline constexpr CLSID CLSID_PhoneCamFilter = {
    0xa4c0f2d7, 0x3b61, 0x4e8a, {0x8f, 0x15, 0x2c, 0x9d, 0x6e, 0x7b, 0x1a, 0x43}};

inline constexpr wchar_t kCameraName[] = L"PhoneCam";
inline constexpr REFERENCE_TIME kFrameTime = 10'000'000 / 30;

HRESULT CreateFilter(REFIID iid, void** out);

// AM_MEDIA_TYPE с автоматическим освобождением блока формата.
class MediaType {
public:
    MediaType() = default;
    explicit MediaType(const AM_MEDIA_TYPE& other) { Copy(value_, other); }
    MediaType(const MediaType& other) { Copy(value_, other.value_); }
    MediaType(MediaType&& other) noexcept : value_(other.value_) { other.value_ = {}; }
    MediaType& operator=(MediaType other) noexcept {
        std::swap(value_, other.value_);
        return *this;
    }
    ~MediaType() { Clear(value_); }

    const AM_MEDIA_TYPE* get() const { return &value_; }
    AM_MEDIA_TYPE& raw() { return value_; }

    static HRESULT Copy(AM_MEDIA_TYPE& to, const AM_MEDIA_TYPE& from);
    static void Clear(AM_MEDIA_TYPE& type);
    static AM_MEDIA_TYPE* Duplicate(const AM_MEDIA_TYPE& from);

private:
    AM_MEDIA_TYPE value_ = {};
};

struct Format {
    PixelFormat pixel;
    uint32_t width;
    uint32_t height;
    uint32_t size() const { return pixel == PixelFormat::NV12 ? width * height * 3 / 2 : width * height * 2; }
    bool operator==(const Format&) const = default;
};

inline constexpr Format kFormats[] = {
    {PixelFormat::NV12, 1920, 1080},
    {PixelFormat::NV12, 1280, 720},
    {PixelFormat::YUY2, 1920, 1080},
    {PixelFormat::YUY2, 1280, 720},
};

MediaType MakeType(const Format& format);
bool ParseType(const AM_MEDIA_TYPE& type, Format* format);

class CameraFilter;

// Время жизни вывода совпадает с фильтром: счётчик ссылок общий.
class CapturePin final : public IPin, public IAMStreamConfig, public IKsPropertySet {
public:
    explicit CapturePin(CameraFilter* filter) : filter_(filter) {}
    ~CapturePin();

    STDMETHODIMP QueryInterface(REFIID iid, void** out) override;
    STDMETHODIMP_(ULONG) AddRef() override;
    STDMETHODIMP_(ULONG) Release() override;

    STDMETHODIMP Connect(IPin* receiver, const AM_MEDIA_TYPE* type) override;
    STDMETHODIMP ReceiveConnection(IPin*, const AM_MEDIA_TYPE*) override { return E_UNEXPECTED; }
    STDMETHODIMP Disconnect() override;
    STDMETHODIMP ConnectedTo(IPin** pin) override;
    STDMETHODIMP ConnectionMediaType(AM_MEDIA_TYPE* type) override;
    STDMETHODIMP QueryPinInfo(PIN_INFO* info) override;
    STDMETHODIMP QueryDirection(PIN_DIRECTION* direction) override;
    STDMETHODIMP QueryId(LPWSTR* id) override;
    STDMETHODIMP QueryAccept(const AM_MEDIA_TYPE* type) override;
    STDMETHODIMP EnumMediaTypes(IEnumMediaTypes** types) override;
    STDMETHODIMP QueryInternalConnections(IPin**, ULONG*) override { return E_NOTIMPL; }
    STDMETHODIMP EndOfStream() override { return E_UNEXPECTED; }
    STDMETHODIMP BeginFlush() override { return E_UNEXPECTED; }
    STDMETHODIMP EndFlush() override { return E_UNEXPECTED; }
    STDMETHODIMP NewSegment(REFERENCE_TIME, REFERENCE_TIME, double) override { return S_OK; }

    STDMETHODIMP SetFormat(AM_MEDIA_TYPE* type) override;
    STDMETHODIMP GetFormat(AM_MEDIA_TYPE** type) override;
    STDMETHODIMP GetNumberOfCapabilities(int* count, int* size) override;
    STDMETHODIMP GetStreamCaps(int index, AM_MEDIA_TYPE** type, BYTE* caps) override;

    STDMETHODIMP Set(REFGUID, DWORD, void*, DWORD, void*, DWORD) override { return E_NOTIMPL; }
    STDMETHODIMP Get(REFGUID set, DWORD id, void*, DWORD, void* data, DWORD size, DWORD* returned) override;
    STDMETHODIMP QuerySupported(REFGUID set, DWORD id, DWORD* support) override;

    HRESULT StartStreaming();
    void StopStreaming();
    std::vector<MediaType> Types();

private:
    HRESULT TryConnect(IPin* receiver, const MediaType& type);
    HRESULT NegotiateAllocator(const Format& format);
    static DWORD WINAPI ThreadEntry(void* self);
    void Run();
    HRESULT Deliver(FrameReader& reader, bool* discontinuity);

    CameraFilter* filter_;
    SRWLOCK lock_ = SRWLOCK_INIT;
    ComPtr<IPin> peer_;
    ComPtr<IMemInputPin> input_;
    ComPtr<IMemAllocator> allocator_;
    MediaType connected_;
    Format format_ = kFormats[0];
    int preferred_ = -1;  // индекс в kFormats, выбранный через SetFormat
    HANDLE stop_ = nullptr;
    HANDLE thread_ = nullptr;
};

class CameraFilter final : public IBaseFilter, public IAMFilterMiscFlags {
public:
    CameraFilter() : pin_(this) {}

    STDMETHODIMP QueryInterface(REFIID iid, void** out) override;
    STDMETHODIMP_(ULONG) AddRef() override { return ++refs_; }
    STDMETHODIMP_(ULONG) Release() override;

    STDMETHODIMP GetClassID(CLSID* clsid) override;
    STDMETHODIMP Stop() override;
    STDMETHODIMP Pause() override;
    STDMETHODIMP Run(REFERENCE_TIME start) override;
    STDMETHODIMP GetState(DWORD timeout, FILTER_STATE* state) override;
    STDMETHODIMP SetSyncSource(IReferenceClock* clock) override;
    STDMETHODIMP GetSyncSource(IReferenceClock** clock) override;
    STDMETHODIMP EnumPins(IEnumPins** pins) override;
    STDMETHODIMP FindPin(LPCWSTR id, IPin** pin) override;
    STDMETHODIMP QueryFilterInfo(FILTER_INFO* info) override;
    STDMETHODIMP JoinFilterGraph(IFilterGraph* graph, LPCWSTR name) override;
    STDMETHODIMP QueryVendorInfo(LPWSTR* info) override;

    STDMETHODIMP_(ULONG) GetMiscFlags() override { return AM_FILTER_MISC_FLAGS_IS_SOURCE; }

    FILTER_STATE state() const { return state_; }
    IFilterGraph* graph() const { return graph_; }
    // Время внутри потока: false, если у графа нет часов.
    bool StreamTime(REFERENCE_TIME* time);

private:
    ~CameraFilter() = default;

    std::atomic<ULONG> refs_{1};
    ModuleRef module_;
    SRWLOCK lock_ = SRWLOCK_INIT;
    std::atomic<FILTER_STATE> state_{State_Stopped};
    ComPtr<IReferenceClock> clock_;
    REFERENCE_TIME start_ = 0;
    IFilterGraph* graph_ = nullptr;  // слабая ссылка: граф владеет фильтром
    std::wstring name_;
    CapturePin pin_;
};

}  // namespace phonecam
