# 局域网发现与生命周期控制通道契约

本规范定义 UDP 45876 局域网设备发现、端点变更自愈、显式设备撤销，以及 `WSS /v1/control` 持久控制通道的帧协议与前后台生命周期策略。

---

## 1. UDP 局域网发现（端口 `45876`）

### 1.1 网络边界与抗滥用约束
- **单网卡子网绑定与广播回退**：Windows 宿主 `LanDiscoveryService` 优先绑定用户在 WinUI 中选定的监听网卡 IPv4 地址，并优先向该接口计算出的子网定向广播地址与持久设备表中的 `LastKnownIp:45876` 发送探测；仅在未绑定特定网卡或所选接口无可用子网定向广播地址时回退至 `255.255.255.255`（`IPAddress.Broadcast`）。
- **公用网络广播抑制**：Windows 端通过系统网络位置感知（NLA `INetworkListManager` COM 接口）检测所选网卡类别；当网络为 `Public`（公用网络）时默认抑制周期广播并在界面提示防火墙拦截风险，仅在用户手动扫描或单播响应时发包。
- **容量、窗口与限流边界**：
  - 双端统一采用 **30 秒过期窗口**；**不接受任何未认证的 `hcl_bye` 下线帧**，防止局域网伪造报文秒删合法设备。
  - 发现缓存上限为 **32 条**（Windows 单源 IP 最多 4 条，HarmonyOS 单源 IP 最多 2 条），超出时淘汰最旧条目；对同一源 IP 的 `hcl_probe` 回复实施冷却限流，UI 刷新通知以 500ms 节流。
- **手机端隐私、功耗与套接字生命周期保护**：
  - HarmonyOS 端**不进行后台或主页周期广播**，且在 UDP 报文中仅使用每次启动随机生成的临时发现 ID（`hm-<hex>`），绝不广播长期设备标识符 `clientInstanceId`。
  - UDP `45876` 套接字创建采用单飞锁（`ensureSocketPromise`）、代际校验与关闭等待（`closingSocketPromise`），在 `bind()` 之前注册 `message`（外包 `try/catch`）、`error`、`close` 监听；退后台（`stopPhoneDiscoveryResponder`）或关闭自动扫描时立即关闭释放套接字，回前台或手动扫描时干净重建，杜绝并发双套接字孤儿泄漏与长期驻留导致 `rx_queue` 满溢停读。
  - 收到电脑 `hcl_beacon` 时仅缓存 `(ip, httpsPort, deviceName)`，**不自动并发请求 HTTPS 接口**；仅当用户主动点击某台候选电脑发起配对时，才单点请求 `GET /v1/discover/info`。

### 1.2 UDP 帧格式（UTF-8 JSON，不含任何凭据）

```json
{ "type": "hcl_beacon", "version": 1, "instanceId": "<serverId 或临时 ID>", "deviceName": "我的电脑", "platform": "windows", "httpsPort": 8443 }
{ "type": "hcl_probe", "version": 1 }
{ "type": "hcl_connect", "version": 1, "serverId": "<电脑 serverId>", "deviceId": "<目标配对 deviceId>" }
```

- `hcl_connect` 为电脑端点击「连接」时向已配对手机 `LastKnownIp:45876` 发送的单播唤醒提示：手机端设有 5 秒冷却限流，且当用户此前主动点击了「断开连接」（`manuallyDisconnected == true`）、应用处于后台挂起状态或自动连接策略不允许（`autoConnectMode == "never"`，或 `defaultOnly` 模式下目标非默认电脑）时严格忽略该唤醒帧，直至用户手动恢复连接。

### 1.3 `GET /v1/discover/info`（未认证引导预览）

返回 `200 OK`：

```json
{
  "version": 1,
  "serverId": "...",
  "deviceName": "我的电脑",
  "platform": "windows",
  "httpsPort": 8443,
  "caDer": "<Base64 根 CA DER>",
  "spkiSha256": "<Base64 服务端叶公钥 SHA-256>",
  "serverKeyTier": "tpm2 | dpapi | ephemeral"
}
```

