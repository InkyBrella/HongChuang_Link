# 鸿窗互联（HongChuang-Link）通信协议规范总览

本目录定义 HarmonyOS NEXT 客户端与 Windows 11 宿主之间的局域网直连通信契约。协议设计遵循**自足可独立实现**原则：仅依据本目录下的文档即可编写兼容的第二个客户端实现。

## 1. 三平面连接架构与设计理由

系统将跨设备流量划分为三条独立的 TLS 1.3 连接平面，避免不同服务质量（QoS）诉求的数据流在同一 TCP 套接字缓冲区内发生队头阻塞（Head-of-Line Blocking）：

| 平面 | 传输承载 | 核心端点 | 流量特征与实时性诉求 |
| --- | --- | --- | --- |
| **控制平面** | `WSS`（TLS 1.3） + `UDP 45876`（仅发现唤醒） | `/v1/control`、`/v1/events` | 小帧双向异步事件（分享变更与队列序号、电脑来信推送与回执、在线保活与手机电量状态、授权单向遥控信令、连接偏好同步、撤销通知、微秒级时钟同步）及重连按序补拉 |
| **数据平面** | `HTTPS`（TLS 1.3，按信任域复用会话） | `/v1/uploads/*`、`/v1/offers/*`、`/v1/messages` | 1–4 MiB 大分块批量吞吐与最大 64 KiB 幂等文本/链接投递；与控制通道隔离可防止大文件阻塞状态与取消指令 |
| **媒体平面** | `WSS`（TLS 1.3） | `/v1/media/screen` | 30fps H.264 压缩视频帧与接收端解码确认（ACK），由应用层在途帧窗口与 0–3 级拥塞控制严格抑制缓冲区积压 |

## 2. 信任域与 TLS 安全基线

- **信任域（Trust Domain）定义**：一台手机对一台已配对电脑的信任绑定，由四元组 `(address, port, serverSpkiPin, caDer)` 唯一标识。客户端任何 HTTP 会话池（`rcp.Session`）、临时 CA PEM 文件路径（`ca-<sha256_16>.pem`）与断点续传草稿均严格按信任域隔离，绝不跨信任域共享连接或 TLS 会话缓存。
- **TLS 版本与监听边界**：服务端 Kestrel 宿主仅绑定用户在 WinUI 选定的单播 IPv4 地址（绝不绑定 `0.0.0.0`），并强制仅启用 **TLS 1.3**（拒绝 TLS 1.2 及更低版本握手）。
- **服务端身份持久与叶证书自动续期**：Windows 宿主持久保存自签根 CA（ECDSA P-256）与固定的叶证书私钥，每次在具体网卡 IPv4 启动时动态签发包含该 IP SAN 的短期服务端叶证书（有效期 12 小时，运行中剩余不足 1 小时自动续签）。因叶私钥固定，`spkiSha256` 公钥钉扎值在宿主重启、证书续期与更换局域网 IP 后保持不变，已配对手机无需重新扫码。
- **HTTPS 与 WSS 双通道等价钉扎**：HTTPS 请求同时校验专属根 CA 链、IP SAN 与服务端叶公钥 `spkiSha256` PIN；鉴于 HarmonyOS `webSocket` 接口未原生暴露公钥钉扎配置，`/v1/control` 在升级后的首帧 `hello` 中附带服务端私钥对双向随机数的签名 `serverProof`，客户端核验 `SHA-256(serverPublicKey) === pinnedSpkiSha256` 并验签通过后才将通道标为已认证在线。

## 3. 协议分册索引

| 规范文档 | 覆盖范围 |
| --- | --- |
| [pairing-and-auth.md](pairing-and-auth.md) | 二维码邀请配对与本机二次审批（`POST /v1/pair`、`GET /v1/pair/redemptions/{id}`）、Commit-Reveal 6 位 SAS 免扫码配对（`/v1/pair/requests/*`）、ECDSA P-256 挑战-应答认证（`/v1/auth/challenge`、`/v1/auth/session`、`/v1/auth/ws-ticket`） |
| [discovery-and-control.md](discovery-and-control.md) | 单子网 UDP 45876 信标与唤醒发现、`GET /v1/discover/info` 引导预览、`/v1/devices/self` 换地址自愈、`/v1/devices/{id}` 双向撤销、`WSS /v1/control` 帧格式（含内联电量同步、验签前暂存回放、单向安全遥控与队列字段）与前后台生命周期 |
| [resumable-upload.md](resumable-upload.md) | HarmonyOS → Windows 可恢复分块上传（`/v1/uploads/*`）、锁外流式哈希、可调检查点间隔、掉电恢复不变式与 NTFS `:Zone.Identifier` |
| [reverse-transfer.md](reverse-transfer.md) | Windows → HarmonyOS 单文件直通与多文件/文件夹无压缩 ZIP 打包反向分享（`/v1/offers/*`）、`chunkSha256` 逐块摘要清单、队列序号自动连收、无锁并发分块读取、临时包生命周期清理与手机端 `DOWNLOAD` 模式直写原子重命名 |
| [messages.md](messages.md) | 双向幂等文本/链接直传（`POST /v1/messages`、`GET /v1/messages`）、64 KiB UTF-8 上限、`requestId` 去重、有界离线待发队列与电脑→手机离线补拉（`message.new` / `message.ack`） |
| [media.md](media.md) | 低延迟无声屏幕投射（`WSS /v1/media/screen`）、32 字节大端媒体帧头、接收端 ACK 驱动的在途帧窗口与 0–3 级拥塞控制、横竖屏自适应与跨平面令牌桶调度 |

## 4. M0 基础连接诊断端点

健康检查端点 `GET /v1/health` 在开发诊断宿主与持久宿主中均启用；回显探针 `WSS /m0/control-probe` **仅在诊断探针/测试宿主（`enableControlProbe = true`）中启用，生产持久宿主（`BuildForPersistent`）默认显式禁用并返回 `404`**，以消除未认证回显暴露面：

| 端点 | 成功行为与协议约束 |
| --- | --- |
| `GET /v1/health` | 返回 `200 OK` JSON：`{"status":"ok","protocolVersion":1}`。用于验证 TLS 1.3 证书链、IP SAN 与公钥钉扎。 |
| `WSS /m0/control-probe` | 仅限诊断探针与测试宿主（持久宿主默认返回 `404`）。诊断回显 WebSocket，最长存活 15 秒，回显 UTF-8 文本消息（支持分片重组，单条上限 4096 字节）；普通 HTTP 请求返回 `400`，二进制帧以 `1003 (InvalidMessageType)` 关闭，超长消息以 `1009 (MessageTooBig)` 关闭。 |

命令行探针验证示例（在 `windows/` 目录执行）：

```powershell
# 启动正常监听探针
dotnet run --project HongChuangLink.Probe -c Release -- --host 127.0.0.1 --port 8443

# 注入错误 IP SAN 以验证客户端证书拒绝行为
dotnet run --project HongChuangLink.Probe -c Release -- --host 127.0.0.1 --port 8443 --certificate-ip 127.0.0.2
```

---

本文档采用 [CC BY-SA 4.0](../LICENSE-docs) 许可协议授权。
