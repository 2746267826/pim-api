# PIM MCP Server 生产部署（HTTP / Streamable HTTP）

> ⚠️ **已废弃（2026-09-01）**：MCP Server 已集成进 Pim.Api（.NET 8）进程内，
> `/mcp` Streamable HTTP 端点随 API 直接对外，**不再需要 Python 进程 / systemd 单元**。
> 仅 `openresty-mcp.conf` 仍需使用（`proxy_pass` 已指向 Pim.Api，不再指向 8080）。
> 本 README 保留作历史参考。

## 前置条件

- 仓库 master 已包含 `scripts/mcp/pim_mcp_server.py`（v3，当前 147 工具；已退役）。
- 生产机 Python >= 3.10，安装依赖：
  ```bash
  # SDK 1.x
  python3 -m pip install 'mcp==1.*' httpx uvicorn
  # SDK 2.x
  python3 -m pip install 'mcp>=2,<3' httpx2 uvicorn
  ```
- 自检（部署前必跑）：
  ```bash
  python3 scripts/mcp/pim_mcp_server.py --check
  # 期望输出: OK tools read=111 write=74 total=185
  ```

## 独立包的工具参数

历史独立包的 HTTP 与 stdio 客户端通过 `tools/list` 获取 camelCase 参数。

| 工具 | 参数 | 必填 |
|---|---|---|
| `get_task_segments`、`get_task_by_id`、`get_task_checklist` | `taskId` | 是 |
| `get_file`、`read_file_text`、`get_file_open_link` | `fileId` | 是 |
| `get_event_by_id` | `eventId` | 是 |
| `get_calendar_by_id` | `calendarId` | 是 |
| `get_habit_occurrences` | `habitId`、`start`、`end` | 是 |
| `get_quick_note` | `noteId` | 是 |
| `get_quick_note_attachment_meta` | `attachmentId` | 是 |
| `get_report` | `reportId` | 是 |
| `get_ai_requests` | `fromTime` | 否 |
| `get_ai_usage_summary` | `fromTime` | 是 |

使用旧名时，`tools/call` 返回 `isError: true`。`structuredContent` 和文本内容都包含 `code: 400`、`parameter`、`replacement` 与服务端生成的 `requestId`。服务器在分派业务 REST 前拒绝请求。将 `parameter` 指定的键替换为 `replacement`，保留原值和其他参数即可重试。例如旧任务参数 `task_id` 的替换键是 `taskId`。

## 1. systemd 单元

```bash
sudo cp scripts/mcp/deploy/pim-mcp.service /etc/systemd/system/
# 按实际环境修改 User/Group/WorkingDirectory/ExecStart
sudo systemctl daemon-reload
sudo systemctl enable --now pim-mcp
systemctl status pim-mcp
```

## 2. OpenResty 反代

把 `openresty-mcp.conf` 的 `location = /mcp` 加入生产站点 `pim.conf`（端口 15858）
的 server 块（1panel 场景用 `include proxy/mcp.conf;`）。**不要删掉/覆盖
`proxy/root.conf` 的 SPA 兜底**，`location = /mcp` 精确匹配天然优先于 `location ^~ /`。

```bash
nginx -t && nginx -s reload
```

## 3. 部署后验证

```bash
# 1) 未带 token 的 GET：应 401 JSON（而不是 200 text/html SPA 页面）
curl -k https://home.hsww.party:15858/mcp
# 期望: {"code":40101,"message":"missing bearer token",...}（HTTP 401）

# 2) MCP initialize（带 pim_mcp_* token，WebUI 设置 -> MCP 管理 生成）
curl -k -X POST https://home.hsww.party:15858/mcp \
  -H "Content-Type: application/json" \
  -H "Accept: application/json, text/event-stream" \
  -H "Authorization: Bearer pim_mcp_<token>" \
  -d '{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-03-26","capabilities":{},"clientInfo":{"name":"verify","version":"1.0"}}}'
# 期望: JSON-RPC 响应（jsonrpc/result/serverInfo），不再是 405

# 3) 工具清单
curl -k -X POST https://home.hsww.party:15858/mcp \
  -H "Content-Type: application/json" \
  -H "Accept: application/json, text/event-stream" \
  -H "Authorization: Bearer pim_mcp_<token>" \
  -d '{"jsonrpc":"2.0","id":2,"method":"tools/list","params":{}}'
# 期望: 167 个工具（当前 .NET 契约；退役 Python 基准为 147）
```

## 回滚

- 停掉 MCP server：`sudo systemctl disable --now pim-mcp`。
- 移除反代片段并 reload：`nginx -t && nginx -s reload`（/mcp 将回到 SPA 兜底，
  即修复前行为，不影响 PIM 主站）。
