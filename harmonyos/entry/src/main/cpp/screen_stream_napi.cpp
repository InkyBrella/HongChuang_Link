/**
 * @file 屏幕投流模块（NAPI 原生实现）。
 * 负责无声屏幕采集与硬件 TSVC 时间分层编码；编码帧封装 32 字节大端媒体头
 * 后回调输出至 ArkTS 层，回调线程遵循零阻塞约束（仅做有界队列投递）；
 * 支持运行中动态旋转与码控调节。
 */
#include <algorithm>
#include <atomic>
#include <chrono>
#include <cstdint>
#include <cstring>
#include <ctime>
#include <deque>
#include <mutex>
#include <string>
#include <thread>
#include <vector>

#define LOG_DOMAIN 0x3200
#define LOG_TAG "HclScreen"

#include <napi/native_api.h>
#include <hilog/log.h>
#include <hitrace/trace.h>
#include <multimedia/player_framework/native_avscreen_capture.h>
#include <multimedia/player_framework/native_avscreen_capture_base.h>
#include <multimedia/player_framework/native_avscreen_capture_errors.h>
#include <multimedia/player_framework/native_avcodec_videoencoder.h>
#include <multimedia/player_framework/native_avcodec_base.h>
#include <multimedia/player_framework/native_avbuffer.h>
#include <multimedia/player_framework/native_avbuffer_info.h>
#include <multimedia/player_framework/native_avformat.h>
#include <multimedia/player_framework/native_avcapability.h>
#include <multimedia/player_framework/native_averrors.h>
#include <native_window/external_window.h>

