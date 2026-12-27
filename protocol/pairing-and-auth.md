# 带外设备配对与非对称挑战认证契约

本规范定义手机与电脑首次建立信任关系的两种带外认证（Out-of-Band Authentication）配对流程——**二维码邀请配对**与 **Commit-Reveal SAS 免扫码配对**，以及配对完成后的 **ECDSA P-256 非对称挑战-应答会话认证**。

核心安全不变量：
1. **网络零长期明文凭据**：手机端在配对时生成专属 ECDSA P-256 密钥对（私钥受本机安全存储保护，绝不离机），仅向电脑提交公钥 `clientPublicKey`（X.509 SPKI DER Base64）；电脑端设备表不存储可重放的共享明文密钥，配对响应中 `credential` 恒为 `null`。
2. **先双向确认、后落盘信任**：无论扫码还是免扫码配对，只有在双端认证或本机操作员审批通过后，手机才持久化信任锚，电脑才将设备写入持久信任表 `devices.json`。

---

## 1. 二维码邀请配对与本机操作员二次确认

### 1.1 二维码载荷格式
电脑端生成一次性 128 位随机邀请令牌（有效期 120 秒，仅内存保存其 SHA-256 哈希，刷新或关闭弹窗立即作废），编码为如下 JSON：

```json
{
  "version": 1,
  "baseUrl": "https://192.168.1.10:8443",
  "caDer": "<Base64 编码的根 CA DER>",
  "spkiSha256": "<Base64 编码的服务端叶公钥 SHA-256（32 字节）>",
  "token": "<22 字符无填充 Base64URL 随机邀请码>"
}
```

配对弹窗常驻防投屏/防偷拍安全提示。手机扫码后以 `caDer` 与 `spkiSha256` 建立固定信任的 TLS 1.3 连接（禁止重定向），生成本机 ECDSA P-256 密钥对并调用 `POST /v1/pair`。

### 1.2 `POST /v1/pair`（提交扫码兑付）

请求体（上限 1024 字节）：

```json
{
  "token": "<二维码中的一次性 token>",
  "clientName": "nova 14 Ultra",
  "clientInstanceId": "<客户端实例标识>",
  "clientPublicKey": "<Base64 编码的 91 字节 P-256 SPKI DER>",
  "clientKeyTier": "huks_tee | software"
}
```

`clientKeyTier` 为可选字段，说明手机设备私钥的存放位置，详见第 5 节。缺省时电脑端登记为 `software`。

- **开启本机操作员二次确认时（WinUI 持久宿主默认策略）**：
  - 有效令牌被单次消费（后续并发或重放兑付直接返回 `403 {"code":"invalid_invitation"}`），但**尚未写入 `devices.json`**，返回 `202 Accepted`：
    ```json
    {
      "status": "pending",
      "redemptionId": "<标识>",
      "pollToken": "<轮询专用令牌>",
      "deviceId": "<预分配的 22 字符 Base64URL 设备 ID>",
      "expiresInSeconds": 60
    }
    ```
  - WinUI 弹窗立即展示请求手机的名称与来源 IP，由电脑前操作员点击「允许此设备配对」或「拒绝」（60 秒未操作自动过期），防止旁人偷拍二维码在 2 分钟窗口内静默抢配。
- **未开启二次确认时（一次性命令行测试宿主）**：直接返回 `201 Created` `{"deviceId":"...","credential":null}`。
- 错误码：非法 JSON 返 `400 {"code":"invalid_json"}`；持久宿主缺少或提交无效 P-256 `clientPublicKey` 返 `400 {"code":"invalid_public_key"}`；无效/过期/已兑付令牌返 `403 {"code":"invalid_invitation"}`；请求体超 1024 字节返 `413`。

### 1.3 `GET /v1/pair/redemptions/{redemptionId}`（轮询扫码审批结果）

请求头携带 `X-Pair-Token: <pollToken>`（不匹配返回 `403 {"code":"forbidden"}`，不存在返回 `404`）。返回 `200 OK`：

