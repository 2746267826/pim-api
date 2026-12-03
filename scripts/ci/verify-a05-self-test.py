#!/usr/bin/env python3
"""校验 A05 扫描前输出自检的 result.json。

门禁不能只看自检脚本的退出码：自检必须证明关键安全断言全部通过、
三项预期失败探针全部失败。失败诊断只输出固定检查名称、固定分类和
经字符集/长度限制的关联号，绝不回显 result.json 中的任意自由文本。
"""

from __future__ import annotations

import json
import re
import sys
from typing import Any

SCHEMA = "a05-self-test-v1"
EXPECTED_TOTAL = 9
EXPECTED_PASSED = 6
EXPECTED_FAILED = 3
EXPECTED_FAILURES = (
    "输出自检响应失败",
    "输出自检解析失败",
    "输出自检场景异常",
)
REQUIRED_PASSES = (
    "输出自检 detail 未知键不回显",
    "输出自检恶意 folderId 名称被拒绝",
    "输出自检恶意 folderId 使用固定目录标签",
    "输出自检合法 file.index 使用固定标签",
    "输出自检非法 file.index 请求前失败关闭",
    "输出自检检查名称为固定登记文本",
)
REGISTERED_CHECK_NAMES = 109
_CORRELATION_RE = re.compile(r"[0-9A-Za-z_-]{1,64}")


def _safe_correlation(value: str) -> str:
    return value if _CORRELATION_RE.fullmatch(value or "") else "invalid"


def _is_int(value: Any) -> bool:
    return isinstance(value, int) and not isinstance(value, bool)


def _arguments(argv: list[str]) -> tuple[str | None, str]:
    result: str | None = None
    correlation = "local"
    index = 1
    while index < len(argv):
        option = argv[index]
        if option == "--result" and index + 1 < len(argv):
            result = argv[index + 1]
            index += 2
        elif option == "--correlation" and index + 1 < len(argv):
            correlation = argv[index + 1]
            index += 2
        else:
            return None, correlation
    return result, correlation


def _name_of(entry: Any) -> str | None:
    if not isinstance(entry, dict):
        return None
    name = entry.get("name")
    return name if isinstance(name, str) else None


def _fixed_name(name: str | None) -> str:
    return name if name in EXPECTED_FAILURES or name in REQUIRED_PASSES else "unlisted-check"


