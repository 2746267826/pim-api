# Q08 任务与日程搜索独立核验报告

- 工单：`WO-Q08-SEARCH-E2E`
- 核验时间：2026-12-02 00:30–01:30 CST；动态状态快照截至 2026-12-02 01:25 CST
- 基线：`222ae27bead4f1758ecd5a32564a0ac1c272906a`（`origin/master`）
- 分支：`codex-linux/q08-task-calendar-search`
- 结论：任务/日程字段命中、`fieldLocations`、领域失败隔离和 Web 领域重试已在隔离真实服务与真实浏览器闭合；任务详情清单定位、重复主记录的具体发生项定位、Web 断网缓存、`search/status`、`search/reindex`、索引持久化与 `SearchResult.failure` 落点仍有实际缺口。四端同窗口切换和新契约正式发布没有完成，当前只能登记依赖，不能宣称 Q08 整体 PASS。

## 1. 材料与确认段

| 材料 | 路径 | SHA-256 |
|---|---|---|
| 确认包 ZIP | `/home/coder/ORCAproject/PIM功能确认-最终交付-20261122.zip` | `b488a01e6f317a2735f387a918787204791fb32a38ad9ce064a07166f4b8a864` |
| `Q08-全局搜索.md` | `/tmp/q08-material/PIM功能确认-最终交付-20261122/01-讨论记录/Q08-全局搜索.md` | `ab12bb424616d901dfdc7d93d402c08790254b185e521450b8a2e30dfbf082e6` |

已逐段核对以下确认段：

| 行 | 确认内容 | 本次核验对应项 |
|---|---|---|
| 95 | 单个 provider 失败时保留其他领域；失败领域原位显示原因和单独重试入口，重试只更新该领域 | API 领域失败隔离、Web 失败分组和 `重试该领域` |
| 125 | 断网只查设备已有缓存；某领域无缓存时原位显示“没有可用缓存”；联网恢复后自动改查服务器 | Web 断网同词/换词/重载/恢复 |
| 152 | 任务字段含标题、描述、清单、任务本、截止、安排；日程含标题、描述、地点、参与人、会议链接、重复实例；命中进入详情对应字段或具体发生项 | 清单/任务本/地点/参与人、任务详情、日程详情、发生项身份 |
| 194 | 权限撤销、缓存身份隔离、索引刷新失败保留最后成功索引，首次失败显示无可用索引 | 权限和缓存身份未联验；索引持久行为按实际 404/实时直查记录 |
| 234 | 统一分页、稳定排序键、`SearchResult` 扩展字段、`GET /search/status`、`POST /search/reindex`、`search-index` 组件 | 契约字段、分页参数、状态/重建接口 |
| 271 | 服务端、Web、Android、Windows 同一发布窗口切换；旧 `/api/v1/search?q&type&limit` 直接移除，无兼容期 | 现行兼容实况、最终发布证据、四端依赖 |

## 2. 隔离环境与证据等级

- PostgreSQL 16 容器：`pim-a04-q08-pg`，仅监听 `127.0.0.1:55433`。
- 隔离数据库：`pim_q08_verify_20261201`，用户 `pim`；从未连接生产库 `pim_prod`。
- Test API：`http://127.0.0.1:5999`，`ASPNETCORE_ENVIRONMENT=Test`，`DisableHangfire=true`，`Auth__AllowPublicRegistration=true`。
- API 进程使用隔离存储：`/tmp/q08-verify/notes`、`/tmp/q08-verify/managed`、`/tmp/q08-verify/jwt.pem`。
- Web 由 `api-v26.11.1482` 内嵌产物提供；`/web-version.json` 为 `{"version":"1.0.0","gitSha":"222ae27","builtAt":"2026-11-29T13:13:11Z"}`。
- 隔离账号 `userId=d0bd19a5-a266-487b-8095-6a6ff1412cf3`；本轮账号密码只写入 `/tmp/q08-verify/run-username` 和 `/tmp/q08-verify/run-password`（权限 600），未写入仓库或本报告。

