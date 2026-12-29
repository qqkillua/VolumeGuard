// VolumeGuard audio engine (vgaudio.dll): WASAPI loopback of the source device → processing → output device.
// Copyright (c) 2026 Nikita Bainov (qqkillua). MIT License.
//
// One audio thread (MMCSS "Pro Audio"), waking every ~1 ms ("push mode"):
//   1. takes every packet the source device played (loopback; 2.7 ms packets when the driver allows it),
//   2. converts it (clock drift, sample rate), processes it and queues it in the output device at once,
//   3. keeps the output queue just above what the device takes per period (OutputPacer, Bridge.hpp).
// So there is one buffer, not two (a ring between the devices + the output queue), which roughly halves the
// delay. It also plays silence into the source device, so Windows keeps delivering packets while the game
// is quiet. The engine thread restarts everything after device errors.
#define VGAUDIO_BUILD
#include "vgaudio.h"

#include "Bridge.hpp"
#include "LatencyProbe.hpp"
#include "Processor.hpp"

#include <windows.h>
#include <mmdeviceapi.h>
#include <audioclient.h>
#include <audiopolicy.h>
#include <avrt.h>
#include <mmreg.h>
#include <propidl.h>
#include <propsys.h>

#include <xmmintrin.h>

#include <atomic>
#include <cstdarg>
#include <cstdio>
#include <cstring>
#include <map>
#include <string>
#include <vector>

static_assert(sizeof(vg_status) == 56, "VolumeGuard.exe (Processing.cs, VgStatus) expects this layout");
static_assert(sizeof(vg_latency) == 28, "VolumeGuard.exe (Processing.cs, VgLatency) expects this layout");

