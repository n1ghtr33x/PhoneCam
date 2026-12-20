#include "MediaSource.h"

#include <mfvirtualcamera.h>

#include <iterator>

#define RETURN_IF_FAILED(expression)          \
    do {                                      \
        const HRESULT hr_ = (expression);     \
        if (FAILED(hr_)) return hr_;          \
    } while (false)

namespace phonecam {

namespace {

constexpr DWORD kStreamId = 0;
constexpr UINT32 kFps = 30;
constexpr DWORD kAllocatorSamples = 10;

HRESULT CreateType(const GUID& subtype, UINT32 width, UINT32 height, IMFMediaType** out) {
    const bool nv12 = subtype == MFVideoFormat_NV12;
    const UINT32 size = nv12 ? width * height * 3 / 2 : width * height * 2;
    ComPtr<IMFMediaType> type;
    RETURN_IF_FAILED(MFCreateMediaType(&type));
    RETURN_IF_FAILED(type->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video));
    RETURN_IF_FAILED(type->SetGUID(MF_MT_SUBTYPE, subtype));
    RETURN_IF_FAILED(MFSetAttributeSize(type.Get(), MF_MT_FRAME_SIZE, width, height));
    RETURN_IF_FAILED(MFSetAttributeRatio(type.Get(), MF_MT_FRAME_RATE, kFps, 1));
    RETURN_IF_FAILED(MFSetAttributeRatio(type.Get(), MF_MT_PIXEL_ASPECT_RATIO, 1, 1));
    RETURN_IF_FAILED(type->SetUINT32(MF_MT_INTERLACE_MODE, MFVideoInterlace_Progressive));
    RETURN_IF_FAILED(type->SetUINT32(MF_MT_ALL_SAMPLES_INDEPENDENT, TRUE));
    RETURN_IF_FAILED(type->SetUINT32(MF_MT_FIXED_SIZE_SAMPLES, TRUE));
    RETURN_IF_FAILED(type->SetUINT32(MF_MT_SAMPLE_SIZE, size));
    RETURN_IF_FAILED(type->SetUINT32(MF_MT_DEFAULT_STRIDE, nv12 ? width : width * 2));
    RETURN_IF_FAILED(type->SetUINT32(MF_MT_AVG_BITRATE, size * 8 * kFps));
    RETURN_IF_FAILED(type->SetUINT32(MF_MT_VIDEO_NOMINAL_RANGE, MFNominalRange_16_235));
    RETURN_IF_FAILED(type->SetUINT32(MF_MT_YUV_MATRIX, MFVideoTransferMatrix_BT709));
    RETURN_IF_FAILED(type->SetUINT32(MF_MT_VIDEO_PRIMARIES, MFVideoPrimaries_BT709));
    RETURN_IF_FAILED(type->SetUINT32(MF_MT_TRANSFER_FUNCTION, MFVideoTransFunc_709));
    *out = type.Detach();
    return S_OK;
}

// Профили помогают приложениям с WinRT MediaCapture выбрать режим. Без них камера тоже работает.
void AddSensorProfiles(IMFAttributes* attributes) {
    HMODULE library = LoadLibraryExW(L"mfsensorgroup.dll", nullptr, LOAD_LIBRARY_SEARCH_SYSTEM32);
    if (!library) return;
    const auto createCollection = reinterpret_cast<decltype(&MFCreateSensorProfileCollection)>(
        GetProcAddress(library, "MFCreateSensorProfileCollection"));
    const auto createProfile =
        reinterpret_cast<decltype(&MFCreateSensorProfile)>(GetProcAddress(library, "MFCreateSensorProfile"));
    ComPtr<IMFSensorProfileCollection> collection;
    ComPtr<IMFSensorProfile> profile;
    if (createCollection && createProfile && SUCCEEDED(createCollection(&collection)) &&
        SUCCEEDED(createProfile(KSCAMERAPROFILE_Legacy, 0, nullptr, &profile)) &&
        SUCCEEDED(profile->AddProfileFilter(kStreamId, L"((RES==;FRT<=30,1;SUT==))")) &&
        SUCCEEDED(collection->AddProfile(profile.Get()))) {
        attributes->SetUnknown(MF_DEVICEMFT_SENSORPROFILE_COLLECTION, collection.Get());
    }
    // Библиотеку не выгружаем: профили живут дольше этой функции.
}

}  // namespace

