/**
 * @file 阶段 P1 屏幕采集能力探测模块（NAPI 原生实现）。
 * 基于原生 AVScreenCapture 完成无声屏幕采集，经 AVCodec H.264 硬件编码器
 * 进行能力探测，并将采集码流离线写盘，用于验证设备采集与硬编链路可用性。
 */
#include <chrono>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <mutex>
#include <string>
#include <thread>
#include <vector>

#define LOG_DOMAIN 0x3200
#define LOG_TAG "HclScreenSpike"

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

namespace {
constexpr int32_t MAX_EVENTS = 48;

std::mutex g_sessionMutex;
std::mutex g_statsMutex;
std::mutex g_fileMutex;

OH_AVCodec* g_encoder = nullptr;
OH_AVScreenCapture* g_capture = nullptr;
FILE* g_outputFile = nullptr;
int32_t g_width = 0;
int32_t g_height = 0;
bool g_running = false;

bool g_tsvcSupported = false;
int32_t g_lastError = 0;
int32_t g_encodedFrames = 0;
int32_t g_keyFrames = 0;
int32_t g_codecConfigBuffers = 0;
int64_t g_totalBytes = 0;
int64_t g_firstPtsUs = -1;
int64_t g_lastPtsUs = -1;
std::vector<std::string> g_events;

void RecordEvent(const std::string& event)
{
    std::lock_guard<std::mutex> lock(g_statsMutex);
    if (static_cast<int32_t>(g_events.size()) >= MAX_EVENTS) {
        g_events.erase(g_events.begin());
    }
    g_events.push_back(event);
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
                    std::snprintf(buf, sizeof(buf), "\\u%04x", static_cast<unsigned int>(static_cast<unsigned char>(c)));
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

std::string BuildStatsJson()
{
    std::lock_guard<std::mutex> lock(g_statsMutex);
    std::string json = "{";
    json += "\"running\":";
    json += g_running ? "true" : "false";
    json += ",\"width\":";
    json += std::to_string(g_width);
    json += ",\"height\":";
    json += std::to_string(g_height);
    json += ",\"encodedFrames\":";
    json += std::to_string(g_encodedFrames);
    json += ",\"keyFrames\":";
    json += std::to_string(g_keyFrames);
    json += ",\"codecConfigBuffers\":";
    json += std::to_string(g_codecConfigBuffers);
    json += ",\"totalBytes\":";
    json += std::to_string(g_totalBytes);
    json += ",\"tsvcSupported\":";
    json += g_tsvcSupported ? "true" : "false";
    json += ",\"firstPtsUs\":";
    json += std::to_string(g_firstPtsUs);
    json += ",\"lastPtsUs\":";
    json += std::to_string(g_lastPtsUs);
    json += ",\"lastError\":";
    json += std::to_string(g_lastError);
    json += ",\"events\":[";
    for (size_t i = 0; i < g_events.size(); i++) {
        if (i > 0) {
            json += ",";
        }
        json += "\"";
        json += JsonEscape(g_events[i]);
        json += "\"";
    }
    json += "]}";
    return json;
}

void CleanupSessionLocked()
{
    if (g_capture != nullptr) {
        OH_AVScreenCapture_StopScreenCapture(g_capture);
        OH_AVScreenCapture_Release(g_capture);
        g_capture = nullptr;
    }
    if (g_encoder != nullptr) {
        OH_VideoEncoder_Stop(g_encoder);
        OH_VideoEncoder_Destroy(g_encoder);
        g_encoder = nullptr;
    }
    {
        std::lock_guard<std::mutex> fileLock(g_fileMutex);
        if (g_outputFile != nullptr) {
            std::fflush(g_outputFile);
            std::fclose(g_outputFile);
            g_outputFile = nullptr;
        }
    }
    {
        std::lock_guard<std::mutex> statsLock(g_statsMutex);
        g_running = false;
    }
}

void CleanupSession()
{
    std::lock_guard<std::mutex> lock(g_sessionMutex);
    CleanupSessionLocked();
}

void AsyncCleanup()
{
    std::thread([]() {
        std::this_thread::sleep_for(std::chrono::milliseconds(50));
        CleanupSession();
    }).detach();
}

int32_t FailStart(int32_t errorCode, const std::string& event)
{
    {
        std::lock_guard<std::mutex> lock(g_statsMutex);
        g_lastError = errorCode;
    }
    RecordEvent(event);
    OH_LOG_ERROR(LOG_APP, "startScreenSpike failed: %{public}s (%{public}d)", event.c_str(), errorCode);
    CleanupSessionLocked();
    return errorCode;
}

void OnEncoderError(OH_AVCodec* codec, int32_t errorCode, void* userData)
{
    {
        std::lock_guard<std::mutex> lock(g_statsMutex);
        g_lastError = errorCode;
    }
    RecordEvent("encoder_error:" + std::to_string(errorCode));
    OH_LOG_ERROR(LOG_APP, "encoder error %{public}d", errorCode);
    AsyncCleanup();
}

void OnEncoderStreamChanged(OH_AVCodec* codec, OH_AVFormat* format, void* userData)
{
    RecordEvent("encoder_stream_changed");
}

void OnEncoderNeedInputBuffer(OH_AVCodec* codec, uint32_t index, OH_AVBuffer* buffer, void* userData) {}

void OnEncoderNewOutputBuffer(OH_AVCodec* codec, uint32_t index, OH_AVBuffer* buffer, void* userData)
{
    OH_HiTrace_StartTrace("HclSpikeEncodeOut");
    OH_AVCodecBufferAttr attr;
    std::memset(&attr, 0, sizeof(attr));
    OH_AVBuffer_GetBufferAttr(buffer, &attr);
    uint8_t* addr = OH_AVBuffer_GetAddr(buffer);
    if (addr != nullptr && attr.size > 0) {
        std::lock_guard<std::mutex> fileLock(g_fileMutex);
        if (g_outputFile != nullptr) {
            std::fwrite(addr + attr.offset, 1, static_cast<size_t>(attr.size), g_outputFile);
        }
    }
    {
        std::lock_guard<std::mutex> statsLock(g_statsMutex);
        g_encodedFrames++;
        if ((attr.flags & AVCODEC_BUFFER_FLAGS_SYNC_FRAME) != 0) {
            g_keyFrames++;
        }
        if ((attr.flags & AVCODEC_BUFFER_FLAGS_CODEC_DATA) != 0) {
            g_codecConfigBuffers++;
        }
        g_totalBytes += attr.size;
        if (g_firstPtsUs < 0) {
            g_firstPtsUs = attr.pts;
        }
        g_lastPtsUs = attr.pts;
    }
    OH_HiTrace_FinishTrace();
    OH_VideoEncoder_FreeOutputBuffer(codec, index);
}

void OnCaptureStateChanged(OH_AVScreenCapture* capture, OH_AVScreenCaptureStateCode stateCode, void* userData)
{
    std::string name = StateCodeName(stateCode);
    RecordEvent("state:" + name);
    OH_LOG_INFO(LOG_APP, "capture state %{public}s", name.c_str());
    switch (stateCode) {
        case OH_SCREEN_CAPTURE_STATE_CANCELED:
        case OH_SCREEN_CAPTURE_STATE_STOPPED_BY_USER:
        case OH_SCREEN_CAPTURE_STATE_INTERRUPTED_BY_OTHER:
        case OH_SCREEN_CAPTURE_STATE_STOPPED_BY_CALL:
        case OH_SCREEN_CAPTURE_STATE_STOPPED_BY_USER_SWITCHES:
            AsyncCleanup();
            break;
        default:
            break;
    }
}

void OnCaptureError(OH_AVScreenCapture* capture, int32_t errorCode, void* userData)
{
    {
        std::lock_guard<std::mutex> lock(g_statsMutex);
        g_lastError = errorCode;
    }
    RecordEvent("capture_error:" + std::to_string(errorCode));
    OH_LOG_ERROR(LOG_APP, "capture error %{public}d", errorCode);
    AsyncCleanup();
}

void OnCaptureContentChanged(OH_AVScreenCapture* capture, OH_AVScreenCaptureContentChangedEvent event,
    OH_Rect* area, void* userData)
{
    RecordEvent("content_changed");
}

int32_t DoStartScreenSpike(const std::string& outputPath, int32_t width, int32_t height)
{
    std::lock_guard<std::mutex> lock(g_sessionMutex);
    if (g_running) {
        return FailStart(-1, "already_running");
    }
    if (outputPath.empty()) {
        return FailStart(-2, "invalid_args");
    }
    int32_t alignedWidth = (width > 0) ? ((width + 15) / 16) * 16 : 720;
    int32_t alignedHeight = (height > 0) ? ((height + 15) / 16) * 16 : 1280;
    FILE* file = std::fopen(outputPath.c_str(), "wb");
    if (file == nullptr) {
        return FailStart(-3, "file_open_failed");
    }
    {
        std::lock_guard<std::mutex> statsLock(g_statsMutex);
        g_width = alignedWidth;
        g_height = alignedHeight;
        g_encodedFrames = 0;
        g_keyFrames = 0;
        g_codecConfigBuffers = 0;
        g_totalBytes = 0;
        g_firstPtsUs = -1;
        g_lastPtsUs = -1;
        g_lastError = 0;
        g_events.clear();
    }
    RecordEvent("start_requested");
    {
        std::lock_guard<std::mutex> fileLock(g_fileMutex);
        g_outputFile = file;
    }
    OH_AVCodec* encoder = OH_VideoEncoder_CreateByMime(OH_AVCODEC_MIMETYPE_VIDEO_AVC);
    if (encoder == nullptr) {
        return FailStart(-4, "encoder_create_failed");
    }
    g_encoder = encoder;
    OH_AVCodecCallback callback;
    callback.onError = OnEncoderError;
    callback.onStreamChanged = OnEncoderStreamChanged;
    callback.onNeedInputBuffer = OnEncoderNeedInputBuffer;
    callback.onNewOutputBuffer = OnEncoderNewOutputBuffer;
    if (OH_VideoEncoder_RegisterCallback(encoder, callback, nullptr) != AV_ERR_OK) {
        return FailStart(-5, "encoder_register_callback_failed");
    }
    OH_AVFormat* format = OH_AVFormat_Create();
    if (format == nullptr) {
        return FailStart(-6, "encoder_configure_failed");
    }
    OH_AVFormat_SetIntValue(format, OH_MD_KEY_WIDTH, alignedWidth);
    OH_AVFormat_SetIntValue(format, OH_MD_KEY_HEIGHT, alignedHeight);
    OH_AVFormat_SetIntValue(format, OH_MD_KEY_PIXEL_FORMAT, AV_PIXEL_FORMAT_SURFACE_FORMAT);
    OH_AVFormat_SetDoubleValue(format, OH_MD_KEY_FRAME_RATE, 30.0);
    OH_AVFormat_SetIntValue(format, OH_MD_KEY_VIDEO_ENCODE_BITRATE_MODE, BITRATE_MODE_VBR);
    OH_AVFormat_SetLongValue(format, OH_MD_KEY_BITRATE, 4000000);
    OH_AVFormat_SetIntValue(format, OH_MD_KEY_I_FRAME_INTERVAL, 2000);
    OH_AVErrCode configureResult = OH_VideoEncoder_Configure(encoder, format);
    OH_AVFormat_Destroy(format);
    if (configureResult != AV_ERR_OK) {
        return FailStart(-6, "encoder_configure_failed");
    }
    OHNativeWindow* window = nullptr;
    if (OH_VideoEncoder_GetSurface(encoder, &window) != AV_ERR_OK || window == nullptr) {
        return FailStart(-7, "encoder_get_surface_failed");
    }
    if (OH_VideoEncoder_Prepare(encoder) != AV_ERR_OK) {
        return FailStart(-8, "encoder_prepare_failed");
    }
    if (OH_VideoEncoder_Start(encoder) != AV_ERR_OK) {
        return FailStart(-9, "encoder_start_failed");
    }
    OH_AVScreenCapture* capture = OH_AVScreenCapture_Create();
    if (capture == nullptr) {
        return FailStart(-10, "capture_create_failed");
    }
    g_capture = capture;
    if (OH_AVScreenCapture_SetStateCallback(capture, OnCaptureStateChanged, nullptr) != AV_SCREEN_CAPTURE_ERR_OK) {
        return FailStart(-11, "capture_set_callbacks_failed");
    }
    if (OH_AVScreenCapture_SetErrorCallback(capture, OnCaptureError, nullptr) != AV_SCREEN_CAPTURE_ERR_OK) {
        return FailStart(-11, "capture_set_callbacks_failed");
    }
    if (OH_AVScreenCapture_SetCaptureContentChangedCallback(capture, OnCaptureContentChanged, nullptr)
        != AV_SCREEN_CAPTURE_ERR_OK) {
        return FailStart(-11, "capture_set_callbacks_failed");
    }
    OH_AVScreenCapture_SetMicrophoneEnabled(capture, false);
    OH_AVScreenCaptureConfig config;
    std::memset(&config, 0, sizeof(config));
    config.captureMode = OH_CAPTURE_HOME_SCREEN;
    config.dataType = OH_ORIGINAL_STREAM;
    config.audioInfo.innerCapInfo.audioSampleRate = 48000;
    config.audioInfo.innerCapInfo.audioChannels = 2;
    config.audioInfo.innerCapInfo.audioSource = OH_ALL_PLAYBACK;
    config.videoInfo.videoCapInfo.videoFrameWidth = alignedWidth;
    config.videoInfo.videoCapInfo.videoFrameHeight = alignedHeight;
    config.videoInfo.videoCapInfo.videoSource = OH_VIDEO_SOURCE_SURFACE_RGBA;
    if (OH_AVScreenCapture_Init(capture, config) != AV_SCREEN_CAPTURE_ERR_OK) {
        return FailStart(-12, "capture_init_failed");
    }
    OH_AVScreenCapture_SetCanvasRotation(capture, true);
    if (OH_AVScreenCapture_StartScreenCaptureWithSurface(capture, window) != AV_SCREEN_CAPTURE_ERR_OK) {
        return FailStart(-13, "capture_start_failed");
    }
    {
        std::lock_guard<std::mutex> statsLock(g_statsMutex);
        g_running = true;
    }
    RecordEvent("start_completed");
    OH_LOG_INFO(LOG_APP, "startScreenSpike running %{public}dx%{public}d", alignedWidth, alignedHeight);
    return 0;
}

bool GetArgString(napi_env env, napi_value value, std::string& out)
{
    size_t length = 0;
    if (napi_get_value_string_utf8(env, value, nullptr, 0, &length) != napi_ok) {
        return false;
    }
    std::vector<char> buffer(length + 1);
    size_t copied = 0;
    if (napi_get_value_string_utf8(env, value, buffer.data(), buffer.size(), &copied) != napi_ok) {
        return false;
    }
    out.assign(buffer.data(), copied);
    return true;
}
}

napi_value ProbeEncoderCapabilities(napi_env env, napi_callback_info info)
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

napi_value StartScreenSpike(napi_env env, napi_callback_info info)
{
    size_t argc = 3;
    napi_value args[3] = {nullptr};
    if (napi_get_cb_info(env, info, &argc, args, nullptr, nullptr) != napi_ok || argc < 3) {
        napi_throw_error(env, nullptr, "3 args required: outputPath, width, height");
        return nullptr;
    }
    std::string outputPath;
    int32_t width = 0;
    int32_t height = 0;
    if (!GetArgString(env, args[0], outputPath) || napi_get_value_int32(env, args[1], &width) != napi_ok ||
        napi_get_value_int32(env, args[2], &height) != napi_ok) {
        napi_throw_error(env, nullptr, "invalid args");
        return nullptr;
    }
    int32_t result = DoStartScreenSpike(outputPath, width, height);
    napi_value napiResult = nullptr;
    napi_create_int32(env, result, &napiResult);
    return napiResult;
}

napi_value GetScreenSpikeStats(napi_env env, napi_callback_info info)
{
    std::string json = BuildStatsJson();
    napi_value result = nullptr;
    napi_create_string_utf8(env, json.c_str(), NAPI_AUTO_LENGTH, &result);
    return result;
}

napi_value StopScreenSpike(napi_env env, napi_callback_info info)
{
    RecordEvent("stop_requested");
    CleanupSession();
    RecordEvent("stop_completed");
    std::string json = BuildStatsJson();
    napi_value result = nullptr;
    napi_create_string_utf8(env, json.c_str(), NAPI_AUTO_LENGTH, &result);
    return result;
}

extern "C" napi_value Init(napi_env env, napi_value exports)
{
    napi_property_descriptor desc[] = {
        {"probeEncoderCapabilities", nullptr, ProbeEncoderCapabilities, nullptr, nullptr, nullptr, napi_default,
            nullptr},
        {"startScreenSpike", nullptr, StartScreenSpike, nullptr, nullptr, nullptr, napi_default, nullptr},
        {"getScreenSpikeStats", nullptr, GetScreenSpikeStats, nullptr, nullptr, nullptr, napi_default, nullptr},
        {"stopScreenSpike", nullptr, StopScreenSpike, nullptr, nullptr, nullptr, napi_default, nullptr},
    };
    napi_define_properties(env, exports, sizeof(desc) / sizeof(desc[0]), desc);
    return exports;
}

static napi_module hclScreenSpikeModule = {
    .nm_version = 1,
    .nm_flags = 0,
    .nm_filename = nullptr,
    .nm_register_func = Init,
    .nm_modname = "hcl_screen_spike",
    .nm_priv = nullptr,
    .reserved = {0},
};

extern "C" __attribute__((constructor)) void RegisterHclScreenSpikeModule(void)
{
    napi_module_register(&hclScreenSpikeModule);
}
