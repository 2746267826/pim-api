"""Integration smoke: run the MCP server in HTTP mode against a mock Pim.Api backend.

Starts an authenticated fixture REST server and drives pim_mcp_server over HTTP
and stdio with the official MCP client.
Run: python3 scripts/mcp/integration_http_smoke.py
"""

import asyncio
import hashlib
import json
import os
import re
import secrets
import sys
import threading
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from importlib.metadata import version
from urllib.parse import parse_qs, urlsplit

try:
    import httpx
except ImportError:  # mcp>=2 环境不带 httpx；httpx2 为兼容后继
    import httpx2 as httpx  # type: ignore

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
sys.path.insert(0, os.path.join(
    os.path.dirname(os.path.dirname(os.path.abspath(__file__))), "ci"))

from acceptance_output import check as safe_check, transport_error
from parameter_naming_cases import PARAMETER_CASES

MOCK = {}
REST_CALLS = []
OBJECT_ID = "385e2dd9-ad86-4d35-94a4-2b93a5aac892"
START = "2026-11-22T08:00:00Z"
END = "2026-11-22T09:00:00Z"
VERIFY_PATH = "/api/v1/mcp/verify"
CALENDAR = "/api/v1/calendar"
TASK = f"{CALENDAR}/tasks/{OBJECT_ID}"
FILE = f"/api/v1/files/items/{OBJECT_ID}"
ATTACHMENT = f"/api/v1/quick-notes/attachments/{OBJECT_ID}/download"
HABIT = f"{CALENDAR}/habits/{OBJECT_ID}/occurrences"
DATA_CENTER = f"{CALENDAR}/data-center/query"
SYNTHETIC_LINK = f"https://files.example.invalid/{OBJECT_ID}"
SYNTHETIC_TEXT = "text from the selected file"
SELECTED_OBJECT = {"id": OBJECT_ID}
EXPECTED_TOOL_COUNT = 185
READ_FIXTURES = {
    # tool: (REST method, REST path, query fields, fixture response data)
    "get_report": ("GET", f"{CALENDAR}/reports/{OBJECT_ID}", {}, SELECTED_OBJECT),
    "get_task_segments": ("GET", f"{TASK}/segments", {}, [SELECTED_OBJECT]),
    "get_event_by_id": ("GET", f"{CALENDAR}/events/{OBJECT_ID}", {}, SELECTED_OBJECT),
    "get_task_by_id": ("GET", TASK, {}, SELECTED_OBJECT),
    "get_habit_occurrences": ("GET", HABIT, {"start": START, "end": END}, None),
    "get_calendar_by_id": ("GET", f"{CALENDAR}/calendars", {}, [SELECTED_OBJECT]),
    "get_task_checklist": ("GET", f"{TASK}/checklist", {}, [SELECTED_OBJECT]),
    "get_quick_note": ("GET", f"/api/v1/quick-notes/{OBJECT_ID}", {}, SELECTED_OBJECT),
    "get_quick_note_attachment_meta": ("HEAD", ATTACHMENT, {}, SELECTED_OBJECT),
    "get_file": ("GET", FILE, {}, SELECTED_OBJECT),
    "read_file_text": ("GET", f"{FILE}/extracted-text", {"maxBytes": "65536"}, {"content": SYNTHETIC_TEXT}),
    "get_file_open_link": ("GET", f"{FILE}/open-link", {}, {"url": SYNTHETIC_LINK}),
    "get_ai_requests": ("GET", "/api/v1/ai/requests", {"from": START, "page": "1", "pageSize": "20"},
                        {"items": [SELECTED_OBJECT]}),
    "get_ai_usage_summary": ("GET", "/api/v1/ai/usage/summary", {"from": START}, {"requestCount": 1}),
}


class SmokeFailure(Exception):
    """验收失败只保留固定类别，不携带上游响应或异常正文。"""


def require(ok: bool, name: str, **fields) -> None:
    if not safe_check(name, ok, **fields):
        raise SmokeFailure(name)