// ---------------------------------------------------------------- MediaStream

HRESULT MediaStream::Initialize(IMFMediaSource* source) {
    source_ = source;
    stopEvent_ = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    requestEvent_ = CreateEventW(nullptr, FALSE, FALSE, nullptr);
    if (!stopEvent_ || !requestEvent_) return HRESULT_FROM_WIN32(GetLastError());

    RETURN_IF_FAILED(MFCreateEventQueue(&queue_));
    RETURN_IF_FAILED(MFCreateAttributes(&attributes_, 4));
    RETURN_IF_FAILED(attributes_->SetGUID(MF_DEVICESTREAM_STREAM_CATEGORY, PINNAME_VIDEO_CAPTURE));
    RETURN_IF_FAILED(attributes_->SetUINT32(MF_DEVICESTREAM_STREAM_ID, kStreamId));
    RETURN_IF_FAILED(attributes_->SetUINT32(MF_DEVICESTREAM_FRAMESERVER_SHARED, 1));
    RETURN_IF_FAILED(attributes_->SetUINT32(MF_DEVICESTREAM_ATTRIBUTE_FRAMESOURCE_TYPES, MFFrameSourceTypes_Color));

    ComPtr<IMFMediaType> types[4];
    RETURN_IF_FAILED(CreateType(MFVideoFormat_NV12, 1920, 1080, &types[0]));
    RETURN_IF_FAILED(CreateType(MFVideoFormat_NV12, 1280, 720, &types[1]));
    RETURN_IF_FAILED(CreateType(MFVideoFormat_YUY2, 1920, 1080, &types[2]));
    RETURN_IF_FAILED(CreateType(MFVideoFormat_YUY2, 1280, 720, &types[3]));
    IMFMediaType* raw[4];
    for (size_t i = 0; i < std::size(types); ++i) raw[i] = types[i].Get();
    RETURN_IF_FAILED(MFCreateStreamDescriptor(kStreamId, DWORD(std::size(raw)), raw, &descriptor_));
    ComPtr<IMFMediaTypeHandler> handler;
    RETURN_IF_FAILED(descriptor_->GetMediaTypeHandler(&handler));
    RETURN_IF_FAILED(handler->SetCurrentMediaType(raw[0]));
    return attributes_->CopyAllItems(descriptor_.Get());
}

MediaStream::~MediaStream() {
    StopThread();
    if (stopEvent_) CloseHandle(stopEvent_);
    if (requestEvent_) CloseHandle(requestEvent_);
}

STDMETHODIMP MediaStream::QueryInterface(REFIID iid, void** out) {
    if (!out) return E_POINTER;
    *out = nullptr;
    if (iid == __uuidof(IUnknown) || iid == __uuidof(IMFMediaEventGenerator) || iid == __uuidof(IMFMediaStream) ||
        iid == __uuidof(IMFMediaStream2)) {
        *out = static_cast<IMFMediaStream2*>(this);
        AddRef();
        return S_OK;
    }
    return E_NOINTERFACE;
}

STDMETHODIMP_(ULONG) MediaStream::Release() {
    const ULONG refs = --refs_;
    if (!refs) delete this;
    return refs;
}

STDMETHODIMP MediaStream::GetEvent(DWORD flags, IMFMediaEvent** event) {
    ComPtr<IMFMediaEventQueue> queue;
    {
        SrwLock guard(lock_);
        if (shutdown_) return MF_E_SHUTDOWN;
        queue = queue_;
    }
    return queue->GetEvent(flags, event);  // может ждать, поэтому без блокировки
}

STDMETHODIMP MediaStream::BeginGetEvent(IMFAsyncCallback* callback, IUnknown* state) {
    SrwLock guard(lock_);
    return shutdown_ ? MF_E_SHUTDOWN : queue_->BeginGetEvent(callback, state);
}

