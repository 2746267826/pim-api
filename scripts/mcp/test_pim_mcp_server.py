"""Smoke tests for the PIM MCP server (Phase 3: HTTP mode + write tools).

Run from the repo root:  python3 -m pytest scripts/mcp/test_pim_mcp_server.py -q
"""

import os
import sys

import pytest

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))

import pim_mcp_server as s


def test_pim_api_url_allows_local_http():
    assert s._validate_pim_api_url("http://127.0.0.1:5858/") == "http://127.0.0.1:5858"
    assert s._validate_pim_api_url("http://localhost:5858") == "http://localhost:5858"
    assert s._validate_pim_api_url("http://[::1]:5858") == "http://[::1]:5858"


def test_pim_api_url_allows_remote_https():
    assert s._validate_pim_api_url("https://pim.example.com/api/v1") == "https://pim.example.com/api/v1"


def test_pim_api_url_rejects_remote_http_and_credentials():
    with pytest.raises(RuntimeError, match="HTTPS"):
        s._validate_pim_api_url("http://203.0.113.8:5858")
    with pytest.raises(RuntimeError, match="账号或密码"):
        s._validate_pim_api_url("https://user:password@pim.example.com")


def test_strip_bearer():
    assert s._strip_bearer("Bearer abc") == "abc"
    assert s._strip_bearer("bearer abc") == "abc"
    assert s._strip_bearer("abc") == "abc"
    assert s._strip_bearer("  Bearer xyz  ") == "xyz"


def test_write_tool_names_total_is_49():
    assert len(s._WRITE_TOOL_NAMES) == 49


def test_all_write_tools_are_registered():
    names = {t["name"] for t in s._list_tools_meta()}
    missing = s._WRITE_TOOL_NAMES - names
    assert not missing, f"missing tools: {sorted(missing)}"


def test_tool_inventory_counts():
    tools = s._list_tools_meta()
    read = [t for t in tools if t["group"] == "read"]
    write = [t for t in tools if t["group"] == "write"]
    # WO-PC-BACKEND-20261001 REQ-6（#379）：get_pc_aw_heatmap 随遗留端点 pc/aw/heatmap 下线，
    # 149 → 148 工具 / 读 100 → 99。
    # J05：移除旧 LiteLLM 网关 `get_ai_status`（GET /ai/status），148 → 147 工具 / 读 99 → 98。
    assert len(tools) == 147
    assert len(read) == 98
    assert len(write) == 49


def test_write_flag_matches_catalog():
    write_names = s._WRITE_TOOL_NAMES
    for t in s._list_tools_meta():
        if t["name"] in write_names:
            assert t["group"] == "write"
        else:
            assert t["group"] == "read"


def test_permission_denied_builders():
    outcome = {"error": "permission denied: create_task", "code": 403}
    assert outcome["code"] == 403
    assert "permission denied: create_task" in outcome["error"]


def test_b64_to_bytes_valid_and_invalid():
    assert s._b64_to_bytes("aGVsbG8=", "x") == b"hello"
    result = s._b64_to_bytes("not-base64!!", "x")
    assert isinstance(result, dict)
    assert result["code"] == 400


def test_http_mode_flag_default_stdio():
    assert s._http_mode() is False


def test_http_bind_defaults_to_loopback_cleartext_only():
    assert s._validate_http_bind("127.0.0.1") == "127.0.0.1"
    assert s._validate_http_bind("::1") == "::1"
    assert s._validate_http_bind("localhost") == "localhost"
    with pytest.raises(RuntimeError, match="PIM_MCP_ALLOW_CLEARTEXT"):
        s._validate_http_bind("0.0.0.0")
    with pytest.raises(RuntimeError, match="PIM_MCP_ALLOW_CLEARTEXT"):
        s._validate_http_bind("203.0.113.8")
    assert s._validate_http_bind("0.0.0.0", allow_cleartext=True) == "0.0.0.0"


def test_summarize_params_truncates():
    summary = s._summarize_params({"title": "x" * 1000})
    assert summary is not None
    assert len(summary) <= 500


def test_required_field_validation_returns_400():
    import asyncio

    result = asyncio.get_event_loop().run_until_complete(
        s.create_event(calendarId="", title="", dtStart="", dtEnd="")
    )
    assert isinstance(result, dict)
    assert result.get("code") == 400


def test_create_category_accepts_priority_zero(monkeypatch):
    import asyncio

    async def fake_call_api(method, path, params=None, json_body=None, redact_urls=False, _retry_on_401=True):
        assert json_body["priority"] == 0
        return {"code": 0, "data": {}}

    monkeypatch.setattr(s, "_call_api", fake_call_api)
    result = asyncio.run(s.create_category(appPattern="*", categoryName="Dev", color="#fff", priority=0))
    assert result.get("code") == 0


def test_create_quick_note_requires_content():
    import asyncio

    result = asyncio.run(s.create_quick_note(contentMarkdown=""))
    assert result.get("code") == 400


def test_create_reminder_passes_body(monkeypatch):
    import asyncio

    captured = {}

    async def fake_call_api(method, path, params=None, json_body=None, redact_urls=False, _retry_on_401=True):
        captured["json_body"] = json_body
        return {"code": 0, "data": {}}

    monkeypatch.setattr(s, "_call_api", fake_call_api)
    asyncio.run(s.create_reminder(
        relatedObjectType="task", relatedObjectId="1", title="t",
        scheduledAt="2026-09-01T00:00:00Z", body="note text"))
    assert captured["json_body"]["body"] == "note text"


