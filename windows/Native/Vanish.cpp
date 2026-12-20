// Исчезновение человека: память фона, удаление по маске и эффекты перехода.
#include "PhoneCamNative.h"

#include <windows.h>

#include <algorithm>
#include <cmath>
#include <mutex>
#include <new>
#include <vector>

#include "Parallel.h"

namespace {

constexpr float kPi = 3.14159265f;

enum Effect { kDissolve, kCut, kTeleport, kGlitch, kSmoke, kDust, kShatter, kEffectCount };

uint32_t Hash(uint32_t x, uint32_t y, uint32_t seed) {
    uint32_t h = x * 374761393u + y * 668265263u + seed * 2246822519u;
    h = (h ^ (h >> 13)) * 1274126177u;
    return h ^ (h >> 16);
}

float Random(int x, int y, uint32_t seed) { return float(Hash(uint32_t(x), uint32_t(y), seed) & 0xFFFFFF) / 16777216.f; }

float Smooth(float value) {
    value = std::clamp(value, 0.f, 1.f);
    return value * value * (3 - 2 * value);
}

float Noise(float x, float y, uint32_t seed) {
    const float fx = std::floor(x), fy = std::floor(y);
    const int ix = int(fx), iy = int(fy);
    const float u = Smooth(x - fx), v = Smooth(y - fy);
    const float top = std::lerp(Random(ix, iy, seed), Random(ix + 1, iy, seed), u);
    const float bottom = std::lerp(Random(ix, iy + 1, seed), Random(ix + 1, iy + 1, seed), u);
    return std::lerp(top, bottom, v);
}

// 0…256
uint8_t Mix(int from, int to, int weight) { return uint8_t((from * (256 - weight) + to * weight + 128) >> 8); }

struct Map {
    int width = 0, height = 0;
    std::vector<uint8_t> data;
    void Resize(int w, int h) {
        width = w;
        height = h;
        data.resize(size_t(w) * h);
    }
};

// Максимум или среднее в окне 2r+1: сначала по строкам, потом по столбцам.
template <bool Max>
void Filter(Map& map, Map& scratch, int r) {
    if (r < 1) return;
    const int w = map.width, h = map.height;
    scratch.Resize(w, h);
    ParallelRows(h, [&](int begin, int end) {
        for (int y = begin; y < end; ++y) {
            const uint8_t* row = map.data.data() + size_t(y) * w;
            uint8_t* out = scratch.data.data() + size_t(y) * w;
            if constexpr (Max) {
                memcpy(out, row, w);
                for (int k = 1; k <= r; ++k) {
                    for (int x = 0; x < w - k; ++x) out[x] = std::max(out[x], row[x + k]);
                    for (int x = k; x < w; ++x) out[x] = std::max(out[x], row[x - k]);
                }
            } else {
                int sum = 0;
                for (int i = -r; i <= r; ++i) sum += row[std::clamp(i, 0, w - 1)];
                for (int x = 0; x < w; ++x) {
                    out[x] = uint8_t(sum / (2 * r + 1));
                    sum += row[std::min(x + r + 1, w - 1)] - row[std::max(x - r, 0)];
                }
            }
        }
    });
    ParallelRows(h, [&](int begin, int end) {
        const auto source = [&](int y) { return scratch.data.data() + size_t(std::clamp(y, 0, h - 1)) * w; };
        std::vector<int> sums;
        if constexpr (!Max) {
            sums.assign(w, 0);
            for (int i = begin - r; i <= begin + r; ++i)
                for (int x = 0; x < w; ++x) sums[x] += source(i)[x];
        }
        for (int y = begin; y < end; ++y) {
            uint8_t* out = map.data.data() + size_t(y) * w;
            if constexpr (Max) {
                memcpy(out, source(y), w);
                for (int k = -r; k <= r; ++k) {
                    const uint8_t* other = source(y + k);
                    for (int x = 0; x < w; ++x) out[x] = std::max(out[x], other[x]);
                }
            } else {
                const uint8_t *add = source(y + r + 1), *drop = source(y - r);
                for (int x = 0; x < w; ++x) {
                    out[x] = uint8_t(sums[x] / (2 * r + 1));
                    sums[x] += add[x] - drop[x];
                }
            }
        }
    });
}
void Upscale(const Map& in, int width, int height, Map& out) {
    out.Resize(width, height);
    ParallelRows(height, [&](int begin, int end) {
        for (int y = begin; y < end; ++y) {
            const float sy = std::clamp((y + 0.5f) * in.height / height - 0.5f, 0.f, float(in.height - 1));
            const int y0 = int(sy), y1 = std::min(y0 + 1, in.height - 1), fy = int((sy - y0) * 256);
            const uint8_t *a = in.data.data() + size_t(y0) * in.width, *b = in.data.data() + size_t(y1) * in.width;
            uint8_t* row = out.data.data() + size_t(y) * width;
            const int step = int((int64_t(in.width) << 16) / width);
            for (int x = 0; x < width; ++x) {
                const int sx = std::clamp(x * step + step / 2 - 32768, 0, (in.width - 1) << 16);
                const int x0 = sx >> 16, x1 = std::min(x0 + 1, in.width - 1), fx = (sx >> 8) & 255;
                row[x] = uint8_t(((a[x0] * (256 - fx) + a[x1] * fx) * (256 - fy) + (b[x0] * (256 - fx) + b[x1] * fx) * fy) >> 16);
            }
        }
    });
}

class Vanish {
public:
    void Reset() {
        std::scoped_lock guard(lock_);
        std::fill(known_.begin(), known_.end(), uint8_t(0));
    }