此端点仅作为免扫码配对前的候选参数预览，本身不建立信任，必须经 [Commit-Reveal 6 位 SAS 核验](pairing-and-auth.md#2-免扫码请求配对commit-reveal-6-位-sas-数字比较)双端确认后才可采信。

---

## 2. 身份自检、换地址自愈与双向撤销

### 2.1 `GET /v1/devices/self` 与电脑换 IP/端口自愈
携带 `Authorization: Bearer <sessionToken>` 请求，有效返回 `200 OK`：

```json
{
  "deviceId": "...",
  "serverId": "...",
  "deviceName": "我的电脑",
  "serverKeyTier": "tpm2 | dpapi | ephemeral",
  "clientKeyTier": "huks_tee | software | symmetric"
}
```

`serverKeyTier` 与 `clientKeyTier` 的含义见[双端硬件信任根档位](pairing-and-auth.md#5-双端硬件信任根档位)。

- **防误删保护**：当手机收到 `401 Unauthorized` 或控制通道的 `revoked` 帧时，仅将本地记录标记为 `needsRepairing = true` 并在卡片展示「需重新配对」原因提示，**绝不静默删除用户已配对电脑记录**。
- **换地址安全自愈**：当电脑局域网 IP 或端口变更（由已配对 `serverId` 的 UDP 信标提示，或由用户在手机卡片点击「更新地址」手动输入）时，手机必须先使用**原配对保存的 `caDer` 与 `spkiSha256` PIN** 向新端点请求 `GET /v1/devices/self`，核验 TLS 1.3 钉扎通过且返回的 `serverId` 与本地完全一致后，才更新持久化的 `address:port`。

### 2.2 `DELETE /v1/devices/{deviceId}`（显式撤销）
携带 `Authorization: Bearer <sessionToken>` 请求。服务端强制校验调用者令牌所属设备 ID 与路径 `{deviceId}` 一致（**设备只能撤销自身**，跨设备调用返回 `403 {"code":"forbidden"}`；电脑端操作员可从本机界面撤销任意设备）。

撤销立即执行以下原子清理：
1. 从持久 `DeviceStore` 移除该设备记录；
2. 立即作废该设备所有内存 `sessionToken` 与 `wsTicket`；
3. 向其活跃 `/v1/control` 连接推送 `{"type":"revoked","deviceId":"..."}` 并在 1.5 秒上限内强制关闭底层套接字；
4. 后续任何数据或控制请求均立即返回 `401`；
5. 清除该设备所有未完成的上传任务及其临时数据（见[按设备隔离的上传任务](resumable-upload.md#13-按设备隔离的上传任务)）；
6. 清空该设备的有界事件队列（`EventLogStore.PurgeDevice`）与关联的消息幂等去重索引。

### 2.3 `GET /v1/diagnostics/conn-stats`（连接复用计数）
携带 `Authorization: Bearer <sessionToken>` 请求，未认证返回 `401`。持久宿主在 Kestrel TLS 握手之前统计新建 TCP 连接数，并在应用层统计 HTTP 请求数（两者均为宿主启动以来的累计值，包含本次请求）：

```json
{ "status": "ok", "protocolVersion": 1, "tcpConnections": 12, "httpRequests": 57, "serverKeyTier": "dpapi" }
```

该端点用于对比“每请求新建会话（V1）”与“每台已配对电脑一个长期 `rcp.Session`（V2）”的连接开销。

---

## 3. 持久控制通道 `WSS /v1/control`

### 3.1 升级鉴权与首帧服务端钉扎证明
- 强制 **TLS 1.3**。升级请求使用单次即焚、30 秒有效的查询票据 `wss://<IPv4>:<port>/v1/control?ticket=<wsTicket>`（兑换一次立即从服务端字典销毁，重放必返 `401`），或请求头 `Authorization: Bearer <sessionToken>`。
- **禁止长凭据入 URL**：携带 `?token=` 查询参数的请求一律直接拒绝并返回 `401`。
- **客户端 CA 文件按摘要隔离**：HarmonyOS 客户端落盘供 WebSocket TLS 校验的根 CA PEM 文件名必须携带 `SHA-256(caDer)` 前 12 位十六进制摘要（`control-ca-<deviceId>-<caHash12>.pem`），防止电脑重装换证或切换设备时读取陈旧证书缓存。
- 升级成功后，服务端发送携带当前设备最新事件序号 `latestSeq` 的 `hello` 首帧（注：`serverPublicKey` 与 `serverProof` 仅在通过 `?ticket=<wsTicket>` 票据升级时填充，使用 `Authorization: Bearer <sessionToken>` 直接升级时为 `null`）：

```json
{
  "type": "hello",
  "version": 1,
  "serverId": "...",
  "deviceName": "我的电脑",
  "deviceId": "...",
  "autoConnectMode": "defaultOnly",
  "hasActiveOffer": false,
  "serverEpoch": "9f1e2d3c4b5a69788796a5b4c3d2e1f0",
  "latestSeq": 12,
  "serverPublicKey": "<Base64 服务端 SPKI DER>",
  "serverProof": "<Base64 服务端私钥对双向随机数的签名>",
  "serverKeyTier": "tpm2 | dpapi | ephemeral"
}
```

手机端核验 `SHA-256(serverPublicKey) === pairing.pin` 且 `serverProof` 对以下双向转录（域前缀后与 `deviceId` 后均以单字节 `0x00` 分隔，与 `DeviceSessionAuth.BuildWsHelloTranscript` 逐字节一致）验签通过后，并复查连接未被中途关闭或替换，才将该连接标记为 `authenticated = true` / `online = true`；校验不通过立即断开并标为需重新核验：

$$\text{Transcript}_{\text{ws-hello}} = \text{UTF8}(\text{"hcl-ws-hello-v1"}) \parallel 0x00 \parallel \text{UTF8}(\text{deviceId}) \parallel 0x00 \parallel \text{clientNonceBytes} \parallel \text{serverNonceBytes}$$

### 3.2 控制帧规格

控制帧严格作用于当前已认证连接自身的 `deviceId`（客户端忽略 `deviceId` 与当前连接不符的控制指令）：

| 方向 | 帧负载示例 | 语义说明 |
| --- | --- | --- |
| 客户端 → 服务端 | `{"type":"hello","deviceName":"...","clientInstanceId":"...","batteryPercent":82,"isCharging":true}` | 同步手机显示名称与首次实例绑定；可选内联电量与充电状态 |
| 客户端 → 服务端 | `{"type":"ping","ts":1733800000000,"batteryPercent":82,"isCharging":false}` | 应用层心跳探测；可选内联电量与充电状态 |
| 服务端 → 客户端 | `{"type":"pong","ts":1733800000000}` | 心跳回显 |
| 客户端 → 服务端 | `{"type":"clock.sync","t1":1765623360123456}` | 四时间戳时钟同步探测（`t1` 为客户端发送时刻 Unix 微秒时间戳） |
| 服务端 → 客户端 | `{"type":"clock.sync.ack","t1":1765623360123456,"t2":1765623362016100,"t3":1765623362016145}` | 时钟同步回显（`t2`、`t3` 分别为服务端收到与回发时刻 Unix 微秒时间戳） |
| 服务端 → 客户端 | `{"v":1,"seq":5,"id":"...","ts":1765623365000,"type":"offer_changed","active":true,"offerId":"...","fileName":"...","size":1048576,"queueIndex":1,"queueTotal":3,"payload":{...}}` | 电脑发布或取消分享文件时写入各已配对设备事件队列并单播推送（顶层保留兼容字段，`payload` 携带标准事件体；多文件分别发送时可选携带 `queueIndex`/`queueTotal`） |
| 服务端 → 客户端 | `{"v":1,"seq":6,"id":"...","ts":1765623400123,"type":"message.new","payload":{"messageId":"...","kind":"text","title":"...","content":"...","createdAtMs":1765623400123,"senderName":"..."}}` | 电脑向该特定手机发送文本或链接消息（严格单设备入队与单播，详见 [messages.md](messages.md)） |
| 客户端 → 服务端 | `{"type":"message.ack","messageId":"...","seq":6}` | 手机确认已持久化接收电脑消息，服务端据此标记 `DeliveredToPeer = true` |
| 服务端 → 客户端 | `{"type":"preferences","autoScanEnabled":true,"autoConnectMode":"defaultOnly"}` | 同步三级自动连接策略（`never` \| `defaultOnly` \| `allPaired`） |
| 服务端 → 客户端 | `{"type":"disconnect","deviceId":"..."}` | 手动断开控制连接，**保留配对关系**并置手动断开标志抑制自动重连 |
| 服务端 → 客户端 | `{"type":"revoked","deviceId":"..."}` | 配对已被撤销，关闭连接并在客户端置 `needsRepairing = true` |
| 服务端 → 客户端 | `{"type":"remote_control_state","enabled":false,"reason":"disabled"}` | 通知手机端当前单向遥控授权状态（仅服务端注入 `IRemoteInputHandler` 后发送，详见 §3.5） |
| 客户端 → 服务端 | `{"type":"remote_input","kind":"move","dx":12,"dy":-6}` | 经授权的单向无线触控板与 PPT/媒体遥控指令（严格白名单与限流，详见 §3.5） |

**手机电量与充电状态内联同步（纯内存态）**：
- HarmonyOS 端通过 `@kit.BasicServicesKit` 的 `batteryInfo` 读取 `batterySOC` 与 `chargingStatus`，在 `hello` 与 `ping` 帧中按需携带可选字段 `batteryPercent`（`0..100` 整数）与 `isCharging`（`boolean`）；缺失或越界时服务端安全忽略，不影响既有握手与心跳。
- Windows 服务端 `ControlChannelHub` 仅在内存中保存各在线设备的最新电量快照，**不落盘写入设备账本**；设备断连、连接替换或授权撤销时立即清除对应条目。

**验签前下行控制帧暂存回放**：
- 服务端在推送 `hello` 后可能紧随下发 `remote_control_state` 等状态帧。HarmonyOS 端维护每连接有界缓冲队列 `pendingFramesBeforeAuth`（上限 `32` 帧），在 `serverProof` 钉扎验签完成前按序暂存非 `hello` 下行帧，验签通过后再依次回放，避免重连瞬间的状态帧丢失。

**四时间戳微秒级时钟偏移估计（供跨端事件对齐与阶段 P4 媒体分跳延迟标定）**：
- 客户端在控制通道认证后立即发起一次并以 **5 秒**间隔采样发送 `clock.sync`，记录本地接收 `clock.sync.ack` 时刻 $t_4$（使用单调运行时间计算 RTT，攒满 **8 个有效样本**收敛后自动降频至 **60 秒**低功耗巡检）。
- 单次往返时延 $\text{RTT} = (t_4 - t_1) - (t_3 - t_2)$，服务端相对客户端的时钟偏移 $\theta = \frac{(t_2 - t_1) + (t_3 - t_4)}{2}$。
- 客户端采用滑动窗口保留最近 **8 个样本**，选取其中 **$\text{RTT}$ 最小**的样本作为当前最优时钟偏移估计（消除 Wi-Fi 突发排队抖动带来的不对称偏差）。

### 3.3 保活超时、指数退避与鸿蒙前后台生命周期
- **空闲检测**：服务端接收循环设 **45 秒空闲超时**，超时未收到任何帧即关闭连接并标记设备离线；HarmonyOS 客户端启用 WebSocket 原生心跳（`pingInterval: 20, pongTimeout: 15`）及 45 秒入站活性检查。
- **零空转指数退避**：所有目标电脑均在线时重连定时器完全停止（0 轮询）；离线重连采用独立单次 `setTimeout` **指数退避（1s → 2s → 4s → 8s → 16s → 上限 30s）**，并在系统网络恢复（`netAvailable`）或收到已配对电脑 UDP 信标时立即重置退避发起连接。
- **顺应后台冻结策略与传输长时任务**：
  - 默认情况下，当应用退至后台（`EntryAbility.onBackground` / `onPageHide`）且当前无进行中的上传、下载或投屏任务时，客户端主动挂起关闭控制通道（属于预期的“后台挂起”状态而非异常断线）；回到前台后按自动连接策略即时恢复、冲刷待发消息队列并补拉后台期间错过的服务端事件。
  - **可选「后台保持连接（`multiDeviceConnection`）」待命模式（默认关闭）**：用户显式开启且仍存在至少一台未失效的已配对电脑时，退至后台保留 `multiDeviceConnection` 长时任务（系统托管常驻通知）与 UDP `45876` 发现应答器，电脑断开或闪断后仍可从电脑端手动发起 `hcl_connect` 重连；关闭开关、撤销/删除全部配对或系统触发 `continuousTaskCancel` 时立即释放并回落挂起。后台实时收到电脑文本、文件或撤销授权时，分别经 `LEVEL_HIGH` 通知槽位（`SOCIAL_COMMUNICATION` / `SERVICE_INFORMATION`）与独立通知 ID（`2101`/`2102`/`2103`）发布系统顶部横幅通知并携带 `hcl_quick_action` `WantAgent` 直达对应页面。
  - 当存在活跃的大文件上传、下载或无声屏幕投屏会话时，`BackgroundTransferService` 以多模式引用计数方式统一协调 HarmonyOS 数组版 `startBackgroundRunning` / `updateBackgroundRunning`（按需动态组合 `["dataTransfer"]`、`["audioRecording"]` 或两者并存），采用系统返回的 `ContinuousTaskNotification.notificationId`（低版本平滑回退固定通知 ID）按 800ms 节流推送 `NOTIFICATION_CONTENT_SYSTEM_LIVE_VIEW`（`typeCode: 8`、`SlotType.LIVE_VIEW`、`downloadTemplate`）实况窗进度通知（系统环境不支持时平滑回退 `BASIC_TEXT`），并监听 `continuousTaskCancel` 系统取消事件（触发时主动停止投屏采集并安全暂停在途上传/下载且保留已落盘 `.part` 与续传草稿）；同时 `PairingAsset` 采用 `DEVICE_FIRST_UNLOCKED`（首次解锁后可读）访问级别，确保熄屏锁屏期间后台续传与投屏控制通道不因凭据锁定而中断。

### 3.4 每设备单调序号事件队列、服务端纪元与字节预算分页补拉（`GET /v1/events`）

为解决手机退后台挂起或短暂断网期间错过服务端状态变更（如电脑发布/取消分享、电脑发来文本/链接消息）的问题，服务端 `EventLogStore` 为每台已配对设备维护独立的有界单调递增事件队列，并每次启动生成随机 32 位十六进制纪元标识 `serverEpoch`：

- **容量与编号**：每台设备独立从 `seq = 1` 单调递增，默认保留最近 **256 条**事件（`DefaultMaxEventsPerDevice = 256`）。广播类事件（如 `offer_changed`）在多台已配对设备间共享同一 32 位十六进制事件 `id`，但在各设备队列中拥有各自独立的连续 `seq`；私密单播事件（如 `message.new`）仅写入目标设备自身的队列。
- **补拉请求与字节预算分页**：`GET /v1/events?after=<afterSeq>&limit=<1..256>&maxBytes=<>=1024>`（携带 `Authorization: Bearer <sessionToken>`，`after` 默认 `0`，`limit` 默认 `100`、上限 `256`，`maxBytes` 默认 **128 KiB（`131072` 字节）**）。服务端按估算 UTF-8 字节数累计装载事件（首条匹配事件无条件保底返回，超出预算或条数上限时置 `hasMore = true`），确保单次 HTTP JSON 响应安全低于鸿蒙客户端 `256 KiB` 接收缓冲上限。
- **响应格式（`200 OK`）**：

```json
{
  "deviceId": "Fsj_bYiLv_s3eZI43uKJIw",
  "serverEpoch": "9f1e2d3c4b5a69788796a5b4c3d2e1f0",
  "afterSeq": 4,
  "latestSeq": 6,
  "truncated": false,
  "hasMore": false,
  "events": [
    {
      "v": 1,
      "seq": 5,
      "id": "a1b2c3d4e5f60718293a4b5c6d7e8f90",
      "type": "offer_changed",
      "ts": 1765623365000,
      "payload": { "active": true, "offerId": "...", "fileName": "report.pdf", "size": 2097152 }
    }
  ]
}
```

- **截断检测与服务端重启纪元自愈**：
  - 若客户端传入的 `afterSeq` 落后过多、已有部分旧事件被环形淘汰，响应中 `truncated` 置为 `true` 并按字节预算分页返回留存窗口事件。
  - 当服务端进程重启时，新实例生成全新的 `serverEpoch`，并在启动阶段自动扫描持久化 `MessageStore` 中所有 `deliveredToPeer == false` 的离线 `pc_to_phone` 消息重新挂入对应设备的事件队列；客户端在收到 `hello.serverEpoch` 或 `/v1/events` 的 `serverEpoch` 变化时，**无论新序列号高低均立即将本地游标归零并清空旧纪元事件 ID 表**，循环跟随 `hasMore == true`（最多 32 页）从 `after=0` 完整补拉未送达事件。若某次补拉因网络闪断中途失败，客户端将把该设备标记为缺口未补齐状态，禁止后续实时控制帧将 `last-seq` 越过未补齐缺口推进，并在下次可达时重试补拉，避免中间消息被静默跳过。

### 3.5 无线触控板与 PPT/媒体单向安全遥控契约

为在不新增监听端口、不额外开放防火墙规则且不提权的前提下支持课堂演示与办公遥控，本协议在既有已认证 `WSS /v1/control` 通道内复用双向 JSON 帧实现**手机 → 电脑单向安全遥控**（不提供电脑反向控制手机，也不支持任意键码、文本输入或宏命令）。

#### 3.5.1 授权状态通知（下行 `remote_control_state`）
- 帧格式：`{"type":"remote_control_state","enabled":true,"reason":"enabled"}`（`reason` 为可选字段）。
- `reason` 枚举白名单：`"enabled"` | `"disabled"` | `"uipi_blocked"` | `"disconnected"` | `"revoked"`。
- **向后兼容约束**：仅当宿主注入 `IRemoteInputHandler` 实现后才在握手完成、开关切换、拦截、断连或撤销时发送 `remote_control_state`，未启用遥控能力的宿主或测试替身行为保持不变。

#### 3.5.2 输入指令严格 Schema 与白名单（上行 `remote_input`）
- 服务端 `RemoteInputProtocol.ParseAndValidate` 对载荷执行严格解析：**`MaxDepth = 4`**，拒绝未知字段、重复属性名与非有限浮点数（`NaN`、`Infinity`）。
- 允许的四类 `kind` 及其唯一合法字段如下：

| `kind` | 必选字段与值域约束 | 语义说明 |
| --- | --- | --- |
| `"move"` | `dx`, `dy` ∈ `[-320, 320]`（有限数值） | 相对光标位移（供触控板移动与按住拖拽） |
| `"scroll"` | `dy` ∈ `[-600, 600]`（有限数值） | 垂直滚轮偏移 |
| `"click"` | `button` ∈ `left` \| `right` \| `double_left` \| `left_down` \| `left_up`（共 **5** 项） | 鼠标点击及拖拽按下/抬起配对操作 |
| `"key"` | `action` ∈ `ppt_prev` \| `ppt_next` \| `ppt_start` \| `ppt_exit` \| `ppt_black` \| `media_play_pause` \| `media_prev` \| `media_next` \| `vol_up` \| `vol_down` \| `vol_mute`（共 **11** 项） | PPT 演示与媒体音量安全动作白名单（严禁任意 VK/扫描码与文本宏） |

#### 3.5.3 单调滑动窗口限流与安全豁免
- 服务端 `RemoteInputRateLimiter` 按设备与指令类别执行基于单调时钟的 1 秒滑动窗口限流：
  - `move`：上限 **`120` 次/秒**
  - `scroll`：上限 **`60` 次/秒**
  - `click` / `key`：上限 **`20` 次/秒**
- **防卡键安全豁免**：`kind = "click"` 且 `button = "left_up"` 的释放指令豁免限流，防止高频操作后抬起事件被丢弃导致鼠标左键持续卡死在按下态。

#### 3.5.4 执行侧安全边界与急停清理
- Windows 桌面端 `Win32RemoteInputInjector` **默认关闭**，通过 `user32.dll` `SendInput` 注入经白名单校验的输入事件。
- **严格遵守 Windows UIPI**：当前景焦点为更高完整性级别（管理员/提权）窗口且 `SendInput` 被拦截时，服务端立即下发 `remote_control_state(enabled=<当前授权状态，通常为 true>, reason="uipi_blocked")`（保持授权开关开启以便焦点离开提权窗口后恢复控制），绝不请求提权或尝试绕过系统完整性隔离。
- 无论通过开关关闭、通道断连、连接替换、设备撤销还是界面「一键急停」停止遥控，服务端均自动调用 `ReleaseHeldInputs()` 释放任何尚处于按下状态的输入。

---

本文档采用 [CC BY-SA 4.0](../LICENSE-docs) 许可协议授权。