# Configure transport BEFORE importing the module so FastMCP is constructed with the right port.
MOCK_PORT = 18777
MCP_PORT = 18765
os.environ["PIM_MCP_TRANSPORT"] = "http"
os.environ["PIM_MCP_HOST"] = "127.0.0.1"
os.environ["PIM_MCP_PORT"] = str(MCP_PORT)
os.environ["PIM_MCP_PATH"] = "/mcp"
os.environ["PIM_API_URL"] = f"http://127.0.0.1:{MOCK_PORT}"


class MockPimHandler(BaseHTTPRequestHandler):
    def log_message(self, *args):  # silence
        pass

    def _send(self, status, obj):
        body = json.dumps(obj).encode()
        self.send_response(status)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        if self.command != "HEAD":
            self.wfile.write(body)

    def _record(self):
        url = urlsplit(self.path)
        query = {key: values[0] for key, values in parse_qs(url.query).items()}
        REST_CALLS.append((self.command, url.path, query))
        return url.path, query

    def _has_access(self):
        if self.headers.get("Authorization") == f"Bearer {MOCK['access_token']}":
            return True
        self._send(401, {"code": 40101, "message": "unauthorized", "data": None})
        return False

    def do_POST(self):
        path, _ = self._record()
        length = int(self.headers.get("Content-Length", 0))
        raw = self.rfile.read(length) if length else b"{}"
        try:
            payload = json.loads(raw or b"{}")
        except Exception:
            payload = {}
        if path == VERIFY_PATH:
            token = self.headers.get("Authorization", "").replace("Bearer ", "")
            if token != MOCK.get("token"):
                self._send(401, {"code": 40101, "message": "unauthorized", "data": None})
                return
            tool = payload.get("tool")
            if tool and MOCK.get("deny_tool") == tool and "blocked" in (payload.get("paramsSummary") or ""):
                self._send(403, {"code": 40301, "message": "permission denied", "data": None})
                return
            self._send(200, {
                "code": 0,
                "data": {
                    "clientId": "11111111-1111-1111-1111-111111111111",
                    "clientName": "smoke",
                    "userId": "22222222-2222-2222-2222-222222222222",
                    "permissions": {"read": {}, "write": {}},
                    "accessToken": MOCK["access_token"],
                    "isWrite": True,
                },
            })
            return
        if not self._has_access():
            return
        if path == f"{CALENDAR}/tasks":
            self._send(200, {"code": 0, "data": {"id": OBJECT_ID, "title": payload.get("title", "")}})
            return
        if path == DATA_CENTER and payload == {
            "search": OBJECT_ID, "objectType": "habit-occurrence", "page": 1, "pageSize": 50,
        }:
            self._send(200, {"code": 0, "data": {"items": []}})
            return
        self._send(404, {"code": 404, "data": None, "message": "not found"})

    def do_GET(self):
        path, query = self._record()
        if not self._has_access():
            return
        for method, expected_path, expected_query, data in READ_FIXTURES.values():
            if path != HABIT and (self.command, path, query) == (method, expected_path, expected_query):
                self._send(200, {"code": 0, "data": data})
                return
        self._send(404, {"code": 404, "data": None, "message": "not found"})

    do_HEAD = do_GET


def _tool_result(result):
    wire = result.model_dump(by_alias=True)
    payload = json.loads(wire["content"][0]["text"])
    return wire, payload