    // Запоминает фон там, где нет человека. Возвращает долю известного фона 0…1.
    float Learn(const PcFrame& frame, const float* matte, int mw, int mh, bool everything) {
        std::scoped_lock guard(lock_);
        Prepare(frame.width, frame.height);
        LoadMatte(matte, mw, mh, learnMap_);
        Filter<true>(learnMap_, scratch_, std::max(2, mw / 80));
        Upscale(learnMap_, bw_, bh_, learnMask_);

        if (AdaptOrMoved(frame)) std::fill(known_.begin(), known_.end(), uint8_t(0));
        ParallelRows(bh_, [&](int begin, int end) {
            for (int by = begin; by < end; ++by)
                for (int bx = 0; bx < bw_; ++bx) {
                    const size_t i = size_t(by) * bw_ + bx;
                    if (!everything && learnMask_.data[i] > 5) continue;
                    // Первый раз копируем, дальше усредняем: шум матрицы пропадает.
                    const int weight = known_[i] ? 48 : 256;
                    known_[i] = 1;
                    for (int j = 0; j < 2; ++j) {
                        uint8_t* p = PlateY(bx, by) + j * w_;
                        const uint8_t* s = frame.y + size_t(by * 2 + j) * frame.strideY + bx * 2;
                        p[0] = Mix(p[0], s[0], weight);
                        p[1] = Mix(p[1], s[1], weight);
                    }
                    uint8_t* p = PlateUv(bx, by);
                    const uint8_t* s = frame.uv + size_t(by) * frame.strideUV + bx * 2;
                    p[0] = Mix(p[0], s[0], weight);
                    p[1] = Mix(p[1], s[1], weight);
                }
        });
        const size_t count = size_t(std::count(known_.begin(), known_.end(), uint8_t(1)));
        if (count < known_.size()) FillUnknown();
        return float(count) / known_.size();
    }

    void Render(const PcFrame& frame, const float* matte, int mw, int mh, int effect, float t, uint32_t seed, uint8_t* out) {
        std::scoped_lock guard(lock_);
        Prepare(frame.width, frame.height);
        LoadMatte(matte, mw, mh, matteMap_);
        if (t < 1) Upscale(matteMap_, w_, h_, alpha_);
        // Удаляем с запасом: снаружи контура фон и так совпадает с запомненным, а каймы не остаётся.
        Filter<true>(matteMap_, scratch_, std::max(2, mw / 160));
        Filter<false>(matteMap_, scratch_, std::max(1, mw / 240));
        Upscale(matteMap_, bw_, bh_, remove_);

        source_ = &frame;
        out_ = out;
        MatchExposure();
        RemovePerson();
        if (t >= 1) return;
        FindBounds();
        if (right_ <= left_) return;
        switch (effect) {
            case kCut: Cut(t); break;
            case kTeleport: Teleport(t); break;
            case kGlitch: Glitch(t, seed); break;
            case kSmoke: Smoke(t, seed, mw); break;
            case kDust: Dust(t, seed); break;
            case kShatter: Shatter(t, seed); break;
            default: Dissolve(t); break;
        }
    }

private:
    // Все координаты bx, by — блоки 2x2: у блока одна пара цветности NV12.
    uint8_t* PlateY(int bx, int by) { return plate_.data() + size_t(by) * 2 * w_ + bx * 2; }
    uint8_t* PlateUv(int bx, int by) { return plate_.data() + size_t(w_) * h_ + size_t(by) * w_ + bx * 2; }
    uint8_t* OutY(int bx, int by) { return out_ + size_t(by) * 2 * w_ + bx * 2; }
    uint8_t* OutUv(int bx, int by) { return out_ + size_t(w_) * h_ + size_t(by) * w_ + bx * 2; }
    int AlphaAt(int bx, int by) const { return alpha_.data[size_t(by) * 2 * w_ + bx * 2]; }