```json
{
  "redemptionId": "...",
  "status": "pending | approved | rejected | expired",
  "deviceId": "...",
  "credential": null
}
```

手机轮询到 `approved` 后才将信任锚与本机私钥落盘；`rejected` 或 `expired` 时丢弃临时密钥对并提示用户。

---

## 2. 免扫码请求配对（Commit-Reveal 6 位 SAS 数字比较）

当手机通过局域网发现获取目标电脑的 `GET /v1/discover/info` 未认证引导预览后，采用四阶段 **承诺-揭示（Commit-Reveal）短认证字符串（SAS）** 协议抵抗局域网中间人替换证书攻击：`commit` → `reveal` → `双端人工比对 6 位码并确认` → `ack`。

### 2.1 `POST /v1/pair/requests`（阶段一：提交承诺）

手机生成 32 字节随机数 $N_p$ 与 ECDSA P-256 密钥对，计算 $\text{commit} = \text{HexLower}(\text{SHA-256}(N_p))$，提交请求体（≤ 1024 字节）：

```json
{
  "clientName": "我的手机",
  "platform": "harmonyos",
  "clientInstanceId": "<非空且 ≤128 字符>",
  "commit": "<64 位小写十六进制 SHA-256(Np)>",
  "clientPublicKey": "<Base64 编码的客户端 P-256 SPKI DER>",
  "clientKeyTier": "huks_tee | software"
}
```

- **人工配对时间窗、单窗硬发放上限与三次异常熔断**：
  - 持久宿主默认关闭免扫码配对入口（未开启时调用直接返回 `403 {"code":"pairing_window_closed"}`），仅在电脑前操作员主动开启 **2 分钟免扫码配对时间窗**期间接受请求；请求一经创建，桌面端立即显示“正在协商配对”状态提示。
  - **跨源单窗硬上限（`MaxWindowIssuances = 3`）**：每个人工配对窗口内跨全部源 IP 与 `clientInstanceId` 最多签发 **3 次**宿主随机数 $N_s$；一旦已满 3 次发放仍收到新 `POST /v1/pair/requests`，宿主在不泄露新 $N_s$ 的前提下立即触发异常熔断关闭窗口并返回 `403 {"code":"pairing_window_closed"}`，从数学上将单窗口在线碰撞 6 位 SAS 的概率硬性封顶在 $\le 3 \times 10^{-6}$。
  - **全路径失败熔断（`MaxWindowFailures = 3`）**：时间窗内凡发生承诺校验不匹配（`commit_mismatch`）、超时未揭示、被操作员拒绝、客户端主动取消（`POST /v1/pair/requests/{id}/cancel`）或同源替换任意未终态请求（无论处于 `awaiting_reveal`、`pending` 还是待确认的 `approved` 态）均计为 1 次异常计数；累计达到 3 次立即自动熔断关闭窗口、拒绝并清除未确认请求、弹出异常配对安全告警，彻底阻断“创建 → 揭示/取消 → 重发”碾压绕过。
  - **审批即关窗与竞争清理**：一旦操作员批准任一请求（或手动关闭窗口），宿主立即关闭当前免扫码窗口并拒绝其余竞争中的 `awaiting_reveal` / `pending` 请求。
- **有界表与速率配额限制**：表总容量硬上限为 **64 条**（满额时按序淘汰最旧终态记录），全局最多 8 个挂起请求，单源 IP 最多 2 个，超出返回 `429 {"code":"too_many_requests"}`；同源 IP + 同 `clientInstanceId` 重复发起时直接移除旧未终态条目并记 1 次异常计数；缺少或无效 `clientPublicKey` 返回 `400 {"code":"invalid_public_key"}`。
- 成功返回 `201 Created`（宿主生成 32 字节随机数 $N_s$，桌面端显示协商中状态，待揭示后展示 6 位核验码）：
  ```json
  {
    "requestId": "...",
    "status": "awaiting_reveal",
    "ns": "<64 位小写十六进制宿主随机数 Ns>",
    "pollToken": "<后续 reveal/poll/ack 必须携带的绑定令牌>",
    "expiresInSeconds": 120
  }
  ```

