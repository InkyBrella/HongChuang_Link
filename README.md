# 鸿窗互联（HongChuang-Link）

**HarmonyOS 手机与 Windows 电脑的纯局域网安全互联工具。**

无需云端中转、无需登录账号、无需开启开发者模式，在同一 Wi-Fi 下即可完成扫码/核验配对、双向大文件高速互传、文本与剪贴板协同、无线触控与 PPT 翻页遥控，以及低延迟无声屏幕投射。

- **下载最新版**：[GitHub Releases](https://github.com/InkyBrella/HongChuang_Link/releases)
- **架构与设计文档**：[`docs/architecture.md`](docs/architecture.md)
- **通信协议规范**：[`protocol/README.md`](protocol/README.md)
- **开发路线图**：[`docs/roadmap.md`](docs/roadmap.md)

---

## 主要功能

### 设备配对与连接
- **扫码与免扫码双模式配对**：支持电脑生成二维码手机扫码（电脑端二次确认），也支持开启 2 分钟安全窗口后通过 6 位核验码免扫码配对；支持多设备管理与默认设备切换。
- **可选后台保持连接**：手机端默认退回桌面自动断连省电；在「设置」中开启「后台保持连接」后，退回桌面仍可保持待命并随时从电脑端连回，收到实时文本或文件时弹出系统顶部横幅通知，点击直达对应页面。
- **桌面生态与状态一览**：手机端提供 `2×2` 万能服务卡片（绿灯已连接、灰灯未连接/待连接、红灯需重新配对）与 4 项长按快捷入口；电脑端已配对在线设备卡片实时显示手机电量与充电状态。

### 双向文件互传
- **手机 → 电脑**：支持多文件/系统相册分享直投（单次最多 50 个文件串行队列）与免权限「拍照直传」，支持断点续传、实时进度显示与完整校验。
- **电脑 → 手机**：支持单文件、多选文件或文件夹分享；多文件可自动无压缩打包为 ZIP，或按顺序分别发送到手机，手机端前台接收页即时刷新并在校验落盘后自动串联接收下一文件。
- **Windows 资源管理器右键发送**：选中文件右键即可「使用鸿窗互联发送到手机」，多选文件并列提供「打包为 ZIP 发送到手机」与「分别发送到手机」，选中文件夹直接打包发送。

### 文本、剪贴板与办公遥控
- **文本与链接直传**：双向安全发送文本与链接（单条最高 64 KiB），支持可选的前台剪贴板快捷确认发送与自动复制，不申请后台全局剪贴板读取权限。
- **无线触控板与 PPT 翻页遥控**：手机端提供 `1:1` 正方形触控板、左右对称滚轮、按住左键/双击按住拖拽、PPT 翻页/全屏/黑屏/退出及媒体音量控制；默认关闭、须电脑端授权并支持一键急停。内置震动触感反馈开关（可随时关闭）。
- **低延迟无声屏幕投射**：经手机系统录屏授权后将画面实时投射到 Windows 独立窗口，支持横竖屏自适应、隐私窗口遮罩与结束即清屏。

### 桌面体验与主题
- **系统托盘常驻与可选开机自启**：Windows 端关闭窗口默认最小化到系统托盘，可选开机静默启动（默认关闭）。
- **深浅色外观**：双端均支持浅色、深色与跟随系统主题切换，统一胶囊圆角与蓝调玻璃界面风格，窄窗口下自动适配最小尺寸并避免文字挤压。

---

## 快速上手

### 1. Windows 端下载与运行
- **系统要求**：Windows 10（2004 / Build 19041）或 Windows 11 64 位系统。
- 前往 [GitHub Releases](https://github.com/InkyBrella/HongChuang_Link/releases) 下载：
  - **安装版（推荐）**：`HongChuangLink-Setup-*-win-x64.exe`（内置全部运行时，自动配置专用/域网络防火墙规则与快捷方式）。
  - **便携版**：`HongChuangLink-Portable-*-win-x64.zip`（解压后双击 `HongChuangLink.App.exe` 即可运行）。
- **首次运行提示**：由于安装包暂未附加商业代码签名证书，浏览器下载后如出现 SmartScreen“Windows 已保护你的电脑”提示，点击 **“更多信息” → “仍要运行”** 即可。若使用公用 Wi-Fi，请在 Windows 网络设置中切换为专用网络或在弹窗中允许访问。

### 2. HarmonyOS 端使用提示
- **系统要求**：HarmonyOS NEXT（API 26 / `26.0.0` 及以上）手机。
- **震动反馈**：如需体验 PPT 翻页与触控板震动反馈，请确保手机系统 **「设置 → 声音和振动 → 系统触感反馈」** 已开启。
- **后台提醒**：开启「后台保持连接」后，如需退回桌面弹出顶部横幅提醒，请在系统设置中允许本应用发送通知及「横幅」。

---

## 安全与隐私说明

- **纯局域网直连**：全程基于 TLS 1.3 在同一局域网内直连通信，不经任何云端服务器中转，不收集或上传用户数据；检测到 Windows“公用网络”时默认抑制自动广播。
- **默认最小授权**：远程控制与后台保持连接均默认关闭；投屏全程不采集音频，每次发起均须通过系统隐私弹窗手动确认，隐私窗口自动遮罩。
- **剪贴板与传输保护**：本机写入剪贴板的文本标记为禁止跨设备漫游/历史记录；文件传输逐块校验并做完整性核对，避免写入损坏文件。
- 完整安全与信任模型见 [`docs/architecture.md`](docs/architecture.md#3-安全与信任模型) 与 [`protocol/`](protocol/README.md)。

---

## 从源码构建（开发者）

### Windows 端（.NET 10 SDK）

```powershell
# 1. 全解决方案 Release 零警告构建
dotnet build windows/HongChuangLink.slnx -c Release -warnaserror

# 2. 运行 xUnit 自动化测试套件（当前 102 项）
dotnet test windows/HongChuangLink.Tests/HongChuangLink.Tests.csproj -c Release --no-build --logger "console;verbosity=normal"

# 3. 本地打包自包含安装器/便携版（可选，需 Inno Setup 6）
powershell -ExecutionPolicy Bypass -File windows/scripts/package-release.ps1
```

### HarmonyOS 端（DevEco Studio）

- 使用 DevEco Studio（HarmonyOS SDK **API 26 / `26.0.0`** 及以上）打开 `harmonyos/`，配置本地签名后连接真机或通过命令行构建：

```powershell
cd harmonyos
hvigorw assembleHap --mode module -p product=default --no-daemon
```

### 仓库目录结构

| 路径 | 说明 |
| --- | --- |
| `harmonyos/` | HarmonyOS NEXT 原生客户端（ArkTS + C++17 NAPI，Stage 模型，API 26） |
| `windows/HongChuangLink.Core/` | 持久根 CA（TPM 2.0 / DPAPI）、叶私钥续期与加密状态存储 |
| `windows/HongChuangLink.Host/` | Kestrel TLS 1.3 服务端宿主：配对、认证、发现、控制/媒体中枢、文件与打包分享、遥控协议与消息 |
| `windows/HongChuangLink.Media/` | 流式 Media Foundation H.264 解码器与 SSE2 `NV12→BGRA` 转换 |
| `windows/HongChuangLink.App/` | Windows WinUI 3 桌面主程序、托盘/自启服务与独立投屏窗口 |
| `windows/HongChuangLink.ShellExt/` | 零依赖 `.NET 10` COM 资源管理器右键菜单扩展 |
| `windows/HongChuangLink.Probe/` | 命令行诊断探针与协议参考客户端 |
| `windows/HongChuangLink.Tests/` | `xUnit` 单元测试与集成测试套件 |
| `windows/scripts/` · `windows/installer/` | 发布打包脚本与 Inno Setup 6 安装器脚本 |
| `.github/workflows/` | Linux + Windows 双平台 CI 与 Windows 发行流水线 |
| `protocol/` · `docs/` | 通信协议规范、架构说明与开发路线图 |

---

## 协议与第三方声明

- 源代码遵循 [Apache License 2.0](LICENSE)。
- 文档（`docs/`、`protocol/` 及各级 README）遵循 [CC BY-SA 4.0](LICENSE-docs)。
- 第三方依赖清单见 [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)，版权归属说明见 [NOTICE](NOTICE)。
