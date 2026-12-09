# 局域网发现与持久控制通道契约（3A）

本文件定义 3A 阶段新增的局域网自动发现、免扫码请求配对、多设备持久凭据、显式撤销与 `/v1/control` 持久控制通道。所有 HTTPS 与 WSS 端点仍使用持久根 CA 签发的服务端证书，客户端按 CA 链、IP SAN 与公钥 PIN 校验。发现帧与配对请求绝不携带凭证或私钥。

免扫码配对使用 **Commit-Reveal SAS（短认证字符串）**：手机先提交对随机数 `Np` 的承诺 `commit`，宿主返回自己的随机数 `Ns`，手机再揭示 `Np`。两端用同一公式 `ComputeSasCode(...)` 各自算出同一个 6 位核验码，由用户在两块屏幕上人工比对并确认后，才在手机上保存 CA/PIN 与凭证。`GET /v1/discover/info` 只是 TLS 之上的**未认证引导预览**，本身不建立信任；真正的信任绑定来自 SAS 推导与双端人工确认，任何 CA/PIN 或凭证都必须在此确认之后才落盘。

## 持久身份

Windows 宿主在 `%LOCALAPPDATA%\HongChuangLink`（测试可注入目录）持久保存：

- 长期根 CA（ECDSA P-256 自签 CA，PFX 经 DPAPI 加密保存）。
- 稳定 `serverId`。
- 服务端长期密钥（DPAPI 加密）。

每次在具体 IPv4 启动宿主时，使用持久 CA 与持久服务端密钥动态签发含当前 IP SAN 的短期服务端证书。证书有效期 12 小时。宿主持续运行时，证书剩余不足 1 小时后到来的新连接，会拿到用同一把服务端密钥重新签发的证书；公钥 PIN 不变，手机不需要做任何事，已建立的连接不受影响。因此已配对设备在宿主重启、端口更换或 IP 变化（手机更新地址后）后仍信任同一 CA，无需重新扫码。`ProbeIdentity.Create` 与 `CreateForPairing` 保留用于旧测试与一次性探针。

身份文件与设备表（`devices.json`）都按“写临时文件、刷盘、改名”的顺序保存。启动时如果其中某个文件存在但无法读取，宿主不会覆盖它：原文件改名为 `<文件名>.unreadable-<UTC 时间>` 保留，再生成新的身份或从空设备表开始，并在状态信息里提示。此时原有配对全部失效，手机需要重新配对。

## UDP 局域网发现（端口 45876）

- 绑定 `ReuseAddress`，绑定失败时不阻塞主宿主启动。
- 当 `AutoScanEnabled` 为真时，宿主运行期间每 5 秒向 `255.255.255.255:45876` 与各网卡子网广播地址发送 `hcl_beacon`，并向持久列表中已知设备的 `LastKnownIp:45876` 发送 `hcl_probe` 单播探测（解决 /22 等大子网广播隔离）。
- 收到 `hcl_probe` 立即单播回复 `hcl_beacon`。
- 维护最近 30 秒内收到的远端设备列表。

广播帧与探测帧为 JSON，仅含公开字段：

```json
{ "type": "hcl_beacon", "version": 1, "instanceId": "...", "deviceName": "...", "platform": "windows", "httpsPort": 8443 }
{ "type": "hcl_probe", "version": 1 }
```

- `instanceId`：与 `serverId` 一致，用于去重。
- 绝不包含任何凭证、私钥或文件信息。

固定端口 45876。`GET /v1/discover/info` 与 UDP 发现均用于预览临时信任参数。

## GET /v1/discover/info

返回 200：

```json
{
  "version": 1,
  "serverId": "...",
  "deviceName": "我的电脑",
  "platform": "windows",
  "httpsPort": 8443,
  "caDer": "MIIC...",
  "spkiSha256": "AbC..."
}
```

`caDer` 为 Base64 编码的 CA DER，`spkiSha256` 为 Base64 编码的服务端 SPKI SHA-256。此接口是 TLS 之上的未认证引导预览：手机可据此预填电脑名称与候选信任材料，但不得把它当作已建立的信任。CA/PIN 与凭证只有在后续 Commit-Reveal SAS 推导出两端一致的核验码并经人工确认后才会被保存。

