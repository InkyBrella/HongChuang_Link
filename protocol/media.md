# 低延迟无声屏幕投射与在途帧拥塞控制契约

本规范定义 HarmonyOS NEXT 客户端与 Windows 11 宿主之间的媒体平面协议（`WSS /v1/media/screen`），涵盖 32 字节大端媒体帧头格式、接收端确认（ACK）驱动的在途帧窗口与 0–3 级带防抖回滞降级状态机、横竖屏自适应与视口黑边剥离、跨平面文件传输令牌桶调度，以及六类停止来源与隐私窗口遮罩契约。

---

## 1. 媒体通道建立与安全边界

1. **连接与鉴权**：
   - 端点：`wss://<IPv4>:<port>/v1/media/screen?ticket=<wsTicket>`（强制 **TLS 1.3**）。
   - 升级鉴权与控制通道保持一致：优先消费 `POST /v1/auth/ws-ticket` 签发的 30 秒单次即焚票据 `wsTicket`（兑换一次立即销毁，重放返回 `401`），或请求头 `Authorization: Bearer <sessionToken>`；严禁通过 `?token=` 查询参数传递长期令牌（一律返回 `401`）。
   - 客户端使用按 `SHA-256(caDer)` 摘要隔离的专属根 CA 校验 TLS 握手；单主机同一时刻最多保持 1 个活跃投屏会话，新会话接入时自动发送 `screen.stop`（`replaced_by_new_session`）通知并关闭旧会话。
2. **显式系统授权与无声内录边界**：
   - 每次投屏均由 HarmonyOS 系统弹出屏幕共享隐私确认框，绝不绕过系统授权或依赖开发者 `hdc` 调试通道。
   - 按 `OH_AVScreenCapture` 接口约束配置内录音频参数（48 kHz 双声道）并显式关闭麦克风（`SetMicrophoneEnabled(false)`）；所有音频数据不读取、不编码、不写入任何网络报文，媒体通道仅承载单向 H.264 视频码流与反馈控制信令。
3. **横竖屏稳定采集与画布正立约束**：
   - 采集与编码采用 `OH_AVScreenCapture_StartScreenCaptureWithSurface` 零 CPU 拷贝直通硬件 `OH_VideoEncoder` 输入 `OHNativeWindow`：显式关闭虚拟屏幕物理尺寸动态翻转（`StrategyForCanvasFollowRotation(false)`）以保证输入硬件编码器的缓冲分辨率恒定，同时开启 `SetCanvasRotation(true)` 由系统合成器在固定画布内自动保持横竖屏画面正立。
   - 发起投屏时若手机已处于横屏（`90° / 270°`），直接以原生横屏分辨率（`1280×720` 或 `1920×1088`）启动编码；运行期旋转至正交方向时通过帧头 `Rotation` 与 `screen.start` 上报的物理屏幕宽高比在接收端自动剥离纯黑 letterbox/pillarbox 填充带。

---

## 2. 32 字节大端媒体帧头与二进制帧格式

媒体通道上行的每一条 WebSocket **二进制消息（Binary Frame）** 对应一个完整的视频访问单元（Access Unit）或一条纯隐私遮罩状态帧，单条消息最大上限为 **4 MiB（`4,194,304` 字节）**。前 **32 字节**为固定网络字节序（Big-Endian）帧头，其后紧接 H.264 Annex B 码流负载：

```text
 0                   1                   2                   3
 0 1 2 3 4 5 6 7 8 9 0 1 2 3 4 5 6 7 8 9 0 1 2 3 4 5 6 7 8 9 0 1
+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+
|   Magic 'H'   |   Magic 'L'   |  Version (1)  |     Flags     |  [0..3]
+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+
|                        Seq (uint32 BE)                        |  [4..7]
+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+
|                                                               |
+                    CaptureTsUs (int64 BE)                     +  [8..15]
|                                                               |
+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+
|                                                               |
+                   EncodeDoneTsUs (int64 BE)                   +  [16..23]
|                                                               |
+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+
|       Width (uint16 BE)       |      Height (uint16 BE)       |  [24..27]
+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+
|     Rotation (uint16 BE)      | TemporalLayer |DegradationLvl |  [28..31]
+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+
|                  H.264 Annex B Payload (0..N B)               |  [32..]
+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+
```