证据等级：

| 等级 | 定义 |
|---|---|
| E1 | 真实隔离 API + 真实 headless Chrome 的页面级证据 |
| E2 | 真实隔离 API 的 HTTP 响应证据 |
| E3 | 构建产物、契约、CI run/job/artifact 证据 |
| E4 | 仓库静态源码或 OpenAPI 结构证据 |

## 3. 可复现命令

```bash
# 语法检查
python3 -m py_compile scripts/qa/q08-task-calendar-search-probe.py

# API 取证（每次用新隔离账号；密码不落盘、不打印）
export Q08_USERNAME="q08-probe-$(date +%s)"
export Q08_PASSWORD="Q08$(openssl rand -hex 8)Aa!9"
python3 scripts/qa/q08-task-calendar-search-probe.py
printf '%s' "$Q08_USERNAME" > /tmp/q08-verify/run-username
printf '%s' "$Q08_PASSWORD" > /tmp/q08-verify/run-password
chmod 600 /tmp/q08-verify/run-username /tmp/q08-verify/run-password

# Web 取证（先跑 API 探针生成 /tmp/q08-verify/q08-evidence.json）
cd web/client-web
Q08_USERNAME_FILE=/tmp/q08-verify/run-username \
Q08_PASSWORD_FILE=/tmp/q08-verify/run-password \
PIM_PLAYWRIGHT_CHROMIUM=/home/coder/.t3/tools/chrome-headless-shell/linux64/158.0.8127.88/chrome-headless-shell \
node scripts/qa-q08-task-calendar-search.mjs
npx oxlint scripts/qa-q08-task-calendar-search.mjs

# 契约一致性
bash web/scripts/ci/check-contract.sh
cd web/client-web && npx tsc --noEmit -p tsconfig.app.json
```

本轮没有运行 `dotnet test Pim.sln`；遵守本机共享主机限制，只使用隔离 API 探针和既有 CI 证据。

## 4. API 取证

探针结果：`45 passed, 0 failed`。其中“当前未实现”“当前缺口”等检查是对实际状态的断言，不能当作 Q08 要求通过。

| 证据文件 | SHA-256 |
|---|---|
| `/tmp/q08-verify/q08-evidence.json` | `9955015f1af7ed7e76b65fb954bd747bc7e0d4f31e93bdd19fa8c39c3fd2f49b` |
| `/tmp/q08-verify/probe-final.log` | `2dd47b2a1461beacda49ce3e53fbf504617b7b436d992ce7b2128229e9b519b9` |

### 4.1 种入对象

| 对象 | ID |
|---|---|
| 任务本 | `494c682b-9053-443b-85ee-65557af14fee` |
| 任务 | `4a7da29e-9d66-430d-a98f-0a3b40aa8702` |
| 清单项 | `50a699ea-d598-4438-83de-953c4d7ea40b`、`302d5ec5-1b54-4dcd-8f2e-24a4915b74cd` |
| 重复日程主记录 | `82bdff04-6ed7-42f1-891c-4b7a249f9690` |
| 重复日程例外发生项 | `ba3a80cc-21ec-401c-a74f-2c15cd2e85b6` |
| 笔记 | `de127e54-cb9b-48aa-9af0-a2fac30a0038` |
| 笔记版本 | `0b4ac196-812f-43e7-aed4-ce48ee9ff709` |

### 4.2 字段命中与定位

| 查询词 | 实际只出现位置 | `matchedFields` | `fieldLocations` | 结论 |
|---|---|---|---|---|
| `Q08B` | 任务清单第 2 项 | `["清单"]` | `[{"field":"checklist","label":"清单","index":2}]` | PASS |
| `研究任务本` | 任务本名称 | `["任务本"]` | `[{"field":"taskBook","label":"任务本","index":null}]` | PASS |
| `东楼` | 主日程地点 | `["地点"]` | `[{"field":"location","label":"地点","index":null}]` | PASS |
| `张老师` | 主日程参与人显示名 | `["参与人"]` | `[{"field":"participants","label":"参与人","index":null}]` | PASS |