namespace {

constexpr int32_t MAX_QUEUED_FRAMES = 16;
constexpr size_t FRAME_HEADER_SIZE = 32;
constexpr uint8_t FRAME_MAGIC_0 = 'H';
constexpr uint8_t FRAME_MAGIC_1 = 'L';
constexpr uint8_t FRAME_VERSION = 1;
constexpr uint8_t FLAG_KEY_FRAME = 0x01;
constexpr uint8_t FLAG_CODEC_CONFIG = 0x02;
constexpr uint8_t FLAG_DROPPABLE = 0x04;
constexpr uint8_t FLAG_PRIVACY_MASKED = 0x08;
constexpr int64_t ENCODE_LATENCY_OFFSET_US = 8000;
constexpr int32_t DEFAULT_WIDTH = 720;
constexpr int32_t DEFAULT_HEIGHT = 1280;
constexpr double DEFAULT_FPS = 30.0;
constexpr int64_t DEFAULT_BITRATE = 4000000;
constexpr int32_t KEY_FRAME_INTERVAL_MS = 2000;
constexpr int32_t STATIC_FRAME_REPEAT_AFTER_MS = 250;
constexpr int32_t QP_MAX_LIMIT = 51;

constexpr int32_t ERR_ALREADY_RUNNING = -1;
constexpr int32_t ERR_ENCODER_CREATE = -2;
constexpr int32_t ERR_ENCODER_REGISTER_CALLBACK = -3;
constexpr int32_t ERR_ENCODER_REGISTER_PARAMETER_CALLBACK = -4;
constexpr int32_t ERR_FORMAT_CREATE = -5;
constexpr int32_t ERR_ENCODER_CONFIGURE = -6;
constexpr int32_t ERR_ENCODER_GET_SURFACE = -7;
constexpr int32_t ERR_ENCODER_PREPARE = -8;
constexpr int32_t ERR_ENCODER_START = -9;
constexpr int32_t ERR_CAPTURE_CREATE = -10;
constexpr int32_t ERR_CAPTURE_SET_CALLBACKS = -11;
constexpr int32_t ERR_CAPTURE_INIT = -12;
constexpr int32_t ERR_CAPTURE_STRATEGY = -13;
constexpr int32_t ERR_CAPTURE_START = -14;

// 会话生命周期（编码器/采集器/原生窗口指针仅在此锁内变更与销毁）
std::mutex g_sessionMutex;
OH_AVCodec* g_encoder = nullptr;
OH_AVScreenCapture* g_capture = nullptr;
OHNativeWindow* g_surfaceWindow = nullptr;

// 有界帧队列与编码缓存（队列锁内维护）
std::mutex g_queueMutex;
std::deque<std::vector<uint8_t>> g_frameQueue;
std::vector<uint8_t> g_cachedCodecConfig;
uint32_t g_frameSeq = 0;
int64_t g_firstVclPtsUs = -1;
int64_t g_firstVclBaseUnixUs = 0;

// 会话级状态（统计锁内维护）
std::mutex g_statsMutex;
bool g_running = false;
std::string g_captureState = "idle";
std::string g_stopReason = "";
bool g_tsvcSupported = false;
bool g_tsvcActive = false;

// 跨线程无锁状态（采集回调线程/编码回调线程/JS 线程共享）
std::atomic<bool> g_pendingIdr(false);
std::atomic<int32_t> g_pendingQpMin(-1);
std::atomic<bool> g_privacyMasked(false);
std::atomic<int32_t> g_rotation(0);
std::atomic<int32_t> g_degradationLevel(0);
std::atomic<int32_t> g_width(0);
std::atomic<int32_t> g_height(0);
std::atomic<int32_t> g_encodedFrames(0);
std::atomic<int32_t> g_keyFrames(0);
std::atomic<int32_t> g_droppedNativeFrames(0);
std::atomic<int64_t> g_totalBytes(0);
std::atomic<int32_t> g_lastError(0);
std::atomic<uintptr_t> g_sessionGeneration(0);

struct AnnexBInfo {
    bool hasIdr;
    bool hasSps;
    bool hasVcl;
    bool allVclNonRef;
};

int64_t NowUnixUs()
{
    return std::chrono::duration_cast<std::chrono::microseconds>(
        std::chrono::system_clock::now().time_since_epoch()).count();
}

// 单调时钟微秒时间戳：用于识别与 PTS 同源的采集时间基准
int64_t NowMonotonicUs()
{
    struct timespec ts;
    clock_gettime(CLOCK_MONOTONIC, &ts);
    return static_cast<int64_t>(ts.tv_sec) * 1000000LL + static_cast<int64_t>(ts.tv_nsec) / 1000LL;
}

std::string JsonEscape(const std::string& value)
{
    std::string result;
    result.reserve(value.size() + 2);
    for (char c : value) {
        switch (c) {
            case '"':
                result += "\\\"";
                break;
            case '\\':
                result += "\\\\";
                break;
            case '\n':
                result += "\\n";
                break;
            case '\r':
                result += "\\r";
                break;
            case '\t':
                result += "\\t";
                break;
            default:
                if (static_cast<unsigned char>(c) < 0x20) {
                    char buf[8] = {0};
                    std::snprintf(buf, sizeof(buf), "\\u%04x",
                        static_cast<unsigned int>(static_cast<unsigned char>(c)));
                    result += buf;
                } else {
                    result += c;
                }
                break;
        }
    }
    return result;
}

std::string StateCodeName(OH_AVScreenCaptureStateCode code)
{
    switch (code) {
        case OH_SCREEN_CAPTURE_STATE_STARTED:
            return "STARTED";
        case OH_SCREEN_CAPTURE_STATE_CANCELED:
            return "CANCELED";
        case OH_SCREEN_CAPTURE_STATE_STOPPED_BY_USER:
            return "STOPPED_BY_USER";
        case OH_SCREEN_CAPTURE_STATE_INTERRUPTED_BY_OTHER:
            return "INTERRUPTED_BY_OTHER";
        case OH_SCREEN_CAPTURE_STATE_STOPPED_BY_CALL:
            return "STOPPED_BY_CALL";
        case OH_SCREEN_CAPTURE_STATE_MIC_UNAVAILABLE:
            return "MIC_UNAVAILABLE";
        case OH_SCREEN_CAPTURE_STATE_MIC_MUTED_BY_USER:
            return "MIC_MUTED_BY_USER";
        case OH_SCREEN_CAPTURE_STATE_MIC_UNMUTED_BY_USER:
            return "MIC_UNMUTED_BY_USER";
        case OH_SCREEN_CAPTURE_STATE_ENTER_PRIVATE_SCENE:
            return "ENTER_PRIVATE_SCENE";
        case OH_SCREEN_CAPTURE_STATE_EXIT_PRIVATE_SCENE:
            return "EXIT_PRIVATE_SCENE";
        case OH_SCREEN_CAPTURE_STATE_STOPPED_BY_USER_SWITCHES:
            return "STOPPED_BY_USER_SWITCHES";
        default:
            return "unknown";
    }
}

void StoreU16(std::vector<uint8_t>& buffer, size_t offset, uint16_t value)
{
    buffer[offset] = static_cast<uint8_t>(value >> 8);
    buffer[offset + 1] = static_cast<uint8_t>(value & 0xFF);
}

void StoreU32(std::vector<uint8_t>& buffer, size_t offset, uint32_t value)
{
    buffer[offset] = static_cast<uint8_t>(value >> 24);
    buffer[offset + 1] = static_cast<uint8_t>((value >> 16) & 0xFF);
    buffer[offset + 2] = static_cast<uint8_t>((value >> 8) & 0xFF);
    buffer[offset + 3] = static_cast<uint8_t>(value & 0xFF);
}

void StoreU64(std::vector<uint8_t>& buffer, size_t offset, uint64_t value)
{
    for (int i = 0; i < 8; i++) {
        buffer[offset + static_cast<size_t>(7 - i)] = static_cast<uint8_t>((value >> (8 * i)) & 0xFF);
    }
}

// 解析 Annex B 码流，提取 IDR/SPS 存在性与全部 VCL NALU 的参考属性
void ScanAnnexB(const uint8_t* data, size_t size, AnnexBInfo& info)
{
    info.hasIdr = false;
    info.hasSps = false;
    info.hasVcl = false;
    info.allVclNonRef = true;
    if (data == nullptr || size < 4) {
        return;
    }
    size_t i = 0;
    while (i + 3 <= size) {
        if (data[i] == 0x00 && data[i + 1] == 0x00 && data[i + 2] == 0x01) {
            size_t naluHeaderPos = i + 3;
            if (naluHeaderPos >= size) {
                break;
            }
            uint8_t naluHeader = data[naluHeaderPos];
            uint32_t naluType = static_cast<uint32_t>(naluHeader & 0x1F);
            uint32_t nalRefIdc = static_cast<uint32_t>((naluHeader & 0x60) >> 5);
            if (naluType == 5) {
                info.hasIdr = true;
            }
            if (naluType == 7) {
                info.hasSps = true;
            }
            if (naluType >= 1 && naluType <= 5) {
                info.hasVcl = true;
                if (nalRefIdc != 0) {
                    info.allVclNonRef = false;
                }
            }
            i = naluHeaderPos + 1;
            continue;
        }
        ++i;
    }
}

// 调用方必须已持有 g_queueMutex；帧号从 1 递增
void PushFrameLocked(uint8_t flags, int64_t captureTsUs, int64_t encodeDoneTsUs, int32_t temporalLayer,
    const uint8_t* payload, size_t payloadSize)
{
    if (g_frameQueue.size() >= static_cast<size_t>(MAX_QUEUED_FRAMES)) {
        bool removedDroppable = false;
        for (auto it = g_frameQueue.begin(); it != g_frameQueue.end(); ++it) {
            if (it->size() >= FRAME_HEADER_SIZE && ((*it)[3] & FLAG_DROPPABLE) != 0) {
                g_frameQueue.erase(it);
                g_droppedNativeFrames.fetch_add(1);
                removedDroppable = true;
                break;
            }
        }
        if (!removedDroppable) {
            if (!g_frameQueue.empty()) {
                g_frameQueue.pop_front();
            }
            g_pendingIdr.store(true);
            g_droppedNativeFrames.fetch_add(1);
        }
    }
    uint32_t seq = g_frameSeq + 1;
    g_frameSeq = seq;
    std::vector<uint8_t> frame(FRAME_HEADER_SIZE + payloadSize, 0);
    frame[0] = FRAME_MAGIC_0;
    frame[1] = FRAME_MAGIC_1;
    frame[2] = FRAME_VERSION;
    frame[3] = flags;
    StoreU32(frame, 4, seq);
    StoreU64(frame, 8, static_cast<uint64_t>(captureTsUs));
    StoreU64(frame, 16, static_cast<uint64_t>(encodeDoneTsUs));
    StoreU16(frame, 24, static_cast<uint16_t>(g_width.load()));
    StoreU16(frame, 26, static_cast<uint16_t>(g_height.load()));
    StoreU16(frame, 28, static_cast<uint16_t>(g_rotation.load()));
    frame[30] = static_cast<uint8_t>(temporalLayer);
    frame[31] = static_cast<uint8_t>(g_degradationLevel.load());
    if (payload != nullptr && payloadSize > 0) {
        std::memcpy(frame.data() + FRAME_HEADER_SIZE, payload, payloadSize);
    }
    g_frameQueue.push_back(std::move(frame));
}

void ClearFrameQueueLocked()
{
    for (auto it = g_frameQueue.begin(); it != g_frameQueue.end(); ++it) {
        std::fill(it->begin(), it->end(), 0);
    }
    g_frameQueue.clear();
    std::fill(g_cachedCodecConfig.begin(), g_cachedCodecConfig.end(), 0);
    g_cachedCodecConfig.clear();
    g_frameSeq = 0;
    g_firstVclPtsUs = -1;
    g_firstVclBaseUnixUs = 0;
}

std::string BuildStatsJson()
{
    int32_t queuedFrames = 0;
    {
        std::lock_guard<std::mutex> lock(g_queueMutex);
        queuedFrames = static_cast<int32_t>(g_frameQueue.size());
    }
    bool running = false;
    bool tsvcActive = false;
    std::string captureState;
    std::string stopReason;
    {
        std::lock_guard<std::mutex> lock(g_statsMutex);
        running = g_running;
        captureState = g_captureState;
        stopReason = g_stopReason;
        tsvcActive = g_tsvcActive;
    }
    std::string json = "{";
    json += "\"running\":";
    json += running ? "true" : "false";
    json += ",\"captureState\":\"";
    json += JsonEscape(captureState);
    json += "\",\"stopReason\":\"";
    json += JsonEscape(stopReason);
    json += "\",\"privacyMasked\":";
    json += g_privacyMasked.load() ? "true" : "false";
    json += ",\"width\":";
    json += std::to_string(g_width.load());
    json += ",\"height\":";
    json += std::to_string(g_height.load());
    json += ",\"rotation\":";
    json += std::to_string(g_rotation.load());
    json += ",\"tsvcActive\":";
    json += tsvcActive ? "true" : "false";
    json += ",\"degradationLevel\":";
    json += std::to_string(g_degradationLevel.load());
    json += ",\"encodedFrames\":";
    json += std::to_string(g_encodedFrames.load());
    json += ",\"keyFrames\":";
    json += std::to_string(g_keyFrames.load());
    json += ",\"droppedNativeFrames\":";
    json += std::to_string(g_droppedNativeFrames.load());
    json += ",\"queuedFrames\":";
    json += std::to_string(queuedFrames);
    json += ",\"totalBytes\":";
    json += std::to_string(g_totalBytes.load());
    json += ",\"lastError\":";
    json += std::to_string(g_lastError.load());
    json += "}";
    return json;
}

// 调用方必须已持有 g_sessionMutex
void CleanupSessionLocked()
{
    // 先推进会话代际，确保退出期间收到的旧回调与延迟清理线程自动失效，不误伤后续新会话
    g_sessionGeneration.fetch_add(1);
    if (g_capture != nullptr) {
        OH_AVScreenCapture_StopScreenCapture(g_capture);
        OH_AVScreenCapture_Release(g_capture);
        g_capture = nullptr;
    }
    if (g_encoder != nullptr) {
        OH_VideoEncoder_Stop(g_encoder);
    }
    if (g_surfaceWindow != nullptr) {
        OH_NativeWindow_DestroyNativeWindow(g_surfaceWindow);
        g_surfaceWindow = nullptr;
    }
    if (g_encoder != nullptr) {
        OH_VideoEncoder_Destroy(g_encoder);
        g_encoder = nullptr;
    }
    {
        std::lock_guard<std::mutex> lock(g_queueMutex);
        ClearFrameQueueLocked();
    }
    {
        std::lock_guard<std::mutex> lock(g_statsMutex);
        g_running = false;
        if (g_captureState == "streaming" || g_captureState == "starting") {
            g_captureState = "stopped";
        }
    }
}

// 分离线程延迟清理：采集回调线程严禁同步 Stop/Release，否则死锁；
// 携带会话代际校验，防止 50ms 内快速重启后的新会话被旧回调误杀
void AsyncCleanup(uintptr_t expectedGeneration)
{
    std::thread([expectedGeneration]() {
        std::this_thread::sleep_for(std::chrono::milliseconds(50));
        std::lock_guard<std::mutex> lock(g_sessionMutex);
        if (g_sessionGeneration.load() != expectedGeneration) {
            return;
        }
        CleanupSessionLocked();
    }).detach();
}

// 调用方必须已持有 g_sessionMutex
int32_t FailStart(int32_t errorCode, const char* reason)
{
    g_lastError.store(errorCode);
    OH_LOG_ERROR(LOG_APP, "startCapture failed: %{public}s (%{public}d)", reason, errorCode);
    CleanupSessionLocked();
    return errorCode;
}

void OnEncoderError(OH_AVCodec* codec, int32_t errorCode, void* userData)
{
    uintptr_t callbackGen = reinterpret_cast<uintptr_t>(userData);
    if (callbackGen != 0 && callbackGen != g_sessionGeneration.load()) {
        return;
    }
    g_lastError.store(errorCode);
    OH_LOG_ERROR(LOG_APP, "encoder error %{public}d", errorCode);
    {
        std::lock_guard<std::mutex> lock(g_statsMutex);
        if (g_stopReason.empty()) {
            g_stopReason = "encoder_error_" + std::to_string(errorCode);
        }
        g_captureState = "stopped";
    }
    AsyncCleanup(callbackGen != 0 ? callbackGen : g_sessionGeneration.load());
}

void OnEncoderStreamChanged(OH_AVCodec* codec, OH_AVFormat* format, void* userData) {}

void OnEncoderNeedInputBuffer(OH_AVCodec* codec, uint32_t index, OH_AVBuffer* buffer, void* userData) {}

// 每帧输入参数回调：无锁消费 IDR/QP 请求，最后必须无条件立即推送输入参数
void OnNeedInputParameter(OH_AVCodec* codec, uint32_t index, OH_AVFormat* parameter, void* userData)
{
    uintptr_t callbackGen = reinterpret_cast<uintptr_t>(userData);
    if (callbackGen == 0 || callbackGen == g_sessionGeneration.load()) {
        bool needIdr = g_pendingIdr.exchange(false);
        int32_t qpMin = g_pendingQpMin.exchange(-1);
        if (needIdr) {
            OH_AVFormat_SetIntValue(parameter, OH_MD_KEY_REQUEST_I_FRAME, 1);
        }
        if (qpMin >= 0) {
            OH_AVFormat_SetIntValue(parameter, OH_MD_KEY_VIDEO_ENCODER_QP_MIN, qpMin);
            OH_AVFormat_SetIntValue(parameter, OH_MD_KEY_VIDEO_ENCODER_QP_MAX, QP_MAX_LIMIT);
        }
    }
    OH_VideoEncoder_PushInputParameter(codec, index);
}

void OnEncoderNewOutputBuffer(OH_AVCodec* codec, uint32_t index, OH_AVBuffer* buffer, void* userData)
{
    uintptr_t callbackGen = reinterpret_cast<uintptr_t>(userData);
    if (callbackGen != 0 && callbackGen != g_sessionGeneration.load()) {
        OH_VideoEncoder_FreeOutputBuffer(codec, index);
        return;
    }
    OH_AVCodecBufferAttr attr;
    std::memset(&attr, 0, sizeof(attr));
    OH_AVBuffer_GetBufferAttr(buffer, &attr);
    uint8_t* addr = OH_AVBuffer_GetAddr(buffer);
    const uint8_t* payload = (addr != nullptr && attr.size > 0) ? addr + attr.offset : nullptr;
    size_t payloadSize = (payload != nullptr) ? static_cast<size_t>(attr.size) : 0;

    if ((attr.flags & AVCODEC_BUFFER_FLAGS_CODEC_DATA) != 0) {
        // SPS/PPS 只缓存备用，不单独分配帧序号入队
        if (payload != nullptr) {
            g_totalBytes.fetch_add(static_cast<int64_t>(payloadSize));
            std::lock_guard<std::mutex> lock(g_queueMutex);
            g_cachedCodecConfig.assign(payload, payload + payloadSize);
        }
        OH_VideoEncoder_FreeOutputBuffer(codec, index);
        return;
    }
    if (payload == nullptr) {
        OH_VideoEncoder_FreeOutputBuffer(codec, index);
        return;
    }
    OH_HiTrace_StartTrace("HclScreenEncodeOut");
    g_totalBytes.fetch_add(static_cast<int64_t>(payloadSize));
    int64_t nowUnixUs = NowUnixUs();
    int64_t nowMonoUs = NowMonotonicUs();
    AnnexBInfo info;
    ScanAnnexB(payload, payloadSize, info);
    bool isIdr = info.hasIdr || ((attr.flags & AVCODEC_BUFFER_FLAGS_SYNC_FRAME) != 0);
    {
        std::lock_guard<std::mutex> lock(g_queueMutex);
        int64_t captureTsUs = 0;
        if (attr.pts > 0 && nowMonoUs >= attr.pts && (nowMonoUs - attr.pts) <= 500000) {
            // 优先级 1：PTS 为同源 CLOCK_MONOTONIC 微秒，直接按单调钟差回推采集时刻。
            captureTsUs = nowUnixUs - (nowMonoUs - attr.pts);
        } else if (attr.pts > 1000 && nowMonoUs >= (attr.pts / 1000)
            && (nowMonoUs - (attr.pts / 1000)) <= 500000) {
            // 优先级 2：PTS 为 CLOCK_MONOTONIC 纳秒，换算为微秒后回推采集时刻。
            captureTsUs = nowUnixUs - (nowMonoUs - (attr.pts / 1000));
        } else {
            // 优先级 3：相对 PTS 锚点回推，并动态下移校准基准以贴近真实采集时刻。
            if (g_firstVclPtsUs < 0) {
                g_firstVclPtsUs = attr.pts;
                g_firstVclBaseUnixUs = nowUnixUs - ENCODE_LATENCY_OFFSET_US;
            }
            int64_t candidateBase = nowUnixUs - (attr.pts - g_firstVclPtsUs) - 1000;
            if (candidateBase < g_firstVclBaseUnixUs) {
                g_firstVclBaseUnixUs = candidateBase;
            }
            captureTsUs = g_firstVclBaseUnixUs + (attr.pts - g_firstVclPtsUs);
        }
        if (captureTsUs > nowUnixUs) {
            captureTsUs = nowUnixUs;
        }
        uint8_t flags = 0;
        int32_t temporalLayer = 0;
        if (isIdr) {
            flags |= FLAG_KEY_FRAME;
            if (!info.hasSps && !g_cachedCodecConfig.empty()) {
                flags |= FLAG_CODEC_CONFIG;
            }
        } else if (info.hasVcl && info.allVclNonRef) {
            temporalLayer = 1;
            flags |= FLAG_DROPPABLE;
        }
        if (g_privacyMasked.load()) {
            flags |= FLAG_PRIVACY_MASKED;
        }
        if ((flags & FLAG_CODEC_CONFIG) != 0) {
            size_t configSize = g_cachedCodecConfig.size();
            std::vector<uint8_t> merged(configSize + payloadSize);
            std::memcpy(merged.data(), g_cachedCodecConfig.data(), configSize);
            std::memcpy(merged.data() + configSize, payload, payloadSize);
            PushFrameLocked(flags, captureTsUs, nowUnixUs, temporalLayer, merged.data(), merged.size());
        } else {
            PushFrameLocked(flags, captureTsUs, nowUnixUs, temporalLayer, payload, payloadSize);
        }
    }
    g_encodedFrames.fetch_add(1);
    if (isIdr) {
        g_keyFrames.fetch_add(1);
    }
    OH_HiTrace_FinishTrace();
    OH_VideoEncoder_FreeOutputBuffer(codec, index);
}

void OnCaptureStateChanged(OH_AVScreenCapture* capture, OH_AVScreenCaptureStateCode stateCode, void* userData)
{
    uintptr_t callbackGen = reinterpret_cast<uintptr_t>(userData);
    if (callbackGen != 0 && callbackGen != g_sessionGeneration.load()) {
        return;
    }
    std::string name = StateCodeName(stateCode);
    OH_LOG_INFO(LOG_APP, "capture state %{public}s", name.c_str());
    switch (stateCode) {
        case OH_SCREEN_CAPTURE_STATE_STARTED: {
            if (capture != nullptr) {
                OH_AVScreenCapture_SetCanvasRotation(capture, true);
            }
            std::lock_guard<std::mutex> lock(g_statsMutex);
            g_captureState = "streaming";
            break;
        }
        case OH_SCREEN_CAPTURE_STATE_ENTER_PRIVATE_SCENE: {
            g_privacyMasked.store(true);
            int64_t nowUnixUs = NowUnixUs();
            std::lock_guard<std::mutex> lock(g_queueMutex);
            PushFrameLocked(FLAG_PRIVACY_MASKED, nowUnixUs, nowUnixUs, 0, nullptr, 0);
            break;
        }
        case OH_SCREEN_CAPTURE_STATE_EXIT_PRIVATE_SCENE: {
            g_privacyMasked.store(false);
            g_pendingIdr.store(true);
            break;
        }
        case OH_SCREEN_CAPTURE_STATE_CANCELED:
        case OH_SCREEN_CAPTURE_STATE_STOPPED_BY_USER:
        case OH_SCREEN_CAPTURE_STATE_INTERRUPTED_BY_OTHER:
        case OH_SCREEN_CAPTURE_STATE_STOPPED_BY_CALL:
        case OH_SCREEN_CAPTURE_STATE_STOPPED_BY_USER_SWITCHES: {
            {
                std::lock_guard<std::mutex> lock(g_statsMutex);
                g_stopReason = name;
                g_captureState = "stopped";
            }
            AsyncCleanup(callbackGen != 0 ? callbackGen : g_sessionGeneration.load());
            break;
        }
        default:
            break;
    }
}

void OnCaptureError(OH_AVScreenCapture* capture, int32_t errorCode, void* userData)
{
    uintptr_t callbackGen = reinterpret_cast<uintptr_t>(userData);
    if (callbackGen != 0 && callbackGen != g_sessionGeneration.load()) {
        return;
    }
    g_lastError.store(errorCode);
    OH_LOG_ERROR(LOG_APP, "capture error %{public}d", errorCode);
    {
        std::lock_guard<std::mutex> lock(g_statsMutex);
        if (g_stopReason.empty()) {
            g_stopReason = "capture_error_" + std::to_string(errorCode);
        }
        g_captureState = "stopped";
    }
    AsyncCleanup(callbackGen != 0 ? callbackGen : g_sessionGeneration.load());
}

void OnCaptureContentChanged(OH_AVScreenCapture* capture, OH_AVScreenCaptureContentChangedEvent event,
    OH_Rect* area, void* userData)
{
    OH_LOG_INFO(LOG_APP, "capture content changed event=%{public}d", static_cast<int32_t>(event));
}

int32_t DoStartCapture(int32_t width, int32_t height, double fps, int64_t bitrate)
{
    std::lock_guard<std::mutex> lock(g_sessionMutex);
    bool alreadyRunning = false;
    {
        std::lock_guard<std::mutex> statsLock(g_statsMutex);
        alreadyRunning = g_running;
    }
    if (alreadyRunning) {
        // 运行中重入不得调用 FailStart，否则会误销毁正在正常投屏的采集与编码会话
        g_lastError.store(ERR_ALREADY_RUNNING);
        OH_LOG_WARN(LOG_APP, "startCapture ignored: already_running (%{public}d)", ERR_ALREADY_RUNNING);
        return ERR_ALREADY_RUNNING;
    }
    uintptr_t sessionGen = g_sessionGeneration.fetch_add(1) + 1;
    void* genUserData = reinterpret_cast<void*>(sessionGen);
    int32_t alignedWidth = (width > 0) ? ((width + 15) / 16) * 16 : DEFAULT_WIDTH;
    int32_t alignedHeight = (height > 0) ? ((height + 15) / 16) * 16 : DEFAULT_HEIGHT;
    double targetFps = (fps > 0.0) ? fps : DEFAULT_FPS;
    int64_t targetBitrate = (bitrate > 0) ? bitrate : DEFAULT_BITRATE;

    g_pendingIdr.store(false);
    g_pendingQpMin.store(-1);
    g_privacyMasked.store(false);
    g_rotation.store(0);
    g_degradationLevel.store(0);
    g_width.store(alignedWidth);
    g_height.store(alignedHeight);
    g_encodedFrames.store(0);
    g_keyFrames.store(0);
    g_droppedNativeFrames.store(0);
    g_totalBytes.store(0);
    g_lastError.store(0);
    {
        std::lock_guard<std::mutex> queueLock(g_queueMutex);
        ClearFrameQueueLocked();
    }
    {
        std::lock_guard<std::mutex> statsLock(g_statsMutex);
        g_captureState = "starting";
        g_stopReason = "";
        g_tsvcSupported = false;
        g_tsvcActive = false;
    }

    bool tsvcSupported = false;
    OH_AVCapability* capability = OH_AVCodec_GetCapability(OH_AVCODEC_MIMETYPE_VIDEO_AVC, true);
    if (capability != nullptr) {
        tsvcSupported = OH_AVCapability_IsFeatureSupported(capability, VIDEO_ENCODER_TEMPORAL_SCALABILITY);
    }
    {
        std::lock_guard<std::mutex> statsLock(g_statsMutex);
        g_tsvcSupported = tsvcSupported;
    }

    auto createAndBindEncoder = [&]() -> int32_t {
        OH_AVCodec* enc = OH_VideoEncoder_CreateByMime(OH_AVCODEC_MIMETYPE_VIDEO_AVC);
        if (enc == nullptr) {
            return ERR_ENCODER_CREATE;
        }
        g_encoder = enc;
        OH_AVCodecCallback callback;
        callback.onError = OnEncoderError;
        callback.onStreamChanged = OnEncoderStreamChanged;
        callback.onNeedInputBuffer = OnEncoderNeedInputBuffer;
        callback.onNewOutputBuffer = OnEncoderNewOutputBuffer;
        if (OH_VideoEncoder_RegisterCallback(enc, callback, genUserData) != AV_ERR_OK) {
            return ERR_ENCODER_REGISTER_CALLBACK;
        }
        if (OH_VideoEncoder_RegisterParameterCallback(enc, OnNeedInputParameter, genUserData) != AV_ERR_OK) {
            return ERR_ENCODER_REGISTER_PARAMETER_CALLBACK;
        }
        return 0;
    };
    int32_t initErr = createAndBindEncoder();
    if (initErr == ERR_ENCODER_CREATE) {
        return FailStart(ERR_ENCODER_CREATE, "encoder_create_failed");
    }
    if (initErr == ERR_ENCODER_REGISTER_CALLBACK) {
        return FailStart(ERR_ENCODER_REGISTER_CALLBACK, "encoder_register_callback_failed");
    }
    if (initErr == ERR_ENCODER_REGISTER_PARAMETER_CALLBACK) {
        return FailStart(ERR_ENCODER_REGISTER_PARAMETER_CALLBACK, "encoder_register_parameter_callback_failed");
    }
    OH_AVCodec* encoder = g_encoder;
    auto buildFormat = [&](bool includeRepeatKeys) -> OH_AVFormat* {
        OH_AVFormat* fmt = OH_AVFormat_Create();
        if (fmt == nullptr) {
            return nullptr;
        }
        OH_AVFormat_SetIntValue(fmt, OH_MD_KEY_WIDTH, alignedWidth);
        OH_AVFormat_SetIntValue(fmt, OH_MD_KEY_HEIGHT, alignedHeight);
        OH_AVFormat_SetIntValue(fmt, OH_MD_KEY_PIXEL_FORMAT, AV_PIXEL_FORMAT_SURFACE_FORMAT);
        OH_AVFormat_SetDoubleValue(fmt, OH_MD_KEY_FRAME_RATE, targetFps);
        OH_AVFormat_SetIntValue(fmt, OH_MD_KEY_VIDEO_ENCODE_BITRATE_MODE, BITRATE_MODE_VBR);
        OH_AVFormat_SetLongValue(fmt, OH_MD_KEY_BITRATE, targetBitrate);
        OH_AVFormat_SetIntValue(fmt, OH_MD_KEY_I_FRAME_INTERVAL, KEY_FRAME_INTERVAL_MS);
        if (tsvcSupported) {
            OH_AVFormat_SetIntValue(fmt, OH_MD_KEY_VIDEO_ENCODER_ENABLE_TEMPORAL_SCALABILITY, 1);
            OH_AVFormat_SetIntValue(fmt, OH_MD_KEY_VIDEO_ENCODER_TEMPORAL_GOP_SIZE, 2);
            OH_AVFormat_SetIntValue(fmt, OH_MD_KEY_VIDEO_ENCODER_TEMPORAL_GOP_REFERENCE_MODE,
                UNIFORMLY_SCALED_REFERENCE);
        }
#ifdef OH_MD_KEY_VIDEO_ENCODER_REPEAT_PREVIOUS_FRAME_AFTER
        if (includeRepeatKeys) {
            // H14 静止画面恢复：超过 250ms 无新帧时重复编码上一帧，便于周期性 IDR 与丢帧恢复。
            OH_AVFormat_SetIntValue(fmt, OH_MD_KEY_VIDEO_ENCODER_REPEAT_PREVIOUS_FRAME_AFTER,
                STATIC_FRAME_REPEAT_AFTER_MS);
#ifdef OH_MD_KEY_VIDEO_ENCODER_REPEAT_PREVIOUS_MAX_COUNT
            OH_AVFormat_SetIntValue(fmt, OH_MD_KEY_VIDEO_ENCODER_REPEAT_PREVIOUS_MAX_COUNT, -1);
#endif
        }
#else
        (void)includeRepeatKeys;
#endif
        return fmt;
    };
    OH_AVFormat* format = buildFormat(true);
    if (format == nullptr) {
        return FailStart(ERR_FORMAT_CREATE, "format_create_failed");
    }
    bool tsvcActive = tsvcSupported;
    OH_AVErrCode configureResult = OH_VideoEncoder_Configure(encoder, format);
    OH_AVFormat_Destroy(format);
#ifdef OH_MD_KEY_VIDEO_ENCODER_REPEAT_PREVIOUS_FRAME_AFTER
    if (configureResult != AV_ERR_OK) {
        // AVCodec 失败后实例可能离开 Initialized 态：销毁并重建全新编码器实例后再以基础配置重试一次。
        OH_LOG_WARN(LOG_APP, "Configure with repeat-previous-frame failed (%{public}d), recreating encoder without it",
            static_cast<int>(configureResult));
        OH_VideoEncoder_Destroy(encoder);
        g_encoder = nullptr;
        int32_t retryInitErr = createAndBindEncoder();
        if (retryInitErr == ERR_ENCODER_CREATE) {
            return FailStart(ERR_ENCODER_CREATE, "encoder_create_failed");
        }
        if (retryInitErr == ERR_ENCODER_REGISTER_CALLBACK) {
            return FailStart(ERR_ENCODER_REGISTER_CALLBACK, "encoder_register_callback_failed");
        }
        if (retryInitErr == ERR_ENCODER_REGISTER_PARAMETER_CALLBACK) {
            return FailStart(ERR_ENCODER_REGISTER_PARAMETER_CALLBACK, "encoder_register_parameter_callback_failed");
        }
        encoder = g_encoder;
        OH_AVFormat* fallbackFormat = buildFormat(false);
        if (fallbackFormat == nullptr) {
            return FailStart(ERR_FORMAT_CREATE, "format_create_failed");
        }
        configureResult = OH_VideoEncoder_Configure(encoder, fallbackFormat);
        OH_AVFormat_Destroy(fallbackFormat);
    }
#endif
    if (configureResult != AV_ERR_OK) {
        return FailStart(ERR_ENCODER_CONFIGURE, "encoder_configure_failed");
    }
    {
        std::lock_guard<std::mutex> statsLock(g_statsMutex);
        g_tsvcActive = tsvcActive;
    }
    OHNativeWindow* window = nullptr;
    if (OH_VideoEncoder_GetSurface(encoder, &window) != AV_ERR_OK || window == nullptr) {
        return FailStart(ERR_ENCODER_GET_SURFACE, "encoder_get_surface_failed");
    }
    g_surfaceWindow = window;
    if (OH_VideoEncoder_Prepare(encoder) != AV_ERR_OK) {
        return FailStart(ERR_ENCODER_PREPARE, "encoder_prepare_failed");
    }
    if (OH_VideoEncoder_Start(encoder) != AV_ERR_OK) {
        return FailStart(ERR_ENCODER_START, "encoder_start_failed");
    }
    OH_AVScreenCapture* capture = OH_AVScreenCapture_Create();
    if (capture == nullptr) {
        return FailStart(ERR_CAPTURE_CREATE, "capture_create_failed");
    }
    g_capture = capture;
    if (OH_AVScreenCapture_SetStateCallback(capture, OnCaptureStateChanged, genUserData) != AV_SCREEN_CAPTURE_ERR_OK) {
        return FailStart(ERR_CAPTURE_SET_CALLBACKS, "capture_set_callbacks_failed");
    }
    if (OH_AVScreenCapture_SetErrorCallback(capture, OnCaptureError, genUserData) != AV_SCREEN_CAPTURE_ERR_OK) {
        return FailStart(ERR_CAPTURE_SET_CALLBACKS, "capture_set_callbacks_failed");
    }
    if (OH_AVScreenCapture_SetCaptureContentChangedCallback(capture, OnCaptureContentChanged, genUserData)
        != AV_SCREEN_CAPTURE_ERR_OK) {
        return FailStart(ERR_CAPTURE_SET_CALLBACKS, "capture_set_callbacks_failed");
    }
    OH_AVScreenCapture_SetMicrophoneEnabled(capture, false);
    OH_AVScreenCaptureConfig config;
    std::memset(&config, 0, sizeof(config));
    config.captureMode = OH_CAPTURE_HOME_SCREEN;
    config.dataType = OH_ORIGINAL_STREAM;
    // 内录音频参数仅为满足内录配置约束，绝不读取或发送任何音频缓冲
    config.audioInfo.innerCapInfo.audioSampleRate = 48000;
    config.audioInfo.innerCapInfo.audioChannels = 2;
    config.audioInfo.innerCapInfo.audioSource = OH_ALL_PLAYBACK;
    config.videoInfo.videoCapInfo.videoFrameWidth = alignedWidth;
    config.videoInfo.videoCapInfo.videoFrameHeight = alignedHeight;
    config.videoInfo.videoCapInfo.videoSource = OH_VIDEO_SOURCE_SURFACE_RGBA;
    if (OH_AVScreenCapture_Init(capture, config) != AV_SCREEN_CAPTURE_ERR_OK) {
        return FailStart(ERR_CAPTURE_INIT, "capture_init_failed");
    }
    OH_AVScreenCapture_SetCanvasRotation(capture, true);
    OH_AVScreenCapture_CaptureStrategy* strategy = OH_AVScreenCapture_CreateCaptureStrategy();
    if (strategy == nullptr) {
        return FailStart(ERR_CAPTURE_STRATEGY, "capture_strategy_failed");
    }
    bool strategyOk =
        OH_AVScreenCapture_StrategyForCanvasFollowRotation(strategy, false) == AV_SCREEN_CAPTURE_ERR_OK &&
        OH_AVScreenCapture_StrategyForPrivacyMaskMode(strategy, 1) == AV_SCREEN_CAPTURE_ERR_OK &&
        OH_AVScreenCapture_SetCaptureStrategy(capture, strategy) == AV_SCREEN_CAPTURE_ERR_OK;
    OH_AVScreenCapture_ReleaseCaptureStrategy(strategy);
    if (!strategyOk) {
        return FailStart(ERR_CAPTURE_STRATEGY, "capture_strategy_failed");
    }
    if (OH_AVScreenCapture_StartScreenCaptureWithSurface(capture, window) != AV_SCREEN_CAPTURE_ERR_OK) {
        return FailStart(ERR_CAPTURE_START, "capture_start_failed");
    }
    {
        std::lock_guard<std::mutex> statsLock(g_statsMutex);
        g_running = true;
    }
    OH_LOG_INFO(LOG_APP, "startCapture running %{public}dx%{public}d fps=%{public}f bitrate=%{public}lld tsvc=%{public}d",
        alignedWidth, alignedHeight, targetFps, static_cast<long long>(targetBitrate),
        tsvcActive ? 1 : 0);
    return 0;
}
}