### 字段语义与标志位定义

| 字节偏移 | 字段名 | 类型 | 语义说明 |
| --- | --- | --- | --- |
| `0..1` | `Magic` | `uint8[2]` | 固定 ASCII `'H'` (`0x48`)、`'L'` (`0x4C`) |
| `2` | `Version` | `uint8` | 协议版本号，当前固定为 `1` |
| `3` | `Flags` | `uint8` | 位掩码：`0x01` = 关键帧（IDR）；`0x02` = 含序列/图像参数集（SPS/PPS）；`0x04` = 可无损丢弃的非参考增强层帧（`nal_ref_idc == 0`）；`0x08` = 隐私窗口遮罩激活 |
| `4..7` | `Seq` | `uint32 BE` | 会话内从 `1` 单调递增的帧序号（纯 `CODEC_DATA` 缓冲由发送端缓存并前置拼接到紧随的 IDR 帧合并发送，确保每条网络视频帧对应一幅完整画面） |
| `8..15` | `CaptureTsUs` | `int64 BE` | 采集时间戳（由 `CLOCK_MONOTONIC` 同源硬件 `pts` 差值或自适应锚点折算至手机侧 Unix 微秒基准） |
| `16..23` | `EncodeDoneTsUs` | `int64 BE` | 编码输出回调完成时刻（手机侧 Unix 微秒时间戳；`EncodeDoneTsUs - CaptureTsUs` 即为同机可精确测量的“采集→硬编完成”耗时） |
| `24..25` | `Width` | `uint16 BE` | 当前编码画面宽度（像素，按 16 对齐，如 `720`、`1280`、`1088` 或 `1920`） |
| `26..27` | `Height` | `uint16 BE` | 当前编码画面高度（像素，按 16 对齐，如 `1280`、`720`、`1920` 或 `1088`） |
| `28..29` | `Rotation` | `uint16 BE` | 手机当前屏幕旋转角度（`0` / `90` / `180` / `270`） |
| `30` | `TemporalLayer` | `uint8` | 时域分层层级：`0` 为基础层/关键帧，`1` 为 TSVC 增强层 |
| `31` | `DegradationLevel` | `uint8` | 发送端当前拥塞降级等级（`0..3`），在出队发往网络前实时写回，供接收端 HUD 同步观测 |

---

## 3. 媒体通道双向控制信令与接收端 ACK 反馈

除上行二进制视频帧外，`/v1/media/screen` 上的 UTF-8 **文本消息（Text Frame）** 承载轻量 JSON 会话信令与逐帧解码确认（单条文本帧上限 `16 KiB`）：

| 方向 | JSON 负载示例 | 语义说明 |
| --- | --- | --- |
| 发送端 → 接收端 | `{"type":"screen.start","width":720,"height":1280,"fps":30,"bitrate":4000000,"tsvc":true,"displayWidth":1272,"displayHeight":2860}` | **仅在用户通过系统录屏隐私授权确认、采集进入 `STARTED` 推流态后发送**（绝不在等待授权阶段提前误报），通知投屏会话参数与可选物理屏幕尺寸；桌面端随即唤起投屏窗口进入等待首帧状态 |
| 发送端 → 接收端 | `{"type":"screen.keepalive"}` | 在等待系统录屏授权（`awaitingConsent`）或推流期间画面持续静止超过 10 秒无新编码帧产出时发送的应用层保活帧，刷新服务端 30 秒空闲计时器，避免授权弹窗停留超过 30 秒触发空闲断线 |
| 发送端 → 接收端 | `{"type":"screen.privacy","masked":true}` | 手机进入或退出系统密码/隐私保护场景，通知桌面端立即叠加或解除隐私遮罩 |
| 发送端 → 接收端 | `{"type":"screen.stop","reason":"phone_user_stop \| STOPPED_BY_USER \| STOPPED_BY_CALL"}` | 手机侧停止投屏，桌面端立即清屏并释放解码缓冲 |
| 接收端 → 发送端 | `{"type":"screen.ack","seq":42,"recvTsUs":1765624000123456,"decodeUs":1580,"convertUs":1490,"droppedRender":false}` | 接收端每处理完一帧回传的解码确认帧（驱动发送端在途窗口滑动） |
| 接收端 → 发送端 | `{"type":"screen.stop","reason":"pc_operator_stop \| window_closed \| device_revoked"}` | 桌面端操作员停止、关闭窗口或撤销设备，手机收到后立即停止采集编码与后台长时任务 |

