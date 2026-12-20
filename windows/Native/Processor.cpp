#include "PhoneCamNative.h"

#include <windows.h>

#include <algorithm>
#include <array>
#include <cmath>
#include <execution>
#include <numeric>
#include <vector>

namespace {

constexpr int kBands = 8;

// Делит строки на полосы и обрабатывает их параллельно.
template <typename Body>
void ParallelRows(int rows, Body body) {
    std::array<int, kBands> bands;
    std::iota(bands.begin(), bands.end(), 0);
    std::for_each(std::execution::par, bands.begin(), bands.end(),
                  [&](int band) { body(rows * band / kBands, rows * (band + 1) / kBands); });
}

struct Plane {
    const uint8_t* data;
    int stride;
    int width;  // в сэмплах, для UV — в парах
    int height;
};

// Уменьшает плоскость вдвое усреднением 2x2: билинейная выборка при сильном уменьшении даёт рябь.
template <int Channels>
Plane Halve(const Plane& src, std::vector<uint8_t>& storage) {
    const int width = src.width / 2, height = src.height / 2, stride = width * Channels;
    std::vector<uint8_t> result(size_t(stride) * height);
    ParallelRows(height, [&](int begin, int end) {
        for (int y = begin; y < end; ++y) {
            const uint8_t* a = src.data + size_t(y) * 2 * src.stride;
            const uint8_t* b = a + src.stride;
            uint8_t* out = result.data() + size_t(y) * stride;
            for (int x = 0; x < width; ++x)
                for (int c = 0; c < Channels; ++c) {
                    const int i = x * 2 * Channels + c;
                    out[x * Channels + c] = uint8_t((a[i] + a[i + Channels] + b[i] + b[i + Channels] + 2) >> 2);
                }
        }
    });
    storage.swap(result);
    return {storage.data(), stride, width, height};
}

struct Sample {
    int first;
    int second;
    int weight;  // 0…256 для second
};

// Позиции выборки вдоль одной оси.
std::vector<Sample> MakeAxis(double start, double length, int count, int limit, bool flip) {
    std::vector<Sample> axis(count);
    const double step = length / count;
    for (int i = 0; i < count; ++i) {
        const int position = flip ? count - 1 - i : i;
        const double value = std::clamp(start + (position + 0.5) * step - 0.5, 0.0, double(limit - 1));
        const int first = int(value);
        axis[i] = {first, std::min(first + 1, limit - 1), int((value - first) * 256 + 0.5)};
    }
    return axis;
}

template <int Channels>
void Resample(const Plane& src, const std::vector<Sample>& xs, const std::vector<Sample>& ys, const uint8_t* lut,
              uint8_t* dst, int dstStride) {
    ParallelRows(int(ys.size()), [&](int begin, int end) {
        for (int y = begin; y < end; ++y) {
            const Sample& sy = ys[y];
            const uint8_t* a = src.data + size_t(sy.first) * src.stride;
            const uint8_t* b = src.data + size_t(sy.second) * src.stride;
            uint8_t* out = dst + size_t(y) * dstStride;
            for (size_t x = 0; x < xs.size(); ++x) {
                const Sample& sx = xs[x];
                for (int c = 0; c < Channels; ++c) {
                    const int i = sx.first * Channels + c, j = sx.second * Channels + c;
                    const int top = a[i] * (256 - sx.weight) + a[j] * sx.weight;
                    const int bottom = b[i] * (256 - sx.weight) + b[j] * sx.weight;
                    out[x * Channels + c] = lut[(top * (256 - sy.weight) + bottom * sy.weight + 32768) >> 16];
                }
            }
        }
    });
}

uint8_t ToByte(double value, int low, int high) { return uint8_t(std::clamp(int(std::lround(value)), low, high)); }

}  // namespace

