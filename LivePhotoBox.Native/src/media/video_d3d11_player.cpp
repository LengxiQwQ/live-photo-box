#include "video_player_abi.h"
#include "video_stream_orientation.h"

#ifndef NOMINMAX
#define NOMINMAX
#endif
#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif

#include <windows.h>
#include <d3d11.h>
#include <d3d11_1.h>
#include <dxgi.h>
#include <dxgi1_2.h>
#include <dxgi1_4.h>
#include <mmdeviceapi.h>
#include <audioclient.h>

extern "C" {
#include <libavcodec/avcodec.h>
#include <libavformat/avformat.h>
#include <libavutil/avutil.h>
#include <libavutil/display.h>
#include <libavutil/hwcontext.h>
#include <libavutil/hwcontext_d3d11va.h>
#include <libavutil/imgutils.h>
#include <libavutil/pixdesc.h>
#include <libswscale/swscale.h>
}

#include <algorithm>
#include <array>
#include <atomic>
#include <cmath>
#include <condition_variable>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <deque>
#include <memory>
#include <mutex>
#include <string>
#include <thread>
#include <vector>

namespace {

template <typename T>
class ComPtr {
public:
    ComPtr() noexcept = default;
    ~ComPtr() { reset(); }
    ComPtr(const ComPtr&) = delete;
    ComPtr& operator=(const ComPtr&) = delete;
    ComPtr(ComPtr&& other) noexcept : ptr_(other.detach()) {}
    ComPtr& operator=(ComPtr&& other) noexcept {
        if (this != &other) {
            reset();
            ptr_ = other.detach();
        }
        return *this;
    }

    void reset(T* p = nullptr) noexcept {
        if (ptr_) ptr_->Release();
        ptr_ = p;
    }
    T* get() const noexcept { return ptr_; }
    T** put() noexcept { reset(); return &ptr_; }
    T* detach() noexcept {
        T* p = ptr_;
        ptr_ = nullptr;
        return p;
    }
    explicit operator bool() const noexcept { return ptr_ != nullptr; }
    T* operator->() const noexcept { return ptr_; }

private:
    T* ptr_ = nullptr;
};

using PFN_CreateDXGIFactory1 = HRESULT(WINAPI*)(REFIID riid, void** ppFactory);
using PFN_D3D11CreateDevice = HRESULT(WINAPI*)(
    IDXGIAdapter* pAdapter,
    D3D_DRIVER_TYPE DriverType,
    HMODULE Software,
    UINT Flags,
    const D3D_FEATURE_LEVEL* pFeatureLevels,
    UINT FeatureLevels,
    UINT SDKVersion,
    ID3D11Device** ppDevice,
    D3D_FEATURE_LEVEL* pFeatureLevel,
    ID3D11DeviceContext** ppImmediateContext);

constexpr CLSID kClsidMMDeviceEnumerator = {
    0xBCDE0395U, 0xE52FU, 0x467CU, {0x8EU, 0x3DU, 0xC4U, 0x57U, 0x92U, 0x91U, 0x69U, 0x2EU}
};
constexpr GUID kKsDataFormatSubTypeIeeeFloat = {
    0x00000003U, 0x0000U, 0x0010U, {0x80U, 0x00U, 0x00U, 0xAAU, 0x00U, 0x38U, 0x9BU, 0x71U}
};

void CopyTruncated(char* dst, size_t cap, const char* src) noexcept {
    if (!dst || cap == 0) return;
    if (!src) {
        dst[0] = '\0';
        return;
    }
    size_t len = std::strlen(src);
    if (len >= cap) len = cap - 1;
    std::memcpy(dst, src, len);
    dst[len] = '\0';
}

int64_t GetQpcMicroseconds() noexcept {
    LARGE_INTEGER freq{};
    LARGE_INTEGER now{};
    QueryPerformanceFrequency(&freq);
    QueryPerformanceCounter(&now);
    if (freq.QuadPart <= 0) return 0;
    // Split quotient and remainder to avoid 64-bit overflow after ~10.67 days of Windows uptime at 10MHz TSC.
    const int64_t sec = now.QuadPart / freq.QuadPart;
    const int64_t rem = now.QuadPart % freq.QuadPart;
    return sec * 1000000LL + (rem * 1000000LL) / freq.QuadPart;
}

inline bool IsCancelFlagSet(const int32_t* cancel_flag) noexcept {
    if (!cancel_flag) return false;
    return InterlockedCompareExchange(
        reinterpret_cast<volatile LONG*>(const_cast<int32_t*>(cancel_flag)), 0, 0) != 0;
}

int64_t RescaleToUs(int64_t ts, AVRational tb) noexcept {
    if (ts == AV_NOPTS_VALUE || tb.den <= 0 || tb.num <= 0) return 0;
    if (ts > 0) {
        return av_rescale_q_rnd(ts, tb, AVRational{1, 1000000}, AV_ROUND_UP);
    }
    return av_rescale_q(ts, tb, AVRational{1, 1000000});
}

int64_t ComputeBasePtsInStreamTb(const AVStream* stream) noexcept {
    if (!stream || stream->start_time == AV_NOPTS_VALUE)
        return 0;
    const int64_t startUs = RescaleToUs(stream->start_time, stream->time_base);
    if (startUs < -86400000000LL || startUs > 86400000000LL)
        return 0;
    return stream->start_time;
}

bool IsForceSoftwareDecodeRequested() noexcept {
    wchar_t swEnv[8] = {};
    return GetEnvironmentVariableW(L"LPB_VIDEO_PLAYER_FORCE_SW", swEnv, 8) > 0 && swEnv[0] == L'1';
}

bool CodecSupportsD3d11Va(const AVCodec* codec) noexcept {
    if (!codec) return false;
    for (int i = 0;; ++i) {
        const AVCodecHWConfig* cfg = avcodec_get_hw_config(codec, i);
        if (!cfg) break;
        if (cfg->device_type == AV_HWDEVICE_TYPE_D3D11VA &&
            (cfg->methods & AV_CODEC_HW_CONFIG_METHOD_HW_DEVICE_CTX) != 0) {
            return true;
        }
    }
    return false;
}

void RotateBgraBuffer(
    const uint8_t* src,
    int srcStride,
    int srcW,
    int srcH,
    uint8_t* dst,
    int dstStride,
    int rotCw, uint32_t reflection) noexcept {
    if (reflection != 0) {
        lpb::video::rotate_plane_cw(reinterpret_cast<const uint32_t*>(src), srcStride / 4, srcW, srcH,
            reinterpret_cast<uint32_t*>(dst), dstStride / 4, rotCw, reflection);
        return;
    }
    if (rotCw == 0) {
        const size_t rowBytes = static_cast<size_t>(srcW) * 4U;
        for (int y = 0; y < srcH; ++y) {
            std::memcpy(dst + static_cast<size_t>(y) * dstStride, src + static_cast<size_t>(y) * srcStride, rowBytes);
        }
        return;
    }

    if (rotCw == 180) {
        for (int y = 0; y < srcH; ++y) {
            const uint32_t* sRow = reinterpret_cast<const uint32_t*>(src + static_cast<size_t>(y) * srcStride);
            uint32_t* dRow = reinterpret_cast<uint32_t*>(dst + static_cast<size_t>(srcH - 1 - y) * dstStride);
            for (int x = 0; x < srcW; ++x) {
                dRow[srcW - 1 - x] = sRow[x];
            }
        }
        return;
    }

    // Cache-blocked 16x16 tiled transpose for 90 / 270 degree rotation (eliminates L1 cache-line thrashing).
    constexpr int kTile = 16;
    if (rotCw == 90) {
        for (int by = 0; by < srcH; by += kTile) {
            const int yEnd = std::min(by + kTile, srcH);
            for (int bx = 0; bx < srcW; bx += kTile) {
                const int xEnd = std::min(bx + kTile, srcW);
                for (int y = by; y < yEnd; ++y) {
                    const uint32_t* sRow = reinterpret_cast<const uint32_t*>(src + static_cast<size_t>(y) * srcStride);
                    const int dx = srcH - 1 - y;
                    for (int x = bx; x < xEnd; ++x) {
                        uint32_t* dRow = reinterpret_cast<uint32_t*>(dst + static_cast<size_t>(x) * dstStride);
                        dRow[dx] = sRow[x];
                    }
                }
            }
        }
    } else if (rotCw == 270) {
        for (int by = 0; by < srcH; by += kTile) {
            const int yEnd = std::min(by + kTile, srcH);
            for (int bx = 0; bx < srcW; bx += kTile) {
                const int xEnd = std::min(bx + kTile, srcW);
                for (int y = by; y < yEnd; ++y) {
                    const uint32_t* sRow = reinterpret_cast<const uint32_t*>(src + static_cast<size_t>(y) * srcStride);
                    for (int x = bx; x < xEnd; ++x) {
                        uint32_t* dRow = reinterpret_cast<uint32_t*>(dst + static_cast<size_t>(srcW - 1 - x) * dstStride);
                        dRow[y] = sRow[x];
                    }
                }
            }
        }
    }
}

const std::array<uint8_t, 256>& GetHdrToneMapLut(AVColorTransferCharacteristic trc) noexcept {
    static const std::array<uint8_t, 256> kPqLut = [] {
        std::array<uint8_t, 256> lut{};
        for (int i = 0; i < 256; ++i) {
            float v = static_cast<float>(i) / 255.0f;
            v = std::min(1.0f, std::pow(v, 0.72f) * 1.15f);
            lut[static_cast<size_t>(i)] = static_cast<uint8_t>(std::clamp(v * 255.0f + 0.5f, 0.0f, 255.0f));
        }
        return lut;
    }();
    static const std::array<uint8_t, 256> kHlgLut = [] {
        std::array<uint8_t, 256> lut{};
        for (int i = 0; i < 256; ++i) {
            float v = static_cast<float>(i) / 255.0f;
            v = std::min(1.0f, std::pow(v, 0.88f) * 1.06f);
            lut[static_cast<size_t>(i)] = static_cast<uint8_t>(std::clamp(v * 255.0f + 0.5f, 0.0f, 255.0f));
        }
        return lut;
    }();
    return (trc == AVCOL_TRC_SMPTE2084) ? kPqLut : kHlgLut;
}

void ApplySimpleHdrToneMapToBgra(uint8_t* bgra, int stride, int w, int h, AVColorTransferCharacteristic trc) noexcept {
    if (trc != AVCOL_TRC_ARIB_STD_B67 && trc != AVCOL_TRC_SMPTE2084) return;
    const auto& lut = GetHdrToneMapLut(trc);
    for (int y = 0; y < h; ++y) {
        uint8_t* row = bgra + static_cast<size_t>(y) * stride;
        for (int x = 0; x < w; ++x) {
            uint8_t* px = row + static_cast<size_t>(x) * 4U;
            px[0] = lut[px[0]];
            px[1] = lut[px[1]];
            px[2] = lut[px[2]];
            px[3] = 255;
        }
    }
}

class WasapiAudioSink {
public:
    ~WasapiAudioSink() { Shutdown(); }

    bool Initialize(int sourceSampleRate) noexcept {
        Shutdown();
        sourceSampleRate_ = sourceSampleRate > 0 ? sourceSampleRate : 48000;
        {
            std::lock_guard<std::mutex> lock(init_mutex_);
            init_done_ = false;
            init_ok_ = false;
        }
        stop_pump_.store(false);
        playing_.store(false);
        reset_pending_.store(false);
        eos_.store(false);
        active_.store(false);
        submitted_frames_.store(0);
        dropped_frames_.store(0);
        underruns_.store(0);
        last_submit_qpc_us_.store(0);

        pump_thread_ = std::thread(&WasapiAudioSink::PumpLoop, this);
        {
            std::unique_lock<std::mutex> lock(init_mutex_);
            init_cv_.wait(lock, [&] { return init_done_; });
            if (!init_ok_) {
                if (pump_thread_.joinable()) {
                    lock.unlock();
                    pump_thread_.join();
                }
                return false;
            }
        }
        return true;
    }

    void Start() noexcept {
        if (!active_.load()) return;
        playing_.store(true);
        pump_cv_.notify_all();
    }

    void Pause() noexcept {
        playing_.store(false);
        pump_cv_.notify_all();
    }

    void StopAndReset() noexcept {
        playing_.store(false);
        reset_pending_.store(true);
        eos_.store(false);
        last_submit_qpc_us_.store(0);
        {
            std::lock_guard<std::mutex> qlock(queue_mutex_);
            pcm_queue_.clear();
            resamplePhase_ = 0.0;
            hasPrev_ = false;
            prevSample_.clear();
        }
        pump_cv_.notify_all();
    }

    void MarkEndOfStream() noexcept {
        eos_.store(true);
        pump_cv_.notify_all();
    }

    void SetAudioParams(bool muted, float volume) noexcept {
        const bool prevMuted = muted_.exchange(muted);
        volume_.store(std::clamp(volume, 0.0f, 2.0f));
        if (prevMuted != muted) {
            audio_params_dirty_.store(true);
            pump_cv_.notify_all();
        }
    }

    void Shutdown() noexcept {
        stop_pump_.store(true);
        playing_.store(false);
        pump_cv_.notify_all();
        if (pump_thread_.joinable()) {
            pump_thread_.join();
        }
        active_.store(false);
        {
            std::lock_guard<std::mutex> qlock(queue_mutex_);
            pcm_queue_.clear();
            resamplePhase_ = 0.0;
            hasPrev_ = false;
            prevSample_.clear();
        }
    }

    bool IsActive() const noexcept { return active_.load(); }

    int GetQueuedMs() const noexcept {
        int32_t ms = 0;
        GetStats(&ms, nullptr, nullptr, nullptr);
        return ms;
    }

    void GetStats(
        int32_t* outQueuedMs,
        uint64_t* outSubmittedFrames,
        uint64_t* outDroppedFrames,
        uint64_t* outUnderruns) const noexcept {
        size_t qSamples = 0;
        {
            std::lock_guard<std::mutex> qlock(queue_mutex_);
            qSamples = pcm_queue_.size();
        }
        const int denom = std::max(1, mixSampleRate_ * mixChannels_);
        if (outQueuedMs) *outQueuedMs = static_cast<int32_t>((qSamples * 1000ULL) / static_cast<size_t>(denom));
        if (outSubmittedFrames) *outSubmittedFrames = submitted_frames_.load();
        if (outDroppedFrames) *outDroppedFrames = dropped_frames_.load();
        if (outUnderruns) *outUnderruns = underruns_.load();
    }

    void SubmitFrame(const AVFrame* frame, bool muted, float volume) noexcept {
        SetAudioParams(muted, volume);
        if (!active_.load() || !frame || frame->nb_samples <= 0) return;

        const int inSamples = frame->nb_samples;
        const int inCh = frame->ch_layout.nb_channels > 0 ? frame->ch_layout.nb_channels : 2;
        const int inRate = frame->sample_rate > 0 ? frame->sample_rate : mixSampleRate_;
        const auto fmt = static_cast<AVSampleFormat>(frame->format);
        const int outCh = mixChannels_;
        const int outRate = mixSampleRate_;
        if (outCh <= 0 || outRate <= 0) return;

        auto readSample = [&](int ch, int idx) -> float {
            int clampedCh = std::min(ch, inCh - 1);
            int clampedIdx = std::clamp(idx, 0, inSamples - 1);
            const uint8_t* const* planes = frame->extended_data ? frame->extended_data : frame->data;
            auto getPlane = [&](int planeIdx) -> const uint8_t* {
                return planes ? planes[planeIdx] : nullptr;
            };
            switch (fmt) {
            case AV_SAMPLE_FMT_FLTP: {
                const uint8_t* p = getPlane(clampedCh);
                return p ? reinterpret_cast<const float*>(p)[clampedIdx] : 0.0f;
            }
            case AV_SAMPLE_FMT_FLT: {
                const uint8_t* p = getPlane(0);
                return p ? reinterpret_cast<const float*>(p)[clampedIdx * inCh + clampedCh] : 0.0f;
            }
            case AV_SAMPLE_FMT_S16P: {
                const uint8_t* p = getPlane(clampedCh);
                return p ? reinterpret_cast<const int16_t*>(p)[clampedIdx] / 32768.0f : 0.0f;
            }
            case AV_SAMPLE_FMT_S16: {
                const uint8_t* p = getPlane(0);
                return p ? reinterpret_cast<const int16_t*>(p)[clampedIdx * inCh + clampedCh] / 32768.0f : 0.0f;
            }
            case AV_SAMPLE_FMT_S32P:
                return static_cast<float>(reinterpret_cast<const int32_t*>(frame->data[clampedCh])[clampedIdx] / 2147483648.0);
            case AV_SAMPLE_FMT_S32:
                return static_cast<float>(reinterpret_cast<const int32_t*>(frame->data[0])[clampedIdx * inCh + clampedCh] / 2147483648.0);
            default:
                return 0.0f;
            }
        };

        std::lock_guard<std::mutex> qlock(queue_mutex_);
        const size_t maxFloats = static_cast<size_t>(outRate) * static_cast<size_t>(outCh) * 10U;
        size_t addedFrames = 0;

        if (inRate == outRate) {
            const size_t neededFloats = static_cast<size_t>(inSamples) * static_cast<size_t>(outCh);
            if (pcm_queue_.size() + neededFloats > maxFloats) {
                dropped_frames_.fetch_add(static_cast<uint64_t>(inSamples));
                return;
            }
            for (int i = 0; i < inSamples; ++i) {
                for (int c = 0; c < outCh; ++c) {
                    pcm_queue_.push_back(readSample(c, i));
                }
            }
            prevSample_.resize(static_cast<size_t>(outCh));
            for (int c = 0; c < outCh; ++c) {
                prevSample_[static_cast<size_t>(c)] = readSample(c, inSamples - 1);
            }
            hasPrev_ = true;
            resamplePhase_ = 0.0;
            addedFrames = static_cast<size_t>(inSamples);
        } else {
            if (!hasPrev_ || static_cast<int>(prevSample_.size()) != outCh) {
                prevSample_.resize(static_cast<size_t>(outCh));
                for (int c = 0; c < outCh; ++c) {
                    prevSample_[static_cast<size_t>(c)] = readSample(c, 0);
                }
                hasPrev_ = true;
                resamplePhase_ = 1.0;
            }

            const double step = static_cast<double>(inRate) / static_cast<double>(outRate);
            while (resamplePhase_ < static_cast<double>(inSamples)) {
                if (pcm_queue_.size() + static_cast<size_t>(outCh) > maxFloats) {
                    dropped_frames_.fetch_add(1ULL);
                    resamplePhase_ += step;
                    continue;
                }
                const double pos = resamplePhase_ - 1.0;
                const int idx0 = static_cast<int>(std::floor(pos));
                const int idx1 = idx0 + 1;
                const float frac = static_cast<float>(pos - static_cast<double>(idx0));
                for (int c = 0; c < outCh; ++c) {
                    const float s0 = (idx0 < 0) ? prevSample_[static_cast<size_t>(c)] : readSample(c, idx0);
                    const float s1 = readSample(c, idx1);
                    pcm_queue_.push_back(s0 + (s1 - s0) * frac);
                }
                resamplePhase_ += step;
                ++addedFrames;
            }

            for (int c = 0; c < outCh; ++c) {
                prevSample_[static_cast<size_t>(c)] = readSample(c, inSamples - 1);
            }
            resamplePhase_ -= static_cast<double>(inSamples);
        }

        if (addedFrames > 0) {
            submitted_frames_.fetch_add(static_cast<uint64_t>(addedFrames));
            last_submit_qpc_us_.store(GetQpcMicroseconds());
            pump_cv_.notify_all();
        }
    }

private:
    void PumpLoop() noexcept {
        HRESULT hrCo = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
        const bool coInit = SUCCEEDED(hrCo);

        ComPtr<IAudioClient> client;
        ComPtr<IAudioRenderClient> render;
        ComPtr<ISimpleAudioVolume> simpleVol;
        bool isFloat = true;
        int bitsPerSample = 32;
        int mixSampleRate = 48000;
        int mixChannels = 2;
        UINT32 bufferFrames = 0;

        bool ok = false;
        do {
            ComPtr<IMMDeviceEnumerator> enumerator;
            if (FAILED(CoCreateInstance(
                    kClsidMMDeviceEnumerator, nullptr, CLSCTX_ALL,
                    __uuidof(IMMDeviceEnumerator), reinterpret_cast<void**>(enumerator.put())))) {
                break;
            }

            ComPtr<IMMDevice> device;
            if (FAILED(enumerator->GetDefaultAudioEndpoint(eRender, eConsole, device.put()))) {
                break;
            }

            if (FAILED(device->Activate(__uuidof(IAudioClient), CLSCTX_ALL, nullptr, reinterpret_cast<void**>(client.put())))) {
                break;
            }

            WAVEFORMATEX* rawMix = nullptr;
            if (FAILED(client->GetMixFormat(&rawMix)) || !rawMix) {
                break;
            }

            mixSampleRate = static_cast<int>(rawMix->nSamplesPerSec);
            mixChannels = static_cast<int>(rawMix->nChannels);
            isFloat = (rawMix->wFormatTag == WAVE_FORMAT_IEEE_FLOAT);
            if (rawMix->wFormatTag == WAVE_FORMAT_EXTENSIBLE && rawMix->cbSize >= 22) {
                const auto* ext = reinterpret_cast<const WAVEFORMATEXTENSIBLE*>(rawMix);
                isFloat = (std::memcmp(&ext->SubFormat, &kKsDataFormatSubTypeIeeeFloat, sizeof(GUID)) == 0);
            }
            bitsPerSample = static_cast<int>(rawMix->wBitsPerSample);

            const REFERENCE_TIME hnsBuffer = 2000000; // 200ms WASAPI device buffer fed continuously at 8ms
            HRESULT hrInit = client->Initialize(AUDCLNT_SHAREMODE_SHARED, 0, hnsBuffer, 0, rawMix, nullptr);
            CoTaskMemFree(rawMix);
            if (FAILED(hrInit)) {
                break;
            }

            if (FAILED(client->GetBufferSize(&bufferFrames)) ||
                FAILED(client->GetService(__uuidof(IAudioRenderClient), reinterpret_cast<void**>(render.put())))) {
                break;
            }

            // 获取会话级硬件/混音器静音接口，确保静音瞬间零延迟生效（即使环形缓冲内已有 ~100ms 残留 PCM 也绝不漏音）
            (void)client->GetService(__uuidof(ISimpleAudioVolume), reinterpret_cast<void**>(simpleVol.put()));
            if (simpleVol) {
                simpleVol->SetMute(muted_.load() ? TRUE : FALSE, nullptr);
            }

            ok = (bufferFrames > 0 && mixSampleRate > 0 && mixChannels > 0);
        } while (false);

        if (ok) {
            mixSampleRate_ = mixSampleRate;
            mixChannels_ = mixChannels;
            active_.store(true);
        }

        {
            std::lock_guard<std::mutex> lock(init_mutex_);
            init_ok_ = ok;
            init_done_ = true;
        }
        init_cv_.notify_all();

        if (!ok) {
            simpleVol.reset();
            render.reset();
            client.reset();
            if (coInit) CoUninitialize();
            return;
        }

        bool started = false;
        bool appliedHardwareMute = muted_.load();
        int64_t playStartQpcUs = 0;
        std::vector<float> drainBuf;

        auto syncHardwareMute = [&]() noexcept {
            const bool wantMuted = muted_.load();
            if (audio_params_dirty_.exchange(false) || wantMuted != appliedHardwareMute) {
                if (simpleVol) {
                    simpleVol->SetMute(wantMuted ? TRUE : FALSE, nullptr);
                }
                appliedHardwareMute = wantMuted;
            }
        };

        while (!stop_pump_.load()) {
            syncHardwareMute();

            if (reset_pending_.exchange(false)) {
                if (started) {
                    client->Stop();
                    started = false;
                }
                playStartQpcUs = 0;
                client->Reset();
            }

            if (!playing_.load()) {
                if (started) {
                    client->Stop();
                    started = false;
                }
                playStartQpcUs = 0;
                std::unique_lock<std::mutex> lock(pump_wait_mutex_);
                pump_cv_.wait_for(lock, std::chrono::milliseconds(20), [&] {
                    return stop_pump_.load() || playing_.load() || reset_pending_.load() || audio_params_dirty_.load();
                });
                continue;
            }

            if (playStartQpcUs == 0) {
                playStartQpcUs = GetQpcMicroseconds();
            }

            UINT32 padding = 0;
            if (SUCCEEDED(client->GetCurrentPadding(&padding))) {
                const UINT32 avail = bufferFrames > padding ? (bufferFrames - padding) : 0U;
                size_t queuedFramesAfter = 0;
                UINT32 toWrite = 0;

                if (avail > 0) {
                    std::lock_guard<std::mutex> qlock(queue_mutex_);
                    const size_t queuedFrames = pcm_queue_.size() / static_cast<size_t>(mixChannels);
                    toWrite = static_cast<UINT32>(std::min<size_t>(avail, queuedFrames));
                    if (toWrite > 0) {
                        const size_t count = static_cast<size_t>(toWrite) * static_cast<size_t>(mixChannels);
                        drainBuf.resize(count);
                        for (size_t i = 0; i < count; ++i) {
                            drainBuf[i] = pcm_queue_.front();
                            pcm_queue_.pop_front();
                        }
                    }
                    queuedFramesAfter = pcm_queue_.size() / static_cast<size_t>(mixChannels);
                } else {
                    std::lock_guard<std::mutex> qlock(queue_mutex_);
                    queuedFramesAfter = pcm_queue_.size() / static_cast<size_t>(mixChannels);
                }

                if (toWrite > 0) {
                    BYTE* data = nullptr;
                    if (SUCCEEDED(render->GetBuffer(toWrite, &data)) && data) {
                        const bool isMuted = muted_.load();
                        const float gain = isMuted ? 0.0f : std::clamp(volume_.load(), 0.0f, 2.0f);
                        const size_t totalSamples = static_cast<size_t>(toWrite) * static_cast<size_t>(mixChannels);
                        bool written = false;
                        auto sanitizeSample = [gain](float raw) -> double {
                            double scaled = static_cast<double>(raw) * static_cast<double>(gain);
                            return std::isfinite(scaled) ? std::clamp(scaled, -1.0, 1.0) : 0.0;
                        };
                        if (isFloat && bitsPerSample == 32) {
                            auto* dst = reinterpret_cast<float*>(data);
                            for (size_t i = 0; i < totalSamples; ++i) {
                                dst[i] = static_cast<float>(sanitizeSample(drainBuf[i]));
                            }
                            written = true;
                        } else if (!isFloat && bitsPerSample == 16) {
                            auto* dst = reinterpret_cast<int16_t*>(data);
                            for (size_t i = 0; i < totalSamples; ++i) {
                                dst[i] = static_cast<int16_t>(sanitizeSample(drainBuf[i]) * 32767.0);
                            }
                            written = true;
                        } else if (!isFloat && bitsPerSample == 32) {
                            auto* dst = reinterpret_cast<int32_t*>(data);
                            for (size_t i = 0; i < totalSamples; ++i) {
                                dst[i] = static_cast<int32_t>(sanitizeSample(drainBuf[i]) * 2147483647.0);
                            }
                            written = true;
                        } else if (!isFloat && bitsPerSample == 24) {
                            for (size_t i = 0; i < totalSamples; ++i) {
                                int32_t v = static_cast<int32_t>(sanitizeSample(drainBuf[i]) * 8388607.0);
                                data[i * 3 + 0] = static_cast<BYTE>(v & 0xFF);
                                data[i * 3 + 1] = static_cast<BYTE>((v >> 8) & 0xFF);
                                data[i * 3 + 2] = static_cast<BYTE>((v >> 16) & 0xFF);
                            }
                            written = true;
                        }
                        render->ReleaseBuffer(toWrite, (isMuted || !written) ? AUDCLNT_BUFFERFLAGS_SILENT : 0);
                    }
                }

                if (!started && (toWrite > 0 || padding > 0)) {
                    const UINT32 totalBuffered = padding + toWrite;
                    const UINT32 minPreroll = static_cast<UINT32>((mixSampleRate * 60) / 1000);
                    const bool elapsedTimeout = (GetQpcMicroseconds() - playStartQpcUs) >= 100000LL;
                    if (totalBuffered >= minPreroll || eos_.load() || elapsedTimeout) {
                        syncHardwareMute();
                        if (SUCCEEDED(client->Start())) {
                            started = true;
                        }
                    }
                }

                const int64_t lastSub = last_submit_qpc_us_.load();
                const bool hadRecentAudio = lastSub > 0 && (GetQpcMicroseconds() - lastSub) <= 150000LL;
                if (started && !eos_.load() && padding == 0 && toWrite == 0 && queuedFramesAfter == 0 &&
                    submitted_frames_.load() > 0 && playing_.load() && hadRecentAudio) {
                    underruns_.fetch_add(1ULL);
                }
            }

            std::unique_lock<std::mutex> lock(pump_wait_mutex_);
            pump_cv_.wait_for(lock, std::chrono::milliseconds(8), [&] {
                return stop_pump_.load() || !playing_.load() || reset_pending_.load() || audio_params_dirty_.load();
            });
        }

        if (started) {
            client->Stop();
        }
        simpleVol.reset();
        render.reset();
        client.reset();
        if (coInit) CoUninitialize();
    }