### 2.2 `POST /v1/pair/requests/{requestId}/reveal`（阶段二：揭示随机数）

请求头 `X-Pair-Token: <pollToken>`，请求体 `{"np":"<64 位小写十六进制 Np>"}`。
- 宿主以恒定时间验证 $\text{SHA-256}(N_p) == \text{commit}$：不匹配时立即**从挂起表移除该请求**、计入配对窗口异常失败次数并返回 `400 {"code":"commit_mismatch"}`（后续对同一 `requestId` 轮询将返回 `404 {"code":"request_not_found"}`）；状态不处于 `awaiting_reveal` 返回 `409 {"code":"invalid_state"}`。
- 验证通过后，请求转入 `pending`，电脑端与手机端各自独立按自身视角的连接证书材料计算 6 位 SAS 核验码：

```text
caHash = SHA-256(caDerBytes)
digest = SHA-256(
  UTF8("hcl-sas-v1") || caHash || spkiSha256Bytes ||
  UTF8(clientInstanceId) || 0x00 ||
  UTF8(clientPublicKey)  || 0x00 ||
  NsBytes || NpBytes
)
sasCode = (UInt32BigEndian(digest[0..4]) % 1_000_000).ToString("D6")
```

> **安全性说明**：双方 CA、服务端叶公钥钉扎值、客户端实例标识、客户端公钥以及双方独立贡献的随机数 $N_s, N_p$ 均纳入承诺绑定，中间人既无法预测 $N_s$ 构造碰撞，也无法在不改变核验码的前提下替换任一端公钥。

### 2.3 `GET /v1/pair/requests/{requestId}`、`POST .../ack` 与 `POST .../cancel`（阶段三/四：双端确认、落盘与取消）

1. **双端人工核对**：电脑端弹窗显示 6 位码供操作员点击「允许连接」（批准后立即关闭配对窗口并拒绝其他竞争请求）；**手机端同样展示本地计算的 6 位码，必须由用户点击确认号码一致**后才提交确认。
2. **串行轮询**：手机携带 `X-Pair-Token: <pollToken>` 串行轮询 `GET /v1/pair/requests/{requestId}`。电脑允许后状态变为 `approved`（此时宿主尚未写入 `devices.json`），返回 `deviceId`、`serverId`、`serverName`，且 `credential` 恒为 `null`。
3. **双端确认落盘（`POST .../ack`）**：仅当电脑端已批准且手机端用户确认号码一致后，手机携带 `X-Pair-Token` 调用 `POST /v1/pair/requests/{requestId}/ack`；宿主在 `ack` 处理阶段完成 `DeviceStore.RecordDevice` 持久化并将状态置为 `redeemed`，返回 `200 OK`；手机随后原子写入本机信任锚与 HUKS 密钥引用（对同请求重复点击做单飞与幂等防护，绝不以空私钥覆写刚保存的 HUKS 密钥）。
4. **手机主动取消（`POST .../cancel`）**：若手机端用户发现号码不符或取消配对，携带 `X-Pair-Token` 调用 `POST /v1/pair/requests/{requestId}/cancel` 通知电脑立即移除待审卡片、丢弃本地临时密钥对，并将该取消计入当前配对窗口异常计数。

---

## 3. 非对称挑战-应答会话认证（ECDSA P-256）

配对完成后，手机访问数据平面（`/v1/uploads`、`/v1/offers`、`/v1/devices/*`）或升级控制平面（`/v1/control`）前，使用本机私钥通过双向挑战-应答换取短期内存令牌：

### 3.1 `POST /v1/auth/challenge`（获取双向认证挑战）

手机生成 32 字节随机数 `clientNonce`，提交：

```json
{
  "deviceId": "<22 字符设备 ID>",
  "clientNonce": "<64 位小写十六进制>"
}
```