## 免扫码请求配对（Commit-Reveal SAS）

完整流程分四步：`commit` → `reveal` → `poll` → `ack`。任何一步失败都可让用户改走二维码邀请。

### POST /v1/pair/requests（提交承诺）

请求体（≤ 1024 字节）：

```json
{
  "clientName": "我的手机",
  "platform": "harmonyos",
  "clientInstanceId": "...",
  "commit": "<64 位十六进制，即 SHA-256(Np)>",
  "clientPublicKey": "<可选，Base64 客户端公钥，≤ 512 ASCII 字符>"
}
```

- `clientInstanceId` 去除首尾空白后必须非空、≤ 128 字符且不含 `\0`，否则 `400 { "code": "invalid_instance_id" }`。
- `commit` 必须是 64 位十六进制（32 字节），否则 `400 { "code": "invalid_commit" }`。
- 最大挂起请求数 8，同一来源地址最多 2 个；`awaiting_reveal` 与 `pending` 都计入配额，超出返回 `429 { "code": "too_many_requests" }`。
- 同一来源地址、同一 `clientInstanceId` 再次请求时，它之前的挂起请求（`awaiting_reveal` 或 `pending`）作废，之后轮询为 `expired`。
- 成功返回 201：

```json
{
  "requestId": "...",
  "status": "awaiting_reveal",
  "ns": "<64 位十六进制，宿主随机数 Ns>",
  "pollToken": "<后续 reveal/poll/ack 必须携带>",
  "expiresInSeconds": 120
}
```

此时尚未通知电脑端弹出提示；请求在 `reveal` 成功后才进入 `pending`。

### POST /v1/pair/requests/{requestId}/reveal（揭示承诺）

请求头 `X-Pair-Token: <pollToken>`。请求体（≤ 1024 字节）：

```json
{ "np": "<64 位十六进制，手机随机数 Np>" }
```

- 宿主校验 `SHA-256(Np) == commit`。
- 成功：宿主计算核验码，请求转入 `pending`，通知电脑端，返回 200 `{ "requestId": "...", "status": "pending" }`。
- `requestId` 不存在：`404 { "code": "request_not_found" }`；`X-Pair-Token` 不符：`403 { "code": "forbidden" }`；请求不处于 `awaiting_reveal`：`409 { "code": "invalid_state" }`；`np` 与承诺不符：`400 { "code": "commit_mismatch" }`（该请求随即作废为 `rejected`）。

### SAS 核验码推导 `ComputeSasCode`

两端独立计算同一 6 位码：

```text
caHash = SHA-256(caDer 字节)
digest = SHA-256(
  "hcl-sas-v1" || caHash || spkiSha256 字节 ||
  UTF8(clientInstanceId) || 0x00 ||
  UTF8(clientPublicKey)  || 0x00 ||
  Ns 字节 || Np 字节
)
code = (大端 uint32(digest) % 1_000_000) 补零到 6 位
```

其中 `spkiSha256` 为 `GET /v1/discover/info` 的 `spkiSha256` 解 Base64 后的 32 字节；`Ns`、`Np` 为各自十六进制解的 32 字节。CA、公钥 PIN、客户端身份与双方随机数全部被绑定，中间人无法让两端显示相同核验码。

**必须由用户在手机端人工确认**：手机显示本地算出的核验码，用户与电脑端提示中的 6 位码逐一比对一致后才继续；不一致则放弃配对。电脑端在 UI 中显示同一核验码。

### GET /v1/pair/requests/{requestId}（轮询结果）

请求头 `X-Pair-Token: <pollToken>`。返回 200：

```json
{
  "requestId": "...",
  "status": "pending",
  "deviceId": null,
  "credential": null,
  "serverId": "...",
  "serverName": "我的电脑"
}
```

状态取值：