    mutable std::mutex queue_mutex_;
    std::deque<float> pcm_queue_;
    double resamplePhase_ = 0.0;
    bool hasPrev_ = false;
    std::vector<float> prevSample_;

    std::mutex init_mutex_;
    std::condition_variable init_cv_;
    bool init_done_ = false;
    bool init_ok_ = false;

    std::mutex pump_wait_mutex_;
    std::condition_variable pump_cv_;
    std::thread pump_thread_;

    std::atomic<bool> active_{false};
    std::atomic<bool> stop_pump_{false};
    std::atomic<bool> playing_{false};
    std::atomic<bool> reset_pending_{false};
    std::atomic<bool> eos_{false};
    std::atomic<bool> muted_{false};
    std::atomic<float> volume_{1.0f};
    std::atomic<bool> audio_params_dirty_{false};
    std::atomic<int64_t> last_submit_qpc_us_{0};
    std::atomic<uint64_t> submitted_frames_{0};
    std::atomic<uint64_t> dropped_frames_{0};
    std::atomic<uint64_t> underruns_{0};

    int mixSampleRate_ = 48000;
    int mixChannels_ = 2;
    int sourceSampleRate_ = 48000;
};

struct D3D11DeviceLockContext {
    std::recursive_mutex mutex;
};

void D3D11LockCallback(void* ctx) {
    if (ctx) static_cast<D3D11DeviceLockContext*>(ctx)->mutex.lock();
}

void D3D11UnlockCallback(void* ctx) {
    if (ctx) static_cast<D3D11DeviceLockContext*>(ctx)->mutex.unlock();
}

} // namespace

struct lpb_video_player_handle {
    uint64_t adapter_luid = 0;
    bool headless = false;
    bool prefer_nt_handle = true;
    bool prefer_keyed_mutex = true;

    // Dynamically loaded D3D11 / DXGI modules (keeps PE import whitelist clean)
    HMODULE dxgi_mod = nullptr;
    HMODULE d3d11_mod = nullptr;

    // D3D11 Device & Shared Surface
    ComPtr<ID3D11Device> device;
    ComPtr<ID3D11DeviceContext> context;
    ComPtr<ID3D11VideoDevice> video_device;
    ComPtr<ID3D11VideoContext> video_context;
    ComPtr<ID3D11VideoContext1> video_context1;
    ComPtr<ID3D11VideoProcessorEnumerator> vp_enum;
    ComPtr<ID3D11VideoProcessor> vp;
    ComPtr<ID3D11VideoProcessorOutputView> vp_out_views[2];
    ComPtr<ID3D11Texture2D> vp_intermediate;
    ComPtr<ID3D11VideoProcessorOutputView> vp_intermediate_view;
    bool use_vp_intermediate = false;
    bool vp_supports_rotation = true;

    ComPtr<ID3D11Texture2D> yuv_input_tex;
    ComPtr<ID3D11Texture2D> yuv_staging_tex;
    int yuv_input_w = 0;
    int yuv_input_h = 0;
    DXGI_FORMAT yuv_input_fmt = DXGI_FORMAT_UNKNOWN;
    bool gpu_yuv_upload_disabled = false;

    // Double-buffered Ping-Pong shared textures (0 -> 0 KeyedMutex required by Avalonia ANGLE)
    ComPtr<ID3D11Texture2D> shared_textures[2];
    ComPtr<IDXGIKeyedMutex> keyed_mutexes[2];
    HANDLE shared_handles[2]{ nullptr, nullptr };
    std::mutex surface_info_mutex;
    int front_slot = 0;
    bool handle_is_nt = false;
    int tex_width = 0;
    int tex_height = 0;
    int vp_in_width = 0;
    int vp_in_height = 0;
    DXGI_FORMAT vp_in_format = DXGI_FORMAT_UNKNOWN;
    uint64_t surface_generation = 0;
    uint64_t frame_serial = 0;
    int64_t last_pts_us = 0;
    bool last_used_gpu_blit = false;

    // Bounded Deposit-On-Walk GPU GOP Ring Cache (<= 256 MB VRAM, native 1:1 up to 1920px, deterministic release)
    struct GopCachedFrame {
        int64_t pts_us = 0;
        int width = 0;
        int height = 0;
        size_t byte_size = 0;
        ComPtr<ID3D11Texture2D> tex;
        ComPtr<ID3D11VideoProcessorOutputView> out_view;
    };
    static constexpr size_t kMaxGopCacheBytes = 256U * 1024U * 1024U;
    static constexpr size_t kMaxGopCacheFrames = 36U;
    static constexpr int kMaxGopCacheLongEdge = 1920;

    ComPtr<ID3D11VideoProcessorEnumerator> cache_vp_enum;
    ComPtr<ID3D11VideoProcessor> cache_vp;
    int cache_vp_in_w = 0;
    int cache_vp_in_h = 0;
    DXGI_FORMAT cache_vp_in_fmt = DXGI_FORMAT_UNKNOWN;
    int cache_vp_out_w = 0;
    int cache_vp_out_h = 0;
    bool cache_vp_supports_rotation = true;

    SwsContext* cache_sws_ctx = nullptr;
    int cache_sws_src_w = 0;
    int cache_sws_src_h = 0;
    AVPixelFormat cache_sws_src_fmt = AV_PIX_FMT_NONE;
    int cache_sws_dst_w = 0;
    int cache_sws_dst_h = 0;
    std::vector<uint8_t> cache_staging_rgba;
    std::vector<uint8_t> cache_rotated_rgba;

    ComPtr<ID3D11VideoProcessorEnumerator> upscale_vp_enum;
    ComPtr<ID3D11VideoProcessor> upscale_vp;
    int upscale_vp_in_w = 0;
    int upscale_vp_in_h = 0;
    int upscale_vp_out_w = 0;
    int upscale_vp_out_h = 0;
    bool upscale_vp_failed = false;

    std::vector<GopCachedFrame> gop_cache_;
    size_t gop_cache_bytes_ = 0;

    D3D11DeviceLockContext d3d_lock;
    AVBufferRef* hw_device_ctx = nullptr;

    // FFmpeg media state (protected by media_mutex)
    std::mutex media_mutex;
    AVFormatContext* fmt_ctx = nullptr;
    AVCodecContext* vdec_ctx = nullptr;
    AVCodecContext* adec_ctx = nullptr;
    std::deque<AVPacket*> pending_video_packets_;
    bool demux_eof_ = false;
    int video_stream_idx = -1;
    int audio_stream_idx = -1;
    AVRational video_tb{1, 1000000};
    AVRational audio_tb{1, 1000000};
    int64_t video_base_pts = 0;
    int64_t audio_base_stream_pts = 0;
    int64_t avg_frame_step_us = 33333;
    std::vector<int64_t> keyframe_pts_us_;
    bool decoder_cursor_valid_ = false;
    int64_t decoder_cursor_pts_us_ = -1;
    int64_t last_presented_pts_us_ = -1;
    bool last_presented_from_downscaled_cache_ = false;
    int64_t duration_us = 0;
    std::atomic<int64_t> duration_us_atomic{0};
    int src_width = 0;
    int src_height = 0;
    int display_width = 0;
    int display_height = 0;
    int rotation_degrees = 0;
    uint32_t reflection = 0;
    bool used_hw_decode = false;
    bool is_hdr = false;
    AVColorTransferCharacteristic color_trc = AVCOL_TRC_UNSPECIFIED;
    std::string codec_name;
    std::string pixel_format;

    SwsContext* sws_ctx = nullptr;
    int sws_w = 0;
    int sws_h = 0;
    AVPixelFormat sws_fmt = AV_PIX_FMT_NONE;
    std::vector<uint8_t> staging_bgra;
    std::vector<uint8_t> rotated_bgra;

    WasapiAudioSink audio_sink;
    bool audio_clock_initialized = false;
    int64_t audio_base_pts_us = 0;

    // Playback state & worker thread
    std::mutex state_mutex;
    std::condition_variable state_cv;
    std::atomic<int32_t> state{LPB_VIDEO_PLAYER_STATE_CLOSED};
    std::atomic<int64_t> position_us{0};
    std::atomic<bool> stop_worker{false};
    std::atomic<bool> pause_audio_pending{false};
    std::atomic<bool> stop_audio_pending{false};
    std::atomic<bool> clock_reset_pending{false};
    std::atomic<bool> seek_restart_on_play{false};
    std::atomic<bool> sync_decoder_on_play{false};
    std::atomic<int64_t> prearmed_pts_us_{-1};
    bool last_blit_keyed_mutex_timeout_ = false;
    HANDLE pace_timer_ = nullptr;
    std::atomic<bool> scrub_pending{false};
    std::atomic<int64_t> scrub_target_us{0};
    std::atomic<bool> scrub_fast_hint{false};
    std::atomic<uint64_t> scrub_seq{0};
    std::atomic<bool> loop_enabled{true};
    std::atomic<int64_t> loop_start_us{-1};
    std::atomic<int64_t> loop_end_us{-1};
    std::atomic<bool> muted{false};
    std::atomic<float> volume{1.0f};
    std::thread worker_thread;

    std::mutex cb_mutex;
    lpb_video_player_frame_callback_v1 frame_cb = nullptr;
    void* frame_cb_ctx = nullptr;

    bool InitD3D11() noexcept {
        if (headless) return true;

        dxgi_mod = LoadLibraryExW(L"dxgi.dll", nullptr, LOAD_LIBRARY_SEARCH_SYSTEM32);
        d3d11_mod = LoadLibraryExW(L"d3d11.dll", nullptr, LOAD_LIBRARY_SEARCH_SYSTEM32);
        if (!d3d11_mod) return false;

        auto pCreateDevice = reinterpret_cast<PFN_D3D11CreateDevice>(
            GetProcAddress(d3d11_mod, "D3D11CreateDevice"));
        if (!pCreateDevice) return false;

        ComPtr<IDXGIAdapter1> chosenAdapter;
        if (dxgi_mod && adapter_luid != 0) {
            auto pCreateFactory = reinterpret_cast<PFN_CreateDXGIFactory1>(
                GetProcAddress(dxgi_mod, "CreateDXGIFactory1"));
            ComPtr<IDXGIFactory1> factory;
            if (pCreateFactory && SUCCEEDED(pCreateFactory(__uuidof(IDXGIFactory1), reinterpret_cast<void**>(factory.put())))) {
                for (UINT i = 0;; ++i) {
                    ComPtr<IDXGIAdapter1> cand;
                    if (factory->EnumAdapters1(i, cand.put()) == DXGI_ERROR_NOT_FOUND) break;
                    DXGI_ADAPTER_DESC1 desc{};
                    if (SUCCEEDED(cand->GetDesc1(&desc))) {
                        uint64_t luidVal = (static_cast<uint64_t>(static_cast<uint32_t>(desc.AdapterLuid.HighPart)) << 32U) |
                            static_cast<uint64_t>(desc.AdapterLuid.LowPart);
                        if (luidVal == adapter_luid) {
                            chosenAdapter = std::move(cand);
                            break;
                        }
                    }
                }
            }
        }

        static constexpr std::array<D3D_FEATURE_LEVEL, 4> kLevels = {
            D3D_FEATURE_LEVEL_11_1, D3D_FEATURE_LEVEL_11_0, D3D_FEATURE_LEVEL_10_1, D3D_FEATURE_LEVEL_10_0
        };
        UINT flags = D3D11_CREATE_DEVICE_BGRA_SUPPORT | D3D11_CREATE_DEVICE_VIDEO_SUPPORT;
        D3D_DRIVER_TYPE drvType = chosenAdapter ? D3D_DRIVER_TYPE_UNKNOWN : D3D_DRIVER_TYPE_HARDWARE;

        HRESULT hr = pCreateDevice(
            chosenAdapter.get(), drvType, nullptr, flags,
            kLevels.data(), static_cast<UINT>(kLevels.size()), D3D11_SDK_VERSION,
            device.put(), nullptr, context.put());
        if (FAILED(hr)) {
            hr = pCreateDevice(
                chosenAdapter.get(), drvType, nullptr, D3D11_CREATE_DEVICE_BGRA_SUPPORT,
                kLevels.data(), static_cast<UINT>(kLevels.size()), D3D11_SDK_VERSION,
                device.put(), nullptr, context.put());
        }
        if (FAILED(hr) || !device || !context) return false;

        ComPtr<ID3D10Multithread> mt;
        if (SUCCEEDED(device->QueryInterface(__uuidof(ID3D10Multithread), reinterpret_cast<void**>(mt.put())))) {
            mt->SetMultithreadProtected(TRUE);
        }

        device->QueryInterface(__uuidof(ID3D11VideoDevice), reinterpret_cast<void**>(video_device.put()));
        context->QueryInterface(__uuidof(ID3D11VideoContext), reinterpret_cast<void**>(video_context.put()));
        if (video_context) {
            video_context->QueryInterface(__uuidof(ID3D11VideoContext1), reinterpret_cast<void**>(video_context1.put()));
        }

        // Build AVD3D11VADeviceContext sharing our D3D11 device so D3D11VA textures stay on the exact same GPU device.
        if (video_device && video_context) {
            hw_device_ctx = av_hwdevice_ctx_alloc(AV_HWDEVICE_TYPE_D3D11VA);
            if (hw_device_ctx) {
                auto* hwDevCtx = reinterpret_cast<AVHWDeviceContext*>(hw_device_ctx->data);
                auto* d3d11Hw = reinterpret_cast<AVD3D11VADeviceContext*>(hwDevCtx->hwctx);
                device->AddRef();
                context->AddRef();
                video_device->AddRef();
                video_context->AddRef();
                d3d11Hw->device = device.get();
                d3d11Hw->device_context = context.get();
                d3d11Hw->video_device = video_device.get();
                d3d11Hw->video_context = video_context.get();
                d3d11Hw->lock = D3D11LockCallback;
                d3d11Hw->unlock = D3D11UnlockCallback;
                d3d11Hw->lock_ctx = &d3d_lock;
                if (av_hwdevice_ctx_init(hw_device_ctx) < 0) {
                    av_buffer_unref(&hw_device_ctx);
                }
            }
        }

        return true;
    }

    void ClearGopCacheLocked() noexcept {
        gop_cache_.clear();
        gop_cache_bytes_ = 0;
        cache_vp.reset();
        cache_vp_enum.reset();
        cache_vp_in_w = 0;
        cache_vp_in_h = 0;
        cache_vp_in_fmt = DXGI_FORMAT_UNKNOWN;
        cache_vp_out_w = 0;
        cache_vp_out_h = 0;
        cache_vp_supports_rotation = true;
        if (cache_sws_ctx) {
            sws_freeContext(cache_sws_ctx);
            cache_sws_ctx = nullptr;
        }
        cache_sws_src_w = cache_sws_src_h = 0;
        cache_sws_dst_w = cache_sws_dst_h = 0;
        cache_sws_src_fmt = AV_PIX_FMT_NONE;
        upscale_vp.reset();
        upscale_vp_enum.reset();
        upscale_vp_in_w = 0;
        upscale_vp_in_h = 0;
        upscale_vp_out_w = 0;
        upscale_vp_out_h = 0;
    }

    void ReleaseSurface() noexcept {
        bool wasNt = false;
        HANDLE oldHandles[2]{ nullptr, nullptr };
        {
            std::lock_guard<std::mutex> slock(surface_info_mutex);
            wasNt = handle_is_nt;
            oldHandles[0] = shared_handles[0];
            oldHandles[1] = shared_handles[1];
            shared_handles[0] = nullptr;
            shared_handles[1] = nullptr;
            front_slot = 0;
            handle_is_nt = false;
            tex_width = 0;
            tex_height = 0;
        }

        ClearGopCacheLocked();
        upscale_vp_failed = false;
        vp_out_views[0].reset();
        vp_out_views[1].reset();
        vp_intermediate_view.reset();
        vp_intermediate.reset();
        yuv_staging_tex.reset();
        yuv_input_tex.reset();
        yuv_input_w = 0;
        yuv_input_h = 0;
        yuv_input_fmt = DXGI_FORMAT_UNKNOWN;
        vp.reset();
        vp_enum.reset();
        use_vp_intermediate = false;
        vp_supports_rotation = true;
        keyed_mutexes[0].reset();
        keyed_mutexes[1].reset();
        shared_textures[0].reset();
        shared_textures[1].reset();
        if (wasNt) {
            if (oldHandles[0]) CloseHandle(oldHandles[0]);
            if (oldHandles[1]) CloseHandle(oldHandles[1]);
        }
        vp_in_width = 0;
        vp_in_height = 0;
        vp_in_format = DXGI_FORMAT_UNKNOWN;
    }

    bool EnsureSharedSurface(int width, int height) noexcept {
        if (headless) {
            std::lock_guard<std::mutex> slock(surface_info_mutex);
            if (tex_width != width || tex_height != height) {
                tex_width = width;
                tex_height = height;
                ++surface_generation;
            }
            return true;
        }
        if (!device || width <= 0 || height <= 0) return false;
        if (shared_textures[0] && shared_textures[1] && keyed_mutexes[0] && keyed_mutexes[1] &&
            tex_width == width && tex_height == height &&
            shared_handles[0] != nullptr && shared_handles[1] != nullptr) {
            return true;
        }

        ReleaseSurface();

        D3D11_TEXTURE2D_DESC desc{};
        desc.Width = static_cast<UINT>(width);
        desc.Height = static_cast<UINT>(height);
        desc.MipLevels = 1;
        desc.ArraySize = 1;
        desc.Format = DXGI_FORMAT_R8G8B8A8_UNORM;
        desc.SampleDesc.Count = 1;
        desc.Usage = D3D11_USAGE_DEFAULT;
        desc.BindFlags = D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_RENDER_TARGET;

        const bool tryNt = prefer_nt_handle;

        auto createOne = [&](bool nt, ComPtr<ID3D11Texture2D>& outTex, ComPtr<IDXGIKeyedMutex>& outKm, HANDLE& outHandle) -> bool {
            desc.MiscFlags = (nt ? D3D11_RESOURCE_MISC_SHARED_NTHANDLE : D3D11_RESOURCE_MISC_SHARED) |
                D3D11_RESOURCE_MISC_SHARED_KEYEDMUTEX;
            ComPtr<ID3D11Texture2D> tex;
            if (FAILED(device->CreateTexture2D(&desc, nullptr, tex.put())) || !tex)
                return false;

            ComPtr<IDXGIKeyedMutex> km;
            if (FAILED(tex->QueryInterface(__uuidof(IDXGIKeyedMutex), reinterpret_cast<void**>(km.put()))) || !km)
                return false;

            HANDLE h = nullptr;
            if (nt) {
                ComPtr<IDXGIResource1> res1;
                if (FAILED(tex->QueryInterface(__uuidof(IDXGIResource1), reinterpret_cast<void**>(res1.put()))) || !res1)
                    return false;
                if (FAILED(res1->CreateSharedHandle(nullptr, DXGI_SHARED_RESOURCE_READ | DXGI_SHARED_RESOURCE_WRITE, nullptr, &h)) || !h)
                    return false;
            } else {
                ComPtr<IDXGIResource> res;
                if (FAILED(tex->QueryInterface(__uuidof(IDXGIResource), reinterpret_cast<void**>(res.put()))) || !res)
                    return false;
                if (FAILED(res->GetSharedHandle(&h)) || !h)
                    return false;
            }
            outTex = std::move(tex);
            outKm = std::move(km);
            outHandle = h;
            return true;
        };

        auto tryCreatePair = [&](bool nt) -> bool {
            ComPtr<ID3D11Texture2D> tex0, tex1;
            ComPtr<IDXGIKeyedMutex> km0, km1;
            HANDLE h0 = nullptr, h1 = nullptr;
            if (!createOne(nt, tex0, km0, h0)) {
                return false;
            }
            if (!createOne(nt, tex1, km1, h1)) {
                if (nt && h0) CloseHandle(h0);
                return false;
            }
            shared_textures[0] = std::move(tex0);
            shared_textures[1] = std::move(tex1);
            keyed_mutexes[0] = std::move(km0);
            keyed_mutexes[1] = std::move(km1);
            {
                std::lock_guard<std::mutex> slock(surface_info_mutex);
                shared_handles[0] = h0;
                shared_handles[1] = h1;
                front_slot = 0;
                handle_is_nt = nt;
                tex_width = width;
                tex_height = height;
                ++surface_generation;
            }
            return true;
        };

        if (tryNt && tryCreatePair(true)) return true;
        return tryCreatePair(false);
    }

    bool EnsureVpIntermediateLocked() noexcept {
        if (vp_intermediate && vp_intermediate_view) return true;
        if (!device || !video_device || !vp_enum || tex_width <= 0 || tex_height <= 0) return false;

        D3D11_TEXTURE2D_DESC desc{};
        desc.Width = static_cast<UINT>(tex_width);
        desc.Height = static_cast<UINT>(tex_height);
        desc.MipLevels = 1;
        desc.ArraySize = 1;
        desc.Format = DXGI_FORMAT_R8G8B8A8_UNORM;
        desc.SampleDesc.Count = 1;
        desc.Usage = D3D11_USAGE_DEFAULT;
        desc.BindFlags = D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE;
        desc.MiscFlags = 0;

        if (FAILED(device->CreateTexture2D(&desc, nullptr, vp_intermediate.put())) || !vp_intermediate) {
            vp_intermediate.reset();
            return false;
        }

        D3D11_VIDEO_PROCESSOR_OUTPUT_VIEW_DESC outViewDesc{};
        outViewDesc.ViewDimension = D3D11_VPOV_DIMENSION_TEXTURE2D;
        if (FAILED(video_device->CreateVideoProcessorOutputView(
                vp_intermediate.get(), vp_enum.get(), &outViewDesc, vp_intermediate_view.put())) || !vp_intermediate_view) {
            vp_intermediate_view.reset();
            vp_intermediate.reset();
            return false;
        }
        return true;
    }

    bool BlitToOutputViewWithProcessorLocked(
        ID3D11Texture2D* srcTex,
        UINT subresource,
        int srcW,
        int srcH,
        int dstW,
        int dstH,
        AVColorSpace colorspace,
        AVColorRange colorRange,
        int rotDeg,
        bool srcIsRgbaSrgb,
        ID3D11VideoProcessor* processor,
        ID3D11VideoProcessorEnumerator* enumerator,
        ID3D11VideoProcessorOutputView* outView) noexcept {
        if (!device || !context || !video_device || !video_context || !srcTex || !processor || !enumerator || !outView)
            return false;

        D3D11_VIDEO_PROCESSOR_INPUT_VIEW_DESC inViewDesc{};
        inViewDesc.FourCC = 0;
        inViewDesc.ViewDimension = D3D11_VPIV_DIMENSION_TEXTURE2D;
        inViewDesc.Texture2D.MipSlice = 0;
        inViewDesc.Texture2D.ArraySlice = subresource;

        ComPtr<ID3D11VideoProcessorInputView> inView;
        if (FAILED(video_device->CreateVideoProcessorInputView(srcTex, enumerator, &inViewDesc, inView.put())) || !inView)
            return false;

        std::lock_guard<std::recursive_mutex> devLock(d3d_lock.mutex);

        RECT srcRect{0, 0, srcW, srcH};
        RECT dstRect{0, 0, dstW, dstH};
        video_context->VideoProcessorSetStreamSourceRect(processor, 0, TRUE, &srcRect);
        video_context->VideoProcessorSetStreamDestRect(processor, 0, TRUE, &dstRect);
        video_context->VideoProcessorSetOutputTargetRect(processor, TRUE, &dstRect);

        D3D11_VIDEO_PROCESSOR_ROTATION vpRot = D3D11_VIDEO_PROCESSOR_ROTATION_IDENTITY;
        if (rotDeg == 90) vpRot = D3D11_VIDEO_PROCESSOR_ROTATION_90;
        else if (rotDeg == 180) vpRot = D3D11_VIDEO_PROCESSOR_ROTATION_180;
        else if (rotDeg == 270) vpRot = D3D11_VIDEO_PROCESSOR_ROTATION_270;
        video_context->VideoProcessorSetStreamRotation(processor, 0, vpRot != D3D11_VIDEO_PROCESSOR_ROTATION_IDENTITY, vpRot);

        if (video_context1) {
            DXGI_COLOR_SPACE_TYPE inCs = DXGI_COLOR_SPACE_RGB_FULL_G22_NONE_P709;
            if (!srcIsRgbaSrgb) {
                const bool isFullRange = (colorRange == AVCOL_RANGE_JPEG);
                const bool isBt601 = (colorspace == AVCOL_SPC_BT470BG || colorspace == AVCOL_SPC_SMPTE170M);
                inCs = isFullRange
                    ? (isBt601 ? DXGI_COLOR_SPACE_YCBCR_FULL_G22_LEFT_P601 : DXGI_COLOR_SPACE_YCBCR_FULL_G22_LEFT_P709)
                    : (isBt601 ? DXGI_COLOR_SPACE_YCBCR_STUDIO_G22_LEFT_P601 : DXGI_COLOR_SPACE_YCBCR_STUDIO_G22_LEFT_P709);
                if (color_trc == AVCOL_TRC_ARIB_STD_B67) {
                    inCs = DXGI_COLOR_SPACE_YCBCR_STUDIO_GHLG_TOPLEFT_P2020;
                } else if (color_trc == AVCOL_TRC_SMPTE2084) {
                    inCs = DXGI_COLOR_SPACE_YCBCR_STUDIO_G2084_LEFT_P2020;
                }
            }
            video_context1->VideoProcessorSetStreamColorSpace1(processor, 0, inCs);
            video_context1->VideoProcessorSetOutputColorSpace1(processor, DXGI_COLOR_SPACE_RGB_FULL_G22_NONE_P709);
        }

        D3D11_VIDEO_PROCESSOR_STREAM stream{};
        stream.Enable = TRUE;
        stream.pInputSurface = inView.get();

        return SUCCEEDED(video_context->VideoProcessorBlt(processor, outView, 0, 1, &stream));
    }

    bool EnsureMainVideoProcessorLocked(const D3D11_TEXTURE2D_DESC& srcDesc) noexcept {
        if (!vp || !vp_enum ||
            vp_in_width != static_cast<int>(srcDesc.Width) ||
            vp_in_height != static_cast<int>(srcDesc.Height) ||
            vp_in_format != srcDesc.Format) {
            vp_out_views[0].reset();
            vp_out_views[1].reset();
            vp_intermediate_view.reset();
            vp.reset();
            vp_enum.reset();

            D3D11_VIDEO_PROCESSOR_CONTENT_DESC contentDesc{};
            contentDesc.InputFrameFormat = D3D11_VIDEO_FRAME_FORMAT_PROGRESSIVE;
            contentDesc.InputFrameRate = {30, 1};
            contentDesc.InputWidth = srcDesc.Width;
            contentDesc.InputHeight = srcDesc.Height;
            contentDesc.OutputFrameRate = {30, 1};
            contentDesc.OutputWidth = static_cast<UINT>(tex_width);
            contentDesc.OutputHeight = static_cast<UINT>(tex_height);
            contentDesc.Usage = D3D11_VIDEO_USAGE_PLAYBACK_NORMAL;

            if (FAILED(video_device->CreateVideoProcessorEnumerator(&contentDesc, vp_enum.put())) || !vp_enum)
                return false;
            if (FAILED(video_device->CreateVideoProcessor(vp_enum.get(), 0, vp.put())) || !vp)
                return false;

            D3D11_VIDEO_PROCESSOR_CAPS vpCaps{};
            if (SUCCEEDED(vp_enum->GetVideoProcessorCaps(&vpCaps))) {
                vp_supports_rotation = (vpCaps.FeatureCaps & D3D11_VIDEO_PROCESSOR_FEATURE_CAPS_ROTATION) != 0;
            } else {
                vp_supports_rotation = false;
            }

            vp_in_width = static_cast<int>(srcDesc.Width);
            vp_in_height = static_cast<int>(srcDesc.Height);
            vp_in_format = srcDesc.Format;
        }
        if (reflection != 0 || (rotation_degrees != 0 && !vp_supports_rotation))
            return false;
        return EnsureVpIntermediateLocked();
    }