### 接收端 ACK 驱动的在途帧窗口与 0–3 级带防抖回滞控制

由于用户态 WebSocket 接口无法直接观测 TLS 库缓冲与内核 TCP 发送缓冲的积压深度，系统通过接收端 `screen.ack` 构建应用层闭环流控：

- **核心状态量**：
  - 在途未确认帧数 $\text{InFlight} = \text{已发往 WebSocket 但尚未收到 ACK 的帧数}$（窗口硬上限 `maxInFlight = 4`）；
  - 最老未确认帧年龄 $\text{OldestAgeMs} = t_{\text{now}} - t_{\text{sent}}(\min \text{UnackedSeq})$。
- **窗口截留**：当 $\text{InFlight} \ge 4$ 时，新编码帧绝不写入 WebSocket，而是截留在应用层有界待发队列 `pendingQueue`（硬上限 `8` 帧）中，使应用层保有入网前择优丢帧或清空重置的主动权。
- **分级降级与回滞恢复规则**：

| 降级等级 | 进入条件 | 控制动作 |
| --- | --- | --- |
| **L0 正常** | 基线状态 | `30 fps`，`qpMin = 22`，全额目标码率 |
| **L1 轻度** | $(\text{InFlight} \ge 4 \lor \text{OldestAgeMs} > \max(120\text{ ms}, \text{CalmBaselineRtt} + 80\text{ ms}))$ 持续满 `200 ms` 防抖 | `qpMin = 24`；若硬件开启 TSVC 且当前 $(\text{InFlight} \ge 3 \lor \text{Pending} \ge 2)$，在入网前无损丢弃带 `Droppable (0x04)` 标志的增强层帧；若不支持 TSVC 则调用 `SetMaxVideoFrameRate(15)` |
| **L2 中度** | 处于 L1 期间 $(\text{InFlight} \ge 3 \lor \text{OldestAgeMs} > \max(120\text{ ms}, \text{CalmBaselineRtt} + 80\text{ ms}))$ 连续保持满 `600 ms`（宽松期自动重置计时） | 通过编码器随帧参数抬高量化下限 `qpMin = 34`，并将目标码率下调至基线的 `60%` |
| **L3 重度** | $(\text{InFlight} \ge 4 \land \text{Pending} \ge 4)$ 或 $(\text{InFlight} \ge 3 \land \text{OldestAgeMs} > \max(450\text{ ms}, \text{CalmBaselineRtt} + 350\text{ ms}))$ | 立即清空 `pendingQueue`，置 `awaitingKeyFrame = true` 跳过后续非关键帧，同时请求编码器立即输出 IDR 关键帧（开启硬件 TSVC 时严格仅通过随帧 `OnNeedInputParameter` 通道注入 `REQUEST_I_FRAME = 1`，避免并行调用 `SetParameter` 产生双 IDR 或扰乱 TSVC 参考关系），`maxFps = 15`、`qpMin = 36`，码率下调至 `50%` |
| **回滞恢复与防震荡退避** | 满足 $(\text{InFlight} \le 2 \land \text{OldestAgeMs} \le \text{recoverLimit})$ 或 $(\text{InFlight} \le 1 \land \text{OldestAgeMs} \le \text{recoverLimit} + 30\text{ ms})$（其中 $\text{recoverLimit} = \max(100\text{ ms}, \text{CalmBaselineRtt} + 45\text{ ms})$），连续保持满恢复等待窗口（基础 `1500 ms`，若回退后 `8 s` 内再次升级则按指数加倍退避 `1.5s → 3s → 6s → 12s`） | 每次平稳回退 1 级（`L3 → L2 → L1 → L0`）；基线 RTT 仅从最近 20 秒非拥塞空闲样本滑动统计（避免持续堵车污染基线），防止中等受限带宽反复震荡与高基线 RTT 链路卡死 |

