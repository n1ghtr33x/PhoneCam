// Проверяет обе виртуальные камеры без регистрации в системе: сама пишет кадры в общую память,
// загружает DLL напрямую и читает кадры через Media Foundation Source Reader и граф DirectShow.
#include <windows.h>
#include <dshow.h>
#include <mfapi.h>
#include <mfidl.h>
#include <mfreadwrite.h>
#include <shlobj.h>
#include <wrl/client.h>

#include <atomic>
#include <cstdio>
#include <string>
#include <thread>

#include "../Common/SharedFrames.h"

using Microsoft::WRL::ComPtr;
using namespace phonecam;

namespace {

constexpr CLSID kMfClsid = {0x6e0b7c53, 0x5e2f, 0x4b0c, {0x9b, 0x2d, 0x7a, 0x1c, 0x4d, 0x3f, 0x8e, 0x21}};
constexpr CLSID kDsClsid = {0xa4c0f2d7, 0x3b61, 0x4e8a, {0x8f, 0x15, 0x2c, 0x9d, 0x6e, 0x7b, 0x1a, 0x43}};
constexpr CLSID kSampleGrabber = {0xC1F400A0, 0x3F08, 0x11d3, {0x9F, 0x0B, 0x00, 0x60, 0x08, 0x03, 0x9E, 0x37}};
constexpr CLSID kNullRenderer = {0xC1F400A4, 0x3F08, 0x11d3, {0x9F, 0x0B, 0x00, 0x60, 0x08, 0x03, 0x9E, 0x37}};

// Интерфейсы из qedit.h, которого больше нет в Windows SDK.
MIDL_INTERFACE("0579154A-2B53-4994-B0D0-E773148EFF85")
ISampleGrabberCB : public IUnknown {
    virtual HRESULT STDMETHODCALLTYPE SampleCB(double time, IMediaSample* sample) = 0;
    virtual HRESULT STDMETHODCALLTYPE BufferCB(double time, BYTE* buffer, long length) = 0;
};
MIDL_INTERFACE("6B652FFF-11FE-4fce-92AD-0266B5D7C78F")
ISampleGrabber : public IUnknown {
    virtual HRESULT STDMETHODCALLTYPE SetOneShot(BOOL oneShot) = 0;
    virtual HRESULT STDMETHODCALLTYPE SetMediaType(const AM_MEDIA_TYPE* type) = 0;
    virtual HRESULT STDMETHODCALLTYPE GetConnectedMediaType(AM_MEDIA_TYPE* type) = 0;
    virtual HRESULT STDMETHODCALLTYPE SetBufferSamples(BOOL buffer) = 0;
    virtual HRESULT STDMETHODCALLTYPE GetCurrentBuffer(long* size, long* buffer) = 0;
    virtual HRESULT STDMETHODCALLTYPE GetCurrentSample(IMediaSample** sample) = 0;
    virtual HRESULT STDMETHODCALLTYPE SetCallback(ISampleGrabberCB* callback, long method) = 0;
};

int g_failures = 0;
bool g_phone = false;
uint64_t g_lastHash = 0;
int g_unique = 0;

bool Check(bool ok, const char* what) {
    printf("  [%s] %s\n", ok ? "ok" : "FAIL", what);
    if (!ok) ++g_failures;
    return ok;
}

bool Check(HRESULT hr, const char* what) {
    if (FAILED(hr)) printf("  hr=0x%08lX\n", hr);
    return Check(SUCCEEDED(hr), what);
}

double Seconds() {
    LARGE_INTEGER f, c;
    QueryPerformanceFrequency(&f);
    QueryPerformanceCounter(&c);
    return double(c.QuadPart) / f.QuadPart;
}

// Писатель кадров: левая половина темнее правой, цвет постоянный.
class Writer {
public:
    static constexpr uint8_t kLeft = 60, kRight = 200, kU = 90, kV = 160;

