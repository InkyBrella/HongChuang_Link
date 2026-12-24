# 鸿窗互联开发路线图

以同一 Git 仓库管理两个独立工程。HarmonyOS 端迁移已有 ArkTS 业务并构建产品界面，Windows 端使用 C#/.NET 后端和 WinUI 3 + XAML 前端。现有手机调试页随工程保留在开发诊断入口中。旧 File-Transfer 工作区作为迁移前的参考。

## 连接体验

首次连接走电脑显示配对二维码、手机扫码并确认电脑。二维码携带局域网端点和验证材料。配对后由应用使用保存的设备信息恢复连接。地址手填保留在开发诊断中。地址变更时可以重新扫码。局域网自动发现在首版之后评估。

## 里程碑

| 阶段 | 交付 | 验收条件 |
| --- | --- | --- |
| M0 | 双端独立工程、HTTPS/WSS 诊断、Windows Media Foundation 解码、HarmonyOS 原生采集和 PasteButton 样例 | API 24 模拟器与目标真机分别记录。真机接受正确 CA/IP，拒绝错误 CA/IP。手机系统批准后 Windows 收到画面，切应用后继续且可从系统停止。验证 API 24/26 的 PasteButton 点击读取。 |
| M1 | 扫码、设备授权与撤销、控制连接、双向互传和收件箱 | 真机双向 1 GiB SHA-256 一致，断网、丢失响应、进程退出及空间不足恢复后只有一份最终文件。撤销停止活跃会话。 |
| M2 | HarmonyOS 分享及显式粘贴、Windows 发送、收件与传输通知 | 两个 HarmonyOS 应用通过分享入口送达。重复提交去重，离线可重试，拒绝通知权限后收件箱可用。 |
| M3 | 经系统授权的无声投屏、旋转、拥塞控制和统一停止 | 连续 15 分钟，验证切应用、旋转、锁屏、受保护界面、断网、系统停止和撤销。记录首帧和稳态指标。停止后清空画面并等待用户发起。 |
| M4 | 番茄钟完成事件、可选 Windows 通知监听 | 验证来源、授权、去重、离线与过期。记录锁屏、后台和进程回收的实测结果。 |

## M1 配对与上传联调进度

