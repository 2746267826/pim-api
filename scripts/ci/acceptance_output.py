#!/usr/bin/env python3
"""验收脚本的扫描前安全输出边界。

控制台诊断只接受调用端按字段类型或固定枚举构造的字段：
  * 布尔字段只接受真正的 bool，输出固定 ``true`` / ``false``；
  * 整数字段只接受有限范围内的 int，拒绝 bool 和数字字符串；
  * 字符串只接受本模块固定枚举表中的值；
  * 关联号只接受固定字符集和长度；
  * 任意响应正文、message、异常消息、缓存头原值和上游自由文本都不会被
    序列化或回显。

``payload_fields`` 只从响应对象中抽取有限的白名单字段，类型不符时输出固定
的 ``<invalid>`` 标记，绝不输出原值。``check`` 不再接受自由文本 detail。
"""

from __future__ import annotations

import re
import secrets
import sys
from collections.abc import Mapping
from typing import Any

_INVALID = object()
_MAX_PAIRS = 12

# HTTP 状态和业务码/计数。范围是故意收窄的：任何越界值都只输出 <invalid>。
INT_FIELDS: dict[str, tuple[int, int]] = {
    "status": (100, 599),
    "code": (0, 99999),
    "count": (0, 1_000_000_000),
    "bytes": (0, 1_000_000_000),
    "lines": (0, 1_000_000_000),
    "records": (0, 1_000_000_000),
    "pages": (0, 10_000),
    "rc": (0, 255),
    "attempt": (0, 1000),
    "total": (0, 1_000_000_000),
    "passed": (0, 1_000_000_000),
    "failed": (0, 1_000_000_000),
    "skipped": (0, 1_000_000_000),
    "elapsed": (0, 86_400),
    "users": (0, 1_000_000_000),
    "items": (0, 1_000_000_000),
    "files": (0, 1_000_000_000),
    "rejected": (0, 10_000),
    "toolCount": (0, 100_000),
    "httpStatus": (100, 599),
    "status400Count": (0, 10_000),
    "status201Count": (0, 10_000),
    "status401Count": (0, 10_000),
    "status403Count": (0, 10_000),
    "status404Count": (0, 10_000),
    "status429Count": (0, 10_000),
    "statusOtherCount": (0, 10_000),
    "errorCount": (0, 1_000_000),
    "tokenLeaks": (0, 1_000_000),
    "memberCount": (0, 1_000_000),
}

BOOL_FIELDS = frozenset({
    "needsSetup",
    "hasAccessToken",
    "hasNextCursor",
    "cacheControlNoStore",
    "cacheControlPresent",
    "retryAfter",
    "truncated",
    "listed",
    "created",
    "readable",
    "safe",
    "containsToken",
    "containsStartupEvent",
    "boundaryCursorsValid",
    "redactionMarkerPresent",
    "allRejected",
    "noStore",
    "hasVersion",
    "fileExists",
    "envPresent",
    "hardlinkCreated",
    "aliasListed",
    "hardlinkListed",
    "serverReady",
    "allLinesPresent",
})

# 只允许这些固定枚举。新增值必须在本模块同一变更中显式登记。
ENUM_FIELDS: dict[str, frozenset[str]] = {
    "error": frozenset({
        "missing-access-token",
        "token-leak",
        "redaction-marker-missing",
        "normal-record-missing",
        "hardlink-setup",
        "alias-setup",
        "env-missing",
        "cache-control-missing",
        "upstream-response-invalid",
        "mcp-transport",
        "tool-count",
        "browser-exception",
        "unsafe-detail-dropped",
        "invalid-cursor",
        "private-log-isolation",
        "scan-output",
    }),
    "mode": frozenset({
        "none",
        "clean",
        "match",
        "scanner-error",
        "unsafe",
        "mixed",
        "api",
        "multiprocess",
        "web",
        "status",
        "read",
        "write",
        "healthy",
        "unhealthy",
    }),
    "result": frozenset({
        "pass",
        "fail",
        "skip",
        "clean",
        "match",
        "scanner-error",
    }),
}

_CORRELATION = re.compile(r"^[A-Za-z0-9._:-]{1,96}$")
TEXT_FIELDS = frozenset({"correlation"})