    Writer() {
        wchar_t base[MAX_PATH];
        SHGetFolderPathW(nullptr, CSIDL_COMMON_APPDATA, nullptr, 0, base);
        const std::wstring directory = std::wstring(base) + L"\\PhoneCam";
        CreateDirectoryW(directory.c_str(), nullptr);
        file_ = CreateFileW((directory + L"\\framesSelfTest-1.bin").c_str(), GENERIC_READ | GENERIC_WRITE,
                            FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr, CREATE_ALWAYS,
                            FILE_ATTRIBUTE_TEMPORARY | FILE_FLAG_DELETE_ON_CLOSE, nullptr);
        mapping_ = CreateFileMappingW(file_, nullptr, PAGE_READWRITE, 0, DWORD(kSharedSize), nullptr);
        base_ = static_cast<uint8_t*>(MapViewOfFile(mapping_, FILE_MAP_WRITE, 0, 0, 0));
        if (!base_) return;
        for (int i = 0; i < 2; ++i)
            events_[i] = CreateEventW(nullptr, TRUE, FALSE, i ? L"Global\\PhoneCamSelfTest.Frame1" : L"Global\\PhoneCamSelfTest.Frame0");
        auto& h = header();
        h.version = kSharedVersion;
        h.slotCount = kSlotCount;
        h.slotSize = kSlotSize;
        h.magic = kSharedMagic;
    }
    ~Writer() {
        Stop();
        if (base_) UnmapViewOfFile(base_);
        CloseHandle(mapping_);
        CloseHandle(file_);
        for (HANDLE e : events_)
            if (e) CloseHandle(e);
    }
    bool ok() const { return base_ != nullptr; }
    void Start(uint32_t width, uint32_t height, DWORD interval = 16) {
        Stop();
        run_ = true;
        thread_ = std::thread([=, this] {
            timeBeginPeriod(1);
            while (run_) {
                Write(width, height);
                Sleep(interval);
            }
            timeEndPeriod(1);
        });
        Sleep(100);
    }
    void Stop() {
        run_ = false;
        if (thread_.joinable()) thread_.join();
        if (base_) header().state = 0;
    }

private:
    SharedHeader& header() { return *reinterpret_cast<SharedHeader*>(base_); }
    void Write(uint32_t width, uint32_t height) {
        const uint64_t frame = header().latestFrame + 1;
        uint8_t* slot = base_ + kPageSize + (frame % kSlotCount) * kSlotSize;
        auto& s = *reinterpret_cast<SlotHeader*>(slot);
        InterlockedIncrement(&s.lock);
        s.width = width;
        s.height = height;
        s.stride = width;
        s.frame = frame;
        uint8_t* p = slot + kPageSize;
        for (uint32_t y = 0; y < height; ++y) {
            memset(p + y * width, kLeft, width / 2);
            memset(p + y * width + width / 2, kRight, width / 2);
        }
        uint8_t* uv = p + width * height;
        for (uint32_t i = 0; i < width * height / 2; i += 2) {
            uv[i] = kU;
            uv[i + 1] = kV;
        }
        InterlockedIncrement(&s.lock);
        header().latestFrame = frame;
        header().lastWriteTick = GetTickCount64();
        header().state = 1;
        ResetEvent(events_[(frame + 1) % 2]);
        SetEvent(events_[frame % 2]);
    }