任务详情 `GET /api/v1/calendar/tasks/{id}` 返回字段为：

`calendarId, description, dtStart, due, estimatedDuration, id, isInbox, minimumSegment, percentComplete, plannedEnd, priority, sortOrder, status, subTasks, taskBookId, title, uid`

没有 `checklistItems`。独立接口 `GET /api/v1/calendar/tasks/{id}/checklist` 仍返回 `准备材料` 和 `核对清单专用词Q08B`。Web 任务详情因此显示 `清单 —`。

### 4.3 重复日程发生项

| 搜索结果 | `eventId` | `recurrenceId` | `seriesMasterId` | 结论 |
|---|---|---|---|---|
| 重复主记录 | `82bdff04-6ed7-42f1-891c-4b7a249f9690` | `null` | `82bdff04-6ed7-42f1-891c-4b7a249f9690` | FAIL：无法定位具体发生项 |
| 例外发生项 | `ba3a80cc-21ec-401c-a74f-2c15cd2e85b6` | `2026-12-15T10:00:00Z` | `82bdff04-6ed7-42f1-891c-4b7a249f9690` | PASS |

展开列表中的普通发生项为 `id=74ea914e-e9de-88bc-4ee9-bbb77203ca7e`、`originalEventId=82bdff04-6ed7-42f1-891c-4b7a249f9690`、`seriesMasterId=82bdff04-6ed7-42f1-891c-4b7a249f9690`、`recurrenceId=2026-12-01T10:00:00+00:00`。主记录搜索结果没有返回这个派生 ID 或对应 `recurrenceId`。Web 打开 `event=82bdff04-...` 后显示 `重复系列`，不是具体发生项。

### 4.4 Provider 失败隔离和领域重试

临时破坏隔离笔记版本 `request.json` 后：

- 聚合请求 HTTP 200。
- 笔记分组 `failure.code=50001`、`retryable=true`、`correlationId=96ad4c84bb9841f1b61ae108e178f9d7`，与响应头 `X-Correlation-Id` 一致。
- 任务分组 `totalCount=1`，日程分组 `totalCount=2`，两者 `failure=null`。
- 单领域 `scope=task` 和 `scope=event` 查询仍成功。
- 恢复文件后，笔记分组恢复且其他领域保留。

与 Q08 第 95 行确认段一致，PASS。

### 4.5 索引、状态与重建接口

| 请求 | 实际结果 | 结论 |
|---|---|---|
| `GET /api/v1/search/status` | 404 `接口不存在: /api/v1/search/status` | FAIL：接口不存在 |
| `POST /api/v1/search/reindex` | 404 `接口不存在: /api/v1/search/reindex` | FAIL：接口不存在 |
| `GET /api/v1/status` | 组件只有 `api`、`database`、`windows-daemon`、`background-jobs` | FAIL：无 `search-index` |
| `GET /api/v1/status/summary` | 同样无 `search-index` | FAIL |

搜索为实时数据库直查，不是持久索引：

- 更新前清单词 `Q08A` 命中 1 条。
- 把清单项改为 `Q08B` 后，`Q08A` 立即为 0，`Q08B` 立即为 1。
- 没有旧索引、增量刷新或全量重建可观察；因此 Q08 第 194 行“刷新失败保留最后成功索引”在当前实现中无法成立。

### 4.6 旧 `/search` 兼容实况

| 请求 | 实际结果 |
|---|---|
| `GET /api/v1/search?q=Q08&type=task&limit=1` | 200，`page=1`、`pageSize=1`、`totalCount=1` |
| `GET /api/v1/search?q=Q08&type=calendar&limit=20` | 200，返回 task + event，不返回 note |
| `GET /api/v1/search?q=Q08&type=file&limit=20` | 200，空结果 |
| `GET /api/v1/search?q=Q08&scope=all&match=all&sort=relevance&page=1&pageSize=20` | 200，回显参数，`totalCount=4` |