- [x] Windows 可恢复分块上传接收端。支持 bearer 验证、请求幂等、单活动上传、偏移对账、SHA-256 校验、取消和重启后截断未提交尾块。Windows 本机 .NET SDK 10.0.404 Release 构建零警告，集成测试覆盖鉴权、元数据、并发重复块、持久化失败重试、断点恢复、完整性失败、完成、重名落盘和取消。
- [x] 接通单设备、单宿主会话的配对与手机上传。Windows 本机 .NET SDK 10.0.404 Release 构建 0 警告、0 错误；集成测试补充邀请过期、刷新、关闭、并发重放、授权上传和最终文件核对。WinUI 增加真实配对码和实际收件列表，与演示数据分开。
- [x] Mate 60 Pro（HarmonyOS 7.0.0.111 / API 26）安装签名调试包。程序化读取邀请，经 USB HDC 反向转发访问 Windows 配对宿主。手机使用正式客户端兑换凭证、存取 Asset 并分两块上传 1,048,699 字节；Windows 只收到一份文件，内容及 SHA-256 一致。此测试不覆盖相机扫码、文件选择器或直接 WLAN 连接。
- [x] 2026-12-05，Mate 60 Pro（API 26）用正常调试包完成实体扫码、确认和选择文件，经同一 WLAN 直传到 WinUI（HDC 反向转发已关闭）。WinUI「收件箱 → 实际接收」显示正确名称和 249,924 字节；落盘文件只有一份，SHA-256 与手机提交的值一致。
- [x] Windows → HarmonyOS 单文件反向传输后端：已配对宿主提供当前一个文件的 offer 发现、详情和 1 MiB 分块下载；校验配对 bearer、源分块摘要、SHA-256 元数据，取消、替换、源文件失效和停止宿主后撤销旧 offer。`D:\dotnet\dotnet.exe` Windows Release 全解方案构建 0 警告/错误，全量集成测试覆盖新路由并回归配对、HarmonyOS 上传和 H.264 解码。
- [x] 2026-12-05，nova 14 Ultra（MRT-AL10 / API 26 / HarmonyOS 7.0.0.111）通过直接 WLAN 完成真实配对和 Windows → HarmonyOS 反向传输。客户端下载 1,048,713 字节测试文件，UI 显示 SHA-256 校验通过；保存至 Download 后通过 HDC `stat` 和 `sha256sum` 复核，文件大小与 Windows 源文件相同，SHA-256 为 `2da6a10998237f60868ff8b625ad85f72bc80d84211f0bb8f1722133511cf5bc`。
- [x] 2026-12-05，API 24 `emulator` 模拟器通过独立调试 HAP 连接 Windows `100.68.6.81:8444` 临时宿主，完成 HTTPS 配对、offer 发现、两块下载和 SHA-256 校验。1,048,713 字节文件在 HAP 日志和 HDC 回拉文件中均核对为 `2da6a10998237f60868ff8b625ad85f72bc80d84211f0bb8f1722133511cf5bc`。临时宿主、测试 HAP、邀请、凭证和文件均未进入 Git，测试结束已清理设备数据。
- [x] 接通双端产品界面的 Windows → HarmonyOS 单文件分享与下载入口：WinUI 主窗口提供文件选择、确认发布、状态展示与取消分享并对接 DiagnosticsHostService；HarmonyOS 在设备页、传输页与配对互传页接入「接收电脑分享」页面并复用 DownloadPanel 展示文件名、大小、进度与校验保存。Windows Release 构建 0 警告/错误且全量集成测试通过；API 24 模拟器实测首页与接收分享页走查通过。
- [x] 2026-12-06，Windows 11 WinUI 主窗口与 nova 14 Ultra（MRT-AL10 / API 26 / HarmonyOS 7.0.0.111）在同一 WLAN（100.68.4.0/22）完成正常产品入口的双向文件联调：手机扫码配对后，从 WinUI 主界面选择并确认分享小文件（4,321 字节，SHA-256 95acff7fc19a974c7afb83bd0f69be24598db290d59349ea2b2e9f1df9b0d6ed）与多分块大文件（1,368,579 字节，SHA-256 55e598f679e510b4e8c2cc6eab4609b02c14f2af91c04111c692c3c9517c89df），手机在「接收电脑分享」查看文件名与大小、分块下载、SHA-256 校验通过后保存至 Download，经 HDC stat 与 sha256sum 复核均与源文件一致；验证电脑端取消分享后手机端弹出 Toast 与红色失效警示框；同时回归手机 → Windows 上传 4,321 字节文件至收件箱，落盘大小与 SHA-256 一致。测试样本已清理。
- [ ] API 24 模拟器正式客户端的扫码、设备授权和手机上传兼容性待复测。
- [ ] 跨宿主重启恢复配对、显式撤销、产品控制连接和双向 1 GiB 故障恢复仍待 M1 验收。当前停止接收后需要重新扫码。

## 后续三轮实用演进规划

以下三轮在同仓库内继续以“后端先行、前端随后接线”的方式推进，每轮都对应独立的接口契约与自动化测试。3B、3C 为路线图规划，具体契约在实现时补充。

### 阶段 3A：局域网自动发现、免扫码配对与持久控制通道