namespace {

// GUIDs spelled out, so the build does not depend on which of them a toolchain's uuid library has.
const CLSID kCLSID_MMDeviceEnumerator = { 0xBCDE0395, 0xE52F, 0x467C, { 0x8E, 0x3D, 0xC4, 0x57, 0x92, 0x91, 0x69, 0x2E } };
const IID kIID_IMMDeviceEnumerator = { 0xA95664D2, 0x9614, 0x4F35, { 0xA7, 0x46, 0xDE, 0x8D, 0xB6, 0x36, 0x17, 0xE6 } };
const IID kIID_IAudioClient = { 0x1CB9AD4C, 0xDBFA, 0x4C32, { 0xB1, 0x78, 0xC2, 0xF5, 0x68, 0xA7, 0x03, 0xB2 } };
const IID kIID_IAudioClient3 = { 0x7ED4EE07, 0x8E67, 0x4CD4, { 0x8C, 0x1A, 0x2B, 0x7A, 0x59, 0x87, 0xAD, 0x42 } };
const IID kIID_IAudioRenderClient = { 0xF294ACFC, 0x3146, 0x4483, { 0xA7, 0xBF, 0xAD, 0xDC, 0xA7, 0xC2, 0x60, 0xE2 } };
const IID kIID_IAudioCaptureClient = { 0xC8ADBD64, 0xE71E, 0x48A0, { 0xA4, 0xDE, 0x18, 0x5C, 0x39, 0x5C, 0xD3, 0x17 } };
const GUID kSubtypeFloat = { 0x00000003, 0x0000, 0x0010, { 0x80, 0x00, 0x00, 0xAA, 0x00, 0x38, 0x9B, 0x71 } };
const GUID kSubtypePcm = { 0x00000001, 0x0000, 0x0010, { 0x80, 0x00, 0x00, 0xAA, 0x00, 0x38, 0x9B, 0x71 } };
const IID kIID_IAudioClock = { 0xCD63314F, 0x3FBA, 0x4A1B, { 0x81, 0x2C, 0xEF, 0x96, 0x35, 0x87, 0x28, 0xE7 } };
const IID kIID_IAudioSessionManager2 = { 0x77AA99A0, 0x1BD6, 0x484F, { 0x8B, 0xC7, 0x2C, 0x65, 0x4C, 0x9A, 0x9B, 0x6F } };
const IID kIID_IAudioSessionControl2 = { 0xBFB7FF88, 0x7239, 0x4FC9, { 0x8F, 0xA2, 0x07, 0xC9, 0x50, 0xBE, 0x9C, 0x6D } };
const PROPERTYKEY kPKEY_FriendlyName = { { 0xA45C254E, 0xDF1C, 0x4EFD, { 0x80, 0x20, 0x67, 0xD1, 0x46, 0xA8, 0x50, 0xE0 } }, 14 };

template <class T>
struct Com
{
    T* p = nullptr;
    Com() = default;
    Com(const Com&) = delete;
    Com& operator=(const Com&) = delete;
    ~Com() { reset(); }
    void reset() { if (p) { p->Release(); p = nullptr; } }
    T** put() { reset(); return &p; }
    void** putVoid() { reset(); return reinterpret_cast<void**>(&p); }
    T* operator->() const { return p; }
    explicit operator bool() const { return p != nullptr; }
};

struct CoTaskFormat
{
    WAVEFORMATEX* p = nullptr;
    ~CoTaskFormat() { if (p) CoTaskMemFree(p); }
};

double nowSec()
{
    static const double freq = []() { LARGE_INTEGER f; QueryPerformanceFrequency(&f); return (double)f.QuadPart; }();
    LARGE_INTEGER c;
    QueryPerformanceCounter(&c);
    return (double)c.QuadPart / freq;
}

// ---------------------------------------------------------------------------------------------------------
// audio.log in %APPDATA%\VolumeGuard (next to settings.txt and crash.log)
//
// logLine never touches the disk: it copies the line into a small fixed queue (no allocation) and a writer
// thread appends it to the file. The audio thread logs too (gaps, a low output queue), and before 2.8.5 it
// opened and wrote the file itself: a slow disk (an antivirus scan, a roaming profile) could stall it right
// when it was reporting a problem. The lock is held only for a copy. A full queue drops the line (counted).

CRITICAL_SECTION gLogLock;   // the queue below, and Engine::error_

constexpr int kLogSlots = 64, kLogLineMax = 1200;
char gLogQueue[kLogSlots][kLogLineMax];
int gLogLen[kLogSlots];
int gLogHead = 0, gLogCount = 0;
unsigned gLogDropped = 0;
bool gLogWriting = false;            // the writer has lines out of the queue that are not on disk yet
HANDLE gLogWake = nullptr;           // auto-reset: lines are waiting
CONDITION_VARIABLE gLogIdle;         // queue empty and nothing being written (logFlush)
INIT_ONCE gLogOnce = INIT_ONCE_STATIC_INIT;

std::wstring logPath()
{
    wchar_t appdata[MAX_PATH];
    const DWORD len = GetEnvironmentVariableW(L"APPDATA", appdata, MAX_PATH);
    if (len == 0 || len >= MAX_PATH) return std::wstring();
    std::wstring dir = std::wstring(appdata) + L"\\VolumeGuard";
    CreateDirectoryW(dir.c_str(), nullptr);
    return dir + L"\\audio.log";
}

void appendToLog(const std::wstring& path, const char* text, DWORD size)
{
    // keep it small: start over after 512 KB
    WIN32_FILE_ATTRIBUTE_DATA fa;
    const bool big = GetFileAttributesExW(path.c_str(), GetFileExInfoStandard, &fa) && (fa.nFileSizeHigh || fa.nFileSizeLow > 512 * 1024);
    HANDLE h = CreateFileW(path.c_str(), big ? GENERIC_WRITE : FILE_APPEND_DATA, FILE_SHARE_READ | FILE_SHARE_WRITE,
                           nullptr, big ? CREATE_ALWAYS : OPEN_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (h == INVALID_HANDLE_VALUE) return;
    DWORD w;
    WriteFile(h, text, size, &w, nullptr);
    CloseHandle(h);
}

char gLogBatch[kLogSlots * kLogLineMax + 64];   // the writer thread's

/// Copies the queued lines, and a note about dropped ones, into gLogBatch; returns the byte count and, in
/// lines, how many to remove from the queue once they are in the file. Lock held. The lines stay queued while
/// they are being written, so logFlush waits for them too.
DWORD copyQueuedLocked(int& lines)
{
    DWORD size = 0;
    lines = gLogCount;
    for (int k = 0, i = gLogHead; k < gLogCount; ++k, i = (i + 1) % kLogSlots)
    {
        memcpy(gLogBatch + size, gLogQueue[i], (size_t)gLogLen[i]);
        size += (DWORD)gLogLen[i];
    }
    if (gLogDropped)
    {
        size += (DWORD)snprintf(gLogBatch + size, 64, "(%u log lines dropped: too many at once)\r\n", gLogDropped);
        gLogDropped = 0;
    }
    return size;
}

void popQueuedLocked(int lines)
{
    gLogHead = (gLogHead + lines) % kLogSlots;
    gLogCount -= lines;
}

DWORD WINAPI logWriter(LPVOID)
{
    const std::wstring path = logPath();
    for (;;)
    {
        WaitForSingleObject(gLogWake, INFINITE);
        for (;;)
        {
            int lines = 0;
            EnterCriticalSection(&gLogLock);
            const DWORD size = copyQueuedLocked(lines);
            gLogWriting = size > 0;
            if (!gLogWriting) WakeAllConditionVariable(&gLogIdle);
            LeaveCriticalSection(&gLogLock);
            if (size == 0) break;
            if (!path.empty()) appendToLog(path, gLogBatch, size);
            EnterCriticalSection(&gLogLock);
            popQueuedLocked(lines);
            LeaveCriticalSection(&gLogLock);
        }
    }
}

BOOL CALLBACK startLogWriter(PINIT_ONCE, PVOID, PVOID*)
{
    InitializeConditionVariable(&gLogIdle);
    gLogWake = CreateEventW(nullptr, FALSE, FALSE, nullptr);
    HANDLE t = gLogWake ? CreateThread(nullptr, 0, logWriter, nullptr, 0, nullptr) : nullptr;
    if (t) CloseHandle(t);
    else if (gLogWake) { CloseHandle(gLogWake); gLogWake = nullptr; }
    return TRUE;
}

void logLine(const char* fmt, ...)
{
    char msg[1024];
    va_list ap;
    va_start(ap, fmt);
    vsnprintf(msg, sizeof msg, fmt, ap);
    va_end(ap);

    SYSTEMTIME t;
    GetLocalTime(&t);
    char line[kLogLineMax];
    const int n = snprintf(line, sizeof line, "%04d-%02d-%02d %02d:%02d:%02d.%03d  %s\r\n", t.wYear, t.wMonth, t.wDay,
                           t.wHour, t.wMinute, t.wSecond, t.wMilliseconds, msg);
    InitOnceExecuteOnce(&gLogOnce, startLogWriter, nullptr, nullptr);
    if (!gLogWake) return;   // no writer thread: nothing can be logged
    EnterCriticalSection(&gLogLock);
    if (gLogCount < kLogSlots)
    {
        const int slot = (gLogHead + gLogCount) % kLogSlots;
        const int len = std::max(0, std::min(n, kLogLineMax - 1));
        memcpy(gLogQueue[slot], line, (size_t)len);
        gLogLen[slot] = len;
        ++gLogCount;
    }
    else ++gLogDropped;
    LeaveCriticalSection(&gLogLock);
    SetEvent(gLogWake);
}

/// Waits (up to timeoutMs) until every line logged so far is in the file. Not for the audio thread.
void logFlush(DWORD timeoutMs)
{
    if (!gLogWake) return;
    const ULONGLONG until = GetTickCount64() + timeoutMs;
    EnterCriticalSection(&gLogLock);
    while (gLogCount > 0 || gLogDropped > 0 || gLogWriting)
    {
        const ULONGLONG now = GetTickCount64();
        if (now >= until || !SleepConditionVariableCS(&gLogIdle, &gLogLock, (DWORD)(until - now))) break;
    }
    LeaveCriticalSection(&gLogLock);
}

std::string narrow(const std::wstring& w)
{
    if (w.empty()) return std::string();
    const int n = WideCharToMultiByte(CP_UTF8, 0, w.c_str(), (int)w.size(), nullptr, 0, nullptr, nullptr);
    std::string s((size_t)n, '\0');
    WideCharToMultiByte(CP_UTF8, 0, w.c_str(), (int)w.size(), &s[0], n, nullptr, nullptr);
    return s;
}

std::wstring deviceName(IMMDevice* dev)
{
    std::wstring name;
    Com<IPropertyStore> props;
    if (SUCCEEDED(dev->OpenPropertyStore(STGM_READ, props.put())))
    {
        PROPVARIANT v;
        PropVariantInit(&v);
        if (SUCCEEDED(props->GetValue(kPKEY_FriendlyName, &v)) && v.vt == VT_LPWSTR && v.pwszVal) name = v.pwszVal;
        PropVariantClear(&v);
    }
    return name;
}

bool parseFormat(const WAVEFORMATEX* wf, vga::SampleFormat& f)
{
    f.channels = wf->nChannels;
    f.bitsPerSample = wf->wBitsPerSample;
    f.validBits = wf->wBitsPerSample;
    if (wf->wFormatTag == WAVE_FORMAT_IEEE_FLOAT) f.isFloat = true;
    else if (wf->wFormatTag == WAVE_FORMAT_PCM) f.isFloat = false;
    else if (wf->wFormatTag == WAVE_FORMAT_EXTENSIBLE && wf->cbSize >= 22)
    {
        const WAVEFORMATEXTENSIBLE* x = reinterpret_cast<const WAVEFORMATEXTENSIBLE*>(wf);
        if (IsEqualGUID(x->SubFormat, kSubtypeFloat)) f.isFloat = true;
        else if (IsEqualGUID(x->SubFormat, kSubtypePcm)) f.isFloat = false;
        else return false;
        if (x->Samples.wValidBitsPerSample) f.validBits = x->Samples.wValidBitsPerSample;
        f.channelMask = x->dwChannelMask;   // which speaker each channel is (surround, 2.8.7)
    }
    else return false;
    if (f.channels < 1 || f.channels > 32) return false;
    if (f.isFloat) return f.bitsPerSample == 32 || f.bitsPerSample == 64;
    return f.bitsPerSample == 16 || f.bitsPerSample == 24 || f.bitsPerSample == 32;
}

/// Opens a shared-mode stream on dev. With lowLatency, asks for the smallest engine period the driver
/// supports (IAudioClient3, Windows 10+): the device then works in packets of e.g. 2.7 ms instead of 10 ms,
/// which shortens the whole path. Falls back to a normal stream if that is not possible.
/// periodFrames: how often (in frames) the device engine runs for this stream.
HRESULT openStream(IMMDevice* dev, DWORD flags, REFERENCE_TIME bufferHns, const WAVEFORMATEX* fmt, bool lowLatency,
                   Com<IAudioClient>& client, UINT32& periodFrames, bool& gotLow)
{
    gotLow = false;
    HRESULT hr;
    if (lowLatency)
    {
        Com<IAudioClient3> c3;
        if (SUCCEEDED(dev->Activate(kIID_IAudioClient3, CLSCTX_ALL, nullptr, c3.putVoid())))
        {
            UINT32 def = 0, fund = 0, minP = 0, maxP = 0;
            if (SUCCEEDED(c3->GetSharedModeEnginePeriod(fmt, &def, &fund, &minP, &maxP)) && minP > 0 && minP < def
                && SUCCEEDED(c3->InitializeSharedAudioStream(flags, minP, fmt, nullptr)))
            {
                UINT32 cur = minP;
                WAVEFORMATEX* curFmt = nullptr;
                if (SUCCEEDED(c3->GetCurrentSharedModeEnginePeriod(&curFmt, &cur)) && curFmt) CoTaskMemFree(curFmt);
                periodFrames = cur ? cur : minP;
                gotLow = true;
                client.reset();
                return c3->QueryInterface(kIID_IAudioClient, client.putVoid());
            }
        }
    }
    // a failed Initialize can leave a client unusable: always start from a fresh one
    if (FAILED(hr = dev->Activate(kIID_IAudioClient, CLSCTX_ALL, nullptr, client.putVoid()))) return hr;
    if (FAILED(hr = client->Initialize(AUDCLNT_SHAREMODE_SHARED, flags, bufferHns, 0, fmt, nullptr))) return hr;
    REFERENCE_TIME defP = 100000;
    client->GetDevicePeriod(&defP, nullptr);
    periodFrames = (UINT32)((double)defP * fmt->nSamplesPerSec / 1e7 + 0.5);
    return S_OK;
}

std::string describe(const vga::SampleFormat& f, DWORD rate)
{
    char b[96];
    snprintf(b, sizeof b, "%lu Hz, %d ch, %s%d", (unsigned long)rate, f.channels, f.isFloat ? "float" : "int", f.validBits);
    return b;
}

// ---------------------------------------------------------------------------------------------------------

class Engine
{
public:
    Engine()
    {
        InitializeCriticalSection(&lock_);
        stopEvent_ = CreateEventW(nullptr, TRUE, FALSE, nullptr);
        readyEvent_ = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    }

    int start(const wchar_t* sourceId, const wchar_t* outputId)
    {
        if (!sourceId || !outputId || !*sourceId || !*outputId) return fail(VG_ERR_ARGS, "no device selected");
        if (wcscmp(sourceId, outputId) == 0)
            return fail(VG_ERR_SAME, "source and output are the same device (the sound would feed back into itself)");

        EnterCriticalSection(&lock_);
        if (!stopLocked())
        {
            LeaveCriticalSection(&lock_);
            logFlush(500);
            return fail(VG_ERR_TIMEOUT, "the previous processing has not stopped yet (Windows audio does not respond)");
        }
        sourceId_ = sourceId;
        outputId_ = outputId;
        {
            auto it = srcChoice_.find(sourceId_);
            srcMode_ = it != srcChoice_.end() ? it->second : 0;
            trialScore0_ = -1.0;
            restartQuick_ = false;
        }
        firstResult_ = VG_OK;
        ResetEvent(stopEvent_);
        ResetEvent(readyEvent_);
        state_.store(VG_STATE_STARTING);
        thread_ = CreateThread(nullptr, 0, &Engine::engineThread, this, 0, nullptr);
        if (!thread_)
        {
            state_.store(VG_STATE_STOPPED);
            LeaveCriticalSection(&lock_);
            return fail(VG_ERR_SYSTEM, "could not create the engine thread");
        }
        const DWORD w = WaitForSingleObject(readyEvent_, 5000);
        int result = w == WAIT_OBJECT_0 ? firstResult_ : VG_ERR_TIMEOUT;
        if (result != VG_OK)
        {
            if (result == VG_ERR_TIMEOUT) setError("the engine did not start within 5 s");
            stopLocked();
        }
        LeaveCriticalSection(&lock_);
        if (result != VG_OK) logFlush(500);   // why it failed is in the file before the app shows the error
        return result;
    }

    void stop()
    {
        EnterCriticalSection(&lock_);
        stopLocked();   // at most kStopWaitMs, even if a Windows audio call hangs
        LeaveCriticalSection(&lock_);
        logFlush(500);   // the app may exit right after: get "stopped" and what came before it into the file
    }

    void setParams(const vga::Params& p)
    {
        pMode_.store(p.mode);
        pAmount_.store(p.amount);
        pCeiling_.store(p.ceilingDb);
        pGain_.store(p.inputGainDb);
        pRelease_.store(p.releaseMs);
        pBypass_.store(p.bypass);
    }

    void status(vg_status& s)
    {
        s.state = state_.load();
        s.sourceRate = srcRate_.load();
        s.outputRate = outRate_.load();
        s.underruns = (int)underrunsTotal_.load();
        s.restarts = restarts_.load();
        s.inPeakDb = std::max(-100.0f, vgl::gainToDb(inPeak_.exchange(0.0f)));
        s.outPeakDb = std::max(-100.0f, vgl::gainToDb(outPeak_.exchange(0.0f)));
        s.reductionDb = reduction_.exchange(0.0f);
        s.latencyMs = latencyMs_.load();
        s.bufferMs = bufferMs_.load();
        s.correctionPpm = correctionPpm_.load();
        s.sourceMs = sourceMs_.load();
        s.outputMs = outputMs_.load();
        s.lookaheadMs = lookaheadMs_.load();
    }

    /// Measures the real delay of the running processing, by the places it comes from (LatencyProbe.hpp): plays
    /// short beeps into the source and the output device and listens to both. Blocks ~4 s.
    int measure(vga::LatencyParts& parts)
    {
        EnterCriticalSection(&lock_);
        const bool running = thread_ != nullptr && state_.load() == VG_STATE_RUNNING;
        const std::wstring src = sourceId_, out = outputId_;
        LeaveCriticalSection(&lock_);
        if (!running) return fail(VG_ERR_ARGS, "measure: the processing is not running");
        const HRESULT co = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
        const int priority = GetThreadPriority(GetCurrentThread());
        SetThreadPriority(GetCurrentThread(), THREAD_PRIORITY_TIME_CRITICAL);   // it only sleeps and copies: look on time
        const int r = measureOn(src, out, parts);
        SetThreadPriority(GetCurrentThread(), priority);
        if (SUCCEEDED(co)) CoUninitialize();
        return r;
    }

    int lastError(wchar_t* buf, int cap)
    {
        EnterCriticalSection(&gLogLock);
        std::wstring e = error_;
        LeaveCriticalSection(&gLogLock);
        if (buf && cap > 0)
        {
            const int n = std::min((int)e.size(), cap - 1);
            wmemcpy(buf, e.c_str(), (size_t)n);
            buf[n] = 0;
        }
        return (int)e.size();
    }

    int fail(int code, const char* what)
    {
        setError(what);
        return code;
    }

    void setError(const char* what)
    {
        logLine("error: %s", what);
        std::wstring w;
        for (const char* c = what; *c; ++c) w += (wchar_t)(unsigned char)*c;
        EnterCriticalSection(&gLogLock);
        error_ = w;
        LeaveCriticalSection(&gLogLock);
    }

private:
    /// How long vg_stop / vg_start wait for the engine thread to end.
    static constexpr DWORD kStopWaitMs = 3000;

    /// Asks the engine thread to end and waits up to kStopWaitMs. Returns true when it is gone. Before 2.8.6
    /// this waited without a limit: a Windows audio call that never returns (the audio service hung, e.g. while
    /// Windows ran out of memory) then hung vg_stop, and with it closing VolumeGuard. Now the thread is left to
    /// end on its own (the stop event stays set, so it quits as soon as the call returns); its handle is kept,
    /// so a new start refuses to run a second engine beside it and a later stop waits for it again.
    bool stopLocked()
    {
        if (!thread_) return true;
        SetEvent(stopEvent_);
        if (WaitForSingleObject(thread_, kStopWaitMs) == WAIT_TIMEOUT)
        {
            logLine("the processing did not stop within %lu ms (a Windows audio call does not return); left to end on its own",
                    (unsigned long)kStopWaitMs);
            return false;
        }
        CloseHandle(thread_);
        thread_ = nullptr;
        state_.store(VG_STATE_STOPPED);
        logLine("stopped");
        return true;
    }

    static DWORD WINAPI engineThread(LPVOID self)
    {
        static_cast<Engine*>(self)->engineMain();
        return 0;
    }


    void engineMain()
    {
        // Flush denormals to zero (FTZ, bit 15) and read them as zero (DAZ, bit 6) on this thread: filter states
        // and envelopes fading out in long silence would otherwise reach denormal floats, which the CPU handles
        // many times slower. The DSP code flushes its own envelopes too (the plugin's host decides this there).
        _mm_setcsr(_mm_getcsr() | 0x8040);
#ifdef VG_TEST_HANG_MS
        Sleep(VG_TEST_HANG_MS);   // test build only (tests/test_hang.cpp): a Windows audio call that does not return
#endif
        const HRESULT co = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
        timeBeginPeriod(1);
        bool first = true;
        while (WaitForSingleObject(stopEvent_, 0) == WAIT_TIMEOUT)
        {
            int code = VG_OK;
            const bool ran = runSession(first, code);
            if (first && !ran)
            {
                // the first attempt failed: report to vg_start and quit
                firstResult_ = code;
                SetEvent(readyEvent_);
                break;
            }
            first = false;
            if (WaitForSingleObject(stopEvent_, 0) != WAIT_TIMEOUT) break;
            if (restartQuick_) { restartQuick_ = false; continue; }   // switching the source mode
            // a device was unplugged, disabled or switched to another format: try again every 2 s
            state_.store(VG_STATE_RECONNECTING);
            restarts_.fetch_add(1);
            if (WaitForSingleObject(stopEvent_, 2000) != WAIT_TIMEOUT) break;
        }
        timeEndPeriod(1);
        if (SUCCEEDED(co)) CoUninitialize();
    }

    // Returns true if audio was flowing at some point (so a later failure is a reason to reconnect).
    bool runSession(bool first, int& code)
    {
        Com<IMMDeviceEnumerator> en;
        HRESULT hr = CoCreateInstance(kCLSID_MMDeviceEnumerator, nullptr, CLSCTX_ALL, kIID_IMMDeviceEnumerator, en.putVoid());
        if (FAILED(hr)) { code = VG_ERR_SYSTEM; return report(first, "CoCreateInstance(MMDeviceEnumerator)", hr); }

        Com<IMMDevice> srcDev, outDev;
        if (FAILED(hr = en->GetDevice(sourceId_.c_str(), srcDev.put()))) { code = VG_ERR_SOURCE; return report(first, "source device not found", hr); }
        if (FAILED(hr = en->GetDevice(outputId_.c_str(), outDev.put()))) { code = VG_ERR_OUTPUT; return report(first, "output device not found", hr); }

        // --- source: loopback capture + a silent stream that keeps it running
        Com<IAudioClient> capClient, keepClient, renClient;
        CoTaskFormat capFmt;
        {
            Com<IAudioClient> probe;
            if (FAILED(hr = srcDev->Activate(kIID_IAudioClient, CLSCTX_ALL, nullptr, probe.putVoid())))
            { code = VG_ERR_SOURCE; return report(first, "source: Activate", hr); }
            if (FAILED(hr = probe->GetMixFormat(&capFmt.p))) { code = VG_ERR_SOURCE; return report(first, "source: GetMixFormat", hr); }
        }
        if (!parseFormat(capFmt.p, capFormat_)) { code = VG_ERR_FORMAT; return report(first, "source: unsupported sample format", E_FAIL); }

        // The keep-alive stream goes first: opened with the smallest engine period, it makes the source device
        // run in small packets, so the loopback below delivers the game's sound in small packets too.
        keepFrames_ = 0;
        keep_.reset();
        keepClient_ = nullptr;
        UINT32 srcPeriod = 0;
        bool srcLow = false;
        if (SUCCEEDED(openStream(srcDev.p, 0, 1000000, capFmt.p, srcMode_ == 0, keepClient, srcPeriod, srcLow))
            && SUCCEEDED(keepClient->GetBufferSize(&keepFrames_))
            && SUCCEEDED(keepClient->GetService(kIID_IAudioRenderClient, keep_.putVoid())))
            keepClient_ = keepClient.p;
        else
        {
            keepFrames_ = 0;
            keep_.reset();
            logLine("note: could not open a keep-alive stream on the source device; quiet moments may cause short gaps");
        }

        UINT32 capPeriod = 0;
        bool capLow = false;
        if (FAILED(hr = openStream(srcDev.p, AUDCLNT_STREAMFLAGS_LOOPBACK, 2000000, capFmt.p, false, capClient, capPeriod, capLow)))
        { code = VG_ERR_SOURCE; return report(first, "source: Initialize(loopback)", hr); }
        if (FAILED(hr = capClient->GetService(kIID_IAudioCaptureClient, capture_.putVoid())))
        { code = VG_ERR_SOURCE; return report(first, "source: GetService(capture)", hr); }
        if (keepClient_) capPeriod = std::min(capPeriod, srcPeriod);   // the engine runs at the smaller of the two

        // --- output: event-driven playback, smallest engine period the driver allows
        CoTaskFormat renFmt;
        {
            Com<IAudioClient> probe;
            if (FAILED(hr = outDev->Activate(kIID_IAudioClient, CLSCTX_ALL, nullptr, probe.putVoid())))
            { code = VG_ERR_OUTPUT; return report(first, "output: Activate", hr); }
            if (FAILED(hr = probe->GetMixFormat(&renFmt.p))) { code = VG_ERR_OUTPUT; return report(first, "output: GetMixFormat", hr); }
        }
        vga::SampleFormat outFormat;
        if (!parseFormat(renFmt.p, outFormat)) { code = VG_ERR_FORMAT; return report(first, "output: unsupported sample format", E_FAIL); }
        UINT32 outPeriod = 0;
        bool outLow = false;
        if (FAILED(hr = openStream(outDev.p, AUDCLNT_STREAMFLAGS_EVENTCALLBACK, 0, renFmt.p, true, renClient, outPeriod, outLow)))
        { code = VG_ERR_OUTPUT; return report(first, "output: Initialize", hr); }
        HANDLE renEvent = CreateEventW(nullptr, FALSE, FALSE, nullptr);
        if (!renEvent) { code = VG_ERR_SYSTEM; return report(first, "CreateEvent", E_FAIL); }
        struct EventCloser { HANDLE h; ~EventCloser() { CloseHandle(h); } } closeEvent{ renEvent };
        Com<IAudioRenderClient> render;
        UINT32 renFrames = 0;
        if (FAILED(hr = renClient->SetEventHandle(renEvent)) || FAILED(hr = renClient->GetBufferSize(&renFrames))
            || FAILED(hr = renClient->GetService(kIID_IAudioRenderClient, render.putVoid())))
        { code = VG_ERR_OUTPUT; return report(first, "output: setup", hr); }

        const DWORD srcRate = capFmt.p->nSamplesPerSec, outRate = renFmt.p->nSamplesPerSec;
        srcRate_.store((int)srcRate);
        outRate_.store((int)outRate);
        const double srcPeriodMs = 1000.0 * capPeriod / srcRate, outPeriodMs = 1000.0 * outPeriod / outRate;
        logLine("start: source \"%s\" (%s, packets %.2f ms%s) -> output \"%s\" (%s, period %.2f ms%s, buffer %u frames)%s",
                narrow(deviceName(srcDev.p)).c_str(), describe(capFormat_, srcRate).c_str(), srcPeriodMs, srcLow ? ", low-latency" : "",
                narrow(deviceName(outDev.p)).c_str(), describe(outFormat, outRate).c_str(), outPeriodMs, outLow ? ", low-latency" : "",
                renFrames, keep_ ? "" : ", no keep-alive");
        // stereo, or surround when both devices have more than two channels (see ChannelPlan in Bridge.hpp)
        const vga::ChannelPlan plan = vga::planChannels(capFormat_, outFormat);
        const int nch = plan.channels;
        if (capFormat_.channels > 2 || outFormat.channels > 2)
            logLine("channels: %s", plan.surround ? ("surround, " + std::to_string(nch) + " processed: " + plan.describe()).c_str()
                                                  : "stereo (the source is stereo: played on the output's front left and right)");

        // --- push mode: one thread takes each source packet, processes it and queues it in the output at once.
        // The only buffer is the output device's queue; OutputPacer keeps it just big enough (see Bridge.hpp).
        ring_.init((size_t)srcRate, nch);                  // 1 s of room (normally holds less than a packet)
        vga::DriftResampler rs;
        rs.prepare(srcRate, outRate, 20.0);
        vga::OutputPacer pacer;
        const double packetOut = srcPeriodMs * outRate / 1000.0;
        pacer.prepare(outRate, outPeriod, packetOut, 2.0);
        vga::SourceWatch watch;   // stopped (feed silence) or only late in lumps (wait for it): see Bridge.hpp
        watch.prepare(srcPeriodMs / 1000.0);
        vga::Processor proc;
        proc.prepare(outRate, nch);
        vga::Params params = currentParams();
        proc.setParams(params);
        // one buffer per processed channel (out[c]), and the captured packet interleaved (lr)
        std::vector<float> outBuf((size_t)nch * renFrames), lr(4096 * (size_t)nch);
        float* out[vga::kMaxChannels];
        for (int c = 0; c < nch; ++c) out[c] = outBuf.data() + (size_t)c * renFrames;
        const float lookMs = 1000.0f * (float)proc.latencyFrames() / (float)outRate;
        sourceMs_.store((float)srcPeriodMs);
        lookaheadMs_.store(lookMs);
        const int blockAlign = capFormat_.blockAlign();

        // prime the output with the margin in silence, then start everything
        BYTE* data = nullptr;
        UINT32 prime = std::min(renFrames, (UINT32)pacer.targetFrames() + outPeriod / 2);
        if (SUCCEEDED(render->GetBuffer(prime, &data))) render->ReleaseBuffer(prime, AUDCLNT_BUFFERFLAGS_SILENT);
        if (keepClient_) keepClient_->Start();
        if (FAILED(hr = capClient->Start())) { cleanupCapture(); code = VG_ERR_SOURCE; return report(first, "source: Start", hr); }
        if (FAILED(hr = renClient->Start())) { capClient->Stop(); cleanupCapture(); code = VG_ERR_OUTPUT; return report(first, "output: Start", hr); }

        DWORD taskIndex = 0;
        HANDLE mmcss = AvSetMmThreadCharacteristicsW(L"Pro Audio", &taskIndex);
        state_.store(VG_STATE_BUFFERING);
        if (first) { firstResult_ = VG_OK; SetEvent(readyEvent_); }

        const double t0 = nowSec();
        double scoreSum = 0.0, startedAt = -1.0;
        long scoreN = 0;
        const bool decided = srcChoice_.count(sourceId_) > 0;
        double lastPoll = t0, quietUntil = t0 + 1.0, lastGlitchLog = -1e9, waitSmooth = 0.0, lastLumpLog = -1e9;
        bool produced = false;
        bool silenced = false;   // silence was put into the output since the last audio: fade the next one in
        bool rejoin = false;     // late sound was dropped: crossfade into what comes next
        float lastProd[vga::kMaxChannels] = {};   // the last sample played on each channel
        uint64_t drops = 0;
        double droppedMs = 0.0, lastDropLog = -1e9;
        // joins in the source: a gap Windows reports (DATA_DISCONTINUITY) or sound coming back after silence
        float last[vga::kMaxChannels] = {};       // the last captured sample of each channel
        uint64_t packets = 0, gaps = 0, resumes = 0;
        double lastGapLog = -1e9, lastResumeLog = -1e9;
        const size_t declickFrames = (size_t)std::max(8.0, srcRate * 0.002);   // 2 ms
        uint64_t lastDips = 0;
        hr = S_OK;
        // wake up every ~1 ms, and right when the output device has taken its period (its event)
        HANDLE waits[2] = { stopEvent_, renEvent };
        for (;;)
        {
            const DWORD w = WaitForMultipleObjects(2, waits, FALSE, 1);
            if (w == WAIT_OBJECT_0) break;
            const bool pulled = w == WAIT_OBJECT_0 + 1;
            const double now = nowSec();
            const double dt = std::max(0.0, std::min(0.1, now - lastPoll));
            lastPoll = now;

            // keep-alive: keep its buffer full of silence (its delay does not matter, it is silent)
            if (keep_)
            {
                UINT32 pad = 0;
                if (SUCCEEDED(keepClient_->GetCurrentPadding(&pad)) && pad < keepFrames_)
                {
                    const UINT32 n = keepFrames_ - pad;
                    BYTE* d = nullptr;
                    if (SUCCEEDED(keep_->GetBuffer(n, &d))) keep_->ReleaseBuffer(n, AUDCLNT_BUFFERFLAGS_SILENT);
                }
            }

            // 1. everything the source played since the last poll
            bool wasStalled = silenced;
            const double silentFor = now - watch.lastData();
            UINT32 polledFrames = 0;
            for (;;)
            {
                UINT32 next = 0;
                if (FAILED(hr = capture_->GetNextPacketSize(&next)) || next == 0) break;
                BYTE* cdata = nullptr;
                UINT32 frames = 0;
                DWORD flags = 0;
                if (FAILED(hr = capture_->GetBuffer(&cdata, &frames, &flags, nullptr, nullptr))) break;
                if (frames > 0)
                {
                    const size_t samples = (size_t)frames * (size_t)nch;
                    if (lr.size() < samples) lr.resize(samples);
                    if ((flags & AUDCLNT_BUFFERFLAGS_SILENT) || !cdata || blockAlign <= 0)
                        std::fill(lr.begin(), lr.begin() + samples, 0.0f);
                    else if (plan.surround)
                        vga::foldFrames(cdata, frames, capFormat_, plan, lr.data());
                    else
                        vga::toStereo(cdata, frames, capFormat_, lr.data());
                    const bool gap = (flags & AUDCLNT_BUFFERFLAGS_DATA_DISCONTINUITY) && packets > 0;
                    if (gap || wasStalled)
                    {
                        // after silence we played zeros, so fade in from 0; after a gap, from the last sample
                        if (wasStalled) std::fill(last, last + nch, 0.0f);
                        vga::declickStartN(lr.data(), frames, nch, declickFrames, last);
                        if (gap)
                        {
                            ++gaps;
                            if (now - lastGapLog > 10.0)
                            {
                                lastGapLog = now;
                                logLine("source: gap in the captured sound (%llu so far), smoothed over 2 ms", (unsigned long long)gaps);
                            }
                        }
                        if (wasStalled)
                        {
                            ++resumes;
                            if (now - lastResumeLog > 10.0)
                            {
                                lastResumeLog = now;
                                logLine("source: sound again after %.0f ms of nothing (%llu times so far), faded in",
                                        1000.0 * silentFor, (unsigned long long)resumes);
                            }
                        }
                        wasStalled = false;
                    }
                    for (int c = 0; c < nch; ++c) last[c] = lr[samples - (size_t)nch + (size_t)c];
                    ++packets;
                    ring_.write(lr.data(), frames, now);
                    polledFrames += frames;
                    silenced = false;
                }
                if (FAILED(hr = capture_->ReleaseBuffer(frames))) break;
            }
            if (FAILED(hr)) { logLine("source failed: 0x%08lX", (unsigned long)hr); break; }
            if (polledFrames > 0 && watch.onData(now, (double)polledFrames / srcRate, dt))
            {
                // the source was only late: make the output queue big enough to cover such holes
                pacer.setPacketFrames(watch.holeSec() * outRate);
                if (now - lastLumpLog > 10.0)
                {
                    lastLumpLog = now;
                    logLine("source delivers in lumps (%llu so far): up to %.0f ms of nothing, then all of it; keeping %.1f ms queued",
                            (unsigned long long)watch.lumps(), 1000.0 * watch.holeSec(), pacer.targetMs());
                }
            }

            // 2. how much the output still has queued
            UINT32 padding = 0;
            if (FAILED(hr = renClient->GetCurrentPadding(&padding))) { logLine("output: GetCurrentPadding 0x%08lX", (unsigned long)hr); break; }

            if (watch.holeSec() == 0.0) pacer.setPacketFrames(0.0);   // lumps forgotten: let the margin come down
            const bool stalled = watch.stalled(now);

            // Right after the device took its period the queue is at its lowest: the safety check.
            if (pulled)
            {
                // dt > 8 ms: this thread itself did not run for a while (the system was busy)
                const bool glitch = pacer.onPull((double)padding, produced && !stalled && now > quietUntil, dt > 0.008);
                if (glitch) underrunsTotal_.fetch_add(1);
                if ((glitch || pacer.dips() != lastDips) && now - lastGlitchLog > 5.0)
                {
                    lastGlitchLog = now;
                    logLine("output queue ran low (%llu empty, %llu low), now keeping %.1f ms on average",
                            (unsigned long long)pacer.glitches(), (unsigned long long)pacer.dips(), pacer.targetMs());
                }
                lastDips = pacer.dips();
            }
            // The pacer keeps the WHOLE wait steady: the device queue plus the input still in the ring. The device
            // buffer can be small (~6 ms on a low-latency output, ~22 ms on a 10 ms one); a bigger margin then has
            // to wait in the ring. In 2.8.0 it watched the device queue alone: a margin bigger than the device
            // buffer could hold could never be reached, so it slowed the sound down for ever and the ring grew to ~0.9 s.
            const double pendingOut = rs.pendingInput(ring_) * (double)outRate / srcRate;
            const double corr = pacer.update((double)padding + pendingOut, dt);

            // Far too much waiting (the system hung for a moment, the game loaded a level): drop the oldest input
            // so the delay does not stay (excess counts the device queue and the ring together).
            {
                const double inPerOut = (double)srcRate / outRate;
                const double pending = rs.pendingInput(ring_);
                double drop = 0.0;
                if (pacer.excess() > 0.020 * outRate)
                {
                    drop = std::min(pending, pacer.excess() * inPerOut);
                    pacer.settle(drop / inPerOut);
                }
                // and a hard limit, whatever the pacer thinks: never more than its biggest margin in the ring
                const double hardIn = pacer.maxTargetFrames() * inPerOut;
                if (pending - drop > hardIn) drop = pending - hardIn;
                if (drop >= 1.0)
                {
                    rs.skipInput(ring_, (size_t)drop);
                    rejoin = true;   // crossfade over the jump
                    droppedMs += 1000.0 * drop / srcRate;
                    ++drops;
                    if (now - lastDropLog > 10.0)
                    {
                        lastDropLog = now;
                        logLine("caught up: dropped %.0f ms of late sound (%llu times, %.0f ms in all) to keep the delay short",
                                1000.0 * drop / srcRate, (unsigned long long)drops, droppedMs);
                    }
                }
            }

            // 3. turn everything that arrived into output, process, queue
            const vga::Params p = currentParams();
            if (p != params) { params = p; proc.setParams(p); }
            const UINT32 room = renFrames - std::min(renFrames, padding);
            int n = rs.produce(ring_, out, (int)std::min<UINT32>(room, renFrames), corr);
            if (n > 0)
            {
                // after dropping late sound: glide from the last sample played to the new one over 2 ms
                if (rejoin)
                {
                    const int ramp = std::min(n, (int)(outRate * 0.002));
                    for (int i = 0; i < ramp; ++i)
                    {
                        const float w = 0.5f - 0.5f * std::cos(3.14159265f * (float)(i + 1) / (float)ramp);
                        for (int c = 0; c < nch; ++c) out[c][i] = lastProd[c] + (out[c][i] - lastProd[c]) * w;
                    }
                    rejoin = false;
                }
                for (int c = 0; c < nch; ++c) lastProd[c] = out[c][n - 1];
            }
            if (n == 0 && produced && stalled)
            {
                // the source sends nothing (no keep-alive and the game is quiet): keep the output fed with
                // silence, and do not judge our own timing until sound flows again for a moment
                const UINT32 want = std::min(renFrames, (UINT32)pacer.floorFrames() + outPeriod);
                if (padding < want)
                {
                    n = (int)std::min<UINT32>(want - padding, renFrames);
                    for (int c = 0; c < nch; ++c) std::fill(out[c], out[c] + n, 0.0f);
                    silenced = true;
                    std::fill(lastProd, lastProd + nch, 0.0f);
                }
                quietUntil = now + 0.3;
                state_.store(VG_STATE_BUFFERING);
            }
            else if (n > 0)
            {
                if (!produced) { produced = true; quietUntil = now + 1.0; }
                state_.store(VG_STATE_RUNNING);
            }
            if (n > 0)
            {
                proc.process(out, n);
                if (FAILED(hr = render->GetBuffer((UINT32)n, &data))) { logLine("output: GetBuffer 0x%08lX", (unsigned long)hr); break; }
                if (plan.surround) vga::fromChannels(out, plan, (size_t)n, outFormat, data);
                else vga::fromStereo(out[0], out[1], (size_t)n, outFormat, data);
                if (FAILED(hr = render->ReleaseBuffer((UINT32)n, 0))) { logLine("output: ReleaseBuffer 0x%08lX", (unsigned long)hr); break; }
                // the newest sample waits behind everything queued
                const double waitMs = 1000.0 * (double)(padding + (UINT32)n) / outRate;
                waitSmooth += (waitMs - waitSmooth) * 0.02;
            }

            // status for the UI
            raiseMax(inPeak_, proc.takeInputPeak());
            raiseMax(outPeak_, proc.takeOutputPeak());
            lowerMin(reduction_, proc.takeReductionDb());
            const float bufMs = (float)(1000.0 * (double)ring_.fill() / srcRate);
            bufferMs_.store(bufMs);
            correctionPpm_.store((float)(corr * 1e6));
            outputMs_.store((float)waitSmooth);
            latencyMs_.store((float)srcPeriodMs + bufMs + (float)waitSmooth + lookMs);

            // which source mode is faster here (see srcMode_): measured from 4 to 10 s after the sound started
            if (!decided && produced)
            {
                if (startedAt < 0) startedAt = now;
                const double age = now - startedAt;
                if (age > 4.0) { scoreSum += srcPeriodMs + bufMs + waitSmooth; ++scoreN; }
                if (age > 10.0 && scoreN > 0)
                {
                    const double score = scoreSum / scoreN;
                    if (srcMode_ == 0 && trialScore0_ < 0.0)
                    {
                        if (watch.lumps() >= 30 && watch.holeSec() > 2.0 * srcPeriodMs / 1000.0)
                        {
                            trialScore0_ = score;
                            srcMode_ = 1;
                            logLine("source mode: small packets come in lumps, %.1f ms; trying normal packets", score);
                            restartQuick_ = true;
                            break;
                        }
                        srcChoice_[sourceId_] = 0;   // steady small packets: nothing to try
                        logLine("source mode: small packets, steady (%.1f ms)", score);
                    }
                    else if (srcMode_ == 1 && trialScore0_ >= 0.0)
                    {
                        // normal packets only if clearly faster: they make the worst moment (a packet just missing
                        // the output's period) longer, which the short trial may not have seen yet
                        const int best = score < trialScore0_ - 3.0 ? 1 : 0;
                        srcChoice_[sourceId_] = best;
                        logLine("source mode: normal packets %.1f ms, small packets %.1f ms: keeping %s", score, trialScore0_,
                                best ? "normal packets" : "small packets");
                        if (best == 0) { srcMode_ = 0; restartQuick_ = true; break; }
                    }
                    startedAt = 1e18;   // decided for this session
                }
            }
        }
        if (hr == S_OK && !restartQuick_ && WaitForSingleObject(stopEvent_, 0) != WAIT_OBJECT_0) hr = E_FAIL;

        if (mmcss) AvRevertMmThreadCharacteristics(mmcss);
        renClient->Stop();
        capClient->Stop();
        cleanupCapture();
        if (FAILED(hr)) logLine("session ended: 0x%08lX, reconnecting", (unsigned long)hr);
        return true;
    }

    /// Plays silence with beeps in it into one device (latency measurement).
    struct BeepPlayer
    {
        Com<IAudioClient> client;
        Com<IAudioRenderClient> render;
        Com<IAudioClock> clock;
        CoTaskFormat mix;
        vga::SampleFormat fmt;
        double rate = 48000.0, hz = 2000.0;
        UINT32 bufFrames = 0;
        UINT64 clockFreq = 0, written = 0;
        std::vector<float> x;
        std::vector<double> heldMs;     // what the driver holds after Windows, seen at each look

        bool open(IMMDevice* dev, double toneHz)
        {
            hz = toneHz;
            UINT32 period = 0;
            bool low = false;
            if (FAILED(dev->Activate(kIID_IAudioClient, CLSCTX_ALL, nullptr, client.putVoid())) || FAILED(client->GetMixFormat(&mix.p))
                || !parseFormat(mix.p, fmt)
                || FAILED(openStream(dev, 0, 2000000, mix.p, false, client, period, low))
                || FAILED(client->GetBufferSize(&bufFrames))
                || FAILED(client->GetService(kIID_IAudioRenderClient, render.putVoid()))
                || FAILED(client->GetService(kIID_IAudioClock, clock.putVoid())))
                return false;
            rate = mix.p->nSamplesPerSec;
            clock->GetFrequency(&clockFreq);
            return clockFreq != 0;
        }

        /// Keeps ~30 ms queued. With a beep due, puts it at the start of what it adds; true when it did.
        bool feed(bool due, vga::SentBeep& sent)
        {
            UINT32 pad = 0;
            if (FAILED(client->GetCurrentPadding(&pad))) return false;
            const double now = nowSec();
            UINT64 pos = 0, qpc = 0;
            const bool known = SUCCEEDED(clock->GetPosition(&pos, &qpc)) && pos > 0;
            const double ahead = known ? (double)written - (double)pos * rate / (double)clockFreq : 0.0;   // not played yet
            if (known) heldMs.push_back(1000.0 * std::max(0.0, ahead - (double)pad) / rate);
            const UINT32 want = (UINT32)(rate * 0.03), beep = (UINT32)(rate * vga::kBeepSec);
            if (pad >= want || pad >= bufFrames) return false;
            const UINT32 n = std::min(want - pad, bufFrames - pad);
            const bool put = due && n >= beep && known;
            x.assign(n, 0.0f);
            if (put)
            {
                for (UINT32 i = 0; i < beep; ++i) x[i] = 0.5f * (float)std::sin(2.0 * 3.14159265358979 * hz * i / rate);
                sent.mixAt = now + (double)pad / rate;
                sent.clockAt = (double)qpc * 1e-7 + ahead / rate;
            }
            BYTE* d = nullptr;
            if (FAILED(render->GetBuffer(n, &d))) return false;
            vga::fromStereo(x.data(), x.data(), n, fmt, d);
            render->ReleaseBuffer(n, 0);
            written += n;
            return put;
        }
    };

    /// Records what one device plays (loopback), with the time each packet reached us.
    struct LoopRecorder
    {
        Com<IAudioClient> client;
        Com<IAudioCaptureClient> capture;
        CoTaskFormat mix;
        vga::SampleFormat fmt;
        vga::ProbeTrack track;
        std::vector<float> lr;

        bool open(IMMDevice* dev, double seconds)
        {
            UINT32 period = 0;
            bool low = false;
            if (FAILED(dev->Activate(kIID_IAudioClient, CLSCTX_ALL, nullptr, client.putVoid())) || FAILED(client->GetMixFormat(&mix.p))
                || !parseFormat(mix.p, fmt)
                || FAILED(openStream(dev, AUDCLNT_STREAMFLAGS_LOOPBACK, 5000000, mix.p, false, client, period, low))
                || FAILED(client->GetService(kIID_IAudioCaptureClient, capture.putVoid())))
                return false;
            track.prepare(mix.p->nSamplesPerSec, seconds);
            return true;
        }

        void take()
        {
            const double now = nowSec();
            for (;;)
            {
                UINT32 next = 0, frames = 0;
                if (FAILED(capture->GetNextPacketSize(&next)) || next == 0) return;
                BYTE* d = nullptr;
                DWORD flags = 0;
                UINT64 qpc = 0;
                if (FAILED(capture->GetBuffer(&d, &frames, &flags, nullptr, &qpc))) return;
                if (lr.size() < (size_t)frames * 2) lr.resize((size_t)frames * 2);
                if ((flags & AUDCLNT_BUFFERFLAGS_SILENT) || !d) std::fill(lr.begin(), lr.begin() + (size_t)frames * 2, 0.0f);
                else vga::toStereo(d, frames, fmt, lr.data());
                track.add(lr.data(), frames, now, (double)qpc * 1e-7);
                capture->ReleaseBuffer(frames);
            }
        }
    };

    int measureOn(const std::wstring& srcId, const std::wstring& outId, vga::LatencyParts& parts)
    {
        Com<IMMDeviceEnumerator> en;
        Com<IMMDevice> srcDev, outDev;
        HRESULT hr = CoCreateInstance(kCLSID_MMDeviceEnumerator, nullptr, CLSCTX_ALL, kIID_IMMDeviceEnumerator, en.putVoid());
        if (FAILED(hr) || FAILED(en->GetDevice(srcId.c_str(), srcDev.put()))) return fail(VG_ERR_SOURCE, "measure: source device");
        if (FAILED(en->GetDevice(outId.c_str(), outDev.put()))) return fail(VG_ERR_OUTPUT, "measure: output device");

        const int kPath = 5, kDirect = 3;       // beeps through the processing; straight into the output
        const double kFirst = 0.3, kGap = 0.6, kMax = 0.44, kSeconds = kFirst + kPath * kGap + 0.2;
        BeepPlayer path, direct;
        LoopRecorder src, out;
        if (!path.open(srcDev.p, vga::kPathHz)) return fail(VG_ERR_SOURCE, "measure: could not play into the source device");
        if (!src.open(srcDev.p, kSeconds + 1.0)) return fail(VG_ERR_SOURCE, "measure: could not record the source device");
        if (!direct.open(outDev.p, vga::kDirectHz)) return fail(VG_ERR_OUTPUT, "measure: could not play into the output device");
        if (!out.open(outDev.p, kSeconds + 1.0)) return fail(VG_ERR_OUTPUT, "measure: could not record the output device");

        std::vector<vga::SentBeep> sentPath, sentDirect;
        src.client->Start();
        out.client->Start();
        path.client->Start();
        direct.client->Start();
        const double t0 = nowSec();
        for (double el = 0.0; el < kSeconds; el = nowSec() - t0)
        {
            Sleep(1);
            vga::SentBeep b;
            const int kp = (int)sentPath.size(), kd = (int)sentDirect.size();
            if (path.feed(kp < kPath && el > kFirst + kp * kGap, b)) sentPath.push_back(b);
            if (direct.feed(kd < kDirect && el > kFirst + (kd + 0.5) * kGap, b)) sentDirect.push_back(b);
            src.take();
            out.take();
        }
        path.client->Stop();
        direct.client->Stop();
        src.client->Stop();
        out.client->Stop();

        parts = vga::analyseBeeps(src.track, out.track, sentPath, sentDirect, vga::medianOf(direct.heldMs), kMax);
        if (parts.heard < 3)
        {
            logLine("measure: heard %d of %d beeps", parts.heard, (int)sentPath.size());
            return fail(VG_ERR_TIMEOUT, "measure: the beeps did not come through (too loud around, or bypassed)");
        }
        logLine("measure: real delay %.1f ms = cable %.1f + VolumeGuard %.1f + output driver %.1f (%d beeps); own lag %.1f ms, subtracted; "
                "calculated %.1f ms; source driver holds %.1f ms; by the devices' clocks, as before 2.8.8: %.1f ms",
                parts.total(), parts.cable, parts.program, parts.device, parts.heard, parts.self,
                (double)latencyMs_.load(), vga::medianOf(path.heldMs), parts.byClocks);
        return VG_OK;
    }

    void cleanupCapture()
    {
        if (keepClient_) keepClient_->Stop();
        keepClient_ = nullptr;   // owned by runSession's Com<>
        keep_.reset();
        capture_.reset();
    }

    bool report(bool first, const char* what, HRESULT hr)
    {
        char b[256];
        snprintf(b, sizeof b, "%s (0x%08lX)", what, (unsigned long)hr);
        if (first) setError(b);
        else logLine("reconnect failed: %s", b);
        return false;
    }

    vga::Params currentParams() const
    {
        vga::Params p;
        p.mode = pMode_.load();
        p.amount = pAmount_.load();
        p.ceilingDb = pCeiling_.load();
        p.inputGainDb = pGain_.load();
        p.releaseMs = pRelease_.load();
        p.bypass = pBypass_.load();
        return p;
    }

    static void raiseMax(std::atomic<float>& a, float v)
    {
        float cur = a.load();
        while (v > cur && !a.compare_exchange_weak(cur, v)) {}
    }
    static void lowerMin(std::atomic<float>& a, float v)
    {
        float cur = a.load();
        while (v < cur && !a.compare_exchange_weak(cur, v)) {}
    }

    CRITICAL_SECTION lock_;
    HANDLE thread_ = nullptr, stopEvent_ = nullptr, readyEvent_ = nullptr;
    std::wstring sourceId_, outputId_, error_;
    int firstResult_ = VG_OK;

    // session objects
    vga::FrameRing ring_;
    vga::SampleFormat capFormat_;
    Com<IAudioCaptureClient> capture_;
    Com<IAudioRenderClient> keep_;
    IAudioClient* keepClient_ = nullptr;
    UINT32 keepFrames_ = 0;

    // Source mode: 0 = keep-alive with the smallest engine period (2.7 ms packets), 1 = normal period (10 ms).
    // Some systems deliver the small packets in lumps (~20 ms holes), and then the normal period may be
    // faster in total. When lumps show up, both are tried once (~10 s each) and the faster one is kept for
    // that source device while the DLL is loaded.
    int srcMode_ = 0;
    double trialScore0_ = -1.0;            // latency without lookahead in mode 0, while mode 1 is tried
    std::map<std::wstring, int> srcChoice_;
    bool restartQuick_ = false;            // end the session and start again at once (not a reconnect)

    // parameters (written by vg_set_params)
    std::atomic<int> pMode_{ 1 };
    std::atomic<float> pAmount_{ 50.0f }, pCeiling_{ -1.0f }, pGain_{ 0.0f }, pRelease_{ 100.0f };
    std::atomic<bool> pBypass_{ false };

    // status (read by vg_get_status)
    std::atomic<int> state_{ VG_STATE_STOPPED }, srcRate_{ 0 }, outRate_{ 0 }, restarts_{ 0 };
    std::atomic<uint64_t> underrunsTotal_{ 0 };
    std::atomic<float> inPeak_{ 0.0f }, outPeak_{ 0.0f }, reduction_{ 0.0f };
    std::atomic<float> latencyMs_{ 0.0f }, bufferMs_{ 0.0f }, correctionPpm_{ 0.0f };
    std::atomic<float> sourceMs_{ 0.0f }, outputMs_{ 0.0f }, lookaheadMs_{ 0.0f };
};

Engine* gEngine = nullptr;

} // namespace

BOOL WINAPI DllMain(HINSTANCE, DWORD reason, LPVOID reserved)
{
    if (reason == DLL_PROCESS_ATTACH)
    {
        InitializeCriticalSection(&gLogLock);
        gEngine = new Engine();
    }
    else if (reason == DLL_PROCESS_DETACH && reserved == nullptr)
    {
        // FreeLibrary: the app should call vg_stop first; threads cannot be joined safely from here.
    }
    // Process exit: nothing is done here on purpose. The other threads are already killed, possibly in the middle
    // of using the heap or a lock, and this runs under the loader lock: file and heap work here can hang the exit
    // (2.8.5 wrote the log's last lines here). vg_stop and a failed vg_start flush the log instead.
    return TRUE;
}

// ---------------------------------------------------------------------------------------------------------
// Which device an app plays to — what "Settings → System → Sound → Volume mixer → Output device" sets per app.
// Windows has no public API for it. The interface below is the one the Settings page itself uses (also used
// by the open-source EarTrumpet): the activation factory of "Windows.Media.Internal.AudioPolicyConfig".
// Its IID changed in Windows build 21390 (21H2); the method layout did not, so both IIDs are tried.
// Vtable: IUnknown (3) + IInspectable (3) + 19 other methods, then
//   [25] SetPersistedDefaultAudioEndpoint(UINT32 pid, EDataFlow, ERole, HSTRING deviceInterfacePath)
//   [26] GetPersistedDefaultAudioEndpoint(UINT32 pid, EDataFlow, ERole, HSTRING* deviceInterfacePath)
// The device is given as its interface path: \\?\SWD#MMDEVAPI#<endpoint id>#{e6327cad-…} (render endpoints).
// Windows remembers the choice for the app (by its exe), so it also holds the next time the game starts.

typedef void* HStr;
typedef HRESULT(WINAPI* RoGetActivationFactoryFn)(HStr, REFIID, void**);
typedef HRESULT(WINAPI* WindowsCreateStringFn)(const wchar_t*, UINT32, HStr*);
typedef HRESULT(WINAPI* WindowsDeleteStringFn)(HStr);
typedef const wchar_t*(WINAPI* WindowsGetStringRawBufferFn)(HStr, UINT32*);
typedef HRESULT(STDMETHODCALLTYPE* SetPersistedFn)(void*, UINT32, EDataFlow, ERole, HStr);
typedef HRESULT(STDMETHODCALLTYPE* GetPersistedFn)(void*, UINT32, EDataFlow, ERole, HStr*);

const wchar_t kMmdevPrefix[] = L"\\\\?\\SWD#MMDEVAPI#";
const wchar_t kRenderSuffix[] = L"#{e6327cad-dcec-4949-ae8a-991e976a79d2}";

struct PolicyConfig
{
    RoGetActivationFactoryFn getFactory = nullptr;
    WindowsCreateStringFn createString = nullptr;
    WindowsDeleteStringFn deleteString = nullptr;
    WindowsGetStringRawBufferFn rawBuffer = nullptr;
    IUnknown* factory = nullptr;