当前保留旧参数符合“现阶段禁止在单仓提前删除旧入口”的约束；但不符合 Q08 第 271 行最终发布“旧参数直接移除、无兼容期”的目标。最终移除必须等四端同一窗口发布，不能在本仓单独提前删除。

## 5. Web E2E 取证

最终脚本结果：33 步，28 PASS，5 GAP，0 unexpected。Web 请求只发送 `q/scope/match/sort/page/pageSize`，没有 `type/limit`。

| 证据 | SHA-256 |
|---|---|
| `/tmp/q08-verify/q08-web-evidence.json` | `2774b93d11bb125c4504349191fdc7afdc964b2a177049b0a6f6f39343c76a7d` |
| `/tmp/q08-verify/q08-web-final.log` | `73291058d47208c91e223cdae148986194df2dcb388f5d2f0f00feaf20ec2ba7` |

### 5.1 已通过页面行为

- 登录后进入 `/today`。
- 清单词在结果卡片显示 `命中：清单 · 第 2 块`，命中摘要含检索词。
- 任务本词显示 `命中：任务本`。
- 日程地点词显示 `命中：地点` 和 `东楼 101`；进入详情后显示 `地点 东楼 101`、`参会人 张老师`、`重复系列`。
- 参与人词显示 `命中：参与人`。
- 例外地点词显示 `命中：地点` 和 `西楼 308`；进入详情后显示 `例外`、`地点 西楼 308`、`参会人 李四`。
- 领域失败时显示 `该领域搜索暂时不可用，请稍后重试`、`错误码 50001`、`关联编号` 和 `重试该领域`，任务/日程结果保留。
- Web 关联编号 `81396738b67e4ef98e7c8634044b8b3b` 与服务端 `X-Correlation-Id` 一致。
- 恢复后点击 `重试该领域`，笔记结果恢复，任务/日程保留，失败提示消失。

### 5.2 缺口

| 缺口 | 实际页面行为 |
|---|---|
| 任务详情不显示清单 | 卡片显示 `命中：清单 · 第 2 块`，进入 `/tasks?task=4a7da29e...` 后显示 `清单 —`；任务详情 API 无 `checklistItems` |
| 主记录不能定位具体发生项 | 打开 `/calendar?event=82bdff04-...`，URL 没有 `recurrenceId`/`occurrenceId`，页面显示 `重复系列` |
| 断网换词无缓存提示 | 断网后换词页面无结果，也没有“没有可用缓存”提示 |
| 断网换词无网络/失败提示 | 页面无失败提示，仅保留应用外壳 |
| 断网重载无离线外壳 | `page.reload` 返回 `net::ERR_INTERNET_DISCONNECTED` |

断网同词仍显示内存结果 PASS；联网恢复后重新查服务器 PASS。

### 5.3 截图

目录：`/tmp/q08-verify/web-q08/`

| 截图 | SHA-256 |
|---|---|
| `01-login-today.png` | `cb9c3b8047859412e8abcaed51ad9ecefb4bd820c8849af4992e593d500d1836` |
| `02-task-checklist-search.png` | `f1d5045bdb6dd85c95afe6312a5cd6d8607e4b16ce65e01dfa364e7d49b7d53f` |
| `03-task-detail.png` | `a836746250d8f719d72ba15e5185c66552c6491852633f469d73b76bafc86ab3` |
| `04-taskbook-search.png` | `7f5c61319480b8a3c6a13f76b8ab650afd19576c991f7ff32fa94bf41ad4307a` |
| `05-event-detail.png` | `c9dd63fe4a3b6b0029542b5f39aed12df04c3957b6715a6ff1eee300ad5bcbb9` |
| `06-attendee-search.png` | `c983995060c53edc4bc208c6ec585b9aa9d9445f8ad2a191b1a27a9937cf07bf` |
| `07-exception-detail.png` | `fa3c4a47c48ede8d7328b6aa94afbb2932424c1be406ba3f9910d11e0c982edd` |
| `08-domain-failure.png` | `ce7eaae8a3814eea2e870525306fdaf831a2cda640af47fee6ddf0e1e205d89f` |
| `09-domain-retry-recovered.png` | `22cf5caf81e605bbdf1f2f99a4100963b7e512ef3496264565cfa715588130c9` |
| `10-online-before-offline.png` | `836c023771ef696c6105d3aa388f9f5e10cee35aeba7ebac3d7be08aef7db0a0` |
| `11-offline-same-query.png` | `55c91f1311a1628b80bcc46fea0c45919ccf11930287e6a5168099da5cb107b3` |
| `12-offline-new-query.png` | `14786339be47576054eee887facedae56e07b7db2edeea3b997ebb1192058b85` |
| `13-online-recovered.png` | `836c023771ef696c6105d3aa388f9f5e10cee35aeba7ebac3d7be08aef7db0a0` |

