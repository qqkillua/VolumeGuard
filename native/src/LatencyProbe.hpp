// VolumeGuard audio engine — finding the test beeps of the latency measurement in recorded sound.
// Copyright (c) 2026 Nikita Bainov (qqkillua). MIT License.
//
// The measurement (Engine::measureOn, 2.8.8) splits the delay into the places it comes from. Each beep is seen at
// up to three points, all on one clock (QPC, read by our own thread):
//   W  when Windows should take it from the player's queue (written then, + what was queued before it)
//   S  when it comes out of the source device's loopback, i.e. when VolumeGuard could first have it
//   O  when it comes out of the output device's loopback, i.e. when Windows hands it to the headphones' driver
// cable = S - W, VolumeGuard with its queue = O - S. O is late by the time our own recording of the output takes:
// that is what a beep played straight into the output shows, and it is subtracted. (S is late in the same way, but
// VolumeGuard hears the source through the same loopback, so there it is a real part of the delay.) What the
// headphones' driver still holds after that is what the driver reports itself. Until 2.8.7 the whole path was one number taken from the devices' own clocks; on one
// PC it said 147–196 ms where the parts add up to ~30, with no way to tell which of them was wrong.
// Everything here is plain C++ without Windows, tested offline (tests/test_probe.cpp).
#pragma once

#include <algorithm>
#include <cmath>
#include <cstddef>
#include <vector>

namespace vga {

/// Sound recorded from one device: the level of each frame and when it was available to us.
struct ProbeTrack
{
    double rate = 48000.0;
    std::vector<float> level;     // (L + R) / 2
    std::vector<double> time;     // s: the packet arrived then, plus the frame's place in it
    std::vector<double> clock;    // s: what the device's own time stamps say (for comparison)

    void prepare(double r, double seconds)
    {
        rate = r;
        level.clear(); time.clear(); clock.clear();
        level.reserve((size_t)(r * seconds)); time.reserve((size_t)(r * seconds)); clock.reserve((size_t)(r * seconds));
        batchAt_ = -1.0;
        batchFrames_ = 0;
    }

    /// One packet of interleaved stereo, read at `now`. Packets read in the same look (same `now`) follow each other.
    void add(const float* lr, size_t frames, double now, double clockSec)
    {
        if (now != batchAt_) { batchAt_ = now; batchFrames_ = 0; }
        for (size_t i = 0; i < frames; ++i)
        {
            level.push_back(0.5f * (lr[2 * i] + lr[2 * i + 1]));
            time.push_back(now + (double)(batchFrames_ + i) / rate);
            clock.push_back(clockSec + (double)i / rate);
        }
        batchFrames_ += frames;
    }

private:
    double batchAt_ = -1.0;
    size_t batchFrames_ = 0;
};

constexpr double kBeepSec = 0.004;       // 4 ms: whole periods of both tones below, so they do not see each other
constexpr double kPathHz = 2000.0;       // goes into the source device, through the processing
constexpr double kDirectHz = 3000.0;     // straight into the output device: the measurement's own error

/// Finds a beep of `hz` that should have started between `from` and `to` (s): the place where the recording matches
/// the tone best, whatever its phase. It must stand out from the same measure in the 0.15 s before `from` (the game's
/// own sound): a matched filter finds a beep under loud game sound, a level threshold did not. False: not heard.
inline bool findBeep(const ProbeTrack& t, double hz, double from, double to, size_t& index)
{
    const size_t n = (size_t)std::max(16.0, t.rate * kBeepSec);
    if (t.level.size() <= n) return false;
    std::vector<float> cs(n), sn(n);
    for (size_t k = 0; k < n; ++k)
    {
        const double w = 2.0 * 3.14159265358979323846 * hz * (double)k / t.rate;
        cs[k] = (float)std::cos(w);
        sn[k] = (float)std::sin(w);
    }
    auto match = [&](size_t i) {
        double re = 0.0, im = 0.0;
        for (size_t k = 0; k < n; ++k) { re += t.level[i + k] * cs[k]; im += t.level[i + k] * sn[k]; }
        return std::sqrt(re * re + im * im) * 2.0 / (double)n;   // ≈ the amplitude of a tone filling the window
    };
    const size_t last = t.level.size() - n;
    size_t i = (size_t)(std::lower_bound(t.time.begin(), t.time.end(), from - 0.15) - t.time.begin());
    double before = 0.0, best = 0.0;
    size_t at = i;
    for (; i < last && t.time[i] < from - 0.005; i += 4) before = std::max(before, match(i));
    for (; i < last && t.time[i] < to; ++i)
    {
        const double m = match(i);
        if (m > best) { best = m; at = i; }
    }
    if (best < 0.003 || best < 3.0 * before) return false;
    index = at;
    return true;
}

inline double medianOf(std::vector<double> v)
{
    if (v.empty()) return 0.0;
    std::sort(v.begin(), v.end());
    return v[v.size() / 2];
}

/// The delay of the running processing, in ms, by where it comes from.
struct LatencyParts
{
    double cable = 0.0;      // source device: from the player's queue to its loopback
    double program = 0.0;    // VolumeGuard: conversion, lookahead and the margin in the output queue (less self)
    double device = 0.0;     // what the output's driver says it holds after Windows
    double self = 0.0;       // the measurement's own lag: a beep played straight into the output
    double byClocks = 0.0;   // the whole path by the devices' own clocks (how 2.8.7 and earlier measured it)
    int heard = 0;           // beeps heard at both points
    double total() const { return cable + program + device; }
};

struct SentBeep
{
    double mixAt = 0.0;      // W: when Windows should take it from the queue
    double clockAt = 0.0;    // when it plays by the device's clock
};

/// Puts the parts together. path: beeps sent into the source; direct: beeps sent straight into the output.
inline LatencyParts analyseBeeps(const ProbeTrack& src, const ProbeTrack& out, const std::vector<SentBeep>& path,
                                 const std::vector<SentBeep>& direct, double deviceMs, double maxSec)
{
    LatencyParts p;
    std::vector<double> cable, program, clocks, self;
    for (const SentBeep& b : path)
    {
        size_t is = 0, io = 0;
        if (!findBeep(src, kPathHz, b.mixAt - 0.02, b.mixAt + maxSec, is)) continue;
        const double s = src.time[is];
        if (!findBeep(out, kPathHz, s - 0.005, b.mixAt + maxSec, io)) continue;
        cable.push_back(1000.0 * (s - b.mixAt));
        program.push_back(1000.0 * (out.time[io] - s));
        clocks.push_back(1000.0 * (out.clock[io] - b.clockAt));
    }
    for (const SentBeep& b : direct)
    {
        size_t io = 0;
        if (findBeep(out, kDirectHz, b.mixAt - 0.02, b.mixAt + maxSec, io)) self.push_back(1000.0 * (out.time[io] - b.mixAt));
    }
    p.heard = (int)cable.size();
    p.cable = medianOf(cable);
    p.byClocks = medianOf(clocks);
    p.self = medianOf(self);
    p.program = std::max(0.0, medianOf(program) - std::max(0.0, p.self));
    p.device = deviceMs;
    return p;
}

} // namespace vga
