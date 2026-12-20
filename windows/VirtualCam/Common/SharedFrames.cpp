#include "SharedFrames.h"

#include <shlobj.h>

#include <algorithm>
#include <atomic>
#include <cstring>
#include <string>

#include "resource.h"

namespace phonecam {

HMODULE g_module = nullptr;

namespace {

constexpr int kFps = 30;

std::wstring SharedDirectory() {
    wchar_t path[MAX_PATH] = {};
    if (FAILED(SHGetFolderPathW(nullptr, CSIDL_COMMON_APPDATA, nullptr, 0, path))) return {};
    return std::wstring(path) + L"\\PhoneCam\\";
}

// Самопроверка задаёт суффикс, чтобы не смешиваться с открытой студией. В обычной работе он пустой.
std::wstring NameSuffix() {
    wchar_t suffix[32] = {};
    const DWORD length = GetEnvironmentVariableW(L"PHONECAM_TEST_SUFFIX", suffix, 32);
    return length < 32 ? suffix : L"";
}

// Масштабирование одной плоскости с `channels` чередующимися компонентами, билинейно.
void ScalePlane(const uint8_t* src, uint32_t srcStride, uint32_t srcW, uint32_t srcH, uint8_t* dst,
                uint32_t dstStride, uint32_t dstW, uint32_t dstH, uint32_t channels) {
    if (srcW == dstW && srcH == dstH) {
        for (uint32_t y = 0; y < dstH; ++y) memcpy(dst + y * dstStride, src + y * srcStride, dstW * channels);
        return;
    }
    const uint32_t stepX = (srcW << 16) / dstW;
    const uint32_t stepY = (srcH << 16) / dstH;
    for (uint32_t y = 0; y < dstH; ++y) {
        const int64_t sy = std::max<int64_t>(0, int64_t(y) * stepY + stepY / 2 - 32768);
        const uint32_t y0 = std::min<uint32_t>(uint32_t(sy >> 16), srcH - 1);
        const uint32_t y1 = std::min<uint32_t>(y0 + 1, srcH - 1);
        const uint32_t fy = uint32_t(sy >> 8) & 0xFF;
        const uint8_t* a = src + y0 * srcStride;
        const uint8_t* b = src + y1 * srcStride;
        uint8_t* out = dst + y * dstStride;
        for (uint32_t x = 0; x < dstW; ++x) {
            const int64_t sx = std::max<int64_t>(0, int64_t(x) * stepX + stepX / 2 - 32768);
            const uint32_t x0 = std::min<uint32_t>(uint32_t(sx >> 16), srcW - 1) * channels;
            const uint32_t x1 = std::min<uint32_t>(uint32_t(sx >> 16) + 1, srcW - 1) * channels;
            const uint32_t fx = uint32_t(sx >> 8) & 0xFF;
            for (uint32_t c = 0; c < channels; ++c) {
                const uint32_t top = a[x0 + c] * (256 - fx) + a[x1 + c] * fx;
                const uint32_t bottom = b[x0 + c] * (256 - fx) + b[x1 + c] * fx;
                out[x * channels + c] = uint8_t((top * (256 - fy) + bottom * fy + 32768) >> 16);
            }
        }
    }
}

void PackYuy2(const uint8_t* y, const uint8_t* uv, uint32_t stride, const FrameTarget& t) {
    for (uint32_t row = 0; row < t.height; ++row) {
        const uint8_t* ys = y + row * stride;
        const uint8_t* cs = uv + (row / 2) * stride;
        uint8_t* out = t.data + int64_t(row) * t.stride;
        for (uint32_t x = 0; x + 1 < t.width; x += 2) {
            out[x * 2 + 0] = ys[x];
            out[x * 2 + 1] = cs[x];
            out[x * 2 + 2] = ys[x + 1];
            out[x * 2 + 3] = cs[x + 1];
        }
    }
}

// Освобождает дескриптор при выходе из области.
struct Handle {
    HANDLE value = nullptr;
    ~Handle() {
        if (value && value != INVALID_HANDLE_VALUE) CloseHandle(value);
    }
    explicit operator bool() const { return value && value != INVALID_HANDLE_VALUE; }
};

}  // namespace

void ConvertFrame(const uint8_t* y, const uint8_t* uv, uint32_t srcStride, uint32_t srcWidth, uint32_t srcHeight,
                  const FrameTarget& t, std::vector<uint8_t>& scratch) {
    if (t.format == PixelFormat::NV12) {
        ScalePlane(y, srcStride, srcWidth, srcHeight, t.data, t.stride, t.width, t.height, 1);
        ScalePlane(uv, srcStride, srcWidth / 2, srcHeight / 2, t.uv, t.stride, t.width / 2, t.height / 2, 2);
        return;
    }
    if (srcWidth != t.width || srcHeight != t.height) {
        scratch.resize(size_t(t.width) * t.height * 3 / 2);
        uint8_t* chroma = scratch.data() + size_t(t.width) * t.height;
        ScalePlane(y, srcStride, srcWidth, srcHeight, scratch.data(), t.width, t.width, t.height, 1);
        ScalePlane(uv, srcStride, srcWidth / 2, srcHeight / 2, chroma, t.width, t.width / 2, t.height / 2, 2);
        PackYuy2(scratch.data(), chroma, t.width, t);
        return;
    }
    PackYuy2(y, uv, srcStride, t);
}

struct FrameReader::View {
    Handle file;
    Handle mapping;
    const uint8_t* base = nullptr;

