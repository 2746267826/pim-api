#!/usr/bin/env python3
"""验收脚本的安全输出边界。

失败详情只能来自状态、计数、模式和错误码；响应正文、异常消息、页面片段
一律不进入 Actions 控制台或失败明细。原始 payload 只留在内存里供断言使用。
"""

from __future__ import annotations

import re
import secrets
import sys

_SAFE_DETAIL = re.compile(
    r"(?i)\b(?:status|code|count|bytes|lines|records|pages|rc|mode|result|"
    r"step|attempt|total|passed|failed|skipped|elapsed|users|items|files|"
    r"needsSetup|truncated|rejected)=[A-Za-z0-9_./:+-]{1,64}"
)
_SAFE_VALUE = re.compile(r"^[A-Za-z0-9_./:+-]{1,64}$")
_SAFE_KEYS = {
    "status", "code", "count", "bytes", "lines", "records", "pages", "rc",
    "mode", "result", "step", "attempt", "total", "passed", "failed",
    "skipped", "elapsed", "users", "items", "files", "needsSetup",
    "truncated", "rejected",
}


def safe_detail(detail, limit: int = 8) -> str:
    """只保留 status=.../count=... 等安全 token，丢弃其余正文。"""
    if detail is None:
        return ""
    matches = _SAFE_DETAIL.findall(str(detail))
    return " ".join(matches[:limit])


def _safe_scalar(value) -> str | None:
    if isinstance(value, bool):
        return "true" if value else "false"
    if isinstance(value, (int, float)):
        return str(value)
    if isinstance(value, str) and _SAFE_VALUE.fullmatch(value):
        return value
    return None


def safe_payload_summary(payload, limit: int = 8) -> str:
    """从 API payload 只提取白名单标量，绝不序列化正文。"""
    pairs: list[str] = []

    def add(key: str, value) -> None:
        if len(pairs) >= limit or key not in _SAFE_KEYS:
            return
        scalar = _safe_scalar(value)
        if scalar is not None:
            pairs.append(f"{key}={scalar}")

    def visit(value, depth: int = 0) -> None:
        if depth > 1 or len(pairs) >= limit:
            return
        if isinstance(value, dict):
            for key, nested in value.items():
                key_text = str(key)
                if key_text in _SAFE_KEYS:
                    add(key_text, nested)
                elif key_text in {"data", "result", "items"}:
                    visit(nested, depth + 1)
        elif isinstance(value, list):
            add("count", len(value))

    visit(payload)
    if pairs:
        return " ".join(pairs[:limit])
    # 不把任意字符串正文再喂给正则：响应片段/异常消息可能自行包含
    # “status=…” 之类的诱饵。拿不到白名单字段时宁可不出详情。
    return ""


def transport_error(exc: BaseException) -> str:
    """传输异常只暴露异常类型，不暴露消息、URL 或响应片段。"""
    name = re.sub(r"[^A-Za-z0-9_.-]", "", type(exc).__name__)[:64]
    return f"<transport-error:{name or 'Exception'}>"


def self_test() -> int:
    sentinel = "synthetic-" + secrets.token_hex(16)
    samples = [
        f'status=400 body={{"token":"{sentinel}"}}',
        f'{{"code":40010,"message":"{sentinel}"}}',
        f"{sentinel}=value",
    ]
    for sample in samples:
        if sentinel in safe_detail(sample):
            print("::error::acceptance-output self-test: safe_detail 泄露合成凭据")
            return 1

    summary = safe_payload_summary(
        {
            "code": 40010,
            "message": sentinel,
            "data": {"count": 2, "token": sentinel, "needsSetup": False},
        }
    )
    if "code=40010" not in summary or "count=2" not in summary:
        print("::error::acceptance-output self-test: 安全字段提取不完整")
        return 1
    if sentinel in summary:
        print("::error::acceptance-output self-test: payload summary 泄露合成凭据")
        return 1

    if sentinel in transport_error(RuntimeError(sentinel)):
        print("::error::acceptance-output self-test: transport error 泄露合成凭据")
        return 1

    if sentinel in safe_payload_summary(f"status={sentinel}"):
        print("::error::acceptance-output self-test: 字符串正文被当作安全详情")
        return 1

    print("✅ acceptance-output self-test：body、payload、exception 均不输出合成凭据")
    return 0


if __name__ == "__main__":
    if sys.argv[1:] == ["--self-test"]:
        raise SystemExit(self_test())
    print("用法：acceptance_output.py --self-test", file=sys.stderr)
    raise SystemExit(2)
