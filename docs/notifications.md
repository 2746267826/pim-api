# 通知与推送 / Notifications and Web Push

## 范围

API 提供账号级站内通知、设备级推送偏好与订阅、SSE 实时事件流和持久化投递队列。当前接入 Web Push、FCM HTTP v1 与 Windows WNS raw provider。provider HTTP 2xx 只记录为 `ProviderAccepted`，不能证明 Android 或 Windows 客户端、操作系统实际显示。

- `calendar.task.completed`：任务状态变为 `COMPLETED` 时可写入账号收件箱，但当前 Q06 范围没有确认该事件的系统推送，因此不进行设备 fanout。
- `calendar.reminder.due`：提醒到达 `scheduled_at`，且未因偏好被关闭。
- `note.transcription.attention`：笔记语音转写失败或需要人工处理。
- `note.derived.completed`：笔记完整记录与独立分析任务成功结束。
- `note.derived.attention`：笔记整理结果不完整或需要人工复核。
- `upload.attention_digest`：笔记材料上传版本被显式标记为失败。
- `notification.test`：设置页“发送测试通知”。

`note.transcription.completed` 仅作为既有兼容标识保留，当前不进入 `NotificationEventTypes.All`，也不会由扫描器产生独立事件。总结已可读而 ASR 稍后完成时，服务端更新同一条 `note.derived.completed` 事件并标记为静默更新。

Android FCM 与 Windows WNS provider 由本仓库提供。Android、Windows 客户端如何消费 payload、显示系统通知以及回报设备实际显示仍由各自客户端仓库实现和验证。本 PR 没有修改两个客户端仓库。

### Q06 已确认分类键

客户端筛选和展示使用以下稳定的 `categoryKey`，不要依赖内部 `eventType` 拼写：

| `categoryKey` | 来源 `eventType` | 当前切片状态 |
| --- | --- | --- |
| `notes.summary_ready` | `note.derived.completed` | 已接入扫描器与投递 |
| `notes.transcription_attention` | `note.transcription.attention` | 已接入扫描器与投递 |
| `notes.organizing_review` | `note.derived.attention` | 已接入扫描器与投递 |
| `uploads.attention_digest` | `upload.attention_digest` | 笔记材料上传失败入口已接入 |
| `calendar.reminder_due` | `calendar.reminder.due` | 已接入提醒到期扫描与投递 |

Web Push payload 的 `data.categoryKey` 携带稳定键；FCM data payload 和 WNS raw JSON 也携带对应字段。站内通知记录保存内部 `type`，客户端按同一映射得到分类键。QA、Android 与 Windows 对接以本表和仓库内 `NotificationCategoryKeys` / Web `categories.ts` 为准。

API 契约也保留 `calendar.task_completed` 与 `ai.usage.limit_reminder` 类别键。`calendar.task.completed` 可写入账号收件箱，但不属于已确认的 Q06 系统推送范围。`ai.usage.limit_reminder` 是其他功能的预留通知类别。

provider message ID、90 天保留、设备 DND、退避重试、失效订阅撤销和点击/忽略状态已由当前 API 实现。系统实际显示回执和 Android/Windows 客户端生命周期仍未闭合。

### WNS raw payload 与 Windows 消费端

WNS 使用 `X-WNS-Type: wns/raw` 发送 UTF-8 JSON raw payload，并使用 `application/octet-stream` 内容类型。payload 提供稳定 `notificationId`、`eventType`、`categoryKey`、`deviceId`、`silentUpdate`、详情地址，以及通知状态和账号已读 API 路径。服务端不发送 `X-WNS-SuppressPopup` 或 `X-WNS-Tag`。