napi_value ProbeCapabilities(napi_env env, napi_callback_info info)
{
    std::string json;
    OH_AVCapability* capability = OH_AVCodec_GetCapability(OH_AVCODEC_MIMETYPE_VIDEO_AVC, true);
    if (capability == nullptr) {
        json = "{\"codecName\":\"\",\"hardware\":false,\"tsvcSupported\":false}";
    } else {
        const char* name = OH_AVCapability_GetName(capability);
        bool hardware = OH_AVCapability_IsHardware(capability);
        bool tsvc = OH_AVCapability_IsFeatureSupported(capability, VIDEO_ENCODER_TEMPORAL_SCALABILITY);
        {
            std::lock_guard<std::mutex> lock(g_statsMutex);
            g_tsvcSupported = tsvc;
        }
        std::string codecName = (name != nullptr) ? name : "";
        json = "{\"codecName\":\"" + JsonEscape(codecName) + "\",\"hardware\":";
        json += hardware ? "true" : "false";
        json += ",\"tsvcSupported\":";
        json += tsvc ? "true" : "false";
        json += "}";
        OH_LOG_INFO(LOG_APP, "probe %{public}s hw=%{public}d tsvc=%{public}d", codecName.c_str(),
            static_cast<int32_t>(hardware), static_cast<int32_t>(tsvc));
    }
    napi_value result = nullptr;
    napi_create_string_utf8(env, json.c_str(), NAPI_AUTO_LENGTH, &result);
    return result;
}

