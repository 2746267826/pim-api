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

探针会创建两个临时账号、任务本和合成任务，逐项记录请求与响应到 `R04_ART/*.json`，并写 `summary.tsv`。可用 `R04_STRICT=1` 让已确认缺口也返回非零退出码。

## 当前基线结果

在 `master@222ae27b` 的隔离 PostgreSQL/Kestrel 上，36 个用例为 30 PASS、6 个失败项：

| 用例 | 结果 | 实际行为 |
|---|---|---|
| `rest/taskbook-and-status` | FAIL-KNOWN-GAP | 确认稿第 111 行明确要求“多状态与任务本 AND”。实际 `GET /api/v1/calendar/tasks?taskBookId=...&status=NEEDS-ACTION` 返回 200，`taskBookId` 被忽略，返回 8 条而不是该任务本的 7 条。REST 路由没有 `taskBookId` 参数；Web 只在客户端对当前页 100 条做二次过滤，并把 `totalCount/page/pageSize/totalPages` 改写为过滤后的值（`web/client-web/src/features/calendar/pages/tasks-page.tsx:78-100`）。 |
| `rest/status-plus-statuses` | FAIL-KNOWN-GAP | REST 同时收到 `status` 与 `statuses` 时返回 200，`statuses` 被静默忽略；MCP 的 `get_tasks` 则正确返回 400。确认稿第 106 行写的是 `status` 与 `statuses` 同时出现返回 400，但 REST 契约只声明 `status`；这一条是否要求 REST 也拒绝未知的 `statuses` 参数，需要产品/契约负责人决定。 |
| `mcp/and-search` | FAIL-KNOWN-GAP | MCP `get_tasks` 的契约只声明 `statuses/calendarId/page/pageSize`；传入 `search` 时被静默忽略，仍返回 8 条而不是 1 条。 |
| `mcp/and-priority` | FAIL-KNOWN-GAP | 传入 `priority: 9` 时被静默忽略，仍返回 8 条而不是 1 条。 |
| `mcp/and-due-window` | FAIL-KNOWN-GAP | 传入 2030 年的 `dueFrom/dueTo` 时被静默忽略，仍返回 8 条而不是 0 条。 |
| `mcp/and-taskbook` | FAIL-KNOWN-GAP | 传入 `taskBookId` 时被静默忽略，仍返回 8 条而不是该任务本的 7 条。 |

其余通过项包括：REST 重复 `status` OR、重复值去重、空/全空格不筛选、逗号/未知/小写/前后空格/空元素混入整单 400/2057、REST 搜索/优先级/截止时间/计划时间 AND、同排序键按任务 ID 稳定分页、真实总数、账号隔离；MCP `statuses` OR、空数组、去重、单值兼容、`status`+`statuses` 冲突 400 及账号隔离。

## 未覆盖

- 真实浏览器交互（本机看门狗禁止 Vite dev server 和 Playwright Chromium）：`NOT-VERIFIED`。
- Android / Windows 原生端、外部独立 MCP 客户端：`NOT-VERIFIED`，应由对应仓库/客户端单独验收。
- OpenAPI 契约形状由 `contract/openapi.json` 和 CI 的 contract check 覆盖；本探针不重新导出契约。
