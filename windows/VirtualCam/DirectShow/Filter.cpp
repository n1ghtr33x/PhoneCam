#include "Filter.h"

#include <dvdmedia.h>

#include <algorithm>
#include <cstdlib>
#include <iterator>
#include <new>

namespace phonecam {

namespace {

constexpr GUID kSubtypeNV12 = {0x3231564E, 0x0000, 0x0010, {0x80, 0x00, 0x00, 0xAA, 0x00, 0x38, 0x9B, 0x71}};

HRESULT DuplicateString(const wchar_t* text, LPWSTR* out) {
    if (!out) return E_POINTER;
    const size_t bytes = (wcslen(text) + 1) * sizeof(wchar_t);
    *out = static_cast<LPWSTR>(CoTaskMemAlloc(bytes));
    if (!*out) return E_OUTOFMEMORY;
    memcpy(*out, text, bytes);
    return S_OK;
}

class PinEnumerator final : public IEnumPins {
public:
    PinEnumerator(ComPtr<IPin> pin, ULONG position) : pin_(std::move(pin)), position_(position) {}

    STDMETHODIMP QueryInterface(REFIID iid, void** out) override {
        if (!out) return E_POINTER;
        *out = nullptr;
        if (iid != IID_IUnknown && iid != IID_IEnumPins) return E_NOINTERFACE;
        *out = static_cast<IEnumPins*>(this);
        AddRef();
        return S_OK;
    }
    STDMETHODIMP_(ULONG) AddRef() override { return ++refs_; }
    STDMETHODIMP_(ULONG) Release() override {
        const ULONG refs = --refs_;
        if (!refs) delete this;
        return refs;
    }
    STDMETHODIMP Next(ULONG count, IPin** pins, ULONG* fetched) override {
        if (!pins) return E_POINTER;
        if (count > 1 && !fetched) return E_INVALIDARG;
        ULONG done = 0;
        if (count && position_ == 0) {
            pin_.CopyTo(pins);
            position_ = 1;
            done = 1;
        }
        if (fetched) *fetched = done;
        return done == count ? S_OK : S_FALSE;
    }
    STDMETHODIMP Skip(ULONG count) override {
        const bool enough = position_ + count <= 1;
        position_ = std::min<ULONG>(position_ + count, 1);
        return enough ? S_OK : S_FALSE;
    }
    STDMETHODIMP Reset() override {
        position_ = 0;
        return S_OK;
    }
    STDMETHODIMP Clone(IEnumPins** out) override {
        if (!out) return E_POINTER;
        *out = new (std::nothrow) PinEnumerator(pin_, position_);
        return *out ? S_OK : E_OUTOFMEMORY;
    }

private:
    std::atomic<ULONG> refs_{1};
    ModuleRef module_;
    ComPtr<IPin> pin_;
    ULONG position_;
};

class TypeEnumerator final : public IEnumMediaTypes {
public:
    TypeEnumerator(std::vector<MediaType> types, size_t position) : types_(std::move(types)), position_(position) {}

