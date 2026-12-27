# Windows → HarmonyOS 反向文件与打包分享契约

本规范定义电脑向已配对鸿蒙手机显式分享单个文件（零拷贝直通）或多文件/文件夹（无压缩流式 ZIP 打包）的发现、逐块摘要下发、队列序号串联接收、服务端无锁并发读取、临时包生命周期清理，以及手机端基于鸿蒙公共下载目录直写与同目录原子重命名的零冗余接收流程。实现位于 `windows/HongChuangLink.Host/ShareStore.cs`、`windows/HongChuangLink.Host/SharePackageBuilder.cs` 与 `harmonyos/entry/src/main/ets/download/`。

---

## 1. 安全边界与路由规范

- **最小暴露原则**：服务端仅暴露用户在 WinUI 界面显式选择并确认发布的当前单个活动文件（上限 `8 GiB`），不提供任何目录遍历或按本机路径读取的接口；所有 HTTP 响应与错误体均不包含 Windows 本机文件系统路径。
- 所有路由运行在 TLS 1.3 之上，要求 `Authorization: Bearer <sessionToken>`，响应带 `Cache-Control: no-store`。

| 方法与路径 | 成功响应 | 错误与状态变更处理 |
| --- | --- | --- |
| `GET /v1/offers` | `200 application/json`，`{"offers":[<简要 offer>]}`（无活动分享时为空数组 `[]`；列表摘要不含大体积 `chunkSha256` 数组） | `401` 鉴权失败 |
| `GET /v1/offers/{offerId}` | `200 application/json`，包含完整 **`chunkSha256` 逐块 SHA-256 清单**的单个 offer 详情 | `404 offer_not_found`（未知 ID）；`410 offer_gone`（分享已取消、被新文件替换或源文件已被外部修改/删除） |
| `GET /v1/offers/{offerId}/chunks/{offset}` | `200 application/octet-stream`，长度为 `min(chunkSize, size - offset)` 的原始字节 | `400`（offset 非法）；`416`（offset 越界或未按 `chunkSize` 对齐）；`410 offer_gone`（读取时源文件元数据或该块 SHA-256 发生变化） |

### 1.1 分享详情 JSON 结构
```json
{
  "offerId": "<22 字符无填充 Base64URL>",
  "fileName": "archive.zip",
  "size": 4194304,
  "sha256": "<64 位小写十六进制整文件 SHA-256>",
  "chunkSize": 1048576,
  "chunkSha256": [
    "<块 0 的 64 位小写十六进制 SHA-256>",
    "<块 1 的 64 位小写十六进制 SHA-256>",
    "<块 2 的 64 位小写十六进制 SHA-256>",
    "<块 3 的 64 位小写十六进制 SHA-256>"
  ],
  "queueIndex": 1,
  "queueTotal": 3
}
```

其中 `queueIndex`（从 `1` 开始）与 `queueTotal` 为可选字段，仅在 Windows 端选择多个文件**分别发送**队列时携带；手机端据此展示 `队列 i / N` 并在上一文件 `saved_direct` 校验落盘完成后自动串联接收下一项。

当电脑端发布新分享或取消分享时，宿主同时通过控制平面 `/v1/control` 实时广播 `offer_changed` 帧通知在线手机刷新。

`chunkSize` 由电脑端按文件大小选择，规则与上传方向一致：`size <= 256 MiB` 为 1 MiB，`size <= 2 GiB` 为 2 MiB，更大为 4 MiB。手机端必须使用详情中的 `chunkSize` 计算分块偏移。

---

## 2. Windows 服务端无锁并发读取与外部修改检测

1. **单遍预计算与共享句柄打开**：发布分享时顺序扫描一遍源文件，同时算出整文件 SHA-256 与逐块 `ChunkDigests`，随后以 `FileShare.ReadWrite | FileShare.Delete` 与 `FileOptions.Asynchronous | FileOptions.RandomAccess` 打开只读 `SafeFileHandle`（绝不锁死用户在资源管理器中编辑或删除自身源文件的权限）。
2. **引用计数租约与无锁并发分块读取**：每个分块请求通过轻量租约（`TryAcquireReader` / `ReleaseReader`）持有 `SafeFileHandle` 引用，使用 **`RandomAccess.ReadAsync`** 在无锁状态下并发读取不同偏移分块至 `ArrayPool<byte>` 租用缓冲区（`PooledChunk`），彻底消除串行锁瓶颈与每块重复开关文件句柄开销。
3. **实时防篡改退役**：分块返回前以常数时间比对该块摘要与发布时的 `ChunkDigests[index]`，并复核源文件长度与最后修改时间；一旦检测到源文件被外部修改或删除，立即将该 offer 退役（当最后一个在途读者退出后自动释放底层 `SafeFileHandle`）并返回 `410 offer_gone`。

