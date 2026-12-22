# 鸿窗互联（HongChuang-Link）架构设计说明

本文档说明鸿窗互联双端客户端的总体架构、线程并发模型、安全信任边界与关键子系统实现。线级报文格式与状态码契约见 [`protocol/README.md`](../protocol/README.md)。

---

## 1. 设计目标与非目标

### 核心目标
1. **可验证的双向信任**：在无公网 CA 的动态 IP 局域网内抵御主动中间人攻击；网络全程不传输长期静态明文凭据；支持电脑重启、局域网换 IP 后免重扫自愈及任一端一键撤销即时生效。
2. **可靠的大文件双向传输**：支持最大 `8 GiB` 文件分块断点续传；Windows 接收端执行“先刷数据盘、后写透原子替换元数据”的崩溃一致性协议；HarmonyOS 下载端直写 `.part` 并同目录原子重命名，消除沙箱双写与多余磁盘重读。
3. **顺应系统生命周期与隐私边界**：不申请 `READ_PASTEBOARD` 后台读剪贴板权限，通过 `PasteButton` 与系统分享 `sendData` 完成文本/链接与文件投递；退至后台且无活跃任务时主动释放控制长连接，回前台通过事件纪元 `serverEpoch` 补拉离线事件。
4. **低延迟无声屏幕投射**：每次共享均由系统弹窗授权，原生 C++ NAPI 实现采集到硬编直通管线、横竖屏黑边裁切剥离、接收端解码 ACK 窗口流控与跨平面令牌桶限流。

### 明确非目标
- **不实现电脑反向键鼠控制手机**：遵守 HarmonyOS 普通第三方应用安全隔离边界，不依赖 `hdc` 调试通道注入。
- **不采集与传输投屏音频**：麦克风显式关闭，内录缓冲在原生回调内丢弃释放。
- **不做无长时任务支撑的后台常驻保活**：不接入云端推送中转，也不使用非官方保活手段。

---

## 2. 总体架构与并发模型

### 2.1 对等三平面协议栈

系统将控制信令、批量文件/消息与实时媒体拆分为三条独立的 TLS 1.3 连接平面，避免大块数据流堵塞同一 TCP 套接字导致队头阻塞：

```mermaid
flowchart TB
    subgraph HMOS["HarmonyOS NEXT 客户端 (ArkTS + C++17 NAPI, API 24)"]
        UI_H["ArkUI 界面与系统接入层<br/>Navigation · ScanKit · PasteButton<br/>SystemShareBridge (sendData) · DocumentViewPicker (DOWNLOAD)"]
        ENG_H["业务与流控引擎层<br/>UploadClient (采样续传) · DownloadTask (直写.part+原子rename)<br/>MessageClient (异步互斥队列) · ScreenShareSession + libhcl_screen.so"]
        SEC_H["信任与会话隔离层<br/>DeviceKeyAuth (HUKS P-256 / AssetStore FIRST_UNLOCKED)<br/>TrustedDeviceSession (按 trust domain 隔离的 rcp.Session 池)"]
        LIFE_H["生命周期与发现层<br/>LanDiscoveryManager · ControlChannelManager<br/>BackgroundTransferService (统一多模式长时任务)"]
        UI_H --> ENG_H --> SEC_H --> LIFE_H
    end

    subgraph WIN["Windows 11 桌面与宿主端 (.NET 10 + WinUI 3 + Media Foundation)"]
        UI_W["WinUI 3 桌面交互层<br/>MainWindow (主界面 / 实时进度 / 通知浮层)<br/>ScreenShareWindow (独立投屏窗 / 全屏 / 指标 HUD)"]
        ENG_W["存储、消息与媒体引擎层<br/>UploadStore (锁外流式I/O+写透屏障) · ShareStore (无锁并发读)<br/>MessageStore + EventLogStore (serverEpoch 分页) · StreamingH264Decoder"]
        SEC_W["密码学身份与鉴权层<br/>ProbeIdentity (TPM 2.0 / DPAPI 根CA + 固定叶私钥续期)<br/>PairingSession + PairRequestStore · DeviceSessionAuth"]
        HOST_W["网络宿主与跨平面调度层<br/>Kestrel HTTPS/WSS (强制 TLS 1.3 · 单播物理网卡优先)<br/>LanDiscoveryService · ControlChannelHub · ScreenMediaHub · TransferTrafficLimiter"]
        UI_W --> ENG_W --> SEC_W --> HOST_W
    end

    LIFE_H <==>|"控制平面: WSS /v1/control + UDP 45876"| HOST_W
    SEC_H <==>|"数据平面: HTTPS /v1/uploads · /v1/offers · /v1/messages · /v1/events"| HOST_W
    ENG_H ===>|"媒体平面: WSS /v1/media/screen (32B 大端帧头 + H.264 / screen.ack)"| HOST_W
```

### 2.2 双端线程模型与锁序约定