    // in the caller's COM apartment; returns S_OK or why not
    HRESULT open()
    {
        HMODULE combase = LoadLibraryW(L"combase.dll");
        if (!combase) return HRESULT_FROM_WIN32(GetLastError());
        getFactory = (RoGetActivationFactoryFn)(void*)GetProcAddress(combase, "RoGetActivationFactory");
        createString = (WindowsCreateStringFn)(void*)GetProcAddress(combase, "WindowsCreateString");
        deleteString = (WindowsDeleteStringFn)(void*)GetProcAddress(combase, "WindowsDeleteString");
        rawBuffer = (WindowsGetStringRawBufferFn)(void*)GetProcAddress(combase, "WindowsGetStringRawBuffer");
        if (!getFactory || !createString || !deleteString || !rawBuffer) return E_NOTIMPL;   // Windows 7
        static const wchar_t cls[] = L"Windows.Media.Internal.AudioPolicyConfig";
        HStr name = nullptr;
        HRESULT hr = createString(cls, (UINT32)(sizeof cls / sizeof cls[0] - 1), &name);
        if (FAILED(hr)) return hr;
        static const IID iids[2] = {
            { 0xab3d4648, 0xe242, 0x459f, { 0xb0, 0x2f, 0x54, 0x1c, 0x70, 0x30, 0x63, 0x24 } },   // build 21390 and later
            { 0x2a59116d, 0x6c4f, 0x45e0, { 0xa7, 0x4f, 0x70, 0x7e, 0x3f, 0xef, 0x92, 0x58 } },   // Windows 10 before 21H2
        };
        for (const IID& iid : iids)
        {
            hr = getFactory(name, iid, reinterpret_cast<void**>(&factory));
            if (SUCCEEDED(hr) && factory) break;
            factory = nullptr;
        }
        deleteString(name);
        return factory ? S_OK : (FAILED(hr) ? hr : E_NOINTERFACE);
    }

