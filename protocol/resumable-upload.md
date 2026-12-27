# HarmonyOS → Windows 可恢复分块上传契约

本规范定义手机向已配对 Windows 电脑传输文件的可恢复分块上传协议、服务端锁外流式 I/O 管线以及崩溃/掉电恢复行为。实现位于 `windows/HongChuangLink.Host/UploadStore.cs` 与 `harmonyos/entry/src/main/ets/upload/`。

---

## 1. 路由与请求规范

所有路由均运行在 TLS 1.3 之上，并要求请求头携带 `Authorization: Bearer <sessionToken>`。响应统一设置 `Cache-Control: no-store`。

| 方法与路径 | 请求体 | 成功状态码与语义 |
| --- | --- | --- |
| `POST /v1/uploads` | JSON 元数据（`requestId`、`fileName`、`size`、`sha256`） | `201 Created`（新建任务）或 `200 OK`（同一 `requestId` 且元数据一致的幂等重试） |
| `GET /v1/uploads/{uploadId}` | 无 | `200 OK`，返回当前已提交偏移与任务状态 |
| `PUT /v1/uploads/{uploadId}/chunks/{offset}` | `application/octet-stream` 单块原始字节；可选请求头 `X-Chunk-Sha256` | `200 OK`，返回更新后的 `committedOffset` |
| `POST /v1/uploads/{uploadId}/complete` | 无 | `200 OK`，核验整文件 SHA-256 通过后原子移入 `inbox/` 并返回最终落盘文件名 |
| `DELETE /v1/uploads/{uploadId}` | 无 | `200 OK`，取消任务、关闭句柄并清理临时 `.part` 数据文件 |

### 1.1 创建上传请求体
```json
{
  "requestId": "<22 字符无填充 Base64URL，16 字节随机值>",
  "fileName": "report.pdf",
  "size": 10485760,
  "sha256": "<64 位小写十六进制整文件 SHA-256>"
}
```