## 6. 缺口登记

| ID | 状态 | 证据等级 | 说明 |
|---|---|---|---|
| `task-detail-checklist-not-rendered` | FAIL | E1/E2 | 搜索结果 `fieldLocations` 正确，但任务详情模型没有 `checklistItems`，页面显示 `清单 —`；违反第 152 行“进入任务详情对应位置” |
| `series-master-occurrence-identity` | FAIL | E1/E2 | 主记录 `recurrenceId=null`，没有派生发生项 ID；Web 无法打开具体发生项；违反第 152/240 行 |
| `offline-task-event-cache-missing` | FAIL | E1 | Web 只有 React Query 内存结果；断网换词无缓存提示、无失败提示，重载无离线外壳；违反第 125 行 |
| `search-status-reindex-missing` | FAIL | E2 | `GET /search/status`、`POST /search/reindex` 均 404；违反第 234/245 行 |
| `search-index-component-missing` | FAIL | E2 | `/api/v1/status` 无 `search-index` 组件；违反第 246 行 |
| `no-persistent-index` | FAIL | E2 | 实时 DB 直查，清单更新后旧词立即消失；没有“保留最后成功索引”的持久行为；违反第 194 行 |
| `search-result-failure-placement` | FAIL | E3/E4 | OpenAPI 中 `failure` 只在 `SearchGroup`，`SearchResult` 无该字段；第 240 行要求 `SearchResult.failure`。是否接受组级落点需产品/契约评审，当前不能判定为满足 |
| `legacy-parameter-compatibility` | PASS（当前窗口） | E2 | 旧 `type/limit` 仍可用，符合“现阶段禁止单仓提前删除”；最终移除仍 BLOCKED |
| `android-task-event-search-missing` | FAIL | E4/E3 | Android #118 当前 head `e34d920...` 只有笔记搜索，`NoteSearchRepository` 固定 `scope="note"`；无任务/日程统一搜索入口 |
| `windows-task-event-search-missing` | FAIL | E4/E3 | Windows #70 当前 head `a417e4c...` 只有笔记搜索，`CloudNoteMaterialService` 固定 `"note"`；无任务/日程统一搜索入口 |
| `mcp-legacy-search-callers` | FAIL | E4 | `scripts/mcp/pim_mcp_server.py`、`McpToolTable.cs`、`McpToolExecutor.cs` 仍使用 `/api/v1/search` 和 `q/type/limit`；旧入口移除前必须切换 |
| `stable-pagination-snapshot` | NOT-VERIFIED | E2 | 只验证了 `scope/match/sort/page/pageSize` 参数回显和单页结果；未验证统一排序、跨页快照、内容版本和稳定键合并 |
| `permission-revocation-and-cache-identity` | NOT-VERIFIED | — | 未执行权限撤销、对象删除、账号/服务器切换的设备级证据 |
| `task-due-schedule-description-fields` | NOT-VERIFIED | — | 标题通过 `Q08` 查询命中；描述、截止、安排摘要没有独立只出现词项取证 |
| `event-description-meeting-link-fields` | NOT-VERIFIED | — | 地点、参与人、例外发生项已取证；描述和会议链接标题未取证 |
| `final-four-end-release` | BLOCKED | — | 没有 Q08 最终契约 tag/release；Android/Windows 仍是草稿，且只闭合笔记搜索 |