napi_value StartCapture(napi_env env, napi_callback_info info)
{
    size_t argc = 4;
    napi_value args[4] = {nullptr, nullptr, nullptr, nullptr};
    napi_get_cb_info(env, info, &argc, args, nullptr, nullptr);
    int32_t width = 0;
    int32_t height = 0;
    double fps = 0.0;
    int64_t bitrate = 0;
    if (argc >= 1 && args[0] != nullptr) {
        napi_get_value_int32(env, args[0], &width);
    }
    if (argc >= 2 && args[1] != nullptr) {
        napi_get_value_int32(env, args[1], &height);
    }
    if (argc >= 3 && args[2] != nullptr) {
        napi_get_value_double(env, args[2], &fps);
    }
    if (argc >= 4 && args[3] != nullptr) {
        napi_get_value_int64(env, args[3], &bitrate);
    }
    int32_t result = DoStartCapture(width, height, fps, bitrate);
    napi_value napiResult = nullptr;
    napi_create_int32(env, result, &napiResult);
    return napiResult;
}

napi_value PollEncodedFrame(napi_env env, napi_callback_info info)
{
    napi_value result = nullptr;
    std::vector<uint8_t> frame;
    {
        std::lock_guard<std::mutex> lock(g_queueMutex);
        if (!g_frameQueue.empty()) {
            frame = std::move(g_frameQueue.front());
            g_frameQueue.pop_front();
        }
    }
    if (!frame.empty()) {
        void* data = nullptr;
        napi_status status = napi_create_arraybuffer(env, frame.size(), &data, &result);
        if (status == napi_ok && data != nullptr && result != nullptr) {
            std::memcpy(data, frame.data(), frame.size());
        } else {
            napi_get_undefined(env, &result);
        }
        std::fill(frame.begin(), frame.end(), 0);
    } else {
        napi_get_undefined(env, &result);
    }
    return result;
}