    void Prepare(int width, int height) {
        if (w_ == width && h_ == height) return;
        w_ = width;
        h_ = height;
        bw_ = width / 2;
        bh_ = height / 2;
        plate_.assign(size_t(w_) * h_ * 3 / 2, 128);
        known_.assign(size_t(bw_) * bh_, 0);
        std::fill(std::begin(offset_), std::end(offset_), 0.f);
    }

    static void LoadMatte(const float* matte, int mw, int mh, Map& map) {
        map.Resize(mw, mh);
        for (size_t i = 0; i < map.data.size(); ++i)
            map.data[i] = uint8_t(std::clamp(matte[i] * 1.1f - 0.05f, 0.f, 1.f) * 255);
    }

    // Сравнивает запомненный фон с кадром. Общую разницу яркости и цвета (автоэкспозиция, баланс белого)
    // добавляет ко всему фону, включая закрытую человеком часть. Возвращает true, если камеру сдвинули.
    bool AdaptOrMoved(const PcFrame& frame) {
        double sum[3] = {}, absolute = 0;
        int count = 0;
        const auto forSamples = [&](auto body) {
            for (int by = 4; by < bh_; by += 9)
                for (int bx = 4; bx < bw_; bx += 9) {
                    const size_t i = size_t(by) * bw_ + bx;
                    if (!known_[i] || learnMask_.data[i] > 5) continue;
                    body(frame.y[size_t(by) * 2 * frame.strideY + bx * 2] - *PlateY(bx, by), bx, by);
                }
        };
        forSamples([&](int difference, int bx, int by) {
            const uint8_t* uv = frame.uv + size_t(by) * frame.strideUV + bx * 2;
            sum[0] += difference;
            sum[1] += uv[0] - PlateUv(bx, by)[0];
            sum[2] += uv[1] - PlateUv(bx, by)[1];
            ++count;
        });
        if (count <= 200) return false;
        const double mean = sum[0] / count;
        forSamples([&](int difference, int, int) { absolute += std::abs(difference - mean); });
        if (absolute / count > 18) return true;

        int shift[3];
        for (int c = 0; c < 3; ++c) {
            shift[c] = int(std::lround(sum[c] / count));
            offset_[c] -= shift[c];
        }
        if (!shift[0] && !shift[1] && !shift[2]) return false;
        ParallelRows(h_ * 3 / 2, [&](int begin, int end) {
            for (int y = begin; y < end; ++y) {
                uint8_t* row = plate_.data() + size_t(y) * w_;
                const int even = y < h_ ? shift[0] : shift[1], odd = y < h_ ? shift[0] : shift[2];
                for (int x = 0; x < w_; x += 2) {
                    row[x] = uint8_t(std::clamp(row[x] + even, 0, 255));
                    row[x + 1] = uint8_t(std::clamp(row[x + 1] + odd, 0, 255));
                }
            }
        });
        return false;
    }
    // Неизвестные места затягиваются цветом соседей: размыто, но без дыр.
    void FillUnknown() {
        constexpr int kCell = 8;
        const int cw = (bw_ + kCell - 1) / kCell, ch = (bh_ + kCell - 1) / kCell;
        std::vector<float> value(size_t(cw) * ch * 3, 0.f), next;
        std::vector<uint8_t> fixed(size_t(cw) * ch, 0);
        float mean[3] = {};
        int fixedCount = 0;
        for (int cy = 0; cy < ch; ++cy)
            for (int cx = 0; cx < cw; ++cx) {
                float sum[3] = {};
                int count = 0;
                for (int by = cy * kCell; by < std::min(bh_, (cy + 1) * kCell); ++by)
                    for (int bx = cx * kCell; bx < std::min(bw_, (cx + 1) * kCell); ++bx) {
                        if (!known_[size_t(by) * bw_ + bx]) continue;
                        sum[0] += *PlateY(bx, by);
                        sum[1] += PlateUv(bx, by)[0];
                        sum[2] += PlateUv(bx, by)[1];
                        ++count;
                    }
                if (!count) continue;
                const size_t cell = size_t(cy) * cw + cx;
                fixed[cell] = 1;
                ++fixedCount;
                for (int c = 0; c < 3; ++c) mean[c] += value[cell * 3 + c] = sum[c] / count;
            }
        if (!fixedCount) return;
        for (size_t cell = 0; cell < fixed.size(); ++cell)
            if (!fixed[cell])
                for (int c = 0; c < 3; ++c) value[cell * 3 + c] = mean[c] / fixedCount;
        for (int iteration = 0; iteration < 120; ++iteration) {
            next = value;
            for (int cy = 0; cy < ch; ++cy)
                for (int cx = 0; cx < cw; ++cx) {
                    const size_t cell = size_t(cy) * cw + cx;
                    if (fixed[cell]) continue;
                    const size_t l = cx ? cell - 1 : cell, r = cx + 1 < cw ? cell + 1 : cell;
                    const size_t u = cy ? cell - cw : cell, d = cy + 1 < ch ? cell + cw : cell;
                    for (int c = 0; c < 3; ++c)
                        next[cell * 3 + c] = (value[l * 3 + c] + value[r * 3 + c] + value[u * 3 + c] + value[d * 3 + c]) / 4;
                }
            value.swap(next);
        }
        ParallelRows(bh_, [&](int begin, int end) {
            for (int by = begin; by < end; ++by)
                for (int bx = 0; bx < bw_; ++bx) {
                    if (known_[size_t(by) * bw_ + bx]) continue;
                    const float sx = std::clamp((bx + 0.5f) / kCell - 0.5f, 0.f, float(cw - 1));
                    const float sy = std::clamp((by + 0.5f) / kCell - 0.5f, 0.f, float(ch - 1));
                    const int x0 = int(sx), y0 = int(sy), x1 = std::min(x0 + 1, cw - 1), y1 = std::min(y0 + 1, ch - 1);
                    const auto at = [&](int c) {
                        const auto v = [&](int x, int y) { return value[(size_t(y) * cw + x) * 3 + c]; };
                        return uint8_t(std::lerp(std::lerp(v(x0, y0), v(x1, y0), sx - x0),
                                                 std::lerp(v(x0, y1), v(x1, y1), sx - x0), sy - y0));
                    };
                    const uint8_t y = at(0);
                    uint8_t* p = PlateY(bx, by);
                    p[0] = p[1] = p[w_] = p[w_ + 1] = y;
                    PlateUv(bx, by)[0] = at(1);
                    PlateUv(bx, by)[1] = at(2);
                }
        });
    }