| 端侧 | 执行上下文 | 核心职责 | 并发约束 |
| --- | --- | --- | --- |
| **HarmonyOS** | ArkUI 主线程 | 页面渲染、控制状态机与配对交互 | 禁止同步整文件哈希与大缓冲 I/O；设置与消息采用异步互斥链串行化；控制入站帧按设备串行落盘后再回 `message.ack` |
| **HarmonyOS** | 异步 I/O 与加密协程 | `fileIo` 分块读写、HUKS/摘要、`rcp.Session` 请求 | 上传草稿按 `deviceId` 分槽隔离；长时任务服务聚合管理活跃模式并响应系统取消回调 |
| **HarmonyOS** | C++ `AVCodec` 回调线程 | 封装 32B 大端帧头并写入有界帧队列（上限 16 帧） | 零睡眠、零网络 I/O；禁止在回调内直接 `Stop/Destroy` 编码器，通过会话代际校验异步清理 |
| **Windows** | Kestrel 异步线程池 | 并发处理三平面 HTTPS/WSS 请求 | 单向锁序：`DeviceStore → DeviceSessionAuth`，禁止在持有 `DeviceSessionAuth` 锁时反向调用 `DeviceStore` |
| **Windows** | 存储引擎异步状态机 | `UploadStore` 落盘与 `ShareStore` 读取 | `UploadStore._gate` 仅保护短临界区状态转换，网络流读取与哈希计算全程锁外执行（由 `IsBusy` 防重入）；`ShareStore` 引用计数配合无锁 `RandomAccess.ReadAsync` |
| **Windows** | 专用解码线程与 UI 线程 | 独立 OS 线程消费 H.264 解码与 SSE2 `NV12→BGRA`，UI 单槽原子换帧 | 保证 COM/Media Foundation 初始化与释放同线程成对；遵循“参考链解码不可跳、呈现可跳最新帧” |

### 2.3 连接生命周期状态机

```mermaid
stateDiagram-v2
    [*] --> 未配对
    未配对 --> 待双端确认: 扫码兑付(202 Pending) / 免扫码窗口开启下提交 SAS Commit-Reveal
    待双端确认 --> 已配对离线: 电脑允许 + 手机校验落盘(HUKS公钥 + Asset FIRST_UNLOCKED)
    待双端确认 --> 未配对: 拒绝 / 超时 / 连续 3 次异常触发窗口熔断
    已配对离线 --> 连接中: 自动重连策略 / 手动点击连接 / 同 CA+PIN 换 IP 自愈
    连接中 --> 前台在线: 双向 P-256 挑战换取单次 wsTicket + serverProof 验签通过
    连接中 --> 挑战重试: HTTP 409 challenge_expired
    挑战重试 --> 连接中: 重新申请挑战
    连接中 --> 需重新配对: HTTP 401 unauthorized (不清空待发消息队列)
    前台在线 --> 后台挂起: 退至后台且无活跃传输或投屏
    后台挂起 --> 连接中: 回前台自动重连并按 serverEpoch 补拉事件
    前台在线 --> 手动已断开: 用户手动断开 (抑制自动重连)
    手动已断开 --> 连接中: 用户点击连接
    前台在线 --> 需重新配对: 收到 revoked 通知或 HTTP 401
    需重新配对 --> 未配对: 删除配对或重新扫码覆盖
```

---

## 3. 安全与信任模型

- **身份防伪造**：客户端按四元组 `(address, port, serverSpkiPin, caDer)` 锚定并钉扎服务端专属根 CA 与固定叶公钥指纹；`/v1/control` 首帧校验服务端签名 `serverProof`。二维码邀请单次即焚并强制在电脑端弹出请求设备名与来源 IP 由操作员二次确认。
- **传输与存储防篡改**：全平面强制 **TLS 1.3**；上传逐块携带 `X-Chunk-Sha256` 并做整文件落盘校验；反向分享预计算分块摘要，源文件一旦修改立即返回 `410 offer_gone`。
- **隐私最小化**：手机端不周期性广播长期身份；私钥优先存于 HUKS TEE（不可导出），配对资产使用 `DEVICE_FIRST_UNLOCKED`；电脑端根 CA 优先存于 TPM 2.0，回退 DPAPI；公用网络默认抑制自动广播；隐私窗口触发时投屏端实时遮罩并在停止后清屏。
- **防拒绝服务与防越权**：免扫码配对默认关闭，仅在人工开启的 2 分钟安全窗口内受理请求，异常尝试满 3 次自动熔断；严格校验上传文件名并拒绝路径穿越与 DOS 保留名，落盘文件写入 NTFS `:Zone.Identifier`（`ZoneId=3`）。

