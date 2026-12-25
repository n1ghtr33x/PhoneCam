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

// Память фона и маска удаления повторяют vanish-cam (https://github.com/serg2bil/vanish-cam, файлы ml.js и vanish.js),
// Copyright Serhii Bilan, GPL-3.0: отступы, пороги, смешивание и заливка дыр. Текст лицензии — Core/Vanish/LICENSE-GPL3.txt.
constexpr uint8_t kLearn = 20;  // LEARN = 0.08: ниже этого после расширения маски человека точно нет
constexpr float kPi = 3.14159265f;

enum Effect { kDissolve, kCut, kTeleport, kGlitch, kSmoke, kDust, kShatter, kZoom, kEffectCount };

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
    // Пустая комната: запоминает кадр целиком, как кнопка «Remember background» в vanish-cam.
    void Capture(const PcFrame& frame) {
        std::scoped_lock guard(lock_);
        Prepare(frame.width, frame.height);
        for (int y = 0; y < h_; ++y) memcpy(plate_.data() + size_t(y) * w_, frame.y + size_t(y) * frame.strideY, w_);
        for (int y = 0; y < bh_; ++y) memcpy(PlateUv(0, y), frame.uv + size_t(y) * frame.strideUV, w_);
        std::fill(known_.begin(), known_.end(), uint8_t(255));
        view_ = plate_;
    }

    // Запоминает фон там, где человека точно нет, по схеме vanish-cam: с отступом от силуэта и рук в этой и прошлой
    // маске, с мягким краем и смешиванием 50/50, чтобы одна ошибка маски не впечаталась. Возвращает долю известного.
    float Learn(const PcFrame& frame, const float* matte, int mw, int mh, const float* hands, int handCount) {
        std::scoped_lock guard(lock_);
        Prepare(frame.width, frame.height);
        LoadMatte(matte, mw, mh, grown_);
        Filter<true>(grown_, scratch_, mw * 8 / 384);
        if (previousLearn_.data.size() != grown_.data.size()) previousLearn_ = grown_;
        learnMap_.Resize(mw, mh);
        for (size_t i = 0; i < grown_.data.size(); ++i)
            learnMap_.data[i] = std::max(grown_.data[i], previousLearn_.data[i]) < kLearn ? 255 : 0;
        std::swap(previousLearn_, grown_);
        PaintHands(learnMap_, hands, handCount, 1.8f, 0);
        Filter<false>(learnMap_, scratch_, std::max(1, mw / 200));
        Upscale(learnMap_, bw_, bh_, learnMask_);

        ParallelRows(bh_, [&](int begin, int end) {
            for (int by = begin; by < end; ++by)
                for (int bx = 0; bx < bw_; ++bx) {
                    const size_t i = size_t(by) * bw_ + bx;
                    const int source = learnMask_.data[i] / 2;  // globalAlpha 0.5
                    if (!source) continue;
                    // Обычное наложение «source-over» с учётом прозрачности накопленного фона.
                    const int kept = known_[i] * (255 - source) / 255, total = source + kept;
                    const int weight = source * 256 / total;
                    known_[i] = uint8_t(std::min(total + (total >= 250 ? 5 : 0), 255));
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
        Fill();
        return float(std::count_if(known_.begin(), known_.end(), [](uint8_t k) { return k > 127; })) / known_.size();
    }

    void Render(const PcFrame& frame, const float* matte, int mw, int mh, const float* hands, int handCount, int effect,
                const float* options, float t, uint32_t seed, uint8_t* out) {
        std::scoped_lock guard(lock_);
        Prepare(frame.width, frame.height);
        // Маска удаления: с запасом на волосы и края, вместе с прошлым кадром (быстрые движения) и с руками,
        // которые сеть силуэта часто теряет.
        LoadMatte(matte, mw, mh, grown_);
        Filter<true>(grown_, scratch_, mw * 4 / 384);
        if (previousHide_.data.size() != grown_.data.size()) previousHide_ = grown_;
        matteMap_.Resize(mw, mh);
        for (size_t i = 0; i < grown_.data.size(); ++i)
            matteMap_.data[i] = uint8_t(std::min(255, std::max(grown_.data[i], previousHide_.data[i]) * 4));  // PERSON = 0.25
        std::swap(previousHide_, grown_);
        PaintHands(matteMap_, hands, handCount, 1.3f, 255);
        Filter<false>(matteMap_, scratch_, std::max(1, mw / 200));
        if (t < 1) Upscale(matteMap_, w_, h_, alpha_);
        Upscale(matteMap_, bw_, bh_, remove_);

        source_ = &frame;
        out_ = out;
        RemovePerson();
        if (t >= 1) return;
        FindBounds();
        if (right_ <= left_) return;
        switch (effect) {
            case kCut: Cut(t, options[0]); break;
            case kTeleport: Teleport(t, options[0], options[1]); break;
            case kGlitch: Glitch(t, seed, options[0], options[1]); break;
            case kSmoke: Smoke(t, seed, mw, options[0], options[1]); break;
            case kDust: Dust(t, seed, options[0], options[1]); break;
            case kShatter: Shatter(t, seed, options[0], options[1]); break;
            case kZoom: Zoom(t, options[0]); break;
            default: Dissolve(t, options[0]); break;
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
        view_ = plate_;
        known_.assign(size_t(bw_) * bh_, 0);
        previousLearn_.data.clear();
        previousHide_.data.clear();
    }

    static void LoadMatte(const float* matte, int mw, int mh, Map& map) {
        map.Resize(mw, mh);
        for (size_t i = 0; i < map.data.size(); ++i)
            map.data[i] = uint8_t(std::clamp(matte[i], 0.f, 1.f) * 255);
    }

    // Кисти толстыми линиями по суставам и залитой ладонью; scale — толщина в длинах ладони.
    static void PaintHands(Map& map, const float* points, int count, float scale, uint8_t value) {
        static constexpr int kBones[][2] = {{0, 1}, {1, 2}, {2, 3}, {3, 4}, {0, 5}, {5, 6}, {6, 7}, {7, 8}, {9, 10}, {10, 11}, {11, 12},
                                            {13, 14}, {14, 15}, {15, 16}, {0, 17}, {17, 18}, {18, 19}, {19, 20},
                                            // ладонь: линии внутри неё при такой толщине заливают её целиком
                                            {5, 9}, {9, 13}, {13, 17}, {0, 9}, {0, 13}, {1, 5}};
        for (int hand = 0; hand < count; ++hand) {
            const float* p = points + size_t(hand) * 42;
            const auto x = [&](int i) { return p[i * 2] * map.width; };
            const auto y = [&](int i) { return p[i * 2 + 1] * map.height; };
            const float radius = scale * std::hypot(x(0) - x(9), y(0) - y(9)) / 2;
            for (const auto& bone : kBones) {
                const float ax = x(bone[0]), ay = y(bone[0]), dx = x(bone[1]) - ax, dy = y(bone[1]) - ay;
                const float length = std::max(dx * dx + dy * dy, 1e-3f);
                const int left = std::max(0, int(std::min(ax, ax + dx) - radius)), right = std::min(map.width - 1, int(std::max(ax, ax + dx) + radius) + 1);
                const int top = std::max(0, int(std::min(ay, ay + dy) - radius)), bottom = std::min(map.height - 1, int(std::max(ay, ay + dy) + radius) + 1);
                for (int py = top; py <= bottom; ++py)
                    for (int px = left; px <= right; ++px) {
                        const float k = std::clamp(((px - ax) * dx + (py - ay) * dy) / length, 0.f, 1.f);
                        const float ex = px - ax - dx * k, ey = py - ay - dy * k;
                        if (ex * ex + ey * ey <= radius * radius) map.data[size_t(py) * map.width + px] = value;
                    }
            }
        }
    }

    struct Level {
        int width, height;
        std::vector<float> data;  // Y, U, V, умноженные на прозрачность, и сама прозрачность
    };

    // Ни разу не виденные места: фон уменьшается ступенями, и каждая подкладывается под более подробную.
    // Дыры получают цвет соседей. Результат — view_, из него берётся фон при удалении.
    void Fill() {
        view_ = plate_;
        if (std::all_of(known_.begin(), known_.end(), [](uint8_t k) { return k == 255; })) return;
        std::vector<Level> levels;
        Level first{std::max(1, w_ >> 3), std::max(1, h_ >> 3), {}};
        first.data.assign(size_t(first.width) * first.height * 4, 0.f);
        ParallelRows(first.height, [&](int begin, int end) {
            for (int y = begin; y < end; ++y)
                for (int x = 0; x < first.width; ++x) {
                    const int x0 = x * bw_ / first.width, x1 = std::max(x0 + 1, (x + 1) * bw_ / first.width);
                    const int y0 = y * bh_ / first.height, y1 = std::max(y0 + 1, (y + 1) * bh_ / first.height);
                    float* cell = &first.data[(size_t(y) * first.width + x) * 4];
                    for (int by = y0; by < y1; ++by)
                        for (int bx = x0; bx < x1; ++bx) {
                            const float a = known_[size_t(by) * bw_ + bx] / 255.f;
                            cell[0] += *PlateY(bx, by) * a;
                            cell[1] += PlateUv(bx, by)[0] * a;
                            cell[2] += PlateUv(bx, by)[1] * a;
                            cell[3] += a;
                        }
                    for (int c = 0; c < 4; ++c) cell[c] /= float((x1 - x0) * (y1 - y0));
                }
        });
        levels.push_back(std::move(first));
        // До одной точки: иначе в середине большой дыры цвету взяться неоткуда и она останется серой.
        // Размер округляется вверх, чтобы не терять край.
        while (levels.back().width > 1 || levels.back().height > 1) {
            const Level& p = levels.back();
            Level next{(p.width + 1) / 2, (p.height + 1) / 2, {}};
            next.data.assign(size_t(next.width) * next.height * 4, 0.f);
            for (int y = 0; y < next.height; ++y)
                for (int x = 0; x < next.width; ++x)
                    for (int k = 0; k < 4; ++k) {
                        const int sx = std::min(x * 2 + (k & 1), p.width - 1), sy = std::min(y * 2 + (k >> 1), p.height - 1);
                        for (int c = 0; c < 4; ++c)
                            next.data[(size_t(y) * next.width + x) * 4 + c] += p.data[(size_t(sy) * p.width + sx) * 4 + c] / 4;
                    }
            levels.push_back(std::move(next));
        }
        for (int k = int(levels.size()) - 2; k >= 0; --k) {
            Level& fine = levels[k];
            for (int y = 0; y < fine.height; ++y)
                for (int x = 0; x < fine.width; ++x) {
                    float* cell = &fine.data[(size_t(y) * fine.width + x) * 4];
                    float under[4];
                    SampleLevel(levels[k + 1], (x + 0.5f) / fine.width, (y + 0.5f) / fine.height, under);
                    const float gap = 1 - cell[3];
                    for (int c = 0; c < 4; ++c) cell[c] += under[c] * gap;
                    // Полупрозрачные места доводятся до непрозрачных, цвет не меняется.
                    if (cell[3] > 1e-4f) {
                        const float solid = 1 - std::pow(1 - std::min(cell[3], 1.f), 16.f);
                        for (int c = 0; c < 3; ++c) cell[c] *= solid / cell[3];
                        cell[3] = solid;
                    }
                }
        }
        const Level& filled = levels[0];
        ParallelRows(bh_, [&](int begin, int end) {
            for (int by = begin; by < end; ++by)
                for (int bx = 0; bx < bw_; ++bx) {
                    const int known = known_[size_t(by) * bw_ + bx];
                    if (known == 255) continue;
                    float under[4];
                    SampleLevel(filled, (bx + 0.5f) / bw_, (by + 0.5f) / bh_, under);
                    if (under[3] < 1e-3f) continue;
                    const int weight = known + (known >> 7);
                    uint8_t* luma = view_.data() + size_t(by) * 2 * w_ + bx * 2;
                    for (uint8_t* p : {luma, luma + 1, luma + w_, luma + w_ + 1}) *p = Mix(int(under[0] / under[3]), *p, weight);
                    uint8_t* uv = view_.data() + size_t(w_) * h_ + size_t(by) * w_ + bx * 2;
                    uv[0] = Mix(int(under[1] / under[3]), uv[0], weight);
                    uv[1] = Mix(int(under[2] / under[3]), uv[1], weight);
                }
        });
    }

    static void SampleLevel(const Level& level, float u, float v, float* out) {
        const float x = std::clamp(u * level.width - 0.5f, 0.f, float(level.width - 1));
        const float y = std::clamp(v * level.height - 0.5f, 0.f, float(level.height - 1));
        const int x0 = int(x), y0 = int(y), x1 = std::min(x0 + 1, level.width - 1), y1 = std::min(y0 + 1, level.height - 1);
        const auto at = [&](int cx, int cy, int c) { return level.data[(size_t(cy) * level.width + cx) * 4 + c]; };
        for (int c = 0; c < 4; ++c)
            out[c] = std::lerp(std::lerp(at(x0, y0, c), at(x1, y0, c), x - x0), std::lerp(at(x0, y1, c), at(x1, y1, c), x - x0), y - y0);
    }

    void RemovePerson() {
        ParallelRows(bh_, [&](int begin, int end) {
            for (int y = begin * 2; y < end * 2; ++y) {
                const uint8_t* s = source_->y + size_t(y) * source_->strideY;
                const uint8_t* p = view_.data() + size_t(y) * w_;
                const uint8_t* m = remove_.data.data() + size_t(y / 2) * bw_;
                uint8_t* o = out_ + size_t(y) * w_;
                for (int x = 0; x < w_; ++x) o[x] = Mix(s[x], p[x], m[x >> 1] + (m[x >> 1] >> 7));
            }
            for (int by = begin; by < end; ++by) {
                const uint8_t* s = source_->uv + size_t(by) * source_->strideUV;
                const uint8_t* p = view_.data() + size_t(w_) * h_ + size_t(by) * w_;
                const uint8_t* m = remove_.data.data() + size_t(by) * bw_;
                uint8_t* o = OutUv(0, by);
                for (int x = 0; x < w_; ++x) o[x] = Mix(s[x], p[x], m[x >> 1] + (m[x >> 1] >> 7));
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

    // Как Put на своём месте, но человек не в фокусе: taps — сдвиги выборок в пикселях.
    template <size_t kCount>
    void PutBlurred(int bx, int by, const int (&taps)[kCount][2], float opacity) {
        const int strength = int(opacity * 256);
        int u = 0, v = 0, total = 0;
        for (int i = 0; i < 4; ++i) {
            const int px = bx * 2 + (i & 1), py = by * 2 + (i >> 1);
            int luma = 0, alphas = 0;
            for (const auto& tap : taps) {
                const int x = std::clamp(px + tap[0], 0, w_ - 1);
                const int y = std::clamp(py + tap[1], 0, h_ - 1);
                const int alpha = alpha_.data[size_t(y) * w_ + x];
                if (!alpha) continue;
                const uint8_t* c = source_->uv + size_t(y / 2) * source_->strideUV + (x & ~1);
                luma += source_->y[size_t(y) * source_->strideY + x] * alpha;
                u += c[0] * alpha;
                v += c[1] * alpha;
                alphas += alpha;
            }
            if (!alphas) continue;
            total += alphas;
            uint8_t& target = out_[size_t(py) * w_ + px];
            target = Mix(target, luma / alphas, alphas * strength / (255 * int(kCount)));
        }
        if (!total) return;
        uint8_t* uv = OutUv(bx, by);
        const int weight = total * strength / (255 * int(kCount) * 4);
        uv[0] = Mix(uv[0], u / total, weight);
        uv[1] = Mix(uv[1], v / total, weight);
    }

    // Движение «камеры»: весь готовый кадр увеличивается от центра и сдвигается, dx и dy — в пикселях.
    void Reframe(float scale, float dx, float dy) {
        frame_.assign(out_, out_ + size_t(w_) * h_ * 3 / 2);
        const auto resample = [&](const uint8_t* in, uint8_t* out, int width, int height, int channels, float shiftX, float shiftY, int y) {
            const float sy = std::clamp((y + 0.5f - height / 2.f - shiftY) / scale + height / 2.f - 0.5f, 0.f, float(height - 1));
            const int y0 = int(sy), y1 = std::min(y0 + 1, height - 1), fy = int((sy - y0) * 256);
            const size_t stride = size_t(width) * channels;
            const uint8_t *a = in + y0 * stride, *b = in + y1 * stride;
            for (int x = 0; x < width; ++x) {
                const float sx = std::clamp((x + 0.5f - width / 2.f - shiftX) / scale + width / 2.f - 0.5f, 0.f, float(width - 1));
                const int x0 = int(sx), x1 = std::min(x0 + 1, width - 1), fx = int((sx - x0) * 256);
                for (int c = 0; c < channels; ++c)
                    out[y * stride + x * channels + c] = Mix(Mix(a[x0 * channels + c], a[x1 * channels + c], fx),
                                                             Mix(b[x0 * channels + c], b[x1 * channels + c], fx), fy);
            }
        };
        const size_t luma = size_t(w_) * h_;
        ParallelRows(bh_, [&](int begin, int end) {
            for (int by = begin; by < end; ++by) {
                resample(frame_.data(), out_, w_, h_, 1, dx, dy, by * 2);
                resample(frame_.data(), out_, w_, h_, 1, dx, dy, by * 2 + 1);
                resample(frame_.data() + luma, out_ + luma, bw_, bh_, 2, dx / 2, dy / 2, by);
            }
        });
    }

    void Dissolve(float t, float blur) {
        static constexpr float kDisc[][2] = {{0, 0}, {0.5f, 0}, {-0.5f, 0}, {0, 0.5f}, {0, -0.5f}, {0.95f, 0.3f}, {-0.95f, -0.3f},
                                             {-0.3f, 0.95f}, {0.3f, -0.95f}, {0.68f, -0.68f}, {-0.68f, 0.68f}, {0.7f, 0.7f}, {-0.7f, -0.7f}};
        const float opacity = 1 - Smooth(t), radius = t * w_ / 160 * blur;
        int taps[std::size(kDisc)][2];
        for (size_t i = 0; i < std::size(kDisc); ++i)
            for (int c = 0; c < 2; ++c) taps[i][c] = int(std::lround(kDisc[i][c] * radius));
        const int reach = int(radius / 2) + 8;  // в блоках, с запасом на мягкий край маски
        ForBlocks([&](int bx, int by) {
            if (radius < 1) Put(bx, by, bx, by, opacity);
            else if (bx > left_ - reach && bx < right_ + reach && by > top_ - reach && by < bottom_ + reach) PutBlurred(bx, by, taps, opacity);
        });
    }

    // Камера резко наезжает, а человек расплывается наружу и гаснет.
    void Zoom(float t, float power) {
        const float centerX = (left_ + right_) / 2.f, centerY = (top_ + bottom_) / 2.f;
        const float k = Smooth(t), bell = std::sin(kPi * t);
        ForBlocks([&](int bx, int by) {
            for (int i = 5; i >= 0; --i) {
                const float scale = 1 + (0.35f * k + i * 0.05f * bell) * power;
                const int sx = int(std::floor(centerX + (bx - centerX) / scale + 0.5f)), sy = int(std::floor(centerY + (by - centerY) / scale + 0.5f));
                // Вокруг человека пусто; запас — на мягкий край маски.
                if (sx < left_ - 8 || sx >= right_ + 8 || sy < top_ - 8 || sy >= bottom_ + 8) continue;
                Put(bx, by, sx, sy, (1 - k) * (i ? 0.2f : 1.f));
            }
        });
        Reframe(1 + 0.14f * bell * power, 0, 0);
    }

    void Cut(float t, float glow) {
        const float flash = std::max(0.f, 1 - std::abs(t - 0.5f) * 3) * 0.85f * glow;
        ForBlocks([&](int bx, int by) {
            if (t < 0.5f) Put(bx, by, bx, by, 1);
            Tint(bx, by, 235, flash);
        });
    }

    // Человек сжимается в светящуюся линию, линия гаснет.
    void Teleport(float t, float glow, float hue) {
        // Насыщенный светлый цвет заданного тона (HSL 100 %, 75 %) в YUV BT.709.
        const auto channel = [&](float n) {
            const float k = std::fmod(n + hue / 30, 12.f);
            return 0.75f - 0.25f * std::clamp(std::min(k - 3, 9 - k), -1.f, 1.f);
        };
        const float r = channel(0), g = channel(8), b = channel(4), y = 0.2126f * r + 0.7152f * g + 0.0722f * b;
        const int haloY = int(16 + 219 * y), haloU = int(128 + 224 * (b - y) / 1.8556f), haloV = int(128 + 224 * (r - y) / 1.5748f);
        const float halo = 0.5f * std::sin(kPi * t) * glow, reach = bh_ * 0.35f;
        const float center = (left_ + right_) / 2.f, middle = (top_ + bottom_) / 2.f;
        const float half = std::max(1.f, (bottom_ - top_) / 2.f);
        const float in = Smooth(t * 2), out = Smooth(t * 2 - 1);
        const float squeeze = 1 - in * 0.97f, width = std::max(2.f, bw_ * 0.006f) * (1 + 3 * (1 - out));
        ForBlocks([&](int bx, int by) {
            if (t < 0.5f) Put(bx, by, int(center + (bx - center) / squeeze), by, 1, in);
            const float dx = (bx - center) / width, dy = (by - middle) / (half * (1 - out * 0.9f));
            const float hx = (bx - center) / reach, hy = (by - middle) / reach, distance = hx * hx + hy * hy;
            if (distance < 9) Tint(bx, by, haloY, halo * std::exp(-distance), haloU, haloV);
            if (std::abs(dx) < 6)
                Tint(bx, by, 235, in * (1 - out) * 1.3f * glow * std::exp(-dx * dx * 0.5f - dy * dy * dy * dy), Mix(128, haloU, 64), Mix(128, haloV, 64));
        });
    }

    // Полосы дёргаются в стороны, цвет расслаивается, полосы пропадают по одной, камера трясётся.
    void Glitch(float t, uint32_t seed, float strength, float shake) {
        const uint32_t step = seed + uint32_t(t * 16);
        const float bell = std::sin(t * kPi), power = (0.35f + 0.65f * bell) * strength;
        const int band = std::max(4, bh_ / 36);
        ForBlocks([&](int bx, int by) {
            const int row = by / band;
            if (Random(row, 7, seed) * 0.8f + 0.1f + (Random(row, 3, step) - 0.5f) * 0.2f < t) return;
            const float jump = Random(row, 1, step);
            const int shift = jump > 0.45f ? int((Random(row, 2, step) - 0.5f) * bw_ * 0.14f * power) : 0;
            Put(bx, by, bx - shift, by, 1, jump > 0.93f ? 0.5f : 0.f, int(bw_ * 0.012f * power));
        });
        const float shock = bell * shake;
        if (shock > 0.05f)
            Reframe(1 + 0.03f * shock, (Random(1, 11, step) - 0.5f) * w_ * 0.03f * shock, (Random(2, 11, step) - 0.5f) * h_ * 0.02f * shock);
    }

    void Smoke(float t, uint32_t seed, int mw, float power, float spread) {
        Map cloud = matteMap_;
        Filter<true>(cloud, scratch_, int(mw / 40 * spread));
        Filter<false>(cloud, scratch_, int(mw / 24 * spread));
        Filter<false>(cloud, scratch_, int(mw / 24 * spread));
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
            Tint(bx, by, int(120 + noise * 110), density * power, 130, 126);
        });
    }

    // Рассыпание: волна идёт по человеку, отставшие зёрна улетают вверх и в сторону.
    void Dust(float t, uint32_t seed, float spread, float size) {
        const float width = float(right_ - left_);
        // Блоки одного зерна летят вместе. Размер задан для 1080p.
        const int grain = std::max(1, int(std::lround(size * bw_ / 960)));
        const auto start = [&](int bx, int by) {
            bx -= bx % grain;
            by -= by % grain;
            const float across = std::clamp((bx - left_) / width, 0.f, 1.f);
            return 0.62f * (across * 0.6f + Noise(bx * 24.f / bw_, by * 24.f / bw_, seed) * 0.3f + Random(bx, by, seed) * 0.1f);
        };
        ForBlocks([&](int bx, int by) {
            if (AlphaAt(bx, by) && t < start(bx, by)) Put(bx, by, bx, by, 1);
        });
        const float reach = bw_ * 0.22f * spread;
        for (int by = top_; by < bottom_; ++by)
            for (int bx = left_; bx < right_; ++bx) {
                if (AlphaAt(bx, by) < 100) continue;
                const float age = (t - start(bx, by)) / 0.38f;
                if (age <= 0 || age >= 1) continue;
                const int gx = bx - bx % grain, gy = by - by % grain;
                const float a = Random(gx, gy, seed + 1), b = Random(gx, gy, seed + 2);
                if (a < age * 0.8f) continue;  // зёрна редеют
                const float swirl = Noise(gx * 0.03f, gy * 0.03f + age * 2, seed + 3) - 0.5f;
                const int dx = int(-(0.3f + b) * age * age * reach + swirl * age * reach * 0.5f);
                const int dy = int(-(0.2f + a) * age * age * reach * 0.8f + swirl * age * reach * 0.6f);
                Put(bx + dx, by + dy, bx, by, 1 - age * age);
            }
    }

    // Осколки — ячейки Вороного на сетке, неподвижной относительно кадра.
    void Shatter(float t, uint32_t seed, float pieces, float spread) {
        const int cell = std::max(8, int(bh_ / 11 / pieces));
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
                const float moveX = (x - centerX) * k * 0.9f * spread;
                const float moveY = (y - centerY) * k * 0.4f * spread + k * k * bh_ * 0.75f;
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
    std::vector<uint8_t> plate_, view_;  // что запомнили и то же с заполненными дырами
    std::vector<uint8_t> frame_;         // копия готового кадра для движения камеры
    std::vector<uint8_t> known_;         // насколько блок 2x2 известен, 0…255
    std::vector<int> owner_;
    Map learnMap_, learnMask_, matteMap_, alpha_, remove_, scratch_, grown_, previousLearn_, previousHide_;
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
PC_API int32_t PcVanishCapture(void* vanish, const PcFrame* frame) {
    if (!vanish || !Valid(frame)) return E_INVALIDARG;
    static_cast<Vanish*>(vanish)->Capture(*frame);
    return S_OK;
}

PC_API float PcVanishLearn(void* vanish, const PcFrame* frame, const float* matte, int32_t mw, int32_t mh, const float* hands,
                           int32_t handCount) {
    if (!vanish || !Valid(frame) || !matte || mw < 16 || mh < 16 || handCount < 0 || (handCount && !hands)) return -1;
    return static_cast<Vanish*>(vanish)->Learn(*frame, matte, mw, mh, hands, handCount);
}

PC_API int32_t PcVanishRender(void* vanish, const PcFrame* frame, const float* matte, int32_t mw, int32_t mh, const float* hands,
                              int32_t handCount, int32_t effect, const float* options, float progress, uint32_t seed,
                              uint8_t* output) {
    if (!vanish || !Valid(frame) || !matte || mw < 16 || mh < 16 || handCount < 0 || (handCount && !hands) || !output || effect < 0 ||
        effect >= kEffectCount || !options)
        return E_INVALIDARG;
    static_cast<Vanish*>(vanish)->Render(*frame, matte, mw, mh, hands, handCount, effect, options, std::clamp(progress, 0.f, 1.f), seed, output);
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
