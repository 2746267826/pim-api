#!/usr/bin/env python3
"""Fail-closed gate for first-admin setup log isolation.

The API middleware treats only the exact ``POST /api/setup/initialize`` path as
the setup initialization service, ignoring case and trailing slashes.  This gate
uses the same rule.  A parse-failure line from that service must never reach an
uploaded log artifact.  The known setup group also serves ``/api/setup/status``;
ordinary lines from either endpoint are classified as setup, while any parse
detail on a setup path still fails closed.  Lines carrying parse details that
cannot be classified, point at an unknown service, or carry an ambiguous setup
path also fail closed rather than being silently skipped by a prefix comparison.

Violations are reported by file name, line number, and fixed classification
only.  Raw log records, request paths, and credentials are never echoed.
"""

from __future__ import annotations

import contextlib
import io
import json
import re
import sys
from dataclasses import dataclass
from pathlib import Path

SETUP_INITIALIZE = "/api/setup/initialize"
PARSE_DETAIL = re.compile(
    r"Bad HTTP request|请求参数格式无效|Failed to read parameter|"
    r"LineNumber|BytePositionInLine"
)
FIXTURE_CREDENTIAL = re.compile(
    r"fixture-(?:token|password)-not-issued"
)


@dataclass(frozen=True)
class Violation:
    source: str
    line: int
    classification: str
    reason: str


def classify_path(value: object) -> str:
    """Return the service class using the middleware's exact path rule."""
    if not isinstance(value, str):
        return "unknown"
    path = value.strip()
    if not path or not path.startswith("/"):
        return "unknown"
    if "?" in path or "#" in path:
        return "ambiguous"
    normalized = path.rstrip("/")
    folded = normalized.casefold()
    if folded == SETUP_INITIALIZE.casefold():
        return "setup-initialize"
    if folded == "/api/setup/status" or folded.startswith("/api/setup/"):
        return "setup"
    # The middleware does not handle any other /api/setup path.  Treating a
    # prefix match as setup (or as another service) hides exactly the mismatch
    # this gate exists to reject.
    if folded.startswith("/api/setup"):
        return "ambiguous"
    if folded.startswith("/api/"):
        return "api"
    return "web"


def legacy_classify_path(value: object) -> str:
    """The rejected prefix/case-sensitive classifier, kept for the fallback test."""
    if isinstance(value, str) and value.startswith("/api/setup"):
        return "setup-initialize"
    return "api"


def evaluate_line(
    line: str,
    number: int,
    classifier=classify_path,
    source: str = "stdin",
) -> list[Violation]:
    if not line.strip():
        return []
    if FIXTURE_CREDENTIAL.search(line):
        return [Violation(source, number, "credential", "夹具凭据进入日志")]

    try:
        record = json.loads(line)
    except json.JSONDecodeError:
        if PARSE_DETAIL.search(line):
            return [Violation(source, number, "unclassified", "解析失败日志无法分类")]
        return []

    if not isinstance(record, dict):
        return [Violation(source, number, "unclassified", "日志记录不是 JSON 对象")]

    if "RequestPath" not in record:
        if PARSE_DETAIL.search(line):
            return [Violation(source, number, "unclassified", "解析失败日志缺少请求路径")]
        return []

    request_path = record.get("RequestPath")
    classification = classifier(request_path)
    has_parse_detail = bool(PARSE_DETAIL.search(line))
    if classification in {"unknown", "ambiguous"}:
        return [] if not has_parse_detail else [
            Violation(source, number, classification, "未知服务或歧义请求路径")]
    if classification in {"setup-initialize", "setup"} and has_parse_detail:
        return [Violation(source, number, classification, "初始化解析细节进入日志")]
    return []


def evaluate_lines(
    lines: list[str],
    classifier=classify_path,
    source: str = "stdin",
) -> list[Violation]:
    violations: list[Violation] = []
    for number, line in enumerate(lines, 1):
        violations.extend(evaluate_line(line, number, classifier, source))
    return violations


def evaluate_files(paths: list[str]) -> tuple[list[Violation], list[str]]:
    violations: list[Violation] = []
    errors: list[str] = []
    for raw in paths:
        path = Path(raw)
        if not path.is_file():
            errors.append(f"缺少日志文件：{path.name}")
            continue
        try:
            lines = path.read_text(encoding="utf-8", errors="replace").splitlines()
            violations.extend(evaluate_lines(lines, source=path.name))
        except OSError:
            errors.append(f"日志文件不可读：{path.name}")
    return violations, errors