    ~View() {
        if (base) UnmapViewOfFile(base);
    }

    const SharedHeader& header() const { return *reinterpret_cast<const SharedHeader*>(base); }
    const uint8_t* slot(uint64_t frame) const { return base + kPageSize + (frame % kSlotCount) * kSlotSize; }

    static std::unique_ptr<View> Open(const std::wstring& path) {
        auto view = std::make_unique<View>();
        view->file.value = CreateFileW(path.c_str(), GENERIC_READ,
                                       FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr, OPEN_EXISTING,
                                       FILE_ATTRIBUTE_NORMAL, nullptr);
        LARGE_INTEGER size = {};
        if (!view->file || !GetFileSizeEx(view->file.value, &size) || uint64_t(size.QuadPart) < kSharedSize)
            return nullptr;
        view->mapping.value = CreateFileMappingW(view->file.value, nullptr, PAGE_READONLY, 0, 0, nullptr);
        if (!view->mapping) return nullptr;
        view->base = static_cast<const uint8_t*>(MapViewOfFile(view->mapping.value, FILE_MAP_READ, 0, 0, kSharedSize));
        if (!view->base) return nullptr;
        const SharedHeader& h = view->header();
        if (h.magic != kSharedMagic || h.version != kSharedVersion || h.slotCount != kSlotCount ||
            h.slotSize != kSlotSize)
            return nullptr;
        return view;
    }