_PAYLOAD_KEYS = (
    *INT_FIELDS.keys(),
    *BOOL_FIELDS,
    *ENUM_FIELDS.keys(),
)


def _render_bool(value: Any) -> str:
    if type(value) is bool:
        return "true" if value else "false"
    return "<invalid>"


def _render_int(key: str, value: Any) -> str:
    if type(value) is not int:
        return "<invalid>"
    low, high = INT_FIELDS[key]
    return str(value) if low <= value <= high else "<invalid>"


def _render_enum(key: str, value: Any) -> str:
    if isinstance(value, str) and value in ENUM_FIELDS[key]:
        return value
    return "<invalid>"


def _render_text(key: str, value: Any) -> str:
    if key == "correlation" and isinstance(value, str) and _CORRELATION.fullmatch(value):
        return value
    return "<invalid>"


def _payload_value(key: str, value: Any) -> Any:
    """把 payload 中的白名单字段规范化；未知类型返回固定 invalid 标记。"""
    if key in BOOL_FIELDS:
        return value if type(value) is bool else _INVALID
    if key in INT_FIELDS:
        if type(value) is not int:
            return _INVALID
        low, high = INT_FIELDS[key]
        return value if low <= value <= high else _INVALID
    if key in ENUM_FIELDS:
        return value if isinstance(value, str) and value in ENUM_FIELDS[key] else _INVALID
    if key in TEXT_FIELDS:
        return value if isinstance(value, str) and _render_text(key, value) == value else _INVALID
    return _INVALID


def payload_fields(payload: Any, limit: int = _MAX_PAIRS) -> dict[str, Any]:
    """只抽取有限白名单字段；不序列化 payload，不输出其字符串正文。

    类型错误（例如布尔字段收到 "false"、对象或数组）会保留一个固定
    ``<invalid>`` 标记，证明类型检查生效，同时不泄露原值。
    """
    fields: dict[str, Any] = {}

    def add(key: str, value: Any) -> None:
        if key in fields or len(fields) >= limit:
            return
        fields[key] = _payload_value(key, value)

    def visit(node: Any, depth: int = 0) -> None:
        if len(fields) >= limit or depth > 4:
            return
        if isinstance(node, dict):
            for key, value in node.items():
                if len(fields) >= limit:
                    return
                if key in _PAYLOAD_KEYS:
                    add(key, value)
                elif key in {"data", "result", "items"} and isinstance(value, (dict, list)):
                    if isinstance(value, list):
                        add("count", len(value))
                    else:
                        visit(value, depth + 1)
                elif key in {"lines", "files", "users"} and isinstance(value, list):
                    add(key, len(value))
        elif isinstance(node, list):
            add("count", len(node))

    visit(payload)
    return fields


def status_payload(status: Any, payload: Any = None, **extra: Any) -> dict[str, Any]:
    """构造 status + payload 白名单字段。"""
    fields: dict[str, Any] = {"status": status}
    if payload is not None:
        fields.update(payload_fields(payload))
    fields.update(extra)
    return fields


def error_fields(code: str, **extra: Any) -> dict[str, Any]:
    """构造固定错误类别；未知 code 会渲染成 <invalid>，不会回显原字符串。"""
    fields: dict[str, Any] = {"error": code}
    fields.update(extra)
    return fields


def render_fields(fields: Mapping[str, Any] | None, limit: int = _MAX_PAIRS) -> str:
    """把白名单字段渲染成 key=value；未知字段丢弃，类型错误固定为 <invalid>。"""
    if not isinstance(fields, Mapping):
        return ""
    pairs: list[str] = []
    for key, value in fields.items():
        if len(pairs) >= limit:
            break
        if key == "payload":
            for pkey, pvalue in payload_fields(value, limit - len(pairs)).items():
                if len(pairs) >= limit:
                    break
                pairs.append(_render_known(pkey, pvalue))
            continue
        if key in BOOL_FIELDS:
            pairs.append(f"{key}={_render_bool(value)}")
        elif key in INT_FIELDS:
            pairs.append(f"{key}={_render_int(key, value)}")
        elif key in ENUM_FIELDS:
            pairs.append(f"{key}={_render_enum(key, value)}")
        elif key in TEXT_FIELDS:
            pairs.append(f"{key}={_render_text(key, value)}")
        # Unknown keys are intentionally dropped.
    return " ".join(pairs)


