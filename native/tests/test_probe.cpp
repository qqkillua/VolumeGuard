// Offline test of the latency measurement (LatencyProbe.hpp): beeps with known delays, under game sound, with the
// source delivering in 2.7 ms packets, in 10 ms packets and in lumps, and the output in 10 ms packets.
//   g++ -O2 -std=c++17 -Isrc tests/test_probe.cpp -o test_probe && ./test_probe
#include "LatencyProbe.hpp"

#include <cstdio>
#include <random>

static int failures = 0;
#define CHECK(cond, ...) do { if (!(cond)) { ++failures; std::printf("FAIL: "); std::printf(__VA_ARGS__); std::printf("\n"); } } while (0)

struct Stream
{
    double rate;
    std::vector<float> x;
    Stream(double r, double sec) : rate(r), x((size_t)(r * sec), 0.0f) {}
    void noise(float amp, unsigned seed)
    {
        std::mt19937 rng(seed);
        std::normal_distribution<float> n(0.0f, amp);
        float lp = 0.0f;
        for (float& v : x) { lp += 0.3f * (n(rng) - lp); v += lp; }   // darker than white, like a game
    }
    void beep(double at, double hz, float amp)
    {
        const size_t i0 = (size_t)(at * rate + 0.5), n = (size_t)(rate * vga::kBeepSec);
        for (size_t i = 0; i < n && i0 + i < x.size(); ++i) x[i0 + i] += amp * (float)std::sin(2.0 * 3.14159265358979 * hz * i / rate);
    }
    // the mixer hands out a packet at its start time; we look about every 1.5 ms. holes: nothing for that long, then all.
    // clockOffset: how wrong the device's time stamps are
    vga::ProbeTrack record(double packetSec, double holeSec, double clockOffset, unsigned seed) const
    {
        vga::ProbeTrack t;
        t.prepare(rate, x.size() / rate);
        std::mt19937 rng(seed);
        std::uniform_real_distribution<double> look(0.0010, 0.0020);
        const size_t pk = (size_t)(packetSec * rate + 0.5);
        size_t done = 0;
        double blockedUntil = 0.0, nextHole = 0.05;
        std::vector<float> lr(pk * 2);
        for (double now = 0.0; done + pk <= x.size(); now += look(rng))
        {
            if (holeSec > 0.0 && now >= nextHole) { blockedUntil = now + holeSec; nextHole = now + holeSec + 0.03; }
            if (now < blockedUntil) continue;
            while (done + pk <= x.size() && done / rate <= now)
            {
                for (size_t i = 0; i < pk; ++i) lr[2 * i] = lr[2 * i + 1] = x[done + i];
                t.add(lr.data(), pk, now, done / rate + clockOffset);
                done += pk;
            }
        }
        return t;
    }
};

int main()
{
    struct Case { const char* name; double srcRate, outRate, srcPacket, hole, cable, program, clockOff; float game; };
    const Case cases[] = {
        { "small packets, quiet",            48000, 48000, 128 / 48000.0, 0.0,   0.004, 0.021, 0.0,   0.001f },
        { "small packets, loud game",        48000, 48000, 128 / 48000.0, 0.0,   0.004, 0.021, 0.0,   0.08f },
        { "10 ms packets, 44.1 kHz source",  44100, 48000, 0.010,         0.0,   0.010, 0.030, 0.0,   0.02f },
        { "source in lumps of 20 ms",        48000, 48000, 128 / 48000.0, 0.020, 0.004, 0.030, 0.0,   0.02f },
        { "150 ms lost in the cable",        48000, 48000, 128 / 48000.0, 0.0,   0.154, 0.021, 0.0,   0.02f },
        { "device clock 150 ms off",         48000, 48000, 128 / 48000.0, 0.0,   0.004, 0.021, 0.150, 0.02f },
    };
    for (const Case& c : cases)
    {
        const double len = 6.0, gap = 0.5;
        Stream src(c.srcRate, len), out(c.outRate, len);
        src.noise(c.game, 1);
        out.noise(c.game, 2);
        std::vector<vga::SentBeep> path, direct;
        for (int k = 0; k < 5; ++k)
        {
            const double w = 0.4 + 2 * k * gap + 0.0013 * k, d = w + gap;
            src.beep(w + c.cable, vga::kPathHz, 0.5f);
            out.beep(w + c.cable + c.program, vga::kPathHz, 0.1f);       // the processing turned it down
            out.beep(d, vga::kDirectHz, 0.25f);
            path.push_back({ w, w });
            direct.push_back({ d, d });
        }
        const vga::ProbeTrack ts = src.record(c.srcPacket, c.hole, 0.0, 3), to = out.record(0.010, 0.0, c.clockOff, 4);
        const vga::LatencyParts p = vga::analyseBeeps(ts, to, path, direct, 12.0, 0.45);
        const double tol = c.hole > 0 ? 1000 * c.hole : 2.5;   // lumps really do make the sound come late
        std::printf("%-33s cable %6.1f (true %5.1f)  program %5.1f (true %5.1f)  self %4.1f  by clocks %6.1f  total %6.1f, heard %d\n",
                    c.name, p.cable, 1000 * c.cable, p.program, 1000 * c.program, p.self, p.byClocks, p.total(), p.heard);
        CHECK(p.heard == 5, "%s: heard %d of 5", c.name, p.heard);
        CHECK(p.cable > 1000 * c.cable - 1.0 && p.cable < 1000 * c.cable + tol, "%s: cable %.1f ms", c.name, p.cable);
        CHECK(std::fabs(p.cable + p.program - 1000 * (c.cable + c.program)) < 3.0, "%s: path %.1f ms", c.name, p.cable + p.program);
        CHECK(std::fabs(p.self) < 3.0, "%s: own lag %.1f ms", c.name, p.self);
        CHECK(std::fabs(p.byClocks - 1000 * (c.cable + c.program + c.clockOff)) < 1.0, "%s: by clocks %.1f ms", c.name, p.byClocks);
        CHECK(std::fabs(p.total() - p.cable - p.program - 12.0) < 1e-9, "%s: total", c.name);
    }
    // nothing played: nothing found, however loud the game is
    {
        Stream src(48000, 4.0), out(48000, 4.0);
        src.noise(0.3f, 5);
        out.noise(0.3f, 6);
        const vga::LatencyParts p = vga::analyseBeeps(src.record(0.010, 0, 0, 7), out.record(0.010, 0, 0, 8),
                                                      { { 0.5, 0.5 }, { 1.5, 1.5 }, { 2.5, 2.5 } }, {}, 0.0, 0.45);
        CHECK(p.heard == 0, "found %d beeps in plain noise", p.heard);
    }
    if (failures) { std::printf("%d check(s) failed\n", failures); return 1; }
    std::printf("latency probe checks passed\n");
    return 0;
}