    bool BlitD3D11TextureLocked(
        ID3D11Texture2D* srcTex,
        UINT subresource,
        int srcW,
        int srcH,
        AVColorSpace colorspace,
        AVColorRange colorRange,
        int slot) noexcept {
        if (headless || !device || !context || !video_device || !video_context || !srcTex ||
            !shared_textures[slot] || !keyed_mutexes[slot])
            return false;

        D3D11_TEXTURE2D_DESC srcDesc{};
        srcTex->GetDesc(&srcDesc);
        if (!EnsureMainVideoProcessorLocked(srcDesc))
            return false;

        if (!BlitToOutputViewWithProcessorLocked(
                srcTex, subresource, srcW, srcH, tex_width, tex_height,
                colorspace, colorRange, rotation_degrees, false,
                vp.get(), vp_enum.get(), vp_intermediate_view.get()) || !vp_intermediate) {
            return false;
        }

        last_blit_keyed_mutex_timeout_ = false;
        std::lock_guard<std::recursive_mutex> devLock(d3d_lock.mutex);
        if (keyed_mutexes[slot]->AcquireSync(0ULL, 50) != S_OK) {
            last_blit_keyed_mutex_timeout_ = true;
            return false;
        }
        context->CopyResource(shared_textures[slot].get(), vp_intermediate.get());
        keyed_mutexes[slot]->ReleaseSync(0ULL);
        return true;
    }

    bool TryBlitD3D11VideoFrame(AVFrame* frame, int slot) noexcept {
        if (frame->format != AV_PIX_FMT_D3D11)
            return false;

        auto* srcTex = reinterpret_cast<ID3D11Texture2D*>(frame->data[0]);
        const UINT subresource = static_cast<UINT>(reinterpret_cast<intptr_t>(frame->data[1]));
        const auto cr = (frame->format == AV_PIX_FMT_YUVJ420P) ? AVCOL_RANGE_JPEG : frame->color_range;
        return BlitD3D11TextureLocked(srcTex, subresource, frame->width, frame->height, frame->colorspace, cr, slot);
    }

    bool EnsureUploadedYuvTextureLocked(AVFrame* frame, AVColorRange& outEffRange) noexcept {
        if (headless || gpu_yuv_upload_disabled || !device || !context || !video_device || !video_context)
            return false;

        const auto fmt = static_cast<AVPixelFormat>(frame->format);
        const int w = frame->width;
        const int h = frame->height;
        if (w <= 0 || h <= 0) return false;

        const bool is8BitPlanar = (fmt == AV_PIX_FMT_YUV420P || fmt == AV_PIX_FMT_YUVJ420P || fmt == AV_PIX_FMT_NV12);
        const bool is10BitPlanar = (fmt == AV_PIX_FMT_YUV420P10LE || fmt == AV_PIX_FMT_P010LE);
        if (!is8BitPlanar && !is10BitPlanar)
            return false;

        const DXGI_FORMAT dxgiFmt = is10BitPlanar ? DXGI_FORMAT_P010 : DXGI_FORMAT_NV12;
        const int alignedW = (w + 1) & ~1;
        const int alignedH = (h + 1) & ~1;

        if (!yuv_input_tex || !yuv_staging_tex || yuv_input_w != alignedW || yuv_input_h != alignedH || yuv_input_fmt != dxgiFmt) {
            yuv_staging_tex.reset();
            yuv_input_tex.reset();

            D3D11_TEXTURE2D_DESC inputDesc{};
            inputDesc.Width = static_cast<UINT>(alignedW);
            inputDesc.Height = static_cast<UINT>(alignedH);
            inputDesc.MipLevels = 1;
            inputDesc.ArraySize = 1;
            inputDesc.Format = dxgiFmt;
            inputDesc.SampleDesc.Count = 1;
            inputDesc.Usage = D3D11_USAGE_DEFAULT;
            inputDesc.BindFlags = D3D11_BIND_DECODER;
            inputDesc.CPUAccessFlags = 0;

            D3D11_TEXTURE2D_DESC stagingDesc = inputDesc;
            stagingDesc.Usage = D3D11_USAGE_STAGING;
            stagingDesc.BindFlags = 0;
            stagingDesc.CPUAccessFlags = D3D11_CPU_ACCESS_WRITE;

            HRESULT inHr = device->CreateTexture2D(&inputDesc, nullptr, yuv_input_tex.put());
            if (FAILED(inHr) || !yuv_input_tex) {
                inputDesc.BindFlags = D3D11_BIND_SHADER_RESOURCE;
                inHr = device->CreateTexture2D(&inputDesc, nullptr, yuv_input_tex.put());
            }
            if (FAILED(inHr) || !yuv_input_tex) {
                inputDesc.BindFlags = 0;
                inHr = device->CreateTexture2D(&inputDesc, nullptr, yuv_input_tex.put());
            }

            if (FAILED(inHr) || !yuv_input_tex ||
                FAILED(device->CreateTexture2D(&stagingDesc, nullptr, yuv_staging_tex.put())) || !yuv_staging_tex) {
                yuv_staging_tex.reset();
                yuv_input_tex.reset();
                gpu_yuv_upload_disabled = true;
                return false;
            }
            yuv_input_w = alignedW;
            yuv_input_h = alignedH;
            yuv_input_fmt = dxgiFmt;
        }

        const int halfW = w / 2;
        const int halfH = h / 2;
        {
            std::lock_guard<std::recursive_mutex> devLock(d3d_lock.mutex);
            D3D11_MAPPED_SUBRESOURCE mapped{};
            if (FAILED(context->Map(yuv_staging_tex.get(), 0, D3D11_MAP_WRITE, 0, &mapped)) || !mapped.pData) {
                yuv_staging_tex.reset();
                yuv_input_tex.reset();
                gpu_yuv_upload_disabled = true;
                return false;
            }

            auto* dstBase = static_cast<uint8_t*>(mapped.pData);
            const size_t pitch = static_cast<size_t>(mapped.RowPitch);
            uint8_t* dstUvBase = dstBase + static_cast<size_t>(alignedH) * pitch;

            if (is8BitPlanar) {
                for (int y = 0; y < h; ++y) {
                    std::memcpy(dstBase + static_cast<size_t>(y) * pitch,
                        frame->data[0] + static_cast<size_t>(y) * frame->linesize[0], static_cast<size_t>(w));
                }
                if (fmt == AV_PIX_FMT_NV12) {
                    const int copyUvBytes = std::min(alignedW, frame->linesize[1]);
                    for (int y = 0; y < halfH; ++y) {
                        std::memcpy(dstUvBase + static_cast<size_t>(y) * pitch,
                            frame->data[1] + static_cast<size_t>(y) * frame->linesize[1], static_cast<size_t>(copyUvBytes));
                    }
                } else {
                    for (int y = 0; y < halfH; ++y) {
                        const uint8_t* uRow = frame->data[1] + static_cast<size_t>(y) * frame->linesize[1];
                        const uint8_t* vRow = frame->data[2] + static_cast<size_t>(y) * frame->linesize[2];
                        uint8_t* dRow = dstUvBase + static_cast<size_t>(y) * pitch;
                        for (int x = 0; x < halfW; ++x) {
                            dRow[x * 2] = uRow[x];
                            dRow[x * 2 + 1] = vRow[x];
                        }
                    }
                }
            } else {
                for (int y = 0; y < h; ++y) {
                    const auto* sRow = reinterpret_cast<const uint16_t*>(frame->data[0] + static_cast<size_t>(y) * frame->linesize[0]);
                    auto* dRow = reinterpret_cast<uint16_t*>(dstBase + static_cast<size_t>(y) * pitch);
                    if (fmt == AV_PIX_FMT_P010LE) {
                        std::memcpy(dRow, sRow, static_cast<size_t>(w) * 2U);
                    } else {
                        for (int x = 0; x < w; ++x) {
                            dRow[x] = static_cast<uint16_t>(sRow[x] << 6U);
                        }
                    }
                }

                if (fmt == AV_PIX_FMT_P010LE) {
                    for (int y = 0; y < halfH; ++y) {
                        std::memcpy(dstUvBase + static_cast<size_t>(y) * pitch,
                            frame->data[1] + static_cast<size_t>(y) * frame->linesize[1], static_cast<size_t>(halfW) * 4U);
                    }
                } else {
                    for (int y = 0; y < halfH; ++y) {
                        const auto* uRow = reinterpret_cast<const uint16_t*>(frame->data[1] + static_cast<size_t>(y) * frame->linesize[1]);
                        const auto* vRow = reinterpret_cast<const uint16_t*>(frame->data[2] + static_cast<size_t>(y) * frame->linesize[2]);
                        auto* dRow = reinterpret_cast<uint16_t*>(dstUvBase + static_cast<size_t>(y) * pitch);
                        for (int x = 0; x < halfW; ++x) {
                            dRow[x * 2] = static_cast<uint16_t>(uRow[x] << 6U);
                            dRow[x * 2 + 1] = static_cast<uint16_t>(vRow[x] << 6U);
                        }
                    }
                }
            }

            context->Unmap(yuv_staging_tex.get(), 0);
            context->CopyResource(yuv_input_tex.get(), yuv_staging_tex.get());
        }

        outEffRange = (fmt == AV_PIX_FMT_YUVJ420P) ? AVCOL_RANGE_JPEG : frame->color_range;
        return true;
    }

    bool TryUploadAndBlitYuvFrame(AVFrame* frame, int slot) noexcept {
        AVColorRange effRange = AVCOL_RANGE_UNSPECIFIED;
        if (!EnsureUploadedYuvTextureLocked(frame, effRange))
            return false;

        if (BlitD3D11TextureLocked(yuv_input_tex.get(), 0, frame->width, frame->height, frame->colorspace, effRange, slot)) {
            return true;
        }

        // Do not permanently disable GPU YUV upload on a transient KeyedMutex contention timeout.
        if (!last_blit_keyed_mutex_timeout_) {
            gpu_yuv_upload_disabled = true;
            yuv_staging_tex.reset();
            yuv_input_tex.reset();
        }
        return false;
    }

    static void ConfigureSwsColorspace(SwsContext* ctx, const AVFrame* frame) noexcept {
        if (!ctx || !frame) return;
        int csFlag = SWS_CS_ITU709;
        if (frame->colorspace == AVCOL_SPC_BT470BG || frame->colorspace == AVCOL_SPC_SMPTE170M)
            csFlag = SWS_CS_ITU601;
        else if (frame->colorspace == AVCOL_SPC_BT2020_NCL || frame->colorspace == AVCOL_SPC_BT2020_CL)
            csFlag = SWS_CS_BT2020;
        const auto fmt = static_cast<AVPixelFormat>(frame->format);
        const bool isYuvj = (fmt == AV_PIX_FMT_YUVJ420P || fmt == AV_PIX_FMT_YUVJ422P || fmt == AV_PIX_FMT_YUVJ444P);
        const int fullRange = (isYuvj || frame->color_range == AVCOL_RANGE_JPEG) ? 1 : 0;
        const int* coeffs = sws_getCoefficients(csFlag);
        sws_setColorspaceDetails(ctx, coeffs, fullRange, coeffs, 1, 0, 1 << 16, 1 << 16);
    }

    bool UploadSoftwareFrame(AVFrame* decoded, int slot) noexcept {
        AVFrame* swFrame = decoded;
        AVFrame* transferred = nullptr;
        if (decoded->format == AV_PIX_FMT_D3D11) {
            transferred = av_frame_alloc();
            if (!transferred) return false;
            if (av_hwframe_transfer_data(transferred, decoded, 0) < 0) {
                av_frame_free(&transferred);
                return false;
            }
            av_frame_copy_props(transferred, decoded);
            swFrame = transferred;
        }

        const int w = swFrame->width;
        const int h = swFrame->height;
        const auto fmt = static_cast<AVPixelFormat>(swFrame->format);
        if (w <= 0 || h <= 0 || fmt == AV_PIX_FMT_NONE || tex_width <= 0 || tex_height <= 0) {
            if (transferred) av_frame_free(&transferred);
            return false;
        }

        const bool swapped = (rotation_degrees == 90 || rotation_degrees == 270);
        const int preRotW = swapped ? tex_height : tex_width;
        const int preRotH = swapped ? tex_width : tex_height;

        if (!headless) {
            if (!sws_ctx || sws_w != w || sws_h != h || sws_fmt != fmt) {
                if (sws_ctx) sws_freeContext(sws_ctx);
                sws_ctx = sws_getContext(w, h, fmt, preRotW, preRotH, AV_PIX_FMT_RGBA, SWS_BILINEAR, nullptr, nullptr, nullptr);
                sws_w = w;
                sws_h = h;
                sws_fmt = fmt;
                ConfigureSwsColorspace(sws_ctx, swFrame);
            }
            if (!sws_ctx) {
                if (transferred) av_frame_free(&transferred);
                return false;
            }

            const int srcStride = preRotW * 4;
            staging_bgra.resize(static_cast<size_t>(srcStride) * static_cast<size_t>(preRotH));
            uint8_t* dstData[4] = { staging_bgra.data(), nullptr, nullptr, nullptr };
            int dstLines[4] = { srcStride, 0, 0, 0 };
            sws_scale(sws_ctx, swFrame->data, swFrame->linesize, 0, h, dstData, dstLines);

            ApplySimpleHdrToneMapToBgra(staging_bgra.data(), srcStride, preRotW, preRotH, color_trc);

            const int outStride = tex_width * 4;
            const uint8_t* uploadPtr = staging_bgra.data();
            if (rotation_degrees != 0 || reflection != 0) {
                rotated_bgra.resize(static_cast<size_t>(outStride) * static_cast<size_t>(tex_height));
                RotateBgraBuffer(staging_bgra.data(), srcStride, preRotW, preRotH, rotated_bgra.data(), outStride, rotation_degrees, reflection);
                uploadPtr = rotated_bgra.data();
            }

            if (shared_textures[slot] && keyed_mutexes[slot] && context) {
                std::lock_guard<std::recursive_mutex> devLock(d3d_lock.mutex);
                if (keyed_mutexes[slot]->AcquireSync(0ULL, 50) == S_OK) {
                    context->UpdateSubresource(shared_textures[slot].get(), 0, nullptr, uploadPtr, static_cast<UINT>(outStride), 0);
                    keyed_mutexes[slot]->ReleaseSync(0ULL);
                } else {
                    if (transferred) av_frame_free(&transferred);
                    return false;
                }
            }
        }

        if (transferred) av_frame_free(&transferred);
        return true;
    }

    struct PendingFrameNotify {
        bool valid = false;
        lpb_video_player_frame_callback_v1 cb = nullptr;
        void* cbCtx = nullptr;
        uint64_t gen = 0;
        uint64_t serial = 0;
        int64_t ptsUs = 0;
        int w = 0;
        int h = 0;
    };

    void InvokeFrameNotify(const PendingFrameNotify& n) noexcept {
        if (n.valid && n.cb) {
            n.cb(n.cbCtx, n.gen, n.serial, n.ptsUs, n.w, n.h);
        }
    }

    void CommitAndNotifyPresentedFrame(
        int targetSlot,
        int64_t ptsUs,
        bool gpuBlit,
        bool fromDownscaledCache,
        PendingFrameNotify* deferredNotify = nullptr) noexcept {
        uint64_t gen = 0;
        uint64_t serial = 0;
        int w = 0;
        int h = 0;
        const int64_t clampedPts = std::max<int64_t>(0, ptsUs);
        {
            std::lock_guard<std::mutex> slock(surface_info_mutex);
            front_slot = targetSlot;
            ++frame_serial;
            last_pts_us = clampedPts;
            last_used_gpu_blit = gpuBlit;
            gen = surface_generation;
            serial = frame_serial;
            w = tex_width;
            h = tex_height;
        }
        last_presented_pts_us_ = clampedPts;
        last_presented_from_downscaled_cache_ = fromDownscaledCache;
        position_us.store(clampedPts);

        lpb_video_player_frame_callback_v1 cb = nullptr;
        void* cbCtx = nullptr;
        {
            std::lock_guard<std::mutex> lock(cb_mutex);
            cb = frame_cb;
            cbCtx = frame_cb_ctx;
        }
        if (deferredNotify) {
            deferredNotify->valid = (cb != nullptr);
            deferredNotify->cb = cb;
            deferredNotify->cbCtx = cbCtx;
            deferredNotify->gen = gen;
            deferredNotify->serial = serial;
            deferredNotify->ptsUs = clampedPts;
            deferredNotify->w = w;
            deferredNotify->h = h;
        } else if (cb) {
            cb(cbCtx, gen, serial, clampedPts, w, h);
        }
    }

    bool PresentVideoFrame(AVFrame* frame, int64_t ptsUs, PendingFrameNotify* deferredNotify = nullptr) noexcept {
        if (!frame) return false;
        if (!EnsureSharedSurface(display_width, display_height)) return false;

        int targetSlot = 0;
        {
            std::lock_guard<std::mutex> slock(surface_info_mutex);
            targetSlot = (front_slot == 0) ? 1 : 0;
        }

        last_blit_keyed_mutex_timeout_ = false;
        bool gpuBlit = false;
        bool presented = false;
        if (!headless && frame->format == AV_PIX_FMT_D3D11) {
            presented = TryBlitD3D11VideoFrame(frame, targetSlot);
            gpuBlit = presented;
        }
        if (!presented && !headless && !last_blit_keyed_mutex_timeout_) {
            presented = TryUploadAndBlitYuvFrame(frame, targetSlot);
            gpuBlit = presented;
        }
        if (!presented && !last_blit_keyed_mutex_timeout_) {
            presented = UploadSoftwareFrame(frame, targetSlot);
        }
        if (!presented) return false;

        // Populate GOP cache BEFORE waking Avalonia's compositor on targetSlot (and prefer vp_intermediate
        // so zero extra KeyedMutex acquisition contends with the compositor).
        DepositPresentedSlotOrFrameLocked(targetSlot, frame, ptsUs, ptsUs, gpuBlit);
        CommitAndNotifyPresentedFrame(targetSlot, ptsUs, gpuBlit, false, deferredNotify);
        return true;
    }

    void ComputeGopCacheDimensions(int& outW, int& outH) const noexcept {
        if (upscale_vp_failed || std::max(display_width, display_height) <= kMaxGopCacheLongEdge) {
            outW = display_width;
            outH = display_height;
            return;
        }
        const int longEdge = std::max(display_width, display_height);
        const double scale = static_cast<double>(kMaxGopCacheLongEdge) / static_cast<double>(longEdge);
        outW = std::max(2, (static_cast<int>(std::round(display_width * scale)) + 1) & ~1);
        outH = std::max(2, (static_cast<int>(std::round(display_height * scale)) + 1) & ~1);
    }

    void EvictGopCacheForInsertionLocked(size_t incomingBytes, int wantW, int wantH, int64_t anchorTargetUs, GopCachedFrame& outRecycled) noexcept {
        while (!gop_cache_.empty() &&
               (gop_cache_.size() >= kMaxGopCacheFrames || gop_cache_bytes_ + incomingBytes > kMaxGopCacheBytes)) {
            size_t victimIdx = 0;
            int64_t maxDist = -1;
            for (size_t i = 0; i < gop_cache_.size(); ++i) {
                const int64_t d = std::abs(gop_cache_[i].pts_us - anchorTargetUs);
                if (d > maxDist) {
                    maxDist = d;
                    victimIdx = i;
                }
            }
            if (gop_cache_bytes_ >= gop_cache_[victimIdx].byte_size)
                gop_cache_bytes_ -= gop_cache_[victimIdx].byte_size;
            else
                gop_cache_bytes_ = 0;

            if (!outRecycled.tex &&
                gop_cache_[victimIdx].width == wantW &&
                gop_cache_[victimIdx].height == wantH &&
                gop_cache_[victimIdx].tex) {
                outRecycled = std::move(gop_cache_[victimIdx]);
            }
            gop_cache_.erase(gop_cache_.begin() + static_cast<std::ptrdiff_t>(victimIdx));
        }
    }

    bool EnsureGopEntryTextureLocked(GopCachedFrame& entry, int cacheW, int cacheH) noexcept {
        if (entry.tex && entry.width == cacheW && entry.height == cacheH)
            return true;

        entry.out_view.reset();
        entry.tex.reset();

        D3D11_TEXTURE2D_DESC desc{};
        desc.Width = static_cast<UINT>(cacheW);
        desc.Height = static_cast<UINT>(cacheH);
        desc.MipLevels = 1;
        desc.ArraySize = 1;
        desc.Format = DXGI_FORMAT_R8G8B8A8_UNORM;
        desc.SampleDesc.Count = 1;
        desc.Usage = D3D11_USAGE_DEFAULT;
        desc.BindFlags = D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE;

        return SUCCEEDED(device->CreateTexture2D(&desc, nullptr, entry.tex.put())) && static_cast<bool>(entry.tex);
    }

    bool UploadSoftwareFrameToGopTexLocked(AVFrame* decoded, int cacheW, int cacheH, ID3D11Texture2D* dstTex) noexcept {
        if (!decoded || !dstTex || !context)
            return false;

        AVFrame* swFrame = decoded;
        AVFrame* transferred = nullptr;
        if (decoded->format == AV_PIX_FMT_D3D11) {
            transferred = av_frame_alloc();
            if (!transferred) return false;
            if (av_hwframe_transfer_data(transferred, decoded, 0) < 0) {
                av_frame_free(&transferred);
                return false;
            }
            av_frame_copy_props(transferred, decoded);
            swFrame = transferred;
        }

        const int srcW = swFrame->width;
        const int srcH = swFrame->height;
        const auto fmt = static_cast<AVPixelFormat>(swFrame->format);
        if (srcW <= 0 || srcH <= 0 || fmt == AV_PIX_FMT_NONE) {
            if (transferred) av_frame_free(&transferred);
            return false;
        }

        const bool swapped = (rotation_degrees == 90 || rotation_degrees == 270);
        const int preRotW = swapped ? cacheH : cacheW;
        const int preRotH = swapped ? cacheW : cacheH;

        if (!cache_sws_ctx ||
            cache_sws_src_w != srcW || cache_sws_src_h != srcH || cache_sws_src_fmt != fmt ||
            cache_sws_dst_w != preRotW || cache_sws_dst_h != preRotH) {
            if (cache_sws_ctx) sws_freeContext(cache_sws_ctx);
            cache_sws_ctx = sws_getContext(
                srcW, srcH, fmt, preRotW, preRotH, AV_PIX_FMT_RGBA, SWS_BILINEAR, nullptr, nullptr, nullptr);
            cache_sws_src_w = srcW;
            cache_sws_src_h = srcH;
            cache_sws_src_fmt = fmt;
            cache_sws_dst_w = preRotW;
            cache_sws_dst_h = preRotH;
            ConfigureSwsColorspace(cache_sws_ctx, swFrame);
        }
        if (!cache_sws_ctx) {
            if (transferred) av_frame_free(&transferred);
            return false;
        }

        const int preStride = preRotW * 4;
        cache_staging_rgba.resize(static_cast<size_t>(preStride) * static_cast<size_t>(preRotH));
        uint8_t* dstData[4] = { cache_staging_rgba.data(), nullptr, nullptr, nullptr };
        int dstLines[4] = { preStride, 0, 0, 0 };
        sws_scale(cache_sws_ctx, swFrame->data, swFrame->linesize, 0, srcH, dstData, dstLines);

        ApplySimpleHdrToneMapToBgra(cache_staging_rgba.data(), preStride, preRotW, preRotH, color_trc);

        const int outStride = cacheW * 4;
        const uint8_t* uploadPtr = cache_staging_rgba.data();
        if (rotation_degrees != 0 || reflection != 0) {
            cache_rotated_rgba.resize(static_cast<size_t>(outStride) * static_cast<size_t>(cacheH));
            RotateBgraBuffer(cache_staging_rgba.data(), preStride, preRotW, preRotH, cache_rotated_rgba.data(), outStride, rotation_degrees, reflection);
            uploadPtr = cache_rotated_rgba.data();
        }

        {
            std::lock_guard<std::recursive_mutex> devLock(d3d_lock.mutex);
            context->UpdateSubresource(dstTex, 0, nullptr, uploadPtr, static_cast<UINT>(outStride), 0);
        }

        if (transferred) av_frame_free(&transferred);
        return true;
    }

    void DepositPresentedSlotOrFrameLocked(int presentedSlot, AVFrame* frame, int64_t ptsUs, int64_t anchorTargetUs, bool copyFromVpIntermediate = false) noexcept {
        if (display_width <= 0 || display_height <= 0) return;
        const int64_t clampedPts = std::max<int64_t>(0, ptsUs);

        for (const auto& existing : gop_cache_) {
            if (std::abs(existing.pts_us - clampedPts) <= 2000LL)
                return;
        }

        if (!headless && device && context &&
            presentedSlot >= 0 && presentedSlot < 2 &&
            shared_textures[presentedSlot] && keyed_mutexes[presentedSlot]) {
            int cacheW = 0;
            int cacheH = 0;
            ComputeGopCacheDimensions(cacheW, cacheH);
            const size_t frameBytes = static_cast<size_t>(cacheW) * static_cast<size_t>(cacheH) * 4U;
            if (cacheW == tex_width && cacheH == tex_height && frameBytes > 0U && frameBytes <= (kMaxGopCacheBytes / 2U)) {
                GopCachedFrame entry{};
                EvictGopCacheForInsertionLocked(frameBytes, cacheW, cacheH, anchorTargetUs, entry);
                if (EnsureGopEntryTextureLocked(entry, cacheW, cacheH)) {
                    bool copied = false;
                    {
                        std::lock_guard<std::recursive_mutex> devLock(d3d_lock.mutex);
                        if (copyFromVpIntermediate && vp_intermediate) {
                            context->CopyResource(entry.tex.get(), vp_intermediate.get());
                            copied = true;
                        } else if (keyed_mutexes[presentedSlot]->AcquireSync(0ULL, 50) == S_OK) {
                            context->CopyResource(entry.tex.get(), shared_textures[presentedSlot].get());
                            keyed_mutexes[presentedSlot]->ReleaseSync(0ULL);
                            copied = true;
                        }
                    }
                    if (copied) {
                        entry.pts_us = clampedPts;
                        entry.width = cacheW;
                        entry.height = cacheH;
                        entry.byte_size = frameBytes;
                        gop_cache_bytes_ += frameBytes;
                        gop_cache_.push_back(std::move(entry));
                        return;
                    }
                }
            }
        }

        DepositGopFrameLocked(frame, ptsUs, anchorTargetUs);
    }