- 局域网设备自动扫描：Windows 宿主与 HarmonyOS 客户端在 UDP 45876 双向发现（仅绑定所选单网卡 IPv4 子网、Windows NLA 判定 `Public` 网络默认抑制周期广播、已知地址单播探测、统一 30 秒过期窗口清理、最多 32 项缓存且同源 IP 至多 4 项并对探测回复节流；不再接受可伪造的未认证 `hcl_bye` 下线帧）；可配置是否开启自动扫描，已配对设备自动从附近新设备列表过滤。
- 连接请求允许/拒绝核验：手机 `POST /v1/pair/requests`（携带持久化 `clientInstanceId`）取得 6 位核验码，电脑端核对后允许或拒绝，手机轮询一次性取得凭证；同一设备重复配对原地更新并作废旧会话。
- 持久多设备列表与默认设备：Windows 以 DPAPI 保护的持久存储保存多台已配对设备与唯一默认设备；手机端按 `deviceId` 保存多套凭证并切换默认电脑。
- 三级自动连接模式与 `/v1/control` 持久控制通道：`never | defaultOnly | allPaired` 三种自动连接策略；已认证的 WSS 控制连接提供 `hello` / `ping` / `pong` / `offer_changed` / `disconnect` / `revoked` 帧；双端已配对列表统一提供「连接 / 断开连接 / 删除配对并撤销授权」控制（主动断开抑制自动重连，电脑端可通过 `hcl_connect` 局域网唤醒帧触发手机回连）。
- 验收：持久 CA 与稳定 ServerId 使已配对设备跨宿主重启、端口或 IP 变化后仍可鉴权；显式撤销立即关闭活跃控制连接并使旧凭证返回 401；电脑 IP 或端口变化后，手机须先以已保存的 CA 与公钥 PIN 验证新端点（自动来自发现提示或由用户手动更新端点），确认 `serverId` 一致后才更新保存的地址与端口，收到 `401` / `revoked` 只标记 `needsRepairing` 并提示用户而非自动删除配对记录。接口细节见[发现与控制契约](../protocol/discovery-and-control.md)。
- 3A 进度与实测记录：
  - [x] Windows 本机（Windows 11 / .NET SDK 10.0.404）：全解决方案 Release 构建 0 警告、0 错误；`HongChuangLink.Tests` 5 组自动化集成测试全部通过，覆盖持久 CA 身份、DPAPI 多设备存储与同 `clientInstanceId` 重配去重、6 位核验码请求审批、默认设备切换、`/v1/control` 通道消息广播、手动断开（`disconnect` 帧保留凭证）与显式撤销（`revoked` 帧及 `GET /v1/devices/self` 返回 401）。HarmonyOS 工程经 DevEco API 26 SDK（target/compatible API 24）`hvigorw assembleHap` 构建通过。
  - [x] 实体手机联调验收（2026-12-10，Windows 11 WinUI 主窗口 + nova 14 Ultra / API 26，同一 `100.68.4.0/22` WLAN）：完成双端局域网双向自动发现、同设备进出应用唯一标识与即时下线、已配对设备双向隐藏、6 位核验码免扫码配对、跨重启自动重连与上线/离线自动消失提示、双端手动「连接 / 断开连接」（主动断开后不自动重连，双端均可手动发起恢复）以及任一端「删除配对并撤销授权」双向同步清理的完整验收。API 24 模拟器未在本次 3A 验收中执行局域网多播联调。
  - [x] 安全、I/O 性能与崩溃恢复加固验证（Windows 11 / .NET SDK 10.0.404）：全解决方案 Release 构建 0 警告、0 错误；`HongChuangLink.Tests` 全部 13 组集成测试通过，覆盖 TLS 1.3 强制、ECDSA P-256 挑战-应答与单次 WS 票据、二维码配对操作员审批、临时并已清理的 CNG 密钥容器、MOTW `Zone.Identifier` 标记、无锁分块正文读取、确定性断电故障恢复以及并发无锁反向分享读取；HarmonyOS 工程 `hvigorw assembleHap` 构建通过。

### 阶段 3B：可配置的双端静默直发