async def _check_parameter_corrections(session, tools):
    schemas = {tool.name: tool.model_dump(by_alias=True)["inputSchema"] for tool in tools}
    require(
        all(re.fullmatch(r"[a-z][a-zA-Z0-9]*", name)
            for schema in schemas.values() for name in schema.get("properties", {})),
        "MCP public parameters use camelCase",
    )

    for case in PARAMETER_CASES:
        schema = schemas[case.tool]
        required_names = schema.get("required", [])
        require(
            case.canonical in schema["properties"] and case.legacy not in schema["properties"]
            and case.legacy not in required_names and (case.canonical in required_names) is case.required,
            f"{case.tool} public parameter and required flag",
        )
        args = {case.legacy: START if case.canonical == "fromTime" else OBJECT_ID}
        if case.tool == "get_habit_occurrences":
            args.update(start=START, end=END)

        before = len(REST_CALLS)
        rejected = await session.call_tool(case.tool, args)
        require(len(REST_CALLS) == before, f"{case.tool} rejection made zero REST requests")
        wire, error = _tool_result(rejected)
        request_id = error.get("requestId")
        require(
            wire["isError"] is True and error.get("code") == 400
            and error.get("parameter") == case.legacy and error.get("replacement") == case.canonical
            and isinstance(request_id, str) and re.fullmatch(r"[0-9a-f]{32}", request_id) is not None
            and wire["structuredContent"] == error,
            f"{case.tool} actionable MCP 400",
        )

        args[error["replacement"]] = args.pop(error["parameter"])
        corrected, body = _tool_result(await session.call_tool(case.tool, args))
        method, path, query, expected_data = READ_FIXTURES[case.tool]
        expected_calls = [("POST", VERIFY_PATH, {}), (method, path, query)]
        if case.tool == "get_habit_occurrences":
            # The direct API read is tracked separately under the calendar contract.
            expected_calls.append(("POST", DATA_CENTER, {}))
            expected_data = {"items": []}
        elif case.tool == "get_calendar_by_id":
            expected_data = SELECTED_OBJECT
        elif case.tool == "get_file_open_link":
            expected_data = {"urlHash": hashlib.sha256(SYNTHETIC_LINK.encode()).hexdigest()[:12]}

        require(REST_CALLS[before:] == expected_calls, f"{case.tool} corrected REST dispatch")
        data = body.get("data")
        if case.tool == "get_quick_note_attachment_meta" and isinstance(data, dict):
            data = {"id": data.get("attachmentId")}
        require(
            corrected["isError"] is False and body.get("code") == 0 and data == expected_data,
            f"{case.tool} corrected fixture read",
        )
        print(f"R01 {case.tool} parameter={case.legacy} replacement={case.canonical} "
              f"requestId={request_id} rejectedRestCalls=0 correctedCode=0")


async def main():
    mock = ThreadingHTTPServer(("127.0.0.1", MOCK_PORT), MockPimHandler)
    threading.Thread(target=mock.serve_forever, daemon=True).start()
    MOCK["token"] = secrets.token_urlsafe(32)
    MOCK["access_token"] = secrets.token_urlsafe(32)
    MOCK["deny_tool"] = "create_task"
    print(f"MCP SDK {version('mcp')}")
    server = None
    try:
        server = await _run_http_smoke()
        await _run_stdio_smoke()
        print("ALL SMOKE PASSED")
    finally:
        # 异常路径也回收端口/进程，避免 CI 资源残留
        if server is not None:
            server.should_exit = True
        mock.shutdown()
        mock.server_close()


