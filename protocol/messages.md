# 双向幂等文本/链接直传与离线存储转发契约

本规范定义 HarmonyOS NEXT 客户端与 Windows 11 宿主之间的轻量文本与 URL 链接双向投递契约（M2），涵盖请求级幂等去重、有界离线待发队列、基于事件序号的电脑→手机离线补拉，以及零常驻剪贴板权限的系统入口约定。

---

## 1. 设计约束与载荷边界

1. **零常驻剪贴板权限隐私模型与前台确认协同**：
   - HarmonyOS 客户端不在 `module.json5` 中申请 `ohos.permission.READ_PASTEBOARD` 受限权限，仅通过以下用户显式意图入口获取待发文本或链接：
     1. ArkUI 安全控件 `PasteButton` 单次点击临时授权读取系统剪贴板；
     2. 系统级分享面板（`ohos.want.action.sendData` `skills` 冷启动 `onCreate` 与热启动 `onNewWant`，兼容 `@kit.ShareKit` `systemShare.getSharedData` 与标准 `Want` `uri` / `parameters`）；
     3. 用户在「发送确认」页文本框内直接输入或编辑。
   - **可选前台剪贴板协同开关（均默认关闭）**：
     - HarmonyOS 端提供 `autoSendClipboardOnForeground` 与 `autoCopyForegroundText` 开关：启用前者时，应用获焦仅通过免权限 `getChangeCount()` 检测变化，**不静默直读剪贴板**，统一弹出底部 5 秒自动取消的模态确认弹窗；仅在用户点击右侧 `PasteButton` 安全控件后才完成读取（且先读完数据再关闭弹窗），并在本地执行疑似验证码、口令、私钥、令牌特征过滤及仅允许 `http://` / `https://` URI 回退。
     - Windows 端提供 `AutoCopyInboundText` 开关（持久化失败自动回滚）。双端写入本机剪贴板均限制本地作用域，防止云剪贴板漫游或回声死循环：HarmonyOS 使用 `ShareOption.LOCALDEVICE` 并记录自写指纹，Windows 使用 `Clipboard.SetContentWithOptions` 设置 `IsRoamable = false`、`IsAllowedInHistory = false`。
2. **载荷上限与内容分类**：
   - **正文最大长度**：严格限制为 **64 KiB（`65536` UTF-8 字节）**；超出上限的文本必须改走可恢复文件传输通道，服务端直接拒绝并返回 `413 {"code":"message_too_large"}`（HTTP 请求体硬上限设为 256 KiB 以防御超大 JSON 攻击）。
   - **标题最大长度**：最多保留 `120` 个字符；省略或空白时服务端按类型自动填充默认标题（`"链接分享"` 或 `"文本消息"`）。
   - **类型（`kind`）**：取值为 `"text"` 或 `"link"`。当正文去除首尾空白后以 `http://` 或 `https://`（忽略大小写）开头且不含空白字符时自动归类为 `"link"`，其余归类为 `"text"`；传入其他 `kind` 值返回 `400 {"code":"invalid_kind"}`。
   - **幂等请求标识（`requestId`）**：由发送端生成的 `1..64` 位 ASCII 字符串（仅允许字母、数字、`_`、`-`，推荐 32 位随机十六进制字符串）。

---

## 2. 手机 → 电脑投递：`POST /v1/messages`

### 2.1 请求格式

- **方法与路径**：`POST /v1/messages`
- **认证头**：`Authorization: Bearer <sessionToken>`（缺失或过期返回 `401 {"code":"unauthorized"}`）
- **请求体（`application/json; charset=utf-8`）**：

```json
{
  "requestId": "8f31c9a04e2b4c719d0a1e5b72f8c301",
  "kind": "link",
  "title": "系统分享链接",
  "content": "https://developer.huawei.com/",
  "createdAtMs": 1765623360000
}
```

### 2.2 幂等去重语义与响应状态码

服务端 `MessageStore` 维护按 `(deviceId, requestId)` 复合键索引的幂等表（跨宿主重启从持久化 `messages.json` 恢复，内存额外保留最近 1024 条已清除记录的幂等指纹），所有变更均通过临时文件 `Flush(true)` 加原子 `File.Move(..., overwrite: true)` 落盘（**按设备保留最近 `200` 条常规消息配额，并对未送达的 `pc_to_phone` 消息单设严格 `200` 条硬上限**，超出部分直接丢弃且不挤占已送达历史）：

| HTTP 状态码 | 响应 JSON 示例 | 触发条件与服务端副作用 |
| --- | --- | --- |
| `201 Created` | `{"messageId":"...","requestId":"...","kind":"link","duplicate":false,"receivedAtUtc":"2026-12-13T10:56:00Z"}` | 首次接收该 `(deviceId, requestId)`：原子落盘至收件箱，触发桌面应用内通知与系统 Toast 通知 |
| `200 OK` | `{"messageId":"...","requestId":"...","kind":"link","duplicate":true,"receivedAtUtc":"2026-12-13T10:56:00Z"}` | 相同 `deviceId` 与 `requestId` 且正文完全一致的重试请求：**不重复入库、不重复弹出通知**，原样返回首次分配的 `messageId` |
| `400 Bad Request` | `{"code":"invalid_json \| invalid_request_id \| empty_message \| invalid_kind"}` | JSON 语法错误、`requestId` 不合法、正文为空或空白、`kind` 非法 |
| `401 Unauthorized` | `{"code":"unauthorized"}` | 未携带有效 `sessionToken` 或设备已被撤销 |
| `409 Conflict` | `{"code":"request_id_conflict"}` | 同一 `deviceId` 复用已有 `requestId`，但提交了不同的 `content` 正文 |
| `413 Payload Too Large` | `{"code":"message_too_large"}` | `content` 的 UTF-8 编码长度超过 `65536` 字节，或总请求体超过 `262144` 字节 |