    // Автоэкспозиция меняет яркость после запоминания фона: подстраиваем фон под текущий кадр.
    void MatchExposure() {
        float sum[3] = {};
        int count = 0;
        for (int by = 2; by < bh_; by += 7)
            for (int bx = 2; bx < bw_; bx += 7) {
                if (remove_.data[size_t(by) * bw_ + bx] || !known_[size_t(by) * bw_ + bx]) continue;
                const uint8_t* uv = source_->uv + size_t(by) * source_->strideUV + bx * 2;
                sum[0] += float(source_->y[size_t(by) * 2 * source_->strideY + bx * 2] - *PlateY(bx, by));
                sum[1] += float(uv[0] - PlateUv(bx, by)[0]);
                sum[2] += float(uv[1] - PlateUv(bx, by)[1]);
                ++count;
            }
        for (int c = 0; c < 3; ++c) {
            const float target = count > 100 ? std::clamp(sum[c] / count, -24.f, 24.f) : 0.f;
            offset_[c] += (target - offset_[c]) * 0.3f;
        }
    }

    void RemovePerson() {
        const int oy = int(std::lround(offset_[0])), ou = int(std::lround(offset_[1])), ov = int(std::lround(offset_[2]));
        ParallelRows(bh_, [&](int begin, int end) {
            for (int y = begin * 2; y < end * 2; ++y) {
                const uint8_t* s = source_->y + size_t(y) * source_->strideY;
                const uint8_t* p = plate_.data() + size_t(y) * w_;
                const uint8_t* m = remove_.data.data() + size_t(y / 2) * bw_;
                uint8_t* o = out_ + size_t(y) * w_;
                for (int x = 0; x < w_; ++x) o[x] = Mix(s[x], std::clamp(p[x] + oy, 16, 235), m[x >> 1] + (m[x >> 1] >> 7));
            }
            for (int by = begin; by < end; ++by) {
                const uint8_t* s = source_->uv + size_t(by) * source_->strideUV;
                const uint8_t* p = PlateUv(0, by);
                const uint8_t* m = remove_.data.data() + size_t(by) * bw_;
                uint8_t* o = OutUv(0, by);
                for (int x = 0; x < w_; x += 2) {
                    const int weight = m[x >> 1] + (m[x >> 1] >> 7);
                    o[x] = Mix(s[x], std::clamp(p[x] + ou, 16, 240), weight);
                    o[x + 1] = Mix(s[x + 1], std::clamp(p[x + 1] + ov, 16, 240), weight);
                }
            }
        });
    }