    ~PolicyConfig() { if (factory) factory->Release(); }

    void** vtable() const { return *reinterpret_cast<void***>(factory); }

    HRESULT set(UINT32 pid, const wchar_t* endpointId)
    {
        HStr path = nullptr;
        if (endpointId && *endpointId)
        {
            const std::wstring s = std::wstring(kMmdevPrefix) + endpointId + kRenderSuffix;
            const HRESULT hr = createString(s.c_str(), (UINT32)s.size(), &path);
            if (FAILED(hr)) return hr;
        }
        // null = back to the default device. Both roles, as the Settings page does.
        const SetPersistedFn fn = (SetPersistedFn)vtable()[25];
        HRESULT hr = fn(factory, pid, eRender, eMultimedia, path);
        if (SUCCEEDED(hr)) hr = fn(factory, pid, eRender, eConsole, path);
        if (path) deleteString(path);
        return hr;
    }

    std::wstring get(UINT32 pid)
    {
        HStr path = nullptr;
        const GetPersistedFn fn = (GetPersistedFn)vtable()[26];
        if (FAILED(fn(factory, pid, eRender, eMultimedia, &path)) || !path) return std::wstring();
        UINT32 len = 0;
        const wchar_t* raw = rawBuffer(path, &len);
        std::wstring s = raw ? std::wstring(raw, len) : std::wstring();
        deleteString(path);
        const std::wstring pre(kMmdevPrefix), suf(kRenderSuffix);
        if (s.compare(0, pre.size(), pre) == 0) s.erase(0, pre.size());
        if (s.size() >= suf.size() && _wcsicmp(s.c_str() + s.size() - suf.size(), suf.c_str()) == 0) s.erase(s.size() - suf.size());
        return s;
    }
};

int copyOut(const std::wstring& out, wchar_t* buffer, int capacity)
{
    const int need = (int)out.size() + 1;
    if (buffer && capacity >= need) wmemcpy(buffer, out.c_str(), (size_t)need);
    return need;
}

std::wstring processPath(DWORD pid)
{
    std::wstring path;
    HANDLE h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, FALSE, pid);
    if (!h) return path;
    wchar_t buf[MAX_PATH * 2];
    DWORD len = (DWORD)(sizeof buf / sizeof buf[0]);
    if (QueryFullProcessImageNameW(h, 0, buf, &len)) path.assign(buf, len);
    CloseHandle(h);
    return path;
}