def _render_known(key: str, value: Any) -> str:
    if value is _INVALID:
        return f"{key}=<invalid>"
    if key in BOOL_FIELDS:
        return f"{key}={_render_bool(value)}"
    if key in INT_FIELDS:
        return f"{key}={_render_int(key, value)}"
    if key in ENUM_FIELDS:
        return f"{key}={_render_enum(key, value)}"
    if key in TEXT_FIELDS:
        return f"{key}={_render_text(key, value)}"
    return ""


def brief(payload: Any) -> dict[str, Any]:
    """兼容旧调用点：只返回 payload 白名单字段，不返回自由文本。"""
    return {"payload": payload}


def transport_error(exc: BaseException) -> str:
    """传输异常只暴露白名单异常类别，不暴露消息、URL 或响应片段。"""
    safe_types = {
        "HTTPError",
        "URLError",
        "TimeoutError",
        "ConnectionError",
        "OSError",
        "Exception",
    }
    name = type(exc).__name__
    return f"<transport-error:{name if name in safe_types else 'Exception'}>"


PASSED = 0
FAILED = 0


def check(name: str, ok: bool, detail: Any = None, *, status: Any = None,
          payload: Any = None, **extra: Any) -> bool:
    """记录断言；detail 只接受白名单 Mapping，自由文本一律丢弃。

    ``detail`` 保留为参数仅为兼容旧调用签名；字符串 detail 不会进入控制台，
    也不会参与任何正则匹配。调用方应改用 ``status=`` / ``payload=`` /
    ``**fields``。
    """
    global PASSED, FAILED
    if ok:
        PASSED += 1
        print(f"  ✅ {name}")
        return True

    FAILED += 1
    print(f"  ❌ {name}")
    fields: dict[str, Any] = {}
    if isinstance(detail, Mapping):
        fields.update(detail)
    if status is not None:
        fields["status"] = status
    if payload is not None:
        fields["payload"] = payload
    fields.update(extra)
    safe = render_fields(fields)
    if safe:
        print(f"       {safe}")
    return False


def self_test() -> int:
    sentinel = "synthetic-" + secrets.token_hex(16)
    long_value = sentinel + ("X" * 4096)
    wrong_values = [
        "false",
        "true",
        {"value": sentinel},
        [sentinel],
        long_value,
    ]
    for wrong in wrong_values:
        rendered = render_fields({"payload": {"needsSetup": wrong, "message": sentinel}})
        if sentinel in rendered or "false" in rendered or "true" in rendered:
            print("::error::acceptance-output self-test: 错型布尔或正文被回显")
            return 1
        if "needsSetup=<invalid>" not in rendered:
            print("::error::acceptance-output self-test: 缺少固定 invalid 标记")
            return 1

    if "code=<invalid>" not in render_fields(
            {"payload": {"code": "40010", "message": sentinel}}):
        print("::error::acceptance-output self-test: 错型整数未被拒绝")
        return 1
    if "code=40010" not in render_fields({"payload": {"code": 40010}}):
        print("::error::acceptance-output self-test: 合法整数未保留")
        return 1
    if "needsSetup=false" not in render_fields({"payload": {"needsSetup": False}}):
        print("::error::acceptance-output self-test: 合法布尔未保留")
        return 1
    if sentinel in render_fields({"payload": {"message": sentinel, "data": {"token": sentinel}}}):
        print("::error::acceptance-output self-test: 非白名单正文被回显")
        return 1
    if sentinel in render_fields({
            "error": sentinel,
            "mode": sentinel,
            "correlation": "bad correlation ?",
        }):
        print("::error::acceptance-output self-test: 非枚举字符串被回显")
        return 1
    if "<transport-error:Exception>" not in transport_error(RuntimeError(sentinel)):
        print("::error::acceptance-output self-test: transport error 未固定分类")
        return 1
    if sentinel in transport_error(RuntimeError(sentinel)):
        print("::error::acceptance-output self-test: transport error 泄露异常消息")
        return 1

    print("status=clean selfTest=acceptance-output")
    return 0


if __name__ == "__main__":
    if sys.argv[1:] == ["--self-test"]:
        raise SystemExit(self_test())
    print("用法：acceptance_output.py --self-test", file=sys.stderr)
    raise SystemExit(2)