## 7. 契约、OpenAPI 与客户端 SHA 绑定

| 产物 | 值 |
|---|---|
| `contract/openapi.json` | 1,375,175 B，SHA-256 `ac6a77a8c343a29ee5df93f197c1ba5f2c4753c361259043cd4c459a8a4b1d27` |
| Test API `/swagger/v1/swagger.json` 归一化后 | 与 `contract/openapi.json` 逐字节一致（`jq -S` 后比较） |
| `web/client-web/src/api/generated.ts` | SHA-256 `70b9f4f69d5b632603a2bdc21625b0383af82dc81585fbe050cff609531813bd` |
| `bash web/scripts/ci/check-contract.sh` | PASS：生成物与根契约一致 |
| `npx tsc --noEmit -p tsconfig.app.json` | rc=0 |

契约结构核实：

- `SearchResult` 有 `score`、`matchedFields`、`fieldLocations`、`eventOccurrence`、`sourceState`、`domain`、`sortKey`。
- `SearchResult` 没有 `failure`；`SearchGroup` 有 `failure`（`SearchGroupFailure`）。
- `SearchEventOccurrence` 必填 `eventId`、`startsAt`；`recurrenceId`、`seriesMasterId` 可空。
- contract paths 只有 `/api/v1/search` 和 `/api/v1/files/search`；没有 `/api/v1/search/status`、`/api/v1/search/reindex`。

客户端绑定：

| 端 | 当前 head | 契约快照 | 绑定证据 |
|---|---|---|---|
| Web | 本仓 `222ae27` | `ac6a77...`，1,375,175 B | `check-contract.sh` PASS；生成的 `generated.ts` 为 `70b9f4...` |
| Android #118 | `e34d920041bd623b2cd272b2e4292e8ebdf74926` | git blob `2cd4149bd0c7a38584c8d219a19e348f867fbba1`，内容 SHA-256 `ac6a77...`，1,375,175 B | `Contract freshness` job `142824670424` PASS；`Contract codegen freshness` job `142824670386` PASS；provenance `resolvedRef=11bbd7bc2456769891575ecc64ceb454189a8af9` |
| Windows #70 | `a417e4caf2db0bfed7826ad2c4288b5ee814e3bd` | git blob `2cd4149bd0c7a38584c8d219a19e348f867fbba1`，内容 SHA-256 `ac6a77...`，1,375,175 B | `contract-freshness` job `142793804576` PASS；`contract-generated` job `142793804083` PASS；provenance `resolvedRef=11bbd7bc...` |

Android 和 Windows 的 `provenance.json` 都指向 `2746267826/pim-api`、`ref=master`、`resolvedRef=11bbd7bc...`；CI 日志同时确认上游 `master=222ae27bead4f1758ecd5a32564a0ac1c272906a`。`resolvedRef` 允许滞后于上游 HEAD，契约字节一致；不能把 `resolvedRef` 误读为当前发布 SHA。

## 8. 现行兼容、最终发布与四端切换

### 8.1 现行 `/search` 兼容结果

- Web 已切换到 `q/scope/match/sort/page/pageSize`，页面显示任务、日程、笔记统一结果。
- API 同时保留旧 `type/limit` 参数和旧 `type=file` 空结果行为。
- 旧参数与新参数返回同一扩展结果契约；旧调用方不会因新字段报错。
- 当前兼容是隔离窗口，不是 Q08 最终状态。

### 8.2 基线发布证据（不是 Q08 最终新契约）

