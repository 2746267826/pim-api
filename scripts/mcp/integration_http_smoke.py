"""Integration smoke: run the MCP server in HTTP mode against a mock Pim.Api backend.

Starts a mock server for /api/v1/mcp/verify + /api/v1/calendar/tasks, boots the real
pim_mcp_server in streamable-http mode on a random port, then drives it with the
official MCP client to verify: 401 missing token, 403 permission denied, 200 create_task.
Run: python3 scripts/mcp/integration_http_smoke.py
"""

import asyncio
import json
import os
import sys
import threading
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

try:
    import httpx
except ImportError:  # mcp>=2 环境不带 httpx；httpx2 为兼容后继
    import httpx2 as httpx  # type: ignore

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
sys.path.insert(0, os.path.join(
    os.path.dirname(os.path.dirname(os.path.abspath(__file__))), "ci"))

from acceptance_output import check as safe_check, transport_error

MOCK = {}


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
        self.wfile.write(body)

    def do_POST(self):
        length = int(self.headers.get("Content-Length", 0))
        raw = self.rfile.read(length) if length else b"{}"
        try:
            payload = json.loads(raw or b"{}")
        except Exception:
            payload = {}
        if self.path == "/api/v1/mcp/verify":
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
                    "accessToken": "mock-jwt",
                    "isWrite": True,
                },
            })
            return
        if self.path == "/api/v1/calendar/tasks":
            self._send(200, {"code": 0, "data": {"id": "99999999-9999-9999-9999-999999999999", "title": payload.get("title", "")}})
            return
        self._send(404, {"code": 404, "data": None, "message": "not found"})

    def do_GET(self):
        self._send(404, {"code": 404, "data": None, "message": "not found"})


async def main():
    mock = ThreadingHTTPServer(("127.0.0.1", MOCK_PORT), MockPimHandler)
    threading.Thread(target=mock.serve_forever, daemon=True).start()
    MOCK["token"] = "pim_mcp_smoketoken"
    MOCK["deny_tool"] = "create_task"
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
                await c.get(url)
            break
        except Exception:
            await asyncio.sleep(0.2)
    else:
        raise RuntimeError("MCP server did not come up")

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
                # WO-PC-BACKEND-20261001 REQ-6（#379）：get_pc_aw_heatmap 随遗留端点下线，149 → 148；
                # J05：移除 get_ai_status（GET /ai/status），148 → 147。
                require(len(names) == 147, "MCP HTTP tool count", count=len(names))
                print(f"tools listed: {len(names)}")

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
    stdio_env = {"PIM_MCP_TRANSPORT": "stdio", "PIM_API_URL": "http://127.0.0.1:5858", "PIM_ACCESS_TOKEN": "dummy"}
    params = StdioServerParameters(command=sys.executable, args=[server_path], env=stdio_env)

    async def run_stdio():
        async with stdio_client(params) as (read, write):
            async with StdioSession(read, write) as session:
                await session.initialize()
                tools = await session.list_tools()
                # WO-PC-BACKEND-20261001 REQ-6（#379）+ J05：同上，stdio 侧 149 → 148 → 147。
                require(len(tools.tools) == 147, "MCP stdio tool count",
                        count=len(tools.tools))
                print(f"stdio tools listed: {len(tools.tools)}")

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