STDMETHODIMP MediaStream::EndGetEvent(IMFAsyncResult* result, IMFMediaEvent** event) {
    SrwLock guard(lock_);
    return shutdown_ ? MF_E_SHUTDOWN : queue_->EndGetEvent(result, event);
}

STDMETHODIMP MediaStream::QueueEvent(MediaEventType type, REFGUID extended, HRESULT status, const PROPVARIANT* value) {
    SrwLock guard(lock_);
    return shutdown_ ? MF_E_SHUTDOWN : queue_->QueueEventParamVar(type, extended, status, value);
}

STDMETHODIMP MediaStream::GetMediaSource(IMFMediaSource** source) {
    if (!source) return E_POINTER;
    SrwLock guard(lock_);
    if (shutdown_) return MF_E_SHUTDOWN;
    *source = source_;
    source_->AddRef();
    return S_OK;
}

STDMETHODIMP MediaStream::GetStreamDescriptor(IMFStreamDescriptor** descriptor) {
    if (!descriptor) return E_POINTER;
    SrwLock guard(lock_);
    if (shutdown_) return MF_E_SHUTDOWN;
    return descriptor_.CopyTo(descriptor);
}

STDMETHODIMP MediaStream::RequestSample(IUnknown* token) {
    SrwLock guard(lock_);
    if (shutdown_) return MF_E_SHUTDOWN;
    if (state_ != MF_STREAM_STATE_RUNNING) return MF_E_INVALIDREQUEST;
    tokens_.emplace_back(token);
    SetEvent(requestEvent_);
    return S_OK;
}

STDMETHODIMP MediaStream::SetStreamState(MF_STREAM_STATE state) {
    MF_STREAM_STATE current;
    {
        SrwLock guard(lock_);
        if (shutdown_) return MF_E_SHUTDOWN;
        current = state_;
        if (state == current) return S_OK;
        if (state == MF_STREAM_STATE_PAUSED) {
            if (current != MF_STREAM_STATE_RUNNING) return MF_E_INVALID_STATE_TRANSITION;
            state_ = state;
            return S_OK;
        }
        if (state == MF_STREAM_STATE_RUNNING && current == MF_STREAM_STATE_PAUSED) {
            state_ = state;
            return S_OK;
        }
    }
    if (state == MF_STREAM_STATE_STOPPED) return Stop();
    if (state == MF_STREAM_STATE_RUNNING) return Start(nullptr);
    return MF_E_INVALID_STATE_TRANSITION;
}

STDMETHODIMP MediaStream::GetStreamState(MF_STREAM_STATE* state) {
    if (!state) return E_POINTER;
    SrwLock guard(lock_);
    if (shutdown_) return MF_E_SHUTDOWN;
    *state = state_;
    return S_OK;
}

HRESULT MediaStream::SetAllocator(IUnknown* allocator) {
    if (!allocator) return E_POINTER;
    SrwLock guard(lock_);
    if (shutdown_) return MF_E_SHUTDOWN;
    if (state_ == MF_STREAM_STATE_RUNNING) return MF_E_INVALIDREQUEST;
    allocator_.Reset();
    RETURN_IF_FAILED(allocator->QueryInterface(IID_PPV_ARGS(&allocator_)));
    externalAllocator_ = true;
    return S_OK;
}

HRESULT MediaStream::SetD3DManager(IUnknown* manager) {
    SrwLock guard(lock_);
    if (shutdown_) return MF_E_SHUTDOWN;
    d3dManager_ = manager;
    return S_OK;
}

HRESULT MediaStream::PrepareAllocator() {
    if (!externalAllocator_) {
        allocator_.Reset();
        RETURN_IF_FAILED(MFCreateVideoSampleAllocatorEx(IID_PPV_ARGS(&allocator_)));
    }
    if (d3dManager_) {
        // Без GPU остаётся обычная память — это не ошибка.
        allocator_->SetDirectXManager(d3dManager_.Get());
    }
    return allocator_->InitializeSampleAllocator(kAllocatorSamples, type_.Get());
}