---

## 3. HarmonyOS 下载端直写原子保存（零额外重读）

针对传统“先写应用沙箱 → 整文件重读校验 → 保存前二次校验 → 截断打开目标文件整文件拷贝”（下载 1 GiB 需写 2 GiB、读 3 GiB、占用 2 倍空间且中途崩溃留下残缺同名文件）的存储栈瓶颈，客户端采用鸿蒙特有机制优化如下：

1. **专属下载目录持久授权**：首次开始下载时通过 `picker.DocumentViewPicker` 的 **`DocumentPickerMode.DOWNLOAD`** 模式获取应用在系统公共 `Download` 目录下的专属目录路径（若运行环境不支持或用户取消，则平滑回退至应用沙箱路径并在校验后调起保存选择器，回退拷贝失败时自动 `unlink` 半截目标文件）。
2. **直写隐藏 `.part` + 逐块与流式整体双校验**：
   - 直接在目标下载目录内创建 `.<fileName>.<offerId前8位>.part` 临时文件；
   - 每收到一块数据，立即对照 `offer.chunkSha256[chunkIndex]` 校验单块完整性，通过后写入 `.part` 并喂入流式整体 `cryptoFramework.Md('SHA256')`（断点续传启动时顺序补喂一次 `[0, offset)` 已落盘前缀）；
   - 每 4 块及尾块执行 `fileIo.fsync` 后更新下载草稿偏移。
3. **同目录原子重命名**：全部分块写完并核对流式整体 SHA-256 与最终文件大小一致后，执行 `fileIo.fsync`、关闭文件描述符，在同一文件系统目录内调用 **`fileIo.rename`** 原子重命名为最终文件名（若同名文件已存在则自动分配 ` (1)`..` (999)` 不冲突名称）。
   - **I/O 收益（正常路径，以 1 GiB 为例）**：磁盘写入量 **1 GiB**（减半），额外校验读取量 **0 GiB**（省去 3 GiB 重读），峰值空间占用 **1 GiB**，且用户在公共下载目录中看到的永远是“不存在”或“100% 校验完整的最终文件”。

## 4. 多文件与文件夹无压缩打包分享契约（`SharePackageBuilder`）

为在不破坏既有 `/v1/offers/*` 分块下载线级协议的前提下支持多文件、文件夹及混合选择发送，服务端按以下规则将多对象输入归并为受控临时 ZIP 包：

1. **单文件零拷贝直通**：当输入仅包含单个普通文件（非目录、非 `ReparsePoint`/符号链接）时，`SharePackageBuilder.IsSingleRegularFile` 判定通过并直接由 `ShareStore` 发布源文件，不产生任何临时副本。
2. **无压缩流式打包**：多文件、文件夹或混合选择通过 `ZipArchive` 以 **`CompressionLevel.NoCompression`** 流式写入 `%TEMP%\HongChuangLink\OutgoingShares` 受控私有临时目录（使用 `ArrayPool<byte>.Shared` 租用 **`1 MiB`** 池化缓冲），最大化局域网打包速度并减少 CPU 占用；总源大小与最终生成的 `.zip` 体积上限均复用 `ShareStore.MaxFileSize`（**`8 GiB`**）。
3. **条目路径安全过滤与去重**：
   - 严格跳过任何 `FileAttributes.ReparsePoint` 目录/文件及符号链接（防止目录逃逸与循环引用）；
   - 所有 ZIP 条目名称统一为正斜杠相对路径，严格拒绝 `..` 路径穿越段、盘符与绝对路径，拦截或净化非法字符与控制符；外层生成的 `.zip` 文件名另行校验并净化 Windows DOS 保留设备名（`CON`/`PRN`/`AUX`/`NUL`/`COM1..9`/`LPT1..9`）；
   - 同级重名条目自动追加 ` (1)`、` (2)` 等后缀去重；打包中途取消或遇到磁盘已满等异常时立即删除半成品临时文件。
4. **引用计数延迟清理与孤儿包回收**：
   - `ShareStore` 内部通过活跃分享条目 `ShareEntry` 的读者租约计数（`_readers`）与退役标记（`_retired`）实现延迟删包，确保正在下载中的临时 ZIP 在全部读者退出前不会被提前删除；同时在 `SharePackageBuilder.ActivePackageRefCounts` 登记持有关系，防止孤儿包清扫误删活跃临时包；
   - 宿主启动时调用 `CleanupOrphanPackages` 自动清理超过 **24 小时**（`DefaultOrphanMaxAge`）且无活跃引用的历史孤儿临时包。

---

本文档采用 [CC BY-SA 4.0](../LICENSE-docs) 许可协议授权。
