// Чтение кадров студии из общей памяти. Раскладка описана в /protocol/PROTOCOL.md, раздел 4.
#pragma once

#include <windows.h>

#include <cstdint>
#include <memory>
#include <vector>

namespace phonecam {

enum class PixelFormat { NV12, YUY2 };

#pragma pack(push, 8)
struct SharedHeader {
    uint32_t magic;
    uint32_t version;
    uint32_t slotCount;
    uint32_t slotSize;
    volatile uint64_t latestFrame;
    volatile uint64_t lastWriteTick;
    volatile uint32_t state;
    uint32_t reserved;
};

struct SlotHeader {
    volatile uint32_t lock;
    uint32_t width;
    uint32_t height;
    uint32_t stride;
    volatile uint64_t frame;
};
#pragma pack(pop)

constexpr uint32_t kSharedMagic = 0x4D534350;
constexpr uint32_t kSharedVersion = 1;
constexpr uint32_t kSlotCount = 4;
constexpr uint32_t kPageSize = 4096;
constexpr uint32_t kMaxWidth = 1920;
constexpr uint32_t kMaxHeight = 1080;
constexpr uint32_t kSlotSize = (kPageSize + kMaxWidth * kMaxHeight * 3 / 2 + kPageSize - 1) / kPageSize * kPageSize;
constexpr uint64_t kSharedSize = kPageSize + uint64_t(kSlotSize) * kSlotCount;
constexpr uint64_t kStaleMs = 2000;

static_assert(sizeof(SharedHeader) == 40 && offsetof(SharedHeader, latestFrame) == 16);
static_assert(offsetof(SlotHeader, frame) == 16);

// Куда писать кадр. Для NV12 uv указывает на вторую плоскость, для YUY2 не используется.
struct FrameTarget {
    PixelFormat format;
    uint32_t width;
    uint32_t height;
    uint8_t* data;
    int32_t stride;
    uint8_t* uv;
};

// Открывает самый свежий файл frames-*.bin и выдаёт кадры с частотой камеры.
// Не потокобезопасен: у каждого потока вывода свой экземпляр.
class FrameReader {
public:
    FrameReader();
    ~FrameReader();
    FrameReader(const FrameReader&) = delete;
    FrameReader& operator=(const FrameReader&) = delete;

    // Ждёт момента следующего кадра (30 fps) или сигнала stop. Возвращает false, если пришёл stop.
    bool WaitNext(HANDLE stop);

    // Пишет последний кадр студии, а если его нет — заглушку. Возвращает true для живого кадра.
    bool Render(const FrameTarget& target);

    // Сбрасывает расписание, чтобы после паузы не догонять пропущенные кадры.
    void ResetClock();

private:
    struct View;

    bool EnsureOpen();
    bool IsLive() const;
    bool HasNewFrame() const;
    bool CopyLatest(const FrameTarget& target);
    const std::vector<uint8_t>& Placeholder(uint32_t width, uint32_t height);

    std::unique_ptr<View> view_;
    HANDLE events_[2] = {};
    uint64_t nextOpenTick_ = 0;
    uint64_t lastFrame_ = 0;
    int64_t frequency_ = 0;
    int64_t nextDue_ = 0;
    HANDLE timer_ = nullptr;
    std::vector<uint8_t> scratch_;
    std::vector<uint8_t> placeholder_;
    uint32_t placeholderWidth_ = 0;
    uint32_t placeholderHeight_ = 0;
};

// Масштабирует NV12 (билинейно, с сохранением пропорций) и пишет в нужный формат.
void ConvertFrame(const uint8_t* y, const uint8_t* uv, uint32_t srcStride, uint32_t srcWidth, uint32_t srcHeight,
                  const FrameTarget& target, std::vector<uint8_t>& scratch);

// Модуль, в чьих ресурсах лежит заглушка.
extern HMODULE g_module;

}  // namespace phonecam
