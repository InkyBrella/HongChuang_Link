/**
 * @file
 * 无声屏幕采集与 H.264 硬件编码原生模块类型声明。
 * 模块名：libhcl_screen.so（native 模块注册名 hcl_screen）。
 */

/**
 * 探测 AVC 硬件编码器能力。
 *
 * @returns JSON 字符串，格式：
 *   {codecName: string, hardware: boolean, tsvcSupported: boolean}
 *   - codecName：编码器名称；
 *   - hardware：是否硬件编码器；
 *   - tsvcSupported：是否支持时间可分层编码（TSVC）。
 */
export const probeCapabilities: () => string;

/**
 * 启动屏幕采集与 H.264 硬件编码会话。
 * 宽高按 16 字节对齐；内录音频仅作配置约束占位，绝不读取或发送任何音频缓冲。
 *
 * @param width   - 采集宽度（像素，<=0 时取默认 720，自动 16 对齐）
 * @param height  - 采集高度（像素，<=0 时取默认 1280，自动 16 对齐）
 * @param fps     - 目标帧率（<=0 时取默认 30.0）
 * @param bitrate - 目标码率，单位 bit/s（<=0 时取默认 4000000，VBR 模式）
 * @returns 0 表示成功；负数表示错误码：
 *   -1 已有会话在运行；-2 创建编码器失败；-3 注册编码器回调失败；
 *   -4 注册编码器输入参数回调失败；-5 创建配置失败；-6 编码器配置失败；
 *   -7 获取编码输入 Surface 失败；-8 编码器 Prepare 失败；-9 编码器启动失败；
 *   -10 创建采集器失败；-11 设置采集回调失败；-12 采集器初始化失败；
 *   -13 设置采集策略失败；-14 启动屏幕采集失败。
 */
export const startCapture: (width: number, height: number, fps: number, bitrate: number) => number;

/**
 * 轮询弹出一条已编码媒体帧。
 *
 * 每帧布局为：32 字节大端帧头 + Annex B 负载。帧头字段：
 *   [0]='H'，[1]='L'，[2]=版本(1)，[3]=标志位，
 *   [4..7]=帧序号（从 1 递增，uint32），
 *   [8..15]=采集时间戳（Unix 微秒，int64），
 *   [16..23]=编码完成时间戳（Unix 微秒，int64），
 *   [24..25]=宽度（uint16），[26..27]=高度（uint16），
 *   [28..29]=旋转角度（uint16），[30]=时间层（uint8），[31]=降级等级（uint8）。
 * 标志位（[3]）按位组合：0x01 关键帧；0x02 含 SPS/PPS 参数集；
 *   0x04 可丢弃（TSVC 增强层，不被后续帧参考）；0x08 隐私遮罩生效。
 * 隐私场景进入时推送的帧为仅含 32 字节帧头、标志 0x08 的空负载帧。
 *
 * @returns 队列非空时返回队首帧的 ArrayBuffer 拷贝；队列为空时返回 undefined。
 */
export const pollEncodedFrame: () => ArrayBuffer | undefined;

/**
 * 请求编码器尽快输出一个 IDR 关键帧。
 * 内部置位请求标志，并对运行中的编码器同步下发 REQUEST_I_FRAME 参数双保险。
 *
 * @returns 恒为 true。
 */
export const requestKeyFrame: () => boolean;

/**
 * 设置画质降级参数。
 *
 * @param level   - 降级等级（写入帧头 [31]，语义由调用方约定）
 * @param maxFps  - 采集最大帧率（>0 时对运行中的采集器生效）
 * @param qpMin   - 编码最小 QP（>=0 时经输入参数回调下发，同时 QP_MAX 固定 51）
 * @param bitrate - 目标码率，单位 bit/s（>0 时对运行中的编码器生效）
 * @returns 恒为 true。
 */
export const setDegradationParams: (level: number, maxFps: number, qpMin: number, bitrate: number) => boolean;

/**
 * 获取当前采集与编码会话统计信息。
 *
 * @returns JSON 字符串，格式：
 *   {running: boolean, captureState: string, stopReason: string, privacyMasked: boolean,
 *    width: number, height: number, rotation: number, tsvcActive: boolean,
 *    degradationLevel: number, encodedFrames: number, keyFrames: number,
 *    droppedNativeFrames: number, queuedFrames: number, totalBytes: number, lastError: number}
 *   - captureState：idle / starting / streaming / stopped；
 *   - stopReason：异常停止原因（如 CANCELED、STOPPED_BY_USER），正常停止为空串；
 *   - privacyMasked：当前是否处于隐私遮罩场景；
 *   - tsvcActive：TSVC 是否已实际启用；
 *   - droppedNativeFrames：队列溢出丢弃的原生帧数；
 *   - queuedFrames：当前待轮询的帧数（上限 16）；
 *   - totalBytes：编码输出累计字节数；
 *   - lastError：最近一次错误码。
 */
export const getCaptureStats: () => string;

/**
 * 同步停止采集与编码会话，显式清零并释放残余帧缓冲。
 *
 * @returns 最终统计 JSON 字符串（与 getCaptureStats 返回格式一致）。
 */
export const stopCapture: () => string;

/**
 * 设置屏幕旋转角度。
 *
 * @param rotationDeg - 旋转角度（仅接受 90/180/270，其余值按 0 处理）
 * @returns 恒为 true。
 */
export const setDisplayRotation: (rotationDeg: number) => boolean;