    HANDLE file_ = nullptr, mapping_ = nullptr, events_[2] = {};
    uint8_t* base_ = nullptr;
    std::atomic<bool> run_{false};
    std::thread thread_;
};

// true, если в кадре тестовая картинка писателя.
bool IsTestPattern(const uint8_t* data, bool nv12, uint32_t w, uint32_t h) {
    const auto luma = [&](uint32_t x, uint32_t y) { return nv12 ? data[y * w + x] : data[(y * w + x) * 2]; };
    const uint32_t x = w / 4 * 2 / 2 & ~1u, y = h / 2;
    const uint8_t u = nv12 ? data[w * h + y / 2 * w + x] : data[(y * w + x) * 2 + 1];
    const uint8_t v = nv12 ? data[w * h + y / 2 * w + x + 1] : data[(y * w + x) * 2 + 3];
    return luma(w / 4, h / 2) == Writer::kLeft && luma(w * 3 / 4, h - 1) == Writer::kRight && u == Writer::kU &&
           v == Writer::kV;
}

// true для заглушки: ровный тёмный фон и светлые пиксели текста. У снимка с камеры фон не бывает ровным из-за шума.
bool IsPlaceholder(const uint8_t* data, bool nv12, uint32_t w, uint32_t h) {
    uint32_t bright = 0, flat = 0;
    const uint8_t corner = data[0];
    for (uint32_t i = 0; i < w * h; ++i) {
        const uint8_t y = data[nv12 ? i : i * 2];
        bright += y > 180;
        flat += y == corner;
    }
    return corner > 30 && corner < 50 && flat > w * h / 10 * 9 && bright > w * h / 500 && bright < w * h / 20;
}

template <typename T>
HRESULT CreateFromDll(const wchar_t* path, REFCLSID clsid, T** out) {
    HMODULE module = LoadLibraryW(path);
    if (!module) return HRESULT_FROM_WIN32(GetLastError());
    const auto get = reinterpret_cast<LPFNGETCLASSOBJECT>(GetProcAddress(module, "DllGetClassObject"));
    if (!get) return E_FAIL;
    ComPtr<IClassFactory> factory;
    const HRESULT hr = get(clsid, IID_PPV_ARGS(&factory));
    return FAILED(hr) ? hr : factory->CreateInstance(nullptr, IID_PPV_ARGS(out));
}

void TestMediaFoundation(const wchar_t* path, Writer& writer) {
    printf("Media Foundation\n");
    ComPtr<IMFActivate> activate;
    if (!Check(CreateFromDll(path, kMfClsid, activate.GetAddressOf()), "IMFActivate из DLL")) return;
    ComPtr<IMFMediaSource> source;
    if (!Check(activate->ActivateObject(IID_PPV_ARGS(&source)), "ActivateObject")) return;
    ComPtr<IMFSourceReader> reader;
    if (!Check(MFCreateSourceReaderFromMediaSource(source.Get(), nullptr, &reader), "Source Reader")) return;

    DWORD index = 0;
    for (ComPtr<IMFMediaType> type; SUCCEEDED(reader->GetNativeMediaType(0, index, &type)); ++index, type.Reset()) {
        GUID subtype;
        UINT32 w = 0, h = 0;
        type->GetGUID(MF_MT_SUBTYPE, &subtype);
        MFGetAttributeSize(type.Get(), MF_MT_FRAME_SIZE, &w, &h);
        const bool nv12 = subtype == MFVideoFormat_NV12;
        printf(" %s %ux%u\n", nv12 ? "NV12" : "YUY2", w, h);

        for (const bool live : {true, false}) {
            if (live) {
                writer.Start(index % 2 ? 1920 : 1280, index % 2 ? 1080 : 720);  // заодно проверяет масштабирование
            } else {
                writer.Stop();
            }
            if (!Check(reader->SetCurrentMediaType(0, nullptr, type.Get()), "выбор формата")) return;
            int frames = 0, good = 0;
            double begin = 0, end = 0;
            while (frames < 60) {
                DWORD flags = 0;
                ComPtr<IMFSample> sample;
                const HRESULT hr = reader->ReadSample(0, 0, nullptr, &flags, nullptr, &sample);
                if (FAILED(hr) || (flags & MF_SOURCE_READERF_ERROR)) {
                    Check(FAILED(hr) ? hr : E_FAIL, "ReadSample");
                    return;
                }
                if (!sample) continue;
                end = Seconds();
                if (!frames++) begin = end;
                ComPtr<IMFMediaBuffer> buffer;
                BYTE* data;
                DWORD length;
                sample->ConvertToContiguousBuffer(&buffer);
                buffer->Lock(&data, nullptr, &length);
                if (length == w * h * (nv12 ? 3 : 4) / 2)
                    good += live ? IsTestPattern(data, nv12, w, h) : IsPlaceholder(data, nv12, w, h);
                buffer->Unlock();
            }
            const double fps = (frames - 1) / (end - begin);
            printf("  %s: %d/%d, %.1f fps\n", live ? "кадры студии" : "заглушка", good, frames, fps);
            Check(good >= 58, "содержимое кадров");
            Check(fps > 27 && fps < 33, "частота около 30");
        }
    }
    Check(index == 4, "четыре формата");

    // Сеть замерла: новый кадр раз в 200 мс, но камера обязана держать 30 fps, повторяя последний.
    writer.Start(1280, 720, 200);
    int frames = 0;
    double begin = 0, end = 0;
    while (frames < 60) {
        DWORD flags = 0;
        ComPtr<IMFSample> sample;
        const HRESULT hr = reader->ReadSample(0, 0, nullptr, &flags, nullptr, &sample);
        if (FAILED(hr)) {
            Check(hr, "ReadSample");
            return;
        }
        if (!sample) continue;
        end = Seconds();
        if (!frames++) begin = end;
    }
    writer.Stop();
    const double fps = (frames - 1) / (end - begin);
    printf(" Редкие кадры: %.1f fps\n", fps);
    Check(fps > 29 && fps < 31, "частота при редких кадрах");
    reader.Reset();
    source->Shutdown();
}

bool IsSimulatorPattern(const uint8_t* data, bool nv12, uint32_t w, uint32_t h);

class Grabber final : public ISampleGrabberCB {
public:
    bool nv12 = true, live = true, system = false;
    uint32_t width = 0, height = 0;
    std::atomic<int> frames{0}, good{0};
    double begin = 0, end = 0;