extern "C" {

VG_API int vg_version(void) { return VG_API_VERSION; }

VG_API int vg_list_apps(wchar_t* buffer, int capacity)
{
    const HRESULT co = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
    std::wstring out;
    {
        const DWORD self = GetCurrentProcessId();
        std::vector<DWORD> seen;
        Com<IMMDeviceEnumerator> en;
        Com<IMMDeviceCollection> list;
        if (SUCCEEDED(CoCreateInstance(kCLSID_MMDeviceEnumerator, nullptr, CLSCTX_ALL, kIID_IMMDeviceEnumerator, en.putVoid()))
            && SUCCEEDED(en->EnumAudioEndpoints(eRender, DEVICE_STATE_ACTIVE, list.put())))
        {
            UINT count = 0;
            list->GetCount(&count);
            for (UINT i = 0; i < count; ++i)
            {
                Com<IMMDevice> dev;
                if (FAILED(list->Item(i, dev.put()))) continue;
                LPWSTR id = nullptr;
                if (FAILED(dev->GetId(&id)) || !id) continue;
                const std::wstring devId = id;
                CoTaskMemFree(id);
                Com<IAudioSessionManager2> mgr;
                Com<IAudioSessionEnumerator> sessions;
                if (FAILED(dev->Activate(kIID_IAudioSessionManager2, CLSCTX_ALL, nullptr, mgr.putVoid()))
                    || FAILED(mgr->GetSessionEnumerator(sessions.put())))
                    continue;
                int n = 0;
                sessions->GetCount(&n);
                for (int k = 0; k < n; ++k)
                {
                    Com<IAudioSessionControl> ctl;
                    Com<IAudioSessionControl2> ctl2;
                    if (FAILED(sessions->GetSession(k, ctl.put()))
                        || FAILED(ctl->QueryInterface(kIID_IAudioSessionControl2, ctl2.putVoid())))
                        continue;
                    AudioSessionState state = AudioSessionStateExpired;
                    DWORD pid = 0;
                    ctl2->GetState(&state);
                    if (state == AudioSessionStateExpired || FAILED(ctl2->GetProcessId(&pid)) || pid == 0 || pid == self)
                        continue;   // gone, system sounds, or VolumeGuard's own output
                    bool dup = false;
                    for (DWORD s : seen) dup = dup || s == pid;
                    if (dup) continue;
                    seen.push_back(pid);
                    std::wstring path = processPath(pid);
                    if (path.empty()) continue;
                    for (wchar_t& c : path) if (c == L'\t' || c == L'\n') c = L' ';
                    wchar_t num[16];
                    swprintf(num, 16, L"%lu", (unsigned long)pid);
                    out += num;
                    out += L'\t';
                    out += path;
                    out += L'\t';
                    out += devId;
                    out += state == AudioSessionStateActive ? L"\t1\n" : L"\t0\n";
                }
            }
        }
    }
    if (SUCCEEDED(co)) CoUninitialize();
    return copyOut(out, buffer, capacity);
}

VG_API int vg_route_app(unsigned int pid, const wchar_t* deviceId)
{
    if (pid == 0) return VG_ERR_ARGS;
    const HRESULT co = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
    HRESULT hr;
    {
        PolicyConfig pc;
        hr = pc.open();
        if (SUCCEEDED(hr)) hr = pc.set(pid, deviceId);
    }
    if (SUCCEEDED(co)) CoUninitialize();
    logLine("route app pid %u to %s: hr 0x%08lX", pid, deviceId && *deviceId ? "a device" : "default", (unsigned long)hr);
    return SUCCEEDED(hr) ? VG_OK : (int)hr;
}

VG_API int vg_app_route(unsigned int pid, wchar_t* buffer, int capacity)
{
    const HRESULT co = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
    std::wstring out;
    {
        PolicyConfig pc;
        if (SUCCEEDED(pc.open())) out = pc.get(pid);
    }
    if (SUCCEEDED(co)) CoUninitialize();
    return copyOut(out, buffer, capacity);
}

VG_API int vg_list_devices(wchar_t* buffer, int capacity)
{
    const HRESULT co = CoInitializeEx(nullptr, COINIT_MULTITHREADED);   // RPC_E_CHANGED_MODE on an STA thread is fine
    std::wstring out;
    {
        Com<IMMDeviceEnumerator> en;
        Com<IMMDeviceCollection> list;
        if (SUCCEEDED(CoCreateInstance(kCLSID_MMDeviceEnumerator, nullptr, CLSCTX_ALL, kIID_IMMDeviceEnumerator, en.putVoid()))
            && SUCCEEDED(en->EnumAudioEndpoints(eRender, DEVICE_STATE_ACTIVE, list.put())))
        {
            std::wstring defId;
            Com<IMMDevice> def;
            if (SUCCEEDED(en->GetDefaultAudioEndpoint(eRender, eConsole, def.put())))
            {
                LPWSTR id = nullptr;
                if (SUCCEEDED(def->GetId(&id)) && id) { defId = id; CoTaskMemFree(id); }
            }
            UINT count = 0;
            list->GetCount(&count);
            for (UINT i = 0; i < count; ++i)
            {
                Com<IMMDevice> dev;
                if (FAILED(list->Item(i, dev.put()))) continue;
                LPWSTR id = nullptr;
                if (FAILED(dev->GetId(&id)) || !id) continue;
                std::wstring name = deviceName(dev.p);
                for (wchar_t& c : name) if (c == L'\t' || c == L'\n' || c == L'\r') c = L' ';
                out += id;
                out += L'\t';
                out += name;
                out += defId == id ? L"\t1\n" : L"\t0\n";
                CoTaskMemFree(id);
            }
        }
    }
    if (SUCCEEDED(co)) CoUninitialize();
    const int need = (int)out.size() + 1;
    if (buffer && capacity >= need) wmemcpy(buffer, out.c_str(), (size_t)need);
    return need;
}

VG_API int vg_start(const wchar_t* sourceId, const wchar_t* outputId) { return gEngine->start(sourceId, outputId); }

VG_API void vg_stop(void) { gEngine->stop(); }

VG_API void vg_set_params(int mode, float amountPercent, float ceilingDb, float inputGainDb, float releaseMs, int bypass)
{
    vga::Params p;
    p.mode = mode;
    p.amount = amountPercent;
    p.ceilingDb = ceilingDb;
    p.inputGainDb = inputGainDb;
    p.releaseMs = releaseMs;
    p.bypass = bypass != 0;
    gEngine->setParams(p.sanitized());
}

VG_API int vg_get_status(vg_status* status, int size)
{
    if (!status || size < (int)sizeof(vg_status)) return VG_ERR_ARGS;
    gEngine->status(*status);
    return VG_OK;
}

VG_API int vg_last_error(wchar_t* buffer, int capacity) { return gEngine->lastError(buffer, capacity); }

VG_API int vg_measure_latency(vg_latency* latency, int size)
{
    if (!latency || size < (int)sizeof(vg_latency)) return VG_ERR_ARGS;
    vga::LatencyParts p;
    const int r = gEngine->measure(p);
    latency->totalMs = (float)p.total();
    latency->cableMs = (float)p.cable;
    latency->programMs = (float)p.program;
    latency->deviceMs = (float)p.device;
    latency->selfMs = (float)p.self;
    latency->clockMs = (float)p.byClocks;
    latency->beepsHeard = p.heard;
    return r;
}

} // extern "C"