PC_API int32_t PcProcessFrame(const PcFrame* source, const PcProcess* o, uint8_t* output, int32_t width,
                              int32_t height) {
    if (!source || !o || !output || width <= 0 || height <= 0 || (width | height) & 1) return E_INVALIDARG;
    if ((o->dstX | o->dstY | o->dstWidth | o->dstHeight) & 1 || o->dstX < 0 || o->dstY < 0 || o->dstWidth <= 0 ||
        o->dstHeight <= 0 || o->dstX + o->dstWidth > width || o->dstY + o->dstHeight > height)
        return E_INVALIDARG;
    if (!(o->srcWidth >= 2) || !(o->srcHeight >= 2) || source->width < 2 || source->height < 2) return E_INVALIDARG;

    std::array<uint8_t, 256> luma, chroma;
    for (int i = 0; i < 256; ++i) {
        luma[i] = ToByte((i - 126) * o->contrast + 126 + o->brightness * 110, 16, 235);
        chroma[i] = ToByte((i - 128) * o->saturation + 128, 16, 240);
    }

    uint8_t* uv = output + size_t(width) * height;
    if (o->dstWidth != width || o->dstHeight != height) {
        memset(output, 16, size_t(width) * height);
        memset(uv, 128, size_t(width) * height / 2);
    }

    Plane y = {source->y, source->strideY, source->width, source->height};
    Plane c = {source->uv, source->strideUV, source->width / 2, source->height / 2};
    double x0 = o->srcX, y0 = o->srcY, w = o->srcWidth, h = o->srcHeight;
    std::vector<uint8_t> yStorage, cStorage;
    while (w >= o->dstWidth * 1.9 && h >= o->dstHeight * 1.9 && y.width % 4 == 0 && y.height % 4 == 0) {
        y = Halve<1>(y, yStorage);
        c = Halve<2>(c, cStorage);
        x0 /= 2, y0 /= 2, w /= 2, h /= 2;
    }

    const bool fx = o->flipHorizontal != 0, fy = o->flipVertical != 0;
    Resample<1>(y, MakeAxis(x0, w, o->dstWidth, y.width, fx), MakeAxis(y0, h, o->dstHeight, y.height, fy), luma.data(),
                output + size_t(o->dstY) * width + o->dstX, width);
    Resample<2>(c, MakeAxis(x0 / 2, w / 2, o->dstWidth / 2, c.width, fx),
                MakeAxis(y0 / 2, h / 2, o->dstHeight / 2, c.height, fy), chroma.data(),
                uv + size_t(o->dstY / 2) * width + o->dstX, width);
    return S_OK;
}

PC_API int32_t PcConvertToBgra(const uint8_t* nv12, int32_t width, int32_t height, uint8_t* bgra, int32_t bgraWidth,
                               int32_t bgraHeight, int32_t bgraStride) {
    if (!nv12 || !bgra || width <= 0 || height <= 0 || bgraWidth <= 0 || bgraHeight <= 0 || bgraStride < bgraWidth * 4)
        return E_INVALIDARG;
    const uint8_t* uv = nv12 + size_t(width) * height;
    std::vector<int> columns(bgraWidth);
    for (int x = 0; x < bgraWidth; ++x) columns[x] = int(int64_t(x) * width / bgraWidth);
    ParallelRows(bgraHeight, [&](int begin, int end) {
        for (int row = begin; row < end; ++row) {
            const int sy = int(int64_t(row) * height / bgraHeight);
            const uint8_t* ys = nv12 + size_t(sy) * width;
            const uint8_t* cs = uv + size_t(sy / 2) * width;
            uint8_t* out = bgra + size_t(row) * bgraStride;
            for (int x = 0; x < bgraWidth; ++x, out += 4) {
                const int sx = columns[x];
                // BT.709 limited → RGB full, фиксированная точка 8 бит.
                const int y = (ys[sx] - 16) * 298;
                const int u = cs[sx & ~1] - 128, v = cs[sx | 1] - 128;
                out[0] = uint8_t(std::clamp((y + 541 * u + 128) >> 8, 0, 255));
                out[1] = uint8_t(std::clamp((y - 55 * u - 136 * v + 128) >> 8, 0, 255));
                out[2] = uint8_t(std::clamp((y + 459 * v + 128) >> 8, 0, 255));
                out[3] = 255;
            }
        }
    });
    return S_OK;
}