宿主首先核验 `deviceId` 已存在于持久设备信任表（未知或已撤销设备直接返回 `401 {"code":"device_unknown"}`，格式非法返 `400 {"code":"invalid_challenge_request"}`），随后按源 IP 限流（防挑战洪泛，超限返 `429`），生成 32 字节 `serverNonce`，并用服务端持久叶私钥对双向转录摘要签名后返回 `200 OK`（挑战单次消费）：

```json
{
  "challengeId": "...",
  "serverNonce": "<64 位小写十六进制>",
  "algorithm": "ECDSA_P256_SHA256",
  "serverPublicKey": "<Base64 服务端 SPKI DER>",
  "serverSignature": "<Base64 ASN.1 DER 签名>",
  "expiresInSeconds": 60,
  "serverKeyTier": "tpm2 | dpapi | ephemeral"
}
```

服务端签名转录格式（域前缀后与 `deviceId` 后均以单字节 `0x00` 分隔，与 `DeviceSessionAuth.BuildServerChallengeTranscript` 逐字节一致）：
$$\text{Transcript}_{\text{srv}} = \text{UTF8}(\text{"hcl-srv-auth-v1"}) \parallel 0x00 \parallel \text{UTF8}(\text{deviceId}) \parallel 0x00 \parallel \text{clientNonceBytes} \parallel \text{serverNonceBytes}$$

手机首先校验 $\text{SHA-256}(\text{serverPublicKey}) == \text{pinnedSpkiSha256}$ 且 `serverSignature` 验签通过，确认对端持有真实服务端私钥。

### 3.2 `POST /v1/auth/session`（提交客户端持有证明换取短期令牌）

手机使用设备私钥对包含服务端公钥钉扎值的客户端转录摘要签名（RFC 3279 ASN.1 DER 序列格式，域前缀后与 `deviceId` 后均以单字节 `0x00` 分隔，与 `DeviceSessionAuth.BuildClientChallengeTranscript` 逐字节一致）：
$$\text{Transcript}_{\text{cli}} = \text{UTF8}(\text{"hcl-cli-auth-v1"}) \parallel 0x00 \parallel \text{UTF8}(\text{deviceId}) \parallel 0x00 \parallel \text{clientNonceBytes} \parallel \text{serverNonceBytes} \parallel \text{pinnedSpkiSha256Bytes}$$

请求体：

```json
{
  "challengeId": "...",
  "deviceId": "...",
  "signature": "<Base64 ASN.1 DER ECDSA-SHA256 签名>"
}
```

宿主在认证锁内单次摘除该 `challengeId`（若挑战不存在、已被淘汰或已过期，返回 `409 {"code":"challenge_expired"}`，客户端收到 `409` 自动透明重取挑战而不误判为失配），随后在**锁外**从 `DeviceStore` 取出该设备的 `clientPublicKey` 验签（若设备不存在或签名不匹配返回 `401 {"code":"unauthorized"}`），验签通过后签发仅驻留内存的短期会话令牌与单次 WebSocket 升级票据（持久宿主不接受任何长期对称凭据）：

```json
{
  "sessionToken": "<30 分钟内存态 Bearer 会话令牌>",
  "expiresInSeconds": 1800,
  "wsTicket": "<30 秒有效、单次即焚的控制通道票据>",
  "wsTicketExpiresInSeconds": 30
}
```

- 数据平面请求携带 `Authorization: Bearer <sessionToken>`；令牌过期收到 `401` 时客户端自动静默重走一次挑战-应答并重试原请求。
- 电脑端撤销设备或同 `clientInstanceId` 重新配对替换旧记录时，立即作废该设备名下所有活跃 `sessionToken` 与未消费 `wsTicket`。

### 3.3 `POST /v1/auth/ws-ticket`（续签单次 WebSocket 票据）

在 `sessionToken` 有效期内重连 `/v1/control` 时，可携带 `Authorization: Bearer <sessionToken>` 与 JSON 请求体 `{"clientNonce":"<64 位十六进制>"}`（`clientNonce` 字段可选，缺省时传空对象 `{}`）请求新票据，返回 `200 OK`：

```json
{
  "wsTicket": "<30 秒有效、单次即焚票据>",
  "serverNonce": "<64 位小写十六进制>",
  "expiresInSeconds": 30
}
```