    STDMETHODIMP QueryInterface(REFIID iid, void** out) override {
        if (iid != __uuidof(IUnknown) && iid != __uuidof(ISampleGrabberCB)) return E_NOINTERFACE;
        *out = this;
        return S_OK;
    }
    STDMETHODIMP_(ULONG) AddRef() override { return 2; }
    STDMETHODIMP_(ULONG) Release() override { return 1; }
    STDMETHODIMP SampleCB(double, IMediaSample*) override { return S_OK; }
    STDMETHODIMP BufferCB(double, BYTE* data, long length) override {
        end = Seconds();
        if (!frames) begin = end;
        if (uint32_t(length) == width * height * (nv12 ? 3 : 4) / 2)
            good += !live    ? IsPlaceholder(data, nv12, width, height)
                    : system ? IsSimulatorPattern(data, nv12, width, height)
                             : IsTestPattern(data, nv12, width, height);
        ++frames;
        return S_OK;
    }
};

void TestDirectShow(const wchar_t* path, Writer& writer) {
    printf("DirectShow\n");
    for (int index = 0; index < 4; ++index) {
        for (const bool live : {true, false}) {
            live ? writer.Start(1280, 720) : writer.Stop();
            ComPtr<IBaseFilter> camera, grabberFilter, sink;
            ComPtr<IGraphBuilder> graph;
            ComPtr<ICaptureGraphBuilder2> builder;
            ComPtr<ISampleGrabber> grabber;
            if (!Check(CreateFromDll(path, kDsClsid, camera.GetAddressOf()), "фильтр из DLL")) return;
            CoCreateInstance(CLSID_FilterGraph, nullptr, CLSCTX_INPROC, IID_PPV_ARGS(&graph));
            CoCreateInstance(CLSID_CaptureGraphBuilder2, nullptr, CLSCTX_INPROC, IID_PPV_ARGS(&builder));
            if (FAILED(CoCreateInstance(kSampleGrabber, nullptr, CLSCTX_INPROC, IID_PPV_ARGS(&grabberFilter))) ||
                FAILED(CoCreateInstance(kNullRenderer, nullptr, CLSCTX_INPROC, IID_PPV_ARGS(&sink)))) {
                printf("  qedit.dll недоступна, тест пропущен\n");
                return;
            }
            grabberFilter.As(&grabber);
            builder->SetFiltergraph(graph.Get());
            graph->AddFilter(camera.Get(), L"PhoneCam");
            graph->AddFilter(grabberFilter.Get(), L"Grabber");
            graph->AddFilter(sink.Get(), L"Null");

            // FindInterface с категорией CAPTURE — именно так камеру настраивают OBS и браузеры.
            ComPtr<IAMStreamConfig> config;
            if (!Check(builder->FindInterface(&PIN_CATEGORY_CAPTURE, &MEDIATYPE_Video, camera.Get(),
                                              IID_IAMStreamConfig, reinterpret_cast<void**>(config.GetAddressOf())),
                       "IAMStreamConfig"))
                return;
            AM_MEDIA_TYPE* type = nullptr;
            VIDEO_STREAM_CONFIG_CAPS caps;
            if (!Check(config->GetStreamCaps(index, &type, reinterpret_cast<BYTE*>(&caps)), "GetStreamCaps")) return;
            Grabber callback;
            callback.live = live;
            callback.nv12 = type->subtype != MEDIASUBTYPE_YUY2;
            callback.width = caps.MaxOutputSize.cx;
            callback.height = caps.MaxOutputSize.cy;
            printf(" %s %ux%u\n", callback.nv12 ? "NV12" : "YUY2", callback.width, callback.height);
            Check(config->SetFormat(type), "SetFormat");
            CoTaskMemFree(type->pbFormat);
            CoTaskMemFree(type);
            grabber->SetCallback(&callback, 1);
            if (!Check(builder->RenderStream(&PIN_CATEGORY_CAPTURE, &MEDIATYPE_Video, camera.Get(),
                                             grabberFilter.Get(), sink.Get()),
                       "RenderStream"))
                return;
            ComPtr<IMediaControl> control;
            graph.As(&control);
            Check(control->Run(), "Run");
            Sleep(2200);
            Check(control->Stop(), "Stop");
            const int frames = callback.frames;
            const double fps = (frames - 1) / (callback.end - callback.begin);
            printf("  %s: %d/%d, %.1f fps\n", live ? "кадры студии" : "заглушка", callback.good.load(), frames, fps);
            Check(frames > 50 && callback.good >= frames - 2, "содержимое кадров");
            Check(fps > 27 && fps < 33, "частота около 30");
        }
    }
}

// ---- Проверка установленной камеры: VirtualCamTest --system phone|live|placeholder
// phone — настоящий телефон, live — PhoneSim, placeholder — студия без телефона.

// Яркость четвертей тестовой картинки PhoneSim.
bool IsSimulatorPattern(const uint8_t* data, bool nv12, uint32_t w, uint32_t h) {
    if (g_phone) {
        // Содержимое неизвестно: кадр не должен быть заглушкой и должен отличаться от прошлого (шум матрицы).
        uint64_t hash = 14695981039346656037ull;
        for (size_t i = 0; i < size_t(w) * h; i += 7) hash = (hash ^ data[nv12 ? i : i * 2]) * 1099511628211ull;
        g_unique += hash != g_lastHash;
        g_lastHash = hash;
        return !IsPlaceholder(data, nv12, w, h);
    }
    const auto luma = [&](double x, double y) {
        const size_t i = size_t(uint32_t(y * h)) * w + uint32_t(x * w);
        return int(nv12 ? data[i] : data[i * 2]);
    };
    const auto close = [](int a, int b) { return abs(a - b) <= 4; };
    return close(luma(0.2, 0.3), 50) && close(luma(0.8, 0.3), 100) && close(luma(0.2, 0.7), 150) && close(luma(0.8, 0.7), 200);
}

void TestSystemMediaFoundation(bool live) {
    printf("Камера через Media Foundation\n");
    ComPtr<IMFAttributes> query;
    MFCreateAttributes(&query, 1);
    query->SetGUID(MF_DEVSOURCE_ATTRIBUTE_SOURCE_TYPE, MF_DEVSOURCE_ATTRIBUTE_SOURCE_TYPE_VIDCAP_GUID);
    IMFActivate** devices = nullptr;
    UINT32 count = 0;
    MFEnumDeviceSources(query.Get(), &devices, &count);
    ComPtr<IMFActivate> camera;
    for (UINT32 i = 0; i < count; ++i) {
        wchar_t* name = nullptr;
        UINT32 length = 0;
        devices[i]->GetAllocatedString(MF_DEVSOURCE_ATTRIBUTE_FRIENDLY_NAME, &name, &length);
        char text[256] = {};
        WideCharToMultiByte(CP_UTF8, 0, name ? name : L"", -1, text, sizeof(text), nullptr, nullptr);
        printf("  найдена: %s\n", text);
        if (name && wcsstr(name, L"PhoneCam")) camera = devices[i];
        CoTaskMemFree(name);
        devices[i]->Release();
    }
    CoTaskMemFree(devices);
    if (!Check(camera != nullptr, "PhoneCam в списке камер")) return;

    ComPtr<IMFMediaSource> source;
    if (!Check(camera->ActivateObject(IID_PPV_ARGS(&source)), "открытие камеры")) return;
    ComPtr<IMFSourceReader> reader;
    if (!Check(MFCreateSourceReaderFromMediaSource(source.Get(), nullptr, &reader), "Source Reader")) return;
    int tested = 0;
    for (DWORD index = 0;; ++index) {
        ComPtr<IMFMediaType> type;
        if (FAILED(reader->GetNativeMediaType(0, index, &type))) break;
        GUID subtype;
        UINT32 w = 0, h = 0;
        type->GetGUID(MF_MT_SUBTYPE, &subtype);
        MFGetAttributeSize(type.Get(), MF_MT_FRAME_SIZE, &w, &h);
        const bool nv12 = subtype == MFVideoFormat_NV12;
        if (!nv12 && subtype != MFVideoFormat_YUY2) continue;
        printf(" %s %ux%u\n", nv12 ? "NV12" : "YUY2", w, h);
        ++tested;
        if (!Check(reader->SetCurrentMediaType(0, nullptr, type.Get()), "выбор формата")) return;
        int frames = 0, good = 0;
        double begin = 0, end = 0;
        while (frames < 60) {
            DWORD flags = 0;
            ComPtr<IMFSample> sample;
            const HRESULT hr = reader->ReadSample(0, 0, nullptr, &flags, nullptr, &sample);
            if (FAILED(hr) || (flags & MF_SOURCE_READERF_ERROR)) {
                Check(FAILED(hr) ? hr : E_FAIL, "ReadSample");
                return;
            }
            if (!sample) continue;
            end = Seconds();
            if (!frames++) begin = end;
            ComPtr<IMFMediaBuffer> buffer;
            BYTE* data;
            DWORD length;
            sample->ConvertToContiguousBuffer(&buffer);
            buffer->Lock(&data, nullptr, &length);
            if (length >= w * h * (nv12 ? 3 : 4) / 2)
                good += live ? IsSimulatorPattern(data, nv12, w, h) : IsPlaceholder(data, nv12, w, h);
            buffer->Unlock();
        }
        const double fps = (frames - 1) / (end - begin);
        printf("  %d/%d, %.1f fps, новых кадров %d\n", good, frames, fps, g_unique);
        if (g_phone) Check(g_unique > 45, "кадры меняются");
        g_unique = 0;
        Check(good >= 55, live ? "картинка телефона" : "заглушка");
        Check(fps > 27 && fps < 33, "частота около 30");
    }
    Check(tested >= 4, "четыре формата");
    reader.Reset();
    source->Shutdown();
}

void TestSystemDirectShow(bool live) {
    printf("Камера через DirectShow\n");
    ComPtr<ICreateDevEnum> devices;
    ComPtr<IEnumMoniker> monikers;
    CoCreateInstance(CLSID_SystemDeviceEnum, nullptr, CLSCTX_INPROC, IID_PPV_ARGS(&devices));
    if (devices->CreateClassEnumerator(CLSID_VideoInputDeviceCategory, &monikers, 0) != S_OK) {
        Check(false, "PhoneCam в списке камер");
        return;
    }
    ComPtr<IBaseFilter> camera;
    for (ComPtr<IMoniker> moniker; monikers->Next(1, &moniker, nullptr) == S_OK; moniker.Reset()) {
        ComPtr<IPropertyBag> bag;
        VARIANT name;
        VariantInit(&name);
        if (SUCCEEDED(moniker->BindToStorage(nullptr, nullptr, IID_PPV_ARGS(&bag))) &&
            SUCCEEDED(bag->Read(L"FriendlyName", &name, nullptr)) && wcsstr(name.bstrVal, L"PhoneCam") && !camera)
            Check(moniker->BindToObject(nullptr, nullptr, IID_PPV_ARGS(&camera)), "открытие камеры");
        VariantClear(&name);
    }
    if (!Check(camera != nullptr, "PhoneCam в списке камер")) return;

    ComPtr<IGraphBuilder> graph;
    ComPtr<ICaptureGraphBuilder2> builder;
    ComPtr<IBaseFilter> grabberFilter, sink;
    ComPtr<ISampleGrabber> grabber;
    CoCreateInstance(CLSID_FilterGraph, nullptr, CLSCTX_INPROC, IID_PPV_ARGS(&graph));
    CoCreateInstance(CLSID_CaptureGraphBuilder2, nullptr, CLSCTX_INPROC, IID_PPV_ARGS(&builder));
    CoCreateInstance(kSampleGrabber, nullptr, CLSCTX_INPROC, IID_PPV_ARGS(&grabberFilter));
    CoCreateInstance(kNullRenderer, nullptr, CLSCTX_INPROC, IID_PPV_ARGS(&sink));
    if (!Check(grabberFilter && sink, "qedit.dll")) return;
    grabberFilter.As(&grabber);
    AM_MEDIA_TYPE wanted = {};
    wanted.majortype = MEDIATYPE_Video;
    wanted.subtype = MEDIASUBTYPE_YUY2;
    grabber->SetMediaType(&wanted);
    builder->SetFiltergraph(graph.Get());
    graph->AddFilter(camera.Get(), L"PhoneCam");
    graph->AddFilter(grabberFilter.Get(), L"Grabber");
    graph->AddFilter(sink.Get(), L"Null");
    if (!Check(builder->RenderStream(&PIN_CATEGORY_CAPTURE, &MEDIATYPE_Video, camera.Get(), grabberFilter.Get(), sink.Get()),
               "RenderStream"))
        return;
    AM_MEDIA_TYPE connected = {};
    grabber->GetConnectedMediaType(&connected);
    Grabber callback;
    callback.system = true;
    callback.live = live;
    callback.nv12 = false;
    if (connected.formattype == FORMAT_VideoInfo && connected.pbFormat) {
        const auto& bmi = reinterpret_cast<VIDEOINFOHEADER*>(connected.pbFormat)->bmiHeader;
        callback.width = uint32_t(bmi.biWidth);
        callback.height = uint32_t(abs(bmi.biHeight));
    }
    CoTaskMemFree(connected.pbFormat);
    printf(" YUY2 %ux%u\n", callback.width, callback.height);
    grabber->SetCallback(&callback, 1);
    ComPtr<IMediaControl> control;
    graph.As(&control);
    Check(control->Run(), "Run");
    for (int i = 0; i < 100 && callback.frames < 60; ++i) Sleep(50);
    control->Stop();
    const int frames = callback.frames;
    const double fps = frames > 1 ? (frames - 1) / (callback.end - callback.begin) : 0;
    printf("  %d/%d, %.1f fps, новых кадров %d\n", callback.good.load(), frames, fps, g_unique);
    if (g_phone) Check(g_unique > 45, "кадры меняются");
    Check(frames >= 60 && callback.good >= frames - 5, live ? "картинка телефона" : "заглушка");
    Check(fps > 27 && fps < 33, "частота около 30");
}
}  // namespace