HRESULT MediaStream::Start(IMFMediaType* requested) {
    StopThread();
    SrwLock guard(lock_);
    if (shutdown_) return MF_E_SHUTDOWN;

    ComPtr<IMFMediaType> type = requested;
    if (!type) {
        ComPtr<IMFMediaTypeHandler> handler;
        RETURN_IF_FAILED(descriptor_->GetMediaTypeHandler(&handler));
        RETURN_IF_FAILED(handler->GetCurrentMediaType(&type));
    }
    GUID subtype;
    UINT32 width, height;
    RETURN_IF_FAILED(type->GetGUID(MF_MT_SUBTYPE, &subtype));
    RETURN_IF_FAILED(MFGetAttributeSize(type.Get(), MF_MT_FRAME_SIZE, &width, &height));
    if (subtype != MFVideoFormat_NV12 && subtype != MFVideoFormat_YUY2) return MF_E_INVALIDMEDIATYPE;
    type_ = type;
    subtype_ = subtype;
    width_ = width;
    height_ = height;

    RETURN_IF_FAILED(PrepareAllocator());
    tokens_.clear();
    ResetEvent(stopEvent_);
    RETURN_IF_FAILED(queue_->QueueEventParamVar(MEStreamStarted, GUID_NULL, S_OK, nullptr));
    state_ = MF_STREAM_STATE_RUNNING;
    thread_ = CreateThread(nullptr, 0, ThreadEntry, this, 0, nullptr);
    return thread_ ? S_OK : HRESULT_FROM_WIN32(GetLastError());
}

HRESULT MediaStream::Stop() {
    StopThread();
    SrwLock guard(lock_);
    if (shutdown_) return MF_E_SHUTDOWN;
    if (state_ == MF_STREAM_STATE_STOPPED) return S_OK;
    state_ = MF_STREAM_STATE_STOPPED;
    tokens_.clear();
    if (allocator_) allocator_->UninitializeSampleAllocator();
    return queue_->QueueEventParamVar(MEStreamStopped, GUID_NULL, S_OK, nullptr);
}

void MediaStream::StopThread() {
    HANDLE thread;
    {
        SrwLock guard(lock_);
        thread = thread_;
        thread_ = nullptr;
        if (stopEvent_) SetEvent(stopEvent_);
    }
    if (thread) {
        WaitForSingleObject(thread, INFINITE);
        CloseHandle(thread);
    }
}

void MediaStream::Shutdown() {
    StopThread();
    SrwLock guard(lock_);
    if (shutdown_) return;
    shutdown_ = true;
    state_ = MF_STREAM_STATE_STOPPED;
    tokens_.clear();
    if (allocator_) allocator_->UninitializeSampleAllocator();
    allocator_.Reset();
    d3dManager_.Reset();
    queue_->Shutdown();
    source_ = nullptr;
}

DWORD WINAPI MediaStream::ThreadEntry(void* self) {
    SetThreadPriority(GetCurrentThread(), THREAD_PRIORITY_ABOVE_NORMAL);
    const HRESULT hr = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
    static_cast<MediaStream*>(self)->Run();
    if (SUCCEEDED(hr)) CoUninitialize();
    return 0;
}

void MediaStream::Run() {
    FrameReader reader;
    const HANDLE handles[] = {stopEvent_, requestEvent_};
    while (WaitForMultipleObjects(2, handles, FALSE, INFINITE) != WAIT_OBJECT_0) {
        for (;;) {
            {
                SrwLock guard(lock_);
                if (tokens_.empty() || state_ != MF_STREAM_STATE_RUNNING) break;
            }
            if (!reader.WaitNext(stopEvent_)) return;
            ComPtr<IUnknown> token;
            {
                SrwLock guard(lock_);
                if (tokens_.empty()) break;
                token = tokens_.front();
                tokens_.erase(tokens_.begin());
            }
            const HRESULT hr = Deliver(reader, token.Get());
            if (hr == MF_E_SAMPLEALLOCATOR_EMPTY) {
                // Приложение ещё держит все буферы: возвращаем запрос и пробуем в следующий такт.
                SrwLock guard(lock_);
                tokens_.insert(tokens_.begin(), token);
            } else if (FAILED(hr)) {
                SrwLock guard(lock_);
                if (!shutdown_) queue_->QueueEventParamVar(MEError, GUID_NULL, hr, nullptr);
                return;
            }
        }
    }
}