    void DepositGopFrameLocked(AVFrame* frame, int64_t ptsUs, int64_t anchorTargetUs) noexcept {
        if (!frame || display_width <= 0 || display_height <= 0) return;
        const int64_t clampedPts = std::max<int64_t>(0, ptsUs);

        for (const auto& existing : gop_cache_) {
            if (std::abs(existing.pts_us - clampedPts) <= 2000LL)
                return;
        }

        if (headless) {
            constexpr size_t kHeadlessStubBytes = 16384U;
            GopCachedFrame stub{};
            EvictGopCacheForInsertionLocked(kHeadlessStubBytes, 64, 64, anchorTargetUs, stub);
            stub.pts_us = clampedPts;
            stub.width = 64;
            stub.height = 64;
            stub.byte_size = kHeadlessStubBytes;
            gop_cache_bytes_ += kHeadlessStubBytes;
            gop_cache_.push_back(std::move(stub));
            return;
        }

        if (!device || !context)
            return;
        if (!EnsureSharedSurface(display_width, display_height))
            return;

        int cacheW = 0;
        int cacheH = 0;
        ComputeGopCacheDimensions(cacheW, cacheH);
        const size_t frameBytes = static_cast<size_t>(cacheW) * static_cast<size_t>(cacheH) * 4U;
        if (frameBytes == 0U || frameBytes > (kMaxGopCacheBytes / 2U))
            return;

        GopCachedFrame entry{};
        EvictGopCacheForInsertionLocked(frameBytes, cacheW, cacheH, anchorTargetUs, entry);
        if (!EnsureGopEntryTextureLocked(entry, cacheW, cacheH))
            return;

        bool gpuDeposited = false;
        if (video_device && video_context) {
            ID3D11Texture2D* srcTex = nullptr;
            UINT subresource = 0;
            AVColorRange effRange = (frame->format == AV_PIX_FMT_YUVJ420P) ? AVCOL_RANGE_JPEG : frame->color_range;
            if (frame->format == AV_PIX_FMT_D3D11) {
                srcTex = reinterpret_cast<ID3D11Texture2D*>(frame->data[0]);
                subresource = static_cast<UINT>(reinterpret_cast<intptr_t>(frame->data[1]));
            } else if (EnsureUploadedYuvTextureLocked(frame, effRange)) {
                srcTex = yuv_input_tex.get();
                subresource = 0;
            }

            if (srcTex) {
                D3D11_TEXTURE2D_DESC srcDesc{};
                srcTex->GetDesc(&srcDesc);

                if (!cache_vp || !cache_vp_enum ||
                    cache_vp_in_w != static_cast<int>(srcDesc.Width) ||
                    cache_vp_in_h != static_cast<int>(srcDesc.Height) ||
                    cache_vp_in_fmt != srcDesc.Format ||
                    cache_vp_out_w != cacheW ||
                    cache_vp_out_h != cacheH) {
                    for (auto& existingEntry : gop_cache_) {
                        existingEntry.out_view.reset();
                    }
                    entry.out_view.reset();
                    cache_vp.reset();
                    cache_vp_enum.reset();

                    D3D11_VIDEO_PROCESSOR_CONTENT_DESC contentDesc{};
                    contentDesc.InputFrameFormat = D3D11_VIDEO_FRAME_FORMAT_PROGRESSIVE;
                    contentDesc.InputFrameRate = {30, 1};
                    contentDesc.InputWidth = srcDesc.Width;
                    contentDesc.InputHeight = srcDesc.Height;
                    contentDesc.OutputFrameRate = {30, 1};
                    contentDesc.OutputWidth = static_cast<UINT>(cacheW);
                    contentDesc.OutputHeight = static_cast<UINT>(cacheH);
                    contentDesc.Usage = D3D11_VIDEO_USAGE_PLAYBACK_NORMAL;

                    if (SUCCEEDED(video_device->CreateVideoProcessorEnumerator(&contentDesc, cache_vp_enum.put())) && cache_vp_enum &&
                        SUCCEEDED(video_device->CreateVideoProcessor(cache_vp_enum.get(), 0, cache_vp.put())) && cache_vp) {
                        D3D11_VIDEO_PROCESSOR_CAPS vpCaps{};
                        if (SUCCEEDED(cache_vp_enum->GetVideoProcessorCaps(&vpCaps))) {
                            cache_vp_supports_rotation = (vpCaps.FeatureCaps & D3D11_VIDEO_PROCESSOR_FEATURE_CAPS_ROTATION) != 0;
                        } else {
                            cache_vp_supports_rotation = false;
                        }
                        cache_vp_in_w = static_cast<int>(srcDesc.Width);
                        cache_vp_in_h = static_cast<int>(srcDesc.Height);
                        cache_vp_in_fmt = srcDesc.Format;
                        cache_vp_out_w = cacheW;
                        cache_vp_out_h = cacheH;
                    } else {
                        cache_vp.reset();
                        cache_vp_enum.reset();
                    }
                }

                if (reflection == 0 && cache_vp && cache_vp_enum && (rotation_degrees == 0 || cache_vp_supports_rotation)) {
                    if (!entry.out_view) {
                        D3D11_VIDEO_PROCESSOR_OUTPUT_VIEW_DESC outViewDesc{};
                        outViewDesc.ViewDimension = D3D11_VPOV_DIMENSION_TEXTURE2D;
                        video_device->CreateVideoProcessorOutputView(
                            entry.tex.get(), cache_vp_enum.get(), &outViewDesc, entry.out_view.put());
                    }
                    if (entry.out_view) {
                        gpuDeposited = BlitToOutputViewWithProcessorLocked(
                            srcTex, subresource, frame->width, frame->height, cacheW, cacheH,
                            frame->colorspace, effRange, rotation_degrees, false,
                            cache_vp.get(), cache_vp_enum.get(), entry.out_view.get());
                    }
                }
            }
        }

        if (!gpuDeposited && !UploadSoftwareFrameToGopTexLocked(frame, cacheW, cacheH, entry.tex.get())) {
            return;
        }

        entry.pts_us = clampedPts;
        entry.width = cacheW;
        entry.height = cacheH;
        entry.byte_size = frameBytes;
        gop_cache_bytes_ += frameBytes;
        gop_cache_.push_back(std::move(entry));
    }

    bool BlitCachedRgbaToSlotLocked(ID3D11Texture2D* cacheTex, int cacheW, int cacheH, int slot) noexcept {
        if (!cacheTex || !shared_textures[slot] || !keyed_mutexes[slot])
            return false;

        last_blit_keyed_mutex_timeout_ = false;
        if (cacheW == tex_width && cacheH == tex_height) {
            std::lock_guard<std::recursive_mutex> devLock(d3d_lock.mutex);
            if (keyed_mutexes[slot]->AcquireSync(0ULL, 50) != S_OK) {
                last_blit_keyed_mutex_timeout_ = true;
                return false;
            }
            context->CopyResource(shared_textures[slot].get(), cacheTex);
            keyed_mutexes[slot]->ReleaseSync(0ULL);
            return true;
        }

        if (upscale_vp_failed)
            return false;

        D3D11_TEXTURE2D_DESC dummyDesc{};
        dummyDesc.Width = static_cast<UINT>(cacheW);
        dummyDesc.Height = static_cast<UINT>(cacheH);
        dummyDesc.Format = DXGI_FORMAT_R8G8B8A8_UNORM;
        if (!vp_enum || !EnsureVpIntermediateLocked()) {
            // Ensure vp_intermediate exists even if main vp wasn't initialized yet
            if (!vp_enum) {
                if (!EnsureMainVideoProcessorLocked(dummyDesc))
                    return false;
            } else if (!EnsureVpIntermediateLocked()) {
                return false;
            }
        }

        if (!upscale_vp || !upscale_vp_enum ||
            upscale_vp_in_w != cacheW || upscale_vp_in_h != cacheH ||
            upscale_vp_out_w != tex_width || upscale_vp_out_h != tex_height) {
            upscale_vp.reset();
            upscale_vp_enum.reset();

            D3D11_VIDEO_PROCESSOR_CONTENT_DESC contentDesc{};
            contentDesc.InputFrameFormat = D3D11_VIDEO_FRAME_FORMAT_PROGRESSIVE;
            contentDesc.InputFrameRate = {30, 1};
            contentDesc.InputWidth = static_cast<UINT>(cacheW);
            contentDesc.InputHeight = static_cast<UINT>(cacheH);
            contentDesc.OutputFrameRate = {30, 1};
            contentDesc.OutputWidth = static_cast<UINT>(tex_width);
            contentDesc.OutputHeight = static_cast<UINT>(tex_height);
            contentDesc.Usage = D3D11_VIDEO_USAGE_PLAYBACK_NORMAL;

            if (FAILED(video_device->CreateVideoProcessorEnumerator(&contentDesc, upscale_vp_enum.put())) || !upscale_vp_enum ||
                FAILED(video_device->CreateVideoProcessor(upscale_vp_enum.get(), 0, upscale_vp.put())) || !upscale_vp) {
                upscale_vp.reset();
                upscale_vp_enum.reset();
                return false;
            }
            upscale_vp_in_w = cacheW;
            upscale_vp_in_h = cacheH;
            upscale_vp_out_w = tex_width;
            upscale_vp_out_h = tex_height;
        }

        ComPtr<ID3D11VideoProcessorOutputView> scaleOutView;
        D3D11_VIDEO_PROCESSOR_OUTPUT_VIEW_DESC outViewDesc{};
        outViewDesc.ViewDimension = D3D11_VPOV_DIMENSION_TEXTURE2D;
        if (FAILED(video_device->CreateVideoProcessorOutputView(
                vp_intermediate.get(), upscale_vp_enum.get(), &outViewDesc, scaleOutView.put())) || !scaleOutView) {
            return false;
        }

        if (!BlitToOutputViewWithProcessorLocked(
                cacheTex, 0, cacheW, cacheH, tex_width, tex_height,
                AVCOL_SPC_BT709, AVCOL_RANGE_JPEG, 0, true,
                upscale_vp.get(), upscale_vp_enum.get(), scaleOutView.get())) {
            return false;
        }

        std::lock_guard<std::recursive_mutex> devLock(d3d_lock.mutex);
        if (keyed_mutexes[slot]->AcquireSync(0ULL, 50) != S_OK) {
            last_blit_keyed_mutex_timeout_ = true;
            return false;
        }
        context->CopyResource(shared_textures[slot].get(), vp_intermediate.get());
        keyed_mutexes[slot]->ReleaseSync(0ULL);
        return true;
    }

    bool TryPresentCachedGopFrameLocked(int64_t targetUs, bool requireNativeRes, bool* outIsDownscaled = nullptr) noexcept {
        if (outIsDownscaled) *outIsDownscaled = false;
        if (gop_cache_.empty()) return false;

        const int64_t tolUs = std::clamp<int64_t>((avg_frame_step_us * 45LL) / 100LL, 3000LL, 16000LL);
        const GopCachedFrame* best = nullptr;
        int64_t bestDiff = (std::numeric_limits<int64_t>::max)();
        for (const auto& entry : gop_cache_) {
            const int64_t diff = std::abs(entry.pts_us - targetUs);
            if (diff < bestDiff) {
                bestDiff = diff;
                best = &entry;
            }
        }
        if (!best || bestDiff > tolUs)
            return false;

        const bool isDownscaled = !headless && (best->width != display_width || best->height != display_height);
        if (requireNativeRes && isDownscaled)
            return false;

        if (last_presented_pts_us_ >= 0 &&
            std::abs(last_presented_pts_us_ - best->pts_us) <= 1500LL &&
            (!requireNativeRes || !last_presented_from_downscaled_cache_)) {
            position_us.store(best->pts_us);
            if (demux_eof_ || !decoder_cursor_valid_) {
                sync_decoder_on_play.store(true);
            }
            if (outIsDownscaled) *outIsDownscaled = last_presented_from_downscaled_cache_;
            return true;
        }

        if (!EnsureSharedSurface(display_width, display_height))
            return false;

        int targetSlot = 0;
        {
            std::lock_guard<std::mutex> slock(surface_info_mutex);
            targetSlot = (front_slot == 0) ? 1 : 0;
        }

        if (!headless) {
            if (!best->tex || !BlitCachedRgbaToSlotLocked(best->tex.get(), best->width, best->height, targetSlot)) {
                if (!last_blit_keyed_mutex_timeout_) {
                    upscale_vp_failed = true;
                    ClearGopCacheLocked();
                }
                return false;
            }
        }

        audio_sink.StopAndReset();
        audio_clock_initialized = false;
        audio_base_pts_us = best->pts_us;
        clock_reset_pending.store(true);
        sync_decoder_on_play.store(true);

        if (outIsDownscaled) *outIsDownscaled = isDownscaled;
        CommitAndNotifyPresentedFrame(targetSlot, best->pts_us, !headless, isDownscaled);
        return true;
    }

    int64_t FindPrecedingKeyframeUs(int64_t targetPtsUs) const noexcept {
        if (keyframe_pts_us_.empty())
            return 0;
        auto it = std::upper_bound(keyframe_pts_us_.begin(), keyframe_pts_us_.end(), targetPtsUs);
        if (it == keyframe_pts_us_.begin())
            return keyframe_pts_us_.front();
        --it;
        return *it;
    }

    void ClearPendingVideoPacketsLocked() noexcept {
        for (AVPacket* p : pending_video_packets_) {
            if (p) av_packet_free(&p);
        }
        pending_video_packets_.clear();
        demux_eof_ = false;
    }

    void CloseMediaLocked() noexcept {
        scrub_pending.store(false);
        pause_audio_pending.store(false);
        sync_decoder_on_play.store(false);
        prearmed_pts_us_.store(-1, std::memory_order_release);
        audio_sink.Shutdown();
        audio_clock_initialized = false;
        audio_base_pts_us = 0;
        ClearPendingVideoPacketsLocked();
        ClearGopCacheLocked();

        if (sws_ctx) {
            sws_freeContext(sws_ctx);
            sws_ctx = nullptr;
        }
        sws_w = sws_h = 0;
        sws_fmt = AV_PIX_FMT_NONE;

        if (vdec_ctx) avcodec_free_context(&vdec_ctx);
        if (adec_ctx) avcodec_free_context(&adec_ctx);
        if (fmt_ctx) avformat_close_input(&fmt_ctx);

        video_stream_idx = -1;
        audio_stream_idx = -1;
        video_base_pts = 0;
        audio_base_stream_pts = 0;
        avg_frame_step_us = 33333;
        keyframe_pts_us_.clear();
        decoder_cursor_valid_ = false;
        decoder_cursor_pts_us_ = -1;
        last_presented_pts_us_ = -1;
        last_presented_from_downscaled_cache_ = false;
        duration_us = 0;
        duration_us_atomic.store(0);
        src_width = src_height = display_width = display_height = rotation_degrees = 0;
        reflection = 0;
        used_hw_decode = false;
        is_hdr = false;
        codec_name.clear();
        pixel_format.clear();
    }

    void SubmitAudioPacketLocked(AVPacket* pkt, AVFrame* aFrame, int64_t minPtsUs = -1) noexcept {
        if (!adec_ctx || !aFrame) return;
        if (minPtsUs > 0 && pkt && pkt->pts != AV_NOPTS_VALUE) {
            const int64_t pktPtsUs = std::max<int64_t>(0, RescaleToUs(pkt->pts - audio_base_stream_pts, audio_tb));
            if (pktPtsUs + 80000LL < minPtsUs) return;
        }
        if (avcodec_send_packet(adec_ctx, pkt) >= 0) {
            while (avcodec_receive_frame(adec_ctx, aFrame) == 0) {
                int64_t apts = aFrame->best_effort_timestamp != AV_NOPTS_VALUE ? aFrame->best_effort_timestamp : aFrame->pts;
                int64_t aptsUs = (apts != AV_NOPTS_VALUE)
                    ? std::max<int64_t>(0, RescaleToUs(apts - audio_base_stream_pts, audio_tb))
                    : 0;
                if (minPtsUs > 0 && apts != AV_NOPTS_VALUE && aptsUs + 25000LL < minPtsUs) {
                    av_frame_unref(aFrame);
                    continue;
                }
                if (!audio_clock_initialized) {
                    audio_base_pts_us = aptsUs;
                    audio_clock_initialized = true;
                }
                audio_sink.SubmitFrame(aFrame, muted.load(), volume.load());
                av_frame_unref(aFrame);
            }
        }
    }

    void FlushAudioAtEofLocked(AVFrame* aFrame) noexcept {
        if (!adec_ctx || !aFrame) return;
        avcodec_send_packet(adec_ctx, nullptr);
        while (avcodec_receive_frame(adec_ctx, aFrame) == 0) {
            audio_sink.SubmitFrame(aFrame, muted.load(), volume.load());
            av_frame_unref(aFrame);
        }
        audio_sink.MarkEndOfStream();
    }

    void PrebufferAudioLocked(int64_t minAudioPtsUs) noexcept {
        if (!fmt_ctx || !adec_ctx || !audio_sink.IsActive() || demux_eof_) return;
        AVPacket* pkt = av_packet_alloc();
        AVFrame* aFrame = av_frame_alloc();
        if (!pkt || !aFrame) {
            if (pkt) av_packet_free(&pkt);
            if (aFrame) av_frame_free(&aFrame);
            return;
        }
        while (audio_sink.GetQueuedMs() < 300 && pending_video_packets_.size() < 90U && !demux_eof_) {
            int preRc = av_read_frame(fmt_ctx, pkt);
            if (preRc == AVERROR_EOF) {
                demux_eof_ = true;
                FlushAudioAtEofLocked(aFrame);
                break;
            }
            if (preRc < 0) break;

            if (pkt->stream_index == video_stream_idx) {
                AVPacket* clone = av_packet_alloc();
                if (!clone) {
                    av_packet_unref(pkt);
                    break;
                }
                av_packet_move_ref(clone, pkt);
                pending_video_packets_.push_back(clone);
            } else if (pkt->stream_index == audio_stream_idx) {
                SubmitAudioPacketLocked(pkt, aFrame, minAudioPtsUs);
                av_packet_unref(pkt);
            } else {
                av_packet_unref(pkt);
            }
        }
        av_frame_free(&aFrame);
        av_packet_free(&pkt);
    }

    bool DecodeNextVideoFrameLocked(
        AVFrame* outFrame,
        int64_t* outPtsUs,
        bool feedAudio,
        int64_t minAudioPtsUs = -1,
        bool prebufferAudio = true) noexcept {
        if (!fmt_ctx || !vdec_ctx) return false;

        AVPacket* pkt = av_packet_alloc();
        AVFrame* aFrame = adec_ctx && feedAudio ? av_frame_alloc() : nullptr;
        if (!pkt) {
            if (aFrame) av_frame_free(&aFrame);
            return false;
        }

        bool gotVideo = false;
        bool draining = false;

        while (!gotVideo) {
            int rc = avcodec_receive_frame(vdec_ctx, outFrame);
            if (rc == 0) {
                int64_t bestTs = outFrame->best_effort_timestamp;
                if (bestTs == AV_NOPTS_VALUE) bestTs = outFrame->pts;
                *outPtsUs = (bestTs != AV_NOPTS_VALUE)
                    ? std::max<int64_t>(0, RescaleToUs(bestTs - video_base_pts, video_tb))
                    : 0;
                gotVideo = true;
                break;
            }
            if (rc != AVERROR(EAGAIN)) {
                break;
            }
            if (draining) break;

            if (!pending_video_packets_.empty()) {
                AVPacket* queued = pending_video_packets_.front();
                pending_video_packets_.pop_front();
                if (queued) {
                    int sendRc = avcodec_send_packet(vdec_ctx, queued);
                    if (sendRc == AVERROR(EAGAIN)) {
                        pending_video_packets_.push_front(queued);
                    } else {
                        av_packet_free(&queued);
                    }
                }
                continue;
            }
            if (demux_eof_) {
                avcodec_send_packet(vdec_ctx, nullptr);
                draining = true;
                continue;
            }

            int readRc = av_read_frame(fmt_ctx, pkt);
            if (readRc == AVERROR_EOF) {
                demux_eof_ = true;
                if (feedAudio && adec_ctx && aFrame) {
                    FlushAudioAtEofLocked(aFrame);
                }
                avcodec_send_packet(vdec_ctx, nullptr);
                draining = true;
                continue;
            }
            if (readRc < 0) break;

            if (pkt->stream_index == video_stream_idx) {
                int sendRc = avcodec_send_packet(vdec_ctx, pkt);
                if (sendRc == AVERROR(EAGAIN)) {
                    AVPacket* retry = av_packet_alloc();
                    if (retry) {
                        av_packet_move_ref(retry, pkt);
                        pending_video_packets_.push_front(retry);
                    }
                }
            } else if (feedAudio && adec_ctx && pkt->stream_index == audio_stream_idx) {
                SubmitAudioPacketLocked(pkt, aFrame, minAudioPtsUs);
            }
            av_packet_unref(pkt);
        }

        // Demux slightly ahead so audio always maintains >= 300ms cushion regardless of coarse MP4 chunk interleaving.
        if (gotVideo && feedAudio && prebufferAudio && adec_ctx && aFrame && audio_sink.IsActive() && !demux_eof_) {
            while (audio_sink.GetQueuedMs() < 300 && pending_video_packets_.size() < 90U && !demux_eof_) {
                int preRc = av_read_frame(fmt_ctx, pkt);
                if (preRc == AVERROR_EOF) {
                    demux_eof_ = true;
                    FlushAudioAtEofLocked(aFrame);
                    break;
                }
                if (preRc < 0) break;

                if (pkt->stream_index == video_stream_idx) {
                    AVPacket* clone = av_packet_alloc();
                    if (!clone) {
                        av_packet_unref(pkt);
                        break;
                    }
                    av_packet_move_ref(clone, pkt);
                    pending_video_packets_.push_back(clone);
                } else if (pkt->stream_index == audio_stream_idx) {
                    SubmitAudioPacketLocked(pkt, aFrame, minAudioPtsUs);
                    av_packet_unref(pkt);
                } else {
                    av_packet_unref(pkt);
                }
            }
        }

        if (aFrame) av_frame_free(&aFrame);
        av_packet_free(&pkt);
        return gotVideo;
    }

    int64_t PrepareDecoderForPlayFromLocked(int64_t resumePosUs, bool abortOnScrub = false) noexcept {
        if (!fmt_ctx || !vdec_ctx || video_stream_idx < 0) return -1;
        const int64_t clampedUs = std::clamp<int64_t>(resumePosUs, 0, std::max<int64_t>(0, duration_us));

        if (!adec_ctx &&
            decoder_cursor_valid_ &&
            !demux_eof_ &&
            decoder_cursor_pts_us_ >= 0 &&
            std::abs(decoder_cursor_pts_us_ - clampedUs) <= avg_frame_step_us) {
            clock_reset_pending.store(true);
            return decoder_cursor_pts_us_;
        }

        audio_sink.StopAndReset();
        ClearPendingVideoPacketsLocked();
        audio_clock_initialized = false;
        audio_base_pts_us = clampedUs;
        prearmed_pts_us_.store(-1, std::memory_order_release);

        const int64_t kfUs = FindPrecedingKeyframeUs(clampedUs);
        const int64_t seekTargetUs = !keyframe_pts_us_.empty()
            ? std::max<int64_t>(0, kfUs - 10000LL)
            : clampedUs;
        const int64_t seekTs = video_base_pts + av_rescale_q(seekTargetUs, AVRational{1, 1000000}, video_tb);
        if (av_seek_frame(fmt_ctx, video_stream_idx, seekTs, AVSEEK_FLAG_BACKWARD) < 0) {
            av_seek_frame(fmt_ctx, video_stream_idx, video_base_pts, AVSEEK_FLAG_BACKWARD);
        }
        avcodec_flush_buffers(vdec_ctx);
        if (adec_ctx) avcodec_flush_buffers(adec_ctx);
        decoder_cursor_valid_ = true;
        decoder_cursor_pts_us_ = -1;
        clock_reset_pending.store(true);

        AVFrame* frame = av_frame_alloc();
        if (!frame) return clampedUs;
        AVFrame* lastDecoded = nullptr;
        int64_t lastDecodedPtsUs = -1;
        int64_t landedPtsUs = -1;
        int64_t ptsUs = 0;
        for (int guard = 0; guard < 600; ++guard) {
            if (abortOnScrub && (stop_worker.load() ||
                                 scrub_pending.load(std::memory_order_acquire))) {
                if (lastDecoded) av_frame_free(&lastDecoded);
                av_frame_free(&frame);
                return -2;
            }
            // 追帧阶段关闭 300ms 音频预读与冗余 GOP GPU 拷贝，仅在落点帧后做一次音频预缓冲，冷起播速度提升 5~8 倍
            if (!DecodeNextVideoFrameLocked(frame, &ptsUs, true, clampedUs, /*prebufferAudio=*/false)) break;
            decoder_cursor_pts_us_ = ptsUs;
            if (ptsUs >= clampedUs - 4000LL) {
                if (!abortOnScrub) {
                    if (last_presented_pts_us_ < 0 || std::abs(last_presented_pts_us_ - ptsUs) > 1500LL) {
                        PresentVideoFrame(frame, ptsUs);
                    } else {
                        position_us.store(ptsUs);
                    }
                }
                landedPtsUs = ptsUs;
                av_frame_unref(frame);
                break;
            }
            if (lastDecoded) av_frame_free(&lastDecoded);
            lastDecoded = av_frame_clone(frame);
            lastDecodedPtsUs = ptsUs;
            av_frame_unref(frame);
        }
        if (landedPtsUs < 0 && lastDecoded) {
            if (!abortOnScrub) {
                if (last_presented_pts_us_ < 0 || std::abs(last_presented_pts_us_ - lastDecodedPtsUs) > 1500LL) {
                    PresentVideoFrame(lastDecoded, lastDecodedPtsUs);
                } else {
                    position_us.store(lastDecodedPtsUs);
                }
            }
            landedPtsUs = lastDecodedPtsUs;
        }
        if (lastDecoded) av_frame_free(&lastDecoded);
        av_frame_free(&frame);

        if (landedPtsUs >= 0) {
            PrebufferAudioLocked(landedPtsUs);
        }
        return landedPtsUs >= 0 ? landedPtsUs : clampedUs;
    }

    bool SeekInternalLocked(
        int64_t targetUs,
        bool exact,
        bool* outNeedsSettle = nullptr,
        uint64_t activeScrubSeq = 0,
        bool requireNativeRes = false) noexcept {
        if (outNeedsSettle) *outNeedsSettle = false;
        if (!fmt_ctx || !vdec_ctx || video_stream_idx < 0) return false;
        prearmed_pts_us_.store(-1, std::memory_order_release);

        const int64_t clampedUs = std::clamp<int64_t>(targetUs, 0, std::max<int64_t>(0, duration_us));

        // 1. Check already-presented frame & GPU GOP Ring Cache (< 0.15ms, zero decode!)
        bool cacheWasDownscaled = false;
        if (TryPresentCachedGopFrameLocked(clampedUs, requireNativeRes, &cacheWasDownscaled)) {
            if (outNeedsSettle && cacheWasDownscaled) {
                *outNeedsSettle = true;
            }
            return true;
        }

        audio_sink.StopAndReset();
        audio_clock_initialized = false;
        audio_base_pts_us = clampedUs;
        clock_reset_pending.store(true);

        // 2. Determine whether we can walk forward from the live decoder cursor inside the same GOP
        const int64_t kfUs = FindPrecedingKeyframeUs(clampedUs);
        const bool sameGopForward =
            decoder_cursor_valid_ &&
            !demux_eof_ &&
            decoder_cursor_pts_us_ >= 0 &&
            clampedUs >= decoder_cursor_pts_us_ &&
            ((!keyframe_pts_us_.empty() && kfUs <= decoder_cursor_pts_us_ + 2500LL) ||
             (keyframe_pts_us_.empty() && (clampedUs - decoder_cursor_pts_us_) <= 450000LL));

        if (!sameGopForward) {
            ClearPendingVideoPacketsLocked();
            const int64_t seekTargetUs = (!keyframe_pts_us_.empty() && kfUs > 0)
                ? std::max<int64_t>(0, kfUs - 10000LL)
                : clampedUs;
            const int64_t seekTs = video_base_pts + av_rescale_q(seekTargetUs, AVRational{1, 1000000}, video_tb);
            if (av_seek_frame(fmt_ctx, video_stream_idx, seekTs, AVSEEK_FLAG_BACKWARD) < 0) {
                if (av_seek_frame(fmt_ctx, video_stream_idx, video_base_pts, AVSEEK_FLAG_BACKWARD) < 0) {
                    decoder_cursor_valid_ = false;
                    return false;
                }
            }
            avcodec_flush_buffers(vdec_ctx);
            if (adec_ctx) avcodec_flush_buffers(adec_ctx);
            decoder_cursor_valid_ = true;
            decoder_cursor_pts_us_ = -1;
        }

        // Fast two-stage keyframe scrub for large jumps across long videos
        const bool useFastKeyframeOnly = !exact && !sameGopForward && (clampedUs - kfUs) > 450000LL;

        AVFrame* frame = av_frame_alloc();
        if (!frame) return false;

        AVFrame* bestCandidate = nullptr;
        int64_t bestCandidatePtsUs = 0;
        const bool canPrearmOnLanding = !sameGopForward && !useFastKeyframeOnly;
        const bool feedInitialAudio = canPrearmOnLanding || (clampedUs == 0 && !requireNativeRes && activeScrubSeq == 0);
        const int64_t minAudioPtsUs = (clampedUs > 0 && canPrearmOnLanding) ? clampedUs : -1;
        int64_t ptsUs = 0;
        bool presented = false;
        bool landedDirectlyOnCursor = false;
        int64_t landedCursorPtsUs = -1;

        for (int guard = 0; guard < 600; ++guard) {
            if (!DecodeNextVideoFrameLocked(frame, &ptsUs, feedInitialAudio, minAudioPtsUs, /*prebufferAudio=*/false)) break;
            decoder_cursor_pts_us_ = ptsUs;

            if (useFastKeyframeOnly) {
                presented = PresentVideoFrame(frame, ptsUs);
                if (outNeedsSettle) *outNeedsSettle = true;
                av_frame_unref(frame);
                break;
            }

            if (ptsUs >= clampedUs - 4000LL) {
                // Pick closer between previous candidate and current frame
                if (bestCandidate && std::abs(clampedUs - bestCandidatePtsUs) < std::abs(ptsUs - clampedUs)) {
                    presented = PresentVideoFrame(bestCandidate, bestCandidatePtsUs);
                    DepositGopFrameLocked(frame, ptsUs, clampedUs);
                } else {
                    presented = PresentVideoFrame(frame, ptsUs);
                    if (presented) {
                        landedDirectlyOnCursor = true;
                        landedCursorPtsUs = ptsUs;
                    }
                }
                av_frame_unref(frame);
                break;
            }

            // 仅在主动拖动且未触发播放时缓存落点前 0.25s 中间帧，避免 1920x1440 每次跳转沿路做 45 次 GPU/CPU 大纹理拷贝拖慢起播
            if (activeScrubSeq != 0 &&
                !requireNativeRes &&
                state.load(std::memory_order_acquire) != LPB_VIDEO_PLAYER_STATE_PLAYING &&
                ptsUs + 250000LL >= clampedUs &&
                ptsUs <= clampedUs + 50000LL) {
                DepositGopFrameLocked(frame, ptsUs, clampedUs);
            }

            if (bestCandidate) av_frame_free(&bestCandidate);
            bestCandidate = av_frame_clone(frame);
            bestCandidatePtsUs = ptsUs;
            av_frame_unref(frame);

            // If a newer scrub arrived that moved backward or to a distant GOP, abort obsolete walk early!
            if (activeScrubSeq != 0 && scrub_seq.load(std::memory_order_relaxed) != activeScrubSeq) {
                const int64_t newerTarget = scrub_target_us.load(std::memory_order_relaxed);
                if (newerTarget + avg_frame_step_us < ptsUs || newerTarget > clampedUs + 1500000LL) {
                    break;
                }
            }
        }

        if (!presented && bestCandidate) {
            presented = PresentVideoFrame(bestCandidate, bestCandidatePtsUs);
        }
        if (bestCandidate) av_frame_free(&bestCandidate);
        av_frame_free(&frame);

        if (presented) {
            if (canPrearmOnLanding && landedDirectlyOnCursor && landedCursorPtsUs >= 0) {
                // 解码器已精准停在目标帧且音频同步就绪：直接预缓冲 300ms 音频，点播放零二次解码即刻起播
                PrebufferAudioLocked(landedCursorPtsUs);
                prearmed_pts_us_.store(landedCursorPtsUs, std::memory_order_release);
                sync_decoder_on_play.store(false, std::memory_order_release);
            } else {
                sync_decoder_on_play.store(true, std::memory_order_release);
            }
        }
        return presented;
    }