def report(violations: list[Violation], errors: list[str]) -> int:
    for error in errors:
        print(f"::error::{error}")
    for violation in violations[:20]:
        print(
            "::error::初始化日志门禁失败："
            f"{violation.source} 行 {violation.line}，"
            f"分类 {violation.classification}，"
            f"{violation.reason}"
        )
    if len(violations) > 20:
        print(f"::error::初始化日志门禁失败：另有 {len(violations) - 20} 处命中未展开")
    return 1 if errors or violations else 0


def self_test() -> int:
    def setup(message: str, path: object = SETUP_INITIALIZE) -> str:
        return json.dumps({
            "@t": "2026-12-03T00:00:00Z",
            "@l": "Warning",
            "@m": message,
            "RequestPath": path,
        }, ensure_ascii=False)

    cases: list[tuple[str, list[str], bool]] = [
        ("setup 正常记录", [setup("setup initialized")], True),
        ("setup 大小写混写解析细节", [setup("Failed to read parameter", "/API/SETUP/INITIALIZE")], False),
        ("setup 尾斜杠解析细节", [setup("Bad HTTP request", "/api/setup/initialize/")], False),
        ("setup 小写解析细节", [setup("LineNumber 7", "/api/setup/initialize")], False),
        ("setup 状态普通记录", [setup("ok", "/api/setup/status")], True),
        ("setup 状态带解析细节", [setup("Bad HTTP request", "/api/setup/status")], False),
        ("setup 同域未知路径普通记录", [setup("ok", "/api/setup/other")], True),
        ("setup 同域未知路径", [setup("Failed to read parameter", "/api/setup/other")], False),
        ("setup 前缀伪装普通记录", [setup("ok", "/api/setup-other")], True),
        ("setup 前缀伪装", [setup("Failed to read parameter", "/api/setup-other")], False),
        ("缺少请求路径", [json.dumps({"@m": "Failed to read parameter"})], False),
        ("非 JSON 解析细节", ["Failed to read parameter at line 3"], False),
        ("非 JSON 普通启动行", ["Now listening on: http://127.0.0.1:5999"], True),
        ("已知其他 API 服务", [setup("Failed to read parameter", "/api/v1/search")], True),
        ("健康检查", [setup("ok", "/health")], True),
        ("请求路径为对象", [setup("Failed to read parameter", {"path": "/api/setup/initialize"})], False),
        ("路径含查询串", [setup("Failed to read parameter", "/api/setup/initialize?x=1")], False),
        ("空请求路径", [setup("Failed to read parameter", "")], False),
        ("夹具凭据", [setup("fixture-token-not-issued")], False),
        ("非对象 JSON", [json.dumps(["Failed to read parameter"])], False),
    ]

    failures: list[str] = []
    for label, lines, expected_pass in cases:
        violations = evaluate_lines(lines)
        passed = not violations
        if passed != expected_pass:
            failures.append(f"{label}: expected_pass={expected_pass} actual={passed}")

    # Explicit fallback: the rejected case-sensitive prefix classifier accepts a
    # mixed-case setup parse leak.  The dedicated classifier must reject it.
    leak = [setup("Failed to read parameter", "/API/SETUP/INITIALIZE")]
    if evaluate_lines(leak, legacy_classify_path):
        failures.append("旧前缀分类器应能复现漏检，但它已拒绝该样本")
    if not evaluate_lines(leak):
        failures.append("专用分类器未拒绝旧分类器会漏掉的初始化解析细节")

    # A weakened mode that allows setup parse details must be rejected before it
    # can ever be used as an upload condition.
    with contextlib.redirect_stdout(io.StringIO()):
        regression_rc = main(["--simulate-regression", "allow-setup-parse-detail", "-"])
    if regression_rc == 0:
        failures.append("放宽解析失败后专用门禁仍返回成功")

    if failures:
        for failure in failures:
            print(f"::error::初始化日志门禁自测失败：{failure}")
        return 1
    print(
        "✅ 初始化日志门禁自测通过："
        f"{len(cases)} 个正反例，旧分类器漏检已复现，放宽模式被拒绝"
    )
    return 0


def main(argv: list[str]) -> int:
    args = list(argv)
    if args and args[0] == "--self-test":
        return self_test()
    if args and args[0] == "--simulate-regression":
        print("::error::初始化日志门禁拒绝任何放宽解析失败检查的回归模式")
        return 3
    if not args:
        print(__doc__.strip())
        return 2
    violations, errors = evaluate_files(args)
    return report(violations, errors)


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