- 验证码、纯文本与链接双端静默直发：在已授权设备间免二次确认地发送，并自动写入剪贴板或系统通知。
- 可配置开关与隐私边界：用户可分别配置验证码、文本、链接是否静默接收，默认关闭。
- 验收：各类型静默直发在锁屏、后台与进程回收后只有一份最终结果；未授权或已撤销设备不可静默投递。

### 阶段 3C：默认设备免确认文件接收与系统集成

- 默认设备文件免确认自动接收落盘：来自默认设备的文件在授权后可跳过逐次确认，直接落盘到收件箱。
- Windows 资源管理器右键发送：多文件与文件夹自动流式打包为 zip 后按现有分块协议发送。
- HarmonyOS 系统分享接入：手机系统分享面板可将内容直接投递到已配对电脑。
- 验收：多文件与文件夹打包后可断点续传且完整性一致；系统分享来源与去重可核验。

## V0.2.0 阶段开发与验收进度

- [x] **HarmonyOS API 26 正式升级**：基于 API 变更助手扫描结果（1,406 条去重后核查 4 处行为变更均已有安全保护），将 `compatibleSdkVersion` 升至 `26.0.0` 并精简冗余 `deviceInfo.apiAvailable('26.0.0')` 门控。
  - 验证环境：DevEco Studio `hvigorw.bat assembleHap --no-daemon` 编译通过（0 error）。
- [x] **修复底部悬浮胶囊双机选中指示差异**：引入 `TabsController` 统一 `selectTab()` 驱动消除 `openRoute` / `onGoDevicesTab` 导致的选中态脱节；调整 `barWidth`（`small: 300 / medium: 320 / large: 360`）与 `barSideMargin: 12` 以适配窄屏（如 Mate 60 Pro ~360vp）并采用 `ImmersiveStyle.REGULAR` 保持文字图标清晰居中、零省略号。
  - 验证环境：**实体手机 `nova 14 Ultra`（`MRT-AL10` / HarmonyOS `7.0.0.130` / API 26）** 实测冷启动及深浅色切换，「设备 / 传输 / 设置」三页签蓝色高亮与当前页 100% 同步，截图核查零断层、零省略号、Faultlogger `jscrash` 新增 `0` 条。（注：API 26 `barFloatingStyle` 静态选中态本身不常驻椭圆滑块；`Mate 60 Pro` 窄屏实机待复测。）
- [x] **HarmonyOS 系统分享直投默认电脑（3C）**：`module.json5` 扩充 `general.image / video / audio / file / object` 至 `maxFileSupported: 50`；`SystemShareBridge.ets` 汇总全部记录并支持多文件 URI 去重；`UploadPanel.ets` 新增 `enqueueIncomingUploadUris`（空闲立即直投、传输中追加队尾不中断当前任务）；`Index.ets` 支持文件多图与文本链接直投默认电脑及 Toast 状态反馈。
  - 验证环境：DevEco `arkts_check` 与 `hvigorw.bat assembleHap --no-daemon` 通过；真实相册/文件管理器分享直投双端联调待手动复测。
- [x] **Windows → HarmonyOS 对等多文件/文件夹打包分享（3C）**：新增 `SharePackageBuilder` 流式无压缩 ZIP 打包器（`ArrayPool`、跳过符号链接/重解析点、路径穿越防护、重名去重、8 GiB 上限、引用计数延迟删临时包与 24h 孤儿清理）；WinUI「向手机分享文件」支持多选文件与选择文件夹，并展示打包进度；单文件保持零拷贝原路直通。
  - 验证环境：**Windows 本机**（.NET SDK 10.0.405）Release `-warnaserror` 构建 0 警告 0 错误，`SharePackageTests`（含修复后的 24h 孤儿清理测试顺序）随全量 `95 / 95` xUnit 测试通过。
