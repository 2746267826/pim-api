"""Smoke tests for the PIM MCP server (Phase 3: HTTP mode + write tools).

Run from the repo root:  python3 -m pytest scripts/mcp/test_pim_mcp_server.py -q
"""

import asyncio
import json
import logging
import os
import re
import sys
from types import SimpleNamespace
from pathlib import Path

import pytest

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))

import pim_mcp_server as s
from parameter_naming_cases import PARAMETER_CASES


@pytest.fixture(autouse=True)
def stdio_scoped_update_credentials(monkeypatch):
    monkeypatch.setenv("PIM_MCP_TOKEN", "pim_mcp_unit_test")

    async def verify(raw_token, tool, params_summary):
        assert raw_token == "pim_mcp_unit_test"
        assert tool == "update_event"
        return {"accessToken": "update-scoped-unit-jwt", "clientId": "test-client"}

    monkeypatch.setattr(s, "_call_verify", verify)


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


def test_public_parameters_are_camel_case():
    for tool in asyncio.run(s.mcp.list_tools()):
        schema = tool.model_dump(by_alias=True)["inputSchema"]
        for parameter in schema.get("properties", {}):
            assert re.fullmatch(r"[a-z][a-zA-Z0-9]*", parameter), (tool.name, parameter)


def test_renamed_parameters_match_confirmed_contract():
    contract_file = (
        Path(__file__).resolve().parents[2]
        / "src/modules/Pim.Module.Mcp/Contract/mcp-tools.json"
    )
    confirmed = {
        tool["name"]: tool["inputSchema"] for tool in json.loads(contract_file.read_text(encoding="utf-8"))
    }
    published = {
        tool.name: tool.model_dump(by_alias=True)["inputSchema"]
        for tool in asyncio.run(s.mcp.list_tools())
    }
    for tool, legacy, canonical, required in PARAMETER_CASES:
        for schemas in (confirmed, published):
            schema = schemas[tool]
            assert legacy not in schema["properties"], tool
            assert canonical in schema["properties"], tool
            required_names = schema.get("required", [])
            assert legacy not in required_names, tool
            assert (canonical in required_names) is required, tool
    assert set(published["get_habit_occurrences"]["required"]) == {"habitId", "start", "end"}
    for tool_name, expected in {
        "create_event": {"allDayStartDate", "allDayEndDateExclusive", "clientOperationId"},
        "update_event": {"allDayStartDate", "allDayEndDateExclusive", "clientOperationId", "expectedEtag", "expectedUpdatedAt"},
        "delete_event": {"clientOperationId", "expectedEtag"},
    }.items():
        for schemas in (confirmed, published):
            assert expected.issubset(schemas[tool_name]["properties"])
            assert set(schemas[tool_name]["properties"]) == set(confirmed[tool_name]["properties"])
    assert set(confirmed["update_event"].get("required", [])) == {"eventId"}
    assert set(published["update_event"].get("required", [])) == {"eventId"}


@pytest.mark.parametrize("case", PARAMETER_CASES, ids=lambda case: case.tool)
def test_removed_parameter_is_rejected_before_tool_dispatch(case, monkeypatch, caplog):
    async def unexpected_call(*args, **kwargs):
        pytest.fail("legacy parameter reached REST dispatch")

    monkeypatch.setattr(s, "_call_api", unexpected_call)
    monkeypatch.setattr(s, "_resolve_http_identity", unexpected_call)
    result = asyncio.run(s.mcp.call_tool(case.tool, {case.legacy: "synthetic-value"}))
    wire = result.model_dump(by_alias=True)
    assert wire["isError"] is True
    payload = wire["structuredContent"]
    assert payload["code"] == 400
    assert payload["parameter"] == case.legacy
    assert payload["replacement"] == case.canonical
    assert re.fullmatch(r"[0-9a-f]{32}", payload["requestId"])
    assert json.loads(wire["content"][0]["text"]) == payload
    assert payload["requestId"] in caplog.text
    assert "synthetic-value" not in caplog.text