- Release：`api-v26.11.1482`，pre-release，target `222ae27bead4f1758ecd5a32564a0ac1c272906a`，发布时间 `2026-11-29T13:25:55Z`。
- Assets：
  - `pim-api-server-v26.11.1482.tar.gz`，291,186,126 B，`sha256:91b4e103b75c108e0f3641f507e4c0e27f59bd8acc0a6d1cd828e426554d1ebc`
  - `pim-api-v26.11.1482.tar.gz`，18,998,395 B，`sha256:0e92925bf8d4f661a78f5967ae657fc085872921fc03f258e5e31fdcf90ed4b7`
  - `pim-mcp-server-26.11.1465.tar.gz`，32,339 B，`sha256:b089ef2994a4b74148262e91c4ebd6c3020b6962f06b90dcb5aa885253f63a70`
  - `pim-web-version.json`，115 B，`sha256:a1cdae033afd39091776d4de564be3eb75b2a6b4e22863b9480fe80bfabeccb3`
- 基线 CI run `46266239121`（head `222ae27...`）success：`web-build` job `141356811510`、`build-api / build` job `141356811718`、`build-docker / build` job `141357531184`、`CI Gate` job `141360227522`、`release` job `141360298225`。
- 内嵌 Web：
  - `web-version.json` `gitSha=222ae27`
  - `index.html` SHA-256 `a91067b02267095c5426e31342184da92950f6cb7a3d68a9fc9ee24963e0e9cc`
  - `assets/global-search-page-D0Kog2uo.js` SHA-256 `52316de441cbde64d3533aa01d03fb3a9f689c8ffad5df4742d7205819843438`

该 release 是当前产品基线，不包含 Q08 最终要求的 `status/reindex`、索引持久化、四端任务/日程统一入口或最终旧参数移除。因此不能作为“最终新契约发布证据”。

### 8.3 四端同一窗口切换依赖

| 端 | 当前状态 | 阻塞点 |
|---|---|---|
| API | 新契约、旧参数兼容、领域失败隔离可用 | 缺 `search/status`、`search/reindex`、`search-index`；无持久索引；`SearchResult.failure` 落点待评审 |
| Web | `/search` 已接入统一搜索 | 任务详情清单定位、主记录发生项定位、离线缓存未完成 |
| Android #118 | Draft；head `e34d920...`；CI Gate success | 只有笔记搜索，无任务/日程统一入口；没有 Q08 最终契约验证 |
| Windows #70 | Draft；head `a417e4c...`；CI Gate success | 只有笔记搜索，无任务/日程统一入口；没有 Q08 最终契约验证 |
| MCP | 仍调用旧 `/api/v1/search` 和 `q/type/limit` | 旧入口移除前必须切换，否则会成为已删除接口的调用方 |

结论：四端同一窗口切换为 **BLOCKED**。必须等 API 最终契约（含 `status/reindex` 和索引策略）、Web、Android、Windows 在同一发布单元内完成，并同步切换 MCP；当前不能在本仓单独删除旧入口，也不能把草稿 PR 当作最终发布证据。

## 9. 需求与验收逐条状态

