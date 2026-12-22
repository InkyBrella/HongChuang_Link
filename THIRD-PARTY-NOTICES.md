# 第三方组件清单

本项目直接引用及传递引用的第三方组件如下。版本号与许可证信息已通过 `dotnet list windows/HongChuangLink.slnx package --include-transitive` 及本地 NuGet 包 `.nuspec` 元数据核对确认。

## 1. Windows 端直接依赖（NuGet）

| 组件 | 版本 | 用途 | 许可证 | 引用位置 |
| --- | --- | --- | --- | --- |
| QRCoder | 1.7.0 | 生成配对二维码位图 | MIT | `windows/HongChuangLink.App/HongChuangLink.App.csproj` |
| Vortice.MediaFoundation | 3.8.3 | 调用 Windows Media Foundation 解码 H.264 | MIT | `windows/HongChuangLink.Media/HongChuangLink.Media.csproj` |
| Microsoft.WindowsAppSDK | 1.8.260921001 | WinUI 3 桌面界面框架 | 微软软件许可条款（包内 `license.txt`，源码仓库 MIT） | `windows/HongChuangLink.App/HongChuangLink.App.csproj` |
| Microsoft.AspNetCore.App | 随 .NET 10 | Kestrel HTTPS / WSS 服务端宿主框架 | MIT | `windows/HongChuangLink.Host/HongChuangLink.Host.csproj` |
| .NET 运行时与基础类库 | 10.0 | 跨平台基础类库、密码学与网络 I/O | MIT | `windows/*` 各工程 |
| xunit | 2.9.3 | 单元测试与集成测试断言框架（仅测试工程） | Apache-2.0 | `windows/HongChuangLink.Tests/HongChuangLink.Tests.csproj` |
| xunit.runner.visualstudio | 3.0.2 | `dotnet test` VSTest 测试发现与执行适配器（仅测试工程） | Apache-2.0 | `windows/HongChuangLink.Tests/HongChuangLink.Tests.csproj` |
| Microsoft.NET.Test.Sdk | 17.13.0 | .NET 标准测试平台宿主 SDK（仅测试工程） | MIT | `windows/HongChuangLink.Tests/HongChuangLink.Tests.csproj` |

> 说明：`HongChuangLink.Core`、`HongChuangLink.Host` 与 `HongChuangLink.Probe` 均无第三方 NuGet 包引用。

## 2. Windows 端传递依赖（NuGet）

| 组件 | 版本 | 引入来源 | 许可证 |
| --- | --- | --- | --- |
| Vortice.DirectX | 3.8.3 | `Vortice.MediaFoundation` | MIT |
| Vortice.Mathematics | 2.1.0 | `Vortice.MediaFoundation` | MIT |
| SharpGen.Runtime | 2.4.2-beta | `Vortice.MediaFoundation` | MIT |
| SharpGen.Runtime.COM | 2.4.2-beta | `Vortice.MediaFoundation` | MIT |
| System.Drawing.Common | 6.0.0 | `QRCoder` | MIT |
| Microsoft.Win32.SystemEvents | 6.0.0 | `System.Drawing.Common` | MIT |
| System.Numerics.Tensors | 9.0.0 | `Microsoft.WindowsAppSDK` | MIT |
| Microsoft.WindowsAppSDK.*（Base / WinUI / Runtime / Foundation / DWrite / Widgets / InteractiveExperiences / AI / ML） | 1.8.* | `Microsoft.WindowsAppSDK` | 微软软件许可条款（包内 `license.txt`） |
| Microsoft.Web.WebView2 | 1.0.3179.45 | `Microsoft.WindowsAppSDK` | 微软 WebView2 可再分发许可条款（包内 `LICENSE.txt`） |
| Microsoft.Windows.SDK.BuildTools（及 `.MSIX`） | 10.0.26100.4654 / 1.7.20250829.1 | `Microsoft.WindowsAppSDK`（仅构建期工具） | 微软 Windows SDK 许可条款 |

复核命令（在 `windows/` 目录执行）：

```powershell
dotnet list HongChuangLink.slnx package --include-transitive
```

## 3. HarmonyOS 端

未引入任何第三方 `ohpm` 包，`harmonyos/oh-package.json5` 与 `harmonyos/entry/oh-package.json5` 的 `dependencies` 均为空。仅调用 HarmonyOS NEXT SDK 提供的系统 Kit 接口，SDK 不随本仓库分发。

## 4. 测试数据

| 数据 | 来源 | 位置 |
| --- | --- | --- |
| 64×64 纯色合成 H.264 Annex B 码流 | 使用 `libx264` 编码生成的合成几何色块测试夹具，不含任何第三方受版权保护的音视频内容 | `windows/HongChuangLink.Tests/H264DecoderTests.cs` |

## 5. 图片资源

| 资源 | 位置 | 来源与授权 |
| --- | --- | --- |
| 应用图标与启动分层图标 | `harmonyos/AppScope/resources/base/media/`、`harmonyos/entry/src/main/resources/base/media/`、`windows/HongChuangLink.App/Assets/` | 生成并由项目维护者裁切导出适配双端各分辨率规格；不含第三方版权商标或图库素材 |

## 6. 复制或改写的外部代码

当前仓库未复制任何第三方开源项目的源代码文件。若后续开发引入改编片段，须在源文件原位置注释来源并在此登记：

| 文件 | 来源 | 原许可证 | 用途 |
| --- | --- | --- | --- |
| 无（截至当前提交） | — | — | — |

---

本文档采用 [CC BY-SA 4.0](LICENSE-docs) 许可协议授权。