### 已知安全边界
1. 同一 Windows 登录用户会话内的同权本地进程属于系统用户态隔离边界之外，不在应用层防护声明范围内。
2. 手机上报的 `clientKeyTier`（`huks_tee` / `software`）当前未附带硬件远程证书链证明，仅作状态展示，不作为放宽授权的依据。
3. Windows `Schannel` TLS 1.3 要求叶证书使用 `UserKeySet` 命名容器，程序退出时显式删除，启动时通过账本清扫异常中断遗留的孤儿容器。

---

## 4. 关键子系统实现

### 4.1 信任域隔离会话池
[`TrustedDeviceSession.ets`](../harmonyos/entry/src/main/ets/pairing/TrustedDeviceSession.ets) 统一采用 `@kit.RemoteCommunicationKit` 的 `rcp.Session`，以完整信任域键 `address:port|pin|caDer` 隔离连接池（LRU 上限 6），并在每次请求显式指定 `remoteValidation`、`certificatePinning` 与 `no-proxy`。配对变更、断开或发生 TLS 错误时立即移出池并待在途请求归零后 `close()`，彻底避免跨自定义 CA 连接复用风险。

### 4.2 写透持久化屏障与崩溃恢复
[`UploadStore.cs`](../windows/HongChuangLink.Host/UploadStore.cs) 默认每 `8 MiB` 或文件末尾执行一次持久化屏障：`data.part.Flush(true)` → `meta.json.tmp` 写透落盘 → `MoveFileExW(..., MOVEFILE_REPLACE_EXISTING | MOVEFILE_WRITE_THROUGH)` 原子替换。`Recover()` 对单个上传目录异常隔离，支持 `O(1)` 跳过已完成历史记录、截断恢复未提交尾块及 7 天过期自动清理；外部测试装饰器与 [`CrashStateEnumerator.cs`](../windows/HongChuangLink.Host/CrashStateEnumerator.cs) 负责验证恢复不变式，生产代码不含测试变异开关。

### 4.3 零冗余下载与边缘采样续传
- **下载**：[`DownloadTask.ets`](../harmonyos/entry/src/main/ets/download/DownloadTask.ets) 使用 `DocumentPickerMode.DOWNLOAD` 直写目标目录同级 `.part`，单遍内存校验逐块摘要与整文件 SHA-256 后原子重命名。
- **上传**：[`UploadClient.ets`](../harmonyos/entry/src/main/ets/upload/UploadClient.ets) 按设备分槽持久化草稿，跨重启续传优先使用持久授权，授权不可用时通过首尾各 `64 KiB` 边缘采样哈希快速核验原文件，支持传输中随时取消与返回页面自动重附着。

### 4.4 生命周期协调、事件纪元与消息队列
- [`BackgroundTransferService.ets`](../harmonyos/entry/src/main/ets/services/BackgroundTransferService.ets) 聚合管理活跃传输与投屏的长时任务模式并监听系统取消事件（如实况窗手动关闭）。
- 服务端启动生成随机 128-bit `serverEpoch` 并重挂未确认的离线出站消息；客户端按 `128 KiB` 字节预算分页补拉并维护缺口保护，确保重启与闪断不丢消息。
- 控制通道基于单调时钟计算微秒级四时间戳 RTT，收敛后自动从 `5s` 降频至 `60s` 巡检。

### 4.5 原生无声投屏与在途帧流控
- [`screen_stream_napi.cpp`](../harmonyos/entry/src/main/cpp/screen_stream_napi.cpp) 通过 `OH_VideoEncoder_GetSurface` 直连 `OH_AVScreenCapture_StartScreenCaptureWithSurface`，减少采集端 CPU 拷贝，优先启用硬件 TSVC 时域分层。
- [`ScreenShareWindow.xaml.cs`](../windows/HongChuangLink.App/ScreenShareWindow.xaml.cs) 根据手机物理屏长宽比检测并裁切横竖屏切换黑边，按 `Ctrl+Shift+D` 可切换实时指标 HUD。
- [`ScreenCongestionController.ets`](../harmonyos/entry/src/main/ets/media/ScreenCongestionController.ets) 基于接收端解码 `screen.ack` 限制在途未确认帧，轻度拥塞优先丢弃非参考增强层帧，配合宿主 [`TransferTrafficLimiter.cs`](../windows/HongChuangLink.Host/TransferTrafficLimiter.cs) 在投屏期间平滑限制并发文件流量（`8 MiB/s`）。

---

## 5. 后续演进方向

- **应用市场上架准备**：将开发期包名 `com.example.hongchuanglink` 迁移为正式自有包名与发布签名；核查并精简非必需后台模式（如无音频录制时的 `audioRecording` 声明）；补齐应用内隐私政策/用户协议入口并隐藏内部诊断与测延工具。
- **跨设备体验优化**：进一步统一双端设计语言（大圆角卡片、悬浮底栏、实况胶囊状态条与高对比度深浅主题细节）。

---

本文档采用 [CC BY-SA 4.0](../LICENSE-docs) 许可协议授权。