    void FindBounds() {
        left_ = bw_, right_ = 0, top_ = bh_, bottom_ = 0;
        for (int by = 0; by < bh_; by += 2)
            for (int bx = 0; bx < bw_; bx += 2)
                if (AlphaAt(bx, by) > 100) {
                    left_ = std::min(left_, bx);
                    right_ = std::max(right_, bx + 2);
                    top_ = std::min(top_, by);
                    bottom_ = std::max(bottom_, by + 2);
                }
        right_ = std::min(right_, bw_);
        bottom_ = std::min(bottom_, bh_);
    }

    // Кладёт блок человека (sx, sy) поверх выхода (bx, by).
    void Put(int bx, int by, int sx, int sy, float opacity, float white = 0, int chromaShift = 0) {
        if (bx < 0 || by < 0 || bx >= bw_ || by >= bh_ || sx < 0 || sy < 0 || sx >= bw_ || sy >= bh_) return;
        const int strength = int(opacity * 256), glow = int(white * 256);
        if (strength <= 0) return;
        const uint8_t* a = alpha_.data.data() + size_t(sy) * 2 * w_ + sx * 2;
        const uint8_t* s = source_->y + size_t(sy) * 2 * source_->strideY + sx * 2;
        uint8_t* o = OutY(bx, by);
        int total = 0;
        for (int j = 0; j < 2; ++j)
            for (int i = 0; i < 2; ++i) {
                const int alpha = a[j * w_ + i];
                total += alpha;
                uint8_t& target = o[j * w_ + i];
                target = Mix(target, Mix(s[j * source_->strideY + i], 235, glow), (alpha + (alpha >> 7)) * strength >> 8);
            }
        const int cx = std::clamp(sx + chromaShift, 0, bw_ - 1);
        const uint8_t* c = source_->uv + size_t(sy) * source_->strideUV + cx * 2;
        uint8_t* uv = OutUv(bx, by);
        const int weight = (total / 4) * strength >> 8;
        uv[0] = Mix(uv[0], Mix(c[0], 128, glow), weight);
        uv[1] = Mix(uv[1], Mix(c[1], 128, glow), weight);
    }

    // Подмешивает ровный цвет (свет, дым).
    void Tint(int bx, int by, int luma, float amount, int u = 128, int v = 128) {
        const int weight = int(std::clamp(amount, 0.f, 1.f) * 256);
        if (!weight) return;
        uint8_t* o = OutY(bx, by);
        o[0] = Mix(o[0], luma, weight);
        o[1] = Mix(o[1], luma, weight);
        o[w_] = Mix(o[w_], luma, weight);
        o[w_ + 1] = Mix(o[w_ + 1], luma, weight);
        uint8_t* uv = OutUv(bx, by);
        uv[0] = Mix(uv[0], u, weight);
        uv[1] = Mix(uv[1], v, weight);
    }