Windows 消费端需要使用当前认证会话调用 `notificationStatePath`，并在请求中携带 payload 的 `deviceId` 作为 `X-Pim-Device-Id` 请求头，以检查账号已读、失效、问题解决和本设备抑制状态；省略该请求头时，API 无法返回本设备的 `isDeviceSuppressed`。`silentUpdate` 为 true 时，客户端以 `notificationId` 派生稳定的 toast tag/group，并调用本机 `ToastNotifier.Update(NotificationData, tag, group)` 更新现有 toast。已有 toast 不存在时，客户端需按其状态策略创建通知，并在需要静默时设置 `ToastNotification.SuppressPopup` 属性。WNS `X-WNS-Tag` 用于 tile notification queue replacement，不能作为 toast 原位更新或显示回执。WNS raw 不创建用户界面，也不保证每条 push 都到达设备。WNS HTTP 2xx 和 `X-WNS-NotificationId` 仅代表 provider 受理及 provider 消息身份。客户端成功完成本机通知操作后，可按 payload 中的 `markReadPath` 报告账号级已读。当前服务端没有 Windows 本地显示回执接口，Windows 端显示与消费尚未验证。微软文档说明了 WNS 请求头、raw payload 边界与 toast 更新 API。[WNS request and response headers](https://learn.microsoft.com/en-us/windows/apps/develop/notifications/push-notifications/push-request-response-headers) [Raw notification overview](https://learn.microsoft.com/en-us/windows/apps/develop/notifications/push-notifications/raw-notification-overview) [ToastNotifier.Update](https://learn.microsoft.com/en-us/uwp/api/windows.ui.notifications.toastnotifier.update)

## 安全降级

未配置 `Notifications:WebPush:PublicKey` / `PrivateKey` 时：

- 站内通知照常持久化，SSE 与列表接口可用。
- 推送投递记录进入 `Skipped`，错误码为 `provider_not_configured`，不会无限重试。
- Web 设置页显示“推送通道安全降级”，并禁用启用按钮。

## 配置 Web Push

生成 VAPID 密钥对（P-256，公钥 65 字节未压缩点，私钥 32 字节，base64url 无填充），然后通过环境变量配置：

```bash
Notifications__WebPush__PublicKey=<public-key>
Notifications__WebPush__PrivateKey=<private-key>
Notifications__WebPush__Subject=mailto:ops@example.com
```

可选调整：

- `Notifications__WebPush__AllowedEndpointHosts__0=...` 追加允许的推送服务主机；默认只允许 FCM、Mozilla、Windows、Apple 的推送域名。
- `Notifications__Dispatcher__MaxAttempts` / `BaseDelaySeconds` / `MaxDelaySeconds` 控制指数退避与死信阈值。
- `Notifications__Dispatcher__Enabled=false` 可关闭后台分发（站内通知仍会写入）。

浏览器侧需要 HTTPS（localhost 例外）、通知权限和 Service Worker 支持。设备级推送偏好通过 `X-Pim-Device-Id` 请求头传递（Web 设置页自动保存并使用同一设备标识）；未带该请求头时读写账号级兜底偏好。站内通知开关为账号级，共享通知中心。设备级类别只过滤该设备的浏览器推送，不会删除服务器事件或站内通知。

订阅端点和密钥在服务端使用 Data Protection 加密存储；接口只返回 endpoint 主机名，不返回 endpoint、`p256dh`、`auth` 或 provider secret。

### 订阅所有权

同一 `channel + endpoint_hash` 一旦绑定即只归属该账号（无论订阅状态为 `Active` 还是 `Revoked`）。若该浏览器推送地址已绑定其他账号，`POST /api/v1/notifications/subscriptions` 返回 HTTP `409` / 业务码 `40906`，不会转移订阅、改写原账号的 `user_id`、密钥、`created_at` 或 `version`，也不会抑制原账号仍处于 `Pending` / `Retrying` / `Processing` 的投递。当前版本不提供跨账号换绑或释放路径：原账号撤销订阅只会把订阅标记为 `Revoked` 并抑制未发送投递，不会清空 `endpoint_hash`，其他账号仍不能绑定同一推送地址；只有原账号可以再次提交同一 endpoint 重新启用订阅。冲突响应只包含通用错误码和安全文案，不回显 endpoint、订阅密钥或原账号信息。

## 队列状态

- 事件先写入 `notification_events`（站内通知与 outbox 同一行），再由后台 fanout 为每个活跃订阅写入 `notification_deliveries`。
- `calendar.task.completed` 只保留其账号收件箱事件，不创建系统推送 delivery。旧版本已排队的该类型 delivery 会由迁移标记为 `Suppressed`，worker 发送入口也会再次检查事件类型。
- 事件创建时快照当时符合偏好的订阅；之后才重新打开的设备、或关闭期间产生的事件不会补推。关闭类别期间的事件仍以抑制状态落库，用于幂等与去重。
- `notification_deliveries` 唯一键 `(event_id, subscription_id)` 保证重复 fanout 不重复推送。
- 可重试失败按指数退避进入 `Retrying`；达到上限进入 `DeadLetter`，设置页可见最近安全错误并允许手动重试。
- provider HTTP 2xx 写入 `ProviderAccepted`、`ProviderAcceptedAt` 和 provider message ID，不写 `DeliveredAt`、设备显示时间或 `Delivered` 状态。`Delivered` 仅供未来有客户端实际显示回执时表示客户端确认。迁移会把旧的伪 `Delivered` 状态改为 `ProviderAccepted` 并清空对应伪设备送达时间。
- 投递领取租约按“批次大小 × 单次 provider 超时 + 每次固定开销 + 安全余量”推导，
  并要求 `locked_by` owner 与到期时间同时匹配才发送。这样默认 20 条串行、每条最多
  15 秒（300 秒）的批次不会在 120 秒租约后过期，旧 worker 即使晚到也不会二次发送。
  可通过 `Notifications__Dispatcher__ProviderTimeoutSeconds`（默认 15）、
  `DeliveryBatchSize` 与 `LeaseSafetyMarginSeconds`（默认 60）调整；显式调小租约不会
  低于该推导值。
- 手动重试只接受 `DeadLetter` / `Skipped`。PostgreSQL 路径在同一事务内先锁定用户
  拥有的 `Active` subscription，再执行带 `status IN ('DeadLetter', 'Skipped')` 条件的
  `UPDATE`；worker 抢先 claim 后条件更新影响 0 行，接口返回实际状态，绝不会把
  `Processing` / `Delivered` 写回 `Pending`。
- 订阅撤销会把未发送投递置为 `Suppressed`。
- 400/401/403/413 等永久失败进入 `DeadLetter`，404/410 会撤销订阅。
- subscription 与 delivery 的锁顺序统一为 subscription → delivery。换绑（upsert）
  会在抑制 duplicate subscription 的 delivery 前，按 id 升序锁定所有受影响
  subscription；worker 和撤销路径遵循同一顺序，避免 PostgreSQL 死锁。
- provider 调用目前仍位于持有 subscription/delivery 行锁的投递事务内。
  `Notifications__Dispatcher__ProviderTimeoutSeconds`（默认 15 秒）只限制单个 provider
  调用，超时按 `push_transport_timeout` 重试，避免无限阻塞撤销；把 provider 发送完全移出
  事务仍属未完成的后续工作，不能宣称该复审项已解决。

## 历史数据与扫描边界

- 迁移会把部署时已到期的既有提醒标记为已处理，避免首次上线补发全部历史提醒。
- 转写/整理完成事件由文件任务扫描器发现；扫描水位持久化在笔记存储根的 `notification-note-scan-watermark.txt`，首次上线只回看最近 2 分钟，之后按水位增量扫描，补扫上限 7 天，避免历史任务洪泛。服务停机超过补扫上限期间完成的笔记任务不会补发。
- 扫描器对每个笔记任务按 revision 生成稳定去重键；`Succeeded` 产生完成事件，
  `NeedsAttention` 产生 attention 事件，水位内任务不重放。入队失败时不推进水位。
  读取任务文件出现 IO / JSON / 域错误时同样不推进水位，坏文件修复前会持续重扫
  （稳定去重键保证已入队事件不重复）。当前回归只覆盖单个进程内的失败不推进水位和
  两个扫描器共享同一文件水位；真实多实例调度、跨实例水位一致性和进程崩溃恢复仍为
  NOT-VERIFIED，需要独立工单验证。

## 实时通道与登出

- 已登录的 `AppShell` 自动建立 SSE，不依赖进入通知设置页。路由切换时连接继续保持，API base、账号或浏览器认证会话改变时取消旧连接并建立新连接。断线会按 SSE retry 间隔重连并从最后已处理的 cursor 恢复，终结的 401 停止当前会话连接。
- 每个 SSE 通知事件会刷新活跃的收件箱/投递查询并显示页面内提示。服务端每 10 秒发送 `notification-sync`，页面据此刷新收件箱并核对 Service Worker 中仍打开的通知，已读、失效、已解决或设备抑制的通知会关闭。
- Service Worker 的 `showNotification` 成功后会向打开的应用页面发送显示消息，应用调用账号级 `POST /api/v1/notifications/{id}/read`。重新打开应用时，仍存在于浏览器通知中心的通知也会先核对状态并补报已读。当前 Service Worker 不能在没有打开应用页面时读取浏览器 Bearer token，因此该离线显示后的账号已读要等应用重新打开才补报。
- Web 的 `showNotification` 成功回执和账号级已读只更新账号已读与在线撤下状态，不会把服务端投递记录从 `ProviderAccepted` 写为 `Delivered`。`Delivered` 仍等待客户端设备显示回执接口。
- `notification-sync` 的在线撤下周期约为 10 秒。离线设备恢复连接后，在首次同步中核对并关闭已读或失效的本机通知。
- 浏览器登出会在清理本地令牌前启动服务端撤销请求，再解绑 service worker；撤销失败时
  仅将 `{ deviceId, userId }` 放入 `pim.pendingPushRevocations`，下次对应账号登录后重试。
  队列不保存 endpoint、推送密钥或令牌。host 通道的桌面宿主登出由宿主协议负责，不在
  此浏览器队列的已验证范围内。

## 接口

- `GET /api/v1/notifications/capabilities`
- `GET|PUT /api/v1/notifications/preferences`
- `GET|POST /api/v1/notifications/subscriptions`
- `DELETE /api/v1/notifications/subscriptions/{id}`
- `GET /api/v1/notifications`
- `GET /api/v1/notifications/{id}`
- `POST /api/v1/notifications/{id}/read`
- `POST /api/v1/notifications/read-all`
- `GET /api/v1/notifications/deliveries`
- `POST /api/v1/notifications/deliveries/{id}/retry`
- `GET /api/v1/notifications/stream`（SSE，支持 `Last-Event-ID` / `after`）
- `POST /api/v1/notifications/test`

所有接口要求登录，并按 `user_id` 隔离；设备撤销、通知已读和投递重试都不能跨用户操作。