### 2.3 客户端有界离线待发队列

- 当手机发送消息遇到瞬态故障（电脑未启动、Wi-Fi 切换、连接超时或服务端 `5xx`）时，客户端不得丢弃草稿，而是将条目连同**原始生成的 `requestId`** 写入应用首选项持久化队列（`pending-outbound-v1`，硬上限 **50 条**，超出时淘汰最旧待发项）。
- 若遇到确定性拒绝（`400`、`401`、`403`、`409`、`413`），客户端直接向用户展示明确错误原因，**不入离线重试队列**。
- 当控制通道 `/v1/control` 认证上线（`hello` 验签通过）或用户点击「立即重发」时，客户端按设备防重入地顺序冲刷该设备待发队列，携带原 `requestId` 重新请求 `POST /v1/messages`；每条消息确认送达（`200`/`201`）或遭确定性拒绝（`400`/`409`/`413`）后，客户端在模块级异步互斥锁内**按 `requestId` 从最新队列精确原子剔除单条记录**（绝不用冲刷前的旧快照覆盖期间新入队的消息），且被动失配或远端撤销通知绝不自动清空用户待发队列。

---

## 3. 消息历史查询：`GET /v1/messages`

- **方法与路径**：`GET /v1/messages?direction=<optional>&limit=<1..200>`
- **认证头**：`Authorization: Bearer <sessionToken>`
- **多设备隐私隔离**：服务端**强制仅返回属于当前认证令牌 `deviceId` 的消息记录**（一台已配对手机绝不能读取另一台已配对手机与电脑之间的消息）。
- **查询参数**：
  - `direction`（可选）：`"phone_to_pc"` 或 `"pc_to_phone"`；省略时返回该设备双向消息；
  - `limit`（可选）：返回条数上限，默认 `50`，有效范围 `1..200`（非整数返回 `400 {"code":"invalid_limit"}`）。
- **成功响应（`200 OK`）**：按创建时间倒序返回 `messages` 数组。

---

## 4. 电脑 → 手机投递与离线补拉

由于 HarmonyOS NEXT 应用退至后台且无活跃长时任务时控制连接处于主动挂起状态，电脑向某台已配对手机 `targetDeviceId` 发送文本/链接采用“**持久化入库 + 每设备事件日志追加 + 在线实时单播 / 离线按序补拉**”双通道机制：

1. **服务端写入与单播**：
   - Windows 端创建 `direction = "pc_to_phone"`、`deliveredToPeer = false` 的持久化消息记录，并向 `targetDeviceId` 专属的有界事件队列追加一条 `type = "message.new"` 事件（详见 [discovery-and-control.md 第 3.4 节](discovery-and-control.md#34-每设备单调序号事件队列服务端纪元与字节预算分页补拉get-v1events)）：

```json
{
  "v": 1,
  "seq": 7,
  "id": "b6d1e83f0a424c9b92f13c08a5d74e12",
  "ts": 1765623400123,
  "type": "message.new",
  "payload": {
    "messageId": "4e9a1c72b08d4f3aa15d6c8e90f21b34",
    "kind": "text",
    "title": "桌面备注",
    "content": "会议室改至 B402",
    "createdAtMs": 1765623400123,
    "senderName": "HONOR-MAGICBOOK"
  }
}
```

   - 若该手机当前 `/v1/control` 在线，服务端立即单播上述 JSON 帧；若手机处于后台挂起或离线状态，事件保留在该设备的 `EventLogStore` 中（若 Windows 宿主在送达前重启，新实例启动时会自动扫描 `messages.json` 中 `deliveredToPeer == false` 的记录重新挂载 `message.new` 事件），等待手机回到前台重连时通过 `GET /v1/events?after=<lastSeq>` 按 `serverEpoch` 与 `hasMore` 字节预算分页补拉。
2. **手机端按设备串行消费与送达确认（`message.ack`）**：
   - 手机端按 `deviceId` 建立单条异步串行处理链统一调度实时控制帧与 `GET /v1/events` 补拉页，严格遵循“**先完成消息持久化落盘 → 再写入 `seen-eids` 去重表与推进 `last-seq` 游标 → 最后回发 `message.ack`**”的原子顺序，杜绝落盘前崩溃漏消息或并发交错竞态。
   - 手机成功落盘该消息后，通过 `/v1/control` 回传确认帧：

```json
{ "type": "message.ack", "messageId": "4e9a1c72b08d4f3aa15d6c8e90f21b34", "seq": 7 }
```

   - 服务端收到 `message.ack` 后校验 `deviceId` 归属并将对应记录标记为 `DeliveredToPeer = true`，桌面端收件箱状态由「离线待送达」切换为「已送达」。

---

本文档采用 [CC BY-SA 4.0](../LICENSE-docs) 许可协议授权。