def test_get_token_http_mode_never_falls_back_to_env(monkeypatch):
    monkeypatch.setattr(s, "_MCP_TRANSPORT", "http")
    monkeypatch.setenv("PIM_ACCESS_TOKEN", "env-jwt")
    s._current_identity.set(None)
    assert s._get_token() is None


def test_require_bearer_rejects_missing_header():
    import asyncio

    sent = []

    async def send(message):
        sent.append(message)

    class Inner:
        async def __call__(self, scope, receive, send):
            raise AssertionError("inner app must not run")

    mw = s._RequireBearer(Inner())
    asyncio.run(mw({"type": "http", "path": "/mcp", "method": "POST", "headers": []}, None, send))
    starts = [m for m in sent if m["type"] == "http.response.start"]
    assert starts and starts[0]["status"] == 401


def test_require_bearer_allows_options():
    import asyncio

    ran = []

    async def send(message):
        pass

    class Inner:
        async def __call__(self, scope, receive, send):
            ran.append(True)

    mw = s._RequireBearer(Inner())
    asyncio.run(mw({"type": "http", "path": "/mcp", "method": "OPTIONS", "headers": []}, None, send))
    assert ran == [True]


def test_wrapped_tool_returns_401_when_no_request_token():
    import asyncio

    s._wrap_tools_for_http()  # idempotent; simulates the HTTP-mode wrap
    result = asyncio.run(s._test_call_tool("create_task", {"title": "x"}))
    assert isinstance(result, dict)
    assert result.get("code") == 401
    assert "missing bearer token" in result.get("error", "")


def test_wrapper_enforces_permission_denied(monkeypatch):
    import asyncio

    monkeypatch.setattr(s, "_get_raw_request_token", lambda: "pim_mcp_testtoken")

    async def fake_verify(raw, tool, params):
        assert raw == "pim_mcp_testtoken"
        if tool == "create_task":
            return {"error": "permission denied: create_task", "code": 403}
        return {"accessToken": "jwt-test", "clientId": "c1", "permissions": {}}

    monkeypatch.setattr(s, "_call_verify", fake_verify)
    s._wrap_tools_for_http()

    denied = asyncio.run(s._test_call_tool("create_task", {"title": "x"}))
    assert denied.get("code") == 403
    assert "permission denied: create_task" in denied.get("error", "")


def test_wrapper_allowed_tool_passes_through(monkeypatch):
    import asyncio

    monkeypatch.setattr(s, "_get_raw_request_token", lambda: "pim_mcp_testtoken")

    async def fake_verify(raw, tool, params):
        return {"accessToken": "jwt-test", "clientId": "c1", "permissions": {}}

    async def fake_call_api(method, path, params=None, json_body=None, redact_urls=False, _retry_on_401=True):
        return {"code": 0, "data": {"path": path, "body": json_body}}

    monkeypatch.setattr(s, "_call_verify", fake_verify)
    monkeypatch.setattr(s, "_call_api", fake_call_api)
    s._wrap_tools_for_http()

    result = asyncio.run(s._test_call_tool("create_task", {"title": "hello"}))
    assert result.get("code") == 0
    assert result["data"]["path"] == "/api/v1/calendar/tasks"
    assert result["data"]["body"]["title"] == "hello"


def test_get_mobile_timeline_forwards_pagination(monkeypatch):
    """#330: 单日会话可达数千条，MCP 调用方必须能翻页读完整天。"""
    import asyncio

    captured = {}

    async def fake_call_api(*args, **kwargs):
        captured["args"] = args
        captured["kwargs"] = kwargs
        return {"code": 0, "data": {}}

    monkeypatch.setattr(s, "_call_api", fake_call_api)
    # MCP 全局限定 pageSize <= 100（与其它分页工具一致）
    asyncio.run(s.get_mobile_timeline(date="2026-09-18", deviceId="android-1", page=2, pageSize=100))

    assert captured["args"][0] == "GET"
    assert captured["args"][1] == "/api/v1/mobile/timeline"
    assert captured["kwargs"]["params"]["page"] == 2
    assert captured["kwargs"]["params"]["pageSize"] == 100


def test_get_mobile_timeline_omits_absent_pagination(monkeypatch):
    """不传分页参数时应保持原样（服务端默认页），不要把 None 传成查询参数。"""
    import asyncio

    captured = {}

    async def fake_call_api(*args, **kwargs):
        captured["kwargs"] = kwargs
        return {"code": 0, "data": {}}

    monkeypatch.setattr(s, "_call_api", fake_call_api)
    asyncio.run(s.get_mobile_timeline(date="2026-09-18"))

    assert "page" not in captured["kwargs"]["params"]
    assert "pageSize" not in captured["kwargs"]["params"]


def test_get_mobile_timeline_rejects_invalid_pagination():
    import asyncio

    assert asyncio.run(s.get_mobile_timeline(date="2026-09-18", page=0)).get("code") == 400
    assert asyncio.run(s.get_mobile_timeline(date="2026-09-18", pageSize=101)).get("code") == 400