HRESULT MediaStream::CreateSample(IMFSample** sample) {
    ComPtr<IMFVideoSampleAllocator> allocator;
    {
        SrwLock guard(lock_);
        allocator = allocator_;
    }
    return allocator ? allocator->AllocateSample(sample) : MF_E_SHUTDOWN;
}

HRESULT MediaStream::Deliver(FrameReader& reader, IUnknown* token) {
    ComPtr<IMFSample> sample;
    RETURN_IF_FAILED(CreateSample(&sample));
    ComPtr<IMFMediaBuffer> buffer;
    RETURN_IF_FAILED(sample->GetBufferByIndex(0, &buffer));

    const bool nv12 = subtype_ == MFVideoFormat_NV12;
    FrameTarget target = {nv12 ? PixelFormat::NV12 : PixelFormat::YUY2, width_, height_, nullptr, 0, nullptr};
    const DWORD size = nv12 ? width_ * height_ * 3 / 2 : width_ * height_ * 2;

    ComPtr<IMF2DBuffer2> buffer2d;
    if (SUCCEEDED(buffer.As(&buffer2d))) {
        BYTE *scanline = nullptr, *start = nullptr;
        LONG pitch = 0;
        DWORD length = 0;
        RETURN_IF_FAILED(buffer2d->Lock2DSize(MF2DBuffer_LockFlags_Write, &scanline, &pitch, &start, &length));
        const HRESULT bounds = pitch > 0 && uint64_t(pitch) * height_ * (nv12 ? 3 : 2) / 2 <= length ? S_OK : E_BOUNDS;
        if (SUCCEEDED(bounds)) {
            target.data = scanline;
            target.stride = pitch;
            target.uv = scanline + size_t(pitch) * height_;
            reader.Render(target);
        }
        buffer2d->Unlock2D();
        RETURN_IF_FAILED(bounds);
        DWORD contiguous = 0;
        if (SUCCEEDED(buffer2d->GetContiguousLength(&contiguous))) buffer->SetCurrentLength(contiguous);
    } else {
        BYTE* data = nullptr;
        DWORD capacity = 0;
        RETURN_IF_FAILED(buffer->Lock(&data, &capacity, nullptr));
        if (capacity >= size) {
            target.data = data;
            target.stride = nv12 ? width_ : width_ * 2;
            target.uv = data + size_t(width_) * height_;
            reader.Render(target);
        }
        buffer->Unlock();
        if (capacity < size) return E_BOUNDS;
        RETURN_IF_FAILED(buffer->SetCurrentLength(size));
    }

    RETURN_IF_FAILED(sample->SetSampleTime(MFGetSystemTime()));
    RETURN_IF_FAILED(sample->SetSampleDuration(10'000'000 / kFps));
    if (token) RETURN_IF_FAILED(sample->SetUnknown(MFSampleExtension_Token, token));

    SrwLock guard(lock_);
    if (shutdown_ || state_ == MF_STREAM_STATE_STOPPED) return S_OK;
    return queue_->QueueEventParamUnk(MEMediaSample, GUID_NULL, S_OK, sample.Get());
}

// ---------------------------------------------------------------- MediaSource

HRESULT MediaSource::Initialize(IMFAttributes* activatorAttributes) {
    RETURN_IF_FAILED(MFCreateEventQueue(&queue_));
    RETURN_IF_FAILED(MFCreateAttributes(&attributes_, 8));
    if (activatorAttributes) RETURN_IF_FAILED(activatorAttributes->CopyAllItems(attributes_.Get()));
    AddSensorProfiles(attributes_.Get());

    stream_.Attach(new (std::nothrow) MediaStream());
    if (!stream_) return E_OUTOFMEMORY;
    RETURN_IF_FAILED(stream_->Initialize(this));
    ComPtr<IMFStreamDescriptor> descriptor;
    RETURN_IF_FAILED(stream_->GetStreamDescriptor(&descriptor));
    RETURN_IF_FAILED(MFCreatePresentationDescriptor(1, descriptor.GetAddressOf(), &presentation_));
    return presentation_->SelectStream(0);
}