    template <typename Body>
    void ForBlocks(Body body) {
        ParallelRows(bh_, [&](int begin, int end) {
            for (int by = begin; by < end; ++by)
                for (int bx = 0; bx < bw_; ++bx) body(bx, by);
        });
    }

    void Dissolve(float t) {
        const float opacity = 1 - Smooth(t);
        ForBlocks([&](int bx, int by) { Put(bx, by, bx, by, opacity); });
    }

    void Cut(float t) {
        const float flash = std::max(0.f, 1 - std::abs(t - 0.5f) * 3) * 0.85f;
        ForBlocks([&](int bx, int by) {
            if (t < 0.5f) Put(bx, by, bx, by, 1);
            Tint(bx, by, 235, flash);
        });
    }

    // Человек сжимается в светящуюся линию, линия гаснет.
    void Teleport(float t) {
        const float center = (left_ + right_) / 2.f, middle = (top_ + bottom_) / 2.f;
        const float half = std::max(1.f, (bottom_ - top_) / 2.f);
        const float in = Smooth(t * 2), out = Smooth(t * 2 - 1);
        const float squeeze = 1 - in * 0.97f, width = std::max(2.f, bw_ * 0.006f) * (1 + 3 * (1 - out));
        ForBlocks([&](int bx, int by) {
            if (t < 0.5f) Put(bx, by, int(center + (bx - center) / squeeze), by, 1, in);
            const float dx = (bx - center) / width, dy = (by - middle) / (half * (1 - out * 0.9f));
            if (std::abs(dx) < 6) Tint(bx, by, 235, in * (1 - out) * 1.3f * std::exp(-dx * dx * 0.5f - dy * dy * dy * dy), 140, 120);
        });
    }

    // Полосы дёргаются в стороны, цвет расслаивается, полосы пропадают по одной.
    void Glitch(float t, uint32_t seed) {
        const uint32_t step = seed + uint32_t(t * 16);
        const float power = 0.35f + 0.65f * std::sin(t * kPi);
        const int band = std::max(4, bh_ / 36);
        ForBlocks([&](int bx, int by) {
            const int row = by / band;
            if (Random(row, 7, seed) * 0.8f + 0.1f + (Random(row, 3, step) - 0.5f) * 0.2f < t) return;
            const float jump = Random(row, 1, step);
            const int shift = jump > 0.45f ? int((Random(row, 2, step) - 0.5f) * bw_ * 0.14f * power) : 0;
            Put(bx, by, bx - shift, by, 1, jump > 0.93f ? 0.5f : 0.f, int(bw_ * 0.012f * power));
        });
    }

    void Smoke(float t, uint32_t seed, int mw) {
        Map cloud = matteMap_;
        Filter<true>(cloud, scratch_, mw / 40);
        Filter<false>(cloud, scratch_, mw / 24);
        Filter<false>(cloud, scratch_, mw / 24);
        Upscale(cloud, bw_, bh_, learnMask_);
        const float envelope = t < 0.4f ? Smooth(t / 0.4f) : 1 - Smooth((t - 0.5f) / 0.5f);
        const float person = 1 - Smooth((t - 0.3f) / 0.2f), scale = 14.f / bw_;
        ForBlocks([&](int bx, int by) {
            Put(bx, by, bx, by, person);
            const int region = learnMask_.data[size_t(by) * bw_ + bx];
            if (!region) return;
            const float x = bx * scale, y = by * scale + t * 2.5f;
            const float noise = Noise(x, y, seed) * 0.55f + Noise(x * 2.1f, y * 2.1f + t, seed + 1) * 0.3f + Noise(x * 4.3f, y * 4.3f, seed + 2) * 0.15f;
            const float density = (region / 255.f * 1.9f + noise * 1.2f - 0.75f) * envelope * 1.5f - (1 - envelope) * noise;
            Tint(bx, by, int(120 + noise * 110), density, 130, 126);
        });
    }