- **文件名安全校验**：拒绝包含路径分隔符（`/`、`\`）、冒号、通配符、控制字符、尾随空格或句点，以及 Windows 保留设备名（`CON`、`PRN`、`AUX`、`NUL`、`COM1`–`COM9`、`LPT1`–`LPT9`）的名称，所有磁盘路径均由服务端随机生成的 `uploadId` 构造。
- **文件大小与自适应分块粒度**：单文件上限 `8 GiB`；服务端根据 `size` 动态协商 `chunkSize`：
  - `size <= 256 MiB`：`1 MiB`（`1,048,576` 字节）
  - `256 MiB < size <= 2 GiB`：`2 MiB`（`2,097,152` 字节）
  - `size > 2 GiB`：`4 MiB`（`4,194,304` 字节）

### 1.2 单块完整性摘要 `X-Chunk-Sha256`
- 客户端可在每个分块请求头携带 `X-Chunk-Sha256: <64 位十六进制>`（大小写不敏感，服务端先去空白并转小写）。当前 HarmonyOS 客户端对每个分块都会发送。
- 服务端在**锁外**把请求体完整读入租用缓冲区后，对同一块内存计算一次 SHA-256 并比较，**校验通过之前不触碰磁盘、不推进 `committedOffset`**。摘要计算与流式整文件哈希共用同一次内存读取，不额外读盘。
- 摘要格式非法返回 `400 invalid_chunk_sha256`；摘要不一致返回 `422 chunk_integrity_check_failed`，任务保持 `receiving`，客户端按 1.4 的退避规则重传该块。
- 未携带该请求头时行为与旧版一致，仍由完成阶段的整文件 SHA-256 兜底。

### 1.3 按设备隔离的上传任务
- 宿主根据会话令牌解析出调用方 `deviceId`，记录为任务的 `ownerDeviceId` 并写入 `meta.json`。
- 其他设备访问该任务（查询、写块、完成、取消）一律返回 `404 upload_not_found`，不泄露任务是否存在。
- “同时只允许一个接收中任务”的限制按设备计算：不同设备可以并发上传；同一设备若已有空闲未满 **30 分钟**的活动接收任务，发起新上传（`POST /v1/uploads`）返回 `409 {"code":"upload_in_progress","activeUploadId":"<旧任务ID>"}`（针对该任务并发发起写块、完成或取消时，若其正处于锁外哈希校验/收尾期间则返回 `409 {"code":"upload_busy","activeUploadId":"<任务ID>"}`）；若同设备旧 `receiving` 任务闲置超过 **30 分钟**，新任务自动将旧任务置为 `cancelled`、清理 `data.part` 并接管上传。宿主重启后的 `Recover()` 同样按设备分组，每台设备最多保留一个接收中任务。
- 设备被撤销或因同一手机重新配对而被替换时，宿主立即清除该设备所有未完成任务的内存记录与磁盘目录；已交付至 `inbox/` 的文件保留。
- `Recover()` 会清除所有状态（含 `completed`、`cancelled`、`failed`、`receiving`）`updatedAtUtc` 距今超过 **7 天**的任务元数据目录（`uploads/{id}`），不删除 `inbox/` 中用户已收到的文件。

### 1.4 状态响应与错误码分类
状态响应 JSON：
```json
{
  "uploadId": "...",
  "state": "receiving | completed | cancelled | failed",
  "committedOffset": 1048576,
  "chunkSize": 1048576,
  "fileName": null
}
```
（仅当 `state == "completed"` 时 `fileName` 为实际落盘至 `inbox/` 的去重文件名，其余状态为 `null`。）

| HTTP 状态码 | 错误码 `code` | 触发条件 |
| --- | --- | --- |
| `400` | `invalid_json` / `invalid_request_id` / `invalid_filename` / `invalid_size` / `invalid_sha256` / `invalid_offset` / `invalid_chunk_sha256` | 元数据、偏移参数或分块摘要格式非法 |
| `401` | `unauthorized` | 会话令牌缺失、过期或设备已撤销 |
| `404` | `upload_not_found` | `uploadId` 不存在，或任务属于其他设备 |
| `409` | `upload_in_progress` / `upload_busy` / `upload_request_conflict` / `offset_conflict` / `upload_state_conflict` / `upload_incomplete` / `upload_completed` | 并发任务冲突（`upload_in_progress` 与 `upload_busy` 响应体额外附带 `activeUploadId`）、偏移不等于当前 `committedOffset`、块长度不符或状态不允许 |
| `422` | `chunk_integrity_check_failed` | 单块 `X-Chunk-Sha256` 与实际收到的字节不一致（任务保持 `receiving`，可重传该块） |
| `422` | `integrity_check_failed` | 完成阶段整文件 SHA-256 与声明值不匹配（任务置为 `failed` 并删除临时数据） |
| `507` | `insufficient_storage` | **仅限真实磁盘空间不足**（建任务前可用空间检查不足，或写盘捕获 Windows `ERROR_DISK_FULL 0x70` / `ERROR_HANDLE_DISK_FULL 0x27` / POSIX `ENOSPC 28`） |
| `500` | `storage_write_failed` | 非磁盘满的其他底层文件系统 I/O 异常 |

---

## 2. 服务端 I/O 路径与崩溃/掉电恢复机制

1. **锁外流式读取与锁外哈希校验**：`PutChunkAsync` 仅在阶段一持短锁校验任务状态与预期偏移，随即**释放互斥锁并在锁外将网络请求体读入 `ArrayPool<byte>` 租用缓冲区并核验 `X-Chunk-Sha256`**；重启后续传重建已提交前缀 `IncrementalHash` 以及 `CompleteAsync` 重启后流式计算整文件 SHA-256 同样通过单任务 `IsBusy` 忙标志互斥、**在全局存储锁外流式读取磁盘**，确保数 GiB 大文件校验期间零阻塞其他设备或状态查询请求。
2. **预写落盘顺序与可调检查点间隔**：
   - 单测存储默认 `commitIntervalChunks = 1`，持久化宿主（`BuildForPersistent`）默认 `UploadCommitIntervalChunks = 8`（即 `8 MiB` 一次持久化屏障，可配置为 `1..64` 以评测持久性与吞吐权衡）：先对数据流执行 `Flush(true)` 将内核页缓存刷入存储介质，再以 `FileOptions.WriteThrough` + `Flush(true)` 写出 `meta.json.tmp`，最后用 `MoveFileExW(MOVEFILE_REPLACE_EXISTING | MOVEFILE_WRITE_THROUGH)` 覆盖 `meta.json`（非 Windows 平台回退 `File.Move`）。
   - 新建任务时向 `FileStreamOptions.PreallocationSize` 传递目标长度 `size` 作为打开句柄期间的操作系统写提示（Windows 在句柄关闭或截断时会释放未写区域，因此文件逻辑长度始终从 0 开始，崩溃与重启恢复逻辑严格以文件逻辑长度与 `meta.json` 为准，不依赖持久化预分配）。
   - 上述全部磁盘操作经由 `IStorageFileSystem` 抽象（`StorageFileSystem.cs`），生产环境使用 `PhysicalStorageFileSystem`，持久化屏障崩溃快照检验器（`CrashStateEnumerator`）使用内存模拟实现，见第 4 节。
   - 若刷盘或元数据重命名期间发生异常（含文件锁冲突 `UnauthorizedAccessException`），内存中的 `CommittedOffset` 立即回滚至本块写入前的值并重置运行时流句柄。
   - **操作系统边界如实说明**：Windows 用户态未暴露类似 POSIX 对父目录描述符单独调用 `fsync(dirfd)` 的接口，同卷目录项重命名的掉电原子性依赖 NTFS 日志保证；若配置了大于 1 的检查点间隔，掉电后重启最多回退一个检查点间隔内的未持久化块，客户端按服务端返回的 `committedOffset` 自动续传。
3. **启动恢复（`Recover()`）与防泄漏清理**：
   - 首先对每个上传子目录执行**单目录异常隔离恢复**：仅对目录名非法、`meta.json` 缺失或 JSON 损坏、字段校验不通过的孤儿上传目录执行清理，若某个目录因文件被杀毒/资源管理器短暂占用等瞬态 I/O 异常无法读取，则隔离跳过该条目而不中断宿主启动，亦不误删仍可恢复的 `.part` 数据。
   - 对存活的 `receiving` 任务，将 `data.part` 尾部超出持久化 `committedOffset` 的未提交字节截断。
   - 对已完成移入 `inbox/` 但状态尚未写回 `completed` 的掉电重命名临界窗口（`state == "receiving"` 且 `committedOffset == size` 且 `data.part` 已不存在），核对目标文件存在、字节长度一致且重新计算 SHA-256 匹配后幂等推进为 `completed`；对于已是 `completed` / `cancelled` / `failed` 的终态记录采用 **`O(1)` 元数据恢复**，启动时不再重读收件箱历史大文件。
4. **网络来源安全标记（MOTW）**：文件验证通过移入 Windows `inbox/` 后，自动写入 NTFS 备用数据流 `<file>:Zone.Identifier`（`[ZoneTransfer]\r\nZoneId=3`），使 Windows SmartScreen 等系统级安全防护正常生效。

---

## 3. HarmonyOS 客户端自动重试与快速断点续传

- **分块指数退避自动重试**：单块上传遭遇瞬时网络波动时，客户端自动先以 `GET /v1/uploads/{uploadId}` 对账服务端是否已落盘该块，未落盘则按 `300ms → 800ms → 1800ms` 退避重试，避免一次无线抖动即中断大文件传输。
- **分块摘要重传**：收到 `422 chunk_integrity_check_failed` 时视为可重试错误，进入与网络抖动相同的退避重传路径；其余 `422`（如 `integrity_check_failed`）立即终止并提示用户。
- **按设备分槽草稿与 409 自愈**：客户端上传草稿按 `active-upload-v2-<deviceId>` 独立分槽存储；在同一设备选择新文件或通过系统分享载入新文件覆盖既有草稿前，自动调用 `DELETE /v1/uploads/{uploadId}` 释放远端任务；若 `POST /v1/uploads` 遇到历史崩溃遗留的 `409 upload_in_progress` 且返回 `activeUploadId`，客户端自动发送一次 `DELETE` 清理孤儿任务并透明重发创建请求。
- **主动取消与后台脱附前缀哈希**：上传进行中用户可随时点击「取消上传」，客户端立即中止在途等待（100ms 可中断退避）并通知服务端清理；服务端跨重启续传时的已落盘前缀哈希重建在后台独立任务（`PrimingHashTask`）中解耦执行，避免单块 HTTP 超时导致慢盘大文件反复归零重算。
- **持久化授权与边缘采样快速续传**：自 HarmonyOS API 12 起 `ohos.permission.FILE_ACCESS_PERSIST` 已调整为 `normal`（`system_grant`）普通权限；客户端已在 `module.json5` 中声明该权限并对 `fileShare.persistPermission` / `activatePermission` 做日志化调用。对于未授权、系统撤销或不支持持久化授权的 URI，在进程重启续传需用户重选原文件时，客户端平滑回退至结合文件名、字节长度、`mtime` 与首尾各 64 KiB 的 `sampleSha256` 快速核验原文件一致性，免去对数 GiB 文件重复阻塞计算整文件哈希（采样不匹配时自动回退全量 SHA-256 核验）。

---

## 4. 受 ALICE 启发的持久化屏障崩溃快照检验（实验 E3）

`windows/HongChuangLink.Host/CrashStateEnumerator.cs` 在内存模拟文件系统上执行多块上传及“中断恢复续传 → 取消”工作负载，按持久化屏障（`FlushToDiskAsync`、`WriteThroughFile`、`MoveFileWriteThrough`）记录操作，并枚举以下崩溃磁盘镜像：

1. 每个屏障之前的持久状态；
2. 屏障窗口内未刷盘待写队列全部丢失、仅前 4 KiB 落盘、多笔待写前缀/乱序子集落盘以及跨 4 KiB 扇区边界尾部撕裂的状态；
3. 通过外部 `MutatingStorageFileSystem` 装饰器注入的原地非原子覆写元数据半截撕裂、省略数据刷盘、先写元数据后写数据状态（生产 `UploadStore` 代码内零故障开关）；
4. 每个崩溃镜像首次恢复后的**二次掉电再恢复**幂等性验证。

对每个镜像重新构造 `UploadStore`（触发 `Recover()`），检查三条不变式：收件箱中的文件必须与原始负载逐字节相同；`receiving` 任务的 `data.part` 长度必须等于 `committedOffset` 且前缀逐字节一致；客户端已收到持久确认的偏移在恢复后不得丢失、回退或变为 `failed`。

验证命令：`HongChuangLink.Probe --crash-enumerate [--json <out.json>]`。正常实现必须 0 违例；人为引入“去掉数据刷盘 / 先写元数据后写数据 / 元数据原地覆写”三种变异类别时均须检出违例，该断言同时纳入自动化测试套件。

---

本文档采用 [CC BY-SA 4.0](../LICENSE-docs) 许可协议授权。