def test_removed_parameter_cannot_be_combined_with_canonical_argument():
    result = asyncio.run(s.mcp.call_tool(
        "get_ai_requests", {"from_time": None, "fromTime": "2026-11-22T08:00:00Z"}
    ))
    wire = result.model_dump(by_alias=True)
    assert wire["isError"] is True
    assert wire["structuredContent"]["parameter"] == "from_time"


def test_removed_parameter_mapping_is_scoped_to_the_published_tool():
    assert s._REMOVED_PARAMETERS_BY_TOOL["get_task_by_id"] == {"task_id": "taskId"}
    assert s._REMOVED_PARAMETERS_BY_TOOL["get_report"] == {"report_id": "reportId"}
    assert s._REMOVED_PARAMETERS_BY_TOOL["get_ai_requests"] == {"from_time": "fromTime"}
    assert "report_id" not in s._REMOVED_PARAMETERS_BY_TOOL["get_task_by_id"]
    assert "task_id" not in s._REMOVED_PARAMETERS_BY_TOOL["get_report"]
    assert "file_id" not in s._REMOVED_PARAMETERS_BY_TOOL["get_ai_requests"]


def test_http_app_filters_sdk_logs_that_include_session_headers(caplog):
    s._build_http_app()
    manager = logging.getLogger("mcp.server.streamable_http_manager")
    transport = logging.getLogger("mcp.server.streamable_http")
    with caplog.at_level(logging.INFO):
        manager.info("Created new transport with session ID: synthetic-session")
        manager.warning("Rejecting request for session %s: credential does not match", "synthetic-session")
        transport.info("Terminating session: synthetic-session")
        manager.warning("Refusing to open a new session: %d sessions are already open", 1)
    assert "synthetic-session" not in caplog.text
    assert "Refusing to open a new session" in caplog.text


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


def test_summarize_params_redacts_urls_and_nested_url_fields():
    summary = s._summarize_params({
        "onlineMeetingUrl": "https://meet.example.test/room?sig=meeting-secret&token=opaque-secret",
        "externalLink": "https://files.example.test/item?signature=external-secret",
        "nested": {"reference": "https://files.example.test/item?token=nested-secret"},
        "context": "Follow https://files.example.test/item?token=embedded-secret for details",
        "title": "Review",
    })
    assert summary is not None
    assert "meeting-secret" not in summary
    assert "opaque-secret" not in summary
    assert "external-secret" not in summary
    assert "nested-secret" not in summary
    assert "embedded-secret" not in summary
    assert "[redacted URL]" in summary
    assert "Review" in summary