    // Рассыпание: волна идёт по человеку, отставшие зёрна улетают вверх и в сторону.
    void Dust(float t, uint32_t seed) {
        const float width = float(right_ - left_);
        const auto start = [&](int bx, int by) {
            const float across = std::clamp((bx - left_) / width, 0.f, 1.f);
            return 0.62f * (across * 0.6f + Noise(bx * 24.f / bw_, by * 24.f / bw_, seed) * 0.3f + Random(bx, by, seed) * 0.1f);
        };
        ForBlocks([&](int bx, int by) {
            if (AlphaAt(bx, by) && t < start(bx, by)) Put(bx, by, bx, by, 1);
        });
        const float reach = bw_ * 0.22f;
        for (int by = top_; by < bottom_; ++by)
            for (int bx = left_; bx < right_; ++bx) {
                if (AlphaAt(bx, by) < 100) continue;
                const float age = (t - start(bx, by)) / 0.38f;
                if (age <= 0 || age >= 1) continue;
                const float a = Random(bx, by, seed + 1), b = Random(bx, by, seed + 2);
                if (a < age * 0.8f) continue;  // зёрна редеют
                const float swirl = Noise(bx * 0.03f, by * 0.03f + age * 2, seed + 3) - 0.5f;
                const int dx = int(-(0.3f + b) * age * age * reach + swirl * age * reach * 0.5f);
                const int dy = int(-(0.2f + a) * age * age * reach * 0.8f + swirl * age * reach * 0.6f);
                Put(bx + dx, by + dy, bx, by, 1 - age * age);
            }
    }

    // Осколки — ячейки Вороного на сетке, неподвижной относительно кадра.
    void Shatter(float t, uint32_t seed) {
        const int cell = std::max(8, bh_ / 11);
        const int cells = bw_ / cell + 3;
        const auto seedX = [&](int cx, int cy) { return (cx + 0.1f + Random(cx, cy, seed) * 0.8f) * cell; };
        const auto seedY = [&](int cx, int cy) { return (cy + 0.1f + Random(cx, cy, seed + 1) * 0.8f) * cell; };
        owner_.resize(size_t(bw_) * bh_);
        ForBlocks([&](int bx, int by) {
            int best = 0;
            float nearest = 1e9f;
            for (int cy = by / cell - 1; cy <= by / cell + 1; ++cy)
                for (int cx = bx / cell - 1; cx <= bx / cell + 1; ++cx) {
                    const float dx = seedX(cx, cy) - bx, dy = seedY(cx, cy) - by, d = dx * dx + dy * dy;
                    if (d < nearest) nearest = d, best = (cy + 1) * cells + cx + 1;
                }
            owner_[size_t(by) * bw_ + bx] = best;
        });
        const float centerX = (left_ + right_) / 2.f, centerY = (top_ + bottom_) / 2.f;
        const int radius = cell * 3 / 2;
        ParallelRows(bh_, [&](int begin, int end) {
        for (int cy = top_ / cell - 1; cy <= bottom_ / cell + 1; ++cy)
            for (int cx = left_ / cell - 1; cx <= right_ / cell + 1; ++cx) {
                const float x = seedX(cx, cy), y = seedY(cx, cy);
                const float k = std::max(0.f, (t - 0.08f - Random(cx, cy, seed + 2) * 0.15f) / 0.77f);
                const float opacity = 1 - Smooth(k * 1.2f - 0.2f);
                if (opacity <= 0) continue;
                const float moveX = (x - centerX) * k * 0.9f;
                const float moveY = (y - centerY) * k * 0.4f + k * k * bh_ * 0.75f;
                const float angle = (Random(cx, cy, seed + 3) - 0.5f) * 5 * k, c = std::cos(angle), s = std::sin(angle);
                const int id = (cy + 1) * cells + cx + 1;
                // Блик на трещинах в момент удара.
                const float glint = std::max(0.f, 0.5f - t * 4) + (Random(cx, cy, seed + 4) > 0.75f ? 0.25f * std::min(k * 4, 1.f) : 0.f);
                const int targetX = int(std::floor(x + moveX + 0.5f)), targetY = int(std::floor(y + moveY + 0.5f));
                for (int dy = std::max(-radius, begin - targetY); dy <= std::min(radius, end - 1 - targetY); ++dy)
                    for (int dx = -radius; dx <= radius; ++dx) {
                        const int sx = int(std::floor(x + dx * c + dy * s + 0.5f)), sy = int(std::floor(y - dx * s + dy * c + 0.5f));
                        if (sx < 0 || sy < 0 || sx >= bw_ || sy >= bh_ || owner_[size_t(sy) * bw_ + sx] != id) continue;
                        Put(targetX + dx, targetY + dy, sx, sy, opacity, glint);
                    }
            }
        });
    }

