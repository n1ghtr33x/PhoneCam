// C API для студии: декодер H.264 (Media Foundation + D3D11) и обработка кадров.
#pragma once

#include <cstdint>

#ifdef PHONECAM_NATIVE_EXPORTS
#define PC_API extern "C" __declspec(dllexport)
#else
#define PC_API extern "C" __declspec(dllimport)
#endif

// Кадр NV12 (BT.709, limited range).
struct PcFrame {
    const uint8_t* y;
    const uint8_t* uv;
    int32_t strideY;
    int32_t strideUV;
    int32_t width;
    int32_t height;
    int64_t timestamp;
};

struct PcProcess {
    // Видимая область исходного кадра в пикселях.
    double srcX, srcY, srcWidth, srcHeight;
    // Куда её вписать в выходном кадре; остальное — чёрные поля. Чётные числа.
    int32_t dstX, dstY, dstWidth, dstHeight;
    int32_t flipHorizontal;
    int32_t flipVertical;
    double brightness;  // -1…1
    double contrast;    // 0…2
    double saturation;  // 0…2
};

PC_API int32_t PcDecoderCreate(int32_t useHardware, void** decoder);
PC_API void PcDecoderDestroy(void* decoder);
// Один access unit в Annex B. Результат — HRESULT.
PC_API int32_t PcDecoderFeed(void* decoder, const uint8_t* data, int32_t length, int64_t timestamp);
// S_OK — кадр готов (указатели действуют до следующего вызова), S_FALSE — кадров пока нет.
PC_API int32_t PcDecoderReceive(void* decoder, PcFrame* frame);

// Пишет выходной NV12 плотно: stride == width, UV сразу после Y.
PC_API int32_t PcProcessFrame(const PcFrame* source, const PcProcess* options, uint8_t* output, int32_t width,
                              int32_t height);
// NV12 → BGRA с уменьшением для превью.
PC_API int32_t PcConvertToBgra(const uint8_t* nv12, int32_t width, int32_t height, uint8_t* bgra, int32_t bgraWidth,
                               int32_t bgraHeight, int32_t bgraStride);

// ---- Исчезновение человека. matte — маска 0…1 размером mw×mh, строки подряд.

PC_API void* PcVanishCreate();
PC_API void PcVanishDestroy(void* vanish);
// Запоминает кадр целиком: в нём никого не должно быть.
PC_API int32_t PcVanishCapture(void* vanish, const PcFrame* frame);
// Запоминает фон вокруг человека. hands — по 21 точке (x, y в долях кадра) на кисть. Возвращает долю известного фона 0…1.
PC_API float PcVanishLearn(void* vanish, const PcFrame* frame, const float* matte, int32_t mw, int32_t mh, const float* hands,
                           int32_t handCount);
// options — два параметра эффекта, их смысл и пределы в Core/Vanish/EffectOptions.cs.
// progress: 0 — человек виден, 1 — исчез. Выход — плотный NV12 размером с кадр.
PC_API int32_t PcVanishRender(void* vanish, const PcFrame* frame, const float* matte, int32_t mw, int32_t mh, const float* hands,
                              int32_t handCount, int32_t effect, const float* options, float progress, uint32_t seed,
                              uint8_t* output);
// Вход нейросетей: RGB 0…1 через аффинное преобразование (выход → кадр), planar — CHW, иначе HWC.
PC_API int32_t PcSampleRgb(const PcFrame* frame, const float* matrix, float* output, int32_t width, int32_t height,
                           int32_t planar);

// Поиск лица средствами Windows. Вызывать из MTA-потока.
PC_API int32_t PcFaceCreate(void** face);
PC_API void PcFaceDestroy(void* face);
// box — x, y, ширина, высота в долях кадра. S_OK — лицо найдено, S_FALSE — нет.
PC_API int32_t PcFaceDetect(void* face, const PcFrame* frame, float* box);