napi_value RequestKeyFrame(napi_env env, napi_callback_info info)
{
    g_pendingIdr.store(true);
    bool tsvcActive = false;
    {
        std::lock_guard<std::mutex> statsLock(g_statsMutex);
        tsvcActive = g_tsvcActive;
    }
    // H12：TSVC 激活模式下仅走 OnNeedInputParameter 随帧参数通道下发 IDR，
    // 禁止同时调用 OH_VideoEncoder_SetParameter 触发双 IDR 或破坏时域分层参考链。
    if (!tsvcActive) {
        std::lock_guard<std::mutex> lock(g_sessionMutex);
        if (g_encoder != nullptr) {
            OH_AVFormat* format = OH_AVFormat_Create();
            if (format != nullptr) {
                OH_AVFormat_SetIntValue(format, OH_MD_KEY_REQUEST_I_FRAME, 1);
                OH_VideoEncoder_SetParameter(g_encoder, format);
                OH_AVFormat_Destroy(format);
            }
        }
    }
    napi_value result = nullptr;
    napi_get_boolean(env, true, &result);
    return result;
}

napi_value SetDegradationParams(napi_env env, napi_callback_info info)
{
    size_t argc = 4;
    napi_value args[4] = {nullptr, nullptr, nullptr, nullptr};
    napi_get_cb_info(env, info, &argc, args, nullptr, nullptr);
    int32_t level = 0;
    double maxFps = 0.0;
    int32_t qpMin = -1;
    int64_t bitrate = 0;
    if (argc >= 1 && args[0] != nullptr) {
        napi_get_value_int32(env, args[0], &level);
    }
    if (argc >= 2 && args[1] != nullptr) {
        napi_get_value_double(env, args[1], &maxFps);
    }
    if (argc >= 3 && args[2] != nullptr) {
        napi_get_value_int32(env, args[2], &qpMin);
    }
    if (argc >= 4 && args[3] != nullptr) {
        napi_get_value_int64(env, args[3], &bitrate);
    }
    g_degradationLevel.store(level);
    g_pendingQpMin.store(qpMin);
    {
        std::lock_guard<std::mutex> lock(g_sessionMutex);
        if (g_capture != nullptr && maxFps > 0.0) {
            int32_t frameRate = static_cast<int32_t>(maxFps + 0.5);
            if (frameRate < 1) {
                frameRate = 1;
            }
            OH_AVScreenCapture_SetMaxVideoFrameRate(g_capture, frameRate);
        }
        if (g_encoder != nullptr && bitrate > 0) {
            OH_AVFormat* format = OH_AVFormat_Create();
            if (format != nullptr) {
                OH_AVFormat_SetLongValue(format, OH_MD_KEY_BITRATE, bitrate);
                OH_VideoEncoder_SetParameter(g_encoder, format);
                OH_AVFormat_Destroy(format);
            }
        }
    }
    napi_value result = nullptr;
    napi_get_boolean(env, true, &result);
    return result;
}