async def _run_http_smoke():
    import uvicorn
    import pim_mcp_server as s

    require(s._MCP_TRANSPORT == "http", "MCP HTTP transport configured")
    s._wrap_tools_for_http()
    starlette_app = s._build_http_app()
    server = uvicorn.Server(uvicorn.Config(starlette_app, host="127.0.0.1", port=MCP_PORT, log_level="error"))
    threading.Thread(target=server.run, daemon=True).start()

    from mcp import ClientSession
    auth_headers = {"Authorization": f"Bearer {MOCK['token']}"}
    try:
        from mcp.client.streamable_http import streamablehttp_client  # mcp 1.x
        client_kwargs = {"headers": auth_headers}
    except ImportError:
        from mcp.client.streamable_http import streamable_http_client as streamablehttp_client  # mcp 2.x
        from mcp.client.streamable_http import create_mcp_http_client
        client_kwargs = {"http_client": create_mcp_http_client(headers=auth_headers)}

    url = f"http://127.0.0.1:{MCP_PORT}/mcp"

    for _ in range(50):
        try:
            async with httpx.AsyncClient(timeout=1) as c:
                unauthorized = await c.get(url)
            break
        except Exception:
            await asyncio.sleep(0.2)
    else:
        raise RuntimeError("MCP server did not come up")
    require(unauthorized.status_code == 401, "MCP HTTP 401 missing bearer")

    async def run_client():
        async with streamablehttp_client(url, **client_kwargs) as streams:
            if len(streams) == 2:  # mcp 2.x: (read_stream, write_stream)
                read, write = streams
            else:  # mcp 1.x: (read, write, get_session_id)
                read, write, _ = streams
            async with ClientSession(read, write) as session:
                await session.initialize()
                tools = await session.list_tools()
                names = {t.name for t in tools.tools}
                # NativeNotes contributes 13 read tools and 25 write tools to the
                # historical Python inventory, for 185 public tools in total.
                require(len(names) == EXPECTED_TOOL_COUNT, "MCP HTTP tool count", count=len(names))
                print(f"tools listed: {len(names)}")
                await _check_parameter_corrections(session, tools.tools)

                denied = await session.call_tool("create_task", {"title": "blocked"})
                denied_text = denied.content[0].text
                require("permission denied" in denied_text,
                        "MCP 403 permission denied", error="upstream-response-invalid")

                ok = await session.call_tool("create_task", {"title": "hello from mcp"})
                ok_text = ok.content[0].text
                require("hello from mcp" in ok_text,
                        "MCP create_task response readable",
                        error="upstream-response-invalid")
                print("SMOKE PASSED")

    await asyncio.wait_for(run_client(), timeout=30)
    return server


async def _run_stdio_smoke():
    # stdio 模式端到端（issue #179：mcp>=2 下 stdio 也必须可用）。
    # 绝对路径启动子进程（不依赖 CWD）；环境只白名单必要变量，避免继承 HTTP 模式配置。
    from mcp import ClientSession as StdioSession, StdioServerParameters
    from mcp.client.stdio import stdio_client

    server_path = os.path.join(os.path.dirname(os.path.abspath(__file__)), "pim_mcp_server.py")
    stdio_env = {"PIM_MCP_TRANSPORT": "stdio", "PIM_API_URL": f"http://127.0.0.1:{MOCK_PORT}",
                 "PIM_ACCESS_TOKEN": MOCK["access_token"]}
    params = StdioServerParameters(command=sys.executable, args=[server_path], env=stdio_env)

    async def run_stdio():
        async with stdio_client(params) as (read, write):
            async with StdioSession(read, write) as session:
                await session.initialize()
                tools = await session.list_tools()
                # Keep stdio and HTTP inventory checks aligned.
                require(len(tools.tools) == EXPECTED_TOOL_COUNT, "MCP stdio tool count",
                        count=len(tools.tools))
                print(f"stdio tools listed: {len(tools.tools)}")
                before = len(REST_CALLS)
                wire, error = _tool_result(await session.call_tool("get_task_by_id", {"task_id": OBJECT_ID}))
                require(wire["isError"] is True and error.get("code") == 400
                        and error.get("replacement") == "taskId" and len(REST_CALLS) == before,
                        "MCP stdio rejects the old task parameter")
                wire, body = _tool_result(await session.call_tool(
                    "get_task_by_id", {error["replacement"]: OBJECT_ID},
                ))
                require(wire["isError"] is False and body.get("data") == SELECTED_OBJECT
                        and REST_CALLS[before:] == [("GET", TASK, {})],
                        "MCP stdio corrected task read")

    await asyncio.wait_for(run_stdio(), timeout=30)
    print("STDIO SMOKE PASSED")


if __name__ == "__main__":
    try:
        asyncio.run(main())
    except SmokeFailure:
        print("::error::mcp-smoke status=fail error=assertion")
        raise SystemExit(1)
    except Exception as exc:
        print(f"::error::mcp-smoke status=fail {transport_error(exc)}")
        raise SystemExit(1)
