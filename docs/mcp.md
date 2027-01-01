# MCP Server 使用文档 / MCP Server Guide

> PIM MCP v3 — 107 只读 + 60 写入工具（HTTP 多客户端 + 工具级权限），给自家可信 AI Agent 专用。
> PIM MCP v3 — 107 read-only + 60 write tools (HTTP multi-client + tool-level permissions), for trusted internal AI Agent.

## 目录 / Table of Contents
- [1. 概览 / Overview](#1-概览--overview)
- [2. 快速开始 / Quick Start](#2-快速开始--quick-start)
- [3. 认证 / Authentication](#3-认证--authentication)
- [4. 通用约定 / Conventions](#4-通用约定--conventions)
- [5. 工具全表 / Tools](#5-工具全表--tools)
  - [5.1 Calendar 31](#51-calendar-31)
  - [5.2 PcTracker 26](#52-pctracker-26)
  - [5.3 Mobile 19](#53-mobile-19)
  - [5.4 QuickNotes 3](#54-quicknotes-3)
  - [5.5 Files 7](#55-files-7)
  - [5.6 Core/Infra 13](#56-coreinfra-13)
  - [5.7 NativeNotes 8](#57-nativenotes-8)
  - [5.8 写入工具 60 / Write Tools 60](#58-写入工具-60--write-tools-60)
- [6. HTTP 接入与 Token / HTTP Access & Tokens](#6-http-接入与-token--http-access--tokens)
- [7. 典型调用流 / Recipes](#7-典型调用流--recipes)
- [8. 脱敏与隐私 / Redaction](#8-脱敏与隐私--redaction)
- [9. 限流与分页 / Pagination & Limits](#9-限流与分页--pagination--limits)
- [10. 常见问题 / FAQ](#10-常见问题--faq)
- [11. 变更日志 / Changelog](#11-变更日志--changelog)

## 1. 概览 / Overview

### 是什么 / What it is
- Python `FastMCP` 服务，地址 `scripts/mcp/pim_mcp_server.py`（**已退役**，仅作行为基准；线上 `/mcp` 是 .NET 进程内服务）。
- 双传输：`stdio`（默认，兼容 v2）+ `Streamable HTTP`（Phase 3，多客户端远程并发）。
- 线上 `/mcp`（.NET，`McpToolCatalog`）：**167 工具** = 读取 `107`（Calendar 31 + PcTracker 26 + Mobile 19 + QuickNotes 3 + Files 7 + NativeNotes 8 + Core/Infra 13）+ 写入 `60`（Calendar 30 + QuickNotes 8 + Files 5 + PcTracker 4 + Mobile 2 + NativeNotes 11）。
- 退役的 Python 基准脚本：**147 工具** = 读取 `98` + 写入 `49`（比 .NET 少 `get_mobile_liveness_summary`；两者均随 J05 移除 `get_ai_status`，且 WO-PC-BACKEND-20261001 REQ-6 下线了 `get_pc_aw_heatmap`；R05 的 19 个 native-note 工具只在 .NET 侧）。
  （计数按 `scripts/mcp/pim_mcp_server.py --check` 与 `McpToolCatalog` 实际目录核对。）
- Python `FastMCP` service at `scripts/mcp/pim_mcp_server.py`. stdio (default) + Streamable HTTP.

### 能做什么 / What it can do
- L1 原子查询：一次查一条记录（event/task/note/file）。
- L2 聚合：一次拿周报（focus-blocks / productivity-range / category-distribution / mobile overview）。
- L3 写入（Phase 3）：日程/任务/提醒/习惯/日历/导入、笔记与附件、文件上传/移动/删除、PC 分类、手机使用目标——全部受工具级权限控制。
- 覆盖 AI 常用场景：今天有啥事 / 这周效率 / 人在哪在干啥 / 找文件笔记 / 顺手把日程任务排进去。

### 不能做什么 / What it cannot do
- 写入仅限 60 个已开放工具；`batch/execute`、`/ops/*`、端侧采集上传、confirmations 等一律不开。Outlook 日程写回已封装进 `create_event` / `update_event` / `delete_event`，不需要单独调用 REST 写回端点。
- Outlook 写回当前仅覆盖日历日程；仓库没有 Microsoft To Do / Outlook 任务 provider，任务写回尚未实现。
- 文件二进制下载 `items/{id}/download` 等流式下载不开放，只给元数据与搜索。
- `/ops/*` 运维接口不开放。第三方限流/OAuth 不做（自家可信）。

### 架构 / Architecture
```
AI Agent --(MCP stdio 或 HTTP + Bearer)--> Pim.Api 进程内 MCP Server (.NET 8, ModelContextProtocol SDK) --> 内部业务服务 --> PostgreSQL（+ Microsoft Graph / OneDrive 文件）
```
> v4（2026-09-01）：MCP Server 已**集成进 Pim.Api 进程内**（`/mcp` Streamable HTTP 端点 +
> stdio），Python 独立进程（`scripts/mcp/pim_mcp_server.py`）退役（源码保留，仅作行为基准）。
> 单容器单服务：不再有独立的 Python 进程 / systemd 单元 / 8080 端口。
- **stdio（v2 兼容）**：普通工具透传 `Authorization: Bearer <PIM JWT>`
  （env `PIM_ACCESS_TOKEN`/`PIM_TOKEN`… 或 token 文件 `PIM_TOKEN_FILE`/`.token`），审计记真实 `userId`。
  `update_event` 走 scoped PATCH，需配置 WebUI MCP 管理生成的 `PIM_MCP_TOKEN`，服务端按 `update_event` 权限换取短时 scoped JWT。
- **HTTP（Phase 3）**：每请求带 `Authorization: Bearer <pim_mcp_* Token>`，MCP 端点进程内调
  `McpClientService.VerifyAsync`（等价原 `/api/v1/mcp/verify`：Token 校验 + 工具级权限 + 记录活跃/审计），
  复用短时 scoped JWT + `McpScopedTokenMiddleware` 端点越权封死。无 Token → 401；错/吊销 Token → 401；
  写权限关 → 403 `permission denied: <tool>`。
- 脱敏：MCP 侧后处理，仅脱敏 `url`，`title` 保留。

## 2. 快速开始 / Quick Start

### 依赖 / Dependencies
- **不再需要 Python / mcp SDK**：MCP Server 集成在 Pim.Api（.NET 8，官方
  `ModelContextProtocol.AspNetCore` SDK）进程内，随 API 一起构建与发布。
- Python 版 `scripts/mcp/pim_mcp_server.py` 已退役（源码保留，仅作行为基准与对比参考）。

### 配置 / Configuration
| 配置项 | 默认 | 说明 |
|---|---|---|
| `MCP:Enabled` | `true` | `/mcp` 端点总开关 |
| `MCP:Path` | `/mcp` | Streamable HTTP 端点路径 |
| `NativeNotes:McpIdempotency:MaxIdentityRowsPerOwner` | `200000` | 每个 owner 的写入 requestId 身份总量硬上限（含折叠身份）；达到上限后新 requestId 在 mutation 前 fail closed |
| `NativeNotes:McpIdempotency:MaxCompletedResponsesPerOwner` | `50000` | 每个 owner 保留完整响应体的最大身份数；超出后按时间/容量折叠为指纹与首次写入时间 |
| `NativeNotes:McpIdempotency:ResponseRetentionDays` | `365` | 完整响应体保留天数；到期后折叠，身份与去重哈希继续保留 |
| 环境变量 `PIM_ACCESS_TOKEN`/`PIM_TOKEN`/`MCP_BEARER_TOKEN` | - | stdio 模式 Bearer（选一）|
| 环境变量 `PIM_MCP_TOKEN` | - | stdio `update_event` 专用 MCP 客户端凭据，按 `update_event` 权限换取 scoped JWT |
| 环境变量 `PIM_TOKEN_FILE`/`PIM_TOKEN_PATH` | `<app>/.token` | stdio 刷新：token 文件（plain JWT 或 JSON `{accessToken, refreshToken}`），按 mtime 热重载 |
| 环境变量 `PIM_REFRESH_TOKEN` | - | stdio 刷新：401 时自动 `POST /api/v1/auth/refresh` |

### 启动 / Run
```bash
# 进程内 HTTP（Streamable HTTP）— 随 Pim.Api 启动即生效，无需单独进程
dotnet src/Pim.Api.dll --urls http://127.0.0.1:5858
# stdio (Claude / Codex / OpenCode) — 独立进程，工具注册表与 HTTP 完全一致
PIM_ACCESS_TOKEN=<jwt> dotnet src/Pim.Api.dll --mcp-stdio
```
- `--mcp-stdio` 模式下 stdout 只承载 MCP 协议，日志走 stderr 与文件。
- 自检：`dotnet test tests/Pim.UnitTests/Pim.UnitTests.csproj --filter "FullyQualifiedName~Pim.UnitTests.Mcp"` 覆盖 167 工具契约等价性。
- 生产部署（HTTP 模式）：见 §6「生产部署 / Production deployment」——Pim.Api 单容器直接对外。

### 客户端配置 / Client configs
**`mcp.json` (stdio)**
```json
{
  "mcpServers": {
    "pim": {
      "command": "dotnet",
      "args": ["/opt/pim/Pim.Api.dll", "--mcp-stdio"],
      "env": {
        "ConnectionStrings__DefaultConnection": "Host=127.0.0.1;Database=pim;Username=pim;Password=...",
        "Jwt__PrivateKeyPath": "/data/keys/jwt_private.pem",
        "PIM_ACCESS_TOKEN": "<jwt>",
        "PIM_MCP_TOKEN": "<pim_mcp_credential_for_update_event>"
      }
    }
  }
}
```

**`mcp.json` (HTTP, Phase 3)**
```json
{
  "mcpServers": {
    "pim": {
      "type": "http",
      "url": "https://home.hsww.party:15858/mcp",
      "headers": { "Authorization": "Bearer <pim_mcp_xxxxxxxx...>" }
    }
  }
}
```
- Q04：远程 MCP/API 地址必须使用 HTTPS（例如上面的 `https://home.hsww.party:15858/mcp`）。
  生产环境必须显式设置 `PIM_TRUSTED_PROXIES` 为实际反代 IP/CIDR；API 不会默认信任回环，
  也不会从 `PIM_NETWORK_SUBNET` 推导可信网关。缺失时 API 启动失败。
  仅本机回环（`127.0.0.1`、`::1`、`localhost`）允许 HTTP，用于本地开发；
  `PIM_API_URL` 填远程 HTTP 会在 MCP 进程启动时被拒绝。生产 API 对未经过可信
  `X-Forwarded-Proto: https` 的明文数据请求返回 `426`、`42600` 和
  `X-Pim-Transport: https-required`；先修反代和 `PIM_TRUSTED_PROXIES`，不要降级为 HTTP。
  已退役的 Python `scripts/mcp/pim_mcp_server.py` 若仍以 `PIM_MCP_TRANSPORT=http` 入站，
  非回环 `PIM_MCP_HOST` 必须显式设置 `PIM_MCP_ALLOW_CLEARTEXT=true` 并由反代提供 HTTPS，
  否则进程拒绝启动；它不在生产 API 容器内，不能替代 API 侧的 HTTPS 门禁。
- Token 获取：WebUI 设置 → **MCP 管理** → 新建客户端 → 生成一次性 Token（`pim_mcp_` 前缀，只显示一次）。默认权限：普通读取开启、**原生笔记读取关闭（需显式勾选）**、写入全关。旧客户端缺少某个工具权限 key 时按该工具自身默认值处理，升级服务端不会自动获得 notes.read。

**`claude_desktop_config.json`**
```json
{
  "mcpServers": {
    "pim": {
      "command": "dotnet",
      "args": [
        "/opt/pim/Pim.Api.dll",
        "--mcp-stdio"
      ],
      "env": {
        "PIM_ACCESS_TOKEN": "<jwt>"
      }
    }
  }
}
```

**HTTP (Bearer 透传)** — Agent 先登录拿 token，调 MCP 时在 HTTP 头带 `Authorization: Bearer <jwt>`，MCP 透传到 Pim.Api。

## 3. 认证 / Authentication

> 两种模式：**stdio** 普通工具透传用户 JWT（`PIM_ACCESS_TOKEN`/token 文件），`update_event` 使用 `PIM_MCP_TOKEN` 经权限校验换取 scoped JWT；**HTTP** 使用客户端级 `pim_mcp_*` Token，经 `/api/v1/mcp/verify` 鉴权 + 权限校验。MCP Token 在 WebUI 设置 → MCP 管理生成，不暴露账号密码。

### 登录拿 token / Login
```http
POST /api/v1/auth/login
Content-Type: application/json

{"username":"alice","password":"***"}
```
返回 ` {code:0, data:{accessToken, refreshToken}}`。`accessToken` 即 JWT。仅 stdio 模式需要；HTTP 模式改用 MCP Token。

### MCP 透传原理 / Pass-through
- **stdio**：普通工具从环境变量 `PIM_ACCESS_TOKEN`（或 token 文件）取 JWT。`update_event` 从 `PIM_MCP_TOKEN` 验证 `update_event` 权限并透传短时 scoped JWT。
- **HTTP（v3）**：每请求带 `Authorization: Bearer <pim_mcp_*>`，MCP server 调 `POST /api/v1/mcp/verify` 校验 Token + 工具权限 + 记录活跃/审计，返回短时用户 JWT 后透传 REST。
- 未带 Bearer：工具返回 `{"error":"missing bearer token...", "code":401}`，Pim.Api 侧审计不到（401 前）。
- stdio 长驻进程：支持运行时刷新（issue #174）— `PIM_TOKEN_FILE`（或脚本旁 `.token`）按 `mtime` 重读，JWT `exp` 提前 60s 判定过期；若配置 `PIM_REFRESH_TOKEN`，401 时自动 `POST /api/v1/auth/refresh` 并回写文件/env 后重试一次。

### 401 处理 / Handling 401
```json
{
  "error": "HTTP 401: Unauthorized",
  "details": {
    "code": 401,
    "message": "Token expired or invalid"
  },
  "code": 401
}
```
- 无 `PIM_REFRESH_TOKEN`：Agent 收到 401 应重新 `POST /auth/login` 刷新后重试（或外部 cron 每 10 分钟刷新 `PIM_TOKEN_FILE`）。
- 有 `PIM_REFRESH_TOKEN`：MCP 自动刷新并重试一次，失败才返回 401；成功后新 `accessToken` 已持久化到 `PIM_TOKEN_FILE` 与进程 env。

## 4. 通用约定 / Conventions

| 约定 | 规则 | 示例 |
|---|---|---|
| `start`/`end` | ISO8601 UTC 闭区间，`start<=end`，最大跨度 366 天，超限 400 | `2026-08-24T16:00:00Z` / `2026-08-31T16:00:00Z` |
| `timezone` | IANA，默认 `Asia/Shanghai`，聚合内部按此切天 | `Asia/Shanghai`, `UTC` |
| `date` | `YYYY-MM-DD`，等价 `start=dateT00:00:00Z` | `2026-08-31` |
| `page`/`pageSize` | `page>=1`，`1<=pageSize<=100` 默认 20 | `page=1&pageSize=20` |
| `redactUrls` | `true` 默认脱敏 12 位 `sha256(url)[0:12]` → `urlHash`，`false` 返回原文 | 见 §7 |
| 成功 | `{"code":0,"data":... ,"page":1,"pageSize":20,"total":123}` 透传 `ApiResponse` |  |
| 失败 | `{"error":"HTTP 400: ...", "details":..., "code":400}` |  |
| 超大 | `{"truncated":true,"nextPage":2,"_note":"response >50KB"}` |  |

错误码速查：`400` 参数/时间/分页越界；`401` 缺/过期 token；`404` 资源不存在；`500/504` 服务/超时。

## 5. 工具全表 / Tools

**总览 99**：`Calendar 31 | PcTracker 26 | Mobile 19 | QuickNotes 3 | Files 7 | Core/Infra 13`。

> **参数命名 / Parameter names**：规范形态统一为 camelCase。历史 snake_case 参数（`task_id`、`file_id`、`from_time`、`event_id`、`calendar_id`、`habit_id`、`note_id`、`attachment_id`、`report_id`）没有兼容期：任一旧名都会在鉴权与分发前返回 `400`，并在 `error` 中给出对应的 camelCase 替代名。工具 schema 不再声明这些旧属性，`required` 只声明 camelCase。`get_tasks.status` 仍是独立的 deprecated 单值别名，请优先使用 `statuses`。
>
> Canonical MCP arguments are camelCase. The legacy snake_case names listed above have no compatibility window: any one of them returns `400` before authentication and dispatch, with the camelCase replacement named in `error`. The tool schema no longer advertises them, and `required` exposes only camelCase. `get_tasks.status` remains a separate deprecated single-value alias; prefer `statuses`.

| 模块 | 工具数 | 常用 20 选 |
|---|---|---|
| Calendar | 31 | `get_events`, `get_tasks`, `get_calendar_layers`, `search_calendar_events`, `get_calendars` |
| PcTracker | 26 | `get_pc_timeline_v2`, `get_pc_productivity_range`, `get_pc_focus_blocks`, `get_pc_category_distribution`, `get_pc_quality` |
| Mobile | 19 | `get_mobile_timeline`, `get_mobile_location_latest`, `get_mobile_analytics_overview`, `get_mobile_quality` |
| QuickNotes | 3 | `get_quick_notes`, `get_quick_note` |
| Files | 7 | `search_files`, `get_files`, `get_file` |
| Core/Infra | 13 | `get_today_sections`, `search_pim`, `get_version` |

> 提示：工具数多易胀上下文，日常对话按场景选 20 常用即可（见 §6）。

### 5.1 Calendar 31

#### `get_calendar_layers` — Overlay of events/tasks/habits in range. Default layers=all.
- **API**: `GET /calendar/layers?start&end&layers`
- **参数**: `start,end,layers?=all,timezone,redactUrls`
- **返回**: `CalendarLayerResponse`

**签名 / Signature**
```python
async def get_calendar_layers(start: str, end: str, timezone: str = 'Asia/Shanghai', redactUrls: bool = True) -> Any: ...
```

**返回示例 / Success**
```json
{
  "code": 0,
  "data": {
    "start": "2026-08-31T00:00:00Z",
    "end": "2026-08-31T16:00:00Z",
    "items": [
      {
        "id": "1",
        "layer": "event",
        "title": "Standup",
        "startsAt": "2026-08-31T01:00:00Z",
        "endsAt": "2026-08-31T01:30:00Z"
      }
    ]
  }
}
```

**错误示例 / Error**
```json
{
  "error": "HTTP 400: time range too large: max span 366 days",
  "details": {
    "code": 400
  },
  "code": 400
}
```

#### `query_data_center` — Universal query (read semantic POST).
- **API**: `POST /calendar/data-center/query`
- **参数**: `search?,objectType?,source?,pendingOnly,page/pageSize,timezone`
- **返回**: `DataCenterQueryResponse`

**签名 / Signature**
```python
async def query_data_center(search: Optional[str] = None, objectType: Optional[str] = None, source: Optional[str] = None, pendingOnly: bool = False, page: int = 1, pageSize: int = 20, timezone: str = 'Asia/Shanghai') -> Any: ...
```

**返回示例 / Success**
```json
{
  "code": 0,
  "data": "<DataCenterQueryResponse example - see DTO>",
  "page": 1,
  "pageSize": 20,
  "total": 123
}
```

**错误示例 / Error**
```json
{
  "error": "HTTP 400: pageSize must be between 1 and 100",
  "details": {
    "code": 400,
    "message": "pageSize must be between 1 and 100"
  },
  "code": 400
}
```

#### `preview_data_center_batch` — Preview only, no execution.
- **API**: `POST /calendar/data-center/batch/preview`
- **参数**: `action,objects:DataCenterObjectRef[],reason?`
- **返回**: `BatchPreviewResponse`

**签名 / Signature**
```python
async def preview_data_center_batch(action,objects:DataCenterObjectRef[],reason?) -> Any: ...
```

**返回示例 / Success**
```json
{
  "code": 0,
  "data": "<BatchPreviewResponse example - see DTO>"
}
```

**错误示例 / Error**
```json
{
  "error": "missing bearer token: call MCP with Authorization: Bearer <PIM JWT>",
  "code": 401
}
```

#### `get_data_center_audit_export` — Export audit log.
- **API**: `GET /calendar/data-center/audit/export?start&end`
- **参数**: `start,end,timezone`
- **返回**: `AuditExport`

**签名 / Signature**
```python
async def get_data_center_audit_export(start: str, end: str, timezone: str = 'Asia/Shanghai') -> Any: ...
```

**返回示例 / Success**
```json
{
  "code": 0,
  "data": "<AuditExport example - see DTO>"
}
```

**错误示例 / Error**
```json
{
  "error": "HTTP 400: time range too large: max span 366 days",
  "details": {
    "code": 400
  },
  "code": 400
}
```

#### `preview_data_center_restore` — Preview restore only.
- **API**: `POST /calendar/data-center/restore/preview`
- **参数**: `auditVersionId,reason?`
- **返回**: `RestorePreview`

**签名 / Signature**
```python
async def preview_data_center_restore(auditVersionId,reason?) -> Any: ...
```

**返回示例 / Success**
```json
{
  "code": 0,
  "data": "<RestorePreview example - see DTO>"
}
```

**错误示例 / Error**
```json
{
  "error": "missing bearer token: call MCP with Authorization: Bearer <PIM JWT>",
  "code": 401
}
```

#### `get_projects` — List projects.
- **API**: `GET /calendar/projects`
- **参数**: `page/pageSize`
- **返回**: `DomainProject[]`

**签名 / Signature**
```python
async def get_projects(page: int = 1, pageSize: int = 20) -> Any: ...
```

**返回示例 / Success**
```json
{
  "code": 0,
  "data": "<DomainProject[] example - see DTO>",
  "page": 1,
  "pageSize": 20,
  "total": 123
}
```

**错误示例 / Error**
```json
{
  "error": "HTTP 400: pageSize must be between 1 and 100",
  "details": {
    "code": 400,
    "message": "pageSize must be between 1 and 100"
  },
  "code": 400
}
```

#### `get_task_books` — List task books.
- **API**: `GET /calendar/task-books`
- **参数**: `page/pageSize`
- **返回**: `TaskBook[]`

**签名 / Signature**
```python
async def get_task_books(page: int = 1, pageSize: int = 20) -> Any: ...
```

**返回示例 / Success**
```json
{
  "code": 0,
  "data": "<TaskBook[] example - see DTO>",
  "page": 1,
  "pageSize": 20,
  "total": 123
}
```

**错误示例 / Error**
```json
{
  "error": "HTTP 400: pageSize must be between 1 and 100",
  "details": {
    "code": 400,
    "message": "pageSize must be between 1 and 100"
  },
  "code": 400
}
```

#### `get_habits` — List habits.
- **API**: `GET /calendar/habits`
- **参数**: `page/pageSize,start/end?`
- **返回**: `HabitRoutine[]`

**签名 / Signature**
```python
async def get_habits(page: int = 1, pageSize: int = 20, start: Optional[str] = None, end: Optional[str] = None) -> Any: ...
```

**返回示例 / Success**
```json
{
  "code": 0,
  "data": "<HabitRoutine[] example - see DTO>",
  "page": 1,
  "pageSize": 20,
  "total": 123
}
```

**错误示例 / Error**
```json
{
  "error": "HTTP 400: pageSize must be between 1 and 100",
  "details": {
    "code": 400,
    "message": "pageSize must be between 1 and 100"
  },
  "code": 400
}
```

#### `get_availability_windows` — List availability windows.
- **API**: `GET /calendar/availability?start&end`
- **参数**: `start,end`
- **返回**: `AvailabilityWindow[]`

**签名 / Signature**
```python
async def get_availability_windows(start: str, end: str) -> Any: ...
```

**返回示例 / Success**
```json
{
  "code": 0,
  "data": "<AvailabilityWindow[] example - see DTO>"
}
```

**错误示例 / Error**
```json
{
  "error": "HTTP 400: time range too large: max span 366 days",
  "details": {
    "code": 400
  },
  "code": 400
}
```

#### `get_reminders` — List reminders.
- **API**: `GET /calendar/reminders?start&end`
- **参数**: `start,end?`
- **返回**: `Reminder[]`

**签名 / Signature**
```python
async def get_reminders(start: str, end: str) -> Any: ...
```

**返回示例 / Success**
```json
{
  "code": 0,
  "data": "<Reminder[] example - see DTO>"
}
```

**错误示例 / Error**
```json
{
  "error": "HTTP 400: time range too large: max span 366 days",
  "details": {
    "code": 400
  },
  "code": 400
}
```

#### `get_reminder_delivery_log` — Delivery log.
- **API**: `GET /calendar/reminders/delivery-log?start&end`
- **参数**: `start,end,page/pageSize`
- **返回**: `ReminderDelivery[]`

**签名 / Signature**
```python
async def get_reminder_delivery_log(start: str, end: str, page: int = 1, pageSize: int = 20) -> Any: ...
```

**返回示例 / Success**
```json
{
  "code": 0,
  "data": "<ReminderDelivery[] example - see DTO>",
  "page": 1,
  "pageSize": 20,
  "total": 123
}
```

**错误示例 / Error**
```json
{
  "error": "HTTP 400: pageSize must be between 1 and 100",
  "details": {
    "code": 400,
    "message": "pageSize must be between 1 and 100"
  },
  "code": 400
}
```

#### `get_reports` — List reports.
- **API**: `GET /calendar/reports?start&end`
- **参数**: `start,end,page/pageSize`
- **返回**: `ReportArtifact[]`

**签名 / Signature**
```python
async def get_reports(start: str, end: str, page: int = 1, pageSize: int = 20) -> Any: ...
```

**返回示例 / Success**
```json
{
  "code": 0,
  "data": "<ReportArtifact[] example - see DTO>",
  "page": 1,
  "pageSize": 20,
  "total": 123
}
```

**错误示例 / Error**
```json
{
  "error": "HTTP 400: pageSize must be between 1 and 100",
  "details": {
    "code": 400,
    "message": "pageSize must be between 1 and 100"
  },
  "code": 400
}
```

#### `get_report` — Single report.
- **API**: `GET /calendar/reports/{reportId}`
- **参数**: `reportId`
- **返回**: `ReportArtifact`

**签名 / Signature**
```python
async def get_report(reportId: str) -> Any: ...
```

**返回示例 / Success**
```json
{
  "code": 0,
  "data": "<ReportArtifact example - see DTO>"
}
```

**错误示例 / Error**
```json
{
  "error": "missing bearer token: call MCP with Authorization: Bearer <PIM JWT>",
  "code": 401
}
```

#### `get_calendars` — List calendars.
- **API**: `GET /calendar/calendars`
- **参数**: 无
- **返回**: `Calendar[]`

**签名 / Signature**
```python
async def get_calendars(-) -> Any: ...
```

**返回示例 / Success**
```json
{
  "code": 0,
  "data": "<Calendar[] example - see DTO>"
}
```

**错误示例 / Error**
```json
{
  "error": "missing bearer token: call MCP with Authorization: Bearer <PIM JWT>",
  "code": 401
}
```

#### `get_events` — Core event query.
- **API**: `GET /calendar/events?start&end&calendarId`
- **参数**: `start,end,calendarId?,page/pageSize,redactUrls`
- **返回**: `PagedResult<EventResponse>`

`start` 和 `end` 必填，最长 366 天（正好 366 天允许，超过一秒即 400）。日期形式或省略偏移的时间按 UTC 解释；`Z`、`+08:00` 等显式偏移表示绝对时刻。工具不接受 `timezone`/`timeZoneId` 参数，也不会用服务器或设备时区猜测查询窗口。

`dtStart`/`dtEnd` 是带显式偏移的绝对时刻，不能因为 `timeZoneId` 再加减时差。`timeZoneId` 是规范化后的 IANA 来源信息，`sourceTimeZoneId` 保留原始来源值；二者为 `null` 都只表示未知，不表示 UTC。`timeZoneResolution` 区分 `resolved`、`sourceOnly` 和 `unknown`。定时且已解析的事件会同时返回事件当地时间 `localStart/localEnd` 与北京时间展示字段 `displayTimeZoneId/displayLocalStart/displayLocalEnd`；全天事件只使用独立的 `allDayStartDate/allDayEndDateExclusive`，不从绝对时刻截取日期。

**签名 / Signature**
```python
async def get_events(start: str, end: str, calendarId: Optional[str] = None, redactUrls: bool = True, page: int = 1, pageSize: int = 20) -> Any: ...
```

**返回示例 / Success**
```json
{
  "code": 0,
  "data": {
    "items": [
      {
        "id": "b2e...d",
        "title": "Sprint Planning",
        "dtStart": "2026-08-31T02:00:00Z",
        "dtEnd": "2026-08-31T03:00:00Z",
        "urlHash": "a1b2c3d4e5f6"
      }
    ],
    "page": 1,
    "pageSize": 20,
    "total": 1,
    "totalPages": 1
  }
}
```

**错误示例 / Error**
```json
{
  "error": "HTTP 400: pageSize must be between 1 and 100",
  "details": {
    "code": 400,
    "message": "pageSize must be between 1 and 100"
  },
  "code": 400
}
```

#### `get_tasks` — List tasks.
- **API**: `GET /calendar/tasks?status&status&search&calendarId&taskBookId&priority&plannedFrom&plannedTo&dueFrom&dueTo&page&pageSize`（重复 `status` 即 OR 集合 / repeated `status` means OR）
- **参数**: `statuses?: string[]`（当前口径；元素为 `NEEDS-ACTION` / `IN-PROCESS` / `COMPLETED` / `CANCELLED`，空数组表示不筛选，重复值去重，任意非法值整单 400）；`status?: string`（旧单值调用兼容，禁止与 `statuses` 同时使用）；`search?`、`priority?`、`plannedFrom?/plannedTo?`、`dueFrom?/dueTo?`、`taskBookId?` 与状态按 AND 组合，并在分页与 `totalCount` 之前生效；`calendarId?,page/pageSize`
- **返回**: `PagedResult<TaskResponse>`

**签名 / Signature**
```python
async def get_tasks(page: int = 1, pageSize: int = 20, statuses?: list[str] = None, search: str | None = None, calendarId: str | None = None, taskBookId: str | None = None, priority: int | None = None, plannedFrom: str | None = None, plannedTo: str | None = None, dueFrom: str | None = None, dueTo: str | None = None) -> Any: ...
```

**返回示例 / Success**
```json
{
  "code": 0,
  "data": {
    "items": [
      {
        "id": "b2e...d",
        "title": "Sprint Planning"
      }
    ],
    "page": 1,
    "pageSize": 20,
    "total": 1,
    "totalPages": 1
  }
}
```

**错误示例 / Error**
```json
{
  "error": "HTTP 400: pageSize must be between 1 and 100",
  "details": {
    "code": 400,
    "message": "pageSize must be between 1 and 100"
  },
  "code": 400
}
```

#### `get_task_segments` — Segments for task.
- **API**: `GET /calendar/tasks/{taskId}/segments`
- **参数**: `taskId`
- **返回**: `TaskExecutionSegment[]`

**签名 / Signature**
```python
async def get_task_segments(taskId: str) -> Any: ...
```

**返回示例 / Success**
```json
{
  "code": 0,
  "data": "<TaskExecutionSegment[] example - see DTO>"
}
```

**错误示例 / Error**
```json
{
  "error": "missing bearer token: call MCP with Authorization: Bearer <PIM JWT>",
  "code": 401
}
```

#### `get_recycle_bin` — Recycle bin.
- **API**: `GET /calendar/recycle-bin?start&end`
- **参数**: `start,end?,type?,page/pageSize`
- **返回**: `RecycleBinItem[]`

**签名 / Signature**
```python
async def get_recycle_bin(start: str, end: str, page: int = 1, pageSize: int = 20) -> Any: ...
```

**返回示例 / Success**
```json
{
  "code": 0,
  "data": "<RecycleBinItem[] example - see DTO>",
  "page": 1,
  "pageSize": 20,
  "total": 123
}
```

**错误示例 / Error**
```json
{
  "error": "HTTP 400: pageSize must be between 1 and 100",
  "details": {
    "code": 400,
    "message": "pageSize must be between 1 and 100"
  },
  "code": 400
}
```

#### `preview_recycle_bin_restore` — Preview only.
- **API**: `POST /calendar/recycle-bin/{type}/{id}/restore-preview`
- **参数**: `type,id`
- **返回**: `RestorePreview`

**签名 / Signature**
```python
async def preview_recycle_bin_restore(type,id) -> Any: ...
```

**返回示例 / Success**
```json
{
  "code": 0,
  "data": "<RestorePreview example - see DTO>"
}
```

**错误示例 / Error**
```json
{
  "error": "missing bearer token: call MCP with Authorization: Bearer <PIM JWT>",
  "code": 401
}
```

#### `get_export_ics` — Export ICS.
- **API**: `GET /calendar/export-ics?start&end&calendarId`
- **参数**: `start,end,calendarId?/ids?`
- **返回**: `ics text`

**签名 / Signature**
```python
async def get_export_ics(start: str, end: str, calendarId: Optional[str] = None, ids: Optional[str] = None) -> Any: ...
```

**返回示例 / Success**
```json
{
  "code": 0,
  "data": "BEGIN:VCALENDAR\r\nVERSION:2.0\r\n...END:VCALENDAR",
  "contentType": "text/calendar"
}
```

**错误示例 / Error**
```json
{
  "error": "HTTP 400: time range too large: max span 366 days",
  "details": {
    "code": 400
  },
  "code": 400
}
```

#### `get_outlook_settings` — Read-only settings.
- **API**: `GET /calendar/outlook/settings`
- **参数**: 无
- **返回**: `OutlookSettingsResponse`

**签名 / Signature**
```python
async def get_outlook_settings(-) -> Any: ...
```

**返回示例 / Success**
```json
{
  "code": 0,
  "data": "<OutlookSettingsResponse example - see DTO>"
}
```

**错误示例 / Error**
```json
{
  "error": "missing bearer token: call MCP with Authorization: Bearer <PIM JWT>",
  "code": 401
}
```

#### `get_outlook_sync_batches` — Sync batches.
- **API**: `GET /calendar/outlook/sync/batches`
- **参数**: `page/pageSize`
- **返回**: `SyncBatch[]`

**签名 / Signature**
```python
async def get_outlook_sync_batches(page: int = 1, pageSize: int = 20) -> Any: ...
```

**返回示例 / Success**
```json
{
  "code": 0,
  "data": "<SyncBatch[] example - see DTO>",
  "page": 1,
  "pageSize": 20,
  "total": 123
}
```

**错误示例 / Error**
```json
{
  "error": "HTTP 400: pageSize must be between 1 and 100",
  "details": {
    "code": 400,
    "message": "pageSize must be between 1 and 100"
  },
  "code": 400
}
```

#### `get_outlook_local_data_preview` — Local data preview.
- **API**: `GET /calendar/outlook/local-data/preview`
- **参数**: `page/pageSize`
- **返回**: `Preview`

**签名 / Signature**
```python
async def get_outlook_local_data_preview(page: int = 1, pageSize: int = 20) -> Any: ...
```

**返回示例 / Success**
```json
{
  "code": 0,
  "data": "<Preview example - see DTO>",
  "page": 1,
  "pageSize": 20,
  "total": 123
}
```

**错误示例 / Error**
```json
{
  "error": "HTTP 400: pageSize must be between 1 and 100",
  "details": {
    "code": 400,
    "message": "pageSize must be between 1 and 100"
  },
  "code": 400
}
```

#### `get_event_by_id` — Single event via id.
- **API**: `GET /calendar/events/{eventId} (or filtered list)`
- **参数**: `eventId`
- **返回**: `Event`

**签名 / Signature**
```python
async def get_event_by_id(eventId: str) -> Any: ...
```

**返回示例 / Success**
```json
{
  "code": 0,
  "data": "<Event example - see DTO>"
}
```

**错误示例 / Error**
```json
{
  "error": "HTTP 404: not found",
  "details": {
    "code": 404,
    "message": "not found"
  },
  "code": 404
}
```

#### `get_task_by_id` — Single task.
- **API**: `GET /calendar/tasks/{taskId} (or filtered list)`
- **参数**: `taskId`
- **返回**: `Task`

**签名 / Signature**
```python
async def get_task_by_id(taskId: str) -> Any: ...
```

**返回示例 / Success**
```json
{
  "code": 0,
  "data": "<Task example - see DTO>"
}
```

**错误示例 / Error**
```json
{
  "error": "HTTP 404: not found",
  "details": {
    "code": 404,
    "message": "not found"
  },
  "code": 404
}
```

#### `get_habit_occurrences` — Habit occurrences.
- **API**: `GET /calendar/habits/{habitId}/occurrences?start&end`
- **参数**: `habitId,start,end`
- **返回**: `Occurrence[]`

**签名 / Signature**
```python
async def get_habit_occurrences(habitId: str, start: str, end: str) -> Any: ...
```

**返回示例 / Success**
```json
{
  "code": 0,
  "data": "<Occurrence[] example - see DTO>"
}
```

**错误示例 / Error**
```json
{
  "error": "HTTP 400: time range too large: max span 366 days",
  "details": {
    "code": 400
  },
  "code": 400
}
```

#### `get_schedule_preview` — Schedule preview.
- **API**: `POST /calendar/schedule (preview)`
- **参数**: `taskIds?`
- **返回**: `SchedulePlan`

**签名 / Signature**
```python
async def get_schedule_preview(taskIds?) -> Any: ...
```

**返回示例 / Success**
```json
{
  "code": 0,
  "data": "<SchedulePlan example - see DTO>"
}
```

**错误示例 / Error**
```json
{
  "error": "missing bearer token: call MCP with Authorization: Bearer <PIM JWT>",
  "code": 401
}
```

#### `get_calendar_by_id` — Single calendar.
- **API**: `GET /calendar/calendars (filtered by calendarId)`
- **参数**: `calendarId`
- **返回**: `Calendar`

**签名 / Signature**
```python
async def get_calendar_by_id(calendarId: str) -> Any: ...
```

**返回示例 / Success**
```json
{
  "code": 0,
  "data": "<Calendar example - see DTO>"
}
```

**错误示例 / Error**
```json
{
  "error": "missing bearer token: call MCP with Authorization: Bearer <PIM JWT>",
  "code": 401
}
```

#### `get_task_checklist` — Checklist.
- **API**: `GET /calendar/tasks/{taskId}/checklist`
- **参数**: `taskId`
- **返回**: `ChecklistItem[]`

**签名 / Signature**
```python
async def get_task_checklist(taskId: str) -> Any: ...
```

**返回示例 / Success**
```json
{
  "code": 0,
  "data": "<ChecklistItem[] example - see DTO>"
}
```

**错误示例 / Error**
```json
{
  "error": "missing bearer token: call MCP with Authorization: Bearer <PIM JWT>",
  "code": 401
}
```

#### `search_calendar_events` — Search events.
- **API**: `GET /calendar/events?search`
- **参数**: `q,start/end,page/pageSize,resultSetRevision?`。若回退到统一搜索且 `page > 1`，传入第一页返回的 `resultSetRevision`。
- **返回**: 日程分页结果；回退到全局搜索时返回 `GlobalSearchResult`。

**签名 / Signature**
```python
async def search_calendar_events(q: str, start: Optional[str] = None, end: Optional[str] = None, page: int = 1, pageSize: int = 20, resultSetRevision: Optional[str] = None) -> Any: ...
```

**返回示例 / Success**
```json
{
  "code": 0,
  "data": {
    "items": [
      {
        "id": "b2e...d",
        "title": "Sprint Planning"
      }
    ],
    "page": 1,
    "pageSize": 20,
    "total": 1,
    "totalPages": 1
  }
}
```

**错误示例 / Error**
```json
{
  "error": "HTTP 400: pageSize must be between 1 and 100",
  "details": {
    "code": 400,
    "message": "pageSize must be between 1 and 100"
  },
  "code": 400
}
```

#### `search_calendar_tasks` — Search tasks.
- **API**: `GET /calendar/tasks?search`
- **参数**: `q,start/end,page/pageSize,resultSetRevision?`。若回退到统一搜索且 `page > 1`，传入第一页返回的 `resultSetRevision`。
- **返回**: 任务分页结果；回退到全局搜索时返回 `GlobalSearchResult`。

**签名 / Signature**
```python
async def search_calendar_tasks(q: str, start: Optional[str] = None, end: Optional[str] = None, page: int = 1, pageSize: int = 20, resultSetRevision: Optional[str] = None) -> Any: ...
```

**返回示例 / Success**
```json
{
  "code": 0,
  "data": {
    "items": [
      {
        "id": "b2e...d",
        "title": "Sprint Planning"
      }
    ],
    "page": 1,
    "pageSize": 20,
    "total": 1,
    "totalPages": 1
  }
}
```

**错误示例 / Error**
```json
{
  "error": "HTTP 400: pageSize must be between 1 and 100",
  "details": {
    "code": 400,
    "message": "pageSize must be between 1 and 100"
  },
  "code": 400
}
```

### 5.2 PcTracker 26

#### `get_pc_summary` — Daily summary.
- **API**: `GET /pc/summary?date`
- **参数**: `date,timezone`
- **返回**: `PcSummaryResponse`

**签名 / Signature**
```python
async def get_pc_summary(date: str, timezone: str = 'Asia/Shanghai') -> Any: ...
```

**返回示例 / Success**
```json
{
  "code": 0,
  "data": "<PcSummaryResponse example - see DTO>"
}
```

**错误示例 / Error**
```json
{
  "error": "missing bearer token: call MCP with Authorization: Bearer <PIM JWT>",
  "code": 401
}
```

#### `get_pc_detail` — Detail records.
- **API**: `GET /pc/detail?date`
- **参数**: `date/dateFrom/dateTo,timezone,redactUrls,page/pageSize`
- **返回**: `TypedDetailQueryResponse`

**签名 / Signature**
```python
async def get_pc_detail(date: Optional[str] = None, dateFrom: Optional[str] = None, dateTo: Optional[str] = None, timezone: str = 'Asia/Shanghai', redactUrls: bool = True, page: int = 1, pageSize: int = 20) -> Any: ...
```

**返回示例 / Success**
```json
{
  "code": 0,
  "data": "<TypedDetailQueryResponse example - see DTO>",
  "page": 1,
  "pageSize": 20,
  "total": 123
}
```

**错误示例 / Error**
```json
{
  "error": "HTTP 400: pageSize must be between 1 and 100",
  "details": {
    "code": 400,
    "message": "pageSize must be between 1 and 100"
  },
  "code": 400
}
```

#### `get_pc_timeline` — Raw timeline v1.
- **API**: `GET /pc/aw/timeline?date`
- **参数**: `date,timezone`
- **返回**: `TimelineItem[]`

**签名 / Signature**
```python
async def get_pc_timeline(date: str, timezone: str = 'Asia/Shanghai') -> Any: ...
```

**返回示例 / Success**
```json
{
  "code": 0,
  "data": "<TimelineItem[] example - see DTO>"
}
```

**错误示例 / Error**
```json
{
  "error": "missing bearer token: call MCP with Authorization: Bearer <PIM JWT>",
  "code": 401
}
```

#### `get_pc_timeline_v2` — Smoothed timeline v2.
- **API**: `GET /pc/timeline/v2?date`
- **参数**: `date,timezone,redactUrls`
- **返回**: `TimelineV2Item[]`

**签名 / Signature**
```python
async def get_pc_timeline_v2(date: str, timezone: str = 'Asia/Shanghai', redactUrls: bool = True) -> Any: ...
```

**返回示例 / Success**
```json
{
  "code": 0,
  "data": "<TimelineV2Item[] example - see DTO>"
}
```

**错误示例 / Error**
```json
{
  "error": "missing bearer token: call MCP with Authorization: Bearer <PIM JWT>",
  "code": 401
}
```

#### `get_pc_heatmap` — Heatmap grid.
- **API**: `GET /pc/heatmap/grid?start&end&dimension`
- **参数**: `start,end,dimension=day,timezone`
- **返回**: `HeatmapGridResponse`

**签名 / Signature**
```python
async def get_pc_heatmap(start: str, end: str, timezone: str = 'Asia/Shanghai') -> Any: ...
```

**返回示例 / Success**
```json
{
  "code": 0,
  "data": "<HeatmapGridResponse example - see DTO>"
}
```

**错误示例 / Error**
```json
{
  "error": "HTTP 400: time range too large: max span 366 days",
  "details": {
    "code": 400
  },
  "code": 400
}
```

#### `get_pc_activity_analysis` — Activity analysis.
- **API**: `GET /pc/activity-analysis?date&blockMinutes`
- **参数**: `date,blockMinutes,timezone`
- **返回**: `PcActivityAnalysisResponse`

**签名 / Signature**
```python
async def get_pc_activity_analysis(date: str, timezone: str = 'Asia/Shanghai') -> Any: ...
```

**返回示例 / Success**
```json
{
  "code": 0,
  "data": "<PcActivityAnalysisResponse example - see DTO>"
}
```

**错误示例 / Error**
```json
{
  "error": "missing bearer token: call MCP with Authorization: Bearer <PIM JWT>",
  "code": 401
}
```

#### `get_pc_quality` — Quality report.
- **API**: `GET /pc/quality?date`
- **参数**: `date/dateFrom/dateTo,timezone`
- **返回**: `PcQualityResponse`

**签名 / Signature**
```python
async def get_pc_quality(date: str, timezone: str = 'Asia/Shanghai') -> Any: ...
```

**返回示例 / Success**
```json
{
  "code": 0,
  "data": "<PcQualityResponse example - see DTO>"
}
```

**错误示例 / Error**
```json
{
  "error": "missing bearer token: call MCP with Authorization: Bearer <PIM JWT>",
  "code": 401
}
```

<!-- WO-PC-BACKEND-20261001 REQ-6（#379）：get_pc_aw_heatmap 已随遗留端点 pc/aw/heatmap 下线（AW 退役后该端点 activeMinutes 恒为 0）。
     热力图改用 get_pc_heatmap（/pc/heatmap/grid）。 -->

#### `get_pc_keystats_range` — Keystats range.
- **API**: `GET /pc/keystats/range?start&end`
- **参数**: `start,end,timezone`
- **返回**: `KeystatsSummary[]`

**签名 / Signature**
```python
async def get_pc_keystats_range(start: str, end: str, timezone: str = 'Asia/Shanghai') -> Any: ...
```

**返回示例 / Success**
```json
{
  "code": 0,
  "data": "<KeystatsSummary[] example - see DTO>"
}
```

**错误示例 / Error**
```json
{
  "error": "HTTP 400: time range too large: max span 366 days",
  "details": {
    "code": 400
  },
  "code": 400
}
```

#### `get_pc_focus_blocks` — Focus blocks (weekly core).
- **API**: `GET /pc/aggregation/focus-blocks?start&end`
- **参数**: `start,end,timezone`
- **返回**: `PcFocusBlocksResponse`

**签名 / Signature**
```python
async def get_pc_focus_blocks(start: str, end: str, timezone: str = 'Asia/Shanghai') -> Any: ...
```

**返回示例 / Success**
```json
{
  "code": 0,
  "data": "<PcFocusBlocksResponse example - see DTO>"
}
```

**错误示例 / Error**
```json
{
  "error": "HTTP 400: time range too large: max span 366 days",
  "details": {
    "code": 400
  },
  "code": 400
}
```

#### `get_pc_app_usage` — App usage.
- **API**: `GET /pc/aggregation/app-usage?start&end`
- **参数**: `start,end,timezone,limit`
- **返回**: `PcAppUsageResponse`

**签名 / Signature**
```python
async def get_pc_app_usage(start: str, end: str, timezone: str = 'Asia/Shanghai') -> Any: ...
```

**返回示例 / Success**
```json
{
  "code": 0,
  "data": "<PcAppUsageResponse example - see DTO>"
}
```

**错误示例 / Error**
```json
{
  "error": "HTTP 400: time range too large: max span 366 days",
  "details": {
    "code": 400
  },
  "code": 400
}
```

#### `get_pc_late_night` — Late-night.
- **API**: `GET /pc/aggregation/late-night?start&end`
- **参数**: `start,end,timezone`
- **返回**: `PcLateNightResponse`

**签名 / Signature**
```python
async def get_pc_late_night(start: str, end: str, timezone: str = 'Asia/Shanghai') -> Any: ...
```

**返回示例 / Success**
```json
{
  "code": 0,
  "data": "<PcLateNightResponse example - see DTO>"
}
```

**错误示例 / Error**
```json
{
  "error": "HTTP 400: time range too large: max span 366 days",
  "details": {
    "code": 400
  },
  "code": 400
}
```

#### `get_pc_category_distribution` — Category distribution.
- **API**: `GET /pc/aggregation/category-distribution?start&end`
- **参数**: `start,end,timezone`
- **返回**: `PcCategoryDistributionResponse`

**签名 / Signature**
```python
async def get_pc_category_distribution(start: str, end: str, timezone: str = 'Asia/Shanghai') -> Any: ...
```

**返回示例 / Success**
```json
{
  "code": 0,
  "data": "<PcCategoryDistributionResponse example - see DTO>"
}
```

**错误示例 / Error**
```json
{
  "error": "HTTP 400: time range too large: max span 366 days",
  "details": {
    "code": 400
  },
  "code": 400
}
```

#### `get_pc_categories` — Categories flat.
- **API**: `GET /pc/categories`
- **参数**: 无
- **返回**: `AppCategoryRule[]`

**签名 / Signature**
```python
async def get_pc_categories(-) -> Any: ...
```

**返回示例 / Success**
```json
{
  "code": 0,
  "data": "<AppCategoryRule[] example - see DTO>"
}
```

**错误示例 / Error**
```json
{
  "error": "missing bearer token: call MCP with Authorization: Bearer <PIM JWT>",
  "code": 401
}
```

#### `get_pc_category_tree` — Category tree.
- **API**: `GET /pc/categories/tree`
- **参数**: 无
- **返回**: `CategoryTreeNode[]`

**签名 / Signature**
```python
async def get_pc_category_tree(-) -> Any: ...
```

**返回示例 / Success**
```json
{
  "code": 0,
  "data": "<CategoryTreeNode[] example - see DTO>"
}
```

**错误示例 / Error**
```json
{
  "error": "missing bearer token: call MCP with Authorization: Bearer <PIM JWT>",
  "code": 401
}
```

#### `get_pc_category_dictionary` — Category dictionary.
- **API**: `GET /pc/categories/dictionary`
- **参数**: 无
- **返回**: `CategoryDictionaryItemDto[]`

**签名 / Signature**
```python
async def get_pc_category_dictionary(-) -> Any: ...
```

**返回示例 / Success**
```json
{
  "code": 0,
  "data": "<CategoryDictionaryItemDto[] example - see DTO>"
}
```

**错误示例 / Error**
```json
{
  "error": "missing bearer token: call MCP with Authorization: Bearer <PIM JWT>",
  "code": 401
}
```

#### `get_pc_productivity_dashboard` — Productivity dashboard.
- **API**: `GET /pc/productivity/dashboard?date`
- **参数**: `date,timezone`
- **返回**: `ProductivityDashboardDto`

**签名 / Signature**
```python
async def get_pc_productivity_dashboard(date: str, timezone: str = 'Asia/Shanghai') -> Any: ...
```

**返回示例 / Success**
```json
{
  "code": 0,
  "data": "<ProductivityDashboardDto example - see DTO>"
}
```

**错误示例 / Error**
```json
{
  "error": "missing bearer token: call MCP with Authorization: Bearer <PIM JWT>",
  "code": 401
}
```

#### `get_pc_productivity_range` — Productivity range weekly.
- **API**: `GET /pc/productivity/range?start&end`
- **参数**: `start,end,timezone`
- **返回**: `DailyProductivityDto[]`

**签名 / Signature**
```python
async def get_pc_productivity_range(start: str, end: str, timezone: str = 'Asia/Shanghai') -> Any: ...
```

**返回示例 / Success**
```json
{
  "code": 0,
  "data": "<DailyProductivityDto[] example - see DTO>"
}
```

**错误示例 / Error**
```json
{
  "error": "HTTP 400: time range too large: max span 366 days",
  "details": {
    "code": 400
  },
  "code": 400
}
```

#### `get_classification_rules` — Classification rules.
- **API**: `GET /pc/classification/rules`
- **参数**: 无
- **返回**: `ActivityClassificationRuleDto[]`

**签名 / Signature**
```python
async def get_classification_rules(-) -> Any: ...
```

**返回示例 / Success**
```json
{
  "code": 0,
  "data": "<ActivityClassificationRuleDto[] example - see DTO>"
}
```

**错误示例 / Error**
```json
{
  "error": "missing bearer token: call MCP with Authorization: Bearer <PIM JWT>",
  "code": 401
}
```

#### `get_classification_suggestions` — Suggestions.
- **API**: `GET /pc/classification/suggestions?date`
- **参数**: `date`
- **返回**: `ActivityClassificationSuggestionDto[]`

**签名 / Signature**
```python
async def get_classification_suggestions(date: str) -> Any: ...
```

**返回示例 / Success**
```json
{
  "code": 0,
  "data": "<ActivityClassificationSuggestionDto[] example - see DTO>"
}
```

**错误示例 / Error**
```json
{
  "error": "missing bearer token: call MCP with Authorization: Bearer <PIM JWT>",
  "code": 401
}
```

#### `get_classification_queue` — Label queue.
- **API**: `GET /pc/classification/queue`
- **参数**: `limit,mode`
- **返回**: `ActivityLabelingQueueResponse`

**签名 / Signature**
```python
async def get_classification_queue(limit,mode) -> Any: ...
```

**返回示例 / Success**
```json
{
  "code": 0,
  "data": "<ActivityLabelingQueueResponse example - see DTO>"
}
```

**错误示例 / Error**
```json
{
  "error": "missing bearer token: call MCP with Authorization: Bearer <PIM JWT>",
  "code": 401
}
```

#### `get_classification_project_tags_recent` — Recent tags.
- **API**: `GET /pc/classification/project-tags/recent`
- **参数**: `limit`
- **返回**: `string[]`

**签名 / Signature**
```python
async def get_classification_project_tags_recent(limit) -> Any: ...
```

**返回示例 / Success**
```json
{
  "code": 0,
  "data": "<string[] example - see DTO>"
}
```

**错误示例 / Error**
```json
{
  "error": "missing bearer token: call MCP with Authorization: Bearer <PIM JWT>",
  "code": 401
}
```

#### `get_app_knowledge_apps` — Knowledge apps.
- **API**: `GET /pc/app-knowledge/apps?search`
- **参数**: `search?,page/pageSize`
- **返回**: `AppKnowledgeAppDto[]`

**签名 / Signature**
```python
async def get_app_knowledge_apps(page: int = 1, pageSize: int = 20, q: str) -> Any: ...
```

**返回示例 / Success**
```json
{
  "code": 0,
  "data": "<AppKnowledgeAppDto[] example - see DTO>",
  "page": 1,
  "pageSize": 20,
  "total": 123
}
```

**错误示例 / Error**
```json
{
  "error": "HTTP 400: pageSize must be between 1 and 100",
  "details": {
    "code": 400,
    "message": "pageSize must be between 1 and 100"
  },
  "code": 400
}
```

#### `get_app_knowledge_contexts` — App contexts.
- **API**: `GET /pc/app-knowledge/apps/{appId}/contexts`
- **参数**: `appId`
- **返回**: `AppKnowledgeContextDto[]`

**签名 / Signature**
```python
async def get_app_knowledge_contexts(appId) -> Any: ...
```

**返回示例 / Success**
```json
{
  "code": 0,
  "data": "<AppKnowledgeContextDto[] example - see DTO>"
}
```

**错误示例 / Error**
```json
{
  "error": "missing bearer token: call MCP with Authorization: Bearer <PIM JWT>",
  "code": 401
}
```

#### `get_app_signatures` — App signatures.
- **API**: `GET /pc/app-signatures`
- **参数**: `search?,page/pageSize`
- **返回**: `AppSignatureDto[]`

**签名 / Signature**
```python
async def get_app_signatures(search: Optional[str] = None, page: int = 1, pageSize: int = 50) -> Any: ...
```

**返回示例 / Success**
```json
{
  "code": 0,
  "data": "<AppSignatureDto[] example - see DTO>",
  "page": 1,
  "pageSize": 20,
  "total": 123
}
```

**错误示例 / Error**
```json
{
  "error": "HTTP 400: pageSize must be between 1 and 100",
  "details": {
    "code": 400,
    "message": "pageSize must be between 1 and 100"
  },
  "code": 400
}
```

#### `lookup_app_signature` — Lookup signature.
- **API**: `GET /pc/app-signatures/lookup/{processName}`
- **参数**: `processName`
- **返回**: `AppSignatureDto`

**签名 / Signature**
```python
async def lookup_app_signature(processName) -> Any: ...
```

**返回示例 / Success**
```json
{
  "code": 0,
  "data": "<AppSignatureDto example - see DTO>"
}
```

**错误示例 / Error**
```json
{
  "error": "missing bearer token: call MCP with Authorization: Bearer <PIM JWT>",
  "code": 401
}
```

#### `get_classification_settings` — Settings.
- **API**: `GET /pc/classification/settings`
- **参数**: 无
- **返回**: `ActivityClassificationSettingsDto`

**签名 / Signature**
```python
async def get_classification_settings(-) -> Any: ...
```

**返回示例 / Success**
```json
{
  "code": 0,
  "data": "<ActivityClassificationSettingsDto example - see DTO>"
}
```

**错误示例 / Error**
```json
{
  "error": "missing bearer token: call MCP with Authorization: Bearer <PIM JWT>",
  "code": 401
}
```

### 5.3 Mobile 19

#### `get_mobile_summary` — Mobile summary.
- **API**: `GET /mobile/summary?date`
- **参数**: `date,deviceId?`（业务日固定为 Asia/Shanghai 04:00 起算，不接受 `timezone`）
- **返回**: `MobileUsageSummaryResponse`

**签名 / Signature**
```python
async def get_mobile_summary(date: str, deviceId: str | None = None) -> Any: ...
```

**返回示例 / Success**
```json
{
  "code": 0,
  "data": "<MobileUsageSummaryResponse example - see DTO>"
}
```

**错误示例 / Error**
```json
{
  "error": "missing bearer token: call MCP with Authorization: Bearer <PIM JWT>",
  "code": 401
}
```

#### `get_mobile_timeline` — Mobile timeline.
- **API**: `GET /mobile/timeline?date`
- **参数**: `date,deviceId?,page?,pageSize?,redactUrls`（业务日固定为 Asia/Shanghai 04:00 起算，不接受 `timezone`）
- **返回**: `MobileTimelineResponse`
- **分页**: 单日会话可达数千条，响应为分页结果。`hasMore` / `truncated` 为 true 时
  `sessions` / `items` 只是当前页，需带 `page` 继续翻页才能读完整天；
  `totalCount` 是会话与汇总合并后的总条数，`sessionTotalCount` / `fallbackTotalCount` 为各来源总数。
  `pageSize` 遵循 MCP 全局限定 1–100（省略时由服务端取默认页大小）。

**签名 / Signature**
```python
async def get_mobile_timeline(
    date: str,
    deviceId: str | None = None,
    page: int | None = None,
    pageSize: int | None = None,
    redactUrls: bool = True,
) -> Any: ...
```

**返回示例 / Success**
```json
{
  "code": 0,
  "data": "<MobileTimelineResponse example - see DTO>"
}
```

**错误示例 / Error**
```json
{
  "error": "missing bearer token: call MCP with Authorization: Bearer <PIM JWT>",
  "code": 401
}
```

#### `get_mobile_location_history` — Location history.
- **API**: `GET /mobile/location/history?start&end`
- **参数**: `start,end,maxAccuracyMeters,deviceId?`
- **返回**: `MobileLocationHistoryResponse`

**签名 / Signature**
```python
async def get_mobile_location_history(start: str, end: str) -> Any: ...
```

**返回示例 / Success**
```json
{
  "code": 0,
  "data": "<MobileLocationHistoryResponse example - see DTO>"
}
```

**错误示例 / Error**
```json
{
  "error": "HTTP 400: time range too large: max span 366 days",
  "details": {
    "code": 400
  },
  "code": 400
}
```

#### `get_mobile_location_latest` — Latest point.
- **API**: `GET /mobile/location/history (latest)`
- **参数**: `maxAccuracyMeters,deviceId?`
- **返回**: `MobileLocationPointDto`

**签名 / Signature**
```python
async def get_mobile_location_latest(maxAccuracyMeters,deviceId?) -> Any: ...
```

**返回示例 / Success**
```json
{
  "code": 0,
  "data": "<MobileLocationPointDto example - see DTO>"
}
```

**错误示例 / Error**
```json
{
  "error": "missing bearer token: call MCP with Authorization: Bearer <PIM JWT>",
  "code": 401
}
```

#### `get_mobile_location_tracks` — Tracks.
- **API**: `GET /mobile/location/analytics/tracks`
- **参数**: `start,end,timezone,maxAccuracyMeters`
- **返回**: `MobileLocationTrackDto[]`

**签名 / Signature**
```python
async def get_mobile_location_tracks(start: str, end: str, timezone: str = 'Asia/Shanghai') -> Any: ...
```

**返回示例 / Success**
```json
{
  "code": 0,
  "data": "<MobileLocationTrackDto[] example - see DTO>"
}
```

**错误示例 / Error**
```json
{
  "error": "HTTP 400: time range too large: max span 366 days",
  "details": {
    "code": 400
  },
  "code": 400
}
```

#### `get_mobile_location_overview` — Location overview.
- **API**: `GET /mobile/location/analytics/overview`
- **参数**: `start,end,timezone`
- **返回**: `MobileLocationAnalyticsOverviewResponse`

**签名 / Signature**
```python
async def get_mobile_location_overview(start: str, end: str, timezone: str = 'Asia/Shanghai') -> Any: ...
```

**返回示例 / Success**
```json
{
  "code": 0,
  "data": "<MobileLocationAnalyticsOverviewResponse example - see DTO>"
}
```

**错误示例 / Error**
```json
{
  "error": "HTTP 400: time range too large: max span 366 days",
  "details": {
    "code": 400
  },
  "code": 400
}
```

#### `get_mobile_location_frequent_places` — Frequent places.
- **API**: `GET /mobile/location/analytics/frequent-places`
- **参数**: `start,end,timezone`
- **返回**: `MobileFrequentPlacesResponse`

**签名 / Signature**
```python
async def get_mobile_location_frequent_places(start: str, end: str, timezone: str = 'Asia/Shanghai') -> Any: ...
```

**返回示例 / Success**
```json
{
  "code": 0,
  "data": "<MobileFrequentPlacesResponse example - see DTO>"
}
```

**错误示例 / Error**
```json
{
  "error": "HTTP 400: time range too large: max span 366 days",
  "details": {
    "code": 400
  },
  "code": 400
}
```

#### `get_mobile_location_movement_stats` — Movement stats.
- **API**: `GET /mobile/location/analytics/movement-stats`
- **参数**: `start,end,timezone`
- **返回**: `MobileMovementStatsResponse`

**签名 / Signature**
```python
async def get_mobile_location_movement_stats(start: str, end: str, timezone: str = 'Asia/Shanghai') -> Any: ...
```

**返回示例 / Success**
```json
{
  "code": 0,
  "data": "<MobileMovementStatsResponse example - see DTO>"
}
```

**错误示例 / Error**
```json
{
  "error": "HTTP 400: time range too large: max span 366 days",
  "details": {
    "code": 400
  },
  "code": 400
}
```

#### `get_mobile_quality` — Quality.
- **API**: `GET /mobile/quality?date`
- **参数**: `date,deviceId?`（业务日固定为 Asia/Shanghai 04:00 起算，不接受 `timezone`）
- **返回**: `MobileQualityResponse`

**签名 / Signature**
```python
async def get_mobile_quality(date: str, deviceId: str | None = None) -> Any: ...
```

**返回示例 / Success**
```json
{
  "code": 0,
  "data": "<MobileQualityResponse example - see DTO>"
}
```

**错误示例 / Error**
```json
{
  "error": "missing bearer token: call MCP with Authorization: Bearer <PIM JWT>",
  "code": 401
}
```

#### `get_mobile_analytics_overview` — Analytics overview (weekly core).
- **API**: `GET /mobile/analytics/overview?start&end`
- **参数**: `start,end,timezone`
- **返回**: `MobileAnalyticsOverviewResponse`

**签名 / Signature**
```python
async def get_mobile_analytics_overview(start: str, end: str, timezone: str = 'Asia/Shanghai') -> Any: ...
```

**返回示例 / Success**
```json
{
  "code": 0,
  "data": "<MobileAnalyticsOverviewResponse example - see DTO>"
}
```

**错误示例 / Error**
```json
{
  "error": "HTTP 400: time range too large: max span 366 days",
  "details": {
    "code": 400
  },
  "code": 400
}
```

#### `get_mobile_analytics_heatmap` — Heatmap.
- **API**: `GET /mobile/analytics/heatmap?start&end`
- **参数**: `start,end,timezone`
- **返回**: `MobileHeatmapBucketDto[]`

**签名 / Signature**
```python
async def get_mobile_analytics_heatmap(start: str, end: str, timezone: str = 'Asia/Shanghai') -> Any: ...
```

**返回示例 / Success**
```json
{
  "code": 0,
  "data": "<MobileHeatmapBucketDto[] example - see DTO>"
}
```

**错误示例 / Error**
```json
{
  "error": "HTTP 400: time range too large: max span 366 days",
  "details": {
    "code": 400
  },
  "code": 400
}
```

#### `get_mobile_analytics_charts` — Charts.
- **API**: `GET /mobile/analytics/charts?start&end`
- **参数**: `start,end,timezone`
- **返回**: `MobileAnalyticsChartDto[]`

**签名 / Signature**
```python
async def get_mobile_analytics_charts(start: str, end: str, timezone: str = 'Asia/Shanghai') -> Any: ...
```

**返回示例 / Success**
```json
{
  "code": 0,
  "data": "<MobileAnalyticsChartDto[] example - see DTO>"
}
```

**错误示例 / Error**
```json
{
  "error": "HTTP 400: time range too large: max span 366 days",
  "details": {
    "code": 400
  },
  "code": 400
}
```

#### `get_mobile_timeline_blocks` — Timeline blocks.
- **API**: `GET /mobile/analytics/timeline-blocks?start&end`
- **参数**: `start,end,timezone,page/pageSize`
- **返回**: `MobileTimelineBlockPageDto`

**签名 / Signature**
```python
async def get_mobile_timeline_blocks(start: str, end: str, timezone: str = 'Asia/Shanghai', page: int = 1, pageSize: int = 20) -> Any: ...
```

**返回示例 / Success**
```json
{
  "code": 0,
  "data": "<MobileTimelineBlockPageDto example - see DTO>",
  "page": 1,
  "pageSize": 20,
  "total": 123
}
```

**错误示例 / Error**
```json
{
  "error": "HTTP 400: pageSize must be between 1 and 100",
  "details": {
    "code": 400,
    "message": "pageSize must be between 1 and 100"
  },
  "code": 400
}
```

#### `get_mobile_devices` — Devices simple.
- **API**: `GET /mobile/devices`
- **参数**: 无
- **返回**: `MobileDeviceDto[]`

**签名 / Signature**
```python
async def get_mobile_devices(-) -> Any: ...
```

**返回示例 / Success**
```json
{
  "code": 0,
  "data": "<MobileDeviceDto[] example - see DTO>"
}
```

**错误示例 / Error**
```json
{
  "error": "missing bearer token: call MCP with Authorization: Bearer <PIM JWT>",
  "code": 401
}
```

#### `get_mobile_devices_manage` — Devices manage.
- **API**: `GET /mobile/devices/manage?sortBy`
- **参数**: `sortBy?`
- **返回**: `DeviceListDto[]`

**签名 / Signature**
```python
async def get_mobile_devices_manage(sortBy?) -> Any: ...
```

**返回示例 / Success**
```json
{
  "code": 0,
  "data": "<DeviceListDto[] example - see DTO>"
}
```

**错误示例 / Error**
```json
{
  "error": "missing bearer token: call MCP with Authorization: Bearer <PIM JWT>",
  "code": 401
}
```

#### `get_mobile_apps_catalog_overrides` — Catalog overrides.
- **API**: `GET /mobile/apps/catalog-overrides`
- **参数**: 无
- **返回**: `MobileAppCatalogOverrideDto[]`

**签名 / Signature**
```python
async def get_mobile_apps_catalog_overrides(-) -> Any: ...
```

**返回示例 / Success**
```json
{
  "code": 0,
  "data": "<MobileAppCatalogOverrideDto[] example - see DTO>"
}
```

**错误示例 / Error**
```json
{
  "error": "missing bearer token: call MCP with Authorization: Bearer <PIM JWT>",
  "code": 401
}
```

#### `get_mobile_apps_category_rules` — Category rules.
- **API**: `GET /mobile/apps/category-rules`
- **参数**: 无
- **返回**: `MobileAppCategoryRuleDto[]`

**签名 / Signature**
```python
async def get_mobile_apps_category_rules(-) -> Any: ...
```

**返回示例 / Success**
```json
{
  "code": 0,
  "data": "<MobileAppCategoryRuleDto[] example - see DTO>"
}
```

**错误示例 / Error**
```json
{
  "error": "missing bearer token: call MCP with Authorization: Bearer <PIM JWT>",
  "code": 401
}
```

#### `get_mobile_goals` — Usage goals.
- **API**: `GET /mobile/analytics/goals`
- **参数**: 无
- **返回**: `MobileUsageGoalDto[]`

**签名 / Signature**
```python
async def get_mobile_goals(-) -> Any: ...
```

**返回示例 / Success**
```json
{
  "code": 0,
  "data": "<MobileUsageGoalDto[] example - see DTO>"
}
```

**错误示例 / Error**
```json
{
  "error": "missing bearer token: call MCP with Authorization: Bearer <PIM JWT>",
  "code": 401
}
```

### 5.4 QuickNotes 3

#### `get_quick_notes` — List notes.
- **API**: `GET /quick-notes?status&search&page&pageSize`
- **参数**: `status?,search?,page/pageSize`
- **返回**: `PagedResult<QuickNoteListItemDto>`

**签名 / Signature**
```python
async def get_quick_notes(page: int = 1, pageSize: int = 20, q: str, status?: str) -> Any: ...
```

**返回示例 / Success**
```json
{
  "code": 0,
  "data": "<PagedResult<QuickNoteListItemDto> example - see DTO>",
  "page": 1,
  "pageSize": 20,
  "total": 123
}
```

**错误示例 / Error**
```json
{
  "error": "HTTP 400: pageSize must be between 1 and 100",
  "details": {
    "code": 400,
    "message": "pageSize must be between 1 and 100"
  },
  "code": 400
}
```

#### `get_quick_note` — Single note.
- **API**: `GET /quick-notes/{noteId}`
- **参数**: `noteId`
- **返回**: `QuickNoteDetailDto`

**签名 / Signature**
```python
async def get_quick_note(noteId: str) -> Any: ...
```

**返回示例 / Success**
```json
{
  "code": 0,
  "data": "<QuickNoteDetailDto example - see DTO>"
}
```

**错误示例 / Error**
```json
{
  "error": "HTTP 404: not found",
  "details": {
    "code": 404,
    "message": "not found"
  },
  "code": 404
}
```

#### `get_quick_note_attachment_meta` — Attachment meta only, no binary.
- **API**: `GET /quick-notes/attachments/{attachmentId}/download (meta)`
- **参数**: `attachmentId`
- **返回**: `metadata`

**签名 / Signature**
```python
async def get_quick_note_attachment_meta(attachmentId: str) -> Any: ...
```

**返回示例 / Success**
```json
{
  "code": 0,
  "data": "<metadata example - see DTO>"
}
```

**错误示例 / Error**
```json
{
  "error": "missing bearer token: call MCP with Authorization: Bearer <PIM JWT>",
  "code": 401
}
```

### 5.5 Files 7

#### `get_file_providers` — Providers.
- **API**: `GET /files/providers`
- **参数**: 无
- **返回**: `FileProviderDto[]`

**签名 / Signature**
```python
async def get_file_providers(-) -> Any: ...
```

**返回示例 / Success**
```json
{
  "code": 0,
  "data": "<FileProviderDto[] example - see DTO>"
}
```

**错误示例 / Error**
```json
{
  "error": "missing bearer token: call MCP with Authorization: Bearer <PIM JWT>",
  "code": 401
}
```

#### `get_files` — List files.
- **API**: `GET /files/items?folderId&page&pageSize`
- **参数**: `folderId?,page/pageSize,redactUrls`
- **返回**: `FileListResponse`

**签名 / Signature**
```python
async def get_files(page: int = 1, pageSize: int = 20) -> Any: ...
```

**返回示例 / Success**
```json
{
  "code": 0,
  "data": "<FileListResponse example - see DTO>",
  "page": 1,
  "pageSize": 20,
  "total": 123
}
```

**错误示例 / Error**
```json
{
  "error": "HTTP 400: pageSize must be between 1 and 100",
  "details": {
    "code": 400,
    "message": "pageSize must be between 1 and 100"
  },
  "code": 400
}
```

#### `get_file` — Single file.
- **API**: `GET /files/items/{fileId}`
- **参数**: `fileId`
- **返回**: `FileItemDto`

**签名 / Signature**
```python
async def get_file(fileId: str) -> Any: ...
```

**返回示例 / Success**
```json
{
  "code": 0,
  "data": "<FileItemDto example - see DTO>"
}
```

**错误示例 / Error**
```json
{
  "error": "HTTP 404: not found",
  "details": {
    "code": 404,
    "message": "not found"
  },
  "code": 404
}
```



#### `search_files` — Search files (RAG core).
- **API**: `GET /files/search?q&page&pageSize`
- **参数**: `q,page/pageSize`
- **返回**: `FileSearchResponse`

**签名 / Signature**
```python
async def search_files(page: int = 1, pageSize: int = 20, q: str) -> Any: ...
```

**返回示例 / Success**
```json
{
  "code": 0,
  "data": "<FileSearchResponse example - see DTO>",
  "page": 1,
  "pageSize": 20,
  "total": 123
}
```

**错误示例 / Error**
```json
{
  "error": "HTTP 400: pageSize must be between 1 and 100",
  "details": {
    "code": 400,
    "message": "pageSize must be between 1 and 100"
  },
  "code": 400
}
```

#### `read_file_text` — Read file content as text.
- **API**: `GET /files/items/{fileId}/extracted-text?maxBytes`
- **参数**: `fileId, maxBytes`（默认 65536，封顶 1048576）
- **返回**: `OneDriveTextDto`（`content` / `mimeType` / `size` / `truncated`）

服务端**瞬态下载**后按类型抽取：文本直读 UTF-8；docx / pptx 走内置 zip+XML；
pdf 等在配置 Tika 时增强，未配置返回明确的「不支持」错误。
内容不落盘、不入库、不建索引。敏感路径（`/Secrets/*`、`/Passwords/*`）直接拒绝；
每用户每分钟 30 次限流；调用写审计（只记 item id 与字节数）。

**签名 / Signature**
```python
async def read_file_text(fileId: str, maxBytes: int = 65536) -> Any: ...
```

**返回示例 / Success**
```json
{
  "code": 0,
  "data": {
    "content": "第一段\n第二段",
    "mimeType": "text/plain",
    "size": 2048,
    "truncated": false
  }
}
```

**错误示例 / Error**
```json
{
  "error": "HTTP 403: 敏感路径受保护，不允许该操作",
  "code": 403
}
```

#### `get_file_suggestions` — Suggestions.
- **API**: `GET /files/suggestions`
- **参数**: `page/pageSize`
- **返回**: `FileSuggestion[]`

**签名 / Signature**
```python
async def get_file_suggestions(page: int = 1, pageSize: int = 20) -> Any: ...
```

**返回示例 / Success**
```json
{
  "code": 0,
  "data": "<FileSuggestion[] example - see DTO>",
  "page": 1,
  "pageSize": 20,
  "total": 123
}
```

**错误示例 / Error**
```json
{
  "error": "HTTP 400: pageSize must be between 1 and 100",
  "details": {
    "code": 400,
    "message": "pageSize must be between 1 and 100"
  },
  "code": 400
}
```

#### `get_file_open_link` — Open link (redacted by default).
- **API**: `GET /files/items/{fileId}/open-link`
- **参数**: `fileId`
- **返回**: `{openLink}`

**签名 / Signature**
```python
async def get_file_open_link(fileId: str) -> Any: ...
```

**返回示例 / Success**
```json
{
  "code": 0,
  "data": "<{openLink} example - see DTO>"
}
```

**错误示例 / Error**
```json
{
  "error": "missing bearer token: call MCP with Authorization: Bearer <PIM JWT>",
  "code": 401
}
```

### 5.6 Core/Infra 13

#### `get_today_sections` — Today registry.
- **API**: `GET /today/sections?date`
- **参数**: `date?,timezone`
- **返回**: `TodaySectionRegistryDto`

**签名 / Signature**
```python
async def get_today_sections(date: str, timezone: str = 'Asia/Shanghai') -> Any: ...
```

**返回示例 / Success**
```json
{
  "code": 0,
  "data": "<TodaySectionRegistryDto example - see DTO>"
}
```

**错误示例 / Error**
```json
{
  "error": "missing bearer token: call MCP with Authorization: Bearer <PIM JWT>",
  "code": 401
}
```

#### `get_today_section` — Single section.
- **API**: `GET /today/sections/{sectionId}?date`
- **参数**: `sectionId,date?`
- **返回**: `TodaySectionDto`

**签名 / Signature**
```python
async def get_today_section(date: str) -> Any: ...
```

**返回示例 / Success**
```json
{
  "code": 0,
  "data": "<TodaySectionDto example - see DTO>"
}
```

**错误示例 / Error**
```json
{
  "error": "missing bearer token: call MCP with Authorization: Bearer <PIM JWT>",
  "code": 401
}
```

#### `search_pim` — 全局搜索 / Global search.
- **API**: `GET /api/v1/search?q&scope&match&sort&page&pageSize&noteFields&resultSetRevision`
- **参数**: `q, scope=all|note|task|event, match=all|any, sort=relevance|recent_edited|recent_created, page, pageSize, noteFields, resultSetRevision`。第二页起必须携带第一页返回的 `resultSetRevision`。文件仍使用独立文件搜索工具。
- **返回**: `GlobalSearchResult`，包含统一排序分页结果和领域状态。

**签名 / Signature**
```python
async def search_pim(q,scope=all,match=all,sort=relevance,page=1,pageSize=20,noteFields=None,resultSetRevision=None) -> Any: ...
```

**返回示例 / Success**
```json
{
  "code": 0,
  "data": "<PagedResult<SearchResult> example - see DTO>"
}
```

**错误示例 / Error**
```json
{
  "error": "missing bearer token: call MCP with Authorization: Bearer <PIM JWT>",
  "code": 401
}
```

#### `get_system_status` — System status.
- **API**: `GET /status`
- **参数**: 无
- **返回**: `StatusResponse`

**签名 / Signature**
```python
async def get_system_status(-) -> Any: ...
```

**返回示例 / Success**
```json
{
  "code": 0,
  "data": "<StatusResponse example - see DTO>"
}
```

**错误示例 / Error**
```json
{
  "error": "missing bearer token: call MCP with Authorization: Bearer <PIM JWT>",
  "code": 401
}
```

#### `get_system_health` — Health check.
- **API**: `GET /health`
- **参数**: 无
- **返回**: `{status,timestamp}`

**签名 / Signature**
```python
async def get_system_health(-) -> Any: ...
```

**返回示例 / Success**
```json
{
  "code": 0,
  "data": "<{status,timestamp} example - see DTO>"
}
```

**错误示例 / Error**
```json
{
  "error": "missing bearer token: call MCP with Authorization: Bearer <PIM JWT>",
  "code": 401
}
```

#### `get_status_summary` — Status summary.
- **API**: `GET /status/summary`
- **参数**: 无
- **返回**: `SummaryResponse`

**签名 / Signature**
```python
async def get_status_summary(-) -> Any: ...
```

**返回示例 / Success**
```json
{
  "code": 0,
  "data": "<SummaryResponse example - see DTO>"
}
```

**错误示例 / Error**
```json
{
  "error": "missing bearer token: call MCP with Authorization: Bearer <PIM JWT>",
  "code": 401
}
```

#### `get_ai_requests` — AI requests.
- **API**: `GET /ai/requests?from&to&module&status`
- **参数**: `fromTime,to?,module?,status?,page/pageSize`
- **返回**: `PagedResult<AiRequest>`

**签名 / Signature**
```python
async def get_ai_requests(fromTime: Optional[str] = None, to: Optional[str] = None, module: Optional[str] = None, status: Optional[str] = None, page: int = 1, pageSize: int = 20) -> Any: ...
```

**返回示例 / Success**
```json
{
  "code": 0,
  "data": "<PagedResult<AiRequest> example - see DTO>",
  "page": 1,
  "pageSize": 20,
  "total": 123
}
```

**错误示例 / Error**
```json
{
  "error": "HTTP 400: pageSize must be between 1 and 100",
  "details": {
    "code": 400,
    "message": "pageSize must be between 1 and 100"
  },
  "code": 400
}
```

#### `get_ai_usage_summary` — AI usage summary.
- **API**: `GET /ai/usage/summary?from&to`
- **参数**: `fromTime,to?`
- **返回**: `{totalRequests,tokens,cost}`

**签名 / Signature**
```python
async def get_ai_usage_summary(fromTime: str, to: Optional[str] = None) -> Any: ...
```

**返回示例 / Success**
```json
{
  "code": 0,
  "data": "<{totalRequests,tokens,cost} example - see DTO>"
}
```

**错误示例 / Error**
```json
{
  "error": "missing bearer token: call MCP with Authorization: Bearer <PIM JWT>",
  "code": 401
}
```

#### `get_audit_timeline` — Audit timeline.
- **API**: `GET /operations/audit/{objectType}/{objectId}`
- **参数**: `objectType,objectId`
- **返回**: `AuditVersion[]`

**签名 / Signature**
```python
async def get_audit_timeline(objectType,objectId) -> Any: ...
```

**返回示例 / Success**
```json
{
  "code": 0,
  "data": "<AuditVersion[] example - see DTO>"
}
```

**错误示例 / Error**
```json
{
  "error": "missing bearer token: call MCP with Authorization: Bearer <PIM JWT>",
  "code": 401
}
```

#### `get_audit_export` — Audit export.
- **API**: `GET /operations/audit/export?start&end`
- **参数**: `start,end`
- **返回**: `AuditExport`

**签名 / Signature**
```python
async def get_audit_export(start: str, end: str) -> Any: ...
```

**返回示例 / Success**
```json
{
  "code": 0,
  "data": "<AuditExport example - see DTO>"
}
```

**错误示例 / Error**
```json
{
  "error": "HTTP 400: time range too large: max span 366 days",
  "details": {
    "code": 400
  },
  "code": 400
}
```

#### `get_confirmations_pending` — Pending confirmations.
- **API**: `GET /operations/confirmations/pending`
- **参数**: 无
- **返回**: `OperationConfirmationDto[]`

**签名 / Signature**
```python
async def get_confirmations_pending(-) -> Any: ...
```

**返回示例 / Success**
```json
{
  "code": 0,
  "data": "<OperationConfirmationDto[] example - see DTO>"
}
```

**错误示例 / Error**
```json
{
  "error": "missing bearer token: call MCP with Authorization: Bearer <PIM JWT>",
  "code": 401
}
```

#### `get_endpoints` — Endpoints.
- **API**: `GET /endpoints`
- **参数**: 无
- **返回**: `EndpointDto[]`

**签名 / Signature**
```python
async def get_endpoints(-) -> Any: ...
```

**返回示例 / Success**
```json
{
  "code": 0,
  "data": "<EndpointDto[] example - see DTO>"
}
```

**错误示例 / Error**
```json
{
  "error": "missing bearer token: call MCP with Authorization: Bearer <PIM JWT>",
  "code": 401
}
```

#### `get_version` — Version info.
- **API**: `GET /api/version`
- **参数**: 无
- **返回**: `{version,gitSha,buildTime}`

**签名 / Signature**
```python
async def get_version(-) -> Any: ...
```

**返回示例 / Success**
```json
{
  "code": 0,
  "data": "<{version,gitSha,buildTime} example - see DTO>"
}
```

**错误示例 / Error**
```json
{
  "error": "missing bearer token: call MCP with Authorization: Bearer <PIM JWT>",
  "code": 401
}
```

## 5.7 NativeNotes 8

> 原生笔记是服务器唯一事实源，按 MCP 用户隔离。**8 个读工具默认关闭**；旧客户端缺少对应权限 key 时同样按关闭处理，升级服务端不会自动获得 notes.read。读取 recycled 笔记是允许的，但写入、下载整包与处理都会被拒绝，直到先恢复。

**只读 8**

| 工具 | 方法 + 路径 | 说明 |
|---|---|---|
| `get_native_notes` | `GET /api/v1/native-notes/mcp/notes` | 列表；`status` 仅 `Active` / `Recycled` / `All` |
| `get_native_note` | `GET /api/v1/native-notes/mcp/notes/{noteId}` | 聚合详情（当前版本、冲突候选、处理与回执） |
| `get_native_note_versions` | `GET /api/v1/native-notes/mcp/notes/{noteId}/versions` | 版本与冲突候选 |
| `get_native_note_results` | `GET /api/v1/native-notes/mcp/notes/{noteId}/results` | 外部处理状态与结果工件 |
| `get_native_note_processing` | `GET /api/v1/native-notes/mcp/notes/{noteId}/processing` | 高层处理状态、逻辑步骤 key 与错误 |
| `get_native_note_operation` | `GET /api/v1/native-notes/mcp/notes/{noteId}/operations/{requestId}` | 按 requestId 查询失败/未知/成功 operation |
| `get_native_note_package` | `GET /api/v1/native-notes/mcp/notes/{noteId}/package` | 分段下载 ZIP（单次最多 16 MB base64） |
| `get_native_note_suggestions` | `GET /api/v1/native-notes/mcp/notes/{noteId}/suggestions` | 任务/日程建议 |

**写入 11**

| 工具 | 方法 + 路径 | 说明 |
|---|---|---|
| `upload_native_note_package` | `POST /api/v1/native-notes/mcp/notes/{noteId}/package` | 上传 64 MB 以内 ZIP 包（JSON base64） |
| `promote_native_note_version` | `POST .../{noteId}/promote` | 选择当前材料版本 |
| `cancel_native_note_upload` | `POST .../{noteId}/cancel-upload` | 取消未完成上传 |
| `delete_native_note` | `POST .../{noteId}/recycle` | 移入回收站；停止排队/在途处理 |
| `restore_native_note` | `POST .../{noteId}/restore` | 从回收站恢复；处理保持停止，需手动继续 |
| `start_native_note_processing` | `POST .../{noteId}/processing/start` | 发起高层处理 |
| `retry_native_note_processing` | `POST .../{noteId}/processing/retry` | 按逻辑 `stepKeys` 重试整理步骤；可选 `expectedRevision` 校验笔记快照或 `organization.revision` |
| `adopt_native_note_result` | `POST .../{noteId}/results/{artifactId}/adopt` | 采用结果版本 |
| `extract_native_note_suggestions` | `POST .../{noteId}/suggestions/extractions` | 提取建议 |
| `confirm_native_note_suggestion` | `POST .../{noteId}/suggestions/{suggestionId}/confirm` | 采用建议 |
| `dismiss_native_note_suggestion` | `POST .../{noteId}/suggestions/{suggestionId}/dismiss` | 忽略建议 |

> 原生笔记没有 archive/Archived 状态：文件夹用于日常归档，删除只进回收站。请求体上限：`/mcp` 为 96 MiB（覆盖 64 MB ZIP 的 base64 JSON-RPC），反向代理需同步放宽。整包 ZIP 条目数与 `NativeNotes:MaxFiles` 的默认上限 20,000 对齐，并在逐项解压前拒绝超限包；解压后总字节仍不得超过 64 MiB。所有写操作返回 `operationId`（`nop_...`）；失败/未知结果不猜测成功，可用 `get_native_note_operation` 按 requestId 对账。
>
> **幂等账本边界 / Ledger boundary**：写入 requestId 的身份与输入指纹持久保存在 PostgreSQL，按 owner + requestId 唯一，并由所有 API 实例共享。旧版本创建的身份行继续可读：迁移不删除任何身份、首次写入时间或已有响应体；旧行按新的时间/容量规则参与保留与折叠。
>
> 完整响应体默认保留 1 年或每个 owner 50,000 条，以先到者为准。成功写入的完成事务会在同一 PostgreSQL 事务内折叠超过 365 天或超出最近 50,000 条的响应体；完成或折叠提交时还会在同一事务内写入该 owner 的持久“待发布一级用量”标记。另有后台保留清理服务每 5 分钟扫描一次，每批最多处理 250 个 owner；候选既包含仍有到期完整响应的 owner，也包含尚有待发布标记的 owner。因此，没有后续 MCP 读写的静置账号，以及折叠后已无到期响应的账号，都会继续被重试，直到一级用量发布成功。清理复用每 owner 的 advisory transaction lock 与条件更新，多实例并发安全；单个 owner 失败只记日志并在下一轮重试。这是响应整理，不是身份行删除。折叠只清空 `response_json`，保留去重指纹和首次写入时间；之后重放原 requestId 仍会被判重，但返回 409 且提示原响应已超过保留期/不再保留，绝不会作为新操作执行。Get 返回 `state=succeeded` 和原始 receipt 状态，并说明响应不再可重放。pending/unknown/failed 身份不因时间或数量折叠，继续 fail closed。
>
> 身份总量按 owner 有 200,000 条绝对安全上限（含折叠身份）。达到上限后，新 requestId 会在业务 mutation 开始前以明确错误码 40901 和容量原因拒绝；响应不静默丢弃或降级。已有 requestId 的 replay/Get 不受影响。用量告警分两级：一级在保留完整响应体达到 40,000 条时写 warning 日志并更新 `pim_native_note_mcp_retained_responses` 与 `pim_native_note_mcp_capacity_warnings_total{level="retained_responses"}`；二级在全部身份（含折叠）达到 160,000 条时写 warning 日志、更新 `pim_native_note_mcp_identities` 与 `pim_native_note_mcp_capacity_warnings_total{level="identities"}`，并在受保护的 `GET /api/v1/admin/native-note-mcp-capacity`（admin 角色）返回人工介入提示。两级均不改变写入行为。一级 gauge 在每次成功写入提交后及每次到期/容量折叠提交后，按已提交的完整响应体数重读刷新；重读、gauge 设置与删除待发布标记在同一 per-owner PostgreSQL advisory transaction lock 内完成，因此多实例下较早提交但较晚执行的发布也会读到折叠后的最新计数，不会把 gauge 覆盖回旧值。发布超时或异常时标记保留，后台清理下一轮重试该 owner，即使在重试前账号一直静置且已没有到期响应；失败不会回滚或重复执行已提交的折叠与业务写入，成功重试也不会再次触发两档告警事件。只折叠时一级 gauge 随实际保留数下降，二级身份 gauge 与两档告警事件计数保持。这些 gauge/counter 由受保护的 `/metrics` 暴露（admin JWT 或 `PIM_OPS_KEY`）。
>
> 本切片未包含：笔记正文 create/update、文件夹/标签管理、彻底删除/清空回收站、ASR 片段级重试、按板块采用。

## 5.8 写入工具 60 / Write Tools 60

> 全部写入工具走 HTTP MCP（Phase 3）。每次调用需对应 `write` 权限；关闭时返回 `{"error":"permission denied: <tool>","code":403}`。请求体字段为 JSON；`import_ics`/`upload_*` 为 multipart。

**Calendar 事件 5**

| 工具 | 方法 + 路径 | 主要参数 |
|---|---|---|
| `create_event` | `POST /api/v1/calendar/events` | calendarId,title,dtStart,dtEnd + 可选 description/location/rRule/attendees...；query `clientOperationId`（UUID，幂等重试用） |
| `update_event` | `PATCH /api/v1/calendar/events/{id}` | 仅发送调用方明确提供的稀疏字段；query scope/recurrenceId/originalEventId/clientOperationId/expectedEtag/expectedUpdatedAt。兼容旧 REST PUT |
| `delete_event` | `DELETE /api/v1/calendar/events/{id}` | query scope/recurrenceId/originalEventId/clientOperationId/expectedEtag |
| `restore_event` | `POST /api/v1/calendar/events/{id}/restore` | restoreAsCopy? |
| `batch_delete_events` | `POST /api/v1/calendar/events/batch-delete` | ids[] |

写入 `create_event`/`update_event` 时，`dtStart`/`dtEnd` 必填且必须携带显式 UTC 偏移或 `Z`，例如 `2026-09-01T09:00:00Z` 或 `2026-09-01T17:00:00+08:00`。日期形式、无偏移值和机器本地时间都会被拒绝，工具不会替调用方猜测时区。`timeZoneId` 只接受有效 IANA ID（`UTC`、`GMT`、`Etc/UTC` 或带 `/` 的 IANA ID）；Windows ID 会被拒绝。`create_event` 省略或传 `null` 都表示来源未知；`update_event` 省略表示保留既有来源时区，显式 `null` 才清空为 `unknown`（两者都不表示 UTC）。全天事件的 `allDayStartDate`/`allDayEndDateExclusive` 是唯一日期来源，定时事件必须省略两者。

> Outlook 绑定日历：上述 create/update/delete 会自动走受控写回（服务端判断，不新增工具）。写回结果带 `outlookEtag`、`clientOperationId`、`requiresConfirmation`、`undoAvailable` 与 `userMessage`；MCP 响应会移除 Outlook/Graph event ID、calendar binding ID 和 change key，保留 ETag 与可操作回执。`details.data` 保留相同的业务回执结构，敏感 provider 标识同样会被移除。同一 `clientOperationId` 重放幂等，内容不一致返回 409；调用方省略 operation ID 时，MCP 使用 JSON-RPC request ID 派生 stable ID，同 request ID 的协议重投重用该账本项，不同 request ID 保持为新操作；应用层另起一次工具调用重试时须传回原 ID。ETag 冲突返回 409 + `latestEvent`/`latestEtag`/`noChangesApplied`，不会静默覆盖。DELETE 成功也返回 `OutlookWriteResult`（含 `undoAvailable`、`clientOperationId`、`userMessage`、`noChangesApplied` 和按 scope 生成的提示），不再只返回字符串。MCP `tools/call` 会同时把这些可操作字段平铺到结果顶层，并提供 `outlookSyncBatchId`。重复事件 `scope=this` 会先解析并写入具体的 Graph occurrence/exception，找不到时拒绝请求，绝不回退到系列主事件；`originalEventId` 只允许用于展开 occurrence，服务端会校验它与 URL eventId、系列主事件和 recurrenceId 的对应关系，不一致返回 400，绝不写到另一条日程。单次删除不提供自动撤销；携带 RRule 的创建按 Graph 实际类型落为 seriesMaster，撤销时删除整个系列。撤销普通创建/更新/删除使用 `POST /api/v1/calendar/outlook/events/{clientOperationId}/undo`（API JWT）。`batch_delete_events` 仍只支持本地日程。

> 失败按 Graph 状态分类，不再把所有错误都伪装成 provider unavailable：400/403/404 返回 400/403/404 的脱敏结构化回执（`GRAPH_BAD_REQUEST` / `GRAPH_FORBIDDEN` / `GRAPH_EVENT_NOT_FOUND`，`noChangesApplied=true`，不提供同 ID 重试指引）；409/412 返回 409 + 最新远端快照；429/5xx/网络/超时返回结构化 502（`noChangesApplied=false`，保留 `clientOperationId` 并提示同 ID 重试）。超时与调用方取消分开处理：超时返回 `PROVIDER_TIMEOUT`（`unknown`，可同 ID 重试或先核对），调用方取消只落账本后中止请求。若进程在 create/update 的 Graph 成功与本地提交之间中断，返回 `OPERATION_OUTCOME_UNKNOWN`（`unknown`，`noChangesApplied=false`，提示先到 Outlook 核对，不会盲目重放），不会落到丢失重试 ID 的通用 500。单次重复日程的 synthetic occurrence 预检若收到 malformed/partial 2xx（非法 JSON、缺字段、非法日期等），返回结构化 502 `GRAPH_INVALID_RESPONSE`（`noChangesApplied=true`），创建 failed batch 与 operation，且不写系列主事件。DELETE 不同：Graph DELETE 成功后，任何本地读库、occurrence 查找、构造、映射或保存失败都会收敛为 `LOCAL_STATE_PENDING`（`failed`，`noChangesApplied=false`）；同一 `clientOperationId` 重试只补做本地状态收敛，直接复用持久化的远端删除目标，不会再次调用 Graph DELETE。

**Calendar 任务 14**

| 工具 | 方法 + 路径 | 主要参数 |
|---|---|---|
| `create_task` | `POST /api/v1/calendar/tasks` | title + priority/calendarId/due/status... |
| `update_task` | `PUT /api/v1/calendar/tasks/{id}` | 同 create 字段 |
| `delete_task` | `DELETE /api/v1/calendar/tasks/{id}` | — |
| `restore_task` | `POST /api/v1/calendar/tasks/{id}/restore` | restoreAsCopy? |
| `move_task` | `POST /api/v1/calendar/tasks/{id}/move` | scheduledStart/duration("01:30:00")/newSortOrder/plannedEnd |
| `plan_task` | `POST /api/v1/calendar/tasks/{id}/plan` | plannedStart, plannedEnd?, estimatedDuration? |
| `create_task_segment` | `POST /api/v1/calendar/tasks/{id}/segments` | startsAt,endsAt,status,source |
| `delete_task_segment` | `DELETE /api/v1/calendar/tasks/{taskId}/segments/{segmentId}` | — |
| `add_task_checklist_item` | `POST /api/v1/calendar/tasks/{id}/checklist` | title, sortOrder? |
| `batch_delete_tasks` | `POST /api/v1/calendar/tasks/batch-delete` | ids[] |
| `batch_update_tasks` | `POST /api/v1/calendar/tasks/batch-update` | ids[] + status?/priority?/calendarId?（至少一个） |
| `create_task_book` | `POST /api/v1/calendar/task-books` | name, domainProjectId?/kind?/status? |
| `create_project` | `POST /api/v1/calendar/projects` | name, description?/status? |
| `schedule_tasks` | `POST /api/v1/calendar/schedule` | taskIds[] |

**Calendar 提醒 3**

| 工具 | 方法 + 路径 | 主要参数 |
|---|---|---|
| `create_reminder` | `POST /api/v1/calendar/reminders` | relatedObjectType,relatedObjectId,title,scheduledAt |
| `snooze_reminder` | `POST /api/v1/calendar/reminders/{id}/snooze` | query scheduledAt?（缺省 +15min） |
| `dismiss_reminder` | `POST /api/v1/calendar/reminders/{id}/dismiss` | — |

**Calendar 习惯 2**

| 工具 | 方法 + 路径 | 主要参数 |
|---|---|---|
| `create_habit` | `POST /api/v1/calendar/habits` | title, cadence?/status?/ruleJson? |
| `create_habit_occurrence` | `POST /api/v1/calendar/habits/{id}/occurrences` | startsAt,endsAt,status?/source? |

**Calendar 日历/导入 6**

| 工具 | 方法 + 路径 | 主要参数 |
|---|---|---|
| `create_availability_window` | `POST /api/v1/calendar/availability` | title,startsAt,endsAt,kind?/source? |
| `import_ics` | `POST /api/v1/calendar/import-ics` (multipart) | icsContent(文本), calendarId? |
| `create_calendar` | `POST /api/v1/calendar/calendars` | name,color?/kind? |
| `update_calendar` | `PUT /api/v1/calendar/calendars/{id}` | name,color?/kind? |
| `delete_calendar` | `DELETE /api/v1/calendar/calendars/{id}` | — |
| `restore_calendar` | `POST /api/v1/calendar/calendars/{id}/restore` | — |

**QuickNotes 8**

| 工具 | 方法 + 路径 | 主要参数 |
|---|---|---|
| `create_quick_note` | `POST /api/v1/quick-notes` | contentMarkdown, source?/attachmentIds? |
| `update_quick_note` | `PUT /api/v1/quick-notes/{id}` | contentMarkdown/status/attachmentIds |
| `delete_quick_note` | `DELETE /api/v1/quick-notes/{id}` | — |
| `archive_quick_note` | `POST /api/v1/quick-notes/{id}/archive` | — |
| `restore_quick_note` | `POST /api/v1/quick-notes/{id}/restore` | status? |
| `process_quick_note` | `POST /api/v1/quick-notes/{id}/process` | — |
| `upload_quick_note_attachment` | `POST /api/v1/quick-notes/attachments` (multipart) | fileContentBase64, fileName |
| `delete_quick_note_attachment` | `DELETE /api/v1/quick-notes/attachments/{id}` | — |

**Files 5**

| 工具 | 方法 + 路径 | 主要参数 |
|---|---|---|
| `upload_file` | `POST /api/v1/files/items/upload` (multipart) | providerId, path, fileContentBase64, fileName |
| `move_file` | `POST /api/v1/files/items/{id}/move` | destinationPath |
| `rename_file` | `POST /api/v1/files/items/{id}/rename` | name |
| `delete_file` | `DELETE /api/v1/files/items/{id}` | — |
| `restore_file` | `POST /api/v1/files/items/{id}/restore` | —（仅当文件仍在 OneDrive 时可恢复） |

**PcTracker 分类 4**

| 工具 | 方法 + 路径 | 主要参数 |
|---|---|---|
| `create_category` | `POST /api/v1/pc/app-category-rules` | appPattern, categoryName, color, priority |
| `update_categories_order` | `PUT /api/v1/pc/categories/reorder` | items:[{id,parentId?,sortOrder}] |
| `delete_category` | `DELETE /api/v1/pc/categories/{id}` | — |
| `seed_categories` | `POST /api/v1/pc/categories/seed` | — |

> 注：#414 已裁决并消除 `/api/v1/pc/categories` 的双注册路由歧义：`POST /api/v1/pc/categories` 为唯一的树形分类保存入口（模型 `CategorySaveRequest`，包含 id/parentId/name/color/icon/productivity/sortOrder；树读取走 `/api/v1/pc/categories/tree`），不可与应用分类规则混淆。扁平「应用模式→分类规则」保存已迁移至独立路径 `POST /api/v1/pc/app-category-rules`（模型 `SaveCategoryRequest`，包含 appPattern/categoryName/color/priority）。真实生效的 C# MCP 工具 `create_category`（见 `src/modules/Pim.Module.Mcp`）正是调用 `POST /api/v1/pc/app-category-rules` 保存应用分类规则。Python MCP 脚本（`scripts/mcp/pim_mcp_server.py`）已废弃且未在线上部署。

**Mobile 目标 2**

| 工具 | 方法 + 路径 | 主要参数 |
|---|---|---|
| `create_mobile_goal` | `POST /api/v1/mobile/analytics/goals` | limitSeconds + scope?/packageName?/label? |
| `delete_mobile_goal` | `DELETE /api/v1/mobile/analytics/goals/{goalId}` | — |

## 6. HTTP 接入与 Token / HTTP Access & Tokens

### 权限模型 / Permissions
- 按**客户端连接**授权：一个客户端 = 一把 Token = 一套权限。
- 默认模板：新建客户端「普通读取开启 / 原生笔记读取关闭 / 写入全关」。缺失的权限 key 按工具自身默认值处理，不会把新工具自动放行给旧客户端。
- 粒度：读取 107 项 + 写入 60 项均可独立开关（WebUI 设置 → MCP 管理）。
- 保存即生效（每次调用实时经 `/verify` 校验，无需重启 MCP server）。
- **写越权防护**：`/verify` 签发的短时 JWT（2 分钟）带 `mcp_tool` 声明，Pim.Api 中间件按工具端点限定用途：
  - 写工具 JWT 只能调用该工具对应的 REST 端点；
  - 读工具 JWT 只允许 `GET /api/*`（含根 `/health`）与只读 POST 白名单（data-center query/preview、回收站 restore-preview、`/schedule` 预览），禁止任何写端点（含 `data-center/batch/execute` 等高危未映射端点）；
  - 未知/伪造工具名直接 403。
  - 注：`POST /api/v1/calendar/schedule` 为读预览与排程共用的只读端点（`GeneratePlansAsync` 不落库），故读/写 JWT 均可触达；如需真正的排程持久化，需拆分为独立写端点。

### 生命周期 / Token lifecycle
1. WebUI 设置 → MCP 管理 → 新建客户端（如 "Hermes"）。
2. 生成 Token：`pim_mcp_` + 48 位 URL 安全随机串，**只显示一次**，可复制。
3. AI 客户端配置 `Authorization: Bearer <pim_mcp_...>`。
4. 调用：MCP server → `POST /api/v1/mcp/verify`（校验 Token + 工具权限 + 记活跃/审计）→ 放行则用短时用户 JWT 调 REST。
5. 吊销：WebUI 立即失效；吊销后不可再验（401）。

### 错误语义 / Errors
> HTTP 状态码与业务码一致给出：401 对应业务码 `40101`，403 对应 `40301`（响应体 `{code, message, data}`）。

| 场景 | HTTP 状态 | 业务码 |
|---|---|---|
| 无 Token | 401 | 40101 missing bearer token |
| 错 Token / 已吊销 | 401 | 40101 invalid or revoked token |
| 写权限关闭 | 403 | 40301 `permission denied: <tool>` |
| 读取权限关闭 | 403 | 40301 `permission denied: <tool>` |

### 生产部署 / Production deployment

> 目标形态：`https://home.hsww.party:15858/mcp`（OpenResty 反代）→ **Pim.Api 进程内 MCP 端点**
> （无独立 Python 进程 / systemd 单元 / 8080 端口）。模板见 `scripts/mcp/deploy/openresty-mcp.conf`；
> `scripts/mcp/deploy/pim-mcp.service` 与 `deploy/README.md` 已废弃（Python 服务退役）。

1. **Pim.Api 启动即自带 `/mcp`**（`MCP:Enabled` 默认开）：
   - 端点行为：GET = SSE 事件流、POST = JSON-RPC（协议协商支持 2025-03-26）；`/mcp/` 尾斜杠
     由应用层 308 归正（保留方法与 body，301 会把 POST 改写为 GET）。
   - 无需再部署 Python 进程；`POST /api/v1/mcp/verify` 保留为内网管理用途（WebUI 权限编辑），
     MCP 调用链路进程内直通业务服务。

2. **OpenResty 增加 `/mcp` location**（模板 `scripts/mcp/deploy/openresty-mcp.conf`）：
   ```nginx
   location = /mcp {
       proxy_pass http://127.0.0.1:5858;   # Pim.Api 内网端口（按部署现状调整）
       proxy_http_version 1.1;
       proxy_set_header Host $host;
       proxy_read_timeout 300s;
       proxy_send_timeout 300s;
       client_max_body_size 100m;  # /mcp 请求体上限 96 MiB（64 MB ZIP 的 base64 JSON-RPC）
       # allow <可信 AI 客户端 IP 段>;  deny all;   # 建议限制访问来源
   }
   ```
   `location = /mcp` 为精确匹配，天然优先于 SPA 兜底 `location ^~ /`；若改用前缀
   形式（`location ^~ /mcp/`）**必须放在 `location ^~ /` 之前**，否则 /mcp 请求会被
   兜底转发到 PIM 容器（表现：GET 返回 index.html、POST 返回 `405 allow: GET, HEAD`）。
   客户端若误带尾斜杠 `/mcp/`，应用层已 308 归正；nginx 侧也可加 `location = /mcp/ { return 308 /mcp; }`。
   模板已含 `proxy_buffering off;`（SSE 事件流防攒批延迟）。
   MCP 的 Streamable HTTP 协议要求 `POST` + `Accept: application/json, text/event-stream`。

3. **部署后验证**（在能访问生产环境的机器上）：
   ```bash
   # 无 token GET：应 401 JSON，而不是 200 text/html SPA 页面
   curl -k https://home.hsww.party:15858/mcp
   # initialize（带 pim_mcp_* token，WebUI 设置 -> MCP 管理 生成）：
   curl -k -X POST https://home.hsww.party:15858/mcp \
     -H "Content-Type: application/json" \
     -H "Accept: application/json, text/event-stream" \
     -H "Authorization: Bearer pim_mcp_<token>" \
     -d '{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-03-26","capabilities":{},"clientInfo":{"name":"verify","version":"1.0"}}}'
   ```
   期望：`jsonrpc/result/serverInfo` 的 JSON-RPC 响应；`tools/list` 返回 167 个工具。

### 管理 API / Management API
| 端点 | 方法 | 说明 |
|---|---|---|
| `/api/v1/mcp/clients` | GET | 客户端列表（在线状态/调用次数/最近工具） |
| `/api/v1/mcp/clients` | POST | 新建客户端 → 返回一次性 Token |
| `/api/v1/mcp/clients/{id}` | PUT | 改名/改权限 |
| `/api/v1/mcp/clients/{id}/revoke` | POST | 吊销 Token |
| `/api/v1/mcp/clients/{id}` | DELETE | 删除客户端 |
| `/api/v1/mcp/catalog` | GET | 工具目录（读 107 + 写 60，含各工具 defaultEnabled，供权限页渲染） |
| `/api/v1/mcp/verify` | POST | 内部：Token 校验 + 权限鉴权 + 发短时 JWT（仅 MCP server 内网调用） |

## 7. 典型调用流 / Recipes

### 6.1 今天有啥事 / What's today (4 steps)
```json
[
  {
    "tool": "get_today_sections",
    "arguments": {
      "date": "2026-08-31"
    }
  },
  {
    "tool": "get_calendar_layers",
    "arguments": {
      "start": "2026-08-31T00:00:00Z",
      "end": "2026-08-31T16:00:00Z",
      "layers": "all",
      "timezone": "Asia/Shanghai"
    }
  },
  {
    "tool": "get_tasks",
    "arguments": {
      "status": "pending",
      "pageSize": 20
    }
  },
  {
    "tool": "get_reminders",
    "arguments": {
      "start": "2026-08-31T00:00:00Z",
      "end": "2026-08-31T16:00:00Z"
    }
  }
]
```

### 6.2 这周效率咋样 / Weekly efficiency (4 steps)
```json
[
  {
    "tool": "get_pc_productivity_range",
    "arguments": {
      "start": "2026-08-24T16:00:00Z",
      "end": "2026-08-31T16:00:00Z",
      "timezone": "Asia/Shanghai"
    }
  },
  {
    "tool": "get_pc_focus_blocks",
    "arguments": {
      "start": "2026-08-24T16:00:00Z",
      "end": "2026-08-31T16:00:00Z",
      "timezone": "Asia/Shanghai"
    }
  },
  {
    "tool": "get_pc_category_distribution",
    "arguments": {
      "start": "2026-08-24T16:00:00Z",
      "end": "2026-08-31T16:00:00Z",
      "timezone": "Asia/Shanghai"
    }
  },
  {
    "tool": "get_mobile_analytics_overview",
    "arguments": {
      "start": "2026-08-24T16:00:00Z",
      "end": "2026-08-31T16:00:00Z",
      "timezone": "Asia/Shanghai"
    }
  }
]
```

### 6.3 人在哪，在干啥 / Where & what (4 steps)
```json
[
  {
    "tool": "get_mobile_location_latest",
    "arguments": {
      "maxAccuracyMeters": 50
    }
  },
  {
    "tool": "get_mobile_timeline",
    "arguments": {
      "date": "2026-08-31",
      "timezone": "Asia/Shanghai"
    }
  },
  {
    "tool": "get_mobile_quality",
    "arguments": {
      "date": "2026-08-31",
      "timezone": "Asia/Shanghai"
    }
  },
  {
    "tool": "get_pc_timeline_v2",
    "arguments": {
      "date": "2026-08-31",
      "timezone": "Asia/Shanghai"
    }
  }
]
```

### 6.4 找个文件/笔记 / Find note/file (3 steps)
```json
[
  {
    "tool": "search_pim",
    "arguments": {
      "q": "Q3 计划",
      "scope": "note",
      "pageSize": 10
    }
  },
  {
    "tool": "search_files",
    "arguments": {
      "q": "Q3 计划",
      "pageSize": 10
    }
  },
  {
    "tool": "get_quick_notes",
    "arguments": {
      "search": "Q3",
      "pageSize": 10
    }
  }
]
```

## 8. 脱敏与隐私 / Redaction

- 仅脱敏 `url`/`link`/`href`：`redactUrls=true`（默认）时，任何 key 含 `url`/`link`/`href` 的字段（`url`, `onlineMeetingUrl`, `openLink`, `externalLink`, `href`）值被替换为 `sha256(url)[0:12]`，字段改名为 `urlHash`/`xxxUrlHash`/`hrefHash`，原文不返回。（按工单 C7 扩展 `link/href` 以防 `openLink` 泄露）
- `title`/`description`/`location` 保留原文。
- MCP 侧后处理，不改 DB。
- `redactUrls=false` 返回原文（仍需登录，审计留痕）。何时用 `false`：Agent 需点击原文链接时，显式传 `redactUrls=false`。

```json
{
  "input": {
    "url": "https://example.com/page?a=1",
    "title": "My Page"
  },
  "redactUrls_true_example": {
    "urlHash": "74e432cd3d91",
    "title": "My Page"
  },
  "redactUrls_false": {
    "url": "https://example.com/page?a=1",
    "title": "MyPage"
  }
}
```

**示例 / Example**
```json
{
  "redactUrls": true,
  "in": {
    "url": "https://example.com/secret?token=abc",
    "title": "Secret Doc"
  },
  "out": {
    "urlHash": "62611908c0cf",
    "title": "Secret Doc"
  }
}
```
```json
{
  "redactUrls": false,
  "in": {
    "url": "https://example.com/secret?token=abc"
  },
  "out": {
    "url": "https://example.com/secret?token=abc"
  }
}
```

## 9. 限流与分页 / Pagination & Limits

- `page>=1`, `1<=pageSize<=100` 默认 20，`pageSize>100` 返回 400。
- `max_items` MCP 熔断：单工具最多 100 条，超限提示 `nextPage`。
- 超大 `>50KB` 截断：返回 `{"truncated":true,"nextPage":2,"_note":"response >50KB..."}`，客户端用 `nextPage` 继续。
- 时间最大跨度 366 天，超限 400。时区默认 `Asia/Shanghai`，聚合内部按此切天。

```json
{
  "error": "pageSize must be between 1 and 100",
  "code": 400
}
```
```json
{
  "code": 0,
  "data": {
    "items": [
      "...100 items..."
    ],
    "page": 1,
    "pageSize": 100,
    "total": 250
  },
  "truncated": true,
  "nextPage": 2,
  "_note": "response >50KB"
}
```

## 10. 常见问题 / FAQ

**Q: stdio 模式如何传 token？ / How to pass token in stdio?**
A: 设环境变量 `PIM_ACCESS_TOKEN=<jwt>`（也支持 `PIM_TOKEN`/`MCP_BEARER_TOKEN`），或在 HTTP 模式下带 `Authorization` 头。

**Q: token 过期怎么办？ / Token expired?**
A: 重新 `POST /api/v1/auth/login` 拿新 `accessToken`，更新环境变量或请求头后重试。stdio 长驻进程建议：① 设置 `PIM_TOKEN_FILE` 指向外部刷新的 `.token` 文件（MCP 按 mtime 热重载），或 ② 设置 `PIM_REFRESH_TOKEN` 让 MCP 在 401 时自动刷新；HTTP 模式每次请求带新头即可。

**Q: get_event_by_id 找不到？ / Event not found?**
A: 事件可能被软删除进回收站，用 `get_recycle_bin(type='event')` 或扩大时间范围 `start/end` 后 `get_events` 搜索。

**Q: 返回被截断 / Truncated?**
A: `>50KB` 自动加 `truncated`，用 `nextPage` 分页继续。或缩小时间范围、加 `calendarId` 过滤。

**Q: 需要写入怎么办？ / Need writes?**
A: 已支持：HTTP 模式（v3）提供 60 个写入工具（`create_*`/`update_*`/`delete_*` 等），需在 WebUI 设置 → MCP 管理 → 客户端权限中开启对应写权限；stdio 模式仍为只读（v2 兼容）。

**Q: 时区跨天不准？ / Timezone day cut?**
A: 所有聚合按 `timezone` 切天，默认为 `Asia/Shanghai`。传入 `timezone=UTC` 可按 UTC 切天。

## 11. 变更日志 / Changelog

| 版本 | 日期 | 变更 |
|---|---|---|
| v1.0 | 2026-08-15 | 24 工具：`PcTracker 16 + Mobile 位置 4 + Today/Search/Status 4` |
| v2.0 | 2026-08-31 | 当时新增 77 工具 → 101 工具闭环：`Calendar 31 + PcTracker +11 + Mobile +14 + QuickNotes 3 + Files 8 + Core/Infra +10`，兼容 v1，写入 0 |
| v3.0 | 2026-09-01 | 当时新增写入 50 工具 + HTTP（Streamable HTTP）多客户端 + 客户端级 Token 鉴权 + 工具级权限（当时读 101/写 50；当前 .NET 为 99/49）+ WebUI MCP 管理页；stdio 模式兼容 v2 |
| v4.0 | 2026-09-01 | MCP Server 集成进 Pim.Api（.NET 8）进程内：`/mcp` Streamable HTTP + `--mcp-stdio`；当时为 151 工具契约，后续 J05/REQ-6 调整后当前 .NET 为 148（99 读 / 49 写）、退役 Python 基准为 147（98 读 / 49 写，缺 `get_mobile_liveness_summary`），不声称两者等价；Python 独立服务退役（源码保留作行为基准） |
| v3.1 | 2026-09-01 | 修复 mcp>=2.0 兼容（构造参数/HTTP app/请求头获取适配，--check/stdio/HTTP 三种模式可用，issue #179）+ 生产部署模板（systemd + OpenResty `/mcp` 反代，issue #178）|
| v5.0 | 2026-09-20 | 文件模块 v2（P4）：新增 `read_file_text`（元数据搜索之外的内容级读取，交 Hermes 现取现抽）；退役 `get_file_versions`/`get_file_trash`/`index_file`（WebDAV 与内容索引线随 OneDrive 切换取消）→ 149 工具（读 100 / 写 49）；Python 参考服务同步 |
| v5.1 | 2026-11-23 | MCP 参数统一为 camelCase；`task_id`/`file_id`/`from_time` 等旧名保留为 `deprecated` 兼容别名，双写法冲突值返回 400；`required` 仅声明 camelCase（WO-R01-CAMEL / #460） |
| v5.2 | 2026-11-25 | R01 收口：移除 14 个 snake_case 兼容别名（`report_id`、`task_id`、`event_id`、`habit_id`、`calendar_id`、`note_id`、`attachment_id`、`file_id`、`from_time`）；旧名在鉴权与分发前直接返回 400 并给出 camelCase 替代名，契约不再声明旧属性 |
| v5.3 | 2026-11-26 | J05：移除旧 AI 网关 `get_ai_status` 读工具（`GET /ai/status`），.NET 工具总数 149 → 148（读 100 → 99 / 写 49）；Python 参考服务同步移除该工具后为 147（读 98 / 写 49，仍少 `get_mobile_liveness_summary`），契约同步 .NET 148 |
| v6.0 | 2026-11-27 | R05 原生笔记 MCP 切片：167 工具（读 107 / 写 60）；原生笔记读权限默认关闭且旧客户端缺失 key 不放行；GET 路由按工具逐条绑定；回收站替代 archive；处理停止/恢复后手动继续；失败/未知 operation 可按 requestId 对账；`/mcp` 请求体上限 96 MiB |
| v6.1 | 2026-12-02 | R05-AC05 容量收口：完整响应体按 1 年或每 owner 50,000 条先到折叠；身份总量 200,000 条绝对上限；保留完整身份 40,000 条一级预警、全部身份 160,000 条二级预警；新增受保护的原生笔记 MCP 容量管理入口 |

---

**维护 / Maintenance**
- 代码：`scripts/mcp/pim_mcp_server.py`（主）+ 生产镜像 `/root/.hermes/scripts/pim_mcp_server.py`
- 后端：`Pim.Module.Mcp`（`mcp_clients` 表 + 管理/verify API），迁移 `AddMcpClients`。
- 测试：`dotnet test Pim.sln`；`python3 -m pytest scripts/mcp/test_pim_mcp_server.py`；`python3 scripts/mcp/pim_mcp_server.py --check`；HTTP 冒烟 `python3 scripts/mcp/integration_http_smoke.py`；MCP 冒烟：带真实 token 调用 §7 四流。