| status | 含义 | deviceId / credential |
| --- | --- | --- |
| `awaiting_reveal` | 已提交承诺，等待 reveal | 无 |
| `pending` | 已揭示、未审批且未超时 | 无 |
| `rejected` | 电脑端拒绝或承诺不符 | 无 |
| `expired` | 超过 120 秒未审批，或被同机新请求取代 | 无 |
| `approved` | 电脑端允许，凭证在领取窗口内 | 一次性 `deviceId` + `credential` |
| `redeemed` | 已确认或窗口过期，明文凭证已擦除 | 无 |

电脑端调用 `ApprovePairRequestAsync(requestId)` 允许后，宿主生成持久设备凭证写入设备表。**首次**轮询返回 `approved` 及 `deviceId` + `credential`；在 30 秒领取窗口内同一 `pollToken` 可重复读取该凭证（幂等，便于网络重试），窗口到期仍未收到 `ack` 则自动擦除并转 `redeemed`。手机确认保存成功后必须调用 `ack` 立即擦除，后续轮询返回 `redeemed` 且不含 `credential`，防止重放窃取。请求在过期时间之后再保留 10 分钟，随后删除。

- `requestId` 不存在：`404 { "code": "request_not_found" }`；`X-Pair-Token` 不符：`403 { "code": "forbidden" }`。

### POST /v1/pair/requests/{requestId}/ack（确认领取）

请求头 `X-Pair-Token: <pollToken>`。手机在本地持久化凭证后调用，宿主立即擦除明文并转 `redeemed`。返回 200 `{ "requestId": "...", "status": "redeemed" }`；`requestId` 不存在或 token 不符返回 `404 { "code": "request_not_found" }`。

## GET /v1/devices/self

携带 `Authorization: Bearer <credential>` 请求，用于手机在建立持久控制通道前验证当前凭证仍有效并刷新电脑身份。有效返回 200：

```json
{ "deviceId": "...", "serverId": "...", "deviceName": "我的电脑" }
```

未携带凭证、凭证无效或设备已被撤销时返回 `401 { "code": "unauthorized" }`。手机收到 `401` 或控制通道的 `revoked` 帧时，只把本地已配对电脑记录标记为 `needsRepairing = true` 并提示用户重新配对或检查，不自动静默删除该配对记录；由用户确认后再重新配对或清理，避免临时网络故障或身份切换造成配对信息丢失。

已配对电脑的 IP 或端口变化时，手机在更新本地 `address` 与 `port` 之前必须先以已保存的 CA 与公钥 PIN 对新端点调用 `GET /v1/devices/self`，并核对返回的 `serverId` 与本地记录一致；只有验证通过才更新地址与端口。端点可来自局域网发现提示，也可由用户手动填写，两条路径都必须经过同样的 CA/PIN 与 `serverId` 校验，不得仅凭新地址自动更新。

## DELETE /v1/devices/{deviceId}

需 `Authorization: Bearer <credential>` 认证，且路径中的 `deviceId` 必须是该凭证所属的设备：设备只能撤销自己。成功返回 200 `{ "removed": "<deviceId>" }`。宿主立即：

- 从持久设备表移除该设备。
- 向其活跃 `/v1/control` WebSocket 发送 `{ "type": "revoked", "deviceId": "..." }` 后关闭连接。
- 后续使用该 credential 访问 `/v1/uploads`、`/v1/offers`、`/v1/control` 均立即返回 401。

未认证返回 401；`deviceId` 不是凭证所属的设备返回 `403 { "code": "forbidden" }`；设备已不存在返回 404。撤销其他设备只能在电脑端进行，电脑端通过 `RevokePairedDeviceAsync(deviceId)` 执行同样动作。

## WSS /v1/control

需 `Authorization: Bearer <credential>`。未授权时在升级前直接返回 HTTP 401。

升级后服务端标记该 `deviceId` 在线（更新 `LastSeenUtc` 与 `LastKnownIp`），发送首帧：

```json
{
  "type": "hello",
  "version": 1,
  "serverId": "...",
  "deviceName": "我的电脑",
  "deviceId": "...",
  "autoConnectMode": "defaultOnly",
  "hasActiveOffer": false
}
```

帧格式：