    void WorkerLoop() {
        int64_t wallBaseUs = 0;
        int64_t mediaBaseUs = 0;
        bool clockReset = true;
        bool hasPresentedInRun = false;
        int64_t lastPresentedPtsUs = 0;
        int64_t pendingSettleTargetUs = -1;
        int64_t pendingSettleDeadlineQpcUs = 0;
        int64_t prearmDeadlineQpcUs = 0;

        AVFrame* frame = av_frame_alloc();
        while (!stop_worker.load()) {
            if (stop_audio_pending.exchange(false)) {
                std::lock_guard<std::mutex> mlock(media_mutex);
                audio_sink.StopAndReset();
                prearmed_pts_us_.store(-1, std::memory_order_release);
            } else if (pause_audio_pending.exchange(false)) {
                std::lock_guard<std::mutex> mlock(media_mutex);
                audio_sink.Pause();
            }

            int32_t curState = state.load();
            if (curState != LPB_VIDEO_PLAYER_STATE_PLAYING) {
                clockReset = true;
                hasPresentedInRun = false;

                if (scrub_pending.exchange(false, std::memory_order_acq_rel)) {
                    const uint64_t seq = scrub_seq.load(std::memory_order_acquire);
                    const int64_t targetUs = scrub_target_us.load(std::memory_order_acquire);
                    const bool fastHint = scrub_fast_hint.load(std::memory_order_acquire);
                    bool needsSettle = false;
                    {
                        std::lock_guard<std::mutex> mlock(media_mutex);
                        if (fmt_ctx && vdec_ctx && state.load() != LPB_VIDEO_PLAYER_STATE_PLAYING) {
                            SeekInternalLocked(targetUs, !fastHint, &needsSettle, seq, false);
                        }
                    }
                    const int64_t nowQpc = GetQpcMicroseconds();
                    if (needsSettle && !scrub_pending.load(std::memory_order_acquire)) {
                        pendingSettleTargetUs = targetUs;
                        pendingSettleDeadlineQpcUs = nowQpc + 28000LL;
                        prearmDeadlineQpcUs = nowQpc + 42000LL;
                    } else if (!scrub_pending.load(std::memory_order_acquire)) {
                        pendingSettleTargetUs = -1;
                        prearmDeadlineQpcUs = nowQpc + 12000LL;
                    }
                    continue;
                }

                if (pendingSettleTargetUs >= 0 && GetQpcMicroseconds() >= pendingSettleDeadlineQpcUs) {
                    const int64_t settleUs = pendingSettleTargetUs;
                    pendingSettleTargetUs = -1;
                    if (!scrub_pending.load(std::memory_order_acquire)) {
                        const uint64_t seq = scrub_seq.load(std::memory_order_acquire);
                        std::lock_guard<std::mutex> mlock(media_mutex);
                        if (fmt_ctx && vdec_ctx && state.load() != LPB_VIDEO_PLAYER_STATE_PLAYING) {
                            SeekInternalLocked(settleUs, true, nullptr, seq, true);
                        }
                        prearmDeadlineQpcUs = GetQpcMicroseconds() + 25000LL;
                    }
                    continue;
                }

                // 拖动停手 35ms 后在后台静默预热解码器与 300ms 音频队列（任意新拖动 <1ms 立即中止），点播放即刻 0 延迟起播
                if ((curState == LPB_VIDEO_PLAYER_STATE_PAUSED || curState == LPB_VIDEO_PLAYER_STATE_READY) &&
                    pendingSettleTargetUs < 0 &&
                    prearmDeadlineQpcUs > 0 &&
                    sync_decoder_on_play.load(std::memory_order_acquire) &&
                    !scrub_pending.load(std::memory_order_acquire) &&
                    GetQpcMicroseconds() >= prearmDeadlineQpcUs) {
                    prearmDeadlineQpcUs = 0;
                    std::lock_guard<std::mutex> mlock(media_mutex);
                    if (fmt_ctx && vdec_ctx &&
                        state.load(std::memory_order_acquire) != LPB_VIDEO_PLAYER_STATE_PLAYING &&
                        !scrub_pending.load(std::memory_order_acquire) &&
                        sync_decoder_on_play.load(std::memory_order_acquire)) {
                        const int64_t targetPos = std::max<int64_t>(0, position_us.load(std::memory_order_acquire));
                        const int64_t landed = PrepareDecoderForPlayFromLocked(targetPos, /*abortOnScrub=*/true);
                        if (landed >= 0) {
                            prearmed_pts_us_.store(landed, std::memory_order_release);
                            sync_decoder_on_play.store(false, std::memory_order_release);
                        }
                    }
                    continue;
                }

                const bool hasTimerWork = (pendingSettleTargetUs >= 0) ||
                    (prearmDeadlineQpcUs > 0 && sync_decoder_on_play.load(std::memory_order_acquire));
                const auto waitDur = hasTimerWork
                    ? std::chrono::milliseconds(5)
                    : std::chrono::milliseconds(20);
                std::unique_lock<std::mutex> lock(state_mutex);
                state_cv.wait_for(lock, waitDur, [&] {
                    return stop_worker.load() ||
                        stop_audio_pending.load() ||
                        pause_audio_pending.load() ||
                        scrub_pending.load(std::memory_order_acquire) ||
                        state.load() == LPB_VIDEO_PLAYER_STATE_PLAYING;
                });
                continue;
            }

            pendingSettleTargetUs = -1;
            prearmDeadlineQpcUs = 0;

            if (seek_restart_on_play.exchange(false)) {
                sync_decoder_on_play.store(false);
                std::lock_guard<std::mutex> mlock(media_mutex);
                int64_t start = std::max<int64_t>(0, loop_start_us.load());
                int64_t landedUs = PrepareDecoderForPlayFromLocked(start);
                clock_reset_pending.store(false);
                wallBaseUs = GetQpcMicroseconds();
                mediaBaseUs = landedUs >= 0 ? landedUs : start;
                clockReset = false;
                hasPresentedInRun = true;
                lastPresentedPtsUs = mediaBaseUs;
            } else if (sync_decoder_on_play.exchange(false)) {
                std::lock_guard<std::mutex> mlock(media_mutex);
                int64_t resumePos = std::max<int64_t>(0, position_us.load());
                int64_t landedUs = PrepareDecoderForPlayFromLocked(resumePos);
                clock_reset_pending.store(false);
                wallBaseUs = GetQpcMicroseconds();
                mediaBaseUs = landedUs >= 0 ? landedUs : resumePos;
                clockReset = false;
                hasPresentedInRun = true;
                lastPresentedPtsUs = mediaBaseUs;
            } else if (const int64_t prearmed = prearmed_pts_us_.exchange(-1, std::memory_order_acq_rel); prearmed >= 0) {
                // 已在空闲期后台预热完成：0ms 直接锚定时钟开播
                const int64_t landedUs = prearmed;
                clock_reset_pending.store(false);
                wallBaseUs = GetQpcMicroseconds();
                mediaBaseUs = landedUs;
                clockReset = false;
                hasPresentedInRun = true;
                lastPresentedPtsUs = landedUs;
            }

            int64_t ptsUs = 0;
            bool gotFrame = false;
            int64_t effEndUs = loop_end_us.load();
            int64_t effStartUs = std::max<int64_t>(0, loop_start_us.load());

            bool reachedEofNonLoop = false;
            {
                std::lock_guard<std::mutex> mlock(media_mutex);
                if (!fmt_ctx || !vdec_ctx) {
                    state.store(LPB_VIDEO_PLAYER_STATE_CLOSED);
                    continue;
                }
                if (audio_sink.IsActive()) audio_sink.Start();
                gotFrame = DecodeNextVideoFrameLocked(frame, &ptsUs, true);
                if (gotFrame) {
                    decoder_cursor_valid_ = true;
                    decoder_cursor_pts_us_ = ptsUs;
                }

                if (!gotFrame || (effEndUs > 0 && ptsUs > effEndUs)) {
                    if (loop_enabled.load()) {
                        int64_t landedLoopUs = PrepareDecoderForPlayFromLocked(effStartUs);
                        if (audio_sink.IsActive()) audio_sink.Start();
                        wallBaseUs = GetQpcMicroseconds();
                        mediaBaseUs = landedLoopUs >= 0 ? landedLoopUs : effStartUs;
                        clockReset = false;
                        hasPresentedInRun = true;
                        lastPresentedPtsUs = mediaBaseUs;
                        if (gotFrame) av_frame_unref(frame);
                        continue;
                    } else {
                        if (gotFrame) av_frame_unref(frame);
                        audio_sink.MarkEndOfStream();
                        reachedEofNonLoop = true;
                    }
                }
            }

            if (reachedEofNonLoop) {
                // 在释放 media_mutex 后按 QPC 主时钟等完最后一帧显示时长，保证尾帧和尾音完整自然结束且 0ms 响应暂停/停止
                if (hasPresentedInRun && !clockReset) {
                    const int64_t endWaitTargetUs = lastPresentedPtsUs + std::clamp<int64_t>(avg_frame_step_us, 16000LL, 66000LL);
                    for (;;) {
                        if (stop_worker.load() || state.load() != LPB_VIDEO_PLAYER_STATE_PLAYING) break;
                        const int64_t refUs = mediaBaseUs + (GetQpcMicroseconds() - wallBaseUs);
                        const int64_t remUs = endWaitTargetUs - refUs;
                        if (remUs <= 2000) break;
                        std::unique_lock<std::mutex> lock(state_mutex);
                        state_cv.wait_for(lock, std::chrono::microseconds(std::min<int64_t>(remUs - 1000, 10000)), [&] {
                            return stop_worker.load() || state.load() != LPB_VIDEO_PLAYER_STATE_PLAYING;
                        });
                    }
                }
                if (!stop_worker.load() && state.load() == LPB_VIDEO_PLAYER_STATE_PLAYING) {
                    std::lock_guard<std::mutex> mlock(media_mutex);
                    audio_sink.StopAndReset();
                    state.store(LPB_VIDEO_PLAYER_STATE_ENDED);
                }
                hasPresentedInRun = false;
                continue;
            }

            if (clock_reset_pending.exchange(false)) {
                clockReset = true;
            }
            if (clockReset) {
                wallBaseUs = GetQpcMicroseconds();
                mediaBaseUs = ptsUs;
                clockReset = false;
            }

            // Pace presentation against monotonic QPC with Windows high-resolution waitable timer (~0.5ms accuracy).
            if (!pace_timer_) {
                constexpr DWORD kHighResFlag = 0x00000002; // CREATE_WAITABLE_TIMER_HIGH_RESOLUTION
                pace_timer_ = CreateWaitableTimerExW(nullptr, nullptr, kHighResFlag, TIMER_ALL_ACCESS);
                if (!pace_timer_) {
                    pace_timer_ = CreateWaitableTimerExW(nullptr, nullptr, 0, TIMER_ALL_ACCESS);
                }
            }
            for (;;) {
                if (stop_worker.load() || state.load() != LPB_VIDEO_PLAYER_STATE_PLAYING) break;
                int64_t refUs = mediaBaseUs + (GetQpcMicroseconds() - wallBaseUs);
                int64_t waitUs = ptsUs - refUs;
                if (waitUs <= 1200) break;
                if (waitUs > 1000000) {
                    // Resync only on true large discontinuities (>1s), preserving VFR low-light Live Photo intervals.
                    wallBaseUs = GetQpcMicroseconds();
                    mediaBaseUs = ptsUs;
                    break;
                }
                const int64_t sliceUs = std::min<int64_t>(waitUs - 800, 12000);
                if (pace_timer_ && sliceUs >= 500) {
                    LARGE_INTEGER due{};
                    due.QuadPart = -sliceUs * 10LL; // 100ns units, relative
                    if (SetWaitableTimer(pace_timer_, &due, 0, nullptr, nullptr, FALSE)) {
                        WaitForSingleObject(pace_timer_, 20);
                        continue;
                    }
                }
                std::unique_lock<std::mutex> lock(state_mutex);
                state_cv.wait_for(lock, std::chrono::microseconds(sliceUs), [&] {
                    return stop_worker.load() || state.load() != LPB_VIDEO_PLAYER_STATE_PLAYING;
                });
            }

            if (!stop_worker.load() && state.load() == LPB_VIDEO_PLAYER_STATE_PLAYING) {
                PendingFrameNotify pendingNotify{};
                {
                    std::lock_guard<std::mutex> mlock(media_mutex);
                    PresentVideoFrame(frame, ptsUs, &pendingNotify);
                }
                InvokeFrameNotify(pendingNotify);
                hasPresentedInRun = true;
                lastPresentedPtsUs = ptsUs;
            }
            av_frame_unref(frame);
        }
        av_frame_free(&frame);
    }

    ~lpb_video_player_handle() {
        stop_worker.store(true);
        state_cv.notify_all();
        if (worker_thread.joinable()) worker_thread.join();
        if (pace_timer_) {
            CloseHandle(pace_timer_);
            pace_timer_ = nullptr;
        }

        {
            std::lock_guard<std::mutex> mlock(media_mutex);
            CloseMediaLocked();
        }
        ReleaseSurface();
        if (hw_device_ctx) av_buffer_unref(&hw_device_ctx);
        video_context1.reset();
        video_context.reset();
        video_device.reset();
        context.reset();
        device.reset();
        if (d3d11_mod) FreeLibrary(d3d11_mod);
        if (dxgi_mod) FreeLibrary(dxgi_mod);
    }
};