napi_value GetCaptureStats(napi_env env, napi_callback_info info)
{
    std::string json = BuildStatsJson();
    napi_value result = nullptr;
    napi_create_string_utf8(env, json.c_str(), NAPI_AUTO_LENGTH, &result);
    return result;
}

napi_value SetDisplayRotation(napi_env env, napi_callback_info info)
{
    size_t argc = 1;
    napi_value argv[1] = {nullptr};
    napi_get_cb_info(env, info, &argc, argv, nullptr, nullptr);
    int32_t deg = 0;
    if (argc > 0) {
        napi_get_value_int32(env, argv[0], &deg);
    }
    int32_t normalized = (deg == 90 || deg == 180 || deg == 270) ? deg : 0;
    int32_t prev = g_rotation.exchange(normalized);
    if (prev != normalized) {
        g_pendingIdr.store(true);
    }
    napi_value result = nullptr;
    napi_get_boolean(env, true, &result);
    return result;
}

napi_value StopCapture(napi_env env, napi_callback_info info)
{
    {
        std::lock_guard<std::mutex> lock(g_sessionMutex);
        CleanupSessionLocked();
        std::lock_guard<std::mutex> statsLock(g_statsMutex);
        g_captureState = "stopped";
    }
    std::string json = BuildStatsJson();
    napi_value result = nullptr;
    napi_create_string_utf8(env, json.c_str(), NAPI_AUTO_LENGTH, &result);
    return result;
}