- **接收端“解码不可跳、呈现可跳”与微突发吸收**：接收端专用解码通道对 `1–3` 帧局域网/调度微突发平滑顺序解码呈现；当排队深度达到 `>= 5` 帧时，标有 `Droppable (0x04)` 的非参考增强层帧可连同解码一并跳过；当解码完成后排队仍 `>= 4` 帧时，保持 DPB 参考帧链完整解码但跳过该旧帧的 `NV12 → BGRA` 转换与位图上屏，仅转换呈现最新一帧。

---

## 4. 跨平面调度与链路上限基准端点

### 4.1 跨平面文件传输令牌桶限速
当服务端存在活跃的 `/v1/media/screen` 会话且限速调度器处于开启状态（默认开启，基线速率 `8 MiB/s`）时，数据平面的上传分块流（`PUT /v1/uploads/{id}/chunks/{offset}`）与下载分块流（`GET /v1/offers/{id}/chunks/{offset}`）自动按 `64 KiB` 粒度经过共享令牌桶 `TransferTrafficLimiter` 节流，防止大文件批量 TCP 流填满无线路由器队列拖高实时投屏尾延迟；投屏会话结束即刻恢复无锁直通。

- **动态调度诊断端点**：`POST /v1/diagnostics/media-throttle`（需 Bearer 认证）
  - **生产默认封堵**：生产持久化宿主默认 `AllowDiagnosticsThrottleMutation = false`，调用时直接返回 `403 {"code":"diagnostics_control_disabled"}`，防止远端已配对手机改写全局跨平面限速器；仅自动化测试或显式开启诊断控制时允许调整。
  - **速率范围**：`TransferTrafficLimiter.Configure` 将 `rateBytesPerSecond` 钳位至 `[262144, 268435456]`（`256 KiB/s` ~ `256 MiB/s`）。
  - 请求体：`{"enabled": true, "rateBytesPerSecond": 8388608}`
  - 响应（`200 OK`）：`{"enabled": true, "rateBytesPerSecond": 8388608, "activeScreenSessions": 1, "isThrottlingActive": true}`

### 4.2 零磁盘 I/O 内存吞吐基线端点
供客户端与参考探针在同一 TLS 1.3 链路上剥离磁盘读写影响、标定网络传输上限：
- `POST /v1/diagnostics/throughput-sink`（需 Bearer 认证，单次最大 256 MiB）：服务端以池化 `64 KiB` 缓冲排空请求体，返回 `{"bytes": ..., "elapsedMs": ..., "mbps": ...}`。
- `GET /v1/diagnostics/throughput-source?bytes=<1..268435456>`（需 Bearer 认证）：服务端循环写出静态内存缓冲直至指定字节数，返回 `application/octet-stream`。

---

## 5. 六类停止来源清屏保证

以下任一停止事件触发时，接收端必须立即终止解码循环、显式清零像素缓冲、置空 `WriteableBitmap` 并隐藏视频舞台（绝不保留最后一帧历史画面），发送端同步释放采集编码器与后台长时任务：
1. 用户点击 HarmonyOS 系统状态栏录屏胶囊停止（`STOPPED_BY_USER`）或系统通话/切换用户打断；
2. 用户在 HarmonyOS 应用「共享屏幕」页点击「停止共享」；
3. 操作员在 Windows 投屏窗口点击「结束共享」按钮；
4. 操作员直接关闭 Windows 投屏窗口；
5. 局域网断开导致媒体通道 30 秒空闲超时或套接字异常断开；
6. 任一端执行设备撤销（`DELETE /v1/devices/{id}` 或本机操作员移除配对）。

---

本文档采用 [CC BY-SA 4.0](../LICENSE-docs) 许可协议授权。