extern "C" {

LPB_VIDEO_PLAYER_EXPORT int32_t LPB_VIDEO_PLAYER_CALL lpb_video_player_create(
    uint64_t adapter_luid,
    int32_t headless,
    int32_t prefer_nt_handle,
    int32_t prefer_keyed_mutex,
    lpb_video_player_handle** out_handle) {
    if (!out_handle) return LPB_VIDEO_PLAYER_INVALID_ARGUMENT;
    *out_handle = nullptr;

    auto handle = std::make_unique<lpb_video_player_handle>();
    handle->adapter_luid = adapter_luid;
    handle->headless = (headless != 0);
    handle->prefer_nt_handle = (prefer_nt_handle != 0);
    handle->prefer_keyed_mutex = (prefer_keyed_mutex != 0);

    if (!handle->InitD3D11()) {
        return LPB_VIDEO_PLAYER_D3D11_FAILURE;
    }

    handle->worker_thread = std::thread(&lpb_video_player_handle::WorkerLoop, handle.get());
    *out_handle = handle.release();
    return LPB_VIDEO_PLAYER_OK;
}

LPB_VIDEO_PLAYER_EXPORT void LPB_VIDEO_PLAYER_CALL lpb_video_player_destroy(
    lpb_video_player_handle* handle) {
    delete handle;
}

LPB_VIDEO_PLAYER_EXPORT int32_t LPB_VIDEO_PLAYER_CALL lpb_video_player_open(
    lpb_video_player_handle* handle,
    const char* utf8_path,
    lpb_video_player_media_info_v1* out_info) {
    if (!handle || !utf8_path || !utf8_path[0]) return LPB_VIDEO_PLAYER_INVALID_ARGUMENT;

    handle->state.store(LPB_VIDEO_PLAYER_STATE_OPENING);
    handle->state_cv.notify_all();

    std::lock_guard<std::mutex> mlock(handle->media_mutex);
    handle->CloseMediaLocked();

    if (avformat_open_input(&handle->fmt_ctx, utf8_path, nullptr, nullptr) < 0) {
        handle->state.store(LPB_VIDEO_PLAYER_STATE_ERROR);
        return LPB_VIDEO_PLAYER_DECODE_FAILURE;
    }
    if (avformat_find_stream_info(handle->fmt_ctx, nullptr) < 0) {
        handle->CloseMediaLocked();
        handle->state.store(LPB_VIDEO_PLAYER_STATE_ERROR);
        return LPB_VIDEO_PLAYER_DECODE_FAILURE;
    }

    const AVCodec* vcodec = nullptr;
    int vIdx = av_find_best_stream(handle->fmt_ctx, AVMEDIA_TYPE_VIDEO, -1, -1, &vcodec, 0);
    if (vIdx < 0 || !vcodec) {
        handle->CloseMediaLocked();
        handle->state.store(LPB_VIDEO_PLAYER_STATE_ERROR);
        return LPB_VIDEO_PLAYER_UNSUPPORTED;
    }

    AVStream* vStream = handle->fmt_ctx->streams[vIdx];
    handle->video_stream_idx = vIdx;
    handle->video_tb = vStream->time_base;
    handle->video_base_pts = ComputeBasePtsInStreamTb(vStream);

    double vFps = 0.0;
    if (vStream->avg_frame_rate.num > 0 && vStream->avg_frame_rate.den > 0)
        vFps = av_q2d(vStream->avg_frame_rate);
    else if (vStream->r_frame_rate.num > 0 && vStream->r_frame_rate.den > 0)
        vFps = av_q2d(vStream->r_frame_rate);
    handle->avg_frame_step_us = vFps > 0.1
        ? std::clamp<int64_t>(static_cast<int64_t>(std::llround(1000000.0 / vFps)), 4000LL, 200000LL)
        : 33333LL;

    const int indexCount = avformat_index_get_entries_count(vStream);
    if (indexCount > 0 && indexCount <= 120000) {
        for (int i = 0; i < indexCount; ++i) {
            const AVIndexEntry* idxEntry = avformat_index_get_entry(vStream, i);
            if (!idxEntry || (idxEntry->flags & AVINDEX_DISCARD_FRAME) != 0) continue;
            if (idxEntry->timestamp == AV_NOPTS_VALUE) continue;
            if ((idxEntry->flags & AVINDEX_KEYFRAME) != 0) {
                const int64_t kfUs = std::max<int64_t>(0, RescaleToUs(idxEntry->timestamp - handle->video_base_pts, vStream->time_base));
                handle->keyframe_pts_us_.push_back(kfUs);
            }
        }
        std::sort(handle->keyframe_pts_us_.begin(), handle->keyframe_pts_us_.end());
        handle->keyframe_pts_us_.erase(
            std::unique(handle->keyframe_pts_us_.begin(), handle->keyframe_pts_us_.end()),
            handle->keyframe_pts_us_.end());
    }

    handle->vdec_ctx = avcodec_alloc_context3(vcodec);
    if (!handle->vdec_ctx || avcodec_parameters_to_context(handle->vdec_ctx, vStream->codecpar) < 0) {
        handle->CloseMediaLocked();
        handle->state.store(LPB_VIDEO_PLAYER_STATE_ERROR);
        return LPB_VIDEO_PLAYER_DECODE_FAILURE;
    }

    handle->vdec_ctx->thread_count = std::clamp<int>(
        static_cast<int>(std::thread::hardware_concurrency()), 2, 8);

    const bool forceSw = IsForceSoftwareDecodeRequested();
    bool attachHw = !handle->headless && !forceSw && handle->hw_device_ctx != nullptr;
    if (attachHw && CodecSupportsD3d11Va(vcodec)) {
        handle->vdec_ctx->thread_type = FF_THREAD_SLICE;
        handle->vdec_ctx->hw_device_ctx = av_buffer_ref(handle->hw_device_ctx);
        handle->vdec_ctx->extra_hw_frames = 8;
        handle->used_hw_decode = true;
    } else {
        // 软解开启帧级+切片级多线程，追帧解码提速 4~6 倍
        handle->vdec_ctx->thread_type = FF_THREAD_FRAME | FF_THREAD_SLICE;
    }

    if (avcodec_open2(handle->vdec_ctx, vcodec, nullptr) < 0) {
        // Retry pure software decode if HW open failed.
        if (handle->vdec_ctx->hw_device_ctx) {
            av_buffer_unref(&handle->vdec_ctx->hw_device_ctx);
            handle->used_hw_decode = false;
        }
        handle->vdec_ctx->thread_type = FF_THREAD_FRAME | FF_THREAD_SLICE;
        if (avcodec_open2(handle->vdec_ctx, vcodec, nullptr) < 0) {
            handle->CloseMediaLocked();
            handle->state.store(LPB_VIDEO_PLAYER_STATE_ERROR);
            return LPB_VIDEO_PLAYER_DECODE_FAILURE;
        }
    }

    handle->src_width = handle->vdec_ctx->width;
    handle->src_height = handle->vdec_ctx->height;
    lpb::video::extract_stream_orientation(vStream, handle->rotation_degrees, handle->reflection);
    const bool swapped = (handle->rotation_degrees == 90 || handle->rotation_degrees == 270);
    handle->display_width = swapped ? handle->src_height : handle->src_width;
    handle->display_height = swapped ? handle->src_width : handle->src_height;

    if (vStream->duration != AV_NOPTS_VALUE && vStream->duration > 0) {
        handle->duration_us = RescaleToUs(vStream->duration, vStream->time_base);
    } else if (handle->fmt_ctx->duration != AV_NOPTS_VALUE && handle->fmt_ctx->duration > 0) {
        handle->duration_us = handle->fmt_ctx->duration;
    }

    handle->color_trc = vStream->codecpar->color_trc;
    const auto pixFmt = static_cast<AVPixelFormat>(vStream->codecpar->format);
    handle->is_hdr = handle->color_trc == AVCOL_TRC_ARIB_STD_B67 ||
        handle->color_trc == AVCOL_TRC_SMPTE2084;

    const char* cname = vcodec->long_name ? vcodec->long_name : vcodec->name;
    handle->codec_name = cname ? cname : "";
    const char* pfname = av_get_pix_fmt_name(pixFmt);
    handle->pixel_format = pfname ? pfname : "";

    // Optional audio stream + WASAPI initialization
    const AVCodec* acodec = nullptr;
    int aIdx = av_find_best_stream(handle->fmt_ctx, AVMEDIA_TYPE_AUDIO, -1, -1, &acodec, 0);
    if (aIdx >= 0 && acodec && !handle->headless) {
        AVStream* aStream = handle->fmt_ctx->streams[aIdx];
        handle->adec_ctx = avcodec_alloc_context3(acodec);
        if (handle->adec_ctx &&
            avcodec_parameters_to_context(handle->adec_ctx, aStream->codecpar) >= 0 &&
            avcodec_open2(handle->adec_ctx, acodec, nullptr) >= 0) {
            handle->audio_stream_idx = aIdx;
            handle->audio_tb = aStream->time_base;
            handle->audio_base_stream_pts = ComputeBasePtsInStreamTb(aStream);
            handle->audio_sink.Initialize(handle->adec_ctx->sample_rate);
        } else if (handle->adec_ctx) {
            avcodec_free_context(&handle->adec_ctx);
        }
    }

    // Immediately decode & present the very first frame (while pre-buffering initial audio packets) so UI starts cleanly without losing audio lead-in.
    AVFrame* firstFrame = av_frame_alloc();
    int64_t firstPtsUs = 0;
    if (firstFrame && handle->DecodeNextVideoFrameLocked(firstFrame, &firstPtsUs, true)) {
        handle->decoder_cursor_valid_ = true;
        handle->decoder_cursor_pts_us_ = firstPtsUs;
        handle->PresentVideoFrame(firstFrame, firstPtsUs);
        av_frame_unref(firstFrame);
    }
    if (firstFrame) av_frame_free(&firstFrame);

    if (out_info && out_info->struct_size >= sizeof(lpb_video_player_media_info_v1)) {
        out_info->width = handle->display_width;
        out_info->height = handle->display_height;
        out_info->rotation_degrees = handle->rotation_degrees;
        out_info->has_audio = handle->audio_stream_idx >= 0 ? 1 : 0;
        out_info->used_hw_decode = handle->used_hw_decode ? 1 : 0;
        out_info->is_hdr = handle->is_hdr ? 1 : 0;
        out_info->duration_us = handle->duration_us;
        CopyTruncated(out_info->codec_name, sizeof(out_info->codec_name), handle->codec_name.c_str());
        CopyTruncated(out_info->pixel_format, sizeof(out_info->pixel_format), handle->pixel_format.c_str());
    }

    handle->position_us.store(firstPtsUs);
    handle->duration_us_atomic.store(handle->duration_us);
    handle->state.store(LPB_VIDEO_PLAYER_STATE_READY);
    handle->state_cv.notify_all();
    return LPB_VIDEO_PLAYER_OK;
}

LPB_VIDEO_PLAYER_EXPORT int32_t LPB_VIDEO_PLAYER_CALL lpb_video_player_play(
    lpb_video_player_handle* handle) {
    if (!handle) return LPB_VIDEO_PLAYER_INVALID_ARGUMENT;
    const bool hadPendingScrub = handle->scrub_pending.exchange(false, std::memory_order_acq_rel);
    if (hadPendingScrub) {
        // 若拖动目标尚未被 WorkerLoop 消费就按了播放，绝不能丢弃目标位置（否则会读回旧 EOF 导致 0 帧无反应）
        const int64_t target = handle->scrub_target_us.load(std::memory_order_acquire);
        handle->position_us.store(std::max<int64_t>(0, target), std::memory_order_release);
        handle->seek_restart_on_play.store(false, std::memory_order_release);
        handle->sync_decoder_on_play.store(true, std::memory_order_release);
    } else if (handle->state.load(std::memory_order_acquire) == LPB_VIDEO_PLAYER_STATE_ENDED) {
        handle->seek_restart_on_play.store(true, std::memory_order_release);
    }
    handle->stop_audio_pending.store(false, std::memory_order_release);
    handle->pause_audio_pending.store(false, std::memory_order_release);
    handle->state.store(LPB_VIDEO_PLAYER_STATE_PLAYING, std::memory_order_release);
    handle->state_cv.notify_all();
    return LPB_VIDEO_PLAYER_OK;
}

LPB_VIDEO_PLAYER_EXPORT int32_t LPB_VIDEO_PLAYER_CALL lpb_video_player_pause(
    lpb_video_player_handle* handle) {
    if (!handle) return LPB_VIDEO_PLAYER_INVALID_ARGUMENT;
    // 无损暂停音频（保留 pcm_queue_ 与当前解码器位置），再次点播放无需回跳关键帧重解，0ms 即刻续播且不丢音
    handle->pause_audio_pending.store(true, std::memory_order_release);
    handle->state.store(LPB_VIDEO_PLAYER_STATE_PAUSED, std::memory_order_release);
    handle->state_cv.notify_all();
    return LPB_VIDEO_PLAYER_OK;
}

LPB_VIDEO_PLAYER_EXPORT int32_t LPB_VIDEO_PLAYER_CALL lpb_video_player_stop(
    lpb_video_player_handle* handle) {
    if (!handle) return LPB_VIDEO_PLAYER_INVALID_ARGUMENT;
    handle->scrub_pending.store(false, std::memory_order_release);
    handle->state.store(LPB_VIDEO_PLAYER_STATE_CLOSED);
    handle->state_cv.notify_all();
    std::lock_guard<std::mutex> mlock(handle->media_mutex);
    handle->CloseMediaLocked();
    handle->position_us.store(0);
    return LPB_VIDEO_PLAYER_OK;
}

LPB_VIDEO_PLAYER_EXPORT int32_t LPB_VIDEO_PLAYER_CALL lpb_video_player_seek(
    lpb_video_player_handle* handle,
    int64_t target_us,
    int32_t exact) {
    if (!handle) return LPB_VIDEO_PLAYER_INVALID_ARGUMENT;
    handle->scrub_pending.store(false, std::memory_order_release);
    handle->scrub_seq.fetch_add(1ULL, std::memory_order_acq_rel);
    handle->seek_restart_on_play.store(false, std::memory_order_release);
    if (handle->state.load(std::memory_order_acquire) == LPB_VIDEO_PLAYER_STATE_ENDED) {
        handle->state.store(LPB_VIDEO_PLAYER_STATE_PAUSED, std::memory_order_release);
    }
    std::lock_guard<std::mutex> mlock(handle->media_mutex);
    return handle->SeekInternalLocked(target_us, exact != 0, nullptr, 0, exact != 0)
        ? LPB_VIDEO_PLAYER_OK
        : LPB_VIDEO_PLAYER_DECODE_FAILURE;
}

LPB_VIDEO_PLAYER_EXPORT int32_t LPB_VIDEO_PLAYER_CALL lpb_video_player_scrub_to(
    lpb_video_player_handle* handle,
    int64_t target_pts_us,
    int32_t prefer_fast_keyframe) {
    if (!handle) return LPB_VIDEO_PLAYER_INVALID_ARGUMENT;
    const int32_t cur = handle->state.load(std::memory_order_acquire);
    if (cur == LPB_VIDEO_PLAYER_STATE_CLOSED ||
        cur == LPB_VIDEO_PLAYER_STATE_ERROR ||
        cur == LPB_VIDEO_PLAYER_STATE_OPENING) {
        return LPB_VIDEO_PLAYER_INVALID_ARGUMENT;
    }
    if (cur == LPB_VIDEO_PLAYER_STATE_PLAYING || cur == LPB_VIDEO_PLAYER_STATE_ENDED) {
        handle->stop_audio_pending.store(true, std::memory_order_release);
        handle->state.store(LPB_VIDEO_PLAYER_STATE_PAUSED, std::memory_order_release);
    }
    handle->scrub_target_us.store(std::max<int64_t>(0, target_pts_us), std::memory_order_release);
    handle->scrub_fast_hint.store(prefer_fast_keyframe != 0, std::memory_order_release);
    handle->scrub_seq.fetch_add(1ULL, std::memory_order_acq_rel);
    handle->scrub_pending.store(true, std::memory_order_release);
    handle->state_cv.notify_all();
    return LPB_VIDEO_PLAYER_OK;
}

LPB_VIDEO_PLAYER_EXPORT int32_t LPB_VIDEO_PLAYER_CALL lpb_video_player_step_frame(
    lpb_video_player_handle* handle,
    int32_t delta) {
    if (!handle || delta == 0) return LPB_VIDEO_PLAYER_INVALID_ARGUMENT;
    handle->scrub_pending.store(false, std::memory_order_release);
    handle->scrub_seq.fetch_add(1ULL, std::memory_order_acq_rel);
    handle->state.store(LPB_VIDEO_PLAYER_STATE_PAUSED);
    handle->state_cv.notify_all();

    std::lock_guard<std::mutex> mlock(handle->media_mutex);
    handle->audio_sink.StopAndReset();
    if (delta > 0 && !handle->sync_decoder_on_play.load() && handle->decoder_cursor_valid_ && !handle->demux_eof_) {
        AVFrame* frame = av_frame_alloc();
        if (!frame) return LPB_VIDEO_PLAYER_INTERNAL_ERROR;
        int64_t ptsUs = 0;
        int steps = std::min(delta, 30);
        bool anyPresented = false;
        for (int i = 0; i < steps; ++i) {
            if (!handle->DecodeNextVideoFrameLocked(frame, &ptsUs, false)) break;
            handle->decoder_cursor_pts_us_ = ptsUs;
            if (i + 1 == steps) {
                anyPresented = handle->PresentVideoFrame(frame, ptsUs);
            } else {
                handle->DepositGopFrameLocked(frame, ptsUs, ptsUs);
            }
            av_frame_unref(frame);
        }
        av_frame_free(&frame);
        if (anyPresented) {
            handle->sync_decoder_on_play.store(true);
            return LPB_VIDEO_PLAYER_OK;
        }
    }

    const int64_t stepUs = handle->avg_frame_step_us > 0 ? handle->avg_frame_step_us : 33333LL;
    const int64_t target = std::clamp<int64_t>(
        handle->position_us.load() + static_cast<int64_t>(delta) * stepUs,
        0,
        std::max<int64_t>(0, handle->duration_us));
    return handle->SeekInternalLocked(target, true, nullptr, 0, true)
        ? LPB_VIDEO_PLAYER_OK
        : LPB_VIDEO_PLAYER_DECODE_FAILURE;
}

LPB_VIDEO_PLAYER_EXPORT int32_t LPB_VIDEO_PLAYER_CALL lpb_video_player_set_loop(
    lpb_video_player_handle* handle,
    int32_t enabled,
    int64_t start_us,
    int64_t end_us) {
    if (!handle) return LPB_VIDEO_PLAYER_INVALID_ARGUMENT;
    handle->loop_enabled.store(enabled != 0);
    handle->loop_start_us.store(start_us);
    handle->loop_end_us.store(end_us);
    return LPB_VIDEO_PLAYER_OK;
}

LPB_VIDEO_PLAYER_EXPORT int32_t LPB_VIDEO_PLAYER_CALL lpb_video_player_set_audio(
    lpb_video_player_handle* handle,
    int32_t muted,
    float volume) {
    if (!handle) return LPB_VIDEO_PLAYER_INVALID_ARGUMENT;
    const float clampedVol = std::clamp(volume, 0.0f, 2.0f);
    handle->muted.store(muted != 0);
    handle->volume.store(clampedVol);
    handle->audio_sink.SetAudioParams(muted != 0, clampedVol);
    return LPB_VIDEO_PLAYER_OK;
}

LPB_VIDEO_PLAYER_EXPORT int32_t LPB_VIDEO_PLAYER_CALL lpb_video_player_get_state(
    lpb_video_player_handle* handle,
    int32_t* out_state,
    int64_t* out_position_us,
    int64_t* out_duration_us) {
    if (!handle) return LPB_VIDEO_PLAYER_INVALID_ARGUMENT;
    if (out_state) *out_state = handle->state.load();
    if (out_position_us) *out_position_us = handle->position_us.load();
    if (out_duration_us) *out_duration_us = handle->duration_us_atomic.load();
    return LPB_VIDEO_PLAYER_OK;
}

LPB_VIDEO_PLAYER_EXPORT int32_t LPB_VIDEO_PLAYER_CALL lpb_video_player_get_shared_surface(
    lpb_video_player_handle* handle,
    lpb_video_player_surface_v1* out_surface) {
    if (!handle || !out_surface || out_surface->struct_size < sizeof(lpb_video_player_surface_v1)) {
        return LPB_VIDEO_PLAYER_INVALID_ARGUMENT;
    }
    std::lock_guard<std::mutex> slock(handle->surface_info_mutex);
    const int slot = handle->front_slot;
    out_surface->is_nt_handle = handle->handle_is_nt ? 1 : 0;
    out_surface->shared_handle = static_cast<uint64_t>(reinterpret_cast<uintptr_t>(handle->shared_handles[slot]));
    out_surface->slot_index = slot;
    out_surface->width = handle->tex_width;
    out_surface->height = handle->tex_height;
    out_surface->used_gpu_blit = handle->last_used_gpu_blit ? 1 : 0;
    out_surface->surface_generation = handle->surface_generation;
    out_surface->frame_serial = handle->frame_serial;
    out_surface->pts_us = handle->last_pts_us;
    return LPB_VIDEO_PLAYER_OK;
}

LPB_VIDEO_PLAYER_EXPORT void LPB_VIDEO_PLAYER_CALL lpb_video_player_set_frame_callback(
    lpb_video_player_handle* handle,
    lpb_video_player_frame_callback_v1 callback,
    void* context) {
    if (!handle) return;
    std::lock_guard<std::mutex> lock(handle->cb_mutex);
    handle->frame_cb = callback;
    handle->frame_cb_ctx = context;
}

LPB_VIDEO_PLAYER_EXPORT int32_t LPB_VIDEO_PLAYER_CALL lpb_video_player_verify_consumer_read(
    lpb_video_player_handle* handle,
    int32_t* out_non_black_pixels) {
    if (!handle || !out_non_black_pixels) return LPB_VIDEO_PLAYER_INVALID_ARGUMENT;
    *out_non_black_pixels = 0;
    if (handle->headless || !handle->d3d11_mod) return LPB_VIDEO_PLAYER_D3D11_FAILURE;

    HANDLE h = nullptr;
    bool isNt = false;
    int w = 0;
    int hPx = 0;
    {
        std::lock_guard<std::mutex> slock(handle->surface_info_mutex);
        const int slot = handle->front_slot;
        if (slot < 0 || slot >= 2) return LPB_VIDEO_PLAYER_D3D11_FAILURE;
        h = handle->shared_handles[slot];
        isNt = handle->handle_is_nt;
        w = handle->tex_width;
        hPx = handle->tex_height;
    }
    if (!h || w <= 0 || hPx <= 0) return LPB_VIDEO_PLAYER_D3D11_FAILURE;

    auto pCreateDevice = reinterpret_cast<PFN_D3D11CreateDevice>(
        GetProcAddress(handle->d3d11_mod, "D3D11CreateDevice"));
    if (!pCreateDevice) return LPB_VIDEO_PLAYER_D3D11_FAILURE;

    static constexpr std::array<D3D_FEATURE_LEVEL, 4> kLevels = {
        D3D_FEATURE_LEVEL_11_1, D3D_FEATURE_LEVEL_11_0, D3D_FEATURE_LEVEL_10_1, D3D_FEATURE_LEVEL_10_0
    };
    ComPtr<ID3D11Device> consumerDev;
    ComPtr<ID3D11DeviceContext> consumerCtx;
    if (FAILED(pCreateDevice(
            nullptr, D3D_DRIVER_TYPE_HARDWARE, nullptr, D3D11_CREATE_DEVICE_BGRA_SUPPORT,
            kLevels.data(), static_cast<UINT>(kLevels.size()), D3D11_SDK_VERSION,
            consumerDev.put(), nullptr, consumerCtx.put())) || !consumerDev || !consumerCtx) {
        return LPB_VIDEO_PLAYER_D3D11_FAILURE;
    }

    ComPtr<ID3D11Texture2D> sharedTex;
    if (isNt) {
        ComPtr<ID3D11Device1> dev1;
        if (FAILED(consumerDev->QueryInterface(__uuidof(ID3D11Device1), reinterpret_cast<void**>(dev1.put()))) || !dev1)
            return LPB_VIDEO_PLAYER_D3D11_FAILURE;
        if (FAILED(dev1->OpenSharedResource1(h, __uuidof(ID3D11Texture2D), reinterpret_cast<void**>(sharedTex.put()))) || !sharedTex)
            return LPB_VIDEO_PLAYER_D3D11_FAILURE;
    } else {
        if (FAILED(consumerDev->OpenSharedResource(h, __uuidof(ID3D11Texture2D), reinterpret_cast<void**>(sharedTex.put()))) || !sharedTex)
            return LPB_VIDEO_PLAYER_D3D11_FAILURE;
    }

    ComPtr<IDXGIKeyedMutex> km;
    if (FAILED(sharedTex->QueryInterface(__uuidof(IDXGIKeyedMutex), reinterpret_cast<void**>(km.put()))) || !km)
        return LPB_VIDEO_PLAYER_D3D11_FAILURE;

    D3D11_TEXTURE2D_DESC stDesc{};
    stDesc.Width = static_cast<UINT>(w);
    stDesc.Height = static_cast<UINT>(hPx);
    stDesc.MipLevels = 1;
    stDesc.ArraySize = 1;
    stDesc.Format = DXGI_FORMAT_R8G8B8A8_UNORM;
    stDesc.SampleDesc.Count = 1;
    stDesc.Usage = D3D11_USAGE_STAGING;
    stDesc.BindFlags = 0;
    stDesc.CPUAccessFlags = D3D11_CPU_ACCESS_READ;

    ComPtr<ID3D11Texture2D> staging;
    if (FAILED(consumerDev->CreateTexture2D(&stDesc, nullptr, staging.put())) || !staging)
        return LPB_VIDEO_PLAYER_D3D11_FAILURE;

    if (km->AcquireSync(0ULL, 500) != S_OK)
        return LPB_VIDEO_PLAYER_D3D11_FAILURE;

    consumerCtx->CopyResource(staging.get(), sharedTex.get());
    D3D11_MAPPED_SUBRESOURCE mapped{};
    int nonBlack = 0;
    if (SUCCEEDED(consumerCtx->Map(staging.get(), 0, D3D11_MAP_READ, 0, &mapped)) && mapped.pData) {
        const auto* base = static_cast<const uint8_t*>(mapped.pData);
        const int stepY = std::max(1, hPx / 32);
        const int stepX = std::max(1, w / 32);
        for (int y = 0; y < hPx; y += stepY) {
            const uint8_t* row = base + static_cast<size_t>(y) * mapped.RowPitch;
            for (int x = 0; x < w; x += stepX) {
                const uint8_t* px = row + static_cast<size_t>(x) * 4U;
                if (px[0] > 0 || px[1] > 0 || px[2] > 0) {
                    ++nonBlack;
                }
            }
        }
        consumerCtx->Unmap(staging.get(), 0);
    }
    km->ReleaseSync(0ULL);
    *out_non_black_pixels = nonBlack;
    return LPB_VIDEO_PLAYER_OK;
}

LPB_VIDEO_PLAYER_EXPORT int32_t LPB_VIDEO_PLAYER_CALL lpb_video_player_get_audio_stats(
    lpb_video_player_handle* handle,
    int32_t* out_queued_ms,
    uint64_t* out_submitted_frames,
    uint64_t* out_dropped_frames,
    uint64_t* out_underruns) {
    if (!handle) return LPB_VIDEO_PLAYER_INVALID_ARGUMENT;
    handle->audio_sink.GetStats(out_queued_ms, out_submitted_frames, out_dropped_frames, out_underruns);
    return LPB_VIDEO_PLAYER_OK;
}

namespace {

bool ConvertDecodedFrameToOrientedBgra32(
    const AVFrame* frame,
    int rotCw, uint32_t reflection,
    uint32_t maxDimension,
    SwsContext*& cachedSws,
    int& cachedSrcW,
    int& cachedSrcH,
    int& cachedSrcFmt,
    int& cachedDstW,
    int& cachedDstH,
    std::vector<uint8_t>& tempScaled,
    std::vector<uint8_t>& outOriented,
    int& outW,
    int& outH) noexcept {
    if (!frame || frame->width <= 0 || frame->height <= 0)
        return false;

    const int srcW = frame->width;
    const int srcH = frame->height;
    int dstW = srcW;
    int dstH = srcH;
    if (maxDimension > 0U) {
        const int longEdge = std::max(srcW, srcH);
        if (longEdge > static_cast<int>(maxDimension)) {
            const double scale = static_cast<double>(maxDimension) / static_cast<double>(longEdge);
            dstW = std::max(2, static_cast<int>(std::round(srcW * scale)));
            dstH = std::max(2, static_cast<int>(std::round(srcH * scale)));
        }
    }

    const auto srcFmt = static_cast<AVPixelFormat>(frame->format);
    if (!cachedSws || cachedSrcW != srcW || cachedSrcH != srcH ||
        cachedSrcFmt != frame->format || cachedDstW != dstW || cachedDstH != dstH) {
        if (cachedSws) {
            sws_freeContext(cachedSws);
            cachedSws = nullptr;
        }
        cachedSws = sws_getContext(
            srcW, srcH, srcFmt,
            dstW, dstH, AV_PIX_FMT_BGRA,
            SWS_FAST_BILINEAR, nullptr, nullptr, nullptr);
        if (!cachedSws)
            return false;

        int cs = SWS_CS_ITU709;
        if (frame->colorspace == AVCOL_SPC_BT2020_NCL || frame->colorspace == AVCOL_SPC_BT2020_CL)
            cs = SWS_CS_BT2020;
        else if (frame->colorspace == AVCOL_SPC_BT470BG || frame->colorspace == AVCOL_SPC_SMPTE170M)
            cs = SWS_CS_ITU601;
        const int* coeffs = sws_getCoefficients(cs);
        const bool isYuvj = (srcFmt == AV_PIX_FMT_YUVJ420P || srcFmt == AV_PIX_FMT_YUVJ422P || srcFmt == AV_PIX_FMT_YUVJ444P);
        const int fullRange = (isYuvj || frame->color_range == AVCOL_RANGE_JPEG) ? 1 : 0;
        sws_setColorspaceDetails(cachedSws, coeffs, fullRange, coeffs, 1, 0, 1 << 16, 1 << 16);

        cachedSrcW = srcW;
        cachedSrcH = srcH;
        cachedSrcFmt = frame->format;
        cachedDstW = dstW;
        cachedDstH = dstH;
    }

    const int scaledStride = ((dstW * 4) + 31) & ~31;
    const size_t scaledBytes = static_cast<size_t>(scaledStride) * static_cast<size_t>(dstH);
    tempScaled.resize(scaledBytes + 64U);
    uint8_t* dstData[4] = { tempScaled.data(), nullptr, nullptr, nullptr };
    int dstLinesize[4] = { scaledStride, 0, 0, 0 };

    if (sws_scale(cachedSws, frame->data, frame->linesize, 0, srcH, dstData, dstLinesize) <= 0)
        return false;

    const AVColorTransferCharacteristic trc = frame->color_trc;
    if (trc == AVCOL_TRC_ARIB_STD_B67 || trc == AVCOL_TRC_SMPTE2084) {
        ApplySimpleHdrToneMapToBgra(tempScaled.data(), scaledStride, dstW, dstH, trc);
    } else {
        // Ensure opaque alpha for Avalonia Bgra8888 Opaque bitmaps.
        for (int y = 0; y < dstH; ++y) {
            uint8_t* row = tempScaled.data() + static_cast<size_t>(y) * scaledStride;
            for (int x = 0; x < dstW; ++x)
                row[static_cast<size_t>(x) * 4U + 3U] = 255U;
        }
    }

    const bool swapDims = (rotCw == 90 || rotCw == 270);
    outW = swapDims ? dstH : dstW;
    outH = swapDims ? dstW : dstH;
    const int outStride = outW * 4;
    const size_t outBytes = static_cast<size_t>(outStride) * static_cast<size_t>(outH);
    if (rotCw == 0 && reflection == 0 && scaledStride == outStride) {
        outOriented.swap(tempScaled);
    } else {
        outOriented.resize(outBytes);
        RotateBgraBuffer(tempScaled.data(), scaledStride, dstW, dstH, outOriented.data(), outStride, rotCw, reflection);
    }
    return true;
}

} // namespace

LPB_VIDEO_PLAYER_EXPORT int32_t LPB_VIDEO_PLAYER_CALL lpb_video_probe_frame_timestamps(
    const char* utf8_path,
    int64_t* out_pts_us,
    uint32_t capacity,
    uint32_t* out_count,
    lpb_video_frame_probe_v1* out_probe) {
    if (out_count) *out_count = 0U;
    if (!utf8_path || utf8_path[0] == '\0' || !out_count || !out_probe ||
        out_probe->struct_size < sizeof(lpb_video_frame_probe_v1) ||
        (capacity > 0U && !out_pts_us)) {
        return LPB_VIDEO_PLAYER_INVALID_ARGUMENT;
    }

    const uint32_t declaredSize = out_probe->struct_size;
    std::memset(out_probe, 0, declaredSize);
    out_probe->struct_size = declaredSize;

    AVFormatContext* fmt = nullptr;
    if (avformat_open_input(&fmt, utf8_path, nullptr, nullptr) < 0 || !fmt) {
        return LPB_VIDEO_PLAYER_DECODE_FAILURE;
    }

    auto cleanup = [&]() {
        if (fmt) avformat_close_input(&fmt);
    };

    int vidIdx = av_find_best_stream(fmt, AVMEDIA_TYPE_VIDEO, -1, -1, nullptr, 0);
    if (vidIdx < 0 || !fmt->streams[vidIdx]->codecpar ||
        fmt->streams[vidIdx]->codecpar->width <= 0 ||
        fmt->streams[vidIdx]->codecpar->height <= 0 ||
        fmt->streams[vidIdx]->codecpar->codec_id == AV_CODEC_ID_NONE) {
        fmt->probesize = 256 * 1024;
        fmt->max_analyze_duration = 200000;
        if (avformat_find_stream_info(fmt, nullptr) < 0) {
            cleanup();
            return LPB_VIDEO_PLAYER_DECODE_FAILURE;
        }
        vidIdx = av_find_best_stream(fmt, AVMEDIA_TYPE_VIDEO, -1, -1, nullptr, 0);
    }
    if (vidIdx < 0) {
        cleanup();
        return LPB_VIDEO_PLAYER_UNSUPPORTED;
    }
    const int audIdx = av_find_best_stream(fmt, AVMEDIA_TYPE_AUDIO, -1, -1, nullptr, 0);
    for (unsigned i = 0; i < fmt->nb_streams; ++i) {
        if (static_cast<int>(i) != vidIdx)
            fmt->streams[i]->discard = AVDISCARD_ALL;
    }
    AVStream* vs = fmt->streams[vidIdx];
    if (!vs || !vs->codecpar || vs->codecpar->width <= 0 || vs->codecpar->height <= 0 ||
        vs->time_base.num <= 0 || vs->time_base.den <= 0) {
        cleanup();
        return LPB_VIDEO_PLAYER_UNSUPPORTED;
    }

    int rotCw = 0;
    uint32_t reflection = 0;
    lpb::video::extract_stream_orientation(vs, rotCw, reflection);
    const bool swapDims = (rotCw == 90 || rotCw == 270);
    out_probe->display_width = swapDims ? vs->codecpar->height : vs->codecpar->width;
    out_probe->display_height = swapDims ? vs->codecpar->width : vs->codecpar->height;
    out_probe->rotation_degrees = rotCw;
    out_probe->has_audio = audIdx >= 0 ? 1 : 0;

    const AVColorTransferCharacteristic trc = vs->codecpar->color_trc;
    out_probe->is_hdr = (trc == AVCOL_TRC_ARIB_STD_B67 || trc == AVCOL_TRC_SMPTE2084) ? 1 : 0;

    double fps = 0.0;
    if (vs->avg_frame_rate.num > 0 && vs->avg_frame_rate.den > 0)
        fps = av_q2d(vs->avg_frame_rate);
    else if (vs->r_frame_rate.num > 0 && vs->r_frame_rate.den > 0)
        fps = av_q2d(vs->r_frame_rate);
    const int64_t fallbackStepUs = fps > 0.1 ? static_cast<int64_t>(std::llround(1000000.0 / fps)) : 33333LL;

    AVPacket* pkt = av_packet_alloc();
    if (!pkt) {
        cleanup();
        return LPB_VIDEO_PLAYER_INTERNAL_ERROR;
    }

    std::vector<int64_t> rawPts;
    std::vector<int64_t> fallbackAllRawPts;
    rawPts.reserve(180);
    int64_t maxEndPts = 0;
    bool hasAnyPts = false;
    bool fallbackHasAnyPts = false;
    int64_t maxRawEnd = (std::numeric_limits<int64_t>::min)();
    int64_t fallbackMaxRawEnd = (std::numeric_limits<int64_t>::min)();

    while (av_read_frame(fmt, pkt) >= 0) {
        if (pkt->stream_index == vidIdx) {
            const bool isDiscard = (pkt->flags & AV_PKT_FLAG_DISCARD) != 0;
            const int64_t ts = (pkt->pts != AV_NOPTS_VALUE) ? pkt->pts : pkt->dts;
            if (ts != AV_NOPTS_VALUE) {
                const int64_t pktEnd = ts + (pkt->duration > 0 ? pkt->duration : 0);
                fallbackHasAnyPts = true;
                fallbackAllRawPts.push_back(ts);
                if (pktEnd > fallbackMaxRawEnd) fallbackMaxRawEnd = pktEnd;
                if (!isDiscard) {
                    hasAnyPts = true;
                    rawPts.push_back(ts);
                    if (pktEnd > maxRawEnd) maxRawEnd = pktEnd;
                }
            } else {
                fallbackAllRawPts.push_back(AV_NOPTS_VALUE);
                if (!isDiscard) {
                    rawPts.push_back(AV_NOPTS_VALUE);
                }
            }
        }
        av_packet_unref(pkt);
        if (fallbackAllRawPts.size() >= 10000U)
            break;
    }
    av_packet_free(&pkt);

    if (rawPts.empty() && !fallbackAllRawPts.empty()) {
        rawPts = std::move(fallbackAllRawPts);
        hasAnyPts = fallbackHasAnyPts;
        maxRawEnd = fallbackMaxRawEnd;
    }

    if (rawPts.empty()) {
        cleanup();
        return LPB_VIDEO_PLAYER_DECODE_FAILURE;
    }

    // Use the exact same stream base PTS as extract_frame / extract_frame_batch so probed
    // timeline timestamps and decoded frame timestamps stay strictly aligned across edit lists.
    const int64_t baseTs = ComputeBasePtsInStreamTb(vs);
    std::vector<int64_t> ptsUs;
    ptsUs.reserve(rawPts.size());
    if (hasAnyPts) {
        for (size_t i = 0; i < rawPts.size(); ++i) {
            if (rawPts[i] != AV_NOPTS_VALUE) {
                ptsUs.push_back(std::max<int64_t>(0, RescaleToUs(rawPts[i] - baseTs, vs->time_base)));
            } else {
                ptsUs.push_back(static_cast<int64_t>(i) * fallbackStepUs);
            }
        }
        std::sort(ptsUs.begin(), ptsUs.end());
        maxEndPts = std::max<int64_t>(0, RescaleToUs(maxRawEnd - baseTs, vs->time_base));
    } else {
        for (size_t i = 0; i < rawPts.size(); ++i) {
            ptsUs.push_back(static_cast<int64_t>(i) * fallbackStepUs);
        }
        maxEndPts = static_cast<int64_t>(rawPts.size()) * fallbackStepUs;
    }

    int64_t containerDurUs = 0;
    if (vs->duration != AV_NOPTS_VALUE && vs->duration > 0)
        containerDurUs = RescaleToUs(vs->duration, vs->time_base);
    else if (fmt->duration != AV_NOPTS_VALUE && fmt->duration > 0)
        containerDurUs = av_rescale_q(fmt->duration, AV_TIME_BASE_Q, AVRational{1, 1000000});

    int64_t lastFrameUs = ptsUs.empty() ? 0 : ptsUs.back();
    int64_t stepUs = fallbackStepUs;
    if (ptsUs.size() > 1 && lastFrameUs > 0) {
        stepUs = std::max<int64_t>(1000, lastFrameUs / static_cast<int64_t>(ptsUs.size() - 1));
    }
    int64_t durationUs = std::max({ containerDurUs, maxEndPts, lastFrameUs + stepUs });
    if (fps <= 0.1 && durationUs > 0 && ptsUs.size() > 1) {
        fps = static_cast<double>(ptsUs.size()) / (static_cast<double>(durationUs) / 1000000.0);
    }

    out_probe->total_frames = static_cast<uint32_t>(ptsUs.size());
    out_probe->duration_us = durationUs;
    out_probe->fps = fps;

    const uint32_t copyCount = static_cast<uint32_t>(std::min<size_t>(ptsUs.size(), capacity));
    if (copyCount > 0U && out_pts_us) {
        std::memcpy(out_pts_us, ptsUs.data(), copyCount * sizeof(int64_t));
    }
    *out_count = copyCount;

    cleanup();
    return LPB_VIDEO_PLAYER_OK;
}

LPB_VIDEO_PLAYER_EXPORT int32_t LPB_VIDEO_PLAYER_CALL lpb_video_extract_frame_bgra32(
    const char* utf8_path,
    int64_t target_pts_us,
    int32_t target_frame_index,
    uint32_t max_dimension,
    int32_t exact_seek,
    uint8_t* out_bgra,
    uint32_t out_capacity,
    int32_t* out_width,
    int32_t* out_height,
    int64_t* out_selected_pts_us) {
    if (!utf8_path || utf8_path[0] == '\0' || !out_bgra || out_capacity == 0U || !out_width || !out_height) {
        return LPB_VIDEO_PLAYER_INVALID_ARGUMENT;
    }
    *out_width = 0;
    *out_height = 0;
    if (out_selected_pts_us) *out_selected_pts_us = 0;

    AVFormatContext* fmt = nullptr;
    if (avformat_open_input(&fmt, utf8_path, nullptr, nullptr) < 0 || !fmt)
        return LPB_VIDEO_PLAYER_DECODE_FAILURE;

    AVCodecContext* dec = nullptr;
    AVFrame* frame = nullptr;
    AVFrame* bestFrame = nullptr;
    AVPacket* pkt = nullptr;
    SwsContext* sws = nullptr;

    auto cleanup = [&]() {
        if (sws) sws_freeContext(sws);
        if (pkt) av_packet_free(&pkt);
        if (bestFrame) av_frame_free(&bestFrame);
        if (frame) av_frame_free(&frame);
        if (dec) avcodec_free_context(&dec);
        if (fmt) avformat_close_input(&fmt);
    };

    int vidIdx = av_find_best_stream(fmt, AVMEDIA_TYPE_VIDEO, -1, -1, nullptr, 0);
    if (vidIdx < 0 || !fmt->streams[vidIdx]->codecpar ||
        fmt->streams[vidIdx]->codecpar->width <= 0 ||
        fmt->streams[vidIdx]->codecpar->height <= 0 ||
        fmt->streams[vidIdx]->codecpar->codec_id == AV_CODEC_ID_NONE) {
        fmt->probesize = 256 * 1024;
        fmt->max_analyze_duration = 200000;
        if (avformat_find_stream_info(fmt, nullptr) < 0) {
            cleanup();
            return LPB_VIDEO_PLAYER_DECODE_FAILURE;
        }
        vidIdx = av_find_best_stream(fmt, AVMEDIA_TYPE_VIDEO, -1, -1, nullptr, 0);
    }
    if (vidIdx < 0) {
        cleanup();
        return LPB_VIDEO_PLAYER_UNSUPPORTED;
    }
    for (unsigned i = 0; i < fmt->nb_streams; ++i) {
        if (static_cast<int>(i) != vidIdx)
            fmt->streams[i]->discard = AVDISCARD_ALL;
    }
    AVStream* vs = fmt->streams[vidIdx];
    const AVCodec* codec = avcodec_find_decoder(vs->codecpar->codec_id);
    if (!codec) {
        cleanup();
        return LPB_VIDEO_PLAYER_UNSUPPORTED;
    }
    dec = avcodec_alloc_context3(codec);
    if (!dec || avcodec_parameters_to_context(dec, vs->codecpar) < 0) {
        cleanup();
        return LPB_VIDEO_PLAYER_DECODE_FAILURE;
    }
    const bool firstFrameFastPath =
        (target_frame_index == 0) ||
        (target_frame_index < 0 && target_pts_us <= 0);
    if (firstFrameFastPath) {
        dec->thread_type = FF_THREAD_SLICE;
        dec->thread_count = 4;
    } else {
        dec->thread_count = 2;
    }
    if (avcodec_open2(dec, codec, nullptr) < 0) {
        cleanup();
        return LPB_VIDEO_PLAYER_DECODE_FAILURE;
    }

    frame = av_frame_alloc();
    pkt = av_packet_alloc();
    if (!frame || !pkt) {
        cleanup();
        return LPB_VIDEO_PLAYER_INTERNAL_ERROR;
    }

    int rotCw = 0;
    uint32_t reflection = 0;
    lpb::video::extract_stream_orientation(vs, rotCw, reflection);
    const int64_t basePts = ComputeBasePtsInStreamTb(vs);

    if (!firstFrameFastPath && target_frame_index < 0 && target_pts_us > 0) {
        const int64_t seekTargetUs = std::max<int64_t>(0, target_pts_us - 50000LL);
        const int64_t seekTs = basePts + av_rescale_q(seekTargetUs, AVRational{1, 1000000}, vs->time_base);
        if (av_seek_frame(fmt, vidIdx, seekTs, AVSEEK_FLAG_BACKWARD) < 0) {
            av_seek_frame(fmt, vidIdx, basePts, AVSEEK_FLAG_BACKWARD);
        }
        avcodec_flush_buffers(dec);
    }

    int64_t bestPtsUs = 0;
    int64_t bestDiff = (std::numeric_limits<int64_t>::max)();
    int32_t decodedIdx = 0;
    bool done = false;

    const auto inspectFrame = [&]() {
        if ((frame->flags & AV_FRAME_FLAG_DISCARD) != 0)
            return;
        const int64_t rawTs = (frame->best_effort_timestamp != AV_NOPTS_VALUE)
            ? frame->best_effort_timestamp
            : frame->pts;
        const int64_t ptsUs = (rawTs != AV_NOPTS_VALUE)
            ? std::max<int64_t>(0, RescaleToUs(rawTs - basePts, vs->time_base))
            : static_cast<int64_t>(decodedIdx) * 33333LL;

        if (firstFrameFastPath) {
            if (bestFrame) av_frame_free(&bestFrame);
            bestFrame = av_frame_clone(frame);
            bestPtsUs = ptsUs;
            done = true;
            return;
        }

        if (target_frame_index >= 0) {
            if (decodedIdx == target_frame_index) {
                if (bestFrame) av_frame_free(&bestFrame);
                bestFrame = av_frame_clone(frame);
                bestPtsUs = ptsUs;
                done = true;
            } else if (decodedIdx < target_frame_index) {
                if (bestFrame) av_frame_free(&bestFrame);
                bestFrame = av_frame_clone(frame);
                bestPtsUs = ptsUs;
            }
        } else {
            const int64_t target = std::max<int64_t>(0, target_pts_us);
            const int64_t diff = ptsUs >= target ? (ptsUs - target) : (target - ptsUs);
            if (!bestFrame || diff < bestDiff) {
                if (bestFrame) av_frame_free(&bestFrame);
                bestFrame = av_frame_clone(frame);
                bestDiff = diff;
                bestPtsUs = ptsUs;
            }
            if (!exact_seek && bestFrame) {
                done = true;
            } else if (ptsUs >= target && bestFrame) {
                done = true;
            }
        }
        ++decodedIdx;
    };

    while (!done && av_read_frame(fmt, pkt) >= 0) {
        if (pkt->stream_index == vidIdx) {
            if (avcodec_send_packet(dec, pkt) >= 0) {
                while (!done && avcodec_receive_frame(dec, frame) >= 0) {
                    inspectFrame();
                    av_frame_unref(frame);
                }
            }
        }
        av_packet_unref(pkt);
    }

    if (!done) {
        avcodec_send_packet(dec, nullptr);
        while (!done && avcodec_receive_frame(dec, frame) >= 0) {
            inspectFrame();
            av_frame_unref(frame);
        }
    }

    if (!bestFrame) {
        cleanup();
        return LPB_VIDEO_PLAYER_DECODE_FAILURE;
    }

    int cSrcW = 0, cSrcH = 0, cSrcFmt = -1, cDstW = 0, cDstH = 0;
    std::vector<uint8_t> tempScaled;
    std::vector<uint8_t> oriented;
    int finalW = 0, finalH = 0;
    if (!ConvertDecodedFrameToOrientedBgra32(
            bestFrame, rotCw, reflection, max_dimension,
            sws, cSrcW, cSrcH, cSrcFmt, cDstW, cDstH,
            tempScaled, oriented, finalW, finalH)) {
        cleanup();
        return LPB_VIDEO_PLAYER_DECODE_FAILURE;
    }

    const size_t needed = static_cast<size_t>(finalW) * static_cast<size_t>(finalH) * 4U;
    if (needed > out_capacity) {
        *out_width = finalW;
        *out_height = finalH;
        cleanup();
        return LPB_VIDEO_PLAYER_INVALID_ARGUMENT;
    }

    std::memcpy(out_bgra, oriented.data(), needed);
    *out_width = finalW;
    *out_height = finalH;
    if (out_selected_pts_us) *out_selected_pts_us = bestPtsUs;

    cleanup();
    return LPB_VIDEO_PLAYER_OK;
}

LPB_VIDEO_PLAYER_EXPORT int32_t LPB_VIDEO_PLAYER_CALL lpb_video_extract_frame_batch_bgra32(
    const char* utf8_path,
    int64_t start_pts_us,
    int64_t end_pts_us,
    uint32_t max_dimension,
    uint32_t max_frames,
    lpb_video_bgra_frame_callback_v1 callback,
    void* context,
    uint32_t* out_emitted_count) {
    if (out_emitted_count) *out_emitted_count = 0U;
    if (!utf8_path || utf8_path[0] == '\0' || !callback)
        return LPB_VIDEO_PLAYER_INVALID_ARGUMENT;

    AVFormatContext* fmt = nullptr;
    if (avformat_open_input(&fmt, utf8_path, nullptr, nullptr) < 0 || !fmt)
        return LPB_VIDEO_PLAYER_DECODE_FAILURE;

    AVCodecContext* dec = nullptr;
    AVFrame* frame = nullptr;
    AVPacket* pkt = nullptr;
    SwsContext* sws = nullptr;

    auto cleanup = [&]() {
        if (sws) sws_freeContext(sws);
        if (pkt) av_packet_free(&pkt);
        if (frame) av_frame_free(&frame);
        if (dec) avcodec_free_context(&dec);
        if (fmt) avformat_close_input(&fmt);
    };

    int vidIdx = av_find_best_stream(fmt, AVMEDIA_TYPE_VIDEO, -1, -1, nullptr, 0);
    if (vidIdx < 0 || !fmt->streams[vidIdx]->codecpar ||
        fmt->streams[vidIdx]->codecpar->width <= 0 ||
        fmt->streams[vidIdx]->codecpar->height <= 0 ||
        fmt->streams[vidIdx]->codecpar->codec_id == AV_CODEC_ID_NONE) {
        fmt->probesize = 256 * 1024;
        fmt->max_analyze_duration = 200000;
        if (avformat_find_stream_info(fmt, nullptr) < 0) {
            cleanup();
            return LPB_VIDEO_PLAYER_DECODE_FAILURE;
        }
        vidIdx = av_find_best_stream(fmt, AVMEDIA_TYPE_VIDEO, -1, -1, nullptr, 0);
    }
    if (vidIdx < 0) {
        cleanup();
        return LPB_VIDEO_PLAYER_UNSUPPORTED;
    }
    for (unsigned i = 0; i < fmt->nb_streams; ++i) {
        if (static_cast<int>(i) != vidIdx)
            fmt->streams[i]->discard = AVDISCARD_ALL;
    }
    AVStream* vs = fmt->streams[vidIdx];
    const AVCodec* codec = avcodec_find_decoder(vs->codecpar->codec_id);
    if (!codec) {
        cleanup();
        return LPB_VIDEO_PLAYER_UNSUPPORTED;
    }
    dec = avcodec_alloc_context3(codec);
    if (!dec || avcodec_parameters_to_context(dec, vs->codecpar) < 0) {
        cleanup();
        return LPB_VIDEO_PLAYER_DECODE_FAILURE;
    }
    dec->thread_count = 2;
    if (avcodec_open2(dec, codec, nullptr) < 0) {
        cleanup();
        return LPB_VIDEO_PLAYER_DECODE_FAILURE;
    }

    frame = av_frame_alloc();
    pkt = av_packet_alloc();
    if (!frame || !pkt) {
        cleanup();
        return LPB_VIDEO_PLAYER_INTERNAL_ERROR;
    }

    int rotCw = 0;
    uint32_t reflection = 0;
    lpb::video::extract_stream_orientation(vs, rotCw, reflection);
    const int64_t basePts = ComputeBasePtsInStreamTb(vs);
    const uint32_t limit = max_frames == 0U ? 64U : max_frames;

    if (start_pts_us > 0) {
        const int64_t seekTargetUs = std::max<int64_t>(0, start_pts_us - 50000LL);
        const int64_t seekTs = basePts + av_rescale_q(seekTargetUs, AVRational{1, 1000000}, vs->time_base);
        if (av_seek_frame(fmt, vidIdx, seekTs, AVSEEK_FLAG_BACKWARD) < 0) {
            av_seek_frame(fmt, vidIdx, basePts, AVSEEK_FLAG_BACKWARD);
        }
        avcodec_flush_buffers(dec);
    }

    int cSrcW = 0, cSrcH = 0, cSrcFmt = -1, cDstW = 0, cDstH = 0;
    std::vector<uint8_t> tempScaled;
    std::vector<uint8_t> oriented;
    uint32_t emitted = 0U;
    int32_t decodedIdx = 0;
    bool stop = false;
    bool cbAborted = false;

    const auto handleFrame = [&]() {
        if ((frame->flags & AV_FRAME_FLAG_DISCARD) != 0)
            return;
        const int64_t rawTs = (frame->best_effort_timestamp != AV_NOPTS_VALUE)
            ? frame->best_effort_timestamp
            : frame->pts;
        const int64_t ptsUs = (rawTs != AV_NOPTS_VALUE)
            ? std::max<int64_t>(0, RescaleToUs(rawTs - basePts, vs->time_base))
            : static_cast<int64_t>(decodedIdx) * 33333LL;
        ++decodedIdx;

        if (start_pts_us > 0 && ptsUs + 2000LL < start_pts_us)
            return;
        if (end_pts_us >= 0 && ptsUs > end_pts_us + 2000LL) {
            stop = true;
            return;
        }

        int finalW = 0, finalH = 0;
        if (!ConvertDecodedFrameToOrientedBgra32(
                frame, rotCw, reflection, max_dimension,
                sws, cSrcW, cSrcH, cSrcFmt, cDstW, cDstH,
                tempScaled, oriented, finalW, finalH)) {
            return;
        }

        const int32_t cbRc = callback(
            context,
            emitted,
            ptsUs,
            finalW,
            finalH,
            oriented.data(),
            finalW * 4);
        ++emitted;
        if (cbRc != 0) {
            cbAborted = true;
            stop = true;
        } else if (emitted >= limit) {
            stop = true;
        }
    };

    while (!stop && av_read_frame(fmt, pkt) >= 0) {
        if (pkt->stream_index == vidIdx) {
            if (avcodec_send_packet(dec, pkt) >= 0) {
                while (!stop && avcodec_receive_frame(dec, frame) >= 0) {
                    handleFrame();
                    av_frame_unref(frame);
                }
            }
        }
        av_packet_unref(pkt);
    }

    if (!stop) {
        avcodec_send_packet(dec, nullptr);
        while (!stop && avcodec_receive_frame(dec, frame) >= 0) {
            handleFrame();
            av_frame_unref(frame);
        }
    }

    if (out_emitted_count) *out_emitted_count = emitted;
    cleanup();
    return (cbAborted || emitted > 0U) ? LPB_VIDEO_PLAYER_OK : LPB_VIDEO_PLAYER_DECODE_FAILURE;
}

namespace {

float ReadAudioPeakAcrossChannels(const AVFrame* frame, int sampleIdx, int channels, AVSampleFormat fmt) noexcept {
    float maxAbs = 0.0f;
    const int safeCh = std::clamp(channels, 1, 8);
    const bool planar = av_sample_fmt_is_planar(fmt) != 0;

    for (int ch = 0; ch < safeCh; ++ch) {
        const uint8_t* plane = planar ? frame->data[ch] : frame->data[0];
        if (!plane) continue;
        const size_t idx = planar
            ? static_cast<size_t>(sampleIdx)
            : (static_cast<size_t>(sampleIdx) * static_cast<size_t>(channels) + static_cast<size_t>(ch));

        float v = 0.0f;
        switch (fmt) {
        case AV_SAMPLE_FMT_FLT:
        case AV_SAMPLE_FMT_FLTP:
            v = reinterpret_cast<const float*>(plane)[idx];
            break;
        case AV_SAMPLE_FMT_S16:
        case AV_SAMPLE_FMT_S16P:
            v = static_cast<float>(reinterpret_cast<const int16_t*>(plane)[idx]) / 32768.0f;
            break;
        case AV_SAMPLE_FMT_S32:
        case AV_SAMPLE_FMT_S32P:
            v = static_cast<float>(static_cast<double>(reinterpret_cast<const int32_t*>(plane)[idx]) / 2147483648.0);
            break;
        case AV_SAMPLE_FMT_DBL:
        case AV_SAMPLE_FMT_DBLP:
            v = static_cast<float>(reinterpret_cast<const double*>(plane)[idx]);
            break;
        case AV_SAMPLE_FMT_U8:
        case AV_SAMPLE_FMT_U8P:
            v = (static_cast<float>(plane[idx]) - 128.0f) / 128.0f;
            break;
        default:
            v = 0.0f;
            break;
        }
        const float a = std::isfinite(v) ? std::fabs(v) : 0.0f;
        if (a > maxAbs) maxAbs = a;
    }
    return maxAbs;
}

struct ProbedPacketEntry {
    int64_t ptsUs = 0;
    uint8_t isKey = 0;
};

} // namespace

LPB_VIDEO_PLAYER_EXPORT int32_t LPB_VIDEO_PLAYER_CALL lpb_video_extract_waveform_v1(
    const char* utf8_path,
    uint32_t bucket_count,
    float* out_peaks,
    uint32_t* out_count,
    int32_t* out_waveform_status) {
    if (out_count) *out_count = 0U;
    if (out_waveform_status) *out_waveform_status = LPB_VIDEO_WAVEFORM_ERROR;

    if (!utf8_path || utf8_path[0] == '\0' || bucket_count == 0U || bucket_count > 2048U ||
        !out_peaks || !out_count || !out_waveform_status) {
        return LPB_VIDEO_PLAYER_INVALID_ARGUMENT;
    }

    AVFormatContext* fmt = nullptr;
    if (avformat_open_input(&fmt, utf8_path, nullptr, nullptr) < 0 || !fmt) {
        return LPB_VIDEO_PLAYER_DECODE_FAILURE;
    }

    AVCodecContext* adec = nullptr;
    AVFrame* frame = nullptr;
    AVPacket* pkt = nullptr;

    auto cleanup = [&]() {
        if (pkt) av_packet_free(&pkt);
        if (frame) av_frame_free(&frame);
        if (adec) avcodec_free_context(&adec);
        if (fmt) avformat_close_input(&fmt);
    };

    const AVCodec* acodec = nullptr;
    int audIdx = av_find_best_stream(fmt, AVMEDIA_TYPE_AUDIO, -1, -1, &acodec, 0);
    if (audIdx < 0 || !acodec || !fmt->streams[audIdx]->codecpar ||
        fmt->streams[audIdx]->codecpar->codec_id == AV_CODEC_ID_NONE) {
        fmt->probesize = 256 * 1024;
        fmt->max_analyze_duration = 200000;
        if (avformat_find_stream_info(fmt, nullptr) >= 0) {
            acodec = nullptr;
            audIdx = av_find_best_stream(fmt, AVMEDIA_TYPE_AUDIO, -1, -1, &acodec, 0);
        }
    }

    if (audIdx < 0) {
        *out_waveform_status = LPB_VIDEO_WAVEFORM_NO_AUDIO;
        cleanup();
        return LPB_VIDEO_PLAYER_OK;
    }
    if (!acodec) {
        acodec = avcodec_find_decoder(fmt->streams[audIdx]->codecpar->codec_id);
    }
    if (!acodec) {
        *out_waveform_status = LPB_VIDEO_WAVEFORM_ERROR;
        cleanup();
        return LPB_VIDEO_PLAYER_UNSUPPORTED;
    }

    for (unsigned i = 0; i < fmt->nb_streams; ++i) {
        if (static_cast<int>(i) != audIdx)
            fmt->streams[i]->discard = AVDISCARD_ALL;
    }

    adec = avcodec_alloc_context3(acodec);
    if (!adec || avcodec_parameters_to_context(adec, fmt->streams[audIdx]->codecpar) < 0 ||
        avcodec_open2(adec, acodec, nullptr) < 0) {
        *out_waveform_status = LPB_VIDEO_WAVEFORM_ERROR;
        cleanup();
        return LPB_VIDEO_PLAYER_DECODE_FAILURE;
    }

    frame = av_frame_alloc();
    pkt = av_packet_alloc();
    if (!frame || !pkt) {
        cleanup();
        return LPB_VIDEO_PLAYER_INTERNAL_ERROR;
    }

    std::vector<float> blockPeaks;
    blockPeaks.reserve(1024U);
    float globalMax = 0.0f;
    float curBlockMax = 0.0f;
    size_t curBlockFrames = 0U;
    constexpr size_t kFramesPerBlock = 256U;
    constexpr size_t kMaxBlocks = 200000U;

    const auto consumeFrame = [&]() {
        const int nb = frame->nb_samples;
        if (nb <= 0) return;
        const int ch = frame->ch_layout.nb_channels > 0 ? frame->ch_layout.nb_channels : 1;
        const auto sfmt = static_cast<AVSampleFormat>(frame->format);
        for (int s = 0; s < nb; ++s) {
            const float peak = ReadAudioPeakAcrossChannels(frame, s, ch, sfmt);
            if (peak > curBlockMax) curBlockMax = peak;
            if (peak > globalMax) globalMax = peak;
            if (++curBlockFrames >= kFramesPerBlock) {
                if (blockPeaks.size() < kMaxBlocks)
                    blockPeaks.push_back(curBlockMax);
                curBlockMax = 0.0f;
                curBlockFrames = 0U;
            }
        }
    };

    while (blockPeaks.size() < kMaxBlocks && av_read_frame(fmt, pkt) >= 0) {
        if (pkt->stream_index == audIdx) {
            if (avcodec_send_packet(adec, pkt) >= 0) {
                while (avcodec_receive_frame(adec, frame) >= 0) {
                    consumeFrame();
                    av_frame_unref(frame);
                }
            }
        }
        av_packet_unref(pkt);
    }

    if (blockPeaks.size() < kMaxBlocks) {
        avcodec_send_packet(adec, nullptr);
        while (avcodec_receive_frame(adec, frame) >= 0) {
            consumeFrame();
            av_frame_unref(frame);
        }
    }
    if (curBlockFrames > 0U && blockPeaks.size() < kMaxBlocks) {
        blockPeaks.push_back(curBlockMax);
    }

    if (blockPeaks.empty() || globalMax <= 1e-6f) {
        for (uint32_t b = 0U; b < bucket_count; ++b)
            out_peaks[b] = 0.0f;
        *out_count = bucket_count;
        *out_waveform_status = LPB_VIDEO_WAVEFORM_SILENT;
        cleanup();
        return LPB_VIDEO_PLAYER_OK;
    }

    const size_t blockCount = blockPeaks.size();
    for (uint32_t bucket = 0U; bucket < bucket_count; ++bucket) {
        float peak = 0.0f;
        if (blockCount < static_cast<size_t>(bucket_count)) {
            const size_t srcIdx = std::min(
                blockCount - 1U,
                (static_cast<size_t>(bucket) * blockCount) / static_cast<size_t>(bucket_count));
            peak = blockPeaks[srcIdx];
        } else {
            const size_t startIdx = (static_cast<size_t>(bucket) * blockCount) / static_cast<size_t>(bucket_count);
            const size_t endIdx = std::max(
                startIdx + 1U,
                std::min(blockCount, ((static_cast<size_t>(bucket) + 1U) * blockCount) / static_cast<size_t>(bucket_count)));
            for (size_t j = startIdx; j < endIdx; ++j) {
                if (blockPeaks[j] > peak) peak = blockPeaks[j];
            }
        }
        const float normalized = std::clamp(peak / globalMax, 0.0f, 1.0f);
        out_peaks[bucket] = normalized > 0.0f ? std::pow(normalized, 0.75f) : 0.0f;
    }

    *out_count = bucket_count;
    *out_waveform_status = LPB_VIDEO_WAVEFORM_OK;
    cleanup();
    return LPB_VIDEO_PLAYER_OK;
}

} // extern "C"

