#pragma once

#include <algorithm>
#include <array>
#include <execution>
#include <numeric>

constexpr int kBands = 8;

// Делит строки на полосы и обрабатывает их параллельно.
template <typename Body>
void ParallelRows(int rows, Body body) {
    std::array<int, kBands> bands;
    std::iota(bands.begin(), bands.end(), 0);
    std::for_each(std::execution::par, bands.begin(), bands.end(),
                  [&](int band) { body(rows * band / kBands, rows * (band + 1) / kBands); });
}