extern "C" napi_value Init(napi_env env, napi_value exports)
{
    napi_property_descriptor desc[] = {
        {"probeCapabilities", nullptr, ProbeCapabilities, nullptr, nullptr, nullptr, napi_default, nullptr},
        {"startCapture", nullptr, StartCapture, nullptr, nullptr, nullptr, napi_default, nullptr},
        {"pollEncodedFrame", nullptr, PollEncodedFrame, nullptr, nullptr, nullptr, napi_default, nullptr},
        {"requestKeyFrame", nullptr, RequestKeyFrame, nullptr, nullptr, nullptr, napi_default, nullptr},
        {"setDegradationParams", nullptr, SetDegradationParams, nullptr, nullptr, nullptr, napi_default, nullptr},
        {"getCaptureStats", nullptr, GetCaptureStats, nullptr, nullptr, nullptr, napi_default, nullptr},
        {"stopCapture", nullptr, StopCapture, nullptr, nullptr, nullptr, napi_default, nullptr},
        {"setDisplayRotation", nullptr, SetDisplayRotation, nullptr, nullptr, nullptr, napi_default, nullptr},
    };
    napi_define_properties(env, exports, sizeof(desc) / sizeof(desc[0]), desc);
    return exports;
}

static napi_module hclScreenModule = {
    .nm_version = 1,
    .nm_flags = 0,
    .nm_filename = nullptr,
    .nm_register_func = Init,
    .nm_modname = "hcl_screen",
    .nm_priv = nullptr,
    .reserved = {0},
};

extern "C" __attribute__((constructor)) void RegisterHclScreenModule(void)
{
    napi_module_register(&hclScreenModule);
}