    bool live() const {
        const uint64_t now = GetTickCount64();
        const uint64_t last = header().lastWriteTick;
        // После перезагрузки значение в файле может оказаться «из будущего».
        return header().state == 1 && header().latestFrame != 0 && last <= now && now - last < kStaleMs;
    }
};

FrameReader::FrameReader() {
    LARGE_INTEGER f;
    QueryPerformanceFrequency(&f);
    frequency_ = f.QuadPart;
    // Таймер высокой точности есть начиная с Windows 10 1803.
    timer_ = CreateWaitableTimerExW(nullptr, nullptr, CREATE_WAITABLE_TIMER_HIGH_RESOLUTION, TIMER_ALL_ACCESS);
    if (!timer_) timer_ = CreateWaitableTimerW(nullptr, FALSE, nullptr);
}

FrameReader::~FrameReader() {
    for (HANDLE e : events_)
        if (e) CloseHandle(e);
    if (timer_) CloseHandle(timer_);
}

void FrameReader::ResetClock() { nextDue_ = 0; }

bool FrameReader::IsLive() const { return view_ && view_->live(); }

bool FrameReader::HasNewFrame() const { return view_->header().latestFrame != lastFrame_; }

bool FrameReader::EnsureOpen() {
    if (IsLive()) return true;
    const uint64_t now = GetTickCount64();
    if (now < nextOpenTick_) return false;
    nextOpenTick_ = now + 500;

    const std::wstring directory = SharedDirectory();
    WIN32_FIND_DATAW data;
    HANDLE find = FindFirstFileW((directory + L"frames" + NameSuffix() + L"-*.bin").c_str(), &data);
    if (find == INVALID_HANDLE_VALUE) return false;
    std::unique_ptr<View> best;
    do {
        auto candidate = View::Open(directory + data.cFileName);
        if (candidate && candidate->live() &&
            (!best || candidate->header().lastWriteTick > best->header().lastWriteTick))
            best = std::move(candidate);
    } while (FindNextFileW(find, &data));
    FindClose(find);
    if (!best) return false;

    view_ = std::move(best);
    lastFrame_ = 0;
    for (int i = 0; i < 2; ++i) {
        if (!events_[i])
            events_[i] = OpenEventW(SYNCHRONIZE, FALSE,
                                    (L"Global\\PhoneCam" + NameSuffix() + (i ? L".Frame1" : L".Frame0")).c_str());
    }
    return true;
}

bool FrameReader::WaitNext(HANDLE stop) {
    LARGE_INTEGER counter;
    QueryPerformanceCounter(&counter);
    const int64_t period = frequency_ / kFps;
    const int64_t slack = period / 8;
    // Отстали больше чем на кадр (пауза приложения) — начинаем расписание заново.
    if (nextDue_ == 0 || counter.QuadPart > nextDue_ + period) nextDue_ = counter.QuadPart;

    const int64_t sleep = nextDue_ - slack - counter.QuadPart;
    if (sleep > 0) {
        LARGE_INTEGER due;
        due.QuadPart = -(sleep * 10'000'000 / frequency_);
        HANDLE handles[] = {stop, timer_};
        if (timer_ && SetWaitableTimer(timer_, &due, 0, nullptr, nullptr, FALSE)) {
            if (WaitForMultipleObjects(2, handles, FALSE, 200) == WAIT_OBJECT_0) return false;
        } else if (WaitForSingleObject(stop, DWORD(sleep * 1000 / frequency_)) == WAIT_OBJECT_0) {
            return false;
        }
    }

    // Небольшое ожидание нового кадра убирает лишние полкадра задержки, а расписание подстраивается
    // под фазу телефона. Если нового кадра нет, повторяется предыдущий.
    bool late = false;
    if (EnsureOpen() && !HasNewFrame()) {
        const HANDLE event = events_[(lastFrame_ + 1) % 2];
        if (event) {
            HANDLE handles[] = {stop, event};
            const DWORD result = WaitForMultipleObjects(2, handles, FALSE, 1000 / kFps / 2);
            if (result == WAIT_OBJECT_0) return false;
            late = result == WAIT_OBJECT_0 + 1;
        }
    }
    QueryPerformanceCounter(&counter);
    nextDue_ += period;
    // Фаза сдвигается только за пришедшим кадром. Иначе при замершей сети частота падала бы ниже 30.
    if (late) nextDue_ = std::max(nextDue_, counter.QuadPart + period - 2 * slack);
    return WaitForSingleObject(stop, 0) != WAIT_OBJECT_0;
}

bool FrameReader::CopyLatest(const FrameTarget& target) {
    for (int attempt = 0; attempt < 3; ++attempt) {
        const uint64_t frame = view_->header().latestFrame;
        const uint8_t* slot = view_->slot(frame);
        const auto& info = *reinterpret_cast<const SlotHeader*>(slot);
        const uint32_t before = info.lock;
        std::atomic_thread_fence(std::memory_order_acquire);
        const uint32_t width = info.width, height = info.height, stride = info.stride;
        if ((before & 1) || width < 2 || height < 2 || width > kMaxWidth || height > kMaxHeight || (width | height) & 1 ||
            stride < width || uint64_t(stride) * height * 3 / 2 > kSlotSize - kPageSize)
            continue;
        const uint8_t* y = slot + kPageSize;
        ConvertFrame(y, y + size_t(stride) * height, stride, width, height, target, scratch_);
        std::atomic_thread_fence(std::memory_order_acquire);
        if (info.lock == before) {
            lastFrame_ = frame;
            return true;
        }
    }
    return false;
}

bool FrameReader::Render(const FrameTarget& target) {
    if (EnsureOpen() && CopyLatest(target)) return true;
    const std::vector<uint8_t>& image = Placeholder(target.width, target.height);
    ConvertFrame(image.data(), image.data() + size_t(target.width) * target.height, target.width, target.width,
                 target.height, target, scratch_);
    return false;
}

const std::vector<uint8_t>& FrameReader::Placeholder(uint32_t width, uint32_t height) {
    if (placeholderWidth_ == width && placeholderHeight_ == height) return placeholder_;

    constexpr uint32_t w = 1280, h = 720;
    std::vector<uint8_t> image(w * h * 3 / 2, 128);
    std::fill_n(image.begin(), w * h, uint8_t(16));
    if (HRSRC resource = FindResourceW(g_module, MAKEINTRESOURCEW(IDR_PLACEHOLDER), RT_RCDATA)) {
        const DWORD size = SizeofResource(g_module, resource);
        const auto* rle = static_cast<const uint8_t*>(LockResource(LoadResource(g_module, resource)));
        size_t pixel = 0;
        for (DWORD i = 0; rle && i + 3 <= size; i += 3) {
            const size_t run = std::min<size_t>(rle[i] | rle[i + 1] << 8, w * h - pixel);
            memset(image.data() + pixel, rle[i + 2], run);
            pixel += run;
        }
    }

    placeholder_.resize(size_t(width) * height * 3 / 2);
    FrameTarget target = {PixelFormat::NV12,   width,         height, placeholder_.data(), int32_t(width),
                          placeholder_.data() + size_t(width) * height};
    ConvertFrame(image.data(), image.data() + w * h, w, w, h, target, scratch_);
    placeholderWidth_ = width;
    placeholderHeight_ = height;
    return placeholder_;
}

}  // namespace phonecam