STDMETHODIMP MediaSource::QueryInterface(REFIID iid, void** out) {
    if (!out) return E_POINTER;
    *out = nullptr;
    if (iid == __uuidof(IUnknown) || iid == __uuidof(IMFMediaEventGenerator) || iid == __uuidof(IMFMediaSource) ||
        iid == __uuidof(IMFMediaSourceEx)) {
        *out = static_cast<IMFMediaSourceEx*>(this);
    } else if (iid == __uuidof(IMFGetService)) {
        *out = static_cast<IMFGetService*>(this);
    } else if (iid == __uuidof(IKsControl)) {
        *out = static_cast<IKsControl*>(this);
    } else if (iid == __uuidof(IMFSampleAllocatorControl)) {
        *out = static_cast<IMFSampleAllocatorControl*>(this);
    } else {
        return E_NOINTERFACE;
    }
    AddRef();
    return S_OK;
}

STDMETHODIMP_(ULONG) MediaSource::Release() {
    const ULONG refs = --refs_;
    if (!refs) {
        if (stream_) stream_->Shutdown();
        delete this;
    }
    return refs;
}

STDMETHODIMP MediaSource::GetEvent(DWORD flags, IMFMediaEvent** event) {
    ComPtr<IMFMediaEventQueue> queue;
    {
        SrwLock guard(lock_);
        if (shutdown_) return MF_E_SHUTDOWN;
        queue = queue_;
    }
    return queue->GetEvent(flags, event);
}

STDMETHODIMP MediaSource::BeginGetEvent(IMFAsyncCallback* callback, IUnknown* state) {
    SrwLock guard(lock_);
    return shutdown_ ? MF_E_SHUTDOWN : queue_->BeginGetEvent(callback, state);
}

STDMETHODIMP MediaSource::EndGetEvent(IMFAsyncResult* result, IMFMediaEvent** event) {
    SrwLock guard(lock_);
    return shutdown_ ? MF_E_SHUTDOWN : queue_->EndGetEvent(result, event);
}

STDMETHODIMP MediaSource::QueueEvent(MediaEventType type, REFGUID extended, HRESULT status, const PROPVARIANT* value) {
    SrwLock guard(lock_);
    return shutdown_ ? MF_E_SHUTDOWN : queue_->QueueEventParamVar(type, extended, status, value);
}

STDMETHODIMP MediaSource::GetCharacteristics(DWORD* characteristics) {
    if (!characteristics) return E_POINTER;
    SrwLock guard(lock_);
    if (shutdown_) return MF_E_SHUTDOWN;
    *characteristics = MFMEDIASOURCE_IS_LIVE;
    return S_OK;
}

STDMETHODIMP MediaSource::CreatePresentationDescriptor(IMFPresentationDescriptor** descriptor) {
    if (!descriptor) return E_POINTER;
    SrwLock guard(lock_);
    return shutdown_ ? MF_E_SHUTDOWN : presentation_->Clone(descriptor);
}

STDMETHODIMP MediaSource::Start(IMFPresentationDescriptor* descriptor, const GUID* format, const PROPVARIANT* position) {
    if (!descriptor || !position) return E_INVALIDARG;
    if (format && *format != GUID_NULL) return MF_E_UNSUPPORTED_TIME_FORMAT;
    SrwLock guard(lock_);
    if (shutdown_) return MF_E_SHUTDOWN;

    DWORD count = 0;
    RETURN_IF_FAILED(descriptor->GetStreamDescriptorCount(&count));
    if (count != 1) return E_INVALIDARG;
    BOOL selected = FALSE;
    ComPtr<IMFStreamDescriptor> streamDescriptor;
    RETURN_IF_FAILED(descriptor->GetStreamDescriptorByIndex(0, &selected, &streamDescriptor));

    if (selected) {
        ComPtr<IMFMediaTypeHandler> handler;
        ComPtr<IMFMediaType> type;
        RETURN_IF_FAILED(streamDescriptor->GetMediaTypeHandler(&handler));
        RETURN_IF_FAILED(handler->GetCurrentMediaType(&type));
        RETURN_IF_FAILED(queue_->QueueEventParamUnk(streamAnnounced_ ? MEUpdatedStream : MENewStream, GUID_NULL, S_OK,
                                                    static_cast<IMFMediaStream2*>(stream_.Get())));
        streamAnnounced_ = true;
        RETURN_IF_FAILED(stream_->Start(type.Get()));
    } else {
        RETURN_IF_FAILED(stream_->Stop());
    }

    PROPVARIANT time;
    PropVariantInit(&time);
    time.vt = VT_I8;
    time.hVal.QuadPart = MFGetSystemTime();
    return queue_->QueueEventParamVar(MESourceStarted, GUID_NULL, S_OK, &time);
}