| 方向 | 帧 | 说明 |
| --- | --- | --- |
| 客户端 → 服务端 | `{ "type": "ping", "ts": 123 }` | 保活 |
| 服务端 → 客户端 | `{ "type": "pong", "ts": 123 }` | 回显时间戳 |
| 客户端 → 服务端 | `{ "type": "hello", "deviceName": "...", "clientInstanceId": "..." }` | 更新设备显示名称。`clientInstanceId` 只在该设备还没有记录时补记；设备已有记录，或该值已被其他设备占用时忽略 |
| 服务端 → 客户端 | `{ "type": "offer_changed", "active": true, "offerId": "...", "fileName": "...", "size": 123 }` | 分享发布或取消时推送 |
| 服务端 → 客户端 | `{ "type": "revoked", "deviceId": "..." }` | 设备被撤销后推送并关闭 |

同一设备再次建立控制连接时，宿主结束它之前的那条连接，以新连接为准。设备的最后一条控制连接断开时，服务端标记该设备 `IsOnline = false` 并触发状态变更回调；被新连接取代的旧连接结束时不改变在线状态。

## 持久设备表与连接设置

持久设备项字段：

- `DeviceId`、`DeviceName`、`Platform`（`harmonyos` | `windows`）
- `CredentialHash`（SHA-256；不存明文凭证）
- `LastKnownIp`、`IsDefault`、`PairedAtUtc`、`LastSeenUtc`

设备表只在配对、撤销、改名、切换默认设备、修改连接设置或设备地址变化时写盘。`LastSeenUtc` 在内存中随每个已认证请求更新，在控制连接结束或宿主停止时随表一起保存；在线状态只存在于内存。

连接设置：

- `AutoScanEnabled`（bool，默认 `true`）
- `AutoConnectMode`（严格为 `never` | `defaultOnly` | `allPaired`，默认 `defaultOnly`）

首台设备自动成为默认设备，至多一台为默认。切换默认设备时其余设备自动取消默认。保留原有二维码邀请 `POST /v1/pair` 完全兼容：兑换成功后同样记入持久设备表，名称取请求可选携带的 `clientName`，缺省为 `HarmonyOS 手机`。

## 三级自动连接策略

| 模式 | 手机端行为 |
| --- | --- |
| `never` | 不自动连接任何电脑；用户手动连接。 |
| `defaultOnly` | 仅对持久列表中的默认电脑自动建立 `/v1/control`。 |
| `allPaired` | 对所有已配对电脑自动建立 `/v1/control`（可同时连接多台）。 |

模式由电脑端设置并可经 `hello` 与偏好推送同步；手机端在 `DeviceSettingsStore` 中持久化同样取值。

## 客户端本地存储

手机端 `DeviceSettingsStore` 保存多台已配对电脑元数据（`deviceId`、`deviceName`、`address`、`port`、`serverId`、`isDefault`、`lastSeenMs`、`needsRepairing`）、`autoScanEnabled`（默认 `true`）与 `autoConnectMode`（默认 `defaultOnly`）。收到 `401` 或 `revoked` 时把对应记录的 `needsRepairing` 置为 `true` 并提示用户，不自动删除；用户重新配对或确认后才清除该标记。地址或端口变化时，只有先用已保存的 CA 与公钥 PIN 验证新端点 `GET /v1/devices/self` 且 `serverId` 一致后才更新保存的 `address` 与 `port`。`PairingAsset` 在保持既有单设备 `savePairing` / `loadStoredPairing` / `loadPairingSummary` / `canSavePairing` 兼容的前提下，按 `deviceId` 保存与删除多套凭证，并读取/切换默认电脑，确保上传与下载面板继续无缝使用默认或指定电脑。

## 手工联调

1. 两端接入同一可互访局域网，Windows 在 WinUI 启动文件接收会话。
2. 手机在同网段打开发现，确认自动扫描能看到电脑名称与临时信任预览。
3. 选择免扫码请求配对，核对 6 位核验码并在电脑端允许。
4. 手机轮询取得凭证后建立 `/v1/control`，验证 hello、ping/pong 与分享推送。
5. 电脑端撤销该设备，确认手机收到 `revoked` 且后续请求返回 401。