- [x] **Windows 纯 Win32 系统托盘常驻与可选开机自启**：新增 `DesktopPreferencesStore`（`MinimizeToTrayEnabled` 默认开）、`StartupRegistrationService`（HKCU Run `--minimized`，默认关）、`SystemTrayService`（纯 Win32 `Shell_NotifyIconW`，支持 `TaskbarCreated` 重建与右键菜单）；拦截 `AppWindow.Closing` 隐藏进托盘并首次弹气泡；「设置与隐私」新增「系统与常驻」卡片与托盘菜单实时同步。
  - 验证环境：**Windows 本机** Release 构建 0 警告 0 错误，冷启动冒烟存活正常且 `crash.log` 零新增；托盘气泡、`explorer.exe` 重启图标恢复与开机 `--minimized` 静默自启待桌面人工复测。
- [x] **无线触控板 + PPT 演示翻页器 + 媒体键遥控**：复用现有加密 `WSS /v1/control` 通道，零新端口/防火墙规则。Windows 新增 `RemoteInputProtocol`（严格 11 键白名单、`move [-320,320]` / `scroll [-600,600]` 限幅与频次限流）、`Win32RemoteInputInjector`（`SendInput` 默认关闭、遵循 UIPI、急停释放 `LEFTUP`）；设备页与设置页新增同步授权开关、全页常驻红色警示条与「一键急停」按钮，断连/撤销/停宿主自动急停。HarmonyOS 新增 `ControlChannelManager` 遥控收发、`RemoteControlView` 专页及「传输」页通栏「遥控触控」卡片。
  - 验证环境：**Windows 本机** Release 构建 0 警告 0 错误，`RemoteInputProtocolTests` 随全量 `95 / 95` xUnit 测试通过；**实体手机 `nova 14 Ultra`（API 26）** 实拍「传输」页入口与「无线触控与 PPT 遥控」专页渲染正常、零崩溃。真实双端在线触控板/PPT 翻页/UIPI 拦截待联调复测。
- [ ] **待人工/双端复测项**：`Mate 60 Pro` 窄屏胶囊复测；相册/文件管理器多文件分享直投实测；Windows 多文件/文件夹打包供手机下载完整性复测；桌面托盘右键、`explorer` 重启与开机自启实测；在线无线触控、PPT 翻页与管理员窗口 UIPI 拦截提示实测。
- [ ] **正式切版与上架准备**：确认上述人工复测通过后再更新版本号并发布 `v0.2.0` Release；上架前须替换 `com.example.hongchuanglink` 正式包名并完成电子版权证书、备案评估与正式 Release `.p12/.cer/.p7b` 签发。


## M0 后端任务清单

- [x] 双端独立构建，Windows 回环 HTTPS/WSS 与合成 H.264 解码。
- [x] 交付前端诊断命令、状态、错误码和合成夹具。
- [x] Windows 探针提供错误 IP SAN 测试入口，保留正确证书的默认用法。
- [x] Windows 探针显示合成 WSS 消息的收件回执。Windows Release 回环通过，API 24 模拟器用独立 HAP 经 HDC 反向转发，用正确证书完成 HTTPS 健康检查和 WSS 回显，Windows 控制台显示回执。API 26 真机未连接，实体机和证书错误路径仍按下一项验收。
- [ ] API 24 模拟器及 API 26 真机分别验证 HTTPS/WSS 的正确 CA、错误 CA、错误 IP SAN，以及 HTTPS 信任参数改变后的行为。
- [ ] 真机授权原生采集，Windows 解码手机码流。分别记录切应用、拒绝和系统停止结果。
- [x] 执行 API 24 模拟器独立 PasteButton 点击读取验证。
- [ ] 执行 API 26 真机独立 PasteButton 授权与点击读取验证。

## M0 环境和进度

