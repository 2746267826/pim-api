# R04 任务多状态筛选验收探针

本探针用于在**隔离** API + PostgreSQL 上复验 R04 已确认契约：REST 重复 `status` 的 OR、MCP `statuses` 数组、空集合、去重、大小写/空格严格、非法值整单 400/02057、账号隔离、稳定分页和真实总数，以及状态与搜索/优先级/时间的 AND。

## 边界

- 只允许指向一次性数据库和临时 Kestrel；禁止指向生产 `pim_prod`、生产日志或生产账号。
- 遵循仓库 `AGENTS.md` 的本地测试预算：本探针不是 `dotnet test` 的替代，也不要求在本机跑完整测试套件。
- 浏览器、Android、Windows 和外部独立 MCP 客户端不在本探针覆盖范围内；无法实际运行时必须保持 `NOT-VERIFIED`。

## 启动隔离环境

```bash
docker run -d --name pim-r04-pg \
  --publish 127.0.0.1:55460:5432 \
  -e POSTGRES_USER=pim_r04 \
  -e POSTGRES_PASSWORD='<isolated-password>' \
  -e POSTGRES_DB=pim_r04 \
  postgres:16-alpine

ASPNETCORE_ENVIRONMENT=Test \
ASPNETCORE_URLS=http://127.0.0.1:49680 \
ConnectionStrings__DefaultConnection='Host=127.0.0.1;Port=55460;Database=pim_r04;Username=pim_r04;Password=<isolated-password>' \
Auth__AllowPublicRegistration=true \
DisableHangfire=true \
Database__Migrations__FailFast=false \
GitHub__Repo=invalid/invalid-test-repo-xyz \
DataProtection__KeysPath=/tmp/pim-r04-dp \
NativeNotes__StorageRoot=/tmp/pim-r04-native-notes \
ManagedStorage__Root=/tmp/pim-r04-managed-storage \
dotnet src/Pim.Api/bin/Release/net8.0/Pim.Api.dll
```

首次启动会按真实迁移链建库；`GET /health` 返回 200 后再运行探针。

## 运行

```bash
mkdir -p /tmp/pim-r04-artifacts
R04_BASE=http://127.0.0.1:49680 \
R04_ART=/tmp/pim-r04-artifacts \
R04_PASSWORD='<isolated-password>' \
R04_TAG=manual1 \
python3 scripts/ci/r04-status-filter-probe.py
```

探针会创建三个临时账号、任务本、独立日历和合成任务，逐项记录请求与响应到 `R04_ART/*.json`，并写 `summary.tsv`。`R04_STRICT=1` 时任何失败都会返回非零退出码；当前基线不再保留已知缺口。

## 当前基线结果

在 `251016cc`（PR #637 基线）的隔离 PostgreSQL/Kestrel 上，46 个用例为 32 PASS、14 FAIL，构成真实 RED：

| 用例 | 结果 | 实际行为 |
|---|---|---|
| `rest/status-plus-statuses` | FAIL | REST 同时收到 `status` 与 `statuses` 时返回 200，`statuses` 被静默忽略；确认稿第 106 行要求 400/2057。 |
| `rest/taskbook-and-status`、`rest/taskbook-or-two-statuses`、`rest/taskbook-only-paged` | FAIL | REST 路由没有 `taskBookId` 参数，条件被忽略，返回全集 8/11/17 而不是 7/9/13。 |
| `rest/taskbook-stable-page-order` | FAIL | 任务本未过滤，3 页共 8 条、`totalCount=8`，不是该任务本的 7 条稳定 ID。 |
| `rest/taskbook-owner-isolation` | FAIL | 第二账号带 A 的任务本 ID 仍返回自己的 4 条；未知/他人任务本没有返回空页。 |
| `mcp/get-tasks-schema` | FAIL | `get_tasks` 只声明 `status/statuses/calendarId/page/pageSize`。 |
| `mcp/and-search`、`mcp/and-priority`、`mcp/and-due-window`、`mcp/and-planned-window`、`mcp/and-taskbook` | FAIL | 五个共享查询条件均被静默忽略，分别返回 8/8/8/8/8，而不是 1/1/0/3/7。 |
| `mcp/taskbook-or-two-statuses`、`mcp/taskbook-only` | FAIL | 任务本条件缺失，返回 11/17 而不是 9/13。 |

修复后在同一隔离 PostgreSQL/Kestrel 上以 `R04_STRICT=1` 重跑，46/46 PASS、0 unexpected failures：

- REST：重复 `status` OR、重复值去重、空/全空格不筛选、逗号/未知/小写/前后空格/空元素混入整单 400/2057；`status`+`statuses` 同传 400/2057；仅 `statuses` 保持旧数组形态。
- REST 任务本：`taskBookId` 在分页和 `totalCount` 之前过滤，与状态 OR 及搜索/优先级/计划/截止条件 AND；同排序键按任务 ID 稳定分页；未知/他人任务本返回空页；非法状态仍整单 400/2057。
- MCP：`statuses` 展开为重复 `status`；schema 新增 `search/taskBookId/priority/plannedFrom/plannedTo/dueFrom/dueTo`；上述条件全部传到同一 REST 查询；`calendarId` 兼容保留；`status`+`statuses` 冲突仍按现有 MCP 错误信封 400。

## 未覆盖

- 真实浏览器交互（本机看门狗禁止 Vite dev server 和 Playwright Chromium）：`NOT-VERIFIED`。
- Android / Windows 原生端、外部独立 MCP 客户端：`NOT-VERIFIED`，应由对应仓库/客户端单独验收。
- OpenAPI 契约形状由 `contract/openapi.json` 和 CI 的 contract check 覆盖；本探针不重新导出契约。