    STDMETHODIMP QueryInterface(REFIID iid, void** out) override {
        if (!out) return E_POINTER;
        *out = nullptr;
        if (iid != IID_IUnknown && iid != IID_IEnumMediaTypes) return E_NOINTERFACE;
        *out = static_cast<IEnumMediaTypes*>(this);
        AddRef();
        return S_OK;
    }
    STDMETHODIMP_(ULONG) AddRef() override { return ++refs_; }
    STDMETHODIMP_(ULONG) Release() override {
        const ULONG refs = --refs_;
        if (!refs) delete this;
        return refs;
    }
    STDMETHODIMP Next(ULONG count, AM_MEDIA_TYPE** types, ULONG* fetched) override {
        if (!types) return E_POINTER;
        if (count > 1 && !fetched) return E_INVALIDARG;
        ULONG done = 0;
        while (done < count && position_ < types_.size()) {
            types[done] = MediaType::Duplicate(*types_[position_].get());
            if (!types[done]) break;
            ++done;
            ++position_;
        }
        if (fetched) *fetched = done;
        return done == count ? S_OK : S_FALSE;
    }
    STDMETHODIMP Skip(ULONG count) override {
        const bool enough = position_ + count <= types_.size();
        position_ = std::min<size_t>(position_ + count, types_.size());
        return enough ? S_OK : S_FALSE;
    }
    STDMETHODIMP Reset() override {
        position_ = 0;
        return S_OK;
    }
    STDMETHODIMP Clone(IEnumMediaTypes** out) override {
        if (!out) return E_POINTER;
        *out = new (std::nothrow) TypeEnumerator(types_, position_);
        return *out ? S_OK : E_OUTOFMEMORY;
    }

private:
    std::atomic<ULONG> refs_{1};
    ModuleRef module_;
    std::vector<MediaType> types_;
    size_t position_;
};

}  // namespace

// ------------------------------------------------------------------ MediaType

HRESULT MediaType::Copy(AM_MEDIA_TYPE& to, const AM_MEDIA_TYPE& from) {
    to = from;
    to.pbFormat = nullptr;
    to.cbFormat = 0;
    if (from.cbFormat && from.pbFormat) {
        to.pbFormat = static_cast<BYTE*>(CoTaskMemAlloc(from.cbFormat));
        if (!to.pbFormat) {
            to = {};
            return E_OUTOFMEMORY;
        }
        to.cbFormat = from.cbFormat;
        memcpy(to.pbFormat, from.pbFormat, from.cbFormat);
    }
    if (to.pUnk) to.pUnk->AddRef();
    return S_OK;
}

void MediaType::Clear(AM_MEDIA_TYPE& type) {
    CoTaskMemFree(type.pbFormat);
    if (type.pUnk) type.pUnk->Release();
    type = {};
}

AM_MEDIA_TYPE* MediaType::Duplicate(const AM_MEDIA_TYPE& from) {
    auto* type = static_cast<AM_MEDIA_TYPE*>(CoTaskMemAlloc(sizeof(AM_MEDIA_TYPE)));
    if (type && FAILED(Copy(*type, from))) {
        CoTaskMemFree(type);
        return nullptr;
    }
    return type;
}

MediaType MakeType(const Format& format) {
    const bool nv12 = format.pixel == PixelFormat::NV12;
    VIDEOINFOHEADER info = {};
    info.rcSource = info.rcTarget = {0, 0, LONG(format.width), LONG(format.height)};
    info.dwBitRate = format.size() * 8 * 30;
    info.AvgTimePerFrame = kFrameTime;
    info.bmiHeader.biSize = sizeof(BITMAPINFOHEADER);
    info.bmiHeader.biWidth = LONG(format.width);
    info.bmiHeader.biHeight = LONG(format.height);
    info.bmiHeader.biPlanes = 1;
    info.bmiHeader.biBitCount = nv12 ? 12 : 16;
    info.bmiHeader.biCompression = nv12 ? MAKEFOURCC('N', 'V', '1', '2') : MAKEFOURCC('Y', 'U', 'Y', '2');
    info.bmiHeader.biSizeImage = format.size();

    AM_MEDIA_TYPE type = {};
    type.majortype = MEDIATYPE_Video;
    type.subtype = nv12 ? kSubtypeNV12 : MEDIASUBTYPE_YUY2;
    type.bFixedSizeSamples = TRUE;
    type.lSampleSize = format.size();
    type.formattype = FORMAT_VideoInfo;
    type.cbFormat = sizeof(info);
    type.pbFormat = reinterpret_cast<BYTE*>(&info);
    return MediaType(type);
}

bool ParseType(const AM_MEDIA_TYPE& type, Format* format) {
    if (type.majortype != MEDIATYPE_Video || type.formattype != FORMAT_VideoInfo || !type.pbFormat ||
        type.cbFormat < sizeof(VIDEOINFOHEADER))
        return false;
    const auto& bmi = reinterpret_cast<const VIDEOINFOHEADER*>(type.pbFormat)->bmiHeader;
    PixelFormat pixel;
    if (type.subtype == kSubtypeNV12) {
        pixel = PixelFormat::NV12;
    } else if (type.subtype == MEDIASUBTYPE_YUY2) {
        pixel = PixelFormat::YUY2;
    } else {
        return false;
    }
    const Format candidate = {pixel, uint32_t(std::abs(bmi.biWidth)), uint32_t(std::abs(bmi.biHeight))};
    if (std::find(std::begin(kFormats), std::end(kFormats), candidate) == std::end(kFormats)) return false;
    if (format) *format = candidate;
    return true;
}

// ----------------------------------------------------------------- CapturePin

CapturePin::~CapturePin() { StopStreaming(); }

STDMETHODIMP CapturePin::QueryInterface(REFIID iid, void** out) {
    if (!out) return E_POINTER;
    *out = nullptr;
    if (iid == IID_IUnknown || iid == IID_IPin) {
        *out = static_cast<IPin*>(this);
    } else if (iid == IID_IAMStreamConfig) {
        *out = static_cast<IAMStreamConfig*>(this);
    } else if (iid == __uuidof(IKsPropertySet)) {
        *out = static_cast<IKsPropertySet*>(this);
    } else {
        return E_NOINTERFACE;
    }
    AddRef();
    return S_OK;
}

STDMETHODIMP_(ULONG) CapturePin::AddRef() { return filter_->AddRef(); }
STDMETHODIMP_(ULONG) CapturePin::Release() { return filter_->Release(); }

std::vector<MediaType> CapturePin::Types() {
    int preferred;
    {
        SrwLock guard(lock_);
        preferred = preferred_;
    }
    std::vector<MediaType> types;
    // После SetFormat предлагается только выбранный формат — так же ведут себя физические камеры.
    if (preferred >= 0) {
        types.push_back(MakeType(kFormats[preferred]));
    } else {
        for (const Format& format : kFormats) types.push_back(MakeType(format));
    }
    return types;
}

STDMETHODIMP CapturePin::Connect(IPin* receiver, const AM_MEDIA_TYPE* requested) {
    if (!receiver) return E_POINTER;
    {
        SrwLock guard(lock_);
        if (peer_) return VFW_E_ALREADY_CONNECTED;
    }
    if (filter_->state() != State_Stopped) return VFW_E_NOT_STOPPED;

    for (const MediaType& type : Types()) {
        if (requested) {
            // В запросе может быть задана только часть полей.
            const bool full = requested->formattype != GUID_NULL && requested->pbFormat;
            if (requested->majortype != GUID_NULL && requested->majortype != type.get()->majortype) continue;
            if (requested->subtype != GUID_NULL && requested->subtype != type.get()->subtype) continue;
            Format wanted, offered;
            if (full && (!ParseType(*requested, &wanted) || !ParseType(*type.get(), &offered) || !(wanted == offered)))
                continue;
        }
        if (SUCCEEDED(TryConnect(receiver, type))) return S_OK;
    }
    return VFW_E_NO_ACCEPTABLE_TYPES;
}

HRESULT CapturePin::TryConnect(IPin* receiver, const MediaType& type) {
    Format format;
    if (!ParseType(*type.get(), &format)) return VFW_E_TYPE_NOT_ACCEPTED;
    HRESULT hr = receiver->ReceiveConnection(this, type.get());
    if (FAILED(hr)) return hr;
    {
        SrwLock guard(lock_);
        peer_ = receiver;
        connected_ = type;
        format_ = format;
        hr = peer_.As(&input_);
    }
    if (SUCCEEDED(hr)) hr = NegotiateAllocator(format);
    if (FAILED(hr)) {
        receiver->Disconnect();
        Disconnect();
    }
    return hr;
}

HRESULT CapturePin::NegotiateAllocator(const Format& format) {
    ALLOCATOR_PROPERTIES wanted = {};
    input_->GetAllocatorRequirements(&wanted);
    wanted.cBuffers = std::max<long>(wanted.cBuffers, 4);
    wanted.cbBuffer = std::max<long>(wanted.cbBuffer, long(format.size()));
    wanted.cbAlign = std::max<long>(wanted.cbAlign, 1);

    const auto attempt = [&](ComPtr<IMemAllocator> allocator) -> HRESULT {
        ALLOCATOR_PROPERTIES actual = {};
        HRESULT hr = allocator->SetProperties(&wanted, &actual);
        if (FAILED(hr)) return hr;
        if (actual.cbBuffer < long(format.size())) return E_FAIL;
        hr = input_->NotifyAllocator(allocator.Get(), FALSE);
        if (SUCCEEDED(hr)) allocator_ = allocator;
        return hr;
    };

    ComPtr<IMemAllocator> allocator;
    if (SUCCEEDED(input_->GetAllocator(&allocator)) && SUCCEEDED(attempt(allocator))) return S_OK;
    const HRESULT hr =
        CoCreateInstance(CLSID_MemoryAllocator, nullptr, CLSCTX_INPROC_SERVER, IID_PPV_ARGS(&allocator));
    return FAILED(hr) ? hr : attempt(allocator);
}

STDMETHODIMP CapturePin::Disconnect() {
    if (filter_->state() != State_Stopped) return VFW_E_NOT_STOPPED;
    SrwLock guard(lock_);
    if (!peer_) return S_FALSE;
    if (allocator_) allocator_->Decommit();
    allocator_.Reset();
    input_.Reset();
    peer_.Reset();
    connected_ = MediaType();
    return S_OK;
}

STDMETHODIMP CapturePin::ConnectedTo(IPin** pin) {
    if (!pin) return E_POINTER;
    SrwLock guard(lock_);
    *pin = nullptr;
    return peer_ ? peer_.CopyTo(pin) : VFW_E_NOT_CONNECTED;
}

STDMETHODIMP CapturePin::ConnectionMediaType(AM_MEDIA_TYPE* type) {
    if (!type) return E_POINTER;
    SrwLock guard(lock_);
    *type = {};
    return peer_ ? MediaType::Copy(*type, *connected_.get()) : VFW_E_NOT_CONNECTED;
}

STDMETHODIMP CapturePin::QueryPinInfo(PIN_INFO* info) {
    if (!info) return E_POINTER;
    info->pFilter = filter_;
    filter_->AddRef();
    info->dir = PINDIR_OUTPUT;
    wcscpy_s(info->achName, L"Capture");
    return S_OK;
}

STDMETHODIMP CapturePin::QueryDirection(PIN_DIRECTION* direction) {
    if (!direction) return E_POINTER;
    *direction = PINDIR_OUTPUT;
    return S_OK;
}

STDMETHODIMP CapturePin::QueryId(LPWSTR* id) { return DuplicateString(L"Capture", id); }

STDMETHODIMP CapturePin::QueryAccept(const AM_MEDIA_TYPE* type) {
    if (!type) return E_POINTER;
    return ParseType(*type, nullptr) ? S_OK : S_FALSE;
}

STDMETHODIMP CapturePin::EnumMediaTypes(IEnumMediaTypes** types) {
    if (!types) return E_POINTER;
    *types = new (std::nothrow) TypeEnumerator(Types(), 0);
    return *types ? S_OK : E_OUTOFMEMORY;
}

STDMETHODIMP CapturePin::SetFormat(AM_MEDIA_TYPE* type) {
    if (filter_->state() != State_Stopped) return VFW_E_NOT_STOPPED;
    int index = -1;
    Format format = {};
    if (type) {
        if (!ParseType(*type, &format)) return VFW_E_INVALIDMEDIATYPE;
        index = int(std::find(std::begin(kFormats), std::end(kFormats), format) - std::begin(kFormats));
    }
    bool reconnect;
    {
        SrwLock guard(lock_);
        preferred_ = index;
        reconnect = peer_ && type && !(format == format_);
    }
    if (reconnect && filter_->graph()) return filter_->graph()->Reconnect(this);
    return S_OK;
}

STDMETHODIMP CapturePin::GetFormat(AM_MEDIA_TYPE** type) {
    if (!type) return E_POINTER;
    SrwLock guard(lock_);
    *type = peer_ ? MediaType::Duplicate(*connected_.get())
                  : MediaType::Duplicate(*MakeType(kFormats[std::max(preferred_, 0)]).get());
    return *type ? S_OK : E_OUTOFMEMORY;
}

STDMETHODIMP CapturePin::GetNumberOfCapabilities(int* count, int* size) {
    if (!count || !size) return E_POINTER;
    *count = int(std::size(kFormats));
    *size = sizeof(VIDEO_STREAM_CONFIG_CAPS);
    return S_OK;
}

STDMETHODIMP CapturePin::GetStreamCaps(int index, AM_MEDIA_TYPE** type, BYTE* data) {
    if (!type || !data) return E_POINTER;
    if (index < 0) return E_INVALIDARG;
    if (index >= int(std::size(kFormats))) return S_FALSE;
    const Format& format = kFormats[index];
    *type = MediaType::Duplicate(*MakeType(format).get());
    if (!*type) return E_OUTOFMEMORY;

    const SIZE size = {LONG(format.width), LONG(format.height)};
    VIDEO_STREAM_CONFIG_CAPS caps = {};
    caps.guid = FORMAT_VideoInfo;
    caps.InputSize = caps.MinCroppingSize = caps.MaxCroppingSize = size;
    caps.CropGranularityX = caps.CropGranularityY = 1;
    caps.CropAlignX = caps.CropAlignY = 1;
    caps.MinOutputSize = caps.MaxOutputSize = size;
    caps.OutputGranularityX = caps.OutputGranularityY = 1;
    caps.MinFrameInterval = caps.MaxFrameInterval = kFrameTime;
    caps.MinBitsPerSecond = caps.MaxBitsPerSecond = LONG(format.size() * 8 * 30);
    memcpy(data, &caps, sizeof(caps));
    return S_OK;
}

STDMETHODIMP CapturePin::Get(REFGUID set, DWORD id, void*, DWORD, void* data, DWORD size, DWORD* returned) {
    if (set != AMPROPSETID_Pin) return E_PROP_SET_UNSUPPORTED;
    if (id != AMPROPERTY_PIN_CATEGORY) return E_PROP_ID_UNSUPPORTED;
    if (!data && !returned) return E_POINTER;
    if (returned) *returned = sizeof(GUID);
    if (!data) return S_OK;
    if (size < sizeof(GUID)) return E_UNEXPECTED;
    *static_cast<GUID*>(data) = PIN_CATEGORY_CAPTURE;
    return S_OK;
}

STDMETHODIMP CapturePin::QuerySupported(REFGUID set, DWORD id, DWORD* support) {
    if (set != AMPROPSETID_Pin) return E_PROP_SET_UNSUPPORTED;
    if (id != AMPROPERTY_PIN_CATEGORY) return E_PROP_ID_UNSUPPORTED;
    if (support) *support = KSPROPERTY_SUPPORT_GET;
    return S_OK;
}

HRESULT CapturePin::StartStreaming() {
    ComPtr<IMemAllocator> allocator;
    {
        SrwLock guard(lock_);
        if (!peer_ || thread_) return S_OK;  // фильтр без соединений просто ничего не выдаёт
        allocator = allocator_;
    }
    HRESULT hr = allocator->Commit();
    if (FAILED(hr)) return hr;
    SrwLock guard(lock_);
    if (!stop_) stop_ = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    if (!stop_) return HRESULT_FROM_WIN32(GetLastError());
    ResetEvent(stop_);
    thread_ = CreateThread(nullptr, 0, ThreadEntry, this, 0, nullptr);
    return thread_ ? S_OK : HRESULT_FROM_WIN32(GetLastError());
}

void CapturePin::StopStreaming() {
    HANDLE thread;
    ComPtr<IMemAllocator> allocator;
    {
        SrwLock guard(lock_);
        thread = thread_;
        thread_ = nullptr;
        allocator = allocator_;
        if (stop_) SetEvent(stop_);
    }
    if (allocator) allocator->Decommit();  // будит поток, ждущий свободный буфер
    if (thread) {
        WaitForSingleObject(thread, INFINITE);
        CloseHandle(thread);
    }
    SrwLock guard(lock_);
    if (stop_) CloseHandle(stop_);
    stop_ = nullptr;
}

DWORD WINAPI CapturePin::ThreadEntry(void* self) {
    SetThreadPriority(GetCurrentThread(), THREAD_PRIORITY_ABOVE_NORMAL);
    const HRESULT hr = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
    static_cast<CapturePin*>(self)->Run();
    if (SUCCEEDED(hr)) CoUninitialize();
    return 0;
}

void CapturePin::Run() {
    HANDLE stop;
    {
        SrwLock guard(lock_);
        stop = stop_;
    }
    FrameReader reader;
    bool discontinuity = true;
    while (reader.WaitNext(stop)) {
        // Живой источник не выдаёт кадры на паузе (GetState возвращает VFW_S_CANT_CUE).
        if (filter_->state() != State_Running) {
            discontinuity = true;
            continue;
        }
        // S_FALSE — приёмник сбрасывает данные, ошибка — он остановлен; в обоих случаях ждём Stop.
        if (Deliver(reader, &discontinuity) != S_OK && WaitForSingleObject(stop, 30) == WAIT_OBJECT_0) break;
    }
}

HRESULT CapturePin::Deliver(FrameReader& reader, bool* discontinuity) {
    ComPtr<IMemAllocator> allocator;
    ComPtr<IMemInputPin> input;
    {
        SrwLock guard(lock_);
        allocator = allocator_;
        input = input_;
    }
    if (!allocator || !input) return E_FAIL;

    ComPtr<IMediaSample> sample;
    HRESULT hr = allocator->GetBuffer(&sample, nullptr, nullptr, 0);
    if (FAILED(hr)) return hr;

    // Приёмник может сменить формат на лету, приложив новый тип к буферу.
    AM_MEDIA_TYPE* changed = nullptr;
    if (sample->GetMediaType(&changed) == S_OK && changed) {
        Format format;
        if (ParseType(*changed, &format)) {
            SrwLock guard(lock_);
            format_ = format;
            connected_ = MediaType(*changed);
        }
        MediaType::Clear(*changed);
        CoTaskMemFree(changed);
    }
    Format format;
    {
        SrwLock guard(lock_);
        format = format_;
    }

    BYTE* data = nullptr;
    hr = sample->GetPointer(&data);
    if (FAILED(hr)) return hr;
    if (sample->GetSize() < long(format.size())) return E_FAIL;
    const bool nv12 = format.pixel == PixelFormat::NV12;
    const FrameTarget target = {format.pixel,
                                format.width,
                                format.height,
                                data,
                                int32_t(nv12 ? format.width : format.width * 2),
                                data + size_t(format.width) * format.height};
    reader.Render(target);
    sample->SetActualDataLength(long(format.size()));
    sample->SetSyncPoint(TRUE);
    sample->SetPreroll(FALSE);
    sample->SetDiscontinuity(*discontinuity);
    *discontinuity = false;

    REFERENCE_TIME start;
    if (filter_->StreamTime(&start)) {
        REFERENCE_TIME end = start + kFrameTime;
        sample->SetTime(&start, &end);
    } else {
        sample->SetTime(nullptr, nullptr);
    }
    sample->SetMediaTime(nullptr, nullptr);
    return input->Receive(sample.Get());
}

// --------------------------------------------------------------- CameraFilter

HRESULT CreateFilter(REFIID iid, void** out) {
    auto* filter = new (std::nothrow) CameraFilter();
    if (!filter) return E_OUTOFMEMORY;
    const HRESULT hr = filter->QueryInterface(iid, out);
    filter->Release();
    return hr;
}

STDMETHODIMP CameraFilter::QueryInterface(REFIID iid, void** out) {
    if (!out) return E_POINTER;
    *out = nullptr;
    if (iid == IID_IUnknown || iid == IID_IPersist || iid == IID_IMediaFilter || iid == IID_IBaseFilter) {
        *out = static_cast<IBaseFilter*>(this);
    } else if (iid == IID_IAMFilterMiscFlags) {
        *out = static_cast<IAMFilterMiscFlags*>(this);
    } else {
        return E_NOINTERFACE;
    }
    AddRef();
    return S_OK;
}

STDMETHODIMP_(ULONG) CameraFilter::Release() {
    const ULONG refs = --refs_;
    if (!refs) delete this;
    return refs;
}

STDMETHODIMP CameraFilter::GetClassID(CLSID* clsid) {
    if (!clsid) return E_POINTER;
    *clsid = CLSID_PhoneCamFilter;
    return S_OK;
}

STDMETHODIMP CameraFilter::Stop() {
    state_ = State_Stopped;
    pin_.StopStreaming();
    return S_OK;
}

STDMETHODIMP CameraFilter::Pause() {
    const HRESULT hr = pin_.StartStreaming();
    if (SUCCEEDED(hr)) state_ = State_Paused;
    return hr;
}

STDMETHODIMP CameraFilter::Run(REFERENCE_TIME start) {
    {
        SrwLock guard(lock_);
        start_ = start;
    }
    const HRESULT hr = pin_.StartStreaming();
    if (SUCCEEDED(hr)) state_ = State_Running;
    return hr;
}

STDMETHODIMP CameraFilter::GetState(DWORD, FILTER_STATE* state) {
    if (!state) return E_POINTER;
    *state = state_;
    return *state == State_Paused ? VFW_S_CANT_CUE : S_OK;
}

STDMETHODIMP CameraFilter::SetSyncSource(IReferenceClock* clock) {
    SrwLock guard(lock_);
    clock_ = clock;
    return S_OK;
}

STDMETHODIMP CameraFilter::GetSyncSource(IReferenceClock** clock) {
    if (!clock) return E_POINTER;
    SrwLock guard(lock_);
    return clock_.CopyTo(clock);
}

bool CameraFilter::StreamTime(REFERENCE_TIME* time) {
    ComPtr<IReferenceClock> clock;
    REFERENCE_TIME start;
    {
        SrwLock guard(lock_);
        clock = clock_;
        start = start_;
    }
    REFERENCE_TIME now;
    if (!clock || FAILED(clock->GetTime(&now))) return false;
    *time = std::max<REFERENCE_TIME>(now - start, 0);
    return true;
}

STDMETHODIMP CameraFilter::EnumPins(IEnumPins** pins) {
    if (!pins) return E_POINTER;
    *pins = new (std::nothrow) PinEnumerator(ComPtr<IPin>(&pin_), 0);
    return *pins ? S_OK : E_OUTOFMEMORY;
}

STDMETHODIMP CameraFilter::FindPin(LPCWSTR id, IPin** pin) {
    if (!id || !pin) return E_POINTER;
    *pin = nullptr;
    if (wcscmp(id, L"Capture") != 0) return VFW_E_NOT_FOUND;
    *pin = &pin_;
    AddRef();
    return S_OK;
}

STDMETHODIMP CameraFilter::QueryFilterInfo(FILTER_INFO* info) {
    if (!info) return E_POINTER;
    SrwLock guard(lock_);
    wcsncpy_s(info->achName, name_.c_str(), _TRUNCATE);
    info->pGraph = graph_;
    if (graph_) graph_->AddRef();
    return S_OK;
}

STDMETHODIMP CameraFilter::JoinFilterGraph(IFilterGraph* graph, LPCWSTR name) {
    SrwLock guard(lock_);
    graph_ = graph;
    name_ = name ? name : L"";
    return S_OK;
}

STDMETHODIMP CameraFilter::QueryVendorInfo(LPWSTR* info) { return DuplicateString(kCameraName, info); }

}  // namespace phonecam