---

## 4. 双端本地安全存储布局

- **Windows 端（`%LOCALAPPDATA%\HongChuangLink\`）**：
  - 根 CA 私钥按第 5.2 节的档位存放（TPM 2.0 或 DPAPI）；短期叶证书供 Windows Schannel TLS 1.3 握手加载，并在证书轮换及宿主正常关闭时显式删除临时 CNG 密钥容器。
  - `devices.json` 仅保存设备元数据与客户端公钥 `publicKeySpki`（Windows 上经当前用户 DPAPI 加密后采用“写临时文件 → `Flush(true)` → 原子重命名”持久化）；若文件损坏不可读，拒绝覆盖并在首次写盘时自动将原文件重命名为 `.unreadable-<UTC时间>` 保留现场并告警。
- **HarmonyOS 端**：
  - `PairingAsset` 将紧凑机密材料 `{ deviceId, credential, privateKey }`（约 260 字节，远低于 `AssetStoreKit` 单条 1024 字节上限）存入系统受保护的 `AssetStoreKit`（别名 `hongchuang-link-win-dev-<deviceId>`）。
  - 体积较大的公开端点与 `caDer` 证书元数据分离存放于应用沙箱 `${filesDir}/pairing-meta/`，配对记录表与连接偏好由 `DeviceSettingsStore` 经 `runExclusive` 互斥串行队列在首选项 `hongchuang-link-discovery` 中维护。

---

## 5. 双端硬件信任根档位

### 5.1 HarmonyOS 设备密钥（`clientKeyTier`）
- `huks_tee`：配对时优先通过 `@kit.UniversalKeystoreKit`（HUKS）生成不可导出的 ECC P-256 密钥（别名 `hcl_dev_p256_<随机 12 字节十六进制>`，用途 SIGN|VERIFY，摘要 SHA-256），只导出 SPKI 公钥提交给电脑。签名在 HUKS 内完成，输出 ASN.1 DER 格式，与电脑端 `Rfc3279DerSequence` 验签一致。`AssetStoreKit` 中 `privateKey` 字段只保存引用 `huks:<别名>`，不含私钥材料。
- `software`：HUKS 生成或导出失败时回退到 `@kit.CryptoArchitectureKit` 软件密钥，私钥 PKCS#8 存于 `AssetStoreKit`。旧版本已配对的软件密钥继续可用。
- 覆盖配对、删除配对或未完成的配对请求被淘汰时，手机同步删除对应 HUKS 密钥，并关闭该信任锚的 `rcp.Session` 与缓存的会话令牌。
- 电脑端把上报值归一化后写入 `devices.json`：有公钥时为 `huks_tee` 或 `software`，旧版对称凭据设备为 `symmetric`。该字段由客户端自报，当前版本未附带 HUKS 密钥证明，只作展示与审计，不作为授权依据。

### 5.2 Windows 根 CA（`serverKeyTier`）
- `tpm2`：全新安装时优先在 `Microsoft Platform Crypto Provider` 中创建不可导出的 ECDSA P-256 根 CA 密钥，容器名由状态目录路径哈希确定，程序重启后复用同一密钥；根证书公开部分保存为 `identity/ca-tpm.cer`。
- `dpapi`：已存在 `identity/ca.pfx.enc` 的安装继续使用 DPAPI 保护的根 CA，保证已配对手机不失效；TPM 不可用时也回退到该档位。
- `ephemeral`：一次性命令行与测试宿主，密钥只在内存中。
- 服务端叶证书密钥仍由 DPAPI 保护，按 12 小时有效期自动续签，公钥 PIN 不变。
- 档位通过 `GET /v1/discover/info`、`POST /v1/auth/challenge`、`GET /v1/devices/self`（同时返回电脑登记的 `clientKeyTier`）与控制通道 `hello` 帧的 `serverKeyTier` 字段公开；复现命令 `HongChuangLink.Probe --key-tier`。

---

本文档采用 [CC BY-SA 4.0](../LICENSE-docs) 许可协议授权。
