# 鸿窗互联（HongChuang-Link）

**HarmonyOS NEXT 手机与 Windows 11 电脑的纯局域网安全互联工具。**

无需云端中转、厂商账号或开发者调试模式（`hdc`），在同一局域网内完成设备配对、双向大文件断点续传、文本/链接与剪贴板协同以及低延迟无声屏幕投射。

- **架构与核心设计**：[`docs/architecture.md`](docs/architecture.md)
- **线级通信协议规范**：[`protocol/README.md`](protocol/README.md)
- **项目路线图**：[`docs/roadmap.md`](docs/roadmap.md)
- **开源许可**：源代码 Apache-2.0（[`LICENSE`](LICENSE)） · 文档 CC BY-SA 4.0（[`LICENSE-docs`](LICENSE-docs)）

---

## 核心特性

- **双向安全配对与免重扫自愈**：支持二维码邀请（带电脑端二次确认）及 2 分钟人工安全窗口下的 6 位 SAS 免扫码核验；手机端优先使用 HUKS 硬件 TEE 不可导出 P-256 密钥，Windows 端优先使用 TPM 2.0 保护根 CA 私钥（无 TPM 自动回退 DPAPI）。全程强制 TLS 1.3，不传输长期静态凭据。
- **控制 / 数据 / 媒体三平面物理分流**：控制信令（`WSS /v1/control`）、批量文件与消息（`HTTPS /v1/uploads` · `/v1/offers` · `/v1/messages`）与无声投屏媒体（`WSS /v1/media/screen`）彼此隔离，避免大文件吞吐阻塞控制命令与投屏帧。
- **双向大文件断点续传与实时进度**：
  - **手机 → 电脑**：分块上传、单块 `X-Chunk-Sha256` 与整文件校验、锁外流式落盘与写透原子元数据替换，落盘自动附加 NTFS `Zone.Identifier`；双端实时进度条、取消发送双端提示（10 秒自动关闭）。
  - **电脑 → 手机**：无锁并发分块读取，手机端通过 `DOWNLOAD` 直写专属下载目录 `.part` 并同目录原子重命名，支持历史收发列表。
- **文本、链接与剪贴板协同**：无需申请全局后台剪贴板读取权限，通过 HarmonyOS `PasteButton` 安全控件与系统分享 `sendData` 实现双向最大 64 KiB 幂等消息投递；支持可选的前台剪贴板快捷确认发送与自动复制，本机写入均标记为禁止跨设备漫游/历史记录。
- **低延迟无声屏幕投射**：HarmonyOS C++17 NAPI 采集—`Surface`—硬件 H.264 编码直通管线，Windows 独立投屏窗流式 Media Foundation 解码 + SSE2 SIMD 转换、横竖屏自适应裁切黑边、隐私窗口自动遮罩与在途帧 ACK 流控。
- **双端浅色 / 深色 / 跟随系统主题**：桌面端同步切换 DWM 与原生窗口标题栏配色，移动端完整支持语义色盘切换。

---

## 仓库目录结构

| 路径 | 说明 |
| --- | --- |
| `harmonyos/` | HarmonyOS NEXT 原生客户端（ArkTS + C++17 NAPI，Stage 模型，API 24） |
| `windows/HongChuangLink.Core/` | 持久根 CA（TPM 2.0 / DPAPI）、叶私钥动态续期与原子加密状态存储 |
| `windows/HongChuangLink.Host/` | Kestrel TLS 1.3 服务端宿主：配对、挑战认证、发现、控制/媒体中枢、上传与反向分享、消息与事件纪元 |
| `windows/HongChuangLink.Media/` | 流式 Media Foundation H.264 解码器、32 字节大端媒体帧头与 SSE2 `NV12→BGRA` 转换 |
| `windows/HongChuangLink.App/` | Windows 11 WinUI 3（Windows App SDK 1.8）桌面主程序与独立投屏窗口 |
| `windows/HongChuangLink.Probe/` | 命令行诊断探针与协议兼容参考客户端 |
| `windows/HongChuangLink.Tests/` | `xUnit` 单元测试与集成测试套件（含跨端密码学测试向量与崩溃一致性校验） |
| `windows/scripts/` · `windows/installer/` | 自包含发布打包脚本（`package-release.ps1`）与 Inno Setup 6 安装器脚本（`HongChuangLink.iss`） |
| `.github/workflows/` | Linux + Windows 双平台 CI 与 Windows 测试版草稿发版流水线 |
| `protocol/` | 通信协议规范分册与共享测试向量 `protocol/test-vectors/auth-and-sas-v1.json` |
| `docs/` | 架构说明（[`docs/architecture.md`](docs/architecture.md)）与开发路线图（[`docs/roadmap.md`](docs/roadmap.md)） |

---

## 快速开始

### Windows 端（.NET 10 SDK）

- **系统要求**：Windows 11（22H2 及以上）、`.NET SDK 10.0`（跨平台库 `Core`、`Host`、`Probe` 与 `Tests` 亦可在 Linux `.NET 10` 下直接构建测试）。
- **下载预编译版本**：前往 [GitHub Releases](https://github.com/InkyBrella/HongChuang_Link/releases) 获取安装包或便携压缩包（如未附加商业代码签名，首次运行出现 SmartScreen 提示时可点击“更多信息 → 仍要运行”）。

```powershell
# 1. 全解决方案 Release 零警告构建
dotnet build windows/HongChuangLink.slnx -c Release -warnaserror

# 2. 运行 xUnit 自动化测试套件
dotnet test windows/HongChuangLink.Tests/HongChuangLink.Tests.csproj -c Release --no-build --logger "console;verbosity=normal"

# 3. 本地打包自包含安装器/便携版（可选，需 Inno Setup 6）
powershell -ExecutionPolicy Bypass -File windows/scripts/package-release.ps1
```

### HarmonyOS NEXT 端（DevEco Studio）

- **环境要求**：DevEco Studio（支持 HarmonyOS SDK `6.1.1(24)` 及以上）。
- 用 DevEco Studio 打开 `harmonyos/`，配置本地开发/发布签名（签名材料仅保存在本机，不提交至 Git），连接真机或通过 `hvigorw` 构建：

```powershell
cd harmonyos
hvigorw assembleHap --mode module -p product=default --no-daemon
```

> 提示：当前工程仍沿用开发期包名 `com.example.hongchuanglink` 以匹配本地调试签名 Profile；正式发布或上架应用市场前需替换为自有域名反向包名并重新签名。

---

## 安全与隐私说明

- 仅在同一局域网（用户主动选定的单播 IPv4 网卡）内监听，拒绝绑定 `0.0.0.0`；检测到 Windows“公用网络”配置时默认抑制自动广播并发出提示。
- 手机端不周期性广播长期身份标识；投屏全程不采集、不传输音频，且每次发起均须通过系统录屏隐私弹窗显式授权；隐私窗口触发时自动遮罩，结束共享后立即清空画面缓冲。
- 完整安全模型、威胁分析与边界声明见 [`docs/architecture.md`](docs/architecture.md#3-安全与信任模型) 与 [`protocol/`](protocol/README.md)。

---

## 协议与第三方声明

- 源代码遵循 [Apache License 2.0](LICENSE)。
- 文档（`docs/`、`protocol/` 及各级 README）遵循 [CC BY-SA 4.0](LICENSE-docs)。
- 第三方依赖清单见 [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)，版权归属说明见 [NOTICE](NOTICE)。