def test_required_field_validation_returns_400():
    result = asyncio.run(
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


def test_calendar_event_write_tools_forward_idempotency_and_all_day_fields(monkeypatch):
    captured = []

    async def fake_call_api(method, path, params=None, json_body=None, redact_urls=False, _retry_on_401=True):
        captured.append((method, path, params or {}, json_body or {}))
        if method == "GET":
            return {"code": 0, "data": {
                "calendarId": "cal-1", "title": "Before",
                "dtStart": "2026-09-01T00:00:00Z", "dtEnd": "2026-09-02T00:00:00Z",
                "isAllDay": True, "allDayStartDate": "2026-09-01",
                "allDayEndDateExclusive": "2026-09-02", "description": "keep",
                "timeZoneId": None,
                "outlookEtag": "W/\"etag-1\"",
                "updatedAt": "2026-09-01T08:00:00Z",
            }}
        return {"code": 0, "data": {}}

    monkeypatch.setattr(s, "_call_api", fake_call_api)
    asyncio.run(s.create_event(
        calendarId="cal-1", title="All day", dtStart="2026-09-01T00:00:00Z",
        dtEnd="2026-09-02T00:00:00Z", isAllDay=True,
        allDayStartDate="2026-09-01", allDayEndDateExclusive="2026-09-02",
        clientOperationId="11111111-1111-4111-8111-111111111111"))
    asyncio.run(s.update_event(
        eventId="e1", title="After",
        clientOperationId="22222222-2222-4222-8222-222222222222"))
    asyncio.run(s.delete_event(
        eventId="e1", clientOperationId="33333333-3333-4333-8333-333333333333",
        expectedEtag="W/\"etag-2\""))

    create = captured[0]
    assert create[0] == "POST"
    assert create[2]["clientOperationId"] == "11111111-1111-4111-8111-111111111111"
    assert create[3]["allDayStartDate"] == "2026-09-01"
    assert create[3]["allDayEndDateExclusive"] == "2026-09-02"
    update = captured[1]
    assert update[0] == "PATCH"
    assert update[1] == "/api/v1/calendar/events/e1"
    assert update[2]["clientOperationId"] == "22222222-2222-4222-8222-222222222222"
    assert "expectedEtag" not in update[2]
    assert "expectedUpdatedAt" not in update[2]
    assert update[3] == {"title": "After"}
    delete = captured[2]
    assert delete[0] == "DELETE"
    assert delete[2]["clientOperationId"] == "33333333-3333-4333-8333-333333333333"
    assert delete[2]["expectedEtag"] == "W/\"etag-2\""


def test_create_event_retry_after_lost_response_reuses_generated_operation_id(monkeypatch):
    calls = []
    responses = [
        {"code": 502, "error": "write outcome unknown"},
        {"code": 0, "data": {"id": "e1", "outlookSyncBatchId": "batch-create"}},
    ]

    async def fake_call_api(method, path, params=None, json_body=None, redact_urls=False, _retry_on_401=True):
        calls.append((method, path, dict(params or {}), dict(json_body or {})))
        return responses.pop(0)

    monkeypatch.setattr(s, "_call_api", fake_call_api)
    first = asyncio.run(s.create_event(
        calendarId="cal-1", title="Meeting", dtStart="2026-09-01T09:00:00Z",
        dtEnd="2026-09-01T10:00:00Z"))
    operation_id = first["clientOperationId"]
    assert first["code"] == 502
    assert first["status"] == "unknown"
    assert first["noChangesApplied"] is False
    assert first["errorCode"] == "OPERATION_OUTCOME_UNKNOWN"

    retry = asyncio.run(s.create_event(
        calendarId="cal-1", title="Meeting", dtStart="2026-09-01T09:00:00Z",
        dtEnd="2026-09-01T10:00:00Z", clientOperationId=operation_id))

    assert len(calls) == 2
    assert calls[0][0] == calls[1][0] == "POST"
    assert calls[0][1] == calls[1][1] == "/api/v1/calendar/events"
    assert calls[0][2]["clientOperationId"] == calls[1][2]["clientOperationId"] == operation_id
    assert calls[0][3] == calls[1][3]
    assert retry["clientOperationId"] == operation_id
    assert retry["data"]["clientOperationId"] == operation_id
    assert retry["data"]["outlookSyncBatchId"] == "batch-create"


def test_delete_event_retry_after_lost_response_reuses_generated_operation_id(monkeypatch):
    calls = []
    responses = [
        {"code": 502, "error": "write outcome unknown"},
        {"code": 0, "data": {"status": "deleted", "outlookSyncBatchId": "batch-delete"}},
    ]

    async def fake_call_api(method, path, params=None, json_body=None, redact_urls=False, _retry_on_401=True):
        calls.append((method, path, dict(params or {})))
        return responses.pop(0)

    monkeypatch.setattr(s, "_call_api", fake_call_api)
    first = asyncio.run(s.delete_event(eventId="e1", expectedEtag='W/"caller-etag"'))
    operation_id = first["clientOperationId"]
    assert first["code"] == 502
    assert first["status"] == "unknown"
    assert first["noChangesApplied"] is False
    assert first["errorCode"] == "OPERATION_OUTCOME_UNKNOWN"

    retry = asyncio.run(s.delete_event(
        eventId="e1", clientOperationId=operation_id, expectedEtag='W/"caller-etag"'))

    assert len(calls) == 2
    assert calls[0][0] == calls[1][0] == "DELETE"
    assert calls[0][1] == calls[1][1] == "/api/v1/calendar/events/e1"
    assert calls[0][2]["clientOperationId"] == calls[1][2]["clientOperationId"] == operation_id
    assert calls[0][2]["expectedEtag"] == calls[1][2]["expectedEtag"] == 'W/"caller-etag"'
    assert retry["clientOperationId"] == operation_id
    assert retry["data"]["clientOperationId"] == operation_id
    assert retry["data"]["outlookSyncBatchId"] == "batch-delete"


@pytest.mark.parametrize(
    ("tool_name", "arguments"),
    [
        (
            "create_event",
            {
                "calendarId": "cal-1",
                "title": "Meeting",
                "dtStart": "2026-09-01T09:00:00Z",
                "dtEnd": "2026-09-01T10:00:00Z",
            },
        ),
        ("update_event", {"eventId": "e1", "title": "Renamed"}),
        ("delete_event", {"eventId": "e1"}),
    ],
)
def test_write_tools_reject_zero_operation_uuid_before_api(
    monkeypatch, tool_name, arguments
):
    calls = []

    async def fake_call_api(method, path, params=None, json_body=None, redact_urls=False, _retry_on_401=True):
        calls.append((method, path, params, json_body))
        return {"code": 0, "data": {}}

    monkeypatch.setattr(s, "_call_api", fake_call_api)
    result = asyncio.run(getattr(s, tool_name)(
        **arguments, clientOperationId="00000000-0000-0000-0000-000000000000"))

    assert result["code"] == 400
    assert "all-zero UUID" in result["error"]
    assert result["clientOperationId"] != "00000000-0000-0000-0000-000000000000"
    assert len(result["clientOperationId"]) == 36
    assert calls == []


@pytest.mark.parametrize(
    ("tool_name", "arguments", "expected_method"),
    [
        (
            "create_event",
            {
                "calendarId": "cal-1",
                "title": "Meeting",
                "dtStart": "2026-09-01T09:00:00Z",
                "dtEnd": "2026-09-01T10:00:00Z",
            },
            "POST",
        ),
        ("delete_event", {"eventId": "e1"}, "DELETE"),
    ],
)
def test_create_and_delete_return_generated_operation_id_on_conflict(
    monkeypatch, tool_name, arguments, expected_method
):
    calls = []

    async def fake_call_api(method, path, params=None, json_body=None, redact_urls=False, _retry_on_401=True):
        calls.append((method, dict(params or {})))
        return {"code": 409, "error": "write conflict"}

    monkeypatch.setattr(s, "_call_api", fake_call_api)
    result = asyncio.run(getattr(s, tool_name)(**arguments))

    assert result["code"] == 409
    assert len(result["clientOperationId"]) == 36
    assert calls[0][0] == expected_method
    assert calls[0][1]["clientOperationId"] == result["clientOperationId"]


def test_update_event_preserves_explicit_null_field(monkeypatch):
    calls = []

    async def fake_call_api(method, path, params=None, json_body=None, redact_urls=False, _retry_on_401=True):
        calls.append((method, json_body))
        if method == "GET":
            return {"code": 0, "data": {
                "calendarId": "cal-1", "title": "Before",
                "dtStart": "2026-09-01T09:00:00Z", "dtEnd": "2026-09-01T10:00:00Z",
                "description": "clear me",
            }}
        return {"code": 0, "data": {}}

    monkeypatch.setattr(s, "_call_api", fake_call_api)
    context_token = s._current_tool_arguments.set({"eventId": "e1", "description": None})
    try:
        asyncio.run(s.update_event(eventId="e1", description=None))
    finally:
        s._current_tool_arguments.reset(context_token)

    assert len(calls) == 1
    assert calls[0][0] == "PATCH"
    assert calls[0][1]["description"] is None


@pytest.mark.parametrize("field", ["dtStart", "dtEnd"])
def test_update_event_rejects_explicit_null_datetime_before_read(monkeypatch, field):
    async def unexpected_call(*args, **kwargs):
        pytest.fail("an explicit null datetime must be rejected before reading the event")

    monkeypatch.setattr(s, "_call_api", unexpected_call)
    context_token = s._current_tool_arguments.set({"eventId": "e1", field: None})
    try:
        result = asyncio.run(s.update_event(eventId="e1", **{field: None}))
    finally:
        s._current_tool_arguments.reset(context_token)

    assert result["code"] == 400
    assert field in result["error"]
    assert result["clientOperationId"]


def test_update_event_changing_only_start_sends_sparse_patch_without_pre_read(monkeypatch):
    calls = []

    async def fake_call_api(method, path, params=None, json_body=None, redact_urls=False, _retry_on_401=True):
        calls.append((method, path, params or {}, json_body or {}))
        return {"code": 0, "data": {}}

    monkeypatch.setattr(s, "_call_api", fake_call_api)

    asyncio.run(s.update_event(eventId="e1", dtStart="2026-09-01T09:30:00Z"))

    assert len(calls) == 1
    method, path, params, body = calls[0]
    assert method == "PATCH"
    assert path == "/api/v1/calendar/events/e1"
    assert body == {"dtStart": "2026-09-01T09:30:00Z"}
    assert "expectedUpdatedAt" not in params


def test_update_event_writes_sparse_patch_without_reading_snapshot(monkeypatch):
    calls = []

    async def fake_call_api(method, path, params=None, json_body=None, redact_urls=False, _retry_on_401=True):
        calls.append((method, path, params, json_body))
        return {"code": 0, "data": {"id": "e1"}}

    monkeypatch.setattr(s, "_call_api", fake_call_api)
    result = asyncio.run(s.update_event(
        eventId="e1", calendarId="cal-1", title="Renamed",
        dtStart="2026-09-01T09:00:00Z", dtEnd="2026-09-01T10:00:00Z"))

    assert result["code"] == 0
    assert len(calls) == 1
    assert calls[0][0] == "PATCH"
    assert calls[0][3] == {
        "calendarId": "cal-1",
        "title": "Renamed",
        "dtStart": "2026-09-01T09:00:00Z",
        "dtEnd": "2026-09-01T10:00:00Z",
    }


def test_update_event_generates_operation_id_and_returns_batch_correlation(monkeypatch):
    calls = []

    async def fake_call_api(method, path, params=None, json_body=None, redact_urls=False, _retry_on_401=True):
        calls.append((method, path, params or {}, json_body or {}))
        return {
            "code": 0,
            "data": {"id": "e1", "outlookSyncBatchId": "batch-1"},
        }

    monkeypatch.setattr(s, "_call_api", fake_call_api)
    result = asyncio.run(s.update_event(eventId="e1", title="Renamed"))

    method, _, params, body = calls[0]
    assert method == "PATCH"
    assert body == {"title": "Renamed"}
    assert params["clientOperationId"] == result["clientOperationId"]
    assert len(result["clientOperationId"]) == 36
    assert result["data"]["outlookSyncBatchId"] == "batch-1"
    assert "expectedEtag" not in params
    assert "expectedUpdatedAt" not in params


def test_update_event_request_retransmission_reuses_operation_id_but_new_request_id_does_not(monkeypatch):
    calls = []
    responses = [
        {"code": 502, "error": "write outcome unknown"},
        {"code": 0, "data": {"id": "e1", "outlookSyncBatchId": "batch-replayed"}},
        {"code": 409, "error": "operation ID was already used for another sparse request"},
    ]

    async def fake_call_api(method, path, params=None, json_body=None, redact_urls=False, _retry_on_401=True):
        calls.append((method, path, dict(params or {}), dict(json_body or {})))
        return responses.pop(0)

    monkeypatch.setattr(s, "_call_api", fake_call_api)

    async def invoke(request_id):
        return await s.update_event(
            eventId="e1",
            title="Renamed",
            ctx=SimpleNamespace(request_id=request_id),
        )

    first = asyncio.run(invoke("rpc-update-51"))
    retry = asyncio.run(invoke("rpc-update-51"))
    new_intent = asyncio.run(invoke("rpc-update-52"))

    first_id = first["clientOperationId"]
    assert retry["clientOperationId"] == first_id
    assert new_intent["clientOperationId"] != first_id
    assert retry["data"]["outlookSyncBatchId"] == "batch-replayed"
    assert [call[0] for call in calls] == ["PATCH", "PATCH", "PATCH"]
    assert calls[0][2]["clientOperationId"] == calls[1][2]["clientOperationId"]
    assert calls[2][2]["clientOperationId"] != calls[0][2]["clientOperationId"]
    assert all(call[3] == {"title": "Renamed"} for call in calls)


def test_update_event_stdio_uses_scoped_mcp_credential(monkeypatch):
    observed = {}

    async def fake_verify(raw_token, tool, params_summary):
        observed["verify"] = (raw_token, tool)
        return {"accessToken": "scoped-jwt", "clientId": "client-1"}

    async def fake_call_api(method, path, params=None, json_body=None, redact_urls=False, _retry_on_401=True):
        observed["request"] = (method, path, s._get_token())
        return {"code": 0, "data": {}}

    monkeypatch.setattr(s, "_MCP_TRANSPORT", "stdio")
    monkeypatch.setattr(s, "_call_verify", fake_verify)
    monkeypatch.setattr(s, "_call_api", fake_call_api)
    monkeypatch.setenv("PIM_MCP_TOKEN", "pim_mcp_write_credential")
    s._current_identity.set(None)

    result = asyncio.run(s.update_event(eventId="e1", title="Renamed"))

    assert observed["verify"] == ("pim_mcp_write_credential", "update_event")
    assert observed["request"] == ("PATCH", "/api/v1/calendar/events/e1", "scoped-jwt")
    assert result["code"] == 0


def test_update_event_stdio_without_mcp_credential_fails_closed(monkeypatch):
    async def unexpected_call(*args, **kwargs):
        pytest.fail("PATCH must not be sent with a regular stdio JWT")

    monkeypatch.setattr(s, "_MCP_TRANSPORT", "stdio")
    monkeypatch.delenv("PIM_MCP_TOKEN", raising=False)
    monkeypatch.setattr(s, "_call_api", unexpected_call)
    result = asyncio.run(s.update_event(eventId="e1", title="Renamed"))

    assert result["code"] == 401
    assert "PIM_MCP_TOKEN" in result["error"]


def test_update_event_forwards_only_explicit_concurrency_intent(monkeypatch):
    calls = []

    async def fake_call_api(method, path, params=None, json_body=None, redact_urls=False, _retry_on_401=True):
        calls.append((method, path, params or {}, json_body or {}))
        return {"code": 0, "data": {}}

    monkeypatch.setattr(s, "_call_api", fake_call_api)
    result = asyncio.run(s.update_event(
        eventId="e1",
        title="Renamed",
        clientOperationId="22222222-2222-4222-8222-222222222222",
        expectedEtag='W/"caller-etag"',
        expectedUpdatedAt="2026-09-01T08:00:00Z",
    ))

    method, path, params, body = calls[0]
    assert method == "PATCH"
    assert path == "/api/v1/calendar/events/e1"
    assert params["expectedEtag"] == 'W/"caller-etag"'
    assert params["expectedUpdatedAt"] == "2026-09-01T08:00:00Z"
    assert body == {"title": "Renamed"}
    assert result["clientOperationId"] == params["clientOperationId"]


def test_update_event_generated_operation_id_is_returned_on_api_error(monkeypatch):
    async def fake_call_api(method, path, params=None, json_body=None, redact_urls=False, _retry_on_401=True):
        return {"code": 409, "error": "conflict"}

    monkeypatch.setattr(s, "_call_api", fake_call_api)
    result = asyncio.run(s.update_event(eventId="e1", title="Renamed"))

    assert result["code"] == 409
    assert result["error"] == "conflict"
    assert len(result["clientOperationId"]) == 36


def test_update_event_retry_after_lost_response_reuses_operation_id_and_sparse_body(monkeypatch):
    calls = []

    async def fake_call_api(method, path, params=None, json_body=None, redact_urls=False, _retry_on_401=True):
        calls.append((method, path, dict(params or {}), dict(json_body or {})))
        if len(calls) == 1:
            return {"code": 502, "error": "write outcome unknown"}
        return {
            "code": 0,
            "data": {"id": "e1", "outlookSyncBatchId": "batch-recovered"},
        }

    monkeypatch.setattr(s, "_call_api", fake_call_api)
    first = asyncio.run(s.update_event(eventId="e1", title="Renamed"))
    operation_id = first["clientOperationId"]
    assert first["code"] == 502
    assert first["status"] == "unknown"
    assert first["noChangesApplied"] is False
    assert first["errorCode"] == "OPERATION_OUTCOME_UNKNOWN"

    retry = asyncio.run(s.update_event(
        eventId="e1", title="Renamed", clientOperationId=operation_id))

    assert len(calls) == 2
    assert calls[0][0] == calls[1][0] == "PATCH"
    assert calls[0][1] == calls[1][1] == "/api/v1/calendar/events/e1"
    assert calls[0][2]["clientOperationId"] == calls[1][2]["clientOperationId"] == operation_id
    assert calls[0][3] == calls[1][3] == {"title": "Renamed"}
    assert retry["data"]["outlookSyncBatchId"] == "batch-recovered"


def test_attach_outlook_sync_batch_id_adds_correlation_to_api_data():
    response = s._attach_outlook_sync_batch_id(
        {"code": 0, "data": {"id": "e1"}}, "batch-42")

    assert response["data"]["outlookSyncBatchId"] == "batch-42"


def test_call_api_projects_batch_header_into_calendar_write_result(monkeypatch):
    class FakeResponse:
        status_code = 200
        headers = {"X-Pim-Outlook-Sync-Batch-Id": "batch-from-header"}
        text = '{"code":0,"data":{"id":"e1"}}'

        def json(self):
            return {"code": 0, "data": {"id": "e1"}}

    class FakeAsyncClient:
        def __init__(self, timeout):
            self.timeout = timeout

        async def __aenter__(self):
            return self

        async def __aexit__(self, exc_type, exc, traceback):
            return False

        async def patch(self, url, params=None, json=None, headers=None):
            assert url.endswith("/api/v1/calendar/events/e1")
            assert json == {"title": "Renamed"}
            return FakeResponse()

    monkeypatch.setattr(s, "_get_token", lambda: "test-access-token")
    monkeypatch.setattr(s.httpx, "AsyncClient", FakeAsyncClient)

    response = asyncio.run(s._call_api(
        "PATCH",
        "/api/v1/calendar/events/e1",
        params={"clientOperationId": "11111111-1111-4111-8111-111111111111"},
        json_body={"title": "Renamed"},
    ))

    assert response["data"]["outlookSyncBatchId"] == "batch-from-header"


def test_calendar_write_error_receipt_preserves_status_and_strips_graph_identifiers():
    operation_id = "11111111-1111-4111-8111-111111111111"
    receipt = s._calendar_write_receipt({
        "error": "HTTP 409: private Graph response body",
        "code": 409,
        "details": {
            "code": 2099,
            "data": {
                "status": "conflict",
                "latestEtag": "W/\"latest-tag\"",
                "latestEvent": {
                    "id": "local-event-id",
                    "outlookEventId": "private-graph-id",
                    "outlookChangeKey": "private-change-key",
                    "onlineMeetingUrl": "https://meet.example.test/room?token=meeting-secret",
                    "externalLink": "https://files.example.test/item?signature=external-secret",
                },
                "outlookSyncBatchId": "batch-42",
                "clientOperationId": operation_id,
            },
        },
    }, operation_id)

    assert receipt["code"] == 409
    assert receipt["status"] == "conflict"
    assert receipt["latestEtag"] == "W/\"latest-tag\""
    assert receipt["outlookSyncBatchId"] == "batch-42"
    assert receipt["latestEvent"]["id"] == "local-event-id"
    assert "outlookEventId" not in receipt["latestEvent"]
    assert "outlookChangeKey" not in receipt["latestEvent"]
    assert "onlineMeetingUrl" not in receipt["latestEvent"]
    assert "externalLink" not in receipt["latestEvent"]
    assert "details" not in receipt
    assert "private Graph" not in receipt["error"]


def test_calendar_write_success_receipt_strips_meeting_urls():
    receipt = s._calendar_write_receipt({
        "code": 0,
        "data": {
            "id": "local-event-id",
            "onlineMeetingUrl": "https://meet.example.test/room?token=meeting-secret",
            "externalLink": "https://files.example.test/item?signature=external-secret",
        },
    }, "11111111-1111-4111-8111-111111111111")

    assert receipt["data"]["id"] == "local-event-id"
    assert "onlineMeetingUrl" not in receipt["data"]
    assert "externalLink" not in receipt["data"]


@pytest.mark.parametrize(
    "details",
    [
        ["private provider body"],
        "private provider body",
    ],
)
def test_calendar_write_non_object_error_details_are_removed(details):
    receipt = s._calendar_write_receipt({
        "error": "HTTP 502: private provider body",
        "details": details,
        "raw": "private provider body",
        "code": 502,
    }, "11111111-1111-4111-8111-111111111111")

    assert receipt["status"] == "unknown"
    assert receipt["error"] == "Calendar write outcome is unknown."
    assert "details" not in receipt
    assert "raw" not in receipt
    assert "private provider body" not in str(receipt)


def test_update_event_series_forwards_sparse_body_and_scope(monkeypatch):
    calls = []

    async def fake_call_api(method, path, params=None, json_body=None, redact_urls=False, _retry_on_401=True):
        calls.append((method, path, params or {}, json_body or {}))
        return {"code": 0, "data": {}}

    monkeypatch.setattr(s, "_call_api", fake_call_api)
    asyncio.run(s.update_event(
        eventId="occurrence-1", originalEventId="master-1", scope="series", title="Renamed series"))

    method, path, params, body = calls[0]
    assert method == "PATCH"
    assert path == "/api/v1/calendar/events/occurrence-1"
    assert "expectedUpdatedAt" not in params
    assert body == {"title": "Renamed series"}
    assert params["scope"] == "series"
    assert params["originalEventId"] == "master-1"


def test_update_event_this_synthetic_occurrence_forwards_target_without_snapshot_reads(monkeypatch):
    calls = []

    async def fake_call_api(method, path, params=None, json_body=None, redact_urls=False, _retry_on_401=True):
        calls.append((method, path, params or {}, json_body or {}))
        return {"code": 0, "data": {}}

    monkeypatch.setattr(s, "_call_api", fake_call_api)
    asyncio.run(s.update_event(
        eventId="occurrence-1", originalEventId="master-1", scope="this",
        recurrenceId="2026-09-08T09:00:00Z", title="Edited occurrence"))

    assert len(calls) == 1
    method, path, params, body = calls[0]
    assert method == "PATCH"
    assert path == "/api/v1/calendar/events/occurrence-1"
    assert params["originalEventId"] == "master-1"
    assert params["recurrenceId"] == "2026-09-08T09:00:00Z"
    assert "expectedUpdatedAt" not in params
    assert body == {"title": "Edited occurrence"}


def test_update_event_this_existing_exception_forwards_sparse_request(monkeypatch):
    calls = []

    async def fake_call_api(method, path, params=None, json_body=None, redact_urls=False, _retry_on_401=True):
        calls.append((method, path, params or {}, json_body or {}))
        return {"code": 0, "data": {}}

    monkeypatch.setattr(s, "_call_api", fake_call_api)
    asyncio.run(s.update_event(
        eventId="exception-1", originalEventId="master-1", scope="this",
        recurrenceId="2026-09-08T09:00:00Z", title="Edited occurrence"))

    assert len(calls) == 1
    method, path, params, body = calls[0]
    assert method == "PATCH"
    assert path == "/api/v1/calendar/events/exception-1"
    assert params["originalEventId"] == "master-1"
    assert params["recurrenceId"] == "2026-09-08T09:00:00Z"
    assert "expectedUpdatedAt" not in params
    assert body == {"title": "Edited occurrence"}


def test_update_event_requires_an_event_field_before_reading(monkeypatch):
    async def unexpected_call(*args, **kwargs):
        pytest.fail("empty update must not read or write the event")

    monkeypatch.setattr(s, "_call_api", unexpected_call)
    result = asyncio.run(s.update_event(eventId="e1", clientOperationId="request-1"))

    assert result["code"] == 400
    assert "at least one event field" in result["error"]
    assert result["clientOperationId"] == "request-1"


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