struct lpb_video_frame_session_handle {
    std::mutex mutex;
    AVFormatContext* fmt = nullptr;
    AVCodecContext* dec = nullptr;
    const AVCodec* codec = nullptr;
    AVStream* vs = nullptr;
    int vid_idx = -1;
    int rot_cw = 0;
    uint32_t reflection = 0;
    int64_t base_pts = 0;
    lpb_video_frame_probe_v1 probe{};
    std::vector<int64_t> frame_pts_us;
    std::vector<uint8_t> frame_is_key;
    std::vector<int64_t> keyframe_pts_us;

    HMODULE d3d11_mod = nullptr;
    ComPtr<ID3D11Device> d3d_dev;
    ComPtr<ID3D11DeviceContext> d3d_ctx;
    ComPtr<ID3D11VideoDevice> d3d_vdev;
    ComPtr<ID3D11VideoContext> d3d_vctx;
    D3D11DeviceLockContext d3d_lock;
    AVBufferRef* hw_device_ctx = nullptr;
    bool using_hw_decode = false;

    AVPacket* pkt = nullptr;
    AVFrame* work_frame = nullptr;
    AVFrame* cached_frame = nullptr;
    int64_t cached_pts_us = -1;
    AVFrame* lookahead_frame = nullptr;
    int64_t lookahead_pts_us = -1;

    bool cursor_valid = false;
    bool demux_eof = false;
    bool decoder_eof = false;
    int64_t cursor_pts_us = -1;
    int32_t decoded_counter = 0;

    SwsContext* sws = nullptr;
    int c_src_w = 0;
    int c_src_h = 0;
    int c_src_fmt = -1;
    int c_dst_w = 0;
    int c_dst_h = 0;
    std::vector<uint8_t> temp_scaled;
    std::vector<uint8_t> oriented;

    bool InitSessionHwContext() noexcept {
        d3d11_mod = LoadLibraryExW(L"d3d11.dll", nullptr, LOAD_LIBRARY_SEARCH_SYSTEM32);
        if (!d3d11_mod) return false;

        auto pCreateDevice = reinterpret_cast<PFN_D3D11CreateDevice>(
            GetProcAddress(d3d11_mod, "D3D11CreateDevice"));
        if (!pCreateDevice) return false;

        static constexpr std::array<D3D_FEATURE_LEVEL, 4> kLevels = {
            D3D_FEATURE_LEVEL_11_1, D3D_FEATURE_LEVEL_11_0, D3D_FEATURE_LEVEL_10_1, D3D_FEATURE_LEVEL_10_0
        };
        HRESULT hr = pCreateDevice(
            nullptr, D3D_DRIVER_TYPE_HARDWARE, nullptr,
            D3D11_CREATE_DEVICE_BGRA_SUPPORT | D3D11_CREATE_DEVICE_VIDEO_SUPPORT,
            kLevels.data(), static_cast<UINT>(kLevels.size()), D3D11_SDK_VERSION,
            d3d_dev.put(), nullptr, d3d_ctx.put());
        if (FAILED(hr) || !d3d_dev || !d3d_ctx)
            return false;

        ComPtr<ID3D10Multithread> mt;
        if (SUCCEEDED(d3d_dev->QueryInterface(__uuidof(ID3D10Multithread), reinterpret_cast<void**>(mt.put())))) {
            mt->SetMultithreadProtected(TRUE);
        }

        d3d_dev->QueryInterface(__uuidof(ID3D11VideoDevice), reinterpret_cast<void**>(d3d_vdev.put()));
        d3d_ctx->QueryInterface(__uuidof(ID3D11VideoContext), reinterpret_cast<void**>(d3d_vctx.put()));
        if (!d3d_vdev || !d3d_vctx)
            return false;

        hw_device_ctx = av_hwdevice_ctx_alloc(AV_HWDEVICE_TYPE_D3D11VA);
        if (!hw_device_ctx)
            return false;

        auto* hwDevCtx = reinterpret_cast<AVHWDeviceContext*>(hw_device_ctx->data);
        auto* d3d11Hw = reinterpret_cast<AVD3D11VADeviceContext*>(hwDevCtx->hwctx);
        d3d_dev->AddRef();
        d3d_ctx->AddRef();
        d3d_vdev->AddRef();
        d3d_vctx->AddRef();
        d3d11Hw->device = d3d_dev.get();
        d3d11Hw->device_context = d3d_ctx.get();
        d3d11Hw->video_device = d3d_vdev.get();
        d3d11Hw->video_context = d3d_vctx.get();
        d3d11Hw->lock = D3D11LockCallback;
        d3d11Hw->unlock = D3D11UnlockCallback;
        d3d11Hw->lock_ctx = &d3d_lock;
        if (av_hwdevice_ctx_init(hw_device_ctx) < 0) {
            av_buffer_unref(&hw_device_ctx);
            return false;
        }
        return true;
    }