def _verify(payload: Any) -> list[tuple[str, str | None]]:
    issues: list[tuple[str, str | None]] = []
    if not isinstance(payload, dict):
        return [("result-shape-invalid", None)]

    checks = payload.get("checks")
    if not isinstance(checks, list):
        return [("checks-invalid", None)]
    entries = [entry for entry in checks if isinstance(entry, dict)]
    if len(entries) != len(checks):
        issues.append(("checks-invalid", None))

    names = [_name_of(entry) for entry in entries]
    if any(name is None for name in names):
        issues.append(("check-name-invalid", None))
    known_names = {name for name in names if isinstance(name, str)}
    if len(known_names) != len([name for name in names if isinstance(name, str)]):
        issues.append(("duplicate-check-name", None))

    ok_by_name: dict[str, bool | None] = {}
    for entry in entries:
        name = _name_of(entry)
        if name is None:
            continue
        ok_by_name[name] = entry.get("ok") if isinstance(entry.get("ok"), bool) else None

    if not _is_int(payload.get("total")) or payload.get("total") != EXPECTED_TOTAL:
        issues.append(("counts-mismatch", None))
    if not _is_int(payload.get("passed")) or payload.get("passed") != EXPECTED_PASSED:
        issues.append(("counts-mismatch", None))
    if not _is_int(payload.get("failed")) or payload.get("failed") != EXPECTED_FAILED:
        issues.append(("counts-mismatch", None))

    for name in EXPECTED_FAILURES:
        if ok_by_name.get(name) is not False:
            issues.append(("expected-failure-not-failed", name))
    for name in REQUIRED_PASSES:
        if ok_by_name.get(name) is not True:
            issues.append(("required-not-ok", name))
    for name, value in ok_by_name.items():
        if value is not True and name not in EXPECTED_FAILURES:
            issues.append(("unexpected-failure", _fixed_name(name)))
    for name in ok_by_name:
        if name not in EXPECTED_FAILURES and name not in REQUIRED_PASSES:
            issues.append(("unlisted-check", _fixed_name(name)))

    self_test = payload.get("selfTest")
    if not isinstance(self_test, dict):
        return issues + [("self-test-invalid", None)]
    if self_test.get("schema") != SCHEMA:
        issues.append(("schema-mismatch", None))
    if self_test.get("ok") is not True:
        issues.append(("self-test-not-ok", None))
    if not _is_int(self_test.get("total")) or self_test.get("total") != EXPECTED_TOTAL:
        issues.append(("counts-mismatch", None))
    if not _is_int(self_test.get("passed")) or self_test.get("passed") != EXPECTED_PASSED:
        issues.append(("counts-mismatch", None))
    if not _is_int(self_test.get("failed")) or self_test.get("failed") != EXPECTED_FAILED:
        issues.append(("counts-mismatch", None))

    expected = self_test.get("expectedFailures")
    if not isinstance(expected, list) or len(expected) != len(EXPECTED_FAILURES) \
            or set(expected) != set(EXPECTED_FAILURES):
        issues.append(("expected-failures-mismatch", None))
    required = self_test.get("requiredPasses")
    if not isinstance(required, list) or len(required) != len(REQUIRED_PASSES) \
            or set(required) != set(REQUIRED_PASSES):
        issues.append(("required-passes-mismatch", None))
    for key in (
        "expectedFailuresMissing",
        "expectedFailuresPassed",
        "requiredNotOk",
        "unexpectedFailures",
    ):
        if self_test.get(key) != []:
            issues.append(("self-test-residual-failure", None))

    if not _is_int(self_test.get("registeredCheckNames")) \
            or self_test.get("registeredCheckNames") != REGISTERED_CHECK_NAMES:
        issues.append(("registry-mismatch", None))
    if not _is_int(self_test.get("auditedCallSites")) \
            or self_test.get("auditedCallSites") < REGISTERED_CHECK_NAMES:
        issues.append(("registry-audit-mismatch", None))
    return issues


def main(argv: list[str]) -> int:
    result_path, correlation = _arguments(argv)
    correlation = _safe_correlation(correlation)
    if result_path is None:
        print(f"::error::a05-self-test category=arguments-invalid correlation={correlation}")
        return 2
    try:
        with open(result_path, encoding="utf-8") as handle:
            payload = json.load(handle)
    except Exception:
        print(f"::error::a05-self-test category=result-unreadable correlation={correlation}")
        return 2

    issues = _verify(payload)
    if issues:
        print("expected-failures=" + ",".join(EXPECTED_FAILURES))
        print("required-passes=" + ",".join(REQUIRED_PASSES))
        seen: set[tuple[str, str | None]] = set()
        for category, name in issues:
            key = (category, name)
            if key in seen:
                continue
            seen.add(key)
            if name is None:
                print(f"::error::a05-self-test category={category} correlation={correlation}")
            else:
                print(
                    f"::error::a05-self-test category={category} "
                    f"name={_fixed_name(name)} correlation={correlation}"
                )
        return 2

    print(
        "status=ok verifier=a05-self-test schema=a05-self-test-v1 "
        f"total={EXPECTED_TOTAL} passed={EXPECTED_PASSED} failed={EXPECTED_FAILED} "
        f"required={len(REQUIRED_PASSES)}/{len(REQUIRED_PASSES)} "
        f"expected-failures={len(EXPECTED_FAILURES)}/{len(EXPECTED_FAILURES)} "
        f"registered={REGISTERED_CHECK_NAMES} correlation={correlation}"
    )
    return 0


if __name__ == "__main__":
    try:
        raise SystemExit(main(sys.argv))
    except SystemExit:
        raise
    except Exception:
        print("::error::a05-self-test category=internal-error correlation=invalid")
        raise SystemExit(2)