int wmain(int argc, wchar_t** argv) {
    SetConsoleOutputCP(CP_UTF8);
    setvbuf(stdout, nullptr, _IONBF, 0);
    std::wstring directory = argc > 1 ? argv[1] : L"";
    if (directory.empty()) {
        wchar_t self[MAX_PATH];
        GetModuleFileNameW(nullptr, self, MAX_PATH);
        directory = self;
        directory.resize(directory.find_last_of(L'\\'));
    }
    CoInitializeEx(nullptr, COINIT_MULTITHREADED);
    const bool mf = SUCCEEDED(MFStartup(MF_VERSION));
    if (argc > 2 && wcscmp(argv[1], L"--system") == 0) {
        g_phone = wcscmp(argv[2], L"phone") == 0;
        const bool live = g_phone || wcscmp(argv[2], L"live") == 0;
        if (mf) TestSystemMediaFoundation(live);
        TestSystemDirectShow(live);
    } else {
        SetEnvironmentVariableW(L"PHONECAM_TEST_SUFFIX", L"SelfTest");
        Writer writer;
        if (Check(writer.ok(), "общая память")) {
            if (mf) TestMediaFoundation((directory + L"\\PhoneCamMF.dll").c_str(), writer);
            TestDirectShow((directory + L"\\PhoneCamDS.dll").c_str(), writer);
        }
    }
    if (mf) MFShutdown();
    printf(g_failures ? "Ошибок: %d\n" : "Все проверки пройдены\n", g_failures);
    return g_failures ? 1 : 0;
}