    std::mutex lock_;
    int w_ = 0, h_ = 0, bw_ = 0, bh_ = 0;
    std::vector<uint8_t> plate_, known_;
    std::vector<int> owner_;
    Map learnMap_, learnMask_, matteMap_, alpha_, remove_, scratch_;
    float offset_[3] = {};
    int left_ = 0, right_ = 0, top_ = 0, bottom_ = 0;
    const PcFrame* source_ = nullptr;
    uint8_t* out_ = nullptr;
};

bool Valid(const PcFrame* f) {
    return f && f->y && f->uv && f->width >= 64 && f->height >= 64 && f->width <= 4096 && f->height <= 4096 && !((f->width | f->height) & 1);
}

// RGB 0…1 в точке кадра. Координаты вне кадра дают чёрный.
void ReadRgb(const PcFrame& f, int x, int y, float* rgb) {
    if (x < 0 || y < 0 || x >= f.width || y >= f.height) return;
    const float l = (f.y[size_t(y) * f.strideY + x] - 16) / 219.f;
    const uint8_t* c = f.uv + size_t(y / 2) * f.strideUV + (x & ~1);
    const float u = (c[0] - 128) / 224.f, v = (c[1] - 128) / 224.f;
    rgb[0] += std::clamp(l + 1.5748f * v, 0.f, 1.f);
    rgb[1] += std::clamp(l - 0.1873f * u - 0.4681f * v, 0.f, 1.f);
    rgb[2] += std::clamp(l + 1.8556f * u, 0.f, 1.f);
}

}  // namespace

PC_API void* PcVanishCreate() { return new (std::nothrow) Vanish(); }
PC_API void PcVanishDestroy(void* vanish) { delete static_cast<Vanish*>(vanish); }
PC_API void PcVanishReset(void* vanish) {
    if (vanish) static_cast<Vanish*>(vanish)->Reset();
}

PC_API float PcVanishLearn(void* vanish, const PcFrame* frame, const float* matte, int32_t mw, int32_t mh, int32_t everything) {
    if (!vanish || !Valid(frame) || !matte || mw < 16 || mh < 16) return -1;
    return static_cast<Vanish*>(vanish)->Learn(*frame, matte, mw, mh, everything != 0);
}

PC_API int32_t PcVanishRender(void* vanish, const PcFrame* frame, const float* matte, int32_t mw, int32_t mh, int32_t effect,
                              float progress, uint32_t seed, uint8_t* output) {
    if (!vanish || !Valid(frame) || !matte || mw < 16 || mh < 16 || !output || effect < 0 || effect >= kEffectCount) return E_INVALIDARG;
    static_cast<Vanish*>(vanish)->Render(*frame, matte, mw, mh, effect, std::clamp(progress, 0.f, 1.f), seed, output);
    return S_OK;
}

PC_API int32_t PcSampleRgb(const PcFrame* frame, const float* m, float* output, int32_t width, int32_t height, int32_t planar) {
    if (!Valid(frame) || !m || !output || width <= 0 || height <= 0) return E_INVALIDARG;
    // Несколько выборок на пиксель: без этого сильное уменьшение даёт рябь и модели ошибаются.
    const float scale = std::max(std::hypot(m[0], m[3]), std::hypot(m[1], m[4]));
    const int taps = std::clamp(int(std::ceil(scale / 2)), 1, 5);
    const float norm = 1.f / (taps * taps);
    ParallelRows(height, [&](int begin, int end) {
        for (int y = begin; y < end; ++y)
            for (int x = 0; x < width; ++x) {
                float rgb[3] = {};
                for (int j = 0; j < taps; ++j)
                    for (int i = 0; i < taps; ++i) {
                        const float u = x + (i + 0.5f) / taps, v = y + (j + 0.5f) / taps;
                        ReadRgb(*frame, int(std::floor(m[0] * u + m[1] * v + m[2])), int(std::floor(m[3] * u + m[4] * v + m[5])), rgb);
                    }
                const size_t i = size_t(y) * width + x;
                for (int c = 0; c < 3; ++c) output[planar ? i + size_t(c) * width * height : i * 3 + c] = rgb[c] * norm;
            }
    });
    return S_OK;
}