| 需求/确认项 | 状态 | 证据等级 | 证据 |
|---|---|---|---|
| 单个 provider 失败保留其他领域 | PASS | E2/E1 | API HTTP 200；task/event 分组保留；Web 失败窗口保留任务/日程 |
| 失败领域原位显示原因、错误码、关联编号、可重试 | PASS | E2/E1 | API `failure`；Web `错误码 50001`、`关联编号`、`重试该领域`；关联编号与响应头一致 |
| 重试只恢复失败领域 | PASS | E1 | Web 点击重试后笔记恢复，任务/日程保留 |
| 任务清单词只命中清单并定位第 2 项 | PASS | E2 | `matchedFields=["清单"]`、`checklist index=2` |
| 任务本词只命中任务本 | PASS | E2/E1 | `matchedFields=["任务本"]`、`taskBook`；Web 显示 `命中：任务本` |
| 任务详情进入清单对应位置 | FAIL | E1/E2 | 详情无 `checklistItems`，页面 `清单 —` |
| 日程地点词只命中地点 | PASS | E2/E1 | `matchedFields=["地点"]`、`location`；Web `命中：地点` |
| 日程参与人词只命中参与人 | PASS | E2/E1 | `matchedFields=["参与人"]`、`participants`；Web `命中：参与人` |
| 日程详情显示地点/参与人 | PASS | E1/E2 | 主记录详情 `东楼 101`、`张老师` |
| 重复日程搜索结果携带 `eventId+recurrenceId+seriesMasterId` | FAIL（主记录） | E2 | 主记录 `recurrenceId=null`；例外发生项 PASS |
| 打开重复日程具体发生项 | FAIL（主记录） | E1/E2 | Web 打开 `event=4270...`，无 occurrence 身份；例外可打开 |
| 断网只查设备已有任务/日程/笔记缓存 | FAIL | E1 | Web 无持久缓存；断网换词无提示 |
| 无缓存领域显示“没有可用缓存” | FAIL | E1 | 断网换词无缓存提示 |
| 联网恢复自动改查服务器 | PASS | E1 | 恢复后同词重新查服务器 |
| 权限撤销/对象删除后立即移除 | NOT-VERIFIED | — | 未执行 |
| 缓存按服务器/账号/设备隔离 | NOT-VERIFIED | E4 | Web Query Key 含 ownerId/serverBinding；未做运行时切换取证 |
| 索引刷新失败保留最后成功索引 | FAIL | E2 | 无索引；实时直查旧词立即消失 |
| 首次索引失败显示无可用索引 | FAIL | E2 | 无索引接口/状态 |
| 统一分页和稳定排序键 | NOT-VERIFIED | E2/E3 | 参数可回显；未验证跨页快照和内容版本 |
| `SearchResult` 携带 `score/matchedFields/fieldLocations/eventOccurrence/sourceState/failure/domain/sortKey` | FAIL | E3/E4 | 除 `failure` 外均在 `SearchResult`；`failure` 只在 `SearchGroup` |
| `GET /api/v1/search/status` | FAIL | E2 | 404 |
| `POST /api/v1/search/reindex` | FAIL | E2 | 404 |
| `/api/v1/status` 增加 `search-index` | FAIL | E2 | 组件列表无 `search-index` |
| 旧 `/search` 当前不提前删除 | PASS | E2 | `type/limit` 仍可用 |
| 最终旧 `/search` 直接移除、无兼容期 | BLOCKED | — | 依赖四端同窗口发布 |
| Web 统一入口与领域失败重试 | PASS | E1 | 33 步中 28 PASS；请求无旧参数 |
| Android 统一任务/日程入口 | FAIL | E4/E3 | 当前 head 只有笔记搜索 |
| Windows 统一任务/日程入口 | FAIL | E4/E3 | 当前 head 只有笔记搜索 |
| 四端同一发布窗口切换 | BLOCKED | — | 无最终契约 release；两端草稿且仅笔记 |
| 最终新契约发布证据 | BLOCKED | — | 只有 `api-v26.11.1482` 基线 release |

## 10. 限制与未覆盖

- 本轮只验证隔离账号和合成任务/重复日程，不包含真实用户生产数据。
- 未执行权限撤销、对象删除、跨账号/跨服务器缓存身份切换的设备级测试。
- 未验证任务描述、截止时间、安排摘要，以及日程描述、会议链接标题的独立词项命中。
- 未验证统一分页的跨页快照、内容版本、稳定键合并和乱序刷新。
- 未运行 Android/Windows 实机或 UI 自动化；两端的结论来自当前 PR head 的源码、契约和 CI 证据。
- `#118`、`#70`、`#633` 的 head 和 CI 状态会继续变化；本报告是 2026-12-02 01:25 CST 的快照。
- 未修改任何 #633 产品代码，也未修改 `.github/workflows/*`；本 PR 只新增独立诊断探针和本报告。

## 11. 本轮新增文件

| 文件 | 说明 |
|---|---|
| `scripts/qa/q08-task-calendar-search-probe.py` | 隔离 API 探针：种任务/重复日程、字段命中、详情、发生项、领域失败、`status/reindex`、旧参数兼容 |
| `web/client-web/scripts/qa-q08-task-calendar-search.mjs` | 真实浏览器探针：任务/日程详情、领域失败重试、请求参数、断网/恢复 |
| `docs/qa/q08-task-calendar-search-verification.md` | 本报告 |