STDMETHODIMP MediaSource::Stop() {
    SrwLock guard(lock_);
    if (shutdown_) return MF_E_SHUTDOWN;
    RETURN_IF_FAILED(stream_->Stop());
    return queue_->QueueEventParamVar(MESourceStopped, GUID_NULL, S_OK, nullptr);
}

STDMETHODIMP MediaSource::Pause() { return MF_E_INVALID_STATE_TRANSITION; }  // живой источник не ставится на паузу

STDMETHODIMP MediaSource::Shutdown() {
    SrwLock guard(lock_);
    if (shutdown_) return MF_E_SHUTDOWN;
    shutdown_ = true;
    stream_->Shutdown();
    queue_->Shutdown();
    return S_OK;
}

STDMETHODIMP MediaSource::GetSourceAttributes(IMFAttributes** attributes) {
    if (!attributes) return E_POINTER;
    SrwLock guard(lock_);
    return shutdown_ ? MF_E_SHUTDOWN : attributes_.CopyTo(attributes);
}

STDMETHODIMP MediaSource::GetStreamAttributes(DWORD stream, IMFAttributes** attributes) {
    if (!attributes) return E_POINTER;
    *attributes = nullptr;
    SrwLock guard(lock_);
    if (shutdown_) return MF_E_SHUTDOWN;
    if (stream != kStreamId) return MF_E_INVALIDSTREAMNUMBER;
    *attributes = stream_->attributes();
    (*attributes)->AddRef();
    return S_OK;
}

STDMETHODIMP MediaSource::SetD3DManager(IUnknown* manager) {
    SrwLock guard(lock_);
    return shutdown_ ? MF_E_SHUTDOWN : stream_->SetD3DManager(manager);
}

STDMETHODIMP MediaSource::GetService(REFGUID, REFIID, void** object) {
    if (object) *object = nullptr;
    return MF_E_UNSUPPORTED_SERVICE;
}

// Аппаратных свойств у камеры нет. Этот код ошибки сообщает Windows именно об этом.
STDMETHODIMP MediaSource::KsProperty(PKSPROPERTY, ULONG, void*, ULONG, ULONG*) {
    return HRESULT_FROM_WIN32(ERROR_SET_NOT_FOUND);
}
STDMETHODIMP MediaSource::KsMethod(PKSMETHOD, ULONG, void*, ULONG, ULONG*) {
    return HRESULT_FROM_WIN32(ERROR_SET_NOT_FOUND);
}
STDMETHODIMP MediaSource::KsEvent(PKSEVENT, ULONG, void*, ULONG, ULONG*) {
    return HRESULT_FROM_WIN32(ERROR_SET_NOT_FOUND);
}

STDMETHODIMP MediaSource::SetDefaultAllocator(DWORD stream, IUnknown* allocator) {
    SrwLock guard(lock_);
    if (shutdown_) return MF_E_SHUTDOWN;
    return stream == kStreamId ? stream_->SetAllocator(allocator) : MF_E_INVALIDSTREAMNUMBER;
}

STDMETHODIMP MediaSource::GetAllocatorUsage(DWORD stream, DWORD* inputStream, MFSampleAllocatorUsage* usage) {
    if (!inputStream || !usage) return E_POINTER;
    if (stream != kStreamId) return MF_E_INVALIDSTREAMNUMBER;
    *inputStream = stream;
    *usage = MFSampleAllocatorUsage_UsesProvidedAllocator;
    return S_OK;
}

}  // namespace phonecam