- HarmonyOS HAP 由 DevEco API 26 SDK 构建，产物同时声明 API 24 为目标和最低版本。已有 ArkTS 上传、下载代码的异常标注警告随迁移保留。
- Windows 使用 Windows 11 23H2 和 .NET SDK 10.0.404。Release 构建零警告。回环集成测试覆盖 HTTPS 健康检查、HTTPS/WSS 拒绝错误 CA 与 IP SAN、分片回显、4096 字节上限、二进制拒绝和带空闲连接的宿主关闭。
- Windows 本机补测了探针 CLI 的默认 IP SAN、显式 IP SAN 不匹配及无效参数。使用探针输出的受信任 CA 时，默认地址返回 HTTP 200，地址与 IP SAN 不匹配时客户端拒绝证书。
- Windows 本机的 Media Foundation H.264 原型已通过。系统解码器输出两帧 64×64 NV12，测试核对帧数、尺寸和红蓝像素。缺少 SPS/PPS 的样本失败，随后可创建新解码器继续解码。测试输入是合成 Annex B 码流，手机采集和媒体传输待联调。
- Windows M0 WinUI 3 前端（`windows/HongChuangLink.App`，Windows App SDK 1.8 无包模式）已在本机 Windows 11 验收：Release 构建零警告，含「设备 / 传输 / 收件箱 / 设置」侧边导航、五种假数据场景切换、带倒计时与过期刷新状态的配对二维码弹窗、保持比例并支持 Esc 退出全屏与结束清屏的独立投屏窗口（`ScreenShareWindow`），以及按生命周期顺序启停释放 `ProbeIdentity` + `ProbeHost` 的内嵌 Kestrel 诊断宿主（本机 HTTPS `/v1/health` 自检返回 200）。本机系统默认 PATH 指向 .NET 8 Runtime，直接运行编译产物时需设置 `DOTNET_ROOT` 指向本机 .NET 10 SDK/Runtime 目录。
- API 24 模拟器可安装和启动独立测试包。测试包使用专用包名，避免覆盖模拟器里已有的签名版。
- API 24 模拟器 PasteButton 实测通过：使用 DevEco API 26 SDK、API 24 target 配置构建独立 HAP，安装成功。先写入 39 个字符的纯文本，再点击系统 PasteButton，回调成功并读取到 39 个字符。构建提示 getData 所需的 ohos.permission.READ_PASTEBOARD，但本次用户点击流程读取成功。Mate 60 Pro API 26 未连接，真机及空/非文本错误分支待测。
- HarmonyOS M0 前端原型已在 API 24 模拟器验收：`Navigation` + `NavPathStack` 承载「设备 / 传输」双底部标签、五种假数据场景切换、扫码确认页、含系统 `PasteButton` 的发送确认页（初始草稿为空，点击授权后生成预览）、投屏状态页与顶部共享状态条、设置与隐私页；原有联调页完整保留在「开发诊断」入口，经 HDC 反向转发连接本机 `HongChuangLink.Probe` 验证探针可用。真机 UI 与 `PasteButton` 实板读取接线待联调。
- API 24 模拟器通过 HDC 反向转发访问 Windows 探针。Network Kit WSS 用正确 CA 收到回显，用另一 CA 连接失败。HTTPS 在新端点首先使用错误 CA 时返回 2300060，改用正确 CA 和 PIN 后返回 200。在同一进程内成功请求后再换错误 CA 仍返回 200，设置 `Connection: close` 也复现。HTTPS 复用后的信任验证和移动端错误 IP SAN 待查。
- 实体机目标为 Mate 60 Pro，之前的 File-Transfer 调试包在 HarmonyOS 7.0.0.111（API 26）安装。迁移后的双端真机 HTTPS/WSS 验收、屏幕采集以及手机码流解码待完成。之前的 WLAN 使用两个不同的 IPv4 /22 网段，TLS 路由可达，仍需在目标同网段场景复测。
- 旧版 Go 服务的文件传输结果属于迁移前基线。C# 接收端的实测结果见上方 M1 联调记录。

每项按独立验收条件审核、测试，再审核暂存内容并执行 `git diff --cached --check` 后提交。真机、模拟器和 Windows 本机结果分别记录。