    bool OpenDecoderLocked(bool allowHw) noexcept {
        if (dec) avcodec_free_context(&dec);
        using_hw_decode = false;
        if (!codec || !vs) return false;

        dec = avcodec_alloc_context3(codec);
        if (!dec || avcodec_parameters_to_context(dec, vs->codecpar) < 0) {
            if (dec) avcodec_free_context(&dec);
            return false;
        }

        if (allowHw && !IsForceSoftwareDecodeRequested() && CodecSupportsD3d11Va(codec)) {
            if (hw_device_ctx || InitSessionHwContext()) {
                dec->hw_device_ctx = av_buffer_ref(hw_device_ctx);
                dec->extra_hw_frames = 4;
                if (avcodec_open2(dec, codec, nullptr) >= 0) {
                    using_hw_decode = true;
                    return true;
                }
            }
            if (dec) avcodec_free_context(&dec);
            dec = avcodec_alloc_context3(codec);
            if (!dec || avcodec_parameters_to_context(dec, vs->codecpar) < 0) {
                if (dec) avcodec_free_context(&dec);
                return false;
            }
        }

        dec->thread_type = FF_THREAD_SLICE;
        dec->thread_count = std::clamp<int>(static_cast<int>(std::thread::hardware_concurrency()), 2, 6);
        if (avcodec_open2(dec, codec, nullptr) < 0) {
            avcodec_free_context(&dec);
            return false;
        }
        return true;
    }

    ~lpb_video_frame_session_handle() {
        if (sws) sws_freeContext(sws);
        if (lookahead_frame) av_frame_free(&lookahead_frame);
        if (cached_frame) av_frame_free(&cached_frame);
        if (work_frame) av_frame_free(&work_frame);
        if (pkt) av_packet_free(&pkt);
        if (dec) avcodec_free_context(&dec);
        if (fmt) avformat_close_input(&fmt);
        if (hw_device_ctx) av_buffer_unref(&hw_device_ctx);
        d3d_vctx.reset();
        d3d_vdev.reset();
        d3d_ctx.reset();
        d3d_dev.reset();
        if (d3d11_mod) FreeLibrary(d3d11_mod);
    }

    int64_t FindPrecedingKeyframeUs(int64_t targetPtsUs) const noexcept {
        if (keyframe_pts_us.empty())
            return 0;
        auto it = std::upper_bound(keyframe_pts_us.begin(), keyframe_pts_us.end(), targetPtsUs);
        if (it == keyframe_pts_us.begin())
            return keyframe_pts_us.front();
        --it;
        return *it;
    }

    int32_t DecodeToTargetLocked(
        int64_t targetPtsUs,
        bool isFirstFrameFast,
        const int32_t* cancelFlag,
        bool allowHwRetry = true) noexcept {
        if (IsCancelFlagSet(cancelFlag))
            return LPB_VIDEO_PLAYER_CANCELLED;
        if (!fmt || !dec || !vs || !pkt || !work_frame)
            return LPB_VIDEO_PLAYER_INTERNAL_ERROR;

        const int64_t target = std::max<int64_t>(0, targetPtsUs);
        if (cached_frame && cached_pts_us >= 0) {
            if ((isFirstFrameFast && cached_pts_us <= 40000LL && target == 0) ||
                std::abs(cached_pts_us - target) <= 1500LL) {
                return LPB_VIDEO_PLAYER_OK;
            }
        }

        const int64_t kfPtsUs = FindPrecedingKeyframeUs(target);
        const int64_t effectiveFloorUs = (cached_frame && cached_pts_us >= 0)
            ? std::min(cached_pts_us, cursor_pts_us >= 0 ? cursor_pts_us : cached_pts_us)
            : cursor_pts_us;
        const bool sameGopForward =
            cursor_valid &&
            (!decoder_eof || (lookahead_frame && lookahead_pts_us >= 0)) &&
            effectiveFloorUs >= 0 &&
            target + 4000LL >= effectiveFloorUs &&
            (kfPtsUs <= std::max(cursor_pts_us, effectiveFloorUs) + 4000LL || (target - effectiveFloorUs) <= 180000LL);

        if (!sameGopForward) {
            if (lookahead_frame) {
                av_frame_free(&lookahead_frame);
            }
            lookahead_pts_us = -1;

            const int64_t seekTargetUs = isFirstFrameFast
                ? 0LL
                : (kfPtsUs > 0 ? kfPtsUs + 1000LL : std::max<int64_t>(0, target - 35000LL));
            const int64_t seekTs = base_pts + av_rescale_q(seekTargetUs, AVRational{1, 1000000}, vs->time_base);
            if (av_seek_frame(fmt, vid_idx, seekTs, AVSEEK_FLAG_BACKWARD) < 0) {
                av_seek_frame(fmt, vid_idx, base_pts, AVSEEK_FLAG_BACKWARD);
            }
            avcodec_flush_buffers(dec);
            cursor_valid = true;
            demux_eof = false;
            decoder_eof = false;
            cursor_pts_us = -1;
            decoded_counter = 0;
        }

        AVFrame* bestFrame = nullptr;
        int64_t bestPtsUs = 0;
        int64_t bestDiff = (std::numeric_limits<int64_t>::max)();

        if (sameGopForward && cached_frame && cached_pts_us >= 0) {
            bestFrame = av_frame_clone(cached_frame);
            if (bestFrame) {
                bestPtsUs = cached_pts_us;
                bestDiff = std::abs(target - cached_pts_us);
            }
        }

        bool done = false;
        if (sameGopForward && lookahead_frame && lookahead_pts_us >= 0) {
            const int64_t laDiff = std::abs(lookahead_pts_us - target);
            if (!bestFrame || laDiff <= bestDiff) {
                if (bestFrame) av_frame_free(&bestFrame);
                bestFrame = lookahead_frame;
                bestPtsUs = lookahead_pts_us;
                bestDiff = laDiff;
                lookahead_frame = nullptr;
                lookahead_pts_us = -1;
                if (bestPtsUs >= target - 4000LL) {
                    done = true;
                }
            } else if (lookahead_pts_us >= target - 1000LL) {
                // cached_frame is closer to target than lookahead_frame; preserve lookahead_frame for next call!
                done = true;
            }
        }

        bool cancelled = false;
        bool usedNonRefSkip = false;
        int64_t approxCursorUs = cursor_pts_us >= 0 ? cursor_pts_us : kfPtsUs;
        dec->skip_frame = (!done && !using_hw_decode && !isFirstFrameFast && target > approxCursorUs + 140000LL)
            ? AVDISCARD_NONREF
            : AVDISCARD_DEFAULT;
        if (dec->skip_frame != AVDISCARD_DEFAULT)
            usedNonRefSkip = true;

        const auto inspectDecoded = [&]() {
            if ((work_frame->flags & AV_FRAME_FLAG_DISCARD) != 0)
                return;
            const int64_t rawTs = (work_frame->best_effort_timestamp != AV_NOPTS_VALUE)
                ? work_frame->best_effort_timestamp
                : work_frame->pts;
            const int64_t ptsUs = (rawTs != AV_NOPTS_VALUE)
                ? std::max<int64_t>(0, RescaleToUs(rawTs - base_pts, vs->time_base))
                : static_cast<int64_t>(decoded_counter) * 33333LL;
            ++decoded_counter;
            cursor_pts_us = ptsUs;

            if (dec->skip_frame != AVDISCARD_DEFAULT && ptsUs + 140000LL >= target) {
                dec->skip_frame = AVDISCARD_DEFAULT;
            }

            if (isFirstFrameFast) {
                if (bestFrame) av_frame_free(&bestFrame);
                bestFrame = av_frame_clone(work_frame);
                bestPtsUs = ptsUs;
                bestDiff = 0;
                done = true;
                return;
            }

            const int64_t diff = std::abs(ptsUs - target);
            if (!bestFrame || diff <= bestDiff) {
                if (bestFrame) av_frame_free(&bestFrame);
                bestFrame = av_frame_clone(work_frame);
                bestPtsUs = ptsUs;
                bestDiff = diff;
                if (ptsUs >= target - 4000LL) {
                    done = true;
                }
            } else if (ptsUs >= target - 1000LL) {
                // work_frame stepped one frame past target; retain it in lookahead_frame so the next frame index hits in 0ms!
                if (lookahead_frame) av_frame_free(&lookahead_frame);
                lookahead_frame = av_frame_clone(work_frame);
                lookahead_pts_us = lookahead_frame ? ptsUs : -1;
                done = true;
            }
        };

        while (!done) {
            if (IsCancelFlagSet(cancelFlag)) {
                cancelled = true;
                break;
            }

            // 1. Always drain any frames already ready in the decoder (including progressive EOF drain) BEFORE demuxing.
            bool drainedAny = false;
            int recvRc = 0;
            while (!done && (recvRc = avcodec_receive_frame(dec, work_frame)) >= 0) {
                drainedAny = true;
                inspectDecoded();
                av_frame_unref(work_frame);
            }
            if (done) {
                break;
            }
            if (recvRc == AVERROR_EOF || (demux_eof && !drainedAny && recvRc != AVERROR(EAGAIN))) {
                decoder_eof = true;
                break;
            }
            if (demux_eof && recvRc == AVERROR(EAGAIN)) {
                decoder_eof = true;
                break;
            }

            const int readRc = av_read_frame(fmt, pkt);
            if (readRc < 0) {
                demux_eof = true;
                dec->skip_frame = AVDISCARD_DEFAULT;
                avcodec_send_packet(dec, nullptr);
                continue;
            }

            if (pkt->stream_index == vid_idx) {
                if (dec->skip_frame != AVDISCARD_DEFAULT) {
                    const int64_t pTs = (pkt->pts != AV_NOPTS_VALUE) ? pkt->pts : pkt->dts;
                    if (pTs != AV_NOPTS_VALUE) {
                        const int64_t pUs = std::max<int64_t>(0, RescaleToUs(pTs - base_pts, vs->time_base));
                        if (pUs + 140000LL >= target) {
                            dec->skip_frame = AVDISCARD_DEFAULT;
                        }
                    }
                }
                avcodec_send_packet(dec, pkt);
            }
            av_packet_unref(pkt);
        }

        const bool abortedDuringSkip = cancelled && (dec->skip_frame != AVDISCARD_DEFAULT || usedNonRefSkip);
        dec->skip_frame = AVDISCARD_DEFAULT;
        if (abortedDuringSkip) {
            cursor_valid = false;
        }

        if (cancelled) {
            if (bestFrame) av_frame_free(&bestFrame);
            return LPB_VIDEO_PLAYER_CANCELLED;
        }
        if (!bestFrame) {
            if (using_hw_decode && allowHwRetry && OpenDecoderLocked(false)) {
                cursor_valid = false;
                return DecodeToTargetLocked(targetPtsUs, isFirstFrameFast, cancelFlag, false);
            }
            return LPB_VIDEO_PLAYER_DECODE_FAILURE;
        }

        if (bestFrame->format == AV_PIX_FMT_D3D11) {
            AVFrame* swFrame = av_frame_alloc();
            if (!swFrame) {
                av_frame_free(&bestFrame);
                return LPB_VIDEO_PLAYER_INTERNAL_ERROR;
            }
            if (av_hwframe_transfer_data(swFrame, bestFrame, 0) < 0) {
                av_frame_free(&swFrame);
                av_frame_free(&bestFrame);
                if (using_hw_decode && allowHwRetry && OpenDecoderLocked(false)) {
                    cursor_valid = false;
                    return DecodeToTargetLocked(targetPtsUs, isFirstFrameFast, cancelFlag, false);
                }
                return LPB_VIDEO_PLAYER_DECODE_FAILURE;
            }
            av_frame_copy_props(swFrame, bestFrame);
            av_frame_free(&bestFrame);
            bestFrame = swFrame;
        }

        if (cached_frame) av_frame_free(&cached_frame);
        cached_frame = bestFrame;
        cached_pts_us = bestPtsUs;
        return LPB_VIDEO_PLAYER_OK;
    }
};

extern "C" {

LPB_VIDEO_PLAYER_EXPORT int32_t LPB_VIDEO_PLAYER_CALL lpb_video_frame_session_open(
    const char* utf8_path,
    lpb_video_frame_probe_v1* out_probe,
    lpb_video_frame_session_handle** out_session) {
    if (out_session) *out_session = nullptr;
    if (!utf8_path || utf8_path[0] == '\0' || !out_probe || !out_session ||
        out_probe->struct_size < sizeof(lpb_video_frame_probe_v1)) {
        return LPB_VIDEO_PLAYER_INVALID_ARGUMENT;
    }

    const uint32_t declaredSize = out_probe->struct_size;
    std::memset(out_probe, 0, declaredSize);
    out_probe->struct_size = declaredSize;

    auto sess = std::make_unique<lpb_video_frame_session_handle>();
    if (avformat_open_input(&sess->fmt, utf8_path, nullptr, nullptr) < 0 || !sess->fmt) {
        return LPB_VIDEO_PLAYER_DECODE_FAILURE;
    }

    int vidIdx = av_find_best_stream(sess->fmt, AVMEDIA_TYPE_VIDEO, -1, -1, nullptr, 0);
    if (vidIdx < 0 || !sess->fmt->streams[vidIdx]->codecpar ||
        sess->fmt->streams[vidIdx]->codecpar->width <= 0 ||
        sess->fmt->streams[vidIdx]->codecpar->height <= 0 ||
        sess->fmt->streams[vidIdx]->codecpar->codec_id == AV_CODEC_ID_NONE) {
        sess->fmt->probesize = 256 * 1024;
        sess->fmt->max_analyze_duration = 200000;
        if (avformat_find_stream_info(sess->fmt, nullptr) < 0) {
            return LPB_VIDEO_PLAYER_DECODE_FAILURE;
        }
        vidIdx = av_find_best_stream(sess->fmt, AVMEDIA_TYPE_VIDEO, -1, -1, nullptr, 0);
    }
    if (vidIdx < 0) {
        return LPB_VIDEO_PLAYER_UNSUPPORTED;
    }

    const int audIdx = av_find_best_stream(sess->fmt, AVMEDIA_TYPE_AUDIO, -1, -1, nullptr, 0);
    for (unsigned i = 0; i < sess->fmt->nb_streams; ++i) {
        if (static_cast<int>(i) != vidIdx)
            sess->fmt->streams[i]->discard = AVDISCARD_ALL;
    }

    AVStream* vs = sess->fmt->streams[vidIdx];
    if (!vs || !vs->codecpar || vs->codecpar->width <= 0 || vs->codecpar->height <= 0 ||
        vs->time_base.num <= 0 || vs->time_base.den <= 0) {
        return LPB_VIDEO_PLAYER_UNSUPPORTED;
    }

    const AVCodec* codec = avcodec_find_decoder(vs->codecpar->codec_id);
    if (!codec) {
        return LPB_VIDEO_PLAYER_UNSUPPORTED;
    }

    sess->vid_idx = vidIdx;
    sess->vs = vs;
    sess->codec = codec;
    lpb::video::extract_stream_orientation(vs, sess->rot_cw, sess->reflection);
    sess->base_pts = ComputeBasePtsInStreamTb(vs);

    const bool swapDims = (sess->rot_cw == 90 || sess->rot_cw == 270);
    sess->probe.struct_size = sizeof(lpb_video_frame_probe_v1);
    sess->probe.display_width = swapDims ? vs->codecpar->height : vs->codecpar->width;
    sess->probe.display_height = swapDims ? vs->codecpar->width : vs->codecpar->height;
    sess->probe.rotation_degrees = sess->rot_cw;
    sess->probe.has_audio = audIdx >= 0 ? 1 : 0;

    const AVColorTransferCharacteristic trc = vs->codecpar->color_trc;
    sess->probe.is_hdr = (trc == AVCOL_TRC_ARIB_STD_B67 || trc == AVCOL_TRC_SMPTE2084) ? 1 : 0;

    double fps = 0.0;
    if (vs->avg_frame_rate.num > 0 && vs->avg_frame_rate.den > 0)
        fps = av_q2d(vs->avg_frame_rate);
    else if (vs->r_frame_rate.num > 0 && vs->r_frame_rate.den > 0)
        fps = av_q2d(vs->r_frame_rate);
    const int64_t fallbackStepUs = fps > 0.1 ? static_cast<int64_t>(std::llround(1000000.0 / fps)) : 33333LL;

    sess->pkt = av_packet_alloc();
    sess->work_frame = av_frame_alloc();
    if (!sess->pkt || !sess->work_frame) {
        return LPB_VIDEO_PLAYER_INTERNAL_ERROR;
    }

    struct RawPktInfo { int64_t rawTs; uint8_t isKey; };
    std::vector<RawPktInfo> primaryRaw;
    std::vector<RawPktInfo> fallbackRaw;
    primaryRaw.reserve(240);
    bool hasAnyPts = false;
    bool fallbackHasAnyPts = false;
    int64_t maxRawEnd = (std::numeric_limits<int64_t>::min)();
    int64_t fallbackMaxRawEnd = (std::numeric_limits<int64_t>::min)();
    constexpr size_t kMaxSessionFrames = 36000U;

    while (av_read_frame(sess->fmt, sess->pkt) >= 0) {
        if (sess->pkt->stream_index == vidIdx) {
            const bool isDiscard = (sess->pkt->flags & AV_PKT_FLAG_DISCARD) != 0;
            const uint8_t isKey = (sess->pkt->flags & AV_PKT_FLAG_KEY) != 0 ? 1U : 0U;
            const int64_t ts = (sess->pkt->pts != AV_NOPTS_VALUE) ? sess->pkt->pts : sess->pkt->dts;
            if (ts != AV_NOPTS_VALUE) {
                const int64_t pktEnd = ts + (sess->pkt->duration > 0 ? sess->pkt->duration : 0);
                fallbackHasAnyPts = true;
                fallbackRaw.push_back({ts, isKey});
                if (pktEnd > fallbackMaxRawEnd) fallbackMaxRawEnd = pktEnd;
                if (!isDiscard) {
                    hasAnyPts = true;
                    primaryRaw.push_back({ts, isKey});
                    if (pktEnd > maxRawEnd) maxRawEnd = pktEnd;
                }
            } else {
                fallbackRaw.push_back({AV_NOPTS_VALUE, isKey});
                if (!isDiscard) primaryRaw.push_back({AV_NOPTS_VALUE, isKey});
            }
        }
        av_packet_unref(sess->pkt);
        if (fallbackRaw.size() >= kMaxSessionFrames)
            break;
    }

    if (primaryRaw.empty() && !fallbackRaw.empty()) {
        primaryRaw = std::move(fallbackRaw);
        hasAnyPts = fallbackHasAnyPts;
        maxRawEnd = fallbackMaxRawEnd;
    }
    if (primaryRaw.empty()) {
        return LPB_VIDEO_PLAYER_DECODE_FAILURE;
    }

    std::vector<ProbedPacketEntry> entries;
    entries.reserve(primaryRaw.size());
    int64_t maxEndPts = 0;
    if (hasAnyPts) {
        for (size_t i = 0; i < primaryRaw.size(); ++i) {
            const int64_t us = (primaryRaw[i].rawTs != AV_NOPTS_VALUE)
                ? std::max<int64_t>(0, RescaleToUs(primaryRaw[i].rawTs - sess->base_pts, vs->time_base))
                : static_cast<int64_t>(i) * fallbackStepUs;
            entries.push_back({us, primaryRaw[i].isKey});
        }
        std::stable_sort(entries.begin(), entries.end(), [](const ProbedPacketEntry& a, const ProbedPacketEntry& b) {
            return a.ptsUs < b.ptsUs;
        });
        maxEndPts = std::max<int64_t>(0, RescaleToUs(maxRawEnd - sess->base_pts, vs->time_base));
    } else {
        for (size_t i = 0; i < primaryRaw.size(); ++i) {
            entries.push_back({static_cast<int64_t>(i) * fallbackStepUs, primaryRaw[i].isKey});
        }
        maxEndPts = static_cast<int64_t>(primaryRaw.size()) * fallbackStepUs;
    }

    sess->frame_pts_us.resize(entries.size());
    sess->frame_is_key.resize(entries.size());
    for (size_t i = 0; i < entries.size(); ++i) {
        sess->frame_pts_us[i] = entries[i].ptsUs;
        sess->frame_is_key[i] = entries[i].isKey;
        if (entries[i].isKey != 0U) {
            sess->keyframe_pts_us.push_back(entries[i].ptsUs);
        }
    }

    int64_t containerDurUs = 0;
    if (vs->duration != AV_NOPTS_VALUE && vs->duration > 0)
        containerDurUs = RescaleToUs(vs->duration, vs->time_base);
    else if (sess->fmt->duration != AV_NOPTS_VALUE && sess->fmt->duration > 0)
        containerDurUs = av_rescale_q(sess->fmt->duration, AV_TIME_BASE_Q, AVRational{1, 1000000});

    const int64_t lastFrameUs = sess->frame_pts_us.back();
    int64_t stepUs = fallbackStepUs;
    if (sess->frame_pts_us.size() > 1 && lastFrameUs > 0) {
        stepUs = std::max<int64_t>(1000, lastFrameUs / static_cast<int64_t>(sess->frame_pts_us.size() - 1));
    }
    const int64_t durationUs = std::max({containerDurUs, maxEndPts, lastFrameUs + stepUs});
    if (fps <= 0.1 && durationUs > 0 && sess->frame_pts_us.size() > 1) {
        fps = static_cast<double>(sess->frame_pts_us.size()) / (static_cast<double>(durationUs) / 1000000.0);
    }

    sess->probe.total_frames = static_cast<uint32_t>(sess->frame_pts_us.size());
    sess->probe.duration_us = durationUs;
    sess->probe.fps = fps;

    // Rewind demuxer and open persistent hardware-accelerated (with automatic SW fallback) decoder
    if (av_seek_frame(sess->fmt, vidIdx, sess->base_pts, AVSEEK_FLAG_BACKWARD) < 0) {
        av_seek_frame(sess->fmt, vidIdx, (std::numeric_limits<int64_t>::min)(), AVSEEK_FLAG_BACKWARD);
    }

    if (!sess->OpenDecoderLocked(true)) {
        return LPB_VIDEO_PLAYER_DECODE_FAILURE;
    }
    sess->cursor_valid = true;

    std::memcpy(out_probe, &sess->probe, sizeof(lpb_video_frame_probe_v1));
    out_probe->struct_size = declaredSize;
    *out_session = sess.release();
    return LPB_VIDEO_PLAYER_OK;
}

LPB_VIDEO_PLAYER_EXPORT void LPB_VIDEO_PLAYER_CALL lpb_video_frame_session_destroy(
    lpb_video_frame_session_handle* session) {
    delete session;
}

LPB_VIDEO_PLAYER_EXPORT int32_t LPB_VIDEO_PLAYER_CALL lpb_video_frame_session_get_timestamps(
    lpb_video_frame_session_handle* session,
    int64_t* out_pts_us,
    uint8_t* out_keyframe_flags,
    uint32_t capacity,
    uint32_t* out_count) {
    if (out_count) *out_count = 0U;
    if (!session || !out_count || (capacity > 0U && !out_pts_us)) {
        return LPB_VIDEO_PLAYER_INVALID_ARGUMENT;
    }

    std::lock_guard<std::mutex> lock(session->mutex);
    const uint32_t count = static_cast<uint32_t>(std::min<size_t>(session->frame_pts_us.size(), capacity));
    if (count > 0U) {
        std::memcpy(out_pts_us, session->frame_pts_us.data(), count * sizeof(int64_t));
        if (out_keyframe_flags) {
            std::memcpy(out_keyframe_flags, session->frame_is_key.data(), count * sizeof(uint8_t));
        }
    }
    *out_count = count;
    return LPB_VIDEO_PLAYER_OK;
}

LPB_VIDEO_PLAYER_EXPORT int32_t LPB_VIDEO_PLAYER_CALL lpb_video_frame_session_extract_frame_bgra32(
    lpb_video_frame_session_handle* session,
    int32_t frame_index,
    int64_t target_pts_us,
    uint32_t max_dimension,
    const int32_t* cancel_flag,
    uint8_t* out_bgra,
    uint32_t out_capacity,
    int32_t* out_width,
    int32_t* out_height,
    int64_t* out_selected_pts_us) {
    if (!session || !out_bgra || out_capacity == 0U || !out_width || !out_height) {
        return LPB_VIDEO_PLAYER_INVALID_ARGUMENT;
    }
    *out_width = 0;
    *out_height = 0;
    if (out_selected_pts_us) *out_selected_pts_us = 0;
    if (IsCancelFlagSet(cancel_flag))
        return LPB_VIDEO_PLAYER_CANCELLED;

    std::lock_guard<std::mutex> lock(session->mutex);
    if (session->frame_pts_us.empty())
        return LPB_VIDEO_PLAYER_DECODE_FAILURE;

    int64_t resolvedPts = target_pts_us;
    if (frame_index >= 0 && static_cast<size_t>(frame_index) < session->frame_pts_us.size()) {
        resolvedPts = session->frame_pts_us[static_cast<size_t>(frame_index)];
    }
    const bool isFirst = (frame_index == 0);

    const int32_t decRc = session->DecodeToTargetLocked(resolvedPts, isFirst, cancel_flag);
    if (decRc != LPB_VIDEO_PLAYER_OK)
        return decRc;

    int finalW = 0;
    int finalH = 0;
    if (!ConvertDecodedFrameToOrientedBgra32(
            session->cached_frame, session->rot_cw, session->reflection, max_dimension,
            session->sws, session->c_src_w, session->c_src_h, session->c_src_fmt,
            session->c_dst_w, session->c_dst_h,
            session->temp_scaled, session->oriented, finalW, finalH)) {
        return LPB_VIDEO_PLAYER_DECODE_FAILURE;
    }

    const size_t needed = static_cast<size_t>(finalW) * static_cast<size_t>(finalH) * 4U;
    if (needed > out_capacity) {
        *out_width = finalW;
        *out_height = finalH;
        return LPB_VIDEO_PLAYER_INVALID_ARGUMENT;
    }

    std::memcpy(out_bgra, session->oriented.data(), needed);
    *out_width = finalW;
    *out_height = finalH;
    if (out_selected_pts_us) *out_selected_pts_us = session->cached_pts_us;
    return LPB_VIDEO_PLAYER_OK;
}

LPB_VIDEO_PLAYER_EXPORT int32_t LPB_VIDEO_PLAYER_CALL lpb_video_frame_session_extract_indices_bgra32(
    lpb_video_frame_session_handle* session,
    const int32_t* frame_indices,
    uint32_t index_count,
    uint32_t max_dimension,
    const int32_t* cancel_flag,
    lpb_video_bgra_frame_callback_v1 callback,
    void* context,
    uint32_t* out_emitted_count) {
    if (out_emitted_count) *out_emitted_count = 0U;
    if (!session || !frame_indices || index_count == 0U || !callback) {
        return LPB_VIDEO_PLAYER_INVALID_ARGUMENT;
    }
    if (IsCancelFlagSet(cancel_flag))
        return LPB_VIDEO_PLAYER_CANCELLED;

    std::lock_guard<std::mutex> lock(session->mutex);
    if (session->frame_pts_us.empty())
        return LPB_VIDEO_PLAYER_DECODE_FAILURE;

    uint32_t emitted = 0U;
    for (uint32_t i = 0U; i < index_count; ++i) {
        if (IsCancelFlagSet(cancel_flag)) {
            if (out_emitted_count) *out_emitted_count = emitted;
            return LPB_VIDEO_PLAYER_CANCELLED;
        }

        const int32_t idx = frame_indices[i];
        if (idx < 0 || static_cast<size_t>(idx) >= session->frame_pts_us.size())
            continue;

        const int64_t targetPts = session->frame_pts_us[static_cast<size_t>(idx)];
        const int32_t decRc = session->DecodeToTargetLocked(targetPts, idx == 0, cancel_flag);
        if (decRc == LPB_VIDEO_PLAYER_CANCELLED) {
            if (out_emitted_count) *out_emitted_count = emitted;
            return LPB_VIDEO_PLAYER_CANCELLED;
        }
        if (decRc != LPB_VIDEO_PLAYER_OK)
            continue;

        int finalW = 0;
        int finalH = 0;
        if (!ConvertDecodedFrameToOrientedBgra32(
                session->cached_frame, session->rot_cw, session->reflection, max_dimension,
                session->sws, session->c_src_w, session->c_src_h, session->c_src_fmt,
                session->c_dst_w, session->c_dst_h,
                session->temp_scaled, session->oriented, finalW, finalH)) {
            continue;
        }

        const int32_t cbRc = callback(
            context,
            static_cast<uint32_t>(idx),
            session->cached_pts_us,
            finalW,
            finalH,
            session->oriented.data(),
            finalW * 4);
        ++emitted;
        if (cbRc != 0) {
            if (out_emitted_count) *out_emitted_count = emitted;
            return LPB_VIDEO_PLAYER_CANCELLED;
        }
    }

    if (out_emitted_count) *out_emitted_count = emitted;
    return emitted > 0U ? LPB_VIDEO_PLAYER_OK : LPB_VIDEO_PLAYER_DECODE_FAILURE;
}

} // extern "C"
